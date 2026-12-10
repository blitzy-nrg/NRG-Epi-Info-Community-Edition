using System.Globalization;
using System.Text.Json;
using EpiInfo.Api.Errors;
using EpiInfo.Api.Http;
using EpiInfo.Api.Services;
using EpiInfo.Domain.Contracts;
using Microsoft.AspNetCore.Mvc;

namespace EpiInfo.Api.Endpoints;

/// <summary>
/// Maps the record routes of a form: the records list, the count, the record at a 1-based position, the record by
/// its <c>GlobalRecordId</c>, and the three writes (create, update and soft delete).
/// </summary>
/// <remarks>
/// <para>
/// Records are ordered by <c>UniqueKey</c> ascending, the order the "[n] of N" display counts in. The list, the
/// count and the position route exclude soft-deleted records unless <c>includeDeleted=true</c>; a record read by
/// id is returned whatever its status, a deleted one with <c>recStatus</c> 0.
/// </para>
/// <para>
/// The four read routes only read. Opening a record runs no check-code block and saves nothing, so the values
/// returned are the stored values. The delete route only sets <c>RecStatus</c> to 0 on the record itself: no page
/// row is rewritten and no related-view record is deleted with it. No route restores a deleted record.
/// </para>
/// <para>
/// On the POST create and PUT update routes, <c>Accepts</c> makes routing reject a supplied non-JSON
/// <c>Content-Type</c> before the handler runs. The exception-mapping middleware adds the
/// <c>unsupported_media_type</c> problem body to routing's 415. A missing header passes routing.
/// The GET and DELETE routes take no body.
/// </para>
/// <para>
/// Within the selected handler, the first failure decides the response. The handler checks <c>viewId</c>
/// (404 <c>form_not_found</c> for a value that is not a 32-bit integer), then any other route and query values
/// (400 <c>bad_request</c>). On the two body routes, <see cref="JsonBodyReader"/> then checks the media type
/// (415, including a missing header), size (413) and JSON (400 with the key <c>body</c>). The handler then checks
/// <c>values</c> (400 <c>bad_request</c>). Only then is <see cref="RecordService"/> called, once. Query values are
/// read from the request through <see cref="QueryParameters"/>, never bound as handler parameters, so its
/// strict parsing decides every query-parameter 400.
/// </para>
/// <para>
/// The handlers never write an error response themselves: every failure, whether chosen by a check here, by the
/// service or by the store, is thrown for the exception-mapping middleware to write as
/// <c>application/problem+json</c>, including the 503 of an unconfirmed commit with its <c>Save-Outcome</c>
/// header. They log nothing; write audit events come from the store's record writer alone.
/// </para>
/// </remarks>
public static class RecordsEndpoints
{
    // No route constraint on any parameter: a viewId that is not an integer must reach QueryParameters.ViewId and
    // be answered 404 form_not_found, and a position that is not an integer must reach QueryParameters.At and be
    // answered 400 with the key position; a constraint would leave either route unmatched (404 not_found). The
    // OpenAPI operation transformer documents viewId and position as integers by these names.
    private const string ListRoute = "/api/forms/{viewId}/records";

    private const string CountRoute = "/api/forms/{viewId}/records/count";

    private const string AtRoute = "/api/forms/{viewId}/records/at/{position}";

    // The literal segments count and at outrank this parameter, and so does search for POST. GET of
    // .../records/search therefore reaches the record read with the id "search" and is a 404 record_not_found.
    private const string RecordRoute = "/api/forms/{viewId}/records/{globalRecordId}";

    private const string JsonContentType = "application/json";

