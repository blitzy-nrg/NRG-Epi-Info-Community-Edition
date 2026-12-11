using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using EpiInfo.Domain.Contracts;
using EpiInfo.Domain.Validation;
using EpiInfo.Domain.Values;

namespace EpiInfo.Domain.Search;

// The one parser of search-criterion values and the one builder of the records list's contains pattern. The API's
// criteria validator rejects what does not parse here, and the store re-parses the same raw strings it receives,
// so the two sides can never read a criterion differently. Nothing here writes SQL: a criterion becomes an
// operator and a typed operand, and EpiInfo.Data renders the predicate and binds the operand as a parameter.
//
// Every member is static and pure and every type is immutable, so both classes are safe to share across requests
// and threads. No message or exception text here quotes a submitted value, because values never reach a log or a
// problem body.

/// <summary>The predicate a parsed search criterion applies to its field's column.</summary>
/// <remarks>
/// EpiInfo.Data renders each member as the SQL shown. The member names and their order are part of the contract
/// between the parser and the store.
/// </remarks>
public enum SearchOperator
{
    /// <summary><c>col IS NULL</c>: the criterion value was empty.</summary>
    IsNull,

    /// <summary><c>col = @p</c>.</summary>
    Equal,

    /// <summary><c>col &lt;&gt; @p</c>.</summary>
    NotEqual,

    /// <summary><c>col &lt; @p</c>.</summary>
    Less,

    /// <summary><c>col &lt;= @p</c>.</summary>
    LessOrEqual,

    /// <summary><c>col &gt; @p</c>.</summary>
    Greater,

    /// <summary><c>col &gt;= @p</c>.</summary>
    GreaterOrEqual,

    /// <summary>
    /// <c>col LIKE @p</c> with no <c>ESCAPE</c> clause. In the operand, <c>%</c>, <c>_</c> and <c>[</c>
    /// keep their SQL Server pattern meaning. A <c>?</c> in the input selects the <c>LIKE</c> branch
    /// but matches only itself, as in legacy <c>CollectedDataProvider.GetSearchRecords</c>.
    /// </summary>
    Like,

    /// <summary>
    /// <c>SUBSTRING(col, 1, 255) = SUBSTRING(@p, 1, 255)</c>: equality on the first 255 characters of a
    /// multiline (<c>ntext</c>) column, which cannot be compared with <c>=</c> directly.
    /// </summary>
    Prefix255Equal,
}

/// <summary>One search criterion as the store applies it: an operator and its typed operand.</summary>
/// <remarks>
/// The operand's CLR type decides its parameter binding in EpiInfo.Data:
/// <list type="table">
/// <listheader><term>Field type</term><description>Operand</description></listheader>
/// <item><term>Any, with <see cref="SearchOperator.IsNull"/></term><description>null; no parameter is
/// bound.</description></item>
/// <item><term>Text, legal values, multiline</term><description><see cref="string"/>, bound as
/// <c>DbType.String</c> with size -1, so a long operand is never truncated.</description></item>
/// <item><term>Number</term><description>A finite <see cref="double"/>, bound as
/// <c>DbType.Double</c>.</description></item>
/// <item><term>Option</term><description>A <see cref="short"/> in the <c>smallint</c> range, bound as
/// <c>DbType.Int16</c>.</description></item>
/// <item><term>Date</term><description>A <see cref="DateTime"/> at 00:00:00 with kind
/// <see cref="DateTimeKind.Unspecified"/>, bound as <c>DbType.DateTime2</c>, so a date before 1753 still
/// compares.</description></item>
/// <item><term>Checkbox</term><description>A <see cref="bool"/>, bound as
/// <c>DbType.Boolean</c>.</description></item>
/// </list>
/// </remarks>
/// <param name="Operator">The predicate to apply.</param>
/// <param name="Operand">The typed operand; null exactly when <paramref name="Operator"/> is
/// <see cref="SearchOperator.IsNull"/>.</param>
public sealed record ParsedCriterion(SearchOperator Operator, object? Operand);

