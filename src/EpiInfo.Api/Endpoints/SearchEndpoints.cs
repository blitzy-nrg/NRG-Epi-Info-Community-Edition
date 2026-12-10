using System.Text.Json;
using EpiInfo.Api.Errors;
using EpiInfo.Api.Http;
using EpiInfo.Api.Services;
using EpiInfo.Domain.Contracts;
using Microsoft.AspNetCore.Mvc;

namespace EpiInfo.Api.Endpoints;

/// <summary>
/// Maps <c>POST /api/forms/{viewId}/records/search</c>, the Find of the data-entry workflow: it returns the records
/// whose fields match every criterion as a <see cref="SearchResponse"/>.
/// </summary>
/// <remarks>
/// <para>
/// The route only reads. It is stateless, so unlike the legacy Find dialog it has no current record to leave out
/// of its own results, and each criterion is one operand combined with the others by AND, never an <c>" or "</c>
/// group. Matching, the 200-item cap, <c>total</c>, <c>truncated</c> and each item's position belong to
/// <see cref="SearchService"/> and the store.
/// </para>
/// <para>
/// <c>Accepts</c> makes routing reject a supplied non-JSON <c>Content-Type</c> before the handler runs.
/// The exception-mapping middleware adds the <c>unsupported_media_type</c> problem body to routing's 415.
/// A missing header passes routing.
/// </para>
/// <para>
/// Within the selected handler, the first failure decides the response. The handler checks <c>viewId</c> first
/// (404 <c>form_not_found</c> for a value that is not a 32-bit integer). <see cref="JsonBodyReader"/> then checks
/// the media type (415, including a missing header), size (413) and JSON (400 with the key <c>body</c>).
/// The handler then checks the body's members (400 <c>bad_request</c> with the keys <c>criteria</c> and
/// <c>includeDeleted</c>).
/// Form resolution and the criteria outcomes <c>unknown_field</c>, <c>unsupported_field</c> and
/// <c>invalid_criteria</c>, an empty list included, belong to <see cref="SearchService"/>.
/// </para>
/// <para>
/// The handler never writes an error response or a log entry itself: every failure is thrown for the
/// exception-mapping middleware to write as <c>application/problem+json</c>, and no criterion value can reach a log.
/// </para>
/// </remarks>
public static class SearchEndpoints
{
    // No route constraint on viewId: a value that is not an integer must reach QueryParameters.ViewId and be
    // answered 404 form_not_found, where a constraint would leave the route unmatched (404 not_found). The literal
    // "search" segment outranks the {globalRecordId} parameter of the record routes, none of which takes a POST.
    private const string Route = "/api/forms/{viewId}/records/search";

    private const string JsonContentType = "application/json";

    /// <summary>
    /// Maps the search route with its OpenAPI metadata: a required <see cref="SearchRequest"/> body as
    /// <c>application/json</c>, a <see cref="SearchResponse"/> for 200, and an <see cref="ApiProblem"/> as
    /// <c>application/problem+json</c> for 400, 404, 413, 415, 500 and 503.
    /// </summary>
    /// <param name="app">The route builder of the application being composed.</param>
    /// <returns><paramref name="app"/>, for chaining further mappings.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="app"/> is null.</exception>
    public static IEndpointRouteBuilder MapSearchEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // The body is read by JsonBodyReader, never bound, so Accepts is what describes it in the document. It also
        // makes routing reject a content type other than JSON with a body-less 415, which the exception-mapping
        // middleware rewrites to the same unsupported_media_type body the reader writes. The handler returns
        // IResult, which contributes no response metadata, so these declarations are the complete response set.
        // includeDeleted is a body member here, not a query parameter, so the operation declares no parameter
        // beyond the viewId route value.
        app.MapPost(Route, SearchRecordsAsync)
            .WithName("SearchRecords")
            .Accepts<SearchRequest>(JsonContentType)
            .Produces<SearchResponse>(StatusCodes.Status200OK, JsonContentType)
            .Produces<ApiProblem>(StatusCodes.Status400BadRequest, ApiProblem.ContentType)
            .Produces<ApiProblem>(StatusCodes.Status404NotFound, ApiProblem.ContentType)
            .Produces<ApiProblem>(StatusCodes.Status413PayloadTooLarge, ApiProblem.ContentType)
            .Produces<ApiProblem>(StatusCodes.Status415UnsupportedMediaType, ApiProblem.ContentType)
            .Produces<ApiProblem>(StatusCodes.Status500InternalServerError, ApiProblem.ContentType)
            .Produces<ApiProblem>(StatusCodes.Status503ServiceUnavailable, ApiProblem.ContentType);

        return app;
    }

    private static async Task<IResult> SearchRecordsAsync(
        [FromRoute] string viewId,
        HttpRequest request,
        [FromServices] SearchService search,
        CancellationToken ct)
    {
        int id = QueryParameters.ViewId(viewId);

        // The document stays alive until the service returns; RequestShape copies the criteria out of it as raw
        // strings, which the validator and the store parse by one rule.
        using JsonDocument document = await JsonBodyReader.ReadAsync(request, ct);

        SearchRequest searchRequest = RequestShape.ReadSearch(document);

        return Results.Ok(await search.SearchAsync(id, searchRequest, ct));
    }
}
