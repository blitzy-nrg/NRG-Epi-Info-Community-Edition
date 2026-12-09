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
    /// <returns>The 1-based MMWR week, or null when the text is invalid or does not state its year.</returns>
    /// <remarks>
    /// Date text without a year (for example, <c>05/04</c> or <c>May 4</c> in en-US) and time-only text
    /// such as <c>10:30</c> return null instead of being completed from today's date. A written offset
    /// keeps the date and time as written instead of converting them to the host's local time. These
    /// differences from legacy make the result independent of the host's clock and time zone.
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
            if (text is null || !TryReadDateText(text, culture, out date))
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

    /// <summary>Reads the written date and time, without a local offset or a defaulted year.</summary>
    private static bool TryReadDateText(string text, CultureInfo culture, out DateTime date)
    {
        if (!DateTimeOffset.TryParse(text, culture, DateTimeStyles.AssumeUniversal, out var parsed))
        {
            date = default;
            return false;
        }

        date = parsed.DateTime;
        return StatesItsYear(text, culture, parsed);
    }

    /// <summary>Checks whether the lenient parser read a year from the text instead of supplying it.</summary>
    private static bool StatesItsYear(string text, CultureInfo culture, DateTimeOffset parsed)
    {
        DateTime date = parsed.DateTime;
        Calendar calendar = culture.DateTimeFormat.Calendar;
        // ISO timestamps can use a Gregorian year even outside the current calendar's range.
        int? calendarYear = date >= calendar.MinSupportedDateTime && date <= calendar.MaxSupportedDateTime
            ? calendar.GetYear(date)
            : null;
        return HasYearNumber(text, parsed, calendarYear, culture.DateTimeFormat.TimeSeparator)
            || HasYearPattern(text, culture, parsed, calendarYear)
            || (calendar is JapaneseCalendar or TaiwanCalendar && HasEraCalendarNumericDate(text, culture, parsed))
            || (calendar is GregorianCalendar && HasJapaneseEraDate(text, culture, parsed))
            || (calendarYear is int year
                && (DependsOnTwoDigitWindow(text, culture, year)
                    || (calendar is not HebrewCalendar && HasHebrewNumericDate(text, parsed, calendar, year))));
    }

    /// <summary>Finds a written year of at least three digits, excluding time and offset numbers.</summary>
    private static bool HasYearNumber(string text, DateTimeOffset parsed, int? calendarYear, string timeSeparator)
    {
        int offsetNumber = Math.Abs(parsed.Offset.Hours) * 100 + Math.Abs(parsed.Offset.Minutes);
        int previousEnd = -1;
        bool previousIsTime = false;
        int index = 0;
        while (index < text.Length)
        {
            if (!char.IsAsciiDigit(text[index]))
            {
                index++;
                continue;
            }

            int start = index;
            while (index < text.Length && char.IsAsciiDigit(text[index]))
            {
                index++;
            }

            char before = start > 0 ? text[start - 1] : '\0';
            bool isTime = before == ':' || (index < text.Length && text[index] == ':');
            // A number joined to a time may be fractional seconds or a compact negative offset.
            bool followsTime = before is '.' or ',' or '-'
                && ((previousIsTime && previousEnd == start - 1)
                    || EndsWithLocalizedTime(text.AsSpan(0, start - 1), timeSeparator));
            if (index - start >= 3 && !isTime && !followsTime && before != '+'
                && int.TryParse(text.AsSpan(start, index - start), NumberStyles.None, CultureInfo.InvariantCulture, out int number)
                && (before != '-' || parsed.Offset >= TimeSpan.Zero || number != offsetNumber)
                && (number == calendarYear || number == parsed.Year))
            {
                return true;
            }

            previousEnd = index;
            previousIsTime = isTime;
        }

        return false;
    }

    /// <summary>Recognizes hours, minutes and seconds before a fraction in a localized time such as 10.30.00.</summary>
    private static bool EndsWithLocalizedTime(ReadOnlySpan<char> prefix, string timeSeparator)
    {
        if (timeSeparator is ":" or "")
        {
            return false;
        }

        int components = 0;
        while (true)
        {
            int end = prefix.Length;
            while (end > 0 && char.IsAsciiDigit(prefix[end - 1]))
            {
                end--;
            }

            if (prefix.Length - end is not (1 or 2))
            {
                return false;
            }

            if (++components == 3)
            {
                return true;
            }

            prefix = prefix[..end];
            if (prefix.EndsWith(":"))
            {
                prefix = prefix[..^1];
            }
            else if (prefix.EndsWith(timeSeparator, StringComparison.Ordinal))
            {
                prefix = prefix[..^timeSeparator.Length];
            }
            else
            {
                return false;
            }
        }
    }

    /// <summary>Proves the year with an exact pattern or a literal year marker from the culture.</summary>
    private static bool HasYearPattern(string text, CultureInfo culture, DateTimeOffset parsed, int? calendarYear)
    {
        foreach (string pattern in culture.DateTimeFormat.GetAllDateTimePatterns())
        {
            int yearEnd = FieldEnd(pattern, 'y');
            if (yearEnd < 0)
            {
                continue;
            }

            // An exact parse reads the year even when it is short or written without ASCII digits.
            if (MatchesDatePattern(text, pattern, culture, parsed))
            {
                return true;
            }

            // An era name can be valid in the lenient parse even when the culture's patterns omit it.
            char marker = YearMarker(pattern.AsSpan(yearEnd));
            if (marker != '\0' && calendarYear is int year && HasMarkedYear(text, marker, year))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Proves a numeric year in the lenient era-calendar forms not listed by the culture.</summary>
    private static bool HasEraCalendarNumericDate(string text, CultureInfo culture, DateTimeOffset parsed)
    {
        return MatchesDatePattern(text, "yyyy-M-d", culture, parsed)
            || MatchesDatePattern(text, "yyyy.M.d", culture, parsed)
            || MatchesDatePattern(text, "yyyy/M/d H:mm", culture, parsed);
    }

    /// <summary>Proves a written Japanese era and year when the lenient parser switched from Gregorian.</summary>
    private static bool HasJapaneseEraDate(string text, CultureInfo culture, DateTimeOffset parsed)
    {
        foreach (Calendar optional in culture.OptionalCalendars)
        {
            if (optional is not JapaneseCalendar)
            {
                continue;
            }

            var eraCulture = (CultureInfo)culture.Clone();
            eraCulture.DateTimeFormat.Calendar = optional;
            foreach (string pattern in eraCulture.DateTimeFormat.GetAllDateTimePatterns())
            {
                int yearEnd = FieldEnd(pattern, 'y');
                if (yearEnd < 0)
                {
                    continue;
                }

                if (FieldEnd(pattern, 'g') >= 0 && MatchesDatePattern(text, pattern, eraCulture, parsed))
                {
                    return true;
                }

                if (YearMarker(pattern.AsSpan(yearEnd)) != '\0'
                    && MatchesDatePattern(text, "gg" + pattern, eraCulture, parsed))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Proves a dotted Hebrew-numeral date read by the lenient parser in a non-Hebrew calendar.</summary>
    private static bool HasHebrewNumericDate(string text, DateTimeOffset parsed, Calendar calendar, int calendarYear)
    {
        ReadOnlySpan<char> trimmed = text.AsSpan().TrimStart();
        if (trimmed.IsEmpty || trimmed[0] is < '\u05D0' or > '\u05EA'
            || parsed.TimeOfDay != TimeSpan.Zero || parsed.Offset != TimeSpan.Zero)
        {
            return false;
        }

        CultureInfo hebrew;
        try
        {
            hebrew = (CultureInfo)CultureInfo.GetCultureInfo("he-IL").Clone();
        }
        catch (CultureNotFoundException)
        {
            return false;
        }

        foreach (Calendar optional in hebrew.OptionalCalendars)
        {
            if (optional is not HebrewCalendar)
            {
                continue;
            }

            hebrew.DateTimeFormat.Calendar = optional;
            if (DateTimeOffset.TryParseExact(text, "d.M.yyyy", hebrew,
                    DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal, out var exact))
            {
                // Hebrew parsing restores the omitted millennium; other calendars read the written number as is.
                const int omittedMillennium = 5000;
                DateTime date = parsed.DateTime;
                DateTime hebrewDate = exact.DateTime;
                return optional.GetYear(hebrewDate) - omittedMillennium == calendarYear
                    && optional.GetMonth(hebrewDate) == calendar.GetMonth(date)
                    && optional.GetDayOfMonth(hebrewDate) == calendar.GetDayOfMonth(date);
            }
        }

        return false;
    }

    /// <summary>Checks that a year-bearing pattern reproduces the written clock and offset exactly.</summary>
    private static bool MatchesDatePattern(string text, string pattern, CultureInfo culture, DateTimeOffset parsed)
    {
        return DateTimeOffset.TryParseExact(text, pattern, culture,
                DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal, out var exact)
            && exact.EqualsExact(parsed);
    }

    /// <summary>Finds the end of the first unquoted and unescaped field, or -1 if there is none.</summary>
    private static int FieldEnd(string pattern, char field)
    {
        char quote = '\0';
        for (int i = 0; i < pattern.Length; i++)
        {
            char token = pattern[i];
            if (token == '\\')
            {
                i++;
            }
            else if (quote != '\0')
            {
                if (token == quote)
                {
                    quote = '\0';
                }
            }
            else if (token is '\'' or '"')
            {
                quote = token;
            }
            else if (token == field)
            {
                do
                {
                    i++;
                } while (i < pattern.Length && pattern[i] == field);

                return i;
            }
        }

        return -1;
    }

    /// <summary>Reads a literal letter immediately after the year field, if present.</summary>
    private static char YearMarker(ReadOnlySpan<char> suffix)
    {
        while (suffix.Length >= 2 && suffix[0] is '\'' or '"' && suffix[0] == suffix[1])
        {
            suffix = suffix[2..];
        }

        if (suffix.IsEmpty)
        {
            return '\0';
        }

        char first = suffix[0];
        bool quoted = first is '\'' or '"';
        if (quoted || first == '\\')
        {
            suffix = suffix[1..];
            if (quoted && !suffix.IsEmpty && suffix[0] == '\\')
            {
                suffix = suffix[1..];
            }
        }
        else if ("dfFghHKMmstyz".Contains(first))
        {
            return '\0'; // A custom format field, not a literal letter.
        }

        return !suffix.IsEmpty && char.IsLetter(suffix[0]) ? suffix[0] : '\0';
    }

    /// <summary>Finds a calendar year of any length immediately followed by the literal marker.</summary>
    private static bool HasMarkedYear(string text, char marker, int calendarYear)
    {
        for (int end = 1; end < text.Length; end++)
        {
            if (text[end] != marker || !char.IsAsciiDigit(text[end - 1]))
            {
                continue;
            }

            int start = end - 1;
            while (start > 0 && char.IsAsciiDigit(text[start - 1]))
            {
                start--;
            }

            if (int.TryParse(text.AsSpan(start, end - start), NumberStyles.None, CultureInfo.InvariantCulture, out int number)
                && number == calendarYear)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Reparses with a shifted century window to identify an explicit two-digit year.</summary>
    private static bool DependsOnTwoDigitWindow(string text, CultureInfo culture, int year)
    {
        var shifted = (CultureInfo)culture.Clone();
        Calendar calendar = shifted.DateTimeFormat.Calendar;
        int window = calendar.TwoDigitYearMax;
        int lastYear = calendar.GetYear(calendar.MaxSupportedDateTime);
        int moved = window + 100 <= lastYear ? window + 100 : window - 100;
        if (moved < 99)
        {
            return false;
        }

        calendar.TwoDigitYearMax = moved;
        // Moving the century may make the original date invalid, e.g. February 29 in a non-leap century.
        return !DateTimeOffset.TryParse(text, shifted, DateTimeStyles.AssumeUniversal, out var reparsed)
            || Math.Abs(calendar.GetYear(reparsed.DateTime) - year) == 100;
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
