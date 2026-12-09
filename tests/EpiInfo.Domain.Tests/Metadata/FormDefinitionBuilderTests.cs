using System.Globalization;
using EpiInfo.Domain.Contracts;
using EpiInfo.Domain.Metadata;
using Xunit;

namespace EpiInfo.Domain.Tests.Metadata;

/// <summary>
/// Tests for <see cref="FormDefinitionBuilder"/>, the one production constructor of <see cref="FormDefinition"/>:
/// page and field order, system rows, grid columns, field flags, the effective maximum length, the normalisation
/// of bounds and patterns, option lists, and the pattern and date-format helpers.
/// </summary>
/// <remarks>
/// Every input is synthetic: nothing is read from disk or a database. Where a case mirrors a seeded field of
/// <c>testdata/sql/03_forms.sql</c> or a seeded column of <c>testdata/sql/05_data_tables.sql</c>, a comment names
/// it as a single example. Type mapping itself is the subject of <see cref="FieldTypeMapperTests"/>; here the type
/// names only set up the rows the builder orders and normalises.
/// </remarks>
public sealed class FormDefinitionBuilderTests
{
    private const int ViewId = 7;
    private const string FormName = "Synth";
    private const int FirstPageId = 11;
    private const int SecondPageId = 12;
    private const string Probe = "Probe";

    private static readonly string[] SystemNames = ["UniqueKey", "RecStatus", "GlobalRecordId"];

    [Fact]
    public void PagesComeOutInPositionOrderWithTheirMembersCopied()
    {
        var definition = Build(OrderingFixture()).Definition;

        Assert.Equal(new[] { FirstPageId, SecondPageId }, definition.Pages.Select(page => page.PageId));
        Assert.Equal(new[] { "First", "Second" }, definition.Pages.Select(page => page.Name));
        Assert.Equal(new[] { 0, 1 }, definition.Pages.Select(page => page.Position));
    }

    [Fact]
    public void EachPageListsEveryFieldOfItsPageInTabIndexOrder()
    {
        var definition = Build(OrderingFixture()).Definition;

        Assert.Equal(
            new[] { "Heading", "A", "G1", "B", "YN", "C", "Enc", "D", "Gone" },
            definition.Pages[0].Fields.Select(field => field.Name));
        Assert.Equal(
            new[] { "E", "F", "G", "H", "I", "J" },
            definition.Pages[1].Fields.Select(field => field.Name));
        Assert.All(
            definition.Pages,
            page => Assert.All(page.Fields, field => Assert.Equal(page.PageId, field.PageId)));
    }

    [Fact]
    public void SystemRowsAreLeftOutOfEveryPage()
    {
        var fixture = OrderingFixture();
        var fields = AllFields(Build(fixture).Definition);

        Assert.DoesNotContain(fields, field => SystemNames.Contains(field.Name, StringComparer.OrdinalIgnoreCase));
        Assert.Equal(fixture.Count(row => !SystemNames.Contains(row.Name, StringComparer.Ordinal)), fields.Count);
        Assert.Equal(15, fields.Count);
    }

    [Fact]
    public void GridColumnsAreTheFirstEightDataFieldsInPageThenTabOrder()
    {
        var definition = Build(OrderingFixture()).Definition;

        // Heading, G1, YN, Enc and Gone are not data fields; I and J come after the eighth.
        Assert.Equal(new[] { "A", "B", "C", "D", "E", "F", "G", "H" }, definition.GridColumns);
    }

    [Fact]
    public void GridColumnsListEveryDataFieldOfASmallForm()
    {
        var definition = Build(
            Field("OnSecond", "Number", tabIndex: 1, pageId: SecondPageId, column: Col("float", null)),
            Field("Title", "Label/Title", tabIndex: 1, column: PhysicalColumn.NotApplicable),
            Field("OnFirst", tabIndex: 2)).Definition;

        Assert.Equal(new[] { "OnFirst", "OnSecond" }, definition.GridColumns);
    }

    [Fact]
    public void GridColumnsAreEmptyWhenTheFormHasOnlyLabelsAndGroups()
    {
        var definition = Build(
            Field("Title", "Label/Title", tabIndex: 1, column: PhysicalColumn.NotApplicable),
            Field("Section", "Group", tabIndex: 2, column: PhysicalColumn.NotApplicable, list: "Title")).Definition;

        Assert.NotNull(definition.GridColumns);
        Assert.Empty(definition.GridColumns);
    }

