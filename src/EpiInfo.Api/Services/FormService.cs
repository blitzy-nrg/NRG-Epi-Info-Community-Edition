using EpiInfo.Api.Contracts;
using EpiInfo.CheckCode;
using EpiInfo.Domain;
using EpiInfo.Domain.Contracts;
using EpiInfo.Domain.Metadata;
using EpiInfo.Domain.Permissions;

namespace EpiInfo.Api.Services;

/// <summary>
/// Serves the forms list and the definition of one form, whose <see cref="FormDefinition.UnsupportedCheckCode"/>
/// it fills from the interpreter's analysis of the form's check-code program.
/// </summary>
/// <remarks>
/// <para>
/// The service only reads: it reaches the database through <see cref="IDataStore"/> and
/// <see cref="IFormPermissions"/>, writes nothing and runs no check-code block. It holds no mutable state;
/// the composition root creates one per request, sharing that request's store and permission reader.
/// </para>
/// <para>
/// Store failures propagate unchanged, so an unknown form is a 404 <c>form_not_found</c> and an unreachable
/// database a 503 <c>database_unavailable</c>. A failure of the check-code analysis never fails the request:
/// the definition is returned with the single warning <see cref="AnalysisFailedMessage"/>.
/// </para>
/// </remarks>
public sealed class FormService
{
    /// <summary>The <see cref="Diagnostic.Command"/> of the warning that replaces a failed analysis.</summary>
    public const string AnalysisFailedCommand = CheckCodeLimits.Command;

    /// <summary>The <see cref="Diagnostic.Message"/> of the warning that replaces a failed analysis.</summary>
    public const string AnalysisFailedMessage = "Check code could not be analysed.";

    private readonly IDataStore store;

    // The concrete class rather than ICheckCodeInterpreter: ListBlocks is not part of the interpreter contract,
    // and the composition root resolves both registrations to this one instance.
    private readonly CheckCodeInterpreter interpreter;

    private readonly IFormPermissions permissions;
    private readonly ILogger logger;

    /// <summary>Creates the service over the application's store, interpreter and permission reader.</summary>
    /// <param name="store">The persistence seam that supplies forms, definitions and check-code programs.</param>
    /// <param name="interpreter">The check-code interpreter whose analysis and block list fill the diagnostics.</param>
    /// <param name="permissions">The reader of the login's permissions on a form's data tables.</param>
    /// <param name="loggers">Creates the logger of the check-code category for the diagnostics.</param>
    /// <exception cref="ArgumentNullException">Any argument is null.</exception>
    public FormService(IDataStore store, CheckCodeInterpreter interpreter, IFormPermissions permissions, ILoggerFactory loggers)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(interpreter);
        ArgumentNullException.ThrowIfNull(permissions);
        ArgumentNullException.ThrowIfNull(loggers);

        this.store = store;
        this.interpreter = interpreter;
        this.permissions = permissions;

