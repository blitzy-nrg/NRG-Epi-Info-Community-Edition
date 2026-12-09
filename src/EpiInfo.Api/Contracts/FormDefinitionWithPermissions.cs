using EpiInfo.Api.Services;
using EpiInfo.Domain.Contracts;
using EpiInfo.Domain.Exceptions;
using EpiInfo.Domain.Permissions;

namespace EpiInfo.Api.Contracts;

// The exact FormDefinition wire type may not gain members, so the permission-aware response is this separate
// API record rather than a change to the Domain record. It repeats the FormDefinition members, in the same
// order and with the same types, and adds the two permissions. It neither derives from nor embeds
// FormDefinition: either would give the OpenAPI document an allOf or a nested object instead of the one flat
// schema the web client asserts as FormDefinition & FormPermissions. It carries no attribute, because the API's
// JSON options and schema transformer decide every wire name and required flag. The P2 composition stays here
// so the P0 form service does not depend on permission awareness.

/// <summary>
/// The response of <c>GET /api/forms/{viewId}</c> when permission awareness is delivered: every member of
/// <see cref="FormDefinition"/>, unchanged, followed by the database login's insert and update permissions on
/// the form's data tables.
/// </summary>
/// <remarks>
/// <see cref="FormDefinition"/> itself stays the exact contract type; only the form endpoint answers with this
/// record. Build it with <see cref="ReadAsync"/>.
/// </remarks>
/// <param name="ViewId"><c>metaViews.ViewId</c>.</param>
/// <param name="Name"><c>metaViews.Name</c>, in its stored casing.</param>
/// <param name="Pages">Every page of the form, in <c>metaPages.Position</c> order.</param>
/// <param name="GridColumns">
/// The names, in stored casing, of the first 8 data fields in page position, then tab index, order.
/// </param>
/// <param name="UnsupportedCheckCode">The info and warning diagnostics for the form's check code.</param>
/// <param name="CanInsert">
/// True only when the login of <c>ConnectionStrings:EpiInfo</c> holds INSERT on the form's base table and on
/// every page table. When false, the client disables New and Save of a new record, and
/// <c>POST /api/forms/{viewId}/records</c> returns 403 <c>permission_denied</c>.
/// </param>
/// <param name="CanUpdate">
/// True only when that login holds UPDATE on the base table and on every page table. When false, the client
/// disables Save of an existing record and Delete, and <c>PUT</c> and <c>DELETE</c> of a record return 403
/// <c>permission_denied</c>.
/// </param>
public sealed record FormDefinitionWithPermissions(
    int ViewId,
    string Name,
    IReadOnlyList<PageDef> Pages,
    IReadOnlyList<string> GridColumns,
    IReadOnlyList<Diagnostic> UnsupportedCheckCode,
    bool CanInsert,
    bool CanUpdate)
{
    /// <summary>Reads one form's definition and the database login's permissions on its data tables.</summary>
    /// <remarks>
    /// This is the only way the P2 <c>GET /api/forms/{viewId}</c> handler builds its response. A P0-only build
    /// answers with <see cref="FormService.GetDefinitionAsync"/> and declares <see cref="FormDefinition"/>.
    /// The definition is read first so an unknown form is reported before any permission read.
    /// </remarks>
    /// <param name="forms">The service that reads the form definition and fills its diagnostics.</param>
    /// <param name="permissions">The reader of the login's permissions on the form's data tables.</param>
    /// <param name="viewId">The <c>metaViews.ViewId</c> of the form.</param>
    /// <param name="ct">Cancels the reads.</param>
    /// <returns>The form's definition with its diagnostics, followed by the two permissions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="forms"/> or <paramref name="permissions"/> is null.</exception>
    /// <exception cref="FormNotFoundException"><paramref name="viewId"/> is not in <c>metaViews</c>.</exception>
    /// <exception cref="DataStoreUnavailableException">The database cannot serve either read.</exception>
    /// <exception cref="OperationCanceledException">The read was cancelled.</exception>
    public static async Task<FormDefinitionWithPermissions> ReadAsync(
        FormService forms, IFormPermissions permissions, int viewId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(forms);
        ArgumentNullException.ThrowIfNull(permissions);

        var definition = await forms.GetDefinitionAsync(viewId, ct);
        var granted = await permissions.GetAsync(viewId, ct);
        return From(definition, granted);
    }

    /// <summary>
    /// Builds the response from a form definition whose <see cref="FormDefinition.UnsupportedCheckCode"/> is
    /// already filled and the permissions read for the same form.
    /// </summary>
    /// <remarks>
    /// The definition's members are copied by reference, without filtering or reordering, so the response
    /// lists exactly what <paramref name="definition"/> lists.
    /// </remarks>
    /// <param name="definition">The definition to repeat.</param>
    /// <param name="permissions">The login's permissions on the form's data tables.</param>
    /// <returns>The definition's members followed by <paramref name="permissions"/>.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="definition"/> or <paramref name="permissions"/> is null.
    /// </exception>
    public static FormDefinitionWithPermissions From(FormDefinition definition, FormPermissions permissions)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(permissions);

        return new FormDefinitionWithPermissions(
            definition.ViewId,
            definition.Name,
            definition.Pages,
            definition.GridColumns,
            definition.UnsupportedCheckCode,
            permissions.CanInsert,
            permissions.CanUpdate);
    }
}
