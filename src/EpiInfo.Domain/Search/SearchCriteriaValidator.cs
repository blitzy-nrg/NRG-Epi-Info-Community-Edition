using System.Collections.ObjectModel;
using EpiInfo.Domain.Contracts;
using EpiInfo.Domain.Metadata;
using EpiInfo.Domain.Validation;

namespace EpiInfo.Domain.Search;

// The search side of the field-rule boundary. The API's request-shape check has already turned a malformed body
// into bad_request, so this validator receives a well-formed criteria list and decides the remaining 400 outcomes
// from the form definition alone, through FormIndex: it touches no database, configuration or log. Operand rules
// belong to SearchCriterionParser and are never restated here, so a criterion accepted here is one the store's
// SearchCriterionParser.ParseValidated call reads the same way. No message carries a submitted value; only an
// unknown_field key echoes the name as the caller supplied it.

/// <summary>
/// The result of <see cref="SearchCriteriaValidator.Validate"/>: either the accepted criteria, renamed to stored
/// field names, or a failure code with the keys and messages the API writes into the problem body.
/// </summary>
/// <remarks>
/// The outcome is list-shaped rather than a <see cref="ValidationOutcome"/>, because a search passes an ordered list
/// of criteria to <c>IDataStore.SearchAsync</c>, not a dictionary of typed values. The factories copy the supplied
/// criteria and error lists into new arrays, rejecting null elements, and expose the copies through read-only
/// wrappers. Later changes to the supplied outer lists do not affect the outcome.
/// The copy is shallow: each <see cref="FieldErrors"/> keeps its original <see cref="FieldErrors.Messages"/> list.
/// To keep the messages fixed, pass a list that nothing else changes.
/// </remarks>
/// <param name="Code">
/// Null on success; otherwise <see cref="OutcomeCodes.UnknownField"/>, <see cref="OutcomeCodes.UnsupportedField"/>
/// or <see cref="OutcomeCodes.InvalidCriteria"/>.
/// </param>
/// <param name="Errors">
/// The failing keys in report order, which is the order of their first occurrence in the criteria list, or the
/// single key <c>criteria</c> for an empty list. Empty on success.
/// </param>
/// <param name="Criteria">
/// On success, one criterion per supplied criterion in supplied order, named by the field's stored
/// <c>metaFields.Name</c> and carrying the raw value unchanged. Empty on failure.
/// </param>
public sealed record SearchCriteriaOutcome(
    string? Code,
    IReadOnlyList<FieldErrors> Errors,
    IReadOnlyList<SearchCriterion> Criteria)
{
    private static readonly IReadOnlyList<FieldErrors> NoErrors = Array.AsReadOnly(Array.Empty<FieldErrors>());

    private static readonly IReadOnlyList<SearchCriterion> NoCriteria =
        Array.AsReadOnly(Array.Empty<SearchCriterion>());

    /// <summary>True when no failure code is set, so <see cref="Criteria"/> may be passed to the store.</summary>
    public bool IsValid => Code is null;

    /// <summary>A successful outcome carrying the accepted criteria and no errors.</summary>
    /// <param name="criteria">The accepted criteria, named by stored field name, in supplied order.</param>
    /// <returns>An outcome whose <see cref="Code"/> is null and whose <see cref="Errors"/> is empty.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="criteria"/> is null.</exception>
    /// <exception cref="ArgumentException">An element of <paramref name="criteria"/> is null.</exception>
    public static SearchCriteriaOutcome Success(IReadOnlyList<SearchCriterion> criteria)
    {
        ArgumentNullException.ThrowIfNull(criteria);
        return new SearchCriteriaOutcome(null, NoErrors, CopyOf(criteria, nameof(criteria)));
    }

    /// <summary>A failed outcome with the given code and errors, in the order given, and no criteria.</summary>
    /// <param name="code">
    /// <see cref="OutcomeCodes.UnknownField"/>, <see cref="OutcomeCodes.UnsupportedField"/> or
    /// <see cref="OutcomeCodes.InvalidCriteria"/>.
    /// </param>
    /// <param name="errors">The failing keys in report order; every search failure names at least one key.</param>
    /// <returns>An outcome whose <see cref="Criteria"/> is empty.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="code"/> or <paramref name="errors"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="code"/> is empty or white space, <paramref name="errors"/> is empty, or an element of
    /// <paramref name="errors"/> is null.
    /// </exception>
    public static SearchCriteriaOutcome Failure(string code, IReadOnlyList<FieldErrors> errors)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        ArgumentNullException.ThrowIfNull(errors);
        if (errors.Count == 0)
        {
            throw new ArgumentException("A failed search outcome names at least one key.", nameof(errors));
        }

        return new SearchCriteriaOutcome(code, CopyOf(errors, nameof(errors)), NoCriteria);
    }

    private static ReadOnlyCollection<T> CopyOf<T>(IReadOnlyList<T> items, string parameterName)
        where T : class
    {
        var copy = new T[items.Count];
        for (var i = 0; i < copy.Length; i++)
        {
            copy[i] = items[i] ?? throw new ArgumentException("The list holds a null element.", parameterName);
        }

        return Array.AsReadOnly(copy);
    }
}

