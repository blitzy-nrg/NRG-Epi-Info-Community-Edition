using System.Data;
using System.Globalization;
using Dapper;
using EpiInfo.Api.Tests.Infrastructure;
using EpiInfo.Data;
using EpiInfo.Data.Sql;
using EpiInfo.Domain.Contracts;
using EpiInfo.Domain.Exceptions;
using Microsoft.Data.SqlClient;
using Xunit;

namespace EpiInfo.Api.Tests.Integration;

/// <summary>
/// Verifies that a save is one transaction (SC-7), and the transaction cleanup <see cref="SqlSession"/> performs
/// before the next call takes a SQL Server connection from the pool.
/// </summary>
[Collection(IntegrationCollection.Name)]
[Trait("Category", "Integration")]
public sealed class TransactionalSaveTests(IntegrationFixture fixture) : IDisposable
{
    private const int ReadCommittedLevel = 2;
    private const int SerializableLevel = 4;
    private const string IsolationLevelSql =
        "SELECT CAST([transaction_isolation_level] AS int) FROM sys.dm_exec_sessions WHERE [session_id] = @@SPID";

    private const string SavedForm = "FoodHistory";
    private const string FirstPageField = "LastName";
    private const string GlobalRecordIdPattern = "^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$";
    private const string ReleaseFailureMessage = "connection-release-test-sentinel";
    private const int HeldCommitTimeoutSeconds = 60;
    private static readonly TimeSpan CommitWatchdog = TimeSpan.FromSeconds(30);

    private readonly IntegrationFixture _fixture = fixture;

    private readonly string _connectionString = new SqlConnectionStringBuilder(fixture.Database.ConnectionString)
    {
        ApplicationName = $"EpiInfo.TransactionalSaveTests/{Guid.NewGuid():N}",
        Pooling = true,
        MinPoolSize = 0,
        MaxPoolSize = 1,
        MultipleActiveResultSets = false,
    }.ConnectionString;

