using System.Globalization;
using EpiInfo.Domain.Contracts;
using EpiInfo.Domain.Metadata;
using EpiInfo.Domain.Search;
using EpiInfo.Domain.Validation;
using Xunit;
using Xunit.Sdk;

namespace EpiInfo.Domain.Tests.Search;

/// <summary>
/// Pins the shared search-criterion rules: how <see cref="SearchCriterionParser"/> turns one raw criterion value into
/// an operator and a typed operand per field type, how <see cref="LikePatterns"/> builds the records list's escaped
/// contains pattern within SQL Server's LIKE limit, and how <see cref="SearchCriteriaValidator"/> orders and keys its
/// 400 outcomes. The API's validator and the store both parse through these rules, so these cases decide what every
/// search means on either side.
/// </summary>
/// <remarks>
/// Every case runs over values built here and a synthetic form definition; nothing reads metadata, seeded data or a
/// database.
/// </remarks>
public sealed class SearchCriterionParserTests
{
    private static readonly FormIndex Index = BuildIndex();

    [Theory]
    [InlineData(FieldType.Text, null)]
    [InlineData(FieldType.Text, "")]
    [InlineData(FieldType.LegalValues, null)]
    [InlineData(FieldType.LegalValues, "")]
    public void EmptyTextOrLegalValueMatchesNull(FieldType type, string? value)
    {
        var criterion = Ok(type, value);

        Assert.Equal(SearchOperator.IsNull, criterion.Operator);
        Assert.Null(criterion.Operand);
    }

    // *, % and ? make a LIKE match: * becomes %, every ' is removed and ? passes through unchanged.
    [Theory]
    [InlineData(FieldType.Text, "Sm*th's", "Sm%ths")]
    [InlineData(FieldType.Text, "Sm?th", "Sm?th")]
    [InlineData(FieldType.Text, "Sm%", "Sm%")]
    [InlineData(FieldType.Text, "*a*", "%a%")]
    [InlineData(FieldType.Text, "O'Br*", "OBr%")]
    [InlineData(FieldType.LegalValues, "Sm*th's", "Sm%ths")]
    [InlineData(FieldType.LegalValues, "Sm?th", "Sm?th")]
    [InlineData(FieldType.LegalValues, "Sm%", "Sm%")]
    [InlineData(FieldType.LegalValues, "*a*", "%a%")]
    public void WildcardTextOrLegalValueIsALikePattern(FieldType type, string value, string pattern)
    {
        var criterion = Ok(type, value);

        Assert.Equal(SearchOperator.Like, criterion.Operator);
        Assert.Equal(pattern, Assert.IsType<string>(criterion.Operand));
    }

    public static TheoryData<FieldType, string> WildcardValuesContainingNul => new()
    {
        { FieldType.Text, "Sm*\0" },
        { FieldType.LegalValues, "\0%" },
        { FieldType.LegalValues, "a?\0" },
        { FieldType.Text, "*\0" + new string('a', 3998) },
    };

    [Theory]
    [MemberData(nameof(WildcardValuesContainingNul))]
    public void LikePatternContainingNulIsRejected(FieldType type, string value) =>
        Assert.Equal(ValidationMessages.CriteriaUnsupportedCharacter, Fail(type, value));

    [Theory]
    [InlineData(FieldType.Text)]
    [InlineData(FieldType.LegalValues)]
    public void LikePatternLengthTakesPrecedenceOverNul(FieldType type) =>
        Assert.Equal(ValidationMessages.CriteriaTooLong, Fail(type, new string('a', 3999) + "*\0"));

    // Without %, * or ? the trimmed value is an exact equality operand: a quote is removed only from a LIKE
    // pattern, and _ and [ alone make no wildcard search.
    [Theory]
    [InlineData(FieldType.Text, "Smith")]
    [InlineData(FieldType.Text, "O'Brien")]
    [InlineData(FieldType.Text, "Sm_th")]
    [InlineData(FieldType.Text, "[A]")]
    [InlineData(FieldType.Text, "a\0b")]
    [InlineData(FieldType.LegalValues, "Smith")]
    [InlineData(FieldType.LegalValues, "O'Brien")]
    [InlineData(FieldType.LegalValues, "Sm_th")]
    [InlineData(FieldType.LegalValues, "a\0b")]
    public void OtherTextOrLegalValueIsAnEqualityWithTheValueUnchanged(FieldType type, string value)
    {
        var criterion = Ok(type, value);

        Assert.Equal(SearchOperator.Equal, criterion.Operator);
        Assert.Equal(value, Assert.IsType<string>(criterion.Operand));
    }

