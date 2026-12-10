using System.Text;
using System.Text.Json;
using EpiInfo.Api.Hosting;
using EpiInfo.Api.Tests.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EpiInfo.Api.Tests.Contract;

/// <summary>
/// The production client hosting rules over the in-memory store: one file provider over <c>Client:DistPath</c>
/// answers the root, static assets and client routes, and neither the static files nor the client fallback ever
/// answers a reserved path (a first segment of <c>api</c>, <c>openapi</c> or <c>health</c>, ignoring case). Without
/// the directory nothing is registered and the API still starts. No test needs a database.
/// </summary>
/// <remarks>
/// Each test gets its own dist directory under the system temporary directory, never under the repository, so no
/// test creates <c>web/dist</c>. Besides the client, the directory holds decoy files at <c>api/x.txt</c>,
/// <c>openapi/v1.json</c> and <c>health</c>: a reserved path that served one of them, or <c>index.html</c>, would
/// show its marker in the body.
/// </remarks>
public sealed class ClientHostingTests : IAsyncLifetime
{
    private const string DistDirectoryPrefix = "epiinfo-dist-";

    private const string DistCleanupFailureKey = "ClientHostingTests.DistCleanupFailure";

    private const string ReservedApiPrefix = "reserved-api-";

    private const string ReservedHealthPrefix = "reserved-health-";

    private const string HtmlMediaType = "text/html";

    private const string JsonMediaType = "application/json";

    private static readonly string[] JavaScriptMediaTypes = ["text/javascript", "application/javascript"];

    private static readonly string[] HealthMembers = ["status"];

    private readonly string runId = Guid.NewGuid().ToString("N");

    private readonly string dist;

    private ApiHost? host;

    public ClientHostingTests()
    {
        dist = Path.Combine(Path.GetTempPath(), DistDirectoryPrefix + runId);
    }

    private string IndexMarker => "index-" + runId;

    private string AssetMarker => "asset-" + runId;

    private string ReservedOpenApiMarker => "openapi-" + runId;

    private string IndexHtml =>
        $"<!doctype html><html><head><title>{IndexMarker}</title></head><body>{IndexMarker}</body></html>";

    private ApiHost Host => host ?? throw new InvalidOperationException("The client host was not started.");

    /// <summary>Every request whose first path segment is reserved for the server.</summary>
    public static TheoryData<string, string> ReservedRequests() => new()
    {
        { "GET", "/api/x.txt" },
        { "GET", "/api/nope" },
        { "GET", "/Api/nope" },
        { "DELETE", "/api/forms" },
        { "GET", "/openapi/nope" },
        { "GET", "/openapi/v1.json" },
        { "GET", "/health" },
    };

    /// <summary>
    /// Writes the client and the decoys, then starts the API over a fake store. If setup fails, attempts to delete
    /// the dist directory before rethrowing the setup exception with any cleanup failure type attached.
    /// </summary>
    public async Task InitializeAsync()
    {
        try
        {
            await WriteDistFileAsync(IndexHtml, "index.html");
            await WriteDistFileAsync($"console.log(\"{AssetMarker}\");", "assets", "app.js");
            await WriteDistFileAsync(ReservedApiPrefix + runId, "api", "x.txt");
            await WriteDistFileAsync($"{{\"reserved\":\"{ReservedOpenApiMarker}\"}}", "openapi", "v1.json");
            await WriteDistFileAsync(ReservedHealthPrefix + runId, "health");

            host = await ApiHost.StartAsync(new ApiHostOptions
            {
                DataStore = new FakeDataStore(),
                Settings = new Dictionary<string, string?> { [ClientAssets.DistPathKey] = dist },
            });
        }
        catch (Exception failure)
        {
            await DeleteDistAfterFailureAsync(failure);
            throw;
        }
    }

