using EpiInfo.Domain.Contracts;

namespace EpiInfo.Api.Contracts;

/// <summary>
/// The response of <c>GET /api/forms/{viewId}</c>: every member of <see cref="FormDefinition"/>, unchanged,
/// followed by the database login's insert and update permissions on the form's data tables.
/// </summary>
/// <remarks>
/// The exact <see cref="FormDefinition"/> wire type cannot gain members, so the permission-aware response uses
/// this separate API record. It neither derives from nor embeds <see cref="FormDefinition"/>, avoiding an
/// <c>allOf</c> or a nested object in OpenAPI so the client can assert one flat schema as
/// <c>FormDefinition &amp; FormPermissions</c>.
/// </remarks>
/// <param name="ViewId"><c>metaViews.ViewId</c>.</param>
/// <param name="Name"><c>metaViews.Name</c>, in its stored casing.</param>
/// <param name="Pages">Every page of the form, in <c>metaPages.Position</c> order.</param>
/// <param name="GridColumns">
/// The names, in stored casing, of the first 8 data fields in page position, then tab index, order.
/// </param>
/// <param name="UnsupportedCheckCode">The info and warning diagnostics for the form's check code.</param>
/// <param name="CanInsert">
/// True only when <c>HAS_PERMS_BY_NAME</c> returns 1 for <c>INSERT</c> on the form's base table and every
/// resolved page table for the login of <c>ConnectionStrings:EpiInfo</c>. A missing or <c>NULL</c> result denies
/// the corresponding flag; a duplicate result row denies both. If any declared page is unresolved and the login
/// is neither <c>sysadmin</c> nor <c>dbo</c>, both flags are false because its catalog view is not authoritative.
/// When false, the client disables New and Save of a new record, and <c>POST /api/forms/{viewId}/records</c>
/// returns 403 <c>permission_denied</c>.
/// </param>
/// <param name="CanUpdate">
/// True only when <c>HAS_PERMS_BY_NAME</c> returns 1 for <c>UPDATE</c> on the base table and every resolved page
/// table for the same login, subject to the result and catalog rules described for <c>CanInsert</c>. When false,
/// the client disables Save of an existing record and Delete, and <c>PUT</c> and <c>DELETE</c> of a record
/// return 403 <c>permission_denied</c>.
/// </param>
public sealed record FormDefinitionWithPermissions(
    int ViewId,
    string Name,
    IReadOnlyList<PageDef> Pages,
    IReadOnlyList<string> GridColumns,
    IReadOnlyList<Diagnostic> UnsupportedCheckCode,
    bool CanInsert,
    bool CanUpdate);
