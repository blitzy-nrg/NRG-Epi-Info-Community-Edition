using System.Collections.ObjectModel;
using EpiInfo.Domain.Contracts;

namespace EpiInfo.Domain.Metadata;

// Field names reach the API as untrusted text in values keys, criteria and fieldName. This index is the one
// place such a name is matched to metaFields.Name: ignoring case, ordinally, so no culture ever decides a
// match. Responses carry the stored casing it returns; an unknown name is handed back exactly as supplied so
// that an unknown_field key echoes the caller's text.

/// <summary>What a supplied field name refers to, as decided by <see cref="FormIndex.Resolve"/>.</summary>
public enum FieldClass
{
    /// <summary>A field of the definition whose type has a page-table column and a value in <c>values</c>.</summary>
    Data,

    /// <summary>
    /// A label, group or unsupported field, a field named like a save-stamp column, a stored blank name, or
    /// a name that two or more definition fields share ignoring case; the name has no addressable value.
    /// </summary>
    NonData,

    /// <summary>
    /// One of <see cref="FormIndex.SystemNames"/>. Save and field-event requests ignore these keys in
    /// <c>values</c>. A system name in a search criterion's <c>field</c> or a field event's <c>fieldName</c>
    /// is rejected as <c>unsupported_field</c>.
    /// </summary>
    System,

    /// <summary>Neither a field of the definition nor a system name.</summary>
    Unknown,
}

/// <summary>The outcome of resolving one supplied field name against a form definition.</summary>
/// <param name="Class">What the name refers to.</param>
/// <param name="StoredName">
/// The definition's stored casing of the field for <see cref="FieldClass.Data"/> and
/// <see cref="FieldClass.NonData"/>; the canonical spelling from <see cref="FormIndex.SystemNames"/> for
/// <see cref="FieldClass.System"/>; the supplied text, unchanged, for <see cref="FieldClass.Unknown"/>.
/// </param>
/// <param name="Field">The resolved field; non-null exactly for <see cref="FieldClass.Data"/> and <see cref="FieldClass.NonData"/>.</param>
/// <param name="Page">The page that holds <paramref name="Field"/>; non-null exactly when <paramref name="Field"/> is.</param>
public sealed record FieldResolution(FieldClass Class, string StoredName, FieldDef? Field, PageDef? Page);

/// <summary>
/// Resolves and classifies field names over one <see cref="FormDefinition"/>, ignoring case, for the record
/// validator, the search-criteria validator and the field-event service.
/// </summary>
/// <remarks>
/// <para>
/// The index is built once in the constructor and never changes afterwards, so one instance may be read from
/// any number of threads at once.
/// </para>
/// <para>
/// Pages and fields are walked in the order the definition gives them, which is page position, then tab
/// index. When fields share a name ignoring case, it resolves as non-data with the first row for diagnostics,
/// not to any row's value. A blank name resolves as non-data only when it exactly matches a stored blank name.
/// A system name always resolves as system, even when a definition row has that name. A save-stamp name
/// resolves as non-data when a definition row has that name and as unknown otherwise. The builder uses these
/// same rules to keep affected rows visible without publishing them as data fields.
/// </para>
/// </remarks>
public sealed class FormIndex
{
    private static readonly string[] SystemNameList = ["UniqueKey", "RecStatus", "GlobalRecordId", "FKEY"];

    // Holds the canonical spellings above; HashSet.TryGetValue returns the stored spelling for any casing.
    private static readonly HashSet<string> SystemNameSet = new(SystemNameList, StringComparer.OrdinalIgnoreCase);

    private static readonly string[] SaveStampNameList = ["FirstSaveLogonName", "FirstSaveTime", "LastSaveLogonName", "LastSaveTime"];

    private static readonly HashSet<string> SaveStampNameSet = new(SaveStampNameList, StringComparer.OrdinalIgnoreCase);

    // One immutable resolution per reachable field name, built once, so Resolve allocates nothing for a field.
    private readonly Dictionary<string, FieldResolution> byName;

    // The page that holds each field of the definition, keyed by record equality, for PageOf.
    private readonly Dictionary<FieldDef, PageDef> holders;

    /// <summary>Builds the index over <paramref name="definition"/>.</summary>
    /// <param name="definition">The form definition whose pages and fields are indexed.</param>
    /// <exception cref="ArgumentNullException"><paramref name="definition"/> is null.</exception>
    public FormIndex(FormDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        Definition = definition;

        byName = new Dictionary<string, FieldResolution>(StringComparer.OrdinalIgnoreCase);
        holders = new Dictionary<FieldDef, PageDef>();
        var dataFields = new List<FieldDef>();
        var names = new FieldNames(definition.Pages.SelectMany(page => page.Fields).Select(field => field.Name));

        foreach (var page in definition.Pages)
        {
            foreach (var field in page.Fields)
            {
                holders.TryAdd(field, page);

                var problem = names.GetProblem(field.Name, out var resolvesToField);
                if (!resolvesToField || byName.ContainsKey(field.Name))
                {
                    continue;
                }

                var isData = problem is null && FieldTypeMapper.IsDataType(field.FieldType);
                var resolution = new FieldResolution(isData ? FieldClass.Data : FieldClass.NonData, field.Name, field, page);
                byName.Add(field.Name, resolution);
                if (isData)
                {
                    dataFields.Add(field);
                }
            }
        }

        DataFields = dataFields.AsReadOnly();
    }

