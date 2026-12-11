using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using EpiInfo.CheckCode.Functions;
using EpiInfo.CheckCode.Parsing;
using EpiInfo.Domain.Contracts;

namespace EpiInfo.CheckCode.Evaluation;

/// <summary>
/// A check-code problem met while one statement runs, such as an identifier that names no field of the form or a
/// function that cannot be evaluated. <see cref="Evaluator"/> turns it into an
/// <see cref="DiagnosticSeverity.Error"/> diagnostic and skips the statement, so it never leaves
/// <see cref="Evaluator.Run"/>.
/// </summary>
/// <remarks>
/// The message names the construct and the field, never a field value, because the API logs every diagnostic and
/// returns it to the client.
/// </remarks>
public sealed class CheckCodeRuntimeException : Exception
{
    /// <summary>Creates the exception for a failure of the statement itself.</summary>
    /// <param name="message">A fixed sentence naming the construct and field, never a value.</param>
    public CheckCodeRuntimeException(string message)
        : this(message, null, null)
    {
    }

    /// <summary>Creates the exception for a failure of the construct named by <paramref name="command"/>.</summary>
    /// <param name="message">A fixed sentence naming the construct and field, never a value.</param>
    /// <param name="command">
    /// The function that failed (<c>YEARS</c>, <c>EPIWEEK</c>), or null when the statement's own keyword applies.
    /// </param>
    public CheckCodeRuntimeException(string message, string? command)
        : this(message, command, null)
    {
    }

    /// <summary>Creates the exception for a failure caused by <paramref name="innerException"/>.</summary>
    /// <param name="message">A fixed sentence naming the construct and field, never a value.</param>
    /// <param name="command">
    /// The function that failed (<c>YEARS</c>, <c>EPIWEEK</c>), or null when the statement's own keyword applies.
    /// </param>
    /// <param name="innerException">
    /// The exception that caused the failure. Its message can quote values, so it is never placed in a diagnostic.
    /// </param>
    public CheckCodeRuntimeException(string message, string? command, Exception? innerException)
        : base(message, innerException)
    {
        Command = command;
    }

    /// <summary>
    /// The command reported in the diagnostic: the function that failed when it is not the statement's own keyword,
    /// or null, in which case the statement keyword is reported.
    /// </summary>
    public string? Command { get; }
}

/// <summary>
/// Runs the parsed check-code sections of one field event and returns the field-state changes they produce.
/// </summary>
/// <remarks>
/// <para>
/// The class holds no mutable shared state, cache or thread-local storage. Its only static fields are compile-time
/// constants. Each <see cref="Run"/> builds its own context from its arguments: a working copy of the record's values,
/// which later statements read after earlier <c>CLEAR</c> and <c>ASSIGN</c> statements change it, an
/// <see cref="EffectSet"/> and a diagnostic list.
/// Concurrent calls therefore never share evaluation state, and the parsed program is only read.
/// </para>
/// <para>
/// Every statement runs on its own. A check-code runtime error (<see cref="CheckCodeRuntimeException"/>)
/// becomes an <see cref="DiagnosticSeverity.Error"/> diagnostic on the statement's line. The failed
/// statement leaves no effect, and earlier effects are kept. As a defensive fallback, the evaluator reports
/// any other unexpected exception during statement evaluation as an error on that line with a fixed message,
/// except for <see cref="NotSupportedException"/>. For an unknown syntax node, that exception marks a
/// programmer error in the caller's tree and propagates from <see cref="Run"/>. Explicit stacks track
/// pending branch statements and function arguments without growing the call stack for nested constructs.
/// </para>
/// <para>
/// A work or diagnostic limit exception is also excluded from the fallback. It stops the event, keeping its
/// accumulated effects and diagnostics and appending the limit error.
/// </para>
/// </remarks>
public static class Evaluator
{
    private const string IfKeyword = "IF";
    private const string EnableKeyword = "ENABLE";
    private const string DisableKeyword = "DISABLE";
    private const string ClearKeyword = "CLEAR";
    private const string AssignKeyword = "ASSIGN";
    private const string DialogKeyword = "DIALOG";
    private const string YearsFunction = "YEARS";
    private const string EpiWeekFunction = "EPIWEEK";

