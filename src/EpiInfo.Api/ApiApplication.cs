using System.Globalization;
using System.Net;
using System.Text.Json;
using EpiInfo.Api.Endpoints;
using EpiInfo.Api.Errors;
using EpiInfo.Api.Hosting;
using EpiInfo.Api.Http;
using EpiInfo.Api.OpenApi;
using EpiInfo.Api.Services;
using EpiInfo.CheckCode;
using EpiInfo.Data;
using EpiInfo.Data.Metadata;
using EpiInfo.Data.Permissions;
using EpiInfo.Domain;
using EpiInfo.Domain.Contracts;
using EpiInfo.Domain.Permissions;
using EpiInfo.Domain.Search;
using Microsoft.AspNetCore.HostFiltering;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Microsoft.OpenApi;

namespace EpiInfo.Api;

/// <summary>Composes the web API and its request pipeline without starting the server.</summary>
public static class ApiApplication
{
    /// <summary>The logging category for record write audit entries.</summary>
    public const string AuditCategory = "EpiInfo.Audit";

    /// <summary>The logging category for check-code diagnostics.</summary>
    public const string CheckCodeCategory = "EpiInfo.CheckCode";

    /// <summary>The maximum request body size in bytes.</summary>
    public const long MaxRequestBodyBytes = 1_048_576;

    /// <summary>The maximum request line size in bytes.</summary>
    /// <remarks>
    /// Percent-encoded UTF-8 uses up to nine bytes per UTF-16 code unit. Allow room for the method, path,
    /// other query parameters and HTTP version so that either side of the decoded LIKE limit reaches validation.
    /// </remarks>
    public const int MaxRequestLineBytes = LikePatterns.MaxPatternLength * 9 + 8_192;

    private const string CommandTimeoutKey = "Database:CommandTimeoutSeconds";
    private const string StartupLogCategory = "EpiInfo.Api";
    private const string WarmUpProbeKey = "warm-up-connection-probe";
    private const int WarmUpTimeoutSeconds = 5;

    /// <summary>Builds the application with the validated IPv4 loopback listener.</summary>
    /// <remarks>
    /// <paramref name="configure"/> runs after every default registration and before the listen configuration is
    /// validated, so its configuration sources and service replacements decide both. Test hosts use it to:
    /// <list type="bullet">
    /// <item><description>replace <see cref="IDataStore"/> (for example with an in-memory store) and, with it,
    /// <see cref="IFormPermissions"/>, whose default reader would otherwise query SQL Server;</description></item>
    /// <item><description>register a <see cref="CheckCodeInterpreter"/> subclass, as both the concrete type and
    /// <see cref="ICheckCodeInterpreter"/>;</description></item>
    /// <item><description>add a logging provider that captures entries;</description></item>
    /// <item><description>set <c>urls</c> to <c>http://127.0.0.1:0</c> for a dynamic loopback port, for example with
    /// <c>builder.WebHost.UseUrls</c> or an in-memory configuration source.</description></item>
    /// </list>
    /// The connection string, the command timeout and the client dist directory are all read after the callback
    /// returns, so configuration values it adds take effect. The store, permission reader and their consumers are
    /// scoped to the request; the store and reader share its form metadata. The database settings and check-code
    /// interpreter are singletons.
    /// </remarks>
    /// <param name="args">The host's command-line arguments, such as <c>--environment Development</c>.</param>
    /// <param name="configure">Optional configuration and service overrides.</param>
    /// <returns>The composed application, not yet listening.</returns>
    /// <exception cref="LoopbackGuardException">The listen configuration does not permit a loopback-only host.</exception>
    /// <exception cref="ApiConfigurationException">The nonblank database command timeout is not a positive integer.</exception>
    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Services.ConfigureHttpJsonOptions(options => ApiJson.Configure(options.SerializerOptions));
        builder.Services.Configure<RouteOptions>(options =>
            options.SetParameterPolicy<SpaFallbackConstraint>(SpaFallbackConstraint.Name));
        ClientAssets.AddServices(builder.Services);
        builder.Services.AddOpenApi(StableDocumentTransformer.Version, options =>
        {
            options.OpenApiVersion = OpenApiSpecVersion.OpenApi3_1;
            options.AddDocumentTransformer<StableDocumentTransformer>();
            options.AddOperationTransformer<ContractOperationTransformer>();
            options.AddSchemaTransformer<ContractSchemaTransformer>();
        });

