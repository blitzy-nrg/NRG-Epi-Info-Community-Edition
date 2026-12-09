using EpiInfo.Domain.Contracts;
using Xunit;

namespace EpiInfo.CheckCode.Tests;

/// <summary>
/// Tests of recovery at the affected construct, through <see cref="CheckCodeInterpreter"/>: an unsupported or
/// malformed construct is diagnosed with form, line and command, only its own extent is skipped, and every later valid
/// statement of the same event still runs, whether it is on the same line or a later one. Newlines are whitespace in
/// <c>Epi.Core.EnterInterpreter/grammar/EpiInfo.Enter.Grammar.grm</c>, so recovery synchronises on tokens: every
/// command keyword (L76-144) and the closers <c>ELSE</c>, <c>Else-If</c>, <c>END-IF</c>, <c>END</c>,
/// <c>END-BEFORE</c>, <c>END-AFTER</c>, <c>END-CLICK</c> and <c>END-FIELD</c> (L275, L434-444, L620-627).
/// Every case is database-free.
/// </summary>
/// <remarks>
/// Each case runs with its statements on one line and again with each statement or keyword group on its own line, and
/// asserts both the diagnostics, from <c>Run</c> and from <c>Analyze</c>, and the effects that survive.
/// </remarks>
public sealed class RecoveryTests
{
    private const string Form = "Synthetic";
    private const string FieldAfter = "FieldAfter";

    // The body of the T block starts on this line: line 1 is "Field T" and line 2 the section keyword.
    private const int FirstBodyLine = 3;

    private const string HideMessage = "Command HIDE is not supported and was skipped.";
    private const string BareEndMessage = "IF must end with END-IF; the IF statement was skipped.";
    private const string ElseIfMessage = "ELSE-IF is not supported; the IF statement was skipped.";

    // Every identifier the cases name. An identifier that names no key of the values is a runtime error, so each run
    // sends all of them, null unless the case sets one.
    private static readonly string[] Identifiers = ["T", "U", "A", "B", "C", "W", "X", "Y", "Z", "Sex"];

    private readonly CheckCodeInterpreter interpreter = new();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnsupportedCommandIsSkippedAndTheStatementsAroundItRun(bool multiLine)
    {
        string program = Program(multiLine, "ENABLE A", "HIDE B", "DISABLE C");

        FieldEventResponse response = RunAfter(program, Values());

        AssertEffects(response, enabled: ["A"], disabled: ["C"]);
        AssertDiagnostics(program, response, Warning(Line(multiLine, 1), "HIDE", HideMessage));
    }

    // Over several lines the operator starts the second line, so the skip crosses a newline to the next command.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnsupportedOperatorDropsOnlyItsOwnStatement(bool multiLine)
    {
        string program = Program(multiLine, "ASSIGN X = \"a\"", "& \"b\"", "ENABLE W");

        FieldEventResponse response = RunAfter(program, Values());

        AssertEffects(response, enabled: ["W"], disabled: []);
        AssertDiagnostics(
            program,
            response,
            Warning(Line(multiLine, 1), "&", "& is not supported; the statement was skipped."));
    }

    // Sex = "1" makes the condition true, so ENABLE Z would run if the IF closed by a bare END were not skipped.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IfClosedByABareEndIsSkippedAndTheNextStatementRuns(bool multiLine)
    {
        string program = Program(multiLine, "IF Sex = \"1\" THEN", "ENABLE Z", "END", "ENABLE W");

        FieldEventResponse response = RunAfter(program, Values(("Sex", "1")));

        AssertEffects(response, enabled: ["W"], disabled: []);
        AssertDiagnostics(program, response, Warning(Line(multiLine, 0), "END", BareEndMessage));
    }

    // The bare END closes the inner IF only, so the outer IF keeps ENABLE Y and still runs.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InnerIfClosedByABareEndIsSkippedAndTheOuterIfRuns(bool multiLine)
    {
        string program = Program(
            multiLine,
            "IF A = \"1\" THEN",
            "IF B = \"2\" THEN",
            "ENABLE Z",
            "END",
            "ENABLE Y",
            "END-IF",
            "ENABLE W");

        FieldEventResponse response = RunAfter(program, Values(("A", "1"), ("B", "2")));

        AssertEffects(response, enabled: ["Y", "W"], disabled: []);
        AssertDiagnostics(program, response, Warning(Line(multiLine, 1), "END", BareEndMessage));
    }

