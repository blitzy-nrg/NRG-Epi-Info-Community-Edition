using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using EpiInfo.Domain.Contracts;

namespace EpiInfo.Domain.Values;

// The single value converter shared by the validator, the store readers, search and field events. The Domain
// may not reference System.Text.Json (the compiled-reference guard admits only the core System namespaces),
// so the API reduces each JsonElement to a JsonInput and this file never sees a JSON type. Every member is
// static and pure, and every type is immutable, so the codec is safe to share across requests and threads.
//
// Type failures are reported as a DecodeStatus, never as a message: the validation folder owns the texts, and
// this folder must not reference it. No exception message here quotes a value, only field and CLR type names,
// because values never reach a log or a problem body.

/// <summary>The JSON token kinds a <see cref="JsonInput"/> can carry.</summary>
public enum JsonInputKind
{
    /// <summary>The JSON literal <c>null</c>.</summary>
    Null,

    /// <summary>A JSON string.</summary>
    String,

    /// <summary>A JSON number.</summary>
    Number,

    /// <summary>The JSON literal <c>true</c>.</summary>
    True,

    /// <summary>The JSON literal <c>false</c>.</summary>
    False,

    /// <summary>A JSON object.</summary>
    Object,

    /// <summary>A JSON array.</summary>
    Array,
}

/// <summary>
/// One JSON value of a request, reduced to what the codec and the validator need, so that the Domain never
/// depends on a JSON library. The API builds it from a <c>JsonElement</c> with the static factories.
/// </summary>
/// <param name="Kind">The token kind.</param>
/// <param name="Text">The string value for <see cref="JsonInputKind.String"/>; null for every other kind.</param>
/// <param name="Number">
/// The value of a <see cref="JsonInputKind.Number"/> token as a finite <see cref="double"/>; null when the
/// token does not convert to a finite double, and null for every other kind.
/// </param>
/// <param name="RawText">
/// The raw token text, as <c>JsonElement.GetRawText()</c> returns it. It is consulted only for
/// <see cref="JsonInputKind.Number"/>, by the 39-character limit of a number field whose pattern is
/// <c>None</c>, because the typed text of a number never reaches the server.
/// </param>
public readonly record struct JsonInput(JsonInputKind Kind, string? Text, double? Number, string RawText)
{
    // The factories Object and Array shadow System.Object and System.Array inside this body, so the code here
    // uses only the keywords object and string.

    /// <summary>The JSON literal <c>null</c>.</summary>
    public static JsonInput Null { get; } = new(JsonInputKind.Null, null, null, "null");

    /// <summary>Creates a <see cref="JsonInputKind.String"/> input.</summary>
    /// <param name="value">The string value, without JSON quoting or escapes.</param>
    /// <param name="rawText">The raw token text; the value itself when omitted.</param>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is null.</exception>
    public static JsonInput FromString(string value, string? rawText = null)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new JsonInput(JsonInputKind.String, value, null, rawText ?? value);
    }

    /// <summary>Creates a <see cref="JsonInputKind.Number"/> input.</summary>
    /// <param name="value">
    /// The token converted to <see cref="double"/>, or null when it does not convert. NaN and infinities are
    /// stored as null, so a non-finite number can never pass as finite.
    /// </param>
    /// <param name="rawText">The raw token text.</param>
    /// <exception cref="ArgumentNullException"><paramref name="rawText"/> is null.</exception>
    public static JsonInput FromNumber(double? value, string rawText)
    {
        ArgumentNullException.ThrowIfNull(rawText);
        double? finite = value is double number && double.IsFinite(number) ? number : null;
        return new JsonInput(JsonInputKind.Number, null, finite, rawText);
    }

    /// <summary>Creates a <see cref="JsonInputKind.True"/> or <see cref="JsonInputKind.False"/> input.</summary>
    /// <param name="value">The boolean literal.</param>
    public static JsonInput FromBoolean(bool value) => value
        ? new JsonInput(JsonInputKind.True, null, null, "true")
        : new JsonInput(JsonInputKind.False, null, null, "false");

    /// <summary>Creates a <see cref="JsonInputKind.Object"/> input.</summary>
    /// <param name="rawText">The raw token text.</param>
    /// <exception cref="ArgumentNullException"><paramref name="rawText"/> is null.</exception>
    public static JsonInput Object(string rawText)
    {
        ArgumentNullException.ThrowIfNull(rawText);
        return new JsonInput(JsonInputKind.Object, null, null, rawText);
    }

    /// <summary>Creates a <see cref="JsonInputKind.Array"/> input.</summary>
    /// <param name="rawText">The raw token text.</param>
    /// <exception cref="ArgumentNullException"><paramref name="rawText"/> is null.</exception>
    public static JsonInput Array(string rawText)
    {
        ArgumentNullException.ThrowIfNull(rawText);
        return new JsonInput(JsonInputKind.Array, null, null, rawText);
    }
}

