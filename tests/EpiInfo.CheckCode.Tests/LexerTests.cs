using EpiInfo.CheckCode.Parsing;
using Xunit;

namespace EpiInfo.CheckCode.Tests;

/// <summary>
/// Tests of the check-code lexer against the terminals of
/// <c>Epi.Core.EnterInterpreter/grammar/EpiInfo.Enter.Grammar.grm</c> (L5-51): case-insensitive keywords (L5),
/// strings (L24), plain and bracketed identifiers (L15-16, L30), the Boolean literals (L42), comments (L49-51), and
/// the numeric, date and time literals the parser must be able to report (L35-45). Every case is database-free.
/// </summary>
public sealed class LexerTests
{
    // The CaseReport program of testdata/sql/03_forms.sql (metaViews.CheckCode, L26-54), line for line.
    private static readonly string CaseReportProgram = string.Join(
        "\n",
        "/*",
        "\t1. use the \"find code block\" to navigate and create code blocks.",
        "\t2. all check code needs to appear inside of checkcode blocks.",
        "\t",
        "*/",
        "Field Sex",
        "\tAfter",
        "\t\t//add code here",
        "\t\tIF Sex = \"1\" THEN",
        "\t\t\tENABLE Pregnant",
        "\t\tELSE",
        "\t\t\tDISABLE Pregnant",
        "\t\t\tCLEAR Pregnant",
        "\t\tEND-IF",
        "\tEnd-After",
        "End-Field",
        string.Empty,
        "Field LastName",
        "\tBefore",
        "\t\t//add code here",
        "\t\tIF Sex = \"1\" THEN",
        "\t\t\tENABLE Pregnant",
        "\t\tELSE",
        "\t\t\tDISABLE Pregnant",
        "\t\t\tCLEAR Pregnant",
        "\t\tEND-IF",
        "\tEnd-Before",
        "End-Field",
        string.Empty);

    // The FoodHistory FeverTemp block of testdata/sql/03_forms.sql (L153-161), with the SQL '' written as '.
    private static readonly string FeverTempBlock = string.Join(
        "\n",
        "Field FeverTemp",
        "\tAfter",
        "\t\t// if the fever temperature field has been filled in and the fever checkbox is unchecked,",
        "\t\t// prompt the user that there might be a problem.",
        "\t\tIF NOT FeverTemp = (.) AND Fever = (-) THEN",
        "\t\t\tDIALOG \"Warning: A fever temperature has been entered, but 'fever' was not selected as a symptom.\"",
        "\t\tEND-IF",
        "\tEnd-After",
        "End-Field");

    private const string FeverWarning =
        "Warning: A fever temperature has been entered, but 'fever' was not selected as a symptom.";

    public static TheoryData<string?> CompletePrograms => new()
    {
        null,
        string.Empty,
        "   \n\t",
        CaseReportProgram,
        FeverTempBlock,
        "ENABLE ~ \"open",
    };

    public static TheoryData<string> MalformedPrograms => new()
    {
        "~ ` \u00AC \u00A7",
        "\"unterminated",
        "/* open",
        "[unclosed",
        "\0",
        DeterministicNoise(10_000),
    };

    [Theory]
    [InlineData("IF", "IF")]
    [InlineData("if", "IF")]
    [InlineData("If", "IF")]
    [InlineData("eNaBlE", "ENABLE")]
    [InlineData("end-if", "END-IF")]
    [InlineData("END-IF", "END-IF")]
    [InlineData("Field", "FIELD")]
    [InlineData("FIELD", "FIELD")]
    public void KeywordsMatchIgnoringCase(string program, string canonical)
    {
        Token token = Assert.Single(Body(program));

        Assert.Equal(TokenKind.Keyword, token.Kind);
        Assert.Equal(program, token.Text);
        Assert.Equal(canonical, token.Value);
        Assert.True(token.IsKeyword(canonical), $"'{program}' should be the keyword {canonical}.");
        Assert.Equal(1, token.Line);
    }

    [Fact]
    public void CaseVariantsOfAKeywordShareOneCanonicalValue()
    {
        IReadOnlyList<Token> tokens = Body("enable ENABLE Enable");

        Assert.Equal(new[] { "enable", "ENABLE", "Enable" }, tokens.Select(token => token.Text));
        Assert.All(tokens, token => Assert.Equal(TokenKind.Keyword, token.Kind));
        Assert.All(tokens, token => Assert.Equal("ENABLE", token.Value));
    }

    [Fact]
    public void EveryReservedWordIsAKeywordInAnyCase()
    {
        foreach (string word in Keywords.Reserved)
        {
            foreach (string spelling in new[] { word, word.ToLowerInvariant(), MixedCase(word) })
            {
                Token token = Assert.Single(Body(spelling));
                Assert.True(
                    token.Kind == TokenKind.Keyword && token.Value == word,
                    $"'{spelling}' lexed as {token.Kind} '{token.Value}', not as the keyword {word}.");
            }
        }
    }

    [Theory]
    [InlineData("Enabled")]
    [InlineData("IFX")]
    [InlineData("Fieldname")]
    [InlineData("Ending")]
    public void WordsThatOnlyStartWithAKeywordAreIdentifiers(string name)
    {
        Token token = Assert.Single(Body(name));

        Assert.Equal(TokenKind.Identifier, token.Kind);
        Assert.Equal(name, token.Value);
    }

