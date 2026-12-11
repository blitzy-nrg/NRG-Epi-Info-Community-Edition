using System.Data;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Dapper;
using EpiInfo.Api.Errors;
using EpiInfo.Api.Tests.Infrastructure;
using EpiInfo.Data;
using EpiInfo.Data.Metadata;
using EpiInfo.Data.Records;
using EpiInfo.Data.Sql;
using EpiInfo.Domain.Contracts;
using Microsoft.AspNetCore.WebUtilities;
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;
using static System.FormattableString;

namespace EpiInfo.Api.Tests.Integration;

/// <summary>
/// SC-5 against the seeded <c>EpiRehearsal</c> database: navigation by position over the active and the
/// all-records set, the records list with its <c>q</c> filter, paging and deleted toggle, and search by exact text,
/// the <c>*</c> and <c>%</c> wildcards, an empty value, the number and date operators and AND across criteria,
/// with the 200-item cap and the projection of grid columns from a page other than the criterion's.
/// </summary>
/// <remarks>
/// <para>
/// Record order is <c>UniqueKey</c> ascending, the order the legacy "[n] of N" display counts in
/// (<c>RunTimeView.UpdateCurrentRecordNumber</c>: <c>COUNT(*) WHERE UniqueKey &lt;= id</c>). Every expectation is
/// read by direct, parameterised SQL in the same test and never compared with a literal total, so records that
/// earlier tests and runs leave behind change only the expected sets. The column collation decides case and
/// trailing-space rules alike for the API and the expected query.
/// </para>
/// <para>
/// Tests create their own <c>it-</c> records through the API. The ambiguity test inserts base rows only within
/// a transaction that rolls back. Seeded rows are only read. Table and column names come from the form
/// definition (metadata) resolved to their catalog spelling and are bracket-quoted.
/// </para>
/// </remarks>
[Collection(IntegrationCollection.Name)]
[Trait("Category", "Integration")]
public sealed class NavigationAndSearchTests
{
    private const string CaseReport = "CaseReport";
    private const string FoodHistory = "FoodHistory";

    // The fields the SC-5 cases name; each is checked against the live definition before it is used.
    private const string LastName = "LastName";
    private const string Age = "Age";
    private const string DateOfInterview = "DateofInterview";
    private const string PatientAddress = "PatientAddress";
    private const string StoolCollectionDate = "StoolCollectionDate";

    private const int SearchCap = 200;
    private const int MaxPageSize = 200;
    private const int DefaultPageSize = 50;

    private const string JsonMediaType = "application/json";
    private const string ProblemMediaType = "application/problem+json";
    private const string PositionOutOfRange = "position_out_of_range";
    private const string IsoDate = "yyyy-MM-dd";

    private const string TextType = "text";
    private const string NumberType = "number";
    private const string DateType = "date";

    // A value holding none of these is an exact equality for the search parser and a literal for SQL LIKE, so
    // the expected query and the API read it the same way.
    private static readonly char[] PatternCharacters = ['%', '*', '?', '\'', '[', '_'];

    private static readonly string[] ComparisonOperators = ["=", "<", "<=", ">", ">=", "<>"];

    private readonly IntegrationFixture fixture;
    private readonly ITestOutputHelper output;

    public NavigationAndSearchTests(IntegrationFixture fixture, ITestOutputHelper output)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        ArgumentNullException.ThrowIfNull(output);

