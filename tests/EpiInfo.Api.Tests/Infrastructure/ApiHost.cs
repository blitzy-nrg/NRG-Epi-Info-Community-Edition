using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Net;
using System.Text;
using System.Text.Json;
using EpiInfo.Api.Hosting;
using EpiInfo.CheckCode;
using EpiInfo.Domain;
using EpiInfo.Domain.Contracts;
using EpiInfo.Domain.Permissions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace EpiInfo.Api.Tests.Infrastructure;

/// <summary>
/// The connection string an <see cref="ApiHost"/> hands to the API under test as <c>ConnectionStrings:EpiInfo</c>.
/// </summary>
/// <remarks>
/// The value carries a credential, so it is held privately and only <see cref="Resolve"/> returns it; the record's
/// <see cref="ToString"/> names the kind of connection and never the string, so a theory row or an assertion message
/// cannot print it.
/// </remarks>
public sealed record ApiHostConnection
{
    private readonly ConnectionKind kind;
    private readonly string? connectionString;

    private ApiHostConnection(ConnectionKind kind, string? connectionString)
    {
        this.kind = kind;
        this.connectionString = connectionString;
    }

    private enum ConnectionKind
    {
        None,
        TestDatabase,
        ClosedPort,
        Explicit,
    }

    /// <summary>
    /// No connection string. The host still sets <c>ConnectionStrings:EpiInfo</c>, to an empty value, so an ambient
    /// <c>ConnectionStrings__EpiInfo</c> variable never reaches the API: it starts, logs its warning, and every data
    /// endpoint and <c>/health</c> answer 503.
    /// </summary>
    public static ApiHostConnection None { get; } = new(ConnectionKind.None, null);

    /// <summary>
    /// The integration database of <see cref="Infrastructure.TestDatabase.Resolve"/>, resolved each time a host is
    /// built, so a host built before the environment is configured fails with that rule's not-configured message.
    /// </summary>
    public static ApiHostConnection TestDatabase { get; } = new(ConnectionKind.TestDatabase, null);

    /// <summary>
    /// A connection to the closed loopback port <c>127.0.0.1,1</c> whose secret is <paramref name="marker"/>, from
    /// <see cref="Infrastructure.TestDatabase.ClosedPortConnectionString"/>, for 503 and leak tests.
    /// </summary>
    /// <param name="marker">A unique, non-empty value the test searches for in responses and logs.</param>
    /// <exception cref="ArgumentException"><paramref name="marker"/> is null or empty.</exception>
    public static ApiHostConnection ClosedPort(string marker) =>
        new(ConnectionKind.ClosedPort, Infrastructure.TestDatabase.ClosedPortConnectionString(marker));

    /// <summary>
    /// A connection string the test supplies as it is. A blank string counts as missing in the API, like
    /// <see cref="None"/>.
    /// </summary>
    /// <param name="connectionString">The connection string.</param>
    /// <exception cref="ArgumentNullException"><paramref name="connectionString"/> is null.</exception>
    public static ApiHostConnection Explicit(string connectionString)
    {
        ArgumentNullException.ThrowIfNull(connectionString);
        return new ApiHostConnection(ConnectionKind.Explicit, connectionString);
    }

    /// <summary>Returns the connection string this value stands for, or null for <see cref="None"/>.</summary>
    /// <exception cref="InvalidOperationException">
    /// For <see cref="TestDatabase"/>: the integration database is not configured, or its configured connection string
    /// is not usable.
    /// </exception>
    public string? Resolve() => kind switch
    {
        ConnectionKind.None => null,
        ConnectionKind.TestDatabase => Infrastructure.TestDatabase.Resolve().ConnectionString,
        _ => connectionString,
    };

    /// <summary>Names the kind of connection only, never the connection string.</summary>
    public override string ToString() => $"{nameof(ApiHostConnection)} {{ {kind} }}";
}

/// <summary>What an <see cref="ApiHost"/> builds: environment, connection, settings and service replacements.</summary>
/// <remarks>
/// Every member is optional. The defaults host the real application in the Production environment with no
/// connection string, the real SQL Server store and permission reader, the real interpreter and a new
/// <see cref="Infrastructure.LogCapture"/>.
/// </remarks>
public sealed class ApiHostOptions
{
    /// <summary>The host environment, <see cref="Environments.Production"/> (the default) or <see cref="Environments.Development"/>.</summary>
    public string Environment { get; init; } = Environments.Production;

    /// <summary>The connection string the API reads as <c>ConnectionStrings:EpiInfo</c>; <see cref="ApiHostConnection.None"/> by default.</summary>
    public ApiHostConnection Connection { get; init; } = ApiHostConnection.None;

