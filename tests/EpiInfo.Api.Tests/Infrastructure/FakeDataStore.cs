using System.Collections.ObjectModel;
using System.Globalization;
using EpiInfo.Domain;
using EpiInfo.Domain.Contracts;
using EpiInfo.Domain.Exceptions;
using EpiInfo.Domain.Metadata;
using EpiInfo.Domain.Permissions;
using EpiInfo.Domain.Search;
using EpiInfo.Domain.Values;

namespace EpiInfo.Api.Tests.Infrastructure;

// The in-memory store behind every database-free API test. It honours the IDataStore rules the services rely
// on (unknown form, own-status positions, null for absent records, 409 and 204 semantics, the 200-item search
// cap) without SQL, so contract tests prove the API layer alone. Search applies the shared parser's typed
// predicates in memory. The list q filter matches substrings of the grid values' SQL text forms. Both use
// ordinal case-insensitive text matching, not database collation, which integration tests exercise against SQL Server.

/// <summary>One form the fake store holds: its definition, its check-code program and its seeded records.</summary>
/// <param name="Definition">
/// The form definition, with pages in position order. Each page's field sequence supplies the store's tab order:
/// a field with no metadata tab index sorts last and reports <c>0</c>.
/// <see cref="FormDefinition.GridColumns"/> must list exactly the first eight data fields in that order, using
/// their stored names. <c>GetFormAsync</c> returns the store's read-only snapshot with an empty
/// <see cref="FormDefinition.UnsupportedCheckCode"/>.
/// </param>
/// <param name="Program">
/// The raw check-code text. <c>GetCheckCodeAsync</c> returns it unchanged unless it is null, empty or
/// whitespace-only, in which case it returns null.
/// </param>
/// <param name="Records">The records the store starts with, in <c>UniqueKey</c> order (keys 1, 2, 3, ...).</param>
public sealed record FakeForm(FormDefinition Definition, string? Program, IReadOnlyList<FakeRecordSeed> Records)
{
    /// <summary>Returns a copy of this form with another check-code program.</summary>
    /// <param name="program">The raw program text to store.</param>
    /// <returns>The copy; the definition and the seeded records are shared.</returns>
    public FakeForm WithProgram(string? program) => this with { Program = program };
}

/// <summary>A record the fake store starts with.</summary>
/// <param name="RecStatus">1 for an active record, 0 for a soft-deleted one.</param>
/// <param name="Values">
/// Stored values keyed by data-field name (matched ignoring case), each null or the CLR type of the field's
/// column family: <see cref="string"/>, <see cref="double"/>, <see cref="bool"/>, <see cref="short"/> or
/// <see cref="DateTime"/>. An absent data field is stored as null.
/// </param>
/// <param name="GlobalRecordId">The record id, or null for a new lowercase hyphenated GUID.</param>
public sealed record FakeRecordSeed(int RecStatus, IReadOnlyDictionary<string, object?> Values, string? GlobalRecordId = null);

/// <summary>
/// The synthetic forms of the database-free tests. Every view id, page and field name is a constant here, so
/// tests never repeat a literal.
/// </summary>
/// <remarks>
/// None of these forms exists in <c>EpiRehearsal</c>: the seeded forms have no required field and no empty form,
/// so the required gate (with its exact message text) and the empty-form outcomes are proven over these.
/// </remarks>
public static class FakeForms
{
    /// <summary>The view id of <see cref="Empty"/>.</summary>
    public const int EmptyViewId = 901;

    /// <summary>The name of <see cref="Empty"/>.</summary>
    public const string EmptyFormName = "EmptyForm";

    /// <summary>The page id of the only page of <see cref="Empty"/>.</summary>
    public const int EmptyPageId = 9011;

    /// <summary>The name of the only page of <see cref="Empty"/>.</summary>
    public const string EmptyPageName = "Main";

    /// <summary>The only field of <see cref="Empty"/>: text, optional.</summary>
    public const string EmptyText = "EmptyText";

    /// <summary>The view id of <see cref="Required"/>.</summary>
    public const int RequiredViewId = 902;

    /// <summary>The name of <see cref="Required"/>.</summary>
    public const string RequiredFormName = "RequiredForm";

    /// <summary>The page id of the first page of <see cref="Required"/>.</summary>
    public const int RequiredPageOneId = 9021;

    /// <summary>The name of the first page (position 1) of <see cref="Required"/>.</summary>
    public const string RequiredPageOneName = "Page One";

    /// <summary>The page id of the second page of <see cref="Required"/>.</summary>
    public const int RequiredPageTwoId = 9022;

    /// <summary>The name of the second page (position 2) of <see cref="Required"/>.</summary>
    public const string RequiredPageTwoName = "Page Two";

    /// <summary>Page One, tab 1: text, required, prompt <see cref="FirstNamePrompt"/>.</summary>
    public const string FirstName = "FirstName";

    /// <summary>The prompt of <see cref="FirstName"/>.</summary>
    public const string FirstNamePrompt = "First name";

    /// <summary>Page One, tab 2: number, required, no prompt, so messages name the field itself.</summary>
    public const string Code = "Code";

    /// <summary>Page One, tab 3: text, read-only.</summary>
    public const string ReadOnlyNote = "ReadOnlyNote";

    /// <summary>Page One, tab 4: label.</summary>
    public const string Heading = "Heading";

    /// <summary>Page One, tab 5: group.</summary>
    public const string Section = "Section";

    /// <summary>Page One, tab 6: unsupported, of type <see cref="PictureType"/>.</summary>
    public const string Picture = "Picture";

    /// <summary>The <c>metaFieldTypes</c> name of <see cref="Picture"/>.</summary>
    public const string PictureType = "Image";

    /// <summary>Page Two, tab 1: date, required, prompt <see cref="VisitDatePrompt"/>.</summary>
    public const string VisitDate = "VisitDate";

    /// <summary>The prompt of <see cref="VisitDate"/>.</summary>
    public const string VisitDatePrompt = "Visit date";

    /// <summary>Page Two, tab 2: multiline, optional.</summary>
    public const string Notes = "Notes";

    /// <summary>The view id of <see cref="Typed"/>.</summary>
    public const int TypedViewId = 903;

    /// <summary>The name of <see cref="Typed"/>.</summary>
    public const string TypedFormName = "TypedForm";

    /// <summary>The page id of the only page of <see cref="Typed"/>.</summary>
    public const int TypedPageId = 9031;

    /// <summary>The name of the only page of <see cref="Typed"/>.</summary>
    public const string TypedPageName = "Fields";

