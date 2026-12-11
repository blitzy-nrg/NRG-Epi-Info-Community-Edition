using System.Collections.ObjectModel;
using System.Globalization;
using EpiInfo.Data.Sql;
using EpiInfo.Domain.Metadata;

namespace EpiInfo.Data.Metadata;

/// <summary>
/// One row of the catalog read: a table of schema <c>dbo</c> with one of its columns, exactly as
/// <c>sys.tables</c>, <c>sys.columns</c> and <c>sys.types</c> return them.
/// </summary>
/// <param name="TableName">The table's catalog spelling.</param>
/// <param name="ColumnName">The column's catalog spelling; null only when the outer join found no column.</param>
/// <param name="TypeName">
/// The base system type name in lower case (<c>nvarchar</c>, <c>ntext</c>, <c>float</c> and so on); an alias
/// type reports its base type, and a CLR type such as <c>geography</c> reports null.
/// </param>
/// <param name="MaxLength">
/// The raw <c>sys.columns.max_length</c> in bytes: 40 for <c>nvarchar(20)</c>, 8000 for
/// <c>nvarchar(4000)</c>, -1 for <c>nvarchar(max)</c>, 8 for <c>float</c>.
/// For <c>ntext</c> and <c>text</c>, the value depends on the text-in-row setting and is not the
/// logical capacity; the seeded catalog reports a 16-byte text pointer for <c>ntext</c>.
/// </param>
/// <param name="CodePage">The collation's code page as reported by the catalog; null for columns without a collation.</param>
internal sealed record CatalogRow(
    string TableName, string? ColumnName, string? TypeName, short? MaxLength, int? CodePage = null);

/// <summary>
/// The metadata spellings of the base-table columns every Epi Info form carries; the catalog may spell
/// them differently, and <see cref="SchemaResolution.BaseColumns"/> is keyed by these constants.
/// </summary>
internal static class BaseColumnNames
{
    /// <summary>The identity key; record order and positions follow it.</summary>
    internal const string UniqueKey = "UniqueKey";

    /// <summary>1 for an active record, 0 for a soft-deleted one.</summary>
    internal const string RecStatus = "RecStatus";

    /// <summary>The record id that keys the base row and every page row.</summary>
    internal const string GlobalRecordId = "GlobalRecordId";

    /// <summary>The parent key, NULL for a form with no parent.</summary>
    internal const string ForeignKey = "FKEY";

    /// <summary>The logon name stamped when the record is first saved.</summary>
    internal const string FirstSaveLogonName = "FirstSaveLogonName";

    /// <summary>The time stamped when the record is first saved.</summary>
    internal const string FirstSaveTime = "FirstSaveTime";

    /// <summary>The logon name stamped on every save.</summary>
    internal const string LastSaveLogonName = "LastSaveLogonName";

    /// <summary>The time stamped on every save.</summary>
    internal const string LastSaveTime = "LastSaveTime";

    /// <summary>The columns without which the form cannot be read or written.</summary>
    internal static IReadOnlyList<string> Required { get; } =
        Array.AsReadOnly([UniqueKey, RecStatus, GlobalRecordId, ForeignKey]);

    /// <summary>The save stamps; each is written only when its column exists, independently of the others.</summary>
    internal static IReadOnlyList<string> Stamps { get; } =
        Array.AsReadOnly([FirstSaveLogonName, FirstSaveTime, LastSaveLogonName, LastSaveTime]);
}

/// <summary>The metadata from which a form's base and page table names are derived.</summary>
/// <param name="ViewId"><c>metaViews.ViewId</c>.</param>
/// <param name="Name"><c>metaViews.Name</c>, the base table name and page table name prefix.</param>
/// <param name="PageIds">The form's <c>metaPages.PageId</c> values.</param>
internal sealed record FormTableNames(int ViewId, string Name, IReadOnlyList<int> PageIds);

