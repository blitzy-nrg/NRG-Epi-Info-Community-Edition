using System.Globalization;
using System.Net;
using System.Text.Json;
using Dapper;
using EpiInfo.Api.Tests.Infrastructure;
using Microsoft.Data.SqlClient;
using Xunit;
using Xunit.Abstractions;

namespace EpiInfo.Api.Tests.Integration;

/// <summary>
/// SC-4 and DATA-01: every seeded record of each seeded form reads through the API with exactly the values its page
/// rows store, both record counts equal direct SQL, and loading every record leaves every stored column unchanged.
/// </summary>
/// <remarks>
/// <para>
/// The record set is the seeded set of <see cref="SeededRows"/>, taken from the seed scripts and first proved
/// complete in the database, so rows that other tests created stay outside it whatever the test order.
/// </para>
/// <para>
/// Expected values come from direct SQL through this class's own conversion, decided by each column's SQL type in
/// <c>sys.types</c> and never by <c>FieldValueCodec</c>. Table names come from <c>metaViews</c> and
/// <c>metaPages</c>, column names and types from the catalog, and every name is bracket-quoted.
/// </para>
/// <para>
/// The class only reads. It makes no table, temporary table or index, and it compares no total with a literal:
/// each count is read by direct SQL in the same test, which the serial collection keeps free of other writers.
/// </para>
/// </remarks>
[Collection(IntegrationCollection.Name)]
[Trait("Category", "Integration")]
public sealed class ReadEquivalenceTests
{
    // At most this many record reads are in flight at once on the host's one client.
    private const int MaxConcurrentReads = 4;

    private const string IsoDateFormat = "yyyy-MM-dd";
    private const string GlobalRecordIdColumn = "GlobalRecordId";
    private const string UniqueKeyColumn = "UniqueKey";
    private const string RecStatusColumn = "RecStatus";
    private const string DateFieldType = "date";

    private const string CatalogSql = """
        SELECT t.[name] AS [TableName], c.[name] AS [ColumnName], ty.[name] AS [TypeName]
        FROM sys.tables AS t
        JOIN sys.schemas AS s ON s.[schema_id] = t.[schema_id]
        JOIN sys.columns AS c ON c.[object_id] = t.[object_id]
        JOIN sys.types AS ty ON ty.[user_type_id] = c.[system_type_id]
        WHERE s.[name] = N'dbo'
        ORDER BY t.[name], c.[column_id]
        """;

    // Bounds one theory case: about 2,000 record reads and two full snapshots.
    private static readonly TimeSpan CaseTimeout = TimeSpan.FromMinutes(10);

    // Definition field types that have no column and therefore no entry in a record's values.
    private static readonly HashSet<string> NonDataFieldTypes = new(StringComparer.Ordinal)
    {
        "label",
        "group",
        "unsupported",
    };

    // Column types whose stored text the API returns as a JSON string.
    private static readonly HashSet<string> TextColumnTypes = new(StringComparer.Ordinal)
    {
        "nvarchar",
        "nchar",
        "varchar",
        "char",
        "ntext",
    };

    // Every column type this test can convert; a data field on any other type fails the test.
    private static readonly HashSet<string> MappedColumnTypes = new(TextColumnTypes, StringComparer.Ordinal)
    {
        "float",
        "real",
        "bit",
        "smallint",
        "datetime",
    };

    private readonly IntegrationFixture fixture;
    private readonly ITestOutputHelper output;

