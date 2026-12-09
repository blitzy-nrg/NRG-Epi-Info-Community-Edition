using System.Globalization;
using System.Text.RegularExpressions;
using EpiInfo.Domain.Contracts;
using EpiInfo.Domain.Values;
using Xunit;

namespace EpiInfo.Domain.Tests.Values;

/// <summary>
/// Pins the contract of <see cref="FieldValueCodec"/>, the one converter between request JSON values, the CLR types
/// of the column families and the DTO scalars, which the validator, the store readers, search and field events
/// share. The canonical-decimal vectors are mirrored line for line by the browser's validation tests, so the server
/// and the client judge every number by the same text.
/// </summary>
public sealed class FieldValueCodecTests
{
    // The client's draft rule for a typed number. ECMAScript semantics keep \d to ASCII digits, as in the browser.
    private static readonly Regex NumberDraft =
        new(@"^[+-]?(\d+\.?\d*|\.\d+)([eE][+-]?\d+)?$", RegexOptions.ECMAScript);

    public static TheoryData<FieldType> DataTypes => new()
    {
        FieldType.Text,
        FieldType.Multiline,
        FieldType.LegalValues,
        FieldType.Number,
        FieldType.Date,
        FieldType.Checkbox,
        FieldType.Option,
    };

    public static TheoryData<FieldType> NonDataTypes => new()
    {
        FieldType.Label,
        FieldType.Group,
        FieldType.Unsupported,
    };

    // ---- Decode: values shared by every data type -------------------------------------------------------------

    [Theory]
    [MemberData(nameof(DataTypes))]
    public void NullAndDBNullAreNoValueForEveryDataType(FieldType type)
    {
        AssertStatus(DecodeStatus.Empty, FieldValueCodec.Decode(type, JsonInput.Null));

        Assert.Null(FieldValueCodec.ToScalar(type, null));
        Assert.Null(FieldValueCodec.ToScalar(type, DBNull.Value));

        Assert.True(FieldValueCodec.TryToScalar(type, null, out var fromNull));
        Assert.Null(fromNull);
        Assert.True(FieldValueCodec.TryToScalar(type, DBNull.Value, out var fromDbNull));
        Assert.Null(fromDbNull);
    }

    [Theory]
    [MemberData(nameof(DataTypes))]
    public void ObjectsAndArraysAreTypeMismatchesForEveryDataType(FieldType type)
    {
        AssertStatus(DecodeStatus.TypeMismatch, FieldValueCodec.Decode(type, Json("{}")));
        AssertStatus(DecodeStatus.TypeMismatch, FieldValueCodec.Decode(type, Json("{\"value\":\"abc\"}")));
        AssertStatus(DecodeStatus.TypeMismatch, FieldValueCodec.Decode(type, Json("[]")));
        AssertStatus(DecodeStatus.TypeMismatch, FieldValueCodec.Decode(type, Json("[\"abc\"]")));
    }

    // "" is empty, and stored as NULL, for the text family and dates.
    [Theory]
    [InlineData(FieldType.Text)]
    [InlineData(FieldType.Multiline)]
    [InlineData(FieldType.LegalValues)]
    [InlineData(FieldType.Date)]
    public void EmptyStringIsEmptyForTheTextFamilyAndDates(FieldType type) =>
        AssertStatus(DecodeStatus.Empty, FieldValueCodec.Decode(type, JsonInput.FromString(string.Empty)));

    // "" is a type failure, never empty, for numbers, options and checkboxes.
    [Theory]
    [InlineData(FieldType.Number)]
    [InlineData(FieldType.Option)]
    [InlineData(FieldType.Checkbox)]
    public void EmptyStringIsATypeMismatchForNumbersOptionsAndCheckboxes(FieldType type) =>
        AssertStatus(DecodeStatus.TypeMismatch, FieldValueCodec.Decode(type, JsonInput.FromString(string.Empty)));

