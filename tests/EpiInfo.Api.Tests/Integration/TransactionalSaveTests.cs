using System.Data;
using Dapper;
using EpiInfo.Api.Tests.Infrastructure;
using EpiInfo.Data;
using EpiInfo.Data.Sql;
using Microsoft.Data.SqlClient;
using Xunit;

namespace EpiInfo.Api.Tests.Integration;

/// <summary>Verifies transaction cleanup before the next call takes a SQL Server connection from the pool.</summary>
[Collection(IntegrationCollection.Name)]
[Trait("Category", "Integration")]
public sealed class TransactionalSaveTests(IntegrationFixture fixture) : IDisposable
{
    private const int ReadCommittedLevel = 2;
    private const int SerializableLevel = 4;
    private const string IsolationLevelSql =
        "SELECT CAST([transaction_isolation_level] AS int) FROM sys.dm_exec_sessions WHERE [session_id] = @@SPID";

    private readonly string _connectionString = new SqlConnectionStringBuilder(fixture.Database.ConnectionString)
    {
        ApplicationName = $"EpiInfo.TransactionalSaveTests/{Guid.NewGuid():N}",
        Pooling = true,
        MinPoolSize = 0,
        MaxPoolSize = 1,
        MultipleActiveResultSets = false,
    }.ConnectionString;

    [Fact]
    public async Task FailedIsolationResetDiscardsThePhysicalConnection()
    {
        var suppressed = new List<string>();
        var session = CreateSession(suppressed.Add);
        IDataReader? reader = null;
        (Guid ConnectionId, int Level) before;
        try
        {
            before = await session.WithConnectionAsync(
                runner => runner.InTransactionAsync(IsolationLevel.Serializable, async transactionRunner =>
                {
                    var state = await ReadSessionStateAsync(transactionRunner);
                    reader = await OpenBlockingReaderAsync(transactionRunner);
                    return TransactionResult.Rollback(state);
                }),
                CancellationToken.None);
        }
        finally
        {
            // Leave the reader active until the session has attempted transaction and connection cleanup.
            reader?.Dispose();
        }

        Assert.Equal(SerializableLevel, before.Level);
        Assert.NotEmpty(suppressed);
        Assert.All(suppressed, type => Assert.Equal(typeof(InvalidOperationException).FullName, type));
        var after = await session.WithConnectionAsync(ReadSessionStateAsync, CancellationToken.None);
        Assert.Equal(ReadCommittedLevel, after.Level);
        Assert.NotEqual(before.ConnectionId, after.ConnectionId);
    }

    [Fact]
    public async Task FailedBeginAtNonDefaultIsolationDiscardsAConnectionThatCannotBeReset()
    {
        var suppressed = new List<string>();
        var session = CreateSession(suppressed.Add);
        SqlTransaction? activeTransaction = null;
        var connectionId = Guid.Empty;
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.WithConnectionAsync(async runner =>
            {
                // An existing Serializable transaction leaves the connection open but blocks a second begin
                // and prevents a reset command that does not enlist in the active transaction.
                activeTransaction = (SqlTransaction)await runner.Connection.BeginTransactionAsync(
                    IsolationLevel.Serializable, runner.Token);
                connectionId = runner.Connection.ClientConnectionId;
                return await runner.InTransactionAsync(
                    IsolationLevel.Serializable, _ => Task.FromResult(TransactionResult.Rollback(1)));
            }, CancellationToken.None));
        }
        finally
        {
            if (activeTransaction is not null)
            {
                await activeTransaction.DisposeAsync();
            }
        }

        Assert.NotEqual(Guid.Empty, connectionId);
        Assert.Equal(typeof(InvalidOperationException).FullName, Assert.Single(suppressed));
        var after = await session.WithConnectionAsync(ReadSessionStateAsync, CancellationToken.None);
        Assert.Equal(ReadCommittedLevel, after.Level);
        Assert.NotEqual(connectionId, after.ConnectionId);
    }

    [Fact]
    public async Task SuccessfulSerializableReadReusesTheConnectionAtReadCommitted()
    {
        var session = CreateSession();
        var before = await session.WithConnectionAsync(
            runner => runner.InTransactionAsync(IsolationLevel.Serializable, async transactionRunner =>
                TransactionResult.Rollback(await ReadSessionStateAsync(transactionRunner))),
            CancellationToken.None);
        var after = await session.WithConnectionAsync(ReadSessionStateAsync, CancellationToken.None);

        Assert.Equal(SerializableLevel, before.Level);
        Assert.Equal(ReadCommittedLevel, after.Level);
        Assert.Equal(before.ConnectionId, after.ConnectionId);
    }

    [Fact]
    public async Task RollbackResultCancelledAfterTheLastCommandThrowsAfterCleanup()
    {
        using var cancellation = new CancellationTokenSource();
        var session = CreateSession();
        var failure = await Assert.ThrowsAsync<OperationCanceledException>(() => session.WithConnectionAsync(
            runner => runner.InTransactionAsync(IsolationLevel.Serializable, async transactionRunner =>
            {
                var state = await ReadSessionStateAsync(transactionRunner);
                Assert.Equal(SerializableLevel, state.Level);
                cancellation.Cancel();
                return TransactionResult.Rollback(state);
            }),
            cancellation.Token));

        Assert.Equal(cancellation.Token, failure.CancellationToken);
        var after = await session.WithConnectionAsync(ReadSessionStateAsync, CancellationToken.None);
        Assert.Equal(ReadCommittedLevel, after.Level);
    }

    [Fact]
    public async Task RollbackResultCancelledDuringCleanupThrowsInsteadOfReturning()
    {
        using var cancellation = new CancellationTokenSource();
        // The active reader makes the rollback fail. Request cancellation when that failure is reported.
        var session = CreateSession(_ => cancellation.Cancel());
        IDataReader? reader = null;
        try
        {
            var failure = await Assert.ThrowsAsync<OperationCanceledException>(() => session.WithConnectionAsync(
                runner => runner.InTransactionAsync(IsolationLevel.Serializable, async transactionRunner =>
                {
                    reader = await OpenBlockingReaderAsync(transactionRunner);
                    return TransactionResult.Rollback(1);
                }),
                cancellation.Token));

            Assert.Equal(cancellation.Token, failure.CancellationToken);
        }
        finally
        {
            reader?.Dispose();
        }

        var after = await session.WithConnectionAsync(ReadSessionStateAsync, CancellationToken.None);
        Assert.Equal(ReadCommittedLevel, after.Level);
    }

    /// <summary>Clears only this test's pool, including when an assertion fails.</summary>
    public void Dispose()
    {
        using var poolKey = new SqlConnection(_connectionString);
        SqlConnection.ClearPool(poolKey);
    }

    private SqlSession CreateSession(Action<string>? suppressed = null) => new(new DataStoreOptions
    {
        ConnectionString = _connectionString,
        RollbackFailureSink = suppressed,
    });

    // Without MARS, the active reader prevents both rollback and the isolation reset until the session closes.
    private static async Task<IDataReader> OpenBlockingReaderAsync(SqlCommandRunner runner) =>
        await runner.Connection.ExecuteReaderAsync(new CommandDefinition(
            "SELECT 1 UNION ALL SELECT 2", transaction: runner.Transaction));

    private static async Task<(Guid ConnectionId, int Level)> ReadSessionStateAsync(SqlCommandRunner runner) =>
        (runner.Connection.ClientConnectionId, await runner.QuerySingleOrDefaultAsync<int>(IsolationLevelSql));
}