        this.fixture = fixture;
        this.output = output;
    }

    /// <summary>Both seeded forms, each over the active set and over every record.</summary>
    public static TheoryData<string, bool> FormsAndSets => new()
    {
        { CaseReport, false },
        { CaseReport, true },
        { FoodHistory, false },
        { FoodHistory, true },
    };

    /// <summary>The two spellings of an empty search value.</summary>
    public static TheoryData<string?> EmptyTextValues => new() { null, string.Empty };

    /// <summary>
    /// Each comparison operator on a number field (CaseReport <c>Age</c>) and a date field (FoodHistory
    /// <c>DateofInterview</c>).
    /// </summary>
    public static TheoryData<string, string, string> ComparisonCases
    {
        get
        {
            var data = new TheoryData<string, string, string>();
            foreach (var comparison in ComparisonOperators)
            {
                data.Add(CaseReport, Age, comparison);
                data.Add(FoodHistory, DateOfInterview, comparison);
            }

            return data;
        }
    }

    /// <summary>
    /// First, next, previous, go-to middle, last and previous-from-last each resolve to <c>at/{p}</c> over the set
    /// the <c>includeDeleted</c> toggle chooses and return the record at that <c>UniqueKey</c> ordinal; the count is
    /// that set's size, and a position outside it is 404 <c>position_out_of_range</c>.
    /// </summary>
    /// <remarks>
    /// Previous at 1 and next at the last position are clamped by the client and never sent, so they have no request
    /// here. The record's own <c>position</c> and <c>count</c> follow its status, whichever set was navigated.
    /// </remarks>
    [Theory]
    [MemberData(nameof(FormsAndSets))]
    public async Task PositionsResolveToTheRecordAtThatOrdinalOfTheChosenSet(string formName, bool includeDeleted)
    {
        await using var host = await StartHostAsync();
        var form = await LoadFormAsync(host.Client, formName);
        var keys = await ReadOrderedKeysAsync(form);
        var set = keys.Set(includeDeleted);
        var n = set.Count;
        Assert.True(n >= 3, $"{formName} holds {n} record(s) in the chosen set; start, middle and end need three");

        var count = await GetJsonAsync(host.Client, form.Records("/count" + IncludeDeletedQuery(includeDeleted)));
        Assert.Equal(n, count.GetProperty("count").GetInt32());

        var middle = (n + 1) / 2;

        // First, next from 1, previous from 2, go-to middle, last, previous from last.
        int[] moves = [1, 2, 1, middle, n, n - 1];
        foreach (var position in moves)
        {
            await AssertRecordAtAsync(host.Client, form, keys, includeDeleted, position);
        }

        foreach (var position in new[] { 0, n + 1 })
        {
            using var response = await host.Client.GetAsync(
                form.Records(Invariant($"/at/{position}{IncludeDeletedQuery(includeDeleted)}")));
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal(PositionOutOfRange, await ProblemCodeAsync(response));
        }
    }

    /// <summary>
    /// An active record whose predecessor by <c>UniqueKey</c> is deleted, fetched at its all-records ordinal with
    /// <c>includeDeleted=true</c>, reports its active-set position, which differs, and the active count.
    /// </summary>
    [Theory]
    [InlineData(CaseReport)]
    [InlineData(FoodHistory)]
    public async Task ActiveRecordAfterADeletedOneReportsItsActiveSetPosition(string formName)
    {
        await using var host = await StartHostAsync();
        var form = await LoadFormAsync(host.Client, formName);
        var keys = await ReadOrderedKeysAsync(form);

        var index = -1;
        for (var i = 1; i < keys.All.Count; i++)
        {
            if (keys.All[i].RecStatus == 1 && keys.All[i - 1].RecStatus == 0)
            {
                index = i;
                break;
            }
        }

        Assert.True(index > 0, $"{formName} holds no active record directly after a deleted one; the seed provides one");
        var row = keys.All[index];
        var allOrdinal = index + 1;
        var activeOrdinal = Ordinal(keys.Active, row.GlobalRecordId);
        Assert.NotEqual(allOrdinal, activeOrdinal);

        var record = await GetJsonAsync(host.Client, form.Records(Invariant($"/at/{allOrdinal}?includeDeleted=true")));

        Assert.Equal(row.GlobalRecordId, RequiredString(record, "globalRecordId"));
        Assert.Equal(row.UniqueKey, record.GetProperty("uniqueKey").GetInt32());
        Assert.Equal(1, record.GetProperty("recStatus").GetInt32());
        Assert.Equal(activeOrdinal, record.GetProperty("position").GetInt32());
        Assert.Equal(keys.Active.Count, record.GetProperty("count").GetInt32());
    }

    /// <summary>
    /// A seeded soft-deleted record is read by id with <c>recStatus</c> 0, and its position and count are over every
    /// record, deleted ones included.
    /// </summary>
    [Theory]
    [InlineData(CaseReport)]
    [InlineData(FoodHistory)]
    public async Task DeletedRecordIsReadByIdWithItsPositionOverEveryRecord(string formName)
    {
        await using var host = await StartHostAsync();
        var form = await LoadFormAsync(host.Client, formName);
        var keys = await ReadOrderedKeysAsync(form);

        var deleted = SeededRows.Deleted(formName);
        Assert.NotEmpty(deleted);
        var id = deleted[0].GlobalRecordId;
        var stored = Assert.Single(keys.All, row => string.Equals(row.GlobalRecordId, id, StringComparison.Ordinal));
        Assert.Equal(0, stored.RecStatus);

        var record = await GetJsonAsync(host.Client, form.Records("/" + Uri.EscapeDataString(id)));

        Assert.Equal(id, RequiredString(record, "globalRecordId"));
        Assert.Equal(stored.UniqueKey, record.GetProperty("uniqueKey").GetInt32());
        Assert.Equal(0, record.GetProperty("recStatus").GetInt32());
        Assert.Equal(Ordinal(keys.All, id), record.GetProperty("position").GetInt32());
        Assert.Equal(keys.All.Count, record.GetProperty("count").GetInt32());
    }

    /// <summary>
    /// SQL Server equality pads trailing spaces even under case-sensitive and binary collations. A single row
    /// can be read by the trailing-space variant of its id, but two matching base rows are ambiguous.
    /// Both base rows are rolled back, leaving no match.
    /// </summary>
    [Fact]
    public async Task ReadByIdRejectsCollationEqualBaseRowsInARolledBackTransaction()
    {
        var id = $"it-{Guid.NewGuid():N}";
        var variant = id + " ";
        var session = new SqlSession(new DataStoreOptions { ConnectionString = fixture.Database.ConnectionString });

        var (form, countSql) = await session.WithConnectionAsync(async runner =>
        {
            var loaded = await MetadataReader.LoadAsync(runner, fixture.ViewIds[CaseReport]);
            var schema = loaded.Schema;
            var idColumn = QuoteName(schema.GlobalRecordId.CatalogName);
            var statusColumn = QuoteName(schema.RecStatus.CatalogName);
            var keyColumn = QuoteName(schema.UniqueKey.CatalogName);
            var insert = $"INSERT INTO {schema.BaseRef} ({idColumn}, {statusColumn})";
            var count = $"SELECT COUNT(*) FROM {schema.BaseRef} WHERE {idColumn} = @id";

            await runner.InTransactionAsync(IsolationLevel.Serializable, async transaction =>
            {
                var key = await TestDatabase.GuardAsync(transaction.Connection, "insert a base row and read its key", () =>
                    transaction.ExecuteScalarAsync<int>(
                        $"{insert} OUTPUT INSERTED.{keyColumn} VALUES (@id, @status)",
                        new DbParameters().Add("id", id, DbType.String, schema.GlobalRecordId.Capacity)
                            .Add("status", (short)1, DbType.Int16)), transaction.Token);
                var record = await RecordReader.GetByIdAsync(transaction, loaded, variant);
                Assert.NotNull(record);
                Assert.Equal(id, record.GlobalRecordId);
                Assert.Equal(key, record.UniqueKey);
                Assert.Equal(1, record.RecStatus);

                Assert.Equal(1, await TestDatabase.GuardAsync(transaction.Connection, "insert a second base row", () =>
                    transaction.ExecuteAsync(
                        $"{insert} VALUES (@id, @status)",
                        new DbParameters().Add("id", variant, DbType.String, schema.GlobalRecordId.Capacity)
                            .Add("status", (short)0, DbType.Int16)), transaction.Token));
                var matches = await TestDatabase.GuardAsync(transaction.Connection, "count matching base rows", () =>
                    transaction.ExecuteScalarAsync<int>(count, new DbParameters().AddLookupText("id", id)), transaction.Token);
                Assert.Equal(2, matches);

                foreach (var spelling in new[] { id, variant })
                {
                    var failure = await Record.ExceptionAsync(() => RecordReader.GetByIdAsync(transaction, loaded, spelling));
                    var error = Assert.IsType<InvalidOperationException>(failure);
                    Assert.True(
                        string.Equals(error.Message, "More than one base row has the record id.", StringComparison.Ordinal),
                        "The ambiguity error did not have the fixed, redacted message.");
                }

                return TransactionResult.Rollback(matches);
            });

            return (loaded, count);
        }, CancellationToken.None);

        await fixture.Database.RunAsync("count matching base rows", async connection =>
        {
            Assert.Equal(0, await connection.QuerySingleAsync<int>(new CommandDefinition(
                countSql, Parameters(("id", id, DbType.String)))));
        });

        Assert.Null(await session.WithConnectionAsync(
            runner => RecordReader.GetByIdAsync(runner, form, id), CancellationToken.None));
    }

    /// <summary>
    /// <c>q</c> is a contains match over the grid columns in which <c>%</c>, <c>_</c> and <c>[</c> are literal: the
    /// test's own record is found by part of its marker and by the marker's metacharacters as written, and each
    /// probe that would match only if its metacharacter kept its LIKE meaning finds nothing.
    /// </summary>
    [Fact]
    public async Task ListFilterIsAContainsMatchThatTakesItsMetacharactersLiterally()
    {
        await using var host = await StartHostAsync();
        var form = await LoadFormAsync(host.Client, CaseReport);

        var g = Guid.NewGuid().ToString("N");
        var marker = $"it-{g}-x%y_z[w]";
        AssertWritableTextGridColumn(form, LastName, marker.Length);
        var id = await CreateRecordAsync(host.Client, form, LastName, marker);

        await AssertListedAloneAsync(host.Client, form, $"it-{g}", id, marker);
        await AssertListedAloneAsync(host.Client, form, $"{g}-x%y_z[w]", id, marker);

        // Unescaped, % would span "x", _ would match "x" and [x] would be the class holding "x".
        foreach (var probe in new[] { $"{g}-%y", $"{g}-_", $"{g}-[x]" })
        {
            var list = await ListAsync(host.Client, form, "q=" + Uri.EscapeDataString(probe));
            Assert.Equal(0, list.GetProperty("total").GetInt32());
            Assert.Equal(0, list.GetProperty("items").GetArrayLength());
        }
    }

    /// <summary>An empty or all-space <c>q</c> applies no filter: the list holds every active record.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BlankListFilterAppliesNoFilter(bool whitespaceOnly)
    {
        await using var host = await StartHostAsync();
        var form = await LoadFormAsync(host.Client, CaseReport);
        var keys = await ReadOrderedKeysAsync(form);

        var query = whitespaceOnly ? "q=%20%20" : "q=";
        var list = await ListAsync(host.Client, form, Invariant($"{query}&pageSize={MaxPageSize}"));

        Assert.Equal(keys.Active.Count, list.GetProperty("total").GetInt32());
        Assert.Equal(
            keys.Active.Take(MaxPageSize).Select(row => row.GlobalRecordId),
            Items(list).Select(item => RequiredString(item, "globalRecordId")));
    }

    /// <summary>
    /// Walking every page of 200 lists the chosen set exactly once, in <c>UniqueKey</c> order, with the grid columns
    /// as values; a seeded deleted record appears only with <c>includeDeleted=true</c>, and a page past the end has
    /// no items but still reports the set's total.
    /// </summary>
    [Theory]
    [MemberData(nameof(FormsAndSets))]
    public async Task ListPagesWalkTheChosenSetInUniqueKeyOrder(string formName, bool includeDeleted)
    {
        await using var host = await StartHostAsync();
        var form = await LoadFormAsync(host.Client, formName);
        var keys = await ReadOrderedKeysAsync(form);
        var set = keys.Set(includeDeleted);
        var projected = await QueryExpectedAsync(form, "1 = 1", new DynamicParameters(), includeDeleted, form.GridColumns);
        Assert.Equal(set.Count, projected.Count);
        var toggle = includeDeleted ? "&includeDeleted=true" : string.Empty;

        var walked = new List<string>(set.Count);
        var pages = (set.Count + MaxPageSize - 1) / MaxPageSize;
        for (var page = 1; page <= pages; page++)
        {
            var list = await ListAsync(host.Client, form, Invariant($"page={page}&pageSize={MaxPageSize}{toggle}"));
            Assert.Equal(page, list.GetProperty("page").GetInt32());
            Assert.Equal(MaxPageSize, list.GetProperty("pageSize").GetInt32());
            Assert.Equal(set.Count, list.GetProperty("total").GetInt32());

            var items = Items(list);
            Assert.Equal(Math.Min(MaxPageSize, set.Count - walked.Count), items.Length);
            foreach (var item in items)
            {
                var expected = set[walked.Count];
                var id = RequiredString(item, "globalRecordId");
                Assert.Equal(expected.GlobalRecordId, id);
                Assert.Equal(expected.UniqueKey, item.GetProperty("uniqueKey").GetInt32());
                Assert.Equal(expected.RecStatus, item.GetProperty("recStatus").GetInt32());
                var expectedProjection = projected[walked.Count];
                Assert.Equal(expectedProjection.Id, id);
                AssertGridKeys(item, form);
                AssertGridValues(item, form, expectedProjection);
                walked.Add(id);
            }
        }

        Assert.Equal(set.Select(row => row.GlobalRecordId), walked);

        var seededDeleted = SeededRows.Deleted(formName);
        Assert.NotEmpty(seededDeleted);
        Assert.Equal(includeDeleted, walked.Contains(seededDeleted[0].GlobalRecordId, StringComparer.Ordinal));

        var pastEnd = ((set.Count + DefaultPageSize - 1) / DefaultPageSize) + 1;
        var beyond = await ListAsync(host.Client, form, Invariant($"page={pastEnd}&pageSize={DefaultPageSize}{toggle}"));
        Assert.Equal(0, beyond.GetProperty("items").GetArrayLength());
        Assert.Equal(set.Count, beyond.GetProperty("total").GetInt32());
        Assert.Equal(pastEnd, beyond.GetProperty("page").GetInt32());
        Assert.Equal(DefaultPageSize, beyond.GetProperty("pageSize").GetInt32());
    }

    /// <summary>A plain stored text value is an exact equality search.</summary>
    [Fact]
    public async Task ExactTextSearchMatchesStoredEquality()
    {
        await using var host = await StartHostAsync();
        var form = await LoadFormAsync(host.Client, CaseReport);
        var row = await FirstSeededPlainTextAsync(form, SeededRows.Active(CaseReport), includeDeleted: false, LastName);
        var value = (string)row.Values[0]!;

        var expected = await ExpectedIdsAsync(
            form, $"{form.Column(LastName)} = @v", Parameters(("v", value, DbType.String)), includeDeleted: false);
        Assert.NotEmpty(expected);
        output.WriteLine($"{form.Name}.{LastName} exact equality (=): {expected.Count} expected match(es)");

        var keys = await ReadOrderedKeysAsync(form);
        var response = await SearchAsync(host.Client, form, null, new SearchCriterion(LastName, value));

        AssertSearchMatches(response, expected, keys, includeDeleted: false, form);
    }

    /// <summary>
    /// A value holding <c>*</c> or <c>%</c> is a LIKE match: <c>*</c> stands for <c>%</c>, and no wildcard is added,
    /// so a prefix and a suffix pattern each match exactly what the same LIKE matches in SQL.
    /// </summary>
    [Theory]
    [InlineData("*")]
    [InlineData("%")]
    public async Task WildcardTextSearchIsALikeMatch(string wildcard)
    {
        await using var host = await StartHostAsync();
        var form = await LoadFormAsync(host.Client, CaseReport);
        var row = await FirstSeededPlainTextAsync(form, SeededRows.Active(CaseReport), includeDeleted: false, LastName);
        var name = (string)row.Values[0]!;
        Assert.True(name.Length >= 2, $"The chosen {LastName} needs two characters for a wildcard pattern");

        var (value, pattern) = wildcard == "*"
            ? (name[..2] + "*", name[..2] + "%")
            : ("%" + name[^2..], "%" + name[^2..]);

        var expected = await ExpectedIdsAsync(
            form, $"{form.Column(LastName)} LIKE @p", Parameters(("p", pattern, DbType.String)), includeDeleted: false);
        Assert.NotEmpty(expected);
        var wildcardKind = wildcard == "*" ? "prefix match with * wildcard" : "suffix match with % wildcard";
        output.WriteLine($"{form.Name}.{LastName} LIKE ({wildcardKind}): {expected.Count} expected match(es)");

        var keys = await ReadOrderedKeysAsync(form);
        var response = await SearchAsync(host.Client, form, null, new SearchCriterion(LastName, value));

        AssertSearchMatches(response, expected, keys, includeDeleted: false, form);
    }

    /// <summary>
    /// Null and the empty string both search a text field for no value: exactly the records whose column is NULL,
    /// a missing page row included.
    /// </summary>
    [Theory]
    [MemberData(nameof(EmptyTextValues))]
    public async Task EmptyTextValueMatchesNull(string? value)
    {
        await using var host = await StartHostAsync();
        var form = await LoadFormAsync(host.Client, CaseReport);

        string? field = null;
        IReadOnlyList<string> expected = [];
        foreach (var candidate in form.Fields.Where(candidate => candidate.FieldType == TextType))
        {
            var rows = await ExpectedIdsAsync(
                form, $"{form.Column(candidate.Name)} IS NULL", new DynamicParameters(), includeDeleted: false);
            if (rows.Count > 0)
            {
                field = candidate.Name;
                expected = rows;
                break;
            }
        }

        Assert.True(field is not null, $"No {CaseReport} text field is empty on an active record");
        output.WriteLine($"{form.Name}.{field} IS NULL: {expected.Count} expected match(es)");

        var keys = await ReadOrderedKeysAsync(form);
        var response = await SearchAsync(host.Client, form, null, new SearchCriterion(field, value));

        AssertSearchMatches(response, expected, keys, includeDeleted: false, form);
    }

    /// <summary>Multiline search compares characters 1 through 255, ignoring any text that follows.</summary>
    [Fact]
    public async Task MultilineSearchMatchesExactlyTheFirst255Characters()
    {
        await using var host = await StartHostAsync();
        var form = await LoadFormAsync(host.Client, FoodHistory);
        Assert.Equal("multiline", form.Field(PatientAddress).FieldType);

        var prefix = $"it-{Guid.NewGuid():N}".PadRight(253, 'x') + "\na";
        var first = await CreateRecordAsync(host.Client, form, PatientAddress, prefix + " first tail");
        var second = await CreateRecordAsync(host.Client, form, PatientAddress, prefix + " second tail");
        var different = await CreateRecordAsync(host.Client, form, PatientAddress, prefix[..^1] + "b first tail");
        var value = prefix + " search tail";

        var expected = await ExpectedIdsAsync(
            form,
            $"SUBSTRING({form.Column(PatientAddress)}, 1, 255) = SUBSTRING(@p, 1, 255)",
            Parameters(("p", value, DbType.String)),
            includeDeleted: false);
        Assert.NotEmpty(expected);
        Assert.Contains(first, expected);
        Assert.Contains(second, expected);
        Assert.DoesNotContain(different, expected);

        var keys = await ReadOrderedKeysAsync(form);
        var response = await SearchAsync(host.Client, form, null, new SearchCriterion(PatientAddress, value));
        AssertSearchMatches(response, expected, keys, includeDeleted: false, form);
    }

    /// <summary>Both empty criterion spellings match SQL NULL for multiline and date fields.</summary>
    [Theory]
    [InlineData(PatientAddress, "multiline", null)]
    [InlineData(PatientAddress, "multiline", "")]
    [InlineData(DateOfInterview, DateType, null)]
    [InlineData(DateOfInterview, DateType, "")]
    public async Task EmptyMultilineOrDateValueMatchesNull(string field, string fieldType, string? value)
    {
        await using var host = await StartHostAsync();
        var form = await LoadFormAsync(host.Client, FoodHistory);
        Assert.Equal(fieldType, form.Field(field).FieldType);
        var unset = await CreateRecordAsync(host.Client, form, LastName, $"it-{Guid.NewGuid():N}");

        var expected = await ExpectedIdsAsync(
            form, $"{form.Column(field)} IS NULL", new DynamicParameters(), includeDeleted: false);
        Assert.NotEmpty(expected);
        Assert.Contains(unset, expected);

        var keys = await ReadOrderedKeysAsync(form);
        var response = await SearchAsync(host.Client, form, null, new SearchCriterion(field, value));
        AssertSearchMatches(response, expected, keys, includeDeleted: false, form);
    }

    /// <summary>The checkbox token ignores case, but the bit comparison never treats NULL as false.</summary>
    [Theory]
    [InlineData("true", true)]
    [InlineData("TRUE", true)]
    [InlineData("False", false)]
    public async Task CheckboxSearchMatchesTheExactStoredBit(string value, bool operand)
    {
        await using var host = await StartHostAsync();
        var form = await LoadFormAsync(host.Client, FoodHistory);
        const string field = "White";
        Assert.Equal("checkbox", form.Field(field).FieldType);
        var unset = await CreateRecordAsync(host.Client, form, LastName, $"it-{Guid.NewGuid():N}");
        var column = form.Column(field);

        var nulls = await ExpectedIdsAsync(form, $"{column} IS NULL", new DynamicParameters(), includeDeleted: false);
        Assert.Contains(unset, nulls);
        var expected = await ExpectedIdsAsync(
            form, $"{column} = @p", Parameters(("p", operand, DbType.Boolean)), includeDeleted: false);
        Assert.NotEmpty(expected);
        Assert.DoesNotContain(unset, expected);

        var keys = await ReadOrderedKeysAsync(form);
        var response = await SearchAsync(host.Client, form, null, new SearchCriterion(field, value));
        AssertSearchMatches(response, expected, keys, includeDeleted: false, form);
    }

    /// <summary>List q binds a full 4,000-code-unit LIKE pattern and rejects one code unit more after escaping.</summary>
    [Fact]
    public async Task ListFilterAppliesTheFullEscapedPatternAtTheLimit()
    {
        await using var host = await StartHostAsync();
        var form = await LoadFormAsync(host.Client, CaseReport);
        const int maxPatternLength = 4_000;
        var marker = $@"it-{Guid.NewGuid():N}-%_[\";
        var prefix = marker + new string('x', maxPatternLength - ExpectedContainsPattern(marker).Length - 1);
        var q = prefix + "a";
        var tooLong = q + "b";
        var pattern = ExpectedContainsPattern(q);
        Assert.Equal(maxPatternLength, pattern.Length);
        Assert.Equal(maxPatternLength + 1, ExpectedContainsPattern(tooLong).Length);

        // Keep the distinguishing character at the far end of q; a prefix-only contains pattern matches both.
        var matchingValue = q + "z";
        var otherValue = prefix + "bz";
        AssertWritableTextGridColumn(form, LastName, matchingValue.Length);
        var matching = await CreateRecordAsync(host.Client, form, LastName, matchingValue);
        var other = await CreateRecordAsync(host.Client, form, LastName, otherValue);

        var predicate = $"{form.Column(LastName)} LIKE @p ESCAPE '\\'";
        var prefixMatches = await ExpectedIdsAsync(
            form, predicate, Parameters(("p", ExpectedContainsPattern(prefix), DbType.String)), includeDeleted: false);
        Assert.Contains(matching, prefixMatches);
        Assert.Contains(other, prefixMatches);
        var expected = await QueryExpectedAsync(
            form, predicate, Parameters(("p", pattern, DbType.String)), includeDeleted: false, [LastName]);
        var match = Assert.Single(expected);
        Assert.Equal(matching, match.Id);

        var list = await ListAsync(host.Client, form, "q=" + Uri.EscapeDataString(q));
        Assert.Equal(expected.Count, list.GetProperty("total").GetInt32());
        Assert.Equal(1, list.GetProperty("page").GetInt32());
        Assert.Equal(DefaultPageSize, list.GetProperty("pageSize").GetInt32());
        var item = Assert.Single(Items(list));
        Assert.Equal(match.Id, RequiredString(item, "globalRecordId"));
        AssertStoredValue(match.Values[0], item.GetProperty("values").GetProperty(LastName), "list q at the LIKE limit");

        using var rejected = await host.Client.GetAsync(form.Records("?q=" + Uri.EscapeDataString(tooLong)));
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal(ProblemMediaType, rejected.Content.Headers.ContentType?.MediaType);
        using var document = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync());
        var problem = document.RootElement;
        Assert.True(problem.GetProperty("type").ValueEquals("about:blank"));
        Assert.True(problem.GetProperty("title").ValueEquals("Bad Request"));
        Assert.Equal(400, problem.GetProperty("status").GetInt32());
        Assert.Equal(JsonValueKind.String, problem.GetProperty("detail").ValueKind);
        Assert.True(problem.GetProperty("code").ValueEquals("bad_request"), "Expected the bad_request problem code.");
        var errors = problem.GetProperty("errors");
        Assert.Equal(1, errors.GetPropertyCount());
        var message = Assert.Single(errors.GetProperty("q").EnumerateArray());
        Assert.True(message.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(message.GetString()));
    }

    private static string ExpectedContainsPattern(string value) => "%" + value
        .Replace(@"\", @"\\", StringComparison.Ordinal)
        .Replace("%", @"\%", StringComparison.Ordinal)
        .Replace("_", @"\_", StringComparison.Ordinal)
        .Replace("[", @"\[", StringComparison.Ordinal) + "%";

    /// <summary>
    /// Padded Find text matches the same seeded last names as the unpadded value; whitespace alone matches NULL.
    /// </summary>
    [Theory]
    [InlineData(" Example ", "Example")]
    [InlineData("   ", null)]
    public async Task PaddedLastNameSearchMatchesTheSameRowsAsItsUnpaddedValue(
        string paddedValue, string? unpaddedValue)
    {
        await using var host = await StartHostAsync();
        var form = await LoadFormAsync(host.Client, CaseReport);
        Assert.Equal(TextType, form.Field(LastName).FieldType);

        var column = form.Column(LastName);
        var predicate = unpaddedValue is null ? $"{column} IS NULL" : $"{column} = @v";
        var parameters = unpaddedValue is null
            ? new DynamicParameters()
            : Parameters(("v", unpaddedValue, DbType.String));
        var expected = await ExpectedIdsAsync(form, predicate, parameters, includeDeleted: false);
        Assert.NotEmpty(expected);
        var comparison = unpaddedValue is null ? "IS NULL" : "equality";
        output.WriteLine($"{form.Name}.{LastName} {comparison}: {expected.Count} expected match(es)");

        var keys = await ReadOrderedKeysAsync(form);
        foreach (var value in new[] { unpaddedValue, paddedValue })
        {
            var response = await SearchAsync(host.Client, form, null, new SearchCriterion(LastName, value));
            AssertSearchMatches(response, expected, keys, includeDeleted: false, form);
        }
    }

    /// <summary>
    /// Each operator prefix (none for <c>=</c>) on a number or date operand matches what the same comparison matches
    /// in SQL with the operand bound as <c>float</c> or <c>datetime2</c> at 00:00; NULL never matches. The operand is
    /// the median stored value, so every operator has matches.
    /// </summary>
    [Theory]
    [MemberData(nameof(ComparisonCases))]
    public async Task ComparisonOperatorsMatchTheSameComparisonInSql(string formName, string fieldName, string comparison)
    {
        await using var host = await StartHostAsync();
        var form = await LoadFormAsync(host.Client, formName);
        var field = form.Field(fieldName);

        string operand;
        object bound;
        DbType type;
        switch (field.FieldType)
        {
            case NumberType:
                var number = Median(await OrderedValuesAsync<double>(form, fieldName));
                operand = number.ToString("R", CultureInfo.InvariantCulture);
                bound = number;
                type = DbType.Double;
                break;

            case DateType:
                var date = Median(await OrderedValuesAsync<DateTime>(form, fieldName)).Date;
                operand = date.ToString(IsoDate, CultureInfo.InvariantCulture);
                bound = date;
                type = DbType.DateTime2;
                break;

            default:
                throw new XunitException($"{formName}.{fieldName} is a {field.FieldType} field, not a number or date");
        }

        var expected = await ExpectedIdsAsync(
            form, $"{form.Column(fieldName)} {comparison} @t", Parameters(("t", bound, type)), includeDeleted: false);
        Assert.True(expected.Count > 0, $"{formName}.{fieldName} {comparison} median operand matches no active record");
        output.WriteLine($"{formName}.{fieldName} {comparison} median operand: {expected.Count} expected match(es)");

        var keys = await ReadOrderedKeysAsync(form);
        var value = (comparison == "=" ? string.Empty : comparison) + operand;
        var response = await SearchAsync(host.Client, form, null, new SearchCriterion(fieldName, value));

        AssertSearchMatches(response, expected, keys, includeDeleted: false, form);
    }

    /// <summary>
    /// Criteria combine with AND: searching a seeded record's own <c>LastName</c> and <c>Age</c> returns the SQL
    /// intersection, including that record.
    /// </summary>
    [Fact]
    public async Task CriteriaCombineWithAndAndARecordIsFoundByItsOwnValues()
    {
        await using var host = await StartHostAsync();
        var form = await LoadFormAsync(host.Client, CaseReport);
        Assert.Equal(NumberType, form.Field(Age).FieldType);

        var row = await FirstSeededPlainTextAsync(
            form, SeededRows.Active(CaseReport), includeDeleted: false, LastName, Age);
        var lastName = (string)row.Values[0]!;
        var age = Assert.IsType<double>(row.Values[1]);

        var expected = await ExpectedIdsAsync(
            form,
            $"{form.Column(LastName)} = @l AND {form.Column(Age)} = @a",
            Parameters(("l", lastName, DbType.String), ("a", age, DbType.Double)),
            includeDeleted: false);
        Assert.Contains(row.Id, expected);

        var keys = await ReadOrderedKeysAsync(form);

        var both = await SearchAsync(
            host.Client,
            form,
            null,
            new SearchCriterion(LastName, lastName),
            new SearchCriterion(Age, age.ToString("R", CultureInfo.InvariantCulture)));
        AssertSearchMatches(both, expected, keys, includeDeleted: false, form);
        Assert.Contains(row.Id, Items(both).Select(item => RequiredString(item, "globalRecordId")));
    }

    /// <summary>
    /// An equality search on a seeded deleted record's own value leaves that record out without
    /// <c>includeDeleted</c> and returns it, with <c>recStatus</c> 0, with <c>includeDeleted: true</c>.
    /// </summary>
    [Fact]
    public async Task DeletedRecordsAreSearchedOnlyWithIncludeDeleted()
    {
        await using var host = await StartHostAsync();
        var form = await LoadFormAsync(host.Client, CaseReport);
        var row = await FirstSeededPlainTextAsync(form, SeededRows.Deleted(CaseReport), includeDeleted: true, LastName);
        var value = (string)row.Values[0]!;
        var predicate = $"{form.Column(LastName)} = @v";

        var active = await ExpectedIdsAsync(form, predicate, Parameters(("v", value, DbType.String)), includeDeleted: false);
        var all = await ExpectedIdsAsync(form, predicate, Parameters(("v", value, DbType.String)), includeDeleted: true);
        Assert.DoesNotContain(row.Id, active);
        var index = all.ToList().IndexOf(row.Id);
        Assert.True(index is >= 0 and < SearchCap, $"The deleted record is not among the first {SearchCap} matches");

        var keys = await ReadOrderedKeysAsync(form);
        var criterion = new SearchCriterion(LastName, value);

        var without = await SearchAsync(host.Client, form, null, criterion);
        AssertSearchMatches(without, active, keys, includeDeleted: false, form);
        Assert.DoesNotContain(row.Id, Items(without).Select(item => RequiredString(item, "globalRecordId")));

        var with = await SearchAsync(host.Client, form, true, criterion);
        AssertSearchMatches(with, all, keys, includeDeleted: true, form);
        var matching = Items(with)
            .Where(item => string.Equals(RequiredString(item, "globalRecordId"), row.Id, StringComparison.Ordinal))
            .ToArray();
        Assert.True(matching.Length == 1, $"{form.Name} search returned {matching.Length} items with deleted record id {row.Id}; expected one");
        Assert.Equal(0, matching[0].GetProperty("recStatus").GetInt32());
    }

    /// <summary>
    /// A date operand before 1753, outside <c>datetime</c>'s range, still compares: <c>&lt;1700-01-01</c> matches
    /// nothing and <c>&gt;1700-01-01</c> matches every active record with a date.
    /// </summary>
    [Fact]
    public async Task DateOperandsBefore1753CompareAgainstEveryStoredDate()
    {
        await using var host = await StartHostAsync();
        var form = await LoadFormAsync(host.Client, FoodHistory);
        Assert.Equal(DateType, form.Field(DateOfInterview).FieldType);
        var column = form.Column(DateOfInterview);
        var floor = new DateTime(1700, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);

        var before = await ExpectedIdsAsync(
            form, $"{column} < @d", Parameters(("d", floor, DbType.DateTime2)), includeDeleted: false);
        Assert.Empty(before);
        var dated = await ExpectedIdsAsync(form, $"{column} IS NOT NULL", new DynamicParameters(), includeDeleted: false);
        Assert.NotEmpty(dated);

        var keys = await ReadOrderedKeysAsync(form);

        var none = await SearchAsync(host.Client, form, null, new SearchCriterion(DateOfInterview, "<1700-01-01"));
        Assert.Equal(0, none.GetProperty("items").GetArrayLength());
        Assert.Equal(0, none.GetProperty("total").GetInt32());
        Assert.False(none.GetProperty("truncated").GetBoolean());

        var after = await SearchAsync(host.Client, form, null, new SearchCriterion(DateOfInterview, ">1700-01-01"));
        Assert.Equal(dated.Count, after.GetProperty("total").GetInt32());
        AssertSearchMatches(after, dated, keys, includeDeleted: false, form);
    }

    /// <summary>
    /// A criterion on <c>StoolCollectionDate</c>, on the second FoodHistory page, returns items whose values are
    /// exactly the grid columns, all on the first page, equal to that page's stored row; each position is the
    /// record's <c>ROW_NUMBER()</c> over the set <c>includeDeleted</c> chooses.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CriterionOnAnotherPageProjectsTheGridColumnsFromTheirOwnPage(bool includeDeleted)
    {
        await using var host = await StartHostAsync();
        var form = await LoadFormAsync(host.Client, FoodHistory);

        var criterionField = form.Field(StoolCollectionDate);
        Assert.Equal(DateType, criterionField.FieldType);
        var gridPage = Assert.Single(form.GridFields.Select(field => field.PageId).Distinct());
        Assert.NotEqual(gridPage, criterionField.PageId);

        var operand = Median(await OrderedValuesAsync<DateTime>(form, StoolCollectionDate)).Date;
        var expected = await QueryExpectedAsync(
            form,
            $"{form.Column(StoolCollectionDate)} <= @d",
            Parameters(("d", operand, DbType.DateTime2)),
            includeDeleted,
            form.GridColumns);
        Assert.NotEmpty(expected);

        var keys = await ReadOrderedKeysAsync(form);
        var value = "<=" + operand.ToString(IsoDate, CultureInfo.InvariantCulture);
        var response = await SearchAsync(host.Client, form, includeDeleted, new SearchCriterion(StoolCollectionDate, value));

        AssertSearchMatches(response, [.. expected.Select(row => row.Id)], keys, includeDeleted, form);

        var items = Items(response);
        for (var i = 0; i < items.Length; i++)
        {
            AssertGridValues(items[i], form, expected[i]);
        }
    }

    /// <summary>
    /// <c>LastName = *</c> matches every active record with a last name; with more than 200 of them the response
    /// holds exactly the first 200 in <c>UniqueKey</c> order, the full total and <c>truncated</c> true.
    /// </summary>
    [Fact]
    public async Task SearchReturnsTheFirst200MatchesInUniqueKeyOrderWithTheTotal()
    {
        await using var host = await StartHostAsync();
        var form = await LoadFormAsync(host.Client, CaseReport);

        var expected = await ExpectedIdsAsync(
            form, $"{form.Column(LastName)} IS NOT NULL", new DynamicParameters(), includeDeleted: false);
        Assert.True(
            expected.Count > SearchCap,
            $"{expected.Count} active {CaseReport} records have a {LastName}; the cap needs more than {SearchCap}");

        var keys = await ReadOrderedKeysAsync(form);
        var response = await SearchAsync(host.Client, form, null, new SearchCriterion(LastName, "*"));

        Assert.Equal(SearchCap, Items(response).Length);
        Assert.True(response.GetProperty("truncated").GetBoolean());
        AssertSearchMatches(response, expected, keys, includeDeleted: false, form);
    }

    private static Task<ApiHost> StartHostAsync() =>
        ApiHost.StartAsync(new ApiHostOptions { Connection = ApiHostConnection.TestDatabase });

    // Read the grid from SQL metadata and the physical catalog, independently of the served definition.
    private async Task<Form> LoadFormAsync(HttpClient client, string formName)
    {
        var forms = await GetJsonAsync(client, "/api/forms");
        var summary = Assert.Single(
            forms.EnumerateArray(),
            candidate => string.Equals(candidate.GetProperty("name").GetString(), formName, StringComparison.Ordinal));
        var viewId = fixture.ViewIds[formName];
        Assert.Equal(viewId, summary.GetProperty("viewId").GetInt32());

        var definition = await GetJsonAsync(client, Invariant($"/api/forms/{viewId}"));
        Assert.Equal(formName, RequiredString(definition, "name"));

        var catalog = await ReadCatalogAsync();
        var tables = catalog.Keys.ToArray();
        var baseTable = CatalogSpelling(tables, formName, "Table");

        return await fixture.Database.RunAsync("read the form metadata", async connection =>
        {
            using var metadata = await connection.QueryMultipleAsync(new CommandDefinition(
                """
                SELECT [PageId]
                FROM [dbo].[metaPages]
                WHERE [ViewId] = @viewId
                ORDER BY [Position], [PageId];

                SELECT f.[Name], f.[PageId], ft.[Name], f.[IsEncrypted]
                FROM [dbo].[metaPages] AS p
                JOIN [dbo].[metaFields] AS f ON f.[PageId] = p.[PageId] AND f.[ViewId] = p.[ViewId]
                JOIN [dbo].[metaFieldTypes] AS ft ON ft.[FieldTypeId] = f.[FieldTypeId]
                WHERE p.[ViewId] = @viewId
                ORDER BY p.[Position], p.[PageId], CASE WHEN f.[TabIndex] IS NULL THEN 1 ELSE 0 END, f.[TabIndex], f.[FieldId];

                SELECT t.[name], c.[name]
                FROM sys.tables AS t
                JOIN sys.columns AS c ON c.[object_id] = t.[object_id]
                JOIN sys.types AS ty ON ty.[user_type_id] = c.[user_type_id]
                WHERE t.[schema_id] = SCHEMA_ID(N'dbo') AND ty.[name] IN (N'char', N'nchar', N'varchar', N'nvarchar');
                """,
                new { viewId }));
            var pageIds = await metadata.ReadAsync<int>();
            var fieldRows = await metadata.ReadAsync<(string Name, int PageId, string TypeName, bool? IsEncrypted)>();
            var characterColumns = (await metadata.ReadAsync<(string Table, string Column)>()).ToHashSet();

            var pages = new List<PageTable>();
            foreach (var pageId in pageIds)
            {
                var table = FindCatalogName(tables, formName + pageId.ToString(CultureInfo.InvariantCulture));
                if (table is not null)
                {
                    pages.Add(new PageTable(pageId, table, Invariant($"p{pages.Count}"), catalog[table]));
                }
            }

            var pageTables = pages.ToDictionary(page => page.PageId);
            var pageFields = fieldRows.Select(row => (
                    row.Name, row.PageId, Type: row.TypeName.Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant(),
                    row.IsEncrypted))
                .Where(row => row.Type is not ("RECSTATUS" or "UNIQUEKEY" or "FOREIGNKEY" or "GLOBALRECORDID"))
                .ToArray();
            var sharedNames = pageFields.GroupBy(row => row.Name, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Skip(1).Any())
                .Select(group => group.Key)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            string[] systemNames = ["UniqueKey", "RecStatus", "GlobalRecordId", "FKEY"];
            var gridFields = new List<Form.GridField>();
            foreach (var row in pageFields)
            {
                if (string.IsNullOrWhiteSpace(row.Name) || sharedNames.Contains(row.Name) ||
                    systemNames.Contains(row.Name, StringComparer.OrdinalIgnoreCase) ||
                    !pageTables.TryGetValue(row.PageId, out var page))
                {
                    continue;
                }

                var column = FindCatalogName(page.Columns, row.Name);
                if (column is not null && row.IsEncrypted != true &&
                    IsGridDataType(row.Type, characterColumns.Contains((page.Table, column))))
                {
                    gridFields.Add(new Form.GridField(row.Name, page.PageId, QuoteName(page.Alias) + "." + QuoteName(column)));
                    if (gridFields.Count == 8)
                    {
                        break;
                    }
                }
            }

            Assert.NotEmpty(gridFields);
            Assert.Equal(
                gridFields.Select(field => field.Name),
                definition.GetProperty("gridColumns").EnumerateArray().Select(column => column.GetString()));

            var fields = new List<FieldInfo>();
            foreach (var page in definition.GetProperty("pages").EnumerateArray())
            {
                foreach (var field in page.GetProperty("fields").EnumerateArray())
                {
                    var validation = field.GetProperty("validation");
                    var maxLength = validation.GetProperty("maxLength");
                    fields.Add(new FieldInfo(
                        RequiredString(field, "name"),
                        RequiredString(field, "fieldType"),
                        field.GetProperty("pageId").GetInt32(),
                        validation.GetProperty("readOnly").GetBoolean(),
                        maxLength.ValueKind == JsonValueKind.Null ? null : maxLength.GetInt32(),
                        validation.GetProperty("pattern").GetString()));
                }
            }

            return new Form(formName, viewId, baseTable, pages, fields, gridFields);
        });

        static string? FindCatalogName(IReadOnlyList<string> names, string name)
        {
            if (names.Contains(name, StringComparer.Ordinal))
            {
                return name;
            }

            var matches = names.Where(candidate => string.Equals(candidate, name, StringComparison.OrdinalIgnoreCase))
                .Take(2).ToArray();
            return matches.Length == 1 ? matches[0] : null;
        }

        static bool IsGridDataType(string type, bool characterColumn) => type switch
        {
            "GRID" or "IMAGE" or "MIRROR" or "GUID" or "COMMANDBUTTON" or "RELATE" or "YES/NO" or "DATE/TIME" or "TIME"
                or "LABEL/TITLE" or "GROUP" => false,
            _ when type.Contains("GPS", StringComparison.Ordinal) || type.Contains("GEOCODE", StringComparison.Ordinal)
                => false,
            "TEXT" or "PHONENUMBER" or "MULTILINE" or "NUMBER" or "DATE" or "CHECKBOX" or "OPTION" or "LEGALVALUES" => true,
            _ => characterColumn,
        };
    }

    // Every dbo table with its columns. Names are compared in C#, never in SQL, so the database collation cannot
    // decide a match.
    private Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> ReadCatalogAsync() =>
        fixture.Database.RunAsync<IReadOnlyDictionary<string, IReadOnlyList<string>>>("read the catalog columns", async connection =>
        {
            var rows = await connection.QueryAsync<(string Table, string Column)>(new CommandDefinition(
                "SELECT t.[name], c.[name] FROM sys.tables AS t " +
                "JOIN sys.columns AS c ON c.[object_id] = t.[object_id] WHERE t.[schema_id] = SCHEMA_ID(N'dbo')"));

            return rows
                .GroupBy(row => row.Table, StringComparer.Ordinal)
                .ToDictionary(
                    group => group.Key,
                    group => (IReadOnlyList<string>)[.. group.Select(row => row.Column)],
                    StringComparer.Ordinal);
        });

    private static string CatalogSpelling(IReadOnlyList<string> catalog, string name, string kind)
    {
        var exact = catalog.FirstOrDefault(candidate => string.Equals(candidate, name, StringComparison.Ordinal));
        if (exact is not null)
        {
            return exact;
        }

        var matches = catalog
            .Where(candidate => string.Equals(candidate, name, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        Assert.True(matches.Length == 1, $"{kind} {name} has {matches.Length} catalog match(es) ignoring case");
        return matches[0];
    }

    // Every base row of the form in UniqueKey order: the all-records set, and its active subset.
    private Task<OrderedKeys> ReadOrderedKeysAsync(Form form) =>
        fixture.Database.RunAsync("read the ordered keys", async connection =>
        {
            var stored = await connection.QueryAsync<(int UniqueKey, string GlobalRecordId, int RecStatus)>(
                new CommandDefinition(
                    "SELECT [UniqueKey], [GlobalRecordId], CAST([RecStatus] AS int) " +
                    $"FROM {QualifiedTable(form.BaseTable)} ORDER BY [UniqueKey]"));
            var rows = stored.Select(row => new KeyRow(row.UniqueKey, row.GlobalRecordId, row.RecStatus)).ToArray();

            Assert.All(rows, row => Assert.True(
                row.RecStatus is 0 or 1, $"Record {row.GlobalRecordId} has RecStatus {row.RecStatus}"));
            return new OrderedKeys(rows, [.. rows.Where(row => row.RecStatus == 1)]);
        });

    // The 1-based ordinal of a record in a set ordered by UniqueKey.
    private static int Ordinal(IReadOnlyList<KeyRow> set, string globalRecordId)
    {
        for (var i = 0; i < set.Count; i++)
        {
            if (string.Equals(set[i].GlobalRecordId, globalRecordId, StringComparison.Ordinal))
            {
                return i + 1;
            }
        }

        throw new XunitException($"Record {globalRecordId} is not in the expected set");
    }

    // The records that satisfy the predicate over the base row LEFT JOINed to every page row, in UniqueKey order,
    // with the requested fields' stored values; the active set unless includeDeleted.
    private Task<IReadOnlyList<ExpectedRow>> QueryExpectedAsync(
        Form form,
        string predicate,
        DynamicParameters parameters,
        bool includeDeleted,
        IReadOnlyList<string>? fields = null)
    {
        fields ??= [];
        var columns = new StringBuilder("[b].[GlobalRecordId]");
        for (var i = 0; i < fields.Count; i++)
        {
            columns.Append(", ").Append(form.Column(fields[i])).Append(Invariant($" AS [c{i}]"));
        }

        var status = includeDeleted ? string.Empty : "[b].[RecStatus] = 1 AND ";
        var sql = $"SELECT {columns} FROM {form.From} WHERE {status}({predicate}) ORDER BY [b].[UniqueKey]";

        return fixture.Database.RunAsync<IReadOnlyList<ExpectedRow>>("read the expected records", async connection =>
        {
            await using var reader = await connection.ExecuteReaderAsync(new CommandDefinition(sql, parameters));

            var rows = new List<ExpectedRow>();
            while (await reader.ReadAsync())
            {
                var values = new object?[fields.Count];
                for (var i = 0; i < values.Length; i++)
                {
                    values[i] = await reader.IsDBNullAsync(i + 1) ? null : reader.GetValue(i + 1);
                }

                rows.Add(new ExpectedRow(reader.GetString(0), values));
            }

            return rows;
        });
    }

    private async Task<IReadOnlyList<string>> ExpectedIdsAsync(
        Form form, string predicate, DynamicParameters parameters, bool includeDeleted) =>
        [.. (await QueryExpectedAsync(form, predicate, parameters, includeDeleted)).Select(row => row.Id)];

    // The non-null values of one field over the active records, in ascending order.
    private Task<IReadOnlyList<T>> OrderedValuesAsync<T>(Form form, string field)
    {
        var column = form.Column(field);
        return fixture.Database.RunAsync<IReadOnlyList<T>>("read the ordered field values", async connection =>
        {
            var values = await connection.QueryAsync<T>(new CommandDefinition(
                $"SELECT {column} FROM {form.From} WHERE [b].[RecStatus] = 1 AND {column} IS NOT NULL ORDER BY {column}"));
            return [.. values];
        });
    }

    // The lower median, so the operand is always a stored value.
    private static T Median<T>(IReadOnlyList<T> sorted)
    {
        Assert.NotEmpty(sorted);
        return sorted[(sorted.Count - 1) / 2];
    }

    // The first seeded record of the given status, in UniqueKey order, whose fields are all non-null and whose first
    // field is plain text: an exact equality for the search parser and a literal for SQL LIKE.
    private async Task<ExpectedRow> FirstSeededPlainTextAsync(
        Form form, IReadOnlyList<SeededRow> seeded, bool includeDeleted, params string[] fields)
    {
        var ids = seeded.Select(row => row.GlobalRecordId).ToHashSet(StringComparer.Ordinal);
        var predicate = string.Join(" AND ", fields.Select(field => $"{form.Column(field)} IS NOT NULL"));
        var rows = await QueryExpectedAsync(form, predicate, new DynamicParameters(), includeDeleted, fields);

        var row = rows.FirstOrDefault(candidate =>
            ids.Contains(candidate.Id) && candidate.Values[0] is string text && IsPlainText(text));
        Assert.True(row is not null, $"No seeded {form.Name} record has a plain {fields[0]} with the other fields set");
        output.WriteLine($"Seeded {form.Name} record {row.Id} selected for fields: {string.Join(", ", fields)}");
        return row;
    }

    private static bool IsPlainText(string text) =>
        text.Length > 0 && text.Trim().Length == text.Length && text.IndexOfAny(PatternCharacters) < 0;

    // Text operands are bound as nvarchar(max), as the store binds search operands, so none is truncated.
    private static DynamicParameters Parameters(params (string Name, object Value, DbType Type)[] values)
    {
        var parameters = new DynamicParameters();
        foreach (var (name, value, type) in values)
        {
            parameters.Add(name, value, type, size: type == DbType.String ? -1 : null);
        }

        return parameters;
    }

    private static async Task<JsonElement> GetJsonAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        return await ReadJsonAsync(response, HttpStatusCode.OK, RequestLabel(HttpMethod.Get, path));
    }

    private static string RequestLabel(HttpMethod method, string path)
    {
        var queryStart = path.IndexOf('?');
        if (queryStart < 0)
        {
            return $"{method} {path}";
        }

        // Only parameter names belong in diagnostics, never the operands or other query values.
        var label = new StringBuilder().Append(method).Append(' ').Append(path.AsSpan(0, queryStart));
        var separator = '?';
        foreach (var parameter in new QueryStringEnumerable(path.AsMemory(queryStart)))
        {
            if (!parameter.EncodedName.IsEmpty)
            {
                label.Append(separator).Append(parameter.EncodedName.Span);
                separator = '&';
            }
        }

        return label.ToString();
    }

    private static async Task<JsonElement> ReadJsonAsync(
        HttpResponseMessage response, HttpStatusCode expected, string request)
    {
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (response.StatusCode != expected)
        {
            var code = string.Equals(mediaType, ProblemMediaType, StringComparison.OrdinalIgnoreCase)
                ? await ReadProblemCodeAsync(response.Content)
                : null;
            var problem = code is null ? string.Empty : $" (problem code: {code})";
            throw new XunitException($"{request}: expected {(int)expected}, got {(int)response.StatusCode}{problem}");
        }

        Assert.Equal(JsonMediaType, mediaType);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }

    private static Task<JsonElement> ListAsync(HttpClient client, Form form, string query) =>
        GetJsonAsync(client, form.Records("?" + query));

    // POSTs the criteria; includeDeleted is sent only when it is not null, so null exercises the absent member.
    private static async Task<JsonElement> SearchAsync(
        HttpClient client, Form form, bool? includeDeleted, params SearchCriterion[] criteria)
    {
        var body = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["criteria"] = criteria
                .Select(criterion => new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["field"] = criterion.Field,
                    ["value"] = criterion.Value,
                })
                .ToArray(),
        };
        if (includeDeleted is { } flag)
        {
            body["includeDeleted"] = flag;
        }

        var path = form.Records("/search");
        using var content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, JsonMediaType);
        using var response = await client.PostAsync(path, content);
        return await ReadJsonAsync(response, HttpStatusCode.OK, RequestLabel(HttpMethod.Post, path));
    }

    // Creates the q fixture through the API with one text value, and returns its id.
    private static async Task<string> CreateRecordAsync(HttpClient client, Form form, string field, string value)
    {
        var body = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["values"] = new Dictionary<string, string>(StringComparer.Ordinal) { [field] = value },
        };

        var path = form.Records(string.Empty);
        var request = RequestLabel(HttpMethod.Post, path);
        using var content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, JsonMediaType);
        using var response = await client.PostAsync(path, content);
        var record = await ReadJsonAsync(response, HttpStatusCode.Created, request);

        var stored = record.GetProperty("values").GetProperty(field);
        Assert.True(
            stored.ValueKind == JsonValueKind.String && string.Equals(value, stored.GetString(), StringComparison.Ordinal),
            $"{request}: {form.Name}.{field} in the response is not the marker sent (got JSON {stored.ValueKind})");
        return RequiredString(record, "globalRecordId");
    }

    private static async Task AssertListedAloneAsync(HttpClient client, Form form, string q, string id, string marker)
    {
        var list = await ListAsync(client, form, "q=" + Uri.EscapeDataString(q));
        Assert.Equal(1, list.GetProperty("total").GetInt32());

        var items = Items(list);
        Assert.True(items.Length == 1, $"{form.Name} q probe returned {items.Length} item(s); expected one");
        var item = items[0];
        Assert.Equal(id, RequiredString(item, "globalRecordId"));
        var listed = item.GetProperty("values").GetProperty(LastName);
        Assert.True(
            listed.ValueKind == JsonValueKind.String && string.Equals(marker, listed.GetString(), StringComparison.Ordinal),
            $"{form.Name} q probe: the listed {LastName} is not the test's marker (got JSON {listed.ValueKind})");
        AssertGridKeys(item, form);
    }

    private static async Task AssertRecordAtAsync(
        HttpClient client, Form form, OrderedKeys keys, bool includeDeleted, int position)
    {
        var record = await GetJsonAsync(
            client, form.Records(Invariant($"/at/{position}{IncludeDeletedQuery(includeDeleted)}")));
        var expected = keys.Set(includeDeleted)[position - 1];

        Assert.Equal(expected.GlobalRecordId, RequiredString(record, "globalRecordId"));
        Assert.Equal(expected.UniqueKey, record.GetProperty("uniqueKey").GetInt32());
        Assert.Equal(expected.RecStatus, record.GetProperty("recStatus").GetInt32());

        // A record's own position and count are over the set its status selects: the active records when it is
        // active, every record when it is deleted.
        var ownSet = expected.RecStatus == 1 ? keys.Active : keys.All;
        Assert.Equal(Ordinal(ownSet, expected.GlobalRecordId), record.GetProperty("position").GetInt32());
        Assert.Equal(ownSet.Count, record.GetProperty("count").GetInt32());
    }

    // Total and truncation, the first 200 expected ids in order, and per item its position over the set the search
    // chose (ROW_NUMBER before the criteria filter), its key, status and grid-column values.
    private static void AssertSearchMatches(
        JsonElement response, IReadOnlyList<string> expected, OrderedKeys keys, bool includeDeleted, Form form)
    {
        Assert.Equal(expected.Count, response.GetProperty("total").GetInt32());
        Assert.Equal(expected.Count > SearchCap, response.GetProperty("truncated").GetBoolean());

        var items = Items(response);
        Assert.Equal(expected.Take(SearchCap), items.Select(item => RequiredString(item, "globalRecordId")));

        var set = keys.Set(includeDeleted);
        foreach (var item in items)
        {
            var position = Ordinal(set, RequiredString(item, "globalRecordId"));
            var stored = set[position - 1];
            Assert.Equal(position, item.GetProperty("position").GetInt32());
            Assert.Equal(stored.UniqueKey, item.GetProperty("uniqueKey").GetInt32());
            Assert.Equal(stored.RecStatus, item.GetProperty("recStatus").GetInt32());
            AssertGridKeys(item, form);
        }
    }

    // List and search values are keyed by stored field name; JSON object member order is not significant.
    private static void AssertGridKeys(JsonElement item, Form form)
    {
        var values = item.GetProperty("values");
        var names = values.EnumerateObject().Select(member => member.Name).ToHashSet(StringComparer.Ordinal);
        Assert.True(names.Count == values.GetPropertyCount(), "Grid values contain duplicate member names.");
        Assert.True(names.SetEquals(form.GridColumns), "Grid values must contain exactly the grid column names in stored casing.");
    }

    private static void AssertGridValues(JsonElement item, Form form, ExpectedRow expected)
    {
        var values = item.GetProperty("values");
        for (var i = 0; i < form.GridColumns.Count; i++)
        {
            var name = form.GridColumns[i];
            AssertStoredValue(expected.Values[i], values.GetProperty(name), $"{form.Name} record {expected.Id}, field {name}");
        }
    }

    // The field is a writable, unpatterned text grid column that holds a value of the given length, so a saved
    // marker passes validation and reaches the records list.
    private static void AssertWritableTextGridColumn(Form form, string fieldName, int valueLength)
    {
        var field = form.Field(fieldName);
        Assert.Equal(TextType, field.FieldType);
        Assert.False(field.ReadOnly, $"{form.Name}.{fieldName} is read-only");
        Assert.Null(field.Pattern);
        Assert.True(
            field.MaxLength is null || field.MaxLength >= valueLength,
            $"{form.Name}.{fieldName} holds at most {field.MaxLength} characters; the marker has {valueLength}");
        Assert.Contains(fieldName, form.GridColumns);
    }

    // The test's own conversion of a stored column value to the JSON scalar the values shape requires.
    private static void AssertStoredValue(object? stored, JsonElement actual, string context)
    {
        var (matches, expectedKind) = stored switch
        {
            // The values shape has null for an empty value, so zero-length stored text reads as null.
            null or string { Length: 0 } => (actual.ValueKind == JsonValueKind.Null, "null"),
            string text => (actual.ValueKind == JsonValueKind.String &&
                string.Equals(text, actual.GetString(), StringComparison.Ordinal), "string"),
            double or float => (actual.ValueKind == JsonValueKind.Number && actual.TryGetDouble(out var number) &&
                Convert.ToDouble(stored, CultureInfo.InvariantCulture).Equals(number), "number"),
            short or int or byte => (actual.ValueKind == JsonValueKind.Number && actual.TryGetInt64(out var integer) &&
                Convert.ToInt64(stored, CultureInfo.InvariantCulture) == integer, "integer"),
            bool flag => (actual.ValueKind == (flag ? JsonValueKind.True : JsonValueKind.False), "boolean"),
            DateTime date => (actual.ValueKind == JsonValueKind.String &&
                string.Equals(date.ToString(IsoDate, CultureInfo.InvariantCulture), actual.GetString(), StringComparison.Ordinal),
                "date string"),
            _ => throw new XunitException($"{context}: no JSON conversion for a stored {stored.GetType().Name}"),
        };

        Assert.True(
            matches,
            $"{context}: the stored {stored?.GetType().Name ?? "NULL"} does not read as the expected JSON {expectedKind} (got JSON {actual.ValueKind})");
    }

    private static async Task<string?> ProblemCodeAsync(HttpResponseMessage response)
    {
        Assert.Equal(ProblemMediaType, response.Content.Headers.ContentType?.MediaType);
        return await ReadProblemCodeAsync(response.Content);
    }

    // A response's code is safe to report only if it is one of the API's fixed problem codes.
    private static async Task<string?> ReadProblemCodeAsync(HttpContent content)
    {
        try
        {
            using var document = JsonDocument.Parse(await content.ReadAsStringAsync());
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("code", out var member) && member.ValueKind == JsonValueKind.String &&
                member.GetString() is { } code && ProblemCodes.IsKnown(code)
                ? code
                : null;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // A body that cannot be decoded as JSON cannot supply a problem code.
            return null;
        }
    }

    private static JsonElement[] Items(JsonElement response) =>
        [.. response.GetProperty("items").EnumerateArray()];

    private static string RequiredString(JsonElement element, string member)
    {
        var value = element.GetProperty(member).GetString();
        Assert.NotNull(value);
        return value;
    }

    private static string IncludeDeletedQuery(bool includeDeleted) => includeDeleted ? "?includeDeleted=true" : string.Empty;

    // Names come from metadata or the catalog; brackets are doubled so any name quotes safely.
    private static string QuoteName(string name) => "[" + name.Replace("]", "]]", StringComparison.Ordinal) + "]";

    private static string QualifiedTable(string table) => "[dbo]." + QuoteName(table);

    private sealed record KeyRow(int UniqueKey, string GlobalRecordId, int RecStatus);

    private sealed record OrderedKeys(IReadOnlyList<KeyRow> All, IReadOnlyList<KeyRow> Active)
    {
        public IReadOnlyList<KeyRow> Set(bool includeDeleted) => includeDeleted ? All : Active;
    }

    private sealed record FieldInfo(
        string Name, string FieldType, int PageId, bool ReadOnly, int? MaxLength, string? Pattern);

    private sealed record PageTable(int PageId, string Table, string Alias, IReadOnlyList<string> Columns);

    private sealed record ExpectedRow(string Id, IReadOnlyList<object?> Values);

    // The definition of one form and the SQL text that reads its tables: the base table as [b], each page table as
    // [p<index>], LEFT JOINed on GlobalRecordId as the store joins them.
    private sealed class Form
    {
        public sealed record GridField(string Name, int PageId, string SqlColumn);

        public Form(
            string name,
            int viewId,
            string baseTable,
            IReadOnlyList<PageTable> pages,
            IReadOnlyList<FieldInfo> fields,
            IReadOnlyList<GridField> gridFields)
        {
            Name = name;
            ViewId = viewId;
            BaseTable = baseTable;
            Pages = pages;
            Fields = fields;
            GridFields = gridFields;
            GridColumns = [.. gridFields.Select(field => field.Name)];

            var from = new StringBuilder(QualifiedTable(baseTable)).Append(" AS [b]");
            foreach (var page in pages)
            {
                from.Append(" LEFT JOIN ").Append(QualifiedTable(page.Table)).Append(" AS ").Append(QuoteName(page.Alias))
                    .Append(" ON ").Append(QuoteName(page.Alias)).Append(".[GlobalRecordId] = [b].[GlobalRecordId]");
            }

            From = from.ToString();
        }

        public string Name { get; }

        public int ViewId { get; }

        public string BaseTable { get; }

        public IReadOnlyList<PageTable> Pages { get; }

        /// <summary>Every field of the definition, in page position, then tab, order.</summary>
        public IReadOnlyList<FieldInfo> Fields { get; }

        public IReadOnlyList<GridField> GridFields { get; }

        public IReadOnlyList<string> GridColumns { get; }

        public string From { get; }

        public string Records(string suffix) => Invariant($"/api/forms/{ViewId}/records{suffix}");

        public FieldInfo Field(string fieldName)
        {
            var field = Fields.FirstOrDefault(
                candidate => string.Equals(candidate.Name, fieldName, StringComparison.Ordinal));
            Assert.True(field is not null, $"{Name} defines no field {fieldName}");
            return field;
        }

        // The field's column on its page table, in catalog spelling, qualified by the page alias.
        public string Column(string fieldName)
        {
            var gridField = GridFields.FirstOrDefault(field => string.Equals(field.Name, fieldName, StringComparison.Ordinal));
            if (gridField is not null)
            {
                return gridField.SqlColumn;
            }

            var field = Field(fieldName);
            var page = Assert.Single(Pages, candidate => candidate.PageId == field.PageId);
            var column = CatalogSpelling(page.Columns, field.Name, $"Column of {page.Table}");
            return QuoteName(page.Alias) + "." + QuoteName(column);
        }
    }
}
