using System.Globalization;
using EpiInfo.CheckCode.Functions;
using EpiInfo.Domain.Contracts;
using Xunit;

namespace EpiInfo.CheckCode.Tests;

/// <summary>
/// Tests of the check-code function <c>EPIWEEK(d [, n])</c>: <see cref="EpiWeek"/> against the legacy rules of
/// <c>Epi.Core.EnterInterpreter/Rules/Functions/Rule_EPIWEEK.cs</c> (fields L16-17, <c>Execute</c> L40-72,
/// <c>GetMMWRStart</c> L104-142), and the interpreter's recovery from missing dates and evaluation exceptions.
/// Every case is database-free.
/// </summary>
/// <remarks>
/// Whole-date arithmetic expectations use the legacy rule as ported by <c>testdata/tools/epi_functions.py</c>
/// (<c>_mmwr_start_year</c>, <c>_mmwr_start</c>, <c>epiweek</c>). Culture-dependent cases set the culture
/// explicitly. The internal first day of <see cref="EpiWeek.Week"/> and <see cref="EpiWeek.MmwrStart(int, int)"/>
/// is 0-based (0 = Sunday), while the script's second argument <c>n</c> is 1-based and becomes <c>n - 1</c>.
/// </remarks>
public sealed class EpiWeekTests
{
    private const string FormName = "SyntheticWeekForm";
    private const string EpiWeekCommand = "EPIWEEK";
    private const string DateField = "SampleDate";
    private const string WeekField = "WeekNumber";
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
    // Legacy-rule vectors from epi_functions.py epiweek(d), including 53-week years (2008, 2014, 2020).
    [InlineData("2011-01-01", 52)]
    [InlineData("2011-01-02", 1)]
    [InlineData("2011-05-04", 18)]
    [InlineData("2012-12-29", 52)]
    [InlineData("2012-12-30", 1)]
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