    [Fact]
    public void DefinitionCarriesTheViewAndAnEmptyCheckCodeList()
    {
        var definition = Build(OrderingFixture()).Definition;

        Assert.Equal(ViewId, definition.ViewId);
        Assert.Equal(FormName, definition.Name);
        Assert.NotNull(definition.UnsupportedCheckCode);
        Assert.Empty(definition.UnsupportedCheckCode);
    }

    [Theory]
    [InlineData("YN", "Yes/No")]
    [InlineData("Enc", "Text")]
    [InlineData("Gone", "Text")]
    public void UnsupportedFieldsNameTheirMetaFieldTypesName(string name, string unsupportedType)
    {
        var field = FieldNamed(Build(OrderingFixture()).Definition, name);

        Assert.Equal(FieldType.Unsupported, field.FieldType);
        Assert.True(field.Unsupported);
        Assert.Equal(unsupportedType, field.UnsupportedType);
    }

    [Fact]
    public void UnsupportedFlagAndTypeFollowTheFieldTypeOnEveryField()
    {
        var fields = AllFields(Build(OrderingFixture()).Definition);

        Assert.All(fields, field =>
        {
            Assert.Equal(field.FieldType == FieldType.Unsupported, field.Unsupported);
            Assert.Equal(!field.Unsupported, field.UnsupportedType is null);
        });
        Assert.Equal(
            new[] { "YN", "Enc", "Gone" },
            fields.Where(field => field.Unsupported).Select(field => field.Name));
    }

    [Fact]
    public void NameTabIndexPageAndPromptAreCopiedFromTheRow()
    {
        var fixture = OrderingFixture();
        var definition = Build(fixture).Definition;

        foreach (var row in fixture.Where(row => row.PageId is not null))
        {
            var field = FieldNamed(definition, row.Name);
            Assert.Equal(row.TabIndex, field.TabIndex);
            Assert.Equal(row.PageId, field.PageId);
            Assert.Equal(row.PromptText, field.Prompt);
        }

        Assert.Equal("A prompt", FieldNamed(definition, "A").Prompt);
        Assert.Null(FieldNamed(definition, "H").Prompt);
    }

    [Fact]
    public void RequiredAndReadOnlyAreCopiedFromTheRow()
    {
        var fields = AllFields(Build(OrderingFixture()).Definition);

        // C mirrors the seeded read-only CaseReport ReportedToCDCDate.
        Assert.Equal(new[] { "A" }, fields.Where(field => field.Validation.Required).Select(field => field.Name));
        Assert.Equal(new[] { "C" }, fields.Where(field => field.Validation.ReadOnly).Select(field => field.Name));
    }

    /// <summary>
    /// The effective maximum length: a field type, the column's <c>sys.types</c> name and character capacity (-1
    /// for an unbounded column), the metadata <c>MaxLength</c>, the expected field type and the expected length.
    /// </summary>
    public static TheoryData<string, string, int?, int?, FieldType, int?> EffectiveMaxLengths => new()
    {
        { "Text", "nvarchar", 4000, 5, FieldType.Text, 5 },               // seeded CaseReport Zip
        { "Phone Number", "nvarchar", 20, null, FieldType.Text, 20 },    // seeded CaseReport PhoneNumber
        { "Text", "nvarchar", 20, 0, FieldType.Text, 20 },
        { "Text", "nvarchar", 20, 50, FieldType.Text, 20 },
        { "Text", "nchar", 10, 4, FieldType.Text, 4 },
        { "Text", "nchar", 10, null, FieldType.Text, 10 },
        { "Text", "char", 8, 12, FieldType.Text, 8 },
        { "Text", "varchar", 30, null, FieldType.Text, 30 },
        { "Legal Values", "nvarchar", 255, null, FieldType.LegalValues, 255 },
        { "Text", "nvarchar", -1, 100, FieldType.Text, 100 },            // nvarchar(max)
        { "Text", "nvarchar", -1, null, FieldType.Text, null },          // nvarchar(max)
        { "Multiline", "ntext", -1, 200, FieldType.Multiline, 200 },
        { "Multiline", "ntext", -1, null, FieldType.Multiline, null },
        { "Number", "float", null, 5, FieldType.Number, null },
        { "Date", "datetime", null, 5, FieldType.Date, null },
        { "Checkbox", "bit", null, 5, FieldType.Checkbox, null },
        { "Option", "smallint", null, 5, FieldType.Option, null },
    };

