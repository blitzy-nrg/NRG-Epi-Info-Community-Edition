using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using EpiInfo.Domain.Contracts;

namespace EpiInfo.CheckCode.Parsing;

/// <summary>
/// The hand-written recursive-descent parser of the check-code subset over the tokens of <see cref="Lexer"/>.
/// It accepts exactly this restricted form of <c>Epi.Core.EnterInterpreter/grammar/EpiInfo.Enter.Grammar.grm</c>,
/// with that grammar's block structure and precedence:
/// <code>
/// program    := { fieldBlock | otherBlock }
/// fieldBlock := FIELD id [BEFORE stmts END-BEFORE] [AFTER stmts END-AFTER] [CLICK stmts END-CLICK] END-FIELD
/// stmt       := IF cond THEN stmts [ELSE stmts] END-IF | ENABLE idList | DISABLE idList | CLEAR idList
///             | ASSIGN id '=' value | DIALOG string [TITLETEXT '=' string] | GEOCODE id ',' id ',' id
/// cond       := term { AND term }          term := [NOT] value '=' value
/// value      := id | string | '(.)' | '(-)' | YEARS '(' value ',' value ')' | EPIWEEK '(' value [',' number] ')'
/// </code>
/// Everything else is diagnosed and skipped, never executed.
/// </summary>
/// <remarks>
/// <para>
/// Recovery synchronises on tokens, because newlines are whitespace in the grammar: a skipped statement ends at
/// the next command keyword or construct closer, a skipped <c>IF</c> or <c>ALWAYS</c> ends at the closer that
/// returns the nesting depth to its starting level, and no skip crosses a section or block boundary, so a later
/// valid statement, section or block always still parses. Source lines are used only to report diagnostics.
/// </para>
/// <para>
/// Each call parses with its own private state and the type holds none, so concurrent calls are safe and the
/// result depends only on the program text. No input makes <see cref="Parse"/> throw.
/// </para>
/// </remarks>
public static class Parser
{
    // Function calls and IF statements nested deeper than this are reported as unsupported syntax instead of
    // being parsed, so a pathological program cannot exhaust the stack of the request thread (the parser must
    // never throw). Neither seeded program nests deeper than 1.
    private const int MaxNesting = 64;

    private const string GeocodeMessage = "GEOCODE is not run; the statement was skipped.";
    private const string BareEndMessage = "IF must end with END-IF; the IF statement was skipped.";
    private const string ElseIfMessage = "ELSE-IF is not supported; the IF statement was skipped.";

    /// <summary>Parses one check-code program.</summary>
    /// <param name="program">The program text (<c>metaViews.CheckCode</c>); null or blank is the empty program.</param>
    /// <returns>
    /// The field blocks that parsed, the index of their non-empty sections, and every diagnostic, ordered by line.
    /// </returns>
    public static ParsedProgram Parse(string? program)
    {
        if (string.IsNullOrWhiteSpace(program))
        {
            return ParsedProgram.Empty;
        }

        return new Session(Lexer.Tokenize(program)).ParseProgram();
    }

    // M1: an unsupported simple statement, or ALWAYS.
    private static string UnsupportedCommandMessage(string command) =>
        $"Command {command} is not supported and was skipped.";

    // M2: an unsupported operator, literal or function inside a supported simple statement.
    private static string UnsupportedInStatementMessage(string command) =>
        $"{command} is not supported; the statement was skipped.";

    // M3: any other syntax problem.
    private static string SyntaxMessage(string near) => $"Unsupported syntax near '{near}'.";

    // M4: an unsupported operator, literal or function in an IF condition.
    private static string UnsupportedInIfMessage(string command) =>
        $"{command} is not supported; the IF statement was skipped.";

    // M7: a non-empty block of a kind the interpreter never runs.
    private static string UnsupportedBlockMessage(string blockKeyword) => $"{BlockName(blockKeyword)} blocks are not run.";