    /// <summary>Text, at most <see cref="TextFieldMaxLength"/> characters.</summary>
    public const string TextField = "TextField";

    /// <summary>The maximum length of <see cref="TextField"/>.</summary>
    public const int TextFieldMaxLength = 20;

    /// <summary>Multiline text.</summary>
    public const string LongText = "LongText";

    /// <summary>
    /// Number from <see cref="AmountLower"/> to <see cref="AmountUpper"/>, pattern <see cref="AmountPattern"/>.
    /// </summary>
    public const string Amount = "Amount";

    /// <summary>The lower bound of <see cref="Amount"/>.</summary>
    public const double AmountLower = 0;

    /// <summary>The upper bound of <see cref="Amount"/>.</summary>
    public const double AmountUpper = 120;

    /// <summary>The digit pattern of <see cref="Amount"/>.</summary>
    public const string AmountPattern = "###";

    /// <summary>Date, no bounds.</summary>
    public const string Visit = "Visit";

    /// <summary>Checkbox.</summary>
    public const string Flag = "Flag";

    /// <summary>Option with the choices 0 (<see cref="ChoiceYes"/>) and 1 (<see cref="ChoiceNo"/>).</summary>
    public const string Choice = "Choice";

    /// <summary>The label of option 0 of <see cref="Choice"/>.</summary>
    public const string ChoiceYes = "Yes";

    /// <summary>The label of option 1 of <see cref="Choice"/>.</summary>
    public const string ChoiceNo = "No";

    /// <summary>Legal values <see cref="PickRed"/> and <see cref="PickBlue"/>.</summary>
    public const string Pick = "Pick";

    /// <summary>The first legal value of <see cref="Pick"/>.</summary>
    public const string PickRed = "Red";

    /// <summary>The second legal value of <see cref="Pick"/>.</summary>
    public const string PickBlue = "Blue";

    /// <summary>Label.</summary>
    public const string Caption = "Caption";

    /// <summary>Group.</summary>
    public const string Box = "Box";

    /// <summary>Unsupported, of type <see cref="GridType"/>.</summary>
    public const string Grid = "Grid";

    /// <summary>The <c>metaFieldTypes</c> name of <see cref="Grid"/>.</summary>
    public const string GridType = "Grid";

    /// <summary>The view id of <see cref="WithRecords"/>.</summary>
    public const int RecordsViewId = 904;

    /// <summary>The name of <see cref="WithRecords"/>.</summary>
    public const string RecordsFormName = "RecordsForm";

    /// <summary>The page id of the only page of <see cref="WithRecords"/>.</summary>
    public const int RecordsPageId = 9041;

    /// <summary>The name of the only page of <see cref="WithRecords"/>.</summary>
    public const string RecordsPageName = "Records";

    /// <summary>Text, tab 1 of <see cref="WithRecords"/>.</summary>
    public const string Name = "Name";

    /// <summary>Number, tab 2 of <see cref="WithRecords"/>.</summary>
    public const string Score = "Score";

    // The grid shows the first 8 data fields, as FormDefinitionBuilder fills GridColumns for a real form.
    internal const int GridColumnCount = 8;

    private static readonly FieldValidation NoRules = new(false, false, null, null, null, null);

    /// <summary>
    /// Form 901: one page with one optional text field and no record, for the empty-form outcomes
    /// (404 <c>position_out_of_range</c>, a count of 0, empty lists and searches).
    /// </summary>
    public static FakeForm Empty() => Build(
        EmptyViewId,
        EmptyFormName,
        program: null,
        records: [],
        new PageDef(EmptyPageId, EmptyPageName, 1,
        [
            Field(EmptyText, FieldType.Text, "Empty text", 1, EmptyPageId),
        ]));

    /// <summary>
    /// Form 902: required fields on two pages (one with a null prompt), a read-only field, a label, a group and
    /// an unsupported field, for the required gate in page position, then tab index, order.
    /// </summary>
    public static FakeForm Required() => Build(
        RequiredViewId,
        RequiredFormName,
        program: null,
        records: [],
        new PageDef(RequiredPageOneId, RequiredPageOneName, 1,
        [
            Field(FirstName, FieldType.Text, FirstNamePrompt, 1, RequiredPageOneId, Rules(required: true)),
            Field(Code, FieldType.Number, prompt: null, 2, RequiredPageOneId, Rules(required: true)),
            Field(ReadOnlyNote, FieldType.Text, "Read-only note", 3, RequiredPageOneId, Rules(readOnly: true)),
            Field(Heading, FieldType.Label, "Patient details", 4, RequiredPageOneId),
            Field(Section, FieldType.Group, "Identification", 5, RequiredPageOneId),
            Field(Picture, FieldType.Unsupported, "Picture", 6, RequiredPageOneId, unsupportedType: PictureType),
        ]),
        new PageDef(RequiredPageTwoId, RequiredPageTwoName, 2,
        [
            Field(VisitDate, FieldType.Date, VisitDatePrompt, 1, RequiredPageTwoId, Rules(required: true)),
            Field(Notes, FieldType.Multiline, "Notes", 2, RequiredPageTwoId),
        ]));

    /// <summary>
    /// Form 903: one field of every data type, plus a label, a group and an unsupported field, and no program,
    /// for type mismatches, dropped non-data values and <c>unsupported_field</c>.
    /// </summary>
    public static FakeForm Typed() => Build(
        TypedViewId,
        TypedFormName,
        program: null,
        records: [],
        new PageDef(TypedPageId, TypedPageName, 1,
        [
            Field(TextField, FieldType.Text, "Text field", 1, TypedPageId, Rules(maxLength: TextFieldMaxLength)),
            Field(LongText, FieldType.Multiline, "Long text", 2, TypedPageId),
            Field(Amount, FieldType.Number, "Amount", 3, TypedPageId,
                Rules(lower: AmountLower, upper: AmountUpper, pattern: AmountPattern)),
            Field(Visit, FieldType.Date, "Visit", 4, TypedPageId),
            Field(Flag, FieldType.Checkbox, "Flag", 5, TypedPageId),
            Field(Choice, FieldType.Option, "Choice", 6, TypedPageId,
                options: [new FieldOption(0, ChoiceYes), new FieldOption(1, ChoiceNo)]),
            Field(Pick, FieldType.LegalValues, "Pick", 7, TypedPageId,
                options: [new FieldOption(PickRed, PickRed), new FieldOption(PickBlue, PickBlue)]),
            Field(Caption, FieldType.Label, "Caption text", 8, TypedPageId),
            Field(Box, FieldType.Group, "Box heading", 9, TypedPageId),
            Field(Grid, FieldType.Unsupported, "Grid", 10, TypedPageId, unsupportedType: GridType),
        ]));

