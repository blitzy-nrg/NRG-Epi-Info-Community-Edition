using System.Collections.Frozen;
using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using EpiInfo.Api.Http;
using EpiInfo.Domain.Exceptions;
using EpiInfo.Domain.Validation;
using Microsoft.AspNetCore.WebUtilities;

namespace EpiInfo.Api.Errors;

/// <summary>
/// The stable <c>code</c> values of every problem body the API writes, with the HTTP status and the fixed
/// <c>detail</c> sentence each one carries.
/// </summary>
/// <remarks>
/// The catalog is the only source of a problem's default <c>detail</c>. Each sentence is fixed text chosen by
/// code in every environment, so no detail can carry SQL text, connection-string content, a stack trace, an object
/// name, a field name or a field value. The validation codes alias <see cref="OutcomeCodes"/>, so the Domain
/// validators and the API share one spelling.
/// </remarks>
public static class ProblemCodes
{
    /// <summary>400: malformed JSON, a missing or mistyped request member, or a bad route or query value.</summary>
    public const string BadRequest = "bad_request";

    /// <summary>
    /// 400: a name in <c>values</c>, <c>criteria[].field</c> or <c>fieldName</c> that is not on the form.
    /// </summary>
    public const string UnknownField = OutcomeCodes.UnknownField;

    /// <summary>400: a criterion or <c>fieldName</c> naming a field whose type is not supported there.</summary>
    public const string UnsupportedField = OutcomeCodes.UnsupportedField;

    /// <summary>400: a save whose values fail a required, type, length, range, pattern or option check.</summary>
    public const string ValidationFailed = OutcomeCodes.ValidationFailed;

    /// <summary>400: a POST whose values are all empty; its body has no <c>errors</c> member.</summary>
    public const string EmptyRecord = OutcomeCodes.EmptyRecord;

    /// <summary>400: an empty criteria list, a field named twice, or an operand that does not parse.</summary>
    public const string InvalidCriteria = OutcomeCodes.InvalidCriteria;

    /// <summary>404: the <c>viewId</c> is not a form in <c>metaViews</c>.</summary>
    public const string FormNotFound = "form_not_found";

    /// <summary>404: the <c>globalRecordId</c> is not in the form's base table.</summary>
    public const string RecordNotFound = "record_not_found";

    /// <summary>404: the position is below 1 or above the count, or the form has no records.</summary>
    public const string PositionOutOfRange = "position_out_of_range";

    /// <summary>409: a PUT on a record whose <c>RecStatus</c> is 0.</summary>
    public const string RecordDeleted = "record_deleted";

    /// <summary>413: a request body over 1 MB, whether declared or streamed.</summary>
    public const string PayloadTooLarge = "payload_too_large";

    /// <summary>415: a body endpoint called with a content type other than <c>application/json</c>.</summary>
    public const string UnsupportedMediaType = "unsupported_media_type";

    /// <summary>500: any unexpected exception.</summary>
    public const string InternalError = "internal_error";

    /// <summary>503: SQL Server unreachable, a login failure, a deadlock, a command timeout or an unconfirmed commit.</summary>
    public const string DatabaseUnavailable = "database_unavailable";

    /// <summary>
    /// 404: an unanswered path with a reserved first segment (<c>api</c>, <c>openapi</c> or <c>health</c>,
    /// ignoring case).
    /// </summary>
    public const string NotFound = "not_found";

    /// <summary>405: a known path called with a method it does not accept.</summary>
    public const string MethodNotAllowed = "method_not_allowed";

    /// <summary>403: a write the database login has no INSERT or UPDATE permission for.</summary>
    public const string PermissionDenied = "permission_denied";

    /// <summary>
    /// Replaces the default <c>detail</c> of a <see cref="DatabaseUnavailable"/> problem only for an unconfirmed
    /// commit. The response uses the Domain exception's fixed
    /// <see cref="DataStoreUnavailableException.OutcomeUnknownMessage"/> constant, never an exception instance's
    /// <see cref="Exception.Message"/>.
    /// </summary>
    public const string OutcomeUnknownDetail = DataStoreUnavailableException.OutcomeUnknownMessage;

