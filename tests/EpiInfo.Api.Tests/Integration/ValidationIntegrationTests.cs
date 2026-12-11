using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using EpiInfo.Api.Errors;
using EpiInfo.Api.Tests.Infrastructure;
using Microsoft.Data.SqlClient;
using Xunit;
using Xunit.Sdk;

namespace EpiInfo.Api.Tests.Integration;

/// <summary>
/// SC-6 over the seeded forms: a save that fails a length, range or pattern check answers 400
/// <c>validation_failed</c> keyed by the stored field name with every failed message in check order, an all-empty
/// new record answers 400 <c>empty_record</c>, and neither writes anything. A value for a read-only field is dropped,
/// not rejected, and never written.
/// </summary>
/// <remarks>
/// <para>
/// The required-field gate is proven over a synthetic form in <c>Contract/ValidationContractTests.cs</c>, because no
/// seeded field is required. Expected messages are built from the served form definition and the contract's message
/// templates, which this class writes out itself rather than reading the API's constants, so a drift in either the
/// definition or a template fails here.
/// </para>
/// <para>
/// Every write goes to a record this class creates, marked <c>it-&lt;guid&gt;</c>; no seeded row is touched. Counts
/// are compared only with the count read immediately before the call, which the serial collection makes exact.
/// </para>
/// </remarks>
[Collection(IntegrationCollection.Name)]
[Trait("Category", "Integration")]
public sealed class ValidationIntegrationTests(IntegrationFixture fixture)
{
    private const string CaseReport = "CaseReport";
    private const string FoodHistory = "FoodHistory";
    private const string MarkerField = "LastName";
    private const string ReadOnlyField = "StateIDNumber";

    private const string JsonMediaType = "application/json";
    private const string ProblemMediaType = "application/problem+json";
    private const string ValidationFailedCode = "validation_failed";
    private const string EmptyRecordCode = "empty_record";

    // The contract's validation texts; the range and digit-mask texts are the legacy VALUE_NOT_IN_RANGE (two spaces
    // before "Maximum") and MAX_NONE_MASK_DIGITS_EXCEEDED values of Epi.Core/SharedStrings.resx.
    private const string LengthTemplate = "{0} must be at most {1} characters.";
    private const string TextPatternTemplate = "{0} must match the pattern {1}.";
    private const string RangeTemplate = "Value is not in the given range. Minimum Range: {0}  Maximum Range: {1}";
    private const string MaskDigitsExceeded = "Mask digit of type None cannot exceed 40 digits. Please make smaller.";

    private const string IsoDateFormat = "yyyy-MM-dd";

    private readonly IntegrationFixture _fixture = fixture;

    /// <summary>A failed check whose message the test builds from the field's definition.</summary>
    public enum ExpectedCheck
    {
        /// <summary>The value is longer than the effective <c>maxLength</c>.</summary>
        Length,

        /// <summary>A text value does not match its digit pattern.</summary>
        TextPattern,

        /// <summary>A number or date lies outside <c>lower</c>..<c>upper</c>.</summary>
        Range,

        /// <summary>A number has more digits than its <c>#</c> pattern allows.</summary>
        NumberPattern,
    }

    /// <summary>
    /// Form, field, the JSON token sent for the field, the checks it fails in check order, and the exact messages
    /// the contract gives for them.
    /// </summary>
    public static TheoryData<string, string, string, ExpectedCheck[], string[]> RejectedPostCases => new()
    {
        { CaseReport, "Zip", "\"123456\"", [ExpectedCheck.Length], ["Zip must be at most 5 characters."] },
        {
            CaseReport, "PhoneNumber", "\"5551234567\"", [ExpectedCheck.TextPattern],
            ["Phone Number must match the pattern ###-###-####."]
        },
        {
            CaseReport, "PhoneNumber", "\"555-123-4567-55555555\"", [ExpectedCheck.Length, ExpectedCheck.TextPattern],
            ["Phone Number must be at most 20 characters.", "Phone Number must match the pattern ###-###-####."]
        },
        {
            CaseReport, "Age", "121", [ExpectedCheck.Range],
            ["Value is not in the given range. Minimum Range: 0  Maximum Range: 120"]
        },
        {
            CaseReport, "Age", "1000", [ExpectedCheck.Range, ExpectedCheck.NumberPattern],
            ["Value is not in the given range. Minimum Range: 0  Maximum Range: 120", MaskDigitsExceeded]
        },
        {
            FoodHistory, "FeverTemp", "111", [ExpectedCheck.Range],
            ["Value is not in the given range. Minimum Range: 80  Maximum Range: 110"]
        },
        { FoodHistory, "FeverTemp", "98.25", [ExpectedCheck.NumberPattern], [MaskDigitsExceeded] },
        {
            FoodHistory, "DateofInterview", "\"2013-01-01\"", [ExpectedCheck.Range],
            ["Value is not in the given range. Minimum Range: 01-15-2011  Maximum Range: 12-31-2012"]
        },
    };

