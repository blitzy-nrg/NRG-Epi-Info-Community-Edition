using EpiInfo.Domain.Contracts;

namespace EpiInfo.Domain;

/// <summary>
/// The persistence seam of the Data Entry application. Every read and write of collected records, and every
/// metadata read the API services make, goes through the store, so the API services never run SQL and the
/// contract tests can run over an in-memory implementation.
/// </summary>
/// <remarks>
/// <para>
/// The permission boundary <see cref="EpiInfo.Domain.Permissions.IFormPermissions"/> has its own SQL Server
/// implementation. Its <c>PermissionReader</c> reads the form structure through <c>MetadataReader</c> to
/// resolve the base and page table names it checks with <c>HAS_PERMS_BY_NAME</c>.
/// </para>
/// <para>
/// The member list is the application's fixed store contract; implementations (<c>SqlServerDataStore</c>
/// over SQL Server, and the in-memory fake of the API tests) honour every rule below, so the services can
/// map outcomes to responses without knowing which store they hold.
/// </para>
/// <list type="bullet">
/// <item><description>
/// <b>Unknown form.</b> Every member that takes a <c>viewId</c>, <see cref="GetFormAsync"/> included, throws
/// <see cref="EpiInfo.Domain.Exceptions.FormNotFoundException"/> for an id that is not in <c>metaViews</c>
/// (404 <c>form_not_found</c>).
/// </description></item>
/// <item><description>
/// <b>Unavailable.</b> The store throws <see cref="EpiInfo.Domain.Exceptions.DataStoreUnavailableException"/>
/// for availability failures such as an unreachable server, a login failure, a deadlock (error 1205),
/// a timeout, a missing connection string or a refused application lock (503 <c>database_unavailable</c>).
/// A failure before commit starts leaves nothing committed. If the connection did not open, there is no
/// transaction; otherwise the store rolls back any still-open transaction and suppresses rollback failures.
/// Cancellation of <c>ct</c> before commit starts follows the same cleanup and propagates
/// <see cref="OperationCanceledException"/>. Any other exception propagates unchanged (500).
/// Once commit starts, it is awaited without cancellation; a confirmed commit returns its result even
/// if <c>ct</c> was cancelled meanwhile. If the commit is not confirmed, the store does not roll back and
/// throws the unavailable exception with
/// <see cref="EpiInfo.Domain.Exceptions.DataStoreUnavailableException.OutcomeUnknown"/> set to <c>true</c>,
/// because the server may have applied the write.
/// </description></item>
/// <item><description>
/// <b>Order and sets.</b> Records are ordered by <c>UniqueKey</c> ascending. With <c>includeDeleted</c>
/// false, records with <c>RecStatus</c> 0 are left out of counts, positions, lists and search; with it true
/// every record counts, which reproduces the legacy order and count.
/// </description></item>
/// <item><description>
/// <b>Record positions.</b> A <see cref="RecordDto"/>'s <see cref="RecordDto.Position"/> and
/// <see cref="RecordDto.Count"/> are over the active records when its <see cref="RecordDto.RecStatus"/> is 1,
/// and over every record when it is 0, whichever set the call selected the record from.
/// </description></item>
/// <item><description>
/// <b>Reads never write.</b> No read member issues an INSERT or UPDATE, runs check code or recomputes a
/// stored value; the values it returns are the stored values.
/// </description></item>
/// <item><description>
/// <b>Validated input.</b> Field names, values and criteria arrive already validated by the domain layer. The
/// store does no validation of its own, takes table and column names only from the metadata it reads, and
/// binds every value as a parameter.
/// </description></item>
/// </list>
/// </remarks>
public interface IDataStore
{
    /// <summary>Lists every form of the configured database, one summary per <c>metaViews</c> row.</summary>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The forms with their ids, stored names and page counts.</returns>
    /// <exception cref="EpiInfo.Domain.Exceptions.DataStoreUnavailableException">The database cannot serve the call.</exception>
    Task<IReadOnlyList<FormSummary>> ListFormsAsync(CancellationToken ct);