/// <summary>The physical table of one <c>metaPages</c> row of the view.</summary>
/// <param name="PageId"><c>metaPages.PageId</c>.</param>
/// <param name="Position"><c>metaPages.Position</c>.</param>
/// <param name="Table">
/// The page table's catalog spelling; null when the table or its <c>GlobalRecordId</c> is missing or ambiguous,
/// the table is claimed by another form, or it has all the required base-table columns. A page with no resolved
/// table is left out of every read and write.
/// </param>
/// <param name="GlobalRecordIdColumn">
/// The catalog spelling of the page table's key column; null exactly when <paramref name="Table"/> is.
/// </param>
internal sealed record ResolvedPage(int PageId, int Position, string? Table, string? GlobalRecordIdColumn);

/// <summary>The resolved code table of a legal-values field, in catalog spellings.</summary>
/// <param name="Table">
/// The table matched from <c>metaFields.SourceTableName</c>. Its catalog name starts with <c>code</c> ignoring case,
/// no form claims it as its base or page table, and it has no <c>GlobalRecordId</c> column.
/// </param>
/// <param name="Column">The displayed and stored column, matched from <c>metaFields.TextColumnName</c>.</param>
/// <param name="SqlTypeName">The column's base system type name, or empty when the catalog reports none.</param>
internal sealed record CodeTableRef(string Table, string Column, string SqlTypeName);

/// <summary>The outcome of <see cref="PhysicalSchema.Resolve"/> for one form.</summary>
/// <param name="Raw">The input metadata with every field's <see cref="RawField.Column"/> filled.</param>
/// <param name="BaseTable">
/// The base table's catalog spelling, or null when it is missing, ambiguous, or another form claims it as its base.
/// </param>
/// <param name="BaseColumns">
/// The resolved base columns only, keyed by the <see cref="BaseColumnNames"/> constants, ignoring case.
/// </param>
/// <param name="Pages">
/// One entry per <c>metaPages</c> row, in the order of <see cref="RawFormMetadata.Pages"/>. Only tables that pass
/// both the ownership and page-role checks have a catalog spelling and key.
/// </param>
/// <param name="CodeTables">
/// Resolved sources that pass the code-table check, keyed by <c>metaFields.FieldId</c>.
/// </param>
/// <param name="Notes">
/// The "Seeded schema" findings in a fixed order: base table, base columns, pages, fields, code tables.
/// </param>
internal sealed record SchemaResolution(
    RawFormMetadata Raw,
    string? BaseTable,
    IReadOnlyDictionary<string, PhysicalColumn> BaseColumns,
    IReadOnlyList<ResolvedPage> Pages,
    IReadOnlyDictionary<int, CodeTableRef> CodeTables,
    IReadOnlyList<MetadataNote> Notes);

/// <summary>
/// Maps the metadata names of one form to the catalog spellings of real objects of schema <c>dbo</c>: the
/// only place a metadata name becomes a table or column name that a statement may use.
/// </summary>
/// <remarks>
/// <para>
/// The catalog is read whole and matched in memory, first ordinally and then ignoring case, so the
/// database collation never decides a match: the metadata spelling <c>LooseStoolsPerDay</c> finds the column
/// <c>loosestoolsperday</c> under any collation. Legacy <c>SqlDatabase.TableExists</c> compared names in SQL
/// (<c>O.Name = @Name</c>), so the collation decided.
/// </para>
/// <para>
/// A missing or ambiguous object never throws here: it becomes a <see cref="ColumnStatus"/>, a null entry
/// and a note, and the consumers decide what it costs (a 500 for the base table, an unsupported field for a
/// column). Field typing is not decided here; <c>FieldTypeMapper</c> reads the filled column later.
/// Notes name objects only, never a record value.
/// </para>
/// </remarks>
internal static class PhysicalSchema
{
    // A schema name is a sysname, which is nvarchar(128).
    private const int SysnameLength = 128;

    private const int AsciiCodePage = 20127;

