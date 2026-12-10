using System.Globalization;
using System.Net;
using System.Text.Json;
using EpiInfo.Api.Errors;
using EpiInfo.Api.Http;
using EpiInfo.Api.Tests.Infrastructure;
using EpiInfo.Domain;
using EpiInfo.Domain.Contracts;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace EpiInfo.Api.Tests.Contract;

/// <summary>
/// The save gate of record creates and updates over the in-memory store (SC-6): every missing required field
/// with the exact <c>FIELD_IS_REQUIRED_LONG</c> text in page position, then tab index, order; the update rule
/// that an omitted key keeps its stored value while a key sent empty fails; values for read-only, label, group,
/// unsupported and system fields dropped without error; and <c>empty_record</c> for a new record with nothing
/// left to save. No test needs a database.
/// </summary>
/// <remarks>
/// <para>
/// No seeded <c>EpiRehearsal</c> field is required, so the required gate is proven over the synthetic forms of
/// <see cref="FakeForms"/>, read at run time: field names, prompts, pages and tab indexes come from their
/// definitions, never from literals here.
/// </para>
/// <para>
/// The expected messages are built by this class from the legacy text written out below, never read from the
/// API's message catalog, so a drift in the catalog fails these tests. Every test starts its own
/// <see cref="FakeDataStore"/> and <see cref="ApiHost"/>, and every rejected request must leave the store with no
/// write call and its records as they were.
/// </para>
/// </remarks>
public sealed class ValidationContractTests
{
    // FIELD_IS_REQUIRED_LONG of Epi.Core/SharedStrings.resx (its trailing space dropped): {0} is the prompt, or
    // the field name when the prompt is null, and {1} the page name, as the legacy gate formats it.
    private const string RequiredTemplate =
        "{0} is a required field (page {1}). Please fill in this field before attempting to leave the record, save data, or close the form.";

    private const int Required = FakeForms.RequiredViewId;
    private const int Typed = FakeForms.TypedViewId;

    private const string AbsentKeys = "absent";
    private const string NullKeys = "null";
    private const string EmptyStringKeys = "empty string";

    // Valid scalars that differ from the stored ones, so a response shows which of the two it holds.
    private const string ValidText = "ok";
    private const string ValidNumber = "7";
    private const string ValidDate = "2024-03-15";
    private const string StoredText = "stored";
    private const double StoredNumber = 42;

    private const string SuppliedGlobalRecordId = "0f8fad5b-d9cb-469f-a165-70867728950e";
    private const int SuppliedUniqueKey = 999;
    private const string GuidPattern = "^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$";

    private static readonly DateTime StoredDate = new(2020, 1, 2);

    // The system columns a caller can never set, each with a value of the column's own JSON type, so only the
    // drop rule, never a type check, decides what happens to them.
    private static readonly (string Name, string Json)[] SystemEntries =
    [
        ("UniqueKey", SuppliedUniqueKey.ToString(CultureInfo.InvariantCulture)),
        ("RecStatus", "0"),
        ("GlobalRecordId", JsonSerializer.Serialize(SuppliedGlobalRecordId)),
        ("FKEY", "\"x\""),
    ];

    private static readonly FieldType[] DataTypes =
    [
        FieldType.Text,
        FieldType.Multiline,
        FieldType.Number,
        FieldType.Date,
        FieldType.Checkbox,
        FieldType.Option,
        FieldType.LegalValues,
    ];

    // ---------------------------------------------------------------- POST: every missing required field

    public static TheoryData<string> MissingKeyForms() => new() { AbsentKeys, NullKeys, EmptyStringKeys };

