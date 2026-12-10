using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using EpiInfo.Api.Tests.Contract;
using EpiInfo.Api.Tests.Infrastructure;
using EpiInfo.Domain.Contracts;
using Xunit;
using Xunit.Sdk;

namespace EpiInfo.Api.Tests.Scenarios;

/// <summary>
/// SC-9, P1 half: the in-scope field-event scenarios of <c>testdata/scenarios/check_code_scenarios.json</c>, each
/// sent to <c>POST /api/forms/{viewId}/checkcode/field-event</c> of the real API over the seeded
/// <c>EpiRehearsal</c> database, and the <c>unsupportedCheckCode</c> listing of both seeded forms.
/// </summary>
/// <remarks>
/// <para>
/// Scenario data comes from <see cref="ScenarioCatalog"/> at run time and every program from
/// <c>metaViews.CheckCode</c>, which the API reads itself; this class holds only the rules that turn a scenario's
/// <c>given</c> into a request and its <c>expect</c> into assertions. Scenarios flagged <c>legacyDefect</c> go
/// through the same rules, because they assert the legacy behaviour exactly as written.
/// </para>
/// <para>
/// Three scenarios flagged <c>legacyDefect</c> deliberately preserve counterintuitive legacy behaviour for parity.
/// <c>testdata/README.md</c> finding 1: CaseReport's <c>LY-02</c> (<c>Sex.After</c>) and <c>LY-03</c>
/// (<c>LastName.Before</c>) both send <c>Sex = "2"</c> (Female), with <c>Pregnant</c> "1" and "2", respectively.
/// Both disable and clear <c>Pregnant</c> to null: the seeded rule enables it only for <c>Sex = "1"</c> (Male).
/// Finding 2: FoodHistory <c>EC-AGE-03</c> (<c>DOB.After</c>) expects <c>Age</c> 11 from <c>DOB</c> 2000-02-29 to
/// <c>DateofInterview</c> 2011-02-28. Legacy <c>YEARS</c> converts elapsed ticks to a year count from year 1 using
/// <c>new DateTime((later - earlier).Ticks).Year - 1</c>. Counting birthdays would give 10 instead.
/// See <c>docs/parity-notes.md</c>; do not "correct" the fixture or these assertions.
/// </para>
/// <para>
/// The class writes nothing: field events only read, and its one direct SQL read is the FoodHistory program.
/// </para>
/// </remarks>
[Collection(IntegrationCollection.Name)]
[Trait("Category", "Integration")]
public sealed class CheckCodeScenarioTests : IAsyncLifetime
{
    private const string KnownGapSkipReason = "Known P1 gap; see docs/parity-notes.md Gaps";

    // The expect key that names the dialog rather than a field.
    private const string DialogKey = "dialog";

    private const string EnabledMember = "enabled";
    private const string ValueMember = "value";
    private const string FieldClickEvent = "FieldClick";
    private const string CheckboxType = "checkbox";
    private const string UnsupportedFieldType = "unsupported";

    private const string CaseReportForm = "CaseReport";
    private const string FoodHistoryForm = "FoodHistory";
    private const string CommandButtonField = "GetCoordinates";
    private const string GeocodeCommand = "GEOCODE";
    private const string ClickCommand = "Click";

    // Bounds each test: a handful of API calls and at most one direct read.
    private static readonly TimeSpan CallTimeout = TimeSpan.FromMinutes(2);

    private static readonly JsonElement JsonNull = JsonSerializer.SerializeToElement<object?>(null);

    private readonly IntegrationFixture fixture;
    private readonly CancellationTokenSource timeout = new(CallTimeout);
    private ApiHost? host;