/// <summary>
/// Checks the criteria of <c>POST /api/forms/{viewId}/records/search</c> against a form definition and renames each
/// criterion to its field's stored name.
/// </summary>
/// <remarks>
/// <para>The first of these outcomes that applies is returned, with all of its keys; later ones are not evaluated:</para>
/// <list type="number">
/// <item><description>
/// <see cref="OutcomeCodes.UnknownField"/>: every name that is neither a field of the form nor a system name, keyed
/// by the name exactly as supplied, with the message <see cref="ValidationMessages.UnknownField"/>.
/// </description></item>
/// <item><description>
/// <see cref="OutcomeCodes.UnsupportedField"/>: every name of a label, group or unsupported field, of fields that
/// share a name ignoring case, or of a system column (<c>UniqueKey</c>, <c>RecStatus</c>, <c>GlobalRecordId</c>,
/// <c>FKEY</c>), keyed by its stored name, with the message <see cref="ValidationMessages.UnsupportedFieldHere"/>.
/// </description></item>
/// <item><description>
/// <see cref="OutcomeCodes.InvalidCriteria"/>: an empty list, under the single key <c>criteria</c> with
/// <see cref="ValidationMessages.CriteriaRequired"/>; otherwise every field named more than once ignoring case,
/// with <see cref="ValidationMessages.CriteriaDuplicate"/> first, and every field with a value that
/// <see cref="SearchCriterionParser.Parse"/> rejects, with that parser's message, each keyed by the stored name.
/// </description></item>
/// </list>
/// <para>
/// Within an outcome, keys are distinct and in the order of their first occurrence in the list, and each key lists
/// each of its messages once. Names are matched only by <see cref="FormIndex.Resolve"/>, ignoring case and without
/// trimming.
/// </para>
/// <para>
/// Legacy <c>FindRecordDialog</c> and <c>CollectedDataProvider.GetSearchRecords</c> are the behaviour reference for
/// what a criterion means, with three differences decided here: a search with no criteria is rejected rather than
/// run; one value per field is one operand, because legacy's split of a value on <c>" or "</c> into an OR group is
/// not carried, so a field named twice is rejected instead of combined; and every failing field is reported, where
/// legacy stopped at the first operand it could not parse. Legacy also offered <c>RecStatus</c> and
/// <c>GlobalRecordId</c> as search fields; system columns are rejected here, so a caller can never search on them.
/// </para>
/// <para>The class holds no state, so it may be called from any number of threads at once.</para>
/// </remarks>
public static class SearchCriteriaValidator
{
    /// <summary>The <c>errors</c> key of a search-level criteria error, such as an empty criteria list.</summary>
    public const string CriteriaKey = "criteria";

    private static readonly IReadOnlyList<string> UnknownFieldMessages =
        Array.AsReadOnly(new[] { ValidationMessages.UnknownField });

    private static readonly IReadOnlyList<string> UnsupportedFieldMessages =
        Array.AsReadOnly(new[] { ValidationMessages.UnsupportedFieldHere });

    private static readonly IReadOnlyList<string> CriteriaRequiredMessages =
        Array.AsReadOnly(new[] { ValidationMessages.CriteriaRequired });

    /// <summary>Validates a search's criteria and, when they pass, returns them under stored field names.</summary>
    /// <param name="index">The index over the form's definition.</param>
    /// <param name="criteria">
    /// The request's criteria in supplied order, each field name as the caller sent it and each value the raw
    /// criterion text, operator prefix included. The parser trims the value as in legacy
    /// <c>FindRecordDialog.SetFieldData</c>, so null, <c>""</c> and whitespace-only values are empty.
    /// </param>
    /// <returns>
    /// Success with one <see cref="SearchCriterion"/> per supplied criterion, in supplied order, whose field is the
    /// stored <c>metaFields.Name</c> and whose value is the supplied value unchanged (null stays null and <c>""</c>
    /// stays <c>""</c>, because the store parses the raw text again); or the first failing outcome.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="index"/> or <paramref name="criteria"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// An element of <paramref name="criteria"/> is null or has a null field name.
    /// </exception>
    public static SearchCriteriaOutcome Validate(FormIndex index, IReadOnlyList<SearchCriterion> criteria)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(criteria);

