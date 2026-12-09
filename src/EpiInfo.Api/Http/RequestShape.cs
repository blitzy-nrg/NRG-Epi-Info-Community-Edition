using System.Text.Json;
using EpiInfo.Api.Errors;
using EpiInfo.Domain.Contracts;
using EpiInfo.Domain.Validation;
using EpiInfo.Domain.Values;

namespace EpiInfo.Api.Http;

/// <summary>The checked body of <c>POST</c> and <c>PUT</c> of a record, <c>{values}</c>.</summary>
/// <param name="Values">
/// The entries of <c>values</c> in document order, each name exactly as supplied. No two names are equal
/// ignoring case. Field names and value types are not yet judged against the form; <c>RecordValidator</c> does
/// that.
/// </param>
public sealed record SaveShape(IReadOnlyList<KeyValuePair<string, JsonInput>> Values);

/// <summary>The checked body of <c>POST /api/forms/{viewId}/checkcode/field-event</c>.</summary>
/// <param name="Event">
/// Exactly <c>FieldBefore</c>, <c>FieldAfter</c> or <c>FieldClick</c>, the event name the interpreter's
/// <c>Run</c> takes.
/// </param>
/// <param name="FieldName">The field name as supplied; <c>FieldEventService</c> resolves it.</param>
/// <param name="Values">
/// The entries of <c>values</c> in document order, each name exactly as supplied. No two names are equal
/// ignoring case.
/// </param>
public sealed record FieldEventShape(
    string Event,
    string FieldName,
    IReadOnlyList<KeyValuePair<string, JsonInput>> Values);

/// <summary>
/// The member and type rules of the four request bodies: <c>POST</c> and <c>PUT</c> of a record, the record search
/// and the check-code field event. It runs on the document <see cref="JsonBodyReader"/> parsed, before any form is
/// consulted.
/// </summary>
/// <remarks>
/// <para>
/// Every failure is a 400 <c>bad_request</c> thrown as an <see cref="ApiProblemException"/>, with one fixed
/// message per offending key that never echoes a supplied name or value. A <c>body</c> failure (a root that is
/// not an object, a repeated top-level member, or text that cannot be read as a string) is always reported alone.
/// Otherwise every failing member of the body is reported in one response, in the member order of the body's
/// contract.
/// </para>
/// <para>
/// Member names match ordinally and case-sensitively, as the camelCase contract spells them, and members the
/// contract does not name, differently cased ones included, are ignored. Field names inside <c>values</c> and
/// <c>criteria</c> are not judged here: unknown, unsupported and mistyped fields belong to the Domain validators
/// and to <c>FieldEventService</c>.
/// </para>
/// <para>
/// The readers are pure and stateless. Every string they return is copied out of the document, so the caller may
/// dispose it as soon as the call returns, and no <see cref="JsonElement"/> leaves this class.
/// </para>
/// </remarks>
public static class RequestShape
{
    /// <summary>The <c>body</c> message for a root that is not a JSON object.</summary>
    public const string BodyNotObjectMessage = "The request body must be a JSON object.";

    /// <summary>The <c>body</c> message for a top-level member named twice.</summary>
    public const string BodyDuplicateMemberMessage = "The request body names a member more than once.";

    /// <summary>The <c>values</c> message for a missing member or one that is not a JSON object.</summary>
    public const string ValuesNotObjectMessage = "values must be a JSON object.";

    /// <summary>The <c>values</c> message for two entries whose names are equal ignoring case.</summary>
    public const string ValuesDuplicateMessage = "values names a field more than once.";

    /// <summary>The <c>criteria</c> message for any shape failure of the list or of one of its elements.</summary>
    public const string CriteriaMessage =
        "criteria must be a list of {field, value} objects with a string field and a string or null value.";

    /// <summary>The <c>includeDeleted</c> message for a search member that is present and not a boolean.</summary>
    public const string IncludeDeletedMessage = "includeDeleted must be true or false.";

