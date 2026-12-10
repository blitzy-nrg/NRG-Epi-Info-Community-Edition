using Microsoft.Data.SqlClient;

namespace EpiInfo.Data;

/// <summary>
/// Configuration of the SQL Server store and the hooks through which it reports
/// to its host. Every member is set once through an object initializer, so one
/// instance is safely shared by every request.
/// </summary>
/// <remarks>
/// This project references no configuration, options or logging package. The API
/// binds the settings itself and supplies each reporting need as a plain delegate.
/// The type keeps the default <see cref="object.ToString"/>, so formatting an
/// instance never reveals <see cref="ConnectionString"/>.
/// </remarks>
public sealed class DataStoreOptions
{
    /// <summary>
    /// The command timeout, in seconds, used when <c>Database:CommandTimeoutSeconds</c>
    /// is not configured.
    /// </summary>
    /// <remarks>
    /// Legacy <c>Epi.Data.SqlServer/SqlDatabase.cs</c> hard-codes 1,500 seconds on its
    /// select, insert and update commands (L103, L171-172). A web request must not hang
    /// for 25 minutes, so the default is 30 seconds, an intentional change.
    /// </remarks>
    public const int DefaultCommandTimeoutSeconds = 30;

    /// <summary>The smallest accepted <see cref="CommandTimeoutSeconds"/>.</summary>
    /// <remarks>SqlClient reads a timeout of 0 as "wait indefinitely", so 0 is refused.</remarks>
    public const int MinimumCommandTimeoutSeconds = 1;

    /// <summary>
    /// The SQL Server connection string, from <c>ConnectionStrings:EpiInfo</c>
    /// (environment variable <c>ConnectionStrings__EpiInfo</c>).
    /// </summary>
    /// <remarks>
    /// Null or blank when that setting is unset. The store is still constructed, and
    /// every call then throws <c>DataStoreUnavailableException</c> before any
    /// connection is attempted, so data endpoints and <c>/health</c> answer 503.
    /// A zero <c>Connect Timeout</c> is rejected per call before opening. The positive
    /// setting, or SqlClient's 15-second default, is capped at <see cref="CommandTimeoutSeconds"/>
    /// because SqlClient also uses it for transaction lifecycle operations. The pool defaults to
    /// <c>Pool Blocking Period=NeverBlock</c>, so cached failures do not delay recovery. The pool
    /// attempts one new connection at a time. During an outage, queued requests wait their turn
    /// and can wait a multiple of the effective connect timeout. Outage failures still surface as
    /// <c>DataStoreUnavailableException</c> (503). For fast failure from the cache, explicitly set
    /// <c>Pool Blocking Period=AlwaysBlock</c>; the store preserves explicit settings.
    /// The value carries credentials: it is never logged, never placed in an exception
    /// message and never returned by <see cref="object.ToString"/>.
    /// </remarks>
    public string? ConnectionString { get; init; }

    /// <summary>
    /// The timeout, in seconds, that every command of the store carries
    /// (<c>Database:CommandTimeoutSeconds</c>, environment variable
    /// <c>Database__CommandTimeoutSeconds</c>). Defaults to
    /// <see cref="DefaultCommandTimeoutSeconds"/>; legacy used 1,500 seconds.
    /// </summary>
    /// <remarks>
    /// A command that exceeds it fails with SqlClient error -2, which the store reports
    /// as <c>DataStoreUnavailableException</c> after rolling back. The wait for the
    /// per-form write lock is bounded by the same value. The store constructors refuse
    /// values below <see cref="MinimumCommandTimeoutSeconds"/> through <see cref="Validate"/>.
    /// </remarks>
    public int CommandTimeoutSeconds { get; init; } = DefaultCommandTimeoutSeconds;

    /// <summary>
    /// Receives the audit event of each write: once after every committed create,
    /// update and soft delete, and once after the rollback of a delete of a record
    /// that was already deleted (<see cref="WriteAudit.DeleteUnchanged"/>).
    /// </summary>
    /// <remarks>
    /// The record writer is the only audit source and decides each event while it holds
    /// the record's lock. The event carries the form id, the record id and the operation,
    /// never a field value. The API maps it to one <c>Information</c> entry in the
    /// category <c>EpiInfo.Audit</c>. An exception thrown by the sink is swallowed,
    /// because the write it reports has already completed. Null means no audit output.
    /// </remarks>
    public Action<WriteAudit>? AuditSink { get; init; }

