using System.Collections.Concurrent;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Dapper;
using EpiInfo.Api.Tests.Infrastructure;
using EpiInfo.Data;
using EpiInfo.Data.Records;
using EpiInfo.Domain.Contracts;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;
using Xunit.Abstractions;

namespace EpiInfo.Api.Tests.Integration;

/// <summary>
/// Proves that the later FoodHistory commit wins on both pages and carries the later persisted stamp.
/// GET and list requests are witnessed waiting on in-flight writes and must return a single committed state.
/// </summary>
/// <remarks>
/// <para>
/// Every write targets records this class creates, each carrying an <c>it-&lt;guid&gt;</c> marker; seeded rows are
/// only read. Field names come from the form definition and table and column names from the catalog.
/// </para>
/// <para>
/// The write observer and in-process SqlClient diagnostics witness lock waits without permissions beyond those
/// of the other integration tests. Each hold and the overall race have bounded waits; no request is retried.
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

    // One deadline per hold, including the read dwell and any whole-second boundary wait.
    private static readonly TimeSpan HoldBudget = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(5);
    private static readonly TimeSpan ReadDwell = TimeSpan.FromMilliseconds(100);
    private const int ProbeTimeoutSeconds = 2;

    // The API writes camelCase members and field names in stored casing; the web defaults read both, and each
    // value in a values map arrives as a JsonElement.
    private static readonly JsonSerializerOptions WireOptions = new(JsonSerializerDefaults.Web);

    private readonly IntegrationFixture fixture;
    private readonly ITestOutputHelper output;
    private volatile Action<WriteStep>? activeObservation;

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
        using var commands = new SqlCommands();
        var ct = budget.Token;

        Action<WriteStep> observer = step => activeObservation?.Invoke(step);
        await using var host = await ApiHost.StartAsync(ObservedHostOptions(observer), ct);
        Assert.Same(observer, host.Services.GetRequiredService<DataStoreOptions>().WriteObserver);
        var form = await ReadFormAsync(host.Client, ct);

        var marker = MarkerField(form);
        var pages = form.Pages.OrderBy(page => page.Position).ToArray();
        Assert.True(pages.Length >= 2, $"{form.Name} has {pages.Length} page(s); two are needed");
        var f2 = WritableTextField(pages[0], exclude: marker);
        var f3 = WritableTextField(pages[1], exclude: marker);

        var g = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        var initial = $"it-init-{g}";
        var completedBeforePost = commands.CompletedCount;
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
        commands.AssertObservedSince(completedBeforePost, "the setup POST");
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

        var roundsFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new ReadRequests();
        var reader = ReadUntilAsync(host.Client, recordPath, f2, f3, roundsFinished.Task, requests, ct);
        var rounds = RunRoundsAsync();

        async Task<IReadOnlyList<int>> RunRoundsAsync()
        {
            try
            {
                return await RaceRoundsAsync(host.Client, recordPath, recordId, f2, f3, storedRow, plans, requests, commands, ct);
            }
            finally
            {
                roundsFinished.SetResult();
            }
        }

        await Task.WhenAll(rounds, reader);
        commands.AssertHealthy();
        var witnessed = await rounds;
        var samples = await reader;
        foreach (var ordinal in witnessed)
        {
            Assert.True(samples.ContainsKey(ordinal), $"Witnessed GET #{ordinal} did not return 200");
        }

        var mixed = samples.Where(sample => !allowed.Contains(sample.Value)).Select(sample => sample.Key).ToArray();
        Assert.True(mixed.Length == 0, $"GET request(s) returned a mixed or unknown state: {string.Join(", ", mixed.Take(5))}");
        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture, $"GET by id: {witnessed.Count}/{2 * Rounds} PUTs blocked a GET; {samples.Count} responses."));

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
        using var commands = new SqlCommands();
        var ct = budget.Token;

        Action<WriteStep> observer = step => activeObservation?.Invoke(step);
        await using var host = await ApiHost.StartAsync(ObservedHostOptions(observer), ct);
        Assert.Same(observer, host.Services.GetRequiredService<DataStoreOptions>().WriteObserver);
        var completedBeforeForm = commands.CompletedCount;
        var form = await ReadFormAsync(host.Client, ct);
        commands.AssertObservedSince(completedBeforeForm, "the form reads");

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

        var catalog = await ReadCatalogAsync(ct);
        var baseTable = CatalogSpelling(catalog.Keys, form.Name, "table");
        var firstPage = ResolvePageTable(catalog.Keys, form, form.Pages.OrderBy(page => page.Position).First());
        var requests = new ReadRequests();
        var witnessed = new ConcurrentQueue<int>();
        var failures = new ConcurrentQueue<string>();
        activeObservation = ObserveFirstWriteTo(firstPage, null, "Create", failures, (_, _, _) =>
        {
            // The base INSERT has happened, but none of the pages have been written yet.
            var (ordinal, failure) = WaitForBlockedRead(commands, baseTable, requests, "list", Stopwatch.StartNew(), ct);
            if (failure is null)
            {
                witnessed.Enqueue(ordinal);
            }

            return failure;
        });

        var creator = CreateMarkedRecordsAsync();
        var lister = ListWhileCreatingAsync();
        await Task.WhenAll(creator, lister);
        var createdIds = await creator;
        var samples = await lister;
        var totals = samples.Select(sample => sample.Total).ToArray();
        var responseOrdinals = samples.Select(sample => sample.Ordinal).ToHashSet();

        Assert.True(failures.IsEmpty, string.Join("; ", failures));
        Assert.Equal(CreatedRecords, witnessed.Count);
        foreach (var ordinal in witnessed)
        {
            Assert.True(responseOrdinals.Contains(ordinal), $"Witnessed list #{ordinal} did not return an in-loop response");
        }

        Assert.All(totals, total => Assert.InRange(total, 0, CreatedRecords));
        var decreases = totals.Zip(totals.Skip(1)).Any(step => step.Second < step.First);
        Assert.False(decreases, $"The list total went down while records were only created: {string.Join(", ", totals)}");
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"Lists: {witnessed.Count}/{CreatedRecords} creates blocked a list; {samples.Count} in-loop responses."));

        // The final list is not evidence of overlap.
        var final = await ListAsync(host.Client, listPath, marker, m, ct);
        commands.AssertHealthy();
        Assert.Equal(CreatedRecords, final.Total);
        Assert.Equal(createdIds, final.Items.Select(item => item.GlobalRecordId));
        Assert.Equal(expectedNames, final.Items.Select(item => Text(item.Values, marker)));

        async Task<IReadOnlyList<string>> CreateMarkedRecordsAsync()
        {
            try
            {
                var ids = new List<string>(CreatedRecords);
                foreach (var name in expectedNames)
                {
                    var record = await CreateAsync(
                        host.Client,
                        form.ViewId,
                        new Dictionary<string, string?>(StringComparer.Ordinal) { [marker] = name },
                        "POST of a marked record",
                        ct);
                    Assert.Equal(name, Text(record.Values, marker));
                    ids.Add(record.GlobalRecordId);
                }

                return ids;
            }
            finally
            {
                activeObservation = null;
            }
        }

        async Task<IReadOnlyList<(int Ordinal, int Total)>> ListWhileCreatingAsync()
        {
            var lists = new List<(int Ordinal, int Total)>();
            while (!creator.IsCompleted && lists.Count < MaxListCalls)
            {
                var (ordinal, list) = await requests.SendAsync(() => ListAsync(host.Client, listPath, marker, m, ct));
                lists.Add((ordinal, list.Total));
            }

            return lists;
        }
    }

    // Returns the GET request ordinal witnessed under each PUT's base-row lock.
    private async Task<IReadOnlyList<int>> RaceRoundsAsync(
        HttpClient client,
        string recordPath,
        string recordId,
        string f2,
        string f3,
        StoredRowQuery storedRow,
        IReadOnlyList<RoundPlan> plans,
        ReadRequests requests,
        SqlCommands commands,
        CancellationToken ct)
    {
        var witnessed = new List<int>(2 * plans.Count);
        await using var connection = await fixture.Database.OpenAsync(ct);
        var resource = RecordWriter.AppLockResourcePrefix + storedRow.BaseTable;

        foreach (var plan in plans)
        {
            var label = string.Create(CultureInfo.InvariantCulture, $"Round {plan.Round}");
            var observations = new ConcurrentQueue<SaveObservation>();
            var failures = new ConcurrentQueue<string>();
            DateTime? boundary = null;
            activeObservation = ObserveFirstWriteTo(storedRow.SecondPage, recordId, label, failures, (step, sql, order) =>
            {
                var elapsed = Stopwatch.StartNew();
                // At the second page, the base stamp and first page have been written inside this transaction.
                var snapshot = sql.QuerySingle<(string? F2, string? F3, DateTime? LastSaveTime)>(
                    storedRow.Sql, new { id = recordId }, step.Transaction, commandTimeout: ProbeTimeoutSeconds);

                var (ordinal, failure) = WaitForBlockedRead(commands, storedRow.BaseTable, requests, "GET", elapsed, ct);
                if (failure is not null)
                {
                    return failure;
                }

                if (order == 1)
                {
                    if (!PollUntil(() => commands.Failure is not null || commands.CountAppLockWaiters(connection) == 1,
                        elapsed, ct))
                    {
                        return "the second PUT did not wait on the form lock";
                    }

                    if (commands.Failure is { } diagnosticFailure)
                    {
                        return diagnosticFailure;
                    }

                    // The other PUT is already waiting. Keep it queued until a distinct stamp is possible.
                    var nextSecond = TruncateToSecond(DateTime.Now).AddSeconds(1);
                    if (!PollUntil(() => DateTime.Now >= nextSecond, elapsed, ct))
                    {
                        return "the next whole second was not reached before the hold deadline";
                    }

                    boundary = nextSecond;
                }

                observations.Enqueue(new SaveObservation(order, snapshot.F2, snapshot.LastSaveTime, ordinal));
                return null;
            });

            var start = TruncateToSecond(DateTime.Now);
            RecordDto[] responses;
            try
            {
                responses = await SendQueuedUpdatesAsync(connection, client, recordPath, f2, f3, plan, resource, commands, ct);
            }
            finally
            {
                activeObservation = null;
            }

            foreach (var (response, value, name) in new[] { (responses[0], plan.A, "A"), (responses[1], plan.B, "B") })
            {
                Assert.Equal(recordId, response.GlobalRecordId);
                Assert.Equal(1, response.RecStatus);
                Assert.True(
                    Text(response.Values, f2) == value && Text(response.Values, f3) == value,
                    $"{label}: PUT {name} did not return its own pair");
            }

            Assert.True(failures.IsEmpty, string.Join("; ", failures));
            var ordered = observations.OrderBy(save => save.Order).ToArray();
            Assert.True(ordered.Length == 2, $"{label}: expected two observed PUT transactions, saw {ordered.Length}");
            var (earlier, later) = (ordered[0], ordered[1]);
            // The transaction-owned form lock makes observation order commit order. The first-page value
            // identifies the corresponding response without requiring the wire DTO to carry the stamp.
            Assert.True((earlier.FirstPageValue, later.FirstPageValue) == (plan.A, plan.B)
                || (earlier.FirstPageValue, later.FirstPageValue) == (plan.B, plan.A),
                $"{label}: the observed transactions did not write one first-page value each");
            var aWon = later.FirstPageValue == plan.A;
            var winner = responses[aWon ? 0 : 1];
            var loser = responses[aWon ? 1 : 0];
            var row = await connection.QuerySingleAsync<(string? F2, string? F3, DateTime? LastSaveTime)>(
                new CommandDefinition(storedRow.Sql, new { id = recordId }, cancellationToken: ct));
            Assert.Equal((Text(winner.Values, f2), Text(winner.Values, f3)), (row.F2, row.F3));
            Assert.NotEqual((Text(loser.Values, f2), Text(loser.Values, f3)), (row.F2, row.F3));
            Assert.Equal(later.LastSaveTime, row.LastSaveTime);
            Assert.True(
                boundary.HasValue && earlier.LastSaveTime >= start && earlier.LastSaveTime < boundary
                && later.LastSaveTime >= boundary && later.LastSaveTime <= DateTime.Now,
                $"{label}: the persisted stamps did not straddle the lock-wait boundary");

            witnessed.Add(earlier.ReadOrdinal);
            witnessed.Add(later.ReadOrdinal);
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{label}: winner={(aWon ? "A" : "B")}; GETs #{earlier.ReadOrdinal}, #{later.ReadOrdinal}; " +
                $"earlier={earlier.LastSaveTime:O}, boundary={boundary:O}, later={later.LastSaveTime:O}."));
        }

        return witnessed;
    }

    private static async Task<RecordDto[]> SendQueuedUpdatesAsync(
        SqlConnection connection,
        HttpClient client,
        string path,
        string f2,
        string f3,
        RoundPlan plan,
        string resource,
        SqlCommands commands,
        CancellationToken ct)
    {
        Task<RecordDto[]>? puts = null;
        var bothWaiting = false;
        try
        {
            // Let both PUTs finish the service's validation pre-read before either can take its exclusive row lock.
            // This SQL transaction only holds the form lock and releases it on disposal; it writes no rows.
            await using var gate = (SqlTransaction)await connection.BeginTransactionAsync(ct);
            var acquired = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                RecordWriter.AppLockStatement, new { res = resource }, gate, ProbeTimeoutSeconds, cancellationToken: ct));
            Assert.True(acquired >= 0, $"Round {plan.Round}: the test could not hold the form lock before sending the PUTs");
            puts = Task.WhenAll(
                UpdateAsync(client, path, f2, f3, plan.A, $"PUT A of round {plan.Round}", ct),
                UpdateAsync(client, path, f2, f3, plan.B, $"PUT B of round {plan.Round}", ct));

            // Neither exclusive request can complete while the gate owns the form lock.
            var elapsed = Stopwatch.StartNew();
            while (elapsed.Elapsed < HoldBudget && !puts.IsCompleted && commands.Failure is null)
            {
                if (commands.CountAppLockWaiters(connection) == 2)
                {
                    bothWaiting = true;
                    break;
                }

                await Task.Delay(PollInterval, ct);
            }
        }
        finally
        {
            // Drain the HTTP work only after the gate opens, even if polling fails.
            if (puts is not null)
            {
                await puts;
            }
        }

        commands.AssertHealthy();
        Assert.True(bothWaiting, $"Round {plan.Round}: both PUTs were not waiting on the test's form lock");
        return await puts;
    }

    // Only a 200 contributes a sample, and every sample is tied to its in-flight request ordinal.
    private static async Task<IReadOnlyDictionary<int, (string? F2, string? F3)>> ReadUntilAsync(
        HttpClient client,
        string recordPath,
        string f2,
        string f3,
        Task roundsFinished,
        ReadRequests requests,
        CancellationToken ct)
    {
        var samples = new Dictionary<int, (string?, string?)>();
        while (!roundsFinished.IsCompleted && samples.Count < MaxReads)
        {
            var (ordinal, body) = await requests.SendAsync(() => GetOkAsync(client, recordPath, "GET by id", ct));
            var record = Deserialize<RecordDto>(body);
            samples.Add(ordinal, (Text(record.Values, f2), Text(record.Values, f3)));
        }

        return samples;
    }

    private static ApiHostOptions ObservedHostOptions(Action<WriteStep> observer) => new()
    {
        Connection = ApiHostConnection.TestDatabase,
        Settings = new Dictionary<string, string?>
        {
            ["Database:CommandTimeoutSeconds"] = DataStoreOptions.DefaultCommandTimeoutSeconds.ToString(CultureInfo.InvariantCulture),
        },
        Configure = builder =>
        {
            var factory = builder.Services.Single(service => service.ServiceType == typeof(DataStoreOptions)).ImplementationFactory
                ?? throw new InvalidOperationException("The API did not register a data store options factory.");
            builder.Services.Replace(ServiceDescriptor.Singleton(services =>
            {
                var original = (DataStoreOptions)factory(services);
                return new DataStoreOptions
                {
                    ConnectionString = original.ConnectionString,
                    CommandTimeoutSeconds = original.CommandTimeoutSeconds,
                    AuditSink = original.AuditSink,
                    RollbackFailureSink = original.RollbackFailureSink,
                    WriteObserver = observer,
                };
            }));
        },
    };

    private static Action<WriteStep> ObserveFirstWriteTo(
        string table,
        string? recordId,
        string label,
        ConcurrentQueue<string> failures,
        Func<WriteStep, SqlConnection, int, string?> observe)
    {
        // A zero-row UPDATE can lead to an INSERT of that same page in the same transaction.
        var seen = new ConcurrentDictionary<SqlTransaction, byte>(ReferenceEqualityComparer.Instance);
        var sequence = 0;
        return step =>
        {
            if (step.Table != table || (recordId is not null && step.GlobalRecordId != recordId)
                || !seen.TryAdd(step.Transaction, 0))
            {
                return;
            }

            var order = Interlocked.Increment(ref sequence);
            string? failure;
            try
            {
                failure = step.Transaction.Connection is { } connection
                    ? observe(step, connection, order)
                    : "the observed write had no live SQL connection";
            }
            catch (SqlException error)
            {
                // Exception messages can contain SQL text or values. Leave the write transaction to its owner.
                failure = string.Create(CultureInfo.InvariantCulture, $"stamp probe failed (SQL error {error.Number})");
            }
            catch (InvalidOperationException)
            {
                failure = "the in-transaction observation could not be made";
            }

            if (failure is not null)
            {
                failures.Enqueue(string.Create(CultureInfo.InvariantCulture, $"{label}, transaction {order}: {failure}"));
            }
        };
    }

    private static (int Ordinal, string? Failure) WaitForBlockedRead(
        SqlCommands commands,
        string baseTable,
        ReadRequests requests,
        string readKind,
        Stopwatch elapsed,
        CancellationToken ct)
    {
        var baseFrom = $"FROM {QuoteTable(baseTable)} ";
        while (!ct.IsCancellationRequested && elapsed.Elapsed < HoldBudget)
        {
            if (commands.Failure is { } diagnosticFailure)
            {
                return (0, diagnosticFailure);
            }

            // Only the active GET/list can issue a Serializable base read here. Both PUT validation reads
            // finished before the gate opened, and writes and the observer snapshot use ReadCommitted.
            if (requests.Active is { } active && commands.FindRead(active.StartedAt, baseFrom) is { } read
                && ReferenceEquals(active, requests.Active) && commands.IsOutstanding(read.OperationId))
            {
                // A Before event alone is not proof of blocking. Keep the write open and require this same
                // command and HTTP request to remain outstanding for the dwell.
                var dwell = Stopwatch.StartNew();
                bool ReadPending() => ReferenceEquals(active, requests.Active) && commands.IsOutstanding(read.OperationId);
                if (!PollUntil(() => dwell.Elapsed >= ReadDwell || !ReadPending(), elapsed, ct))
                {
                    return (0, $"{readKind} #{active.Ordinal} did not reach the dwell deadline within the write hold");
                }

                return ReadPending()
                    ? (active.Ordinal, null)
                    : (0, $"{readKind} #{active.Ordinal}: a read completed while the write held its base-row lock");
            }

            Thread.Sleep(PollInterval);
        }

        return (0, $"no {readKind} request waited on the base table");
    }

    // The synchronous observer cannot hand its live transaction to another task. Poll in place for a bounded time.
    private static bool PollUntil(Func<bool> condition, Stopwatch elapsed, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && elapsed.Elapsed < HoldBudget)
        {
            if (condition())
            {
                return true;
            }

            Thread.Sleep(PollInterval);
        }

        return false;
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

    private async Task<Dictionary<string, string[]>> ReadCatalogAsync(CancellationToken ct)
    {
        await using var connection = await fixture.Database.OpenAsync(ct);
        return (await connection.QueryAsync<(string TableName, string ColumnName)>(new CommandDefinition(
                "SELECT t.[name] AS [TableName], c.[name] AS [ColumnName] FROM sys.tables AS t " +
                "JOIN sys.columns AS c ON c.[object_id] = t.[object_id] WHERE t.[schema_id] = SCHEMA_ID(N'dbo')",
                cancellationToken: ct)))
            .GroupBy(row => row.TableName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Select(row => row.ColumnName).ToArray(), StringComparer.Ordinal);
    }

    private static string ResolvePageTable(IEnumerable<string> tableNames, FormInfo form, PageInfo page) =>
        CatalogSpelling(tableNames, form.Name + page.PageId.ToString(CultureInfo.InvariantCulture), "table");

    // One statement that reads the two raced columns and the base LastSaveTime of a record. Every table and column
    // is spelled as the catalog holds it, matched exactly first and otherwise by the only case-insensitive match,
    // and bracket-quoted; the record id is the only value and is bound.
    private async Task<StoredRowQuery> ResolveStoredRowQueryAsync(FormInfo form, string f2, string f3, CancellationToken ct)
    {
        var catalog = await ReadCatalogAsync(ct);
        string Column(string table, string name) => CatalogSpelling(catalog[table], name, $"column of {table}");
        string PageTable(string field) => ResolvePageTable(catalog.Keys, form, form.Pages
            .Single(page => page.Fields.Any(candidate => string.Equals(candidate.Name, field, StringComparison.Ordinal))));

        var baseTable = CatalogSpelling(catalog.Keys, form.Name, "table");
        var table2 = PageTable(f2);
        var table3 = PageTable(f3);
        var baseId = Quote(Column(baseTable, "GlobalRecordId"));

        return new StoredRowQuery(
            baseTable,
            table3,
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

    private sealed record StoredRowQuery(string BaseTable, string SecondPage, string Sql);

    private sealed record SaveObservation(int Order, string? FirstPageValue, DateTime? LastSaveTime, int ReadOrdinal);

    private sealed record ReadRequest(int Ordinal, long StartedAt);

    // Only one loop issues requests through each instance. Publish the ordinal and start time as one snapshot.
    private sealed class ReadRequests
    {
        private int issued;
        private volatile ReadRequest? active;

        public ReadRequest? Active => active;

        public async Task<(int Ordinal, T Response)> SendAsync<T>(Func<Task<T>> send)
        {
            var ordinal = ++issued;
            active = new ReadRequest(ordinal, Stopwatch.GetTimestamp());
            try
            {
                return (ordinal, await send());
            }
            finally
            {
                active = null;
            }
        }
    }

    private sealed record OutstandingCommand(
        Guid OperationId, SqlCommand Command, string CommandText, SqlConnection? Connection,
        IsolationLevel? Isolation, long StartedAt);

    // SqlClient 5.2.x publishes anonymous payloads. Keep the event pairing here so the write observer never
    // queries server state or throws a diagnostic failure into a transaction.
    private sealed class SqlCommands : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private const string ListenerName = "SqlClientDiagnosticListener";
        private const string Before = "Microsoft.Data.SqlClient.WriteCommandBefore";
        private const string After = "Microsoft.Data.SqlClient.WriteCommandAfter";
        private const string Error = "Microsoft.Data.SqlClient.WriteCommandError";

        private readonly ConcurrentDictionary<Guid, OutstandingCommand> outstanding = new();
        private readonly List<IDisposable> subscriptions = [];
        private readonly IDisposable allListeners;
        private string? failure;
        private int completedCount;

        public SqlCommands() => allListeners = DiagnosticListener.AllListeners.Subscribe(this);

        public string? Failure => Volatile.Read(ref failure);

        public int CompletedCount => Volatile.Read(ref completedCount);

        public int CountAppLockWaiters(SqlConnection gate) => outstanding.Values.Count(command =>
            command.CommandText == RecordWriter.AppLockStatement && !ReferenceEquals(command.Connection, gate));

        public OutstandingCommand? FindRead(long requestStartedAt, string baseFrom) => outstanding.Values.FirstOrDefault(command =>
            command.Isolation == IsolationLevel.Serializable && command.StartedAt > requestStartedAt
            && command.CommandText.Contains(baseFrom, StringComparison.Ordinal));

        public bool IsOutstanding(Guid operationId) => outstanding.ContainsKey(operationId);

        public void AssertHealthy() => Assert.True(Failure is null, Failure);

        public void AssertObservedSince(int before, string request)
        {
            AssertHealthy();
            Assert.True(CompletedCount > before, $"SqlClient diagnostics did not observe a completed command during {request}");
        }

        public void OnNext(DiagnosticListener listener)
        {
            if (listener.Name == ListenerName)
            {
                lock (subscriptions)
                {
                    subscriptions.Add(listener.Subscribe(this, name => name is Before or After or Error));
                }
            }
        }

        public void OnNext(KeyValuePair<string, object?> diagnostic)
        {
            var payload = diagnostic.Value;
            var payloadType = payload?.GetType();
            if (payloadType?.GetProperty("OperationId")?.GetValue(payload) is not Guid operationId)
            {
                RecordFailure("A SqlClient command diagnostic had no OperationId");
                return;
            }

            if (diagnostic.Key == Before)
            {
                if (payloadType.GetProperty("Command")?.GetValue(payload) is not SqlCommand command)
                {
                    RecordFailure("A SqlClient command-start diagnostic had no SqlCommand");
                    return;
                }

                var pending = new OutstandingCommand(operationId, command, command.CommandText, command.Connection,
                    command.Transaction?.IsolationLevel, Stopwatch.GetTimestamp());
                if (!outstanding.TryAdd(operationId, pending))
                {
                    RecordFailure("SqlClient reported the same outstanding command twice");
                }
            }
            else if (outstanding.TryRemove(operationId, out _) && diagnostic.Key == After)
            {
                Interlocked.Increment(ref completedCount);
            }
        }

        public void OnError(Exception error) => RecordFailure("The SqlClient diagnostic stream failed");

        public void OnCompleted() => RecordFailure("The SqlClient diagnostic stream ended during the test");

        public void Dispose()
        {
            allListeners.Dispose();
            lock (subscriptions)
            {
                foreach (var subscription in subscriptions)
                {
                    subscription.Dispose();
                }

                subscriptions.Clear();
            }

            outstanding.Clear();
        }

        private void RecordFailure(string message) => Interlocked.CompareExchange(ref failure, message, null);
    }
}
