using System.Collections.ObjectModel;
using System.Data;
using System.Globalization;
using EpiInfo.Data.Sql;
using EpiInfo.Domain.Contracts;
using EpiInfo.Domain.Exceptions;
using EpiInfo.Domain.Metadata;

namespace EpiInfo.Data.Metadata;

/// <summary>
/// The metadata of one form as one store call read it: the definition the API returns, the physical schema
/// every statement of the call is built from, and the findings the run records in <c>docs/parity-notes.md</c>.
/// </summary>
/// <param name="Definition">
/// The form definition built by <see cref="FormDefinitionBuilder"/>, with
/// <see cref="FormDefinition.UnsupportedCheckCode"/> empty; the API's form service fills it.
/// </param>
/// <param name="Schema">The resolved tables and columns of the form, in catalog spellings.</param>
/// <param name="Notes">
/// The "Seeded schema" and "Field types" findings, in this order: the <c>metaFields.DataTableName</c> finding,
/// the physical-resolution findings, the code-table findings of this reader, then the builder's findings.
/// Every note names metadata or catalog objects, never a record value.
/// </param>
internal sealed record LoadedForm(FormDefinition Definition, FormSchema Schema, IReadOnlyList<MetadataNote> Notes);

/// <summary>
/// Reads the Epi Info metadata of the configured database (<c>metaViews</c>, <c>metaPages</c>,
/// <c>metaFields</c>, <c>metaFieldTypes</c> and the legal-values code tables) for one store call.
/// </summary>
/// <remarks>
/// <para>
/// This is the reading role of legacy <c>Epi.Core/Data/Services/MetadataDbProvider.cs</c>, re-expressed as
/// parameterised queries run through the call's <see cref="SqlCommandRunner"/>, which carries the call's
/// transaction, command timeout and cancellation token. Nothing here opens a connection, begins a transaction or
/// catches a provider exception: <see cref="SqlSession"/> owns all of that. Every statement only reads.
/// </para>
/// <para>
/// The form id is caller-supplied and always bound as an <see cref="DbType.Int32"/> parameter. The metadata
/// tables keep their fixed, quoted names. A code-table or column name reaches statement text only in the catalog
/// spelling <see cref="PhysicalSchema.Resolve"/> chose, written through <see cref="SqlIdentifier"/>. No form or
/// field is named in code: every rule reads the rows of the requested form.
/// </para>
/// <para>
/// Ordering, normalisation, the effective maximum length, option lists and grid columns belong to
/// <see cref="FormDefinitionBuilder"/>; this class reads rows and hands them over, each code list as the distinct
/// values of its query in the order returned. The class is stateless
/// and safe to call from any thread, with one runner per call.
/// </para>
/// </remarks>
internal static class MetadataReader
{
    private const string ViewIdParameter = "viewId";

    // The alias of the one column a code-table query returns, so the value is read under a fixed key whatever
    // the column's catalog spelling.
    private const string CodeValueColumn = "Value";

    private const string BaseTableMissing = "The form's base table was not found.";

    private const string ListFormsQuery =
        """
        SELECT v.[ViewId], v.[Name],
               (SELECT COUNT(*) FROM [dbo].[metaPages] AS p WHERE p.[ViewId] = v.[ViewId]) AS [PageCount]
        FROM [dbo].[metaViews] AS v
        ORDER BY v.[ViewId]
        """;

    // metaViews.CheckCode exists in the seeded schema and in the active legacy creator (C-01).
    private const string CheckCodeQuery =
        """
        SELECT [ViewId], [CheckCode]
        FROM [dbo].[metaViews]
        WHERE [ViewId] = @viewId
        """;

    private const string ViewQuery =
        """
        SELECT [ViewId], [Name]
        FROM [dbo].[metaViews]
        WHERE [ViewId] = @viewId
        """;

