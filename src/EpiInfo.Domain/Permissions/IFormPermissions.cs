using EpiInfo.Domain.Exceptions;

namespace EpiInfo.Domain.Permissions;

/// <summary>
/// Reads whether the database login may insert and update the records of a form.
/// </summary>
/// <remarks>
/// <para>
/// The store contract has no permission member and API services never run SQL, so permissions have
/// this boundary of their own: the Data project implements it, reading permissions with
/// <c>HAS_PERMS_BY_NAME</c>, and the API registers it beside the store.
/// </para>
/// <para>
/// After checking the request shape and resolving the form, and before every other step of a write,
/// the API requires <see cref="FormPermissions.CanInsert"/> to create a record and
/// <see cref="FormPermissions.CanUpdate"/> to update or delete one. A false value is a 403
/// <c>permission_denied</c> with nothing written, whatever the record's state, so updating or deleting
/// an already-deleted record without <see cref="FormPermissions.CanUpdate"/> is 403, not 409 or 204.
/// </para>
/// </remarks>
public interface IFormPermissions
{
    /// <summary>
    /// Returns the insert and update permissions that the login of <c>ConnectionStrings:EpiInfo</c>
    /// holds on the data tables of the form <paramref name="viewId"/>.
    /// </summary>
    /// <remarks>The call only reads: it writes nothing and runs no check code.</remarks>
    /// <param name="viewId">The form's <c>metaViews.ViewId</c>.</param>
    /// <param name="ct">
    /// Cancels the read; a cancelled token surfaces as <see cref="OperationCanceledException"/>.
    /// </param>
    /// <returns>The login's permissions on the form's base table and every page table.</returns>
    /// <exception cref="FormNotFoundException">
    /// <paramref name="viewId"/> is not in <c>metaViews</c>, as for every store member; the API answers
    /// 404 <c>form_not_found</c>.
    /// </exception>
    /// <exception cref="DataStoreUnavailableException">
    /// The server is unreachable, the login fails, a deadlock (error 1205) occurs or a command times out;
    /// the API answers 503 <c>database_unavailable</c>. Any other failure propagates unchanged (500).
    /// </exception>
    Task<FormPermissions> GetAsync(int viewId, CancellationToken ct);
}

/// <summary>The insert and update permissions of the database login on the data tables of one form.</summary>
/// <param name="CanInsert">
/// True only when the login holds INSERT on the form's base table, named by <c>metaViews.Name</c>, and on
/// every page table, named by <c>metaViews.Name</c> followed by the page's <c>PageId</c>.
/// </param>
/// <param name="CanUpdate">
/// True only when the login holds UPDATE on the base table and on every page table, evaluated
/// independently of <paramref name="CanInsert"/>.
/// </param>
public sealed record FormPermissions(bool CanInsert, bool CanUpdate);
