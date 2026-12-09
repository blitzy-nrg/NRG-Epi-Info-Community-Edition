using EpiInfo.Domain.Contracts;
using EpiInfo.Domain.Metadata;
using EpiInfo.Domain.Values;
using Xunit;

namespace EpiInfo.Domain.Tests.Metadata;

/// <summary>
/// Tests for <see cref="FieldTypeMapper"/>, the one mapping from a <c>metaFieldTypes</c> name and a physical
/// column to the <see cref="FieldType"/> the form definition carries.
/// </summary>
/// <remarks>
/// The seeded names are the 28 <c>metaFieldTypes</c> rows of <c>testdata/sql/02_reference_data.sql</c>
/// (L17-45), typed here by hand. Each comes with the column a seeded field of that type has in the seed's data
/// tables (<c>testdata/sql/05_data_tables.sql</c>); a type no seeded form uses gets the column the legacy SQL
/// Server driver gives it, or none where legacy keeps no column for it. Every input is synthetic: nothing is read
/// from disk or a database.
/// </remarks>
public sealed class FieldTypeMapperTests
{
    /// <summary>
    /// Every seeded type name in <c>FieldTypeId</c> order: the name, the column's <c>sys.types</c> name (null for
    /// a type without a column), its character capacity, the expected type (null for a system row) and whether
    /// the column rule decides it.
    /// </summary>
    public static TheoryData<string, string?, int?, FieldType?, bool> SeededFieldTypes => new()
    {
        { "Text", "nvarchar", 4000, FieldType.Text, false },                    // 1
        { "Label/Title", null, null, FieldType.Label, false },                  // 2
        { "Text (Uppercase)", "nvarchar", 4000, FieldType.Text, true },         // 3
        { "Multiline", "ntext", -1, FieldType.Multiline, false },               // 4
        { "Number", "float", null, FieldType.Number, false },                   // 5
        { "Phone Number", "nvarchar", 20, FieldType.Text, false },              // 6
        { "Date", "datetime", null, FieldType.Date, false },                    // 7
        { "Time", "datetime", null, FieldType.Unsupported, false },             // 8
        { "Date/Time", "datetime", null, FieldType.Unsupported, false },        // 9
        { "Checkbox", "bit", null, FieldType.Checkbox, false },                 // 10
        { "Yes/No", "tinyint", null, FieldType.Unsupported, false },            // 11
        { "Option", "smallint", null, FieldType.Option, false },                // 12
        { "Command Button", null, null, FieldType.Unsupported, false },         // 13
        { "Image", "image", null, FieldType.Unsupported, false },               // 14
        { "Mirror", null, null, FieldType.Unsupported, false },                 // 15
        { "Grid", null, null, FieldType.Unsupported, false },                   // 16
        { "Legal Values", "nvarchar", 255, FieldType.LegalValues, false },      // 17
        { "Codes", "nvarchar", 255, FieldType.Text, true },                     // 18
        // C-20: Comment Legal has no alias, so its nvarchar column makes it text with no option list; the
        // option side is asserted by FormDefinitionBuilderTests.
        { "Comment Legal", "nvarchar", 255, FieldType.Text, true },             // 19
        { "Relate", null, null, FieldType.Unsupported, false },                 // 20
        { "Group", null, null, FieldType.Group, false },                        // 21
        { "RecStatus", null, null, null, false },                               // 22
        { "UniqueKey", null, null, null, false },                               // 23
        { "ForeignKey", null, null, null, false },                              // 24
        { "GUID", "uniqueidentifier", null, FieldType.Unsupported, false },     // 25
        // The seed leaves metaFieldTypes.IsSystem 0 on GlobalRecordId; it is a system row all the same.
        { "GlobalRecordId", null, null, null, false },                          // 26
        { "List", "nvarchar", 255, FieldType.Text, true },                      // 27
        { "Unknown", "nvarchar", 4000, FieldType.Text, true },                  // 99
    };

    [Theory]
    [MemberData(nameof(SeededFieldTypes))]
    public void MapsEverySeededTypeName(
        string typeName, string? sqlType, int? capacity, FieldType? expected, bool byColumnRule)
    {
        // The seed's system rows belong to no page; every other seeded row is on one.
        int? pageId = expected is null ? null : 1;

        var mapping = FieldTypeMapper.Map(Field(typeName, ColumnOf(sqlType, capacity), pageId: pageId));

        if (expected is { } type)
        {
            Assert.Equal(Mapping(type, typeName, byColumnRule), mapping);
        }
        else
        {
            // The Type and UnsupportedType of a system row carry no meaning, so only the flag is asserted.
            Assert.True(mapping.IsSystem);
        }
    }