    [Theory]
    [InlineData("END-IF", "END-IF")]
    [InlineData("Else-If", "ELSE-IF")]
    [InlineData("END-BEFORE", "END-BEFORE")]
    [InlineData("End-After", "END-AFTER")]
    [InlineData("END-CLICK", "END-CLICK")]
    [InlineData("End-Field", "END-FIELD")]
    public void HyphenatedKeywordsAreSingleTokens(string program, string canonical)
    {
        Token token = Assert.Single(Body(program));

        Assert.Equal(TokenKind.Keyword, token.Kind);
        Assert.Equal(program, token.Text);
        Assert.Equal(canonical, token.Value);
    }

    [Fact]
    public void EveryHyphenatedKeywordIsOneTokenInAnyCase()
    {
        Assert.NotEmpty(Keywords.Hyphenated);
        foreach (string word in Keywords.Hyphenated)
        {
            foreach (string spelling in new[] { word, word.ToLowerInvariant(), MixedCase(word) })
            {
                Token token = Assert.Single(Body(spelling));
                Assert.True(
                    token.Kind == TokenKind.Keyword && token.Value == word && token.Text == spelling,
                    $"'{spelling}' lexed as {token.Kind} '{token.Text}', not as the single keyword {word}.");
            }
        }
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void HyphenatedKeywordsBetweenTabsAndLineBreaksAreSingleTokens(string newline)
    {
        string program = string.Join(newline, "\t\tEND-IF", "\tEnd-Before\t", "End-Field", string.Empty);

        IReadOnlyList<Token> tokens = Body(program);

        Assert.Equal(
            new[] { ("END-IF", "END-IF", 1), ("End-Before", "END-BEFORE", 2), ("End-Field", "END-FIELD", 3) },
            tokens.Select(token => (token.Text, token.Value, token.Line)));
        Assert.All(tokens, token => Assert.Equal(TokenKind.Keyword, token.Kind));
    }

    [Theory]
    [InlineData("END - IF")]
    [InlineData("END -IF")]
    [InlineData("END- IF")]
    public void HyphenatedKeywordWrittenWithSpacesIsThreeTokens(string program)
    {
        Assert.Equal(
            new[] { (TokenKind.Keyword, "END"), (TokenKind.Symbol, "-"), (TokenKind.Keyword, "IF") },
            Pairs(program));
    }

    [Fact]
    public void HyphenatedKeywordRequiresTheEndOfAnIdentifier()
    {
        Assert.Equal(
            new[]
            {
                (TokenKind.Keyword, "end"), (TokenKind.Symbol, "-"), (TokenKind.Identifier, "ifЖ"),
                (TokenKind.Keyword, "end-if"), (TokenKind.Invalid, "Ω"),
            },
            Pairs("end-ifЖ end-ifΩ"));
    }

    [Theory]
    [InlineData("http://a", " ", 1)]
    [InlineData("HTTP://x.y/z", "\t", 1)]
    [InlineData("http://\"x\"", "\r\n", 2)]
    [InlineData("http://!~\u009F\u00C0\u00D6\u00D8\u00F6\u00F8\u00FF\u0178", " ", 1)]
    public void UrlUsesTheLongestGrammarSpan(string url, string separator, int nextLine)
    {
        Assert.Collection(
            Body(url + separator + "b"),
            token => Assert.Equal(new Token(TokenKind.Url, url, url, 1), token),
            token => Assert.Equal(new Token(TokenKind.Identifier, "b", "b", nextLine), token));
    }

    [Theory]
    [InlineData("http://", "http")]
    [InlineData("http:// ENABLE A", "http")]
    [InlineData("https://x ENABLE A", "https")]
    [InlineData("http://\u00D7 ENABLE A", "http")]
    [InlineData("http://\u0401 ENABLE A", "http")]
    public void TextOutsideTheUrlTerminalLeavesTheSlashesAsCommentTrivia(string program, string identifier)
    {
        Assert.Equal(new[] { (TokenKind.Identifier, identifier), (TokenKind.Symbol, ":") }, Pairs(program));
    }

    [Theory]
    [InlineData(@"'C:\Reports\GEOCODE Addr, Lat, Lon draft.exe'", TokenKind.File)]
    [InlineData(@"'C:\a' ENABLE A 'x'", TokenKind.File)]
    [InlineData(@"C:\x.exe ENABLE A", TokenKind.File)]
    [InlineData(@"'\'", TokenKind.Invalid)]
    [InlineData(@"'\x'", TokenKind.File)]
    [InlineData(@"\", TokenKind.File)]
    [InlineData(@"\x y", TokenKind.File)]
    [InlineData(@".\x", TokenKind.File)]
    [InlineData(@"..\x", TokenKind.File)]
    [InlineData(@"..\..\x", TokenKind.File)]
    [InlineData(@"\\srv\x", TokenKind.File)]
    [InlineData(@"\\", TokenKind.File)]
    [InlineData(@"'\\'", TokenKind.File)]
    [InlineData("A:B", TokenKind.File)]
    [InlineData("a: b", TokenKind.File)]
    [InlineData("C:", TokenKind.File)]
    [InlineData("'C:'", TokenKind.File)]
    [InlineData("a:5", TokenKind.File)]
    [InlineData("1:2", TokenKind.Time)]
    [InlineData("C:\\ \u00A0!~", TokenKind.File)]
    [InlineData("'\\\\x-_1\u009F\u00C0\u00D6\u00D8\u00F6\u00F8\u00FF\u0178\\x'", TokenKind.File)]
    public void FileTerminalUsesTheLongestGrammarSpan(string source, TokenKind kind)
    {
        Assert.Equal(new Token(kind, source, source, 1), Assert.Single(Body(source)));
    }

    [Theory]
    [InlineData(@"'C:\a b' ENABLE A", new[] { TokenKind.File, TokenKind.Keyword, TokenKind.Identifier },
        @"'C:\a b'", "ENABLE", "A")]
    [InlineData("C:\\x.exe\tENABLE A", new[] { TokenKind.File, TokenKind.Keyword, TokenKind.Identifier },
        @"C:\x.exe", "ENABLE", "A")]
    [InlineData("AB:C", new[] { TokenKind.Identifier, TokenKind.Symbol, TokenKind.Identifier }, "AB", ":", "C")]
    [InlineData("é:x", new[] { TokenKind.Identifier, TokenKind.Symbol, TokenKind.Identifier }, "é", ":", "x")]
    [InlineData("Ж:x", new[] { TokenKind.Identifier, TokenKind.Symbol, TokenKind.Identifier }, "Ж", ":", "x")]
    [InlineData("_:x", new[] { TokenKind.Identifier, TokenKind.Symbol, TokenKind.Identifier }, "_", ":", "x")]
    [InlineData("'C:", new[] { TokenKind.Invalid, TokenKind.File }, "'", "C:")]
    [InlineData(@"'C:\x é", new[] { TokenKind.Invalid, TokenKind.File, TokenKind.Identifier }, "'", @"C:\x ", "é")]
    [InlineData("' C:'", new[] { TokenKind.Invalid, TokenKind.File }, "'", "C:'")]
    [InlineData(@"X = A.\B", new[] { TokenKind.Identifier, TokenKind.Symbol, TokenKind.Identifier, TokenKind.File },
        "X", "=", "A", @".\B")]
    [InlineData(@"C:\é", new[] { TokenKind.File, TokenKind.Identifier }, @"C:\", "é")]
    [InlineData(@"\\srv\é", new[] { TokenKind.File, TokenKind.Identifier }, @"\\srv\", "é")]
    [InlineData(@"\\×", new[] { TokenKind.File, TokenKind.Invalid }, @"\\", "×")]
    public void FileTerminalKeepsAdjacentTokensSeparate(string source, TokenKind[] kinds, params string[] texts)
    {
        Assert.Equal(kinds.Zip(texts, (kind, text) => new Token(kind, text, text, 1)), Body(source));
    }

    [Theory]
    [InlineData("\n", @"C:\a b")]
    [InlineData("\r", @"'C:\a b'")]
    [InlineData("\r\n", @"'C:\a b'")]
    public void FileTerminalDoesNotConsumeLineBreaks(string newline, string file)
    {
        Assert.Collection(
            Lexer.Tokenize(file + newline + "ENABLE A"),
            token => Assert.Equal(new Token(TokenKind.File, file, file, 1), token),
            token => Assert.Equal(new Token(TokenKind.Keyword, "ENABLE", "ENABLE", 2), token),
            token => Assert.Equal(new Token(TokenKind.Identifier, "A", "A", 2), token),
            token => Assert.Equal(new Token(TokenKind.EndOfInput, string.Empty, string.Empty, 2), token));
    }

    [Theory]
    [InlineData(FeverWarning)]
    [InlineData(" !#~\u009F\u00A0ÀŸЖ")]
    public void StringLiteralIsOneTokenWithoutItsQuotesAsValue(string content)
    {
        string program = $"\"{content}\"";

        Token token = Assert.Single(Body(program));

        Assert.Equal(TokenKind.String, token.Kind);
        Assert.Equal(program, token.Text);
        Assert.Equal(content, token.Value);
        Assert.Equal(1, token.Line);
    }

    [Theory]
    [InlineData('\0')]
    [InlineData('\t')]
    [InlineData('\u007F')]
    [InlineData('\u201C')]
    public void ClosedStringWithAnInvalidCharacterIsRedactedAndScanningResumes(char character)
    {
        Assert.Collection(
            Body($"\n\"a{character}b\" ENABLE X"),
            token => Assert.Equal(new Token(TokenKind.Invalid, "\"", "\"", 2), token),
            token => Assert.Equal(new Token(TokenKind.Keyword, "ENABLE", "ENABLE", 2), token),
            token => Assert.Equal(new Token(TokenKind.Identifier, "X", "X", 2), token));
    }

    [Theory]
    [InlineData("see // here")]
    [InlineData("a /* b */ c")]
    [InlineData("open /* only")]
    [InlineData("http://example.test/a")]
    public void CommentMarkersInsideAStringAreText(string content)
    {
        IReadOnlyList<Token> tokens = Body($"DIALOG \"{content}\" ENABLE X");

        Assert.Equal(
            new[] { TokenKind.Keyword, TokenKind.String, TokenKind.Keyword, TokenKind.Identifier },
            tokens.Select(token => token.Kind));
        Assert.Equal(content, tokens[1].Value);
    }

    [Fact]
    public void EmptyStringIsAnEmptyStringToken()
    {
        Token token = Assert.Single(Body("\"\""));

        Assert.Equal(TokenKind.String, token.Kind);
        Assert.Equal("\"\"", token.Text);
        Assert.Equal(string.Empty, token.Value);
    }

    [Fact]
    public void UnterminatedStringAtEndOfInputIsInvalidAndFollowedByEndOfInput()
    {
        IReadOnlyList<Token> tokens = Lexer.Tokenize("\"abc");

        Assert.Collection(
            tokens,
            token => Assert.Equal(TokenKind.Invalid, token.Kind),
            token => Assert.Equal(TokenKind.EndOfInput, token.Kind));
    }

    [Fact]
    public void StringDoesNotCrossALineBreak()
    {
        IReadOnlyList<Token> tokens = Body("DIALOG \"abc\nENABLE X");

        Assert.Equal(
            new[]
            {
                (TokenKind.Keyword, 1), (TokenKind.Invalid, 1), (TokenKind.Keyword, 2), (TokenKind.Identifier, 2),
            },
            tokens.Select(token => (token.Kind, token.Line)));
        Assert.Equal("ENABLE", tokens[2].Value);
    }

    [Theory]
    [InlineData("Pregnant")]
    [InlineData("DateofInterview")]
    [InlineData("_x1")]
    [InlineData("a@b#c$")]
    [InlineData("@flag")]
    [InlineData("NativeHawaiianOtherPacificIslander")]
    public void PlainIdentifiersAreSingleTokens(string name)
    {
        Token token = Assert.Single(Body(name));

        Assert.Equal(TokenKind.Identifier, token.Kind);
        Assert.Equal(name, token.Text);
        Assert.Equal(name, token.Value);
        Assert.Equal(1, token.Line);
    }

    [Theory]
    [InlineData('\u009F')]
    [InlineData('À')]
    [InlineData('Ö')]
    [InlineData('Ø')]
    [InlineData('ö')]
    [InlineData('ø')]
    [InlineData('ÿ')]
    [InlineData('Ÿ')]
    [InlineData('Ѐ')]
    [InlineData('ӿ')]
    public void ExtendedLettersAreHeadsAndTailsInBothIdentifierForms(char letter)
    {
        string name = $"{letter}a{letter}";
        string bracketed = $"[{name}]";

        Assert.Equal(new Token(TokenKind.Identifier, name, name, 1), Assert.Single(Body(name)));
        Assert.Equal(new Token(TokenKind.Identifier, bracketed, name, 1), Assert.Single(Body(bracketed)));
    }

    [Theory]
    [InlineData('中')]
    [InlineData('Ω')]
    [InlineData('\u0663')]
    [InlineData('\u0301')]
    [InlineData('\u0500')]
    [InlineData('×')]
    [InlineData('÷')]
    public void CharactersOutsideTheIdentifierSetsAreInvalidInEitherPosition(char character)
    {
        string text = character.ToString();

        Assert.Equal(new[] { (TokenKind.Invalid, text), (TokenKind.Identifier, "A") }, Pairs($"{text}A"));
        Assert.Equal(new[] { (TokenKind.Identifier, "A"), (TokenKind.Invalid, text) }, Pairs($"A{text}"));
        Assert.Equal(
            new[]
            {
                (TokenKind.Symbol, "["), (TokenKind.Invalid, text), (TokenKind.Identifier, "A"), (TokenKind.Symbol, "]"),
            },
            Pairs($"[{text}A]"));
        Assert.Equal(
            new[]
            {
                (TokenKind.Invalid, "["), (TokenKind.Identifier, "A"), (TokenKind.Invalid, text), (TokenKind.Symbol, "]"),
            },
            Pairs($"[A{text}]"));
    }

    [Theory]
    [InlineData("[Date of Interview]", "Date of Interview")]
    [InlineData("[Sex]", "Sex")]
    [InlineData("[#Code]", "#Code")]
    [InlineData("[First\tName ]", "First\tName")]
    public void BracketedIdentifierIsOneTokenNamedWithoutBrackets(string program, string name)
    {
        Token token = Assert.Single(Body(program));

        Assert.Equal(TokenKind.Identifier, token.Kind);
        Assert.Equal(program, token.Text);
        Assert.Equal(name, token.Value);
    }

    [Theory]
    [InlineData("\n", 2)]
    [InlineData("\r", 2)]
    [InlineData("\r\n", 2)]
    [InlineData("\v", 0)]
    [InlineData("\f", 0)]
    [InlineData("\u00A0", 0)]
    public void BracketedIdentifierKeepsItsOpeningLineAndAdvancesTheNextToken(string whitespace, int lineBreaks)
    {
        string name = $"a{whitespace}b";
        string bracketed = $"[{name}{whitespace}]";

        Assert.Collection(
            Lexer.Tokenize($"\n{bracketed} x"),
            token => Assert.Equal(new Token(TokenKind.Identifier, bracketed, name, 2), token),
            token => Assert.Equal(new Token(TokenKind.Identifier, "x", "x", 2 + lineBreaks), token),
            token => Assert.Equal(new Token(TokenKind.EndOfInput, string.Empty, string.Empty, 2 + lineBreaks), token));
    }

    [Theory]
    [InlineData("[ a ]")]
    [InlineData("[\ta]")]
    public void WhitespaceDirectlyAfterOpeningBracketDoesNotStartAnIdentifier(string program)
    {
        Assert.Equal(
            new[] { (TokenKind.Symbol, "["), (TokenKind.Identifier, "a"), (TokenKind.Symbol, "]") },
            Pairs(program));
    }

    [Fact]
    public void BracketedIdentifierWorksAsAnOperand()
    {
        Assert.Equal(
            new[]
            {
                (TokenKind.Keyword, "ASSIGN"), (TokenKind.Identifier, "[Date of Interview]"),
                (TokenKind.Symbol, "="), (TokenKind.BooleanLiteral, "(.)"),
            },
            Pairs("ASSIGN [Date of Interview] = (.)"));
    }

    [Theory]
    [InlineData("(+)")]
    [InlineData("(-)")]
    [InlineData("(.)")]
    public void BooleanLiteralsAreSingleTokens(string literal)
    {
        Token token = Assert.Single(Body(literal));

        Assert.Equal(TokenKind.BooleanLiteral, token.Kind);
        Assert.Equal(literal, token.Text);
        Assert.Equal(literal, token.Value);
    }

    [Theory]
    [InlineData("(+)")]
    [InlineData("(-)")]
    [InlineData("(.)")]
    public void BooleanLiteralDirectlyAfterEqualsIsOneToken(string literal)
    {
        Assert.Equal(
            new[] { (TokenKind.Identifier, "Fever"), (TokenKind.Symbol, "="), (TokenKind.BooleanLiteral, literal) },
            Pairs($"Fever={literal}"));
    }

    [Fact]
    public void BooleanLiteralWithSpacesInsideIsNotALiteral()
    {
        Assert.Equal(
            new[] { (TokenKind.Symbol, "("), (TokenKind.Symbol, "-"), (TokenKind.Symbol, ")") },
            Pairs("( - )"));
    }

    [Fact]
    public void LineCommentRunsToTheEndOfItsLine()
    {
        IReadOnlyList<Token> tokens = Body("ENABLE A // add code here DISABLE Z\nDISABLE B");

        Assert.Equal(
            new[]
            {
                (TokenKind.Keyword, "ENABLE", 1), (TokenKind.Identifier, "A", 1),
                (TokenKind.Keyword, "DISABLE", 2), (TokenKind.Identifier, "B", 2),
            },
            tokens.Select(token => (token.Kind, token.Text, token.Line)));
    }

    [Theory]
    [InlineData("//add code here")]
    [InlineData("// add code here\n")]
    [InlineData("/* one line */")]
    [InlineData("/*\n\t1. use the \"find code block\" to navigate.\n*/")]
    public void CommentsAloneProduceNoTokens(string program)
    {
        Assert.Empty(Body(program));
    }

    [Fact]
    public void BlockCommentSpanningLinesIsSkippedAndLaterTokensKeepTheirLines()
    {
        // The CaseReport header comment occupies lines 1-5, so the first block starts on line 6.
        IReadOnlyList<Token> tokens = Body(CaseReportProgram);

        Assert.Equal(
            new[]
            {
                (TokenKind.Keyword, "Field", 6), (TokenKind.Identifier, "Sex", 6), (TokenKind.Keyword, "After", 7),
            },
            tokens.Take(3).Select(token => (token.Kind, token.Text, token.Line)));
    }

    [Fact]
    public void BlockCommentInsideALineKeepsTheTokensAroundIt()
    {
        Assert.Equal(
            new[] { (TokenKind.Keyword, "ENABLE"), (TokenKind.Identifier, "A") },
            Pairs("ENABLE/* inline */A"));
    }

    [Fact]
    public void UnterminatedBlockCommentIsReportedOnceAtItsOpeningLine()
    {
        IReadOnlyList<Token> tokens = Lexer.Tokenize("ENABLE A\n/* open\nDISABLE B");

        Assert.Equal(
            new[]
            {
                (TokenKind.Keyword, 1), (TokenKind.Identifier, 1), (TokenKind.Invalid, 2), (TokenKind.EndOfInput, 3),
            },
            tokens.Select(token => (token.Kind, token.Line)));
        Assert.Equal("/*", tokens[2].Text);
    }

    [Theory]
    [InlineData("42", TokenKind.Number)]
    [InlineData("3.5", TokenKind.Number)]
    [InlineData(".5", TokenKind.Number)]
    [InlineData("1E3", TokenKind.Number)]
    [InlineData("2.5e-3", TokenKind.Number)]
    [InlineData("01/15/2011", TokenKind.Date)]
    [InlineData("1-1-11", TokenKind.Date)]
    [InlineData("12-31-2012", TokenKind.Date)]
    [InlineData("12:30", TokenKind.Time)]
    [InlineData("12:30:45", TokenKind.Time)]
    public void NumericDateAndTimeLiteralsAreOneToken(string literal, TokenKind kind)
    {
        Token token = Assert.Single(Body(literal));

        Assert.Equal(kind, token.Kind);
        Assert.Equal(literal, token.Text);
        Assert.Equal(literal, token.Value);
    }

    [Theory]
    [InlineData("1/2/3", new[] { TokenKind.Date }, "1/2/3")]
    [InlineData("12-31-201", new[] { TokenKind.Date }, "12-31-201")]
    [InlineData("1/2/34567", new[] { TokenKind.Date, TokenKind.Number }, "1/2/3456", "7")]
    [InlineData(
        "123-4-5",
        new[] { TokenKind.Number, TokenKind.Symbol, TokenKind.Number, TokenKind.Symbol, TokenKind.Number },
        "123", "-", "4", "-", "5")]
    public void DateLiteralsUseGrammarWidths(string program, TokenKind[] kinds, params string[] texts)
    {
        IReadOnlyList<Token> tokens = Body(program);

        Assert.Equal(kinds, tokens.Select(token => token.Kind));
        Assert.Equal(texts, tokens.Select(token => token.Text));
    }

    [Theory]
    [InlineData("24:00", new[] { TokenKind.Time }, "24:00")]
    [InlineData("25:30", new[] { TokenKind.Number, TokenKind.Symbol, TokenKind.Number }, "25", ":", "30")]
    [InlineData("29:00", new[] { TokenKind.Number, TokenKind.Symbol, TokenKind.Number }, "29", ":", "00")]
    [InlineData("9:60", new[] { TokenKind.Time, TokenKind.Number }, "9:6", "0")]
    [InlineData("12:345", new[] { TokenKind.Time, TokenKind.Number }, "12:34", "5")]
    [InlineData("1:02:60", new[] { TokenKind.Time, TokenKind.Number }, "1:02:6", "0")]
    [InlineData("1:2", new[] { TokenKind.Time }, "1:2")]
    [InlineData("07:09:59", new[] { TokenKind.Time }, "07:09:59")]
    [InlineData("1:", new[] { TokenKind.Number, TokenKind.Symbol }, "1", ":")]
    [InlineData("1:2:", new[] { TokenKind.Time, TokenKind.Symbol }, "1:2", ":")]
    public void TimeLiteralsUseTheLongestValidPrefix(string program, TokenKind[] kinds, params string[] texts)
    {
        IReadOnlyList<Token> tokens = Body(program);

        Assert.Equal(kinds, tokens.Select(token => token.Kind));
        Assert.Equal(texts, tokens.Select(token => token.Text));
    }

    [Theory]
    [InlineData("#1A", new[] { TokenKind.Number }, "#1A")]
    [InlineData("#1a2B", new[] { TokenKind.Number }, "#1a2B")]
    [InlineData("#0F9f", new[] { TokenKind.Number }, "#0F9f")]
    [InlineData("#1a2", new[] { TokenKind.Number, TokenKind.Number }, "#1a", "2")]
    [InlineData("#1F2G", new[] { TokenKind.Number, TokenKind.Number, TokenKind.Identifier }, "#1F", "2", "G")]
    [InlineData("#A", new[] { TokenKind.Invalid, TokenKind.Identifier }, "#", "A")]
    [InlineData("#11", new[] { TokenKind.Invalid, TokenKind.Number }, "#", "11")]
    [InlineData("#1G", new[] { TokenKind.Invalid, TokenKind.Number, TokenKind.Identifier }, "#", "1", "G")]
    [InlineData("#", new[] { TokenKind.Invalid }, "#")]
    public void HexLiteralsRequireCompleteDigitLetterPairs(string program, TokenKind[] kinds, params string[] texts)
    {
        IReadOnlyList<Token> tokens = Body(program);

        Assert.Equal(kinds, tokens.Select(token => token.Kind));
        Assert.Equal(texts, tokens.Select(token => token.Text));
    }

    [Fact]
    public void LiteralsOutsideTheSubsetReachTheParserAsReportableTokens()
    {
        Assert.Equal(
            new[]
            {
                (TokenKind.Keyword, "IF"), (TokenKind.Identifier, "D"), (TokenKind.Symbol, "="),
                (TokenKind.Date, "12-31-2012"), (TokenKind.Keyword, "THEN"), (TokenKind.Keyword, "ASSIGN"),
                (TokenKind.Identifier, "T"), (TokenKind.Symbol, "="), (TokenKind.Time, "08:15"),
                (TokenKind.Keyword, "ASSIGN"), (TokenKind.Identifier, "N"), (TokenKind.Symbol, "="),
                (TokenKind.Number, "98.6"), (TokenKind.Keyword, "END-IF"),
            },
            Pairs("IF D = 12-31-2012 THEN ASSIGN T = 08:15 ASSIGN N = 98.6 END-IF"));
    }

    [Theory]
    [InlineData("=")]
    [InlineData(",")]
    [InlineData("(")]
    [InlineData(")")]
    [InlineData("<>")]
    [InlineData("<=")]
    [InlineData(">=")]
    [InlineData("<")]
    [InlineData(">")]
    [InlineData("&")]
    [InlineData("+")]
    [InlineData("-")]
    [InlineData("*")]
    [InlineData("/")]
    [InlineData("^")]
    [InlineData("%")]
    public void OperatorsAndPunctuationAreSymbols(string symbol)
    {
        Token token = Assert.Single(Body(symbol));

        Assert.Equal(TokenKind.Symbol, token.Kind);
        Assert.Equal(symbol, token.Text);
        Assert.True(token.IsSymbol(symbol), $"'{symbol}' should be the symbol {symbol}.");
    }

    [Fact]
    public void TwoCharacterComparisonsAreSingleTokensWithoutSpaces()
    {
        Assert.Equal(
            new[]
            {
                (TokenKind.Identifier, "A"), (TokenKind.Symbol, "<>"), (TokenKind.Identifier, "B"),
                (TokenKind.Symbol, "<="), (TokenKind.Identifier, "C"), (TokenKind.Symbol, ">="),
                (TokenKind.Identifier, "D"), (TokenKind.Symbol, "<"), (TokenKind.Identifier, "E"),
                (TokenKind.Symbol, ">"), (TokenKind.Identifier, "F"),
            },
            Pairs("A<>B<=C>=D<E>F"));
    }

    [Fact]
    public void ConcatenationOperatorSeparatesStrings()
    {
        Assert.Equal(
            new[]
            {
                (TokenKind.Keyword, "ASSIGN"), (TokenKind.Identifier, "X"), (TokenKind.Symbol, "="),
                (TokenKind.String, "\"a\""), (TokenKind.Symbol, "&"), (TokenKind.String, "\"b\""),
                (TokenKind.Keyword, "ENABLE"), (TokenKind.Identifier, "W"),
            },
            Pairs("ASSIGN X = \"a\" & \"b\" ENABLE W"));
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [InlineData("\r")]
    public void TokensReportTheLineTheyStartOn(string newline)
    {
        string program = string.Join(
            newline,
            "ENABLE A // statement on line 1",
            "/* a block comment",
            "   over two lines */ DISABLE B",
            string.Empty,
            "/* one-line comment */",
            "CLEAR C");

        IReadOnlyList<Token> tokens = Lexer.Tokenize(program);

        Assert.Equal(
            new[]
            {
                (TokenKind.Keyword, "ENABLE", 1), (TokenKind.Identifier, "A", 1),
                (TokenKind.Keyword, "DISABLE", 3), (TokenKind.Identifier, "B", 3),
                (TokenKind.Keyword, "CLEAR", 6), (TokenKind.Identifier, "C", 6),
                (TokenKind.EndOfInput, string.Empty, 6),
            },
            tokens.Select(token => (token.Kind, token.Text, token.Line)));
    }

    [Theory]
    [MemberData(nameof(CompletePrograms))]
    public void EveryTokenListEndsWithExactlyOneEndOfInput(string? program)
    {
        IReadOnlyList<Token> tokens = Lexer.Tokenize(program);

        AssertSingleTrailingEndOfInput(tokens);
        Assert.Equal(string.Empty, tokens[^1].Text);
        Assert.Equal(string.Empty, tokens[^1].Value);
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData("", 1)]
    [InlineData("   \n\t", 2)]
    [InlineData("\r\n\r\n", 3)]
    [InlineData("\v\f\u00A0\u2028\u2029", 1)]
    public void BlankProgramsHoldOnlyEndOfInputOnTheLastLine(string? program, int line)
    {
        Token token = Assert.Single(Lexer.Tokenize(program));

        Assert.Equal(TokenKind.EndOfInput, token.Kind);
        Assert.Equal(line, token.Line);
    }

    [Theory]
    [MemberData(nameof(MalformedPrograms))]
    public void MalformedTextYieldsInvalidTokensWithoutThrowing(string program)
    {
        IReadOnlyList<Token> tokens = [];

        Exception? error = Record.Exception(() => { tokens = Lexer.Tokenize(program); });

        Assert.Null(error);
        AssertSingleTrailingEndOfInput(tokens);
        Assert.Contains(tokens, token => token.Kind == TokenKind.Invalid);
        Assert.All(tokens.Take(tokens.Count - 1), token => Assert.NotEqual(string.Empty, token.Text));
        AssertLinesFollowTheText(program, tokens);
    }

    [Fact]
    public void UnknownCharactersAreInvalidTokens()
    {
        Assert.Equal(
            new[]
            {
                (TokenKind.Invalid, "~"), (TokenKind.Invalid, "`"), (TokenKind.Invalid, "\u00AC"),
                (TokenKind.Invalid, "\u00A7"),
            },
            Pairs("~ ` \u00AC \u00A7"));
    }

    [Theory]
    [InlineData("\u0085")]
    [InlineData("\u1680")]
    [InlineData("\u2000")]
    [InlineData("\u200A")]
    [InlineData("\u3000")]
    public void OtherUnicodeWhitespaceIsInvalidRatherThanTrivia(string whitespace)
    {
        Assert.Equal(
            new[] { (TokenKind.Identifier, "A"), (TokenKind.Invalid, whitespace), (TokenKind.Identifier, "B") },
            Pairs($"A{whitespace}B"));
        Assert.Equal(
            new[]
            {
                (TokenKind.Invalid, "["), (TokenKind.Identifier, "A"), (TokenKind.Invalid, whitespace),
                (TokenKind.Identifier, "B"), (TokenKind.Symbol, "]"),
            },
            Pairs($"[A{whitespace}B]"));
    }

    [Theory]
    [InlineData(" ", 1)]
    [InlineData("\r\n", 2)]
    public void UnclosedBracketIsReportedAndTheNameStillLexes(string separator, int line)
    {
        Assert.Collection(
            Body($"[unclosed{separator}x"),
            token => Assert.Equal(new Token(TokenKind.Invalid, "[", "[", 1), token),
            token => Assert.Equal(new Token(TokenKind.Identifier, "unclosed", "unclosed", 1), token),
            token => Assert.Equal(new Token(TokenKind.Identifier, "x", "x", line), token));
    }

    [Fact]
    public void SurrogateCharactersNeverThrowAndStayWhole()
    {
        Assert.Equal(new[] { (TokenKind.Invalid, "\uD83D\uDE00") }, Pairs("\uD83D\uDE00"));
        Assert.Equal(new[] { (TokenKind.Invalid, "\uD800") }, Pairs("\uD800"));
    }

    [Fact]
    public void EverySingleAsciiCharacterTokenizesWithoutThrowing()
    {
        for (int code = 0; code < 128; code++)
        {
            string program = ((char)code).ToString();
            IReadOnlyList<Token> tokens = [];

            Exception? error = Record.Exception(() => { tokens = Lexer.Tokenize(program); });

            Assert.True(error is null, $"Character U+{code:X4} threw {error?.GetType().Name}.");
            AssertSingleTrailingEndOfInput(tokens);
        }
    }

    [Fact]
    public void SeededCaseReportProgramTokenizesWithoutInvalidTokens()
    {
        IReadOnlyList<Token> tokens = Body(CaseReportProgram);

        Assert.DoesNotContain(tokens, token => token.Kind == TokenKind.Invalid);
        Assert.Equal(
            new[]
            {
                ("FIELD", 6), ("AFTER", 7), ("IF", 9), ("THEN", 9), ("ENABLE", 10), ("ELSE", 11), ("DISABLE", 12),
                ("CLEAR", 13), ("END-IF", 14), ("END-AFTER", 15), ("END-FIELD", 16), ("FIELD", 18), ("BEFORE", 19),
                ("IF", 21), ("THEN", 21), ("ENABLE", 22), ("ELSE", 23), ("DISABLE", 24), ("CLEAR", 25),
                ("END-IF", 26), ("END-BEFORE", 27), ("END-FIELD", 28),
            },
            tokens.Where(token => token.Kind == TokenKind.Keyword).Select(token => (token.Value, token.Line)));
        Assert.Equal(
            new[]
            {
                (TokenKind.Keyword, "IF"), (TokenKind.Identifier, "Sex"), (TokenKind.Symbol, "="),
                (TokenKind.String, "\"1\""), (TokenKind.Keyword, "THEN"),
            },
            tokens.Where(token => token.Line == 9).Select(token => (token.Kind, token.Text)));
        Assert.Equal(29, Lexer.Tokenize(CaseReportProgram)[^1].Line);
    }

    [Fact]
    public void SeededFeverTempBlockTokenizesWithoutInvalidTokens()
    {
        IReadOnlyList<Token> tokens = Body(FeverTempBlock);

        Assert.DoesNotContain(tokens, token => token.Kind == TokenKind.Invalid);
        Assert.Equal(
            new[]
            {
                (TokenKind.Keyword, "Field", 1), (TokenKind.Identifier, "FeverTemp", 1),
                (TokenKind.Keyword, "After", 2),
                (TokenKind.Keyword, "IF", 5), (TokenKind.Keyword, "NOT", 5), (TokenKind.Identifier, "FeverTemp", 5),
                (TokenKind.Symbol, "=", 5), (TokenKind.BooleanLiteral, "(.)", 5), (TokenKind.Keyword, "AND", 5),
                (TokenKind.Identifier, "Fever", 5), (TokenKind.Symbol, "=", 5), (TokenKind.BooleanLiteral, "(-)", 5),
                (TokenKind.Keyword, "THEN", 5),
                (TokenKind.Keyword, "DIALOG", 6), (TokenKind.String, "\"" + FeverWarning + "\"", 6),
                (TokenKind.Keyword, "END-IF", 7),
                (TokenKind.Keyword, "End-After", 8),
                (TokenKind.Keyword, "End-Field", 9),
            },
            tokens.Select(token => (token.Kind, token.Text, token.Line)));
        Assert.Equal(FeverWarning, tokens.Single(token => token.Kind == TokenKind.String).Value);
    }

    // Statements of the seeded FoodHistory program (testdata/sql/03_forms.sql L60, L66, L72, L80). Function names
    // are identifiers, because the grammar's function call is <Qualified ID> '(' ... ')' (L259).
    [Theory]
    [InlineData(
        "ASSIGN AGE = YEARS(DOB, DateofInterview)",
        new[]
        {
            TokenKind.Keyword, TokenKind.Identifier, TokenKind.Symbol, TokenKind.Identifier, TokenKind.Symbol,
            TokenKind.Identifier, TokenKind.Symbol, TokenKind.Identifier, TokenKind.Symbol,
        })]
    [InlineData(
        "GEOCODE PatientAddress, Latitude, Longitude",
        new[]
        {
            TokenKind.Keyword, TokenKind.Identifier, TokenKind.Symbol, TokenKind.Identifier, TokenKind.Symbol,
            TokenKind.Identifier,
        })]
    [InlineData(
        "ASSIGN OnsetWeek = EPIWEEK(OnsetDate)",
        new[]
        {
            TokenKind.Keyword, TokenKind.Identifier, TokenKind.Symbol, TokenKind.Identifier, TokenKind.Symbol,
            TokenKind.Identifier, TokenKind.Symbol,
        })]
    [InlineData(
        "ASSIGN NativeHawaiianOtherPacificIslander = (-)",
        new[] { TokenKind.Keyword, TokenKind.Identifier, TokenKind.Symbol, TokenKind.BooleanLiteral })]
    public void SeededFoodHistoryStatementsTokenize(string statement, TokenKind[] kinds)
    {
        Assert.Equal(kinds, Kinds(statement));
    }

    private static IReadOnlyList<Token> Body(string? program)
    {
        IReadOnlyList<Token> tokens = Lexer.Tokenize(program);
        AssertSingleTrailingEndOfInput(tokens);
        return tokens.Take(tokens.Count - 1).ToArray();
    }

    private static TokenKind[] Kinds(string program) => Body(program).Select(token => token.Kind).ToArray();

    private static (TokenKind Kind, string Text)[] Pairs(string program) =>
        Body(program).Select(token => (token.Kind, token.Text)).ToArray();

    private static void AssertSingleTrailingEndOfInput(IReadOnlyList<Token> tokens)
    {
        Assert.NotEmpty(tokens);
        Assert.Equal(TokenKind.EndOfInput, tokens[^1].Kind);
        Assert.Single(tokens, token => token.Kind == TokenKind.EndOfInput);
    }

    // Lines never decrease, and the final line is one more than the number of line breaks: CR LF, LF and CR each
    // count once, whether the break sits between tokens, in a comment, or ends an unterminated string.
    private static void AssertLinesFollowTheText(string program, IReadOnlyList<Token> tokens)
    {
        for (int i = 1; i < tokens.Count; i++)
        {
            Assert.True(
                tokens[i].Line >= tokens[i - 1].Line,
                $"Token {i} is on line {tokens[i].Line}, before line {tokens[i - 1].Line} of the token ahead of it.");
        }

        int breaks = 0;
        for (int i = 0; i < program.Length; i++)
        {
            if (program[i] == '\n' || (program[i] == '\r' && (i + 1 == program.Length || program[i + 1] != '\n')))
            {
                breaks++;
            }
        }

        Assert.Equal(breaks + 1, tokens[^1].Line);
    }

    // Alternates the case of the letters, for example END-IF -> eNd-iF.
    private static string MixedCase(string word) =>
        string.Concat(word.Select((c, i) => i % 2 == 0 ? char.ToLowerInvariant(c) : char.ToUpperInvariant(c)));

    // Printable ASCII plus whitespace from a fixed linear congruential sequence, so the text is the same on
    // every run.
    private static string DeterministicNoise(int length)
    {
        const string alphabet =
            " \t\r\n!\"#$%&'()*+,-./0123456789:;<=>?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[\\]^_`abcdefghijklmnopqrstuvwxyz{|}~";
        var chars = new char[length];
        uint state = 0x2545F491u;
        for (int i = 0; i < length; i++)
        {
            state = unchecked((state * 1664525u) + 1013904223u);
            chars[i] = alphabet[(int)((state >> 16) % (uint)alphabet.Length)];
        }

        return new string(chars);
    }
}
