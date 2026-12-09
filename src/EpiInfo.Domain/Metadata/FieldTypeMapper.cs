using EpiInfo.Domain.Contracts;
using EpiInfo.Domain.Values;

namespace EpiInfo.Domain.Metadata;

// This is the one place a metaFieldTypes name becomes a FieldType. Every name it tests is a metaFieldTypes
// name, never a form or field name, so a form the application has never seen maps by the same rules.

/// <summary>The outcome of mapping one <c>metaFields</c> row with <see cref="FieldTypeMapper.Map"/>.</summary>
/// <remarks>
/// Callers check <see cref="IsSystem"/> first: a system row is left out of the form definition, and its
/// <see cref="Type"/> (<see cref="FieldType.Unsupported"/>) and <see cref="UnsupportedType"/> (null) carry no
/// meaning.
/// </remarks>
/// <param name="IsSystem">
/// True for the system rows <c>RecStatus</c>, <c>UniqueKey</c>, <c>ForeignKey</c> and <c>GlobalRecordId</c>,
/// and for every row without a <c>PageId</c>; such a row belongs to no page and is excluded from the definition.
/// </param>
/// <param name="Type">The field type of a non-system row.</param>
/// <param name="UnsupportedType">
/// <see cref="RawField.FieldTypeName"/> exactly as stored when <see cref="Type"/> is
/// <see cref="FieldType.Unsupported"/> and the row is not a system row; null otherwise.
/// </param>
/// <param name="ByColumnRule">
/// True when the row's type name has no alias, so the type of its physical column decided the result,
/// whatever that result is.
/// </param>
/// <param name="DemotedForColumn">
/// True when the row would be a data field, or its type is decided by the column rule, but its column did not
/// resolve (<see cref="PhysicalColumn.Status"/> is not <see cref="ColumnStatus.Resolved"/>), so it became
/// <see cref="FieldType.Unsupported"/>. The column status gives the reason: a missing or ambiguous column, or
/// a missing page table.
/// </param>
public sealed record FieldTypeMapping(
    bool IsSystem,
    FieldType Type,
    string? UnsupportedType,
    bool ByColumnRule,
    bool DemotedForColumn = false);

/// <summary>
/// Maps a <c>metaFields</c> row, through its <c>metaFieldTypes</c> name and its physical column, to the
/// <see cref="FieldType"/> the form definition carries.
/// </summary>
/// <remarks>
/// <para>
/// Type names are compared ignoring case and white space, so <c>Phone Number</c>, <c>phonenumber</c> and
/// <c>PHONE NUMBER</c> are one name. The rules apply in this order, and the first that matches decides:
/// </para>
/// <list type="number">
/// <item><description>
/// System: the name is <c>RecStatus</c>, <c>UniqueKey</c>, <c>ForeignKey</c> or <c>GlobalRecordId</c>, or the
/// row has no <c>PageId</c>. The name decides, never <c>metaFieldTypes.IsSystem</c>, which the seeded
/// <c>GlobalRecordId</c> type leaves 0.
/// </description></item>
/// <item><description>Encrypted: <c>metaFields.IsEncrypted</c> makes any type unsupported.</description></item>
/// <item><description>
/// Unsupported types: <c>Grid</c>, <c>Image</c>, <c>Mirror</c>, <c>GUID</c>, <c>Command Button</c>,
/// <c>Relate</c>, <c>Yes/No</c>, <c>Date/Time</c> and <c>Time</c>, matched exactly, and any name containing
/// <c>GPS</c> or <c>Geocode</c>.
/// </description></item>
/// <item><description>
/// Aliases: <c>Text</c> and <c>Phone Number</c> to <see cref="FieldType.Text"/>; <c>Label/Title</c> to
/// <see cref="FieldType.Label"/>; <c>Group</c>, <c>Multiline</c>, <c>Number</c>, <c>Date</c>,
/// <c>Checkbox</c> and <c>Option</c> to the type of the same name; <c>Legal Values</c> to
/// <see cref="FieldType.LegalValues"/>.
/// </description></item>
/// <item><description>
/// Column rule, for every other name (for example <c>Text (Uppercase)</c>, <c>Codes</c>,
/// <c>Comment Legal</c>, <c>List</c>, <c>Unknown</c>): <see cref="FieldType.Text"/> when the resolved column
/// is a character type (<c>char</c>, <c>nchar</c>, <c>varchar</c>, <c>nvarchar</c>), otherwise unsupported, so
/// a column the application cannot map is never written.
/// </description></item>
/// </list>
/// <para>
/// A data type from an alias, and every column-rule row, need a resolved column; without one the row becomes
/// unsupported and <see cref="FieldTypeMapping.DemotedForColumn"/> is set. Labels, groups and the first three
/// rules never look at the column. The mapper is pure and keeps no state, so it is safe on any thread.
/// </para>
/// </remarks>
public static class FieldTypeMapper
{
    private static readonly FieldTypeMapping SystemRow = new(true, FieldType.Unsupported, null, false);