    private const string PagesQuery =
        """
        SELECT [PageId], [Name], [Position]
        FROM [dbo].[metaPages]
        WHERE [ViewId] = @viewId
        ORDER BY [Position], [PageId]
        """;

    // Rows without a PageId (the system rows UniqueKey, RecStatus and GlobalRecordId) are read too: the builder
    // leaves them out of the definition by type, and FormIndex still knows their names.
    private const string FieldsQuery =
        """
        SELECT f.[FieldId], f.[Name], f.[PromptText], f.[TabIndex], f.[PageId], ft.[Name] AS [FieldTypeName],
               f.[IsRequired], f.[IsReadOnly], f.[IsEncrypted], f.[MaxLength], f.[Lower], f.[Upper], f.[Pattern],
               f.[SourceTableName], f.[TextColumnName], f.[Sort], f.[List], f.[DataTableName]
        FROM [dbo].[metaFields] AS f
        INNER JOIN [dbo].[metaFieldTypes] AS ft ON ft.[FieldTypeId] = f.[FieldTypeId]
        WHERE f.[ViewId] = @viewId
        ORDER BY f.[FieldId]
        """;

    // The SQL Server types that cannot appear in ORDER BY as they are; a sorted code list orders by their text.
    private static readonly HashSet<string> UnsortableTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "ntext",
        "text",
        "xml",
    };

    /// <summary>Lists every form of the database, in <c>ViewId</c> order.</summary>
    /// <param name="runner">The call's runner.</param>
    /// <returns>One <see cref="FormSummary"/> per <c>metaViews</c> row, with its number of <c>metaPages</c> rows.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="runner"/> is null.</exception>
    internal static async Task<IReadOnlyList<FormSummary>> ListFormsAsync(SqlCommandRunner runner)
    {
        ArgumentNullException.ThrowIfNull(runner);

        var rows = await runner.QueryAsync<FormSummaryRow>(ListFormsQuery);

        var forms = new FormSummary[rows.Count];
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            forms[i] = new FormSummary(row.ViewId, row.Name ?? string.Empty, row.PageCount);
        }

        return Array.AsReadOnly(forms);
    }

    /// <summary>Reads the check-code program of one form from <c>metaViews.CheckCode</c>.</summary>
    /// <param name="runner">The call's runner.</param>
    /// <param name="viewId">The caller-supplied form id.</param>
    /// <returns>
    /// The program text exactly as stored, neither trimmed nor re-encoded, because diagnostic line numbers are
    /// 1-based lines of this text; null when the column is NULL, empty or white space only.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="runner"/> is null.</exception>
    /// <exception cref="FormNotFoundException"><paramref name="viewId"/> is not in <c>metaViews</c>.</exception>
    internal static async Task<string?> GetCheckCodeAsync(SqlCommandRunner runner, int viewId)
    {
        ArgumentNullException.ThrowIfNull(runner);

        var row = await runner.QuerySingleOrDefaultAsync<CheckCodeRow>(CheckCodeQuery, ViewIdParameters(viewId))
            ?? throw new FormNotFoundException(viewId);

        return string.IsNullOrWhiteSpace(row.CheckCode) ? null : row.CheckCode;
    }

    /// <summary>
    /// Reads the metadata of one form, resolves it against the catalog, and builds its definition and schema.
    /// </summary>
    /// <remarks>
    /// <list type="number">
    /// <item><description>The <c>metaViews</c> row; none means the form does not exist.</description></item>
    /// <item><description>The <c>metaPages</c> rows of the view, by <c>Position</c>, then <c>PageId</c>.</description></item>
    /// <item><description>Every <c>metaFields</c> row of the view joined to its <c>metaFieldTypes</c> name, system rows
    /// included, by <c>FieldId</c>. A NULL flag is false.</description></item>
    /// <item><description>The catalog of schema <c>dbo</c>, against which <see cref="PhysicalSchema.Resolve"/> finds the
    /// base table, the page tables, every field's column and every code table.</description></item>
    /// <item><description>The code list of each legal-values field (see
    /// <see cref="ReadCodeListsAsync"/>).</description></item>
    /// <item><description>The definition, from <see cref="FormDefinitionBuilder.Build"/>, and the schema, from
    /// <see cref="FormSchema.Create"/>.</description></item>
    /// </list>
    /// </remarks>
    /// <param name="runner">The call's runner.</param>
    /// <param name="viewId">The caller-supplied form id.</param>
    /// <returns>The definition, the schema and the metadata notes of the form.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="runner"/> is null.</exception>
    /// <exception cref="FormNotFoundException"><paramref name="viewId"/> is not in <c>metaViews</c>.</exception>
    /// <exception cref="InvalidOperationException">
    /// The base table, or one of its <c>UniqueKey</c>, <c>RecStatus</c>, <c>GlobalRecordId</c> and <c>FKEY</c>
    /// columns, was not found; the API answers 500.
    /// </exception>
    internal static async Task<LoadedForm> LoadAsync(SqlCommandRunner runner, int viewId)
    {
        ArgumentNullException.ThrowIfNull(runner);

        var viewRow = await runner.QuerySingleOrDefaultAsync<ViewRow>(ViewQuery, ViewIdParameters(viewId))
            ?? throw new FormNotFoundException(viewId);
        var view = new RawView(viewRow.ViewId, viewRow.Name ?? string.Empty);

        var pageRows = await runner.QueryAsync<PageRow>(PagesQuery, ViewIdParameters(viewId));
        var pages = new RawPage[pageRows.Count];
        for (var i = 0; i < pages.Length; i++)
        {
            var row = pageRows[i];
            pages[i] = new RawPage(row.PageId, row.Name ?? string.Empty, row.Position);
        }

        var fieldRows = await runner.QueryAsync<FieldRow>(FieldsQuery, ViewIdParameters(viewId));
        var fields = new RawField[fieldRows.Count];
        for (var i = 0; i < fields.Length; i++)
        {
            fields[i] = ToRawField(fieldRows[i]);
        }

        var raw = new RawFormMetadata(view, Array.AsReadOnly(pages), Array.AsReadOnly(fields));

        var catalog = await PhysicalSchema.ReadCatalogAsync(runner);
        var resolution = PhysicalSchema.Resolve(catalog, raw);
        if (resolution.BaseTable is null)
        {
            throw new InvalidOperationException(BaseTableMissing);
        }

        var codeListNotes = new List<MetadataNote>();
        var withCodeLists = await ReadCodeListsAsync(runner, resolution, codeListNotes);

        var result = FormDefinitionBuilder.Build(withCodeLists);
        var schema = FormSchema.Create(result.Definition, resolution);

        var notes = new List<MetadataNote>();
        if (DataTableNameNote(view, fieldRows) is { } dataTableNote)
        {
            notes.Add(dataTableNote);
        }

        notes.AddRange(resolution.Notes);
        notes.AddRange(codeListNotes);
        notes.AddRange(result.Notes);

        return new LoadedForm(result.Definition, schema, notes.AsReadOnly());
    }

    /// <summary>
    /// Reads the code list of every legal-values field whose code table resolved, and gives every other
    /// legal-values field an empty list.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Legacy displays and stores the <c>TextColumnName</c> values of <c>SourceTableName</c>
    /// (<c>ControlFactory.GetControls(TableBasedDropDownField)</c>), keeps the first occurrence of each value
    /// (<c>TableBasedDropDownField.GetDisplayTable</c>, <c>DataView.ToTable(true, ...)</c>) and reads the code table
    /// with no <c>ORDER BY</c> (<c>MetadataDbProvider.GetCodeTableData</c>), sorting only when <c>Sort</c> is set.
    /// Here the query adds <c>ORDER BY</c> exactly when <c>Sort</c> is true; otherwise no order is promised, by
    /// legacy or by this store.
    /// </para>
    /// <para>
    /// Only fields that <see cref="FieldTypeMapper"/> types as legal values get a list; every other field,
    /// <c>Comment Legal</c> text fields included (C-20), keeps a null list.
    /// </para>
    /// </remarks>
    /// <param name="runner">The call's runner.</param>
    /// <param name="resolution">The physical resolution of the form, whose fields carry their resolved columns.</param>
    /// <param name="notes">Receives one note per legal-values field whose code table was not found.</param>
    /// <returns>The resolved metadata with each legal-values field's <see cref="RawField.CodeList"/> set.</returns>
    private static async Task<RawFormMetadata> ReadCodeListsAsync(
        SqlCommandRunner runner, SchemaResolution resolution, List<MetadataNote> notes)
    {
        var raw = resolution.Raw;
        var formName = raw.View.Name;

        // A legal-values field always has a resolved column (an unresolved one demotes it to unsupported), so a
        // resolution note naming such a field can only report its ambiguous code table, which needs no second note.
        var notedFields = resolution.Notes
            .Where(note => note.Field is not null)
            .Select(note => note.Field!)
            .ToHashSet(StringComparer.Ordinal);

        var fields = new RawField[raw.Fields.Count];
        for (var i = 0; i < fields.Length; i++)
        {
            var field = raw.Fields[i];
            if (FieldTypeMapper.Map(field).Type != FieldType.LegalValues)
            {
                fields[i] = field;
                continue;
            }

            IReadOnlyList<string> codeList;
            if (resolution.CodeTables.TryGetValue(field.FieldId, out var codeTable))
            {
                codeList = await ReadCodeListAsync(runner, codeTable, field.Sort);
            }
            else
            {
                codeList = ReadOnlyCollection<string>.Empty;
                if (!notedFields.Contains(field.Name))
                {
                    notes.Add(new MetadataNote(MetadataNote.SeededSchema, formName, field.Name, CodeTableMissing(field)));
                }
            }

            fields[i] = field with { CodeList = codeList };
        }

        return raw with { Fields = Array.AsReadOnly(fields) };
    }

    /// <summary>Reads one code list in the order the query returns it.</summary>
    /// <param name="runner">The call's runner.</param>
    /// <param name="codeTable">The code table and column, in catalog spellings.</param>
    /// <param name="sort">True when the field's <c>Sort</c> flag asks for the list in column order.</param>
    /// <returns>
    /// The first occurrence of each non-null value, as invariant text, compared ordinally so case variants stay
    /// distinct. A NULL entry is dropped: the client's select already offers the empty choice, which stores NULL.
    /// </returns>
    private static async Task<IReadOnlyList<string>> ReadCodeListAsync(
        SqlCommandRunner runner, CodeTableRef codeTable, bool sort)
    {
        var column = SqlIdentifier.Quote(codeTable.Column);
        var sql = $"SELECT {column} AS {SqlIdentifier.Quote(CodeValueColumn)} FROM {SqlIdentifier.Table(codeTable.Table)}";
        if (sort)
        {
            var orderKey = UnsortableTypes.Contains(codeTable.SqlTypeName) ? $"CONVERT(nvarchar(max), {column})" : column;
            sql += $" ORDER BY {orderKey}";
        }

        var rows = await runner.QueryRowsAsync(sql);

        // The store's reader keeps the first occurrence of each value, as legacy's DataView.ToTable(true, ...)
        // did, so CodeList arrives distinct; FormDefinitionBuilder's own ordinal pass then leaves it unchanged.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var values = new List<string>(rows.Count);
        foreach (var row in rows)
        {
            if (row[CodeValueColumn] is not { } value)
            {
                continue;
            }

            var text = Convert.ToString(value, CultureInfo.InvariantCulture);
            if (text is not null && seen.Add(text))
            {
                values.Add(text);
            }
        }

        return values.AsReadOnly();
    }

    private static string CodeTableMissing(RawField field) =>
        string.IsNullOrWhiteSpace(field.SourceTableName) || string.IsNullOrWhiteSpace(field.TextColumnName)
            ? $"Legal-values field {field.Name} names no code table and column; the option list is empty."
            : $"Legal-values code table {field.SourceTableName}.{field.TextColumnName} was not found; "
              + "the option list is empty.";

    // C-23: page tables are located as metaViews.Name followed by metaPages.PageId, never by
    // metaFields.DataTableName, which holds the base-table name in the seeded metadata. The first differing
    // value, in FieldId order, is named once per form.
    private static MetadataNote? DataTableNameNote(RawView view, IReadOnlyList<FieldRow> rows)
    {
        foreach (var row in rows)
        {
            if (row.PageId is not int pageId || string.IsNullOrWhiteSpace(row.DataTableName))
            {
                continue;
            }

            var pageTable = view.Name + pageId.ToString(CultureInfo.InvariantCulture);
            if (!string.Equals(row.DataTableName, pageTable, StringComparison.OrdinalIgnoreCase))
            {
                return new MetadataNote(
                    MetadataNote.SeededSchema,
                    view.Name,
                    null,
                    $"metaFields.DataTableName holds {row.DataTableName} rather than the page table {pageTable}; "
                    + "page tables are located as the form name followed by the PageId.");
            }
        }

        return null;
    }

    // The column is a placeholder: PhysicalSchema.Resolve ignores it and fills the resolved one.
    private static RawField ToRawField(FieldRow row) =>
        new(
            row.FieldId,
            row.Name ?? string.Empty,
            row.PromptText,
            row.TabIndex,
            row.PageId,
            row.FieldTypeName ?? string.Empty,
            row.IsRequired ?? false,
            row.IsReadOnly ?? false,
            row.IsEncrypted ?? false,
            row.MaxLength,
            row.Lower,
            row.Upper,
            row.Pattern,
            row.SourceTableName,
            row.TextColumnName,
            row.Sort ?? false,
            row.List,
            PhysicalColumn.NotApplicable,
            CodeList: null);

    // A parameter set belongs to one command, so each statement gets its own.
    private static DbParameters ViewIdParameters(int viewId) =>
        new DbParameters().Add(ViewIdParameter, viewId, DbType.Int32);

    // Dapper binds settable properties by column name. The types are those of the seeded metadata schema
    // (testdata/sql/01_metadata_schema.sql); every string is nullable so that a NULL never lands in a
    // non-nullable member, and every bit is nullable because NULL means false.
    private sealed class FormSummaryRow
    {
        public int ViewId { get; set; }

        public string? Name { get; set; }

        public int PageCount { get; set; }
    }

    private sealed class CheckCodeRow
    {
        public int ViewId { get; set; }

        public string? CheckCode { get; set; }
    }

    private sealed class ViewRow
    {
        public int ViewId { get; set; }

        public string? Name { get; set; }
    }

    private sealed class PageRow
    {
        public int PageId { get; set; }

        public string? Name { get; set; }

        public short Position { get; set; }
    }

    private sealed class FieldRow
    {
        public int FieldId { get; set; }

        public string? Name { get; set; }

        public string? PromptText { get; set; }

        public decimal? TabIndex { get; set; }

        public int? PageId { get; set; }

        public string? FieldTypeName { get; set; }

        public bool? IsRequired { get; set; }

        public bool? IsReadOnly { get; set; }

        public bool? IsEncrypted { get; set; }

        public short? MaxLength { get; set; }

        public string? Lower { get; set; }

        public string? Upper { get; set; }

        public string? Pattern { get; set; }

        public string? SourceTableName { get; set; }

        public string? TextColumnName { get; set; }

        public bool? Sort { get; set; }

        public string? List { get; set; }

        public string? DataTableName { get; set; }
    }
}
