using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Data.SqlClient;
using Xunit;

namespace EpiInfo.Api.Tests.Infrastructure;

/// <summary>One seeded base-table row: its key and its stored status (1 active, 0 soft-deleted).</summary>
public sealed record SeededRow(string GlobalRecordId, int RecStatus);

/// <summary>
/// The seeded records of <c>CaseReport</c> and <c>FoodHistory</c>, read at run time from the base-table statements
/// of <c>testdata/sql/06_sample_records.sql</c> and <c>testdata/sql/07_synthetic_records.sql</c>.
/// </summary>
/// <remarks>
/// <para>
/// Membership comes from the seed keys, never from the current table contents: earlier tests leave their own
/// <c>it-</c>, <c>e2e-</c> and <c>perf-</c> records behind, and the seeded set stays exact whatever the test order.
/// Each script must contribute rows for both forms. Tests never write seeded rows, so the set stays valid across
/// reruns without a reset.
/// </para>
/// <para>
/// On the shipped seed the parse yields 1,159 + 250 CaseReport rows (17 soft-deleted, all synthetic) and
/// 359 + 250 FoodHistory rows (12 soft-deleted, all synthetic). Current table totals also count other tests' rows,
/// so no test compares them with these numbers.
/// </para>
/// </remarks>
public static class SeededRows
{
    /// <summary>The two seeded forms, in the canonical casing of <c>metaViews.Name</c>.</summary>
    public static readonly IReadOnlyList<string> Forms = ["CaseReport", "FoodHistory"];

    private const string SampleSourceName = "06_sample_records.sql";
    private const string SyntheticSourceName = "07_synthetic_records.sql";

    // The seed scripts never change during a run, so they are parsed once and the result, or its failure, is shared
    // by every test thread.
    private static readonly Lazy<IReadOnlyDictionary<string, IReadOnlyList<SeededRow>>> rows =
        new(Load, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>
    /// Every seeded row of <paramref name="form"/>, the sample rows then the synthetic rows, each in script order.
    /// </summary>
    /// <param name="form"><c>CaseReport</c> or <c>FoodHistory</c>, matched ignoring case.</param>
    /// <exception cref="ArgumentException"><paramref name="form"/> is not one of <see cref="Forms"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// A seed script is malformed or holds no rows for a seeded form, or an id repeats across the seed rows.
    /// </exception>
    public static IReadOnlyList<SeededRow> For(string form) => rows.Value[ResolveForm(form)];

    /// <summary>The seeded rows of <paramref name="form"/> with <c>RecStatus</c> 0, in the order of <see cref="For"/>.</summary>
    /// <param name="form"><c>CaseReport</c> or <c>FoodHistory</c>, matched ignoring case.</param>
    /// <exception cref="ArgumentException"><paramref name="form"/> is not one of <see cref="Forms"/>.</exception>
    public static IReadOnlyList<SeededRow> Deleted(string form) => WithStatus(form, 0);

    /// <summary>The seeded rows of <paramref name="form"/> with <c>RecStatus</c> 1, in the order of <see cref="For"/>.</summary>
    /// <param name="form"><c>CaseReport</c> or <c>FoodHistory</c>, matched ignoring case.</param>
    /// <exception cref="ArgumentException"><paramref name="form"/> is not one of <see cref="Forms"/>.</exception>
    public static IReadOnlyList<SeededRow> Active(string form) => WithStatus(form, 1);

    /// <summary>
    /// Fails the calling test on the first seeded id of <paramref name="form"/> that the base table does not hold,
    /// so a test that needs the seeded set proves complete membership rather than a nonempty subset.
    /// </summary>
    /// <param name="connection">A connection to the test database; Dapper opens it when it is closed.</param>
    /// <param name="form"><c>CaseReport</c> or <c>FoodHistory</c>, matched ignoring case.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <exception cref="ArgumentException"><paramref name="form"/> is not one of <see cref="Forms"/>.</exception>
    public static async Task AssertAllPresentAsync(SqlConnection connection, string form, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);

        // The table name is the whitelisted constant, never the caller's text, so nothing the caller passes reaches
        // the statement.
        var table = ResolveForm(form);
        var expected = For(table);

        var command = new CommandDefinition($"SELECT [GlobalRecordId] FROM [dbo].[{table}]", cancellationToken: ct);
        var storedIds = await TestDatabase.GuardAsync(connection, "read the seeded ids",
            () => connection.QueryAsync<string?>(command), ct);
        var stored = new HashSet<string>(storedIds.OfType<string>(), StringComparer.OrdinalIgnoreCase);

        foreach (var row in expected)
        {
            if (!stored.Contains(row.GlobalRecordId))
            {
                Assert.Fail($"Seeded {table} record {row.GlobalRecordId} is missing from the database; reload with testdata/init.sh");
            }
        }
    }