    // Each token is raw JSON text, read by Json() below.
    [Theory]
    // The text family takes only a JSON string.
    [InlineData(FieldType.Text, "5")]
    [InlineData(FieldType.Text, "true")]
    [InlineData(FieldType.Text, "false")]
    [InlineData(FieldType.Multiline, "5")]
    [InlineData(FieldType.Multiline, "true")]
    [InlineData(FieldType.Multiline, "false")]
    [InlineData(FieldType.LegalValues, "5")]
    [InlineData(FieldType.LegalValues, "true")]
    [InlineData(FieldType.LegalValues, "false")]
    // A number takes only a finite JSON number; numeric-looking strings are never re-parsed.
    [InlineData(FieldType.Number, "\"5\"")]
    [InlineData(FieldType.Number, "\"98.25\"")]
    [InlineData(FieldType.Number, "1e400")]
    [InlineData(FieldType.Number, "-1e400")]
    [InlineData(FieldType.Number, "true")]
    [InlineData(FieldType.Number, "false")]
    // An option takes only an integral, finite JSON number.
    [InlineData(FieldType.Option, "1.5")]
    [InlineData(FieldType.Option, "-0.25")]
    [InlineData(FieldType.Option, "\"1\"")]
    [InlineData(FieldType.Option, "1e400")]
    [InlineData(FieldType.Option, "true")]
    [InlineData(FieldType.Option, "false")]
    // A checkbox takes only the JSON literals true and false.
    [InlineData(FieldType.Checkbox, "\"true\"")]
    [InlineData(FieldType.Checkbox, "\"false\"")]
    [InlineData(FieldType.Checkbox, "1")]
    [InlineData(FieldType.Checkbox, "0")]
    // A date takes only a YYYY-MM-DD string of a real date from 1800-01-01, the legacy floor.
    [InlineData(FieldType.Date, "\"1799-12-31\"")]
    [InlineData(FieldType.Date, "\"0001-01-01\"")]
    [InlineData(FieldType.Date, "\"2012-02-30\"")]
    [InlineData(FieldType.Date, "\"12-03-2012\"")]
    [InlineData(FieldType.Date, "\"2012-3-4\"")]
    [InlineData(FieldType.Date, "\"2012-03-04T00:00:00\"")]
    [InlineData(FieldType.Date, "\" 2012-03-04\"")]
    [InlineData(FieldType.Date, "20120304")]
    [InlineData(FieldType.Date, "true")]
    public void TokensOfTheWrongTypeAreTypeMismatches(FieldType type, string token) =>
        AssertStatus(DecodeStatus.TypeMismatch, FieldValueCodec.Decode(type, Json(token)));

    // ---- Decode: text family ----------------------------------------------------------------------------------

    [Theory]
    [InlineData(FieldType.Text, "abc")]
    [InlineData(FieldType.Text, " padded ")]
    [InlineData(FieldType.Text, "null")]
    [InlineData(FieldType.Multiline, "abc")]
    [InlineData(FieldType.Multiline, " padded ")]
    [InlineData(FieldType.Multiline, "line one\r\nline two")]
    [InlineData(FieldType.LegalValues, "abc")]
    [InlineData(FieldType.LegalValues, " padded ")]
    [InlineData(FieldType.LegalValues, "0")]
    public void TextFamilyKeepsAStringExactlyAsSent(FieldType type, string text) =>
        AssertDecodesTo(text, FieldValueCodec.Decode(type, JsonInput.FromString(text)));

    // ---- Decode: number ---------------------------------------------------------------------------------------

    [Theory]
    [InlineData("98.25", 98.25)]
    [InlineData("98.250", 98.25)]
    [InlineData("0", 0.0)]
    [InlineData("-12.5", -12.5)]
    [InlineData("1e2", 100.0)]
    [InlineData("2.5E-3", 0.0025)]
    [InlineData("1.7976931348623157e308", double.MaxValue)]
    public void NumberDecodesAFiniteJsonNumberToDouble(string token, double expected) =>
        AssertDecodesTo(expected, FieldValueCodec.Decode(FieldType.Number, Json(token)));

    // The positional constructor bypasses FromNumber, so the codec must reject a non-finite number itself.
    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void NonFiniteNumbersBuiltWithoutTheFactoryAreTypeMismatches(double value)
    {
        var input = new JsonInput(JsonInputKind.Number, null, value, "1e400");

        AssertStatus(DecodeStatus.TypeMismatch, FieldValueCodec.Decode(FieldType.Number, input));
        AssertStatus(DecodeStatus.TypeMismatch, FieldValueCodec.Decode(FieldType.Option, input));
    }

    // ---- Decode: option ---------------------------------------------------------------------------------------

    [Theory]
    [InlineData("0", (short)0)]
    [InlineData("2", (short)2)]
    [InlineData("2.0", (short)2)]
    [InlineData("-0", (short)0)]
    [InlineData("32767", short.MaxValue)]
    [InlineData("-32768", short.MinValue)]
    public void OptionDecodesAnIntegralJsonNumberToShort(string token, short expected) =>
        AssertDecodesTo(expected, FieldValueCodec.Decode(FieldType.Option, Json(token)));

    // The builder marks a field unsupported if its option list needs an index outside smallint, so no published
    // option has such an index. Membership in the published list is the validator's check, not the codec's.
    [Theory]
    [InlineData("32768")]
    [InlineData("-32769")]
    [InlineData("1e300")]
    public void OptionOutsideTheSmallintRangeIsNotAnOption(string token) =>
        AssertStatus(DecodeStatus.NotAnOption, FieldValueCodec.Decode(FieldType.Option, Json(token)));