    private const string StatementFailedMessage = "The statement could not be evaluated; the statement was skipped.";
    private const string YearsFailedMessage = "YEARS could not be evaluated; the statement was skipped.";
    private const string EpiWeekNeedsDateMessage = "EPIWEEK needs a date; the statement was skipped.";
    private const string EpiWeekFailedMessage = "EPIWEEK could not be evaluated; the statement was skipped.";
    private const string BooleanTextMessage = "A Boolean cannot be compared with this text; the statement was skipped.";

    /// <summary>
    /// Runs the <paramref name="eventKeyword"/> section of every <c>Field</c> block of <paramref name="program"/>
    /// whose identifier equals <paramref name="fieldName"/> ignoring case, in program order.
    /// </summary>
    /// <param name="program">The parsed program; it is only read.</param>
    /// <param name="formName">The form name, copied into every diagnostic.</param>
    /// <param name="eventKeyword"><c>Before</c>, <c>After</c> or <c>Click</c>, compared ignoring case.</param>
    /// <param name="fieldName">The field the event is raised on.</param>
    /// <param name="values">
    /// The record's values keyed by stored field name, holding the CLR value of each column family or null. Program
    /// identifiers resolve against these keys ignoring case; when two keys differ only by case, the first one
    /// enumerated wins. The dictionary is never changed. If it implements <see cref="IAssignmentTargetCheck"/>,
    /// it is consulted before accepting an assignment.
    /// </param>
    /// <returns>
    /// <see cref="FieldEventResponse.Empty"/> when no section matches. Otherwise returns effects in stored field-name
    /// casing and diagnostics in order: each section's parse warnings, followed by the infos and errors it raised.
    /// If the event exceeds its work or diagnostic limit, it stops and returns the effects and diagnostics so far,
    /// with a fixed limit error appended.
    /// </returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="eventKeyword"/> is not one of the three section names.</exception>
    /// <exception cref="NotSupportedException">
    /// The tree holds a node type this evaluator does not know. The parser never builds one, so this is a defect of
    /// the caller's tree, never of the check code.
    /// </exception>
    public static FieldEventResponse Run(
        ParsedProgram program,
        string formName,
        string eventKeyword,
        string fieldName,
        IReadOnlyDictionary<string, object?> values)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(formName);
        ArgumentNullException.ThrowIfNull(eventKeyword);
        ArgumentNullException.ThrowIfNull(fieldName);
        ArgumentNullException.ThrowIfNull(values);

        if (!ParsedProgram.IsSectionKeyword(eventKeyword))
        {
            throw new ArgumentException("The event keyword must be Before, After or Click.", nameof(eventKeyword));
        }

        List<EventSection> sections = program.SectionsFor(fieldName, eventKeyword).ToList();
        if (sections.Count == 0)
        {
            return FieldEventResponse.Empty;
        }

