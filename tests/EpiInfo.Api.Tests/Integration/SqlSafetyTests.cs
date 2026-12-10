using System.Data;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Dapper;
using EpiInfo.Api.Tests.Infrastructure;
using Microsoft.Data.SqlClient;
using Xunit;

namespace EpiInfo.Api.Tests.Integration;

/// <summary>
/// Proves that every value reaches SQL Server as a bound parameter: a text value holding a quote and the comment
/// marker <c>;--</c> is saved through the API, stored verbatim, and found again by an equality search and by a
/// <c>*;--*</c> wildcard search, which legacy wrote into the statement as a literal.
/// </summary>
/// <remarks>
/// The test writes only its own CaseReport record, marked <c>it-&lt;guid&gt;</c>. Every direct-SQL assertion is
/// itself parameterised, and its table and column names come from the metadata and the catalog, never from text the
/// test writes. Responses are read with <see cref="JsonDocument"/>, independently of the API's own serializer.
/// </remarks>
[Collection(IntegrationCollection.Name)]
[Trait("Category", "Integration")]
public sealed class SqlSafetyTests(IntegrationFixture fixture)
{
    private const string FormName = "CaseReport";
    private const string FieldName = "LastName";
    private const string JsonMediaType = "application/json";

    // A criterion holding '*' is a LIKE match with every '*' turned into '%' and no wildcard added.
    private const string CommentMarkerCriterion = "*;--*";
    private const string CommentMarkerLikePattern = "%;--%";

    // The search returns at most this many items; a larger total sets truncated.
    private const int SearchCap = 200;

    // The request body is written with the quote unescaped, so the literal character crosses the wire.
    private static readonly JavaScriptEncoder RelaxedEncoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;

    private readonly IntegrationFixture _fixture = fixture;

