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
/// the next command keyword or construct closer, and a skipped <c>IF</c> or <c>ALWAYS</c> ends at the closer that
/// returns the nesting depth to its starting level. Statement-level skips stop before a section or block terminator.
/// An unsupported block is skipped through its matching <c>End-&lt;block&gt;</c>, even across nested block starters;
/// if unclosed, the skip stops at the next block starter or the end of input. Source lines are used only to report
/// diagnostics.
/// </para>
/// <para>
/// Nested <c>IF</c> statements and function calls use explicit stacks of open constructs rather than growing
/// the call stack. Each call parses with its own private state, so concurrent calls are safe and the result
/// depends only on the program text. No input makes <see cref="Parse"/> throw.
/// </para>
/// </remarks>
public static class Parser
{
    private const string BareEndMessage = "IF must end with END-IF; the IF statement was skipped.";
    private const string ElseIfMessage = "ELSE-IF is not supported; the IF statement was skipped.";

    /// <summary>Parses one check-code program.</summary>
    /// <param name="program">The program text (<c>metaViews.CheckCode</c>); null or blank is the empty program.</param>
    /// <returns>
    /// The field blocks that parsed, one index entry per accepted, explicitly declared section (including empty
    /// and comment-only sections), and every diagnostic, ordered by line.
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

    // Diagnostics can reach response bodies and logs, so name literals by kind rather than exposing their values.
    private static string Describe(Token token) => token.Kind switch
    {
        TokenKind.Keyword => token.Value,
        TokenKind.String => "string literal",
        TokenKind.Invalid when token.Text == "\"" => "string literal",
        TokenKind.Invalid when token.Text.StartsWith('\'') => "character literal",
        TokenKind.Number => "number literal",
        TokenKind.Date => "date literal",
        TokenKind.Time => "time literal",
        TokenKind.Url => "URL",
        TokenKind.File => "file path",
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

            CollectSkippedGeocodeDiagnostics();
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

        // A bracket qualifier may be lexed as a symbol or as a bracketed identifier; use its source spelling.
        private static string? QualifierText(Token token) =>
            token.IsSymbol(".") ? "." : token.Text.StartsWith('[') ? "[" : null;

        // FIELD id [BEFORE ...] [AFTER ...] [CLICK ...] END-FIELD (grammar L620–627).
        private void ParseFieldBlock(List<FieldBlock> fieldBlocks, List<BlockLocation> locations)
        {
            Token fieldKeyword = Advance();
            Token header = Current;
            if (header.Kind != TokenKind.Identifier)
            {
                WarnSyntax(header, header.Line);
                SkipMalformedFieldBlock();
                return;
            }

            Advance();
            Token suffix = Current;
            if (QualifierText(suffix) is { } qualifier)
            {
                Warn(suffix.Line, qualifier, SyntaxMessage(qualifier));
                SkipMalformedFieldBlock();
                return;
            }

            EventSection? before = null;
            EventSection? after = null;
            EventSection? click = null;
            var inSourceOrder = new List<EventSection>(3);
            int lastDeclaredOrder = 0;
            int warnedOpenerPosition = -1;
            while (true)
            {
                Token token = Current;
                if (IsIn(token, Keywords.SectionKeywords))
                {
                    int order = token.Value switch
                    {
                        "BEFORE" => 1,
                        "AFTER" => 2,
                        _ => 3,
                    };

                    if (order <= lastDeclaredOrder)
                    {
                        if (_position != warnedOpenerPosition)
                        {
                            WarnSyntax(token, token.Line);
                        }

                        SkipRejectedSection();
                        continue;
                    }

                    lastDeclaredOrder = order;
                    if (ParseSection() is not { } section)
                    {
                        // A missing terminator is reported at the next opener if that is where the section stopped.
                        // A mismatched terminator can instead be reported and consumed before reaching the opener.
                        if (IsIn(Current, Keywords.SectionKeywords) && _diagnostics[^1].Command == Current.Value)
                        {
                            warnedOpenerPosition = _position;
                        }

                        continue;
                    }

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
                    // Keep the diagnostics, but publish no sections from a field without END-FIELD.
                    WarnSyntax(token, token.Line);
                    return;
                }
                else
                {
                    WarnSyntax(token, token.Line);
                    SkipMalformedFieldBlock();
                    return;
                }
            }

            fieldBlocks.Add(new FieldBlock(header.Value, fieldKeyword.Line, before, after, click));
            foreach (EventSection section in inSourceOrder)
            {
                locations.Add(new BlockLocation(header.Value, section.Event, section.Line));
            }
        }

        private void SkipMalformedFieldBlock()
        {
            while (Current.Kind != TokenKind.EndOfInput && !IsIn(Current, Keywords.BlockStarters))
            {
                if (Advance().IsKeyword("END-FIELD"))
                {
                    return;
                }
            }
        }

        // Skip a duplicate or out-of-order section through its own terminator, or stop at the next boundary.
        private void SkipRejectedSection()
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
        private EventSection? ParseSection()
        {
            Token keyword = Advance();
            string terminator = "END-" + keyword.Value;
            bool isEmpty = Current.IsKeyword(terminator);
            int firstDiagnostic = _diagnostics.Count;
            List<Statement> statements = ParseStatements();

            // A different section's terminator is consumed once. Other boundaries belong to the caller.
            Token end = Current;
            if (!end.IsKeyword(terminator))
            {
                WarnSyntax(end, end.Line);
                if (IsIn(end, Keywords.SectionTerminators) && !end.IsKeyword("END-FIELD"))
                {
                    Advance();
                }

                return null;
            }

            Advance();
            IReadOnlyList<SourceDiagnostic> warnings = Freeze(SortByLine(
                _diagnostics
                    .Skip(firstDiagnostic)
                    .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Warning)));

            return new EventSection(SectionEvent(keyword.Value), keyword.Line, Freeze(statements), warnings, isEmpty);
        }

