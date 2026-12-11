using System.Collections.Concurrent;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Dapper;
using EpiInfo.Api.Errors;
using EpiInfo.Api.Tests.Infrastructure;
using EpiInfo.Data;
using EpiInfo.Data.Records;
using EpiInfo.Domain.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;
using Xunit.Abstractions;

namespace EpiInfo.Api.Tests.Integration;

/// <summary>
/// Proves that the later FoodHistory commit wins on both pages and carries the later persisted stamp.
/// By-id, at-position, list and search requests are witnessed waiting on in-flight writes and must return a
/// single committed state.
/// A create also completes promptly, well within the command timeout, while at-position reads run continuously.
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
    private const string ReadOrdinalHeader = "X-EpiInfo-Test-Read-Ordinal";
    private const string PositionOutOfRange = "404 position_out_of_range";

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
        var f2 = WritableTextField(pages[0], exclude: marker, gridColumns: form.GridColumns);
        Assert.Contains(f2, form.GridColumns);
        Assert.Contains(marker, form.GridColumns);
        var f3 = WritableTextField(pages[1], exclude: marker);

        var g = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        var initial = $"it-init-{g}";
        var markerValue = $"it-{Guid.NewGuid():N}";
        var storedRow = await ResolveStoredRowQueryAsync(form, f2, f3, marker, ct);
        await using var oracle = await fixture.Database.OpenAsync(ct);
        var before = await ReadOwnershipKeysAsync(oracle, storedRow, ct);
        var completedBeforePost = commands.CompletedCount;
        var created = await CreateAsync(
            host.Client,
            form.ViewId,
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [marker] = markerValue,
                [f2] = initial,
                [f3] = initial,
            },
            "POST of the raced record",
            ct);
        commands.AssertObservedSince(completedBeforePost, "the setup POST");
        Assert.True((Text(created.Values, f2), Text(created.Values, f3)) == (initial, initial),
            "The setup POST did not return its own pair");
        var recordId = created.GlobalRecordId;
        Assert.False(before.BaseKeys.Any(key => string.Equals(key.GlobalRecordId, recordId, StringComparison.Ordinal)),
            "The setup POST returned a record id already present in the base table");
        var after = await ReadOwnershipKeysAsync(oracle, storedRow, ct);
        Assert.True(after.BaseKeys.SequenceEqual(before.BaseKeys.Append((recordId, created.UniqueKey)).OrderBy(key => key.UniqueKey)),
            "The setup POST did not add exactly the returned base key pair");
        Assert.True(IsOnlyNewPageKey(before.FirstPageIds, after.FirstPageIds, recordId),
            "The setup POST did not add exactly the returned id on the first page");
        Assert.True(IsOnlyNewPageKey(before.SecondPageIds, after.SecondPageIds, recordId),
            "The setup POST did not add exactly the returned id on the second page");

        var recordPath = RecordPath(form.ViewId, recordId);
        var baseline = await ReadUpdateBaselineAsync(oracle, storedRow, recordId, markerValue, ct);
        Assert.True((baseline.Row.F2, baseline.Row.F3) == (initial, initial), "SQL did not store the setup pair");

        var plans = Enumerable.Range(0, Rounds)
            .Select(round => new RoundPlan(round, $"it-A{round}-{g}", $"it-B{round}-{g}"))
            .ToArray();
        var allowed = new HashSet<(string? F2, string? F3)> { (baseline.Row.F2, baseline.Row.F3) };
        var readPlan = new UpdateReadPlan(form.ViewId, marker, markerValue, baseline.Position, baseline.SearchPosition);

        var roundsFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new ReadRequests();
        var reader = ReadUntilAsync(host.Client, recordPath, f2, f3, roundsFinished.Task, requests, ct);
        var rounds = RunRoundsAsync();

        async Task<IReadOnlyList<int>> RunRoundsAsync()
        {
            try
            {
                return await RaceRoundsAsync(host.Client, recordPath, recordId, f2, f3, storedRow, plans, readPlan,
                    initial, allowed, requests, commands, ct);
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
        var finalBaseline = await ReadUpdateBaselineAsync(oracle, storedRow, recordId, markerValue, ct);
        Assert.Equal(baseline.Position, finalBaseline.Position);
        Assert.Equal(baseline.SearchPosition, finalBaseline.SearchPosition);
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

    [Theory]
    [InlineData(10)]
    [InlineData(25)]
    public async Task CreateCompletesPromptlyUnderContinuousAtPositionReads(int readerCount)
    {
        const int CommandTimeoutSeconds = 10;
        var postBudget = TimeSpan.FromSeconds(5);
        using var budget = new CancellationTokenSource(RaceBudget);
        var ct = budget.Token;
        await using var host = await ApiHost.StartAsync(new ApiHostOptions
        {
            Connection = ApiHostConnection.TestDatabase,
            Settings = new Dictionary<string, string?>
            {
                ["Database:CommandTimeoutSeconds"] = CommandTimeoutSeconds.ToString(CultureInfo.InvariantCulture),
            },
        }, ct);
        var form = await ReadFormAsync(host.Client, ct);
        var recordsPath = FormRecordsPath(form.ViewId);
        var active = Deserialize<CountResponse>(await GetOkAsync(host.Client, recordsPath + "/count", "active count", ct)).Count;
        Assert.True(active > 0, "At-position readers need an active record");

        var marker = MarkerField(form);
        var markerValue = $"it-{Guid.NewGuid():N}";
        var values = new Dictionary<string, string?>(StringComparer.Ordinal) { [marker] = markerValue };
        var readersReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var postFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startingReaders = readerCount;
        var readers = Enumerable.Range(0, readerCount).Select(ReadWhileCreatingAsync).ToArray();

        try
        {
            await readersReady.Task.WaitAsync(ct);
            var elapsed = Stopwatch.StartNew();
            var (status, body) = await SendJsonAsync(host.Client, HttpMethod.Post, recordsPath, values, ct);
            elapsed.Stop();

            var outcome = string.Create(CultureInfo.InvariantCulture,
                $"POST under {readerCount} at-position readers answered {Describe(status, body)} in {elapsed.ElapsedMilliseconds} ms");
            output.WriteLine(outcome);
            Assert.True(status == HttpStatusCode.Created, outcome + "; expected 201");
            Assert.True(elapsed.Elapsed < postBudget, outcome + "; exceeded the 5 s save budget");
            Assert.Equal(markerValue, Text(Deserialize<RecordDto>(body).Values, marker));
        }
        finally
        {
            postFinished.SetResult();
            var completed = await Task.WhenAll(readers);
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Completed GETs: {completed.Sum()}"));
        }

        async Task<int> ReadWhileCreatingAsync(int worker)
        {
            var random = new Random(worker);
            var completed = 0;
            try
            {
                do
                {
                    var position = random.Next(active) + 1;
                    var record = await AtAsync(host.Client, form.ViewId, position, ct);
                    Assert.NotNull(record);
                    Assert.Equal(position, record.Position);
                    if (++completed == 1 && Interlocked.Decrement(ref startingReaders) == 0)
                    {
                        readersReady.TrySetResult();
                    }
                }
                while (!postFinished.Task.IsCompleted);
            }
            catch (Exception error)
            {
                readersReady.TrySetException(error);
                throw;
            }

            return completed;
        }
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

        var f3 = WritableTextField(form.Pages.OrderBy(page => page.Position).ElementAt(1), exclude: marker);
        var stored = await ResolveStoredRowQueryAsync(form, marker, f3, marker, ct);
        await using var oracle = await fixture.Database.OpenAsync(ct);
        var before = await ReadActiveKeysAsync(oracle, stored, ct);
        var searchCriteria = new[] { new SearchCriterion(marker, m + "*") };
        Assert.True(await AtAsync(host.Client, form.ViewId, before.Length + 1, ct) is null,
            "At-position returned a record beyond the SQL baseline before the first create");
        var empty = await SearchAsync(host.Client, form.ViewId, searchCriteria, ct);
        AssertSearchTotal(empty, 0);

        var requests = new ReadRequests();
        var witnessed = new ConcurrentQueue<int>();
        var failures = new ConcurrentQueue<string>();
        var reads = new ConcurrentQueue<(ReadProbe<RecordDto?> At, ReadProbe<SearchResponse> Search)>();
        activeObservation = ObserveFirstWriteTo(stored.FirstPage, null, "Create", failures, (_, _, order) =>
        {
            // The base INSERT has happened, but none of the pages have been written yet.
            var elapsed = Stopwatch.StartNew();
            var at = requests.Start(ordinal => AtAsync(host.Client, form.ViewId, before.Length + order, ct, ordinal));
            var search = requests.Start(ordinal => SearchAsync(host.Client, form.ViewId, searchCriteria, ct, ordinal));
            reads.Enqueue((at, search));

            var (ordinal, failure) = WaitForBlockedRead(commands, stored.BaseTable, requests, "list", elapsed, ct);
            if (failure is not null)
            {
                return failure;
            }

            witnessed.Enqueue(ordinal);
            return WaitForBlockedRead(commands, stored.BaseTable, requests, "at-position", elapsed, ct, at.Ordinal).Failure
                ?? WaitForBlockedRead(commands, stored.BaseTable, requests, "search", elapsed, ct, search.Ordinal).Failure;
        });

        var creator = CreateMarkedRecordsAsync();
        var lister = ListWhileCreatingAsync();
        await Task.WhenAll(creator, lister);
        var (createdIds, observed) = await creator;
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
        Assert.True(createdIds.SequenceEqual(final.Items.Select(item => item.GlobalRecordId)),
            "The final list did not return the created records in order");
        Assert.True(expectedNames.SequenceEqual(final.Items.Select(item => Text(item.Values, marker))),
            "The final list did not return the created markers in order");

        var after = await ReadActiveKeysAsync(oracle, stored, ct);
        Assert.Equal(before.Length + CreatedRecords, after.Length);
        Assert.True(before.SequenceEqual(after.Take(before.Length)), "Create changed the existing active key set");
        var appended = after[before.Length..];
        Assert.True(createdIds.SequenceEqual(appended.Select(row => row.GlobalRecordId)),
            "The created records are not the SQL append set in UniqueKey order");
        var persisted = new List<(string? F2, string? F3, DateTime? LastSaveTime)>(CreatedRecords);
        foreach (var row in appended)
        {
            persisted.Add(await ReadStoredRowAsync(oracle, stored, row.GlobalRecordId, ct));
        }

        var previousTotal = 0;
        for (var i = 0; i < observed.Count; i++)
        {
            var (at, search) = observed[i];
            var expected = appended[i];
            var count = before.Length + i + 1;
            Assert.Equal(count, expected.Position);
            AssertRecordAt(at, new ActivePosition(expected.UniqueKey, expected.Position, count), expected.GlobalRecordId);
            Assert.True((Text(at.Values, marker), Text(at.Values, f3)) == (persisted[i].F2, persisted[i].F3)
                && (persisted[i].F2, persisted[i].F3) == (expectedNames[i], expectedNames[i]),
                "At-position did not return the committed create's two page values");

            // Each next create starts only after the witnessed reads return: this is the exact committed prefix.
            AssertSearchTotal(search, i + 1);
            Assert.True(search.Total >= previousTotal, "The search total went down during creates");
            previousTotal = search.Total;
            for (var j = 0; j < search.Items.Count; j++)
            {
                AssertSearchItem(search.Items[j], appended[j]);
                Assert.True(Text(search.Items[j].Values, marker) == persisted[j].F2,
                    "Search did not project the committed marker");
            }
        }

        Assert.Equal(CreatedRecords, observed.Count);
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"At-position and search: each witnessed {observed.Count}/{CreatedRecords} creates with validated responses."));

        async Task<(IReadOnlyList<string> Ids, IReadOnlyList<(RecordDto At, SearchResponse Search)> Observed)> CreateMarkedRecordsAsync()
        {
            try
            {
                var ids = new List<string>(CreatedRecords);
                var responses = new List<(RecordDto At, SearchResponse Search)>(CreatedRecords);
                foreach (var name in expectedNames)
                {
                    var record = await CreateAsync(
                        host.Client,
                        form.ViewId,
                        new Dictionary<string, string?>(StringComparer.Ordinal) { [marker] = name, [f3] = name },
                        "POST of a marked record",
                        ct);
                    Assert.True(name == Text(record.Values, marker), "POST did not return its own marker");
                    ids.Add(record.GlobalRecordId);

                    Assert.True(reads.TryDequeue(out var probe), "No at-position or search was issued for the create");
                    await Task.WhenAll(probe.At.Response, probe.Search.Response);
                    Assert.True(failures.IsEmpty, string.Join("; ", failures));
                    var at = await probe.At.Response;
                    Assert.True(at is not null, "Witnessed at-position answered 404 position_out_of_range after the create");
                    responses.Add((at, await probe.Search.Response));
                }

                return (ids, responses);
            }
            finally
            {
                activeObservation = null;
                await Task.WhenAll(reads.SelectMany(probe => new Task[] { probe.At.Response, probe.Search.Response }));
            }
        }

        async Task<IReadOnlyList<(int Ordinal, int Total)>> ListWhileCreatingAsync()
        {
            var lists = new List<(int Ordinal, int Total)>();
            while (!creator.IsCompleted && lists.Count < MaxListCalls)
            {
                var (ordinal, list) = await requests.SendAsync(ordinal => ListAsync(host.Client, listPath, marker, m, ct, ordinal));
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
        UpdateReadPlan readPlan,
        string initial,
        HashSet<(string? F2, string? F3)> allowed,
        ReadRequests requests,
        SqlCommands commands,
        CancellationToken ct)
    {
        var witnessed = new List<int>(2 * plans.Count);
        var witnessedAt = 0;
        var witnessedSearch = 0;
        var matchedUpdates = 0;
        await using var connection = await fixture.Database.OpenAsync(ct);
        var resource = RecordWriter.AppLockResourcePrefix + storedRow.BaseTable;

        foreach (var plan in plans)
        {
            var label = string.Create(CultureInfo.InvariantCulture, $"Round {plan.Round}");
            var observations = new ConcurrentQueue<SaveObservation>();
            var failures = new ConcurrentQueue<string>();
            var positions = new ConcurrentQueue<ReadProbe<RecordDto?>>();
            var searches = new ConcurrentQueue<(string Operand, bool MustMatch, ReadProbe<SearchResponse> Probe)>();
            DateTime? boundary = null;
            activeObservation = ObserveFirstWriteTo(storedRow.SecondPage, recordId, label, failures, (step, sql, order) =>
            {
                var elapsed = Stopwatch.StartNew();
                // At the second page, the base stamp and first page have been written inside this transaction.
                var snapshot = sql.QuerySingle<(string? F2, string? F3, DateTime? LastSaveTime)>(
                    storedRow.Sql, new { id = recordId }, step.Transaction, commandTimeout: ProbeTimeoutSeconds);

                if (snapshot.F2 is not { } operand)
                {
                    return "the first page had no value for the pending PUT";
                }

                var at = requests.Start(ordinal => AtAsync(client, readPlan.ViewId, readPlan.Position.Position, ct, ordinal));
                positions.Enqueue(at);
                var search = StartSearch(operand, mustMatch: order == 2);
                var initialSearch = plan.Round == 0 && order == 1 ? StartSearch(initial, mustMatch: false) : null;

                var (ordinal, failure) = WaitForBlockedRead(commands, storedRow.BaseTable, requests, "GET by id", elapsed, ct);
                failure ??= WaitForBlockedRead(commands, storedRow.BaseTable, requests, "at-position", elapsed, ct, at.Ordinal).Failure;
                failure ??= WaitForBlockedRead(commands, storedRow.BaseTable, requests, "search", elapsed, ct, search.Ordinal).Failure;
                if (initialSearch is not null)
                {
                    failure ??= WaitForBlockedRead(commands, storedRow.BaseTable, requests, "search", elapsed, ct, initialSearch.Ordinal).Failure;
                }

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

                observations.Enqueue(new SaveObservation(order, snapshot.F2, snapshot.F3, snapshot.LastSaveTime, ordinal));
                return null;
            });

            ReadProbe<SearchResponse> StartSearch(string operand, bool mustMatch)
            {
                SearchCriterion[] criteria = [new(readPlan.MarkerField, readPlan.Marker), new(f3, operand)];
                var probe = requests.Start(ordinal => SearchAsync(client, readPlan.ViewId, criteria, ct, ordinal));
                searches.Enqueue((operand, mustMatch, probe));
                return probe;
            }

            var start = TruncateToSecond(DateTime.Now);
            RecordDto[] responses;
            try
            {
                responses = await SendQueuedUpdatesAsync(connection, client, recordPath, f2, f3, plan, resource, commands, ct);
            }
            finally
            {
                activeObservation = null;
                // No later round can overwrite the value sought by the second writer's search.
                await Task.WhenAll(positions.Select(probe => (Task)probe.Response).Concat(searches.Select(search => search.Probe.Response)));
            }

            foreach (var (response, value, name) in new[] { (responses[0], plan.A, "A"), (responses[1], plan.B, "B") })
            {
                Assert.True(recordId == response.GlobalRecordId, $"{label}: PUT {name} did not return the owned record");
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
            var row = await ReadStoredRowAsync(connection, storedRow, recordId, ct);
            var laterPair = (row.F2, row.F3);
            // The later transaction has not yet touched page 3 when its observer reads the earlier commit.
            var earlierPair = (earlier.FirstPageValue, later.PreviousSecondPageValue);
            Assert.True((Text(winner.Values, f2), Text(winner.Values, f3)) == laterPair,
                $"{label}: SQL did not store the winning PUT's pair");
            Assert.True((Text(loser.Values, f2), Text(loser.Values, f3)) != laterPair,
                $"{label}: SQL still held the earlier PUT's pair");
            Assert.True(earlierPair == (Text(loser.Values, f2), Text(loser.Values, f3)),
                $"{label}: the earlier PUT's pair was not present across both pages");
            Assert.True(later.LastSaveTime == row.LastSaveTime, $"{label}: SQL did not store the winning stamp");
            allowed.Add(earlierPair);
            allowed.Add(laterPair);

            Assert.Equal(2, positions.Count);
            foreach (var probe in positions)
            {
                var at = await probe.Response;
                Assert.True(at is not null, $"{label}: witnessed at-position answered 404 position_out_of_range");
                AssertRecordAt(at, readPlan.Position, recordId);
                var pair = (Text(at.Values, f2), Text(at.Values, f3));
                Assert.True(pair == earlierPair || pair == laterPair,
                    $"{label}: witnessed at-position returned a mixed or unknown pair");
                witnessedAt++;
            }

            Assert.Equal(plan.Round == 0 ? 3 : 2, searches.Count);
            foreach (var (operand, mustMatch, probe) in searches)
            {
                var search = await probe.Response;
                AssertSearchTotal(search);
                Assert.InRange(search.Total, 0, 1);
                if (search.Total == 0)
                {
                    Assert.False(mustMatch, $"{label}: witnessed search did not find the later PUT");
                }
                else
                {
                    var item = Assert.Single(search.Items);
                    AssertSearchItem(item, new ActiveKey(recordId, readPlan.Position.UniqueKey, readPlan.SearchPosition));
                    Assert.True(Text(item.Values, readPlan.MarkerField) == readPlan.Marker,
                        $"{label}: witnessed search did not project the owned marker");
                    var projected = Text(item.Values, f2);
                    Assert.True(projected == operand && ((projected, operand) == earlierPair || (projected, operand) == laterPair),
                        $"{label}: witnessed search filtered and projected different committed page values");
                    if (operand != initial)
                    {
                        matchedUpdates++;
                    }
                }

                witnessedSearch++;
            }
            Assert.True(
                boundary.HasValue && earlier.LastSaveTime >= start && earlier.LastSaveTime < boundary
                && later.LastSaveTime >= boundary && later.LastSaveTime <= DateTime.Now,
                $"{label}: the persisted stamps did not straddle the lock-wait boundary");

            witnessed.Add(earlier.ReadOrdinal);
            witnessed.Add(later.ReadOrdinal);
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{label}: winner={(aWon ? "A" : "B")}; by-id reads #{earlier.ReadOrdinal}, #{later.ReadOrdinal}; stamps straddled the boundary."));
        }

        Assert.True(matchedUpdates > 0, "No witnessed search matched a non-initial PUT value");
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"PUTs: {witnessedAt} witnessed at-position responses; {witnessedSearch} witnessed searches ({matchedUpdates} updates matched)."));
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
            var gate = (SqlTransaction)await TestDatabase.GuardAsync(connection, "begin the form lock transaction",
                () => connection.BeginTransactionAsync(ct).AsTask(), ct);
            try
            {
                var acquired = await TestDatabase.GuardAsync(connection, "acquire the form lock",
                    () => connection.ExecuteScalarAsync<int>(new CommandDefinition(
                        RecordWriter.AppLockStatement, new { res = resource }, gate, ProbeTimeoutSeconds, cancellationToken: ct)), ct);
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
                await TestDatabase.GuardAsync(connection, "dispose the form lock transaction",
                    () => gate.DisposeAsync().AsTask(), ct);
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
            var (ordinal, body) = await requests.SendAsync(ordinal => GetOkAsync(client, recordPath, "GET by id", ct, ordinal));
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
            builder.Services.AddHttpContextAccessor();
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
        CancellationToken ct,
        int? ordinal = null)
    {
        var baseFrom = $"FROM {QuoteTable(baseTable)} ";
        int CurrentOrdinal() => ordinal ?? requests.Active;
        while (!ct.IsCancellationRequested && elapsed.Elapsed < HoldBudget)
        {
            if (commands.Failure is { } diagnosticFailure)
            {
                return (0, diagnosticFailure);
            }

            var active = CurrentOrdinal();
            if (active != 0 && commands.FindRead(active) is { } read && active == CurrentOrdinal())
            {
                if (read.Isolation != IsolationLevel.Serializable
                    || !read.CommandText.TrimStart().StartsWith("SELECT ", StringComparison.OrdinalIgnoreCase)
                    || !read.CommandText.Contains(baseFrom, StringComparison.Ordinal)
                    || read.CommandText.Contains(" JOIN ", StringComparison.OrdinalIgnoreCase))
                {
                    return (0, $"{readKind} #{active}: first transactional command was not a Serializable base-only read");
                }

                // The command and request must remain outstanding, not merely start during the write.
                bool ReadPending() => active == CurrentOrdinal() && commands.IsOutstanding(read.OperationId);
                if (ordinal is null && !ReadPending())
                {
                    // The looping reader can already be finishing its pre-hold snapshot.
                    Thread.Sleep(PollInterval);
                    continue;
                }

                var dwell = Stopwatch.StartNew();
                if (!PollUntil(() => dwell.Elapsed >= ReadDwell || !ReadPending(), elapsed, ct))
                {
                    return (0, $"{readKind} #{active} did not reach the dwell deadline within the write hold");
                }

                if (ReadPending())
                {
                    return (active, null);
                }

                if (ordinal is not null)
                {
                    return (0, $"{readKind} #{active}: a read completed while the write held its base-row lock");
                }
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
    private static string WritableTextField(PageInfo page, string exclude, IReadOnlyList<string>? gridColumns = null)
    {
        var chosen = page.Fields.FirstOrDefault(field =>
            IsWritableText(field) && !string.Equals(field.Name, exclude, StringComparison.OrdinalIgnoreCase)
            && (gridColumns is null || gridColumns.Contains(field.Name, StringComparer.Ordinal)));
        Assert.True(chosen is not null, $"Page {page.PageId} has no writable text field without a pattern besides {exclude}");
        return chosen.Name;
    }

    private static bool IsWritableText(FieldInfo field) =>
        string.Equals(field.FieldType, TextFieldType, StringComparison.Ordinal)
        && !field.ReadOnly
        && field.Pattern is null
        && (field.MaxLength is null || field.MaxLength >= LongestValueLength);

    private Task<Dictionary<string, string[]>> ReadCatalogAsync(CancellationToken ct) =>
        fixture.Database.RunAsync("read the table catalog", async connection =>
            (await connection.QueryAsync<(string TableName, string ColumnName)>(new CommandDefinition(
                "SELECT t.[name] AS [TableName], c.[name] AS [ColumnName] FROM sys.tables AS t " +
                "JOIN sys.columns AS c ON c.[object_id] = t.[object_id] WHERE t.[schema_id] = SCHEMA_ID(N'dbo')",
                cancellationToken: ct)))
            .GroupBy(row => row.TableName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Select(row => row.ColumnName).ToArray(), StringComparer.Ordinal), ct);

    private static string ResolvePageTable(IEnumerable<string> tableNames, FormInfo form, PageInfo page) =>
        CatalogSpelling(tableNames, form.Name + page.PageId.ToString(CultureInfo.InvariantCulture), "table");

    // Independent SQL oracles over the seeded base and page tables. Identifiers use catalog spelling; values are bound.
    private async Task<StoredRowQuery> ResolveStoredRowQueryAsync(
        FormInfo form, string f2, string f3, string marker, CancellationToken ct)
    {
        var catalog = await ReadCatalogAsync(ct);
        string Column(string table, string name) => CatalogSpelling(catalog[table], name, $"column of {table}");
        string PageTable(string field) => ResolvePageTable(catalog.Keys, form, form.Pages
            .Single(page => page.Fields.Any(candidate => string.Equals(candidate.Name, field, StringComparison.Ordinal))));

        var baseTable = CatalogSpelling(catalog.Keys, form.Name, "table");
        var table2 = PageTable(f2);
        var table3 = PageTable(f3);
        var baseId = Quote(Column(baseTable, "GlobalRecordId"));
        var key = Quote(Column(baseTable, "UniqueKey"));
        var status = Quote(Column(baseTable, "RecStatus"));
        var baseRef = QuoteTable(baseTable);
        var firstPageId = Quote(Column(table2, "GlobalRecordId"));
        var secondPageId = Quote(Column(table3, "GlobalRecordId"));
        var firstPageRef = QuoteTable(table2);
        var secondPageRef = QuoteTable(table3);
        var firstPageJoin = $"JOIN {firstPageRef} AS p2 ON p2.{firstPageId} = b.{baseId} ";
        Assert.True(table2 == PageTable(marker), "The marker and first-page probe must be on the same page");

        return new StoredRowQuery(
            baseTable,
            table2,
            table3,
            $"SELECT p2.{Quote(Column(table2, f2))} AS [F2], p3.{Quote(Column(table3, f3))} AS [F3], " +
            $"b.{Quote(Column(baseTable, "LastSaveTime"))} AS [LastSaveTime] " +
            $"FROM {baseRef} AS b LEFT {firstPageJoin}" +
            $"LEFT JOIN {secondPageRef} AS p3 ON p3.{secondPageId} = b.{baseId} " +
            $"WHERE b.{baseId} = @id",
            $"SELECT b.{key} AS [UniqueKey], " +
            $"(SELECT COUNT(*) FROM {baseRef} WHERE {status} = 1 AND {key} <= b.{key}) AS [Position], " +
            $"(SELECT COUNT(*) FROM {baseRef} WHERE {status} = 1) AS [Count] " +
            $"FROM {baseRef} AS b {firstPageJoin}" +
            $"WHERE b.{status} = 1 AND b.{baseId} = @id AND p2.{Quote(Column(table2, marker))} = @marker",
            $"SELECT {baseId} AS [GlobalRecordId], {key} AS [UniqueKey], " +
            $"CAST(ROW_NUMBER() OVER (ORDER BY {key}) AS int) AS [Position] " +
            $"FROM {baseRef} WHERE {status} = 1 ORDER BY {key}",
            $"SELECT {baseId}, {key} FROM {baseRef} ORDER BY {key}",
            $"SELECT {firstPageId} FROM {firstPageRef}",
            $"SELECT {secondPageId} FROM {secondPageRef}");
    }

    private static Task<(string? F2, string? F3, DateTime? LastSaveTime)> ReadStoredRowAsync(
        SqlConnection connection, StoredRowQuery stored, string id, CancellationToken ct) =>
        TestDatabase.GuardAsync(connection, "read the stored row",
            () => connection.QuerySingleAsync<(string?, string?, DateTime?)>(
                new CommandDefinition(stored.Sql, new { id }, cancellationToken: ct)), ct);

    private static Task<ActiveKey[]> ReadActiveKeysAsync(SqlConnection connection, StoredRowQuery stored, CancellationToken ct) =>
        TestDatabase.GuardAsync(connection, "read the active keys", async () =>
            (await connection.QueryAsync<ActiveKey>(new CommandDefinition(stored.ActiveKeysSql, cancellationToken: ct))).ToArray(), ct);

    private static Task<OwnershipKeys> ReadOwnershipKeysAsync(
        SqlConnection connection, StoredRowQuery stored, CancellationToken ct) =>
        TestDatabase.GuardAsync(connection, "read the ownership keys", async () =>
        {
            // Keep every row so the comparison also catches unexpected duplicates; SQL orders the base by its primary key.
            var baseKeys = await connection.QueryAsync<(string GlobalRecordId, int UniqueKey)>(new CommandDefinition(
                stored.BaseKeysSql, cancellationToken: ct));
            return new OwnershipKeys(baseKeys.ToArray(), await ReadPageIdsAsync(stored.FirstPageIdsSql),
                await ReadPageIdsAsync(stored.SecondPageIdsSql));

            async Task<string[]> ReadPageIdsAsync(string sql) =>
                (await connection.QueryAsync<string>(new CommandDefinition(sql, cancellationToken: ct)))
                    .Order(StringComparer.Ordinal).ToArray();
        }, ct);

    private static bool IsOnlyNewPageKey(string[] before, string[] after, string id) =>
        !before.Contains(id, StringComparer.Ordinal)
        && after.SequenceEqual(before.Append(id).Order(StringComparer.Ordinal), StringComparer.Ordinal);

    private static Task<UpdateBaseline> ReadUpdateBaselineAsync(
        SqlConnection connection, StoredRowQuery stored, string id, string marker, CancellationToken ct) =>
        TestDatabase.GuardAsync(connection, "read the update baseline", async () =>
        {
            var position = await connection.QuerySingleOrDefaultAsync<ActivePosition>(new CommandDefinition(
                stored.OwnedPositionSql, new { id, marker }, cancellationToken: ct));
            Assert.True(position is not null, "The active record with the test's marker was not found by SQL");
            var keys = await ReadActiveKeysAsync(connection, stored, ct);
            var matches = keys.Where(key => key.GlobalRecordId == id).Take(2).ToArray();
            Assert.True(matches.Length == 1, "SQL did not find exactly one active row for the owned id");
            var searchKey = matches[0];
            Assert.Equal(position.Position, searchKey.Position);
            Assert.Equal(position.UniqueKey, searchKey.UniqueKey);
            Assert.Equal(position.Count, keys.Length);
            return new UpdateBaseline(position, searchKey.Position, await ReadStoredRowAsync(connection, stored, id, ct));
        }, ct);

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
        CancellationToken ct,
        int? ordinal = null)
    {
        var list = Deserialize<ListResponse>(await GetOkAsync(client, listPath, "GET of the records list", ct, ordinal));
        Assert.True(
            list.Total == list.Items.Count,
            $"The records list answered total {list.Total} with {list.Items.Count} item(s)");
        Assert.Equal(1, list.Page);
        Assert.Equal(ListPageSize, list.PageSize);
        Assert.All(list.Items, item => Assert.True(Text(item.Values, marker)?.StartsWith(markerValue, StringComparison.Ordinal) == true,
            "The list returned a record without the test's marker"));
        return list;
    }

    private static async Task<RecordDto?> AtAsync(HttpClient client, int viewId, int position, CancellationToken ct, int? ordinal = null)
    {
        using var request = ReadMessage(HttpMethod.Get, FormRecordsPath(viewId) + "/at/" + position.ToString(CultureInfo.InvariantCulture), ordinal);
        using var response = await client.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            Assert.True(Describe(response.StatusCode, body) == PositionOutOfRange,
                $"At-position answered {Describe(response.StatusCode, body)}; expected {PositionOutOfRange}");
            return null;
        }

        Assert.True(response.StatusCode == HttpStatusCode.OK, $"At-position answered {Describe(response.StatusCode, body)}; expected 200");
        return Deserialize<RecordDto>(body);
    }

    private static async Task<SearchResponse> SearchAsync(
        HttpClient client, int viewId, IReadOnlyList<SearchCriterion> criteria, CancellationToken ct, int? ordinal = null)
    {
        using var request = ReadMessage(HttpMethod.Post, FormRecordsPath(viewId) + "/search", ordinal);
        request.Content = new StringContent(JsonSerializer.Serialize(new { criteria }, WireOptions), Encoding.UTF8, JsonMediaType);
        using var response = await client.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"Search answered {Describe(response.StatusCode, body)}; expected 200");
        return Deserialize<SearchResponse>(body);
    }

    private static void AssertRecordAt(RecordDto record, ActivePosition expected, string id)
    {
        Assert.True(record.GlobalRecordId == id && record.UniqueKey == expected.UniqueKey && record.RecStatus == 1,
            "At-position did not return the SQL active row");
        Assert.Equal(expected.Position, record.Position);
        Assert.Equal(expected.Count, record.Count);
    }

    private static void AssertSearchTotal(SearchResponse search, int? expected = null)
    {
        if (expected is { } total)
        {
            Assert.Equal(total, search.Total);
        }

        Assert.Equal(search.Total, search.Items.Count);
        Assert.False(search.Truncated, "Search truncated a test-owned result set");
    }

    private static void AssertSearchItem(SearchResult item, ActiveKey expected)
    {
        Assert.True(item.GlobalRecordId == expected.GlobalRecordId && item.UniqueKey == expected.UniqueKey && item.RecStatus == 1,
            "Search did not return the expected SQL active row in UniqueKey order");
        Assert.Equal(expected.Position, item.Position);
    }

    private static HttpRequestMessage ReadMessage(HttpMethod method, string path, int? ordinal)
    {
        var request = new HttpRequestMessage(method, path);
        if (ordinal is { } value)
        {
            request.Headers.Add(ReadOrdinalHeader, value.ToString(CultureInfo.InvariantCulture));
        }

        return request;
    }

    private static async Task<string> GetOkAsync(HttpClient client, string path, string what, CancellationToken ct, int? ordinal = null)
    {
        using var request = ReadMessage(HttpMethod.Get, path, ordinal);
        using var response = await client.SendAsync(request, ct);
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
                && value.ValueKind == JsonValueKind.String
                && value.GetString() is { } problemCode && ProblemCodes.IsKnown(problemCode))
            {
                code = " " + problemCode;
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

    private static string FormRecordsPath(int viewId) =>
        string.Create(CultureInfo.InvariantCulture, $"api/forms/{viewId}/records");

    private static string RecordPath(int viewId, string globalRecordId) =>
        FormRecordsPath(viewId) + "/" + Uri.EscapeDataString(globalRecordId);

    private static DateTime TruncateToSecond(DateTime value) =>
        new(value.Ticks - (value.Ticks % TimeSpan.TicksPerSecond), value.Kind);

    private sealed record FormInfo(int ViewId, string Name, IReadOnlyList<PageInfo> Pages, IReadOnlyList<string> GridColumns);

    private sealed record PageInfo(int PageId, int Position, IReadOnlyList<FieldInfo> Fields);

    private sealed record FieldInfo(string Name, string FieldType, int TabIndex, bool ReadOnly, string? Pattern, int? MaxLength);

    private sealed record RoundPlan(int Round, string A, string B);

    private sealed record StoredRowQuery(
        string BaseTable, string FirstPage, string SecondPage, string Sql, string OwnedPositionSql, string ActiveKeysSql,
        string BaseKeysSql, string FirstPageIdsSql, string SecondPageIdsSql);

    private sealed record OwnershipKeys((string GlobalRecordId, int UniqueKey)[] BaseKeys, string[] FirstPageIds, string[] SecondPageIds);

    private sealed record ActiveKey(string GlobalRecordId, int UniqueKey, int Position);

    private sealed record ActivePosition(int UniqueKey, int Position, int Count);

    private sealed record UpdateBaseline(ActivePosition Position, int SearchPosition, (string? F2, string? F3, DateTime? Stamp) Row);

    private sealed record UpdateReadPlan(int ViewId, string MarkerField, string Marker, ActivePosition Position, int SearchPosition);

    private sealed record SaveObservation(
        int Order, string? FirstPageValue, string? PreviousSecondPageValue, DateTime? LastSaveTime, int ReadOrdinal);

    private sealed record ReadProbe<T>(int Ordinal, Task<T> Response);

    // The existing read loop publishes its active ordinal; targeted reads carry their own immutable ordinal.
    private sealed class ReadRequests
    {
        private int issued;
        private volatile int active;

        public int Active => active;

        public ReadProbe<T> Start<T>(Func<int, Task<T>> send)
        {
            var ordinal = Interlocked.Increment(ref issued);
            return new ReadProbe<T>(ordinal, send(ordinal));
        }

        public async Task<(int Ordinal, T Response)> SendAsync<T>(Func<int, Task<T>> send)
        {
            var ordinal = Interlocked.Increment(ref issued);
            active = ordinal;
            try
            {
                return (ordinal, await send(ordinal));
            }
            finally
            {
                active = 0;
            }
        }
    }

    private sealed record OutstandingCommand(Guid OperationId, string CommandText, SqlConnection? Connection, IsolationLevel? Isolation);

    // SqlClient 5.2.x publishes anonymous payloads. Keep the event pairing here so the write observer never
    // queries server state or throws a diagnostic failure into a transaction.
    private sealed class SqlCommands : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private const string ListenerName = "SqlClientDiagnosticListener";
        private const string Before = "Microsoft.Data.SqlClient.WriteCommandBefore";
        private const string After = "Microsoft.Data.SqlClient.WriteCommandAfter";
        private const string Error = "Microsoft.Data.SqlClient.WriteCommandError";

        private readonly ConcurrentDictionary<Guid, OutstandingCommand> outstanding = new();
        private readonly ConcurrentDictionary<int, OutstandingCommand> firstRead = new();
        private readonly HttpContextAccessor context = new();
        private readonly List<IDisposable> subscriptions = [];
        private readonly IDisposable allListeners;
        private string? failure;
        private int completedCount;

        public SqlCommands() => allListeners = DiagnosticListener.AllListeners.Subscribe(this);

        public string? Failure => Volatile.Read(ref failure);

        public int CompletedCount => Volatile.Read(ref completedCount);

        public int CountAppLockWaiters(SqlConnection gate) => outstanding.Values.Count(command =>
            command.CommandText == RecordWriter.AppLockStatement && !ReferenceEquals(command.Connection, gate));

        public OutstandingCommand? FindRead(int ordinal) => firstRead.GetValueOrDefault(ordinal);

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

                var pending = new OutstandingCommand(operationId, command.CommandText, command.Connection, command.Transaction?.IsolationLevel);
                if (!outstanding.TryAdd(operationId, pending))
                {
                    RecordFailure("SqlClient reported the same outstanding command twice");
                }

                // Metadata commands precede the transaction. Keep the first command inside it, even once completed,
                // so another request or a later command in this request cannot stand in for its base read.
                if (pending.Isolation is not null && context.HttpContext is { } http
                    && http.Request.Headers.TryGetValue(ReadOrdinalHeader, out var header)
                    && int.TryParse(header.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var ordinal))
                {
                    firstRead.TryAdd(ordinal, pending);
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
            firstRead.Clear();
        }

        private void RecordFailure(string message) => Interlocked.CompareExchange(ref failure, message, null);
    }
}