    // These rows follow legacy TimeSpan.Days truncation (Rule_EPIWEEK.cs GetMMWRStart L128-135, Execute L69-70).
    // testdata/tools/epi_functions.py covers whole dates only: it floors negative timedelta days and gives
    // week 0 for 2011-01-01 12:00, so it is not the source for these rows.
    [Theory]
    [InlineData("2011-01-01T00:00:00", "2010-01-03", 52)]
    [InlineData("2011-01-01T00:00:01", "2011-01-02", 1)]
    [InlineData("2011-01-01T12:00:00", "2011-01-02", 1)]
    [InlineData("2011-01-01T23:59:59", "2011-01-02", 1)]
    [InlineData("2011-01-02T00:00:00", "2011-01-02", 1)]
    [InlineData("2011-12-31T00:00:00", "2011-01-02", 52)]
    [InlineData("2011-12-31T12:00:00", "2012-01-01", 1)]
    [InlineData("2011-12-31T23:59:59", "2012-01-01", 1)]
    [InlineData("2012-01-01T00:00:00", "2012-01-01", 1)]
    public void TimeOfDayCountsInWholeDaysOnly(string dateTime, string expectedStart, int expectedWeek)
    {
        DateTime day = ParseDateTime(dateTime);

        Assert.Equal(ParseDate(expectedStart), EpiWeek.MmwrStart(day, 0));
        Assert.Equal(expectedWeek, EpiWeek.Week(day, 0));
        Assert.Equal<int?>(expectedWeek, EpiWeek.Compute(day, null));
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
    // Null stands for an omitted argument, which legacy never parses; the other values' text fails legacy int.TryParse
    // (L51-62). In either case, legacy retains its instance's first day (L17), which a prior call may have changed.
    // EpiWeek.Compute starts each call from Sunday.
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

    [Theory]
    // epi_functions.py epiweek(d, n - 1) for integral n; for 2.5 legacy keeps the instance's first day (Sunday on a fresh instance).
    [InlineData(1, 52)]
    [InlineData(2, 1)]
    [InlineData(3, 1)]
    [InlineData(4, 1)]
    [InlineData(5, 1)]
    [InlineData(6, 1)]
    [InlineData(7, 1)]
    [InlineData(2.5, 52)]
    public void JanuaryFirst2011WithEachSecondArgument(double secondArgument, int expectedWeek)
    {
        Assert.Equal<int?>(expectedWeek, EpiWeek.Compute(new DateTime(2011, 1, 1), secondArgument));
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
    // Legacy Execute L44 reads in the current culture. Expected weeks are from epi_functions.py epiweek(d).
    [InlineData("en-GB", "05/04/2011", 14)]
    [InlineData("en-US", "05/04/2011", 18)]
    [InlineData("de-DE", "05.04.2011", 14)]
    [InlineData("", "05/04/2011", 18)]
    [InlineData("en-US", "05/04/11", 18)]
    [InlineData("en-GB", "2011-05-04", 18)]
    [InlineData("en-US", "2011-05-04", 18)]
    [InlineData("de-DE", "2011-05-04", 18)]
    [InlineData("", "2011-01-02", 1)]
    [InlineData("en-GB", "2011-01-02", 1)]
    // Thai calendar years.
    [InlineData("th-TH", "2554-05-04", 18)]
    public void DateTextIsReadInTheCurrentCulture(string cultureName, string dateText, int expectedWeek)
    {
        InCulture(cultureName, () => AssertLegacyWeek(dateText, expectedWeek));
    }

    [Theory]
    // The ar-SA default calendar varies with the host's locale data, so the fixture pins the calendar.
    // Um Al-Qura covers 1900-2077 only, so the year of the 1600 timestamp is read as Gregorian.
    [InlineData("ar-SA", nameof(UmAlQuraCalendar), "1432/06/01", 18)]
    [InlineData("ar-SA", nameof(UmAlQuraCalendar), "1600-05-04T10:30:00", 18)]
    // Outside the Hebrew calendar, legacy reads the Hebrew-numeral year 771 as written: 0771-08-30 Gregorian and
    // 771-08-30 Buddhist Era (0228-08-30).
    [InlineData("he-IL", nameof(HebrewCalendar), "ל'.ח'.תשע\"א", 18)]
    [InlineData("he-IL", nameof(GregorianCalendar), "ל'.ח'.תשע\"א", 35)]
    [InlineData("th-TH", nameof(ThaiBuddhistCalendar), "ל'.ח'.תשע\"א", 35)]
    [InlineData("ja-JP", nameof(JapaneseCalendar), "平成23年5月4日", 18)]
    [InlineData("ja-JP", nameof(JapaneseCalendar), "令和7年5月4日", 19)]
    [InlineData("ja-JP", nameof(GregorianCalendar), "平成23年5月4日", 18)]
    [InlineData("ja-JP", nameof(JapaneseCalendar), "05/04/11", 15)]
    [InlineData("ja-JP", nameof(JapaneseCalendar), "11-05-04", 18)]
    [InlineData("ja-JP", nameof(JapaneseCalendar), "05.04.11", 15)]
    [InlineData("zh-TW", nameof(TaiwanCalendar), "99/5/4", 18)]
    [InlineData("zh-TW", nameof(TaiwanCalendar), "05/04/11", 15)]
    [InlineData("zh-TW", nameof(TaiwanCalendar), "11-05-04", 18)]
    [InlineData("zh-TW", nameof(TaiwanCalendar), "05.04.11", 15)]
    [InlineData("zh-TW", nameof(TaiwanCalendar), "11/05/04 10:30", 18)]
    public void DateTextIsReadInTheSelectedCalendar(string cultureName, string calendarName, string dateText, int expectedWeek)
    {
        InCulture(WithCalendar(cultureName, calendarName), () => AssertLegacyWeek(dateText, expectedWeek));
    }

    [Theory]
    [InlineData("en-GB", null, "05/04", 4, 5)]
    [InlineData("en-US", null, "05/04", 5, 4)]
    [InlineData("en-US", null, "May 4", 5, 4)]
    [InlineData("de-DE", null, "4. Mai", 5, 4)]
    [InlineData("ja-JP", null, "5月4日", 5, 4)]
    [InlineData("ja-JP", nameof(JapaneseCalendar), "5月4日", 5, 4)]
    [InlineData("zh-TW", nameof(TaiwanCalendar), "5/4", 5, 4)]
    [InlineData("he-IL", nameof(HebrewCalendar), "ד' תשרי", 1, 4)]
    public void YearlessDateTextUsesTheCurrentCalendarYear(
        string cultureName, string? calendarName, string text, int month, int day)
    {
        CultureInfo culture = calendarName is null
            ? CultureInfo.GetCultureInfo(cultureName)
            : WithCalendar(cultureName, calendarName);
        InCulture(culture, () =>
        {
            Calendar calendar = culture.DateTimeFormat.Calendar;
            int WeekInYearOf(DateTime today) => EpiWeek.Week(
                calendar.ToDateTime(calendar.GetYear(today), month, day, 0, 0, 0, 0, calendar.GetEra(today)), 0);

            DateTime before = DateTime.Today;
            FieldEventResponse response = RunSampleDateAfter(text);
            DateTime after = DateTime.Today;

            Assert.Empty(response.Diagnostics);
            Assert.Contains(Assert.IsType<int>(response.Assigned[WeekField]),
                new[] { WeekInYearOf(before), WeekInYearOf(after) });
        });
    }

    [Theory]
    [InlineData("en-US", null, "10:30", "10:30:00", null)]
    [InlineData("en-US", null, "10:30 PM", "22:30:00", null)]
    [InlineData("fi-FI", null, "05.04.11", "05:04:11", null)]
    [InlineData("", null, "10:30:00.2025", "10:30:00.2025", null)]
    [InlineData("fi-FI", null, "10.30.00.2025", "10:30:00.2025", null)]
    [InlineData("fi-FI", null, "10:30.00,2025", "10:30:00.2025", null)]
    [InlineData("zh-TW", nameof(TaiwanCalendar), "09:30:01 -0530", "09:30:01", -330)]
    [InlineData("ja-JP", nameof(JapaneseCalendar), "09:30:01 -0530", "09:30:01", -330)]
    public void TimeOnlyTextUsesTodaysDate(
        string cultureName, string? calendarName, string text, string expectedTime, int? offsetMinutes)
    {
        CultureInfo culture = calendarName is null
            ? CultureInfo.GetCultureInfo(cultureName)
            : WithCalendar(cultureName, calendarName);
        InCulture(culture, () =>
        {
            TimeOnly time = TimeOnly.Parse(expectedTime, CultureInfo.InvariantCulture);
            int WeekOn(DateTime today)
            {
                // Legacy chooses the host's current date before applying an offset, if present.
                DateTime date = DateOnly.FromDateTime(today).ToDateTime(time);
                return EpiWeek.Week(offsetMinutes is int minutes
                    ? new DateTimeOffset(date, TimeSpan.FromMinutes(minutes)).LocalDateTime
                    : date, 0);
            }

            DateTime before = DateTime.Today;
            FieldEventResponse response = RunSampleDateAfter(text);
            DateTime after = DateTime.Today;

            Assert.Empty(response.Diagnostics);
            Assert.Contains(Assert.IsType<int>(response.Assigned[WeekField]),
                new[] { WeekOn(before), WeekOn(after) });
        });
    }

    [Theory]
    // The first two instants cross the January 8-9 week boundary in opposite directions in UTC.
    [InlineData("2011-01-08T23:30:00-05:00", 2)]
    [InlineData("2011-01-09T00:30:00+05:00", 1)]
    [InlineData("2011-01-02T00:30:00+05:00", 1)]
    [InlineData("2011-01-02T00:00:00Z", 1)]
    public void OffsetTextUsesHostLocalTime(string text, int utcWeek)
    {
        InCulture("", () =>
        {
            DateTimeOffset instant = DateTimeOffset.Parse(text, CultureInfo.CurrentCulture, DateTimeStyles.None);
            FieldEventResponse response = RunSampleDateAfter(text);

            Assert.Empty(response.Diagnostics);
            int actual = Assert.IsType<int>(response.Assigned[WeekField]);
            Assert.Equal(EpiWeek.Week(instant.LocalDateTime, 0), actual);
            if (TimeZoneInfo.Local.GetUtcOffset(instant) == TimeSpan.Zero)
            {
                Assert.Equal(utcWeek, actual);
            }
        });
    }

    [Theory]
    // Execute L44-47: a present argument that does not parse as a date returns null.
    [InlineData("not a date")]
    [InlineData("2011-13-45")]
    [InlineData("")]
    public void UnparseableDateGivesNull(string dateText)
    {
        InCulture("", () =>
        {
            Assert.False(DateTime.TryParse(dateText, CultureInfo.CurrentCulture, DateTimeStyles.None, out _));
            Assert.Null(EpiWeek.Compute(dateText, null));
        });
    }

    [Theory]
    // One of the adjacent MMWR years falls outside the DateTime range.
    [InlineData(1)]
    [InlineData(9999)]
    public void WeekThrowsInTheFirstAndLastYears(int year)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => EpiWeek.Week(new DateTime(year, 6, 1), 0));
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
        FieldEventResponse response = RunSampleDateAfter(sampleDate: null);

        Diagnostic diagnostic = Assert.Single(response.Diagnostics);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal(FormName, diagnostic.Form);
        Assert.Equal(4, diagnostic.Line);
        Assert.Equal(EpiWeekCommand, diagnostic.Command);
        Assert.Contains(EpiWeekCommand, diagnostic.Message, StringComparison.Ordinal);

        Assert.False(response.Assigned.ContainsKey(WeekField));
        Assert.DoesNotContain(WeekField, response.Cleared);
        Assert.Equal(SurroundingFields, response.Enabled);
        Assert.Empty(response.Disabled);
        Assert.Empty(response.Dialogs);
    }

