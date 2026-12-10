using System.Data;
using System.Data.SqlTypes;
using System.Globalization;
using EpiInfo.Data.Metadata;
using EpiInfo.Data.Sql;
using EpiInfo.Domain.Contracts;
using EpiInfo.Domain.Metadata;
using EpiInfo.Domain.Search;
using EpiInfo.Domain.Values;
using Xunit;

namespace EpiInfo.Data.Tests;

/// <summary>
/// Database-free tests of the value/type seam between a field's column family and SQL Server: the
/// <see cref="DbType"/>, size, representability and naming rules <see cref="DbParameters"/> applies when it binds
/// a value, the Dapper parameter object it builds, and the numeric values a query row carries back.
/// </summary>
public sealed class DbParametersTests
{
    // ---- Writes: type, size and code page per column family ---------------------------------------------------------

    [Theory]
    [InlineData(ColumnFamily.Text, 4000, 4000, 4000)]
    [InlineData(ColumnFamily.Text, 20, 5, 20)]
    [InlineData(ColumnFamily.Text, 255, 5, 255)]
    [InlineData(ColumnFamily.Text, 10, 5, 10)]
    [InlineData(ColumnFamily.Text, -1, 5, -1)]
    [InlineData(ColumnFamily.Text, null, 5, -1)]
    [InlineData(ColumnFamily.Text, 20, null, 20)]
    [InlineData(ColumnFamily.Text, -1, null, -1)]
    [InlineData(ColumnFamily.LongText, 255, 255, 255)]
    [InlineData(ColumnFamily.LongText, -1, 4001, -1)]
    [InlineData(ColumnFamily.LongText, null, 5, -1)]
    [InlineData(ColumnFamily.LongText, 255, null, 255)]
    [InlineData(ColumnFamily.LongText, -1, null, -1)]
    public void AddWrite_binds_text_at_the_physical_capacity(
        ColumnFamily family, int? capacity, int? length, int expectedSize)
    {
        var value = length is int count ? new string('x', count) : null;
        var parameters = new DbParameters().AddWrite("v0", family, capacity, codePage: null, value);

        Assert.Equal(new DbParameterEntry("v0", value, DbType.String, expectedSize), Assert.Single(parameters.Entries));
    }

    [Theory]
    [InlineData(ColumnFamily.Text, 20)]
    [InlineData(ColumnFamily.LongText, 255)]
    public void AddWrite_rejects_text_above_the_physical_capacity(ColumnFamily family, int capacity)
    {
        var value = new string('x', capacity + 1);
        var parameters = new DbParameters();

        Assert.Throws<InvalidOperationException>(() => parameters.AddWrite("v0", family, capacity, codePage: null, value));
        Assert.Empty(parameters.Entries);
    }

    [Theory]
    [InlineData(ColumnFamily.Number, DbType.Double, false, null)]
    [InlineData(ColumnFamily.Number, DbType.Double, false, 1252)]
    [InlineData(ColumnFamily.Number, DbType.Double, true, null)]
    [InlineData(ColumnFamily.Int16, DbType.Int16, false, null)]
    [InlineData(ColumnFamily.Int16, DbType.Int16, false, 1252)]
    [InlineData(ColumnFamily.Int16, DbType.Int16, true, null)]
    [InlineData(ColumnFamily.Boolean, DbType.Boolean, false, null)]
    [InlineData(ColumnFamily.Boolean, DbType.Boolean, false, 1252)]
    [InlineData(ColumnFamily.Boolean, DbType.Boolean, true, null)]
    [InlineData(ColumnFamily.Date, DbType.DateTime, false, null)]
    [InlineData(ColumnFamily.Date, DbType.DateTime, false, 1252)]
    [InlineData(ColumnFamily.Date, DbType.DateTime, true, null)]
    public void AddWrite_binds_non_text_by_family_regardless_of_code_page(
        ColumnFamily family, DbType expectedType, bool isNull, int? codePage)
    {
        object? value = isNull ? null : family switch
        {
            ColumnFamily.Number => 98.25d,
            ColumnFamily.Int16 => (short)2,
            ColumnFamily.Boolean => true,
            ColumnFamily.Date => new DateTime(2012, 12, 31),
            _ => throw new ArgumentOutOfRangeException(nameof(family)),
        };
        var parameters = new DbParameters().AddWrite("v0", family, capacity: null, codePage, value);

        Assert.Equal(new DbParameterEntry("v0", value, expectedType, Size: null), Assert.Single(parameters.Entries));
    }

