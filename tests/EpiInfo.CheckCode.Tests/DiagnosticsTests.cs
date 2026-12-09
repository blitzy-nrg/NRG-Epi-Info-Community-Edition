using EpiInfo.Domain.Contracts;
using Xunit;

namespace EpiInfo.CheckCode.Tests;

/// <summary>
/// Tests of the diagnostics the check-code interpreter reports through its public surface. <c>Analyze</c> reports
/// every info and warning of the whole program, <c>Run</c> reports only the warnings of the sections it executes, one
/// info per <c>GEOCODE</c> it skips there and every runtime error, and <c>ListBlocks</c> indexes accepted declared
/// sections. Every diagnostic carries the form, the 1-based line and the command, so no construct is ever silently
/// ignored, and no message or command ever carries a field value. Every case is database-free.
/// </summary>
/// <remarks>
/// <c>Analyze</c> and <c>Run</c> are called through <see cref="ICheckCodeInterpreter"/>, so the cases hold for the
/// contract the API consumes; <c>ListBlocks</c> exists only on <see cref="CheckCodeInterpreter"/>.
/// </remarks>
public sealed class DiagnosticsTests
{
    private const string Synthetic = "Synthetic";
    private const string CaseReport = "CaseReport";
    private const string FoodHistory = "FoodHistory";
    private const string GeocodeInfo = "GEOCODE is not run; the statement was skipped.";

    // A field value that must never reach a diagnostic message or command.
    private const string ValueSentinel = "fv-3d1c9b";

    // The CaseReport program of testdata/sql/03_forms.sql (metaViews.CheckCode, L26-53), line for line, with the
    // newline that closes the SQL literal.
    private static readonly string CaseReportProgram = Lines(
        "/*",
        "\t1. use the \"find code block\" to navigate and create code blocks.",
        "\t2. all check code needs to appear inside of checkcode blocks.",
        "\t",
        "*/",
        "Field Sex",
        "\tAfter",
        "\t\t//add code here",
        "\t\tIF Sex = \"1\" THEN",
        "\t\t\tENABLE Pregnant",
        "\t\tELSE",
        "\t\t\tDISABLE Pregnant",
        "\t\t\tCLEAR Pregnant",
        "\t\tEND-IF",
        "\tEnd-After",
        "End-Field",
        string.Empty,
        "Field LastName",
        "\tBefore",
        "\t\t//add code here",
        "\t\tIF Sex = \"1\" THEN",
        "\t\t\tENABLE Pregnant",
        "\t\tELSE",
        "\t\t\tDISABLE Pregnant",
        "\t\t\tCLEAR Pregnant",
        "\t\tEND-IF",
        "\tEnd-Before",
        "End-Field",
        string.Empty);