    // ---- Decode: checkbox -------------------------------------------------------------------------------------

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public void CheckboxDecodesTheJsonLiteralsToBool(string token, bool expected) =>
        AssertDecodesTo(expected, FieldValueCodec.Decode(FieldType.Checkbox, Json(token)));

    // ---- Decode: date -----------------------------------------------------------------------------------------

    [Theory]
    [InlineData("2012-03-04", 2012, 3, 4)]
    [InlineData("1800-01-01", 1800, 1, 1)]
    [InlineData("2000-02-29", 2000, 2, 29)]
    [InlineData("9999-12-31", 9999, 12, 31)]
    public void DateDecodesAnIsoStringToMidnight(string text, int year, int month, int day)
    {
        var date = AssertDecodesTo(
            new DateTime(year, month, day), FieldValueCodec.Decode(FieldType.Date, JsonInput.FromString(text)));

        Assert.Equal(TimeSpan.Zero, date.TimeOfDay);
        Assert.Equal(DateTimeKind.Unspecified, date.Kind);
    }

    [Fact]
    public void MinimumDateIsTheLegacyFloorAndIsItselfAccepted()
    {
        Assert.Equal(new DateTime(1800, 1, 1), FieldValueCodec.MinimumDate);
        Assert.Equal(TimeSpan.Zero, FieldValueCodec.MinimumDate.TimeOfDay);

        AssertDecodesTo(
            FieldValueCodec.MinimumDate,
            FieldValueCodec.Decode(FieldType.Date, JsonInput.FromString("1800-01-01")));
        AssertStatus(
            DecodeStatus.TypeMismatch,
            FieldValueCodec.Decode(FieldType.Date, JsonInput.FromString("1799-12-31")));
    }

    // ---- Field types and their column families ---------------------------------------------------------------

    [Theory]
    [InlineData(FieldType.Text, ColumnFamily.Text)]
    [InlineData(FieldType.LegalValues, ColumnFamily.Text)]
    [InlineData(FieldType.Multiline, ColumnFamily.LongText)]
    [InlineData(FieldType.Number, ColumnFamily.Number)]
    [InlineData(FieldType.Checkbox, ColumnFamily.Boolean)]
    [InlineData(FieldType.Option, ColumnFamily.Int16)]
    [InlineData(FieldType.Date, ColumnFamily.Date)]
    public void EveryDataTypeHasItsColumnFamily(FieldType type, ColumnFamily expected) =>
        Assert.Equal(expected, ColumnFamilies.ForFieldType(type));

    // Callers drop entries for fields without a column before decoding, so a value for one is a programming error.
    [Theory]
    [MemberData(nameof(NonDataTypes))]
    public void TypesWithoutAColumnHaveNoValue(FieldType type)
    {
        Assert.Null(ColumnFamilies.ForFieldType(type));

        var decode = Assert.Throws<ArgumentException>(() => FieldValueCodec.Decode(type, JsonInput.FromString("x")));
        Assert.Equal("type", decode.ParamName);
        var toScalar = Assert.Throws<ArgumentException>(() => FieldValueCodec.ToScalar(type, "x"));
        Assert.Equal("type", toScalar.ParamName);

        Assert.False(FieldValueCodec.TryToScalar(type, "x", out var scalar));
        Assert.Null(scalar);
    }

    [Fact]
    public void UndefinedFieldTypesAreRejected()
    {
        const FieldType undefined = (FieldType)99;

        Assert.Throws<ArgumentOutOfRangeException>(() => ColumnFamilies.ForFieldType(undefined));
        Assert.ThrowsAny<ArgumentException>(() => FieldValueCodec.Decode(undefined, JsonInput.FromString("x")));
        Assert.False(FieldValueCodec.TryToScalar(undefined, "x", out var scalar));
        Assert.Null(scalar);
    }

    // ---- JsonInput and DecodeResult ---------------------------------------------------------------------------

