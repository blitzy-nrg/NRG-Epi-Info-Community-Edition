using System.Data;
using System.Data.Common;
using System.Data.SqlTypes;
using System.Globalization;
using Dapper;
using EpiInfo.Domain.Exceptions;
using Microsoft.Data.SqlClient;

namespace EpiInfo.Data.Sql;

/// <summary>
/// The one place the SQL Server store opens connections, runs commands and ends transactions, and the
/// one place a failure of a store call is translated into the store's error contract.
/// </summary>
/// <remarks>
/// <para>
/// Every reader and writer runs its SQL through the <see cref="SqlCommandRunner"/> this class hands out:
/// none opens a connection, begins a transaction or catches a provider exception itself. Each call gets
/// its own <see cref="SqlConnection"/>, opened from the pool and disposed when the call ends, so the
/// instance holds no mutable state and is shared by every request. After an attempt to begin a transaction
/// at a non-default isolation level, the runner restores Read Committed before reuse. If the reset fails
/// while the connection is open, the runner attempts to clear its pool so the connection is discarded on close.
/// </para>
/// <para>
/// Every query runs as the login of the configured connection string (<c>ConnectionStrings:EpiInfo</c>);
/// nothing here impersonates another principal or switches the execution context. Nothing is ever
/// retried: a failure reaches the caller once, classified, and the API answers it without a second attempt.
/// </para>
/// <para>
/// A token already cancelled at entry is rejected before checking the connection configuration. A confirmed
/// commit returns its result even if cancellation was requested. For an open or work failure, the rule is:
/// </para>
/// <list type="number">
/// <item><description>A <see cref="DataStoreUnavailableException"/> whose
/// <see cref="DataStoreUnavailableException.OutcomeUnknown"/> is true propagates unchanged: a commit was
/// sent and not confirmed, so the API must answer 503 with <c>Save-Outcome: unknown</c>.</description></item>
/// <item><description>When the call's token is cancelled, an <see cref="OperationCanceledException"/>
/// propagates: SqlClient often reports a cancelled command as a <see cref="SqlException"/>, which must not
/// become a 503.</description></item>
/// <item><description>Otherwise <see cref="SqlFailureClassifier.Classify"/> decides between
/// <see cref="DataStoreUnavailableException"/> (503) and the exception itself, rethrown with its stack
/// trace (500).</description></item>
/// </list>
/// <para>
/// Legacy <c>Epi.Data.SqlServer/SqlDatabase.cs</c> also opened a connection per call, but wrapped open
/// failures in an <c>ApplicationException</c> with the provider's text, hard-coded a 1,500-second command
/// timeout and ran saves without a transaction. Here the timeout is
/// <see cref="DataStoreOptions.CommandTimeoutSeconds"/> on every command, and writes run in one transaction.
/// </para>
/// </remarks>
/// <param name="options">The store settings: the connection string, the command timeout and the reporting hooks.</param>
/// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
/// <exception cref="ArgumentOutOfRangeException">
/// <see cref="DataStoreOptions.CommandTimeoutSeconds"/> is below <see cref="DataStoreOptions.MinimumCommandTimeoutSeconds"/>.
/// </exception>
internal sealed class SqlSession(DataStoreOptions options)
{
    private readonly DataStoreOptions _options = ValidateOptions(options);

    private static DataStoreOptions ValidateOptions(DataStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        return options;
    }

    /// <summary>
    /// Opens one connection, runs <paramref name="work"/> on it and disposes it, translating any failure
    /// by the failure rule of this class.
    /// </summary>
    /// <typeparam name="T">The result type of the work.</typeparam>
    /// <param name="work">
    /// The statements of the call, run through the given runner, which carries the connection, no
    /// transaction, the configured command timeout and <paramref name="ct"/>.
    /// </param>
    /// <param name="ct">The call's cancellation token, carried by every command.</param>
    /// <returns>The value the work returned.</returns>
    /// <exception cref="DataStoreUnavailableException">
    /// No connection string is configured (raised before any connection is attempted), the server could
    /// not be reached or refused the connection, or a command failed for an availability reason.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    internal async Task<T> WithConnectionAsync<T>(Func<SqlCommandRunner, Task<T>> work, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(work);
        ct.ThrowIfCancellationRequested();