    /// <summary>Reads the structure of one form from its metadata and physical schema.</summary>
    /// <remarks>
    /// Pages are in <c>metaPages.Position</c> order and fields in <c>TabIndex</c> order.
    /// <see cref="FormDefinition.GridColumns"/> names the first 8 data fields in page position, then
    /// <c>TabIndex</c>, order. <see cref="FormDefinition.UnsupportedCheckCode"/> is always empty: the API fills
    /// it from the interpreter. A data field whose column, or whose page table, is missing or ambiguous in the
    /// catalog is returned as unsupported and is never read or written.
    /// </remarks>
    /// <param name="viewId">The <c>metaViews.ViewId</c> of the form.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The form definition, with stored casing for every name.</returns>
    /// <exception cref="EpiInfo.Domain.Exceptions.FormNotFoundException"><paramref name="viewId"/> is not in <c>metaViews</c>.</exception>
    /// <exception cref="InvalidOperationException">The form's base table does not exist (500).</exception>
    /// <exception cref="EpiInfo.Domain.Exceptions.DataStoreUnavailableException">The database cannot serve the call.</exception>
    Task<FormDefinition> GetFormAsync(int viewId, CancellationToken ct);            // unsupportedCheckCode is empty

    /// <summary>Reads the form's check-code program from <c>metaViews.CheckCode</c>.</summary>
    /// <param name="viewId">The <c>metaViews.ViewId</c> of the form.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// The exact text within <see cref="CheckCodeLimits.MaxProgramLength"/>, or null for missing or in-limit blank text.
    /// Oversized text is represented by its first <see cref="CheckCodeLimits.MaxProgramLength"/> plus one UTF-16 code
    /// units, even if blank. The interpreter rejects this prefix without running it.
    /// </returns>
    /// <exception cref="EpiInfo.Domain.Exceptions.FormNotFoundException"><paramref name="viewId"/> is not in <c>metaViews</c>.</exception>
    /// <exception cref="EpiInfo.Domain.Exceptions.DataStoreUnavailableException">The database cannot serve the call.</exception>
    Task<string?> GetCheckCodeAsync(int viewId, CancellationToken ct);              // null when the form has no program

    /// <summary>Counts the records of a form.</summary>
    /// <param name="viewId">The <c>metaViews.ViewId</c> of the form.</param>
    /// <param name="includeDeleted">False to count active records only; true to count every record.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The number of base-table rows in the chosen set; 0 for an empty form.</returns>
    /// <exception cref="EpiInfo.Domain.Exceptions.FormNotFoundException"><paramref name="viewId"/> is not in <c>metaViews</c>.</exception>
    /// <exception cref="EpiInfo.Domain.Exceptions.DataStoreUnavailableException">The database cannot serve the call.</exception>
    Task<int> CountRecordsAsync(int viewId, bool includeDeleted, CancellationToken ct);

    /// <summary>Reads one page of the records list, optionally filtered by <paramref name="q"/>.</summary>
    /// <remarks>
    /// Items are in <c>UniqueKey</c> order and their values hold exactly the form's <c>gridColumns</c>.
    /// <see cref="ListResponse.Total"/> counts the filtered set from the same committed state as the items, even
    /// when <paramref name="page"/> lies past the end, and <see cref="ListResponse.Page"/> and
    /// <see cref="ListResponse.PageSize"/> repeat the arguments.
    /// </remarks>
    /// <param name="viewId">The <c>metaViews.ViewId</c> of the form.</param>
    /// <param name="q">
    /// Null or blank for no filter. Otherwise a contains match over the text form of each <c>gridColumns</c>
    /// field: a LIKE pattern of <c>%</c>, then <paramref name="q"/> with its LIKE metacharacters escaped by the
    /// rule of <c>SearchCriterionParser</c>, then <c>%</c>. Case follows the column collation. The API has
    /// already rejected a value whose pattern exceeds the LIKE limit.
    /// </param>
    /// <param name="includeDeleted">False to list active records only; true to list every record.</param>
    /// <param name="page">The 1-based page number, already validated as at least 1.</param>
    /// <param name="pageSize">The number of items per page, already validated as 1 to 200.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The requested page of record summaries and the filtered total.</returns>
    /// <exception cref="EpiInfo.Domain.Exceptions.FormNotFoundException"><paramref name="viewId"/> is not in <c>metaViews</c>.</exception>
    /// <exception cref="EpiInfo.Domain.Exceptions.DataStoreUnavailableException">The database cannot serve the call.</exception>
    Task<ListResponse> ListRecordsAsync(int viewId, string? q, bool includeDeleted, int page, int pageSize, CancellationToken ct);

