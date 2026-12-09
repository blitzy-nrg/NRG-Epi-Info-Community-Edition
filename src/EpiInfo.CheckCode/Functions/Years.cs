namespace EpiInfo.CheckCode.Functions;

/// <summary>
/// The check-code <c>YEARS(a, b)</c> function, ported from the legacy
/// <c>Rule_Years.Execute</c> (Epi.Core.EnterInterpreter/Rules/Functions/Rule_Years.cs, L46-72).
/// </summary>
/// <remarks>
/// The class holds no state, so <see cref="Compute"/> is pure and safe to call from any thread.
/// </remarks>
public static class Years
{
    /// <summary>
    /// Returns the number of years between <paramref name="first"/> and <paramref name="second"/>,
    /// negative when <paramref name="first"/> is the later date.
    /// </summary>
    /// <param name="first">The first argument's evaluated value.</param>
    /// <param name="second">The second argument's evaluated value.</param>
    /// <returns>
    /// The year count, or <see langword="null"/> unless both arguments are <see cref="DateTime"/> values.
    /// A null result is a value the caller assigns, not an error (scenario EC-AGE-05 assigns <c>Age</c> null).
    /// </returns>
    /// <remarks>
    /// Legacy lays the elapsed span out as a date counted from 0001-01-01 and takes that date's year minus
    /// one, rather than counting birthdays. Leap days fall in different places from 0001-01-01 than between
    /// the real dates, so a 2000-02-29 to 2011-02-28 span yields 11 where a birthday-based age is 10
    /// (scenario EC-AGE-03). That legacy defect is kept for parity. Arguments are never parsed or converted:
    /// legacy tests only for <see cref="DateTime"/>, so a string, number, Boolean or missing argument
    /// yields null.
    /// </remarks>
    public static int? Compute(object? first, object? second)
    {
        if (first is not DateTime firstDate || second is not DateTime secondDate)
        {
            return null;
        }

        return firstDate > secondDate
            ? -WholeYears(firstDate - secondDate)
            : WholeYears(secondDate - firstDate);
    }

    // The span is never negative and never exceeds DateTime.MaxValue.Ticks, so the constructor cannot throw.
    private static int WholeYears(TimeSpan span) => new DateTime(span.Ticks).Year - 1;
}