    [Fact]
    public void JsonInputFactoriesRecordTheKindTheValueAndTheRawText()
    {
        Assert.Equal(new JsonInput(JsonInputKind.Null, null, null, "null"), JsonInput.Null);
        Assert.Equal(new JsonInput(JsonInputKind.String, "abc", null, "abc"), JsonInput.FromString("abc"));
        Assert.Equal(
            new JsonInput(JsonInputKind.String, "abc", null, "\"abc\""), JsonInput.FromString("abc", "\"abc\""));
        Assert.Equal(
            new JsonInput(JsonInputKind.Number, null, 98.25, "98.250"), JsonInput.FromNumber(98.25, "98.250"));
        Assert.Equal(new JsonInput(JsonInputKind.True, null, null, "true"), JsonInput.FromBoolean(true));
        Assert.Equal(new JsonInput(JsonInputKind.False, null, null, "false"), JsonInput.FromBoolean(false));
        Assert.Equal(new JsonInput(JsonInputKind.Object, null, null, "{}"), JsonInput.Object("{}"));
        Assert.Equal(new JsonInput(JsonInputKind.Array, null, null, "[1]"), JsonInput.Array("[1]"));

        Assert.Throws<ArgumentNullException>(() => JsonInput.FromString(null!));
        Assert.Throws<ArgumentNullException>(() => JsonInput.FromNumber(1, null!));
        Assert.Throws<ArgumentNullException>(() => JsonInput.Object(null!));
        Assert.Throws<ArgumentNullException>(() => JsonInput.Array(null!));
    }

    // A token that does not convert to a finite double keeps its raw text, for the None-pattern length limit, but
    // carries no number, so it can never pass as finite.
    [Theory]
    [InlineData(null, "1e400")]
    [InlineData(double.PositiveInfinity, "1e400")]
    [InlineData(double.NegativeInfinity, "-1e400")]
    [InlineData(double.NaN, "NaN")]
    public void FromNumberStoresANonFiniteConversionAsNoNumber(double? converted, string rawText)
    {
        var input = JsonInput.FromNumber(converted, rawText);

        Assert.Equal(JsonInputKind.Number, input.Kind);
        Assert.Null(input.Number);
        Assert.Equal(rawText, input.RawText);
        AssertStatus(DecodeStatus.TypeMismatch, FieldValueCodec.Decode(FieldType.Number, input));
    }

    [Fact]
    public void DecodeResultCarriesAValueExactlyWhenItsStatusIsValue()
    {
        var value = DecodeResult.Of((short)3);
        AssertDecodesTo((short)3, value);
        Assert.Equal(value, DecodeResult.Of((short)3));

        AssertStatus(DecodeStatus.Empty, DecodeResult.Empty);
        AssertStatus(DecodeStatus.TypeMismatch, DecodeResult.TypeMismatch);
        AssertStatus(DecodeStatus.NotAnOption, DecodeResult.NotAnOption);

        var defaultResult = default(DecodeResult);
        var newResult = new DecodeResult();
        AssertStatus(DecodeStatus.Empty, defaultResult);
        AssertStatus(DecodeStatus.Empty, newResult);
        Assert.Equal(DecodeResult.Empty, defaultResult);
        Assert.Equal(DecodeResult.Empty, newResult);
        Assert.DoesNotContain(
            typeof(DecodeResult).GetConstructors(), constructor => constructor.GetParameters().Length > 0);

        Assert.Throws<ArgumentNullException>(() => DecodeResult.Of(null!));
        // An int is no column family's CLR type; option indexes are short.
        Assert.Throws<ArgumentException>(() => DecodeResult.Of(3));
    }

    // ---- Decode to scalar: JSON values projected from the decoded CLR value ------------------------------------

    public static TheoryData<FieldType, string, DecodeStatus, object?, object?> DecodedValuesAndTheirScalars => new()
    {
        { FieldType.Text, "\" padded \"", DecodeStatus.Value, " padded ", " padded " },
        { FieldType.Text, "null", DecodeStatus.Empty, null, null },
        { FieldType.Text, "\"\"", DecodeStatus.Empty, null, null },
        { FieldType.Multiline, "\"paragraph\"", DecodeStatus.Value, "paragraph", "paragraph" },
        { FieldType.Multiline, "null", DecodeStatus.Empty, null, null },
        { FieldType.Multiline, "\"\"", DecodeStatus.Empty, null, null },
        { FieldType.LegalValues, "\"Yes\"", DecodeStatus.Value, "Yes", "Yes" },
        { FieldType.LegalValues, "null", DecodeStatus.Empty, null, null },
        { FieldType.LegalValues, "\"\"", DecodeStatus.Empty, null, null },
        { FieldType.Number, "98.25", DecodeStatus.Value, 98.25, 98.25 },
        { FieldType.Number, "null", DecodeStatus.Empty, null, null },
        { FieldType.Number, "\"\"", DecodeStatus.TypeMismatch, null, null },
        { FieldType.Date, "\"2000-02-29\"", DecodeStatus.Value, new DateTime(2000, 2, 29), "2000-02-29" },
        { FieldType.Date, "null", DecodeStatus.Empty, null, null },
        { FieldType.Date, "\"\"", DecodeStatus.Empty, null, null },
        { FieldType.Checkbox, "false", DecodeStatus.Value, false, false },
        { FieldType.Checkbox, "null", DecodeStatus.Empty, null, null },
        { FieldType.Checkbox, "\"\"", DecodeStatus.TypeMismatch, null, null },
        { FieldType.Option, "2", DecodeStatus.Value, (short)2, 2 },
        { FieldType.Option, "null", DecodeStatus.Empty, null, null },
        { FieldType.Option, "\"\"", DecodeStatus.TypeMismatch, null, null },
    };

