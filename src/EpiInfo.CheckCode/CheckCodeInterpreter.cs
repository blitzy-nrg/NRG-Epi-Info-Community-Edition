using EpiInfo.CheckCode.Evaluation;
using EpiInfo.CheckCode.Parsing;
using EpiInfo.Domain.Contracts;

namespace EpiInfo.CheckCode;

/// <summary>
/// One non-empty event section of a <c>Field</c> block of a check-code program, as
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
/// The class is stateless. It declares no field of any kind, instance or static, and keeps no cache: every call parses
/// the program text afresh and evaluates it in a context built from that call's arguments only. One instance is
/// therefore safe to share as a singleton across concurrent requests, and a call's result never depends on an earlier
/// call. A cache keyed by program text is deliberately absent, because a thread-safe one would need a namespace outside
/// the assembly's compiled-reference allowlist.
/// </para>
/// <para>
/// The members are virtual so that a test host can substitute a subclass, for example one that throws, without
/// changing the registration of the concrete type that the form service resolves for <see cref="ListBlocks"/>.
/// </para>
/// </remarks>
public class CheckCodeInterpreter : ICheckCodeInterpreter
{
    /// <inheritdoc />
    /// <remarks>
    /// Returns the parse findings of the whole program in line order: a warning for each construct that is skipped and
    /// one info for each <c>GEOCODE</c>. Parsing never throws, so no program text makes this call throw, and it never
    /// reports an error: errors arise only while a section runs.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="formName"/> is null.</exception>
    public virtual IReadOnlyList<Diagnostic> Analyze(string formName, string? program)
    {
        ArgumentNullException.ThrowIfNull(formName);

        if (string.IsNullOrWhiteSpace(program))
        {
            return Array.Empty<Diagnostic>();
        }

        ParsedProgram parsed = Parser.Parse(program);
        return parsed.Diagnostics.Select(diagnostic => diagnostic.ToDiagnostic(formName)).ToArray();
    }

    /// <inheritdoc />
    /// <remarks>
    /// <c>FieldBefore</c>, <c>FieldAfter</c> and <c>FieldClick</c> select the <c>Before</c>, <c>After</c> and
    /// <c>Click</c> sections. A null or blank program, like a field with no matching block, gives
    /// <see cref="FieldEventResponse.Empty"/>.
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

        if (string.IsNullOrWhiteSpace(program))
        {
            return FieldEventResponse.Empty;
        }

        return Evaluator.Run(Parser.Parse(program), formName, SectionKeyword(fieldEvent), fieldName, values);
    }

    /// <summary>
    /// Lists every non-empty <c>Before</c>, <c>After</c> and <c>Click</c> section of the program's <c>Field</c> blocks,
    /// in program order.
    /// </summary>
    /// <remarks>
    /// The form service uses this to report blocks attached to fields that never raise events, such as a command
    /// button's <c>Click</c> section. A block whose section is empty is not listed. Parsing never throws, so no
    /// program text makes this call throw.
    /// </remarks>
    /// <param name="program">The <c>metaViews.CheckCode</c> text, or null when the form has no program.</param>
    /// <returns>The sections; an empty list for a null or blank program.</returns>
    public virtual IReadOnlyList<CheckCodeBlock> ListBlocks(string? program)
    {
        if (string.IsNullOrWhiteSpace(program))
        {
            return Array.Empty<CheckCodeBlock>();
        }

        return Parser.Parse(program).Blocks
            .Select(block => new CheckCodeBlock(block.Field, block.Event, block.Line))
            .ToArray();
    }

    // String literals rather than constants: a constant is a static literal field, and the class declares none.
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
