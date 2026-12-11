using System.Collections.ObjectModel;
using EpiInfo.Domain.Contracts;
using EpiInfo.Domain.Metadata;
using EpiInfo.Domain.Values;

namespace EpiInfo.Domain.Validation;

// The one server-side validator of record saves. Its rules come only from the form definition, through FormIndex,
// and on PUT it overlays the submitted values on the stored RecordDto it is passed, whose values decide the required
// check of a field the update omits or drops. It touches no database, configuration or log. The client's
// web/src/validation/validateField.ts mirrors these per-field rules, check order and messages for feedback before
// a save. It sees the draft, not the raw JSON token or values only the store has, so outcomes can differ. For
// a number with pattern None, the client counts draft characters and the server counts raw token characters.
// No message, exception text or key carries a submitted value: keys are stored field names, or for unknown_field
// the name exactly as the caller supplied it.

/// <summary>
/// Validates the <c>values</c> of a record create (POST) or update (PUT) against a form definition, and types the
/// values the save keeps.
/// </summary>
/// <remarks>
/// <para>The first of these outcomes that applies is returned, with all of its keys:</para>
/// <list type="number">
/// <item><description>
/// <see cref="OutcomeCodes.UnknownField"/>: every name that is neither a field of the form nor a system name, in
/// supplied order, each keyed by the name as supplied.
/// </description></item>
/// <item><description>
/// Values for label, group, unsupported, system and read-only fields are dropped. They are not errors and are never
/// written.
/// </description></item>
/// <item><description>
/// POST only: <see cref="OutcomeCodes.EmptyRecord"/>, with no keys, when every kept value is empty.
/// </description></item>
/// <item><description>
/// <see cref="OutcomeCodes.ValidationFailed"/>: every failing data field in page position, then tab index, order,
/// keyed by its stored name and listing every failed message.
/// </description></item>
/// </list>
/// <para>
/// Each data field is checked in this order: required; then, for a non-empty supplied value, type, length, range,
/// pattern and options. An empty required field and a type failure end the field's checks; the later checks
/// accumulate. Unlike legacy, which stops at the first missing required field, every missing field is reported.
/// </para>
/// <para>The class holds no state, so it may be called from any number of threads at once.</para>
/// </remarks>
public static class RecordValidator
{
    // Legacy rejects the typed text of a number whose pattern is exactly None when it exceeds 39 characters.
    private const int NoneMaskTextLimit = 39;

    private const string DuplicateNameMessage = "Duplicate field names must be rejected before validation.";

    /// <summary>Validates the values of a new record.</summary>
    /// <remarks>
    /// A data field absent from <paramref name="values"/>, or whose value is dropped, is stored as NULL, so it
    /// fails a required check.
    /// </remarks>
    /// <param name="index">The index over the form's definition.</param>
    /// <param name="values">
    /// The request's <c>values</c> entries in supplied order, each name as the caller sent it and each value reduced
    /// to a <see cref="JsonInput"/>. The request-shape check has already rejected names that are equal or equal
    /// ignoring case.
    /// </param>
    /// <returns>
    /// Success with the kept data-field values keyed by stored name, or the first failing outcome.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="index"/> or <paramref name="values"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// An entry has a null name, or two entries resolve to the same stored name.
    /// </exception>
    public static ValidationOutcome ValidateCreate(
        FormIndex index,
        IReadOnlyList<KeyValuePair<string, JsonInput>> values) =>
        Validate(index, values, isCreate: true, stored: null);

    /// <summary>Validates the values of an update of a stored, active record.</summary>
    /// <remarks>
    /// A data field absent from <paramref name="values"/>, or whose value is dropped, keeps its stored value, which
    /// then decides its required check. A supplied empty value stores NULL, so it fails a required check. An update
    /// is never <see cref="OutcomeCodes.EmptyRecord"/>.
    /// </remarks>
    /// <param name="index">The index over the form's definition.</param>
    /// <param name="values">
    /// The request's <c>values</c> entries in supplied order, as for <see cref="ValidateCreate"/>.
    /// </param>
    /// <param name="stored">The record as stored, read before the update.</param>
    /// <returns>
    /// Success with the supplied, kept data-field values keyed by stored name, or the first failing outcome.
    /// </returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="index"/>, <paramref name="values"/> or <paramref name="stored"/> is null.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// An entry has a null name, or two entries resolve to the same stored name.
    /// </exception>
    public static ValidationOutcome ValidateUpdate(
        FormIndex index,
        IReadOnlyList<KeyValuePair<string, JsonInput>> values,
        RecordDto stored)
    {
        ArgumentNullException.ThrowIfNull(stored);
        return Validate(index, values, isCreate: false, stored);
    }

