using System.Collections.Frozen;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dapper;
using EpiInfo.Api.Errors;
using EpiInfo.Api.Tests.Infrastructure;
using Microsoft.Data.SqlClient;
using Xunit;
using Xunit.Sdk;

namespace EpiInfo.Api.Tests.Scenarios;

/// <summary>One field of a form definition, as the scenario tests read it from <c>GET /api/forms/{viewId}</c>.</summary>
/// <param name="Name">The field name in its stored <c>metaFields.Name</c> casing.</param>
/// <param name="FieldType">The definition's <c>fieldType</c>, for example <c>text</c> or <c>unsupported</c>.</param>
/// <param name="PageId">The <c>metaPages.PageId</c> of the field's page.</param>
/// <param name="UnsupportedType">The <c>metaFieldTypes</c> name of an unsupported field; null otherwise.</param>
internal sealed record ScenarioField(string Name, string FieldType, int PageId, string? UnsupportedType)
{
    // A record's values object has one entry per field of these types. Label, group and unsupported fields have none,
    // even when an unsupported field has a page-table column, as with seeded FoodHistory Yes/No fields.
    private static readonly FrozenSet<string> DataFieldTypes = FrozenSet.ToFrozenSet(
        ["text", "multiline", "number", "date", "checkbox", "option", "legalValues"], StringComparer.Ordinal);

    /// <summary>True when the field has an entry in a record's <c>values</c>.</summary>
    public bool IsData => DataFieldTypes.Contains(FieldType);
}

/// <summary>
/// The HTTP, JSON and direct-SQL helpers shared by the scenario tests of this folder
/// (<see cref="DataScenarioTests"/>, <c>CheckCodeScenarioTests</c> and <c>GeocodeScenarioTests</c>).
/// </summary>
/// <remarks>
/// Responses are parsed with <see cref="JsonDocument"/>. Callers read only the members they need, so unused members
/// such as the form definition's <c>canInsert</c> and <c>canUpdate</c> do not affect them. Returned elements are
/// cloned so they remain valid after the parsed document is disposed. Direct SQL is read-only and
/// parameterised; the only identifiers placed in statement text are metadata names quoted by <see cref="Quote"/>.
/// </remarks>
internal static class ScenarioApi
{
    /// <summary>The media type of every successful JSON response.</summary>
    public const string JsonMediaType = "application/json";

    /// <summary>The problem response media type. <c>GET /health</c> returns 503 as <c>application/json</c>.</summary>
    public const string ProblemMediaType = "application/problem+json";

    /// <summary>
    /// <c>GET /api/forms</c>: asserts 200 <c>application/json</c> and returns each form name, compared ordinally,
    /// mapped to its <c>viewId</c>.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, int>> FormIdsAsync(HttpClient client, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(client);

        var forms = await GetJsonAsync(client, "/api/forms", ct);
        Assert.True(forms.ValueKind == JsonValueKind.Array, $"GET /api/forms answered {Describe(forms)}, not an array");

