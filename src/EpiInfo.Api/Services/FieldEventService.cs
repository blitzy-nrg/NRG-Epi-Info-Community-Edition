using System.Collections.ObjectModel;
using EpiInfo.Api.Errors;
using EpiInfo.Api.Http;
using EpiInfo.CheckCode;
using EpiInfo.Domain;
using EpiInfo.Domain.Contracts;
using EpiInfo.Domain.Metadata;
using EpiInfo.Domain.Validation;
using EpiInfo.Domain.Values;

namespace EpiInfo.Api.Services;

/// <summary>
/// Runs one check-code field event: resolves the event's field and values against the form definition, hands the
/// whole current record to the interpreter, and converts the values it assigns to the target fields' JSON scalars.
/// </summary>
/// <remarks>
/// <para>
/// The service holds no check-code logic. The interpreter is the single source of every effect. This class checks
/// the request against the form, completes the record with an assignment target check backed by field metadata,
/// and converts the assignments returned by the interpreter.
/// </para>
/// <para>
/// It only reads: the store supplies the definition and the program, and nothing is written. It holds no mutable
/// state; the composition root creates one per request, sharing that request's store. Field values never reach
/// the log or an error message; messages name fields, and the logged diagnostics carry form, line, command and
/// message only.
/// </para>
/// </remarks>
public sealed class FieldEventService
{
    /// <summary>The <see cref="Diagnostic.Command"/> of the error that replaces an assignment that cannot be converted.</summary>
    public const string AssignCommand = "ASSIGN";

    private readonly IDataStore store;
    private readonly ICheckCodeInterpreter interpreter;
    private readonly ILogger logger;

    /// <summary>Creates the service over the application's store and interpreter.</summary>
    /// <param name="store">The persistence seam that supplies the form definition and its check-code program.</param>
    /// <param name="interpreter">The stateless interpreter that runs the event's check-code sections.</param>
    /// <param name="loggers">Creates the logger of the check-code category for the returned diagnostics.</param>
    /// <exception cref="ArgumentNullException">Any argument is null.</exception>
    public FieldEventService(IDataStore store, ICheckCodeInterpreter interpreter, ILoggerFactory loggers)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(interpreter);
        ArgumentNullException.ThrowIfNull(loggers);

        this.store = store;
        this.interpreter = interpreter;

