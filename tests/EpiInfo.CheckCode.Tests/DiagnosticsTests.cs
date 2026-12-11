using EpiInfo.Domain.Contracts;
using Xunit;

namespace EpiInfo.CheckCode.Tests;

/// <summary>
/// Tests of the diagnostics the check-code interpreter reports through its public surface. <c>Analyze</c> reports
/// every info and warning of the whole program, <c>Run</c> reports only the warnings of the sections it executes, one
/// info per <c>GEOCODE</c> it skips there and every runtime error, and <c>ListBlocks</c> indexes accepted declared
/// sections. Every construct diagnostic carries the form, the 1-based line and the command, so no construct is ever
/// silently ignored, and no message or command ever carries a field value. A program or field event over a limit
/// instead gives one fixed warning with no line and no effects. Every case is database-free.
/// </summary>
/// <remarks>
/// <c>Analyze</c> and <c>Run</c> are called through <see cref="ICheckCodeInterpreter"/>, so the cases hold for the
/// contract the API consumes; <c>ListBlocks</c> exists only on <see cref="CheckCodeInterpreter"/>.
/// </remarks>
public sealed class DiagnosticsTests
{
    private const string Synthetic = "Synthetic";
    private const string GeocodeInfo = "GEOCODE is not run; the statement was skipped.";

    // A field value that must never reach a diagnostic message or command.
    private const string ValueSentinel = "fv-3d1c9b";

    // A synthetic program that uses only supported statements in an After and a Before section.
    private static readonly string SubsetProgram = Lines(
        "/* An edit mode permits adjustments.",
        "   Opening the preview resets its status. */",
        string.Empty,
        "Field EntryMode",
        "\tAFTER",
        "\t\tIF EntryMode = \"edit\" THEN",
        "\t\t\tENABLE Adjustment",
        "\t\tElse",
        "\t\t\tCLEAR Adjustment",
        "\t\t\tDISABLE Adjustment",
        "\t\tEnd-If",
        "\tEND-AFTER",
        "END-FIELD",
        string.Empty,
        "Field Preview",
        "\tBEFORE",
        "\t\tCLEAR PreviewStatus",
        "\tEND-BEFORE",
        "END-FIELD");

    // A synthetic program with one GEOCODE-only Click section and otherwise supported sections.
    private static readonly string MultiBlockProgram = Lines(
        "Field DisplayMode",
        "\tAFTER",
        "\t\t// Acknowledge a change to the display settings.",
        "\t\tDIALOG \"Display settings noted.\"",
        "\tEND-AFTER",
        "END-FIELD",
        string.Empty,
        "Field LocateMarker",
        "\tCLICK",
        "\t\tGEOCODE MarkerLabel, Easting, Northing",
        "\tEND-CLICK",
        "END-FIELD",
        string.Empty,
        "/* Marker controls have independent Click actions. */",
        "Field ShowMarker",
        "\tCLICK",
        "\t\tENABLE MarkerLabel",
        "\tEND-CLICK",
        "END-FIELD",
        string.Empty,
        "Field ResetMarker",
        "\tCLICK",
        "\t\tCLEAR MarkerLabel",
        "\tEND-CLICK",
        "END-FIELD",
        string.Empty,
        "Field HideMarker",
        "\tCLICK",
        "\t\tDISABLE MarkerLabel",
        "\tEND-CLICK",
        "END-FIELD");

    // One finding of each parse kind in three blocks: a warning on line 3, a GEOCODE info on line 8 and an
    // unsupported Page block opening on line 11.
    private static readonly string MixedProgram = Lines(
        "Field A",
        "\tAfter",
        "\t\tHIDE B",
        "\tEnd-After",
        "End-Field",
        "Field LocateMarker",
        "\tClick",
        "\t\tGEOCODE MarkerLabel, Easting, Northing",
        "\tEnd-Click",
        "End-Field",
        "Page [Page 1]",
        "\tBefore",
        "\t\tENABLE A",
        "\tEnd-Before",
        "End-Page");

    private static readonly Diagnostic MixedHide =
        new(DiagnosticSeverity.Warning, Synthetic, 3, "HIDE", "Command HIDE is not supported and was skipped.");

    private readonly CheckCodeInterpreter concrete = new();

