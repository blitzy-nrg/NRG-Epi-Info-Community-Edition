using System.Globalization;
using EpiInfo.CheckCode.Functions;
using EpiInfo.Domain.Contracts;
using Xunit;

namespace EpiInfo.CheckCode.Tests;

/// <summary>
/// Tests of the check-code function <c>EPIWEEK(d [, n])</c>: <see cref="EpiWeek"/> against the legacy rules of
/// <c>Epi.Core.EnterInterpreter/Rules/Functions/Rule_EPIWEEK.cs</c> (fields L16-17, <c>Execute</c> L40-72,
/// <c>GetMMWRStart</c> L104-142), and the interpreter's handling of a missing date, which legacy cannot answer
/// statelessly (C-22). Every case is database-free.
/// </summary>
/// <remarks>
/// Every expected value is the legacy rule as ported by <c>testdata/tools/epi_functions.py</c>
/// (<c>_mmwr_start_year</c>, <c>_mmwr_start</c>, <c>epiweek</c>); none is fitted to the implementation. The
/// internal first day of <see cref="EpiWeek.Week"/> and <see cref="EpiWeek.MmwrStart(int, int)"/> is 0-based
/// (0 = Sunday), while the script's second argument <c>n</c> is 1-based and becomes <c>n - 1</c>.
/// </remarks>
public sealed class EpiWeekTests
{
    private const string FormName = "FoodHistory";
    private const string EpiWeekCommand = "EPIWEEK";
    private const string OnsetDate = "OnsetDate";
    private const string OnsetWeek = "OnsetWeek";
    private const string EarlierField = "A";
    private const string LaterField = "B";

    // The ENABLE statements before and after the EPIWEEK assignment, in program order.
    private static readonly string[] SurroundingFields = new[] { EarlierField, LaterField };

    // 2016-01-01 is a Friday: Sunday weeks count it in MMWR 2015 (start 2015-01-04, 362 days, week 52), Monday weeks
    // (internal first day 1) in the year starting 2014-12-29 (368 days, week 53).
    private const string FirstDayProbeDate = "2016-01-01";
    private const int FirstDayProbeSundayWeek = 52;
    private const int FirstDayProbeMondayWeek = 53;

    [Theory]
    // EC-WEEK-01..05 of testdata/scenarios/check_code_scenarios.json (FoodHistory OnsetDate.After).
    [InlineData("2011-01-01", 52)]
    [InlineData("2011-01-02", 1)]
    [InlineData("2011-05-04", 18)]
    [InlineData("2012-12-29", 52)]
    [InlineData("2012-12-30", 1)]
    // Further year boundaries, including 53-week years (2008, 2014, 2020), from epi_functions.py epiweek(d).
    [InlineData("2015-01-03", 53)]
    [InlineData("2015-12-31", 52)]
    [InlineData("2016-01-02", 52)]
    [InlineData("2016-01-03", 1)]
    [InlineData("2014-12-27", 52)]
    [InlineData("2014-12-28", 53)]
    [InlineData("2008-12-31", 53)]
    [InlineData("2009-01-03", 53)]
    [InlineData("2009-01-04", 1)]
    [InlineData("2020-12-31", 53)]
    [InlineData("2021-01-02", 53)]
    [InlineData("2021-01-03", 1)]
    public void WeeksStartOnSundayByDefault(string date, int expectedWeek)
    {
        DateTime day = ParseDate(date);

        Assert.Equal<int?>(expectedWeek, EpiWeek.Compute(day, null));
        Assert.Equal(expectedWeek, EpiWeek.Week(day, 0));
    }

    [Theory]
    // GetMMWRStart(int, int) L110-112: Jan 1 on Sunday to Wednesday (w <= firstDay + 3) moves back to the Sunday on or
    // before it, Jan 1 + (firstDay - w). Expected values from epi_functions.py _mmwr_start_year(y).
    [InlineData(2012, "2012-01-01")]
    [InlineData(2008, "2007-12-30")]
    [InlineData(2013, "2012-12-30")]
    [InlineData(2014, "2013-12-29")]
    [InlineData(2018, "2017-12-31")]
    [InlineData(2020, "2019-12-29")]
    public void YearStartMovesBackWhenJanuaryFirstIsSundayToWednesday(int year, string expectedStart)
    {
        Assert.InRange((int)new DateTime(year, 1, 1).DayOfWeek, (int)DayOfWeek.Sunday, (int)DayOfWeek.Wednesday);

        Assert.Equal(ParseDate(expectedStart), EpiWeek.MmwrStart(year, 0));
    }

