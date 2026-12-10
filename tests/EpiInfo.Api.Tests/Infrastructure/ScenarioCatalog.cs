using System.Collections;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace EpiInfo.Api.Tests.Infrastructure;

/// <summary>How a scenario of <c>check_code_scenarios.json</c> is exercised, decided by its <c>event</c>.</summary>
public enum ScenarioKind
{
    /// <summary><c>&lt;Field&gt;.Before</c>, <c>&lt;Field&gt;.After</c> or <c>&lt;Field&gt;.Click</c>: a field-event call.</summary>
    FieldEvent,

    /// <summary><c>save</c>: a POST that must be rejected without writing.</summary>
    Save,

    /// <summary><c>load</c>: record loads that must leave the stored rows unchanged (DATA-01).</summary>
    Load,

    /// <summary><c>navigate</c>: a soft-deleted record that stays readable and counted (DATA-02).</summary>
    Navigate,
}

/// <summary>
/// One entry of <c>testdata/scenarios/check_code_scenarios.json</c>, as the file holds it. <see cref="Given"/> and
/// <see cref="Expect"/> are immutable in the catalog and keep the file's JSON values, cloned so they outlive
/// the parsed document.
/// </summary>
/// <param name="Id">The scenario id, for example <c>LY-01</c>.</param>
/// <param name="Form">The form name, or <c>*</c> for every seeded form.</param>
/// <param name="Event">The event as written: <c>&lt;Field&gt;.&lt;Before|After|Click&gt;</c>, <c>save</c>, <c>load</c> or <c>navigate</c>.</param>
/// <param name="Given">The <c>given</c> members in file order, keyed ordinally.</param>
/// <param name="Expect">The <c>expect</c> members in file order, keyed ordinally; field names and non-field keys such as <c>dialog</c>.</param>
/// <param name="Source">The legacy source the expectation is derived from.</param>
/// <param name="LegacyDefect">True when the scenario asserts a legacy defect that parity keeps.</param>
/// <param name="InScope">True when the scenario counts toward SC-9.</param>
public sealed record Scenario(
    string Id,
    string Form,
    string Event,
    IReadOnlyDictionary<string, JsonElement> Given,
    IReadOnlyDictionary<string, JsonElement> Expect,
    string Source,
    bool LegacyDefect,
    bool InScope)
{
    // The greedy field group stops at the last '.', so the field name is everything before it.
    private static readonly Regex FieldEventPattern =
        new(@"^(?<field>.+)\.(?<evt>Before|After|Click)$", RegexOptions.CultureInvariant);

    // "*" in the file means every seeded form.
    private static readonly IReadOnlyList<string> SeededForms = ["CaseReport", "FoodHistory"];

    /// <summary>The kind of the scenario, from <see cref="Event"/> compared ordinally.</summary>
    /// <exception cref="InvalidOperationException"><see cref="Event"/> is none of the known forms.</exception>
    public ScenarioKind Kind => Classify().Kind;

    /// <summary>The field of a field-event scenario (<c>Sex</c> for <c>Sex.After</c>); null for the other kinds.</summary>
    /// <exception cref="InvalidOperationException"><see cref="Event"/> is none of the known forms.</exception>
    public string? FieldName => Classify().FieldName;

    /// <summary>
    /// The API event name of a field-event scenario (<c>FieldBefore</c>, <c>FieldAfter</c> or <c>FieldClick</c>);
    /// null for the other kinds.
    /// </summary>
    /// <exception cref="InvalidOperationException"><see cref="Event"/> is none of the known forms.</exception>
    public string? EventName => Classify().EventName;

    /// <summary>The forms the scenario applies to: both seeded forms for <c>*</c>, otherwise <see cref="Form"/> alone.</summary>
    public IReadOnlyList<string> Forms => Form == "*" ? SeededForms : [Form];

    /// <summary>The id, so xUnit output and assertion messages name the scenario.</summary>
    public override string ToString() => Id;

    private (ScenarioKind Kind, string? FieldName, string? EventName) Classify()
    {
        switch (Event)
        {
            case "save":
                return (ScenarioKind.Save, null, null);
            case "load":
                return (ScenarioKind.Load, null, null);
            case "navigate":
                return (ScenarioKind.Navigate, null, null);
        }

        var match = FieldEventPattern.Match(Event);
        if (!match.Success)
        {
            throw new InvalidOperationException($"Scenario {Id}: unknown event '{Event}'");
        }

        return (ScenarioKind.FieldEvent, match.Groups["field"].Value, "Field" + match.Groups["evt"].Value);
    }
}