    // The FoodHistory program of testdata/sql/03_forms.sql (metaViews.CheckCode, L55-161), line for line, with the
    // SQL '' written as ' and the newline that closes the SQL literal. GEOCODE is on line 12.
    private static readonly string FoodHistoryProgram = Lines(
        "Field DOB",
        "\tAfter",
        "\t\t// Assigns the difference in years between the value entered into DOB and the value",
        "\t\t// entered into DateOfInterview to the AGE field. This acts as an automatic age",
        "\t\t// calculator during data entry.",
        "\t\tASSIGN AGE = YEARS(DOB, DateofInterview)",
        "\tEnd-After",
        "End-Field",
        string.Empty,
        "Field GetCoordinates",
        "\tClick",
        "\t\tGEOCODE PatientAddress, Latitude, Longitude",
        "\tEnd-Click",
        "End-Field",
        string.Empty,
        "Field OnsetDate",
        "\tAfter",
        "\t\tASSIGN OnsetWeek = EPIWEEK(OnsetDate)",
        "\tEnd-After",
        "End-Field",
        string.Empty,
        "Field Asian",
        "\tClick",
        "\t\tASSIGN Black = (-)",
        "\t\tASSIGN AmericanIndianAlaskanNative = (-)",
        "\t\tASSIGN NativeHawaiianOtherPacificIslander = (-)",
        "\t\tASSIGN White = (-)",
        "\t\tASSIGN Multiracial = (-)",
        "\t\tASSIGN UnknownOther = (-)",
        "\tEnd-Click",
        "End-Field",
        string.Empty,
        "Field Black",
        "\tClick",
        "\t\tASSIGN Asian = (-)",
        "\t\tASSIGN AmericanIndianAlaskanNative = (-)",
        "\t\tASSIGN NativeHawaiianOtherPacificIslander = (-)",
        "\t\tASSIGN White = (-)",
        "\t\tASSIGN Multiracial = (-)",
        "\t\tASSIGN UnknownOther = (-)",
        "\tEnd-Click",
        "End-Field",
        string.Empty,
        "Field Multiracial",
        "\tClick",
        "\t\tASSIGN Asian = (-)",
        "\t\tASSIGN AmericanIndianAlaskanNative = (-)",
        "\t\tASSIGN NativeHawaiianOtherPacificIslander = (-)",
        "\t\tASSIGN White = (-)",
        "\t\tASSIGN Black = (-)",
        "\t\tASSIGN UnknownOther = (-)",
        "\tEnd-Click",
        "End-Field",
        string.Empty,
        "Field NativeHawaiianOtherPacificIslander",
        "\tClick",
        "\t\tASSIGN Asian = (-)",
        "\t\tASSIGN AmericanIndianAlaskanNative = (-)",
        "\t\tASSIGN Multiracial = (-)",
        "\t\tASSIGN White = (-)",
        "\t\tASSIGN Black = (-)",
        "\t\tASSIGN UnknownOther = (-)",
        "\tEnd-Click",
        "End-Field",
        string.Empty,
        "Field UnknownOther",
        "\tClick",
        "\t\tASSIGN Asian = (-)",
        "\t\tASSIGN AmericanIndianAlaskanNative = (-)",
        "\t\tASSIGN Multiracial = (-)",
        "\t\tASSIGN White = (-)",
        "\t\tASSIGN Black = (-)",
        "\t\tASSIGN NativeHawaiianOtherPacificIslander = (-)",
        "\tEnd-Click",
        "End-Field",
        string.Empty,
        "Field AmericanIndianAlaskanNative",
        "\tClick",
        "\t\tASSIGN Asian = (-)",
        "\t\tASSIGN UnknownOther = (-)",
        "\t\tASSIGN Multiracial = (-)",
        "\t\tASSIGN White = (-)",
        "\t\tASSIGN Black = (-)",
        "\t\tASSIGN NativeHawaiianOtherPacificIslander = (-)",
        "\tEnd-Click",
        "End-Field",
        string.Empty,
        "Field White",
        "\tClick",
        "\t\tASSIGN Asian = (-)",
        "\t\tASSIGN UnknownOther = (-)",
        "\t\tASSIGN Multiracial = (-)",
        "\t\tASSIGN AmericanIndianAlaskanNative = (-)",
        "\t\tASSIGN Black = (-)",
        "\t\tASSIGN NativeHawaiianOtherPacificIslander = (-)",
        "\tEnd-Click",
        "End-Field",
        string.Empty,
        "Field FeverTemp",
        "\tAfter",
        "\t\t// if the fever temperature field has been filled in and the fever checkbox is unchecked,",
        "\t\t// prompt the user that there might be a problem.",
        "\t\tIF NOT FeverTemp = (.) AND Fever = (-) THEN",
        "\t\t\tDIALOG \"Warning: A fever temperature has been entered, but 'fever' was not selected as a symptom.\"",
        "\t\tEND-IF",
        "\tEnd-After",
        "End-Field",
        string.Empty);

    // One finding of each parse kind in three blocks: a warning on line 3, a GEOCODE info on line 8 and an
    // unsupported Page block opening on line 11.
    private static readonly string MixedProgram = Lines(
        "Field A",
        "\tAfter",
        "\t\tHIDE B",
        "\tEnd-After",
        "End-Field",
        "Field GetCoordinates",
        "\tClick",
        "\t\tGEOCODE PatientAddress, Latitude, Longitude",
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
        { "HIDE Pregnant", "HIDE", "Command HIDE is not supported and was skipped." },
        { $"ASSIGN Other = \"{ValueSentinel}\" & \"b\"", "&", "& is not supported; the statement was skipped." },
        { "ASSIGN Other = ROUND(Sex)", "ROUND", "ROUND is not supported; the statement was skipped." },
        { "ASSIGN = Sex", "=", "Unsupported syntax near '='." },
        { "ASSIGN Other = 6.125e1", "number literal", "number literal is not supported; the statement was skipped." },
        { "ASSIGN Other = 2/3/1978", "date literal", "date literal is not supported; the statement was skipped." },
        { "ASSIGN Other = 8:45:12", "time literal", "time literal is not supported; the statement was skipped." },
        { "ASSIGN Other = 'q'", "character literal", "character literal is not supported; the statement was skipped." },
        { $"ASSIGN Other = http://example.test/{ValueSentinel}", "URL", "URL is not supported; the statement was skipped." },
        { $"ASSIGN Other = \"{ValueSentinel}", "string literal", "Unsupported syntax near 'string literal'." },
    };

    public static TheoryData<string, string, int> GeocodePrograms => new()
    {
        { Synthetic, MixedProgram, 8 },
        { FoodHistory, FoodHistoryProgram, 12 },
    };

    public static TheoryData<string, string> SectionsThatDoNotRun => new()
    {
        { "FieldBefore", "A" },
        { "FieldClick", "A" },
        { "FieldAfter", "GetCoordinates" },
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
            "Field Sex",
            "\tAfter",
            "\t\tENABLE Pregnant",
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
            "Sex",
            Values(("Sex", "1"), ("Pregnant", null), ("Other", ValueSentinel)));

        Assert.Equal(new[] { expected }, analysed);
        Assert.Equal(new[] { expected }, response.Diagnostics);
        Assert.Equal(new[] { "Pregnant" }, response.Enabled);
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
            new[] { new CheckCodeBlock("A", "After", 2), new CheckCodeBlock("GetCoordinates", "Click", 7) },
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

