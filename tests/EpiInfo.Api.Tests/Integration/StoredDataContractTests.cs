using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using EpiInfo.Api.Errors;
using EpiInfo.Api.Tests.Infrastructure;
using EpiInfo.Data;
using EpiInfo.Data.Sql;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace EpiInfo.Api.Tests.Integration;

/// <summary>
/// SC-3: a record created, updated and soft-deleted through the API leaves exactly the base and page rows the stored-data
/// contract requires, so legacy Epi Info still reads it, and changes no other column.
/// </summary>
/// <remarks>
/// <para>
/// The assertions characterise legacy persistence (<c>CollectedDataProvider.SaveRecord</c> and <c>UpdateBaseTable</c>,
/// <c>GuiMediator.MarkAsDeletedRecordHandler</c>): a new lowercase hyphenated <c>GlobalRecordId</c>, <c>RecStatus</c> 1,
/// a NULL <c>FKEY</c> and both stamp pairs on insert, one page row per page keyed by <c>GlobalRecordId</c>; the last-save
/// stamps and the supplied page columns on update; <c>RecStatus</c> 0 and the last-save stamps on delete, with no page
/// row rewritten; and nothing at all written by a delete of a record that is already deleted.
/// </para>
/// <para>
/// Distinct last-save sentinels on the test's own row prove that PUT and the first DELETE replace both stamps even
/// when the API operations share a whole-second timestamp and process identity. The second DELETE uses an equivalent
/// id with a trailing space, preserves the sentinels and every other stored value, and audits the stored id.
/// The writer's observer records each INSERT or UPDATE before execution, so zero new steps prove the second DELETE
/// issued neither statement, even one that would leave the stored rows unchanged.
/// </para>
/// <para>
/// Tables and columns are read from <c>metaViews</c>, <c>metaPages</c>, <c>sys.tables</c> and <c>sys.columns</c>, and the
/// fields written are chosen from the form definition, so nothing about the seeded forms is hard-coded beyond the marker
/// field. The test writes only its own record, marked <c>it-&lt;guid&gt;</c>, and compares that record's rows with
/// snapshots taken around each call; no table total is compared, so reruns need no reset.
/// </para>
/// </remarks>
[Collection(IntegrationCollection.Name)]
[Trait("Category", "Integration")]
public sealed class StoredDataContractTests
{
    private const string MarkerField = "LastName";
    private const string UpdateSuffix = "-u";
    private const string GlobalRecordIdPattern = "^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$";
    private const string DateFormat = "yyyy-MM-dd";

    private const string UniqueKeyColumn = "UniqueKey";
    private const string RecStatusColumn = "RecStatus";
    private const string GlobalRecordIdColumn = "GlobalRecordId";
    private const string ForeignKeyColumn = "FKEY";
    private const string FirstSaveLogonNameColumn = "FirstSaveLogonName";
    private const string FirstSaveTimeColumn = "FirstSaveTime";
    private const string LastSaveLogonNameColumn = "LastSaveLogonName";
    private const string LastSaveTimeColumn = "LastSaveTime";

    // A colon keeps the PUT and first DELETE sentinel names distinct from platform logon names.
    private static readonly (string LogonName, DateTime Time) PutSentinel =
        ("it-sentinel:put", new(2000, 1, 2, 0, 0, 0));
    private static readonly (string LogonName, DateTime Time) DeleteSentinel =
        ("it-sentinel:delete", new(2000, 1, 3, 0, 0, 0));
    private static readonly (string LogonName, DateTime Time) SecondDeleteSentinel =
        ("it-sentinel", new(2000, 1, 1, 0, 0, 0));

    // A date the seeded unbounded date fields accept; bounded fields use their own bounds instead.
    private static readonly DateOnly UnboundedDate = new(2012, 6, 1);

    // The validator's earliest accepted date: legacy rejects dates before 1800-01-01.
    private static readonly DateOnly EarliestDate = new(1800, 1, 1);

    // The number masks the validator enforces: '#' digits before an optional point and after it.
    private static readonly Regex DigitMask = new(@"^(#+)(?:\.(#*))?$", RegexOptions.CultureInvariant);

    private readonly IntegrationFixture fixture;
    private readonly ITestOutputHelper output;

