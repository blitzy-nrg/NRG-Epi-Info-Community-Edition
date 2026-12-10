using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using EpiInfo.Data.Sql;
using EpiInfo.Domain.Contracts;
using EpiInfo.Domain.Metadata;
using EpiInfo.Domain.Values;

namespace EpiInfo.Data.Metadata;

/// <summary>A resolved physical column of a form's base or page table, in catalog spelling.</summary>
/// <param name="CatalogName">The column's catalog spelling, which every statement uses.</param>
/// <param name="SqlTypeName">The base system type name in lower case, or empty when the catalog reports none.</param>
/// <param name="Capacity">
/// The character capacity: UTF-16 code units for bounded <c>nchar</c>/<c>nvarchar</c>, bytes for bounded
/// <c>char</c>/<c>varchar</c>, <c>-1</c> for the unbounded and long-text types, and null for non-character types.
/// </param>
/// <param name="CodePage">
/// The code page of a <c>char</c>, <c>varchar</c> or <c>text</c> column, which text writes must fit; null for
/// every other type.
/// </param>
// CodePage is carried beside the capacity because DbParameters.AddWrite needs both to guard a text write, and
// the record writer takes every column detail from this schema rather than from the resolution.
internal sealed record SchemaColumn(string CatalogName, string SqlTypeName, int? Capacity, int? CodePage = null);

/// <summary>A resolved page table of a form.</summary>
/// <param name="PageId"><c>metaPages.PageId</c>.</param>
/// <param name="Position"><c>metaPages.Position</c>.</param>
/// <param name="Table">The page table's catalog spelling.</param>
/// <param name="GlobalRecordIdColumn">The catalog spelling of the page table's key column.</param>
/// <param name="Alias">
/// The statement alias of the page table: <c>p0</c>, <c>p1</c> and so on, in <see cref="Position"/>, then
/// <see cref="PageId"/>, order among the resolved pages. It is generated here, never taken from metadata.
/// </param>
internal sealed record SchemaPage(int PageId, int Position, string Table, string GlobalRecordIdColumn, string Alias);

/// <summary>A data field of a form with the page table and column that hold its value.</summary>
/// <param name="Name">The stored <c>metaFields.Name</c>, the key of the field's entry in <c>values</c>.</param>
/// <param name="FieldType">The field's type, which is always a data type.</param>
/// <param name="Family">The column family of <paramref name="FieldType"/>, which fixes the CLR type of its values.</param>
/// <param name="Page">The resolved page table that holds the column.</param>
/// <param name="Column">The resolved column.</param>
/// <param name="Index">
/// The 0-based position in <see cref="FormSchema.Fields"/>; result columns are aliased <c>[f&lt;Index&gt;]</c>.
/// </param>
internal sealed record SchemaField(
    string Name, FieldType FieldType, ColumnFamily Family, SchemaPage Page, SchemaColumn Column, int Index);

/// <summary>
/// The resolved physical shape of one form, in catalog spellings, and the one place for the SQL fragments that
/// the record reader, the record writer and the search query builder share.
/// </summary>
/// <remarks>
/// <para>
/// Every identifier a fragment holds comes from the <see cref="SchemaResolution"/> and is written through
/// <see cref="SqlIdentifier"/>; every alias is generated here or is a fixed alias of the calling statement. No
/// fragment holds a value: values are parameters, bound by the statement builders. Consumers never quote an
/// identifier or build a page join themselves.
/// </para>
/// <para>
/// Instances are immutable and safe to share across threads. Exception messages are fixed sentences that name
/// no object and no value.
/// </para>
/// </remarks>
internal sealed class FormSchema
{
    private const string NotDataField = "The field is not a data field of the form.";

    private const string ForeignField = "A field does not belong to this form schema.";

    private const string ForeignPage = "A page does not belong to this form schema.";

    private readonly Dictionary<string, SchemaField> _fieldsByName;

    private readonly HashSet<SchemaPage> _pageSet;