    /// <summary>
    /// SC-7: a failure forced immediately before the second page insert of FoodHistory leaves no base or page row
    /// for the record, although the base and first-page rows had already reached the write transaction.
    /// </summary>
    /// <remarks>
    /// The failure is injected at the execution boundary through <see cref="DataStoreOptions.WriteObserver"/>, so
    /// SQL Server itself rejects nothing and no table, trigger or metadata row is needed to force it. Were the
    /// writer to run without a transaction, the base and first-page rows would stay and the final checks would fail.
    /// </remarks>
    [Fact]
    public async Task FailureBeforeSecondPageInsertLeavesNoRow()
    {
        var ct = CancellationToken.None;
        var tables = await ReadFormTablesAsync(ct);
        Assert.True(tables.Pages.Count >= 2, $"{SavedForm} has {tables.Pages.Count} page(s); SC-7 needs two");
        var firstPageTable = tables.Pages[0].Table;
        var secondPageTable = tables.Pages[1].Table;

        var before = await ReadSnapshotAsync(tables, ct);

        var forced = new InvalidOperationException("forced");
        var seenLock = new Lock();
        var seen = new List<(string Table, string GlobalRecordId)>();
        int? baseCount = null;
        int? firstPageCount = null;

        void Observe(WriteStep step)
        {
            lock (seenLock)
            {
                seen.Add((step.Table, step.GlobalRecordId));
            }

            if (!string.Equals(step.Table, secondPageTable, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            // Read-only queries in the writer's own transaction: they see its uncommitted rows.
            var connection = step.Transaction.Connection
                ?? throw new InvalidOperationException("The write transaction has no connection.");
            baseCount = CountInTransaction(connection, step.Transaction, tables.BaseTable, step.GlobalRecordId);
            firstPageCount = CountInTransaction(connection, step.Transaction, firstPageTable, step.GlobalRecordId);
            throw forced;
        }

        var store = new SqlServerDataStore(new DataStoreOptions
        {
            ConnectionString = _fixture.Database.ConnectionString,
            WriteObserver = Observe,
        });

        // Values reach the store already validated and typed (text family: string), keyed by stored field names,
        // with one value on each page.
        var form = await store.GetFormAsync(tables.ViewId, ct);
        var marker = $"it-{Guid.NewGuid():N}";
        var firstField = WritableTextField(PageOf(form, tables.Pages[0].PageId), marker.Length, FirstPageField);
        var secondValue = marker + "-p3";
        var secondField = WritableTextField(PageOf(form, tables.Pages[1].PageId), secondValue.Length, preferred: null);
        var values = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [firstField] = marker,
            [secondField] = secondValue,
        };

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => store.CreateRecordAsync(tables.ViewId, values, ct));

        // The provider is not involved in the failure, so no SqlException subtype is relied on.
        Assert.IsNotType<DataStoreUnavailableException>(ex);
        Assert.Same(forced, ex);

        (string Table, string GlobalRecordId)[] steps;
        lock (seenLock)
        {
            steps = [.. seen];
        }

        Assert.Equal(
            new[] { tables.BaseTable, firstPageTable, secondPageTable },
            steps.Select(step => step.Table),
            StringComparer.OrdinalIgnoreCase);
        var recordId = Assert.Single(steps.Select(step => step.GlobalRecordId).Distinct(StringComparer.Ordinal));
        Assert.Matches(GlobalRecordIdPattern, recordId);
        Assert.Equal<int?>(1, baseCount);
        Assert.Equal<int?>(1, firstPageCount);

        await using (var connection = await _fixture.Database.OpenAsync(ct))
        {
            foreach (var table in tables.AllTables)
            {
                var remaining = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                    $"SELECT COUNT(*) FROM {Quote(table)} WHERE [GlobalRecordId] = @id",
                    new { id = recordId },
                    cancellationToken: ct));
                Assert.True(remaining == 0, $"{table} holds {remaining} row(s) of the rolled-back record");
            }
        }

        var after = await ReadSnapshotAsync(tables, ct);
        Assert.Equal(before.BaseCount, after.BaseCount);
        foreach (var table in tables.AllTables)
        {
            var (expected, actual) = (before.Ids[table], after.Ids[table]);
            Assert.True(
                expected.SetEquals(actual),
                $"{table}: the GlobalRecordId set changed ({expected.Count} ids before, {actual.Count} after)");
        }
    }

    [Fact]
    public async Task CancellationWhileCommitIsQueuedRollsBackWithoutAudit()
    {
        var ct = CancellationToken.None;
        var tables = await ReadFormTablesAsync(ct);
        var audit = new List<WriteAudit>();
        using var cancellation = new CancellationTokenSource();
        using var releaseWorkers = new ManualResetEventSlim();
        var workersOccupied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workersRemaining = SqlTransactionWorker.WorkerCount;
        Task[] blockers = [];
        string? recordId = null;

        var store = new SqlServerDataStore(new DataStoreOptions
        {
            ConnectionString = _connectionString,
            AuditSink = audit.Add,
            WriteObserver = step =>
            {
                if (!string.Equals(step.Table, tables.Pages[^1].Table, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                // Begin has already finished. Occupy the workers before the last write statement;
                // the insert and read-back can finish without a transaction worker.
                recordId = step.GlobalRecordId;
                blockers = [.. Enumerable.Range(0, SqlTransactionWorker.WorkerCount).Select(_ =>
                    SqlTransactionWorker.RunAsync(() =>
                    {
                        if (Interlocked.Decrement(ref workersRemaining) == 0)
                        {
                            workersOccupied.SetResult();
                        }

                        releaseWorkers.Wait();
                    }, ct))];
            },
        });
        var values = await MarkedValuesAsync(store, tables);
        var save = store.CreateRecordAsync(tables.ViewId, values, cancellation.Token);
        try
        {
            await Task.WhenAny(workersOccupied.Task, save).WaitAsync(CommitWatchdog);
            Assert.True(workersOccupied.Task.IsCompletedSuccessfully, "The save ended before the workers were occupied.");
            using var queueWatchdog = new CancellationTokenSource(CommitWatchdog);
            // This is the only save in the serial collection. Once all blockers have started,
            // the next queue entry on the successful write path is its commit.
            while (SqlTransactionWorker.QueuedCount == 0)
            {
                await Task.Delay(10, queueWatchdog.Token);
            }

            await cancellation.CancelAsync();
            releaseWorkers.Set();
            var failure = await Record.ExceptionAsync(() => save.WaitAsync(CommitWatchdog));
            Assert.True(failure is OperationCanceledException cancelled && cancelled.CancellationToken == cancellation.Token,
                $"Expected cancellation of the queued commit with the request token; got {failure?.GetType().Name ?? "success"}.");
            Assert.NotNull(recordId);
            Assert.Empty(audit);

            await using var connection = await _fixture.Database.OpenAsync(ct);
            foreach (var table in tables.AllTables)
            {
                Assert.Equal(0, await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                    $"SELECT COUNT(*) FROM {Quote(table)} WHERE [GlobalRecordId] = @id", new { id = recordId })));
            }
        }
        finally
        {
            releaseWorkers.Set();
            await cancellation.CancelAsync();
            await Record.ExceptionAsync(() => save);
            await Task.WhenAll(blockers);
            if (recordId is not null)
            {
                await DeleteTestRecordAsync(tables, recordId);
            }
        }
    }

    [Fact]
    public async Task CancellationAfterCommitStartsReturnsAcknowledgedResult()
    {
        var ct = CancellationToken.None;
        var tables = await ReadFormTablesAsync(ct);
        var store = new SqlServerDataStore(new DataStoreOptions { ConnectionString = _connectionString });
        var values = await MarkedValuesAsync(store, tables);
        var record = await store.CreateRecordAsync(tables.ViewId, values, ct);
        try
        {
            await using var proxy = new SqlProxy(_fixture.Database);
            using var cancellation = new CancellationTokenSource();
            var session = new SqlSession(new DataStoreOptions
            {
                ConnectionString = _fixture.Database.ProxiedConnectionString(proxy.Port, HeldCommitTimeoutSeconds),
                CommandTimeoutSeconds = HeldCommitTimeoutSeconds,
            });
            var save = session.WithConnectionAsync(runner => runner.InTransactionAsync(
                IsolationLevel.ReadCommitted, async transaction =>
                {
                    var rows = await transaction.ExecuteAsync(
                        $"UPDATE {Quote(tables.BaseTable)} SET [RecStatus] = 0 WHERE [GlobalRecordId] = @id",
                        new DbParameters().Add("id", record.GlobalRecordId, DbType.String, record.GlobalRecordId.Length));
                    proxy.HoldNextClientWrite();
                    return TransactionResult.Commit(rows);
                }), cancellation.Token);

            try
            {
                await Task.WhenAny(proxy.ClientWriteHeld, save).WaitAsync(CommitWatchdog);
                Assert.True(proxy.ClientWriteHeld.IsCompletedSuccessfully, "The proxy did not hold the commit request.");
                await cancellation.CancelAsync();
                proxy.ReleaseClientWrite();

                var rows = 0;
                var failure = await Record.ExceptionAsync(async () => rows = await save.WaitAsync(CommitWatchdog));
                Assert.True(failure is null,
                    $"Expected an acknowledged commit after cancellation; got {failure?.GetType().Name}.");
                Assert.Equal(1, rows);
                await using var connection = await _fixture.Database.OpenAsync(ct);
                Assert.Equal((short)0, await connection.QuerySingleAsync<short>(new CommandDefinition(
                    $"SELECT [RecStatus] FROM {Quote(tables.BaseTable)} WHERE [GlobalRecordId] = @id",
                    new { id = record.GlobalRecordId })));
            }
            finally
            {
                proxy.ReleaseClientWrite();
                await Record.ExceptionAsync(() => save);
            }
        }
        finally
        {
            await DeleteTestRecordAsync(tables, record.GlobalRecordId);
        }
    }

    [Fact]
    public async Task FailedIsolationResetDiscardsThePhysicalConnection()
    {
        var suppressed = new List<string>();
        var session = CreateSession(suppressed.Add);
        IDataReader? reader = null;
        (Guid ConnectionId, int Level) before;
        try
        {
            before = await session.WithConnectionAsync(
                runner => runner.InTransactionAsync(IsolationLevel.Serializable, async transactionRunner =>
                {
                    var state = await ReadSessionStateAsync(transactionRunner);
                    reader = await OpenBlockingReaderAsync(transactionRunner);
                    return TransactionResult.Rollback(state);
                }),
                CancellationToken.None);
        }
        finally
        {
            // Leave the reader active until the session has attempted transaction and connection cleanup.
            reader?.Dispose();
        }

        Assert.Equal(SerializableLevel, before.Level);
        Assert.NotEmpty(suppressed);
        Assert.All(suppressed, type => Assert.Equal(typeof(InvalidOperationException).FullName, type));
        var after = await session.WithConnectionAsync(ReadSessionStateAsync, CancellationToken.None);
        Assert.Equal(ReadCommittedLevel, after.Level);
        Assert.NotEqual(before.ConnectionId, after.ConnectionId);
    }

    [Fact]
    public async Task FailedBeginAtNonDefaultIsolationDiscardsAConnectionThatCannotBeReset()
    {
        var suppressed = new List<string>();
        var session = CreateSession(suppressed.Add);
        SqlTransaction? activeTransaction = null;
        var connectionId = Guid.Empty;
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.WithConnectionAsync(async runner =>
            {
                // An existing Serializable transaction leaves the connection open but blocks a second begin
                // and prevents a reset command that does not enlist in the active transaction.
                activeTransaction = (SqlTransaction)await runner.Connection.BeginTransactionAsync(
                    IsolationLevel.Serializable, runner.Token);
                connectionId = runner.Connection.ClientConnectionId;
                return await runner.InTransactionAsync(
                    IsolationLevel.Serializable, _ => Task.FromResult(TransactionResult.Rollback(1)));
            }, CancellationToken.None));
        }
        finally
        {
            if (activeTransaction is not null)
            {
                await activeTransaction.DisposeAsync();
            }
        }

        Assert.NotEqual(Guid.Empty, connectionId);
        Assert.Equal(typeof(InvalidOperationException).FullName, Assert.Single(suppressed));
        var after = await session.WithConnectionAsync(ReadSessionStateAsync, CancellationToken.None);
        Assert.Equal(ReadCommittedLevel, after.Level);
        Assert.NotEqual(connectionId, after.ConnectionId);
    }

    [Fact]
    public async Task SuccessfulSerializableReadReusesTheConnectionAtReadCommitted()
    {
        var session = CreateSession();
        var before = await session.WithConnectionAsync(
            runner => runner.InTransactionAsync(IsolationLevel.Serializable, async transactionRunner =>
                TransactionResult.Rollback(await ReadSessionStateAsync(transactionRunner))),
            CancellationToken.None);
        var after = await session.WithConnectionAsync(ReadSessionStateAsync, CancellationToken.None);

        Assert.Equal(SerializableLevel, before.Level);
        Assert.Equal(ReadCommittedLevel, after.Level);
        Assert.Equal(before.ConnectionId, after.ConnectionId);
    }

    [Fact]
    public async Task RollbackResultCancelledAfterTheLastCommandThrowsAfterCleanup()
    {
        using var cancellation = new CancellationTokenSource();
        var session = CreateSession();
        var failure = await Assert.ThrowsAsync<OperationCanceledException>(() => session.WithConnectionAsync(
            runner => runner.InTransactionAsync(IsolationLevel.Serializable, async transactionRunner =>
            {
                var state = await ReadSessionStateAsync(transactionRunner);
                Assert.Equal(SerializableLevel, state.Level);
                cancellation.Cancel();
                return TransactionResult.Rollback(state);
            }),
            cancellation.Token));

        Assert.Equal(cancellation.Token, failure.CancellationToken);
        var after = await session.WithConnectionAsync(ReadSessionStateAsync, CancellationToken.None);
        Assert.Equal(ReadCommittedLevel, after.Level);
    }

    [Fact]
    public async Task RollbackResultCancelledDuringCleanupThrowsInsteadOfReturning()
    {
        using var cancellation = new CancellationTokenSource();
        // The active reader makes the rollback fail. Request cancellation when that failure is reported.
        var session = CreateSession(_ => cancellation.Cancel());
        IDataReader? reader = null;
        try
        {
            var failure = await Assert.ThrowsAsync<OperationCanceledException>(() => session.WithConnectionAsync(
                runner => runner.InTransactionAsync(IsolationLevel.Serializable, async transactionRunner =>
                {
                    reader = await OpenBlockingReaderAsync(transactionRunner);
                    return TransactionResult.Rollback(1);
                }),
                cancellation.Token));

            Assert.Equal(cancellation.Token, failure.CancellationToken);
        }
        finally
        {
            reader?.Dispose();
        }

        var after = await session.WithConnectionAsync(ReadSessionStateAsync, CancellationToken.None);
        Assert.Equal(ReadCommittedLevel, after.Level);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReleaseFailurePreservesCommittedResultAndReturnsConnectionToPool(bool sinkThrows)
    {
        var suppressed = new List<string>();
        var session = CreateSession(type =>
        {
            suppressed.Add(type);
            if (sinkThrows)
            {
                throw new InvalidOperationException("forced sink failure");
            }
        }, FailConnectionRelease);

        var expected = (ConnectionId: Guid.Empty, Level: 0);
        var result = expected;
        var reusedConnectionId = Guid.Empty;
        var error = await Record.ExceptionAsync(async () =>
        {
            result = await session.WithConnectionAsync(
                runner => runner.InTransactionAsync(IsolationLevel.ReadCommitted, async transactionRunner =>
                {
                    expected = await ReadSessionStateAsync(transactionRunner);
                    return TransactionResult.Commit(expected);
                }),
                CancellationToken.None);
            var next = await CreateSession().WithConnectionAsync(ReadSessionStateAsync, CancellationToken.None);
            reusedConnectionId = next.ConnectionId;
        });

        Assert.False(error is not null, $"Expected a committed result and pool reuse; got {error?.GetType().FullName}.");
        Assert.Equal(ReadCommittedLevel, result.Level);
        Assert.Equal(expected, result);
        Assert.Equal(result.ConnectionId, reusedConnectionId);
        AssertConnectionReleaseReported(suppressed);
    }

    [Fact]
    public async Task ReleaseFailurePreservesUnknownCommitOutcome()
    {
        var suppressed = new List<string>();
        var session = CreateSession(suppressed.Add, FailConnectionRelease);
        IDataReader? reader = null;
        Exception? error;
        try
        {
            error = await Record.ExceptionAsync(() => session.WithConnectionAsync(
                runner => runner.InTransactionAsync(IsolationLevel.ReadCommitted, async transactionRunner =>
                {
                    // With MARS disabled, the active reader makes SqlClient reject the commit.
                    reader = await OpenBlockingReaderAsync(transactionRunner);
                    return TransactionResult.Commit(1);
                }),
                CancellationToken.None));
        }
        finally
        {
            reader?.Dispose();
        }

        var failure = Assert.IsType<DataStoreUnavailableException>(error);
        Assert.True(failure.OutcomeUnknown);
        AssertConnectionReleaseReported(suppressed);
    }

    [Fact]
    public async Task ReleaseFailurePreservesClassifiedKnownOutcome()
    {
        var suppressed = new List<string>();
        var session = CreateSession(suppressed.Add, FailConnectionRelease);
        var timeout = new TimeoutException();

        var error = await Record.ExceptionAsync(() => session.WithConnectionAsync(
            runner => runner.InTransactionAsync(IsolationLevel.ReadCommitted,
                _ => Task.FromException<TransactionResult<int>>(timeout)),
            CancellationToken.None));

        var failure = Assert.IsType<DataStoreUnavailableException>(error);
        Assert.False(failure.OutcomeUnknown);
        Assert.True(ReferenceEquals(timeout, failure.InnerException), "Expected the original timeout as the cause.");
        AssertConnectionReleaseReported(suppressed);
    }

    private static void FailConnectionRelease() => throw new NotSupportedException(ReleaseFailureMessage);

    private static void AssertConnectionReleaseReported(List<string> suppressed)
    {
        Assert.False(suppressed.Exists(entry => entry.Contains(ReleaseFailureMessage, StringComparison.Ordinal)),
            "Cleanup reporting exposed the release exception message.");
        // Assert over booleans so failed assertions cannot print diagnostic contents.
        Assert.Single(suppressed.Select(entry => entry == typeof(NotSupportedException).FullName), isReleaseType => isReleaseType);
    }

    [Fact]
    public async Task QueryRowsStopsAtTheBoundAndClosesTheReader()
    {
        const int maxRows = 2;
        const string countSql = "SELECT COUNT(*) FROM [dbo].[CaseReport]";
        const string rowsSql = "SELECT [UniqueKey] FROM [dbo].[CaseReport] ORDER BY [UniqueKey]";

        await CreateSession().WithConnectionAsync(async runner =>
        {
            var available = await runner.ExecuteScalarAsync<int>(countSql);
            Assert.True(available > maxRows);

            var rows = await runner.QueryRowsAsync(rowsSql, maxRows: maxRows);
            Assert.Equal(maxRows, rows.Count);
            Assert.Equal(1, await runner.ExecuteScalarAsync<int>("SELECT 1"));

            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
                "maxRows", () => runner.QueryRowsAsync(rowsSql, maxRows: 0));
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(2)]
    public async Task QueryRowsPropagatesLaterErrorsWhenTheFirstResultEndsNaturally(int? maxRows)
    {
        const string sql = "SELECT 1 AS [Value]; SELECT 1 / 0";

        var error = await Assert.ThrowsAsync<SqlException>(() => CreateSession().WithConnectionAsync(
            runner => runner.QueryRowsAsync(sql, maxRows: maxRows), CancellationToken.None));

        Assert.Equal(8134, error.Number);
    }

    /// <summary>Clears only this test's pool, including when an assertion fails.</summary>
    public void Dispose()
    {
        using var poolKey = new SqlConnection(SqlSession.NormalizeConnectionString(
            _connectionString, DataStoreOptions.DefaultCommandTimeoutSeconds));
        SqlConnection.ClearPool(poolKey);
    }

    private SqlSession CreateSession(Action<string>? suppressed = null, Action? releaseObserver = null) => new(new DataStoreOptions
    {
        ConnectionString = _connectionString,
        RollbackFailureSink = suppressed,
        ConnectionReleaseObserver = releaseObserver,
    });

    // Without MARS, the active reader prevents both rollback and the isolation reset until the session closes.
    private static async Task<IDataReader> OpenBlockingReaderAsync(SqlCommandRunner runner) =>
        await runner.Connection.ExecuteReaderAsync(new CommandDefinition(
            "SELECT 1 UNION ALL SELECT 2", transaction: runner.Transaction));

    private static async Task<(Guid ConnectionId, int Level)> ReadSessionStateAsync(SqlCommandRunner runner) =>
        (runner.Connection.ClientConnectionId, await runner.QuerySingleOrDefaultAsync<int>(IsolationLevelSql));

    // The base table is metaViews.Name and each page table metaViews.Name + PageId, in Position, then PageId,
    // order, each resolved to its catalog spelling the way the store resolves it.
    private async Task<FormTables> ReadFormTablesAsync(CancellationToken ct)
    {
        await using var connection = await _fixture.Database.OpenAsync(ct);

        // Names are compared here, not in SQL, so the database collation cannot decide the match.
        var views = await connection.QueryAsync<(int ViewId, string Name)>(new CommandDefinition(
            "SELECT [ViewId], [Name] FROM [dbo].[metaViews]", cancellationToken: ct));
        var view = Assert.Single(views, row => string.Equals(row.Name, SavedForm, StringComparison.Ordinal));

        var pages = await connection.QueryAsync<(int PageId, int Position)>(new CommandDefinition(
            "SELECT [PageId], [Position] FROM [dbo].[metaPages] WHERE [ViewId] = @viewId ORDER BY [Position], [PageId]",
            new { viewId = view.ViewId },
            cancellationToken: ct));

        var catalog = (await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT [name] FROM sys.tables WHERE [schema_id] = SCHEMA_ID(N'dbo')", cancellationToken: ct))).ToArray();

        return new FormTables(
            view.ViewId,
            CatalogSpelling(catalog, view.Name),
            [.. pages.Select(page => new PageTable(
                page.PageId,
                CatalogSpelling(catalog, view.Name + page.PageId.ToString(CultureInfo.InvariantCulture))))]);
    }

    // An exact match wins; otherwise exactly one table may match ignoring case.
    private static string CatalogSpelling(IReadOnlyList<string> catalog, string name) =>
        catalog.FirstOrDefault(table => string.Equals(table, name, StringComparison.Ordinal))
        ?? Assert.Single(catalog, table => string.Equals(table, name, StringComparison.OrdinalIgnoreCase));

    private async Task<Snapshot> ReadSnapshotAsync(FormTables tables, CancellationToken ct)
    {
        await using var connection = await _fixture.Database.OpenAsync(ct);

        var baseCount = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            $"SELECT COUNT(*) FROM {Quote(tables.BaseTable)}", cancellationToken: ct));

        var ids = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var table in tables.AllTables)
        {
            var rows = await connection.QueryAsync<string>(new CommandDefinition(
                $"SELECT [GlobalRecordId] FROM {Quote(table)}", cancellationToken: ct));
            ids.Add(table, new HashSet<string>(rows, StringComparer.Ordinal));
        }

        return new Snapshot(baseCount, ids);
    }

    private static int CountInTransaction(
        SqlConnection connection, SqlTransaction transaction, string table, string globalRecordId) =>
        connection.ExecuteScalar<int>(new CommandDefinition(
            $"SELECT COUNT(*) FROM {Quote(table)} WHERE [GlobalRecordId] = @id",
            new { id = globalRecordId },
            transaction));

    private static async Task<IReadOnlyDictionary<string, object?>> MarkedValuesAsync(SqlServerDataStore store, FormTables tables)
    {
        var form = await store.GetFormAsync(tables.ViewId, CancellationToken.None);
        var marker = $"it-{Guid.NewGuid():N}";
        var field = WritableTextField(PageOf(form, tables.Pages[0].PageId), marker.Length, FirstPageField);
        return new Dictionary<string, object?>(StringComparer.Ordinal) { [field] = marker };
    }

    private async Task DeleteTestRecordAsync(FormTables tables, string recordId)
    {
        await using var connection = await _fixture.Database.OpenAsync();
        foreach (var table in tables.AllTables.Reverse())
        {
            await connection.ExecuteAsync(new CommandDefinition(
                $"DELETE FROM {Quote(table)} WHERE [GlobalRecordId] = @id", new { id = recordId }));
        }
    }

    private static PageDef PageOf(FormDefinition form, int pageId) =>
        Assert.Single(form.Pages, page => page.PageId == pageId);

    // The preferred field when it is a writable text field of the page, otherwise the page's first one in tab
    // order; either must hold a value of the given length.
    private static string WritableTextField(PageDef page, int valueLength, string? preferred)
    {
        bool Writable(FieldDef field) =>
            field.FieldType == FieldType.Text
            && !field.Validation.ReadOnly
            && (field.Validation.MaxLength is null || field.Validation.MaxLength >= valueLength);

        var chosen = preferred is null
            ? page.Fields.FirstOrDefault(Writable)
            : page.Fields.FirstOrDefault(field =>
                string.Equals(field.Name, preferred, StringComparison.OrdinalIgnoreCase) && Writable(field));

        Assert.True(chosen is not null,
            $"Page {page.Name} has no writable text field{(preferred is null ? string.Empty : $" named {preferred}")}");
        return chosen.Name;
    }

    // Table names come from sys.tables; brackets are doubled so any catalog name quotes safely.
    private static string Quote(string table) => $"[dbo].[{table.Replace("]", "]]", StringComparison.Ordinal)}]";

    private sealed record PageTable(int PageId, string Table);

    private sealed record FormTables(int ViewId, string BaseTable, IReadOnlyList<PageTable> Pages)
    {
        public IEnumerable<string> AllTables => Pages.Select(page => page.Table).Prepend(BaseTable);
    }

    private sealed record Snapshot(int BaseCount, IReadOnlyDictionary<string, HashSet<string>> Ids);
}