    [Theory]
    [InlineData("0001-06-01", false, null)]
    [InlineData("9999-06-01", false, null)]
    [InlineData("9999-06-01", true, null)]
    [InlineData(FirstDayProbeDate, false, 10_000_000)]
    public void EvaluationExceptionIsARedactedErrorThatSkipsOnlyItsStatement(
        string date, bool useDateText, int? secondArgument)
    {
        object dateArgument = useDateText ? date : ParseDate(date);
        string? secondArgumentText = secondArgument?.ToString(CultureInfo.InvariantCulture);

        InCulture("", () =>
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => EpiWeek.Compute(dateArgument, secondArgument));

            FieldEventResponse response = RunSampleDateAfter(dateArgument, secondArgumentText);

            Diagnostic diagnostic = Assert.Single(response.Diagnostics);
            Assert.Equal(
                new Diagnostic(DiagnosticSeverity.Error, FormName, 4, EpiWeekCommand,
                    "EPIWEEK could not be evaluated; the statement was skipped."),
                diagnostic);
            Assert.DoesNotContain(diagnostic.Message, char.IsAsciiDigit);
            Assert.Empty(response.Assigned);
            Assert.Empty(response.Cleared);
            Assert.Equal(SurroundingFields, response.Enabled);
            Assert.Empty(response.Disabled);
            Assert.Empty(response.Dialogs);
        });
    }

    // These literals overflow double, so the first day stays Sunday.
    public static TheoryData<string, string, int> OverflowingSecondArguments => new()
    {
        { "1e309", FirstDayProbeDate, FirstDayProbeSundayWeek },
        { "1E999", FirstDayProbeDate, FirstDayProbeSundayWeek },
        { "#" + string.Concat(Enumerable.Repeat("1A", 129)), FirstDayProbeDate, FirstDayProbeSundayWeek },
    };

    [Theory]
    // The synthetic date is 227 days after the MMWR start (2023-12-31), week 33 per epi_functions.py epiweek(d).
    [InlineData(null, "2024-08-14", 33)]
    [InlineData("2", FirstDayProbeDate, FirstDayProbeMondayWeek)]
    [InlineData("2L", FirstDayProbeDate, FirstDayProbeMondayWeek)]
    [InlineData("2u", FirstDayProbeDate, FirstDayProbeMondayWeek)]
    [InlineData("2UL", FirstDayProbeDate, FirstDayProbeMondayWeek)]
    [InlineData("2lu", FirstDayProbeDate, FirstDayProbeMondayWeek)]
    [InlineData(".2E1", FirstDayProbeDate, FirstDayProbeMondayWeek)]
    [InlineData("20e-1", FirstDayProbeDate, FirstDayProbeMondayWeek)]
    [InlineData("2.5", FirstDayProbeDate, FirstDayProbeSundayWeek)]
    // epi_functions.py gives week 50 for first day 25 and week 31 for first day 153.
    [InlineData("26", FirstDayProbeDate, 50)]
    [InlineData("#1a", FirstDayProbeDate, 50)]
    [InlineData("#1A", FirstDayProbeDate, 50)]
    [InlineData("#9A", FirstDayProbeDate, 31)]
    // The hex value fits in a double, not a UInt64 or the evaluator's Int32 first-day argument.
    [InlineData("#1A2B3C4D5E6F7A8B9C", FirstDayProbeDate, FirstDayProbeSundayWeek)]
    [MemberData(nameof(OverflowingSecondArguments))]
    public void PresentDateAssignsTheWeek(string? secondArgument, string date, int expectedWeek)
    {
        FieldEventResponse response = RunSampleDateAfter(ParseDate(date), secondArgument);

        Assert.Empty(response.Diagnostics);
        Assert.True(response.Assigned.TryGetValue(WeekField, out object? week));
        Assert.Equal(expectedWeek, Assert.IsType<int>(week));
        Assert.Empty(response.Cleared);
        Assert.Equal(SurroundingFields, response.Enabled);
    }

    public static TheoryData<string, string> UnsupportedSecondArguments => new()
    {
        { "-2", "-" },
        { "+2", "+" },
    };

    [Theory]
    [MemberData(nameof(UnsupportedSecondArguments))]
    public void UnsupportedSecondArgumentWarnsWithoutEchoingItsValue(string argument, string command)
    {
        FieldEventResponse response = RunSampleDateAfter(ParseDate(FirstDayProbeDate), argument);

        Assert.Equal(
            new Diagnostic(DiagnosticSeverity.Warning, FormName, 4, command,
                $"{command} is not supported; the statement was skipped."),
            Assert.Single(response.Diagnostics));
        Assert.Empty(response.Assigned);
        Assert.Equal(SurroundingFields, response.Enabled);
    }

    [Fact]
    public void LocalizedDateTextAssignsTheWeekWithoutAnError()
    {
        InCulture("en-GB", () =>
        {
            FieldEventResponse response = RunSampleDateAfter("05/04/2011");

            Assert.Empty(response.Diagnostics);
            Assert.Equal(14, Assert.IsType<int>(response.Assigned[WeekField]));
        });
    }

    [Fact]
    public void UnparseableDateTextAssignsNullWithoutError()
    {
        // A null result of a present argument is a value, unlike a missing date: WeekNumber is assigned null.
        FieldEventResponse response = RunSampleDateAfter("not a date");

        Assert.Empty(response.Diagnostics);
        Assert.True(response.Assigned.TryGetValue(WeekField, out object? week));
        Assert.Null(week);
        Assert.Empty(response.Cleared);
        Assert.Equal(SurroundingFields, response.Enabled);
    }

    /// <summary>Checks that the legacy parse in the current culture and the port give the same week.</summary>
    private static void AssertLegacyWeek(string dateText, int expectedWeek)
    {
        Assert.True(DateTime.TryParse(dateText, CultureInfo.CurrentCulture, DateTimeStyles.None, out var legacy));
        Assert.Equal(expectedWeek, EpiWeek.Week(legacy, 0));
        Assert.Equal<int?>(expectedWeek, EpiWeek.Compute(dateText, null));
    }

    /// <summary>Clones the named culture with the selected optional calendar.</summary>
    private static CultureInfo WithCalendar(string cultureName, string calendarName)
    {
        var culture = (CultureInfo)CultureInfo.GetCultureInfo(cultureName).Clone();
        culture.DateTimeFormat.Calendar = Array.Find(culture.OptionalCalendars, calendar => calendar.GetType().Name == calendarName)
            ?? throw new ArgumentException($"{calendarName} is not an optional calendar of {cultureName}.", nameof(calendarName));
        return culture;
    }

    /// <summary>Runs a case under the named culture and restores both thread cultures afterwards.</summary>
    private static void InCulture(string cultureName, Action action)
    {
        InCulture(CultureInfo.GetCultureInfo(cultureName), action);
    }

    /// <summary>Runs a case under the given culture and restores both thread cultures afterwards.</summary>
    private static void InCulture(CultureInfo culture, Action action)
    {
        CultureInfo originalCulture = CultureInfo.CurrentCulture;
        CultureInfo originalUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = culture;
            action();
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }

    // Synthetic After block: the two ENABLE statements distinguish a skipped assignment from an abandoned section.
    // Lines: 1 Field, 2 After, 3 ENABLE A, 4 ASSIGN, 5 ENABLE B.
    private static FieldEventResponse RunSampleDateAfter(object? sampleDate, string? secondArgument = null)
    {
        string arguments = secondArgument is null ? DateField : $"{DateField}, {secondArgument}";
        string program = string.Join(
            "\n",
            $"Field {DateField}",
            "After",
            $"ENABLE {EarlierField}",
            $"ASSIGN {WeekField} = EPIWEEK({arguments})",
            $"ENABLE {LaterField}",
            "End-After",
            "End-Field");

        var values = new Dictionary<string, object?>
        {
            [DateField] = sampleDate,
            [WeekField] = null,
            [EarlierField] = null,
            [LaterField] = null,
        };

        return new CheckCodeInterpreter().Run(FormName, program, "FieldAfter", DateField, values);
    }

    private static DateTime ParseDate(string date) =>
        DateTime.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static DateTime ParseDateTime(string value) =>
        DateTime.ParseExact(value, "yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
}
