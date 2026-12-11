using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using Dapper;
using EpiInfo.Data.Sql;
using EpiInfo.Domain.Exceptions;
using Microsoft.Data.SqlClient;
using Xunit;

namespace EpiInfo.Data.Tests;

/// <summary>
/// Database-free tests of the store's one failure rule: which failures become
/// <see cref="DataStoreUnavailableException"/> (503) and which propagate unchanged (500). They cover the error
/// numbers and classes, a refused connection on a closed loopback port and its error facts, a missing connection
/// string, an open-time configuration error and entry cancellation. They also cover the session's connection policy,
/// pool admission and transaction workers, and verify that runner statements do not enter Dapper's per-statement cache.
/// </summary>
/// <remarks>
/// No test reads, asserts on or prints the text of a provider exception, which can quote statement text,
/// object names or values: provider failures are judged by type, identity, number and class only.
/// </remarks>
public sealed class SqlFailureClassifierTests
{
    // Nothing listens on port 1 of the loopback interface, so opening fails with no SQL Server running.
    private const string ClosedLoopbackDataSource = "127.0.0.1,1";
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(30);

    // The class is an int and cast at the call: InlineData carries int literals, and the rule takes a byte.
    [Theory]
    [InlineData(-2, 11)]      // command or connection timeout
    [InlineData(1205, 13)]    // deadlock victim
    [InlineData(18456, 14)]   // login failed
    [InlineData(4060, 11)]    // database cannot be opened
    [InlineData(50000, 20)]   // class 20 or above is enough on its own
    [InlineData(50000, 21)]
    [InlineData(50000, 25)]
    public void IsUnavailable_is_true_for_an_availability_error_after_open(int number, int errorClass)
    {
        Assert.True(SqlFailureClassifier.IsUnavailable(number, (byte)errorClass, duringOpen: false));
    }

    [Theory]
    [InlineData(0, 20)]       // unreachable server: the provider can report number 0
    [InlineData(0, 11)]
    [InlineData(547, 16)]     // a number that is ordinary after open
    [InlineData(53, 20)]      // named pipes provider: could not open a connection
    [InlineData(10061, 11)]   // connection refused
    public void IsUnavailable_is_true_for_any_error_raised_while_opening(int number, int errorClass)
    {
        Assert.True(SqlFailureClassifier.IsUnavailable(number, (byte)errorClass, duringOpen: true));
    }

