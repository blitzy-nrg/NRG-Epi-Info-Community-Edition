using System.Data;
using System.Globalization;
using EpiInfo.Data.Sql;
using EpiInfo.Domain.Contracts;
using EpiInfo.Domain.Exceptions;
using EpiInfo.Domain.Metadata;

namespace EpiInfo.Data.Metadata;

/// <summary>
/// The metadata from one form load: the definition the API returns, the physical schema used to build SQL,
/// and the findings the run records in <c>docs/parity-notes.md</c>.
/// </summary>
/// <param name="Definition">
/// The form definition built by <see cref="FormDefinitionBuilder"/>, with
/// <see cref="FormDefinition.UnsupportedCheckCode"/> empty; the API's form service fills it.
/// A structural load has empty legal-values options and does not serve this definition to callers;
/// record and permission operations use the schema instead.
/// </param>
/// <param name="Schema">The resolved tables and columns of the form, in catalog spellings.</param>
/// <param name="Notes">
/// The "Seeded schema" and "Field types" findings, in this order: the <c>metaFields.DataTableName</c> finding,
/// the physical-resolution findings, the code-table findings of this reader, then the builder's findings.
/// Every note names metadata or catalog objects, never a record value.
/// </param>
/// <param name="OptionsRead">True for a full load, which reads options from every resolved legal-values source.</param>
internal sealed record LoadedForm(
    FormDefinition Definition, FormSchema Schema, IReadOnlyList<MetadataNote> Notes, bool OptionsRead);

