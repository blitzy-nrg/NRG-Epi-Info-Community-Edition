using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Dapper;
using EpiInfo.Api.Tests.Infrastructure;
using EpiInfo.Data;
using EpiInfo.Data.Metadata;
using EpiInfo.Data.Permissions;
using EpiInfo.Data.Sql;
using EpiInfo.Domain.Metadata;
using EpiInfo.Domain.Permissions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace EpiInfo.Api.Tests.Integration;

/// <summary>
/// P2 permission awareness for the login of the configured connection string: the form definition reports the
/// <c>HAS_PERMS_BY_NAME</c> result on every data table of the form, and that login's writes are allowed.
/// </summary>
/// <remarks>
/// <para>
/// The reader's statements run against SQL Server and are checked against the catalog and separate INSERT and UPDATE
/// queries. In-memory schemas exercise a missing table and an unresolved page without changing database metadata.
/// </para>
/// <para>
/// Denied API writes are proved through a fake in <c>Contract/PermissionContractTests.cs</c>. The seed does not
/// provision a restricted login, and these tests neither provision logins nor change grants.
/// </para>
/// <para>
/// The only record written is the test's own <c>it-</c> record; no seeded row is touched. Every value is bound as a
/// parameter, and the identifiers in the write test's SQL come from the metadata tables and the catalog.
/// </para>
/// </remarks>
[Collection(IntegrationCollection.Name)]
[Trait("Category", "Integration")]
public sealed class PermissionTests(IntegrationFixture fixture, ITestOutputHelper output)
{
    private const string WrittenForm = "CaseReport";
    private const string MarkerField = "LastName";
    private const string JsonMediaType = "application/json";

    private const string PermissionSql = "SELECT HAS_PERMS_BY_NAME(@object, 'OBJECT', @permission)";
    private const int MissingPageId = int.MaxValue;

    // Only a result of 1 from HAS_PERMS_BY_NAME grants permission; 0 and NULL both deny.
    private const int Granted = 1;

    private static readonly TimeSpan TestTimeout = TimeSpan.FromMinutes(2);
    private static readonly string MissingPageTable = PageTableName(WrittenForm, MissingPageId);

    private readonly IntegrationFixture _fixture = fixture ?? throw new ArgumentNullException(nameof(fixture));
    private readonly ITestOutputHelper _output = output ?? throw new ArgumentNullException(nameof(output));

    /// <summary>
    /// <c>GET /api/forms/{viewId}</c> carries boolean <c>canInsert</c> and <c>canUpdate</c> beside the definition's
    /// members, equal to <c>HAS_PERMS_BY_NAME</c> read by direct SQL on the base table and every page table, and
    /// both true for the configured login. The permission reader called on its own returns the same result.
    /// </summary>
    /// <param name="formName">The <c>metaViews.Name</c> of a seeded form.</param>
    [Theory]
    [InlineData("CaseReport")]
    [InlineData("FoodHistory")]
    public async Task FormDefinitionReportsTheLoginsPermissionsOnEveryDataTable(string formName)
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        var ct = timeout.Token;
        var viewId = _fixture.ViewIds[formName];

        var oracle = await ReadOracleAsync(formName, viewId, ct);

        await using var host = await ApiHost.StartAsync(
            new ApiHostOptions { Connection = ApiHostConnection.TestDatabase }, ct);

        // With a real database and no replacement, the host keeps the application's SQL Server reader, so the
        // values below come from the database and not from an allow-all fake.
        using (var scope = host.Services.CreateScope())
        {
            Assert.IsType<PermissionReader>(scope.ServiceProvider.GetRequiredService<IFormPermissions>());
        }

        using var response = await host.Client.GetAsync(FormPath(viewId), ct);
        var body = await ReadJsonAsync(response, HttpStatusCode.OK, $"GET {formName} definition", ct);

        Assert.Equal(JsonValueKind.Object, body.ValueKind);
        Assert.Equal(viewId, body.GetProperty("viewId").GetInt32());
        Assert.Equal(formName, body.GetProperty("name").GetString());
        var pages = body.GetProperty("pages");
        Assert.Equal(JsonValueKind.Array, pages.ValueKind);
        Assert.Equal(oracle.PageTables.Count, pages.GetArrayLength());
        Assert.Equal(JsonValueKind.Array, body.GetProperty("gridColumns").ValueKind);

