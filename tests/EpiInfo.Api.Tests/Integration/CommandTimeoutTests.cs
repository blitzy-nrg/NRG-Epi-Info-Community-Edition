using System.Data;
using System.Diagnostics;
using System.Globalization;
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