    [Theory]
    [MemberData(nameof(DecodedValuesAndTheirScalars))]
    public void DecodedJsonValuesRoundTripToScalars(
        FieldType type, string token, DecodeStatus expectedStatus, object? expectedDecoded, object? expectedScalar)
    {
        var decoded = FieldValueCodec.Decode(type, Json(token));
        if (expectedStatus == DecodeStatus.Value)
        {
            Assert.NotNull(expectedDecoded);
            AssertDecodesTo(expectedDecoded, decoded);
        }
        else
        {
            AssertStatus(expectedStatus, decoded);
        }

        if (expectedStatus == DecodeStatus.TypeMismatch)
        {
            return;
        }

        var scalar = FieldValueCodec.ToScalar(type, decoded.Value);
        if (expectedScalar is null)
        {
            Assert.Null(scalar);
        }
        else
        {
            Assert.IsType(expectedScalar.GetType(), scalar);
            Assert.Equal(expectedScalar, scalar);
        }
    }

    // ---- ToScalar: stored values read back as DTO scalars ------------------------------------------------------

    [Theory]
    [InlineData(FieldType.Text)]
    [InlineData(FieldType.Multiline)]
    [InlineData(FieldType.LegalValues)]
    public void EmptyTextIsNullForStoredAndAssignedValues(FieldType type)
    {
        Assert.Null(FieldValueCodec.ToScalar(type, string.Empty));

        Assert.True(FieldValueCodec.TryToScalar(type, string.Empty, out var scalar));
        Assert.Null(scalar);
    }

    // Reads only re-type the stored value: numbers widen to double, dates drop their time of day and option
    // indexes become int.
    public static TheoryData<FieldType, object, object> StoredValuesAndTheirScalars => new()
    {
        { FieldType.Text, "x", "x" },
        { FieldType.Text, " padded ", " padded " },
        { FieldType.Text, " ", " " },
        { FieldType.Multiline, "line one\r\nline two", "line one\r\nline two" },
        { FieldType.Multiline, " ", " " },
        { FieldType.LegalValues, "Yes", "Yes" },
        { FieldType.LegalValues, " ", " " },
        { FieldType.Number, 98.25, 98.25 },
        { FieldType.Number, 1.5f, 1.5 },
        { FieldType.Number, 2.5m, 2.5 },
        { FieldType.Number, 7, 7.0 },
        { FieldType.Number, 9007199254740992L, 9007199254740992.0 },
        { FieldType.Checkbox, true, true },
        { FieldType.Checkbox, false, false },
        { FieldType.Date, new DateTime(2012, 3, 4), "2012-03-04" },
        { FieldType.Date, new DateTime(2012, 3, 4, 13, 5, 7), "2012-03-04" },
        { FieldType.Option, (short)2, 2 },
        { FieldType.Option, (byte)3, 3 },
        { FieldType.Option, 4, 4 },
        { FieldType.Option, 5L, 5 },
    };

    [Theory]
    [MemberData(nameof(StoredValuesAndTheirScalars))]
    public void ToScalarRetypesAStoredValue(FieldType type, object stored, object expected)
    {
        var scalar = FieldValueCodec.ToScalar(type, stored);

        Assert.NotNull(scalar);
        Assert.IsType(expected.GetType(), scalar);
        Assert.Equal(expected, scalar);
    }

    public static TheoryData<FieldType, object> StoredValuesOfTheWrongClrType => new()
    {
        { FieldType.Text, 5 },
        { FieldType.Multiline, true },
        { FieldType.LegalValues, 2.5 },
        { FieldType.Number, "98.25" },
        { FieldType.Number, true },
        { FieldType.Number, double.NaN },
        { FieldType.Number, double.PositiveInfinity },
        { FieldType.Checkbox, 1 },
        { FieldType.Checkbox, "true" },
        { FieldType.Date, "2012-03-04" },
        { FieldType.Date, 20120304 },
        { FieldType.Option, 2.0 },
        { FieldType.Option, "2" },
        { FieldType.Option, long.MaxValue },
    };

    [Theory]
    [MemberData(nameof(StoredValuesOfTheWrongClrType))]
    public void ToScalarRejectsAStoredValueOfTheWrongClrType(FieldType type, object stored) =>
        Assert.Throws<InvalidOperationException>(() => FieldValueCodec.ToScalar(type, stored));