        private Dictionary<int, int>? _unsupportedBlockEnds;

        // Page, Record, View, Form, DefineVariables and Sub blocks (grammar L624-640) are never run. A matched
        // closer bounds the skip even across nested block starters; only an unclosed block stops at the next starter.
        private void SkipUnsupportedBlock()
        {
            int opener = _position;
            Token keyword = Advance();
            _unsupportedBlockEnds ??= MatchUnsupportedBlockEnds();
            bool hasCloser = _unsupportedBlockEnds.TryGetValue(opener, out int closer);
            int? missingIdentifierAt = null;
            if (keyword.Value is "PAGE" or "SUB")
            {
                if (Current.Kind == TokenKind.Identifier)
                {
                    Advance();
                }
                else
                {
                    missingIdentifierAt = _position;
                }
            }

            bool allowsSections = keyword.Value is "PAGE" or "RECORD" or "VIEW" or "FORM";
            bool hasContent = false;
            string? lastFrame = null;
            int? invalidFrameAt = null;
            while (hasCloser
                ? _position < closer
                : Current.Kind != TokenKind.EndOfInput && !IsIn(Current, Keywords.BlockStarters))
            {
                int tokenIndex = _position;
                Token token = Advance();
                if (token.Kind != TokenKind.Keyword
                    || token.Value is not ("BEFORE" or "END-BEFORE" or "AFTER" or "END-AFTER" or "CLICK" or "END-CLICK"))
                {
                    hasContent = true;
                }
                else if (!hasContent && invalidFrameAt is null)
                {
                    bool validFrame = allowsSections && (token.Value switch
                    {
                        "BEFORE" => lastFrame is null,
                        "END-BEFORE" => lastFrame is "BEFORE",
                        "AFTER" => lastFrame is null or "END-BEFORE",
                        "END-AFTER" => lastFrame is "AFTER",
                        _ => false,
                    });
                    if (!validFrame)
                    {
                        invalidFrameAt = tokenIndex;
                    }

                    lastFrame = token.Value;
                }
            }

            if (hasContent)
            {
                Warn(keyword.Line, keyword.Value, UnsupportedBlockMessage(keyword.Value));
            }
            else if (hasCloser && invalidFrameAt is null && lastFrame is ("BEFORE" or "AFTER"))
            {
                // A matched block closer cannot also close an open section. Without a match, the fallback
                // already diagnoses the boundary where the skip stopped.
                invalidFrameAt = _position;
            }

            if (missingIdentifierAt is int index)
            {
                Token offending = TokenAt(index);
                WarnSyntax(offending, offending.Line);
            }

            if (!hasContent && invalidFrameAt is int invalidIndex && invalidIndex != missingIdentifierAt)
            {
                Token offending = TokenAt(invalidIndex);
                WarnSyntax(offending, offending.Line);
            }

            if (hasCloser)
            {
                Advance();
            }
            else if (missingIdentifierAt != _position)
            {
                // A missing identifier and closer at the same token need just one syntax warning.
                WarnSyntax(Current, Current.Line);
            }
        }