    private FormSchema(
        FormDefinition definition,
        string baseTable,
        BaseColumnSet baseColumns,
        IReadOnlyList<SchemaPage> pages,
        IReadOnlyList<SchemaField> fields,
        Dictionary<string, SchemaField> fieldsByName,
        IReadOnlyList<SchemaField> gridFields)
    {
        ViewId = definition.ViewId;
        FormName = definition.Name;
        BaseTable = baseTable;
        BaseRef = SqlIdentifier.Table(baseTable);
        UniqueKey = baseColumns.UniqueKey;
        RecStatus = baseColumns.RecStatus;
        GlobalRecordId = baseColumns.GlobalRecordId;
        ForeignKey = baseColumns.ForeignKey;
        FirstSaveLogonName = baseColumns.FirstSaveLogonName;
        FirstSaveTime = baseColumns.FirstSaveTime;
        LastSaveLogonName = baseColumns.LastSaveLogonName;
        LastSaveTime = baseColumns.LastSaveTime;
        Pages = pages;
        Fields = fields;
        GridFields = gridFields;
        _fieldsByName = fieldsByName;
        _pageSet = [.. pages];
    }

    /// <summary><c>metaViews.ViewId</c> of the form.</summary>
    internal int ViewId { get; }

    /// <summary><c>metaViews.Name</c> of the form, in its stored casing.</summary>
    internal string FormName { get; }

    /// <summary>The base table's catalog spelling.</summary>
    internal string BaseTable { get; }

    /// <summary>The quoted, schema-qualified base table: <c>[dbo].[&lt;BaseTable&gt;]</c>.</summary>
    internal string BaseRef { get; }

    /// <summary>The identity key column, which orders records and positions.</summary>
    internal SchemaColumn UniqueKey { get; }

    /// <summary>The record status column: 1 for an active record, 0 for a soft-deleted one.</summary>
    internal SchemaColumn RecStatus { get; }

    /// <summary>The record id column of the base table.</summary>
    internal SchemaColumn GlobalRecordId { get; }

    /// <summary>The parent key column (<c>FKEY</c>), NULL for a form with no parent.</summary>
    internal SchemaColumn ForeignKey { get; }

    /// <summary>The first-save logon stamp column, or null when the base table has none.</summary>
    internal SchemaColumn? FirstSaveLogonName { get; }

    /// <summary>The first-save time stamp column, or null when the base table has none.</summary>
    internal SchemaColumn? FirstSaveTime { get; }

    /// <summary>The last-save logon stamp column, or null when the base table has none.</summary>
    internal SchemaColumn? LastSaveLogonName { get; }

    /// <summary>The last-save time stamp column, or null when the base table has none.</summary>
    internal SchemaColumn? LastSaveTime { get; }

    /// <summary>
    /// The resolved page tables only, in <c>Position</c>, then <c>PageId</c>, order; a page whose table did not
    /// resolve is left out of every read and write.
    /// </summary>
    internal IReadOnlyList<SchemaPage> Pages { get; }

    /// <summary>
    /// Declared <c>metaPages.PageId</c> values in <c>Position</c>, then <c>PageId</c>, order whose table did not
    /// resolve, including tables refused by the ownership or page-role check. Permission checks account for these
    /// pages even though persistence skips them.
    /// </summary>
    internal IReadOnlyList<int> UnresolvedPageIds { get; private init; } = [];

    /// <summary>
    /// The data fields in definition order (pages by position, fields by tab index), one per entry of a record's
    /// <c>values</c>.
    /// </summary>
    internal IReadOnlyList<SchemaField> Fields { get; }

    /// <summary>The fields of <see cref="FormDefinition.GridColumns"/>, in that order.</summary>
    internal IReadOnlyList<SchemaField> GridFields { get; }

    /// <summary>Builds the schema of one form from its definition and the physical resolution it was built over.</summary>
    /// <remarks>
    /// A data field is a field for which <see cref="FieldTypeMapper.IsDataType"/> holds; the builder demotes every
    /// field whose column or page table did not resolve to unsupported, so the guards on those cases only catch a
    /// definition and a resolution that do not belong together.
    /// </remarks>
    /// <param name="definition">The form definition built from <see cref="SchemaResolution.Raw"/>.</param>
    /// <param name="resolution">The physical resolution of the same form.</param>
    /// <returns>The schema.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="definition"/> or <paramref name="resolution"/> is null.</exception>
    /// <exception cref="ArgumentException">A list of either argument is null or holds a null entry.</exception>
    /// <exception cref="InvalidOperationException">
    /// The base table or one of its required columns did not resolve, the two arguments describe different
    /// forms, two resolved pages share an id, a data field has no resolved column or page table, two data fields
    /// share a name ignoring case, or a grid column is not a data field.
    /// </exception>
    internal static FormSchema Create(FormDefinition definition, SchemaResolution resolution)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(resolution);
        RequireEntries(definition.Pages, nameof(definition));
        RequireEntries(definition.GridColumns, nameof(definition));
        RequireEntries(resolution.Pages, nameof(resolution));
        ArgumentNullException.ThrowIfNull(resolution.BaseColumns, nameof(resolution));
        ArgumentNullException.ThrowIfNull(resolution.Raw, nameof(resolution));
        ArgumentNullException.ThrowIfNull(resolution.Raw.View, nameof(resolution));
        RequireEntries(resolution.Raw.Fields, nameof(resolution));