        var connectionString = _options.ConnectionString;
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw SqlFailureClassifier.MissingConnectionString();
        }

        await using var connection = CreateConnection(connectionString, ct);

        try
        {
            await connection.OpenAsync(ct);
        }
        catch (Exception ex)
        {
            var replacement = Translate(ex, duringOpen: true, ct);
            if (replacement is null)
            {
                throw;
            }

            throw replacement;
        }

        try
        {
            return await work(new SqlCommandRunner(connection, transaction: null, _options, ct));
        }
        catch (Exception ex)
        {
            var replacement = Translate(ex, duringOpen: false, ct);
            if (replacement is null)
            {
                throw;
            }

            throw replacement;
        }
    }

    /// <summary>
    /// Runs <paramref name="work"/>, which returns no value, on one connection, with the same failure rule
    /// as <see cref="WithConnectionAsync{T}(Func{SqlCommandRunner, Task{T}}, CancellationToken)"/>.
    /// </summary>
    /// <param name="work">The statements of the call.</param>
    /// <param name="ct">The call's cancellation token, carried by every command.</param>
    /// <returns>A task that completes when the work has completed and the connection is disposed.</returns>
    internal Task WithConnectionAsync(Func<SqlCommandRunner, Task> work, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(work);

        return WithConnectionAsync<bool>(
            async runner =>
            {
                await work(runner);
                return true;
            },
            ct);
    }

    /// <summary>
    /// Test seam: runs <paramref name="commandText"/> as one command, with the configured timeout and the
    /// failure rule of this class.
    /// </summary>
    /// <remarks>
    /// Only tests call it, through <c>InternalsVisibleTo</c>: the command-timeout test runs
    /// <c>WAITFOR DELAY '00:00:03'</c> with a one-second timeout and expects
    /// <see cref="DataStoreUnavailableException"/> (SqlClient timeout, error -2). Production code never
    /// passes caller-supplied text here; every production statement is built from metadata and runs with
    /// bound parameters through <see cref="SqlCommandRunner"/>.
    /// </remarks>
    /// <param name="commandText">The statement text, chosen by the test.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task that completes when the command has run.</returns>
    internal Task ExecuteRawAsync(string commandText, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commandText);

        return WithConnectionAsync(runner => runner.ExecuteAsync(commandText), ct);
    }

    // The constructor parses the connection string; a parse failure is translated like an open failure so
    // that it leaves this class by the same rule as every other failure of the call.
    private static SqlConnection CreateConnection(string connectionString, CancellationToken ct)
    {
        try
        {
            return new SqlConnection(connectionString);
        }
        catch (Exception ex)
        {
            var replacement = Translate(ex, duringOpen: true, ct);
            if (replacement is null)
            {
                throw;
            }

            throw replacement;
        }
    }

    // Returns null when the caught exception itself must propagate, so the caller rethrows it with `throw;`
    // and keeps its stack trace; otherwise returns the exception to throw in its place.
    private static Exception? Translate(Exception ex, bool duringOpen, CancellationToken ct)
    {
        if (ex is DataStoreUnavailableException { OutcomeUnknown: true })
        {
            return null;
        }

        if (ct.IsCancellationRequested)
        {
            return ex is OperationCanceledException ? null : new OperationCanceledException(ct);
        }

        var classified = SqlFailureClassifier.Classify(ex, duringOpen);
        return ReferenceEquals(classified, ex) ? null : classified;
    }
}

/// <summary>
/// Runs the commands of one store call on its connection, optionally inside one transaction. Every
/// command carries the configured timeout, the current transaction and the call's cancellation token.
/// </summary>
/// <remarks>
/// <para>
/// Results are always buffered, so each statement's rows are read in full before the next statement is
/// sent; the connection never needs MARS, and no data reader is open when a write observer queries
/// through <see cref="Transaction"/>. An instance belongs to one call and must not run two commands at
/// once.
/// </para>
/// <para>
/// No method reads, logs or copies the provider's error text: failures propagate to
/// <see cref="SqlSession"/>, which classifies them.
/// </para>
/// </remarks>
internal sealed class SqlCommandRunner
{
    private const string RestoreDefaultIsolation = "SET TRANSACTION ISOLATION LEVEL READ COMMITTED";