    /// <summary>
    /// Reads every active base-table INSERT of <paramref name="form"/> in <paramref name="sqlText"/> and returns its
    /// rows in file order. The exact target name excludes page tables and <c>metaLinks</c>.
    /// </summary>
    /// <remarks>
    /// Each base-table INSERT must use the seed header with an explicit column list and VALUES. The column list decides
    /// where <c>GlobalRecordId</c> and <c>RecStatus</c> sit. A literal-aware scanner reads the original VALUES body up to
    /// the first <c>;</c> outside a string literal.
    /// </remarks>
    /// <param name="sqlText">The text of a seed script.</param>
    /// <param name="form">The exact base-table name.</param>
    /// <param name="sourceName">The script's file name, used in every error message.</param>
    /// <exception cref="InvalidOperationException">A base-table INSERT or a delimited SQL token is malformed.</exception>
    internal static IReadOnlyList<SeededRow> Parse(string sqlText, string form, string sourceName)
    {
        ArgumentNullException.ThrowIfNull(sqlText);
        ArgumentException.ThrowIfNullOrEmpty(form);
        ArgumentException.ThrowIfNullOrEmpty(sourceName);

        var (activeText, quotedIdentifiers) = MaskInactiveSql(sqlText, sourceName);
        var table = Regex.Escape(form);
        const RegexOptions options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        var statements = new Regex(@"(?<![\w@#$])(?:INSERT|MERGE)(?![\w@#$])", options);
        var header = new Regex(@"\GINSERT\s+INTO\s+\[dbo\]\.\[" + table + @"\]\s*\(([^)]*)\)\s*VALUES\b", options);

        var result = new List<SeededRow>();
        var position = 0;

        for (var statement = statements.Match(activeText, position); statement.Success; statement = statements.Match(activeText, position))
        {
            var statementOffset = statement.Index;
            position = statementOffset + statement.Length;
            if (quotedIdentifiers[statementOffset] || !TargetsBaseTable(activeText, quotedIdentifiers, position, form))
            {
                continue;
            }

            if (statement.ValueSpan.Equals("MERGE", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"{sourceName}: {form} MERGE at offset {statementOffset} ({LineOf(sqlText, statementOffset)}) " +
                    $"is not supported; seed rows must use INSERT INTO [dbo].[{form}] (<columns>) VALUES");
            }

            var match = header.Match(activeText, statementOffset);
            if (!match.Success)
            {
                throw new InvalidOperationException(
                    $"{sourceName}: {form} insert at offset {statementOffset} ({LineOf(sqlText, statementOffset)}) " +
                    $"is not INSERT INTO [dbo].[{form}] (<columns>) VALUES");
            }

            var columns = match.Groups[1].Value
                .Split(',')
                .Select(column => column.Trim().TrimStart('[').TrimEnd(']').Trim())
                .ToArray();

            var idIndex = Array.FindIndex(columns, c => string.Equals(c, "GlobalRecordId", StringComparison.OrdinalIgnoreCase));
            var statusIndex = Array.FindIndex(columns, c => string.Equals(c, "RecStatus", StringComparison.OrdinalIgnoreCase));
            if (idIndex < 0 || statusIndex < 0)
            {
                throw new InvalidOperationException(
                    $"{sourceName}: column list without GlobalRecordId/RecStatus at offset {match.Index} ({LineOf(sqlText, match.Index)})");
            }

            var scanner = new ValuesScanner(sqlText, match.Index + match.Length, sourceName);
            foreach (var (tuple, offset) in scanner.ReadTuples())
            {
                if (tuple.Count != columns.Length)
                {
                    throw new InvalidOperationException(
                        $"{sourceName}: {form} tuple {result.Count + 1} at offset {offset} ({LineOf(sqlText, offset)}) " +
                        $"has {tuple.Count} values; its column list has {columns.Length}");
                }

                result.Add(ToRow(tuple[idIndex], tuple[statusIndex], sourceName, form, result.Count + 1, offset, sqlText));
            }

            // Resume active header discovery after the original VALUES scanner's statement terminator.
            position = scanner.Position;
        }

        return result.AsReadOnly();
    }

