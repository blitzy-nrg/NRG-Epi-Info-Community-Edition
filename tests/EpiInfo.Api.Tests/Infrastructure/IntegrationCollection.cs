using Dapper;
using Microsoft.Data.SqlClient;
using Xunit;

namespace EpiInfo.Api.Tests.Infrastructure;

/// <summary>
/// The one serial xUnit collection holding every test that needs the <c>EpiRehearsal</c> database, with
/// <see cref="IntegrationFixture"/> as its shared fixture.
/// </summary>
/// <remarks>
/// <para>
/// Every database test class lives in <c>tests/EpiInfo.Api.Tests</c> and carries both
/// <c>[Collection(IntegrationCollection.Name)]</c> and <c>[Trait("Category", "Integration")]</c>
/// (<see cref="TraitName"/>, <see cref="TraitValue"/>). No other test assembly reaches the database, so nothing
/// runs against it beside this collection, and <see cref="CollectionDefinitionAttribute.DisableParallelization"/>
/// keeps its classes from running beside one another or beside any other collection.
/// </para>
/// <para>
/// The database-free run is <c>dotnet test EpiInfo.Web.sln --filter "Category!=Integration"</c>. It selects no
/// test of this collection, so xUnit never constructs the fixture and that run needs no database.
/// </para>
/// </remarks>
[CollectionDefinition(IntegrationCollection.Name, DisableParallelization = true)]
public sealed class IntegrationCollection : ICollectionFixture<IntegrationFixture>
{
    /// <summary>The collection name every database test class passes to <see cref="CollectionAttribute"/>.</summary>
    public const string Name = "Integration";

    /// <summary>The trait name every database test class carries.</summary>
    public const string TraitName = "Category";

    /// <summary>The trait value every database test class carries.</summary>
    public const string TraitValue = "Integration";
}

/// <summary>
/// Resolves the test database once per run and proves, before any test of <see cref="IntegrationCollection"/>
/// starts, that it is the loaded <c>EpiRehearsal</c> database holding both seeded forms.
/// </summary>
/// <remarks>
/// xUnit runs <see cref="InitializeAsync"/> before the first test of the collection. An exception there fails
/// every test of the collection and skips none, so an unconfigured, unreachable or wrong database is always a
/// failure. Failure messages name only the data source, never the secret or the connection string.
/// </remarks>
public sealed class IntegrationFixture : IAsyncLifetime
{
    private const string ExpectedDatabaseName = "EpiRehearsal";

    private static readonly string[] SeededForms = ["CaseReport", "FoodHistory"];

    private TestDatabase? database;
    private IReadOnlyDictionary<string, int>? viewIds;

    /// <summary>The resolved and verified test database.</summary>
    /// <exception cref="InvalidOperationException">The fixture has not been initialised.</exception>
    public TestDatabase Database => database ?? throw NotInitialised();

    /// <summary>
    /// <c>metaViews.Name</c> to <c>ViewId</c> for <c>CaseReport</c> and <c>FoodHistory</c>, looked up ignoring case,
    /// so tests never hard-code the seeded ids.
    /// </summary>
    /// <exception cref="InvalidOperationException">The fixture has not been initialised.</exception>
    public IReadOnlyDictionary<string, int> ViewIds => viewIds ?? throw NotInitialised();

    /// <summary>
    /// Applies the connection rule of <see cref="TestDatabase"/>, then checks the database identity and the two
    /// seeded forms over one connection.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The database is not configured (the exception of <see cref="TestDatabase.Resolve"/>, unchanged), or it is
    /// unreachable, is not <c>EpiRehearsal</c>, or lacks a seeded form.
    /// </exception>
    public async Task InitializeAsync()
    {
        // Outside the try block: the not-configured message is fixed by the connection rule and reaches every
        // test unchanged.
        var resolved = TestDatabase.Resolve();

        IdentityCheck check;
        try
        {
            check = await CheckIdentityAsync(resolved);
        }
        catch (Exception e)
        {
            throw Unavailable(resolved.DataSource, Describe(e));
        }

        if (check.Failures.Count > 0)
        {
            throw Unavailable(resolved.DataSource, string.Join("; ", check.Failures));
        }

        viewIds = check.ViewIds;
        database = resolved;
    }

    /// <summary>The fixture holds no open resource; its one connection is closed inside <see cref="InitializeAsync"/>.</summary>
    public Task DisposeAsync() => Task.CompletedTask;

    private static async Task<IdentityCheck> CheckIdentityAsync(TestDatabase candidate)
    {
        var failures = new List<string>();

        await using var connection = await candidate.OpenAsync();

        // The count subquery makes a database without the Epi Info metadata tables fail here, as an exception,
        // before any name is compared; its value is not needed beyond that.
        var (databaseName, _) = await connection.QuerySingleAsync<(string? DatabaseName, int ViewCount)>(
            "SELECT DB_NAME() AS [DatabaseName], (SELECT COUNT(*) FROM [dbo].[metaViews]) AS [ViewCount]");

        if (!string.Equals(databaseName, ExpectedDatabaseName, StringComparison.OrdinalIgnoreCase))
        {
            failures.Add($"database is {databaseName ?? "(null)"}");
            return new IdentityCheck(failures, new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase));
        }

        var rows = await connection.QueryAsync<(int ViewId, string Name)>(
            "SELECT [ViewId], [Name] FROM [dbo].[metaViews] WHERE [Name] IN @names",
            new { names = SeededForms });

        var ids = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (viewId, name) in rows)
        {
            // Two rows for one form would make every test's view id a guess, so they fail the check instead of
            // one silently winning.
            if (!ids.TryAdd(name, viewId))
            {
                failures.Add($"metaViews holds {name} more than once");
            }
        }

        foreach (var form in SeededForms)
        {
            if (!ids.ContainsKey(form))
            {
                failures.Add($"metaViews lacks {form}");
            }
        }

        return new IdentityCheck(failures, ids);
    }

    // SqlClient messages can quote object names or values, so only the exception type and the SQL Server error
    // number are reported, and the original exception is not attached as InnerException, whose message xUnit
    // would print.
    private static string Describe(Exception e) =>
        e is SqlException sql ? $"{nameof(SqlException)} {sql.Number}" : e.GetType().Name;

    private static InvalidOperationException Unavailable(string dataSource, string reason) =>
        new($"SQL Server at SQL_HOST={dataSource} is unreachable, is not EpiRehearsal, or EpiRehearsal is not loaded ({reason})");

    private static InvalidOperationException NotInitialised() => new("IntegrationFixture not initialised");

    private sealed record IdentityCheck(IReadOnlyList<string> Failures, IReadOnlyDictionary<string, int> ViewIds);
}
