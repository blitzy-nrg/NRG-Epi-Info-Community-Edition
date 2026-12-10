using System.Globalization;

namespace EpiInfo.CheckCode.Functions;

/// <summary>
/// The check-code function <c>EPIWEEK(date [, firstDay])</c>: the MMWR epidemiological week of a date,
/// ported from legacy <c>Rule_EPIWEEK</c> (L16-142) with its arithmetic unchanged.
/// </summary>
/// <remarks>
/// Stateless (C-22). Legacy kept the date and the first day of the week in instance fields that survived
/// between calls, so a missing date reused the previous call's date (or threw on the first call) and a first
/// day, once set, stuck. Here every call starts from first day 0 (Sunday) and uses only its own arguments;
/// a missing date never reaches this class, because the evaluator reports it as an error and skips the
/// statement. The script's second argument is 1-based (1 = Sunday); every other member takes the internal
/// 0-based first day, in the numbering of <see cref="DayOfWeek"/>.
/// </remarks>
public static class EpiWeek
{
    /// <summary>
    /// Evaluates <c>EPIWEEK(date [, firstDay])</c> as legacy <c>Execute</c> (L40-72) does, without its
    /// carried-over state.
    /// </summary>
    /// <param name="dateArgument">
    /// The evaluated first argument. A <see cref="DateTime"/> is used as it is. Any other value is converted
    /// to text and read in the current culture, as in legacy (L44): <c>05/04/2011</c> is 5 April in en-GB
    /// and 4 May in en-US.
    /// </param>
    /// <param name="secondArgument">
    /// The optional 1-based first day of the week. Only a finite, integral value within the
    /// <see cref="int"/> range sets the first day, to that value minus 1, with no restriction to 0..6, as
    /// legacy <c>int.TryParse</c> followed by <c>parsedInt - 1</c> (L51-62) does. Null, fractional,
    /// non-finite and out-of-range values keep the default of 0 (Sunday).
    /// </param>
    /// <returns>The 1-based MMWR week, or null when the text cannot be parsed as a date.</returns>
    /// <remarks>
    /// As in legacy, parsing uses the host's clock to supply the current year for yearless date text
    /// (such as <c>05/04</c> in en-US) and the current date for time-only text (such as <c>10:30</c>).
    /// Text with an explicit offset is converted to the host's local time before computing the week.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="dateArgument"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The MMWR start of the year before or after the date lies outside the <see cref="DateTime"/> range
    /// (dates in years 1 and 9999, or a first day far outside 0..6).
    /// </exception>
    public static int? Compute(object dateArgument, double? secondArgument)
    {
        ArgumentNullException.ThrowIfNull(dateArgument);

        DateTime date;
        if (dateArgument is DateTime given)
        {
            date = given;
        }
        else
        {
            CultureInfo culture = CultureInfo.CurrentCulture;
            var text = Convert.ToString(dateArgument, culture);
            if (!DateTime.TryParse(text, culture, DateTimeStyles.None, out date))
            {
                return null;
            }
        }

        var firstDayOfWeek = 0;
        if (secondArgument is double day
            && double.IsInteger(day)
            && day >= int.MinValue
            && day <= int.MaxValue)
        {
            firstDayOfWeek = (int)day - 1;
        }

        return Week(date, firstDayOfWeek);
    }

    /// <summary>
    /// The 1-based MMWR week of <paramref name="date"/>: whole days since its MMWR start, divided by 7 with
    /// truncation, plus 1 (legacy L66-72). If the date is before a start treated as reached, the difference
    /// truncates to zero whole days and the date counts as week 1.
    /// </summary>
    /// <param name="date">The date whose week is computed.</param>
    /// <param name="firstDayOfWeek">The 0-based first day of the week (0 = Sunday).</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// A candidate MMWR start lies outside the <see cref="DateTime"/> range.
    /// </exception>
    public static int Week(DateTime date, int firstDayOfWeek)
    {
        return (date - MmwrStart(date, firstDayOfWeek)).Days / 7 + 1;
    }

    /// <summary>
    /// The start of MMWR week 1 of <paramref name="gregorianYear"/> (legacy <c>GetMMWRStart(int, int)</c>,
    /// L104-120): January 1 plus <c>firstDayOfWeek - w</c> days when its weekday <c>w</c> (Sunday = 0) is at
    /// most <c>firstDayOfWeek + 3</c>, otherwise January 1 plus the literal legacy offset
    /// <c>7 - firstDayOfWeek - w</c>.
    /// </summary>
    /// <param name="gregorianYear">The calendar year.</param>
    /// <param name="firstDayOfWeek">The 0-based first day of the week (0 = Sunday).</param>
    /// <remarks>
    /// The forward offset is legacy's exact arithmetic, kept for parity: for a first day other than Sunday it
    /// can land on a day that is not the first day of the week.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The year or the resulting date lies outside the <see cref="DateTime"/> range.
    /// </exception>
    public static DateTime MmwrStart(int gregorianYear, int firstDayOfWeek)
    {
        var januaryFirst = new DateTime(gregorianYear, 1, 1);
        var weekday = (int)januaryFirst.DayOfWeek;

        return weekday <= firstDayOfWeek + 3
            ? januaryFirst.AddDays(firstDayOfWeek - weekday)
            : januaryFirst.AddDays(7 - firstDayOfWeek - weekday);
    }

    /// <summary>
    /// The MMWR start that <paramref name="date"/> counts from (legacy <c>GetMMWRStart(DateTime, int)</c>,
    /// L122-143). Use the previous year's start if this year's start is at least one whole day after the date.
    /// Otherwise, use the next year's start if it is less than one whole day after the date; use this year's
    /// start in all other cases.
    /// </summary>
    /// <param name="date">The date whose MMWR start is chosen.</param>
    /// <param name="firstDayOfWeek">The 0-based first day of the week (0 = Sunday).</param>
    /// <remarks>
    /// As in legacy, differences use <see cref="TimeSpan.Days"/>, which truncates toward zero. A start less
    /// than 24 hours after the date counts as reached, as does any start on or before the date. At midnight,
    /// this is equivalent to comparing calendar dates.
    /// With Sunday weeks, 2011-01-01 12:00 counts from 2011-01-02 and 2011-12-31 12:00 counts from 2012-01-01;
    /// both dates are in week 1. All three starts are computed before the choice, in legacy order, so a date in
    /// year 1 or 9999 throws.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The start of the previous or the next year lies outside the <see cref="DateTime"/> range.
    /// </exception>
    public static DateTime MmwrStart(DateTime date, int firstDayOfWeek)
    {
        var previousYearStart = MmwrStart(date.Year - 1, firstDayOfWeek);
        var yearStart = MmwrStart(date.Year, firstDayOfWeek);
        var nextYearStart = MmwrStart(date.Year + 1, firstDayOfWeek);

        var delta = (yearStart - date).Days;
        var deltaToNext = (nextYearStart - date).Days;

        if (delta > 0)
        {
            return previousYearStart;
        }

        return deltaToNext > 0 ? yearStart : nextYearStart;
    }
}