    private static bool TargetsBaseTable(string text, bool[] quotedIdentifiers, int position, string form)
    {
        if (TryReadKeyword("TOP"))
        {
            if (!TryRead('('))
            {
                return false;
            }

            for (var depth = 1; depth > 0; position++)
            {
                if (position == text.Length)
                {
                    return false;
                }

                if (!quotedIdentifiers[position])
                {
                    depth += text[position] switch { '(' => 1, ')' => -1, _ => 0 };
                }
            }

            TryReadKeyword("PERCENT");
        }

        TryReadKeyword("INTO");
        var table = ReadIdentifier();
        string? schema = null;
        while (TryRead('.'))
        {
            schema = table;
            table = ReadIdentifier();
        }

        return string.Equals(table, form, StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrEmpty(schema) || string.Equals(schema, "dbo", StringComparison.OrdinalIgnoreCase));

        string? ReadIdentifier()
        {
            SkipWhitespace();
            if (position == text.Length)
            {
                return null;
            }

            var first = text[position];
            if (first is '[' or '"')
            {
                var delimiter = first == '[' ? ']' : '"';
                var start = ++position;
                while (position < text.Length)
                {
                    if (text[position++] != delimiter)
                    {
                        continue;
                    }

                    if (position == text.Length || text[position] != delimiter)
                    {
                        var quote = delimiter.ToString();
                        return text[start..(position - 1)].Replace(quote + quote, quote, StringComparison.Ordinal);
                    }

                    position++;
                }

                return null;
            }

            if (!IsIdentifierStart(first))
            {
                return null;
            }

            var nameStart = position++;
            while (position < text.Length && IsIdentifierPart(text[position]))
            {
                position++;
            }

            return text[nameStart..position];
        }

        bool TryReadKeyword(string keyword)
        {
            SkipWhitespace();
            if (!text.AsSpan(position).StartsWith(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var end = position + keyword.Length;
            if (end < text.Length && IsIdentifierPart(text[end]))
            {
                return false;
            }

            position = end;
            return true;
        }

        bool TryRead(char token)
        {
            SkipWhitespace();
            if (position == text.Length || text[position] != token)
            {
                return false;
            }

            position++;
            return true;
        }

        void SkipWhitespace()
        {
            while (position < text.Length && char.IsWhiteSpace(text[position]))
            {
                position++;
            }
        }

        static bool IsIdentifierStart(char c) => char.IsLetter(c) || c is '_' or '@' or '#';
        static bool IsIdentifierPart(char c) => IsIdentifierStart(c) || char.IsDigit(c) || c == '$';
    }

    private static (string Text, bool[] QuotedIdentifiers) MaskInactiveSql(string sqlText, string sourceName)
    {
        var text = sqlText.ToCharArray();
        var quotedIdentifiers = new bool[text.Length];

        for (var position = 0; position < text.Length;)
        {
            var start = position;
            var c = sqlText[position];
            var next = position + 1 < text.Length ? sqlText[position + 1] : '\0';

            if (c == '-' && next == '-')
            {
                position += 2;
                while (position < text.Length && sqlText[position] is not ('\r' or '\n'))
                {
                    position++;
                }

                Blank(start, position);
            }
            else if (c == '/' && next == '*')
            {
                position += 2;
                var depth = 1;
                while (depth > 0 && position + 1 < text.Length)
                {
                    switch (sqlText[position], sqlText[position + 1])
                    {
                        case ('/', '*'):
                            depth++;
                            position += 2;
                            break;
                        case ('*', '/'):
                            depth--;
                            position += 2;
                            break;
                        default:
                            position++;
                            break;
                    }
                }

                if (depth != 0)
                {
                    throw Unterminated("block comment", start);
                }

                Blank(start, position);
            }
            else if ((c is 'N' or 'n') && next == '\'')
            {
                text[position++] = ' ';
            }
            else if (c is '\'' or '[' or '"')
            {
                position = EndOfQuotedToken(start, c == '[' ? ']' : c);
                if (c == '\'')
                {
                    // Retain the quote boundaries so the literal cannot join two pieces of a header.
                    Blank(start + 1, position - 1);
                }
                else
                {
                    // Retain identifiers for header matching, but never start an INSERT match inside one.
                    quotedIdentifiers.AsSpan(start, position - start).Fill(true);
                }
            }
            else
            {
                position++;
            }
        }

        return (new string(text), quotedIdentifiers);

        void Blank(int start, int end)
        {
            for (var i = start; i < end; i++)
            {
                if (sqlText[i] is not ('\r' or '\n'))
                {
                    text[i] = ' ';
                }
            }
        }

        int EndOfQuotedToken(int start, char delimiter)
        {
            for (var i = start + 1; i < text.Length; i++)
            {
                if (sqlText[i] == delimiter)
                {
                    if (i + 1 == text.Length || sqlText[i + 1] != delimiter)
                    {
                        return i + 1;
                    }

                    i++;
                }
            }

            throw Unterminated(delimiter == '\'' ? "string literal" : "delimited identifier", start);
        }

        InvalidOperationException Unterminated(string token, int offset) =>
            new($"{sourceName}: unterminated {token} at offset {offset} ({LineOf(sqlText, offset)})");
    }

    private static SeededRow ToRow(
        SqlValue id, SqlValue status, string sourceName, string form, int tupleNumber, int offset, string sqlText)
    {
        if (id.Kind != SqlValueKind.String || string.IsNullOrWhiteSpace(id.Text))
        {
            throw new InvalidOperationException(
                $"{sourceName}: {form} tuple {tupleNumber} at offset {offset} ({LineOf(sqlText, offset)}) " +
                "has no GlobalRecordId string");
        }

        if (status.Kind != SqlValueKind.Number ||
            !int.TryParse(status.Text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var recStatus))
        {
            throw new InvalidOperationException(
                $"{sourceName}: {form} tuple {tupleNumber} at offset {offset} ({LineOf(sqlText, offset)}) " +
                "has no integer RecStatus");
        }

        return new SeededRow(id.Text, recStatus);
    }

    private static IReadOnlyDictionary<string, IReadOnlyList<SeededRow>> Load() =>
        Load(File.ReadAllText(RepositoryPaths.SampleRecordsSql), File.ReadAllText(RepositoryPaths.SyntheticRecordsSql));

    private static IReadOnlyDictionary<string, IReadOnlyList<SeededRow>> Load(string sample, string synthetic)
    {
        var result = new Dictionary<string, IReadOnlyList<SeededRow>>(StringComparer.OrdinalIgnoreCase);
        foreach (var form in Forms)
        {
            var formRows = ParseRequired(sample, form, SampleSourceName)
                .Concat(ParseRequired(synthetic, form, SyntheticSourceName))
                .ToList();

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in formRows)
            {
                if (!seen.Add(row.GlobalRecordId))
                {
                    throw new InvalidOperationException(
                        $"Seeded {form} record {row.GlobalRecordId} occurs more than once in the seed scripts");
                }

                // Active and Deleted together must cover every row, which holds only for the two stored statuses.
                if (row.RecStatus is not (0 or 1))
                {
                    throw new InvalidOperationException(
                        $"Seeded {form} record {row.GlobalRecordId} has RecStatus {row.RecStatus}; expected 0 or 1");
                }
            }

            result.Add(form, formRows.AsReadOnly());
        }

        return result;
    }

    private static IReadOnlyList<SeededRow> ParseRequired(string sqlText, string form, string sourceName)
    {
        var sourceRows = Parse(sqlText, form, sourceName);
        if (sourceRows.Count == 0)
        {
            throw new InvalidOperationException($"{sourceName} holds no {form} rows");
        }

        return sourceRows;
    }

    private static IReadOnlyList<SeededRow> WithStatus(string form, int recStatus) =>
        For(form).Where(row => row.RecStatus == recStatus).ToList().AsReadOnly();

    private static string ResolveForm(string form)
    {
        ArgumentNullException.ThrowIfNull(form);

        foreach (var known in Forms)
        {
            if (string.Equals(known, form, StringComparison.OrdinalIgnoreCase))
            {
                return known;
            }
        }

        throw new ArgumentException(
            $"'{form}' is not a seeded form; expected {string.Join(" or ", Forms)}.", nameof(form));
    }

    private static string LineOf(string text, int offset)
    {
        var line = 1;
        for (var i = 0; i < offset && i < text.Length; i++)
        {
            if (text[i] == '\n' || (text[i] == '\r' && (i + 1 == text.Length || text[i + 1] != '\n')))
            {
                line++;
            }
        }

        return $"line {line}";
    }

    private enum SqlValueKind
    {
        Null,
        String,
        Number,
    }

    /// <summary>One value of a VALUES tuple: a string literal's content, a number's text, or NULL.</summary>
    private readonly record struct SqlValue(SqlValueKind Kind, string? Text);

    /// <summary>
    /// Reads the tuples of one VALUES body, from just after the <c>VALUES</c> keyword to the first <c>;</c> outside a
    /// string literal, and leaves <see cref="Position"/> just after that terminator.
    /// </summary>
    private sealed class ValuesScanner(string text, int start, string sourceName)
    {
        private enum State
        {
            BeforeTuple,
            AfterTuple,
            BeforeValue,
            AfterValue,
        }

        /// <summary>The offset just after the last character read.</summary>
        public int Position { get; private set; } = start;

        /// <summary>Each tuple with the offset of its opening parenthesis, in body order.</summary>
        public IEnumerable<(IReadOnlyList<SqlValue> Values, int Offset)> ReadTuples()
        {
            var state = State.BeforeTuple;
            List<SqlValue> current = [];
            var tupleOffset = Position;

            while (true)
            {
                if (Position >= text.Length)
                {
                    throw Unexpected("end of text before the terminating ';'");
                }

                var c = text[Position];
                if (char.IsWhiteSpace(c))
                {
                    Position++;
                    continue;
                }

                switch (state)
                {
                    case State.BeforeTuple when c == '(':
                        tupleOffset = Position;
                        current = [];
                        state = State.BeforeValue;
                        Position++;
                        break;

                    case State.AfterTuple when c == ',':
                        state = State.BeforeTuple;
                        Position++;
                        break;

                    case State.AfterTuple when c == ';':
                        Position++;
                        yield break;

                    case State.BeforeValue:
                        current.Add(ReadValue());
                        state = State.AfterValue;
                        break;

                    case State.AfterValue when c == ',':
                        state = State.BeforeValue;
                        Position++;
                        break;

                    case State.AfterValue when c == ')':
                        state = State.AfterTuple;
                        Position++;
                        yield return (current.AsReadOnly(), tupleOffset);
                        break;

                    default:
                        throw Unexpected($"'{c}'");
                }
            }
        }

        private SqlValue ReadValue()
        {
            var c = text[Position];

            if ((c == 'N' || c == 'n') && Position + 1 < text.Length && text[Position + 1] == '\'')
            {
                // The N prefix marks a Unicode literal; it is not part of the value.
                Position++;
                return ReadString();
            }

            if (c == '\'')
            {
                return ReadString();
            }

            if (string.Compare(text, Position, "NULL", 0, 4, StringComparison.OrdinalIgnoreCase) == 0 &&
                (Position + 4 >= text.Length || !IsWordCharacter(text[Position + 4])))
            {
                Position += 4;
                return new SqlValue(SqlValueKind.Null, null);
            }

            if (c is '+' or '-' or '.' || char.IsAsciiDigit(c))
            {
                return ReadNumber();
            }

            throw Unexpected($"'{c}'");
        }

        private SqlValue ReadString()
        {
            var literalStart = Position;
            var value = new StringBuilder();
            Position++;

            while (Position < text.Length)
            {
                var c = text[Position];
                if (c == '\'')
                {
                    // A doubled quote inside a literal stands for one quote.
                    if (Position + 1 < text.Length && text[Position + 1] == '\'')
                    {
                        value.Append('\'');
                        Position += 2;
                        continue;
                    }

                    Position++;
                    return new SqlValue(SqlValueKind.String, value.ToString());
                }

                value.Append(c);
                Position++;
            }

            Position = literalStart;
            throw Unexpected("an unterminated string literal");
        }

        private SqlValue ReadNumber()
        {
            var numberStart = Position;
            if (text[Position] is '+' or '-')
            {
                Position++;
            }

            var digits = 0;
            while (Position < text.Length && (char.IsAsciiDigit(text[Position]) || text[Position] == '.'))
            {
                if (text[Position] != '.')
                {
                    digits++;
                }

                Position++;
            }

            if (digits == 0)
            {
                Position = numberStart;
                throw Unexpected("a number without digits");
            }

            return new SqlValue(SqlValueKind.Number, text[numberStart..Position]);
        }

        private static bool IsWordCharacter(char c) => char.IsLetterOrDigit(c) || c == '_';

        private InvalidOperationException Unexpected(string what) =>
            new($"{sourceName}: unexpected {what} in a VALUES list at offset {Position} ({LineOf(text, Position)})");
    }
}
