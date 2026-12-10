using System.Data;
using System.Globalization;
using EpiInfo.Data.Metadata;
using EpiInfo.Data.Sql;
using EpiInfo.Domain.Contracts;
using EpiInfo.Domain.Exceptions;

namespace EpiInfo.Data.Records;

/// <summary>One value to write: a data field of the form and the value its column receives.</summary>
/// <param name="Field">The data field, with the page table and column that hold its value.</param>
/// <param name="Value">
/// The value, already validated and typed by the domain layer with the CLR type of the field's column family
/// (<see cref="string"/>, <see cref="double"/>, <see cref="bool"/>, <see cref="short"/> or <see cref="DateTime"/>),
/// or null to store NULL.
/// </param>
internal readonly record struct FieldWrite(SchemaField Field, object? Value);

/// <summary>The values a write sends to one page table.</summary>
/// <param name="Page">The resolved page table.</param>
/// <param name="Fields">The supplied values of the page's fields, in <see cref="SchemaField.Index"/> order.</param>
internal sealed record PageWrite(SchemaPage Page, IReadOnlyList<FieldWrite> Fields);

/// <summary>
/// Every write of the SQL Server store to the collected-data tables: create, update and soft delete, each in one
/// Read Committed transaction, and the only source of the write audit events.
/// </summary>
/// <remarks>
/// <para>
/// Legacy <c>CollectedDataProvider.SaveRecord</c> and <c>GuiMediator.MarkAsDeletedRecordHandler</c> ran these
/// statements without a transaction: the base insert relied on the <c>RecStatus</c> default and stamped the last
/// save in a second statement, an update rewrote every page field, and a delete re-saved the whole record. Here
/// every write runs in one transaction, so a failure leaves no partial record. A create writes <c>RecStatus</c> 1,
/// a NULL <c>FKEY</c> and both stamp pairs in one base insert; an update writes only the supplied fields and the
/// last-save stamps; a delete sets <c>RecStatus</c> 0 and the last-save stamps and leaves the page rows untouched.
/// Concurrency stays last writer wins, with no row-version check.
/// </para>
/// <para>
/// Statement 1 of every write takes the per-form application lock (<see cref="AppLockStatement"/>), so writes of
/// one form run one at a time and writes of different forms share no table. An update or delete then locks the
/// matching base rows exclusively until the transaction ends (<see cref="BuildLockedStatusSelect"/>). An id
/// matching more than one base row is refused before anything is written. A create's second statement is the
/// base insert. Base-table locks are therefore always taken before any page table is touched,
/// the order every reader of the store also follows, so no wait cycle forms with them.
/// </para>
/// <para>
/// Each stamp column is written only when that column exists, independently of the others. A write takes one
/// <see cref="SaveStamp"/> after the application lock is granted. Writes of a form sample the server's local
/// <see cref="DateTime.Now"/> in commit order, truncated to whole seconds. Clock adjustments or daylight saving
/// time changes can move that clock backward, so stamps are not guaranteed to increase.
/// <see cref="DataStoreOptions.WriteObserver"/> is called immediately before every insert and update statement.
/// <see cref="DataStoreOptions.AuditSink"/> receives the event decided under the record's lock,
/// once the transaction has ended: <see cref="WriteAudit.Create"/>, <see cref="WriteAudit.Update"/> and
/// <see cref="WriteAudit.Delete"/> after a commit, <see cref="WriteAudit.DeleteUnchanged"/> after the rollback of a
/// delete that found the record already deleted. Both delete audit events carry the stored id, obtained under the
/// base row lock. Nothing else is logged here, and no event carries a field value.
/// </para>
/// <para>
/// Identifiers come only from the form's <see cref="FormSchema"/>, in catalog spelling and bracket-quoted by
/// <see cref="SqlIdentifier"/>; every value is a bound parameter with a fixed positional name: <c>@res</c> (lock
/// resource), <c>@id</c> (record id), <c>@rs</c> (record status), <c>@sn</c> (stamp logon name), <c>@st</c> (stamp
/// time) and <c>@v0</c>, <c>@v1</c>, ... (field values, in the order of the fields given). Failures are left to
/// <see cref="SqlSession"/>, which rolls back and classifies them. The class is stateless and safe to call from any
/// thread, with one runner per call. Exception messages are fixed sentences that carry no SQL text and no value.
/// </para>
/// </remarks>
internal static class RecordWriter
{
    /// <summary>
    /// Statement 1 of every write: waits for the exclusive, transaction-owned application lock named by
    /// <c>@res</c> and returns the <c>sp_getapplock</c> result.
    /// </summary>
    /// <remarks>
    /// <c>@LockTimeout = -1</c> waits without a server-side limit, so the wait is bounded by the command timeout,
    /// whose expiry surfaces as SqlClient error -2 (503). A negative result (-1 timeout, -2 cancelled, -3 deadlock
    /// victim, -999 parameter or call error) fails the write; the lock is released when the transaction ends.
    /// </remarks>
    internal const string AppLockStatement =
        "DECLARE @r int; EXEC @r = sp_getapplock @Resource = @res, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = -1; SELECT @r;";

    /// <summary>The prefix of every lock resource; the resource is the prefix followed by the base table's catalog spelling.</summary>
    internal const string AppLockResourcePrefix = "EpiInfo/";

