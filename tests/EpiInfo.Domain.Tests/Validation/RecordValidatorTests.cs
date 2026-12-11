using System.Globalization;
using System.Xml.Linq;
using EpiInfo.Domain.Contracts;
using EpiInfo.Domain.Metadata;
using EpiInfo.Domain.Tests.Architecture;
using EpiInfo.Domain.Validation;
using EpiInfo.Domain.Values;
using Xunit;

namespace EpiInfo.Domain.Tests.Validation;

/// <summary>
/// Pins the server-side save validation of <see cref="RecordValidator"/>: the order of the outcomes, every per-field
/// check with its exact message, the values dropped without an error, and the typed values a valid save hands the
/// store. The legacy message texts are compared with <c>Epi.Core/SharedStrings.resx</c> at run time.
/// </summary>
/// <remarks>
/// No seeded field is required and no metadata may change, so the form is built in code. Its fields mirror seeded
/// facts of <c>testdata/sql/03_forms.sql</c>: prompts, lengths, bounds and patterns of CaseReport and FoodHistory
/// fields, plus a required field without a prompt and the one-sided bounds the seed lacks.
/// </remarks>
public class RecordValidatorTests
{
    private const string RequiredField = "RequiredNote";

    private const string RequiredNoteMessage =
        "RequiredNote is a required field (page Page 2). Please fill in this field before attempting to leave the "
        + "record, save data, or close the form.";

    private const string PhonePatternMessage = "Phone Number must match the pattern ###-###-####.";

    private static readonly (FormIndex Index, FormDefinition Definition) Form = BuildForm();

    private static readonly FormIndex RequiredForm = BuildRequiredForm();

    private static readonly Lazy<XElement> ResxRoot = new(LoadResx);

    [Theory]
    [InlineData("FIELD_IS_REQUIRED_LONG", true)]
    [InlineData("VALUE_NOT_IN_RANGE", false)]
    [InlineData("ENTER_VALID_NUMBER", false)]
    [InlineData("ENTER_VALID_DATE", false)]
    [InlineData("MAX_NONE_MASK_DIGITS_EXCEEDED", false)]
    [InlineData("INVALID_DROPDOWN_VALUE", false)]
    public void LegacyTextEqualsItsSharedStringsResource(string key, bool resourceEndsWithOneSpace)
    {
        var resource = ResxValue(key);

        if (resourceEndsWithOneSpace)
        {
            Assert.EndsWith(" ", resource, StringComparison.Ordinal);
            Assert.False(resource.EndsWith("  ", StringComparison.Ordinal), $"{key} ends with more than one space.");
            resource = resource[..^1];
        }

        Assert.Equal(resource, ValidationMessages.ResxTexts[key]);
    }

    [Fact]
    public void LegacyConstantsAreExactlyTheSixMappedResourceTexts()
    {
        var keys = new[]
        {
            "ENTER_VALID_DATE",
            "ENTER_VALID_NUMBER",
            "FIELD_IS_REQUIRED_LONG",
            "INVALID_DROPDOWN_VALUE",
            "MAX_NONE_MASK_DIGITS_EXCEEDED",
            "VALUE_NOT_IN_RANGE",
        };
        Assert.Equal(keys, ValidationMessages.ResxTexts.Keys.Order(StringComparer.Ordinal));

        Assert.Equal(ValidationMessages.FieldIsRequiredLong, ValidationMessages.ResxTexts["FIELD_IS_REQUIRED_LONG"]);
        Assert.Equal(ValidationMessages.ValueNotInRange, ValidationMessages.ResxTexts["VALUE_NOT_IN_RANGE"]);
        Assert.Equal(ValidationMessages.EnterValidNumber, ValidationMessages.ResxTexts["ENTER_VALID_NUMBER"]);
        Assert.Equal(ValidationMessages.EnterValidDate, ValidationMessages.ResxTexts["ENTER_VALID_DATE"]);
        Assert.Equal(
            ValidationMessages.MaxNoneMaskDigitsExceeded,
            ValidationMessages.ResxTexts["MAX_NONE_MASK_DIGITS_EXCEEDED"]);
        Assert.Equal(ValidationMessages.InvalidDropdownValue, ValidationMessages.ResxTexts["INVALID_DROPDOWN_VALUE"]);

        Assert.Contains("{0}  Maximum Range: {1}", ValidationMessages.ValueNotInRange, StringComparison.Ordinal);
    }

    [Fact]
    public void DateRangeFailuresDoNotUseTheLegacyDateRangeText()
    {
        Assert.False(ValidationMessages.ResxTexts.ContainsKey("INVALID_DATE_RANGE"));
    }

    // Keep these rows in sync with the range message cases in validateField.test.ts.
    [Theory]
    [InlineData(FieldType.Number, null, -2.5, 1e2,
        "Value is not in the given range. Minimum Range: 2.5  Maximum Range: 100")]
    [InlineData(FieldType.Date, "YYYY-MM-DDK", "2011-01-15", null,
        "Value is not in the given range. Minimum Range: 2011-01-15  Maximum Range: ")]
    [InlineData(FieldType.Date, "MM-DD-YYYY", "2011-01-15", "2012-12-31",
        "Value is not in the given range. Minimum Range: 01-15-2011  Maximum Range: 12-31-2012")]
    public void RangeMessageFormatsBoundsFromTheDefinition(
        FieldType type, string? pattern, object lower, object? upper, string expected)
    {
        var field = Field("Field", type, null, 1, 1, Rules(lower: lower, upper: upper, pattern: pattern));

        Assert.Equal(expected, ValidationMessages.Range(field));
    }