    [Theory]
    [MemberData(nameof(MissingKeyForms))]
    public async Task A_new_record_reports_every_missing_required_field_in_page_position_then_tab_index_order(
        string missingAs)
    {
        var definition = FakeForms.Required().Definition;
        var required = RequiredFields(definition);
        Assert.True(
            required.Select(field => field.PageId).Distinct().Count() >= 2,
            "The required fields of the synthetic form must span two pages, or the page order is not exercised.");

        // One valid writable value keeps the record non-empty. Prefer an optional field so every required
        // field is missing; otherwise use the last writable required field.
        var missingWritable = WritableRequiredFields(definition).ToList();
        var carrier = OptionalFieldOrNull(definition);
        if (carrier is null)
        {
            carrier = missingWritable[^1];
            missingWritable.RemoveAt(missingWritable.Count - 1);
        }

        var entries = new List<(string Name, string Json)> { (carrier.Name, ValidJson(carrier)) };

        // Supplied in reverse order, so the report order cannot be an echo of the request.
        Assert.NotEmpty(missingWritable);
        foreach (var field in Enumerable.Reverse(missingWritable))
        {
            switch (missingAs)
            {
                case AbsentKeys:
                    break;
                case NullKeys:
                    entries.Add((field.Name, "null"));
                    break;
                case EmptyStringKeys:
                    entries.Add((field.Name, ReadsEmptyStringAsEmpty(field.FieldType) ? "\"\"" : "null"));
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(missingAs), missingAs, "Unknown form of a missing key.");
            }
        }

        if (missingAs == EmptyStringKeys)
        {
            Assert.Contains(entries, entry => entry.Json == "\"\"");
        }

        var store = NewStore();
        var before = Snapshot(store);
        await using var host = await StartAsync(store);

        using var response = await PostJsonAsync(host, RecordsPath(Required), ValuesBody(entries));

        var problem = await ProblemAssert.AssertProblemAsync(
            response, StatusCodes.Status400BadRequest, ProblemCodes.ValidationFailed);
        var missingRequired = required.Where(field => field.Name != carrier.Name).ToArray();
        var expected = ExpectedRequired(definition, missingRequired.Select(field => field.Name));
        Assert.Equal(missingRequired.Length, expected.Count);
        ProblemAssert.AssertErrors(problem, [.. expected]);

        // A field without a prompt is named by its stored name.
        foreach (var field in missingRequired.Where(field => field.Prompt is null))
        {
            var message = problem.GetProperty("errors").GetProperty(field.Name)[0].GetString();
            Assert.StartsWith(field.Name + " is a required field", message, StringComparison.Ordinal);
        }