/// <summary>
/// The check-code scenario catalog, read from <see cref="RepositoryPaths.ScenarioFile"/> at run time and partitioned
/// by event kind, so the scenario theories bind to it by id and no scenario data is copied into test code.
/// </summary>
/// <remarks>
/// Theories bind the <see cref="TheoryData{T}"/> members, for example
/// <c>[MemberData(nameof(ScenarioCatalog.DataScenarioIds), MemberType = typeof(ScenarioCatalog))]</c>, and resolve
/// each row with <see cref="Get"/>. The file is only read; nothing here writes it.
/// </remarks>
public static class ScenarioCatalog
{
    private const string FileName = "check_code_scenarios.json";

    // The file does not change during a run, so it is read once and its scenarios, or its load failure, are shared by
    // every test thread.
    private static readonly Lazy<IReadOnlyList<Scenario>> scenarios =
        new(Load, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>Every scenario of the file, in file order.</summary>
    /// <exception cref="InvalidOperationException">The file is malformed, a scenario lacks a required member, holds an unknown event, or repeats an id.</exception>
    public static IReadOnlyList<Scenario> All => scenarios.Value;

    /// <summary>The ids of the in-scope scenarios (<c>inScope: true</c>), in file order.</summary>
    public static IReadOnlyList<string> InScopeIds => All.Where(s => s.InScope).Select(s => s.Id).ToArray();

    /// <summary>The in-scope <c>save</c>, <c>load</c> and <c>navigate</c> scenarios, in file order.</summary>
    public static IReadOnlyList<Scenario> DataScenarios =>
        All.Where(s => s.InScope && s.Kind is ScenarioKind.Save or ScenarioKind.Load or ScenarioKind.Navigate).ToArray();

    /// <summary>The in-scope field-event scenarios, in file order.</summary>
    public static IReadOnlyList<Scenario> FieldEventScenarios =>
        All.Where(s => s.InScope && s.Kind == ScenarioKind.FieldEvent).ToArray();

    /// <summary>
    /// Field-event scenario id to gap id (<c>G-&lt;nn&gt;</c>) for each field-event scenario that cannot pass yet.
    /// Empty while the interpreter passes every field-event scenario.
    /// </summary>
    /// <remarks>
    /// Add gaps only as committed entries in this initializer, with a matching row in the "Gaps" table of
    /// <c>docs/parity-notes.md</c>; <c>CheckCodeScenarioTests.FieldEventScenario</c> then reports the row as skipped
    /// through <see cref="KnownGapIds"/>. This map is immutable so tests cannot change the theory sources through it.
    /// <c>DataScenarioTests.ScenarioAccountingIsComplete</c> checks that each entry is documented and that
    /// each key belongs to <see cref="FieldEventScenarios"/>.
    /// </remarks>
    public static IReadOnlyDictionary<string, string> KnownGaps { get; } =
        FrozenDictionary.ToFrozenDictionary<string, string>([], StringComparer.Ordinal);

    /// <summary>A new row set holding the id of each of <see cref="DataScenarios"/>.</summary>
    public static TheoryData<string> DataScenarioIds => ToTheoryData(DataScenarios.Select(s => s.Id));

    /// <summary>A new row set holding the id of each of <see cref="FieldEventScenarios"/> that is not a key of <see cref="KnownGaps"/>.</summary>
    public static TheoryData<string> FieldEventIds =>
        ToTheoryData(FieldEventScenarios.Where(s => !KnownGaps.ContainsKey(s.Id)).Select(s => s.Id));

    /// <summary>A new row set holding the keys of <see cref="KnownGaps"/>, in <see cref="FieldEventScenarios"/> order.</summary>
    /// <remarks>
    /// In xUnit 2.9.3 a theory fails with "No data found for &lt;Class&gt;.&lt;Method&gt;" only when all of its data
    /// sources together yield no row, and a <c>MemberData</c> that sets <c>Skip</c> reports each of its rows as skipped
    /// by id. <c>CheckCodeScenarioTests.FieldEventScenario</c> therefore binds this set, with <c>Skip</c>, beside
    /// <see cref="FieldEventIds"/> on one theory, so this set may be empty. Never bind it alone on a theory of its own:
    /// while <see cref="KnownGaps"/> is empty that theory would fail.
    /// </remarks>
    public static TheoryData<string> KnownGapIds =>
        ToTheoryData(FieldEventScenarios.Where(s => KnownGaps.ContainsKey(s.Id)).Select(s => s.Id));

    /// <summary>The scenario with <paramref name="id"/>, compared ordinally; out-of-scope scenarios included.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="id"/> is null.</exception>
    /// <exception cref="KeyNotFoundException">No scenario has <paramref name="id"/>.</exception>
    public static Scenario Get(string id)
    {
        ArgumentNullException.ThrowIfNull(id);

        foreach (var scenario in All)
        {
            if (string.Equals(scenario.Id, id, StringComparison.Ordinal))
            {
                return scenario;
            }
        }

        throw new KeyNotFoundException($"Scenario {id} not in {FileName}");
    }

    private static TheoryData<string> ToTheoryData(IEnumerable<string> ids)
    {
        var data = new TheoryData<string>();
        foreach (var id in ids)
        {
            data.Add(id);
        }

        return data;
    }

    private static IReadOnlyList<Scenario> Load()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(RepositoryPaths.ScenarioFile));
        var root = document.RootElement;

        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("scenarios", out var entries)
            || entries.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException($"{FileName}: the root must be an object with a 'scenarios' array");
        }

        var loaded = ImmutableList.CreateBuilder<Scenario>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;

        foreach (var entry in entries.EnumerateArray())
        {
            var scenario = Read(entry, index);

            if (!ids.Add(scenario.Id))
            {
                throw new InvalidOperationException($"Scenario {scenario.Id} appears more than once in {FileName}");
            }

            // Classifying here makes an unknown event a load failure instead of a failure inside one theory row.
            _ = scenario.Kind;

            loaded.Add(scenario);
            index++;
        }

        return loaded.ToImmutable();
    }

    private static Scenario Read(JsonElement entry, int index)
    {
        if (entry.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException($"{FileName}: scenario at index {index} is not an object");
        }

        // The id names every later failure, so a missing id can only be reported by position.
        var id = entry.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String
            ? idElement.GetString()
            : null;
        if (string.IsNullOrEmpty(id))
        {
            throw new InvalidOperationException($"{FileName}: scenario at index {index} has no string 'id'");
        }

        return new Scenario(
            id,
            ReadString(entry, id, "form"),
            ReadString(entry, id, "event"),
            ReadObject(entry, id, "given"),
            ReadObject(entry, id, "expect"),
            ReadString(entry, id, "source"),
            ReadBoolean(entry, id, "legacyDefect"),
            ReadBoolean(entry, id, "inScope"));
    }

    private static string ReadString(JsonElement entry, string id, string member)
    {
        if (entry.TryGetProperty(member, out var value)
            && value.ValueKind == JsonValueKind.String
            && value.GetString() is { } text)
        {
            return text;
        }

        throw Missing(id, member, "a string");
    }

    private static bool ReadBoolean(JsonElement entry, string id, string member)
    {
        if (entry.TryGetProperty(member, out var value)
            && value.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return value.GetBoolean();
        }

        throw Missing(id, member, "a boolean");
    }

    private static IReadOnlyDictionary<string, JsonElement> ReadObject(JsonElement entry, string id, string member)
    {
        if (!entry.TryGetProperty(member, out var value) || value.ValueKind != JsonValueKind.Object)
        {
            throw Missing(id, member, "an object");
        }

        // Preserve JSON member order explicitly; the frozen lookup does not guarantee enumeration order.
        var members = ImmutableArray.CreateBuilder<KeyValuePair<string, JsonElement>>();
        var lookup = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
        {
            var name = property.Name;
            var element = property.Value.Clone();
            // JsonDocument keeps a repeated name; one silently replacing the other would change the expectation.
            if (!lookup.TryAdd(name, element))
            {
                throw new InvalidOperationException($"Scenario {id}: '{member}' names '{name}' more than once");
            }

            members.Add(new(name, element));
        }

        return new OrderedJsonObject(members.ToImmutable(), lookup.ToFrozenDictionary(StringComparer.Ordinal));
    }

    private static InvalidOperationException Missing(string id, string member, string expected) =>
        new($"Scenario {id}: '{member}' is missing or is not {expected}");

    /// <summary>An immutable JSON object whose entries, keys and values enumerate in file order.</summary>
    private sealed class OrderedJsonObject(
        ImmutableArray<KeyValuePair<string, JsonElement>> members,
        FrozenDictionary<string, JsonElement> lookup) : IReadOnlyDictionary<string, JsonElement>
    {
        public int Count => members.Length;

        public IEnumerable<string> Keys => members.Select(member => member.Key);

        public IEnumerable<JsonElement> Values => members.Select(member => member.Value);

        public JsonElement this[string key] => lookup[key];

        public bool ContainsKey(string key) => lookup.ContainsKey(key);

        public bool TryGetValue(string key, out JsonElement value) => lookup.TryGetValue(key, out value);

        public IEnumerator<KeyValuePair<string, JsonElement>> GetEnumerator()
        {
            foreach (var member in members)
            {
                yield return member;
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