    /// <summary>
    /// Configuration values that override both the host's defaults and every other source, for example
    /// <c>Database:CommandTimeoutSeconds</c>, <c>Client:DistPath</c>, <c>urls</c>, <c>Kestrel:Endpoints:...</c> or
    /// <c>http_ports</c>. Keys compare ignoring case, as configuration keys do. Empty by default.
    /// </summary>
    public IReadOnlyDictionary<string, string?> Settings { get; init; } = ReadOnlyDictionary<string, string?>.Empty;

    /// <summary>
    /// The store that replaces <c>SqlServerDataStore</c>. A <see cref="FakeDataStore"/> defaults to granting both
    /// permissions only for its known forms. Any other replacement store requires explicit <see cref="Permissions"/>
    /// to build the host, rather than falling back to the SQL Server permission reader.
    /// </summary>
    public IDataStore? DataStore { get; init; }

    /// <summary>The permissions that replace the SQL Server permission reader.</summary>
    public IFormPermissions? Permissions { get; init; }

    /// <summary>
    /// The interpreter that replaces the real one, registered as both <see cref="CheckCodeInterpreter"/> (which the
    /// form service takes for <see cref="CheckCodeInterpreter.ListBlocks"/>) and <see cref="ICheckCodeInterpreter"/>.
    /// </summary>
    public CheckCodeInterpreter? Interpreter { get; init; }

    /// <summary>The capture that receives the host's log entries; a new instance when null.</summary>
    public LogCapture? LogCapture { get; init; }

    /// <summary>An extra hook over the builder, run after every other override and before the listen check.</summary>
    public Action<WebApplicationBuilder>? Configure { get; init; }
}

/// <summary>
/// The real API, composed by <see cref="ApiApplication.Build"/> and served by Kestrel on a dynamic
/// <c>127.0.0.1</c> port, with an <see cref="HttpClient"/> bound to it. Every API test reaches the application
/// through this class.
/// </summary>
/// <remarks>
/// <para>
/// No in-memory test server is used: requests cross a real socket, so the 1 MB body cap, routing's 413 and 415, and
/// the loopback binding are the production ones. The content root is <c>src/EpiInfo.Api</c>, so the committed
/// <c>appsettings.json</c>, with its logging levels and JSON console formatter, is loaded as in production.
/// The host masks the command timeout from JSON and the environment to exercise the code default unless a test
/// supplies an override in <see cref="ApiHostOptions.Settings"/>.
/// </para>
/// <para>
/// Each host has its own port and <see cref="LogCapture"/>, and the class keeps no static state, so hosts run in
/// parallel across test classes.
/// </para>
/// </remarks>
public sealed class ApiHost : IAsyncDisposable
{
    private const string DynamicLoopbackUrl = "http://127.0.0.1:0";
    private const string ConnectionStringKey = "ConnectionStrings:EpiInfo";
    private const string CommandTimeoutKey = "Database:CommandTimeoutSeconds";
    private const string ClientDistPathKey = "Client:DistPath";
    private const string StopFailureKey = "ApiHost.StopFailure";
    private const string DisposeFailureKey = "ApiHost.DisposeFailure";

    private readonly WebApplication app;
    private int disposed;

