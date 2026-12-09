using System.Net;
using System.Text.Json;
using EpiInfo.Api.Endpoints;
using EpiInfo.Api.Tests.Infrastructure;
using Xunit;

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

    /// <summary>
    /// Takes the collection fixture, whose initialisation has already proved the test database is the loaded
    /// <c>EpiRehearsal</c>; an unconfigured or unreachable database fails this class with a message naming
    /// <c>SQL_HOST</c>, never skips it.
    /// </summary>
    public HealthTests(IntegrationFixture fixture)
    {
        ArgumentNullException.ThrowIfNull(fixture);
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