    [Theory]
    [InlineData(547, 16)]     // constraint violation
    [InlineData(2627, 14)]    // duplicate key
    [InlineData(208, 16)]     // invalid object name
    [InlineData(8152, 16)]    // string or binary data would be truncated
    [InlineData(229, 14)]     // permission denied by SQL Server: propagates unchanged
    [InlineData(0, 19)]       // class 19 is below the fatal range
    public void IsUnavailable_is_false_for_an_ordinary_error_after_open(int number, int errorClass)
    {
        Assert.False(SqlFailureClassifier.IsUnavailable(number, (byte)errorClass, duringOpen: false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Classify_wraps_a_timeout_with_a_known_outcome(bool duringOpen)
    {
        var timeout = new TimeoutException();

        var unavailable = Assert.IsType<DataStoreUnavailableException>(SqlFailureClassifier.Classify(timeout, duringOpen));
        Assert.Same(timeout, unavailable.InnerException);
        Assert.False(unavailable.OutcomeUnknown);
    }

    [Theory]
    [InlineData(typeof(InvalidOperationException), 2000, true)]
    [InlineData(typeof(InvalidOperationException), 2020, true)]
    [InlineData(typeof(InvalidOperationException), 1950, true)]
    [InlineData(typeof(InvalidOperationException), 1949, false)]
    [InlineData(typeof(InvalidOperationException), 0, false)]
    [InlineData(typeof(ObjectDisposedException), 2000, false)]
    [InlineData(typeof(ArgumentException), 2000, false)]
    [InlineData(typeof(TimeoutException), 2000, false)]
    [InlineData(null, 2000, false)]
    public void Provider_acquisition_timeout_requires_an_exact_type_at_the_connect_timeout_bound(
        Type? failureType, int elapsedMilliseconds, bool expected)
    {
        Exception? failure = failureType == typeof(ObjectDisposedException)
            ? new ObjectDisposedException("test connection")
            : failureType is null ? null : (Exception)Activator.CreateInstance(failureType)!;

        Assert.Equal(expected, SqlSession.IsProviderAcquisitionTimeout(failure, TimeSpan.FromMilliseconds(elapsedMilliseconds), 2));
    }

    [Theory]
    // The failure a write observer forces between two statements propagates unchanged (SC-7).
    [InlineData(typeof(InvalidOperationException), false)]
    // The provider raises this type while opening for both a pool-wait time-out and options that parse to nothing,
    // and provider text is never read to tell them apart.
    [InlineData(typeof(InvalidOperationException), true)]
    // Cancellation is never a 503.
    [InlineData(typeof(OperationCanceledException), false)]
    [InlineData(typeof(OperationCanceledException), true)]
    // Only SQL Server provider exceptions and TimeoutException are classified, even while opening.
    [InlineData(typeof(ArgumentException), true)]
    [InlineData(typeof(FormNotFoundException), false)]
    [InlineData(typeof(RecordDeletedException), false)]
    public void Classify_returns_a_failure_that_is_not_an_availability_failure_unchanged(Type failureType, bool duringOpen)
    {
        var failure = (Exception)Activator.CreateInstance(failureType)!;

        Assert.Same(failure, SqlFailureClassifier.Classify(failure, duringOpen));
    }

    [Fact]
    public void Classify_returns_an_unconfirmed_commit_unchanged_so_its_unknown_outcome_survives()
    {
        var unconfirmed = new DataStoreUnavailableException(new TimeoutException(), outcomeUnknown: true);

        var classified = SqlFailureClassifier.Classify(unconfirmed, duringOpen: false);

        Assert.Same(unconfirmed, classified);
        Assert.True(unconfirmed.OutcomeUnknown);
    }

    [Fact]
    public void MissingConnectionString_is_unavailable_with_a_fixed_message_and_a_known_outcome()
    {
        var unavailable = SqlFailureClassifier.MissingConnectionString();

        Assert.False(unavailable.OutcomeUnknown);
        Assert.Null(unavailable.InnerException);
        AssertHoldsNoConnectionText(unavailable.Message, "Server=", "Data Source", "Password");
    }

    [Fact(Timeout = 60000)]
    public async Task PingAsync_on_a_closed_loopback_port_is_unavailable_with_a_fixed_message()
    {
        var connectionString = ClosedPortConnectionString();
        var store = new SqlServerDataStore(new DataStoreOptions { ConnectionString = connectionString });

        var unavailable = await CaptureAsync<DataStoreUnavailableException>(() => store.PingAsync(CancellationToken.None));

        Assert.False(unavailable.OutcomeUnknown);
        Assert.IsType<SqlException>(unavailable.InnerException);
        AssertHoldsNoConnectionText(unavailable.Message, connectionString, "127.0.0.1", "Server=", "probe");
    }

    [Fact(Timeout = 60000)]
    public async Task A_refused_open_is_classified_and_its_sql_error_facts_are_preserved()
    {
        await using var connection = new SqlConnection(ClosedPortConnectionString());

        var refused = await CaptureAsync<SqlException>(() => connection.OpenAsync(CancellationToken.None));
        var expectedFacts = new SqlErrorFacts(refused.Number, refused.Class);

        Assert.True(SqlFailureClassifier.IsUnavailable(refused.Number, refused.Class, duringOpen: true));
        var unavailable = Assert.IsType<DataStoreUnavailableException>(SqlFailureClassifier.Classify(refused, duringOpen: true));
        Assert.True(ReferenceEquals(refused, unavailable.InnerException),
            "The classified failure does not preserve the original cause.");
        Assert.False(unavailable.OutcomeUnknown);

        var wrapped = new InvalidOperationException(null, new InvalidOperationException(null, refused));
        Assert.Equal(expectedFacts, SqlErrorFacts.FromException(refused));
        Assert.Equal(expectedFacts, SqlErrorFacts.FromException(wrapped));
    }

    [Fact]
    public void Sql_error_facts_are_absent_without_a_provider_exception()
    {
        var failure = new DataStoreUnavailableException(new TimeoutException());

        Assert.Null(SqlErrorFacts.FromException(failure));
    }

    // Construction must succeed, because the API starts without a connection string; every call then fails
    // before any connection is attempted, so no inner exception exists.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Every_call_without_a_connection_string_is_unavailable(string? connectionString)
    {
        var store = new SqlServerDataStore(new DataStoreOptions { ConnectionString = connectionString });

        var ping = await CaptureAsync<DataStoreUnavailableException>(() => store.PingAsync(CancellationToken.None));
        var list = await CaptureAsync<DataStoreUnavailableException>(() => store.ListFormsAsync(CancellationToken.None));

        foreach (var unavailable in new[] { ping, list })
        {
            Assert.False(unavailable.OutcomeUnknown);
            Assert.Null(unavailable.InnerException);
        }
    }

    [Theory]
    [InlineData(";")]
    [InlineData(" ;; ")]
    public async Task WithConnectionAsync_preserves_an_open_time_configuration_error(string connectionString)
    {
        var session = new SqlSession(new DataStoreOptions { ConnectionString = connectionString });
        var workInvoked = false;

        await CaptureAsync<InvalidOperationException>(() => session.WithConnectionAsync(_ =>
        {
            workInvoked = true;
            return Task.CompletedTask;
        }, CancellationToken.None));

        Assert.False(workInvoked);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("   ", false)]
    [InlineData(null, true)]
    public async Task Already_cancelled_call_throws_before_running_work(string? connectionString, bool useClosedPort)
    {
        if (useClosedPort)
        {
            connectionString = ClosedPortConnectionString();
        }

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var session = new SqlSession(new DataStoreOptions { ConnectionString = connectionString });
        var workRan = false;

        var failure = await Assert.ThrowsAsync<OperationCanceledException>(() => session.WithConnectionAsync(
            _ =>
            {
                workRan = true;
                return Task.FromResult(1);
            },
            cancellation.Token));

        Assert.Equal(cancellation.Token, failure.CancellationToken);
        Assert.False(workRan);
    }

    [Fact]
    public async Task Transaction_operation_uses_a_background_thread_and_does_not_run_its_awaiter_there()
    {
        using var release = new ManualResetEventSlim();
        var operation = SqlTransactionWorker.RunAsync(() =>
        {
            WaitForRelease(release);
            return Thread.CurrentThread;
        }, CancellationToken.None);

        static async Task<(Thread Worker, Thread Continuation)> ObserveAsync(Task<Thread> pending)
        {
            var worker = await pending.ConfigureAwait(false);
            return (worker, Thread.CurrentThread);
        }

        // Register the real await continuation before allowing the worker to complete the task.
        var observation = ObserveAsync(operation);
        release.Set();
        var (worker, continuation) = await observation.WaitAsync(Watchdog);

        Assert.True(worker.IsBackground);
        Assert.False(worker.IsThreadPoolThread);
        Assert.NotSame(worker, continuation);
    }

    [Fact]
    public async Task Transaction_concurrency_is_bounded_and_a_cancelled_queued_operation_never_runs()
    {
        using var cancellation = new CancellationTokenSource();
        var workerCount = SqlTransactionWorker.WorkerCount;
        using var release = new SemaphoreSlim(0, workerCount);
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = 0;
        var blockers = new Task[workerCount];
        for (var i = 0; i < blockers.Length; i++)
        {
            blockers[i] = SqlTransactionWorker.RunAsync(() =>
            {
                if (Interlocked.Increment(ref active) == workerCount)
                {
                    allStarted.SetResult();
                }

                try
                {
                    if (!release.Wait(Watchdog))
                    {
                        throw new TimeoutException("The test did not release the transaction worker.");
                    }
                }
                finally
                {
                    Interlocked.Decrement(ref active);
                }
            }, CancellationToken.None);
        }

        var permitsGranted = 0;
        var cancelledRuns = 0;
        try
        {
            await allStarted.Task.WaitAsync(Watchdog);
            var cancelled = SqlTransactionWorker.RunAsync(
                () => Interlocked.Increment(ref cancelledRuns), cancellation.Token);
            var next = SqlTransactionWorker.RunAsync(() => Volatile.Read(ref active) + 1, CancellationToken.None);

            cancellation.Cancel();
            var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(Watchdog));
            Assert.Equal(cancellation.Token, failure.CancellationToken);
            Assert.False(next.IsCompleted);

            // The cancelled item has been removed, so the released worker can take the next operation.
            release.Release();
            permitsGranted = 1;
            Assert.Equal(workerCount, await next.WaitAsync(Watchdog));
            Assert.Equal(0, Volatile.Read(ref cancelledRuns));
        }
        finally
        {
            release.Release(workerCount - permitsGranted);
            await Task.WhenAll(blockers).WaitAsync(Watchdog);
        }
    }

    [Fact]
    public async Task Cancelling_queued_transaction_operations_immediately_frees_their_slots()
    {
        const int pendingCount = 8;
        var workerCount = SqlTransactionWorker.WorkerCount;
        using var release = new SemaphoreSlim(0, workerCount);
        using var cancellation = new CancellationTokenSource();
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockers = OccupyTransactionWorkers(release, allStarted);
        var runs = 0;
        var permitsGranted = 0;
        try
        {
            await allStarted.Task.WaitAsync(Watchdog);
            var priorCount = SqlTransactionWorker.QueuedCount;
            var queued = Enumerable.Range(0, pendingCount).Select(_ =>
                SqlTransactionWorker.RunAsync(() => Interlocked.Increment(ref runs), cancellation.Token)).ToArray();
            Assert.Equal(priorCount + pendingCount, SqlTransactionWorker.QueuedCount);

            cancellation.Cancel();
            Assert.Equal(priorCount, SqlTransactionWorker.QueuedCount);
            foreach (var item in queued)
            {
                var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => item.WaitAsync(Watchdog));
                Assert.Equal(cancellation.Token, failure.CancellationToken);
            }

            var next = SqlTransactionWorker.RunAsync(() => Volatile.Read(ref runs), CancellationToken.None);
            Assert.False(next.IsCompleted);
            release.Release();
            permitsGranted = 1;
            Assert.Equal(0, await next.WaitAsync(Watchdog));
        }
        finally
        {
            cancellation.Cancel();
            release.Release(workerCount - permitsGranted);
            await Task.WhenAll(blockers).WaitAsync(Watchdog);
        }

        Assert.Equal(0, Volatile.Read(ref runs));
    }

    [Fact]
    public async Task A_full_transaction_queue_rejects_ordinary_work_but_services_cleanup_first()
    {
        var workerCount = SqlTransactionWorker.WorkerCount;
        using var release = new SemaphoreSlim(0, workerCount);
        using var releaseCleanup = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var lease = SqlTransactionWorker.AcquireTransactionLease();
        var blockers = OccupyTransactionWorkers(release, allStarted);
        Task[] fillers = [];
        Task cleanup = Task.CompletedTask;
        var permitsGranted = 0;
        var fillerRuns = 0;
        var rejectedRuns = 0;
        try
        {
            await allStarted.Task.WaitAsync(Watchdog);
            Assert.Equal(0, SqlTransactionWorker.QueuedCount);
            fillers = [.. Enumerable.Range(0, SqlTransactionWorker.QueueCapacity).Select(_ =>
                SqlTransactionWorker.RunAsync(() => Interlocked.Increment(ref fillerRuns), cancellation.Token))];
            Assert.Equal(SqlTransactionWorker.QueueCapacity, SqlTransactionWorker.QueuedCount);

            Task[] rejected =
            [
                SqlTransactionWorker.RunAsync(() => Interlocked.Increment(ref rejectedRuns), cancellation.Token),
                SqlTransactionWorker.RunAsync(() => { Interlocked.Increment(ref rejectedRuns); }, cancellation.Token),
            ];
            foreach (var task in rejected)
            {
                var failure = await CaptureAsync<DataStoreUnavailableException>(() => task.WaitAsync(Watchdog));
                Assert.False(failure.OutcomeUnknown);
                Assert.IsType<SqlTransactionQueueFullException>(failure.InnerException);
                Assert.Equal(DataStoreUnavailableException.DefaultMessage, failure.Message);
            }

            cleanup = lease.RunCleanupAsync(() =>
            {
                cleanupStarted.SetResult();
                WaitForRelease(releaseCleanup);
            });
            Assert.Equal(SqlTransactionWorker.QueueCapacity + 1, SqlTransactionWorker.QueuedCount);
            release.Release();
            permitsGranted = 1;
            await cleanupStarted.Task.WaitAsync(Watchdog);
            Assert.Equal(SqlTransactionWorker.QueueCapacity, SqlTransactionWorker.QueuedCount);
            Assert.Equal(0, Volatile.Read(ref fillerRuns));

            cancellation.Cancel();
            Assert.All(fillers, filler => Assert.True(filler.IsCanceled));
            Assert.Equal(0, SqlTransactionWorker.QueuedCount);
            var admitted = SqlTransactionWorker.RunAsync(() => 42, CancellationToken.None);
            Assert.Equal(1, SqlTransactionWorker.QueuedCount);
            Assert.False(admitted.IsCompleted);
            releaseCleanup.Set();
            Assert.Equal(42, await admitted.WaitAsync(Watchdog));
        }
        finally
        {
            cancellation.Cancel();
            releaseCleanup.Set();
            release.Release(workerCount - permitsGranted);
            await Task.WhenAll(blockers.Append(cleanup)).WaitAsync(Watchdog);
        }

        Assert.Equal(0, Volatile.Read(ref rejectedRuns));
        Assert.Equal(0, Volatile.Read(ref fillerRuns));
    }

    [Fact]
    public async Task Live_transaction_leases_bound_cleanup_and_each_returns_one_slot()
    {
        var priorCount = SqlTransactionWorker.LiveTransactionCount;
        var leases = new List<SqlTransactionWorker.TransactionLease>(SqlTransactionWorker.TransactionCapacity);
        try
        {
            for (var i = 0; i < SqlTransactionWorker.TransactionCapacity; i++)
            {
                leases.Add(SqlTransactionWorker.AcquireTransactionLease());
            }

            Assert.Equal(SqlTransactionWorker.TransactionCapacity, SqlTransactionWorker.LiveTransactionCount);
            var failure = Assert.Throws<DataStoreUnavailableException>(() =>
            {
                using var unexpected = SqlTransactionWorker.AcquireTransactionLease();
            });
            Assert.False(failure.OutcomeUnknown);
            Assert.IsType<SqlTransactionQueueFullException>(failure.InnerException);
            Assert.Equal(DataStoreUnavailableException.DefaultMessage, failure.Message);

            var workerCount = SqlTransactionWorker.WorkerCount;
            using var release = new SemaphoreSlim(0, workerCount);
            using var cancellation = new CancellationTokenSource();
            var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var blockers = OccupyTransactionWorkers(release, allStarted);
            var cleanup = new List<Task>(leases.Count);
            var cleanupRuns = 0;
            void CountCleanup() => Interlocked.Increment(ref cleanupRuns);

            try
            {
                await allStarted.Task.WaitAsync(Watchdog);
                var fillers = Enumerable.Range(0, SqlTransactionWorker.QueueCapacity).Select(_ =>
                    SqlTransactionWorker.RunAsync(static () =>
                        throw new InvalidOperationException("A filler ran before it was cancelled."), cancellation.Token)).ToArray();
                Assert.Equal(SqlTransactionWorker.QueueCapacity, SqlTransactionWorker.QueuedCount);

                foreach (var lease in leases)
                {
                    cleanup.Add(lease.RunCleanupAsync(CountCleanup));
                }

                Assert.Throws<InvalidOperationException>(() => { _ = leases[0].RunCleanupAsync(CountCleanup); });
                Assert.Equal(SqlTransactionWorker.QueueCapacity + SqlTransactionWorker.TransactionCapacity,
                    SqlTransactionWorker.QueuedCount);
                leases[0].Dispose();
                leases[0].Dispose();
                Assert.Equal(SqlTransactionWorker.TransactionCapacity, SqlTransactionWorker.LiveTransactionCount);

                cancellation.Cancel();
                Assert.All(fillers, filler => Assert.True(filler.IsCanceled));
            }
            finally
            {
                cancellation.Cancel();
                release.Release(workerCount);
                await Task.WhenAll(blockers.Concat(cleanup)).WaitAsync(Watchdog);
            }

            Assert.Equal(SqlTransactionWorker.TransactionCapacity, cleanupRuns);
            Assert.Equal(SqlTransactionWorker.TransactionCapacity - 1, SqlTransactionWorker.LiveTransactionCount);
            leases.Add(SqlTransactionWorker.AcquireTransactionLease());
            Assert.Throws<DataStoreUnavailableException>(() =>
            {
                using var unexpected = SqlTransactionWorker.AcquireTransactionLease();
            });
        }
        finally
        {
            foreach (var lease in leases)
            {
                lease.Dispose();
            }
        }

        Assert.Equal(priorCount, SqlTransactionWorker.LiveTransactionCount);
    }

    [Fact]
    public async Task Cancelling_a_started_transaction_operation_does_not_abandon_it()
    {
        using var release = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = SqlTransactionWorker.RunAsync(() =>
        {
            started.SetResult();
            WaitForRelease(release);
            return 42;
        }, cancellation.Token);

        try
        {
            await started.Task.WaitAsync(Watchdog);
            cancellation.Cancel();
            Assert.False(operation.IsCompleted);
        }
        finally
        {
            release.Set();
            await operation.WaitAsync(Watchdog);
        }

        Assert.Equal(42, await operation);
    }

    [Fact]
    public async Task Transaction_operation_propagates_its_exception()
    {
        var failure = new InvalidOperationException("Transaction worker test failure.");
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SqlTransactionWorker.RunAsync(() => throw failure, CancellationToken.None).WaitAsync(Watchdog));

        Assert.Same(failure, thrown);
    }

