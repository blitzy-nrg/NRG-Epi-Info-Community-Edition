using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Data;
using System.Text;
using Dapper;
using EpiInfo.Domain.Values;

namespace EpiInfo.Data.Sql;

/// <summary>
/// One parameter of a command, exactly as <see cref="DbParameters"/> recorded it.
/// </summary>
/// <param name="Name">The parameter name without the leading <c>@</c>; the statement text refers to it as <c>@Name</c>.</param>
/// <param name="Value">The CLR value as given, or null for SQL NULL; never <see cref="DBNull"/>.</param>
/// <param name="DbType">The provider type the value is bound as.</param>
/// <param name="Size">
/// The parameter size in characters for string types, <c>-1</c> for an unbounded string, or null to let the
/// provider decide (every non-string type).
/// </param>
internal readonly record struct DbParameterEntry(string Name, object? Value, DbType DbType, int? Size);

/// <summary>
/// The one rule for binding values to SQL Server: every value a statement of this project sends is added
/// here with an explicit <see cref="DbType"/> and, for strings, an explicit size, and is never written into
/// statement text.
/// </summary>
/// <remarks>
/// <para>
/// Values reaching this class have already passed the request-shape and field-rule checks. This class checks
/// CLR type and parameter size. It refuses ANSI text a target code page cannot represent or whose only byte
/// overflow is trailing spaces that SQL Server would drop without an error. Other ANSI byte overflow reaches
/// SQL Server for its truncation error. This class never converts or shortens a value.
/// </para>
/// <para>
/// Parameter names are positional and chosen by the statement builders (<c>v0</c>, <c>c0</c>, <c>id</c>,
/// <c>uk</c>, <c>offset</c>, <c>take</c>, <c>q</c>, <c>res</c>, <c>rs</c> and so on). They are never derived
/// from <c>metaFields.Name</c> or any other metadata or caller text, unlike legacy, which named each
/// parameter <c>"@" + fieldName</c> and wrote the logon name and record id as quoted literals.
/// </para>
/// <para>
/// No message of an exception thrown here contains a bound value, because values can be field values, which
/// no log entry or response may carry. An instance belongs to one command and is not thread-safe.
/// </para>
/// </remarks>
internal sealed class DbParameters
{
    // The unbounded size: nvarchar(max) for DbType.String.
    private const int Unbounded = -1;

    private static readonly ConcurrentDictionary<int, Encoding> StrictWriteEncodings = new();

    private readonly List<DbParameterEntry> _entries = [];
    private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Creates an empty parameter set.</summary>
    internal DbParameters()
    {
        Entries = new ReadOnlyCollection<DbParameterEntry>(_entries);
    }

    /// <summary>The parameters in the order they were added.</summary>
    internal IReadOnlyList<DbParameterEntry> Entries { get; }

    /// <summary>
    /// Adds a parameter with an explicitly chosen type, for values that are not field values: keys and counts
    /// (<see cref="DbType.Int32"/>), row offsets (<see cref="DbType.Int64"/>, calculated in 64 bits to avoid overflow),
    /// <c>RecStatus</c> (<see cref="DbType.Int16"/>, a <c>smallint</c> column) and save stamps (logon name as
    /// <see cref="DbType.String"/> with a size, time as <see cref="DbType.DateTime"/>).
    /// </summary>
    /// <param name="name">The positional parameter name, without <c>@</c>.</param>
    /// <param name="value">The value; null or <see cref="DBNull.Value"/> binds SQL NULL and is recorded as null.</param>
    /// <param name="dbType">The provider type.</param>
    /// <param name="size">The size, or null to let the provider decide.</param>
    /// <returns>This instance, for chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is not a valid parameter name.</exception>
    /// <exception cref="InvalidOperationException">
    /// The name is already used, ignoring case, or a string value is longer than a positive
    /// <paramref name="size"/>.
    /// </exception>
    internal DbParameters Add(string name, object? value, DbType dbType, int? size = null)
    {
        var bound = value is DBNull ? null : value;
        if (bound is string text && size is > 0)
        {
            EnsureFits(text, size.Value);
        }

        return Append(name, bound, dbType, size);
    }

