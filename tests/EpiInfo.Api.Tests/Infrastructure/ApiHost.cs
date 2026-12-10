using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using EpiInfo.Api.Hosting;
using EpiInfo.CheckCode;
using EpiInfo.Domain;
using EpiInfo.Domain.Contracts;
using EpiInfo.Domain.Permissions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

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
        Client = new HttpClient { BaseAddress = BaseAddress };
    }

    /// <summary>Every address the server reports listening on, each <c>http://127.0.0.1:&lt;port&gt;</c>.</summary>
    public IReadOnlyList<string> Addresses { get; }

    /// <summary>The first listening address with a trailing slash, <c>http://127.0.0.1:&lt;port&gt;/</c>.</summary>
    public Uri BaseAddress { get; }

    /// <summary>A client with the default handler and <see cref="BaseAddress"/>, disposed with the host.</summary>
    public HttpClient Client { get; }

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
