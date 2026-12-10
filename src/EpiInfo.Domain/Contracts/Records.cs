namespace EpiInfo.Domain.Contracts;

// These records are the exact wire types of the Data Entry API. The JSON options serialise them camelCase,
// the OpenAPI document names its schemas after them, and the web client asserts mutual assignability against
// those schemas. Each record is therefore flat and positional: no base record, attribute, computed or extra
// public property, because any of them would change a schema. Every `values` member is a plain dictionary,
// never a wrapper type, which the schema transformer renders as an object of JSON scalars.
//
// A `values` dictionary maps metaFields.Name, in stored casing, to a JSON scalar only: string (text family),
// double (number), int (option index), bool (checkbox), a "yyyy-MM-dd" string (date) or null for no value.
// It never holds a DateTime, short or JsonElement: FieldValueCodec converts each column family to these
// scalars before a record is built. Record equality compares these dictionaries and lists by reference.

/// <summary>
/// One record of a form, returned by single-record reads (by ID or position), create, and update.
/// </summary>
/// <param name="GlobalRecordId">
/// The base table's <c>GlobalRecordId</c>, a lowercase hyphenated GUID string that identifies the record.
/// </param>
/// <param name="UniqueKey">The base table's identity value, which fixes the record order.</param>
/// <param name="RecStatus">1 for an active record, 0 for a soft-deleted one.</param>
/// <param name="Position">
/// The 1-based ordinal of the record in <c>UniqueKey</c> order: over the active records when
/// <paramref name="RecStatus"/> is 1, and over every record, deleted ones included, when it is 0.
/// </param>
/// <param name="Count">The number of records in the same set that <paramref name="Position"/> counts.</param>
/// <param name="Values">
/// One entry per data field of the form, keyed by <c>metaFields.Name</c> in stored casing, with null for an
/// empty value. Entries are JSON scalars produced by <c>FieldValueCodec</c>.
/// </param>
public sealed record RecordDto(
    string GlobalRecordId,
    int UniqueKey,
    int RecStatus,
    int Position,
    int Count,
    IReadOnlyDictionary<string, object?> Values);

/// <summary>One item of the records list.</summary>
/// <param name="GlobalRecordId">The base table's <c>GlobalRecordId</c>.</param>
/// <param name="UniqueKey">The base table's identity value.</param>
/// <param name="RecStatus">1 for an active record, 0 for a soft-deleted one.</param>
/// <param name="Values">
/// Exactly the fields named in the form definition's <c>gridColumns</c>, keyed in stored casing, with null for
/// an empty value. Entries are JSON scalars produced by <c>FieldValueCodec</c>.
/// </param>
public sealed record RecordSummary(
    string GlobalRecordId,
    int UniqueKey,
    int RecStatus,
    IReadOnlyDictionary<string, object?> Values);

/// <summary>One item of a search response.</summary>
/// <remarks>
/// Declared flat rather than derived from <see cref="RecordSummary"/>: the client type is
/// <c>RecordSummary &amp; { position }</c>, which a flat schema satisfies, while a derived record would make
/// the OpenAPI document describe a polymorphic schema.
/// </remarks>
/// <param name="GlobalRecordId">The base table's <c>GlobalRecordId</c>.</param>
/// <param name="UniqueKey">The base table's identity value.</param>
/// <param name="RecStatus">1 for an active record, 0 for a soft-deleted one.</param>
/// <param name="Position">
/// The 1-based ordinal of the record in <c>UniqueKey</c> order over the set chosen by the search's
/// <c>includeDeleted</c>, counted before the criteria filter that set.
/// </param>
/// <param name="Values">
/// Exactly the fields named in the form definition's <c>gridColumns</c>, keyed in stored casing, with null for
/// an empty value. Entries are JSON scalars produced by <c>FieldValueCodec</c>.
/// </param>
public sealed record SearchResult(
    string GlobalRecordId,
    int UniqueKey,
    int RecStatus,
    int Position,
    IReadOnlyDictionary<string, object?> Values);

/// <summary>The body of a record create (POST) or update (PUT).</summary>
/// <remarks>
/// It describes the request body in the OpenAPI document only. The API reads bodies itself, checking their
/// shape before any value is converted, and never model-binds this record.
/// </remarks>
/// <param name="Values">
/// Field values keyed by field name, matched to <c>metaFields.Name</c> ignoring case. On create an absent
/// field is stored as null; on update an absent field is left unchanged and a null stores no value.
/// </param>
public sealed record SaveRequest(IReadOnlyDictionary<string, object?> Values);

/// <summary>One page of the records list.</summary>
/// <param name="Items">The records of the requested page, in <c>UniqueKey</c> order.</param>
/// <param name="Total">
/// The number of records in the listed set after the optional <c>q</c> filter, counted even when
/// <paramref name="Page"/> lies past the end.
/// </param>
/// <param name="Page">The 1-based page number that was requested.</param>
/// <param name="PageSize">The page size that was requested.</param>
public sealed record ListResponse(IReadOnlyList<RecordSummary> Items, int Total, int Page, int PageSize);

/// <summary>The number of records of a form.</summary>
/// <param name="Count">
/// The number of active records, or of every record when deleted records are included.
/// </param>
public sealed record CountResponse(int Count);
