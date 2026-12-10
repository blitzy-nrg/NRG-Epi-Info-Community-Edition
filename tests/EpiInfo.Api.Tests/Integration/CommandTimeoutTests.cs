using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using EpiInfo.Api.Tests.Infrastructure;
using EpiInfo.Data;
using EpiInfo.Data.Sql;
using EpiInfo.Domain.Exceptions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace EpiInfo.Api.Tests.Integration;

/// <summary>
/// Proves the command timeout, an intentional change from legacy's 1,500 seconds: 30 seconds unless
/// <c>Database:CommandTimeoutSeconds</c> sets it, carried by every command, and a command that exceeds it becomes
/// <see cref="DataStoreUnavailableException"/> (503). Native transaction operations are stalled separately.
/// </summary>
/// <remarks>
/// Read only: <c>WAITFOR</c> touches no data, and the stalled transactions run only <c>SELECT 1</c>.
/// The proxy interrupts only the test's own connections.
/// </remarks>
[Collection(IntegrationCollection.Name)]
[Trait("Category", "Integration")]
public sealed class CommandTimeoutTests
{
    private const string TimeoutSettingKey = "Database:CommandTimeoutSeconds";
    private const int CommittedDefaultSeconds = 30;
    private const int ConfiguredSeconds = 7;
    private const int ShortTimeoutSeconds = 1;

    // The SQL delay exceeds the one-second provider timeout. The watchdog only guards against hangs.
    private const string DelayedCommand = "WAITFOR DELAY '00:00:03'";
    private static readonly TimeSpan CommandWatchdog = TimeSpan.FromSeconds(60);

    private const int SuppliedConnectTimeout = 60;
    private const int TransactionTimeoutSeconds = 2;
    private static readonly TimeSpan TransactionWatchdog = TimeSpan.FromSeconds(30);

    private readonly IntegrationFixture _fixture;
    private readonly ITestOutputHelper _output;

    public CommandTimeoutTests(IntegrationFixture fixture, ITestOutputHelper output)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        _fixture = fixture;
        _output = output;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void SessionRefusesATimeoutBelowOneSecond(int commandTimeoutSeconds)
    {
        Assert.Throws<ArgumentOutOfRangeException>("CommandTimeoutSeconds", () =>
            new SqlSession(new DataStoreOptions { CommandTimeoutSeconds = commandTimeoutSeconds }));
    }

    /// <summary>
    /// The options type and the running host without the setting both default to 30 seconds.
    /// The shipped <c>appsettings.json</c> is checked separately from the host's configuration providers.
    /// </summary>
    [Fact]
    public async Task DefaultsTo30Seconds()
    {
        using var shippedSettings = new ConfigurationManager();
        shippedSettings.AddJsonFile(Path.Combine(RepositoryPaths.ApiProjectDirectory, "appsettings.json"));
        Assert.Equal(CommittedDefaultSeconds.ToString(CultureInfo.InvariantCulture), shippedSettings[TimeoutSettingKey]);
        Assert.Equal(CommittedDefaultSeconds, new DataStoreOptions().CommandTimeoutSeconds);

        await using var host = await ApiHost.StartAsync(new ApiHostOptions { Connection = ApiHostConnection.TestDatabase });

        Assert.Equal(CommittedDefaultSeconds, host.Services.GetRequiredService<DataStoreOptions>().CommandTimeoutSeconds);
    }

    /// <summary>
    /// <c>Database:CommandTimeoutSeconds</c> sets the timeout. The host's settings are its last configuration source, so
    /// reading the options from the started host shows the setting wins over the committed 30.
    /// </summary>
    [Fact]
    public async Task SettingOverridesTimeout()
    {
        await using var host = await ApiHost.StartAsync(new ApiHostOptions
        {
            Connection = ApiHostConnection.TestDatabase,
            Settings = new Dictionary<string, string?> { [TimeoutSettingKey] = ConfiguredSeconds.ToString(CultureInfo.InvariantCulture) },
        });

        Assert.Equal(ConfiguredSeconds, host.Services.GetRequiredService<DataStoreOptions>().CommandTimeoutSeconds);
    }