    [Theory]
    // GetMMWRStart(int, int) L114-116: Jan 1 on Thursday to Saturday moves forward by the literal legacy offset
    // 7 - firstDay - w. Expected values from epi_functions.py _mmwr_start_year(y).
    [InlineData(2009, "2009-01-04")]
    [InlineData(2010, "2010-01-03")]
    [InlineData(2011, "2011-01-02")]
    [InlineData(2015, "2015-01-04")]
    [InlineData(2016, "2016-01-03")]
    [InlineData(2021, "2021-01-03")]
    [InlineData(2022, "2022-01-02")]
    public void YearStartMovesForwardWhenJanuaryFirstIsThursdayToSaturday(int year, string expectedStart)
    {
        Assert.InRange((int)new DateTime(year, 1, 1).DayOfWeek, (int)DayOfWeek.Thursday, (int)DayOfWeek.Saturday);

        Assert.Equal(ParseDate(expectedStart), EpiWeek.MmwrStart(year, 0));
    }

    [Theory]
    // GetMMWRStart(DateTime, int) L122-142, from epi_functions.py _mmwr_start(d). The year offset names the branch:
    // -1 when the date's own year starts after it, +1 when the next year's start is on or before it (here the
    // boundary day itself), 0 otherwise.
    [InlineData("2011-01-01", "2010-01-03", -1)]
    [InlineData("2015-01-03", "2013-12-29", -1)]
    [InlineData("2011-05-04", "2011-01-02", 0)]
    [InlineData("2012-12-30", "2012-12-30", 1)]
    [InlineData("2013-12-29", "2013-12-29", 1)]
    public void DateCountsFromThePreviousOwnOrNextYearStart(string date, string expectedStart, int yearOffset)
    {
        DateTime day = ParseDate(date);
        DateTime start = ParseDate(expectedStart);

        Assert.Equal(start, EpiWeek.MmwrStart(day, 0));
        Assert.Equal(start, EpiWeek.MmwrStart(day.Year + yearOffset, 0));
    }

    [Theory]
    // A supplied first day keeps the legacy arithmetic of L110-116, from epi_functions.py _mmwr_start_year(y, fdow).
    // Internal 1 (n = 2): 2011 moves forward by 7 - 1 - 6 = 0 to Saturday 2011-01-01, not to a Monday.
    [InlineData(2011, 1, "2011-01-01")]
    [InlineData(2015, 1, "2014-12-29")]
    [InlineData(2016, 1, "2016-01-02")]
    [InlineData(2021, 1, "2021-01-02")]
    // Internal 2 (n = 3): 2011's "forward" offset 7 - 2 - 6 = -1 lands before Jan 1.
    [InlineData(2011, 2, "2010-12-31")]
    [InlineData(2021, 2, "2020-12-29")]
    // Internal 6 (n = 7).
    [InlineData(2015, 6, "2015-01-03")]
    public void SuppliedFirstDayShiftsTheYearStart(int year, int firstDayOfWeek, string expectedStart)
    {
        Assert.Equal(ParseDate(expectedStart), EpiWeek.MmwrStart(year, firstDayOfWeek));
    }

    [Theory]
    // Execute L51-62: an integral second argument n sets the first day to n - 1. From epi_functions.py
    // epiweek(d, n - 1); n = 1 is Sunday, the default.
    [InlineData(FirstDayProbeDate, 1, FirstDayProbeSundayWeek)]
    [InlineData(FirstDayProbeDate, 2, FirstDayProbeMondayWeek)]
    [InlineData("2011-05-04", 2, 18)]
    [InlineData("2021-01-05", 2, 1)]
    [InlineData("2021-01-05", 3, 2)]
    [InlineData("2015-01-01", 7, 52)]
    [InlineData(FirstDayProbeDate, 7, 52)]
    public void SecondArgumentIsTheOneBasedFirstDay(string date, int scriptFirstDay, int expectedWeek)
    {
        DateTime day = ParseDate(date);

        Assert.Equal<int?>(expectedWeek, EpiWeek.Compute(day, scriptFirstDay));
        Assert.Equal(expectedWeek, EpiWeek.Week(day, scriptFirstDay - 1));
    }

    [Theory]
    // Legacy int.TryParse of the argument's text fails for these, so the first day stays Sunday; EpiWeek.Compute
    // documents the same for null, fractional, non-finite and out-of-int-range values.
    [InlineData(null)]
    [InlineData(2.5)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(1e10)]
    [InlineData(-1e10)]
    public void SecondArgumentThatIsNotAnIntegerKeepsSunday(double? secondArgument)
    {
        Assert.Equal<int?>(FirstDayProbeSundayWeek, EpiWeek.Compute(ParseDate(FirstDayProbeDate), secondArgument));
    }

    [Fact]
    public void EveryCallStartsFromSunday()
    {
        // Legacy kept _firstDayOfWeek in an instance field (L17), so a first day once supplied stuck to later calls.
        DateTime day = ParseDate(FirstDayProbeDate);

        Assert.Equal<int?>(FirstDayProbeMondayWeek, EpiWeek.Compute(day, 2));
        Assert.Equal<int?>(FirstDayProbeSundayWeek, EpiWeek.Compute(day, null));
    }

