using System.Globalization;
using System.Text.RegularExpressions;
using EpiInfo.Domain.Contracts;
using EpiInfo.Domain.Metadata;
using EpiInfo.Domain.Tests.Architecture;
using EpiInfo.Domain.Values;
using Xunit;

namespace EpiInfo.Domain.Tests.Metadata;

/// <summary>
/// Tests for <see cref="FieldTypeMapper"/>, the one mapping from a <c>metaFieldTypes</c> name and a physical
/// column to the <see cref="FieldType"/> the form definition carries.
/// </summary>
/// <remarks>
/// The identity test reads <c>testdata/sql/02_reference_data.sql</c> at run time to check that the fixture covers
/// the exact <c>metaFieldTypes</c> rows. The mapping cases keep independent expected types and use the column each
/// type has in the seeded data tables (<c>testdata/sql/05_data_tables.sql</c>), or its legacy driver type when no
/// seeded form uses it. No test queries a database.
/// </remarks>
public sealed class FieldTypeMapperTests
{
    // In FieldTypeId order. A null SQL type means there is no column; a null expected type marks a system row.
    private static readonly (int Id, string Name, string? SqlType, int? Capacity, FieldType? Expected, bool ByColumnRule)[]
        SeededFieldTypes =
        [
            (1, "Text", "nvarchar", 4000, FieldType.Text, false),
            (2, "Label/Title", null, null, FieldType.Label, false),
            (3, "Text (Uppercase)", "nvarchar", 4000, FieldType.Text, true),
            (4, "Multiline", "ntext", -1, FieldType.Multiline, false),
            (5, "Number", "float", null, FieldType.Number, false),
            (6, "Phone Number", "nvarchar", 20, FieldType.Text, false),
            (7, "Date", "datetime", null, FieldType.Date, false),
            (8, "Time", "datetime", null, FieldType.Unsupported, false),
            (9, "Date/Time", "datetime", null, FieldType.Unsupported, false),
            (10, "Checkbox", "bit", null, FieldType.Checkbox, false),
            (11, "Yes/No", "tinyint", null, FieldType.Unsupported, false),
            (12, "Option", "smallint", null, FieldType.Option, false),
            (13, "Command Button", null, null, FieldType.Unsupported, false),
            (14, "Image", "image", null, FieldType.Unsupported, false),
            (15, "Mirror", null, null, FieldType.Unsupported, false),
            (16, "Grid", null, null, FieldType.Unsupported, false),
            (17, "Legal Values", "nvarchar", 255, FieldType.LegalValues, false),
            (18, "Codes", "nvarchar", 255, FieldType.Text, true),
            // C-20: Comment Legal has no alias, so its nvarchar column makes it text with no option list; the
            // option side is asserted by FormDefinitionBuilderTests.
            (19, "Comment Legal", "nvarchar", 255, FieldType.Text, true),
            (20, "Relate", null, null, FieldType.Unsupported, false),
            (21, "Group", null, null, FieldType.Group, false),
            (22, "RecStatus", null, null, null, false),
            (23, "UniqueKey", null, null, null, false),
            (24, "ForeignKey", null, null, null, false),
            (25, "GUID", "uniqueidentifier", null, FieldType.Unsupported, false),
            // The seed leaves metaFieldTypes.IsSystem 0 on GlobalRecordId; it is a system row all the same.
            (26, "GlobalRecordId", null, null, null, false),
            (27, "List", "nvarchar", 255, FieldType.Text, true),
            (99, "Unknown", "nvarchar", 4000, FieldType.Text, true),
        ];

    /// <summary>The mapping cases for the seeded field types, without the seed IDs.</summary>
    public static TheoryData<string, string?, int?, FieldType?, bool> SeededMappingCases
    {
        get
        {
            var cases = new TheoryData<string, string?, int?, FieldType?, bool>();
            foreach (var row in SeededFieldTypes)
            {
                cases.Add(row.Name, row.SqlType, row.Capacity, row.Expected, row.ByColumnRule);
            }

            return cases;
        }
    }

    [Theory]
    [MemberData(nameof(SeededMappingCases))]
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
    public void SeededTypeIdsAndNamesMatchTheReferenceSeedInOrder()
    {
        var seed = File.ReadAllText(Path.Combine(RepositoryRoot.Find(), "testdata", "sql", "02_reference_data.sql"));
        const RegexOptions options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        var insert = Regex.Match(seed,
            @"^[ \t]*INSERT\s+INTO\s+\[dbo\]\.\[metaFieldTypes\]\s*\(\s*\[FieldTypeId\]\s*,\s*\[Name\]\s*,[^)]*\)\s*VALUES\s*(?<rows>(?:[^;']|'(?:[^']|'')*')+);",
            options | RegexOptions.Multiline);
        Assert.True(insert.Success, "The metaFieldTypes INSERT was not found in testdata/sql/02_reference_data.sql.");

        var rows = insert.Groups["rows"].Value;
        var rowPattern = new Regex(
            @"\G\s*\(\s*(?<id>[0-9]+)\s*,\s*N'(?<name>(?:[^']|'')*)'(?:\s*,\s*-?[0-9]+)+\s*\)\s*(?:,(?!\s*\z)|\z)",
            options);
        var identities = new List<(int Id, string Name)>();
        var consumed = 0;
        foreach (Match row in rowPattern.Matches(rows))
        {
            Assert.True(int.TryParse(row.Groups["id"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var id),
                "The metaFieldTypes INSERT in 02_reference_data.sql has an invalid FieldTypeId.");
            identities.Add((id, row.Groups["name"].Value.Replace("''", "'", StringComparison.Ordinal)));
            consumed += row.Length;
        }

        Assert.True(consumed == rows.Length, "The metaFieldTypes INSERT in 02_reference_data.sql has an invalid VALUES row.");
        Assert.True(identities.SequenceEqual(SeededFieldTypes.Select(row => (row.Id, row.Name))),
            "The fixture's ordered field type IDs and names differ from 02_reference_data.sql.");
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
    [InlineData("char", true)]
    [InlineData("nchar", true)]
    [InlineData("varchar", true)]
    [InlineData("nvarchar", true)]
    [InlineData("ntext", false)]
    [InlineData("text", false)]
    [InlineData("float", false)]
    [InlineData("smallint", false)]
    [InlineData("bit", false)]
    [InlineData("datetime", false)]
    [InlineData("decimal", false)]
    [InlineData("numeric", false)]
    [InlineData("int", false)]
    [InlineData("uniqueidentifier", false)]
    [InlineData("VaRcHaR", true)]
    [InlineData(" \t nvarchar (max) \t ", true)]
    [InlineData(" \t TeXt \t ", false)]
    [InlineData(" \t ", false)]
    public void CharacterTypeMatchesTheTextColumnFamily(string sqlTypeName, bool expected)
    {
        Assert.Equal(expected, ColumnFamilies.FromSqlType(sqlTypeName) is ColumnFamily.Text);
        Assert.Equal(expected, ColumnFamilies.IsCharacterType(sqlTypeName));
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