/// <summary>Shares resolved form metadata between data store and permission calls in one API request.</summary>
/// <remarks>The scope holds metadata only, not SQL connections, transactions or permission results.</remarks>
public sealed class FormLoadScope : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<int, LoadedForm> _forms = new();

    /// <summary>Returns the request's form metadata, reading it on the caller's connection when needed.</summary>
    /// <param name="runner">The calling store or permission call's runner, used only when a load is needed.</param>
    /// <param name="viewId">The caller-supplied form id.</param>
    /// <param name="requireOptions">True when the caller needs legal-values options (a full load).</param>
    /// <returns>The cached load when it suffices; otherwise a new full or structural load, which is kept.</returns>
    internal Task<LoadedForm> GetAsync(SqlCommandRunner runner, int viewId, bool requireOptions) =>
        GetAsync(viewId, requireOptions, () => requireOptions
            ? MetadataReader.LoadAsync(runner, viewId)
            : MetadataReader.LoadStructureAsync(runner, viewId), runner.Token);

    /// <summary>Applies the reuse rule with the given loader.</summary>
    /// <param name="viewId">The caller-supplied form id.</param>
    /// <param name="requireOptions">True when only a full load satisfies the caller.</param>
    /// <param name="load">Reads the form; called only when no sufficient entry is held.</param>
    /// <param name="ct">Cancels the wait and discards a load that completes after cancellation.</param>
    /// <returns>
    /// The held entry when it exists and, if <paramref name="requireOptions"/> is true, read options; otherwise the
    /// result of <paramref name="load"/>, which replaces the held entry.
    /// A failed or cancelled load is not cached, and any entry already held remains.
    /// </returns>
    internal async Task<LoadedForm> GetAsync(
        int viewId, bool requireOptions, Func<Task<LoadedForm>> load, CancellationToken ct)
    {
        // Serialize loads so overlapping callers reuse the completed result, not a task tied to another token.
        await _gate.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (_forms.TryGetValue(viewId, out var form) && (!requireOptions || form.OptionsRead))
            {
                return form;
            }

            form = await load();
            ct.ThrowIfCancellationRequested();
            _forms[viewId] = form;
            return form;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Disposes the scope after its callers have finished.</summary>
    public void Dispose() => _gate.Dispose();
}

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
/// field is named in code: form loads read the rows of the requested form, plus the other forms' names and
/// page ids to check table ownership.
/// </para>
/// <para>
/// The builder owns page and field ordering, normalisation, effective maximum length and grid columns.
/// The reader owns legal-values code lists: a full load reads their distinct texts in query order in one batch;
/// a structural load does not read them. <see cref="FormDefinitionBuilder"/> projects the texts into options.
/// The class is stateless and safe to call from any thread, with one runner per call.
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
    // Use a non-supplementary-character collation so LEFT counts UTF-16 code units even on an SC database.
    private const string CheckCodeQuery =
        """
        SELECT [ViewId], LEFT(CONVERT(nvarchar(max), [CheckCode]) COLLATE Latin1_General_100_BIN2, @maxLength) AS [CheckCode]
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

    private const string OtherFormTableNamesQuery =
        """
        SELECT v.[ViewId], v.[Name], p.[PageId]
        FROM [dbo].[metaViews] AS v
        LEFT JOIN [dbo].[metaPages] AS p ON p.[ViewId] = v.[ViewId]
        WHERE v.[ViewId] <> @viewId
        ORDER BY v.[ViewId], p.[PageId]
        """;

    // These types cannot be ordered directly, but a sorted code list can order by their text.
    private static readonly HashSet<string> TextOrderTypes = new(StringComparer.OrdinalIgnoreCase)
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
    /// For text within the length limit, the program text exactly as stored, neither trimmed nor re-encoded, because
    /// diagnostic line numbers are 1-based lines of this text; null when the column is NULL, empty or white space only.
    /// An oversized program is returned as a prefix one code unit longer than
    /// <see cref="CheckCodeLimits.MaxProgramLength"/>, even when that prefix is blank, so it is rejected rather than
    /// executed.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="runner"/> is null.</exception>
    /// <exception cref="FormNotFoundException"><paramref name="viewId"/> is not in <c>metaViews</c>.</exception>
    internal static async Task<string?> GetCheckCodeAsync(SqlCommandRunner runner, int viewId)
    {
        ArgumentNullException.ThrowIfNull(runner);

        var parameters = ViewIdParameters(viewId).Add("maxLength", CheckCodeLimits.MaxProgramLength + 1, DbType.Int32);
        var row = await runner.QuerySingleOrDefaultAsync<CheckCodeRow>(CheckCodeQuery, parameters)
            ?? throw new FormNotFoundException(viewId);

        var program = row.CheckCode;
        return CheckCodeLimits.IsTooLong(program) || !string.IsNullOrWhiteSpace(program) ? program : null;
    }

    /// <summary>
    /// Loads a form's definition and schema, including legal-values options from resolved code tables.
    /// </summary>
    /// <remarks>
    /// The full and structural loads share these steps. Only the full load reads the code-table batch.
    /// <list type="number">
    /// <item><description>The <c>metaViews</c> row; none means the form does not exist.</description></item>
    /// <item><description>The <c>metaPages</c> rows of the view, by <c>Position</c>, then <c>PageId</c>.</description></item>
    /// <item><description>Every <c>metaFields</c> row of the view joined to its <c>metaFieldTypes</c> name, system rows
    /// included, by <c>FieldId</c>. A NULL flag is false.</description></item>
    /// <item><description>The other forms' <c>metaViews.Name</c> and <c>metaPages.PageId</c> values, including
    /// forms with no pages, for the table ownership check.</description></item>
    /// <item><description>The catalog of schema <c>dbo</c>, against which <see cref="PhysicalSchema.Resolve"/> checks
    /// table ownership and finds the base table, the page tables, every field's column and every code table.</description></item>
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
    /// The base table did not resolve, another form claims it as its base, or one of its <c>UniqueKey</c>,
    /// <c>RecStatus</c>, <c>GlobalRecordId</c> and <c>FKEY</c> columns did not resolve; the API answers 500.
    /// </exception>
    internal static Task<LoadedForm> LoadAsync(SqlCommandRunner runner, int viewId) =>
        LoadCoreAsync(runner, viewId, readOptions: true);

    /// <summary>Loads the same form structure as <see cref="LoadAsync"/> without reading any code table.</summary>
    /// <param name="runner">The call's runner.</param>
    /// <param name="viewId">The caller-supplied form id.</param>
    /// <returns>The schema with an internal definition whose legal-values options are empty.</returns>
    internal static Task<LoadedForm> LoadStructureAsync(SqlCommandRunner runner, int viewId) =>
        LoadCoreAsync(runner, viewId, readOptions: false);

    private static async Task<LoadedForm> LoadCoreAsync(SqlCommandRunner runner, int viewId, bool readOptions)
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

        var otherFormRows = await runner.QueryAsync<FormTableNameRow>(OtherFormTableNamesQuery, ViewIdParameters(viewId));
        var otherForms = otherFormRows.GroupBy(row => row.ViewId)
            .Select(group => new FormTableNames(
                group.Key,
                group.First().Name ?? string.Empty,
                group.Where(row => row.PageId.HasValue).Select(row => row.PageId.GetValueOrDefault()).ToArray()))
            .ToArray();

        var catalog = await PhysicalSchema.ReadCatalogAsync(runner);
        var resolution = PhysicalSchema.Resolve(catalog, raw, otherForms);
        if (resolution.BaseTable is null)
        {
            throw new InvalidOperationException(BaseTableMissing);
        }

        var codeListNotes = new List<MetadataNote>();
        var resolvedMetadata = readOptions
            ? await ReadCodeListsAsync(runner, resolution, codeListNotes)
            : resolution.Raw;

        var result = FormDefinitionBuilder.Build(resolvedMetadata);
        var schema = FormSchema.Create(result.Definition, resolution);

        var notes = new List<MetadataNote>();
        if (DataTableNameNote(view, fieldRows) is { } dataTableNote)
        {
            notes.Add(dataTableNote);
        }

        notes.AddRange(resolution.Notes);
        notes.AddRange(codeListNotes);
        notes.AddRange(result.Notes);

        return new LoadedForm(result.Definition, schema, notes.AsReadOnly(), OptionsRead: readOptions);
    }

    /// <summary>
    /// Reads legal values in one batch, with one query and one list per distinct pair of resolved source and
    /// <c>Sort</c> flag. Fields with the same pair share the list.
    /// </summary>
    /// <remarks>
    /// Only fields that <see cref="FieldTypeMapper"/> types as legal values get code lists. Unresolved sources
    /// leave the list null; a resolved source returning no rows produces an empty list.
    /// </remarks>
    /// <param name="runner">The call's runner.</param>
    /// <param name="resolution">The physical resolution of the form, whose fields carry their resolved columns.</param>
    /// <param name="notes">Receives notes about unresolved sources and columns that cannot be ordered.</param>
    /// <returns>The resolved metadata with each read field's <see cref="RawField.CodeList"/> set.</returns>
    private static async Task<RawFormMetadata> ReadCodeListsAsync(
        SqlCommandRunner runner, SchemaResolution resolution, List<MetadataNote> notes)
    {
        var raw = resolution.Raw;
        var formName = raw.View.Name;

        // A legal-values field has a resolved data column, so a resolution note naming it already explains an
        // ambiguous code source and needs no second cause note.
        var notedFields = resolution.Notes
            .Where(note => note.Field is not null)
            .Select(note => note.Field!)
            .ToHashSet(StringComparer.Ordinal);

        var sources = new List<(int FieldId, CodeTableRef CodeTable, bool Sort)>();
        foreach (var field in raw.Fields)
        {
            if (FieldTypeMapper.Map(field).Type != FieldType.LegalValues)
            {
                continue;
            }

            if (resolution.CodeTables.TryGetValue(field.FieldId, out var codeTable))
            {
                sources.Add((field.FieldId, codeTable, field.Sort));
                if (field.Sort && !CanOrderCodeList(codeTable.SqlTypeName))
                {
                    var type = codeTable.SqlTypeName.Length == 0 ? "an unreported SQL type" : $"SQL type {codeTable.SqlTypeName}";
                    notes.Add(new MetadataNote(
                        MetadataNote.FieldTypes, formName, field.Name,
                        $"Legal values of {field.Name} from {codeTable.Table}.{codeTable.Column} have {type} "
                        + "that cannot be ordered; the list is in query order."));
                }
            }
            else if (notedFields.Add(field.Name))
            {
                notes.Add(new MetadataNote(MetadataNote.SeededSchema, formName, field.Name, CodeTableMissing(field)));
            }
        }

        if (sources.Count == 0)
        {
            return raw;
        }

        var (sql, setByField, setCount) = BuildCodeListBatch(sources);
        var rowSets = await runner.QueryRowSetsAsync(sql);
        if (rowSets.Count != setCount)
        {
            throw new InvalidOperationException("The code-table batch returned an unexpected number of result sets.");
        }

        var lists = rowSets.Select(rows => ReadCodeValues(rows.Select(row => row[CodeValueColumn]))).ToArray();
        var fields = new RawField[raw.Fields.Count];
        for (var i = 0; i < fields.Length; i++)
        {
            var field = raw.Fields[i];
            fields[i] = setByField.TryGetValue(field.FieldId, out var index)
                ? field with { CodeList = lists[index] }
                : field;
        }

        return raw with { Fields = Array.AsReadOnly(fields) };
    }

    /// <summary>
    /// Builds a batch with one query per distinct pair of resolved source and <c>Sort</c> flag,
    /// in first-occurrence order.
    /// </summary>
    /// <param name="sources">The legal-values fields with resolved sources, in field order.</param>
    /// <returns>The statement text, each field's zero-based result-set index and the number of sets.</returns>
    internal static (string Sql, IReadOnlyDictionary<int, int> SetByField, int SetCount) BuildCodeListBatch(
        IEnumerable<(int FieldId, CodeTableRef CodeTable, bool Sort)> sources)
    {
        var statements = new List<string>();
        var setByField = new Dictionary<int, int>();
        // CodeTableRef equality compares the catalog spellings and type ordinally.
        foreach (var group in sources.GroupBy(source => (source.CodeTable, source.Sort)))
        {
            var index = statements.Count;
            statements.Add(BuildCodeListStatement(group.Key.CodeTable, group.Key.Sort));
            foreach (var source in group)
            {
                setByField.Add(source.FieldId, index);
            }
        }

        return (string.Join(";\n", statements), setByField, statements.Count);
    }

    /// <summary>Builds a query using only the resolved source and orders it when requested and possible.</summary>
    /// <param name="codeTable">The code table and column, in catalog spellings, with its SQL type.</param>
    /// <param name="sort">True when the field's <c>Sort</c> flag asks for the list in column order.</param>
    /// <returns>A select of the source column, with an order key for types SQL Server can sort.</returns>
    internal static string BuildCodeListStatement(CodeTableRef codeTable, bool sort)
    {
        var column = SqlIdentifier.Quote(codeTable.Column);
        var sql = $"SELECT {column} AS {SqlIdentifier.Quote(CodeValueColumn)} FROM {SqlIdentifier.Table(codeTable.Table)}";
        if (!sort || !CanOrderCodeList(codeTable.SqlTypeName))
        {
            return sql;
        }

        var orderKey = TextOrderTypes.Contains(codeTable.SqlTypeName) ? $"CONVERT(nvarchar(max), {column})" : column;
        return $"{sql} ORDER BY {orderKey}";
    }

    // The catalog type join can report no type name for a CLR column, which may not support ordering.
    private static bool CanOrderCodeList(string sqlTypeName) =>
        sqlTypeName.Length != 0 && !string.Equals(sqlTypeName, "image", StringComparison.OrdinalIgnoreCase);

    /// <summary>Keeps the first occurrence of each untrimmed invariant text, comparing ordinally.</summary>
    /// <param name="rows">The column values in result order; SQL NULL is represented as null.</param>
    /// <returns>The distinct texts in that order, with one blank entry for SQL NULL or empty text.</returns>
    internal static IReadOnlyList<string> ReadCodeValues(IEnumerable<object?> rows)
    {
        // Legacy DataView.ToTable(true, ...) kept the distinct NULL row as a blank choice.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var values = new List<string>();
        foreach (var value in rows)
        {
            var text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
            if (seen.Add(text))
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

    private sealed class FormTableNameRow
    {
        public int ViewId { get; set; }

        public string? Name { get; set; }

        public int? PageId { get; set; }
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
