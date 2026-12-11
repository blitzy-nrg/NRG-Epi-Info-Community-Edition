using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using EpiInfo.Api.Tests.Infrastructure;
using EpiInfo.CheckCode;
using EpiInfo.Domain.Contracts;
using Microsoft.Extensions.Logging;
using Xunit;
using Xunit.Sdk;

namespace EpiInfo.Api.Tests.Scenarios;

/// <summary>
/// Scenario EC-GEO-01 of <c>testdata/scenarios/check_code_scenarios.json</c>: the FoodHistory <c>GEOCODE</c> in the
/// <c>Click</c> block of its command button is logged and skipped.
/// </summary>
/// <remarks>
/// <para>
/// The scenario is out of scope for the 24 field-event and data rows of SC-9, which states its treatment separately.
/// A command button is an unsupported field, so the API rejects events on it and the client never raises one. The
/// three facts therefore prove the three paths that remain: the interpreter's <see cref="CheckCodeInterpreter.Run"/>
/// for that block, called directly; the form definition's <c>unsupportedCheckCode</c> and its log entry; and the
/// 400 <c>unsupported_field</c> rejection of the field event itself.
/// </para>
/// <para>
/// Scenario data comes from <see cref="ScenarioCatalog"/> and the program from <c>metaViews.CheckCode</c>, both read
/// at run time, so no line number, view id or value is copied into this class. Direct SQL only reads the program,
/// and the class writes nothing.
/// </para>
/// </remarks>
[Collection(IntegrationCollection.Name)]
[Trait("Category", "Integration")]
public sealed class GeocodeScenarioTests : IAsyncLifetime
{
    private const string ScenarioId = "EC-GEO-01";
    private const string GeocodeCommand = "GEOCODE";

    // The contract's wire names: severity in unsupportedCheckCode and in the log state, and the field type of a field
    // that never raises an event.
    private const string InfoSeverity = "info";
    private const string UnsupportedFieldType = "unsupported";

    // The contract's message for each unsupported_field key (the error table of the API contract).
    private const string UnsupportedFieldMessage = "The field type is not supported here.";

    // The expect members of EC-GEO-01 this class asserts; any other member fails the scenario instead of being ignored.
    private const string SkippedMember = "skipped";
    private const string LoggedMember = "logged";

    // Bounds each test: a host start, a handful of API calls and one direct read.
    private static readonly TimeSpan CallTimeout = TimeSpan.FromMinutes(2);

    private readonly IntegrationFixture fixture;
    private readonly Scenario scenario;
    private readonly CancellationTokenSource timeout = new(CallTimeout);
    private ApiHost? host;