    // A = "5" makes the legacy condition A > "1" true, so ENABLE Z would run if the IF were not skipped whole.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IfWithAnUnsupportedOperatorIsSkippedWholeAndTheNextStatementRuns(bool multiLine)
    {
        string program = Program(multiLine, "IF A > \"1\" THEN", "ENABLE Z", "END-IF", "ENABLE W");

        FieldEventResponse response = RunAfter(program, Values(("A", "5")));

        AssertEffects(response, enabled: ["W"], disabled: []);
        AssertDiagnostics(
            program,
            response,
            Warning(Line(multiLine, 0), ">", "> is not supported; the IF statement was skipped."));
    }

    // A = "1" makes the THEN branch true, so ENABLE Z would run if the IF holding Else-If were not skipped whole.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IfWithElseIfIsSkippedWholeAndTheNextStatementRuns(bool multiLine)
    {
        string program = Program(
            multiLine,
            "IF A = \"1\" THEN",
            "ENABLE Z",
            "Else-If A = \"2\" THEN",
            "ENABLE Y",
            "END-IF",
            "ENABLE W");

        FieldEventResponse response = RunAfter(program, Values(("A", "1")));

        AssertEffects(response, enabled: ["W"], disabled: []);
        AssertDiagnostics(program, response, Warning(Line(multiLine, 0), "ELSE-IF", ElseIfMessage));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StatementInsideASupportedIfIsRecoveredAloneAndTheIfStillRuns(bool multiLine)
    {
        string program = Program(multiLine, "IF A = \"1\" THEN", "HIDE B", "ENABLE C", "END-IF");

        FieldEventResponse response = RunAfter(program, Values(("A", "1")));

        AssertEffects(response, enabled: ["C"], disabled: []);
        AssertDiagnostics(program, response, Warning(Line(multiLine, 1), "HIDE", HideMessage));
    }

    // The bodies of an IF abandoned at a bare END or at Else-If are parsed first, so their warnings are kept beside
    // the IF's own. Diagnostics are ordered by line, ties in the order raised, and the body's HIDE is raised before
    // the IF is abandoned: on one line HIDE comes first, over several lines the IF's warning on line 3 does.
    [Theory]
    [InlineData(false, "END", "END", BareEndMessage)]
    [InlineData(true, "END", "END", BareEndMessage)]
    [InlineData(false, "Else-If A = \"2\" THEN ENABLE Y END-IF", "ELSE-IF", ElseIfMessage)]
    [InlineData(true, "Else-If A = \"2\" THEN ENABLE Y END-IF", "ELSE-IF", ElseIfMessage)]
    public void WarningsRaisedInsideAnAbandonedIfAreKept(bool multiLine, string closer, string command, string message)
    {
        string program = Program(multiLine, "IF A = \"1\" THEN", "HIDE B", "ENABLE Z", closer, "ENABLE W");

        FieldEventResponse response = RunAfter(program, Values(("A", "1")));

        AssertEffects(response, enabled: ["W"], disabled: []);
        Diagnostic ifWarning = Warning(Line(multiLine, 0), command, message);
        Diagnostic hideWarning = Warning(Line(multiLine, 1), "HIDE", HideMessage);
        AssertDiagnostics(
            program,
            response,
            multiLine ? [ifWarning, hideWarning] : [hideWarning, ifWarning]);
    }

    // An IF whose condition cannot be parsed has no body to recover in: it is skipped whole from IF to the closer that
    // returns the depth to its starting level, and its tokens raise nothing more, so the one warning on the IF's line
    // is the whole report. Nothing is raised inside it that could be kept; the nested HIDE never runs.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IfWithAnUnsupportedConditionIsReportedOnceOnItsLine(bool multiLine)
    {
        string program = Program(multiLine, "IF A > \"1\" THEN", "HIDE B", "END-IF", "ENABLE W");

        FieldEventResponse response = RunAfter(program, Values(("A", "5")));

        AssertEffects(response, enabled: ["W"], disabled: []);
        AssertDiagnostics(
            program,
            response,
            Warning(Line(multiLine, 0), ">", "> is not supported; the IF statement was skipped."));
    }

    // ALWAYS opens a level and the nested IF another, so END-IF closes the IF and the bare END closes ALWAYS.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AlwaysBlockIsSkippedToTheEndThatClosesIt(bool multiLine)
    {
        string program = Program(
            multiLine,
            "ALWAYS",
            "IF A = \"1\" THEN",
            "ENABLE Z",
            "END-IF",
            "END",
            "ENABLE W");

        FieldEventResponse response = RunAfter(program, Values(("A", "1")));

        AssertEffects(response, enabled: ["W"], disabled: []);
        AssertDiagnostics(
            program,
            response,
            Warning(Line(multiLine, 0), "ALWAYS", "Command ALWAYS is not supported and was skipped."));
    }

    // The IF never meets END-IF. Its skip stops before the section terminator, which still closes the section, so the
    // U block after it parses and runs, and the missing END-IF is reported once, on the IF's line.
    [Theory]
    [InlineData(false, "Before", "FieldBefore")]
    [InlineData(true, "Before", "FieldBefore")]
    [InlineData(false, "After", FieldAfter)]
    [InlineData(true, "After", FieldAfter)]
    [InlineData(false, "Click", "FieldClick")]
    [InlineData(true, "Click", "FieldClick")]
    public void SkipThatReachesTheSectionTerminatorStopsThere(bool multiLine, string section, string eventName)
    {
        string program = Section("T", section, multiLine, "IF A = \"1\" THEN", "ENABLE B")
            + "\n"
            + Section("U", section, multiLine: false, "ENABLE C");
        IReadOnlyDictionary<string, object?> values = Values(("A", "1"));
        string terminator = "END-" + section.ToUpperInvariant();
        Diagnostic missingEndIf = Warning(FirstBodyLine, terminator, $"Unsupported syntax near '{terminator}'.");

        FieldEventResponse skipped = Run(program, eventName, "T", values);
        FieldEventResponse following = Run(program, eventName, "U", values);

        AssertEffects(skipped, enabled: [], disabled: []);
        Assert.Equal(new[] { missingEndIf }, skipped.Diagnostics);
        AssertEffects(following, enabled: ["C"], disabled: []);
        Assert.Empty(following.Diagnostics);
        Assert.Equal(new[] { missingEndIf }, Analyze(program));
    }

    // With the section terminator missing too, the IF's skip stops before END-FIELD: the missing END-IF is reported on
    // the IF's line and the missing End-After on END-FIELD's line, and the U block after it still parses and runs.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SkipThatReachesEndFieldStopsThere(bool multiLine)
    {
        string body = string.Join(multiLine ? "\n" : " ", "IF A = \"1\" THEN", "ENABLE B");
        string program = $"Field T\nAfter\n{body}\nEnd-Field\n" + Section("U", "After", multiLine: false, "ENABLE C");
        IReadOnlyDictionary<string, object?> values = Values(("A", "1"));
        const string NearEndField = "Unsupported syntax near 'END-FIELD'.";
        Diagnostic[] expected =
        [
            Warning(FirstBodyLine, "END-FIELD", NearEndField),
            Warning(Line(multiLine, 1) + 1, "END-FIELD", NearEndField),
        ];

        FieldEventResponse skipped = RunAfter(program, values);
        FieldEventResponse following = Run(program, FieldAfter, "U", values);

        AssertEffects(skipped, enabled: [], disabled: []);
        Assert.Equal(expected, skipped.Diagnostics);
        AssertEffects(following, enabled: ["C"], disabled: []);
        Assert.Empty(following.Diagnostics);
        Assert.Equal(expected, Analyze(program));
    }

    // The skip of a construct that ends the section stops at End-After, which still closes the section: Analyze holds
    // no missing-terminator warning, and the U block after it parses and runs.
    [Theory]
    [InlineData(false, "HIDE", "HIDE", HideMessage)]
    [InlineData(true, "HIDE", "HIDE", HideMessage)]
    [InlineData(false, "ASSIGN X = \"a\" &", "&", "& is not supported; the statement was skipped.")]
    [InlineData(true, "ASSIGN X = \"a\" &", "&", "& is not supported; the statement was skipped.")]
    public void UnsupportedConstructAtTheEndOfASectionIsSkippedUpToItsTerminator(
        bool multiLine,
        string construct,
        string command,
        string message)
    {
        string program = Program(multiLine, "ENABLE A", construct)
            + "\n"
            + Section("U", "After", multiLine: false, "ENABLE C");
        IReadOnlyDictionary<string, object?> values = Values();
        Diagnostic expected = Warning(Line(multiLine, 1), command, message);

        FieldEventResponse response = RunAfter(program, values);
        FieldEventResponse following = Run(program, FieldAfter, "U", values);

        AssertEffects(response, enabled: ["A"], disabled: []);
        Assert.Equal(new[] { expected }, response.Diagnostics);
        AssertEffects(following, enabled: ["C"], disabled: []);
        Assert.Empty(following.Diagnostics);
        Assert.Equal(new[] { expected }, Analyze(program));
    }

    // An unsupported block is skipped to its own end. Its content never runs, its one warning belongs to the whole
    // program (Analyze) and to no field event, and the Field block after it still parses and runs.
    [Theory]
    [InlineData("Page P1", "ENABLE A", "End-Page", "PAGE", "Page")]
    [InlineData("Record", "After ENABLE A End-After", "End-Record", "RECORD", "Record")]
    [InlineData("Sub Recalculate", "ENABLE A", "End-Sub", "SUB", "Sub")]
    public void FieldBlockAfterAnUnsupportedBlockStillRuns(
        string opening,
        string content,
        string closing,
        string command,
        string blockName)
    {
        string program = $"{opening}\n{content}\n{closing}\n" + Program(multiLine: false, "ENABLE B");

        FieldEventResponse response = RunAfter(program, Values());

        AssertEffects(response, enabled: ["B"], disabled: []);
        Assert.Empty(response.Diagnostics);
        Assert.Equal(new[] { Warning(1, command, $"{blockName} blocks are not run.") }, Analyze(program));
    }

    // The T block with one After section holding the groups, joined by spaces on one line or one group per line.
    private static string Program(bool multiLine, params string[] groups) => Section("T", "After", multiLine, groups);

    private static string Section(string field, string section, bool multiLine, params string[] groups) =>
        $"Field {field}\n{section}\n{string.Join(multiLine ? "\n" : " ", groups)}\nEnd-{section}\nEnd-Field";

    // The line of the group at index group of a body that Section builds as the program's first block.
    private static int Line(bool multiLine, int group) => multiLine ? FirstBodyLine + group : FirstBodyLine;

    // Every identifier of the cases, in stored casing, null unless assigned here.
    private static IReadOnlyDictionary<string, object?> Values(params (string Name, object? Value)[] assignments)
    {
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (string name in Identifiers)
        {
            values.Add(name, null);
        }

        foreach ((string name, object? value) in assignments)
        {
            Assert.True(values.ContainsKey(name), $"{name} is not one of the identifiers the cases send.");
            values[name] = value;
        }

        return values;
    }

    private static Diagnostic Warning(int line, string command, string message) =>
        new(DiagnosticSeverity.Warning, Form, line, command, message);

    // The enabled and disabled fields in first-occurrence order, and no other effect.
    private static void AssertEffects(FieldEventResponse response, string[] enabled, string[] disabled)
    {
        Assert.Equal(enabled, response.Enabled);
        Assert.Equal(disabled, response.Disabled);
        Assert.Empty(response.Cleared);
        Assert.Empty(response.Assigned);
        Assert.Empty(response.Dialogs);
    }

    // For a program whose only block is T, Run reports the section's warnings and Analyze the same ones.
    private void AssertDiagnostics(string program, FieldEventResponse response, params Diagnostic[] expected)
    {
        Assert.Equal(expected, response.Diagnostics);
        Assert.Equal(expected, Analyze(program));
    }

    private FieldEventResponse RunAfter(string program, IReadOnlyDictionary<string, object?> values) =>
        Run(program, FieldAfter, "T", values);

    // Run never throws for a check-code problem, so every run of every case is also a no-throw check.
    private FieldEventResponse Run(
        string program,
        string eventName,
        string fieldName,
        IReadOnlyDictionary<string, object?> values)
    {
        FieldEventResponse? response = null;

        Exception? thrown = Record.Exception(
            () => response = interpreter.Run(Form, program, eventName, fieldName, values));

        Assert.Null(thrown);
        return Assert.IsType<FieldEventResponse>(response);
    }

    private IReadOnlyList<Diagnostic> Analyze(string program)
    {
        IReadOnlyList<Diagnostic>? diagnostics = null;

        Exception? thrown = Record.Exception(() => diagnostics = interpreter.Analyze(Form, program));

        Assert.Null(thrown);
        return Assert.IsAssignableFrom<IReadOnlyList<Diagnostic>>(diagnostics);
    }
}