    /// <summary>
    /// Form 904: a text and a number field and four records in key order (UniqueKey 1 to 4): active, deleted,
    /// active, active. The records after the deleted one report active-set positions (2 and 3 of 3) that differ
    /// from their all-records ordinals (3 and 4 of 4), so the own-status position rule is observable.
    /// </summary>
    /// <remarks>
    /// The deleted record reports position 2 of 4: a record with <c>RecStatus</c> 0 is positioned over every
    /// record, deleted ones included, never over the deleted records alone.
    /// </remarks>
    public static FakeForm WithRecords() => Build(
        RecordsViewId,
        RecordsFormName,
        program: null,
        records:
        [
            Seed(1, "Alpha", 10d),
            Seed(0, "Bravo", 20.5),
            Seed(1, "Charlie", -3d),
            Seed(1, "Delta", null),
        ],
        new PageDef(RecordsPageId, RecordsPageName, 1,
        [
            Field(Name, FieldType.Text, "Name", 1, RecordsPageId),
            Field(Score, FieldType.Number, "Score", 2, RecordsPageId),
        ]));

    /// <summary>Returns the four forms: 901, 902, 903 and 904.</summary>
    public static IReadOnlyList<FakeForm> All() => [Empty(), Required(), Typed(), WithRecords()];

    private static FakeForm Build(
        int viewId,
        string name,
        string? program,
        IReadOnlyList<FakeRecordSeed> records,
        params PageDef[] pages)
    {
        var draft = new FormDefinition(viewId, name, Array.AsReadOnly(pages), [], []);
        var gridColumns = new FormIndex(draft).DataFields.Take(GridColumnCount).Select(field => field.Name).ToArray();
        return new FakeForm(draft with { GridColumns = Array.AsReadOnly(gridColumns) }, program, records);
    }

    private static FieldDef Field(
        string name,
        FieldType type,
        string? prompt,
        int tabIndex,
        int pageId,
        FieldValidation? validation = null,
        IReadOnlyList<FieldOption>? options = null,
        string? unsupportedType = null)
    {
        var unsupported = type == FieldType.Unsupported;
        if (unsupported != (unsupportedType is not null))
        {
            throw new ArgumentException(
                "An unsupported field needs its metaFieldTypes name, and a supported field has none.",
                nameof(unsupportedType));
        }

        return new FieldDef(name, type, prompt, tabIndex, pageId, unsupported, unsupportedType, validation ?? NoRules, options);
    }

    private static FieldValidation Rules(
        bool required = false,
        bool readOnly = false,
        int? maxLength = null,
        double? lower = null,
        double? upper = null,
        string? pattern = null) =>
        new(required, readOnly, maxLength, lower, upper, pattern);

    private static FakeRecordSeed Seed(int recStatus, string name, double? score) =>
        new(recStatus, new Dictionary<string, object?> { [Name] = name, [Score] = score });
}

/// <summary>One call the fake store received.</summary>
/// <param name="Method">The <see cref="IDataStore"/> member name, for example <c>CreateRecordAsync</c>.</param>
/// <param name="ViewId">The form id argument, or null for a member that takes none.</param>
/// <param name="GlobalRecordId">The record id argument, or null for a member that takes none.</param>
/// <param name="Values">A copy of the values a create or update received, keyed as supplied; null otherwise.</param>
/// <param name="Criteria">
/// A read-only copy of the search criteria in the order received, with field names and values as supplied;
/// null for a null criteria argument or any other member.
/// </param>
public sealed record FakeCall(
    string Method,
    int? ViewId,
    string? GlobalRecordId,
    IReadOnlyDictionary<string, object?>? Values,
    IReadOnlyList<SearchCriterion>? Criteria = null);

/// <summary>
/// An in-memory <see cref="IDataStore"/> over <see cref="FakeForm"/>s, with a call log and failure injection,
/// for the API's database-free tests.
/// </summary>
/// <remarks>
/// <para>
/// It follows the store contract's outcomes: an unknown <c>viewId</c> throws
/// <see cref="FormNotFoundException"/>; records are ordered by <c>UniqueKey</c>; a record's position and count
/// are over the active records when it is active and over every record when it is deleted; absent records give
/// null or false; an update of a deleted record throws <see cref="RecordDeletedException"/> and writes nothing;
/// deleting a deleted record writes nothing and returns true. Search rejects an empty criteria list after resolving
/// the form; otherwise it applies the shared parser's typed predicates in memory. The list's <c>q</c> filter matches
/// substrings of the grid values' SQL text forms. Both use ordinal case-insensitive text matching rather than
/// database collation, which integration tests exercise against SQL Server.
/// </para>
/// <para>
/// Every member logs a <see cref="FakeCall"/> first, then applies the failure selector, then honours the
/// cancellation token. Results and failures come back as completed tasks; the store does no I/O. One lock
/// guards all state, so hosts may call it from any number of request threads.
/// </para>
/// </remarks>
public sealed class FakeDataStore : IDataStore
{
    private const int SearchCap = 200;

    private static readonly HashSet<string> WriteMethods = new(StringComparer.Ordinal)
    {
        nameof(IDataStore.CreateRecordAsync),
        nameof(IDataStore.UpdateRecordAsync),
        nameof(IDataStore.SoftDeleteRecordAsync),
    };

    private readonly object gate = new();
    private readonly SortedDictionary<int, StoredForm> forms = new();
    private readonly List<FakeCall> calls = [];
    private Func<string, Exception?>? failure;
    private bool pingFails;

    /// <summary>Creates a store holding the four forms of <see cref="FakeForms.All"/>.</summary>
    public FakeDataStore()
        : this([.. FakeForms.All()])
    {
    }

    /// <summary>Creates a store holding <paramref name="forms"/>, each with its seeded records.</summary>
    /// <param name="forms">The forms; the store takes a read-only snapshot of each definition.</param>
    /// <exception cref="ArgumentNullException">
    /// The forms array, a form, a definition, its pages or grid columns, a page, its fields, a field, its name
    /// or validation, a grid column, the seeded records, a seed or its values is null.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// Two forms share a view id; a form's pages are not in position order; its grid columns do not exactly
    /// match the stored names of the first eight data fields in definition order; or a seed has a status other
    /// than 0 or 1, a key that names no data field, or an id already used in its form.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// A non-<c>null</c> seeded value does not have its field's exact column-family CLR type, or is a
    /// non-finite <see cref="double"/>.
    /// </exception>
    public FakeDataStore(params FakeForm[] forms)
    {
        ArgumentNullException.ThrowIfNull(forms);
        foreach (var form in forms)
        {
            ArgumentNullException.ThrowIfNull(form);
            var stored = new StoredForm(form);
            if (!this.forms.TryAdd(stored.Definition.ViewId, stored))
            {
                throw new ArgumentException("Two fake forms share one view id.", nameof(forms));
            }
        }

        KnownViewIds = Array.AsReadOnly(this.forms.Keys.ToArray());
    }

