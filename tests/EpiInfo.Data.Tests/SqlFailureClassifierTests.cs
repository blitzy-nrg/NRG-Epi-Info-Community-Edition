using EpiInfo.Data.Sql;
using EpiInfo.Domain.Exceptions;
using Microsoft.Data.SqlClient;
using Xunit;

namespace EpiInfo.Data.Tests;

/// <summary>Verifies SQL connection failure classification and entry cancellation without a database.</summary>
public sealed class SqlFailureClassifierTests
{
    [Theory]
    [InlineData(";")]
    [InlineData(" ;; ")]
    public async Task WithConnectionAsync_preserves_an_open_time_configuration_error(string connectionString)
    {
        var session = new SqlSession(new DataStoreOptions { ConnectionString = connectionString });
        var workInvoked = false;

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            try
            {
                await session.WithConnectionAsync(_ =>
                {
                    workInvoked = true;
                    return Task.CompletedTask;
                }, CancellationToken.None);
            }
            catch (Exception ex) when (ex.GetType() != typeof(InvalidOperationException))
            {
                // An assertion failure must not print the provider exception, even when it was wrapped.
                Assert.Fail($"Unexpected connection-open exception type: {ex.GetType().FullName}.");
            }
        });

        Assert.False(workInvoked);
    }

    [Fact]
    public void Classifier_returns_an_open_time_invalid_operation_unchanged()
    {
        var failure = new InvalidOperationException();

        Assert.Same(failure, SqlFailureClassifier.Classify(failure, duringOpen: true));
    }

    [Fact]
    public void Classifier_wraps_an_open_time_timeout_with_a_known_outcome()
    {
        var timeout = new TimeoutException();

        var unavailable = Assert.IsType<DataStoreUnavailableException>(SqlFailureClassifier.Classify(timeout, duringOpen: true));
        Assert.Same(timeout, unavailable.InnerException);
        Assert.False(unavailable.OutcomeUnknown);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("   ", false)]
    [InlineData(null, true)]
    public async Task Already_cancelled_call_throws_before_running_work(string? connectionString, bool useClosedPort)
    {
        if (useClosedPort)
        {
            connectionString = new SqlConnectionStringBuilder
            {
                DataSource = "127.0.0.1,1",
                ConnectTimeout = 3,
                ConnectRetryCount = 0,
                TrustServerCertificate = true,
                Pooling = false,
            }.ConnectionString;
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
}