    private ApiHost(WebApplication app, LogCapture logs, IReadOnlyList<string> addresses)
    {
        this.app = app;
        Logs = logs;
        Addresses = addresses;
        BaseAddress = new Uri(addresses[0].EndsWith('/') ? addresses[0] : addresses[0] + "/", UriKind.Absolute);
        Client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false }) { BaseAddress = BaseAddress };
    }

    /// <summary>Every address the server reports listening on, each <c>http://127.0.0.1:&lt;port&gt;</c>.</summary>
    public IReadOnlyList<string> Addresses { get; }

    /// <summary>The first listening address with a trailing slash, <c>http://127.0.0.1:&lt;port&gt;/</c>.</summary>
    public Uri BaseAddress { get; }

    /// <summary>
    /// Connects directly to the host's listener at <see cref="BaseAddress"/>, never through a configured or ambient proxy,
    /// and returns redirects unchanged. The client is disposed with the host.
    /// </summary>
    public HttpClient Client { get; }

    /// <summary>Describes an HTTP response media type without quoting arbitrary header text.</summary>
    internal static string DescribeMediaType(string? mediaType) => mediaType?.ToLowerInvariant() switch
    {
        "application/json" => "application/json",
        "application/problem+json" => "application/problem+json",
        "text/plain" => "text/plain",
        "text/html" => "text/html",
        null => "no content type",
        _ => "another media type",
    };

    /// <summary>Labels a test request without disclosing query strings or dynamic path segments.</summary>
    internal static string DescribeRequest(HttpRequestMessage? request)
    {
        if (request is null)
        {
            return "The request";
        }

        var route = request.RequestUri is { IsAbsoluteUri: true } uri
            ? uri.AbsolutePath.Split('/') switch
            {
                ["", "health"] => "/health",
                ["", "api", "forms"] => "/api/forms",
                ["", "api", "forms", _] => "/api/forms/{viewId}",
                ["", "api", "forms", _, "records"] => "/api/forms/{viewId}/records",
                ["", "api", "forms", _, "records", "count"] => "/api/forms/{viewId}/records/count",
                ["", "api", "forms", _, "records", "search"] => "/api/forms/{viewId}/records/search",
                ["", "api", "forms", _, "records", "at", _] => "/api/forms/{viewId}/records/at/{position}",
                ["", "api", "forms", _, "records", _] => "/api/forms/{viewId}/records/{globalRecordId}",
                ["", "api", "forms", _, "checkcode", "field-event"] => "/api/forms/{viewId}/checkcode/field-event",
                _ => "(unknown route)",
            }
            : "(unknown route)";
        return $"{request.Method} {route}";
    }

    /// <summary>The application's services, for example its <c>DataStoreOptions</c>.</summary>
    public IServiceProvider Services => app.Services;

    /// <summary>Every log entry the application wrote; it stays readable after the host is disposed.</summary>
    public LogCapture Logs { get; }

    /// <summary>
    /// Composes the application for <paramref name="options"/> without starting it. The caller owns the returned
    /// application and disposes it.
    /// </summary>
    /// <param name="options">The environment, connection, settings and replacements.</param>
    /// <returns>The composed application, not yet listening.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="options"/>, its <see cref="ApiHostOptions.Connection"/> or its <see cref="ApiHostOptions.Settings"/> is null.
    /// </exception>
    /// <exception cref="ArgumentException"><see cref="ApiHostOptions.Environment"/> is blank.</exception>
    /// <exception cref="LoopbackGuardException">
    /// The effective listen configuration is refused, for example <c>urls</c> set to <c>http://0.0.0.0:5000</c>;
    /// nothing binds.
    /// </exception>
    /// <exception cref="InvalidOperationException"><see cref="ApiHostConnection.TestDatabase"/> is not configured.</exception>
    /// <exception cref="ApiConfigurationException">The nonblank database command timeout is not a positive integer.</exception>
    public static WebApplication Build(ApiHostOptions options) => Build(options, out _);

    /// <summary>
    /// Composes the application for <paramref name="options"/> without starting it, and returns the
    /// <see cref="LogCapture"/> it logs to: <see cref="ApiHostOptions.LogCapture"/>, or a new one when that is null.
    /// The caller owns the returned application and disposes it.
    /// </summary>
    /// <param name="options">The environment, connection, settings and replacements.</param>
    /// <param name="logs">The capture registered with the application's logging.</param>
    /// <returns>The composed application, not yet listening.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="options"/>, its <see cref="ApiHostOptions.Connection"/> or its <see cref="ApiHostOptions.Settings"/> is null.
    /// </exception>
    /// <exception cref="ArgumentException"><see cref="ApiHostOptions.Environment"/> is blank.</exception>
    /// <exception cref="LoopbackGuardException">The effective listen configuration is refused; nothing binds.</exception>
    /// <exception cref="InvalidOperationException"><see cref="ApiHostConnection.TestDatabase"/> is not configured.</exception>
    /// <exception cref="ApiConfigurationException">The nonblank database command timeout is not a positive integer.</exception>
    public static WebApplication Build(ApiHostOptions options, out LogCapture logs)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Environment);
        ArgumentNullException.ThrowIfNull(options.Connection);
        ArgumentNullException.ThrowIfNull(options.Settings);

        var capture = options.LogCapture ?? new LogCapture();
        var settings = HostSettings(options);
        string[] args =
        [
            $"--environment={options.Environment}",
            $"--contentRoot={RepositoryPaths.ApiProjectDirectory}",
        ];

        var app = ApiApplication.Build(args, builder =>
        {
            // Added last, so these values win over appsettings.json, ambient environment variables and the
            // command line.
            builder.Configuration.AddInMemoryCollection(settings);

            // The application's own filter rules and log floor apply to the capture as to every provider.
            builder.Logging.AddProvider(capture);

            ReplaceServices(builder.Services, options);
            options.Configure?.Invoke(builder);
        });

        logs = capture;
        return app;
    }

    /// <summary>
    /// Builds and starts the application on a dynamic loopback port, then verifies its listeners as
    /// <c>Program.cs</c> does. A failed start stops and disposes the application before the failure propagates.
    /// </summary>
    /// <param name="options">The environment, connection, settings and replacements.</param>
    /// <param name="ct">Cancels the start.</param>
    /// <returns>The started host; dispose it to stop the server.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="options"/>, its <see cref="ApiHostOptions.Connection"/> or its <see cref="ApiHostOptions.Settings"/> is null.
    /// </exception>
    /// <exception cref="ArgumentException"><see cref="ApiHostOptions.Environment"/> is blank.</exception>
    /// <exception cref="LoopbackGuardException">
    /// The listen configuration is refused, or the server reports an address other than <c>127.0.0.1</c>.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// <see cref="ApiHostConnection.TestDatabase"/> is not configured, or the server exposes no listening address.
    /// </exception>
    /// <exception cref="ApiConfigurationException">The nonblank database command timeout is not a positive integer.</exception>
    public static async Task<ApiHost> StartAsync(ApiHostOptions options, CancellationToken ct = default)
    {
        var app = Build(options, out var logs);
        try
        {
            await app.StartAsync(ct);
            LoopbackGuard.VerifyListening(app);
            return new ApiHost(app, logs, ReadAddresses(app));
        }
        catch (Exception failure)
        {
            await ReleaseAfterFailedStartAsync(app, failure);
            throw;
        }
    }

    /// <summary>Disposes <see cref="Client"/>, then stops and disposes the application. Later calls do nothing.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        Client.Dispose();
        try
        {
            await app.StopAsync(CancellationToken.None);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    private static Dictionary<string, string?> HostSettings(ApiHostOptions options)
    {
        // Case-insensitive like configuration keys: the in-memory provider rejects two keys that differ only in
        // case, so a caller's "Urls" must replace the default "urls" rather than sit beside it.
        var settings = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            [WebHostDefaults.ServerUrlsKey] = DynamicLoopbackUrl,

            // Empty, not absent, so ambient port variables never reach the listen check.
            [WebHostDefaults.HttpPortsKey] = string.Empty,
            [WebHostDefaults.HttpsPortsKey] = string.Empty,
            ["ASPNETCORE_HTTP_PORTS"] = string.Empty,
            ["ASPNETCORE_HTTPS_PORTS"] = string.Empty,
            ["DOTNET_HTTP_PORTS"] = string.Empty,
            ["DOTNET_HTTPS_PORTS"] = string.Empty,

            // An empty value masks an ambient ConnectionStrings__EpiInfo; the API treats a blank string as missing.
            [ConnectionStringKey] = options.Connection.Resolve() ?? string.Empty,

            // A null value masks JSON and ambient timeout settings, so the API uses its code default.
            [CommandTimeoutKey] = null,

            // A directory that never exists, so no test serves a web/dist left by a client build.
            [ClientDistPathKey] = Path.Combine(Path.GetTempPath(), "epiinfo-api-host", Guid.NewGuid().ToString("N"), "dist"),
        };

        foreach (var (key, value) in options.Settings)
        {
            settings[key] = value;
        }

        return settings;
    }

    private static void ReplaceServices(IServiceCollection services, ApiHostOptions options)
    {
        if (options.DataStore is { } store)
        {
            services.RemoveAll<IDataStore>();
            services.AddSingleton<IDataStore>(store);
        }

        var permissions = options.Permissions ?? (options.DataStore switch
        {
            null => null,
            FakeDataStore fakeStore => new FakeFormPermissions(fakeStore.KnownViewIds),
            _ => throw new ArgumentException(
                $"A replacement store other than {nameof(FakeDataStore)} requires explicit {nameof(ApiHostOptions.Permissions)}.",
                nameof(options)),
        });
        if (permissions is not null)
        {
            services.RemoveAll<IFormPermissions>();
            services.AddSingleton<IFormPermissions>(permissions);
        }

        if (options.Interpreter is { } interpreter)
        {
            // Both registrations change: the form service takes the concrete class, the field-event service the
            // interface.
            services.RemoveAll<CheckCodeInterpreter>();
            services.RemoveAll<ICheckCodeInterpreter>();
            services.AddSingleton<CheckCodeInterpreter>(interpreter);
            services.AddSingleton<ICheckCodeInterpreter>(interpreter);
        }
    }

    private static ReadOnlyCollection<string> ReadAddresses(WebApplication app)
    {
        var feature = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()
            ?? throw new InvalidOperationException("The server exposes no listening-address feature.");

        var addresses = feature.Addresses.ToArray();
        if (addresses.Length == 0)
        {
            throw new InvalidOperationException("The server reported no listening address.");
        }

        return Array.AsReadOnly(addresses);
    }

    // The start failure is what the test must see, so a failure while releasing the half-started application is
    // recorded on it by exception type instead of replacing it.
    private static async Task ReleaseAfterFailedStartAsync(WebApplication app, Exception failure)
    {
        try
        {
            await app.StopAsync(CancellationToken.None);
        }
        catch (Exception stopFailure)
        {
            failure.Data[StopFailureKey] = stopFailure.GetType().FullName;
        }

        try
        {
            await app.DisposeAsync();
        }
        catch (Exception disposeFailure)
        {
            failure.Data[DisposeFailureKey] = disposeFailure.GetType().FullName;
        }
    }
}

