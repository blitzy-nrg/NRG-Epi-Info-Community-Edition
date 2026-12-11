using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using EpiInfo.Api.Errors;
using EpiInfo.Api.Http;
using EpiInfo.Api.Services;
using EpiInfo.Api.Tests.Infrastructure;
using EpiInfo.CheckCode;
using EpiInfo.Domain;
using EpiInfo.Domain.Contracts;
using EpiInfo.Domain.Exceptions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace EpiInfo.Api.Tests.Contract;

/// <summary>
/// The field-event contract over the in-memory store: the request shape of
/// <c>POST /api/forms/{viewId}/checkcode/field-event</c>, its value typing and field resolution, the complete
/// record handed to the interpreter, assignment conversion, and the empty response of a form with no program.
/// Also covers the <c>GET /api/forms/{viewId}</c> analysis fallback and the DATA-01 guarantee that record GETs
/// by id and ordinal return stored values without loading or running check code or writing. No test needs a database.
/// </summary>
/// <remarks>
/// <para>
/// Each test uses its own <see cref="FakeDataStore"/>, and HTTP tests also start their own <see cref="ApiHost"/>.
/// The typed field-event cases choose fields at run time from the definition of <see cref="FakeForms.Typed"/> by their field type.
/// </para>
/// <para>
/// A <see cref="RecordingInterpreter"/> captures what the service passes to the interpreter. Assignment conversion
/// tests can supply their own effects and diagnostics. Tests for program and evaluation limits use the real
/// interpreter and verify the HTTP response and check-code log.
/// </para>
/// </remarks>
public sealed class FieldEventContractTests
{
    private const string FieldAfter = "FieldAfter";
    private const string UnknownName = "NoSuchFIELD";
    private const string UnknownFieldMessage = "Unknown field.";
    private const string UnsupportedFieldMessage = "The field type is not supported here.";
    private const string AnalysisFailedMessage = "Check code could not be analysed.";

    // The canonical spellings of the system names, as the contract fixes them, independent of the Domain list.
    private static readonly string[] SystemNames = ["UniqueKey", "RecStatus", "GlobalRecordId", "FKEY"];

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

    private static readonly string[] ResponseMembers = ["enabled", "disabled", "cleared", "assigned", "dialogs", "diagnostics"];

    private static readonly string[] EmptyArrayMembers = ["enabled", "disabled", "cleared", "dialogs", "diagnostics"];

    // A few rows repeat ErrorContractTests' field-event rows on purpose: this class owns the field-event request
    // contract, so its member rules stand complete here.
    public static TheoryData<string, string, string> MalformedMemberCases()
    {
        var text = TypedField(FieldType.Text).Name;
        var fieldName = Quote(text);
        var eventName = Quote(FieldAfter);
        const string NoValues = "{}";

        return new TheoryData<string, string, string>
        {
            { Body(null, fieldName, NoValues), "event", RequestShape.EventMessage },
            { Body("1", fieldName, NoValues), "event", RequestShape.EventMessage },
            { Body("null", fieldName, NoValues), "event", RequestShape.EventMessage },
            { Body(Quote("fieldafter"), fieldName, NoValues), "event", RequestShape.EventMessage },
            { Body(Quote("FieldChange"), fieldName, NoValues), "event", RequestShape.EventMessage },
            { Body(eventName, null, NoValues), "fieldName", RequestShape.FieldNameMessage },
            { Body(eventName, "7", NoValues), "fieldName", RequestShape.FieldNameMessage },
            { Body(eventName, "null", NoValues), "fieldName", RequestShape.FieldNameMessage },
            { Body(eventName, fieldName, null), "values", RequestShape.ValuesNotObjectMessage },
            { Body(eventName, fieldName, "[]"), "values", RequestShape.ValuesNotObjectMessage },
            { Body(eventName, fieldName, "\"x\""), "values", RequestShape.ValuesNotObjectMessage },
            { Body(eventName, fieldName, $"{{{fieldName}:\"a\",{fieldName}:\"b\"}}"), "values", RequestShape.ValuesDuplicateMessage },
            {
                Body(eventName, fieldName, $"{{{fieldName}:\"a\",{Quote(text.ToUpperInvariant())}:\"b\"}}"),
                "values",
                RequestShape.ValuesDuplicateMessage
            },
        };
    }