    /// <summary>
    /// A value holding <c>'</c> and <c>;--</c> is stored and returned exactly as sent, an equality search on it finds
    /// only its own record, and a <c>*;--*</c> criterion returns exactly the records direct SQL finds with the same
    /// pattern, the own record among them.
    /// </summary>
    [Fact]
    public async Task QuoteAndCommentMarkerAreStoredVerbatimAndFoundBySearch()
    {
        var ct = CancellationToken.None;
        await using var host = await ApiHost.StartAsync(
            new ApiHostOptions { Connection = ApiHostConnection.TestDatabase }, ct);
        var client = host.Client;

        var viewId = await ResolveViewIdAsync(client, ct);
        Assert.Equal(_fixture.ViewIds[FormName], viewId);

        var marker = $"it-{Guid.NewGuid():N}";
        var value = $"{marker}-O'Hara;--tail";

        var definition = await GetJsonAsync(client, $"api/forms/{viewId}", ct);
        var field = FindField(definition, FieldName);
        var storedName = field.GetProperty("name").GetString();
        Assert.NotNull(storedName);
        AssertWritableUnpatternedText(field, value.Length);
        var gridColumns = definition.GetProperty("gridColumns").EnumerateArray()
            .Select(column => column.GetString())
            .ToArray();

        var physical = await ResolvePhysicalFieldAsync(viewId, storedName, ct);

        // Write and read back.
        var body = SaveBody(storedName, value);
        Assert.Contains("O'Hara;--tail", body, StringComparison.Ordinal);
        var baseKeysBefore = await ReadBaseKeysAsync(physical, ct);
        using var created = await SendJsonAsync(client, HttpMethod.Post, $"api/forms/{viewId}/records", body, ct);
        var record = await ReadJsonAsync(created, HttpStatusCode.Created, "POST records", ct);

        var globalRecordId = record.GetProperty("globalRecordId").GetString();
        Assert.False(string.IsNullOrEmpty(globalRecordId), "POST records returned no globalRecordId");
        var uniqueKey = record.GetProperty("uniqueKey").GetInt32();
        Assert.Equal(1, record.GetProperty("recStatus").GetInt32());
        Assert.Equal(value, record.GetProperty("values").GetProperty(storedName).GetString(), StringComparer.Ordinal);
        Assert.Equal(
            $"/api/forms/{viewId.ToString(CultureInfo.InvariantCulture)}/records/{Uri.EscapeDataString(globalRecordId)}",
            created.Headers.Location?.OriginalString);

        var stored = await ReadStoredAsync(physical, globalRecordId, ct);
        Assert.Equal(1, stored.RecStatus);
        Assert.Equal(value, stored.Value, StringComparer.Ordinal);

        var reread = await GetJsonAsync(client, $"api/forms/{viewId}/records/{Uri.EscapeDataString(globalRecordId)}", ct);
        Assert.Equal(globalRecordId, reread.GetProperty("globalRecordId").GetString(), StringComparer.Ordinal);
        Assert.Equal(value, reread.GetProperty("values").GetProperty(storedName).GetString(), StringComparer.Ordinal);

        // Equality search: no '%', '*' or '?' in the value, so it is compared whole, quote included, and the GUID
        // makes the own record its only match.
        var equality = await SearchAsync(client, viewId, storedName, value, ct);
        var equalityItem = Assert.Single(equality.GetProperty("items").EnumerateArray());
        Assert.Equal(globalRecordId, equalityItem.GetProperty("globalRecordId").GetString(), StringComparer.Ordinal);
        Assert.Equal(1, equality.GetProperty("total").GetInt32());
        Assert.False(equality.GetProperty("truncated").GetBoolean());
        if (gridColumns.Contains(storedName, StringComparer.Ordinal))
        {
            Assert.Equal(value, equalityItem.GetProperty("values").GetProperty(storedName).GetString(), StringComparer.Ordinal);
        }

        // Wildcard search: the API's matches equal the direct-SQL matches of the same pattern over the active set,
        // in UniqueKey order and capped at SearchCap.
        var wildcard = await SearchAsync(client, viewId, storedName, CommentMarkerCriterion, ct);
        var expected = await ReadLikeMatchesAsync(physical, CommentMarkerLikePattern, ct);
        var wildcardIds = ItemIds(wildcard);
        var total = wildcard.GetProperty("total").GetInt32();
        Assert.Equal(expected.Count, total);
        Assert.Equal(total > SearchCap, wildcard.GetProperty("truncated").GetBoolean());
        Assert.Equal(expected.Take(SearchCap), wildcardIds, StringComparer.Ordinal);
        Assert.Contains(globalRecordId, expected, StringComparer.Ordinal);
        if (total <= SearchCap)
        {
            Assert.Contains(globalRecordId, wildcardIds, StringComparer.Ordinal);
        }

        // The own marker's prefix narrows the same comment-marker pattern to the own record, so the record is found
        // by a wildcard criterion even once reruns have pushed it past the cap of the broad search. LastName cannot
        // be named twice in one search, so the narrowing goes into its one criterion.
        var narrowed = await SearchAsync(client, viewId, storedName, marker + CommentMarkerCriterion, ct);
        var narrowedItem = Assert.Single(narrowed.GetProperty("items").EnumerateArray());
        Assert.Equal(globalRecordId, narrowedItem.GetProperty("globalRecordId").GetString(), StringComparer.Ordinal);
        Assert.Equal(1, narrowed.GetProperty("total").GetInt32());
        Assert.False(narrowed.GetProperty("truncated").GetBoolean());

        // All prior base-table key pairs are unchanged, and the pair returned by the POST is the only addition.
        var baseKeysAfter = await ReadBaseKeysAsync(physical, ct);
        Assert.Empty(baseKeysBefore.Except(baseKeysAfter));
        Assert.Equal((uniqueKey, globalRecordId), Assert.Single(baseKeysAfter.Except(baseKeysBefore)));
    }

    // The form is found through the API by its stored name, as the client finds it.
    private static async Task<int> ResolveViewIdAsync(HttpClient client, CancellationToken ct)
    {
        var forms = await GetJsonAsync(client, "api/forms", ct);
        var form = Assert.Single(
            forms.EnumerateArray(),
            item => string.Equals(item.GetProperty("name").GetString(), FormName, StringComparison.Ordinal));
        return form.GetProperty("viewId").GetInt32();
    }

    private static JsonElement FindField(JsonElement definition, string name) =>
        Assert.Single(
            definition.GetProperty("pages").EnumerateArray().SelectMany(page => page.GetProperty("fields").EnumerateArray()),
            field => string.Equals(field.GetProperty("name").GetString(), name, StringComparison.OrdinalIgnoreCase));

    // A writable text field with no pattern stores any text, and its effective maxLength must hold the value.
    private static void AssertWritableUnpatternedText(JsonElement field, int valueLength)
    {
        Assert.Equal("text", field.GetProperty("fieldType").GetString());
        Assert.False(field.GetProperty("unsupported").GetBoolean());

        var validation = field.GetProperty("validation");
        Assert.False(validation.GetProperty("readOnly").GetBoolean());
        Assert.Equal(JsonValueKind.Null, validation.GetProperty("pattern").ValueKind);

        var maxLength = validation.GetProperty("maxLength");
        Assert.True(
            maxLength.ValueKind == JsonValueKind.Null || maxLength.GetInt32() >= valueLength,
            $"{FieldName} holds at most {maxLength} characters; the test value has {valueLength}");
    }