/// <summary>Builds and sends the requests of the contract tests.</summary>
internal static class ContractHttp
{
    /// <summary>The media type every JSON request body is sent with.</summary>
    public const string JsonMediaType = "application/json";

    /// <summary>The media type of <see cref="Text"/>.</summary>
    public const string TextMediaType = "text/plain";

    /// <summary>A UTF-8 body sent as <c>application/json</c> (with a <c>charset</c> parameter, which the API ignores).</summary>
    /// <param name="raw">The body text, sent as is, so malformed JSON can be sent too.</param>
    /// <returns>The content; the request that carries it disposes it.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="raw"/> is null.</exception>
    public static HttpContent Json(string raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        return new StringContent(raw, Encoding.UTF8, JsonMediaType);
    }

    /// <summary>A UTF-8 body sent as <c>text/plain</c>, for the 415 cases.</summary>
    /// <param name="raw">The body text.</param>
    /// <returns>The content; the request that carries it disposes it.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="raw"/> is null.</exception>
    public static HttpContent Text(string raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        return new StringContent(raw, Encoding.UTF8, TextMediaType);
    }

    /// <summary>Sends one request and returns its buffered response.</summary>
    /// <param name="client">The host's client; <paramref name="path"/> is resolved against its base address.</param>
    /// <param name="method">The HTTP method.</param>
    /// <param name="path">The path and query, for example <c>/api/forms/904/records?page=2</c>.</param>
    /// <param name="content">The body, or null for none; it is disposed with the request.</param>
    /// <param name="headers">
    /// Extra headers, sent without validation; a content header (for example <c>Content-Type</c>) goes on the
    /// content.
    /// </param>
    /// <returns>The response, with its body already read; the caller disposes it.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="client"/>, <paramref name="method"/> or <paramref name="path"/> is null.</exception>
    /// <exception cref="ArgumentException">A header can be placed neither on the request nor on its content.</exception>
    public static async Task<HttpResponseMessage> SendAsync(
        HttpClient client,
        HttpMethod method,
        string path,
        HttpContent? content = null,
        IEnumerable<KeyValuePair<string, string>>? headers = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(path);

        using var request = new HttpRequestMessage(method, path) { Content = content };
        foreach (var (name, value) in headers ?? [])
        {
            if (!request.Headers.TryAddWithoutValidation(name, value)
                && (content is null || !content.Headers.TryAddWithoutValidation(name, value)))
            {
                throw new ArgumentException($"The header {name} cannot be sent on this request.", nameof(headers));
            }
        }

        return await client.SendAsync(request, HttpCompletionOption.ResponseContentRead);
    }
}

