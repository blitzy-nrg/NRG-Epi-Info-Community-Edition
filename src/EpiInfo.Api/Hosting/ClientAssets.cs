using System.IO.Compression;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.AspNetCore.Routing.Matching;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Net.Http.Headers;

namespace EpiInfo.Api.Hosting;

/// <summary>
/// Serves the built Data Entry client (<c>npm run build</c> writes <c>web/dist</c>) from the API's own
/// origin, so the browser calls relative <c>/api/...</c> URLs and no CORS policy exists. One
/// <see cref="PhysicalFileProvider"/> over the dist directory backs the default-file, static-file and
/// single-page-application fallback registrations, and none of them answers a path that
/// <see cref="SpaFallbackConstraint.IsReserved"/> assigns to the server (<c>api</c>, <c>openapi</c>,
/// <c>health</c>).
/// </summary>
public static class ClientAssets
{
    /// <summary>The configuration key of the dist directory (environment variable <c>Client__DistPath</c>).</summary>
    public const string DistPathKey = "Client:DistPath";

    /// <summary>
    /// The dist directory used when <see cref="DistPathKey"/> is unset or blank. It is relative to the
    /// content root <c>src/EpiInfo.Api</c>, which <c>dotnet run --project src/EpiInfo.Api/EpiInfo.Api.csproj</c>
    /// sets, so it resolves to <c>&lt;repository&gt;/web/dist</c>; <c>appsettings.json</c> sets the same
    /// value. An absolute value such as <c>/app/web/dist</c> in the container image is used as given.
    /// </summary>
    public const string DefaultDistPath = "../../web/dist";

    private const string LogCategory = "EpiInfo.Api.Hosting";

    /// <summary>Registers client compression and the routing policy that excludes reserved paths from the fallback.</summary>
    /// <param name="services">The application builder's services.</param>
    public static void AddServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<MatcherPolicy, SpaFallbackMatcherPolicy>());
        services.AddResponseCompression(options =>
        {
            options.Providers.Add<BrotliCompressionProvider>();
            options.Providers.Add<GzipCompressionProvider>();
        });

        // Optimal cuts the bundle size compared with Fastest while taking only a few milliseconds to encode it.
        services.Configure<BrotliCompressionProviderOptions>(options => options.Level = CompressionLevel.Optimal);
        services.Configure<GzipCompressionProviderOptions>(options => options.Level = CompressionLevel.Optimal);
    }

    /// <summary>
    /// Registers the client assets when the configured dist directory exists, and registers nothing
    /// otherwise, so the API and <c>/health</c> still serve from a checkout without a client build.
    /// </summary>
    /// <remarks>
    /// Before <c>Build</c>, call <see cref="AddServices"/> on the builder's services and register the
    /// <see cref="SpaFallbackConstraint"/> parameter policy under <see cref="SpaFallbackConstraint.Name"/>.
    /// Call this method after <c>UseRouting</c>; the static-file middleware serves only requests for
    /// which routing selected no endpoint.
    /// </remarks>
    /// <param name="app">The application being composed.</param>
    /// <returns><see langword="true"/> when the client is served; <see langword="false"/> when the directory is missing.</returns>
    /// <exception cref="InvalidOperationException">The dist directory exists and <see cref="AddServices"/> was not called.</exception>
    public static bool TryUse(WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var configured = app.Configuration[DistPathKey];
        if (string.IsNullOrWhiteSpace(configured))
        {
            configured = DefaultDistPath;
        }

        var distPath = Path.GetFullPath(Path.Combine(app.Environment.ContentRootPath, configured));

        if (!Directory.Exists(distPath))
        {
            app.Services.GetRequiredService<ILoggerFactory>()
                .CreateLogger(LogCategory)
                .LogInformation("Client assets directory not found; only the API is served.");
            return false;
        }

        if (!app.Services.GetServices<MatcherPolicy>().Any(policy => policy is SpaFallbackMatcherPolicy))
        {
            throw new InvalidOperationException("Call ClientAssets.AddServices on the builder's services before Build.");
        }

        // A single provider for all three registrations: UseStaticFiles without options would serve
        // wwwroot instead, and a second provider could disagree with the fallback about index.html.
        var provider = new PhysicalFileProvider(distPath);
        app.Lifetime.ApplicationStopped.Register(provider.Dispose);

        var assetPrefix = "assets" + Path.DirectorySeparatorChar;
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var fileOptions = new StaticFileOptions
        {
            FileProvider = provider,
            OnPrepareResponse = context =>
            {
                // A route such as /assets/route can still be served by index.html.
                var isAsset = context.File.PhysicalPath is { } path
                    && Path.GetRelativePath(distPath, path).StartsWith(assetPrefix, pathComparison);
                var headers = context.Context.Response.Headers;
                headers.CacheControl = isAsset ? "public, max-age=31536000, immutable" : "no-cache";
                // Identity responses must vary too, so caches distinguish them from compressed responses.
                headers.AppendCommaSeparatedValues(HeaderNames.Vary, HeaderNames.AcceptEncoding);

                // Different content codings share this tag, so it cannot be a strong validator.
                if (EntityTagHeaderValue.TryParse(headers.ETag.ToString(), out var tag) && IsStrongTag(tag))
                {
                    headers.ETag = new EntityTagHeaderValue(tag.Tag, isWeak: true).ToString();
                }
            },
        };

        // Reserved paths skip both compression and static files. The client branch rejoins before the fallback.
        app.UseWhen(
            context => !SpaFallbackConstraint.IsReserved(context.Request.Path),
            branch =>
            {
                branch.UseResponseCompression();
                branch.Use(ApplyClientTagPreconditions);
                branch.UseDefaultFiles(new DefaultFilesOptions { FileProvider = provider });
                branch.UseStaticFiles(fileOptions);
            });

        // The matcher policy removes this fallback from reserved paths before method selection, so a
        // wrong method gets a 405 with the server's Allow. The constraint still rejects file extensions
        // so a missing asset gets a 404 instead of index.html.
        app.MapFallbackToFile(
            "{*path:" + SpaFallbackConstraint.Name + "}",
            "index.html",
            fileOptions)
            .WithMetadata(new SpaFallbackMetadata());

        return true;
    }

    private static Task ApplyClientTagPreconditions(HttpContext context, RequestDelegate next)
    {
        var headers = context.Request.Headers;
        if (!headers.ContainsKey(HeaderNames.IfNoneMatch)
            && !headers.ContainsKey(HeaderNames.IfMatch)
            && !headers.ContainsKey(HeaderNames.IfRange))
        {
            return next(context);
        }

        // StaticFileMiddleware compares against its internal strong tag even for If-None-Match.
        // Adapt entity-tag conditions to the weak tag exposed to clients.
        var request = context.Request.GetTypedHeaders();
        var ifNoneMatch = request.IfNoneMatch;
        if (ifNoneMatch.Any(tag => tag.IsWeak))
        {
            request.IfNoneMatch = [.. ifNoneMatch.Select(tag => tag.IsWeak ? new EntityTagHeaderValue(tag.Tag) : tag)];
        }

        var ifMatch = request.IfMatch;
        if (ifMatch.Any(IsStrongTag))
        {
            request.IfMatch = [.. ifMatch.Select(tag => IsStrongTag(tag) ? new EntityTagHeaderValue(tag.Tag, isWeak: true) : tag)];
        }

        if (request.IfRange?.EntityTag is { } ifRange && IsStrongTag(ifRange))
        {
            request.IfRange = new RangeConditionHeaderValue(new EntityTagHeaderValue(ifRange.Tag, isWeak: true));
        }

        return next(context);
    }

    private static bool IsStrongTag(EntityTagHeaderValue tag) => !tag.IsWeak && !tag.Equals(EntityTagHeaderValue.Any);
}