    /// <summary>
    /// Adds a value written to a data-table column, typed by the column's family (the write rows of the
    /// binding table).
    /// </summary>
    /// <remarks>
    /// <list type="table">
    /// <item><term><see cref="ColumnFamily.Text"/> and <see cref="ColumnFamily.LongText"/></term>
    /// <description><see cref="string"/> as <see cref="DbType.String"/>, sized to <paramref name="capacity"/>
    /// when positive (the character capacity of <c>nchar(n)</c>/<c>nvarchar(n)</c>, or <c>n</c> of
    /// <c>char(n)</c>/<c>varchar(n)</c>), and <c>-1</c> otherwise (including <c>nvarchar(max)</c>,
    /// <c>varchar(max)</c>, <c>ntext</c> and <c>text</c>).</description></item>
    /// <item><term><see cref="ColumnFamily.Number"/></term><description><see cref="double"/> as
    /// <see cref="DbType.Double"/>; every seeded number column is <c>float</c>.</description></item>
    /// <item><term><see cref="ColumnFamily.Int16"/></term><description><see cref="short"/> as
    /// <see cref="DbType.Int16"/>, the option index.</description></item>
    /// <item><term><see cref="ColumnFamily.Boolean"/></term><description><see cref="bool"/> as
    /// <see cref="DbType.Boolean"/>.</description></item>
    /// <item><term><see cref="ColumnFamily.Date"/></term><description><see cref="DateTime"/> as
    /// <see cref="DbType.DateTime"/>, the type of the <c>datetime</c> column; validation keeps written dates
    /// within its range.</description></item>
    /// </list>
    /// A positive size limits the UTF-16 length of the Unicode parameter. When <paramref name="codePage"/>
    /// is supplied, text must be representable in that code page. For a bounded ANSI column, an overflow
    /// made up only of trailing spaces is refused because SQL Server would drop them without an error.
    /// Other byte overflow is bound unchanged as Unicode so SQL Server reports truncation.
    /// A null value binds SQL NULL with the same type and size, so a supplied null stores NULL.
    /// </remarks>
    /// <param name="name">The positional parameter name, without <c>@</c>.</param>
    /// <param name="family">The column's family.</param>
    /// <param name="capacity">The physical capacity; <c>-1</c> for max/LOB types or null when not supplied.</param>
    /// <param name="codePage">The target ANSI column's code page, or null for other column types.</param>
    /// <param name="value">The value, already validated and of the family's CLR type, or null.</param>
    /// <returns>This instance, for chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is not a valid parameter name.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="family"/> is not a defined family.</exception>
    /// <exception cref="InvalidOperationException">
    /// The name is already used, or the value's CLR type does not match the family. A text value also
    /// fails if it exceeds the parameter's UTF-16 length limit, cannot be represented by the supplied
    /// code page (including when the encoding is unavailable), or exceeds a bounded ANSI column's byte
    /// limit only by trailing spaces that SQL Server would drop without an error.
    /// </exception>
    internal DbParameters AddWrite(string name, ColumnFamily family, int? capacity, int? codePage, object? value)
    {
        var (dbType, size, expected) = family switch
        {
            ColumnFamily.Text or ColumnFamily.LongText =>
                (DbType.String, capacity is > 0 ? capacity.Value : Unbounded, typeof(string)),
            ColumnFamily.Number => (DbType.Double, (int?)null, typeof(double)),
            ColumnFamily.Int16 => (DbType.Int16, (int?)null, typeof(short)),
            ColumnFamily.Boolean => (DbType.Boolean, (int?)null, typeof(bool)),
            ColumnFamily.Date => (DbType.DateTime, (int?)null, typeof(DateTime)),
            _ => throw new ArgumentOutOfRangeException(nameof(family)),
        };

        if (value is not null && value.GetType() != expected)
        {
            throw new InvalidOperationException(
                $"A value of type {value.GetType().Name} cannot be written to a column of family {family}.");
        }

        if (value is string text)
        {
            if (size is > 0)
            {
                EnsureFits(text, size.Value);
            }

            if (codePage is int targetCodePage)
            {
                EnsureAnsiTextFits(text, targetCodePage, size);
            }
        }

        return Append(name, value, dbType, size);
    }