    /// <summary>Reads the record at a 1-based position of the set chosen by <paramref name="includeDeleted"/>.</summary>
    /// <remarks>
    /// The returned record's <see cref="RecordDto.Position"/> and <see cref="RecordDto.Count"/> follow its own
    /// status, so with <paramref name="includeDeleted"/> true an active record reports its active-set position
    /// and the active count.
    /// </remarks>
    /// <param name="viewId">The <c>metaViews.ViewId</c> of the form.</param>
    /// <param name="position">The 1-based ordinal in <c>UniqueKey</c> order; any integer is accepted.</param>
    /// <param name="includeDeleted">False to count positions over active records only; true over every record.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// The record with a value for every data field, or null when <paramref name="position"/> is below 1 or above
    /// the count, which covers every position on an empty form (404 <c>position_out_of_range</c>).
    /// </returns>
    /// <exception cref="EpiInfo.Domain.Exceptions.FormNotFoundException"><paramref name="viewId"/> is not in <c>metaViews</c>.</exception>
    /// <exception cref="EpiInfo.Domain.Exceptions.DataStoreUnavailableException">The database cannot serve the call.</exception>
    Task<RecordDto?> GetRecordAtAsync(int viewId, int position, bool includeDeleted, CancellationToken ct);

    /// <summary>Reads one record by its <c>GlobalRecordId</c>, a soft-deleted record included.</summary>
    /// <param name="viewId">The <c>metaViews.ViewId</c> of the form.</param>
    /// <param name="globalRecordId">The base table's <c>GlobalRecordId</c> of the record.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// The record with a value for every data field and <see cref="RecordDto.RecStatus"/> 0 when it is deleted,
    /// or null when the id is not in the form's base table (404 <c>record_not_found</c>).
    /// </returns>
    /// <exception cref="EpiInfo.Domain.Exceptions.FormNotFoundException"><paramref name="viewId"/> is not in <c>metaViews</c>.</exception>
    /// <exception cref="EpiInfo.Domain.Exceptions.DataStoreUnavailableException">The database cannot serve the call.</exception>
    Task<RecordDto?> GetRecordAsync(int viewId, string globalRecordId, CancellationToken ct);

    /// <summary>Creates a record in one transaction.</summary>
    /// <remarks>
    /// The base row gets a new lowercase hyphenated GUID as <c>GlobalRecordId</c>, <c>RecStatus</c> 1, a NULL
    /// <c>FKEY</c>, and every first-save and last-save stamp column that exists, all set from one save stamp.
    /// Then one row per page table is written, keyed by that <c>GlobalRecordId</c>. A data field absent from
    /// <paramref name="values"/> is stored as NULL. A failure before commit starts leaves no committed base
    /// or page row. If <see cref="EpiInfo.Domain.Exceptions.DataStoreUnavailableException.OutcomeUnknown"/>
    /// is <c>true</c>, the record may already exist; check for it before resending the create.
    /// </remarks>
    /// <param name="viewId">The <c>metaViews.ViewId</c> of the form.</param>
    /// <param name="values">
    /// Validated values keyed by the stored <c>metaFields.Name</c> of data fields only, with read-only fields
    /// removed. Each value is null or the CLR type of its column family: <see cref="string"/>,
    /// <see cref="double"/>, <see cref="bool"/>, <see cref="short"/> or <see cref="DateTime"/>. Only these keys
    /// are written.
    /// </param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The created record, read inside the transaction and returned only after the commit.</returns>
    /// <exception cref="EpiInfo.Domain.Exceptions.FormNotFoundException"><paramref name="viewId"/> is not in <c>metaViews</c>.</exception>
    /// <exception cref="EpiInfo.Domain.Exceptions.DataStoreUnavailableException">
    /// The database cannot serve the call and nothing was committed
    /// (<see cref="EpiInfo.Domain.Exceptions.DataStoreUnavailableException.OutcomeUnknown"/> is <c>false</c>);
    /// or the commit was not confirmed and the write may have been applied (<c>true</c>).
    /// </exception>
    Task<RecordDto> CreateRecordAsync(int viewId, IReadOnlyDictionary<string, object?> values, CancellationToken ct);