        // Pair the latest opener of each kind in one pass, so nested blocks use their own closers and a series
        // of unterminated blocks doesn't cause repeated scans of the remaining input.
        private Dictionary<int, int> MatchUnsupportedBlockEnds()
        {
            var ends = new Dictionary<int, int>();
            var openers = new Dictionary<string, Stack<int>>(StringComparer.Ordinal);
            for (int i = 0; i < _tokens.Count; i++)
            {
                Token token = _tokens[i];
                if (IsIn(token, Keywords.BlockStarters) && !token.IsKeyword("FIELD"))
                {
                    if (!openers.TryGetValue(token.Value, out Stack<int>? ofKind))
                    {
                        ofKind = new Stack<int>();
                        openers.Add(token.Value, ofKind);
                    }

                    ofKind.Push(i);
                }
                else if (IsIn(token, Keywords.BlockEnds)
                         && openers.TryGetValue(token.Value[4..], out Stack<int>? matching)
                         && matching.TryPop(out int opener))
                {
                    ends.Add(opener, i);
                }
            }

            return ends;
        }

        private sealed class IfFrame(Condition condition, int line, int thenStart)
        {
            public Condition Condition { get; } = condition;
            public int Line { get; } = line;
            public int BranchStart { get; private set; } = thenStart;
            public bool EmptyThen { get; private set; }
            public List<Statement> Then { get; } = [];
            public List<Statement>? Else { get; private set; }
            public List<Statement> Body => Else ?? Then;

            public void BeginElse(int position, bool emptyThen)
            {
                EmptyThen = emptyThen;
                BranchStart = position;
                Else = [];
            }
        }

        // A hard stop closes every open IF for recovery, but remains unconsumed for the enclosing section.
        private List<Statement> ParseStatements()
        {
            var statements = new List<Statement>();
            var open = new Stack<IfFrame>();
            while (true)
            {
                Token token = Current;
                bool hardStop = IsHardStop(token);
                open.TryPeek(out IfFrame? frame);
                Statement? statement;
                if (frame is not null && (hardStop || IsIfCloser(token)))
                {
                    if (frame.Else is null && token.IsKeyword("ELSE"))
                    {
                        bool emptyThen = _position == frame.BranchStart;
                        if (emptyThen)
                        {
                            WarnSyntax(token, frame.Line);
                        }

                        Advance();
                        frame.BeginElse(_position, emptyThen);
                        continue;
                    }

                    open.Pop();
                    statement = FinishIf(frame, token);
                    open.TryPeek(out frame);
                }
                else if (hardStop)
                {
                    return statements;
                }
                else if (token.IsKeyword("IF"))
                {
                    if (ParseIfHeader() is { } header)
                    {
                        open.Push(header);
                    }

                    continue;
                }
                else
                {
                    statement = ParseStatement();
                }

                if (statement is not null)
                {
                    (frame?.Body ?? statements).Add(statement);
                }
            }
        }