        // The category is the composition root's constant, never a repeated literal, so the field-event service
        // and the tests' log capture find every check-code diagnostic under the same name.
        logger = loggers.CreateLogger(ApiApplication.CheckCodeCategory);
    }

    /// <summary>Lists every form of the configured database.</summary>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>One summary per form, as the store returns them.</returns>
    /// <exception cref="EpiInfo.Domain.Exceptions.DataStoreUnavailableException">The database cannot serve the call.</exception>
    public Task<IReadOnlyList<FormSummary>> ListAsync(CancellationToken ct) => store.ListFormsAsync(ct);

    /// <summary>Reads one form's definition, adds its check-code diagnostics and logs each diagnostic.</summary>
    /// <remarks>
    /// <see cref="FormDefinition.UnsupportedCheckCode"/> holds the interpreter's
    /// <see cref="ICheckCodeInterpreter.Analyze"/> diagnostics in their returned order, followed by one warning
    /// for each check-code block attached to a label, group or unsupported field, which never raises an event.
    /// When the analysis or the block listing throws, it holds exactly one warning,
    /// <see cref="AnalysisFailedMessage"/>, with command <see cref="AnalysisFailedCommand"/> and no line.
    /// </remarks>
    /// <param name="viewId">The <c>metaViews.ViewId</c> of the form.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The form's definition with its diagnostics.</returns>
    /// <exception cref="EpiInfo.Domain.Exceptions.FormNotFoundException"><paramref name="viewId"/> is not in <c>metaViews</c>.</exception>
    /// <exception cref="EpiInfo.Domain.Exceptions.DataStoreUnavailableException">The database cannot serve the call.</exception>
    public async Task<FormDefinition> GetDefinitionAsync(int viewId, CancellationToken ct)
    {
        var definition = await store.GetFormAsync(viewId, ct);
        var program = await store.GetCheckCodeAsync(viewId, ct);

        var diagnostics = AnalyzeProgram(definition, program);
        CheckCodeDiagnosticLog.Write(logger, diagnostics);
        return definition with { UnsupportedCheckCode = diagnostics };
    }

    /// <summary>Reads the definition and adds the database login's insert and update permissions.</summary>
    /// <remarks>An unknown form is reported before the permission reader is called.</remarks>
    /// <param name="viewId">The <c>metaViews.ViewId</c> of the form.</param>
    /// <param name="ct">Cancels the reads.</param>
    /// <returns>The definition with its diagnostics and permissions.</returns>
    /// <exception cref="EpiInfo.Domain.Exceptions.FormNotFoundException"><paramref name="viewId"/> is not in <c>metaViews</c>.</exception>
    /// <exception cref="EpiInfo.Domain.Exceptions.DataStoreUnavailableException">The database cannot serve a read.</exception>
    /// <exception cref="OperationCanceledException">A read was cancelled.</exception>
    public async Task<FormDefinitionWithPermissions> GetDefinitionWithPermissionsAsync(int viewId, CancellationToken ct)
    {
        var definition = await GetDefinitionAsync(viewId, ct);
        var granted = await permissions.GetAsync(viewId, ct);

        return new FormDefinitionWithPermissions(
            definition.ViewId,
            definition.Name,
            definition.Pages,
            definition.GridColumns,
            definition.UnsupportedCheckCode,
            granted.CanInsert,
            granted.CanUpdate);
    }

    private Diagnostic[] AnalyzeProgram(FormDefinition definition, string? program)
    {
        try
        {
            // Both calls run even for a null or blank program, which the interpreter answers with empty
            // results, so a defective interpreter is caught here whatever the form holds.
            var diagnostics = new List<Diagnostic>(interpreter.Analyze(definition.Name, program));
            var index = new FormIndex(definition);

            foreach (var block in interpreter.ListBlocks(program))
            {
                if (UnreachableBlockWarning(index, definition.Name, block) is { } warning)
                {
                    diagnostics.Add(warning);
                }
            }

            return diagnostics.ToArray();
        }
        catch (Exception ex)
        {
            // Any analysis defect is reduced to one warning so the form still opens. Only the exception type is
            // logged: neither the exception object nor its Message is passed on, because the JSON console
            // formatter would write the message, and a message may quote program text or a value.
            logger.LogWarning(
                "Check code analysis failed for form {Form}: {ExceptionType}",
                definition.Name,
                ex.GetType().FullName);

            return [new Diagnostic(DiagnosticSeverity.Warning, definition.Name, null, AnalysisFailedCommand, AnalysisFailedMessage)];
        }
    }

    // A block attached to a label, group or unsupported field is never run, because such a field raises no event
    // and the field-event endpoint rejects it. Blocks on data fields add no warning here. Blocks on system or unknown
    // names get no warning for the target either: the endpoint rejects those names, so the blocks can never be raised.
    private static Diagnostic? UnreachableBlockWarning(FormIndex index, string formName, CheckCodeBlock block)
    {
        if (index.Resolve(block.Field) is not { Class: FieldClass.NonData, Field: { } field } resolution)
        {
            return null;
        }

        string? typeName = field.FieldType switch
        {
            FieldType.Unsupported => field.UnsupportedType ?? "unsupported",
            FieldType.Label => "label",
            FieldType.Group => "group",
            _ => null,
        };

        return typeName is null
            ? null
            : new Diagnostic(
                DiagnosticSeverity.Warning,
                formName,
                block.Line,
                block.Event,
                $"{resolution.StoredName} ({typeName}) is not supported; its {block.Event} block is not run.");
    }
}

/// <summary>
/// The single writer of check-code diagnostics to the log, shared by the form and field-event services.
/// </summary>
/// <remarks>
/// Each diagnostic becomes one entry whose level follows its severity and whose structured properties are
/// <c>Severity</c> (<c>info</c>, <c>warning</c> or <c>error</c>), <c>Form</c>, <c>Line</c>, <c>Command</c> and
/// <c>DiagnosticMessage</c>. Nothing else is written: diagnostics name constructs and fields, never a value.
/// </remarks>
internal static class CheckCodeDiagnosticLog
{
    /// <summary>Writes one log entry per diagnostic, in the order given.</summary>
    /// <param name="logger">The logger of the check-code category.</param>
    /// <param name="diagnostics">The diagnostics a service is about to return.</param>
    /// <exception cref="ArgumentNullException"><paramref name="logger"/> or <paramref name="diagnostics"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A diagnostic has an undefined severity.</exception>
    public static void Write(ILogger logger, IEnumerable<Diagnostic> diagnostics)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(diagnostics);

        foreach (var diagnostic in diagnostics)
        {
            var level = LevelOf(diagnostic.Severity);
            if (!logger.IsEnabled(level))
            {
                continue;
            }

            logger.Log(
                level,
                "Check code {Severity} in form {Form} at line {Line}, command {Command}: {DiagnosticMessage}",
                WireName(diagnostic.Severity),
                diagnostic.Form,
                diagnostic.Line,
                diagnostic.Command,
                diagnostic.Message);
        }
    }

    private static LogLevel LevelOf(DiagnosticSeverity severity) => severity switch
    {
        DiagnosticSeverity.Info => LogLevel.Information,
        DiagnosticSeverity.Warning => LogLevel.Warning,
        DiagnosticSeverity.Error => LogLevel.Error,
        _ => throw new ArgumentOutOfRangeException(nameof(severity), severity, "The value is not a defined diagnostic severity."),
    };

    // The same lower-case names the JSON responses carry, so a log entry and a response read alike.
    private static string WireName(DiagnosticSeverity severity) => severity switch
    {
        DiagnosticSeverity.Info => "info",
        DiagnosticSeverity.Warning => "warning",
        DiagnosticSeverity.Error => "error",
        _ => throw new ArgumentOutOfRangeException(nameof(severity), severity, "The value is not a defined diagnostic severity."),
    };
}
