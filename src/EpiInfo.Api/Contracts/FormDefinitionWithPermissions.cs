using EpiInfo.Domain.Contracts;

namespace EpiInfo.Api.Contracts;

// The exact FormDefinition wire type may not gain members, so the permission-aware response is this separate
// API record rather than a change to the Domain record. It repeats the FormDefinition members, in the same
// order and with the same types, and adds the two permissions. It neither derives from nor embeds
// FormDefinition: either would give the OpenAPI document an allOf or a nested object instead of the one flat
// schema the web client asserts as FormDefinition & FormPermissions. It carries no attribute, because the API's
// JSON options and schema transformer decide every wire name and required flag.

/// <summary>
/// The response of <c>GET /api/forms/{viewId}</c>: every member of <see cref="FormDefinition"/>, unchanged,
/// followed by the database login's insert and update permissions on the form's data tables.
/// </summary>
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
    bool CanUpdate);