        var context = new RunContext(formName, values);
        try
        {
            foreach (EventSection section in sections)
            {
                context.RunSection(section);
            }

            return context.ToResponse();
        }
        catch (EvaluationLimitException exception)
        {
            return context.ToResponseAfterLimit(exception.Error);
        }
    }

    /// <summary>
    /// Evaluates <c>left = right</c> with the branches of the legacy <c>=</c> comparison, in legacy order.
    /// </summary>
    /// <remarks>
    /// <list type="number">
    /// <item>Both operands empty (null, <see cref="DBNull"/> or empty text): true. <c>false</c> is not empty.</item>
    /// <item>Exactly one operand empty: false.</item>
    /// <item>Both numeric: both are compared as <see cref="double"/>, by the same-type rule below.</item>
    /// <item>Different types with a Boolean on the right: the right value equals "the left is not empty". The left
    /// is not empty here, so the result is the right value itself.</item>
    /// <item>A number and text that parses as a number in the current culture: compared numerically in either
    /// order.</item>
    /// <item>A Boolean on the left against text: the text is read as a Boolean
    /// (<c>(+) YES Y TRUE T</c>, <c>(-) NO N FALSE F</c>, ignoring case); any other text is a runtime error.</item>
    /// <item>Any other different types: their texts compared ignoring case, untrimmed.</item>
    /// <item>Same types: two strings compared trimmed and ignoring case; other values with
    /// <see cref="IComparable"/>; values that are not comparable are equal.</item>
    /// </list>
    /// Branches 7 and 8 compare text with the invariant culture, a forced deviation because a server-side interpreter
    /// has no user culture. Branch 5 parses numeric text with the current culture, as legacy did.
    /// </remarks>
    /// <param name="left">The evaluated left operand.</param>
    /// <param name="right">The evaluated right operand.</param>
    /// <returns>True when the operands are equal under the branches above.</returns>
    /// <exception cref="CheckCodeRuntimeException">
    /// A Boolean on the left is compared with text that is not a Boolean word.
    /// </exception>
    public static bool CompareEquals(object? left, object? right)
    {
        // Branches 1 and 2.
        if (IsEmpty(left))
        {
            return IsEmpty(right);
        }

        if (IsEmpty(right))
        {
            return false;
        }

        object leftValue = left;
        object rightValue = right;

        // Branch 3.
        if (IsNumeric(leftValue) && IsNumeric(rightValue))
        {
            leftValue = ToDouble(leftValue);
            rightValue = ToDouble(rightValue);
        }

        if (leftValue.GetType() != rightValue.GetType())
        {
            // Branch 4.
            if (rightValue is bool rightBoolean)
            {
                return rightBoolean == !IsEmpty(leftValue);
            }

            // Branch 5. Legacy compared the parsed double with the boxed number through double.CompareTo(object),
            // which throws for any number that is not a double; converting the number first avoids that.
            if (leftValue is string leftText && IsNumeric(rightValue) && TryParseNumber(leftText, out double leftNumber))
            {
                return leftNumber.CompareTo(ToDouble(rightValue)) == 0;
            }

            if (rightValue is string rightText && IsNumeric(leftValue) && TryParseNumber(rightText, out double rightNumber))
            {
                return rightNumber.CompareTo(ToDouble(leftValue)) == 0;
            }

            // Branch 6. A Boolean on the right was settled by branch 4; a Boolean on the left against any type other
            // than text falls through to branch 7.
            if (leftValue is bool leftBoolean && rightValue is string rightWord)
            {
                return leftBoolean == TextToBoolean(rightWord);
            }

            // Branch 7. Branches 7 and 8 compare with the invariant culture, not legacy's workstation culture.
            return StringComparer.InvariantCultureIgnoreCase.Compare(Text(leftValue), Text(rightValue)) == 0;
        }

        // Branch 8.
        if (leftValue is string first && rightValue is string second)
        {
            return StringComparer.InvariantCultureIgnoreCase.Compare(first.Trim(), second.Trim()) == 0;
        }

        if (leftValue is IComparable comparable && rightValue is IComparable)
        {
            return comparable.CompareTo(rightValue) == 0;
        }

        return true;
    }

    /// <summary>Legacy <c>Util.IsEmpty</c>: null, <see cref="DBNull"/>, or a value whose text is empty.</summary>
    private static bool IsEmpty([NotNullWhen(false)] object? value) =>
        value is null || value is DBNull || string.IsNullOrEmpty(Convert.ToString(value, CultureInfo.InvariantCulture));

    /// <summary>
    /// The legacy numeric type list, matched by type name. Its <c>INT</c> and <c>FLOAT</c> entries name no .NET
    /// type, so they are left out without changing any result.
    /// </summary>
    private static bool IsNumeric(object value) =>
        value.GetType().Name.ToUpperInvariant() is "INT16" or "INT32" or "INT64" or "SINGLE" or "DOUBLE" or "BYTE"
            or "DECIMAL";

    private static double ToDouble(object value) => Convert.ToDouble(value, CultureInfo.InvariantCulture);

    /// <summary>Uses legacy current-culture parsing; the invariant override is for branches 7 and 8 only.</summary>
    private static bool TryParseNumber(string text, out double number) =>
        double.TryParse(text, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out number);

    private static string Text(object value) => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;

    /// <summary>Legacy <c>ConvertStringToBoolean</c>, where an unrecognised word made the comparison throw.</summary>
    private static bool TextToBoolean(string text) => text.ToUpperInvariant() switch
    {
        "(+)" or "YES" or "Y" or "TRUE" or "T" => true,
        "(-)" or "NO" or "N" or "FALSE" or "F" => false,
        _ => throw new CheckCodeRuntimeException(BooleanTextMessage),
    };

    /// <summary>The upper-case keyword a statement's diagnostics report.</summary>
    /// <exception cref="NotSupportedException">The statement is of a type the parser never builds.</exception>
    private static string KeywordOf(Statement statement) => statement switch
    {
        IfStatement => IfKeyword,
        EnableStatement => EnableKeyword,
        DisableStatement => DisableKeyword,
        ClearStatement => ClearKeyword,
        AssignStatement => AssignKeyword,
        DialogStatement => DialogKeyword,
        GeocodeStatement => GeocodeSkipDiagnostic.Keyword,
        _ => throw UnknownNode(statement),
    };

    private static bool IsGeocodeInfo(SourceDiagnostic diagnostic) =>
        diagnostic.Severity == GeocodeSkipDiagnostic.Severity
        && string.Equals(diagnostic.Command, GeocodeSkipDiagnostic.Keyword, StringComparison.OrdinalIgnoreCase);

    private static NotSupportedException UnknownNode(object? node) =>
        new($"The evaluator does not support the syntax node {node?.GetType().Name ?? "null"}.");

    /// <summary>The evaluation state of one <see cref="Run"/> call; it is created there and never shared.</summary>
    private sealed class RunContext
    {
        private readonly string formName;
        private readonly Dictionary<string, Slot> fields;
        private readonly IAssignmentTargetCheck? assignmentTargetCheck;
        private readonly EffectSet effects = new();
        private readonly List<Diagnostic> diagnostics = [];
        private long evaluationWork;

        public RunContext(string formName, IReadOnlyDictionary<string, object?> values)
        {
            this.formName = formName;
            assignmentTargetCheck = values as IAssignmentTargetCheck;
            fields = new Dictionary<string, Slot>(values.Count, StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, object?> entry in values)
            {
                fields.TryAdd(entry.Key, new Slot(entry.Key, entry.Value));
            }
        }

        /// <summary>Reports the section's parse warnings, then runs its statements in order.</summary>
        public void RunSection(EventSection section)
        {
            // The parser never puts GEOCODE info in a section's warnings. For caller-constructed sections, the guard
            // drops any such entry to avoid duplicating the info each executed GEOCODE reports.
            foreach (SourceDiagnostic warning in section.Warnings)
            {
                if (!IsGeocodeInfo(warning))
                {
                    AddDiagnostic(warning.ToDiagnostic(formName));
                }
            }

            var pending = new Stack<(IReadOnlyList<Statement> Statements, int Index)>();
            pending.Push((section.Statements, 0));
            while (pending.TryPop(out var work))
            {
                for (int i = work.Index; i < work.Statements.Count; i++)
                {
                    ChargeWork(1);
                    IReadOnlyList<Statement>? branch = Execute(work.Statements[i]);
                    if (branch is { Count: > 0 })
                    {
                        if (i + 1 < work.Statements.Count)
                        {
                            pending.Push((work.Statements, i + 1));
                        }

                        pending.Push((branch, 0));
                        break;
                    }
                }
            }
        }

        public FieldEventResponse ToResponse() => effects.ToResponse(diagnostics);

        public FieldEventResponse ToResponseAfterLimit(Diagnostic error)
        {
            // The terminal error is reported in addition to the ordinary diagnostics budget.
            diagnostics.Add(error);
            return ToResponse();
        }

        /// <summary>
        /// Runs one statement or, for an <c>IF</c>, evaluates the condition and returns the chosen branch.
        /// Each handler resolves and evaluates everything it needs before it records an effect or changes a
        /// working value, so a statement that fails leaves nothing behind.
        /// </summary>
        private IReadOnlyList<Statement>? Execute(Statement statement)
        {
            string keyword = KeywordOf(statement);
            try
            {
                switch (statement)
                {
                    case IfStatement ifStatement:
                        return Holds(ifStatement.Condition) ? ifStatement.Then : ifStatement.Else;
                    case EnableStatement enable:
                        foreach (string name in ResolveNames(enable.Fields))
                        {
                            effects.Enable(name);
                        }

                        break;
                    case DisableStatement disable:
                        foreach (string name in ResolveNames(disable.Fields))
                        {
                            effects.Disable(name);
                        }

                        break;
                    case ClearStatement clear:
                        ExecuteClear(clear);
                        break;
                    case AssignStatement assign:
                        ExecuteAssign(assign);
                        break;
                    case DialogStatement dialog:
                        effects.AddDialog(dialog.Message, dialog.Title);
                        break;
                    case GeocodeStatement geocode:
                        // GEOCODE needs an external service; its fields are not resolved and nothing changes.
                        AddDiagnostic(GeocodeSkipDiagnostic.Create(geocode.Line).ToDiagnostic(formName));
                        break;
                }
            }
            catch (CheckCodeRuntimeException exception)
            {
                AddError(statement.Line, exception.Command ?? keyword, exception.Message);
            }
            // NotSupportedException marks a node type the parser never builds: a defect of the caller's tree rather
            // than of the check code, so it propagates instead of becoming a diagnostic.
            // A limit breach must reach Run so it stops the event and reports an event-level error.
            catch (Exception exception) when (exception is not (NotSupportedException or EvaluationLimitException))
            {
                // The exception's own message can quote values, so a fixed sentence is reported instead.
                AddError(statement.Line, keyword, StatementFailedMessage);
            }

            return null;
        }

        /// <summary>
        /// True when every term holds. Every term is evaluated, with no short-circuit, because legacy <c>AND</c>
        /// executed both of its operands; <c>NOT</c> negates its one comparison.
        /// </summary>
        private bool Holds(Condition condition)
        {
            bool holds = true;
            foreach (Comparison term in condition.Terms)
            {
                bool equal = CompareEquals(Evaluate(term.Left), Evaluate(term.Right));
                holds &= term.Negated ? !equal : equal;
            }

            return holds;
        }

        private void ExecuteClear(ClearStatement statement)
        {
            Slot[] targets = statement.Fields.Select(Resolve).ToArray();
            foreach (Slot target in targets)
            {
                effects.Clear(target.Name);
                target.Value = null;
            }
        }

        private void ExecuteAssign(AssignStatement statement)
        {
            Slot target = Resolve(statement.Target);
            object? value = Evaluate(statement.Value);
            if (assignmentTargetCheck is not null && !assignmentTargetCheck.Accepts(target.Name, value))
            {
                throw new CheckCodeRuntimeException(IAssignmentTargetCheck.RejectionMessage(target.Name));
            }

            effects.Assign(target.Name, value);
            target.Value = value;
        }

        private string[] ResolveNames(IReadOnlyList<string> names) =>
            names.Select(name => Resolve(name).Name).ToArray();

        /// <summary>Resolves a program identifier, ignoring case, to its working slot.</summary>
        /// <exception cref="CheckCodeRuntimeException">No field of the record has that name.</exception>
        private Slot Resolve(string name) =>
            fields.TryGetValue(name, out Slot? slot)
                ? slot
                : throw new CheckCodeRuntimeException($"Field {name} is not on this form; the statement was skipped.");

        /// <summary>
        /// Reads working values as earlier statements left them and reduces nested calls in argument order.
        /// </summary>
        private object? Evaluate(Expr expression)
        {
            Stack<(Expr Call, bool HasFirst, object? First)>? calls = null;
            while (true)
            {
                switch (expression)
                {
                    case YearsCall years:
                        (calls ??= new()).Push((years, false, null));
                        expression = years.First;
                        continue;
                    case EpiWeekCall epiWeek:
                        (calls ??= new()).Push((epiWeek, false, null));
                        expression = epiWeek.Date;
                        continue;
                }

                object? value = expression switch
                {
                    IdentifierRef reference => Resolve(reference.Name).Value,
                    StringLiteral literal => literal.Value,
                    MissingLiteral => null,
                    FalseLiteral => false,
                    _ => throw UnknownNode(expression),
                };
                ChargeWork(value is string text ? 1L + text.Length : 1L);

                while (true)
                {
                    if (calls is null || !calls.TryPop(out var frame))
                    {
                        return value;
                    }

                    if (frame.Call is EpiWeekCall epiWeek)
                    {
                        value = EvaluateEpiWeek(value, epiWeek.SecondArgument);
                    }
                    else if (frame.HasFirst)
                    {
                        value = EvaluateYears(frame.First, value);
                    }
                    else
                    {
                        // A null first argument is still a value; the second argument must also be evaluated.
                        calls.Push((frame.Call, true, value));
                        expression = ((YearsCall)frame.Call).Second;
                        break;
                    }
                }
            }
        }

        /// <summary><c>YEARS(a, b)</c>: null unless both arguments are dates; a null result is a value.</summary>
        private static object? EvaluateYears(object? first, object? second)
        {
            try
            {
                return Years.Compute(first, second);
            }
            catch (Exception exception)
            {
                throw new CheckCodeRuntimeException(YearsFailedMessage, YearsFunction, exception);
            }
        }

        /// <summary>
        /// <c>EPIWEEK(d [, n])</c>. A missing date is a runtime error: legacy reused the previous call's date or
        /// threw, which a stateless evaluator cannot reproduce.
        /// </summary>
        private static object? EvaluateEpiWeek(object? date, double? secondArgument)
        {
            if (date is null)
            {
                throw new CheckCodeRuntimeException(EpiWeekNeedsDateMessage, EpiWeekFunction);
            }

            try
            {
                return EpiWeek.Compute(date, secondArgument);
            }
            catch (Exception exception)
            {
                throw new CheckCodeRuntimeException(EpiWeekFailedMessage, EpiWeekFunction, exception);
            }
        }

        private void ChargeWork(long units)
        {
            evaluationWork += units;
            if (evaluationWork > CheckCodeLimits.MaxEvaluationWork)
            {
                throw new EvaluationLimitException(CheckCodeLimits.EventWorkExceeded(formName));
            }
        }

        private void AddDiagnostic(Diagnostic diagnostic)
        {
            if (diagnostics.Count >= CheckCodeLimits.MaxDiagnostics)
            {
                throw new EvaluationLimitException(CheckCodeLimits.EventDiagnosticsExceeded(formName));
            }

            diagnostics.Add(diagnostic);
        }

        private void AddError(int line, string command, string message) =>
            AddDiagnostic(new Diagnostic(DiagnosticSeverity.Error, formName, line, command, message));
    }

    /// <summary>Stops evaluation and carries the error to append to the accumulated response.</summary>
    private sealed class EvaluationLimitException(Diagnostic error) : Exception(error.Message)
    {
        public Diagnostic Error { get; } = error;
    }

    /// <summary>A field of the working record: its stored name and its current value.</summary>
    private sealed class Slot(string name, object? value)
    {
        /// <summary>The field name in stored casing, as the <c>values</c> key gave it.</summary>
        public string Name { get; } = name;

        /// <summary>The current value, changed by <c>CLEAR</c> and <c>ASSIGN</c> for later statements.</summary>
        public object? Value { get; set; } = value;
    }
}