    /// <summary>
    /// Adds a search operand: a criterion's equality, <c>LIKE</c> or comparison operand, or the records
    /// list's <c>q</c> pattern (the search rows of the binding table).
    /// </summary>
    /// <remarks>
    /// <list type="table">
    /// <item><term><see cref="string"/></term><description><see cref="DbType.String"/> with size <c>-1</c>,
    /// never the column width, so a long operand or <c>LIKE</c> pattern is compared in full. The callers
    /// enforce the 4,000-code-unit <c>LIKE</c> limit before binding; this method never shortens.</description></item>
    /// <item><term><see cref="double"/></term><description><see cref="DbType.Double"/>; SQL Server widens the
    /// column for the comparison.</description></item>
    /// <item><term><see cref="short"/></term><description><see cref="DbType.Int16"/>, an option index already
    /// range-checked against <c>smallint</c>.</description></item>
    /// <item><term><see cref="DateTime"/></term><description><see cref="DbType.DateTime2"/>, so an operand
    /// before 1753, outside <c>datetime</c>'s range, still compares against the converted
    /// column.</description></item>
    /// <item><term><see cref="bool"/></term><description><see cref="DbType.Boolean"/>.</description></item>
    /// </list>
    /// </remarks>
    /// <param name="name">The positional parameter name, without <c>@</c>.</param>
    /// <param name="operand">The parsed operand.</param>
    /// <returns>This instance, for chaining.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="operand"/> is null: an empty criterion is an <c>IS NULL</c> predicate with no parameter.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="name"/> is not a valid parameter name.</exception>
    /// <exception cref="InvalidOperationException">
    /// The name is already used, or the operand's CLR type is none of the five above.
    /// </exception>
    internal DbParameters AddSearchOperand(string name, object operand)
    {
        ArgumentNullException.ThrowIfNull(operand);

        var (dbType, size) = operand switch
        {
            string => (DbType.String, Unbounded),
            double => (DbType.Double, (int?)null),
            short => (DbType.Int16, (int?)null),
            DateTime => (DbType.DateTime2, (int?)null),
            bool => (DbType.Boolean, (int?)null),
            _ => throw new InvalidOperationException(
                $"A search operand of type {operand.GetType().Name} cannot be bound."),
        };

        return Append(name, operand, dbType, size);
    }

    /// <summary>
    /// Adds a text compared with a stored key, such as a <c>GlobalRecordId</c> in a <c>WHERE</c> clause, as
    /// <see cref="DbType.String"/> with size <c>-1</c>.
    /// </summary>
    /// <remarks>
    /// The unbounded size keeps an over-long caller-supplied id whole, so it can never be truncated into a
    /// match with a stored id.
    /// </remarks>
    /// <param name="name">The positional parameter name, without <c>@</c>.</param>
    /// <param name="value">The text to compare.</param>
    /// <returns>This instance, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="name"/> is not a valid parameter name.</exception>
    /// <exception cref="InvalidOperationException">The name is already used.</exception>
    internal DbParameters AddLookupText(string name, string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return Append(name, value, DbType.String, Unbounded);
    }