    private readonly DataStoreOptions _options;

    /// <summary>Creates a runner over an open connection.</summary>
    /// <param name="connection">The call's open connection.</param>
    /// <param name="transaction">The transaction every command joins, or null outside a transaction.</param>
    /// <param name="options">The store settings, for the command timeout and the rollback-failure sink.</param>
    /// <param name="token">The call's cancellation token.</param>
    internal SqlCommandRunner(
        SqlConnection connection,
        SqlTransaction? transaction,
        DataStoreOptions options,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(options);

        Connection = connection;
        Transaction = transaction;
        _options = options;
        Token = token;
    }

    /// <summary>The call's connection, open for the life of the call.</summary>
    internal SqlConnection Connection { get; }

    /// <summary>
    /// The transaction every command of this runner joins, or null outside a transaction. The record
    /// writer hands it to <see cref="DataStoreOptions.WriteObserver"/> as <see cref="WriteStep.Transaction"/>.
    /// </summary>
    internal SqlTransaction? Transaction { get; }

    /// <summary>The call's cancellation token, carried by every command.</summary>
    internal CancellationToken Token { get; }

    /// <summary>
    /// Runs a query over tables whose columns are known only at run time and returns rows as
    /// dictionaries from column name to value, in column order.
    /// </summary>
    /// <remarks>
    /// SQL <c>decimal</c> and <c>numeric</c> values that overflow CLR <see cref="decimal"/> are returned
    /// as finite <see cref="double"/> values. Values SqlClient can represent as <see cref="decimal"/>
    /// keep that type. When the first result set ends naturally, later result sets are consumed so errors
    /// in them still propagate. On reaching the limit, the reader is disposed without advancing to a later result set.
    /// </remarks>
    /// <param name="sql">The statement text: quoted identifiers, keywords and parameter references only.</param>
    /// <param name="p">The bound parameters, or null for none.</param>
    /// <param name="maxRows">The positive maximum number of rows to read, or null to read all rows.</param>
    /// <returns>
    /// The first result set's rows in order, up to <paramref name="maxRows"/> when set. Keys are the
    /// result's column names, compared ordinally; SQL NULL is null.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxRows"/> is zero or negative.</exception>
    /// <exception cref="InvalidOperationException">
    /// A row names the same column twice; statements that join tables alias the joined columns.
    /// </exception>
    /// <exception cref="OperationCanceledException">The call's token was cancelled.</exception>
    internal async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> QueryRowsAsync(
        string sql,
        DbParameters? p = null,
        int? maxRows = null)
    {
        if (maxRows is <= 0)
        {
            const string PositiveRowLimitRequired = "The row limit must be positive.";
            throw new ArgumentOutOfRangeException(nameof(maxRows), PositiveRowLimitRequired);
        }

        await using var reader = await Connection.ExecuteReaderAsync(Command(sql, p));

        var result = new List<IReadOnlyDictionary<string, object?>>();
        while (await reader.ReadAsync(Token))
        {
            var row = new Dictionary<string, object?>(reader.FieldCount, StringComparer.Ordinal);
            for (var i = 0; i < reader.FieldCount; i++)
            {
                if (!row.TryAdd(reader.GetName(i), ReadValue(reader, i)))
                {
                    throw new InvalidOperationException(
                        "A query returned the same column name twice; joined columns must be aliased.");
                }
            }

            result.Add(row);
            if (result.Count == maxRows)
            {
                return result;
            }
        }

        // Preserve Dapper's buffered-query behavior: discard later result sets, but not their errors.
        while (await reader.NextResultAsync(Token))
        {
            Token.ThrowIfCancellationRequested();
        }

        return result;
    }