    [Fact]
    public void SeededTypeNamesAreTheTwentyEightRowsOfTheSeed()
    {
        var names = SeededFieldTypes.Select(row => row[0]).OfType<string>().ToList();

        Assert.Equal(28, names.Count);
        Assert.Equal(28, names.Distinct(StringComparer.Ordinal).Count());
    }

    // The name decides, never metaFieldTypes.IsSystem, so these rows are system rows even on a page with a column.
    [Theory]
    [InlineData("RecStatus")]
    [InlineData("UniqueKey")]
    [InlineData("ForeignKey")]
    [InlineData("GlobalRecordId")]
    [InlineData("recstatus")]
    [InlineData("Global Record Id")]
    public void SystemTypeNameIsSystemRowEvenOnAPage(string typeName)
    {
        Assert.True(FieldTypeMapper.Map(Field(typeName)).IsSystem);
    }

    [Theory]
    [InlineData("Text", false)]
    [InlineData("RecStatus", true)]
    [InlineData("UniqueKey", true)]
    [InlineData("ForeignKey", true)]
    [InlineData("GlobalRecordId", true)]
    public void RowsWithoutAPageAreSystemRowsOnlyForSystemTypes(string typeName, bool isSystem)
    {
        var mapping = FieldTypeMapper.Map(Field(typeName, PhysicalColumn.NotApplicable, pageId: null));

        Assert.Equal(isSystem, mapping.IsSystem);
        if (!isSystem)
        {
            Assert.Equal(Mapping(FieldType.Unsupported, typeName, byColumnRule: false, demoted: true), mapping);
        }
    }

    [Theory]
    [InlineData("Text", "nvarchar", 4000, ColumnStatus.Resolved)]
    [InlineData("Number", "float", null, ColumnStatus.Resolved)]
    [InlineData("Comment Legal", "nvarchar", 255, ColumnStatus.Resolved)]
    [InlineData("Label/Title", null, null, ColumnStatus.NotApplicable)]
    [InlineData("Label/Title", null, null, ColumnStatus.Missing)]
    public void EncryptedFieldIsUnsupportedWhateverItsType(
        string typeName, string? sqlType, int? capacity, ColumnStatus status)
    {
        var column = sqlType is null ? WithStatus(status) : Resolved(sqlType, capacity);
        var mapping = FieldTypeMapper.Map(Field(typeName, column, encrypted: true));

        Assert.Equal(Mapping(FieldType.Unsupported, typeName, byColumnRule: false, demoted: false), mapping);
    }

    // Each name would be text under the column rule, because its column is nvarchar.
    [Theory]
    [InlineData("GPS Coordinates")]
    [InlineData("Geocode")]
    [InlineData("Map Geocode Point")]
    public void GpsAndGeocodeNamesAreUnsupportedBeforeTheColumnRule(string typeName)
    {
        var mapping = FieldTypeMapper.Map(Field(typeName, Resolved("nvarchar", 255)));

        Assert.Equal(Mapping(FieldType.Unsupported, typeName, byColumnRule: false), mapping);
    }

    [Theory]
    [InlineData("Fancy Widget", "char", 10)]
    [InlineData("Fancy Widget", "nchar", 10)]
    [InlineData("Fancy Widget", "varchar", 50)]
    [InlineData("Fancy Widget", "nvarchar", 255)]
    [InlineData("Fancy Widget", "nvarchar", -1)]
    [InlineData("Comment Legal", "char", 10)]
    [InlineData("Comment Legal", "nchar", 10)]
    [InlineData("Comment Legal", "varchar", 50)]
    [InlineData("Comment Legal", "nvarchar", 255)]
    public void NameWithoutAliasIsTextOnACharacterColumn(string typeName, string sqlType, int capacity)
    {
        var mapping = FieldTypeMapper.Map(Field(typeName, Resolved(sqlType, capacity)));

        Assert.Equal(Mapping(FieldType.Text, typeName, byColumnRule: true), mapping);
    }

