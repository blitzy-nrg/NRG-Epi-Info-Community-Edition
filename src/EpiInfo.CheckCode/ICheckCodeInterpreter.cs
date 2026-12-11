using EpiInfo.Domain.Contracts;

namespace EpiInfo.CheckCode;

/// <summary>
/// Analyses a form's check-code program and runs it for one field event at a time.
/// </summary>
/// <remarks>
/// No call retains evaluation state for a later call, though an implementation may cache immutable parse results for
/// program text. The interpreter makes no UI callbacks; every effect (enable, disable, clear, assign, dialog) is
/// returned in a <see cref="FieldEventResponse"/> for the client to apply. Evaluation reads host settings, never state
/// from an earlier call: as in legacy, it uses the current culture to parse numeric text in comparisons and
/// <c>EPIWEEK</c> date text. That date parsing uses the host clock for a missing year or date and the host's local time
/// zone for an explicit offset. The API registers one singleton instance, so implementations must hold no mutable
/// evaluation state and be safe to call concurrently. A program is rejected if it exceeds
/// <see cref="CheckCodeLimits.MaxProgramLength"/> or its findings and event sections together exceed
/// <see cref="CheckCodeLimits.MaxDiagnostics"/>. A rejected program returns only one fixed warning and no effects.
/// An event that would exceed <see cref="CheckCodeLimits.MaxEvaluationWork"/> or
/// <see cref="CheckCodeLimits.MaxDiagnostics"/> stops and returns the effects and diagnostics so far, followed by
/// one fixed limit error.
/// </remarks>
public interface ICheckCodeInterpreter
{
    /// <summary>
    /// Reports, for the whole program, every construct the interpreter does not run.
    /// </summary>
    /// <param name="formName">
    /// The form name (<c>metaViews.Name</c>), copied into <see cref="Diagnostic.Form"/> of every diagnostic.
    /// </param>
    /// <param name="program">The <c>metaViews.CheckCode</c> text, or null when the form has no program.</param>
    /// <returns>
    /// The <see cref="DiagnosticSeverity.Info"/> and <see cref="DiagnosticSeverity.Warning"/> diagnostics: a warning
    /// for each unsupported command, function or syntax, and one info for each <c>GEOCODE</c>. Each
    /// <see cref="Diagnostic.Line"/> is 1-based in <paramref name="program"/>, or null when no source line applies.
    /// A null or in-limit blank program gives an empty list. A rejected program gives only the limit warning.
    /// </returns>
    IReadOnlyList<Diagnostic> Analyze(string formName, string? program);

    /// <summary>
    /// Runs the <c>Before</c>, <c>After</c> or <c>Click</c> section, for <c>FieldBefore</c>, <c>FieldAfter</c> or
    /// <c>FieldClick</c> respectively, of every <c>Field</c> block whose name equals <paramref name="fieldName"/>
    /// ignoring case, in program order.
    /// </summary>
    /// <remarks>
    /// The call never throws for a check-code problem. A runtime error, such as an identifier that names no key of
    /// <paramref name="values"/>, becomes a <see cref="DiagnosticSeverity.Error"/> diagnostic, the failing statement
    /// is skipped, and the effects of earlier statements are kept. An event on a field with no matching block returns
    /// every array and <see cref="FieldEventResponse.Assigned"/> empty, as <see cref="FieldEventResponse.Empty"/> does.
    /// </remarks>
    /// <param name="formName">
    /// The form name (<c>metaViews.Name</c>), copied into <see cref="Diagnostic.Form"/> of every diagnostic.
    /// </param>
    /// <param name="program">The <c>metaViews.CheckCode</c> text, or null when the form has no program.</param>
    /// <param name="eventName">
    /// Exactly <c>FieldBefore</c>, <c>FieldAfter</c> or <c>FieldClick</c> (see <see cref="FieldEventNames"/>). The API
    /// rejects any other value before calling.
    /// </param>
    /// <param name="fieldName">The field the event is raised on.</param>
    /// <param name="values">
    /// Every data field of the form, keyed by its stored <c>metaFields.Name</c>, holding the CLR value of its column
    /// family (<see cref="string"/>, <see cref="double"/>, <see cref="bool"/>, <see cref="short"/> or
    /// <see cref="DateTime"/>) or null when empty. The API has already turned a null checkbox into <c>false</c>.
    /// Program identifiers resolve against these keys ignoring case. If the dictionary also implements
    /// <see cref="IAssignmentTargetCheck"/>, the interpreter consults it before accepting an <c>ASSIGN</c>.
    /// </param>
    /// <returns>
    /// The effects of the executed sections, with every field name in the stored casing of its
    /// <paramref name="values"/> key. <see cref="FieldEventResponse.Assigned"/> holds CLR values, null for
    /// <c>(.)</c>, which the API converts to the target field's JSON scalar.
    /// <see cref="FieldEventResponse.Diagnostics"/> holds the warnings of the executed sections, one info for each
    /// <c>GEOCODE</c> skipped there, and every runtime error reported before execution stops. When an event reaches a
    /// budget breach, the effects and diagnostics so far are kept and one fixed limit error is appended. A rejected
    /// program returns only its limit warning and no effects.
    /// </returns>
    FieldEventResponse Run(string formName, string? program, string eventName, string fieldName, IReadOnlyDictionary<string, object?> values);
}

/// <summary>
/// An optional check on the values dictionary passed to <see cref="ICheckCodeInterpreter.Run"/>, consulted before
/// the interpreter accepts an <c>ASSIGN</c>. A rejected value produces an error diagnostic on the statement's line
/// without changing the working value or recording an effect.
/// </summary>
public interface IAssignmentTargetCheck
{
    /// <summary>Determines whether a proposed value fits its target field.</summary>
    /// <param name="field">The target field's name in stored casing.</param>
    /// <param name="value">The evaluated CLR value, or null for a missing value.</param>
    /// <returns>True if the field accepts the value; otherwise false.</returns>
    bool Accepts(string field, object? value);

    /// <summary>Formats the diagnostic message for a value rejected by its target field.</summary>
    /// <param name="field">The target field's name in stored casing.</param>
    /// <returns>A message that names the target field, never the assigned value.</returns>
    static string RejectionMessage(string field) =>
        $"The value assigned to {field} could not be converted to its field type.";
}
