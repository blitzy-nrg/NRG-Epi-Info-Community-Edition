using System.Globalization;
using System.Net;
using System.Text.Json;
using Dapper;
using EpiInfo.Api.Errors;
using EpiInfo.Api.Tests.Infrastructure;
using Microsoft.AspNetCore.WebUtilities;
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
/// <c>metaPages</c>, column names and types from the catalog, and every name is bracket-quoted. The data fields
/// compared are derived from <c>metaFields</c>, <c>metaFieldTypes</c> and the catalog by the field-type mapping
/// rules, and the definition must list exactly those, so a field the API drops or demotes fails the test.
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

    // Bounds one theory case: API reads of one form's seeded records and two snapshots of that form.
    private static readonly TimeSpan CaseTimeout = TimeSpan.FromMinutes(10);

    // Field types that are not data fields and therefore have no entry in a record's values. An unsupported field
    // can still have a column (seeded Yes/No), which the before-and-after snapshot compares.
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

        var fields = await ResolveDataFieldsAsync(connection, tables, ct);
        using var definition = await GetJsonAsync(client, Invariant($"/api/forms/{viewId}"), ct);
        AssertDefinitionDataFields(definition.RootElement, tables.FormName, fields);

        // Each SQL count is read immediately before the API count it is compared with; the serial collection keeps
        // every other writer out between the two.
        var status = Quote(tables.Base.Require(RecStatusColumn).Name);
        var activeSql = await TestDatabase.GuardAsync(connection, "count the active records",
            () => connection.ExecuteScalarAsync<int>(new CommandDefinition(
                $"SELECT COUNT(*) FROM {tables.Base.Reference} WHERE {status} = 1", cancellationToken: ct)), ct);
        var activeApi = await GetCountAsync(client, Invariant($"/api/forms/{viewId}/records/count"), ct);
        var allSql = await TestDatabase.GuardAsync(connection, "count all records",
            () => connection.ExecuteScalarAsync<int>(new CommandDefinition(
                $"SELECT COUNT(*) FROM {tables.Base.Reference}", cancellationToken: ct)), ct);
        var allApi = await GetCountAsync(client, Invariant($"/api/forms/{viewId}/records/count?includeDeleted=true"), ct);

        Assert.True(activeApi == activeSql, $"{tables.FormName} count is {activeApi}; direct SQL counts {activeSql} rows with RecStatus = 1");
        Assert.True(allApi == allSql, $"{tables.FormName} count including deleted records is {allApi}; direct SQL counts {allSql} rows");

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
        var read = await BufferReadAsync(response, ct);
        var queryStart = path.IndexOf('?');
        var label = queryStart < 0 ? path
            : $"{path[..queryStart]}?{string.Join("&", QueryHelpers.ParseQuery(path[queryStart..]).Keys.Select(Uri.EscapeDataString))}";
        AssertOk(label, read);
        return JsonDocument.Parse(read.Body);
    }

    private static async Task<RecordRead> BufferReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var status = response.StatusCode;
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (status != HttpStatusCode.OK && !IsProblemJson(mediaType))
        {
            return new RecordRead(status, mediaType, string.Empty);
        }

        try
        {
            return new RecordRead(status, mediaType, await response.Content.ReadAsStringAsync(ct));
        }
        catch (InvalidOperationException) when (status != HttpStatusCode.OK)
        {
            // An unreadable error body cannot supply a problem code. Keep the HTTP status for the assertion.
            return new RecordRead(status, mediaType, string.Empty);
        }
    }

    private static void AssertOk(string label, RecordRead read)
    {
        var code = read.Status == HttpStatusCode.OK ? null : ReadProblemCode(read);
        var problem = code is null ? string.Empty : $" (problem code: {code})";
        Assert.True(read.Status == HttpStatusCode.OK, $"GET {label} answered {(int)read.Status}{problem}");
    }

    private static bool IsProblemJson(string? mediaType) =>
        string.Equals(mediaType, ApiProblem.ContentType, StringComparison.OrdinalIgnoreCase);

    private static string? ReadProblemCode(RecordRead read)
    {
        if (!IsProblemJson(read.MediaType) || read.Body.Length == 0)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(read.Body);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("code", out var member) && member.ValueKind == JsonValueKind.String &&
                member.GetString() is { } code && ProblemCodes.IsKnown(code)
                ? code
                : null;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return null;
        }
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
            reads[index] = await BufferReadAsync(response, token);
        });

        return reads;
    }

    // The base table is metaViews.Name and each page table that name followed by its PageId, in metaPages.Position
    // order. Each name resolves to its catalog spelling, ordinally first and then ignoring case.
    private Task<FormTables> ReadFormTablesAsync(SqlConnection connection, string form, CancellationToken ct) =>
        TestDatabase.GuardAsync(connection, "read the form tables", async () =>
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
        }, ct);

    private static CatalogTable ResolveTable(IReadOnlyList<CatalogTable> catalog, string name)
    {
        var table = MatchName(catalog, candidate => candidate.Name, name);
        Assert.True(table is not null, $"[dbo].[{name}] resolves to no single table in sys.tables");
        return table;
    }

    // Derive the record field inventory independently of the definition, from paged metadata and the catalog.
    private static Task<IReadOnlyList<DataField>> ResolveDataFieldsAsync(
        SqlConnection connection, FormTables tables, CancellationToken ct) =>
        TestDatabase.GuardAsync<IReadOnlyList<DataField>>(connection, "read the data fields", async () =>
        {
            const string sql = """
                SELECT f.[Name], t.[Name] AS [TypeName], f.[IsEncrypted], f.[PageId]
                FROM [dbo].[metaFields] AS f
                JOIN [dbo].[metaFieldTypes] AS t ON t.[FieldTypeId] = f.[FieldTypeId]
                JOIN [dbo].[metaPages] AS p ON p.[PageId] = f.[PageId]
                WHERE f.[ViewId] = @viewId AND f.[PageId] IS NOT NULL
                ORDER BY p.[Position], p.[PageId], f.[TabIndex], f.[FieldId]
                """;
            var rows = await connection.QueryAsync<(string Name, string TypeName, bool? IsEncrypted, int PageId)>(
                new CommandDefinition(sql, new { viewId = tables.ViewId }, cancellationToken: ct));

            var pages = tables.Pages.ToDictionary(page => page.PageId);
            var fields = new List<DataField>();

            // Names are matched ignoring case, so two data fields differing only in case could not be told apart.
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in rows)
            {
                Assert.True(
                    pages.TryGetValue(row.PageId, out var page),
                    $"metaFields names a page outside {tables.FormName} for field {row.Name}");
                var column = page.Table.Find(row.Name);
                var fieldType = ExpectedFieldType(row.TypeName, row.IsEncrypted, column);
                if (NonDataFieldTypes.Contains(fieldType))
                {
                    continue;
                }

                Assert.True(seen.Add(row.Name), $"Data field {row.Name} appears more than once in metaFields for {tables.FormName}");
                Assert.True(column is not null, $"Data field {row.Name} has no single column in [dbo].[{page.Table.Name}]");
                Assert.True(
                    MappedColumnTypes.Contains(column.TypeName),
                    $"Data field {row.Name} is stored as {column.TypeName}, which this test maps to no JSON value");
                Assert.True(
                    column.TypeName != "datetime" || fieldType == DateFieldType,
                    $"Data field {row.Name} of type {fieldType} is stored as datetime; only date fields are read from datetime");

                fields.Add(new DataField(row.Name, fieldType, page, column));
            }

            Assert.True(fields.Count > 0, $"SQL metadata for {tables.FormName} has no data field");
            return fields;
        }, ct);

    // Apply the metadata type rules in order, without using the production mapper. A data type without a resolvable
    // backing column is unsupported, even when its metadata type has an alias.
    private static string ExpectedFieldType(string typeName, bool? isEncrypted, CatalogColumn? column)
    {
        const string unsupported = "unsupported";
        var name = typeName.Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant();
        if (isEncrypted == true
            || name is "GRID" or "IMAGE" or "MIRROR" or "GUID" or "COMMANDBUTTON" or "RELATE" or "YES/NO" or "DATE/TIME" or "TIME"
            || name.Contains("GPS", StringComparison.Ordinal)
            || name.Contains("GEOCODE", StringComparison.Ordinal))
        {
            return unsupported;
        }

        var alias = name switch
        {
            "TEXT" or "PHONENUMBER" => "text",
            "LABEL/TITLE" => "label",
            "MULTILINE" => "multiline",
            "NUMBER" => "number",
            "DATE" => DateFieldType,
            "CHECKBOX" => "checkbox",
            "OPTION" => "option",
            "LEGALVALUES" => "legalValues",
            "GROUP" => "group",
            _ => null,
        };
        if (alias is "label" or "group")
        {
            return alias;
        }

        if (column is null)
        {
            return unsupported;
        }

        return alias ?? (column.TypeName is "char" or "nchar" or "varchar" or "nvarchar" ? "text" : unsupported);
    }

    private static void AssertDefinitionDataFields(
        JsonElement definition, string form, IReadOnlyList<DataField> fields)
    {
        var expected = fields.ToDictionary(field => field.Name, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var extra = new SortedSet<string>(StringComparer.Ordinal);
        var mismatched = new SortedSet<string>(StringComparer.Ordinal);
        var duplicates = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var definitionPage in definition.GetProperty("pages").EnumerateArray())
        {
            var pageId = definitionPage.GetProperty("pageId").GetInt32();
            foreach (var field in definitionPage.GetProperty("fields").EnumerateArray())
            {
                var name = field.GetProperty("name").GetString();
                var fieldType = field.GetProperty("fieldType").GetString();
                Assert.True(name is not null && fieldType is not null, $"A field of {form} has no name or fieldType");
                if (NonDataFieldTypes.Contains(fieldType))
                {
                    continue;
                }

                if (!seen.Add(name))
                {
                    duplicates.Add(name);
                }

                if (!expected.TryGetValue(name, out var dataField))
                {
                    extra.Add(name);
                }
                else if (!string.Equals(fieldType, dataField.FieldType, StringComparison.Ordinal)
                    || pageId != dataField.Page.PageId || field.GetProperty("pageId").GetInt32() != dataField.Page.PageId)
                {
                    mismatched.Add(name);
                }
            }
        }

        var missing = expected.Keys.Except(seen, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        Assert.True(
            missing.Length == 0 && extra.Count == 0 && mismatched.Count == 0 && duplicates.Count == 0,
            $"{form} definition data fields differ from SQL metadata: missing [{string.Join(", ", missing)}]; " +
            $"extra [{string.Join(", ", extra)}]; mismatched type or page [{string.Join(", ", mismatched)}]; " +
            $"duplicates [{string.Join(", ", duplicates)}]");
    }

    private static Task<FormSnapshot> ReadSnapshotAsync(
        SqlConnection connection, FormTables tables, IReadOnlySet<string> ids, CancellationToken ct) =>
        TestDatabase.GuardAsync(connection, "read the form snapshot", async () =>
        {
            var baseRows = await ReadTableAsync(connection, tables.Base, ids, ct);
            var pages = new Dictionary<int, TableSnapshot>();
            foreach (var page in tables.Pages)
            {
                pages.Add(page.PageId, await ReadTableAsync(connection, page.Table, ids, ct));
            }

            return new FormSnapshot(baseRows, pages);
        }, ct);

    // Read every column for the seeded ids in parameter batches, then filter ordinally because SQL matches ids
    // under the column's collation.
    private static Task<TableSnapshot> ReadTableAsync(
        SqlConnection connection, CatalogTable table, IReadOnlySet<string> ids, CancellationToken ct) =>
        TestDatabase.GuardAsync(connection, "read the stored table rows", async () =>
        {
            // Keep each command well below SQL Server's 2,100-parameter limit.
            const int SeedIdBatchSize = 500;
            var idColumn = table.Require(GlobalRecordIdColumn).Name;
            var columns = string.Join(", ", table.Columns.Select(column => Quote(column.Name)));
            var sql = $"SELECT {columns} FROM {table.Reference} WHERE {Quote(idColumn)} IN @ids";
            var kept = new Dictionary<string, IReadOnlyDictionary<string, object?>>(StringComparer.Ordinal);

            foreach (var batch in ids.Chunk(SeedIdBatchSize))
            {
                // GlobalRecordId is nvarchar(255) on both the base and page tables.
                var parameters = batch.Select(id => new DbString { Value = id, Length = 255 }).ToArray();
                var rows = await connection.QueryAsync(new CommandDefinition(sql, new { ids = parameters }, cancellationToken: ct));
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
            }

            return new TableSnapshot(table, kept);
        }, ct);

    // AssertAllPresentAsync first checks membership in an OrdinalIgnoreCase set of stored ids. This assertion uses
    // ordinal snapshot keys to prove each seeded id is stored exactly as the seed scripts write it.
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
        AssertOk(label, read);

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
            Assert.True(
                mismatch is null,
                $"{label}, table {field.Page.Table.Reference}, field {field.Name} ({field.Column.TypeName}): {mismatch}");
        }

        return fields.Count;
    }

    // The test's own SQL-to-JSON conversion, decided by the column's SQL type. Returns null on equality;
    // mismatches describe the kinds without exposing either value.
    private static string? Mismatch(DataField field, object? stored, JsonElement actual)
    {
        if (stored is null)
        {
            return actual.ValueKind == JsonValueKind.Null ? null : $"values differ (stored NULL, API JSON {actual.ValueKind})";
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
            false => $"values differ (stored {Describe(stored)}, API JSON {actual.ValueKind})",
            null => $"no conversion for the stored {Describe(stored)} kind (API JSON {actual.ValueKind})",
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
                    $"{table.Reference} record {id} column {column.Name} ({column.TypeName}): " +
                    $"the value changed (before: {Describe(old)}, after: {Describe(current)})");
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

    private static string Describe(object? value) => value?.GetType().Name ?? "NULL";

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

    private sealed record RecordRead(HttpStatusCode Status, string? MediaType, string Body);

    private sealed record ApiReads(
        IReadOnlyList<DataField> Fields, int ActiveCount, int AllCount, IReadOnlyList<RecordRead> Records);
}