    private const string SchemaParameter = "schema";

    private const string CodeTablePrefix = "code";

    // No filter on a table or column name, and ordered by ids only, so collation plays no part.
    // Joining sys.types on user_type_id = system_type_id yields the base system type of an alias type.
    private const string CatalogQuery =
        """
        SELECT t.[name] AS [TableName], c.[name] AS [ColumnName], ty.[name] AS [TypeName], c.[max_length] AS [MaxLength],
               CAST(COLLATIONPROPERTY(c.[collation_name], 'CodePage') AS int) AS [CodePage]
        FROM sys.tables AS t
        LEFT JOIN sys.columns AS c ON c.[object_id] = t.[object_id]
        LEFT JOIN sys.types AS ty ON ty.[user_type_id] = c.[system_type_id]
        WHERE t.[schema_id] = SCHEMA_ID(@schema)
        ORDER BY t.[object_id], c.[column_id]
        """;

    private static readonly PhysicalColumn NoPageTableColumn = new(ColumnStatus.NoPageTable, null, null, null);

    private static readonly PhysicalColumn AmbiguousColumn = new(ColumnStatus.Ambiguous, null, null, null);

    private static readonly Func<CatalogTable, string> TableNameOf = static table => table.Name;

    private static readonly Func<CatalogColumn, string> ColumnNameOf = static column => column.Name;

    /// <summary>
    /// Reads every table of schema <c>dbo</c> with its columns and their types, in one parameterised query.
    /// </summary>
    /// <param name="runner">The call's runner, which carries its transaction, timeout and cancellation token.</param>
    /// <returns>The catalog rows, ordered by table id, then column id.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="runner"/> is null.</exception>
    internal static async Task<IReadOnlyList<CatalogRow>> ReadCatalogAsync(SqlCommandRunner runner)
    {
        ArgumentNullException.ThrowIfNull(runner);

        var parameters = new DbParameters().AddText(SchemaParameter, SqlIdentifier.Schema, SysnameLength);
        var rows = await runner.QueryAsync<CatalogRowData>(CatalogQuery, parameters);

        var catalog = new CatalogRow[rows.Count];
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            catalog[i] = new CatalogRow(row.TableName, row.ColumnName, row.TypeName, row.MaxLength, row.CodePage);
        }

