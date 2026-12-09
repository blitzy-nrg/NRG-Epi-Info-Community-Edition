using System.Globalization;
using System.Net;
using EpiInfo.Api.Endpoints;
using EpiInfo.Api.Errors;
using EpiInfo.Api.Hosting;
using EpiInfo.Api.Http;
using EpiInfo.Api.OpenApi;
using EpiInfo.Api.Services;
using EpiInfo.CheckCode;
using EpiInfo.Data;
using EpiInfo.Data.Permissions;
using EpiInfo.Domain;
using EpiInfo.Domain.Permissions;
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

    private const string CommandTimeoutKey = "Database:CommandTimeoutSeconds";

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
    /// returns, so configuration values it adds take effect.
    /// </remarks>
    /// <param name="args">The host's command-line arguments, such as <c>--environment Development</c>.</param>
    /// <param name="configure">Optional configuration and service overrides.</param>
    /// <returns>The composed application, not yet listening.</returns>
    /// <exception cref="LoopbackGuardException">The listen configuration does not permit a loopback-only host.</exception>
    /// <exception cref="InvalidOperationException">The configured database command timeout is not a positive integer.</exception>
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
        builder.Services.AddSingleton<IDataStore>(services => new SqlServerDataStore(services.GetRequiredService<DataStoreOptions>()));
        builder.Services.AddSingleton<IFormPermissions>(services => new PermissionReader(services.GetRequiredService<DataStoreOptions>()));
        builder.Services.AddSingleton<CheckCodeInterpreter>();
        builder.Services.AddSingleton<ICheckCodeInterpreter>(services => services.GetRequiredService<CheckCodeInterpreter>());

        builder.Services.AddSingleton<FormService>();
        builder.Services.AddSingleton<RecordService>();
        builder.Services.AddSingleton<SearchService>();
        builder.Services.AddSingleton<FieldEventService>();

        configure?.Invoke(builder);

        // After the callback, so no logging change it makes can lower the framework floor;
        // LoopbackGuard.VerifyListening refuses a host started without it.
        FrameworkLogFloor.Apply(builder.Logging);
        var port = LoopbackGuard.Validate(builder.Configuration);

        // An endpoint defined in code overrides every URL source, so only the validated endpoint binds.
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Limits.MaxRequestBodySize = MaxRequestBodyBytes;
            options.Listen(IPAddress.Loopback, port);
        });

        var app = builder.Build();

        // Resolved now so an invalid timeout fails start-up; a missing connection string does not, because
        // /health and the OpenAPI document must still be served.
        var dataStoreOptions = app.Services.GetRequiredService<DataStoreOptions>();
        if (string.IsNullOrWhiteSpace(dataStoreOptions.ConnectionString))
        {
            app.Logger.LogWarning("ConnectionStrings:EpiInfo is not configured; data endpoints and /health will return 503.");
        }

        app.UseMiddleware<ExceptionMappingMiddleware>();
        app.UseRouting();
        ClientAssets.TryUse(app);
        app.MapOpenApi();
        app.MapFormsEndpoints();
        app.MapRecordsEndpoints();
        app.MapSearchEndpoints();
        app.MapCheckCodeEndpoints();
        app.MapHealthEndpoint();
        return app;
    }

    private static DataStoreOptions CreateDataStoreOptions(IServiceProvider services)
    {
        var configuration = services.GetRequiredService<IConfiguration>();
        var configuredTimeout = configuration[CommandTimeoutKey];
        var timeout = DataStoreOptions.DefaultCommandTimeoutSeconds;
        if (configuredTimeout is not null
            && (!int.TryParse(configuredTimeout, NumberStyles.Integer, CultureInfo.InvariantCulture, out timeout)
                || timeout < DataStoreOptions.MinimumCommandTimeoutSeconds))
        {
            throw new InvalidOperationException("Database:CommandTimeoutSeconds must be a positive integer.");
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