    [Theory]
    [MemberData(nameof(EffectiveMaxLengths))]
    public void MaxLengthIsTheEffectiveLengthOfTheMetadataAndTheColumn(
        string typeName, string sqlType, int? capacity, int? metadataMaxLength, FieldType expectedType, int? expected)
    {
        var field = BuildSingle(Field(Probe, typeName, column: Col(sqlType, capacity), maxLength: metadataMaxLength));

        Assert.Equal(expectedType, field.FieldType);
        Assert.Equal(expected, field.Validation.MaxLength);
    }

    [Theory]
    [InlineData("Number", "")]
    [InlineData("Number", null)]
    [InlineData("Date", "")]
    [InlineData("Date", null)]
    [InlineData("Text", "")]
    [InlineData("Text", null)]
    public void EmptyBoundsAndPatternsBecomeNull(string typeName, string? empty)
    {
        var result = Build(
            Field(Probe, typeName, column: ColumnFor(typeName), lower: empty, upper: empty, pattern: empty));
        var validation = FieldNamed(result.Definition, Probe).Validation;

        Assert.Null(validation.Lower);
        Assert.Null(validation.Upper);
        Assert.Null(validation.Pattern);
        Assert.DoesNotContain(result.Notes, note => note.Field == Probe);
    }

    [Fact]
    public void EmptyBoundsBesideAPatternBecomeNullAndThePatternIsKept()
    {
        // Mirrors the seeded CaseReport AntibioticUseDays: '' bounds with the pattern ###.
        var validation = BuildSingle(
            Field(Probe, "Number", column: ColumnFor("Number"), lower: "", upper: "", pattern: "###")).Validation;

        Assert.Null(validation.Lower);
        Assert.Null(validation.Upper);
        Assert.Equal("###", validation.Pattern);
    }

    [Fact]
    public void NonePatternOnANumberFieldIsKept()
    {
        var validation = BuildSingle(Field(Probe, "Number", column: ColumnFor("Number"), pattern: "None")).Validation;

        Assert.Equal("None", validation.Pattern);
    }

    [Theory]
    [InlineData("0", "120", 0d, 120d)]       // seeded CaseReport Age
    [InlineData("80", "110", 80d, 110d)]     // seeded FoodHistory FeverTemp
    [InlineData("-2.5", "98.25", -2.5d, 98.25d)]
    public void NumberBoundsParseAsDoublesWithTheInvariantCulture(
        string lower, string upper, double expectedLower, double expectedUpper)
    {
        var validation = BuildSingle(Field(Probe, "Number", column: ColumnFor("Number"), lower: lower, upper: upper))
            .Validation;

        Assert.Equal(expectedLower, Assert.IsType<double>(validation.Lower));
        Assert.Equal(expectedUpper, Assert.IsType<double>(validation.Upper));
    }

