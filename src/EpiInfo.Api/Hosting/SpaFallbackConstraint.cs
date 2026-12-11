using System.Globalization;

namespace EpiInfo.Api.Hosting;

/// <summary>
/// Route constraint of the single-page-application fallback that answers client routes with the
/// built client's <c>index.html</c>. It owns the reserved-path rule: a path whose first segment is
/// <c>api</c>, <c>openapi</c> or <c>health</c>, ignoring case, belongs to the server, so neither the
/// static-file branch nor the fallback answers it. The constraint also rejects values whose last
/// segment carries a file extension, so a missing asset is a 404 rather than <c>index.html</c>.
/// </summary>
/// <remarks>
/// Stateless and thread-safe; the routing parameter-policy factory creates it through the public
/// parameterless constructor.
/// </remarks>
public sealed class SpaFallbackConstraint : IRouteConstraint
{
    /// <summary>
    /// The constraint token: registered with
    /// <c>RouteOptions.SetParameterPolicy&lt;SpaFallbackConstraint&gt;(Name)</c> and used in the
    /// fallback pattern <c>{*path:spaFallback}</c>.
    /// </summary>
    public const string Name = "spaFallback";

    // Both separators, and every leading separator, are honoured because PhysicalFileProvider
    // strips all leading '/' (and '\' on Windows) before resolving a file: "//api/x.txt" or
    // "/\api\x.txt" would otherwise reach a dist file under api/. A single-slash trim on '/' only
    // would leave that path unreserved, so the rule is deliberately the wider one.
    private static ReadOnlySpan<char> Separators => "/\\";

    /// <summary>
    /// Returns <see langword="true"/> when the first segment of <paramref name="path"/> is
    /// <c>api</c>, <c>openapi</c> or <c>health</c>, ignoring case; <c>/api/x.txt</c> and
    /// <c>/HEALTH</c> are reserved, <c>/</c>, <c>/apix</c> and <c>/forms/2</c> are not.
    /// </summary>
    /// <param name="path">A request path, as in <c>HttpRequest.Path</c>.</param>
    public static bool IsReserved(PathString path) => ClassifyFirstSegment(path) != ReservedPathSegment.None;

    /// <summary>
    /// Classifies the first segment ignoring case. All leading slashes and backslashes are skipped,
    /// and either separator ends the segment.
    /// </summary>
    /// <remarks>
    /// Classification is lexical; <see cref="ClientAssets"/> also applies it to resolved root-relative
    /// file paths and rejects filesystem alias syntax so an alias cannot reach a reserved dist directory.
    /// </remarks>
    /// <param name="path">A request path, as in <c>HttpRequest.Path</c>.</param>
    /// <returns>The reserved segment or <see cref="ReservedPathSegment.None"/>.</returns>
    public static ReservedPathSegment ClassifyFirstSegment(PathString path) => ClassifyFirstSegment(path.Value.AsSpan());

    /// <inheritdoc />
    public bool Match(
        HttpContext? httpContext,
        IRouter? route,
        string routeKey,
        RouteValueDictionary values,
        RouteDirection routeDirection)
    {
        ArgumentNullException.ThrowIfNull(routeKey);
        ArgumentNullException.ThrowIfNull(values);

        // The matcher policy keeps the fallback out of reserved requests' candidates. This check
        // also enforces the reserved-path rule when the constraint is evaluated on its own.
        if (httpContext is not null && IsReserved(httpContext.Request.Path))
        {
            return false;
        }

        // A missing or empty value is the request "/" (or a link to the root): nothing in it names a
        // reserved segment or a file, so it is accepted, as the framework's "nonfile" constraint does.
        if (!values.TryGetValue(routeKey, out var raw))
        {
            return true;
        }

        var value = Convert.ToString(raw, CultureInfo.InvariantCulture);
        if (string.IsNullOrEmpty(value))
        {
            return true;
        }

        // The route value is checked as well as the request path, so URL generation and a match
        // without an HttpContext follow the same rule.
        if (ClassifyFirstSegment(value.AsSpan()) != ReservedPathSegment.None)
        {
            return false;
        }

        return !LastSegmentHasExtension(value);
    }

    private static ReservedPathSegment ClassifyFirstSegment(ReadOnlySpan<char> path)
    {
        var rest = path.TrimStart(Separators);
        var end = rest.IndexOfAny(Separators);
        var first = end < 0 ? rest : rest[..end];

        if (first.Equals("api", StringComparison.OrdinalIgnoreCase))
        {
            return ReservedPathSegment.Api;
        }

        if (first.Equals("openapi", StringComparison.OrdinalIgnoreCase))
        {
            return ReservedPathSegment.OpenApi;
        }

        if (first.Equals("health", StringComparison.OrdinalIgnoreCase))
        {
            return ReservedPathSegment.Health;
        }

        return ReservedPathSegment.None;
    }

    private static bool LastSegmentHasExtension(ReadOnlySpan<char> value)
    {
        var lastSeparator = value.LastIndexOfAny(Separators);
        var lastSegment = lastSeparator < 0 ? value : value[(lastSeparator + 1)..];
        return Path.HasExtension(lastSegment);
    }
}

/// <summary>The reserved server segment, if any, at the start of a request path.</summary>
public enum ReservedPathSegment
{
    /// <summary>No reserved first segment.</summary>
    None,

    /// <summary>The <c>api</c> segment.</summary>
    Api,

    /// <summary>The <c>openapi</c> segment.</summary>
    OpenApi,

    /// <summary>The <c>health</c> segment.</summary>
    Health,
}