    private static object? ReadValue(DbDataReader reader, int ordinal)
    {
        try
        {
            var value = reader.GetValue(ordinal);
            return value is DBNull ? null : value;
        }
        catch (OverflowException) when (reader.GetFieldType(ordinal) == typeof(decimal))
        {
            // The non-sequential reader can revisit this column without narrowing it to CLR decimal.
            return SqlDecimalToDouble(reader.GetFieldValue<SqlDecimal>(ordinal));
        }
    }

    /// <summary>Converts a non-null SQL decimal to the nearest finite <see cref="double"/>.</summary>
    /// <param name="value">The full-precision SQL value, before any CLR decimal conversion.</param>
    /// <returns>The value rounded once to binary64.</returns>
    internal static double SqlDecimalToDouble(SqlDecimal value) =>
        double.Parse(value.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture);

    /// <summary>Runs a query and maps every row to <typeparamref name="T"/>.</summary>
    /// <typeparam name="T">The row type, or a scalar type for a one-column result.</typeparam>
    /// <param name="sql">The statement text.</param>
    /// <param name="p">The bound parameters, or null for none.</param>
    /// <returns>The rows in result order.</returns>
    internal async Task<IReadOnlyList<T>> QueryAsync<T>(string sql, DbParameters? p = null) =>
        (await Connection.QueryAsync<T>(Command(sql, p))).AsList();

    /// <summary>Runs a query that returns at most one row and maps it to <typeparamref name="T"/>.</summary>
    /// <typeparam name="T">The row type, or a scalar type for a one-column result.</typeparam>
    /// <param name="sql">The statement text.</param>
    /// <param name="p">The bound parameters, or null for none.</param>
    /// <returns>The row, or the default of <typeparamref name="T"/> when there is none.</returns>
    /// <exception cref="InvalidOperationException">The query returned more than one row.</exception>
    internal Task<T?> QuerySingleOrDefaultAsync<T>(string sql, DbParameters? p = null) =>
        Connection.QuerySingleOrDefaultAsync<T>(Command(sql, p));

    /// <summary>Runs a statement and returns the first column of its first row.</summary>
    /// <typeparam name="T">The value type.</typeparam>
    /// <param name="sql">The statement text.</param>
    /// <param name="p">The bound parameters, or null for none.</param>
    /// <returns>The value, or the default of <typeparamref name="T"/> for no row or SQL NULL.</returns>
    internal Task<T?> ExecuteScalarAsync<T>(string sql, DbParameters? p = null) =>
        Connection.ExecuteScalarAsync<T>(Command(sql, p));

    /// <summary>Runs a statement that returns no rows.</summary>
    /// <param name="sql">The statement text.</param>
    /// <param name="p">The bound parameters, or null for none.</param>
    /// <returns>
    /// The number of rows affected; the record writer reads 0 from a page-row update as the cue to insert
    /// the missing page row.
    /// </returns>
    internal Task<int> ExecuteAsync(string sql, DbParameters? p = null) =>
        Connection.ExecuteAsync(Command(sql, p));