        return Array.AsReadOnly(catalog);
    }

    /// <summary>
    /// Resolves the base table, its key and stamp columns, every page table, every field's column and every
    /// code table of one form against the catalog rows. Pure and deterministic; it does no I/O.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><description>A name resolves to the catalog spelling of the one candidate equal to it ordinally,
    /// or, when none is, of the one candidate equal to it ignoring case. Two or more candidates on the step
    /// that decides are an ambiguity, which only a case-sensitive collation allows; the object is treated as
    /// missing and noted.</description></item>
    /// <item><description>The base table is <c>metaViews.Name</c>; a page table is <c>metaViews.Name</c>
    /// followed by <c>metaPages.PageId</c>, never <c>metaFields.DataTableName</c>, which holds the base-table
    /// name in the seeded metadata.</description></item>
    /// <item><description>Other forms claim their bases and pages by the same name matching. A page is unusable if
    /// another form claims its table in either role, or if the table has all required base-table columns. A base is
    /// unusable only for a conflicting base claim, not for a conflicting page claim.</description></item>
    /// <item><description>A field without a page gets <see cref="ColumnStatus.NotApplicable"/> because it has no page
    /// table to search; <see cref="FieldTypeMapper"/> determines system status by type name. A field whose page has no
    /// usable table gets <see cref="ColumnStatus.NoPageTable"/>; otherwise its name is matched among its page table's
    /// columns. A plain missing column is not noted; labels and groups have none by design.</description></item>
    /// <item><description>A resolved option source is not read and gets a field note if any form claims it as its
    /// base or page table, if it has a <c>GlobalRecordId</c> column, or if its catalog name does not start with
    /// <c>code</c> ignoring case.</description></item>
    /// </list>
    /// </remarks>
    /// <param name="catalog">The rows <see cref="ReadCatalogAsync"/> returned, or synthetic rows of that shape.</param>
    /// <param name="raw">The form's metadata; the incoming <see cref="RawField.Column"/> values are ignored.</param>
    /// <param name="otherForms">Forms that can claim tables; any entry with the current view id is ignored.</param>
    /// <returns>The resolution, with every field's column filled.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="catalog"/>, <paramref name="raw"/> or <paramref name="otherForms"/> is null.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="raw"/> lacks its view or a list, a list or the catalog holds a null entry, or another form
    /// lacks its page list.
    /// </exception>
    internal static SchemaResolution Resolve(
        IReadOnlyList<CatalogRow> catalog, RawFormMetadata raw, IReadOnlyList<FormTableNames> otherForms)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(raw);
        ArgumentNullException.ThrowIfNull(otherForms);
        if (raw.View is null || raw.Pages is null || raw.Fields is null)
        {
            throw new ArgumentException("The metadata must hold a view, a page list and a field list.", nameof(raw));
        }

        if (raw.Pages.Any(page => page is null) || raw.Fields.Any(field => field is null))
        {
            throw new ArgumentException("The page and field lists must not hold a null entry.", nameof(raw));
        }

        if (otherForms.Any(form => form is null || (form.ViewId != raw.View.ViewId && form.PageIds is null)))
        {
            throw new ArgumentException("The other forms must not hold a null entry or lack a page list.", nameof(otherForms));
        }

        var tables = new NameIndex<CatalogTable>(IndexCatalog(catalog), TableNameOf);
        var (baseClaims, tableClaims) = IndexClaims(tables, otherForms, raw.View.ViewId);
        var notes = new NoteList(raw.View.Name);

        var baseEntry = ResolveBaseTable(tables, raw.View.Name, baseClaims, notes);
        var baseColumns = new Dictionary<string, PhysicalColumn>(StringComparer.OrdinalIgnoreCase);
        if (baseEntry is not null)
        {
            ResolveBaseColumns(baseEntry, baseColumns, notes);
        }

        var pageTables = new Dictionary<int, CatalogTable>();
        var pages = ResolvePages(tables, raw, tableClaims, pageTables, notes);
        var fields = ResolveFields(raw.Fields, pageTables, notes);
        var codeTableClaims = IndexCodeTableClaims(tables, raw, tableClaims);
        var codeTables = ResolveCodeTables(tables, fields, codeTableClaims, notes);

        return new SchemaResolution(
            raw with { Fields = Array.AsReadOnly(fields) },
            baseEntry?.Name,
            new ReadOnlyDictionary<string, PhysicalColumn>(baseColumns),
            Array.AsReadOnly(pages),
            new ReadOnlyDictionary<int, CodeTableRef>(codeTables),
            notes.ToReadOnly());
    }

    // Use exact catalog spellings as keys: two ordinally distinct tables can coexist in the catalog.
    // Keep the first claim of either role for page diagnostics and the first base claim for base diagnostics.
    private static (Dictionary<string, string> Bases, Dictionary<string, TableClaim> All) IndexClaims(
        NameIndex<CatalogTable> tables, IReadOnlyList<FormTableNames> otherForms, int viewId)
    {
        var bases = new Dictionary<string, string>(StringComparer.Ordinal);
        var all = new Dictionary<string, TableClaim>(StringComparer.Ordinal);
        foreach (var form in otherForms.Where(form => form.ViewId != viewId).OrderBy(form => form.ViewId))
        {
            if (tables.Match(form.Name).Value is { } baseTable)
            {
                bases.TryAdd(baseTable.Name, form.Name);
                all.TryAdd(baseTable.Name, new TableClaim(form.Name, PageId: null));
            }

            foreach (var pageId in form.PageIds.Order())
            {
                if (tables.Match(form.Name + pageId.ToString(CultureInfo.InvariantCulture)).Value is { } pageTable)
                {
                    all.TryAdd(pageTable.Name, new TableClaim(form.Name, pageId));
                }
            }
        }

        return (bases, all);
    }

    private static Dictionary<string, TableClaim> IndexCodeTableClaims(
        NameIndex<CatalogTable> tables, RawFormMetadata raw, IReadOnlyDictionary<string, TableClaim> otherClaims)
    {
        // Keep this form's claims even when a conflict or an invalid layout makes a table unusable.
        var claims = new Dictionary<string, TableClaim>(StringComparer.Ordinal);
        var formName = raw.View.Name;
        if (tables.Match(formName).Value is { } baseTable)
        {
            claims.Add(baseTable.Name, new TableClaim(formName, PageId: null));
        }

        foreach (var page in raw.Pages)
        {
            if (tables.Match(formName + page.PageId.ToString(CultureInfo.InvariantCulture)).Value is { } pageTable)
            {
                claims.TryAdd(pageTable.Name, new TableClaim(formName, page.PageId));
            }
        }

        foreach (var (name, claim) in otherClaims)
        {
            claims.TryAdd(name, claim);
        }

        return claims;
    }

    private static CatalogTable? ResolveBaseTable(
        NameIndex<CatalogTable> tables, string formName, IReadOnlyDictionary<string, string> baseClaims, NoteList notes)
    {
        var match = tables.Match(formName);
        switch (match)
        {
            case { Value: { } table } when baseClaims.TryGetValue(table.Name, out var claimant):
                notes.Add(null, $"Base table {table.Name} is also the base table of form {claimant}; the form cannot be read.");
                return null;

            case { Value: { } table }:
                return table;

            case { Kind: MatchKind.Ambiguous }:
                notes.Add(null, $"Base table {formName} is ambiguous ignoring case; the form cannot be read.");
                return null;

            default:
                notes.Add(null, $"Base table {formName} was not found in schema dbo; the form cannot be read.");
                return null;
        }
    }

    private static void ResolveBaseColumns(
        CatalogTable baseTable, Dictionary<string, PhysicalColumn> baseColumns, NoteList notes)
    {
        foreach (var name in BaseColumnNames.Required)
        {
            var column = ResolveBaseColumn(baseTable, name, "the form cannot be read", notes);
            if (column is null)
            {
                continue;
            }

            baseColumns.Add(name, column);
            if (name == BaseColumnNames.RecStatus
                && !string.Equals(column.SqlTypeName, "smallint", StringComparison.OrdinalIgnoreCase))
            {
                var type = column.SqlTypeName ?? "of an unreported type";
                notes.Add(
                    null,
                    $"Column {column.CatalogName} of base table {baseTable.Name} is {type}, not smallint; "
                    + "it is kept and read as an integer.");
            }
        }

        foreach (var name in BaseColumnNames.Stamps)
        {
            var column = ResolveBaseColumn(baseTable, name, "that stamp is not written", notes);
            if (column is not null)
            {
                baseColumns.Add(name, column);
            }
        }
    }

    private static PhysicalColumn? ResolveBaseColumn(
        CatalogTable baseTable, string name, string consequence, NoteList notes)
    {
        var match = baseTable.Columns.Match(name);
        switch (match)
        {
            case { Value: { } column }:
                return Resolved(column);

            case { Kind: MatchKind.Ambiguous }:
                notes.Add(
                    null, $"Column {name} of base table {baseTable.Name} is ambiguous ignoring case; {consequence}.");
                return null;

            default:
                notes.Add(null, $"Base table {baseTable.Name} has no {name} column; {consequence}.");
                return null;
        }
    }

    private static ResolvedPage[] ResolvePages(
        NameIndex<CatalogTable> tables,
        RawFormMetadata raw,
        IReadOnlyDictionary<string, TableClaim> tableClaims,
        Dictionary<int, CatalogTable> pageTables,
        NoteList notes)
    {
        var pages = new ResolvedPage[raw.Pages.Count];
        for (var i = 0; i < pages.Length; i++)
        {
            var page = raw.Pages[i];
            var pageId = page.PageId.ToString(CultureInfo.InvariantCulture);
            var expected = raw.View.Name + pageId;
            const string LeftOut = "the page is left out of reads and writes";

            pages[i] = new ResolvedPage(page.PageId, page.Position, null, null);
            switch (tables.Match(expected))
            {
                case { Value: { } table }:
                    switch (table.Columns.Match(BaseColumnNames.GlobalRecordId))
                    {
                        case { Value: { } key }:
                            if (tableClaims.TryGetValue(table.Name, out var claim))
                            {
                                notes.Add(null, $"Page table {table.Name} for page {pageId} is also {claim.Role}; {LeftOut}.");
                                break;
                            }

                            // A table with the full base role is not a page, even when no view still claims it.
                            if (BaseColumnNames.Required.All(name => table.Columns.Match(name).Value is not null))
                            {
                                notes.Add(null, $"Page table {table.Name} for page {pageId} has the base-table columns "
                                    + $"UniqueKey, RecStatus, GlobalRecordId and FKEY; {LeftOut}.");
                                break;
                            }

                            pages[i] = new ResolvedPage(page.PageId, page.Position, table.Name, key.Name);
                            pageTables.TryAdd(page.PageId, table);
                            break;

                        case { Kind: MatchKind.Ambiguous }:
                            notes.Add(
                                null,
                                $"Column GlobalRecordId of page table {table.Name} is ambiguous ignoring case; "
                                + $"{LeftOut}.");
                            break;

                        default:
                            notes.Add(null, $"Page table {table.Name} has no GlobalRecordId column; {LeftOut}.");
                            break;
                    }

                    break;

                case { Kind: MatchKind.Ambiguous }:
                    notes.Add(
                        null,
                        $"Page table {expected} for page {pageId} is ambiguous ignoring case; {LeftOut}.");
                    break;

                default:
                    notes.Add(null, $"Page table {expected} for page {pageId} was not found in schema dbo; {LeftOut}.");
                    break;
            }
        }

        return pages;
    }

    private static RawField[] ResolveFields(
        IReadOnlyList<RawField> rawFields, Dictionary<int, CatalogTable> pageTables, NoteList notes)
    {
        var fields = new RawField[rawFields.Count];
        for (var i = 0; i < fields.Length; i++)
        {
            var field = rawFields[i];

            PhysicalColumn column;
            if (field.PageId is not int pageId)
            {
                column = PhysicalColumn.NotApplicable;
            }
            else if (!pageTables.TryGetValue(pageId, out var table))
            {
                column = NoPageTableColumn;
            }
            else
            {
                switch (table.Columns.Match(field.Name))
                {
                    case { Value: { } match }:
                        column = Resolved(match);
                        break;

                    case { Kind: MatchKind.Ambiguous }:
                        column = AmbiguousColumn;
                        notes.Add(
                            field.Name,
                            $"Column {field.Name} of page table {table.Name} is ambiguous ignoring case; "
                            + "it is left unresolved.");
                        break;

                    default:
                        column = PhysicalColumn.Missing;
                        break;
                }
            }

            fields[i] = field with { Column = column };
        }

        return fields;
    }

    private static Dictionary<int, CodeTableRef> ResolveCodeTables(
        NameIndex<CatalogTable> tables,
        RawField[] fields,
        IReadOnlyDictionary<string, TableClaim> tableClaims,
        NoteList notes)
    {
        const string NotRead = "its option list is not read";
        var codeTables = new Dictionary<int, CodeTableRef>();
        foreach (var field in fields)
        {
            if (string.IsNullOrWhiteSpace(field.SourceTableName) || string.IsNullOrWhiteSpace(field.TextColumnName))
            {
                continue;
            }

            // A plain missing code table is noted by the metadata reader, and only for legal-values fields,
            // the one type whose behaviour it changes.
            switch (tables.Match(field.SourceTableName))
            {
                case { Value: { } table }:
                    if (CodeSourceRejection(table, tableClaims) is { } reason)
                    {
                        notes.Add(field.Name, $"Source table {table.Name} of {field.Name} {reason}; {NotRead}.");
                        break;
                    }

                    switch (table.Columns.Match(field.TextColumnName))
                    {
                        case { Value: { } column }:
                            var reference = new CodeTableRef(table.Name, column.Name, column.TypeName ?? string.Empty);
                            codeTables.TryAdd(field.FieldId, reference);
                            break;

                        case { Kind: MatchKind.Ambiguous }:
                            notes.Add(
                                field.Name,
                                $"Column {field.TextColumnName} of code table {table.Name} for {field.Name} "
                                + $"is ambiguous ignoring case; {NotRead}.");
                            break;
                    }

                    break;

                case { Kind: MatchKind.Ambiguous }:
                    notes.Add(
                        field.Name,
                        $"Code table {field.SourceTableName} of {field.Name} is ambiguous ignoring case; {NotRead}.");
                    break;
            }
        }

        return codeTables;
    }

    private static string? CodeSourceRejection(CatalogTable table, IReadOnlyDictionary<string, TableClaim> tableClaims)
    {
        if (tableClaims.TryGetValue(table.Name, out var claim))
        {
            return $"is {claim.Role}, not a code table";
        }

        if (table.Columns.Match(BaseColumnNames.GlobalRecordId).Kind != MatchKind.Missing)
        {
            return $"has a {BaseColumnNames.GlobalRecordId} column, which marks a form data table";
        }

        return table.Name.StartsWith(CodeTablePrefix, StringComparison.OrdinalIgnoreCase)
            ? null
            : $"does not start with {CodeTablePrefix}, the Epi Info code-table prefix";
    }

    // Groups the rows by table, ordinally, keeping the catalog order of tables and of their columns.
    private static CatalogTable[] IndexCatalog(IReadOnlyList<CatalogRow> catalog)
    {
        var columnsByTable = new Dictionary<string, List<CatalogColumn>>(StringComparer.Ordinal);
        var tableOrder = new List<string>();
        foreach (var row in catalog)
        {
            if (row is null)
            {
                throw new ArgumentException("The catalog must not hold a null row.", nameof(catalog));
            }

            if (string.IsNullOrEmpty(row.TableName))
            {
                continue;
            }

            if (!columnsByTable.TryGetValue(row.TableName, out var columns))
            {
                columns = [];
                columnsByTable.Add(row.TableName, columns);
                tableOrder.Add(row.TableName);
            }

            if (!string.IsNullOrEmpty(row.ColumnName))
            {
                columns.Add(new CatalogColumn(row.ColumnName, row.TypeName, row.MaxLength, row.CodePage));
            }
        }

        return tableOrder
            .Select(name => new CatalogTable(name, new NameIndex<CatalogColumn>(columnsByTable[name], ColumnNameOf)))
            .ToArray();
    }

    private sealed class NameIndex<T> where T : class
    {
        private readonly Dictionary<string, (T First, int Count)> _ordinal = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (T First, int Count)> _ignoreCase = new(StringComparer.OrdinalIgnoreCase);

        public NameIndex(IReadOnlyList<T> candidates, Func<T, string> nameOf)
        {
            foreach (var candidate in candidates)
            {
                var name = nameOf(candidate);
                Add(_ordinal, name, candidate);
                Add(_ignoreCase, name, candidate);
            }
        }

        // Blank names miss. Look up the ordinal entry first, falling back to the case-insensitive index only
        // when it is absent. Exactly one candidate resolves; more than one is ambiguous.
        public NameMatch<T> Match(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)
                || (!_ordinal.TryGetValue(name, out var match) && !_ignoreCase.TryGetValue(name, out match)))
            {
                return default;
            }

            return match.Count == 1
                ? new NameMatch<T>(MatchKind.Resolved, match.First)
                : new NameMatch<T>(MatchKind.Ambiguous, null);
        }

        private static void Add(Dictionary<string, (T First, int Count)> index, string name, T candidate) =>
            index[name] = index.TryGetValue(name, out var existing)
                ? (existing.First, existing.Count + 1)
                : (candidate, 1);
    }

    private static PhysicalColumn Resolved(CatalogColumn column) =>
        new(
            ColumnStatus.Resolved,
            column.Name,
            column.TypeName,
            CharacterCapacity(column.TypeName, column.MaxLength),
            AnsiCodePage(column.TypeName, column.CodePage));

    private static int? AnsiCodePage(string? typeName, int? codePage)
    {
        if (!IsType(typeName, "char") && !IsType(typeName, "varchar") && !IsType(typeName, "text"))
        {
            return null;
        }

        // If the catalog has no usable ANSI code page, allow only the ASCII subset rather than guessing.
        return codePage is null or 0 ? AsciiCodePage : codePage;
    }

    // Halve sys.columns.max_length for bounded nchar and nvarchar to get UTF-16 code units, which the
    // length validator also counts (two per supplementary character). For bounded char and varchar,
    // keep the byte count: it counts characters only when each uses one byte in the column's code page.
    // Use -1 for unbounded nvarchar(max), varchar(max), ntext and text, regardless of the catalog length
    // for ntext and text. Return null for non-character types.
    private static int? CharacterCapacity(string? typeName, short? maxLength)
    {
        if (IsType(typeName, "nchar") || IsType(typeName, "nvarchar"))
        {
            return maxLength switch
            {
                -1 => -1,
                short bytes => bytes / 2,
                null => null,
            };
        }

        if (IsType(typeName, "char") || IsType(typeName, "varchar"))
        {
            return maxLength switch
            {
                -1 => -1,
                short bytes => bytes,
                null => null,
            };
        }

        return IsType(typeName, "ntext") || IsType(typeName, "text") ? -1 : null;
    }

    private static bool IsType(string? typeName, string expected) =>
        string.Equals(typeName, expected, StringComparison.OrdinalIgnoreCase);

    private enum MatchKind
    {
        Missing,
        Resolved,
        Ambiguous,
    }

    // Value is set exactly when Kind is Resolved; the default is a miss.
    private readonly record struct NameMatch<T>(MatchKind Kind, T? Value)
        where T : class;

    private sealed record CatalogColumn(string Name, string? TypeName, short? MaxLength, int? CodePage);

    private sealed record CatalogTable(string Name, NameIndex<CatalogColumn> Columns);

    // A null page id identifies a base claim.
    private readonly record struct TableClaim(string FormName, int? PageId)
    {
        public string Role => PageId is int pageId
            ? $"the page table for page {pageId.ToString(CultureInfo.InvariantCulture)} of form {FormName}"
            : $"the base table of form {FormName}";
    }

    // Dapper binds settable properties by column name, whatever the SQL type's exact CLR mapping.
    private sealed class CatalogRowData
    {
        public string TableName { get; set; } = string.Empty;

        public string? ColumnName { get; set; }

        public string? TypeName { get; set; }

        public short? MaxLength { get; set; }

        public int? CodePage { get; set; }
    }

    // Collects the "Seeded schema" findings of one form in the order they are found.
    private sealed class NoteList(string formName)
    {
        private readonly List<MetadataNote> _notes = [];

        public void Add(string? field, string message) =>
            _notes.Add(new MetadataNote(MetadataNote.SeededSchema, formName, field, message));

        public IReadOnlyList<MetadataNote> ToReadOnly() => _notes.AsReadOnly();
    }
}
