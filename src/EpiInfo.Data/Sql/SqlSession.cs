using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Data.SqlTypes;
using System.Diagnostics;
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
/// its own <see cref="SqlConnection"/>, disposed when the call ends. The session caches the successfully
/// normalized connection settings and their admission gate. After the provider attempts to begin a transaction at a
/// non-default isolation level, the runner restores Read Committed before reuse. If the reset fails while the connection
/// is open, the runner attempts to clear its pool so the connection is discarded on close.
/// </para>
/// <para>
/// A zero <c>Connect Timeout</c> is rejected per call before opening. The configured timeout, or
/// SqlClient's 15-second default, is capped at <see cref="DataStoreOptions.CommandTimeoutSeconds"/>
/// because SqlClient also uses the connect timeout for transaction lifecycle operations.
/// Pooled acquisition has two steps. Sessions using the same normalized pooled connection string share
/// an admission gate with one slot per <c>Max Pool Size</c>. This cancellable wait raises
/// <see cref="TimeoutException"/> at the effective <c>Connect Timeout</c>; a slot is held until disposal.
/// Unpooled connections bypass admission. SqlClient can still time out in its own pool wait after admission,
/// reporting <see cref="InvalidOperationException"/>. The session translates this into a
/// <see cref="TimeoutException"/> only for that exact type from the provider open after validation and
/// admission, at the effective <c>Connect Timeout</c> bound and without cancellation. It never inspects
/// provider text and passes open-time configuration errors through unchanged.
/// </para>
/// <para>
/// The pool defaults to <c>Pool Blocking Period=NeverBlock</c>, so cached failures do not delay recovery.
/// The pool attempts one new connection at a time. During an outage, queued requests wait their turn and
/// can wait a multiple of the effective connect timeout. Outage failures still surface as
/// <see cref="DataStoreUnavailableException"/> (503). Operators who prefer fast failure can explicitly set
/// <c>Pool Blocking Period=AlwaysBlock</c>; the store preserves explicit settings. When <c>Auto</c> enables
/// blocking, the pool returns cached failures for 5–60 seconds, even if the database has recovered.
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
/// attempted but not confirmed. The server may have applied it, so the API must answer 503 with
/// <c>Save-Outcome: unknown</c>.</description></item>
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
    // Allow a few timer ticks for SqlClient's millisecond wait to expire before the Stopwatch bound.
    private const int ProviderPoolWaitToleranceMilliseconds = 50;

    private readonly DataStoreOptions _options = ValidateOptions(options);
    private EffectiveConnectionSettings? _effectiveConnection;

    private static DataStoreOptions ValidateOptions(DataStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        return options;
    }

    /// <summary>
    /// Opens one connection and runs <paramref name="work"/> on it, translating open and work failures
    /// by the failure rule of this class. Connection release never changes the outcome.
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
    /// not be reached or refused the connection, connection acquisition timed out, or a command failed
    /// for an availability reason.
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

        SqlConnection? connection = null;
        ConnectionAdmission? acquiredAdmission = null;
        try
        {
            try
            {
                var settings = Volatile.Read(ref _effectiveConnection);
                if (settings is null)
                {
                    var normalized = NormalizeConnectionString(connectionString, _options.CommandTimeoutSeconds);
                    connection = new SqlConnection(normalized);
                    settings = new EffectiveConnectionSettings(
                        normalized, connection.ConnectionTimeout, ConnectionAdmission.ForConnectionString(normalized));
                    Interlocked.CompareExchange(ref _effectiveConnection, settings, null);
                }
                else
                {
                    connection = new SqlConnection(settings.ConnectionString);
                }

                if (settings.Admission is { } admission)
                {
                    await admission.EnterAsync(ct);
                    acquiredAdmission = admission;
                }

                var openStarted = Stopwatch.GetTimestamp();
                try
                {
                    await connection.OpenAsync(ct);
                }
                catch (InvalidOperationException ex) when (!ct.IsCancellationRequested
                    && IsProviderAcquisitionTimeout(ex, Stopwatch.GetElapsedTime(openStarted), settings.ConnectTimeoutSeconds))
                {
                    throw new TimeoutException("Timed out waiting for a SQL Server connection from the provider pool.", ex);
                }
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
        finally
        {
            if (connection is not null)
            {
                await ReleaseConnectionQuietlyAsync(connection);
            }

            // Return the connection to SqlClient before the next caller can claim the slot.
            try
            {
                acquiredAdmission?.Release();
            }
            catch (Exception ex)
            {
                ReportCleanupFailure(_options.RollbackFailureSink, ex);
            }
        }
    }

    private async ValueTask ReleaseConnectionQuietlyAsync(SqlConnection connection)
    {
        try
        {
            try
            {
                _options.ConnectionReleaseObserver?.Invoke();
            }
            finally
            {
                try
                {
                    await connection.DisposeAsync();
                }
                catch (Exception ex)
                {
                    ReportCleanupFailure(_options.RollbackFailureSink, ex);
                }
            }
        }
        catch (Exception ex)
        {
            ReportCleanupFailure(_options.RollbackFailureSink, ex);
        }
    }

    /// <summary>Reports a suppressed cleanup failure by type only, without letting the sink change the outcome.</summary>
    internal static void ReportCleanupFailure(Action<string>? sink, Exception ex)
    {
        if (sink is null)
        {
            return;
        }

        try
        {
            var type = ex.GetType();
            sink(type.FullName ?? type.Name);
        }
        catch (Exception)
        {
            // Diagnostics must not replace the primary failure or an acknowledged result.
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

    /// <summary>Returns the effective provider settings without opening a connection.</summary>
    /// <param name="connectionString">The configured string, never included in diagnostics.</param>
    /// <param name="commandTimeoutSeconds">The validated upper bound on provider waits.</param>
    internal static string NormalizeConnectionString(string connectionString, int commandTimeoutSeconds)
    {
        SqlConnectionStringBuilder builder;
        try
        {
            builder = new SqlConnectionStringBuilder(connectionString);
        }
        catch (ArgumentException)
        {
            // Provider parse errors can echo input in their message. Keep the failure type, not that text.
            throw new ArgumentException("The SQL Server connection string is invalid.");
        }
        catch (FormatException)
        {
            throw new FormatException("The SQL Server connection string is invalid.");
        }

        // Separator-only strings parse to no options. Preserve their open-time configuration failure
        // rather than making them look usable by adding application defaults.
        if (builder.ConnectionString.Length == 0)
        {
            throw new InvalidOperationException("The SQL Server connection string has no options.");
        }

        if (builder.ConnectTimeout == 0)
        {
            throw new InvalidOperationException("Connect Timeout must be at least one second.");
        }

        // SqlClient uses ConnectTimeout, not CommandTimeout, for transaction-manager requests.
        if (builder.ConnectTimeout > commandTimeoutSeconds)
        {
            builder.ConnectTimeout = commandTimeoutSeconds;
        }

        if (!builder.ShouldSerialize("Pool Blocking Period"))
        {
            builder.PoolBlockingPeriod = PoolBlockingPeriod.NeverBlock;
        }

        return builder.ConnectionString;
    }

    /// <summary>Tests whether a provider open failure is SqlClient's pool-acquisition timeout.</summary>
    /// <remarks>
    /// Applies only to an uncancelled provider open after validation and admission. SqlClient reports an
    /// expired pending open as exactly <see cref="InvalidOperationException"/> at the effective connect
    /// timeout, whereas open-time configuration errors fail before the wait. No provider text is read.
    /// </remarks>
    internal static bool IsProviderAcquisitionTimeout(Exception? ex, TimeSpan elapsed, int connectTimeoutSeconds) =>
        ex?.GetType() == typeof(InvalidOperationException)
        && elapsed >= TimeSpan.FromSeconds(connectTimeoutSeconds) - TimeSpan.FromMilliseconds(ProviderPoolWaitToleranceMilliseconds);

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

    private sealed class EffectiveConnectionSettings(string connectionString, int connectTimeoutSeconds, ConnectionAdmission? admission)
    {
        internal string ConnectionString { get; } = connectionString;
        internal int ConnectTimeoutSeconds { get; } = connectTimeoutSeconds;
        internal ConnectionAdmission? Admission { get; } = admission;
    }
}

/// <summary>Limits concurrent sessions using the same SqlClient connection pool.</summary>
internal sealed class ConnectionAdmission
{
    private static readonly ConcurrentDictionary<string, ConnectionAdmission> Pools = new(StringComparer.Ordinal);

    private readonly SemaphoreSlim _slots;
    private readonly long _timeoutMilliseconds;

    private ConnectionAdmission(int maxPoolSize, int connectTimeoutSeconds)
    {
        _slots = new SemaphoreSlim(maxPoolSize, maxPoolSize);
        _timeoutMilliseconds = connectTimeoutSeconds * 1_000L;
    }

    /// <summary>Gets the admission gate keyed by the exact string used to construct the connection.</summary>
    /// <param name="connectionString">The validated, normalized connection string.</param>
    /// <returns>The shared gate, or null when pooling is disabled.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="connectionString"/> is null.</exception>
    internal static ConnectionAdmission? ForConnectionString(string connectionString)
    {
        ArgumentNullException.ThrowIfNull(connectionString);
        if (Pools.TryGetValue(connectionString, out var admission))
        {
            return admission;
        }

        var settings = new SqlConnectionStringBuilder(connectionString);
        return settings.Pooling
            ? Pools.GetOrAdd(connectionString, static (_, options) =>
                new ConnectionAdmission(options.MaxPoolSize, options.ConnectTimeout), settings)
            : null;
    }

    /// <summary>Takes one slot, waiting at most the effective connect timeout.</summary>
    /// <exception cref="TimeoutException">The pool was still full when the wait expired.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    internal async Task EnterAsync(CancellationToken ct)
    {
        // The provider takes whole seconds, but the semaphore accepts at most Int32.MaxValue milliseconds.
        var remaining = _timeoutMilliseconds;
        while (remaining > int.MaxValue)
        {
            if (await _slots.WaitAsync(int.MaxValue, ct))
            {
                return;
            }

            remaining -= int.MaxValue;
        }

        if (!await _slots.WaitAsync((int)remaining, ct))
        {
            throw new TimeoutException("Timed out waiting for a SQL Server connection pool slot.");
        }
    }

    /// <summary>Returns one acquired slot after its connection has been disposed.</summary>
    internal void Release() => _slots.Release();
}

/// <summary>
/// Runs the commands of one store call on its connection, optionally inside one transaction. Every
/// command carries the configured timeout, the current transaction and the call's cancellation token.
/// </summary>
/// <remarks>
/// <para>
/// Each instance belongs to one call and must not run two commands at once. Query methods buffer the rows
/// they return and dispose their readers before returning. No reader stays open between statements or when
/// a write observer queries through <see cref="Transaction"/>, so the connection does not need MARS.
/// When <see cref="QueryRowsAsync"/> reaches <c>maxRows</c>, it disposes the reader without reading any
/// remaining rows or advancing to later result sets. Otherwise, it consumes every result set to its end
/// before returning, retaining only the first.
/// </para>
/// <para>
/// No command adds entries to Dapper's per-statement cache: search criteria and supplied write columns
/// vary by request, so retaining statement text would let the cache grow without bound. The reader for
/// this runner's explicit <see cref="DynamicParameters"/> only forwards parameter binding. Dapper still
/// caches generated row deserializers separately by result type and column shape.
/// </para>
/// <para>
/// No method reads, logs or copies the provider's error text: failures propagate to
/// <see cref="SqlSession"/>, which classifies them.
/// </para>
/// </remarks>
internal sealed class SqlCommandRunner
{
    private const CommandFlags StatementFlags = CommandFlags.Buffered | CommandFlags.NoCache;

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
        var result = await ReadRowsAsync(reader, maxRows);
        if (result.Count == maxRows)
        {
            return result;
        }

        // Preserve Dapper's buffered-query behavior: discard later result sets, but not their errors.
        while (await reader.NextResultAsync(Token))
        {
            Token.ThrowIfCancellationRequested();
        }

        return result;
    }

    /// <summary>Runs one command and buffers every result set, using the same row and value rules as
    /// <see cref="QueryRowsAsync"/>.</summary>
    /// <param name="sql">The batch text: quoted identifiers, keywords and parameter references only.</param>
    /// <param name="p">The bound parameters, or null for none.</param>
    /// <returns>The result sets in statement order, including a collection for each empty set.</returns>
    internal async Task<IReadOnlyList<IReadOnlyList<IReadOnlyDictionary<string, object?>>>> QueryRowSetsAsync(
        string sql,
        DbParameters? p = null)
    {
        await using var reader = await Connection.ExecuteReaderAsync(Command(sql, p));
        var result = new List<IReadOnlyList<IReadOnlyDictionary<string, object?>>>();
        do
        {
            if (reader.FieldCount > 0)
            {
                result.Add(await ReadRowsAsync(reader, maxRows: null));
            }
        }
        while (await reader.NextResultAsync(Token));

        return result;
    }

    // Reads the current result set's rows, stopping once maxRows rows are read when it is set.
    private async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> ReadRowsAsync(
        DbDataReader reader,
        int? maxRows)
    {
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
    /// state. The synchronous provider lifecycle operations run on dedicated workers. A begin cancelled or
    /// rejected before it starts sends nothing. Once a provider operation starts, it is awaited.
    /// </para>
    /// <list type="bullet">
    /// <item><description>When the work throws, the transaction is rolled back and the work's exception
    /// propagates unchanged; <see cref="SqlSession"/> classifies it.</description></item>
    /// <item><description>A <see cref="TransactionResult{T}.Rollback"/> result is rolled back. After
    /// cleanup, cancellation takes precedence over returning its value.</description></item>
    /// <item><description>A <see cref="TransactionResult{T}.Commit"/> result is rolled back if the commit
    /// is cancelled before it starts or rejected because the queue is full. Cancellation throws
    /// <see cref="OperationCanceledException"/>; rejection throws <see cref="DataStoreUnavailableException"/>
    /// with a known outcome because the commit was not sent. Once started, commit is non-cancellable:
    /// success returns the value even if cancellation arrived in the meantime. An exception from a started
    /// commit becomes a <see cref="DataStoreUnavailableException"/> with
    /// <see cref="DataStoreUnavailableException.OutcomeUnknown"/> set, because the server may have applied it.</description></item>
    /// </list>
    /// <para>
    /// If a non-default begin runs, even if it throws, the runner tries to reset the open connection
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
    /// <exception cref="DataStoreUnavailableException">
    /// No transaction lease was available, the begin or commit queue was full, or a started commit failed.
    /// </exception>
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
        using var lease = SqlTransactionWorker.AcquireTransactionLease();

        SqlTransaction? transaction = null;
        var beginStarted = false;
        TransactionResult<T> result;
        try
        {
            transaction = await SqlTransactionWorker.RunAsync(() =>
            {
                beginStarted = true;
                return Connection.BeginTransaction(level);
            }, Token);
            try
            {
                result = await work(new SqlCommandRunner(Connection, transaction, _options, Token));
            }
            catch
            {
                await RollbackQuietlyAsync(transaction, lease);
                throw;
            }

            if (result.Commits)
            {
                // Cancellation can prevent a queued commit, but cannot abandon a started one.
                var commit = SqlTransactionWorker.RunAsync(transaction.Commit, Token);
                try
                {
                    await commit;
                }
                catch (Exception) when (commit.IsCanceled)
                {
                    await RollbackQuietlyAsync(transaction, lease);
                    throw new OperationCanceledException(Token);
                }
                catch (DataStoreUnavailableException ex) when (ex.InnerException is SqlTransactionQueueFullException)
                {
                    await RollbackQuietlyAsync(transaction, lease);
                    throw;
                }
                catch (Exception ex)
                {
                    throw new DataStoreUnavailableException(ex, outcomeUnknown: true);
                }

                return result.Value;
            }

            await RollbackQuietlyAsync(transaction, lease);
        }
        finally
        {
            if (transaction is not null)
            {
                await DisposeQuietlyAsync(transaction, lease);
            }

            if (beginStarted && level != IsolationLevel.ReadCommitted)
            {
                await RestoreDefaultIsolationQuietlyAsync();
            }
        }

        Token.ThrowIfCancellationRequested();
        return result.Value;
    }

    // Store statements keep the configured timeout, this runner's transaction and token, and buffered
    // results without adding entries to Dapper's per-statement cache.
    private CommandDefinition Command(string sql, DbParameters? parameters)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);

        return new CommandDefinition(
            sql,
            parameters?.ToDynamicParameters(),
            Transaction,
            _options.CommandTimeoutSeconds,
            CommandType.Text,
            StatementFlags,
            Token);
    }

    private async Task RollbackQuietlyAsync(SqlTransaction transaction, SqlTransactionWorker.TransactionLease lease)
    {
        // A transaction the server has already ended (a deadlock victim, or a fatal error that closed the
        // connection) reports no connection; rolling it back would only throw.
        if (transaction.Connection is null)
        {
            return;
        }

        try
        {
            await lease.RunCleanupAsync(transaction.Rollback);
        }
        catch (Exception ex)
        {
            ReportSuppressed(ex);
        }
    }

    private async Task DisposeQuietlyAsync(SqlTransaction transaction, SqlTransactionWorker.TransactionLease lease)
    {
        try
        {
            await lease.RunCleanupAsync(transaction.Dispose);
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
                StatementFlags,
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

    private void ReportSuppressed(Exception ex) => SqlSession.ReportCleanupFailure(_options.RollbackFailureSink, ex);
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

/// <summary>Indicates that a transaction lifecycle operation was rejected before it ran.</summary>
internal sealed class SqlTransactionQueueFullException() : Exception("The SQL transaction work queue is full.");

/// <summary>Runs SqlClient's synchronous transaction lifecycle operations off request threads.</summary>
/// <remarks>
/// SqlClient 5.2.3 inherits the ADO.NET async wrappers for these operations, which call the synchronous
/// methods. The process-wide worker count scales with available CPUs, with at least four workers so even
/// small hosts can make progress during I/O waits, and at most sixteen to cap dedicated threads on large hosts.
/// Workers serve the cleanup FIFO before the bounded ordinary FIFO. Cancellation removes waiting items;
/// a worker that claims an item disposes its registration before invoking the provider. Any exception from
/// a started operation faults the task, even a cancellation exception. Continuations do not run inline on workers.
/// </remarks>
internal static class SqlTransactionWorker
{
    /// <summary>The maximum number of transaction lifecycle operations executing at once.</summary>
    internal static int WorkerCount { get; } = Math.Clamp(Environment.ProcessorCount, 4, 16);

    /// <summary>The maximum number of ordinary operations waiting to start.</summary>
    /// <remarks>
    /// Each admitted session waits for at most one lifecycle operation at a time, so this exceeds the work a
    /// default SqlClient pool (Max Pool Size 100) can queue. Unpooled sessions bypass pool admission, and
    /// sessions from multiple pools do not share a pool gate.
    /// </remarks>
    internal const int QueueCapacity = 1_024;

    /// <summary>The maximum number of live transactions across the process.</summary>
    /// <remarks>
    /// Each transaction holds one lease from before begin is queued until disposal and isolation cleanup finish.
    /// Each lease can queue at most one cleanup operation at a time, so the cleanup lane is bounded by this limit
    /// and total waiting work is bounded by <see cref="QueueCapacity"/> plus <see cref="TransactionCapacity"/>.
    /// </remarks>
    internal const int TransactionCapacity = 1_024;

    private static readonly object Gate = new();
    private static readonly LinkedList<IWorkItem> OrdinaryQueue = new();
    private static readonly LinkedList<IWorkItem> CleanupQueue = new();
    private static int _liveTransactionCount;

    /// <summary>The number of transaction leases currently holding a slot.</summary>
    internal static int LiveTransactionCount
    {
        get
        {
            lock (Gate)
            {
                return _liveTransactionCount;
            }
        }
    }

    /// <summary>The number of operations waiting to start in both lanes, excluding cancelled items.</summary>
    internal static int QueuedCount
    {
        get
        {
            lock (Gate)
            {
                return OrdinaryQueue.Count + CleanupQueue.Count;
            }
        }
    }

    static SqlTransactionWorker()
    {
        for (var i = 0; i < WorkerCount; i++)
        {
            var thread = new Thread(Consume)
            {
                IsBackground = true,
                Name = $"EpiInfo SQL transaction worker {i + 1}",
            };

            // Do not retain the first request's execution context on a process-lifetime thread.
            thread.UnsafeStart();
        }
    }

    /// <summary>Queues a synchronous operation, or returns an availability failure if the ordinary lane is full.</summary>
    /// <param name="operation">The operation to run on a dedicated worker.</param>
    /// <param name="ct">Cancels only before the operation has started.</param>
    internal static Task<T> RunAsync<T>(Func<T> operation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(operation);
        if (ct.IsCancellationRequested)
        {
            return Task.FromCanceled<T>(ct);
        }

        return new WorkItem<T>(operation, ct).Enqueue(cleanup: false);
    }

    /// <summary>Queues a synchronous operation that returns no value.</summary>
    /// <param name="operation">The operation to run on a dedicated worker.</param>
    /// <param name="ct">Cancels only while the operation is waiting to start.</param>
    internal static Task RunAsync(Action operation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return RunAsync(() =>
        {
            operation();
            return true;
        }, ct);
    }

    /// <summary>Reserves a cleanup slot before the transaction begins.</summary>
    /// <exception cref="DataStoreUnavailableException">All transaction leases are in use.</exception>
    internal static TransactionLease AcquireTransactionLease() => new();

    /// <summary>Holds one reserved slot in the cleanup lane for a transaction.</summary>
    internal sealed class TransactionLease : IDisposable
    {
        private bool _disposed;
        private bool _cleanupPending;

        internal TransactionLease()
        {
            lock (Gate)
            {
                if (_liveTransactionCount == TransactionCapacity)
                {
                    throw new DataStoreUnavailableException(new SqlTransactionQueueFullException());
                }

                _liveTransactionCount++;
            }
        }

        /// <summary>Queues mandatory rollback or disposal in the priority lane without cancellation or capacity checks.</summary>
        /// <param name="operation">The cleanup operation to run on a dedicated worker.</param>
        /// <exception cref="ObjectDisposedException">This lease has already been disposed.</exception>
        /// <exception cref="InvalidOperationException">This lease already has a cleanup operation pending.</exception>
        internal Task RunCleanupAsync(Action operation)
        {
            ArgumentNullException.ThrowIfNull(operation);
            lock (Gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_cleanupPending)
                {
                    throw new InvalidOperationException("The transaction lease already has a cleanup operation pending.");
                }

                var completion = new WorkItem<bool>(Run, CancellationToken.None).Enqueue(cleanup: true);
                _cleanupPending = true;
                return completion;
            }

            bool Run()
            {
                try
                {
                    operation();
                    return true;
                }
                finally
                {
                    lock (Gate)
                    {
                        _cleanupPending = false;
                        if (_disposed)
                        {
                            _liveTransactionCount--;
                        }
                    }
                }
            }
        }

        /// <summary>Returns the slot once, after any pending cleanup finishes.</summary>
        public void Dispose()
        {
            lock (Gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                if (!_cleanupPending)
                {
                    _liveTransactionCount--;
                }
            }
        }
    }

    private static void Consume()
    {
        while (true)
        {
            IWorkItem item;
            lock (Gate)
            {
                while (CleanupQueue.Count == 0 && OrdinaryQueue.Count == 0)
                {
                    Monitor.Wait(Gate);
                }

                var lane = CleanupQueue.Count != 0 ? CleanupQueue : OrdinaryQueue;
                item = lane.First!.Value;
                lane.RemoveFirst();
                item.MarkStarted();
            }

            item.Run();
        }
    }

    private interface IWorkItem
    {
        void MarkStarted();
        void Run();
    }

    private enum WorkState
    {
        Queued,
        Started,
        Cancelled,
        Rejected,
    }

    private sealed class WorkItem<T> : IWorkItem
    {
        private readonly TaskCompletionSource<T> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Func<T>? _operation;
        private readonly CancellationToken _token;
        private readonly CancellationTokenRegistration _registration;
        private LinkedListNode<IWorkItem>? _node;
        private WorkState _state = WorkState.Queued;

        internal WorkItem(Func<T> operation, CancellationToken token)
        {
            _operation = operation;
            _token = token;
            _registration = token.UnsafeRegister(static state => ((WorkItem<T>)state!).Cancel(), this);
        }

        internal Task<T> Enqueue(bool cleanup)
        {
            lock (Gate)
            {
                // Registration can invoke the callback before the item has a node.
                if (_state == WorkState.Cancelled)
                {
                    return _completion.Task;
                }

                if (cleanup || OrdinaryQueue.Count < QueueCapacity)
                {
                    var lane = cleanup ? CleanupQueue : OrdinaryQueue;
                    _node = lane.AddLast(this);
                    Monitor.Pulse(Gate);
                    return _completion.Task;
                }

                _state = WorkState.Rejected;
                _operation = null;
            }

            // Disposal can wait for a callback that needs Gate.
            _registration.Dispose();
            _completion.SetException(new DataStoreUnavailableException(new SqlTransactionQueueFullException()));
            return _completion.Task;
        }

        private void Cancel()
        {
            lock (Gate)
            {
                if (_state != WorkState.Queued)
                {
                    return;
                }

                _state = WorkState.Cancelled;
                if (_node is { List: { } lane } node)
                {
                    lane.Remove(node);
                    _node = null;
                }

                _operation = null;
            }

            _completion.SetCanceled(_token);
        }

        // Called by the worker while holding Gate, after unlinking the node.
        public void MarkStarted()
        {
            _state = WorkState.Started;
            _node = null;
        }

        public void Run()
        {
            _registration.Dispose();
            var operation = _operation!;
            _operation = null;
            try
            {
                _completion.SetResult(operation());
            }
            catch (Exception ex)
            {
                _completion.SetException(ex);
            }
        }
    }
}