    /// <summary>The view ids of the forms this store holds, used to resolve forms without a store call.</summary>
    internal IReadOnlyList<int> KnownViewIds { get; }

    /// <summary>A snapshot of every call received so far, in arrival order.</summary>
    public IReadOnlyList<FakeCall> Calls
    {
        get
        {
            lock (gate)
            {
                return Array.AsReadOnly(calls.ToArray());
            }
        }
    }

    /// <summary>
    /// A snapshot of the calls to <c>CreateRecordAsync</c>, <c>UpdateRecordAsync</c> and
    /// <c>SoftDeleteRecordAsync</c>, whatever their outcome, so a test can assert that no write was attempted.
    /// </summary>
    public IReadOnlyList<FakeCall> WriteCalls
    {
        get
        {
            lock (gate)
            {
                return Array.AsReadOnly(calls.Where(call => WriteMethods.Contains(call.Method)).ToArray());
            }
        }
    }

    /// <summary>When true, <see cref="PingAsync"/> fails with <see cref="FakeFailures.Unavailable"/>.</summary>
    public bool PingFails
    {
        get
        {
            lock (gate)
            {
                return pingFails;
            }
        }

        set
        {
            lock (gate)
            {
                pingFails = value;
            }
        }
    }

    /// <summary>Forgets every logged call.</summary>
    public void ClearCalls()
    {
        lock (gate)
        {
            calls.Clear();
        }
    }

    /// <summary>
    /// Makes members fail: each member, after logging its call, passes its member name (for example
    /// <c>GetFormAsync</c>) to <paramref name="selector"/> and fails with the exception it returns, if any.
    /// </summary>
    /// <param name="selector">Returns the exception to fail with, or null to let the call proceed.</param>
    /// <exception cref="ArgumentNullException"><paramref name="selector"/> is null.</exception>
    public void FailWith(Func<string, Exception?> selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        lock (gate)
        {
            failure = selector;
        }
    }

    /// <summary>Removes the selector of <see cref="FailWith"/>.</summary>
    public void ClearFailure()
    {
        lock (gate)
        {
            failure = null;
        }
    }

    /// <summary>
    /// A snapshot of a form's records in <c>UniqueKey</c> order, as the store would return them, for assertions.
    /// It logs no call and ignores failure injection.
    /// </summary>
    /// <param name="viewId">The form id.</param>
    /// <returns>Every record, deleted ones included, with positions by the own-status rule.</returns>
    /// <exception cref="FormNotFoundException">The store holds no form <paramref name="viewId"/>.</exception>
    public IReadOnlyList<RecordDto> Records(int viewId)
    {
        lock (gate)
        {
            var form = FormOf(viewId);
            return Array.AsReadOnly(form.Records.Select(form.ToDto).ToArray());
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<FormSummary>> ListFormsAsync(CancellationToken ct) =>
        Run(nameof(ListFormsAsync), null, null, null, ct, () =>
        {
            lock (gate)
            {
                IReadOnlyList<FormSummary> summaries = Array.AsReadOnly(forms.Values
                    .OrderBy(form => form.Definition.ViewId)
                    .Select(form => new FormSummary(form.Definition.ViewId, form.Definition.Name, form.Definition.Pages.Count))
                    .ToArray());
                return summaries;
            }
        });

    /// <inheritdoc />
    public Task<FormDefinition> GetFormAsync(int viewId, CancellationToken ct) =>
        Run(nameof(GetFormAsync), viewId, null, null, ct, () =>
        {
            lock (gate)
            {
                return FormOf(viewId).Definition;
            }
        });

    /// <inheritdoc />
    public Task<string?> GetCheckCodeAsync(int viewId, CancellationToken ct) =>
        Run(nameof(GetCheckCodeAsync), viewId, null, null, ct, () =>
        {
            lock (gate)
            {
                var program = FormOf(viewId).Program;
                return string.IsNullOrWhiteSpace(program) ? null : program;
            }
        });

    /// <inheritdoc />
    public Task<int> CountRecordsAsync(int viewId, bool includeDeleted, CancellationToken ct) =>
        Run(nameof(CountRecordsAsync), viewId, null, null, ct, () =>
        {
            lock (gate)
            {
                return FormOf(viewId).SetOf(includeDeleted).Count;
            }
        });

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">
    /// The contains pattern for a nonblank <paramref name="q"/> would exceed
    /// <see cref="LikePatterns.MaxPatternLength"/> UTF-16 code units after escaping and adding the surrounding <c>%</c>.
    /// </exception>
    public Task<ListResponse> ListRecordsAsync(
        int viewId, string? q, bool includeDeleted, int page, int pageSize, CancellationToken ct) =>
        Run(nameof(ListRecordsAsync), viewId, null, null, ct, () =>
        {
            // The API has already checked both; SQL Server rejects a negative OFFSET or an empty FETCH as well.
            ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);
            ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);

            lock (gate)
            {
                var form = FormOf(viewId);
                if (LikePatterns.IsBlank(q))
                {
                    q = null;
                }
                else if (!LikePatterns.TryBuildContains(q, out _))
                {
                    throw new InvalidOperationException(
                        "The list filter exceeds the LIKE pattern limit and must be rejected before the store is called.");
                }

                var set = form.SetOf(includeDeleted);
                var listed = q is null ? set : set.Where(record => form.GridContains(record, q)).ToList();

                var skip = (long)(page - 1) * pageSize;
                var items = skip >= listed.Count
                    ? Array.Empty<RecordSummary>()
                    : listed.Skip((int)skip).Take(pageSize).Select(record => new RecordSummary(
                        record.GlobalRecordId, record.UniqueKey, record.RecStatus, form.GridValues(record))).ToArray();

                return new ListResponse(Array.AsReadOnly(items), listed.Count, page, pageSize);
            }
        });