/// <summary>The outcome of parsing one criterion value: a <see cref="ParsedCriterion"/> or a failure message.</summary>
/// <remarks>
/// Exactly one of <see cref="Criterion"/> and <see cref="Error"/> is set. The properties have no setter, so a
/// <c>with</c> expression cannot produce a value holding both or neither.
/// </remarks>
public sealed record CriterionParse
{
    private CriterionParse(ParsedCriterion? criterion, string? error)
    {
        Criterion = criterion;
        Error = error;
    }

    /// <summary>The parsed criterion; null when parsing failed.</summary>
    public ParsedCriterion? Criterion { get; }

    /// <summary>
    /// The <c>invalid_criteria</c> message of a failed parse, one of the criteria texts of
    /// <see cref="ValidationMessages"/>; null on success. It never contains the submitted value.
    /// </summary>
    public string? Error { get; }

    /// <summary>
    /// True when the value parsed, so <see cref="Criterion"/> is set; false when <see cref="Error"/> is set.
    /// </summary>
    [MemberNotNullWhen(true, nameof(Criterion))]
    [MemberNotNullWhen(false, nameof(Error))]
    public bool IsSuccess
    {
        get
        {
            if (Criterion is not null)
            {
                return true;
            }

            // The factories set exactly one member, so this never throws; it proves Error to the nullable analysis.
            if (Error is null)
            {
                throw new InvalidOperationException("A criterion parse carries neither a criterion nor an error.");
            }

            return false;
        }
    }

    /// <summary>Creates a successful outcome.</summary>
    /// <param name="criterion">The parsed criterion.</param>
    /// <returns>An outcome whose <see cref="Criterion"/> is <paramref name="criterion"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="criterion"/> is null.</exception>
    public static CriterionParse Success(ParsedCriterion criterion)
    {
        ArgumentNullException.ThrowIfNull(criterion);
        return new CriterionParse(criterion, null);
    }

    /// <summary>Creates a failed outcome.</summary>
    /// <param name="message">The failure message, which must not quote the submitted value.</param>
    /// <returns>An outcome whose <see cref="Error"/> is <paramref name="message"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="message"/> is null.</exception>
    public static CriterionParse Failure(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return new CriterionParse(null, message);
    }
}

/// <summary>
/// Parses the raw <c>value</c> string of a search criterion for its field's type, the one rule both the API's
/// criteria validator and the store apply.
/// </summary>
/// <remarks>
/// <para>
/// The whole value is trimmed before classification, as in legacy <c>FindRecordDialog.SetFieldData</c>.
/// Null and a value that is empty after trimming are empty criteria. The operand is not trimmed again after
/// splitting off an operator; the number and option styles still admit surrounding whitespace. Every parse uses
/// the invariant culture, whatever the current culture.
/// </para>
/// <para>
/// The per-type behaviour follows legacy <c>FindRecordDialog</c> (its operator split in
/// <c>ParseComparisonType</c> and <c>ParseFieldValue</c>) and <c>CollectedDataProvider.GetSearchRecords</c>, with
/// these differences: text and phone fields take no comparison operator; a multiline value is always a
/// 255-character prefix equality; wildcard values become a bound operand, never a literal; and one criterion holds
/// one operand, because legacy's split of a value on <c>" or "</c> into an OR group is not carried, so
/// <c>"1 or 2"</c> fails on a number field and is a single equality operand on a text field.
/// </para>
/// </remarks>
public static class SearchCriterionParser
{
    private static readonly CriterionParse IsNullCriterion =
        CriterionParse.Success(new ParsedCriterion(SearchOperator.IsNull, null));