        // The composition root's constant, shared with the form service, so every check-code diagnostic is
        // logged under one category.
        logger = loggers.CreateLogger(ApiApplication.CheckCodeCategory);
    }

    /// <summary>Checks a field event against its form, runs it and returns its effects.</summary>
    /// <remarks>
    /// <para>
    /// Each <c>values</c> entry is resolved ignoring case. A label, group, unsupported or system name is dropped,
    /// as on writes; a data field's value is decoded to the CLR type of its column family. The first failing
    /// category is reported, with all of its keys: a mistyped value, including an integral option value outside
    /// the <c>smallint</c> range (400 <c>bad_request</c>, key <c>values</c>, one message per field), then an unknown
    /// name among the values or the <c>fieldName</c> (400 <c>unknown_field</c>, each name as supplied, once per
    /// exact spelling), then a <c>fieldName</c> that names a label, group, unsupported or system field
    /// (400 <c>unsupported_field</c>).
    /// </para>
    /// <para>
    /// The interpreter receives every data field of the form, so an omitted field is null and never an error, and
    /// an empty checkbox is <c>false</c>. The evaluator uses the record's target check to reject an incompatible
    /// assignment before applying it, reporting an <see cref="DiagnosticSeverity.Error"/> on the statement's line
    /// in execution order among its runtime diagnostics. The enabled, disabled, cleared and dialog lists are
    /// returned unchanged, and each assignment is converted to its field's JSON scalar under the stored name.
    /// If the interpreter returns an incompatible assignment anyway, it is dropped and the conversion error is
    /// appended without a source line. Every returned diagnostic is logged.
    /// </para>
    /// </remarks>
    /// <param name="viewId">The <c>metaViews.ViewId</c> of the form.</param>
    /// <param name="shape">The request body, already checked for shape.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The effects of the event, with every field name in stored casing.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="shape"/> is null.</exception>
    /// <exception cref="ApiProblemException">
    /// 400 <c>bad_request</c>, <c>unknown_field</c> or <c>unsupported_field</c>, as described above.
    /// </exception>
    /// <exception cref="EpiInfo.Domain.Exceptions.FormNotFoundException"><paramref name="viewId"/> is not in <c>metaViews</c>.</exception>
    /// <exception cref="EpiInfo.Domain.Exceptions.DataStoreUnavailableException">The database cannot serve the call.</exception>
    public async Task<FieldEventResponse> RunAsync(int viewId, FieldEventShape shape, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(shape);

        var definition = await store.GetFormAsync(viewId, ct);
        var index = new FormIndex(definition);

        var decoded = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        var typeMessages = new List<string>();
        var unknownNames = new List<string>();

        foreach (var (suppliedName, input) in shape.Values)
        {
            var resolution = index.Resolve(suppliedName);
            switch (resolution)
            {
                case { Class: FieldClass.Unknown }:
                    unknownNames.Add(suppliedName);
                    break;

                case { Class: FieldClass.Data, Field: { } field }:
                    var result = FieldValueCodec.Decode(field.FieldType, input);
                    if (result.Status is DecodeStatus.TypeMismatch or DecodeStatus.NotAnOption)
                    {
                        // An integral option value outside smallint cannot be any option's index and has no value
                        // of the column's type, so reject it here instead of passing it to check code as null.
                        // The message names the field and its expected type, never the value supplied.
                        typeMessages.Add($"{resolution.StoredName}: {ValidationMessages.TypeMessage(field)}");
                    }
                    else
                    {
                        decoded[resolution.StoredName] = result.Value;
                    }

                    break;

                default:
                    // Label, group, unsupported and system names have no value to pass; they are dropped, not
                    // rejected, as on writes.
                    break;
            }
        }

        var target = index.Resolve(shape.FieldName);
        ThrowIfInvalid(typeMessages, unknownNames, target);

        var values = CompleteRecord(index, decoded);
        var program = await store.GetCheckCodeAsync(viewId, ct);

        // Not wrapped in a catch: the interpreter turns every check-code problem into a diagnostic itself, so any
        // exception here is a defect that the exception middleware answers with 500.
        var response = interpreter.Run(definition.Name, program, shape.Event, target.StoredName, values);

        var conversionErrors = new List<Diagnostic>();
        var assigned = ConvertAssignments(index, definition.Name, response.Assigned, conversionErrors);
        IReadOnlyList<Diagnostic> diagnostics = conversionErrors.Count == 0
            ? response.Diagnostics
            : [.. response.Diagnostics, .. conversionErrors];

        CheckCodeDiagnosticLog.Write(logger, diagnostics);
        return response with { Assigned = assigned, Diagnostics = diagnostics };
    }

    /// <summary>Raises the first failing category of the request, with every key of that category.</summary>
    private static void ThrowIfInvalid(List<string> typeMessages, List<string> unknownNames, FieldResolution target)
    {
        if (typeMessages.Count > 0)
        {
            throw ApiProblemException.BadRequest([new FieldErrors("values", typeMessages.AsReadOnly())]);
        }

        if (target.Class == FieldClass.Unknown
            && !unknownNames.Contains(target.StoredName, StringComparer.Ordinal))
        {
            unknownNames.Add(target.StoredName);
        }

        if (unknownNames.Count > 0)
        {
            var errors = unknownNames
                .Select(name => new FieldErrors(name, [ValidationMessages.UnknownField]))
                .ToArray();
            throw ApiProblemException.FromOutcome(OutcomeCodes.UnknownField, errors);
        }

        if (target.Class is FieldClass.NonData or FieldClass.System)
        {
            throw ApiProblemException.FromOutcome(
                OutcomeCodes.UnsupportedField,
                [new FieldErrors(target.StoredName, [ValidationMessages.UnsupportedFieldHere])]);
        }
    }

    /// <summary>
    /// Builds the interpreter's record with each field in <see cref="FormIndex.DataFields"/> under its stored name,
    /// in page, then tab, order. Omitted or explicitly null fields hold null (<c>false</c> for checkboxes);
    /// all other fields hold their decoded values.
    /// </summary>
    /// <remarks>
    /// The record implements <see cref="IAssignmentTargetCheck"/>, so the interpreter rejects an <c>ASSIGN</c>
    /// before applying it if the value cannot be converted to the target data field's JSON scalar.
    /// </remarks>
    private static AssignmentCheckedRecord CompleteRecord(FormIndex index, Dictionary<string, object?> decoded)
    {
        var values = new OrderedDictionary<string, object?>(index.DataFields.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var field in index.DataFields)
        {
            var value = decoded.GetValueOrDefault(field.Name);

            // An empty checkbox reads as unchecked, as a legacy checkbox field reports for a stored NULL, so a
            // program comparing it with (-) sees false.
            if (value is null && field.FieldType == FieldType.Checkbox)
            {
                value = false;
            }

            values[field.Name] = value;
        }

        return new AssignmentCheckedRecord(index, values);
    }

    /// <summary>
    /// Converts the interpreter's assignments, in their order, to the target fields' JSON scalars under the stored
    /// names. An assignment that names no data field, or whose value does not fit the field, is dropped and
    /// reported in <paramref name="errors"/>. Assignments to read-only fields are kept: the client shows them and
    /// the save path drops them.
    /// </summary>
    private static ReadOnlyDictionary<string, object?> ConvertAssignments(
        FormIndex index,
        string formName,
        IReadOnlyDictionary<string, object?> assignments,
        List<Diagnostic> errors)
    {
        var converted = new OrderedDictionary<string, object?>(assignments.Count, StringComparer.Ordinal);
        foreach (var (name, value) in assignments)
        {
            var resolution = index.Resolve(name);
            if (TryConvertAssignment(resolution, value, out var scalar))
            {
                // A null scalar is kept: it is the assignment of (.), which empties the field.
                converted[resolution.StoredName] = scalar;
            }
            else
            {
                // An interpreter that does not check targets can still return an invalid assignment. Its
                // result identifies the field but does not carry the source line of the statement.
                errors.Add(new Diagnostic(
                    DiagnosticSeverity.Error,
                    formName,
                    null,
                    AssignCommand,
                    IAssignmentTargetCheck.RejectionMessage(resolution.StoredName)));
            }
        }

        return new ReadOnlyDictionary<string, object?>(converted);
    }

    private static bool TryConvertAssignment(FieldResolution target, object? value, out object? scalar)
    {
        if (target is { Class: FieldClass.Data, Field: { } field })
        {
            return FieldValueCodec.TryToScalar(field.FieldType, value, out scalar);
        }

        scalar = null;
        return false;
    }

    private sealed class AssignmentCheckedRecord(FormIndex index, OrderedDictionary<string, object?> values)
        : ReadOnlyDictionary<string, object?>(values), IAssignmentTargetCheck
    {
        public bool Accepts(string field, object? value) => TryConvertAssignment(index.Resolve(field), value, out _);
    }
}