    /// <summary>
    /// The seeded definition carries the rules every case below relies on, including the effective
    /// <c>maxLength</c> 20 of <c>PhoneNumber</c>, which comes from its <c>nvarchar(20)</c> column alone.
    /// </summary>
    [Fact]
    public async Task SeededFieldsCarryTheRulesTheCasesRelyOn()
    {
        var ct = CancellationToken.None;
        await using var host = await StartHostAsync(ct);
        var caseReport = await OpenFormAsync(host, CaseReport, ct);
        var foodHistory = await OpenFormAsync(host, FoodHistory, ct);

        var zip = caseReport.Field("Zip");
        Assert.True(zip.FieldType == "text", "Zip must be a text field.");
        Assert.Equal(5, zip.MaxLength);

        var phone = caseReport.Field("PhoneNumber");
        Assert.True(phone.FieldType == "text", "PhoneNumber must be a text field.");
        Assert.True(phone.Pattern == "###-###-####", "PhoneNumber must use the expected phone pattern.");
        Assert.Equal(20, phone.MaxLength);

        var age = caseReport.Field("Age");
        Assert.True(age.FieldType == "number", "Age must be a number field.");
        AssertNumberBounds(age, 0, 120);
        Assert.True(age.Pattern == "###", "Age must use a three-digit pattern.");

        var feverTemp = foodHistory.Field("FeverTemp");
        Assert.True(feverTemp.FieldType == "number", "FeverTemp must be a number field.");
        AssertNumberBounds(feverTemp, 80, 110);
        Assert.True(feverTemp.Pattern == "###.#", "FeverTemp must use a three-digit pattern with one decimal place.");

        var interview = foodHistory.Field("DateofInterview");
        Assert.True(interview.FieldType == "date", "DateofInterview must be a date field.");
        Assert.True(interview.Lower.ValueEquals("2011-01-15"), "DateofInterview must have the expected lower bound.");
        Assert.True(interview.Upper.ValueEquals("2012-12-31"), "DateofInterview must have the expected upper bound.");
        Assert.True(interview.Pattern == "MM-DD-YYYY", "DateofInterview must use the expected date pattern.");

        var stateId = caseReport.Field(ReadOnlyField);
        Assert.True(stateId.FieldType == "text", $"{ReadOnlyField} must be a text field.");
        Assert.True(stateId.ReadOnly, $"{stateId.Name} must be read-only");

        // The marker and its edited form, it-<32 hex digits>-ro, must fit the marker field of both forms.
        foreach (var form in new[] { caseReport, foodHistory })
        {
            var marker = form.Field(MarkerField);
            Assert.True(marker.FieldType == "text", $"{MarkerField} must be a text field.");
            Assert.False(marker.ReadOnly, $"{MarkerField} must be writable");
            Assert.True(marker.MaxLength is null or >= 38, $"{MarkerField} cannot hold the marker");
            Assert.True(marker.Pattern is null, $"{MarkerField} must have no pattern.");
        }
    }

    /// <summary>
    /// A POST whose one invalid value fails the given checks answers 400 <c>validation_failed</c> with exactly that
    /// field and its messages in check order, writes no row, and echoes no submitted value.
    /// </summary>
    [Theory]
    [MemberData(nameof(RejectedPostCases))]
    public async Task RejectedPostReportsEveryFailedCheckAndWritesNothing(
        string formName, string fieldName, string valueToken, ExpectedCheck[] checks, string[] expected)
    {
        var ct = CancellationToken.None;
        await using var host = await StartHostAsync(ct);
        var form = await OpenFormAsync(host, formName, ct);
        var field = form.Field(fieldName);

        // The definition and the templates give the contract's literal text.
        Assert.True(expected.SequenceEqual(checks.Select(check => MessageFor(field, check)), StringComparer.Ordinal),
            $"The definition and templates must produce the expected validation messages for {fieldName}.");

        // Each length case is the smallest violation, one character over the effective maximum.
        if (checks.Contains(ExpectedCheck.Length))
        {
            Assert.Equal(field.MaxLength + 1, SubmittedText(valueToken).Length);
        }

        var problem = await RejectedPostAsync(host, form, [(field.Name, valueToken)], ct);

        ExpectValidation(problem, field.Name, expected);
        AssertNoEcho(problem, valueToken);
    }

