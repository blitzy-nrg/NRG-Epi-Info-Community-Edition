namespace EpiInfo.Domain.Metadata;

/// <summary>
/// One <c>metaViews</c> row exactly as the store read it: <c>ViewId</c> and <c>Name</c>.
/// </summary>
/// <remarks>
/// <see cref="Name"/> is also the base-table name of the form, and each page table is named
/// <see cref="Name"/> followed by <see cref="RawPage.PageId"/>. The value is carried in its stored
/// casing; matching it against the catalog spelling is the store's job.
/// </remarks>
/// <param name="ViewId"><c>metaViews.ViewId</c>.</param>
/// <param name="Name"><c>metaViews.Name</c>, in its stored casing.</param>
public sealed record RawView(int ViewId, string Name);

/// <summary>
/// One <c>metaPages</c> row of the view exactly as the store read it: <c>PageId</c>, <c>Name</c>
/// and <c>Position</c>.
/// </summary>
/// <param name="PageId"><c>metaPages.PageId</c>.</param>
/// <param name="Name"><c>metaPages.Name</c>, as stored.</param>
/// <param name="Position"><c>metaPages.Position</c>, a <c>smallint</c> widened to <see cref="int"/>.</param>
public sealed record RawPage(int PageId, string Name, int Position);

/// <summary>
/// The outcome of resolving a <c>metaFields</c> row to a column of its page table in schema <c>dbo</c>.
/// </summary>
/// <remarks>
/// The page table of a field is <c>metaViews.Name</c> followed by <c>metaPages.PageId</c>, not
/// <c>metaFields.DataTableName</c>, which holds the base-table name in the seeded metadata.
/// </remarks>
public enum ColumnStatus
{
    /// <summary>
    /// Exactly one catalog column of the field's page table matched <c>metaFields.Name</c>: an ordinal
    /// match first, otherwise a single <see cref="StringComparer.OrdinalIgnoreCase"/> match.
    /// </summary>
    Resolved,

    /// <summary>The field's page table exists, but none of its columns matched <c>metaFields.Name</c>.</summary>
    Missing,

    /// <summary>
    /// No column matched ordinally and two or more matched ignoring case, which only a case-sensitive
    /// collation allows. Consumers treat it as <see cref="Missing"/>.
    /// </summary>
    Ambiguous,

    /// <summary>
    /// No usable <c>dbo</c> table resolved for the field's page. The page or table may be missing, the table
    /// name may be ambiguous, or a matched table may be unusable because <c>GlobalRecordId</c> did not resolve,
    /// another form claims it, or it has all the required base-table columns.
    /// </summary>
    NoPageTable,

    /// <summary>
    /// A row without a page has no column to look up. The store may also mark a label or group row this way.
    /// The mapper ignores column status for system rows, labels and groups, so <see cref="Missing"/> is
    /// equally acceptable for those types.
    /// </summary>
    NotApplicable,
}

/// <summary>
/// The physical column a <c>metaFields</c> row resolved to, read from <c>sys.columns</c> and
/// <c>sys.types</c>, or the reason it did not resolve.
/// </summary>
/// <remarks>
/// Column details are set only when <see cref="Status"/> is <see cref="ColumnStatus.Resolved"/>, and are
/// null otherwise.
/// </remarks>
/// <param name="Status">How the resolution ended.</param>
/// <param name="CatalogName">The column's spelling in the catalog, which every statement uses.</param>
/// <param name="SqlTypeName">
/// The <c>sys.types</c> name as the catalog returns it, in lower case (for example <c>nvarchar</c>,
/// <c>ntext</c>, <c>float</c>, <c>datetime</c>, <c>bit</c>, <c>smallint</c>, <c>tinyint</c>).
/// </param>
/// <param name="CharacterCapacity">
/// For bounded <c>nchar</c> and <c>nvarchar</c>, <c>sys.columns.max_length</c> divided by two gives UTF-16
/// code units, the units used by length validation. A supplementary character takes two code units.
/// For bounded <c>char</c> and <c>varchar</c>, capacity is the catalog byte count. It matches the character
/// count only when each character uses one byte in the column's code page.
/// <c>-1</c> marks unbounded <c>nvarchar(max)</c>, <c>varchar(max)</c>, <c>ntext</c> and <c>text</c>,
/// regardless of the catalog length for <c>ntext</c> and <c>text</c>. Non-character types have null capacity.
/// </param>
/// <param name="CodePage">
/// The code page for <c>char</c>, <c>varchar</c> and <c>text</c> columns, or null for other types and
/// unresolved columns.
/// </param>
public sealed record PhysicalColumn(
    ColumnStatus Status, string? CatalogName, string? SqlTypeName, int? CharacterCapacity, int? CodePage = null)
{
    /// <summary>A column that is not needed, with every detail null.</summary>
    public static PhysicalColumn NotApplicable { get; } = new(ColumnStatus.NotApplicable, null, null, null);

    /// <summary>A column absent from an existing page table, with every detail null.</summary>
    public static PhysicalColumn Missing { get; } = new(ColumnStatus.Missing, null, null, null);
}