        builder.Services.AddSingleton<DataStoreOptions>(CreateDataStoreOptions);
        builder.Services.AddScoped<FormLoadScope>();
        builder.Services.AddScoped<IDataStore, SqlServerDataStore>();
        builder.Services.AddKeyedSingleton<IDataStore>(WarmUpProbeKey, (services, _) =>
            SqlServerDataStore.CreateConnectionProbe(services.GetRequiredService<DataStoreOptions>(), WarmUpTimeoutSeconds));
        builder.Services.AddScoped<IFormPermissions, PermissionReader>();
        builder.Services.AddSingleton<CheckCodeInterpreter>();
        builder.Services.AddSingleton<ICheckCodeInterpreter>(services => services.GetRequiredService<CheckCodeInterpreter>());

        builder.Services.AddScoped<FormService>();
        builder.Services.AddScoped<RecordService>();
        builder.Services.AddScoped<SearchService>();
        builder.Services.AddScoped<FieldEventService>();

        configure?.Invoke(builder);

        // Defer all authority decisions to LoopbackGuard so they use the API problem contract.
        // The framework's startup filter otherwise runs before exception mapping.
        builder.Services.PostConfigure<HostFilteringOptions>(options =>
        {
            options.AllowedHosts = ["*"];
            options.AllowEmptyHosts = true;
        });

        // After the callback, so no logging change it makes can lower the framework floor;
        // LoopbackGuard.VerifyListening refuses a host started without it.
        FrameworkLogFloor.Apply(builder.Logging);
        var port = LoopbackGuard.Validate(builder.Configuration);

        // Validation consumed the URL. Use an empty URL list; an empty string falls back to the original host URLs.
        builder.WebHost.UseSetting(WebHostDefaults.ServerUrlsKey, ";");
        builder.WebHost.ConfigureKestrel(options =>
        {
            // The default loader can add listeners on reload alongside Listen. Use only the validated endpoint.
            options.ConfigurationLoader = null;
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = MaxRequestBodyBytes;
            options.Limits.MaxRequestLineSize = MaxRequestLineBytes;
            options.Listen(IPAddress.Loopback, port);
        });

        var app = builder.Build();

        // Resolved now so an invalid timeout fails start-up; a missing connection string does not, because
        // /health and the OpenAPI document must still be served.
        var dataStoreOptions = app.Services.GetRequiredService<DataStoreOptions>();
        if (string.IsNullOrWhiteSpace(dataStoreOptions.ConnectionString))
        {
            // WebApplication.Logger takes its category from the entry assembly, which can vary by host.
            var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(StartupLogCategory);
            logger.LogWarning("ConnectionStrings:EpiInfo is not configured; data endpoints and /health will return 503.");
        }

