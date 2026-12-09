using EpiInfo.Domain.Contracts;

namespace EpiInfo.CheckCode;

/// <summary>
/// Analyses a form's check-code program and runs it for one field event at a time.
/// </summary>
/// <remarks>
/// Every call is a pure function of its arguments. The interpreter calls back into no user interface and keeps
/// nothing between calls: each effect (enable, disable, clear, assign, dialog) is returned in a
/// <see cref="FieldEventResponse"/> for the client to apply. The API registers one instance as a singleton, so an
/// implementation holds no mutable state and is safe to call concurrently.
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
    /// A null or blank program gives an empty list.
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
    /// Program identifiers resolve against these keys ignoring case.
    /// </param>
    /// <returns>
    /// The effects of the executed sections, with every field name in the stored casing of its
    /// <paramref name="values"/> key. <see cref="FieldEventResponse.Assigned"/> holds CLR values, null for
    /// <c>(.)</c>, which the API converts to the target field's JSON scalar.
    /// <see cref="FieldEventResponse.Diagnostics"/> holds the warnings of the executed sections, one info for each
    /// <c>GEOCODE</c> skipped there, and every runtime error.
    /// </returns>
    FieldEventResponse Run(string formName, string? program, string eventName, string fieldName, IReadOnlyDictionary<string, object?> values);
}