    /// <summary>
    /// The system column names a caller can never supply: <c>UniqueKey</c>, <c>RecStatus</c>,
    /// <c>GlobalRecordId</c> and <c>FKEY</c>, in their canonical spelling.
    /// </summary>
    public static IReadOnlyList<string> SystemNames { get; } = Array.AsReadOnly(SystemNameList);

    /// <summary>The form definition this index was built over.</summary>
    public FormDefinition Definition { get; }

    /// <summary>
    /// The data fields of the definition (those for which <see cref="FieldTypeMapper.IsDataType"/> is true), in
    /// page position, then tab index, order.
    /// </summary>
    /// <remarks>
    /// Exactly the addressable data fields are listed, so every entry's <see cref="FieldDef.Name"/> resolves
    /// back to that entry and no stored name appears twice. Stored blank names, case-insensitive collisions and
    /// fields with save-stamp names resolve as non-data and are left out, as are fields shadowed by system names.
    /// </remarks>
    public IReadOnlyList<FieldDef> DataFields { get; }

    /// <summary>Resolves a supplied field name, ignoring case and without trimming.</summary>
    /// <param name="suppliedName">The name as the caller sent it.</param>
    /// <returns>
    /// <see cref="FieldClass.System"/> with the canonical spelling when the name is a system name, whatever the
    /// definition holds; otherwise <see cref="FieldClass.Data"/> or <see cref="FieldClass.NonData"/> with the
    /// stored name, field and page when it names a field of the definition. An ambiguous name resolves to
    /// <see cref="FieldClass.NonData"/> with those details from the first matching row. Empty or white-space text
    /// resolves as <see cref="FieldClass.NonData"/> only when it exactly matches a stored name. Any unmatched name
    /// returns <see cref="FieldClass.Unknown"/> with <paramref name="suppliedName"/> unchanged.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="suppliedName"/> is null.</exception>
    public FieldResolution Resolve(string suppliedName)
    {
        ArgumentNullException.ThrowIfNull(suppliedName);

        if (SystemNameSet.TryGetValue(suppliedName, out var systemName))
        {
            return new FieldResolution(FieldClass.System, systemName, null, null);
        }

        if (byName.TryGetValue(suppliedName, out var resolution))
        {
            return resolution;
        }

        return new FieldResolution(FieldClass.Unknown, suppliedName, null, null);
    }

    /// <summary>Returns whether a name, matched ignoring case, names a read-only field of the definition.</summary>
    /// <param name="storedName">The field name; its casing does not matter.</param>
    /// <returns>
    /// The field's <see cref="FieldValidation.ReadOnly"/> when the name resolves to a field of the definition;
    /// false for a system or unknown name.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="storedName"/> is null.</exception>
    public bool IsReadOnly(string storedName) => Resolve(storedName).Field?.Validation.ReadOnly ?? false;

    /// <summary>Returns the page that holds <paramref name="field"/>, the page whose id is its <see cref="FieldDef.PageId"/>.</summary>
    /// <param name="field">A field of the definition.</param>
    /// <returns>The holding page, whose <see cref="PageDef.Name"/> the required-field message names.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="field"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="field"/> is not a field of the definition, or the page that holds it has another id.
    /// </exception>
    public PageDef PageOf(FieldDef field)
    {
        ArgumentNullException.ThrowIfNull(field);

        if (holders.TryGetValue(field, out var page) && page.PageId == field.PageId)
        {
            return page;
        }

        throw new ArgumentException("The field is not a field of this form definition.", nameof(field));
    }

    // Inventory every field name before classifying any row. Even a non-data row can make a name ambiguous.
    internal sealed class FieldNames(IEnumerable<string> names)
    {
        private readonly ILookup<string, string> byName = names.ToLookup(name => name, StringComparer.OrdinalIgnoreCase);

        // Returns why the name cannot address a data field, or null if the name is usable. Ambiguous names,
        // explicitly stored blank names and save-stamp names still resolve to their definition row; system
        // names do not.
        internal string? GetProblem(string name, out bool resolvesToField)
        {
            resolvesToField = false;
            if (string.IsNullOrWhiteSpace(name))
            {
                resolvesToField = name is not null;
                return "has a blank name and cannot be addressed";
            }

            if (SystemNameSet.TryGetValue(name, out var systemName))
            {
                return $"is shadowed by system name '{systemName}'";
            }

            resolvesToField = true;
            if (SaveStampNameSet.TryGetValue(name, out var saveStampName))
            {
                return $"is reserved as save-stamp name '{saveStampName}'";
            }

            var group = byName[name];
            if (!group.Skip(1).Any())
            {
                return null;
            }

            var others = new List<string>();
            var skippedOwnSpelling = false;
            foreach (var spelling in group)
            {
                // Skip exactly one occurrence of this spelling; a second row may have the same spelling.
                if (!skippedOwnSpelling && spelling == name)
                {
                    skippedOwnSpelling = true;
                    continue;
                }

                others.Add($"'{spelling}'");
            }

            return others.Count == 1
                ? $"shares its name, ignoring case, with field {others[0]}"
                : $"shares its name, ignoring case, with fields {string.Join(", ", others)}";
        }
    }
}