    /// <summary>
    /// Receives the type name of an exception thrown during transaction rollback,
    /// transaction cleanup or connection release. The store suppresses these failures
    /// to preserve the primary failure or result.
    /// </summary>
    /// <remarks>
    /// Only the exception type is passed (its full name when available), never a message:
    /// a provider message can quote SQL text, object names or values. An exception thrown
    /// by the sink is swallowed. Null means the suppressed failure is not reported.
    /// </remarks>
    public Action<string>? RollbackFailureSink { get; init; }

    /// <summary>Test seam: called immediately before disposing the SQL connection. Null in production.</summary>
    /// <remarks>
    /// Only tests set it, through <c>InternalsVisibleTo</c>, to force a release failure. The store still
    /// disposes the connection and reports the exception type to <see cref="RollbackFailureSink"/>.
    /// </remarks>
    internal Action? ConnectionReleaseObserver { get; init; }

    /// <summary>
    /// Test seam: called immediately before each INSERT or UPDATE statement of a write
    /// is sent, with the table about to be written, the record id and the live write
    /// transaction. Null in production.
    /// </summary>
    /// <remarks>
    /// Only tests set it, through <c>InternalsVisibleTo</c>: the transactional-save test
    /// (SC-7) queries through <see cref="WriteStep.Transaction"/> and then throws to force
    /// a failure between two statements of one save. An exception thrown by the observer
    /// propagates unchanged and rolls the write back.
    /// </remarks>
    internal Action<WriteStep>? WriteObserver { get; init; }

    /// <summary>
    /// Checks the settings that the store cannot work without. The store and
    /// permission-reader constructors call it, so the rule lives in one place.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <see cref="CommandTimeoutSeconds"/> is below <see cref="MinimumCommandTimeoutSeconds"/>.
    /// </exception>
    /// <remarks>
    /// A missing <see cref="ConnectionString"/> is deliberately accepted: the API must
    /// start without one and report 503 on each call instead.
    /// </remarks>
    internal void Validate()
    {
        if (CommandTimeoutSeconds < MinimumCommandTimeoutSeconds)
        {
            throw new ArgumentOutOfRangeException(
                nameof(CommandTimeoutSeconds),
                CommandTimeoutSeconds,
                "The command timeout must be at least 1 second; SqlClient reads 0 as no timeout.");
        }
    }
}

/// <summary>
/// The audit event of one write, reported through <see cref="DataStoreOptions.AuditSink"/>.
/// It never carries a field value.
/// </summary>
/// <param name="ViewId">The form's <c>metaViews.ViewId</c>.</param>
/// <param name="GlobalRecordId">The written record's <c>GlobalRecordId</c>, as stored.</param>
/// <param name="Operation">
/// One of <see cref="Create"/>, <see cref="Update"/>, <see cref="Delete"/> and
/// <see cref="DeleteUnchanged"/>.
/// </param>
public sealed record WriteAudit(int ViewId, string GlobalRecordId, string Operation)
{
    /// <summary>A new record was inserted and committed.</summary>
    public const string Create = "create";

    /// <summary>An existing active record was updated and committed.</summary>
    public const string Update = "update";

    /// <summary>An active record was soft-deleted (<c>RecStatus</c> set to 0) and committed.</summary>
    public const string Delete = "delete";

    /// <summary>
    /// A delete reached a record that was already deleted: the transaction was rolled
    /// back and nothing, stamps included, was written.
    /// </summary>
    public const string DeleteUnchanged = "delete-unchanged";
}

/// <summary>
/// One statement of a write, reported to <see cref="DataStoreOptions.WriteObserver"/>
/// just before it is sent.
/// </summary>
/// <param name="Table">
/// The catalog spelling of the table about to be written, unquoted (for example
/// <c>FoodHistory3</c>).
/// </param>
/// <param name="GlobalRecordId">The id of the record being written.</param>
/// <param name="Transaction">
/// The live write transaction. An observer may run read-only queries through it on its
/// <see cref="SqlTransaction.Connection"/>; it must not commit, roll back or dispose it.
/// </param>
internal sealed record WriteStep(string Table, string GlobalRecordId, SqlTransaction Transaction);