        var ids = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var summary in forms.EnumerateArray())
        {
            var name = RequiredString(summary, "name", "a form summary");
            var viewId = RequiredInt32(summary, "viewId", $"form summary {name}");
            Assert.True(ids.TryAdd(name, viewId), $"GET /api/forms lists the form {name} more than once");
        }

        return ids.ToFrozenDictionary(StringComparer.Ordinal);
    }

    /// <summary>The <c>viewId</c> that <c>GET /api/forms</c> gives <paramref name="formName"/>, compared ordinally.</summary>
    public static async Task<int> ViewIdAsync(HttpClient client, string formName, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(formName);

        var ids = await FormIdsAsync(client, ct);
        Assert.True(
            ids.TryGetValue(formName, out var viewId),
            $"GET /api/forms does not list the form {formName}; it lists [{string.Join(", ", ids.Keys)}]");
        return viewId;
    }

    /// <summary><c>GET /api/forms/{viewId}</c>: asserts 200 <c>application/json</c> and returns the definition.</summary>
    public static async Task<JsonElement> GetDefinitionAsync(HttpClient client, int viewId, CancellationToken ct)
    {
        var definition = await GetJsonAsync(client, Invariant($"/api/forms/{viewId}"), ct);
        Assert.True(
            definition.ValueKind == JsonValueKind.Object,
            $"GET /api/forms/{viewId} answered {Describe(definition)}, not an object");
        return definition;
    }

    /// <summary>
    /// <c>GET</c> of <paramref name="path"/>: asserts 200 <c>application/json</c> and returns the body.
    /// </summary>
    public static async Task<JsonElement> GetJsonAsync(HttpClient client, string path, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(path);

        using var response = await client.GetAsync(path, ct);
        return await ReadJsonAsync(response, HttpStatusCode.OK, JsonMediaType, ct);
    }

    /// <summary>Every field of every page of <paramref name="definition"/>, in response order.</summary>
    public static IReadOnlyList<ScenarioField> Fields(JsonElement definition)
    {
        Assert.True(
            definition.TryGetProperty("pages", out var pages) && pages.ValueKind == JsonValueKind.Array,
            "The form definition has no pages array");

        var fields = new List<ScenarioField>();
        foreach (var page in pages.EnumerateArray())
        {
            Assert.True(
                page.TryGetProperty("fields", out var pageFields) && pageFields.ValueKind == JsonValueKind.Array,
                "A page of the form definition has no fields array");

            foreach (var field in pageFields.EnumerateArray())
            {
                var context = $"definition field {fields.Count + 1}";
                var name = RequiredString(field, "name", context);
                var unsupportedType = field.TryGetProperty("unsupportedType", out var type) && type.ValueKind == JsonValueKind.String
                    ? type.GetString()
                    : null;
                fields.Add(new ScenarioField(
                    name,
                    RequiredString(field, "fieldType", context),
                    RequiredInt32(field, "pageId", context),
                    unsupportedType));
            }
        }

        return fields.AsReadOnly();
    }

    /// <summary>The data fields of <paramref name="definition"/> (<see cref="ScenarioField.IsData"/>), in response order.</summary>
    public static IReadOnlyList<ScenarioField> DataFields(JsonElement definition) =>
        Fields(definition).Where(field => field.IsData).ToList().AsReadOnly();

    /// <summary>
    /// The stored name of the one field among <paramref name="fields"/> whose name equals <paramref name="name"/>
    /// ignoring case, as the API matches request names.
    /// </summary>
    public static string StoredName(IReadOnlyList<ScenarioField> fields, string name)
    {
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentNullException.ThrowIfNull(name);

        var matches = fields.Where(field => StringComparer.OrdinalIgnoreCase.Equals(field.Name, name)).ToList();
        Assert.True(
            matches.Count == 1,
            $"The name {name} resolves to {matches.Count} fields of the form definition; expected exactly one");
        return matches[0].Name;
    }

    /// <summary>A UTF-8 <c>application/json</c> request body holding <paramref name="body"/>.</summary>
    public static StringContent JsonBody(JsonNode body)
    {
        ArgumentNullException.ThrowIfNull(body);
        return new StringContent(body.ToJsonString(), Encoding.UTF8, JsonMediaType);
    }

    /// <summary>
    /// Asserts that <paramref name="response"/> has the status <paramref name="expected"/> and the media type
    /// <paramref name="mediaType"/>, and returns its JSON body. Failures report HTTP metadata, not the body.
    /// </summary>
    public static async Task<JsonElement> ReadJsonAsync(
        HttpResponseMessage response, HttpStatusCode expected, string mediaType, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(mediaType);

        var actualMediaType = response.Content.Headers.ContentType?.MediaType;
        var diagnostic = $"{ApiHost.DescribeRequest(response.RequestMessage)} answered {(int)response.StatusCode} "
            + $"({ApiHost.DescribeMediaType(actualMediaType)}), expected {(int)expected} ({ApiHost.DescribeMediaType(mediaType)})";

        try
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            if (response.StatusCode != expected || !string.Equals(actualMediaType, mediaType, StringComparison.OrdinalIgnoreCase))
            {
                var code = string.Equals(actualMediaType, ProblemMediaType, StringComparison.OrdinalIgnoreCase)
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

    /// <summary>
    /// Asserts the problem body of a non-2xx response: <c>status</c> and <c>code</c> as given, and <c>type</c>
    /// <c>about:blank</c>.
    /// </summary>
    public static void AssertProblem(JsonElement problem, int status, string code)
    {
        ArgumentNullException.ThrowIfNull(code);

        Assert.True(problem.ValueKind == JsonValueKind.Object, $"The problem body {Describe(problem)} is not an object");
        Assert.True(
            problem.TryGetProperty("status", out var statusMember) && statusMember.TryGetInt32(out var actualStatus) && actualStatus == status,
            $"The problem body {Describe(problem)} does not carry status {status}");
        Assert.True(
            problem.TryGetProperty("code", out var codeMember) && codeMember.ValueKind == JsonValueKind.String
                && string.Equals(codeMember.GetString(), code, StringComparison.Ordinal),
            $"The problem body {Describe(problem)} does not carry code {code}");
        Assert.True(
            problem.TryGetProperty("type", out var typeMember) && typeMember.ValueKind == JsonValueKind.String
                && string.Equals(typeMember.GetString(), "about:blank", StringComparison.Ordinal),
            $"The problem body {Describe(problem)} does not carry type about:blank");
    }

    /// <summary>
    /// True when both JSON scalars are null (an absent element counts as null), both strings equal ordinally, both
    /// numbers equal as <see cref="double"/>, or both the same boolean; false for every other combination.
    /// </summary>
    public static bool ScalarEquals(JsonElement a, JsonElement b)
    {
        if (IsNull(a) || IsNull(b))
        {
            return IsNull(a) && IsNull(b);
        }

        return (a.ValueKind, b.ValueKind) switch
        {
            (JsonValueKind.String, JsonValueKind.String) =>
                string.Equals(a.GetString(), b.GetString(), StringComparison.Ordinal),
            (JsonValueKind.Number, JsonValueKind.Number) =>
                a.TryGetDouble(out var left) && b.TryGetDouble(out var right) && left == right,
            (JsonValueKind.True or JsonValueKind.False, JsonValueKind.True or JsonValueKind.False) =>
                a.ValueKind == b.ValueKind,
            _ => false,
        };
    }

    /// <summary>The JSON shape of <paramref name="element"/>, without values or unknown member names.</summary>
    public static string Describe(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Undefined => "(absent)",
        JsonValueKind.Object => DescribeObject(element),
        JsonValueKind.Array => $"Array ({element.GetArrayLength()} items)",
        JsonValueKind.True or JsonValueKind.False => "Boolean",
        _ => element.ValueKind.ToString(),
    };

    // Unexpected property names may themselves carry values. Report only known wire member names.
    private static readonly string[] KnownMembers =
    [
        "assigned", "cleared", "code", "command", "count", "detail", "diagnostics", "dialogs", "disabled",
        "enabled", "errors", "fields", "form", "globalRecordId", "items", "line", "message", "name",
        "pages", "position", "recStatus", "severity", "status", "title", "type", "uniqueKey",
        "unsupportedCheckCode", "values", "viewId",
    ];

    private static string DescribeObject(JsonElement element)
    {
        var count = element.EnumerateObject().Count();
        var names = string.Join(", ", KnownMembers.Where(name => element.TryGetProperty(name, out _)));
        return names.Length == 0 ? $"Object ({count} members)" : $"Object ({count} members; known: {names})";
    }

    /// <summary>
    /// Brackets one identifier and doubles each <c>]</c> in it. Callers pass only names read from metadata
    /// (<c>metaViews.Name</c>, <c>metaPages.PageId</c>), never scenario text.
    /// </summary>
    public static string Quote(string identifier)
    {
        ArgumentNullException.ThrowIfNull(identifier);
        return "[" + identifier.Replace("]", "]]", StringComparison.Ordinal) + "]";
    }

    /// <summary>The <c>metaViews.Name</c> of <paramref name="viewId"/>, which is also the form's base-table name.</summary>
    public static async Task<string> ReadFormNameAsync(SqlConnection connection, int viewId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);

        return await TestDatabase.GuardAsync(connection, "read the form name", async () =>
        {
            var names = (await connection.QueryAsync<string>(new CommandDefinition(
                "SELECT [Name] FROM [dbo].[metaViews] WHERE [ViewId] = @viewId", new { viewId }, cancellationToken: ct))).ToList();
            Assert.True(names.Count == 1, $"metaViews holds {names.Count} rows with ViewId {viewId}; expected one");
            return names[0];
        }, ct);
    }

    /// <summary>
    /// The check-code program of <paramref name="viewId"/>, read directly from <c>metaViews.CheckCode</c>; null when
    /// the form has no program.
    /// </summary>
    public static async Task<string?> ReadProgramAsync(SqlConnection connection, int viewId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);

        var programs = (await connection.QueryAsync<string?>(new CommandDefinition(
            "SELECT [CheckCode] FROM [dbo].[metaViews] WHERE [ViewId] = @viewId", new { viewId }, cancellationToken: ct))).ToList();
        Assert.True(programs.Count == 1, $"metaViews holds {programs.Count} rows with ViewId {viewId}; expected one");
        return programs[0];
    }

    /// <summary>
    /// The 1-based line of the first line of <paramref name="program"/> that satisfies <paramref name="predicate"/>.
    /// Lines split on <c>\n</c> with a trailing <c>\r</c> removed, as diagnostics count them.
    /// </summary>
    public static int LineOf(string program, Func<string, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(predicate);

        var lines = program.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();
        var index = Array.FindIndex(lines, line => predicate(line));
        Assert.True(index >= 0, "No line of the check-code program satisfies the condition");
        return index + 1;
    }

    /// <summary>
    /// The page-table names of <paramref name="viewId"/>: <paramref name="formName"/> followed by each
    /// <c>metaPages.PageId</c>, in <c>metaPages.Position</c> order.
    /// </summary>
    public static async Task<IReadOnlyList<string>> PageTablesAsync(
        SqlConnection connection, int viewId, string formName, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(formName);

        return await TestDatabase.GuardAsync(connection, "read the page tables", async () =>
        {
            var pageIds = await connection.QueryAsync<int>(new CommandDefinition(
                "SELECT [PageId] FROM [dbo].[metaPages] WHERE [ViewId] = @viewId ORDER BY [Position], [PageId]",
                new { viewId },
                cancellationToken: ct));
            var tables = pageIds.Select(pageId => formName + pageId.ToString(CultureInfo.InvariantCulture)).ToList();
            Assert.True(tables.Count > 0, $"metaPages holds no page for {formName} (ViewId {viewId})");
            return tables.AsReadOnly();
        }, ct);
    }

    /// <summary>
    /// Every column of the row of <c>[dbo].[<paramref name="table"/>]</c> whose <c>GlobalRecordId</c> is
    /// <paramref name="globalRecordId"/>, keyed by column name ignoring case, with SQL NULL as null; null when the
    /// table holds no such row.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, object?>?> ReadRowAsync(
        SqlConnection connection, string table, string globalRecordId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(globalRecordId);

        return await TestDatabase.GuardAsync(connection, "read the scenario record", async () =>
        {
            var rows = await connection.QueryAsync(new CommandDefinition(
                $"SELECT * FROM [dbo].{Quote(table)} WHERE [GlobalRecordId] = @id",
                new { id = globalRecordId },
                cancellationToken: ct));

            var read = new List<IReadOnlyDictionary<string, object?>>();
            foreach (IDictionary<string, object?> row in rows)
            {
                var columns = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (var (column, value) in row)
                {
                    Assert.True(
                        columns.TryAdd(column, value is DBNull ? null : value),
                        $"[dbo].{Quote(table)} has two columns named {column} ignoring case");
                }

                read.Add(columns.AsReadOnly());
            }

            Assert.True(read.Count <= 1, $"[dbo].{Quote(table)} holds {read.Count} rows for record {globalRecordId}");
            return read.Count == 0 ? null : read[0];
        }, ct);
    }

    /// <summary>True when both rows are absent, or both hold the same columns with equal values.</summary>
    public static bool RowEquals(IReadOnlyDictionary<string, object?>? a, IReadOnlyDictionary<string, object?>? b) =>
        RowDifferences(a, b).Count == 0;

    /// <summary>
    /// What differs between two reads of one row: <c>(row absent before)</c> or <c>(row absent after)</c>, or the
    /// name of each column whose value differs or that only one read holds. Values are never included.
    /// </summary>
    public static IReadOnlyList<string> RowDifferences(
        IReadOnlyDictionary<string, object?>? before, IReadOnlyDictionary<string, object?>? after)
    {
        if (before is null || after is null)
        {
            return (before, after) switch
            {
                (null, null) => [],
                (null, _) => ["(row absent before)"],
                _ => ["(row absent after)"],
            };
        }

        var differing = new List<string>();
        foreach (var (column, value) in before)
        {
            if (!after.TryGetValue(column, out var current) || !StoredEqual(value, current))
            {
                differing.Add(column);
            }
        }

        differing.AddRange(after.Keys.Where(column => !before.ContainsKey(column)));
        return differing.AsReadOnly();
    }

    private static bool StoredEqual(object? left, object? right) => (left, right) switch
    {
        (byte[] first, byte[] second) => first.AsSpan().SequenceEqual(second),
        _ => Equals(left, right),
    };

    private static bool IsNull(JsonElement element) =>
        element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined;

    private static string RequiredString(JsonElement element, string member, string context)
    {
        Assert.True(
            element.ValueKind == JsonValueKind.Object
                && element.TryGetProperty(member, out var value)
                && value.ValueKind == JsonValueKind.String,
            $"The member {member} of {context} is missing or is not a string: {Describe(element)}");
        // GetString returns null only for a JSON null, which the assertion above has excluded.
        return element.GetProperty(member).GetString()!;
    }

    private static int RequiredInt32(JsonElement element, string member, string context)
    {
        Assert.True(
            element.ValueKind == JsonValueKind.Object
                && element.TryGetProperty(member, out var value)
                && value.ValueKind == JsonValueKind.Number
                && value.TryGetInt32(out _),
            $"The member {member} of {context} is missing or is not a 32-bit integer: {Describe(element)}");
        return element.GetProperty(member).GetInt32();
    }

    private static string Invariant(FormattableString text) => FormattableString.Invariant(text);
}