    private static ValidationOutcome Validate(
        FormIndex index,
        IReadOnlyList<KeyValuePair<string, JsonInput>> values,
        bool isCreate,
        RecordDto? stored)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(values);

        var resolutions = ResolveAll(index, values);

        var unknown = new List<FieldErrors>();
        foreach (var resolution in resolutions)
        {
            if (resolution.Class == FieldClass.Unknown)
            {
                unknown.Add(new FieldErrors(resolution.StoredName, [ValidationMessages.UnknownField]));
            }
        }

        if (unknown.Count > 0)
        {
            return ValidationOutcome.Failure(OutcomeCodes.UnknownField, unknown.AsReadOnly());
        }

        // Drop read-only values regardless of source. The client shows check-code assignments to these fields,
        // but the save never persists them. Legacy saved such assignments because its save paths had no
        // read-only filter (Epi.Core/Data/Services/CollectedDataProvider.cs:1225-1392).
        // The separate required gate still uses IsEffectivelyEmpty for dropped or omitted read-only fields:
        // the stored value on PUT, or NULL on POST.
        var kept = new Dictionary<string, SuppliedValue>(StringComparer.Ordinal);
        for (var i = 0; i < resolutions.Length; i++)
        {
            if (resolutions[i] is { Class: FieldClass.Data, Field: { } field } && !field.Validation.ReadOnly)
            {
                var input = values[i].Value;
                kept.Add(field.Name, new SuppliedValue(input, FieldValueCodec.Decode(field.FieldType, input)));
            }
        }

        if (isCreate && kept.Values.All(supplied => supplied.Decoded.Status == DecodeStatus.Empty))
        {
            return ValidationOutcome.Failure(OutcomeCodes.EmptyRecord, Array.Empty<FieldErrors>());
        }

        var errors = new List<FieldErrors>();
        foreach (var field in index.DataFields)
        {
            SuppliedValue? supplied = kept.TryGetValue(field.Name, out var found) ? found : null;
            var messages = CheckField(index, field, supplied, stored);
            if (messages.Count > 0)
            {
                errors.Add(new FieldErrors(field.Name, messages));
            }
        }

        if (errors.Count > 0)
        {
            return ValidationOutcome.Failure(OutcomeCodes.ValidationFailed, errors.AsReadOnly());
        }