    /// <summary>Updates an active record in one transaction.</summary>
    /// <remarks>
    /// The base row's last-save stamp columns that exist are set; <c>FKEY</c>, <c>RecStatus</c> and the
    /// first-save stamps never change. A page table is touched only when at least one of its fields is supplied,
    /// and a missing page row is then inserted with the supplied columns. A data field absent from
    /// <paramref name="values"/> is left unchanged, and one present with null stores NULL.
    /// </remarks>
    /// <param name="viewId">The <c>metaViews.ViewId</c> of the form.</param>
    /// <param name="globalRecordId">The base table's <c>GlobalRecordId</c> of the record.</param>
    /// <param name="values">
    /// Validated values keyed by the stored <c>metaFields.Name</c> of data fields only, with read-only fields
    /// removed, each null or the CLR type of its column family, as for <see cref="CreateRecordAsync"/>.
    /// </param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// The updated record, read inside the transaction and returned only after the commit; or null, with nothing
    /// written, when the id is not in the form's base table (404 <c>record_not_found</c>).
    /// </returns>
    /// <exception cref="EpiInfo.Domain.Exceptions.FormNotFoundException"><paramref name="viewId"/> is not in <c>metaViews</c>.</exception>
    /// <exception cref="EpiInfo.Domain.Exceptions.RecordDeletedException">
    /// The record has <c>RecStatus</c> 0; nothing is written (409 <c>record_deleted</c>).
    /// </exception>
    /// <exception cref="EpiInfo.Domain.Exceptions.DataStoreUnavailableException">
    /// The database cannot serve the call and nothing was committed
    /// (<see cref="EpiInfo.Domain.Exceptions.DataStoreUnavailableException.OutcomeUnknown"/> is <c>false</c>);
    /// or the commit was not confirmed and the write may have been applied (<c>true</c>).
    /// </exception>
    Task<RecordDto?> UpdateRecordAsync(int viewId, string globalRecordId, IReadOnlyDictionary<string, object?> values, CancellationToken ct);

    /// <summary>Soft-deletes a record in one transaction.</summary>
    /// <remarks>
    /// An active record gets <c>RecStatus</c> 0 and the last-save stamp columns that exist; its page rows are not
    /// rewritten. A record that is already deleted is left exactly as stored.
    /// </remarks>
    /// <param name="viewId">The <c>metaViews.ViewId</c> of the form.</param>
    /// <param name="globalRecordId">The base table's <c>GlobalRecordId</c> of the record.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// True when the record exists, including one that was already deleted and for which nothing was written
    /// (204); false when the id is not in the form's base table (404 <c>record_not_found</c>).
    /// </returns>
    /// <exception cref="EpiInfo.Domain.Exceptions.FormNotFoundException"><paramref name="viewId"/> is not in <c>metaViews</c>.</exception>
    /// <exception cref="EpiInfo.Domain.Exceptions.DataStoreUnavailableException">
    /// The database cannot serve the call and nothing was committed
    /// (<see cref="EpiInfo.Domain.Exceptions.DataStoreUnavailableException.OutcomeUnknown"/> is <c>false</c>);
    /// or the commit was not confirmed and the write may have been applied (<c>true</c>).
    /// </exception>
    Task<bool> SoftDeleteRecordAsync(int viewId, string globalRecordId, CancellationToken ct);

    /// <summary>Finds the records that match every criterion.</summary>
    /// <remarks>
    /// Items are in <c>UniqueKey</c> order, at most 200 of them, and their values hold exactly the form's
    /// <c>gridColumns</c>. Each item's <see cref="SearchResult.Position"/> is its ordinal in the set chosen by
    /// <paramref name="includeDeleted"/>, counted before the criteria filter that set.
    /// <see cref="SearchResponse.Total"/> counts every match, and <see cref="SearchResponse.Truncated"/> is true
    /// exactly when it exceeds 200. No match gives no items, a total of 0 and no truncation. No record is left
    /// out for being the caller's current record.
    /// </remarks>
    /// <param name="viewId">The <c>metaViews.ViewId</c> of the form.</param>
    /// <param name="criteria">
    /// A non-empty list accepted by <c>SearchCriteriaValidator</c>: stored field names of supported data fields,
    /// each named once, with operands that parse by the rules of <c>SearchCriterionParser</c>. The criteria are
    /// combined with AND.
    /// </param>
    /// <param name="includeDeleted">False to search active records only; true to search every record.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The matching record summaries with their positions, the total and the truncation flag.</returns>
    /// <exception cref="EpiInfo.Domain.Exceptions.FormNotFoundException"><paramref name="viewId"/> is not in <c>metaViews</c>.</exception>
    /// <exception cref="EpiInfo.Domain.Exceptions.DataStoreUnavailableException">The database cannot serve the call.</exception>
    Task<SearchResponse> SearchAsync(int viewId, IReadOnlyList<SearchCriterion> criteria, bool includeDeleted, CancellationToken ct);

    /// <summary>Checks that the database answers a trivial query (<c>SELECT 1</c>); <c>/health</c> uses it.</summary>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>A task that completes when the database has answered.</returns>
    /// <exception cref="EpiInfo.Domain.Exceptions.DataStoreUnavailableException">
    /// The database does not answer, or no connection string is configured.
    /// </exception>
    Task PingAsync(CancellationToken ct);
}