    [Theory]
    [InlineData(ColumnFamily.Text, 1252, "é€", true)]
    [InlineData(ColumnFamily.Text, 1252, "ł", false)]
    [InlineData(ColumnFamily.Text, 1252, "Ā", false)]
    [InlineData(ColumnFamily.Text, 1252, "\U0001F600", false)]
    [InlineData(ColumnFamily.Text, 1252, "", false, true)]
    [InlineData(ColumnFamily.LongText, 65001, "\U0001F600", true)]
    [InlineData(ColumnFamily.Text, 65001, "", false, true)]
    [InlineData(ColumnFamily.Text, 20127, "é", false)]
    [InlineData(ColumnFamily.Text, 0, "field value", false)]
    [InlineData(ColumnFamily.Text, 65535, "field value", false)]
    [InlineData(ColumnFamily.Text, null, "é€łĀ\U0001F600", true, true)]
    [InlineData(ColumnFamily.LongText, 1252, "é€", true)]
    [InlineData(ColumnFamily.LongText, 1252, "ł", false)]
    public void AddWrite_rejects_text_the_target_code_page_cannot_represent(
        ColumnFamily family, int? codePage, string text, bool accepted, bool appendLoneSurrogate = false)
    {
        // Synthesize the lone surrogate so test attribute decoding cannot replace it.
        var value = appendLoneSurrogate ? text + '\uD800' : text;
        var capacity = family == ColumnFamily.LongText ? -1 : value.Length;
        var parameters = new DbParameters();

        if (accepted)
        {
            parameters.AddWrite("v0", family, capacity, codePage, value);
            Assert.Equal(new DbParameterEntry("v0", value, DbType.String, capacity), Assert.Single(parameters.Entries));
        }
        else
        {
            var error = Assert.Throws<InvalidOperationException>(
                () => parameters.AddWrite("v0", family, capacity, codePage, value));
            Assert.Contains($"code page {codePage.GetValueOrDefault().ToString(CultureInfo.InvariantCulture)}", error.Message);
            Assert.DoesNotContain(value, error.Message);
            Assert.Null(error.InnerException);
            Assert.Empty(parameters.Entries);
        }
    }

    [Theory]
    [InlineData(ColumnFamily.Text, 65001, 4, "\U0001F600 ", false)]
    [InlineData(ColumnFamily.Text, 65001, 4, "\U0001F600", true)]
    [InlineData(ColumnFamily.Text, 65001, 4, "éé", true)]
    [InlineData(ColumnFamily.Text, 65001, 4, "ééé", true)]
    [InlineData(ColumnFamily.Text, 65001, 4, "éé  ", false)]
    [InlineData(ColumnFamily.Text, 65001, 4, "éé\u00A0", true)]
    [InlineData(ColumnFamily.Text, 1252, 4, "é€ab", true)]
    [InlineData(ColumnFamily.LongText, 932, 4, "日本語", true)]
    [InlineData(ColumnFamily.Text, 932, 4, "日本語 ", true)]
    [InlineData(ColumnFamily.Text, 932, 5, "あいう", true)]
    [InlineData(ColumnFamily.Text, 932, 5, "あい  ", false)]
    [InlineData(ColumnFamily.Text, 932, 5, "あい ", true)]
    [InlineData(ColumnFamily.Text, null, 4, "\U0001F600 ", true)]
    [InlineData(ColumnFamily.Text, 65001, -1, "é\U0001F600", true, 2000)]
    public void AddWrite_refuses_only_a_trailing_space_overflow_sql_server_would_drop(
        ColumnFamily family, int? codePage, int capacity, string text, bool accepted, int repetitions = 1)
    {
        var value = string.Concat(Enumerable.Repeat(text, repetitions));
        var parameters = new DbParameters();

        if (accepted)
        {
            parameters.AddWrite("v0", family, capacity, codePage, value);
            Assert.Equal(new DbParameterEntry("v0", value, DbType.String, capacity), Assert.Single(parameters.Entries));
            Assert.Equal(value, parameters.ToDynamicParameters().Get<string>("v0"));
        }
        else
        {
            var error = Assert.Throws<InvalidOperationException>(
                () => parameters.AddWrite("v0", family, capacity, codePage, value));
            Assert.Contains("drop trailing spaces without an error", error.Message);
            Assert.Contains($"{capacity.ToString(CultureInfo.InvariantCulture)} bytes", error.Message);
            Assert.Contains($"code page {codePage.GetValueOrDefault().ToString(CultureInfo.InvariantCulture)}", error.Message);
            Assert.DoesNotContain(value, error.Message);
            Assert.Null(error.InnerException);
            Assert.Empty(parameters.Entries);
        }
    }

