using EpiInfo.Data.Metadata;
using EpiInfo.Data.Records;
using EpiInfo.Data.Search;
using EpiInfo.Data.Sql;
using EpiInfo.Domain;
using EpiInfo.Domain.Contracts;
using Microsoft.Data.SqlClient;

namespace EpiInfo.Data;

/// <summary>
/// The SQL Server implementation of <see cref="IDataStore"/>, over the Epi Info metadata tables and the
/// per-form base and page tables of the configured database.
/// </summary>
/// <remarks>
/// <para>
/// This class only composes. Legacy spread the same work over <c>CollectedDataProvider</c> (record persistence,
/// navigation and search) and <c>MetadataDbProvider</c> (metadata) behind <c>IDbDriver</c>; here every statement
/// lives in <see cref="MetadataReader"/>, <see cref="RecordReader"/>, <see cref="RecordWriter"/> and
/// <see cref="SearchQueryBuilder"/>, and every connection, transaction and failure translation in
/// <see cref="SqlSession"/>. The only statement text in this file is the health probe.
/// </para>
/// <para>
/// Each member runs on one connection. When needed, form metadata is read on that connection outside any
/// transaction; the record reader or writer opens its own transaction when needed. <see cref="GetFormAsync"/>
/// needs legal-values options, while record operations need only the structure and <see cref="GetCheckCodeAsync"/>
/// reads just the program, with a server-side length bound. Table and column names come from the resolved form metadata.
/// </para>
/// <para>
/// Failures are not caught here. An unknown form raises <c>FormNotFoundException</c> and a missing base table
/// or base column <see cref="InvalidOperationException"/>, both from the metadata reader; <see cref="SqlSession"/>
/// turns an unreachable server, a login failure, a deadlock, a timeout or a missing connection string into
/// <c>DataStoreUnavailableException</c> and lets every other exception through unchanged.
/// </para>
/// <para>
/// With a <see cref="FormLoadScope"/>, store and permission calls share resolved metadata read for that request.
/// A full load replaces an earlier structure-only load if options are needed later in the request. Without a
/// scope, each call that needs form metadata reads it independently. No metadata is kept for the next request, so
/// it sees changes to metadata or schema.
/// </para>
/// </remarks>
public sealed class SqlServerDataStore : IDataStore
{
    private const string PingStatement = "SELECT 1";

    private readonly DataStoreOptions _options;

    private readonly SqlSession _session;

    /// <summary>Creates the store over the given settings.</summary>
    /// <remarks>
    /// A null or blank <see cref="DataStoreOptions.ConnectionString"/> is accepted, so the API starts without
    /// one; every call then throws <c>DataStoreUnavailableException</c> before any connection is attempted.
    /// </remarks>
    /// <param name="options">The connection string, the command timeout and the reporting hooks.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <see cref="DataStoreOptions.CommandTimeoutSeconds"/> is below
    /// <see cref="DataStoreOptions.MinimumCommandTimeoutSeconds"/>.
    /// </exception>
    public SqlServerDataStore(DataStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        // The session validates the options, so the timeout rule stays in DataStoreOptions.Validate.
        _session = new SqlSession(options);
        _options = options;
    }

    /// <summary>Creates the store with metadata shared within one request.</summary>
    /// <param name="options">The connection string, the command timeout and the reporting hooks.</param>
    /// <param name="scope">The metadata scope for the request.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> or <paramref name="scope"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <see cref="DataStoreOptions.CommandTimeoutSeconds"/> is below
    /// <see cref="DataStoreOptions.MinimumCommandTimeoutSeconds"/>.
    /// </exception>
    public SqlServerDataStore(DataStoreOptions options, FormLoadScope scope) : this(options)
    {
        ArgumentNullException.ThrowIfNull(scope);
        LoadScope = scope;
    }

    /// <summary>Creates a store for an unpooled connectivity check separate from the request pool.</summary>
    /// <param name="options">The primary store settings. Only the connection string and command timeout are used.</param>
    /// <param name="maxConnectTimeoutSeconds">The probe's positive upper bound on opening a connection, in seconds.</param>
    /// <returns>A store for calling <see cref="IDataStore.PingAsync"/>. Blank settings still fail without opening.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="maxConnectTimeoutSeconds"/> or <see cref="DataStoreOptions.CommandTimeoutSeconds"/> is not positive.
    /// </exception>
    /// <exception cref="ArgumentException">The connection string uses unsupported syntax or options.</exception>
    /// <exception cref="FormatException">A connection option has an invalid format.</exception>
    /// <exception cref="InvalidOperationException">Nonblank settings specify no options or a zero connect timeout.</exception>
    public static IDataStore CreateConnectionProbe(DataStoreOptions options, int maxConnectTimeoutSeconds) =>
        new SqlServerDataStore(CreateConnectionProbeOptions(options, maxConnectTimeoutSeconds));