    [Theory]
    [InlineData("MM-DD-YYYY zzz")]
    [InlineData("U")]
    public void DateRangeFailureFormatsBoundsUsingTheHostTimeZone(string pattern)
    {
        const int pageId = 1;
        var lower = new DateTime(2011, 1, 15);
        var upper = new DateTime(2012, 7, 1);
        var culture = CultureInfo.InvariantCulture;
        var field = Field("VisitDate", FieldType.Date, "Visit date", 1, pageId, Rules(
            lower: lower.ToString("yyyy-MM-dd", culture), upper: upper.ToString("yyyy-MM-dd", culture), pattern: pattern));
        var definition = new FormDefinition(99, "DateRangeForm",
            [new PageDef(pageId, "Page 1", 0, [field])], [field.Name], []);

        var outcome = RecordValidator.ValidateCreate(new FormIndex(definition), Pairs((field.Name, Str("2013-01-01"))));

        Assert.Equal("validation_failed", outcome.Code);
        var error = Assert.Single(outcome.Errors);
        Assert.Equal(field.Name, error.Key);
        Assert.Equal(
            $"Value is not in the given range. Minimum Range: {ExpectedBound(lower)}  Maximum Range: {ExpectedBound(upper)}",
            Assert.Single(error.Messages));
        Assert.Empty(outcome.Values);

        string ExpectedBound(DateTime date)
        {
            var zone = TimeZoneInfo.Local;
            if (pattern == "U")
            {
                return TimeZoneInfo.ConvertTimeToUtc(date, zone).ToString("dddd, dd MMMM yyyy HH:mm:ss", culture);
            }

            var offset = zone.GetUtcOffset(date);
            var sign = offset < TimeSpan.Zero ? "-" : "+";
            return date.ToString("MM-dd-yyyy", culture) + " " + sign + offset.Duration().ToString(@"hh\:mm", culture);
        }
    }

