namespace EpiInfo.CheckCode.Parsing;

/// <summary>
/// The location of one accepted, explicitly declared event section of a <c>Field</c> block, including an empty or
/// comment-only section. The interpreter's <c>ListBlocks</c> maps these to its own block record, so this folder
/// never depends on the interpreter.
/// </summary>
/// <param name="Field">The block's field identifier as written, without the brackets of the bracketed form.</param>
/// <param name="Event">Exactly <c>"Before"</c>, <c>"After"</c> or <c>"Click"</c>.</param>
/// <param name="Line">The 1-based line of the section keyword (<see cref="EventSection.Line"/>).</param>
public sealed record BlockLocation(string Field, string Event, int Line)
{
    /// <summary>The block's field identifier as written, without brackets.</summary>
    /// <exception cref="ArgumentNullException">The value is null.</exception>
    public string Field { get; } = Field ?? throw new ArgumentNullException(nameof(Field));

    /// <summary>Exactly <c>"Before"</c>, <c>"After"</c> or <c>"Click"</c>.</summary>
    /// <exception cref="ArgumentNullException">The value is null.</exception>
    /// <exception cref="ArgumentException">The value is not one of the three section names.</exception>
    public string Event { get; } = ParsedProgram.IsSectionEvent(Event ?? throw new ArgumentNullException(nameof(Event)))
        ? Event
        : throw new ArgumentException("The event must be exactly Before, After or Click.", nameof(Event));

    /// <summary>The 1-based line of the section keyword.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is below 1.</exception>
    public int Line { get; } = Line >= 1
        ? Line
        : throw new ArgumentOutOfRangeException(nameof(Line), Line, "A source line is 1-based.");
}

