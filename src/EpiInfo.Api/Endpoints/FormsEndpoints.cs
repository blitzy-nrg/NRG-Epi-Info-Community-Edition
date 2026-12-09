using EpiInfo.Api.Contracts;
using EpiInfo.Api.Errors;
using EpiInfo.Api.Http;
using EpiInfo.Api.Services;
using EpiInfo.Domain.Contracts;
using EpiInfo.Domain.Permissions;
using Microsoft.AspNetCore.Mvc;

namespace EpiInfo.Api.Endpoints;

/// <summary>
/// Maps the two form routes: <c>GET /api/forms</c>, which lists every form of the configured database, and
/// <c>GET /api/forms/{viewId}</c>, which returns one form's definition with its check-code diagnostics and the
/// database login's insert and update permissions.
/// </summary>
/// <remarks>
/// <para>
/// Both routes only read. They run no check-code block and write nothing, so opening a form never changes a
/// stored value.
/// </para>
/// <para>
/// Handlers bind, call one read and answer 200. Every other status comes from an exception that the
/// exception-mapping middleware writes as a problem body: an unknown or non-integer form id is 404
/// <c>form_not_found</c>, an unavailable database is 503 <c>database_unavailable</c> and anything unexpected is
/// 500 <c>internal_error</c>. The handlers return <see cref="IResult"/>, which contributes no response metadata
/// of its own, so the declarations below are each operation's complete response set in the OpenAPI document.
/// </para>
/// </remarks>
public static class FormsEndpoints
{
    private const string ListRoute = "/api/forms";

    // The route value is an unconstrained string, not {viewId:int}: a value that is not a 32-bit integer must
    // still reach the handler, where QueryParameters.ViewId answers it as 404 form_not_found instead of the
    // unmatched-route 404 not_found. The OpenAPI operation transformer documents it as an integer by this name.
    private const string FormRoute = "/api/forms/{viewId}";

    private const string JsonContentType = "application/json";

    /// <summary>
    /// Maps <c>GET /api/forms</c> and <c>GET /api/forms/{viewId}</c> with their OpenAPI metadata.
    /// </summary>
    /// <param name="app">The route builder of the application being composed.</param>
    /// <returns><paramref name="app"/>, for chaining further mappings.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="app"/> is null.</exception>
    public static IEndpointRouteBuilder MapFormsEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.MapGet(ListRoute, ListFormsAsync)
            .WithName("ListForms")
            .Produces<FormSummary[]>(StatusCodes.Status200OK, JsonContentType)
            .Produces<ApiProblem>(StatusCodes.Status500InternalServerError, ApiProblem.ContentType)
            .Produces<ApiProblem>(StatusCodes.Status503ServiceUnavailable, ApiProblem.ContentType);

        app.MapGet(FormRoute, GetFormAsync)
            .WithName("GetForm")
            .Produces<FormDefinitionWithPermissions>(StatusCodes.Status200OK, JsonContentType)
            .Produces<ApiProblem>(StatusCodes.Status404NotFound, ApiProblem.ContentType)
            .Produces<ApiProblem>(StatusCodes.Status500InternalServerError, ApiProblem.ContentType)
            .Produces<ApiProblem>(StatusCodes.Status503ServiceUnavailable, ApiProblem.ContentType);

        return app;
    }

    // Every form of the configured database, as the store lists them; the database is the project, so no
    // project or view selection precedes the list.
    private static async Task<IResult> ListFormsAsync([FromServices] FormService forms, CancellationToken ct) =>
        Results.Ok(await forms.ListAsync(ct));

    // The form service answers with the exact FormDefinition, which may gain no member, so the permission-aware
    // response is composed by FormDefinitionWithPermissions.ReadAsync over that service and the permission
    // reader. It reads the definition first, so an unknown form is a 404 before any permission is read.
    private static async Task<IResult> GetFormAsync(
        [FromRoute] string viewId,
        [FromServices] FormService forms,
        [FromServices] IFormPermissions permissions,
        CancellationToken ct)
    {
        int id = QueryParameters.ViewId(viewId);
        return Results.Ok(await FormDefinitionWithPermissions.ReadAsync(forms, permissions, id, ct));
    }
}