    [Theory]
    [InlineData("varchar", (short)20, 1252, 20, 1252)]
    [InlineData("VARCHAR", (short)-1, 65001, -1, 65001)]
    [InlineData("char", (short)10, 932, 10, 932)]
    [InlineData("text", (short)16, 1252, -1, 1252)]
    [InlineData("varchar", (short)20, null, 20, 20127)]
    [InlineData("char", (short)10, 0, 10, 20127)]
    [InlineData("text", (short)16, 0, -1, 20127)]
    [InlineData("nvarchar", (short)510, 1252, 255, null)]
    [InlineData("nchar", (short)20, 1252, 10, null)]
    [InlineData("ntext", (short)16, 1252, -1, null)]
    [InlineData("float", (short)8, null, null, null)]
    public void Resolve_retains_the_physical_capacity_and_only_ansi_code_pages(
        string sqlType, short maxLength, int? catalogCodePage, int? expectedCapacity, int? expectedCodePage)
    {
        var field = new RawField(
            FieldId: 1, Name: "Notes", PromptText: null, TabIndex: 1, PageId: 1, FieldTypeName: "Multiline",
            IsRequired: false, IsReadOnly: false, IsEncrypted: false, MaxLength: null, Lower: null, Upper: null,
            Pattern: null, SourceTableName: null, TextColumnName: null, Sort: false, List: null,
            Column: PhysicalColumn.Missing, CodeList: null);
        var raw = new RawFormMetadata(new RawView(1, "Form"), [new RawPage(1, "Page", 1)], [field]);
        CatalogRow[] catalog =
        [
            new("Form", null, null, null),
            new("Form1", "GlobalRecordId", "nvarchar", 510, 1252),
            new("Form1", "Notes", sqlType, maxLength, catalogCodePage),
        ];

        var column = Assert.Single(PhysicalSchema.Resolve(catalog, raw, []).Raw.Fields).Column;

        Assert.Equal(new PhysicalColumn(ColumnStatus.Resolved, "Notes", sqlType, expectedCapacity, expectedCodePage), column);
    }

    // ---- Search operands: type, size and unchanged values -----------------------------------------------------------

    [Theory]
    [MemberData(nameof(SearchOperandCases.Supported), MemberType = typeof(SearchOperandCases))]
    public void AddSearchOperand_binds_the_expected_type_and_size_without_changing_the_value(
        object operand, DbType expectedType, int? expectedSize)
    {
        var parameters = new DbParameters().AddSearchOperand("c0", operand);

        var entry = Assert.Single(parameters.Entries);
        Assert.Equal(new DbParameterEntry("c0", operand, expectedType, expectedSize), entry);
        if (entry.Value is DateTime date)
        {
            Assert.Equal(TimeSpan.Zero, date.TimeOfDay);
        }
    }

    [Theory]
    [MemberData(nameof(SearchOperandCases.Rejected), MemberType = typeof(SearchOperandCases))]
    public void AddSearchOperand_rejects_null_and_unsupported_types_without_adding_an_entry(object? operand)
    {
        var parameters = new DbParameters();

        if (operand is null)
        {
            Assert.Throws<ArgumentNullException>("operand", () => parameters.AddSearchOperand("c0", operand!));
        }
        else
        {
            var error = Assert.Throws<InvalidOperationException>(() => parameters.AddSearchOperand("c0", operand));
            Assert.DoesNotContain($"{operand}", error.Message);
        }

        Assert.Empty(parameters.Entries);
    }

    private static class SearchOperandCases
    {
        public static TheoryData<object, DbType, int?> Supported => new()
        {
            { new string('x', 5000), DbType.String, -1 },
            { "%sv-quote;--%", DbType.String, -1 },
            { 5.0d, DbType.Double, null },
            { short.MinValue, DbType.Int16, null },
            { short.MaxValue, DbType.Int16, null },
            { new DateTime(1700, 1, 1), DbType.DateTime2, null },
            { new DateTime(1, 1, 1), DbType.DateTime2, null },
            { false, DbType.Boolean, null },
        };

        public static TheoryData<object?> Rejected => new()
        {
            null,
            123456789,
            987654321m,
        };