        // Only empty and typed values remain here; an empty value's payload is null, which stores NULL.
        var typed = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var field in index.DataFields)
        {
            if (kept.TryGetValue(field.Name, out var supplied))
            {
                typed.Add(field.Name, supplied.Decoded.Value);
            }
        }

        return ValidationOutcome.Success(new ReadOnlyDictionary<string, object?>(typed));
    }

    private static FieldResolution[] ResolveAll(FormIndex index, IReadOnlyList<KeyValuePair<string, JsonInput>> values)
    {
        var resolutions = new FieldResolution[values.Count];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < values.Count; i++)
        {
            var name = values[i].Key
                ?? throw new ArgumentException("A values entry has no field name.", nameof(values));
            var resolution = index.Resolve(name);

            // Stored names are canonical for fields and system names, so an ordinal set catches case variants.
            if (!seen.Add(resolution.StoredName))
            {
                throw new ArgumentException(DuplicateNameMessage, nameof(values));
            }

            resolutions[i] = resolution;
        }

        return resolutions;
    }

    private static IReadOnlyList<string> CheckField(
        FormIndex index,
        FieldDef field,
        SuppliedValue? supplied,
        RecordDto? stored)
    {
        var messages = new List<string>();

        if (field.Validation.Required && IsEffectivelyEmpty(field, supplied, stored))
        {
            messages.Add(ValidationMessages.Required(field, index.PageOf(field)));
            return messages.AsReadOnly();
        }

        if (supplied is not { } value || value.Decoded.Status == DecodeStatus.Empty)
        {
            return messages.AsReadOnly();
        }

        var decoded = value.Decoded;
        if (decoded.Status == DecodeStatus.NotAnOption)
        {
            messages.Add(ValidationMessages.InvalidDropdownValue);
            return messages.AsReadOnly();
        }

        if (!decoded.HasValue)
        {
            messages.Add(ValidationMessages.TypeMessage(field));
            return messages.AsReadOnly();
        }

        var typed = decoded.Value;
        if (ExceedsMaxLength(field, typed))
        {
            messages.Add(ValidationMessages.MaxLength(field));
        }

        if (!IsInRange(field, typed))
        {
            messages.Add(ValidationMessages.Range(field));
        }

        if (PatternFailure(field, typed, value.Input) is { } patternMessage)
        {
            messages.Add(patternMessage);
        }

        if (!IsAmongOptions(field, typed))
        {
            messages.Add(ValidationMessages.InvalidDropdownValue);
        }

        return messages.AsReadOnly();
    }

    // POST: an absent or dropped value is stored as NULL. PUT: it keeps the stored value, and the legacy gate's
    // IsNullOrEmpty applies to that value; read-only fields are not exempt, as they are not in legacy.
    private static bool IsEffectivelyEmpty(FieldDef field, SuppliedValue? supplied, RecordDto? stored)
    {
        if (supplied is { } value)
        {
            return value.Decoded.Status == DecodeStatus.Empty;
        }

        if (stored is null)
        {
            return true;
        }

        return StoredValueOf(stored, field.Name) switch
        {
            null => true,
            string { Length: 0 } => field.FieldType
                is FieldType.Text or FieldType.Multiline or FieldType.LegalValues or FieldType.Date,
            _ => false,
        };
    }

    // A record from the store is keyed in stored casing; the case-insensitive pass covers any other source. A field
    // the stored record lacks has no value.
    private static object? StoredValueOf(RecordDto stored, string name)
    {
        if (stored.Values.TryGetValue(name, out var value))
        {
            return value;
        }

        foreach (var pair in stored.Values)
        {
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Value;
            }
        }

        return null;
    }

    // String.Length counts UTF-16 code units, the unit of an nchar or nvarchar capacity.
    private static bool ExceedsMaxLength(FieldDef field, object typed) =>
        field.FieldType is FieldType.Text or FieldType.Multiline or FieldType.LegalValues
        && field.Validation.MaxLength is int maxLength
        && typed is string text
        && text.Length > maxLength;

    private static bool IsInRange(FieldDef field, object typed) => field.FieldType switch
    {
        FieldType.Number when typed is double number => IsInNumberRange(field.Validation, number),
        FieldType.Date when typed is DateTime date => IsInDateRange(field.Validation, date),
        _ => true,
    };

    // Legacy checks a number range only when both bounds are set, and both bounds are inclusive. The bounds are
    // read with FieldValueCodec.TryWidenToDouble, the conversion ValidationMessages.FormatBound displays them with,
    // rather than also parsing a string bound: a bound this check used would otherwise appear empty in the
    // message. The builder always supplies a boxed double, so only a hand-built definition sees the difference.
    private static bool IsInNumberRange(FieldValidation validation, double number)
    {
        if (!TryReadNumberBound(validation.Lower, out var lower) || !TryReadNumberBound(validation.Upper, out var upper))
        {
            return true;
        }

        return !(number < lower || number > upper);
    }

    private static bool TryReadNumberBound(object? bound, out double number) =>
        FieldValueCodec.TryWidenToDouble(bound, out number) && double.IsFinite(number);

    // Skip the date range check only when both bounds are null. Otherwise compare inclusively, using
    // DateTime.MinValue for a null or unreadable bound as legacy DateField.IsInRange does for an unset bound.
    // An explicit 0001-01-01 is checked; a lower-only bound rejects every valid input date, preserving a legacy defect.
    private static bool IsInDateRange(FieldValidation validation, DateTime date)
    {
        if (validation.Lower is null && validation.Upper is null)
        {
            return true;
        }

        return ReadDateBound(validation.Lower) <= date && date <= ReadDateBound(validation.Upper);
    }

    // The definition carries a YYYY-MM-DD string; the date part alone counts, as in the range message.
    private static DateTime ReadDateBound(object? bound) => bound switch
    {
        DateTime value => value.Date,
        string text when FieldValueCodec.TryParseIsoDate(text, out var parsed) => parsed,
        _ => DateTime.MinValue,
    };

    // Returns the message of a failed pattern check, or null when the value fits or no rule applies.
    private static string? PatternFailure(FieldDef field, object typed, JsonInput input)
    {
        var pattern = field.Validation.Pattern;
        if (pattern is null)
        {
            return null;
        }

        var fits = FormDefinitionBuilder.ClassifyPattern(field.FieldType, pattern) switch
        {
            PatternKind.NumberDigits when typed is double number => FitsDigitPattern(pattern, number),

            // The typed text of a number never reaches the server, so the limit applies to the raw JSON token: a
            // shorter JSON form of a longer typed number passes here, a recorded deviation from legacy.
            PatternKind.NumberNoneLimit => input.RawText is not { Length: > NoneMaskTextLimit },
            PatternKind.TextDigits when typed is string text => FitsTextDigitPattern(pattern, text),

            // A date's pattern only fixes its display; the type check already admits exactly the real dates.
            _ => true,
        };

        if (fits)
        {
            return null;
        }

        return field.FieldType == FieldType.Number
            ? ValidationMessages.MaxNoneMaskDigitsExceeded
            : ValidationMessages.Pattern(field);
    }

    // The canonical decimal's integer digits (a lone 0 before the point counts as one) may not exceed the '#'
    // count before the pattern's point, nor its fraction digits the count after it.
    private static bool FitsDigitPattern(string pattern, double number)
    {
        var point = pattern.IndexOf('.');
        var integerSlots = CountDigitSlots(point < 0 ? pattern : pattern[..point]);
        var fractionSlots = point < 0 ? 0 : CountDigitSlots(pattern[(point + 1)..]);

        var canonical = FieldValueCodec.CanonicalDecimal(Math.Abs(number)).TrimStart('-');
        var dot = canonical.IndexOf('.');
        var integerDigits = Math.Max(1, dot < 0 ? canonical.Length : dot);
        var fractionDigits = dot < 0 ? 0 : canonical.Length - dot - 1;

        return integerDigits <= integerSlots && fractionDigits <= fractionSlots;
    }

    private static int CountDigitSlots(string part) => part.Count(slot => slot == '#');

    // Same length, an ASCII digit at every '#' and the identical character elsewhere. char.IsDigit is not used
    // because it admits non-ASCII digits that the client's mirror rejects.
    private static bool FitsTextDigitPattern(string pattern, string text)
    {
        if (text.Length != pattern.Length)
        {
            return false;
        }

        for (var i = 0; i < pattern.Length; i++)
        {
            var fits = pattern[i] == '#' ? char.IsAsciiDigit(text[i]) : text[i] == pattern[i];
            if (!fits)
            {
                return false;
            }
        }

        return true;
    }

    // Option values are 0-based indexes, compared numerically; legal values must equal a choice exactly, with no
    // trimming, case folding or legacy prefix match. A field without an option list admits no value.
    private static bool IsAmongOptions(FieldDef field, object typed) => field.FieldType switch
    {
        FieldType.Option when typed is short index => field.Options?.Any(
            option => FieldValueCodec.TryWidenToDouble(option.Value, out var choice) && choice == index) ?? false,
        FieldType.LegalValues when typed is string text => field.Options?.Any(
            option => option.Value is string choice && string.Equals(choice, text, StringComparison.Ordinal)) ?? false,
        _ => true,
    };

    private readonly record struct SuppliedValue(JsonInput Input, DecodeResult Decoded);
}