        var resolutions = ResolveAll(index, criteria);

        var unknown = SingleMessageKeys(
            criteria,
            resolutions,
            static (criterion, resolution) => resolution.Class == FieldClass.Unknown ? criterion.Field : null,
            UnknownFieldMessages);
        if (unknown.Count > 0)
        {
            return SearchCriteriaOutcome.Failure(OutcomeCodes.UnknownField, unknown);
        }

        var unsupported = SingleMessageKeys(
            criteria,
            resolutions,
            static (_, resolution) =>
                resolution.Class is FieldClass.NonData or FieldClass.System ? resolution.StoredName : null,
            UnsupportedFieldMessages);
        if (unsupported.Count > 0)
        {
            return SearchCriteriaOutcome.Failure(OutcomeCodes.UnsupportedField, unsupported);
        }

        if (criteria.Count == 0)
        {
            return SearchCriteriaOutcome.Failure(
                OutcomeCodes.InvalidCriteria,
                [new FieldErrors(CriteriaKey, CriteriaRequiredMessages)]);
        }

        var invalid = InvalidCriteriaKeys(criteria, resolutions);
        if (invalid.Count > 0)
        {
            return SearchCriteriaOutcome.Failure(OutcomeCodes.InvalidCriteria, invalid);
        }

        var accepted = new SearchCriterion[criteria.Count];
        for (var i = 0; i < accepted.Length; i++)
        {
            accepted[i] = new SearchCriterion(resolutions[i].StoredName, criteria[i].Value);
        }

        return SearchCriteriaOutcome.Success(accepted);
    }

    // Resolves every name once, in supplied order, so each later category reads the same resolution.
    private static FieldResolution[] ResolveAll(FormIndex index, IReadOnlyList<SearchCriterion> criteria)
    {
        var resolutions = new FieldResolution[criteria.Count];
        for (var i = 0; i < resolutions.Length; i++)
        {
            var criterion = criteria[i]
                ?? throw new ArgumentException("A search criterion is null.", nameof(criteria));

            // The contract types Field as non-null; a caller that bypasses nullable analysis still gets a clear error.
            if (criterion.Field is null)
            {
                throw new ArgumentException("A search criterion has no field name.", nameof(criteria));
            }

            resolutions[i] = index.Resolve(criterion.Field);
        }

        return resolutions;
    }

    // One entry per distinct key that keyOf yields, in first-occurrence order, each with the same single message.
    private static List<FieldErrors> SingleMessageKeys(
        IReadOnlyList<SearchCriterion> criteria,
        FieldResolution[] resolutions,
        Func<SearchCriterion, FieldResolution, string?> keyOf,
        IReadOnlyList<string> messages)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var entries = new List<FieldErrors>();
        for (var i = 0; i < resolutions.Length; i++)
        {
            var key = keyOf(criteria[i], resolutions[i]);
            if (key is not null && seen.Add(key))
            {
                entries.Add(new FieldErrors(key, messages));
            }
        }

        return entries;
    }

    // Reached only when every criterion names a data field. Stored names are canonical, so grouping them ordinally
    // groups the occurrences of one field however the caller cased them.
    private static List<FieldErrors> InvalidCriteriaKeys(
        IReadOnlyList<SearchCriterion> criteria,
        FieldResolution[] resolutions)
    {
        var occurrencesByName = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var namesInOrder = new List<string>();
        for (var i = 0; i < resolutions.Length; i++)
        {
            var storedName = resolutions[i].StoredName;
            if (!occurrencesByName.TryGetValue(storedName, out var occurrences))
            {
                occurrences = [];
                occurrencesByName.Add(storedName, occurrences);
                namesInOrder.Add(storedName);
            }

            occurrences.Add(i);
        }

        var entries = new List<FieldErrors>();
        foreach (var storedName in namesInOrder)
        {
            var occurrences = occurrencesByName[storedName];
            var field = resolutions[occurrences[0]].Field
                ?? throw new InvalidOperationException("A data field resolved without its definition.");

            var messages = new List<string>();
            if (occurrences.Count > 1)
            {
                messages.Add(ValidationMessages.CriteriaDuplicate);
            }

            foreach (var occurrence in occurrences)
            {
                var parse = SearchCriterionParser.Parse(field.FieldType, criteria[occurrence].Value);
                if (!parse.IsSuccess && !messages.Contains(parse.Error, StringComparer.Ordinal))
                {
                    messages.Add(parse.Error);
                }
            }

            if (messages.Count > 0)
            {
                entries.Add(new FieldErrors(storedName, messages.AsReadOnly()));
            }
        }

        return entries;
    }
}
