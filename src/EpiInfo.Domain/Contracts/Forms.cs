namespace EpiInfo.Domain.Contracts;

// These records are the exact form-definition wire types of the Data Entry API. The JSON options serialise
// them camelCase, the OpenAPI document names its schemas after them, and the web client asserts mutual
// assignability against those schemas. Each record is therefore flat and positional: no base record,
// attribute, computed or extra public property, because any of them would change a schema. A response
// carries every member, with null where there is no value.
//
// Nothing here names a seeded form or field: every value comes from metaViews, metaPages, metaFields,
// metaFieldTypes and the physical schema, read at run time. Record equality compares the list members by
// reference, so tests compare members, not whole records.

/// <summary>The rendering and value family of a field, decided by <c>FieldTypeMapper</c>.</summary>
/// <remarks>
/// The API's camelCase string-enum converter writes each member as <c>label</c>, <c>group</c>, <c>text</c>,
/// <c>multiline</c>, <c>number</c>, <c>date</c>, <c>checkbox</c>, <c>option</c>, <c>legalValues</c> or
/// <c>unsupported</c>, so the member names and their order are part of the contract.
/// </remarks>
public enum FieldType
{
    /// <summary>Prompt text shown as a heading; no column and no value.</summary>
    Label,

    /// <summary>A heading that opens a section of the fields after it; no column and no value.</summary>
    Group,

    /// <summary>Single-line text, phone numbers included; the value is a string.</summary>
    Text,

    /// <summary>Multiline text; the value is a string.</summary>
    Multiline,

    /// <summary>A number; the value is a JSON number.</summary>
    Number,

    /// <summary>A date; the value is a <c>YYYY-MM-DD</c> string.</summary>
    Date,

    /// <summary>A checkbox; the value is a boolean.</summary>
    Checkbox,

    /// <summary>A radio group; the value is the 0-based integer index of the chosen option.</summary>
    Option,

    /// <summary>A drop-down of code-table texts; the value is the chosen text.</summary>
    LegalValues,

    /// <summary>A field the application does not render or write; shown as a disabled placeholder.</summary>
    Unsupported,
}

/// <summary>One item of the forms list.</summary>
/// <param name="ViewId"><c>metaViews.ViewId</c>, the id every form route takes.</param>
/// <param name="Name"><c>metaViews.Name</c>, in its stored casing.</param>
/// <param name="PageCount">The number of <c>metaPages</c> rows of the form.</param>
public sealed record FormSummary(int ViewId, string Name, int PageCount);

/// <summary>The structure of one form, from which the client renders every page.</summary>
/// <remarks>
/// <c>FormDefinitionBuilder</c> is the only production constructor. The store returns
/// <see cref="UnsupportedCheckCode"/> empty, and the API fills it with a <c>with</c> expression from the
/// interpreter's analysis of the form's program.
/// </remarks>
/// <param name="ViewId"><c>metaViews.ViewId</c>.</param>
/// <param name="Name"><c>metaViews.Name</c>, in its stored casing.</param>
/// <param name="Pages">Every page of the form, in <c>metaPages.Position</c> order.</param>
/// <param name="GridColumns">
/// The names, in stored casing, of the first 8 data fields (neither label, group nor unsupported) in page
/// position, then tab index, order. The records list and search return exactly these fields.
/// </param>
/// <param name="UnsupportedCheckCode">
/// The info and warning diagnostics for the form's check code: unsupported commands, functions and syntax,
/// skipped <c>GEOCODE</c> statements, and blocks attached to fields that never raise events.
/// </param>
public sealed record FormDefinition(
    int ViewId,
    string Name,
    IReadOnlyList<PageDef> Pages,
    IReadOnlyList<string> GridColumns,
    IReadOnlyList<Diagnostic> UnsupportedCheckCode);

/// <summary>One page of a form.</summary>
/// <param name="PageId"><c>metaPages.PageId</c>; the page table is the form name followed by this id.</param>
/// <param name="Name"><c>metaPages.Name</c>, as stored.</param>
/// <param name="Position"><c>metaPages.Position</c>, which orders the pages of the form.</param>
/// <param name="Fields">
/// Every <c>metaFields</c> row with this page's id, labels, groups and unsupported fields included, in
/// <c>TabIndex</c> order.
/// </param>
public sealed record PageDef(int PageId, string Name, int Position, IReadOnlyList<FieldDef> Fields);