        // Every path consumes at least the statement's first token, so the statement loop always progresses.
        private Statement? ParseStatement()
        {
            Token first = Current;
            if (first.Kind == TokenKind.Keyword)
            {
                switch (first.Value)
                {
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
            SkipUnsupportedCommandModifiers(first);
            SkipToSync();
        }

        // Consume clause keywords before synchronising or interpreting block depth (grammar L290-293, L392-400).
        private void SkipUnsupportedCommandModifiers(Token command)
        {
            if (command.IsKeyword("AUTOSEARCH") && SkipAutoSearchIdentifierList())
            {
                if (Current.IsKeyword("DISPLAYLIST"))
                {
                    Advance();
                    if (!SkipAutoSearchIdentifierList())
                    {
                        return;
                    }
                }

                // A bare END paired with this ALWAYS makes it a separate block, not an AUTOSEARCH modifier.
                if (Current.IsKeyword("ALWAYS") && !(_matchedAlwaysOpeners ??= MatchAlwaysBlocks()).Contains(_position))
                {
                    Advance();
                }
            }
            else if (command.IsKeyword("EXECUTE")
                     && (Current.IsKeyword("WAITFOREXIT") || Current.IsKeyword("NOWAITFOREXIT")))
            {
                Advance();
            }
        }

        private HashSet<int>? _matchedAlwaysOpeners;

        // Pair each bare END with its innermost opener in one pass. END-IF closes only an IF and leaves any
        // intervening ALWAYS candidates unmatched, so an AUTOSEARCH modifier cannot take the IF's closer.
        private HashSet<int> MatchAlwaysBlocks()
        {
            var matched = new HashSet<int>();
            var openers = new Stack<int>();
            for (int index = 0; index < _tokens.Count; index++)
            {
                Token token = _tokens[index];
                if (IsHardStop(token))
                {
                    openers.Clear();
                }
                else if (token.IsKeyword("IF") || token.IsKeyword("ALWAYS"))
                {
                    openers.Push(index);
                }
                else if (token.IsKeyword("END-IF"))
                {
                    while (openers.TryPop(out int opener))
                    {
                        if (_tokens[opener].IsKeyword("IF"))
                        {
                            break;
                        }
                    }
                }
                else if (token.IsKeyword("END") && openers.TryPop(out int closedOpener)
                         && _tokens[closedOpener].IsKeyword("ALWAYS"))
                {
                    matched.Add(closedOpener);
                }
            }

            return matched;
        }

        // IdentifierList includes bracketed identifiers and GridFieldId (grammar L168-179).
        private bool SkipAutoSearchIdentifierList()
        {
            int start = _position;
            while (Current.Kind == TokenKind.Identifier)
            {
                if (MatchOptionalGridIndex(_position + 1) is not int next)
                {
                    break;
                }

                // Do not take the leading identifier of a following simple assignment or qualified name.
                Token afterIdentifier = TokenAt(next);
                if (afterIdentifier.IsSymbol("=") || afterIdentifier.IsSymbol("."))
                {
                    break;
                }

                _position = next;
            }

            return _position != start;
        }

        // ENABLE, DISABLE or CLEAR over a whitespace-separated identifier list (grammar L168-171, L301, L423-425).
        private Statement? ParseFieldListStatement()
        {
            Token keyword = Advance();
            var fields = new List<string>();
            Problem? problem = null;
            while (Current.Kind == TokenKind.Identifier)
            {
                // Only a nonempty list can end before a simple assignment. Otherwise, ENABLE X = 1 is malformed.
                if (fields.Count > 0 && IsSimpleAssignmentStart(_position))
                {
                    break;
                }

                Token next = Peek();
                if (IsQualifier(next))
                {
                    problem = new Problem(next, false, Describe(next));
                    break;
                }

                // A parenthesized argument is not part of a field list. If the list is empty, report the call below.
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

            if ((Current.Kind == TokenKind.Identifier && !IsSimpleAssignmentStart(_position))
                || IsDialogVariantKeyword(Current))
            {
                // An identifier can start a dialog variant unless it is the target of a separate simple assignment.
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

        private readonly HashSet<int> _reportedGeocodes = [];

        // GEOCODE address, latitude, longitude (grammar L636). It parses, and the interpreter skips it.
        private Statement? ParseGeocode()
        {
            int index = _position;
            Token keyword = Advance();
            if (!TryReadGeocodeOperands(
                    out string? address, out string? latitude, out string? longitude, out Problem? problem))
            {
                return Fail(problem);
            }

            if (_reportedGeocodes.Add(index))
            {
                _diagnostics.Add(GeocodeSkipDiagnostic.Create(keyword.Line));
            }

            return new GeocodeStatement(address, latitude, longitude, keyword.Line);
        }

        private bool TryReadGeocodeOperands(
            [NotNullWhen(true)] out string? address,
            [NotNullWhen(true)] out string? latitude,
            [NotNullWhen(true)] out string? longitude,
            [NotNullWhen(false)] out Problem? problem)
        {
            latitude = null;
            longitude = null;
            return TryReadFieldName(out address, out problem)
                && TryExpectSymbol(",", out problem)
                && TryReadFieldName(out latitude, out problem)
                && TryExpectSymbol(",", out problem)
                && TryReadFieldName(out longitude, out problem)
                && TryEndStatement(out problem);
        }

        // Recovery can bypass a complete GEOCODE statement. Probe its syntax without running recovery or building a node.
        private void CollectSkippedGeocodeDiagnostics()
        {
            int savedPosition = _position;
            for (int index = 0; index < _tokens.Count; index++)
            {
                Token keyword = _tokens[index];
                if (!keyword.IsKeyword(GeocodeSkipDiagnostic.Keyword) || _reportedGeocodes.Contains(index))
                {
                    continue;
                }

                _position = index;
                Advance();
                bool valid = TryReadGeocodeOperands(out _, out _, out _, out _);
                _position = savedPosition;
                if (valid)
                {
                    _diagnostics.Add(GeocodeSkipDiagnostic.Create(keyword.Line));
                }
            }
        }

        // IF cond THEN stmts [ELSE stmts] END-IF (grammar L434, L437). Every other IF form is skipped whole.
        private IfFrame? ParseIfHeader()
        {
            Token ifToken = Advance();
            int afterIf = _position;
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

            return new IfFrame(condition, ifToken.Line, _position);
        }

        private Statement? FinishIf(IfFrame frame, Token closer)
        {
            if (closer.IsKeyword("END-IF"))
            {
                // Each present branch needs source statements, even if recovery drops them all.
                bool emptyBranch = _position == frame.BranchStart;
                if (emptyBranch && !frame.EmptyThen)
                {
                    WarnSyntax(closer, frame.Line);
                }

                Advance();
                return emptyBranch || frame.EmptyThen
                    ? null
                    : new IfStatement(frame.Condition, Freeze(frame.Then),
                        frame.Else is { } otherwise ? Freeze(otherwise) : Array.Empty<Statement>(), frame.Line);
            }

            if (closer.IsKeyword("ELSE"))
            {
                WarnSyntax(closer, frame.Line);
                SkipNested();
                return null;
            }

            return AbandonIf(closer, frame.Line);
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
            value = null;
            Stack<(Token Name, Expr? First)>? calls = null;
            while (true)
            {
                Token token = Current;
                Expr? parsed;
                if (token.Kind == TokenKind.Identifier)
                {
                    Token next = Peek();
                    if (IsQualifier(next))
                    {
                        problem = new Problem(next, false, Describe(next));
                        return false;
                    }

                    if (next.IsSymbol("("))
                    {
                        if (!IsSubsetFunction(token.Value))
                        {
                            problem = ProblemAt(_position);
                            return false;
                        }

                        Advance();
                        Advance();
                        (calls ??= new()).Push((token, null));
                        continue;
                    }

                    parsed = new IdentifierRef(token.Value, token.Line);
                }
                else
                {
                    parsed = token.Kind switch
                    {
                        TokenKind.String => new StringLiteral(token.Value, token.Line),
                        TokenKind.BooleanLiteral when token.Text == "(.)" => new MissingLiteral(token.Line),
                        TokenKind.BooleanLiteral when token.Text == "(-)" => new FalseLiteral(token.Line),
                        _ => null,
                    };
                    if (parsed is null)
                    {
                        // A parenthesized grammar value is outside the supported subset.
                        problem = token.IsSymbol("(") ? new Problem(token, true, token.Text) : ProblemAt(_position);
                        return false;
                    }
                }

                Advance();
                // Reduce completed arguments into their calls, pausing only to read a YEARS second argument.
                while (true)
                {
                    if (calls is null || !calls.TryPop(out var call))
                    {
                        value = parsed;
                        problem = null;
                        return true;
                    }

                    if (string.Equals(call.Name.Value, "EPIWEEK", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!TryParseEpiWeekArguments(call.Name, parsed, out parsed, out problem))
                        {
                            return false;
                        }
                    }
                    else if (call.First is null)
                    {
                        if (!TryExpectSymbol(",", out problem))
                        {
                            return false;
                        }

                        calls.Push((call.Name, parsed));
                        break;
                    }
                    else
                    {
                        if (!TryExpectSymbol(")", out problem))
                        {
                            return false;
                        }

                        parsed = new YearsCall(call.First, parsed, call.Name.Line);
                    }
                }
            }
        }

        // The tail of EPIWEEK(date [, number]), after the date argument. The optional first day of the week is a
        // number literal only: unary signs are unsupported, so it is never negative.
        private bool TryParseEpiWeekArguments(
            Token name,
            Expr date,
            [NotNullWhen(true)] out Expr? value,
            [NotNullWhen(false)] out Problem? problem)
        {
            value = null;
            double? firstDay = null;
            if (Current.IsSymbol(","))
            {
                Advance();
                Token number = Current;
                if (number.Kind != TokenKind.Number || !TryDecodeNumber(number.Value, out double parsed))
                {
                    problem = ProblemAt(_position);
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

            static bool TryDecodeNumber(ReadOnlySpan<char> text, out double decoded)
            {
                // The lexer validates the literal shape. Overflow to infinity is valid here: EPIWEEK
                // keeps Sunday as the first day when its argument is non-finite.
                if (text.Length > 1 && text[0] == '#')
                {
                    decoded = 0;
                    foreach (char character in text[1..])
                    {
                        int digit = character switch
                        {
                            >= '0' and <= '9' => character - '0',
                            >= 'A' and <= 'F' => character - 'A' + 10,
                            >= 'a' and <= 'f' => character - 'a' + 10,
                            _ => -1,
                        };
                        if (digit < 0)
                        {
                            return false;
                        }

                        decoded = decoded * 16 + digit;
                    }

                    return true;
                }

                // The lexer has already validated any U, L, UL or LU suffix on the decimal form.
                int end = text.Length;
                while (end > 0 && text[end - 1] is 'u' or 'U' or 'l' or 'L')
                {
                    end--;
                }

                return double.TryParse(text[..end], NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent,
                    CultureInfo.InvariantCulture, out decoded);
            }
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

        // After complete operands, an identifier starts a separate statement even if followed by '('.
        private bool TryEndStatement([NotNullWhen(false)] out Problem? problem)
        {
            Token token = Current;
            if (IsSync(token) || IsHardStop(token) || token.Kind == TokenKind.Identifier)
            {
                // The lexer can read a malformed grid qualifier such as [B] as one bracketed identifier.
                if (token.Kind == TokenKind.Identifier && QualifierText(token) is { } qualifier
                    && !IsSimpleAssignmentStart(_position))
                {
                    problem = new Problem(token, false, qualifier);
                    return false;
                }

                problem = null;
                return true;
            }

            problem = ProblemAt(_position);
            return false;
        }

        // Look past a qualified target without consuming it; these assignments are skipped, not executed.
        private bool IsSimpleAssignmentStart(int index)
        {
            if (TokenAt(index).Kind != TokenKind.Identifier)
            {
                return false;
            }

            int next = index + 1;
            while (TokenAt(next).IsSymbol(".") && TokenAt(next + 1).Kind == TokenKind.Identifier)
            {
                next += 2;
            }

            return MatchOptionalGridIndex(next) is int end && TokenAt(end).IsSymbol("=");
        }

        // GridFieldId suffix (grammar L177-179). Check the opener's source text because the lexer can mark '['
        // before a hexadecimal index as invalid. Return index if absent, null if malformed, or the index after ']'.
        private int? MatchOptionalGridIndex(int index)
        {
            if (TokenAt(index).Text != "[")
            {
                return index;
            }

            return TokenAt(index + 1).Kind == TokenKind.Number
                && TokenAt(index + 2).IsSymbol(",")
                && TokenAt(index + 3).Kind is (TokenKind.Identifier or TokenKind.Number or TokenKind.String)
                && TokenAt(index + 4).IsSymbol("]")
                ? index + 5
                : null;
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
                TokenKind.Number or TokenKind.Date or TokenKind.Time or TokenKind.Url or TokenKind.File => Describe(token),
                TokenKind.Invalid when token.Text.Length == 3 && token.Text.StartsWith('\'') => Describe(token),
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
                SkipUnsupportedCommandModifiers(token);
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