    // Phone fields map to text, and legacy's comparison operators on phone numbers are not reproduced, so an
    // operator prefix stays part of the text that is compared.
    [Theory]
    [InlineData(">=555")]
    [InlineData("<>555-123-4567")]
    [InlineData("<=555")]
    [InlineData(">555")]
    [InlineData("<555")]
    public void PhoneValuesAreComparedByEqualityWithTheOperatorKeptAsText(string value)
    {
        var criterion = Ok(FieldType.Text, value);

        Assert.Equal(SearchOperator.Equal, criterion.Operator);
        Assert.Equal(value, Assert.IsType<string>(criterion.Operand));
    }

    // Legacy split a find value on " or " into an OR group; here one value is one operand.
    [Theory]
    [InlineData(FieldType.Text, "Smith or Jones")]
    [InlineData(FieldType.Text, "Smith OR Jones")]
    [InlineData(FieldType.LegalValues, "M or F")]
    public void OrInsideOneValueIsASingleEqualityOperand(FieldType type, string value)
    {
        var criterion = Ok(type, value);

        Assert.Equal(SearchOperator.Equal, criterion.Operator);
        Assert.Equal(value, Assert.IsType<string>(criterion.Operand));
    }

    [Theory]
    [InlineData(FieldType.Text)]
    [InlineData(FieldType.LegalValues)]
    public void LikePatternOfExactlyTheLimitIsKeptWhole(FieldType type)
    {
        var criterion = Ok(type, "*" + new string('a', 3999));

        Assert.Equal(SearchOperator.Like, criterion.Operator);
        var pattern = Assert.IsType<string>(criterion.Operand);
        Assert.Equal(4000, pattern.Length);
        Assert.Equal("%" + new string('a', 3999), pattern);
    }

    // The limit applies to the pattern as bound, after the quotes are removed, not to the raw value.
    [Fact]
    public void LikePatternLengthIsMeasuredAfterQuotesAreRemoved()
    {
        var criterion = Ok(FieldType.Text, "*" + new string('a', 3999) + "'");

        Assert.Equal(SearchOperator.Like, criterion.Operator);
        Assert.Equal(4000, Assert.IsType<string>(criterion.Operand).Length);
    }

    [Theory]
    [InlineData(FieldType.Text)]
    [InlineData(FieldType.LegalValues)]
    public void LikePatternOverTheLimitIsRejectedNeverShortened(FieldType type) =>
        Assert.Equal(ValidationMessages.CriteriaTooLong, Fail(type, "*" + new string('a', 4000)));

    // Equality operands are bound with size -1, so no LIKE limit or column width shortens them.
    [Fact]
    public void LongEqualityValueIsNeitherLimitedNorShortened()
    {
        var value = new string('a', 5000);
        var criterion = Ok(FieldType.Text, value);

        Assert.Equal(SearchOperator.Equal, criterion.Operator);
        Assert.Equal(value, Assert.IsType<string>(criterion.Operand));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void EmptyMultilineValueMatchesNull(string? value)
    {
        var criterion = Ok(FieldType.Multiline, value);

        Assert.Equal(SearchOperator.IsNull, criterion.Operator);
        Assert.Null(criterion.Operand);
    }

    // A multiline value is always a 255-character prefix equality: wildcards and quotes are ordinary text.
    [Theory]
    [InlineData("abc")]
    [InlineData("a*b")]
    [InlineData("50%?")]
    [InlineData("O'Brien")]
    [InlineData(">=5")]
    [InlineData("a*\0b")]
    public void MultilineValueIsAPrefixEqualityWithTheValueUnchanged(string value)
    {
        var criterion = Ok(FieldType.Multiline, value);

        Assert.Equal(SearchOperator.Prefix255Equal, criterion.Operator);
        Assert.Equal(value, Assert.IsType<string>(criterion.Operand));
    }

    // SQL compares the first 255 characters; the operand itself is never cut.
    [Fact]
    public void LongMultilineValueKeepsEveryCharacter()
    {
        var value = new string('m', 300);
        var criterion = Ok(FieldType.Multiline, value);

        Assert.Equal(SearchOperator.Prefix255Equal, criterion.Operator);
        Assert.Equal(300, Assert.IsType<string>(criterion.Operand).Length);
        Assert.Equal(value, criterion.Operand);
    }

    // The two-character operators are recognised before > and <, in legacy ParseComparisonType's order, so "<=5"
    // is never "<" with the operand "=5" and "<>" is never "<" with ">2.5".
    [Theory]
    [InlineData("<=5", SearchOperator.LessOrEqual, 5.0)]
    [InlineData(">=5", SearchOperator.GreaterOrEqual, 5.0)]
    [InlineData("<>2.5", SearchOperator.NotEqual, 2.5)]
    [InlineData(">5", SearchOperator.Greater, 5.0)]
    [InlineData("<5", SearchOperator.Less, 5.0)]
    [InlineData("5", SearchOperator.Equal, 5.0)]
    [InlineData("-3", SearchOperator.Equal, -3.0)]
    [InlineData("<-3", SearchOperator.Less, -3.0)]
    [InlineData("1e2", SearchOperator.Equal, 100.0)]
    [InlineData(">=98.25", SearchOperator.GreaterOrEqual, 98.25)]
    public void NumberOperatorAndOperandAreParsed(string value, SearchOperator expectedOperator, double operand)
    {
        var criterion = Ok(FieldType.Number, value);

        Assert.Equal(expectedOperator, criterion.Operator);
        Assert.Equal(operand, Assert.IsType<double>(criterion.Operand));
    }

    [Fact]
    public void NumberOperandIsParsedWithTheInvariantCultureWhateverTheCurrentCulture()
    {
        var culture = CultureInfo.CurrentCulture;
        var uiCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("de-DE");

            var criterion = Ok(FieldType.Number, "<>2.5");

            Assert.Equal(SearchOperator.NotEqual, criterion.Operator);
            Assert.Equal(2.5, Assert.IsType<double>(criterion.Operand));
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = uiCulture;
        }
    }

