using System.Data;
using System.Globalization;
using System.Text;
using EpiInfo.Data.Metadata;
using EpiInfo.Data.Sql;
using EpiInfo.Domain.Contracts;
using EpiInfo.Domain.Search;

namespace EpiInfo.Data.Search;

/// <summary>The two statements of one search and the operands the second one binds.</summary>
/// <param name="CountText">
/// Statement 1: the count of the base rows of the searched set. Its value is discarded; it reads only the base
/// table, so under Serializable it takes that set's shared and range locks before any page table is read.
/// It references no parameter.
/// </param>
/// <param name="QueryText">
/// Statement 2: the matching records with their positions, the match total and the grid columns.
/// </param>
/// <param name="Parameters">The criterion operands of <paramref name="QueryText"/>, named <c>c&lt;i&gt;</c>.</param>
internal sealed record SearchStatement(string CountText, string QueryText, DbParameters Parameters);

/// <summary>
/// Builds and runs the parameterised find-record search over a form's base and page tables: the store side of
/// <c>IDataStore.SearchAsync</c>.
/// </summary>
/// <remarks>
/// <para>
/// The criteria arrive validated by the API's <c>SearchCriteriaValidator</c>: stored field names of data fields,
/// each field once, and values that parse. Their raw values are parsed again here with
/// <see cref="SearchCriterionParser.ParseValidated"/>, the one parser both sides share, so the API and the store
/// can never read a criterion differently. A criterion that fails here is a programming error (500).
/// </para>
/// <para>
/// Every identifier comes from the <see cref="FormSchema"/>, whose catalog spellings the physical-schema
/// resolution chose, and every fragment the record reader shares (joins, status rule, grid projection) is that
/// class's. Every operand is a bound parameter; statement text holds only quoted identifiers, aliases, keywords
/// and parameter references. No case folding is applied, so case follows the column collation.
/// </para>
/// <para>
/// Legacy <c>CollectedDataProvider.GetSearchRecords</c> differs deliberately: it always kept
/// <c>RecStatus &gt; 0</c> rows only, removed the current record from its own results, split <c>" or "</c>
/// values in OR groups, wrote wildcard and number operands as literals, kept only records with a row on every
/// joined page, and fetched the matches again with a literal <c>IN (...)</c> list. Here the set follows <c>includeDeleted</c>,
/// no record is removed, a criterion is one predicate, everything is bound, pages are left-joined so a missing
/// page row still matches <c>IS NULL</c>, and one statement projects the grid columns.
/// </para>
/// <para>
/// The class is stateless and writes no log entry. No exception message here quotes a criterion value.
/// </para>
/// </remarks>
internal static class SearchQueryBuilder
{
    /// <summary>The largest number of items a search returns; a larger total sets <c>truncated</c>.</summary>
    internal const int MaxResults = 200;

    // Fixed aliases of the two statements: the base table inside the CTE, and the CTE itself.
    private const string BaseAlias = "b";

    private const string SetAlias = "s";

    // Fixed result names of the CTE and of statement 2. The grid columns are named f<Index> by
    // FormSchema.SelectList, so no field name can collide with these.
    private const string UniqueKeyName = "UniqueKey";

    private const string RecStatusName = "RecStatus";

    private const string GlobalRecordIdName = "GlobalRecordId";

    private const string PositionName = "Position";

    private const string TotalName = "Total";

    private const string OperandPrefix = "c";