    /// <summary>
    /// Clears the host reference and disposes the host before attempting to delete the dist directory, even if
    /// disposal fails. If both fail, rethrows the host failure with the cleanup failure type attached.
    /// </summary>
    public async Task DisposeAsync()
    {
        var activeHost = host;
        host = null;

        try
        {
            if (activeHost is not null)
            {
                await activeHost.DisposeAsync();
            }
        }
        catch (Exception failure)
        {
            await DeleteDistAfterFailureAsync(failure);
            throw;
        }

        await DeleteDistAsync();
    }

    // ---------------------------------------------------------------- the served client

    [Theory]
    [InlineData("/")]
    [InlineData("/forms/1")]
    public async Task The_root_and_client_routes_are_answered_with_index_html(string path)
    {
        using var response = await GetAsync(Host, path);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(StatusCodes.Status200OK, (int)response.StatusCode);
        Assert.Equal(HtmlMediaType, response.Content.Headers.ContentType?.MediaType);
        Assert.Contains(IndexMarker, body, StringComparison.Ordinal);
        Assert.Equal(IndexHtml, body);
    }

    [Fact]
    public async Task A_client_asset_is_served_as_javascript()
    {
        using var response = await GetAsync(Host, "/assets/app.js");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(StatusCodes.Status200OK, (int)response.StatusCode);
        Assert.Contains(response.Content.Headers.ContentType?.MediaType, JavaScriptMediaTypes);
        Assert.Contains(AssetMarker, body, StringComparison.Ordinal);
        Assert.DoesNotContain(IndexMarker, body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_missing_asset_is_not_found_rather_than_index_html()
    {
        // The fallback rejects a last segment with an extension, so a missing file is never answered by the client.
        using var response = await GetAsync(Host, "/missing.js");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(StatusCodes.Status404NotFound, (int)response.StatusCode);
        Assert.DoesNotContain(IndexMarker, body, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- reserved paths

    [Theory]
    [InlineData("/api/x.txt")]
    [InlineData("/api/nope")]
    [InlineData("/Api/nope")]
    [InlineData("/openapi/nope")]
    [InlineData("/openapi/v2.json")]
    public async Task An_unmatched_reserved_path_is_a_not_found_problem(string path)
    {
        using var response = await GetAsync(Host, path);

        await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status404NotFound, "not_found");
        AssertNeitherClientNorDecoy(await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_wrong_method_on_an_api_route_is_a_method_not_allowed_problem()
    {
        using var response = await ContractHttp.SendAsync(Host.Client, HttpMethod.Delete, "/api/forms");

        await ProblemAssert.AssertProblemAsync(
            response,
            StatusCodes.Status405MethodNotAllowed,
            "method_not_allowed");
        AssertNeitherClientNorDecoy(await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    [InlineData("PATCH")]
    [InlineData("HEAD")]
    public async Task A_wrong_method_on_health_is_a_method_not_allowed_problem_with_dist(string method)
    {
        using var response = await ContractHttp.SendAsync(Host.Client, new HttpMethod(method), "/health");

        await ProblemAssert.AssertMethodNotAllowedAsync(response, method, "GET");
        AssertNeitherClientNorDecoy(await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_openapi_document_is_served_by_the_api_and_not_by_the_dist_decoy()
    {
        using var response = await GetAsync(Host, "/openapi/v1.json");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(StatusCodes.Status200OK, (int)response.StatusCode);
        Assert.Equal(JsonMediaType, response.Content.Headers.ContentType?.MediaType);

        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        Assert.Equal(JsonValueKind.Object, root.ValueKind);
        Assert.True(root.TryGetProperty("openapi", out _), "The OpenAPI document has no openapi member.");
        Assert.True(root.TryGetProperty("paths", out _), "The OpenAPI document has no paths member.");
        AssertNeitherClientNorDecoy(body);
    }

    [Fact]
    public async Task Health_is_answered_by_its_endpoint_as_plain_json()
    {
        using var response = await GetAsync(Host, "/health");
        var body = await response.Content.ReadAsStringAsync();

        AssertHealthy(response, body);
        AssertNeitherClientNorDecoy(body);
    }

    [Theory]
    [MemberData(nameof(ReservedRequests))]
    public async Task No_reserved_path_is_answered_by_the_client_or_a_dist_file(string method, string path)
    {
        using var response = await ContractHttp.SendAsync(Host.Client, new HttpMethod(method), path);
        var body = await response.Content.ReadAsStringAsync();

        Assert.NotEqual(HtmlMediaType, response.Content.Headers.ContentType?.MediaType);
        AssertNeitherClientNorDecoy(body);
    }

    // ---------------------------------------------------------------- no dist directory

    [Fact]
    public async Task Without_a_dist_directory_the_api_starts_and_serves_no_client()
    {
        await using var bare = await ApiHost.StartAsync(new ApiHostOptions { DataStore = new FakeDataStore() });

        // The host's default dist path is a directory that never exists; this proves the precondition.
        var configured = bare.Services.GetRequiredService<IConfiguration>()[ClientAssets.DistPathKey];
        Assert.False(string.IsNullOrWhiteSpace(configured), "The host configured no client dist path.");
        Assert.False(Directory.Exists(configured), "The default client dist path of the host exists.");

        using (var health = await GetAsync(bare, "/health"))
        {
            AssertHealthy(health, await health.Content.ReadAsStringAsync());
        }

        using (var root = await GetAsync(bare, "/"))
        {
            Assert.Equal(StatusCodes.Status404NotFound, (int)root.StatusCode);
            Assert.DoesNotContain(IndexMarker, await root.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        using var api = await GetAsync(bare, "/api/nope");
        await ProblemAssert.AssertProblemAsync(api, StatusCodes.Status404NotFound, "not_found");
    }

    // ---------------------------------------------------------------- helpers

    private static Task<HttpResponseMessage> GetAsync(ApiHost target, string path) =>
        ContractHttp.SendAsync(target.Client, HttpMethod.Get, path);

    // The exact body {"status":"healthy"} as application/json, never a problem body.
    private static void AssertHealthy(HttpResponseMessage response, string body)
    {
        Assert.Equal(StatusCodes.Status200OK, (int)response.StatusCode);
        Assert.Equal(JsonMediaType, response.Content.Headers.ContentType?.MediaType);
        Assert.NotEqual(ProblemAssert.MediaType, response.Content.Headers.ContentType?.MediaType);

        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        Assert.Equal(JsonValueKind.Object, root.ValueKind);
        Assert.Equal(HealthMembers, root.EnumerateObject().Select(member => member.Name).ToArray());
        var status = root.GetProperty("status");
        Assert.Equal(JsonValueKind.String, status.ValueKind);
        Assert.Equal("healthy", status.GetString());
    }

    private void AssertNeitherClientNorDecoy(string body)
    {
        Assert.DoesNotContain(IndexMarker, body, StringComparison.Ordinal);
        Assert.DoesNotContain(ReservedApiPrefix, body, StringComparison.Ordinal);
        Assert.DoesNotContain(ReservedOpenApiMarker, body, StringComparison.Ordinal);
        Assert.DoesNotContain(ReservedHealthPrefix, body, StringComparison.Ordinal);
    }

    private async Task WriteDistFileAsync(string content, params string[] segments)
    {
        var path = Path.Combine([dist, .. segments]);
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? dist);
        await File.WriteAllTextAsync(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private async Task DeleteDistAfterFailureAsync(Exception failure)
    {
        try
        {
            await DeleteDistAsync();
        }
        catch (Exception cleanupFailure)
        {
            failure.Data[DistCleanupFailureKey] = cleanupFailure.GetType().FullName;
        }
    }

    // Retry once for a file handle the host has not yet released. A second failure is reported either directly or
    // on the earlier lifecycle exception.
    private async Task DeleteDistAsync()
    {
        try
        {
            DeleteDistIfPresent();
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250));
            DeleteDistIfPresent();
        }
    }

    private void DeleteDistIfPresent()
    {
        if (Directory.Exists(dist))
        {
            Directory.Delete(dist, recursive: true);
        }
    }
}
