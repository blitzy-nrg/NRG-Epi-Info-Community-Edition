using EpiInfo.Domain.Validation;

namespace EpiInfo.Api.Errors;

/// <summary>
/// A request the API answers with a problem body: a status, a stable code and, for a 400, the offending keys
/// with their messages. Request-shape readers and services throw it; <c>ExceptionMappingMiddleware</c>
/// turns it into the body that <see cref="ApiProblem.Create"/> builds and <see cref="ApiProblem.WriteAsync"/>
/// writes, so every endpoint answers the same problem alike.
/// </summary>
/// <remarks>
/// The exception only describes the problem. It never builds JSON, never writes the response and carries no
/// free-form <c>detail</c>: the detail is the fixed sentence <see cref="ProblemCodes"/> holds for
/// <see cref="Code"/>. Its <see cref="Exception.Message"/> is the code alone, so logging it can never leak a
/// submitted value, SQL text or connection-string content. Unexpected failures (500) and an unavailable
/// database (503, raised by the store) are other exception types, so this type has no helper for them.
/// </remarks>
public sealed class ApiProblemException : Exception
{
    /// <summary>
    /// Describes a problem with <paramref name="code"/>, answered with <paramref name="status"/>.
    /// </summary>
    /// <param name="status">The HTTP status; it must be the status <see cref="ProblemCodes.StatusOf"/> gives the code.</param>
    /// <param name="code">One of the <see cref="ProblemCodes"/> constants; it also becomes the exception message.</param>
    /// <param name="errors">
    /// The keys and messages of a 400 problem in report order, stored as given. Ordering of the body, the
    /// merging of a repeated key and the omission of an empty list belong to <see cref="ApiProblem.Create"/>.
    /// </param>
    /// <exception cref="ArgumentException">
    /// <paramref name="code"/> is not a catalog code, or <paramref name="status"/> is not its status. Both are
    /// programming errors, which the middleware answers with 500 <c>internal_error</c>.
    /// </exception>
    public ApiProblemException(int status, string code, IReadOnlyList<FieldErrors>? errors = null)
        : base(code)
    {
        if (!ProblemCodes.IsKnown(code))
        {
            // The rejected value is not echoed: codes are chosen by code, never taken from a request.
            throw new ArgumentException("The problem code is not a known code.", nameof(code));
        }

        if (status != ProblemCodes.StatusOf(code))
        {
            throw new ArgumentException("The status does not match the problem code's status.", nameof(status));
        }

        Status = status;
        Code = code;
        Errors = errors;
    }

    /// <summary>The HTTP status of the problem body, always the status of <see cref="Code"/>.</summary>
    public int Status { get; }

    /// <summary>The stable machine value of the problem body, one of the <see cref="ProblemCodes"/> constants.</summary>
    public string Code { get; }

    /// <summary>
    /// The keys and messages that become the body's <c>errors</c> member, in report order; null when the
    /// problem names no key. Keys are stored field names or request member names (an <c>unknown_field</c> key is
    /// the name as supplied), and messages are fixed texts that never hold a submitted value.
    /// </summary>
    public IReadOnlyList<FieldErrors>? Errors { get; }

    /// <summary>
    /// A 400 <c>bad_request</c> naming one request member, such as <c>body</c>, <c>values</c>, <c>event</c>,
    /// <c>fieldName</c>, <c>criteria</c>, <c>position</c>, <c>page</c>, <c>pageSize</c>,
    /// <c>includeDeleted</c> or <c>q</c>.
    /// </summary>
    /// <param name="key">The offending request member.</param>
    /// <param name="message">One fixed sentence that does not echo the submitted value.</param>
    /// <returns>The exception, for the caller to throw.</returns>
    /// <exception cref="ArgumentException"><paramref name="key"/> or <paramref name="message"/> is null or blank.</exception>
    public static ApiProblemException BadRequest(string key, string message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        return new ApiProblemException(
            StatusCodes.Status400BadRequest,
            ProblemCodes.BadRequest,
            [new FieldErrors(key, [message])]);
    }