/// <summary>
/// The result of parsing one check-code program: its field blocks, the index of their accepted sections, and every
/// finding the parse raised. The parser builds it; the interpreter and the evaluator only read it.
/// </summary>
/// <remarks>
/// <para>
/// <b>Duplicate field blocks.</b> Legacy registered each <c>Field</c> block's sections in dictionaries keyed by the
/// field name ignoring case, removing an earlier entry before adding a later one, so only the last block of a name
/// ever ran. This application instead runs the section of <em>every</em> <c>Field</c> block whose identifier equals
/// the field name ignoring case, in program order (<see cref="SectionsFor"/>), and the parser keeps every block in
/// <see cref="FieldBlocks"/>. The seeded programs name no field twice, so no seeded scenario differs.
/// </para>
/// <para>
/// Instances take read-only snapshots of their input lists at construction and expose them through get-only
/// properties. A caller cannot change the tree by modifying the input lists or replacing the collection properties.
/// The tree can therefore be cached by program text and read by concurrent runs. Record equality compares the lists
/// by reference, not element by element.
/// </para>
/// </remarks>
/// <param name="FieldBlocks">Every <c>Field</c> block that parsed, in program order.</param>
/// <param name="Blocks">
/// One entry per accepted, explicitly declared section of every block in <see cref="FieldBlocks"/>,
/// including empty and comment-only sections, in source order.
/// </param>
/// <param name="Diagnostics">
/// Every parse warning (statement, <c>IF</c>, section, field-block and program level, unsupported blocks included)
/// plus one <see cref="EpiInfo.Domain.Contracts.DiagnosticSeverity.Info"/> per <c>GEOCODE</c> statement of the
/// program, including in skipped constructs. Findings are ordered by line ascending with ties in the order they
/// were raised. This is exactly what <c>Analyze</c> returns for a program within the interpreter's limits.
/// </param>
public sealed record ParsedProgram(
    IReadOnlyList<FieldBlock> FieldBlocks,
    IReadOnlyList<BlockLocation> Blocks,
    IReadOnlyList<SourceDiagnostic> Diagnostics)
{
    private const string BeforeEvent = "Before";
    private const string AfterEvent = "After";
    private const string ClickEvent = "Click";

    /// <summary>The result for a null or blank program: no block, no section, no diagnostic.</summary>
    public static ParsedProgram Empty { get; } = new(
        Array.Empty<FieldBlock>(),
        Array.Empty<BlockLocation>(),
        Array.Empty<SourceDiagnostic>());

    /// <summary>Every <c>Field</c> block that parsed, in program order.</summary>
    /// <exception cref="ArgumentNullException">The value is null.</exception>
    public IReadOnlyList<FieldBlock> FieldBlocks { get; } =
        SyntaxCollection.Snapshot(FieldBlocks, nameof(FieldBlocks));

    /// <summary>The accepted sections of <see cref="FieldBlocks"/>, including empty sections, in program order.</summary>
    /// <exception cref="ArgumentNullException">The value is null.</exception>
    public IReadOnlyList<BlockLocation> Blocks { get; } = SyntaxCollection.Snapshot(Blocks, nameof(Blocks));

    /// <summary>Every parse finding of the program, ordered by line.</summary>
    /// <exception cref="ArgumentNullException">The value is null.</exception>
    public IReadOnlyList<SourceDiagnostic> Diagnostics { get; } =
        SyntaxCollection.Snapshot(Diagnostics, nameof(Diagnostics));

    /// <summary>
    /// Returns, in program order, the <paramref name="eventKeyword"/> section of every <c>Field</c> block whose
    /// identifier equals <paramref name="fieldName"/> ignoring case. Every matching block runs, unlike legacy, where
    /// a later block of the same name replaced an earlier one.
    /// </summary>
    /// <remarks>
    /// A block without that section is skipped. An empty section is returned too; it runs nothing. Nothing is
    /// cached: each enumeration walks <see cref="FieldBlocks"/> again. A null field name or an event keyword other
    /// than the three names yields nothing, and no input makes this method throw.
    /// </remarks>
    /// <param name="fieldName">The field the event is raised on, compared ordinally ignoring case.</param>
    /// <param name="eventKeyword"><c>Before</c>, <c>After</c> or <c>Click</c>, compared ordinally ignoring case.</param>
    public IEnumerable<EventSection> SectionsFor(string? fieldName, string? eventKeyword)
    {
        SectionKind kind = ToSectionKind(eventKeyword);
        if (fieldName is null || kind == SectionKind.None)
        {
            yield break;
        }

        foreach (FieldBlock block in FieldBlocks)
        {
            if (!string.Equals(block.Field, fieldName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            EventSection? section = kind switch
            {
                SectionKind.Before => block.Before,
                SectionKind.After => block.After,
                _ => block.Click,
            };

            if (section is not null)
            {
                yield return section;
            }
        }
    }

    /// <summary>True when <paramref name="eventName"/> is exactly one of the three section names.</summary>
    internal static bool IsSectionEvent(string eventName) =>
        eventName is BeforeEvent or AfterEvent or ClickEvent;

    /// <summary>
    /// The ordinal, case-insensitive counterpart of <see cref="IsSectionEvent"/>: true when
    /// <paramref name="eventKeyword"/> matches one of the three section names.
    /// </summary>
    internal static bool IsSectionKeyword(string? eventKeyword) => ToSectionKind(eventKeyword) != SectionKind.None;

    private static SectionKind ToSectionKind(string? eventKeyword)
    {
        if (string.Equals(eventKeyword, BeforeEvent, StringComparison.OrdinalIgnoreCase))
        {
            return SectionKind.Before;
        }

        if (string.Equals(eventKeyword, AfterEvent, StringComparison.OrdinalIgnoreCase))
        {
            return SectionKind.After;
        }

        return string.Equals(eventKeyword, ClickEvent, StringComparison.OrdinalIgnoreCase)
            ? SectionKind.Click
            : SectionKind.None;
    }

    private enum SectionKind
    {
        None,
        Before,
        After,
        Click,
    }
}
