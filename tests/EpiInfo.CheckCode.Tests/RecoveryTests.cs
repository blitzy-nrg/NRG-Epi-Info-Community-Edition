using EpiInfo.CheckCode.Parsing;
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
    [InlineData(false, "http://x.y/z")]
    [InlineData(true, "http://x.y/z")]
    [InlineData(false, "HTTP://x.y/z")]
    [InlineData(false, "http://\"x\"")]
    public void ExecuteUrlIsSkippedWithoutLosingTheFollowingCommand(bool multiLine, string url)
    {
        string program = Program(multiLine, $"EXECUTE {url}", "ENABLE A");

        FieldEventResponse response = RunAfter(program, Values());

        AssertEffects(response, enabled: ["A"], disabled: []);
        AssertDiagnostics(
            program,
            response,
            Warning(FirstBodyLine, "EXECUTE", "Command EXECUTE is not supported and was skipped."));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void ExecuteFileIsSkippedWithoutLosingTheFollowingCommand(bool multiLine, bool quoted)
    {
        const string path = @"C:\Reports\GEOCODE Addr, Lat, Lon draft.exe";
        string operand = quoted ? $"'{path}'" : path;
        string program = Program(multiLine, $"EXECUTE {operand}", "ENABLE W");

        FieldEventResponse response = RunAfter(program, Values());

        AssertEffects(response, enabled: ["W"], disabled: []);
        AssertDiagnostics(
            program,
            response,
            Warning(FirstBodyLine, "EXECUTE", "Command EXECUTE is not supported and was skipped."));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void UnsupportedFileOperandIsReportedWithoutExposingThePath(bool multiLine, bool quoted)
    {
        const string path = @"C:\Reports\private draft.exe";
        string operand = quoted ? $"'{path}'" : path;
        string program = Program(multiLine, $"ASSIGN X = {operand}", "ENABLE W");

        FieldEventResponse response = RunAfter(program, Values());

        AssertEffects(response, enabled: ["W"], disabled: []);
        AssertDiagnostics(
            program,
            response,
            Warning(FirstBodyLine, "file path", "file path is not supported; the statement was skipped."));
        Assert.All(response.Diagnostics.Concat(Analyze(program)), diagnostic =>
        {
            Assert.DoesNotContain(path, diagnostic.Command, StringComparison.Ordinal);
            Assert.DoesNotContain(path, diagnostic.Message, StringComparison.Ordinal);
        });
    }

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

    [Theory]
    [InlineData(false, "A")]
    [InlineData(true, "A")]
    [InlineData(false, "A DisplayList B C")]
    [InlineData(true, "A DisplayList B C")]
    [InlineData(false, "Grid[1, B]")]
    [InlineData(true, "Grid[1, B]")]
    [InlineData(false, "Grid[1, 2]")]
    [InlineData(true, "Grid[1, 2]")]
    [InlineData(false, "A DISPLAYLIST Grid[1, \"B\"]")]
    [InlineData(true, "A DISPLAYLIST Grid[1, \"B\"]")]
    [InlineData(false, "[Lookup Key] Grid[1, Col] DisplayList [ALWAYS] [Other Grid][#1A, [Column Name]]")]
    [InlineData(true, "[Lookup Key] Grid[1, Col] DisplayList [ALWAYS] [Other Grid][#1A, [Column Name]]")]
    public void AutoSearchAlwaysModifierIsSkippedWithItsCommand(bool multiLine, string operands)
    {
        string program = Program(multiLine, "AUTOSEARCH", operands, "ALWAYS", "ENABLE W");

        FieldEventResponse response = RunAfter(program, Values());

        AssertEffects(response, enabled: ["W"], disabled: []);
        AssertDiagnostics(
            program,
            response,
            Warning(Line(multiLine, 0), "AUTOSEARCH", "Command AUTOSEARCH is not supported and was skipped."));
    }

    [Theory]
    [InlineData(false, "A")]
    [InlineData(true, "A")]
    [InlineData(false, "Grid[1, B]")]
    [InlineData(true, "Grid[1, B]")]
    [InlineData(false, "Grid[1, 2]")]
    [InlineData(true, "Grid[1, 2]")]
    [InlineData(false, "A DISPLAYLIST Grid[1, \"B\"]")]
    [InlineData(true, "A DISPLAYLIST Grid[1, \"B\"]")]
    public void AutoSearchAlwaysModifierLeavesTheSupportedIfIntact(bool multiLine, string operands)
    {
        string program = Program(multiLine, "IF A = B THEN", $"AUTOSEARCH {operands}", "ALWAYS", "ENABLE W", "END-IF");

        FieldEventResponse response = RunAfter(program, Values());

        AssertEffects(response, enabled: ["W"], disabled: []);
        AssertDiagnostics(program, response, CommandWarning(Line(multiLine, 1), "AUTOSEARCH"));
    }

    [Theory]
    [InlineData(false, "AUTOSEARCH A", false)]
    [InlineData(true, "AUTOSEARCH A", false)]
    [InlineData(false, "AUTOSEARCH Grid[1, B]", false)]
    [InlineData(true, "AUTOSEARCH Grid[1, B]", false)]
    [InlineData(false, "AUTOSEARCH Grid[1, 2]", false)]
    [InlineData(true, "AUTOSEARCH Grid[1, 2]", false)]
    [InlineData(false, "AUTOSEARCH A DISPLAYLIST Grid[1, \"B\"]", false)]
    [InlineData(true, "AUTOSEARCH A DISPLAYLIST Grid[1, \"B\"]", false)]
    [InlineData(false, "AUTOSEARCH", true)]
    [InlineData(true, "AUTOSEARCH", true)]
    [InlineData(false, "AUTOSEARCH A", true)]
    [InlineData(true, "AUTOSEARCH A", true)]
    public void AutoSearchDoesNotChangeTheCloserOfASkippedIf(bool multiLine, string command, bool closedAlways)
    {
        string[] groups = closedAlways
            ? ["IF A > 1 THEN", command, "ALWAYS", "ENABLE Z", "END", "END-IF", "ENABLE W"]
            : ["IF A > 1 THEN", command, "ALWAYS", "ENABLE Z", "END-IF", "ENABLE W"];
        string program = Program(multiLine, groups);

        FieldEventResponse response = RunAfter(program, Values(("A", "5")));

        AssertEffects(response, enabled: ["W"], disabled: []);
        AssertDiagnostics(
            program,
            response,
            Warning(Line(multiLine, 0), ">", "> is not supported; the IF statement was skipped."));
    }

    [Theory]
    [InlineData(false, "AUTOSEARCH", false)]
    [InlineData(true, "AUTOSEARCH", false)]
    [InlineData(false, "AUTOSEARCH A DISPLAYLIST", false)]
    [InlineData(true, "AUTOSEARCH A DISPLAYLIST", false)]
    [InlineData(false, "AUTOSEARCH A", false)]
    [InlineData(true, "AUTOSEARCH A", false)]
    [InlineData(false, "AUTOSEARCH A", true)]
    [InlineData(true, "AUTOSEARCH A", true)]
    public void AutoSearchLeavesAClosedAlwaysBlockForRecovery(bool multiLine, string command, bool insideIf)
    {
        string program = insideIf
            ? Program(multiLine, "IF A = B THEN", command, "ALWAYS", "ENABLE Z", "END", "ENABLE W", "END-IF")
            : Program(multiLine, command, "ALWAYS", "ENABLE Z", "END", "ENABLE W");
        int autoSearchGroup = insideIf ? 1 : 0;

        FieldEventResponse response = RunAfter(program, Values());

        AssertEffects(response, enabled: ["W"], disabled: []);
        AssertDiagnostics(
            program,
            response,
            CommandWarning(Line(multiLine, autoSearchGroup), "AUTOSEARCH"),
            CommandWarning(Line(multiLine, autoSearchGroup + 1), "ALWAYS"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EndIfLeavesTheOuterAlwaysBlockForItsOwnEnd(bool multiLine)
    {
        string program = Program(
            multiLine, "AUTOSEARCH A", "ALWAYS", "IF A = B THEN", "AUTOSEARCH B", "ALWAYS", "ENABLE Z", "END-IF",
            "ENABLE Y", "END", "ENABLE W");

        FieldEventResponse response = RunAfter(program, Values());

        AssertEffects(response, enabled: ["W"], disabled: []);
        AssertDiagnostics(
            program, response, CommandWarning(Line(multiLine, 0), "AUTOSEARCH"),
            CommandWarning(Line(multiLine, 1), "ALWAYS"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BareEndClosesTheInnerIfRatherThanTheAutoSearchModifier(bool multiLine)
    {
        string program = Program(multiLine, "AUTOSEARCH A", "ALWAYS", "IF A = B THEN", "ENABLE Z", "END", "ENABLE W");

        FieldEventResponse response = RunAfter(program, Values());

        AssertEffects(response, enabled: ["W"], disabled: []);
        AssertDiagnostics(program, response, CommandWarning(FirstBodyLine, "AUTOSEARCH"),
            Warning(Line(multiLine, 2), "END", BareEndMessage));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BareEndInTheNextSectionDoesNotCloseAnAutoSearchModifier(bool multiLine)
    {
        string afterBody = string.Join(multiLine ? "\n" : " ", "AUTOSEARCH A", "ALWAYS", "ENABLE W");
        string program = $"Field T\nAfter\n{afterBody}\nEnd-After\nClick\nEND\nENABLE Y\nEnd-Click\nEnd-Field";
        Diagnostic autoSearch = CommandWarning(FirstBodyLine, "AUTOSEARCH");
        Diagnostic strayEnd = SyntaxWarning(Line(multiLine, 2) + 3, "END");

        FieldEventResponse after = RunAfter(program, Values());
        FieldEventResponse click = Run(program, "FieldClick", "T", Values());

        AssertEffects(after, enabled: ["W"], disabled: []);
        Assert.Equal(autoSearch, Assert.Single(after.Diagnostics));
        AssertEffects(click, enabled: ["Y"], disabled: []);
        Assert.Equal(strayEnd, Assert.Single(click.Diagnostics));
        Assert.Equal(new[] { autoSearch, strayEnd }, Analyze(program));
    }

    [Theory]
    [InlineData(false, "WAITFOREXIT", "\"x.exe\"")]
    [InlineData(true, "WAITFOREXIT", "\"x.exe\"")]
    [InlineData(false, "NOWAITFOREXIT", "\"x.exe\"")]
    [InlineData(true, "NOWAITFOREXIT", "\"x.exe\"")]
    [InlineData(false, "WAITFOREXIT", "http://example.invalid/download")]
    [InlineData(true, "WAITFOREXIT", "http://example.invalid/download")]
    public void ExecuteWaitModifierIsSkippedWithItsCommand(bool multiLine, string modifier, string operand)
    {
        string program = Program(multiLine, "EXECUTE", modifier, operand, "ENABLE W");

        FieldEventResponse response = RunAfter(program, Values());

        AssertEffects(response, enabled: ["W"], disabled: []);
        AssertDiagnostics(
            program,
            response,
            Warning(Line(multiLine, 0), "EXECUTE", "Command EXECUTE is not supported and was skipped."));
    }

    private static readonly (bool MultiLine, bool InsideIf)[] BoundaryLayouts =
        [(false, false), (true, false), (false, true), (true, true)];

    [Theory]
    [InlineData("ENABLE", "X = \"v\"", "X")]
    [InlineData("DISABLE", "X = \"v\"", "X")]
    [InlineData("CLEAR", "X = \"v\"", "X")]
    [InlineData("ENABLE", "X.Y = \"v\"", "X")]
    [InlineData("ENABLE", "Grid[1, 2] = \"v\"", "Grid")]
    [InlineData("DISABLE", "X.Y = \"v\"", "X")]
    [InlineData("CLEAR", "X.Y.Z = \"v\"", "X")]
    [InlineData("CLEAR", "X.Grid[#1A, \"column\"] = \"v\"", "X")]
    [InlineData("ENABLE", "FOO (\"b\")", "FOO")]
    [InlineData("DISABLE", "FOO (\"b\")", "FOO")]
    [InlineData("CLEAR", "FOO (\"b\")", "FOO")]
    public void FieldListStopsBeforeAnIdentifierLedStatement(string command, string following, string warningCommand)
    {
        foreach ((bool multiLine, bool insideIf) in BoundaryLayouts)
        {
            string next = command == "DISABLE" ? "ENABLE W" : "DISABLE W";
            string program = BoundaryProgram(multiLine, insideIf, $"{command} A", following, next);

            FieldEventResponse response = RunAfter(program, Values());

            Assert.Equal(command switch { "ENABLE" => ["A"], "DISABLE" => ["W"], _ => Array.Empty<string>() },
                response.Enabled);
            Assert.Equal(command == "DISABLE" ? new[] { "A" } : ["W"], response.Disabled);
            Assert.Equal(command == "CLEAR" ? new[] { "A" } : [], response.Cleared);
            Assert.Empty(response.Assigned);
            Assert.Empty(response.Dialogs);
            AssertDiagnostics(program, response, CommandWarning(Line(multiLine, insideIf ? 2 : 1), warningCommand));
        }
    }

    [Theory]
    [InlineData("ENABLE A Grid[1, 2]", "[")]
    [InlineData("ENABLE A Grid[1, (-)] = \"v\"", "[")]
    [InlineData("ENABLE Grid[1, 2] = \"v\"", "[")]
    [InlineData("ENABLE A X.Y", ".")]
    public void QualifiersInFieldOperandsDoNotStartASeparateAssignment(string statement, string qualifier)
    {
        foreach ((bool multiLine, bool insideIf) in BoundaryLayouts)
        {
            string program = BoundaryProgram(multiLine, insideIf, statement, "DISABLE W");

            FieldEventResponse response = RunAfter(program, Values());

            AssertEffects(response, enabled: [], disabled: ["W"]);
            AssertDiagnostics(program, response, SyntaxWarning(Line(multiLine, insideIf ? 1 : 0), qualifier));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EqualsAfterTheFirstFieldIsMalformedRatherThanASeparateAssignment(bool multiLine)
    {
        string program = Program(multiLine, "ENABLE X", "= 1", "DISABLE C");

        FieldEventResponse response = RunAfter(program, Values());

        AssertEffects(response, enabled: [], disabled: ["C"]);
        AssertDiagnostics(program, response, Warning(Line(multiLine, 1), "=", "Unsupported syntax near '='."));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FieldListContinuesAcrossWhitespaceWithoutAnAssignmentBoundary(bool multiLine)
    {
        string program = Program(multiLine, "ENABLE W", "FOO A");
        var values = new Dictionary<string, object?>(Values()) { ["FOO"] = null };

        FieldEventResponse response = RunAfter(program, values);

        AssertEffects(response, enabled: ["W", "FOO", "A"], disabled: []);
        AssertDiagnostics(program, response);
    }

    public static TheoryData<string, object?, bool, bool> AssignmentBoundaries
    {
        get
        {
            var cases = new TheoryData<string, object?, bool, bool>();
            (string Text, object? Expected)[] operands =
                [("\"a\"", "a"), ("A", "sample"), ("(.)", null), ("(-)", false), ("YEARS(B, C)", 1), ("EPIWEEK(B)", 1)];
            foreach ((string text, object? expected) in operands)
            {
                foreach (bool multiLine in new[] { false, true })
                {
                    cases.Add(text, expected, multiLine, false);
                    cases.Add(text, expected, multiLine, true);
                }
            }

            return cases;
        }
    }

    [Theory]
    [MemberData(nameof(AssignmentBoundaries))]
    public void CompleteAssignIsKeptBeforeAnIdentifierLedStatement(
        string operand, object? assigned, bool multiLine, bool simpleAssignment)
    {
        string command = simpleAssignment ? "Q" : "FOO";
        string following = simpleAssignment ? "Q = \"q\"" : "FOO B";
        string program = Program(multiLine, $"ASSIGN X = {operand}", following, "ENABLE W");
        var values = new Dictionary<string, object?>(Values(
            ("A", "sample"), ("B", new DateTime(2011, 1, 2)), ("C", new DateTime(2012, 1, 2))))
        { ["Q"] = null };

        FieldEventResponse response = RunAfter(program, values);

        Assert.Equal(new KeyValuePair<string, object?>("X", assigned), Assert.Single(response.Assigned));
        Assert.Equal(new[] { "W" }, response.Enabled);
        AssertDiagnostics(program, response, CommandWarning(Line(multiLine, 1), command));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnknownCommandDoesNotDiscardAnAssignmentInsideASupportedIf(bool multiLine)
    {
        string program = Program(multiLine, "IF A = \"1\" THEN", "ASSIGN X = \"a\"", "FOO B", "ENABLE C", "END-IF");

        FieldEventResponse response = RunAfter(program, Values(("A", "1")));

        Assert.Equal(new KeyValuePair<string, object?>("X", "a"), Assert.Single(response.Assigned));
        Assert.Equal(new[] { "C" }, response.Enabled);
        AssertDiagnostics(program, response, CommandWarning(Line(multiLine, 2), "FOO"));
    }

    [Theory]
    [InlineData(null, "X = \"v\"", "X")]
    [InlineData(null, "X.Y = \"v\"", "X")]
    [InlineData(null, "Grid[1, B] = \"v\"", "Grid")]
    [InlineData("t", "FOO B", "FOO")]
    [InlineData("t", "FOO (\"b\")", "FOO")]
    [InlineData("t", "X = \"v\"", "X")]
    public void CompleteDialogIsKeptBeforeAnIdentifierLedStatement(string? title, string following, string command)
    {
        foreach ((bool multiLine, bool insideIf) in BoundaryLayouts)
        {
            string dialog = title is null ? "DIALOG \"m\"" : $"DIALOG \"m\" TITLETEXT = \"{title}\"";
            string program = BoundaryProgram(multiLine, insideIf, dialog, following, "ENABLE W");

            FieldEventResponse response = RunAfter(program, Values());

            Assert.Equal(new DialogMessage("m", title), Assert.Single(response.Dialogs));
            Assert.Equal(new[] { "W" }, response.Enabled);
            Assert.Empty(response.Disabled);
            Assert.Empty(response.Cleared);
            Assert.Empty(response.Assigned);
            AssertDiagnostics(program, response, CommandWarning(Line(multiLine, insideIf ? 2 : 1), command));
        }
    }

    [Theory]
    [InlineData("FOO B", "FOO")]
    [InlineData("X = \"v\"", "X")]
    [InlineData("FOO (\"b\")", "FOO")]
    public void CompleteGeocodeRetainsItsInfoBeforeAnIdentifierLedStatement(string following, string command)
    {
        foreach ((bool multiLine, bool insideIf) in BoundaryLayouts)
        {
            string program = BoundaryProgram(multiLine, insideIf, "GEOCODE Addr, Lat, Lon", following, "ENABLE W");
            int group = insideIf ? 1 : 0;
            Diagnostic info = new(DiagnosticSeverity.Info, Form, Line(multiLine, group), "GEOCODE",
                "GEOCODE is not run; the statement was skipped.");
            Diagnostic warning = CommandWarning(Line(multiLine, group + 1), command);

            FieldEventResponse response = RunAfter(program, Values());

            AssertEffects(response, enabled: ["W"], disabled: []);
            Assert.Equal(new[] { warning, info }, response.Diagnostics);
            Assert.Equal(new[] { info, warning }, Analyze(program));
        }
    }

    [Theory]
    [InlineData("FOO (\"b\")", "FOO")]
    [InlineData("Round(B)", "Round")]
    public void ParenthesizedUnknownCommandAfterACompleteAssignmentIsSkippedSeparately(string following, string command)
    {
        foreach ((bool multiLine, bool insideIf) in BoundaryLayouts)
        {
            string program = BoundaryProgram(multiLine, insideIf, "ASSIGN X = \"a\"", following, "ENABLE W");

            FieldEventResponse response = RunAfter(program, Values());

            Assert.Equal(new KeyValuePair<string, object?>("X", "a"), Assert.Single(response.Assigned));
            Assert.Equal(new[] { "W" }, response.Enabled);
            Assert.Empty(response.Disabled);
            Assert.Empty(response.Cleared);
            Assert.Empty(response.Dialogs);
            AssertDiagnostics(program, response, CommandWarning(Line(multiLine, insideIf ? 2 : 1), command));
        }
    }

    [Theory]
    [InlineData("ASSIGN X =")]
    [InlineData("ENABLE")]
    public void ParenthesizedCallInOperandPositionRejectsItsStatement(string incompleteStatement)
    {
        foreach ((bool multiLine, bool insideIf) in BoundaryLayouts)
        {
            string program = BoundaryProgram(multiLine, insideIf, incompleteStatement, "FOO (\"b\")", "ENABLE W");

            FieldEventResponse response = RunAfter(program, Values());

            AssertEffects(response, enabled: ["W"], disabled: []);
            AssertDiagnostics(program, response, Warning(Line(multiLine, insideIf ? 2 : 1), "FOO",
                "FOO is not supported; the statement was skipped."));
        }
    }

    [Theory]
    [InlineData("ASSIGN X = A")]
    [InlineData("DIALOG \"m\" TITLETEXT = \"t\"")]
    [InlineData("GEOCODE Addr, Lat, Lon")]
    public void BracketedTokenWithoutEqualsIsRejectedAsQualifierSyntax(string statement)
    {
        foreach ((bool multiLine, bool insideIf) in BoundaryLayouts)
        {
            string program = multiLine
                ? BoundaryProgram(multiLine, insideIf, statement, "[B]", "ENABLE W")
                : BoundaryProgram(multiLine, insideIf, statement + "[B]", "ENABLE W");

            FieldEventResponse response = RunAfter(program, Values(("A", "sample")));

            AssertEffects(response, enabled: ["W"], disabled: []);
            AssertDiagnostics(program, response, SyntaxWarning(Line(multiLine, insideIf ? 2 : 1), "["));
        }
    }

    [Theory]
    [InlineData("[B]")]
    [InlineData("[B].Grid[1, C]")]
    public void BracketedAssignmentTargetKeepsThePreviousAssignment(string target)
    {
        foreach ((bool multiLine, bool insideIf) in BoundaryLayouts)
        {
            string program = BoundaryProgram(multiLine, insideIf, "ASSIGN X = A", $"{target} = \"v\"", "ENABLE W");

            FieldEventResponse response = RunAfter(program, Values(("A", "sample")));

            Assert.Equal(new KeyValuePair<string, object?>("X", "sample"), Assert.Single(response.Assigned));
            Assert.Equal(new[] { "W" }, response.Enabled);
            Assert.Empty(response.Disabled);
            Assert.Empty(response.Cleared);
            Assert.Empty(response.Dialogs);
            AssertDiagnostics(program, response, CommandWarning(Line(multiLine, insideIf ? 2 : 1), "[B]"));
        }
    }

    private static string BoundaryProgram(bool multiLine, bool insideIf, params string[] groups) =>
        Program(multiLine, insideIf ? ["IF B = (.) THEN", .. groups, "END-IF"] : groups);

    [Theory]
    [InlineData(false, "ASSIGN X = \"a\"", 1, "DEFINE", "Unsupported syntax near 'DEFINE'.")]
    [InlineData(true, "ASSIGN X = \"a\"", 1, "DEFINE", "Unsupported syntax near 'DEFINE'.")]
    [InlineData(false, "HIDE B", 0, "HIDE", HideMessage)]
    [InlineData(true, "HIDE B", 0, "HIDE", HideMessage)]
    public void DefineDoesNotStartAStatementInAFieldSection(
        bool multiLine, string preceding, int warningGroup, string command, string message)
    {
        string program = Program(multiLine, preceding, "DEFINE Y = \"v\"", "ENABLE W");

        FieldEventResponse response = RunAfter(program, Values());

        AssertEffects(response, enabled: ["W"], disabled: []);
        AssertDiagnostics(program, response, Warning(Line(multiLine, warningGroup), command, message));
    }

    private static Diagnostic CommandWarning(int line, string command) =>
        Warning(line, command, $"Command {command} is not supported and was skipped.");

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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InvalidClosedStringDropsOnlyItsAssignmentAndDoesNotReachDiagnostics(bool multiLine)
    {
        string program = Program(multiLine, "ASSIGN X = \"a\0b\"", "ENABLE W");

        FieldEventResponse response = RunAfter(program, Values());

        AssertEffects(response, enabled: ["W"], disabled: []);
        AssertDiagnostics(
            program,
            response,
            Warning(FirstBodyLine, "string literal", "Unsupported syntax near 'string literal'."));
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

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void GroupedValueIsDiagnosedAndOnlyItsConstructIsSkipped(bool multiLine, bool inCondition)
    {
        string program = inCondition
            ? Program(multiLine, "IF", "(A = \"1\") THEN", "ENABLE Z", "END-IF", "ENABLE W")
            : Program(multiLine, "ASSIGN X =", "(A)", "ENABLE W");

        FieldEventResponse response = RunAfter(program, Values(("A", "1")));

        AssertEffects(response, enabled: ["W"], disabled: []);
        Diagnostic expected = inCondition
            ? Warning(FirstBodyLine, "(", "( is not supported; the IF statement was skipped.")
            : Warning(Line(multiLine, 1), "(", "( is not supported; the statement was skipped.");
        AssertDiagnostics(program, response, expected);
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

    [Theory]
    [InlineData(false, "", null, "END-IF")]
    [InlineData(true, "", null, "END-IF")]
    [InlineData(false, "/* no statement */", "ENABLE Z", "ELSE")]
    [InlineData(true, "/* no statement */", "ENABLE Z", "ELSE")]
    [InlineData(false, "ENABLE Z", "", "END-IF")]
    [InlineData(true, "ENABLE Z", "", "END-IF")]
    public void EmptyIfBranchRejectsTheIfBeforeEvaluatingItsCondition(
        bool multiLine, string thenBody, string? elseBody, string closer)
    {
        const string condition = "IF MissingField = \"1\" THEN";
        string program = elseBody is null
            ? Program(multiLine, condition, thenBody, "END-IF", "ENABLE W")
            : Program(multiLine, condition, thenBody, "ELSE", elseBody, "END-IF", "ENABLE W");

        FieldEventResponse response = RunAfter(program, Values());

        AssertEffects(response, enabled: ["W"], disabled: []);
        AssertDiagnostics(program, response, Warning(FirstBodyLine, closer, $"Unsupported syntax near '{closer}'."));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IfBranchWithOnlyARejectedStatementStillEvaluatesItsCondition(bool multiLine)
    {
        string program = Program(multiLine, "IF MissingField = \"1\" THEN", "HIDE B", "END-IF", "ENABLE W");
        Diagnostic hideWarning = Warning(Line(multiLine, 1), "HIDE", HideMessage);
        var conditionError = new Diagnostic(DiagnosticSeverity.Error, Form, FirstBodyLine, "IF",
            "Field MissingField is not on this form; the statement was skipped.");

        FieldEventResponse response = RunAfter(program, Values());

        AssertEffects(response, enabled: ["W"], disabled: []);
        Assert.Equal(new[] { hideWarning }, Analyze(program));
        Assert.Equal(new[] { hideWarning, conditionError }, response.Diagnostics);
    }

    // The THEN body is parsed first, so its warnings are kept even when the IF is abandoned. Diagnostics are ordered
    // by line, ties in the order raised: on one line HIDE comes first, over several lines the IF's warning does.
    [Theory]
    [InlineData(false, "ELSE END-IF", "END-IF", "Unsupported syntax near 'END-IF'.")]
    [InlineData(true, "ELSE END-IF", "END-IF", "Unsupported syntax near 'END-IF'.")]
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
        Assert.Empty(skipped.Diagnostics);
        AssertEffects(following, enabled: ["C"], disabled: []);
        Assert.Empty(following.Diagnostics);
        Assert.Equal(expected, Analyze(program));
    }

    [Theory]
    [InlineData(false, "A.B", ".", true)]
    [InlineData(true, "A.B", ".", true)]
    [InlineData(false, "A.B", ".", false)]
    [InlineData(true, "A.B", ".", false)]
    [InlineData(false, "A.1", "number literal", true)]
    [InlineData(true, "A.1", "number literal", true)]
    [InlineData(false, "A[1, B]", "[", true)]
    [InlineData(true, "A[1, B]", "[", true)]
    [InlineData(false, "A[B]", "[", true)]
    [InlineData(true, "A[B]", "[", true)]
    [InlineData(false, "ENABLE", "ENABLE", true)]
    [InlineData(true, "ENABLE", "ENABLE", true)]
    public void MalformedFieldHeaderDoesNotBindToTheFollowingField(
        bool multiLine, string header, string command, bool hasEndField)
    {
        string separator = multiLine ? "\n" : " ";
        string invalid = string.Join(separator, $"FIELD {header}", "AFTER", "ENABLE Z", "END-AFTER");
        if (hasEndField)
        {
            invalid += separator + "END-FIELD";
        }

        string valid = string.Join(separator, "FIELD A", "AFTER", "ENABLE W", "END-AFTER", "END-FIELD");
        string program = invalid + separator + valid;
        FieldEventResponse response = Run(program, FieldAfter, "A", Values());

        AssertEffects(response, enabled: ["W"], disabled: []);
        Assert.Empty(response.Diagnostics);
        Assert.Equal(SyntaxWarning(1, command), Assert.Single(Analyze(program)));
        Assert.Equal(
            new CheckCodeBlock("A", "After", multiLine ? (hasEndField ? 7 : 6) : 1),
            Assert.Single(interpreter.ListBlocks(program)));
        Assert.Single(Parser.Parse(program).FieldBlocks);
    }

    [Theory]
    [InlineData(false, "Extra", false, false)]
    [InlineData(true, "Extra", false, false)]
    [InlineData(false, "junk", true, false)]
    [InlineData(true, "junk", true, false)]
    [InlineData(false, "junk", true, true)]
    [InlineData(true, "junk", true, true)]
    public void StrayFieldTokenDiscardsTheBlockAndKeepsPriorWarnings(
        bool multiLine, string command, bool afterSection, bool missingEndField)
    {
        var groups = new List<string> { "FIELD A" };
        var warnings = new List<Diagnostic>();
        if (afterSection)
        {
            groups.Add("AFTER");
            if (missingEndField)
            {
                warnings.Add(Warning(multiLine ? groups.Count + 1 : 1, "HIDE", HideMessage));
                groups.Add("HIDE C");
            }

            groups.AddRange(["ENABLE Z", "END-AFTER"]);
        }

        warnings.Add(SyntaxWarning(multiLine ? groups.Count + 1 : 1, command));
        groups.Add(command);
        if (!afterSection)
        {
            groups.AddRange(["AFTER", "ENABLE Z", "END-AFTER"]);
        }

        if (!missingEndField)
        {
            groups.Add("END-FIELD");
        }

        groups.Add("FIELD A");
        int followingLine = multiLine ? groups.Count + 1 : 1;
        groups.AddRange(["AFTER", "ENABLE W", "END-AFTER", "END-FIELD"]);
        string program = string.Join(multiLine ? "\n" : " ", groups);

        FieldEventResponse response = Run(program, FieldAfter, "A", Values());

        AssertEffects(response, enabled: ["W"], disabled: []);
        Assert.Empty(response.Diagnostics);
        Assert.Equal(warnings.ToArray(), Analyze(program));
        Assert.Equal(new CheckCodeBlock("A", "After", followingLine), Assert.Single(interpreter.ListBlocks(program)));
        Assert.Single(Parser.Parse(program).FieldBlocks);
    }

    [Theory]
    [InlineData(false, "After", new[] { "Before" }, true, false)]
    [InlineData(true, "After", new[] { "Before" }, true, false)]
    [InlineData(false, "Click", new[] { "After", "Before" }, true, false)]
    [InlineData(true, "Click", new[] { "After", "Before" }, true, false)]
    [InlineData(false, "After", new[] { "After" }, true, true)]
    [InlineData(true, "After", new[] { "After" }, true, true)]
    [InlineData(false, "After", new[] { "Before" }, false, true)]
    [InlineData(true, "After", new[] { "Before" }, false, true)]
    public void RejectedSectionDoesNotRunOrConsumeTheNextSectionOrField(
        bool multiLine, string first, string[] rejected, bool closeRejected, bool includeClick)
    {
        var groups = new List<string> { "FIELD T", first, "ENABLE A", $"END-{first}" };
        var warnings = new List<Diagnostic>();
        var expectedBlocks = new List<CheckCodeBlock> { new("T", first, multiLine ? 2 : 1) };
        foreach (string section in rejected)
        {
            warnings.Add(SyntaxWarning(multiLine ? groups.Count + 1 : 1, section.ToUpperInvariant()));
            groups.Add(section);
            groups.Add("ENABLE B");
            if (closeRejected)
            {
                groups.Add($"END-{section}");
            }
        }

        if (includeClick)
        {
            expectedBlocks.Add(new CheckCodeBlock("T", "Click", multiLine ? groups.Count + 1 : 1));
            groups.AddRange(["CLICK", "ENABLE C", "END-CLICK"]);
        }

        groups.AddRange(["END-FIELD", "FIELD U"]);
        expectedBlocks.Add(new CheckCodeBlock("U", "After", multiLine ? groups.Count + 1 : 1));
        groups.AddRange(["AFTER", "ENABLE W", "END-AFTER", "END-FIELD"]);
        string program = string.Join(multiLine ? "\n" : " ", groups);

        foreach (string section in new[] { "Before", "After", "Click" })
        {
            string[] enabled = section == first ? ["A"] : section == "Click" && includeClick ? ["C"] : [];
            FieldEventResponse response = Run(program, "Field" + section, "T", Values());
            AssertEffects(response, enabled, disabled: []);
            Assert.Empty(response.Diagnostics);
        }

        FieldEventResponse following = Run(program, FieldAfter, "U", Values());
        AssertEffects(following, enabled: ["W"], disabled: []);
        Assert.Empty(following.Diagnostics);
        Assert.Equal(warnings.ToArray(), Analyze(program));
        Assert.Equal(expectedBlocks.ToArray(), interpreter.ListBlocks(program));
    }

    [Theory]
    [InlineData(false, "AFTER", null, "BEFORE", 1)]
    [InlineData(true, "AFTER", null, "BEFORE", 1)]
    [InlineData(false, "CLICK", "END-AFTER", "AFTER", 1)]
    [InlineData(true, "CLICK", "END-AFTER", "AFTER", 1)]
    [InlineData(false, "AFTER", null, "BEFORE", 2)]
    [InlineData(true, "AFTER", null, "BEFORE", 2)]
    public void RejectedSectionStillDeterminesTheOrderOfLaterSections(
        bool multiLine, string first, string? mismatchedEnd, string rejected, int rejectedCount)
    {
        var groups = new List<string> { "FIELD A", first, "ENABLE Z" };
        var warnings = new List<Diagnostic>();
        if (mismatchedEnd is not null)
        {
            warnings.Add(SyntaxWarning(multiLine ? groups.Count + 1 : 1, mismatchedEnd));
            groups.Add(mismatchedEnd);
        }

        for (int i = 0; i < rejectedCount; i++)
        {
            warnings.Add(SyntaxWarning(multiLine ? groups.Count + 1 : 1, rejected));
            groups.AddRange([rejected, "ENABLE W", $"END-{rejected}"]);
        }

        groups.AddRange(["END-FIELD", "FIELD B"]);
        int followingLine = multiLine ? groups.Count + 1 : 1;
        groups.AddRange(["AFTER", "ENABLE V", "END-AFTER", "END-FIELD"]);
        string program = string.Join(multiLine ? "\n" : " ", groups);
        var values = new Dictionary<string, object?>(Values()) { ["V"] = null };

        foreach (string eventName in new[] { "FieldBefore", FieldAfter, "FieldClick" })
        {
            FieldEventResponse skipped = Run(program, eventName, "A", values);
            AssertEffects(skipped, enabled: [], disabled: []);
            Assert.Empty(skipped.Diagnostics);
        }

        FieldEventResponse following = Run(program, FieldAfter, "B", values);
        AssertEffects(following, enabled: ["V"], disabled: []);
        Assert.Empty(following.Diagnostics);
        Assert.Equal(warnings.ToArray(), Analyze(program));
        Assert.Equal(new CheckCodeBlock("B", "After", followingLine), Assert.Single(interpreter.ListBlocks(program)));
    }

    [Theory]
    [InlineData(false, "END-FIELD", 0, 6)]
    [InlineData(true, "END-FIELD", 0, 6)]
    [InlineData(false, "END-BEFORE", 5, 10)]
    [InlineData(true, "END-BEFORE", 5, 10)]
    [InlineData(false, "CLICK", 4, 9)]
    [InlineData(true, "CLICK", 4, 9)]
    public void MissingOrMismatchedSectionTerminatorRejectsOnlyThatSection(
        bool multiLine, string boundary, int clickLine, int followingLine)
    {
        var groups = new List<string> { "Field T", "After", "ENABLE A" };
        if (boundary == "END-BEFORE")
        {
            groups.Add("End-Before");
        }

        if (clickLine != 0)
        {
            groups.AddRange(["Click", "ENABLE C", "End-Click"]);
        }

        groups.AddRange(["End-Field", "Field U", "After", "ENABLE W", "End-After", "End-Field"]);
        string program = string.Join(multiLine ? "\n" : " ", groups);

        FieldEventResponse rejected = RunAfter(program, Values());
        FieldEventResponse following = Run(program, FieldAfter, "U", Values());
        AssertEffects(rejected, enabled: [], disabled: []);
        Assert.Empty(rejected.Diagnostics);
        AssertEffects(following, enabled: ["W"], disabled: []);
        Assert.Empty(following.Diagnostics);
        Assert.Equal(SyntaxWarning(multiLine ? 4 : 1, boundary), Assert.Single(Analyze(program)));

        CheckCodeBlock followingBlock = new("U", "After", multiLine ? followingLine : 1);
        if (clickLine != 0)
        {
            FieldEventResponse click = Run(program, "FieldClick", "T", Values());
            AssertEffects(click, enabled: ["C"], disabled: []);
            Assert.Empty(click.Diagnostics);
            Assert.Equal(
                new[] { new CheckCodeBlock("T", "Click", multiLine ? clickLine : 1), followingBlock },
                interpreter.ListBlocks(program));
        }
        else
        {
            Assert.Equal(followingBlock, Assert.Single(interpreter.ListBlocks(program)));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void MissingEndFieldRejectsAllSectionsAndKeepsTheirWarnings(bool multiLine, bool hasFollowingField)
    {
        string separator = multiLine ? "\n" : " ";
        string program = string.Join(
            separator, "FIELD T", "BEFORE", "ENABLE B", "END-BEFORE", "AFTER", "HIDE C", "ENABLE A", "END-AFTER");
        if (hasFollowingField)
        {
            program += separator + string.Join(separator, "FIELD U", "AFTER", "ENABLE W", "END-AFTER", "END-FIELD");
        }

        FieldEventResponse before = Run(program, "FieldBefore", "T", Values());
        FieldEventResponse after = RunAfter(program, Values());
        AssertEffects(before, enabled: [], disabled: []);
        AssertEffects(after, enabled: [], disabled: []);
        Assert.Empty(before.Diagnostics);
        Assert.Empty(after.Diagnostics);
        string boundary = hasFollowingField ? "FIELD" : "end of program";
        int boundaryLine = hasFollowingField ? 9 : 8;
        Assert.Equal(
            new[] { Warning(multiLine ? 6 : 1, "HIDE", HideMessage), SyntaxWarning(multiLine ? boundaryLine : 1, boundary) },
            Analyze(program));

        if (hasFollowingField)
        {
            FieldEventResponse following = Run(program, FieldAfter, "U", Values());
            AssertEffects(following, enabled: ["W"], disabled: []);
            Assert.Empty(following.Diagnostics);
            Assert.Equal(new CheckCodeBlock("U", "After", multiLine ? 10 : 1), Assert.Single(interpreter.ListBlocks(program)));
        }
        else
        {
            Assert.Empty(interpreter.ListBlocks(program));
        }
    }

    private static Diagnostic SyntaxWarning(int line, string command) =>
        Warning(line, command, $"Unsupported syntax near '{command}'.");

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

    public static TheoryData<string, int, int, string?, string?> UnsupportedBlockFrames
    {
        get
        {
            const string following = "FIELD T AFTER ENABLE W END-AFTER END-FIELD";
            (string Block, int WarningLine, string? Command, string? Message)[] cases =
            [
                ("PAGE P\nBEFORE\nEND-PAGE", 3, "END-PAGE", null),
                ("RECORD\nCLICK\nEND-CLICK\nEND-RECORD", 2, "CLICK", null),
                ("PAGE P\nAFTER\nEND-AFTER\nBEFORE\nEND-BEFORE\nEND-PAGE", 4, "BEFORE", null),
                ("SUB S\nBEFORE\nEND-BEFORE\nEND-SUB", 2, "BEFORE", null),
                ("DEFINEVARIABLES\nBEFORE\nEND-BEFORE\nEND-DEFINEVARIABLES", 2, "BEFORE", null),
                ("PAGE P\nBEFORE\nEND-BEFORE\nBEFORE\nEND-BEFORE\nEND-PAGE", 4, "BEFORE", null),
                ("VIEW\nEND-BEFORE\nEND-VIEW", 2, "END-BEFORE", null),
                ("FORM\nAFTER\nEND-BEFORE\nEND-FORM", 3, "END-BEFORE", null),
                ("PAGE P\nBEFORE\nAFTER\nEND-AFTER\nEND-PAGE", 3, "AFTER", null),
                ("PAGE P\nBEFORE", 3, "FIELD", null),
                ("PAGE P\nBEFORE\nEND-BEFORE\nAFTER\nEND-AFTER\nEND-PAGE", 0, null, null),
                ("RECORD\nBEFORE\nEND-BEFORE\nEND-RECORD", 0, null, null),
                ("VIEW\nEND-VIEW", 0, null, null),
                ("FORM\nAFTER\nEND-AFTER\nEND-FORM", 0, null, null),
                ("SUB S\nEND-SUB", 0, null, null),
                ("DEFINEVARIABLES\nEND-DEFINEVARIABLES", 0, null, null),
                ("PAGE P\nEND-PAGE", 0, null, null),
                ("RECORD\nCLICK\nENABLE Z\nEND-CLICK\nEND-RECORD", 1, "RECORD", "Record blocks are not run."),
                ("PAGE P\nBEFORE\nENABLE Z\nEND-PAGE", 1, "PAGE", "Page blocks are not run."),
            ];

            var data = new TheoryData<string, int, int, string?, string?>();
            foreach ((string block, int warningLine, string? command, string? message) in cases)
            {
                string[] lines = block.Split('\n');
                data.Add(string.Join(' ', lines.Append(following)), 1, 1, command, message);
                data.Add(string.Join('\n', lines.Append(following)), lines.Length + 1, warningLine, command, message);
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(UnsupportedBlockFrames))]
    public void UnsupportedBlockFramingKeepsTheNextFieldRunnable(
        string program, int followingLine, int warningLine, string? command, string? message)
    {
        FieldEventResponse response = RunAfter(program, Values());

        AssertEffects(response, enabled: ["W"], disabled: []);
        Assert.Empty(response.Diagnostics);
        Assert.Equal(new CheckCodeBlock("T", "After", followingLine), Assert.Single(interpreter.ListBlocks(program)));
        IReadOnlyList<Diagnostic> diagnostics = Analyze(program);
        if (command is null)
        {
            Assert.Empty(diagnostics);
        }
        else
        {
            Diagnostic expected = message is null
                ? SyntaxWarning(warningLine, command)
                : Warning(warningLine, command, message);
            Assert.Equal(expected, Assert.Single(diagnostics));
        }
    }

    public static TheoryData<string, string, string, int> NestedUnsupportedBlocks
    {
        get
        {
            const string nested = "FIELD G AFTER ENABLE Y END-AFTER END-FIELD";
            const string following = "FIELD F AFTER ENABLE W END-AFTER END-FIELD";
            (string Command, string BlockName, string[] Lines)[] cases =
            [
                ("PAGE", "Page", ["PAGE P1", "BEFORE", "ENABLE Z", nested, "END-BEFORE", "END-PAGE"]),
                ("VIEW", "View", ["VIEW", nested, "END-VIEW"]),
                ("VIEW", "View", ["VIEW", "BEFORE", nested, "END-BEFORE", "END-VIEW"]),
                ("RECORD", "Record", ["RECORD", nested, "END-RECORD"]),
                ("RECORD", "Record", ["RECORD", "CLICK", nested, "END-CLICK", "END-RECORD"]),
                ("FORM", "Form", ["FORM", nested, "END-FORM"]),
                ("DEFINEVARIABLES", "DefineVariables", ["DEFINEVARIABLES", nested, "END-DEFINEVARIABLES"]),
                ("SUB", "Sub", ["SUB S1", nested, "END-SUB"]),
                ("PAGE", "Page", ["PAGE P1", "PAGE P2", "END-PAGE", "ENABLE Z", nested, "end-page"]),
            ];

            var data = new TheoryData<string, string, string, int>();
            foreach ((string command, string blockName, string[] lines) in cases)
            {
                data.Add(string.Join(' ', lines.Append(following)), command, blockName, 1);
                data.Add(string.Join('\n', lines.Append(following)), command, blockName, lines.Length + 1);
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(NestedUnsupportedBlocks))]
    public void MatchedUnsupportedBlockDoesNotPublishNestedFields(
        string program, string command, string blockName, int followingLine)
    {
        FieldEventResponse nested = Run(program, FieldAfter, "G", Values());
        FieldEventResponse following = Run(program, FieldAfter, "F", Values());

        AssertEffects(nested, enabled: [], disabled: []);
        Assert.Empty(nested.Diagnostics);
        AssertEffects(following, enabled: ["W"], disabled: []);
        Assert.Empty(following.Diagnostics);
        Assert.Equal(Warning(1, command, $"{blockName} blocks are not run."), Assert.Single(Analyze(program)));
        Assert.Equal(new CheckCodeBlock("F", "After", followingLine), Assert.Single(interpreter.ListBlocks(program)));
    }

    [Theory]
    [InlineData(" ", 1)]
    [InlineData("\n", 5)]
    public void UnsupportedBlockWithoutMatchingEndRecoversAtTheNextField(string separator, int followingLine)
    {
        string program = string.Join(separator,
            "PAGE P1", "BEFORE", "ENABLE Z", "END-BEFORE", "FIELD F AFTER ENABLE W END-AFTER END-FIELD");

        FieldEventResponse following = Run(program, FieldAfter, "F", Values());

        AssertEffects(following, enabled: ["W"], disabled: []);
        Assert.Empty(following.Diagnostics);
        Assert.Equal(
            new[]
            {
                Warning(1, "PAGE", "Page blocks are not run."),
                Warning(followingLine, "FIELD", "Unsupported syntax near 'FIELD'."),
            },
            Analyze(program));
        Assert.Equal(new CheckCodeBlock("F", "After", followingLine), Assert.Single(interpreter.ListBlocks(program)));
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