        AssertNothingWritten(store, before);
    }

    // ---------------------------------------------------------------- PUT: omitted keeps, empty fails

    public static TheoryData<string> RequiredFieldNames()
    {
        var data = new TheoryData<string>();
        foreach (var field in WritableRequiredFields(FakeForms.Required().Definition))
        {
            data.Add(field.Name);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(RequiredFieldNames))]
    public async Task An_update_that_omits_a_required_field_keeps_its_stored_value(string omitted)
    {
        var definition = FakeForms.Required().Definition;
        var store = NewStore();
        var stored = StoredRecord(store);
        Assert.Empty(store.WriteCalls);
        await using var host = await StartAsync(store);

        var supplied = WritableRequiredFields(definition).Where(field => field.Name != omitted).ToList();
        if (OptionalFieldOrNull(definition) is { } optional)
        {
            supplied.Add(optional);
        }

        Assert.NotEmpty(supplied);
        using var response = await PutJsonAsync(
            host,
            RecordPath(Required, stored.GlobalRecordId),
            ValuesBody(supplied.Select(field => (field.Name, ValidJson(field)))));

        var json = await ReadJsonAsync(response, HttpStatusCode.OK);
        var values = json.GetProperty("values");
        Assert.Equal(StoredJson(stored, omitted), values.GetProperty(omitted).GetRawText());
        foreach (var field in supplied)
        {
            Assert.Equal(ValidJson(field), values.GetProperty(field.Name).GetRawText());
        }

        // The omitted key never reaches the store, which leaves its column unchanged.
        var call = Assert.Single(store.WriteCalls);
        Assert.Equal(nameof(IDataStore.UpdateRecordAsync), call.Method);
        Assert.NotNull(call.Values);
        Assert.Equal(
            supplied.Select(field => field.Name).Order(StringComparer.Ordinal).ToArray(),
            call.Values.Keys.Order(StringComparer.Ordinal).ToArray());
    }

    public static TheoryData<string, string> RequiredFieldEmptyUpdates()
    {
        var data = new TheoryData<string, string>();
        foreach (var field in WritableRequiredFields(FakeForms.Required().Definition))
        {
            data.Add(field.Name, "null");
            if (ReadsEmptyStringAsEmpty(field.FieldType))
            {
                data.Add(field.Name, "\"\"");
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(RequiredFieldEmptyUpdates))]
    public async Task An_update_that_sends_a_required_field_empty_is_validation_failed_for_that_field_alone(
        string name,
        string emptyJson)
    {
        var definition = FakeForms.Required().Definition;
        var store = NewStore();
        var stored = StoredRecord(store);
        var before = Snapshot(store);
        Assert.Empty(store.WriteCalls);
        await using var host = await StartAsync(store);

        using var response = await PutJsonAsync(
            host, RecordPath(Required, stored.GlobalRecordId), ValuesBody([(name, emptyJson)]));

        var problem = await ProblemAssert.AssertProblemAsync(
            response, StatusCodes.Status400BadRequest, ProblemCodes.ValidationFailed);
        var expected = ExpectedRequired(definition, [name]);
        Assert.Single(expected);
        ProblemAssert.AssertErrors(problem, [.. expected]);
        AssertNothingWritten(store, before);
    }

    // ---------------------------------------------------------------- read-only values and the required gate

    [Fact]
    public async Task A_new_record_cannot_satisfy_a_read_only_required_field_by_supplying_it()
    {
        var (form, readOnly) = RequiredReadOnlyForm();
        var definition = form.Definition;
        Assert.True(readOnly.Validation.ReadOnly);
        Assert.True(readOnly.Validation.Required);
        var store = new FakeDataStore(form, FakeForms.Typed());
        var before = Snapshot(store);
        await using var host = await StartAsync(store);

        var entries = WritableRequiredFields(definition).Select(field => (field.Name, ValidJson(field)))
            .Append((readOnly.Name, ValidJson(readOnly)));
        using var response = await PostJsonAsync(host, RecordsPath(Required), ValuesBody(entries));

        var problem = await ProblemAssert.AssertProblemAsync(
            response, StatusCodes.Status400BadRequest, ProblemCodes.ValidationFailed);
        var expected = ExpectedRequired(definition, [readOnly.Name]);
        Assert.Single(expected);
        ProblemAssert.AssertErrors(problem, [.. expected]);
        AssertNothingWritten(store, before);
    }

    [Fact]
    public async Task An_update_that_sends_a_read_only_required_field_as_null_keeps_its_stored_value()
    {
        var (form, readOnly) = RequiredReadOnlyForm();
        Assert.True(readOnly.Validation.ReadOnly);
        Assert.True(readOnly.Validation.Required);
        var writable = WritableRequiredFields(form.Definition).First();
        var store = NewStore(form);
        var stored = Assert.Single(store.Records(Required));
        Assert.NotNull(stored.Values[readOnly.Name]);
        await using var host = await StartAsync(store);

        using var response = await PutJsonAsync(
            host, RecordPath(Required, stored.GlobalRecordId),
            ValuesBody([(readOnly.Name, "null"), (writable.Name, ValidJson(writable))]));

        var json = await ReadJsonAsync(response, HttpStatusCode.OK);
        var values = json.GetProperty("values");
        Assert.Equal(StoredJson(stored, readOnly.Name), values.GetProperty(readOnly.Name).GetRawText());
        Assert.Equal(ValidJson(writable), values.GetProperty(writable.Name).GetRawText());

        var call = Assert.Single(store.WriteCalls);
        Assert.Equal(nameof(IDataStore.UpdateRecordAsync), call.Method);
        Assert.NotNull(call.Values);
        Assert.Equal(writable.Name, Assert.Single(call.Values.Keys));
    }

    [Fact]
    public async Task An_update_cannot_fill_an_empty_read_only_required_field()
    {
        var (form, readOnly) = RequiredReadOnlyForm();
        var definition = form.Definition;
        Assert.True(readOnly.Validation.ReadOnly);
        Assert.True(readOnly.Validation.Required);
        var writable = WritableRequiredFields(definition).First();
        var values = StoredRequiredValues(definition);
        values[readOnly.Name] = null;
        var store = new FakeDataStore(form with { Records = [new FakeRecordSeed(1, values)] }, FakeForms.Typed());
        var stored = Assert.Single(store.Records(Required));
        Assert.Null(stored.Values[readOnly.Name]);
        var before = Snapshot(store);
        await using var host = await StartAsync(store);

        using var response = await PutJsonAsync(
            host, RecordPath(Required, stored.GlobalRecordId),
            ValuesBody([(readOnly.Name, ValidJson(readOnly)), (writable.Name, ValidJson(writable))]));

        var problem = await ProblemAssert.AssertProblemAsync(
            response, StatusCodes.Status400BadRequest, ProblemCodes.ValidationFailed);
        var expected = ExpectedRequired(definition, [readOnly.Name]);
        Assert.Single(expected);
        ProblemAssert.AssertErrors(problem, [.. expected]);
        AssertNothingWritten(store, before);
    }

    // ---------------------------------------------------------------- values that are dropped, not errors

    [Fact]
    public async Task A_new_record_drops_read_only_and_system_values_and_assigns_its_own_identity()
    {
        var definition = FakeForms.Required().Definition;
        var required = WritableRequiredFields(definition);
        var readOnly = DataFields(definition).First(field => field.Validation.ReadOnly);
        var store = NewStore();
        await using var host = await StartAsync(store);

        var entries = required.Select(field => (field.Name, ValidJson(field)))
            .Append((readOnly.Name, JsonSerializer.Serialize(ValidText)))
            .Concat(SystemEntries);
        using var response = await PostJsonAsync(host, RecordsPath(Required), ValuesBody(entries));

        var json = await ReadJsonAsync(response, HttpStatusCode.Created);
        Assert.Equal(1, json.GetProperty("recStatus").GetInt32());
        Assert.NotEqual(SuppliedUniqueKey, json.GetProperty("uniqueKey").GetInt32());
        var globalRecordId = json.GetProperty("globalRecordId").GetString();
        Assert.NotNull(globalRecordId);
        Assert.Matches(GuidPattern, globalRecordId);
        Assert.NotEqual(SuppliedGlobalRecordId, globalRecordId, StringComparer.OrdinalIgnoreCase);

        var values = json.GetProperty("values");
        Assert.Equal(JsonValueKind.Null, values.GetProperty(readOnly.Name).ValueKind);
        foreach (var field in required)
        {
            Assert.Equal(ValidJson(field), values.GetProperty(field.Name).GetRawText());
        }

        var call = Assert.Single(store.WriteCalls);
        Assert.Equal(nameof(IDataStore.CreateRecordAsync), call.Method);
        Assert.NotNull(call.Values);
        Assert.Equal(
            required.Select(field => field.Name).Order(StringComparer.Ordinal).ToArray(),
            call.Values.Keys.Order(StringComparer.Ordinal).ToArray());
        Assert.DoesNotContain(readOnly.Name, call.Values.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var (systemName, _) in SystemEntries)
        {
            Assert.DoesNotContain(systemName, call.Values.Keys, StringComparer.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task A_new_record_drops_label_group_and_unsupported_values()
    {
        var definition = FakeForms.Typed().Definition;
        var dataField = DataFields(definition).First(field => !field.Validation.ReadOnly);
        var nonData = NonDataFields(definition);
        Assert.Contains(nonData, field => field.FieldType == FieldType.Label);
        Assert.Contains(nonData, field => field.FieldType == FieldType.Group);
        Assert.Contains(nonData, field => field.FieldType == FieldType.Unsupported);

        var store = NewStore();
        await using var host = await StartAsync(store);

        var entries = nonData.Select(field => (field.Name, JsonSerializer.Serialize(ValidText)))
            .Append((dataField.Name, ValidJson(dataField)));
        using var response = await PostJsonAsync(host, RecordsPath(Typed), ValuesBody(entries));

        var json = await ReadJsonAsync(response, HttpStatusCode.Created);
        var values = json.GetProperty("values");
        Assert.Equal(
            DataFields(definition).Select(field => field.Name).ToArray(),
            values.EnumerateObject().Select(member => member.Name).ToArray());
        Assert.Equal(ValidJson(dataField), values.GetProperty(dataField.Name).GetRawText());
        foreach (var field in nonData)
        {
            Assert.False(
                values.TryGetProperty(field.Name, out _),
                $"The response values hold the {field.FieldType} field {field.Name}.");
        }

        var call = Assert.Single(store.WriteCalls);
        Assert.Equal(nameof(IDataStore.CreateRecordAsync), call.Method);
        Assert.NotNull(call.Values);
        Assert.Equal(new[] { dataField.Name }, call.Values.Keys.ToArray());
    }

    public static TheoryData<int> FormsWithDroppedFields() => new() { Required, Typed };

    [Theory]
    [MemberData(nameof(FormsWithDroppedFields))]
    public async Task A_new_record_holding_only_dropped_values_is_empty_record(int viewId)
    {
        var definition = DefinitionOf(viewId);
        var dropped = NonDataFields(definition)
            .Concat(DataFields(definition).Where(field => field.Validation.ReadOnly))
            .ToList();
        Assert.NotEmpty(dropped);

        var store = NewStore();
        var before = Snapshot(store);
        await using var host = await StartAsync(store);

        var entries = dropped.Select(field => (field.Name, JsonSerializer.Serialize(ValidText))).Concat(SystemEntries);
        using var response = await PostJsonAsync(host, RecordsPath(viewId), ValuesBody(entries));

        await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, ProblemCodes.EmptyRecord);
        AssertNothingWritten(store, before);
    }

    // ---------------------------------------------------------------- empty_record before the required gate

    public static TheoryData<string> EmptyRequiredFormBodies()
    {
        var dataFields = DataFields(FakeForms.Required().Definition);
        return new TheoryData<string>
        {
            ValuesBody([]),
            ValuesBody(dataFields.Select(field => (field.Name, "null"))),
            ValuesBody(dataFields.Select(field =>
                (field.Name, ReadsEmptyStringAsEmpty(field.FieldType) ? "\"\"" : "null"))),
        };
    }

    [Theory]
    [MemberData(nameof(EmptyRequiredFormBodies))]
    public async Task A_new_record_whose_values_are_all_empty_is_empty_record_even_with_required_fields(string body)
    {
        var store = NewStore();
        var before = Snapshot(store);
        await using var host = await StartAsync(store);

        using var response = await PostJsonAsync(host, RecordsPath(Required), body);

        // ProblemAssert requires empty_record to carry no errors member.
        await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, ProblemCodes.EmptyRecord);
        AssertNothingWritten(store, before);
    }

    // ---------------------------------------------------------------- expected messages, built here

    // The required messages for the fields of missing, in page position, then tab index, order. An empty required
    // field gets no further checks, so each carries exactly one message.
    private static IReadOnlyList<(string Key, string[] Messages)> ExpectedRequired(
        FormDefinition definition,
        IEnumerable<string> missing)
    {
        var wanted = new HashSet<string>(missing, StringComparer.Ordinal);
        return InOrder(definition)
            .Where(entry => IsRequiredDataField(entry.Field) && wanted.Contains(entry.Field.Name))
            .Select(entry => (
                Key: entry.Field.Name,
                Messages: new[]
                {
                    string.Format(
                        CultureInfo.InvariantCulture, RequiredTemplate, entry.Field.Prompt ?? entry.Field.Name, entry.Page.Name),
                }))
            .ToArray();
    }

    // ---------------------------------------------------------------- definition walks, independent of the API

    private static IEnumerable<(PageDef Page, FieldDef Field)> InOrder(FormDefinition definition) =>
        definition.Pages
            .OrderBy(page => page.Position)
            .SelectMany(page => page.Fields.OrderBy(field => field.TabIndex).Select(field => (page, field)));

    private static bool IsDataField(FieldDef field) => DataTypes.Contains(field.FieldType);

    private static bool IsRequiredDataField(FieldDef field) =>
        IsDataField(field) && field.Validation.Required;

    private static IReadOnlyList<FieldDef> DataFields(FormDefinition definition) =>
        InOrder(definition).Select(entry => entry.Field).Where(IsDataField).ToArray();

    private static IReadOnlyList<FieldDef> NonDataFields(FormDefinition definition) =>
        InOrder(definition).Select(entry => entry.Field).Where(field => !IsDataField(field)).ToArray();

    private static IReadOnlyList<FieldDef> RequiredFields(FormDefinition definition) =>
        InOrder(definition).Select(entry => entry.Field).Where(IsRequiredDataField).ToArray();

    private static IEnumerable<FieldDef> WritableRequiredFields(FormDefinition definition) =>
        RequiredFields(definition).Where(field => !field.Validation.ReadOnly);

    private static FieldDef? OptionalFieldOrNull(FormDefinition definition) =>
        DataFields(definition).FirstOrDefault(field => !field.Validation.Required && !field.Validation.ReadOnly);

    private static FormDefinition DefinitionOf(int viewId) => viewId switch
    {
        Required => FakeForms.Required().Definition,
        Typed => FakeForms.Typed().Definition,
        _ => throw new ArgumentOutOfRangeException(nameof(viewId), viewId, "The tests use forms 902 and 903 only."),
    };

    // The empty value of the text family and of dates; in a number, option or checkbox field "" is a type failure.
    private static bool ReadsEmptyStringAsEmpty(FieldType type) =>
        type is FieldType.Text or FieldType.Multiline or FieldType.LegalValues or FieldType.Date;

    // A value of the field's JSON type that passes every check the synthetic forms set.
    private static string ValidJson(FieldDef field) => field.FieldType switch
    {
        FieldType.Text or FieldType.Multiline when field.Validation.Pattern is null
            && field.Validation.MaxLength is not < 2 => JsonSerializer.Serialize(ValidText),
        FieldType.Number when field.Validation.Pattern is null or "###" => ValidNumber,
        FieldType.Date when field.Validation.Lower is null && field.Validation.Upper is null =>
            JsonSerializer.Serialize(ValidDate),
        FieldType.Checkbox => "true",
        FieldType.Option when field.Options is [var first, ..] => JsonSerializer.Serialize(first.Value),
        FieldType.LegalValues when field.Options is [var first, ..] => JsonSerializer.Serialize(first.Value),
        _ => throw new InvalidOperationException($"No valid value is known for the {field.FieldType} field {field.Name}."),
    };

    // The stored value of a seeded record, of the exact CLR type of the field's column family.
    private static object StoredValue(FieldDef field) => field.FieldType switch
    {
        FieldType.Text or FieldType.Multiline => StoredText,
        FieldType.Number => StoredNumber,
        FieldType.Date => StoredDate,
        FieldType.Checkbox => false,
        FieldType.Option => (short)0,
        FieldType.LegalValues when field.Options is [var first, ..] => first.Value,
        _ => throw new InvalidOperationException($"No stored value is known for the {field.FieldType} field {field.Name}."),
    };

    // ---------------------------------------------------------------- store, host and requests

    private static (FakeForm Form, FieldDef ReadOnly) RequiredReadOnlyForm()
    {
        var form = FakeForms.Required();
        var readOnly = DataFields(form.Definition).First(field => field.Validation.ReadOnly);
        var required = readOnly with { Validation = readOnly.Validation with { Required = true } };
        var pages = form.Definition.Pages.Select(page => page.PageId == readOnly.PageId
            ? page with { Fields = page.Fields.Select(field => field.Name == readOnly.Name ? required : field).ToArray() }
            : page).ToArray();
        return (form with { Definition = form.Definition with { Pages = pages } }, required);
    }

    private static Dictionary<string, object?> StoredRequiredValues(FormDefinition definition) =>
        RequiredFields(definition)
            .ToDictionary(field => field.Name, field => (object?)StoredValue(field), StringComparer.Ordinal);

    // Form 902 with one active record whose required fields are all set, beside form 903.
    private static FakeDataStore NewStore(FakeForm? requiredForm = null)
    {
        var form = requiredForm ?? FakeForms.Required();
        var values = StoredRequiredValues(form.Definition);
        return new FakeDataStore(form with { Records = [new FakeRecordSeed(1, values)] }, FakeForms.Typed());
    }

    private static RecordDto StoredRecord(FakeDataStore store)
    {
        var stored = Assert.Single(store.Records(Required));
        foreach (var field in RequiredFields(FakeForms.Required().Definition))
        {
            Assert.NotNull(stored.Values[field.Name]);
        }

        return stored;
    }

    private static string StoredJson(RecordDto stored, string name) =>
        JsonSerializer.Serialize(stored.Values[name], ApiJson.Options);

    // RecordDto equality compares its values by reference, so the records are compared as their JSON text.
    private static string Snapshot(FakeDataStore store) =>
        JsonSerializer.Serialize(store.Records(Required), ApiJson.Options) + "\n"
        + JsonSerializer.Serialize(store.Records(Typed), ApiJson.Options);

    private static void AssertNothingWritten(FakeDataStore store, string before)
    {
        Assert.Empty(store.WriteCalls);
        Assert.Equal(before, Snapshot(store));
    }

    private static Task<ApiHost> StartAsync(FakeDataStore store) =>
        ApiHost.StartAsync(new ApiHostOptions { DataStore = store });

    private static string ValuesBody(IEnumerable<(string Name, string Json)> entries) =>
        "{\"values\":{"
        + string.Join(',', entries.Select(entry => JsonSerializer.Serialize(entry.Name) + ":" + entry.Json))
        + "}}";

    private static string RecordsPath(int viewId) => $"/api/forms/{viewId}/records";

    private static string RecordPath(int viewId, string globalRecordId) =>
        $"{RecordsPath(viewId)}/{Uri.EscapeDataString(globalRecordId)}";

    private static Task<HttpResponseMessage> PostJsonAsync(ApiHost host, string path, string body) =>
        ContractHttp.SendAsync(host.Client, HttpMethod.Post, path, ContractHttp.Json(body));

    private static Task<HttpResponseMessage> PutJsonAsync(ApiHost host, string path, string body) =>
        ContractHttp.SendAsync(host.Client, HttpMethod.Put, path, ContractHttp.Json(body));

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(
            response.StatusCode == expected,
            $"Expected status {(int)expected} but got {(int)response.StatusCode}. Body: {body}");
        Assert.Equal(ContractHttp.JsonMediaType, response.Content.Headers.ContentType?.MediaType);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.Clone();
    }
}
