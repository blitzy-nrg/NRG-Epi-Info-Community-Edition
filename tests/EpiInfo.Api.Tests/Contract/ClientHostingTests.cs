using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using EpiInfo.Api.Hosting;
using EpiInfo.Api.Tests.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace EpiInfo.Api.Tests.Contract;

/// <summary>
/// The production client hosting rules over the in-memory store: one file provider over <c>Client:DistPath</c>
/// answers the root, static assets and client routes, and neither the static files nor the client fallback ever
/// answers a reserved path (a first segment of <c>api</c>, <c>openapi</c> or <c>health</c>, ignoring case). Without
/// the directory nothing is registered and the API still starts. No test needs a database.
/// </summary>
/// <remarks>
/// Each test gets a temporary fixture outside the repository, with its own dist directory and room for link
/// targets outside the dist tree. Besides the client, dist holds marker files at <c>api/x.txt</c>,
/// <c>openapi/v1.json</c> and <c>health</c> to detect a reserved path being served from disk.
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

    private const string SymbolicLinkSkipReason =
        "G-12: see docs/parity-notes.md. Cannot create symbolic links in the temp directory. On Windows this requires Developer Mode or SeCreateSymbolicLinkPrivilege.";

    private static readonly Lazy<bool> CanCreateSymbolicLink = new(ProbeSymbolicLinkSupport);

    private readonly string runId = Guid.NewGuid().ToString("N");

    private readonly string fixtureRoot;

    private readonly string dist;

    private ApiHost? host;

    public ClientHostingTests()
    {
        fixtureRoot = Path.Combine(Path.GetTempPath(), DistDirectoryPrefix + runId);
        dist = Path.Combine(fixtureRoot, "dist");
    }

    private string OutsideDist => Path.Combine(fixtureRoot, "outside");

    private string RejectedFileMarker => "rejected-file-" + runId;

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
    /// the temporary fixture before rethrowing the setup exception with any cleanup failure type attached.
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

            host = await StartClientHostAsync(dist);
        }
        catch (Exception failure)
        {
            await DeleteDistAfterFailureAsync(failure);
            throw;
        }
    }

    /// <summary>
    /// Clears the host reference and disposes the host before deleting the temporary fixture, even if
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

    [Theory]
    [InlineData("/assets/app.js", "assets/app.js", null)]
    [InlineData("/assets/app.js", "assets/app.js", "br")]
    [InlineData("/assets/app.js", "assets/app.js", "gzip")]
    [InlineData("/", "index.html", null)]
    [InlineData("/", "index.html", "br")]
    [InlineData("/", "index.html", "gzip")]
    [InlineData("/forms/1", "index.html", null)]
    [InlineData("/forms/1", "index.html", "br")]
    [InlineData("/forms/1", "index.html", "gzip")]
    public async Task Client_files_use_the_requested_encoding_and_a_weak_etag(string path, string file, string? encoding)
    {
        using var response = await ContractHttp.SendAsync(
            Host.Client, HttpMethod.Get, path, headers: [new("Accept-Encoding", encoding ?? "identity")]);

        Assert.Equal(StatusCodes.Status200OK, (int)response.StatusCode);
        Assert.Equal(encoding, response.Content.Headers.ContentEncoding.SingleOrDefault());
        Assert.Contains("Accept-Encoding", response.Headers.Vary, StringComparer.OrdinalIgnoreCase);
        Assert.True(Assert.IsType<EntityTagHeaderValue>(response.Headers.ETag).IsWeak);
        Assert.Equal(await File.ReadAllBytesAsync(Path.Combine(dist, file)), await ReadClientBodyAsync(response.Content));
    }

    [Theory]
    [InlineData("/assets/app.js", "gzip", false)]
    [InlineData("/assets/app.js", "gzip", true)]
    [InlineData("/assets/app.js", "br", false)]
    [InlineData("/assets/app.js", "br", true)]
    [InlineData("/", "gzip", false)]
    [InlineData("/", "gzip", true)]
    [InlineData("/", "br", false)]
    [InlineData("/", "br", true)]
    [InlineData("/forms/1", "gzip", false)]
    [InlineData("/forms/1", "gzip", true)]
    [InlineData("/forms/1", "br", false)]
    [InlineData("/forms/1", "br", true)]
    public async Task A_compressed_client_etag_revalidates_an_identity_request(string path, string encoding, bool bareTag)
    {
        using var compressed = await ContractHttp.SendAsync(
            Host.Client, HttpMethod.Get, path, headers: [new("Accept-Encoding", encoding)]);
        var etag = Assert.IsType<EntityTagHeaderValue>(compressed.Headers.ETag);
        Assert.Equal(encoding, Assert.Single(compressed.Content.Headers.ContentEncoding));

        using var revalidated = await ContractHttp.SendAsync(
            Host.Client, HttpMethod.Get, path, headers: [new("If-None-Match", bareTag ? etag.Tag : etag.ToString())]);

        Assert.Equal(StatusCodes.Status304NotModified, (int)revalidated.StatusCode);
        Assert.Equal(etag, revalidated.Headers.ETag);
        Assert.Empty(await revalidated.Content.ReadAsByteArrayAsync());
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("gzip", false)]
    [InlineData(null, true)]
    [InlineData("gzip", true)]
    public async Task A_client_etag_cannot_validate_a_range(string? encoding, bool bareTag)
    {
        const string path = "/assets/app.js";
        using var compressed = await ContractHttp.SendAsync(
            Host.Client, HttpMethod.Get, path, headers: [new("Accept-Encoding", "gzip")]);
        var etag = Assert.IsType<EntityTagHeaderValue>(compressed.Headers.ETag);
        Assert.Equal("gzip", Assert.Single(compressed.Content.Headers.ContentEncoding));

        List<KeyValuePair<string, string>> rangeHeaders =
            [new("If-Range", bareTag ? etag.Tag : etag.ToString()), new("Range", "bytes=0-9")];
        if (encoding is not null)
        {
            rangeHeaders.Add(new("Accept-Encoding", encoding));
        }

        using var full = await ContractHttp.SendAsync(Host.Client, HttpMethod.Get, path, headers: rangeHeaders);

        Assert.Equal(StatusCodes.Status200OK, (int)full.StatusCode);
        Assert.Null(full.Content.Headers.ContentRange);
        Assert.Equal(encoding, full.Content.Headers.ContentEncoding.SingleOrDefault());
        Assert.Equal(await File.ReadAllBytesAsync(Path.Combine(dist, "assets", "app.js")), await ReadClientBodyAsync(full.Content));
    }

    [Fact]
    public async Task A_plain_range_returns_partial_identity_bytes_and_a_weak_etag()
    {
        using var partial = await ContractHttp.SendAsync(Host.Client, HttpMethod.Get, "/assets/app.js",
            headers: [new("Range", "bytes=0-9"), new("Accept-Encoding", "gzip, br")]);
        var asset = await File.ReadAllBytesAsync(Path.Combine(dist, "assets", "app.js"));

        Assert.Equal(StatusCodes.Status206PartialContent, (int)partial.StatusCode);
        Assert.Empty(partial.Content.Headers.ContentEncoding);
        Assert.Equal($"bytes 0-9/{asset.Length}", partial.Content.Headers.ContentRange?.ToString());
        Assert.True(Assert.IsType<EntityTagHeaderValue>(partial.Headers.ETag).IsWeak);
        Assert.Equal(asset[..10], await partial.Content.ReadAsByteArrayAsync());
    }

    [Theory]
    [InlineData("If-Match", StatusCodes.Status412PreconditionFailed)]
    [InlineData("Range", StatusCodes.Status416RangeNotSatisfiable)]
    public async Task Client_file_precondition_and_range_errors_have_no_etag(string header, int status)
    {
        const string path = "/assets/app.js";
        using var asset = await GetAsync(Host, path);
        var etag = Assert.IsType<EntityTagHeaderValue>(asset.Headers.ETag);
        var value = header == "If-Match" ? etag.Tag : "bytes=10000-";

        using var error = await ContractHttp.SendAsync(Host.Client, HttpMethod.Get, path, headers: [new(header, value)]);

        Assert.Equal(status, (int)error.StatusCode);
        Assert.False(error.Headers.Contains("ETag"));
        Assert.Contains("Accept-Encoding", error.Headers.Vary, StringComparer.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("/assets/app.js", "public, max-age=31536000, immutable")]
    [InlineData("/", "no-cache")]
    [InlineData("/index.html", "no-cache")]
    [InlineData("/forms/1", "no-cache")]
    [InlineData("/assets/route", "no-cache")]
    public async Task Client_cache_policy_depends_on_the_served_file(string path, string cacheControl)
    {
        using var response = await GetAsync(Host, path);

        Assert.Equal(StatusCodes.Status200OK, (int)response.StatusCode);
        Assert.True(response.Headers.NonValidated.TryGetValues("Cache-Control", out var values));
        Assert.Equal(cacheControl, Assert.Single(values));
        Assert.Contains("Accept-Encoding", response.Headers.Vary, StringComparer.OrdinalIgnoreCase);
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

    [SymbolicLinkTheory]
    [InlineData("leak.json", null)]
    [InlineData("linked", "payload.json")]
    [InlineData("linked", "index.html")]
    public async Task Links_added_to_dist_cannot_serve_outside_files(string linkName, string? fileName)
    {
        var target = await WriteOutsideFileAsync(fileName ?? linkName);
        var link = Path.Combine(dist, linkName);
        if (fileName is null)
        {
            File.CreateSymbolicLink(link, target);
        }
        else
        {
            Directory.CreateSymbolicLink(link, OutsideDist);
        }

        await AssertClientFileNotServedAsync(Host, fileName is null ? $"/{linkName}" : $"/{linkName}/{fileName}");
    }

    [SymbolicLinkFact]
    public async Task A_link_added_to_dist_cannot_serve_a_reserved_file()
    {
        Directory.CreateSymbolicLink(Path.Combine(dist, "alias"), Path.Combine(dist, "api"));

        await AssertClientFileNotServedAsync(Host, "/alias/x.txt");
    }

    [SymbolicLinkTheory]
    [InlineData("/")]
    [InlineData("/index.html")]
    [InlineData("/forms/1")]
    public async Task A_linked_index_is_not_served_as_a_default_file_static_file_or_fallback(string path)
    {
        var target = await WriteOutsideFileAsync("index.html");
        var index = Path.Combine(dist, "index.html");
        File.Delete(index);
        File.CreateSymbolicLink(index, target);

        await AssertClientFileNotServedAsync(Host, path);
    }

    [SymbolicLinkTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_linked_dist_root_disables_client_hosting_but_keeps_the_api_healthy(bool trailingSeparator)
    {
        await WriteOutsideFileAsync("index.html");
        var link = Path.Combine(fixtureRoot, "linked-dist");
        Directory.CreateSymbolicLink(link, OutsideDist);
        await using var linked = await ApiHost.StartAsync(new ApiHostOptions
        {
            DataStore = new FakeDataStore(),
            Settings = new Dictionary<string, string?>
            {
                [ClientAssets.DistPathKey] = trailingSeparator ? link + Path.DirectorySeparatorChar : link,
            },
        });

        using var health = await GetAsync(linked, "/health");
        AssertHealthy(health, await health.Content.ReadAsStringAsync());
        await AssertClientFileNotServedAsync(linked, "/");

        var warning = Assert.Single(linked.Logs.InCategory("EpiInfo.Api.Hosting"));
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Equal("Client assets directory is a link or reparse point; only the API is served.", warning.Message);
    }

    [SymbolicLinkFact]
    public async Task A_dist_root_replaced_with_a_link_cannot_serve_outside_files()
    {
        using var initial = await GetAsync(Host, "/");
        Assert.Equal(StatusCodes.Status200OK, (int)initial.StatusCode);
        Assert.Contains(IndexMarker, await initial.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        await WriteOutsideFileAsync("index.html");
        Directory.Move(dist, Path.Combine(fixtureRoot, "original-dist"));
        Directory.CreateSymbolicLink(dist, OutsideDist);

        await AssertClientFileNotServedAsync(Host, "/");
    }

    [SymbolicLinkFact]
    public async Task A_dist_parent_replaced_after_startup_cannot_serve_another_dist()
    {
        var parent = Path.Combine(fixtureRoot, "parent");
        var nestedDist = Path.Combine(parent, "dist");
        await WriteClientAsync(nestedDist, IndexHtml, AssetMarker);
        await using var nested = await StartClientHostAsync(nestedDist);
        using (var initial = await GetAsync(nested, "/"))
        {
            Assert.Equal(StatusCodes.Status200OK, (int)initial.StatusCode);
            Assert.Contains(IndexMarker, await initial.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        var other = Path.Combine(fixtureRoot, "other");
        await WriteClientAsync(Path.Combine(other, "dist"), RejectedFileMarker, RejectedFileMarker);
        Directory.Move(parent, Path.Combine(fixtureRoot, "original-parent"));
        Directory.CreateSymbolicLink(parent, other);

        foreach (var path in new[] { "/", "/index.html", "/assets/app.js" })
        {
            await AssertClientFileNotServedAsync(nested, path);
        }
    }

    [SymbolicLinkFact]
    public async Task A_dist_parent_link_at_startup_serves_the_client_from_the_real_directory()
    {
        var parent = Path.Combine(fixtureRoot, "real-parent");
        await WriteClientAsync(Path.Combine(parent, "dist"), IndexHtml, AssetMarker);
        var link = Path.Combine(fixtureRoot, "linked-parent");
        Directory.CreateSymbolicLink(link, Path.GetFileName(parent));
        await using var linked = await StartClientHostAsync(Path.Combine(link, "dist"));
        Directory.Delete(link);

        using var root = await GetAsync(linked, "/");
        Assert.Equal(StatusCodes.Status200OK, (int)root.StatusCode);
        Assert.Contains(IndexMarker, await root.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        using var asset = await GetAsync(linked, "/assets/app.js");
        Assert.Equal(StatusCodes.Status200OK, (int)asset.StatusCode);
        Assert.Contains(AssetMarker, await asset.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/x%5C..%5Capi%5Cx.txt")]
    [InlineData("/api./x.txt")]
    [InlineData("/api%20/x.txt")]
    [InlineData("/OPENAP~1/v1.json")]
    [InlineData("/api::$INDEX_ALLOCATION/x.txt")]
    public async Task Ambiguous_asset_paths_do_not_serve_reserved_files(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            // Such names can be literal files here; put one in place so rejection does not depend on it being absent.
            await WriteDistFileAsync(RejectedFileMarker, Uri.UnescapeDataString(path[1..]).Split('/'));
        }

        await AssertClientFileNotServedAsync(Host, path);
    }

    [Theory]
    [InlineData("/api/x.txt")]
    [InlineData("/api/nope")]
    [InlineData("/Api/nope")]
    [InlineData("/openapi/nope")]
    [InlineData("/openapi/v2.json")]
    [InlineData("/health/nope")]
    [InlineData("/HEALTH/file.txt")]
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
    [InlineData("/openapi/v1.json", StatusCodes.Status200OK)]
    [InlineData("/health", StatusCodes.Status200OK)]
    [InlineData("/api/nope", StatusCodes.Status404NotFound)]
    public async Task Reserved_responses_do_not_get_client_file_headers(string path, int status)
    {
        using var response = await ContractHttp.SendAsync(
            Host.Client, HttpMethod.Get, path, headers: [new("Accept-Encoding", "gzip, br")]);

        Assert.Equal(status, (int)response.StatusCode);
        Assert.Empty(response.Content.Headers.ContentEncoding);
        Assert.False(response.Headers.Contains("ETag"));
        Assert.DoesNotContain("Accept-Encoding", response.Headers.Vary, StringComparer.OrdinalIgnoreCase);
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

    private static bool ProbeSymbolicLinkSupport()
    {
        var directory = Directory.CreateTempSubdirectory(DistDirectoryPrefix);
        try
        {
            var target = Path.Combine(directory.FullName, "target");
            File.WriteAllText(target, string.Empty);
            File.CreateSymbolicLink(Path.Combine(directory.FullName, "link"), target);
            return true;
        }
        catch (Exception failure) when (failure is UnauthorizedAccessException or IOException)
        {
            return false;
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private sealed class SymbolicLinkFactAttribute : FactAttribute
    {
        public SymbolicLinkFactAttribute()
        {
            if (!CanCreateSymbolicLink.Value)
            {
                Skip = SymbolicLinkSkipReason;
            }
        }
    }

    private sealed class SymbolicLinkTheoryAttribute : TheoryAttribute
    {
        public SymbolicLinkTheoryAttribute()
        {
            if (!CanCreateSymbolicLink.Value)
            {
                Skip = SymbolicLinkSkipReason;
            }
        }
    }

    private static Task<ApiHost> StartClientHostAsync(string clientDist) =>
        ApiHost.StartAsync(new ApiHostOptions
        {
            DataStore = new FakeDataStore(),
            Settings = new Dictionary<string, string?> { [ClientAssets.DistPathKey] = clientDist },
        });

    private static async Task WriteClientAsync(string clientDist, string index, string asset)
    {
        var assets = Directory.CreateDirectory(Path.Combine(clientDist, "assets"));
        await File.WriteAllTextAsync(Path.Combine(clientDist, "index.html"), index);
        await File.WriteAllTextAsync(Path.Combine(assets.FullName, "app.js"), asset);
    }

    private static Task<HttpResponseMessage> GetAsync(ApiHost target, string path) =>
        ContractHttp.SendAsync(target.Client, HttpMethod.Get, path);

    private static async Task<byte[]> ReadClientBodyAsync(HttpContent content)
    {
        var encoding = content.Headers.ContentEncoding.SingleOrDefault();
        if (encoding is null)
        {
            return await content.ReadAsByteArrayAsync();
        }

        await using var wire = await content.ReadAsStreamAsync();
        await using Stream decoded = encoding switch
        {
            "br" => new BrotliStream(wire, CompressionMode.Decompress, leaveOpen: true),
            "gzip" => new GZipStream(wire, CompressionMode.Decompress, leaveOpen: true),
            _ => throw new InvalidOperationException($"Unexpected content encoding: {encoding}."),
        };
        using var body = new MemoryStream();
        await decoded.CopyToAsync(body);
        return body.ToArray();
    }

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

    private async Task AssertClientFileNotServedAsync(ApiHost target, string path)
    {
        using var response = await GetAsync(target, path);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(StatusCodes.Status404NotFound, (int)response.StatusCode);
        Assert.DoesNotContain(RejectedFileMarker, body, StringComparison.Ordinal);
        AssertNeitherClientNorDecoy(body);
    }

    private async Task<string> WriteOutsideFileAsync(string name)
    {
        Directory.CreateDirectory(OutsideDist);
        var target = Path.Combine(OutsideDist, name);
        await File.WriteAllTextAsync(target, RejectedFileMarker);
        return target;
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
        if (Directory.Exists(fixtureRoot))
        {
            Directory.Delete(fixtureRoot, recursive: true);
        }
    }
}