        app.UseMiddleware<ExceptionMappingMiddleware>();
        app.Use(ApplyResponseHeaders);
        app.UseRouting();
        app.Use(LoopbackGuard.ValidateRequestAuthority);
        ClientAssets.TryUse(app);
        // Keep documentName route-bound, and let unknown names fall through to the not_found status branch.
        app.MapOpenApi($@"/openapi/{{documentName:regex(\A{StableDocumentTransformer.Version}\z)}}.json");
        app.MapFormsEndpoints();
        app.MapRecordsEndpoints();
        app.MapSearchEndpoints();
        app.MapCheckCodeEndpoints();
        app.MapHealthEndpoint();
        return app;
    }

    /// <summary>Warms the form reads and their JSON serialization before the server starts listening.</summary>
    /// <param name="services">The built application's service provider.</param>
    /// <param name="ct">Cancels this best-effort warm-up without preventing startup.</param>
    /// <returns>A task that completes when the warm-up finishes, fails or reaches its deadline.</returns>
    public static async Task WarmUpAsync(IServiceProvider services, CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(WarmUpTimeoutSeconds));
        var token = timeout.Token;

        try
        {
            // Bound the wait even if a provider is slow to honour cancellation. The worker owns its scopes.
            await Task.Run(() => WarmFormsAsync(services, token), token).WaitAsync(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Startup can proceed while any remaining read unwinds.
        }
    }

    /// <summary>Adds browser security headers and defaults to no-store when no cache policy was selected.</summary>
    private static Task ApplyResponseHeaders(HttpContext context, RequestDelegate next)
    {
        // Exception mapping clears headers before writing a problem. Apply the policy when the response starts.
        context.Response.OnStarting(static state =>
        {
            var headers = ((HttpResponse)state).Headers;
            headers[HeaderNames.XContentTypeOptions] = "nosniff";
            headers[HeaderNames.XFrameOptions] = "DENY";
            headers[HeaderNames.ContentSecurityPolicy] = "frame-ancestors 'none'";
            if (!headers.ContainsKey(HeaderNames.CacheControl))
            {
                headers[HeaderNames.CacheControl] = "no-store";
            }

            return Task.CompletedTask;
        }, context.Response);

        return next(context);
    }

    private static async Task WarmFormsAsync(IServiceProvider services, CancellationToken ct)
    {
        try
        {
            var options = services.GetRequiredService<DataStoreOptions>();
            if (!string.IsNullOrWhiteSpace(options.ConnectionString))
            {
                // Probe outside the request pool so a stalled open cannot make the first /health wait behind it.
                var probe = services.GetRequiredKeyedService<IDataStore>(WarmUpProbeKey);
                await probe.PingAsync(ct);
            }

            ct.ThrowIfCancellationRequested();
            var jsonOptions = services.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;
            IReadOnlyList<FormSummary> forms;
            await using (var scope = services.CreateAsyncScope())
            {
                forms = await CreateWarmUpFormService(scope.ServiceProvider).ListAsync(ct);
                await JsonSerializer.SerializeAsync(Stream.Null, forms, jsonOptions, ct);
            }

            foreach (var form in forms)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await using var scope = services.CreateAsyncScope();
                    var definition = await CreateWarmUpFormService(scope.ServiceProvider)
                        .GetDefinitionWithPermissionsAsync(form.ViewId, ct);
                    await JsonSerializer.SerializeAsync(Stream.Null, definition, jsonOptions, ct);
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    // A form can disappear after listing. Keep warming the remaining forms.
                }
            }
        }
        catch (Exception)
        {
            // The first real request reports any failure through the normal error mapping.
        }
    }

    private static FormService CreateWarmUpFormService(IServiceProvider services) => new(
        services.GetRequiredService<IDataStore>(),
        services.GetRequiredService<CheckCodeInterpreter>(),
        services.GetRequiredService<IFormPermissions>(),
        NullLoggerFactory.Instance);

    private static DataStoreOptions CreateDataStoreOptions(IServiceProvider services)
    {
        var configuration = services.GetRequiredService<IConfiguration>();
        var configuredTimeout = configuration[CommandTimeoutKey];
        var timeout = DataStoreOptions.DefaultCommandTimeoutSeconds;
        if (!string.IsNullOrWhiteSpace(configuredTimeout)
            && (!int.TryParse(configuredTimeout, NumberStyles.Integer, CultureInfo.InvariantCulture, out timeout)
                || timeout < DataStoreOptions.MinimumCommandTimeoutSeconds))
        {
            throw new ApiConfigurationException($"{CommandTimeoutKey} must be a positive integer.");
        }

        var loggers = services.GetRequiredService<ILoggerFactory>();
        var auditLogger = loggers.CreateLogger(AuditCategory);
        var logger = loggers.CreateLogger(typeof(ApiApplication));
        return new DataStoreOptions
        {
            ConnectionString = configuration.GetConnectionString("EpiInfo"),
            CommandTimeoutSeconds = timeout,
            AuditSink = audit => auditLogger.LogInformation(
                "Record {Operation} on form {ViewId}: {GlobalRecordId}",
                audit.Operation, audit.ViewId, audit.GlobalRecordId),
            RollbackFailureSink = exceptionType => logger.LogWarning(
                "Transaction rollback or cleanup failed with {ExceptionType}.", exceptionType),
        };
    }
}

/// <summary>A startup configuration setting is invalid.</summary>
/// <remarks>The diagnostic names the setting without including its configured value.</remarks>
public sealed class ApiConfigurationException : InvalidOperationException
{
    internal ApiConfigurationException(string message)
        : base(message)
    {
    }
}