    /// <summary>A missing or blank timeout setting uses the default.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t ")]
    public async Task MissingOrBlankSettingDefaultsTo30Seconds(string? value)
    {
        await using var app = ApiHost.Build(new ApiHostOptions
        {
            Settings = new Dictionary<string, string?> { [TimeoutSettingKey] = value },
        });

        Assert.Equal(CommittedDefaultSeconds, app.Services.GetRequiredService<DataStoreOptions>().CommandTimeoutSeconds);
    }

    /// <summary>A nonblank invalid timeout is refused before binding, without reporting its value.</summary>
    [Theory]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("7.5")]
    [InlineData("2147483648")]
    [InlineData("9223372036854775808")]
    public void InvalidSettingThrowsConfigurationException(string value)
    {
        var exception = Assert.Throws<ApiConfigurationException>(() => ApiHost.Build(new ApiHostOptions
        {
            Settings = new Dictionary<string, string?> { [TimeoutSettingKey] = value },
        }));

        Assert.Equal("Database:CommandTimeoutSeconds must be a positive integer.", exception.Message);
    }

    /// <summary>
    /// A command that outlives a one-second timeout is cut off and reported as <see cref="DataStoreUnavailableException"/>
    /// with a known outcome, whose message carries no connection text.
    /// </summary>
    [Fact]
    public async Task TimeoutBecomesDataStoreUnavailable()
    {
        var ct = CancellationToken.None;
        var connectionString = _fixture.Database.ConnectionString;
        var options = new DataStoreOptions { ConnectionString = connectionString, CommandTimeoutSeconds = ShortTimeoutSeconds };
        var session = new SqlSession(options);

        // Warm the connection pool before issuing the delayed command.
        await session.ExecuteRawAsync("SELECT 1", ct);

        DataStoreUnavailableException failure;
        try
        {
            failure = await Assert.ThrowsAsync<DataStoreUnavailableException>(() => session.ExecuteRawAsync(DelayedCommand, ct))
                .WaitAsync(CommandWatchdog);
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException($"The delayed SQL command did not finish within the {CommandWatchdog.TotalSeconds}-second test watchdog.", ex);
        }

        Assert.False(failure.OutcomeUnknown);

        // The cause is SqlClient's timeout, not a connection or login failure that would also give 503.
        var cause = Assert.IsType<SqlException>(failure.InnerException);
        Assert.Equal(SqlFailureClassifier.TimeoutNumber, cause.Number);

        // Fixed messages, so a failure never prints the connection string or its secret.
        Assert.False(failure.Message.Contains("Server=", StringComparison.OrdinalIgnoreCase), "The exception message names a server.");
        Assert.False(failure.Message.Contains(connectionString, StringComparison.Ordinal), "The exception message holds the connection string.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FullPoolTimesOutBeforeRunningWorkAndRecovers(bool holderFails)
    {
        var builder = new SqlConnectionStringBuilder(_fixture.Database.ConnectionString)
        {
            ApplicationName = $"pool-admission-{Guid.NewGuid():N}",
            Pooling = true,
            MinPoolSize = 0,
            MaxPoolSize = 1,
            ConnectTimeout = ShortTimeoutSeconds,
        };
        var options = new DataStoreOptions { ConnectionString = builder.ConnectionString };
        var holder = new SqlSession(options);
        var contender = new SqlSession(options);
        var acquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holderError = new InvalidOperationException("The test ended the holding call with a work failure.");
        var holding = Record.ExceptionAsync(() => holder.WithConnectionAsync(async _ =>
        {
            acquired.SetResult();
            await release.Task;
            if (holderFails)
            {
                throw holderError;
            }
        }, CancellationToken.None));

        Exception? holderFailure;
        try
        {
            var started = await Task.WhenAny(acquired.Task, holding).WaitAsync(CommandWatchdog);
            Assert.True(ReferenceEquals(acquired.Task, started), "The holding call failed before acquiring a connection.");
            var workRan = false;
            var timer = Stopwatch.StartNew();
            var failure = await Record.ExceptionAsync(() => contender.WithConnectionAsync(_ =>
            {
                workRan = true;
                return Task.CompletedTask;
            }, CancellationToken.None)).WaitAsync(CommandWatchdog);
            timer.Stop();
            _output.WriteLine($"Pool admission finished in {timer.Elapsed.TotalSeconds:F2} s.");

            Assert.False(workRan);
            if (failure is not DataStoreUnavailableException unavailable)
            {
                Assert.Fail($"Expected an unavailable failure; got {failure?.GetType().Name ?? "no failure"}.");
                return;
            }

            Assert.False(unavailable.OutcomeUnknown);
            Assert.True(unavailable.InnerException?.GetType() == typeof(TimeoutException),
                "The cause was not a typed pool-admission timeout.");
            Assert.InRange(timer.Elapsed.TotalSeconds, 0.8, 5);
        }
        finally
        {
            release.SetResult();
            holderFailure = await holding.WaitAsync(CommandWatchdog);
        }

        Assert.True(ReferenceEquals(holderFails ? holderError : null, holderFailure),
            $"The holding call ended with an unexpected outcome ({holderFailure?.GetType().Name ?? "no failure"}).");
        var recovery = await Record.ExceptionAsync(() => contender.WithConnectionAsync(async runner =>
        {
            Assert.Equal(1, await runner.ExecuteScalarAsync<int>("SELECT 1"));
        }, CancellationToken.None)).WaitAsync(CommandWatchdog);
        Assert.True(recovery is null, $"The pool did not recover: {recovery?.GetType().Name}.");
    }

    [Fact]
    public async Task StalledPoolReplenishmentTimesOutAfterAdmissionAndRecovers()
    {
        const int connectTimeoutSeconds = 2;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var builder = new SqlConnectionStringBuilder(
            _fixture.Database.ProxiedConnectionString(port, connectTimeoutSeconds, pooling: true))
        {
            ApplicationName = $"pool-replenishment-{Guid.NewGuid():N}",
            MaxPoolSize = 3,
            MinPoolSize = 3,
        };
        var options = new DataStoreOptions { ConnectionString = builder.ConnectionString };
        var contender = new SqlSession(options);
        var firstAcquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondAcquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondLoginStalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thirdLoginStalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeSecondLogin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumePool = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var shutdown = new CancellationTokenSource();
        var proxy = RelayPoolConnectionsAsync(listener, _fixture.Database.ProxyTarget(),
            (secondLoginStalled, resumeSecondLogin.Task), (thirdLoginStalled, resumePool.Task), shutdown.Token);

        Task<Exception?> HoldAsync(TaskCompletionSource acquired) => Record.ExceptionAsync(() =>
            new SqlSession(options).WithConnectionAsync(async _ =>
            {
                acquired.SetResult();
                await release.Task;
            }, shutdown.Token));

        var firstHolder = HoldAsync(firstAcquired);
        Task<Exception?>? secondHolder = null;
        try
        {
            try
            {
                var firstReady = await Task.WhenAny(firstAcquired.Task, firstHolder).WaitAsync(CommandWatchdog);
                Assert.True(ReferenceEquals(firstAcquired.Task, firstReady), "The first holding call did not acquire a connection.");
                await secondLoginStalled.Task.WaitAsync(CommandWatchdog);

                // The background pool fill is opening its second connection. Queue both callers before releasing
                // that login, so the third physical login starts after the contender's pool deadline is set.
                secondHolder = HoldAsync(secondAcquired);
                var workRan = false;
                var timer = Stopwatch.StartNew();
                var pending = Record.ExceptionAsync(() => contender.WithConnectionAsync(_ =>
                {
                    workRan = true;
                    return Task.CompletedTask;
                }, shutdown.Token));
                resumeSecondLogin.SetResult();
                var secondReady = await Task.WhenAny(secondAcquired.Task, secondHolder, pending).WaitAsync(CommandWatchdog);
                Assert.True(ReferenceEquals(secondAcquired.Task, secondReady), "The second holding call did not acquire a connection before the contender finished.");
                var stalled = await Task.WhenAny(thirdLoginStalled.Task, pending).WaitAsync(CommandWatchdog);
                Assert.True(ReferenceEquals(thirdLoginStalled.Task, stalled), "The third physical connection did not reach the proxy.");
                var failure = await pending.WaitAsync(TimeSpan.FromSeconds(6));
                timer.Stop();
                _output.WriteLine($"Provider pool wait finished in {timer.Elapsed.TotalSeconds:F2} s.");

                Assert.False(workRan);
                var unavailable = Assert.IsType<DataStoreUnavailableException>(failure, exactMatch: true);
                Assert.False(unavailable.OutcomeUnknown);
                var timeout = Assert.IsType<TimeoutException>(unavailable.InnerException, exactMatch: true);
                Assert.IsType<InvalidOperationException>(timeout.InnerException, exactMatch: true);
                Assert.InRange(timer.Elapsed.TotalSeconds, 1.9, 6);
            }
            finally
            {
                resumeSecondLogin.TrySetResult();
                resumePool.SetResult();
                release.SetResult();
                Task<Exception?>[] holders = secondHolder is null ? [firstHolder] : [firstHolder, secondHolder];
                foreach (var failure in await Task.WhenAll(holders).WaitAsync(CommandWatchdog))
                {
                    Assert.True(failure is null, $"The holding call failed with {failure?.GetType().Name}.");
                }
            }

            var recovery = await Record.ExceptionAsync(() => contender.WithConnectionAsync(async runner =>
            {
                Assert.Equal(1, await runner.ExecuteScalarAsync<int>("SELECT 1"));
            }, shutdown.Token)).WaitAsync(CommandWatchdog);
            Assert.True(recovery is null, $"The pool did not recover: {recovery?.GetType().Name}.");
        }
        finally
        {
            await shutdown.CancelAsync();
            await proxy.WaitAsync(CommandWatchdog);
        }
    }

    [Fact]
    public async Task StalledBeginTimesOutBeforeRunningWorkWithKnownOutcome()
    {
        await using var proxy = new SqlProxy(_fixture.Database);
        var session = CreateSession(proxy);
        var timer = new Stopwatch();
        var workRan = false;

        var failure = await Record.ExceptionAsync(() => session.WithConnectionAsync(async runner =>
        {
            Assert.Equal(1, await runner.ExecuteScalarAsync<int>("SELECT 1"));
            proxy.Freeze();
            timer.Start();
            return await runner.InTransactionAsync(IsolationLevel.ReadCommitted, _ =>
            {
                workRan = true;
                return Task.FromResult(TransactionResult.Rollback(1));
            });
        }, CancellationToken.None).WaitAsync(TransactionWatchdog));

        RecordDuration("Begin", timer);
        Assert.False(workRan);
        AssertTransactionTimeout(failure, outcomeUnknown: false);
    }

    [Fact]
    public async Task StalledCommitTimesOutWithUnknownOutcome()
    {
        await using var proxy = new SqlProxy(_fixture.Database);
        var session = CreateSession(proxy);
        var timer = new Stopwatch();

        var failure = await Record.ExceptionAsync(() => session.WithConnectionAsync(
            runner => runner.InTransactionAsync(IsolationLevel.ReadCommitted, async transaction =>
            {
                var value = await transaction.ExecuteScalarAsync<int>("SELECT 1");
                Assert.Equal(1, value);
                proxy.Freeze();
                timer.Start();
                return TransactionResult.Commit(value);
            }), CancellationToken.None).WaitAsync(TransactionWatchdog));

        RecordDuration("Commit", timer);
        AssertTransactionTimeout(failure, outcomeUnknown: true);
    }

    [Fact]
    public async Task StalledRollbackTimesOutWithoutReplacingThePrimaryFailure()
    {
        await using var proxy = new SqlProxy(_fixture.Database);
        var suppressed = new List<string>();
        var session = CreateSession(proxy, suppressed.Add);
        var primary = new InvalidOperationException("The test stopped transaction work before commit.");
        var timer = new Stopwatch();

        var failure = await Record.ExceptionAsync(() => session.WithConnectionAsync(
            runner => runner.InTransactionAsync<int>(IsolationLevel.ReadCommitted, async transaction =>
            {
                Assert.Equal(1, await transaction.ExecuteScalarAsync<int>("SELECT 1"));
                proxy.Freeze();
                timer.Start();
                throw primary;
            }), CancellationToken.None).WaitAsync(TransactionWatchdog));

        RecordDuration("Rollback", timer);
        Assert.True(ReferenceEquals(primary, failure), $"The work failure was replaced by {failure?.GetType().Name}.");
        Assert.Equal(typeof(SqlException).FullName, Assert.Single(suppressed));
    }

    // Unlike the single-connection transaction proxy, these relays keep both holders connected at once.
    private static async Task RelayPoolConnectionsAsync(
        TcpListener listener,
        (string Host, int Port) target,
        (TaskCompletionSource Stalled, Task Resume) secondLogin,
        (TaskCompletionSource Stalled, Task Resume) thirdAndLaterLogins,
        CancellationToken ct)
    {
        var relays = new List<Task>();
        try
        {
            while (true)
            {
                var client = await listener.AcceptTcpClientAsync(ct);
                relays.Add(RelayAsync(client, relays.Count + 1));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await Task.WhenAll(relays);
        }

        async Task RelayAsync(TcpClient client, int connectionNumber)
        {
            using var downstream = client;
            using var upstream = new TcpClient();
            using var relay = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try
            {
                if (connectionNumber > 1)
                {
                    var login = connectionNumber == 2 ? secondLogin : thirdAndLaterLogins;
                    login.Stalled.TrySetResult();
                    await login.Resume.WaitAsync(ct);
                }

                await upstream.ConnectAsync(target.Host, target.Port, ct);
                var fromClient = downstream.GetStream().CopyToAsync(upstream.GetStream(), relay.Token);
                var fromServer = upstream.GetStream().CopyToAsync(downstream.GetStream(), relay.Token);
                await Task.WhenAny(fromClient, fromServer);
                await relay.CancelAsync();
                await Task.WhenAll(fromClient, fromServer);
            }
            catch (OperationCanceledException) when (relay.IsCancellationRequested)
            {
                // One side disconnected, or the test ended.
            }
            catch (IOException)
            {
                // SqlClient can reset the stalled socket when its open times out.
            }
        }
    }

    private SqlSession CreateSession(SqlProxy proxy, Action<string>? rollbackFailureSink = null) =>
        new(new DataStoreOptions
        {
            ConnectionString = _fixture.Database.ProxiedConnectionString(proxy.Port, SuppliedConnectTimeout),
            CommandTimeoutSeconds = TransactionTimeoutSeconds,
            RollbackFailureSink = rollbackFailureSink,
        });

    private static void AssertTransactionTimeout(Exception? failure, bool outcomeUnknown)
    {
        var unavailable = Assert.IsType<DataStoreUnavailableException>(failure);
        Assert.Equal(outcomeUnknown, unavailable.OutcomeUnknown);
        var cause = Assert.IsType<SqlException>(unavailable.InnerException);
        Assert.Equal(SqlFailureClassifier.TimeoutNumber, cause.Number);
    }

    private void RecordDuration(string operation, Stopwatch timer)
    {
        Assert.True(timer.IsRunning, $"The proxy did not reach the {operation} stall.");
        timer.Stop();
        _output.WriteLine($"{operation} finished in {timer.Elapsed.TotalSeconds:F2} s after freezing the proxy.");
        Assert.True(timer.Elapsed < TransactionWatchdog, $"{operation} did not finish before the watchdog.");
    }
}
