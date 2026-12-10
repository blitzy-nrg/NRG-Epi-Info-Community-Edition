using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Unicode;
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
/// 413 <c>payload_too_large</c> when the declared <c>Content-Length</c> exceeds the server's request-body limit
/// (before reading), or when the decoded body bytes exceed that limit.
/// </description></item>
/// <item><description>
/// 400 <c>bad_request</c> with the key <c>body</c> when the body is not valid UTF-8 JSON, cannot be read, or has
/// framing that exceeds the transport allowance, such as excessive chunk extensions.
/// </description></item>
/// </list>
/// <para>
/// The member and type rules of each body, including whether the root is an object, belong to
/// <c>RequestShape</c>. For the client-input rejections above, the reader throws an
/// <see cref="ApiProblemException"/> so the exception middleware can write the problem response.
/// Cancellation and unexpected failures propagate unchanged; the middleware decides how to respond.
/// This class never touches the response. Its messages are fixed sentences that never quote the body,
/// a parser message or a byte position, because a parser message can echo submitted text.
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

    private const long ExtensionAllowance = 2 * 1024 * 1024;

    /// <summary>
    /// Checks the content type and size of <paramref name="request"/> and parses its body as one JSON document.
    /// </summary>
    /// <remarks>
    /// <para>
    /// After checking the declared length, the reader counts decoded bytes against the original server limit.
    /// For a stream with no declared length and a writable size feature, it raises Kestrel's per-request limit to
    /// a transport allowance: the costliest extension-free chunk framing Kestrel accepts for an entity at that limit,
    /// plus room for chunk extensions and trailer fields, saturated at <see cref="long.MaxValue"/>. Framing beyond it
    /// is unreadable (400), so only the decoded count and the declared length decide 413. Where the reader leaves
    /// Kestrel's limit as the entity limit, Kestrel's own 413 stays 413.
    /// </para>
    /// <para>
    /// The body is streamed into the parser with no request buffering and no intermediate string. The parsed
    /// value's raw bytes are checked for well-formed UTF-8 (RFC 8259, section 8.1), including names and values
    /// that <c>RequestShape</c> does not read. Duplicate member names are kept for <c>RequestShape</c> to report.
    /// The caller owns the returned document and disposes it once the request shape has copied what it needs:
    /// <c>using var doc = await JsonBodyReader.ReadAsync(context.Request, ct);</c>
    /// </para>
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

        IHttpMaxRequestBodySizeFeature? sizeFeature = request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        long? entityLimit = sizeFeature?.MaxRequestBodySize;
        long? declaredLength = request.ContentLength;
        if (declaredLength > entityLimit)
        {
            throw ApiProblemException.PayloadTooLarge();
        }

        bool raisedTransportAllowance = false;
        if (declaredLength is null && entityLimit is long maxEntityBytes && sizeFeature is { IsReadOnly: false })
        {
            // A one-byte chunk with the longest chunk-size line Kestrel accepts ("00000001" CRLF, data, CRLF) costs
            // 13 bytes per entity byte, and the final "00000000" CRLF CRLF costs 12. ExtensionAllowance is room for
            // chunk extensions and trailer fields, which RFC 9112 section 7.1.1 lets a server limit with a 4xx. It
            // exceeds Kestrel's default request buffer (1 MiB), the most Kestrel parses ahead of this reader, so an
            // entity over the limit without extensions always reaches the decoded check first. The sum saturates.
            const int OneByteChunkSize = 13;
            const int FinalChunkSize = 12;
            sizeFeature.MaxRequestBodySize =
                maxEntityBytes > (long.MaxValue - FinalChunkSize - ExtensionAllowance) / OneByteChunkSize
                    ? long.MaxValue
                    : maxEntityBytes * OneByteChunkSize + FinalChunkSize + ExtensionAllowance;
            raisedTransportAllowance = true;
        }

        try
        {
            Stream body = entityLimit is long maxBytes ? new EntitySizeLimitedStream(request.Body, maxBytes) : request.Body;
            JsonDocument document = await JsonDocument.ParseAsync(body, ApiJson.DocumentOptions, ct);

            // The parser can defer encoding errors in strings. The raw root includes members the shape gate ignores.
            if (!Utf8.IsValid(JsonMarshal.GetRawUtf8Value(document.RootElement)))
            {
                document.Dispose();
                throw ApiProblemException.BadRequest(BodyKey, MalformedBodyMessage);
            }

            return document;
        }
        catch (JsonException)
        {
            // Covers an empty body, truncated text, invalid tokens and nesting beyond the depth limit.
            throw ApiProblemException.BadRequest(BodyKey, MalformedBodyMessage);
        }
        catch (BadHttpRequestException exception)
            when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge && !raisedTransportAllowance)
        {
            // Without a raised allowance, Kestrel's limit is the entity limit itself.
            throw ApiProblemException.PayloadTooLarge();
        }
        catch (BadHttpRequestException)
        {
            // Malformed chunking, a body that ends before its declared length, or framing beyond the raised
            // transport allowance: that 413 measures framing, while only decoded bytes decide the entity limit.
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

    /// <summary>Limits reads to a decoded byte budget without owning or buffering the request stream.</summary>
    private sealed class EntitySizeLimitedStream(Stream body, long limit) : Stream
    {
        private long remainingBytes = limit;

        public override bool CanRead => body.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ValidateBufferArguments(buffer, offset, count);
            return Read(buffer.AsSpan(offset, count));
        }

        public override int Read(Span<byte> buffer) =>
            CountBytes(body.Read(buffer[..ReadLength(buffer.Length)]));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            ValidateBufferArguments(buffer, offset, count);
            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            CountBytes(await body.ReadAsync(buffer[..ReadLength(buffer.Length)], cancellationToken));

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        // Read at most one byte beyond the remaining budget to distinguish exact length from overflow.
        private int ReadLength(int requested) => remainingBytes < requested ? (int)remainingBytes + 1 : requested;

        private int CountBytes(int count)
        {
            if (count > remainingBytes)
            {
                throw ApiProblemException.PayloadTooLarge();
            }

            remainingBytes -= count;
            return count;
        }
    }
}