    /// <summary>
    /// Runs <paramref name="work"/> in one transaction on this runner's connection and ends the
    /// transaction as the work's result asks: committed, or rolled back with nothing kept.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Callers choose the level: <see cref="IsolationLevel.ReadCommitted"/> for writes, which serialise
    /// on their per-form application lock, and <see cref="IsolationLevel.Serializable"/> for reads that
    /// span the base table and its page tables, so counts, positions and values come from one committed
    /// state. A token already cancelled before begin prevents the transaction from starting.
    /// </para>
    /// <list type="bullet">
    /// <item><description>When the work throws, the transaction is rolled back and the work's exception
    /// propagates unchanged; <see cref="SqlSession"/> classifies it.</description></item>
    /// <item><description>A <see cref="TransactionResult{T}.Rollback"/> result is rolled back. After
    /// cleanup, cancellation takes precedence over returning its value.</description></item>
    /// <item><description>A <see cref="TransactionResult{T}.Commit"/> result is committed unless the token
    /// has been cancelled, in which case it is rolled back and <see cref="OperationCanceledException"/> is
    /// thrown. Commit is non-cancellable; once it succeeds the value is returned even if cancellation
    /// arrived in the meantime. A commit that throws leaves the outcome unknown, because the server may have
    /// applied it, and becomes a <see cref="DataStoreUnavailableException"/> with
    /// <see cref="DataStoreUnavailableException.OutcomeUnknown"/> set.</description></item>
    /// </list>
    /// <para>
    /// After a non-default begin attempt, even one that throws, the runner tries to reset the open connection
    /// to Read Committed. If the reset fails and the connection is still open, the runner tries to clear its
    /// pool so that it is discarded on close. Rollback and cleanup do not observe cancellation. Any failures
    /// in them are suppressed so they cannot replace the primary failure or a confirmed commit; only their
    /// type names reach <see cref="DataStoreOptions.RollbackFailureSink"/>. A deadlock victim's transaction
    /// has already been rolled back by the server, so nothing is sent for it.
    /// </para>
    /// </remarks>
    /// <typeparam name="T">The result type of the work.</typeparam>
    /// <param name="level">The transaction's isolation level.</param>
    /// <param name="work">The statements of the transaction, run through a runner bound to it.</param>
    /// <returns>The value of the work's result.</returns>
    /// <exception cref="InvalidOperationException">This runner is already inside a transaction.</exception>
    /// <exception cref="OperationCanceledException">The call's token was cancelled.</exception>
    internal async Task<T> InTransactionAsync<T>(
        IsolationLevel level,
        Func<SqlCommandRunner, Task<TransactionResult<T>>> work)
    {
        ArgumentNullException.ThrowIfNull(work);

        if (Transaction is not null)
        {
            throw new InvalidOperationException("Transactions cannot be nested.");
        }

        Token.ThrowIfCancellationRequested();

        SqlTransaction? transaction = null;
        TransactionResult<T> result;
        try
        {
            transaction = (SqlTransaction)await Connection.BeginTransactionAsync(level, Token);
            try
            {
                result = await work(new SqlCommandRunner(Connection, transaction, _options, Token));
            }
            catch
            {
                await RollbackQuietlyAsync(transaction);
                throw;
            }

            if (result.Commits)
            {
                if (Token.IsCancellationRequested)
                {
                    await RollbackQuietlyAsync(transaction);
                    throw new OperationCanceledException(Token);
                }

                try
                {
                    // Never cancelled: once sent, a commit's outcome must be learned, not abandoned.
                    await transaction.CommitAsync(CancellationToken.None);
                }
                catch (Exception ex)
                {
                    throw new DataStoreUnavailableException(ex, outcomeUnknown: true);
                }

                return result.Value;
            }

            await RollbackQuietlyAsync(transaction);
        }
        finally
        {
            if (transaction is not null)
            {
                await DisposeQuietlyAsync(transaction);
            }

            if (level != IsolationLevel.ReadCommitted)
            {
                await RestoreDefaultIsolationQuietlyAsync();
            }
        }

        Token.ThrowIfCancellationRequested();
        return result.Value;
    }