    /// <summary>
    /// A POST whose values are all empty, or that has none, answers 400 <c>empty_record</c> with no
    /// <c>errors</c> member and writes no row.
    /// </summary>
    [Theory]
    [InlineData("""{"values":{}}""")]
    [InlineData("""{"values":{"LastName":null,"Age":null}}""")]
    public async Task AllEmptyPostIsNotSaved(string body)
    {
        var ct = CancellationToken.None;
        await using var host = await StartHostAsync(ct);
        var form = await OpenFormAsync(host, CaseReport, ct);

        var before = await CountBaseRowsAsync(form, ct);
        using var response = await host.Client.PostAsync(form.RecordsPath, JsonBody(body), ct);
        var problem = await ReadProblemAsync(response, HttpStatusCode.BadRequest, ct);

        Assert.Equal(before, await CountBaseRowsAsync(form, ct));
        Assert.True(problem.Body.GetProperty("code").ValueEquals(EmptyRecordCode),
            "The problem code must be empty_record.");
        Assert.False(problem.Body.TryGetProperty("errors", out _), "empty_record must carry no errors member");
    }

    /// <summary>
    /// A PUT on the test's own record whose value fails a check answers 400 <c>validation_failed</c> keyed by the
    /// stored field name, and leaves every base and page column of the record unchanged, stamps included.
    /// </summary>
    [Theory]
    [InlineData("Zip", "\"123456\"", ExpectedCheck.Length)]
    [InlineData("Age", "121", ExpectedCheck.Range)]
    public async Task RejectedPutLeavesTheRecordUnchanged(string fieldName, string valueToken, ExpectedCheck check)
    {
        var ct = CancellationToken.None;
        await using var host = await StartHostAsync(ct);
        var form = await OpenFormAsync(host, CaseReport, ct);
        var markerField = form.Field(MarkerField);
        var zip = form.Field("Zip");
        var marker = NewMarker();

        var created = await CreateAsync(
            host, form, [(markerField.Name, JsonText(marker)), (zip.Name, JsonText("12345"))], ct);
        var id = GlobalRecordIdOf(created);
        var before = await SnapshotAsync(form, id, ct);
        Assert.Equal(marker, ColumnValue(before[form.TableOf(markerField)], markerField.Name));
        Assert.Equal("12345", ColumnValue(before[form.TableOf(zip)], zip.Name));

        var field = form.Field(fieldName);
        using var response = await host.Client.PutAsync(
            form.RecordPath(id), SaveBody([(field.Name, valueToken)]), ct);
        var problem = await ReadProblemAsync(response, HttpStatusCode.BadRequest, ct);

        ExpectValidation(problem, field.Name, [MessageFor(field, check)]);
        AssertNoEcho(problem, valueToken);
        AssertUnchanged(before, await SnapshotAsync(form, id, ct));
    }

