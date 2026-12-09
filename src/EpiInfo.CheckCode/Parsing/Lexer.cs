namespace EpiInfo.CheckCode.Parsing;

/// <summary>
/// The lexer of the check-code language. It follows the terminals of
/// <c>Epi.Core.EnterInterpreter/grammar/EpiInfo.Enter.Grammar.grm</c> (L5-51): keywords match ignoring case (L5),
/// identifiers take the plain and the bracketed form (L15-16, L30), strings have no escapes (L24), and <c>//</c> and
/// <c>/* */</c> are comments (L49-51). File paths, URLs, numbers, dates, times and character literals are recognised
/// so that the parser can report them when they are outside the subset.
/// </summary>
/// <remarks>
/// The lexer scans the text by index and holds no state between calls, so concurrent calls are safe. It never
/// throws for malformed text: what forms no valid token becomes a <see cref="TokenKind.Invalid"/> token, and
/// scanning continues after it.
/// </remarks>
public static class Lexer
{
    /// <summary>
    /// Splits <paramref name="program"/> into tokens. The list always ends with exactly one
    /// <see cref="TokenKind.EndOfInput"/> token on the line where the scan ended.
    /// </summary>
    /// <param name="program">The check-code text; null is read as the empty program.</param>
    /// <returns>The tokens in source order, as a read-only list.</returns>
    public static IReadOnlyList<Token> Tokenize(string? program) => new Scanner(program ?? string.Empty).Run();

    private sealed class Scanner
    {
        // Every one-character symbol of the grammar's operators and punctuation. '[' is listed for completeness
        // but is always decided by the bracketed-identifier rule first.
        private const string SingleSymbols = "=<>&+-*/%^(),.[]!:";

        private readonly string _text;
        private readonly List<Token> _tokens = [];
        private int _pos;
        private int _line = 1;

        public Scanner(string text) => _text = text;

        public IReadOnlyList<Token> Run()
        {
            while (true)
            {
                SkipTrivia();
                if (_pos >= _text.Length)
                {
                    break;
                }

                ScanToken();
            }

            _tokens.Add(new Token(TokenKind.EndOfInput, string.Empty, string.Empty, _line));
            return _tokens.AsReadOnly();
        }

        // Whitespace (newlines included, as the grammar treats them) and comments. Only CR LF, LF and CR advance
        // the line count; CR LF counts once.
        private void SkipTrivia()
        {
            while (_pos < _text.Length)
            {
                char c = _text[_pos];
                if (TryConsumeLineBreak())
                {
                    continue;
                }

                // The grammar's NewLine noise includes U+2028/U+2029, but only CR and LF advance the line.
                if (GrammarWhiteSpace.Contains(c, StringComparison.Ordinal) || c is '\u2028' or '\u2029')
                {
                    _pos++;
                }
                else if (c == '/' && CharAt(_pos + 1) == '/')
                {
                    SkipLineComment();
                }
                else if (c == '/' && CharAt(_pos + 1) == '*')
                {
                    SkipBlockComment();
                }
                else
                {
                    return;
                }
            }
        }

        private bool TryConsumeLineBreak()
        {
            char c = _text[_pos];
            if (c == '\r')
            {
                _pos += CharAt(_pos + 1) == '\n' ? 2 : 1;
                _line++;
                return true;
            }

            if (c == '\n')
            {
                _pos++;
                _line++;
                return true;
            }

            return false;
        }

        // A line comment stops before the line break, which the trivia loop then counts.
        private void SkipLineComment()
        {
            _pos += 2;
            while (_pos < _text.Length && _text[_pos] is not ('\r' or '\n'))
            {
                _pos++;
            }
        }

        // Block comments do not nest. An unterminated one swallows the rest of the text, still counting its
        // lines, and is reported once at the line of its opening "/*".
        private void SkipBlockComment()
        {
            int startLine = _line;
            _pos += 2;
            while (_pos < _text.Length)
            {
                if (_text[_pos] == '*' && CharAt(_pos + 1) == '/')
                {
                    _pos += 2;
                    return;
                }

                if (!TryConsumeLineBreak())
                {
                    _pos++;
                }
            }

            _tokens.Add(new Token(TokenKind.Invalid, "/*", "/*", startLine));
        }

        private void ScanToken()
        {
            char c = _text[_pos];
            if (c == '"')
            {
                ScanString();
            }
            else if (c == '(' && IsBooleanLiteral())
            {
                Emit(TokenKind.BooleanLiteral, _pos + 3);
            }
            else if (c == '[')
            {
                ScanBracketed();
            }
            else if ((c is 'h' or 'H') && ScanUrl())
            {
                return;
            }
            else if ((c is '\'' or '\\' or '.' || (char.IsAsciiLetter(c) && CharAt(_pos + 1) == ':')) && ScanFile())
            {
                return;
            }
            else if (IsIdHead(c))
            {
                ScanWord();
            }
            else if (char.IsAsciiDigit(c) || (c == '.' && char.IsAsciiDigit(CharAt(_pos + 1))))
            {
                ScanNumeric();
            }
            else if (c == '#')
            {
                ScanHex();
            }
            else if (c == '\'')
            {
                ScanCharLiteral();
            }
            else if (!TryScanSymbol())
            {
                ScanInvalidCharacter();
            }
        }