    // ntext is long text, not one of the four character types the column rule names.
    [Theory]
    [InlineData("Fancy Widget", "float", null)]
    [InlineData("Fancy Widget", "tinyint", null)]
    [InlineData("Fancy Widget", "datetime", null)]
    [InlineData("Fancy Widget", "bit", null)]
    [InlineData("Fancy Widget", "ntext", -1)]
    [InlineData("Comment Legal", "float", null)]
    [InlineData("Comment Legal", "tinyint", null)]
    [InlineData("Comment Legal", "datetime", null)]
    [InlineData("Comment Legal", "bit", null)]
    [InlineData("Comment Legal", "ntext", -1)]
    public void NameWithoutAliasIsUnsupportedOnANonCharacterColumn(string typeName, string sqlType, int? capacity)
    {
        var mapping = FieldTypeMapper.Map(Field(typeName, Resolved(sqlType, capacity)));

        Assert.Equal(Mapping(FieldType.Unsupported, typeName, byColumnRule: true), mapping);
    }

    // The nvarchar column would make every unmatched name text by the column rule, so ByColumnRule false shows
    // that the name itself matched. UnsupportedType repeats the name as supplied and is not asserted here.
    [Theory]
    [InlineData("phonenumber", FieldType.Text)]
    [InlineData("PHONE NUMBER", FieldType.Text)]
    [InlineData(" Phone  Number ", FieldType.Text)]
    [InlineData("Legal  Values", FieldType.LegalValues)]
    [InlineData("legalvalues", FieldType.LegalValues)]
    [InlineData("commandbutton", FieldType.Unsupported)]
    [InlineData("COMMAND BUTTON", FieldType.Unsupported)]
    [InlineData("yes / no", FieldType.Unsupported)]
    [InlineData("map geocode point", FieldType.Unsupported)]
    [InlineData("label/title", FieldType.Label)]
    public void TypeNamesMatchIgnoringCaseAndSpaces(string typeName, FieldType expected)
    {
        var mapping = FieldTypeMapper.Map(Field(typeName, Resolved("nvarchar", 255)));

        Assert.False(mapping.IsSystem);
        Assert.Equal(expected, mapping.Type);
        Assert.False(mapping.ByColumnRule);
    }

    [Theory]
    [InlineData("Legal\tValues")]
    [InlineData("Phone\nNumber")]
    [InlineData("Text\t")]
    [InlineData("Legal\u00A0Values")]
    public void TypeNamesWithNonSpaceWhitespaceUseTheColumnRule(string typeName)
    {
        var mapping = FieldTypeMapper.Map(Field(typeName, Resolved("nvarchar", 255)));

        Assert.Equal(Mapping(FieldType.Text, typeName, byColumnRule: true), mapping);
    }

    [Theory]
    [InlineData(" tExT ", "int")]
    [InlineData("Text", "ntext")]
    [InlineData("Phone Number", "text")]
    [InlineData("Legal Values", "ntext")]
    [InlineData("Multiline", "xml")]
    [InlineData("Checkbox", "tinyint")]
    [InlineData("Date", "nvarchar")]
    [InlineData("Date", "datetimeoffset")]
    [InlineData("Date", "smalldatetime")]
    [InlineData("Number", "bit")]
    [InlineData("Option", "float")]
    [InlineData("Option", "bigint")]
    [InlineData("Number", null)]
    public void ResolvedIncompatibleColumnDemotesDataAlias(string typeName, string? sqlType)
    {
        var column = new PhysicalColumn(ColumnStatus.Resolved, "F", sqlType, null);
        var mapping = FieldTypeMapper.Map(Field(typeName, column));

        Assert.False(mapping.IsSystem);
        Assert.Equal(FieldType.Unsupported, mapping.Type);
        Assert.Equal(typeName, mapping.UnsupportedType);
        Assert.False(mapping.ByColumnRule);
        Assert.True(mapping.DemotedForColumn);
    }

