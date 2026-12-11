using System.Globalization;
using EpiInfo.Data.Metadata;
using EpiInfo.Data.Sql;
using EpiInfo.Domain.Exceptions;
using EpiInfo.Domain.Permissions;

namespace EpiInfo.Data.Permissions;

/// <summary>
/// The SQL Server implementation of <see cref="IFormPermissions"/>: reports whether the login of the configured
/// connection string (<c>ConnectionStrings:EpiInfo</c>) may insert and update the records of a form.
/// </summary>
/// <remarks>
/// <para>
/// The base table and every resolved page table are checked with <c>HAS_PERMS_BY_NAME</c> in one statement per
/// bounded batch, with each schema-qualified, bracket-quoted catalog name bound as a parameter. All batches run.
/// Each flag independently requires a result of 1 for its operation on every table; missing, NULL, and duplicate
/// results cannot grant permission. The check uses the login <see cref="SqlSession"/> connects with, without impersonation.
/// </para>
/// <para>
/// An unresolved page is still left out of every read and write. An object-level DENY can hide a table from the
/// catalog even when the login has a broader grant. Only a sysadmin or the database owner (dbo) is guaranteed
/// to see the complete catalog. When a page is unresolved, both flags are denied for other logins.
/// </para>
/// <para>
/// Legacy <c>Epi.Data.SqlServer/SqlDatabase.cs</c> (L1804-1918) checked INSERT, UPDATE and DELETE on every table
/// of the database, with each unqualified name concatenated in the statement text, and
/// <c>Epi.Windows.Enter/Forms/EnterMainForm.cs</c> (L1458-1505) combined the results per form. That method checked
/// UPDATE on the page tables only when insert was allowed (L1492); the gate is a legacy defect and is deliberately
/// not reproduced, so update permission covers the base table and every page table independently of insert.
/// </para>
/// <para>
/// With a <see cref="FormLoadScope"/>, permission and store calls share the form metadata read for that request.
/// Without a scope, every call reads the form metadata. No metadata is kept for the next request, so it sees
/// changes to metadata or schema. Only metadata is reused; each permission check issues its own queries and
/// never writes or runs check code.
/// </para>
/// </remarks>
public sealed class PermissionReader : IFormPermissions
{
    // One parameter per table, below SQL Server's 2,100-parameter limit.
    internal const int MaxTablesPerStatement = 1000;

    private const int CatalogOrdinal = -1;

    // HAS_PERMS_BY_NAME answers 1 for granted, 0 for denied and NULL for a securable that is unknown or not
    // visible to the login.
    private const int Granted = 1;

    private readonly SqlSession _session;

    /// <summary>Creates the reader over the store settings.</summary>
    /// <remarks>
    /// A null or blank <see cref="DataStoreOptions.ConnectionString"/> is accepted, as by the store, so the API
    /// starts without one; every call then throws <see cref="DataStoreUnavailableException"/> before any connection
    /// is attempted.
    /// </remarks>
    /// <param name="options">The connection string and the command timeout, shared with the store.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <see cref="DataStoreOptions.CommandTimeoutSeconds"/> is below
    /// <see cref="DataStoreOptions.MinimumCommandTimeoutSeconds"/>.
    /// </exception>
    public PermissionReader(DataStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        // The session validates the options, so the timeout rule stays in DataStoreOptions.Validate.
        _session = new SqlSession(options);
    }

    /// <summary>Creates the reader with metadata shared within one request.</summary>
    /// <param name="options">The connection string and the command timeout, shared with the store.</param>
    /// <param name="scope">The metadata scope for the request.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> or <paramref name="scope"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <see cref="DataStoreOptions.CommandTimeoutSeconds"/> is below
    /// <see cref="DataStoreOptions.MinimumCommandTimeoutSeconds"/>.
    /// </exception>
    public PermissionReader(DataStoreOptions options, FormLoadScope scope) : this(options)
    {
        ArgumentNullException.ThrowIfNull(scope);
        LoadScope = scope;
    }

    internal FormLoadScope? LoadScope { get; }

