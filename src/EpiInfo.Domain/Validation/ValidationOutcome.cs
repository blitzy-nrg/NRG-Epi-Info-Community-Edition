using System.Collections.ObjectModel;

namespace EpiInfo.Domain.Validation;

/// <summary>
/// The problem <c>code</c> values a Domain validator reports; the API writes them unchanged as the
/// <c>code</c> member of a 400 problem body. <c>bad_request</c> is not listed because the API's
/// request-shape layer decides it before any validator runs.
/// </summary>
public static class OutcomeCodes
{
    /// <summary>A name in <c>values</c>, <c>criteria[].field</c> or <c>fieldName</c> that is not a field of the form.</summary>
    public const string UnknownField = "unknown_field";

    /// <summary>A criterion or <c>fieldName</c> naming a <c>label</c>, <c>group</c>, <c>unsupported</c> or system field.</summary>
    public const string UnsupportedField = "unsupported_field";

    /// <summary>A POST whose kept values are all empty; the problem body carries no <c>errors</c> member.</summary>
    public const string EmptyRecord = "empty_record";

    /// <summary>A save with a required field empty, or a value failing its type, length, range, pattern or option check.</summary>
    public const string ValidationFailed = "validation_failed";

    /// <summary>An empty criteria list, a field named twice, or an operand that does not parse.</summary>
    public const string InvalidCriteria = "invalid_criteria";
}

/// <summary>
/// The messages reported for one key of a 400 problem body's <c>errors</c> map.
/// </summary>
/// <param name="Key">
/// The field's stored <c>metaFields.Name</c>; for <see cref="OutcomeCodes.UnknownField"/> the name
/// exactly as the caller supplied it; <c>criteria</c> for a search-level criteria error.
/// </param>
/// <param name="Messages">One or more message texts, in the order the checks ran.</param>
public sealed record FieldErrors(string Key, IReadOnlyList<string> Messages);

/// <summary>
/// The result of a Domain validator: either success with the typed values to store, or a failure
/// code with the keys and messages the API writes into the problem body.
/// </summary>
/// <param name="Code">
/// Null on success; otherwise one of the <see cref="OutcomeCodes"/> values.
/// </param>
/// <param name="Errors">
/// The failing keys in report order. This is a list, not a map, because the API writes
/// <c>errors</c> in this order: page position, then <c>tabIndex</c>, for
/// <see cref="OutcomeCodes.ValidationFailed"/>. Empty on success and for
/// <see cref="OutcomeCodes.EmptyRecord"/>, whose problem body has no <c>errors</c> member.
/// </param>
/// <param name="Values">
/// Keyed by stored <c>metaFields.Name</c>, holding only the data fields the save keeps. Each value
/// is null or the CLR type of its column family (<see cref="string"/>, <see cref="double"/>,
/// <see cref="bool"/>, <see cref="short"/> or <see cref="DateTime"/>), so it can be passed to
/// <c>IDataStore.CreateRecordAsync</c> or <c>IDataStore.UpdateRecordAsync</c> as it stands.
/// Empty on failure.
/// </param>
public sealed record ValidationOutcome(
    string? Code,
    IReadOnlyList<FieldErrors> Errors,
    IReadOnlyDictionary<string, object?> Values)
{
    private static readonly IReadOnlyDictionary<string, object?> NoValues =
        new ReadOnlyDictionary<string, object?>(new Dictionary<string, object?>(StringComparer.Ordinal));

    /// <summary>True when no failure code is set.</summary>
    public bool IsValid => Code is null;

    /// <summary>A successful outcome carrying the typed values to store, with no errors.</summary>
    /// <param name="values">The kept data-field values, keyed by stored field name.</param>
    public static ValidationOutcome Success(IReadOnlyDictionary<string, object?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        return new ValidationOutcome(null, Array.Empty<FieldErrors>(), values);
    }

    /// <summary>A failed outcome with the given code and errors, in the order given, and no values.</summary>
    /// <param name="code">One of the <see cref="OutcomeCodes"/> values.</param>
    /// <param name="errors">The failing keys in report order; empty for <see cref="OutcomeCodes.EmptyRecord"/>.</param>
    public static ValidationOutcome Failure(string code, IReadOnlyList<FieldErrors> errors)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        ArgumentNullException.ThrowIfNull(errors);
        return new ValidationOutcome(code, errors, NoValues);
    }
}
