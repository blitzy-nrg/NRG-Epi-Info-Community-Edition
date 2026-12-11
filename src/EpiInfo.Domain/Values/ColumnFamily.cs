using EpiInfo.Domain.Contracts;

namespace EpiInfo.Domain.Values;

// The column family is the storage vocabulary shared by the codec, the validator and the store: a value the
// store receives always has the CLR type of its column's family. Mapping a family to a provider DbType belongs
// to the data layer, so nothing here names a database API type.

/// <summary>
/// The storage family of a column in a per-form data table, which fixes the CLR type of the values the store
/// reads and writes for it.
/// </summary>
public enum ColumnFamily
{
    /// <summary>
    /// A character column (<c>char</c>, <c>nchar</c>, <c>varchar</c>, <c>nvarchar</c>, including the
    /// <c>max</c> forms); the CLR type is <see cref="string"/>.
    /// </summary>
    Text,

    /// <summary>
    /// A legacy long-text column (<c>ntext</c>, <c>text</c>), which multiline fields use; the CLR type is
    /// <see cref="string"/>.
    /// </summary>
    LongText,

    /// <summary>
    /// A numeric column (<c>float</c> for number fields, and the other approximate, exact and integer types
    /// except <c>smallint</c> and <c>tinyint</c>); the CLR type is <see cref="double"/>.
    /// </summary>
    Number,

    /// <summary>A <c>bit</c> column, which checkbox fields use; the CLR type is <see cref="bool"/>.</summary>
    Boolean,

    /// <summary>
    /// A <c>smallint</c> column, which option fields use for the 0-based option index; the CLR type is
    /// <see cref="short"/>.
    /// </summary>
    Int16,

    /// <summary>
    /// A date or date-time column (<c>datetime</c> for date fields); the CLR type is <see cref="DateTime"/>
    /// with kind <see cref="DateTimeKind.Unspecified"/>, written at 00:00:00 for date fields.
    /// </summary>
    Date,
}

/// <summary>
/// Maps SQL Server type names and field types to their <see cref="ColumnFamily"/>.
/// </summary>
public static class ColumnFamilies
{
    /// <summary>
    /// Returns the default family of a SQL Server type name, or null when no family is inferred from that name.
    /// </summary>
    /// <remarks>
    /// The name is matched ignoring case and surrounding white space, and a length or precision suffix is
    /// ignored, so <c>nvarchar(20)</c>, <c>NVARCHAR</c> and <c>nvarchar(max)</c> are all
    /// <see cref="ColumnFamily.Text"/>. The seeded <c>tinyint</c> columns are unsupported Yes/No fields, so
    /// <c>tinyint</c> has no default family, though a recognized number or option alias can use it.
    /// <c>uniqueidentifier</c>, the binary, XML, time and offset types and <c>sql_variant</c> have none either.
    /// </remarks>
    /// <param name="sqlTypeName">A <c>sys.types</c> name, optionally followed by a parenthesised suffix.</param>
    /// <returns>The column family, or null for a type outside every family.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="sqlTypeName"/> is null.</exception>
    public static ColumnFamily? FromSqlType(string sqlTypeName) => FromNormalisedSqlType(Normalise(sqlTypeName));

    private static ColumnFamily? FromNormalisedSqlType(string sqlTypeName) => sqlTypeName switch
    {
        "char" or "nchar" or "varchar" or "nvarchar" => ColumnFamily.Text,
        "ntext" or "text" => ColumnFamily.LongText,
        "float" or "real" or "decimal" or "numeric" or "int" or "bigint" or "money" or "smallmoney"
            => ColumnFamily.Number,
        "bit" => ColumnFamily.Boolean,
        "smallint" => ColumnFamily.Int16,
        "datetime" or "datetime2" or "date" or "smalldatetime" => ColumnFamily.Date,
        _ => null,
    };