    /// <summary>Maps one <c>metaFields</c> row to its field type by the rules of <see cref="FieldTypeMapper"/>.</summary>
    /// <param name="field">The row with its <c>metaFieldTypes</c> name and its resolved physical column.</param>
    /// <returns>The mapping; check <see cref="FieldTypeMapping.IsSystem"/> before reading its type.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="field"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// The row has no <see cref="RawField.FieldTypeName"/>, or the rules need its column and it has no
    /// <see cref="RawField.Column"/>.
    /// </exception>
    public static FieldTypeMapping Map(RawField field)
    {
        ArgumentNullException.ThrowIfNull(field);
        if (field.FieldTypeName is null)
        {
            throw new ArgumentException("The field has no metaFieldTypes name.", nameof(field));
        }

        var name = Normalise(field.FieldTypeName);

        if (field.PageId is null || IsSystemName(name))
        {
            return SystemRow;
        }

        if (field.IsEncrypted || IsUnsupportedName(name))
        {
            return Unsupported(field, byColumnRule: false, demoted: false);
        }

        var alias = Alias(name);
        if (alias is FieldType.Label or FieldType.Group)
        {
            return new FieldTypeMapping(false, alias.Value, null, false);
        }

        var column = field.Column ?? throw new ArgumentException("The field has no physical column.", nameof(field));
        var byColumnRule = alias is null;
        if (column.Status != ColumnStatus.Resolved)
        {
            return Unsupported(field, byColumnRule, demoted: true);
        }

        if (alias is { } aliased)
        {
            return new FieldTypeMapping(false, aliased, null, false);
        }

        // A resolved column without a type name is treated as non-character rather than rejected: the column
        // rule's purpose is that a column of unknown type is never written.
        return column.SqlTypeName is { } sqlType && ColumnFamilies.IsCharacterType(sqlType)
            ? new FieldTypeMapping(false, FieldType.Text, null, true)
            : Unsupported(field, byColumnRule: true, demoted: false);
    }

    /// <summary>
    /// Returns whether a field type is a data type: one whose field has a column in its page table and a value
    /// in <c>values</c>.
    /// </summary>
    /// <param name="type">The field type.</param>
    /// <returns>
    /// True for <see cref="FieldType.Text"/>, <see cref="FieldType.Multiline"/>, <see cref="FieldType.Number"/>,
    /// <see cref="FieldType.Date"/>, <see cref="FieldType.Checkbox"/>, <see cref="FieldType.Option"/> and
    /// <see cref="FieldType.LegalValues"/>; false for labels, groups and unsupported fields.
    /// </returns>
    public static bool IsDataType(FieldType type) => type is FieldType.Text
        or FieldType.Multiline
        or FieldType.Number
        or FieldType.Date
        or FieldType.Checkbox
        or FieldType.Option
        or FieldType.LegalValues;

    private static FieldTypeMapping Unsupported(RawField field, bool byColumnRule, bool demoted) =>
        new(false, FieldType.Unsupported, field.FieldTypeName, byColumnRule, demoted);

    private static bool IsSystemName(string name) =>
        name is "RECSTATUS" or "UNIQUEKEY" or "FOREIGNKEY" or "GLOBALRECORDID";

    private static bool IsUnsupportedName(string name) =>
        name is "GRID" or "IMAGE" or "MIRROR" or "GUID" or "COMMANDBUTTON" or "RELATE" or "YES/NO"
            or "DATE/TIME" or "TIME"
        || name.Contains("GPS", StringComparison.Ordinal)
        || name.Contains("GEOCODE", StringComparison.Ordinal);

    private static FieldType? Alias(string name) => name switch
    {
        "TEXT" or "PHONENUMBER" => FieldType.Text,
        "LABEL/TITLE" => FieldType.Label,
        "GROUP" => FieldType.Group,
        "MULTILINE" => FieldType.Multiline,
        "NUMBER" => FieldType.Number,
        "DATE" => FieldType.Date,
        "CHECKBOX" => FieldType.Checkbox,
        "OPTION" => FieldType.Option,
        "LEGALVALUES" => FieldType.LegalValues,
        _ => null,
    };

    // Every white-space character is removed, not only the ASCII space, so a stray tab or trailing line break in
    // a stored name cannot change its type. Upper-casing is invariant, so the ordinal comparisons above never
    // depend on the current culture.
    private static string Normalise(string fieldTypeName) =>
        new string(fieldTypeName.Where(c => !char.IsWhiteSpace(c)).ToArray()).ToUpperInvariant();
}
