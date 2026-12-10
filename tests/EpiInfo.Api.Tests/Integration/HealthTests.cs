using System.Diagnostics;
using System.Net;
using System.Text.Json;
using EpiInfo.Api.Endpoints;
using EpiInfo.Api.Tests.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace EpiInfo.Api.Tests.Integration;

/// <summary>
/// SC-1 health: <c>GET /health</c> answers 200 <c>{"status":"healthy"}</c> when SQL Server answers its trivial
/// query, and 503 <c>{"status":"unhealthy"}</c> otherwise, both as plain <c>application/json</c>.
/// </summary>
/// <remarks>
/// <c>/health</c> is the one route whose non-2xx response is not <c>application/problem+json</c>, so the bodies are
/// checked member by member here rather than through any problem-body helper.
/// </remarks>
[Collection(IntegrationCollection.Name)]
[Trait("Category", "Integration")]
public sealed class HealthTests
{
    private const string HealthPath = "/health";
    private const string JsonMediaType = "application/json";
    private const string StatusMember = "status";

    // Bounds host start and request together, so a hang fails this test instead of stalling the serial collection.
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(60);

    private const int RecoveryConnectTimeoutSeconds = 2;
    private static readonly TimeSpan ProxyWatchdog = TimeSpan.FromSeconds(30);

    private readonly IntegrationFixture _fixture;
    private readonly ITestOutputHelper _output;

    /// <summary>
    /// Takes the collection fixture, whose initialisation has already proved the test database is the loaded
    /// <c>EpiRehearsal</c>; an unconfigured or unreachable database fails this class with a message naming
    /// <c>SQL_HOST</c>, never skips it.
    /// </summary>
    public HealthTests(IntegrationFixture fixture, ITestOutputHelper output)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        _fixture = fixture;
        _output = output;
    }

    [Fact]
    public async Task HealthIsHealthyWhenDatabaseAnswers()
    {
        using var timeout = new CancellationTokenSource(CallTimeout);
        await using var host = await ApiHost.StartAsync(
            new ApiHostOptions { Connection = ApiHostConnection.TestDatabase }, timeout.Token);

        using var response = await host.Client.GetAsync(HealthPath, timeout.Token);
        var body = await response.Content.ReadAsStringAsync(timeout.Token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(JsonMediaType, response.Content.Headers.ContentType?.MediaType);
        AssertStatusBody(HealthEndpoint.Healthy, body);
    }

    [Fact]
    public async Task HealthIsUnhealthyPlainJsonWhenDatabaseUnreachable()
    {
        // The marker is the secret of the closed-port connection string, so finding it in the body would mean
        // connection-string content leaked.
        var marker = $"it-{Guid.NewGuid():N}";

        using var timeout = new CancellationTokenSource(CallTimeout);
        await using var host = await ApiHost.StartAsync(
            new ApiHostOptions { Connection = ApiHostConnection.ClosedPort(marker) }, timeout.Token);

        using var response = await host.Client.GetAsync(HealthPath, timeout.Token);
        var body = await response.Content.ReadAsStringAsync(timeout.Token);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);

        // Exact equality also rules out application/problem+json, which every other non-2xx response carries.
        Assert.Equal(JsonMediaType, response.Content.Headers.ContentType?.MediaType);
        AssertStatusBody(HealthEndpoint.Unhealthy, body);

        Assert.False(response.Headers.Contains("Retry-After"), "A 503 must not set Retry-After.");
        Assert.DoesNotContain(marker, body, StringComparison.Ordinal);
        Assert.DoesNotContain("Server=", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task HealthAndCountRecoverOnTheirFirstRequestsAfterConnectivityReturns()
    {
        await using var proxy = new SqlProxy(_fixture.Database);
        proxy.Freeze();
        using var watchdog = new CancellationTokenSource(ProxyWatchdog);
        await using var api = await ApiHost.StartAsync(new ApiHostOptions
        {
            Connection = ApiHostConnection.Explicit(
                _fixture.Database.ProxiedConnectionString(proxy.Port, RecoveryConnectTimeoutSeconds, pooling: true)),
        }, watchdog.Token);
        var countPath = $"/api/forms/{_fixture.ViewIds["CaseReport"]}/records/count";

        using var unhealthy = await api.Client.GetAsync(HealthPath, watchdog.Token);
        using var unavailable = await api.Client.GetAsync(countPath, watchdog.Token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unhealthy.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);

        proxy.Resume();
        var timer = Stopwatch.StartNew();
        using var healthy = await api.Client.GetAsync(HealthPath, watchdog.Token);
        using var available = await api.Client.GetAsync(countPath, watchdog.Token);
        Assert.Equal(HttpStatusCode.OK, healthy.StatusCode);
        Assert.Equal(HttpStatusCode.OK, available.StatusCode);
        _output.WriteLine($"Both first recovery requests completed in {timer.Elapsed.TotalSeconds:F2} s.");
    }

    [Fact]
    public async Task HealthWithZeroConnectTimeoutStillReturnsUnhealthyPlainJson()
    {
        await using var proxy = new SqlProxy(_fixture.Database);
        using var watchdog = new CancellationTokenSource(ProxyWatchdog);
        await using var api = await ApiHost.StartAsync(new ApiHostOptions
        {
            Connection = ApiHostConnection.Explicit(_fixture.Database.ProxiedConnectionString(proxy.Port, 0)),
        }, watchdog.Token);

        using var response = await api.Client.GetAsync(HealthPath, watchdog.Token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(JsonMediaType, response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("{\"status\":\"unhealthy\"}", await response.Content.ReadAsStringAsync(watchdog.Token));
    }

    private static void AssertStatusBody(string expectedStatus, string body)
    {
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;

        Assert.Equal(JsonValueKind.Object, root.ValueKind);
        var member = Assert.Single(root.EnumerateObject());
        Assert.Equal(StatusMember, member.Name);
        Assert.Equal(JsonValueKind.String, member.Value.ValueKind);
        Assert.Equal(expectedStatus, member.Value.GetString());
    }
}