    public StoredDataContractTests(IntegrationFixture fixture, ITestOutputHelper output)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        ArgumentNullException.ThrowIfNull(output);
        this.fixture = fixture;
        this.output = output;
    }

    /// <summary>
    /// SC-3 for one seeded form: POST, PUT, DELETE and a second DELETE through one API host, each checked against
    /// the base and page rows by direct SQL, then the write audit entries the sequence produced. The first three
    /// calls prove the observer sees writes for this record; the second DELETE must add no write step.
    /// </summary>
    /// <param name="form">The <c>metaViews.Name</c> of the form.</param>
    [Theory]
    [InlineData("CaseReport")]
    [InlineData("FoodHistory")]
    public async Task CreateUpdateDeleteKeepTheStoredDataContract(string form)
    {
        var ct = CancellationToken.None;

        // The platform rule of the stored-data contract, derived here rather than taken from the writer, and
        // checked against the one place the API computes it.
        var logonName = PlatformLogonName();
        Assert.Equal(logonName, SaveStamp.CurrentLogonName());

        var writes = new ConcurrentQueue<WriteStep>();
        Action<WriteStep> observer = writes.Enqueue;
        await using var host = await ApiHost.StartAsync(ObservedHostOptions(observer), ct);
        Assert.Same(observer, host.Services.GetRequiredService<DataStoreOptions>().WriteObserver);
        await using var connection = await fixture.Database.OpenAsync(ct);

        var tables = await ReadFormTablesAsync(connection, form, ct);
        var viewId = await ResolveViewIdAsync(host.Client, form, ct);
        Assert.Equal(tables.ViewId, viewId);

        using var definition = await GetJsonAsync(host.Client, $"/api/forms/{viewId}", HttpStatusCode.OK, "GET definition", ct);
        var marker = $"it-{Guid.NewGuid():N}";
        var supplied = ChooseValues(definition.RootElement, tables, marker);
        output.WriteLine($"{form} (viewId {viewId}), marker {marker}, fields: " +
            string.Join(", ", supplied.Select(value => $"{value.Table}.{value.Column} ({value.FieldType})")));

        string[] baseAndPages = [tables.Base.Name, .. tables.Pages.Select(page => page.Name)];

        // POST: base row with both stamp pairs, one page row per page, nothing else written.
        var writesBeforePost = writes.Count;
        var (postStart, postEnd, created) = await SendTimedAsync(
            host.Client, HttpMethod.Post, $"/api/forms/{viewId}/records", Body(supplied, updated: false), ct);
        string id;
        int uniqueKey;
        using (created)
        {
            using var record = await ReadJsonAsync(created, HttpStatusCode.Created, "POST", ct);
            var root = record.RootElement;
            id = root.GetProperty("globalRecordId").GetString() ?? string.Empty;
            Assert.True(Regex.IsMatch(id, GlobalRecordIdPattern), "The created record id must have the expected GUID format.");
            Assert.True(string.Equals($"/api/forms/{viewId}/records/{id}", created.Headers.Location?.OriginalString, StringComparison.Ordinal),
                "The create Location must point to the newly created record.");
            Assert.Equal(1, root.GetProperty("recStatus").GetInt32());
            uniqueKey = root.GetProperty("uniqueKey").GetInt32();
            AssertResponseValues(root, supplied, updated: false);
        }

        AssertWriteSteps(writes, writesBeforePost, "POST", id, baseAndPages);
        output.WriteLine($"Created {id} (UniqueKey {uniqueKey})");
        var afterPost = await ReadRowsAsync(connection, tables, id, ct);

        var basePost = afterPost.Base;
        Assert.Equal(uniqueKey, Convert.ToInt32(basePost[tables.Base.Column(UniqueKeyColumn)], CultureInfo.InvariantCulture));
        Assert.Equal(1, Convert.ToInt32(basePost[tables.Base.Column(RecStatusColumn)], CultureInfo.InvariantCulture));
        Assert.Equal(id, basePost[tables.Base.Column(GlobalRecordIdColumn)]);
        Assert.Null(basePost[tables.Base.Column(ForeignKeyColumn)]);
        Assert.Equal(logonName, basePost[tables.Base.Column(FirstSaveLogonNameColumn)]);
        Assert.Equal(logonName, basePost[tables.Base.Column(LastSaveLogonNameColumn)]);
        var firstSaveTime = AssertStampInWindow(basePost, tables.Base.Column(FirstSaveTimeColumn), postStart, postEnd);
        var lastSaveTime = AssertStampInWindow(basePost, tables.Base.Column(LastSaveTimeColumn), postStart, postEnd);
        Assert.Equal(firstSaveTime, lastSaveTime);

        // The base table holds only the contract's columns; any other one stays NULL, as the writer never names it.
        foreach (var column in tables.Base.Columns.Except(tables.BaseContractColumns, StringComparer.Ordinal))
        {
            Assert.True(basePost[column] is null, $"{tables.Base.Name}.{column} was written by the create");
        }

        foreach (var page in tables.Pages)
        {
            var row = afterPost.Pages[page.Name];
            foreach (var column in page.Columns)
            {
                if (string.Equals(column, page.Column(GlobalRecordIdColumn), StringComparison.Ordinal))
                {
                    Assert.Equal(id, row[column]);
                    continue;
                }

                var value = supplied.SingleOrDefault(candidate =>
                    candidate.Table == page.Name && string.Equals(candidate.Column, column, StringComparison.Ordinal));
                if (value is null)
                {
                    Assert.True(row[column] is null, $"{page.Name}.{column} was written although no value was supplied");
                }
                else
                {
                    AssertStored(value.Stored(updated: false), row[column], page.Name, column);
                }
            }
        }

        // PUT must replace both sentinel stamps and store the new values on every page without other changes.
        var beforePut = await SetLastSaveSentinelAsync(connection, tables, id, afterPost, PutSentinel, ct);
        var writesBeforePut = writes.Count;
        var (putStart, putEnd, put) = await SendTimedAsync(
            host.Client, HttpMethod.Put, $"/api/forms/{viewId}/records/{id}", Body(supplied, updated: true), ct);
        using (put)
        {
            using var record = await ReadJsonAsync(put, HttpStatusCode.OK, "PUT", ct);
            Assert.True(record.RootElement.GetProperty("globalRecordId").ValueEquals(id),
                "The update must return the updated record id.");
            Assert.Equal(1, record.RootElement.GetProperty("recStatus").GetInt32());
            AssertResponseValues(record.RootElement, supplied, updated: true);
        }

        AssertWriteSteps(writes, writesBeforePut, "PUT", id, baseAndPages);
        var afterPut = await ReadRowsAsync(connection, tables, id, ct);
        AssertLastSaveReplaced(tables.Base, beforePut, afterPut, logonName, putStart, putEnd);
        AssertUnchangedExcept(beforePut.Base, afterPut.Base, tables.Base.Name,
            tables.Base.Column(LastSaveLogonNameColumn), tables.Base.Column(LastSaveTimeColumn));
        AssertUnchangedExcept(afterPost.Base, afterPut.Base, tables.Base.Name,
            tables.Base.Column(LastSaveLogonNameColumn), tables.Base.Column(LastSaveTimeColumn));
        foreach (var page in tables.Pages)
        {
            var pageValues = supplied.Where(value => value.Table == page.Name).ToArray();
            foreach (var value in pageValues)
            {
                AssertStored(value.Stored(updated: true), afterPut.Pages[page.Name][value.Column], page.Name, value.Column);
            }

            var suppliedColumns = pageValues.Select(value => value.Column).ToArray();
            AssertUnchangedExcept(beforePut.Pages[page.Name], afterPut.Pages[page.Name], page.Name, suppliedColumns);
            AssertUnchangedExcept(afterPost.Pages[page.Name], afterPut.Pages[page.Name], page.Name, suppliedColumns);
        }

        // DELETE must replace both sentinel stamps, set RecStatus to 0 and leave all page values unchanged.
        var beforeDelete = await SetLastSaveSentinelAsync(connection, tables, id, afterPut, DeleteSentinel, ct);
        var writesBeforeDelete = writes.Count;
        var (deleteStart, deleteEnd, deleted) = await SendTimedAsync(
            host.Client, HttpMethod.Delete, $"/api/forms/{viewId}/records/{id}", body: null, ct);
        using (deleted)
        {
            await AssertNoContentAsync(deleted, "DELETE", ct);
        }

        AssertWriteSteps(writes, writesBeforeDelete, "DELETE", id, tables.Base.Name);
        var afterDelete = await ReadRowsAsync(connection, tables, id, ct);
        Assert.Equal(0, Convert.ToInt32(afterDelete.Base[tables.Base.Column(RecStatusColumn)], CultureInfo.InvariantCulture));
        AssertLastSaveReplaced(tables.Base, beforeDelete, afterDelete, logonName, deleteStart, deleteEnd);
        AssertUnchangedExcept(beforeDelete.Base, afterDelete.Base, tables.Base.Name,
            tables.Base.Column(RecStatusColumn),
            tables.Base.Column(LastSaveLogonNameColumn),
            tables.Base.Column(LastSaveTimeColumn));
        foreach (var page in tables.Pages)
        {
            AssertUnchangedExcept(beforeDelete.Pages[page.Name], afterDelete.Pages[page.Name], page.Name);
        }

        // A deleted record is still readable by id, with its stored values.
        using (var read = await GetJsonAsync(host.Client, $"/api/forms/{viewId}/records/{id}", HttpStatusCode.OK, "GET deleted", ct))
        {
            Assert.True(read.RootElement.GetProperty("globalRecordId").ValueEquals(id),
                "The read must return the deleted record id.");
            Assert.Equal(0, read.RootElement.GetProperty("recStatus").GetInt32());
            AssertResponseValues(read.RootElement, supplied, updated: true);
        }

        // SQL Server equality matches the trailing space under any collation; the audit must use the stored id.
        var variantId = id + " ";
        var beforeSecondDelete = await SetLastSaveSentinelAsync(connection, tables, id, afterDelete, SecondDeleteSentinel, ct);
        var writesBeforeSecondDelete = writes.Count;
        using (var again = await host.Client.DeleteAsync($"/api/forms/{viewId}/records/{Uri.EscapeDataString(variantId)}", ct))
        {
            await AssertNoContentAsync(again, "second DELETE", ct);
        }

        var secondDeleteWriteCount = writes.Count - writesBeforeSecondDelete;
        output.WriteLine($"Second DELETE: {secondDeleteWriteCount} observed write step(s).");
        Assert.Equal(0, secondDeleteWriteCount);

        var afterSecondDelete = await ReadRowsAsync(connection, tables, id, ct);
        AssertUnchangedExcept(beforeSecondDelete.Base, afterSecondDelete.Base, tables.Base.Name);
        foreach (var page in tables.Pages)
        {
            AssertUnchangedExcept(beforeSecondDelete.Pages[page.Name], afterSecondDelete.Pages[page.Name], page.Name);
        }

        Assert.Equal(SecondDeleteSentinel.LogonName, afterSecondDelete.Base[tables.Base.Column(LastSaveLogonNameColumn)]);
        Assert.Equal(SecondDeleteSentinel.Time, afterSecondDelete.Base[tables.Base.Column(LastSaveTimeColumn)]);

        AssertAuditEntries(host.Logs, viewId, id, variantId, marker, supplied);
    }

    private static ApiHostOptions ObservedHostOptions(Action<WriteStep> observer) => new()
    {
        Connection = ApiHostConnection.TestDatabase,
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
                    ConnectionReleaseObserver = original.ConnectionReleaseObserver,
                    WriteObserver = observer,
                };
            }));
        },
    };

    private void AssertWriteSteps(
        ConcurrentQueue<WriteStep> writes, int start, string operation, string id, params string[] expectedTables)
    {
        var steps = writes.Skip(start).ToArray();
        output.WriteLine($"{operation}: {steps.Length} observed write step(s).");
        Assert.Equal(expectedTables, steps.Select(step => step.Table));
        Assert.All(steps, step => Assert.Equal(id, step.GlobalRecordId));
    }

    // The stored-data contract's logon stamp: the Windows identity on Windows, as legacy writes it, and the process
    // user name on every other platform.
    private static string PlatformLogonName()
    {
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.Name;
        }

        return Environment.UserName;
    }

    private static async Task<int> ResolveViewIdAsync(HttpClient client, string form, CancellationToken ct)
    {
        using var forms = await GetJsonAsync(client, "/api/forms", HttpStatusCode.OK, "GET forms", ct);
        var summaries = forms.RootElement.EnumerateArray()
            .Where(item => item.GetProperty("name").ValueEquals(form))
            .ToArray();
        Assert.True(summaries.Length == 1, $"GET /api/forms must return exactly one summary for {form}.");
        return summaries[0].GetProperty("viewId").GetInt32();
    }

    private static async Task<JsonDocument> GetJsonAsync(
        HttpClient client, string path, HttpStatusCode expected, string step, CancellationToken ct)
    {
        using var response = await client.GetAsync(path, ct);
        return await ReadJsonAsync(response, expected, step, ct);
    }

    // Do not assume that the response body is redacted when a contract check fails.
    private static async Task<JsonDocument> ReadJsonAsync(
        HttpResponseMessage response, HttpStatusCode expected, string step, CancellationToken ct)
    {
        const string jsonMediaType = "application/json";
        var diagnostic = ResponseDiagnostic(response, expected, jsonMediaType, step);
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (response.StatusCode != expected || !string.Equals(mediaType, jsonMediaType, StringComparison.Ordinal))
        {
            throw new XunitException(diagnostic + await ProblemCodeSuffixAsync(response.Content, ct));
        }

        try
        {
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            throw new XunitException($"{diagnostic}; response body could not be read as JSON");
        }
    }

    private static async Task AssertNoContentAsync(HttpResponseMessage response, string step, CancellationToken ct)
    {
        var diagnostic = ResponseDiagnostic(response, HttpStatusCode.NoContent, "no content", step);
        if (response.StatusCode != HttpStatusCode.NoContent)
        {
            throw new XunitException(diagnostic + await ProblemCodeSuffixAsync(response.Content, ct));
        }

        var body = await response.Content.ReadAsByteArrayAsync(ct);
        Assert.True(body is [], $"{diagnostic}; response must have an empty body");
    }

    private static string ResponseDiagnostic(HttpResponseMessage response, HttpStatusCode expected, string expectedMediaType, string step)
    {
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        return $"{step} ({ApiHost.DescribeRequest(response.RequestMessage)}) answered {(int)response.StatusCode} "
            + $"({ApiHost.DescribeMediaType(mediaType)}), expected {(int)expected} ({expectedMediaType})";
    }

    private static async Task<string> ProblemCodeSuffixAsync(HttpContent content, CancellationToken ct)
    {
        if (!string.Equals(content.Headers.ContentType?.MediaType, "application/problem+json", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        try
        {
            using var document = JsonDocument.Parse(await content.ReadAsStringAsync(ct));
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("code", out var member)
                && member.ValueKind == JsonValueKind.String && member.GetString() is { } code && ProblemCodes.IsKnown(code)
                ? $"; problem code: {code}"
                : string.Empty;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// Sends one request and returns the window a stamp written by it must lie in: from the start of the second in
    /// which the call began (stamps are truncated to whole seconds) to the moment the response arrived.
    /// </summary>
    private static async Task<(DateTime StartSecond, DateTime End, HttpResponseMessage Response)> SendTimedAsync(
        HttpClient client, HttpMethod method, string path, string? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        var start = DateTime.Now;
        var response = await client.SendAsync(request, ct);
        var end = DateTime.Now;
        return (new DateTime(start.Ticks - start.Ticks % TimeSpan.TicksPerSecond, start.Kind), end, response);
    }

    private static string Body(IReadOnlyList<SuppliedValue> supplied, bool updated)
    {
        var values = supplied.ToDictionary(value => value.Field, value => value.Json(updated), StringComparer.Ordinal);
        return JsonSerializer.Serialize(new Dictionary<string, object> { ["values"] = values });
    }

    // A record response carries every supplied field under its stored name with the JSON scalar of its family.
    private static void AssertResponseValues(JsonElement record, IReadOnlyList<SuppliedValue> supplied, bool updated)
    {
        var values = record.GetProperty("values");
        foreach (var value in supplied)
        {
            Assert.True(values.TryGetProperty(value.Field, out var element), $"The response values lack {value.Field}");
            switch (value.Value(updated))
            {
                case DateOnly date:
                    Assert.Equal(JsonValueKind.String, element.ValueKind);
                    Assert.True(element.ValueEquals(date.ToString(DateFormat, CultureInfo.InvariantCulture)),
                        $"The response date for {value.Column} must match the supplied date.");
                    break;
                case string text:
                    Assert.Equal(JsonValueKind.String, element.ValueKind);
                    Assert.True(element.ValueEquals(text), $"The response text for {value.Column} must match the supplied text.");
                    break;
                case double number:
                    Assert.Equal(JsonValueKind.Number, element.ValueKind);
                    Assert.True(number.Equals(element.GetDouble()), $"The response number for {value.Column} must match the supplied number.");
                    break;
                case bool flag:
                    Assert.Equal(flag ? JsonValueKind.True : JsonValueKind.False, element.ValueKind);
                    break;
                default:
                    Assert.Fail($"{value.Field} has a supplied value of unexpected type {value.Value(updated).GetType()}");
                    break;
            }
        }
    }

    private static void AssertStored(object expected, object? actual, string table, string column) =>
        Assert.True(Equals(expected, actual),
            $"{table}.{column}: expected {Describe(expected)}, stored {Describe(actual)}");

    // A stamp time is a whole-second datetime inside the call's window; DateTimeKind is ignored, as SQL Server
    // returns Unspecified.
    private static DateTime AssertStampInWindow(
        IReadOnlyDictionary<string, object?> row, string column, DateTime startSecond, DateTime end)
    {
        var stamp = Assert.IsType<DateTime>(row[column]);
        Assert.True(stamp.Ticks % TimeSpan.TicksPerSecond == 0, $"{column} {stamp:O} has a sub-second part");
        Assert.True(stamp.Ticks >= startSecond.Ticks && stamp.Ticks <= end.Ticks,
            $"{column} {stamp:O} lies outside the call window [{startSecond:O}, {end:O}]");
        return stamp;
    }

    private static void AssertLastSaveReplaced(
        TableInfo table, FormRows before, FormRows after, string logonName, DateTime startSecond, DateTime end)
    {
        var nameColumn = table.Column(LastSaveLogonNameColumn);
        var timeColumn = table.Column(LastSaveTimeColumn);
        Assert.NotEqual(before.Base[nameColumn], after.Base[nameColumn]);
        Assert.NotEqual(before.Base[timeColumn], after.Base[timeColumn]);
        Assert.Equal(logonName, after.Base[nameColumn]);
        AssertStampInWindow(after.Base, timeColumn, startSecond, end);
    }

    private static void AssertUnchangedExcept(
        IReadOnlyDictionary<string, object?> before,
        IReadOnlyDictionary<string, object?> after,
        string table,
        params string[] changed)
    {
        Assert.Equal(before.Keys.Order(StringComparer.Ordinal), after.Keys.Order(StringComparer.Ordinal));
        foreach (var (column, value) in before)
        {
            if (changed.Contains(column, StringComparer.Ordinal))
            {
                continue;
            }

            Assert.True(Equals(value, after[column]),
                $"{table}.{column} changed from {Describe(value)} to {Describe(after[column])}");
        }
    }

    private static string Describe(object? value) => value switch
    {
        null => "NULL",
        DateTime time => $"{time:O} (DateTime)",
        IFormattable formattable => $"{formattable.ToString(null, CultureInfo.InvariantCulture)} ({value.GetType().Name})",
        _ => $"{value} ({value.GetType().Name})",
    };

    /// <summary>
    /// The writer reports one audit entry per call, decided under its lock: create, update, delete, and
    /// delete-unchanged for the second delete. Each entry names the form and the stored record id, never the
    /// equivalent spelling supplied on the second delete or a field value.
    /// </summary>
    private static void AssertAuditEntries(
        LogCapture logs, int viewId, string id, string variantId, string marker, IReadOnlyList<SuppliedValue> supplied)
    {
        var auditEntries = logs.AuditEntries;
        Assert.DoesNotContain(auditEntries, entry => string.Equals(
            entry.State.GetValueOrDefault(nameof(WriteAudit.GlobalRecordId)), variantId, StringComparison.Ordinal));

        var entries = auditEntries
            .Where(entry => string.Equals(
                entry.State.GetValueOrDefault(nameof(WriteAudit.GlobalRecordId)), id, StringComparison.Ordinal))
            .ToArray();

        Assert.True(
            new string?[] { WriteAudit.Create, WriteAudit.Update, WriteAudit.Delete, WriteAudit.DeleteUnchanged }
                .SequenceEqual(entries.Select(entry => entry.State.GetValueOrDefault(nameof(WriteAudit.Operation))), StringComparer.Ordinal),
            $"Expected create, update, delete, delete-unchanged audit operations in order; found {entries.Length} entries.");

        // Only the text forms of the supplied values are searched: number and checkbox values render as digits and
        // words that the form id and the record id may legitimately contain.
        string[] forbidden =
        [
            marker,
            .. supplied.SelectMany(value => new[] { value.Json(updated: false), value.Json(updated: true) })
                .OfType<string>(),
        ];

        foreach (var entry in entries)
        {
            Assert.Equal(LogLevel.Information, entry.Level);
            Assert.True(string.Equals(viewId.ToString(CultureInfo.InvariantCulture),
                entry.State.GetValueOrDefault(nameof(WriteAudit.ViewId)), StringComparison.Ordinal),
                "An audit entry has the wrong view id.");
            foreach (var text in forbidden)
            {
                Assert.False(entry.Message.Contains(text, StringComparison.Ordinal),
                    "An audit message exposes forbidden text.");
                Assert.False(entry.State.Values.OfType<string>().Any(state => state.Contains(text, StringComparison.Ordinal)),
                    "An audit state value exposes forbidden text.");
            }
        }

        // No entry of any category holds the record's values.
        Assert.False(logs.AllText().Contains(marker, StringComparison.Ordinal), "Captured logs expose the record marker.");
    }

    // The base table is metaViews.Name and each page table metaViews.Name + PageId, in Position, then PageId, order,
    // each at its catalog spelling, with its columns in column_id order.
    private static async Task<FormTables> ReadFormTablesAsync(SqlConnection connection, string form, CancellationToken ct)
    {
        // Names are compared here, not in SQL, so the database collation cannot decide a match.
        var views = await connection.QueryAsync<(int ViewId, string Name)>(new CommandDefinition(
            "SELECT [ViewId], [Name] FROM [dbo].[metaViews]", cancellationToken: ct));
        var view = Assert.Single(views, row => string.Equals(row.Name, form, StringComparison.Ordinal));

        var pages = await connection.QueryAsync<(int PageId, int Position)>(new CommandDefinition(
            "SELECT [PageId], [Position] FROM [dbo].[metaPages] WHERE [ViewId] = @viewId ORDER BY [Position], [PageId]",
            new { viewId = view.ViewId },
            cancellationToken: ct));

        var catalog = (await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT [name] FROM sys.tables WHERE [schema_id] = SCHEMA_ID(N'dbo')", cancellationToken: ct))).ToArray();

        var baseTable = await ReadTableAsync(connection, CatalogSpelling(catalog, view.Name), pageId: null, ct);
        var pageTables = new List<TableInfo>();
        foreach (var page in pages)
        {
            var name = CatalogSpelling(catalog, view.Name + page.PageId.ToString(CultureInfo.InvariantCulture));
            pageTables.Add(await ReadTableAsync(connection, name, page.PageId, ct));
        }

        Assert.True(pageTables.Count > 0, $"{form} has no page table");
        return new FormTables(view.ViewId, baseTable, pageTables);
    }

    // An exact match wins; otherwise exactly one table may match ignoring case.
    private static string CatalogSpelling(IReadOnlyList<string> catalog, string name) =>
        catalog.FirstOrDefault(table => string.Equals(table, name, StringComparison.Ordinal))
        ?? Assert.Single(catalog, table => string.Equals(table, name, StringComparison.OrdinalIgnoreCase));

    private static async Task<TableInfo> ReadTableAsync(
        SqlConnection connection, string name, int? pageId, CancellationToken ct)
    {
        var columns = (await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT [name] FROM sys.columns WHERE [object_id] = OBJECT_ID(@qualifiedName) ORDER BY [column_id]",
            new { qualifiedName = QuoteTable(name) },
            cancellationToken: ct))).ToArray();
        Assert.True(columns.Length > 0, $"sys.columns lists no column of {name}");
        return new TableInfo(name, pageId, columns);
    }

    // Snapshot the sentinel setup itself so only the API call is responsible for differences after this point.
    private static async Task<FormRows> SetLastSaveSentinelAsync(
        SqlConnection connection, FormTables tables, string id, FormRows before,
        (string LogonName, DateTime Time) sentinel, CancellationToken ct)
    {
        var nameColumn = tables.Base.Column(LastSaveLogonNameColumn);
        var timeColumn = tables.Base.Column(LastSaveTimeColumn);
        var affected = await connection.ExecuteAsync(new CommandDefinition(
            $"UPDATE {QuoteTable(tables.Base.Name)} SET {QuoteColumn(nameColumn)} = @name, {QuoteColumn(timeColumn)} = @time " +
            $"WHERE {QuoteColumn(tables.Base.Column(GlobalRecordIdColumn))} = @id",
            new { name = sentinel.LogonName, time = sentinel.Time, id },
            cancellationToken: ct));
        Assert.Equal(1, affected);

        var snapshot = await ReadRowsAsync(connection, tables, id, ct);
        Assert.Equal(sentinel.LogonName, snapshot.Base[nameColumn]);
        Assert.Equal(sentinel.Time, snapshot.Base[timeColumn]);
        AssertUnchangedExcept(before.Base, snapshot.Base, tables.Base.Name, nameColumn, timeColumn);
        foreach (var page in tables.Pages)
        {
            AssertUnchangedExcept(before.Pages[page.Name], snapshot.Pages[page.Name], page.Name);
        }

        return snapshot;
    }

    private static async Task<FormRows> ReadRowsAsync(
        SqlConnection connection, FormTables tables, string id, CancellationToken ct)
    {
        var baseRow = await ReadRowAsync(connection, tables.Base, id, ct);
        var pageRows = new Dictionary<string, IReadOnlyDictionary<string, object?>>(StringComparer.Ordinal);
        foreach (var page in tables.Pages)
        {
            pageRows.Add(page.Name, await ReadRowAsync(connection, page, id, ct));
        }

        return new FormRows(baseRow, pageRows);
    }

    // Every column of the table, read as SqlClient types it (nvarchar and ntext: string, float: double, bit: bool,
    // datetime: DateTime), with NULL as null; the table must hold exactly one row with the id.
    private static async Task<IReadOnlyDictionary<string, object?>> ReadRowAsync(
        SqlConnection connection, TableInfo table, string id, CancellationToken ct)
    {
        var sql = $"SELECT {string.Join(", ", table.Columns.Select(QuoteColumn))} FROM {QuoteTable(table.Name)} " +
            $"WHERE {QuoteColumn(table.Column(GlobalRecordIdColumn))} = @id";
        var rows = (await connection.QueryAsync(new CommandDefinition(sql, new { id }, cancellationToken: ct))).ToArray();
        Assert.True(rows.Length == 1, $"{table.Name} holds {rows.Length} row(s) with GlobalRecordId {id}");

        var row = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (column, value) in (IDictionary<string, object>)rows[0])
        {
            row.Add(column, value is DBNull ? null : value);
        }

        return row;
    }

    /// <summary>
    /// Picks, from the form definition, the values written on every page: the marker in <see cref="MarkerField"/>
    /// or another writable text field, and where the page has them the first writable number, date and checkbox
    /// field that admits valid values, so every column family of the page is written and changed.
    /// </summary>
    private static IReadOnlyList<SuppliedValue> ChooseValues(JsonElement definition, FormTables tables, string marker)
    {
        var definitionPages = definition.GetProperty("pages").EnumerateArray()
            .ToDictionary(page => page.GetProperty("pageId").GetInt32());
        var supplied = new List<SuppliedValue>();
        var markerPlaced = false;

        foreach (var page in tables.Pages)
        {
            var pageId = page.PageId ?? throw new InvalidOperationException($"{page.Name} is not a page table");
            Assert.True(definitionPages.TryGetValue(pageId, out var definitionPage),
                $"The definition lacks page {pageId} of {tables.Base.Name}");
            var fields = definitionPage.GetProperty("fields").EnumerateArray().Where(IsWritable).ToArray();
            var pageValues = new List<(JsonElement Field, object Initial, object Updated)>();

            var markerCandidate = markerPlaced
                ? null
                : FirstOrNull(fields, field => HasType(field, "text") && HasName(field, MarkerField) && AcceptsText(field, marker));
            if (markerCandidate is { } markerField)
            {
                pageValues.Add((markerField, marker, marker + UpdateSuffix));
                markerPlaced = true;
            }
            else
            {
                var text = marker + "-p" + pageId.ToString(CultureInfo.InvariantCulture);
                if (FirstOrNull(fields, field => HasType(field, "text") && AcceptsText(field, text)) is { } textField)
                {
                    pageValues.Add((textField, text, text + UpdateSuffix));
                }
            }

            foreach (var field in fields.Where(field => HasType(field, "number")))
            {
                if (NumberValues(field) is { } numbers)
                {
                    pageValues.Add((field, numbers.Initial, numbers.Updated));
                    break;
                }
            }

            foreach (var field in fields.Where(field => HasType(field, "date")))
            {
                if (DateValues(field) is { } dates)
                {
                    pageValues.Add((field, dates.Initial, dates.Updated));
                    break;
                }
            }

            if (FirstOrNull(fields, field => HasType(field, "checkbox")) is { } checkbox)
            {
                pageValues.Add((checkbox, true, false));
            }

            Assert.True(pageValues.Count > 0, $"Page {pageId} of {tables.Base.Name} has no writable field to supply");
            supplied.AddRange(pageValues.Select(value =>
            {
                var name = value.Field.GetProperty("name").GetString() ?? string.Empty;
                return new SuppliedValue(
                    name, value.Field.GetProperty("fieldType").GetString() ?? string.Empty,
                    page.Name, page.Column(name), value.Initial, value.Updated);
            }));
        }

        Assert.True(markerPlaced, $"{tables.Base.Name} has no writable text field {MarkerField} for the marker");
        return supplied;
    }

    private static bool IsWritable(JsonElement field) =>
        !field.GetProperty("unsupported").GetBoolean()
        && !field.GetProperty("validation").GetProperty("readOnly").GetBoolean();

    private static bool HasType(JsonElement field, string fieldType) =>
        string.Equals(field.GetProperty("fieldType").GetString(), fieldType, StringComparison.Ordinal);

    private static bool HasName(JsonElement field, string name) =>
        string.Equals(field.GetProperty("name").GetString(), name, StringComparison.OrdinalIgnoreCase);

    private static JsonElement? FirstOrNull(IEnumerable<JsonElement> fields, Func<JsonElement, bool> predicate)
    {
        foreach (var field in fields)
        {
            if (predicate(field))
            {
                return field;
            }
        }

        return null;
    }

    // A text field without a pattern whose effective maxLength holds the value with its update suffix.
    private static bool AcceptsText(JsonElement field, string value)
    {
        var validation = field.GetProperty("validation");
        var maxLength = validation.GetProperty("maxLength");
        return validation.GetProperty("pattern").ValueKind == JsonValueKind.Null
            && (maxLength.ValueKind == JsonValueKind.Null || maxLength.GetInt32() >= value.Length + UpdateSuffix.Length);
    }

    // A value inside the field's bounds and digit mask, and a different one for the update.
    private static (double Initial, double Updated)? NumberValues(JsonElement field)
    {
        var validation = field.GetProperty("validation");
        var lower = OptionalNumber(validation.GetProperty("lower"));
        var upper = OptionalNumber(validation.GetProperty("upper"));
        var pattern = validation.GetProperty("pattern").GetString();

        bool Valid(double value) =>
            (lower is null || value >= lower) && (upper is null || value <= upper) && FitsDigitMask(value, pattern);

        double?[] initials = [lower, 1, upper];
        if (initials.FirstOrDefault(value => value is { } candidate && Valid(candidate)) is not { } initial)
        {
            return null;
        }

        double?[] updates = [initial + 1, initial - 1];
        return updates.FirstOrDefault(value => value is { } candidate && Valid(candidate)) is { } updated
            ? (initial, updated)
            : null;
    }

    // Dates follow the legacy range rule the validator keeps: no bounds accept every date from 1800-01-01; otherwise
    // lower <= d <= upper with a missing bound taken as the minimum date, so a lower-only bound admits no date.
    private static (DateOnly Initial, DateOnly Updated)? DateValues(JsonElement field)
    {
        var validation = field.GetProperty("validation");
        var lower = OptionalDate(validation.GetProperty("lower"));
        var upper = OptionalDate(validation.GetProperty("upper"));

        bool Valid(DateOnly value) =>
            value >= EarliestDate
            && ((lower is null && upper is null)
                || ((lower ?? DateOnly.MinValue) <= value && value <= (upper ?? DateOnly.MinValue)));

        DateOnly?[] initials = [lower, UnboundedDate, upper];
        if (initials.FirstOrDefault(value => value is { } candidate && Valid(candidate)) is not { } initial)
        {
            return null;
        }

        DateOnly?[] updates = [initial.AddDays(1), initial.AddDays(-1)];
        return updates.FirstOrDefault(value => value is { } candidate && Valid(candidate)) is { } updated
            ? (initial, updated)
            : null;
    }

    private static double? OptionalNumber(JsonElement bound) =>
        bound.ValueKind == JsonValueKind.Null ? null : bound.GetDouble();

    private static DateOnly? OptionalDate(JsonElement bound) =>
        bound.ValueKind == JsonValueKind.Null
            ? null
            : DateOnly.ParseExact(bound.GetString() ?? string.Empty, DateFormat, CultureInfo.InvariantCulture);

    // No pattern, or the None pattern, puts no digit limit on these short values; a '#' mask limits the integer
    // and fraction digits of the canonical decimal; any other pattern is not used for a chosen value.
    private static bool FitsDigitMask(double value, string? pattern)
    {
        if (pattern is null || string.Equals(pattern, "None", StringComparison.Ordinal))
        {
            return true;
        }

        var mask = DigitMask.Match(pattern);
        var canonical = Math.Abs(value).ToString("R", CultureInfo.InvariantCulture);
        if (!mask.Success || canonical.Contains('E', StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var point = canonical.IndexOf('.', StringComparison.Ordinal);
        var integerDigits = point < 0 ? canonical.Length : point;
        var fractionDigits = point < 0 ? 0 : canonical.Length - point - 1;
        return integerDigits <= mask.Groups[1].Length && fractionDigits <= mask.Groups[2].Length;
    }

    // Names come from sys.tables and sys.columns; brackets are doubled so any catalog name quotes safely.
    private static string QuoteTable(string table) => "[dbo]." + QuoteColumn(table);

    private static string QuoteColumn(string name) => $"[{name.Replace("]", "]]", StringComparison.Ordinal)}]";

    /// <summary>One base or page table at its catalog spelling, with its columns in <c>column_id</c> order.</summary>
    private sealed record TableInfo(string Name, int? PageId, IReadOnlyList<string> Columns)
    {
        /// <summary>The catalog spelling of a column: an exact match, otherwise the one match ignoring case.</summary>
        public string Column(string name) =>
            Columns.FirstOrDefault(column => string.Equals(column, name, StringComparison.Ordinal))
            ?? Assert.Single(Columns, column => string.Equals(column, name, StringComparison.OrdinalIgnoreCase));
    }

    private sealed record FormTables(int ViewId, TableInfo Base, IReadOnlyList<TableInfo> Pages)
    {
        /// <summary>The base columns of the stored-data contract, at their catalog spellings; each must exist.</summary>
        public IEnumerable<string> BaseContractColumns =>
        [
            Base.Column(UniqueKeyColumn),
            Base.Column(RecStatusColumn),
            Base.Column(GlobalRecordIdColumn),
            Base.Column(ForeignKeyColumn),
            Base.Column(FirstSaveLogonNameColumn),
            Base.Column(FirstSaveTimeColumn),
            Base.Column(LastSaveLogonNameColumn),
            Base.Column(LastSaveTimeColumn),
        ];
    }

    private sealed record FormRows(
        IReadOnlyDictionary<string, object?> Base,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>> Pages);

    /// <summary>
    /// One field the test writes: its stored name and type, its page table and column, and its value before and
    /// after the update, as a string (text), double (number), <see cref="DateOnly"/> (date) or bool (checkbox).
    /// </summary>
    private sealed record SuppliedValue(
        string Field, string FieldType, string Table, string Column, object Initial, object Updated)
    {
        public object Value(bool updated) => updated ? Updated : Initial;

        /// <summary>The JSON scalar sent and expected back: a date as <c>YYYY-MM-DD</c>, anything else as it is.</summary>
        public object Json(bool updated) =>
            Value(updated) is DateOnly date ? date.ToString(DateFormat, CultureInfo.InvariantCulture) : Value(updated);

        /// <summary>The value the column must hold, as SqlClient reads it: a date at 00:00:00, anything else as it is.</summary>
        public object Stored(bool updated) =>
            Value(updated) is DateOnly date ? date.ToDateTime(TimeOnly.MinValue) : Value(updated);
    }
}