/// <summary>The outcome of decoding one JSON value for a field.</summary>
public enum DecodeStatus
{
    /// <summary>
    /// The value is empty: null, or <c>""</c> for the text family and date fields. It is the zero value, so a
    /// <c>default</c> <see cref="DecodeResult"/> is empty.
    /// </summary>
    Empty,

    /// <summary>The value has the field's type; <see cref="DecodeResult.Value"/> holds it.</summary>
    Value,

    /// <summary>The JSON type or text does not fit the field's type.</summary>
    TypeMismatch,

    /// <summary>An integral option value outside the <c>smallint</c> range, so it can be no option's index.</summary>
    NotAnOption,
}

/// <summary>The result of <see cref="FieldValueCodec.Decode"/>.</summary>
/// <remarks>
/// <see cref="Value"/> is non-null exactly when <see cref="Status"/> is <see cref="DecodeStatus.Value"/>, for
/// every instance, including the <c>default</c> result, whose status is <see cref="DecodeStatus.Empty"/>.
/// </remarks>
public readonly record struct DecodeResult
{
    private DecodeResult(DecodeStatus status, object? value)
    {
        Status = status;
        Value = value;
    }

    /// <summary>The outcome.</summary>
    public DecodeStatus Status { get; }

    /// <summary>
    /// The typed value, the CLR type of the field's column family: <see cref="string"/>, <see cref="double"/>,
    /// <see cref="bool"/>, <see cref="short"/> or <see cref="DateTime"/>; null for every other status.
    /// </summary>
    public object? Value { get; }

    /// <summary>An empty value, stored as NULL.</summary>
    public static DecodeResult Empty { get; } = new(DecodeStatus.Empty, null);

    /// <summary>A value whose JSON type or text does not fit the field's type.</summary>
    public static DecodeResult TypeMismatch { get; } = new(DecodeStatus.TypeMismatch, null);

    /// <summary>An integral option value that can be no option's index.</summary>
    public static DecodeResult NotAnOption { get; } = new(DecodeStatus.NotAnOption, null);

    /// <summary>True when <see cref="Status"/> is <see cref="DecodeStatus.Value"/> and the payload is non-null.</summary>
    [MemberNotNullWhen(true, nameof(Value))]
    public bool HasValue => Status == DecodeStatus.Value && Value is not null;

    /// <summary>A decoded value.</summary>
    /// <param name="value">
    /// The typed value: a <see cref="string"/>, <see cref="double"/>, <see cref="bool"/>, <see cref="short"/>
    /// or <see cref="DateTime"/>.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="value"/> is not of a column-family CLR type.</exception>
    public static DecodeResult Of(object value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value is not (string or double or bool or short or DateTime))
        {
            throw new ArgumentException(
                $"A decoded value of CLR type {value.GetType().Name} is not of a column-family type.",
                nameof(value));
        }

        return new DecodeResult(DecodeStatus.Value, value);
    }
}