    /// <summary>
    /// Maps the seven record routes with their OpenAPI metadata: each success type as <c>application/json</c>
    /// (no body for the delete's 204), a required <see cref="SaveRequest"/> body as <c>application/json</c> on
    /// create and update, and an <see cref="ApiProblem"/> as <c>application/problem+json</c> for every error
    /// status the route can answer.
    /// </summary>
    /// <remarks>
    /// The handlers return <see cref="IResult"/>, which contributes no response metadata of its own, so the
    /// declarations here are each operation's complete response set in the document. The Host guard can return
    /// 400 before any record handler runs. The 403 of the three writes is declared because
    /// <see cref="RecordService"/> checks the database login's insert or update permission before every write.
    /// </remarks>
    /// <param name="app">The route builder of the application being composed.</param>
    /// <returns><paramref name="app"/>, for chaining further mappings.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="app"/> is null.</exception>
    public static IEndpointRouteBuilder MapRecordsEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.MapGet(ListRoute, ListRecordsAsync)
            .WithName("ListRecords")
            .Produces<ListResponse>(StatusCodes.Status200OK, JsonContentType)
            .ProducesProblems(
                StatusCodes.Status400BadRequest,
                StatusCodes.Status404NotFound,
                StatusCodes.Status500InternalServerError,
                StatusCodes.Status503ServiceUnavailable);

        // 400 covers a malformed includeDeleted, which the count route rejects like the other two routes that
        // take it, rather than silently counting with the default.
        app.MapGet(CountRoute, CountRecordsAsync)
            .WithName("CountRecords")
            .Produces<CountResponse>(StatusCodes.Status200OK, JsonContentType)
            .ProducesProblems(
                StatusCodes.Status400BadRequest,
                StatusCodes.Status404NotFound,
                StatusCodes.Status500InternalServerError,
                StatusCodes.Status503ServiceUnavailable);

        app.MapGet(AtRoute, GetRecordAtAsync)
            .WithName("GetRecordAt")
            .Produces<RecordDto>(StatusCodes.Status200OK, JsonContentType)
            .ProducesProblems(
                StatusCodes.Status400BadRequest,
                StatusCodes.Status404NotFound,
                StatusCodes.Status500InternalServerError,
                StatusCodes.Status503ServiceUnavailable);

        app.MapGet(RecordRoute, GetRecordAsync)
            .WithName("GetRecord")
            .Produces<RecordDto>(StatusCodes.Status200OK, JsonContentType)
            .ProducesProblems(
                StatusCodes.Status400BadRequest,
                StatusCodes.Status404NotFound,
                StatusCodes.Status500InternalServerError,
                StatusCodes.Status503ServiceUnavailable);

        // The body is read by JsonBodyReader, never bound, so Accepts is what describes it in the document. It also
        // makes routing reject a content type other than JSON with a body-less 415, which the exception-mapping
        // middleware rewrites to the same unsupported_media_type body the reader writes. The Location header of the
        // 201 and the Save-Outcome header of the 503 are added by the OpenAPI operation transformer.
        app.MapPost(ListRoute, CreateRecordAsync)
            .WithName("CreateRecord")
            .Accepts<SaveRequest>(JsonContentType)
            .Produces<RecordDto>(StatusCodes.Status201Created, JsonContentType)
            .ProducesProblems(
                StatusCodes.Status400BadRequest,
                StatusCodes.Status403Forbidden,
                StatusCodes.Status404NotFound,
                StatusCodes.Status413PayloadTooLarge,
                StatusCodes.Status415UnsupportedMediaType,
                StatusCodes.Status500InternalServerError,
                StatusCodes.Status503ServiceUnavailable);

        app.MapPut(RecordRoute, UpdateRecordAsync)
            .WithName("UpdateRecord")
            .Accepts<SaveRequest>(JsonContentType)
            .Produces<RecordDto>(StatusCodes.Status200OK, JsonContentType)
            .ProducesProblems(
                StatusCodes.Status400BadRequest,
                StatusCodes.Status403Forbidden,
                StatusCodes.Status404NotFound,
                StatusCodes.Status409Conflict,
                StatusCodes.Status413PayloadTooLarge,
                StatusCodes.Status415UnsupportedMediaType,
                StatusCodes.Status500InternalServerError,
                StatusCodes.Status503ServiceUnavailable);

        app.MapDelete(RecordRoute, DeleteRecordAsync)
            .WithName("DeleteRecord")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblems(
                StatusCodes.Status400BadRequest,
                StatusCodes.Status403Forbidden,
                StatusCodes.Status404NotFound,
                StatusCodes.Status500InternalServerError,
                StatusCodes.Status503ServiceUnavailable);

