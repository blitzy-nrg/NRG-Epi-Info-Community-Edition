using System.Data;
using System.Text.RegularExpressions;
using EpiInfo.Data.Metadata;
using EpiInfo.Data.Records;
using EpiInfo.Data.Search;
using EpiInfo.Data.Sql;
using EpiInfo.Domain.Contracts;
using EpiInfo.Domain.Metadata;
using Xunit;

namespace EpiInfo.Data.Tests;

/// <summary>
/// Database-free tests of the statement text the SQL Server store builds: the physical-name resolution, the write
/// statements, the record reads and the search, all over one synthetic form taken through the production pipeline
/// (<see cref="PhysicalSchema.Resolve"/>, <see cref="FormDefinitionBuilder.Build"/>, <see cref="FormSchema.Create"/>).
/// </summary>
/// <remarks>
/// <para>
/// The reserved-word round trip against SQL Server is not run (gap G-03): no seeded field name is a reserved word,
/// and the seed database takes no schema or metadata change. These tests stand in for it: the synthetic catalog
/// holds the columns <c>Select</c>, <c>Order</c> and <c>Weird]Name</c>, and every insert, update, read and search
/// statement must name them bracket-quoted and hold no value. The seeded round trips use the same builders.
/// </para>
/// <para>
/// The synthetic form <c>Synth</c> mirrors the seeded column types. Its page order (12, 11, 13) differs from its
/// PageId order, page 13 has no table, and its catalog holds an ordinal-versus-case-insensitive pair, a lowercase
/// spelling of a metadata name, an ambiguous case pair and a missing column.
/// </para>
/// </remarks>
public sealed class StatementBuilderTests
{
    private const string FormName = "Synth";

    // A text value that would end a literal and comment out the rest of a statement if it were ever inlined.
    private const string Sentinel = "sv-'quote';--tail";

    private const string RecordId = "c0ffee00-0000-4000-8000-00000000abcd";

    private const string StampName = "synth-user";

    private const string NotesValue = "notes-value";

    private static readonly DateTime StampTime = new(2024, 5, 6, 7, 8, 9);

    private static readonly DateTime DateValue = new(2012, 1, 15);

    // Text that a bound value carries; none of it may appear in any command text.
    private static readonly string[] ValueFragments =
    [
        "sv-", "sv%", ";--", "--", "quote", "tail", "98.25", "2012", "1700", NotesValue, StampName, "c0ffee",
        RecordWriter.AppLockResourcePrefix,
    ];

    // Names the resolution must leave out of every statement: the ambiguous pair, the second spelling of Case, the
    // missing column, the field of the page without a table, the label, the code table and the unrelated table.
    private static readonly string[] AbsentIdentifiers =
    [
        "[dup]", "[DUP]", "[Dup]", "[CASE]", "[Gone]", "[Orphan]", "Synth13", "[Heading]", "[codeloosestoolsperday]",
        "[Unrelated]", "[LooseStoolsPerDay]",
    ];

    // A [Synth...] or [SYNTH...] table name that is not written as [dbo].[...].
    private static readonly Regex UnqualifiedFormTable = new(@"(?<!\[dbo\]\.)\[(?i:synth)[0-9]*\]", RegexOptions.CultureInvariant);

    // Every schema-qualified object reference, capturing the quoted name with its doubled brackets.
    private static readonly Regex QualifiedReference = new(@"\[dbo\]\.(\[(?:[^\]]|\]\])+\])", RegexOptions.CultureInvariant);

    // Every statement the store builds for the synthetic form, by the name StatementText knows.
    private static readonly string[] StatementNames =
    [
        "AppLock",
        "LockedStatusSelect",
        "BaseInsert",
        "PageInsert.Synth12",
        "PageInsert.Synth11",
        "PageUpdate.Synth12",
        "PageUpdate.Synth11",
        "PageRepairInsert.Synth12",
        "PageRepairInsert.Synth11",
        "BaseStampUpdate",
        "SoftDelete",
        "Count.Active",
        "Count.All",
        "ByIdBase",
        "PageRows",
        "At.Active",
        "At.All",
        "ListCount.Active",
        "ListCount.Query",
        "ListCount.QueryAll",
        "ListPage.Active",
        "ListPage.All",
        "ListPage.Query",
        "Search.Equality.Count",
        "Search.Equality.Query",
        "Search.EqualityAll.Count",
        "Search.EqualityAll.Query",
        "Search.Wildcard.Query",
        "Search.Percent.Query",
        "Search.CrossPage.Query",
        "Search.Operators.Query",
    ];

    /// <summary>The rows of <see cref="Every_statement_quotes_identifiers_from_the_resolution_and_holds_no_value"/>.</summary>
    public static TheoryData<string> Statements => new(StatementNames);