    // sp_getapplock declares @Resource as nvarchar(255).
    private const int AppLockResourceSize = 255;

    private const string ResourceParameter = "res";

    private const string IdParameter = "id";

    private const string StatusParameter = "rs";

    private const string StampNameParameter = "sn";

    private const string StampTimeParameter = "st";

    private const string ValueParameterPrefix = "v";

    private const string BaseAlias = "b";

    // The RecStatus column is smallint, so the status is bound as Int16.
    private const short ActiveStatus = 1;

    private const short DeletedStatus = 0;

    // Two rows are enough to tell a single match from an ambiguous id.
    private const int LockedRowsToRead = 2;

    // A logon name bound without a positive column capacity is unbounded (nvarchar(max)).
    private const int UnboundedSize = -1;

    private const string UnknownField = "A value names no data field of the form.";

    private const string DuplicateField = "Two values name the same data field of the form.";

    private const string ForeignPage = "A value belongs to a page that is not a resolved page of the form.";

    private const string FieldOfOtherPage = "A field does not belong to the page being written.";

    private const string NoFieldsToUpdate = "A page update needs at least one field.";

    private const string OutsideTransaction = "A write statement must run inside the write transaction.";

    private const string AmbiguousRecordId = "More than one base row has the record id.";

    private const string LockedRowMissingColumn = "The locked status read returned a row without its columns.";

    private const string CreatedRecordUnreadable = "The created record could not be read back in its transaction.";

    private const string UpdatedRecordUnreadable = "The updated record could not be read back in its transaction.";

    private const string DeletedRecordIdMissing = "The delete did not return the stored record id.";

    private const string StoredRecordIdMissing = "The stored id of the already-deleted record could not be read.";

    /// <summary>
    /// Builds the base-row insert of a create: the record id, <c>RecStatus</c>, a NULL <c>FKEY</c> and every
    /// present stamp column, returning the new <c>UniqueKey</c>.
    /// </summary>
    /// <remarks>
    /// The stamp columns appear in the order <c>FirstSaveLogonName</c>, <c>FirstSaveTime</c>,
    /// <c>LastSaveLogonName</c>, <c>LastSaveTime</c>, each only when that column exists. Name columns take
    /// <c>@sn</c> and time columns take <c>@st</c>, so one stamp fills both pairs. A bare <c>OUTPUT</c> clause is
    /// refused by SQL Server on a table with an enabled trigger; Epi Info creates its data tables without triggers.
    /// </remarks>
    /// <param name="schema">The form's schema.</param>
    /// <returns>The statement text, with parameters <c>@id</c>, <c>@rs</c> and, when stamp columns exist, <c>@sn</c> and <c>@st</c>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="schema"/> is null.</exception>
    internal static string BuildBaseInsert(FormSchema schema)
    {
        ArgumentNullException.ThrowIfNull(schema);

        var columns = new List<string>
        {
            SqlIdentifier.Quote(schema.GlobalRecordId.CatalogName),
            SqlIdentifier.Quote(schema.RecStatus.CatalogName),
            SqlIdentifier.Quote(schema.ForeignKey.CatalogName),
        };
        var values = new List<string> { "@" + IdParameter, "@" + StatusParameter, "NULL" };
        foreach (var stamp in InsertStamps(schema))
        {
            columns.Add(SqlIdentifier.Quote(stamp.Column.CatalogName));
            values.Add("@" + stamp.Parameter);
        }

        return "INSERT INTO " + schema.BaseRef + " (" + string.Join(", ", columns) + ")"
            + " OUTPUT INSERTED." + SqlIdentifier.Quote(schema.UniqueKey.CatalogName)
            + " VALUES (" + string.Join(", ", values) + ")";
    }

    /// <summary>
    /// Builds a page-row insert: the record id and one column per given field, the values bound as <c>@v0</c>,
    /// <c>@v1</c>, ... in the order of <paramref name="fields"/>.
    /// </summary>
    /// <remarks>
    /// A create inserts one row into every resolved page, so with no field it inserts the key only and every
    /// other column is NULL.
    /// </remarks>
    /// <param name="page">The resolved page table.</param>
    /// <param name="fields">The fields of that page whose values are supplied; may be empty.</param>
    /// <returns>The statement text, with parameters <c>@id</c> and <c>@v&lt;i&gt;</c>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="page"/> or <paramref name="fields"/> is null.</exception>
    /// <exception cref="ArgumentException">A field is null or lies on another page.</exception>
    internal static string BuildPageInsert(SchemaPage page, IReadOnlyList<SchemaField> fields)
    {
        ArgumentNullException.ThrowIfNull(page);
        RequireFieldsOf(page, fields);

        var columns = new List<string>(fields.Count + 1) { SqlIdentifier.Quote(page.GlobalRecordIdColumn) };
        var values = new List<string>(fields.Count + 1) { "@" + IdParameter };
        for (var i = 0; i < fields.Count; i++)
        {
            columns.Add(SqlIdentifier.Quote(fields[i].Column.CatalogName));
            values.Add("@" + ValueParameter(i));
        }

        return "INSERT INTO " + SqlIdentifier.Table(page.Table) + " (" + string.Join(", ", columns) + ")"
            + " VALUES (" + string.Join(", ", values) + ")";
    }

