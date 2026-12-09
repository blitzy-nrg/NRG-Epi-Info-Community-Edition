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
/// A form's data tables are its base table and every page table that resolved in the catalog, each in its catalog
/// spelling, taken from the form schema that <see cref="MetadataReader.LoadAsync"/> builds in the same call. A page
/// whose table is missing is left out here, as it is left out of every read and write.
/// <see cref="FormPermissions.CanInsert"/> holds only when the login has INSERT on every one of those tables, and
/// <see cref="FormPermissions.CanUpdate"/> only when it has UPDATE on every one of them.
/// </para>
/// <para>
/// Each table is checked with <c>HAS_PERMS_BY_NAME</c>, with its schema-qualified, bracket-quoted name
/// (<c>[dbo].[CaseReport1]</c>) bound as a parameter, never written in the statement text. A result other than 1,
/// including the NULL returned for a securable the login cannot see, counts as denied. Permissions are evaluated
/// for the login <see cref="SqlSession"/> connects with; nothing impersonates another principal.
/// </para>
/// <para>
/// Legacy <c>Epi.Data.SqlServer/SqlDatabase.cs</c> (L1804-1918) checked every table of the database for four
/// permissions, with each unqualified name concatenated in the statement text, and
/// <c>Epi.Windows.Enter/Forms/EnterMainForm.cs</c> (L1458-1505) combined the results per form. That method checked
/// UPDATE on the page tables only when insert was allowed (L1492); the gate is a legacy defect and is deliberately
/// not reproduced, so update permission covers the base table and every page table independently of insert.
/// </para>
/// <para>
/// The reader only reads: it issues no write and runs no check code. It holds only its immutable session, so one
/// instance is shared by every request.
/// </para>
/// </remarks>
public sealed class PermissionReader : IFormPermissions
{
    private const string ObjectParameter = "object";

    private const string PermissionQuery = "SELECT HAS_PERMS_BY_NAME(@object, 'OBJECT', 'INSERT') AS [CanInsert], HAS_PERMS_BY_NAME(@object, 'OBJECT', 'UPDATE') AS [CanUpdate]";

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

    /// <summary>
    /// Returns the INSERT and UPDATE permissions that the configured login holds on the base table and every
    /// resolved page table of the form <paramref name="viewId"/>, read on one connection.
    /// </summary>
    /// <remarks>
    /// The form's metadata is read first, on the same connection and outside any transaction, so an unknown form
    /// fails before any permission is checked. Once both permissions are known to be denied, the remaining tables
    /// are not checked. The call writes nothing.
    /// </remarks>
    /// <param name="viewId">The form's <c>metaViews.ViewId</c>.</param>
    /// <param name="ct">Cancels the call; it is carried by every command.</param>
    /// <returns>
    /// <see cref="FormPermissions.CanInsert"/> true only with INSERT on every data table of the form, and
    /// <see cref="FormPermissions.CanUpdate"/> true only with UPDATE on every one of them.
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
                var form = await MetadataReader.LoadAsync(runner, viewId);

                var canInsert = true;
                var canUpdate = true;
                foreach (var table in DataTables(form.Schema))
                {
                    var parameters = new DbParameters().AddLookupText(ObjectParameter, SqlIdentifier.Table(table));
                    var row = await runner.QuerySingleOrDefaultAsync<PermissionRow>(PermissionQuery, parameters);

                    canInsert &= row?.CanInsert == Granted;
                    canUpdate &= row?.CanUpdate == Granted;

                    if (!canInsert && !canUpdate)
                    {
                        break;
                    }
                }

                return new FormPermissions(canInsert, canUpdate);
            },
            ct);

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

    private sealed class PermissionRow
    {
        public int? CanInsert { get; set; }

        public int? CanUpdate { get; set; }
    }
}
