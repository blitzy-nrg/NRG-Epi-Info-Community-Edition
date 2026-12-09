using EpiInfo.Data.Metadata;
using EpiInfo.Data.Records;
using EpiInfo.Data.Search;
using EpiInfo.Data.Sql;
using EpiInfo.Domain;
using EpiInfo.Domain.Contracts;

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
/// Each member runs on one connection. A member that takes a <c>viewId</c> first reads that form's metadata on
/// the connection, outside any transaction, so the <c>meta*</c> tables are never range-locked; the reader or
/// writer it then calls opens its own transaction. Table and column names therefore always come from metadata
/// read in the same call, and nothing is cached between calls, so a metadata or schema change is seen by the
/// next call.
/// </para>
/// <para>
/// Failures are not caught here. An unknown form raises <c>FormNotFoundException</c> and a missing base table
/// or base column <see cref="InvalidOperationException"/>, both from the metadata reader; <see cref="SqlSession"/>
/// turns an unreachable server, a login failure, a deadlock, a timeout or a missing connection string into
/// <c>DataStoreUnavailableException</c> and lets every other exception through unchanged.
/// </para>
/// <para>
/// The instance holds only its immutable options and session, so one instance is shared by every request.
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

    /// <inheritdoc />
    public Task<IReadOnlyList<FormSummary>> ListFormsAsync(CancellationToken ct) =>
        _session.WithConnectionAsync(runner => MetadataReader.ListFormsAsync(runner), ct);

    /// <inheritdoc />
    public Task<FormDefinition> GetFormAsync(int viewId, CancellationToken ct) =>
        WithFormAsync(viewId, static (_, loaded) => Task.FromResult(loaded.Definition), ct);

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

    // Reads the form's metadata on the call's connection, outside any transaction, then runs the work with it on
    // the same connection. The metadata reader throws for an unknown form before the work starts.
    private Task<T> WithFormAsync<T>(
        int viewId, Func<SqlCommandRunner, LoadedForm, Task<T>> work, CancellationToken ct) =>
        _session.WithConnectionAsync(
            async runner =>
            {
                var loaded = await MetadataReader.LoadAsync(runner, viewId);
                return await work(runner, loaded);
            },
            ct);
}
