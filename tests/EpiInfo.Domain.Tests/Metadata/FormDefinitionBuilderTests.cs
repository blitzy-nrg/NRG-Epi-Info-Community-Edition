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
    public void NullTabIndexesComeLastAndEqualTabIndexesAreOrderedByFieldId()
    {
        var definition = Build(
            Field("LaterUntabbed", tabIndex: null, fieldId: 2),
            Field("LaterTabbed", tabIndex: int.MaxValue, fieldId: 5),
            Field("EarlierUntabbed", tabIndex: null, fieldId: 1),
            Field("FirstTab", tabIndex: 1, fieldId: 6),
            Field("EarlierTabbed", tabIndex: int.MaxValue, fieldId: 4)).Definition;

        var fields = definition.Pages[0].Fields;
        var expectedNames = new[] { "FirstTab", "EarlierTabbed", "LaterTabbed", "EarlierUntabbed", "LaterUntabbed" };
        var tabIndexes = fields.Select(field => field.TabIndex).ToArray();

        Assert.Equal(expectedNames, fields.Select(field => field.Name));
        Assert.Equal(new[] { 1, int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue }, tabIndexes);
        Assert.Equal(tabIndexes.Order(), tabIndexes);
        Assert.Equal(expectedNames, definition.GridColumns);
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

    [Theory]
    [InlineData(null, $"Field {Probe} of type Text has no page; it is left out of the definition.")]
    [InlineData(99, $"Field {Probe} names page 99, which the form does not have; it is left out of the definition.")]
    public void AnOrdinaryFieldWithoutAKnownPageIsLeftOutAndNotedUnlikeSystemRows(int? pageId, string message)
    {
        var result = Build(
            SystemRow("UniqueKey"),
            Field(Probe, pageId: pageId, column: PhysicalColumn.NotApplicable),
            SystemRow("RecStatus"),
            SystemRow("ForeignKey"),
            SystemRow("GlobalRecordId"));

        Assert.Empty(AllFields(result.Definition));
        Assert.Empty(result.Definition.GridColumns);
        Assert.Equal(new MetadataNote(MetadataNote.SeededSchema, FormName, Probe, message), Assert.Single(result.Notes));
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

    [Theory]
    [InlineData("pROBE", false)]
    [InlineData(Probe, false)]
    [InlineData("pROBE", true)]
    public void SharedNamesDemoteDataFieldsOnBothPages(string laterName, bool includeUnique)
    {
        const string uniqueName = "OtherField";
        var firstRow = Field(Probe, tabIndex: 2, fieldId: 1);
        var laterRow = Field(laterName, tabIndex: 1, pageId: SecondPageId, isRequired: true, fieldId: 2);
        var result = includeUnique
            ? Build(laterRow, firstRow, Field(uniqueName, tabIndex: 2, pageId: SecondPageId, fieldId: 3))
            : Build(laterRow, firstRow);
        var definition = result.Definition;
        var firstPage = definition.Pages[0];
        var secondPage = definition.Pages[1];
        var first = Assert.Single(firstPage.Fields);
        var later = Assert.Single(secondPage.Fields, field => field.Name == laterName);
        var index = AssertGridAndIndexAgree(definition);

        Assert.Equal(Probe, first.Name);
        Assert.All(new[] { first, later }, field =>
        {
            Assert.Equal(FieldType.Unsupported, field.FieldType);
            Assert.True(field.Unsupported);
            Assert.Equal("Text", field.UnsupportedType);
            Assert.Equal(new FieldValidation(false, false, null, null, null, null), field.Validation);
            Assert.Null(field.Options);
        });
        Assert.All(new[] { Probe, "pROBE", "PROBE" }, name =>
        {
            var resolution = index.Resolve(name);
            Assert.Equal(FieldClass.NonData, resolution.Class);
            Assert.Equal(Probe, resolution.StoredName);
            Assert.Same(first, resolution.Field);
            Assert.Same(firstPage, resolution.Page);
        });
        Assert.Equal(new FieldResolution(FieldClass.System, "RecStatus", null, null), index.Resolve("recstatus"));

        if (includeUnique)
        {
            var unique = Assert.Single(secondPage.Fields, field => field.Name == uniqueName);
            Assert.Equal(uniqueName, Assert.Single(definition.GridColumns));
            Assert.Same(unique, Assert.Single(index.DataFields));
            var resolution = index.Resolve("otherfield");
            Assert.Equal(FieldClass.Data, resolution.Class);
            Assert.Equal(uniqueName, resolution.StoredName);
            Assert.Same(unique, resolution.Field);
        }
        else
        {
            Assert.Empty(definition.GridColumns);
            Assert.Empty(index.DataFields);
        }

        MetadataNote[] expected =
        [
            new(MetadataNote.SeededSchema, FormName, Probe,
                $"Field '{Probe}' shares its name, ignoring case, with field '{laterName}'. The field is unsupported."),
            new(MetadataNote.SeededSchema, FormName, laterName,
                $"Field '{laterName}' shares its name, ignoring case, with field '{Probe}'. The field is unsupported."),
        ];
        Assert.Equal(expected, result.Notes.Where(note => note.Section == MetadataNote.SeededSchema));
        Assert.Contains(result.Notes, entry => entry.Section == MetadataNote.FieldTypes
            && entry.Message == "Text \u2192 unsupported");
    }

    [Theory]
    [InlineData("Code")]
    [InlineData("code")]
    [InlineData("CODE")]
    public void IndexRejectsSharedNamesEvenWhenTheDefinitionTypesBothRowsAsData(string suppliedName)
    {
        var validation = new FieldValidation(false, false, null, null, null, null);
        var first = new FieldDef("Code", FieldType.Text, null, 2, FirstPageId, false, null, validation, null);
        var later = new FieldDef("code", FieldType.Text, null, 1, SecondPageId, false, null, validation, null);
        var firstPage = new PageDef(FirstPageId, "First", 0, [first]);
        var secondPage = new PageDef(SecondPageId, "Second", 1, [later]);
        var definition = new FormDefinition(ViewId, FormName, [firstPage, secondPage], [], []);
        var index = new FormIndex(definition);

        var resolution = index.Resolve(suppliedName);
        Assert.Equal(FieldClass.NonData, resolution.Class);
        Assert.Equal("Code", resolution.StoredName);
        Assert.Same(first, resolution.Field);
        Assert.Same(firstPage, resolution.Page);
        Assert.Empty(index.DataFields);
    }

    [Theory]
    [InlineData("recstatus", FieldClass.System, "system name 'RecStatus'")]
    [InlineData("uniquekey", FieldClass.System, "system name 'UniqueKey'")]
    [InlineData("globalrecordid", FieldClass.System, "system name 'GlobalRecordId'")]
    [InlineData("fkey", FieldClass.System, "system name 'FKEY'")]
    [InlineData("", FieldClass.NonData, "blank name")]
    [InlineData(" \t ", FieldClass.NonData, "blank name")]
    public void ReservedAndBlankNamesDemoteOtherwiseSupportedDataFields(
        string name, FieldClass expectedClass, string reason)
    {
        var result = Build(Field(name));
        var definition = result.Definition;
        var field = FieldNamed(definition, name);
        var index = AssertGridAndIndexAgree(definition);

        Assert.Equal(FieldType.Unsupported, field.FieldType);
        Assert.True(field.Unsupported);
        Assert.Equal("Text", field.UnsupportedType);
        var resolution = index.Resolve(name);
        Assert.Equal(expectedClass, resolution.Class);
        if (expectedClass == FieldClass.NonData)
        {
            Assert.Equal(name, resolution.StoredName);
            Assert.Same(field, resolution.Field);
            Assert.Same(definition.Pages[0], resolution.Page);
            Assert.Equal(new FieldResolution(FieldClass.Unknown, " ", null, null), index.Resolve(" "));
        }

        Assert.Empty(definition.GridColumns);
        var note = Assert.Single(result.Notes, entry => entry.Section == MetadataNote.SeededSchema);
        Assert.Equal(name, note.Field);
        Assert.Contains(reason, note.Message, StringComparison.Ordinal);
        Assert.Contains("unsupported", note.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Label/Title", FieldType.Label)]
    [InlineData("Group", FieldType.Group)]
    [InlineData("Grid", FieldType.Unsupported)]
    public void SharedNamesAreNotedWithoutChangingNonDataTypes(string typeName, FieldType nonDataType)
    {
        var result = Build(
            Field("pROBE", tabIndex: 1, fieldId: 2),
            Field("PROBE", typeName, tabIndex: 3, column: PhysicalColumn.NotApplicable, fieldId: 3),
            Field(Probe, typeName, tabIndex: 2, column: PhysicalColumn.NotApplicable, fieldId: 1));
        var definition = result.Definition;
        var index = AssertGridAndIndexAgree(definition);

        Assert.Equal(nonDataType, FieldNamed(definition, Probe).FieldType);
        var first = FieldNamed(definition, "pROBE");
        Assert.Equal(FieldType.Unsupported, first.FieldType);
        Assert.Equal(nonDataType, FieldNamed(definition, "PROBE").FieldType);
        var resolution = index.Resolve(Probe);
        Assert.Equal(FieldClass.NonData, resolution.Class);
        Assert.Equal("pROBE", resolution.StoredName);
        Assert.Same(first, resolution.Field);
        Assert.Empty(definition.GridColumns);

        MetadataNote[] expected =
        [
            new(MetadataNote.SeededSchema, FormName, "pROBE",
                "Field 'pROBE' shares its name, ignoring case, with fields 'PROBE', 'Probe'. The field is unsupported."),
            new(MetadataNote.SeededSchema, FormName, Probe,
                "Field 'Probe' shares its name, ignoring case, with fields 'pROBE', 'PROBE'."),
            new(MetadataNote.SeededSchema, FormName, "PROBE",
                "Field 'PROBE' shares its name, ignoring case, with fields 'pROBE', 'Probe'."),
        ];
        Assert.Equal(expected, result.Notes.Where(note => note.Section == MetadataNote.SeededSchema));
    }

    private static FormIndex AssertGridAndIndexAgree(FormDefinition definition)
    {
        var index = new FormIndex(definition);
        Assert.Equal(AllFields(definition).Where(field => FieldTypeMapper.IsDataType(field.FieldType)), index.DataFields);
        Assert.All(definition.GridColumns, name => Assert.Equal(FieldClass.Data, index.Resolve(name).Class));
        return index;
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

    [Theory]
    [InlineData("Text", "int", "has SQL type int, which is incompatible with text")]
    [InlineData("Checkbox", "tinyint", "has SQL type tinyint, which is incompatible with checkbox")]
    [InlineData("Date", "smalldatetime", "has SQL type smalldatetime, which is incompatible with date")]
    [InlineData("Option", "bigint", "has SQL type bigint, which is incompatible with option")]
    [InlineData("Legal Values", "ntext", "has SQL type ntext, which is incompatible with legalValues")]
    [InlineData("Number", null, "has no catalog SQL type to map to number")]
    public void IncompatibleResolvedColumnIsNotedAndExcludedFromDataFields(
        string typeName, string? sqlType, string reason)
    {
        var column = new PhysicalColumn(ColumnStatus.Resolved, "pROBE", sqlType, null);
        var result = Build(Field(Probe, typeName, column: column));

        var field = FieldNamed(result.Definition, Probe);
        Assert.Equal(FieldType.Unsupported, field.FieldType);
        Assert.True(field.Unsupported);
        Assert.Equal(typeName, field.UnsupportedType);
        Assert.Empty(result.Definition.GridColumns);
        var index = new FormIndex(result.Definition);
        Assert.Empty(index.DataFields);
        Assert.Equal(FieldClass.NonData, index.Resolve(Probe).Class);
        var note = Assert.Single(result.Notes, entry => entry.Field == Probe);
        Assert.Equal(new MetadataNote(
            MetadataNote.SeededSchema, FormName, Probe, $"Column pROBE for Probe {reason}; the field is unsupported."),
            note);
    }

    [Theory]
    [InlineData(ColumnStatus.Missing, $"No column for {Probe} in its page table; the field is unsupported.")]
    [InlineData(ColumnStatus.Ambiguous, $"Column for {Probe} is ambiguous ignoring case; the field is unsupported.")]
    public void MissingOrAmbiguousColumnIsNotedOnTheField(ColumnStatus status, string message)
    {
        var result = Build(Field(Probe, column: new PhysicalColumn(status, null, null, null)));

        Assert.Equal(FieldType.Unsupported, FieldNamed(result.Definition, Probe).FieldType);
        Assert.Equal(
            new MetadataNote(MetadataNote.SeededSchema, FormName, Probe, message),
            Assert.Single(result.Notes, note => note.Section == MetadataNote.SeededSchema));
    }

    [Fact]
    public void APageWithoutATableIsNotedOnceRegardlessOfFieldCount()
    {
        var noPageTable = new PhysicalColumn(ColumnStatus.NoPageTable, null, null, null);
        var result = Build(
            Field("FirstField", column: noPageTable, fieldId: 1),
            Field("SecondField", column: noPageTable, fieldId: 2),
            Field("OtherPageField", pageId: SecondPageId, column: noPageTable, fieldId: 3));

        Assert.All(AllFields(result.Definition), field => Assert.Equal(FieldType.Unsupported, field.FieldType));
        Assert.Equal(
            new[]
            {
                new MetadataNote(MetadataNote.SeededSchema, FormName, null,
                    "Page table for page 11 (Synth11) not found; its data fields are unsupported."),
                new MetadataNote(MetadataNote.SeededSchema, FormName, null,
                    "Page table for page 12 (Synth12) not found; its data fields are unsupported."),
            },
            result.Notes.Where(note => note.Section == MetadataNote.SeededSchema));
    }

    [Theory]
    [InlineData("Number", "int", FieldType.Number, "float")]
    [InlineData("Text", "varchar", FieldType.Text, "nvarchar")]
    [InlineData("Multiline", "nvarchar", FieldType.Multiline, "ntext")]
    [InlineData("Date", "date", FieldType.Date, "datetime")]
    [InlineData("Option", "int", FieldType.Option, "smallint")]
    [InlineData("Legal Values", "char", FieldType.LegalValues, "nvarchar")]
    [InlineData("Fancy Widget", "varchar", FieldType.Text, "nvarchar")]
    [InlineData("Checkbox", "bit", FieldType.Checkbox, null)]
    [InlineData("Text", " NVARCHAR (MAX) ", FieldType.Text, null)]
    public void CompatibleColumnStaysSupportedAndIsNotedOnlyIfItDiffersFromLegacy(
        string typeName, string sqlType, FieldType expectedType, string? legacyType)
    {
        var result = Build(Field(Probe, typeName, column: Col(sqlType, null), list: "First", sort: true, codeList: ["A"]));

        Assert.Equal(expectedType, FieldNamed(result.Definition, Probe).FieldType);
        Assert.Equal(Probe, Assert.Single(result.Definition.GridColumns));
        if (legacyType is null)
        {
            Assert.DoesNotContain(result.Notes, entry => entry.Field == Probe);
        }
        else
        {
            var note = Assert.Single(result.Notes, entry => entry.Field == Probe);
            Assert.Equal(new MetadataNote(
                MetadataNote.SeededSchema, FormName, Probe,
                $"Column for Probe has SQL type {sqlType}, not the legacy type {legacyType}; the catalog type is used."),
                note);
        }
    }

    [Theory]
    [InlineData("PROBE", "shares its name, ignoring case, with field 'pROBE'", true)]
    [InlineData("recstatus", "is shadowed by system name 'RecStatus'", false)]
    [InlineData("firstsavelogonname", "is reserved as save-stamp name 'FirstSaveLogonName'", false)]
    [InlineData("firstsavetime", "is reserved as save-stamp name 'FirstSaveTime'", false)]
    [InlineData("lastsavelogonname", "is reserved as save-stamp name 'LastSaveLogonName'", false)]
    [InlineData("lastsavetime", "is reserved as save-stamp name 'LastSaveTime'", false)]
    [InlineData("", "has a blank name and cannot be addressed", false)]
    public void AlternateColumnNotesSayTheColumnIsNotUsedWhenTheFieldNameIsUnaddressable(
        string name, string problem, bool collides)
    {
        var result = Build(
            Field("pROBE", fieldId: 1),
            Field(name, pageId: SecondPageId, column: Col("varchar", 20), fieldId: 2));

        Assert.Equal(FieldType.Unsupported, FieldNamed(result.Definition, name).FieldType);
        Assert.DoesNotContain(name, result.Definition.GridColumns);
        Assert.Equal(collides ? FieldType.Unsupported : FieldType.Text, FieldNamed(result.Definition, "pROBE").FieldType);
        var expected = new List<MetadataNote>();
        if (collides)
        {
            expected.Add(new MetadataNote(MetadataNote.SeededSchema, FormName, "pROBE",
                "Field 'pROBE' shares its name, ignoring case, with field 'PROBE'. The field is unsupported."));
        }

        expected.Add(new MetadataNote(MetadataNote.SeededSchema, FormName, name,
            $"Column for {name} has SQL type varchar, not the legacy type nvarchar; "
            + "the field is unsupported, so the column is not used."));
        expected.Add(new MetadataNote(
            MetadataNote.SeededSchema, FormName, name, $"Field '{name}' {problem}. The field is unsupported."));
        Assert.Equal(expected, result.Notes.Where(note => note.Section == MetadataNote.SeededSchema));
    }

    [Fact]
    public void ColumnRuleAndTypeInventoryNotesAreScopedToTheForm()
    {
        var result = Build(
            Field("FirstCustom", "Custom Text", tabIndex: 1, fieldId: 1),
            Field("SecondCustom", "Custom Text", tabIndex: 2, fieldId: 2),
            Field("PlainText", tabIndex: 3, fieldId: 3),
            Field("Count", "Number", tabIndex: 4, column: Col("float", null), fieldId: 4));

        MetadataNote[] expected =
        [
            new(MetadataNote.FieldTypes, FormName, null, "Custom Text follows the column rule: text."),
            new(MetadataNote.FieldTypes, FormName, null, "Custom Text \u2192 text"),
            new(MetadataNote.FieldTypes, FormName, null, "Text \u2192 text"),
            new(MetadataNote.FieldTypes, FormName, null, "Number \u2192 number"),
        ];
        Assert.Equal(expected, result.Notes);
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

    [Theory]
    [InlineData("Label/Title", FieldType.Label)]
    [InlineData("Group", FieldType.Group)]
    [InlineData("Grid", FieldType.Unsupported)]
    public void NonDataFieldsIgnoreValidationMetadataAndHaveNoOptions(string typeName, FieldType expectedType)
    {
        var field = BuildSingle(Field(
            Probe,
            typeName,
            column: PhysicalColumn.NotApplicable,
            isRequired: true,
            isReadOnly: true,
            maxLength: 12,
            lower: "1",
            upper: "9",
            pattern: "###",
            list: "Member"));

        Assert.Equal(expectedType, field.FieldType);
        Assert.Equal(new FieldValidation(false, false, null, null, null, null), field.Validation);
        Assert.Null(field.Options);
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
    /// A bound that does not parse: field type, pattern, invalid bound side and raw text, raw text of the other
    /// bound, expected normalised lower and upper bounds, and the note's explanation.
    /// </summary>
    public static TheoryData<string, string, string, string, string, object?, object?, string> UnparseableBounds => new()
    {
        {
            "Date", "MM-DD-YYYY", "Lower", "13-45-2011", "12-31-2012", null, "2012-12-31",
            "does not parse as a date with the pattern MM-DD-YYYY; ignored."
        },
        // No ISO fallback: legacy DateField.GetRange parses a bound only with the field's pattern.
        {
            "Date", "MM-DD-YYYY", "Lower", "2011-01-15", "12-31-2012", null, "2012-12-31",
            "does not parse as a date with the pattern MM-DD-YYYY; ignored."
        },
        {
            "Date", "MM-DD-YYYY", "Upper", "2012-12-31", "01-15-2011", "2011-01-15", null,
            "does not parse as a date with the pattern MM-DD-YYYY; ignored."
        },
        { "Number", "###", "Lower", "abc", "120", null, 120d, "does not parse as a number; ignored." },
        { "Number", "###", "Upper", "abc", "0", 0d, null, "does not parse as a number; ignored." },
    };

    [Theory]
    [MemberData(nameof(UnparseableBounds))]
    public void UnparseableBoundsBecomeNullAndAreNotedWithoutTouchingTheOtherBound(
        string typeName, string pattern, string invalidSide, string invalidText, string otherText,
        object? expectedLower, object? expectedUpper, string explanation)
    {
        var lower = invalidSide == "Lower" ? invalidText : otherText;
        var upper = invalidSide == "Lower" ? otherText : invalidText;
        var result = Build(
            Field(Probe, typeName, column: ColumnFor(typeName), lower: lower, upper: upper, pattern: pattern));
        var validation = FieldNamed(result.Definition, Probe).Validation;

        Assert.Equal(expectedLower, validation.Lower);
        Assert.Equal(expectedUpper, validation.Upper);

        var note = Assert.Single(result.Notes, entry => entry.Field == Probe);
        Assert.Equal(new MetadataNote(
            MetadataNote.SeededSchema, FormName, Probe, $"Bound {invalidSide} '{invalidText}' of {Probe} {explanation}"),
            note);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void DateBoundsWithoutAPatternBecomeNullAndAreNoted(string? pattern)
    {
        const string lower = "2011-01-15";
        const string upper = "2012-12-31";
        var result = Build(
            Field(Probe, "Date", column: ColumnFor("Date"), lower: lower, upper: upper, pattern: pattern));
        var validation = FieldNamed(result.Definition, Probe).Validation;

        Assert.Null(validation.Pattern);
        Assert.Null(validation.Lower);
        Assert.Null(validation.Upper);
        Assert.Collection(
            result.Notes.Where(note => note.Field == Probe),
            note => AssertBoundNote(note, "Lower", lower),
            note => AssertBoundNote(note, "Upper", upper));

        static void AssertBoundNote(MetadataNote note, string which, string text)
        {
            Assert.Equal(MetadataNote.SeededSchema, note.Section);
            Assert.Equal(FormName, note.Form);
            Assert.Contains($"Bound {which} '{text}' of {Probe}", note.Message);
            Assert.Contains("field has no date pattern", note.Message);
        }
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

    [Theory]
    [InlineData("Number", "#.#.#", "number")]
    [InlineData("Text", "999-9999", "text")]
    [InlineData("Date", "MM-DD", "date")]
    public void AnUnenforcedPatternIsKeptAndNoted(string typeName, string pattern, string wireName)
    {
        var result = Build(Field(Probe, typeName, column: ColumnFor(typeName), pattern: pattern));

        Assert.Equal(pattern, FieldNamed(result.Definition, Probe).Validation.Pattern);
        var note = Assert.Single(result.Notes, entry => entry.Field == Probe);
        Assert.Equal(new MetadataNote(
            MetadataNote.SeededSchema, FormName, Probe, $"Pattern '{pattern}' on {Probe} ({wireName}) is not enforced."),
            note);
    }

    [Theory]
    [InlineData("Red,Green,Blue||x", new[] { "Red", "Green", "Blue" })]
    [InlineData("No,Yes", new[] { "No", "Yes" })]
    [InlineData(null, new[] { "" })]
    [InlineData("", new[] { "" })]
    [InlineData("||x", new[] { "" })]
    [InlineData(",A", new[] { "", "A" })]
    public void OptionListIsSplitUpToTheDoubleBarWithZeroBasedIntegerValues(string? list, string[] labels)
    {
        var result = Build(Field(Probe, "Option", column: Col("smallint", null), list: list));
        var field = FieldNamed(result.Definition, Probe);

        Assert.Equal(FieldType.Option, field.FieldType);
        var options = field.Options;
        Assert.NotNull(options);
        Assert.Equal(labels, options.Select(option => option.Label));
        Assert.Equal(Enumerable.Range(0, labels.Length), options.Select(option => Assert.IsType<int>(option.Value)));

        var schemaNotes = result.Notes.Where(note => note.Section == MetadataNote.SeededSchema);
        if (labels is [""])
        {
            Assert.Equal(
                new MetadataNote(MetadataNote.SeededSchema, FormName, Probe,
                    $"Option list of {Probe} is empty; the field offers one blank choice."),
                Assert.Single(schemaNotes));
        }
        else
        {
            Assert.Empty(schemaNotes);
        }
    }

    [Theory]
    [InlineData("smallint", "smallint", 32768, FieldType.Option, null)]
    [InlineData("smallint", "smallint", 32769, FieldType.Unsupported, null)]
    [InlineData("smallint", "smallint", 32769, FieldType.Unsupported, "pROBE")]
    [InlineData("tinyint", "tinyint", 256, FieldType.Option, null)]
    [InlineData("tinyint", "tinyint", 257, FieldType.Unsupported, null)]
    [InlineData("int", "smallint", 32768, FieldType.Option, null)]
    [InlineData("int", "smallint", 32769, FieldType.Unsupported, null)]
    public void OptionFieldIsSupportedOnlyWhenEveryIndexFitsTheColumnAndWriteType(
        string sqlType, string indexType, int count, FieldType expectedType, string? earlierName)
    {
        var list = string.Join(',', Enumerable.Repeat("Choice", count)) + "||ignored,also ignored";
        var option = Field(
            Probe, "Option", tabIndex: 2, column: Col(sqlType, null), isRequired: true, list: list, fieldId: 2);
        var result = earlierName is null ? Build(option) : Build(option, Field(earlierName, fieldId: 1));
        var definition = result.Definition;
        var field = FieldNamed(definition, Probe);
        var index = AssertGridAndIndexAgree(definition);
        var expectedNotes = new List<MetadataNote>();
        if (sqlType != "smallint")
        {
            var disposition = expectedType == FieldType.Option
                ? "the catalog type is used."
                : "the field is unsupported, so the column is not used.";
            expectedNotes.Add(new MetadataNote(
                MetadataNote.SeededSchema, FormName, Probe,
                $"Column for {Probe} has SQL type {sqlType}, not the legacy type smallint; {disposition}"));
        }

        Assert.Equal(expectedType, field.FieldType);
        if (expectedType == FieldType.Option)
        {
            Assert.False(field.Unsupported);
            Assert.Null(field.UnsupportedType);
            Assert.True(field.Validation.Required);
            Assert.Equal(Probe, Assert.Single(definition.GridColumns));
            Assert.Same(field, Assert.Single(index.DataFields));
            var options = field.Options;
            Assert.NotNull(options);
            Assert.Equal(count, options.Count);
            Assert.Equal(new FieldOption(count - 1, "Choice"), options[^1]);
        }
        else
        {
            Assert.True(field.Unsupported);
            Assert.Equal("Option", field.UnsupportedType);
            Assert.Equal(new FieldValidation(false, false, null, null, null, null), field.Validation);
            Assert.Null(field.Options);
            Assert.Empty(definition.GridColumns);
            Assert.Empty(index.DataFields);

            var nameProblem = earlierName is null ? "" : $"shares its name, ignoring case, with field '{earlierName}' and ";
            var rangeProblem = $"has {count} options, more than can be stored as {indexType} indexes";
            expectedNotes.Add(new MetadataNote(
                MetadataNote.SeededSchema, FormName, Probe,
                $"Field '{Probe}' {nameProblem}{rangeProblem}. The field is unsupported."));
            Assert.Contains(result.Notes, entry => entry.Section == MetadataNote.FieldTypes
                && entry.Message == "Option \u2192 unsupported");
        }

        Assert.Equal(expectedNotes, result.Notes.Where(note => note.Field == Probe));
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
    public void LegalValuesProjectBlanksAndDuplicatesAsGiven()
    {
        string[] texts = ["Beta", "", "Alpha", "Beta", "beta", "", "ALPHA"];
        var field = BuildSingle(Field(
            Probe,
            "Legal Values",
            column: Col("nvarchar", 255),
            sourceTableName: "codeProbe",
            textColumnName: "probe",
            codeList: texts));

        Assert.Equal(texts.Select(text => new FieldOption(text, text)), field.Options);
    }

    [Fact]
    public void LegalValuesRejectNullEntries()
    {
        var field = Field(
            Probe,
            "Legal Values",
            column: Col("nvarchar", 255),
            sourceTableName: "codeProbe",
            textColumnName: "probe",
            codeList: ["", null!]);

        var error = Assert.Throws<ArgumentException>(() => Build(field));
        Assert.Equal("The code list holds a null entry.", error.Message);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void LegalValueNotesReflectCodeListAvailabilityAndSort(bool codeListRead, bool sort)
    {
        var result = Build(Field(
            Probe,
            "Legal Values",
            column: Col("nvarchar", 255),
            sourceTableName: "codeProbe",
            textColumnName: "probe",
            sort: sort,
            codeList: codeListRead ? [] : null));

        Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<FieldOption>>(FieldNamed(result.Definition, Probe).Options));
        var expected = new List<MetadataNote>();
        if (!codeListRead)
        {
            expected.Add(new MetadataNote(
                MetadataNote.SeededSchema, FormName, Probe, $"Code table of {Probe} was not read."));
        }
        else if (!sort)
        {
            expected.Add(new MetadataNote(MetadataNote.FieldTypes, FormName, Probe,
                $"Legal values of {Probe} come from codeProbe.probe in query order; "
                + "neither legacy nor this application guarantees an order when Sort = 0."));
        }

        expected.Add(new MetadataNote(MetadataNote.FieldTypes, FormName, null, "Legal Values \u2192 legalValues"));
        Assert.Equal(expected, result.Notes);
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
    [InlineData(FieldType.Date, "MM-DD", PatternKind.Unenforced)]
    [InlineData(FieldType.Text, "999-9999", PatternKind.Unenforced)]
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

    // The column's CharacterCapacity is in UTF-16 code units for nchar/nvarchar and bytes for char/varchar.
    // It is -1 for an unbounded column and null for a non-character type.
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
