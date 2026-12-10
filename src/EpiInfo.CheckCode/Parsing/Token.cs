using System.Collections.Immutable;
using System.Collections.ObjectModel;

namespace EpiInfo.CheckCode.Parsing;

/// <summary>
/// The kinds of token the check-code lexer produces, following the terminals of
/// <c>Epi.Core.EnterInterpreter/grammar/EpiInfo.Enter.Grammar.grm</c> (L5-51).
/// </summary>
public enum TokenKind
{
    /// <summary>A reserved word of <see cref="Keywords.Reserved"/>, including the hyphenated forms such as <c>END-IF</c>.</summary>
    Keyword,

    /// <summary>A plain identifier, or the bracketed form <c>[My Field]</c> (grammar L30).</summary>
    Identifier,

    /// <summary>A double-quoted string literal (grammar L24).</summary>
    String,

    /// <summary>
    /// A real, decimal or hexadecimal literal (grammar L34-39). The parser accepts it only as the optional
    /// second argument of <c>EPIWEEK</c>; other uses are reported as unsupported.
    /// </summary>
    Number,

    /// <summary>A date literal such as <c>12-31-2012</c> (grammar L44); recognised only so that it can be reported.</summary>
    Date,

    /// <summary>A time literal such as <c>13:45</c> (grammar L45); recognised only so that it can be reported.</summary>
    Time,

    /// <summary>One of the literals <c>(+)</c>, <c>(-)</c> and <c>(.)</c> (grammar <c>Boolean</c>, L42).</summary>
    BooleanLiteral,

    /// <summary>An operator or punctuation symbol such as <c>=</c>, <c>&lt;&gt;</c>, <c>(</c> or <c>,</c>.</summary>
    Symbol,

    /// <summary>Text that forms no valid token, such as an unterminated string or comment, or a stray character.</summary>
    Invalid,

    /// <summary>The single token that ends every token list.</summary>
    EndOfInput,

    /// <summary>A URL (grammar L26), recognised only for reporting; diagnostics never echo its contents.</summary>
    Url,

    /// <summary>A file path (grammar L25), recognised only for reporting; diagnostics never echo its contents.</summary>
    File,
}

/// <summary>One token of a check-code program.</summary>
/// <param name="Kind">The kind of the token.</param>
/// <param name="Text">The exact source text of the token; empty for <see cref="TokenKind.EndOfInput"/>.</param>
/// <param name="Value">
/// The normalised value of the token:
/// for a <see cref="TokenKind.Keyword"/>, its canonical upper-invariant spelling (<c>END-IF</c>, <c>ELSE-IF</c>,
/// <c>END-BEFORE</c>, <c>SET-NOT-REQUIRED</c>);
/// for an <see cref="TokenKind.Identifier"/>, the name without brackets (the bracketed form gives its trimmed inner
/// text, so <c>[My Field]</c> gives <c>My Field</c>);
/// for a <see cref="TokenKind.String"/>, the content without the quotes (the grammar defines no escapes);
/// for every other kind, the same as <paramref name="Text"/>.
/// </param>
/// <param name="Line">The 1-based line, in the program text, of the token's first character.</param>
public sealed record Token(TokenKind Kind, string Text, string Value, int Line)
{
    /// <summary>True when this token is the keyword whose canonical spelling is <paramref name="canonical"/>.</summary>
    /// <param name="canonical">The canonical upper-case keyword, for example <c>END-IF</c>; compared ordinally.</param>
    public bool IsKeyword(string canonical) =>
        Kind == TokenKind.Keyword && string.Equals(Value, canonical, StringComparison.Ordinal);

    /// <summary>True when this token is the symbol <paramref name="symbol"/>, for example <c>=</c>; compared ordinally.</summary>
    /// <param name="symbol">The symbol text.</param>
    public bool IsSymbol(string symbol) =>
        Kind == TokenKind.Symbol && string.Equals(Value, symbol, StringComparison.Ordinal);
}

/// <summary>
/// The reserved words of the check-code language and the subsets the parser synchronises and stops on, taken from
/// <c>Epi.Core.EnterInterpreter/grammar/EpiInfo.Enter.Grammar.grm</c>. Every set holds canonical upper-case
/// spellings, matches ignoring case (the grammar is not case sensitive, L5) and is read-only after the type
/// initialiser runs, so the sets are safe to share across threads.
/// </summary>
/// <remarks>
/// <para>
/// Keywords must be reserved because <c>&lt;IdentifierList&gt;</c> is whitespace-separated with no commas
/// (L168-171): in <c>ENABLE A HIDE B</c> the identifier list has to end at <c>HIDE</c>, which only a reserved
/// <c>HIDE</c> makes decidable.
/// </para>
/// <para>
/// <c>YEARS</c> and <c>EPIWEEK</c> are deliberately not keywords. The grammar's <c>&lt;FunctionCall&gt;</c> is
/// <c>&lt;Qualified ID&gt; '(' ... ')'</c> (L259), so function names lex as identifiers and the parser matches
/// them ignoring case. Only the keyword-named functions of L254 and L260 are reserved (<see cref="FunctionKeywords"/>).
/// </para>
/// <para>
/// No seeded field name collides with <see cref="Reserved"/>: none of the 155 <c>metaFields</c> names in
/// <c>testdata/sql/03_forms.sql</c> equals a reserved word ignoring case.
/// </para>
/// </remarks>
public static class Keywords
{
    /// <summary>
    /// Every command keyword that starts a grammar <c>&lt;Statement&gt;</c> (L76-142), supported or not. The parser
    /// synchronises on these after an unsupported or malformed statement. <c>DEFINE</c> starts only declarations
    /// inside <c>DefineVariables</c> (L338-343, L613-624), so it is reserved but not a statement starter.
    /// </summary>
    public static IReadOnlySet<string> StatementStarters { get; } = Create(
        "ALWAYS", "ASSIGN", "LET", "AUTOSEARCH", "BEEP", "CALL", "CLEAR", "COMMANDLINE", "DIALOG",
        "DISABLE", "ENABLE", "NEWRECORD", "EXECUTE", "EXIT", "FILEDIALOG", "GEOCODE", "IOCODE", "GETPATH", "GOTO",
        "GOTOPAGE", "GOTOFORM", "HELP", "HIDE", "HIGHLIGHT", "UNHIGHLIGHT", "IF", "QUIT", "UNDEFINE", "UNHIDE",
        "WAITFOR", "WAITFOREXIT", "WAITFORFILEEXISTS", "SET-REQUIRED", "SET-NOT-REQUIRED", "SAVE-RECORD");

