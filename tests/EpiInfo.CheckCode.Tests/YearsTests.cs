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

    // The seeded FoodHistory DOB After block (testdata/sql/03_forms.sql L55-62) without its comments: the identifier
    // AGE resolves, ignoring case, to the stored field name Age.
    private const string AgeProgram =
        "Field DOB\nAfter\nASSIGN AGE = YEARS(DOB, DateofInterview)\nEnd-After\nEnd-Field";

    private static readonly DateTime SomeDate = Date("2011-01-01");

    [Theory]
    // EC-AGE-01, EC-AGE-02 (9.79 elapsed years give 9 completed years, not a rounded 10) and EC-AGE-04 of
    // testdata/scenarios/check_code_scenarios.json.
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
        // EC-AGE-03, a legacy defect kept for parity: the span laid out from 0001-01-01 reaches 0012-01-01, so legacy
        // returns 11 where a birthday-based age on 2011-02-28 for a 2000-02-29 birth is 10.
        Assert.Equal<int?>(11, Years.Compute(Date("2000-02-29"), Date("2011-02-28")));
    }

    public static TheoryData<object?, object?> NonDateArguments => new()
    {
        // The EC-AGE-05 shape: a missing argument on either side, or both.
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
    // EC-AGE-01 to EC-AGE-04 through the interpreter; EC-AGE-03 is the kept leap-day defect.
    [InlineData("1986-01-01", "2011-05-11", 25)]
    [InlineData("2001-09-01", "2011-06-15", 9)]
    [InlineData("2000-02-29", "2011-02-28", 11)]
    [InlineData("2011-06-15", "2011-06-15", 0)]
    public void InterpreterAssignsYearsToAge(string dob, string dateOfInterview, int expected)
    {
        FieldEventResponse response = RunAgeProgram(Date(dob), Date(dateOfInterview));

        KeyValuePair<string, object?> assignment = Assert.Single(response.Assigned);
        Assert.Equal("Age", assignment.Key);
        Assert.NotNull(assignment.Value);
        Assert.Equal(expected, Convert.ToDouble(assignment.Value, CultureInfo.InvariantCulture));
        Assert.DoesNotContain(response.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void InterpreterAssignsNullAgeWhenInterviewDateIsMissing()
    {
        // EC-AGE-05: a null YEARS result is a value that ASSIGN stores, not a runtime error.
        FieldEventResponse response = RunAgeProgram(Date("2011-01-20"), null);

        KeyValuePair<string, object?> assignment = Assert.Single(response.Assigned);
        Assert.Equal("Age", assignment.Key);
        Assert.Null(assignment.Value);
        Assert.Empty(response.Cleared);
        Assert.DoesNotContain(response.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
    }

    private static FieldEventResponse RunAgeProgram(DateTime dob, DateTime? dateOfInterview)
    {
        var values = new Dictionary<string, object?>
        {
            ["DOB"] = dob,
            ["DateofInterview"] = dateOfInterview,
            ["Age"] = null,
        };

        return new CheckCodeInterpreter().Run("FoodHistory", AgeProgram, "FieldAfter", "DOB", values);
    }

    private static DateTime Date(string text) =>
        DateTime.ParseExact(text, DateFormat, CultureInfo.InvariantCulture);

    private static DateTime DateAndTime(string text) =>
        DateTime.ParseExact(text, DateTimeFormat, CultureInfo.InvariantCulture);
}
