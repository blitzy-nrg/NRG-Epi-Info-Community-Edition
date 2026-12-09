using System.Collections.ObjectModel;
using System.Globalization;
using EpiInfo.Domain.Contracts;
using EpiInfo.Domain.Values;

namespace EpiInfo.Domain.Metadata;

// The one production constructor of FormDefinition. It types every row through FieldTypeMapper and never
// re-derives a type, so the definition, the validator and the store agree on what each field is. It names no
// form or field: every rule reads the metadata it is given. The notes it returns are what the run records in
// docs/parity-notes.md; they name forms, fields, tables, bounds and patterns, never a record value.
//
// Everything here is static, pure and culture-invariant, and every list it returns is a fresh read-only
// wrapper, so a definition can be cached and shared across requests and threads.

/// <summary>
/// One finding about a form's metadata, recorded under a heading of <c>docs/parity-notes.md</c>.
/// </summary>
/// <param name="Section">
/// The heading the finding belongs under: <see cref="SeededSchema"/> or <see cref="FieldTypes"/>.
/// </param>
/// <param name="Form">The form name, <c>metaViews.Name</c>.</param>
/// <param name="Field">The field concerned, in stored casing, or null for a page or form finding.</param>
/// <param name="Message">A fixed sentence naming metadata objects; it never holds a record value.</param>
public sealed record MetadataNote(string Section, string Form, string? Field, string Message)
{
    /// <summary>The <c>docs/parity-notes.md</c> heading for schema and metadata findings.</summary>
    public const string SeededSchema = "Seeded schema";

    /// <summary>The <c>docs/parity-notes.md</c> heading for field-type and option-list findings.</summary>
    public const string FieldTypes = "Field types";
}

/// <summary>The outcome of <see cref="FormDefinitionBuilder.Build"/>.</summary>
/// <param name="Definition">
/// The form definition, with <see cref="FormDefinition.UnsupportedCheckCode"/> empty; the API fills it.
/// </param>
/// <param name="Notes">
/// The metadata findings in a fixed order: field findings in page, then field, order; then findings about
/// rows left out of the definition, by <c>FieldId</c>; then findings about the whole form.
/// </param>
public sealed record FormBuildResult(FormDefinition Definition, IReadOnlyList<MetadataNote> Notes);

/// <summary>
/// How a field's <c>metaFields.Pattern</c> is enforced, as <see cref="FormDefinitionBuilder.ClassifyPattern"/>
/// decides it.
/// </summary>
public enum PatternKind
{
    /// <summary>No pattern, or a field type that has no value to check.</summary>
    None,

    /// <summary>
    /// A number pattern of <c>#</c> characters with at most one <c>.</c> (for example <c>###.#</c>): the
    /// value's integer and fraction digit counts may not exceed the <c>#</c> counts before and after the point.
    /// </summary>
    NumberDigits,

    /// <summary>
    /// A number pattern that is exactly <c>None</c>: the typed text of the number is limited to 39 characters.
    /// </summary>
    NumberNoneLimit,

    /// <summary>
    /// A text pattern of <c>#</c> digit positions and literal characters (for example <c>###-###-####</c>):
    /// the value has the same length, a digit at every <c>#</c> and the identical literal elsewhere.
    /// </summary>
    TextDigits,

    /// <summary>
    /// A date pattern holding each of <c>MM</c>, <c>DD</c> and <c>YYYY</c> once: every real date can be written
    /// in it, so the date type check decides it. It also fixes how bounds are parsed and range messages formatted.
    /// </summary>
    DateParts,

    /// <summary>A pattern no rule can check on the JSON value; it is recorded as an unmet pattern check.</summary>
    Unenforced,
}

/// <summary>
/// Builds the <see cref="FormDefinition"/> of one form from the rows the store read, and classifies the field
/// patterns and date formats that validation and its messages apply.
/// </summary>
public static class FormDefinitionBuilder
{
    private const int GridColumnCount = 8;
    private const string IsoDateFormat = "yyyy-MM-dd";
    private const string NoneNumberPattern = "None";