    /// <inheritdoc />
    public Task<RecordDto?> GetRecordAtAsync(int viewId, int position, bool includeDeleted, CancellationToken ct) =>
        Run(nameof(GetRecordAtAsync), viewId, null, null, ct, () =>
        {
            lock (gate)
            {
                var form = FormOf(viewId);
                var set = form.SetOf(includeDeleted);
                return position < 1 || position > set.Count ? null : form.ToDto(set[position - 1]);
            }
        });

    /// <inheritdoc />
    public Task<RecordDto?> GetRecordAsync(int viewId, string globalRecordId, CancellationToken ct) =>
        Run(nameof(GetRecordAsync), viewId, globalRecordId, null, ct, () =>
        {
            lock (gate)
            {
                var form = FormOf(viewId);
                return form.Find(globalRecordId) is { } record ? form.ToDto(record) : null;
            }
        });

    /// <inheritdoc />
    public Task<RecordDto> CreateRecordAsync(int viewId, IReadOnlyDictionary<string, object?> values, CancellationToken ct) =>
        Run(nameof(CreateRecordAsync), viewId, null, Snapshot(values), ct, () =>
        {
            ArgumentNullException.ThrowIfNull(values);
            lock (gate)
            {
                var form = FormOf(viewId);
                var record = form.Add(1, form.Resolve(values), Guid.NewGuid().ToString());
                return form.ToDto(record);
            }
        });

    /// <inheritdoc />
    public Task<RecordDto?> UpdateRecordAsync(
        int viewId, string globalRecordId, IReadOnlyDictionary<string, object?> values, CancellationToken ct) =>
        Run(nameof(UpdateRecordAsync), viewId, globalRecordId, Snapshot(values), ct, () =>
        {
            ArgumentNullException.ThrowIfNull(values);
            lock (gate)
            {
                var form = FormOf(viewId);
                if (form.Find(globalRecordId) is not { } record)
                {
                    return null;
                }

                if (record.RecStatus == 0)
                {
                    throw new RecordDeletedException();
                }

                // Resolved and type-checked before the first assignment, so a failure writes nothing.
                foreach (var (storedName, value) in form.Resolve(values))
                {
                    record.Values[storedName] = value;
                }

                return form.ToDto(record);
            }
        });

    /// <inheritdoc />
    public Task<bool> SoftDeleteRecordAsync(int viewId, string globalRecordId, CancellationToken ct) =>
        Run(nameof(SoftDeleteRecordAsync), viewId, globalRecordId, null, ct, () =>
        {
            lock (gate)
            {
                var form = FormOf(viewId);
                if (form.Find(globalRecordId) is not { } record)
                {
                    return false;
                }

                if (record.RecStatus == 0)
                {
                    return true;
                }

                record.RecStatus = 0;
                return true;
            }
        });

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">
    /// The form exists, but <paramref name="criteria"/> is empty. The caller must validate criteria before searching.
    /// </exception>
    public Task<SearchResponse> SearchAsync(
        int viewId, IReadOnlyList<SearchCriterion> criteria, bool includeDeleted, CancellationToken ct) =>
        Run(nameof(SearchAsync), viewId, null, null, ct, () =>
        {
            ArgumentNullException.ThrowIfNull(criteria);
            lock (gate)
            {
                var form = FormOf(viewId);
                var predicates = form.ParseCriteria(criteria);
                var matches = form.SetOf(includeDeleted)
                    .Select((record, index) => (Record: record, Position: index + 1))
                    .Where(candidate => StoredForm.Matches(candidate.Record, predicates))
                    .ToList();

                var items = matches.Take(SearchCap).Select(match => new SearchResult(
                    match.Record.GlobalRecordId,
                    match.Record.UniqueKey,
                    match.Record.RecStatus,
                    match.Position,
                    form.GridValues(match.Record))).ToArray();

                return new SearchResponse(Array.AsReadOnly(items), matches.Count, matches.Count > SearchCap);
            }
        }, criteria: criteria is null ? null : Array.AsReadOnly(criteria.ToArray()));

    /// <inheritdoc />
    public Task PingAsync(CancellationToken ct) =>
        Run(nameof(PingAsync), null, null, null, ct, () =>
        {
            if (PingFails)
            {
                throw FakeFailures.Unavailable();
            }

            return true;
        });

    // Logs the call, applies the failure selector, honours cancellation and runs the body, returning every
    // outcome as a completed task, as an asynchronous store would, so no exception escapes synchronously.
    private Task<T> Run<T>(
        string method,
        int? viewId,
        string? globalRecordId,
        IReadOnlyDictionary<string, object?>? values,
        CancellationToken ct,
        Func<T> body,
        IReadOnlyList<SearchCriterion>? criteria = null)
    {
        Func<string, Exception?>? selector;
        lock (gate)
        {
            calls.Add(new FakeCall(method, viewId, globalRecordId, values, criteria));
            selector = failure;
        }

        try
        {
            if (selector?.Invoke(method) is { } injected)
            {
                return Task.FromException<T>(injected);
            }

            ct.ThrowIfCancellationRequested();
            return Task.FromResult(body());
        }
        catch (OperationCanceledException canceled) when (canceled.CancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<T>(canceled.CancellationToken);
        }
        catch (Exception exception)
        {
            return Task.FromException<T>(exception);
        }
    }

    // Callers hold the lock.
    private StoredForm FormOf(int viewId) =>
        forms.TryGetValue(viewId, out var form) ? form : throw new FormNotFoundException(viewId);

    private static IReadOnlyDictionary<string, object?>? Snapshot(IReadOnlyDictionary<string, object?>? values)
    {
        if (values is null)
        {
            return null;
        }

        var copy = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in values)
        {
            copy[key] = value;
        }