    [Fact]
    public void NumberBoundsIgnoreTheCurrentCulture()
    {
        var original = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
        try
        {
            // Under de-DE the decimal separator is ',' and '.' groups thousands, so a culture-sensitive parse
            // would reject or misread 98.5; the precondition keeps the test meaningful.
            Assert.Equal(",", CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator);

            var validation = BuildSingle(
                Field(Probe, "Number", column: ColumnFor("Number"), lower: "98.5", upper: "110")).Validation;

            Assert.Equal(98.5, Assert.IsType<double>(validation.Lower));
            Assert.Equal(110d, Assert.IsType<double>(validation.Upper));
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    // The first row mirrors the seeded FoodHistory DateofInterview.
    [Theory]
    [InlineData("MM-DD-YYYY", "01-15-2011", "12-31-2012", "2011-01-15", "2012-12-31")]
    [InlineData("DD-MM-YYYY", "15-01-2011", "31-12-2012", "2011-01-15", "2012-12-31")]
    [InlineData("YYYY-MM-DD", "2011-01-15", "2012-12-31", "2011-01-15", "2012-12-31")]
    public void DateBoundsParseExactlyWithTheFieldPatternIntoIsoStrings(
        string pattern, string lower, string upper, string expectedLower, string expectedUpper)
    {
        var validation = BuildSingle(
            Field(Probe, "Date", column: ColumnFor("Date"), lower: lower, upper: upper, pattern: pattern)).Validation;

        Assert.Equal(expectedLower, Assert.IsType<string>(validation.Lower));
        Assert.Equal(expectedUpper, Assert.IsType<string>(validation.Upper));
        Assert.Equal(pattern, validation.Pattern);
    }

    /// <summary>
    /// A bound that does not parse: the field type, its pattern, the raw lower and upper bounds, and the expected
    /// normalised lower and upper bounds. Exactly one of the two bounds is unparseable.
    /// </summary>
    public static TheoryData<string, string?, string?, string?, object?, object?> UnparseableBounds => new()
    {
        { "Date", "MM-DD-YYYY", "13-45-2011", "12-31-2012", null, "2012-12-31" },
        // No ISO fallback: legacy DateField.GetRange parses a bound only with the field's pattern.
        { "Date", "MM-DD-YYYY", "2011-01-15", "12-31-2012", null, "2012-12-31" },
        { "Date", "MM-DD-YYYY", "01-15-2011", "2012-12-31", "2011-01-15", null },
        { "Number", "###", "abc", "120", null, 120d },
        { "Number", "###", "0", "abc", 0d, null },
    };

    [Theory]
    [MemberData(nameof(UnparseableBounds))]
    public void UnparseableBoundsBecomeNullAndAreNotedWithoutTouchingTheOtherBound(
        string typeName, string? pattern, string? lower, string? upper, object? expectedLower, object? expectedUpper)
    {
        var result = Build(
            Field(Probe, typeName, column: ColumnFor(typeName), lower: lower, upper: upper, pattern: pattern));
        var validation = FieldNamed(result.Definition, Probe).Validation;

        Assert.Equal(expectedLower, validation.Lower);
        Assert.Equal(expectedUpper, validation.Upper);

        var note = Assert.Single(result.Notes, entry => entry.Field == Probe);
        Assert.Equal("Seeded schema", note.Section);
        Assert.Equal(FormName, note.Form);
    }

    [Theory]
    [InlineData("Number", "0", "120", "###")]                        // seeded CaseReport Age
    [InlineData("Number", "80", "110", "###.#")]                     // seeded FoodHistory FeverTemp
    [InlineData("Number", null, null, "None")]
    [InlineData("Text", null, null, "###-###-####")]                 // seeded CaseReport PhoneNumber
    [InlineData("Date", "01-15-2011", "12-31-2012", "MM-DD-YYYY")]   // seeded FoodHistory DateofInterview
    public void ValidBoundsAndEnforcedPatternsAddNoNote(string typeName, string? lower, string? upper, string pattern)
    {
        var result = Build(
            Field(Probe, typeName, column: ColumnFor(typeName), lower: lower, upper: upper, pattern: pattern));

        Assert.Equal(pattern, FieldNamed(result.Definition, Probe).Validation.Pattern);
        Assert.DoesNotContain(result.Notes, note => note.Field == Probe);
    }

    [Fact]
    public void AnUnenforcedPatternIsKeptAndNoted()
    {
        var result = Build(Field(Probe, "Number", column: ColumnFor("Number"), pattern: "#.#.#"));

        Assert.Equal("#.#.#", FieldNamed(result.Definition, Probe).Validation.Pattern);
        var note = Assert.Single(result.Notes, entry => entry.Field == Probe);
        Assert.Equal(MetadataNote.SeededSchema, note.Section);
        Assert.Equal(FormName, note.Form);
    }

    [Theory]
    [InlineData("Red,Green,Blue||x", new[] { "Red", "Green", "Blue" })]
    [InlineData("No,Yes", new[] { "No", "Yes" })]
    public void OptionListIsSplitUpToTheDoubleBarWithZeroBasedIntegerValues(string list, string[] labels)
    {
        var field = BuildSingle(Field(Probe, "Option", column: Col("smallint", null), list: list));

        Assert.Equal(FieldType.Option, field.FieldType);
        var options = field.Options;
        Assert.NotNull(options);
        Assert.Equal(labels, options.Select(option => option.Label));
        Assert.Equal(Enumerable.Range(0, labels.Length), options.Select(option => Assert.IsType<int>(option.Value)));
    }

    [Fact]
    public void LegalValuesAreTheCodeTableTextsInTheOrderGiven()
    {
        string[] texts = ["Zeta", "Alpha", "Mid"];
        var field = BuildSingle(Field(
            Probe,
            "Legal Values",
            column: Col("nvarchar", 255),
            sourceTableName: "codeProbe",
            textColumnName: "probe",
            codeList: texts));

        Assert.Equal(FieldType.LegalValues, field.FieldType);
        var options = field.Options;
        Assert.NotNull(options);
        Assert.Equal(texts, options.Select(option => option.Label));
        Assert.Equal(texts, options.Select(option => Assert.IsType<string>(option.Value)));
    }

    [Fact]
    public void CommentLegalIsTextWithoutOptions()
    {
        // C-20: Comment Legal has no alias, so its character column makes it text, and its code table is not used.
        var field = BuildSingle(Field(
            "Sex",
            "Comment Legal",
            column: Col("nvarchar", 255),
            sourceTableName: "codeSex",
            textColumnName: "sex",
            codeList: ["1", "2"]));

        Assert.Equal(FieldType.Text, field.FieldType);
        Assert.Null(field.Options);
        Assert.False(field.Unsupported);
        Assert.Null(field.UnsupportedType);
    }

    [Fact]
    public void OnlyOptionAndLegalValuesFieldsCarryOptions()
    {
        var definition = Build(OrderingFixture()).Definition;

        // Every other type has none, the group G1 with its member List and the unsupported fields included.
        Assert.Equal(
            new[] { "E", "G" },
            AllFields(definition).Where(field => field.Options is not null).Select(field => field.Name));
        Assert.Null(FieldNamed(definition, "G1").Options);
    }

    [Theory]
    [InlineData(FieldType.Number, "###", PatternKind.NumberDigits)]
    [InlineData(FieldType.Number, "###.#", PatternKind.NumberDigits)]
    [InlineData(FieldType.Number, "None", PatternKind.NumberNoneLimit)]
    [InlineData(FieldType.Text, "###-###-####", PatternKind.TextDigits)]
    [InlineData(FieldType.Date, "MM-DD-YYYY", PatternKind.DateParts)]
    [InlineData(FieldType.Date, "DD-MM-YYYY", PatternKind.DateParts)]
    [InlineData(FieldType.Date, "YYYY-MM-DD", PatternKind.DateParts)]
    [InlineData(FieldType.Number, null, PatternKind.None)]
    [InlineData(FieldType.Text, null, PatternKind.None)]
    [InlineData(FieldType.Date, null, PatternKind.None)]
    [InlineData(FieldType.Number, "#.#.#", PatternKind.Unenforced)]
    [InlineData(FieldType.Number, "##a#", PatternKind.Unenforced)]
    public void ClassifyPatternDecidesHowAPatternIsEnforced(FieldType type, string? pattern, PatternKind expected)
    {
        Assert.Equal(expected, FormDefinitionBuilder.ClassifyPattern(type, pattern));
    }

    // The builder returns legacy DateField.GetRange's own conversion, which writes each '-' as the quoted literal
    // '-' before turning Y into y and D into d. The quoted form formats and parses exactly as the bare one.
    [Theory]
    [InlineData("MM-DD-YYYY", "MM'-'dd'-'yyyy")]
    [InlineData("DD-MM-YYYY", "dd'-'MM'-'yyyy")]
    [InlineData("YYYY-MM-DD", "yyyy'-'MM'-'dd")]
    [InlineData(null, "yyyy-MM-dd")]
    [InlineData("", "yyyy-MM-dd")]
    public void LegacyDateFormatConvertsThePatternAsLegacyDoes(string? pattern, string expected)
    {
        Assert.Equal(expected, FormDefinitionBuilder.LegacyDateFormat(pattern));
    }

    [Theory]
    [InlineData("MM-DD-YYYY", "01-15-2011")]   // the seeded range-message form of FoodHistory DateofInterview
    [InlineData("DD-MM-YYYY", "15-01-2011")]
    [InlineData("YYYY-MM-DD", "2011-01-15")]
    [InlineData(null, "2011-01-15")]
    public void LegacyDateFormatWritesADateInTheFieldPattern(string? pattern, string expected)
    {
        var format = FormDefinitionBuilder.LegacyDateFormat(pattern);

        Assert.Equal(expected, new DateTime(2011, 1, 15).ToString(format, CultureInfo.InvariantCulture));
    }

    // The fixture of the ordering tests, supplied out of tab order with the system rows interleaved. In tab order
    // the first page holds Heading, A, G1, B, YN, C, Enc, D, Gone and the second page E, F, G, H, I, J.
    private static RawField[] OrderingFixture() =>
    [
        Field("J", tabIndex: 6, pageId: SecondPageId),
        Field("D", "Checkbox", tabIndex: 8, column: Col("bit", null)),
        SystemRow("UniqueKey"),
        Field("G", "Option", tabIndex: 3, pageId: SecondPageId, column: Col("smallint", null), list: "No,Yes"),
        Field("Heading", "Label/Title", tabIndex: 1, column: PhysicalColumn.NotApplicable),
        Field("Gone", tabIndex: 9, column: PhysicalColumn.Missing),
        Field(
            "E",
            "Legal Values",
            tabIndex: 1,
            pageId: SecondPageId,
            column: Col("nvarchar", 255),
            sourceTableName: "codeE",
            textColumnName: "e",
            codeList: ["x", "y"]),
        Field("C", "Date", tabIndex: 6, column: Col("datetime", null), isReadOnly: true, pattern: "MM-DD-YYYY"),
        SystemRow("RecStatus"),
        Field("I", "Number", tabIndex: 5, pageId: SecondPageId, column: Col("float", null)),
        Field("A", tabIndex: 2, isRequired: true),
        Field("YN", "Yes/No", tabIndex: 5, column: Col("tinyint", null)),
        Field("F", "Multiline", tabIndex: 2, pageId: SecondPageId, column: Ntext),
        Field("G1", "Group", tabIndex: 3, column: PhysicalColumn.NotApplicable, list: "A,B"),
        Field("H", tabIndex: 4, pageId: SecondPageId) with { PromptText = null },
        SystemRow("GlobalRecordId"),
        Field("Enc", tabIndex: 7, isEncrypted: true),
        Field("B", "Number", tabIndex: 4, column: Col("float", null)),
    ];

    // A seeded system row: its type name is its own name, and it belongs to no page and no tab position.
    private static RawField SystemRow(string name) =>
        Field(name, name, tabIndex: null, pageId: null, column: PhysicalColumn.NotApplicable);

    // A metaFields row with the defaults of a resolved nvarchar(4000) text field on the first page; a resolved
    // column takes the field's name as its catalog spelling.
    private static RawField Field(
        string name,
        string typeName = "Text",
        int? tabIndex = 1,
        int? pageId = FirstPageId,
        PhysicalColumn? column = null,
        bool isRequired = false,
        bool isReadOnly = false,
        bool isEncrypted = false,
        int? maxLength = null,
        string? lower = null,
        string? upper = null,
        string? pattern = null,
        string? sourceTableName = null,
        string? textColumnName = null,
        bool sort = false,
        string? list = null,
        IReadOnlyList<string>? codeList = null,
        int fieldId = 1)
    {
        var resolved = column ?? Col("nvarchar", 4000);
        if (resolved.Status == ColumnStatus.Resolved && resolved.CatalogName is null)
        {
            resolved = resolved with { CatalogName = name };
        }

        return new RawField(
            fieldId,
            name,
            $"{name} prompt",
            tabIndex,
            pageId,
            typeName,
            isRequired,
            isReadOnly,
            isEncrypted,
            maxLength,
            lower,
            upper,
            pattern,
            sourceTableName,
            textColumnName,
            sort,
            list,
            resolved,
            codeList);
    }

    // A resolved column; capacity is in characters, -1 for an unbounded column and null for a non-character type.
    private static PhysicalColumn Col(string sqlType, int? capacity) =>
        new(ColumnStatus.Resolved, null, sqlType, capacity);

    private static PhysicalColumn Ntext => Col("ntext", -1);

    private static PhysicalColumn ColumnFor(string typeName) => typeName switch
    {
        "Number" => Col("float", null),
        "Date" => Col("datetime", null),
        _ => Col("nvarchar", 4000),
    };

    // The pages are supplied out of position order, so every test also exercises the page ordering.
    private static FormBuildResult Build(params RawField[] fields) =>
        FormDefinitionBuilder.Build(new RawFormMetadata(
            new RawView(ViewId, FormName),
            [new RawPage(SecondPageId, "Second", 1), new RawPage(FirstPageId, "First", 0)],
            fields));

    private static FieldDef BuildSingle(RawField field) => FieldNamed(Build(field).Definition, field.Name);

    private static List<FieldDef> AllFields(FormDefinition definition) =>
        definition.Pages.SelectMany(page => page.Fields).ToList();

    private static FieldDef FieldNamed(FormDefinition definition, string name) =>
        Assert.Single(AllFields(definition), field => field.Name == name);
}