    /// <summary>
    /// Builds the insert of a missing page row during an update, taking its key from the locked base row and
    /// binding the supplied field values in the order of <paramref name="fields"/>.
    /// </summary>
    /// <param name="schema">The form's schema.</param>
    /// <param name="page">The resolved page table.</param>
    /// <param name="fields">The fields of that page whose values are supplied.</param>
    /// <returns>The statement text, with parameters <c>@id</c> and <c>@v&lt;i&gt;</c>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="schema"/>, <paramref name="page"/> or <paramref name="fields"/> is null.</exception>
    /// <exception cref="ArgumentException">A field is null or lies on another page.</exception>
    internal static string BuildPageRepairInsert(FormSchema schema, SchemaPage page, IReadOnlyList<SchemaField> fields)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(page);
        RequireFieldsOf(page, fields);

        var baseId = BaseAlias + "." + SqlIdentifier.Quote(schema.GlobalRecordId.CatalogName);
        var columns = new List<string>(fields.Count + 1) { SqlIdentifier.Quote(page.GlobalRecordIdColumn) };
        var values = new List<string>(fields.Count + 1) { baseId };
        for (var i = 0; i < fields.Count; i++)
        {
            columns.Add(SqlIdentifier.Quote(fields[i].Column.CatalogName));
            values.Add("@" + ValueParameter(i));
        }