    [Theory]
    // Execute L44 parses the argument's text as a date; EpiWeek.Compute documents the invariant culture, whose
    // short date is MM/dd/yyyy, in place of the workstation culture.
    [InlineData("2011-05-04")]
    [InlineData("05/04/2011")]
    public void DateTextIsParsedWithTheInvariantCulture(string dateText)
    {
        Assert.Equal<int?>(18, EpiWeek.Compute(dateText, null));
    }

    [Theory]
    // Execute L44-47: a present argument that does not parse as a date returns null.
    [InlineData("not a date")]
    [InlineData("2011-13-45")]
    [InlineData("")]
    public void UnparseableDateGivesNull(string dateText)
    {
        Assert.Null(EpiWeek.Compute(dateText, null));
    }

    [Fact]
    public void NullDateArgumentThrows()
    {
        // A missing date is the evaluator's concern (C-22); reaching Compute with null is a caller defect.
        ArgumentNullException exception =
            Assert.Throws<ArgumentNullException>(() => EpiWeek.Compute(null!, null));

        Assert.Equal("dateArgument", exception.ParamName);
    }

    [Fact]
    public void MissingDateIsAnErrorThatSkipsOnlyItsStatement()
    {
        // C-22: legacy reused the previous call's date, or threw on the first call; a stateless interpreter
        // reports an error on the ASSIGN line (4) and runs the statements around it.
        FieldEventResponse response = RunOnsetDateAfter(OnsetDate, onsetDate: null);

        Diagnostic diagnostic = Assert.Single(response.Diagnostics);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal(FormName, diagnostic.Form);
        Assert.Equal(4, diagnostic.Line);
        Assert.Equal(EpiWeekCommand, diagnostic.Command);
        Assert.Contains(EpiWeekCommand, diagnostic.Message, StringComparison.Ordinal);

        Assert.False(response.Assigned.ContainsKey(OnsetWeek));
        Assert.DoesNotContain(OnsetWeek, response.Cleared);
        Assert.Equal(SurroundingFields, response.Enabled);
        Assert.Empty(response.Disabled);
        Assert.Empty(response.Dialogs);
    }

    [Theory]
    // EC-WEEK-03 through the interpreter, and the second argument parsed from the program text.
    [InlineData("OnsetDate", "2011-05-04", 18)]
    [InlineData("OnsetDate, 2", FirstDayProbeDate, FirstDayProbeMondayWeek)]
    public void PresentDateAssignsTheWeek(string arguments, string onsetDate, int expectedWeek)
    {
        FieldEventResponse response = RunOnsetDateAfter(arguments, ParseDate(onsetDate));

        Assert.Empty(response.Diagnostics);
        Assert.True(response.Assigned.TryGetValue(OnsetWeek, out object? week));
        Assert.Equal(expectedWeek, Convert.ToDouble(week, CultureInfo.InvariantCulture));
        Assert.Empty(response.Cleared);
        Assert.Equal(SurroundingFields, response.Enabled);
    }

    [Fact]
    public void UnparseableDateTextAssignsNullWithoutError()
    {
        // A null result of a present argument is a value, unlike a missing date: OnsetWeek is assigned null.
        FieldEventResponse response = RunOnsetDateAfter(OnsetDate, onsetDate: "not a date");

        Assert.Empty(response.Diagnostics);
        Assert.True(response.Assigned.TryGetValue(OnsetWeek, out object? week));
        Assert.Null(week);
        Assert.Empty(response.Cleared);
        Assert.Equal(SurroundingFields, response.Enabled);
    }

    // The FoodHistory OnsetDate After block of testdata/sql/03_forms.sql, with an ENABLE before and after the ASSIGN so
    // that a skipped statement is told apart from an abandoned section. Lines: 1 Field, 2 After, 3 ENABLE A,
    // 4 ASSIGN, 5 ENABLE B.
    private static FieldEventResponse RunOnsetDateAfter(string arguments, object? onsetDate)
    {
        string program = string.Join(
            "\n",
            "Field OnsetDate",
            "After",
            $"ENABLE {EarlierField}",
            $"ASSIGN {OnsetWeek} = EPIWEEK({arguments})",
            $"ENABLE {LaterField}",
            "End-After",
            "End-Field");

        var values = new Dictionary<string, object?>
        {
            [OnsetDate] = onsetDate,
            [OnsetWeek] = null,
            [EarlierField] = null,
            [LaterField] = null,
        };

        return new CheckCodeInterpreter().Run(FormName, program, "FieldAfter", OnsetDate, values);
    }

    private static DateTime ParseDate(string date) =>
        DateTime.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture);
}
