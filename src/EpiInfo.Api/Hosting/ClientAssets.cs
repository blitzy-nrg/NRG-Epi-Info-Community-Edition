using Microsoft.Extensions.FileProviders;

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

    /// <summary>
    /// Registers the client assets when the configured dist directory exists, and registers nothing
    /// otherwise, so the API and <c>/health</c> still serve from a checkout without a client build.
    /// </summary>
    /// <remarks>
    /// Call after <c>UseRouting</c>: the static-file middleware serves only requests for which routing
    /// selected no endpoint, which is what keeps <c>/openapi/v1.json</c> and <c>/health</c> with their
    /// endpoints. The <see cref="SpaFallbackConstraint"/> parameter policy must be registered under
    /// <see cref="SpaFallbackConstraint.Name"/> by the caller.
    /// </remarks>
    /// <param name="app">The application being composed.</param>
    /// <returns><see langword="true"/> when the client is served; <see langword="false"/> when the directory is missing.</returns>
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

        // A single provider for all three registrations: UseStaticFiles without options would serve
        // wwwroot instead, and a second provider could disagree with the fallback about index.html.
        var provider = new PhysicalFileProvider(distPath);
        app.Lifetime.ApplicationStopped.Register(provider.Dispose);

        // Reserved paths skip the branch entirely, so a dist file under api/ or openapi/, or one named
        // health, is never served in place of the server's 404 or its endpoint.
        app.UseWhen(
            context => !SpaFallbackConstraint.IsReserved(context.Request.Path),
            branch =>
            {
                branch.UseDefaultFiles(new DefaultFilesOptions { FileProvider = provider });
                branch.UseStaticFiles(new StaticFileOptions { FileProvider = provider });
            });

        // The fallback is a GET/HEAD candidate for every path; the constraint rejects reserved paths (so
        // GET /api/nope stays the server's 404, not index.html) and names with an extension (so a
        // missing asset is a 404).
        app.MapFallbackToFile(
            "{*path:" + SpaFallbackConstraint.Name + "}",
            "index.html",
            new StaticFileOptions { FileProvider = provider });

        return true;
    }
}