    [Fact]
    public void FixtureDataFieldsAreInPagePositionThenTabIndexOrder()
    {
        string[] dataFields =
        [
            "LastName", "PhoneNumber", "Zip", "Age", "UseDays", "BigNumber", "StateIDNumber", "Ill", "Outcome", "Sex",
            "DateofInterview", "FeverTemp", "Temperature", "OnsetDate", "BirthDate", RequiredField,
        ];

        Assert.Same(Form.Definition, Form.Index.Definition);
        Assert.Equal(dataFields, Form.Index.DataFields.Select(field => field.Name));
        Assert.Equal(dataFields.Take(8), Form.Definition.GridColumns);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnknownNamesAreReportedFirstInSuppliedOrderAndCasing(bool asUpdate)
    {
        var outcome = Validate(asUpdate, Pairs(("Nope", Str("x")), ("alsoNOPE", Num(1)), ("Age", Str("x"))));

        Assert.Equal("unknown_field", outcome.Code);
        Assert.Equal(new[] { "Nope", "alsoNOPE" }, outcome.Errors.Select(error => error.Key));
        Assert.All(outcome.Errors, error => Assert.Equal(new[] { "Unknown field." }, error.Messages));
        Assert.DoesNotContain(outcome.Errors, error => error.Key == "Age");
        Assert.Empty(outcome.Values);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SystemNamesInAnyCasingAreNeitherUnknownNorKept(bool asUpdate)
    {
        var outcome = AssertValid(Validate(asUpdate, WithRequired(
            ("uniquekey", Num(7)),
            ("RECSTATUS", Num(0)),
            ("globalRecordId", Str("x")),
            ("Fkey", Str("y")),
            ("LastName", Str("Smith")))));

        Assert.Equal(new[] { "LastName", RequiredField }, SortedKeys(outcome));
        Assert.Equal(new[] { "UniqueKey", "RecStatus", "GlobalRecordId", "FKEY" }, FormIndex.SystemNames);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SaveDropsValuesForStampNamedTextFieldsWithoutAnError(bool asUpdate)
    {
        var definition = Form.Definition;
        var page = definition.Pages[0];
        var stamp = Field("LASTSaveTime", FieldType.Text, null, page.Fields.Count + 1, page.PageId);
        var index = new FormIndex(definition with
        {
            Pages = [page with { Fields = [.. page.Fields, stamp] }, .. definition.Pages.Skip(1)],
        });
        var values = WithRequired(("lastSaveTime", Str("caller-stamp")));

        var outcome = AssertValid(asUpdate
            ? RecordValidator.ValidateUpdate(index, values, Stored((RequiredField, "kept")))
            : RecordValidator.ValidateCreate(index, values));

        Assert.Equal(new[] { RequiredField }, SortedKeys(outcome));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SaveReportsAbsentStampNamesAsSupplied(bool asUpdate)
    {
        string[] names = ["FIRSTSaveLogonName", "firstSaveTime", "lastSAVELogonName", "LASTSAVETIME"];
        var outcome = Validate(asUpdate, WithRequired([.. names.Select(name => (name, Str("caller-stamp")))]));

        Assert.Equal("unknown_field", outcome.Code);
        Assert.Equal(names, outcome.Errors.Select(error => error.Key));
        Assert.All(outcome.Errors, error => Assert.Equal(new[] { "Unknown field." }, error.Messages));
        Assert.Empty(outcome.Values);
    }

    // Read-only values are shown but never written, even when they would fail their own checks.
    [Theory]
    [InlineData(false, "5")]
    [InlineData(false, "\"12345\"")]
    [InlineData(true, "5")]
    [InlineData(true, "\"12345\"")]
    public void ReadOnlyLabelGroupAndUnsupportedValuesAreDroppedWithoutAnError(bool asUpdate, string readOnlyToken)
    {
        var outcome = AssertValid(Validate(asUpdate, WithRequired(
            ("StateIDNumber", Json(readOnlyToken)),
            ("Heading", Str("x")),
            ("Contact", Str("x")),
            ("Coordinates", Bool(true)))));

        Assert.Equal(new[] { RequiredField }, SortedKeys(outcome));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \t ")]
    public void CreateDropsValuesForExactBlankFieldNames(string name)
    {
        var outcome = AssertValid(RecordValidator.ValidateCreate(Form.Index, WithRequired((name, Str("ignored")))));

        Assert.Equal(new[] { RequiredField }, SortedKeys(outcome));
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("\t")]
    public void CreateReportsAbsentBlankNamesAsSupplied(string name)
    {
        var outcome = RecordValidator.ValidateCreate(Form.Index, WithRequired((name, Str("ignored"))));

        Assert.Equal(OutcomeCodes.UnknownField, outcome.Code);
        var error = Assert.Single(outcome.Errors);
        Assert.Equal(name, error.Key);
        Assert.Equal(ValidationMessages.UnknownField, Assert.Single(error.Messages));
        Assert.Empty(outcome.Values);
    }

    public static TheoryData<string[]> EmptyCreates => new()
    {
        new[]
        {
            "LastName=null", "PhoneNumber=null", "Zip=null", "Age=null", "Ill=null", "Outcome=null", "Sex=null",
            "DateofInterview=null", "FeverTemp=null", "RequiredNote=null",
        },
        new[] { "LastName=\"\"", "Sex=\"\"", "DateofInterview=\"\"", "RequiredNote=\"\"" },
        new[] { "StateIDNumber=\"123\"", "RecStatus=1", "Heading=\"x\"" },
        Array.Empty<string>(),
    };

    // empty_record precedes validation_failed, so the missing required field is not reported.
    [Theory]
    [MemberData(nameof(EmptyCreates))]
    public void CreateWithNoNonEmptyKeptValueIsAnEmptyRecord(string[] entries)
    {
        var outcome = RecordValidator.ValidateCreate(Form.Index, Entries(entries));

        Assert.Equal("empty_record", outcome.Code);
        Assert.Empty(outcome.Errors);
        Assert.Empty(outcome.Values);
    }

    [Fact]
    public void EmptyStringOnANumberFieldIsATypeFailureNotAnEmptyValue()
    {
        var outcome = RecordValidator.ValidateCreate(Form.Index, Pairs(("Age", Str(""))));

        Assert.Equal("validation_failed", outcome.Code);
        Assert.Equal(new[] { "Age", RequiredField }, outcome.Errors.Select(error => error.Key));
        Assert.Equal(new[] { ValidationMessages.EnterValidNumber }, ErrorsFor(outcome, "Age"));
        Assert.Equal(new[] { RequiredNoteMessage }, ErrorsFor(outcome, RequiredField));
    }

    public static TheoryData<string[]> EmptyUpdates => new()
    {
        new[]
        {
            "LastName=null", "Zip=null", "Age=null", "Ill=null", "Outcome=null", "Sex=null", "DateofInterview=null",
        },
        Array.Empty<string>(),
    };

    [Theory]
    [MemberData(nameof(EmptyUpdates))]
    public void UpdateIsNeverAnEmptyRecord(string[] entries)
    {
        var values = Entries(entries);
        var outcome = AssertValid(
            RecordValidator.ValidateUpdate(Form.Index, values, Stored((RequiredField, "kept"))));

        Assert.Equal(values.Select(pair => pair.Key).Order(StringComparer.Ordinal), SortedKeys(outcome));
        Assert.All(outcome.Values, pair => Assert.Null(pair.Value));
    }

    // Every failing field is reported, in page position, then tab index, order, whatever the supplied order.
    [Fact]
    public void ValidationFailuresListEveryFailingFieldInPageThenTabOrder()
    {
        var outcome = RecordValidator.ValidateCreate(Form.Index, Pairs(
            ("FeverTemp", Num(111)),
            ("DateofInterview", Str("2013-01-01")),
            ("Age", Num(121)),
            ("Zip", Str("123456"))));

        Assert.Equal("validation_failed", outcome.Code);
        Assert.Equal(
            new[] { "Zip", "Age", "DateofInterview", "FeverTemp", RequiredField },
            outcome.Errors.Select(error => error.Key));
        Assert.Empty(outcome.Values);
    }

    // When supplied, the required keys are sent in reverse page/tab order.
    public static TheoryData<bool, string[]> MissingRequiredFieldCases => new()
    {
        { false, ["Notes=\"Intake note\""] },
        {
            false,
            ["Consent=null", "VisitDate=null", "ParticipantAge=null", "ParticipantName=\"\"", "Notes=\"Intake note\""]
        },
        { true, ["Consent=null", "VisitDate=null", "ParticipantAge=null", "ParticipantName=null"] },
    };

    [Theory]
    [MemberData(nameof(MissingRequiredFieldCases))]
    public void EveryMissingRequiredFieldIsReportedWithItsExactTextInPageThenTabOrder(bool asUpdate, string[] entries)
    {
        var values = Entries(entries);
        var outcome = asUpdate
            ? RecordValidator.ValidateUpdate(RequiredForm, values, Stored(
                ("ParticipantName", "Smith"), ("ParticipantAge", 30.0), ("VisitDate", "2020-01-15"),
                ("Consent", true), ("Notes", "Intake note")))
            : RecordValidator.ValidateCreate(RequiredForm, values);

        (string Key, string Message)[] expected =
        [
            ("ParticipantName",
                "ParticipantName is a required field (page Intake). Please fill in this field before attempting to "
                + "leave the record, save data, or close the form."),
            ("ParticipantAge",
                "Age at visit is a required field (page Intake). Please fill in this field before attempting to "
                + "leave the record, save data, or close the form."),
            ("VisitDate",
                "Visit date is a required field (page Follow-up). Please fill in this field before attempting to "
                + "leave the record, save data, or close the form."),
            ("Consent",
                "Consent received is a required field (page Follow-up). Please fill in this field before attempting to "
                + "leave the record, save data, or close the form."),
        ];

        Assert.Equal("validation_failed", outcome.Code);
        Assert.Equal(expected.Select(error => error.Key), outcome.Errors.Select(error => error.Key));
        foreach (var (key, message) in expected)
        {
            Assert.Equal(message, Assert.Single(ErrorsFor(outcome, key)));
        }

        Assert.Empty(outcome.Values);
    }

    [Fact]
    public void RequiredFieldWithoutAPromptIsNamedByItsFieldNameAndPage()
    {
        var outcome = RecordValidator.ValidateCreate(Form.Index, Pairs(("LastName", Str("Smith"))));

        Assert.Equal("validation_failed", outcome.Code);
        var error = Assert.Single(outcome.Errors);
        Assert.Equal(RequiredField, error.Key);
        Assert.Equal(new[] { RequiredNoteMessage }, error.Messages);
        Assert.Equal(
            string.Format(
                CultureInfo.InvariantCulture, ValidationMessages.FieldIsRequiredLong, RequiredField, "Page 2"),
            Assert.Single(error.Messages));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"\"")]
    public void EmptyRequiredFieldGetsNoFurtherChecks(string token)
    {
        var outcome = RecordValidator.ValidateCreate(
            Form.Index, Pairs(("LastName", Str("Smith")), (RequiredField, Json(token))));

        Assert.Equal("validation_failed", outcome.Code);
        Assert.Equal(new[] { RequiredNoteMessage }, ErrorsFor(outcome, RequiredField));
    }

    [Fact]
    public void UpdateOmittingARequiredKeyPassesOnItsStoredValue()
    {
        var outcome = AssertValid(RecordValidator.ValidateUpdate(
            Form.Index, Pairs(("LastName", Str("Smith"))), Stored((RequiredField, "kept"))));

        Assert.Equal(new[] { "LastName" }, SortedKeys(outcome));
    }

    // A null supplied token means the key is omitted from the PUT.
    [Theory]
    [InlineData(null, null)]
    [InlineData("null", "kept")]
    [InlineData("\"\"", "kept")]
    public void UpdateRequiredGateFailsOnAnEmptyStoredOrSuppliedValue(string? suppliedToken, string? storedValue)
    {
        var entries = new List<(string Key, JsonInput Value)> { ("LastName", Str("Smith")) };
        if (suppliedToken is not null)
        {
            entries.Add((RequiredField, Json(suppliedToken)));
        }

        var outcome = RecordValidator.ValidateUpdate(
            Form.Index, Pairs([.. entries]), Stored((RequiredField, storedValue), ("LastName", "Jones")));

        Assert.Equal("validation_failed", outcome.Code);
        var error = Assert.Single(outcome.Errors);
        Assert.Equal(RequiredField, error.Key);
        Assert.Equal(new[] { RequiredNoteMessage }, error.Messages);
    }

    // A type failure ends the field's checks, so each row has exactly one message.
    public static TheoryData<string, string, string[]> TypeFailures => new()
    {
        { "Age", "\"12\"", [ValidationMessages.EnterValidNumber] },
        { "Age", "\"\"", [ValidationMessages.EnterValidNumber] },
        { "Age", "true", [ValidationMessages.EnterValidNumber] },
        { "Age", "1e400", [ValidationMessages.EnterValidNumber] },
        { "Age", "[1]", [ValidationMessages.EnterValidNumber] },
        { "Outcome", "1.5", [ValidationMessages.EnterValidNumber] },
        { "Outcome", "\"1\"", [ValidationMessages.EnterValidNumber] },
        { "DateofInterview", "\"2012-02-30\"", [ValidationMessages.EnterValidDate] },
        { "DateofInterview", "\"01-15-2012\"", [ValidationMessages.EnterValidDate] },
        { "DateofInterview", "\"2012-6-30\"", [ValidationMessages.EnterValidDate] },
        { "DateofInterview", "20120630", [ValidationMessages.EnterValidDate] },
        { "BirthDate", "\"1799-12-31\"", [ValidationMessages.EnterValidDate] },
        { "Ill", "\"true\"", ["Ill must be true or false."] },
        { "Ill", "\"\"", ["Ill must be true or false."] },
        { "Ill", "1", ["Ill must be true or false."] },
        { "LastName", "5", ["Patient's Name must be text."] },
        { "LastName", "{}", ["Patient's Name must be text."] },
        { "Sex", "true", ["Sex must be text."] },
        { "Zip", "123456", ["Zip must be text."] },
        { "PhoneNumber", "5551234567", ["Phone Number must be text."] },
    };

    // Lengths count UTF-16 code units against the effective maximum length.
    public static TheoryData<string, string, string[]> LengthFailures => new()
    {
        { "Zip", "\"123456\"", ["Zip must be at most 5 characters."] },
        { "Zip", "\"1234\uD83D\uDE00\"", ["Zip must be at most 5 characters."] },
        {
            "PhoneNumber", "\"555-123-4567-89012345\"",
            ["Phone Number must be at most 20 characters.", PhonePatternMessage]
        },
    };

    // Bounds are formatted as canonical decimals, dates with the field's pattern, and a null bound as nothing. A
    // lower-only date bound rejects every date, as legacy DateField.IsInRange does.
    public static TheoryData<string, string, string[]> RangeFailures => new()
    {
        { "Age", "121", ["Value is not in the given range. Minimum Range: 0  Maximum Range: 120"] },
        {
            "Age", "1000",
            [
                "Value is not in the given range. Minimum Range: 0  Maximum Range: 120",
                ValidationMessages.MaxNoneMaskDigitsExceeded,
            ]
        },
        { "FeverTemp", "111", ["Value is not in the given range. Minimum Range: 80  Maximum Range: 110"] },
        {
            "DateofInterview", "\"2013-01-01\"",
            ["Value is not in the given range. Minimum Range: 01-15-2011  Maximum Range: 12-31-2012"]
        },
        {
            "DateofInterview", "\"2011-01-14\"",
            ["Value is not in the given range. Minimum Range: 01-15-2011  Maximum Range: 12-31-2012"]
        },
        {
            "OnsetDate", "\"2011-06-01\"",
            ["Value is not in the given range. Minimum Range: 01-15-2011  Maximum Range: "]
        },
        {
            "OnsetDate", "\"2030-01-01\"",
            ["Value is not in the given range. Minimum Range: 01-15-2011  Maximum Range: "]
        },
    };

    // Number masks are judged on the canonical decimal; the None limit counts the raw JSON token text.
    public static TheoryData<string, string, string[]> PatternFailures => new()
    {
        { "FeverTemp", "98.25", [ValidationMessages.MaxNoneMaskDigitsExceeded] },
        { "Age", "99.5", [ValidationMessages.MaxNoneMaskDigitsExceeded] },
        { "Temperature", "2.5e-3", [ValidationMessages.MaxNoneMaskDigitsExceeded] },
        { "BigNumber", new string('1', 40), [ValidationMessages.MaxNoneMaskDigitsExceeded] },
        { "PhoneNumber", "\"5551234567\"", [PhonePatternMessage] },
        { "PhoneNumber", "\"555-123-456a\"", [PhonePatternMessage] },
        { "PhoneNumber", "\"555.123.4567\"", [PhonePatternMessage] },
    };

    // Option values are 0-based indexes; legal values must match a choice exactly, case included.
    public static TheoryData<string, string, string[]> OptionFailures => new()
    {
        { "Outcome", "3", [ValidationMessages.InvalidDropdownValue] },
        { "Outcome", "-1", [ValidationMessages.InvalidDropdownValue] },
        { "Sex", "\"female\"", [ValidationMessages.InvalidDropdownValue] },
        { "Sex", "\"Other\"", [ValidationMessages.InvalidDropdownValue] },
    };

    [Theory]
    [MemberData(nameof(TypeFailures))]
    [MemberData(nameof(LengthFailures))]
    [MemberData(nameof(RangeFailures))]
    [MemberData(nameof(PatternFailures))]
    [MemberData(nameof(OptionFailures))]
    public void FailingValueReportsExactlyItsMessagesInCheckOrder(string field, string token, string[] expected)
    {
        var outcome = RecordValidator.ValidateCreate(Form.Index, WithRequired((field, Json(token))));

        Assert.Equal("validation_failed", outcome.Code);
        var error = Assert.Single(outcome.Errors);
        Assert.Equal(field, error.Key);
        Assert.Equal(expected, error.Messages);
        Assert.Empty(outcome.Values);
    }

    [Theory]
    [MemberData(nameof(DateRangeBoundPresenceCases))]
    public void DateRangeUsesDtoBoundPresence(string? lower, string? upper, string date, string[] expected)
    {
        const int pageId = 1;
        var field = Field("VisitDate", FieldType.Date, "Visit date", 1, pageId,
            Rules(lower: lower, upper: upper, pattern: "MM-DD-YYYY"));
        var definition = new FormDefinition(99, "DateRangeForm",
            [new PageDef(pageId, "Page 1", 0, [field])], [field.Name], []);
        var outcome = RecordValidator.ValidateCreate(new FormIndex(definition), Pairs((field.Name, Str(date))));

        if (expected.Length == 0)
        {
            Assert.Equal(field.Name, Assert.Single(AssertValid(outcome).Values).Key);
            return;
        }

        Assert.Equal("validation_failed", outcome.Code);
        var error = Assert.Single(outcome.Errors);
        Assert.Equal(field.Name, error.Key);
        Assert.Equal(expected, error.Messages);
        Assert.Empty(outcome.Values);
    }

    public static TheoryData<string?, string?, string, string[]> DateRangeBoundPresenceCases => new()
    {
        { null, null, "2020-01-01", [] },
        {
            "0001-01-01", null, "2020-01-01",
            ["Value is not in the given range. Minimum Range: 01-01-0001  Maximum Range: "]
        },
        {
            null, "0001-01-01", "2020-01-01",
            ["Value is not in the given range. Minimum Range:   Maximum Range: 01-01-0001"]
        },
        {
            "0001-01-01", "0001-01-01", "1800-01-01",
            ["Value is not in the given range. Minimum Range: 01-01-0001  Maximum Range: 01-01-0001"]
        },
        { "0001-01-01", "2012-12-31", "2012-01-01", [] },
        {
            "2011-01-15", null, "2020-01-01",
            ["Value is not in the given range. Minimum Range: 01-15-2011  Maximum Range: "]
        },
    };

    public static TheoryData<string, string> PassingValues => new()
    {
        { "Zip", "\"12345\"" },
        { "PhoneNumber", "\"555-123-4567\"" },
        { "Age", "0" },
        { "Age", "120" },
        { "Age", "1e2" },
        { "UseDays", "0" },
        { "BigNumber", new string('1', 39) },
        { "Outcome", "0" },
        { "Outcome", "2" },
        { "Sex", "\"Female\"" },
        { "DateofInterview", "\"2011-01-15\"" },
        { "DateofInterview", "\"2012-12-31\"" },
        { "FeverTemp", "98.2" },
        { "FeverTemp", "98.20" },
        { "Temperature", "0.5" },
        { "BirthDate", "\"1800-01-01\"" },
        { "BirthDate", "\"1900-01-01\"" },
    };

    [Theory]
    [MemberData(nameof(PassingValues))]
    public void ValueThatPassesEveryCheckIsKept(string field, string token)
    {
        var outcome = AssertValid(RecordValidator.ValidateCreate(Form.Index, WithRequired((field, Json(token)))));

        Assert.Equal(new[] { field, RequiredField }.Order(StringComparer.Ordinal), SortedKeys(outcome));
        Assert.NotNull(outcome.Values[field]);
    }

    [Fact]
    public void ExponentFormIsJudgedAndKeptAsItsNumber()
    {
        var outcome = AssertValid(RecordValidator.ValidateCreate(Form.Index, WithRequired(("Age", Num(100, "1e2")))));

        Assert.Equal(100.0, Assert.IsType<double>(outcome.Values["Age"]));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void OptionIndexBelowTheOptionCountIsKeptAsAShort(int index)
    {
        var outcome = AssertValid(RecordValidator.ValidateCreate(Form.Index, WithRequired(("Outcome", Num(index)))));

        Assert.Equal((short)index, Assert.IsType<short>(outcome.Values["Outcome"]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NamesMatchIgnoringCaseAndAreKeptInStoredCasing(bool asUpdate)
    {
        var outcome = AssertValid(Validate(asUpdate, WithRequired(("lastname", Str("Smith")))));

        Assert.Equal("Smith", outcome.Values["LastName"]);
        Assert.False(outcome.Values.ContainsKey("lastname"));
    }

    // The request-shape check rejects names that are equal, or equal ignoring case, with 400 bad_request before
    // validation; the validator documents that it throws when such names still reach it.
    [Theory]
    [InlineData(false, "Zip", "ZIP")]
    [InlineData(true, "Zip", "ZIP")]
    [InlineData(false, "RecStatus", "RECSTATUS")]
    [InlineData(true, "RecStatus", "RECSTATUS")]
    public void CaseVariantDuplicateNamesAreRefusedAsACallerError(bool asUpdate, string first, string second)
    {
        var values = WithRequired((first, Str("1")), (second, Str("2")));

        Assert.Throws<ArgumentException>("values", () => Validate(asUpdate, values));
    }

    [Fact]
    public void ValidCreateKeepsEachDataValueAsItsColumnFamilyType()
    {
        var outcome = AssertValid(RecordValidator.ValidateCreate(Form.Index, Pairs(
            ("LastName", Str("Smith")),
            ("Zip", Str("")),
            ("Age", Num(42)),
            ("Ill", Bool(true)),
            ("Outcome", Num(2)),
            ("Sex", Str("Female")),
            ("DateofInterview", Str("2012-06-30")),
            ("FeverTemp", Num(98.6)),
            (RequiredField, Str("present")),
            ("StateIDNumber", Str("123")),
            ("Heading", Str("x")),
            ("Coordinates", Bool(false)),
            ("RecStatus", Num(1)))));

        Assert.Equal(
            new[] { "Age", "DateofInterview", "FeverTemp", "Ill", "LastName", "Outcome", RequiredField, "Sex", "Zip" },
            SortedKeys(outcome));
        Assert.Equal("Smith", Assert.IsType<string>(outcome.Values["LastName"]));
        Assert.Null(outcome.Values["Zip"]);
        Assert.Equal(42.0, Assert.IsType<double>(outcome.Values["Age"]));
        Assert.True(Assert.IsType<bool>(outcome.Values["Ill"]));
        Assert.Equal((short)2, Assert.IsType<short>(outcome.Values["Outcome"]));
        Assert.Equal("Female", Assert.IsType<string>(outcome.Values["Sex"]));
        var interview = Assert.IsType<DateTime>(outcome.Values["DateofInterview"]);
        Assert.Equal(new DateTime(2012, 6, 30), interview);
        Assert.Equal(TimeSpan.Zero, interview.TimeOfDay);
        Assert.Equal(98.6, Assert.IsType<double>(outcome.Values["FeverTemp"]));
        Assert.Equal("present", Assert.IsType<string>(outcome.Values[RequiredField]));
    }

    // Absent keys never appear, because the store leaves them unchanged on an update.
    [Fact]
    public void ValidUpdateKeepsExactlyTheSuppliedDataKeys()
    {
        var stored = Stored(
            ("LastName", "Jones"), ("Zip", "12345"), ("Age", 41.0), ("Ill", false), ("Outcome", 1),
            ("DateofInterview", "2012-01-02"), (RequiredField, "kept"));

        var outcome = AssertValid(RecordValidator.ValidateUpdate(Form.Index, Pairs(
            ("LastName", Str("Smith")),
            ("Age", Num(30)),
            ("Ill", Null()),
            ("StateIDNumber", Str("9")),
            ("Heading", Str("x"))), stored));

        Assert.Equal(new[] { "Age", "Ill", "LastName" }, SortedKeys(outcome));
        Assert.Equal("Smith", Assert.IsType<string>(outcome.Values["LastName"]));
        Assert.Equal(30.0, Assert.IsType<double>(outcome.Values["Age"]));
        Assert.Null(outcome.Values["Ill"]);
    }

    private static ValidationOutcome Validate(bool asUpdate, IReadOnlyList<KeyValuePair<string, JsonInput>> values) =>
        asUpdate
            ? RecordValidator.ValidateUpdate(Form.Index, values, Stored((RequiredField, "kept"), ("LastName", "Jones")))
            : RecordValidator.ValidateCreate(Form.Index, values);

    private static ValidationOutcome AssertValid(ValidationOutcome outcome)
    {
        Assert.True(
            outcome.IsValid,
            $"Expected a valid outcome, got {outcome.Code}: "
            + string.Join("; ", outcome.Errors.Select(error => $"{error.Key} [{string.Join(" | ", error.Messages)}]")));
        Assert.Null(outcome.Code);
        Assert.Empty(outcome.Errors);
        return outcome;
    }

    private static IReadOnlyList<string> ErrorsFor(ValidationOutcome outcome, string key) =>
        Assert.Single(outcome.Errors, error => error.Key == key).Messages;

    private static IEnumerable<string> SortedKeys(ValidationOutcome outcome) =>
        outcome.Values.Keys.Order(StringComparer.Ordinal);

    private static JsonInput Null() => JsonInput.Null;

    private static JsonInput Str(string value) => JsonInput.FromString(value);

    private static JsonInput Num(double value, string? raw = null) =>
        JsonInput.FromNumber(value, raw ?? value.ToString("R", CultureInfo.InvariantCulture));

    private static JsonInput Bool(bool value) => JsonInput.FromBoolean(value);

    // Reduces one raw JSON token to the JsonInput the API's body reader would build from it. Theory rows carry
    // tokens because a string is serialisable where a JsonInput is not, so every row is discovered and run alone.
    private static JsonInput Json(string token)
    {
        switch (token)
        {
            case "null":
                return JsonInput.Null;
            case "true":
            case "false":
                return JsonInput.FromBoolean(token == "true");
        }

        if (token.Length >= 2 && token[0] == '"' && token[^1] == '"')
        {
            return JsonInput.FromString(token[1..^1], token);
        }

        if (token.StartsWith('{'))
        {
            return JsonInput.Object(token);
        }

        if (token.StartsWith('['))
        {
            return JsonInput.Array(token);
        }

        // A token beyond the double range parses to an infinity, which FromNumber records as no finite number.
        if (!double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
        {
            throw new ArgumentException($"'{token}' is not a JSON token this fixture can reduce.", nameof(token));
        }

        return JsonInput.FromNumber(number, token);
    }

    private static IReadOnlyList<KeyValuePair<string, JsonInput>> Pairs(
        params (string Key, JsonInput Value)[] entries) =>
        entries.Select(entry => KeyValuePair.Create(entry.Key, entry.Value)).ToArray();

    private static IReadOnlyList<KeyValuePair<string, JsonInput>> WithRequired(
        params (string Key, JsonInput Value)[] entries) =>
        Pairs([.. entries, (RequiredField, Str("present"))]);

    // Each entry is "Name=token".
    private static IReadOnlyList<KeyValuePair<string, JsonInput>> Entries(string[] entries) =>
        entries
            .Select(entry =>
            {
                var at = entry.IndexOf('=', StringComparison.Ordinal);
                return KeyValuePair.Create(entry[..at], Json(entry[(at + 1)..]));
            })
            .ToArray();

    // A stored record holds DTO scalars in stored casing, as the store's reads return them.
    private static RecordDto Stored(params (string Name, object? Value)[] values) =>
        new(
            "6f1d2c3b-4a59-4e8f-9b7a-0c1d2e3f4a5b",
            1,
            1,
            1,
            1,
            values.ToDictionary(value => value.Name, value => value.Value, StringComparer.Ordinal));

    private static XElement LoadResx()
    {
        var path = Path.Combine(RepositoryRoot.Find(), "Epi.Core", "SharedStrings.resx");
        return XDocument.Load(path).Root
            ?? throw new InvalidOperationException($"'{path}' has no root element.");
    }

    private static string ResxValue(string key)
    {
        var data = Assert.Single(ResxRoot.Value.Elements("data"), element => (string?)element.Attribute("name") == key);
        var value = data.Element("value");
        Assert.NotNull(value);
        return value.Value;
    }

    private static (FormIndex Index, FormDefinition Definition) BuildForm()
    {
        const int pageA = 10;
        const int pageB = 11;

        PageDef[] pages =
        [
            new(pageA, "Page 1", 0,
            [
                Field("Heading", FieldType.Label, "Case details", 1, pageA),
                Field("Contact", FieldType.Group, "Contact", 2, pageA),
                Field("LastName", FieldType.Text, "Patient's Name", 3, pageA, Rules(maxLength: 4000)),
                Field(
                    "PhoneNumber", FieldType.Text, "Phone Number", 4, pageA,
                    Rules(maxLength: 20, pattern: "###-###-####")),
                Field("Zip", FieldType.Text, "Zip", 5, pageA, Rules(maxLength: 5)),
                Field("Age", FieldType.Number, "Age", 6, pageA, Rules(lower: 0.0, upper: 120.0, pattern: "###")),
                Field("UseDays", FieldType.Number, "Use in days", 7, pageA, Rules(lower: 1.0, pattern: "###")),
                Field("BigNumber", FieldType.Number, "Big number", 8, pageA, Rules(pattern: "None")),
                Field(
                    "StateIDNumber", FieldType.Text, "State ID Number", 9, pageA,
                    Rules(readOnly: true, maxLength: 3)),
                Field("Ill", FieldType.Checkbox, "Ill", 10, pageA),
                Field(
                    "Outcome", FieldType.Option, "Outcome", 11, pageA,
                    options:
                    [
                        new FieldOption(0, "Recovered"),
                        new FieldOption(1, "Hospitalised"),
                        new FieldOption(2, "Died"),
                    ]),
                Field(
                    "Sex", FieldType.LegalValues, "Sex", 12, pageA, Rules(maxLength: 255),
                    [new FieldOption("Male", "Male"), new FieldOption("Female", "Female")]),
                Field("Coordinates", FieldType.Unsupported, "Coordinates", 13, pageA, unsupportedType: "Yes/No"),
                Field("", FieldType.Unsupported, null, 14, pageA, unsupportedType: "Text"),
                Field(" \t ", FieldType.Unsupported, null, 15, pageA, unsupportedType: "Text"),
            ]),
            new(pageB, "Page 2", 1,
            [
                Field(
                    "DateofInterview", FieldType.Date, "Date of Interview", 1, pageB,
                    Rules(lower: "2011-01-15", upper: "2012-12-31", pattern: "MM-DD-YYYY")),
                Field(
                    "FeverTemp", FieldType.Number, "Highest fever temp", 2, pageB,
                    Rules(lower: 80.0, upper: 110.0, pattern: "###.#")),
                Field("Temperature", FieldType.Number, "Temperature", 3, pageB, Rules(pattern: "###.#")),
                Field(
                    "OnsetDate", FieldType.Date, "Onset Date", 4, pageB,
                    Rules(lower: "2011-01-15", pattern: "MM-DD-YYYY")),
                Field("BirthDate", FieldType.Date, "Birth Date", 5, pageB, Rules(pattern: "MM-DD-YYYY")),
                Field(RequiredField, FieldType.Text, null, 6, pageB, Rules(required: true, maxLength: 10)),
            ]),
        ];

        string[] gridColumns =
            ["LastName", "PhoneNumber", "Zip", "Age", "UseDays", "BigNumber", "StateIDNumber", "Ill"];
        var definition = new FormDefinition(99, "ValidationForm", pages, gridColumns, Array.Empty<Diagnostic>());
        return (new FormIndex(definition), definition);
    }

    private static FormIndex BuildRequiredForm()
    {
        // The definition is in position order, which is deliberately not page id order.
        const int intakePage = 20;
        const int followUpPage = 10;

        PageDef[] pages =
        [
            new(intakePage, "Intake", 0,
            [
                Field("ParticipantName", FieldType.Text, null, 3, intakePage, Rules(required: true)),
                Field("Notes", FieldType.Text, "Notes", 5, intakePage),
                Field("ParticipantAge", FieldType.Number, "Age at visit", 9, intakePage, Rules(required: true)),
            ]),
            new(followUpPage, "Follow-up", 1,
            [
                Field("VisitDate", FieldType.Date, "Visit date", 1, followUpPage, Rules(required: true)),
                Field("Consent", FieldType.Checkbox, "Consent received", 6, followUpPage, Rules(required: true)),
            ]),
        ];

        string[] gridColumns = ["ParticipantName", "Notes", "ParticipantAge", "VisitDate", "Consent"];
        var definition = new FormDefinition(100, "RequiredValidationForm", pages, gridColumns, []);
        return new FormIndex(definition);
    }

    private static FieldDef Field(
        string name,
        FieldType type,
        string? prompt,
        int tabIndex,
        int pageId,
        FieldValidation? validation = null,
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
            validation ?? Rules(),
            options);

    private static FieldValidation Rules(
        bool required = false,
        bool readOnly = false,
        int? maxLength = null,
        object? lower = null,
        object? upper = null,
        string? pattern = null) =>
        new(required, readOnly, maxLength, lower, upper, pattern);
}