    // Compatible alias and SQL type pairs with provider values and their JSON scalars, including range
    // boundaries for the option, date and alternate number columns. Spelling variants exercise normalisation.
    public static TheoryData<string, string, FieldType, object, object> CompatibleAliasColumns => new()
    {
        { "Text", "char", FieldType.Text, "value", "value" },
        { "Text", "nchar", FieldType.Text, "value", "value" },
        { "Text", " VARCHAR (MAX) ", FieldType.Text, "value", "value" },
        { "Text", "nvarchar", FieldType.Text, "value", "value" },
        { "Legal Values", "char", FieldType.LegalValues, "value", "value" },
        { "Legal Values", "nchar", FieldType.LegalValues, "value", "value" },
        { "Legal Values", "varchar", FieldType.LegalValues, "value", "value" },
        { "Legal Values", "nvarchar(max)", FieldType.LegalValues, "value", "value" },
        { "Multiline", "char", FieldType.Multiline, "value", "value" },
        { "Multiline", "nchar", FieldType.Multiline, "value", "value" },
        { "Multiline", "varchar", FieldType.Multiline, "value", "value" },
        { "Multiline", "nvarchar", FieldType.Multiline, "value", "value" },
        { "Multiline", "ntext", FieldType.Multiline, "value", "value" },
        { "Multiline", "text", FieldType.Multiline, "value", "value" },
        { "Number", "float", FieldType.Number, 2.5d, 2.5d },
        { "Number", "real", FieldType.Number, 2.5f, 2.5d },
        { "Number", "decimal(29,0)", FieldType.Number, decimal.MaxValue, (double)decimal.MaxValue },
        { "Number", "numeric", FieldType.Number, 2.5m, 2.5d },
        { "Number", "money", FieldType.Number, 2.5m, 2.5d },
        { "Number", "smallmoney", FieldType.Number, 2.5m, 2.5d },
        { "Number", "int", FieldType.Number, 2, 2d },
        { "Number", "bigint", FieldType.Number, long.MaxValue, (double)long.MaxValue },
        { "Number", "smallint", FieldType.Number, (short)2, 2d },
        { "Number", "tinyint", FieldType.Number, (byte)2, 2d },
        { "Date", "datetime", FieldType.Date, new DateTime(2012, 3, 4, 12, 0, 0), "2012-03-04" },
        { "Date", "datetime", FieldType.Date, new DateTime(1800, 1, 1), "1800-01-01" },
        { "Date", "datetime", FieldType.Date, new DateTime(9999, 12, 31), "9999-12-31" },
        { "Date", "datetime2", FieldType.Date, new DateTime(1800, 1, 1), "1800-01-01" },
        { "Date", "datetime2", FieldType.Date, new DateTime(9999, 12, 31), "9999-12-31" },
        { "Date", "date", FieldType.Date, new DateTime(1800, 1, 1), "1800-01-01" },
        { "Date", "date", FieldType.Date, new DateTime(9999, 12, 31), "9999-12-31" },
        { "Checkbox", "bit", FieldType.Checkbox, true, true },
        { "Option", "smallint", FieldType.Option, short.MinValue, (int)short.MinValue },
        { "Option", "smallint", FieldType.Option, short.MaxValue, (int)short.MaxValue },
        { "Option", "tinyint", FieldType.Option, byte.MaxValue, (int)byte.MaxValue },
        { "Option", "int", FieldType.Option, int.MaxValue, int.MaxValue },
    };

    [Theory]
    [MemberData(nameof(CompatibleAliasColumns))]
    public void CompatibleColumnKeepsAliasAndProjectsThroughCodec(
        string typeName, string sqlType, FieldType expectedType, object providerValue, object expectedScalar)
    {
        var mapping = FieldTypeMapper.Map(Field(typeName, Resolved(sqlType, null)));

        Assert.Equal(Mapping(expectedType, typeName, byColumnRule: false), mapping);
        Assert.Equal(expectedScalar, FieldValueCodec.ToScalar(mapping.Type, providerValue));
    }

    // Each row first maps with its resolved column, then with the unresolved status, so the demotion is shown to
    // come from the column alone.
    [Theory]
    [InlineData("Text", "nvarchar", 4000, ColumnStatus.Missing, FieldType.Text, false)]
    [InlineData("Number", "float", null, ColumnStatus.Ambiguous, FieldType.Number, false)]
    [InlineData("Date", "datetime", null, ColumnStatus.NoPageTable, FieldType.Date, false)]
    [InlineData("Legal Values", "nvarchar", 255, ColumnStatus.Missing, FieldType.LegalValues, false)]
    [InlineData("Checkbox", "bit", null, ColumnStatus.NoPageTable, FieldType.Checkbox, false)]
    [InlineData("Multiline", "ntext", -1, ColumnStatus.Ambiguous, FieldType.Multiline, false)]
    [InlineData("Option", "smallint", null, ColumnStatus.Missing, FieldType.Option, false)]
    [InlineData("Phone Number", "nvarchar", 20, ColumnStatus.Ambiguous, FieldType.Text, false)]
    [InlineData("Comment Legal", "nvarchar", 255, ColumnStatus.NoPageTable, FieldType.Text, true)]
    public void DataFieldWithoutAResolvedColumnIsDemoted(
        string typeName, string sqlType, int? capacity, ColumnStatus status, FieldType resolvedType, bool byColumnRule)
    {
        var resolved = FieldTypeMapper.Map(Field(typeName, Resolved(sqlType, capacity)));
        var unresolved = FieldTypeMapper.Map(Field(typeName, WithStatus(status)));

        Assert.Equal(Mapping(resolvedType, typeName, byColumnRule), resolved);
        Assert.Equal(Mapping(FieldType.Unsupported, typeName, byColumnRule, demoted: true), unresolved);
    }

