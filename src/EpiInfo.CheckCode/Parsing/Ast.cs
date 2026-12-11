using EpiInfo.Domain.Contracts;

namespace EpiInfo.CheckCode.Parsing;

// The syntax tree of the check-code subset. Nodes take read-only snapshots of their input lists and expose them
// through get-only properties, so a tree can be shared by concurrent runs. Evaluation state lives outside the tree.
//
// Record equality compares IReadOnlyList<T> members by reference, not element by element, so two nodes parsed
// from the same text are not equal as wholes. Compare their members instead.

internal static class SyntaxCollection
{
    internal static IReadOnlyList<T> Snapshot<T>(IReadOnlyList<T> source, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(source, parameterName);
        return source.Count == 0 ? Array.Empty<T>() : Array.AsReadOnly(source.ToArray());
    }
}

/// <summary>
/// A parse finding that does not yet name its form, so a parsed (and cached) tree never depends on the form it is
/// run for. <see cref="ToDiagnostic"/> attaches the form when the finding is returned.
/// </summary>
/// <param name="Severity">
/// <see cref="DiagnosticSeverity.Warning"/> for unsupported syntax, <see cref="DiagnosticSeverity.Info"/> for a
/// skipped <c>GEOCODE</c>.
/// </param>
/// <param name="Line">The 1-based line in the program text, or null when no source line applies.</param>
/// <param name="Command">The command, function or token concerned.</param>
/// <param name="Message">A fixed sentence naming the construct; it never holds a field value.</param>
public sealed record SourceDiagnostic(DiagnosticSeverity Severity, int? Line, string Command, string Message)
{
    /// <summary>Returns this finding as the wire <see cref="Diagnostic"/> of <paramref name="form"/>.</summary>
    /// <param name="form">The form name (<c>metaViews.Name</c>).</param>
    /// <exception cref="ArgumentNullException"><paramref name="form"/> is null.</exception>
    public Diagnostic ToDiagnostic(string form)
    {
        ArgumentNullException.ThrowIfNull(form);
        return new Diagnostic(Severity, form, Line, Command, Message);
    }
}

/// <summary>
/// A value of the subset: grammar <c>&lt;Value&gt;</c> (L525-529) restricted to an identifier, a string, the
/// <c>(.)</c> and <c>(-)</c> literals, and the <c>YEARS</c> and <c>EPIWEEK</c> calls.
/// </summary>
/// <remarks>
/// The <c>(+)</c> literal, numbers outside the second argument of <c>EPIWEEK</c>, date and time literals,
/// operators and every other function have no node: the parser diagnoses them and they never reach the tree.
/// </remarks>
/// <param name="Line">The 1-based line of the value's first token.</param>
public abstract record Expr(int Line);

/// <summary>A field reference: grammar <c>&lt;Qualified ID&gt; ::= Identifier</c> (L173, terminal L30).</summary>
/// <param name="Name">
/// The identifier as written, without the brackets of the bracketed form. The evaluator resolves it to the stored
/// field name ignoring case.
/// </param>
/// <param name="Line">The identifier's line.</param>
public sealed record IdentifierRef(string Name, int Line) : Expr(Line);

/// <summary>A string literal: terminal <c>String</c> (L24).</summary>
/// <param name="Value">The text between the quotes, without the quotes.</param>
/// <param name="Line">The literal's line.</param>
public sealed record StringLiteral(string Value, int Line) : Expr(Line);

/// <summary>The <c>(.)</c> literal of terminal <c>Boolean</c> (L42): a missing value, evaluated as null.</summary>
/// <param name="Line">The literal's line.</param>
public sealed record MissingLiteral(int Line) : Expr(Line);

/// <summary>The <c>(-)</c> literal of terminal <c>Boolean</c> (L42): unchecked, evaluated as false.</summary>
/// <param name="Line">The literal's line.</param>
public sealed record FalseLiteral(int Line) : Expr(Line);

/// <summary><c>YEARS(first, second)</c>: a function call (grammar L259) of the subset.</summary>
/// <param name="First">The first argument; the result is negated when it is the later date.</param>
/// <param name="Second">The second argument.</param>
/// <param name="Line">The line of the function name.</param>
public sealed record YearsCall(Expr First, Expr Second, int Line) : Expr(Line);

/// <summary><c>EPIWEEK(date [, n])</c>: a function call (grammar L259) of the subset.</summary>
/// <param name="Date">The date argument.</param>
/// <param name="SecondArgument">
/// The optional number literal that sets the first day of the week, parsed with the invariant culture, or null
/// when it is absent.
/// </param>
/// <param name="Line">The line of the function name.</param>
public sealed record EpiWeekCall(Expr Date, double? SecondArgument, int Line) : Expr(Line);

