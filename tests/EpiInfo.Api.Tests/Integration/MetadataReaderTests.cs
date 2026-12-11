using System.Globalization;
using System.Net;
using System.Text.Json;
using Dapper;
using EpiInfo.Api.Errors;
using EpiInfo.Api.Tests.Infrastructure;
using EpiInfo.Data;
using EpiInfo.Data.Metadata;
using EpiInfo.Data.Sql;
using EpiInfo.Domain.Contracts;
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace EpiInfo.Api.Tests.Integration;

/// <summary>
/// SC-8 against the seeded database: the definition <c>GET /api/forms/{viewId}</c> returns for each seeded form
/// matches the <c>meta*</c> rows and the physical catalog, both read by direct SQL at run time.
/// </summary>
/// <remarks>
/// <para>
/// The units under test are the store's metadata reader, its physical-schema resolution and the definition
/// builder with its field-type mapper, reached through the API. Every expectation is computed from
/// <c>metaViews</c>, <c>metaPages</c>, <c>metaFields</c>, <c>metaFieldTypes</c>, the code tables and
/// <c>sys.tables</c>/<c>sys.columns</c>, except the SC-8 counts and the few seeded fields named below. The
/// field-type expectation is this class's own oracle of the mapping rules, never a call into the mapper.
/// </para>
/// <para>
/// The class only reads. Its SQL binds every value as a parameter, and a table or column name reaches statement
/// text only in its catalog spelling, bracket-quoted. Catalog names are matched as the store matches them:
/// ordinally first, then ignoring case when exactly one candidate exists, because seeded metadata names such as a
/// code table's <c>TextColumnName</c> differ in case from the catalog.
/// </para>
/// <para>
/// Lines tagged <c>Field types</c>, <c>Seeded schema</c>, <c>Environment</c> and <c>Assumptions</c> in the test
/// output are the evidence the run copies into the sections of the same names in <c>docs/parity-notes.md</c>.
/// </para>
/// </remarks>
[Collection(IntegrationCollection.Name)]
[Trait("Category", "Integration")]
public sealed class MetadataReaderTests : IDisposable
{
    private const string CaseReport = "CaseReport";
    private const string FoodHistory = "FoodHistory";
    private const string Schema = "dbo";

    private const string LabelType = "label";
    private const string GroupType = "group";
    private const string TextType = "text";
    private const string MultilineType = "multiline";
    private const string NumberType = "number";
    private const string DateType = "date";
    private const string CheckboxType = "checkbox";
    private const string OptionType = "option";
    private const string LegalValuesType = "legalValues";
    private const string UnsupportedType = "unsupported";

    private const string ViewNameSql = "SELECT [Name] FROM [dbo].[metaViews] WHERE [ViewId] = @viewId";

    // PageId breaks a Position tie so the expected order is deterministic; the seed has none.
    private const string PagesSql =
        "SELECT [PageId], [Name], [Position] FROM [dbo].[metaPages] WHERE [ViewId] = @viewId ORDER BY [Position], [PageId]";

    private const string PageFieldNamesSql =
        "SELECT [Name] FROM [dbo].[metaFields] WHERE [ViewId] = @viewId AND [PageId] = @pageId ORDER BY [TabIndex]";

    private const string ViewFieldCountSql = "SELECT COUNT(*) FROM [dbo].[metaFields] WHERE [ViewId] = @viewId";

    private const string PagelessFieldsSql =
        """
        SELECT f.[Name], t.[Name] AS [TypeName]
        FROM [dbo].[metaFields] AS f
        LEFT JOIN [dbo].[metaFieldTypes] AS t ON t.[FieldTypeId] = f.[FieldTypeId]
        WHERE f.[ViewId] = @viewId AND f.[PageId] IS NULL
        """;

    private const string PageFieldsSql =
        """
        SELECT f.[Name], t.[Name] AS [TypeName], f.[IsEncrypted], f.[PageId], f.[MaxLength],
               f.[SourceTableName], f.[TextColumnName], f.[Sort]
        FROM [dbo].[metaFields] AS f
        INNER JOIN [dbo].[metaFieldTypes] AS t ON t.[FieldTypeId] = f.[FieldTypeId]
        WHERE f.[ViewId] = @viewId AND f.[PageId] IS NOT NULL
        """;

    // No name filter: the database collation's case rules never decide a match, the in-memory resolution does.
    private const string CatalogSql =
        """
        SELECT t.[name] AS [TableName], c.[name] AS [ColumnName], ty.[name] AS [TypeName], c.[max_length] AS [MaxLength]
        FROM sys.tables AS t
        INNER JOIN sys.schemas AS s ON s.[schema_id] = t.[schema_id]
        INNER JOIN sys.columns AS c ON c.[object_id] = t.[object_id]
        INNER JOIN sys.types AS ty ON ty.[user_type_id] = c.[user_type_id]
        WHERE s.[name] = @schema
        """;

    private const string CollationSql = "SELECT CONVERT(nvarchar(128), DATABASEPROPERTYEX(DB_NAME(), 'Collation'))";

    // FieldTypeId 20 is the Relate row of metaFieldTypes, the check the plan's assumption table names.
    private const string RelateFieldCountSql = "SELECT COUNT(*) FROM [dbo].[metaFields] WHERE [FieldTypeId] = 20";

    private static readonly string[] SeededForms = [CaseReport, FoodHistory];