        // One row per search row of the binding table, starting from the criterion text a request carries.
        public static TheoryData<FieldType, string, SearchOperator, object, DbType> Parsed => new()
        {
            { FieldType.Text, "*sv-quote';--*", SearchOperator.Like, "%sv-quote;--%", DbType.String },
            { FieldType.LegalValues, "Watery", SearchOperator.Equal, "Watery", DbType.String },
            {
                FieldType.Multiline, new string('m', 5000), SearchOperator.Prefix255Equal, new string('m', 5000),
                DbType.String
            },
            { FieldType.Number, ">=5", SearchOperator.GreaterOrEqual, 5.0d, DbType.Double },
            { FieldType.Option, "<>-32768", SearchOperator.NotEqual, short.MinValue, DbType.Int16 },
            { FieldType.Date, "<1700-01-01", SearchOperator.Less, new DateTime(1700, 1, 1), DbType.DateTime2 },
            { FieldType.Checkbox, "TRUE", SearchOperator.Equal, true, DbType.Boolean },
        };
    }

    [Theory]
    [MemberData(nameof(SearchOperandCases.Parsed), MemberType = typeof(SearchOperandCases))]
    public void AddSearchOperand_binds_each_parsed_criterion_operand_by_its_search_row(
        FieldType type, string raw, SearchOperator expectedOperator, object expectedOperand, DbType expectedType)
    {
        // SearchQueryBuilder binds ParsedCriterion.Operand through AddSearchOperand, so the parser's operand types
        // must be exactly the ones the binder accepts, and a wildcard value stays a bound parameter.
        var parsed = SearchCriterionParser.ParseValidated(type, raw);
        var operand = parsed.Operand;
        Assert.Equal(expectedOperator, parsed.Operator);
        Assert.NotNull(operand);
        Assert.Equal(expectedOperand, operand);

        var entry = Assert.Single(new DbParameters().AddSearchOperand("c0", operand).Entries);

        int? expectedSize = expectedType == DbType.String ? -1 : null;
        Assert.Equal(new DbParameterEntry("c0", expectedOperand, expectedType, expectedSize), entry);
    }

    // ---- LIKE text: criteria and the records list's q ---------------------------------------------------------------

    [Fact]
    public void The_like_limit_is_8000_bytes_counted_as_utf16_code_units() =>
        Assert.Equal(4000, LikePatterns.MaxPatternLength);

    [Theory]
    [InlineData('a', 3998)]
    [InlineData('%', 1999)]
    public void AddSearchOperand_binds_a_q_pattern_at_the_like_limit_unshortened(char character, int count)
    {
        // RecordReader binds the list's @q through AddSearchOperand. Escaping doubles each '%', so both rows
        // build a pattern of exactly the limit.
        Assert.True(LikePatterns.TryBuildContains(new string(character, count), out var pattern));
        Assert.Equal(4000, pattern.Length);

        var entry = Assert.Single(new DbParameters().AddSearchOperand("q", pattern).Entries);

        Assert.Equal(new DbParameterEntry("q", pattern, DbType.String, -1), entry);
    }

    // ---- Explicitly typed values, lookup text and application text --------------------------------------------------

