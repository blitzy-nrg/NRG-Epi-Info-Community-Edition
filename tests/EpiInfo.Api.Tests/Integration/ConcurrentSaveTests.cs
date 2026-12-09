using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Dapper;
using EpiInfo.Api.Tests.Infrastructure;
using EpiInfo.Domain.Contracts;
using Xunit;
using Xunit.Abstractions;

namespace EpiInfo.Api.Tests.Integration;

/// <summary>
/// Proves that overlapping writes of one form keep each save whole: concurrent updates of one FoodHistory record
/// both succeed and the later commit wins on both pages, a reader racing them only ever sees one committed state,
/// and the records list counts and returns the same rows while records are being created.
/// </summary>
/// <remarks>
/// <para>
/// Every write targets records this class creates, each carrying an <c>it-&lt;guid&gt;</c> marker; seeded rows are
/// only read. Field names come from the form definition and table and column names from the catalog, so the test
/// holds no literal about the seeded schema beyond the form name and the marker field.
/// </para>
/// <para>
/// Each race runs under a two-minute budget and every loop under an iteration cap, so a lock wait that never ends
/// fails the test instead of hanging the run. No request is retried: a 503 such as a deadlock is a failure that
/// names the status and the problem code.
/// </para>
/// </remarks>
[Collection(IntegrationCollection.Name)]
[Trait("Category", "Integration")]
public sealed class ConcurrentSaveTests
{
    private const string FormName = "FoodHistory";

    // The text field that carries the marker; the records list's q filter must reach it, so it is a grid column.
    private const string MarkerFieldName = "LastName";

    private const string TextFieldType = "text";

    private const string UpdateOperation = "update";

    private const int Rounds = 5;

    private const int CreatedRecords = 20;

    private const int ListPageSize = 50;

    private const int MaxReads = 20_000;

    private const int MaxListCalls = 20_000;

    // The longest value this class writes into a chosen field: "it-init-" followed by a 32-digit guid.
    private const int LongestValueLength = 40;

    private const string JsonMediaType = "application/json";

    private static readonly TimeSpan RaceBudget = TimeSpan.FromMinutes(2);

    // The API writes camelCase members and field names in stored casing; the web defaults read both, and each
    // value in a values map arrives as a JsonElement.
    private static readonly JsonSerializerOptions WireOptions = new(JsonSerializerDefaults.Web);

    private readonly IntegrationFixture fixture;
    private readonly ITestOutputHelper output;