    /// <summary>Builds the statements of one search; pure, with no I/O.</summary>
    /// <remarks>
    /// <para>
    /// Statement 2 combines one predicate per criterion with <c>AND</c> in <see cref="SchemaField.Index"/>
    /// order so equivalent criteria lists share the same statement text:
    /// </para>
    /// <code>
    /// WITH s AS (
    ///   SELECT [base columns], ROW_NUMBER() OVER (ORDER BY b.[UniqueKey]) AS [Position]
    ///   FROM [dbo].[base] AS b WHERE [status rule]
    /// )
    /// SELECT TOP (200) s.[GlobalRecordId], s.[UniqueKey], s.[RecStatus], s.[Position], COUNT(*) OVER () AS [Total], [grid]
    /// FROM s LEFT JOIN [pages of the criterion and grid fields]
    /// WHERE [predicate c0] AND [predicate c1] ...
    /// ORDER BY s.[UniqueKey]
    /// </code>
    /// <para>
    /// Positions are numbered inside the CTE, before any criterion filters the set, so each is the record's
    /// ordinal in the set <paramref name="includeDeleted"/> chooses. Window functions are evaluated before
    /// <c>TOP</c>, so <c>Total</c> counts every match, including those past the cap.
    /// </para>
    /// <list type="table">
    /// <listheader><term>Operator</term><description>Predicate</description></listheader>
    /// <item><term><see cref="SearchOperator.IsNull"/></term><description><c>col IS NULL</c>; no parameter is
    /// bound, but the criterion's index is still used up.</description></item>
    /// <item><term>Comparisons</term><description><c>col = @cN</c>, <c>&lt;&gt;</c>, <c>&lt;</c>,
    /// <c>&lt;=</c>, <c>&gt;</c>, <c>&gt;=</c>.</description></item>
    /// <item><term><see cref="SearchOperator.Like"/></term><description><c>col LIKE @cN</c>, with no
    /// <c>ESCAPE</c> clause and no added wildcard.</description></item>
    /// <item><term><see cref="SearchOperator.Prefix255Equal"/></term><description><c>SUBSTRING(col, 1, 255) =
    /// SUBSTRING(@cN, 1, 255)</c>.</description></item>
    /// </list>
    /// <para>
    /// An <c>ntext</c> or <c>text</c> column admits no comparison operator, so a comparison or <c>LIKE</c> on one
    /// reads it through <c>CONVERT(nvarchar(max), col)</c>. <see cref="DbParameters.AddSearchOperand"/> chooses
    /// each operand's binding from its CLR type.
    /// </para>
    /// </remarks>
    /// <param name="schema">The resolved schema of the searched form.</param>
    /// <param name="criteria">The validated criteria, with stored field names and raw values.</param>
    /// <param name="includeDeleted">True to search every record; false for active records only.</param>
    /// <returns>The count statement, the search statement and its parameters.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="schema"/> or <paramref name="criteria"/> is null.</exception>
    /// <exception cref="ArgumentException">A criterion is null.</exception>
    /// <exception cref="InvalidOperationException">
    /// The criteria are empty, a criterion names no data field of the form, two criteria name one field ignoring
    /// case, a value does not parse, or a parsed criterion does not carry the operand its operator needs. The
    /// validator rejects each of these first, so reaching one is a programming error.
    /// </exception>
    internal static SearchStatement Build(FormSchema schema, IReadOnlyList<SearchCriterion> criteria, bool includeDeleted)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(criteria);

        if (criteria.Count == 0)
        {
            throw new InvalidOperationException("A search reached the store without criteria.");
        }

