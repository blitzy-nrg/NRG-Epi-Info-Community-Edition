using EpiInfo.Data.Sql;
using EpiInfo.Domain.Exceptions;
using Microsoft.Data.SqlClient;
using Xunit;

namespace EpiInfo.Data.Tests;

/// <summary>
/// Database-free tests of the store's one failure rule: which failures become
/// <see cref="DataStoreUnavailableException"/> (503) and which propagate unchanged (500). They cover the error
/// numbers and classes, a refused connection on a closed loopback port, a missing connection string, an
/// open-time configuration error and entry cancellation.
/// </summary>
/// <remarks>
/// No test reads, asserts on or prints the text of a provider exception, which can quote statement text,
/// object names or values: failures are judged by type, number and class only.
/// </remarks>
public sealed class SqlFailureClassifierTests
{
    // Nothing listens on port 1 of the loopback interface, so opening fails with no SQL Server running.
    private const string ClosedLoopbackDataSource = "127.0.0.1,1";

    // The class is an int and cast at the call: InlineData carries int literals, and the rule takes the byte
    // that SqlException.Class and SqlError.Class report.
    [Theory]
    [InlineData(-2, 11)]      // command or connection timeout
    [InlineData(1205, 13)]    // deadlock victim
    [InlineData(18456, 14)]   // login failed
    [InlineData(4060, 11)]    // database cannot be opened
    [InlineData(50000, 20)]   // class 20 or above is enough on its own
    [InlineData(50000, 21)]
    [InlineData(50000, 25)]
    public void IsUnavailable_is_true_for_an_availability_error_after_open(int number, int errorClass)
    {
        Assert.True(SqlFailureClassifier.IsUnavailable(number, (byte)errorClass, duringOpen: false));
    }

    [Theory]
    [InlineData(0, 20)]       // unreachable server: SqlClient's own number 0
    [InlineData(0, 11)]
    [InlineData(547, 16)]     // a number that is ordinary after open
    [InlineData(53, 20)]      // named pipes provider: could not open a connection
    [InlineData(10061, 11)]   // connection refused
    public void IsUnavailable_is_true_for_any_error_raised_while_opening(int number, int errorClass)
    {
        Assert.True(SqlFailureClassifier.IsUnavailable(number, (byte)errorClass, duringOpen: true));
    }