    /// <summary>
    /// A PUT supplying a read-only field beside a writable one succeeds: the writable value changes, and the
    /// read-only column keeps its preexisting non-null value in both the database and the response.
    /// </summary>
    [Fact]
    public async Task ReadOnlyValueOnPutIsDroppedAndTheRestIsSaved()
    {
        var ct = CancellationToken.None;
        await using var host = await StartHostAsync(ct);
        var form = await OpenFormAsync(host, CaseReport, ct);
        var markerField = form.Field(MarkerField);
        var readOnly = form.Field(ReadOnlyField);
        Assert.True(readOnly.ReadOnly, $"{readOnly.Name} must be read-only");
        var pageTable = form.TableOf(readOnly);
        Assert.Equal(form.TableOf(markerField), pageTable);
        var marker = NewMarker();

        // A marker written by POST does not establish ownership of a row that already existed.
        var baseIdsBefore = await ReadGlobalRecordIdsAsync(form.BaseTable, ct);
        var pageIdsBefore = await ReadGlobalRecordIdsAsync(pageTable, ct);
        var id = GlobalRecordIdOf(await CreateAsync(host, form, [(markerField.Name, JsonText(marker))], ct));

        Assert.False(baseIdsBefore.Contains(id, StringComparer.OrdinalIgnoreCase),
            "POST returned a GlobalRecordId that already existed in the base table.");
        Assert.False(pageIdsBefore.Contains(id, StringComparer.OrdinalIgnoreCase),
            "POST returned a GlobalRecordId that already existed in the target page table.");
        var baseIdsAfter = await ReadGlobalRecordIdsAsync(form.BaseTable, ct);
        Assert.Equal(baseIdsBefore.Count + 1, baseIdsAfter.Count);
        Assert.True(baseIdsAfter.Count(baseId => string.Equals(baseId, id, StringComparison.Ordinal)) == 1,
            "POST must create exactly one base row for the returned GlobalRecordId.");
        var markedIds = await ReadGlobalRecordIdsAsync(pageTable, ct, marker: (markerField.Name, marker));
        Assert.True(markedIds is [var markedId] && string.Equals(markedId, id, StringComparison.Ordinal),
            "Exactly one page row must carry the marker, at the returned GlobalRecordId.");
        Assert.True(string.Equals(marker, await ReadTextColumnAsync(form, markerField, id, ct), StringComparison.Ordinal),
            "POST did not store the exact marker in the new page row.");

        var sentinel = $"it-ro-{Guid.NewGuid():N}";
        await SetTextColumnAsync(form, readOnly, id, sentinel, ct);
        Assert.True(string.Equals(sentinel, await ReadTextColumnAsync(form, readOnly, id, ct), StringComparison.Ordinal),
            "The read-only sentinel was not stored before PUT.");

        var edited = marker + "-ro";
        using var response = await host.Client.PutAsync(
            form.RecordPath(id),
            SaveBody([(readOnly.Name, JsonText("it-ro-overwrite")), (markerField.Name, JsonText(edited))]),
            ct);
        var record = await ReadJsonAsync(response, HttpStatusCode.OK, ct);

        var values = record.GetProperty("values");
        Assert.True(string.Equals(sentinel, values.GetProperty(readOnly.Name).GetString(), StringComparison.Ordinal),
            "The PUT response did not preserve the read-only value.");
        Assert.True(string.Equals(edited, values.GetProperty(markerField.Name).GetString(), StringComparison.Ordinal),
            "The PUT response did not show the writable change.");
        Assert.True(string.Equals(edited, await ReadTextColumnAsync(form, markerField, id, ct), StringComparison.Ordinal),
            "PUT did not store the writable change.");
        Assert.True(string.Equals(sentinel, await ReadTextColumnAsync(form, readOnly, id, ct), StringComparison.Ordinal),
            "PUT did not preserve the stored read-only value.");
    }

    /// <summary>
    /// A POST supplying a read-only field beside a valid writable one creates the record: the read-only value is
    /// dropped, not treated as an error, and its column is stored as NULL.
    /// </summary>
    [Fact]
    public async Task ReadOnlyValueOnPostIsDroppedAndTheRecordIsCreated()
    {
        var ct = CancellationToken.None;
        await using var host = await StartHostAsync(ct);
        var form = await OpenFormAsync(host, CaseReport, ct);
        var markerField = form.Field(MarkerField);
        var readOnly = form.Field(ReadOnlyField);
        Assert.True(readOnly.ReadOnly, $"{readOnly.Name} must be read-only");
        var marker = NewMarker();

        var created = await CreateAsync(
            host, form, [(markerField.Name, JsonText(marker)), (readOnly.Name, JsonText("it-ro"))], ct);
        var id = GlobalRecordIdOf(created);

        var values = created.GetProperty("values");
        Assert.Equal(JsonValueKind.Null, values.GetProperty(readOnly.Name).ValueKind);
        Assert.True(values.GetProperty(markerField.Name).ValueEquals(marker),
            "The create response must return the submitted writable value.");
        Assert.Equal(marker, await ReadTextColumnAsync(form, markerField, id, ct));
        Assert.Null(await ReadTextColumnAsync(form, readOnly, id, ct));
    }

    private static Task<ApiHost> StartHostAsync(CancellationToken ct) =>
        ApiHost.StartAsync(new ApiHostOptions { Connection = ApiHostConnection.TestDatabase }, ct);

    private static string NewMarker() => $"it-{Guid.NewGuid():N}";