    public GeocodeScenarioTests(IntegrationFixture fixture)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        this.fixture = fixture;
        scenario = ScenarioCatalog.Get(ScenarioId);
    }

    private ApiHost Host => host ?? throw new InvalidOperationException("The API host has not been started");

    /// <summary>Starts the API on the integration database, with the real interpreter registered.</summary>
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
    /// <c>expect.skipped</c>: running the scenario's <c>Click</c> block through the interpreter, with the scenario's
    /// given values and every other data field null, yields exactly one info diagnostic for the <c>GEOCODE</c> on its
    /// own line, and no enabled, disabled, cleared or assigned field and no dialog.
    /// </summary>
    [Fact]
    public async Task InterpreterSkipsGeocodeWithOneInfo()
    {
        var ct = timeout.Token;
        var (fieldName, eventName) = ScenarioEvent();
        var label = Label();

        var viewId = await ScenarioApi.ViewIdAsync(Host.Client, scenario.Form, ct);
        var definition = await ScenarioApi.GetDefinitionAsync(Host.Client, viewId, ct);
        var storedFieldName = ScenarioApi.StoredName(ScenarioApi.Fields(definition), fieldName);
        var (program, geocodeLine) = await ReadProgramAsync(viewId, ct);

        // Every data field in stored casing, as the field-event service hands the interpreter a complete record.
        var dataFields = ScenarioApi.DataFields(definition);
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var field in dataFields)
        {
            values.Add(field.Name, null);
        }

        foreach (var (name, value) in scenario.Given)
        {
            values[ScenarioApi.StoredName(dataFields, name)] = ClrValue(name, value, label);
        }

        var response = new CheckCodeInterpreter().Run(scenario.Form, program, eventName, storedFieldName, values.AsReadOnly());

        Assert.True(
            response.Diagnostics.Count == 1,
            $"{label}: Run returned {response.Diagnostics.Count} diagnostics, expected exactly the one GEOCODE info: " +
            string.Join("; ", response.Diagnostics.Select(Describe)));

        var diagnostic = response.Diagnostics[0];
        Assert.True(
            diagnostic.Severity == DiagnosticSeverity.Info
                && string.Equals(diagnostic.Command, GeocodeCommand, StringComparison.Ordinal)
                && string.Equals(diagnostic.Form, scenario.Form, StringComparison.Ordinal)
                && diagnostic.Line == geocodeLine,
            $"{label}: Run returned {Describe(diagnostic)}; expected info, command {GeocodeCommand}, form {scenario.Form}, line {geocodeLine}");
        Assert.False(string.IsNullOrWhiteSpace(diagnostic.Message), $"{label}: the GEOCODE info has no message");
        AssertHoldsNoGivenValue(diagnostic.Message, $"{label}: the GEOCODE info message");

        Assert.True(response.Enabled.Count == 0, $"{label}: Run enabled [{string.Join(", ", response.Enabled)}]");
        Assert.True(response.Disabled.Count == 0, $"{label}: Run disabled [{string.Join(", ", response.Disabled)}]");
        Assert.True(response.Cleared.Count == 0, $"{label}: Run cleared [{string.Join(", ", response.Cleared)}]");
        Assert.True(response.Assigned.Count == 0, $"{label}: Run assigned [{string.Join(", ", response.Assigned.Keys)}]");
        Assert.True(response.Dialogs.Count == 0, $"{label}: Run opened {response.Dialogs.Count} dialogs");
    }

    /// <summary>
    /// <c>expect.logged</c>: <c>GET /api/forms/{viewId}</c> lists the <c>GEOCODE</c> info in
    /// <c>unsupportedCheckCode</c> on its own line, and the API logs that diagnostic in the check-code category with
    /// no given value in the entry.
    /// </summary>
    [Fact]
    public async Task FormDefinitionListsAndLogsGeocodeInfo()
    {
        var ct = timeout.Token;
        _ = ScenarioEvent();
        var label = Label();

        var viewId = await ScenarioApi.ViewIdAsync(Host.Client, scenario.Form, ct);
        var (_, geocodeLine) = await ReadProgramAsync(viewId, ct);

        Host.Logs.Clear();
        var definition = await ScenarioApi.GetDefinitionAsync(Host.Client, viewId, ct);

        Assert.True(
            definition.TryGetProperty("unsupportedCheckCode", out var diagnostics) && diagnostics.ValueKind == JsonValueKind.Array,
            $"{label}: the form definition has no unsupportedCheckCode array");

        var geocodeInfos = diagnostics.EnumerateArray()
            .Where(entry => StringMember(entry, "severity") == InfoSeverity && StringMember(entry, "command") == GeocodeCommand)
            .ToList();
        Assert.True(
            geocodeInfos.Count == 1,
            $"{label}: unsupportedCheckCode holds {geocodeInfos.Count} {GeocodeCommand} info entries, expected one: " +
            ScenarioApi.Describe(diagnostics));

        var info = geocodeInfos[0];
        Assert.True(
            StringMember(info, "form") == scenario.Form
                && info.TryGetProperty("line", out var line)
                && line.ValueKind == JsonValueKind.Number
                && line.TryGetInt32(out var lineNumber)
                && lineNumber == geocodeLine,
            $"{label}: unsupportedCheckCode lists {ScenarioApi.Describe(info)}; expected form {scenario.Form} and line {geocodeLine}");
        Assert.False(
            string.IsNullOrWhiteSpace(StringMember(info, "message")),
            $"{label}: the {GeocodeCommand} info has no message: {ScenarioApi.Describe(info)}");
        AssertHoldsNoGivenValue(info.GetRawText(), $"{label}: the {GeocodeCommand} info in unsupportedCheckCode");

        var lineText = geocodeLine.ToString(CultureInfo.InvariantCulture);
        var entries = Host.Logs.InCategory(ApiApplication.CheckCodeCategory);
        var logged = entries
            .Where(entry => State(entry, "Severity") == InfoSeverity
                && State(entry, "Command") == GeocodeCommand
                && State(entry, "Form") == scenario.Form
                && State(entry, "Line") == lineText)
            .ToList();
        Assert.True(
            logged.Count > 0,
            $"{label}: the {ApiApplication.CheckCodeCategory} category holds no entry for the {GeocodeCommand} info on line " +
            $"{geocodeLine}; it holds {entries.Count} entries: {string.Join(" | ", entries.Select(entry => entry.Message))}");

        foreach (var entry in logged)
        {
            Assert.True(
                entry.Level == LogLevel.Information,
                $"{label}: the {GeocodeCommand} info is logged at {entry.Level}, expected {LogLevel.Information}");
            Assert.True(
                entry.Message.Contains(GeocodeCommand, StringComparison.Ordinal)
                    && entry.Message.Contains(scenario.Form, StringComparison.Ordinal),
                $"{label}: the log message '{entry.Message}' does not name {GeocodeCommand} and {scenario.Form}");
            Assert.True(
                entry.ExceptionType is null,
                $"{label}: the {GeocodeCommand} log entry carries an exception of type {entry.ExceptionType}");

            AssertHoldsNoGivenValue(entry.Message, $"{label}: the log message of the {GeocodeCommand} info");
            foreach (var (key, value) in entry.State)
            {
                AssertHoldsNoGivenValue(value, $"{label}: the log state {key} of the {GeocodeCommand} info");
            }
        }
    }

    /// <summary>
    /// The scenario's event itself, sent to the field-event endpoint with every data field (the given values set,
    /// every other field null), is rejected with 400 <c>unsupported_field</c> keyed by the button's stored name, because
    /// a command button is an unsupported field; no log entry holds a given value.
    /// </summary>
    [Fact]
    public async Task FieldEventOnCommandButtonIsRejected()
    {
        var ct = timeout.Token;
        var (fieldName, eventName) = ScenarioEvent();
        var label = Label();

        var viewId = await ScenarioApi.ViewIdAsync(Host.Client, scenario.Form, ct);
        var definition = await ScenarioApi.GetDefinitionAsync(Host.Client, viewId, ct);
        var fields = ScenarioApi.Fields(definition);
        var storedFieldName = ScenarioApi.StoredName(fields, fieldName);
        var target = fields.Single(field => string.Equals(field.Name, storedFieldName, StringComparison.Ordinal));
        Assert.True(
            string.Equals(target.FieldType, UnsupportedFieldType, StringComparison.Ordinal) && target.UnsupportedType is not null,
            $"{label}: {storedFieldName} is defined as {target.FieldType} ({target.UnsupportedType ?? "no unsupportedType"}); " +
            $"the scenario's premise is an {UnsupportedFieldType} field");

        var values = new JsonObject();
        var dataFields = ScenarioApi.DataFields(definition);
        foreach (var field in dataFields)
        {
            values[field.Name] = null;
        }

        foreach (var (name, value) in scenario.Given)
        {
            values[ScenarioApi.StoredName(dataFields, name)] = JsonNode.Parse(value.GetRawText());
        }

        var body = new JsonObject
        {
            ["event"] = eventName,
            ["fieldName"] = fieldName,
            ["values"] = values,
        };

        JsonElement problem;
        using (var content = ScenarioApi.JsonBody(body))
        using (var response = await Host.Client.PostAsync(
            FormattableString.Invariant($"/api/forms/{viewId}/checkcode/field-event"), content, ct))
        {
            problem = await ScenarioApi.ReadJsonAsync(response, HttpStatusCode.BadRequest, ScenarioApi.ProblemMediaType, ct);
        }

        ScenarioApi.AssertProblem(problem, 400, "unsupported_field");
        Assert.True(
            problem.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Object,
            $"{label}: the problem body has no errors object: {ScenarioApi.Describe(problem)}");

        var keys = errors.EnumerateObject().Select(member => member.Name).ToList();
        Assert.True(
            keys.Count == 1 && string.Equals(keys[0], storedFieldName, StringComparison.Ordinal),
            $"{label}: errors names [{string.Join(", ", keys)}]; expected exactly [{storedFieldName}]");

        var messages = errors.GetProperty(storedFieldName);
        Assert.True(
            messages.ValueKind == JsonValueKind.Array
                && messages.GetArrayLength() == 1
                && messages[0].ValueKind == JsonValueKind.String
                && string.Equals(messages[0].GetString(), UnsupportedFieldMessage, StringComparison.Ordinal),
            $"{label}: errors.{storedFieldName} is {ScenarioApi.Describe(messages)}; expected [\"{UnsupportedFieldMessage}\"]");

        AssertHoldsNoGivenValue(problem.GetRawText(), $"{label}: the problem body");
        AssertHoldsNoGivenValue(Host.Logs.AllText(), $"{label}: the API log");
    }

    // The scenario's premises: a field event on one field, outside the SC-9 rows (so no theory of CheckCodeScenarioTests
    // runs it too), whose expect holds exactly skipped and logged, both true.
    private (string FieldName, string EventName) ScenarioEvent()
    {
        var label = Label();
        Assert.True(
            scenario.Kind == ScenarioKind.FieldEvent,
            $"{label}: the event is a {scenario.Kind} scenario, not a field event");
        Assert.False(scenario.InScope, $"{label}: the scenario is in scope, so it belongs to the SC-9 field-event rows");

        var unknown = scenario.Expect.Keys
            .Where(name => name is not (SkippedMember or LoggedMember))
            .ToList();
        Assert.True(
            unknown.Count == 0 && scenario.Expect.Count == 2,
            $"{label}: expect holds [{string.Join(", ", scenario.Expect.Keys)}]; this class asserts exactly " +
            $"[{SkippedMember}, {LoggedMember}]");
        foreach (var member in new[] { SkippedMember, LoggedMember })
        {
            Assert.True(
                scenario.Expect[member].ValueKind == JsonValueKind.True,
                $"{label}: expect.{member} is {ScenarioApi.Describe(scenario.Expect[member])}; this class asserts only true");
        }

        var fieldName = scenario.FieldName;
        var eventName = scenario.EventName;
        Assert.False(string.IsNullOrEmpty(fieldName), $"{label}: the event names no field");
        Assert.False(string.IsNullOrEmpty(eventName), $"{label}: the event has no API event name");
        return (fieldName, eventName);
    }

    // The program of the form, read directly from metaViews.CheckCode, and the 1-based line of its GEOCODE statement.
    private Task<(string Program, int GeocodeLine)> ReadProgramAsync(int viewId, CancellationToken ct) =>
        fixture.Database.RunAsync("read the check-code program", async connection =>
        {
            var program = await ScenarioApi.ReadProgramAsync(connection, viewId, ct);
            Assert.False(
                string.IsNullOrWhiteSpace(program),
                $"{Label()}: metaViews.CheckCode of {scenario.Form} (ViewId {viewId}) holds no program");

            var geocodeLine = ScenarioApi.LineOf(
                program, line => line.Contains(GeocodeCommand, StringComparison.OrdinalIgnoreCase));
            return (program, geocodeLine);
        }, ct);

    // A given value as the interpreter receives it: the CLR type of its column family for a JSON scalar.
    private static object? ClrValue(string name, JsonElement value, string label) => value.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.String => value.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number when value.TryGetDouble(out var number) && double.IsFinite(number) => number,
        _ => throw new XunitException($"{label}: given.{name} is {ScenarioApi.Describe(value)}, which is not a field value"),
    };

    // No text the API produced for the scenario may hold a given text value: diagnostics, log entries and problem
    // bodies name constructs and fields, never a value.
    private void AssertHoldsNoGivenValue(string? text, string context)
    {
        if (text is null)
        {
            return;
        }

        foreach (var (name, value) in scenario.Given)
        {
            if (value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } given)
            {
                Assert.False(
                    text.Contains(given, StringComparison.Ordinal),
                    $"{context} holds the given value of {name}");
            }
        }
    }

    private string Label() => $"Scenario {scenario.Id} ({scenario.Form} {scenario.Event})";

    // The member as a string, or null when it is absent or is not a JSON string.
    private static string? StringMember(JsonElement element, string member) =>
        element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(member, out var value)
            && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? State(CapturedLog entry, string key) => entry.State.GetValueOrDefault(key);

    private static string Describe(Diagnostic diagnostic)
    {
        var line = diagnostic.Line?.ToString(CultureInfo.InvariantCulture) ?? "(none)";
        return $"{diagnostic.Severity} {diagnostic.Command} in {diagnostic.Form} at line {line}: {diagnostic.Message}";
    }
}