        if (resolution.Raw.View.ViewId != definition.ViewId)
        {
            throw new InvalidOperationException("The form definition and the schema resolution describe different forms.");
        }

        if (string.IsNullOrEmpty(resolution.BaseTable))
        {
            throw new InvalidOperationException("The form's base table could not be resolved.");
        }

        var baseColumns = new BaseColumnSet(
            RequiredBaseColumn(resolution, BaseColumnNames.UniqueKey),
            RequiredBaseColumn(resolution, BaseColumnNames.RecStatus),
            RequiredBaseColumn(resolution, BaseColumnNames.GlobalRecordId),
            RequiredBaseColumn(resolution, BaseColumnNames.ForeignKey),
            OptionalBaseColumn(resolution, BaseColumnNames.FirstSaveLogonName),
            OptionalBaseColumn(resolution, BaseColumnNames.FirstSaveTime),
            OptionalBaseColumn(resolution, BaseColumnNames.LastSaveLogonName),
            OptionalBaseColumn(resolution, BaseColumnNames.LastSaveTime));

        var (pages, unresolvedPageIds) = ResolvedPages(resolution.Pages);
        var pagesById = new Dictionary<int, SchemaPage>(pages.Count);
        foreach (var page in pages)
        {
            if (!pagesById.TryAdd(page.PageId, page))
            {
                throw new InvalidOperationException("Two resolved pages of the form share a page id.");
            }
        }

        var rawByName = resolution.Raw.Fields.ToLookup(field => field.Name, StringComparer.OrdinalIgnoreCase);
        var fields = new List<SchemaField>();
        var fieldsByName = new Dictionary<string, SchemaField>(StringComparer.OrdinalIgnoreCase);
        foreach (var page in definition.Pages)
        {
            RequireEntries(page.Fields, nameof(definition));
            foreach (var field in page.Fields)
            {
                if (!FieldTypeMapper.IsDataType(field.FieldType))
                {
                    continue;
                }

                var schemaField = BuildField(field, fields.Count, rawByName, pagesById);
                if (!fieldsByName.TryAdd(schemaField.Name, schemaField))
                {
                    throw new InvalidOperationException("Two data fields of the form share a name ignoring case.");
                }

                fields.Add(schemaField);
            }
        }

        var gridFields = new SchemaField[definition.GridColumns.Count];
        for (var i = 0; i < gridFields.Length; i++)
        {
            if (!fieldsByName.TryGetValue(definition.GridColumns[i], out var gridField))
            {
                throw new InvalidOperationException("A grid column of the form is not a data field.");
            }

            gridFields[i] = gridField;
        }