        var reported = new FormPermissions(ReadBoolean(body, "canInsert"), ReadBoolean(body, "canUpdate"));
        Assert.Equal(oracle.Expected, reported);

        Assert.True(oracle.Expected.CanInsert,
            $"The configured login lacks INSERT on {string.Join(", ", oracle.DeniedTables(row => row.CanInsert))}");
        Assert.True(oracle.Expected.CanUpdate,
            $"The configured login lacks UPDATE on {string.Join(", ", oracle.DeniedTables(row => row.CanUpdate))}");

        var reader = new PermissionReader(new DataStoreOptions { ConnectionString = _fixture.Database.ConnectionString });
        Assert.Equal(oracle.Expected, await reader.GetAsync(viewId, ct));
    }

    /// <summary>
    /// The live statement returns one ordinal per catalog data table, with the same INSERT and UPDATE results as
    /// separately querying each operation on each table.
    /// </summary>
    /// <param name="formName">The <c>metaViews.Name</c> of a seeded form.</param>
    [Theory]
    [InlineData("CaseReport")]
    [InlineData("FoodHistory")]
    public async Task PermissionStatementsCheckEveryDataTableOnSqlServer(string formName)
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        var ct = timeout.Token;
        var viewId = _fixture.ViewIds[formName];

        await using var connection = await _fixture.Database.OpenAsync(ct);
        var tables = await ReadFormTablesAsync(connection, formName, viewId, ct);
        var expectedTables = tables.All.ToArray();

        var runner = new SqlCommandRunner(connection, transaction: null, new DataStoreOptions(), ct);
        var loaded = await TestDatabase.GuardAsync(connection, "load the form structure", () =>
            MetadataReader.LoadStructureAsync(runner, viewId), ct);
        var statement = Assert.Single(PermissionReader.BuildStatements(loaded.Schema));
        var results = await TestDatabase.GuardAsync(connection, "read permission rows", () =>
            runner.QueryAsync<PermissionReader.PermissionRow>(statement.Sql, statement.Parameters), ct);
        var rows = results.OrderBy(row => row.Ordinal).ToArray();

        Assert.Equal(Enumerable.Range(0, expectedTables.Length), rows.Select(row => row.Ordinal));
        Assert.Equal(expectedTables.Length, statement.TableCount);
        Assert.Equal(expectedTables.Length, statement.Parameters.Entries.Count);
        Assert.False(statement.ChecksCatalog);

        foreach (var row in rows)
        {
            var table = expectedTables[row.Ordinal];
            var name = "object" + row.Ordinal.ToString(CultureInfo.InvariantCulture);
            var binding = Assert.Single(statement.Parameters.Entries, entry => entry.Name == name);
            Assert.Equal(QuoteTable(table), binding.Value);
            Assert.Equal(await ReadTablePermissionAsync(connection, table, "INSERT", ct), row.CanInsert);
            Assert.Equal(await ReadTablePermissionAsync(connection, table, "UPDATE", ct), row.CanUpdate);
            Assert.Null(row.CatalogComplete);

            // With all grants, swapped SQL bindings would return the same permissions. Supply a NULL securable
            // for this binding only and require SQL Server to return NULL at exactly the corresponding ordinal.
            var probeParameters = new DbParameters();
            foreach (var entry in statement.Parameters.Entries)
            {
                probeParameters.Add(entry.Name, entry.Name == name ? null : entry.Value, entry.DbType, entry.Size);
            }

            var probed = await TestDatabase.GuardAsync(connection, "probe a permission binding", () =>
                runner.QueryAsync<PermissionReader.PermissionRow>(statement.Sql, probeParameters), ct);
            var expected = rows.Select(result => result.Ordinal == row.Ordinal
                ? result with { CanInsert = null, CanUpdate = null }
                : result);
            Assert.Equal(expected, probed.OrderBy(result => result.Ordinal));
            Assert.Equal(new FormPermissions(false, false),
                PermissionReader.Aggregate(statement.TableCount, statement.ChecksCatalog, probed));
        }

        _output.WriteLine($"{formName}: verified live permission rows for {rows.Length} data tables.");
    }

    /// <summary>
    /// A named but absent table denies both operations. An unresolved page exercises the live catalog check
    /// instead; the base table grants suffice only if the catalog is complete.
    /// </summary>
    /// <param name="resolvePage">Whether to supply an in-memory catalog entry for the absent table.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PermissionStatementsHandleMissingPagesOnSqlServer(bool resolvePage)
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        var ct = timeout.Token;
        var viewId = _fixture.ViewIds[WrittenForm];

        await using var connection = await _fixture.Database.OpenAsync(ct);
        Assert.Null(await TestDatabase.GuardAsync(connection, "check for the missing table", () =>
            connection.ExecuteScalarAsync<int?>(new CommandDefinition(
                "SELECT OBJECT_ID(@object)", new { @object = QuoteTable(MissingPageTable) }, cancellationToken: ct)), ct));

        var runner = new SqlCommandRunner(connection, transaction: null, new DataStoreOptions(), ct);
        var catalog = await TestDatabase.GuardAsync(connection, "read the physical catalog", () =>
            PhysicalSchema.ReadCatalogAsync(runner), ct);
        var raw = new RawFormMetadata(new RawView(viewId, WrittenForm), [new RawPage(MissingPageId, "Missing page", 0)], []);
        var otherFormRows = await TestDatabase.GuardAsync(connection, "read the other forms and pages", () =>
            connection.QueryAsync<(int ViewId, string Name, int? PageId)>(new CommandDefinition(
                """
                SELECT v.[ViewId], v.[Name], p.[PageId]
                FROM [dbo].[metaViews] AS v
                LEFT JOIN [dbo].[metaPages] AS p ON p.[ViewId] = v.[ViewId]
                WHERE v.[ViewId] <> @viewId
                """,
                new { viewId },
                cancellationToken: ct)), ct);
        var otherForms = otherFormRows.GroupBy(row => (row.ViewId, row.Name))
            .Select(group => new FormTableNames(
                group.Key.ViewId,
                group.Key.Name,
                group.Where(row => row.PageId.HasValue).Select(row => row.PageId.GetValueOrDefault()).ToArray()))
            .ToArray();
        var resolution = PhysicalSchema.Resolve(
            resolvePage ? [.. catalog, new CatalogRow(MissingPageTable, "GlobalRecordId", "nvarchar", 510)] : catalog,
            raw,
            otherForms);
        var schema = FormSchema.Create(FormDefinitionBuilder.Build(resolution.Raw).Definition, resolution);
        var statement = Assert.Single(PermissionReader.BuildStatements(schema));
        var rows = await TestDatabase.GuardAsync(connection, "read missing-page permission rows", () =>
            runner.QueryAsync<PermissionReader.PermissionRow>(statement.Sql, statement.Parameters), ct);

        Assert.Equal(resolvePage ? 2 : 1, statement.TableCount);
        Assert.Equal(!resolvePage, statement.ChecksCatalog);
        Assert.Equal(2, rows.Count);
        var baseRow = Assert.Single(rows, row => row.Ordinal == 0);
        Assert.Equal(Granted, baseRow.CanInsert);
        Assert.Equal(Granted, baseRow.CanUpdate);
        Assert.Null(baseRow.CatalogComplete);

        var pageCheck = Assert.Single(rows, row => row.Ordinal != 0);
        var actual = PermissionReader.Aggregate(statement.TableCount, statement.ChecksCatalog, rows);
        if (resolvePage)
        {
            Assert.Equal(1, pageCheck.Ordinal);
            Assert.Null(pageCheck.CatalogComplete);
            Assert.Equal(await ReadTablePermissionAsync(connection, MissingPageTable, "INSERT", ct), pageCheck.CanInsert);
            Assert.Equal(await ReadTablePermissionAsync(connection, MissingPageTable, "UPDATE", ct), pageCheck.CanUpdate);
            Assert.True(pageCheck.CanInsert is 0 or null);
            Assert.True(pageCheck.CanUpdate is 0 or null);
            Assert.Equal(new FormPermissions(false, false), actual);
            var insert = pageCheck.CanInsert?.ToString(CultureInfo.InvariantCulture) ?? "NULL";
            var update = pageCheck.CanUpdate?.ToString(CultureInfo.InvariantCulture) ?? "NULL";
            _output.WriteLine($"Absent table: CanInsert={insert}, CanUpdate={update}; both aggregate flags are false.");
        }
        else
        {
            Assert.Null(pageCheck.CanInsert);
            Assert.Null(pageCheck.CanUpdate);
            var (isSysadmin, principalId) = await TestDatabase.GuardAsync(connection, "check catalog visibility", () =>
                connection.QuerySingleAsync<(int? IsSysadmin, int PrincipalId)>(
                    new CommandDefinition("SELECT IS_SRVROLEMEMBER(N'sysadmin'), DATABASE_PRINCIPAL_ID()",
                        cancellationToken: ct)), ct);
            var catalogComplete = isSysadmin == 1 || principalId == 1;
            Assert.Equal(-1, pageCheck.Ordinal);
            Assert.Equal(catalogComplete ? 1 : 0, pageCheck.CatalogComplete);
            Assert.Equal(new FormPermissions(catalogComplete, catalogComplete), actual);
            _output.WriteLine($"Unresolved page: CatalogComplete={pageCheck.CatalogComplete}; " +
                $"aggregate CanInsert={actual.CanInsert}, CanUpdate={actual.CanUpdate}.");
        }
    }

    /// <summary>
    /// The configured login creates, updates and soft-deletes its own CaseReport record through the API, with no
    /// 403 on any call, and each write reaches the database.
    /// </summary>
    [Fact]
    public async Task ConfiguredLoginCreatesUpdatesAndDeletesItsOwnRecord()
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        var ct = timeout.Token;
        var viewId = _fixture.ViewIds[WrittenForm];
        var marker = $"it-{Guid.NewGuid():N}";
        var edited = marker + "-u";

        var location = await ReadRecordLocationAsync(viewId, ct);

        await using var host = await ApiHost.StartAsync(
            new ApiHostOptions { Connection = ApiHostConnection.TestDatabase }, ct);

        using var createResponse = await host.Client.PostAsync(RecordsPath(viewId), SaveBody(marker), ct);
        var created = await ReadJsonAsync(createResponse, HttpStatusCode.Created, "POST", ct);
        var recordId = created.GetProperty("globalRecordId").GetString();
        Assert.False(string.IsNullOrEmpty(recordId), "POST returned no globalRecordId");
        Assert.Equal(RecordPath(viewId, recordId), createResponse.Headers.Location?.OriginalString);
        Assert.Equal(marker, created.GetProperty("values").GetProperty(MarkerField).GetString());
        Assert.Equal(marker, await ReadStoredTextAsync(location, recordId, ct));

        using var updateResponse = await host.Client.PutAsync(RecordPath(viewId, recordId), SaveBody(edited), ct);
        var updated = await ReadJsonAsync(updateResponse, HttpStatusCode.OK, "PUT", ct);
        Assert.Equal(edited, updated.GetProperty("values").GetProperty(MarkerField).GetString());
        Assert.Equal(edited, await ReadStoredTextAsync(location, recordId, ct));

        using var deleteResponse = await host.Client.DeleteAsync(RecordPath(viewId, recordId), ct);
        await ReadBodyAsync(deleteResponse, HttpStatusCode.NoContent, "DELETE", ct);
        Assert.Equal(0, await ReadStoredStatusAsync(location, recordId, ct));
    }

    // Expected permissions: HAS_PERMS_BY_NAME on the base table (metaViews.Name) and on each page table
    // (metaViews.Name + PageId, in Position order), each in its catalog spelling and bound as [dbo].[<name>].
    private Task<PermissionOracle> ReadOracleAsync(string formName, int viewId, CancellationToken ct) =>
        _fixture.Database.RunAsync("read the form permissions", async connection =>
        {
            var tables = await ReadFormTablesAsync(connection, formName, viewId, ct);

            var rows = new List<TablePermission>();
            foreach (var table in tables.All)
            {
                var canInsert = await ReadTablePermissionAsync(connection, table, "INSERT", ct);
                var canUpdate = await ReadTablePermissionAsync(connection, table, "UPDATE", ct);
                rows.Add(new TablePermission(table, canInsert == Granted, canUpdate == Granted));
            }

            return new PermissionOracle(tables.PageTables, rows);
        }, ct);

    private static Task<int?> ReadTablePermissionAsync(
        SqlConnection connection, string table, string permission, CancellationToken ct) =>
        TestDatabase.GuardAsync(connection, "read the table permissions", () =>
            connection.QuerySingleAsync<int?>(new CommandDefinition(
                PermissionSql, new { @object = QuoteTable(table), permission }, cancellationToken: ct)), ct);

    private static Task<FormTables> ReadFormTablesAsync(
        SqlConnection connection, string formName, int viewId, CancellationToken ct) =>
        TestDatabase.GuardAsync(connection, "read the form tables", async () =>
        {
            var viewName = await connection.QuerySingleAsync<string>(new CommandDefinition(
                "SELECT [Name] FROM [dbo].[metaViews] WHERE [ViewId] = @viewId",
                new { viewId },
                cancellationToken: ct));
            Assert.Equal(formName, viewName);

            var pageIds = await connection.QueryAsync<int>(new CommandDefinition(
                "SELECT [PageId] FROM [dbo].[metaPages] WHERE [ViewId] = @viewId ORDER BY [Position], [PageId]",
                new { viewId },
                cancellationToken: ct));

            var catalog = await ReadCatalogTablesAsync(connection, ct);
            return new FormTables(
                CatalogSpelling(catalog, viewName, "table"),
                [.. pageIds.Select(pageId => CatalogSpelling(catalog, PageTableName(viewName, pageId), "table"))]);
        }, ct);

    // Where the marker field and the record status are stored: the page table of the field's metaFields.PageId
    // and the base table, with every name in its catalog spelling.
    private Task<RecordLocation> ReadRecordLocationAsync(int viewId, CancellationToken ct) =>
        _fixture.Database.RunAsync("read where the record values are stored", async connection =>
        {
            var tables = await ReadFormTablesAsync(connection, WrittenForm, viewId, ct);

            // Names are compared here, not in SQL, so the database collation cannot decide the match.
            var fields = await connection.QueryAsync<(string Name, int? PageId)>(new CommandDefinition(
                "SELECT [Name], [PageId] FROM [dbo].[metaFields] WHERE [ViewId] = @viewId",
                new { viewId },
                cancellationToken: ct));
            var field = Assert.Single(fields, row => string.Equals(row.Name, MarkerField, StringComparison.Ordinal));
            Assert.True(field.PageId is not null, $"{WrittenForm}.{MarkerField} has no PageId");

            var catalog = await ReadCatalogTablesAsync(connection, ct);
            var pageTable = CatalogSpelling(catalog, PageTableName(WrittenForm, field.PageId.Value), "table");
            Assert.Contains(pageTable, tables.PageTables);

            var pageColumns = await ReadCatalogColumnsAsync(connection, pageTable, ct);
            var baseColumns = await ReadCatalogColumnsAsync(connection, tables.BaseTable, ct);

            return new RecordLocation(
                tables.BaseTable,
                CatalogSpelling(baseColumns, "GlobalRecordId", "column"),
                CatalogSpelling(baseColumns, "RecStatus", "column"),
                pageTable,
                CatalogSpelling(pageColumns, "GlobalRecordId", "column"),
                CatalogSpelling(pageColumns, MarkerField, "column"));
        }, ct);

    private Task<string?> ReadStoredTextAsync(RecordLocation location, string recordId, CancellationToken ct) =>
        _fixture.Database.RunAsync("read the stored text", connection =>
            connection.QuerySingleAsync<string?>(new CommandDefinition(
                $"SELECT {QuoteName(location.MarkerColumn)} FROM {QuoteTable(location.PageTable)} " +
                $"WHERE {QuoteName(location.PageKeyColumn)} = @id",
                new { id = recordId },
                cancellationToken: ct)), ct);

    private Task<int> ReadStoredStatusAsync(RecordLocation location, string recordId, CancellationToken ct) =>
        _fixture.Database.RunAsync("read the stored status", connection =>
            connection.QuerySingleAsync<int>(new CommandDefinition(
                $"SELECT CAST({QuoteName(location.StatusColumn)} AS int) FROM {QuoteTable(location.BaseTable)} " +
                $"WHERE {QuoteName(location.BaseKeyColumn)} = @id",
                new { id = recordId },
                cancellationToken: ct)), ct);

    private static Task<string[]> ReadCatalogTablesAsync(SqlConnection connection, CancellationToken ct) =>
        TestDatabase.GuardAsync<string[]>(connection, "read the catalog tables", async () =>
            [.. await connection.QueryAsync<string>(new CommandDefinition(
                "SELECT [name] FROM sys.tables WHERE [schema_id] = SCHEMA_ID(N'dbo')", cancellationToken: ct))], ct);

    private static Task<string[]> ReadCatalogColumnsAsync(
        SqlConnection connection, string table, CancellationToken ct) =>
        TestDatabase.GuardAsync<string[]>(connection, "read the catalog columns", async () =>
            [.. await connection.QueryAsync<string>(new CommandDefinition(
                "SELECT [name] FROM sys.columns WHERE [object_id] = OBJECT_ID(@table)",
                new { table = QuoteTable(table) },
                cancellationToken: ct))], ct);

    // An exact match wins; otherwise exactly one catalog name may match ignoring case, as the store resolves it.
    private static string CatalogSpelling(IReadOnlyList<string> catalog, string name, string kind)
    {
        var exact = catalog.FirstOrDefault(entry => string.Equals(entry, name, StringComparison.Ordinal));
        if (exact is not null)
        {
            return exact;
        }

        var matches = catalog.Where(entry => string.Equals(entry, name, StringComparison.OrdinalIgnoreCase)).ToArray();
        Assert.True(matches.Length == 1, $"The catalog holds {matches.Length} {kind}(s) named {name} ignoring case");
        return matches[0];
    }

    // Reads the body and fails, naming the problem code, unless the status is the expected one; a 403 is reported
    // as a permission refusal of the configured login.
    private static async Task<string> ReadBodyAsync(
        HttpResponseMessage response, HttpStatusCode expected, string step, CancellationToken ct)
    {
        var text = await response.Content.ReadAsStringAsync(ct);
        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            Assert.Fail($"{step}: the configured login was refused with 403 (code {ProblemCode(text)})");
        }

        Assert.True(
            response.StatusCode == expected,
            $"{step}: expected {(int)expected}, got {(int)response.StatusCode} (code {ProblemCode(text)})");
        return text;
    }

    private static async Task<JsonElement> ReadJsonAsync(
        HttpResponseMessage response, HttpStatusCode expected, string step, CancellationToken ct)
    {
        var text = await ReadBodyAsync(response, expected, step, ct);
        Assert.Equal(JsonMediaType, response.Content.Headers.ContentType?.MediaType);
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static string ProblemCode(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("code", out var code)
                && code.ValueKind == JsonValueKind.String
                    ? code.GetString() ?? "none"
                    : "none";
        }
        catch (JsonException)
        {
            return "none";
        }
    }

    private static bool ReadBoolean(JsonElement body, string member)
    {
        Assert.True(body.TryGetProperty(member, out var value), $"The form definition has no {member} member");
        Assert.True(
            value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            $"{member} is {value.ValueKind}, not a boolean");
        return value.GetBoolean();
    }

    private static StringContent SaveBody(string markerValue) =>
        new(
            JsonSerializer.Serialize(new { values = new Dictionary<string, string> { [MarkerField] = markerValue } }),
            Encoding.UTF8,
            JsonMediaType);

    private static string FormPath(int viewId) =>
        string.Create(CultureInfo.InvariantCulture, $"/api/forms/{viewId}");

    private static string RecordsPath(int viewId) =>
        string.Create(CultureInfo.InvariantCulture, $"/api/forms/{viewId}/records");

    private static string RecordPath(int viewId, string globalRecordId) =>
        string.Create(CultureInfo.InvariantCulture, $"/api/forms/{viewId}/records/{Uri.EscapeDataString(globalRecordId)}");

    private static string PageTableName(string viewName, int pageId) =>
        viewName + pageId.ToString(CultureInfo.InvariantCulture);

    // Names come from the metadata tables and the catalog; brackets are doubled so any name quotes safely.
    private static string QuoteName(string name) => $"[{name.Replace("]", "]]", StringComparison.Ordinal)}]";

    private static string QuoteTable(string table) => $"[dbo].{QuoteName(table)}";

    private sealed record FormTables(string BaseTable, IReadOnlyList<string> PageTables)
    {
        public IEnumerable<string> All => PageTables.Prepend(BaseTable);
    }

    private sealed record TablePermission(string Table, bool CanInsert, bool CanUpdate);

    private sealed record PermissionOracle(IReadOnlyList<string> PageTables, IReadOnlyList<TablePermission> Tables)
    {
        public FormPermissions Expected { get; } =
            new(Tables.All(row => row.CanInsert), Tables.All(row => row.CanUpdate));

        public IEnumerable<string> DeniedTables(Func<TablePermission, bool> granted) =>
            Tables.Where(row => !granted(row)).Select(row => row.Table);
    }

    private sealed record RecordLocation(
        string BaseTable,
        string BaseKeyColumn,
        string StatusColumn,
        string PageTable,
        string PageKeyColumn,
        string MarkerColumn);
}