    [Theory]
    [InlineData(nameof(SqlCommandRunner.QueryRowsAsync))]
    [InlineData(nameof(SqlCommandRunner.QueryRowSetsAsync))]
    [InlineData(nameof(SqlCommandRunner.QueryAsync))]
    [InlineData(nameof(SqlCommandRunner.QuerySingleOrDefaultAsync))]
    [InlineData(nameof(SqlCommandRunner.ExecuteScalarAsync))]
    [InlineData(nameof(SqlCommandRunner.ExecuteAsync))]
    public async Task Parameterized_statements_do_not_enter_the_cache(string method)
    {
        var settings = new DbConnectionStringBuilder
        {
            ["Data Source"] = ClosedLoopbackDataSource,
            ["Initial Catalog"] = "EpiRehearsal",
            ["User ID"] = "probe",
            ["Connect Timeout"] = 1,
            ["Connect Retry Count"] = 0,
            ["Encrypt"] = true,
            ["TrustServerCertificate"] = true,
            ["Pooling"] = false,
        };
        await using var connection = new SqlConnection(settings.ConnectionString);
        var runner = new SqlCommandRunner(connection, transaction: null, new DataStoreOptions(), CancellationToken.None);
        var sql = $"SELECT @value /* {Guid.NewGuid():N} */";
        var parameters = new DbParameters().Add("value", 1, DbType.Int32);

        // Dapper looks up the parameter reader before opening the connection, so no SQL Server is needed.
        var error = await Record.ExceptionAsync(() => method switch
        {
            nameof(SqlCommandRunner.QueryRowsAsync) => runner.QueryRowsAsync(sql, parameters),
            nameof(SqlCommandRunner.QueryRowSetsAsync) => runner.QueryRowSetsAsync(sql, parameters),
            nameof(SqlCommandRunner.QueryAsync) => runner.QueryAsync<int>(sql, parameters),
            nameof(SqlCommandRunner.QuerySingleOrDefaultAsync) => runner.QuerySingleOrDefaultAsync<int>(sql, parameters),
            nameof(SqlCommandRunner.ExecuteScalarAsync) => runner.ExecuteScalarAsync<int>(sql, parameters),
            nameof(SqlCommandRunner.ExecuteAsync) => runner.ExecuteAsync(sql, parameters),
            _ => throw new ArgumentOutOfRangeException(nameof(method)),
        });

        Assert.IsType<SqlException>(error);
        Assert.Empty(SqlMapper.GetCachedSQL().Where(entry => entry.Item2 == sql).Select(entry => entry.Item2));
    }

