using System.Collections.ObjectModel;

namespace EpiInfo.Domain.Contracts;

/// <summary>How serious a check-code <see cref="Diagnostic"/> is.</summary>
public enum DiagnosticSeverity
{
    /// <summary>A statement that is deliberately skipped, such as <c>GEOCODE</c>.</summary>
    Info,

    /// <summary>An unsupported command, function or syntax; the affected statement or construct is skipped.</summary>
    Warning,

    /// <summary>A runtime error; the failing statement is skipped and earlier effects are kept.</summary>
    Error,
}

/// <summary>The field events whose check-code sections the interpreter runs.</summary>
/// <remarks>
/// The wire form of each member is its exact name. Use <see cref="FieldEventNames"/> to match or produce it.
/// </remarks>
public enum FieldEventName
{
    /// <summary>The field gained focus; runs the field's <c>Before</c> section.</summary>
    FieldBefore,

    /// <summary>The field lost focus holding a valid value; runs the field's <c>After</c> section.</summary>
    FieldAfter,

    /// <summary>The control was clicked; runs the field's <c>Click</c> section.</summary>
    FieldClick,
}

/// <summary>One check-code finding, reported by analysis or by a field-event run.</summary>
/// <param name="Severity">How serious the finding is.</param>
/// <param name="Form">The form name (<c>metaViews.Name</c>).</param>
/// <param name="Line">
/// The 1-based line in the <c>metaViews.CheckCode</c> text, or null when no source line applies.
/// </param>
/// <param name="Command">The command, function or token concerned.</param>
/// <param name="Message">
/// A fixed sentence naming the construct and field. It never holds a field value.
/// </param>
public sealed record Diagnostic(DiagnosticSeverity Severity, string Form, int? Line, string Command, string Message);

/// <summary>The body of <c>POST /api/forms/{viewId}/checkcode/field-event</c>.</summary>
/// <param name="Event">
/// The event name as sent. It stays a plain string because the request is checked against the three exact
/// names with <see cref="FieldEventNames.TryParseExact"/>, never bound through an enum converter.
/// </param>
/// <param name="FieldName">The field the event is raised on, matched to <c>metaFields.Name</c> ignoring case.</param>
/// <param name="Values">
/// The whole current record, keyed by <c>metaFields.Name</c>: each value is a string, number, boolean or null.
/// </param>
public sealed record FieldEventRequest(string Event, string FieldName, IReadOnlyDictionary<string, object?> Values);

/// <summary>A message a <c>DIALOG</c> statement shows.</summary>
/// <param name="Message">The dialog text.</param>
/// <param name="Title">The <c>TITLETEXT</c> value, or null when the program gives none.</param>
public sealed record DialogMessage(string Message, string? Title);

/// <summary>
/// The field-state changes one field event produces, applied by the client. Field names are in stored casing.
/// </summary>
/// <remarks>
/// A field appears in at most one of <see cref="Enabled"/> and <see cref="Disabled"/>, and in at most one of
/// <see cref="Cleared"/> and <see cref="Assigned"/>; the later statement wins.
/// </remarks>
/// <param name="Enabled">Distinct names of the fields to enable, in first-occurrence order.</param>
/// <param name="Disabled">Distinct names of the fields to disable, in first-occurrence order.</param>
/// <param name="Cleared">Distinct names of the fields to empty, in first-occurrence order.</param>
/// <param name="Assigned">
/// New values by field name, typed as in a record's values: a string, number or boolean, or null for <c>(.)</c>.
/// </param>
/// <param name="Dialogs">The dialogs to show, in execution order.</param>
/// <param name="Diagnostics">The diagnostics of the run.</param>
public sealed record FieldEventResponse(
    IReadOnlyList<string> Enabled,
    IReadOnlyList<string> Disabled,
    IReadOnlyList<string> Cleared,
    IReadOnlyDictionary<string, object?> Assigned,
    IReadOnlyList<DialogMessage> Dialogs,
    IReadOnlyList<Diagnostic> Diagnostics)
{
    /// <summary>
    /// The response with every array and <see cref="Assigned"/> empty: the result for an event on a field with
    /// no matching block. The shared instance cannot be changed through a cast.
    /// </summary>
    public static FieldEventResponse Empty { get; } = new(
        Array.Empty<string>(),
        Array.Empty<string>(),
        Array.Empty<string>(),
        ReadOnlyDictionary<string, object?>.Empty,
        Array.Empty<DialogMessage>(),
        Array.Empty<Diagnostic>());
}

/// <summary>Shared limits for reading, analysing and running check code.</summary>
public static class CheckCodeLimits
{
    /// <summary>The maximum program length in UTF-16 code units.</summary>
    public const int MaxProgramLength = 262_144;

    /// <summary>
    /// The most diagnostics reported for an admitted program's analysis, or for one field event before its limit
    /// error. A program whose parse findings plus event sections exceed this limit is not analysed or run. Sections
    /// count because the form definition can add one warning per section. A field event stops at the diagnostic that
    /// would exceed this limit; its response keeps the diagnostics already reported and adds one limit error.
    /// </summary>
    public const int MaxDiagnostics = 4_096;

