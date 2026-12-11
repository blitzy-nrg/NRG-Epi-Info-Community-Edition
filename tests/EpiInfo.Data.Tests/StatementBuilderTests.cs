using System.Data;
using System.Globalization;
using System.Text.RegularExpressions;
using EpiInfo.Data.Metadata;
using EpiInfo.Data.Permissions;
using EpiInfo.Data.Records;
using EpiInfo.Data.Search;
using EpiInfo.Data.Sql;
using EpiInfo.Domain.Contracts;
using EpiInfo.Domain.Exceptions;
using EpiInfo.Domain.Metadata;
using EpiInfo.Domain.Permissions;
using Microsoft.Data.SqlClient;
using Xunit;

namespace EpiInfo.Data.Tests;

/// <summary>
/// Database-free tests of the statement text the SQL Server store builds: the physical-name resolution, the write
/// statements, the record reads and the search, all over one synthetic form taken through the production pipeline
/// (<see cref="PhysicalSchema.Resolve"/>, <see cref="FormDefinitionBuilder.Build"/>, <see cref="FormSchema.Create"/>).
/// Also exercises request metadata reuse with synthetic catalog rows and no SQL connection.
/// </summary>
/// <remarks>
/// <para>
/// The reserved-word round trip against SQL Server is not run (gap G-03): no seeded field name is a reserved word,
/// and the seed database takes no schema or metadata change. These tests use a synthetic catalog with the columns
/// <c>Select</c>, <c>Order</c> and <c>Weird]Name</c>. Statements bracket-quote these names wherever they are
/// referenced, doubling <c>]</c>, and do not embed bound values in the SQL text. The seeded round trips use the
/// same builders.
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
        "StoredIdSelect",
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

    [Theory]
    [InlineData("Synth", "FirstSaveLogonName",
        "Source table Synth of AlternateChoice is the base table of form Synth, not a code table")]
    [InlineData("SYNTH12", "Notes",
        "Source table Synth12 of AlternateChoice is the page table for page 12 of form Synth, not a code table")]
    [InlineData("Other", "LastSaveLogonName",
        "Source table Other of AlternateChoice is the base table of form Other, not a code table")]
    [InlineData("Other3", "Details",
        "Source table Other3 of AlternateChoice is the page table for page 3 of form Other, not a code table")]
    [InlineData("codeBook", "FirstSaveLogonName",
        "Source table codeBook of AlternateChoice is the base table of form codeBook, not a code table")]
    [InlineData("codeStale", "Details",
        "Source table codeStale of AlternateChoice has a GlobalRecordId column, which marks a form data table")]
    [InlineData("codeOrphan", "Details",
        "Source table codeOrphan of AlternateChoice has a GlobalRecordId column, which marks a form data table")]
    [InlineData("metaFields", "Name",
        "Source table metaFields of AlternateChoice does not start with code, the Epi Info code-table prefix")]
    [InlineData("Lookup", "Name",
        "Source table Lookup of AlternateChoice does not start with code, the Epi Info code-table prefix")]
    [InlineData("CodeYesNo", "Answer", null)]
    public void Legal_values_only_resolve_sources_with_the_code_table_role(
        string source, string textColumn, string? expectedRejection)
    {
        var raw = Raw();
        var field = Field(140, "AlternateChoice", 5, 11, "Legal Values", source: source, textColumn: textColumn);
        CatalogRow[] catalog =
        [
            .. Catalog(),
            .. OwnershipBaseCatalog("Other"),
            .. OwnershipBaseCatalog("codeBook").Where(row => row.ColumnName != "GlobalRecordId"),
            new("Synth11", field.Name, "nvarchar", 40),
            new("Other3", "GlobalRecordId", "nvarchar", 510),
            new("Other3", "Details", "nvarchar", 40),
            new("codeStale", "globalrecordid", "nvarchar", 510),
            new("codeStale", "GLOBALRECORDID", "nvarchar", 510),
            new("codeStale", "Details", "nvarchar", 40),
            new("codeOrphan", "GlobalRecordId", "nvarchar", 510),
            new("codeOrphan", "Details", "nvarchar", 40),
            new("metaFields", "Name", "nvarchar", 40),
            new("Lookup", "Name", "nvarchar", 40),
            new("CODEyesno", "answer", "nvarchar", 40),
        ];

        // The current form's page claim wins for option-source diagnostics even when the page itself is unusable.
        var resolution = PhysicalSchema.Resolve(catalog, raw with { Fields = [.. raw.Fields, field] },
            [new(2, "Other", [3]), new(3, "codeBook", []), new(4, "Synth12", [])]);

        var resolvedField = Assert.Single(resolution.Raw.Fields, item => item.FieldId == field.FieldId);
        Assert.Equal(FieldType.LegalValues, FieldTypeMapper.Map(resolvedField).Type);
        var fieldNotes = resolution.Notes.Where(note => note.Field == field.Name);
        if (expectedRejection is null)
        {
            Assert.Equal(new CodeTableRef("CODEyesno", "answer", "nvarchar"), resolution.CodeTables[field.FieldId]);
            Assert.Empty(fieldNotes);
        }
        else
        {
            Assert.DoesNotContain(field.FieldId, resolution.CodeTables.Keys);
            Assert.Equal(new MetadataNote(MetadataNote.SeededSchema, FormName, field.Name,
                expectedRejection + "; its option list is not read."), Assert.Single(fieldNotes));
        }

        Assert.Equal(new CodeTableRef("codeloosestoolsperday", "loosestoolsperday", "nvarchar"), resolution.CodeTables[111]);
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

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void A_blank_metadata_column_name_does_not_resolve(string name)
    {
        var raw = Raw() with { Fields = [Field(129, name, 1, 12, "Text")] };
        CatalogRow[] catalog = [.. Catalog(), new("Synth12", name, "nvarchar", 20)];
        var resolution = PhysicalSchema.Resolve(catalog, raw, []);

        Assert.Equal(ColumnStatus.Missing, Assert.Single(resolution.Raw.Fields).Column.Status);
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

    [Theory]
    [InlineData("Ghost7")]
    [InlineData("GHOST7")]
    public void A_page_claimed_as_another_forms_base_is_excluded_from_reads_and_writes(string claimant)
    {
        var raw = new RawFormMetadata(new RawView(1, "Ghost"), [new(7, "Conflicting", 1), new(8, "Usable", 2)],
            [Field(1, "Notes", 1, 7, "Text"), Field(2, "Answer", 1, 8, "Text")]);
        CatalogRow[] catalog = [.. OwnershipBaseCatalog("Ghost"), .. OwnershipBaseCatalog("Ghost7"),
            new("Ghost7", "Notes", "nvarchar", 40),
            new("Ghost8", "GlobalRecordId", "nvarchar", 510), new("Ghost8", "Answer", "nvarchar", 40)];

        var resolution = PhysicalSchema.Resolve(catalog, raw, [new(2, claimant, [])]);

        Assert.Equal(new ResolvedPage(7, 1, null, null), resolution.Pages[0]);
        Assert.Equal(ColumnStatus.NoPageTable, resolution.Raw.Fields[0].Column.Status);
        Assert.Equal(new MetadataNote(MetadataNote.SeededSchema, "Ghost", null,
            $"Page table Ghost7 for page 7 is also the base table of form {claimant}; the page is left out of reads and writes."),
            Assert.Single(resolution.Notes));

        var definition = FormDefinitionBuilder.Build(resolution.Raw).Definition;
        Assert.Equal(FieldType.Unsupported, Assert.Single(definition.Pages[0].Fields).FieldType);
        var schema = FormSchema.Create(definition, resolution);
        Assert.Equal(8, Assert.Single(schema.Pages).PageId);
        Assert.Equal(7, Assert.Single(schema.UnresolvedPageIds));
        Assert.False(schema.TryGetField("Notes", out _));
        Assert.DoesNotContain("[Ghost7]", RecordReader.BuildPageRows(schema), StringComparison.Ordinal);

        var writes = RecordWriter.GroupValues(schema, new Dictionary<string, object?>(), everyPage: true);
        Assert.Equal(8, Assert.Single(writes).Page.PageId);
        var inserts = writes.Select(write => RecordWriter.BuildPageInsert(write.Page, FieldsOf(write)))
            .Prepend(RecordWriter.BuildBaseInsert(schema));
        Assert.All(inserts, sql => Assert.DoesNotContain("[Ghost7]", sql, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("A", 12, "A1", 2, false)]
    [InlineData("A1", 2, "A", 12, false)]
    [InlineData("A", 12, "A1", 2, true)]
    public void A_shared_page_is_refused_and_names_the_first_claimant(
        string form, int pageId, string otherForm, int otherPageId, bool laterBaseClaim)
    {
        var raw = new RawFormMetadata(new RawView(1, form), [new(pageId, "Shared", 1)], []);
        CatalogRow[] sharedTable = laterBaseClaim
            ? [.. OwnershipBaseCatalog("A12")]
            : [new("A12", "GlobalRecordId", "nvarchar", 510)];
        CatalogRow[] catalog = [.. OwnershipBaseCatalog(form), .. OwnershipBaseCatalog(otherForm), .. sharedTable];
        FormTableNames[] otherForms = laterBaseClaim
            ? [new(3, "A12", []), new(2, otherForm, [otherPageId])]
            : [new(2, otherForm, [otherPageId])];

        var resolution = PhysicalSchema.Resolve(catalog, raw, otherForms);

        Assert.Equal(new ResolvedPage(pageId, 1, null, null), Assert.Single(resolution.Pages));
        Assert.Equal(new MetadataNote(MetadataNote.SeededSchema, form, null,
            $"Page table A12 for page {pageId} is also the page table for page {otherPageId} of form {otherForm}; "
            + "the page is left out of reads and writes."), Assert.Single(resolution.Notes));
    }

    [Fact]
    public void A_page_with_the_base_role_is_refused_even_without_an_ownership_claim()
    {
        var raw = new RawFormMetadata(new RawView(1, "Survey"), [new(1, "Orphaned base", 1)], []);
        CatalogRow[] catalog = [.. OwnershipBaseCatalog("Survey"), .. OwnershipBaseCatalog("Survey1")];

        var resolution = PhysicalSchema.Resolve(catalog, raw, []);

        Assert.Equal(new ResolvedPage(1, 1, null, null), Assert.Single(resolution.Pages));
        Assert.Equal(new MetadataNote(MetadataNote.SeededSchema, "Survey", null,
            "Page table Survey1 for page 1 has the base-table columns UniqueKey, RecStatus, GlobalRecordId and FKEY; "
            + "the page is left out of reads and writes."), Assert.Single(resolution.Notes));
    }

    [Theory]
    [InlineData("Survey1")]
    [InlineData("SURVEY1")]
    public void A_duplicate_base_claim_refuses_the_base_even_when_a_page_claim_is_earlier(string claimant)
    {
        var raw = new RawFormMetadata(new RawView(1, "Survey1"), [], []);
        CatalogRow[] catalog = [.. OwnershipBaseCatalog("Survey1"), .. OwnershipBaseCatalog("Survey")];

        var resolution = PhysicalSchema.Resolve(catalog, raw, [new(2, "Survey", [1]), new(3, claimant, [])]);

        Assert.Null(resolution.BaseTable);
        Assert.Empty(resolution.BaseColumns);
        Assert.Equal(new MetadataNote(MetadataNote.SeededSchema, "Survey1", null,
            $"Base table Survey1 is also the base table of form {claimant}; the form cannot be read."),
            Assert.Single(resolution.Notes));
    }

    [Fact]
    public void Another_forms_page_claim_does_not_displace_the_base_owner()
    {
        var raw = new RawFormMetadata(new RawView(1, "Survey1"), [], []);
        CatalogRow[] catalog = [.. OwnershipBaseCatalog("Survey1"), .. OwnershipBaseCatalog("Survey")];

        var resolution = PhysicalSchema.Resolve(catalog, raw, [new(2, "Survey", [1])]);

        Assert.Equal("Survey1", resolution.BaseTable);
        Assert.Empty(resolution.Notes);
    }

    [Theory]
    [InlineData("Other")]
    [InlineData("SURVEY1")]
    [InlineData("SuRvEy1")]
    public void Noncolliding_or_ambiguous_claims_leave_pages_and_missing_page_notes_unchanged(string otherForm)
    {
        var raw = new RawFormMetadata(new RawView(1, "Survey"), [new(1, "Usable", 1), new(2, "Missing", 2)],
            [Field(1, "Answer", 1, 1, "Text")]);
        CatalogRow[] catalog = [.. OwnershipBaseCatalog("Survey"), .. OwnershipBaseCatalog("Other"),
            .. OwnershipBaseCatalog("SURVEY1"), new("Other9", "GlobalRecordId", "nvarchar", 510),
            new("Survey1", "GlobalRecordId", "nvarchar", 510), new("Survey1", "Answer", "nvarchar", 40)];
        var baseline = PhysicalSchema.Resolve(catalog, raw, []);

        var resolution = PhysicalSchema.Resolve(catalog, raw, [new(1, "Survey", [1, 2]), new(2, otherForm, [9])]);

        Assert.Equal(baseline.BaseTable, resolution.BaseTable);
        Assert.Equal(baseline.BaseColumns.ToArray(), resolution.BaseColumns.ToArray());
        Assert.Equal(baseline.Pages.ToArray(), resolution.Pages.ToArray());
        Assert.Equal(baseline.Raw.Fields.ToArray(), resolution.Raw.Fields.ToArray());
        Assert.Equal(new ResolvedPage(1, 1, "Survey1", "GlobalRecordId"), resolution.Pages[0]);
        Assert.Equal(new ResolvedPage(2, 2, null, null), resolution.Pages[1]);
        Assert.Equal(new MetadataNote(MetadataNote.SeededSchema, "Survey", null,
            "Page table Survey2 for page 2 was not found in schema dbo; the page is left out of reads and writes."),
            Assert.Single(resolution.Notes));
    }

    [Theory]
    [InlineData(null, typeof(ArgumentNullException))]
    [InlineData(false, typeof(ArgumentException))]
    [InlineData(true, typeof(ArgumentException))]
    public void Resolve_rejects_a_null_claim_list_null_claim_entry_or_missing_page_list(bool? hasForm, Type exceptionType)
    {
        FormTableNames[]? otherForms = hasForm switch
        {
            true => [new(2, "Other", null!)],
            false => [null!],
            null => null,
        };

        var error = Assert.Throws(exceptionType, () => PhysicalSchema.Resolve(Catalog(), Raw(), otherForms!));

        Assert.Equal("otherForms", Assert.IsAssignableFrom<ArgumentException>(error).ParamName);
    }

    private static IEnumerable<CatalogRow> OwnershipBaseCatalog(string table) =>
        Catalog().Where(row => row.TableName == FormName).Select(row => row with { TableName = table });

    [Theory]
    [InlineData("nvarchar", true, " ORDER BY [Weird]]Name]")]
    [InlineData("nvarchar", false, "")]
    [InlineData("ntext", true, " ORDER BY CONVERT(nvarchar(max), [Weird]]Name])")]
    [InlineData("text", true, " ORDER BY CONVERT(nvarchar(max), [Weird]]Name])")]
    [InlineData("xml", true, " ORDER BY CONVERT(nvarchar(max), [Weird]]Name])")]
    [InlineData("xml", false, "")]
    [InlineData("image", true, "")]
    [InlineData("", true, "")]
    public void Code_list_order_depends_on_sort_and_the_resolved_column_type(string sqlType, bool sort, string suffix)
    {
        var sql = MetadataReader.BuildCodeListStatement(new CodeTableRef("Code]Table", "Weird]Name", sqlType), sort);
        Assert.Equal("SELECT [Weird]]Name] AS [Value] FROM [dbo].[Code]]Table]" + suffix, sql);
    }

    [Theory]
    [InlineData("Codes", "Code", "nvarchar", false, true)]
    [InlineData("OtherCodes", "Code", "nvarchar", false, false)]
    [InlineData("codes", "Code", "nvarchar", false, false)]
    [InlineData("Codes", "code", "nvarchar", false, false)]
    [InlineData("Codes", "Code", "varchar", false, false)]
    [InlineData("Codes", "Code", "nvarchar", true, false)]
    public void Code_list_batch_shares_only_identical_sources_and_keeps_first_source_order(
        string table, string column, string type, bool sort, bool shared)
    {
        var first = new CodeTableRef("Codes", "Code", "nvarchar");
        var second = new CodeTableRef(table, column, type);
        var (sql, setByField, setCount) = MetadataReader.BuildCodeListBatch(
            [(42, first, false), (11, second, sort), (33, first, false)]);

        const string firstSelect = "SELECT [Code] AS [Value] FROM [dbo].[Codes]";
        var secondSelect = $"SELECT [{column}] AS [Value] FROM [dbo].[{table}]" + (sort ? $" ORDER BY [{column}]" : "");
        Assert.Equal(shared ? firstSelect : firstSelect + ";\n" + secondSelect, sql);
        Assert.Equal(shared ? 1 : 2, setCount);
        Assert.Equal(0, setByField[42]);
        Assert.Equal(shared ? 0 : 1, setByField[11]);
        Assert.Equal(0, setByField[33]);
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("", null)]
    public void Code_values_keep_the_first_blank_and_each_exact_untrimmed_text(string? firstBlank, string? secondBlank)
    {
        var values = MetadataReader.ReadCodeValues(["Beta", firstBlank, " beta ", secondBlank, "beta", "Beta", 12.5m, null]);
        Assert.Equal(new[] { "Beta", "", " beta ", "beta", "12.5" }, values);
    }

    private const int ScopedViewId = 17;

    [Theory]
    [InlineData(false, false, 1)]
    [InlineData(true, false, 1)]
    [InlineData(false, true, 2)]
    [InlineData(true, true, 1)]
    public async Task OnlyReloadsWhenOptionsAreMissing(bool firstNeedsOptions, bool secondNeedsOptions, int expectedLoads)
    {
        using var scope = new FormLoadScope();
        var loads = 0;
        Task<LoadedForm> Load(bool optionsRead)
        {
            loads++;
            return Task.FromResult(ScopedForm(ScopedViewId, optionsRead));
        }

        var first = await scope.GetAsync(ScopedViewId, firstNeedsOptions, () => Load(firstNeedsOptions), CancellationToken.None);
        var second = await scope.GetAsync(ScopedViewId, secondNeedsOptions, () => Load(secondNeedsOptions), CancellationToken.None);
        var nextStructural = await scope.GetAsync(ScopedViewId, false, () => Load(false), CancellationToken.None);

        Assert.Equal(firstNeedsOptions, first.OptionsRead);
        Assert.Equal(firstNeedsOptions || secondNeedsOptions, second.OptionsRead);
        Assert.Same(second, nextStructural);
        Assert.Equal(expectedLoads, loads);
        if (expectedLoads == 2)
        {
            Assert.NotSame(first, second);
        }
        else
        {
            Assert.Same(first, second);
        }
    }

    [Theory]
    [InlineData(typeof(FormNotFoundException))]
    [InlineData(typeof(InvalidOperationException))]
    [InlineData(typeof(DataStoreUnavailableException))]
    public async Task FailedLoadCanBeRetried(Type exceptionType)
    {
        using var scope = new FormLoadScope();
        var failure = Assert.IsAssignableFrom<Exception>(Activator.CreateInstance(exceptionType));
        var successfulLoad = ScopedForm(ScopedViewId, optionsRead: true);
        var loads = 0;
        Task<LoadedForm> Load() => ++loads == 1 ? Task.FromException<LoadedForm>(failure) : Task.FromResult(successfulLoad);

        Assert.Same(failure, await Assert.ThrowsAsync(exceptionType,
            () => scope.GetAsync(ScopedViewId, true, Load, CancellationToken.None)));
        Assert.Same(successfulLoad, await scope.GetAsync(ScopedViewId, true, Load, CancellationToken.None));
        Assert.Equal(2, loads);
    }

    [Fact]
    public async Task ResultFromCanceledLoadIsNotCached()
    {
        using var scope = new FormLoadScope();
        using var cancellation = new CancellationTokenSource();
        var retry = ScopedForm(ScopedViewId, optionsRead: true);
        Task<LoadedForm> CancelWhileLoading()
        {
            cancellation.Cancel();
            return Task.FromResult(ScopedForm(ScopedViewId, optionsRead: true));
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => scope.GetAsync(ScopedViewId, true, CancelWhileLoading, cancellation.Token));
        Assert.Same(retry, await scope.GetAsync(ScopedViewId, true, () => Task.FromResult(retry), CancellationToken.None));
    }

    [Fact]
    public async Task DifferentViewIdsLoadSeparately()
    {
        using var scope = new FormLoadScope();
        var loadedIds = new List<int>();
        Task<LoadedForm> Load(int viewId)
        {
            loadedIds.Add(viewId);
            return Task.FromResult(ScopedForm(viewId, optionsRead: true));
        }

        var first = await scope.GetAsync(ScopedViewId, true, () => Load(ScopedViewId), CancellationToken.None);
        var second = await scope.GetAsync(ScopedViewId + 1, true, () => Load(ScopedViewId + 1), CancellationToken.None);

        Assert.Equal(ScopedViewId, first.Definition.ViewId);
        Assert.Equal(ScopedViewId + 1, second.Definition.ViewId);
        Assert.Same(first, await scope.GetAsync(ScopedViewId, true, () => Load(ScopedViewId), CancellationToken.None));
        Assert.Equal(new[] { ScopedViewId, ScopedViewId + 1 }, loadedIds);
    }

    [Fact]
    public async Task OverlappingStructuralReadReusesPendingFullLoad()
    {
        using var scope = new FormLoadScope();
        var pending = new TaskCompletionSource<LoadedForm>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = scope.GetAsync(ScopedViewId, true, () => pending.Task, CancellationToken.None);
        var second = scope.GetAsync(ScopedViewId, false, () => Task.FromResult(ScopedForm(ScopedViewId, optionsRead: false)), CancellationToken.None);
        var full = ScopedForm(ScopedViewId, optionsRead: true);
        pending.SetResult(full);

        Assert.Same(full, await first);
        Assert.Same(full, await second);
    }

    private static LoadedForm ScopedForm(int viewId, bool optionsRead)
    {
        const string table = "Survey";
        var raw = new RawFormMetadata(new RawView(viewId, table), [], []);
        var resolution = PhysicalSchema.Resolve(
            [new(table, "UniqueKey", "int", 4), new(table, "RecStatus", "smallint", 2),
                new(table, "FKEY", "nvarchar", 510), new(table, "GlobalRecordId", "nvarchar", 510)],
            raw, []);
        var built = FormDefinitionBuilder.Build(resolution.Raw);
        return new LoadedForm(built.Definition, FormSchema.Create(built.Definition, resolution), built.Notes, optionsRead);
    }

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
    public void The_stored_id_read_for_an_already_deleted_record_uses_catalog_spelling_and_binds_only_the_id()
    {
        var schema = Build(catalog => catalog.Select(row => row.TableName != FormName
            ? row
            : row with
            {
                TableName = "SYNTH",
                ColumnName = row.ColumnName == "GlobalRecordId" ? "GLOBALRECORDID" : row.ColumnName,
            })).Schema;

        Assert.Equal("SELECT [GLOBALRECORDID] FROM [dbo].[SYNTH] WHERE [GLOBALRECORDID] = @id",
            RecordWriter.BuildStoredIdSelect(schema));

        var variantId = RecordId + " ";
        var id = Assert.Single(RecordWriter.BindRecordId(variantId).Entries);
        Assert.Equal(new DbParameterEntry("id", variantId, DbType.String, -1), id);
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

    [Theory]
    [InlineData(false, "b.[RecStatus] = 1")]
    [InlineData(true, "1 = 1")]
    public void Count_list_and_search_use_the_same_base_count_statement(bool includeDeleted, string status)
    {
        var schema = Synth().Schema;
        var count = schema.BaseCount(includeDeleted, "b");
        var search = Search(schema, includeDeleted, new SearchCriterion("Select", Sentinel));

        Assert.Equal("SELECT COUNT(*) FROM [dbo].[Synth] AS b WHERE " + status, count);
        Assert.Equal(count, RecordReader.BuildCount(schema, includeDeleted));
        Assert.Equal(count, RecordReader.BuildListCount(schema, includeDeleted, withQuery: false));
        Assert.Equal(count, search.CountText);
    }

    [Fact]
    public void The_read_by_id_takes_up_to_two_base_rows_with_their_own_status_positions_over_UniqueKey()
    {
        var sql = Normalize(RecordReader.BuildByIdBase(Synth().Schema));

        Assert.StartsWith("SELECT TOP (2) b.[GlobalRecordId] AS [GlobalRecordId]", sql, StringComparison.Ordinal);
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
    [InlineData(false, "s.[RecStatus] = 1")]
    [InlineData(true, "1 = 1")]
    public void The_read_at_a_position_offsets_the_selected_set_in_UniqueKey_order(bool includeDeleted, string status)
    {
        var sql = Normalize(RecordReader.BuildAt(Synth().Schema, includeDeleted));

        Assert.EndsWith(
            "(SELECT COUNT(*) FROM [dbo].[Synth] AS c WHERE c.[UniqueKey] <= b.[UniqueKey] "
            + "AND (b.[RecStatus] = 0 OR c.[RecStatus] = 1)) AS [Position], "
            + "(SELECT COUNT(*) FROM [dbo].[Synth] AS c WHERE (b.[RecStatus] = 0 OR c.[RecStatus] = 1)) AS [Count] "
            + "FROM ( SELECT s.[GlobalRecordId], s.[UniqueKey], s.[RecStatus] FROM [dbo].[Synth] AS s "
            + $"WHERE {status} ORDER BY s.[UniqueKey] OFFSET @offset ROWS FETCH NEXT 1 ROWS ONLY ) AS b",
            sql,
            StringComparison.Ordinal);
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
        var status = includeDeleted ? "1 = 1" : "s.[RecStatus] = 1";
        Assert.EndsWith(
            "p0.[Extra2] AS [f7] FROM ( SELECT s.[GlobalRecordId], s.[UniqueKey], s.[RecStatus] FROM [dbo].[Synth] AS s "
            + $"WHERE {status} ORDER BY s.[UniqueKey] OFFSET @offset ROWS FETCH NEXT @take ROWS ONLY ) AS b "
            + "LEFT JOIN [dbo].[Synth12] AS p0 ON p0.[GlobalRecordId] = b.[GlobalRecordId] ORDER BY b.[UniqueKey]",
            page,
            StringComparison.Ordinal);
        Assert.DoesNotContain("[dbo].[Synth11]", page, StringComparison.Ordinal);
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
    [InlineData(0, "\0")]
    [InlineData(3997, "_")]
    public async Task The_list_rejects_an_invalid_q_before_using_the_connection(int letters, string suffix)
    {
        using var connection = new SqlConnection();
        var runner = new SqlCommandRunner(connection, transaction: null, new DataStoreOptions(), CancellationToken.None);
        var loaded = ScopedForm(ScopedViewId, optionsRead: false);
        var q = new string('a', letters) + suffix;

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RecordReader.ListAsync(runner, loaded, q, includeDeleted: false, page: 1, pageSize: 50));
        Assert.Equal("The list filter is not a valid LIKE pattern and must be rejected before the store is called.", exception.Message);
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
    public void Each_criterion_is_one_typed_predicate_combined_with_AND_in_field_order()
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

    [Theory]
    [InlineData(new[] { 4, 3, 2, 1, 0 })]
    [InlineData(new[] { 2, 4, 0, 3, 1 })]
    public void Equivalent_search_criteria_have_identical_statements_and_parameters(int[] order)
    {
        var schema = Synth().Schema;
        var criteria = OperatorCriteria();
        var original = SearchQueryBuilder.Build(schema, criteria, includeDeleted: false);
        var reordered = SearchQueryBuilder.Build(schema, order.Select(index => criteria[index]).ToArray(), includeDeleted: false);

        Assert.Equal(original.CountText, reordered.CountText);
        Assert.Equal(original.QueryText, reordered.QueryText);
        Assert.Equal(original.Parameters.Entries, reordered.Parameters.Entries);
    }

    [Theory]
    [InlineData(null, "Unknown", typeof(ArgumentException), "A search criterion must not be null.")]
    [InlineData("Unknown", "oRDER", typeof(InvalidOperationException), "A search criterion names no data field of the form.")]
    [InlineData("oRDER", null, typeof(InvalidOperationException), "Two search criteria name the same field.")]
    public void Search_rejects_the_first_invalid_field_in_request_order(
        string? first, string? second, Type exceptionType, string message)
    {
        var schema = Synth().Schema;
        SearchCriterion[] criteria = [new("Order", ">=5"), Criterion(first), Criterion(second)];

        var error = Assert.Throws(exceptionType, () => SearchQueryBuilder.Build(schema, criteria, includeDeleted: false));
        if (error is ArgumentException argument)
        {
            Assert.Equal("criteria", argument.ParamName);
            Assert.StartsWith(message, argument.Message, StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal(message, error.Message);
        }

        static SearchCriterion Criterion(string? field) => field is null ? null! : new SearchCriterion(field, "=5");
    }

    [Fact]
    public void A_multiline_criterion_holding_wildcards_stays_a_bound_prefix_equality()
    {
        var statement = SearchQueryBuilder.Build(Synth().Schema, [new SearchCriterion("Notes", "*x*")], includeDeleted: false);
        var query = Normalize(statement.QueryText);

        Assert.Contains("SUBSTRING(p0.[Notes], 1, 255) = SUBSTRING(@c0, 1, 255)", query, StringComparison.Ordinal);
        Assert.Equal(new DbParameterEntry("c0", "*x*", DbType.String, -1), Assert.Single(statement.Parameters.Entries));
    }

    private const string PermissionFormName = "Survey]Log";
    private const string PermissionCatalogBase = "SURVEY]Log";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Permission_statement_binds_catalog_names_and_checks_completeness_only_for_unresolved_pages(bool hasUnresolvedPage)
    {
        var statement = Assert.Single(PermissionReader.BuildStatements(PermissionVisibilitySchema(hasUnresolvedPage)));

        const string TableQuery = """
            SELECT t.[Ordinal], HAS_PERMS_BY_NAME(t.[ObjectName], 'OBJECT', 'INSERT') AS [CanInsert],
                   HAS_PERMS_BY_NAME(t.[ObjectName], 'OBJECT', 'UPDATE') AS [CanUpdate],
                   CAST(NULL AS int) AS [CatalogComplete]
            FROM (VALUES (0, @object0), (1, @object1), (2, @object2)) AS t([Ordinal], [ObjectName])
            """;
        const string CatalogQuery = """
            UNION ALL
            SELECT -1, NULL, NULL,
                   CASE WHEN IS_SRVROLEMEMBER(N'sysadmin') = 1 OR DATABASE_PRINCIPAL_ID() = 1 THEN 1 ELSE 0 END
            """;
        Assert.Equal(3, statement.TableCount);
        Assert.Equal(hasUnresolvedPage, statement.ChecksCatalog);
        Assert.Equal(hasUnresolvedPage ? TableQuery + "\n" + CatalogQuery : TableQuery, statement.Sql);
        Assert.Equal(
            new DbParameterEntry[]
            {
                new("object0", "[dbo].[SURVEY]]Log]", DbType.String, -1),
                new("object1", "[dbo].[Survey]]Log9]", DbType.String, -1),
                new("object2", "[dbo].[SURVEY]]Log8]", DbType.String, -1),
            },
            statement.Parameters.Entries);
    }

    [Theory]
    [InlineData(PermissionReader.MaxTablesPerStatement, false, 1)]
    [InlineData(PermissionReader.MaxTablesPerStatement + 1, false, 2)]
    [InlineData(PermissionReader.MaxTablesPerStatement + 1, true, 2)]
    public void Large_forms_split_into_bounded_permission_statements_without_losing_tables(
        int tableCount, bool hasUnresolvedPage, int expectedBatches)
    {
        var pageIds = Enumerable.Range(1, tableCount - 1);
        var pages = pageIds.Select(id => new RawPage(id, "Page", id)).ToList();
        if (hasUnresolvedPage)
        {
            pages.Add(new RawPage(tableCount, "Unresolved page", tableCount));
        }

        var pageNames = pageIds.Select(id => PermissionFormName + id.ToString(CultureInfo.InvariantCulture)).ToArray();
        var schema = BuildPermissionSchema(ResolvePermissionForm(pages, pageNames.Select(PermissionTableKey)));
        var statements = PermissionReader.BuildStatements(schema).ToArray();

        Assert.Equal(expectedBatches, statements.Length);
        Assert.Equal(tableCount, statements.Sum(statement => statement.TableCount));
        var expectedBindings = pageNames.Prepend(PermissionCatalogBase).Select(SqlIdentifier.Table);
        var actualBindings = new List<string>();
        foreach (var statement in statements)
        {
            Assert.Equal(hasUnresolvedPage, statement.ChecksCatalog);
            Assert.Equal(hasUnresolvedPage ? 1 : 0, Occurrences(statement.Sql, "UNION ALL\nSELECT -1,"));
            Assert.InRange(statement.TableCount, 1, PermissionReader.MaxTablesPerStatement);
            var objects = statement.Parameters.Entries;
            Assert.Equal(statement.TableCount, objects.Count);
            var sqlParameters = Regex.Matches(statement.Sql, @"@(object[0-9]+)\b");
            Assert.Equal(objects.Select(entry => entry.Name), sqlParameters.Select(match => match.Groups[1].Value));
            actualBindings.AddRange(objects.Select(entry => Assert.IsType<string>(entry.Value)));
        }

        Assert.Equal(expectedBindings, actualBindings);
    }

    [Fact]
    public void Permission_batches_deduplicate_by_ordinal_catalog_spelling()
    {
        var resolution = ResolvePermissionForm([new RawPage(8, "First", 0), new RawPage(9, "Second", 1)],
            [PermissionTableKey("Survey]Log8"), PermissionTableKey("Survey]Log9")]);

        // Stand in for multiple references to one catalog table, plus a distinct case-sensitive catalog name.
        var schema = BuildPermissionSchema(resolution with
        {
            Pages = [resolution.Pages[0] with { Table = PermissionCatalogBase }, resolution.Pages[1] with { Table = PermissionFormName }],
        });
        var statement = Assert.Single(PermissionReader.BuildStatements(schema));

        Assert.Equal(2, statement.TableCount);
        Assert.Equal(new[] { "[dbo].[SURVEY]]Log]", "[dbo].[Survey]]Log]" },
            statement.Parameters.Entries.Select(entry => Assert.IsType<string>(entry.Value)));
    }

    [Fact]
    public void Unresolved_page_ids_are_ordered_and_excluded_from_persistence_pages()
    {
        RawPage[] pages = [new(10, "Missing", 3), new(12, "No key", 2), new(9, "Visible", 1), new(8, "Ambiguous", 2)];
        CatalogRow[] tables = [PermissionTableKey("Survey]Log9"), PermissionTableKey("SURVEY]LOG8"),
            PermissionTableKey("survey]log8"), new("Survey]Log12", "Other", "int", 4)];
        var schema = BuildPermissionSchema(ResolvePermissionForm(pages, tables));

        Assert.Equal(new[] { 8, 12, 10 }, schema.UnresolvedPageIds);
        var visible = Assert.Single(schema.Pages);
        Assert.Equal(9, visible.PageId);
        Assert.Equal("p0", visible.Alias);
    }

    [Theory]
    [InlineData(false, 1, 1, true, true)]
    [InlineData(false, 0, 1, false, true)]
    [InlineData(false, 1, 0, true, false)]
    [InlineData(false, null, 1, false, true)]
    [InlineData(false, 1, null, true, false)]
    [InlineData(false, 2, 1, false, true)]
    [InlineData(true, 1, 1, true, true)]
    [InlineData(true, 0, 1, false, true)]
    [InlineData(true, 1, 0, true, false)]
    [InlineData(true, null, 1, false, true)]
    [InlineData(true, 1, null, true, false)]
    [InlineData(true, 0, 0, false, false)]
    public void Each_operation_requires_one_on_every_table_even_when_the_catalog_is_complete(
        bool checksCatalog, int? insert, int? update, bool canInsert, bool canUpdate)
    {
        List<PermissionReader.PermissionRow> rows = [new(1, insert, update, null), new(0, 1, 1, null)];
        if (checksCatalog)
        {
            rows.Add(new(-1, null, null, 1));
        }

        Assert.Equal(new FormPermissions(canInsert, canUpdate), PermissionReader.Aggregate(2, checksCatalog, rows));
    }

    [Theory]
    [InlineData(null, false)] // Missing table 1.
    [InlineData(2, false)] // Unexpected ordinal in place of table 1.
    [InlineData(0, true)] // Duplicate table 0 even though table 1 also grants both operations.
    public void Missing_or_duplicate_table_results_deny_both_operations(int? extraOrdinal, bool hasSecondTable)
    {
        List<PermissionReader.PermissionRow> rows = [new(0, 1, 1, null)];
        if (hasSecondTable)
        {
            rows.Add(new(1, 1, 1, null));
        }

        if (extraOrdinal is { } ordinal)
        {
            rows.Add(new(ordinal, 1, 1, null));
        }

        Assert.Equal(new FormPermissions(false, false), PermissionReader.Aggregate(2, false, rows));
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(1, null)]
    [InlineData(0, null)]
    [InlineData(2, 1)]
    public void An_unresolved_page_denies_both_operations_without_unambiguous_catalog_authority(int catalogRows, int? catalogComplete)
    {
        // A declared page is unresolved even though all visible tables grant both operations.
        var schema = PermissionVisibilitySchema(hasUnresolvedPage: true);
        Assert.Equal(10, Assert.Single(schema.UnresolvedPageIds));
        Assert.DoesNotContain(schema.Pages, page => page.PageId == 10);
        var statement = Assert.Single(PermissionReader.BuildStatements(schema));
        var rows = Enumerable.Range(0, statement.TableCount)
            .Select(ordinal => new PermissionReader.PermissionRow(ordinal, 1, 1, null)).ToList();
        // The catalog row's table permission values are not evidence of catalog completeness.
        rows.AddRange(Enumerable.Repeat(new PermissionReader.PermissionRow(-1, 1, 1, catalogComplete), catalogRows));

        Assert.True(statement.ChecksCatalog);
        Assert.Equal(new FormPermissions(false, false),
            PermissionReader.Aggregate(statement.TableCount, statement.ChecksCatalog, rows));
    }

    private static FormSchema PermissionVisibilitySchema(bool hasUnresolvedPage)
    {
        var pages = new List<RawPage> { new(8, "Second", 2), new(9, "First", 0) };
        if (hasUnresolvedPage)
        {
            pages.Add(new RawPage(10, "Not visible", 1));
        }

        return BuildPermissionSchema(ResolvePermissionForm(pages, [PermissionTableKey("SURVEY]Log8"), PermissionTableKey("Survey]Log9")]));
    }

    private static SchemaResolution ResolvePermissionForm(IReadOnlyList<RawPage> pages, IEnumerable<CatalogRow> pageTables) =>
        PhysicalSchema.Resolve(
            [new(PermissionCatalogBase, "UniqueKey", "int", 4), new(PermissionCatalogBase, "RecStatus", "smallint", 2),
                new(PermissionCatalogBase, "FKEY", "nvarchar", 510), PermissionTableKey(PermissionCatalogBase), .. pageTables],
            new RawFormMetadata(new RawView(1, PermissionFormName), pages, []), []);

    private static FormSchema BuildPermissionSchema(SchemaResolution resolution) =>
        FormSchema.Create(FormDefinitionBuilder.Build(resolution.Raw).Definition, resolution);

    private static CatalogRow PermissionTableKey(string table) => new(table, "GlobalRecordId", "nvarchar", 510);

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

        var resolution = PhysicalSchema.Resolve(catalog.ToArray(), Raw(), []);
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
            "StoredIdSelect" => RecordWriter.BuildStoredIdSelect(schema),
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
        // Combines the resolution's and the definition builder's notes without changing their headings.
        public IReadOnlyList<MetadataNote> Notes => [.. Resolution.Notes, .. Built.Notes];
    }
}
