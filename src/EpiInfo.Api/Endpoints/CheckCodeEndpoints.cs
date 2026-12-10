using System.Text.Json;
using EpiInfo.Api.Errors;
using EpiInfo.Api.Http;
using EpiInfo.Api.Services;
using EpiInfo.Domain.Contracts;
using Microsoft.AspNetCore.Mvc;

namespace EpiInfo.Api.Endpoints;

/// <summary>
/// Maps <c>POST /api/forms/{viewId}/checkcode/field-event</c>, which runs the check code of one field event and
/// returns the field-state changes it produces as a <see cref="FieldEventResponse"/>.
/// </summary>
/// <remarks>
/// <para>
/// The route is stateless. The client sends the event, the field and the whole current record, and nothing is
/// kept between calls: each call reads the form and its program, runs the event over the supplied values and
/// returns the effects for the client to apply. It only reads, so no call writes a record.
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
/// The handler then checks the body's members (400 <c>bad_request</c> with the keys <c>event</c>,
/// <c>fieldName</c> and <c>values</c>). Form resolution, value typing, unknown and unsupported fields and the
/// interpreter call belong to <see cref="FieldEventService"/>.
/// </para>
/// <para>
/// The handler never writes an error response itself: every failure is thrown for the exception-mapping
/// middleware to write as <c>application/problem+json</c>. A check-code problem is not an HTTP error; it reaches
/// the client as a 200 whose diagnostics hold an <see cref="DiagnosticSeverity.Error"/> entry.
/// </para>
/// </remarks>
public static class CheckCodeEndpoints
{
    // No route constraint on viewId: a value that is not an integer must reach QueryParameters.ViewId and be
    // answered 404 form_not_found, where a constraint would leave the route unmatched (404 not_found).
    private const string Route = "/api/forms/{viewId}/checkcode/field-event";

    private const string JsonContentType = "application/json";

    /// <summary>
    /// Maps the field-event route with its OpenAPI metadata: a required <see cref="FieldEventRequest"/> body as
    /// <c>application/json</c>, a <see cref="FieldEventResponse"/> for 200, and an <see cref="ApiProblem"/> as
    /// <c>application/problem+json</c> for 400, 404, 413, 415, 500 and 503.
    /// </summary>
    /// <remarks>
    /// The route serves the same contract whether or not the interpreter evaluates check code, so the OpenAPI
    /// document does not change with the interpreter's capabilities.
    /// </remarks>
    /// <param name="app">The route builder of the application being composed.</param>
    /// <returns><paramref name="app"/>, for chaining further mappings.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="app"/> is null.</exception>
    public static IEndpointRouteBuilder MapCheckCodeEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // The body is read by JsonBodyReader, never bound, so Accepts is what describes it in the document. It also
        // makes routing reject a content type other than JSON with a body-less 415, which the exception-mapping
        // middleware rewrites to the same unsupported_media_type body the reader writes. The handler returns
        // IResult, which contributes no response metadata, so these declarations are the complete response set.
        app.MapPost(Route, RunFieldEventAsync)
            .WithName("RunFieldEvent")
            .Accepts<FieldEventRequest>(JsonContentType)
            .Produces<FieldEventResponse>(StatusCodes.Status200OK, JsonContentType)
            .Produces<ApiProblem>(StatusCodes.Status400BadRequest, ApiProblem.ContentType)
            .Produces<ApiProblem>(StatusCodes.Status404NotFound, ApiProblem.ContentType)
            .Produces<ApiProblem>(StatusCodes.Status413PayloadTooLarge, ApiProblem.ContentType)
            .Produces<ApiProblem>(StatusCodes.Status415UnsupportedMediaType, ApiProblem.ContentType)
            .Produces<ApiProblem>(StatusCodes.Status500InternalServerError, ApiProblem.ContentType)
            .Produces<ApiProblem>(StatusCodes.Status503ServiceUnavailable, ApiProblem.ContentType);

        return app;
    }

    private static async Task<IResult> RunFieldEventAsync(
        [FromRoute] string viewId,
        HttpRequest request,
        [FromServices] FieldEventService fieldEvents,
        CancellationToken ct)
    {
        int id = QueryParameters.ViewId(viewId);

        using JsonDocument document = await JsonBodyReader.ReadAsync(request, ct);

        // RequestShape matches the event name against the three exact names; it is never bound through an enum
        // converter, which would also accept numbers and other casings.
        FieldEventShape shape = RequestShape.ReadFieldEvent(document);

        return Results.Ok(await fieldEvents.RunAsync(id, shape, ct));
    }
}