/// <summary>
/// SC-9, P0 half: the in-scope <c>save</c>, <c>load</c> and <c>navigate</c> scenarios of
/// <c>testdata/scenarios/check_code_scenarios.json</c>, run through the real API against the seeded
/// <c>EpiRehearsal</c> database, and the accounting that every in-scope scenario runs in exactly one theory.
/// </summary>
/// <remarks>
/// <para>
/// Scenario data is read from <see cref="ScenarioCatalog"/> at run time; this class holds only the treatment of
/// each kind. Every <c>expect</c> member of a kind is checked against the members that treatment asserts, so an
/// expectation the file adds later fails the row instead of being ignored.
/// </para>
/// <para>
/// The class writes nothing. Its only POSTs are the <c>save</c> scenarios, which must be rejected, and the base-table
/// count read by direct SQL before and after each one proves no row was written; the serial collection keeps every
/// other writer out between the two reads.
/// </para>
/// </remarks>
[Collection(IntegrationCollection.Name)]
[Trait("Category", "Integration")]
public sealed class DataScenarioTests : IAsyncLifetime
{
    private const string GapsHeading = "## Gaps";
    private const string ItemColumnHeader = "Item or criterion";

    // Bounds each test: at most a few dozen API calls and direct reads.
    private static readonly TimeSpan CallTimeout = TimeSpan.FromMinutes(2);

