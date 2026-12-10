using EpiInfo.Api.Errors;
using EpiInfo.Api.Http;
using EpiInfo.Domain;
using EpiInfo.Domain.Contracts;
using EpiInfo.Domain.Exceptions;
using EpiInfo.Domain.Metadata;
using EpiInfo.Domain.Permissions;
using EpiInfo.Domain.Validation;

namespace EpiInfo.Api.Services;

/// <summary>
/// Serves the records of a form: the list, the count, a record by position or by id, and the three writes
/// (create, update and soft delete). Reads delegate to the store; only create (POST) and update (PUT) validate
/// values against the form definition before writing.
/// </summary>
/// <remarks>
/// <para>
/// The service reaches the database only through <see cref="IDataStore"/> and <see cref="IFormPermissions"/>; it
/// runs no SQL and no check code. Reads never write. Every outcome the store or a check decides is thrown, never
/// returned: an <see cref="ApiProblemException"/> for the 400, 403, 404 and 409 answers this class chooses, and the
/// store's own exceptions unchanged, so <c>ExceptionMappingMiddleware</c> writes every problem body. Nothing is
/// caught or retried here: a <see cref="DataStoreUnavailableException"/>, with or without an unconfirmed commit,
/// reaches the client as one 503.
/// </para>
/// <para>
/// After the endpoint has checked the request shape, POST and PUT load the form definition (404
/// <c>form_not_found</c>), then check the database login's INSERT or UPDATE permission, respectively (403
/// <c>permission_denied</c>). PUT then reads the stored record (404 <c>record_not_found</c>, 409
/// <c>record_deleted</c>). Next, <see cref="RecordValidator"/> decides <c>unknown_field</c>, drops read-only and
/// non-data values, and decides <c>empty_record</c> (POST only) and <c>validation_failed</c>; only then is the
/// store written. DELETE resolves the form through <see cref="IFormPermissions.GetAsync"/> (404
/// <c>form_not_found</c>) and requires UPDATE permission (403 <c>permission_denied</c>). The service makes no
/// <see cref="IDataStore.GetFormAsync"/> call, pre-reads no record and validates no values.
/// <see cref="IDataStore.SoftDeleteRecordAsync"/> decides 404 <c>record_not_found</c> or 204, including when the
/// record was already deleted.
/// </para>
/// <para>
/// The class holds no mutable state; the composition root creates one per request, sharing that request's store
/// and permission reader. It writes no log: the store's record writer is the only source of write audit events,
/// and no message this class raises carries a value.
/// </para>
/// </remarks>
public sealed class RecordService
{
    // RecordDto.RecStatus of a soft-deleted record; active records carry 1.
    private const int DeletedStatus = 0;

    private readonly IDataStore store;
    private readonly IFormPermissions permissions;

    /// <summary>Creates the service over the application's store and the database login's permissions.</summary>
    /// <param name="store">The persistence seam that reads and writes the form's records.</param>
    /// <param name="permissions">Reads whether the login may insert and update the form's records.</param>
    /// <exception cref="ArgumentNullException">Any argument is null.</exception>
    public RecordService(IDataStore store, IFormPermissions permissions)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(permissions);