    [Fact]
    public void Add_records_the_given_type_and_leaves_the_size_to_the_provider()
    {
        var entry = Assert.Single(new DbParameters().Add("p", 1, DbType.Int32).Entries);

        Assert.Equal(new DbParameterEntry("p", 1, DbType.Int32, Size: null), entry);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Add_records_sql_null_as_null(bool asDbNull)
    {
        object? value = asDbNull ? DBNull.Value : null;

        var entry = Assert.Single(new DbParameters().Add("rs", value, DbType.Int16).Entries);

        Assert.Equal(new DbParameterEntry("rs", null, DbType.Int16, Size: null), entry);
    }

    [Fact]
    public void AddText_binds_application_text_at_the_given_size()
    {
        var entry = Assert.Single(new DbParameters().AddText("p", "abc", 128).Entries);

        Assert.Equal(new DbParameterEntry("p", "abc", DbType.String, 128), entry);
    }

    [Fact]
    public void AddLookupText_binds_unbounded_so_an_over_long_id_is_never_cut_into_a_match()
    {
        // Longer than the 255-character GlobalRecordId column.
        var id = new string('f', 300);

        var entry = Assert.Single(new DbParameters().AddLookupText("id", id).Entries);

        Assert.Equal(new DbParameterEntry("id", id, DbType.String, -1), entry);
    }

    [Fact]
    public void Application_text_longer_than_its_size_is_refused_rather_than_truncated()
    {
        const string value = "EpiInfo/FoodHistory";
        var parameters = new DbParameters();

        var fromAddText = Assert.Throws<InvalidOperationException>(
            () => parameters.AddText("res", value, value.Length - 1));
        var fromAdd = Assert.Throws<InvalidOperationException>(
            () => parameters.Add("res", value, DbType.String, value.Length - 1));
        Assert.Throws<ArgumentOutOfRangeException>("size", () => parameters.AddText("res", value, 0));

        Assert.DoesNotContain(value, fromAddText.Message);
        Assert.DoesNotContain(value, fromAdd.Message);
        Assert.Empty(parameters.Entries);
    }

    // ---- Names ------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("@p")]
    [InlineData("")]
    [InlineData("1p")]
    [InlineData("p-q")]
    [InlineData("p q")]
    [InlineData("p]")]
    [InlineData("pé")]
    public void Every_add_method_rejects_a_name_that_is_not_a_plain_identifier(string name)
    {
        // Names are stored without '@': the statement text adds it, so a name can never end the reference early.
        var parameters = new DbParameters();

        Assert.Throws<ArgumentException>("name", () => parameters.Add(name, 1, DbType.Int32));
        Assert.Throws<ArgumentException>("name", () => parameters.AddWrite(name, ColumnFamily.Number, null, null, 1d));
        Assert.Throws<ArgumentException>("name", () => parameters.AddSearchOperand(name, 1d));
        Assert.Throws<ArgumentException>("name", () => parameters.AddLookupText(name, "x"));
        Assert.Throws<ArgumentException>("name", () => parameters.AddText(name, "x", 1));
        Assert.Empty(parameters.Entries);
    }

    [Fact]
    public void A_name_is_used_once_per_command_ignoring_case()
    {
        var parameters = new DbParameters().Add("v0", 1, DbType.Int32);

        Assert.Throws<InvalidOperationException>(() => parameters.AddSearchOperand("V0", 1d));
        Assert.Equal(new[] { "v0" }, parameters.Entries.Select(entry => entry.Name));
    }

    // ---- Order and the Dapper parameter object ----------------------------------------------------------------------

    [Fact]
    public void Entries_keep_insertion_order_across_every_add_method()
    {
        Assert.Equal(
            new[] { "uk", "v0", "v1", "c0", "id", "res" },
            MixedParameters().Entries.Select(entry => entry.Name));
    }

    [Fact]
    public void ToDynamicParameters_carries_every_entry_by_name_with_its_value()
    {
        var parameters = MixedParameters();

        var dapper = parameters.ToDynamicParameters();

        // DynamicParameters exposes no public DbType or size, so those are asserted on Entries above.
        Assert.Equal(
            parameters.Entries.Select(entry => entry.Name).Order(StringComparer.Ordinal),
            dapper.ParameterNames.Select(TrimAt).Order(StringComparer.Ordinal));
        foreach (var entry in parameters.Entries)
        {
            var bound = dapper.Get<object?>(entry.Name);
            if (entry.Value is null)
            {
                Assert.True(IsDbNull(bound));
            }
            else
            {
                Assert.Equal(entry.Value, bound);
            }
        }
    }

    private static DbParameters MixedParameters() => new DbParameters()
        .Add("uk", 42, DbType.Int32)
        .AddWrite("v0", ColumnFamily.Text, 20, codePage: null, "555-123-4567")
        .AddWrite("v1", ColumnFamily.Date, capacity: null, codePage: null, value: null)
        .AddSearchOperand("c0", 5.0d)
        .AddLookupText("id", "0f8fad5b-d9cb-469f-a165-70867728950e")
        .AddText("res", "EpiInfo/CaseReport", 255);

    private static string TrimAt(string name) => name.StartsWith('@') ? name[1..] : name;

    private static bool IsDbNull(object? value) => value is null or DBNull;

    // ---- Reads: decimal and numeric values beyond the CLR decimal range ---------------------------------------------

    [Theory]
    [InlineData("99999999999999999999999999999999999999", 1E+38)]
    [InlineData("-99999999999999999999999999999999999999", -1E+38)]
    [InlineData("79228162514264337593543950336", 7.922816251426434E+28)]
    [InlineData("0.123456789012345678901234567891", 0.12345678901234568)]
    public void SqlDecimalToDouble_projects_values_outside_clr_decimal_as_finite_numbers(string sqlValue, double expected)
    {
        var number = SqlCommandRunner.SqlDecimalToDouble(SqlDecimal.Parse(sqlValue));

        Assert.Equal(expected, number);
        Assert.True(double.IsFinite(number));
        Assert.Equal(number, Assert.IsType<double>(FieldValueCodec.ToScalar(FieldType.Number, number)));
    }
}