    public ReadEquivalenceTests(IntegrationFixture fixture, ITestOutputHelper output)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        ArgumentNullException.ThrowIfNull(output);
        this.fixture = fixture;
        this.output = output;
    }

    /// <summary>
    /// SC-4: for every seeded record of <paramref name="form"/>, <c>GET .../records/{globalRecordId}</c> answers 200
    /// with the stored key, status and data-field values; <c>count</c> equals the active rows and
    /// <c>count?includeDeleted=true</c> every row; and (DATA-01) every base and page column of the seeded set, save
    /// stamps and unsupported-field columns included, is the same after the reads as before them.
    /// </summary>
    /// <param name="form">The seeded form, in the casing of <c>metaViews.Name</c>.</param>
    [Theory]
    [InlineData("CaseReport")]
    [InlineData("FoodHistory")]
    public async Task EverySeededRecordReadsAsStoredAndNothingIsWritten(string form)
    {
        using var timeout = new CancellationTokenSource(CaseTimeout);
        var ct = timeout.Token;

        await using var connection = await fixture.Database.OpenAsync(ct);
        await SeededRows.AssertAllPresentAsync(connection, form, ct);

        var seeded = SeededRows.For(form);
        var seededIds = new HashSet<string>(seeded.Select(row => row.GlobalRecordId), StringComparer.Ordinal);

        var tables = await ReadFormTablesAsync(connection, form, ct);
        var before = await ReadSnapshotAsync(connection, tables, seededIds, ct);
        AssertSnapshotHoldsSeededSet(before, seeded);

        var reads = await ReadThroughApiAsync(connection, tables, seeded, ct);

        var valuesCompared = 0;
        for (var index = 0; index < seeded.Count; index++)
        {
            valuesCompared += AssertRecord(form, seeded[index], reads.Records[index], before, reads.Fields);
        }

        var after = await ReadSnapshotAsync(connection, tables, seededIds, ct);
        var columnsCompared = AssertUnchanged(tables, before, after, seeded);

        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"{form}: {seeded.Count} seeded records read through the API ({seeded.Count(row => row.RecStatus == 0)} " +
            $"deleted); {valuesCompared} values compared over {reads.Fields.Count} data fields; counts " +
            $"{reads.ActiveCount} active and {reads.AllCount} with deleted records, both equal to direct SQL; " +
            $"{columnsCompared} stored columns compared before and after the reads, 0 differences."));
    }

    // Starts the API on the test database, checks the counts, and reads every seeded record by id. The host is
    // disposed before the caller takes the after-snapshot, so no API work can still be running then.
    private static async Task<ApiReads> ReadThroughApiAsync(
        SqlConnection connection, FormTables tables, IReadOnlyList<SeededRow> seeded, CancellationToken ct)
    {
        await using var host = await ApiHost.StartAsync(new ApiHostOptions { Connection = ApiHostConnection.TestDatabase }, ct);
        var client = host.Client;

        var viewId = await ResolveViewIdAsync(client, tables.FormName, ct);
        Assert.True(
            viewId == tables.ViewId,
            $"GET /api/forms gives {tables.FormName} the viewId {viewId}; metaViews holds {tables.ViewId}");

        var metaFieldNames = await ReadMetaFieldNamesAsync(connection, viewId, ct);
        using var definition = await GetJsonAsync(client, Invariant($"/api/forms/{viewId}"), ct);
        var fields = ResolveDataFields(definition.RootElement, tables, metaFieldNames);

        // Each SQL count is read immediately before the API count it is compared with; the serial collection keeps
        // every other writer out between the two.
        var status = Quote(tables.Base.Require(RecStatusColumn).Name);
        var activeSql = await connection.ExecuteScalarAsync<int>(
            new CommandDefinition($"SELECT COUNT(*) FROM {tables.Base.Reference} WHERE {status} = 1", cancellationToken: ct));
        var activeApi = await GetCountAsync(client, Invariant($"/api/forms/{viewId}/records/count"), ct);
        var allSql = await connection.ExecuteScalarAsync<int>(
            new CommandDefinition($"SELECT COUNT(*) FROM {tables.Base.Reference}", cancellationToken: ct));
        var allApi = await GetCountAsync(client, Invariant($"/api/forms/{viewId}/records/count?includeDeleted=true"), ct);

        Assert.True(activeApi == activeSql, $"{tables.FormName} count is {activeApi}; direct SQL counts {activeSql} rows with RecStatus = 1");
        Assert.True(allApi == allSql, $"{tables.FormName} count?includeDeleted=true is {allApi}; direct SQL counts {allSql} rows");

        var records = await GetRecordsAsync(client, viewId, seeded, ct);
        return new ApiReads(fields, activeSql, allSql, records);
    }

    private static async Task<int> ResolveViewIdAsync(HttpClient client, string form, CancellationToken ct)
    {
        using var forms = await GetJsonAsync(client, "/api/forms", ct);
        Assert.True(forms.RootElement.ValueKind == JsonValueKind.Array, "GET /api/forms did not answer a JSON array");

        var matches = forms.RootElement.EnumerateArray()
            .Where(summary => string.Equals(summary.GetProperty("name").GetString(), form, StringComparison.Ordinal))
            .Select(summary => summary.GetProperty("viewId").GetInt32())
            .ToList();
        Assert.True(matches.Count == 1, $"GET /api/forms lists {form} {matches.Count} times");
        return matches[0];
    }

    private static async Task<int> GetCountAsync(HttpClient client, string path, CancellationToken ct)
    {
        using var count = await GetJsonAsync(client, path, ct);
        return count.RootElement.GetProperty("count").GetInt32();
    }

    private static async Task<JsonDocument> GetJsonAsync(HttpClient client, string path, CancellationToken ct)
    {
        using var response = await client.GetAsync(path, ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"GET {path} answered {(int)response.StatusCode}");
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
    }

    // Every seeded record by id, at most MaxConcurrentReads at a time over the one client. Responses are kept in
    // seed order and asserted afterwards, so the first failure reported is the same on every run.
    private static async Task<IReadOnlyList<RecordRead>> GetRecordsAsync(
        HttpClient client, int viewId, IReadOnlyList<SeededRow> seeded, CancellationToken ct)
    {
        var reads = new RecordRead[seeded.Count];
        var options = new ParallelOptions { MaxDegreeOfParallelism = MaxConcurrentReads, CancellationToken = ct };

        await Parallel.ForEachAsync(Enumerable.Range(0, seeded.Count), options, async (index, token) =>
        {
            var id = seeded[index].GlobalRecordId;
            var path = Invariant($"/api/forms/{viewId}/records/{Uri.EscapeDataString(id)}");
            using var response = await client.GetAsync(path, token);
            reads[index] = new RecordRead(response.StatusCode, await response.Content.ReadAsStringAsync(token));
        });

        return reads;
    }

    // The base table is metaViews.Name and each page table that name followed by its PageId, in metaPages.Position
    // order. Each name resolves to its catalog spelling, ordinally first and then ignoring case.
    private async Task<FormTables> ReadFormTablesAsync(SqlConnection connection, string form, CancellationToken ct)
    {
        var viewId = fixture.ViewIds[form];
        var name = await connection.QuerySingleAsync<string>(new CommandDefinition(
            "SELECT [Name] FROM [dbo].[metaViews] WHERE [ViewId] = @viewId", new { viewId }, cancellationToken: ct));
        var pageIds = await connection.QueryAsync<int>(new CommandDefinition(
            "SELECT [PageId] FROM [dbo].[metaPages] WHERE [ViewId] = @viewId ORDER BY [Position], [PageId]",
            new { viewId },
            cancellationToken: ct));

        var catalogRows = await connection.QueryAsync<(string TableName, string ColumnName, string TypeName)>(
            new CommandDefinition(CatalogSql, cancellationToken: ct));
        var catalog = catalogRows
            .GroupBy(row => row.TableName, StringComparer.Ordinal)
            .Select(group => new CatalogTable(
                group.Key,
                group.Select(row => new CatalogColumn(row.ColumnName, row.TypeName.ToLowerInvariant())).ToList()))
            .ToList();

        var baseTable = ResolveTable(catalog, name);
        baseTable.Require(GlobalRecordIdColumn);
        baseTable.Require(UniqueKeyColumn);
        baseTable.Require(RecStatusColumn);

        var pages = new List<PageTable>();
        foreach (var pageId in pageIds)
        {
            var pageTable = ResolveTable(catalog, name + pageId.ToString(CultureInfo.InvariantCulture));
            pageTable.Require(GlobalRecordIdColumn);
            pages.Add(new PageTable(pageId, pageTable));
        }

        Assert.True(pages.Count > 0, $"metaPages holds no page for {name}");
        return new FormTables(viewId, name, baseTable, pages);
    }

    private static CatalogTable ResolveTable(IReadOnlyList<CatalogTable> catalog, string name)
    {
        var table = MatchName(catalog, candidate => candidate.Name, name);
        Assert.True(table is not null, $"[dbo].[{name}] resolves to no single table in sys.tables");
        return table;
    }

    private static async Task<IReadOnlySet<string>> ReadMetaFieldNamesAsync(
        SqlConnection connection, int viewId, CancellationToken ct)
    {
        var names = await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT [Name] FROM [dbo].[metaFields] WHERE [ViewId] = @viewId", new { viewId }, cancellationToken: ct));
        return new HashSet<string>(names, StringComparer.Ordinal);
    }

    // The data fields of the definition, each with the page-table column that stores it: every field whose
    // fieldType is not label, group or unsupported, on the page table of its pageId.
    private static IReadOnlyList<DataField> ResolveDataFields(
        JsonElement definition, FormTables tables, IReadOnlySet<string> metaFieldNames)
    {
        var fields = new List<DataField>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var definitionPage in definition.GetProperty("pages").EnumerateArray())
        {
            foreach (var field in definitionPage.GetProperty("fields").EnumerateArray())
            {
                var name = field.GetProperty("name").GetString();
                var fieldType = field.GetProperty("fieldType").GetString();
                Assert.True(name is not null && fieldType is not null, $"A field of {tables.FormName} has no name or fieldType");
                if (NonDataFieldTypes.Contains(fieldType))
                {
                    continue;
                }

                Assert.True(
                    metaFieldNames.Contains(name),
                    $"Data field {name} is not a metaFields.Name of {tables.FormName} in its stored casing");
                Assert.True(seen.Add(name), $"Data field {name} appears more than once in the {tables.FormName} definition");

                var pageId = field.GetProperty("pageId").GetInt32();
                var page = tables.Pages.FirstOrDefault(candidate => candidate.PageId == pageId);
                Assert.True(page is not null, $"Data field {name} names page {pageId}, which metaPages does not hold for {tables.FormName}");

                var column = page.Table.Find(name);
                Assert.True(column is not null, $"Data field {name} has no single column in [dbo].[{page.Table.Name}]");
                Assert.True(
                    MappedColumnTypes.Contains(column.TypeName),
                    $"Data field {name} is stored as {column.TypeName}, which this test maps to no JSON value");
                Assert.True(
                    column.TypeName != "datetime" || fieldType == DateFieldType,
                    $"Data field {name} of type {fieldType} is stored as datetime; only date fields are read from datetime");

                fields.Add(new DataField(name, fieldType, page, column));
            }
        }

        Assert.True(fields.Count > 0, $"The {tables.FormName} definition has no data field");
        return fields;
    }

    private static async Task<FormSnapshot> ReadSnapshotAsync(
        SqlConnection connection, FormTables tables, IReadOnlySet<string> ids, CancellationToken ct)
    {
        var baseRows = await ReadTableAsync(connection, tables.Base, ids, ct);
        var pages = new Dictionary<int, TableSnapshot>();
        foreach (var page in tables.Pages)
        {
            pages.Add(page.PageId, await ReadTableAsync(connection, page.Table, ids, ct));
        }

        return new FormSnapshot(baseRows, pages);
    }

    // Every row with every column, kept only for the seeded ids. Filtering here keeps the statement a plain
    // catalog-named read, with no id list in its text and no work table.
    private static async Task<TableSnapshot> ReadTableAsync(
        SqlConnection connection, CatalogTable table, IReadOnlySet<string> ids, CancellationToken ct)
    {
        var idColumn = table.Require(GlobalRecordIdColumn).Name;
        var columns = string.Join(", ", table.Columns.Select(column => Quote(column.Name)));
        var rows = await connection.QueryAsync(
            new CommandDefinition($"SELECT {columns} FROM {table.Reference}", cancellationToken: ct));

        var kept = new Dictionary<string, IReadOnlyDictionary<string, object?>>(StringComparer.Ordinal);
        foreach (IDictionary<string, object?> row in rows)
        {
            if (row[idColumn] is not string id || !ids.Contains(id))
            {
                continue;
            }

            Assert.True(
                kept.TryAdd(id, new Dictionary<string, object?>(row, StringComparer.Ordinal)),
                $"[dbo].[{table.Name}] holds seeded record {id} more than once");
        }

        return new TableSnapshot(table, kept);
    }

    // AssertAllPresentAsync matches ids as the collation does; the snapshot keys them ordinally, so this also proves
    // each seeded id is stored exactly as the seed scripts write it.
    private static void AssertSnapshotHoldsSeededSet(FormSnapshot snapshot, IReadOnlyList<SeededRow> seeded)
    {
        foreach (var row in seeded)
        {
            Assert.True(
                snapshot.Base.Rows.ContainsKey(row.GlobalRecordId),
                $"[dbo].[{snapshot.Base.Table.Name}] holds no row whose GlobalRecordId is exactly {row.GlobalRecordId}");
        }
    }

    // Asserts one record read against the before-snapshot and returns the number of values compared.
    private static int AssertRecord(
        string form, SeededRow seeded, RecordRead read, FormSnapshot stored, IReadOnlyList<DataField> fields)
    {
        var id = seeded.GlobalRecordId;
        var label = $"{form} record {id}";
        Assert.True(read.Status == HttpStatusCode.OK, $"GET {label} answered {(int)read.Status}");

        using var document = JsonDocument.Parse(read.Body);
        var record = document.RootElement;
        var baseTable = stored.Base.Table;
        var baseRow = stored.Base.Rows[id];

        var returnedId = record.GetProperty("globalRecordId").GetString();
        Assert.True(string.Equals(returnedId, id, StringComparison.Ordinal), $"GET {label} returned globalRecordId {returnedId}");

        var uniqueKey = ToInt32(baseRow[baseTable.Require(UniqueKeyColumn).Name]);
        var returnedKey = record.GetProperty("uniqueKey").GetInt32();
        Assert.True(returnedKey == uniqueKey, $"{label}: uniqueKey {returnedKey}, stored {uniqueKey}");

        var recStatus = ToInt32(baseRow[baseTable.Require(RecStatusColumn).Name]);
        Assert.True(recStatus == seeded.RecStatus, $"{label}: stored RecStatus {recStatus}, seed scripts {seeded.RecStatus}");
        var returnedStatus = record.GetProperty("recStatus").GetInt32();
        Assert.True(returnedStatus == recStatus, $"{label}: recStatus {returnedStatus}, stored {recStatus}");

        var values = record.GetProperty("values");
        Assert.True(values.ValueKind == JsonValueKind.Object, $"{label}: values is not a JSON object");

        // Exactly the data fields, in stored casing: no unsupported, label, group or system name, and no duplicate.
        var keys = values.EnumerateObject().Select(member => member.Name).ToList();
        Assert.True(
            keys.Count == fields.Count && keys.ToHashSet(StringComparer.Ordinal).SetEquals(fields.Select(field => field.Name)),
            $"{label}: values holds [{string.Join(", ", keys)}], not exactly the {fields.Count} data fields");

        foreach (var field in fields)
        {
            // A record without a row in this page table reads every field of the page as null.
            var storedValue = stored.Pages[field.Page.PageId].Rows.TryGetValue(id, out var pageRow)
                ? pageRow[field.Column.Name]
                : null;
            var mismatch = Mismatch(field, storedValue, values.GetProperty(field.Name));
            Assert.True(mismatch is null, $"{label} field {field.Name} ({field.FieldType}): {mismatch}");
        }

        return fields.Count;
    }

    // The test's own SQL-to-JSON conversion, decided by the column's SQL type. Returns null when the API value is
    // the stored value, otherwise what differs.
    private static string? Mismatch(DataField field, object? stored, JsonElement actual)
    {
        if (stored is null)
        {
            return actual.ValueKind == JsonValueKind.Null ? null : $"stored NULL, API {actual.GetRawText()}";
        }

        var type = field.Column.TypeName;
        bool? matches = stored switch
        {
            // The values shape has null for an empty value, so zero-length stored text reads as null.
            string { Length: 0 } when TextColumnTypes.Contains(type) => actual.ValueKind == JsonValueKind.Null,
            string text when TextColumnTypes.Contains(type) =>
                actual.ValueKind == JsonValueKind.String && string.Equals(actual.GetString(), text, StringComparison.Ordinal),
            double number when type == "float" => IsNumber(actual, number),
            float number when type == "real" => IsNumber(actual, number),
            bool flag when type == "bit" => actual.ValueKind == (flag ? JsonValueKind.True : JsonValueKind.False),
            short index when type == "smallint" => IsInteger(actual, index),
            DateTime date when type == "datetime" =>
                actual.ValueKind == JsonValueKind.String &&
                string.Equals(actual.GetString(), date.ToString(IsoDateFormat, CultureInfo.InvariantCulture), StringComparison.Ordinal),
            _ => null,
        };

        return matches switch
        {
            true => null,
            false => $"stored {Describe(stored)}, API {actual.GetRawText()}",
            null => $"the {type} column holds a {stored.GetType().Name}, which this test does not convert",
        };
    }

    // A JSON number whose double value equals the stored one exactly.
    private static bool IsNumber(JsonElement actual, double expected) =>
        actual.ValueKind == JsonValueKind.Number && actual.TryGetDouble(out var value) && value == expected;

    // A JSON integer equal to the stored one.
    private static bool IsInteger(JsonElement actual, int expected) =>
        actual.ValueKind == JsonValueKind.Number && actual.TryGetInt32(out var value) && value == expected;

    // DATA-01: the seeded rows of the base and page tables hold, after the reads, exactly what they held before.
    // Returns the number of stored columns compared.
    private static long AssertUnchanged(
        FormTables tables, FormSnapshot before, FormSnapshot after, IReadOnlyList<SeededRow> seeded)
    {
        var compared = AssertTableUnchanged(before.Base, after.Base, seeded);
        foreach (var page in tables.Pages)
        {
            compared += AssertTableUnchanged(before.Pages[page.PageId], after.Pages[page.PageId], seeded);
        }

        return compared;
    }

    private static long AssertTableUnchanged(TableSnapshot before, TableSnapshot after, IReadOnlyList<SeededRow> seeded)
    {
        var table = before.Table;
        long compared = 0;

        foreach (var row in seeded)
        {
            var id = row.GlobalRecordId;
            var hadRow = before.Rows.TryGetValue(id, out var was);
            var hasRow = after.Rows.TryGetValue(id, out var now);
            Assert.True(
                hadRow == hasRow,
                $"[dbo].[{table.Name}] row of seeded record {id} {(hadRow ? "vanished" : "appeared")} during the reads");
            if (was is null || now is null)
            {
                continue;
            }

            foreach (var column in table.Columns)
            {
                var old = was[column.Name];
                var current = now[column.Name];
                Assert.True(
                    StoredEqual(old, current),
                    $"[dbo].[{table.Name}] record {id} column {column.Name} changed from {Describe(old)} to {Describe(current)}");
                compared++;
            }
        }

        return compared;
    }

    private static bool StoredEqual(object? left, object? right) => (left, right) switch
    {
        (byte[] first, byte[] second) => first.AsSpan().SequenceEqual(second),
        _ => Equals(left, right),
    };

    private static string Describe(object? value) => value switch
    {
        null => "NULL",
        string text => "\"" + text + "\"",
        DateTime date => date.ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture),
        byte[] bytes => "0x" + Convert.ToHexString(bytes),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.GetType().Name,
    };

    // UniqueKey is an int identity and RecStatus a smallint in the seeded schema.
    private static int ToInt32(object? value) => value switch
    {
        int number => number,
        short number => number,
        byte number => number,
        long number when number is >= int.MinValue and <= int.MaxValue => (int)number,
        _ => throw new InvalidOperationException(
            $"A stored key or status of type {value?.GetType().Name ?? "NULL"} is not a 32-bit integer."),
    };

    // Ordinal first; failing that, the one candidate equal ignoring case. Two or more such candidates, possible only
    // under a case-sensitive collation, resolve to nothing.
    private static T? MatchName<T>(IReadOnlyList<T> candidates, Func<T, string> nameOf, string name)
        where T : class
    {
        var exact = candidates.FirstOrDefault(candidate => string.Equals(nameOf(candidate), name, StringComparison.Ordinal));
        if (exact is not null)
        {
            return exact;
        }

        var loose = candidates
            .Where(candidate => string.Equals(nameOf(candidate), name, StringComparison.OrdinalIgnoreCase))
            .Take(2)
            .ToList();
        return loose.Count == 1 ? loose[0] : null;
    }

    private static string Quote(string identifier) => "[" + identifier.Replace("]", "]]", StringComparison.Ordinal) + "]";

    private static string Invariant(FormattableString text) => FormattableString.Invariant(text);

    private sealed record CatalogColumn(string Name, string TypeName);

    private sealed record CatalogTable(string Name, IReadOnlyList<CatalogColumn> Columns)
    {
        public string Reference => "[dbo]." + Quote(Name);

        public CatalogColumn? Find(string name) => MatchName(Columns, column => column.Name, name);

        public CatalogColumn Require(string name)
        {
            var column = Find(name);
            Assert.True(column is not null, $"[dbo].[{Name}] has no single column {name}");
            return column;
        }
    }

    private sealed record PageTable(int PageId, CatalogTable Table);

    private sealed record FormTables(int ViewId, string FormName, CatalogTable Base, IReadOnlyList<PageTable> Pages);

    private sealed record DataField(string Name, string FieldType, PageTable Page, CatalogColumn Column);

    private sealed record TableSnapshot(
        CatalogTable Table, IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>> Rows);

    private sealed record FormSnapshot(TableSnapshot Base, IReadOnlyDictionary<int, TableSnapshot> Pages);

    private sealed record RecordRead(HttpStatusCode Status, string Body);

    private sealed record ApiReads(
        IReadOnlyList<DataField> Fields, int ActiveCount, int AllCount, IReadOnlyList<RecordRead> Records);
}
