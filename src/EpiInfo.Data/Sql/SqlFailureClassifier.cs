using EpiInfo.Domain.Exceptions;
using Microsoft.Data.SqlClient;

namespace EpiInfo.Data.Sql;

/// <summary>
/// The one rule that decides whether a failure of the SQL Server store means "the database is
/// unavailable" (<see cref="DataStoreUnavailableException"/>, which the API answers with 503
/// <c>database_unavailable</c>) or is unexpected (the exception propagates unchanged, and the API answers
/// with 500 <c>internal_error</c>).
/// </summary>
/// <remarks>
/// <para>
/// Only <c>SqlSession</c> applies it, once per failed call and after any rollback; no reader or writer
/// classifies a failure on its own. Cancellation and an unconfirmed commit are settled by the session
/// before it asks this class.
/// </para>
/// <para>
/// The decision uses only the exception's type, <see cref="SqlException.Number"/>,
/// <see cref="SqlException.Class"/> and the number and class of each entry of
/// <see cref="SqlException.Errors"/>. Provider text is never read, copied or wrapped, because it can quote
/// statement text, object names or field values: the classified exception travels only as the
/// <see cref="Exception.InnerException"/> of a <see cref="DataStoreUnavailableException"/>, whose message is
/// a fixed sentence. Legacy did the opposite: it wrapped every open failure in an
/// <c>ApplicationException</c> and copied the provider message, with the statement text, into its own
/// exception.
/// </para>
/// </remarks>
internal static class SqlFailureClassifier
{
    /// <summary>SqlClient's error number for a command, or a connection attempt, that ran out of time.</summary>
    internal const int TimeoutNumber = -2;

    /// <summary>The transaction was chosen as a deadlock victim; the server has already rolled it back.</summary>
    internal const int DeadlockVictimNumber = 1205;

    /// <summary>The login failed for the configured credentials.</summary>
    internal const int LoginFailedNumber = 18456;

    /// <summary>The database named by the connection cannot be opened (missing, offline or not permitted).</summary>
    internal const int DatabaseCannotBeOpenedNumber = 4060;

    /// <summary>
    /// The lowest error class (severity) SQL Server uses for fatal errors, which end the connection or
    /// signal a resource or server fault rather than a problem with the statement.
    /// </summary>
    internal const byte FatalErrorClass = 20;

    /// <summary>
    /// The pure rule over one error's number and class, kept apart from <see cref="Classify"/> because a
    /// <see cref="SqlException"/> cannot be constructed outside SqlClient.
    /// </summary>
    /// <param name="number">The SQL Server or SqlClient error number.</param>
    /// <param name="errorClass">The error class (severity), 0 to 25.</param>
    /// <param name="duringOpen">
    /// True when the error was raised while the connection was being opened: every provider error at that
    /// point means the server could not be reached or would not accept the connection.
    /// </param>
    /// <returns>
    /// True when <paramref name="duringOpen"/> is true, when <paramref name="number"/> is a timeout (-2), a
    /// deadlock (1205), a failed login (18456) or a database that cannot be opened (4060), or when
    /// <paramref name="errorClass"/> is <see cref="FatalErrorClass"/> or above.
    /// </returns>
    internal static bool IsUnavailable(int number, byte errorClass, bool duringOpen) =>
        duringOpen
        || number is TimeoutNumber or DeadlockVictimNumber or LoginFailedNumber or DatabaseCannotBeOpenedNumber
        || errorClass >= FatalErrorClass;

    /// <summary>
    /// Classifies a failure of one store call.
    /// </summary>
    /// <param name="ex">The exception the call raised.</param>
    /// <param name="duringOpen">True when it was raised while the connection was being opened.</param>
    /// <returns>
    /// <paramref name="ex"/> itself when it is already a <see cref="DataStoreUnavailableException"/>
    /// (so its <see cref="DataStoreUnavailableException.OutcomeUnknown"/> is kept) or when it is not an
    /// availability failure; otherwise a new <see cref="DataStoreUnavailableException"/> holding
    /// <paramref name="ex"/> as its inner exception, with
    /// <see cref="DataStoreUnavailableException.OutcomeUnknown"/> false. The caller rethrows the same
    /// instance with its stack trace preserved.
    /// </returns>
    /// <remarks>
    /// Availability failures are: a <see cref="SqlException"/> raised while opening, or whose own or any
    /// listed error satisfies <see cref="IsUnavailable"/>; a <see cref="TimeoutException"/>. Everything
    /// else, such as a permission error, a constraint violation, truncation, a conversion overflow,
    /// <see cref="FormNotFoundException"/>, <see cref="RecordDeletedException"/>,
    /// <see cref="OperationCanceledException"/>, an open-time configuration error such as
    /// <see cref="InvalidOperationException"/> or an exception from a test's write observer, is returned
    /// unchanged. <see cref="SqlSession"/> bounds acquisition in two steps: its admission gate and
    /// SqlClient's own pool wait. Admission raises <see cref="TimeoutException"/> on expiration. For
    /// SqlClient's wait, the session raises <see cref="TimeoutException"/> only for an exact
    /// <see cref="InvalidOperationException"/> from the uncancelled provider open after validation and
    /// admission, at the effective <c>Connect Timeout</c> bound. Neither step matches provider text.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="ex"/> is null.</exception>
    internal static Exception Classify(Exception ex, bool duringOpen)
    {
        ArgumentNullException.ThrowIfNull(ex);

        return ex switch
        {
            DataStoreUnavailableException => ex,
            SqlException sql when IsUnavailable(sql.Number, sql.Class, duringOpen) || AnyErrorUnavailable(sql.Errors) =>
                new DataStoreUnavailableException(ex),
            TimeoutException => new DataStoreUnavailableException(ex),
            _ => ex,
        };
    }

    /// <summary>
    /// The unavailable exception for a call made while no connection string is configured, raised before
    /// any connection is attempted. The API still starts in that state, and every data endpoint answers 503.
    /// </summary>
    /// <returns>A new <see cref="DataStoreUnavailableException"/> with no inner exception.</returns>
    internal static DataStoreUnavailableException MissingConnectionString() => new();

    // The first entry also drives SqlException.Number and Class; a later entry can carry the decisive error,
    // for example a deadlock reported after an informational message.
    private static bool AnyErrorUnavailable(SqlErrorCollection errors)
    {
        foreach (SqlError error in errors)
        {
            if (IsUnavailable(error.Number, error.Class, duringOpen: false))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>Redacted numeric facts about a SQL Server failure, without provider text or types.</summary>
/// <param name="Number">The provider's error number.</param>
/// <param name="Class">The provider's error class (severity).</param>
public readonly record struct SqlErrorFacts(int Number, byte Class)
{
    /// <summary>
    /// Reads the number and class of the first SQL Server exception on the <see cref="Exception.InnerException"/>
    /// chain, starting with <paramref name="failure"/> itself. Returns null when there is none.
    /// </summary>
    public static SqlErrorFacts? FromException(Exception? failure)
    {
        for (Exception? current = failure; current is not null; current = current.InnerException)
        {
            if (current is SqlException sql)
            {
                return new SqlErrorFacts(sql.Number, sql.Class);
            }
        }

        return null;
    }
}