    private static string BlockName(string blockKeyword) => blockKeyword switch
    {
        "PAGE" => "Page",
        "RECORD" => "Record",
        "VIEW" => "View",
        "FORM" => "Form",
        "DEFINEVARIABLES" => "DefineVariables",
        _ => "Sub",
    };

    private static string SectionEvent(string sectionKeyword) => sectionKeyword switch
    {
        "BEFORE" => "Before",
        "AFTER" => "After",
        _ => "Click",
    };

    // How a token is named in a diagnostic. String content never appears, so no message carries a field value.
    private static string Describe(Token token) => token.Kind switch
    {
        TokenKind.Keyword => token.Value,
        TokenKind.String => "string literal",
        TokenKind.Invalid when token.Text == "\"" => "string literal",
        TokenKind.EndOfInput => "end of program",
        _ => token.Text,
    };

    private static bool IsIn(Token token, IReadOnlySet<string> keywords) =>
        token.Kind == TokenKind.Keyword && keywords.Contains(token.Value);

    // A token a skipped simple statement stops at: every command keyword, supported or not, and every closer.
    private static bool IsSync(Token token) =>
        IsIn(token, Keywords.StatementStarters) || IsIn(token, Keywords.Closers);

    // A token no statement-level skip crosses, so the next section or block still parses.
    private static bool IsHardStop(Token token) =>
        token.Kind == TokenKind.EndOfInput
        || IsIn(token, Keywords.SectionTerminators)
        || IsIn(token, Keywords.SectionKeywords)
        || IsIn(token, Keywords.BlockStarters)
        || IsIn(token, Keywords.BlockEnds);

    private static bool IsIfCloser(Token token) =>
        token.IsKeyword("ELSE") || token.IsKeyword("ELSE-IF") || token.IsKeyword("END-IF") || token.IsKeyword("END");

    // '[' after an identifier opens a grid id and '.' a qualified id (grammar L173-182); the subset has neither.
    private static bool IsQualifier(Token token) => token.IsSymbol("[") || token.IsSymbol(".");

    // The section keywords and terminators an unsupported block may hold without counting as non-empty.
    private static bool IsSectionFrame(Token token) =>
        token.Kind == TokenKind.Keyword
        && token.Value is "BEFORE" or "END-BEFORE" or "AFTER" or "END-AFTER" or "CLICK" or "END-CLICK";

    // The keywords that turn DIALOG "text" into one of the dialog variants of grammar L365-381.
    private static bool IsDialogVariantKeyword(Token token) =>
        token.Kind == TokenKind.Keyword
        && token.Value is "TEXTINPUT" or "NUMERIC" or "YN" or "DBVALUES" or "DBVIEWS" or "DATABASES"
            or "DBVARIABLES" or "READ" or "WRITE" or "DATEFORMAT" or "TIMEFORMAT" or "DATETIMEFORMAT";