    private ICheckCodeInterpreter Interpreter => concrete;

    public static TheoryData<string, string, string> UnsupportedConstructs => new()
    {
        // An unsupported command, an unsupported operator, an unsupported function and misplaced syntax inside a
        // supported statement; the operator case also carries a value that must not reach the diagnostic.
        { "HIDE ReviewPanel", "HIDE", "Command HIDE is not supported and was skipped." },
        { $"ASSIGN Other = \"{ValueSentinel}\" & \"b\"", "&", "& is not supported; the statement was skipped." },
        { "ASSIGN Other = ROUND(ReviewMode)", "ROUND", "ROUND is not supported; the statement was skipped." },
        { "ASSIGN = ReviewMode", "=", "Unsupported syntax near '='." },
        { "ASSIGN Other = 6.125e1", "number literal", "number literal is not supported; the statement was skipped." },
        { "ASSIGN Other = 2/3/1978", "date literal", "date literal is not supported; the statement was skipped." },
        { "ASSIGN Other = 8:45:12", "time literal", "time literal is not supported; the statement was skipped." },
        { "ASSIGN Other = 'q'", "character literal", "character literal is not supported; the statement was skipped." },
        { $"ASSIGN Other = http://example.test/{ValueSentinel}", "URL", "URL is not supported; the statement was skipped." },
        { $"ASSIGN Other = \"{ValueSentinel}", "string literal", "Unsupported syntax near 'string literal'." },
    };

    public static TheoryData<string, int> GeocodePrograms => new()
    {
        { MixedProgram, 8 },
        { MultiBlockProgram, 10 },
    };

    public static TheoryData<string, string> SectionsThatDoNotRun => new()
    {
        { "FieldBefore", "A" },
        { "FieldClick", "A" },
        { "FieldAfter", "LocateMarker" },
        { "FieldAfter", "Nobody" },
        { "FieldBefore", "Page 1" },
    };

    // The unsupported construct sits on line 4, between two supported statements of the same section, so each case
    // proves the form, line and command of the diagnostic and that the statements around it still run.
    [Theory]
    [MemberData(nameof(UnsupportedConstructs))]
    public void UnsupportedConstructIsReportedWithFormLineAndCommandByAnalyzeAndRun(
        string construct,
        string command,
        string message)
    {
        string program = Lines(
            "Field ReviewMode",
            "\tAfter",
            "\t\tENABLE ReviewPanel",
            "\t\t" + construct,
            "\t\tDISABLE Other",
            "\tEnd-After",
            "End-Field");
        Diagnostic expected = new(DiagnosticSeverity.Warning, Synthetic, 4, command, message);

        IReadOnlyList<Diagnostic> analysed = Interpreter.Analyze(Synthetic, program);
        FieldEventResponse response = Interpreter.Run(
            Synthetic,
            program,
            "FieldAfter",
            "ReviewMode",
            Values(("ReviewMode", "1"), ("ReviewPanel", null), ("Other", ValueSentinel)));

        Assert.Equal(new[] { expected }, analysed);
        Assert.Equal(new[] { expected }, response.Diagnostics);
        Assert.Equal(new[] { "ReviewPanel" }, response.Enabled);
        Assert.Equal(new[] { "Other" }, response.Disabled);
        Assert.Empty(response.Cleared);
        Assert.Empty(response.Assigned);
        Assert.Empty(response.Dialogs);
        AssertCarryNoValue(analysed.Concat(response.Diagnostics));
    }

    [Fact]
    public void AnalyzeReportsEveryFindingOfTheWholeProgramInLineOrder()
    {
        IReadOnlyList<Diagnostic> analysed = Interpreter.Analyze(Synthetic, MixedProgram);

        Assert.Equal(
            new[]
            {
                MixedHide,
                new Diagnostic(DiagnosticSeverity.Info, Synthetic, 8, "GEOCODE", GeocodeInfo),
                new Diagnostic(DiagnosticSeverity.Warning, Synthetic, 11, "PAGE", "Page blocks are not run."),
            },
            analysed);

        // The Page block's section is never a field section, so only the two field blocks are listed.
        Assert.Equal(
            new[] { new CheckCodeBlock("A", "After", 2), new CheckCodeBlock("LocateMarker", "Click", 7) },
            concrete.ListBlocks(MixedProgram));
    }