        return new ReadOnlyDictionary<string, object?>(copy);
    }

    // The SQL text forms used by list q: strings as stored, floats in the default SQL Server format,
    // booleans as true/false, option indexes as integers and dates as the YYYY-MM-DD scalar they already are.
    private static string? TextForm(object? scalar) => scalar switch
    {
        null => null,
        string text => text,
        double number => SqlFloatText(number),
        bool flag => flag ? "true" : "false",
        int index => index.ToString(CultureInfo.InvariantCulture),
        _ => throw new InvalidOperationException($"A scalar of CLR type {scalar.GetType().Name} has no text form."),
    };

    // Reproduces SQL Server's default float-to-nvarchar text for finite values. Round the 17-digit decimal
    // half-up to six significant digits, not the exact binary value or its shortest round-trip text.
    private static string SqlFloatText(double number)
    {
        var sign = double.IsNegative(number) ? "-" : string.Empty;
        if (number == 0)
        {
            return sign + "0";
        }

        var culture = CultureInfo.InvariantCulture;
        var scientific = Math.Abs(number).ToString("E16", culture).AsSpan();
        var exponent = int.Parse(scientific[(scientific.IndexOf('E') + 1)..], culture);
        var significand = (scientific[0] - '0') * 100_000 + int.Parse(scientific.Slice(2, 5), culture);
        if (scientific[7] >= '5')
        {
            significand++;
        }

        if (significand == 1_000_000)
        {
            significand /= 10;
            exponent++;
        }

        var digits = significand.ToString(culture).TrimEnd('0');
        if (exponent is < -4 or >= 6)
        {
            var mantissa = digits.Length == 1 ? digits : digits.Insert(1, ".");
            return sign + mantissa + "e" + (exponent < 0 ? "-" : "+") + Math.Abs(exponent).ToString("D3", culture);
        }

        var decimalPoint = exponent + 1;
        return sign + (decimalPoint switch
        {
            <= 0 => "0." + new string('0', -decimalPoint) + digits,
            _ when decimalPoint >= digits.Length => digits.PadRight(decimalPoint, '0'),
            _ => digits.Insert(decimalPoint, "."),
        });
    }

    private sealed class StoredRecord(string globalRecordId, int uniqueKey, int recStatus, Dictionary<string, object?> values)
    {
        public string GlobalRecordId { get; } = globalRecordId;

        public int UniqueKey { get; } = uniqueKey;

        public int RecStatus { get; set; } = recStatus;

        // Keyed by stored field name; an absent data field reads as null.
        public Dictionary<string, object?> Values { get; } = values;
    }

    // One form's definition, program and records. Instances are touched only under the store's lock.
    private sealed class StoredForm
    {
        private readonly FormIndex index;
        private readonly IReadOnlyList<FieldDef> gridFields;
        private int nextUniqueKey = 1;

        public StoredForm(FakeForm form)
        {
            ArgumentNullException.ThrowIfNull(form.Definition);
            ArgumentNullException.ThrowIfNull(form.Records);

            var definition = form.Definition;
            ArgumentNullException.ThrowIfNull(definition.Pages);
            ArgumentNullException.ThrowIfNull(definition.GridColumns);

            // Own the collections so the returned definition and the indexes cannot drift apart.
            var pages = definition.Pages.ToArray();
            for (var i = 0; i < pages.Length; i++)
            {
                var page = pages[i];
                ArgumentNullException.ThrowIfNull(page);
                ArgumentNullException.ThrowIfNull(page.Fields);
                if (i > 0 && page.Position < pages[i - 1].Position)
                {
                    throw new ArgumentException("The pages of a fake form must be in position order.", nameof(form));
                }

                var fields = page.Fields.ToArray();
                for (var j = 0; j < fields.Length; j++)
                {
                    var field = fields[j];
                    ArgumentNullException.ThrowIfNull(field);
                    ArgumentNullException.ThrowIfNull(field.Name);
                    ArgumentNullException.ThrowIfNull(field.Validation);

                    fields[j] = field with
                    {
                        Options = field.Options is { } options ? Array.AsReadOnly(options.ToArray()) : null,
                    };
                }

                pages[i] = page with { Fields = Array.AsReadOnly(fields) };
            }

            var columns = definition.GridColumns.ToArray();
            foreach (var column in columns)
            {
                ArgumentNullException.ThrowIfNull(column);
            }

            // The store returns no check-code diagnostics; the API fills them from the interpreter.
            Definition = definition with
            {
                Pages = Array.AsReadOnly(pages),
                GridColumns = Array.AsReadOnly(columns),
                UnsupportedCheckCode = [],
            };
            Program = form.Program;
            index = new FormIndex(Definition);
            gridFields = Array.AsReadOnly(index.DataFields.Take(FakeForms.GridColumnCount).ToArray());
            if (!Definition.GridColumns.SequenceEqual(gridFields.Select(field => field.Name), StringComparer.Ordinal))
            {
                throw new ArgumentException(
                    $"The grid columns of a fake form must match its first {FakeForms.GridColumnCount} data fields exactly, " +
                    "in page position, then tab index, order.",
                    nameof(form));
            }

            foreach (var seed in form.Records)
            {
                ArgumentNullException.ThrowIfNull(seed);
                ArgumentNullException.ThrowIfNull(seed.Values);
                if (seed.RecStatus is not (0 or 1))
                {
                    throw new ArgumentException("A seeded record's status must be 0 or 1.", nameof(form));
                }

                var id = seed.GlobalRecordId ?? Guid.NewGuid().ToString();
                if (Find(id) is not null)
                {
                    throw new ArgumentException("Two seeded records of a fake form share one id.", nameof(form));
                }

                Add(seed.RecStatus, Resolve(seed.Values), id);
            }
        }

        public FormDefinition Definition { get; }

        public string? Program { get; }

        // In UniqueKey order, because keys are assigned increasingly as records are added.
        public List<StoredRecord> Records { get; } = [];

        public IReadOnlyList<StoredRecord> SetOf(bool includeDeleted) =>
            includeDeleted ? Records : Records.Where(record => record.RecStatus == 1).ToList();

        /// <summary>Finds a record using the seeded database's ID equality, or returns null for no match.</summary>
        /// <remarks>
        /// SQL Server's space-padded <c>nvarchar</c> equality ignores trailing U+0020 spaces on both operands.
        /// The fake assumes the seeded case-insensitive collation and compares IDs ordinally ignoring case;
        /// accent and culture rules are left to SQL integration tests. A null ID never matches.
        /// </remarks>
        public StoredRecord? Find(string? globalRecordId) =>
            globalRecordId is null ? null : Records.Find(record => TextEquals(record.GlobalRecordId, globalRecordId));

        public StoredRecord Add(int recStatus, IReadOnlyDictionary<string, object?> values, string globalRecordId)
        {
            var record = new StoredRecord(
                globalRecordId, nextUniqueKey++, recStatus, new Dictionary<string, object?>(values, StringComparer.Ordinal));
            Records.Add(record);
            return record;
        }

        // Resolves every key to its stored data-field name and checks all values before any write. The domain
        // has already validated the fields; this seam accepts null or the exact column-family CLR type, and
        // rejects non-finite doubles because SQL Server float cannot store them.
        public IReadOnlyDictionary<string, object?> Resolve(IReadOnlyDictionary<string, object?> values)
        {
            var resolved = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var (key, value) in values)
            {
                if (index.Resolve(key) is not { Class: FieldClass.Data, Field: { } field })
                {
                    throw new ArgumentException(
                        "The store received a value for a name that is not a data field of the form.", nameof(values));
                }

                if (value is not null)
                {
                    var expected = ColumnFamilies.ForFieldType(field.FieldType) switch
                    {
                        ColumnFamily.Text or ColumnFamily.LongText => typeof(string),
                        ColumnFamily.Number => typeof(double),
                        ColumnFamily.Int16 => typeof(short),
                        ColumnFamily.Boolean => typeof(bool),
                        ColumnFamily.Date => typeof(DateTime),
                        _ => throw new InvalidOperationException($"A {field.FieldType} data field has no column family."),
                    };

                    if (value.GetType() != expected)
                    {
                        throw new InvalidOperationException(
                            $"A value of CLR type {value.GetType().Name} cannot be written to a {field.FieldType} field.");
                    }

                    if (value is double number && !double.IsFinite(number))
                    {
                        throw new InvalidOperationException(
                            $"A {field.FieldType} field cannot store a non-finite value of CLR type {nameof(Double)}.");
                    }
                }

                if (!resolved.TryAdd(field.Name, value))
                {
                    throw new ArgumentException("The store received two values for one field.", nameof(values));
                }
            }

            return resolved;
        }

        public RecordDto ToDto(StoredRecord record)
        {
            var set = SetOf(includeDeleted: record.RecStatus == 0);
            var position = set.Count(member => member.UniqueKey <= record.UniqueKey);

            var values = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var field in index.DataFields)
            {
                values[field.Name] = Scalar(field, record);
            }

            return new RecordDto(
                record.GlobalRecordId,
                record.UniqueKey,
                record.RecStatus,
                position,
                set.Count,
                new ReadOnlyDictionary<string, object?>(values));
        }

        public IReadOnlyDictionary<string, object?> GridValues(StoredRecord record)
        {
            var values = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var field in gridFields)
            {
                values[field.Name] = Scalar(field, record);
            }

            return new ReadOnlyDictionary<string, object?>(values);
        }

        public bool GridContains(StoredRecord record, string q) =>
            gridFields.Any(field => TextForm(Scalar(field, record)) is { } text
                && text.Contains(q, StringComparison.OrdinalIgnoreCase));

        // Parse every criterion before examining rows, as the real store does. Invalid criteria are caller defects.
        public (string Field, ParsedCriterion Predicate)[] ParseCriteria(IReadOnlyList<SearchCriterion> criteria)
        {
            if (criteria.Count == 0)
            {
                throw new InvalidOperationException("A search reached the store without criteria.");
            }

            var predicates = new (string, ParsedCriterion)[criteria.Count];
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < criteria.Count; i++)
            {
                var criterion = criteria[i];
                if (index.Resolve(criterion.Field) is not { Class: FieldClass.Data, Field: { } field })
                {
                    throw new ArgumentException("A search criterion names no data field of the form.", nameof(criteria));
                }

                if (!seen.Add(field.Name))
                {
                    throw new ArgumentException("The store received two search criteria for one field.", nameof(criteria));
                }

                predicates[i] = (field.Name, SearchCriterionParser.ParseValidated(field.FieldType, criterion.Value));
            }

            return predicates;
        }

        public static bool Matches(StoredRecord record, IReadOnlyList<(string Field, ParsedCriterion Predicate)> predicates) =>
            predicates.All(criterion => Matches(record.Values.GetValueOrDefault(criterion.Field), criterion.Predicate));

        private static bool Matches(object? value, ParsedCriterion predicate)
        {
            // IS NULL matches only a stored NULL, never a stored empty string.
            if (predicate.Operator == SearchOperator.IsNull)
            {
                return value is null;
            }

            // A comparison with SQL NULL is unknown, which is not a match even for <>.
            if (value is null)
            {
                return false;
            }

            return (value, predicate.Operand, predicate.Operator) switch
            {
                (string text, string operand, SearchOperator.Equal) => TextEquals(text, operand),
                (string text, string operand, SearchOperator.Prefix255Equal) => TextEquals(
                    text.AsSpan(0, Math.Min(text.Length, 255)), operand.AsSpan(0, Math.Min(operand.Length, 255))),
                (string text, string operand, SearchOperator.Like) => Like(text, operand),
                (double number, double operand, var op) => Compare(number.CompareTo(operand), op),
                (short option, short operand, var op) => Compare(option.CompareTo(operand), op),
                (DateTime date, DateTime operand, var op) => Compare(date.CompareTo(operand), op),
                (bool flag, bool operand, var op) => Compare(flag.CompareTo(operand), op),
                _ => throw new InvalidOperationException("A search predicate does not match the stored field type."),
            };
        }

        private static bool Compare(int order, SearchOperator op) => op switch
        {
            SearchOperator.Equal => order == 0,
            SearchOperator.NotEqual => order != 0,
            SearchOperator.Less => order < 0,
            SearchOperator.LessOrEqual => order <= 0,
            SearchOperator.Greater => order > 0,
            SearchOperator.GreaterOrEqual => order >= 0,
            _ => throw new InvalidOperationException("A search predicate has an invalid comparison operator."),
        };

        private static bool TextEquals(ReadOnlySpan<char> value, ReadOnlySpan<char> operand) =>
            value.TrimEnd(' ').Equals(operand.TrimEnd(' '), StringComparison.OrdinalIgnoreCase);

        // Equality and LIKE use case-insensitive ordinal comparisons, not SQL collation expansions (ß = ss,
        // Æ = ae), culture-specific range order or punctuation handling in ranges. Other differences include
        // equivalence of composed and decomposed accents and collation-specific supplementary-character matching.
        private static bool Like(string value, string pattern)
        {
            // reachable[j] says the pattern so far matches the first j code units. For a one-character token,
            // walk backwards to read the previous row in place. For %, walk forwards so it can consume any length.
            var reachable = new bool[value.Length + 1];
            reachable[0] = true;
            for (var i = 0; i < pattern.Length; i++)
            {
                var symbol = pattern[i];
                if (symbol == '%')
                {
                    for (var j = 1; j < reachable.Length; j++)
                    {
                        reachable[j] |= reachable[j - 1];
                    }

                    continue;
                }

                var token = pattern.AsSpan(i, 1);
                if (symbol == '[')
                {
                    var remaining = pattern.AsSpan(i + 1);
                    var end = remaining.IndexOf(']');
                    token = end < 0 ? remaining : remaining[..end];
                    i += 1 + token.Length;
                }

                for (var j = reachable.Length - 1; j > 0; j--)
                {
                    reachable[j] = reachable[j - 1] && (symbol == '_'
                        || (symbol == '['
                            ? InLikeClass(value.AsSpan(j - 1, 1), token)
                            : value.AsSpan(j - 1, 1).Equals(token, StringComparison.OrdinalIgnoreCase)));
                }

                reachable[0] = false;
            }

            return reachable[value.Length];
        }

        private static bool InLikeClass(ReadOnlySpan<char> value, ReadOnlySpan<char> members)
        {
            var negated = !members.IsEmpty && members[0] == '^';
            if (negated)
            {
                members = members[1..];
            }

            for (var i = 0; i < members.Length; i++)
            {
                if (i + 2 < members.Length && members[i + 1] == '-')
                {
                    if (value.CompareTo(members.Slice(i, 1), StringComparison.OrdinalIgnoreCase) >= 0
                        && value.CompareTo(members.Slice(i + 2, 1), StringComparison.OrdinalIgnoreCase) <= 0)
                    {
                        return !negated;
                    }

                    i += 2;
                }
                else if (value.Equals(members.Slice(i, 1), StringComparison.OrdinalIgnoreCase))
                {
                    return !negated;
                }
            }

            return negated;
        }

        private static object? Scalar(FieldDef field, StoredRecord record) =>
            FieldValueCodec.ToScalar(field.FieldType, record.Values.GetValueOrDefault(field.Name));
    }
}