    public CheckCodeScenarioTests(IntegrationFixture fixture)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        this.fixture = fixture;
    }

    /// <summary>The ids of the field-event scenarios expected to pass: every one that is not a known gap, in file order.</summary>
    public static TheoryData<string> InScope => ScenarioCatalog.FieldEventIds;

    /// <summary>Display labels for skipped rows, with both IDs in the theory's single argument.</summary>
    public static TheoryData<string> KnownGaps
    {
        get
        {
            var rows = new TheoryData<string>();
            foreach (var (scenarioId, gapId) in ScenarioCatalog.KnownGapIds)
            {
                rows.Add($"{scenarioId} ({gapId})");
            }

            return rows;
        }
    }

    private ApiHost Host => host ?? throw new InvalidOperationException("The API host has not been started");

    /// <summary>Starts the API on the integration database, with the real interpreter.</summary>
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
    /// One field-event scenario: the event is raised on its field with every data field of the form as
    /// <c>values</c>, and each <c>expect</c> member holds for the response.
    /// </summary>
    /// <param name="scenarioId">The scenario id, compared ordinally. Known-gap labels are never executed.</param>
    [Theory]
    [MemberData(nameof(InScope))]
    // MemberData bindings are static. This source stays bound beside InScope even when it yields no rows.
    [MemberData(nameof(KnownGaps), Skip = KnownGapSkipReason)]
    public async Task FieldEventScenario(string scenarioId)
    {
        Assert.False(ScenarioCatalog.KnownGaps.ContainsKey(scenarioId), $"Known gap {scenarioId} must be skipped");
        var scenario = ScenarioCatalog.Get(scenarioId);
        var label = $"Scenario {scenario.Id} ({scenario.Form} {scenario.Event}{(scenario.LegacyDefect ? ", legacy defect" : "")})";
        Assert.True(
            scenario.InScope && scenario.Kind == ScenarioKind.FieldEvent,
            $"{label}: not an in-scope field-event scenario (kind {scenario.Kind}, inScope {scenario.InScope})");
        Assert.True(scenario.Forms.Count == 1, $"{label}: a field event runs on one form, but the scenario names [{string.Join(", ", scenario.Forms)}]");

        var form = scenario.Forms[0];
        var fieldName = scenario.FieldName ?? throw new XunitException($"{label}: the event names no field");
        var eventName = scenario.EventName ?? throw new XunitException($"{label}: the event names no API event");

        var ct = timeout.Token;
        var client = Host.Client;
        var viewId = await ScenarioApi.ViewIdAsync(client, form, ct);
        Assert.True(
            fixture.ViewIds.TryGetValue(form, out var storedViewId) && storedViewId == viewId,
            $"{label}: GET /api/forms gives {form} the viewId {viewId}, which metaViews does not hold for it");

        var definition = await ScenarioApi.GetDefinitionAsync(client, viewId, ct);
        var fields = ScenarioApi.Fields(definition);
        var dataFields = fields.Where(field => field.IsData).ToList();
        var knownFields = fields.Select(field => field.Name).ToHashSet(StringComparer.Ordinal);
        string Explain(string detail) => $"{label}: {detail}";
        var eventField = ResolveField(fields, fieldName, Explain, "The event field", "field of the definition");
        Assert.True(eventField.IsData, $"{label}: the event field {fieldName} does not support field events");

        // Every given key must be one data field, so the fixture is never silently narrowed to the fields that exist.
        var given = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (key, value) in scenario.Given)
        {
            var field = ResolveField(dataFields, key, Explain, "The given key", "data field of the definition");
            Assert.True(given.TryAdd(field.Name, value), $"{label}: given names {field.Name} more than once ignoring case");
        }

        // The whole current record: each data field in definition order and stored casing, holding its given JSON
        // value with its type, or null when the scenario gives none.
        var sent = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var field in dataFields)
        {
            Assert.True(sent.TryAdd(field.Name, given.TryGetValue(field.Name, out var value) ? value : JsonNull),
                $"{label}: data field {sent.Count + 1} repeats a name in the definition");
        }

        // WinForms toggles a checkbox before it raises Click. The post-click value changes what is sent, not
        // whether the scenario supplied the field in given.
        var toggled = string.Equals(eventName, FieldClickEvent, StringComparison.Ordinal)
            && string.Equals(eventField.FieldType, CheckboxType, StringComparison.Ordinal);
        if (toggled)
        {
            var clicked = sent[eventField.Name];
            var afterClick = clicked.ValueKind switch
            {
                JsonValueKind.True => false,
                JsonValueKind.False or JsonValueKind.Null => true,
                _ => throw new XunitException(
                    $"{label}: the clicked checkbox {eventField.Name} is given {ScenarioApi.Describe(clicked)}, not a boolean or null"),
            };
            sent[eventField.Name] = JsonSerializer.SerializeToElement(afterClick);
        }

        var values = new JsonObject();
        foreach (var (name, value) in sent)
        {
            values[name] = JsonNode.Parse(value.GetRawText());
        }

        var body = new JsonObject { ["event"] = eventName, ["fieldName"] = fieldName, ["values"] = values };

        JsonElement response;
        using (var content = ScenarioApi.JsonBody(body))
        using (var message = await client.PostAsync(FormattableString.Invariant($"/api/forms/{viewId}/checkcode/field-event"), content, ct))
        {
            try
            {
                response = await ScenarioApi.ReadJsonAsync(message, HttpStatusCode.OK, ScenarioApi.JsonMediaType, ct);
            }
            catch (XunitException e)
            {
                throw new XunitException($"{label}: {e.Message}");
            }
        }

        var exchange = new Exchange(label);
        var effects = Effects.Read(response, exchange, knownFields);

        foreach (var (key, expected) in scenario.Expect)
        {
            if (string.Equals(key, DialogKey, StringComparison.Ordinal))
            {
                AssertDialog(expected, effects, exchange);
                continue;
            }

            var field = ResolveField(dataFields, key, exchange.Explain, "The expect key", "data field of the definition");
            var outcome = FieldOutcome.FromRequest(key, field.Name, eventField.Name, given, sent);
            AssertFieldExpectation(expected, outcome, effects, exchange);
        }
    }

    /// <summary>
    /// The check code the API reports and never runs: none for CaseReport, whose program uses only the supported
    /// subset, and for FoodHistory exactly the skipped <c>GEOCODE</c> and the <c>Click</c> block of the command button
    /// <c>GetCoordinates</c>, at the lines of the program as stored.
    /// </summary>
    [Fact]
    public async Task UnsupportedCheckCodeIsListedForBothForms()
    {
        var ct = timeout.Token;
        var client = Host.Client;

        var caseReport = await ScenarioApi.GetDefinitionAsync(client, await ScenarioApi.ViewIdAsync(client, CaseReportForm, ct), ct);
        var caseReportDiagnostics = ReadDiagnostics(caseReport, CaseReportForm);
        Assert.True(
            caseReportDiagnostics.Count == 0,
            $"{CaseReportForm} lists unsupported check code {ListedDiagnostics(caseReport)}; expected none");

        var foodHistoryId = await ScenarioApi.ViewIdAsync(client, FoodHistoryForm, ct);
        var foodHistory = await ScenarioApi.GetDefinitionAsync(client, foodHistoryId, ct);

        string program;
        await using (var connection = await fixture.Database.OpenAsync(ct))
        {
            program = await ScenarioApi.ReadProgramAsync(connection, foodHistoryId, ct)
                ?? throw new XunitException($"metaViews.CheckCode holds no program for {FoodHistoryForm}");
        }

        // Every line number comes from the stored program, so a reformatted seed moves the expectation with it.
        var geocodeLine = ScenarioApi.LineOf(program, line => line.Contains(GeocodeCommand, StringComparison.OrdinalIgnoreCase));
        var blockStart = ScenarioApi.LineOf(program, IsCommandButtonFieldLine);

        // LineOf tests the lines in order from the first, so the counter is the 1-based number of the line tested.
        var tested = 0;
        var blockEnd = ScenarioApi.LineOf(program, line => ++tested > blockStart && IsEndFieldLine(line));

        var button = ResolveField(
            ScenarioApi.Fields(foodHistory),
            CommandButtonField,
            detail => $"{FoodHistoryForm}: {detail}",
            "The command button",
            "field of the definition");
        Assert.True(
            string.Equals(button.FieldType, UnsupportedFieldType, StringComparison.Ordinal),
            $"{FoodHistoryForm} field {CommandButtonField} must have fieldType {UnsupportedFieldType}");
        var buttonType = button.UnsupportedType
            ?? throw new XunitException($"{FoodHistoryForm} field {CommandButtonField} is unsupported but names no unsupportedType");

        var listed = ListedDiagnostics(foodHistory);
        var diagnostics = ReadDiagnostics(foodHistory, FoodHistoryForm);
        Assert.True(diagnostics.Count == 2, $"{FoodHistoryForm} lists {diagnostics.Count} unsupported check-code entries, expected 2: {listed}");

        var infos = diagnostics.Where(entry => entry.Severity == "info").ToList();
        var warnings = diagnostics.Where(entry => entry.Severity == "warning").ToList();
        Assert.True(infos.Count == 1 && warnings.Count == 1, $"{FoodHistoryForm} should list one info and one warning: {listed}");

        var info = infos[0];
        Assert.True(
            info.Form == FoodHistoryForm && info.Command == GeocodeCommand && info.Line == geocodeLine,
            $"{FoodHistoryForm}: the info entry should be form {FoodHistoryForm}, command {GeocodeCommand}, line {geocodeLine}: {listed}");

        var warning = warnings[0];
        Assert.True(
            warning.Form == FoodHistoryForm && warning.Command == ClickCommand,
            $"{FoodHistoryForm}: the warning entry should be form {FoodHistoryForm}, command {ClickCommand}: {listed}");
        Assert.True(
            warning.Line is { } line && line >= blockStart && line <= blockEnd,
            $"{FoodHistoryForm}: the warning entry should lie within the {CommandButtonField} block, lines {blockStart} to {blockEnd}: {listed}");
        Assert.True(
            warning.Message.Contains(CommandButtonField, StringComparison.Ordinal)
                && warning.Message.Contains(buttonType, StringComparison.Ordinal),
            $"{FoodHistoryForm}: the warning message should name {CommandButtonField} and its declared type: {listed}");
    }

    // dialog: "text" is exactly one dialog with that message; dialog: null is no dialog at all.
    private static void AssertDialog(JsonElement expected, Effects effects, Exchange exchange)
    {
        var messages = effects.Dialogs.Select(dialog => dialog.Message).ToList();
        switch (expected.ValueKind)
        {
            case JsonValueKind.String:
                var text = expected.GetString();
                Assert.True(
                    messages.Count == 1 && string.Equals(messages[0], text, StringComparison.Ordinal),
                    exchange.Explain($"expected exactly one dialog with the message {ScenarioApi.Describe(expected)}, got {messages.Count}"));
                break;
            case JsonValueKind.Null:
                Assert.True(messages.Count == 0, exchange.Explain($"expected no dialog, got {messages.Count}"));
                break;
            default:
                throw new XunitException(exchange.Explain(
                    $"expect.{DialogKey} is {ScenarioApi.Describe(expected)}; only a string or null is recognised"));
        }
    }

    // A field expectation is either an object of the members enabled and value, or a scalar for the field's value.
    private static void AssertFieldExpectation(JsonElement expected, FieldOutcome field, Effects effects, Exchange exchange)
    {
        switch (expected.ValueKind)
        {
            case JsonValueKind.Object:
                var asserted = 0;
                foreach (var member in expected.EnumerateObject())
                {
                    asserted++;
                    switch (member.Name)
                    {
                        case EnabledMember:
                            AssertEnabledState(member.Value, field, effects, exchange);
                            break;
                        case ValueMember when member.Value.ValueKind == JsonValueKind.Null:
                            Assert.True(
                                effects.Cleared.Contains(field.StoredName, StringComparer.Ordinal)
                                    || (effects.Assigned.TryGetValue(field.StoredName, out var assigned)
                                        && assigned.ValueKind == JsonValueKind.Null),
                                exchange.Explain($"{field.StoredName} should be emptied: in cleared, or assigned null"));
                            break;
                        case ValueMember:
                            AssertScalar(member.Value, field, effects, exchange);
                            break;
                        default:
                            throw new XunitException(exchange.Explain(
                                $"expect.{field.Key}.{member.Name} is not a recognised expectation; only {EnabledMember} and {ValueMember} are"));
                    }
                }

                Assert.True(asserted > 0, exchange.Explain($"expect.{field.Key} is an empty object, which asserts nothing"));
                break;
            case JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null:
                AssertScalar(expected, field, effects, exchange);
                break;
            default:
                throw new XunitException(exchange.Explain(
                    $"expect.{field.Key} is {ScenarioApi.Describe(expected)}; only an object or a scalar is recognised"));
        }
    }

    // enabled: true puts the field in enabled and not in disabled; false the reverse. Names compare ordinally, so a
    // match also proves the response uses the stored casing.
    private static void AssertEnabledState(JsonElement expected, FieldOutcome field, Effects effects, Exchange exchange)
    {
        var enabled = expected.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new XunitException(exchange.Explain(
                $"expect.{field.Key}.{EnabledMember} is {ScenarioApi.Describe(expected)}; only a boolean is recognised")),
        };

        var inEnabled = effects.Enabled.Contains(field.StoredName, StringComparer.Ordinal);
        var inDisabled = effects.Disabled.Contains(field.StoredName, StringComparer.Ordinal);
        Assert.True(
            enabled ? inEnabled && !inDisabled : inDisabled && !inEnabled,
            exchange.Explain(enabled
                ? $"{field.StoredName} should be in enabled and not in disabled"
                : $"{field.StoredName} should be in disabled and not in enabled"));
    }

    private static void AssertScalar(JsonElement expected, FieldOutcome field, Effects effects, Exchange exchange)
    {
        var mismatch = ScalarMismatch(expected, field, effects.Assigned, effects.Cleared);
        if (mismatch is not null)
        {
            throw new XunitException(exchange.Explain(mismatch));
        }
    }

    // Compare the final value: the sent value overlaid by cleared, then assigned. Require an assignment if the
    // field is absent from given or the expected value differs from what was sent. Otherwise, the event's own
    // field must be untouched; any other field is judged only by its final value.
    internal static string? ScalarMismatch(
        JsonElement expected,
        FieldOutcome field,
        IReadOnlyDictionary<string, JsonElement> assignments,
        IReadOnlyList<string> cleared)
    {
        var isAssigned = assignments.TryGetValue(field.StoredName, out var assigned);
        var isCleared = cleared.Contains(field.StoredName, StringComparer.Ordinal);
        var final = isAssigned ? assigned : isCleared ? JsonNull : field.Sent;

        if (!ScenarioApi.ScalarEquals(final, expected))
        {
            return $"{field.StoredName} ends as {ScenarioApi.Describe(final)} (sent {ScenarioApi.Describe(field.Sent)}); expected {ScenarioApi.Describe(expected)}";
        }

        if (!field.FromFixture || !ScenarioApi.ScalarEquals(field.Sent, expected))
        {
            return isAssigned && ScenarioApi.ScalarEquals(assigned, expected)
                ? null
                : $"{field.StoredName} should be assigned {ScenarioApi.Describe(expected)}";
        }

        return field.IsEventField && (isAssigned || isCleared)
            ? $"{field.StoredName}, the event's own field, should be in neither assigned nor cleared"
            : null;
    }

    // The single field among fields whose name equals name ignoring case, as the API matches names; a failure names
    // the scenario through explain.
    private static ScenarioField ResolveField(
        IReadOnlyList<ScenarioField> fields, string name, Func<string, string> explain, string role, string scope)
    {
        string storedName;
        try
        {
            storedName = ScenarioApi.StoredName(fields, name);
        }
        catch (XunitException e)
        {
            throw new XunitException(explain($"{role} {name} is not exactly one {scope}: {e.Message}"), e);
        }

        return fields.First(field => string.Equals(field.Name, storedName, StringComparison.Ordinal));
    }

    // "Field GetCoordinates", as the block header is written: two tokens, keywords and names ignoring case.
    private static bool IsCommandButtonFieldLine(string line)
    {
        var tokens = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return tokens.Length == 2
            && string.Equals(tokens[0], "Field", StringComparison.OrdinalIgnoreCase)
            && string.Equals(tokens[1], CommandButtonField, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsEndFieldLine(string line) =>
        string.Equals(line.Trim(), "End-Field", StringComparison.OrdinalIgnoreCase);

    // The unsupportedCheckCode entries of a definition, each checked for the Diagnostic shape.
    private static IReadOnlyList<DiagnosticEntry> ReadDiagnostics(JsonElement definition, string form)
    {
        var listed = ListedDiagnostics(definition);
        Assert.True(
            definition.TryGetProperty("unsupportedCheckCode", out var entries) && entries.ValueKind == JsonValueKind.Array,
            $"{form}: the definition has no unsupportedCheckCode array: {listed}");

        var read = new List<DiagnosticEntry>();
        foreach (var entry in entries.EnumerateArray())
        {
            var shape = $"{form}: the unsupportedCheckCode entry {ScenarioApi.Describe(entry)} is not a diagnostic";
            Assert.True(entry.ValueKind == JsonValueKind.Object, shape);

            int? line = null;
            if (entry.TryGetProperty("line", out var lineMember) && lineMember.ValueKind != JsonValueKind.Null)
            {
                Assert.True(lineMember.ValueKind == JsonValueKind.Number && lineMember.TryGetInt32(out _), shape);
                line = lineMember.GetInt32();
            }
            else
            {
                Assert.True(lineMember.ValueKind == JsonValueKind.Null, shape);
            }

            read.Add(new DiagnosticEntry(
                StringMember(entry, "severity", shape),
                StringMember(entry, "form", shape),
                line,
                StringMember(entry, "command", shape),
                StringMember(entry, "message", shape)));
        }

        return read.AsReadOnly();
    }

    private static string ListedDiagnostics(JsonElement definition) =>
        ScenarioApi.Describe(definition.TryGetProperty("unsupportedCheckCode", out var entries) ? entries : default);

    private static string StringMember(JsonElement element, string member, string message)
    {
        Assert.True(
            element.TryGetProperty(member, out var value) && value.ValueKind == JsonValueKind.String,
            $"{message}: {member} is missing or is not a string");
        return element.GetProperty(member).GetString()!;
    }

    /// <summary>One <c>unsupportedCheckCode</c> entry as the response carries it.</summary>
    private sealed record DiagnosticEntry(string Severity, string Form, int? Line, string Command, string Message);

    /// <summary>One expected field of a scenario, with what the request sent for it.</summary>
    /// <param name="Key">The expect key as the scenario writes it.</param>
    /// <param name="StoredName">The field's stored <c>metaFields.Name</c>.</param>
    /// <param name="Sent">The value sent for the field; JSON null when the record held none.</param>
    /// <param name="FromFixture">True only when the field is present in the scenario's <c>given</c>.</param>
    /// <param name="IsEventField">True when the field is the one the event is raised on.</param>
    internal sealed record FieldOutcome(string Key, string StoredName, JsonElement Sent, bool FromFixture, bool IsEventField)
    {
        public static FieldOutcome FromRequest(
            string key,
            string storedName,
            string eventFieldName,
            IReadOnlyDictionary<string, JsonElement> given,
            IReadOnlyDictionary<string, JsonElement> sent) =>
            new(key, storedName, sent[storedName], given.ContainsKey(storedName),
                string.Equals(storedName, eventFieldName, StringComparison.Ordinal));
    }

    /// <summary>Adds the scenario label to failure details without keeping the exchanged JSON.</summary>
    private sealed record Exchange(string Label)
    {
        public string Explain(string detail) => $"{Label}: {detail}";
    }

    /// <summary>The effects of one field-event response, read with its shape checked.</summary>
    private sealed record Effects(
        IReadOnlyList<string> Enabled,
        IReadOnlyList<string> Disabled,
        IReadOnlyList<string> Cleared,
        IReadOnlyDictionary<string, JsonElement> Assigned,
        IReadOnlyList<DialogEntry> Dialogs)
    {
        public static Effects Read(JsonElement response, Exchange exchange, IReadOnlySet<string> knownFields)
        {
            Assert.True(response.ValueKind == JsonValueKind.Object, exchange.Explain("the response is not an object"));

            var assigned = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var member in Member(response, "assigned", JsonValueKind.Object, exchange).EnumerateObject())
            {
                var name = member.Name;
                var index = assigned.Count + 1;
                var entry = knownFields.Contains(name)
                    ? $"assigned member {index} ({name})"
                    : $"assigned member {index} (names no field of the form)";
                Assert.True(
                    member.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True
                        or JsonValueKind.False or JsonValueKind.Null,
                    exchange.Explain($"{entry} is not a scalar"));
                Assert.True(assigned.TryAdd(name, member.Value), exchange.Explain($"{entry} repeats an earlier member"));
            }

            var dialogs = new List<DialogEntry>();
            foreach (var dialog in Member(response, "dialogs", JsonValueKind.Array, exchange).EnumerateArray())
            {
                Assert.True(
                    dialog.ValueKind == JsonValueKind.Object
                        && dialog.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String
                        && dialog.TryGetProperty("title", out var title) && title.ValueKind is JsonValueKind.String or JsonValueKind.Null,
                    exchange.Explain($"dialog {dialogs.Count + 1} is not {{message: string, title: string | null}}"));
                dialogs.Add(new DialogEntry(dialog.GetProperty("message").GetString()!, dialog.GetProperty("title").GetString()));
            }

            // diagnostics carries no scenario expectation; its shape is still part of the response contract.
            Member(response, "diagnostics", JsonValueKind.Array, exchange);

            return new Effects(
                Names(response, "enabled", exchange),
                Names(response, "disabled", exchange),
                Names(response, "cleared", exchange),
                assigned.AsReadOnly(),
                dialogs.AsReadOnly());
        }

        private static IReadOnlyList<string> Names(JsonElement response, string member, Exchange exchange)
        {
            var names = new List<string>();
            foreach (var name in Member(response, member, JsonValueKind.Array, exchange).EnumerateArray())
            {
                Assert.True(name.ValueKind == JsonValueKind.String,
                    exchange.Explain($"{member} item {names.Count + 1} is {ScenarioApi.Describe(name)}, not a field name"));
                names.Add(name.GetString()!);
            }

            return names.AsReadOnly();
        }

        private static JsonElement Member(JsonElement response, string member, JsonValueKind kind, Exchange exchange)
        {
            Assert.True(
                response.TryGetProperty(member, out var value) && value.ValueKind == kind,
                exchange.Explain($"the response member {member} is missing or is not {kind}"));
            return value;
        }
    }

    /// <summary>One dialog of a field-event response.</summary>
    private sealed record DialogEntry(string Message, string? Title);
}

