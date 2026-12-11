using EpiInfo.Data.Sql;
using Xunit;

namespace EpiInfo.Data.Tests;

/// <summary>
/// Database-free tests of the one identifier-quoting rule: every part is wrapped in brackets and every
/// embedded <c>]</c> is doubled, so reserved words and names holding a bracket stay a single identifier.
/// </summary>
public sealed class SqlIdentifierTests
{
    [Theory]
    [InlineData("Select", "[Select]")]
    [InlineData("Order", "[Order]")]
    [InlineData("Weird]Name", "[Weird]]Name]")]
    [InlineData("a]]b", "[a]]]]b]")]
    [InlineData("Name With Space", "[Name With Space]")]
    [InlineData("loosestoolsperday", "[loosestoolsperday]")]
    // Legacy SqlDatabase.InsertInEscape left an already-bracketed name as it was; this rule always wraps and doubles.
    [InlineData("[Select]", "[[Select]]]")]
    public void Quote_brackets_the_part_and_doubles_every_closing_bracket(string part, string expected)
    {
        Assert.Equal(expected, SqlIdentifier.Quote(part));
    }

    [Fact]
    public void Quote_keeps_an_opening_bracket_inside_the_name_unchanged()
    {
        Assert.Equal("[a[b]", SqlIdentifier.Quote("a[b"));
    }

    [Fact]
    public void Table_qualifies_the_name_with_the_dbo_schema()
    {
        Assert.Equal("[dbo].[CaseReport]", SqlIdentifier.Table("CaseReport"));
        Assert.Equal("[dbo].[FoodHistory2]", SqlIdentifier.Table("FoodHistory2"));
    }

    [Fact]
    public void Table_doubles_a_closing_bracket_in_the_table_name()
    {
        Assert.Equal("[dbo].[Weird]]Table]", SqlIdentifier.Table("Weird]Table"));
    }

    [Fact]
    public void Qualified_quotes_each_part_and_matches_Table_for_the_dbo_schema()
    {
        Assert.Equal("[dbo].[Order]", SqlIdentifier.Qualified("dbo", "Order"));
        Assert.Equal(SqlIdentifier.Table("x"), SqlIdentifier.Qualified(SqlIdentifier.Schema, "x"));
    }

    [Theory]
    [InlineData("audit", "Weird]Name", "[audit].[Weird]]Name]")]
    [InlineData("Select", "Order", "[Select].[Order]")]
    [InlineData("a]b", "CaseReport1", "[a]]b].[CaseReport1]")]
    public void Qualified_quotes_and_keeps_a_schema_other_than_dbo(string schema, string name, string expected)
    {
        Assert.Equal(expected, SqlIdentifier.Qualified(schema, name));
    }

    [Fact]
    public void Schema_is_dbo()
    {
        Assert.Equal("dbo", SqlIdentifier.Schema);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Quote_rejects_a_missing_or_empty_part(string? value)
    {
        Assert.ThrowsAny<ArgumentException>(() => SqlIdentifier.Quote(value!));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Table_rejects_a_missing_or_empty_name(string? value)
    {
        Assert.ThrowsAny<ArgumentException>(() => SqlIdentifier.Table(value!));
    }
}