    // The MaskedTextBox mask characters other than '#'. A text pattern that holds any of them is a mask this
    // application cannot judge on the stored text, so it is not treated as a digit pattern.
    private const string TextMaskCharacters = "09L?&CAa<>|\\";

    private static readonly FieldValidation NoValidation = new(false, false, null, null, null, null);

    /// <summary>Builds the form definition and the metadata notes of one form.</summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><description>
    /// Pages are ordered by <c>Position</c>, then <c>PageId</c>, and every page is kept, even an empty one.
    /// </description></item>
    /// <item><description>
    /// Each page holds every non-system row with its <c>PageId</c>, labels, groups and unsupported fields
    /// included, ordered by <c>TabIndex</c> (null last), then <c>FieldId</c>. Rows with blank, system or shared
    /// case-insensitive names remain on their pages but are not published as data fields.
    /// </description></item>
    /// <item><description>
    /// <see cref="FormDefinition.GridColumns"/> holds the first 8 data fields in that order.
    /// </description></item>
    /// <item><description>
    /// Data fields carry normalised validation: empty bounds and patterns become null, number bounds parse with
    /// the invariant culture, date bounds parse exactly with the field's pattern, and the maximum length is the
    /// effective length of the metadata and the physical column.
    /// </description></item>
    /// </list>
    /// </remarks>
    /// <param name="raw">The metadata rows of the form, with each field's physical column resolved.</param>
    /// <returns>The definition and the notes the run records.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="raw"/> or one of its lists is null.</exception>
    /// <exception cref="ArgumentException">
    /// A list holds a null entry, two pages share a <c>PageId</c>, or a row cannot be mapped by
    /// <see cref="FieldTypeMapper.Map"/>.
    /// </exception>
    public static FormBuildResult Build(RawFormMetadata raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        ArgumentNullException.ThrowIfNull(raw.View, nameof(raw));
        ArgumentNullException.ThrowIfNull(raw.Pages, nameof(raw));
        ArgumentNullException.ThrowIfNull(raw.Fields, nameof(raw));

        var view = raw.View;
        var notes = new NoteSink(view.Name);
        var pages = OrderPages(raw.Pages);
        var rowsByPage = pages.ToDictionary(page => page.PageId, _ => new List<MappedRow>());
        var leftOut = new List<(int FieldId, string Name, string Message)>();

        foreach (var field in raw.Fields)
        {
            if (field is null)
            {
                throw new ArgumentException("The field list holds a null entry.", nameof(raw));
            }

            var mapping = FieldTypeMapper.Map(field);
            if (mapping.IsSystem)
            {
                continue;
            }

            // A non-system field still needs a page to appear in the definition.
            if (field.PageId is not int pageId)
            {
                leftOut.Add((
                    field.FieldId,
                    field.Name,
                    $"Field {field.Name} of type {field.FieldTypeName} has no page; "
                    + "it is left out of the definition."));
            }
            else if (rowsByPage.TryGetValue(pageId, out var rows))
            {
                rows.Add(new MappedRow(field, mapping));
            }
            else
            {
                leftOut.Add((
                    field.FieldId,
                    field.Name,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Field {field.Name} names page {field.PageId}, which the form does not have; "
                        + $"it is left out of the definition.")));
            }
        }

        var pageDefs = new List<PageDef>(pages.Count);
        var gridColumns = new List<string>(GridColumnCount);
        var definitionRows = new List<MappedRow>();
        var fieldNames = new FormIndex.FieldNames(rowsByPage.Values.SelectMany(rows => rows).Select(row => row.Field.Name));
        var notedPageTables = new HashSet<int>();