    /// <summary>
    /// Adds application-supplied text as <see cref="DbType.String"/> with the given size: the schema name
    /// (<c>sysname</c>, 128) or the application-lock resource (255).
    /// </summary>
    /// <param name="name">The positional parameter name, without <c>@</c>.</param>
    /// <param name="value">The text.</param>
    /// <param name="size">The size in characters; must be positive.</param>
    /// <returns>This instance, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="size"/> is zero or negative.</exception>
    /// <exception cref="ArgumentException"><paramref name="name"/> is not a valid parameter name.</exception>
    /// <exception cref="InvalidOperationException">
    /// The name is already used, or <paramref name="value"/> is longer than <paramref name="size"/>.
    /// </exception>
    internal DbParameters AddText(string name, string value, int size)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
        EnsureFits(value, size);
        return Append(name, value, DbType.String, size);
    }

    /// <summary>
    /// Builds the Dapper parameter object for one <c>CommandDefinition</c>: every entry as an input
    /// parameter with its type and size, and SQL NULL as <see cref="DBNull.Value"/>.
    /// </summary>
    /// <remarks>Only <c>SqlCommandRunner</c> calls this, when it builds a command.</remarks>
    /// <returns>A new <see cref="DynamicParameters"/> holding every entry.</returns>
    internal DynamicParameters ToDynamicParameters()
    {
        var parameters = new DynamicParameters();
        foreach (var entry in _entries)
        {
            parameters.Add(entry.Name, entry.Value ?? DBNull.Value, entry.DbType, ParameterDirection.Input, entry.Size);
        }

        return parameters;
    }

    private DbParameters Append(string name, object? value, DbType dbType, int? size)
    {
        EnsureValidName(name);
        if (!_names.Add(name))
        {
            throw new InvalidOperationException("A parameter name is used twice in one command.");
        }

        _entries.Add(new DbParameterEntry(name, value, dbType, size));
        return this;
    }

    // Names follow ^[A-Za-z_][A-Za-z0-9_]*$ with ASCII letters only, so a name can neither carry its own
    // '@' nor contain anything that would end the parameter reference in the statement text.
    private static void EnsureValidName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);

        var valid = name.Length > 0 && (char.IsAsciiLetter(name[0]) || name[0] == '_');
        for (var i = 1; valid && i < name.Length; i++)
        {
            valid = char.IsAsciiLetterOrDigit(name[i]) || name[i] == '_';
        }

        if (!valid)
        {
            throw new ArgumentException(
                "A parameter name must start with a letter or '_' and hold only letters, digits and '_'.",
                nameof(name));
        }
    }

    private static void EnsureAnsiTextFits(string value, int codePage, int? size)
    {
        var encoding = StrictWriteEncodings.GetOrAdd(codePage, CreateStrictEncoding);
        int byteCount;
        try
        {
            // Check representability and byte length without allocating an encoded copy.
            byteCount = encoding.GetByteCount(value);
        }
        catch (EncoderFallbackException)
        {
            // The fallback exception can quote a character from the value; do not retain it.
            throw new InvalidOperationException($"A text value cannot be represented in code page {codePage}.");
        }

        // SQL Server drops excess trailing U+0020 spaces without an error if the rest fits.
        if (size is > 0 && byteCount > size.Value && encoding.GetByteCount(value.AsSpan().TrimEnd(' ')) <= size.Value)
        {
            throw new InvalidOperationException(
                $"SQL Server would drop trailing spaces without an error beyond {size.Value} bytes in code page {codePage}.");
        }
    }

    private static Encoding CreateStrictEncoding(int codePage)
    {
        // Code page 0 asks .NET for a default encoding rather than the column's actual encoding.
        if (codePage <= 0)
        {
            throw new InvalidOperationException($"The encoding for code page {codePage} is unavailable.");
        }

        try
        {
            return CodePagesEncodingProvider.Instance.GetEncoding(
                       codePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)
                   ?? Encoding.GetEncoding(codePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            throw new InvalidOperationException($"The encoding for code page {codePage} is unavailable.");
        }
    }

    // SqlClient silently cuts a string longer than its parameter's size; refusing it here turns a would-be
    // truncated write into an error. The message gives the size, never the value.
    private static void EnsureFits(string value, int size)
    {
        if (value.Length > size)
        {
            throw new InvalidOperationException(
                $"A text value is longer than its parameter size of {size} characters.");
        }
    }
}