/// <summary>
/// The one assertion of the API's problem body: status, exact content type, exact member set,
/// fixed <c>detail</c>, the <c>errors</c> shape, and the <c>Retry-After</c> and <c>Save-Outcome</c> headers.
/// </summary>
internal static class ProblemAssert
{
    /// <summary>The exact media type of a contract problem response.</summary>
    public const string MediaType = "application/problem+json";

    /// <summary>The <c>detail</c> of a 503 whose commit the database did not confirm, written out as the contract fixes it.</summary>
    public const string OutcomeUnknownDetail =
        "The database did not confirm the save; reload the record before saving again.";

    private const string ErrorsMember = "errors";

    private static readonly string[] BaseMembers = ["type", "title", "status", "detail", "code"];

    // Pin the wire contract independently of the production catalog, including codes passed by callers.
    private static readonly Dictionary<string, (int Status, string Detail)> ExpectedProblems = new(StringComparer.Ordinal)
    {
        ["bad_request"] = (400, "The request is not valid."),
        ["unknown_field"] = (400, "The request names a field that is not on this form."),
        ["unsupported_field"] = (400, "The request names a field whose type is not supported here."),
        ["validation_failed"] = (400, "One or more fields failed validation."),
        ["empty_record"] = (400, "An empty record cannot be saved."),
        ["invalid_criteria"] = (400, "The search criteria are not valid."),
        ["permission_denied"] = (403, "The database login does not have permission for this change."),
        ["form_not_found"] = (404, "The form was not found."),
        ["record_not_found"] = (404, "The record was not found."),
        ["position_out_of_range"] = (404, "There is no record at that position."),
        ["not_found"] = (404, "The requested resource was not found."),
        ["method_not_allowed"] = (405, "The HTTP method is not allowed for this resource."),
        ["record_deleted"] = (409, "The record has been deleted and cannot be edited."),
        ["payload_too_large"] = (413, "The request body is larger than 1 MB."),
        ["unsupported_media_type"] = (415, "The request content type must be application/json."),
        ["internal_error"] = (500, "An unexpected error occurred."),
        ["database_unavailable"] = (503, "The database is unavailable; try again later."),
    };