    // Resolves the form's viewId by name through the API, reads its definition, and resolves its base and page
    // tables to their catalog spellings: the base table is metaViews.Name and each page table metaViews.Name +
    // PageId.
    private async Task<FormContext> OpenFormAsync(ApiHost host, string formName, CancellationToken ct)
    {
        using var listResponse = await host.Client.GetAsync("api/forms", ct);
        var forms = await ReadJsonAsync(listResponse, HttpStatusCode.OK, ct);
        var summaries = forms.EnumerateArray()
            .Where(item => item.GetProperty("name").ValueEquals(formName))
            .ToArray();
        Assert.True(summaries.Length == 1, $"GET /api/forms must return exactly one summary for {formName}.");
        var viewId = summaries[0].GetProperty("viewId").GetInt32();
        Assert.Equal(_fixture.ViewIds[formName], viewId);

        using var definitionResponse = await host.Client.GetAsync(
            $"api/forms/{viewId.ToString(CultureInfo.InvariantCulture)}", ct);
        var definition = await ReadJsonAsync(definitionResponse, HttpStatusCode.OK, ct);
        var storedName = RequiredString(definition, "name");

        var fields = new Dictionary<string, FieldFacts>(StringComparer.OrdinalIgnoreCase);
        var pageIds = new List<int>();
        foreach (var page in definition.GetProperty("pages").EnumerateArray())
        {
            pageIds.Add(page.GetProperty("pageId").GetInt32());
            foreach (var field in page.GetProperty("fields").EnumerateArray())
            {
                var facts = FieldFacts.From(field);
                Assert.True(fields.TryAdd(facts.Name, facts),
                    $"{formName} definition field {fields.Count + 1} repeats an earlier name.");
            }
        }

        return await _fixture.Database.RunAsync("resolve the form tables", async connection =>
        {
            string[] catalog = [.. await connection.QueryAsync<string>(new CommandDefinition(
                "SELECT [name] FROM sys.tables WHERE [schema_id] = SCHEMA_ID(N'dbo')", cancellationToken: ct))];

            var pageTables = pageIds.ToDictionary(
                pageId => pageId,
                pageId => CatalogSpelling(catalog, storedName + pageId.ToString(CultureInfo.InvariantCulture)));

            return new FormContext(viewId, CatalogSpelling(catalog, storedName), fields, pageTables);
        }, ct);
    }

    // POSTs the invalid values beside a fresh marker in the marker field, then proves by direct SQL that the base
    // count is unchanged and no page row holds the marker.
    private async Task<Problem> RejectedPostAsync(
        ApiHost host, FormContext form, IReadOnlyList<(string Name, string Token)> invalid, CancellationToken ct)
    {
        var markerField = form.Field(MarkerField);
        var marker = NewMarker();
        (string Name, string Token)[] entries = [(markerField.Name, JsonText(marker)), .. invalid];

        var before = await CountBaseRowsAsync(form, ct);
        using var response = await host.Client.PostAsync(form.RecordsPath, SaveBody(entries), ct);
        var problem = await ReadProblemAsync(response, HttpStatusCode.BadRequest, ct);

        Assert.Equal(before, await CountBaseRowsAsync(form, ct));
        Assert.Equal(0, await CountMarkedRowsAsync(form, markerField, marker, ct));
        return problem;
    }

    private static async Task<JsonElement> CreateAsync(
        ApiHost host, FormContext form, IReadOnlyList<(string Name, string Token)> entries, CancellationToken ct)
    {
        using var response = await host.Client.PostAsync(form.RecordsPath, SaveBody(entries), ct);
        return await ReadJsonAsync(response, HttpStatusCode.Created, ct);
    }

    private static void ExpectValidation(Problem problem, string storedName, IReadOnlyList<string> messages)
    {
        Assert.Equal(400, problem.Body.GetProperty("status").GetInt32());
        Assert.True(problem.Body.GetProperty("code").ValueEquals(ValidationFailedCode),
            "The problem code must be validation_failed.");
        Assert.True(problem.Body.TryGetProperty("errors", out var errors), "validation_failed must carry errors");
        Assert.Equal(JsonValueKind.Object, errors.ValueKind);

        var entries = errors.EnumerateObject();
        Assert.True(entries.MoveNext() && entries.Current.NameEquals(storedName),
            $"The validation errors must name {storedName}.");
        var entry = entries.Current;
        Assert.False(entries.MoveNext(), "The validation errors must name exactly one field.");
        Assert.Equal(JsonValueKind.Array, entry.Value.ValueKind);
        Assert.True(messages.SequenceEqual(entry.Value.EnumerateArray().Select(message => message.GetString()), StringComparer.Ordinal),
            $"Validation messages for {storedName} must match the expected text and order.");
    }

    // Messages hold prompts, bounds, lengths and patterns only, so the submitted value appears nowhere in the body,
    // detail included.
    private static void AssertNoEcho(Problem problem, string valueToken)
    {
        var submitted = SubmittedText(valueToken);
        Assert.False(problem.Raw.Contains(submitted, StringComparison.Ordinal), "The problem body echoes the submitted value.");
        Assert.False(RequiredString(problem.Body, "detail").Contains(submitted, StringComparison.Ordinal),
            "The problem detail echoes the submitted value.");
    }

    private static string MessageFor(FieldFacts field, ExpectedCheck check) => check switch
    {
        ExpectedCheck.Length => string.Format(
            CultureInfo.InvariantCulture,
            LengthTemplate,
            field.PromptText,
            field.MaxLength ?? throw new InvalidOperationException($"{field.Name} has no maxLength")),
        ExpectedCheck.TextPattern => string.Format(
            CultureInfo.InvariantCulture,
            TextPatternTemplate,
            field.PromptText,
            field.Pattern ?? throw new InvalidOperationException($"{field.Name} has no pattern")),
        ExpectedCheck.Range => string.Format(
            CultureInfo.InvariantCulture,
            RangeTemplate,
            FormatBound(field, field.Lower),
            FormatBound(field, field.Upper)),
        ExpectedCheck.NumberPattern => MaskDigitsExceeded,
        _ => throw new ArgumentOutOfRangeException(nameof(check), check, "Unknown check."),
    };