    private static async Task<JsonElement> SearchAsync(
        HttpClient client, int viewId, string field, string value, CancellationToken ct)
    {
        var body = WriteJson(writer =>
        {
            writer.WriteStartObject();
            writer.WriteStartArray("criteria");
            writer.WriteStartObject();
            writer.WriteString("field", field);
            writer.WriteString("value", value);
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
        });

        using var response = await SendJsonAsync(client, HttpMethod.Post, $"api/forms/{viewId}/records/search", body, ct);
        return await ReadJsonAsync(response, HttpStatusCode.OK, "POST records/search", ct);
    }

    private static string SaveBody(string field, string value) => WriteJson(writer =>
    {
        writer.WriteStartObject();
        writer.WriteStartObject("values");
        writer.WriteString(field, value);
        writer.WriteEndObject();
        writer.WriteEndObject();
    });

    private static string WriteJson(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Encoder = RelaxedEncoder }))
        {
            write(writer);
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static async Task<HttpResponseMessage> SendJsonAsync(
        HttpClient client, HttpMethod method, string path, string body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path)
        {
            Content = new StringContent(body, Encoding.UTF8, JsonMediaType),
        };
        return await client.SendAsync(request, ct);
    }

    private static async Task<JsonElement> GetJsonAsync(HttpClient client, string path, CancellationToken ct)
    {
        using var response = await client.GetAsync(path, ct);
        return await ReadJsonAsync(response, HttpStatusCode.OK, $"GET {path}", ct);
    }

    // Problem bodies carry no SQL, connection text or field value, so the body is safe to show on a failure.
    private static async Task<JsonElement> ReadJsonAsync(
        HttpResponseMessage response, HttpStatusCode expected, string what, CancellationToken ct)
    {
        var text = await response.Content.ReadAsStringAsync(ct);
        Assert.True(response.StatusCode == expected, $"{what} returned {(int)response.StatusCode}: {text}");
        Assert.Equal(JsonMediaType, response.Content.Headers.ContentType?.MediaType);

        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static string[] ItemIds(JsonElement searchResponse) =>
        [.. searchResponse.GetProperty("items").EnumerateArray()
            .Select(item => item.GetProperty("globalRecordId").GetString() ?? string.Empty)];

    // The base table is metaViews.Name, the field's page table metaViews.Name + metaFields.PageId, and its column
    // metaFields.Name, each resolved to its catalog spelling the way the store resolves it.
    private async Task<PhysicalField> ResolvePhysicalFieldAsync(int viewId, string fieldName, CancellationToken ct)
    {
        await using var connection = await _fixture.Database.OpenAsync(ct);

        var viewName = await connection.QuerySingleAsync<string>(new CommandDefinition(
            "SELECT [Name] FROM [dbo].[metaViews] WHERE [ViewId] = @viewId",
            new { viewId },
            cancellationToken: ct));

        // Names are compared here, not in SQL, so the database collation cannot decide the match.
        var metaFields = await connection.QueryAsync<(string Name, int? PageId)>(new CommandDefinition(
            "SELECT [Name], [PageId] FROM [dbo].[metaFields] WHERE [ViewId] = @viewId",
            new { viewId },
            cancellationToken: ct));
        var metaField = Assert.Single(
            metaFields,
            row => string.Equals(row.Name, fieldName, StringComparison.OrdinalIgnoreCase));
        var pageId = Assert.NotNull(metaField.PageId);

        var tables = (await connection.QueryAsync<(int ObjectId, string Name)>(new CommandDefinition(
            "SELECT [object_id], [name] FROM sys.tables WHERE [schema_id] = SCHEMA_ID(N'dbo')",
            cancellationToken: ct))).ToArray();
        var tableNames = tables.Select(table => table.Name).ToArray();
        var baseTable = CatalogSpelling(tableNames, viewName);
        var pageTable = CatalogSpelling(tableNames, viewName + pageId.ToString(CultureInfo.InvariantCulture));

        var baseColumns = await ColumnsAsync(connection, ObjectIdOf(tables, baseTable), ct);
        var pageColumns = await ColumnsAsync(connection, ObjectIdOf(tables, pageTable), ct);

        return new PhysicalField(
            baseTable,
            pageTable,
            CatalogSpelling(baseColumns, "UniqueKey"),
            CatalogSpelling(baseColumns, "RecStatus"),
            CatalogSpelling(baseColumns, "GlobalRecordId"),
            CatalogSpelling(pageColumns, "GlobalRecordId"),
            CatalogSpelling(pageColumns, metaField.Name));
    }

    private static async Task<string[]> ColumnsAsync(SqlConnection connection, int objectId, CancellationToken ct) =>
        [.. await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT [name] FROM sys.columns WHERE [object_id] = @objectId",
            new { objectId },
            cancellationToken: ct))];

    private static int ObjectIdOf(IEnumerable<(int ObjectId, string Name)> tables, string catalogName) =>
        Assert.Single(tables, table => string.Equals(table.Name, catalogName, StringComparison.Ordinal)).ObjectId;

    private async Task<HashSet<(int UniqueKey, string GlobalRecordId)>> ReadBaseKeysAsync(
        PhysicalField physical, CancellationToken ct)
    {
        await using var connection = await _fixture.Database.OpenAsync(ct);
        var keys = await connection.QueryAsync<(int UniqueKey, string GlobalRecordId)>(new CommandDefinition(
            $"SELECT {Quote(physical.UniqueKey)}, {Quote(physical.BaseGlobalRecordId)} FROM {physical.BaseRef}",
            cancellationToken: ct));
        return keys.ToHashSet();
    }

    // The base row's status and the page row's column, both keyed by the record's GlobalRecordId.
    private async Task<(int RecStatus, string? Value)> ReadStoredAsync(
        PhysicalField physical, string globalRecordId, CancellationToken ct)
    {
        await using var connection = await _fixture.Database.OpenAsync(ct);

        var statuses = await connection.QueryAsync<int>(new CommandDefinition(
            $"SELECT CAST(b.{Quote(physical.RecStatus)} AS int) FROM {physical.BaseRef} AS b " +
            $"WHERE b.{Quote(physical.BaseGlobalRecordId)} = @id",
            KeyParameter(globalRecordId),
            cancellationToken: ct));

        var values = await connection.QueryAsync<string?>(new CommandDefinition(
            $"SELECT p.{Quote(physical.Field)} FROM {physical.PageRef} AS p " +
            $"WHERE p.{Quote(physical.PageGlobalRecordId)} = @id",
            KeyParameter(globalRecordId),
            cancellationToken: ct));

        return (Assert.Single(statuses), Assert.Single(values));
    }

    // The active records whose field matches the pattern, in UniqueKey order, over the same left join of the base
    // table to the page table that a search over the field reads.
    private async Task<IReadOnlyList<string>> ReadLikeMatchesAsync(
        PhysicalField physical, string pattern, CancellationToken ct)
    {
        var parameters = new DynamicParameters();
        parameters.Add("pattern", pattern, DbType.String, size: -1);

        await using var connection = await _fixture.Database.OpenAsync(ct);
        var ids = await connection.QueryAsync<string>(new CommandDefinition(
            $"SELECT b.{Quote(physical.BaseGlobalRecordId)} FROM {physical.BaseRef} AS b " +
            $"LEFT JOIN {physical.PageRef} AS p ON p.{Quote(physical.PageGlobalRecordId)} = b.{Quote(physical.BaseGlobalRecordId)} " +
            $"WHERE b.{Quote(physical.RecStatus)} = 1 AND p.{Quote(physical.Field)} LIKE @pattern " +
            $"ORDER BY b.{Quote(physical.UniqueKey)}",
            parameters,
            cancellationToken: ct));
        return [.. ids];
    }

    private static DynamicParameters KeyParameter(string globalRecordId)
    {
        var parameters = new DynamicParameters();
        parameters.Add("id", globalRecordId, DbType.String, size: -1);
        return parameters;
    }

    // An exact match wins; otherwise exactly one catalog name may match ignoring case.
    private static string CatalogSpelling(IReadOnlyList<string> catalog, string name) =>
        catalog.FirstOrDefault(entry => string.Equals(entry, name, StringComparison.Ordinal))
        ?? Assert.Single(catalog, entry => string.Equals(entry, name, StringComparison.OrdinalIgnoreCase));

    // Catalog names are bracket-quoted with any ']' doubled, so every name quotes safely.
    private static string Quote(string name) => $"[{name.Replace("]", "]]", StringComparison.Ordinal)}]";

    private sealed record PhysicalField(
        string BaseTable,
        string PageTable,
        string UniqueKey,
        string RecStatus,
        string BaseGlobalRecordId,
        string PageGlobalRecordId,
        string Field)
    {
        public string BaseRef => $"[dbo].{Quote(BaseTable)}";

        public string PageRef => $"[dbo].{Quote(PageTable)}";
    }
}
