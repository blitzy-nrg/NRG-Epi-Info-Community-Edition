using System.Globalization;
using System.Reflection;
using EpiInfo.CheckCode.Evaluation;
using EpiInfo.CheckCode.Functions;
using EpiInfo.CheckCode.Parsing;
using EpiInfo.Domain.Contracts;
using Xunit;

namespace EpiInfo.CheckCode.Tests;

/// <summary>
/// Tests that <see cref="CheckCodeInterpreter"/> is stateless: a call's result depends only on its own arguments, never
/// on an earlier call, on the order of calls, or on calls running at the same time on the same instance. Legacy kept
/// the interpreter alive across events (<c>RunTimeView</c>) and <c>Rule_EPIWEEK</c> kept the last date and first day
/// of the week in instance fields, so a missing date reused the previous call's date and a first day, once given,
/// stuck (C-22). Every case here compares a call on a shared instance with the same call on a fresh instance, and the
/// programs are the seeded ones of <c>testdata/sql/03_forms.sql</c>. Every case is database-free.
/// </summary>
public sealed class StatelessnessTests
{
    private const string CaseReport = "CaseReport";
    private const string FoodHistory = "FoodHistory";
    private const string Synthetic = "Synthetic";
    private const string FieldAfter = "FieldAfter";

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