    public ConcurrentSaveTests(IntegrationFixture fixture, ITestOutputHelper output)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        ArgumentNullException.ThrowIfNull(output);
        this.fixture = fixture;
        this.output = output;
    }

    [Fact]
    public async Task ConcurrentUpdatesOfOneRecordLetTheLaterCommitWinOnBothPagesWithoutMixing()
    {
        using var budget = new CancellationTokenSource(RaceBudget);
        var ct = budget.Token;

        await using var host = await ApiHost.StartAsync(
            new ApiHostOptions { Connection = ApiHostConnection.TestDatabase }, ct);
        var form = await ReadFormAsync(host.Client, ct);

        var marker = MarkerField(form);
        var pages = form.Pages.OrderBy(page => page.Position).ToArray();
        Assert.True(pages.Length >= 2, $"{form.Name} has {pages.Length} page(s); two are needed");
        var f2 = WritableTextField(pages[0], exclude: marker);
        var f3 = WritableTextField(pages[1], exclude: marker);

        var g = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        var initial = $"it-init-{g}";
        var created = await CreateAsync(
            host.Client,
            form.ViewId,
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [marker] = $"it-{Guid.NewGuid():N}",
                [f2] = initial,
                [f3] = initial,
            },
            "POST of the raced record",
            ct);
        Assert.Equal(initial, Text(created.Values, f2));
        Assert.Equal(initial, Text(created.Values, f3));
        var recordId = created.GlobalRecordId;
        var recordPath = RecordPath(form.ViewId, recordId);

        var storedRow = await ResolveStoredRowQueryAsync(form, f2, f3, ct);

        var plans = Enumerable.Range(0, Rounds)
            .Select(round => new RoundPlan(round, $"it-A{round}-{g}", $"it-B{round}-{g}"))
            .ToArray();
        var allowed = new HashSet<(string? F2, string? F3)> { (initial, initial) };
        foreach (var plan in plans)
        {
            allowed.Add((plan.A, plan.A));
            allowed.Add((plan.B, plan.B));
        }

        var readerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var roundsFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var samples = new ConcurrentQueue<(string? F2, string? F3)>();
        var readFailures = new ConcurrentQueue<string>();

        var reader = Task.Run(
            () => ReadUntilAsync(host.Client, recordPath, f2, f3, readerStarted, roundsFinished.Task, samples, readFailures, ct),
            ct);
        var rounds = Task.Run(
            async () =>
            {
                try
                {
                    // The reader is already sending when the first pair of updates is released.
                    await readerStarted.Task.WaitAsync(ct);
                    return await RaceRoundsAsync(host.Client, recordPath, recordId, f2, f3, storedRow, plans, ct);
                }
                finally
                {
                    roundsFinished.TrySetResult();
                }
            },
            ct);

        await Task.WhenAll(rounds, reader);
        var winners = await rounds;

        output.WriteLine($"Round winners: {string.Join(", ", winners)}; reader responses: {samples.Count}");

        Assert.True(readFailures.IsEmpty, $"Reads during the updates failed: {string.Join("; ", readFailures.Distinct())}");
        Assert.False(samples.IsEmpty, "The reader received no response while the updates ran");
        var mixed = samples.Where(pair => !allowed.Contains(pair)).Distinct().ToArray();
        Assert.True(
            mixed.Length == 0,
            $"A read returned a state no single save committed ({f2}, {f3}): {string.Join(", ", mixed.Take(5))}");

        // Both updates of every round committed: the writer reports each commit as one audit entry.
        var updates = host.Logs.AuditEntries.Count(entry =>
            StateIs(entry, "Operation", UpdateOperation)
            && StateIs(entry, "GlobalRecordId", recordId)
            && StateIs(entry, "ViewId", form.ViewId.ToString(CultureInfo.InvariantCulture)));
        Assert.Equal(2 * Rounds, updates);
    }

    [Fact]
    public async Task ListTotalsEqualTheirItemsWhileRecordsAreCreated()
    {
        using var budget = new CancellationTokenSource(RaceBudget);
        var ct = budget.Token;

        await using var host = await ApiHost.StartAsync(
            new ApiHostOptions { Connection = ApiHostConnection.TestDatabase }, ct);
        var form = await ReadFormAsync(host.Client, ct);

        var marker = MarkerField(form);
        Assert.True(
            form.GridColumns.Contains(marker, StringComparer.Ordinal),
            $"{marker} is not a grid column of {form.Name}, so the q filter cannot find the created records");

        var m = $"it-{Guid.NewGuid():N}";
        var expectedNames = Enumerable.Range(0, CreatedRecords)
            .Select(i => string.Create(CultureInfo.InvariantCulture, $"{m}-{i:00}"))
            .ToArray();
        var listPath = string.Create(
            CultureInfo.InvariantCulture,
            $"api/forms/{form.ViewId}/records?q={Uri.EscapeDataString(m)}&pageSize={ListPageSize}");

        var creator = Task.Run(
            async () =>
            {
                var ids = new List<string>(CreatedRecords);
                foreach (var name in expectedNames)
                {
                    var record = await CreateAsync(
                        host.Client,
                        form.ViewId,
                        new Dictionary<string, string?>(StringComparer.Ordinal) { [marker] = name },
                        $"POST of {name}",
                        ct);
                    Assert.Equal(name, Text(record.Values, marker));
                    ids.Add(record.GlobalRecordId);
                }

                return ids;
            },
            ct);

        var lister = Task.Run(
            async () =>
            {
                var totals = new List<int>();
                while (!creator.IsCompleted && totals.Count < MaxListCalls)
                {
                    totals.Add((await ListAsync(host.Client, listPath, marker, m, ct)).Total);
                }

                return totals;
            },
            ct);

        await Task.WhenAll(creator, lister);
        var createdIds = await creator;
        var totals = await lister;

        var final = await ListAsync(host.Client, listPath, marker, m, ct);
        totals.Add(final.Total);

        output.WriteLine($"List totals seen while creating: {string.Join(", ", totals)}");

        Assert.Equal(CreatedRecords, final.Total);
        Assert.Equal(
            createdIds.Order(StringComparer.Ordinal),
            final.Items.Select(item => item.GlobalRecordId).Order(StringComparer.Ordinal));
        Assert.Equal(expectedNames, final.Items.Select(item => Text(item.Values, marker)));

        var decreases = totals.Zip(totals.Skip(1)).Any(step => step.Second < step.First);
        Assert.False(decreases, $"The list total went down while records were only created: {string.Join(", ", totals)}");
    }

    // Each round releases both updates from one gate, so they are in flight together and serialise only on the
    // form's write lock. Returns which update's pair was stored in each round.
    private async Task<IReadOnlyList<string>> RaceRoundsAsync(
        HttpClient client,
        string recordPath,
        string recordId,
        string f2,
        string f3,
        StoredRowQuery storedRow,
        IReadOnlyList<RoundPlan> plans,
        CancellationToken ct)
    {
        var winners = new List<string>(plans.Count);
        await using var connection = await fixture.Database.OpenAsync(ct);

        foreach (var plan in plans)
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var putA = Task.Run(
                async () =>
                {
                    await gate.Task.WaitAsync(ct);
                    return await UpdateAsync(client, recordPath, f2, f3, plan.A, $"PUT A of round {plan.Round}", ct);
                },
                ct);
            var putB = Task.Run(
                async () =>
                {
                    await gate.Task.WaitAsync(ct);
                    return await UpdateAsync(client, recordPath, f2, f3, plan.B, $"PUT B of round {plan.Round}", ct);
                },
                ct);

            var start = TruncateToSecond(DateTime.Now);
            gate.SetResult();
            var responses = await Task.WhenAll(putA, putB);
            var end = DateTime.Now;

            var (a, b) = (responses[0], responses[1]);
            foreach (var (response, value, name) in new[] { (a, plan.A, "A"), (b, plan.B, "B") })
            {
                Assert.Equal(recordId, response.GlobalRecordId);
                Assert.Equal(1, response.RecStatus);
                Assert.True(
                    Text(response.Values, f2) == value && Text(response.Values, f3) == value,
                    $"Round {plan.Round}: PUT {name} answered ({Text(response.Values, f2)}, {Text(response.Values, f3)}), not its own values");
            }

            var row = await connection.QuerySingleAsync<(string? F2, string? F3, DateTime? LastSaveTime)>(
                new CommandDefinition(storedRow.Sql, new { id = recordId }, cancellationToken: ct));
            var storedPair = (row.F2, row.F3);
            var pairA = (plan.A, plan.A);
            var pairB = (plan.B, plan.B);
            Assert.True(
                storedPair == pairA || storedPair == pairB,
                $"Round {plan.Round}: the stored row holds ({row.F2}, {row.F3}), which neither update saved on both pages");
            Assert.NotEqual(storedPair == pairA ? pairB : pairA, storedPair);
            winners.Add(storedPair == pairA ? "A" : "B");

            // The writer stamps the save once it holds the form's lock, so the later commit carries the later
            // stamp, and the stored stamp must lie within this round.
            Assert.True(row.LastSaveTime is not null, $"Round {plan.Round}: LastSaveTime is NULL after two updates");
            Assert.True(
                row.LastSaveTime >= start && row.LastSaveTime <= end,
                $"Round {plan.Round}: LastSaveTime {row.LastSaveTime:O} lies outside the round, {start:O} to {end:O}");
        }

        return winners;
    }

    // Reads the record by id until the rounds finish, recording the pair of every 200 response and the status of
    // every other one; at least one read is always sent.
    private static async Task ReadUntilAsync(
        HttpClient client,
        string recordPath,
        string f2,
        string f3,
        TaskCompletionSource started,
        Task roundsFinished,
        ConcurrentQueue<(string? F2, string? F3)> samples,
        ConcurrentQueue<string> failures,
        CancellationToken ct)
    {
        started.TrySetResult();
        var reads = 0;
        do
        {
            using var response = await client.GetAsync(recordPath, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (response.StatusCode == HttpStatusCode.OK)
            {
                var record = Deserialize<RecordDto>(body);
                samples.Enqueue((Text(record.Values, f2), Text(record.Values, f3)));
            }
            else
            {
                failures.Enqueue($"GET by id answered {Describe(response.StatusCode, body)}");
            }

            reads++;
        }
        while (!roundsFinished.IsCompleted && reads < MaxReads);
    }

    // The form as the API defines it, found by name in the forms list; its id must be the one metaViews holds.
    private async Task<FormInfo> ReadFormAsync(HttpClient client, CancellationToken ct)
    {
        using var forms = JsonDocument.Parse(await GetOkAsync(client, "api/forms", "GET of the forms list", ct));
        var summary = Assert.Single(
            forms.RootElement.EnumerateArray(),
            item => string.Equals(item.GetProperty("name").GetString(), FormName, StringComparison.Ordinal));
        var viewId = summary.GetProperty("viewId").GetInt32();
        Assert.Equal(fixture.ViewIds[FormName], viewId);

        var path = string.Create(CultureInfo.InvariantCulture, $"api/forms/{viewId}");
        using var definition = JsonDocument.Parse(await GetOkAsync(client, path, "GET of the form definition", ct));
        var root = definition.RootElement;

        var pages = root.GetProperty("pages").EnumerateArray()
            .Select(page => new PageInfo(
                page.GetProperty("pageId").GetInt32(),
                page.GetProperty("position").GetInt32(),
                [.. page.GetProperty("fields").EnumerateArray().Select(ReadField).OrderBy(field => field.TabIndex)]))
            .ToArray();
        var gridColumns = root.GetProperty("gridColumns").EnumerateArray()
            .Select(column => column.GetString() ?? string.Empty)
            .ToArray();

        return new FormInfo(viewId, root.GetProperty("name").GetString() ?? string.Empty, pages, gridColumns);
    }

    private static FieldInfo ReadField(JsonElement field)
    {
        var validation = field.GetProperty("validation");
        var maxLength = validation.GetProperty("maxLength");
        return new FieldInfo(
            field.GetProperty("name").GetString() ?? string.Empty,
            field.GetProperty("fieldType").GetString() ?? string.Empty,
            field.GetProperty("tabIndex").GetInt32(),
            validation.GetProperty("readOnly").GetBoolean(),
            validation.GetProperty("pattern").GetString(),
            maxLength.ValueKind == JsonValueKind.Null ? null : maxLength.GetInt32());
    }

    // The marker field in its stored casing; it must accept the longest marker this class writes.
    private static string MarkerField(FormInfo form)
    {
        var matches = form.Pages
            .SelectMany(page => page.Fields)
            .Where(field => string.Equals(field.Name, MarkerFieldName, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        Assert.True(matches.Length == 1, $"{form.Name} has {matches.Length} field(s) named {MarkerFieldName}");
        Assert.True(IsWritableText(matches[0]), $"{matches[0].Name} is not a writable text field without a pattern");
        return matches[0].Name;
    }

    // The page's first writable text field in tab order, other than the marker field.
    private static string WritableTextField(PageInfo page, string exclude)
    {
        var chosen = page.Fields.FirstOrDefault(field =>
            IsWritableText(field) && !string.Equals(field.Name, exclude, StringComparison.OrdinalIgnoreCase));
        Assert.True(chosen is not null, $"Page {page.PageId} has no writable text field without a pattern besides {exclude}");
        return chosen.Name;
    }

    private static bool IsWritableText(FieldInfo field) =>
        string.Equals(field.FieldType, TextFieldType, StringComparison.Ordinal)
        && !field.ReadOnly
        && field.Pattern is null
        && (field.MaxLength is null || field.MaxLength >= LongestValueLength);

    // One statement that reads the two raced columns and the base LastSaveTime of a record. Every table and column
    // is spelled as the catalog holds it, matched exactly first and otherwise by the only case-insensitive match,
    // and bracket-quoted; the record id is the only value and is bound.
    private async Task<StoredRowQuery> ResolveStoredRowQueryAsync(FormInfo form, string f2, string f3, CancellationToken ct)
    {
        await using var connection = await fixture.Database.OpenAsync(ct);
        var catalog = (await connection.QueryAsync<(string TableName, string ColumnName)>(new CommandDefinition(
                "SELECT t.[name] AS [TableName], c.[name] AS [ColumnName] FROM sys.tables AS t " +
                "JOIN sys.columns AS c ON c.[object_id] = t.[object_id] WHERE t.[schema_id] = SCHEMA_ID(N'dbo')",
                cancellationToken: ct)))
            .GroupBy(row => row.TableName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Select(row => row.ColumnName).ToArray(), StringComparer.Ordinal);

        string Table(string name) => CatalogSpelling(catalog.Keys, name, "table");
        string Column(string table, string name) => CatalogSpelling(catalog[table], name, $"column of {table}");
        string PageTable(string field) => Table(form.Name + form.Pages
            .Single(page => page.Fields.Any(candidate => string.Equals(candidate.Name, field, StringComparison.Ordinal)))
            .PageId.ToString(CultureInfo.InvariantCulture));

        var baseTable = Table(form.Name);
        var table2 = PageTable(f2);
        var table3 = PageTable(f3);
        var baseId = Quote(Column(baseTable, "GlobalRecordId"));

        return new StoredRowQuery(
            $"SELECT p2.{Quote(Column(table2, f2))} AS [F2], p3.{Quote(Column(table3, f3))} AS [F3], " +
            $"b.{Quote(Column(baseTable, "LastSaveTime"))} AS [LastSaveTime] " +
            $"FROM {QuoteTable(baseTable)} AS b " +
            $"LEFT JOIN {QuoteTable(table2)} AS p2 ON p2.{Quote(Column(table2, "GlobalRecordId"))} = b.{baseId} " +
            $"LEFT JOIN {QuoteTable(table3)} AS p3 ON p3.{Quote(Column(table3, "GlobalRecordId"))} = b.{baseId} " +
            $"WHERE b.{baseId} = @id");
    }

    private static string CatalogSpelling(IEnumerable<string> names, string wanted, string kind)
    {
        var all = names.ToArray();
        var exact = all.FirstOrDefault(name => string.Equals(name, wanted, StringComparison.Ordinal));
        if (exact is not null)
        {
            return exact;
        }

        var matches = all.Where(name => string.Equals(name, wanted, StringComparison.OrdinalIgnoreCase)).ToArray();
        Assert.True(matches.Length == 1, $"The catalog holds {matches.Length} {kind} matching {wanted}");
        return matches[0];
    }

    private static string Quote(string identifier) => $"[{identifier.Replace("]", "]]", StringComparison.Ordinal)}]";

    private static string QuoteTable(string table) => $"[dbo].{Quote(table)}";

    private static async Task<RecordDto> CreateAsync(
        HttpClient client,
        int viewId,
        IReadOnlyDictionary<string, string?> values,
        string what,
        CancellationToken ct)
    {
        var path = string.Create(CultureInfo.InvariantCulture, $"api/forms/{viewId}/records");
        var (status, body) = await SendJsonAsync(client, HttpMethod.Post, path, values, ct);
        Assert.True(status == HttpStatusCode.Created, $"{what} answered {Describe(status, body)}; expected 201");
        return Deserialize<RecordDto>(body);
    }

    private static async Task<RecordDto> UpdateAsync(
        HttpClient client,
        string recordPath,
        string f2,
        string f3,
        string value,
        string what,
        CancellationToken ct)
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal) { [f2] = value, [f3] = value };
        var (status, body) = await SendJsonAsync(client, HttpMethod.Put, recordPath, values, ct);
        Assert.True(status == HttpStatusCode.OK, $"{what} answered {Describe(status, body)}; expected 200");
        return Deserialize<RecordDto>(body);
    }

    // One page of the marker's records; the total and the items must describe the same state.
    private static async Task<ListResponse> ListAsync(
        HttpClient client,
        string listPath,
        string marker,
        string markerValue,
        CancellationToken ct)
    {
        var list = Deserialize<ListResponse>(await GetOkAsync(client, listPath, "GET of the records list", ct));
        Assert.True(
            list.Total == list.Items.Count,
            $"The records list answered total {list.Total} with {list.Items.Count} item(s)");
        Assert.Equal(1, list.Page);
        Assert.Equal(ListPageSize, list.PageSize);
        Assert.All(list.Items, item => Assert.StartsWith(markerValue, Text(item.Values, marker), StringComparison.Ordinal));
        return list;
    }

    private static async Task<string> GetOkAsync(HttpClient client, string path, string what, CancellationToken ct)
    {
        using var response = await client.GetAsync(path, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{what} answered {Describe(response.StatusCode, body)}; expected 200");
        return body;
    }

    // The body is sent with its length, so the API reads it as a declared body.
    private static async Task<(HttpStatusCode Status, string Body)> SendJsonAsync(
        HttpClient client,
        HttpMethod method,
        string path,
        IReadOnlyDictionary<string, string?> values,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { values }, WireOptions), Encoding.UTF8, JsonMediaType),
        };
        using var response = await client.SendAsync(request, ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(ct));
    }

    private static T Deserialize<T>(string body)
        where T : class
    {
        var value = JsonSerializer.Deserialize<T>(body, WireOptions);
        Assert.NotNull(value);
        return value;
    }

    // The status with the problem code when the body carries one; problem codes are fixed words, never values.
    private static string Describe(HttpStatusCode status, string body)
    {
        var code = string.Empty;
        try
        {
            using var problem = JsonDocument.Parse(body);
            if (problem.RootElement.ValueKind == JsonValueKind.Object
                && problem.RootElement.TryGetProperty("code", out var value)
                && value.ValueKind == JsonValueKind.String)
            {
                code = " " + value.GetString();
            }
        }
        catch (JsonException)
        {
            code = " (no problem body)";
        }

        return string.Create(CultureInfo.InvariantCulture, $"{(int)status}{code}");
    }

    // A text-family value of a values map: a JSON string, or null for no value.
    private static string? Text(IReadOnlyDictionary<string, object?> values, string field)
    {
        Assert.True(values.TryGetValue(field, out var value), $"The values map has no entry for {field}");
        if (value is null)
        {
            return null;
        }

        var element = Assert.IsType<JsonElement>(value);
        if (element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        Assert.True(element.ValueKind == JsonValueKind.String, $"{field} holds a JSON {element.ValueKind}, not text");
        return element.GetString();
    }

    private static bool StateIs(CapturedLog entry, string key, string expected) =>
        entry.State.TryGetValue(key, out var value) && string.Equals(value, expected, StringComparison.Ordinal);

    private static string RecordPath(int viewId, string globalRecordId) =>
        string.Create(CultureInfo.InvariantCulture, $"api/forms/{viewId}/records/{Uri.EscapeDataString(globalRecordId)}");

    private static DateTime TruncateToSecond(DateTime value) =>
        new(value.Ticks - (value.Ticks % TimeSpan.TicksPerSecond), value.Kind);

    private sealed record FormInfo(int ViewId, string Name, IReadOnlyList<PageInfo> Pages, IReadOnlyList<string> GridColumns);

    private sealed record PageInfo(int PageId, int Position, IReadOnlyList<FieldInfo> Fields);

    private sealed record FieldInfo(string Name, string FieldType, int TabIndex, bool ReadOnly, string? Pattern, int? MaxLength);

    private sealed record RoundPlan(int Round, string A, string B);

    private sealed record StoredRowQuery(string Sql);
}