        foreach (var page in pages)
        {
            var ordered = rowsByPage[page.PageId]
                .OrderBy(row => row.Field.TabIndex is null)
                .ThenBy(row => row.Field.TabIndex ?? 0m)
                .ThenBy(row => row.Field.FieldId)
                .ToArray();

            var fieldDefs = new FieldDef[ordered.Length];
            for (var i = 0; i < ordered.Length; i++)
            {
                var row = ordered[i];
                var problem = fieldNames.GetProblem(row.Field.Name, out _);
                string[] optionLabels = [];
                if (row.Mapping.Type == FieldType.Option)
                {
                    optionLabels = SplitOptionLabels(row.Field.List);
                    // The mapper keeps an option supported only when its resolved SQL type is compatible.
                    var (capacity, indexType) = ColumnFamilies.OptionCapacity(row.Field.Column.SqlTypeName!);
                    if (optionLabels.Length > capacity)
                    {
                        var rangeProblem = string.Create(
                            CultureInfo.InvariantCulture,
                            $"has {optionLabels.Length} options, more than can be stored as {indexType} indexes");
                        problem = problem is null ? rangeProblem : $"{problem} and {rangeProblem}";
                    }
                }

                var demoted = problem is not null && FieldTypeMapper.IsDataType(row.Mapping.Type);
                NoteColumnProblem(row, demoted, page.PageId, view.Name, notedPageTables, notes);
                if (problem is not null)
                {
                    if (demoted)
                    {
                        row = row with
                        {
                            Mapping = new FieldTypeMapping(false, FieldType.Unsupported, row.Field.FieldTypeName, false),
                        };
                    }

                    notes.SeededSchema(
                        row.Field.Name,
                        $"Field '{row.Field.Name}' {problem}." + (demoted ? " The field is unsupported." : ""));
                }

                fieldDefs[i] = BuildField(row, page.PageId, optionLabels, notes);

                if (gridColumns.Count < GridColumnCount && FieldTypeMapper.IsDataType(row.Mapping.Type))
                {
                    gridColumns.Add(row.Field.Name);
                }

                definitionRows.Add(row);
            }

            pageDefs.Add(new PageDef(page.PageId, page.Name, page.Position, Array.AsReadOnly(fieldDefs)));
        }

        foreach (var (_, name, message) in leftOut.OrderBy(entry => entry.FieldId))
        {
            notes.SeededSchema(name, message);
        }

        NoteColumnRuleTypes(definitionRows, notes);
        NoteTypeInventory(definitionRows, notes);

        var definition = new FormDefinition(
            view.ViewId,
            view.Name,
            Array.AsReadOnly(pageDefs.ToArray()),
            Array.AsReadOnly(gridColumns.ToArray()),
            ReadOnlyCollection<Diagnostic>.Empty);