    private static readonly FrozenDictionary<string, (int Status, string Detail)> Catalog =
        new Dictionary<string, (int Status, string Detail)>(StringComparer.Ordinal)
        {
            [BadRequest] = (StatusCodes.Status400BadRequest, "The request is not valid."),
            [UnknownField] = (StatusCodes.Status400BadRequest, "The request names a field that is not on this form."),
            [UnsupportedField] = (StatusCodes.Status400BadRequest, "The request names a field whose type is not supported here."),
            [ValidationFailed] = (StatusCodes.Status400BadRequest, "One or more fields failed validation."),
            [EmptyRecord] = (StatusCodes.Status400BadRequest, "An empty record cannot be saved."),
            [InvalidCriteria] = (StatusCodes.Status400BadRequest, "The search criteria are not valid."),
            [PermissionDenied] = (StatusCodes.Status403Forbidden, "The database login does not have permission for this change."),
            [FormNotFound] = (StatusCodes.Status404NotFound, "The form was not found."),
            [RecordNotFound] = (StatusCodes.Status404NotFound, "The record was not found."),
            [PositionOutOfRange] = (StatusCodes.Status404NotFound, "There is no record at that position."),
            [NotFound] = (StatusCodes.Status404NotFound, "The requested resource was not found."),
            [MethodNotAllowed] = (StatusCodes.Status405MethodNotAllowed, "The HTTP method is not allowed for this resource."),
            [RecordDeleted] = (StatusCodes.Status409Conflict, "The record has been deleted and cannot be edited."),
            [PayloadTooLarge] = (StatusCodes.Status413PayloadTooLarge, "The request body is larger than 1 MB."),
            [UnsupportedMediaType] = (StatusCodes.Status415UnsupportedMediaType, "The request content type must be application/json."),
            [InternalError] = (StatusCodes.Status500InternalServerError, "An unexpected error occurred."),
            [DatabaseUnavailable] = (StatusCodes.Status503ServiceUnavailable, "The database is unavailable; try again later."),
        }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>Whether <paramref name="code"/> is one of the codes above, compared ordinally.</summary>
    /// <param name="code">The candidate code.</param>
    /// <returns>True for a catalog code; false for any other value, null included.</returns>
    public static bool IsKnown(string code) => code is not null && Catalog.ContainsKey(code);

    /// <summary>The HTTP status that <paramref name="code"/> is always answered with.</summary>
    /// <param name="code">A catalog code.</param>
    /// <returns>The code's status, for example 404 for <see cref="RecordNotFound"/>.</returns>
    /// <exception cref="ArgumentException"><paramref name="code"/> is not a catalog code.</exception>
    public static int StatusOf(string code) => Lookup(code).Status;

    /// <summary>The fixed <c>detail</c> sentence of <paramref name="code"/>.</summary>
    /// <exception cref="ArgumentException"><paramref name="code"/> is not a catalog code.</exception>
    internal static string DetailOf(string code) => Lookup(code).Detail;

    private static (int Status, string Detail) Lookup(string code)
    {
        if (code is not null && Catalog.TryGetValue(code, out (int Status, string Detail) entry))
        {
            return entry;
        }

        // The rejected value is not echoed: a code is chosen by code, so an unknown one is a programming error.
        throw new ArgumentException("The problem code is not a known code.", nameof(code));
    }
}