    // Values never reach a log or a problem body, so the failure names the field type and CLR type only.
    [Fact]
    public void ToScalarFailuresNameTypesButNeverTheValue()
    {
        const string sentinel = "fv-3f9c1d2e-value";
        var text = Assert.Throws<InvalidOperationException>(() => FieldValueCodec.ToScalar(FieldType.Number, sentinel));
        Assert.DoesNotContain(sentinel, text.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(FieldType.Number), text.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(String), text.Message, StringComparison.Ordinal);

        const long index = 98765432109876L;
        var option = Assert.Throws<InvalidOperationException>(() => FieldValueCodec.ToScalar(FieldType.Option, index));
        Assert.DoesNotContain(index.ToString(CultureInfo.InvariantCulture), option.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(Int64), option.Message, StringComparison.Ordinal);
    }

    // ---- TryToScalar: values the check-code interpreter assigns ------------------------------------------------

    public static TheoryData<FieldType, object, object> AssignedValuesThatFit => new()
    {
        { FieldType.Text, "x", "x" },
        { FieldType.Text, " ", " " },
        { FieldType.LegalValues, "Yes", "Yes" },
        { FieldType.LegalValues, " ", " " },
        { FieldType.Multiline, " padded ", " padded " },
        { FieldType.Multiline, " ", " " },
        { FieldType.Number, 98.25, 98.25 },
        { FieldType.Number, 3, 3.0 },
        { FieldType.Number, 2.5m, 2.5 },
        { FieldType.Checkbox, true, true },
        { FieldType.Checkbox, false, false },
        { FieldType.Date, new DateTime(2012, 3, 4), "2012-03-04" },
        { FieldType.Date, new DateTime(2012, 3, 4, 13, 5, 7), "2012-03-04" },
        { FieldType.Date, new DateTime(1800, 1, 1), "1800-01-01" },
        { FieldType.Date, "2012-03-04", "2012-03-04" },
        { FieldType.Option, (short)2, 2 },
        { FieldType.Option, 2.0, 2 },
        { FieldType.Option, 3m, 3 },
        { FieldType.Option, 32767, 32767 },
        { FieldType.Option, -32768L, -32768 },
    };

    [Theory]
    [MemberData(nameof(AssignedValuesThatFit))]
    public void TryToScalarConvertsAnAssignedValueThatFits(FieldType type, object assigned, object expected)
    {
        Assert.True(FieldValueCodec.TryToScalar(type, assigned, out var scalar));

        Assert.NotNull(scalar);
        Assert.IsType(expected.GetType(), scalar);
        Assert.Equal(expected, scalar);
    }

    // An assignment the field cannot hold is dropped by the caller with an error diagnostic. Strings are never
    // re-parsed as numbers or booleans, and a date before 1800-01-01 would fail Decode when it is saved.
    public static TheoryData<FieldType, object> AssignedValuesThatDoNotFit => new()
    {
        { FieldType.Text, 5 },
        { FieldType.Multiline, false },
        { FieldType.LegalValues, 2.5 },
        { FieldType.Number, "abc" },
        { FieldType.Number, "5" },
        { FieldType.Number, true },
        { FieldType.Number, double.NaN },
        { FieldType.Number, double.NegativeInfinity },
        { FieldType.Checkbox, "abc" },
        { FieldType.Checkbox, "true" },
        { FieldType.Checkbox, 1 },
        { FieldType.Date, new DateTime(1799, 12, 31) },
        { FieldType.Date, "1799-12-31" },
        { FieldType.Date, "2012-02-30" },
        { FieldType.Date, "03-04-2012" },
        { FieldType.Date, "abc" },
        { FieldType.Date, 20120304 },
        { FieldType.Option, 1.5 },
        { FieldType.Option, 2.5m },
        { FieldType.Option, 32768 },
        { FieldType.Option, -32769 },
        { FieldType.Option, double.PositiveInfinity },
        { FieldType.Option, "1" },
        { FieldType.Option, true },
    };

    [Theory]
    [MemberData(nameof(AssignedValuesThatDoNotFit))]
    public void TryToScalarRefusesAnAssignedValueThatDoesNotFit(FieldType type, object assigned)
    {
        Assert.False(FieldValueCodec.TryToScalar(type, assigned, out var scalar));
        Assert.Null(scalar);
    }

    // ---- Numeric CLR conversion ------------------------------------------------------------------------------

    public static TheoryData<object, double> NumericValuesAndTheirDoubles => new()
    {
        { 98.25, 98.25 },
        { 1.5f, 1.5 },
        { 2.5m, 2.5 },
        { (byte)3, 3.0 },
        { (sbyte)-4, -4.0 },
        { (short)-5, -5.0 },
        { (ushort)6, 6.0 },
        { -7, -7.0 },
        { 8U, 8.0 },
        { -9L, -9.0 },
        { 10UL, 10.0 },
    };