    /// <summary>Asserts a problem response given as raw parts, so a response read off a socket is judged alike.</summary>
    /// <param name="actualStatus">The response status.</param>
    /// <param name="contentType">The <c>Content-Type</c> header value, or null when absent.</param>
    /// <param name="headers">Every response and content header; names are matched ignoring case.</param>
    /// <param name="body">The response body text.</param>
    /// <param name="status">The expected status.</param>
    /// <param name="code">The expected contract code.</param>
    /// <param name="outcomeUnknown">
    /// True when the problem must be the unconfirmed-commit 503 <c>database_unavailable</c>: the reload <c>detail</c> and
    /// <c>Save-Outcome: unknown</c>. False requires the header to be absent.
    /// </param>
    /// <returns>A detached copy of the body's root object.</returns>
    public static JsonElement AssertProblem(
        int actualStatus,
        string? contentType,
        IReadOnlyDictionary<string, string> headers,
        string body,
        int status,
        string code,
        bool outcomeUnknown = false)
    {
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(body);

        var expected = ExpectationFor(code);
        Assert.True(expected.Status == status, $"Contract code '{code}' requires status {expected.Status}, not {status}.");
        Assert.True(
            !outcomeUnknown || (status == 503 && code == "database_unavailable"),
            $"Save-Outcome: unknown applies only to 503 database_unavailable, not {status} {code}.");

        Assert.True(
            actualStatus == status,
            $"Expected status {status} ({code}) but got {actualStatus}. Body: {Shorten(body)}");
        Assert.Equal(MediaType, contentType);

        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        Assert.Equal(JsonValueKind.Object, root.ValueKind);

        // Only a 400 that names keys carries errors; empty_record is the one 400 without them.
        var expectsErrors = status == 400 && code != "empty_record";
        string[] expectedMembers = expectsErrors ? [.. BaseMembers, ErrorsMember] : BaseMembers;
        Assert.Equal(expectedMembers, root.EnumerateObject().Select(member => member.Name).ToArray());

        Assert.Equal("about:blank", StringMember(root, "type"));
        Assert.Equal(ReasonPhrases.GetReasonPhrase(status), StringMember(root, "title"));
        var statusMember = root.GetProperty("status");
        Assert.Equal(JsonValueKind.Number, statusMember.ValueKind);
        Assert.Equal(status, statusMember.GetInt32());
        Assert.Equal(outcomeUnknown ? OutcomeUnknownDetail : expected.Detail, StringMember(root, "detail"));
        Assert.Equal(code, StringMember(root, "code"));

        if (expectsErrors)
        {
            var errors = root.GetProperty(ErrorsMember);
            Assert.Equal(JsonValueKind.Object, errors.ValueKind);
            Assert.NotEmpty(errors.EnumerateObject());
            foreach (var entry in errors.EnumerateObject())
            {
                Assert.Equal(JsonValueKind.Array, entry.Value.ValueKind);
                Assert.True(entry.Value.GetArrayLength() > 0, $"The errors entry {entry.Name} has no message.");
                Assert.All(entry.Value.EnumerateArray(), message => Assert.Equal(JsonValueKind.String, message.ValueKind));
            }
        }

        // The API never sets Retry-After, on a 503 or anywhere else.
        Assert.False(TryGetHeader(headers, "Retry-After", out _), "A problem response carries Retry-After.");

        var hasSaveOutcome = TryGetHeader(headers, "Save-Outcome", out var saveOutcome);
        if (outcomeUnknown)
        {
            Assert.True(hasSaveOutcome, "The unconfirmed-commit 503 has no Save-Outcome header.");
            Assert.Equal("unknown", saveOutcome);
        }
        else
        {
            Assert.False(hasSaveOutcome, "A problem response other than an unconfirmed commit carries Save-Outcome.");
        }

        return root.Clone();
    }

    /// <summary>Reads <paramref name="response"/> and asserts it as <see cref="AssertProblem"/> does.</summary>
    /// <param name="response">The buffered response.</param>
    /// <param name="status">The expected status.</param>
    /// <param name="code">The expected <c>code</c>.</param>
    /// <param name="outcomeUnknown">Whether the problem must be the unconfirmed-commit 503.</param>
    /// <returns>A detached copy of the body's root object.</returns>
    public static async Task<JsonElement> AssertProblemAsync(
        HttpResponseMessage response,
        int status,
        string code,
        bool outcomeUnknown = false)
    {
        ArgumentNullException.ThrowIfNull(response);

        var headers = CollectHeaders(response);
        var body = await response.Content.ReadAsStringAsync();
        TryGetHeader(headers, "Content-Type", out var contentType);
        return AssertProblem((int)response.StatusCode, contentType, headers, body, status, code, outcomeUnknown);
    }

