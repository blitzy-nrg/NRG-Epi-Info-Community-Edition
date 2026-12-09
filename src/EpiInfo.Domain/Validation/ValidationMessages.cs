using System.Collections.ObjectModel;
using System.Globalization;
using EpiInfo.Domain.Contracts;
using EpiInfo.Domain.Metadata;
using EpiInfo.Domain.Values;

namespace EpiInfo.Domain.Validation;

/// <summary>
/// Every validation and search-criteria message the server reports, and the helpers that format them for a
/// field.
/// </summary>
/// <remarks>
/// <para>
/// The client's <c>web/src/validation/messages.ts</c> carries the same texts byte for byte and applies the same
/// formatting rules, so client feedback never disagrees with the server. Every format uses the invariant
/// culture, whatever the current culture of the process.
/// </para>
/// <para>
/// The six legacy texts are constants copied from <c>Epi.Core/SharedStrings.resx</c>, never read from a resource
/// at run time; <see cref="ResxTexts"/> lets a test compare them with that file. Messages hold only prompts,
/// field names, page names, bounds, lengths and patterns, never a submitted value, so a message can be logged
/// and returned without carrying user data.
/// </para>
/// </remarks>
public static class ValidationMessages
{
    /// <summary>
    /// <c>FIELD_IS_REQUIRED_LONG</c>: <c>{0}</c> is the field's prompt and <c>{1}</c> the name of its page.
    /// </summary>
    /// <remarks>The resource value ends with a space, which is dropped here.</remarks>
    public const string FieldIsRequiredLong =
        "{0} is a required field (page {1}). Please fill in this field before attempting to leave the record, "
        + "save data, or close the form.";

    /// <summary>
    /// <c>VALUE_NOT_IN_RANGE</c>: <c>{0}</c> is the lower bound and <c>{1}</c> the upper bound.
    /// </summary>
    /// <remarks>
    /// Two spaces precede "Maximum", as in the resource. Date fields use this text too, not the legacy
    /// <c>INVALID_DATE_RANGE</c>, because one range message applies to every range failure.
    /// </remarks>
    public const string ValueNotInRange = "Value is not in the given range. Minimum Range: {0}  Maximum Range: {1}";

    /// <summary><c>ENTER_VALID_NUMBER</c>: the type failure of a number or option field.</summary>
    public const string EnterValidNumber = "Please enter a valid number.";

    /// <summary><c>ENTER_VALID_DATE</c>: the type failure of a date field.</summary>
    public const string EnterValidDate = "Please enter a valid date.";

    /// <summary>
    /// <c>MAX_NONE_MASK_DIGITS_EXCEEDED</c>: a number exceeding its digit pattern, or the length limit of the
    /// pattern <c>None</c>.
    /// </summary>
    public const string MaxNoneMaskDigitsExceeded =
        "Mask digit of type None cannot exceed 40 digits. Please make smaller.";

    /// <summary><c>INVALID_DROPDOWN_VALUE</c>: a value that is not one of the field's options.</summary>
    public const string InvalidDropdownValue =
        "The value entered is invalid. Please click the drop-down arrow or press the down arrow key to see a "
        + "list of valid choices.";

    /// <summary>
    /// A value longer than the effective maximum length: <c>{0}</c> is the prompt, <c>{1}</c> the length.
    /// </summary>
    public const string MustBeAtMost = "{0} must be at most {1} characters.";

    /// <summary>The type failure of a checkbox field: <c>{0}</c> is the prompt.</summary>
    public const string MustBeTrueOrFalse = "{0} must be true or false.";

    /// <summary>The type failure of a text, multiline or legal-values field: <c>{0}</c> is the prompt.</summary>
    public const string MustBeText = "{0} must be text.";

    /// <summary>
    /// A text value that does not match its digit pattern: <c>{0}</c> is the prompt, <c>{1}</c> the pattern.
    /// </summary>
    public const string MustMatchPattern = "{0} must match the pattern {1}.";

    /// <summary>The message of each <c>unknown_field</c> key.</summary>
    public const string UnknownField = "Unknown field.";

    /// <summary>The message of each <c>unsupported_field</c> key.</summary>
    public const string UnsupportedFieldHere = "The field type is not supported here.";

    /// <summary><c>invalid_criteria</c>: a number operand that does not parse.</summary>
    public const string CriteriaNumber = "Enter a number.";

    /// <summary>
    /// <c>invalid_criteria</c>: an option operand that is not an integer in the <c>smallint</c> range.
    /// </summary>
    public const string CriteriaWholeNumber = "Enter a whole number from -32768 to 32767.";