    /// <summary>The <c>event</c> message for a missing member or one that is not exactly one of the three names.</summary>
    public const string EventMessage = "event must be FieldBefore, FieldAfter or FieldClick.";

    /// <summary>The <c>fieldName</c> message for a missing member or one that is not a string.</summary>
    public const string FieldNameMessage = "fieldName must be a string.";

    private const string BodyKey = "body";
    private const string ValuesKey = "values";
    private const string CriteriaKey = "criteria";
    private const string IncludeDeletedKey = "includeDeleted";
    private const string EventKey = "event";
    private const string FieldNameKey = "fieldName";
    private const string FieldMember = "field";
    private const string ValueMember = "value";

    /// <summary>Checks the body of <c>POST</c> or <c>PUT</c> of a record.</summary>
    /// <param name="document">The parsed body.</param>
    /// <returns>The <c>values</c> entries in document order; an empty object gives an empty list.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="document"/> is null.</exception>
    /// <exception cref="ApiProblemException">
    /// 400 <c>bad_request</c> with the key <c>body</c>, or with the key <c>values</c>.
    /// </exception>
    public static SaveShape ReadSave(JsonDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        Dictionary<string, JsonElement> members = ReadRoot(document);

        var errors = new List<FieldErrors>(1);
        IReadOnlyList<KeyValuePair<string, JsonInput>>? values = ReadValues(members, errors);
        if (values is null)
        {
            throw ApiProblemException.BadRequest(errors);
        }

        return new SaveShape(values);
    }

    /// <summary>Checks the body of the record search.</summary>
    /// <param name="document">The parsed body.</param>
    /// <returns>
    /// The criteria in document order with field names as supplied, and <c>includeDeleted</c>, false when absent.
    /// An empty criteria list is a valid shape; <c>SearchCriteriaValidator</c> rejects it.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="document"/> is null.</exception>
    /// <exception cref="ApiProblemException">
    /// 400 <c>bad_request</c> with the key <c>body</c>, or with the keys <c>criteria</c> and
    /// <c>includeDeleted</c>, in that order, for those that fail.
    /// </exception>
    public static SearchRequest ReadSearch(JsonDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        Dictionary<string, JsonElement> members = ReadRoot(document);

        var errors = new List<FieldErrors>(2);
        IReadOnlyList<SearchCriterion>? criteria = ReadCriteria(members, errors);
        bool? includeDeleted = ReadIncludeDeleted(members, errors);
        if (criteria is null || includeDeleted is not bool include)
        {
            throw ApiProblemException.BadRequest(errors);
        }

        return new SearchRequest(criteria, include);
    }

    /// <summary>Checks the body of the check-code field event.</summary>
    /// <param name="document">The parsed body.</param>
    /// <returns>The event name, the field name as supplied and the <c>values</c> entries in document order.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="document"/> is null.</exception>
    /// <exception cref="ApiProblemException">
    /// 400 <c>bad_request</c> with the key <c>body</c>, or with the keys <c>event</c>, <c>fieldName</c> and
    /// <c>values</c>, in that order, for those that fail.
    /// </exception>
    public static FieldEventShape ReadFieldEvent(JsonDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        Dictionary<string, JsonElement> members = ReadRoot(document);

        var errors = new List<FieldErrors>(3);
        string? eventName = ReadEvent(members, errors);
        string? fieldName = ReadFieldName(members, errors);
        IReadOnlyList<KeyValuePair<string, JsonInput>>? values = ReadValues(members, errors);
        if (eventName is null || fieldName is null || values is null)
        {
            throw ApiProblemException.BadRequest(errors);
        }

        return new FieldEventShape(eventName, fieldName, values);
    }

    /// <summary>
    /// Applies the root rule and returns the top-level members by ordinal name. Every name is read before a
    /// repeat is reported, so unreadable text anywhere among the names is reported as malformed JSON.
    /// </summary>
    private static Dictionary<string, JsonElement> ReadRoot(JsonDocument document)
    {
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw ApiProblemException.BadRequest(BodyKey, BodyNotObjectMessage);
        }

