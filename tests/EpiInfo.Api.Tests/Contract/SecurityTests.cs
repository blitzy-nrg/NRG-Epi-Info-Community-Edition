using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Dapper;
using EpiInfo.Api.Errors;
using EpiInfo.Api.Hosting;
using EpiInfo.Api.Tests.Infrastructure;
using EpiInfo.Data;
using EpiInfo.Data.Metadata;
using EpiInfo.Data.Records;
using EpiInfo.Data.Sql;
using EpiInfo.Domain;
using EpiInfo.Domain.Contracts;
using EpiInfo.Domain.Exceptions;
using EpiInfo.Domain.Metadata;
using EpiInfo.Domain.Permissions;
using EpiInfo.Domain.Search;
using EpiInfo.Domain.Values;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;
using Xunit;

namespace EpiInfo.Api.Tests.Contract;

/// <summary>
/// The API's security limits: loopback-only listening, no CORS, local origins on unsafe requests, and browser
/// security and cache headers. The connection string, SQL text and field values never reach responses or logs in
/// Production or Development; no API settings file holds a connection string.
/// </summary>
/// <remarks>
/// No test needs a database. All SQL connection attempts target the closed port <c>127.0.0.1,1</c> with
/// run-time credential markers, so the class carries no Integration trait.
/// </remarks>
public sealed class SecurityTests
{
    private const string Production = "Production";
    private const string Development = "Development";

    private const string UrlsKey = "urls";
    private const string LoopbackUrl = "http://127.0.0.1:5000";
    private const int LoopbackPort = 5000;
    private const string LoopbackAddress = "127.0.0.1";

    private const string FormsPath = "/api/forms";
    private const string CrossOrigin = "http://example.test";
    private const string CorsAllowPrefix = "Access-Control-Allow-";
    private const string ConnectionStringsSection = "ConnectionStrings";

    // Every spelling of the port settings the guard refuses unless empty: the prefixes are stripped by
    // WebApplication.CreateBuilder, but other sources expose the full names as keys of their own.
    private static readonly string[] PortKeys =
    [
        "http_ports",
        "https_ports",
        "ASPNETCORE_HTTP_PORTS",
        "ASPNETCORE_HTTPS_PORTS",
        "DOTNET_HTTP_PORTS",
        "DOTNET_HTTPS_PORTS",
    ];

    private static readonly (string Method, HttpStatusCode Status, string StoreMethod)[] RecordWrites =
    [
        (HttpMethods.Post, HttpStatusCode.Created, nameof(IDataStore.CreateRecordAsync)),
        (HttpMethods.Put, HttpStatusCode.OK, nameof(IDataStore.UpdateRecordAsync)),
        (HttpMethods.Delete, HttpStatusCode.NoContent, nameof(IDataStore.SoftDeleteRecordAsync)),
    ];

    [Theory]
    [InlineData(LoopbackUrl, LoopbackPort)]
    [InlineData("http://127.0.0.1:0", 0)]
    public void One_plain_http_url_on_the_ipv4_loopback_address_is_accepted_with_its_port(string urls, int port)
    {
        Assert.Equal(port, LoopbackGuard.Validate(Configuration((UrlsKey, urls))));
    }

    public static TheoryData<string> PortKeyCases()
    {
        var data = new TheoryData<string>();
        foreach (var portKey in PortKeys)
        {
            data.Add(portKey);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(PortKeyCases))]
    public void An_empty_port_setting_beside_the_loopback_url_is_accepted(string portKey)
    {
        // An image clears its base image's default port with an empty value, so empty must pass.
        var configuration = Configuration((UrlsKey, LoopbackUrl), (portKey, string.Empty));

        Assert.Equal(LoopbackPort, LoopbackGuard.Validate(configuration));
    }