    /// <summary><c>invalid_criteria</c>: a date operand that is not a real <c>YYYY-MM-DD</c> date.</summary>
    public const string CriteriaDate = "Enter a date as YYYY-MM-DD.";

    /// <summary><c>invalid_criteria</c>: a checkbox operand other than <c>true</c> or <c>false</c>.</summary>
    public const string CriteriaBoolean = "Enter true or false.";

    /// <summary><c>invalid_criteria</c>: a <c>LIKE</c> pattern longer than SQL Server accepts.</summary>
    public const string CriteriaTooLong = "The search value is too long.";

    /// <summary><c>invalid_criteria</c> under the key <c>criteria</c>: an empty criteria list.</summary>
    public const string CriteriaRequired = "Enter at least one search criterion.";

    /// <summary><c>invalid_criteria</c>, keyed by the stored field name: a field named more than once.</summary>
    public const string CriteriaDuplicate = "The field is named more than once.";

    /// <summary>
    /// The six legacy texts keyed by their <c>SharedStrings.resx</c> names, so a test can compare each with the
    /// resource value after trimming its trailing whitespace.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ResxTexts { get; } =
        new ReadOnlyDictionary<string, string>(
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["FIELD_IS_REQUIRED_LONG"] = FieldIsRequiredLong,
                ["VALUE_NOT_IN_RANGE"] = ValueNotInRange,
                ["ENTER_VALID_NUMBER"] = EnterValidNumber,
                ["ENTER_VALID_DATE"] = EnterValidDate,
                ["MAX_NONE_MASK_DIGITS_EXCEEDED"] = MaxNoneMaskDigitsExceeded,
                ["INVALID_DROPDOWN_VALUE"] = InvalidDropdownValue,
            });

    /// <summary>
    /// The text that names a field in its messages: its prompt as stored, or its name when it has none.
    /// </summary>
    /// <param name="field">The field.</param>
    /// <returns>The prompt, untrimmed, or the stored field name.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="field"/> is null.</exception>
    public static string PromptOf(FieldDef field)
    {
        ArgumentNullException.ThrowIfNull(field);
        return field.Prompt ?? field.Name;
    }

    /// <summary>The required-field message of one field, naming its prompt and its page.</summary>
    /// <remarks>
    /// Only the template is parsed for format items, so braces in a prompt or page name are written literally.
    /// </remarks>
    /// <param name="field">The empty required field.</param>
    /// <param name="page">The page that holds the field; its name, not its position, fills <c>{1}</c>.</param>
    /// <returns>The <see cref="FieldIsRequiredLong"/> text for the field.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="field"/> or <paramref name="page"/> is null.</exception>
    public static string Required(FieldDef field, PageDef page)
    {
        ArgumentNullException.ThrowIfNull(field);
        ArgumentNullException.ThrowIfNull(page);
        return string.Format(CultureInfo.InvariantCulture, FieldIsRequiredLong, PromptOf(field), page.Name);
    }

    /// <summary>The type-failure message of a data field.</summary>
    /// <remarks>
    /// The field-event request check prefixes this message with the field name, so the number and date
    /// messages, which carry no prompt, read naturally there and no message names the field twice.
    /// </remarks>
    /// <param name="field">A data field.</param>
    /// <returns>
    /// <see cref="EnterValidNumber"/> for number and option fields, <see cref="EnterValidDate"/> for date fields,
    /// <see cref="MustBeTrueOrFalse"/> for checkboxes, and <see cref="MustBeText"/> for the text family.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="field"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The field is a label, group or unsupported field, which has no value to check.
    /// </exception>
    public static string TypeMessage(FieldDef field)
    {
        ArgumentNullException.ThrowIfNull(field);
        return field.FieldType switch
        {
            FieldType.Number or FieldType.Option => EnterValidNumber,
            FieldType.Date => EnterValidDate,
            FieldType.Checkbox => FormatWithPrompt(MustBeTrueOrFalse, field),
            FieldType.Text or FieldType.Multiline or FieldType.LegalValues => FormatWithPrompt(MustBeText, field),
            _ => throw new ArgumentOutOfRangeException(
                nameof(field), "Only a data field has a type message."),
        };
    }

    /// <summary>The maximum-length message of a text-family field.</summary>
    /// <param name="field">A field whose effective maximum length is set.</param>
    /// <returns>The <see cref="MustBeAtMost"/> text with the prompt and the length as an invariant integer.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="field"/> is null.</exception>
    /// <exception cref="ArgumentException">The field has no maximum length.</exception>
    public static string MaxLength(FieldDef field)
    {
        ArgumentNullException.ThrowIfNull(field);
        var maxLength = field.Validation.MaxLength
            ?? throw new ArgumentException("The field has no maximum length.", nameof(field));
        return string.Format(CultureInfo.InvariantCulture, MustBeAtMost, PromptOf(field), maxLength);
    }

    /// <summary>The pattern message of a text field with a digit pattern.</summary>
    /// <param name="field">A field whose pattern is set.</param>
    /// <returns>The <see cref="MustMatchPattern"/> text with the prompt and the pattern as stored.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="field"/> is null.</exception>
    /// <exception cref="ArgumentException">The field has no pattern.</exception>
    public static string Pattern(FieldDef field)
    {
        ArgumentNullException.ThrowIfNull(field);
        var pattern = field.Validation.Pattern
            ?? throw new ArgumentException("The field has no pattern.", nameof(field));
        return string.Format(CultureInfo.InvariantCulture, MustMatchPattern, PromptOf(field), pattern);
    }

    /// <summary>The range message of a number or date field, with both bounds formatted from the definition.</summary>
    /// <param name="field">The field whose value is out of range.</param>
    /// <returns>
    /// The <see cref="ValueNotInRange"/> text with the lower bound as <c>{0}</c> and the upper bound as
    /// <c>{1}</c>, each formatted by <see cref="FormatBound"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="field"/> is null.</exception>
    public static string Range(FieldDef field)
    {
        ArgumentNullException.ThrowIfNull(field);
        return string.Format(
            CultureInfo.InvariantCulture,
            ValueNotInRange,
            FormatBound(field, field.Validation.Lower),
            FormatBound(field, field.Validation.Upper));
    }

    /// <summary>Formats one bound of a field as the range message shows it.</summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><description>A null bound gives an empty string.</description></item>
    /// <item><description>
    /// A number field's bound is written as its canonical decimal, with a leading <c>-</c> for a negative bound
    /// because the canonical decimal carries no sign: <c>0</c>, <c>120</c>, <c>80</c>, <c>110</c>.
    /// </description></item>
    /// <item><description>
    /// A date field's bound, a <c>YYYY-MM-DD</c> string or a <see cref="DateTime"/>, is written with the field's
    /// pattern converted as legacy <c>DateField.GetRange</c> converts it, or as <c>yyyy-MM-dd</c> when the field
    /// has no pattern: the bound 2011-01-15 of a <c>MM-DD-YYYY</c> field reads <c>01-15-2011</c>.
    /// </description></item>
    /// <item><description>
    /// A bound that cannot be converted, a non-finite number, a pattern that is not a valid date format, and any
    /// other field type give an empty string, so bad metadata never makes a message throw.
    /// </description></item>
    /// </list>
    /// </remarks>
    /// <param name="field">The field the bound belongs to.</param>
    /// <param name="bound">The bound as the definition carries it.</param>
    /// <returns>The formatted bound, or an empty string.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="field"/> is null.</exception>
    public static string FormatBound(FieldDef field, object? bound)
    {
        ArgumentNullException.ThrowIfNull(field);
        if (bound is null)
        {
            return string.Empty;
        }

        return field.FieldType switch
        {
            FieldType.Number => FormatNumberBound(bound),
            FieldType.Date => FormatDateBound(bound, field.Validation.Pattern),
            _ => string.Empty,
        };
    }

    private static string FormatWithPrompt(string template, FieldDef field) =>
        string.Format(CultureInfo.InvariantCulture, template, PromptOf(field));

    private static string FormatNumberBound(object bound)
    {
        if (!TryToDouble(bound, out var number) || !double.IsFinite(number))
        {
            return string.Empty;
        }

        return (number < 0 ? "-" : string.Empty) + FieldValueCodec.CanonicalDecimal(Math.Abs(number));
    }

    // Only numeric CLR types and numeric text convert: a boolean or a character is IConvertible as well, but is
    // not a number bound.
    private static bool TryToDouble(object bound, out double number)
    {
        switch (bound)
        {
            case double value:
                number = value;
                return true;
            case float or decimal or byte or sbyte or short or ushort or int or uint or long or ulong:
                number = Convert.ToDouble(bound, CultureInfo.InvariantCulture);
                return true;
            case string text:
                return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number);
            default:
                number = 0;
                return false;
        }
    }

    private static string FormatDateBound(object bound, string? pattern)
    {
        DateTime date;
        switch (bound)
        {
            case DateTime value:
                date = value;
                break;
            case string text when FieldValueCodec.TryParseIsoDate(text, out var parsed):
                date = parsed;
                break;
            default:
                return string.Empty;
        }

        try
        {
            return date.ToString(FormDefinitionBuilder.LegacyDateFormat(pattern), CultureInfo.InvariantCulture);
        }
        catch (FormatException)
        {
            // A one-character pattern that is not a standard .NET date format makes the format itself invalid.
            return string.Empty;
        }
    }
}