    [Theory]
    [InlineData("Field T\nAfter\nIF A > \"1\" THEN\nGEOCODE Addr, Lat, Lon\nEND-IF\nEnd-After\nEnd-Field", 4)]
    [InlineData("Field T\nAfter\nALWAYS\nGEOCODE Addr, Lat, Lon\nEND\nEnd-After\nEnd-Field", 4)]
    [InlineData("Page P\nAfter\nGEOCODE Addr, Lat, Lon\nEnd-After\nEnd-Page", 3)]
    [InlineData("Field T\nAfter ENABLE A End-After\nAfter\nGEOCODE Addr, Lat, Lon\nEnd-After\nEnd-Field", 4)]
    [InlineData("Field 123\nAfter\nGEOCODE Addr, Lat, Lon\nEnd-After\nEnd-Field", 3)]
    [InlineData("GEOCODE Addr, Lat, Lon", 1)]
    public void AnalyzeReportsGeocodeInSkippedSource(string program, int line)
    {
        IReadOnlyList<Diagnostic> analysed = Interpreter.Analyze(Synthetic, program);

        Assert.Equal(
            new[] { new Diagnostic(DiagnosticSeverity.Info, Synthetic, line, "GEOCODE", GeocodeInfo) },
            analysed.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Info));
    }

    [Theory]
    [InlineData("GEOCODE Addr Lat Lon")]
    [InlineData("GEOCODE Addr, Lat, Lon & X")]
    [InlineData("GEOCODE Addr.Part, Lat, Lon")]
    [InlineData("// GEOCODE Addr, Lat, Lon")]
    [InlineData("DIALOG \"GEOCODE Addr, Lat, Lon\"")]
    public void AnalyzeDoesNotReportGeocodeInfoForMalformedStatementsOrNonKeywords(string source)
    {
        string program = Lines("Page P", "After", source, "End-After", "End-Page");

        Assert.DoesNotContain(
            Interpreter.Analyze(Synthetic, program), diagnostic => diagnostic.Severity == DiagnosticSeverity.Info);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void ExecuteFileTextIsNotAGeocodeStatement(bool inPage, bool quoted)
    {
        const string path = @"C:\Reports\GEOCODE Addr, Lat, Lon draft.exe";
        string execute = quoted ? $"EXECUTE '{path}'" : $"EXECUTE {path}";
        string program = inPage
            ? Lines("Page P", "Before", execute, "End-Before", "End-Page")
            : Lines("Field T", "After", execute, "End-After", "End-Field");
        Diagnostic expected = inPage
            ? new(DiagnosticSeverity.Warning, Synthetic, 1, "PAGE", "Page blocks are not run.")
            : new(DiagnosticSeverity.Warning, Synthetic, 3, "EXECUTE", "Command EXECUTE is not supported and was skipped.");

        Assert.Equal(expected, Assert.Single(Interpreter.Analyze(Synthetic, program)));
        FieldEventResponse response = Interpreter.Run(Synthetic, program, "FieldAfter", "T", Values(("T", null)));
        if (inPage)
        {
            Assert.Empty(response.Diagnostics);
        }
        else
        {
            Assert.Equal(expected, Assert.Single(response.Diagnostics));
        }
    }

    [Fact]
    public void AnalyzeCountsGeocodesOnTheSameLineSeparatelyAndKeepsLineOrder()
    {
        string program = Lines(
            "GEOCODE Addr, Lat, Lon",
            "Field T",
            "After",
            "geocode Addr, Lat, Lon ALWAYS GEOCODE Addr, Lat, Lon END",
            "End-After",
            "End-Field");

        IReadOnlyList<Diagnostic> analysed = Interpreter.Analyze(Synthetic, program);

        Assert.Equal(analysed.OrderBy(diagnostic => diagnostic.Line), analysed);
        Assert.Equal(
            new int?[] { 1, 4, 4 },
            analysed.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Info).Select(diagnostic => diagnostic.Line));
    }

    [Fact]
    public void RunDoesNotReportGeocodeFromTheSkippedBranchOfAnUnsupportedIf()
    {
        string program = Lines(
            "Field T", "After", "IF A > \"1\" THEN", "GEOCODE Addr, Lat, Lon", "END-IF", "ENABLE A",
            "End-After", "End-Field");

        FieldEventResponse response = Interpreter.Run(Synthetic, program, "FieldAfter", "T", Values(("A", "2")));

        Assert.Equal(new[] { "A" }, response.Enabled);
        Diagnostic warning = Assert.Single(response.Diagnostics);
        Assert.Equal(
            new Diagnostic(DiagnosticSeverity.Warning, Synthetic, 3, ">", "> is not supported; the IF statement was skipped."),
            warning);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  \n\t")]
    public void NullOrBlankProgramHasNoDiagnosticNoBlockAndNoEffect(string? program)
    {
        Assert.Empty(Interpreter.Analyze(Synthetic, program));
        Assert.Empty(concrete.ListBlocks(program));
        AssertNoEffectAndNoDiagnostic(
            Interpreter.Run(Synthetic, program, "FieldAfter", "T", Values()));
    }

    [Fact]
    public void SyntheticSubsetProgramHasNoDiagnosticAndListsItsTwoBlocks()
    {
        Assert.Empty(Interpreter.Analyze(Synthetic, SubsetProgram));
        Assert.Equal(
            new[] { new CheckCodeBlock("EntryMode", "After", 5), new CheckCodeBlock("Preview", "Before", 16) },
            concrete.ListBlocks(SubsetProgram));
    }

    [Fact]
    public void SyntheticMultiBlockProgramHasOnlyTheGeocodeInfoAndListsEveryBlock()
    {
        Assert.Equal(
            new[] { new Diagnostic(DiagnosticSeverity.Info, Synthetic, 10, "GEOCODE", GeocodeInfo) },
            Interpreter.Analyze(Synthetic, MultiBlockProgram));

        Assert.Equal(
            new[]
            {
                new CheckCodeBlock("DisplayMode", "After", 2),
                new CheckCodeBlock("LocateMarker", "Click", 9),
                new CheckCodeBlock("ShowMarker", "Click", 16),
                new CheckCodeBlock("ResetMarker", "Click", 22),
                new CheckCodeBlock("HideMarker", "Click", 28),
            },
            concrete.ListBlocks(MultiBlockProgram));
    }

    [Fact]
    public void RunReportsOnlyTheWarningsOfTheExecutedSection()
    {
        FieldEventResponse response = Interpreter.Run(
            Synthetic,
            MixedProgram,
            "FieldAfter",
            "A",
            Values(
                ("A", null),
                ("B", null),
                ("MarkerLabel", ValueSentinel),
                ("Easting", null),
                ("Northing", null)));

        Assert.Equal(new[] { MixedHide }, response.Diagnostics);
        AssertNoEffect(response);
    }

    // The Click section runs, but GEOCODE is skipped with one info on its line and no other effect.
    [Theory]
    [MemberData(nameof(GeocodePrograms))]
    public void ClickOnTheGeocodeFieldReportsOneInfoAndNoEffect(string program, int line)
    {
        FieldEventResponse response = Interpreter.Run(
            Synthetic,
            program,
            "FieldClick",
            "LocateMarker",
            Values(("LocateMarker", true), ("MarkerLabel", ValueSentinel), ("Easting", 4), ("Northing", 8)));
        Diagnostic expected = new(DiagnosticSeverity.Info, Synthetic, line, "GEOCODE", GeocodeInfo);

        Assert.Equal(expected, Assert.Single(response.Diagnostics));
        Assert.Equal(
            expected,
            Assert.Single(Interpreter.Analyze(Synthetic, program), diagnostic => diagnostic.Severity == DiagnosticSeverity.Info));
        AssertNoEffect(response);
        AssertCarryNoValue(response.Diagnostics);
    }

    // A field with no section for the event, a field with no block, and the name of an unsupported Page block all
    // run nothing, so neither the warning of A's After section nor the Page block's warning is reported.
    [Theory]
    [MemberData(nameof(SectionsThatDoNotRun))]
    public void EventWithNoMatchingSectionReturnsEveryArrayEmpty(string eventName, string fieldName)
    {
        AssertNoEffectAndNoDiagnostic(
            Interpreter.Run(Synthetic, MixedProgram, eventName, fieldName, Values(("A", null), ("B", null))));
    }

    // A Boolean compared with text that is no Boolean word is a runtime error: the IF is skipped, the DISABLE before
    // it keeps its effect, and the call returns normally. Analysis sees nothing, because the error needs the values.
    [Fact]
    public void RuntimeErrorBecomesAnErrorDiagnosticThatNamesTheConstructButNoValue()
    {
        string program = Lines(
            "Field T",
            "\tAfter",
            "\t\tDISABLE X",
            "\t\tIF Flag = Txt THEN ENABLE X END-IF",
            "\tEnd-After",
            "End-Field");
        FieldEventResponse? response = null;

        Exception? thrown = Record.Exception(() => response = Interpreter.Run(
            Synthetic,
            program,
            "FieldAfter",
            "T",
            Values(("T", null), ("Flag", true), ("Txt", ValueSentinel), ("X", null))));

        Assert.Null(thrown);
        FieldEventResponse result = Assert.IsType<FieldEventResponse>(response);
        Assert.Equal(
            new[]
            {
                new Diagnostic(
                    DiagnosticSeverity.Error,
                    Synthetic,
                    4,
                    "IF",
                    "A Boolean cannot be compared with this text; the statement was skipped."),
            },
            result.Diagnostics);
        Assert.Equal(new[] { "X" }, result.Disabled);
        Assert.Empty(result.Enabled);
        AssertCarryNoValue(result.Diagnostics);
        Assert.Empty(Interpreter.Analyze(Synthetic, program));
    }

    // An identifier that names no field fails its own statement only: the error names the identifier and the
    // statement's command, never the value of any field, and the statements around it keep their effects.
    [Theory]
    [InlineData("ENABLE Nope", "ENABLE")]
    [InlineData("CLEAR Nope", "CLEAR")]
    [InlineData("ASSIGN X = Nope", "ASSIGN")]
    [InlineData("ASSIGN Nope = X", "ASSIGN")]
    [InlineData("IF Nope = \"1\" THEN ENABLE X END-IF", "IF")]
    public void UnknownIdentifierIsAnErrorThatNamesTheIdentifier(string construct, string command)
    {
        string program = Lines(
            "Field T",
            "\tAfter",
            "\t\tDISABLE Y",
            "\t\t" + construct,
            "\t\tENABLE W",
            "\tEnd-After",
            "End-Field");

        FieldEventResponse response = Interpreter.Run(
            Synthetic,
            program,
            "FieldAfter",
            "T",
            Values(("T", null), ("X", ValueSentinel), ("Y", ValueSentinel), ("W", ValueSentinel)));

        Assert.Equal(
            new[]
            {
                new Diagnostic(
                    DiagnosticSeverity.Error,
                    Synthetic,
                    4,
                    command,
                    "Field Nope is not on this form; the statement was skipped."),
            },
            response.Diagnostics);
        Assert.Equal(new[] { "Y" }, response.Disabled);
        Assert.Equal(new[] { "W" }, response.Enabled);
        Assert.Empty(response.Cleared);
        Assert.Empty(response.Assigned);
        AssertCarryNoValue(response.Diagnostics);
    }

    [Fact]
    public void ListBlocksReturnsEveryNonEmptySectionInProgramOrder()
    {
        string program = Lines(
            "Field EntryMode",
            "\tAfter",
            "\t\tENABLE Adjustment",
            "\tEnd-After",
            "End-Field",
            "Field Preview",
            "\tBefore",
            "\t\tDISABLE Adjustment",
            "\tEnd-Before",
            "End-Field",
            "Field [Reset Option]",
            "\tClick",
            "\t\tASSIGN IncludeDetails = (-)",
            "\tEnd-Click",
            "End-Field");

        Assert.Equal(
            new[]
            {
                new CheckCodeBlock("EntryMode", "After", 2),
                new CheckCodeBlock("Preview", "Before", 7),
                new CheckCodeBlock("Reset Option", "Click", 12),
            },
            concrete.ListBlocks(program));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ListBlocksIncludesExplicitEmptyAndCommentOnlySections(bool multiLine)
    {
        string program = string.Join(
            multiLine ? "\n" : " ",
            "Field EntryMode",
            "Before",
            "End-Before",
            "After",
            "ENABLE Adjustment",
            "End-After",
            "End-Field",
            "Field RefreshPreview",
            "Click",
            "/* no code yet */",
            "End-Click",
            "End-Field",
            "Field Preview End-Field");

        Assert.Empty(Interpreter.Analyze(Synthetic, program));
        AssertNoEffectAndNoDiagnostic(Interpreter.Run(Synthetic, program, "FieldBefore", "EntryMode", Values()));
        AssertNoEffectAndNoDiagnostic(Interpreter.Run(Synthetic, program, "FieldClick", "RefreshPreview", Values()));
        Assert.Equal(
            new[]
            {
                new CheckCodeBlock("EntryMode", "Before", multiLine ? 2 : 1),
                new CheckCodeBlock("EntryMode", "After", multiLine ? 4 : 1),
                new CheckCodeBlock("RefreshPreview", "Click", multiLine ? 9 : 1),
            },
            concrete.ListBlocks(program));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    public void ProgramLengthBoundaryPreventsExecutionOfATruncatedPrefix(int excess, bool blank)
    {
        const string ProgramMarker = "program-text-marker";
        string prefix = blank ? string.Empty : Lines("Field X", "After", "ENABLE X", "End-After", "End-Field", "// " + ProgramMarker);
        string program = prefix.PadRight(CheckCodeLimits.MaxProgramLength + excess);
        var diagnostics = Interpreter.Analyze(Synthetic, program);
        var blocks = concrete.ListBlocks(program);
        var response = Interpreter.Run(Synthetic, program, "FieldAfter", "X", Values(("X", null)));

        if (excess == 0)
        {
            Assert.Empty(diagnostics);
            Assert.Equal(new CheckCodeBlock("X", "After", 2), Assert.Single(blocks));
            Assert.Equal("X", Assert.Single(response.Enabled));
            Assert.Empty(response.Diagnostics);
        }
        else
        {
            var expected = new Diagnostic(DiagnosticSeverity.Warning, Synthetic, null, "CHECKCODE",
                "Check code is longer than 262144 UTF-16 code units; it was not analysed or run.");
            Assert.Equal(expected, Assert.Single(diagnostics));
            Assert.Empty(blocks);
            Assert.Equal(expected, Assert.Single(response.Diagnostics));
            AssertNoEffect(response);
            Assert.All(diagnostics.Concat(response.Diagnostics), diagnostic =>
                Assert.DoesNotContain(ProgramMarker, diagnostic.Message, StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void FindingsAndSectionsBoundaryReportsEverythingOrRejectsTheProgram(int excess)
    {
        int findings = CheckCodeLimits.MaxDiagnostics - 3 + excess;
        string program = "Field X\nAfter\n"
            + string.Concat(Enumerable.Repeat("HIDE X\n", findings))
            + "ENABLE X\nEnd-After\nEnd-Field\nField Y Before End-Before\nClick End-Click End-Field";
        var diagnostics = Interpreter.Analyze(Synthetic, program);
        var blocks = concrete.ListBlocks(program);
        var response = Interpreter.Run(Synthetic, program, "FieldAfter", "X", Values(("X", ValueSentinel)));

        if (excess == 0)
        {
            var expected = Enumerable.Range(3, findings).Select(line =>
                new Diagnostic(DiagnosticSeverity.Warning, Synthetic, line, "HIDE",
                    "Command HIDE is not supported and was skipped."));
            Assert.Equal(expected, diagnostics);
            Assert.Equal(expected, response.Diagnostics);
            Assert.Equal(
                new[]
                {
                    new CheckCodeBlock("X", "After", 2),
                    new CheckCodeBlock("Y", "Before", findings + 6),
                    new CheckCodeBlock("Y", "Click", findings + 7),
                },
                blocks);
            Assert.Equal("X", Assert.Single(response.Enabled));
        }
        else
        {
            var expected = new Diagnostic(DiagnosticSeverity.Warning, Synthetic, null, "CHECKCODE",
                "Check code has more than 4096 findings and event sections; they are not listed and it is not run.");
            Assert.Equal(expected, Assert.Single(diagnostics));
            Assert.Empty(blocks);
            Assert.Equal(expected, Assert.Single(response.Diagnostics));
            AssertNoEffect(response);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void EventDiagnosticBoundaryReportsEveryErrorOrAbandonsTheEvent(int excess)
    {
        int errors = CheckCodeLimits.MaxDiagnostics + excess;
        string program = "Field X\nAfter\nENABLE Y\n"
            + string.Concat(Enumerable.Repeat("ENABLE Unknown\n", errors))
            + "ENABLE X\nEnd-After\nEnd-Field";
        var response = Interpreter.Run(Synthetic, program, "FieldAfter", "X", Values(("X", ValueSentinel), ("Y", null)));

        if (excess == 0)
        {
            Assert.Equal(new[] { "Y", "X" }, response.Enabled);
            Assert.Equal(Enumerable.Range(4, errors).Select(line =>
                new Diagnostic(DiagnosticSeverity.Error, Synthetic, line, "ENABLE",
                    "Field Unknown is not on this form; the statement was skipped.")), response.Diagnostics);
        }
        else
        {
            var expected = new Diagnostic(DiagnosticSeverity.Warning, Synthetic, null, "CHECKCODE",
                "The field event would report more than 4096 check-code diagnostics; it was not run.");
            Assert.Equal(expected, Assert.Single(response.Diagnostics));
            AssertNoEffect(response);
        }

        AssertCarryNoValue(response.Diagnostics);
    }

    [Theory]
    [InlineData(262_143, false)]
    [InlineData(262_144, false)]
    [InlineData(262_145, true)]
    public void ProgramLimitCountsUtf16CodeUnits(int length, bool tooLong)
    {
        string program = new string(' ', length - 2) + "\U0001F642";
        Assert.Equal(tooLong, CheckCodeLimits.IsTooLong(program));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void AbsentProgramIsNotTooLong(string? program) => Assert.False(CheckCodeLimits.IsTooLong(program));

    [Theory]
    [InlineData(nameof(CheckCodeLimits.ProgramTooLong))]
    [InlineData(nameof(CheckCodeLimits.TooManyFindings))]
    [InlineData(nameof(CheckCodeLimits.EventWorkExceeded))]
    [InlineData(nameof(CheckCodeLimits.EventDiagnosticsExceeded))]
    public void LimitWarningFactoriesRejectNullForm(string factoryName)
    {
        Func<string, Diagnostic> factory = factoryName switch
        {
            nameof(CheckCodeLimits.ProgramTooLong) => CheckCodeLimits.ProgramTooLong,
            nameof(CheckCodeLimits.TooManyFindings) => CheckCodeLimits.TooManyFindings,
            nameof(CheckCodeLimits.EventWorkExceeded) => CheckCodeLimits.EventWorkExceeded,
            nameof(CheckCodeLimits.EventDiagnosticsExceeded) => CheckCodeLimits.EventDiagnosticsExceeded,
            _ => throw new ArgumentOutOfRangeException(nameof(factoryName)),
        };

        Assert.Throws<ArgumentNullException>("form", () => factory(null!));
    }

    [Fact]
    public void LargeFindingsAndSectionsCountsCannotOverflowTheLimitCheck() =>
        Assert.True(CheckCodeLimits.HasTooManyFindings(int.MaxValue, int.MaxValue));

    private static string Lines(params string[] lines) => string.Join("\n", lines);

    private static IReadOnlyDictionary<string, object?> Values(params (string Name, object? Value)[] entries) =>
        entries.ToDictionary(entry => entry.Name, entry => entry.Value);

    private static void AssertNoEffect(FieldEventResponse response)
    {
        Assert.Empty(response.Enabled);
        Assert.Empty(response.Disabled);
        Assert.Empty(response.Cleared);
        Assert.Empty(response.Assigned);
        Assert.Empty(response.Dialogs);
    }

    private static void AssertNoEffectAndNoDiagnostic(FieldEventResponse response)
    {
        AssertNoEffect(response);
        Assert.Empty(response.Diagnostics);
    }

    // Diagnostics are logged and returned to the client, so neither the message nor the command may hold a value.
    private static void AssertCarryNoValue(IEnumerable<Diagnostic> diagnostics) =>
        Assert.All(
            diagnostics,
            diagnostic =>
            {
                Assert.DoesNotContain(ValueSentinel, diagnostic.Message, StringComparison.Ordinal);
                Assert.DoesNotContain(ValueSentinel, diagnostic.Command, StringComparison.Ordinal);
            });
}
