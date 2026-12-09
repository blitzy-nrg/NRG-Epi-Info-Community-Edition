using System.Text.Json;
using System.Text.Json.Serialization;
using EpiInfo.Domain.Contracts;

namespace EpiInfo.Api.Http;

/// <summary>
/// The JSON serializer and parser settings of the whole API. Every response body, the endpoint metadata and
/// the generated OpenAPI document use <see cref="Configure"/>'s settings, and every request body is parsed with
/// <see cref="DocumentOptions"/>; no other file builds its own <see cref="JsonSerializerOptions"/> or
/// <see cref="JsonDocumentOptions"/>.
/// </summary>
/// <remarks>
/// The settings reproduce the client's exact wire types: camelCase member names, field names in their stored
/// <c>metaFields.Name</c> casing wherever they are dictionary keys, enum members such as
/// <see cref="FieldType.LegalValues"/> and <see cref="DiagnosticSeverity.Info"/> as camelCase strings, numbers
/// only as JSON numbers, and every member present with null where there is no value.
/// </remarks>
public static class ApiJson
{
    /// <summary>The deepest nesting a request body may have; a deeper body is malformed JSON.</summary>
    private const int MaxBodyDepth = 64;

    /// <summary>
    /// The API's serializer options, built once from <see cref="JsonSerializerDefaults.Web"/> and
    /// <see cref="Configure"/>.
    /// </summary>
    /// <remarks>
    /// The instance is read-only, so it can be shared across threads and no caller can change the wire format.
    /// Writers that bypass the framework's JSON results, such as the problem+json writer, serialise with it.
    /// </remarks>
    public static JsonSerializerOptions Options { get; } = CreateOptions();

    /// <summary>The parser options every request body is read with.</summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><description>
    /// Trailing commas and comments are rejected, so the only accepted text is strict RFC 8259 JSON and a body
    /// the serializer would refuse is never treated as valid here.
    /// </description></item>
    /// <item><description>
    /// The nesting limit keeps a hostile body from exhausting the parser; the request bodies nest at most
    /// three levels.
    /// </description></item>
    /// <item><description>
    /// Duplicate property names are kept. The request-shape checks report a repeated member themselves, with a
    /// <c>body</c>, <c>values</c> or <c>criteria</c> error; a parser that rejected duplicates would turn those
    /// into an unlocated malformed-body error.
    /// </description></item>
    /// </list>
    /// The options are a value type, so each read returns a copy and the shared settings cannot be changed.
    /// </remarks>
    public static JsonDocumentOptions DocumentOptions { get; } = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = MaxBodyDepth,

        // Must stay true: duplicate members have to reach the request-shape checks, which report them by key.
        AllowDuplicateProperties = true,
    };

    /// <summary>
    /// Applies the API's serializer settings to an options instance the caller owns, such as the framework's
    /// HTTP JSON options, so that typed results, endpoint metadata and the OpenAPI schema generator all agree
    /// with <see cref="Options"/>.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><description>
    /// Member names are camelCase, as the exact wire types spell them.
    /// </description></item>
    /// <item><description>
    /// Dictionary keys are written as given, because they are field names in stored casing (<c>values</c>,
    /// <c>assigned</c>) or request member names (<c>errors</c>); a key policy would re-case them.
    /// </description></item>
    /// <item><description>
    /// Numbers are strict. The web defaults also read numbers written as strings, which would make every
    /// number schema in the OpenAPI document <c>integer | string</c> with a pattern and so break the generated
    /// client types.
    /// </description></item>
    /// <item><description>
    /// Member names match ordinally. Request bodies are checked member by member with ordinal names, and the
    /// serializer must not imply a looser match.
    /// </description></item>
    /// <item><description>
    /// Enums are written as camelCase strings. Serialising a value that is not a defined member throws
    /// <see cref="JsonException"/> instead of writing a number, and an integer is never read as an enum.
    /// This keeps <see cref="FieldType"/> and <see cref="DiagnosticSeverity"/> within their documented string
    /// unions. The field-event name is a plain string member and never passes through this converter.
    /// </description></item>
    /// <item><description>
    /// No member is ignored when null, so a response carries every member with null where there is no value.
    /// A member that must be omitted when null says so with its own attribute.
    /// </description></item>
    /// <item><description>
    /// Output is compact, and comments and trailing commas are rejected on reading, as in
    /// <see cref="DocumentOptions"/>.
    /// </description></item>
    /// </list>
    /// No converter for <see cref="object"/> is added: record values are already scalars (strings, numbers,
    /// booleans or null, with dates as <c>YYYY-MM-DD</c> strings), and their runtime type decides their JSON
    /// type. Applying the settings again leaves exactly one string-enum converter.
    /// </remarks>
    /// <param name="options">The options to change; it must not be read-only yet.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="options"/> is already read-only.</exception>
    public static void Configure(JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        options.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        options.DictionaryKeyPolicy = null;
        options.NumberHandling = JsonNumberHandling.Strict;
        options.PropertyNameCaseInsensitive = false;
        options.DefaultIgnoreCondition = JsonIgnoreCondition.Never;
        options.WriteIndented = false;
        options.ReadCommentHandling = JsonCommentHandling.Disallow;
        options.AllowTrailingCommas = false;

        // An existing string-enum converter is replaced rather than kept, because its naming policy cannot be
        // read: one with no policy would write "LegalValues" instead of "legalValues". Converters are matched
        // in list order, so the replacement takes the first converter's place.
        int index = RemoveStringEnumConverters(options.Converters);
        options.Converters.Insert(index, new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
    }

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        Configure(options);
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }

    /// <summary>
    /// Removes every <see cref="JsonStringEnumConverter"/> from <paramref name="converters"/> and returns the
    /// index of the first one removed, or the list's length when there was none.
    /// </summary>
    private static int RemoveStringEnumConverters(IList<JsonConverter> converters)
    {
        int first = -1;
        for (int i = converters.Count - 1; i >= 0; i--)
        {
            if (converters[i] is JsonStringEnumConverter)
            {
                converters.RemoveAt(i);
                first = i;
            }
        }

        return first >= 0 ? first : converters.Count;
    }
}