    [Theory]
    [InlineData(null, 30, null, null, "NeverBlock")]
    [InlineData(null, 2, 2, null, "NeverBlock")]
    [InlineData(7, 30, 7, null, "NeverBlock")]
    [InlineData(30, 30, 30, "Auto", "Auto")]
    [InlineData(60, 30, 30, "AlwaysBlock", "AlwaysBlock")]
    public void Connection_options_keep_shorter_timeouts_and_explicit_pool_policy(
        int? suppliedSeconds, int commandSeconds, int? effectiveSeconds, string? poolPolicy, string effectivePoolPolicy)
    {
        var input = new DbConnectionStringBuilder { ["Data Source"] = "test-host" };
        if (suppliedSeconds is not null)
        {
            input["Connect Timeout"] = suppliedSeconds.Value;
        }

        if (poolPolicy is not null)
        {
            input["Pool Blocking Period"] = poolPolicy;
        }

        var effective = new DbConnectionStringBuilder
        {
            ConnectionString = SqlSession.NormalizeConnectionString(input.ConnectionString, commandSeconds),
        };

        if (effectiveSeconds is null)
        {
            // Omitting the key preserves the provider's 15-second default, rather than overriding it.
            Assert.False(effective.ContainsKey("Connect Timeout"));
        }
        else
        {
            Assert.Equal(effectiveSeconds.Value.ToString(CultureInfo.InvariantCulture), effective["Connect Timeout"]);
        }

        Assert.Equal(effectivePoolPolicy, effective["Pool Blocking Period"]);
    }