/// <summary>The exceptions the fake store is made to fail with.</summary>
public static class FakeFailures
{
    /// <summary>The connection fragment <see cref="SqlLeak"/> embeds; no response or log may contain it.</summary>
    public const string LeakedServer = "Server=127.0.0.1,1";

    /// <summary>The statement text <see cref="SqlLeak"/> embeds before the sentinel value.</summary>
    public const string LeakedSqlPrefix = "SELECT [LastName] FROM [dbo].[CaseReport1] WHERE [LastName] = N'";

    /// <summary>The full statement text <see cref="SqlLeak"/> embeds for <paramref name="sentinel"/>.</summary>
    /// <param name="sentinel">The field value quoted by the statement.</param>
    /// <returns>The statement, which no response or log may contain.</returns>
    public static string LeakedSql(string sentinel) => LeakedSqlPrefix + sentinel + "'";

    /// <summary>
    /// An unexpected failure (500) whose message quotes SQL text holding a field value, a connection fragment and
    /// a marker, as a provider message can; the API must never log or return that message.
    /// </summary>
    /// <param name="marker">A run-time marker the message holds.</param>
    /// <param name="sentinel">A field-value sentinel the quoted statement holds.</param>
    /// <returns>An <see cref="InvalidOperationException"/>, not a store exception, so it maps to 500.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="marker"/> or <paramref name="sentinel"/> is null.</exception>
    public static Exception SqlLeak(string marker, string sentinel)
    {
        ArgumentNullException.ThrowIfNull(marker);
        ArgumentNullException.ThrowIfNull(sentinel);
        return new InvalidOperationException(
            $"Statement {LeakedSql(sentinel)} failed on {LeakedServer};Database=EpiRehearsal;Application Name={marker}.");
    }