/// <summary>Marks the client fallback endpoint for routing's reserved-path policy.</summary>
internal sealed class SpaFallbackMetadata;

/// <summary>Builds reserved-path routing branches without the client fallback's HTTP methods.</summary>
internal sealed class SpaFallbackMatcherPolicy : MatcherPolicy, INodeBuilderPolicy
{
    // Split the candidate set before HttpMethodMatcherPolicy (order -1000) builds its method edges.
    public override int Order => -1001;

    public bool AppliesToEndpoints(IReadOnlyList<Endpoint> endpoints) => endpoints.Any(IsFallback);

    public IReadOnlyList<PolicyNodeEdge> GetEdges(IReadOnlyList<Endpoint> endpoints) =>
    [
        new(true, endpoints.Where(endpoint => !IsFallback(endpoint)).ToArray()),
        new(false, endpoints),
    ];

    public PolicyJumpTable BuildJumpTable(int exitDestination, IReadOnlyList<PolicyJumpTableEdge> edges)
    {
        var reservedDestination = exitDestination;
        var otherDestination = exitDestination;
        foreach (var edge in edges)
        {
            if (edge.State is true)
            {
                reservedDestination = edge.Destination;
            }
            else if (edge.State is false)
            {
                otherDestination = edge.Destination;
            }
        }

        return new ReservedPathJumpTable(reservedDestination, otherDestination);
    }

    private static bool IsFallback(Endpoint endpoint) => endpoint.Metadata.GetMetadata<SpaFallbackMetadata>() is not null;

    private sealed class ReservedPathJumpTable(int reservedDestination, int otherDestination) : PolicyJumpTable
    {
        public override int GetDestination(HttpContext httpContext) =>
            SpaFallbackConstraint.IsReserved(httpContext.Request.Path) ? reservedDestination : otherDestination;
    }
}
