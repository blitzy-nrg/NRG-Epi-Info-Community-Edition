using EpiInfo.Api.Errors;
using EpiInfo.Domain;
using EpiInfo.Domain.Contracts;
using EpiInfo.Domain.Metadata;
using EpiInfo.Domain.Search;

namespace EpiInfo.Api.Services;

/// <summary>
/// Runs a Find: checks a search request's criteria against the form definition and passes the accepted criteria,
/// under stored field names, to the store.
/// </summary>
/// <remarks>
/// <para>
/// The service only orchestrates. <see cref="SearchCriteriaValidator"/> decides every criteria outcome, and the
/// store parses the raw operands again, applies the 200-item cap and computes <c>total</c>, <c>truncated</c> and
/// each item's <c>position</c>, so no search rule is restated here and values travel as the raw strings the
/// caller sent.
/// </para>
/// <para>
/// Legacy <c>FindRecordDialog</c> split a value on <c>" or "</c> into an OR group and left the current record out
/// of its own results. Neither is carried: a criterion is one operand, criteria combine with AND, and the stateless
/// API has no current record to exclude.
/// </para>
/// <para>
/// It only reads, holds no mutable state and writes no log, so no criterion value can reach a log entry. The
/// composition root creates one per request, sharing that request's store.
/// </para>
/// </remarks>
public sealed class SearchService
{
    private readonly IDataStore store;

    /// <summary>Creates the service over the application's store.</summary>
    /// <param name="store">The persistence seam that supplies the form definition and runs the search.</param>
    /// <exception cref="ArgumentNullException"><paramref name="store"/> is null.</exception>
    public SearchService(IDataStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        this.store = store;
    }

    /// <summary>Validates a search request against its form and returns the matching records.</summary>
    /// <remarks>
    /// The form is resolved before the criteria are checked, so an unknown form is 404 whatever the criteria hold.
    /// The first failing criteria category is reported with all of its keys, in this order: <c>unknown_field</c>
    /// (each name as supplied), <c>unsupported_field</c> (a label, group, unsupported or system field), then
    /// <c>invalid_criteria</c> (an empty list under the key <c>criteria</c>, a field named twice, or an operand
    /// that does not parse), the other keys being stored field names.
    /// </remarks>
    /// <param name="viewId">The <c>metaViews.ViewId</c> of the form.</param>
    /// <param name="request">The request body, already checked for shape.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// At most 200 matching record summaries in <c>UniqueKey</c> order, with their positions in the set chosen by
    /// <see cref="SearchRequest.IncludeDeleted"/>, the total number of matches and the truncation flag.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is null.</exception>
    /// <exception cref="ApiProblemException">
    /// 400 <c>unknown_field</c>, <c>unsupported_field</c> or <c>invalid_criteria</c>, as described above.
    /// </exception>
    /// <exception cref="EpiInfo.Domain.Exceptions.FormNotFoundException"><paramref name="viewId"/> is not in <c>metaViews</c>.</exception>
    /// <exception cref="EpiInfo.Domain.Exceptions.DataStoreUnavailableException">The database cannot serve the call.</exception>
    public async Task<SearchResponse> SearchAsync(int viewId, SearchRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var definition = await store.GetFormAsync(viewId, ct);

        var outcome = SearchCriteriaValidator.Validate(new FormIndex(definition), request.Criteria);
        if (!outcome.IsValid)
        {
            throw ApiProblemException.FromOutcome(outcome.Code!, outcome.Errors);
        }

        return await store.SearchAsync(viewId, outcome.Criteria, request.IncludeDeleted, ct);
    }
}