    public static TheoryData<string?, string?, string?> RefusedListenSettings()
    {
        var data = new TheoryData<string?, string?, string?>
        {
            { "http://0.0.0.0:5000", null, null },
            { "http://*:5000", null, null },
            { "http://+:5000", null, null },
            { "http://localhost:5000", null, null },
            { "http://[::]:5000", null, null },
            { "https://127.0.0.1:5000", null, null },
            { "http://127.0.0.1:5000;http://127.0.0.1:5001", null, null },
            { null, null, null },
            { LoopbackUrl, "Kestrel:Endpoints:Http:Url", "http://127.0.0.1:5001" },
        };

        foreach (var portKey in PortKeys)
        {
            data.Add(LoopbackUrl, portKey, "5000");
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(RefusedListenSettings))]
    public void Every_other_listen_configuration_is_refused_without_quoting_its_values(
        string? urls,
        string? extraKey,
        string? extraValue)
    {
        var settings = new List<(string Key, string? Value)>();
        if (urls is not null)
        {
            settings.Add((UrlsKey, urls));
        }

        if (extraKey is not null)
        {
            settings.Add((extraKey, extraValue));
        }

        var error = Assert.Throws<LoopbackGuardException>(() => LoopbackGuard.Validate(Configuration([.. settings])));

        // Program.cs writes the diagnostic to standard error, so it names keys and counts, never a configured value.
        foreach (var value in new[] { urls, extraValue }.OfType<string>())
        {
            Assert.DoesNotContain(value, error.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("http://0.0.0.0:5000")]
    [InlineData("http://localhost:5000")]
    public async Task A_host_configured_for_another_address_is_refused_before_anything_binds(string urls)
    {
        var options = new ApiHostOptions
        {
            DataStore = new FakeDataStore(),
            Settings = new Dictionary<string, string?> { [UrlsKey] = urls },
        };

        // The guard runs inside ApiApplication.Build, before builder.Build(), so no server is ever created.
        await Assert.ThrowsAsync<LoopbackGuardException>(async () =>
        {
            await using var app = ApiHost.Build(options);
        });
    }

    [Fact]
    public async Task A_started_host_listens_on_the_ipv4_loopback_address_only()
    {
        await using var host = await ApiHost.StartAsync(new ApiHostOptions { DataStore = new FakeDataStore() });

        var uri = new Uri(Assert.Single(host.Addresses), UriKind.Absolute);
        Assert.Equal(Uri.UriSchemeHttp, uri.Scheme);
        Assert.Equal(LoopbackAddress, uri.Host);
        Assert.NotEqual(0, uri.Port);
        Assert.DoesNotContain(host.Logs.InCategory("Microsoft.AspNetCore.Server.Kestrel"),
            entry => entry.Level == LogLevel.Warning &&
                entry.Message.StartsWith("Overriding address(es)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Reloading_configuration_does_not_add_a_listener()
    {
        await using var host = await ApiHost.StartAsync(new ApiHostOptions { DataStore = new FakeDataStore() });
        var configuration = Assert.IsAssignableFrom<IConfigurationRoot>(host.Services.GetRequiredService<IConfiguration>());
        var addresses = host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
        Assert.NotNull(addresses);

        int extraPort;
        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start();
            extraPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        configuration["Kestrel:Endpoints:Extra:Url"] = string.Create(
            CultureInfo.InvariantCulture, $"http://{LoopbackAddress}:{extraPort}");
        configuration.Reload();

        // Kestrel can process a reload after its change callback returns, so watch the port as well as the address feature.
        for (var attempt = 0; attempt < 30; attempt++)
        {
            using var client = new TcpClient(AddressFamily.InterNetwork);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try
            {
                await client.ConnectAsync(IPAddress.Loopback, extraPort, deadline.Token);
            }
            catch (SocketException exception) when (exception.SocketErrorCode == SocketError.ConnectionRefused)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100));
                continue;
            }

            Assert.Fail("The endpoint added by the configuration reload accepted a connection.");
        }

        Assert.Equal(host.Addresses, addresses.Addresses.ToArray());
    }

    [Theory]
    [InlineData("http://0.0.0.0:1234")]
    [InlineData("http://[::]:1234")]
    [InlineData("http://localhost:1234")]
    public void A_reported_listener_off_the_ipv4_loopback_address_is_refused(string address)
    {
        var alone = Assert.Throws<LoopbackGuardException>(() => LoopbackGuard.VerifyListening(new[] { address }));
        var besideLoopback = Assert.Throws<LoopbackGuardException>(
            () => LoopbackGuard.VerifyListening(new[] { "http://127.0.0.1:1234", address }));

        // The diagnostic reports counts only, never the addresses.
        Assert.DoesNotContain(address, alone.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(address, besideLoopback.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_reported_ipv4_loopback_listener_is_accepted()
    {
        Assert.Null(Record.Exception(() => LoopbackGuard.VerifyListening(new[] { "http://127.0.0.1:1234" })));
    }

    [Theory]
    [InlineData(LoopbackAddress, true)]
    [InlineData("localhost", true)]
    [InlineData("LOCALHOST", true)]
    [InlineData("localhost", false)]
    [InlineData("localhost:5173", false)]
    public async Task A_local_request_authority_reaches_the_forms_endpoint(string authority, bool appendListenPort)
    {
        var store = new FakeDataStore();
        await using var host = await ApiHost.StartAsync(new ApiHostOptions
        {
            DataStore = store,
            Settings = new Dictionary<string, string?> { ["AllowedHosts"] = "example.test" },
        });

        using var request = new HttpRequestMessage(HttpMethod.Get, FormsPath);
        request.Headers.Host = appendListenPort
            ? string.Create(CultureInfo.InvariantCulture, $"{authority}:{host.BaseAddress.Port}")
            : authority;
        using var response = await host.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(nameof(IDataStore.ListFormsAsync), Assert.Single(store.Calls).Method);
    }

    [Theory]
    [InlineData("evil.test", Production)]
    [InlineData("127.0.0.2", Production)]
    [InlineData("[::1]", Production)]
    [InlineData("localhost.", Production)]
    [InlineData("127.0.0.1.nip.io", Production)]
    [InlineData("xn--a.test", Production)]
    [InlineData(null, Production)]
    [InlineData(null, Development)]
    public async Task A_nonlocal_request_authority_is_refused_before_serving_content(
        string? hostName, string environment)
    {
        var store = new FakeDataStore(FakeForms.Typed());
        var dist = Directory.CreateTempSubdirectory("epiinfo-host-authority-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dist.FullName, "index.html"), "<!doctype html><title>Local client</title>");
            await using var host = await ApiHost.StartAsync(new ApiHostOptions
            {
                DataStore = store,
                Environment = environment,
                Settings = new Dictionary<string, string?>
                {
                    [ClientAssets.DistPathKey] = dist.FullName,
                    ["AllowedHosts"] = "example.test",
                    [$"Logging:LogLevel:{typeof(ExceptionMappingMiddleware).FullName}"] = nameof(LogLevel.Debug),
                },
            });

            var authority = hostName is null
                ? $"fv-{Guid.NewGuid():N}.test"
                : string.Create(CultureInfo.InvariantCulture, $"{hostName}:{host.BaseAddress.Port}");
            var formPath = $"{FormsPath}/{FakeForms.TypedViewId}";
            var recordsPath = $"{formPath}/records";
            var recordPath = $"{recordsPath}/missing";
            (HttpMethod Method, string Path)[] requests =
            [
                (HttpMethod.Get, "/health"),
                (HttpMethod.Post, "/health"),
                (HttpMethod.Get, FormsPath),
                (HttpMethod.Get, formPath),
                (HttpMethod.Get, recordPath),
                (HttpMethod.Delete, recordPath),
                (HttpMethod.Post, recordsPath),
                (HttpMethod.Get, "/openapi/v1.json"),
                (HttpMethod.Get, "/"),
                (HttpMethod.Get, "/index.html"),
                (HttpMethod.Get, "/client-route"),
            ];

            foreach (var (method, path) in requests)
            {
                using var request = new HttpRequestMessage(method, path);
                request.Headers.Host = authority;
                if (method == HttpMethod.Post && path == recordsPath)
                {
                    request.Content = ContractHttp.Json(ValuesBody(FakeForms.LongText, "Valid value"));
                }

                var logCount = host.Logs.Entries.Count;
                using var response = await host.Client.SendAsync(request);
                var body = await response.Content.ReadAsStringAsync();
                Assert.DoesNotContain(authority, body, StringComparison.OrdinalIgnoreCase);

                if (method == HttpMethod.Get && path == "/health")
                {
                    Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
                    Assert.Equal(ContractHttp.JsonMediaType, response.Content.Headers.ContentType?.MediaType);
                    Assert.Equal("""{"status":"unhealthy"}""", body);
                    Assert.Null(response.Headers.RetryAfter);
                    Assert.Equal(logCount, host.Logs.Entries.Count);
                }
                else
                {
                    var problem = await ProblemAssert.AssertProblemAsync(
                        response, StatusCodes.Status400BadRequest, ProblemCodes.BadRequest);
                    ProblemAssert.AssertErrors(problem, ("Host", ["The Host header must name 127.0.0.1 or localhost."]));
                }
            }

            Assert.Empty(store.Calls);
            await host.DisposeAsync();
            AssertFailureLogged(host.Logs, LogLevel.Debug);
            Assert.DoesNotContain(hostName ?? authority, host.Logs.AllText(), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            dist.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(FormsPath, HttpStatusCode.OK, null)]
    [InlineData("/api/nope", HttpStatusCode.NotFound, ProblemCodes.NotFound)]
    [InlineData(FormsPath, HttpStatusCode.InternalServerError, ProblemCodes.InternalError)]
    [InlineData(FormsPath, HttpStatusCode.ServiceUnavailable, ProblemCodes.DatabaseUnavailable)]
    [InlineData("/health", HttpStatusCode.OK, null)]
    [InlineData("/health", HttpStatusCode.ServiceUnavailable, null)]
    [InlineData("/openapi/v1.json", HttpStatusCode.OK, null)]
    public async Task Api_health_and_openapi_responses_have_security_headers_and_are_not_stored(
        string path, HttpStatusCode status, string? problemCode)
    {
        var store = new FakeDataStore(FakeForms.WithRecords());
        if (status == HttpStatusCode.InternalServerError)
        {
            store.FailWith(_ => FakeFailures.SqlLeak(Guid.NewGuid().ToString("N"), "fv-" + Guid.NewGuid()));
        }

        var options = status == HttpStatusCode.ServiceUnavailable
            ? new ApiHostOptions { Connection = ApiHostConnection.ClosedPort(Guid.NewGuid().ToString("N")) }
            : new ApiHostOptions { DataStore = store };
        await using var host = await ApiHost.StartAsync(options);
        using var response = await ContractHttp.SendAsync(host.Client, HttpMethod.Get, path);

        Assert.Equal(status, response.StatusCode);
        if (problemCode is not null)
        {
            await ProblemAssert.AssertProblemAsync(response, (int)status, problemCode);
        }
        else
        {
            Assert.Equal(ContractHttp.JsonMediaType, response.Content.Headers.ContentType?.MediaType);
        }

        AssertResponseHeaders(response, "no-store");
    }

    [Theory]
    [InlineData("/", "no-cache")]
    [InlineData("/client-route", "no-cache")]
    [InlineData("/assets/app.js", "public, max-age=31536000, immutable")]
    public async Task Client_files_keep_their_cache_policy_with_security_headers(string path, string cacheControl)
    {
        var dist = Directory.CreateTempSubdirectory("epiinfo-response-headers-");
        try
        {
            dist.CreateSubdirectory("assets");
            await File.WriteAllTextAsync(Path.Combine(dist.FullName, "index.html"), "<!doctype html><title>Local client</title>");
            await File.WriteAllTextAsync(Path.Combine(dist.FullName, "assets", "app.js"), "export const ready = true;");
            await using var host = await ApiHost.StartAsync(new ApiHostOptions
            {
                DataStore = new FakeDataStore(),
                Settings = new Dictionary<string, string?> { [ClientAssets.DistPathKey] = dist.FullName },
            });

            using var response = await ContractHttp.SendAsync(host.Client, HttpMethod.Get, path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            AssertResponseHeaders(response, cacheControl);

            var etag = response.Headers.ETag;
            Assert.NotNull(etag);
            using var revalidated = await ContractHttp.SendAsync(
                host.Client, HttpMethod.Get, path, headers: [new(HeaderNames.IfNoneMatch, etag.ToString())]);
            Assert.Equal(HttpStatusCode.NotModified, revalidated.StatusCode);
            AssertResponseHeaders(revalidated, cacheControl);
        }
        finally
        {
            dist.Delete(recursive: true);
        }
    }

    private static void AssertResponseHeaders(HttpResponseMessage response, string cacheControl)
    {
        var headers = response.Headers.NonValidated;
        Assert.Equal("nosniff", Assert.Single(headers[HeaderNames.XContentTypeOptions]));
        Assert.Equal("DENY", Assert.Single(headers[HeaderNames.XFrameOptions]));
        Assert.Equal("frame-ancestors 'none'", Assert.Single(headers[HeaderNames.ContentSecurityPolicy]));
        Assert.Equal(cacheControl, Assert.Single(headers[HeaderNames.CacheControl]));
        Assert.False(headers.Contains(HeaderNames.Server));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void A_missing_or_empty_authority_is_refused(string? authority)
    {
        Assert.False(LoopbackGuard.IsAllowedRequestAuthority(new HostString(authority)));
    }

    [Fact]
    public async Task A_cross_origin_request_is_answered_without_cors_headers()
    {
        await using var host = await ApiHost.StartAsync(new ApiHostOptions { DataStore = new FakeDataStore() });

        using var response = await ContractHttp.SendAsync(
            host.Client,
            HttpMethod.Get,
            FormsPath,
            headers: [KeyValuePair.Create("Origin", CrossOrigin)]);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertNoCorsHeaders(response);
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    public async Task A_write_preflight_is_answered_without_cors_headers_or_writing(string requestMethod)
    {
        var store = new FakeDataStore(FakeForms.WithRecords());
        var recordsBefore = store.Records(FakeForms.RecordsViewId);
        var snapshotBefore = JsonSerializer.Serialize(recordsBefore);
        var recordsPath = $"{FormsPath}/{FakeForms.RecordsViewId}/records";
        var path = requestMethod == HttpMethod.Post.Method
            ? recordsPath
            : $"{recordsPath}/{Uri.EscapeDataString(recordsBefore.First(record => record.RecStatus == 1).GlobalRecordId)}";
        await using var host = await ApiHost.StartAsync(new ApiHostOptions { DataStore = store });

        using var response = await ContractHttp.SendAsync(
            host.Client,
            HttpMethod.Options,
            path,
            headers:
            [
                KeyValuePair.Create("Origin", CrossOrigin),
                KeyValuePair.Create("Access-Control-Request-Method", requestMethod),
                KeyValuePair.Create("Access-Control-Request-Headers", "content-type"),
            ]);

        // Check CORS first; 405 also confirms that routing recognized the path but did not handle OPTIONS.
        AssertNoCorsHeaders(response);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        Assert.Empty(store.WriteCalls);
        Assert.Equal(snapshotBefore, JsonSerializer.Serialize(store.Records(FakeForms.RecordsViewId)));
    }

    public static TheoryData<string, string, string?, string?, bool> RefusedWriteOrigins()
    {
        string[] origins =
        [
            CrossOrigin,
            "null",
            "",
            "https://localhost",
            "HTTP://localhost",
            "http://127.0.0.1.nip.io",
            "http://[0:0:0:0:0:0:0:1]",
            "http://[::ffff:127.0.0.1]",
            "http://[::2]",
            "http://[::1",
            "http://[::1]x",
            "http://[::1]:",
            "http://[::1]:65536",
            "http://[::1]/",
            "http://[::1]%25lo",
            "http://localhost.",
            "http://0x7f.0.0.1",
            "http://localhost/",
            "http://localhost:5173/path",
            "http://user@localhost",
            "http://localhost :5173",
            "http://localhost:",
            "http://localhost:65536",
            "http://localhost:000000",
            "http://localhost:+80",
            "http://localhost:80?query",
            "http://localhost:80#fragment",
            "http://localhost, http://127.0.0.1",
            "http://localhost http://127.0.0.1",
        ];

        var saveBody = ValuesBody(FakeForms.Name, "Local edit");
        var cases = new TheoryData<string, string, string?, string?, bool>();
        foreach (var (method, _, _) in RecordWrites)
        {
            var body = HttpMethods.IsDelete(method) ? null : saveBody;
            foreach (var origin in origins)
            {
                cases.Add(method, origin, null, body, true);
            }
        }

        var formPath = $"{FormsPath}/{FakeForms.RecordsViewId}";
        cases.Add(HttpMethods.Post, CrossOrigin, null, saveBody, false);
        cases.Add(HttpMethods.Post, CrossOrigin, $"{formPath}/records/search",
            $$$"""{"criteria":[{"field":"{{{FakeForms.Name}}}","value":"Alpha"}]}""", true);
        cases.Add(HttpMethods.Post, CrossOrigin, $"{formPath}/checkcode/field-event",
            $$$"""{"event":"FieldBefore","fieldName":"{{{FakeForms.Name}}}","values":{}}""", true);
        return cases;
    }

    [Theory]
    [MemberData(nameof(RefusedWriteOrigins))]
    public async Task A_routed_request_with_a_refused_origin_never_reaches_the_store(
        string method, string origin, string? path, string? body, bool includeContentType)
    {
        var store = new FakeDataStore(FakeForms.WithRecords());
        var snapshotBefore = JsonSerializer.Serialize(store.Records(FakeForms.RecordsViewId));
        await using var host = await ApiHost.StartAsync(new ApiHostOptions
        {
            DataStore = store,
            Settings = new Dictionary<string, string?>
            {
                [$"Logging:LogLevel:{typeof(ExceptionMappingMiddleware).FullName}"] = nameof(LogLevel.Debug),
            },
        });

        var content = body is null ? null
            : includeContentType ? ContractHttp.Json(body) : new ByteArrayContent(Encoding.UTF8.GetBytes(body));
        using var response = await ContractHttp.SendAsync(
            host.Client, new HttpMethod(method), path ?? RecordWritePath(store, method), content,
            headers: [new(HeaderNames.Origin, origin)]);
        var problem = await ProblemAssert.AssertProblemAsync(
            response, StatusCodes.Status400BadRequest, ProblemCodes.BadRequest);
        ProblemAssert.AssertErrors(problem,
            (HeaderNames.Origin, ["Requests that change data must come from a page served by 127.0.0.1, ::1 or localhost."]));
        AssertResponseHeaders(response, "no-store");
        AssertNoCorsHeaders(response);
        Assert.Empty(store.WriteCalls);
        Assert.Empty(store.Calls);
        Assert.Equal(snapshotBefore, JsonSerializer.Serialize(store.Records(FakeForms.RecordsViewId)));
        AssertFailureLogged(host.Logs, LogLevel.Debug);
        if (origin.Contains("://", StringComparison.Ordinal))
        {
            Assert.DoesNotContain(origin, await response.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(origin, host.Logs.AllText(), StringComparison.OrdinalIgnoreCase);
        }
    }

    public static TheoryData<string, HttpStatusCode, string, string?, bool> AllowedWriteOrigins()
    {
        (string? Origin, bool AppendListenPort)[] origins =
        [
            (null, false),
            ("http://127.0.0.1", true),
            ("http://localhost", true),
            ("http://localhost:5173", false),
            ("http://127.0.0.1:5173", false),
            ("http://[::1]:5173", false),
            ("http://[::1]", false),
            ("http://127.0.0.1", false),
            ("http://LOCALHOST", false),
            ("http://localhost:0", false),
            ("http://localhost:65535", false),
            ("http://localhost:00080", false),
        ];

        var cases = new TheoryData<string, HttpStatusCode, string, string?, bool>();
        foreach (var (method, status, storeMethod) in RecordWrites)
        {
            foreach (var (origin, appendListenPort) in origins)
            {
                cases.Add(method, status, storeMethod, origin, appendListenPort);
            }
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(AllowedWriteOrigins))]
    public async Task A_write_with_an_allowed_or_missing_origin_reaches_the_store(
        string method, HttpStatusCode status, string storeMethod, string? origin, bool appendListenPort)
    {
        var store = new FakeDataStore(FakeForms.WithRecords());
        await using var host = await ApiHost.StartAsync(new ApiHostOptions { DataStore = store });
        if (appendListenPort)
        {
            origin = string.Create(CultureInfo.InvariantCulture, $"{origin}:{host.BaseAddress.Port}");
        }

        using var response = await SendRecordWriteAsync(host, store, method, origin);

        Assert.Equal(status, response.StatusCode);
        Assert.Equal(storeMethod, Assert.Single(store.WriteCalls).Method);
    }

    [Fact]
    public async Task Separate_origin_headers_are_refused_without_requesting_the_body()
    {
        var store = new FakeDataStore(FakeForms.WithRecords());
        await using var host = await ApiHost.StartAsync(new ApiHostOptions { DataStore = store });
        var path = $"{FormsPath}/{FakeForms.RecordsViewId}/records";
        var headers = $"POST {path} HTTP/1.1\r\nHost: {host.BaseAddress.Authority}\r\n"
            + "Origin: http://localhost\r\nOrigin: http://127.0.0.1\r\n"
            + "Content-Type: application/json\r\nContent-Length: 2\r\nExpect: 100-continue\r\nConnection: close\r\n\r\n";

        // HttpClient can combine headers on one line. Send the two lines and hold back the body.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(IPAddress.Loopback, host.BaseAddress.Port, timeout.Token);
        using var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), timeout.Token);
        using var reader = new StreamReader(stream);

        Assert.Equal("HTTP/1.1 400 Bad Request", await reader.ReadLineAsync(timeout.Token));
        Assert.Empty(store.Calls);
    }

    public static TheoryData<string, string, int, string, string?> RoutingRejections() => new()
    {
        { HttpMethods.Patch, FormsPath, StatusCodes.Status405MethodNotAllowed, ProblemCodes.MethodNotAllowed, null },
        { HttpMethods.Post, "/health", StatusCodes.Status405MethodNotAllowed, ProblemCodes.MethodNotAllowed, null },
        { HttpMethods.Post, "/api/nope", StatusCodes.Status404NotFound, ProblemCodes.NotFound, null },
        { HttpMethods.Post, $"{FormsPath}/{FakeForms.RecordsViewId}/records", StatusCodes.Status415UnsupportedMediaType,
            ProblemCodes.UnsupportedMediaType, "Not a JSON body." },
        { HttpMethods.Head, FormsPath, StatusCodes.Status405MethodNotAllowed, ProblemCodes.MethodNotAllowed, null },
        { HttpMethods.Trace, FormsPath, StatusCodes.Status405MethodNotAllowed, ProblemCodes.MethodNotAllowed, null },
    };

    [Theory]
    [MemberData(nameof(RoutingRejections))]
    public async Task A_foreign_origin_does_not_change_routing_rejections(
        string method, string path, int status, string code, string? textBody)
    {
        var store = new FakeDataStore(FakeForms.WithRecords());
        await using var host = await ApiHost.StartAsync(new ApiHostOptions { DataStore = store });
        var httpMethod = new HttpMethod(method);
        using var withoutOrigin = await SendAsync(null);
        using var withOrigin = await SendAsync(CrossOrigin);

        foreach (var response in new[] { withoutOrigin, withOrigin })
        {
            if (status == StatusCodes.Status405MethodNotAllowed)
            {
                await ProblemAssert.AssertMethodNotAllowedAsync(response, method, "GET");
            }
            else
            {
                await ProblemAssert.AssertProblemAsync(response, status, code);
            }

            AssertNoCorsHeaders(response);
        }

        Assert.Equal(withoutOrigin.Content.Headers.ContentLength, withOrigin.Content.Headers.ContentLength);
        Assert.Equal(await withoutOrigin.Content.ReadAsStringAsync(), await withOrigin.Content.ReadAsStringAsync());
        Assert.Empty(store.Calls);

        Task<HttpResponseMessage> SendAsync(string? origin) => ContractHttp.SendAsync(
            host.Client, httpMethod, path, textBody is null ? null : ContractHttp.Text(textBody),
            headers: origin is null ? null : [new(HeaderNames.Origin, origin)]);
    }

    private static Task<HttpResponseMessage> SendRecordWriteAsync(
        ApiHost host, FakeDataStore store, string method, string? origin)
    {
        var content = HttpMethods.IsDelete(method) ? null : ContractHttp.Json(ValuesBody(FakeForms.Name, "Local edit"));
        return ContractHttp.SendAsync(host.Client, new HttpMethod(method), RecordWritePath(store, method), content,
            headers: origin is null ? null : [new(HeaderNames.Origin, origin)]);
    }

    private static string RecordWritePath(FakeDataStore store, string method)
    {
        var path = $"{FormsPath}/{FakeForms.RecordsViewId}/records";
        if (!HttpMethods.IsPost(method))
        {
            var active = store.Records(FakeForms.RecordsViewId).First(record => record.RecStatus == 1);
            path += $"/{Uri.EscapeDataString(active.GlobalRecordId)}";
        }

        return path;
    }

    private static void AssertNoCorsHeaders(HttpResponseMessage response)
    {
        foreach (var name in ProblemAssert.CollectHeaders(response).Keys)
        {
            Assert.False(
                name.StartsWith(CorsAllowPrefix, StringComparison.OrdinalIgnoreCase),
                $"The response carries the CORS header {name}.");
        }
    }

    /// <summary>Proves the leak scan sees structured property names as well as every other part it checks.</summary>
    [Fact]
    public void The_leak_scan_reads_every_textual_part_of_a_captured_log_entry()
    {
        var category = $"category-{Guid.NewGuid():N}";
        var message = $"message-{Guid.NewGuid():N}";
        var key = $"key-{Guid.NewGuid():N}";
        var value = $"value-{Guid.NewGuid():N}";
        var exceptionMessage = $"exception-{Guid.NewGuid():N}";
        var capture = new LogCapture();
        using var factory = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Debug).AddProvider(capture));
        KeyValuePair<string, object?>[] state = [new(key, value)];

        // The formatter does not use the state, so a key or value can only be found in the structured state.
        factory.CreateLogger(category).Log(LogLevel.Debug, default, state,
            new InvalidOperationException(exceptionMessage), (_, _) => message);

        var text = capture.AllText();
        Assert.True(text.Contains(category, StringComparison.Ordinal), "The leak scan missed the category.");
        Assert.True(text.Contains(message, StringComparison.Ordinal), "The leak scan missed the formatted message.");
        Assert.True(text.Contains(key, StringComparison.Ordinal), "The leak scan missed the structured state key.");
        Assert.True(text.Contains(value, StringComparison.Ordinal), "The leak scan missed the structured state value.");
        Assert.True(text.Contains(exceptionMessage, StringComparison.Ordinal), "The leak scan missed the exception text.");
    }

    /// <summary>Proves a leak is reported without disclosing it even when the problem status is wrong.</summary>
    [Theory]
    [InlineData(false, false, "Response 1 contains the field-value sentinel.")]
    [InlineData(true, false, "The captured log contains the field-value sentinel.")]
    [InlineData(false, true, "Response 1 contains the leaked SQL fragment.")]
    public async Task The_leak_probe_reports_leaks_before_a_problem_shape_failure(
        bool leakInLog, bool escapedSql, string expectedMessagePrefix)
    {
        var probe = new LeakProbe();
        if (leakInLog)
        {
            KeyValuePair<string, object?>[] state = [new(probe.Sentinel, null)];
            probe.Logs.CreateLogger(nameof(SecurityTests)).Log(LogLevel.Debug, default, state,
                exception: null, static (_, _) => "Synthetic log entry.");
        }

        await using var host = await ApiHost.StartAsync(new ApiHostOptions
        {
            DataStore = new FakeDataStore(FakeForms.Typed()),
            LogCapture = probe.Logs,
        });

        // An unknown field is echoed as an error key, with the SQL apostrophe escaped; submitted values are not echoed.
        // Each request returns 400, so an expected 500 would make ProblemAssert report the body.
        var field = leakInLog ? FakeForms.Amount : escapedSql ? FakeFailures.LeakedSqlPrefix : probe.Sentinel;
        var value = escapedSql ? "Ordinary value" : probe.Sentinel;
        var failure = await Record.ExceptionAsync(() => probe.AssertProblemAsync(
            host,
            HttpMethod.Post,
            $"{FormsPath}/{FakeForms.TypedViewId}/records",
            ValuesBody(field, value),
            StatusCodes.Status500InternalServerError,
            ProblemCodes.InternalError));

        Assert.NotNull(failure);
        Assert.False(failure.Message.Contains(probe.Sentinel, StringComparison.Ordinal),
            "The probe's failure message contains the field-value sentinel.");
        Assert.False(failure.Message.Contains(FakeFailures.LeakedSqlPrefix, StringComparison.Ordinal),
            "The probe's failure message contains the literal SQL fragment.");
        var escapedPrefix = JsonEncodedText.Encode(FakeFailures.LeakedSqlPrefix).ToString();
        Assert.False(failure.Message.Contains(escapedPrefix, StringComparison.Ordinal),
            "The probe's failure message contains the JSON-escaped SQL fragment.");
        Assert.True(failure.Message.StartsWith(expectedMessagePrefix, StringComparison.Ordinal),
            "The probe did not report the leak before the problem shape failure.");
    }

    [Theory]
    [InlineData(Production)]
    [InlineData(Development)]
    public async Task An_unreachable_database_answers_database_unavailable_without_leaking(string environment)
    {
        var probe = new LeakProbe();

        // No replacement store: the real SQL Server store tries the closed port and fails within the string's short
        // connect timeout.
        await using var host = await ApiHost.StartAsync(new ApiHostOptions
        {
            Environment = environment,
            Connection = probe.Connection,
            LogCapture = probe.Logs,
            // Scan every log level outside ASP.NET Core, whose Warning floor still applies.
            Settings = new Dictionary<string, string?> { ["Logging:LogLevel:Default"] = nameof(LogLevel.Trace) },
        });

        await probe.AssertProblemAsync(
            host,
            HttpMethod.Get,
            $"{FormsPath}?q={Uri.EscapeDataString(probe.Sentinel)}",
            null,
            StatusCodes.Status503ServiceUnavailable,
            ProblemCodes.DatabaseUnavailable);
        await probe.AssertProblemAsync(
            host,
            HttpMethod.Get,
            $"{FormsPath}/1/records?q={Uri.EscapeDataString(probe.Sentinel)}",
            null,
            StatusCodes.Status503ServiceUnavailable,
            ProblemCodes.DatabaseUnavailable);
        await probe.AssertProblemAsync(
            host,
            HttpMethod.Post,
            $"{FormsPath}/1/records",
            ValuesBody("LastName", probe.Sentinel),
            StatusCodes.Status503ServiceUnavailable,
            ProblemCodes.DatabaseUnavailable);

        // Stopping the host first puts its shutdown entries under the same check.
        await host.DisposeAsync();
        probe.AssertNothingLeaked(host.Logs);
        AssertFailureDetailsLogged(host.Logs, LogLevel.Warning, hasSqlError: true);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Direct_sql_open_failures_do_not_report_connection_settings(bool openOnly, bool returnsValue)
    {
        var marker = $"credential-{Guid.NewGuid():N}";
        var database = TestDatabase.ClosedPort(marker);
        const string RunOperation = "read a fixture value";

        async Task OpenAndDisposeAsync()
        {
            await using var connection = await database.OpenAsync();
        }

        Func<Task> work = (openOnly, returnsValue) switch
        {
            (true, _) => OpenAndDisposeAsync,
            (_, true) => () => database.RunAsync(RunOperation, static _ => Task.FromResult(1)),
            _ => () => database.RunAsync(RunOperation, static _ => Task.CompletedTask),
        };
        var failure = await Record.ExceptionAsync(work);

        Assert.True(failure is DirectSqlException, "Expected a report-safe direct SQL exception.");
        Assert.True(failure.InnerException is null, "The diagnostic attaches the original exception.");
        var diagnostic = failure.Message;
        foreach (var forbidden in new[] { marker, "Server=", "Data Source=", "Password", "User ID", database.ConnectionString })
        {
            Assert.False(diagnostic.Contains(forbidden, StringComparison.OrdinalIgnoreCase),
                "The diagnostic contains connection settings.");
        }

        // RunAsync preserves the inner OpenAsync diagnostic rather than renaming the step that actually failed.
        Assert.StartsWith("Direct SQL could not open a connection (SQL_HOST=127.0.0.1,1; SqlException ", diagnostic,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Direct_sql_guards_keep_only_safe_failures(bool synchronous, bool returnsValue)
    {
        using var connection = new SqlConnection(TestDatabase.ClosedPortConnectionString(Guid.NewGuid().ToString("N")));
        const string Operation = "read a fixture value";
        const string Sentinel = "direct SQL exception sentinel";
        var original = new InvalidOperationException(Sentinel, new Exception(Sentinel));
        original.Data["test marker"] = Sentinel;

        var failure = await CatchGuardFailureAsync(connection, Operation, original, synchronous, returnsValue);

        Assert.True(failure is DirectSqlException, "Expected a report-safe direct SQL exception.");
        Assert.True(failure.InnerException is null, "The diagnostic attaches the original exception.");
        Assert.False(failure.Data.Contains("test marker"));
        Assert.False(failure.ToString().Contains(Sentinel, StringComparison.Ordinal), "The diagnostic contains the sentinel.");
        Assert.Equal("Direct SQL could not read a fixture value (SQL_HOST=127.0.0.1,1; InvalidOperationException)",
            failure.Message);

        var assertion = Assert.IsAssignableFrom<Xunit.Sdk.XunitException>(
            Record.Exception(() => Assert.Fail("A fixture assertion failed.")));
        Exception[] unchanged =
        [
            assertion,
            new DirectSqlException("An inner SQL operation failed."),
            new OperationCanceledException(),
            new TaskCanceledException(),
        ];
        foreach (var error in unchanged)
        {
            Assert.Same(error, await CatchGuardFailureAsync(connection, Operation, error, synchronous, returnsValue));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Direct_sql_async_guards_preserve_cancellation_when_work_throws_another_failure(bool returnsValue)
    {
        using var connection = new SqlConnection(TestDatabase.ClosedPortConnectionString(Guid.NewGuid().ToString("N")));
        const string Operation = "read a fixture value";
        const string Sentinel = "canceled direct SQL sentinel";
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var failure = await CatchGuardFailureAsync(connection, Operation, new InvalidOperationException(Sentinel),
            synchronous: false, returnsValue, cancellation.Token);

        Assert.True(failure is OperationCanceledException, "Expected cancellation rather than a direct SQL failure.");
        Assert.True(failure.InnerException is null, "Cancellation attaches the original exception.");
        Assert.False(failure.Message.Contains(Sentinel, StringComparison.Ordinal), "Cancellation contains the sentinel.");
        Assert.Contains(Operation, failure.Message, StringComparison.Ordinal);
        Assert.Equal(cancellation.Token, ((OperationCanceledException)failure).CancellationToken);
    }

    private static Task<Exception?> CatchGuardFailureAsync(
        SqlConnection connection, string operation, Exception failure, bool synchronous, bool returnsValue,
        CancellationToken ct = default)
    {
        if (synchronous)
        {
            return Task.FromResult<Exception?>(Record.Exception(() =>
            {
                TestDatabase.Guard<int>(connection, operation, () => throw failure);
            }));
        }

        return returnsValue
            ? Record.ExceptionAsync(() => TestDatabase.GuardAsync(connection, operation, () => Task.FromException<int>(failure), ct))
            : Record.ExceptionAsync(() => TestDatabase.GuardAsync(connection, operation, () => Task.FromException(failure), ct));
    }

    [Fact]
    public async Task A_missing_connection_logs_none_without_changing_null_state()
    {
        var probe = new LeakProbe();
        await using var host = await ApiHost.StartAsync(new ApiHostOptions { LogCapture = probe.Logs });

        await probe.AssertProblemAsync(
            host,
            HttpMethod.Get,
            $"{FormsPath}?q={Uri.EscapeDataString(probe.Sentinel)}",
            null,
            StatusCodes.Status503ServiceUnavailable,
            ProblemCodes.DatabaseUnavailable);

        await host.DisposeAsync();
        probe.AssertNothingLeaked(host.Logs);
        AssertFailureDetailsLogged(host.Logs, LogLevel.Warning, hasSqlError: false);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Startup_warns_without_leaking_only_when_the_connection_is_missing(bool configured)
    {
        const string ExpectedMessage = "ConnectionStrings:EpiInfo is not configured; data endpoints and /health will return 503.";
        var marker = $"credential-{Guid.NewGuid():N}";
        var connection = configured ? ApiHostConnection.ClosedPort(marker) : ApiHostConnection.None;
        var logs = new LogCapture();
        await using var app = ApiHost.Build(new ApiHostOptions { Connection = connection, LogCapture = logs });

        var text = logs.AllText();
        foreach (var forbidden in new[] { marker, "Server=", "Data Source=", "127.0.0.1,1" })
        {
            Assert.False(text.Contains(forbidden, StringComparison.OrdinalIgnoreCase),
                "The startup log contains connection settings.");
        }

        if (configured)
        {
            var connectionString = connection.Resolve();
            Assert.NotNull(connectionString);
            Assert.False(text.Contains(connectionString, StringComparison.Ordinal),
                "The startup log contains the connection string.");
            Assert.DoesNotContain(logs.Entries, entry => entry.Message == ExpectedMessage);
        }
        else
        {
            var warning = Assert.Single(logs.Entries, entry => entry.Message == ExpectedMessage);
            Assert.Equal(LogLevel.Warning, warning.Level);
            Assert.Equal("EpiInfo.Api", warning.Category);
        }
    }

    [Theory]
    [InlineData(Production)]
    [InlineData(Development)]
    public async Task An_unexpected_failure_quoting_sql_answers_internal_error_without_leaking(string environment)
    {
        var probe = new LeakProbe();
        var store = new FakeDataStore(FakeForms.Typed());

        // Every member but GetFormAsync fails, so the POST is validated and reaches the write that fails while
        // carrying the sentinel value.
        store.FailWith(member => member == nameof(IDataStore.GetFormAsync)
            ? null
            : FakeFailures.SqlLeak(probe.Marker, probe.Sentinel));

        await using var host = await ApiHost.StartAsync(new ApiHostOptions
        {
            Environment = environment,
            Connection = probe.Connection,
            DataStore = store,
            LogCapture = probe.Logs,
            Settings = new Dictionary<string, string?> { ["Logging:LogLevel:Default"] = nameof(LogLevel.Trace) },
        });

        // ProblemAssert requires application/problem+json with the fixed detail, so in Development this also proves
        // that the developer exception page never renders.
        await probe.AssertProblemAsync(
            host,
            HttpMethod.Get,
            $"{FormsPath}?q={Uri.EscapeDataString(probe.Sentinel)}",
            null,
            StatusCodes.Status500InternalServerError,
            ProblemCodes.InternalError);
        Assert.Equal(nameof(IDataStore.ListFormsAsync), Assert.Single(store.Calls).Method);

        await probe.AssertProblemAsync(
            host,
            HttpMethod.Post,
            $"{FormsPath}/{FakeForms.TypedViewId}/records",
            ValuesBody(FakeForms.LongText, probe.Sentinel),
            StatusCodes.Status500InternalServerError,
            ProblemCodes.InternalError);

        var write = Assert.Single(store.WriteCalls);
        Assert.Equal(nameof(IDataStore.CreateRecordAsync), write.Method);
        Assert.Equal(probe.Sentinel, write.Values?[FakeForms.LongText]);

        await host.DisposeAsync();
        probe.AssertNothingLeaked(host.Logs);
        AssertFailureDetailsLogged(host.Logs, LogLevel.Error, hasSqlError: false);
    }

    [Theory]
    [InlineData(Production)]
    [InlineData(Development)]
    public async Task A_rejected_value_answers_validation_failed_without_echoing_it(string environment)
    {
        var probe = new LeakProbe();
        var store = new FakeDataStore(FakeForms.Typed());
        await using var host = await ApiHost.StartAsync(new ApiHostOptions
        {
            Environment = environment,
            Connection = probe.Connection,
            DataStore = store,
            LogCapture = probe.Logs,
            Settings = new Dictionary<string, string?> { ["Logging:LogLevel:Default"] = nameof(LogLevel.Trace) },
        });

        // The sentinel is a value only: an unknown_field key echoes the name as supplied, never a value.
        var problem = await probe.AssertProblemAsync(
            host,
            HttpMethod.Post,
            $"{FormsPath}/{FakeForms.TypedViewId}/records",
            ValuesBody(FakeForms.Amount, probe.Sentinel),
            StatusCodes.Status400BadRequest,
            ProblemCodes.ValidationFailed);

        ProblemAssert.AssertErrorKeys(problem, FakeForms.Amount);
        Assert.Empty(store.WriteCalls);

        await host.DisposeAsync();
        probe.AssertNothingLeaked(host.Logs);
        AssertFailureLogged(host.Logs, LogLevel.Debug);
    }

    // A failure entry proves the failure path wrote to the capture, so the leak check reads real entries.
    private static void AssertFailureLogged(LogCapture logs, LogLevel level)
    {
        var category = typeof(ExceptionMappingMiddleware).FullName;
        Assert.Contains(
            logs.Entries,
            entry => string.Equals(entry.Category, category, StringComparison.Ordinal) && entry.Level == level);
    }

    private static void AssertFailureDetailsLogged(LogCapture logs, LogLevel level, bool hasSqlError)
    {
        bool unavailable = level == LogLevel.Warning;
        int id = unavailable ? 2 : 1;
        string name = unavailable ? "LogDatabaseUnavailable" : "LogUnexpectedFailure";
        string format = unavailable
            ? "Request {Method} {Route} could not be served by the database: {ExceptionType}; "
              + "inner exceptions: {InnerTypes}; SQL error number {SqlNumber}, class {SqlClass}; "
              + "commit outcome unknown: {OutcomeUnknown}. Stack trace: {StackTrace}"
            : "Request {Method} {Route} failed with {ExceptionType}; inner exceptions: {InnerTypes}; "
              + "SQL error number {SqlNumber}, class {SqlClass}. Stack trace: {StackTrace}";
        var entries = logs.InCategory(typeof(ExceptionMappingMiddleware).FullName!)
            .Where(entry => entry.EventId.Id == id).ToArray();

        Assert.NotEmpty(entries);
        Assert.All(entries, entry =>
        {
            Assert.Equal(level, entry.Level);
            Assert.Equal(name, entry.EventId.Name);
            Assert.Null(entry.ExceptionText);
            Assert.Equal(format, entry.State["{OriginalFormat}"]);
            Assert.Equal(unavailable ? 9 : 8, entry.State.Count);
            if (unavailable)
            {
                Assert.Equal(bool.FalseString, entry.State["OutcomeUnknown"]);
            }

            string? innerTypes = entry.State["InnerTypes"];
            string? number = entry.State["SqlNumber"];
            string? errorClass = entry.State["SqlClass"];
            if (hasSqlError)
            {
                Assert.False(string.IsNullOrWhiteSpace(innerTypes));
                Assert.True(int.TryParse(number, CultureInfo.InvariantCulture, out _));
                Assert.True(byte.TryParse(errorClass, CultureInfo.InvariantCulture, out _));
            }
            else
            {
                Assert.Null(innerTypes);
                Assert.Null(number);
                Assert.Null(errorClass);
            }

            Assert.Contains(
                $"inner exceptions: {innerTypes ?? "none"}; SQL error number {number ?? "none"}, class {errorClass ?? "none"}",
                entry.Message,
                StringComparison.Ordinal);
        });
    }

    private static string ValuesBody(string field, string value) =>
        JsonSerializer.Serialize(new Dictionary<string, Dictionary<string, string>>
        {
            ["values"] = new() { [field] = value },
        });

    [Theory]
    [InlineData(null, "OTHER", StatusCodes.Status400BadRequest)]
    [InlineData(null, "OTHER", StatusCodes.Status500InternalServerError)]
    [InlineData(null, "OTHER", StatusCodes.Status405MethodNotAllowed)]
    [InlineData("get", "GET", StatusCodes.Status400BadRequest)]
    [InlineData("head", "HEAD", StatusCodes.Status400BadRequest)]
    [InlineData("post", "POST", StatusCodes.Status400BadRequest)]
    [InlineData("put", "PUT", StatusCodes.Status400BadRequest)]
    [InlineData("delete", "DELETE", StatusCodes.Status400BadRequest)]
    [InlineData("patch", "PATCH", StatusCodes.Status400BadRequest)]
    [InlineData("options", "OPTIONS", StatusCodes.Status400BadRequest)]
    [InlineData("trace", "TRACE", StatusCodes.Status400BadRequest)]
    [InlineData("connect", "CONNECT", StatusCodes.Status400BadRequest)]
    [InlineData("query", "OTHER", StatusCodes.Status400BadRequest)]
    public async Task Failed_problem_writes_log_only_fixed_method_labels(
        string? method,
        string expectedLabel,
        int status)
    {
        string sentinel = $"FV{Guid.NewGuid():N}";
        var logs = new LogCapture();
        using var factory = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Debug).AddProvider(logs));
        using var body = new FailedResponseStream();
        var context = new DefaultHttpContext();
        context.Request.Method = method ?? sentinel;
        context.Response.Body = body;

        var middleware = new ExceptionMappingMiddleware(request =>
        {
            switch (status)
            {
                case StatusCodes.Status405MethodNotAllowed:
                    // Routing leaves a body-less 405 without throwing an exception.
                    request.Response.StatusCode = status;
                    return Task.CompletedTask;
                case StatusCodes.Status400BadRequest:
                    throw new ApiProblemException(status, ProblemCodes.BadRequest);
                default:
                    throw new InvalidOperationException("The endpoint failed.");
            }
        }, factory.CreateLogger<ExceptionMappingMiddleware>());

        await middleware.InvokeAsync(context);

        var entries = logs.Entries;
        var writeFailure = Assert.Single(entries, entry => entry.EventId.Id == 6);
        Assert.Equal(expectedLabel, writeFailure.State["Method"]);
        Assert.Equal(typeof(IOException).FullName, writeFailure.State["ExceptionType"]);
        if (status != StatusCodes.Status405MethodNotAllowed)
        {
            int mappedEventId = status == StatusCodes.Status400BadRequest ? 4 : 1;
            var mappedFailure = Assert.Single(entries, entry => entry.EventId.Id == mappedEventId);
            Assert.Equal(expectedLabel, mappedFailure.State["Method"]);
        }

        Assert.DoesNotContain(sentinel, logs.AllText(), StringComparison.OrdinalIgnoreCase);
        Assert.All(entries, entry => Assert.DoesNotContain(
            entry.State.Keys, key => key.Contains(sentinel, StringComparison.OrdinalIgnoreCase)));
    }

    private sealed class FailedResponseStream : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException(new IOException("The response stream failed."));
    }

    [Theory]
    [InlineData(false, StatusCodes.Status500InternalServerError, 1, 8)]
    [InlineData(true, StatusCodes.Status503ServiceUnavailable, 2, 9)]
    public async Task Failure_log_state_indexes_match_enumeration_and_reject_out_of_range_indexes(
        bool databaseUnavailable, int expectedStatus, int expectedEventId, int expectedCount)
    {
        using var logs = new FailureStateCapture();
        using var factory = LoggerFactory.Create(builder => builder.AddProvider(logs));
        using var body = new MemoryStream();
        var context = new DefaultHttpContext();
        context.Response.Body = body;

        var middleware = new ExceptionMappingMiddleware(
            _ => throw (databaseUnavailable
                ? new DataStoreUnavailableException(innerException: null, outcomeUnknown: true)
                : new InvalidOperationException("The endpoint failed.")),
            factory.CreateLogger<ExceptionMappingMiddleware>());

        await middleware.InvokeAsync(context);

        Assert.Equal(expectedStatus, context.Response.StatusCode);
        var (eventId, state) = Assert.Single(logs.Entries);
        Assert.Equal(expectedEventId, eventId.Id);
        Assert.Equal(expectedCount, state.Count);

        var enumerated = state.ToArray();
        Assert.Equal(expectedCount, enumerated.Length);
        for (var index = 0; index < state.Count; index++)
        {
            Assert.Equal(enumerated[index], state[index]);
        }

        var outcomes = enumerated.Where(entry => entry.Key == nameof(DataStoreUnavailableException.OutcomeUnknown));
        if (databaseUnavailable)
        {
            Assert.True(Assert.IsType<bool>(Assert.Single(outcomes).Value));
        }
        else
        {
            Assert.Empty(outcomes);
        }

        Assert.Throws<ArgumentOutOfRangeException>("index", () => state[state.Count]);
        Assert.Throws<ArgumentOutOfRangeException>("index", () => state[-1]);
    }

    private sealed class FailureStateCapture : ILoggerProvider, ILogger
    {
        public List<(EventId EventId, IReadOnlyList<KeyValuePair<string, object?>> State)> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;

        public void Dispose() => Entries.Clear();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (eventId.Id is 1 or 2 && state is IReadOnlyList<KeyValuePair<string, object?>> pairs)
            {
                Entries.Add((eventId, pairs));
            }
        }
    }

    [Fact]
    public void Api_settings_pin_committed_defaults_and_omit_connection_strings()
    {
        var files = RepositoryPaths.ApiSettingsFiles;
        var defaultSettingsFile = Assert.Single(
            files, file => string.Equals(Path.GetFileName(file), "appsettings.json", StringComparison.Ordinal));

        // The options the JSON configuration provider reads the files with.
        var options = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
        foreach (var file in files)
        {
            using var document = JsonDocument.Parse(File.ReadAllText(file), options);
            Assert.Equal(JsonValueKind.Object, document.RootElement.ValueKind);

            // A root key "ConnectionStrings:EpiInfo" is the same configuration path as a nested section.
            foreach (var property in document.RootElement.EnumerateObject())
            {
                Assert.False(
                    string.Equals(property.Name, ConnectionStringsSection, StringComparison.OrdinalIgnoreCase)
                    || property.Name.StartsWith(ConnectionStringsSection + ":", StringComparison.OrdinalIgnoreCase),
                    $"{Path.GetFileName(file)} holds the configuration section {property.Name}.");
            }

            if (string.Equals(file, defaultSettingsFile, StringComparison.Ordinal))
            {
                var root = document.RootElement;
                Assert.Equal(LoopbackUrl, root.GetProperty("Urls").GetString());

                var logging = root.GetProperty("Logging");
                var logLevels = logging.GetProperty("LogLevel");
                Assert.Equal("Information", logLevels.GetProperty("Default").GetString());
                Assert.Equal("Warning", logLevels.GetProperty("Microsoft.AspNetCore").GetString());

                var console = logging.GetProperty("Console");
                Assert.Equal("json", console.GetProperty("FormatterName").GetString());

                var formatter = console.GetProperty("FormatterOptions");
                Assert.False(formatter.GetProperty("IncludeScopes").GetBoolean());
                Assert.Equal("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", formatter.GetProperty("TimestampFormat").GetString());
                Assert.True(formatter.GetProperty("UseUtcTimestamp").GetBoolean());

                Assert.Equal(30, root.GetProperty("Database").GetProperty("CommandTimeoutSeconds").GetInt32());
                Assert.Equal("../../web/dist", root.GetProperty("Client").GetProperty("DistPath").GetString());
            }
        }
    }

    [Fact]
    public async Task Startup_warm_up_reads_every_form_without_logging_diagnostics_or_writing()
    {
        var store = new FakeDataStore(FakeForms.Empty(), FakeForms.Required());
        var permissions = new FakeFormPermissions(store.KnownViewIds);
        var logs = new LogCapture();
        await using var app = ApiHost.Build(new ApiHostOptions
        {
            DataStore = store,
            Permissions = permissions,
            Interpreter = new ThrowingInterpreter { ThrowOnAnalyze = true },
            LogCapture = logs,
        });
        logs.Clear(); // Exclude Build's configuration warning from the warm-up check.

        await ApiApplication.WarmUpAsync(app.Services);

        (string Method, int? ViewId)[] expected =
        [
            (nameof(IDataStore.ListFormsAsync), null),
            (nameof(IDataStore.GetFormAsync), FakeForms.EmptyViewId),
            (nameof(IDataStore.GetCheckCodeAsync), FakeForms.EmptyViewId),
            (nameof(IDataStore.GetFormAsync), FakeForms.RequiredViewId),
            (nameof(IDataStore.GetCheckCodeAsync), FakeForms.RequiredViewId),
        ];
        Assert.Equal(expected, store.Calls.Select(call => (call.Method, call.ViewId)));
        Assert.Equal(store.KnownViewIds, permissions.Calls);
        Assert.Empty(logs.Entries);
    }

    [Fact]
    public async Task Startup_warm_up_swallows_an_unavailable_store_and_logs_nothing()
    {
        var store = new FakeDataStore();
        var logs = new LogCapture();
        await using var app = ApiHost.Build(new ApiHostOptions { DataStore = store, LogCapture = logs });
        logs.Clear();
        store.FailWith(_ => FakeFailures.Unavailable());

        await ApiApplication.WarmUpAsync(app.Services).WaitAsync(TimeSpan.FromSeconds(7));

        Assert.Equal(nameof(IDataStore.ListFormsAsync), Assert.Single(store.Calls).Method);
        Assert.Empty(logs.Entries);
    }

    [Fact]
    public async Task Startup_warm_up_skips_the_store_when_the_configured_database_is_unreachable()
    {
        var store = new FakeDataStore(FakeForms.Empty());
        var logs = new LogCapture();
        await using var app = ApiHost.Build(new ApiHostOptions
        {
            Connection = ApiHostConnection.ClosedPort(Guid.NewGuid().ToString("N")),
            DataStore = store,
            LogCapture = logs,
        });
        logs.Clear(); // Exclude Build's client-assets diagnostic from the warm-up check.

        await ApiApplication.WarmUpAsync(app.Services).WaitAsync(TimeSpan.FromSeconds(7));

        Assert.Empty(store.Calls);
        Assert.Empty(logs.Entries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Startup_warm_up_stops_waiting_for_a_read_that_ignores_cancellation(bool cancelFromCaller)
    {
        var permissions = new SlowWarmUpPermissions();
        await using var app = ApiHost.Build(new ApiHostOptions
        {
            DataStore = new FakeDataStore(FakeForms.Empty()),
            Permissions = permissions,
        });
        using var cancellation = new CancellationTokenSource();
        var warmUp = ApiApplication.WarmUpAsync(app.Services, cancellation.Token);
        try
        {
            await permissions.Entered.Task.WaitAsync(TimeSpan.FromSeconds(4));
            if (cancelFromCaller)
            {
                cancellation.Cancel();
            }

            await warmUp.WaitAsync(cancelFromCaller ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(7));
        }
        finally
        {
            permissions.Release.SetResult(new FormPermissions(true, true));
        }
    }

    private sealed class SlowWarmUpPermissions : IFormPermissions
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<FormPermissions> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<FormPermissions> GetAsync(int viewId, CancellationToken ct)
        {
            Entered.SetResult();
            return Release.Task;
        }
    }

    private static IConfiguration Configuration(params (string Key, string? Value)[] settings) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(setting => KeyValuePair.Create(setting.Key, setting.Value)))
            .Build();

    /// <summary>
    /// One leak test's run-time values and the responses it collected: a marker that is the credential of the
    /// closed-port connection string and the message of the injected failure, a field-value sentinel, and a fresh
    /// log capture.
    /// </summary>
    private sealed class LeakProbe
    {
        private readonly List<string> responses = [];

        public LeakProbe()
        {
            Marker = Guid.NewGuid().ToString("N");
            Sentinel = "fv-" + Guid.NewGuid();
            Connection = ApiHostConnection.ClosedPort(Marker);
        }

        public string Marker { get; }

        public string Sentinel { get; }

        public ApiHostConnection Connection { get; }

        public LogCapture Logs { get; } = new();

        /// <summary>
        /// Sends one request and checks the raw response, decoded JSON property names and string values, and captured
        /// log with value-free assertions before checking the problem shape.
        /// </summary>
        public async Task<JsonElement> AssertProblemAsync(
            ApiHost host,
            HttpMethod method,
            string path,
            string? body,
            int status,
            string code)
        {
            using var response = await ContractHttp.SendAsync(
                host.Client, method, path, body is null ? null : ContractHttp.Json(body));

            var text = await TextOfAsync(response);
            responses.Add(text);
            var forbidden = Forbidden();
            AssertAbsent(forbidden, text, $"Response {responses.Count}");
            AssertAbsent(forbidden, Logs.AllText(), "The captured log");

            return await ProblemAssert.AssertProblemAsync(response, status, code);
        }

        /// <summary>
        /// Asserts that no collected response and no captured log entry holds a forbidden string. Failures name the
        /// string by its label, so the assertion message never repeats what it guards.
        /// </summary>
        public void AssertNothingLeaked(LogCapture logs)
        {
            Assert.NotEmpty(responses);
            var forbidden = Forbidden();
            for (var index = 0; index < responses.Count; index++)
            {
                AssertAbsent(forbidden, responses[index], $"Response {index + 1}");
            }

            AssertAbsent(forbidden, logs.AllText(), "The captured log");
        }

        private (string Label, string Text, StringComparison Comparison)[] Forbidden() =>
        [
            ("the connection string", TestDatabase.ClosedPortConnectionString(Marker), StringComparison.Ordinal),
            ("a Server= keyword", "Server=", StringComparison.OrdinalIgnoreCase),
            ("a Data Source= keyword", "Data Source=", StringComparison.OrdinalIgnoreCase),
            ("the closed-port data source", "127.0.0.1,1", StringComparison.Ordinal),
            ("the credential marker", Marker, StringComparison.Ordinal),
            ("the leaked SQL fragment", FakeFailures.LeakedSqlPrefix, StringComparison.Ordinal),
            ("the leaked SQL statement", FakeFailures.LeakedSql(Sentinel), StringComparison.Ordinal),
            ("the leaked connection fragment", FakeFailures.LeakedServer, StringComparison.Ordinal),
            ("the injected exception message", FakeFailures.SqlLeak(Marker, Sentinel).Message, StringComparison.Ordinal),
            ("the field-value sentinel", Sentinel, StringComparison.Ordinal),
        ];

        private static void AssertAbsent(
            IEnumerable<(string Label, string Text, StringComparison Comparison)> forbidden,
            string text,
            string source)
        {
            foreach (var (label, value, comparison) in forbidden)
            {
                Assert.False(text.Contains(value, comparison), $"{source} contains {label}.");
            }
        }

        // Keep the status line, headers and raw body, then add decoded JSON property names and string values.
        private static async Task<string> TextOfAsync(HttpResponseMessage response)
        {
            var text = new StringBuilder();
            text.Append(
                    CultureInfo.InvariantCulture,
                    $"HTTP/{response.Version} {(int)response.StatusCode} {response.ReasonPhrase}")
                .Append('\n');
            foreach (var (name, value) in ProblemAssert.CollectHeaders(response))
            {
                text.Append(name).Append(": ").Append(value).Append('\n');
            }

            var body = await response.Content.ReadAsStringAsync();
            text.Append('\n').Append(body);
            try
            {
                using var document = JsonDocument.Parse(body);
                text.Append('\n');
                AppendJsonText(text, document.RootElement);
            }
            catch (JsonException)
            {
                // Empty or non-JSON bodies are still scanned as raw text.
            }

            return text.ToString();
        }

        private static void AppendJsonText(StringBuilder text, JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject())
                    {
                        text.Append(property.Name).Append('\n');
                        AppendJsonText(text, property.Value);
                    }

                    break;
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray())
                    {
                        AppendJsonText(text, item);
                    }

                    break;
                case JsonValueKind.String:
                    text.Append(element.GetString()).Append('\n');
                    break;
            }
        }
    }
}

/// <summary>Runs proxy tests alone because they temporarily change the process-wide default HTTP proxy.</summary>
[CollectionDefinition(ApiHostProxyCollection.Name, DisableParallelization = true)]
public sealed class ApiHostProxyCollection
{
    internal const string Name = "ApiHost proxy";
}

/// <summary>Checks that the fixture's HTTP traffic reaches its own listener even when a proxy is configured.</summary>
[Collection(ApiHostProxyCollection.Name)]
public sealed class ApiHostProxyTests
{
    private const string ProxyMarkerHeader = "X-EpiInfo-Test-Proxy";
    private const string ProxyMarkerValue = "intercepted";
    private static readonly byte[] ProxyResponse = Encoding.ASCII.GetBytes(
        $"HTTP/1.1 502 Bad Gateway\r\n{ProxyMarkerHeader}: {ProxyMarkerValue}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");

    /// <summary>Proves the configured proxy intercepts ordinary loopback requests but receives none from the fixture.</summary>
    [Fact]
    public async Task The_fixture_client_reaches_its_listener_without_using_the_default_proxy()
    {
        const string formsPath = "api/forms";
        var previousProxy = HttpClient.DefaultProxy;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        listener.Start();
        var acceptedConnections = 0;
        var proxyTask = ServeProxyAsync();
        try
        {
            var proxyAddress = new Uri($"http://{listener.LocalEndpoint}", UriKind.Absolute);
            HttpClient.DefaultProxy = new WebProxy(proxyAddress) { BypassProxyOnLocal = false };
            await using var host = await ApiHost.StartAsync(
                new ApiHostOptions { DataStore = new FakeDataStore(FakeForms.Empty()) }, deadline.Token);

            using var defaultClient = new HttpClient(new SocketsHttpHandler());
            using var proxied = await defaultClient.GetAsync(new Uri(host.BaseAddress, formsPath), deadline.Token);
            Assert.Equal(HttpStatusCode.BadGateway, proxied.StatusCode);
            Assert.Equal(ProxyMarkerValue, Assert.Single(proxied.Headers.GetValues(ProxyMarkerHeader)));
            var countAfterControl = Volatile.Read(ref acceptedConnections);
            Assert.Equal(1, countAfterControl);

            using var direct = await host.Client.GetAsync(formsPath, deadline.Token);
            Assert.Equal(HttpStatusCode.OK, direct.StatusCode);
            Assert.False(direct.Headers.Contains(ProxyMarkerHeader));
            Assert.Equal(countAfterControl, Volatile.Read(ref acceptedConnections));
            Assert.Equal(ContractHttp.JsonMediaType, direct.Content.Headers.ContentType?.MediaType);
            using var body = JsonDocument.Parse(await direct.Content.ReadAsStringAsync(deadline.Token));
            var form = Assert.Single(body.RootElement.EnumerateArray());
            Assert.Equal(FakeForms.EmptyViewId, form.GetProperty("viewId").GetInt32());
            Assert.Equal(FakeForms.EmptyFormName, form.GetProperty("name").GetString());
        }
        finally
        {
            HttpClient.DefaultProxy = previousProxy;
            deadline.Cancel();
            await proxyTask;
        }

        async Task ServeProxyAsync()
        {
            try
            {
                while (true)
                {
                    using var client = await listener.AcceptTcpClientAsync(deadline.Token);
                    Interlocked.Increment(ref acceptedConnections);
                    using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    string? line;
                    do
                    {
                        line = await reader.ReadLineAsync(deadline.Token);
                    }
                    while (!string.IsNullOrEmpty(line));

                    if (line == string.Empty)
                    {
                        await stream.WriteAsync(ProxyResponse, deadline.Token);
                    }
                }
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                return;
            }
        }
    }
}

/// <summary>
/// Checks without a database that refused opens preserve their SQL error facts, values reach SQL Server commands as
/// typed, sized parameters, request-varying statements stay out of Dapper's process-wide statement cache, and a
/// malformed list filter is rejected before any statement uses the connection. Among the test projects, only this one
/// declares the SqlClient and Dapper packages.
/// </summary>
public sealed class SqlProviderSafetyTests
{
    private const string ClosedLoopbackDataSource = "127.0.0.1,1";
    private const int ScopedViewId = 17;

    [Fact(Timeout = 60000)]
    public async Task A_refused_open_preserves_the_provider_error_number_and_class()
    {
        var connectionString = ClosedPortConnectionString();
        await using var connection = new SqlConnection(connectionString);

        var refused = await CaptureAsync<SqlException>(() => connection.OpenAsync(CancellationToken.None));
        var expectedFacts = new SqlErrorFacts(refused.Number, refused.Class);
        var wrapped = new InvalidOperationException(null, new InvalidOperationException(null, refused));

        Assert.Equal(expectedFacts, SqlErrorFacts.FromException(refused));
        Assert.Equal(expectedFacts, SqlErrorFacts.FromException(wrapped));
        var unavailable = Assert.IsType<DataStoreUnavailableException>(
            SqlFailureClassifier.Classify(refused, duringOpen: true));
        Assert.True(ReferenceEquals(refused, unavailable.InnerException),
            "The classified failure does not preserve the original cause.");
        Assert.False(unavailable.OutcomeUnknown);

        var session = new SqlSession(new DataStoreOptions { ConnectionString = connectionString });
        var sessionFailure = await CaptureAsync<DataStoreUnavailableException>(() =>
            session.WithConnectionAsync(_ => Task.CompletedTask, CancellationToken.None));
        Assert.False(sessionFailure.OutcomeUnknown);
        var cause = Assert.IsType<SqlException>(sessionFailure.InnerException);
        Assert.Equal(new SqlErrorFacts(cause.Number, cause.Class), SqlErrorFacts.FromException(cause));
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
        await using var connection = new SqlConnection(ClosedPortConnectionString());
        var runner = new SqlCommandRunner(connection, transaction: null, new DataStoreOptions(), CancellationToken.None);
        var sql = $"SELECT @value /* {Guid.NewGuid():N} */";
        var parameters = new DbParameters().Add("value", 1, DbType.Int32);

        // Dapper looks up the parameter reader before opening the connection, so no SQL Server is needed.
        await CaptureAsync<SqlException>(() => method switch
        {
            nameof(SqlCommandRunner.QueryRowsAsync) => runner.QueryRowsAsync(sql, parameters),
            nameof(SqlCommandRunner.QueryRowSetsAsync) => runner.QueryRowSetsAsync(sql, parameters),
            nameof(SqlCommandRunner.QueryAsync) => runner.QueryAsync<int>(sql, parameters),
            nameof(SqlCommandRunner.QuerySingleOrDefaultAsync) => runner.QuerySingleOrDefaultAsync<int>(sql, parameters),
            nameof(SqlCommandRunner.ExecuteScalarAsync) => runner.ExecuteScalarAsync<int>(sql, parameters),
            nameof(SqlCommandRunner.ExecuteAsync) => runner.ExecuteAsync(sql, parameters),
            _ => throw new ArgumentOutOfRangeException(nameof(method)),
        });

        Assert.Empty(SqlMapper.GetCachedSQL().Where(entry => entry.Item2 == sql).Select(entry => entry.Item2));
    }

    [Theory]
    [InlineData(0, "\0")]
    [InlineData(3997, "_")]
    public async Task The_list_rejects_an_invalid_q_before_using_the_connection(int letters, string suffix)
    {
        using var connection = new SqlConnection();
        var runner = new SqlCommandRunner(connection, transaction: null, new DataStoreOptions(), CancellationToken.None);
        var loaded = ScopedForm(ScopedViewId, optionsRead: false);
        var q = new string('a', letters) + suffix;

        var exception = await CaptureAsync<InvalidOperationException>(() =>
            RecordReader.ListAsync(runner, loaded, q, includeDeleted: false, page: 1, pageSize: 50));
        Assert.True(exception.Source == typeof(RecordReader).Assembly.GetName().Name &&
            exception.Message == "The list filter is not a valid LIKE pattern and must be rejected before the store is called.",
            "Expected the store's fixed list-filter error before the connection was used.");
    }

    [Fact]
    public async Task ToDynamicParameters_materialises_each_entry_with_its_sql_binding()
    {
        var parameters = new DbParameters()
            .Add("uk", 42, DbType.Int32)
            .AddWrite("v0", ColumnFamily.Text, 20, codePage: null, "555-123-4567")
            .AddWrite("v1", ColumnFamily.Date, capacity: null, codePage: null, value: null)
            .AddSearchOperand("c0", 5.0d)
            .AddLookupText("id", "0f8fad5b-d9cb-469f-a165-70867728950e")
            .AddText("res", "EpiInfo/CaseReport", 255)
            .Add("offset", 3_000_000_000L, DbType.Int64)
            .AddWrite("v2", ColumnFamily.LongText, -1, codePage: null, "Notes")
            .AddWrite("v3", ColumnFamily.Number, capacity: null, codePage: null, 98.25d)
            .AddWrite("v4", ColumnFamily.Int16, capacity: null, codePage: null, (short)2)
            .AddWrite("v5", ColumnFamily.Boolean, capacity: null, codePage: null, true);

        var bound = await MaterialiseAsync(parameters);

        Assert.Equal(11, bound.Length);
        AssertBinding(bound, "uk", DbType.Int32, SqlDbType.Int, 0, 42);
        AssertBinding(bound, "offset", DbType.Int64, SqlDbType.BigInt, 0, 3_000_000_000L);
        AssertBinding(bound, "v0", DbType.String, SqlDbType.NVarChar, 20, "555-123-4567");
        AssertBinding(bound, "v1", DbType.DateTime, SqlDbType.DateTime, 0, DBNull.Value);
        AssertBinding(bound, "v2", DbType.String, SqlDbType.NVarChar, -1, "Notes");
        AssertBinding(bound, "v3", DbType.Double, SqlDbType.Float, 0, 98.25d);
        AssertBinding(bound, "v4", DbType.Int16, SqlDbType.SmallInt, 0, (short)2);
        AssertBinding(bound, "v5", DbType.Boolean, SqlDbType.Bit, 0, true);
        AssertBinding(bound, "c0", DbType.Double, SqlDbType.Float, 0, 5.0d);
        AssertBinding(bound, "id", DbType.String, SqlDbType.NVarChar, -1, "0f8fad5b-d9cb-469f-a165-70867728950e");
        AssertBinding(bound, "res", DbType.String, SqlDbType.NVarChar, 255, "EpiInfo/CaseReport");
    }

    [Theory]
    [InlineData(ColumnFamily.Text, 65001, 4, "\U0001F600")]
    [InlineData(ColumnFamily.Text, 65001, 4, "éé")]
    [InlineData(ColumnFamily.Text, 65001, 4, "ééé")]
    [InlineData(ColumnFamily.Text, 65001, 4, "éé\u00A0")]
    [InlineData(ColumnFamily.Text, 1252, 4, "é€ab")]
    [InlineData(ColumnFamily.LongText, 932, 4, "日本語")]
    [InlineData(ColumnFamily.Text, 932, 4, "日本語 ")]
    [InlineData(ColumnFamily.Text, 932, 5, "あいう")]
    [InlineData(ColumnFamily.Text, 932, 5, "あい ")]
    [InlineData(ColumnFamily.Text, null, 4, "\U0001F600 ")]
    [InlineData(ColumnFamily.Text, 65001, -1, "é\U0001F600", 2000)]
    public async Task Accepted_write_text_materialises_without_trimming_or_truncation(
        ColumnFamily family, int? codePage, int capacity, string text, int repetitions = 1)
    {
        var value = string.Concat(Enumerable.Repeat(text, repetitions));
        var parameters = new DbParameters().AddWrite("v0", family, capacity, codePage, value);
        var entry = Assert.Single(parameters.Entries);
        Assert.NotNull(entry.Size);

        var bound = await MaterialiseAsync(parameters);

        Assert.Single(bound);
        AssertBinding(bound, "v0", entry.DbType, SqlDbType.NVarChar, entry.Size.Value, value);
    }

    public static TheoryData<FieldType, string, object, DbType, SqlDbType> ParsedSearchOperands => new()
    {
        { FieldType.Text, "*sv-quote';--*", "%sv-quote;--%", DbType.String, SqlDbType.NVarChar },
        { FieldType.LegalValues, "Watery", "Watery", DbType.String, SqlDbType.NVarChar },
        { FieldType.Text, new string('e', 4001) + "Z", new string('e', 4001) + "Z", DbType.String, SqlDbType.NVarChar },
        { FieldType.Multiline, new string('m', 5000), new string('m', 5000), DbType.String, SqlDbType.NVarChar },
        { FieldType.Number, ">=5", 5.0d, DbType.Double, SqlDbType.Float },
        { FieldType.Option, "<>-32768", short.MinValue, DbType.Int16, SqlDbType.SmallInt },
        { FieldType.Date, "<1700-01-01", new DateTime(1700, 1, 1), DbType.DateTime2, SqlDbType.DateTime2 },
        { FieldType.Checkbox, "TRUE", true, DbType.Boolean, SqlDbType.Bit },
    };

    [Theory]
    [MemberData(nameof(ParsedSearchOperands))]
    public async Task Parsed_search_operands_materialise_with_their_sql_bindings(
        FieldType type, string raw, object expectedOperand, DbType expectedType, SqlDbType expectedSqlType)
    {
        var operand = SearchCriterionParser.ParseValidated(type, raw).Operand;
        Assert.NotNull(operand);
        var parameters = new DbParameters().AddSearchOperand("c0", operand);

        var bound = await MaterialiseAsync(parameters);

        Assert.Single(bound);
        AssertBinding(bound, "c0", expectedType, expectedSqlType, expectedType == DbType.String ? -1 : 0, expectedOperand);
    }

    [Theory]
    [InlineData('a', 3998)]
    [InlineData('%', 1999)]
    public async Task A_q_pattern_at_the_like_limit_materialises_unshortened(char character, int count)
    {
        Assert.True(LikePatterns.TryBuildContains(new string(character, count), out var pattern));
        Assert.Equal(4000, pattern.Length);
        var parameters = new DbParameters().AddSearchOperand("q", pattern);

        var bound = await MaterialiseAsync(parameters);

        Assert.Single(bound);
        AssertBinding(bound, "q", DbType.String, SqlDbType.NVarChar, -1, pattern);
    }

    private static string ClosedPortConnectionString() => new SqlConnectionStringBuilder
    {
        DataSource = ClosedLoopbackDataSource,
        InitialCatalog = "EpiRehearsal",
        UserID = "probe",
        ConnectTimeout = 1,
        ConnectRetryCount = 0,
        Encrypt = SqlConnectionEncryptOption.Mandatory,
        TrustServerCertificate = true,
        Pooling = false,
    }.ConnectionString;

    private static LoadedForm ScopedForm(int viewId, bool optionsRead)
    {
        const string table = "Survey";
        var raw = new RawFormMetadata(new RawView(viewId, table), [], []);
        var resolution = PhysicalSchema.Resolve(
            [new(table, "UniqueKey", "int", 4), new(table, "RecStatus", "smallint", 2),
                new(table, "FKEY", "nvarchar", 510), new(table, "GlobalRecordId", "nvarchar", 510)],
            raw, []);
        var built = FormDefinitionBuilder.Build(resolution.Raw);
        return new LoadedForm(built.Definition, FormSchema.Create(built.Definition, resolution), built.Notes, optionsRead);
    }

    // Report only types so an unexpected provider failure never exposes its message.
    private static async Task<T> CaptureAsync<T>(Func<Task> call) where T : Exception
    {
        var failure = await Record.ExceptionAsync(call);
        if (failure is T expected && failure.GetType() == typeof(T))
        {
            return expected;
        }

        Assert.Fail(failure is null
            ? $"Expected {typeof(T).FullName}, but the call completed."
            : $"Expected {typeof(T).FullName}, but {failure.GetType().FullName} was thrown.");
        throw new UnreachableException();
    }

    private static async Task<SqlParameter[]> MaterialiseAsync(DbParameters parameters)
    {
        using var connection = new CapturingConnection();
        var failure = await Record.ExceptionAsync(() => connection.ExecuteAsync(new CommandDefinition(
            "SELECT 1", parameters.ToDynamicParameters(), commandType: CommandType.Text)));
        Assert.True(failure is null, $"Parameter materialisation failed with {failure?.GetType().FullName}.");
        return Assert.IsType<SqlParameter[]>(connection.ExecutedParameters);
    }

    private static void AssertBinding(
        SqlParameter[] parameters, string name, DbType dbType, SqlDbType sqlDbType, int size, object value)
    {
        var parameter = Assert.Single(parameters, p => p.ParameterName == name);
        Assert.Equal(dbType, parameter.DbType);
        Assert.Equal(sqlDbType, parameter.SqlDbType);
        Assert.Equal(size, parameter.Size);
        Assert.Equal(ParameterDirection.Input, parameter.Direction);
        if (value is string text)
        {
            Assert.Equal(text, Assert.IsType<string>(parameter.Value));
        }
        else
        {
            Assert.Equal(value, parameter.Value);
        }
    }

    // Dapper sees a DbConnection/DbCommand; only parameter creation and storage use SqlClient.
    private sealed class CapturingConnection : DbConnection
    {
        private ConnectionState _state;

        public SqlParameter[]? ExecutedParameters { get; private set; }

        [AllowNull]
        public override string ConnectionString { get => string.Empty; set => throw new NotSupportedException(); }
        public override string Database => throw new NotSupportedException();
        public override string DataSource => throw new NotSupportedException();
        public override string ServerVersion => throw new NotSupportedException();
        public override ConnectionState State => _state;

        public override void Open() => _state = ConnectionState.Open;
        public override void Close() => _state = ConnectionState.Closed;
        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();
        protected override DbCommand CreateDbCommand() => new CapturingCommand(this);

        private sealed class CapturingCommand(CapturingConnection connection) : DbCommand
        {
            private readonly SqlCommand _command = new();

            [AllowNull]
            public override string CommandText { get => _command.CommandText; set => _command.CommandText = value; }
            public override int CommandTimeout { get => _command.CommandTimeout; set => _command.CommandTimeout = value; }
            public override CommandType CommandType { get => _command.CommandType; set => _command.CommandType = value; }
            public override bool DesignTimeVisible { get => _command.DesignTimeVisible; set => _command.DesignTimeVisible = value; }
            public override UpdateRowSource UpdatedRowSource { get => _command.UpdatedRowSource; set => _command.UpdatedRowSource = value; }
            protected override DbConnection? DbConnection { get => connection; set => throw new NotSupportedException(); }
            protected override DbTransaction? DbTransaction { get; set; }
            protected override DbParameterCollection DbParameterCollection => _command.Parameters;

            public override int ExecuteNonQuery()
            {
                connection.ExecutedParameters = _command.Parameters.Cast<SqlParameter>().ToArray();
                return -1; // SELECT has no affected row count.
            }

            public override void Cancel() => throw new NotSupportedException();
            public override void Prepare() => throw new NotSupportedException();
            public override object ExecuteScalar() => throw new NotSupportedException();
            protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => throw new NotSupportedException();
            protected override DbParameter CreateDbParameter() => _command.CreateParameter();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    _command.Dispose();
                }

                base.Dispose(disposing);
            }
        }
    }
}