    internal static DataStoreOptions CreateConnectionProbeOptions(DataStoreOptions options, int maxConnectTimeoutSeconds)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxConnectTimeoutSeconds);
        options.Validate();

        var connectionString = options.ConnectionString;
        if (!string.IsNullOrWhiteSpace(connectionString))
        {
            var normalized = SqlSession.NormalizeConnectionString(
                connectionString, Math.Min(options.CommandTimeoutSeconds, maxConnectTimeoutSeconds));
            connectionString = new SqlConnectionStringBuilder(normalized) { Pooling = false }.ConnectionString;
        }

        return new DataStoreOptions
        {
            ConnectionString = connectionString,
            CommandTimeoutSeconds = options.CommandTimeoutSeconds,
        };
    }

    internal FormLoadScope? LoadScope { get; }

    /// <inheritdoc />
    public Task<IReadOnlyList<FormSummary>> ListFormsAsync(CancellationToken ct) =>
        _session.WithConnectionAsync(runner => MetadataReader.ListFormsAsync(runner), ct);

    /// <inheritdoc />
    public Task<FormDefinition> GetFormAsync(int viewId, CancellationToken ct) =>
        _session.WithConnectionAsync(
            async runner => (await LoadFormAsync(runner, viewId, requireOptions: true)).Definition,
            ct);

    /// <inheritdoc />
    public Task<string?> GetCheckCodeAsync(int viewId, CancellationToken ct) =>
        _session.WithConnectionAsync(runner => MetadataReader.GetCheckCodeAsync(runner, viewId), ct);

    /// <inheritdoc />
    public Task<int> CountRecordsAsync(int viewId, bool includeDeleted, CancellationToken ct) =>
        WithFormAsync(
            viewId,
            (runner, loaded) => RecordReader.CountAsync(runner, loaded.Schema, includeDeleted),
            ct);

    /// <inheritdoc />
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="page"/> or <paramref name="pageSize"/> is below 1; the API rejects both before calling.
    /// </exception>
    public Task<ListResponse> ListRecordsAsync(
        int viewId, string? q, bool includeDeleted, int page, int pageSize, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);

        return WithFormAsync(
            viewId,
            (runner, loaded) => RecordReader.ListAsync(runner, loaded, q, includeDeleted, page, pageSize),
            ct);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The form is resolved before the position is judged, so an unknown form throws even for a position below 1.
    /// The reader returns null for such a position without sending a statement, because <c>OFFSET</c> rejects a
    /// negative value, and null for a position above the count.
    /// </remarks>
    public Task<RecordDto?> GetRecordAtAsync(int viewId, int position, bool includeDeleted, CancellationToken ct) =>
        WithFormAsync(
            viewId,
            (runner, loaded) => RecordReader.GetAtAsync(runner, loaded, position, includeDeleted),
            ct);

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="globalRecordId"/> is null.</exception>
    public Task<RecordDto?> GetRecordAsync(int viewId, string globalRecordId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(globalRecordId);

        return WithFormAsync(
            viewId,
            (runner, loaded) => RecordReader.GetByIdAsync(runner, loaded, globalRecordId),
            ct);
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="values"/> is null.</exception>
    public Task<RecordDto> CreateRecordAsync(int viewId, IReadOnlyDictionary<string, object?> values, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(values);

        return WithFormAsync(
            viewId,
            (runner, loaded) => RecordWriter.CreateAsync(runner, loaded, values, _options),
            ct);
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="globalRecordId"/> or <paramref name="values"/> is null.</exception>
    public Task<RecordDto?> UpdateRecordAsync(
        int viewId, string globalRecordId, IReadOnlyDictionary<string, object?> values, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(globalRecordId);
        ArgumentNullException.ThrowIfNull(values);

        return WithFormAsync(
            viewId,
            (runner, loaded) => RecordWriter.UpdateAsync(runner, loaded, globalRecordId, values, _options),
            ct);
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="globalRecordId"/> is null.</exception>
    public Task<bool> SoftDeleteRecordAsync(int viewId, string globalRecordId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(globalRecordId);

        return WithFormAsync(
            viewId,
            (runner, loaded) => RecordWriter.SoftDeleteAsync(runner, loaded, globalRecordId, _options),
            ct);
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="criteria"/> is null.</exception>
    public Task<SearchResponse> SearchAsync(
        int viewId, IReadOnlyList<SearchCriterion> criteria, bool includeDeleted, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(criteria);

        return WithFormAsync(
            viewId,
            (runner, loaded) => SearchQueryBuilder.RunAsync(runner, loaded, criteria, includeDeleted),
            ct);
    }

    /// <inheritdoc />
    /// <remarks>Reads no metadata: the probe only proves that the server answers on the configured login.</remarks>
    public Task PingAsync(CancellationToken ct) =>
        _session.WithConnectionAsync(runner => runner.ExecuteScalarAsync<int>(PingStatement), ct);

    // Resolves the form, using the request's metadata if available, before running the record operation.
    // On a cache miss, the metadata reader uses this call's connection and does not read code lists.
    private Task<T> WithFormAsync<T>(
        int viewId, Func<SqlCommandRunner, LoadedForm, Task<T>> work, CancellationToken ct) =>
        _session.WithConnectionAsync(
            async runner =>
            {
                var loaded = await LoadFormAsync(runner, viewId, requireOptions: false);
                return await work(runner, loaded);
            },
            ct);

    private Task<LoadedForm> LoadFormAsync(SqlCommandRunner runner, int viewId, bool requireOptions) =>
        LoadScope?.GetAsync(runner, viewId, requireOptions) ?? (requireOptions
            ? MetadataReader.LoadAsync(runner, viewId)
            : MetadataReader.LoadStructureAsync(runner, viewId));
}