/// <summary>One field of a page.</summary>
/// <param name="Name">
/// <c>metaFields.Name</c> in its stored casing; it is also the field's column name and the key of its value.
/// </param>
/// <param name="FieldType">The field's rendering and value family.</param>
/// <param name="Prompt">
/// <c>metaFields.PromptText</c>, or null when the metadata has none; the client then labels the field with
/// <paramref name="Name"/>.
/// </param>
/// <param name="TabIndex"><c>metaFields.TabIndex</c>, which orders the fields of a page.</param>
/// <param name="PageId">The <c>metaPages.PageId</c> of the page that holds the field.</param>
/// <param name="Unsupported">
/// True exactly when <paramref name="FieldType"/> is
/// <see cref="EpiInfo.Domain.Contracts.FieldType.Unsupported"/>.
/// </param>
/// <param name="UnsupportedType">
/// The <c>metaFieldTypes</c> name of an unsupported field, which the client's placeholder shows; null exactly
/// when the field is supported.
/// </param>
/// <param name="Validation">The rules the server enforces on the field's value and the client repeats.</param>
/// <param name="Options">
/// The choices of an <see cref="EpiInfo.Domain.Contracts.FieldType.Option"/> or
/// <see cref="EpiInfo.Domain.Contracts.FieldType.LegalValues"/> field; null for every other type.
/// </param>
public sealed record FieldDef(
    string Name,
    FieldType FieldType,
    string? Prompt,
    int TabIndex,
    int PageId,
    bool Unsupported,
    string? UnsupportedType,
    FieldValidation Validation,
    IReadOnlyList<FieldOption>? Options);

/// <summary>The validation rules of one field, normalised from its metadata.</summary>
/// <remarks>
/// <paramref name="Lower"/> and <paramref name="Upper"/> are typed <see cref="object"/> so that the JSON
/// serialiser writes their runtime type, a number or a string; the OpenAPI schema renders them as
/// <c>number | string | null</c>.
/// </remarks>
/// <param name="Required"><c>metaFields.IsRequired</c>.</param>
/// <param name="ReadOnly">
/// <c>metaFields.IsReadOnly</c>. A value supplied for a read-only field is ignored and never written.
/// </param>
/// <param name="MaxLength">
/// The effective maximum length in characters of a character column: the smaller of a positive
/// <c>metaFields.MaxLength</c> and the column's fixed capacity, or whichever of the two applies when only one
/// does (an unbounded column such as <c>nvarchar(max)</c> or <c>ntext</c> has no fixed capacity). Null for a
/// non-character column and when neither applies.
/// </param>
/// <param name="Lower">
/// The lower bound: a boxed <see cref="double"/> on a number field, a <c>yyyy-MM-dd</c> string on a date
/// field; null on other types and when the bound is unset or does not parse.
/// </param>
/// <param name="Upper">
/// The upper bound, typed as <paramref name="Lower"/>.
/// </param>
/// <param name="Pattern">
/// <c>metaFields.Pattern</c>, or null when it is empty; the literal <c>None</c> is kept.
/// </param>
public sealed record FieldValidation(
    bool Required,
    bool ReadOnly,
    int? MaxLength,
    object? Lower,
    object? Upper,
    string? Pattern);

/// <summary>One choice of an option or legal-values field.</summary>
/// <remarks>
/// <paramref name="Value"/> is typed <see cref="object"/> so that the JSON serialiser writes its runtime type;
/// the OpenAPI schema renders it as <c>string | number</c>.
/// </remarks>
/// <param name="Value">
/// The stored value: a boxed <see cref="int"/>, the 0-based index of the choice, on an option field; the text
/// itself, equal to <paramref name="Label"/>, on a legal-values field.
/// </param>
/// <param name="Label">The text shown for the choice.</param>
public sealed record FieldOption(object Value, string Label);
