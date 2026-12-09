using System.Globalization;
using EpiInfo.CheckCode.Functions;
using EpiInfo.Domain.Contracts;
using Xunit;

namespace EpiInfo.CheckCode.Tests;

/// <summary>
/// Tests of the check-code <c>YEARS(a, b)</c> function against the legacy rule of
/// <c>Epi.Core.EnterInterpreter/Rules/Functions/Rule_Years.cs</c> (L46-72): null unless both arguments are
/// <see cref="DateTime"/> values, otherwise <c>new DateTime((later - earlier).Ticks).Year - 1</c>, negated when the
/// first argument is the later one. The date vectors were computed with <c>years</c> of
/// <c>testdata/tools/epi_functions.py</c> and are literals here; nothing is read at run time. Every case is
/// database-free.
/// </summary>
/// <remarks>
/// The expected values are the legacy rule. A case that disagrees with the implementation is a parity gap to record,
/// never an expectation to change.
/// </remarks>
public sealed class YearsTests
{
    private const string DateFormat = "yyyy-MM-dd";
    private const string DateTimeFormat = "yyyy-MM-dd'T'HH:mm:ss";

    // Synthetic program: AGEYEARS resolves, ignoring case, to the stored field name AgeYears.
    private const string AgeProgram =
        "Field Born\nAfter\nASSIGN AGEYEARS = YEARS(Born, Seen)\nEnd-After\nEnd-Field";

    private static readonly DateTime SomeDate = Date("2011-01-01");

    [Theory]
    // Legacy-rule vectors from epi_functions.py: a positive span, truncation rather than rounding, and equal dates.
    [InlineData("1986-01-01", "2011-05-11", 25)]
    [InlineData("2001-09-01", "2011-06-15", 9)]
    [InlineData("2011-06-15", "2011-06-15", 0)]
    // epi_functions.py port: a later first argument negates the result.
    [InlineData("2011-05-11", "1986-01-01", -25)]
    // epi_functions.py port: spans that start on a leap day.
    [InlineData("2000-02-29", "2004-02-28", 3)]
    [InlineData("2000-02-29", "2001-02-28", 1)]
    // epi_functions.py port: the day before an anniversary, the anniversary itself, and a span within one year.
    [InlineData("1990-03-01", "2010-02-28", 19)]
    [InlineData("1990-03-01", "2010-03-01", 20)]
    [InlineData("2010-01-01", "2010-12-31", 0)]
    public void CountsYearsAsLegacyDoes(string first, string second, int expected)
    {
        Assert.Equal<int?>(expected, Years.Compute(Date(first), Date(second)));
    }

    [Fact]
    public void LeapDayDobKeepsLegacyResult()
    {
        // Legacy defect: the span laid out from 0001-01-01 reaches 0012-01-01, so legacy returns 11 where a
        // birthday-based age on 2011-02-28 for a 2000-02-29 birth is 10.
        Assert.Equal<int?>(11, Years.Compute(Date("2000-02-29"), Date("2011-02-28")));
    }

    public static TheoryData<object?, object?> NonDateArguments => new()
    {
        // The legacy rule returns null when either or both arguments are missing.
        { null, SomeDate },
        { SomeDate, null },
        { null, null },
        // Legacy tests `p1 is DateTime && p2 is DateTime` and converts nothing, so text, numbers and Booleans give
        // null, even text that reads as a date.
        { "2011-01-01", SomeDate },
        { SomeDate, 5.0 },
        { true, SomeDate },
    };

    [Theory]
    [MemberData(nameof(NonDateArguments))]
    public void GivesNullUnlessBothArgumentsAreDates(object? first, object? second)
    {
        Assert.Null(Years.Compute(first, second));
    }

    [Theory]
    // Rule_Years.cs L57-65: the span is measured in ticks and laid out from 0001-01-01, whose year has 365 days.
    // epi_functions.py works in whole days and cannot express these cases.
    [InlineData("2001-01-01T00:00:00", "2002-01-01T00:00:00", 1)]
    [InlineData("2001-01-01T00:00:01", "2002-01-01T00:00:00", 0)]
    [InlineData("2002-01-01T00:00:00", "2001-01-01T00:00:01", 0)]
    // The legacy formula, not the calendar, decides: a 2000 span one second short of its calendar year still covers
    // 366 days less one second, which reaches 0002-01-01T23:59:59, so legacy returns 1 rather than 0.
    [InlineData("2000-01-01T00:00:00", "2001-01-01T00:00:00", 1)]
    [InlineData("2000-01-01T00:00:01", "2001-01-01T00:00:00", 1)]
    public void HonoursTimeOfDayAsLegacyTicks(string first, string second, int expected)
    {
        Assert.Equal<int?>(expected, Years.Compute(DateAndTime(first), DateAndTime(second)));
    }

    [Theory]
    // Synthetic dates; expected values come from epi_functions.py years, which adds the elapsed span to
    // 0001-01-01, subtracts one from the resulting year, and negates the result if the first date is later.
    [InlineData("1988-04-12", "2020-05-03", 32)]
    [InlineData("2012-08-10", "2018-07-09", 5)] // Truncates instead of rounding to 6.
    [InlineData("2022-10-07", "2022-10-07", 0)]
    [InlineData("2020-05-03", "1988-04-12", -32)]
    [InlineData("2012-02-29", "2022-02-28", 10)] // Legacy counts 10 before the tenth birthday.
    public void InterpreterAssignsYearsToAge(string born, string seen, int expected)
    {
        FieldEventResponse response = RunAgeProgram(Date(born), Date(seen));

        KeyValuePair<string, object?> assignment = Assert.Single(response.Assigned);
        Assert.Equal("AgeYears", assignment.Key);
        Assert.Equal(expected, Assert.IsType<int>(assignment.Value));
        Assert.Empty(response.Diagnostics);
    }

    [Fact]
    public void InterpreterAssignsNullAgeWhenSeenDateIsMissing()
    {
        // A null YEARS result is a value that ASSIGN stores, not a runtime error.
        FieldEventResponse response = RunAgeProgram(Date("2024-01-05"), null);

        KeyValuePair<string, object?> assignment = Assert.Single(response.Assigned);
        Assert.Equal("AgeYears", assignment.Key);
        Assert.Null(assignment.Value);
        Assert.Empty(response.Cleared);
        Assert.Empty(response.Diagnostics);
    }

    private static FieldEventResponse RunAgeProgram(DateTime born, DateTime? seen)
    {
        var values = new Dictionary<string, object?>
        {
            ["Born"] = born,
            ["Seen"] = seen,
            ["AgeYears"] = null,
        };

        return new CheckCodeInterpreter().Run("AgeExample", AgeProgram, "FieldAfter", "Born", values);
    }

    private static DateTime Date(string text) =>
        DateTime.ParseExact(text, DateFormat, CultureInfo.InvariantCulture);

    private static DateTime DateAndTime(string text) =>
        DateTime.ParseExact(text, DateTimeFormat, CultureInfo.InvariantCulture);
}
