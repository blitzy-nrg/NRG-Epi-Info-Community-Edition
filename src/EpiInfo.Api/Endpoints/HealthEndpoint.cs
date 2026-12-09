using EpiInfo.Api.Http;
using EpiInfo.Domain;

namespace EpiInfo.Api.Endpoints;

/// <summary>
/// The body of every <c>GET /health</c> response: <c>{"status":"healthy"}</c> or <c>{"status":"unhealthy"}</c>.
/// </summary>
/// <remarks>
/// The OpenAPI document names this schema <c>HealthStatus</c>, and the client's generated types read it under
/// that name, so the type name and namespace are part of the contract.
/// </remarks>
/// <param name="Status"><see cref="HealthEndpoint.Healthy"/> or <see cref="HealthEndpoint.Unhealthy"/>.</param>
public sealed record HealthStatus(string Status);

/// <summary>
/// Maps <c>GET /health</c>, which reports whether SQL Server answers a trivial query: 200
/// <c>{"status":"healthy"}</c> when <see cref="IDataStore.PingAsync"/> completes, and 503
/// <c>{"status":"unhealthy"}</c> otherwise.
/// </summary>
/// <remarks>
/// <para>
/// <c>/health</c> is the one route whose non-2xx response is plain <c>application/json</c> rather than
/// <c>application/problem+json</c>. The handler therefore turns every failure, a missing connection string, an
/// unreachable server and a store that cannot even be constructed included, into the unhealthy body itself, so
/// no exception reaches the exception-mapping middleware. Readiness probes depend on the 503: a status below 404
/// would count as ready while SQL Server is down.
/// </para>
/// <para>
/// No health-check service or middleware is involved, and nothing is logged: an exception message can quote a
/// connection string, SQL text or an object name, and none of them may reach a log entry or a response.
/// </para>
/// </remarks>
public static class HealthEndpoint
{
    /// <summary>The <see cref="HealthStatus.Status"/> reported when SQL Server answers.</summary>
    public const string Healthy = "healthy";

    /// <summary>The <see cref="HealthStatus.Status"/> reported for any failure.</summary>
    public const string Unhealthy = "unhealthy";

    // Literally "/health", outside /api and with no trailing slash: the client fallback reserves the
    // "health" segment and the OpenAPI operation transformer matches the relative path "health".
    private const string Route = "/health";

    private const string JsonContentType = "application/json";

    /// <summary>
    /// Maps <c>GET /health</c> with its OpenAPI metadata: a <see cref="HealthStatus"/> body as
    /// <c>application/json</c> for both 200 and 503, and no problem response.
    /// </summary>
    /// <param name="app">The route builder of the application being composed.</param>
    /// <returns><paramref name="app"/>, for chaining further mappings.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="app"/> is null.</exception>
    public static IEndpointRouteBuilder MapHealthEndpoint(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // The handler returns IResult, which contributes no response metadata of its own, so these two
        // declarations are the operation's complete response set in the OpenAPI document.
        app.MapGet(Route, HandleAsync)
            .WithName("GetHealth")
            .Produces<HealthStatus>(StatusCodes.Status200OK, JsonContentType)
            .Produces<HealthStatus>(StatusCodes.Status503ServiceUnavailable, JsonContentType);

        return app;
    }

    private static async Task<IResult> HandleAsync(HttpContext context, CancellationToken ct)
    {
        try
        {
            // Resolved inside the try: a store whose construction fails reports unhealthy like one that
            // cannot reach the server, instead of escaping as a 500 problem body.
            var store = context.RequestServices.GetRequiredService<IDataStore>();
            await store.PingAsync(ct);
            return Report(Healthy, StatusCodes.Status200OK);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // The client went away; there is no one to answer.
            return Results.Empty;
        }
        catch (Exception)
        {
            // Every other failure is the unhealthy answer, a provider-raised cancellation (such as a command
            // timeout) included. The exception is deliberately neither logged nor described in the body.
            return Report(Unhealthy, StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static IResult Report(string status, int statusCode) =>
        Results.Json(new HealthStatus(status), ApiJson.Options, JsonContentType, statusCode);
}