    // A number bound as its canonical decimal (the seeded bounds are whole numbers); a date bound, which the
    // definition carries as YYYY-MM-DD, in the field's pattern with Y and D lowered as legacy DateField does.
    private static string FormatBound(FieldFacts field, JsonElement bound) => bound.ValueKind switch
    {
        JsonValueKind.Null => string.Empty,
        JsonValueKind.Number when field.FieldType == "number" =>
            bound.GetDouble().ToString("R", CultureInfo.InvariantCulture),
        JsonValueKind.String when field.FieldType == "date" =>
            DateTime.ParseExact(bound.GetString() ?? string.Empty, IsoDateFormat, CultureInfo.InvariantCulture)
                .ToString(
                    field.Pattern is null ? IsoDateFormat : field.Pattern.Replace('Y', 'y').Replace('D', 'd'),
                    CultureInfo.InvariantCulture),
        _ => throw new InvalidOperationException($"{field.Name} has a {bound.ValueKind} bound"),
    };

    private static void AssertNumberBounds(FieldFacts field, double lower, double upper)
    {
        Assert.Equal(JsonValueKind.Number, field.Lower.ValueKind);
        Assert.Equal(JsonValueKind.Number, field.Upper.ValueKind);
        Assert.Equal(lower, field.Lower.GetDouble());
        Assert.Equal(upper, field.Upper.GetDouble());
    }

    private Task<int> CountBaseRowsAsync(FormContext form, CancellationToken ct) =>
        _fixture.Database.RunAsync("count the base rows", connection => connection.ExecuteScalarAsync<int>(
            new CommandDefinition($"SELECT COUNT(*) FROM {QuoteTable(form.BaseTable)}", cancellationToken: ct)), ct);