    [Theory]
    [MemberData(nameof(NumericValuesAndTheirDoubles))]
    public void TryWidenToDoubleConvertsNumericClrValues(object value, double expected)
    {
        Assert.True(FieldValueCodec.TryWidenToDouble(value, out var number));
        Assert.Equal(expected, number);
    }

    public static TheoryData<object?> NonNumericValues => new()
    {
        null,
        true,
        'c',
        "5",
        "98.25",
        new DateTime(2012, 3, 4),
    };

    [Theory]
    [MemberData(nameof(NonNumericValues))]
    public void TryWidenToDoubleRefusesNonNumericClrValues(object? value)
    {
        Assert.False(FieldValueCodec.TryWidenToDouble(value, out var number));
        Assert.Equal(0.0, number);
    }

    // ---- ISO dates --------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("2012-03-04", 2012, 3, 4)]
    [InlineData("2000-02-29", 2000, 2, 29)]
    [InlineData("1800-01-01", 1800, 1, 1)]
    [InlineData("0001-01-01", 1, 1, 1)]
    [InlineData("9999-12-31", 9999, 12, 31)]
    public void IsoDatesRoundTrip(string text, int year, int month, int day)
    {
        Assert.True(FieldValueCodec.TryParseIsoDate(text, out var date));

        Assert.Equal(new DateTime(year, month, day), date);
        Assert.Equal(TimeSpan.Zero, date.TimeOfDay);
        Assert.Equal(DateTimeKind.Unspecified, date.Kind);
        Assert.Equal(text, FieldValueCodec.FormatIsoDate(date));
    }

    // Exactly YYYY-MM-DD with ASCII digits: no padding, no time, no trailing newline, no other digit script.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("2012-02-30")]
    [InlineData("2021-02-29")]
    [InlineData("2012-13-01")]
    [InlineData("0000-01-01")]
    [InlineData("2012-3-4")]
    [InlineData("12-03-2012")]
    [InlineData("2012/03/04")]
    [InlineData(" 2012-03-04")]
    [InlineData("2012-03-04 ")]
    [InlineData("2012-03-04\n")]
    [InlineData("2012-03-04T00:00:00")]
    [InlineData("\u0662\u0660\u0661\u0662-03-04")]
    [InlineData("\uFF12\uFF10\uFF11\uFF12-03-04")]
    public void TryParseIsoDateRejectsAnythingButARealIsoDate(string? text)
    {
        Assert.False(FieldValueCodec.TryParseIsoDate(text, out var date));
        Assert.Equal(DateTime.MinValue, date);
    }

    [Fact]
    public void FormatIsoDateWritesTheDatePartOnly()
    {
        Assert.Equal("1800-01-01", FieldValueCodec.FormatIsoDate(new DateTime(1800, 1, 1)));
        Assert.Equal("0001-01-01", FieldValueCodec.FormatIsoDate(DateTime.MinValue));
        Assert.Equal("2012-03-04", FieldValueCodec.FormatIsoDate(new DateTime(2012, 3, 4, 23, 59, 59)));
    }