/// <summary>
/// The body of every non-2xx API response, written as <c>application/problem+json</c>. This record is the only
/// shape of a problem body, <see cref="Create"/> its only constructor in application code, and
/// <see cref="WriteAsync"/> its only writer; the framework's own problem type is never used, so the OpenAPI
/// document describes errors with this schema alone.
/// </summary>
/// <remarks>
/// Members serialise in declaration order, camelCased: <c>type, title, status, detail, code, errors</c>.
/// <c>/health</c> is the one endpoint whose non-2xx response is not a problem body.
/// </remarks>
/// <param name="Type">Always <c>about:blank</c>.</param>
/// <param name="Title">The HTTP status phrase, for example <c>Bad Request</c>.</param>
/// <param name="Status">The HTTP status, repeated.</param>
/// <param name="Detail">
/// One fixed sentence chosen by <see cref="Code"/>; never SQL text, a connection string, a stack trace, an
/// object name or a submitted value.
/// </param>
/// <param name="Code">The stable machine value, one of the <see cref="ProblemCodes"/> constants.</param>
/// <param name="Errors">
/// Present only on 400 problems that name keys, shaped <c>{ [key]: string[] }</c>. Keys are stored-casing field
/// names or request member names, except that an <c>unknown_field</c> key is the unresolved name exactly as
/// supplied in <c>values</c>, <c>criteria[].field</c> or <c>fieldName</c>. Each key carries its messages in the
/// order the checks ran. Absent, not null, otherwise.
/// </param>
public sealed record ApiProblem(
    string Type,
    string Title,
    int Status,
    string Detail,
    string Code,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyDictionary<string, string[]>? Errors)
{
    /// <summary>The <c>type</c> of every problem body.</summary>
    public const string AboutBlank = "about:blank";

    /// <summary>The exact <c>Content-Type</c> of every problem body, with no charset parameter.</summary>
    public const string ContentType = "application/problem+json";

    /// <summary>The response header that marks a save whose commit the database did not confirm.</summary>
    public const string SaveOutcomeHeader = "Save-Outcome";

    /// <summary>The <see cref="SaveOutcomeHeader"/> value of an unconfirmed commit.</summary>
    public const string SaveOutcomeUnknown = "unknown";

    /// <summary>
    /// Builds the problem body for <paramref name="code"/>, with the catalog's fixed detail and the framework's
    /// status phrase as its title.
    /// </summary>
    /// <param name="status">
    /// The HTTP status; it must be the status <see cref="ProblemCodes.StatusOf"/> gives the code.
    /// </param>
    /// <param name="code">One of the <see cref="ProblemCodes"/> constants.</param>
    /// <param name="errors">
    /// The keys and messages of a 400 problem, in report order. Ignored for every other status, and an empty or
    /// null list leaves <c>errors</c> out of the body, as <see cref="ProblemCodes.EmptyRecord"/> requires. A key
    /// given twice keeps its first position and collects the messages of both entries in order.
    /// </param>
    /// <param name="outcomeUnknown">
    /// True when a <see cref="ProblemCodes.DatabaseUnavailable"/> save was not confirmed by the database; the
    /// detail then tells the user to reload before saving again. Ignored for every other code.
    /// </param>
    /// <returns>The problem body, ready for <see cref="WriteAsync"/>.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="code"/> is not a catalog code, <paramref name="status"/> is not its status, or
    /// <paramref name="errors"/> holds a null entry, key or message list.
    /// </exception>
    public static ApiProblem Create(
        int status,
        string code,
        IReadOnlyList<FieldErrors>? errors = null,
        bool outcomeUnknown = false)
    {
        int expected = ProblemCodes.StatusOf(code);
        if (status != expected)
        {
            throw new ArgumentException("The status does not match the problem code's status.", nameof(status));
        }

        bool unconfirmedCommit =
            outcomeUnknown && string.Equals(code, ProblemCodes.DatabaseUnavailable, StringComparison.Ordinal);
        string detail = unconfirmedCommit ? ProblemCodes.OutcomeUnknownDetail : ProblemCodes.DetailOf(code);

        IReadOnlyDictionary<string, string[]>? errorMap =
            status == StatusCodes.Status400BadRequest && errors is { Count: > 0 } ? BuildErrors(errors) : null;

        return new ApiProblem(AboutBlank, ReasonPhrases.GetReasonPhrase(status), status, detail, code, errorMap);
    }

    /// <summary>
    /// Writes <paramref name="problem"/> as the response: its status, the exact <see cref="ContentType"/>, a
    /// <c>Content-Length</c>, and the body serialised with <see cref="ApiJson.Options"/>.
    /// </summary>
    /// <remarks>
    /// The response is not cleared first, so headers the caller wants kept, such as routing's <c>Allow</c> on a
    /// 405, survive; a caller that needs a clean response clears it before calling. No <c>Retry-After</c> header
    /// is ever set. Every problem body goes through this method, so the same problem is byte-identical
    /// whichever layer writes it.
    /// </remarks>
    /// <param name="context">The request whose response has not started.</param>
    /// <param name="problem">The body, built by <see cref="Create"/>.</param>
    /// <param name="outcomeUnknown">True to add <c>Save-Outcome: unknown</c> for an unconfirmed commit.</param>
    /// <returns>A task that completes when the body has been written.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="context"/> or <paramref name="problem"/> is null.
    /// </exception>
    public static async Task WriteAsync(HttpContext context, ApiProblem problem, bool outcomeUnknown = false)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(problem);

        byte[] body = JsonSerializer.SerializeToUtf8Bytes(problem, ApiJson.Options);

        HttpResponse response = context.Response;
        response.StatusCode = problem.Status;

        // Set directly rather than through the JSON result helpers, which append "; charset=utf-8".
        response.ContentType = ContentType;
        if (outcomeUnknown)
        {
            response.Headers[SaveOutcomeHeader] = SaveOutcomeUnknown;
        }

        response.ContentLength = body.Length;
        await response.Body.WriteAsync(body, context.RequestAborted);
    }

    private static IReadOnlyDictionary<string, string[]> BuildErrors(IReadOnlyList<FieldErrors> errors)
    {
        var map = new OrderedDictionary<string, string[]>(errors.Count, StringComparer.Ordinal);
        foreach (FieldErrors? entry in errors)
        {
            if (entry?.Key is null || entry.Messages is null)
            {
                throw new ArgumentException("Every errors entry needs a key and a message list.", nameof(errors));
            }

            string[] messages = entry.Messages.ToArray();
            map[entry.Key] = map.TryGetValue(entry.Key, out string[]? earlier) ? [.. earlier, .. messages] : messages;
        }

        return new ReadOnlyDictionary<string, string[]>(map);
    }
}
