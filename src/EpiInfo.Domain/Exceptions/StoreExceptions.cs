namespace EpiInfo.Domain.Exceptions;

// Every exception here carries one fixed sentence as its Message and offers no constructor that
// accepts message text, so SQL text, connection-string content, object names, ids and field values
// can never reach a log entry or a response detail through Message. The provider exception, when
// there is one, travels only as InnerException, and its own Message is never copied.

/// <summary>
/// Thrown when a form id is not in <c>metaViews</c>. The API maps it to 404 <c>form_not_found</c>.
/// </summary>
/// <remarks>
/// Every <c>IDataStore</c> member that takes a <c>viewId</c>, <c>GetFormAsync</c> included, throws it
/// for an id that is not in <c>metaViews</c>. The API's query-parameter parsing also throws it, with
/// the parameterless constructor, for a <c>viewId</c> route value that is not a 32-bit integer,
/// because such a value cannot name a form.
/// </remarks>
public sealed class FormNotFoundException : Exception
{
    /// <summary>The fixed message of every instance.</summary>
    public const string DefaultMessage = "The form was not found.";

    /// <summary>
    /// Creates the exception for a form id that is not known, or that is not a valid id at all.
    /// </summary>
    public FormNotFoundException()
        : base(DefaultMessage)
    {
    }

    /// <summary>Creates the exception for the form id <paramref name="viewId"/>, which is not in <c>metaViews</c>.</summary>
    /// <param name="viewId">The requested form id, kept in <see cref="ViewId"/> and never in the message.</param>
    public FormNotFoundException(int viewId)
        : base(DefaultMessage)
    {
        ViewId = viewId;
    }

    /// <summary>Creates the exception with the failure that revealed the unknown form.</summary>
    /// <param name="innerException">The underlying exception, or null.</param>
    public FormNotFoundException(Exception? innerException)
        : base(DefaultMessage, innerException)
    {
    }

    /// <summary>The requested form id, or null when the caller did not supply one.</summary>
    public int? ViewId { get; }
}

/// <summary>
/// Thrown when a record to be updated has <c>RecStatus</c> 0. The API maps it to 409 <c>record_deleted</c>.
/// </summary>
/// <remarks>
/// <c>IDataStore.UpdateRecordAsync</c> throws it when the locked base row is soft-deleted, after rolling
/// back with nothing written. The API's record service also throws it when its pre-read of the stored
/// record finds <c>recStatus</c> 0. Deleted records stay readable, and no restore exists.
/// </remarks>
public sealed class RecordDeletedException : Exception
{
    /// <summary>The fixed message of every instance.</summary>
    public const string DefaultMessage = "The record has been deleted.";

    /// <summary>Creates the exception for an update of a soft-deleted record.</summary>
    public RecordDeletedException()
        : base(DefaultMessage)
    {
    }

    /// <summary>Creates the exception with the failure that revealed the deleted record.</summary>
    /// <param name="innerException">The underlying exception, or null.</param>
    public RecordDeletedException(Exception? innerException)
        : base(DefaultMessage, innerException)
    {
    }
}

/// <summary>
/// Thrown when SQL Server cannot serve a store call or a commit attempt is not confirmed. The API maps
/// it to 503 <c>database_unavailable</c> with no <c>Retry-After</c> header.
/// </summary>
/// <remarks>
/// <para>
/// A missing connection string raises this exception before any connection attempt. The failure classifier
/// wraps any <c>SqlException</c> raised while opening the connection (including when the server is
/// unreachable) or a connection-acquisition <see cref="TimeoutException"/>. No transaction exists in these
/// cases. For pre-commit failures after opening, the classifier wraps a failed login (error 18456),
/// a database that cannot be opened (4060), a deadlock (1205), a command timeout (error -2),
/// a <see cref="TimeoutException"/>, or an error of class 20 or above. The store raises this exception directly
/// for a negative <c>sp_getapplock</c> result. On failure before a commit attempt, the store attempts to
/// roll back any still-open transaction and suppresses rollback failures. If the provider's commit call
/// throws, the SQL session raises this exception without classifying the failure or explicitly rolling
/// back. The underlying provider, timeout or commit exception is kept as <see cref="Exception.InnerException"/>;
/// there is none for a missing connection string or a refused application lock.
/// </para>
/// <para>
/// When <see cref="OutcomeUnknown"/> is <c>true</c>, the server may have applied the commit. The API then
/// answers with the detail <see cref="OutcomeUnknownMessage"/> and the header <c>Save-Outcome: unknown</c>.
/// Otherwise it returns the ordinary 503 without a <c>Save-Outcome</c> header. The API never retries.
/// </para>
/// </remarks>
public sealed class DataStoreUnavailableException : Exception
{
    /// <summary>The fixed message when the call failed before anything could be committed.</summary>
    public const string DefaultMessage = "The database is unavailable.";

    /// <summary>
    /// The fixed message when a commit was attempted but not confirmed; the API returns it as the 503 detail.
    /// </summary>
    public const string OutcomeUnknownMessage =
        "The database did not confirm the save; reload the record before saving again.";

    /// <summary>Creates the exception for an unavailable database, with nothing committed.</summary>
    public DataStoreUnavailableException()
        : base(DefaultMessage)
    {
    }

    /// <summary>Creates the exception for an unavailable database, with nothing committed.</summary>
    /// <param name="innerException">The underlying provider or timeout exception, or null.</param>
    public DataStoreUnavailableException(Exception? innerException)
        : base(DefaultMessage, innerException)
    {
    }

    /// <summary>Creates the exception, stating whether a commit may have been applied.</summary>
    /// <param name="innerException">The underlying provider, timeout or commit exception, or null.</param>
    /// <param name="outcomeUnknown">
    /// True when committing the transaction threw; the message is then <see cref="OutcomeUnknownMessage"/>
    /// instead of <see cref="DefaultMessage"/>.
    /// </param>
    public DataStoreUnavailableException(Exception? innerException, bool outcomeUnknown)
        : base(outcomeUnknown ? OutcomeUnknownMessage : DefaultMessage, innerException)
    {
        OutcomeUnknown = outcomeUnknown;
    }

    /// <summary>
    /// <c>true</c> when a commit was attempted but not confirmed, so the write may or may not have been applied.
    /// <c>false</c> for store failures before any commit was attempted, so the call committed nothing.
    /// If the connection never opened, there was no transaction. On a pre-commit failure inside a transaction,
    /// the store attempts rollback unless the server has already ended it.
    /// </summary>
    public bool OutcomeUnknown { get; }
}