        return new FormBuildResult(definition, notes.ToReadOnly());
    }

    /// <summary>Classifies how a field's pattern is enforced.</summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><description>
    /// A null or empty pattern, or a type with no value, gives <see cref="PatternKind.None"/>.
    /// </description></item>
    /// <item><description>
    /// <see cref="FieldType.Number"/>: exactly <c>None</c> gives <see cref="PatternKind.NumberNoneLimit"/>; one or
    /// more <c>#</c> with at most one <c>.</c> and nothing else gives <see cref="PatternKind.NumberDigits"/>.
    /// </description></item>
    /// <item><description>
    /// <see cref="FieldType.Text"/>: at least one <c>#</c> and none of the mask characters
    /// <c>0 9 L ? &amp; C A a &lt; &gt; | \</c> gives <see cref="PatternKind.TextDigits"/>; every other character
    /// is a literal.
    /// </description></item>
    /// <item><description>
    /// <see cref="FieldType.Date"/>: the tokens <c>MM</c>, <c>DD</c> and <c>YYYY</c>, case-sensitive, each exactly
    /// once and separated only by characters that are neither letters nor digits, give
    /// <see cref="PatternKind.DateParts"/>.
    /// </description></item>
    /// <item><description>
    /// Every other pattern on a data field gives <see cref="PatternKind.Unenforced"/>.
    /// </description></item>
    /// </list>
    /// </remarks>
    /// <param name="type">The field type.</param>
    /// <param name="pattern">The field's pattern as the definition carries it.</param>
    /// <returns>The pattern kind.</returns>
    public static PatternKind ClassifyPattern(FieldType type, string? pattern)
    {
        if (string.IsNullOrEmpty(pattern) || !FieldTypeMapper.IsDataType(type))
        {
            return PatternKind.None;
        }

        return type switch
        {
            FieldType.Number when string.Equals(pattern, NoneNumberPattern, StringComparison.Ordinal)
                => PatternKind.NumberNoneLimit,
            FieldType.Number => IsDigitCountPattern(pattern) ? PatternKind.NumberDigits : PatternKind.Unenforced,
            FieldType.Text => IsTextDigitPattern(pattern) ? PatternKind.TextDigits : PatternKind.Unenforced,
            FieldType.Date => HasEachDatePartOnce(pattern) ? PatternKind.DateParts : PatternKind.Unenforced,
            _ => PatternKind.Unenforced,
        };
    }

    /// <summary>
    /// Converts an Epi Info date pattern to the .NET custom format legacy <c>DateField.GetRange</c> uses to parse
    /// and write date bounds.
    /// </summary>
    /// <remarks>
    /// The conversion is legacy's, in its order: each <c>-</c> becomes the quoted literal <c>'-'</c>, then
    /// <c>Y</c> becomes <c>y</c> and <c>D</c> becomes <c>d</c>, so <c>MM-DD-YYYY</c> becomes
    /// <c>MM'-'dd'-'yyyy</c>, which formats 2011-01-15 as <c>01-15-2011</c>. For a null or empty pattern, the
    /// ISO fallback <c>yyyy-MM-dd</c> is used only for formatting range messages, not for parsing bounds.
    /// </remarks>
    /// <param name="pattern">The field's pattern, for example <c>MM-DD-YYYY</c>.</param>
    /// <returns>A custom date format for the invariant culture.</returns>
    public static string LegacyDateFormat(string? pattern)
    {
        if (string.IsNullOrEmpty(pattern))
        {
            return IsoDateFormat;
        }

        return pattern
            .Replace("-", "'-'", StringComparison.Ordinal)
            .Replace("Y", "y", StringComparison.Ordinal)
            .Replace("D", "d", StringComparison.Ordinal);
    }

    private static IReadOnlyList<RawPage> OrderPages(IReadOnlyList<RawPage> pages)
    {
        var seen = new HashSet<int>();
        foreach (var page in pages)
        {
            if (page is null)
            {
                throw new ArgumentException("The page list holds a null entry.", nameof(pages));
            }

            if (!seen.Add(page.PageId))
            {
                throw new ArgumentException(
                    string.Create(CultureInfo.InvariantCulture, $"The page id {page.PageId} occurs more than once."),
                    nameof(pages));
            }
        }

        return pages.OrderBy(page => page.Position).ThenBy(page => page.PageId).ToArray();
    }

    private static FieldDef BuildField(MappedRow row, int pageId, string[] optionLabels, NoteSink notes)
    {
        var (field, mapping) = row;
        var type = mapping.Type;
        var prompt = string.IsNullOrEmpty(field.PromptText) ? null : field.PromptText;
        var tabIndex = ToTabIndex(field.TabIndex);

        if (!FieldTypeMapper.IsDataType(type))
        {
            return new FieldDef(
                field.Name, type, prompt, tabIndex, pageId, type == FieldType.Unsupported, mapping.UnsupportedType,
                NoValidation, null);
        }

        var pattern = EmptyToNull(field.Pattern);
        var validation = new FieldValidation(
            field.IsRequired,
            field.IsReadOnly,
            EffectiveMaxLength(type, field),
            NormaliseBound("Lower", field.Lower, type, pattern, field.Name, notes),
            NormaliseBound("Upper", field.Upper, type, pattern, field.Name, notes),
            pattern);

        if (ClassifyPattern(type, pattern) == PatternKind.Unenforced)
        {
            notes.SeededSchema(field.Name, $"Pattern '{pattern}' on {field.Name} ({WireName(type)}) is not enforced.");
        }

        var options = type switch
        {
            FieldType.Option => OptionList(field.Name, optionLabels, notes),
            FieldType.LegalValues => LegalValueList(field, notes),
            _ => null,
        };

        return new FieldDef(field.Name, type, prompt, tabIndex, pageId, false, null, validation, options);
    }

    // The contract carries TabIndex as an integer, while metaFields.TabIndex is a decimal; ordering uses the raw
    // decimal, so truncating here never changes the field order, and clamping keeps an out-of-range value from
    // throwing.
    private static int ToTabIndex(decimal? tabIndex) =>
        tabIndex is decimal value ? (int)Math.Clamp(decimal.Truncate(value), int.MinValue, int.MaxValue) : 0;

    private static string? EmptyToNull(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private static object? NormaliseBound(
        string which, string? text, FieldType type, string? pattern, string fieldName, NoteSink notes)
    {
        var value = EmptyToNull(text);
        if (value is null)
        {
            return null;
        }

        switch (type)
        {
            case FieldType.Number:
                if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                    && double.IsFinite(number))
                {
                    return number;
                }

                notes.SeededSchema(
                    fieldName, $"Bound {which} '{value}' of {fieldName} does not parse as a number; ignored.");
                return null;

            case FieldType.Date:
                // Legacy DateField.GetRange parses bounds only with the configured pattern, not a display fallback.
                if (pattern is null)
                {
                    notes.SeededSchema(
                        fieldName,
                        $"Bound {which} '{value}' of {fieldName} is ignored because the field has no date pattern.");
                    return null;
                }

                if (TryParseLegacyDate(value, LegacyDateFormat(pattern), out var date))
                {
                    return FieldValueCodec.FormatIsoDate(date);
                }

                notes.SeededSchema(
                    fieldName,
                    $"Bound {which} '{value}' of {fieldName} does not parse as a date with the pattern "
                    + $"{pattern}; ignored.");
                return null;

            default:
                return null;
        }
    }

    private static bool TryParseLegacyDate(string text, string format, out DateTime date)
    {
        try
        {
            return DateTime.TryParseExact(text, format, DateTimeFormatInfo.InvariantInfo, DateTimeStyles.None, out date);
        }
        catch (FormatException)
        {
            // A one-character format that is not a standard .NET date format (for example the pattern "X") makes
            // the format itself invalid, so no bound text can parse with it; legacy GetRange fails on it as well.
            date = default;
            return false;
        }
    }

    // The effective maximum length of a character column: the smaller of a positive metaFields.MaxLength and the
    // column's fixed capacity; the metadata alone for an unbounded column (capacity -1: nvarchar(max), ntext);
    // nothing for a column without a character capacity.
    private static int? EffectiveMaxLength(FieldType type, RawField field)
    {
        if (type is not (FieldType.Text or FieldType.Multiline or FieldType.LegalValues))
        {
            return null;
        }

        int? metadata = field.MaxLength is int declared && declared > 0 ? declared : null;
        return field.Column.CharacterCapacity switch
        {
            int capacity when capacity > 0 => metadata is int limit ? Math.Min(limit, capacity) : capacity,
            -1 => metadata,
            _ => null,
        };
    }

    // Legacy OptionField treats a missing list as empty text, keeps the prefix before the first "||", and
    // splits on ',' without trimming or dropping blanks. Each choice keeps its 0-based index.
    private static string[] SplitOptionLabels(string? list)
    {
        list ??= string.Empty;
        var end = list.IndexOf("||", StringComparison.Ordinal);
        return (end < 0 ? list : list[..end]).Split(',');
    }

    private static IReadOnlyList<FieldOption> OptionList(string name, string[] labels, NoteSink notes)
    {
        if (labels is [""])
        {
            notes.SeededSchema(name, $"Option list of {name} is empty; the field offers one blank choice.");
        }

        var options = new FieldOption[labels.Length];
        for (var index = 0; index < labels.Length; index++)
        {
            options[index] = new FieldOption(index, labels[index]);
        }

        return Array.AsReadOnly(options);
    }

    // Like legacy DataView.ToTable(true, ...), keep the first occurrence of each exact text; case variants remain.
    private static IReadOnlyList<FieldOption> LegalValueList(RawField field, NoteSink notes)
    {
        IReadOnlyList<FieldOption> options;
        if (field.CodeList is null)
        {
            notes.SeededSchema(field.Name, $"Code table of {field.Name} was not read.");
            options = ReadOnlyCollection<FieldOption>.Empty;
        }
        else
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var kept = new List<string>();
            foreach (var entry in field.CodeList)
            {
                // Keep a blank code-table entry: selecting it is the empty value, stored as NULL.
                var text = entry ?? string.Empty;
                if (seen.Add(text))
                {
                    kept.Add(text);
                }
            }

            options = Array.AsReadOnly(kept.Select(text => new FieldOption(text, text)).ToArray());
        }

        if (!field.Sort)
        {
            notes.FieldTypes(
                field.Name,
                $"Legal values of {field.Name} come from {field.SourceTableName}.{field.TextColumnName} "
                + "in query order; neither legacy nor this application guarantees an order when Sort = 0.");
        }

        return options;
    }

    private static void NoteColumnProblem(
        MappedRow row, bool demoted, int pageId, string formName, HashSet<int> notedPageTables, NoteSink notes)
    {
        var name = row.Field.Name;
        var column = row.Field.Column;
        if (!row.Mapping.DemotedForColumn)
        {
            var legacyType = row.Mapping.Type switch
            {
                FieldType.Text or FieldType.LegalValues => "nvarchar",
                FieldType.Multiline => "ntext",
                FieldType.Number => "float",
                FieldType.Date => "datetime",
                FieldType.Checkbox => "bit",
                FieldType.Option => "smallint",
                _ => null,
            };
            if (legacyType is not null && column is { Status: ColumnStatus.Resolved, SqlTypeName: { } actualType }
                && ColumnFamilies.Normalise(actualType) != legacyType)
            {
                var disposition = demoted
                    ? "the field is unsupported, so the column is not used."
                    : "the catalog type is used.";
                notes.SeededSchema(
                    name, $"Column for {name} has SQL type {actualType}, not the legacy type {legacyType}; {disposition}");
            }

            return;
        }

        switch (column.Status)
        {
            case ColumnStatus.Resolved when row.Mapping.IncompatibleAlias is { } alias:
                var columnName = column.CatalogName is { } catalogName
                    ? $"Column {catalogName}"
                    : "A catalog column with no reported name";
                var typeProblem = !string.IsNullOrWhiteSpace(column.SqlTypeName)
                    ? $"has SQL type {column.SqlTypeName}, which is incompatible with {WireName(alias)}"
                    : $"has no catalog SQL type to map to {WireName(alias)}";
                notes.SeededSchema(name, $"{columnName} for {name} {typeProblem}; the field is unsupported.");
                break;

            case ColumnStatus.NoPageTable:
                if (notedPageTables.Add(pageId))
                {
                    notes.SeededSchema(null, string.Create(
                        CultureInfo.InvariantCulture,
                        $"Page table for page {pageId} ({formName}{pageId}) not found; "
                        + $"its data fields are unsupported."));
                }

                break;

            case ColumnStatus.Ambiguous:
                notes.SeededSchema(name, $"Column for {name} is ambiguous ignoring case; the field is unsupported.");
                break;

            default:
                // Missing, and a column the store left unresolved for a field that needs one.
                notes.SeededSchema(name, $"No column for {name} in its page table; the field is unsupported.");
                break;
        }
    }

    private static void NoteColumnRuleTypes(IReadOnlyList<MappedRow> rows, NoteSink notes)
    {
        var byName = rows
            .Where(row => row.Mapping.ByColumnRule)
            .GroupBy(row => row.Field.FieldTypeName, StringComparer.Ordinal);

        foreach (var group in byName)
        {
            var results = string.Join(
                ", ", group.Select(row => WireName(row.Mapping.Type)).Distinct(StringComparer.Ordinal));
            notes.FieldTypes(null, $"{group.Key} follows the column rule: {results}.");
        }
    }

    private static void NoteTypeInventory(IReadOnlyList<MappedRow> rows, NoteSink notes)
    {
        var pairs = rows
            .Select(row => (TypeName: row.Field.FieldTypeName, Wire: WireName(row.Mapping.Type)))
            .Distinct();

        foreach (var (typeName, wire) in pairs)
        {
            notes.FieldTypes(null, $"{typeName} \u2192 {wire}");
        }
    }

    private static bool IsDigitCountPattern(string pattern)
    {
        var digits = 0;
        var points = 0;
        foreach (var c in pattern)
        {
            switch (c)
            {
                case '#':
                    digits++;
                    break;
                case '.':
                    points++;
                    break;
                default:
                    return false;
            }
        }

        return digits > 0 && points <= 1;
    }

    private static bool IsTextDigitPattern(string pattern) =>
        pattern.Contains('#') && pattern.IndexOfAny(TextMaskCharacters.ToCharArray()) < 0;

    // Every real date can be written in a pattern only when it has a month, a day and a year, so a pattern that
    // lacks one of the three parts, repeats one, or holds any other letter or digit (a time part, for example)
    // is not a date-parts pattern.
    private static bool HasEachDatePartOnce(string pattern)
    {
        int month = 0, day = 0, year = 0;
        var start = 0;
        while (start < pattern.Length)
        {
            if (!char.IsLetterOrDigit(pattern[start]))
            {
                start++;
                continue;
            }

            var end = start;
            while (end < pattern.Length && char.IsLetterOrDigit(pattern[end]))
            {
                end++;
            }

            switch (pattern[start..end])
            {
                case "MM":
                    month++;
                    break;
                case "DD":
                    day++;
                    break;
                case "YYYY":
                    year++;
                    break;
                default:
                    return false;
            }

            start = end;
        }

        return month == 1 && day == 1 && year == 1;
    }

    // The JSON wire name of each field type, which the notes use so that they read like the API's definitions.
    private static string WireName(FieldType type) => type switch
    {
        FieldType.Label => "label",
        FieldType.Group => "group",
        FieldType.Text => "text",
        FieldType.Multiline => "multiline",
        FieldType.Number => "number",
        FieldType.Date => "date",
        FieldType.Checkbox => "checkbox",
        FieldType.Option => "option",
        FieldType.LegalValues => "legalValues",
        FieldType.Unsupported => "unsupported",
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "The value is not a defined field type."),
    };

    private sealed record MappedRow(RawField Field, FieldTypeMapping Mapping);

    private sealed class NoteSink(string form)
    {
        private readonly List<MetadataNote> _notes = [];

        public void SeededSchema(string? field, string message) =>
            _notes.Add(new MetadataNote(MetadataNote.SeededSchema, form, field, message));

        public void FieldTypes(string? field, string message) =>
            _notes.Add(new MetadataNote(MetadataNote.FieldTypes, form, field, message));

        public IReadOnlyList<MetadataNote> ToReadOnly() => Array.AsReadOnly(_notes.ToArray());
    }
}
