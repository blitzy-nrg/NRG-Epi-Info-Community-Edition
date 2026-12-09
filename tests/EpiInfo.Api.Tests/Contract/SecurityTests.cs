using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using EpiInfo.Api.Errors;
using EpiInfo.Api.Hosting;
using EpiInfo.Api.Tests.Infrastructure;
using EpiInfo.Domain;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Xunit;

namespace EpiInfo.Api.Tests.Contract;

/// <summary>
/// The API's security limits: it listens on <c>http://127.0.0.1:&lt;port&gt;</c> only, answers cross-origin requests
/// without CORS headers, and never lets the connection string, SQL text or a field value reach a response or a log
/// entry, in the Production and the Development environment alike; no API settings file holds a connection string.
/// </summary>
/// <remarks>
/// No test needs a database. The only SQL connection attempted is the deliberate one to the closed port
/// <c>127.0.0.1,1</c>, whose credential is a run-time marker, so the class carries no Integration trait.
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

    // ---------------------------------------------------------------- listen address, checked before binding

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

        Assert.NotEmpty(host.Addresses);
        Assert.All(host.Addresses, address =>
        {
            var uri = new Uri(address, UriKind.Absolute);
            Assert.Equal(Uri.UriSchemeHttp, uri.Scheme);
            Assert.Equal(LoopbackAddress, uri.Host);
            Assert.NotEqual(0, uri.Port);
        });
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

    // ---------------------------------------------------------------- CORS: the client is served from the same origin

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

    [Fact]
    public async Task A_preflight_request_is_answered_without_cors_headers()
    {
        await using var host = await ApiHost.StartAsync(new ApiHostOptions { DataStore = new FakeDataStore() });

        using var response = await ContractHttp.SendAsync(
            host.Client,
            HttpMethod.Options,
            FormsPath,
            headers:
            [
                KeyValuePair.Create("Origin", CrossOrigin),
                KeyValuePair.Create("Access-Control-Request-Method", "POST"),
                KeyValuePair.Create("Access-Control-Request-Headers", "content-type"),
            ]);

        // Whatever the status, a browser refuses the cross-origin call without an Access-Control-Allow-* header.
        AssertNoCorsHeaders(response);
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

    // ---------------------------------------------------------------- redaction: no credential, SQL text or value leaks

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
            FormsPath,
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
        AssertFailureLogged(host.Logs, LogLevel.Warning);
        probe.AssertNothingLeaked(host.Logs);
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
            FormsPath,
            null,
            StatusCodes.Status500InternalServerError,
            ProblemCodes.InternalError);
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
        AssertFailureLogged(host.Logs, LogLevel.Error);
        probe.AssertNothingLeaked(host.Logs);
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

    private static string ValuesBody(string field, string value) =>
        JsonSerializer.Serialize(new Dictionary<string, Dictionary<string, string>>
        {
            ["values"] = new() { [field] = value },
        });

    // ---------------------------------------------------------------- configuration: no committed connection string

    [Fact]
    public void No_api_settings_file_holds_a_connection_string_section()
    {
        var files = RepositoryPaths.ApiSettingsFiles;
        Assert.Contains(files, file => string.Equals(Path.GetFileName(file), "appsettings.json", StringComparison.Ordinal));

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
        }
    }

    // ---------------------------------------------------------------- shared helpers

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

        /// <summary>Sends one request, asserts its problem body and keeps the whole response as text.</summary>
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

            responses.Add(await TextOfAsync(response));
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

        // The status line, every response and content header as "name: value", and the body.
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

            text.Append('\n').Append(await response.Content.ReadAsStringAsync());
            return text.ToString();
        }
    }
}