    /// <summary>Parses one criterion value for a field of the given type.</summary>
    /// <remarks>
    /// <list type="table">
    /// <listheader><term>Field type</term><description>Outcome</description></listheader>
    /// <item><term><see cref="FieldType.Text"/>, <see cref="FieldType.LegalValues"/></term><description>Empty:
    /// <see cref="SearchOperator.IsNull"/>. A value containing <c>%</c>, <c>*</c> or <c>?</c>:
    /// <see cref="SearchOperator.Like"/>, with <c>*</c> replaced by <c>%</c>, <c>'</c> removed and <c>?</c> kept.
    /// A pattern exceeding <see cref="LikePatterns.MaxPatternLength"/> fails with
    /// <see cref="ValidationMessages.CriteriaTooLong"/>; otherwise a pattern holding U+0000 fails with
    /// <see cref="ValidationMessages.CriteriaUnsupportedCharacter"/>. Any other value:
    /// <see cref="SearchOperator.Equal"/> with the trimmed value, so <c>&gt;=555</c> on a phone field is the text
    /// <c>&gt;=555</c>.</description></item>
    /// <item><term><see cref="FieldType.Multiline"/></term><description>Empty: <see cref="SearchOperator.IsNull"/>.
    /// Otherwise <see cref="SearchOperator.Prefix255Equal"/> with the trimmed value.</description></item>
    /// <item><term><see cref="FieldType.Number"/></term><description>An optional leading <c>&lt;=</c>,
    /// <c>&gt;=</c>, <c>&lt;&gt;</c>, <c>&gt;</c> or <c>&lt;</c> (otherwise <see cref="SearchOperator.Equal"/>),
    /// then a finite number; empty or unparsable: <see cref="ValidationMessages.CriteriaNumber"/>.</description></item>
    /// <item><term><see cref="FieldType.Option"/></term><description>The same operators, then an integer from
    /// -32768 to 32767; empty or unparsable: <see cref="ValidationMessages.CriteriaWholeNumber"/>.</description></item>
    /// <item><term><see cref="FieldType.Date"/></term><description>Empty: <see cref="SearchOperator.IsNull"/>. The
    /// same operators, then exactly <c>YYYY-MM-DD</c>, a real date from 0001-01-01; unparsable:
    /// <see cref="ValidationMessages.CriteriaDate"/>.</description></item>
    /// <item><term><see cref="FieldType.Checkbox"/></term><description><c>true</c> or <c>false</c> ignoring case:
    /// <see cref="SearchOperator.Equal"/> with that boolean; anything else, empty included:
    /// <see cref="ValidationMessages.CriteriaBoolean"/>.</description></item>
    /// </list>
    /// A bare <c>=</c> prefix is not an operator, so <c>"=5"</c> fails on a number field, and an operator with
    /// nothing after it fails with its type's message.
    /// </remarks>
    /// <param name="type">The field's type.</param>
    /// <param name="value">
    /// The raw criterion value, with any operator prefix included; surrounding whitespace is removed before parsing.
    /// </param>
    /// <returns>The parsed criterion, or the failure message to report under the field's stored name.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="type"/> is <see cref="FieldType.Label"/>, <see cref="FieldType.Group"/> or
    /// <see cref="FieldType.Unsupported"/>, which have no column to search; the validator reports those fields
    /// as <c>unsupported_field</c> before parsing.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="type"/> is not a defined field type.</exception>
    public static CriterionParse Parse(FieldType type, string? value)
    {
        value = value?.Trim();
        return type switch
        {
            FieldType.Text or FieldType.LegalValues =>
                string.IsNullOrEmpty(value) ? IsNullCriterion : ParseText(value),

            // A multiline value is a prefix equality even when it holds wildcards; legacy tested wildcards first.
            FieldType.Multiline =>
                string.IsNullOrEmpty(value) ? IsNullCriterion : Success(SearchOperator.Prefix255Equal, value),

            FieldType.Number => string.IsNullOrEmpty(value)
                ? CriterionParse.Failure(ValidationMessages.CriteriaNumber)
                : ParseNumber(value),

            FieldType.Option => string.IsNullOrEmpty(value)
                ? CriterionParse.Failure(ValidationMessages.CriteriaWholeNumber)
                : ParseOption(value),

            FieldType.Date =>
                string.IsNullOrEmpty(value) ? IsNullCriterion : ParseDate(value),

            FieldType.Checkbox => string.IsNullOrEmpty(value)
                ? CriterionParse.Failure(ValidationMessages.CriteriaBoolean)
                : ParseCheckbox(value),

            FieldType.Label or FieldType.Group or FieldType.Unsupported =>
                throw new ArgumentException("Fields of this type cannot be searched.", nameof(type)),

            _ => throw new ArgumentOutOfRangeException(nameof(type), "The field type is not defined."),
        };
    }