    // The single builder of every command: the configured timeout, this runner's transaction and token,
    // buffered results.
    private CommandDefinition Command(string sql, DbParameters? parameters)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);

        return new CommandDefinition(
            sql,
            parameters?.ToDynamicParameters(),
            Transaction,
            _options.CommandTimeoutSeconds,
            CommandType.Text,
            CommandFlags.Buffered,
            Token);
    }

    private async Task RollbackQuietlyAsync(SqlTransaction transaction)
    {
        // A transaction the server has already ended (a deadlock victim, or a fatal error that closed the
        // connection) reports no connection; rolling it back would only throw.
        if (transaction.Connection is null)
        {
            return;
        }

        try
        {
            await transaction.RollbackAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            ReportSuppressed(ex);
        }
    }

    private async Task DisposeQuietlyAsync(SqlTransaction transaction)
    {
        try
        {
            await transaction.DisposeAsync();
        }
        catch (Exception ex)
        {
            ReportSuppressed(ex);
        }
    }

    // SET TRANSACTION ISOLATION LEVEL outlives the transaction: SQL Server keeps the session at the last
    // level set, and on SQL Server 2022 a pooled connection reused by a later call still reports it. A
    // Serializable read would otherwise leave later statements of this call, and of whichever call next
    // takes this pooled connection, running at Serializable instead of the Read Committed default that
    // metadata and single-statement reads rely on. A closed connection has no session left to restore,
    // and opening one just to restore it would be pointless.
    private async Task RestoreDefaultIsolationQuietlyAsync()
    {
        if (Connection.State != ConnectionState.Open)
        {
            return;
        }

        try
        {
            await Connection.ExecuteAsync(new CommandDefinition(
                RestoreDefaultIsolation,
                parameters: null,
                transaction: null,
                _options.CommandTimeoutSeconds,
                CommandType.Text,
                CommandFlags.Buffered,
                CancellationToken.None));
        }
        catch (Exception ex)
        {
            ReportSuppressed(ex);

            if (Connection.State == ConnectionState.Open)
            {
                try
                {
                    // ClearPool marks connections in use for discard when they are closed.
                    SqlConnection.ClearPool(Connection);
                }
                catch (Exception clearFailure)
                {
                    ReportSuppressed(clearFailure);
                }
            }
        }
    }

    // Only the type name is reported: provider text can quote statements, object names or values.
    private void ReportSuppressed(Exception ex)
    {
        var sink = _options.RollbackFailureSink;
        if (sink is null)
        {
            return;
        }

        try
        {
            sink(ex.GetType().FullName ?? ex.GetType().Name);
        }
        catch (Exception)
        {
            // The sink is diagnostics only. Letting its failure escape would replace the primary failure,
            // or turn a completed read or rollback into an error, so it is deliberately dropped.
        }
    }
}

/// <summary>
/// The outcome a transaction's work asks for: commit, or roll back, and the value to return either way.
/// </summary>
/// <remarks>
/// The default value asks for a rollback, so a result that was never set can never commit.
/// </remarks>
/// <typeparam name="T">The value type.</typeparam>
internal readonly record struct TransactionResult<T>
{
    private TransactionResult(T value, bool commits)
    {
        Value = value;
        Commits = commits;
    }

    /// <summary>The value <see cref="SqlCommandRunner.InTransactionAsync{T}"/> returns.</summary>
    internal T Value { get; }

    /// <summary>True when the transaction is to be committed; false when it is to be rolled back.</summary>
    internal bool Commits { get; }

    /// <summary>Asks for a commit; <paramref name="value"/> is returned only once the commit has succeeded.</summary>
    /// <param name="value">The value to return.</param>
    /// <returns>The commit result.</returns>
    internal static TransactionResult<T> Commit(T value) => new(value, commits: true);

    /// <summary>
    /// Asks for a rollback with nothing kept, for reads and for writes that find nothing to change;
    /// <paramref name="value"/> is returned after rollback and cleanup only if the call was not cancelled.
    /// </summary>
    /// <param name="value">The value to return.</param>
    /// <returns>The rollback result.</returns>
    internal static TransactionResult<T> Rollback(T value) => new(value, commits: false);
}

/// <summary>
/// Type-inferring factories for <see cref="TransactionResult{T}"/>.
/// </summary>
internal static class TransactionResult
{
    /// <summary>Asks for a commit; see <see cref="TransactionResult{T}.Commit"/>.</summary>
    /// <typeparam name="T">The value type.</typeparam>
    /// <param name="value">The value to return.</param>
    /// <returns>The commit result.</returns>
    internal static TransactionResult<T> Commit<T>(T value) => TransactionResult<T>.Commit(value);

    /// <summary>Asks for a rollback; see <see cref="TransactionResult{T}.Rollback"/>.</summary>
    /// <typeparam name="T">The value type.</typeparam>
    /// <param name="value">The value to return.</param>
    /// <returns>The rollback result.</returns>
    internal static TransactionResult<T> Rollback<T>(T value) => TransactionResult<T>.Rollback(value);
}