    [Theory]
    [InlineData(null, 30, null, 5, PoolBlockingPeriod.NeverBlock)]
    [InlineData(2, 30, null, 2, PoolBlockingPeriod.NeverBlock)]
    [InlineData(12, 3, PoolBlockingPeriod.AlwaysBlock, 3, PoolBlockingPeriod.AlwaysBlock)]
    public void Connection_probe_disables_pooling_and_honors_both_timeout_caps(
        int? connectSeconds, int commandSeconds, PoolBlockingPeriod? poolPolicy, int effectiveSeconds,
        PoolBlockingPeriod effectivePoolPolicy)
    {
        var input = new SqlConnectionStringBuilder { DataSource = "test-host", InitialCatalog = "test-database", Pooling = true };
        if (connectSeconds is not null)
        {
            input.ConnectTimeout = connectSeconds.Value;
        }

        if (poolPolicy is not null)
        {
            input.PoolBlockingPeriod = poolPolicy.Value;
        }

        var options = new DataStoreOptions
        {
            ConnectionString = input.ConnectionString,
            CommandTimeoutSeconds = commandSeconds,
            AuditSink = _ => throw new InvalidOperationException(),
            RollbackFailureSink = _ => throw new InvalidOperationException(),
            ConnectionReleaseObserver = () => throw new InvalidOperationException(),
            WriteObserver = _ => throw new InvalidOperationException(),
        };

        var probeOptions = SqlServerDataStore.CreateConnectionProbeOptions(options, maxConnectTimeoutSeconds: 5);
        var effective = new SqlConnectionStringBuilder(probeOptions.ConnectionString);

        Assert.Equal(input.DataSource, effective.DataSource);
        Assert.Equal(input.InitialCatalog, effective.InitialCatalog);
        Assert.False(effective.Pooling);
        Assert.Equal(effectiveSeconds, effective.ConnectTimeout);
        Assert.Equal(effectivePoolPolicy, effective.PoolBlockingPeriod);
        Assert.Equal(commandSeconds, probeOptions.CommandTimeoutSeconds);
        Assert.Null(probeOptions.AuditSink);
        Assert.Null(probeOptions.RollbackFailureSink);
        Assert.Null(probeOptions.ConnectionReleaseObserver);
        Assert.Null(probeOptions.WriteObserver);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Connection_probe_cannot_open_with_a_missing_connection_string(string? connectionString)
    {
        var probe = SqlServerDataStore.CreateConnectionProbe(
            new DataStoreOptions { ConnectionString = connectionString }, maxConnectTimeoutSeconds: 5);

        var failure = await CaptureAsync<DataStoreUnavailableException>(() => probe.PingAsync(CancellationToken.None));

        Assert.Null(failure.InnerException);
    }

    [Theory]
    [InlineData("Data Source=test-host;Connect Timeout=0", typeof(InvalidOperationException))]
    [InlineData("Data Source=test-host;Unsupported test option=value", typeof(ArgumentException))]
    [InlineData(" ;; ", typeof(InvalidOperationException))]
    public void Connection_probe_rejects_unusable_provider_settings(string connectionString, Type exceptionType)
    {
        var options = new DataStoreOptions { ConnectionString = connectionString };

        var failure = Assert.Throws(exceptionType, () =>
            SqlServerDataStore.CreateConnectionProbe(options, maxConnectTimeoutSeconds: 5));

        AssertHoldsNoConnectionText(failure.Message, connectionString, "test-host", "Unsupported test option");
        Assert.Null(failure.InnerException);
    }

    [Fact]
    public void Connection_probe_requires_options() =>
        Assert.Throws<ArgumentNullException>("options", () =>
            SqlServerDataStore.CreateConnectionProbe(null!, maxConnectTimeoutSeconds: 5));

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Connection_probe_requires_a_positive_connect_timeout_cap(int maxConnectTimeoutSeconds) =>
        Assert.Throws<ArgumentOutOfRangeException>(nameof(maxConnectTimeoutSeconds), () =>
            SqlServerDataStore.CreateConnectionProbe(new DataStoreOptions(), maxConnectTimeoutSeconds));

    [Theory]
    [InlineData("Connect Timeout")]
    [InlineData("Connection Timeout")]
    public async Task Zero_connect_timeout_is_rejected_on_every_call_before_work(string timeoutKeyword)
    {
        const string source = "configured-test-host";
        var input = new DbConnectionStringBuilder { ["Data Source"] = source, [timeoutKeyword] = 0 };
        var session = new SqlSession(new DataStoreOptions { ConnectionString = input.ConnectionString });
        var workCalls = 0;

        for (var i = 0; i < 2; i++)
        {
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => session.WithConnectionAsync(_ =>
            {
                workCalls++;
                return Task.CompletedTask;
            }, CancellationToken.None));

            Assert.Equal("Connect Timeout must be at least one second.", failure.Message);
            Assert.DoesNotContain(source, failure.Message, StringComparison.Ordinal);
            Assert.Null(failure.InnerException);
        }

        Assert.Equal(0, workCalls);
    }