    /// <summary>
    /// Parses a criterion value that the API has already validated, for the store that builds the predicate.
    /// </summary>
    /// <param name="type">The field's type.</param>
    /// <param name="value">The criterion value as the request carried it.</param>
    /// <returns>The parsed criterion.</returns>
    /// <exception cref="InvalidOperationException">
    /// The value does not parse, which means the caller skipped validation: a programming error the API reports as
    /// 500. The message names neither the value nor the field.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="type"/> is a label, group or unsupported type, as for <see cref="Parse"/>.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="type"/> is not a defined field type.</exception>
    public static ParsedCriterion ParseValidated(FieldType type, string? value)
    {
        var parse = Parse(type, value);
        return parse.IsSuccess
            ? parse.Criterion
            : throw new InvalidOperationException("A search criterion that passed validation could not be parsed.");
    }

    private static CriterionParse ParseText(string value)
    {
        // Only these three characters make a wildcard search, as in legacy GetSearchRecords; a value holding only
        // _ or [ is an exact equality.
        if (value.AsSpan().IndexOfAny('%', '*', '?') < 0)
        {
            return Success(SearchOperator.Equal, value);
        }

        var pattern = value.Replace('*', '%').Replace("'", string.Empty, StringComparison.Ordinal);
        if (pattern.Length > LikePatterns.MaxPatternLength)
        {
            return CriterionParse.Failure(ValidationMessages.CriteriaTooLong);
        }

        if (LikePatterns.HasUnsupportedCharacter(pattern))
        {
            return CriterionParse.Failure(ValidationMessages.CriteriaUnsupportedCharacter);
        }

        return Success(SearchOperator.Like, pattern);
    }

    private static CriterionParse ParseNumber(string value)
    {
        var (op, operand) = SplitOperator(value);

        // NumberStyles.Float admits no thousands separator; NaN, the infinities and overflow to infinity parse
        // but are not finite.
        return double.TryParse(operand, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            && double.IsFinite(number)
                ? Success(op, number)
                : CriterionParse.Failure(ValidationMessages.CriteriaNumber);
    }

    private static CriterionParse ParseOption(string value)
    {
        var (op, operand) = SplitOperator(value);

        // The option column is smallint, so an index outside the Int16 range, a fraction or an exponent fails.
        return short.TryParse(operand, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index)
            ? Success(op, index)
            : CriterionParse.Failure(ValidationMessages.CriteriaWholeNumber);
    }

    private static CriterionParse ParseDate(string value)
    {
        var (op, operand) = SplitOperator(value);

        // The codec's exact ISO parse applies no lower floor; the 1800-01-01 minimum of date fields guards
        // writes only, so a search operand before 1753 is accepted and bound as datetime2.
        return FieldValueCodec.TryParseIsoDate(operand, out var date)
            ? Success(op, date)
            : CriterionParse.Failure(ValidationMessages.CriteriaDate);
    }

    private static CriterionParse ParseCheckbox(string value)
    {
        if (string.Equals(value, "true", StringComparison.OrdinalIgnoreCase))
        {
            return Success(SearchOperator.Equal, true);
        }

        return string.Equals(value, "false", StringComparison.OrdinalIgnoreCase)
            ? Success(SearchOperator.Equal, false)
            : CriterionParse.Failure(ValidationMessages.CriteriaBoolean);
    }

    // The two-character operators are tested before > and <, in legacy ParseComparisonType's order, so that
    // "<=5" is never read as "<" with the operand "=5". The remainder is not trimmed again.
    private static (SearchOperator Operator, string Operand) SplitOperator(string value)
    {
        if (value.StartsWith("<=", StringComparison.Ordinal))
        {
            return (SearchOperator.LessOrEqual, value[2..]);
        }

        if (value.StartsWith(">=", StringComparison.Ordinal))
        {
            return (SearchOperator.GreaterOrEqual, value[2..]);
        }

        if (value.StartsWith("<>", StringComparison.Ordinal))
        {
            return (SearchOperator.NotEqual, value[2..]);
        }

        if (value.StartsWith('>'))
        {
            return (SearchOperator.Greater, value[1..]);
        }

        if (value.StartsWith('<'))
        {
            return (SearchOperator.Less, value[1..]);
        }

        return (SearchOperator.Equal, value);
    }

    private static CriterionParse Success(SearchOperator op, object operand) =>
        CriterionParse.Success(new ParsedCriterion(op, operand));
}

/// <summary>
/// Builds the records list's <c>q</c> filter: a contains match, LIKE <c>'%' + q + '%'</c> with the LIKE
/// metacharacters of <c>q</c> escaped.
/// </summary>
/// <remarks>
/// The API's query-parameter reader and the store's record reader both use this class, so they agree on when
/// <c>q</c> filters and on its pattern.
/// </remarks>
public static class LikePatterns
{
    /// <summary>
    /// The longest LIKE pattern accepted, in UTF-16 code units: SQL Server limits a LIKE pattern to 8,000 bytes,
    /// which is 4,000 <c>nvarchar</c> code units.
    /// </summary>
    /// <remarks>
    /// A longer pattern is rejected, never shortened. <see cref="SearchCriterionParser"/> applies the same limit to
    /// a criterion's <see cref="SearchOperator.Like"/> operand.
    /// </remarks>
    public const int MaxPatternLength = 4000;