    private static bool IsSubsetFunction(string name) =>
        string.Equals(name, "YEARS", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "EPIWEEK", StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<T> Freeze<T>(List<T> items) =>
        items.Count == 0 ? Array.Empty<T>() : items.AsReadOnly();

    // LINQ OrderBy is stable, so findings on one line keep the order in which they were raised.
    private static List<SourceDiagnostic> SortByLine(IEnumerable<SourceDiagnostic> diagnostics) =>
        diagnostics.OrderBy(diagnostic => diagnostic.Line ?? 0).ToList();

    /// <summary>
    /// What stopped a construct from parsing: the offending token, whether it is an element the subset does not
    /// support (an operator, literal or function: messages M2 and M4) rather than misplaced syntax (M3), and the
    /// name the diagnostic gives it.
    /// </summary>
    private sealed record Problem(Token Token, bool Unsupported, string Command);

    /// <summary>The state of one <see cref="Parse"/> call; never shared between calls.</summary>
    private sealed class Session
    {
        private readonly IReadOnlyList<Token> _tokens;
        private readonly List<SourceDiagnostic> _diagnostics = [];
        private int _position;
        private int _ifDepth;
        private int _callDepth;

        public Session(IReadOnlyList<Token> tokens) => _tokens = tokens;

        private Token Current => TokenAt(_position);

        public ParsedProgram ParseProgram()
        {
            var fieldBlocks = new List<FieldBlock>();
            var locations = new List<BlockLocation>();
            while (Current.Kind != TokenKind.EndOfInput)
            {
                Token token = Current;
                if (token.IsKeyword("FIELD"))
                {
                    ParseFieldBlock(fieldBlocks, locations);
                }
                else if (IsIn(token, Keywords.BlockStarters))
                {
                    SkipUnsupportedBlock();
                }
                else
                {
                    WarnSyntax(token, token.Line);
                    Advance();
                    while (Current.Kind != TokenKind.EndOfInput && !IsIn(Current, Keywords.BlockStarters))
                    {
                        Advance();
                    }
                }
            }

            return new ParsedProgram(Freeze(fieldBlocks), Freeze(locations), Freeze(SortByLine(_diagnostics)));
        }

        // The list always ends with one EndOfInput token, and Advance never moves past it, so a look-ahead
        // beyond the end reads that token.
        private Token TokenAt(int index) => _tokens[Math.Min(index, _tokens.Count - 1)];

        private Token Peek() => TokenAt(_position + 1);

        private Token Advance()
        {
            Token token = Current;
            if (token.Kind != TokenKind.EndOfInput)
            {
                _position++;
            }

            return token;
        }

        // FIELD id { section } END-FIELD (grammar L627). Sections may come in any order, each at most once.
        private void ParseFieldBlock(List<FieldBlock> fieldBlocks, List<BlockLocation> locations)
        {
            Token fieldKeyword = Advance();
            Token header = Current;
            if (header.Kind != TokenKind.Identifier)
            {
                WarnSyntax(header, header.Line);
                SkipHeaderlessFieldBlock();
                return;
            }

            Advance();
            EventSection? before = null;
            EventSection? after = null;
            EventSection? click = null;
            var inSourceOrder = new List<EventSection>(3);
            while (true)
            {
                Token token = Current;
                if (IsIn(token, Keywords.SectionKeywords))
                {
                    EventSection? existing = token.Value switch
                    {
                        "BEFORE" => before,
                        "AFTER" => after,
                        _ => click,
                    };

                    if (existing is not null)
                    {
                        WarnSyntax(token, token.Line);
                        SkipRepeatedSection();
                        continue;
                    }

                    EventSection section = ParseSection();
                    switch (token.Value)
                    {
                        case "BEFORE":
                            before = section;
                            break;
                        case "AFTER":
                            after = section;
                            break;
                        default:
                            click = section;
                            break;
                    }

                    inSourceOrder.Add(section);
                }
                else if (token.IsKeyword("END-FIELD"))
                {
                    Advance();
                    break;
                }
                else if (token.Kind == TokenKind.EndOfInput
                         || IsIn(token, Keywords.BlockStarters)
                         || IsIn(token, Keywords.BlockEnds))
                {
                    // END-FIELD is missing: the block ends here and keeps the sections that parsed.
                    WarnSyntax(token, token.Line);
                    break;
                }
                else
                {
                    WarnSyntax(token, token.Line);
                    Advance();
                }
            }

            fieldBlocks.Add(new FieldBlock(header.Value, fieldKeyword.Line, before, after, click));
            foreach (EventSection section in inSourceOrder)
            {
                if (!section.IsEmpty)
                {
                    locations.Add(new BlockLocation(header.Value, section.Event, section.Line));
                }
            }
        }

        private void SkipHeaderlessFieldBlock()
        {
            while (Current.Kind != TokenKind.EndOfInput && !IsIn(Current, Keywords.BlockStarters))
            {
                if (Advance().IsKeyword("END-FIELD"))
                {
                    return;
                }
            }
        }

        // A second section of one kind is skipped whole, up to its own terminator, without running anything.
        private void SkipRepeatedSection()
        {
            string terminator = "END-" + Advance().Value;
            while (true)
            {
                Token token = Current;
                if (token.IsKeyword(terminator))
                {
                    Advance();
                    return;
                }

                if (IsHardStop(token))
                {
                    return;
                }

                Advance();
            }
        }

        // BEFORE stmts END-BEFORE, AFTER stmts END-AFTER or CLICK stmts END-CLICK (grammar L620-622).
        private EventSection ParseSection()
        {
            Token keyword = Advance();
            string terminator = "END-" + keyword.Value;
            bool isEmpty = Current.IsKeyword(terminator);
            int firstDiagnostic = _diagnostics.Count;
            IReadOnlyList<Statement> statements = Freeze(ParseStatements(insideIf: false));

            // Statements stop only at a hard stop, so the section ends at one of these.
            Token end = Current;
            if (end.IsKeyword(terminator))
            {
                Advance();
            }
            else if (IsIn(end, Keywords.SectionTerminators) && !end.IsKeyword("END-FIELD"))
            {
                // Another section's terminator closes this one: reported once and consumed.
                WarnSyntax(end, end.Line);
                Advance();
            }
            else
            {
                // The terminator is missing; END-FIELD, the next section or block, or the end follows.
                WarnSyntax(end, end.Line);
            }

            IReadOnlyList<SourceDiagnostic> warnings = Freeze(SortByLine(
                _diagnostics
                    .Skip(firstDiagnostic)
                    .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Warning)));

            return new EventSection(SectionEvent(keyword.Value), keyword.Line, statements, warnings, isEmpty);
        }

        // Page, Record, View, Form, DefineVariables and Sub blocks (grammar L624-640) are never run. The skip
        // crosses section terminators and stops at the block's own end, or before the next block.
        private void SkipUnsupportedBlock()
        {
            Token keyword = Advance();
            string end = "END-" + keyword.Value;
            if (keyword.Value is "PAGE" or "SUB" && Current.Kind == TokenKind.Identifier)
            {
                Advance();
            }

            bool hasContent = false;
            while (Current.Kind != TokenKind.EndOfInput && !IsIn(Current, Keywords.BlockStarters))
            {
                Token token = Advance();
                if (token.IsKeyword(end))
                {
                    break;
                }

                hasContent |= !IsSectionFrame(token);
            }

            if (hasContent)
            {
                Warn(keyword.Line, keyword.Value, UnsupportedBlockMessage(keyword.Value));
            }
        }

        // Statements until a hard stop, or, inside an IF body, until the IF's ELSE, ELSE-IF, END-IF or END.
        private List<Statement> ParseStatements(bool insideIf)
        {
            var statements = new List<Statement>();
            while (!IsHardStop(Current) && !(insideIf && IsIfCloser(Current)))
            {
                Statement? statement = ParseStatement();
                if (statement is not null)
                {
                    statements.Add(statement);
                }
            }

            return statements;
        }

        // Every path consumes at least the statement's first token, so the statement loop always progresses.
        private Statement? ParseStatement()
        {
            Token first = Current;
            if (first.Kind == TokenKind.Keyword)
            {
                switch (first.Value)
                {
                    case "IF":
                        return ParseIf();
                    case "ALWAYS":
                        Warn(first.Line, first.Value, UnsupportedCommandMessage(first.Value));
                        Advance();
                        SkipNested();
                        return null;
                    case "ENABLE":
                    case "DISABLE":
                    case "CLEAR":
                        return ParseFieldListStatement();
                    case "ASSIGN":
                        return ParseAssign();
                    case "DIALOG":
                        return ParseDialog();
                    case "GEOCODE":
                        return ParseGeocode();
                }

                if (IsIn(first, Keywords.StatementStarters))
                {
                    SkipUnsupportedStatement(first);
                    return null;
                }

                if (IsIn(first, Keywords.Closers))
                {
                    // ELSE, ELSE-IF, END-IF or END with no open IF: only that token is dropped.
                    WarnSyntax(first, first.Line);
                    Advance();
                    return null;
                }
            }
            else if (first.Kind == TokenKind.Identifier)
            {
                // A simple assignment (Age = 5, grammar L285) or an unknown command.
                SkipUnsupportedStatement(first);
                return null;
            }

            WarnSyntax(first, first.Line);
            Advance();
            SkipToSync();
            return null;
        }

        private void SkipUnsupportedStatement(Token first)
        {
            string command = Describe(first);
            Warn(first.Line, command, UnsupportedCommandMessage(command));
            Advance();
            SkipToSync();
        }

        // ENABLE, DISABLE or CLEAR over a whitespace-separated identifier list (grammar L168-171, L301, L423-425).
        private Statement? ParseFieldListStatement()
        {
            Token keyword = Advance();
            var fields = new List<string>();
            Problem? problem = null;
            while (Current.Kind == TokenKind.Identifier)
            {
                Token next = Peek();
                if (IsQualifier(next))
                {
                    problem = new Problem(next, false, Describe(next));
                    break;
                }

                // An identifier followed by '(' is a function call, which the statement-end check reports.
                if (next.IsSymbol("("))
                {
                    break;
                }

                fields.Add(Current.Value);
                Advance();
            }

            if (problem is null && fields.Count == 0)
            {
                problem = ProblemAt(_position);
            }

            if (problem is not null || !TryEndStatement(out problem))
            {
                return Fail(problem);
            }

            IReadOnlyList<string> names = Freeze(fields);
            return keyword.Value switch
            {
                "ENABLE" => new EnableStatement(names, keyword.Line),
                "DISABLE" => new DisableStatement(names, keyword.Line),
                _ => new ClearStatement(names, keyword.Line),
            };
        }

        // ASSIGN id = value (grammar L281, the expression restricted to one value).
        private Statement? ParseAssign()
        {
            Token keyword = Advance();
            if (!TryReadFieldName(out string? target, out Problem? problem)
                || !TryExpectSymbol("=", out problem)
                || !TryParseValue(out Expr? value, out problem)
                || !TryEndStatement(out problem))
            {
                return Fail(problem);
            }

            return new AssignStatement(target, value, keyword.Line);
        }

        // DIALOG "text" [TITLETEXT = "title"] (grammar L364, L383-385).
        private Statement? ParseDialog()
        {
            Token keyword = Advance();
            if (!TryReadString(out string? message, out Problem? problem))
            {
                return Fail(problem);
            }

            if (Current.Kind == TokenKind.Identifier || IsDialogVariantKeyword(Current))
            {
                // DIALOG "text" followed by a variable is one of the dialog variants (grammar L365-381).
                Warn(keyword.Line, keyword.Value, UnsupportedCommandMessage(keyword.Value));
                SkipToSync();
                return null;
            }

            string? title = null;
            if (Current.IsKeyword("TITLETEXT"))
            {
                Advance();
                if (!TryExpectSymbol("=", out problem) || !TryReadString(out title, out problem))
                {
                    return Fail(problem);
                }
            }

            if (!TryEndStatement(out problem))
            {
                return Fail(problem);
            }

            return new DialogStatement(message, title, keyword.Line);
        }

        // GEOCODE address, latitude, longitude (grammar L636). It parses, and the interpreter skips it.
        private Statement? ParseGeocode()
        {
            Token keyword = Advance();
            if (!TryReadFieldName(out string? address, out Problem? problem)
                || !TryExpectSymbol(",", out problem)
                || !TryReadFieldName(out string? latitude, out problem)
                || !TryExpectSymbol(",", out problem)
                || !TryReadFieldName(out string? longitude, out problem)
                || !TryEndStatement(out problem))
            {
                return Fail(problem);
            }

            _diagnostics.Add(new SourceDiagnostic(DiagnosticSeverity.Info, keyword.Line, keyword.Value, GeocodeMessage));
            return new GeocodeStatement(address, latitude, longitude, keyword.Line);
        }

        // IF cond THEN stmts [ELSE stmts] END-IF (grammar L434, L437). Every other IF form is skipped whole.
        private Statement? ParseIf()
        {
            int afterIf = _position + 1;
            Token ifToken = Advance();
            if (_ifDepth >= MaxNesting)
            {
                WarnSyntax(ifToken, ifToken.Line);
                SkipNested();
                return null;
            }

            if (!TryParseCondition(out Condition? condition, out Problem? problem))
            {
                Warn(
                    ifToken.Line,
                    problem.Command,
                    problem.Unsupported ? UnsupportedInIfMessage(problem.Command) : SyntaxMessage(problem.Command));
                _position = afterIf;
                SkipNested();
                return null;
            }

            _ifDepth++;
            try
            {
                return ParseIfBodies(condition, ifToken.Line);
            }
            finally
            {
                _ifDepth--;
            }
        }

        // The statements of each branch recover on their own; the IF itself runs only when END-IF closes it.
        private Statement? ParseIfBodies(Condition condition, int ifLine)
        {
            IReadOnlyList<Statement> thenBody = Freeze(ParseStatements(insideIf: true));
            Token closer = Current;
            if (closer.IsKeyword("END-IF"))
            {
                Advance();
                return new IfStatement(condition, thenBody, Array.Empty<Statement>(), ifLine);
            }

            if (!closer.IsKeyword("ELSE"))
            {
                return AbandonIf(closer, ifLine);
            }

            Advance();
            IReadOnlyList<Statement> elseBody = Freeze(ParseStatements(insideIf: true));
            closer = Current;
            if (closer.IsKeyword("END-IF"))
            {
                Advance();
                return new IfStatement(condition, thenBody, elseBody, ifLine);
            }

            if (closer.IsKeyword("ELSE"))
            {
                WarnSyntax(closer, ifLine);
                SkipNested();
                return null;
            }

            return AbandonIf(closer, ifLine);
        }

        // An IF that reached ELSE-IF, a bare END or a hard stop instead of END-IF. Warnings raised in its bodies
        // are kept; none of its statements run.
        private Statement? AbandonIf(Token closer, int ifLine)
        {
            if (closer.IsKeyword("ELSE-IF"))
            {
                // ELSE-IF leaves the depth unchanged, so the skip ends at the closer of this IF.
                Warn(ifLine, closer.Value, ElseIfMessage);
                SkipNested();
            }
            else if (closer.IsKeyword("END"))
            {
                // Grammar L435 and L438 close an IF with a bare END; the subset requires END-IF.
                Advance();
                Warn(ifLine, closer.Value, BareEndMessage);
            }
            else
            {
                // A hard stop: END-IF is missing, and the token is left for the section or block.
                WarnSyntax(closer, ifLine);
            }

            return null;
        }

        // cond := term { AND term }, term := [NOT] value = value, then THEN (grammar L490-497).
        private bool TryParseCondition(
            [NotNullWhen(true)] out Condition? condition,
            [NotNullWhen(false)] out Problem? problem)
        {
            condition = null;
            var terms = new List<Comparison>();
            while (true)
            {
                Token first = Current;
                bool negated = first.IsKeyword("NOT");
                if (negated)
                {
                    Advance();
                }

                if (!TryParseValue(out Expr? left, out problem)
                    || !TryExpectSymbol("=", out problem)
                    || !TryParseValue(out Expr? right, out problem))
                {
                    return false;
                }

                terms.Add(new Comparison(left, right, negated, first.Line));
                if (!Current.IsKeyword("AND"))
                {
                    break;
                }

                Advance();
            }

            if (!TryExpectKeyword("THEN", out problem))
            {
                return false;
            }

            condition = new Condition(Freeze(terms), terms[0].Line);
            return true;
        }

        // value := id | string | (.) | (-) | YEARS(value, value) | EPIWEEK(value [, number]) (grammar L525-529).
        private bool TryParseValue([NotNullWhen(true)] out Expr? value, [NotNullWhen(false)] out Problem? problem)
        {
            Token token = Current;
            value = token.Kind switch
            {
                TokenKind.String => new StringLiteral(token.Value, token.Line),
                TokenKind.BooleanLiteral when token.Text == "(.)" => new MissingLiteral(token.Line),
                TokenKind.BooleanLiteral when token.Text == "(-)" => new FalseLiteral(token.Line),
                _ => null,
            };

            if (value is not null)
            {
                Advance();
                problem = null;
                return true;
            }

            if (token.Kind == TokenKind.Identifier)
            {
                return TryParseIdentifierValue(out value, out problem);
            }

            problem = ProblemAt(_position);
            return false;
        }

        private bool TryParseIdentifierValue(
            [NotNullWhen(true)] out Expr? value,
            [NotNullWhen(false)] out Problem? problem)
        {
            value = null;
            Token name = Current;
            Token next = Peek();
            if (IsQualifier(next))
            {
                problem = new Problem(next, false, Describe(next));
                return false;
            }

            if (!next.IsSymbol("("))
            {
                Advance();
                value = new IdentifierRef(name.Value, name.Line);
                problem = null;
                return true;
            }

            if (!IsSubsetFunction(name.Value))
            {
                problem = ProblemAt(_position);
                return false;
            }

            if (_callDepth >= MaxNesting)
            {
                problem = new Problem(name, false, Describe(name));
                return false;
            }

            _callDepth++;
            try
            {
                Advance();
                Advance();
                return string.Equals(name.Value, "YEARS", StringComparison.OrdinalIgnoreCase)
                    ? TryParseYearsArguments(name, out value, out problem)
                    : TryParseEpiWeekArguments(name, out value, out problem);
            }
            finally
            {
                _callDepth--;
            }
        }

        // The arguments of YEARS(first, second), after the opening parenthesis.
        private bool TryParseYearsArguments(
            Token name,
            [NotNullWhen(true)] out Expr? value,
            [NotNullWhen(false)] out Problem? problem)
        {
            value = null;
            if (!TryParseValue(out Expr? first, out problem)
                || !TryExpectSymbol(",", out problem)
                || !TryParseValue(out Expr? second, out problem)
                || !TryExpectSymbol(")", out problem))
            {
                return false;
            }

            value = new YearsCall(first, second, name.Line);
            return true;
        }

        // The arguments of EPIWEEK(date [, number]), after the opening parenthesis. The optional first day of the
        // week is a number literal only: unary signs are unsupported, so it is never negative.
        private bool TryParseEpiWeekArguments(
            Token name,
            [NotNullWhen(true)] out Expr? value,
            [NotNullWhen(false)] out Problem? problem)
        {
            value = null;
            if (!TryParseValue(out Expr? date, out problem))
            {
                return false;
            }

            double? firstDay = null;
            if (Current.IsSymbol(","))
            {
                Advance();
                Token number = Current;
                if (number.Kind != TokenKind.Number)
                {
                    problem = ProblemAt(_position);
                    return false;
                }

                // Hexadecimal and suffixed literals (#1F, 2L) lex as numbers but have no double value here.
                if (!double.TryParse(number.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
                {
                    problem = new Problem(number, true, number.Text);
                    return false;
                }

                Advance();
                firstDay = parsed;
            }

            if (!TryExpectSymbol(")", out problem))
            {
                return false;
            }

            value = new EpiWeekCall(date, firstDay, name.Line);
            return true;
        }

        // A field name operand: an identifier that is not a grid or qualified id.
        private bool TryReadFieldName([NotNullWhen(true)] out string? name, [NotNullWhen(false)] out Problem? problem)
        {
            name = null;
            Token token = Current;
            if (token.Kind != TokenKind.Identifier)
            {
                problem = ProblemAt(_position);
                return false;
            }

            Token next = Peek();
            if (IsQualifier(next))
            {
                problem = new Problem(next, false, Describe(next));
                return false;
            }

            Advance();
            name = token.Value;
            problem = null;
            return true;
        }

        private bool TryReadString([NotNullWhen(true)] out string? text, [NotNullWhen(false)] out Problem? problem)
        {
            text = null;
            Token token = Current;
            if (token.Kind != TokenKind.String)
            {
                problem = ProblemAt(_position);
                return false;
            }

            Advance();
            text = token.Value;
            problem = null;
            return true;
        }

        private bool TryExpectSymbol(string symbol, [NotNullWhen(false)] out Problem? problem)
        {
            if (Current.IsSymbol(symbol))
            {
                Advance();
                problem = null;
                return true;
            }

            problem = ProblemAt(_position);
            return false;
        }

        private bool TryExpectKeyword(string keyword, [NotNullWhen(false)] out Problem? problem)
        {
            if (Current.IsKeyword(keyword))
            {
                Advance();
                problem = null;
                return true;
            }

            problem = ProblemAt(_position);
            return false;
        }

        // A supported statement ends where the next statement, a closer or a hard stop begins. Anything else
        // continues an operand the subset cannot express (ASSIGN X = "a" & "b"), so the statement is dropped.
        private bool TryEndStatement([NotNullWhen(false)] out Problem? problem)
        {
            if (IsSync(Current) || IsHardStop(Current))
            {
                problem = null;
                return true;
            }

            problem = ProblemAt(_position);
            return false;
        }

        // Classifies the token at index as an unsupported element (M2, M4) or misplaced syntax (M3).
        private Problem ProblemAt(int index)
        {
            Token token = TokenAt(index);
            string? command = token.Kind switch
            {
                TokenKind.Symbol when token.Value is "<>" or "<" or ">" or "<=" or ">=" or "&" or "+" or "-" or "*"
                    or "/" or "%" or "^" => token.Text,
                TokenKind.Keyword when token.Value is "OR" or "XOR" or "LIKE" or "MOD" => token.Value,
                TokenKind.Keyword when Keywords.FunctionKeywords.Contains(token.Value) => token.Value,
                TokenKind.BooleanLiteral when token.Text == "(+)" => token.Text,
                TokenKind.Number or TokenKind.Date or TokenKind.Time => token.Text,
                TokenKind.Identifier when TokenAt(index + 1).IsSymbol("(") && !IsSubsetFunction(token.Value) =>
                    token.Value.ToUpperInvariant(),
                _ => null,
            };

            return command is null
                ? new Problem(token, false, Describe(token))
                : new Problem(token, true, command);
        }

        // Reports a problem inside a supported simple statement on the offending token's line, then drops the
        // statement by skipping to the next statement, closer or hard stop. The tokens already read are past.
        private Statement? Fail(Problem problem)
        {
            Warn(
                problem.Token.Line,
                problem.Command,
                problem.Unsupported
                    ? UnsupportedInStatementMessage(problem.Command)
                    : SyntaxMessage(problem.Command));
            SkipToSync();
            return null;
        }

        private void SkipToSync()
        {
            while (!IsSync(Current) && !IsHardStop(Current))
            {
                Advance();
            }
        }

        // Skips an IF or ALWAYS construct whose opening keyword is already read: IF and ALWAYS open a level,
        // END-IF and a bare END each close one, ELSE and ELSE-IF leave the depth unchanged. The closer that
        // returns the depth to zero is consumed; an unclosed construct stops before the next hard stop.
        private void SkipNested()
        {
            int depth = 1;
            while (!IsHardStop(Current))
            {
                Token token = Advance();
                if (token.IsKeyword("IF") || token.IsKeyword("ALWAYS"))
                {
                    depth++;
                }
                else if ((token.IsKeyword("END-IF") || token.IsKeyword("END")) && --depth == 0)
                {
                    return;
                }
            }
        }

        private void Warn(int line, string command, string message) =>
            _diagnostics.Add(new SourceDiagnostic(DiagnosticSeverity.Warning, line, command, message));

        private void WarnSyntax(Token near, int line)
        {
            string description = Describe(near);
            Warn(line, description, SyntaxMessage(description));
        }
    }
}