/// <summary>Database-free cases for field-event fixture assertions.</summary>
public sealed class CheckCodeScenarioScalarTests
{
    [Theory]
    [InlineData(false, true, false, null)]
    [InlineData(false, null, false, "SyntheticToggle should be assigned Boolean")]
    [InlineData(true, null, false, null)]
    [InlineData(true, true, false, "SyntheticToggle, the event's own field, should be in neither assigned nor cleared")]
    [InlineData(true, null, true, "SyntheticToggle ends as Null (sent Boolean); expected Boolean")]
    public void OwnCheckboxUsesLiteralGivenMembership(bool isGiven, bool? assigned, bool isCleared, string? expectedMismatch)
    {
        const string fieldName = "SyntheticToggle";
        var given = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (isGiven)
        {
            given.Add(fieldName, JsonSerializer.SerializeToElement(false));
        }

        // A click sends true whether the prior checkbox value was false or omitted.
        var sent = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            [fieldName] = JsonSerializer.SerializeToElement(true),
        };
        var field = CheckCodeScenarioTests.FieldOutcome.FromRequest(fieldName, fieldName, fieldName, given, sent);

        var assignments = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (assigned is bool value)
        {
            assignments.Add(fieldName, JsonSerializer.SerializeToElement(value));
        }

        IReadOnlyList<string> cleared = isCleared ? [fieldName] : [];
        var expected = JsonSerializer.SerializeToElement(true);
        Assert.Equal(expectedMismatch, CheckCodeScenarioTests.ScalarMismatch(expected, field, assignments, cleared));
    }
}