    /// <summary>
    /// The work units one field event may use. Each executed statement and each evaluated operand value (identifier
    /// value, string literal, missing or false) costs one unit. Text operands also cost their UTF-16 length. Values
    /// are charged before use to bound work such as trimming, conversion, parsing and comparison.
    /// </summary>
    public const int MaxEvaluationWork = 16_777_216;

    /// <summary>The diagnostic command when the finding applies to the program or field event as a whole.</summary>
    public const string Command = "CHECKCODE";

    /// <summary>The fixed message for a program that exceeds the length limit.</summary>
    public const string ProgramTooLongMessage =
        "Check code is longer than 262144 UTF-16 code units; it was not analysed or run.";

    /// <summary>The fixed message for a program that exceeds the combined findings and sections limit.</summary>
    public const string TooManyFindingsMessage =
        "Check code has more than 4096 findings and event sections; they are not listed and it is not run.";

    /// <summary>The fixed message for a field event that exceeds the evaluation work limit.</summary>
    public const string EventWorkExceededMessage =
        "The field event exceeds the check-code evaluation work limit; its remaining statements were skipped.";

    /// <summary>The fixed message for a field event that would exceed the diagnostics limit.</summary>
    public const string EventDiagnosticsExceededMessage =
        "The field event would report more than 4096 check-code diagnostics; its remaining statements were skipped.";

    /// <summary>Determines whether <paramref name="program"/> exceeds the length limit, including whitespace.</summary>
    public static bool IsTooLong(string? program) => program is { Length: > MaxProgramLength };

    /// <summary>Determines whether the parse findings and event sections together exceed the limit.</summary>
    public static bool HasTooManyFindings(int findings, int sections) => (long)findings + sections > MaxDiagnostics;

    /// <summary>Returns the only warning for an oversized program, without quoting its text.</summary>
    /// <param name="form">The form whose program was rejected.</param>
    /// <returns>A program-level warning with no source line.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="form"/> is null.</exception>
    public static Diagnostic ProgramTooLong(string form)
    {
        ArgumentNullException.ThrowIfNull(form);

        return new(DiagnosticSeverity.Warning, form, null, Command, ProgramTooLongMessage);
    }

    /// <summary>Returns the only warning for a program with too many findings and event sections.</summary>
    /// <param name="form">The form whose program was rejected.</param>
    /// <returns>A program-level warning with no source line.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="form"/> is null.</exception>
    public static Diagnostic TooManyFindings(string form)
    {
        ArgumentNullException.ThrowIfNull(form);

        return new(DiagnosticSeverity.Warning, form, null, Command, TooManyFindingsMessage);
    }

    /// <summary>Returns the fixed error for an event that stops at the evaluation work limit.</summary>
    /// <param name="form">The form whose field event stopped.</param>
    /// <returns>An event-level error with no source line.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="form"/> is null.</exception>
    public static Diagnostic EventWorkExceeded(string form)
    {
        ArgumentNullException.ThrowIfNull(form);

        return new(DiagnosticSeverity.Error, form, null, Command, EventWorkExceededMessage);
    }

    /// <summary>Returns the fixed error for an event that stops before exceeding the diagnostics limit.</summary>
    /// <param name="form">The form whose field event stopped.</param>
    /// <returns>An event-level error with no source line.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="form"/> is null.</exception>
    public static Diagnostic EventDiagnosticsExceeded(string form)
    {
        ArgumentNullException.ThrowIfNull(form);

        return new(DiagnosticSeverity.Error, form, null, Command, EventDiagnosticsExceededMessage);
    }
}

/// <summary>The one place that matches and produces the wire names of <see cref="FieldEventName"/>.</summary>
public static class FieldEventNames
{
    private static readonly FieldEventName[] All =
        [FieldEventName.FieldBefore, FieldEventName.FieldAfter, FieldEventName.FieldClick];

    /// <summary>
    /// Matches <paramref name="value"/> ordinally against <c>FieldBefore</c>, <c>FieldAfter</c> and
    /// <c>FieldClick</c>.
    /// </summary>
    /// <remarks>
    /// <see cref="Enum.TryParse{TEnum}(string, out TEnum)"/> is not used because it also accepts numeric
    /// strings such as <c>"0"</c>, padded names and, when asked, other casings.
    /// </remarks>
    /// <param name="value">The event name as received; null never matches.</param>
    /// <param name="name">The matched event, or <c>default</c> when nothing matches.</param>
    /// <returns>True when <paramref name="value"/> is exactly one of the three names.</returns>
    public static bool TryParseExact(string? value, out FieldEventName name)
    {
        foreach (FieldEventName candidate in All)
        {
            if (string.Equals(value, ToWireName(candidate), StringComparison.Ordinal))
            {
                name = candidate;
                return true;
            }
        }

        name = default;
        return false;
    }

    /// <summary>Returns the exact wire name of <paramref name="name"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="name"/> is not a defined member.</exception>
    public static string ToWireName(FieldEventName name) => name switch
    {
        FieldEventName.FieldBefore => nameof(FieldEventName.FieldBefore),
        FieldEventName.FieldAfter => nameof(FieldEventName.FieldAfter),
        FieldEventName.FieldClick => nameof(FieldEventName.FieldClick),
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, "The value is not a defined field event."),
    };
}