    [Fact]
    public async Task Invalid_connection_keyword_keeps_the_configuration_failure_without_quoting_the_input()
    {
        var input = new DbConnectionStringBuilder { ["unrecognized test option"] = "test-value" };
        var session = new SqlSession(new DataStoreOptions { ConnectionString = input.ConnectionString });

        var failure = await Assert.ThrowsAsync<ArgumentException>(() => session.WithConnectionAsync(
            _ => Task.CompletedTask, CancellationToken.None));

        Assert.Equal("The SQL Server connection string is invalid.", failure.Message);
        Assert.Null(failure.InnerException);
    }

    [Theory]
    [InlineData(1, 1, 30, 1)]
    [InlineData(3, 15, 2, 2)]
    public async Task Full_pool_waits_for_the_effective_connect_timeout_and_reuses_a_released_slot(
        int capacity, int connectSeconds, int commandSeconds, int effectiveSeconds)
    {
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = ClosedLoopbackDataSource,
            ApplicationName = $"pool-admission-{Guid.NewGuid():N}",
            MaxPoolSize = capacity,
            ConnectTimeout = connectSeconds,
        };
        var admission = Assert.IsType<ConnectionAdmission>(AdmissionFor(builder.ConnectionString, commandSeconds));
        var acquired = 0;
        try
        {
            for (; acquired < capacity; acquired++)
            {
                await admission.EnterAsync(CancellationToken.None);
            }

            var timer = Stopwatch.StartNew();
            var pending = admission.EnterAsync(CancellationToken.None);
            Assert.False(pending.IsCompleted);
            var timeout = await CaptureAsync<TimeoutException>(() => pending.WaitAsync(Watchdog));
            Assert.InRange(timer.Elapsed.TotalSeconds, effectiveSeconds - 0.2, effectiveSeconds + 4);
            AssertHoldsNoConnectionText(timeout.Message, ClosedLoopbackDataSource, builder.ApplicationName);

            admission.Release();
            acquired--;
            await admission.EnterAsync(CancellationToken.None);
            acquired++;
        }
        finally
        {
            for (var i = 0; i < acquired; i++)
            {
                admission.Release();
            }
        }
    }

    [Fact]
    public void Pooling_disabled_bypasses_admission()
    {
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = ClosedLoopbackDataSource,
            ApplicationName = $"pool-admission-{Guid.NewGuid():N}",
            Pooling = false,
            MaxPoolSize = 1,
        };

        Assert.Null(AdmissionFor(builder.ConnectionString));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Pool_admission_shares_only_the_same_normalized_string(bool changeApplicationNameCase)
    {
        var appName = $"pool-admission-{Guid.NewGuid():N}";
        var secondName = changeApplicationNameCase ? appName.ToUpperInvariant() : appName;
        var first = Assert.IsType<ConnectionAdmission>(AdmissionFor($"Data Source={ClosedLoopbackDataSource};Application Name={appName}"));
        var second = Assert.IsType<ConnectionAdmission>(AdmissionFor($"Server={ClosedLoopbackDataSource};Application Name={secondName}"));

        Assert.Equal(!changeApplicationNameCase, ReferenceEquals(first, second));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(int.MaxValue)]
    public async Task Cancelling_a_queued_pool_wait_preserves_the_token_and_leaves_the_slot_available(int connectSeconds)
    {
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = ClosedLoopbackDataSource,
            ApplicationName = $"pool-admission-{Guid.NewGuid():N}",
            MaxPoolSize = 1,
            ConnectTimeout = connectSeconds,
        };
        var admission = Assert.IsType<ConnectionAdmission>(AdmissionFor(builder.ConnectionString, connectSeconds));
        using var cancellation = new CancellationTokenSource();
        await admission.EnterAsync(CancellationToken.None);
        try
        {
            var pending = admission.EnterAsync(cancellation.Token);
            Assert.False(pending.IsCompleted);
            cancellation.Cancel();
            var failure = await CaptureAsync<OperationCanceledException>(() => pending.WaitAsync(Watchdog));
            Assert.Equal(cancellation.Token, failure.CancellationToken);
        }
        finally
        {
            admission.Release();
        }

        await admission.EnterAsync(CancellationToken.None).WaitAsync(Watchdog);
        admission.Release();
    }

    [Fact]
    public async Task An_open_failure_returns_the_slot_to_the_pool()
    {
        var builder = new SqlConnectionStringBuilder(ClosedPortConnectionString())
        {
            ApplicationName = $"pool-admission-{Guid.NewGuid():N}",
            Pooling = true,
            MaxPoolSize = 1,
            ConnectTimeout = 1,
        };
        var session = new SqlSession(new DataStoreOptions { ConnectionString = builder.ConnectionString });
        for (var i = 0; i < 2; i++)
        {
            var failure = await CaptureAsync<DataStoreUnavailableException>(() =>
                session.WithConnectionAsync(_ => Task.CompletedTask, CancellationToken.None).WaitAsync(Watchdog));
            // The second call must also reach SqlClient, not time out waiting for a leaked slot.
            Assert.IsAssignableFrom<DbException>(failure.InnerException);
        }
    }

    private static ConnectionAdmission? AdmissionFor(string connectionString, int commandTimeout = 30)
    {
        using var connection = new SqlConnection(SqlSession.NormalizeConnectionString(connectionString, commandTimeout));
        return ConnectionAdmission.ForConnection(connection);
    }

    private static Task[] OccupyTransactionWorkers(SemaphoreSlim release, TaskCompletionSource allStarted)
    {
        var workerCount = SqlTransactionWorker.WorkerCount;
        var remaining = workerCount;
        return [.. Enumerable.Range(0, workerCount).Select(_ => SqlTransactionWorker.RunAsync(() =>
        {
            if (Interlocked.Decrement(ref remaining) == 0)
            {
                allStarted.SetResult();
            }

            if (!release.Wait(Watchdog))
            {
                throw new TimeoutException("The test did not release the transaction worker.");
            }
        }, CancellationToken.None))];
    }

    private static void WaitForRelease(ManualResetEventSlim release)
    {
        if (!release.Wait(Watchdog))
        {
            throw new TimeoutException("The test did not release the transaction worker.");
        }
    }

    // Built only through the builder and with no credential: the connection is refused before any login, and the
    // repository's secret scan admits no credential literal. Pooling is off, so a failed attempt starts no pool
    // blocking period that could carry into the next test.
    private static string ClosedPortConnectionString() =>
        new DbConnectionStringBuilder
        {
            ["Data Source"] = ClosedLoopbackDataSource,
            ["Initial Catalog"] = "EpiRehearsal",
            ["User ID"] = "probe",
            ["Connect Timeout"] = 3,
            ["Connect Retry Count"] = 0,
            ["TrustServerCertificate"] = true,
            ["Pooling"] = false,
        }.ConnectionString;

    // Returns the exception of exactly type T that the call raised. Any other outcome fails with type names only,
    // so a failing assertion never prints provider text, even when that text arrives wrapped.
    private static async Task<T> CaptureAsync<T>(Func<Task> call)
        where T : Exception
    {
        Exception? raised = null;
        try
        {
            await call();
        }
        catch (Exception ex)
        {
            raised = ex;
        }

        if (raised is T expected && raised.GetType() == typeof(T))
        {
            return expected;
        }

        Assert.Fail(raised is null
            ? $"Expected {typeof(T).FullName}, but the call completed."
            : $"Expected {typeof(T).FullName}, but {raised.GetType().FullName} was thrown.");
        throw new System.Diagnostics.UnreachableException();
    }

    // Our own exception's message is a fixed sentence chosen by code; it must carry no connection text.
    private static void AssertHoldsNoConnectionText(string message, params string[] fragments)
    {
        foreach (var fragment in fragments)
        {
            Assert.False(message.Contains(fragment, StringComparison.OrdinalIgnoreCase),
                "The classified failure contains connection text.");
        }
    }
}