/// <summary>Database-free HTTP regression for assignment rejection by the real evaluator.</summary>
public sealed class CheckCodeScenarioAssignmentTests
{
    [Fact]
    public async Task IncompatibleAssignmentPreservesEarlierAssignmentAndReportsSourceLine()
    {
        const string RejectedOperand = "not-a-number-operand";
        const int SourceValue = 1;
        var trigger = FieldEventContractTests.TypedField(FieldType.Text).Name;
        var target = FieldEventContractTests.TypedField(FieldType.Number).Name;
        var source = FieldEventContractTests.TypedField(FieldType.Option).Name;
        var dependent = FieldEventContractTests.TypedField(FieldType.Multiline).Name;
        var targetInProgram = target.ToUpperInvariant();
        var program = string.Join('\n',
            $"FIELD {trigger}",
            "  AFTER",
            $"    ASSIGN {targetInProgram} = {source}",
            $"    ASSIGN {targetInProgram} = \"{RejectedOperand}\"",
            $"    IF {targetInProgram} = {source} THEN ENABLE {dependent} ELSE DISABLE {dependent} END-IF",
            "  END-AFTER",
            "END-FIELD");
        var form = FakeForms.Typed().WithProgram(program);
        await using var host = await ApiHost.StartAsync(new ApiHostOptions { DataStore = new FakeDataStore(form) });
        var body = new JsonObject
        {
            ["event"] = "FieldAfter",
            ["fieldName"] = trigger,
            ["values"] = new JsonObject { [source] = SourceValue },
        };

        using var content = ScenarioApi.JsonBody(body);
        using var response = await host.Client.PostAsync($"/api/forms/{form.Definition.ViewId}/checkcode/field-event", content);

        var root = await ScenarioApi.ReadJsonAsync(response, HttpStatusCode.OK, ScenarioApi.JsonMediaType, CancellationToken.None);
        var assignments = root.GetProperty("assigned").EnumerateObject();
        Assert.True(assignments.MoveNext() && assignments.Current.NameEquals(target),
            $"The first assignment must name {target}.");
        Assert.True(assignments.Current.Value.ValueKind == JsonValueKind.Number
            && assignments.Current.Value.TryGetInt32(out var assignedValue) && assignedValue == SourceValue,
            $"The assignment to {target} must preserve the supplied number.");
        Assert.False(assignments.MoveNext(), "There must be exactly one assignment.");
        var enabled = root.GetProperty("enabled").EnumerateArray();
        Assert.True(enabled.MoveNext() && enabled.Current.ValueEquals(dependent) && !enabled.MoveNext(),
            $"The only enabled field must be {dependent}.");
        Assert.True(root.GetProperty("disabled").GetArrayLength() == 0, "There must be no disabled fields.");
        Assert.True(root.GetProperty("cleared").GetArrayLength() == 0, "There must be no cleared fields.");
        FieldEventContractTests.AssertAssignmentRejection(root, host.Logs, form.Definition.Name, target, 4, RejectedOperand);
    }
}