    private static readonly Regex GapIdPattern = new(@"^G-\d{2,}$", RegexOptions.CultureInvariant);

    // An escaped pipe (\|) inside a markdown cell is text, not a cell boundary.
    private static readonly Regex CellSeparator = new(@"(?<!\\)\|", RegexOptions.CultureInvariant);

    private static readonly Regex AlignmentCell = new(@"^:?-{3,}:?$", RegexOptions.CultureInvariant);

    private readonly IntegrationFixture fixture;
    private readonly CancellationTokenSource timeout = new(CallTimeout);
    private ApiHost? host;

    public DataScenarioTests(IntegrationFixture fixture)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        this.fixture = fixture;
    }

    private ApiHost Host => host ?? throw new InvalidOperationException("The API host has not been started");

    /// <summary>Starts the API on the integration database.</summary>
    public async Task InitializeAsync() =>
        host = await ApiHost.StartAsync(new ApiHostOptions { Connection = ApiHostConnection.TestDatabase }, timeout.Token);

    /// <summary>Stops the API.</summary>
    public async Task DisposeAsync()
    {
        try
        {
            if (host is not null)
            {
                await host.DisposeAsync();
            }
        }
        finally
        {
            timeout.Dispose();
        }
    }

    /// <summary>
    /// One in-scope data scenario, for each of its forms (<c>*</c> is both seeded forms): a <c>save</c> is rejected
    /// with <c>validation_failed</c> naming its field and writes nothing; a <c>load</c> (DATA-01) leaves every stored
    /// column unchanged; a <c>navigate</c> (DATA-02) finds a soft-deleted record retained, marked deleted, counted
    /// only with deleted records, and at its all-records position.
    /// </summary>
    /// <param name="scenarioId">The scenario id, compared ordinally.</param>
    [Theory]
    [MemberData(nameof(ScenarioCatalog.DataScenarioIds), MemberType = typeof(ScenarioCatalog))]
    public async Task DataScenario(string scenarioId)
    {
        var scenario = ScenarioCatalog.Get(scenarioId);
        Assert.True(scenario.InScope, $"Scenario {scenario.Id} is not in scope, so it is not a data scenario of SC-9");

        var ct = timeout.Token;
        foreach (var form in scenario.Forms)
        {
            var viewId = await ScenarioApi.ViewIdAsync(Host.Client, form, ct);
            Assert.True(
                fixture.ViewIds.TryGetValue(form, out var storedViewId) && storedViewId == viewId,
                $"Scenario {scenario.Id}: GET /api/forms gives {form} the viewId {viewId}, which metaViews does not hold for it");

            switch (scenario.Kind)
            {
                case ScenarioKind.Save:
                    await AssertSaveRejectedAsync(scenario, form, viewId, ct);
                    break;
                case ScenarioKind.Load:
                    await AssertLoadWritesNothingAsync(scenario, form, viewId, ct);
                    break;
                case ScenarioKind.Navigate:
                    await AssertDeletedRecordRetainedAsync(scenario, form, viewId, ct);
                    break;
                default:
                    Assert.Fail($"Scenario {scenario.Id}: the kind {scenario.Kind} (event {scenario.Event}) is not a data scenario");
                    break;
            }
        }
    }

    /// <summary>
    /// SC-9 accounting: the data and field-event scenario sets are disjoint, hold 5 and 19 ids, and together equal
    /// the file's 24 in-scope ids. Each mapped field-event gap has exactly one skipped row with the documented gap id
    /// from the Gaps table of <c>docs/parity-notes.md</c>.
    /// </summary>
    [Fact]
    public void ScenarioAccountingIsComplete()
    {
        var fileIds = ReadInScopeIdsFromFile();
        var dataIds = ScenarioCatalog.DataScenarios.Select(scenario => scenario.Id).ToList();
        var fieldEventIds = ScenarioCatalog.FieldEventScenarios.Select(scenario => scenario.Id).ToList();

        var overlap = dataIds.Intersect(fieldEventIds, StringComparer.Ordinal).ToList();
        Assert.True(overlap.Count == 0, $"Scenarios in both the data and the field-event set: [{string.Join(", ", overlap)}]");
        Assert.True(
            dataIds.Distinct(StringComparer.Ordinal).Count() == dataIds.Count
                && fieldEventIds.Distinct(StringComparer.Ordinal).Count() == fieldEventIds.Count,
            "A scenario id repeats within the data or the field-event set");
        Assert.True(dataIds.Count == 5, $"{dataIds.Count} data scenarios, expected 5: [{string.Join(", ", dataIds)}]");
        Assert.True(fieldEventIds.Count == 19, $"{fieldEventIds.Count} field-event scenarios, expected 19");

        var union = dataIds.Concat(fieldEventIds).ToHashSet(StringComparer.Ordinal);
        Assert.True(fileIds.Count == 24, $"The scenario file holds {fileIds.Count} in-scope scenarios, expected 24");
        Assert.True(
            union.SetEquals(fileIds),
            $"The data and field-event sets [{string.Join(", ", union.Order(StringComparer.Ordinal))}] are not the file's " +
            $"in-scope ids [{string.Join(", ", fileIds.Order(StringComparer.Ordinal))}]");
        Assert.True(
            union.SetEquals(ScenarioCatalog.InScopeIds) && ScenarioCatalog.InScopeIds.Count == union.Count,
            $"ScenarioCatalog.InScopeIds [{string.Join(", ", ScenarioCatalog.InScopeIds)}] is not the union of the two sets");

        foreach (var scenarioId in ScenarioCatalog.KnownGaps.Keys)
        {
            Assert.True(
                fieldEventIds.Contains(scenarioId, StringComparer.Ordinal),
                $"KnownGaps names {scenarioId}, which is not an in-scope field-event scenario");
        }

        var gapRows = ReadGapRows(out var itemColumn);
        var remainingGaps = ScenarioCatalog.KnownGaps.ToDictionary(StringComparer.Ordinal);
        foreach (var (scenarioId, gapId) in ScenarioCatalog.KnownGapIds)
        {
            Assert.True(
                remainingGaps.Remove(scenarioId, out var expectedGapId),
                $"KnownGapIds has an unexpected or duplicate row for {scenarioId}");
            Assert.True(
                string.Equals(gapId, expectedGapId, StringComparison.Ordinal),
                $"KnownGapIds reports {gapId} for {scenarioId}; the map names {expectedGapId}");
            Assert.True(GapIdPattern.IsMatch(gapId), $"KnownGaps maps {scenarioId} to {gapId}, which is not a G-<nn> id");

            var mentionsScenario = new Regex(
                @"(?<![A-Za-z0-9-])" + Regex.Escape(scenarioId) + @"(?![A-Za-z0-9-])", RegexOptions.CultureInvariant);
            Assert.True(
                gapRows.Any(cells => cells.Count > itemColumn
                    && string.Equals(cells[0], gapId, StringComparison.Ordinal)
                    && mentionsScenario.IsMatch(cells[itemColumn])),
                $"The Gaps table of docs/parity-notes.md has no {gapId} row whose {ItemColumnHeader} cell names {scenarioId}");
        }

        Assert.Empty(remainingGaps);
    }


    // save: POST the given values as written; the API answers 400 validation_failed whose errors name exactly the
    // expected field in its stored casing, and the base table holds as many rows after the call as before it.
    private async Task AssertSaveRejectedAsync(Scenario scenario, string form, int viewId, CancellationToken ct)
    {
        var label = $"Scenario {scenario.Id} ({form} {scenario.Event})";
        AssertMembers(scenario, "expect", scenario.Expect, "rejected", "field");
        AssertTrueMember(scenario, scenario.Expect, "expect", "rejected");
        var expectedField = StringMember(scenario, scenario.Expect, "expect", "field");

        var client = Host.Client;
        var definition = await ScenarioApi.GetDefinitionAsync(client, viewId, ct);
        var storedField = ScenarioApi.StoredName(ScenarioApi.Fields(definition), expectedField);

        // Names keep the file's casing and values their JSON types, so the API sees exactly the scenario's input.
        var values = new JsonObject();
        foreach (var (name, value) in scenario.Given)
        {
            values[name] = JsonNode.Parse(value.GetRawText());
        }

        var body = new JsonObject { ["values"] = values };

        await using var connection = await fixture.Database.OpenAsync(ct);
        var baseTable = await ScenarioApi.ReadFormNameAsync(connection, viewId, ct);
        var countSql = $"SELECT COUNT(*) FROM [dbo].{ScenarioApi.Quote(baseTable)}";

        var countBefore = await CountAsync(connection, countSql, null, ct);
        JsonElement problem;
        using (var content = ScenarioApi.JsonBody(body))
        using (var response = await client.PostAsync(Invariant($"/api/forms/{viewId}/records"), content, ct))
        {
            problem = await ScenarioApi.ReadJsonAsync(response, HttpStatusCode.BadRequest, ScenarioApi.ProblemMediaType, ct);
        }

        var countAfter = await CountAsync(connection, countSql, null, ct);

        ScenarioApi.AssertProblem(problem, 400, "validation_failed");
        Assert.True(
            problem.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Object,
            $"{label}: the problem body has no errors object: {ScenarioApi.Describe(problem)}");

        var keys = errors.EnumerateObject();
        Assert.True(
            keys.MoveNext() && keys.Current.NameEquals(storedField) && !keys.MoveNext(),
            $"{label}: errors must name exactly [{storedField}]");

        var messages = errors.GetProperty(storedField);
        Assert.True(
            messages.ValueKind == JsonValueKind.Array
                && messages.GetArrayLength() > 0
                && messages.EnumerateArray().All(message =>
                    message.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(message.GetString())),
            $"{label}: errors.{storedField} is not a non-empty list of messages: {ScenarioApi.Describe(messages)}");

        Assert.True(
            countAfter == countBefore,
            $"{label}: [dbo].{ScenarioApi.Quote(baseTable)} held {countBefore} rows before the rejected POST and {countAfter} after it");
    }

    // load (DATA-01): the first, a middle and the last seeded record, in UniqueKey order, load by id and by position
    // with deleted records included, and every base and page column of the three, save stamps included, reads the
    // same after the loads as before them.
    private async Task AssertLoadWritesNothingAsync(Scenario scenario, string form, int viewId, CancellationToken ct)
    {
        var label = $"Scenario {scenario.Id} ({form} {scenario.Event})";

        // The given of a load scenario only describes the record it may use; the treatment loads seeded records
        // chosen by position, so given decides nothing here.
        AssertMembers(scenario, "expect", scenario.Expect, "storedValuesUnchanged");
        AssertTrueMember(scenario, scenario.Expect, "expect", "storedValuesUnchanged");

        await using var connection = await fixture.Database.OpenAsync(ct);
        await SeededRows.AssertAllPresentAsync(connection, form, ct);

        var baseTable = await ScenarioApi.ReadFormNameAsync(connection, viewId, ct);
        IReadOnlyList<string> tables = [baseTable, .. await ScenarioApi.PageTablesAsync(connection, viewId, baseTable, ct)];

        var seededIds = SeededRows.For(form).Select(row => row.GlobalRecordId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var seededKeys = (await TestDatabase.GuardAsync(connection, "read the seeded record keys", () =>
            connection.QueryAsync<(int UniqueKey, string GlobalRecordId)>(new CommandDefinition(
                $"SELECT [UniqueKey], [GlobalRecordId] FROM [dbo].{ScenarioApi.Quote(baseTable)} ORDER BY [UniqueKey]",
                cancellationToken: ct)), ct))
            .Where(row => seededIds.Contains(row.GlobalRecordId))
            .ToList();
        Assert.True(
            seededKeys.Count == seededIds.Count,
            $"{label}: [dbo].{ScenarioApi.Quote(baseTable)} holds {seededKeys.Count} rows of the {seededIds.Count} seeded records");

        var samples = new[] { 0, seededKeys.Count / 2, seededKeys.Count - 1 }.Distinct().Select(index => seededKeys[index]).ToList();

        var before = new List<(string GlobalRecordId, string Table, IReadOnlyDictionary<string, object?>? Row)>();
        foreach (var sample in samples)
        {
            foreach (var table in tables)
            {
                before.Add((sample.GlobalRecordId, table, await ScenarioApi.ReadRowAsync(connection, table, sample.GlobalRecordId, ct)));
            }

            Assert.True(
                before.Single(row => row.GlobalRecordId == sample.GlobalRecordId && row.Table == baseTable).Row is not null,
                $"{label}: [dbo].{ScenarioApi.Quote(baseTable)} holds no row for seeded record {sample.GlobalRecordId}");
        }

        var client = Host.Client;
        foreach (var sample in samples)
        {
            var id = sample.GlobalRecordId;
            var byId = await ScenarioApi.GetJsonAsync(client, RecordPath(viewId, id), ct);
            AssertRecordIdentity(byId, id, sample.UniqueKey, $"{label}: GET record {id}");

            var position = await CountAsync(
                connection,
                $"SELECT COUNT(*) FROM [dbo].{ScenarioApi.Quote(baseTable)} WHERE [UniqueKey] <= @uk",
                new { uk = sample.UniqueKey },
                ct);
            var atPosition = await ScenarioApi.GetJsonAsync(
                client, Invariant($"/api/forms/{viewId}/records/at/{position}?includeDeleted=true"), ct);
            AssertRecordIdentity(atPosition, id, sample.UniqueKey, $"{label}: GET at/{position}?includeDeleted=true");
        }

        foreach (var (id, table, was) in before)
        {
            var now = await ScenarioApi.ReadRowAsync(connection, table, id, ct);
            Assert.True(
                ScenarioApi.RowEquals(was, now),
                $"{label}: loading record {id} changed [dbo].{ScenarioApi.Quote(table)}: " +
                string.Join(", ", ScenarioApi.RowDifferences(was, now)));
        }
    }


    // navigate (DATA-02): the first seeded record, in UniqueKey order, with the given stored status. It is retained
    // (GET by id answers its stored values), marked deleted (recStatus 0), counted only with deleted records, and
    // found at its all-records ordinal, where both DTOs report that ordinal and the all-records count.
    private async Task AssertDeletedRecordRetainedAsync(Scenario scenario, string form, int viewId, CancellationToken ct)
    {
        var label = $"Scenario {scenario.Id} ({form} {scenario.Event})";
        AssertMembers(scenario, "given", scenario.Given, "RecStatus");
        AssertMembers(scenario, "expect", scenario.Expect, "recordRetained", "markedDeleted");
        AssertTrueMember(scenario, scenario.Expect, "expect", "recordRetained");
        AssertTrueMember(scenario, scenario.Expect, "expect", "markedDeleted");

        var givenStatus = Int32Member(scenario, scenario.Given, "given", "RecStatus");
        Assert.True(
            givenStatus == 0,
            $"{label}: markedDeleted expects a soft-deleted record (RecStatus 0), but given RecStatus is {givenStatus}");

        await using var connection = await fixture.Database.OpenAsync(ct);
        await SeededRows.AssertAllPresentAsync(connection, form, ct);

        var baseTable = await ScenarioApi.ReadFormNameAsync(connection, viewId, ct);
        var quotedBase = ScenarioApi.Quote(baseTable);
        var pageTables = (await ScenarioApi.PageTablesAsync(connection, viewId, baseTable, ct)).ToHashSet(StringComparer.Ordinal);

        var deletedIds = SeededRows.Deleted(form).Select(row => row.GlobalRecordId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.True(deletedIds.Count > 0, $"{label}: the seed scripts hold no soft-deleted {form} record");

        var candidates = (await TestDatabase.GuardAsync(connection, "read the deleted record candidates", () =>
            connection.QueryAsync<(int UniqueKey, string GlobalRecordId, short RecStatus)>(new CommandDefinition(
                $"SELECT [UniqueKey], [GlobalRecordId], [RecStatus] FROM [dbo].{quotedBase} ORDER BY [UniqueKey]",
                cancellationToken: ct)), ct))
            .Where(row => deletedIds.Contains(row.GlobalRecordId))
            .ToList();
        Assert.True(candidates.Count > 0, $"{label}: [dbo].{quotedBase} holds none of the seeded soft-deleted records");

        var target = candidates[0];
        var id = target.GlobalRecordId;
        Assert.True(
            target.RecStatus == givenStatus,
            $"{label}: seeded record {id} is stored with RecStatus {target.RecStatus}; the seed scripts give it {givenStatus}");

        var client = Host.Client;
        var definition = await ScenarioApi.GetDefinitionAsync(client, viewId, ct);
        var dataFields = ScenarioApi.DataFields(definition);
        Assert.True(dataFields.Count > 0, $"{label}: the {form} definition has no data field");

        // Retained: the record reads by id, with recStatus 0 and every data field equal to its stored value.
        var byId = await ScenarioApi.GetJsonAsync(client, RecordPath(viewId, id), ct);
        AssertRecordIdentity(byId, id, target.UniqueKey, $"{label}: GET record {id}");
        var returnedStatus = RequiredInt32(byId, "recStatus", label);
        Assert.True(returnedStatus == givenStatus, $"{label}: GET record {id} reports recStatus {returnedStatus}, expected {givenStatus}");

        Assert.True(
            byId.TryGetProperty("values", out var values) && values.ValueKind == JsonValueKind.Object,
            $"{label}: GET record {id} has no values object");
        var keys = values.EnumerateObject().Select(member => member.Name).ToList();
        Assert.True(
            keys.Count == dataFields.Count && keys.ToHashSet(StringComparer.Ordinal).SetEquals(dataFields.Select(field => field.Name)),
            $"{label}: values has {keys.Count} members and must name exactly the {dataFields.Count} data fields of the definition");

        var pageRows = new Dictionary<string, IReadOnlyDictionary<string, object?>?>(StringComparer.Ordinal);
        foreach (var field in dataFields)
        {
            var table = baseTable + field.PageId.ToString(CultureInfo.InvariantCulture);
            Assert.True(pageTables.Contains(table), $"{label}: data field {field.Name} names page {field.PageId}, which metaPages does not hold");

            if (!pageRows.TryGetValue(table, out var pageRow))
            {
                pageRow = await ScenarioApi.ReadRowAsync(connection, table, id, ct);
                pageRows.Add(table, pageRow);
            }

            // A record without a row in this page table reads every field of the page as null.
            object? stored = null;
            if (pageRow is not null)
            {
                Assert.True(
                    pageRow.TryGetValue(field.Name, out stored),
                    $"{label}: [dbo].{ScenarioApi.Quote(table)} has no column for data field {field.Name}");
            }

            var expected = ExpectedScalar(stored, field, label);
            var actual = values.GetProperty(field.Name);
            Assert.True(
                ScenarioApi.ScalarEquals(expected, actual),
                $"{label}: field {field.Name} reads as {ScenarioApi.Describe(actual)} and does not match the stored {ScenarioApi.Describe(expected)} value");
        }

        // Counted only with deleted records: each count is read by direct SQL here, beside the API count it checks.
        var active = await CountAsync(connection, $"SELECT COUNT(*) FROM [dbo].{quotedBase} WHERE [RecStatus] = 1", null, ct);
        var activeApi = RequiredInt32(
            await ScenarioApi.GetJsonAsync(client, Invariant($"/api/forms/{viewId}/records/count"), ct), "count", label);
        var all = await CountAsync(connection, $"SELECT COUNT(*) FROM [dbo].{quotedBase}", null, ct);
        var allApi = RequiredInt32(
            await ScenarioApi.GetJsonAsync(client, Invariant($"/api/forms/{viewId}/records/count?includeDeleted=true"), ct),
            "count",
            label);
        var deleted = await CountAsync(connection, $"SELECT COUNT(*) FROM [dbo].{quotedBase} WHERE [RecStatus] = 0", null, ct);

        Assert.True(activeApi == active, $"{label}: count is {activeApi}; direct SQL counts {active} rows with RecStatus 1");
        Assert.True(allApi == all, $"{label}: count?includeDeleted=true is {allApi}; direct SQL counts {all} rows");
        Assert.True(
            all - active == deleted,
            $"{label}: the counts differ by {all - active}; direct SQL counts {deleted} rows with RecStatus 0");

        // Found at its ordinal over every row; a deleted record's position and count are over every row.
        var position = await CountAsync(
            connection, $"SELECT COUNT(*) FROM [dbo].{quotedBase} WHERE [UniqueKey] <= @uk", new { uk = target.UniqueKey }, ct);
        var atPosition = await ScenarioApi.GetJsonAsync(
            client, Invariant($"/api/forms/{viewId}/records/at/{position}?includeDeleted=true"), ct);
        var atLabel = $"{label}: GET at/{position}?includeDeleted=true";
        AssertRecordIdentity(atPosition, id, target.UniqueKey, atLabel);
        var atStatus = RequiredInt32(atPosition, "recStatus", atLabel);
        Assert.True(atStatus == givenStatus, $"{atLabel} reports recStatus {atStatus}, expected {givenStatus}");

        foreach (var (record, recordLabel) in new[] { (byId, $"{label}: GET record {id}"), (atPosition, atLabel) })
        {
            var reportedPosition = RequiredInt32(record, "position", recordLabel);
            var reportedCount = RequiredInt32(record, "count", recordLabel);
            Assert.True(
                reportedPosition == position && reportedCount == all,
                $"{recordLabel} reports [{reportedPosition}] of {reportedCount}; expected [{position}] of {all}, over every row");
        }
    }

    // The test's own SQL-to-JSON conversion, by the stored CLR type; FieldValueCodec is never used, so the check is
    // independent of the code under test.
    private static JsonElement ExpectedScalar(object? stored, ScenarioField field, string label) => stored switch
    {
        null => JsonSerializer.SerializeToElement<object?>(null),

        // The values shape has null for an empty value, so zero-length stored text reads as null.
        string { Length: 0 } => JsonSerializer.SerializeToElement<object?>(null),
        string text => JsonSerializer.SerializeToElement(text),
        double number => JsonSerializer.SerializeToElement(number),
        float number => JsonSerializer.SerializeToElement((double)number),
        decimal number => JsonSerializer.SerializeToElement(number),
        bool flag => JsonSerializer.SerializeToElement(flag),
        short number => JsonSerializer.SerializeToElement((int)number),
        int number => JsonSerializer.SerializeToElement(number),
        byte number => JsonSerializer.SerializeToElement((int)number),
        DateTime date when string.Equals(field.FieldType, "date", StringComparison.Ordinal) =>
            JsonSerializer.SerializeToElement(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
        _ => throw new XunitException(
            $"{label}: data field {field.Name} is stored as {stored.GetType().Name}, which this test does not convert for its declared field type"),
    };

    private static void AssertRecordIdentity(JsonElement record, string globalRecordId, int uniqueKey, string label)
    {
        Assert.True(record.ValueKind == JsonValueKind.Object, $"{label} answered {ScenarioApi.Describe(record)}, not a record");
        Assert.True(
            record.TryGetProperty("globalRecordId", out var returnedId)
                && returnedId.ValueKind == JsonValueKind.String
                && string.Equals(returnedId.GetString(), globalRecordId, StringComparison.Ordinal),
            $"{label} returned globalRecordId {ScenarioApi.Describe(returnedId)}, expected {globalRecordId}");

        var returnedKey = RequiredInt32(record, "uniqueKey", label);
        Assert.True(returnedKey == uniqueKey, $"{label} returned uniqueKey {returnedKey}, expected {uniqueKey}");
    }

    private static int RequiredInt32(JsonElement element, string member, string label)
    {
        Assert.True(
            element.ValueKind == JsonValueKind.Object
                && element.TryGetProperty(member, out var value)
                && value.ValueKind == JsonValueKind.Number
                && value.TryGetInt32(out _),
            $"{label}: the member {member} is missing or is not a 32-bit integer: {ScenarioApi.Describe(element)}");
        return element.GetProperty(member).GetInt32();
    }

    // Each kind asserts a fixed set of members, so a member the scenario file adds, or one it drops, fails the row.
    private static void AssertMembers(
        Scenario scenario, string part, IReadOnlyDictionary<string, JsonElement> members, params string[] asserted)
    {
        var unknown = members.Keys.Where(name => !asserted.Contains(name, StringComparer.Ordinal)).ToList();
        var missing = asserted.Where(name => !members.ContainsKey(name)).ToList();
        Assert.True(
            unknown.Count == 0 && missing.Count == 0,
            $"Scenario {scenario.Id}: {part} holds [{string.Join(", ", members.Keys)}]; the {scenario.Event} treatment " +
            $"asserts exactly [{string.Join(", ", asserted)}]");
    }

    private static void AssertTrueMember(
        Scenario scenario, IReadOnlyDictionary<string, JsonElement> members, string part, string member)
    {
        // An absent member leaves value undefined, which Describe shows as (absent).
        members.TryGetValue(member, out var value);
        Assert.True(
            value.ValueKind == JsonValueKind.True,
            $"Scenario {scenario.Id}: {part}.{member} is {ScenarioApi.Describe(value)}; the {scenario.Event} treatment asserts only true");
    }

    private static string StringMember(
        Scenario scenario, IReadOnlyDictionary<string, JsonElement> members, string part, string member)
    {
        Assert.True(
            members.TryGetValue(member, out var value) && value.ValueKind == JsonValueKind.String
                && !string.IsNullOrEmpty(value.GetString()),
            $"Scenario {scenario.Id}: {part}.{member} is missing or is not a non-empty string");
        return members[member].GetString()!;
    }

    private static int Int32Member(
        Scenario scenario, IReadOnlyDictionary<string, JsonElement> members, string part, string member)
    {
        Assert.True(
            members.TryGetValue(member, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _),
            $"Scenario {scenario.Id}: {part}.{member} is missing or is not a 32-bit integer");
        return members[member].GetInt32();
    }

    // The in-scope ids of the scenario file, parsed here independently of ScenarioCatalog.
    private static HashSet<string> ReadInScopeIdsFromFile()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(RepositoryPaths.ScenarioFile));
        Assert.True(
            document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("scenarios", out var entries)
                && entries.ValueKind == JsonValueKind.Array,
            "The scenario file has no scenarios array");

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in document.RootElement.GetProperty("scenarios").EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object
                || !entry.TryGetProperty("inScope", out var inScope)
                || inScope.ValueKind != JsonValueKind.True)
            {
                continue;
            }

            Assert.True(
                entry.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(id.GetString()),
                $"An in-scope entry of the scenario file has no string id: {entry.GetRawText()}");
            var text = entry.GetProperty("id").GetString()!;
            Assert.True(ids.Add(text), $"The scenario file lists {text} more than once");
        }

        return ids;
    }

    // The body rows of the first table under the Gaps heading of docs/parity-notes.md, each split into trimmed
    // cells, and the index of its "Item or criterion" column.
    private static IReadOnlyList<IReadOnlyList<string>> ReadGapRows(out int itemColumn)
    {
        var lines = File.ReadAllLines(RepositoryPaths.ParityNotes);
        var start = Array.FindIndex(lines, line => string.Equals(line.TrimEnd(), GapsHeading, StringComparison.Ordinal));
        Assert.True(start >= 0, $"docs/parity-notes.md has no '{GapsHeading}' heading");

        var tableLines = lines
            .Skip(start + 1)
            .TakeWhile(line => !line.StartsWith("## ", StringComparison.Ordinal))
            .Where(line => line.TrimStart().StartsWith('|'))
            .ToList();
        Assert.True(tableLines.Count > 0, "The Gaps section of docs/parity-notes.md holds no table");

        var header = SplitRow(tableLines[0]);
        itemColumn = header.IndexOf(ItemColumnHeader);
        Assert.True(
            itemColumn >= 0,
            $"The Gaps table header [{string.Join(", ", header)}] has no '{ItemColumnHeader}' column");

        return tableLines
            .Skip(1)
            .Select(SplitRow)
            .Where(cells => !cells.All(AlignmentCell.IsMatch))
            .Select(cells => (IReadOnlyList<string>)cells)
            .ToList()
            .AsReadOnly();
    }

    private static List<string> SplitRow(string line)
    {
        var inner = line.Trim();
        if (inner.StartsWith('|'))
        {
            inner = inner[1..];
        }

        if (inner.EndsWith('|') && !inner.EndsWith("\\|", StringComparison.Ordinal))
        {
            inner = inner[..^1];
        }

        return CellSeparator.Split(inner).Select(cell => cell.Trim()).ToList();
    }

    private static Task<int> CountAsync(SqlConnection connection, string sql, object? parameters, CancellationToken ct) =>
        TestDatabase.GuardAsync(connection, "count the scenario rows", () =>
            connection.ExecuteScalarAsync<int>(new CommandDefinition(sql, parameters, cancellationToken: ct)), ct);

    private static string RecordPath(int viewId, string globalRecordId) =>
        Invariant($"/api/forms/{viewId}/records/{Uri.EscapeDataString(globalRecordId)}");

    private static string Invariant(FormattableString text) => FormattableString.Invariant(text);
}