    // CaseReport's unsupportedCheckCode is empty: the program uses only the subset.
    [Fact]
    public void SeededCaseReportProgramHasNoDiagnosticAndListsItsTwoBlocks()
    {
        Assert.Empty(Interpreter.Analyze(CaseReport, CaseReportProgram));
        Assert.Equal(
            new[] { new CheckCodeBlock("Sex", "After", 7), new CheckCodeBlock("LastName", "Before", 19) },
            concrete.ListBlocks(CaseReportProgram));
    }

    // The interpreter reports only the GEOCODE info for FoodHistory. The warning for the GetCoordinates Click block,
    // attached to a command button that never raises events, is the form service's, built from ListBlocks.
    [Fact]
    public void SeededFoodHistoryProgramHasOnlyTheGeocodeInfoAndListsEveryBlock()
    {
        Assert.Equal(
            new[] { new Diagnostic(DiagnosticSeverity.Info, FoodHistory, 12, "GEOCODE", GeocodeInfo) },
            Interpreter.Analyze(FoodHistory, FoodHistoryProgram));

        // Counted from the program text, which governs: eleven Field blocks with one non-empty section each (DOB,
        // GetCoordinates, OnsetDate, the seven race checkboxes and FeverTemp), not twelve.
        Assert.Equal(
            new[]
            {
                new CheckCodeBlock("DOB", "After", 2),
                new CheckCodeBlock("GetCoordinates", "Click", 11),
                new CheckCodeBlock("OnsetDate", "After", 17),
                new CheckCodeBlock("Asian", "Click", 23),
                new CheckCodeBlock("Black", "Click", 34),
                new CheckCodeBlock("Multiracial", "Click", 45),
                new CheckCodeBlock("NativeHawaiianOtherPacificIslander", "Click", 56),
                new CheckCodeBlock("UnknownOther", "Click", 67),
                new CheckCodeBlock("AmericanIndianAlaskanNative", "Click", 78),
                new CheckCodeBlock("White", "Click", 89),
                new CheckCodeBlock("FeverTemp", "After", 100),
            },
            concrete.ListBlocks(FoodHistoryProgram));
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
                ("PatientAddress", ValueSentinel),
                ("Latitude", null),
                ("Longitude", null)));

        Assert.Equal(new[] { MixedHide }, response.Diagnostics);
        AssertNoEffect(response);
    }

    // The interpreter path of scenario EC-GEO-01: the Click section runs, GEOCODE is skipped with one info on its
    // line, and nothing else happens.
    [Theory]
    [MemberData(nameof(GeocodePrograms))]
    public void ClickOnTheGeocodeFieldReportsOneInfoAndNoEffect(string form, string program, int line)
    {
        FieldEventResponse response = Interpreter.Run(
            form,
            program,
            "FieldClick",
            "GetCoordinates",
            Values(("PatientAddress", ValueSentinel), ("Latitude", null), ("Longitude", null)));

        Assert.Equal(
            new[] { new Diagnostic(DiagnosticSeverity.Info, form, line, "GEOCODE", GeocodeInfo) },
            response.Diagnostics);
        Assert.Equal(
            Interpreter.Analyze(form, program).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Info),
            response.Diagnostics);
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
            "Field Sex",
            "\tAfter",
            "\t\tENABLE Pregnant",
            "\tEnd-After",
            "End-Field",
            "Field LastName",
            "\tBefore",
            "\t\tDISABLE Pregnant",
            "\tEnd-Before",
            "End-Field",
            "Field [Asian]",
            "\tClick",
            "\t\tASSIGN Black = (-)",
            "\tEnd-Click",
            "End-Field");

        Assert.Equal(
            new[]
            {
                new CheckCodeBlock("Sex", "After", 2),
                new CheckCodeBlock("LastName", "Before", 7),
                new CheckCodeBlock("Asian", "Click", 12),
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
            "Field Sex",
            "Before",
            "End-Before",
            "After",
            "ENABLE Pregnant",
            "End-After",
            "End-Field",
            "Field GetCoordinates",
            "Click",
            "/* no code yet */",
            "End-Click",
            "End-Field",
            "Field LastName End-Field");

        Assert.Empty(Interpreter.Analyze(Synthetic, program));
        AssertNoEffectAndNoDiagnostic(Interpreter.Run(Synthetic, program, "FieldBefore", "Sex", Values()));
        AssertNoEffectAndNoDiagnostic(Interpreter.Run(Synthetic, program, "FieldClick", "GetCoordinates", Values()));
        Assert.Equal(
            new[]
            {
                new CheckCodeBlock("Sex", "Before", multiLine ? 2 : 1),
                new CheckCodeBlock("Sex", "After", multiLine ? 4 : 1),
                new CheckCodeBlock("GetCoordinates", "Click", multiLine ? 9 : 1),
            },
            concrete.ListBlocks(program));
    }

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