        var resolved = new List<(SchemaField Field, SearchCriterion Criterion)>(criteria.Count);
        var named = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < criteria.Count; i++)
        {
            var criterion = criteria[i]
                ?? throw new ArgumentException("A search criterion must not be null.", nameof(criteria));

            if (criterion.Field is null || !schema.TryGetField(criterion.Field, out var field))
            {
                throw new InvalidOperationException("A search criterion names no data field of the form.");
            }

            if (!named.Add(field.Name))
            {
                throw new InvalidOperationException("Two search criteria name the same field.");
            }

            resolved.Add((field, criterion));
        }

        resolved.Sort(static (left, right) => left.Field.Index.CompareTo(right.Field.Index));

        var parameters = new DbParameters();
        var predicates = new List<string>(resolved.Count);
        var criterionFields = new List<SchemaField>(resolved.Count);
        for (var i = 0; i < resolved.Count; i++)
        {
            var (field, criterion) = resolved[i];
            var parsed = SearchCriterionParser.ParseValidated(field.FieldType, criterion.Value);
            var parameterName = OperandPrefix + i.ToString(CultureInfo.InvariantCulture);
            predicates.Add(Predicate(field, parsed, parameterName, parameters));
            criterionFields.Add(field);
        }

        return new SearchStatement(
            CountStatement(schema, includeDeleted),
            QueryStatement(schema, criterionFields, predicates, includeDeleted),
            parameters);
    }

    /// <summary>Runs one search in one Serializable transaction and maps its rows to the search response.</summary>
    /// <remarks>
    /// <para>
    /// The statements are built before the transaction begins, so a programming error opens none. Statement 1
    /// reads only the base table and holds its shared and range locks to the end: a write in progress on a row of
    /// the set makes it wait, and a later write or insert in the set's range waits on it, so the positions, the
    /// total and the values all come from one committed state.
    /// </para>
    /// <para>
    /// Failures are not caught here: <see cref="SqlSession"/> rolls back, classifies an availability failure as
    /// <c>DataStoreUnavailableException</c> (503) and lets every other exception through (500).
    /// </para>
    /// </remarks>
    /// <param name="runner">The call's runner, outside any transaction, carrying its timeout and token.</param>
    /// <param name="loaded">
    /// The form's resolved metadata, read on this call's connection or reused through <see cref="FormLoadScope"/>
    /// from an earlier store or permission call in the same request.
    /// </param>
    /// <param name="criteria">The validated criteria.</param>
    /// <param name="includeDeleted">True to search every record; false for active records only.</param>
    /// <returns>
    /// At most <see cref="MaxResults"/> items in <c>UniqueKey</c> order, the number of matches, and whether that
    /// number exceeds <see cref="MaxResults"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="runner"/> or <paramref name="loaded"/> is null.</exception>
    /// <exception cref="InvalidOperationException">
    /// <see cref="Build"/> rejects the criteria, or a result row lacks a column or holds a value it cannot hold.
    /// </exception>
    internal static async Task<SearchResponse> RunAsync(
        SqlCommandRunner runner,
        LoadedForm loaded,
        IReadOnlyList<SearchCriterion> criteria,
        bool includeDeleted)
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(loaded);

        var schema = loaded.Schema;
        var statement = Build(schema, criteria, includeDeleted);

        return await runner.InTransactionAsync(IsolationLevel.Serializable, async transaction =>
        {
            // Run for its locks only; the count of the whole set is not part of the response.
            await transaction.ExecuteScalarAsync<int>(statement.CountText);

            var rows = await transaction.QueryRowsAsync(statement.QueryText, statement.Parameters);

            // Rolled back, not committed: nothing was written, and an unconfirmed commit of a read must never
            // surface as the unknown save outcome that only a write's commit may report. Either way the
            // transaction ends and its locks are released.
            return TransactionResult.Rollback(ToResponse(schema, rows));
        });
    }

    private static string CountStatement(FormSchema schema, bool includeDeleted) =>
        schema.BaseCount(includeDeleted, BaseAlias);

    private static string QueryStatement(
        FormSchema schema,
        IReadOnlyList<SchemaField> criterionFields,
        IReadOnlyList<string> predicates,
        bool includeDeleted)
    {
        var uniqueKey = FormSchema.QualifiedColumn(BaseAlias, schema.UniqueKey);

        // Every page that holds a criterion or a grid field, each once, in page position order.
        var pages = schema.PagesFor(criterionFields.Concat(schema.GridFields));
        var gridColumns = FormSchema.SelectList(schema.GridFields);

        var sql = new StringBuilder();
        sql.Append("WITH ").Append(SetAlias).Append(" AS (\n");
        sql.Append("SELECT ")
            .Append(uniqueKey).Append(" AS ").Append(SqlIdentifier.Quote(UniqueKeyName)).Append(", ")
            .Append(FormSchema.QualifiedColumn(BaseAlias, schema.RecStatus))
            .Append(" AS ").Append(SqlIdentifier.Quote(RecStatusName)).Append(", ")
            .Append(FormSchema.QualifiedColumn(BaseAlias, schema.GlobalRecordId))
            .Append(" AS ").Append(SqlIdentifier.Quote(GlobalRecordIdName)).Append(", ")
            .Append("ROW_NUMBER() OVER (ORDER BY ").Append(uniqueKey).Append(") AS ")
            .Append(SqlIdentifier.Quote(PositionName)).Append('\n');
        sql.Append("FROM ").Append(schema.BaseRef).Append(" AS ").Append(BaseAlias).Append('\n');
        sql.Append("WHERE ").Append(schema.StatusPredicate(includeDeleted, BaseAlias)).Append('\n');
        sql.Append(")\n");

        sql.Append("SELECT TOP (").Append(MaxResults.ToString(CultureInfo.InvariantCulture)).Append(") ")
            .Append(SetColumn(GlobalRecordIdName)).Append(", ")
            .Append(SetColumn(UniqueKeyName)).Append(", ")
            .Append(SetColumn(RecStatusName)).Append(", ")
            .Append(SetColumn(PositionName)).Append(", ")
            .Append("COUNT(*) OVER () AS ").Append(SqlIdentifier.Quote(TotalName));
        if (gridColumns.Length > 0)
        {
            sql.Append(", ").Append(gridColumns);
        }

        sql.Append('\n');
        sql.Append("FROM ").Append(SetAlias).Append('\n');

        var joins = schema.PageJoins(pages, SetColumn(GlobalRecordIdName));
        if (joins.Length > 0)
        {
            sql.Append(joins).Append('\n');
        }

        sql.Append("WHERE ").Append(string.Join("\nAND ", predicates)).Append('\n');
        sql.Append("ORDER BY ").Append(SetColumn(UniqueKeyName));

        return sql.ToString();
    }

    private static string SetColumn(string name) => SetAlias + "." + SqlIdentifier.Quote(name);

    private static string Predicate(SchemaField field, ParsedCriterion parsed, string parameterName, DbParameters parameters)
    {
        var column = FormSchema.ColumnRef(field);

        if (parsed.Operator == SearchOperator.IsNull)
        {
            return parsed.Operand is null
                ? column + " IS NULL"
                : throw new InvalidOperationException("An empty search criterion carries an operand.");
        }

        var operand = parsed.Operand
            ?? throw new InvalidOperationException("A search criterion lacks the operand its operator needs.");

        if ((parsed.Operator is SearchOperator.Like or SearchOperator.Prefix255Equal) && operand is not string)
        {
            throw new InvalidOperationException("A text search criterion carries an operand that is not text.");
        }

        var reference = "@" + parameterName;
        var predicate = parsed.Operator switch
        {
            SearchOperator.Equal => Comparable(field, column) + " = " + reference,
            SearchOperator.NotEqual => Comparable(field, column) + " <> " + reference,
            SearchOperator.Less => Comparable(field, column) + " < " + reference,
            SearchOperator.LessOrEqual => Comparable(field, column) + " <= " + reference,
            SearchOperator.Greater => Comparable(field, column) + " > " + reference,
            SearchOperator.GreaterOrEqual => Comparable(field, column) + " >= " + reference,

            // The parser has already turned * into % and removed '. In SQL Server LIKE, %, _ and [ keep their
            // pattern meaning, but ? is literal even though it selects the parser's LIKE branch.
            // The pattern is bound whole, with no ESCAPE clause and no added wildcard.
            SearchOperator.Like => Comparable(field, column) + " LIKE " + reference,

            // SUBSTRING accepts ntext directly, so the multiline column needs no conversion.
            SearchOperator.Prefix255Equal => "SUBSTRING(" + column + ", 1, 255) = SUBSTRING(" + reference + ", 1, 255)",

            _ => throw new InvalidOperationException("A search criterion has an operator the store cannot render."),
        };

        parameters.AddSearchOperand(parameterName, operand);
        return predicate;
    }

    // ntext and text admit neither = nor the ordering operators, so such a column is read as nvarchar(max) for a
    // comparison; LIKE accepts it either way, and converting keeps one rule for both.
    private static string Comparable(SchemaField field, string column) =>
        IsLongText(field.Column.SqlTypeName) ? "CONVERT(nvarchar(max), " + column + ")" : column;

    private static bool IsLongText(string sqlTypeName) =>
        string.Equals(sqlTypeName, "ntext", StringComparison.OrdinalIgnoreCase)
        || string.Equals(sqlTypeName, "text", StringComparison.OrdinalIgnoreCase);

    private static SearchResponse ToResponse(FormSchema schema, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows)
    {
        var items = new List<SearchResult>(rows.Count);
        foreach (var row in rows)
        {
            var globalRecordId = RequiredValue(row, GlobalRecordIdName) as string
                ?? throw new InvalidOperationException("A matching record's id is not text.");

            items.Add(new SearchResult(
                globalRecordId,
                Convert.ToInt32(RequiredValue(row, UniqueKeyName), CultureInfo.InvariantCulture),
                FormSchema.ReadRecStatus(Value(row, RecStatusName)),

                // ROW_NUMBER is bigint; a position beyond the int range cannot occur in a table keyed by int.
                checked((int)Convert.ToInt64(RequiredValue(row, PositionName), CultureInfo.InvariantCulture)),
                FormSchema.ProjectValues(row, schema.GridFields)));
        }

        // Every row carries the same window total; no row means no match, so 0 is exact.
        var total = rows.Count == 0
            ? 0
            : Convert.ToInt32(RequiredValue(rows[0], TotalName), CultureInfo.InvariantCulture);

        return new SearchResponse(items.AsReadOnly(), total, total > MaxResults);
    }

    private static object? Value(IReadOnlyDictionary<string, object?> row, string name) =>
        row.TryGetValue(name, out var value)
            ? value
            : throw new InvalidOperationException("A search result row lacks one of its fixed columns.");

    private static object RequiredValue(IReadOnlyDictionary<string, object?> row, string name) =>
        Value(row, name) ?? throw new InvalidOperationException("A search result row holds NULL in a key column.");
}
