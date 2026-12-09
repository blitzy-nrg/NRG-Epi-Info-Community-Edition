using System.Runtime.ExceptionServices;
using EpiInfo.CheckCode.Parsing;
using EpiInfo.Domain.Contracts;
using Xunit;

namespace EpiInfo.CheckCode.Tests;

/// <summary>
/// Tests of <see cref="Parser.Parse"/> against the restricted grammar the parser accepts: the block structure,
/// statements and precedence of <c>Epi.Core.EnterInterpreter/grammar/EpiInfo.Enter.Grammar.grm</c> cut down to the
/// subset (FIELD blocks L620-627, IF L434-437, ENABLE/DISABLE/CLEAR L423-425/L301/L168, ASSIGN L281, DIALOG L364 and
/// L383-385, GEOCODE L636, AND/NOT/= L490-497, values L525-529). Every other construct must be diagnosed with its
/// fixed sentence and must never reach the syntax tree. Every case is database-free.
/// </summary>
/// <remarks>
/// Most diagnosed cases place one construct on line 3 of a <c>Field F</c> / <c>After</c> block and an
/// <c>ENABLE Sentinel</c> statement on the line after it, so each case also proves where the skip ends: the sentinel
/// must be the section's only statement.
/// </remarks>
public sealed class ParserTests
{
    private const string GeocodeInfo = "GEOCODE is not run; the statement was skipped.";
    private const string BareEndMessage = "IF must end with END-IF; the IF statement was skipped.";
    private const string ElseIfMessage = "ELSE-IF is not supported; the IF statement was skipped.";
    private const string SentinelField = "Sentinel";

    private const string FeverWarning =
        "Warning: A fever temperature has been entered, but 'fever' was not selected as a symptom.";

