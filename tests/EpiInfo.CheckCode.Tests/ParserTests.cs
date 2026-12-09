using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using EpiInfo.CheckCode.Parsing;
using EpiInfo.Domain.Contracts;
using Xunit;

namespace EpiInfo.CheckCode.Tests;

/// <summary>
/// Tests of <see cref="Parser.Parse"/> against the restricted grammar the parser accepts: the block structure,
/// statements and precedence of <c>Epi.Core.EnterInterpreter/grammar/EpiInfo.Enter.Grammar.grm</c> cut down to the
/// subset (FIELD blocks L620-627, IF L434-437, ENABLE/DISABLE/CLEAR L423-425/L301/L168, ASSIGN L281, DIALOG L364 and
/// L383-385, GEOCODE L636, AND/NOT/= L490-497, values L525-529). Every other construct must be diagnosed with its
/// fixed sentence and must never reach the syntax tree. All programs are synthetic; every case is database-free.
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

    private static readonly string SyntheticBranchProgram = Lines(
        "/* Panel state rules.",
        "\tThe details panel is available only in edit mode.",
        "*/",
        string.Empty,
        "field ModeChoice",
        "\tafter",
        "\t\tIF ModeChoice = \"edit\" THEN",
        "\t\t\tENABLE DetailsPanel",
        "\t\tELSE",
        "\t\t\tDISABLE DetailsPanel",
        "\t\t\tCLEAR DetailsPanel",
        "\t\tend-if",
        "\tend-after",
        "end-field",
        string.Empty,
        "field EntryLabel",
        "\tbefore",
        "\t\t// Refresh the panel when entering the label.",
        "\t\tIF ModeChoice = \"edit\" THEN",
        "\t\t\tENABLE DetailsPanel",
        "\t\tELSE",
        "\t\t\tDISABLE DetailsPanel",
        "\t\t\tCLEAR DetailsPanel",
        "\t\tend-if",
        "\tend-before",
        "end-field");

    private static readonly string SyntheticMixedSectionProgram = Lines(
        "field OpenedOn",
        "\tafter",
        "\t\tASSIGN SPANYEARS = YEARS(OpenedOn, ClosedOn)",
        "\tend-after",
        "end-field",
        string.Empty,
        "field LocatePlace",
        "\tclick",
        "\t\tGEOCODE PlaceLabel, NorthAxis, EastAxis",
        "\tend-click",
        "end-field",
        string.Empty,
        "field ClosedOn",
        "\tafter",
        "\t\tASSIGN ClosingWeek = EPIWEEK(ClosedOn)",
        "\tend-after",
        "end-field",
        string.Empty,
        "field UseAmber",
        "\tclick",
        "\t\tASSIGN UseCyan = (-)",
        "\t\tASSIGN UsePlum = (-)",
        "\tend-click",
        "end-field",
        string.Empty,
        "field UseCyan",
        "\tclick",
        "\t\tASSIGN UsePlum = (-)",
        "\t\tASSIGN UseAmber = (-)",
        "\tend-click",
        "end-field",
        string.Empty,
        "field UsePlum",
        "\tclick",
        "\t\tASSIGN UseAmber = (-)",
        "\t\tASSIGN UseCyan = (-)",
        "\tend-click",
        "end-field",
        string.Empty,
        "field ReviewEntry",
        "\tafter",
        "\t\tIF NOT SpanYears = (.)",
        "\t\t   AND IsConfirmed = (-) THEN",
        "\t\t\tDIALOG \"Confirm the entry's 'span' before continuing.\"",
        "\t\tend-if",
        "\tend-after",
        "end-field");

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
        { "ASSIGN X = YEARS(OpenedOn, ClosedOn)", new YearsCall(Id("OpenedOn"), Id("ClosedOn"), 3) },
        { "ASSIGN X = years(OpenedOn, (.))", new YearsCall(Id("OpenedOn"), new MissingLiteral(3), 3) },
        { "ASSIGN X = EPIWEEK(LoggedOn)", new EpiWeekCall(Id("LoggedOn"), null, 3) },
        { "ASSIGN X = EPIWEEK(LoggedOn, 2)", new EpiWeekCall(Id("LoggedOn"), 2d, 3) },
        { "ASSIGN X = EpiWeek(\"01-15-2011\", 1)", new EpiWeekCall(new StringLiteral("01-15-2011", 3), 1d, 3) },
        { "ASSIGN X = (-)", new FalseLiteral(3) },
        { "ASSIGN X = (.)", new MissingLiteral(3) },
        { "ASSIGN X = \"t\"", new StringLiteral("t", 3) },
        { "ASSIGN X = \"\"", new StringLiteral(string.Empty, 3) },
        { "ASSIGN X = Y", Id("Y") },
        { "ASSIGN X = [Opening Date]", Id("Opening Date") },
    };

    [Fact]
    public void FieldBlockWithBeforeAfterAndClickSectionsInGrammarOrderParsesEachSection()
    {
        ParsedProgram parsed = Parser.Parse(Lines(
            "Field ModeChoice",
            " Before",
            "  DISABLE DetailsPanel",
            " End-Before",
            " After",
            "  ENABLE DetailsPanel",
            " End-After",
            " Click",
            "  CLEAR DetailsPanel",
            " End-Click",
            "End-Field"));

        Assert.Empty(parsed.Diagnostics);
        FieldBlock block = Assert.Single(parsed.FieldBlocks);
        Assert.Equal(("ModeChoice", 1), (block.Field, block.Line));
        EventSection before = AssertSection(block.Before, "Before", 2);
        EventSection after = AssertSection(block.After, "After", 5);
        EventSection click = AssertSection(block.Click, "Click", 8);
        Assert.Equal(new[] { "DetailsPanel" }, Assert.IsType<DisableStatement>(Assert.Single(before.Statements)).Fields);
        Assert.Equal(new[] { "DetailsPanel" }, Assert.IsType<EnableStatement>(Assert.Single(after.Statements)).Fields);
        Assert.Equal(new[] { "DetailsPanel" }, Assert.IsType<ClearStatement>(Assert.Single(click.Statements)).Fields);
        Assert.Equal(
            new[]
            {
                new BlockLocation("ModeChoice", "Before", 2), new BlockLocation("ModeChoice", "After", 5),
                new BlockLocation("ModeChoice", "Click", 8),
            },
            parsed.Blocks);
    }

    [Fact]
    public void FieldBlockWithOnlyAnAfterSectionHasNoOtherSection()
    {
        ParsedProgram parsed = Parser.Parse(InField("ModeChoice", "After", "ENABLE DetailsPanel"));

        Assert.Empty(parsed.Diagnostics);
        FieldBlock block = Assert.Single(parsed.FieldBlocks);
        Assert.Null(block.Before);
        Assert.Null(block.Click);
        AssertSection(block.After, "After", 2);
        Assert.Equal(new[] { new BlockLocation("ModeChoice", "After", 2) }, parsed.Blocks);
    }

    [Fact]
    public void ExplicitEmptyAndCommentOnlySectionsAreKeptAndListedInBlocks()
    {
        ParsedProgram parsed = Parser.Parse(Lines(
            "Field ModeChoice",
            " Before",
            " End-Before",
            " After",
            "  ENABLE DetailsPanel",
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
                new BlockLocation("ModeChoice", "Before", 2),
                new BlockLocation("ModeChoice", "After", 4),
                new BlockLocation("ModeChoice", "Click", 7),
            },
            parsed.Blocks);
    }

    [Fact]
    public void InlineIfElseParsesBothBranchesOnTheSameLine()
    {
        EventSection section = ParseAfter(
            "IF ModeChoice = \"edit\" THEN ENABLE DetailsPanel ELSE DISABLE DetailsPanel CLEAR DetailsPanel END-IF",
            out ParsedProgram parsed);

        Assert.Empty(parsed.Diagnostics);
        AssertPanelBranches(section, ifLine: 3, enableLine: 3, disableLine: 3, clearLine: 3);
    }

    [Fact]
    public void IfWithoutElseHasAnEmptyElseBranch()
    {
        EventSection section = ParseAfter("IF ModeChoice = \"1\" THEN ENABLE DetailsPanel END-IF", out ParsedProgram parsed);

        Assert.Empty(parsed.Diagnostics);
        IfStatement statement = Assert.IsType<IfStatement>(Assert.Single(section.Statements));
        Assert.Equal(new[] { "DetailsPanel" }, Assert.IsType<EnableStatement>(Assert.Single(statement.Then)).Fields);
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

        NestingTestStack.Run(depth, smallStack, () =>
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
        EventSection section = ParseAfter("ASSIGN SPANYEARS = YEARS(OpenedOn, ClosedOn)", out ParsedProgram parsed);

        Assert.Empty(parsed.Diagnostics);
        AssignStatement assign = Assert.IsType<AssignStatement>(Assert.Single(section.Statements));
        Assert.Equal("SPANYEARS", assign.Target);
    }

    [Theory]
    [InlineData("DIALOG \"Check the value.\"", null)]
    [InlineData("DIALOG \"Check the value.\" TITLETEXT = \"Value Review\"", "Value Review")]
    [InlineData("dialog \"Check the value.\" titletext = \"Value Review\"", "Value Review")]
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
            InField("LocatePlace", "Click", "GEOCODE PlaceLabel, NorthAxis, EastAxis"),
            out ParsedProgram parsed);

        Assert.Equal(
            new GeocodeStatement("PlaceLabel", "NorthAxis", "EastAxis", 3),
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
            "IF NOT SampleReading = (.) AND IsConfirmed = (-) THEN ENABLE X END-IF",
            out ParsedProgram parsed);

        Assert.Empty(parsed.Diagnostics);
        IfStatement statement = Assert.IsType<IfStatement>(Assert.Single(section.Statements));
        Assert.Equal(
            new[]
            {
                new Comparison(Id("SampleReading"), new MissingLiteral(3), true, 3),
                new Comparison(Id("IsConfirmed"), new FalseLiteral(3), false, 3),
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
            "field [Entry Label]",
            "after",
            "If [Mode Code] = \"1\" tHeN",
            "eNaBlE [My Field]",
            "end-if",
            "END-after",
            "End-FIELD"));

        Assert.Empty(parsed.Diagnostics);
        FieldBlock block = Assert.Single(parsed.FieldBlocks);
        Assert.Equal("Entry Label", block.Field);
        EventSection after = AssertSection(block.After, "After", 2);
        IfStatement statement = Assert.IsType<IfStatement>(Assert.Single(after.Statements));
        Assert.Equal(
            new Comparison(Id("Mode Code"), new StringLiteral("1", 3), false, 3),
            Assert.Single(statement.Condition.Terms));
        Assert.Equal(new[] { "My Field" }, Assert.IsType<EnableStatement>(Assert.Single(statement.Then)).Fields);
        Assert.Equal(new[] { new BlockLocation("Entry Label", "After", 2) }, parsed.Blocks);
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
    public void SyntheticAfterAndBeforeBlocksParseBothBranchesWithoutDiagnostics()
    {
        ParsedProgram parsed = Parser.Parse(SyntheticBranchProgram);

        Assert.Empty(parsed.Diagnostics);
        Assert.Equal(
            new[] { new BlockLocation("ModeChoice", "After", 6), new BlockLocation("EntryLabel", "Before", 17) },
            parsed.Blocks);
        Assert.Collection(
            parsed.FieldBlocks,
            block => AssertPanelBranches(
                AssertOnlySection(block, "ModeChoice", 5, "After", 6),
                ifLine: 7, enableLine: 8, disableLine: 10, clearLine: 11),
            block => AssertPanelBranches(
                AssertOnlySection(block, "EntryLabel", 16, "Before", 17),
                ifLine: 19, enableLine: 20, disableLine: 22, clearLine: 23));
    }

    [Fact]
    public void SyntheticMixedSectionsParseWithTheGeocodeInfoAsTheOnlyDiagnostic()
    {
        ParsedProgram parsed = Parser.Parse(SyntheticMixedSectionProgram);

        Assert.Equal(
            new SourceDiagnostic(DiagnosticSeverity.Info, 9, "GEOCODE", GeocodeInfo),
            Assert.Single(parsed.Diagnostics));
        Assert.Equal(
            new[]
            {
                new BlockLocation("OpenedOn", "After", 2),
                new BlockLocation("LocatePlace", "Click", 8),
                new BlockLocation("ClosedOn", "After", 14),
                new BlockLocation("UseAmber", "Click", 20),
                new BlockLocation("UseCyan", "Click", 27),
                new BlockLocation("UsePlum", "Click", 34),
                new BlockLocation("ReviewEntry", "After", 41),
            },
            parsed.Blocks);
        Assert.Collection(
            parsed.FieldBlocks,
            block => Assert.Equal(
                new AssignStatement(
                    "SPANYEARS", new YearsCall(new IdentifierRef("OpenedOn", 3), new IdentifierRef("ClosedOn", 3), 3), 3),
                Assert.Single(AssertOnlySection(block, "OpenedOn", 1, "After", 2).Statements)),
            block => Assert.Equal(
                new GeocodeStatement("PlaceLabel", "NorthAxis", "EastAxis", 9),
                Assert.Single(AssertOnlySection(block, "LocatePlace", 7, "Click", 8).Statements)),
            block => Assert.Equal(
                new AssignStatement("ClosingWeek", new EpiWeekCall(new IdentifierRef("ClosedOn", 15), null, 15), 15),
                Assert.Single(AssertOnlySection(block, "ClosedOn", 13, "After", 14).Statements)),
            block => Assert.Equal(
                new Statement[]
                {
                    new AssignStatement("UseCyan", new FalseLiteral(21), 21),
                    new AssignStatement("UsePlum", new FalseLiteral(22), 22),
                },
                AssertOnlySection(block, "UseAmber", 19, "Click", 20).Statements),
            block => Assert.Equal(
                new Statement[]
                {
                    new AssignStatement("UsePlum", new FalseLiteral(28), 28),
                    new AssignStatement("UseAmber", new FalseLiteral(29), 29),
                },
                AssertOnlySection(block, "UseCyan", 26, "Click", 27).Statements),
            block => Assert.Equal(
                new Statement[]
                {
                    new AssignStatement("UseAmber", new FalseLiteral(35), 35),
                    new AssignStatement("UseCyan", new FalseLiteral(36), 36),
                },
                AssertOnlySection(block, "UsePlum", 33, "Click", 34).Statements),
            block =>
            {
                EventSection review = AssertOnlySection(block, "ReviewEntry", 40, "After", 41);
                IfStatement check = Assert.IsType<IfStatement>(Assert.Single(review.Statements));
                Assert.Equal(42, check.Line);
                Assert.Equal(42, check.Condition.Line);
                Assert.Equal(
                    new[]
                    {
                        new Comparison(new IdentifierRef("SpanYears", 42), new MissingLiteral(42), true, 42),
                        new Comparison(new IdentifierRef("IsConfirmed", 43), new FalseLiteral(43), false, 43),
                    },
                    check.Condition.Terms);
                Assert.Equal(
                    new DialogStatement("Confirm the entry's 'span' before continuing.", null, 44),
                    Assert.Single(check.Then));
                Assert.Empty(check.Else);
            });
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
    [InlineData("ASSIGN X = YEARS(OpenedOn, 5)", 3, "number literal")]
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
    [InlineData("ASSIGN X = EPIWEEK(LoggedOn, A)", 3, "A")]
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

    public static TheoryData<string, string> UnsupportedDialogVariants
    {
        get
        {
            // Each dialog variant in grammar L365-381, with and without TITLETEXT. The list uses L185-187.
            string[] operands =
            [
                "ResultValue",
                "ResultValue TEXTINPUT",
                "ResultValue TEXTINPUT \"AA\"",
                "ResultValue NUMERIC",
                "ResultValue NUMERIC \"##\"",
                "ResultValue DBVALUES Dataset ColumnName",
                "ResultValue YN",
                "ResultValue DBVIEWS",
                "ResultValue DATABASES",
                "ResultValue DBVARIABLES",
                "ResultValue \"Amber\", \"Cyan\"",
                "ResultValue READ",
                "ResultValue READ \"Notes|*.txt\"",
                "ResultValue WRITE",
                "ResultValue WRITE \"Notes|*.txt\"",
                "ResultValue DATEFORMAT",
                "ResultValue TIMEFORMAT",
                "ResultValue DATETIMEFORMAT",
                "ResultValue DATEFORMAT \"yyyy-MM-dd\"",
                "ResultValue DATETIMEFORMAT \"yyyy-MM-dd HH:mm\"",
                "ResultValue TIMEFORMAT \"HH:mm\"",
            ];
            var variants = new TheoryData<string, string>();
            foreach (string operand in operands)
            {
                string dialog = $"DIALOG \"Choose a value\" {operand}";
                variants.Add(dialog, "DIALOG");
                variants.Add(dialog + " TITLETEXT = \"Prompt\"", "DIALOG");
            }

            return variants;
        }
    }

    // Unsupported commands are reported by their first token and skipped, including CALL, FILEDIALOG and GETPATH
    // (grammar L540, L563-574), LET and simple assignment (L283-285), dialog variants and ALWAYS (L275).
    [Theory]
    [InlineData("HIDE A", "HIDE")]
    [InlineData("hide A B", "HIDE")]
    [InlineData("UNHIDE A", "UNHIDE")]
    [InlineData("GOTO A", "GOTO")]
    [InlineData("BEEP", "BEEP")]
    [InlineData("SET-REQUIRED A", "SET-REQUIRED")]
    [InlineData("CALL RefreshPanel", "CALL")]
    [InlineData("FILEDIALOG ChosenFile", "FILEDIALOG")]
    [InlineData("FILEDIALOG ChosenFile, \"Notes|*.txt\"", "FILEDIALOG")]
    [InlineData("GETPATH ChosenFolder", "GETPATH")]
    [InlineData("GETPATH ChosenFolder \"Choose a folder\"", "GETPATH")]
    [InlineData("LET X = \"1\"", "LET")]
    [InlineData("X = \"1\"", "X")]
    [InlineData("DIALOG \"Proceed?\" YN", "DIALOG")]
    [InlineData("ALWAYS ENABLE A END", "ALWAYS")]
    [InlineData("ALWAYS\n  IF A = \"1\" THEN ENABLE B END-IF\nEND", "ALWAYS")]
    [MemberData(nameof(UnsupportedDialogVariants))]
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
            "Field ModeChoice",
            "  After",
            "    ENABLE DetailsPanel",
            "  End-After",
            "End-Field",
            "Field EntryLabel",
            "  Before",
            "    DISABLE DetailsPanel",
            "  End-Before",
            "End-Field",
            "Field UseAmber",
            "  Click",
            "    ASSIGN UseCyan = (-)",
            "  End-Click",
            "End-Field"));

        Assert.Empty(parsed.Diagnostics);
        Assert.Equal(
            new[]
            {
                new BlockLocation("ModeChoice", "After", 2), new BlockLocation("EntryLabel", "Before", 7),
                new BlockLocation("UseAmber", "Click", 12),
            },
            parsed.Blocks);
        Assert.Equal(
            new[] { ("ModeChoice", 1), ("EntryLabel", 6), ("UseAmber", 11) },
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
            InField("ModeChoice", "After", "ENABLE A") + "\n" + InField("MODECHOICE", "After", "ENABLE B"));

        Assert.Empty(parsed.Diagnostics);
        Assert.Equal(
            new[] { new BlockLocation("ModeChoice", "After", 2), new BlockLocation("MODECHOICE", "After", 7) },
            parsed.Blocks);
        Assert.Equal(
            new[] { "A", "B" },
            parsed.SectionsFor("modechoice", "after")
                .Select(section => Assert.IsType<EnableStatement>(Assert.Single(section.Statements)).Fields.Single()));
        Assert.Empty(parsed.SectionsFor("ModeChoice", "Before"));
        Assert.Empty(parsed.SectionsFor("DetailsPanel", "After"));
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
    public async Task ConcurrentParsesOfDistinctProgramsKeepTheirCompleteSyntax()
    {
        string[] programs =
        [
            SyntheticBranchProgram,
            SyntheticMixedSectionProgram,
            MixedProgram,
            InField("AuditEntry", "Before", Lines(
                "IF YEARS((.), EntryDate) = EPIWEEK(EntryDate, 2) AND Label = \"ready\" THEN",
                "  IF IsReady = (-) THEN ASSIGN StatusLabel = Label",
                "  ELSE DIALOG \"Check the entry.\" TITLETEXT = \"Review\" END-IF",
                "ELSE HIDE Details CLEAR StatusLabel END-IF")),
        ];
        var options = new JsonSerializerOptions
        {
            TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { IncludeSyntaxNodeTypes } },
        };

        (ParsedProgram Tree, string Snapshot) ParseAndSnapshot(string program)
        {
            ParsedProgram tree = Parser.Parse(program);
            return (tree, JsonSerializer.Serialize(tree, options));
        }

        var sequential = programs.Select(ParseAndSnapshot).ToArray();
        using var start = new Barrier(programs.Length);
        var tasks = programs.Select(program => Task.Factory.StartNew(
            () =>
            {
                if (!start.SignalAndWait(TimeSpan.FromSeconds(10)))
                {
                    throw new TimeoutException("The concurrent parser workers did not reach the start barrier.");
                }

                return ParseAndSnapshot(program);
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default)).ToArray();
        var concurrent = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(30));

        for (int index = 0; index < programs.Length; index++)
        {
            Assert.Equal(sequential[index].Snapshot, concurrent[index].Snapshot);
            Assert.Equal(sequential[index].Snapshot, JsonSerializer.Serialize(sequential[index].Tree, options));
            Assert.Equal(concurrent[index].Snapshot, JsonSerializer.Serialize(concurrent[index].Tree, options));
        }
    }

    // Keep the concrete node kind and operands at every nesting level, rather than comparing list references.
    private static void IncludeSyntaxNodeTypes(JsonTypeInfo info)
    {
        Type[] nodeTypes = info.Type == typeof(Statement)
            ? [typeof(IfStatement), typeof(EnableStatement), typeof(DisableStatement), typeof(ClearStatement),
                typeof(AssignStatement), typeof(DialogStatement), typeof(GeocodeStatement)]
            : info.Type == typeof(Expr)
                ? [typeof(IdentifierRef), typeof(StringLiteral), typeof(MissingLiteral), typeof(FalseLiteral),
                    typeof(YearsCall), typeof(EpiWeekCall)]
                : [];
        if (nodeTypes.Length == 0)
        {
            return;
        }

        var polymorphism = new JsonPolymorphismOptions();
        foreach (Type nodeType in nodeTypes)
        {
            polymorphism.DerivedTypes.Add(new JsonDerivedType(nodeType, nodeType.Name));
        }

        info.PolymorphismOptions = polymorphism;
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

    private static EventSection AssertOnlySection(
        FieldBlock block, string field, int fieldLine, string eventName, int eventLine)
    {
        Assert.Equal((field, fieldLine), (block.Field, block.Line));
        EventSection section = AssertSection(
            Assert.Single(new[] { block.Before, block.After, block.Click }.OfType<EventSection>()), eventName, eventLine);
        Assert.Same(section, eventName switch
        {
            "Before" => block.Before,
            "After" => block.After,
            _ => block.Click,
        });
        Assert.Empty(section.Warnings);
        return section;
    }

    private static void AssertPanelBranches(EventSection section, int ifLine, int enableLine, int disableLine, int clearLine)
    {
        IfStatement statement = Assert.IsType<IfStatement>(Assert.Single(section.Statements));
        Assert.Equal(ifLine, statement.Line);
        Assert.Equal(ifLine, statement.Condition.Line);
        Assert.Equal(
            new Comparison(new IdentifierRef("ModeChoice", ifLine), new StringLiteral("edit", ifLine), false, ifLine),
            Assert.Single(statement.Condition.Terms));
        EnableStatement enable = Assert.IsType<EnableStatement>(Assert.Single(statement.Then));
        Assert.Equal(("DetailsPanel", enableLine), (Assert.Single(enable.Fields), enable.Line));
        Assert.Collection(
            statement.Else,
            node =>
            {
                DisableStatement disable = Assert.IsType<DisableStatement>(node);
                Assert.Equal(("DetailsPanel", disableLine), (Assert.Single(disable.Fields), disable.Line));
            },
            node =>
            {
                ClearStatement clear = Assert.IsType<ClearStatement>(node);
                Assert.Equal(("DetailsPanel", clearLine), (Assert.Single(clear.Fields), clear.Line));
            });
    }
}

// The small stack exposes unintended recursion. A runtime stack overflow cannot be caught;
// isolating it would require a separate test executable.
internal static class NestingTestStack
{
    private const int RunTimeoutSeconds = 120;

    internal static string Repeat(string text, int count) => string.Concat(Enumerable.Repeat(text, count));

    internal static void Run(int depth, bool smallStack, Action action)
    {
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
        }, smallStack ? 256 * 1024 : 0)
        { IsBackground = true };
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(RunTimeoutSeconds)))
        {
            string stackMode = smallStack ? "small stack (256 KB)" : "runtime default stack";
            throw new TimeoutException($"Nesting test at depth {depth} timed out after {RunTimeoutSeconds} seconds on the {stackMode}.");
        }

        failure?.Throw();
    }
}