    /// <summary>Asserts routing's method rejection, including the problem headers but no body for HEAD.</summary>
    /// <param name="response">The buffered response.</param>
    /// <param name="method">The method the request was sent with.</param>
    /// <param name="allowed">The expected <c>Allow</c> header value.</param>
    /// <returns>A task that completes when the response has been asserted.</returns>
    public static async Task AssertMethodNotAllowedAsync(HttpResponseMessage response, string method, string allowed)
    {
        ArgumentNullException.ThrowIfNull(response);

        Assert.Equal(allowed, CollectHeaders(response)["Allow"]);

        if (string.Equals(method, HttpMethod.Head.Method, StringComparison.OrdinalIgnoreCase))
        {
            Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
            Assert.Equal(MediaType, response.Content.Headers.ContentType?.ToString());
            Assert.True(response.Content.Headers.ContentLength > 0);
            Assert.Empty(await response.Content.ReadAsStringAsync());
            return;
        }

        await AssertProblemAsync(response, (int)HttpStatusCode.MethodNotAllowed, "method_not_allowed");
    }

    /// <summary>
    /// Every response and content header of <paramref name="response"/> as sent, by name ignoring case; repeated
    /// values are joined with <c>", "</c>.
    /// </summary>
    /// <param name="response">The response.</param>
    /// <returns>The headers.</returns>
    public static Dictionary<string, string> CollectHeaders(HttpResponseMessage response)
    {
        ArgumentNullException.ThrowIfNull(response);

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, values) in response.Headers.NonValidated)
        {
            headers[name] = values.ToString();
        }

        foreach (var (name, values) in response.Content.Headers.NonValidated)
        {
            headers[name] = values.ToString();
        }

        return headers;
    }

    /// <summary>Asserts the <c>errors</c> keys in order, and each key's messages exactly.</summary>
    /// <param name="problem">A problem body returned by <see cref="AssertProblem"/>.</param>
    /// <param name="expected">The keys in report order, each with its messages in order.</param>
    public static void AssertErrors(JsonElement problem, params (string Key, string[] Messages)[] expected)
    {
        ArgumentNullException.ThrowIfNull(expected);

        var actual = ErrorsOf(problem);
        Assert.Equal(expected.Select(entry => entry.Key).ToArray(), actual.Select(entry => entry.Key).ToArray());
        for (var i = 0; i < expected.Length; i++)
        {
            Assert.Equal(expected[i].Messages, actual[i].Messages);
        }
    }

    /// <summary>Asserts the <c>errors</c> keys in order, without comparing messages.</summary>
    /// <param name="problem">A problem body returned by <see cref="AssertProblem"/>.</param>
    /// <param name="keys">The keys in report order.</param>
    public static void AssertErrorKeys(JsonElement problem, params string[] keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        Assert.Equal(keys, ErrorsOf(problem).Select(entry => entry.Key).ToArray());
    }

    /// <summary>The contract's fixed <c>detail</c> sentence for <paramref name="code"/>.</summary>
    /// <param name="code">The contract code.</param>
    /// <returns>The sentence.</returns>
    public static string Detail(string code) => ExpectationFor(code).Detail;

    private static (int Status, string Detail) ExpectationFor(string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        Assert.True(ExpectedProblems.TryGetValue(code, out var expectation), $"'{code}' is not a contract problem code.");
        return expectation;
    }

    private static (string Key, string[] Messages)[] ErrorsOf(JsonElement problem)
    {
        Assert.True(problem.TryGetProperty(ErrorsMember, out var errors), "The problem body has no errors member.");
        return errors.EnumerateObject()
            .Select(entry => (entry.Name, entry.Value.EnumerateArray().Select(message => message.GetString() ?? string.Empty).ToArray()))
            .ToArray();
    }

    private static string? StringMember(JsonElement root, string name)
    {
        var member = root.GetProperty(name);
        Assert.Equal(JsonValueKind.String, member.ValueKind);
        return member.GetString();
    }

    private static bool TryGetHeader(IReadOnlyDictionary<string, string> headers, string name, out string? value)
    {
        foreach (var (key, candidate) in headers)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
            {
                value = candidate;
                return true;
            }
        }

        value = null;
        return false;
    }

    private static string Shorten(string body) => body.Length <= 2000 ? body : body[..2000] + "...";
}

/// <summary>Shares only the parsed OpenAPI document, fetched once from a host over a fresh <see cref="FakeDataStore"/>.</summary>
public sealed class OpenApiDocumentFixture : IAsyncLifetime
{
    private const string DocumentPath = "/openapi/v1.json";
    private const string DisposeFailureKey = "OpenApiDocumentFixture.DisposeFailure";

    private JsonDocument? document;

    /// <summary>The read-only root of the document the host served.</summary>
    /// <exception cref="InvalidOperationException">The fixture has not been initialised or has been disposed.</exception>
    public JsonElement Root =>
        (document ?? throw new InvalidOperationException("The document fixture does not hold a document.")).RootElement;