    // The CaseReport program of testdata/sql/03_forms.sql (metaViews.CheckCode, L26-53), line for line, with the
    // newline that closes the SQL literal.
    private static readonly string CaseReportProgram = string.Join(
        "\n",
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
    // SQL '' written as ' and the newline that closes the SQL literal.
    private static readonly string FoodHistoryProgram = string.Join(
        "\n",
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

    // A program with findings in several blocks, on distinct lines, of every kind the parser raises.
    private static readonly string MixedProgram = string.Join(
        "\n",
        "Field A",
        " After",
        "  HIDE X",
        " End-After",
        "End-Field",
        "Page [Page 1]",
        " Before",
        "  ENABLE Y",
        " End-Before",
        "End-Page",
        "Field G",
        " Click",
        "  GEOCODE Address, Lat, Lon",
        "  GOTO Z",
        " End-Click",
        "End-Field");

    public static TheoryData<string, Expr> AssignedValues => new()
    {
        { "ASSIGN X = YEARS(DOB, DateofInterview)", new YearsCall(Id("DOB"), Id("DateofInterview"), 3) },
        { "ASSIGN X = years(DOB, (.))", new YearsCall(Id("DOB"), new MissingLiteral(3), 3) },
        { "ASSIGN X = EPIWEEK(OnsetDate)", new EpiWeekCall(Id("OnsetDate"), null, 3) },
        { "ASSIGN X = EPIWEEK(OnsetDate, 2)", new EpiWeekCall(Id("OnsetDate"), 2d, 3) },
        { "ASSIGN X = EpiWeek(\"01-15-2011\", 1)", new EpiWeekCall(new StringLiteral("01-15-2011", 3), 1d, 3) },
        { "ASSIGN X = (-)", new FalseLiteral(3) },
        { "ASSIGN X = (.)", new MissingLiteral(3) },
        { "ASSIGN X = \"t\"", new StringLiteral("t", 3) },
        { "ASSIGN X = \"\"", new StringLiteral(string.Empty, 3) },
        { "ASSIGN X = Y", Id("Y") },
        { "ASSIGN X = [Date of Birth]", Id("Date of Birth") },
    };

    [Fact]
    public void FieldBlockWithBeforeAfterAndClickSectionsInGrammarOrderParsesEachSection()
    {
        ParsedProgram parsed = Parser.Parse(Lines(
            "Field Sex",
            " Before",
            "  DISABLE Pregnant",
            " End-Before",
            " After",
            "  ENABLE Pregnant",
            " End-After",
            " Click",
            "  CLEAR Pregnant",
            " End-Click",
            "End-Field"));

        Assert.Empty(parsed.Diagnostics);
        FieldBlock block = Assert.Single(parsed.FieldBlocks);
        Assert.Equal(("Sex", 1), (block.Field, block.Line));
        EventSection before = AssertSection(block.Before, "Before", 2);
        EventSection after = AssertSection(block.After, "After", 5);
        EventSection click = AssertSection(block.Click, "Click", 8);
        Assert.Equal(new[] { "Pregnant" }, Assert.IsType<DisableStatement>(Assert.Single(before.Statements)).Fields);
        Assert.Equal(new[] { "Pregnant" }, Assert.IsType<EnableStatement>(Assert.Single(after.Statements)).Fields);
        Assert.Equal(new[] { "Pregnant" }, Assert.IsType<ClearStatement>(Assert.Single(click.Statements)).Fields);
        Assert.Equal(
            new[]
            {
                new BlockLocation("Sex", "Before", 2), new BlockLocation("Sex", "After", 5),
                new BlockLocation("Sex", "Click", 8),
            },
            parsed.Blocks);
    }

    [Fact]
    public void FieldBlockWithOnlyAnAfterSectionHasNoOtherSection()
    {
        ParsedProgram parsed = Parser.Parse(InField("Sex", "After", "ENABLE Pregnant"));

        Assert.Empty(parsed.Diagnostics);
        FieldBlock block = Assert.Single(parsed.FieldBlocks);
        Assert.Null(block.Before);
        Assert.Null(block.Click);
        AssertSection(block.After, "After", 2);
        Assert.Equal(new[] { new BlockLocation("Sex", "After", 2) }, parsed.Blocks);
    }

    [Fact]
    public void ExplicitEmptyAndCommentOnlySectionsAreKeptAndListedInBlocks()
    {
        ParsedProgram parsed = Parser.Parse(Lines(
            "Field Sex",
            " Before",
            " End-Before",
            " After",
            "  ENABLE Pregnant",
            " End-After",
            " Click",
            "  // comments are not tokens, so this section is empty too",
            " End-Click",
            "End-Field",
            "Field Unused",
            "End-Field"));

        Assert.Empty(parsed.Diagnostics);
        Assert.Collection(
            parsed.FieldBlocks,
            block =>
            {
                EventSection before = Assert.IsType<EventSection>(block.Before);
                EventSection click = Assert.IsType<EventSection>(block.Click);
                Assert.True(before.IsEmpty);
                Assert.True(click.IsEmpty);
                Assert.Empty(before.Statements);
                Assert.Empty(click.Statements);
                Assert.Empty(before.Warnings);
                Assert.Empty(click.Warnings);
                AssertSection(block.After, "After", 4);
            },
            block =>
            {
                Assert.Equal(("Unused", 11), (block.Field, block.Line));
                Assert.Null(block.Before);
                Assert.Null(block.After);
                Assert.Null(block.Click);
            });
        Assert.Equal(
            new[]
            {
                new BlockLocation("Sex", "Before", 2),
                new BlockLocation("Sex", "After", 4),
                new BlockLocation("Sex", "Click", 7),
            },
            parsed.Blocks);
    }

    [Fact]
    public void IfElseOfTheSeededCaseReportFormParsesBothBranches()
    {
        EventSection section = ParseAfter(
            "IF Sex = \"1\" THEN ENABLE Pregnant ELSE DISABLE Pregnant CLEAR Pregnant END-IF",
            out ParsedProgram parsed);

        Assert.Empty(parsed.Diagnostics);
        IfStatement statement = Assert.IsType<IfStatement>(Assert.Single(section.Statements));
        Comparison term = Assert.Single(statement.Condition.Terms);
        Assert.Equal(new Comparison(Id("Sex"), new StringLiteral("1", 3), false, 3), term);
        Assert.Equal(new[] { "Pregnant" }, Assert.IsType<EnableStatement>(Assert.Single(statement.Then)).Fields);
        Assert.Collection(
            statement.Else,
            disable => Assert.Equal(new[] { "Pregnant" }, Assert.IsType<DisableStatement>(disable).Fields),
            clear => Assert.Equal(new[] { "Pregnant" }, Assert.IsType<ClearStatement>(clear).Fields));
    }

    [Fact]
    public void IfWithoutElseHasAnEmptyElseBranch()
    {
        EventSection section = ParseAfter("IF Sex = \"1\" THEN ENABLE Pregnant END-IF", out ParsedProgram parsed);

        Assert.Empty(parsed.Diagnostics);
        IfStatement statement = Assert.IsType<IfStatement>(Assert.Single(section.Statements));
        Assert.Equal(new[] { "Pregnant" }, Assert.IsType<EnableStatement>(Assert.Single(statement.Then)).Fields);
        Assert.Empty(statement.Else);
    }

    [Fact]
    public void NestedIfClosedByEndIfIsAStatementOfTheOuterBranch()
    {
        EventSection section = ParseAfter(
            "IF A = \"1\" THEN IF B = \"2\" THEN ENABLE C END-IF ELSE DISABLE C END-IF",
            out ParsedProgram parsed);

        Assert.Empty(parsed.Diagnostics);
        IfStatement outer = Assert.IsType<IfStatement>(Assert.Single(section.Statements));
        IfStatement inner = Assert.IsType<IfStatement>(Assert.Single(outer.Then));
        Assert.Equal(Id("B"), Assert.Single(inner.Condition.Terms).Left);
        Assert.Equal(new[] { "C" }, Assert.IsType<EnableStatement>(Assert.Single(inner.Then)).Fields);
        Assert.Empty(inner.Else);
        Assert.Equal(new[] { "C" }, Assert.IsType<DisableStatement>(Assert.Single(outer.Else)).Fields);
    }

    [Theory]
    [InlineData(65, false)]
    [InlineData(65, true)]
    [InlineData(500, false)]
    [InlineData(500, true)]
    [InlineData(1_000, false)]
    [InlineData(1_000, true)]
    [InlineData(20_000, false)]
    [InlineData(20_000, true)]
    [InlineData(150_000, true)]
    public void DeepIfsAndCallsKeepTheirSyntaxTreeOnDefaultAndSmallStacks(int depth, bool smallStack)
    {
        string body = NestingTestStack.Repeat("IF A = \"1\" THEN ", depth)
            + "ASSIGN X = " + NestingTestStack.Repeat("YEARS(", depth) + "Start"
            + NestingTestStack.Repeat(", Finish)", depth)
            + " ELSE ASSIGN X = " + NestingTestStack.Repeat("EPIWEEK(", depth) + "(.)" + new string(')', depth) + " "
            + NestingTestStack.Repeat("END-IF ", depth) + "ENABLE Sentinel";

        NestingTestStack.Run(smallStack, () =>
        {
            EventSection section = ParseAfter(body, out ParsedProgram parsed);

            Assert.Empty(parsed.Diagnostics);
            Assert.Equal(2, section.Statements.Count);
            Assert.Equal(new[] { SentinelField }, Assert.IsType<EnableStatement>(section.Statements[1]).Fields);

            IfStatement inner = Assert.IsType<IfStatement>(section.Statements[0]);
            for (int i = 1; i < depth; i++)
            {
                Assert.Empty(inner.Else);
                inner = Assert.IsType<IfStatement>(Assert.Single(inner.Then));
            }

            Expr years = Assert.IsType<AssignStatement>(Assert.Single(inner.Then)).Value;
            Expr epiWeek = Assert.IsType<AssignStatement>(Assert.Single(inner.Else)).Value;
            for (int i = 0; i < depth; i++)
            {
                YearsCall yearsCall = Assert.IsType<YearsCall>(years);
                Assert.Equal(Id("Finish"), yearsCall.Second);
                years = yearsCall.First;
                epiWeek = Assert.IsType<EpiWeekCall>(epiWeek).Date;
            }

            Assert.Equal(Id("Start"), years);
            Assert.IsType<MissingLiteral>(epiWeek);
        });
    }

    [Fact]
    public void NodesCarryTheLineOfTheirFirstTokenAcrossLines()
    {
        EventSection section = ParseAfter(
            "IF NOT A = \"1\"\n   AND B = (.) THEN\n  ENABLE C\nELSE\n  CLEAR D\nEND-IF",
            out ParsedProgram parsed);

        Assert.Empty(parsed.Diagnostics);
        IfStatement statement = Assert.IsType<IfStatement>(Assert.Single(section.Statements));
        Assert.Equal(3, statement.Line);
        Assert.Equal(3, statement.Condition.Line);
        Assert.Equal(
            new[]
            {
                new Comparison(Id("A"), new StringLiteral("1", 3), true, 3),
                new Comparison(new IdentifierRef("B", 4), new MissingLiteral(4), false, 4),
            },
            statement.Condition.Terms);
        Assert.Equal(5, Assert.IsType<EnableStatement>(Assert.Single(statement.Then)).Line);
        Assert.Equal(7, Assert.IsType<ClearStatement>(Assert.Single(statement.Else)).Line);
    }

    // The grammar's <IdentifierList> (L168-171) separates names by whitespace only, newlines included.
    [Theory]
    [InlineData("ENABLE A B", "ENABLE", new[] { "A", "B" })]
    [InlineData("DISABLE A", "DISABLE", new[] { "A" })]
    [InlineData("CLEAR A B C", "CLEAR", new[] { "A", "B", "C" })]
    [InlineData("clear [My Field] B", "CLEAR", new[] { "My Field", "B" })]
    [InlineData("ENABLE A\n  B", "ENABLE", new[] { "A", "B" })]
    public void FieldListStatementsKeepTheirNamesInSourceOrder(string body, string keyword, string[] fields)
    {
        EventSection section = ParseAfter(body, out ParsedProgram parsed);

        Assert.Empty(parsed.Diagnostics);
        Statement statement = Assert.Single(section.Statements);
        (string Keyword, IReadOnlyList<string> Fields) shape = statement switch
        {
            EnableStatement enable => ("ENABLE", enable.Fields),
            DisableStatement disable => ("DISABLE", disable.Fields),
            ClearStatement clear => ("CLEAR", clear.Fields),
            _ => (statement.GetType().Name, Array.Empty<string>()),
        };
        Assert.Equal(keyword, shape.Keyword);
        Assert.Equal(fields, shape.Fields);
        Assert.Equal(3, statement.Line);
    }

    [Theory]
    [MemberData(nameof(AssignedValues))]
    public void AssignTakesOneValueOfTheSubset(string body, Expr expected)
    {
        EventSection section = ParseAfter(body, out ParsedProgram parsed);

        Assert.Empty(parsed.Diagnostics);
        Assert.Equal(new AssignStatement("X", expected, 3), Assert.Single(section.Statements));
    }

    [Fact]
    public void AssignKeepsTheTargetAsWritten()
    {
        EventSection section = ParseAfter("ASSIGN AGE = YEARS(DOB, DateofInterview)", out ParsedProgram parsed);

        Assert.Empty(parsed.Diagnostics);
        AssignStatement assign = Assert.IsType<AssignStatement>(Assert.Single(section.Statements));
        Assert.Equal("AGE", assign.Target);
    }

    [Theory]
    [InlineData("DIALOG \"Check the value.\"", null)]
    [InlineData("DIALOG \"Check the value.\" TITLETEXT = \"Fever\"", "Fever")]
    [InlineData("dialog \"Check the value.\" titletext = \"Fever\"", "Fever")]
    public void SimpleDialogTakesAnOptionalTitle(string body, string? title)
    {
        EventSection section = ParseAfter(body, out ParsedProgram parsed);

        Assert.Empty(parsed.Diagnostics);
        Assert.Equal(new DialogStatement("Check the value.", title, 3), Assert.Single(section.Statements));
    }

    [Fact]
    public void GeocodeParsesAndRaisesExactlyOneInfoOnItsLine()
    {
        EventSection section = ParseSection(
            InField("GetCoordinates", "Click", "GEOCODE PatientAddress, Latitude, Longitude"),
            out ParsedProgram parsed);

        Assert.Equal(
            new GeocodeStatement("PatientAddress", "Latitude", "Longitude", 3),
            Assert.Single(section.Statements));
        Assert.Equal(
            new SourceDiagnostic(DiagnosticSeverity.Info, 3, "GEOCODE", GeocodeInfo),
            Assert.Single(parsed.Diagnostics));
        Assert.Empty(section.Warnings);
    }

    [Fact]
    public void NotBindsToOneComparisonAndAndJoinsTheTerms()
    {
        EventSection section = ParseAfter(
            "IF NOT FeverTemp = (.) AND Fever = (-) THEN ENABLE X END-IF",
            out ParsedProgram parsed);

        Assert.Empty(parsed.Diagnostics);
        IfStatement statement = Assert.IsType<IfStatement>(Assert.Single(section.Statements));
        Assert.Equal(
            new[]
            {
                new Comparison(Id("FeverTemp"), new MissingLiteral(3), true, 3),
                new Comparison(Id("Fever"), new FalseLiteral(3), false, 3),
            },
            statement.Condition.Terms);
    }

    [Fact]
    public void AConditionTakesAnyNumberOfAndTerms()
    {
        EventSection section = ParseAfter(
            "IF A = \"1\" AND B = \"2\" AND NOT C = \"3\" THEN ENABLE X END-IF",
            out ParsedProgram parsed);

        Assert.Empty(parsed.Diagnostics);
        IfStatement statement = Assert.IsType<IfStatement>(Assert.Single(section.Statements));
        Assert.Equal(
            new[]
            {
                new Comparison(Id("A"), new StringLiteral("1", 3), false, 3),
                new Comparison(Id("B"), new StringLiteral("2", 3), false, 3),
                new Comparison(Id("C"), new StringLiteral("3", 3), true, 3),
            },
            statement.Condition.Terms);
    }

    [Fact]
    public void BracketedIdentifiersAndKeywordsInAnyCaseParse()
    {
        ParsedProgram parsed = Parser.Parse(Lines(
            "field [Last Name]",
            "after",
            "If [Sex Code] = \"1\" tHeN",
            "eNaBlE [My Field]",
            "end-if",
            "END-after",
            "End-FIELD"));

        Assert.Empty(parsed.Diagnostics);
        FieldBlock block = Assert.Single(parsed.FieldBlocks);
        Assert.Equal("Last Name", block.Field);
        EventSection after = AssertSection(block.After, "After", 2);
        IfStatement statement = Assert.IsType<IfStatement>(Assert.Single(after.Statements));
        Assert.Equal(
            new Comparison(Id("Sex Code"), new StringLiteral("1", 3), false, 3),
            Assert.Single(statement.Condition.Terms));
        Assert.Equal(new[] { "My Field" }, Assert.IsType<EnableStatement>(Assert.Single(statement.Then)).Fields);
        Assert.Equal(new[] { new BlockLocation("Last Name", "After", 2) }, parsed.Blocks);
    }

    // Newlines are whitespace in the grammar, so statements need no separator between them.
    [Fact]
    public void StatementsOnOneLineParseInSourceOrder()
    {
        EventSection section = ParseAfter(
            "ENABLE A DISABLE B CLEAR C ASSIGN D = \"1\" DIALOG \"m\" GEOCODE E, F, G ENABLE H",
            out ParsedProgram parsed);

        Assert.Equal(
            new SourceDiagnostic(DiagnosticSeverity.Info, 3, "GEOCODE", GeocodeInfo),
            Assert.Single(parsed.Diagnostics));
        Assert.Equal(
            new[]
            {
                nameof(EnableStatement), nameof(DisableStatement), nameof(ClearStatement), nameof(AssignStatement),
                nameof(DialogStatement), nameof(GeocodeStatement), nameof(EnableStatement),
            },
            section.Statements.Select(statement => statement.GetType().Name));
        Assert.All(section.Statements, statement => Assert.Equal(3, statement.Line));
    }

    [Fact]
    public void SeededCaseReportProgramParsesWithoutDiagnostics()
    {
        ParsedProgram parsed = Parser.Parse(CaseReportProgram);

        Assert.Empty(parsed.Diagnostics);
        Assert.Equal(
            new[] { new BlockLocation("Sex", "After", 7), new BlockLocation("LastName", "Before", 19) },
            parsed.Blocks);
        Assert.Collection(
            parsed.FieldBlocks,
            sex =>
            {
                Assert.Equal(("Sex", 6), (sex.Field, sex.Line));
                Assert.Null(sex.Before);
                Assert.Null(sex.Click);
                AssertSeededSexBranches(AssertSection(sex.After, "After", 7), ifLine: 9);
            },
            lastName =>
            {
                Assert.Equal(("LastName", 18), (lastName.Field, lastName.Line));
                Assert.Null(lastName.After);
                Assert.Null(lastName.Click);
                AssertSeededSexBranches(AssertSection(lastName.Before, "Before", 19), ifLine: 21);
            });
    }

    [Fact]
    public void SeededFoodHistoryProgramParsesWithTheGeocodeInfoAsItsOnlyDiagnostic()
    {
        ParsedProgram parsed = Parser.Parse(FoodHistoryProgram);

        Assert.Equal(
            new SourceDiagnostic(DiagnosticSeverity.Info, 12, "GEOCODE", GeocodeInfo),
            Assert.Single(parsed.Diagnostics));
        Assert.Equal(
            new[]
            {
                new BlockLocation("DOB", "After", 2),
                new BlockLocation("GetCoordinates", "Click", 11),
                new BlockLocation("OnsetDate", "After", 17),
                new BlockLocation("Asian", "Click", 23),
                new BlockLocation("Black", "Click", 34),
                new BlockLocation("Multiracial", "Click", 45),
                new BlockLocation("NativeHawaiianOtherPacificIslander", "Click", 56),
                new BlockLocation("UnknownOther", "Click", 67),
                new BlockLocation("AmericanIndianAlaskanNative", "Click", 78),
                new BlockLocation("White", "Click", 89),
                new BlockLocation("FeverTemp", "After", 100),
            },
            parsed.Blocks);
        Assert.All(
            parsed.FieldBlocks,
            block => Assert.All(
                new[] { block.Before, block.After, block.Click }.OfType<EventSection>(),
                section => Assert.Empty(section.Warnings)));

        IReadOnlyDictionary<string, FieldBlock> blocks = parsed.FieldBlocks.ToDictionary(block => block.Field);
        Assert.Equal(
            new AssignStatement(
                "AGE",
                new YearsCall(new IdentifierRef("DOB", 6), new IdentifierRef("DateofInterview", 6), 6),
                6),
            Assert.Single(AssertSection(blocks["DOB"].After, "After", 2).Statements));
        Assert.Equal(
            new GeocodeStatement("PatientAddress", "Latitude", "Longitude", 12),
            Assert.Single(AssertSection(blocks["GetCoordinates"].Click, "Click", 11).Statements));
        Assert.Equal(
            new AssignStatement("OnsetWeek", new EpiWeekCall(new IdentifierRef("OnsetDate", 18), null, 18), 18),
            Assert.Single(AssertSection(blocks["OnsetDate"].After, "After", 17).Statements));

        EventSection asian = AssertSection(blocks["Asian"].Click, "Click", 23);
        Assert.Equal(
            new[]
            {
                "Black", "AmericanIndianAlaskanNative", "NativeHawaiianOtherPacificIslander", "White", "Multiracial",
                "UnknownOther",
            },
            asian.Statements.Select(statement => Assert.IsType<AssignStatement>(statement).Target));
        Assert.All(
            asian.Statements,
            statement => Assert.IsType<FalseLiteral>(Assert.IsType<AssignStatement>(statement).Value));

        EventSection fever = AssertSection(blocks["FeverTemp"].After, "After", 100);
        IfStatement check = Assert.IsType<IfStatement>(Assert.Single(fever.Statements));
        Assert.Equal(103, check.Line);
        Assert.Equal(
            new[]
            {
                new Comparison(new IdentifierRef("FeverTemp", 103), new MissingLiteral(103), true, 103),
                new Comparison(new IdentifierRef("Fever", 103), new FalseLiteral(103), false, 103),
            },
            check.Condition.Terms);
        Assert.Equal(new DialogStatement(FeverWarning, null, 104), Assert.Single(check.Then));
        Assert.Empty(check.Else);
    }

    // OR and XOR (grammar L486-487), the comparison operators other than '=' and LIKE (L496-502), and every
    // operator, literal or function outside the subset skip the whole IF, reported on the IF's own line.
    [Theory]
    [InlineData("IF A = \"1\" OR B = \"2\" THEN ENABLE C END-IF", 3, "OR")]
    [InlineData("IF A = \"1\" xor B = \"2\" THEN ENABLE C END-IF", 3, "XOR")]
    [InlineData("IF A <> \"1\" THEN ENABLE C END-IF", 3, "<>")]
    [InlineData("IF A < \"1\" THEN ENABLE C END-IF", 3, "<")]
    [InlineData("IF A > \"1\" THEN ENABLE C END-IF", 3, ">")]
    [InlineData("IF A <= \"1\" THEN ENABLE C END-IF", 3, "<=")]
    [InlineData("IF A >= \"1\" THEN ENABLE C END-IF", 3, ">=")]
    [InlineData("IF A like \"1*\" THEN ENABLE C END-IF", 3, "LIKE")]
    [InlineData("IF A & B = \"1\" THEN ENABLE C END-IF", 3, "&")]
    [InlineData("IF -A = \"1\" THEN ENABLE C END-IF", 3, "-")]
    [InlineData("IF A = 1 THEN ENABLE C END-IF", 3, "number literal")]
    [InlineData("IF A = (+) THEN ENABLE C END-IF", 3, "(+)")]
    [InlineData("IF A = 01-15-2011 THEN ENABLE C END-IF", 3, "date literal")]
    [InlineData("IF Round(A) = \"1\" THEN ENABLE C END-IF", 3, "ROUND")]
    [InlineData("IF A = \"1\"\n   OR B = \"2\" THEN\n  ENABLE C\nEND-IF", 3, "OR")]
    public void UnsupportedElementInAnIfConditionSkipsTheWholeIf(string construct, int line, string command) =>
        AssertSkipped(construct, line, command, $"{command} is not supported; the IF statement was skipped.");

    [Theory]
    [InlineData("IF A = \"1\" ENABLE C END-IF", 3, "ENABLE")]
    [InlineData("IF A = \"1\" THEN ENABLE C ELSE DISABLE C ELSE CLEAR C END-IF", 3, "ELSE")]
    [InlineData("IF A = \"1\" THEN\n  ENABLE C\nELSE\n  DISABLE C\nELSE\n  CLEAR C\nEND-IF", 3, "ELSE")]
    public void MalformedIfIsSkippedWithASyntaxWarningOnItsLine(string construct, int line, string command) =>
        AssertSkipped(construct, line, command, $"Unsupported syntax near '{command}'.");

    [Theory]
    [InlineData("IF A = \"1\" THEN ENABLE Z END")]
    [InlineData("IF A = \"1\" THEN\n  ENABLE Z\nELSE\n  DISABLE Z\nEND")]
    public void IfClosedByABareEndIsSkipped(string construct) => AssertSkipped(construct, 3, "END", BareEndMessage);

    [Theory]
    [InlineData("IF A = \"1\" THEN ENABLE Z Else-If A = \"2\" THEN ENABLE Y END-IF")]
    [InlineData("IF A = \"1\" THEN\n  ENABLE Z\nElse-If A = \"2\" THEN\n  ENABLE Y\nELSE\n  ENABLE X\nEND-IF")]
    public void IfWithElseIfIsSkipped(string construct) => AssertSkipped(construct, 3, "ELSE-IF", ElseIfMessage);

    [Fact]
    public void IfThatReachesTheSectionEndWithoutEndIfIsSkipped()
    {
        ParsedProgram parsed = Parser.Parse(Lines(
            "Field F",
            " After",
            "  IF A = \"1\" THEN",
            "   ENABLE C",
            " End-After",
            "End-Field",
            "Field G",
            " After",
            "  ENABLE D",
            " End-After",
            "End-Field"));

        Assert.Equal(
            new SourceDiagnostic(DiagnosticSeverity.Warning, 3, "END-AFTER", "Unsupported syntax near 'END-AFTER'."),
            Assert.Single(parsed.Diagnostics));
        Assert.Collection(
            parsed.FieldBlocks,
            f => Assert.Empty(AssertSection(f.After, "After", 2).Statements),
            g => Assert.Equal(
                new[] { "D" },
                Assert.IsType<EnableStatement>(Assert.Single(AssertSection(g.After, "After", 8).Statements)).Fields));
    }

    // The arithmetic and concatenation operators and unary signs (grammar L505-523), the (+) literal, numbers
    // outside the second argument of EPIWEEK, date and time literals, and other functions drop the statement.
    // The warning is on the offending token's line.
    [Theory]
    [InlineData("ASSIGN X = A & B", 3, "&")]
    [InlineData("ASSIGN X = A + B", 3, "+")]
    [InlineData("ASSIGN X = A - B", 3, "-")]
    [InlineData("ASSIGN X = A * B", 3, "*")]
    [InlineData("ASSIGN X = A / B", 3, "/")]
    [InlineData("ASSIGN X = A mod B", 3, "MOD")]
    [InlineData("ASSIGN X = A % B", 3, "%")]
    [InlineData("ASSIGN X = A ^ B", 3, "^")]
    [InlineData("ASSIGN X = -A", 3, "-")]
    [InlineData("ASSIGN X = +A", 3, "+")]
    [InlineData("ASSIGN X = (+)", 3, "(+)")]
    [InlineData("ASSIGN X = 5", 3, "number literal")]
    [InlineData("ASSIGN X = 2.5", 3, "number literal")]
    [InlineData("ASSIGN X = YEARS(DOB, 5)", 3, "number literal")]
    [InlineData("ASSIGN D = 01/15/2011", 3, "date literal")]
    [InlineData("ASSIGN D = 12-31-2012", 3, "date literal")]
    [InlineData("ASSIGN T = 13:45", 3, "time literal")]
    [InlineData("ASSIGN X = Round(A)", 3, "ROUND")]
    [InlineData("ASSIGN X = SYSTEMDATE", 3, "SYSTEMDATE")]
    [InlineData("ENABLE A & B", 3, "&")]
    [InlineData("ASSIGN X = A\n  & B", 4, "&")]
    public void UnsupportedElementInASupportedStatementSkipsTheStatement(string construct, int line, string command) =>
        AssertSkipped(construct, line, command, $"{command} is not supported; the statement was skipped.");

    // The grammar's <IdentifierList> (L168-171) has no comma, so "ENABLE A, B" is misplaced syntax, not a list.
    [Theory]
    [InlineData("ENABLE A, B", 3, ",")]
    [InlineData("ENABLE A.B", 3, ".")]
    [InlineData("ASSIGN = \"1\"", 3, "=")]
    [InlineData("ASSIGN X \"1\"", 3, "string literal")]
    [InlineData("DIALOG Message", 3, "Message")]
    [InlineData("GEOCODE A B C", 3, "B")]
    [InlineData("ASSIGN X = EPIWEEK(OnsetDate, A)", 3, "A")]
    public void MalformedSupportedStatementIsSkippedWithASyntaxWarning(string construct, int line, string command) =>
        AssertSkipped(construct, line, command, $"Unsupported syntax near '{command}'.");

    [Fact]
    public void StatementStarterKeywordsMatchTheGrammarAlternatives()
    {
        // First keyword of each alternative in <Statement> (grammar L76-142), with shared starters listed once.
        string[] expected =
        [
            "ALWAYS", "ASSIGN", "AUTOSEARCH", "BEEP", "CALL", "CLEAR", "COMMANDLINE", "DIALOG", "DISABLE", "ENABLE",
            "EXECUTE", "EXIT", "FILEDIALOG", "GEOCODE", "GETPATH", "GOTO", "GOTOFORM", "GOTOPAGE", "HELP", "HIDE",
            "HIGHLIGHT", "IF", "IOCODE", "LET", "NEWRECORD", "QUIT", "SAVE-RECORD", "SET-NOT-REQUIRED", "SET-REQUIRED",
            "UNDEFINE", "UNHIDE", "UNHIGHLIGHT", "WAITFOR", "WAITFOREXIT", "WAITFORFILEEXISTS",
        ];

        Assert.Equal(expected, Keywords.StatementStarters.OrderBy(word => word, StringComparer.Ordinal));
        Assert.True(Lexer.Tokenize("define")[0].IsKeyword("DEFINE"));
    }

    // Every other command (grammar L76-144), LET and simple assignment (L283-285), the dialog variants (L365-381)
    // and ALWAYS (L275) are reported by their first token and skipped.
    [Theory]
    [InlineData("HIDE A", "HIDE")]
    [InlineData("hide A B", "HIDE")]
    [InlineData("UNHIDE A", "UNHIDE")]
    [InlineData("GOTO A", "GOTO")]
    [InlineData("BEEP", "BEEP")]
    [InlineData("SET-REQUIRED A", "SET-REQUIRED")]
    [InlineData("LET X = \"1\"", "LET")]
    [InlineData("X = \"1\"", "X")]
    [InlineData("DIALOG \"Enter the age\" Age NUMERIC", "DIALOG")]
    [InlineData("DIALOG \"Proceed?\" Answer YN TITLETEXT = \"Check\"", "DIALOG")]
    [InlineData("DIALOG \"Proceed?\" YN", "DIALOG")]
    [InlineData("ALWAYS ENABLE A END", "ALWAYS")]
    [InlineData("ALWAYS\n  IF A = \"1\" THEN ENABLE B END-IF\nEND", "ALWAYS")]
    public void UnsupportedCommandIsSkipped(string construct, string command) =>
        AssertSkipped(construct, 3, command, $"Command {command} is not supported and was skipped.");

    [Fact]
    public void StatementInsideASupportedIfRecoversOnItsOwnAndTheIfSurvives()
    {
        EventSection section = ParseAfter("IF A = \"1\" THEN HIDE B ENABLE C END-IF", out ParsedProgram parsed);

        SourceDiagnostic expected = new(
            DiagnosticSeverity.Warning, 3, "HIDE", "Command HIDE is not supported and was skipped.");
        Assert.Equal(expected, Assert.Single(parsed.Diagnostics));
        Assert.Equal(new[] { expected }, section.Warnings);
        IfStatement statement = Assert.IsType<IfStatement>(Assert.Single(section.Statements));
        Assert.Equal(new[] { "C" }, Assert.IsType<EnableStatement>(Assert.Single(statement.Then)).Fields);
        Assert.Empty(statement.Else);
    }

    [Fact]
    public void WarningsRaisedInsideAnIfThatIsSkippedAreKept()
    {
        EventSection section = ParseAfter("IF A = \"1\" THEN\n  HIDE B\n  ENABLE C\nEND", out ParsedProgram parsed);

        Assert.Equal(
            new[]
            {
                new SourceDiagnostic(DiagnosticSeverity.Warning, 3, "END", BareEndMessage),
                new SourceDiagnostic(
                    DiagnosticSeverity.Warning, 4, "HIDE", "Command HIDE is not supported and was skipped."),
            },
            parsed.Diagnostics);
        Assert.Equal(parsed.Diagnostics, section.Warnings);
        Assert.Empty(section.Statements);
    }

    // Page, Record, View, Form, DefineVariables and Sub blocks (grammar L624-640) are skipped whole: one warning on
    // the block keyword's line, nothing reported for their content, and the following Field block still parses.
    [Theory]
    [InlineData("Page [Page 1]\n Before\n  ENABLE A\n End-Before\nEnd-Page", "PAGE", "Page")]
    [InlineData("Record\n After\n  HIDE A\n End-After\nEnd-Record", "RECORD", "Record")]
    [InlineData("View\n Before\n  ENABLE A\n End-Before\nEnd-View", "VIEW", "View")]
    [InlineData("Form\n After\n  DISABLE A\n End-After\nEnd-Form", "FORM", "Form")]
    [InlineData("DefineVariables\n DEFINE Temp NUMERIC\nEnd-DefineVariables", "DEFINEVARIABLES", "DefineVariables")]
    [InlineData("Sub Recalculate\n ENABLE A\nEnd-Sub", "SUB", "Sub")]
    [InlineData("page [Page 2]\n after\n  GOTO A\n end-after\nend-page", "PAGE", "Page")]
    public void NonEmptyUnsupportedBlockRaisesOneWarning(string block, string command, string blockName)
    {
        ParsedProgram parsed = Parser.Parse(block + "\n" + InField("Following", "After", "ENABLE B"));

        Assert.Equal(
            new SourceDiagnostic(DiagnosticSeverity.Warning, 1, command, $"{blockName} blocks are not run."),
            Assert.Single(parsed.Diagnostics));
        AssertFollowingFieldBlockParsed(parsed, LineCount(block) + 1);
    }

    [Theory]
    [InlineData("Page P1 End-Page")]
    [InlineData("Page P1 Before End-Before End-Page")]
    [InlineData("Page [Page 1]\n Before\n End-Before\n After\n End-After\nEnd-Page")]
    [InlineData("View End-View")]
    [InlineData("Record\nEnd-Record")]
    [InlineData("Record\n // nothing to run yet\nEnd-Record")]
    [InlineData("View\n Before\n End-Before\nEnd-View")]
    [InlineData("Form\nEnd-Form")]
    [InlineData("DefineVariables\nEnd-DefineVariables")]
    [InlineData("Sub Recalculate\nEnd-Sub")]
    public void EmptyUnsupportedBlockRaisesNoWarning(string block)
    {
        ParsedProgram parsed = Parser.Parse(block + "\n" + InField("Following", "After", "ENABLE B"));

        Assert.Empty(parsed.Diagnostics);
        AssertFollowingFieldBlockParsed(parsed, LineCount(block) + 1);
    }

    [Fact]
    public void StatementOutsideAnyBlockIsReportedAndTheNextBlockParses()
    {
        ParsedProgram parsed = Parser.Parse("ENABLE A DISABLE B\n" + InField("Following", "After", "ENABLE B"));

        Assert.Equal(
            new SourceDiagnostic(DiagnosticSeverity.Warning, 1, "ENABLE", "Unsupported syntax near 'ENABLE'."),
            Assert.Single(parsed.Diagnostics));
        AssertFollowingFieldBlockParsed(parsed, 2);
    }

    // Diagnostics name the construct, never a value: string content stays out of every command and message.
    [Theory]
    [InlineData("ASSIGN X = \"fv-sentinel\" & \"b\"", "&", "& is not supported; the statement was skipped.")]
    [InlineData("ENABLE \"fv-sentinel\"", "string literal", "Unsupported syntax near 'string literal'.")]
    [InlineData("DIALOG \"fv-sentinel", "string literal", "Unsupported syntax near 'string literal'.")]
    [InlineData(
        "IF A = \"fv-sentinel\" OR B = \"2\" THEN ENABLE C END-IF",
        "OR",
        "OR is not supported; the IF statement was skipped.")]
    public void DiagnosticsNeverQuoteStringContent(string construct, string command, string message) =>
        AssertSkipped(construct, 3, command, message);

    [Fact]
    public void BlocksListEveryNonEmptySectionInProgramOrder()
    {
        ParsedProgram parsed = Parser.Parse(Lines(
            "Field Sex",
            "  After",
            "    ENABLE Pregnant",
            "  End-After",
            "End-Field",
            "Field LastName",
            "  Before",
            "    DISABLE Pregnant",
            "  End-Before",
            "End-Field",
            "Field Asian",
            "  Click",
            "    ASSIGN Black = (-)",
            "  End-Click",
            "End-Field"));

        Assert.Empty(parsed.Diagnostics);
        Assert.Equal(
            new[]
            {
                new BlockLocation("Sex", "After", 2), new BlockLocation("LastName", "Before", 7),
                new BlockLocation("Asian", "Click", 12),
            },
            parsed.Blocks);
        Assert.Equal(
            new[] { ("Sex", 1), ("LastName", 6), ("Asian", 11) },
            parsed.FieldBlocks.Select(block => (block.Field, block.Line)));
    }

    [Fact]
    public void DiagnosticsOfTheWholeProgramAreOrderedByLineAndSectionsHoldOnlyTheirOwnWarnings()
    {
        ParsedProgram parsed = Parser.Parse(MixedProgram);

        SourceDiagnostic hide = new(
            DiagnosticSeverity.Warning, 3, "HIDE", "Command HIDE is not supported and was skipped.");
        SourceDiagnostic goTo = new(
            DiagnosticSeverity.Warning, 14, "GOTO", "Command GOTO is not supported and was skipped.");
        Assert.Equal(
            new[]
            {
                hide,
                new SourceDiagnostic(DiagnosticSeverity.Warning, 6, "PAGE", "Page blocks are not run."),
                new SourceDiagnostic(DiagnosticSeverity.Info, 13, "GEOCODE", GeocodeInfo),
                goTo,
            },
            parsed.Diagnostics);
        Assert.Collection(
            parsed.FieldBlocks,
            a => Assert.Equal(new[] { hide }, AssertSection(a.After, "After", 2).Warnings),
            g =>
            {
                EventSection click = AssertSection(g.Click, "Click", 12);
                Assert.Equal(new[] { goTo }, click.Warnings);
                Assert.IsType<GeocodeStatement>(Assert.Single(click.Statements));
            });
        Assert.Equal(new[] { new BlockLocation("A", "After", 2), new BlockLocation("G", "Click", 12) }, parsed.Blocks);
    }

    [Fact]
    public void EveryBlockOfAFieldNameIsKeptAndSectionsForReturnsThemInProgramOrder()
    {
        ParsedProgram parsed = Parser.Parse(
            InField("Sex", "After", "ENABLE A") + "\n" + InField("SEX", "After", "ENABLE B"));

        Assert.Empty(parsed.Diagnostics);
        Assert.Equal(
            new[] { new BlockLocation("Sex", "After", 2), new BlockLocation("SEX", "After", 7) },
            parsed.Blocks);
        Assert.Equal(
            new[] { "A", "B" },
            parsed.SectionsFor("sex", "after")
                .Select(section => Assert.IsType<EnableStatement>(Assert.Single(section.Statements)).Fields.Single()));
        Assert.Empty(parsed.SectionsFor("Sex", "Before"));
        Assert.Empty(parsed.SectionsFor("Pregnant", "After"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(" \r\n\t ")]
    public void NullOrBlankProgramIsTheEmptyProgram(string? program)
    {
        ParsedProgram parsed = Parser.Parse(program);

        Assert.Empty(parsed.FieldBlocks);
        Assert.Empty(parsed.Blocks);
        Assert.Empty(parsed.Diagnostics);
    }

    [Fact]
    public void CommentOnlyProgramHasNoBlockAndNoDiagnostic()
    {
        ParsedProgram parsed = Parser.Parse("/*\n\tnothing yet\n*/\n// still nothing\n");

        Assert.Empty(parsed.FieldBlocks);
        Assert.Empty(parsed.Blocks);
        Assert.Empty(parsed.Diagnostics);
    }

    public static TheoryData<string> MalformedPrograms => new()
    {
        "Field",
        "Field X After",
        "End-Field",
        "IF IF IF",
        "\"open",
        "/* open",
        "Page [Page 1] Before HIDE A",
        "Sub Recalculate ENABLE A",
        "Field X After IF A = \"1\" THEN ENABLE B",
        "Field X Click GEOCODE A,",
        "Field X Before ASSIGN X = YEARS(YEARS(YEARS(",
        "Field X After End-Before End-Click End-Field",
        "Field X After ELSE END-IF END End-After End-Field",
        "Field X After ENABLE * EXCEPT A End-After End-Field",
        "Field X After After End-After End-After End-Field",
        "Field 5 After ENABLE A End-After End-Field",
        "\0 ~ ` \u00AC",
        // These are malformed because their closers are missing, not because of their nesting depth.
        InField("Deep", "After", string.Concat(Enumerable.Repeat("IF A = \"1\" THEN ", 500))),
        InField("Deep", "After", "ASSIGN X = " + string.Concat(Enumerable.Repeat("YEARS(", 500))),
    };

    [Theory]
    [MemberData(nameof(MalformedPrograms))]
    public void MalformedProgramNeverThrowsAndIsNeverSilentlyIgnored(string program)
    {
        ParsedProgram? parsed = null;

        Exception? thrown = Record.Exception(() => parsed = Parser.Parse(program));

        Assert.Null(thrown);
        ParsedProgram result = Assert.IsType<ParsedProgram>(parsed);
        Assert.NotEmpty(result.Diagnostics);
        Assert.All(
            result.Diagnostics,
            diagnostic =>
            {
                Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
                Assert.True(diagnostic.Line >= 1, $"Diagnostic '{diagnostic.Message}' has line {diagnostic.Line}.");
                Assert.False(string.IsNullOrEmpty(diagnostic.Command));

                // The text of an unterminated string or comment never reaches a diagnostic.
                Assert.DoesNotContain("open", diagnostic.Message, StringComparison.Ordinal);
            });
    }

    // At EOF, report the missing closer only once, even if the identifier or an event terminator is also missing.
    [Theory]
    [InlineData("Page", 1)]
    [InlineData("Page P1", 1)]
    [InlineData("Page P Before", 1)]
    [InlineData("Page P\nBefore", 2)]
    [InlineData("Page P1\nBefore\nEnd-Before\n", 4)]
    [InlineData("Sub", 1)]
    [InlineData("DefineVariables", 1)]
    public void UnterminatedEmptyUnsupportedBlockNeverThrows(string program, int line)
    {
        ParsedProgram? parsed = null;

        Exception? thrown = Record.Exception(() => parsed = Parser.Parse(program));

        Assert.Null(thrown);
        ParsedProgram result = Assert.IsType<ParsedProgram>(parsed);
        Assert.Empty(result.FieldBlocks);
        Assert.Empty(result.Blocks);
        var expected = new SourceDiagnostic(DiagnosticSeverity.Warning, line, "end of program",
            "Unsupported syntax near 'end of program'.");
        Assert.Equal(expected, Assert.Single(result.Diagnostics));
        Assert.Equal(expected.ToDiagnostic("Synthetic"),
            Assert.Single(new CheckCodeInterpreter().Analyze("Synthetic", program)));
    }

    [Theory]
    [InlineData("Page\nBefore\nEnd-Before\nEnd-Page", "BEFORE")]
    [InlineData("Sub\nEnd-Sub", "END-SUB")]
    [InlineData("Sub\nBefore\nEnd-Before\nEnd-Sub", "BEFORE")]
    public void UnsupportedBlockWithMatchingEndStillRequiresItsIdentifier(string block, string offendingToken)
    {
        ParsedProgram parsed = Parser.Parse(block + "\n" + InField("Following", "After", "ENABLE B"));

        Assert.Equal(
            new SourceDiagnostic(DiagnosticSeverity.Warning, 2, offendingToken,
                $"Unsupported syntax near '{offendingToken}'."),
            Assert.Single(parsed.Diagnostics));
        AssertFollowingFieldBlockParsed(parsed, LineCount(block) + 1);
    }

    [Theory]
    [InlineData("\"private value\"", "string literal")]
    [InlineData("123456", "number literal")]
    public void UnsupportedBlockHeaderDiagnosticNamesTheLiteralKindOnly(string literal, string literalKind)
    {
        ParsedProgram parsed = Parser.Parse($"Page\n{literal}\nEnd-Page");

        Assert.Equal(
            new[]
            {
                new SourceDiagnostic(DiagnosticSeverity.Warning, 1, "PAGE", "Page blocks are not run."),
                new SourceDiagnostic(DiagnosticSeverity.Warning, 2, literalKind,
                    $"Unsupported syntax near '{literalKind}'."),
            },
            parsed.Diagnostics);
    }

    [Fact]
    public void UnsupportedBlockReportsMissingIdentifierAndCloserAtDistinctTokens()
    {
        ParsedProgram parsed = Parser.Parse("Page\nBefore\nEnd-Before\n" + InField("Following", "After", "ENABLE B"));

        Assert.Collection(
            parsed.Diagnostics,
            warning => Assert.Equal(
                new SourceDiagnostic(DiagnosticSeverity.Warning, 2, "BEFORE", "Unsupported syntax near 'BEFORE'."),
                warning),
            warning => Assert.Equal(
                new SourceDiagnostic(DiagnosticSeverity.Warning, 4, "FIELD", "Unsupported syntax near 'FIELD'."),
                warning));
        AssertFollowingFieldBlockParsed(parsed, 4);
    }

    [Fact]
    public void ACloserAlreadyPairedWithAnInnerBlockDoesNotCloseTheOuterBlock()
    {
        ParsedProgram parsed = Parser.Parse("Page P1\nPage P2 End-Page\n" + InField("Following", "After", "ENABLE B"));

        Assert.Equal(
            new SourceDiagnostic(DiagnosticSeverity.Warning, 2, "PAGE", "Unsupported syntax near 'PAGE'."),
            Assert.Single(parsed.Diagnostics));
        AssertFollowingFieldBlockParsed(parsed, 3);
    }

    [Fact]
    public void ParsingTheSameTextAlwaysGivesTheSameResult()
    {
        string program = MixedProgram + "\n" + FoodHistoryProgram;
        ParsedProgram first = Parser.Parse(program);
        var results = new ParsedProgram[16];

        Parallel.For(0, results.Length, index => results[index] = Parser.Parse(program));

        Assert.All(
            results.Append(Parser.Parse(program)),
            result =>
            {
                Assert.Equal(first.Blocks, result.Blocks);
                Assert.Equal(first.Diagnostics, result.Diagnostics);
                Assert.Equal(
                    first.FieldBlocks.Select(block => (block.Field, block.Line)),
                    result.FieldBlocks.Select(block => (block.Field, block.Line)));
            });
    }

    private static string InField(string field, string section, string body) =>
        $"Field {field}\n {section}\n {body}\n End-{section}\nEnd-Field";

    private static string Lines(params string[] lines) => string.Join("\n", lines);

    private static int LineCount(string text) => text.Count(character => character == '\n') + 1;

    // An identifier reference on line 3, the body line of InField.
    private static IdentifierRef Id(string name) => new(name, 3);

    private static EventSection ParseAfter(string body, out ParsedProgram parsed) =>
        ParseSection(InField("F", "After", body), out parsed);

    // Parses a program holding one field block with one section, and returns that section.
    private static EventSection ParseSection(string program, out ParsedProgram parsed)
    {
        parsed = Parser.Parse(program);
        FieldBlock block = Assert.Single(parsed.FieldBlocks);
        return Assert.Single(new[] { block.Before, block.After, block.Click }.OfType<EventSection>());
    }

    private static EventSection AssertSection(EventSection? section, string eventName, int line)
    {
        EventSection actual = Assert.IsType<EventSection>(section);
        Assert.Equal((eventName, line, false), (actual.Event, actual.Line, actual.IsEmpty));
        return actual;
    }

    // The construct is the only diagnosed item, it reaches no node, and the ENABLE on the following line still
    // parses, so the skip stops exactly at the next statement.
    private static void AssertSkipped(string construct, int line, string command, string message)
    {
        EventSection section = ParseAfter(construct + "\nENABLE " + SentinelField, out ParsedProgram parsed);

        SourceDiagnostic expected = new(DiagnosticSeverity.Warning, line, command, message);
        Assert.Equal(expected, Assert.Single(parsed.Diagnostics));
        Assert.Equal(new[] { expected }, section.Warnings);
        EnableStatement sentinel = Assert.IsType<EnableStatement>(Assert.Single(section.Statements));
        Assert.Equal(new[] { SentinelField }, sentinel.Fields);
        Assert.Equal(3 + LineCount(construct), sentinel.Line);
    }

    private static void AssertFollowingFieldBlockParsed(ParsedProgram parsed, int fieldLine)
    {
        FieldBlock block = Assert.Single(parsed.FieldBlocks);
        Assert.Equal(("Following", fieldLine), (block.Field, block.Line));
        EventSection after = AssertSection(block.After, "After", fieldLine + 1);
        Assert.Equal(new[] { "B" }, Assert.IsType<EnableStatement>(Assert.Single(after.Statements)).Fields);
        Assert.Equal(new[] { new BlockLocation("Following", "After", fieldLine + 1) }, parsed.Blocks);
    }

    private static void AssertSeededSexBranches(EventSection section, int ifLine)
    {
        IfStatement statement = Assert.IsType<IfStatement>(Assert.Single(section.Statements));
        Assert.Equal(ifLine, statement.Line);
        Assert.Equal(
            new Comparison(new IdentifierRef("Sex", ifLine), new StringLiteral("1", ifLine), false, ifLine),
            Assert.Single(statement.Condition.Terms));
        Statement enable = Assert.Single(statement.Then);
        AssertFields(Assert.IsType<EnableStatement>(enable).Fields, ifLine + 1, enable);
        Assert.Collection(
            statement.Else,
            disable => AssertFields(Assert.IsType<DisableStatement>(disable).Fields, ifLine + 3, disable),
            clear => AssertFields(Assert.IsType<ClearStatement>(clear).Fields, ifLine + 4, clear));
    }

    private static void AssertFields(IReadOnlyList<string> fields, int line, Statement statement)
    {
        Assert.Equal(new[] { "Pregnant" }, fields);
        Assert.Equal(line, statement.Line);
    }
}

internal static class NestingTestStack
{
    internal static string Repeat(string text, int count) => string.Concat(Enumerable.Repeat(text, count));

    internal static void Run(bool smallStack, Action action)
    {
        if (!smallStack)
        {
            action();
            return;
        }

        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception exception)
            {
                failure = ExceptionDispatchInfo.Capture(exception);
            }
        }, 256 * 1024)
        { IsBackground = true };
        thread.Start();
        thread.Join();
        failure?.Throw();
    }
}
