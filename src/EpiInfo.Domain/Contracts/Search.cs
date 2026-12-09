namespace EpiInfo.Domain.Contracts;

// These records are the exact wire types of POST /api/forms/{viewId}/records/search. Like the records of
// Records.cs they are flat and positional, with no attribute and no extra public member, because the OpenAPI
// document names its schemas after them and the web client asserts mutual assignability against those schemas.
// They carry no behaviour: SearchCriterionParser parses criterion values and SearchCriteriaValidator checks them.

/// <summary>One search criterion: a field and the value it must match.</summary>
/// <param name="Field">
/// The field name. In a request it is the name as supplied, matched to <c>metaFields.Name</c> ignoring case.
/// Once <c>SearchCriteriaValidator</c> has accepted the criteria it is the stored <c>metaFields.Name</c>, the
/// form that <c>IDataStore.SearchAsync</c> receives.
/// </param>
/// <param name="Value">
/// The raw criterion text, operator prefix included (for example <c>"&gt;=5"</c>); null and the empty string
/// both mean an empty value. It stays a string at every layer, so the API and the store parse it by one rule.
/// </param>
public sealed record SearchCriterion(string Field, string? Value);

// Trap: the default value of IncludeDeleted reaches the OpenAPI schema as "default": false, and openapi-typescript
// 7 turns a member with a default into a required one (includeDeleted: boolean), which breaks the client's
// includeDeleted?: boolean assertion. The schema transformer must drop that default as well as the member's
// required flag. The C# default stays so that new SearchRequest(criteria) searches active records only.
/// <summary>The body of <c>POST /api/forms/{viewId}/records/search</c>.</summary>
/// <remarks>
/// It describes the request body in the OpenAPI document only. The API reads bodies itself, checking their
/// shape before any value is converted, and never model-binds this record.
/// </remarks>
/// <param name="Criteria">The criteria, combined with AND; each field appears at most once.</param>
/// <param name="IncludeDeleted">
/// Whether soft-deleted records are searched and counted in positions; false when the member is absent. It is a
/// non-nullable <see cref="bool"/> so that the document describes an optional boolean, never a nullable one.
/// </param>
public sealed record SearchRequest(IReadOnlyList<SearchCriterion> Criteria, bool IncludeDeleted = false);

/// <summary>The result of a search.</summary>
/// <param name="Items">The matching records in <c>UniqueKey</c> order, at most 200 of them.</param>
/// <param name="Total">The number of matching records, including any beyond the 200 returned.</param>
/// <param name="Truncated">
/// True exactly when <paramref name="Total"/> exceeds 200, so that <paramref name="Items"/> holds only the first
/// 200 matches.
/// </param>
public sealed record SearchResponse(IReadOnlyList<SearchResult> Items, int Total, bool Truncated);
