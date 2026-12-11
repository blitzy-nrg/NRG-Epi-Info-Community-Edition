using System.Data;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Dapper;
using EpiInfo.Api.Errors;
using EpiInfo.Api.Tests.Infrastructure;
using Microsoft.Data.SqlClient;
using Xunit;
using Xunit.Sdk;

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

    [Theory]
    [InlineData(true, 245)]
    [InlineData(false, 208)]
    public async Task DirectSqlCommandFailuresDoNotReportValuesOrObjectNames(bool conversion, int number)
    {
        var marker = $"sqlmarker_{Guid.NewGuid():N}";
        var failure = await Record.ExceptionAsync(() => _fixture.Database.RunAsync("run the negative control", async connection =>
        {
            await using var command = connection.CreateCommand();
            if (conversion)
            {
                command.CommandText = "SELECT CAST(@value AS int)";
                command.Parameters.Add("@value", SqlDbType.NVarChar, marker.Length).Value = marker;
            }
            else
            {
                // The identifier is generated here, not supplied by a caller, and is intentionally absent from the catalog.
                command.CommandText = $"SELECT 1 FROM [dbo].{Quote(marker)}";
            }

            return await command.ExecuteScalarAsync();
        }));

        AssertDirectSqlFailure(failure, "run the negative control", number, marker);
    }

    [Fact]
    public async Task DirectSqlOpenDoesNotReportRejectedLoginDetails()
    {
        var marker = $"loginmarker_{Guid.NewGuid():N}";
        var database = _fixture.Database.WithUnknownLogin(marker);
        var failure = await Record.ExceptionAsync(async () =>
        {
            await using var connection = await database.OpenAsync();
        });

        var error = AssertDirectSqlFailure(failure, "open a connection", 18456, marker);
        Assert.False(error.Message.Contains("Login failed", StringComparison.OrdinalIgnoreCase)
            || error.Message.Contains("'sa'", StringComparison.OrdinalIgnoreCase),
            "The diagnostic contains provider login text or a login identity.");
    }

    private DirectSqlException AssertDirectSqlFailure(Exception? failure, string operation, int number, string marker)
    {
        // A failing redaction test must not send the rejected value or provider exception to the report either.
        Assert.True(failure is DirectSqlException, "Expected a report-safe direct SQL exception.");
        Assert.True(failure.InnerException is null, "The diagnostic attaches the original exception.");
        Assert.False(failure.Message.Contains(marker, StringComparison.Ordinal), "The diagnostic contains the marker.");
        var host = TestDatabase.HostLabel(_fixture.Database.DataSource);
        Assert.True(string.Equals($"Direct SQL could not {operation} (SQL_HOST={host}; SqlException {number})",
            failure.Message, StringComparison.Ordinal), "The diagnostic must contain only the operation, host and SQL error number.");
        return (DirectSqlException)failure;
    }

    /// <summary>
    /// A value holding <c>'</c> and <c>;--</c> is stored and returned exactly as sent, and an equality search on it
    /// finds only the record created by the test. The broad <c>*;--*</c> search returns the same IDs as direct SQL
    /// for the pattern, up to the first 200 in ascending <c>UniqueKey</c> order. Its <c>total</c> is the full match
    /// count, and <c>truncated</c> is true exactly when that count exceeds 200. The created record matches in SQL
    /// and is returned when it falls within that cap. The narrowed <c>&lt;marker&gt;*;--*</c> search uses one
    /// <c>LastName</c> criterion and always returns only the created record, with <c>total</c> of 1 and
    /// <c>truncated</c> false.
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

        var body = SaveBody(storedName, value);
        Assert.Contains("O'Hara;--tail", body, StringComparison.Ordinal);
        var baseKeysBefore = await ReadBaseKeysAsync(physical, ct);
        using var created = await SendJsonAsync(client, HttpMethod.Post, $"api/forms/{viewId}/records", body, ct);
        var record = await ReadJsonAsync(created, HttpStatusCode.Created, ct);

        var globalRecordId = record.GetProperty("globalRecordId").GetString();
        Assert.False(string.IsNullOrEmpty(globalRecordId), "POST records returned no globalRecordId");
        var uniqueKey = record.GetProperty("uniqueKey").GetInt32();
        Assert.Equal(1, record.GetProperty("recStatus").GetInt32());
        Assert.True(record.GetProperty("values").GetProperty(storedName).ValueEquals(value),
            "The created record must return the submitted text verbatim.");
        Assert.True(string.Equals(
            $"/api/forms/{viewId.ToString(CultureInfo.InvariantCulture)}/records/{Uri.EscapeDataString(globalRecordId)}",
            created.Headers.Location?.OriginalString, StringComparison.Ordinal),
            "The create Location must point to the newly created record.");

        var stored = await ReadStoredAsync(physical, globalRecordId, ct);
        Assert.Equal(1, stored.RecStatus);
        Assert.True(string.Equals(value, stored.Value, StringComparison.Ordinal), "SQL must store the submitted text verbatim.");

        var reread = await GetJsonAsync(client, $"api/forms/{viewId}/records/{Uri.EscapeDataString(globalRecordId)}", ct);
        Assert.True(reread.GetProperty("globalRecordId").ValueEquals(globalRecordId),
            "The by-id read must return the created record.");
        Assert.True(reread.GetProperty("values").GetProperty(storedName).ValueEquals(value),
            "The by-id read must return the submitted text verbatim.");

        // Equality search: no '%', '*' or '?' in the value, so it is compared whole, quote included, and the GUID
        // makes the own record its only match.
        var equality = await SearchAsync(client, viewId, storedName, value, ct);
        var equalityItem = OnlySearchItem(equality, "Equality search");
        Assert.True(equalityItem.GetProperty("globalRecordId").ValueEquals(globalRecordId),
            "Equality search must return the created record.");
        Assert.Equal(1, equality.GetProperty("total").GetInt32());
        Assert.False(equality.GetProperty("truncated").GetBoolean());
        if (gridColumns.Contains(storedName, StringComparer.Ordinal))
        {
            Assert.True(equalityItem.GetProperty("values").GetProperty(storedName).ValueEquals(value),
                "Equality search must return the submitted text verbatim.");
        }

        // Wildcard search: the API's matches equal the direct-SQL matches of the same pattern over the active set,
        // in UniqueKey order and capped at SearchCap.
        var wildcard = await SearchAsync(client, viewId, storedName, CommentMarkerCriterion, ct);
        var expected = await ReadLikeMatchesAsync(physical, CommentMarkerLikePattern, ct);
        var wildcardIds = ItemIds(wildcard);
        var total = wildcard.GetProperty("total").GetInt32();
        Assert.Equal(expected.Count, total);
        Assert.Equal(total > SearchCap, wildcard.GetProperty("truncated").GetBoolean());
        Assert.True(expected.Take(SearchCap).SequenceEqual(wildcardIds, StringComparer.Ordinal),
            "Wildcard search must return the same ordered record ids as the SQL oracle, up to the result cap.");
        Assert.True(expected.Contains(globalRecordId, StringComparer.Ordinal), "SQL must match the created record.");
        if (total <= SearchCap)
        {
            Assert.True(wildcardIds.Contains(globalRecordId, StringComparer.Ordinal),
                "The uncapped wildcard result must include the created record.");
        }

        // The own marker's prefix narrows the same comment-marker pattern to the own record, so the record is found
        // by a wildcard criterion even once reruns have pushed it past the cap of the broad search. LastName cannot
        // be named twice in one search, so the narrowing goes into its one criterion.
        var narrowed = await SearchAsync(client, viewId, storedName, marker + CommentMarkerCriterion, ct);
        var narrowedItem = OnlySearchItem(narrowed, "Narrowed wildcard search");
        Assert.True(narrowedItem.GetProperty("globalRecordId").ValueEquals(globalRecordId),
            "Narrowed wildcard search must return the created record.");
        Assert.Equal(1, narrowed.GetProperty("total").GetInt32());
        Assert.False(narrowed.GetProperty("truncated").GetBoolean());

        // All prior base-table key pairs are unchanged, and the pair returned by the POST is the only addition.
        var baseKeysAfter = await ReadBaseKeysAsync(physical, ct);
        Assert.False(baseKeysBefore.Except(baseKeysAfter).Any(), "The create must not remove existing record keys.");
        Assert.True(baseKeysAfter.Except(baseKeysBefore).SequenceEqual([(uniqueKey, globalRecordId)]),
            "The create must add exactly the returned record key.");
    }

    // The form is found through the API by its stored name, as the client finds it.
    private static async Task<int> ResolveViewIdAsync(HttpClient client, CancellationToken ct)
    {
        var forms = await GetJsonAsync(client, "api/forms", ct);
        var matches = forms.EnumerateArray()
            .Where(item => item.GetProperty("name").ValueEquals(FormName))
            .ToArray();
        Assert.True(matches.Length == 1, $"GET /api/forms must return exactly one summary for {FormName}.");
        return matches[0].GetProperty("viewId").GetInt32();
    }

    private static JsonElement FindField(JsonElement definition, string name)
    {
        var matches = definition.GetProperty("pages").EnumerateArray()
            .SelectMany(page => page.GetProperty("fields").EnumerateArray())
            .Where(field => string.Equals(field.GetProperty("name").GetString(), name, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        Assert.True(matches.Length == 1, $"The definition must list exactly one field named {name}.");
        return matches[0];
    }

    // A writable text field with no pattern stores any text, and its effective maxLength must hold the value.
    private static void AssertWritableUnpatternedText(JsonElement field, int valueLength)
    {
        Assert.True(field.GetProperty("fieldType").ValueEquals("text"), $"{FieldName} must be a text field.");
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
        return await ReadJsonAsync(response, HttpStatusCode.OK, ct);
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
        return await ReadJsonAsync(response, HttpStatusCode.OK, ct);
    }

    // A redaction regression can put submitted data in a problem body, so only report known codes.
    private static async Task<JsonElement> ReadJsonAsync(
        HttpResponseMessage response, HttpStatusCode expected, CancellationToken ct)
    {
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        var diagnostic = $"{ApiHost.DescribeRequest(response.RequestMessage)} answered {(int)response.StatusCode} "
            + $"({ApiHost.DescribeMediaType(mediaType)}), expected {(int)expected} ({JsonMediaType})";

        try
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            if (response.StatusCode != expected || !string.Equals(mediaType, JsonMediaType, StringComparison.Ordinal))
            {
                var code = string.Equals(mediaType, "application/problem+json", StringComparison.OrdinalIgnoreCase)
                    ? ReadProblemCode(text)
                    : null;
                throw new XunitException(code is null ? diagnostic : $"{diagnostic}; problem code: {code}");
            }

            using var document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            throw new XunitException($"{diagnostic}; response body could not be read as JSON");
        }
    }

    private static string? ReadProblemCode(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("code", out var member)
                && member.ValueKind == JsonValueKind.String && member.GetString() is { } code && ProblemCodes.IsKnown(code)
                ? code
                : null;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static JsonElement OnlySearchItem(JsonElement response, string step)
    {
        var items = response.GetProperty("items");
        Assert.Equal(JsonValueKind.Array, items.ValueKind);
        Assert.True(items.GetArrayLength() == 1, $"{step} must return exactly one item; found {items.GetArrayLength()}.");
        return items[0];
    }

    private static string[] ItemIds(JsonElement searchResponse) =>
        [.. searchResponse.GetProperty("items").EnumerateArray()
            .Select(item => item.GetProperty("globalRecordId").GetString() ?? string.Empty)];

    // The base table is metaViews.Name, the field's page table metaViews.Name + metaFields.PageId, and its column
    // metaFields.Name, each resolved to its catalog spelling the way the store resolves it.
    private Task<PhysicalField> ResolvePhysicalFieldAsync(int viewId, string fieldName, CancellationToken ct) =>
        _fixture.Database.RunAsync("resolve the physical field", async connection =>
        {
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
        }, ct);

    private static async Task<string[]> ColumnsAsync(SqlConnection connection, int objectId, CancellationToken ct) =>
        [.. await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT [name] FROM sys.columns WHERE [object_id] = @objectId",
            new { objectId },
            cancellationToken: ct))];

    private static int ObjectIdOf(IEnumerable<(int ObjectId, string Name)> tables, string catalogName) =>
        Assert.Single(tables, table => string.Equals(table.Name, catalogName, StringComparison.Ordinal)).ObjectId;

    private Task<HashSet<(int UniqueKey, string GlobalRecordId)>> ReadBaseKeysAsync(
        PhysicalField physical, CancellationToken ct) =>
        _fixture.Database.RunAsync("read the base record keys", async connection =>
        {
            var keys = await connection.QueryAsync<(int UniqueKey, string GlobalRecordId)>(new CommandDefinition(
                $"SELECT {Quote(physical.UniqueKey)}, {Quote(physical.BaseGlobalRecordId)} FROM {physical.BaseRef}",
                cancellationToken: ct));
            return keys.ToHashSet();
        }, ct);

    // The base row's status and the page row's column, both keyed by the record's GlobalRecordId.
    private Task<(int RecStatus, string? Value)> ReadStoredAsync(
        PhysicalField physical, string globalRecordId, CancellationToken ct) =>
        _fixture.Database.RunAsync("read the stored record", async connection =>
        {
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
        }, ct);

    // The active records whose field matches the pattern, in UniqueKey order, over the same left join of the base
    // table to the page table that a search over the field reads.
    private Task<IReadOnlyList<string>> ReadLikeMatchesAsync(
        PhysicalField physical, string pattern, CancellationToken ct) =>
        _fixture.Database.RunAsync<IReadOnlyList<string>>("read the matching record identifiers", async connection =>
        {
            var parameters = new DynamicParameters();
            parameters.Add("pattern", pattern, DbType.String, size: -1);

            var ids = await connection.QueryAsync<string>(new CommandDefinition(
                $"SELECT b.{Quote(physical.BaseGlobalRecordId)} FROM {physical.BaseRef} AS b " +
                $"LEFT JOIN {physical.PageRef} AS p ON p.{Quote(physical.PageGlobalRecordId)} = b.{Quote(physical.BaseGlobalRecordId)} " +
                $"WHERE b.{Quote(physical.RecStatus)} = 1 AND p.{Quote(physical.Field)} LIKE @pattern " +
                $"ORDER BY b.{Quote(physical.UniqueKey)}",
                parameters,
                cancellationToken: ct));
            return [.. ids];
        }, ct);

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