        this.store = store;
        this.permissions = permissions;
    }

    /// <summary>Reads one page of the records list, optionally filtered by the contains filter <c>q</c>.</summary>
    /// <param name="viewId">The <c>metaViews.ViewId</c> of the form.</param>
    /// <param name="query">The checked filter, deleted-records flag and paging values.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The requested page of record summaries in <c>UniqueKey</c> order, with the filtered total.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="query"/> is null.</exception>
    /// <exception cref="FormNotFoundException"><paramref name="viewId"/> is not in <c>metaViews</c>.</exception>
    /// <exception cref="DataStoreUnavailableException">The database cannot serve the call.</exception>
    public Task<ListResponse> ListAsync(int viewId, ListQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        return store.ListRecordsAsync(viewId, query.Q, query.IncludeDeleted, query.Page, query.PageSize, ct);
    }

    /// <summary>Counts the records of a form.</summary>
    /// <param name="viewId">The <c>metaViews.ViewId</c> of the form.</param>
    /// <param name="includeDeleted">False to count active records only; true to count every record.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The number of records in the chosen set; 0 for an empty form.</returns>
    /// <exception cref="FormNotFoundException"><paramref name="viewId"/> is not in <c>metaViews</c>.</exception>
    /// <exception cref="DataStoreUnavailableException">The database cannot serve the call.</exception>
    public async Task<CountResponse> CountAsync(int viewId, bool includeDeleted, CancellationToken ct) =>
        new(await store.CountRecordsAsync(viewId, includeDeleted, ct));

    /// <summary>Reads the record at a 1-based position of the set chosen by <paramref name="includeDeleted"/>.</summary>
    /// <remarks>
    /// The position is not range-checked here: the store answers null for a position below 1 or above the count,
    /// and for any position on an empty form, from the same read that would have returned the record.
    /// </remarks>
    /// <param name="viewId">The <c>metaViews.ViewId</c> of the form.</param>
    /// <param name="position">The 1-based ordinal in <c>UniqueKey</c> order, as supplied.</param>
    /// <param name="includeDeleted">False to count positions over active records only; true over every record.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The record, with its position and count over the set its own status selects.</returns>
    /// <exception cref="ApiProblemException">404 <c>position_out_of_range</c>: no record is at that position.</exception>
    /// <exception cref="FormNotFoundException"><paramref name="viewId"/> is not in <c>metaViews</c>.</exception>
    /// <exception cref="DataStoreUnavailableException">The database cannot serve the call.</exception>
    public async Task<RecordDto> GetAtAsync(int viewId, int position, bool includeDeleted, CancellationToken ct) =>
        await store.GetRecordAtAsync(viewId, position, includeDeleted, ct)
        ?? throw ApiProblemException.NotFound(ProblemCodes.PositionOutOfRange);

    /// <summary>Reads one record by its <c>GlobalRecordId</c>, a soft-deleted record included.</summary>
    /// <param name="viewId">The <c>metaViews.ViewId</c> of the form.</param>
    /// <param name="globalRecordId">The record's <c>GlobalRecordId</c>, as supplied.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The record; a deleted record carries <c>recStatus</c> 0.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="globalRecordId"/> is null.</exception>
    /// <exception cref="ApiProblemException">404 <c>record_not_found</c>: the id is not in the form's base table.</exception>
    /// <exception cref="FormNotFoundException"><paramref name="viewId"/> is not in <c>metaViews</c>.</exception>
    /// <exception cref="DataStoreUnavailableException">The database cannot serve the call.</exception>
    public async Task<RecordDto> GetAsync(int viewId, string globalRecordId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(globalRecordId);
        return await store.GetRecordAsync(viewId, globalRecordId, ct)
            ?? throw ApiProblemException.NotFound(ProblemCodes.RecordNotFound);
    }

    /// <summary>Validates the values of a new record and creates it.</summary>
    /// <remarks>
    /// A data field absent from the request, or whose value is dropped, is stored as NULL. Only the typed values the
    /// validator keeps reach the store.
    /// </remarks>
    /// <param name="viewId">The <c>metaViews.ViewId</c> of the form.</param>
    /// <param name="shape">The request's <c>values</c> entries, already checked for shape and duplicate names.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// The created record, read back inside the store's transaction before the commit and returned only once
    /// the commit has succeeded.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="shape"/> is null.</exception>
    /// <exception cref="ApiProblemException">
    /// 403 <c>permission_denied</c> without INSERT permission; 400 <c>unknown_field</c>, <c>empty_record</c> (with
    /// no <c>errors</c> member) or <c>validation_failed</c> from the validator. Nothing is written.
    /// </exception>
    /// <exception cref="FormNotFoundException"><paramref name="viewId"/> is not in <c>metaViews</c>.</exception>
    /// <exception cref="DataStoreUnavailableException">
    /// The database cannot serve the call; <see cref="DataStoreUnavailableException.OutcomeUnknown"/> is true when
    /// the commit was not confirmed.
    /// </exception>
    public async Task<RecordDto> CreateAsync(int viewId, SaveShape shape, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(shape);

        var definition = await store.GetFormAsync(viewId, ct);

        var granted = await permissions.GetAsync(viewId, ct);
        if (!granted.CanInsert)
        {
            throw ApiProblemException.Forbidden();
        }

        var outcome = RecordValidator.ValidateCreate(new FormIndex(definition), shape.Values);
        ThrowIfInvalid(outcome);

        return await store.CreateRecordAsync(viewId, outcome.Values, ct);
    }

    /// <summary>Validates the supplied values of an existing, active record and updates it.</summary>
    /// <remarks>
    /// A data field absent from the request keeps its stored value, which then decides its required check; a field
    /// supplied empty stores NULL. A record deleted between the pre-read and the store's locked read surfaces as the
    /// store's <see cref="RecordDeletedException"/>, answered with the same 409.
    /// </remarks>
    /// <param name="viewId">The <c>metaViews.ViewId</c> of the form.</param>
    /// <param name="globalRecordId">The record's <c>GlobalRecordId</c>, as supplied.</param>
    /// <param name="shape">The request's <c>values</c> entries, already checked for shape and duplicate names.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// The updated record, read back inside the store's transaction before the commit and returned only once
    /// the commit has succeeded.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="globalRecordId"/> or <paramref name="shape"/> is null.</exception>
    /// <exception cref="ApiProblemException">
    /// 403 <c>permission_denied</c> without UPDATE permission, whatever the record's state; 404
    /// <c>record_not_found</c>; 409 <c>record_deleted</c> for a soft-deleted record, decided before validation; 400
    /// <c>unknown_field</c> or <c>validation_failed</c> from the validator. Nothing is written.
    /// </exception>
    /// <exception cref="RecordDeletedException">The record was deleted after the pre-read; nothing is written.</exception>
    /// <exception cref="FormNotFoundException"><paramref name="viewId"/> is not in <c>metaViews</c>.</exception>
    /// <exception cref="DataStoreUnavailableException">
    /// The database cannot serve the call; <see cref="DataStoreUnavailableException.OutcomeUnknown"/> is true when
    /// the commit was not confirmed.
    /// </exception>
    public async Task<RecordDto> UpdateAsync(int viewId, string globalRecordId, SaveShape shape, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(globalRecordId);
        ArgumentNullException.ThrowIfNull(shape);

        var definition = await store.GetFormAsync(viewId, ct);

        // The permission check precedes the pre-read, so an update of an already-deleted record without UPDATE
        // permission is 403, not 409.
        var granted = await permissions.GetAsync(viewId, ct);
        if (!granted.CanUpdate)
        {
            throw ApiProblemException.Forbidden();
        }

        var stored = await store.GetRecordAsync(viewId, globalRecordId, ct)
            ?? throw ApiProblemException.NotFound(ProblemCodes.RecordNotFound);
        if (stored.RecStatus == DeletedStatus)
        {
            throw ApiProblemException.Conflict(ProblemCodes.RecordDeleted);
        }

        var outcome = RecordValidator.ValidateUpdate(new FormIndex(definition), shape.Values, stored);
        ThrowIfInvalid(outcome);

        return await store.UpdateRecordAsync(viewId, globalRecordId, outcome.Values, ct)
            ?? throw ApiProblemException.NotFound(ProblemCodes.RecordNotFound);
    }

    /// <summary>
    /// Soft-deletes an active record by setting <c>RecStatus</c> to 0 on its base row and writing each last-save
    /// stamp (<c>LastSaveLogonName</c>, <c>LastSaveTime</c>) whose column exists.
    /// </summary>
    /// <remarks>
    /// The record is not read first: the store decides, under its own lock, whether the record exists and whether it
    /// was already deleted, in which case it writes nothing and the call still succeeds. Page rows are never
    /// rewritten, and related-view records are not deleted with it.
    /// </remarks>
    /// <param name="viewId">The <c>metaViews.ViewId</c> of the form.</param>
    /// <param name="globalRecordId">The record's <c>GlobalRecordId</c>, as supplied.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>A task that completes when the record is deleted, or was already deleted.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="globalRecordId"/> is null.</exception>
    /// <exception cref="ApiProblemException">
    /// 403 <c>permission_denied</c> without UPDATE permission, whatever the record's state; 404
    /// <c>record_not_found</c> when the id is not in the form's base table. Nothing is written.
    /// </exception>
    /// <exception cref="FormNotFoundException"><paramref name="viewId"/> is not in <c>metaViews</c>.</exception>
    /// <exception cref="DataStoreUnavailableException">
    /// The database cannot serve the call; <see cref="DataStoreUnavailableException.OutcomeUnknown"/> is true when
    /// the commit was not confirmed.
    /// </exception>
    public async Task DeleteAsync(int viewId, string globalRecordId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(globalRecordId);

        // The permission read resolves the form, so an unknown form is still 404 here, and it runs before the store
        // is touched, so deleting an already-deleted record without UPDATE permission is 403, not 204.
        var granted = await permissions.GetAsync(viewId, ct);
        if (!granted.CanUpdate)
        {
            throw ApiProblemException.Forbidden();
        }

        if (!await store.SoftDeleteRecordAsync(viewId, globalRecordId, ct))
        {
            throw ApiProblemException.NotFound(ProblemCodes.RecordNotFound);
        }
    }

    // A failed outcome becomes its 400 in the validator's key order. FromOutcome leaves an empty error list out of
    // the problem, so empty_record carries no errors member.
    private static void ThrowIfInvalid(ValidationOutcome outcome)
    {
        if (outcome.Code is { } code)
        {
            throw ApiProblemException.FromOutcome(code, outcome.Errors);
        }
    }
}
