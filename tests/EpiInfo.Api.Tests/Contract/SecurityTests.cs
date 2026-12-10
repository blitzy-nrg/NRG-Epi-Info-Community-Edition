using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using EpiInfo.Api.Errors;
using EpiInfo.Api.Hosting;
using EpiInfo.Api.Tests.Infrastructure;
using EpiInfo.Domain;
using EpiInfo.Domain.Permissions;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace EpiInfo.Api.Tests.Contract;

/// <summary>
/// The API's security limits: it listens on <c>http://127.0.0.1:&lt;port&gt;</c> only, answers cross-origin requests
/// without CORS headers, and never lets the connection string, SQL text or a field value reach a response or a log
/// entry, in the Production and the Development environment alike; no API settings file holds a connection string.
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

    [Fact]
    public void Api_settings_enable_timestamped_json_logging_and_hold_no_connection_string_section()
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
                var console = document.RootElement.GetProperty("Logging").GetProperty("Console");
                Assert.Equal("json", console.GetProperty("FormatterName").GetString());

                var formatter = console.GetProperty("FormatterOptions");
                Assert.False(formatter.GetProperty("IncludeScopes").GetBoolean());
                Assert.Equal("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", formatter.GetProperty("TimestampFormat").GetString());
                Assert.True(formatter.GetProperty("UseUtcTimestamp").GetBoolean());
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