    [Theory]
    [InlineData("Label/Title", ColumnStatus.NotApplicable, FieldType.Label)]
    [InlineData("Label/Title", ColumnStatus.Missing, FieldType.Label)]
    [InlineData("Group", ColumnStatus.NotApplicable, FieldType.Group)]
    [InlineData("Group", ColumnStatus.Missing, FieldType.Group)]
    [InlineData("Group", ColumnStatus.NoPageTable, FieldType.Group)]
    public void LabelsAndGroupsAreNeverDemoted(string typeName, ColumnStatus status, FieldType expected)
    {
        var mapping = FieldTypeMapper.Map(Field(typeName, WithStatus(status)));

        Assert.Equal(Mapping(expected, typeName, byColumnRule: false), mapping);
    }

    [Theory]
    [InlineData(FieldType.Label, false)]
    [InlineData(FieldType.Group, false)]
    [InlineData(FieldType.Text, true)]
    [InlineData(FieldType.Multiline, true)]
    [InlineData(FieldType.Number, true)]
    [InlineData(FieldType.Date, true)]
    [InlineData(FieldType.Checkbox, true)]
    [InlineData(FieldType.Option, true)]
    [InlineData(FieldType.LegalValues, true)]
    [InlineData(FieldType.Unsupported, false)]
    public void IsDataTypeHoldsExactlyForTypesWithAColumn(FieldType type, bool expected)
    {
        Assert.Equal(expected, FieldTypeMapper.IsDataType(type));
    }

    [Fact]
    public void DataTypeClassificationAgreesWithStorageFamilies()
    {
        Assert.All(Enum.GetValues<FieldType>(), type =>
            Assert.Equal(ColumnFamilies.ForFieldType(type) is not null, FieldTypeMapper.IsDataType(type)));
        Assert.False(FieldTypeMapper.IsDataType((FieldType)99));
    }

    // A new FieldType member fails here until it is added to the IsDataType theory above and decided there.
    [Fact]
    public void FieldTypeHasTenMembers()
    {
        Assert.Equal(10, Enum.GetValues<FieldType>().Length);
    }

    // The mapping of a non-system row: UnsupportedType repeats the type name exactly as supplied whenever the
    // result is unsupported, and is null otherwise.
    private static FieldTypeMapping Mapping(FieldType type, string typeName, bool byColumnRule, bool demoted = false) =>
        new(false, type, type == FieldType.Unsupported ? typeName : null, byColumnRule, demoted);

    private static RawField Field(
        string typeName, PhysicalColumn? column = null, bool encrypted = false, int? pageId = 1) =>
        new(
            FieldId: 1,
            Name: "F",
            PromptText: "Prompt",
            TabIndex: 1m,
            PageId: pageId,
            FieldTypeName: typeName,
            IsRequired: false,
            IsReadOnly: false,
            IsEncrypted: encrypted,
            MaxLength: null,
            Lower: null,
            Upper: null,
            Pattern: null,
            SourceTableName: null,
            TextColumnName: null,
            Sort: false,
            List: null,
            Column: column ?? Resolved("nvarchar", 4000),
            CodeList: null);

    private static PhysicalColumn ColumnOf(string? sqlType, int? capacity) =>
        sqlType is null ? PhysicalColumn.NotApplicable : Resolved(sqlType, capacity);

    private static PhysicalColumn Resolved(string sqlType, int? capacity) =>
        new(ColumnStatus.Resolved, "F", sqlType, capacity);

    private static PhysicalColumn WithStatus(ColumnStatus status) => new(status, null, null, null);
}