        return app;
    }

    // One page of the records list; q, includeDeleted, page and pageSize are read from the query, every
    // offending key reported in one 400.
    private static async Task<IResult> ListRecordsAsync(
        [FromRoute] string viewId,
        HttpRequest request,
        [FromServices] RecordService records,
        CancellationToken ct)
    {
        int id = QueryParameters.ViewId(viewId);
        ListQuery query = QueryParameters.List(request.Query);

        return Results.Ok(await records.ListAsync(id, query, ct));
    }

    // The N of the "[n] of N" display, over the active set or, with includeDeleted, every record.
    private static async Task<IResult> CountRecordsAsync(
        [FromRoute] string viewId,
        HttpRequest request,
        [FromServices] RecordService records,
        CancellationToken ct)
    {
        int id = QueryParameters.ViewId(viewId);
        bool includeDeleted = QueryParameters.IncludeDeleted(request.Query);

        return Results.Ok(await records.CountAsync(id, includeDeleted, ct));
    }

    // First, previous, next, last and go-to all resolve to a position here; the service answers a position
    // outside the chosen set, and any position on an empty form, with 404 position_out_of_range.
    private static async Task<IResult> GetRecordAtAsync(
        [FromRoute] string viewId,
        [FromRoute] string position,
        HttpRequest request,
        [FromServices] RecordService records,
        CancellationToken ct)
    {
        int id = QueryParameters.ViewId(viewId);
        AtQuery at = QueryParameters.At(position, request.Query);

        return Results.Ok(await records.GetAtAsync(id, at.Position, at.IncludeDeleted, ct));
    }

    // The id is passed on as routing decoded it, with no format check: the store binds it as a parameter and
    // answers an id that is not in the base table with null, which the service turns into 404 record_not_found.
    private static async Task<IResult> GetRecordAsync(
        [FromRoute] string viewId,
        [FromRoute] string globalRecordId,
        [FromServices] RecordService records,
        CancellationToken ct)
    {
        int id = QueryParameters.ViewId(viewId);

        return Results.Ok(await records.GetAsync(id, globalRecordId, ct));
    }

    private static async Task<IResult> CreateRecordAsync(
        [FromRoute] string viewId,
        HttpRequest request,
        [FromServices] RecordService records,
        CancellationToken ct)
    {
        int id = QueryParameters.ViewId(viewId);

        using JsonDocument document = await JsonBodyReader.ReadAsync(request, ct);
        SaveShape shape = RequestShape.ReadSave(document);

        RecordDto created = await records.CreateAsync(id, shape, ct);
        return Results.Created(LocationOf(id, created.GlobalRecordId), created);
    }

    // Absent keys keep their stored values; the service decides 404, 409 record_deleted, validation and the
    // permission check before the store writes.
    private static async Task<IResult> UpdateRecordAsync(
        [FromRoute] string viewId,
        [FromRoute] string globalRecordId,
        HttpRequest request,
        [FromServices] RecordService records,
        CancellationToken ct)
    {
        int id = QueryParameters.ViewId(viewId);

        using JsonDocument document = await JsonBodyReader.ReadAsync(request, ct);
        SaveShape shape = RequestShape.ReadSave(document);

        return Results.Ok(await records.UpdateAsync(id, globalRecordId, shape, ct));
    }

    // A record that is already deleted still answers 204, with nothing written; an unknown id is 404.
    private static async Task<IResult> DeleteRecordAsync(
        [FromRoute] string viewId,
        [FromRoute] string globalRecordId,
        [FromServices] RecordService records,
        CancellationToken ct)
    {
        int id = QueryParameters.ViewId(viewId);

        await records.DeleteAsync(id, globalRecordId, ct);
        return Results.NoContent();
    }

    // Built from the parsed form id, never the raw route text, so "+1" or "01" in the request cannot reach the
    // header; the record id is escaped as one path segment.
    private static string LocationOf(int viewId, string globalRecordId) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"/api/forms/{viewId}/records/{Uri.EscapeDataString(globalRecordId)}");

    // Declares an ApiProblem body as application/problem+json for each error status of one route.
    private static RouteHandlerBuilder ProducesProblems(this RouteHandlerBuilder builder, params int[] statuses)
    {
        foreach (int status in statuses)
        {
            builder.Produces<ApiProblem>(status, ApiProblem.ContentType);
        }

        return builder;
    }
}
