using System.Diagnostics;
using System.Globalization;
using EpiInfo.Api.Tests.Infrastructure;
using EpiInfo.Data;
using EpiInfo.Data.Sql;
using EpiInfo.Domain.Exceptions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EpiInfo.Api.Tests.Integration;

/// <summary>
/// Proves the command timeout, an intentional change from legacy's 1,500 seconds: 30 seconds unless
/// <c>Database:CommandTimeoutSeconds</c> sets it, carried by every command, and a command that exceeds it becomes
/// <see cref="DataStoreUnavailableException"/> (503).
/// </summary>
/// <remarks>Read only: <c>WAITFOR</c> touches no data, and no row or object is written.</remarks>
[Collection(IntegrationCollection.Name)]
[Trait("Category", "Integration")]
public sealed class CommandTimeoutTests
{
    private const string TimeoutSettingKey = "Database:CommandTimeoutSeconds";
    private const int CommittedDefaultSeconds = 30;
    private const int ConfiguredSeconds = 7;
    private const int ShortTimeoutSeconds = 1;

    // Three times the short timeout: a command that ran to completion takes at least this long, so it cannot pass
    // for one that the timeout cut off.
    private const string DelayedCommand = "WAITFOR DELAY '00:00:03'";
    private static readonly TimeSpan CommandDelay = TimeSpan.FromSeconds(3);

    private readonly IntegrationFixture _fixture;

    public CommandTimeoutTests(IntegrationFixture fixture)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        _fixture = fixture;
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
    /// Without the setting, both the options type and the running host hold 30 seconds. The committed
    /// <c>appsettings.json</c>, which the host loads from its content root, also holds 30, so this is the shipped default.
    /// </summary>
    [Fact]
    public async Task DefaultsTo30Seconds()
    {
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

        // Leaves an open connection in the pool, so the timed call measures the command and not a login.
        await session.ExecuteRawAsync("SELECT 1", ct);

        var stopwatch = Stopwatch.StartNew();
        var failure = await Assert.ThrowsAsync<DataStoreUnavailableException>(() => session.ExecuteRawAsync(DelayedCommand, ct));
        stopwatch.Stop();

        Assert.False(failure.OutcomeUnknown);
        Assert.True(
            stopwatch.Elapsed < CommandDelay,
            $"The command ran for {stopwatch.Elapsed.TotalSeconds:F1} s; a {ShortTimeoutSeconds}-second timeout should cut it off before {CommandDelay.TotalSeconds:F0} s.");

        // The cause is SqlClient's timeout, not a connection or login failure that would also give 503.
        var cause = Assert.IsType<SqlException>(failure.InnerException);
        Assert.Equal(SqlFailureClassifier.TimeoutNumber, cause.Number);

        // Fixed messages, so a failure never prints the connection string or its secret.
        Assert.False(failure.Message.Contains("Server=", StringComparison.OrdinalIgnoreCase), "The exception message names a server.");
        Assert.False(failure.Message.Contains(connectionString, StringComparison.Ordinal), "The exception message holds the connection string.");
    }
}