/// <summary>
/// Converts field values between their JSON form, the CLR type of their column family and the DTO scalar,
/// and renders the canonical decimal that the server and the browser both judge numbers by.
/// </summary>
/// <remarks>
/// Only data field types have values: <see cref="FieldType.Text"/>, <see cref="FieldType.Multiline"/>,
/// <see cref="FieldType.LegalValues"/>, <see cref="FieldType.Number"/>, <see cref="FieldType.Date"/>,
/// <see cref="FieldType.Checkbox"/> and <see cref="FieldType.Option"/>, the types to which
/// <see cref="ColumnFamilies.ForFieldType"/> assigns a family. Every parse and format uses the invariant
/// culture.
/// </remarks>
public static class FieldValueCodec
{
    /// <summary>
    /// The earliest date a date field accepts, 1800-01-01; the legacy client rejects earlier dates.
    /// </summary>
    public static readonly DateTime MinimumDate = new(1800, 1, 1);

    private const string IsoDateFormat = "yyyy-MM-dd";

    /// <summary>
    /// Parses exactly <c>YYYY-MM-DD</c> with ASCII digits into a real date, with no lower floor.
    /// </summary>
    /// <remarks>
    /// The format is checked character by character rather than with a regular expression, because
    /// <c>\d</c> matches non-ASCII digits and <c>$</c> matches before a trailing newline. Year 0000 and
    /// impossible dates such as <c>2021-02-29</c> fail. Search accepts the whole result range from
    /// 0001-01-01; <see cref="Decode"/> applies <see cref="MinimumDate"/> on top.
    /// </remarks>
    /// <param name="text">The text to parse.</param>
    /// <param name="date">
    /// The date at 00:00:00 with kind <see cref="DateTimeKind.Unspecified"/>; <see cref="DateTime.MinValue"/>
    /// when parsing fails.
    /// </param>
    /// <returns>True when <paramref name="text"/> is a real date in exactly that format.</returns>
    public static bool TryParseIsoDate(string? text, out DateTime date)
    {
        date = default;
        if (text is null || text.Length != IsoDateFormat.Length)
        {
            return false;
        }

        for (var i = 0; i < text.Length; i++)
        {
            var valid = i is 4 or 7 ? text[i] == '-' : char.IsAsciiDigit(text[i]);
            if (!valid)
            {
                return false;
            }
        }

        return DateTime.TryParseExact(
            text, IsoDateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }

    /// <summary>Formats the date part of a value as <c>YYYY-MM-DD</c>.</summary>
    /// <param name="value">The value; any time of day is dropped.</param>
    /// <returns>The ISO date text.</returns>
    public static string FormatIsoDate(DateTime value) =>
        value.Date.ToString(IsoDateFormat, CultureInfo.InvariantCulture);

    /// <summary>
    /// Decodes one JSON value for a data field into the CLR type of the field's column family.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><description>
    /// <c>null</c> is <see cref="DecodeStatus.Empty"/> for every type, and an object or array is
    /// <see cref="DecodeStatus.TypeMismatch"/>.
    /// </description></item>
    /// <item><description>
    /// Text, multiline and legal values take a string, kept untrimmed; <c>""</c> is empty.
    /// </description></item>
    /// <item><description>
    /// A date takes a <c>YYYY-MM-DD</c> string of a real date not before <see cref="MinimumDate"/>, decoded to
    /// a <see cref="DateTime"/> at 00:00:00; <c>""</c> is empty.
    /// </description></item>
    /// <item><description>A number takes a finite JSON number, decoded to <see cref="double"/>.</description></item>
    /// <item><description>
    /// An option takes an integral JSON number, decoded to <see cref="short"/>; an integral number outside the
    /// <c>smallint</c> range is <see cref="DecodeStatus.NotAnOption"/>.
    /// </description></item>
    /// <item><description>A checkbox takes <c>true</c> or <c>false</c>, decoded to <see cref="bool"/>.</description></item>
    /// </list>
    /// For number, option and checkbox fields a string, <c>""</c> included, is a type mismatch.
    /// </remarks>
    /// <param name="type">The field's type.</param>
    /// <param name="input">The JSON value.</param>
    /// <returns>The decoded value, or the reason there is none.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="type"/> is <see cref="FieldType.Label"/>, <see cref="FieldType.Group"/> or
    /// <see cref="FieldType.Unsupported"/>, which have no value; callers drop those entries first.
    /// </exception>
    public static DecodeResult Decode(FieldType type, JsonInput input)
    {
        var family = RequireFamily(type);

        switch (input.Kind)
        {
            case JsonInputKind.Null:
                return DecodeResult.Empty;
            case JsonInputKind.String:
            case JsonInputKind.Number:
            case JsonInputKind.True:
            case JsonInputKind.False:
                break;
            default:
                return DecodeResult.TypeMismatch;
        }

        return family switch
        {
            ColumnFamily.Text or ColumnFamily.LongText => DecodeText(input),
            ColumnFamily.Date => DecodeDate(input),
            ColumnFamily.Number => DecodeNumber(input),
            ColumnFamily.Int16 => DecodeOption(input),
            ColumnFamily.Boolean => DecodeCheckbox(input),
            _ => throw new ArgumentOutOfRangeException(nameof(type)),
        };
    }

    private static DecodeResult DecodeText(JsonInput input)
    {
        if (input.Kind != JsonInputKind.String || input.Text is not { } text)
        {
            return DecodeResult.TypeMismatch;
        }

        return text.Length == 0 ? DecodeResult.Empty : DecodeResult.Of(text);
    }

    private static DecodeResult DecodeDate(JsonInput input)
    {
        if (input.Kind != JsonInputKind.String || input.Text is not { } text)
        {
            return DecodeResult.TypeMismatch;
        }

        if (text.Length == 0)
        {
            return DecodeResult.Empty;
        }

        return TryParseIsoDate(text, out var date) && date >= MinimumDate
            ? DecodeResult.Of(date)
            : DecodeResult.TypeMismatch;
    }

    // The finiteness test repeats JsonInput.FromNumber's because the positional constructor is public, so an
    // input built without the factory could otherwise carry NaN or an infinity.
    private static DecodeResult DecodeNumber(JsonInput input) =>
        input.Kind == JsonInputKind.Number && input.Number is double number && double.IsFinite(number)
            ? DecodeResult.Of(number)
            : DecodeResult.TypeMismatch;

    private static DecodeResult DecodeOption(JsonInput input)
    {
        if (input.Kind != JsonInputKind.Number || input.Number is not double number || !double.IsFinite(number))
        {
            return DecodeResult.TypeMismatch;
        }

        if (!double.IsInteger(number))
        {
            return DecodeResult.TypeMismatch;
        }

        // Compared as double before the cast, so a value such as 1e300 never overflows; the cast of an
        // in-range integer is exact, unlike Convert.ToInt16, which rounds.
        if (number < short.MinValue || number > short.MaxValue)
        {
            return DecodeResult.NotAnOption;
        }

        return DecodeResult.Of((short)number);
    }

    private static DecodeResult DecodeCheckbox(JsonInput input) => input.Kind switch
    {
        JsonInputKind.True => DecodeResult.Of(true),
        JsonInputKind.False => DecodeResult.Of(false),
        _ => DecodeResult.TypeMismatch,
    };

    /// <summary>
    /// Renders a finite number as its canonical decimal: the shortest round-trip digits, with any exponent
    /// expanded to plain notation and the sign dropped.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The digits are <c>double.ToString("R", CultureInfo.InvariantCulture)</c>, which on .NET Core 3.0 and
    /// later are the shortest round-trip digits, the same as JavaScript's <c>String(n)</c>; the browser's
    /// <c>validateField.ts</c> applies this rule to <c>String(n)</c>. The two runtimes switch to exponent
    /// notation at different magnitudes (.NET writes <c>1E+15</c>, <c>1E+21</c>, <c>1.5E-07</c> and
    /// <c>5E-324</c>), and the expansion makes both agree. Number patterns count the digits of this text, and
    /// range messages format their bounds with it.
    /// </para>
    /// <para>
    /// Examples follow. The vectors shared with the client's tests are in
    /// <c>FieldValueCodecTests.CanonicalDecimalVectors</c>.
    /// </para>
    /// <list type="table">
    /// <listheader><term>Input literal</term><description>Canonical</description></listheader>
    /// <item><term><c>0</c></term><description><c>0</c></description></item>
    /// <item><term><c>-0</c></term><description><c>0</c></description></item>
    /// <item><term><c>1e2</c></term><description><c>100</c></description></item>
    /// <item><term><c>98.250</c></term><description><c>98.25</c></description></item>
    /// <item><term><c>2.5e-3</c></term><description><c>0.0025</c></description></item>
    /// <item><term><c>123.45</c></term><description><c>123.45</c></description></item>
    /// <item><term><c>-7.5</c></term><description><c>7.5</c></description></item>
    /// <item><term><c>1e21</c></term><description><c>1000000000000000000000</c></description></item>
    /// <item><term><c>1.5e-7</c></term><description><c>0.00000015</c></description></item>
    /// <item><term><c>0.1</c></term><description><c>0.1</c></description></item>
    /// <item><term><c>120</c></term><description><c>120</c></description></item>
    /// <item><term><c>1e15</c></term><description><c>1000000000000000</c></description></item>
    /// <item><term><c>0.00001</c></term><description><c>0.00001</c></description></item>
    /// <item><term><c>5e-324</c></term><description><c>0.</c> + 323 zeros + <c>5</c> (326 characters)</description></item>
    /// <item><term><c>1.7976931348623157e308</c></term><description><c>17976931348623157</c> + 292 zeros (309 characters)</description></item>
    /// </list>
    /// </remarks>
    /// <param name="value">A finite number.</param>
    /// <returns>The canonical decimal text, never signed and never in exponent notation.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="value"/> is NaN or an infinity.</exception>
    public static string CanonicalDecimal(double value)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentOutOfRangeException(nameof(value), "The number must be finite.");
        }