    /// <summary>
    /// A 400 <c>bad_request</c> naming several request members at once, each with its messages, for example
    /// the field-event <c>values</c> key whose messages name each mistyped field.
    /// </summary>
    /// <param name="errors">The offending keys in report order; at least one.</param>
    /// <returns>The exception, for the caller to throw.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="errors"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="errors"/> is empty.</exception>
    public static ApiProblemException BadRequest(IReadOnlyList<FieldErrors> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        if (errors.Count == 0)
        {
            throw new ArgumentException("A bad_request problem names at least one key.", nameof(errors));
        }

        return new ApiProblemException(StatusCodes.Status400BadRequest, ProblemCodes.BadRequest, errors);
    }

    /// <summary>
    /// A 400 problem from a failed Domain outcome, such as <c>ValidationOutcome</c> or
    /// <c>SearchCriteriaOutcome</c>: <c>unknown_field</c>, <c>unsupported_field</c>,
    /// <c>validation_failed</c>, <c>empty_record</c> or <c>invalid_criteria</c>.
    /// </summary>
    /// <param name="code">The outcome's code; it must be a 400 code.</param>
    /// <param name="errors">
    /// The outcome's keys in report order. An empty list, as <c>empty_record</c> carries, becomes a problem with
    /// no keys, so its body has no <c>errors</c> member.
    /// </param>
    /// <returns>The exception, for the caller to throw.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="errors"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="code"/> is not a 400 catalog code.</exception>
    public static ApiProblemException FromOutcome(string code, IReadOnlyList<FieldErrors> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        return new ApiProblemException(StatusCodes.Status400BadRequest, code, errors.Count == 0 ? null : errors);
    }

    /// <summary>
    /// A 404 problem: <c>form_not_found</c>, <c>record_not_found</c>, <c>position_out_of_range</c> or
    /// <c>not_found</c>.
    /// </summary>
    /// <param name="code">A 404 catalog code.</param>
    /// <returns>The exception, for the caller to throw.</returns>
    /// <exception cref="ArgumentException"><paramref name="code"/> is not a 404 catalog code.</exception>
    public static ApiProblemException NotFound(string code) =>
        new(StatusCodes.Status404NotFound, code);

    /// <summary>A 409 problem, normally <c>record_deleted</c> for a PUT on a soft-deleted record.</summary>
    /// <param name="code">A 409 catalog code.</param>
    /// <returns>The exception, for the caller to throw.</returns>
    /// <exception cref="ArgumentException"><paramref name="code"/> is not a 409 catalog code.</exception>
    public static ApiProblemException Conflict(string code) =>
        new(StatusCodes.Status409Conflict, code);

    /// <summary>
    /// A 403 <c>permission_denied</c>, for a write the database login has no INSERT or UPDATE permission for.
    /// </summary>
    /// <returns>The exception, for the caller to throw.</returns>
    public static ApiProblemException Forbidden() =>
        new(StatusCodes.Status403Forbidden, ProblemCodes.PermissionDenied);

    /// <summary>A 413 <c>payload_too_large</c>, for a request body over 1 MB, declared or streamed.</summary>
    /// <returns>The exception, for the caller to throw.</returns>
    public static ApiProblemException PayloadTooLarge() =>
        new(StatusCodes.Status413PayloadTooLarge, ProblemCodes.PayloadTooLarge);

    /// <summary>
    /// A 415 <c>unsupported_media_type</c>, for a body endpoint called with a content type other than
    /// <c>application/json</c>.
    /// </summary>
    /// <returns>The exception, for the caller to throw.</returns>
    public static ApiProblemException UnsupportedMediaType() =>
        new(StatusCodes.Status415UnsupportedMediaType, ProblemCodes.UnsupportedMediaType);
}
