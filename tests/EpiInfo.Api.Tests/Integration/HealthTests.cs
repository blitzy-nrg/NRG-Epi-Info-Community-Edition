using System.Diagnostics;
using System.Net;
using System.Text.Json;
using EpiInfo.Api.Tests.Infrastructure;
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace EpiInfo.Api.Tests.Integration;

/// <summary>
/// SC-1 health: <c>GET /health</c> answers 200 <c>{"status":"healthy"}</c> when SQL Server answers its trivial
/// query, and 503 <c>{"status":"unhealthy"}</c> otherwise, both as plain <c>application/json</c>.
/// </summary>
/// <remarks>
/// Only the endpoint routing selects for <c>GET /health</c> answers a non-2xx response without
/// <c>application/problem+json</c>, so its bodies are checked member by member here rather than through any
/// problem-body helper. A wrong method on <c>/health</c> still gets a 405 <c>method_not_allowed</c> problem.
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
        var body = await ReadBodyAsync(response, timeout.Token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertJsonMediaType(response);
        AssertStatusBody("healthy", body);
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
        var body = await ReadBodyAsync(response, timeout.Token);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);

        // Exact equality rules out application/problem+json, the media type of a wrong-method 405 on /health.
        AssertJsonMediaType(response);
        AssertStatusBody("unhealthy", body);

        Assert.False(response.Headers.Contains("Retry-After"), "A 503 must not set Retry-After.");
        Assert.False(
            body.Contains(marker, StringComparison.Ordinal),
            "The health response exposes the connection marker.");
        Assert.False(
            body.Contains("Server=", StringComparison.OrdinalIgnoreCase),
            "The health response exposes connection string syntax.");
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
        AssertJsonMediaType(response);
        var body = await ReadBodyAsync(response, watchdog.Token);
        Assert.True(
            string.Equals("{\"status\":\"unhealthy\"}", body, StringComparison.Ordinal),
            "The health body must be exactly {\"status\":\"unhealthy\"}.");
    }

    private static async Task<string> ReadBodyAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(ct);
        }
        catch (InvalidOperationException)
        {
            throw new XunitException("The health response body could not be read as text.");
        }
    }

    private static void AssertJsonMediaType(HttpResponseMessage response)
    {
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        Assert.True(string.Equals(JsonMediaType, mediaType, StringComparison.Ordinal),
            $"GET {HealthPath} must return {JsonMediaType}; got {ApiHost.DescribeMediaType(mediaType)}.");
    }

    private static void AssertStatusBody(string expectedStatus, string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;

            Assert.Equal(JsonValueKind.Object, root.ValueKind);
            var members = root.EnumerateObject();
            Assert.True(members.MoveNext(), "The health object is missing its status member.");
            var member = members.Current;
            Assert.False(members.MoveNext(), "The health object has more than one member.");
            Assert.True(member.NameEquals(StatusMember), "The health object's only member must be named status.");
            Assert.Equal(JsonValueKind.String, member.Value.ValueKind);
            Assert.True(member.Value.ValueEquals(expectedStatus), $"The health status must be {expectedStatus}.");
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            Assert.Fail("The health response body could not be read as JSON.");
        }
    }
}
