using System.Text.Json;
using EpiInfo.Api.Errors;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;

namespace EpiInfo.Api.Http;

/// <summary>
/// Reads the JSON body of the four endpoints that take one: <c>POST</c> and <c>PUT</c> of a record, the record
/// search and the check-code field event. No endpoint reads <see cref="HttpRequest.Body"/> itself.
/// </summary>
/// <remarks>
/// <para>
/// The checks run in a fixed order, and the first that fails decides the response:
/// </para>
/// <list type="number">
/// <item><description>
/// 415 <c>unsupported_media_type</c> when the content type is missing, does not parse, or is not
/// <c>application/json</c> (ignoring case; parameters such as <c>charset</c> are ignored).
/// </description></item>
/// <item><description>
/// 413 <c>payload_too_large</c> when the declared <c>Content-Length</c> exceeds the server's request-body limit,
/// before a byte is read, or when a chunked or streamed body crosses that limit while it is read.
/// </description></item>
/// <item><description>
/// 400 <c>bad_request</c> with the key <c>body</c> when the body is not valid JSON or cannot be read.
/// </description></item>
/// </list>
/// <para>
/// The member and type rules of each body, including whether the root is an object, belong to
/// <c>RequestShape</c>. Every failure is thrown as an <see cref="ApiProblemException"/> for the exception
/// middleware to write; this class never touches the response. Its messages are fixed sentences that never
/// quote the body, a parser message or a byte position, because a parser message can echo submitted text.
/// </para>
/// </remarks>
public static class JsonBodyReader
{
    /// <summary>The <c>body</c> message for text that is not one strict JSON value, an empty body included.</summary>
    public const string MalformedBodyMessage = "The request body is not valid JSON.";

    /// <summary>The <c>body</c> message for a body the server could not read, such as malformed chunking.</summary>
    public const string UnreadableBodyMessage = "The request body could not be read.";

    private const string BodyKey = "body";

    private const string JsonMediaType = "application/json";

    /// <summary>
    /// Checks the content type and size of <paramref name="request"/> and parses its body as one JSON document.
    /// </summary>
    /// <remarks>
    /// The body is streamed into the parser as UTF-8 (RFC 8259, section 8.1), with no request buffering and no
    /// intermediate string, so a body in another encoding fails as malformed JSON. Duplicate member names are
    /// kept for <c>RequestShape</c> to report. The caller owns the returned document and disposes it once
    /// the request shape has copied what it needs:
    /// <c>using var doc = await JsonBodyReader.ReadAsync(context.Request, ct);</c>
    /// </remarks>
    /// <param name="request">The request of a body endpoint.</param>
    /// <param name="ct">Cancels the read; normally the request's abort token.</param>
    /// <returns>The parsed body, whatever its root kind.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is null.</exception>
    /// <exception cref="ApiProblemException">
    /// 415 <c>unsupported_media_type</c>, 413 <c>payload_too_large</c>, or 400 <c>bad_request</c> with the key
    /// <c>body</c> and <see cref="MalformedBodyMessage"/> or <see cref="UnreadableBodyMessage"/>.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="ct"/> was cancelled, for example because the client aborted the request; it propagates
    /// unchanged so that no response is written for a client that has gone.
    /// </exception>
    public static async Task<JsonDocument> ReadAsync(HttpRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!IsJsonContentType(request.ContentType))
        {
            throw ApiProblemException.UnsupportedMediaType();
        }

        // The limit is read from the server rather than from a constant of this class: the composition root sets
        // Kestrel's MaxRequestBodySize to the API's 1 MB cap, so the declared-length check and the streamed-body
        // check always enforce the same number, decided in one place. A server reporting no limit (null) has no
        // declared-length cap to apply.
        long? limit = request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>()?.MaxRequestBodySize;
        if (limit is long maxBytes && request.ContentLength > maxBytes)
        {
            throw ApiProblemException.PayloadTooLarge();
        }

        try
        {
            return await JsonDocument.ParseAsync(request.Body, ApiJson.DocumentOptions, ct);
        }
        catch (JsonException)
        {
            // Covers an empty body, truncated text, invalid tokens and nesting beyond the depth limit. Invalid UTF-8
            // inside a string value passes the parser; RequestShape rejects it when it reads the string.
            throw ApiProblemException.BadRequest(BodyKey, MalformedBodyMessage);
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            // Kestrel raises this while reading a chunked or streamed body that crosses MaxRequestBodySize. It counts
            // the chunk framing too, so a chunked JSON payload of exactly the limit is already over it.
            throw ApiProblemException.PayloadTooLarge();
        }
        catch (BadHttpRequestException)
        {
            // Malformed chunking or a body that ends before its declared length.
            throw ApiProblemException.BadRequest(BodyKey, UnreadableBodyMessage);
        }
    }

    /// <summary>
    /// Whether <paramref name="contentType"/> parses as a media type whose type and subtype are exactly
    /// <c>application/json</c>, ignoring case. <c>application/problem+json</c> and other <c>+json</c> types do not
    /// qualify.
    /// </summary>
    private static bool IsJsonContentType(string? contentType) =>
        !string.IsNullOrWhiteSpace(contentType)
        && MediaTypeHeaderValue.TryParse(contentType, out MediaTypeHeaderValue? parsed)
        && parsed.MediaType.Equals(JsonMediaType, StringComparison.OrdinalIgnoreCase);
}
