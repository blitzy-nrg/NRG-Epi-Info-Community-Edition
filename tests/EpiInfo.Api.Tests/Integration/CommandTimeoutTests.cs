using EpiInfo.Api.Tests.Infrastructure;
using EpiInfo.Data;
using EpiInfo.Data.Sql;
using Xunit;

namespace EpiInfo.Api.Tests.Integration;

/// <summary>Verifies the SQL session's command timeout configuration boundary.</summary>
[Collection(IntegrationCollection.Name)]
[Trait("Category", "Integration")]
public sealed class CommandTimeoutTests
{
    public CommandTimeoutTests(IntegrationFixture fixture)
    {
        ArgumentNullException.ThrowIfNull(fixture);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void SessionRefusesATimeoutBelowOneSecond(int commandTimeoutSeconds)
    {
        Assert.Throws<ArgumentOutOfRangeException>("CommandTimeoutSeconds", () =>
            new SqlSession(new DataStoreOptions { CommandTimeoutSeconds = commandTimeoutSeconds }));
    }
}