    private async Task<int> CountMarkedRowsAsync(
        FormContext form, FieldFacts field, string marker, CancellationToken ct)
    {
        var table = form.TableOf(field);
        return await _fixture.Database.RunAsync("count the marked rows", async connection =>
        {
            var column = CatalogSpelling(await ColumnsAsync(connection, table, ct), field.Name);
            return await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                $"SELECT COUNT(*) FROM {QuoteTable(table)} WHERE {QuoteName(column)} = @marker",
                new { marker },
                cancellationToken: ct));
        }, ct);
    }

    private Task<IReadOnlyList<string>> ReadGlobalRecordIdsAsync(
        string table, CancellationToken ct, (string FieldName, string Value)? marker = null) =>
        _fixture.Database.RunAsync<IReadOnlyList<string>>("read the record IDs", async connection =>
        {
            var columns = await ColumnsAsync(connection, table, ct);
            var keyColumn = CatalogSpelling(columns, "GlobalRecordId");
            var predicate = marker is { } filter
                ? $" WHERE {QuoteName(CatalogSpelling(columns, filter.FieldName))} = @marker"
                : string.Empty;
            return [.. await connection.QueryAsync<string>(new CommandDefinition(
                $"SELECT {QuoteName(keyColumn)} FROM {QuoteTable(table)}{predicate}",
                marker is { } match ? new { marker = match.Value } : null,
                cancellationToken: ct))];
        }, ct);

    private async Task<string?> ReadTextColumnAsync(FormContext form, FieldFacts field, string id, CancellationToken ct)
    {
        var table = form.TableOf(field);
        return await _fixture.Database.RunAsync("read the text column", async connection =>
        {
            var column = CatalogSpelling(await ColumnsAsync(connection, table, ct), field.Name);
            var rows = await connection.QueryAsync<string?>(new CommandDefinition(
                $"SELECT {QuoteName(column)} FROM {QuoteTable(table)} WHERE [GlobalRecordId] = @id",
                new { id },
                cancellationToken: ct));
            return Assert.Single(rows);
        }, ct);
    }

    private async Task SetTextColumnAsync(
        FormContext form, FieldFacts field, string id, string value, CancellationToken ct)
    {
        var table = form.TableOf(field);
        await _fixture.Database.RunAsync("set the text column", async connection =>
        {
            var columns = await ColumnsAsync(connection, table, ct);
            var column = CatalogSpelling(columns, field.Name);
            var keyColumn = CatalogSpelling(columns, "GlobalRecordId");
            var affected = await connection.ExecuteAsync(new CommandDefinition(
                $"UPDATE {QuoteTable(table)} SET {QuoteName(column)} = @value WHERE {QuoteName(keyColumn)} = @id",
                new { value, id },
                cancellationToken: ct));
            Assert.Equal(1, affected);
        }, ct);
    }

    // Every column of the record's base row and of each page row, named and ordered by sys.columns.
    private async Task<IReadOnlyDictionary<string, IReadOnlyList<KeyValuePair<string, object?>>>> SnapshotAsync(
        FormContext form, string id, CancellationToken ct)
    {
        var snapshot = new Dictionary<string, IReadOnlyList<KeyValuePair<string, object?>>>(StringComparer.Ordinal);
        await _fixture.Database.RunAsync("read the record snapshot", async connection =>
        {
            foreach (var table in form.AllTables)
            {
                var columns = await ColumnsAsync(connection, table, ct);
                Assert.NotEmpty(columns);

                var selectList = string.Join(", ", columns.Select(QuoteName));
                await using DbDataReader reader = await connection.ExecuteReaderAsync(new CommandDefinition(
                    $"SELECT {selectList} FROM {QuoteTable(table)} WHERE [GlobalRecordId] = @id",
                    new { id },
                    cancellationToken: ct));
                Assert.True(await reader.ReadAsync(ct), $"{table} holds no row of the test's record");

                var row = new List<KeyValuePair<string, object?>>(reader.FieldCount);
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    row.Add(new KeyValuePair<string, object?>(reader.GetName(i), Normalize(reader.GetValue(i))));
                }

                Assert.False(await reader.ReadAsync(ct), $"{table} holds more than one row of the test's record");
                snapshot.Add(table, row);
            }
        }, ct);

        return snapshot;
    }

    private static void AssertUnchanged(
        IReadOnlyDictionary<string, IReadOnlyList<KeyValuePair<string, object?>>> before,
        IReadOnlyDictionary<string, IReadOnlyList<KeyValuePair<string, object?>>> after)
    {
        Assert.Equal(before.Keys.Order(StringComparer.Ordinal), after.Keys.Order(StringComparer.Ordinal));
        foreach (var (table, expectedRow) in before)
        {
            var actualRow = after[table];
            Assert.Equal(expectedRow.Select(column => column.Key), actualRow.Select(column => column.Key));
            for (var i = 0; i < expectedRow.Count; i++)
            {
                Assert.True(
                    Equals(expectedRow[i].Value, actualRow[i].Value),
                    $"{table}.{expectedRow[i].Key} changed after a rejected save");
            }
        }
    }

    private static object? ColumnValue(IReadOnlyList<KeyValuePair<string, object?>> row, string column) =>
        Assert.Single(row, pair => string.Equals(pair.Key, column, StringComparison.OrdinalIgnoreCase)).Value;

    // Binary values compare by content, and NULL reads as null.
    private static object? Normalize(object value) => value switch
    {
        DBNull => null,
        byte[] bytes => Convert.ToHexString(bytes),
        _ => value,
    };

    private static async Task<IReadOnlyList<string>> ColumnsAsync(
        SqlConnection connection, string table, CancellationToken ct) =>
        [.. await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT [name] FROM sys.columns WHERE [object_id] = OBJECT_ID(@table) ORDER BY [column_id]",
            new { table = QuoteTable(table) },
            cancellationToken: ct))];

    // An exact match wins; otherwise exactly one catalog name may match ignoring case, as the store resolves names.
    private static string CatalogSpelling(IReadOnlyList<string> catalog, string name) =>
        catalog.FirstOrDefault(entry => string.Equals(entry, name, StringComparison.Ordinal))
        ?? Assert.Single(catalog, entry => string.Equals(entry, name, StringComparison.OrdinalIgnoreCase));

    private static string QuoteTable(string table) => $"[dbo].{QuoteName(table)}";

    private static string QuoteName(string name) => $"[{name.Replace("]", "]]", StringComparison.Ordinal)}]";

    private static string GlobalRecordIdOf(JsonElement record) => RequiredString(record, "globalRecordId");

    private static string RequiredString(JsonElement element, string property)
    {
        Assert.True(element.TryGetProperty(property, out var value), $"The body has no {property} member");
        Assert.Equal(JsonValueKind.String, value.ValueKind);
        return value.GetString() ?? string.Empty;
    }

    // The text a JSON token carries: a string's content, or a number's literal.
    private static string SubmittedText(string token)
    {
        using var document = JsonDocument.Parse(token);
        var root = document.RootElement;
        return root.ValueKind == JsonValueKind.String ? root.GetString() ?? string.Empty : root.GetRawText();
    }

    private static string JsonText(string value) => JsonSerializer.Serialize(value);

    // The tokens are written as given, so a number case sends a JSON number and a text case a JSON string.
    private static StringContent SaveBody(IEnumerable<(string Name, string Token)> entries)
    {
        var values = new JsonObject();
        foreach (var (name, token) in entries)
        {
            values.Add(name, JsonNode.Parse(token));
        }

        return JsonBody(new JsonObject { ["values"] = values }.ToJsonString());
    }

    private static StringContent JsonBody(string json) => new(json, Encoding.UTF8, JsonMediaType);

    private static async Task<JsonElement> ReadJsonAsync(
        HttpResponseMessage response, HttpStatusCode expected, CancellationToken ct)
    {
        var (document, _) = await ReadResponseAsync(response, expected, JsonMediaType, ct);
        using (document)
        {
            return document.RootElement.Clone();
        }
    }

    private static async Task<Problem> ReadProblemAsync(
        HttpResponseMessage response, HttpStatusCode expected, CancellationToken ct)
    {
        var (document, raw) = await ReadResponseAsync(response, expected, ProblemMediaType, ct);
        using (document)
        {
            var body = document.RootElement.Clone();
            Assert.True(string.Equals(RequiredString(body, "type"), "about:blank", StringComparison.Ordinal),
                "The problem type must be about:blank.");
            Assert.True(body.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.Number
                && status.TryGetInt32(out var actual) && actual == (int)expected,
                "The problem status must match the HTTP status.");
            return new Problem(body, raw);
        }
    }

    private static async Task<(JsonDocument Document, string Raw)> ReadResponseAsync(
        HttpResponseMessage response, HttpStatusCode expected, string expectedMediaType, CancellationToken ct)
    {
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        var diagnostic = $"{ApiHost.DescribeRequest(response.RequestMessage)} answered {(int)response.StatusCode} "
            + $"({ApiHost.DescribeMediaType(mediaType)}), expected {(int)expected} ({expectedMediaType})";

        try
        {
            var raw = await response.Content.ReadAsStringAsync(ct);
            if (response.StatusCode != expected || !string.Equals(mediaType, expectedMediaType, StringComparison.Ordinal))
            {
                var code = string.Equals(mediaType, ProblemMediaType, StringComparison.OrdinalIgnoreCase)
                    ? ReadProblemCode(raw)
                    : null;
                throw new XunitException(code is null ? diagnostic : $"{diagnostic}; problem code: {code}");
            }

            return (JsonDocument.Parse(raw), raw);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            throw new XunitException($"{diagnostic}; response body could not be read as JSON");
        }
    }

    private static string? ReadProblemCode(string raw)
    {
        try
        {
            using var document = JsonDocument.Parse(raw);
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

    private sealed record Problem(JsonElement Body, string Raw);

    private sealed record FormContext(
        int ViewId,
        string BaseTable,
        IReadOnlyDictionary<string, FieldFacts> Fields,
        IReadOnlyDictionary<int, string> PageTables)
    {
        public string RecordsPath => $"api/forms/{ViewId.ToString(CultureInfo.InvariantCulture)}/records";

        public IEnumerable<string> AllTables => PageTables.Values.Prepend(BaseTable);

        public string RecordPath(string globalRecordId) => $"{RecordsPath}/{Uri.EscapeDataString(globalRecordId)}";

        public FieldFacts Field(string name) =>
            Fields.TryGetValue(name, out var field)
                ? field
                : throw new InvalidOperationException($"The form definition has no field {name}");

        public string TableOf(FieldFacts field) => PageTables[field.PageId];
    }

    private sealed record FieldFacts(
        string Name,
        string FieldType,
        string? Prompt,
        int PageId,
        bool ReadOnly,
        int? MaxLength,
        JsonElement Lower,
        JsonElement Upper,
        string? Pattern)
    {
        // Messages name a field by its prompt, or by its name when it has none.
        public string PromptText => Prompt ?? Name;

        public static FieldFacts From(JsonElement field)
        {
            var validation = field.GetProperty("validation");
            var maxLength = validation.GetProperty("maxLength");
            return new FieldFacts(
                RequiredString(field, "name"),
                RequiredString(field, "fieldType"),
                field.GetProperty("prompt").GetString(),
                field.GetProperty("pageId").GetInt32(),
                validation.GetProperty("readOnly").GetBoolean(),
                maxLength.ValueKind == JsonValueKind.Null ? null : maxLength.GetInt32(),
                validation.GetProperty("lower"),
                validation.GetProperty("upper"),
                validation.GetProperty("pattern").GetString());
        }
    }
}