    /// <summary>
    /// The tokens that continue or close a construct (L434-444, L275, L620-627). <c>END-IF</c> and a bare <c>END</c>
    /// each close one <c>IF</c> or <c>ALWAYS</c> level; <c>ELSE</c> and <c>ELSE-IF</c> leave the depth unchanged.
    /// </summary>
    public static IReadOnlySet<string> Closers { get; } = Create(
        "ELSE", "ELSE-IF", "END-IF", "END", "END-BEFORE", "END-AFTER", "END-CLICK", "END-FIELD");

    /// <summary>
    /// The terminators of a field block and its sections (L620-627); a statement-level skip never crosses one.
    /// </summary>
    public static IReadOnlySet<string> SectionTerminators { get; } = Create(
        "END-BEFORE", "END-AFTER", "END-CLICK", "END-FIELD");

    /// <summary>
    /// The section keywords of a field block (L620-622). The parser stops on them so that a section with a missing
    /// terminator ends at the next section.
    /// </summary>
    public static IReadOnlySet<string> SectionKeywords { get; } = Create("BEFORE", "AFTER", "CLICK");

    /// <summary>The keywords that open a check-code block (L624-640).</summary>
    public static IReadOnlySet<string> BlockStarters { get; } = Create(
        "FIELD", "PAGE", "RECORD", "VIEW", "FORM", "DEFINEVARIABLES", "SUB");

    /// <summary>The keywords that close the blocks other than <c>FIELD</c> (L624-640).</summary>
    public static IReadOnlySet<string> BlockEnds { get; } = Create(
        "END-PAGE", "END-RECORD", "END-VIEW", "END-FORM", "END-DEFINEVARIABLES", "END-SUB");

    /// <summary>
    /// The grammar's keyword-named functions (L254, L260). They are reserved words, and the parser reports them as
    /// unsupported functions.
    /// </summary>
    public static IReadOnlySet<string> FunctionKeywords { get; } = Create(
        "FORMAT", "SYSBARCODE", "SYSLATITUDE", "SYSLONGITUDE", "SYSALTITUDE", "SYSTEMTIME", "SYSTEMDATE",
        "RECORDCOUNT");

    /// <summary>
    /// Every reserved word: the union of the sets above plus the grammar's operator, clause and option keywords.
    /// An unbracketed word in this set lexes as a <see cref="TokenKind.Keyword"/>; a valid bracketed name, such as
    /// <c>[Hide]</c>, lexes as a <see cref="TokenKind.Identifier"/> instead.
    /// </summary>
    public static IReadOnlySet<string> Reserved { get; } = CreateReserved();

    /// <summary>
    /// The immutable list of reserved words that contain <c>-</c>, longest first, so that the lexer tries
    /// <c>SET-NOT-REQUIRED</c> before <c>SET-REQUIRED</c>. Words of equal length are ordered ordinally.
    /// </summary>
    public static IReadOnlyList<string> Hyphenated { get; } = Reserved
        .Where(word => word.Contains('-', StringComparison.Ordinal))
        .OrderByDescending(word => word.Length)
        .ThenBy(word => word, StringComparer.Ordinal)
        .ToImmutableArray();

    private static IReadOnlySet<string> CreateReserved()
    {
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "THEN", "AND", "OR", "XOR", "NOT", "LIKE", "MOD", "TITLETEXT", "EXCEPT", "TEXTINPUT", "NUMERIC", "YN",
            "DBVALUES", "DBVIEWS", "DATABASES", "DBVARIABLES", "READ", "WRITE", "DATEFORMAT", "TIMEFORMAT",
            "DATETIMEFORMAT", "FORMAT", "NOWAITFOREXIT", "STANDARD", "GLOBAL", "PERMANENT", "DLLOBJECT", "NETOBJECT",
            "GROUPVAR", "DISPLAYLIST", "PGMNAME", "VIEWNAME", "SYSBARCODE", "SYSLATITUDE", "SYSLONGITUDE",
            "SYSALTITUDE", "SYSTEMTIME", "SYSTEMDATE", "RECORDCOUNT", "BEFORE", "AFTER", "CLICK", "DEFINE",
        };

        foreach (IReadOnlySet<string> subset in new[]
                 {
                     StatementStarters, Closers, SectionTerminators, SectionKeywords, BlockStarters, BlockEnds,
                     FunctionKeywords,
                 })
        {
            reserved.UnionWith(subset);
        }

        return new ReadOnlySet<string>(reserved);
    }

    // The wrapper keeps callers from casting the shared set back to HashSet<string> and changing it.
    private static IReadOnlySet<string> Create(params string[] words) =>
        new ReadOnlySet<string>(new HashSet<string>(words, StringComparer.OrdinalIgnoreCase));
}