/// <summary>
/// One term of a condition, <c>[NOT] value = value</c>: grammar <c>&lt;Not Exp&gt;</c> (L493-494) over the
/// <c>'='</c> branch of <c>&lt;Compare Exp&gt;</c> (L497). <c>NOT</c> binds to this one comparison.
/// </summary>
/// <param name="Left">The left operand.</param>
/// <param name="Right">The right operand.</param>
/// <param name="Negated">True when the comparison is preceded by <c>NOT</c>.</param>
/// <param name="Line">The line of the term's first token.</param>
public sealed record Comparison(Expr Left, Expr Right, bool Negated, int Line);

/// <summary>
/// An <c>IF</c> condition: grammar <c>&lt;And Exp&gt;</c> (L490-491), terms joined by <c>AND</c>.
/// </summary>
/// <param name="Terms">
/// The comparisons in source order; at least one. The condition holds when all of them hold.
/// </param>
/// <param name="Line">The line of the condition's first token.</param>
public sealed record Condition(IReadOnlyList<Comparison> Terms, int Line)
{
    /// <summary>The comparisons in source order.</summary>
    public IReadOnlyList<Comparison> Terms { get; } = SyntaxCollection.Snapshot(Terms, nameof(Terms));
}

/// <summary>A statement of the subset, executed in source order within its section.</summary>
/// <param name="Line">The 1-based line of the statement's keyword.</param>
public abstract record Statement(int Line);

/// <summary>
/// <c>IF cond THEN stmts [ELSE stmts] END-IF</c>: grammar <c>&lt;If_Statement&gt;</c> (L434) and
/// <c>&lt;If_Else_Statement&gt;</c> (L437), closed by <c>END-IF</c> only.
/// </summary>
/// <param name="Condition">The condition.</param>
/// <param name="Then">The statements run when the condition holds.</param>
/// <param name="Else">The statements run otherwise; an empty list when there is no <c>ELSE</c>.</param>
/// <param name="Line">The line of <c>IF</c>.</param>
public sealed record IfStatement(
    Condition Condition,
    IReadOnlyList<Statement> Then,
    IReadOnlyList<Statement> Else,
    int Line) : Statement(Line)
{
    /// <summary>The statements run when the condition holds.</summary>
    public IReadOnlyList<Statement> Then { get; } = SyntaxCollection.Snapshot(Then, nameof(Then));

    /// <summary>The statements run otherwise; empty when there is no <c>ELSE</c>.</summary>
    public IReadOnlyList<Statement> Else { get; } = SyntaxCollection.Snapshot(Else, nameof(Else));
}

/// <summary><c>ENABLE idList</c>: grammar <c>&lt;Enable_Statement&gt;</c> (L423) without the <c>*</c> forms.</summary>
/// <param name="Fields">The field names as written, without brackets, in source order; at least one.</param>
/// <param name="Line">The line of <c>ENABLE</c>.</param>
public sealed record EnableStatement(IReadOnlyList<string> Fields, int Line) : Statement(Line)
{
    /// <summary>The field names as written, without brackets, in source order.</summary>
    public IReadOnlyList<string> Fields { get; } = SyntaxCollection.Snapshot(Fields, nameof(Fields));
}

/// <summary>
/// <c>DISABLE idList</c>: grammar <c>&lt;Disable_Statement&gt;</c> (L425) without the <c>*</c> forms.
/// </summary>
/// <param name="Fields">The field names as written, without brackets, in source order; at least one.</param>
/// <param name="Line">The line of <c>DISABLE</c>.</param>
public sealed record DisableStatement(IReadOnlyList<string> Fields, int Line) : Statement(Line)
{
    /// <summary>The field names as written, without brackets, in source order.</summary>
    public IReadOnlyList<string> Fields { get; } = SyntaxCollection.Snapshot(Fields, nameof(Fields));
}

/// <summary>
/// <c>CLEAR idList</c>: grammar <c>&lt;Clear_Statement&gt;</c> (L301) over <c>&lt;IdentifierList&gt;</c> (L168).
/// </summary>
/// <param name="Fields">The field names as written, without brackets, in source order; at least one.</param>
/// <param name="Line">The line of <c>CLEAR</c>.</param>
public sealed record ClearStatement(IReadOnlyList<string> Fields, int Line) : Statement(Line)
{
    /// <summary>The field names as written, without brackets, in source order.</summary>
    public IReadOnlyList<string> Fields { get; } = SyntaxCollection.Snapshot(Fields, nameof(Fields));
}

