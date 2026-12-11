using System.Runtime.CompilerServices;
using EpiInfo.CheckCode.Evaluation;
using EpiInfo.CheckCode.Parsing;
using EpiInfo.Domain.Contracts;

namespace EpiInfo.CheckCode;

/// <summary>
/// One accepted, explicitly declared event section of a <c>Field</c> block of a check-code program, as
/// <see cref="CheckCodeInterpreter.ListBlocks"/> reports it.
/// </summary>
/// <param name="Field">
/// The block's field identifier as written in the program, without the brackets of the bracketed form.
/// </param>
/// <param name="Event">Exactly <c>"Before"</c>, <c>"After"</c> or <c>"Click"</c>.</param>
/// <param name="Line">The 1-based line of the section keyword in the program text.</param>
public sealed record CheckCodeBlock(string Field, string Event, int Line);

/// <summary>
/// The check-code interpreter of the API: analyses a form's program and runs it for one field event at a time, over
/// <see cref="Parser"/> and <see cref="Evaluator"/>.
/// </summary>
/// <remarks>
/// <para>
/// A shared cache maps each nonblank program string within the length limit to its immutable parse result without
/// keeping the string alive. The interpreter holds no evaluation state: <see cref="Run"/> builds a fresh context
/// from that call's arguments. One instance is safe to share across concurrent requests, and a call's result
/// never depends on an earlier call.
/// </para>
/// <para>
/// The members are virtual so that a test host can substitute a subclass, for example one that throws, without
/// changing the registration of the concrete type that the form service resolves for <see cref="ListBlocks"/>.
/// </para>
/// </remarks>
public class CheckCodeInterpreter : ICheckCodeInterpreter
{
    private static readonly ConditionalWeakTable<string, ParsedProgram> ParsedPrograms = new();

    /// <inheritdoc />
    /// <remarks>
    /// For programs within the limits, returns the parse findings of the whole program in line order: a warning for
    /// each construct that is skipped and one info for each <c>GEOCODE</c>. Parsing never throws, so no program text
    /// makes this call throw, and it never reports an error: errors arise only while a section runs.
    /// A program longer than <see cref="CheckCodeLimits.MaxProgramLength"/> yields only
    /// <see cref="CheckCodeLimits.ProgramTooLong"/> without being parsed, and one whose findings and event sections
    /// together exceed <see cref="CheckCodeLimits.MaxDiagnostics"/> yields only
    /// <see cref="CheckCodeLimits.TooManyFindings"/>.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="formName"/> is null.</exception>
    public virtual IReadOnlyList<Diagnostic> Analyze(string formName, string? program)
    {
        ArgumentNullException.ThrowIfNull(formName);

        if (CheckCodeLimits.IsTooLong(program))
        {
            return [CheckCodeLimits.ProgramTooLong(formName)];
        }

        if (string.IsNullOrWhiteSpace(program))
        {
            return Array.Empty<Diagnostic>();
        }

        ParsedProgram parsed = GetParsedProgram(program);
        return HasTooManyFindings(parsed)
            ? [CheckCodeLimits.TooManyFindings(formName)]
            : parsed.Diagnostics.Select(diagnostic => diagnostic.ToDiagnostic(formName)).ToArray();
    }

    /// <inheritdoc />
    /// <remarks>
    /// <c>FieldBefore</c>, <c>FieldAfter</c> and <c>FieldClick</c> select the <c>Before</c>, <c>After</c> and
    /// <c>Click</c> sections. A null or in-limit blank program, like a field with no matching block, gives
    /// <see cref="FieldEventResponse.Empty"/>. A rejected program yields only one fixed warning and no effects.
    /// An event that exceeds a limit stops, keeping the effects and diagnostics so far and appending one fixed
    /// limit error.
    /// </remarks>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="formName"/>, <paramref name="eventName"/>, <paramref name="fieldName"/> or
    /// <paramref name="values"/> is null.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="eventName"/> is not exactly one of the three event names. The API rejects such a request before
    /// calling, so this signals a defect of the caller, never a check-code problem.
    /// </exception>
    public virtual FieldEventResponse Run(
        string formName,
        string? program,
        string eventName,
        string fieldName,
        IReadOnlyDictionary<string, object?> values)
    {
        ArgumentNullException.ThrowIfNull(formName);
        ArgumentNullException.ThrowIfNull(eventName);
        ArgumentNullException.ThrowIfNull(fieldName);
        ArgumentNullException.ThrowIfNull(values);

        if (!FieldEventNames.TryParseExact(eventName, out FieldEventName fieldEvent))
        {
            throw new ArgumentException(
                "The event name must be exactly FieldBefore, FieldAfter or FieldClick.",
                nameof(eventName));
        }

        if (CheckCodeLimits.IsTooLong(program))
        {
            return FieldEventResponse.Empty with { Diagnostics = [CheckCodeLimits.ProgramTooLong(formName)] };
        }

        if (string.IsNullOrWhiteSpace(program))
        {
            return FieldEventResponse.Empty;
        }

        ParsedProgram parsed = GetParsedProgram(program);
        if (HasTooManyFindings(parsed))
        {
            return FieldEventResponse.Empty with { Diagnostics = [CheckCodeLimits.TooManyFindings(formName)] };
        }

        return Evaluator.Run(parsed, formName, SectionKeyword(fieldEvent), fieldName, values);
    }

    /// <summary>
    /// Lists the accepted <c>Before</c>, <c>After</c> and <c>Click</c> sections of the program's <c>Field</c> blocks,
    /// in program order. Empty and comment-only declarations are included; absent and rejected sections are not.
    /// </summary>
    /// <remarks>
    /// The form service uses this to report blocks attached to fields that never raise events, such as a command
    /// button's <c>Click</c> section. Parsing never throws, so no program text makes this call throw.
    /// </remarks>
    /// <param name="program">The <c>metaViews.CheckCode</c> text, or null when the form has no program.</param>
    /// <returns>The sections; an empty list for a null, blank or rejected program.</returns>
    public virtual IReadOnlyList<CheckCodeBlock> ListBlocks(string? program)
    {
        if (CheckCodeLimits.IsTooLong(program) || string.IsNullOrWhiteSpace(program))
        {
            return Array.Empty<CheckCodeBlock>();
        }

        ParsedProgram parsed = GetParsedProgram(program);
        return HasTooManyFindings(parsed)
            ? Array.Empty<CheckCodeBlock>()
            : parsed.Blocks.Select(block => new CheckCodeBlock(block.Field, block.Event, block.Line)).ToArray();
    }

    private static bool HasTooManyFindings(ParsedProgram program) =>
        CheckCodeLimits.HasTooManyFindings(program.Diagnostics.Count, program.Blocks.Count);

    private static ParsedProgram GetParsedProgram(string program) =>
        ParsedPrograms.GetValue(program, static text => Parser.Parse(text));

    private static string SectionKeyword(FieldEventName fieldEvent) => fieldEvent switch
    {
        FieldEventName.FieldBefore => "Before",
        FieldEventName.FieldAfter => "After",
        FieldEventName.FieldClick => "Click",
        _ => throw new ArgumentOutOfRangeException(
            nameof(fieldEvent),
            fieldEvent,
            "The value is not a defined field event."),
    };
}