        // Grammar Url (L18, L26): the case-insensitive prefix must have at least one URL character after it.
        private bool ScanUrl()
        {
            const string prefix = "http://";
            if (!_text.AsSpan(_pos).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            int start = _pos + prefix.Length;
            int end = start;
            while (end < _text.Length && IsUrlChar(_text[end]))
            {
                end++;
            }

            if (end == start)
            {
                return false;
            }

            Emit(TokenKind.Url, end);
            return true;

            static bool IsUrlChar(char c) => c is >= '\u0021' and <= '\u007E' or '\u009F'
                or >= '\u00C0' and <= '\u00D6' or >= '\u00D8' and <= '\u00F6'
                or >= '\u00F8' and <= '\u00FF' or '\u0178';
        }

        // File consumes the longest printable run when unquoted, or through its last single quote when quoted.
        private bool ScanFile()
        {
            bool quoted = _text[_pos] == '\'';
            int start = _pos + (quoted ? 1 : 0);
            int end = MatchFilePrefix(start);
            if (end == start)
            {
                return false;
            }

            int closingQuote = -1;
            while (end < _text.Length && _text[end] is >= ' ' and <= '~' or '\u00A0')
            {
                if (_text[end] == '\'')
                {
                    closingQuote = end;
                }

                end++;
            }

            if (quoted)
            {
                // With no closing quote there is no File match; the three-character tie belongs to CharLiteral.
                if (closingQuote <= _pos + 2)
                {
                    return false;
                }

                end = closingQuote + 1;
            }

            Emit(TokenKind.File, end);
            return true;
        }

        private int MatchFilePrefix(int start)
        {
            char head = CharAt(start);
            char next = CharAt(start + 1);
            if (head == '\\')
            {
                // A single backslash already matches. A server name can extend the prefix with characters
                // outside Printable, which are not allowed in the remainder of the path.
                int end = start + 1;
                if (next == '\\')
                {
                    end++;
                    while (IsServerNameChar(CharAt(end)))
                    {
                        end++;
                    }
                }

                return end;
            }

            if ((char.IsAsciiLetter(head) && next == ':') || (head == '.' && next == '\\'))
            {
                return start + 2;
            }

            // Any further parent-directory components are part of the printable run.
            return head == '.' && next == '.' && CharAt(start + 2) == '\\' ? start + 3 : start;
        }

        private static bool IsServerNameChar(char c) =>
            char.IsAsciiLetterOrDigit(c) || c is '-' or '_' || IsExtendedLetter(c);

        // Grammar String (L10, L24): no escapes, only String Chars between the quotes. Report only the opening
        // quote of a malformed string, then resume after its closing quote or at the line break or end of input.
        private void ScanString()
        {
            int end = _pos + 1;
            bool valid = true;
            while (end < _text.Length && _text[end] is not ('"' or '\r' or '\n'))
            {
                valid &= IsStringChar(_text[end]);
                end++;
            }

            bool closed = end < _text.Length && _text[end] == '"';
            if (closed && valid)
            {
                Emit(TokenKind.String, end + 1, _text.Substring(_pos + 1, end - _pos - 1));
                return;
            }

            _tokens.Add(new Token(TokenKind.Invalid, "\"", "\"", _line));
            _pos = closed ? end + 1 : end;
        }

        private static bool IsStringChar(char c) => c is >= ' ' and <= '!' or >= '#' and <= '~' or '\u00A0'
            || IsExtendedLetter(c) || IsCyrillic(c);

        // Grammar Boolean (L42): exactly "(+)", "(-)" or "(.)", with no space inside.
        private bool IsBooleanLiteral() =>
            CharAt(_pos + 1) is ('+' or '-' or '.') && CharAt(_pos + 2) == ')';

        // Grammar Identifier, bracketed form (L30): '[' (ID Head | '#') (ID Tail | WhiteSpace)* ']'. A '[' whose
        // next character cannot start a name is the index symbol; one that starts a name but is never closed on
        // the run of name characters is reported on its own, and the name is then lexed as plain words.
        private void ScanBracketed()
        {
            char head = CharAt(_pos + 1);
            if (!(IsIdHead(head) || head == '#'))
            {
                Emit(TokenKind.Symbol, _pos + 1);
                return;
            }

            int end = _pos + 2;
            int lineBreaks = 0;
            while (end < _text.Length && (IsIdTail(_text[end])
                || GrammarWhiteSpace.Contains(_text[end], StringComparison.Ordinal)))
            {
                if (_text[end] == '\r' || (_text[end] == '\n' && _text[end - 1] != '\r'))
                {
                    lineBreaks++;
                }

                end++;
            }

            if (end < _text.Length && _text[end] == ']')
            {
                string name = _text.AsSpan(_pos + 1, end - _pos - 1).TrimEnd(GrammarWhiteSpace).ToString();
                Emit(TokenKind.Identifier, end + 1, name, lineBreaks);
                return;
            }

            Emit(TokenKind.Invalid, _pos + 1);
        }

        // Grammar Identifier, plain form (L30), or a reserved word. A hyphenated keyword such as END-IF is one
        // token only when it is written with no space around the '-' and does not run on into further name
        // characters, so "END-IFX" stays END, '-', IFX, and "A-B" stays A, '-', B.
        private void ScanWord()
        {
            int end = _pos + 1;
            while (end < _text.Length && IsIdTail(_text[end]))
            {
                end++;
            }

            ReadOnlySpan<char> word = _text.AsSpan(_pos, end - _pos);
            foreach (string keyword in Keywords.Hyphenated)
            {
                int dash = keyword.IndexOf('-', StringComparison.Ordinal);
                int restLength = keyword.Length - dash;
                int keywordEnd = end + restLength;
                if (dash == word.Length
                    && keywordEnd <= _text.Length
                    && word.Equals(keyword.AsSpan(0, dash), StringComparison.OrdinalIgnoreCase)
                    && _text.AsSpan(end, restLength).Equals(keyword.AsSpan(dash), StringComparison.OrdinalIgnoreCase)
                    && !(keywordEnd < _text.Length && IsIdTail(_text[keywordEnd])))
                {
                    Emit(TokenKind.Keyword, keywordEnd, keyword);
                    return;
                }
            }

            string text = word.ToString();
            if (Keywords.Reserved.Contains(text))
            {
                Emit(TokenKind.Keyword, end, text.ToUpperInvariant());
            }
            else
            {
                Emit(TokenKind.Identifier, end);
            }
        }

        // A literal that starts with a digit, or with '.' and a digit. Date (L44) is tried first, then Time (L45),
        // then a number (L35-38), each at the same start, so "12-31-2012" is a date and "12-31" is 12, '-', 31.
        private void ScanNumeric()
        {
            if (char.IsAsciiDigit(_text[_pos]))
            {
                if (TryMatchDate(out int dateEnd))
                {
                    Emit(TokenKind.Date, dateEnd);
                    return;
                }

                if (TryMatchTime(out int timeEnd))
                {
                    Emit(TokenKind.Time, timeEnd);
                    return;
                }
            }

            Emit(TokenKind.Number, MatchNumber());
        }

        // Grammar Date (L44): two one- or two-digit parts and a one- to four-digit year, separated by '/' or '-'.
        // Take the longest matching prefix without checking calendar ranges.
        private bool TryMatchDate(out int end)
        {
            end = _pos;
            int p = _pos;
            for (int part = 0; part < 3; part++)
            {
                int digits = CountDigits(p, part < 2 ? 2 : 4);
                if (digits == 0)
                {
                    return false;
                }

                p += digits;
                if (part < 2)
                {
                    if (CharAt(p) is not ('/' or '-'))
                    {
                        return false;
                    }

                    p++;
                }
            }

            end = p;
            return true;
        }

        // Grammar Time (L45): one digit or 00–24 for the hour; one digit or 00–59 for minutes and optional
        // seconds. Take the longest valid prefix: "9:60" starts with the time "9:6", but "25:30" has no time prefix.
        private bool TryMatchTime(out int end)
        {
            end = _pos;
            int hours = CountDigits(_pos, 2);
            int p = _pos + hours;
            if (CharAt(p) != ':'
                || (hours == 2 && (_text[_pos] > '2' || (_text[_pos] == '2' && _text[_pos + 1] > '4'))))
            {
                return false;
            }

            int minutes = CountMinuteOrSecondDigits(p + 1);
            if (minutes == 0)
            {
                return false;
            }

            p += 1 + minutes;
            if (CharAt(p) == ':')
            {
                int seconds = CountMinuteOrSecondDigits(p + 1);
                if (seconds > 0)
                {
                    p += 1 + seconds;
                }
            }

            end = p;
            return true;

            int CountMinuteOrSecondDigits(int start) =>
                CountDigits(start, CharAt(start) is >= '0' and <= '5' ? 2 : 1);
        }

        // RealLiteral (L35-36): {Digit}*'.'{Digit}+ ('E'[+-]?{Digit}+)? | {Digit}+ 'E'[+-]?{Digit}+; DecLiteral
        // (L38): {Digit}+ followed by U, L, UL or LU. The suffix belongs to the decimal form only, so "1.5L" is
        // the number 1.5 followed by the identifier L. Letters match ignoring case (L5).
        private int MatchNumber()
        {
            int p = _pos + CountDigits(_pos, int.MaxValue);
            bool integral = true;
            if (CharAt(p) == '.' && char.IsAsciiDigit(CharAt(p + 1)))
            {
                p += 1 + CountDigits(p + 1, int.MaxValue);
                integral = false;
            }

            if (CharAt(p) is 'e' or 'E')
            {
                int q = CharAt(p + 1) is ('+' or '-') ? p + 2 : p + 1;
                int exponentDigits = CountDigits(q, int.MaxValue);
                if (exponentDigits > 0)
                {
                    p = q + exponentDigits;
                    integral = false;
                }
            }

            if (integral)
            {
                char first = char.ToUpperInvariant(CharAt(p));
                if (first is 'U' or 'L')
                {
                    p++;
                    char second = char.ToUpperInvariant(CharAt(p));
                    if ((first == 'U' && second == 'L') || (first == 'L' && second == 'U'))
                    {
                        p++;
                    }
                }
            }

            return p;
        }

        // Grammar HexLiteral (L39): '#' followed by one or more pairs, each a digit then A–F (ignoring case, L5).
        // If there is no complete pair, report only the '#'.
        private void ScanHex()
        {
            int end = _pos + 1;
            while (char.IsAsciiDigit(CharAt(end)) && CharAt(end + 1) is >= 'A' and <= 'F' or >= 'a' and <= 'f')
            {
                end += 2;
            }

            Emit(end > _pos + 1 ? TokenKind.Number : TokenKind.Invalid, end);
        }

        // Grammar CharLiteral (L41): ' + one character + '. The subset has no character literals, so the whole
        // literal is one invalid token; a quote that opens no literal is reported alone.
        private void ScanCharLiteral()
        {
            bool literal = CharAt(_pos + 2) == '\'' && CharAt(_pos + 1) is not ('\'' or '\r' or '\n');
            Emit(TokenKind.Invalid, _pos + (literal ? 3 : 1));
        }

        private bool TryScanSymbol()
        {
            char c = _text[_pos];
            char next = CharAt(_pos + 1);
            if ((c == '<' && next is ('>' or '=')) || (c == '>' && next == '='))
            {
                Emit(TokenKind.Symbol, _pos + 2);
                return true;
            }

            if (SingleSymbols.Contains(c, StringComparison.Ordinal))
            {
                Emit(TokenKind.Symbol, _pos + 1);
                return true;
            }

            return false;
        }

        // A character that starts no token. A valid surrogate pair is kept whole; a lone surrogate is emitted
        // unchanged.
        private void ScanInvalidCharacter()
        {
            int length = char.IsHighSurrogate(_text[_pos]) && char.IsLowSurrogate(CharAt(_pos + 1)) ? 2 : 1;
            Emit(TokenKind.Invalid, _pos + length);
        }

        // Adds the token on its opening line, then moves past it and any line breaks the caller matched inside it.
        private void Emit(TokenKind kind, int end, string? value = null, int lineBreaks = 0)
        {
            string text = _text.Substring(_pos, end - _pos);
            _tokens.Add(new Token(kind, text, value ?? text, _line));
            _pos = end;
            _line += lineBreaks;
        }

        // The character at index, or '\0' past the end, so that look-ahead never needs a bounds check.
        private char CharAt(int index) => index < _text.Length ? _text[index] : '\0';

        private int CountDigits(int start, int max)
        {
            int count = 0;
            while (count < max && char.IsAsciiDigit(CharAt(start + count)))
            {
                count++;
            }

            return count;
        }

        // Grammar {WhiteSpace} (L12, L23, L30).
        private const string GrammarWhiteSpace = "\t\n\v\f\r \u00A0";

        // Grammar {Letter Extended} and {Cyrillic} (L10, L15-16).
        private static bool IsExtendedLetter(char c) => c is '\u009F' or >= '\u00C0' and <= '\u00D6'
            or >= '\u00D8' and <= '\u00F6' or >= '\u00F8' and <= '\u00FF' or '\u0178';

        private static bool IsCyrillic(char c) => c is >= '\u0400' and <= '\u04FF';

        // Grammar {ID Head} (L15): Letter, '_', '@', Letter Extended or Cyrillic.
        private static bool IsIdHead(char c) => char.IsAsciiLetter(c) || c is '_' or '@'
            || IsExtendedLetter(c) || IsCyrillic(c);

        // Grammar {ID Tail} (L16) also allows ASCII digits, '#' and '$'.
        private static bool IsIdTail(char c) => IsIdHead(c) || char.IsAsciiDigit(c) || c is '#' or '$';
    }
}