    /// <summary>
    /// Returns whether a SQL Server type name is one of the character types <c>char</c>, <c>nchar</c>,
    /// <c>varchar</c> and <c>nvarchar</c>, which decide the column rule for field types without an alias.
    /// </summary>
    /// <remarks>
    /// This predicate uses the <see cref="FromSqlType"/> classification. The types <c>ntext</c> and
    /// <c>text</c> classify as <see cref="ColumnFamily.LongText"/> and are excluded from the column rule.
    /// </remarks>
    /// <param name="sqlTypeName">A <c>sys.types</c> name, optionally followed by a parenthesised suffix.</param>
    /// <returns>True if the name classifies as <see cref="ColumnFamily.Text"/>, otherwise false.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="sqlTypeName"/> is null.</exception>
    public static bool IsCharacterType(string sqlTypeName) => FromSqlType(sqlTypeName) == ColumnFamily.Text;

    /// <summary>
    /// Returns the family whose CLR type carries the values of a field type, or null for a field type that has
    /// no column.
    /// </summary>
    /// <param name="type">The field type.</param>
    /// <returns>
    /// The column family; null for <see cref="FieldType.Label"/>, <see cref="FieldType.Group"/> and
    /// <see cref="FieldType.Unsupported"/>.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="type"/> is not a defined field type.</exception>
    public static ColumnFamily? ForFieldType(FieldType type) => type switch
    {
        FieldType.Text or FieldType.LegalValues => ColumnFamily.Text,
        FieldType.Multiline => ColumnFamily.LongText,
        FieldType.Number => ColumnFamily.Number,
        FieldType.Checkbox => ColumnFamily.Boolean,
        FieldType.Option => ColumnFamily.Int16,
        FieldType.Date => ColumnFamily.Date,
        FieldType.Label or FieldType.Group or FieldType.Unsupported => null,
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    };

    // A compatible column's stored values must decode without error, and its range must hold every value
    // admitted for writes. Number columns of another type instead rely on SQL Server conversion, which can
    // overflow. Text width and encoding are separate from type compatibility.
    internal static bool CanStore(FieldType type, string? sqlTypeName)
    {
        if (sqlTypeName is null || !Enum.IsDefined(type) || ForFieldType(type) is not { } fieldFamily)
        {
            return false;
        }

        var sqlType = Normalise(sqlTypeName);
        var sqlFamily = FromNormalisedSqlType(sqlType);
        return fieldFamily switch
        {
            ColumnFamily.LongText => sqlFamily is ColumnFamily.LongText or ColumnFamily.Text,
            ColumnFamily.Number => sqlFamily is ColumnFamily.Number or ColumnFamily.Int16 || sqlType == "tinyint",
            ColumnFamily.Int16 => OptionCapacityForNormalisedType(sqlType) is not null,
            // Date writes can precede the smalldatetime range.
            ColumnFamily.Date => sqlType is "datetime" or "datetime2" or "date",
            _ => sqlFamily == fieldFamily,
        };
    }

    internal static (int Count, string IndexType) OptionCapacity(string sqlTypeName) =>
        OptionCapacityForNormalisedType(Normalise(sqlTypeName))
        ?? throw new ArgumentException("The SQL type cannot store option indexes.", nameof(sqlTypeName));

    // Reads must fit Int32; writes use Int16 and must also fit the column's nonnegative range.
    private static (int Count, string IndexType)? OptionCapacityForNormalisedType(string sqlType) => sqlType switch
    {
        "tinyint" => (byte.MaxValue + 1, "tinyint"),
        "smallint" or "int" => (short.MaxValue + 1, "smallint"),
        _ => null,
    };

    // Lower-cases with the invariant culture so that the ordinal switch arms above never depend on the
    // current culture (a Turkish culture would otherwise turn "INT" into a dotless-i spelling).
    internal static string Normalise(string sqlTypeName)
    {
        ArgumentNullException.ThrowIfNull(sqlTypeName);

        var name = sqlTypeName.Trim();
        var suffix = name.IndexOf('(');
        if (suffix >= 0)
        {
            name = name[..suffix].TrimEnd();
        }

        return name.ToLowerInvariant();
    }
}