    [Theory]
    [InlineData(547, 16)]     // constraint violation
    [InlineData(2627, 14)]    // duplicate key
    [InlineData(208, 16)]     // invalid object name
    [InlineData(8152, 16)]    // string or binary data would be truncated
    [InlineData(229, 14)]     // permission denied: a 500 until permission awareness is delivered
    [InlineData(0, 19)]       // class 19 is below the fatal range
    public void IsUnavailable_is_false_for_an_ordinary_error_after_open(int number, int errorClass)
    {
        Assert.False(SqlFailureClassifier.IsUnavailable(number, (byte)errorClass, duringOpen: false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Classify_wraps_a_timeout_with_a_known_outcome(bool duringOpen)
    {
        var timeout = new TimeoutException();

        var unavailable = Assert.IsType<DataStoreUnavailableException>(SqlFailureClassifier.Classify(timeout, duringOpen));
        Assert.Same(timeout, unavailable.InnerException);
        Assert.False(unavailable.OutcomeUnknown);
    }

    [Theory]
    // The failure a write observer forces between two statements propagates unchanged (SC-7).
    [InlineData(typeof(InvalidOperationException), false)]
    // SqlClient raises this type while opening for both a pool-wait time-out and options that parse to nothing,
    // and provider text is never read to tell them apart.
    [InlineData(typeof(InvalidOperationException), true)]
    // Cancellation is never a 503.
    [InlineData(typeof(OperationCanceledException), false)]
    [InlineData(typeof(OperationCanceledException), true)]
    // Only SqlException and TimeoutException are classified, even while opening.
    [InlineData(typeof(ArgumentException), true)]
    [InlineData(typeof(FormNotFoundException), false)]
    [InlineData(typeof(RecordDeletedException), false)]
    public void Classify_returns_a_failure_that_is_not_an_availability_failure_unchanged(Type failureType, bool duringOpen)
    {
        var failure = (Exception)Activator.CreateInstance(failureType)!;

        Assert.Same(failure, SqlFailureClassifier.Classify(failure, duringOpen));
    }

    [Fact]
    public void Classify_returns_an_unconfirmed_commit_unchanged_so_its_unknown_outcome_survives()
    {
        var unconfirmed = new DataStoreUnavailableException(new TimeoutException(), outcomeUnknown: true);

        var classified = SqlFailureClassifier.Classify(unconfirmed, duringOpen: false);

        Assert.Same(unconfirmed, classified);
        Assert.True(unconfirmed.OutcomeUnknown);
    }

    [Fact]
    public void MissingConnectionString_is_unavailable_with_a_fixed_message_and_a_known_outcome()
    {
        var unavailable = SqlFailureClassifier.MissingConnectionString();

        Assert.False(unavailable.OutcomeUnknown);
        Assert.Null(unavailable.InnerException);
        AssertHoldsNoConnectionText(unavailable.Message, "Server=", "Data Source", "Password");
    }

    [Fact(Timeout = 60000)]
    public async Task PingAsync_on_a_closed_loopback_port_is_unavailable_with_a_fixed_message()
    {
        var store = new SqlServerDataStore(new DataStoreOptions { ConnectionString = ClosedPortConnectionString() });

        var unavailable = await CaptureAsync<DataStoreUnavailableException>(() => store.PingAsync(CancellationToken.None));

        Assert.False(unavailable.OutcomeUnknown);
        Assert.IsType<SqlException>(unavailable.InnerException);
        AssertHoldsNoConnectionText(unavailable.Message, "127.0.0.1", "Server=", "probe");
    }

    [Fact(Timeout = 60000)]
    public async Task Classify_wraps_a_refused_connection_raised_while_opening()
    {
        await using var connection = new SqlConnection(ClosedPortConnectionString());

        var refused = await CaptureAsync<SqlException>(() => connection.OpenAsync(CancellationToken.None));

        // The number itself is platform-dependent, so only the rule's verdict is asserted.
        Assert.True(SqlFailureClassifier.IsUnavailable(refused.Number, refused.Class, duringOpen: true));
        var unavailable = Assert.IsType<DataStoreUnavailableException>(SqlFailureClassifier.Classify(refused, duringOpen: true));
        Assert.Same(refused, unavailable.InnerException);
        Assert.False(unavailable.OutcomeUnknown);
    }

    [Theory(Timeout = 60000)]
    [InlineData(0)]
    [InlineData(2)]
    public async Task Sql_error_facts_capture_the_provider_numbers_at_any_chain_depth(int wrapperCount)
    {
        await using var connection = new SqlConnection(ClosedPortConnectionString());
        var refused = await CaptureAsync<SqlException>(() => connection.OpenAsync(CancellationToken.None));
        Exception failure = refused;
        for (var index = 0; index < wrapperCount; index++)
        {
            failure = new InvalidOperationException(null, failure);
        }

        Assert.Equal(new SqlErrorFacts(refused.Number, refused.Class), SqlErrorFacts.FromException(failure));
    }

    [Fact]
    public void Sql_error_facts_are_absent_without_a_provider_exception()
    {
        var failure = new DataStoreUnavailableException(new TimeoutException());

        Assert.Null(SqlErrorFacts.FromException(failure));
    }

    // Construction must succeed, because the API starts without a connection string; every call then fails
    // before any connection is attempted, so no inner exception exists.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Every_call_without_a_connection_string_is_unavailable(string? connectionString)
    {
        var store = new SqlServerDataStore(new DataStoreOptions { ConnectionString = connectionString });

        var ping = await CaptureAsync<DataStoreUnavailableException>(() => store.PingAsync(CancellationToken.None));
        var list = await CaptureAsync<DataStoreUnavailableException>(() => store.ListFormsAsync(CancellationToken.None));

        foreach (var unavailable in new[] { ping, list })
        {
            Assert.False(unavailable.OutcomeUnknown);
            Assert.Null(unavailable.InnerException);
        }
    }

    [Theory]
    [InlineData(";")]
    [InlineData(" ;; ")]
    public async Task WithConnectionAsync_preserves_an_open_time_configuration_error(string connectionString)
    {
        var session = new SqlSession(new DataStoreOptions { ConnectionString = connectionString });
        var workInvoked = false;

        await CaptureAsync<InvalidOperationException>(() => session.WithConnectionAsync(_ =>
        {
            workInvoked = true;
            return Task.CompletedTask;
        }, CancellationToken.None));

        Assert.False(workInvoked);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("   ", false)]
    [InlineData(null, true)]
    public async Task Already_cancelled_call_throws_before_running_work(string? connectionString, bool useClosedPort)
    {
        if (useClosedPort)
        {
            connectionString = ClosedPortConnectionString();
        }

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var session = new SqlSession(new DataStoreOptions { ConnectionString = connectionString });
        var workRan = false;

        var failure = await Assert.ThrowsAsync<OperationCanceledException>(() => session.WithConnectionAsync(
            _ =>
            {
                workRan = true;
                return Task.FromResult(1);
            },
            cancellation.Token));

        Assert.Equal(cancellation.Token, failure.CancellationToken);
        Assert.False(workRan);
    }

    // Built only through the builder and with no credential: the connection is refused before any login, and the
    // repository's secret scan admits no credential literal. Pooling is off, so a failed attempt starts no pool
    // blocking period that could carry into the next test.
    private static string ClosedPortConnectionString() =>
        new SqlConnectionStringBuilder
        {
            DataSource = ClosedLoopbackDataSource,
            InitialCatalog = "EpiRehearsal",
            UserID = "probe",
            ConnectTimeout = 3,
            ConnectRetryCount = 0,
            TrustServerCertificate = true,
            Pooling = false,
        }.ConnectionString;

    // Returns the exception of exactly type T that the call raised. Any other outcome fails with type names only,
    // so a failing assertion never prints provider text, even when that text arrives wrapped.
    private static async Task<T> CaptureAsync<T>(Func<Task> call)
        where T : Exception
    {
        Exception? raised = null;
        try
        {
            await call();
        }
        catch (Exception ex)
        {
            raised = ex;
        }

        if (raised is T expected && raised.GetType() == typeof(T))
        {
            return expected;
        }

        Assert.Fail(raised is null
            ? $"Expected {typeof(T).FullName}, but the call completed."
            : $"Expected {typeof(T).FullName}, but {raised.GetType().FullName} was thrown.");
        throw new System.Diagnostics.UnreachableException();
    }

    // Our own exception's message is a fixed sentence chosen by code; it must carry no connection text.
    private static void AssertHoldsNoConnectionText(string message, params string[] fragments)
    {
        foreach (var fragment in fragments)
        {
            Assert.DoesNotContain(fragment, message, StringComparison.OrdinalIgnoreCase);
        }
    }
}