    // ---------------------------------------------------------------------------------------------------------
    // Every statement
    // ---------------------------------------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Statements))]
    public void Every_statement_quotes_identifiers_from_the_resolution_and_holds_no_value(string statement)
    {
        var sql = StatementText(Synth(), statement);

        Assert.DoesNotContain("[Weird]Name]", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("LOWER(", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("UPPER(", sql, StringComparison.OrdinalIgnoreCase);

        foreach (var fragment in ValueFragments)
        {
            Assert.DoesNotContain(fragment, sql, StringComparison.Ordinal);
        }

        foreach (var identifier in AbsentIdentifiers)
        {
            Assert.DoesNotContain(identifier, sql, StringComparison.Ordinal);
        }

        AssertObjectReferences(sql, "[Synth]", "[Synth12]", "[Synth11]");
    }

    [Fact]
    public void Every_base_reference_uses_the_catalog_spelling_of_the_base_table()
    {
        var pipeline = Build(catalog => catalog.Select(
            row => row.TableName == FormName ? row with { TableName = "SYNTH" } : row));

        Assert.Equal("SYNTH", pipeline.Resolution.BaseTable);
        Assert.Equal("[dbo].[SYNTH]", pipeline.Schema.BaseRef);

        foreach (var statement in StatementNames)
        {
            var sql = StatementText(pipeline, statement);
            Assert.DoesNotContain("[dbo].[Synth]", sql, StringComparison.Ordinal);
            AssertObjectReferences(sql, "[SYNTH]", "[Synth12]", "[Synth11]");

            if (ReferencesBaseTable(statement))
            {
                Assert.Contains("[dbo].[SYNTH]", sql, StringComparison.Ordinal);
            }
        }

        var resource = Assert.Single(RecordWriter.BindLockResource(pipeline.Schema).Entries);
        Assert.Equal(new DbParameterEntry("res", "EpiInfo/SYNTH", DbType.String, 255), resource);
    }

    // ---------------------------------------------------------------------------------------------------------
    // Identifiers and physical resolution
    // ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void An_ordinal_column_match_wins_over_a_case_insensitive_one()
    {
        var pipeline = Synth();

        var raw = RawOf(pipeline, "Case");
        Assert.Equal(ColumnStatus.Resolved, raw.Column.Status);
        Assert.Equal("Case", raw.Column.CatalogName);
        Assert.Equal("Case", pipeline.Schema.GetField("Case").Column.CatalogName);

        var rows = Normalize(RecordReader.BuildPageRows(pipeline.Schema));
        Assert.Contains("p0.[Case] AS [f5]", rows, StringComparison.Ordinal);
        Assert.DoesNotContain("[CASE]", rows, StringComparison.Ordinal);
    }

    [Fact]
    public void A_metadata_name_falls_back_to_the_single_case_insensitive_catalog_spelling()
    {
        var pipeline = Synth();

        var raw = RawOf(pipeline, "LooseStoolsPerDay");
        Assert.Equal(ColumnStatus.Resolved, raw.Column.Status);
        Assert.Equal("loosestoolsperday", raw.Column.CatalogName);
        Assert.Equal(255, raw.Column.CharacterCapacity);

        var field = pipeline.Schema.GetField("LooseStoolsPerDay");
        Assert.Equal("LooseStoolsPerDay", field.Name);
        Assert.Equal("loosestoolsperday", field.Column.CatalogName);
        Assert.Equal(FieldType.LegalValues, field.FieldType);
        Assert.Equal("Synth11", field.Page.Table);

        var definition = FieldOf(pipeline, "LooseStoolsPerDay");
        Assert.Equal(FieldType.LegalValues, definition.FieldType);
        Assert.Equal(new[] { "1", "2" }, definition.Options!.Select(option => option.Label));

        var codeTable = pipeline.Resolution.CodeTables[raw.FieldId];
        Assert.Equal(new CodeTableRef("codeloosestoolsperday", "loosestoolsperday", "nvarchar"), codeTable);

        var rows = Normalize(RecordReader.BuildPageRows(pipeline.Schema));
        Assert.Contains("p1.[loosestoolsperday] AS [f9]", rows, StringComparison.Ordinal);
    }

    [Fact]
    public void Two_case_insensitive_candidates_without_an_ordinal_match_leave_the_field_unsupported()
    {
        var pipeline = Synth();

        Assert.Equal(ColumnStatus.Ambiguous, RawOf(pipeline, "Dup").Column.Status);

        var definition = FieldOf(pipeline, "Dup");
        Assert.Equal(FieldType.Unsupported, definition.FieldType);
        Assert.True(definition.Unsupported);
        Assert.Equal("Text", definition.UnsupportedType);
        Assert.False(pipeline.Schema.TryGetField("Dup", out _));
        Assert.DoesNotContain(pipeline.Schema.Fields, field => field.Name == "Dup");

        Assert.Contains(pipeline.Notes, note => note.Section == MetadataNote.SeededSchema && note.Field == "Dup");
    }

    [Fact]
    public void A_column_missing_from_its_page_table_leaves_the_field_unsupported_and_noted()
    {
        var pipeline = Synth();

        Assert.Equal(ColumnStatus.Missing, RawOf(pipeline, "Gone").Column.Status);

        var definition = FieldOf(pipeline, "Gone");
        Assert.Equal(FieldType.Unsupported, definition.FieldType);
        Assert.Equal("Text", definition.UnsupportedType);
        Assert.False(pipeline.Schema.TryGetField("Gone", out _));

        Assert.Contains(pipeline.Notes, note => note.Section == MetadataNote.SeededSchema && note.Field == "Gone");
    }

    [Fact]
    public void A_missing_page_table_leaves_its_page_out_of_the_schema_and_its_fields_unsupported()
    {
        var pipeline = Synth();

        Assert.Equal(ColumnStatus.NoPageTable, RawOf(pipeline, "Orphan").Column.Status);
        Assert.Equal(FieldType.Unsupported, FieldOf(pipeline, "Orphan").FieldType);
        Assert.Equal("Text", FieldOf(pipeline, "Orphan").UnsupportedType);

        var resolved = Assert.Single(pipeline.Resolution.Pages, page => page.PageId == 13);
        Assert.Null(resolved.Table);
        Assert.Null(resolved.GlobalRecordIdColumn);
        Assert.DoesNotContain(pipeline.Schema.Pages, page => page.PageId == 13);
        Assert.False(pipeline.Schema.TryGetField("Orphan", out _));

        // The definition keeps every page, even one whose table is missing.
        Assert.Contains(pipeline.Built.Definition.Pages, page => page.PageId == 13);
        Assert.Contains(
            pipeline.Notes,
            note => note.Section == MetadataNote.SeededSchema && note.Message.Contains("Synth13", StringComparison.Ordinal));
    }

    [Fact]
    public void A_label_has_no_column_and_a_system_row_stays_out_of_the_definition()
    {
        var pipeline = Synth();

        // A label on a page with a table finds no column, which the store records as Missing; the mapper never
        // reads the column of a label, so NotApplicable would be equally correct.
        var heading = RawOf(pipeline, "Heading");
        Assert.Contains(heading.Column.Status, new[] { ColumnStatus.Missing, ColumnStatus.NotApplicable });
        Assert.Equal(FieldType.Label, FieldOf(pipeline, "Heading").FieldType);
        Assert.False(pipeline.Schema.TryGetField("Heading", out _));

        Assert.Equal(ColumnStatus.NotApplicable, RawOf(pipeline, "UniqueKey").Column.Status);
        Assert.DoesNotContain(
            pipeline.Built.Definition.Pages.SelectMany(page => page.Fields),
            field => field.Name == "UniqueKey");
        Assert.False(pipeline.Schema.TryGetField("UniqueKey", out _));
    }

    [Fact]
    public void Pages_follow_metaPages_position_not_PageId()
    {
        var pipeline = Synth();

        Assert.Equal(new[] { 12, 11, 13 }, pipeline.Built.Definition.Pages.Select(page => page.PageId));
        Assert.Equal(new[] { "Synth12", "Synth11" }, pipeline.Schema.Pages.Select(page => page.Table));
        Assert.Equal(new[] { "p0", "p1" }, pipeline.Schema.Pages.Select(page => page.Alias));
        Assert.All(pipeline.Schema.Pages, page => Assert.Equal("GlobalRecordId", page.GlobalRecordIdColumn));
    }

    [Fact]
    public void Data_fields_and_grid_columns_follow_page_position_then_tab_order()
    {
        var pipeline = Synth();
        string[] grid = ["Select", "Order", "Weird]Name", "Fever", "Notes", "Case", "Extra1", "Extra2"];

        Assert.Equal(grid, pipeline.Built.Definition.GridColumns);
        Assert.Equal(grid, pipeline.Schema.GridFields.Select(field => field.Name));
        Assert.Equal(grid.Concat(new[] { "Choice", "LooseStoolsPerDay" }), pipeline.Schema.Fields.Select(field => field.Name));
        Assert.Equal(Enumerable.Range(0, 10), pipeline.Schema.Fields.Select(field => field.Index));
        Assert.All(pipeline.Schema.GridFields, field => Assert.Equal("Synth12", field.Page.Table));

        // Field names resolve ignoring case to the stored spelling.
        Assert.Equal("Weird]Name", pipeline.Schema.GetField("WEIRD]NAME").Name);
    }

    [Fact]
    public void The_base_columns_resolve_with_every_stamp_column()
    {
        var schema = Synth().Schema;

        Assert.Equal("Synth", schema.BaseTable);
        Assert.Equal("[dbo].[Synth]", schema.BaseRef);
        Assert.Equal("UniqueKey", schema.UniqueKey.CatalogName);
        Assert.Equal("RecStatus", schema.RecStatus.CatalogName);
        Assert.Equal("GlobalRecordId", schema.GlobalRecordId.CatalogName);
        Assert.Equal("FKEY", schema.ForeignKey.CatalogName);
        Assert.Equal("FirstSaveLogonName", schema.FirstSaveLogonName?.CatalogName);
        Assert.Equal("FirstSaveTime", schema.FirstSaveTime?.CatalogName);
        Assert.Equal("LastSaveLogonName", schema.LastSaveLogonName?.CatalogName);
        Assert.Equal("LastSaveTime", schema.LastSaveTime?.CatalogName);
    }

    // ---------------------------------------------------------------------------------------------------------
    // RecordWriter
    // ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void The_application_lock_waits_for_an_exclusive_transaction_lock_named_after_the_base_table()
    {
        var sql = Normalize(RecordWriter.AppLockStatement);

        Assert.Contains("EXEC @r = sp_getapplock", sql, StringComparison.Ordinal);
        Assert.Contains("@Resource = @res", sql, StringComparison.Ordinal);
        Assert.Contains("@LockMode = 'Exclusive'", sql, StringComparison.Ordinal);
        Assert.Contains("@LockOwner = 'Transaction'", sql, StringComparison.Ordinal);
        Assert.Contains("@LockTimeout = -1", sql, StringComparison.Ordinal);
        Assert.EndsWith("SELECT @r;", sql, StringComparison.Ordinal);

        var resource = Assert.Single(RecordWriter.BindLockResource(Synth().Schema).Entries);
        Assert.Equal(new DbParameterEntry("res", "EpiInfo/Synth", DbType.String, 255), resource);
    }

    [Fact]
    public void The_locked_status_read_holds_the_base_row_exclusively()
    {
        var schema = Synth().Schema;
        var sql = Normalize(RecordWriter.BuildLockedStatusSelect(schema));

        Assert.Equal("SELECT [RecStatus] FROM [dbo].[Synth] WITH (XLOCK, ROWLOCK, HOLDLOCK) WHERE [GlobalRecordId] = @id", sql);

        var id = Assert.Single(RecordWriter.BindRecordId(RecordId).Entries);
        Assert.Equal(new DbParameterEntry("id", RecordId, DbType.String, -1), id);
    }

    [Fact]
    public void The_locked_status_read_returns_null_when_no_base_row_matches()
    {
        Assert.Null(RecordWriter.ReadLockedStatus(Synth().Schema, []));
    }

    [Theory]
    [InlineData((short)1)]
    [InlineData((short)0)]
    public void The_locked_status_read_uses_the_catalog_spelling_for_a_single_base_row(short status)
    {
        var schema = Build(catalog => catalog.Select(row => row.TableName == FormName && row.ColumnName == "RecStatus"
            ? row with { ColumnName = "RECSTATUS" }
            : row)).Schema;
        var row = new Dictionary<string, object?>(StringComparer.Ordinal) { ["RECSTATUS"] = status };

        Assert.Equal((int)status, RecordWriter.ReadLockedStatus(schema, [row]));
    }

    [Fact]
    public void The_locked_status_read_rejects_two_matching_base_rows_with_a_value_free_message()
    {
        var schema = Synth().Schema;
        var first = new Dictionary<string, object?> { ["RecStatus"] = (short)1 };
        var second = new Dictionary<string, object?> { ["RecStatus"] = (short)0 };

        var error = Assert.Throws<InvalidOperationException>(() => RecordWriter.ReadLockedStatus(schema, [first, second]));

        Assert.Equal("More than one base row has the record id.", error.Message);
    }

    [Fact]
    public void The_locked_status_read_rejects_a_row_missing_the_status_column()
    {
        var schema = Synth().Schema;
        var row = new Dictionary<string, object?>();

        var error = Assert.Throws<InvalidOperationException>(() => RecordWriter.ReadLockedStatus(schema, [row]));

        Assert.Equal("The locked status read returned a row without its columns.", error.Message);
    }

    [Fact]
    public void The_base_insert_writes_the_key_status_null_parent_and_every_stamp_and_returns_the_identity()
    {
        var schema = Synth().Schema;
        var sql = Normalize(RecordWriter.BuildBaseInsert(schema));

        var expected = "INSERT INTO [dbo].[Synth] ([GlobalRecordId], [RecStatus], [FKEY], "
            + "[FirstSaveLogonName], [FirstSaveTime], [LastSaveLogonName], [LastSaveTime]) "
            + "OUTPUT INSERTED.[UniqueKey] VALUES (@id, @rs, NULL, @sn, @st, @sn, @st)";
        Assert.Equal(expected, sql);

        var entries = RecordWriter.BindBaseInsert(schema, RecordId, new SaveStamp(StampName, StampTime)).Entries;
        Assert.Equal(
            new[]
            {
                new DbParameterEntry("id", RecordId, DbType.String, -1),
                new DbParameterEntry("rs", (short)1, DbType.Int16, null),
                new DbParameterEntry("sn", StampName, DbType.String, 255),
                new DbParameterEntry("st", StampTime, DbType.DateTime, null),
            },
            entries);
    }

    [Fact]
    public void The_base_insert_writes_each_stamp_column_only_when_that_column_exists()
    {
        var schema = Build(WithoutBaseColumns("FirstSaveLogonName", "LastSaveTime")).Schema;
        Assert.Null(schema.FirstSaveLogonName);
        Assert.Null(schema.LastSaveTime);

        var sql = Normalize(RecordWriter.BuildBaseInsert(schema));
        var expected = "INSERT INTO [dbo].[Synth] ([GlobalRecordId], [RecStatus], [FKEY], "
            + "[FirstSaveTime], [LastSaveLogonName]) OUTPUT INSERTED.[UniqueKey] VALUES (@id, @rs, NULL, @st, @sn)";
        Assert.Equal(expected, sql);
        Assert.DoesNotContain("[FirstSaveLogonName]", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("[LastSaveTime]", sql, StringComparison.Ordinal);

        var entries = RecordWriter.BindBaseInsert(schema, RecordId, new SaveStamp(StampName, StampTime)).Entries;
        Assert.Equal(new[] { "id", "rs", "sn", "st" }, entries.Select(entry => entry.Name));

        var bare = Build(WithoutBaseColumns(BaseColumnNames.Stamps.ToArray())).Schema;
        Assert.Equal(
            "INSERT INTO [dbo].[Synth] ([GlobalRecordId], [RecStatus], [FKEY]) OUTPUT INSERTED.[UniqueKey] VALUES (@id, @rs, NULL)",
            Normalize(RecordWriter.BuildBaseInsert(bare)));
        var bareEntries = RecordWriter.BindBaseInsert(bare, RecordId, new SaveStamp(StampName, StampTime)).Entries;
        Assert.Equal(new[] { "id", "rs" }, bareEntries.Select(entry => entry.Name));
    }

    [Fact]
    public void A_page_insert_names_only_the_supplied_columns_and_binds_each_value_by_its_column()
    {
        var schema = Synth().Schema;
        var pages = RecordWriter.GroupValues(schema, AllPageValues(), everyPage: true);
        Assert.Equal(new[] { "Synth12", "Synth11" }, pages.Select(page => page.Page.Table));

        var first = pages[0];
        var firstSql = Normalize(RecordWriter.BuildPageInsert(first.Page, FieldsOf(first)));
        var firstExpected = "INSERT INTO [dbo].[Synth12] ([GlobalRecordId], "
            + "[Select], [Order], [Weird]]Name], [Fever], [Notes]) VALUES (@id, @v0, @v1, @v2, @v3, @v4)";
        Assert.Equal(firstExpected, firstSql);
        Assert.DoesNotContain("[Case]", firstSql, StringComparison.Ordinal);
        Assert.Equal(
            new[]
            {
                new DbParameterEntry("id", RecordId, DbType.String, -1),
                new DbParameterEntry("v0", Sentinel, DbType.String, 4000),
                new DbParameterEntry("v1", 98.25d, DbType.Double, null),
                new DbParameterEntry("v2", DateValue, DbType.DateTime, null),
                new DbParameterEntry("v3", true, DbType.Boolean, null),
                new DbParameterEntry("v4", NotesValue, DbType.String, -1),
            },
            RecordWriter.BindPageValues(RecordId, first.Fields).Entries);

        var second = pages[1];
        var secondSql = Normalize(RecordWriter.BuildPageInsert(second.Page, FieldsOf(second)));
        Assert.Equal(
            "INSERT INTO [dbo].[Synth11] ([GlobalRecordId], [Choice], [loosestoolsperday]) VALUES (@id, @v0, @v1)",
            secondSql);
        Assert.Equal(
            new[]
            {
                new DbParameterEntry("id", RecordId, DbType.String, -1),
                new DbParameterEntry("v0", (short)1, DbType.Int16, null),
                new DbParameterEntry("v1", "2", DbType.String, 255),
            },
            RecordWriter.BindPageValues(RecordId, second.Fields).Entries);
    }

    [Fact]
    public void A_page_insert_without_supplied_values_writes_the_key_only()
    {
        var schema = Synth().Schema;
        var pages = RecordWriter.GroupValues(schema, new Dictionary<string, object?>(), everyPage: true);

        Assert.Equal(
            new[]
            {
                "INSERT INTO [dbo].[Synth12] ([GlobalRecordId]) VALUES (@id)",
                "INSERT INTO [dbo].[Synth11] ([GlobalRecordId]) VALUES (@id)",
            },
            pages.Select(page => Normalize(RecordWriter.BuildPageInsert(page.Page, FieldsOf(page)))));
    }

    [Fact]
    public void A_page_update_sets_only_the_supplied_columns_and_binds_a_supplied_null_with_the_family_type()
    {
        var schema = Synth().Schema;

        var choiceOnly = Assert.Single(RecordWriter.GroupValues(
            schema, new Dictionary<string, object?> { ["Choice"] = null }, everyPage: false));
        var sql = Normalize(RecordWriter.BuildPageUpdate(choiceOnly.Page, FieldsOf(choiceOnly)));
        Assert.Equal("UPDATE [dbo].[Synth11] SET [Choice] = @v0 WHERE [GlobalRecordId] = @id", sql);
        Assert.DoesNotContain("[loosestoolsperday]", sql, StringComparison.Ordinal);
        Assert.Equal(
            new[]
            {
                new DbParameterEntry("id", RecordId, DbType.String, -1),
                new DbParameterEntry("v0", null, DbType.Int16, null),
            },
            RecordWriter.BindPageValues(RecordId, choiceOnly.Fields).Entries);

        var reserved = Assert.Single(RecordWriter.GroupValues(schema, ReservedWordValues(), everyPage: false));
        Assert.Equal(
            "UPDATE [dbo].[Synth12] SET [Select] = @v0, [Order] = @v1, [Weird]]Name] = @v2 WHERE [GlobalRecordId] = @id",
            Normalize(RecordWriter.BuildPageUpdate(reserved.Page, FieldsOf(reserved))));
        Assert.Equal(
            new[]
            {
                new DbParameterEntry("id", RecordId, DbType.String, -1),
                new DbParameterEntry("v0", Sentinel, DbType.String, 4000),
                new DbParameterEntry("v1", null, DbType.Double, null),
                new DbParameterEntry("v2", DateValue, DbType.DateTime, null),
            },
            RecordWriter.BindPageValues(RecordId, reserved.Fields).Entries);
    }

    [Fact]
    public void A_page_repair_insert_takes_the_key_from_the_base_row_and_binds_only_the_supplied_values()
    {
        var schema = Synth().Schema;
        var page = Assert.Single(RecordWriter.GroupValues(schema, ReservedWordValues(), everyPage: false));
        var sql = Normalize(RecordWriter.BuildPageRepairInsert(schema, page.Page, FieldsOf(page)));

        var expected = "INSERT INTO [dbo].[Synth12] ([GlobalRecordId], [Select], [Order], [Weird]]Name])"
            + " SELECT b.[GlobalRecordId], @v0, @v1, @v2 FROM [dbo].[Synth] AS b WHERE b.[GlobalRecordId] = @id";
        Assert.Equal(expected, sql);
    }

    [Fact]
    public void The_base_stamp_update_writes_only_the_present_last_save_stamps()
    {
        var schema = Synth().Schema;
        var sql = Normalize(RecordWriter.BuildBaseStampUpdate(schema)
            ?? throw new InvalidOperationException("The synthetic base table has both last-save columns."));

        Assert.Equal(
            "UPDATE [dbo].[Synth] SET [LastSaveLogonName] = @sn, [LastSaveTime] = @st WHERE [GlobalRecordId] = @id",
            sql);
        foreach (var unchanged in new[] { "[FirstSaveLogonName]", "[FirstSaveTime]", "[FKEY]", "[RecStatus]" })
        {
            Assert.DoesNotContain(unchanged, sql, StringComparison.Ordinal);
        }

        Assert.Equal(
            new[]
            {
                new DbParameterEntry("id", RecordId, DbType.String, -1),
                new DbParameterEntry("sn", StampName, DbType.String, 255),
                new DbParameterEntry("st", StampTime, DbType.DateTime, null),
            },
            RecordWriter.BindBaseStampUpdate(schema, RecordId, new SaveStamp(StampName, StampTime)).Entries);

        var nameOnly = Build(WithoutBaseColumns("LastSaveTime")).Schema;
        Assert.Equal(
            "UPDATE [dbo].[Synth] SET [LastSaveLogonName] = @sn WHERE [GlobalRecordId] = @id",
            Normalize(RecordWriter.BuildBaseStampUpdate(nameOnly)
                ?? throw new InvalidOperationException("The variant keeps LastSaveLogonName.")));

        var neither = Build(WithoutBaseColumns("LastSaveLogonName", "LastSaveTime")).Schema;
        Assert.Null(RecordWriter.BuildBaseStampUpdate(neither));
    }

    [Fact]
    public void The_soft_delete_sets_the_status_and_last_save_stamps_on_the_base_row_only()
    {
        var schema = Synth().Schema;
        var sql = Normalize(RecordWriter.BuildSoftDelete(schema));

        Assert.Equal(
            "UPDATE [dbo].[Synth] SET [RecStatus] = @rs, [LastSaveLogonName] = @sn, [LastSaveTime] = @st "
            + "OUTPUT INSERTED.[GlobalRecordId] WHERE [GlobalRecordId] = @id",
            sql);
        Assert.DoesNotContain("[dbo].[Synth1", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("[FirstSave", sql, StringComparison.Ordinal);

        Assert.Equal(
            new[]
            {
                new DbParameterEntry("id", RecordId, DbType.String, -1),
                new DbParameterEntry("rs", (short)0, DbType.Int16, null),
                new DbParameterEntry("sn", StampName, DbType.String, 255),
                new DbParameterEntry("st", StampTime, DbType.DateTime, null),
            },
            RecordWriter.BindSoftDelete(schema, RecordId, new SaveStamp(StampName, StampTime)).Entries);

        var unstamped = Build(WithoutBaseColumns("LastSaveLogonName", "LastSaveTime")).Schema;
        Assert.Equal(
            "UPDATE [dbo].[Synth] SET [RecStatus] = @rs OUTPUT INSERTED.[GlobalRecordId] WHERE [GlobalRecordId] = @id",
            Normalize(RecordWriter.BuildSoftDelete(unstamped)));
    }

    // ---------------------------------------------------------------------------------------------------------
    // RecordReader
    // ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void The_count_restricts_to_active_records_unless_deleted_records_are_included()
    {
        var schema = Synth().Schema;

        Assert.Equal(
            "SELECT COUNT(*) FROM [dbo].[Synth] AS b WHERE b.[RecStatus] = 1",
            Normalize(RecordReader.BuildCount(schema, includeDeleted: false)));

        var all = Normalize(RecordReader.BuildCount(schema, includeDeleted: true));
        Assert.Equal("SELECT COUNT(*) FROM [dbo].[Synth] AS b WHERE 1 = 1", all);
        Assert.DoesNotContain("[RecStatus] = 1", all, StringComparison.Ordinal);
    }

    [Fact]
    public void The_read_by_id_takes_the_base_row_with_its_own_status_position_over_UniqueKey()
    {
        var sql = Normalize(RecordReader.BuildByIdBase(Synth().Schema));

        Assert.StartsWith("SELECT TOP (1) b.[GlobalRecordId] AS [GlobalRecordId]", sql, StringComparison.Ordinal);
        Assert.Contains("FROM [dbo].[Synth] AS b WHERE b.[GlobalRecordId] = @id", sql, StringComparison.Ordinal);
        Assert.Contains(
            "(SELECT COUNT(*) FROM [dbo].[Synth] AS c WHERE c.[UniqueKey] <= b.[UniqueKey] "
            + "AND (b.[RecStatus] = 0 OR c.[RecStatus] = 1)) AS [Position]",
            sql,
            StringComparison.Ordinal);
        Assert.Contains(
            "(SELECT COUNT(*) FROM [dbo].[Synth] AS c WHERE (b.[RecStatus] = 0 OR c.[RecStatus] = 1)) AS [Count]",
            sql,
            StringComparison.Ordinal);
        Assert.EndsWith("ORDER BY b.[UniqueKey]", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("JOIN", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void The_page_rows_read_every_data_column_through_left_joins_of_the_resolved_pages()
    {
        var sql = Normalize(RecordReader.BuildPageRows(Synth().Schema));

        string[] columns =
        [
            "p0.[Select] AS [f0]", "p0.[Order] AS [f1]", "p0.[Weird]]Name] AS [f2]", "p0.[Fever] AS [f3]",
            "p0.[Notes] AS [f4]", "p0.[Case] AS [f5]", "p0.[Extra1] AS [f6]", "p0.[Extra2] AS [f7]",
            "p1.[Choice] AS [f8]", "p1.[loosestoolsperday] AS [f9]",
        ];
        Assert.StartsWith("SELECT " + string.Join(", ", columns) + " FROM [dbo].[Synth] AS b", sql, StringComparison.Ordinal);

        const string FirstJoin = "LEFT JOIN [dbo].[Synth12] AS p0 ON p0.[GlobalRecordId] = b.[GlobalRecordId]";
        const string SecondJoin = "LEFT JOIN [dbo].[Synth11] AS p1 ON p1.[GlobalRecordId] = b.[GlobalRecordId]";
        Assert.Contains(FirstJoin + " " + SecondJoin, sql, StringComparison.Ordinal);
        Assert.EndsWith("WHERE b.[UniqueKey] = @uk", sql, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, "WHERE b.[RecStatus] = 1 ORDER BY b.[UniqueKey] OFFSET @offset ROWS FETCH NEXT 1 ROWS ONLY")]
    [InlineData(true, "WHERE 1 = 1 ORDER BY b.[UniqueKey] OFFSET @offset ROWS FETCH NEXT 1 ROWS ONLY")]
    public void The_read_at_a_position_offsets_the_selected_set_in_UniqueKey_order(bool includeDeleted, string tail)
    {
        var sql = Normalize(RecordReader.BuildAt(Synth().Schema, includeDeleted));

        Assert.EndsWith("FROM [dbo].[Synth] AS b " + tail, sql, StringComparison.Ordinal);
        Assert.DoesNotContain("JOIN", sql, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_list_without_q_reads_the_grid_page_only_and_applies_no_LIKE(bool includeDeleted)
    {
        var schema = Synth().Schema;

        Assert.Equal(
            Normalize(RecordReader.BuildCount(schema, includeDeleted)),
            Normalize(RecordReader.BuildListCount(schema, includeDeleted, withQuery: false)));

        var page = Normalize(RecordReader.BuildListPage(schema, includeDeleted, withQuery: false));
        Assert.DoesNotContain("LIKE", page, StringComparison.Ordinal);
        Assert.StartsWith(
            "SELECT b.[GlobalRecordId] AS [GlobalRecordId], b.[UniqueKey] AS [UniqueKey], b.[RecStatus] AS [RecStatus], "
            + "p0.[Select] AS [f0], p0.[Order] AS [f1], p0.[Weird]]Name] AS [f2]",
            page,
            StringComparison.Ordinal);
        Assert.Contains("p0.[Extra2] AS [f7] FROM [dbo].[Synth] AS b", page, StringComparison.Ordinal);
        Assert.Contains("LEFT JOIN [dbo].[Synth12] AS p0 ON p0.[GlobalRecordId] = b.[GlobalRecordId]", page, StringComparison.Ordinal);
        Assert.DoesNotContain("[dbo].[Synth11]", page, StringComparison.Ordinal);
        Assert.EndsWith(
            "ORDER BY b.[UniqueKey] OFFSET @offset ROWS FETCH NEXT @take ROWS ONLY", page, StringComparison.Ordinal);
        Assert.Contains(
            includeDeleted ? "WHERE 1 = 1 ORDER BY" : "WHERE b.[RecStatus] = 1 ORDER BY", page, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_list_with_q_matches_the_text_form_of_every_grid_column_with_an_escaped_LIKE(bool includeDeleted)
    {
        var schema = Synth().Schema;
        var status = includeDeleted ? "1 = 1" : "b.[RecStatus] = 1";
        var filter = string.Join(" OR ", schema.GridFields.Select(field => RecordReader.TextForm(field) + @" LIKE @q ESCAPE '\'"));

        var count = Normalize(RecordReader.BuildListCount(schema, includeDeleted, withQuery: true));
        Assert.Equal(
            "SELECT COUNT(*) FROM [dbo].[Synth] AS b "
            + "LEFT JOIN [dbo].[Synth12] AS p0 ON p0.[GlobalRecordId] = b.[GlobalRecordId] "
            + "WHERE " + status + " AND (" + filter + ")",
            count);

        var page = Normalize(RecordReader.BuildListPage(schema, includeDeleted, withQuery: true));
        Assert.Contains("WHERE " + status + " AND (" + filter + ") ORDER BY b.[UniqueKey]", page, StringComparison.Ordinal);
        Assert.EndsWith("OFFSET @offset ROWS FETCH NEXT @take ROWS ONLY", page, StringComparison.Ordinal);

        foreach (var sql in new[] { count, page })
        {
            Assert.Equal(8, Occurrences(sql, @" LIKE @q ESCAPE '\'"));
            Assert.Equal(7, Occurrences(sql, " OR "));
            Assert.Contains(@"p0.[Select] LIKE @q ESCAPE '\'", sql, StringComparison.Ordinal);
            Assert.Contains(@"CONVERT(nvarchar(10), p0.[Weird]]Name], 23) LIKE @q", sql, StringComparison.Ordinal);
            Assert.Contains(@"CONVERT(nvarchar(50), p0.[Order]) LIKE @q", sql, StringComparison.Ordinal);
            Assert.DoesNotContain("[dbo].[Synth11]", sql, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("Select", "p0.[Select]")]
    [InlineData("Case", "p0.[Case]")]
    [InlineData("LooseStoolsPerDay", "p1.[loosestoolsperday]")]
    [InlineData("Notes", "CONVERT(nvarchar(max), p0.[Notes])")]
    [InlineData("Weird]Name", "CONVERT(nvarchar(10), p0.[Weird]]Name], 23)")]
    [InlineData("Order", "CONVERT(nvarchar(50), p0.[Order])")]
    [InlineData("Choice", "CONVERT(nvarchar(50), p1.[Choice])")]
    [InlineData("Fever", "CASE p0.[Fever] WHEN 1 THEN 'true' WHEN 0 THEN 'false' END")]
    public void The_text_form_of_a_column_follows_its_catalog_type(string field, string expected)
    {
        Assert.Equal(expected, RecordReader.TextForm(Synth().Schema.GetField(field)));
    }

    // ---------------------------------------------------------------------------------------------------------
    // SearchQueryBuilder
    // ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void A_search_numbers_positions_before_filtering_and_joins_only_the_pages_it_needs()
    {
        var statement = SearchQueryBuilder.Build(Synth().Schema, [new SearchCriterion("Select", Sentinel)], includeDeleted: false);
        var count = Normalize(statement.CountText);
        var query = Normalize(statement.QueryText);

        Assert.Equal("SELECT COUNT(*) FROM [dbo].[Synth] AS b WHERE b.[RecStatus] = 1", count);

        Assert.StartsWith(
            "WITH s AS ( SELECT b.[UniqueKey] AS [UniqueKey], b.[RecStatus] AS [RecStatus], "
            + "b.[GlobalRecordId] AS [GlobalRecordId], ROW_NUMBER() OVER (ORDER BY b.[UniqueKey]) AS [Position] "
            + "FROM [dbo].[Synth] AS b WHERE b.[RecStatus] = 1 ) ",
            query,
            StringComparison.Ordinal);
        Assert.Contains(
            "SELECT TOP (200) s.[GlobalRecordId], s.[UniqueKey], s.[RecStatus], s.[Position], COUNT(*) OVER () AS [Total], "
            + "p0.[Select] AS [f0]",
            query,
            StringComparison.Ordinal);
        Assert.Contains(
            "FROM s LEFT JOIN [dbo].[Synth12] AS p0 ON p0.[GlobalRecordId] = s.[GlobalRecordId] WHERE p0.[Select] = @c0 ",
            query,
            StringComparison.Ordinal);
        Assert.EndsWith("ORDER BY s.[UniqueKey]", query, StringComparison.Ordinal);
        Assert.DoesNotContain("[dbo].[Synth11]", query, StringComparison.Ordinal);

        // The position is numbered inside the set before the first criterion filters it.
        var rowNumber = query.IndexOf("ROW_NUMBER() OVER (ORDER BY b.[UniqueKey]) AS [Position]", StringComparison.Ordinal);
        var setEnd = query.IndexOf(") SELECT TOP (200)", StringComparison.Ordinal);
        var firstOperand = query.IndexOf("@c0", StringComparison.Ordinal);
        Assert.True(rowNumber >= 0 && setEnd > rowNumber && firstOperand > setEnd);

        var operand = Assert.Single(statement.Parameters.Entries);
        Assert.Equal(new DbParameterEntry("c0", Sentinel, DbType.String, -1), operand);
    }

    [Fact]
    public void A_search_with_deleted_records_included_has_no_status_predicate()
    {
        var statement = SearchQueryBuilder.Build(Synth().Schema, [new SearchCriterion("Select", Sentinel)], includeDeleted: true);

        Assert.Equal("SELECT COUNT(*) FROM [dbo].[Synth] AS b WHERE 1 = 1", Normalize(statement.CountText));
        foreach (var sql in new[] { statement.CountText, statement.QueryText })
        {
            Assert.DoesNotContain("[RecStatus] = 1", sql, StringComparison.Ordinal);
        }

        Assert.Contains("FROM [dbo].[Synth] AS b WHERE 1 = 1 )", Normalize(statement.QueryText), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("*sv-'quote';--*", "%sv-quote;--%")]
    [InlineData("sv%x", "sv%x")]
    [InlineData("sv?x", "sv?x")]
    public void A_wildcard_criterion_is_a_LIKE_whose_pattern_is_bound_as_a_parameter(string value, string bound)
    {
        var statement = SearchQueryBuilder.Build(Synth().Schema, [new SearchCriterion("Select", value)], includeDeleted: false);
        var query = Normalize(statement.QueryText);

        Assert.Contains("WHERE p0.[Select] LIKE @c0 ORDER BY s.[UniqueKey]", query, StringComparison.Ordinal);
        Assert.DoesNotContain("ESCAPE", query, StringComparison.Ordinal);
        Assert.DoesNotContain(value, query, StringComparison.Ordinal);
        Assert.DoesNotContain(bound, query, StringComparison.Ordinal);

        var operand = Assert.Single(statement.Parameters.Entries);
        Assert.Equal(new DbParameterEntry("c0", bound, DbType.String, -1), operand);
    }

    [Fact]
    public void A_criterion_on_a_later_page_joins_that_page_beside_the_grid_page()
    {
        var statement = SearchQueryBuilder.Build(Synth().Schema, [new SearchCriterion("Choice", "<>2")], includeDeleted: false);
        var query = Normalize(statement.QueryText);

        Assert.Contains(
            "FROM s LEFT JOIN [dbo].[Synth12] AS p0 ON p0.[GlobalRecordId] = s.[GlobalRecordId] "
            + "LEFT JOIN [dbo].[Synth11] AS p1 ON p1.[GlobalRecordId] = s.[GlobalRecordId] "
            + "WHERE p1.[Choice] <> @c0 ORDER BY s.[UniqueKey]",
            query,
            StringComparison.Ordinal);

        var operand = Assert.Single(statement.Parameters.Entries);
        Assert.Equal(new DbParameterEntry("c0", (short)2, DbType.Int16, null), operand);
    }

    [Fact]
    public void Each_criterion_is_one_typed_predicate_combined_with_AND_in_list_order()
    {
        var statement = SearchQueryBuilder.Build(Synth().Schema, OperatorCriteria(), includeDeleted: false);
        var query = Normalize(statement.QueryText);

        Assert.Contains(
            "WHERE p0.[Order] >= @c0 "
            + "AND p0.[Weird]]Name] < @c1 "
            + "AND p0.[Fever] = @c2 "
            + "AND SUBSTRING(p0.[Notes], 1, 255) = SUBSTRING(@c3, 1, 255) "
            + "AND p0.[Extra1] IS NULL "
            + "ORDER BY s.[UniqueKey]",
            query,
            StringComparison.Ordinal);
        Assert.DoesNotContain("@c4", query, StringComparison.Ordinal);
        Assert.DoesNotContain("[dbo].[Synth11]", query, StringComparison.Ordinal);

        Assert.Equal(
            new[]
            {
                new DbParameterEntry("c0", 5d, DbType.Double, null),
                new DbParameterEntry("c1", new DateTime(1700, 1, 1, 0, 0, 0), DbType.DateTime2, null),
                new DbParameterEntry("c2", true, DbType.Boolean, null),
                new DbParameterEntry("c3", "abc", DbType.String, -1),
            },
            statement.Parameters.Entries);
    }

    [Fact]
    public void A_multiline_criterion_holding_wildcards_stays_a_bound_prefix_equality()
    {
        var statement = SearchQueryBuilder.Build(Synth().Schema, [new SearchCriterion("Notes", "*x*")], includeDeleted: false);
        var query = Normalize(statement.QueryText);

        Assert.Contains("SUBSTRING(p0.[Notes], 1, 255) = SUBSTRING(@c0, 1, 255)", query, StringComparison.Ordinal);
        Assert.Equal(new DbParameterEntry("c0", "*x*", DbType.String, -1), Assert.Single(statement.Parameters.Entries));
    }

    // ---------------------------------------------------------------------------------------------------------
    // The synthetic form and its pipeline
    // ---------------------------------------------------------------------------------------------------------

    private static Pipeline Synth() => Build();

    // Runs the production pipeline over the synthetic metadata and catalog; the transform rewrites the catalog
    // rows for a variant (a dropped stamp column, another spelling of the base table).
    private static Pipeline Build(Func<IEnumerable<CatalogRow>, IEnumerable<CatalogRow>>? transform = null)
    {
        IEnumerable<CatalogRow> catalog = Catalog();
        if (transform is not null)
        {
            catalog = transform(catalog);
        }

        var resolution = PhysicalSchema.Resolve(catalog.ToArray(), Raw());
        var built = FormDefinitionBuilder.Build(resolution.Raw);
        var schema = FormSchema.Create(built.Definition, resolution);
        return new Pipeline(resolution, built, schema);
    }

    private static Func<IEnumerable<CatalogRow>, IEnumerable<CatalogRow>> WithoutBaseColumns(params string[] columns) =>
        catalog => catalog.Where(row => !(row.TableName == FormName
            && row.ColumnName is { } column
            && columns.Contains(column, StringComparer.Ordinal)));

    // Page positions run 12, 11, 13 while PageIds run 11, 12, 13; the rows are listed out of page order on purpose.
    private static RawFormMetadata Raw() => new(
        new RawView(9, FormName),
        [new RawPage(11, "Second", 1), new RawPage(13, "Third", 2), new RawPage(12, "First", 0)],
        [
            Field(100, "UniqueKey", null, null, "UniqueKey"),
            Field(110, "Choice", 1, 11, "Option", list: "A,B,C"),
            Field(
                111, "LooseStoolsPerDay", 2, 11, "Legal Values",
                source: "codeloosestoolsperday", textColumn: "LooseStoolsPerDay", codeList: ["1", "2"]),
            Field(112, "Dup", 3, 11, "Text"),
            Field(113, "Gone", 4, 11, "Text"),
            Field(130, "Orphan", 1, 13, "Text"),
            Field(120, "Heading", 1, 12, "Label/Title"),
            Field(121, "Select", 2, 12, "Text"),
            Field(122, "Order", 3, 12, "Number"),
            Field(123, "Weird]Name", 4, 12, "Date"),
            Field(124, "Fever", 5, 12, "Checkbox"),
            Field(125, "Notes", 6, 12, "Multiline"),
            Field(126, "Case", 7, 12, "Text"),
            Field(127, "Extra1", 8, 12, "Text"),
            Field(128, "Extra2", 9, 12, "Text"),
        ]);

    // The column is the placeholder the metadata reader passes; the resolution replaces it.
    private static RawField Field(
        int fieldId,
        string name,
        decimal? tabIndex,
        int? pageId,
        string fieldTypeName,
        string? list = null,
        string? source = null,
        string? textColumn = null,
        IReadOnlyList<string>? codeList = null) =>
        new(
            fieldId, name, null, tabIndex, pageId, fieldTypeName, false, false, false, null, null, null, null,
            source, textColumn, false, list, PhysicalColumn.NotApplicable, codeList);

    // sys.columns.max_length is in bytes: nvarchar(n) reports 2n, ntext a 16-byte text pointer.
    private static CatalogRow[] Catalog() =>
    [
        new(FormName, "UniqueKey", "int", 4),
        new(FormName, "RecStatus", "smallint", 2),
        new(FormName, "GlobalRecordId", "nvarchar", 510),
        new(FormName, "FirstSaveLogonName", "nvarchar", 510),
        new(FormName, "FirstSaveTime", "datetime", 8),
        new(FormName, "LastSaveLogonName", "nvarchar", 510),
        new(FormName, "LastSaveTime", "datetime", 8),
        new(FormName, "FKEY", "nvarchar", 510),

        new("Synth12", "GlobalRecordId", "nvarchar", 510),
        new("Synth12", "Select", "nvarchar", 8000),
        new("Synth12", "Order", "float", 8),
        new("Synth12", "Weird]Name", "datetime", 8),
        new("Synth12", "Fever", "bit", 1),
        new("Synth12", "Notes", "ntext", 16),
        new("Synth12", "Case", "nvarchar", 8000),
        new("Synth12", "CASE", "nvarchar", 8000),
        new("Synth12", "Extra1", "nvarchar", 8000),
        new("Synth12", "Extra2", "nvarchar", 40),

        new("Synth11", "GlobalRecordId", "nvarchar", 510),
        new("Synth11", "Choice", "smallint", 2),
        new("Synth11", "loosestoolsperday", "nvarchar", 510),
        new("Synth11", "dup", "nvarchar", 8000),
        new("Synth11", "DUP", "nvarchar", 8000),

        new("codeloosestoolsperday", "loosestoolsperday", "nvarchar", 510),
        new("Unrelated", null, null, null),
    ];

    private static Dictionary<string, object?> AllPageValues() => new(StringComparer.Ordinal)
    {
        ["Select"] = Sentinel,
        ["Order"] = 98.25d,
        ["Weird]Name"] = DateValue,
        ["Fever"] = true,
        ["Notes"] = NotesValue,
        ["Choice"] = (short)1,
        ["LooseStoolsPerDay"] = "2",
    };

    private static Dictionary<string, object?> ReservedWordValues() => new(StringComparer.Ordinal)
    {
        ["Select"] = Sentinel,
        ["Order"] = null,
        ["Weird]Name"] = DateValue,
    };

    private static SearchCriterion[] OperatorCriteria() =>
    [
        new("Order", ">=5"),
        new("Weird]Name", "<1700-01-01"),
        new("Fever", "true"),
        new("Notes", "abc"),
        new("Extra1", ""),
    ];

    // Builds the statement a theory row names, normalised.
    private static string StatementText(Pipeline pipeline, string statement)
    {
        var schema = pipeline.Schema;
        var sql = statement switch
        {
            "AppLock" => RecordWriter.AppLockStatement,
            "LockedStatusSelect" => RecordWriter.BuildLockedStatusSelect(schema),
            "BaseInsert" => RecordWriter.BuildBaseInsert(schema),
            "PageInsert.Synth12" => PageStatement(schema, "Synth12", insert: true),
            "PageInsert.Synth11" => PageStatement(schema, "Synth11", insert: true),
            "PageUpdate.Synth12" => PageStatement(schema, "Synth12", insert: false),
            "PageUpdate.Synth11" => PageStatement(schema, "Synth11", insert: false),
            "PageRepairInsert.Synth12" => PageRepairStatement(schema, "Synth12"),
            "PageRepairInsert.Synth11" => PageRepairStatement(schema, "Synth11"),
            "BaseStampUpdate" => RecordWriter.BuildBaseStampUpdate(schema)
                ?? throw new InvalidOperationException("The synthetic base table has both last-save columns."),
            "SoftDelete" => RecordWriter.BuildSoftDelete(schema),
            "Count.Active" => RecordReader.BuildCount(schema, includeDeleted: false),
            "Count.All" => RecordReader.BuildCount(schema, includeDeleted: true),
            "ByIdBase" => RecordReader.BuildByIdBase(schema),
            "PageRows" => RecordReader.BuildPageRows(schema),
            "At.Active" => RecordReader.BuildAt(schema, includeDeleted: false),
            "At.All" => RecordReader.BuildAt(schema, includeDeleted: true),
            "ListCount.Active" => RecordReader.BuildListCount(schema, includeDeleted: false, withQuery: false),
            "ListCount.Query" => RecordReader.BuildListCount(schema, includeDeleted: false, withQuery: true),
            "ListCount.QueryAll" => RecordReader.BuildListCount(schema, includeDeleted: true, withQuery: true),
            "ListPage.Active" => RecordReader.BuildListPage(schema, includeDeleted: false, withQuery: false),
            "ListPage.All" => RecordReader.BuildListPage(schema, includeDeleted: true, withQuery: false),
            "ListPage.Query" => RecordReader.BuildListPage(schema, includeDeleted: false, withQuery: true),
            "Search.Equality.Count" => Search(schema, false, new SearchCriterion("Select", Sentinel)).CountText,
            "Search.Equality.Query" => Search(schema, false, new SearchCriterion("Select", Sentinel)).QueryText,
            "Search.EqualityAll.Count" => Search(schema, true, new SearchCriterion("Select", Sentinel)).CountText,
            "Search.EqualityAll.Query" => Search(schema, true, new SearchCriterion("Select", Sentinel)).QueryText,
            "Search.Wildcard.Query" => Search(schema, false, new SearchCriterion("Select", "*sv-'quote';--*")).QueryText,
            "Search.Percent.Query" => Search(schema, false, new SearchCriterion("Select", "sv%x")).QueryText,
            "Search.CrossPage.Query" => Search(schema, false, new SearchCriterion("Choice", "<>2")).QueryText,
            "Search.Operators.Query" => Search(schema, false, OperatorCriteria()).QueryText,
            _ => throw new ArgumentOutOfRangeException(nameof(statement), statement, "No such statement."),
        };

        return Normalize(sql);
    }

    private static bool ReferencesBaseTable(string statement) =>
        statement != "AppLock"
        && !statement.StartsWith("PageInsert.", StringComparison.Ordinal)
        && !statement.StartsWith("PageUpdate.", StringComparison.Ordinal);

    private static string PageStatement(FormSchema schema, string table, bool insert)
    {
        var page = PageWriteFor(schema, table);
        return insert
            ? RecordWriter.BuildPageInsert(page.Page, FieldsOf(page))
            : RecordWriter.BuildPageUpdate(page.Page, FieldsOf(page));
    }

    private static string PageRepairStatement(FormSchema schema, string table)
    {
        var page = PageWriteFor(schema, table);
        return RecordWriter.BuildPageRepairInsert(schema, page.Page, FieldsOf(page));
    }

    private static PageWrite PageWriteFor(FormSchema schema, string table) =>
        RecordWriter.GroupValues(schema, AllPageValues(), everyPage: true).Single(write => write.Page.Table == table);

    private static SearchStatement Search(FormSchema schema, bool includeDeleted, params SearchCriterion[] criteria) =>
        SearchQueryBuilder.Build(schema, criteria, includeDeleted);

    private static SchemaField[] FieldsOf(PageWrite page) => page.Fields.Select(write => write.Field).ToArray();

    private static RawField RawOf(Pipeline pipeline, string name) =>
        pipeline.Resolution.Raw.Fields.Single(field => field.Name == name);

    private static FieldDef FieldOf(Pipeline pipeline, string name) =>
        pipeline.Built.Definition.Pages.SelectMany(page => page.Fields).Single(field => field.Name == name);

    // Collapses every whitespace run to one space, so assertions do not depend on the builders' line breaks.
    private static string Normalize(string sql) =>
        string.Join(' ', sql.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static int Occurrences(string text, string fragment)
    {
        var count = 0;
        for (var at = text.IndexOf(fragment, StringComparison.Ordinal); at >= 0;
             at = text.IndexOf(fragment, at + fragment.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    // Every object is written [dbo].[<catalog spelling>], and only the form's resolved tables are referenced.
    private static void AssertObjectReferences(string sql, params string[] allowedTables)
    {
        foreach (Match reference in QualifiedReference.Matches(sql))
        {
            Assert.Contains(reference.Groups[1].Value, allowedTables);
        }

        Assert.Empty(UnqualifiedFormTable.Matches(sql));
    }

    private sealed record Pipeline(SchemaResolution Resolution, FormBuildResult Built, FormSchema Schema)
    {
        // The store records both lists under "Seeded schema"; a finding may come from either.
        public IReadOnlyList<MetadataNote> Notes => [.. Resolution.Notes, .. Built.Notes];
    }
}