    /// <summary>Whether <paramref name="q"/> applies no filter: null, empty or whitespace only.</summary>
    /// <param name="q">The <c>q</c> query value.</param>
    /// <returns>True when the list is not filtered.</returns>
    public static bool IsBlank([NotNullWhen(false)] string? q) => string.IsNullOrWhiteSpace(q);

    /// <summary>Whether <paramref name="value"/> holds a character that cannot appear in a LIKE pattern.</summary>
    /// <remarks>
    /// SQL Server does not support U+0000 in a <c>LIKE</c> pattern under Windows collations.
    /// See <see href="https://learn.microsoft.com/en-us/sql/t-sql/language-elements/like-transact-sql">LIKE (Transact-SQL)</see>.
    /// </remarks>
    /// <param name="value">The text to use in a LIKE pattern.</param>
    /// <returns>True when <paramref name="value"/> contains U+0000.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is null.</exception>
    public static bool HasUnsupportedCharacter(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value.Contains('\0');
    }

    /// <summary>Builds the contains pattern for a non-blank <c>q</c>.</summary>
    /// <remarks>
    /// <para>
    /// Each <c>\</c>, <c>%</c>, <c>_</c> and <c>[</c> of <paramref name="q"/> is prefixed with <c>\</c> in one pass,
    /// which never escapes an escape twice, and the result is wrapped in <c>%</c>. The caller writes
    /// <c>LIKE @q ESCAPE '\'</c>, so every character of <paramref name="q"/> matches itself. No case folding is
    /// applied; case follows the column collation.
    /// </para>
    /// <para>
    /// The query-parameter reader maps false to 400 <c>bad_request</c> under the key <c>q</c>. The record reader
    /// binds the pattern as <c>DbType.String</c> with size -1, so it is never truncated.
    /// </para>
    /// <para>
    /// Only the length is checked here. Once it passes, both readers also reject a <paramref name="q"/> for which
    /// <see cref="HasUnsupportedCharacter"/> is true, so a too-long value is always reported as too long.
    /// </para>
    /// </remarks>
    /// <param name="q">The <c>q</c> query value, as received; it is not trimmed.</param>
    /// <param name="pattern">
    /// The finished pattern when it is at most <see cref="MaxPatternLength"/> code units long; null otherwise.
    /// </param>
    /// <returns>True when the pattern fits the LIKE limit.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="q"/> is null.</exception>
    public static bool TryBuildContains(string q, [NotNullWhen(true)] out string? pattern)
    {
        ArgumentNullException.ThrowIfNull(q);
        pattern = null;

        // Escaping only lengthens the text, so a q that cannot fit even unescaped is rejected without building.
        if (q.Length + 2 > MaxPatternLength)
        {
            return false;
        }

        var builder = new StringBuilder(q.Length + 2);
        builder.Append('%');
        foreach (var character in q)
        {
            if (character is '\\' or '%' or '_' or '[')
            {
                builder.Append('\\');
            }

            builder.Append(character);
        }

        builder.Append('%');
        if (builder.Length > MaxPatternLength)
        {
            return false;
        }

        pattern = builder.ToString();
        return true;
    }
}