    [Theory]
    [MemberData(nameof(MalformedMemberCases))]
    public async Task A_member_of_the_wrong_shape_is_bad_request_keyed_by_that_member(string body, string key, string message)
    {
        var interpreter = new RecordingInterpreter();
        await using var host = await StartAsync(interpreter);

        using var response = await PostFieldEventAsync(host, body);

        var problem = await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, ProblemCodes.BadRequest);
        ProblemAssert.AssertErrors(problem, (key, [message]));
        Assert.Empty(interpreter.Calls);
    }

    [Fact]
    public async Task Every_mistyped_value_is_one_bad_request_message_prefixed_with_its_stored_name()
    {
        var interpreter = new RecordingInterpreter();
        await using var host = await StartAsync(interpreter);
        var dataFields = TypedDataFields();
        Assert.All(DataTypes, type => Assert.Contains(dataFields, field => field.FieldType == type));

        var values = new JsonObject();
        var expected = new List<string>(dataFields.Count);
        foreach (var field in dataFields)
        {
            // Supplied in another casing, so each message must name the field as stored.
            var supplied = field.Name.ToLowerInvariant();
            Assert.NotEqual(field.Name, supplied);
            values[supplied] = MistypedValue(field.FieldType);
            expected.Add(TypeMessage(field));
        }

        using var response = await PostFieldEventAsync(
            host, Body(Quote(FieldAfter), Quote(TypedField(FieldType.Text).Name), values.ToJsonString()));

        var problem = await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, ProblemCodes.BadRequest);
        ProblemAssert.AssertErrors(problem, ("values", [.. expected]));
        Assert.Empty(interpreter.Calls);
    }

    public static TheoryData<FieldType, string> SingleMistypedValueCases() => new()
    {
        { FieldType.Option, "\"1\"" },
        { FieldType.Option, "32768" },
        { FieldType.Option, "-32769" },
        { FieldType.Option, "1e5" },
        { FieldType.Text, "{}" },
        { FieldType.Text, "[]" },
    };

    [Theory]
    [MemberData(nameof(SingleMistypedValueCases))]
    public async Task A_mistyped_value_or_unrepresentable_option_index_is_a_type_failure(FieldType type, string token)
    {
        var interpreter = new RecordingInterpreter();
        await using var host = await StartAsync(interpreter);
        var field = TypedField(type);

        using var response = await PostFieldEventAsync(
            host,
            Body(Quote(FieldAfter), Quote(TypedField(FieldType.Text).Name), $"{{{Quote(field.Name)}:{token}}}"));

        var problem = await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, ProblemCodes.BadRequest);
        ProblemAssert.AssertErrors(problem, ("values", [TypeMessage(field)]));
        Assert.Empty(interpreter.Calls);
    }

    public static TheoryData<string, string[]> UnknownNameCases()
    {
        var text = Quote(TypedField(FieldType.Text).Name);
        return new TheoryData<string, string[]>
        {
            { Body(Quote(FieldAfter), text, $"{{{Quote(UnknownName)}:\"x\"}}"), [UnknownName] },
            { Body(Quote(FieldAfter), Quote("nosuch"), "{}"), ["nosuch"] },
            { Body(Quote(FieldAfter), text, "{\"LASTSaveTime\":\"caller-stamp\"}"), ["LASTSaveTime"] },
            { Body(Quote(FieldAfter), Quote("lastSaveTime"), "{}"), ["lastSaveTime"] },
            { Body(Quote(FieldAfter), Quote("NOSUCH"), "{\"nosuch\":\"x\"}"), ["nosuch", "NOSUCH"] },
            { Body(Quote(FieldAfter), Quote("NOSUCH"), "{\"NOSUCH\":\"x\"}"), ["NOSUCH"] },
        };
    }

    [Theory]
    [MemberData(nameof(UnknownNameCases))]
    public async Task A_name_that_is_not_on_the_form_is_unknown_field_keyed_as_supplied(string body, string[] keys)
    {
        var interpreter = new RecordingInterpreter();
        await using var host = await StartAsync(interpreter);

        using var response = await PostFieldEventAsync(host, body);

        var problem = await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, ProblemCodes.UnknownField);
        ProblemAssert.AssertErrors(problem, keys.Select(key => (key, new[] { UnknownFieldMessage })).ToArray());
        Assert.Empty(interpreter.Calls);
    }

    public static TheoryData<string> UnsupportedFieldNames()
    {
        var data = new TheoryData<string>
        {
            TypedField(FieldType.Label).Name,
            TypedField(FieldType.Group).Name,
            TypedField(FieldType.Unsupported).Name,
        };

        foreach (var systemName in SystemNames)
        {
            data.Add(systemName);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(UnsupportedFieldNames))]
    public async Task A_field_name_on_a_label_group_unsupported_or_system_field_is_unsupported_field_in_stored_casing(
        string storedName)
    {
        var interpreter = new RecordingInterpreter();
        await using var host = await StartAsync(interpreter);
        var supplied = OtherCasing(storedName);

        using var response = await PostFieldEventAsync(host, Body(Quote("FieldBefore"), Quote(supplied), "{}"));

        var problem = await ProblemAssert.AssertProblemAsync(
            response, StatusCodes.Status400BadRequest, ProblemCodes.UnsupportedField);
        ProblemAssert.AssertErrors(problem, (storedName, [UnsupportedFieldMessage]));
        Assert.Empty(interpreter.Calls);
    }

    [Theory]
    [InlineData("firstSaveLogonName")]
    [InlineData("firstSaveTime")]
    [InlineData("lastSaveLogonName")]
    [InlineData("lastSaveTime")]
    public async Task A_stamp_named_text_field_is_unsupported_as_an_event_target(string storedName)
    {
        var form = FakeForms.WithSaveStampField(storedName);
        var interpreter = new RecordingInterpreter();
        await using var host = await StartAsync(interpreter, new FakeDataStore(form));

        using var response = await PostFieldEventAsync(
            host, Body(Quote(FieldAfter), Quote(OtherCasing(storedName)), "{}"), form.Definition.ViewId);

        var problem = await ProblemAssert.AssertProblemAsync(
            response, StatusCodes.Status400BadRequest, ProblemCodes.UnsupportedField);
        ProblemAssert.AssertErrors(problem, (storedName, [UnsupportedFieldMessage]));
        Assert.Empty(interpreter.Calls);
    }

    [Fact]
    public async Task A_mistyped_value_is_reported_before_unknown_and_unsupported_names()
    {
        var interpreter = new RecordingInterpreter();
        await using var host = await StartAsync(interpreter);
        var text = TypedField(FieldType.Text);
        var values = new JsonObject { [text.Name] = 5, [UnknownName] = "x" };

        using var response = await PostFieldEventAsync(
            host, Body(Quote(FieldAfter), Quote(TypedField(FieldType.Label).Name), values.ToJsonString()));

        var problem = await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, ProblemCodes.BadRequest);
        ProblemAssert.AssertErrors(problem, ("values", [TypeMessage(text)]));
        Assert.Empty(interpreter.Calls);
    }

    [Fact]
    public async Task An_unknown_name_is_reported_before_an_unsupported_field_name()
    {
        var interpreter = new RecordingInterpreter();
        await using var host = await StartAsync(interpreter);

        using var response = await PostFieldEventAsync(
            host, Body(Quote(FieldAfter), Quote(TypedField(FieldType.Group).Name), $"{{{Quote(UnknownName)}:\"x\"}}"));

        var problem = await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, ProblemCodes.UnknownField);
        ProblemAssert.AssertErrors(problem, (UnknownName, [UnknownFieldMessage]));
        Assert.Empty(interpreter.Calls);
    }

    [Fact]
    public async Task Values_of_label_group_unsupported_and_system_fields_are_dropped_without_a_type_check()
    {
        var interpreter = new RecordingInterpreter();
        await using var host = await StartAsync(interpreter);
        var text = TypedField(FieldType.Text);

        // Every non-data value has a JSON type no data field would accept, so a type check would fail the call.
        var values = new JsonObject
        {
            [text.Name] = "abc",
            [TypedField(FieldType.Label).Name] = 5,
            [TypedField(FieldType.Group).Name] = new JsonArray(1, 2),
            [TypedField(FieldType.Unsupported).Name] = new JsonObject { ["nested"] = true },
            [SystemNames[0]] = new JsonArray(),
            [SystemNames[1]] = "x",
            [SystemNames[2]] = 1.5,
            [SystemNames[3]] = new JsonObject(),
        };

        using var response = await PostFieldEventAsync(
            host, Body(Quote(FieldAfter), Quote(text.Name.ToLowerInvariant()), values.ToJsonString()));

        await ReadJsonAsync(response);
        var call = Assert.Single(interpreter.Calls);
        Assert.Equal(FakeForms.Typed().Definition.Name, call.FormName);
        Assert.Null(call.Program);
        Assert.Equal(FieldAfter, call.EventName);
        Assert.Equal(text.Name, call.FieldName);
        Assert.Equal(TypedDataFields().Select(field => field.Name), call.Values.Select(entry => entry.Key));
        Assert.Equal("abc", ValueOf(call, text.Name));
    }

    [Theory]
    [InlineData("firstSaveLogonName")]
    [InlineData("firstSaveTime")]
    [InlineData("lastSaveLogonName")]
    [InlineData("lastSaveTime")]
    public async Task A_stamp_named_text_field_is_dropped_from_the_interpreter_values(string storedName)
    {
        var form = FakeForms.WithSaveStampField(storedName);
        var interpreter = new RecordingInterpreter();
        await using var host = await StartAsync(interpreter, new FakeDataStore(form));
        var values = new JsonObject { [OtherCasing(storedName)] = "caller-stamp", [FakeForms.TextField] = "abc" };

        using var response = await PostFieldEventAsync(
            host, Body(Quote(FieldAfter), Quote(FakeForms.TextField), values.ToJsonString()), form.Definition.ViewId);

        await ReadJsonAsync(response);
        var call = Assert.Single(interpreter.Calls);
        Assert.Equal(FakeForms.TextField, call.FieldName);
        var value = Assert.Single(call.Values);
        Assert.Equal(FakeForms.TextField, value.Key);
        Assert.Equal("abc", value.Value);
    }

    [Fact]
    public async Task An_empty_values_object_passes_every_data_field_as_null_and_an_empty_checkbox_as_false()
    {
        var interpreter = new RecordingInterpreter();
        await using var host = await StartAsync(interpreter);

        using var response = await PostFieldEventAsync(
            host, Body(Quote(FieldAfter), Quote(TypedField(FieldType.Text).Name), "{}"));

        await ReadJsonAsync(response);
        var call = Assert.Single(interpreter.Calls);
        var dataFields = TypedDataFields();
        Assert.Equal(dataFields.Select(field => field.Name), call.Values.Select(entry => entry.Key));
        foreach (var field in dataFields)
        {
            if (field.FieldType == FieldType.Checkbox)
            {
                Assert.False(Assert.IsType<bool>(ValueOf(call, field.Name)));
            }
            else
            {
                Assert.Null(ValueOf(call, field.Name));
            }
        }
    }

    [Fact]
    public async Task A_null_checkbox_value_is_accepted_and_passed_to_the_interpreter_as_false()
    {
        var interpreter = new RecordingInterpreter();
        await using var host = await StartAsync(interpreter);
        var checkbox = TypedField(FieldType.Checkbox);
        var values = new JsonObject { [checkbox.Name.ToLowerInvariant()] = null };

        using var response = await PostFieldEventAsync(
            host, Body(Quote("FieldClick"), Quote(checkbox.Name), values.ToJsonString()));

        await ReadJsonAsync(response);
        var call = Assert.Single(interpreter.Calls);
        Assert.Equal(checkbox.Name, call.FieldName);
        Assert.False(Assert.IsType<bool>(ValueOf(call, checkbox.Name)));
    }

    public static TheoryData<string, short?> AcceptedOptionValueCases() => new()
    {
        { "32767", 32767 },
        { "-32768", -32768 },
        { "null", null },
    };

    [Theory]
    [MemberData(nameof(AcceptedOptionValueCases))]
    public async Task A_smallint_option_index_or_null_is_passed_to_the_interpreter(string token, short? expected)
    {
        var interpreter = new RecordingInterpreter();
        await using var host = await StartAsync(interpreter);
        var option = TypedField(FieldType.Option).Name;
        var nameToken = Quote(option);

        using var response = await PostFieldEventAsync(
            host, Body(Quote(FieldAfter), nameToken, $"{{{nameToken}:{token}}}"));

        await ReadJsonAsync(response);
        var call = Assert.Single(interpreter.Calls);
        var value = ValueOf(call, option);
        if (expected is short index)
        {
            Assert.Equal(index, Assert.IsType<short>(value));
        }
        else
        {
            Assert.Null(value);
        }
    }

    public static TheoryData<string, FieldType> NoProgramCases() => new()
    {
        { FieldAfter, FieldType.Text },
        { "FieldBefore", FieldType.Text },
        { "FieldClick", FieldType.Checkbox },
    };

    [Theory]
    [MemberData(nameof(NoProgramCases))]
    public async Task An_event_on_a_form_with_no_program_returns_every_array_empty(string eventName, FieldType fieldType)
    {
        Assert.Null(FakeForms.Typed().Program);
        await using var host = await StartAsync();

        var values = new JsonObject();
        foreach (var field in TypedDataFields())
        {
            values[field.Name] = ValidValue(field);
        }

        using var response = await PostFieldEventAsync(
            host, Body(Quote(eventName), Quote(TypedField(fieldType).Name), values.ToJsonString()));

        var root = await ReadJsonAsync(response);
        Assert.Equal(ResponseMembers, root.EnumerateObject().Select(member => member.Name));
        foreach (var member in EmptyArrayMembers)
        {
            var array = root.GetProperty(member);
            Assert.Equal(JsonValueKind.Array, array.ValueKind);
            Assert.Equal(0, array.GetArrayLength());
        }

        var assigned = root.GetProperty("assigned");
        Assert.Equal(JsonValueKind.Object, assigned.ValueKind);
        Assert.Empty(assigned.EnumerateObject());
    }

    public static TheoryData<string?, string?> StoredProgramCases()
    {
        var program = $" \r\n{TypedWithProgram().Program}\r\n\t ";
        return new TheoryData<string?, string?>
        {
            { null, null },
            { "", null },
            { "   ", null },
            { "\r\n\t ", null },
            { program, program },
        };
    }

    [Theory]
    [MemberData(nameof(StoredProgramCases))]
    public async Task A_stored_program_is_passed_to_the_interpreter_unchanged_unless_blank(string? program, string? expected)
    {
        var store = new FakeDataStore(FakeForms.Typed().WithProgram(program));
        var storedProgram = await store.GetCheckCodeAsync(FakeForms.TypedViewId, CancellationToken.None);
        var interpreter = new RecordingInterpreter();
        await using var host = await StartAsync(interpreter, store);

        using var response = await PostFieldEventAsync(
            host, Body(Quote(FieldAfter), Quote(TypedField(FieldType.Text).Name), "{}"));

        await ReadJsonAsync(response);
        var call = Assert.Single(interpreter.Calls);
        Assert.Multiple(
            () => Assert.Equal(expected, storedProgram),
            () => Assert.Equal(expected, call.Program));
    }

    [Fact]
    public async Task Reading_a_program_for_an_unknown_form_throws_form_not_found()
    {
        var store = new FakeDataStore(FakeForms.Typed());

        var exception = await Assert.ThrowsAsync<FormNotFoundException>(
            () => store.GetCheckCodeAsync(FakeForms.EmptyViewId, CancellationToken.None));

        Assert.Equal(FakeForms.EmptyViewId, exception.ViewId);
    }

    [Fact]
    public async Task Record_reads_by_ordinal_and_id_return_stored_values_without_check_code_or_writes()
    {
        var form = FakeForms.WithRecords().WithProgram($"""
            FIELD {FakeForms.Name}
              BEFORE
                ASSIGN {FakeForms.Score} = (.)
              END-BEFORE
              AFTER
                CLEAR {FakeForms.Name}
              END-AFTER
            END-FIELD
            FIELD {FakeForms.Score}
              BEFORE
                DISABLE {FakeForms.Name}
              END-BEFORE
              AFTER
                ASSIGN {FakeForms.Score} = (.)
              END-AFTER
            END-FIELD
            """);
        var seeds = form.Records.Select((seed, index) => seed with
        {
            GlobalRecordId = $"00000000-0000-0000-0000-{index + 1:D12}",
        }).ToArray();
        var store = new FakeDataStore(form with { Records = seeds });
        var interpreter = new RecordLoadInterpreterSpy();
        await using var host = await StartAsync(interpreter, store);
        var viewId = form.Definition.ViewId;
        var recordsPath = $"{FormPath(form)}/records";
        var expectedReads = new List<FakeCall>();

        // The fake assigns consecutive keys in seed order, which also gives the ordinal with deleted rows included.
        for (var i = 0; i < seeds.Length; i++)
        {
            var seed = seeds[i];
            var ordinal = i + 1;
            await AssertStoredRecordAsync(host, $"{recordsPath}/at/{ordinal}?includeDeleted=true", seed, ordinal);
            await AssertStoredRecordAsync(host, $"{recordsPath}/{seed.GlobalRecordId}", seed, ordinal);
            expectedReads.Add(new FakeCall(nameof(IDataStore.GetRecordAtAsync), viewId, null, null));
            expectedReads.Add(new FakeCall(nameof(IDataStore.GetRecordAsync), viewId, seed.GlobalRecordId, null));
        }

        Assert.Empty(interpreter.Calls);
        Assert.Equal(expectedReads, store.Calls);
        Assert.Empty(store.WriteCalls);
        Assert.Empty(host.Logs.CheckCodeEntries);

        var storedRows = store.Records(viewId);
        Assert.Equal(seeds.Select(seed => seed.GlobalRecordId), storedRows.Select(row => row.GlobalRecordId));
        for (var i = 0; i < seeds.Length; i++)
        {
            Assert.Equal(i + 1, storedRows[i].UniqueKey);
            Assert.Equal(seeds[i].RecStatus, storedRows[i].RecStatus);
            Assert.Equal(
                seeds[i].Values.OrderBy(field => field.Key, StringComparer.Ordinal),
                storedRows[i].Values.OrderBy(field => field.Key, StringComparer.Ordinal));
        }
    }

    private static async Task AssertStoredRecordAsync(ApiHost host, string path, FakeRecordSeed seed, int uniqueKey)
    {
        using var response = await ContractHttp.SendAsync(host.Client, HttpMethod.Get, path);
        var root = await ReadJsonAsync(response);
        Assert.Equal(seed.GlobalRecordId, root.GetProperty("globalRecordId").GetString());
        Assert.Equal(uniqueKey, root.GetProperty("uniqueKey").GetInt32());
        Assert.Equal(seed.RecStatus, root.GetProperty("recStatus").GetInt32());

        var values = root.GetProperty("values");
        Assert.Equal(
            new[] { FakeForms.Name, FakeForms.Score },
            values.EnumerateObject().Select(field => field.Name).Order(StringComparer.Ordinal));
        Assert.Equal(Assert.IsType<string>(seed.Values[FakeForms.Name]), values.GetProperty(FakeForms.Name).GetString());
        var score = values.GetProperty(FakeForms.Score);
        if (seed.Values[FakeForms.Score] is { } storedScore)
        {
            Assert.Equal(Assert.IsType<double>(storedScore), score.GetDouble());
        }
        else
        {
            Assert.Equal(JsonValueKind.Null, score.ValueKind);
        }
    }

    /// <summary>Records every interpreter entry point, even if the caller discards its result.</summary>
    private sealed class RecordLoadInterpreterSpy : CheckCodeInterpreter
    {
        private readonly ConcurrentQueue<string> calls = new();

        public IReadOnlyList<string> Calls => calls.ToArray();

        public override IReadOnlyList<Diagnostic> Analyze(string formName, string? program)
        {
            calls.Enqueue(nameof(Analyze));
            return base.Analyze(formName, program);
        }

        public override FieldEventResponse Run(
            string formName,
            string? program,
            string eventName,
            string fieldName,
            IReadOnlyDictionary<string, object?> values)
        {
            calls.Enqueue(nameof(Run));
            return base.Run(formName, program, eventName, fieldName, values);
        }

        public override IReadOnlyList<CheckCodeBlock> ListBlocks(string? program)
        {
            calls.Enqueue(nameof(ListBlocks));
            return base.ListBlocks(program);
        }
    }

    [Theory]
    [InlineData(FieldType.Number, 1d, true)]
    [InlineData(FieldType.Number, "text", false)]
    [InlineData(FieldType.Number, null, true)]
    [InlineData(FieldType.Text, "text", true)]
    public async Task The_interpreter_receives_an_assignment_check_backed_by_field_metadata(
        FieldType targetType, object? proposedValue, bool expected)
    {
        var interpreter = new RecordingInterpreter();
        await using var host = await StartAsync(interpreter);
        var target = TypedField(targetType).Name;

        using var response = await PostFieldEventAsync(host, Body(Quote(FieldAfter), Quote(target), "{}"));

        await ReadJsonAsync(response);
        var call = Assert.Single(interpreter.Calls);
        var check = Assert.IsAssignableFrom<IAssignmentTargetCheck>(call.AssignmentTargetCheck);
        Assert.Equal(expected, check.Accepts(target, proposedValue));
    }

    [Fact]
    public async Task An_incompatible_assignment_from_the_interpreter_is_dropped_and_logged_without_exposing_the_operand()
    {
        const string RejectedOperand = "not-a-number-operand";
        var form = FakeForms.Typed();
        var target = TypedField(FieldType.Number).Name;
        var date = TypedField(FieldType.Date).Name;
        var interpreter = new StubAssignmentsInterpreter(new Dictionary<string, object?>
        {
            [target] = RejectedOperand,
            [date] = new DateTime(2024, 2, 29),
        });
        await using var host = await StartAsync(interpreter, new FakeDataStore(form));

        using var response = await PostFieldEventAsync(host, Body(Quote(FieldAfter), Quote(target), "{}"));

        var root = await ReadJsonAsync(response);
        var assignment = Assert.Single(root.GetProperty("assigned").EnumerateObject());
        Assert.Equal(date, assignment.Name);
        Assert.Equal("2024-02-29", assignment.Value.GetString());
        AssertAssignmentRejection(root, host.Logs, form.Definition.Name, target, null, RejectedOperand);
    }

    internal static void AssertAssignmentRejection(
        JsonElement root, LogCapture logs, string formName, string target, int? expectedLine, string rejectedOperand)
    {
        var diagnostic = Assert.Single(root.GetProperty("diagnostics").EnumerateArray());
        var line = diagnostic.GetProperty("line");
        var message = $"The value assigned to {target} could not be converted to its field type.";
        Assert.Equal("error", diagnostic.GetProperty("severity").GetString());
        Assert.Equal(formName, diagnostic.GetProperty("form").GetString());
        Assert.Equal(expectedLine, line.ValueKind == JsonValueKind.Null ? null : line.GetInt32());
        Assert.Equal("ASSIGN", diagnostic.GetProperty("command").GetString());
        Assert.Equal(message, diagnostic.GetProperty("message").GetString());

        var log = Assert.Single(logs.CheckCodeEntries);
        Assert.Equal(LogLevel.Error, log.Level);
        Assert.Equal("error", log.State["Severity"]);
        Assert.Equal(formName, log.State["Form"]);
        Assert.Equal(expectedLine is null ? null : line.GetRawText(), log.State["Line"]);
        Assert.Equal("ASSIGN", log.State["Command"]);
        Assert.Equal(message, log.State["DiagnosticMessage"]);
        Assert.DoesNotContain(rejectedOperand, root.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(rejectedOperand, logs.AllText(), StringComparison.Ordinal);
    }

    private sealed class StubAssignmentsInterpreter(
        IReadOnlyDictionary<string, object?> assignments,
        IReadOnlyList<Diagnostic>? diagnostics = null) : CheckCodeInterpreter
    {
        public override FieldEventResponse Run(
            string formName,
            string? program,
            string eventName,
            string fieldName,
            IReadOnlyDictionary<string, object?> values) => FieldEventResponse.Empty with
            {
                Assigned = assignments,
                Diagnostics = diagnostics ?? [],
            };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Oversized_programs_return_one_redacted_warning_and_no_effects(bool blank)
    {
        const string ProgramMarker = "private-program-marker";
        const string Message = "Check code is longer than 262144 UTF-16 code units; it was not analysed or run.";
        var field = TypedField(FieldType.Text).Name;
        var prefix = blank ? string.Empty : $"Field {field} After ENABLE {field} End-After End-Field\n// {ProgramMarker}";
        var form = FakeForms.Typed().WithProgram(prefix.PadRight(CheckCodeLimits.MaxProgramLength + 5));
        await using var host = await StartAsync(store: new FakeDataStore(form));

        using var definition = await ContractHttp.SendAsync(host.Client, HttpMethod.Get, FormPath(form));
        var definitionJson = await ReadJsonAsync(definition);
        AssertBudgetWarning(Assert.Single(definitionJson.GetProperty("unsupportedCheckCode").EnumerateArray()), form.Definition.Name, Message);
        AssertBudgetLog(Assert.Single(host.Logs.CheckCodeEntries), form.Definition.Name, Message);
        Assert.DoesNotContain(ProgramMarker, definitionJson.GetRawText(), StringComparison.Ordinal);

        using var fieldEvent = await PostFieldEventAsync(host, Body(Quote(FieldAfter), Quote(field), "{}"));
        var eventJson = await ReadJsonAsync(fieldEvent);
        AssertBudgetWarning(Assert.Single(eventJson.GetProperty("diagnostics").EnumerateArray()), form.Definition.Name, Message);
        AssertNoFieldEventEffects(eventJson);
        Assert.Equal(2, host.Logs.CheckCodeEntries.Count);
        AssertBudgetLog(host.Logs.CheckCodeEntries[^1], form.Definition.Name, Message);
        Assert.DoesNotContain(ProgramMarker, eventJson.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(ProgramMarker, host.Logs.AllText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Definition_at_the_findings_limit_returns_and_logs_every_diagnostic()
    {
        const int Findings = CheckCodeLimits.MaxDiagnostics - 1;
        var label = TypedField(FieldType.Label).Name;
        var form = FakeForms.Typed().WithProgram($"Field {label}\nAfter\n"
            + string.Concat(Enumerable.Repeat("HIDE X\n", Findings))
            + "End-After\nEnd-Field");
        await using var host = await StartAsync(store: new FakeDataStore(form));

        using var definition = await ContractHttp.SendAsync(host.Client, HttpMethod.Get, FormPath(form));
        var root = await ReadJsonAsync(definition);
        var expected = Enumerable.Range(3, Findings)
            .Select(line => HideWarning(form.Definition.Name, line))
            .Append(new Diagnostic(DiagnosticSeverity.Warning, form.Definition.Name, 2, "After",
                $"{label} (label) is not supported; its After block is not run."))
            .ToArray();
        AssertDiagnosticsAndLogs(expected, root.GetProperty("unsupportedCheckCode"), host.Logs.CheckCodeEntries);
    }

    [Fact]
    public async Task Field_event_returns_and_logs_all_interpreter_diagnostics_and_conversion_errors()
    {
        var form = FakeForms.Typed();
        var target = TypedField(FieldType.Number).Name;
        var warnings = Enumerable.Range(3, CheckCodeLimits.MaxDiagnostics + 1)
            .Select(line => HideWarning(form.Definition.Name, line))
            .ToArray();
        var interpreter = new StubAssignmentsInterpreter(
            new Dictionary<string, object?> { [target] = "not a number" }, warnings);
        await using var host = await StartAsync(interpreter, new FakeDataStore(form));

        using var fieldEvent = await PostFieldEventAsync(host, Body(Quote(FieldAfter), Quote(target), "{}"));
        var root = await ReadJsonAsync(fieldEvent);
        Diagnostic[] expected = [.. warnings, new Diagnostic(DiagnosticSeverity.Error, form.Definition.Name, null,
            "ASSIGN", $"The value assigned to {target} could not be converted to its field type.")];
        AssertDiagnosticsAndLogs(expected, root.GetProperty("diagnostics"), host.Logs.CheckCodeEntries);
        AssertNoFieldEventEffects(root);
    }

    [Fact]
    public async Task Too_many_findings_and_sections_return_one_redacted_warning_per_endpoint()
    {
        const string ProgramMarker = "private-findings-marker";
        const string Message =
            "Check code has more than 4096 findings and event sections; they are not listed and it is not run.";
        var field = TypedField(FieldType.Text).Name;
        var label = TypedField(FieldType.Label).Name;
        var form = FakeForms.Typed().WithProgram($"Field {field}\nAfter\n"
            + string.Concat(Enumerable.Repeat("HIDE X\n", CheckCodeLimits.MaxDiagnostics - 1))
            + $"ENABLE {field}\nDIALOG \"{ProgramMarker}\"\nEnd-After\nEnd-Field\n"
            + $"Field {label} After End-After End-Field");
        await using var host = await StartAsync(store: new FakeDataStore(form));

        using var definition = await ContractHttp.SendAsync(host.Client, HttpMethod.Get, FormPath(form));
        var definitionJson = await ReadJsonAsync(definition);
        AssertBudgetWarning(Assert.Single(definitionJson.GetProperty("unsupportedCheckCode").EnumerateArray()),
            form.Definition.Name, Message);
        AssertBudgetLog(Assert.Single(host.Logs.CheckCodeEntries), form.Definition.Name, Message);
        Assert.DoesNotContain(ProgramMarker, definitionJson.GetRawText(), StringComparison.Ordinal);

        using var fieldEvent = await PostFieldEventAsync(host, Body(Quote(FieldAfter), Quote(field), "{}"));
        var eventJson = await ReadJsonAsync(fieldEvent);
        AssertBudgetWarning(Assert.Single(eventJson.GetProperty("diagnostics").EnumerateArray()), form.Definition.Name, Message);
        AssertNoFieldEventEffects(eventJson);
        Assert.Equal(2, host.Logs.CheckCodeEntries.Count);
        AssertBudgetLog(host.Logs.CheckCodeEntries[^1], form.Definition.Name, Message);
        Assert.DoesNotContain(ProgramMarker, eventJson.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(ProgramMarker, host.Logs.AllText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Field_event_over_the_work_limit_returns_a_redacted_error_and_keeps_earlier_effects()
    {
        const string ValueMarker = "private-operand-marker";
        const string Message =
            "The field event exceeds the check-code evaluation work limit; its remaining statements were skipped.";
        var field = TypedField(FieldType.Multiline).Name;
        var program = $"Field {field}\nAfter\nENABLE {field}\n"
            + string.Concat(Enumerable.Repeat($"IF {field} = \"short\" THEN ENABLE {field} END-IF\n", 20))
            + $"DISABLE {field}\nEnd-After\nEnd-Field";
        var form = FakeForms.Typed().WithProgram(program);
        var text = string.Concat(Enumerable.Repeat(ValueMarker, 900_000 / ValueMarker.Length));
        var body = Body(Quote(FieldAfter), Quote(field), $"{{{Quote(field)}:{Quote(text)}}}");
        Assert.True(body.Length < 1_048_576); // The body is ASCII, so its length is its UTF-8 byte count.
        await using var host = await StartAsync(store: new FakeDataStore(form));

        using var fieldEvent = await PostFieldEventAsync(host, body);
        var root = await ReadJsonAsync(fieldEvent);
        Assert.Equal(field, Assert.Single(root.GetProperty("enabled").EnumerateArray()).GetString());
        Assert.Empty(root.GetProperty("disabled").EnumerateArray());
        Assert.Empty(root.GetProperty("cleared").EnumerateArray());
        Assert.Empty(root.GetProperty("assigned").EnumerateObject());
        Assert.Empty(root.GetProperty("dialogs").EnumerateArray());
        AssertDiagnosticsAndLogs([new Diagnostic(DiagnosticSeverity.Error, form.Definition.Name, null, "CHECKCODE", Message)],
            root.GetProperty("diagnostics"), host.Logs.CheckCodeEntries);
        Assert.DoesNotContain(ValueMarker, root.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(ValueMarker, host.Logs.AllText(), StringComparison.Ordinal);
    }

    private static Diagnostic HideWarning(string form, int line) =>
        new(DiagnosticSeverity.Warning, form, line, "HIDE", "Command HIDE is not supported and was skipped.");

    private static void AssertDiagnosticsAndLogs(
        IReadOnlyList<Diagnostic> expected, JsonElement diagnostics, IReadOnlyList<CapturedLog> logs)
    {
        Assert.Equal(expected.Count, diagnostics.GetArrayLength());
        Assert.Equal(expected.Count, logs.Count);
        for (int i = 0; i < expected.Count; i++)
        {
            var item = expected[i];
            var diagnostic = diagnostics[i];
            var log = logs[i];
            var severity = item.Severity.ToString().ToLowerInvariant();
            Assert.Equal(severity, diagnostic.GetProperty("severity").GetString());
            Assert.Equal(item.Form, diagnostic.GetProperty("form").GetString());
            Assert.Equal(item.Line, diagnostic.GetProperty("line").Deserialize<int?>());
            Assert.Equal(item.Command, diagnostic.GetProperty("command").GetString());
            Assert.Equal(item.Message, diagnostic.GetProperty("message").GetString());
            Assert.Equal(item.Severity == DiagnosticSeverity.Error ? LogLevel.Error : LogLevel.Warning, log.Level);
            Assert.Equal(severity, log.State["Severity"]);
            Assert.Equal(item.Form, log.State["Form"]);
            Assert.Equal(item.Line?.ToString(System.Globalization.CultureInfo.InvariantCulture), log.State["Line"]);
            Assert.Equal(item.Command, log.State["Command"]);
            Assert.Equal(item.Message, log.State["DiagnosticMessage"]);
        }
    }

    private static void AssertNoFieldEventEffects(JsonElement root)
    {
        foreach (string member in EmptyArrayMembers.Where(member => member != "diagnostics"))
        {
            Assert.Empty(root.GetProperty(member).EnumerateArray());
        }

        Assert.Empty(root.GetProperty("assigned").EnumerateObject());
    }

    private static void AssertBudgetWarning(JsonElement diagnostic, string form, string message)
    {
        Assert.Equal("warning", diagnostic.GetProperty("severity").GetString());
        Assert.Equal(form, diagnostic.GetProperty("form").GetString());
        Assert.Equal(JsonValueKind.Null, diagnostic.GetProperty("line").ValueKind);
        Assert.Equal("CHECKCODE", diagnostic.GetProperty("command").GetString());
        Assert.Equal(message, diagnostic.GetProperty("message").GetString());
    }

    private static void AssertBudgetLog(CapturedLog log, string form, string message)
    {
        Assert.Equal(LogLevel.Warning, log.Level);
        Assert.Equal("warning", log.State["Severity"]);
        Assert.Equal(form, log.State["Form"]);
        Assert.Null(log.State["Line"]);
        Assert.Equal("CHECKCODE", log.State["Command"]);
        Assert.Equal(message, log.State["DiagnosticMessage"]);
    }

    public static TheoryData<bool, bool> FailingAnalysisCases() => new()
    {
        { true, false },
        { false, true },
    };

    [Theory]
    [MemberData(nameof(FailingAnalysisCases))]
    public async Task A_throwing_analysis_still_returns_the_definition_with_one_warning(bool throwOnAnalyze, bool throwOnListBlocks)
    {
        var form = TypedWithProgram();
        var interpreter = new ThrowingInterpreter { ThrowOnAnalyze = throwOnAnalyze, ThrowOnListBlocks = throwOnListBlocks };
        await using var host = await StartAsync(interpreter, new FakeDataStore(form));

        using var response = await ContractHttp.SendAsync(host.Client, HttpMethod.Get, FormPath(form));

        var root = await ReadJsonAsync(response);
        var diagnostic = Assert.Single(root.GetProperty("unsupportedCheckCode").EnumerateArray());
        Assert.Equal("warning", diagnostic.GetProperty("severity").GetString());
        Assert.Equal(form.Definition.Name, diagnostic.GetProperty("form").GetString());
        Assert.Equal(JsonValueKind.Null, diagnostic.GetProperty("line").ValueKind);
        Assert.Equal(FormService.AnalysisFailedCommand, diagnostic.GetProperty("command").GetString());
        Assert.Equal(AnalysisFailedMessage, diagnostic.GetProperty("message").GetString());
        AssertDefinitionStructure(root, form.Definition);

        // The failure is logged by its type only; its message reaches neither a log entry nor the response.
        Assert.DoesNotContain(ThrowingInterpreter.FailureMessage, host.Logs.AllText(), StringComparison.Ordinal);
        Assert.DoesNotContain(ThrowingInterpreter.FailureMessage, root.GetRawText(), StringComparison.Ordinal);
        Assert.Contains(
            host.Logs.CheckCodeEntries,
            entry => entry.Message.Contains(typeof(InvalidOperationException).FullName!, StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_analysis_that_succeeds_adds_no_fallback_warning()
    {
        var form = TypedWithProgram();
        await using var host = await StartAsync(store: new FakeDataStore(form));

        using var response = await ContractHttp.SendAsync(host.Client, HttpMethod.Get, FormPath(form));

        var root = await ReadJsonAsync(response);
        var diagnostics = root.GetProperty("unsupportedCheckCode");
        Assert.Equal(JsonValueKind.Array, diagnostics.ValueKind);
        Assert.DoesNotContain(
            diagnostics.EnumerateArray(),
            diagnostic => diagnostic.GetProperty("message").GetString() == AnalysisFailedMessage);
        AssertDefinitionStructure(root, form.Definition);
    }

    private static Task<ApiHost> StartAsync(CheckCodeInterpreter? interpreter = null, FakeDataStore? store = null) =>
        ApiHost.StartAsync(new ApiHostOptions
        {
            DataStore = store ?? new FakeDataStore(FakeForms.Typed()),
            Interpreter = interpreter,
        });

    private static Task<HttpResponseMessage> PostFieldEventAsync(
        ApiHost host, string body, int viewId = FakeForms.TypedViewId) =>
        ContractHttp.SendAsync(
            host.Client,
            HttpMethod.Post,
            $"/api/forms/{viewId}/checkcode/field-event",
            ContractHttp.Json(body));

    private static string FormPath(FakeForm form) => $"/api/forms/{form.Definition.ViewId}";

    // The request body from raw JSON tokens; a null token leaves its member out.
    private static string Body(string? eventToken, string? fieldNameToken, string? valuesToken)
    {
        var members = new List<string>(3);
        if (eventToken is not null)
        {
            members.Add($"\"event\":{eventToken}");
        }

        if (fieldNameToken is not null)
        {
            members.Add($"\"fieldName\":{fieldNameToken}");
        }

        if (valuesToken is not null)
        {
            members.Add($"\"values\":{valuesToken}");
        }

        return "{" + string.Join(',', members) + "}";
    }

    private static string Quote(string text) => JsonSerializer.Serialize(text);

    // A casing of the name that differs from it, upper case unless the name is upper case already.
    private static string OtherCasing(string name)
    {
        var upper = name.ToUpperInvariant();
        var other = upper != name ? upper : name.ToLowerInvariant();
        Assert.NotEqual(name, other);
        return other;
    }

    // The first field of the type in page position, then tab index, order of the typed form's definition.
    internal static FieldDef TypedField(FieldType type) =>
        OrderedFields(FakeForms.Typed().Definition).FirstOrDefault(field => field.FieldType == type)
        ?? throw new InvalidOperationException($"The typed form has no {type} field.");

    internal static List<FieldDef> TypedDataFields() =>
        OrderedFields(FakeForms.Typed().Definition).Where(field => DataTypes.Contains(field.FieldType)).ToList();

    private static IEnumerable<FieldDef> OrderedFields(FormDefinition definition) =>
        definition.Pages
            .OrderBy(page => page.Position)
            .SelectMany(page => page.Fields.OrderBy(field => field.TabIndex));

    // The typed form with a short, valid program, so the form service reaches the interpreter with real text.
    private static FakeForm TypedWithProgram()
    {
        var program = string.Join(
            '\n',
            $"FIELD {TypedField(FieldType.Text).Name}",
            "  AFTER",
            $"    ENABLE {TypedField(FieldType.Multiline).Name}",
            "  END-AFTER",
            "END-FIELD");
        return FakeForms.Typed().WithProgram(program);
    }

    // One JSON value per data type that the type does not accept.
    private static JsonNode? MistypedValue(FieldType type) => type switch
    {
        FieldType.Text => 5,
        FieldType.Multiline => true,
        FieldType.Number => "abc",
        FieldType.Date => 5,
        FieldType.Checkbox => "yes",
        FieldType.Option => 1.5,
        FieldType.LegalValues => 7,
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Only a data type has a mistyped value."),
    };

    // One JSON value per data field that its type accepts.
    private static JsonNode? ValidValue(FieldDef field) => field.FieldType switch
    {
        FieldType.Text => "abc",
        FieldType.Multiline => "Several words",
        FieldType.Number => 42,
        FieldType.Date => "2024-02-29",
        FieldType.Checkbox => true,
        FieldType.Option => JsonSerializer.SerializeToNode(FirstOption(field).Value),
        FieldType.LegalValues => FirstOption(field).Label,
        _ => throw new ArgumentOutOfRangeException(nameof(field), field.FieldType, "Only a data field has a value."),
    };

    private static FieldOption FirstOption(FieldDef field) =>
        field.Options is [var first, ..]
            ? first
            : throw new InvalidOperationException($"The field {field.Name} has no option.");

    // The type messages, written out as the contract fixes them and prefixed with the stored name.
    internal static string TypeMessage(FieldDef field)
    {
        var prompt = field.Prompt ?? field.Name;
        return field.FieldType switch
        {
            FieldType.Number or FieldType.Option => $"{field.Name}: Please enter a valid number.",
            FieldType.Date => $"{field.Name}: Please enter a valid date.",
            FieldType.Checkbox => $"{field.Name}: {prompt} must be true or false.",
            FieldType.Text or FieldType.Multiline or FieldType.LegalValues => $"{field.Name}: {prompt} must be text.",
            _ => throw new ArgumentOutOfRangeException(nameof(field), field.FieldType, "Only a data field has a type message."),
        };
    }

    private static object? ValueOf(RunCall call, string storedName) =>
        call.Values.Single(entry => string.Equals(entry.Key, storedName, StringComparison.Ordinal)).Value;

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(
            response.StatusCode == HttpStatusCode.OK,
            $"Expected status 200 but got {(int)response.StatusCode}. Body: {body}");
        Assert.Equal(ContractHttp.JsonMediaType, response.Content.Headers.ContentType?.MediaType);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.Clone();
    }

    // The definition's pages, their fields and the grid columns, whatever the diagnostics hold.
    private static void AssertDefinitionStructure(JsonElement root, FormDefinition definition)
    {
        Assert.Equal(definition.ViewId, root.GetProperty("viewId").GetInt32());
        Assert.Equal(definition.Name, root.GetProperty("name").GetString());

        var pages = root.GetProperty("pages").EnumerateArray().ToArray();
        Assert.Equal(definition.Pages.Count, pages.Length);
        for (var i = 0; i < pages.Length; i++)
        {
            Assert.Equal(definition.Pages[i].PageId, pages[i].GetProperty("pageId").GetInt32());
            Assert.Equal(
                definition.Pages[i].Fields.Select(field => field.Name),
                pages[i].GetProperty("fields").EnumerateArray().Select(field => field.GetProperty("name").GetString()));
        }

        Assert.Equal(
            definition.GridColumns,
            root.GetProperty("gridColumns").EnumerateArray().Select(column => column.GetString()));
    }
}