    /// <summary>
    /// Returns the INSERT and UPDATE permissions that the configured login holds on the base table and every
    /// resolved page table of the form <paramref name="viewId"/>, read on one connection.
    /// </summary>
    /// <remarks>
    /// The form is resolved before any permission is checked, using the request's metadata if available or
    /// reading it on this call's connection. One statement per batch checks both operations on all its tables and,
    /// only when a declared page did not resolve, checks whether the login's catalog view is authoritative. An
    /// object-level DENY can hide a table, so only sysadmin or dbo is trusted to see the complete catalog. Every
    /// batch runs even if an earlier one denies both flags. Unresolved pages stay out of persistence; this call
    /// writes nothing.
    /// </remarks>
    /// <param name="viewId">The form's <c>metaViews.ViewId</c>.</param>
    /// <param name="ct">Cancels the call; it is carried by every command.</param>
    /// <returns>
    /// Each flag is true only with its corresponding permission on the base and every resolved page table.
    /// If any declared page is unresolved and the catalog is not confirmed complete, both flags are false.
    /// </returns>
    /// <exception cref="FormNotFoundException"><paramref name="viewId"/> is not in <c>metaViews</c>.</exception>
    /// <exception cref="InvalidOperationException">
    /// The form's base table, or one of its required columns, was not found in the catalog.
    /// </exception>
    /// <exception cref="DataStoreUnavailableException">
    /// No connection string is configured, the server is unreachable, the login fails, a deadlock occurs or a
    /// command times out. Any other failure propagates unchanged.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public Task<FormPermissions> GetAsync(int viewId, CancellationToken ct) =>
        _session.WithConnectionAsync(
            async runner =>
            {
                var form = await (LoadScope?.GetAsync(runner, viewId, requireOptions: false)
                    ?? MetadataReader.LoadStructureAsync(runner, viewId));

                var canInsert = true;
                var canUpdate = true;
                foreach (var statement in BuildStatements(form.Schema))
                {
                    var rows = await runner.QueryAsync<PermissionRow>(statement.Sql, statement.Parameters);
                    var permissions = Aggregate(statement.TableCount, statement.ChecksCatalog, rows);
                    canInsert &= permissions.CanInsert;
                    canUpdate &= permissions.CanUpdate;
                }

                return new FormPermissions(canInsert, canUpdate);
            },
            ct);

    /// <summary>Builds parameterized statements with one result per table ordinal in each batch.</summary>
    /// <remarks>When needed, ordinal -1 reports catalog completeness alongside the table results.</remarks>
    internal static IEnumerable<PermissionStatement> BuildStatements(FormSchema schema)
    {
        var checksCatalog = schema.UnresolvedPageIds.Count != 0;
        foreach (var tables in DataTables(schema).Chunk(MaxTablesPerStatement))
        {
            var parameters = new DbParameters();
            var values = new string[tables.Length];
            for (var ordinal = 0; ordinal < tables.Length; ordinal++)
            {
                var name = "object" + ordinal.ToString(CultureInfo.InvariantCulture);
                values[ordinal] = string.Create(CultureInfo.InvariantCulture, $"({ordinal}, @{name})");
                parameters.AddLookupText(name, SqlIdentifier.Table(tables[ordinal]));
            }

            var sql =
                $"""
                SELECT t.[Ordinal], HAS_PERMS_BY_NAME(t.[ObjectName], 'OBJECT', 'INSERT') AS [CanInsert],
                       HAS_PERMS_BY_NAME(t.[ObjectName], 'OBJECT', 'UPDATE') AS [CanUpdate],
                       CAST(NULL AS int) AS [CatalogComplete]
                FROM (VALUES {string.Join(", ", values)}) AS t([Ordinal], [ObjectName])
                """;
            if (checksCatalog)
            {
                sql += "\n" + string.Create(CultureInfo.InvariantCulture,
                    $"""
                    UNION ALL
                    SELECT {CatalogOrdinal}, NULL, NULL,
                           CASE WHEN IS_SRVROLEMEMBER(N'sysadmin') = 1 OR DATABASE_PRINCIPAL_ID() = 1 THEN 1 ELSE 0 END
                    """);
            }

            yield return new PermissionStatement(sql, parameters, tables.Length, checksCatalog);
        }
    }

    /// <summary>Requires permission evidence for every table and a complete catalog when a page did not resolve.</summary>
    internal static FormPermissions Aggregate(int tableCount, bool checksCatalog, IReadOnlyList<PermissionRow> rows)
    {
        var byOrdinal = new Dictionary<int, PermissionRow>(rows.Count);
        foreach (var row in rows)
        {
            if (!byOrdinal.TryAdd(row.Ordinal, row))
            {
                return new FormPermissions(false, false);
            }
        }

        if (checksCatalog && byOrdinal.GetValueOrDefault(CatalogOrdinal)?.CatalogComplete != 1)
        {
            return new FormPermissions(false, false);
        }

        var canInsert = true;
        var canUpdate = true;
        for (var ordinal = 0; ordinal < tableCount; ordinal++)
        {
            var table = byOrdinal.GetValueOrDefault(ordinal);
            canInsert &= table?.CanInsert == Granted;
            canUpdate &= table?.CanUpdate == Granted;
        }

        return new FormPermissions(canInsert, canUpdate);
    }

    // The base table, then each resolved page table in the schema's Position order, each checked once.
    private static IReadOnlyList<string> DataTables(FormSchema schema)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { schema.BaseTable };
        var tables = new List<string>(schema.Pages.Count + 1) { schema.BaseTable };
        foreach (var page in schema.Pages)
        {
            if (seen.Add(page.Table))
            {
                tables.Add(page.Table);
            }
        }

        return tables;
    }

    internal sealed record PermissionStatement(string Sql, DbParameters Parameters, int TableCount, bool ChecksCatalog);

    internal sealed record PermissionRow(int Ordinal, int? CanInsert, int? CanUpdate, int? CatalogComplete);
}