    // The mapping rules compare metaFieldTypes names ignoring case and spaces, so these keys carry no spaces.
    private static readonly HashSet<string> UnsupportedTypeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Grid", "Image", "Mirror", "GUID", "CommandButton", "Relate", "Yes/No", "Date/Time", "Time",
    };

    private static readonly Dictionary<string, string> TypeAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Text"] = TextType,
        ["Label/Title"] = LabelType,
        ["Multiline"] = MultilineType,
        ["Number"] = NumberType,
        ["PhoneNumber"] = TextType,
        ["Date"] = DateType,
        ["Checkbox"] = CheckboxType,
        ["Option"] = OptionType,
        ["LegalValues"] = LegalValuesType,
        ["Group"] = GroupType,
    };

    private static readonly HashSet<string> CharacterTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "char", "nchar", "varchar", "nvarchar",
    };

    private static readonly HashSet<string> TextFamilyTypes = new(StringComparer.Ordinal)
    {
        TextType, MultilineType, LegalValuesType,
    };

    private static readonly HashSet<string> NonDataTypes = new(StringComparer.Ordinal)
    {
        LabelType, GroupType, UnsupportedType,
    };

    private readonly IntegrationFixture fixture;
    private readonly ITestOutputHelper output;

    // Bounds every HTTP call and query of one test, so a hung server fails the test instead of the run.
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromMinutes(5));

    public MetadataReaderTests(IntegrationFixture fixture, ITestOutputHelper output)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        ArgumentNullException.ThrowIfNull(output);
        this.fixture = fixture;
        this.output = output;
    }

    private CancellationToken Ct => timeout.Token;

    public void Dispose() => timeout.Dispose();

    /// <summary>
    /// SC-8: the definition's pages are the form's <c>metaPages</c> rows in position order, and each page lists
    /// exactly the <c>metaFields</c> rows with its <c>PageId</c>, in <c>TabIndex</c> order and stored casing.
    /// Each view's total includes its page rows and exactly three pageless system rows with their stored types.
    /// </summary>
    [Theory]
    [InlineData(CaseReport, 64, new[] { 61 })]
    [InlineData(FoodHistory, 91, new[] { 55, 33 })]
    public async Task PagesListEveryMetaFieldsRowOfTheirPageInTabIndexOrder(
        string form, int expectedViewFieldCount, int[] expectedPageSizes)
    {
        var (summary, definition) = await ReadOverHttpAsync(form);
        var viewId = summary.ViewId;

        var viewName = Assert.Single(await QueryAsync<string>(ViewNameSql, new { viewId }));
        Assert.True(string.Equals(viewName, definition.Name, StringComparison.Ordinal),
            $"The {form} definition name must match metaViews.");
        Assert.Equal(viewId, definition.ViewId);

        var pages = await QueryAsync<PageRow>(PagesSql, new { viewId });
        Assert.Equal(pages.Count, summary.PageCount);
        Assert.Equal(pages.Count, definition.Pages.Count);
        for (var i = 0; i < pages.Count; i++)
        {
            var page = definition.Pages[i];
            Assert.Equal(pages[i].PageId, page.PageId);
            Assert.True(string.Equals(pages[i].Name, page.Name, StringComparison.Ordinal),
                $"{form} page {page.PageId}: the name must match metaPages.");
            Assert.Equal((int)pages[i].Position, page.Position);
        }

        var viewFieldCount = Assert.Single(await QueryAsync<int>(ViewFieldCountSql, new { viewId }));
        Assert.Equal(expectedViewFieldCount, viewFieldCount);

        // Compare stored names and types ordinally; keep the API exclusion check case-insensitive.
        var expectedPagelessFields = new[]
        {
            new PagelessFieldRow("GlobalRecordId", "GlobalRecordId"),
            new PagelessFieldRow("RecStatus", "RecStatus"),
            new PagelessFieldRow("UniqueKey", "UniqueKey"),
        };
        var pagelessFields = (await QueryAsync<PagelessFieldRow>(PagelessFieldsSql, new { viewId }))
            .OrderBy(field => field.Name, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(expectedPagelessFields, pagelessFields);
        var pagelessNames = pagelessFields.Select(field => field.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var pageFieldCount = 0;
        foreach (var page in definition.Pages)
        {
            var expectedNames = await QueryAsync<string>(PageFieldNamesSql, new { viewId, pageId = page.PageId });
            pageFieldCount += expectedNames.Count;
            Assert.True(expectedNames.SequenceEqual(page.Fields.Select(field => field.Name), StringComparer.Ordinal),
                $"{form} page {page.PageId}: field names and order must match metaFields.");
            Assert.True(page.Fields.All(field => field.PageId == page.PageId),
                $"{form} page {page.PageId}: each field must name its containing page.");
            Assert.False(page.Fields.Any(field => pagelessNames.Contains(field.Name)),
                $"{form} page {page.PageId}: pageless fields must not appear on a page.");
            output.WriteLine($"{form} page {page.PageId} \"{page.Name}\" (position {page.Position}): {page.Fields.Count} field(s)");
        }

        output.WriteLine($"{form}: {pagelessNames.Count} field row(s) without a PageId, absent from every page: "
                         + string.Join(", ", pagelessNames.Order(StringComparer.Ordinal)));
        output.WriteLine($"Seeded schema: {form} has {viewFieldCount} metaFields row(s) in total");
        Assert.Equal(expectedPageSizes, definition.Pages.Select(page => page.Fields.Count).ToArray());
        Assert.Equal(viewFieldCount, pageFieldCount + pagelessFields.Length);
    }

    /// <summary>
    /// SC-8 (C-24): the column-backed totals, counted from <c>metaFields</c> and the catalog, are 43 and 74, and the
    /// definition's data fields (neither label, group nor unsupported) number 43 and 67.
    /// </summary>
    [Theory]
    [InlineData(CaseReport, 43, 43)]
    [InlineData(FoodHistory, 74, 67)]
    public async Task ColumnBackedAndDataFieldTotalsMatchSc8(string form, int expectedColumnBacked, int expectedDataFields)
    {
        var (summary, definition) = await ReadOverHttpAsync(form);
        var metadata = await ReadFormMetadataAsync(summary.ViewId);

        var columnBacked = metadata.Fields.Count(row => metadata.ColumnOf(row) is not null);
        var dataFields = AllFields(definition).Count(field => !NonDataTypes.Contains(field.FieldType));

        output.WriteLine($"Seeded schema: {form} has {metadata.Fields.Count} metaFields row(s) on its pages, "
                         + $"{columnBacked} with a page-table column, {dataFields} data field(s)");
        Assert.Equal(expectedColumnBacked, columnBacked);
        Assert.Equal(expectedDataFields, dataFields);
    }

    /// <summary>
    /// Every field of the definition has the type the mapping rules give its <c>metaFieldTypes</c> name and column,
    /// <c>unsupported</c> exactly when that type is unsupported, and the type name as <c>unsupportedType</c> then.
    /// </summary>
    [Theory]
    [InlineData(CaseReport)]
    [InlineData(FoodHistory)]
    public async Task FieldTypesFollowTheMappingRules(string form)
    {
        var (summary, definition) = await ReadOverHttpAsync(form);
        var metadata = await ReadFormMetadataAsync(summary.ViewId);
        var fields = FieldsByName(definition);

        // Every definition field is one of these rows, and every row is in the definition.
        Assert.Equal(metadata.Fields.Count, fields.Count);

        var pairs = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var row in metadata.Fields)
        {
            Assert.True(fields.TryGetValue(row.Name, out var field), $"{form}.{row.Name} is missing from the definition");
            var (expectedType, rule) = ExpectedFieldType(row, metadata.ColumnOf(row));

            Assert.True(
                string.Equals(expectedType, field.FieldType, StringComparison.Ordinal),
                $"{form}.{row.Name} ({row.TypeName}, {rule}): fieldType must be {expectedType}");
            Assert.True(
                field.Unsupported == (expectedType == UnsupportedType),
                $"{form}.{row.Name}: unsupported is {field.Unsupported} for fieldType {expectedType}");
            Assert.True(
                string.Equals(expectedType == UnsupportedType ? row.TypeName : null, field.UnsupportedType, StringComparison.Ordinal),
                $"{form}.{row.Name}: unsupportedType must be {(expectedType == UnsupportedType ? row.TypeName : "null")}");

            pairs.Add($"{form} {row.TypeName} -> {expectedType} ({rule})");
        }

        // Each live type name of the form reached a rule of the oracle and a definition field.
        var typeNames = metadata.Fields.Select(row => row.TypeName).ToHashSet(StringComparer.Ordinal);
        Assert.All(typeNames, typeName => Assert.Contains(pairs, pair => pair.StartsWith($"{form} {typeName} -> ", StringComparison.Ordinal)));

        foreach (var pair in pairs)
        {
            output.WriteLine($"Field types: {pair}");
        }
    }

    /// <summary>
    /// The seeded exceptions of the mapping: <c>Comment Legal</c> takes the column rule and is text with no option
    /// list (C-20); <c>Yes/No</c> and <c>Command Button</c> are unsupported and named as such.
    /// </summary>
    [Fact]
    public async Task SeededCommentLegalYesNoAndCommandButtonFieldsMapAsSpecified()
    {
        await using var host = await StartHostAsync();
        var summaries = await ReadFormSummariesAsync(host);

        var caseReport = FieldsByName(await ReadDefinitionAsync(host, summaries[CaseReport].ViewId));
        var commentLegal = (await ReadFormMetadataAsync(summaries[CaseReport].ViewId)).Fields
            .Where(row => SameTypeName(row.TypeName, "Comment Legal"))
            .Select(row => row.Name)
            .ToArray();
        Assert.Contains("Sex", commentLegal);
        Assert.Contains("Pregnant", commentLegal);
        foreach (var name in commentLegal)
        {
            var field = caseReport[name];
            Assert.True(string.Equals(TextType, field.FieldType, StringComparison.Ordinal), $"{name} must be a text field.");
            Assert.False(field.Unsupported);
            Assert.True(field.UnsupportedType is null, $"{name} must have no unsupported type.");
            Assert.True(field.Options is null, $"{name} must have no option list.");
        }

        var foodHistory = FieldsByName(await ReadDefinitionAsync(host, summaries[FoodHistory].ViewId));
        var yesNo = (await ReadFormMetadataAsync(summaries[FoodHistory].ViewId)).Fields
            .Where(row => SameTypeName(row.TypeName, "Yes/No"))
            .Select(row => row.Name)
            .ToArray();
        Assert.Contains("ILL", yesNo);
        Assert.All(yesNo, name => AssertUnsupported(foodHistory[name], "Yes/No"));

        Assert.True(foodHistory.TryGetValue("GetCoordinates", out var commandButton),
            $"{FoodHistory} must list GetCoordinates.");
        AssertUnsupported(commandButton, "Command Button");

        output.WriteLine($"Field types: {CaseReport} Comment Legal -> text, no option list: {string.Join(", ", commentLegal)}");
        output.WriteLine($"Field types: {FoodHistory} Yes/No -> unsupported: {string.Join(", ", yesNo)}");
        output.WriteLine($"Field types: {FoodHistory} Command Button -> unsupported: GetCoordinates");
    }

    /// <summary>
    /// C-26: a legal-values field offers the distinct texts of its code table's <c>TextColumnName</c>,
    /// each as both value and label (SQL NULL is blank); an option field offers its 0-based indexes;
    /// every other field has no option list.
    /// </summary>
    /// <remarks>
    /// The texts are compared as sets: with <c>Sort</c> = 0, the seeded value of every legal-values field, neither
    /// legacy nor the store promises an order. Distinctness is decided in C# ordinally, never by SQL
    /// <c>DISTINCT</c>, whose collation could merge case variants that the store keeps apart.
    /// </remarks>
    [Theory]
    [InlineData(CaseReport)]
    [InlineData(FoodHistory)]
    public async Task OptionListsComeFromTheirMetadataSources(string form)
    {
        var (summary, definition) = await ReadOverHttpAsync(form);
        var metadata = await ReadFormMetadataAsync(summary.ViewId);
        var rows = metadata.Fields.ToDictionary(row => row.Name, StringComparer.Ordinal);

        foreach (var field in AllFields(definition))
        {
            switch (field.FieldType)
            {
                case LegalValuesType:
                    Assert.True(rows.TryGetValue(field.Name, out var row), $"{form}: a legal-values field has no metadata row");
                    await AssertLegalValuesAsync(form, field, row, metadata.Catalog);
                    break;

                case OptionType:
                    AssertOptionIndexes(form, field);
                    break;

                default:
                    Assert.True(field.Options is null, $"{form} lists options for a field that is neither legal-values nor option type");
                    break;
            }
        }
    }

    /// <summary>Structural loading skips the option batch and still builds the same record schema.</summary>
    [Theory]
    [InlineData(CaseReport, false)]
    [InlineData(FoodHistory, true)]
    public async Task StructuralLoadSkipsTheLegalValueBatch(string form, bool hasCodeLists)
    {
        await using var host = await StartHostAsync();
        var viewId = (await ReadFormSummariesAsync(host))[form].ViewId;
        var session = new SqlSession(new DataStoreOptions { ConnectionString = fixture.Database.ConnectionString });

        await session.WithConnectionAsync(async runner =>
        {
            var connection = runner.Connection;
            connection.StatisticsEnabled = true;
            connection.ResetStatistics();
            var structure = await MetadataReader.LoadStructureAsync(runner, viewId);
            var structureTrips = Assert.IsType<long>(connection.RetrieveStatistics()["ServerRoundtrips"]);

            connection.ResetStatistics();
            var full = await MetadataReader.LoadAsync(runner, viewId);
            var fullTrips = Assert.IsType<long>(connection.RetrieveStatistics()["ServerRoundtrips"]);
            connection.StatisticsEnabled = false;

            Assert.False(structure.OptionsRead);
            Assert.True(full.OptionsRead);
            Assert.Equal(structureTrips + (hasCodeLists ? 1 : 0), fullTrips);
            Assert.Equal(full.Schema.Fields.Select(field => field.Name), structure.Schema.Fields.Select(field => field.Name));

            var fullFields = full.Definition.Pages.SelectMany(page => page.Fields)
                .Where(field => field.FieldType == FieldType.LegalValues).ToArray();
            var structuralFields = structure.Definition.Pages.SelectMany(page => page.Fields)
                .Where(field => field.FieldType == FieldType.LegalValues).ToArray();
            Assert.Equal(hasCodeLists, fullFields.Length > 0);
            Assert.Equal(fullFields.Select(field => field.Name), structuralFields.Select(field => field.Name));
            Assert.All(fullFields, field => Assert.NotEmpty(Require(field.Options, $"{form}.{field.Name} has no options")));
            Assert.All(structuralFields, field => Assert.Empty(Require(field.Options, $"{form}.{field.Name} has no options")));

            output.WriteLine($"{form}: structural load {structureTrips} SQL round trips; full load {fullTrips}.");
        }, Ct);
    }

    // The code table and column are resolved from metaFields.SourceTableName and TextColumnName in the catalog,
    // ignoring case, because the seeded metadata spells them differently from the catalog.
    private async Task AssertLegalValuesAsync(string form, FieldView field, FieldRow row, Catalog catalog)
    {
        var table = Require(
            row.SourceTableName is { } sourceTable ? catalog.FindTable(sourceTable) : null,
            $"{form}.{field.Name}: code table {row.SourceTableName ?? "null"} is not in the catalog");
        var column = Require(
            row.TextColumnName is { } textColumn ? table.FindColumn(textColumn) : null,
            $"{form}.{field.Name}: column {row.TextColumnName ?? "null"} is not in {table.Name}");

        var expected = await ReadCodeTextsAsync(table.Name, column.ColumnName);
        var options = Require(field.Options, $"{form}.{field.Name}: a legal-values field has no options");

        Assert.True(options.All(option => option.ValueKind == JsonValueKind.String),
            $"{form}.{row.Name}: option values must be strings.");
        Assert.True(options.All(option => string.Equals(option.Value, option.Label, StringComparison.Ordinal)),
            $"{form}.{row.Name}: each option's label and value must match.");
        Assert.Equal(expected.Count, options.Count);
        Assert.True(
            expected.SetEquals(options.Select(option => option.Value)),
            $"{form}.{field.Name}: options differ from {table.Name}.{column.ColumnName}");

        output.WriteLine($"Field types: {form}.{field.Name} legal values from {table.Name}.{column.ColumnName} "
                         + $"(metadata {row.SourceTableName}.{row.TextColumnName}, Sort {(row.Sort == true ? 1 : 0)}): "
                         + $"{options.Count} option(s)");
    }

    // An option field stores the 0-based index of the chosen option, so its values are 0 to n - 1 in order.
    private static void AssertOptionIndexes(string form, FieldView field)
    {
        var options = Require(field.Options, $"{form}: an option field has no options");
        Assert.True(options.All(option => option.ValueKind == JsonValueKind.Number),
            $"{form}: option values must be numbers.");
        Assert.True(
            Enumerable.Range(0, options.Count).Select(index => index.ToString(CultureInfo.InvariantCulture))
                .SequenceEqual(options.Select(option => option.Value), StringComparer.Ordinal),
            $"{form}: option values must match their zero-based indexes.");
    }


    /// <summary>
    /// C-30: a text-family field's <c>maxLength</c> is the smaller of a positive <c>metaFields.MaxLength</c> and
    /// the column's fixed character capacity, the metadata value alone for an unbounded column, and null for a
    /// data field on a non-character column.
    /// </summary>
    [Theory]
    [InlineData(CaseReport)]
    [InlineData(FoodHistory)]
    public async Task EffectiveMaxLengthIsTheSmallerOfMetadataAndColumnCapacity(string form)
    {
        var (summary, definition) = await ReadOverHttpAsync(form);
        var metadata = await ReadFormMetadataAsync(summary.ViewId);
        var rows = metadata.Fields.ToDictionary(row => row.Name, StringComparer.Ordinal);

        var checkedFields = 0;
        foreach (var field in AllFields(definition).Where(field => !NonDataTypes.Contains(field.FieldType)))
        {
            Assert.True(rows.TryGetValue(field.Name, out var row), $"{form}: a data field has no metadata row");
            var column = Require(metadata.ColumnOf(row), $"{form}.{row.Name} is a data field without a column");
            var expected = TextFamilyTypes.Contains(field.FieldType) ? ExpectedMaxLength(row, column) : null;

            Assert.True(
                expected == field.MaxLength,
                $"{form}.{row.Name} ({column.TypeName} {column.MaxLength}, metadata {row.MaxLength?.ToString(CultureInfo.InvariantCulture) ?? "null"}): "
                + $"expected maxLength {expected?.ToString(CultureInfo.InvariantCulture) ?? "null"}, got {field.MaxLength?.ToString(CultureInfo.InvariantCulture) ?? "null"}");
            checkedFields++;
        }

        output.WriteLine($"{form}: effective maxLength checked on {checkedFields} data field(s)");
        Assert.True(checkedFields > 0, $"{form} has no data field");
    }

    /// <summary>
    /// The two seeded cases of C-30: <c>PhoneNumber</c> has no metadata length and an <c>nvarchar(20)</c> column, so
    /// its limit is 20; <c>Zip</c> has metadata length 5 on an <c>nvarchar(4000)</c> column, so its limit is 5.
    /// </summary>
    [Fact]
    public async Task SeededPhoneNumberAndZipLengthsAreEffective()
    {
        var (_, definition) = await ReadOverHttpAsync(CaseReport);
        var fields = FieldsByName(definition);

        Assert.Equal(20, fields["PhoneNumber"].MaxLength);
        Assert.Equal(5, fields["Zip"].MaxLength);
    }

    /// <summary>
    /// Every seed-script record is present and its <c>FKEY</c> is NULL, as legacy writes it for a form with no parent.
    /// </summary>
    [Theory]
    [InlineData(CaseReport)]
    [InlineData(FoodHistory)]
    public async Task SeededForeignKeysAreNull(string form)
    {
        var metadata = await ReadFormMetadataAsync(fixture.ViewIds[form]);
        var baseTable = Require(metadata.Catalog.FindTable(metadata.ViewName), $"base table {metadata.ViewName} is not in the catalog");
        var key = Require(baseTable.FindColumn("GlobalRecordId"), $"{baseTable.Name} has no GlobalRecordId column");
        var foreignKey = Require(baseTable.FindColumn("FKEY"), $"{baseTable.Name} has no FKEY column");

        var sql = $"SELECT {Quote(key.ColumnName)}, CAST(CASE WHEN {Quote(foreignKey.ColumnName)} IS NULL THEN 0 ELSE 1 END AS bit) "
                  + $"FROM {Quote(Schema)}.{Quote(baseTable.Name)}";
        var stored = (await QueryAsync<(string GlobalRecordId, bool HasForeignKey)>(sql))
            .ToLookup(row => row.GlobalRecordId, StringComparer.Ordinal);
        var seeded = SeededRows.For(form);
        foreach (var row in seeded)
        {
            Assert.True(stored.Contains(row.GlobalRecordId),
                $"Seeded {form} record {row.GlobalRecordId} is missing from the database; reload with testdata/init.sh");
        }

        var withForeignKey = seeded.Count(row => stored[row.GlobalRecordId].Any(storedRow => storedRow.HasForeignKey));
        output.WriteLine($"Assumptions: {form} seeded rows with a non-null FKEY: {withForeignKey}");
        Assert.Equal(0, withForeignKey);
    }

    /// <summary>
    /// Prints the store's own metadata notes for both forms, the database collation and the relate-field count, and
    /// proves that the store's definition is the one the API serves, page by page and field by field.
    /// </summary>
    [Fact]
    public async Task WritesSeededSchemaNotes()
    {
        await using var host = await StartHostAsync();
        var summaries = await ReadFormSummariesAsync(host);
        var session = new SqlSession(new DataStoreOptions { ConnectionString = fixture.Database.ConnectionString });

        foreach (var form in SeededForms)
        {
            var viewId = summaries[form].ViewId;
            var loaded = await session.WithConnectionAsync(runner => MetadataReader.LoadAsync(runner, viewId), Ct);
            var served = await ReadDefinitionAsync(host, viewId);

            output.WriteLine($"{form}: {loaded.Notes.Count} metadata note(s)");
            foreach (var note in loaded.Notes)
            {
                output.WriteLine($"{note.Section}: {note.Form} {note.Field ?? "(form)"}: {note.Message}");
            }

            Assert.Equal(
                served.Pages.Select(page => page.PageId).ToArray(),
                loaded.Definition.Pages.Select(page => page.PageId).ToArray());
            for (var i = 0; i < served.Pages.Count; i++)
            {
                Assert.Equal(
                    served.Pages[i].Fields.Select(field => field.Name).ToArray(),
                    loaded.Definition.Pages[i].Fields.Select(field => field.Name).ToArray());
            }
        }

        var collation = await QueryAsync<string?>(CollationSql);
        var relateFields = await QueryAsync<int>(RelateFieldCountSql);
        output.WriteLine($"Environment: database collation {collation.SingleOrDefault() ?? "(unknown)"}");
        output.WriteLine($"Assumptions: metaFields rows of type Relate (FieldTypeId 20): {relateFields.SingleOrDefault()}");
    }


    // The test's own statement of the mapping rules, applied in order: encryption, the unsupported names, the
    // aliases, then the column rule. An aliased data type whose column is missing or ambiguous in its page table is
    // unsupported, because the store never writes a column it cannot resolve.
    private static (string FieldType, string Rule) ExpectedFieldType(FieldRow row, CatalogRow? column)
    {
        var name = row.TypeName.Replace(" ", string.Empty, StringComparison.Ordinal);

        if (row.IsEncrypted == true)
        {
            return (UnsupportedType, "encrypted");
        }

        if (UnsupportedTypeNames.Contains(name)
            || name.Contains("GPS", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Geocode", StringComparison.OrdinalIgnoreCase))
        {
            return (UnsupportedType, "unsupported type");
        }

        if (TypeAliases.TryGetValue(name, out var alias))
        {
            if (alias is LabelType or GroupType)
            {
                return (alias, "alias");
            }

            return column is null ? (UnsupportedType, "alias without a column") : (alias, "alias");
        }

        return column is not null && CharacterTypes.Contains(column.TypeName)
            ? (TextType, "column rule")
            : (UnsupportedType, "column rule");
    }

    // sys.columns.max_length counts bytes: two per character for nchar and nvarchar, -1 for (max); ntext and text
    // report a pointer size and are unbounded.
    private static int? ExpectedMaxLength(FieldRow row, CatalogRow column)
    {
        int? metadata = row.MaxLength > 0 ? row.MaxLength : null;

        int? capacity;
        if (IsType(column, "nchar") || IsType(column, "nvarchar"))
        {
            capacity = column.MaxLength == -1 ? null : column.MaxLength / 2;
        }
        else if (IsType(column, "char") || IsType(column, "varchar"))
        {
            capacity = column.MaxLength == -1 ? null : column.MaxLength;
        }
        else if (IsType(column, "ntext") || IsType(column, "text"))
        {
            capacity = null;
        }
        else
        {
            return null;
        }

        return capacity is int limit ? Math.Min(metadata ?? limit, limit) : metadata;
    }

    private static bool IsType(CatalogRow column, string typeName) =>
        string.Equals(column.TypeName, typeName, StringComparison.OrdinalIgnoreCase);

    private static bool SameTypeName(string typeName, string expected) =>
        string.Equals(
            typeName.Replace(" ", string.Empty, StringComparison.Ordinal),
            expected.Replace(" ", string.Empty, StringComparison.Ordinal),
            StringComparison.OrdinalIgnoreCase);

    private static void AssertUnsupported(FieldView field, string expectedType)
    {
        Assert.True(string.Equals(UnsupportedType, field.FieldType, StringComparison.Ordinal),
            $"{field.Name} must have fieldType {UnsupportedType}");
        Assert.True(field.Unsupported, $"{field.Name} is not flagged unsupported");
        Assert.True(string.Equals(expectedType, field.UnsupportedType, StringComparison.Ordinal),
            $"{field.Name} must have unsupportedType {expectedType}");
        Assert.True(field.Options is null, $"{field.Name} must have no option list");
    }

    private static T Require<T>(T? value, string message)
        where T : class =>
        value ?? throw new XunitException(message);

    private static IEnumerable<FieldView> AllFields(DefinitionView definition) =>
        definition.Pages.SelectMany(page => page.Fields);

    private static IReadOnlyDictionary<string, FieldView> FieldsByName(DefinitionView definition)
    {
        var fields = new Dictionary<string, FieldView>(StringComparer.Ordinal);
        foreach (var field in AllFields(definition))
        {
            Assert.True(fields.TryAdd(field.Name, field), $"Definition field {fields.Count + 1} repeats an earlier name");
        }

        return fields;
    }

    private static string Quote(string identifier) => "[" + identifier.Replace("]", "]]", StringComparison.Ordinal) + "]";

    private static Task<ApiHost> StartHostAsync() =>
        ApiHost.StartAsync(new ApiHostOptions { Connection = ApiHostConnection.TestDatabase });

    private async Task<(FormSummaryView Summary, DefinitionView Definition)> ReadOverHttpAsync(string form)
    {
        await using var host = await StartHostAsync();
        var summary = (await ReadFormSummariesAsync(host))[form];
        return (summary, await ReadDefinitionAsync(host, summary.ViewId));
    }

    // GET /api/forms must list both seeded forms, each once, under the ids the fixture read from metaViews.
    private async Task<IReadOnlyDictionary<string, FormSummaryView>> ReadFormSummariesAsync(ApiHost host)
    {
        using var document = await GetJsonAsync(host, "api/forms");
        Assert.Equal(JsonValueKind.Array, document.RootElement.ValueKind);

        var summaries = document.RootElement.EnumerateArray()
            .Select(item => new FormSummaryView(IntMember(item, "viewId"), StringMember(item, "name"), IntMember(item, "pageCount")))
            .ToArray();

        var byName = new Dictionary<string, FormSummaryView>(StringComparer.Ordinal);
        foreach (var form in SeededForms)
        {
            var matches = summaries.Where(item => string.Equals(item.Name, form, StringComparison.Ordinal)).ToArray();
            Assert.True(matches.Length == 1, $"GET /api/forms must return exactly one summary for {form}.");
            var summary = matches[0];
            Assert.Equal(fixture.ViewIds[form], summary.ViewId);
            byName.Add(form, summary);
        }

        return byName;
    }

    // The P2 response is a superset of FormDefinition, so members are read by name and extra members are ignored.
    private async Task<DefinitionView> ReadDefinitionAsync(ApiHost host, int viewId)
    {
        using var document = await GetJsonAsync(host, $"api/forms/{viewId.ToString(CultureInfo.InvariantCulture)}");
        var root = document.RootElement;

        var pages = ArrayMember(root, "pages").Select(page => new PageView(
                IntMember(page, "pageId"),
                StringMember(page, "name"),
                IntMember(page, "position"),
                ArrayMember(page, "fields").Select(ParseField).ToArray()))
            .ToArray();

        return new DefinitionView(IntMember(root, "viewId"), StringMember(root, "name"), pages);
    }

    private static FieldView ParseField(JsonElement field)
    {
        var name = StringMember(field, "name");
        var validation = Member(field, "validation");
        var options = Member(field, "options");

        IReadOnlyList<OptionView>? parsedOptions = null;
        if (options.ValueKind != JsonValueKind.Null)
        {
            Assert.True(options.ValueKind == JsonValueKind.Array, "A definition field's options must be null or an array.");
            parsedOptions = options.EnumerateArray()
                .Select(option =>
                {
                    var value = Member(option, "value");
                    var text = value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : value.GetRawText();
                    return new OptionView(value.ValueKind, text, StringMember(option, "label"));
                })
                .ToArray();
        }

        return new FieldView(
            name,
            StringMember(field, "fieldType"),
            IntMember(field, "pageId"),
            BoolMember(field, "unsupported"),
            NullableStringMember(field, "unsupportedType"),
            NullableIntMember(validation, "maxLength"),
            parsedOptions);
    }

    private async Task<JsonDocument> GetJsonAsync(ApiHost host, string path)
    {
        using var response = await host.Client.GetAsync(path, Ct);
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        var diagnostic = $"{ApiHost.DescribeRequest(response.RequestMessage)} answered {(int)response.StatusCode} "
            + $"({ApiHost.DescribeMediaType(mediaType)}), expected 200 (application/json)";

        try
        {
            var body = await response.Content.ReadAsStringAsync(Ct);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                var code = string.Equals(mediaType, "application/problem+json", StringComparison.OrdinalIgnoreCase)
                    ? ReadProblemCode(body)
                    : null;
                throw new XunitException(code is null ? diagnostic : $"{diagnostic}; problem code: {code}");
            }

            return JsonDocument.Parse(body);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            throw new XunitException($"{diagnostic}; response body could not be read as JSON");
        }
    }

    private static string? ReadProblemCode(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("code", out var member)
                && member.ValueKind == JsonValueKind.String && member.GetString() is { } code && ProblemCodes.IsKnown(code)
                ? code
                : null;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static JsonElement Member(JsonElement element, string name)
    {
        Assert.True(element.ValueKind == JsonValueKind.Object, $"expected an object holding {name}, got {element.ValueKind}");
        Assert.True(element.TryGetProperty(name, out var value), $"member {name} is missing");
        return value;
    }

    private static JsonElement.ArrayEnumerator ArrayMember(JsonElement element, string name)
    {
        var value = Member(element, name);
        Assert.True(value.ValueKind == JsonValueKind.Array, $"{name} is {value.ValueKind}, not an array");
        return value.EnumerateArray();
    }

    private static string StringMember(JsonElement element, string name) =>
        Require(NullableStringMember(element, name), $"{name} is null");

    private static string? NullableStringMember(JsonElement element, string name)
    {
        var value = Member(element, name);
        Assert.True(
            value.ValueKind is JsonValueKind.String or JsonValueKind.Null,
            $"{name} is {value.ValueKind}, not a string or null");
        return value.ValueKind == JsonValueKind.Null ? null : value.GetString();
    }

    private static int IntMember(JsonElement element, string name) =>
        NullableIntMember(element, name) ?? throw new XunitException($"{name} is null");

    private static int? NullableIntMember(JsonElement element, string name)
    {
        var value = Member(element, name);
        if (value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        Assert.True(
            value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _),
            $"{name} must be a 32-bit integer; got JSON kind {value.ValueKind}");
        return value.GetInt32();
    }

    private static bool BoolMember(JsonElement element, string name)
    {
        var value = Member(element, name);
        Assert.True(value.ValueKind is JsonValueKind.True or JsonValueKind.False, $"{name} is {value.ValueKind}, not a boolean");
        return value.GetBoolean();
    }

    private Task<IReadOnlyList<T>> QueryAsync<T>(string sql, object? parameters = null) =>
        fixture.Database.RunAsync<IReadOnlyList<T>>("read the metadata query results", async connection =>
        {
            var rows = await connection.QueryAsync<T>(new CommandDefinition(sql, parameters, cancellationToken: Ct));
            return rows.AsList();
        }, Ct);

    private async Task<FormMetadata> ReadFormMetadataAsync(int viewId)
    {
        var viewName = Assert.Single(await QueryAsync<string>(ViewNameSql, new { viewId }));
        var fields = await QueryAsync<FieldRow>(PageFieldsSql, new { viewId });
        var catalog = new Catalog(await QueryAsync<CatalogRow>(CatalogSql, new { schema = Schema }));
        return new FormMetadata(viewName, fields, catalog);
    }

    // The distinct invariant texts of the code column; NULL is blank and case variants stay distinct.
    private async Task<HashSet<string>> ReadCodeTextsAsync(string table, string column)
    {
        var sql = $"SELECT {Quote(column)} FROM {Quote(Schema)}.{Quote(table)}";

        return await fixture.Database.RunAsync("read the code texts", async connection =>
        {
            await using var reader = await connection.ExecuteReaderAsync(new CommandDefinition(sql, cancellationToken: Ct));

            var texts = new HashSet<string>(StringComparer.Ordinal);
            while (await reader.ReadAsync(Ct))
            {
                texts.Add(await reader.IsDBNullAsync(0, Ct)
                    ? string.Empty
                    : Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture) ?? string.Empty);
            }

            return texts;
        }, Ct);
    }

    // The metaFields rows of one form's pages, with the catalog they are resolved against.
    private sealed record FormMetadata(string ViewName, IReadOnlyList<FieldRow> Fields, Catalog Catalog)
    {
        // A page table is the form name followed by the PageId (C-23), found in the catalog.
        public CatalogTable? PageTable(int pageId) =>
            Catalog.FindTable(ViewName + pageId.ToString(CultureInfo.InvariantCulture));

        public CatalogRow? ColumnOf(FieldRow row) =>
            row.PageId is int pageId ? PageTable(pageId)?.FindColumn(row.Name) : null;
    }

    private sealed class Catalog
    {
        private readonly Dictionary<string, CatalogTable> tables = new(StringComparer.Ordinal);

        public Catalog(IEnumerable<CatalogRow> rows)
        {
            foreach (var group in rows.GroupBy(row => row.TableName, StringComparer.Ordinal))
            {
                tables.Add(group.Key, new CatalogTable(group.Key, [.. group]));
            }
        }

        public CatalogTable? FindTable(string name) =>
            ResolveName(tables.Keys, name) is { } spelling ? tables[spelling] : null;
    }

    private sealed class CatalogTable(string name, IReadOnlyList<CatalogRow> columns)
    {
        public string Name { get; } = name;

        public CatalogRow? FindColumn(string columnName) =>
            ResolveName(columns.Select(column => column.ColumnName), columnName) is { } spelling
                ? columns.First(column => string.Equals(column.ColumnName, spelling, StringComparison.Ordinal))
                : null;
    }

    // Ordinal match first; otherwise the one case-insensitive candidate. Two or more candidates, possible only under
    // a case-sensitive collation, are ambiguous and resolve to nothing, as the store treats them.
    private static string? ResolveName(IEnumerable<string> candidates, string name)
    {
        var all = candidates.ToArray();
        if (all.FirstOrDefault(candidate => string.Equals(candidate, name, StringComparison.Ordinal)) is { } exact)
        {
            return exact;
        }

        var folded = all.Where(candidate => string.Equals(candidate, name, StringComparison.OrdinalIgnoreCase)).ToArray();
        return folded.Length == 1 ? folded[0] : null;
    }

    // Dapper binds these by column name; the types are those of the seeded metadata schema and sys.columns.
    private sealed class PageRow
    {
        public int PageId { get; set; }

        public string Name { get; set; } = string.Empty;

        public short Position { get; set; }
    }

    private sealed record PagelessFieldRow(string Name, string? TypeName);

    private sealed class FieldRow
    {
        public string Name { get; set; } = string.Empty;

        public string TypeName { get; set; } = string.Empty;

        public bool? IsEncrypted { get; set; }

        public int? PageId { get; set; }

        public short? MaxLength { get; set; }

        public string? SourceTableName { get; set; }

        public string? TextColumnName { get; set; }

        public bool? Sort { get; set; }
    }

    private sealed class CatalogRow
    {
        public string TableName { get; set; } = string.Empty;

        public string ColumnName { get; set; } = string.Empty;

        public string TypeName { get; set; } = string.Empty;

        public short MaxLength { get; set; }
    }

    private sealed record FormSummaryView(int ViewId, string Name, int PageCount);

    private sealed record DefinitionView(int ViewId, string Name, IReadOnlyList<PageView> Pages);

    private sealed record PageView(int PageId, string Name, int Position, IReadOnlyList<FieldView> Fields);

    private sealed record FieldView(
        string Name,
        string FieldType,
        int PageId,
        bool Unsupported,
        string? UnsupportedType,
        int? MaxLength,
        IReadOnlyList<OptionView>? Options);

    private sealed record OptionView(JsonValueKind ValueKind, string Value, string Label);
}