/// <summary>
/// <c>ASSIGN id = value</c>: grammar <c>&lt;Assign_Statement&gt;</c> (L281) with the expression restricted to one
/// value of the subset.
/// </summary>
/// <param name="Target">The target field name as written, without brackets.</param>
/// <param name="Value">The assigned value.</param>
/// <param name="Line">The line of <c>ASSIGN</c>.</param>
public sealed record AssignStatement(string Target, Expr Value, int Line) : Statement(Line);

/// <summary>
/// <c>DIALOG "text" [TITLETEXT = "title"]</c>: grammar <c>&lt;Simple_Dialog_Statement&gt;</c> (L364) with
/// <c>&lt;SimpleTitleOpt&gt;</c> (L383-385). The other dialog variants have no node.
/// </summary>
/// <param name="Message">The dialog text, without quotes.</param>
/// <param name="Title">The <c>TITLETEXT</c> text without quotes, or null when there is none.</param>
/// <param name="Line">The line of <c>DIALOG</c>.</param>
public sealed record DialogStatement(string Message, string? Title, int Line) : Statement(Line);

/// <summary>
/// <c>GEOCODE address, latitude, longitude</c>: grammar <c>&lt;Geocode_Statement&gt;</c> (L636). It needs an
/// external service, so the evaluator skips it and reports an info diagnostic.
/// </summary>
/// <param name="Address">The address field name as written, without brackets.</param>
/// <param name="Latitude">The latitude field name as written, without brackets.</param>
/// <param name="Longitude">The longitude field name as written, without brackets.</param>
/// <param name="Line">The line of <c>GEOCODE</c>.</param>
public sealed record GeocodeStatement(string Address, string Latitude, string Longitude, int Line) : Statement(Line);

/// <summary>The diagnostic shared by program analysis and execution when a GEOCODE statement is not run.</summary>
internal static class GeocodeSkipDiagnostic
{
    public const string Keyword = "GEOCODE";
    public const DiagnosticSeverity Severity = DiagnosticSeverity.Info;
    private const string Message = Keyword + " is not run; the statement was skipped.";

    public static SourceDiagnostic Create(int line) => new(Severity, line, Keyword, Message);
}

/// <summary>
/// One event section of a field block: grammar <c>&lt;Begin_Before_statement&gt;</c>,
/// <c>&lt;Begin_After_statement&gt;</c> or <c>&lt;Begin_Click_statement&gt;</c> (L620-622).
/// </summary>
/// <param name="Event">Exactly <c>"Before"</c>, <c>"After"</c> or <c>"Click"</c>.</param>
/// <param name="Line">The line of the section keyword.</param>
/// <param name="Statements">The statements that parsed, in source order; skipped constructs are absent.</param>
/// <param name="Warnings">
/// The parse warnings raised inside this section, ordered by line with ties in raise order. A <c>GEOCODE</c> info
/// is not among them: the evaluator reports its own when it reaches the statement.
/// </param>
/// <param name="IsEmpty">
/// True when no token lies between the section keyword and its terminator; comments are not tokens.
/// </param>
public sealed record EventSection(
    string Event,
    int Line,
    IReadOnlyList<Statement> Statements,
    IReadOnlyList<SourceDiagnostic> Warnings,
    bool IsEmpty)
{
    /// <summary>The statements that parsed, in source order.</summary>
    public IReadOnlyList<Statement> Statements { get; } = SyntaxCollection.Snapshot(Statements, nameof(Statements));

    /// <summary>The section's parse warnings, ordered by line with ties in raise order.</summary>
    public IReadOnlyList<SourceDiagnostic> Warnings { get; } = SyntaxCollection.Snapshot(Warnings, nameof(Warnings));
}

/// <summary>
/// <c>FIELD id [BEFORE ... END-BEFORE] [AFTER ... END-AFTER] [CLICK ... END-CLICK] END-FIELD</c>: grammar
/// <c>&lt;Field_Checkcode_Statement&gt;</c> (L627).
/// </summary>
/// <param name="Field">The field identifier as written, without the brackets of the bracketed form.</param>
/// <param name="Line">The line of <c>FIELD</c>.</param>
/// <param name="Before">The <c>Before</c> section, or null when the block has none.</param>
/// <param name="After">The <c>After</c> section, or null when the block has none.</param>
/// <param name="Click">The <c>Click</c> section, or null when the block has none.</param>
public sealed record FieldBlock(string Field, int Line, EventSection? Before, EventSection? After, EventSection? Click);