    /// <summary>Fetches the document and disposes the host before returning or propagating a failure.</summary>
    /// <returns>A task that completes when the document is held and the host has stopped.</returns>
    /// <exception cref="InvalidOperationException">The document route did not answer 200 <c>application/json</c>.</exception>
    public async Task InitializeAsync()
    {
        var host = await ApiHost.StartAsync(new ApiHostOptions { DataStore = new FakeDataStore() });
        JsonDocument? fetched = null;
        Exception? fetchFailure = null;
        try
        {
            string body;
            using (var response = await ContractHttp.SendAsync(host.Client, HttpMethod.Get, DocumentPath))
            {
                var mediaType = response.Content.Headers.ContentType?.MediaType;
                if (response.StatusCode != HttpStatusCode.OK || mediaType != ContractHttp.JsonMediaType)
                {
                    throw new InvalidOperationException(
                        $"GET {DocumentPath} answered {(int)response.StatusCode} as {mediaType ?? "no content type"}, "
                        + $"not 200 {ContractHttp.JsonMediaType}.");
                }

                body = await response.Content.ReadAsStringAsync();
            }

            fetched = JsonDocument.Parse(body);
        }
        catch (Exception failure)
        {
            fetchFailure = failure;
            throw;
        }
        finally
        {
            try
            {
                await host.DisposeAsync();
            }
            catch (Exception disposeFailure)
            {
                if (fetchFailure is null)
                {
                    fetched?.Dispose();
                    throw;
                }

                fetchFailure.Data[DisposeFailureKey] = disposeFailure.GetType().FullName;
            }
        }

        document = fetched;
    }

    /// <summary>Releases the parsed document.</summary>
    public Task DisposeAsync()
    {
        document?.Dispose();
        document = null;
        return Task.CompletedTask;
    }
}

/// <summary>
/// A <see cref="CheckCodeInterpreter"/> whose <see cref="Analyze"/> or <see cref="ListBlocks"/> throws on request,
/// so a test can prove that <c>GET /api/forms/{viewId}</c> still answers 200 with the one
/// "Check code could not be analysed." warning. <see cref="CheckCodeInterpreter.Run"/> is inherited unchanged.
/// </summary>
/// <remarks>The switches are read on request threads, so their backing fields are volatile.</remarks>
public sealed class ThrowingInterpreter : CheckCodeInterpreter
{
    /// <summary>The message of the forced failure, which must never reach a response or a log entry.</summary>
    public const string FailureMessage = "forced interpreter failure";

    private volatile bool throwOnAnalyze;
    private volatile bool throwOnListBlocks;

    /// <summary>Whether <see cref="Analyze"/> throws <see cref="InvalidOperationException"/>.</summary>
    public bool ThrowOnAnalyze
    {
        get => throwOnAnalyze;
        set => throwOnAnalyze = value;
    }

    /// <summary>Whether <see cref="ListBlocks"/> throws <see cref="InvalidOperationException"/>.</summary>
    public bool ThrowOnListBlocks
    {
        get => throwOnListBlocks;
        set => throwOnListBlocks = value;
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException"><see cref="ThrowOnAnalyze"/> is set.</exception>
    public override IReadOnlyList<Diagnostic> Analyze(string formName, string? program)
    {
        if (ThrowOnAnalyze)
        {
            throw new InvalidOperationException(FailureMessage);
        }

        return base.Analyze(formName, program);
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException"><see cref="ThrowOnListBlocks"/> is set.</exception>
    public override IReadOnlyList<CheckCodeBlock> ListBlocks(string? program)
    {
        if (ThrowOnListBlocks)
        {
            throw new InvalidOperationException(FailureMessage);
        }

        return base.ListBlocks(program);
    }
}

/// <summary>One interpreter call, with a copy of its values in order and the original target check, if any.</summary>
internal sealed record RunCall(
    string FormName,
    string? Program,
    string EventName,
    string FieldName,
    IReadOnlyList<KeyValuePair<string, object?>> Values,
    IAssignmentTargetCheck? AssignmentTargetCheck);

/// <summary>
/// Records every <see cref="CheckCodeInterpreter.Run"/> call and delegates it, so a test sees what the service
/// handed the interpreter, or that it was never reached, whichever interpreter the build ships.
/// </summary>
/// <remarks>Calls arrive on request threads, so they are kept in a concurrent queue.</remarks>
internal sealed class RecordingInterpreter : CheckCodeInterpreter
{
    private readonly ConcurrentQueue<RunCall> calls = new();

    /// <summary>A detached snapshot of the calls recorded so far, in queue order. Later calls do not change it.</summary>
    public IReadOnlyList<RunCall> Calls => [.. calls];

    public override FieldEventResponse Run(
        string formName,
        string? program,
        string eventName,
        string fieldName,
        IReadOnlyDictionary<string, object?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        calls.Enqueue(new RunCall(formName, program, eventName, fieldName, [.. values], values as IAssignmentTargetCheck));
        return base.Run(formName, program, eventName, fieldName, values);
    }
}