        var text = value.ToString("R", CultureInfo.InvariantCulture);
        if (text.StartsWith('-'))
        {
            text = text[1..];
        }

        // "R" with the invariant culture writes the exponent marker as an upper-case E.
        var exponentAt = text.IndexOf('E');
        if (exponentAt >= 0)
        {
            text = ExpandExponent(text[..exponentAt], text[(exponentAt + 1)..]);
        }

        return NormaliseDecimal(text);
    }

    /// <summary>
    /// Re-types a value the provider read from a data column as the DTO scalar of its field: a string, a
    /// double, a boolean, a <c>YYYY-MM-DD</c> string or an integer.
    /// </summary>
    /// <remarks>
    /// Reads never recompute values: this only converts the stored value to its response representation.
    /// A zero-length text-family string returns null, matching <see cref="Decode"/> treating <c>""</c> as empty.
    /// Other strings are unchanged, including whitespace. Numbers of a type <see cref="TryWidenToDouble"/>
    /// accepts become <see cref="double"/>, dates lose their time of day (date columns are written at 00:00:00),
    /// and option indexes become <see cref="int"/>.
    /// </remarks>
    /// <param name="type">The field's type.</param>
    /// <param name="clrValue">The provider value; null or <see cref="DBNull.Value"/> for SQL NULL.</param>
    /// <returns>The scalar, or null for SQL NULL or a zero-length text-family string.</returns>
    /// <exception cref="ArgumentException"><paramref name="type"/> has no value.</exception>
    /// <exception cref="InvalidOperationException">
    /// The value's CLR type does not belong to the field type, a number is not finite, or an option index is
    /// outside the <see cref="int"/> range. The message names the field type and the CLR type, never the value.
    /// </exception>
    public static object? ToScalar(FieldType type, object? clrValue)
    {
        var family = RequireFamily(type);
        if (clrValue is null or DBNull)
        {
            return null;
        }

        switch (family)
        {
            case ColumnFamily.Text:
            case ColumnFamily.LongText:
                if (clrValue is string text)
                {
                    return text.Length == 0 ? null : text;
                }

                break;
            case ColumnFamily.Number:
                if (TryWidenToDouble(clrValue, out var number))
                {
                    return double.IsFinite(number)
                        ? number
                        : throw new InvalidOperationException(
                            $"A stored {type} value of CLR type {clrValue.GetType().Name} is not a finite number.");
                }

                break;
            case ColumnFamily.Boolean:
                if (clrValue is bool flag)
                {
                    return flag;
                }

                break;
            case ColumnFamily.Date:
                if (clrValue is DateTime date)
                {
                    return FormatIsoDate(date);
                }

                break;
            case ColumnFamily.Int16:
                switch (clrValue)
                {
                    case short index16:
                        return (int)index16;
                    case byte indexByte:
                        return (int)indexByte;
                    case sbyte indexSByte:
                        return (int)indexSByte;
                    case ushort indexUShort:
                        return (int)indexUShort;
                    case int index32:
                        return index32;
                    case long index64 when index64 is >= int.MinValue and <= int.MaxValue:
                        return (int)index64;
                    case long:
                        throw new InvalidOperationException(
                            $"A stored {type} value of CLR type {nameof(Int64)} is outside the {nameof(Int32)} range.");
                }

                break;
        }

        throw new InvalidOperationException(
            $"A stored value of CLR type {clrValue.GetType().Name} cannot be read for a {type} field.");
    }

    /// <summary>
    /// Converts a value the check-code interpreter assigned to a field into the field's DTO scalar, when the
    /// value fits the field.
    /// </summary>
    /// <remarks>
    /// A false return makes the caller drop the assignment and report an error diagnostic. Text-family fields
    /// take strings: a zero-length string succeeds with a null scalar, matching <see cref="Decode"/> treating
    /// <c>""</c> as empty. Other strings are unchanged, including whitespace. Number fields take a finite
    /// value of a type <see cref="TryWidenToDouble"/> accepts. Option fields take an integral value of such a
    /// type within the <c>smallint</c> range, returned as <see cref="int"/>. Checkbox fields take booleans.
    /// Date fields take a <see cref="DateTime"/>, or a <c>YYYY-MM-DD</c> string, whose date is not before
    /// <see cref="MinimumDate"/>, so the client never receives an assigned value that <see cref="Decode"/>
    /// would reject when it is saved.
    /// </remarks>
    /// <param name="type">The field's type.</param>
    /// <param name="value">The assigned value; null or <see cref="DBNull.Value"/> for a missing value.</param>
    /// <param name="scalar">
    /// The scalar on success, which is null for a missing value; null on failure.
    /// </param>
    /// <returns>
    /// True when the value fits the field; false when it does not, or when <paramref name="type"/> has no value.
    /// </returns>
    public static bool TryToScalar(FieldType type, object? value, out object? scalar)
    {
        scalar = null;
        if (!Enum.IsDefined(type) || ColumnFamilies.ForFieldType(type) is not { } family)
        {
            return false;
        }

        if (value is null or DBNull)
        {
            return true;
        }

        switch (family)
        {
            case ColumnFamily.Text:
            case ColumnFamily.LongText:
                if (value is string text)
                {
                    scalar = text.Length == 0 ? null : text;
                    return true;
                }

                return false;
            case ColumnFamily.Number:
                if (TryWidenToDouble(value, out var number) && double.IsFinite(number))
                {
                    scalar = number;
                    return true;
                }

                return false;
            case ColumnFamily.Int16:
                if (TryReadOptionIndex(value, out var index))
                {
                    scalar = index;
                    return true;
                }

                return false;
            case ColumnFamily.Boolean:
                if (value is bool flag)
                {
                    scalar = flag;
                    return true;
                }

                return false;
            case ColumnFamily.Date:
                if (value is DateTime date && date.Date >= MinimumDate)
                {
                    scalar = FormatIsoDate(date);
                    return true;
                }

                if (value is string iso && TryParseIsoDate(iso, out var parsed) && parsed >= MinimumDate)
                {
                    scalar = FormatIsoDate(parsed);
                    return true;
                }

                return false;
            default:
                return false;
        }
    }

    private static ColumnFamily RequireFamily(FieldType type) =>
        ColumnFamilies.ForFieldType(type)
        ?? throw new ArgumentException($"Field type {type} has no column and no value.", nameof(type));

    /// <summary>
    /// Re-types a value as a <see cref="double"/> without parsing text. The supported input types are
    /// <see cref="double"/>, <see cref="float"/>, <see cref="decimal"/>, <see cref="byte"/>, <see cref="sbyte"/>,
    /// <see cref="short"/>, <see cref="ushort"/>, <see cref="int"/>, <see cref="uint"/>, <see cref="long"/> and
    /// <see cref="ulong"/>.
    /// </summary>
    /// <remarks>
    /// A <see cref="double"/> is unchanged; other supported types are widened or use the decimal-to-double
    /// conversion. The result may be non-finite; callers that require a finite number must check
    /// <see cref="double.IsFinite(double)"/>.
    /// This is the one numeric conversion shared by <see cref="ToScalar"/>, <see cref="TryToScalar"/> and
    /// <c>ValidationMessages.FormatBound</c>, so a number range check that converts its bounds with it
    /// compares against the same bounds the range message displays.
    /// </remarks>
    /// <param name="value">The value to re-type.</param>
    /// <param name="number">The converted number on success, or zero on failure.</param>
    /// <returns>
    /// True for a supported input type; false for every other input, including <c>null</c>, a boolean, a character,
    /// a string, or other numeric types such as <c>nint</c>, <c>nuint</c>, <c>Half</c>, <c>Int128</c>,
    /// <c>UInt128</c> and <c>BigInteger</c>.
    /// </returns>
    public static bool TryWidenToDouble(object? value, out double number)
    {
        switch (value)
        {
            case double d:
                number = d;
                return true;
            case float f:
                number = f;
                return true;
            case decimal m:
                number = (double)m;
                return true;
            case byte b:
                number = b;
                return true;
            case sbyte sb:
                number = sb;
                return true;
            case short s:
                number = s;
                return true;
            case ushort us:
                number = us;
                return true;
            case int i:
                number = i;
                return true;
            case uint ui:
                number = ui;
                return true;
            case long l:
                number = l;
                return true;
            case ulong ul:
                number = ul;
                return true;
            default:
                number = 0;
                return false;
        }
    }

    // An integral numeric value within the smallint range of an option column. Integer types convert to
    // double exactly near that range, so one finite, integral and range test covers every type but decimal,
    // whose integral test is done in decimal arithmetic.
    private static bool TryReadOptionIndex(object value, out int index)
    {
        index = 0;
        if (value is decimal m)
        {
            if (m != decimal.Truncate(m) || m < short.MinValue || m > short.MaxValue)
            {
                return false;
            }

            index = (int)m;
            return true;
        }

        if (!TryWidenToDouble(value, out var number)
            || !double.IsFinite(number)
            || !double.IsInteger(number)
            || number < short.MinValue
            || number > short.MaxValue)
        {
            return false;
        }

        index = (int)number;
        return true;
    }

    // mantissa holds digits with at most one '.', exponent a signed integer such as "+21" or "-07".
    private static string ExpandExponent(string mantissa, string exponentText)
    {
        var exponent = int.Parse(exponentText, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        var dot = mantissa.IndexOf('.');
        var integerPart = dot >= 0 ? mantissa[..dot] : mantissa;
        var fractionPart = dot >= 0 ? mantissa[(dot + 1)..] : string.Empty;
        var digits = integerPart + fractionPart;
        var point = integerPart.Length + exponent;

        if (point <= 0)
        {
            return "0." + new string('0', -point) + digits;
        }

        if (point >= digits.Length)
        {
            return digits + new string('0', point - digits.Length);
        }

        return digits[..point] + "." + digits[point..];
    }

    // Keeps one integer digit, drops trailing fraction zeros and a bare '.'.
    private static string NormaliseDecimal(string text)
    {
        var dot = text.IndexOf('.');
        var integerPart = (dot >= 0 ? text[..dot] : text).TrimStart('0');
        var fractionPart = dot >= 0 ? text[(dot + 1)..].TrimEnd('0') : string.Empty;

        if (integerPart.Length == 0)
        {
            integerPart = "0";
        }

        return fractionPart.Length == 0 ? integerPart : integerPart + "." + fractionPart;
    }
}