/// <summary>
/// One <c>metaFields</c> row of the view exactly as the store read it, joined to <c>metaFieldTypes</c> on
/// <c>FieldTypeId</c>, with its physical column and, for a code-table field, the code-table texts.
/// </summary>
/// <remarks>
/// Metadata strings and bounds stay raw, and <see cref="List"/> is not split. Normalising and mapping that
/// metadata is <c>FormDefinitionBuilder</c>'s and <c>FieldTypeMapper</c>'s job. The store prepares the code-table
/// texts separately; record equality compares <see cref="CodeList"/> by reference.
/// </remarks>
/// <param name="FieldId"><c>metaFields.FieldId</c>.</param>
/// <param name="Name"><c>metaFields.Name</c>, in its stored casing.</param>
/// <param name="PromptText"><c>metaFields.PromptText</c>, as stored; it may contain line breaks.</param>
/// <param name="TabIndex"><c>metaFields.TabIndex</c>, a nullable <c>decimal</c>.</param>
/// <param name="PageId">
/// <c>metaFields.PageId</c>; null for rows that belong to no page, including the seeded system rows.
/// The mapper uses only <paramref name="FieldTypeName"/> to identify system rows.
/// </param>
/// <param name="FieldTypeName">
/// <c>metaFieldTypes.Name</c> of the row's <c>FieldTypeId</c>, as stored (for example <c>Comment Legal</c>
/// or <c>Yes/No</c>).
/// </param>
/// <param name="IsRequired"><c>metaFields.IsRequired</c>; NULL arrives as false.</param>
/// <param name="IsReadOnly"><c>metaFields.IsReadOnly</c>; NULL arrives as false.</param>
/// <param name="IsEncrypted"><c>metaFields.IsEncrypted</c>; NULL arrives as false.</param>
/// <param name="MaxLength"><c>metaFields.MaxLength</c>, a nullable <c>smallint</c>; 0 means unset.</param>
/// <param name="Lower"><c>metaFields.Lower</c>, the raw lower-bound text.</param>
/// <param name="Upper"><c>metaFields.Upper</c>, the raw upper-bound text.</param>
/// <param name="Pattern"><c>metaFields.Pattern</c>, the raw pattern text.</param>
/// <param name="SourceTableName"><c>metaFields.SourceTableName</c>, the code table of a legal-values field.</param>
/// <param name="TextColumnName"><c>metaFields.TextColumnName</c>, the code-table column displayed and stored.</param>
/// <param name="Sort"><c>metaFields.Sort</c>; NULL arrives as false.</param>
/// <param name="List">
/// <c>metaFields.List</c>, unsplit: the option list of an option field and the member list of a group field.
/// </param>
/// <param name="Column">The resolution of <see cref="Name"/> in the field's page table.</param>
/// <param name="CodeList">
/// The distinct, untrimmed texts of <see cref="TextColumnName"/> in <see cref="SourceTableName"/>, in the order
/// the code-table query returned them. A SQL NULL is kept as a single blank (<c>""</c>) entry. When
/// <see cref="Sort"/> is true, the query orders by the column (converted to text for <c>text</c>, <c>ntext</c>
/// and <c>xml</c>) if possible; otherwise the query makes no order guarantee. Empty when the query returns
/// no rows; null when no source resolves or the load did not read options.
/// </param>
public sealed record RawField(
    int FieldId,
    string Name,
    string? PromptText,
    decimal? TabIndex,
    int? PageId,
    string FieldTypeName,
    bool IsRequired,
    bool IsReadOnly,
    bool IsEncrypted,
    int? MaxLength,
    string? Lower,
    string? Upper,
    string? Pattern,
    string? SourceTableName,
    string? TextColumnName,
    bool Sort,
    string? List,
    PhysicalColumn Column,
    IReadOnlyList<string>? CodeList);

/// <summary>
/// The metadata of one form exactly as the store read it, handed to <c>FormDefinitionBuilder</c>.
/// </summary>
/// <remarks>
/// <see cref="Pages"/> holds every <c>metaPages</c> row of the view and <see cref="Fields"/> every
/// <c>metaFields</c> row of the view, system rows included. Both are in any order; ordering pages by
/// position and fields by tab index is the builder's job. Record equality compares the lists by reference.
/// </remarks>
/// <param name="View">The <c>metaViews</c> row.</param>
/// <param name="Pages">Every <c>metaPages</c> row of the view.</param>
/// <param name="Fields">Every <c>metaFields</c> row of the view.</param>
public sealed record RawFormMetadata(RawView View, IReadOnlyList<RawPage> Pages, IReadOnlyList<RawField> Fields);