    // The API process may run under any culture: a comma decimal separator (de-DE), a Buddhist calendar (th-TH)
    // or a Hijri calendar (ar-SA) must change neither the canonical decimal nor an ISO date.
    [Theory]
    [InlineData("de-DE")]
    [InlineData("th-TH")]
    [InlineData("ar-SA")]
    public void ConversionsIgnoreTheCurrentCulture(string cultureName)
    {
        var original = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultureName);
        try
        {
            Assert.Equal("98.25", FieldValueCodec.CanonicalDecimal(-98.25));
            Assert.Equal("0.00000015", FieldValueCodec.CanonicalDecimal(1.5e-7));
            Assert.Equal("2012-03-04", FieldValueCodec.FormatIsoDate(new DateTime(2012, 3, 4)));
            Assert.Equal("2012-03-04", FieldValueCodec.ToScalar(FieldType.Date, new DateTime(2012, 3, 4)));
            AssertDecodesTo(
                new DateTime(2012, 3, 4), FieldValueCodec.Decode(FieldType.Date, JsonInput.FromString("2012-03-04")));
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    // ---- Canonical decimal ------------------------------------------------------------------------------------

    // BEGIN canonical-decimal vectors (mirrored in web/src/validation/validateField.test.ts)
    public static TheoryData<string, string> CanonicalDecimalVectors => new()
    {
        { "1e2", "100" },
        { "98.250", "98.25" },
        { "2.5e-3", "0.0025" },
        { "-12.5", "12.5" },
        { "0", "0" },
        { "-0", "0" },
        { "0.5", "0.5" },
        { ".5", "0.5" },
        { "+7", "7" },
        { "120", "120" },
        { "1e21", "1000000000000000000000" },
        { "1.5e-7", "0.00000015" },
        { "0.30000000000000004", "0.30000000000000004" },
        { "123.456e1", "1234.56" },
    };
    // END canonical-decimal vectors

    [Theory]
    [MemberData(nameof(CanonicalDecimalVectors))]
    public void CanonicalDecimalMatchesTheSharedVectors(string input, string expected)
    {
        Assert.Matches(NumberDraft, input);
        var value = double.Parse(input, NumberStyles.Float, CultureInfo.InvariantCulture);

        Assert.Equal(expected, FieldValueCodec.CanonicalDecimal(value));
    }

    // The exponent is expanded and the sign dropped, and the shortest round-trip digits read back as the same
    // magnitude.
    [Fact]
    public void CanonicalDecimalIsPlainUnsignedAndRoundTripsForEverySharedVector()
    {
        foreach (var row in CanonicalDecimalVectors)
        {
            var input = Assert.IsType<string>(row[0]);
            var value = double.Parse(input, NumberStyles.Float, CultureInfo.InvariantCulture);

            var canonical = FieldValueCodec.CanonicalDecimal(value);

            Assert.True(
                canonical.IndexOfAny(['E', 'e', '+', '-']) < 0,
                $"The canonical decimal of {input} is '{canonical}', which is signed or in exponent notation.");
            Assert.Equal(
                Math.Abs(value), double.Parse(canonical, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture));
        }
    }

    // The examples the codec documents beyond the shared list. .NET writes 1E+15, 1E-07 and 1E-06 for some of
    // them, while the browser switches notation at other magnitudes; the expansion makes both agree.
    [Theory]
    [InlineData("123.45", "123.45")]
    [InlineData("-7.5", "7.5")]
    [InlineData("0.1", "0.1")]
    [InlineData("1e15", "1000000000000000")]
    [InlineData("1e16", "10000000000000000")]
    [InlineData("0.00001", "0.00001")]
    [InlineData("1e-6", "0.000001")]
    [InlineData("1e-7", "0.0000001")]
    public void CanonicalDecimalMatchesTheDocumentedExamples(string input, string expected) =>
        Assert.Equal(
            expected,
            FieldValueCodec.CanonicalDecimal(double.Parse(input, NumberStyles.Float, CultureInfo.InvariantCulture)));

    [Fact]
    public void CanonicalDecimalExpandsTheExtremesOfTheDoubleRange()
    {
        var smallest = "0." + new string('0', 323) + "5";
        var largest = "17976931348623157" + new string('0', 292);

        Assert.Equal(smallest, FieldValueCodec.CanonicalDecimal(double.Epsilon));
        Assert.Equal(326, smallest.Length);
        Assert.Equal(largest, FieldValueCodec.CanonicalDecimal(double.MaxValue));
        Assert.Equal(largest, FieldValueCodec.CanonicalDecimal(double.MinValue));
        Assert.Equal(309, largest.Length);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void CanonicalDecimalRejectsNonFiniteNumbers(double value) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => FieldValueCodec.CanonicalDecimal(value));

    // ---- Helpers ----------------------------------------------------------------------------------------------

    // Reduces raw JSON token text to a JsonInput as the API reduces a JsonElement: the three literals, a quoted
    // string (the test tokens hold no escapes), an object, an array, or a number whose conversion may not be
    // finite.
    private static JsonInput Json(string raw) => raw switch
    {
        "null" => JsonInput.Null,
        "true" => JsonInput.FromBoolean(true),
        "false" => JsonInput.FromBoolean(false),
        _ when raw.StartsWith('"') => JsonInput.FromString(raw[1..^1], raw),
        _ when raw.StartsWith('{') => JsonInput.Object(raw),
        _ when raw.StartsWith('[') => JsonInput.Array(raw),
        _ => JsonInput.FromNumber(
            double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : null,
            raw),
    };

    private static T AssertDecodesTo<T>(T expected, DecodeResult result) where T : notnull
    {
        Assert.Equal(DecodeStatus.Value, result.Status);
        Assert.True(result.HasValue);
        Assert.IsType(expected.GetType(), result.Value);
        var value = (T)result.Value;
        Assert.Equal(expected, value);
        return value;
    }

    private static void AssertStatus(DecodeStatus expected, DecodeResult result)
    {
        Assert.Equal(expected, result.Status);
        Assert.False(result.HasValue);
        Assert.Null(result.Value);
    }
}