        return "INSERT INTO " + SqlIdentifier.Table(page.Table) + " (" + string.Join(", ", columns) + ")"
            + " SELECT " + string.Join(", ", values) + " FROM " + schema.BaseRef + " AS " + BaseAlias
            + " WHERE " + baseId + " = @" + IdParameter;
    }

    /// <summary>
    /// Builds a page-row update of the given fields only, keyed by the record id: <c>[c0] = @v0, [c1] = @v1</c>, ...
    /// </summary>
    /// <param name="page">The resolved page table.</param>
    /// <param name="fields">The fields of that page whose values are supplied; at least one.</param>
    /// <returns>The statement text, with parameters <c>@id</c> and <c>@v&lt;i&gt;</c>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="page"/> or <paramref name="fields"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="fields"/> is empty, or a field is null or lies on another page.</exception>
    internal static string BuildPageUpdate(SchemaPage page, IReadOnlyList<SchemaField> fields)
    {
        ArgumentNullException.ThrowIfNull(page);
        RequireFieldsOf(page, fields);
        if (fields.Count == 0)
        {
            throw new ArgumentException(NoFieldsToUpdate, nameof(fields));
        }

        var assignments = new string[fields.Count];
        for (var i = 0; i < assignments.Length; i++)
        {
            assignments[i] = SqlIdentifier.Quote(fields[i].Column.CatalogName) + " = @" + ValueParameter(i);
        }

        return "UPDATE " + SqlIdentifier.Table(page.Table) + " SET " + string.Join(", ", assignments)
            + " WHERE " + SqlIdentifier.Quote(page.GlobalRecordIdColumn) + " = @" + IdParameter;
    }

    /// <summary>
    /// Builds the base-row update of an update: the present last-save stamp columns, keyed by the record id.
    /// <c>FKEY</c>, <c>RecStatus</c> and the first-save stamps are never written.
    /// </summary>
    /// <param name="schema">The form's schema.</param>
    /// <returns>
    /// The statement text, with parameters <c>@id</c> and <c>@sn</c> and/or <c>@st</c>; null when the base table has
    /// neither last-save column, in which case the statement is skipped.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="schema"/> is null.</exception>
    internal static string? BuildBaseStampUpdate(FormSchema schema)
    {
        ArgumentNullException.ThrowIfNull(schema);

        var stamps = LastSaveStamps(schema);
        if (stamps.Length == 0)
        {
            return null;
        }

        return "UPDATE " + schema.BaseRef + " SET " + string.Join(", ", stamps.Select(Assignment))
            + " WHERE " + SqlIdentifier.Quote(schema.GlobalRecordId.CatalogName) + " = @" + IdParameter;
    }

    /// <summary>
    /// Builds statement 2 of an update or delete: the status of each base row whose <c>GlobalRecordId</c> equals
    /// <c>@id</c>, read with exclusive row locks held until the transaction ends.
    /// </summary>
    /// <remarks>The id comparison follows the column collation.</remarks>
    /// <param name="schema">The form's schema.</param>
    /// <returns>The statement text, with parameter <c>@id</c> and the single result column in <c>RecStatus</c> catalog spelling.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="schema"/> is null.</exception>
    internal static string BuildLockedStatusSelect(FormSchema schema)
    {
        ArgumentNullException.ThrowIfNull(schema);

        return "SELECT " + SqlIdentifier.Quote(schema.RecStatus.CatalogName)
            + " FROM " + schema.BaseRef + " WITH (XLOCK, ROWLOCK, HOLDLOCK)"
            + " WHERE " + SqlIdentifier.Quote(schema.GlobalRecordId.CatalogName) + " = @" + IdParameter;
    }

    /// <summary>Builds the read of the stored id of the already-locked base row.</summary>
    /// <param name="schema">The form's schema.</param>
    /// <returns>The statement text, with parameter <c>@id</c>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="schema"/> is null.</exception>
    internal static string BuildStoredIdSelect(FormSchema schema)
    {
        ArgumentNullException.ThrowIfNull(schema);

        var recordIdColumn = SqlIdentifier.Quote(schema.GlobalRecordId.CatalogName);
        return "SELECT " + recordIdColumn + " FROM " + schema.BaseRef + " WHERE " + recordIdColumn + " = @" + IdParameter;
    }

    /// <summary>
    /// Builds the soft delete: <c>RecStatus</c> set to <c>@rs</c> (0) and the present last-save stamp columns, on
    /// the base row only. Page rows are not rewritten.
    /// </summary>
    /// <remarks>
    /// A bare <c>OUTPUT</c> clause is refused by SQL Server on a table with an enabled trigger;
    /// Epi Info creates its data tables without triggers.
    /// </remarks>
    /// <param name="schema">The form's schema.</param>
    /// <returns>
    /// The statement text, with parameters <c>@id</c>, <c>@rs</c> and, when stamp columns exist, <c>@sn</c> and
    /// <c>@st</c>. The statement returns the stored <c>GlobalRecordId</c> of the updated row.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="schema"/> is null.</exception>
    internal static string BuildSoftDelete(FormSchema schema)
    {
        ArgumentNullException.ThrowIfNull(schema);

        var assignments = new List<string> { SqlIdentifier.Quote(schema.RecStatus.CatalogName) + " = @" + StatusParameter };
        assignments.AddRange(LastSaveStamps(schema).Select(Assignment));
        var recordIdColumn = SqlIdentifier.Quote(schema.GlobalRecordId.CatalogName);

        return "UPDATE " + schema.BaseRef + " SET " + string.Join(", ", assignments)
            + " OUTPUT INSERTED." + recordIdColumn
            + " WHERE " + recordIdColumn + " = @" + IdParameter;
    }

    /// <summary>Binds <c>@res</c> of <see cref="AppLockStatement"/>: <see cref="AppLockResourcePrefix"/> and the base table's catalog spelling.</summary>
    /// <param name="schema">The form's schema.</param>
    /// <returns>The parameters.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="schema"/> is null.</exception>
    internal static DbParameters BindLockResource(FormSchema schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        return new DbParameters().AddText(ResourceParameter, AppLockResourcePrefix + schema.BaseTable, AppLockResourceSize);
    }

    /// <summary>
    /// Binds <c>@id</c> of <see cref="BuildLockedStatusSelect"/> and <see cref="BuildStoredIdSelect"/>, unbounded so a
    /// long caller-supplied id is never truncated to a match.
    /// </summary>
    /// <param name="globalRecordId">The record id as supplied.</param>
    /// <returns>The parameters.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="globalRecordId"/> is null.</exception>
    internal static DbParameters BindRecordId(string globalRecordId) =>
        new DbParameters().AddLookupText(IdParameter, globalRecordId);

    /// <summary>
    /// Binds <see cref="BuildBaseInsert"/>: <c>@id</c>, <c>@rs</c> = 1 as <see cref="DbType.Int16"/>, and the stamp
    /// parameters its present stamp columns use.
    /// </summary>
    /// <param name="schema">The form's schema.</param>
    /// <param name="globalRecordId">The new record id.</param>
    /// <param name="stamp">The call's stamp.</param>
    /// <returns>The parameters.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="schema"/> or <paramref name="globalRecordId"/> is null.</exception>
    /// <exception cref="InvalidOperationException">The logon name is longer than a present logon column holds.</exception>
    internal static DbParameters BindBaseInsert(FormSchema schema, string globalRecordId, SaveStamp stamp)
    {
        ArgumentNullException.ThrowIfNull(schema);

        var parameters = BindRecordId(globalRecordId).Add(StatusParameter, ActiveStatus, DbType.Int16);
        AddStamps(parameters, InsertStamps(schema), stamp);
        return parameters;
    }

    /// <summary>Binds <see cref="BuildBaseStampUpdate"/>: <c>@id</c> and the stamp parameters of the present last-save columns.</summary>
    /// <param name="schema">The form's schema.</param>
    /// <param name="globalRecordId">The caller-supplied record id matched by the locked read.</param>
    /// <param name="stamp">The call's stamp.</param>
    /// <returns>The parameters.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="schema"/> or <paramref name="globalRecordId"/> is null.</exception>
    /// <exception cref="InvalidOperationException">The logon name is longer than the logon column holds.</exception>
    internal static DbParameters BindBaseStampUpdate(FormSchema schema, string globalRecordId, SaveStamp stamp)
    {
        ArgumentNullException.ThrowIfNull(schema);

        var parameters = BindRecordId(globalRecordId);
        AddStamps(parameters, LastSaveStamps(schema), stamp);
        return parameters;
    }

    /// <summary>
    /// Binds <see cref="BuildSoftDelete"/>: <c>@id</c>, <c>@rs</c> = 0 as <see cref="DbType.Int16"/>, and the stamp
    /// parameters of the present last-save columns.
    /// </summary>
    /// <param name="schema">The form's schema.</param>
    /// <param name="globalRecordId">The caller-supplied record id matched by the locked read.</param>
    /// <param name="stamp">The call's stamp.</param>
    /// <returns>The parameters.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="schema"/> or <paramref name="globalRecordId"/> is null.</exception>
    /// <exception cref="InvalidOperationException">The logon name is longer than the logon column holds.</exception>
    internal static DbParameters BindSoftDelete(FormSchema schema, string globalRecordId, SaveStamp stamp)
    {
        ArgumentNullException.ThrowIfNull(schema);

        var parameters = BindRecordId(globalRecordId).Add(StatusParameter, DeletedStatus, DbType.Int16);
        AddStamps(parameters, LastSaveStamps(schema), stamp);
        return parameters;
    }

    /// <summary>
    /// Binds <see cref="BuildPageInsert"/>, <see cref="BuildPageUpdate"/> and <see cref="BuildPageRepairInsert"/>:
    /// <c>@id</c> and one <c>@v&lt;i&gt;</c> per write, typed by the field's column family and sized to its column.
    /// </summary>
    /// <remarks>A null value binds SQL NULL with the family's type, so a supplied null stores NULL.</remarks>
    /// <param name="globalRecordId">The record id.</param>
    /// <param name="writes">The writes, in the order the statement's fields were given.</param>
    /// <returns>The parameters.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="globalRecordId"/> or <paramref name="writes"/> is null.</exception>
    /// <exception cref="InvalidOperationException">
    /// A value's CLR type does not match its column family, or a text value does not fit its column.
    /// </exception>
    internal static DbParameters BindPageValues(string globalRecordId, IReadOnlyList<FieldWrite> writes)
    {
        ArgumentNullException.ThrowIfNull(writes);

        var parameters = BindRecordId(globalRecordId);
        for (var i = 0; i < writes.Count; i++)
        {
            var (field, value) = writes[i];
            ArgumentNullException.ThrowIfNull(field, nameof(writes));
            parameters.AddWrite(ValueParameter(i), field.Family, field.Column.Capacity, field.Column.CodePage, value);
        }

        return parameters;
    }

    /// <summary>
    /// Groups the values of a write by page table: each key resolved to its data field ignoring case, the pages in
    /// <see cref="FormSchema.Pages"/> order and each page's fields in <see cref="SchemaField.Index"/> order.
    /// </summary>
    /// <remarks>
    /// The domain layer has already resolved and validated every key, so a key that names no data field, or two
    /// keys naming one field, is a programming error. The store does no validation of values of its own.
    /// </remarks>
    /// <param name="schema">The form's schema.</param>
    /// <param name="values">The values, keyed by field name in any casing.</param>
    /// <param name="everyPage">
    /// True to return every resolved page, including pages with no supplied value (a create writes one row per
    /// page); false to return only pages with at least one supplied value (an update).
    /// </param>
    /// <returns>The writes per page.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="schema"/> or <paramref name="values"/> is null.</exception>
    /// <exception cref="InvalidOperationException">
    /// A key names no data field, two keys name the same field ignoring case, or a field lies on a page that is not
    /// a resolved page of the schema.
    /// </exception>
    internal static IReadOnlyList<PageWrite> GroupValues(
        FormSchema schema, IReadOnlyDictionary<string, object?> values, bool everyPage)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(values);

        var byPage = new Dictionary<SchemaPage, List<FieldWrite>>(schema.Pages.Count);
        foreach (var page in schema.Pages)
        {
            byPage.Add(page, []);
        }

        var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in values)
        {
            if (!schema.TryGetField(name, out var field))
            {
                throw new InvalidOperationException(UnknownField);
            }

            if (!written.Add(field.Name))
            {
                throw new InvalidOperationException(DuplicateField);
            }

            if (!byPage.TryGetValue(field.Page, out var pageWrites))
            {
                throw new InvalidOperationException(ForeignPage);
            }

            pageWrites.Add(new FieldWrite(field, value));
        }

        var result = new List<PageWrite>(schema.Pages.Count);
        foreach (var page in schema.Pages)
        {
            var pageWrites = byPage[page];
            if (everyPage || pageWrites.Count > 0)
            {
                var ordered = pageWrites.OrderBy(write => write.Field.Index).ToArray();
                result.Add(new PageWrite(page, Array.AsReadOnly(ordered)));
            }
        }

        return result.AsReadOnly();
    }

    /// <summary>
    /// Creates a record in one Read Committed transaction: the application lock, the base insert, one insert per
    /// resolved page in position order, and the read-back of the new record, then the commit.
    /// </summary>
    /// <remarks>
    /// The new id is <see cref="Guid.NewGuid"/> in lowercase hyphenated form. Every page gets a row keyed by it,
    /// including pages with no supplied value; an absent key stays NULL. The record is read inside the transaction,
    /// after the writes, and returned only once the commit has succeeded; the <see cref="WriteAudit.Create"/> event
    /// follows the commit.
    /// </remarks>
    /// <param name="runner">The call's runner, outside any transaction.</param>
    /// <param name="loaded">
    /// The form's metadata, resolved before the write transaction began. It was read on this call's connection or
    /// reused from an earlier store or permission call in the same request.
    /// </param>
    /// <param name="values">Validated, typed values keyed by data-field name.</param>
    /// <param name="options">The store settings, for the write observer and the audit sink.</param>
    /// <returns>The created record, with its own-status position and count.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="DataStoreUnavailableException">The application lock was refused (after rollback).</exception>
    /// <exception cref="InvalidOperationException">
    /// A key or value does not fit the schema, or the new record could not be read back (after rollback).
    /// </exception>
    internal static async Task<RecordDto> CreateAsync(
        SqlCommandRunner runner,
        LoadedForm loaded,
        IReadOnlyDictionary<string, object?> values,
        DataStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(loaded);
        ArgumentNullException.ThrowIfNull(options);

        var schema = loaded.Schema;
        var pages = GroupValues(schema, values, everyPage: true);
        var globalRecordId = Guid.NewGuid().ToString();

        var record = await runner.InTransactionAsync(
            IsolationLevel.ReadCommitted,
            async transaction =>
            {
                await AcquireAppLockAsync(transaction, schema);
                var stamp = SaveStamp.Now();

                Observe(options, schema.BaseTable, globalRecordId, transaction);
                var uniqueKey = await transaction.ExecuteScalarAsync<int>(
                    BuildBaseInsert(schema), BindBaseInsert(schema, globalRecordId, stamp));

                foreach (var page in pages)
                {
                    Observe(options, page.Page.Table, globalRecordId, transaction);
                    await transaction.ExecuteAsync(
                        BuildPageInsert(page.Page, FieldsOf(page)), BindPageValues(globalRecordId, page.Fields));
                }

                // The record read back must be the base row this insert created, identified by its OUTPUT key.
                var created = await RecordReader.GetByIdAsync(transaction, loaded, globalRecordId);
                if (created is null || created.UniqueKey != uniqueKey)
                {
                    throw new InvalidOperationException(CreatedRecordUnreadable);
                }

                return TransactionResult.Commit(created);
            });

        Audit(options, schema.ViewId, record.GlobalRecordId, WriteAudit.Create);
        return record;
    }

    /// <summary>
    /// Updates a record in one Read Committed transaction: the application lock, the locked status read, the
    /// last-save stamps, an update of each page with at least one supplied field, and the read-back, then the
    /// commit.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only supplied keys are written, and a supplied null stores NULL; pages without a supplied field are not
    /// touched. <c>FKEY</c>, <c>RecStatus</c> and the first-save stamps never change. An update with no supplied
    /// values still writes each last-save column that exists; if neither exists, no base update runs.
    /// </para>
    /// <para>
    /// A page update that affects no row means the page row is missing, which legacy repaired by inserting the row
    /// and updating again; here the row is inserted with the supplied values, which leaves the same row.
    /// </para>
    /// <para>
    /// The keyed statements bind the id as supplied, which the locked read matched to exactly one base row.
    /// A repaired page row takes the stored id from that row. The returned record and its audit event carry the
    /// stored id.
    /// </para>
    /// </remarks>
    /// <param name="runner">The call's runner, outside any transaction.</param>
    /// <param name="loaded">
    /// The form's metadata, resolved before the write transaction began. It was read on this call's connection or
    /// reused from an earlier store or permission call in the same request.
    /// </param>
    /// <param name="globalRecordId">The caller-supplied record id.</param>
    /// <param name="values">Validated, typed values keyed by data-field name.</param>
    /// <param name="options">The store settings, for the write observer and the audit sink.</param>
    /// <returns>The updated record, or null when no base row has the id (nothing is written).</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="RecordDeletedException">The record is soft-deleted (after rollback, nothing written).</exception>
    /// <exception cref="DataStoreUnavailableException">The application lock was refused (after rollback).</exception>
    /// <exception cref="InvalidOperationException">
    /// More than one base row matches the id, a key or value does not fit the schema, or the record could not be
    /// read back (after rollback).
    /// </exception>
    internal static async Task<RecordDto?> UpdateAsync(
        SqlCommandRunner runner,
        LoadedForm loaded,
        string globalRecordId,
        IReadOnlyDictionary<string, object?> values,
        DataStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(loaded);
        ArgumentNullException.ThrowIfNull(globalRecordId);
        ArgumentNullException.ThrowIfNull(options);

        var schema = loaded.Schema;
        var pages = GroupValues(schema, values, everyPage: false);

        var record = await runner.InTransactionAsync<RecordDto?>(
            IsolationLevel.ReadCommitted,
            async transaction =>
            {
                await AcquireAppLockAsync(transaction, schema);

                var status = await ReadLockedRowAsync(transaction, schema, globalRecordId);
                if (status is null)
                {
                    return TransactionResult.Rollback<RecordDto?>(null);
                }

                if (status == DeletedStatus)
                {
                    throw new RecordDeletedException();
                }

                var stamp = SaveStamp.Now();

                var stampUpdate = BuildBaseStampUpdate(schema);
                if (stampUpdate is not null)
                {
                    Observe(options, schema.BaseTable, globalRecordId, transaction);
                    await transaction.ExecuteAsync(stampUpdate, BindBaseStampUpdate(schema, globalRecordId, stamp));
                }

                foreach (var page in pages)
                {
                    var fields = FieldsOf(page);
                    Observe(options, page.Page.Table, globalRecordId, transaction);
                    var affected = await transaction.ExecuteAsync(
                        BuildPageUpdate(page.Page, fields), BindPageValues(globalRecordId, page.Fields));

                    if (affected == 0)
                    {
                        Observe(options, page.Page.Table, globalRecordId, transaction);
                        await transaction.ExecuteAsync(
                            BuildPageRepairInsert(schema, page.Page, fields), BindPageValues(globalRecordId, page.Fields));
                    }
                }

                var updated = await RecordReader.GetByIdAsync(transaction, loaded, globalRecordId)
                    ?? throw new InvalidOperationException(UpdatedRecordUnreadable);

                return TransactionResult.Commit<RecordDto?>(updated);
            });

        if (record is not null)
        {
            Audit(options, schema.ViewId, record.GlobalRecordId, WriteAudit.Update);
        }

        return record;
    }

    /// <summary>
    /// Soft-deletes a record in one Read Committed transaction: the application lock, the locked status read and,
    /// for an active record, <c>RecStatus</c> 0 with the last-save stamps, then the commit.
    /// </summary>
    /// <remarks>
    /// The delete statement binds the caller's id once the locked read matches it to exactly one base row. The
    /// write observer receives the supplied id; the <see cref="WriteAudit.Delete"/> event follows the commit and
    /// carries the stored id returned by the delete statement. If the row is already deleted, the writer reads
    /// its stored id while the base row lock is held, rolls back without writing or stamping anything, and reports
    /// <see cref="WriteAudit.DeleteUnchanged"/> with that id. Page rows are never rewritten.
    /// </remarks>
    /// <param name="runner">The call's runner, outside any transaction.</param>
    /// <param name="loaded">
    /// The form's metadata, resolved before the write transaction began. It was read on this call's connection or
    /// reused from an earlier store or permission call in the same request.
    /// </param>
    /// <param name="globalRecordId">The caller-supplied record id.</param>
    /// <param name="options">The store settings, for the write observer and the audit sink.</param>
    /// <returns>True when the record exists, whether it was active or already deleted; false when no base row has the id.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="DataStoreUnavailableException">The application lock was refused (after rollback).</exception>
    /// <exception cref="InvalidOperationException">
    /// More than one base row matches the id, or the delete statement or already-deleted read does not return the
    /// stored id (after rollback).
    /// </exception>
    internal static async Task<bool> SoftDeleteAsync(
        SqlCommandRunner runner,
        LoadedForm loaded,
        string globalRecordId,
        DataStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(loaded);
        ArgumentNullException.ThrowIfNull(globalRecordId);
        ArgumentNullException.ThrowIfNull(options);

        var schema = loaded.Schema;
        var result = await runner.InTransactionAsync(
            IsolationLevel.ReadCommitted,
            async transaction =>
            {
                await AcquireAppLockAsync(transaction, schema);

                var status = await ReadLockedRowAsync(transaction, schema, globalRecordId);
                if (status is null)
                {
                    return TransactionResult.Rollback(new DeleteResult(DeleteOutcome.NotFound, globalRecordId));
                }

                if (status == DeletedStatus)
                {
                    var unchangedId = await transaction.ExecuteScalarAsync<string>(
                        BuildStoredIdSelect(schema), BindRecordId(globalRecordId))
                        ?? throw new InvalidOperationException(StoredRecordIdMissing);
                    return TransactionResult.Rollback(new DeleteResult(DeleteOutcome.Unchanged, unchangedId));
                }

                var stamp = SaveStamp.Now();
                Observe(options, schema.BaseTable, globalRecordId, transaction);
                var storedId = await transaction.ExecuteScalarAsync<string>(
                    BuildSoftDelete(schema), BindSoftDelete(schema, globalRecordId, stamp))
                    ?? throw new InvalidOperationException(DeletedRecordIdMissing);

                return TransactionResult.Commit(new DeleteResult(DeleteOutcome.Deleted, storedId));
            });

        switch (result.Outcome)
        {
            case DeleteOutcome.Deleted:
                Audit(options, schema.ViewId, result.GlobalRecordId, WriteAudit.Delete);
                return true;
            case DeleteOutcome.Unchanged:
                Audit(options, schema.ViewId, result.GlobalRecordId, WriteAudit.DeleteUnchanged);
                return true;
            default:
                return false;
        }
    }

    // Statement 1 of every write. The lock is owned by the transaction, so SqlSession's rollback or the commit
    // releases it; a refused lock leaves nothing written.
    private static async Task AcquireAppLockAsync(SqlCommandRunner transaction, FormSchema schema)
    {
        var result = await transaction.ExecuteScalarAsync<int>(AppLockStatement, BindLockResource(schema));
        if (result < 0)
        {
            throw new DataStoreUnavailableException();
        }
    }

    // Statement 2 of an update or delete. Buffer at most two matching rows and close the reader before
    // interpreting the result, so no reader is open when the observer queries through the transaction.
    private static async Task<int?> ReadLockedRowAsync(
        SqlCommandRunner transaction, FormSchema schema, string globalRecordId)
    {
        var rows = await transaction.QueryRowsAsync(
            BuildLockedStatusSelect(schema), BindRecordId(globalRecordId), maxRows: LockedRowsToRead);
        return ReadLockedStatus(schema, rows);
    }

    /// <summary>Reads the status of the only matching base row, or refuses an id that matches more than one.</summary>
    /// <param name="schema">The form's schema.</param>
    /// <param name="rows">
    /// Up to two buffered rows from <see cref="BuildLockedStatusSelect"/>, keyed by catalog column name.
    /// A second row is sufficient to refuse the id.
    /// </param>
    /// <returns>The stored status, or null when no row matches.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="schema"/> or <paramref name="rows"/> is null.</exception>
    /// <exception cref="InvalidOperationException">More than one row matches, or the stored status is missing or invalid.</exception>
    internal static int? ReadLockedStatus(FormSchema schema, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(rows);

        if (rows.Count == 0)
        {
            return null;
        }

        if (rows.Count > 1)
        {
            throw new InvalidOperationException(AmbiguousRecordId);
        }

        if (!rows[0].TryGetValue(schema.RecStatus.CatalogName, out var status))
        {
            throw new InvalidOperationException(LockedRowMissingColumn);
        }

        return FormSchema.ReadRecStatus(status);
    }

    // Called immediately before every insert and update statement; an exception from the observer propagates
    // unchanged and rolls the write back.
    private static void Observe(DataStoreOptions options, string table, string globalRecordId, SqlCommandRunner transaction)
    {
        var observer = options.WriteObserver;
        if (observer is null)
        {
            return;
        }

        var live = transaction.Transaction ?? throw new InvalidOperationException(OutsideTransaction);
        observer(new WriteStep(table, globalRecordId, live));
    }

    // Reports an event once the transaction has ended. The write has already committed (or, for an unchanged
    // delete, has been rolled back with nothing written), so a failing sink must not turn that outcome into an
    // error: its exception is deliberately dropped.
    private static void Audit(DataStoreOptions options, int viewId, string globalRecordId, string operation)
    {
        var sink = options.AuditSink;
        if (sink is null)
        {
            return;
        }

        try
        {
            sink(new WriteAudit(viewId, globalRecordId, operation));
        }
        catch (Exception)
        {
            // Audit output is reporting only; the completed write's result stands.
        }
    }

    private static void AddStamps(DbParameters parameters, IReadOnlyList<StampColumn> stamps, SaveStamp stamp)
    {
        int? nameSize = null;
        var hasTime = false;
        foreach (var column in stamps)
        {
            if (column.Parameter == StampNameParameter)
            {
                var capacity = column.Column.Capacity is > 0 ? column.Column.Capacity.Value : UnboundedSize;
                nameSize = nameSize is null ? capacity : NarrowerSize(nameSize.Value, capacity);
            }
            else
            {
                hasTime = true;
            }
        }

        // One @sn fills every logon column of the statement, so it is sized to the narrowest of them: a name that
        // fits that column fits them all, and one that does not is refused before it is sent.
        if (nameSize is { } size)
        {
            parameters.Add(StampNameParameter, stamp.LogonName, DbType.String, size);
        }

        if (hasTime)
        {
            parameters.Add(StampTimeParameter, stamp.Time, DbType.DateTime);
        }
    }

    // -1 (unbounded) is wider than any positive size.
    private static int NarrowerSize(int left, int right) =>
        left == UnboundedSize ? right : right == UnboundedSize ? left : Math.Min(left, right);

    private static StampColumn[] InsertStamps(FormSchema schema) => PresentStamps(
        new StampCandidate(schema.FirstSaveLogonName, StampNameParameter),
        new StampCandidate(schema.FirstSaveTime, StampTimeParameter),
        new StampCandidate(schema.LastSaveLogonName, StampNameParameter),
        new StampCandidate(schema.LastSaveTime, StampTimeParameter));

    private static StampColumn[] LastSaveStamps(FormSchema schema) => PresentStamps(
        new StampCandidate(schema.LastSaveLogonName, StampNameParameter),
        new StampCandidate(schema.LastSaveTime, StampTimeParameter));

    private static StampColumn[] PresentStamps(params StampCandidate[] candidates)
    {
        var present = new List<StampColumn>(candidates.Length);
        foreach (var candidate in candidates)
        {
            if (candidate.Column is { } column)
            {
                present.Add(new StampColumn(column, candidate.Parameter));
            }
        }

        return [.. present];
    }

    private static string Assignment(StampColumn stamp) =>
        SqlIdentifier.Quote(stamp.Column.CatalogName) + " = @" + stamp.Parameter;

    private static string ValueParameter(int index) =>
        ValueParameterPrefix + index.ToString(CultureInfo.InvariantCulture);

    private static SchemaField[] FieldsOf(PageWrite page) =>
        page.Fields.Select(write => write.Field).ToArray();

    private static void RequireFieldsOf(SchemaPage page, IReadOnlyList<SchemaField> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        foreach (var field in fields)
        {
            if (field is null || field.Page != page)
            {
                throw new ArgumentException(FieldOfOtherPage, nameof(fields));
            }
        }
    }

    private readonly record struct StampCandidate(SchemaColumn? Column, string Parameter);

    private readonly record struct StampColumn(SchemaColumn Column, string Parameter);

    private enum DeleteOutcome
    {
        NotFound,
        Unchanged,
        Deleted,
    }

    private readonly record struct DeleteResult(DeleteOutcome Outcome, string GlobalRecordId);
}