        var members = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        bool repeated = false;
        foreach (JsonProperty member in root.EnumerateObject())
        {
            repeated |= !members.TryAdd(ReadName(member), member.Value);
        }

        if (repeated)
        {
            // Which of the repeated values was meant cannot be known, so no member is judged.
            throw ApiProblemException.BadRequest(BodyKey, BodyDuplicateMemberMessage);
        }

        return members;
    }

    /// <summary>
    /// Reads <c>values</c>, or adds its error and returns null. Every entry is read before a repeated name is
    /// reported.
    /// </summary>
    private static IReadOnlyList<KeyValuePair<string, JsonInput>>? ReadValues(
        Dictionary<string, JsonElement> members,
        List<FieldErrors> errors)
    {
        if (!members.TryGetValue(ValuesKey, out JsonElement values) || values.ValueKind != JsonValueKind.Object)
        {
            errors.Add(new FieldErrors(ValuesKey, [ValuesNotObjectMessage]));
            return null;
        }

        // FormIndex resolves field names ignoring case, so two names equal ignoring case would name one field.
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<KeyValuePair<string, JsonInput>>();
        bool repeated = false;
        foreach (JsonProperty entry in values.EnumerateObject())
        {
            string name = ReadName(entry);
            repeated |= !names.Add(name);
            entries.Add(new KeyValuePair<string, JsonInput>(name, ToInput(entry.Value)));
        }

        if (repeated)
        {
            errors.Add(new FieldErrors(ValuesKey, [ValuesDuplicateMessage]));
            return null;
        }

        return entries.AsReadOnly();
    }

    /// <summary>
    /// Reduces one <c>values</c> entry to its JSON-neutral form. Type judgement against the field, including of
    /// objects, arrays and non-finite numbers, belongs to <see cref="FieldValueCodec"/>.
    /// </summary>
    private static JsonInput ToInput(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null => JsonInput.Null,
        JsonValueKind.String => JsonInput.FromString(ReadString(value)),

        // The raw token text feeds the 39-character limit of a number field whose pattern is None, because the
        // user's typed text never reaches the server.
        JsonValueKind.Number => JsonInput.FromNumber(
            value.TryGetDouble(out double number) && double.IsFinite(number) ? number : null,
            ReadRawText(value)),
        JsonValueKind.True => JsonInput.FromBoolean(true),
        JsonValueKind.False => JsonInput.FromBoolean(false),
        JsonValueKind.Object => JsonInput.Object(ReadRawText(value)),
        JsonValueKind.Array => JsonInput.Array(ReadRawText(value)),
        _ => throw new InvalidOperationException("A parsed JSON document holds no undefined value."),
    };

    /// <summary>
    /// Reads <c>criteria</c>, or adds its one error and returns null. Every element is read, even after one has
    /// failed, so unreadable text in any criterion string is reported as malformed JSON whatever its position.
    /// </summary>
    private static IReadOnlyList<SearchCriterion>? ReadCriteria(
        Dictionary<string, JsonElement> members,
        List<FieldErrors> errors)
    {
        if (!members.TryGetValue(CriteriaKey, out JsonElement list) || list.ValueKind != JsonValueKind.Array)
        {
            errors.Add(new FieldErrors(CriteriaKey, [CriteriaMessage]));
            return null;
        }

        var criteria = new List<SearchCriterion>(list.GetArrayLength());
        bool valid = true;
        foreach (JsonElement element in list.EnumerateArray())
        {
            SearchCriterion? criterion = ReadCriterion(element);
            if (criterion is null)
            {
                valid = false;
            }
            else
            {
                criteria.Add(criterion);
            }
        }

        if (!valid)
        {
            errors.Add(new FieldErrors(CriteriaKey, [CriteriaMessage]));
            return null;
        }

        return criteria.AsReadOnly();
    }

    /// <summary>
    /// Reads one criterion: an object naming no member twice, whose <c>field</c> is a string and whose required
    /// <c>value</c> is a string or null. Returns null when the element breaks that shape.
    /// </summary>
    private static SearchCriterion? ReadCriterion(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        bool repeated = false;
        JsonElement? field = null;
        JsonElement? value = null;
        foreach (JsonProperty member in element.EnumerateObject())
        {
            string name = ReadName(member);
            repeated |= !names.Add(name);
            if (string.Equals(name, FieldMember, StringComparison.Ordinal))
            {
                field = member.Value;
            }
            else if (string.Equals(name, ValueMember, StringComparison.Ordinal))
            {
                value = member.Value;
            }
        }

        if (repeated
            || field is not { ValueKind: JsonValueKind.String } fieldText
            || value is not { ValueKind: JsonValueKind.String or JsonValueKind.Null } valueToken)
        {
            return null;
        }

        return new SearchCriterion(
            ReadString(fieldText),
            valueToken.ValueKind == JsonValueKind.Null ? null : ReadString(valueToken));
    }

    /// <summary>
    /// Reads the search <c>includeDeleted</c>: false when absent, the literal when it is a boolean; otherwise adds
    /// its error and returns null. A JSON null or a string such as <c>"true"</c> is not a boolean.
    /// </summary>
    private static bool? ReadIncludeDeleted(Dictionary<string, JsonElement> members, List<FieldErrors> errors)
    {
        if (!members.TryGetValue(IncludeDeletedKey, out JsonElement includeDeleted))
        {
            return false;
        }

        switch (includeDeleted.ValueKind)
        {
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            default:
                errors.Add(new FieldErrors(IncludeDeletedKey, [IncludeDeletedMessage]));
                return null;
        }
    }

    /// <summary>
    /// Reads the field-event <c>event</c> as its exact wire name, or adds its error and returns null. The names
    /// are matched ordinally by <see cref="FieldEventNames.TryParseExact"/>, never by an enum converter, which
    /// would also accept numbers and other casings.
    /// </summary>
    private static string? ReadEvent(Dictionary<string, JsonElement> members, List<FieldErrors> errors)
    {
        if (members.TryGetValue(EventKey, out JsonElement eventName)
            && eventName.ValueKind == JsonValueKind.String
            && FieldEventNames.TryParseExact(ReadString(eventName), out FieldEventName parsed))
        {
            return FieldEventNames.ToWireName(parsed);
        }

        errors.Add(new FieldErrors(EventKey, [EventMessage]));
        return null;
    }

    /// <summary>Reads the field-event <c>fieldName</c>, or adds its error and returns null.</summary>
    private static string? ReadFieldName(Dictionary<string, JsonElement> members, List<FieldErrors> errors)
    {
        if (members.TryGetValue(FieldNameKey, out JsonElement fieldName) && fieldName.ValueKind == JsonValueKind.String)
        {
            return ReadString(fieldName);
        }

        errors.Add(new FieldErrors(FieldNameKey, [FieldNameMessage]));
        return null;
    }

    /// <summary>Reads a <see cref="JsonValueKind.String"/> token; every caller checks the kind first.</summary>
    private static string ReadString(JsonElement element) => Transcode(element, static token => token.GetString()!);

    /// <summary>Reads a member name.</summary>
    private static string ReadName(JsonProperty member) => Transcode(member, static property => property.Name);

    /// <summary>Reads the raw text of a number, object or array token.</summary>
    private static string ReadRawText(JsonElement element) => Transcode(element, static token => token.GetRawText());

    /// <summary>
    /// The one place text is copied out of the document. The parser accepts invalid UTF-8 inside strings and
    /// names, and an escaped lone surrogate, and both surface only when the text is transcoded, as
    /// <see cref="InvalidOperationException"/>. Such a body is malformed JSON (400), never an unexpected failure
    /// (500).
    /// </summary>
    private static string Transcode<TSource>(TSource source, Func<TSource, string> read)
    {
        try
        {
            return read(source);
        }
        catch (InvalidOperationException)
        {
            throw ApiProblemException.BadRequest(BodyKey, JsonBodyReader.MalformedBodyMessage);
        }
    }
}
