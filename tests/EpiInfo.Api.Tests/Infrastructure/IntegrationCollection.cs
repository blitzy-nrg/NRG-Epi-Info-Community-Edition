using System.Collections.Frozen;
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
/// xUnit constructs this fixture before the first test of the collection. A constructor exception fails every
/// test of the collection and skips none, so an unconfigured, unreachable or wrong database is always a failure.
/// Failure messages use <see cref="TestDatabase.HostLabel"/> for the data source and never print the secret or the
/// connection string.
/// </remarks>
public sealed class IntegrationFixture
{
    private const string ExpectedDatabaseName = "EpiRehearsal";

    private static readonly string[] SeededForms = ["CaseReport", "FoodHistory"];
    private static readonly FrozenDictionary<string, int> EmptyViewIds =
        FrozenDictionary.Create<string, int>(StringComparer.OrdinalIgnoreCase, []);

    /// <summary>The resolved and verified test database.</summary>
    public TestDatabase Database { get; }

    /// <summary>
    /// An immutable snapshot mapping the <c>metaViews.Name</c> of each seeded form (<c>CaseReport</c> and
    /// <c>FoodHistory</c>) to its <c>ViewId</c>, with case-insensitive lookups.
    /// </summary>
    public IReadOnlyDictionary<string, int> ViewIds { get; }

    /// <summary>
    /// Applies the connection rule of <see cref="TestDatabase"/>, then opens and disposes one connection to check
    /// the database identity and the two seeded forms.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The configuration is missing or invalid (from <see cref="TestDatabase.Resolve"/>), the database is
    /// unreachable or not <c>EpiRehearsal</c>, or either seeded form is missing or duplicated.
    /// </exception>
    public IntegrationFixture()
    {
        // Configuration failures reach every test unchanged.
        var resolved = TestDatabase.Resolve();

        IdentityCheck check;
        try
        {
            using var connection = new SqlConnection(resolved.ConnectionString);
            connection.Open();
            check = CheckIdentity(connection);
        }
        catch (Exception e)
        {
            throw Unavailable(TestDatabase.HostLabel(resolved.DataSource), Describe(e));
        }

        if (check.Failures.Count > 0)
        {
            throw Unavailable(TestDatabase.HostLabel(resolved.DataSource), string.Join("; ", check.Failures));
        }

        ViewIds = check.ViewIds;
        Database = resolved;
    }

    private static IdentityCheck CheckIdentity(SqlConnection connection)
    {
        var failures = new List<string>();

        // The count subquery makes a database without the Epi Info metadata tables fail here, as an exception,
        // before any name is compared; its value is not needed beyond that.
        var (databaseName, _) = connection.QuerySingle<(string? DatabaseName, int ViewCount)>(
            "SELECT DB_NAME() AS [DatabaseName], (SELECT COUNT(*) FROM [dbo].[metaViews]) AS [ViewCount]");

        // Match the identity policy in web/e2e/support/sql-probe.cs: require exact database and form names.
        if (!string.Equals(databaseName, ExpectedDatabaseName, StringComparison.Ordinal))
        {
            failures.Add($"database is {databaseName ?? "(null)"}");
            return new IdentityCheck(failures, EmptyViewIds);
        }

        // Read all names so the catalog collation cannot hide case-insensitive duplicates.
        var rows = connection.Query<(int ViewId, string Name)>(
            "SELECT [ViewId], [Name] FROM [dbo].[metaViews]");

        var ids = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var form in SeededForms)
        {
            var matches = rows.Where(row => string.Equals(row.Name, form, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length > 1)
            {
                failures.Add($"metaViews holds {form} more than once");
            }
            else if (matches.Length == 0 || !string.Equals(matches[0].Name, form, StringComparison.Ordinal))
            {
                failures.Add($"metaViews lacks {form}");
            }
            else
            {
                ids.Add(form, matches[0].ViewId);
            }
        }

        return new IdentityCheck(failures,
            failures.Count == 0 ? ids.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase) : EmptyViewIds);
    }

    // SqlClient messages can quote object names or values, so only the exception type and the SQL Server error
    // number are reported, and the original exception is not attached as InnerException, whose message xUnit
    // would print.
    private static string Describe(Exception e) =>
        e is SqlException sql ? $"{nameof(SqlException)} {sql.Number}" : e.GetType().Name;

    private static InvalidOperationException Unavailable(string hostLabel, string reason) =>
        new($"SQL Server at SQL_HOST={hostLabel} is unreachable, is not EpiRehearsal, or EpiRehearsal is not loaded ({reason})");

    private sealed record IdentityCheck(IReadOnlyList<string> Failures, FrozenDictionary<string, int> ViewIds);
}