        return new FormSchema(
            definition,
            resolution.BaseTable,
            baseColumns,
            pages,
            fields.AsReadOnly(),
            fieldsByName,
            Array.AsReadOnly(gridFields))
        {
            UnresolvedPageIds = unresolvedPageIds,
        };
    }

    /// <summary>Finds a data field by name, ignoring case.</summary>
    /// <param name="name">The field name as supplied; its casing does not matter.</param>
    /// <param name="field">The data field with its stored name, or null when none matches.</param>
    /// <returns>True when <paramref name="name"/> names a data field of the form.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
    internal bool TryGetField(string name, [NotNullWhen(true)] out SchemaField? field)
    {
        ArgumentNullException.ThrowIfNull(name);
        return _fieldsByName.TryGetValue(name, out field);
    }

    /// <summary>Returns a data field by name, ignoring case.</summary>
    /// <param name="name">A name the domain layer has already resolved to a data field.</param>
    /// <returns>The data field, whose <see cref="SchemaField.Name"/> is the stored name.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="name"/> names no data field of the form.</exception>
    internal SchemaField GetField(string name) =>
        TryGetField(name, out var field) ? field : throw new InvalidOperationException(NotDataField);

    /// <summary>Writes a column of an aliased table: <c>b.[UniqueKey]</c>, <c>p0.[Weird]]Name]</c>.</summary>
    /// <remarks>Base-row expressions of the statements use this with their fixed base alias, <c>b</c>.</remarks>
    /// <param name="alias">
    /// A fixed alias of the calling statement or a <see cref="SchemaPage.Alias"/>: a letter or underscore followed
    /// by letters, digits or underscores.
    /// </param>
    /// <param name="column">The column.</param>
    /// <returns>The alias, a dot and the quoted catalog spelling.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="alias"/> or <paramref name="column"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="alias"/> is not a plain alias.</exception>
    internal static string QualifiedColumn(string alias, SchemaColumn column)
    {
        RequireAlias(alias);
        ArgumentNullException.ThrowIfNull(column);
        return alias + "." + SqlIdentifier.Quote(column.CatalogName);
    }

    /// <summary>Writes a data field's column through its page alias: <c>p0.[LastName]</c>.</summary>
    /// <param name="field">The data field.</param>
    /// <returns>The page alias, a dot and the quoted column.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="field"/> is null.</exception>
    internal static string ColumnRef(SchemaField field)
    {
        ArgumentNullException.ThrowIfNull(field);
        return QualifiedColumn(field.Page.Alias, field.Column);
    }

    /// <summary>Returns the pages that hold the given fields, each once, in <see cref="Pages"/> order.</summary>
    /// <remarks>
    /// Search joins exactly these pages for its criterion and grid fields, so a criterion on a field of a later
    /// page and grid fields of an earlier one join both pages.
    /// </remarks>
    /// <param name="fields">Data fields of this schema.</param>
    /// <returns>The distinct pages, in position order; empty for no fields.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="fields"/> is null.</exception>
    /// <exception cref="ArgumentException">A field is null or belongs to another schema.</exception>
    internal IReadOnlyList<SchemaPage> PagesFor(IEnumerable<SchemaField> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);

        var wanted = new HashSet<SchemaPage>();
        foreach (var field in fields)
        {
            if (field is null || !_pageSet.Contains(field.Page))
            {
                throw new ArgumentException(ForeignField, nameof(fields));
            }

            wanted.Add(field.Page);
        }

        return Pages.Where(wanted.Contains).ToArray().AsReadOnly();
    }

    /// <summary>
    /// Writes one <c>LEFT JOIN [dbo].[&lt;page table&gt;] AS &lt;alias&gt; ON &lt;alias&gt;.[&lt;key&gt;] =
    /// &lt;base key&gt;</c> per page, in the order given, separated by line breaks.
    /// </summary>
    /// <param name="pages">Pages of this schema, typically <see cref="Pages"/> or a <see cref="PagesFor"/> result.</param>
    /// <param name="baseKeyExpression">
    /// The base row's record id, written by <see cref="QualifiedColumn"/>, for example <c>b.[GlobalRecordId]</c>;
    /// the calling statement's base alias must not be a page alias.
    /// </param>
    /// <returns>The joins; empty for no pages.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="pages"/> or <paramref name="baseKeyExpression"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="baseKeyExpression"/> is blank, or a page is null or belongs to another schema.
    /// </exception>
    internal string PageJoins(IEnumerable<SchemaPage> pages, string baseKeyExpression)
    {
        ArgumentNullException.ThrowIfNull(pages);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseKeyExpression);

        var joins = new List<string>();
        foreach (var page in pages)
        {
            if (page is null || !_pageSet.Contains(page))
            {
                throw new ArgumentException(ForeignPage, nameof(pages));
            }

            joins.Add(
                "LEFT JOIN " + SqlIdentifier.Table(page.Table) + " AS " + page.Alias
                + " ON " + page.Alias + "." + SqlIdentifier.Quote(page.GlobalRecordIdColumn) + " = " + baseKeyExpression);
        }

        return string.Join("\n", joins);
    }

    /// <summary>
    /// Writes the active-set rule over the base row: <c>&lt;alias&gt;.[RecStatus] = 1</c>, or <c>1 = 1</c> when
    /// deleted records are included. Both are literal SQL with no parameter.
    /// </summary>
    /// <param name="includeDeleted">True to select every record, false for active records only.</param>
    /// <param name="alias">The calling statement's base alias, for example <c>b</c>.</param>
    /// <returns>The predicate.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="alias"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="alias"/> is not a plain alias.</exception>
    internal string StatusPredicate(bool includeDeleted, string alias)
    {
        var column = QualifiedColumn(alias, RecStatus);
        return includeDeleted ? "1 = 1" : column + " = 1";
    }

    /// <summary>Writes the shared base-table count without SQL parameters.</summary>
    /// <remarks>
    /// This is the sole builder for the single count at Read Committed and for statement 1 of list and search,
    /// which takes the base-table locks under Serializable before any page table is read.
    /// </remarks>
    /// <param name="includeDeleted">True to count every record, false to count active records only.</param>
    /// <param name="alias">The calling statement's base alias, for example <c>b</c>.</param>
    /// <returns>The complete count statement.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="alias"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="alias"/> is not a plain alias.</exception>
    internal string BaseCount(bool includeDeleted, string alias) =>
        $"SELECT COUNT(*) FROM {BaseRef} AS {alias} WHERE {StatusPredicate(includeDeleted, alias)}";

    /// <summary>
    /// Writes the result columns of the given fields as <c>&lt;page alias&gt;.[&lt;column&gt;] AS [f&lt;Index&gt;]</c>,
    /// separated by commas, in the order given.
    /// </summary>
    /// <remarks>
    /// The result names depend only on <see cref="SchemaField.Index"/>, never on a field name, so they are always
    /// distinct and <see cref="ProjectValues"/> finds each field's value by the same rule.
    /// </remarks>
    /// <param name="fields">Data fields; their pages must be joined by the statement.</param>
    /// <returns>The comma-separated columns; empty for no fields.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="fields"/> or one of its entries is null.</exception>
    internal static string SelectList(IEnumerable<SchemaField> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        return string.Join(", ", fields.Select(field => ColumnRef(field) + " AS " + SqlIdentifier.Quote(ResultName(field))));
    }

    /// <summary>
    /// Builds the <c>values</c> of a record from a result row whose columns <see cref="SelectList"/> named: each
    /// field's stored name mapped to its DTO scalar, in the order of <paramref name="fields"/>.
    /// </summary>
    /// <remarks>
    /// A record carries every entry of <see cref="Fields"/>; a record summary and a search result carry exactly
    /// <see cref="GridFields"/>. The insertion order is the JSON order.
    /// </remarks>
    /// <param name="row">A row as <see cref="SqlCommandRunner.QueryRowsAsync"/> returns it.</param>
    /// <param name="fields">The fields to project.</param>
    /// <returns>The values, keyed ordinally by stored name.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="row"/>, <paramref name="fields"/> or a field is null.</exception>
    /// <exception cref="InvalidOperationException">
    /// The row lacks a field's result column, a field is listed twice, or a stored value does not fit its field.
    /// </exception>
    internal static IReadOnlyDictionary<string, object?> ProjectValues(
        IReadOnlyDictionary<string, object?> row, IEnumerable<SchemaField> fields)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(fields);

        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            ArgumentNullException.ThrowIfNull(field, nameof(fields));
            if (!row.TryGetValue(ResultName(field), out var stored))
            {
                throw new InvalidOperationException("A result row lacks the column of a selected field.");
            }

            var scalar = FieldValueCodec.ToScalar(field.FieldType, stored is DBNull ? null : stored);
            if (!values.TryAdd(field.Name, scalar))
            {
                throw new InvalidOperationException("A field was projected twice into one record.");
            }
        }

        return new ReadOnlyDictionary<string, object?>(values);
    }

    /// <summary>Reads a stored record status as 0 or 1.</summary>
    /// <remarks>
    /// The seeded column is <c>smallint</c>, which SqlClient returns as <see cref="short"/>; any other integral
    /// representation of 0 or 1 is accepted, because the resolution keeps a status column of another integer type.
    /// </remarks>
    /// <param name="value">The provider value of the status column.</param>
    /// <returns>0 for a soft-deleted record, 1 for an active one.</returns>
    /// <exception cref="InvalidOperationException">The value is null, not integral, or neither 0 nor 1.</exception>
    internal static int ReadRecStatus(object? value)
    {
        long? status = value switch
        {
            byte number => number,
            sbyte number => number,
            short number => number,
            ushort number => number,
            int number => number,
            uint number => number,
            long number => number,
            ulong number when number <= 1 => (long)number,
            decimal number when number is 0m or 1m => (long)number,
            _ => null,
        };

        return status is 0 or 1
            ? (int)status.Value
            : throw new InvalidOperationException("A stored record status is not 0 or 1.");
    }

    private static string ResultName(SchemaField field) =>
        "f" + field.Index.ToString(CultureInfo.InvariantCulture);

    private static (IReadOnlyList<SchemaPage> Pages, IReadOnlyList<int> UnresolvedPageIds) ResolvedPages(
        IReadOnlyList<ResolvedPage> resolvedPages)
    {
        var pages = new List<SchemaPage>();
        var unresolvedPageIds = new List<int>();
        foreach (var page in resolvedPages.OrderBy(page => page.Position).ThenBy(page => page.PageId))
        {
            if (page is { Table: { Length: > 0 } table, GlobalRecordIdColumn: { Length: > 0 } key })
            {
                pages.Add(new SchemaPage(
                    page.PageId,
                    page.Position,
                    table,
                    key,
                    "p" + pages.Count.ToString(CultureInfo.InvariantCulture)));
            }
            else
            {
                unresolvedPageIds.Add(page.PageId);
            }
        }

        return (pages.AsReadOnly(), unresolvedPageIds.AsReadOnly());
    }

    private static SchemaField BuildField(
        FieldDef field,
        int index,
        ILookup<string, RawField> rawByName,
        Dictionary<int, SchemaPage> pagesById)
    {
        var family = ColumnFamilies.ForFieldType(field.FieldType)
            ?? throw new InvalidOperationException("A data field has no column family.");

        // The builder places each row on the page its PageId names, so only a row of the same page can hold the
        // field's column; FieldId breaks a tie the same way the builder orders rows.
        var raw = rawByName[field.Name]
            .Where(candidate => candidate.PageId == field.PageId)
            .OrderBy(candidate => candidate.FieldId)
            .FirstOrDefault();

        if (raw?.Column is not { Status: ColumnStatus.Resolved } column
            || ToSchemaColumn(column) is not { } schemaColumn
            || !pagesById.TryGetValue(field.PageId, out var page))
        {
            throw new InvalidOperationException("A data field has no resolved column or page table.");
        }

        return new SchemaField(field.Name, field.FieldType, family, page, schemaColumn, index);
    }

    private static SchemaColumn RequiredBaseColumn(SchemaResolution resolution, string name) =>
        OptionalBaseColumn(resolution, name)
        ?? throw new InvalidOperationException("A required column of the form's base table could not be resolved.");

    private static SchemaColumn? OptionalBaseColumn(SchemaResolution resolution, string name) =>
        resolution.BaseColumns.TryGetValue(name, out var column) ? ToSchemaColumn(column) : null;

    private static SchemaColumn? ToSchemaColumn(PhysicalColumn? column) =>
        column is { Status: ColumnStatus.Resolved, CatalogName: { Length: > 0 } catalogName }
            ? new SchemaColumn(catalogName, column.SqlTypeName ?? string.Empty, column.CharacterCapacity, column.CodePage)
            : null;

    // Aliases are fixed identifiers of the statements and of this class, never metadata or caller text, so they
    // are written unquoted; anything other than a plain identifier is a programming error.
    private static void RequireAlias(string alias)
    {
        ArgumentNullException.ThrowIfNull(alias);
        var plain = alias.Length > 0
            && (char.IsAsciiLetter(alias[0]) || alias[0] == '_')
            && alias.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
        if (!plain)
        {
            throw new ArgumentException("A statement alias must be a plain identifier.", nameof(alias));
        }
    }

    private static void RequireEntries<T>(IReadOnlyList<T>? list, string parameterName)
        where T : class
    {
        if (list is null || list.Any(entry => entry is null))
        {
            throw new ArgumentException("A list of the form must be present and hold no null entry.", parameterName);
        }
    }

    private sealed record BaseColumnSet(
        SchemaColumn UniqueKey,
        SchemaColumn RecStatus,
        SchemaColumn GlobalRecordId,
        SchemaColumn ForeignKey,
        SchemaColumn? FirstSaveLogonName,
        SchemaColumn? FirstSaveTime,
        SchemaColumn? LastSaveLogonName,
        SchemaColumn? LastSaveTime);
}