    // An empty number criterion is invalid, an operator needs an operand, a bare = is no operator, a non-finite
    // value is no number, and " or " never makes two operands.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData(">=")]
    [InlineData("<")]
    [InlineData("=5")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    [InlineData("1e400")]
    [InlineData("1 or 2")]
    public void UnparsableNumberOperandIsRejected(string? value) =>
        Assert.Equal(ValidationMessages.CriteriaNumber, Fail(FieldType.Number, value));

    // The option column is smallint, so the operand is a short across the whole Int16 range.
    [Theory]
    [InlineData(">=2", SearchOperator.GreaterOrEqual, 2)]
    [InlineData("<=2", SearchOperator.LessOrEqual, 2)]
    [InlineData("<>1", SearchOperator.NotEqual, 1)]
    [InlineData(">0", SearchOperator.Greater, 0)]
    [InlineData("<3", SearchOperator.Less, 3)]
    [InlineData("1", SearchOperator.Equal, 1)]
    [InlineData("-32768", SearchOperator.Equal, -32768)]
    [InlineData("32767", SearchOperator.Equal, 32767)]
    public void OptionOperatorAndOperandAreParsed(string value, SearchOperator expectedOperator, int operand)
    {
        var criterion = Ok(FieldType.Option, value);

        Assert.Equal(expectedOperator, criterion.Operator);
        Assert.Equal((short)operand, Assert.IsType<short>(criterion.Operand));
    }

    [Theory]
    [InlineData("32768")]
    [InlineData("-32769")]
    [InlineData(">=32768")]
    [InlineData("1.5")]
    [InlineData("abc")]
    [InlineData(">=")]
    [InlineData("=1")]
    [InlineData(null)]
    [InlineData("")]
    public void OptionOperandOutsideTheSmallintRangeOrNotWholeIsRejected(string? value) =>
        Assert.Equal(ValidationMessages.CriteriaWholeNumber, Fail(FieldType.Option, value));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void EmptyDateValueMatchesNull(string? value)
    {
        var criterion = Ok(FieldType.Date, value);

        Assert.Equal(SearchOperator.IsNull, criterion.Operator);
        Assert.Null(criterion.Operand);
    }

    // The operand is a midnight DateTime bound as datetime2, so dates before 1753 and back to 0001-01-01 compare.
    [Theory]
    [InlineData(">=2012-01-01", SearchOperator.GreaterOrEqual, 2012, 1, 1)]
    [InlineData("2012-03-04", SearchOperator.Equal, 2012, 3, 4)]
    [InlineData("<>2012-03-04", SearchOperator.NotEqual, 2012, 3, 4)]
    [InlineData("<=2012-12-31", SearchOperator.LessOrEqual, 2012, 12, 31)]
    [InlineData(">2012-02-29", SearchOperator.Greater, 2012, 2, 29)]
    [InlineData("0001-01-01", SearchOperator.Equal, 1, 1, 1)]
    [InlineData("<1700-01-01", SearchOperator.Less, 1700, 1, 1)]
    [InlineData("9999-12-31", SearchOperator.Equal, 9999, 12, 31)]
    public void DateOperatorAndOperandAreParsed(
        string value, SearchOperator expectedOperator, int year, int month, int day)
    {
        var criterion = Ok(FieldType.Date, value);

        Assert.Equal(expectedOperator, criterion.Operator);
        var date = Assert.IsType<DateTime>(criterion.Operand);
        Assert.Equal(new DateTime(year, month, day), date);
        Assert.Equal(TimeSpan.Zero, date.TimeOfDay);
    }

    // Only exactly YYYY-MM-DD naming a real date is an operand: no field pattern, time or space after the operator.
    [Theory]
    [InlineData("01-15-2012")]
    [InlineData("2012-02-30")]
    [InlineData("2013-02-29")]
    [InlineData("0000-01-01")]
    [InlineData("2012-1-5")]
    [InlineData("2012/01/01")]
    [InlineData("2012-01-01T00:00:00")]
    [InlineData(">= 2012-01-01")]
    [InlineData("=2012-01-01")]
    [InlineData("abc")]
    [InlineData(">=")]
    public void DateOperandThatIsNotARealIsoDateIsRejected(string value) =>
        Assert.Equal(ValidationMessages.CriteriaDate, Fail(FieldType.Date, value));

    [Theory]
    [InlineData("true", true)]
    [InlineData("TRUE", true)]
    [InlineData("False", false)]
    [InlineData("false", false)]
    public void CheckboxValueIsTrueOrFalseIgnoringCase(string value, bool operand)
    {
        var criterion = Ok(FieldType.Checkbox, value);

        Assert.Equal(SearchOperator.Equal, criterion.Operator);
        Assert.Equal(operand, Assert.IsType<bool>(criterion.Operand));
    }

    // An empty checkbox criterion is invalid, and the trimmed value must be a boolean word without an operator.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("yes")]
    [InlineData("1")]
    [InlineData(">=true")]
    public void CheckboxValueOtherThanTrueOrFalseIsRejected(string? value) =>
        Assert.Equal(ValidationMessages.CriteriaBoolean, Fail(FieldType.Checkbox, value));

    public static TheoryData<FieldType, string, SearchOperator, object> PaddedValues => new()
    {
        { FieldType.Text, " Example ", SearchOperator.Equal, "Example" },
        { FieldType.Text, " Exam* ", SearchOperator.Like, "Exam%" },
        { FieldType.LegalValues, "\u00A0North  East\u2003", SearchOperator.Equal, "North  East" },
        { FieldType.Multiline, "  abc  ", SearchOperator.Prefix255Equal, "abc" },
        { FieldType.Number, " >=100 ", SearchOperator.GreaterOrEqual, 100.0 },
        { FieldType.Option, " <>1 ", SearchOperator.NotEqual, (short)1 },
        { FieldType.Date, " >=2012-01-01 ", SearchOperator.GreaterOrEqual, new DateTime(2012, 1, 1) },
        { FieldType.Checkbox, " true ", SearchOperator.Equal, true },
        { FieldType.Checkbox, "\tFALSE\n", SearchOperator.Equal, false },
    };

    [Theory]
    [MemberData(nameof(PaddedValues))]
    public void SurroundingWhiteSpaceIsTrimmedBeforeTheValueIsClassified(
        FieldType type, string value, SearchOperator expectedOperator, object expectedOperand)
    {
        var criterion = Ok(type, value);

        Assert.Equal(expectedOperator, criterion.Operator);
        Assert.Equal(expectedOperand, criterion.Operand);
    }

    [Theory]
    [InlineData(FieldType.Text, "   ", null)]
    [InlineData(FieldType.LegalValues, "\t", null)]
    [InlineData(FieldType.Multiline, " \r\n ", null)]
    [InlineData(FieldType.Date, "\u00A0", null)]
    [InlineData(FieldType.Number, "   ", ValidationMessages.CriteriaNumber)]
    [InlineData(FieldType.Option, "\t", ValidationMessages.CriteriaWholeNumber)]
    [InlineData(FieldType.Checkbox, " \r\n ", ValidationMessages.CriteriaBoolean)]
    public void WhiteSpaceOnlyValueIsEmpty(FieldType type, string value, string? expectedError)
    {
        if (expectedError is not null)
        {
            Assert.Equal(expectedError, Fail(type, value));
            return;
        }

        var criterion = Ok(type, value);

        Assert.Equal(SearchOperator.IsNull, criterion.Operator);
        Assert.Null(criterion.Operand);
    }

    [Fact]
    public void CriteriaMessagesHaveTheContractTexts()
    {
        Assert.Equal("Enter a number.", ValidationMessages.CriteriaNumber);
        Assert.Equal("Enter a whole number from -32768 to 32767.", ValidationMessages.CriteriaWholeNumber);
        Assert.Equal("Enter a date as YYYY-MM-DD.", ValidationMessages.CriteriaDate);
        Assert.Equal("Enter true or false.", ValidationMessages.CriteriaBoolean);
        Assert.Equal("The search value is too long.", ValidationMessages.CriteriaTooLong);
        Assert.Equal("The search value contains an unsupported character.", ValidationMessages.CriteriaUnsupportedCharacter);
        Assert.Equal("Unknown field.", ValidationMessages.UnknownField);
        Assert.Equal("The field type is not supported here.", ValidationMessages.UnsupportedFieldHere);
    }

    // Labels, groups and unsupported fields have no column; the validator reports them before any parse.
    [Theory]
    [InlineData(FieldType.Label)]
    [InlineData(FieldType.Group)]
    [InlineData(FieldType.Unsupported)]
    public void TypesWithoutAColumnAreNeverParsed(FieldType type) =>
        Assert.Throws<ArgumentException>(() => SearchCriterionParser.Parse(type, "x"));

    // The store re-parses validated criteria; a value that does not parse there is a programming error whose
    // message never quotes the value.
    [Theory]
    [InlineData(FieldType.Number, "abc-sentinel")]
    [InlineData(FieldType.Option, "32768")]
    [InlineData(FieldType.Date, "01-15-2012")]
    [InlineData(FieldType.Checkbox, "yes-sentinel")]
    [InlineData(FieldType.Text, "Sm*\0")]
    public void ParseValidatedThrowsForAValueThatDoesNotParse(FieldType type, string value)
    {
        var exception = Assert.Throws<InvalidOperationException>(
            () => SearchCriterionParser.ParseValidated(type, value));

        Assert.DoesNotContain(value, exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(FieldType.Number, ">=5")]
    [InlineData(FieldType.Option, "<>1")]
    [InlineData(FieldType.Text, "Sm*th")]
    [InlineData(FieldType.Multiline, "abc")]
    [InlineData(FieldType.Date, null)]
    [InlineData(FieldType.Date, "<1700-01-01")]
    [InlineData(FieldType.Checkbox, "TRUE")]
    public void ParseValidatedReturnsTheCriterionParseReturns(FieldType type, string? value) =>
        Assert.Equal(Ok(type, value), SearchCriterionParser.ParseValidated(type, value));

    [Fact]
    public void LikePatternLimitIsTheSqlServerLimitInCodeUnits() =>
        Assert.Equal(4000, LikePatterns.MaxPatternLength);

    // The source treats white space only as blank as well, so a q of spaces applies no filter.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t")]
    public void BlankQAppliesNoFilter(string? q) => Assert.True(LikePatterns.IsBlank(q));

    [Theory]
    [InlineData("a")]
    [InlineData(" a ")]
    [InlineData("%")]
    public void NonBlankQFilters(string q) => Assert.False(LikePatterns.IsBlank(q));

    [Theory]
    [InlineData("\0", true)]
    [InlineData("a\0b", true)]
    [InlineData("", false)]
    [InlineData("50%_[x]\\y", false)]
    [InlineData("\u2400", false)]
    public void UnsupportedLikeCharacterIsOnlyNul(string value, bool expected) =>
        Assert.Equal(expected, LikePatterns.HasUnsupportedCharacter(value));

    [Fact]
    public void UnsupportedLikeCharacterCheckRejectsNull() =>
        Assert.Throws<ArgumentNullException>("value", () => LikePatterns.HasUnsupportedCharacter(null!));

    // \, %, _ and [ are prefixed with \ for ESCAPE '\'; every other character, ] * ? and ' included, is kept as
    // typed, nothing is trimmed, and one % is added at each end.
    [Theory]
    [InlineData(@"50%_[x]\y", @"%50\%\_\[x]\\y%")]
    [InlineData("abc", "%abc%")]
    [InlineData("*?'", "%*?'%")]
    [InlineData(" a ", "% a %")]
    [InlineData(@"\\", @"%\\\\%")]
    public void ContainsPatternEscapesLikeMetacharacters(string q, string expected) =>
        Assert.Equal(expected, BuildContains(q));

    [Fact]
    public void ContainsPatternOfExactlyTheLimitIsBuiltWhole()
    {
        var q = new string('a', 3998);
        var pattern = BuildContains(q);

        Assert.Equal("%" + q + "%", pattern);
        Assert.Equal(4000, pattern.Length);
    }

    [Fact]
    public void EscapedContainsPatternOfExactlyTheLimitIsBuiltWhole()
    {
        var pattern = BuildContains(new string('a', 3996) + "_");

        Assert.Equal("%" + new string('a', 3996) + @"\_%", pattern);
        Assert.Equal(4000, pattern.Length);
    }

    [Fact]
    public void ContainsPatternThatFitsKeepsNulForTheCallerToReject()
    {
        var letters = new string('a', 3995);
        var pattern = BuildContains(letters + "_\0");

        Assert.Equal("%" + letters + "\\_\0%", pattern);
        Assert.Equal(4000, pattern.Length);
    }

    // The escapes count toward the limit: 3,997 letters and one % escape to a 4,001-unit pattern.
    [Theory]
    [InlineData(3999, "")]
    [InlineData(3997, "%")]
    [InlineData(3997, "[")]
    [InlineData(3997, @"\")]
    [InlineData(4000, "")]
    public void ContainsPatternOverTheLimitIsRejected(int letters, string suffix) =>
        Assert.False(LikePatterns.TryBuildContains(new string('a', letters) + suffix, out _));

    [Fact]
    public void SyntheticFormExposesExactlyItsDataFields() =>
        Assert.Equal(
            new[] { "LastName", "PhoneNumber", "Age", "Notes", "Sex", "DateofInterview", "Fever", "Choice" },
            Index.DataFields.Select(field => field.Name));

    [Fact]
    public void EmptyCriteriaListIsInvalidUnderTheCriteriaKey()
    {
        var outcome = ValidateCriteria();

        Assert.Equal("invalid_criteria", OutcomeCodes.InvalidCriteria);
        AssertFailure(outcome, OutcomeCodes.InvalidCriteria, ("criteria", [ValidationMessages.CriteriaRequired]));
    }

    // An unknown name is echoed exactly as supplied; names are matched ignoring case but never trimmed.
    [Theory]
    [InlineData("nOpE")]
    [InlineData(" Age")]
    [InlineData(" ")]
    [InlineData("\t")]
    [InlineData("FIRSTSaveLogonName")]
    [InlineData("firstSaveTime")]
    [InlineData("lastSAVELogonName")]
    [InlineData("LASTSAVETIME")]
    public void UnknownFieldIsKeyedByTheNameAsSupplied(string name)
    {
        var outcome = ValidateCriteria(new SearchCriterion(name, "x"));

        Assert.Equal("unknown_field", OutcomeCodes.UnknownField);
        AssertFailure(outcome, OutcomeCodes.UnknownField, (name, [ValidationMessages.UnknownField]));
    }

    // Label, group and unsupported fields have no column, and system columns are never searchable; each is keyed
    // by its stored or canonical name, whatever casing the caller used.
    [Theory]
    [InlineData("Title1", "Title1")]
    [InlineData("section1", "Section1")]
    [InlineData("PHOTO", "Photo")]
    [InlineData("UniqueKey", "UniqueKey")]
    [InlineData("recstatus", "RecStatus")]
    [InlineData("GLOBALRECORDID", "GlobalRecordId")]
    [InlineData("fkey", "FKEY")]
    [InlineData("", "")]
    [InlineData(" \t ", " \t ")]
    public void NonDataAndSystemFieldsAreUnsupportedUnderTheirStoredName(string name, string storedName)
    {
        var outcome = ValidateCriteria(new SearchCriterion(name, "x"));

        Assert.Equal("unsupported_field", OutcomeCodes.UnsupportedField);
        AssertFailure(outcome, OutcomeCodes.UnsupportedField, (storedName, [ValidationMessages.UnsupportedFieldHere]));
        Assert.Equal(storedName, Index.Resolve(name).StoredName);
        Assert.Equal(name, storedName, ignoreCase: true);
    }

    [Theory]
    [InlineData("firstSaveLogonName")]
    [InlineData("firstSaveTime")]
    [InlineData("lastSaveLogonName")]
    [InlineData("lastSaveTime")]
    public void StampNamedTextFieldsAreUnsupportedUnderTheirStoredName(string storedName)
    {
        var field = Field(storedName, FieldType.Text, storedName, 1, 1);
        var page = new PageDef(1, "Page 1", 1, [field]);
        var index = new FormIndex(new FormDefinition(7, "SearchForm", [page], [], []));
        var suppliedName = storedName.ToUpperInvariant();

        var outcome = SearchCriteriaValidator.Validate(index, [new SearchCriterion(suppliedName, "x")]);

        AssertFailure(outcome, "unsupported_field", (storedName, [ValidationMessages.UnsupportedFieldHere]));
        Assert.Equal(new FieldResolution(FieldClass.NonData, storedName, field, page), index.Resolve(suppliedName));
        Assert.Empty(index.DataFields);
    }

    [Fact]
    public void EveryUnsupportedFieldIsReportedOnceInListOrder()
    {
        var outcome = ValidateCriteria(
            new SearchCriterion("Photo", "x"),
            new SearchCriterion("title1", null),
            new SearchCriterion("RECSTATUS", "1"),
            new SearchCriterion("photo", "y"));

        AssertFailure(
            outcome,
            OutcomeCodes.UnsupportedField,
            ("Photo", [ValidationMessages.UnsupportedFieldHere]),
            ("Title1", [ValidationMessages.UnsupportedFieldHere]),
            ("RecStatus", [ValidationMessages.UnsupportedFieldHere]));
    }

    [Fact]
    public void FieldNamedTwiceIgnoringCaseIsInvalidUnderItsStoredName()
    {
        var outcome = ValidateCriteria(new SearchCriterion("Age", "5"), new SearchCriterion("AGE", "6"));

        AssertFailure(outcome, OutcomeCodes.InvalidCriteria, ("Age", [ValidationMessages.CriteriaDuplicate]));
    }

    [Fact]
    public void DuplicateWithAnUnparsableOperandReportsTheDuplicateFirst()
    {
        var outcome = ValidateCriteria(new SearchCriterion("Age", "abc"), new SearchCriterion("age", "5"));

        AssertFailure(
            outcome,
            OutcomeCodes.InvalidCriteria,
            ("Age", [ValidationMessages.CriteriaDuplicate, ValidationMessages.CriteriaNumber]));
    }

    [Fact]
    public void UnparsableOperandIsInvalidUnderTheStoredName()
    {
        var outcome = ValidateCriteria(new SearchCriterion("age", "abc"));

        AssertFailure(outcome, OutcomeCodes.InvalidCriteria, ("Age", ["Enter a number."]));
    }

    // Number, option and checkbox criteria have no empty form, unlike text, multiline and date criteria.
    [Theory]
    [InlineData("age", null, "Age", ValidationMessages.CriteriaNumber)]
    [InlineData("age", " \t ", "Age", ValidationMessages.CriteriaNumber)]
    [InlineData("CHOICE", "", "Choice", ValidationMessages.CriteriaWholeNumber)]
    [InlineData("fever", null, "Fever", ValidationMessages.CriteriaBoolean)]
    [InlineData("Fever", "", "Fever", ValidationMessages.CriteriaBoolean)]
    public void EmptyNumberOptionOrCheckboxCriterionIsInvalid(
        string name, string? value, string storedName, string message)
    {
        var outcome = ValidateCriteria(new SearchCriterion(name, value));

        AssertFailure(outcome, OutcomeCodes.InvalidCriteria, (storedName, [message]));
    }

    [Fact]
    public void EveryUnparsableOperandIsReportedInListOrder()
    {
        var outcome = ValidateCriteria(
            new SearchCriterion("Age", "abc"),
            new SearchCriterion("LastName", "Smith"),
            new SearchCriterion("dateofinterview", "01-15-2012"),
            new SearchCriterion("FEVER", "yes"),
            new SearchCriterion("Choice", "1.5"));

        AssertFailure(
            outcome,
            OutcomeCodes.InvalidCriteria,
            ("Age", [ValidationMessages.CriteriaNumber]),
            ("DateofInterview", [ValidationMessages.CriteriaDate]),
            ("Fever", [ValidationMessages.CriteriaBoolean]),
            ("Choice", [ValidationMessages.CriteriaWholeNumber]));
    }

    [Fact]
    public void LikePatternOverTheLimitIsInvalidUnderTheStoredName()
    {
        var outcome = ValidateCriteria(new SearchCriterion("lastname", "*" + new string('a', 4000)));

        AssertFailure(outcome, OutcomeCodes.InvalidCriteria, ("LastName", [ValidationMessages.CriteriaTooLong]));
    }

    [Theory]
    [InlineData(3998, ValidationMessages.CriteriaUnsupportedCharacter)]
    [InlineData(3999, ValidationMessages.CriteriaTooLong)]
    public void LikePatternContainingNulIsInvalidUnderTheStoredName(int letters, string message)
    {
        var outcome = ValidateCriteria(new SearchCriterion("lastname", new string('a', letters) + "*\0"));

        AssertFailure(outcome, OutcomeCodes.InvalidCriteria, ("LastName", [message]));
    }

    [Fact]
    public void UnknownFieldTakesPrecedenceOverInvalidOperands()
    {
        var outcome = ValidateCriteria(new SearchCriterion("Nope", "x"), new SearchCriterion("Age", "abc"));

        AssertFailure(outcome, OutcomeCodes.UnknownField, ("Nope", [ValidationMessages.UnknownField]));
    }

    [Fact]
    public void UnsupportedFieldTakesPrecedenceOverInvalidOperands()
    {
        var outcome = ValidateCriteria(new SearchCriterion("Photo", "x"), new SearchCriterion("Age", "abc"));

        AssertFailure(outcome, OutcomeCodes.UnsupportedField, ("Photo", [ValidationMessages.UnsupportedFieldHere]));
    }

    [Fact]
    public void UnknownFieldTakesPrecedenceOverUnsupportedFields()
    {
        var outcome = ValidateCriteria(new SearchCriterion("Photo", "x"), new SearchCriterion("Nope", "y"));

        AssertFailure(outcome, OutcomeCodes.UnknownField, ("Nope", [ValidationMessages.UnknownField]));
    }

    // Accepted criteria carry the stored names in supplied order and the raw values untouched, because the store
    // parses the same text again.
    [Fact]
    public void ValidCriteriaAreRenamedToStoredNamesWithTheirRawValues()
    {
        var outcome = ValidateCriteria(
            new SearchCriterion("lastname", "Sm*th"),
            new SearchCriterion("AGE", " >=100 "),
            new SearchCriterion("dateofinterview", null),
            new SearchCriterion("phonenumber", ">=555"),
            new SearchCriterion("notes", ""),
            new SearchCriterion("SEX", "M"),
            new SearchCriterion("fever", "TRUE"),
            new SearchCriterion("choice", "<>1"));

        Assert.True(outcome.IsValid);
        Assert.Null(outcome.Code);
        Assert.Empty(outcome.Errors);
        Assert.Equal(
            new[]
            {
                new SearchCriterion("LastName", "Sm*th"),
                new SearchCriterion("Age", " >=100 "),
                new SearchCriterion("DateofInterview", null),
                new SearchCriterion("PhoneNumber", ">=555"),
                new SearchCriterion("Notes", ""),
                new SearchCriterion("Sex", "M"),
                new SearchCriterion("Fever", "TRUE"),
                new SearchCriterion("Choice", "<>1"),
            },
            outcome.Criteria);
    }

    private static ParsedCriterion Ok(FieldType type, string? value)
    {
        var parse = SearchCriterionParser.Parse(type, value);

        Assert.True(parse.IsSuccess);
        Assert.Null(parse.Error);
        return parse.Criterion ?? throw new XunitException($"Parsing a {type} criterion returned no criterion.");
    }

    private static string Fail(FieldType type, string? value)
    {
        var parse = SearchCriterionParser.Parse(type, value);

        Assert.False(parse.IsSuccess);
        Assert.Null(parse.Criterion);
        return parse.Error ?? throw new XunitException($"A failed {type} criterion parse returned no message.");
    }

    private static string BuildContains(string q)
    {
        Assert.True(LikePatterns.TryBuildContains(q, out var pattern));
        return pattern ?? throw new XunitException("A contains pattern that fits the limit was not returned.");
    }

    private static SearchCriteriaOutcome ValidateCriteria(params SearchCriterion[] criteria) =>
        SearchCriteriaValidator.Validate(Index, criteria);

    private static void AssertFailure(
        SearchCriteriaOutcome outcome,
        string code,
        params (string Key, string[] Messages)[] expected)
    {
        Assert.False(outcome.IsValid);
        Assert.Equal(code, outcome.Code);
        Assert.Equal(expected.Select(entry => entry.Key), outcome.Errors.Select(entry => entry.Key));
        for (var i = 0; i < expected.Length; i++)
        {
            Assert.Equal(expected[i].Messages, outcome.Errors[i].Messages);
        }

        Assert.Empty(outcome.Criteria);
    }

    // Two pages holding one field of every type, so each search row and each outcome category has a field to name.
    private static FormIndex BuildIndex()
    {
        PageDef[] pages =
        [
            new(1, "Page 1", 1,
            [
                Field("Title1", FieldType.Label, "Case details", 1, 1),
                Field("Section1", FieldType.Group, "Patient", 2, 1),
                Field("LastName", FieldType.Text, "Last Name", 3, 1),
                Field("PhoneNumber", FieldType.Text, "Phone Number", 4, 1, pattern: "###-###-####"),
                Field("Age", FieldType.Number, "Age", 5, 1),
                Field("Notes", FieldType.Multiline, "Notes", 6, 1),
                Field(
                    "Sex", FieldType.LegalValues, "Sex", 7, 1,
                    options: [new FieldOption("M", "M"), new FieldOption("F", "F")]),
            ]),
            new(2, "Page 2", 2,
            [
                Field("DateofInterview", FieldType.Date, "Date of Interview", 1, 2),
                Field("Fever", FieldType.Checkbox, "Fever", 2, 2),
                Field(
                    "Choice", FieldType.Option, "Choice", 3, 2,
                    options: [new FieldOption(0, "No"), new FieldOption(1, "Yes")]),
                Field("Photo", FieldType.Unsupported, "Photo", 4, 2, unsupportedType: "Image"),
                Field("", FieldType.Unsupported, "", 5, 2, unsupportedType: "Text"),
                Field(" \t ", FieldType.Unsupported, "", 6, 2, unsupportedType: "Text"),
            ]),
        ];

        string[] gridColumns = ["LastName", "PhoneNumber", "Age", "DateofInterview"];
        return new FormIndex(new FormDefinition(7, "SearchForm", pages, gridColumns, Array.Empty<Diagnostic>()));
    }

    private static FieldDef Field(
        string name,
        FieldType type,
        string prompt,
        int tabIndex,
        int pageId,
        string? pattern = null,
        IReadOnlyList<FieldOption>? options = null,
        string? unsupportedType = null) =>
        new(
            name,
            type,
            prompt,
            tabIndex,
            pageId,
            type == FieldType.Unsupported,
            unsupportedType,
            new FieldValidation(false, false, null, null, null, pattern),
            options);
}
