using System.Collections;
using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using EpiInfo.Api.Tests.Infrastructure;
using EpiInfo.Data;
using EpiInfo.Data.Sql;
using EpiInfo.Domain;
using EpiInfo.Domain.Contracts;
using EpiInfo.Domain.Exceptions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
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

        await _fixture.Database.RunAsync("count the rolled-back record's rows", async connection =>
        {
            foreach (var table in tables.AllTables)
            {
                var remaining = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                    $"SELECT COUNT(*) FROM {Quote(table)} WHERE [GlobalRecordId] = @id",
                    new { id = recordId },
                    cancellationToken: ct));
                Assert.True(remaining == 0, $"{table} holds {remaining} row(s) of the rolled-back record");
            }
        }, ct);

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
    public async Task PutRejectsRecordSoftDeletedAfterServicePreRead()
    {
        var ct = CancellationToken.None;
        var tables = await ReadFormTablesAsync(ct);
        var store = new SqlServerDataStore(new DataStoreOptions { ConnectionString = _connectionString });
        var (values, marker) = await MarkedValuesAsync(store, tables, bothPages: true);
        var before = await ReadSnapshotAsync(tables, ct);
        var afterDelete = new TaskCompletionSource<IReadOnlyList<RowSnapshot>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var race = new UpdateInterleaving(async (id, requestToken) =>
        {
            var owned = await RequireOwnedRecordAsync(tables, before, marker, id, requestToken);
            Assert.Equal<short>(1, owned.RecStatus);

            // Commit outside the real writer, after the service has read the active row and before the writer locks it.
            await SetLastSaveSentinelsAsync(tables, id, owned, softDelete: true, requestToken);
            var deleted = await ReadStoredRowsAsync(tables, id, requestToken);
            AssertLastSaveSentinels(deleted[0], expectedStatus: 0);
            afterDelete.SetResult(deleted);
        });
        await using var host = await ApiHost.StartAsync(new ApiHostOptions
        {
            Connection = ApiHostConnection.TestDatabase,
            Configure = builder => builder.Services.Replace(ServiceDescriptor.Scoped<IDataStore>(services =>
                new CoordinatedUpdateStore(ActivatorUtilities.CreateInstance<SqlServerDataStore>(services), race))),
        }, ct);
        var path = $"/api/forms/{tables.ViewId}/records";
        using var created = await host.Client.PostAsJsonAsync(path, new { values }, ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var record = await ReadResponseJsonAsync<RecordDto>(created, ct);
        Assert.NotNull(record);
        var recordId = record.GlobalRecordId;
        Assert.True(Guid.TryParseExact(recordId, "D", out _), "The create response did not carry a record id.");
        Assert.True(HasAuditOperation(host.Logs, recordId, "create"), "The real API create audit was not captured.");
        race.Arm(recordId);

        using var updated = await host.Client.PutAsJsonAsync(
            $"{path}/{recordId}", new { values = ChangedValues(values) }, ct);

        Assert.Equal(HttpStatusCode.Conflict, updated.StatusCode);
        Assert.True(updated.Content.Headers.ContentType?.MediaType == "application/problem+json",
            "The rejected PUT did not return problem JSON.");
        var problem = await ReadResponseJsonAsync<JsonElement>(updated, ct);
        Assert.True(problem.ValueKind == JsonValueKind.Object && problem.TryGetProperty("code", out var code)
            && code.ValueKind == JsonValueKind.String && code.GetString() == "record_deleted",
            "Expected 409 record_deleted after the service pre-read.");
        Assert.Equal(new[] { nameof(IDataStore.GetRecordAsync), nameof(IDataStore.UpdateRecordAsync) }, race.Calls);
        Assert.Equal(1, race.UpdateCalls);
        Assert.True(afterDelete.Task.IsCompletedSuccessfully, "The direct SQL soft-delete did not complete before the update.");
        AssertStoredRowsEqual(await afterDelete.Task, await ReadStoredRowsAsync(tables, recordId, ct));
        Assert.False(HasAuditOperation(host.Logs, recordId, "update"), "The rejected PUT emitted an update audit.");
    }

    [Fact]
    public async Task FailureBeforeSecondPageUpdateRestoresEveryColumn()
    {
        var ct = CancellationToken.None;
        var tables = await ReadFormTablesAsync(ct);
        var forced = new InvalidOperationException("forced");
        var seen = new List<(string Table, string Id)>();
        var audit = new List<WriteAudit>();
        Action<WriteStep>? observeUpdate = null;
        var store = new SqlServerDataStore(new DataStoreOptions
        {
            ConnectionString = _connectionString,
            AuditSink = audit.Add,
            WriteObserver = step => observeUpdate?.Invoke(step),
        });
        var (values, marker) = await MarkedValuesAsync(store, tables, bothPages: true);
        var beforeCreate = await ReadSnapshotAsync(tables, ct);
        var record = await store.CreateRecordAsync(tables.ViewId, values, ct);
        var recordId = record.GlobalRecordId;
        var owned = await RequireOwnedRecordAsync(tables, beforeCreate, marker, recordId, ct);
        await SetLastSaveSentinelsAsync(tables, recordId, owned, softDelete: false, ct);
        var beforeUpdate = await ReadStoredRowsAsync(tables, recordId, ct);
        AssertLastSaveSentinels(beforeUpdate[0], expectedStatus: 1);
        audit.Clear();

        var updates = ChangedValues(values);
        var firstPageTable = tables.Pages[0].Table;
        var secondPageTable = tables.Pages[1].Table;
        observeUpdate = step =>
        {
            seen.Add((step.Table, step.GlobalRecordId));
            if (!string.Equals(step.Table, secondPageTable, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var connection = step.Transaction.Connection
                ?? throw new InvalidOperationException("The write transaction has no connection.");
            var stamps = TestDatabase.Guard(connection, "read the save stamps in the write transaction", () =>
                connection.QuerySingle<(string? Logon, DateTime? Time)>(new CommandDefinition(
                    $"SELECT [LastSaveLogonName], [LastSaveTime] FROM {Quote(tables.BaseTable)} WHERE [GlobalRecordId] = @id",
                    new { id = step.GlobalRecordId }, step.Transaction)));
            Assert.True(stamps.Logon is not null && stamps.Logon != LastSaveLogonSentinel
                && stamps.Time is not null && stamps.Time != LastSaveTimeSentinel,
                "Both last-save stamps must be updated in the transaction before the second page.");
            var firstValue = TestDatabase.Guard(connection, "read the first-page value in the write transaction", () =>
                connection.QuerySingle<string?>(new CommandDefinition(
                    $"SELECT {QuoteColumn(marker.Field)} FROM {Quote(firstPageTable)} WHERE [GlobalRecordId] = @id",
                    new { id = step.GlobalRecordId }, step.Transaction)));
            Assert.True(Equals(updates[marker.Field], firstValue),
                "The first-page value must be updated in the transaction before the second page.");
            throw forced;
        };

        var failure = await Record.ExceptionAsync(() => store.UpdateRecordAsync(tables.ViewId, recordId, updates, ct));
        Assert.Same(forced, failure);
        Assert.Equal(new[] { tables.BaseTable, firstPageTable, secondPageTable },
            seen.Select(step => step.Table), StringComparer.OrdinalIgnoreCase);
        Assert.True(seen.All(step => step.Id == recordId), "An update step used a different record id.");
        Assert.True(audit.Count == 0, "The rolled-back update emitted an audit event.");
        AssertStoredRowsEqual(beforeUpdate, await ReadStoredRowsAsync(tables, recordId, ct));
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
        var (values, marker) = await MarkedValuesAsync(store, tables);
        var before = await ReadSnapshotAsync(tables, ct);
        var save = store.CreateRecordAsync(tables.ViewId, values, cancellation.Token);
        Exception? primaryFailure = null;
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

            await _fixture.Database.RunAsync("count the cancelled record's rows", async connection =>
            {
                foreach (var table in tables.AllTables)
                {
                    Assert.Equal(0, await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                        $"SELECT COUNT(*) FROM {Quote(table)} WHERE [GlobalRecordId] = @id", new { id = recordId })));
                }
            }, ct);
        }
        catch (Exception failure)
        {
            primaryFailure = failure;
            throw;
        }
        finally
        {
            releaseWorkers.Set();
            await cancellation.CancelAsync();
            await Record.ExceptionAsync(() => save);
            await Task.WhenAll(blockers);
            if (recordId is not null)
            {
                await SoftDeleteTestRecordAsync(tables, before, marker, recordId, primaryFailure);
            }
        }
    }

    [Fact]
    public async Task CommitRejectedByFullQueueRollsBackWithKnownOutcomeAndNoAudit()
    {
        var ct = CancellationToken.None;
        var tables = await ReadFormTablesAsync(ct);
        var audit = new List<WriteAudit>();
        using var saveCancellation = new CancellationTokenSource();
        using var fillerCancellation = new CancellationTokenSource();
        using var releaseWorkers = new ManualResetEventSlim();
        using var workersOccupied = new CountdownEvent(SqlTransactionWorker.WorkerCount);
        var laneFilled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task[] blockers = [];
        Task[] fillers = [];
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

                // Begin has finished. Fill the lane before the last insert and read-back let the save try to commit.
                recordId = step.GlobalRecordId;
                blockers = [.. Enumerable.Range(0, SqlTransactionWorker.WorkerCount).Select(_ =>
                    SqlTransactionWorker.RunAsync(() =>
                    {
                        workersOccupied.Signal();
                        if (!releaseWorkers.Wait(CommitWatchdog))
                        {
                            throw new TimeoutException("The test did not release the transaction worker.");
                        }
                    }, ct))];
                if (!workersOccupied.Wait(CommitWatchdog))
                {
                    throw new TimeoutException("The test could not occupy the transaction workers.");
                }

                fillers = [.. Enumerable.Range(0, SqlTransactionWorker.QueueCapacity).Select(_ =>
                    SqlTransactionWorker.RunAsync(static () =>
                        throw new InvalidOperationException("A filler ran before it was cancelled."), fillerCancellation.Token))];
                laneFilled.SetResult();
            },
        });
        var (values, marker) = await MarkedValuesAsync(store, tables, bothPages: true);
        var before = await ReadSnapshotAsync(tables, ct);
        var save = store.CreateRecordAsync(tables.ViewId, values, saveCancellation.Token);
        Exception? primaryFailure = null;
        try
        {
            await Task.WhenAny(laneFilled.Task, save).WaitAsync(CommitWatchdog);
            Assert.True(laneFilled.Task.IsCompletedSuccessfully, "The save ended before the ordinary lane was filled.");
            using var queueWatchdog = new CancellationTokenSource(CommitWatchdog);
            // With the workers occupied and the ordinary lane full, the save's next queue entry is its rollback.
            while (SqlTransactionWorker.QueuedCount == SqlTransactionWorker.QueueCapacity && !save.IsCompleted)
            {
                await Task.Delay(10, queueWatchdog.Token);
            }

            Assert.Equal(SqlTransactionWorker.QueueCapacity + 1, SqlTransactionWorker.QueuedCount);
            await fillerCancellation.CancelAsync();
            Assert.All(fillers, filler => Assert.True(filler.IsCanceled));
            Assert.Equal(1, SqlTransactionWorker.QueuedCount);
            releaseWorkers.Set();

            var failure = Assert.IsType<DataStoreUnavailableException>(
                await Record.ExceptionAsync(() => save).WaitAsync(CommitWatchdog));
            Assert.False(failure.OutcomeUnknown);
            Assert.IsType<SqlTransactionQueueFullException>(failure.InnerException);
            Assert.NotNull(recordId);
            Assert.Empty(audit);

            await using var connection = await _fixture.Database.OpenAsync(ct);
            foreach (var table in tables.AllTables)
            {
                Assert.Equal(0, await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                    $"SELECT COUNT(*) FROM {Quote(table)} WHERE [GlobalRecordId] = @id", new { id = recordId })));
            }
        }
        catch (Exception failure)
        {
            primaryFailure = failure;
            throw;
        }
        finally
        {
            try
            {
                await fillerCancellation.CancelAsync();
            }
            finally
            {
                releaseWorkers.Set();
            }

            await saveCancellation.CancelAsync();
            await Record.ExceptionAsync(() => save).WaitAsync(CommitWatchdog);
            await Task.WhenAll(blockers).WaitAsync(CommitWatchdog);
            if (recordId is not null)
            {
                // The helper only soft-deletes if the test's marked base row exists.
                await SoftDeleteTestRecordAsync(tables, before, marker, recordId, primaryFailure);
            }
        }
    }

    [Fact]
    public async Task CancellationAfterCommitStartsReturnsAcknowledgedResult()
    {
        var ct = CancellationToken.None;
        var tables = await ReadFormTablesAsync(ct);
        var store = new SqlServerDataStore(new DataStoreOptions { ConnectionString = _connectionString });
        var (values, marker) = await MarkedValuesAsync(store, tables);
        var before = await ReadSnapshotAsync(tables, ct);
        var record = await store.CreateRecordAsync(tables.ViewId, values, ct);
        Exception? primaryFailure = null;
        try
        {
            var owned = await RequireOwnedRecordAsync(tables, before, marker, record.GlobalRecordId, ct);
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
                        $"UPDATE {Quote(tables.BaseTable)} SET [RecStatus] = @status WHERE [GlobalRecordId] = @id AND [UniqueKey] = @key",
                        new DbParameters().Add("status", (short)0, DbType.Int16)
                            .Add("id", record.GlobalRecordId, DbType.String, record.GlobalRecordId.Length)
                            .Add("key", owned.UniqueKey, DbType.Int32));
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
                await _fixture.Database.RunAsync("read the committed record's status", async connection =>
                {
                    Assert.Equal((short)0, await connection.QuerySingleAsync<short>(new CommandDefinition(
                        $"SELECT [RecStatus] FROM {Quote(tables.BaseTable)} WHERE [GlobalRecordId] = @id",
                        new { id = record.GlobalRecordId })));
                }, ct);
            }
            finally
            {
                proxy.ReleaseClientWrite();
                await Record.ExceptionAsync(() => save);
            }
        }
        catch (Exception failure)
        {
            primaryFailure = failure;
            throw;
        }
        finally
        {
            await SoftDeleteTestRecordAsync(tables, before, marker, record.GlobalRecordId, primaryFailure);
        }
    }

    [Fact]
    public async Task RejectedSerializableBeginSendsNothingToSqlServer()
    {
        using var cancellation = new CancellationTokenSource();
        await CreateSession().WithConnectionAsync(async runner =>
        {
            var connection = runner.Connection;
            connection.StatisticsEnabled = true;
            connection.ResetStatistics();

            using var releaseWorkers = new ManualResetEventSlim();
            var workersOccupied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var workersRemaining = SqlTransactionWorker.WorkerCount;
            var blockers = Enumerable.Range(0, workersRemaining).Select(_ => SqlTransactionWorker.RunAsync(() =>
            {
                if (Interlocked.Decrement(ref workersRemaining) == 0)
                {
                    workersOccupied.SetResult();
                }

                if (!releaseWorkers.Wait(CommitWatchdog))
                {
                    throw new TimeoutException("The test did not release the transaction worker.");
                }
            }, CancellationToken.None)).ToArray();

            Task begin = Task.CompletedTask;
            try
            {
                await workersOccupied.Task.WaitAsync(CommitWatchdog);
                Assert.Equal(0, SqlTransactionWorker.QueuedCount);
                var fillers = Enumerable.Range(0, SqlTransactionWorker.QueueCapacity).Select(_ =>
                    SqlTransactionWorker.RunAsync(static () =>
                        throw new InvalidOperationException("A filler ran before it was cancelled."), cancellation.Token)).ToArray();
                Assert.Equal(SqlTransactionWorker.QueueCapacity, SqlTransactionWorker.QueuedCount);

                var leasesBefore = SqlTransactionWorker.LiveTransactionCount;
                var workRan = false;
                begin = runner.InTransactionAsync(IsolationLevel.Serializable, _ =>
                {
                    workRan = true;
                    return Task.FromResult(TransactionResult.Rollback(1));
                });
                var failure = Assert.IsType<DataStoreUnavailableException>(
                    await Record.ExceptionAsync(() => begin).WaitAsync(CommitWatchdog));
                Assert.False(failure.OutcomeUnknown);
                Assert.IsType<SqlTransactionQueueFullException>(failure.InnerException);
                Assert.Equal(DataStoreUnavailableException.DefaultMessage, failure.Message);
                Assert.False(workRan);
                Assert.Equal(leasesBefore, SqlTransactionWorker.LiveTransactionCount);

                var statistics = connection.RetrieveStatistics();
                var roundTrips = Assert.IsType<long>(statistics["ServerRoundtrips"]);
                var buffersSent = Assert.IsType<long>(statistics["BuffersSent"]);
                Assert.Equal((0L, 0L), (roundTrips, buffersSent));

                cancellation.Cancel();
                Assert.All(fillers, filler => Assert.True(filler.IsCanceled));
            }
            finally
            {
                cancellation.Cancel();
                releaseWorkers.Set();
                await Task.WhenAll(blockers).WaitAsync(CommitWatchdog);
                await Record.ExceptionAsync(() => begin).WaitAsync(CommitWatchdog);
            }
        }, CancellationToken.None);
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

    [Fact]
    public async Task LostCommitReplyReturnsUnknownWithoutRetryingDurableCreate()
    {
        var probe = await PrepareHttpSaveProbeAsync();
        await using var proxy = new SqlProxy(_fixture.Database);
        using var releaseWorkers = new ManualResetEventSlim();
        var occupied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workersRemaining = SqlTransactionWorker.WorkerCount;
        var lastPageWrites = 0;
        var workerGate = new Lock();
        var releasing = false;
        Task[] blockers = [];
        using var watchdog = new CancellationTokenSource(CommitWatchdog);
        void Observe(WriteStep step)
        {
            if (!string.Equals(step.Table, probe.Tables.Pages[^1].Table, StringComparison.Ordinal)
                || Interlocked.Increment(ref lastPageWrites) != 1)
            {
                return;
            }

            lock (workerGate)
            {
                if (releasing)
                {
                    return;
                }

                // Begin has finished. Leave the last INSERT and read-back free to run, but queue the commit
                // behind these blockers so no SQL bytes from it can reach the proxy before the fault is armed.
                blockers = [.. Enumerable.Range(0, SqlTransactionWorker.WorkerCount).Select(_ =>
                    SqlTransactionWorker.RunAsync(() =>
                    {
                        if (Interlocked.Decrement(ref workersRemaining) == 0)
                        {
                            occupied.SetResult();
                        }

                        releaseWorkers.Wait();
                    }, CancellationToken.None))];
            }
        }

        await using var host = await StartHttpFaultHostAsync(proxy, Observe, watchdog.Token);
        var post = PostAndAssertHttpSaveFailureAsync(host, probe, unknown: true, watchdog.Token);
        try
        {
            await Task.WhenAny(occupied.Task, post).WaitAsync(watchdog.Token);
            Assert.True(occupied.Task.IsCompletedSuccessfully, "The POST ended before the commit workers were occupied.");
            // No other test runs in this collection. With every worker occupied, the next item queued by
            // the successful write path is commit, after the last SQL reply has already been read.
            while (SqlTransactionWorker.QueuedCount == 0 && !post.IsCompleted)
            {
                await Task.Delay(10, watchdog.Token);
            }

            Assert.True(!post.IsCompleted, "The POST ended before the commit was queued.");
            proxy.LoseReplyToNextClientWrite();
            releaseWorkers.Set();
            await post;
        }
        finally
        {
            lock (workerGate)
            {
                // A cancelled HTTP client can finish before the server-side observer has returned.
                releasing = true;
                releaseWorkers.Set();
            }

            await watchdog.CancelAsync();
            await Record.ExceptionAsync(() => post);
            await Task.WhenAll(blockers);
        }

        Assert.True(proxy.ClientFaultApplied.IsCompletedSuccessfully, "SQL Server did not answer the intercepted commit.");
        var connectionsAtFault = await proxy.ClientFaultApplied;
        // Observe beyond the response as well, so a background retry cannot pass merely because HTTP has finished.
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        Assert.True(proxy.AcceptedConnectionCount == connectionsAtFault && Volatile.Read(ref lastPageWrites) == 1,
            "The POST was retried after losing the commit reply.");

        await using var connection = await _fixture.Database.OpenAsync();
        var marked = await ReadHttpSaveMarkersAsync(connection, probe);
        Assert.True(marked.All(ids => ids.Length == 1), "Each page must contain exactly one row with the POST marker.");
        var id = marked[0][0];
        Assert.True(marked.All(ids => string.Equals(ids[0], id, StringComparison.Ordinal)),
            "The marked page rows do not share one record id.");
        var statuses = await TestDatabase.GuardAsync(connection, "read the marked record's status", async () =>
            (await connection.QueryAsync<short>(new CommandDefinition(
                $"SELECT [RecStatus] FROM {Quote(probe.Tables.BaseTable)} WHERE [GlobalRecordId] = @id", new { id }))).ToArray());
        Assert.True(statuses.Length == 1 && statuses[0] == 1, "The marked record does not have one active base row.");
        var after = await ReadSnapshotAsync(probe.Tables, CancellationToken.None);
        Assert.True(after.BaseCount == probe.Before.BaseCount + 1, "The base table did not gain exactly one row.");
        foreach (var table in probe.Tables.AllTables)
        {
            var expected = probe.Before.Ids[table];
            var actual = after.Ids[table];
            Assert.True(!expected.Contains(id) && actual.Contains(id) && actual.Count == expected.Count + 1
                && expected.IsSubsetOf(actual), "A form table did not gain exactly the new marked id.");
        }

        foreach (var page in probe.Tables.Pages)
        {
            var count = await TestDatabase.GuardAsync(connection, "count the marked page rows", () =>
                connection.ExecuteScalarAsync<int>(new CommandDefinition(
                    $"SELECT COUNT(*) FROM {Quote(page.Table)} WHERE [GlobalRecordId] = @id", new { id })));
            Assert.True(count == 1, "A page does not have exactly one row for the marked record.");
        }

        Assert.False(host.Logs.InCategory("EpiInfo.Audit").Any(entry =>
            Equals(entry.State.GetValueOrDefault("Operation"), "create")
            && Equals(entry.State.GetValueOrDefault("GlobalRecordId"), id)),
            "A create audit was emitted without a commit acknowledgement.");
    }

    [Fact]
    public async Task CutSecondPageWriteReturnsKnownRollbackWithoutSaveOutcomeHeader()
    {
        var probe = await PrepareHttpSaveProbeAsync();
        await using var proxy = new SqlProxy(_fixture.Database);
        var secondPageWrites = 0;
        using var watchdog = new CancellationTokenSource(CommitWatchdog);
        await using var host = await StartHttpFaultHostAsync(proxy, step =>
        {
            if (string.Equals(step.Table, probe.Tables.Pages[1].Table, StringComparison.Ordinal)
                && Interlocked.Increment(ref secondPageWrites) == 1)
            {
                proxy.CutNextClientWrite();
            }
        }, watchdog.Token);

        await PostAndAssertHttpSaveFailureAsync(host, probe, unknown: false, watchdog.Token);
        Assert.True(proxy.ClientFaultApplied.IsCompletedSuccessfully, "The proxy did not cut the second page write.");
        await using var connection = await _fixture.Database.OpenAsync(watchdog.Token);
        var marked = await ReadHttpSaveMarkersAsync(connection, probe);
        Assert.True(marked.All(ids => ids.Length == 0), "A marked page row survived the rollback.");
        var after = await ReadSnapshotAsync(probe.Tables, watchdog.Token);
        Assert.True(after.BaseCount == probe.Before.BaseCount, "The base row count changed after rollback.");
        foreach (var table in probe.Tables.AllTables)
        {
            Assert.True(probe.Before.Ids[table].SetEquals(after.Ids[table]), "A form table's id set changed after rollback.");
        }
    }

    private Task<ApiHost> StartHttpFaultHostAsync(SqlProxy proxy, Action<WriteStep> observe, CancellationToken ct) =>
        ApiHost.StartAsync(new ApiHostOptions
        {
            Connection = ApiHostConnection.Explicit(_fixture.Database.ProxiedConnectionString(proxy.Port, 5, pooling: false)),
            Configure = builder =>
            {
                var registration = builder.Services.Single(service => service.ServiceType == typeof(DataStoreOptions));
                var factory = registration.ImplementationFactory
                    ?? throw new InvalidOperationException("The API did not register a data store options factory.");
                builder.Services[builder.Services.IndexOf(registration)] =
                    ServiceDescriptor.Singleton(services =>
                    {
                        var original = (DataStoreOptions)factory(services);
                        return new DataStoreOptions
                        {
                            ConnectionString = original.ConnectionString,
                            CommandTimeoutSeconds = original.CommandTimeoutSeconds,
                            AuditSink = original.AuditSink,
                            RollbackFailureSink = original.RollbackFailureSink,
                            WriteObserver = observe,
                        };
                    });
            },
        }, ct);

    private async Task<HttpSaveProbe> PrepareHttpSaveProbeAsync()
    {
        var ct = CancellationToken.None;
        var tables = await ReadFormTablesAsync(ct);
        Assert.True(tables.Pages.Count == 2, "The HTTP save fault test needs both FoodHistory pages.");
        var store = new SqlServerDataStore(new DataStoreOptions { ConnectionString = _fixture.Database.ConnectionString });
        var form = await store.GetFormAsync(tables.ViewId, ct);
        var marker = $"it-{Guid.NewGuid():N}";
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var columns = new string[tables.Pages.Count];
        await using var connection = await _fixture.Database.OpenAsync(ct);
        for (var i = 0; i < tables.Pages.Count; i++)
        {
            var page = tables.Pages[i];
            var field = WritableTextField(PageOf(form, page.PageId), marker.Length, i == 0 ? FirstPageField : null);
            fields.Add(field, marker);
            var catalog = await TestDatabase.GuardAsync(connection, "read the page's column catalog", async () =>
                (await connection.QueryAsync<string>(new CommandDefinition(
                    "SELECT [name] FROM sys.columns WHERE [object_id] = OBJECT_ID(@table)",
                    new { table = Quote(page.Table) }, cancellationToken: ct))).AsList(), ct);
            columns[i] = CatalogSpelling(catalog, field);
        }

        return new HttpSaveProbe(tables, await ReadSnapshotAsync(tables, ct), marker, fields, columns);
    }

    private static Task<string[][]> ReadHttpSaveMarkersAsync(SqlConnection connection, HttpSaveProbe probe) =>
        TestDatabase.GuardAsync(connection, "find the marked page records", async () =>
        {
            var marked = new string[probe.Tables.Pages.Count][];
            for (var i = 0; i < marked.Length; i++)
            {
                var table = Quote(probe.Tables.Pages[i].Table);
                var column = $"[{probe.MarkerColumns[i].Replace("]", "]]", StringComparison.Ordinal)}]";
                marked[i] = (await connection.QueryAsync<string>(new CommandDefinition(
                    $"SELECT [GlobalRecordId] FROM {table} WHERE {column} = @marker", new { marker = probe.Marker }))).ToArray();
            }

            return marked;
        });

    private static async Task PostAndAssertHttpSaveFailureAsync(ApiHost host, HttpSaveProbe probe, bool unknown, CancellationToken ct)
    {
        using var payload = JsonContent.Create(new { values = probe.Fields });
        using var response = await host.Client.PostAsync($"/api/forms/{probe.Tables.ViewId}/records", payload, ct);
        Assert.True((int)response.StatusCode == 503, $"Expected HTTP 503; received {(int)response.StatusCode}.");
        Assert.True(response.Content.Headers.ContentType?.MediaType == "application/problem+json",
            "Expected the problem JSON media type.");
        var hasOutcome = response.Headers.TryGetValues("Save-Outcome", out var outcomes);
        Assert.True(unknown ? hasOutcome && outcomes!.SequenceEqual(["unknown"], StringComparer.Ordinal) : !hasOutcome,
            unknown ? "Expected exactly one Save-Outcome: unknown header." : "A known rollback carried a Save-Outcome header.");

        JsonDocument problem;
        try
        {
            await using var body = await response.Content.ReadAsStreamAsync(ct);
            problem = await JsonDocument.ParseAsync(body, cancellationToken: ct);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("The response was not valid problem JSON.");
        }

        using (problem)
        {
            var root = problem.RootElement;
            static bool HasText(JsonElement root, string name, string expected) =>
                root.TryGetProperty(name, out var member) && member.ValueKind == JsonValueKind.String
                    && member.ValueEquals(expected);
            Assert.True(root.ValueKind == JsonValueKind.Object
                && HasText(root, "code", "database_unavailable"), "Expected problem code database_unavailable.");
            if (unknown)
            {
                Assert.True(HasText(root, "detail", "The database did not confirm the save; reload the record before saving again."),
                    "Expected the unconfirmed-save reload detail.");
            }
        }
    }

    private sealed record HttpSaveProbe(
        FormTables Tables, Snapshot Before, string Marker, IReadOnlyDictionary<string, string> Fields, string[] MarkerColumns);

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

        var ct = CancellationToken.None;
        await CreateSession().WithConnectionAsync(runner =>
            TestDatabase.GuardAsync(runner.Connection, "read the bounded rows", async () =>
            {
                var available = await runner.ExecuteScalarAsync<int>(countSql);
                Assert.True(available > maxRows);

                var rows = await runner.QueryRowsAsync(rowsSql, maxRows: maxRows);
                Assert.Equal(maxRows, rows.Count);
                Assert.Equal(1, await runner.ExecuteScalarAsync<int>("SELECT 1"));

                await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
                    "maxRows", () => runner.QueryRowsAsync(rowsSql, maxRows: 0));
            }, ct), ct);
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
    private Task<FormTables> ReadFormTablesAsync(CancellationToken ct) =>
        _fixture.Database.RunAsync("read the form tables", async connection =>
        {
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
        }, ct);

    // An exact match wins; otherwise exactly one table may match ignoring case.
    private static string CatalogSpelling(IReadOnlyList<string> catalog, string name) =>
        catalog.FirstOrDefault(table => string.Equals(table, name, StringComparison.Ordinal))
        ?? Assert.Single(catalog, table => string.Equals(table, name, StringComparison.OrdinalIgnoreCase));

    private Task<Snapshot> ReadSnapshotAsync(FormTables tables, CancellationToken ct) =>
        _fixture.Database.RunAsync("read the form's record snapshot", async connection =>
        {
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
        }, ct);

    private static int CountInTransaction(
        SqlConnection connection, SqlTransaction transaction, string table, string globalRecordId) =>
        TestDatabase.Guard(connection, "count the record's rows in the write transaction", () =>
            connection.ExecuteScalar<int>(new CommandDefinition(
                $"SELECT COUNT(*) FROM {Quote(table)} WHERE [GlobalRecordId] = @id",
                new { id = globalRecordId },
                transaction)));

    private static async Task<(IReadOnlyDictionary<string, object?> Values, RecordMarker Marker)> MarkedValuesAsync(
        SqlServerDataStore store, FormTables tables, bool bothPages = false)
    {
        var form = await store.GetFormAsync(tables.ViewId, CancellationToken.None);
        var marker = $"it-{Guid.NewGuid():N}";
        var field = WritableTextField(PageOf(form, tables.Pages[0].PageId), marker.Length, FirstPageField);
        var values = new Dictionary<string, object?>(StringComparer.Ordinal) { [field] = marker };
        if (bothPages)
        {
            Assert.Equal(2, tables.Pages.Count);
            var secondValue = marker + "-p3";
            var secondField = WritableTextField(PageOf(form, tables.Pages[1].PageId), secondValue.Length, preferred: null);
            values.Add(secondField, secondValue);
        }

        return (values, new RecordMarker(field, marker));
    }

    private async Task SoftDeleteTestRecordAsync(
        FormTables tables, Snapshot before, RecordMarker marker, string recordId, Exception? primaryFailure)
    {
        var ct = CancellationToken.None;
        try
        {
            var owned = await ReadOwnedRecordAsync(tables, before, marker, recordId, ct);
            if (owned is { RecStatus: not 0 })
            {
                // Cleanup must not run the test's save observer or contribute to its audit assertions.
                var store = new SqlServerDataStore(new DataStoreOptions { ConnectionString = _connectionString });
                Assert.True(await store.SoftDeleteRecordAsync(tables.ViewId, recordId, ct),
                    "The owned record could not be soft-deleted during cleanup.");
            }
        }
        catch (Exception cleanupFailure) when (primaryFailure is not null)
        {
            // Do not replace the test failure or include provider messages in diagnostics.
            primaryFailure.Data["OwnedRecordCleanup"] = cleanupFailure is Xunit.Sdk.XunitException
                ? cleanupFailure.Message
                : $"Owned-record cleanup failed ({cleanupFailure.GetType().Name}).";
        }
    }

    private async Task<OwnedRecord> RequireOwnedRecordAsync(
        FormTables tables, Snapshot before, RecordMarker marker, string recordId, CancellationToken ct) =>
        await ReadOwnedRecordAsync(tables, before, marker, recordId, ct)
        ?? throw new InvalidOperationException("The test's committed base row is missing.");

    private async Task<OwnedRecord?> ReadOwnedRecordAsync(
        FormTables tables, Snapshot before, RecordMarker marker, string recordId, CancellationToken ct)
    {
        const string ownershipFailure = "The test could not prove ownership of the committed record.";
        var previousIds = before.Ids[tables.BaseTable];
        Assert.True(!previousIds.Contains(recordId), ownershipFailure);

        return await _fixture.Database.RunAsync<OwnedRecord?>("check ownership of the stored record", async connection =>
        {
            var rows = (await connection.QueryAsync<(string Id, int UniqueKey, short RecStatus)>(new CommandDefinition(
                $"SELECT [GlobalRecordId], [UniqueKey], [RecStatus] FROM {Quote(tables.BaseTable)} WHERE [GlobalRecordId] = @id",
                new { id = recordId }, cancellationToken: ct))).AsList();
            if (rows.Count == 0)
            {
                return null;
            }

            // Compare the stored id too, so an id alias under the SQL collation cannot bypass the baseline.
            Assert.True(rows.Count == 1 && string.Equals(rows[0].Id, recordId, StringComparison.Ordinal), ownershipFailure);
            var row = rows[0];
            var markers = (await connection.QueryAsync<string?>(new CommandDefinition(
                $"SELECT {QuoteColumn(marker.Field)} FROM {Quote(tables.Pages[0].Table)} WHERE [GlobalRecordId] = @id",
                new { id = recordId }, cancellationToken: ct))).AsList();
            Assert.True(markers.Count == 1 && string.Equals(markers[0], marker.Value, StringComparison.Ordinal), ownershipFailure);
            return new OwnedRecord(row.UniqueKey, row.RecStatus);
        }, ct);
    }

    private static string QuoteColumn(string column) => $"[{column.Replace("]", "]]", StringComparison.Ordinal)}]";

    private const string LastSaveLogonSentinel = "it-last-save-sentinel";
    private static readonly DateTime LastSaveTimeSentinel = new(2001, 2, 3, 4, 5, 6);

    private Task SetLastSaveSentinelsAsync(
        FormTables tables, string id, OwnedRecord owned, bool softDelete, CancellationToken ct) =>
        _fixture.Database.RunAsync("set the stored record's save stamps", async connection =>
        {
            var statusAssignment = softDelete ? "[RecStatus] = @deleted, " : string.Empty;
            var rows = await connection.ExecuteAsync(new CommandDefinition(
                $"UPDATE {Quote(tables.BaseTable)} SET {statusAssignment}[LastSaveLogonName] = @logon, [LastSaveTime] = @time "
                + "WHERE [GlobalRecordId] = @id AND [UniqueKey] = @key",
                new { id, key = owned.UniqueKey, deleted = (short)0, logon = LastSaveLogonSentinel, time = LastSaveTimeSentinel },
                cancellationToken: ct));
            Assert.Equal(1, rows);
        }, ct);

    private Task<IReadOnlyList<RowSnapshot>> ReadStoredRowsAsync(FormTables tables, string id, CancellationToken ct) =>
        _fixture.Database.RunAsync<IReadOnlyList<RowSnapshot>>("read the stored record rows", async connection =>
        {
            var snapshot = new List<RowSnapshot>();
            foreach (var table in tables.AllTables)
            {
                var qualified = Quote(table);
                var columns = (await connection.QueryAsync<string>(new CommandDefinition(
                    "SELECT [name] FROM sys.columns WHERE [object_id] = OBJECT_ID(@table) ORDER BY [column_id]",
                    new { table = qualified }, cancellationToken: ct))).AsList();
                Assert.True(columns.Count > 0, "The catalog did not contain the recorded table's columns.");
                var projection = string.Join(", ", columns.Select(QuoteColumn));
                await using var reader = await connection.ExecuteReaderAsync(new CommandDefinition(
                    $"SELECT {projection} FROM {qualified} WHERE [GlobalRecordId] = @id",
                    new { id }, cancellationToken: ct));
                Assert.True(await reader.ReadAsync(ct), "The snapshot is missing a base or page row.");
                var cells = new Dictionary<string, object?>(StringComparer.Ordinal);
                for (var i = 0; i < columns.Count; i++)
                {
                    cells.Add(columns[i], reader.IsDBNull(i) ? null : reader.GetValue(i));
                }

                Assert.False(await reader.ReadAsync(ct), "The snapshot has duplicate base or page rows.");
                snapshot.Add(new RowSnapshot(table, cells));
            }

            return snapshot;
        }, ct);

    private static void AssertLastSaveSentinels(RowSnapshot row, short expectedStatus)
    {
        Assert.True(Equals(expectedStatus, row.Cells["RecStatus"]), "The base row did not have the expected status.");
        Assert.True(Equals(LastSaveLogonSentinel, row.Cells["LastSaveLogonName"])
            && Equals(LastSaveTimeSentinel, row.Cells["LastSaveTime"]), "The base row did not hold the last-save sentinels.");
    }

    private static void AssertStoredRowsEqual(IReadOnlyList<RowSnapshot> expected, IReadOnlyList<RowSnapshot> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        foreach (var (before, after) in expected.Zip(actual))
        {
            Assert.True(before.Table == after.Table && before.Cells.Count == after.Cells.Count,
                "The snapshot did not contain the same table and column set.");
            foreach (var (column, previousValue) in before.Cells)
            {
                Assert.True(after.Cells.TryGetValue(column, out var currentValue)
                    && StructuralComparisons.StructuralEqualityComparer.Equals(previousValue, currentValue),
                    "A stored base or page column changed during the rejected update.");
            }
        }
    }

    private static IReadOnlyDictionary<string, object?> ChangedValues(IReadOnlyDictionary<string, object?> values) =>
        values.Keys.ToDictionary(field => field, _ => (object?)"updated", StringComparer.Ordinal);

    private static bool HasAuditOperation(LogCapture logs, string recordId, string operation) =>
        logs.InCategory("EpiInfo.Audit").Any(entry => entry.State.GetValueOrDefault("Operation") == operation
            && entry.State.GetValueOrDefault("GlobalRecordId") == recordId);

    private static async Task<T?> ReadResponseJsonAsync<T>(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(cancellationToken: ct);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("The API response did not have the expected JSON shape.");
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

    private sealed record RecordMarker(string Field, string Value);

    private sealed record OwnedRecord(int UniqueKey, short RecStatus);

    private sealed record RowSnapshot(string Table, IReadOnlyDictionary<string, object?> Cells);

    private sealed class UpdateInterleaving(Func<string, CancellationToken, Task> beforeUpdate)
    {
        private string? armedId;
        private int updateCalls;

        public ConcurrentQueue<string> Calls { get; } = new();
        public int UpdateCalls => Volatile.Read(ref updateCalls);

        public void Arm(string id) => Volatile.Write(ref armedId, id);

        public void ObserveRead(string id)
        {
            if (id == Volatile.Read(ref armedId))
            {
                Calls.Enqueue(nameof(IDataStore.GetRecordAsync));
            }
        }

        public async Task BeforeUpdateAsync(string id, CancellationToken ct)
        {
            if (id == Volatile.Read(ref armedId))
            {
                Calls.Enqueue(nameof(IDataStore.UpdateRecordAsync));
                if (Interlocked.Increment(ref updateCalls) == 1)
                {
                    await beforeUpdate(id, ct);
                }
            }
        }
    }

    private sealed class CoordinatedUpdateStore(IDataStore inner, UpdateInterleaving race) : IDataStore
    {
        public Task<IReadOnlyList<FormSummary>> ListFormsAsync(CancellationToken ct) => inner.ListFormsAsync(ct);

        public Task<FormDefinition> GetFormAsync(int viewId, CancellationToken ct) => inner.GetFormAsync(viewId, ct);

        public Task<string?> GetCheckCodeAsync(int viewId, CancellationToken ct) => inner.GetCheckCodeAsync(viewId, ct);

        public Task<int> CountRecordsAsync(int viewId, bool includeDeleted, CancellationToken ct) =>
            inner.CountRecordsAsync(viewId, includeDeleted, ct);

        public Task<ListResponse> ListRecordsAsync(
            int viewId, string? q, bool includeDeleted, int page, int pageSize, CancellationToken ct) =>
            inner.ListRecordsAsync(viewId, q, includeDeleted, page, pageSize, ct);

        public Task<RecordDto?> GetRecordAtAsync(int viewId, int position, bool includeDeleted, CancellationToken ct) =>
            inner.GetRecordAtAsync(viewId, position, includeDeleted, ct);

        public async Task<RecordDto?> GetRecordAsync(int viewId, string globalRecordId, CancellationToken ct)
        {
            var record = await inner.GetRecordAsync(viewId, globalRecordId, ct);
            race.ObserveRead(globalRecordId);
            return record;
        }

        public Task<RecordDto> CreateRecordAsync(int viewId, IReadOnlyDictionary<string, object?> values, CancellationToken ct) =>
            inner.CreateRecordAsync(viewId, values, ct);

        public async Task<RecordDto?> UpdateRecordAsync(
            int viewId, string globalRecordId, IReadOnlyDictionary<string, object?> values, CancellationToken ct)
        {
            await race.BeforeUpdateAsync(globalRecordId, ct);
            return await inner.UpdateRecordAsync(viewId, globalRecordId, values, ct);
        }

        public Task<bool> SoftDeleteRecordAsync(int viewId, string globalRecordId, CancellationToken ct) =>
            inner.SoftDeleteRecordAsync(viewId, globalRecordId, ct);

        public Task<SearchResponse> SearchAsync(int viewId, IReadOnlyList<SearchCriterion> criteria, bool includeDeleted, CancellationToken ct) =>
            inner.SearchAsync(viewId, criteria, includeDeleted, ct);

        public Task PingAsync(CancellationToken ct) => inner.PingAsync(ct);
    }
}