    /// <summary>The store's unavailable failure (503 <c>database_unavailable</c>).</summary>
    /// <param name="outcomeUnknown">
    /// True for a commit that was not confirmed, which the API answers with <c>Save-Outcome: unknown</c>.
    /// </param>
    /// <returns>A <see cref="DataStoreUnavailableException"/> with no inner exception.</returns>
    public static Exception Unavailable(bool outcomeUnknown = false) =>
        new DataStoreUnavailableException(null, outcomeUnknown);

    /// <summary>The store's unknown-form failure (404 <c>form_not_found</c>).</summary>
    /// <param name="viewId">The form id that is not known.</param>
    /// <returns>A <see cref="FormNotFoundException"/> for <paramref name="viewId"/>.</returns>
    public static Exception FormNotFound(int viewId) => new FormNotFoundException(viewId);
}

/// <summary>
/// An <see cref="IFormPermissions"/> with configurable grants for known forms. Both grants default to true.
/// </summary>
public sealed class FakeFormPermissions : IFormPermissions
{
    private readonly object gate = new();
    private readonly List<int> calls = [];
    private readonly HashSet<int> knownViewIds;
    private bool canInsert = true;
    private bool canUpdate = true;

    /// <summary>
    /// Creates permissions that know only <paramref name="knownViewIds"/>; <see cref="GetAsync"/> logs any other id
    /// and then fails with <see cref="FormNotFoundException"/>, as the real reader does for an id not in
    /// <c>metaViews</c>.
    /// </summary>
    /// <param name="knownViewIds">The view ids of the forms the paired store holds.</param>
    /// <exception cref="ArgumentNullException"><paramref name="knownViewIds"/> is null.</exception>
    public FakeFormPermissions(IEnumerable<int> knownViewIds)
    {
        ArgumentNullException.ThrowIfNull(knownViewIds);
        this.knownViewIds = new HashSet<int>(knownViewIds);
    }

    /// <summary>Whether creating a record is allowed; true by default.</summary>
    public bool CanInsert
    {
        get
        {
            lock (gate)
            {
                return canInsert;
            }
        }

        set
        {
            lock (gate)
            {
                canInsert = value;
            }
        }
    }

    /// <summary>Whether updating and deleting a record are allowed; true by default.</summary>
    public bool CanUpdate
    {
        get
        {
            lock (gate)
            {
                return canUpdate;
            }
        }

        set
        {
            lock (gate)
            {
                canUpdate = value;
            }
        }
    }

    /// <summary>A snapshot of the view ids <see cref="GetAsync"/> was called with, in arrival order.</summary>
    public IReadOnlyList<int> Calls
    {
        get
        {
            lock (gate)
            {
                return Array.AsReadOnly(calls.ToArray());
            }
        }
    }

    /// <inheritdoc />
    public Task<FormPermissions> GetAsync(int viewId, CancellationToken ct)
    {
        FormPermissions snapshot;
        lock (gate)
        {
            calls.Add(viewId);
            snapshot = new FormPermissions(canInsert, canUpdate);
        }

        if (ct.IsCancellationRequested)
        {
            return Task.FromCanceled<FormPermissions>(ct);
        }

        return knownViewIds.Contains(viewId)
            ? Task.FromResult(snapshot)
            : Task.FromException<FormPermissions>(new FormNotFoundException(viewId));
    }
}