    // The first three blocks of the FoodHistory program of testdata/sql/03_forms.sql (metaViews.CheckCode, L55-74),
    // line for line: DOB After (YEARS) on line 6, GetCoordinates Click (GEOCODE) on line 12 and OnsetDate After
    // (EPIWEEK) on line 18.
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
        string.Empty);

    // A program whose only finding is the warning for the unsupported HIDE on line 3.
    private static readonly string HideProgram = string.Join(
        "\n",
        "Field A",
        "\tAfter",
        "\t\tHIDE B",
        "\t\tENABLE C",
        "\tEnd-After",
        "End-Field",
        string.Empty);

    private static readonly string FirstDayTwoProgram = AfterBlock("D", "ASSIGN W = EPIWEEK(D, 2)");

    private static readonly string DefaultFirstDayProgram = AfterBlock("D", "ASSIGN W = EPIWEEK(D)");

    /// <summary>Pairs of field events whose results differ; each pair is run in both orders.</summary>
    public static TheoryData<string, string> CasePairs => new()
    {
        { nameof(SexOne), nameof(SexTwo) },
        { nameof(AgeKnown), nameof(AgeMissingInterview) },
        { nameof(OnsetMay), nameof(OnsetNewYear) },
        { nameof(OnsetMay), nameof(OnsetMissing) },
        { nameof(FirstDayTwo), nameof(DefaultFirstDay) },
    };

    /// <summary>
    /// The interpreter and every static class it delegates to. A mutable field on any of them would let one call see
    /// another's state.
    /// </summary>
    public static TheoryData<Type> InterpreterTypes => new()
    {
        typeof(CheckCodeInterpreter),
        typeof(Parser),
        typeof(Lexer),
        typeof(Evaluator),
        typeof(EpiWeek),
        typeof(Years),
    };

    // Each access builds a new case with its own values dictionary, so no test can observe another test's values.
    private static AfterEvent SexOne => new(CaseReport, CaseReportProgram, "Sex", CaseReportValues("1", null));

    private static AfterEvent SexTwo => new(CaseReport, CaseReportProgram, "Sex", CaseReportValues("2", "1"));

    // Scenario EC-AGE-01: Age 25.
    private static AfterEvent AgeKnown =>
        new(
            FoodHistory,
            FoodHistoryProgram,
            "DOB",
            FoodHistoryValues(new DateTime(1986, 1, 1), new DateTime(2011, 5, 11), null));

    // Scenario EC-AGE-05: no interview date, so Age is assigned null.
    private static AfterEvent AgeMissingInterview =>
        new(FoodHistory, FoodHistoryProgram, "DOB", FoodHistoryValues(new DateTime(2011, 1, 20), null, null));

    // Scenario EC-WEEK-03: week 18.
    private static AfterEvent OnsetMay =>
        new(FoodHistory, FoodHistoryProgram, "OnsetDate", FoodHistoryValues(null, null, new DateTime(2011, 5, 4)));

    // Scenario EC-WEEK-01: week 52 of the previous MMWR year.
    private static AfterEvent OnsetNewYear =>
        new(FoodHistory, FoodHistoryProgram, "OnsetDate", FoodHistoryValues(null, null, new DateTime(2011, 1, 1)));

    private static AfterEvent OnsetMissing =>
        new(FoodHistory, FoodHistoryProgram, "OnsetDate", FoodHistoryValues(null, null, null));

    // First day Monday: 2016-01-01 counts from the MMWR start 2014-12-29, so it is week 53.
    private static AfterEvent FirstDayTwo =>
        new(Synthetic, FirstDayTwoProgram, "D", WeekValues(new DateTime(2016, 1, 1)));

    // First day Sunday (the default): 2016-01-01 counts from 2015-01-04, so it is week 52.
    private static AfterEvent DefaultFirstDay =>
        new(Synthetic, DefaultFirstDayProgram, "D", WeekValues(new DateTime(2016, 1, 1)));

    [Theory]
    [MemberData(nameof(CasePairs))]
    public void RunOnASharedInstanceInEitherOrderEqualsFreshInstances(string firstCase, string secondCase)
    {
        // State carried in an instance shows here. State in a static field is shared by the fresh instances too, so
        // TypeDeclaresNoMutableField and the expected values of the other cases guard against it.
        AfterEvent first = Case(firstCase);
        AfterEvent second = Case(secondCase);
        FieldEventResponse freshFirst = Fresh(first.RunOn);
        FieldEventResponse freshSecond = Fresh(second.RunOn);

        var forward = new CheckCodeInterpreter();
        FieldEventResponse forwardFirst = first.RunOn(forward);
        FieldEventResponse forwardSecond = second.RunOn(forward);

        var backward = new CheckCodeInterpreter();
        FieldEventResponse backwardSecond = second.RunOn(backward);
        FieldEventResponse backwardFirst = first.RunOn(backward);

        AssertSameResponse(freshFirst, forwardFirst);
        AssertSameResponse(freshFirst, backwardFirst);
        AssertSameResponse(freshSecond, forwardSecond);
        AssertSameResponse(freshSecond, backwardSecond);
    }

    [Fact]
    public void SexAfterFollowsOnlyTheSexValueOfItsOwnCall()
    {
        var shared = new CheckCodeInterpreter();

        FieldEventResponse sexTwo = SexTwo.RunOn(shared);
        FieldEventResponse sexOne = SexOne.RunOn(shared);

        Assert.Equal(["Pregnant"], sexOne.Enabled);
        Assert.Empty(sexOne.Disabled);
        Assert.Empty(sexOne.Cleared);
        Assert.Empty(sexOne.Assigned);
        Assert.Empty(sexOne.Diagnostics);

        Assert.Empty(sexTwo.Enabled);
        Assert.Equal(["Pregnant"], sexTwo.Disabled);
        Assert.Equal(["Pregnant"], sexTwo.Cleared);
        Assert.Empty(sexTwo.Assigned);
        Assert.Empty(sexTwo.Diagnostics);
    }

    [Theory]
    [InlineData(nameof(AgeKnown), "Age", 25d)]
    [InlineData(nameof(AgeMissingInterview), "Age", null)]
    [InlineData(nameof(OnsetMay), "OnsetWeek", 18d)]
    [InlineData(nameof(OnsetNewYear), "OnsetWeek", 52d)]
    [InlineData(nameof(FirstDayTwo), "W", 53d)]
    [InlineData(nameof(DefaultFirstDay), "W", 52d)]
    public void AssignedValueComesFromTheArgumentsOfItsOwnCall(string caseName, string field, double? expected)
    {
        FieldEventResponse response = Fresh(Case(caseName).RunOn);

        // The key is the stored casing of the values key, whatever casing the program uses (ASSIGN AGE assigns Age).
        Assert.Equal([field], response.Assigned.Keys);
        object? assigned = response.Assigned[field];
        if (expected is null)
        {
            Assert.Null(assigned);
        }
        else
        {
            Assert.NotNull(assigned);
            Assert.Equal(expected.Value, Number(assigned));
        }

        Assert.Empty(response.Enabled);
        Assert.Empty(response.Disabled);
        Assert.Empty(response.Cleared);
        Assert.Empty(response.Dialogs);
        Assert.Empty(response.Diagnostics);
    }

    [Fact]
    public void EpiWeekOfAMissingDateAfterADateIsAnErrorAndNeverThePreviousWeek()
    {
        var shared = new CheckCodeInterpreter();

        FieldEventResponse withDate = OnsetMay.RunOn(shared);
        FieldEventResponse withoutDate = OnsetMissing.RunOn(shared);

        Assert.Equal(18d, Number(withDate.Assigned["OnsetWeek"]));

        // Legacy reused the previous call's date here and assigned 18 again (C-22).
        Assert.False(withoutDate.Assigned.ContainsKey("OnsetWeek"));
        Diagnostic error = Assert.Single(withoutDate.Diagnostics);
        Assert.Equal(DiagnosticSeverity.Error, error.Severity);
        Assert.Equal(FoodHistory, error.Form);
        Assert.Equal(18, error.Line);
        Assert.Equal("EPIWEEK", error.Command);
        AssertSameResponse(Fresh(OnsetMissing.RunOn), withoutDate);
    }

    [Fact]
    public void RunNeverChangesTheValuesItIsGiven()
    {
        // Mutable dictionaries handed over as read-only views: a cast back to Dictionary would make a change visible.
        var caseReportValues = new Dictionary<string, object?> { ["Sex"] = "2", ["Pregnant"] = "1" };
        var foodHistoryValues = new Dictionary<string, object?>
        {
            ["DOB"] = new DateTime(1986, 1, 1),
            ["DateofInterview"] = new DateTime(2011, 5, 11),
            ["Age"] = 99d,
            ["OnsetDate"] = null,
            ["OnsetWeek"] = null,
        };
        (string, object?)[] caseReportBefore = Snapshot(caseReportValues);
        (string, object?)[] foodHistoryBefore = Snapshot(foodHistoryValues);
        var interpreter = new CheckCodeInterpreter();

        FieldEventResponse cleared =
            interpreter.Run(CaseReport, CaseReportProgram, FieldAfter, "Sex", caseReportValues);
        FieldEventResponse assigned =
            interpreter.Run(FoodHistory, FoodHistoryProgram, FieldAfter, "DOB", foodHistoryValues);

        // Both programs did change their working values, so an unchanged input is not the result of a no-op run.
        Assert.Equal(["Pregnant"], cleared.Cleared);
        Assert.Equal(25d, Number(assigned.Assigned["Age"]));
        Assert.Equal(caseReportBefore, Snapshot(caseReportValues));
        Assert.Equal(foodHistoryBefore, Snapshot(foodHistoryValues));
    }

    [Fact]
    public void AnalyzeOfOneProgramNeverCarriesAnotherProgramsDiagnostics()
    {
        var shared = new CheckCodeInterpreter();

        IReadOnlyList<Diagnostic> firstHide = shared.Analyze(Synthetic, HideProgram);
        IReadOnlyList<Diagnostic> geocode = shared.Analyze(FoodHistory, FoodHistoryProgram);
        IReadOnlyList<Diagnostic> secondHide = shared.Analyze(Synthetic, HideProgram);

        Diagnostic hide = Assert.Single(firstHide);
        Assert.Equal(DiagnosticSeverity.Warning, hide.Severity);
        Assert.Equal("HIDE", hide.Command, ignoreCase: true);
        Diagnostic info = Assert.Single(geocode);
        Assert.Equal(DiagnosticSeverity.Info, info.Severity);
        Assert.Equal("GEOCODE", info.Command, ignoreCase: true);

        IReadOnlyList<Diagnostic> fresh = new CheckCodeInterpreter().Analyze(Synthetic, HideProgram);
        AssertSameDiagnostics(fresh, firstHide);
        AssertSameDiagnostics(fresh, secondHide);
    }

    [Fact]
    public void ListBlocksOfOneProgramIsUnaffectedByAnEarlierProgram()
    {
        var shared = new CheckCodeInterpreter();

        IReadOnlyList<CheckCodeBlock> foodHistoryBlocks = shared.ListBlocks(FoodHistoryProgram);
        IReadOnlyList<CheckCodeBlock> hideBlocks = shared.ListBlocks(HideProgram);

        Assert.Equal(3, foodHistoryBlocks.Count);
        // CheckCodeBlock holds only scalars, so record equality compares every member.
        Assert.Equal([new CheckCodeBlock("A", "After", 2)], hideBlocks);
        Assert.Equal(new CheckCodeInterpreter().ListBlocks(HideProgram), hideBlocks);
    }

    [Fact]
    public void RunAfterAnalysingAnotherProgramEqualsAFreshRun()
    {
        var shared = new CheckCodeInterpreter();

        _ = shared.Analyze(FoodHistory, FoodHistoryProgram);
        _ = shared.ListBlocks(FoodHistoryProgram);
        FieldEventResponse sex = SexTwo.RunOn(shared);

        _ = shared.Analyze(CaseReport, CaseReportProgram);
        _ = shared.Analyze(Synthetic, FirstDayTwoProgram);
        FieldEventResponse onset = OnsetMay.RunOn(shared);

        AssertSameResponse(Fresh(SexTwo.RunOn), sex);
        AssertSameResponse(Fresh(OnsetMay.RunOn), onset);
    }

    [Fact]
    public void ConcurrentRunsOnOneInstanceEqualFreshResults()
    {
        AfterEvent[] cases = [SexOne, SexTwo, OnsetMay, OnsetNewYear];
        FieldEventResponse[] expected = cases.Select(item => Fresh(item.RunOn)).ToArray();
        var shared = new CheckCodeInterpreter();
        var results = new FieldEventResponse?[200];

        // A few workers are enough to interleave the calls; the host runs many test processes at once.
        Parallel.For(
            0,
            results.Length,
            new ParallelOptions { MaxDegreeOfParallelism = 4 },
            index => results[index] = cases[index % cases.Length].RunOn(shared));

        for (int index = 0; index < results.Length; index++)
        {
            FieldEventResponse? result = results[index];
            Assert.NotNull(result);
            AssertSameResponse(expected[index % cases.Length], result);
        }
    }

    [Theory]
    [MemberData(nameof(InterpreterTypes))]
    public void TypeDeclaresNoMutableField(Type type)
    {
        // A readonly field (an immutable cache keyed by program text, for example) is allowed; evaluation state is not.
        const BindingFlags declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        var mutable = new List<string>();
        for (Type? current = type; current is not null && current != typeof(object); current = current.BaseType)
        {
            foreach (FieldInfo field in current.GetFields(declared | BindingFlags.Instance))
            {
                if (!field.IsInitOnly)
                {
                    mutable.Add($"{current.Name}.{field.Name} (instance)");
                }
            }

            foreach (FieldInfo field in current.GetFields(declared | BindingFlags.Static))
            {
                if (!field.IsInitOnly && !field.IsLiteral)
                {
                    mutable.Add($"{current.Name}.{field.Name} (static)");
                }
            }
        }

        Assert.True(mutable.Count == 0, $"{type.Name} declares mutable fields: {string.Join(", ", mutable)}");
    }

    [Theory]
    [InlineData(typeof(Condition))]
    [InlineData(typeof(IfStatement))]
    [InlineData(typeof(EnableStatement))]
    [InlineData(typeof(DisableStatement))]
    [InlineData(typeof(ClearStatement))]
    [InlineData(typeof(EventSection))]
    [InlineData(typeof(ParsedProgram))]
    public void SyntaxCollectionsOwnReadOnlySnapshots(Type nodeType)
    {
        var comparison = new Comparison(new IdentifierRef("A", 1), new FalseLiteral(1), false, 1);
        var condition = new Condition([comparison], 1);
        Statement statement = new EnableStatement(["A"], 2);
        var warning = new SourceDiagnostic(DiagnosticSeverity.Warning, 3, "HIDE", "Command HIDE was skipped.");

        switch (nodeType.Name)
        {
            case nameof(Condition):
                AssertSyntaxSnapshot(comparison, terms => new Condition(terms, 1), node => node.Terms,
                    nameof(Condition.Terms));
                break;
            case nameof(IfStatement):
                AssertSyntaxSnapshot(statement, then => new IfStatement(condition, then, [], 1), node => node.Then,
                    nameof(IfStatement.Then));
                AssertSyntaxSnapshot(statement, otherwise => new IfStatement(condition, [], otherwise, 1),
                    node => node.Else, nameof(IfStatement.Else));
                break;
            case nameof(EnableStatement):
                AssertSyntaxSnapshot("A", fields => new EnableStatement(fields, 1), node => node.Fields,
                    nameof(EnableStatement.Fields));
                break;
            case nameof(DisableStatement):
                AssertSyntaxSnapshot("A", fields => new DisableStatement(fields, 1), node => node.Fields,
                    nameof(DisableStatement.Fields));
                break;
            case nameof(ClearStatement):
                AssertSyntaxSnapshot("A", fields => new ClearStatement(fields, 1), node => node.Fields,
                    nameof(ClearStatement.Fields));
                break;
            case nameof(EventSection):
                AssertSyntaxSnapshot(statement, statements => new EventSection("After", 1, statements, [], false),
                    node => node.Statements, nameof(EventSection.Statements));
                AssertSyntaxSnapshot(warning, warnings => new EventSection("After", 1, [], warnings, false),
                    node => node.Warnings, nameof(EventSection.Warnings));
                break;
            case nameof(ParsedProgram):
                var section = new EventSection("After", 2, [statement], [], false);
                var field = new FieldBlock("A", 1, null, section, null);
                var location = new BlockLocation("A", "After", 2);
                AssertSyntaxSnapshot(field, fields => new ParsedProgram(fields, [location], []),
                    node => node.FieldBlocks, nameof(ParsedProgram.FieldBlocks));
                AssertSyntaxSnapshot(location, blocks => new ParsedProgram([field], blocks, []),
                    node => node.Blocks, nameof(ParsedProgram.Blocks));
                AssertSyntaxSnapshot(warning, diagnostics => new ParsedProgram([field], [location], diagnostics),
                    node => node.Diagnostics, nameof(ParsedProgram.Diagnostics));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(nodeType), nodeType, "No syntax collection case exists.");
        }
    }

    private static void AssertSyntaxSnapshot<TItem, TNode>(
        TItem item,
        Func<IReadOnlyList<TItem>, TNode> construct,
        Func<TNode, IReadOnlyList<TItem>> read,
        string propertyName)
    {
        var input = new List<TItem> { item };
        TNode node = construct(input);
        input.Clear();

        IList<TItem> snapshot = Assert.IsAssignableFrom<IList<TItem>>(read(node));
        Assert.Equal(item, Assert.Single(snapshot));
        Assert.True(snapshot.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => snapshot.Add(item));
        Assert.Throws<NotSupportedException>(() => snapshot[0] = item);

        PropertyInfo? property = typeof(TNode).GetProperty(propertyName);
        Assert.NotNull(property);
        Assert.Null(property.GetSetMethod(nonPublic: true));
        Assert.Throws<ArgumentNullException>(propertyName, () => construct(null!));

        TNode empty = construct(input);
        input.Add(item);
        Assert.Empty(read(empty));
    }

    private static string AfterBlock(string field, string statement) => string.Join(
        "\n",
        $"Field {field}",
        "\tAfter",
        $"\t\t{statement}",
        "\tEnd-After",
        "End-Field",
        string.Empty);

    private static IReadOnlyDictionary<string, object?> CaseReportValues(string? sex, string? pregnant) =>
        new Dictionary<string, object?> { ["Sex"] = sex, ["Pregnant"] = pregnant };

    private static IReadOnlyDictionary<string, object?> FoodHistoryValues(
        DateTime? dateOfBirth,
        DateTime? dateOfInterview,
        DateTime? onsetDate) =>
        new Dictionary<string, object?>
        {
            ["DOB"] = dateOfBirth,
            ["DateofInterview"] = dateOfInterview,
            ["Age"] = null,
            ["OnsetDate"] = onsetDate,
            ["OnsetWeek"] = null,
        };

    private static IReadOnlyDictionary<string, object?> WeekValues(DateTime date) =>
        new Dictionary<string, object?> { ["D"] = date, ["W"] = null };

    private static AfterEvent Case(string name) => name switch
    {
        nameof(SexOne) => SexOne,
        nameof(SexTwo) => SexTwo,
        nameof(AgeKnown) => AgeKnown,
        nameof(AgeMissingInterview) => AgeMissingInterview,
        nameof(OnsetMay) => OnsetMay,
        nameof(OnsetNewYear) => OnsetNewYear,
        nameof(OnsetMissing) => OnsetMissing,
        nameof(FirstDayTwo) => FirstDayTwo,
        nameof(DefaultFirstDay) => DefaultFirstDay,
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, "No field-event case has this name."),
    };

    private static FieldEventResponse Fresh(Func<CheckCodeInterpreter, FieldEventResponse> call) =>
        call(new CheckCodeInterpreter());

    // Assigned numbers are compared as doubles, whatever numeric type the function returns.
    private static double Number(object? value) => Convert.ToDouble(value, CultureInfo.InvariantCulture);

    private static (string, object?)[] Snapshot(IReadOnlyDictionary<string, object?> values) =>
        values.Select(entry => (entry.Key, entry.Value)).ToArray();

    /// <summary>
    /// Compares two responses member by member. Record equality would compare the lists by reference, so it is not
    /// used.
    /// </summary>
    private static void AssertSameResponse(FieldEventResponse expected, FieldEventResponse actual)
    {
        Assert.Equal(expected.Enabled, actual.Enabled);
        Assert.Equal(expected.Disabled, actual.Disabled);
        Assert.Equal(expected.Cleared, actual.Cleared);

        Assert.Equal(
            expected.Assigned.Keys.Order(StringComparer.Ordinal),
            actual.Assigned.Keys.Order(StringComparer.Ordinal));
        foreach (KeyValuePair<string, object?> entry in expected.Assigned)
        {
            object? actualValue = actual.Assigned[entry.Key];
            Assert.True(
                Equals(entry.Value, actualValue),
                $"Assigned {entry.Key}: expected {entry.Value ?? "null"}, got {actualValue ?? "null"}.");
        }

        Assert.Equal(
            expected.Dialogs.Select(dialog => (dialog.Message, dialog.Title)),
            actual.Dialogs.Select(dialog => (dialog.Message, dialog.Title)));
        AssertSameDiagnostics(expected.Diagnostics, actual.Diagnostics);
    }

    private static void AssertSameDiagnostics(IReadOnlyList<Diagnostic> expected, IReadOnlyList<Diagnostic> actual) =>
        Assert.Equal(
            expected.Select(item => (item.Severity, item.Form, item.Line, item.Command, item.Message)),
            actual.Select(item => (item.Severity, item.Form, item.Line, item.Command, item.Message)));

    /// <summary>One <c>FieldAfter</c> event: the form, its program, the field and the whole current record.</summary>
    private sealed record AfterEvent(
        string Form,
        string Program,
        string Field,
        IReadOnlyDictionary<string, object?> Values)
    {
        public FieldEventResponse RunOn(CheckCodeInterpreter interpreter) =>
            interpreter.Run(Form, Program, FieldAfter, Field, Values);
    }
}
