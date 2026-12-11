using System.Collections;
using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.CompilerServices;
using EpiInfo.CheckCode.Evaluation;
using EpiInfo.CheckCode.Functions;
using EpiInfo.CheckCode.Parsing;
using EpiInfo.Domain.Contracts;
using Xunit;

namespace EpiInfo.CheckCode.Tests;

/// <summary>
/// Tests <see cref="CheckCodeInterpreter"/> statelessness with synthetic fixtures and no database. Behavioral tests
/// compare shared and fresh instances in both call orders and under concurrency, and check fixed outputs. Other tests
/// verify that syntax collections own read-only snapshots and use reflection to guard against shared mutable state in
/// the interpreter and its helpers.
/// </summary>
public sealed class StatelessnessTests
{
    private const string OptionsForm = "EntryOptions";
    private const string ScheduleForm = "ScheduleDetails";
    private const string Synthetic = "Synthetic";
    private const string FieldAfter = "FieldAfter";

    private static readonly string OptionsProgram = string.Join(
        "\n",
        "FIELD LayoutOption",
        "\tAFTER",
        "\t\t// Compact entries do not retain detail text.",
        "\t\tIF LayoutOption = \"expanded\" THEN",
        "\t\t\tENABLE DetailText",
        "\t\tELSE",
        "\t\t\tDISABLE DetailText",
        "\t\t\tCLEAR DetailText",
        "\t\tEND-IF",
        "\tEND-AFTER",
        "END-FIELD",
        string.Empty);

    private static readonly string ScheduleProgram = string.Join(
        "\n",
        "FIELD TermStart",
        "\tAFTER",
        "\t\t// Recalculate the term length when its start changes.",
        "\t\tASSIGN FULLYEARS = YEARS(TermStart, TermEnd)",
        "\tEND-AFTER",
        "END-FIELD",
        string.Empty,
        "FIELD LocateSite",
        "\tCLICK",
        "\t\tGEOCODE SiteLabel, Northing, Easting",
        "\tEND-CLICK",
        "END-FIELD",
        string.Empty,
        "FIELD MarkDate",
        "\tAFTER",
        "\t\t// Group scheduled dates by week.",
        "\t\tASSIGN MarkWeek = EPIWEEK(MarkDate)",
        "\tEND-AFTER",
        "END-FIELD",
        string.Empty);

    // A program whose only finding is the warning for the unsupported HIDE on line 3.
    private static readonly string HideProgram = string.Join(
        "\n",
        "Field A",
        "\tAfter",
        "\t\tHIDE B",
        "\t\tENABLE C",
        "\tEnd-After",
        "End-Field",
        string.Empty);

    private static readonly string FirstDayTwoProgram = AfterBlock("D", "ASSIGN W = EPIWEEK(D, 2)");

    private static readonly string DefaultFirstDayProgram = AfterBlock("D", "ASSIGN W = EPIWEEK(D)");

    /// <summary>Pairs of field events whose results differ; each pair is run in both orders.</summary>
    public static TheoryData<string, string> CasePairs => new()
    {
        { nameof(ExpandedLayout), nameof(CompactLayout) },
        { nameof(CompleteTerm), nameof(OpenTerm) },
        { nameof(MidyearMark), nameof(NewYearMark) },
        { nameof(MidyearMark), nameof(MissingMark) },
        { nameof(FirstDayTwo), nameof(DefaultFirstDay) },
    };

    /// <summary>
    /// The interpreter, its syntax and effect containers, and all static helpers (including <see cref="Years"/>
    /// and <see cref="EpiWeek"/>). Shared state on any of these could leak between calls.
    /// </summary>
    public static TheoryData<Type> InterpreterTypes
    {
        get
        {
            var types = new TheoryData<Type>
            {
                typeof(CheckCodeInterpreter),
                typeof(ParsedProgram),
                typeof(EffectSet),
            };

            // Coverage instrumentation injects its own tracker type into the assembly.
            foreach (Type type in typeof(CheckCodeInterpreter).Assembly.GetTypes())
            {
                if (type is { IsNested: false, IsAbstract: true, IsSealed: true }
                    && (type.Namespace == "EpiInfo.CheckCode"
                        || type.Namespace?.StartsWith("EpiInfo.CheckCode.", StringComparison.Ordinal) == true))
                {
                    types.Add(type);
                }
            }

            return types;
        }
    }

    // Each access builds a new case with its own values dictionary, so no test can observe another test's values.
    private static AfterEvent ExpandedLayout =>
        new(OptionsForm, OptionsProgram, "LayoutOption", OptionsValues("expanded", null));

    private static AfterEvent CompactLayout =>
        new(OptionsForm, OptionsProgram, "LayoutOption", OptionsValues("compact", "previous detail"));

    // The legacy YEARS formula puts the 1,665 elapsed days in year 5, then subtracts one.
    private static AfterEvent CompleteTerm =>
        new(ScheduleForm, ScheduleProgram, "TermStart",
            ScheduleValues(new DateTime(2017, 9, 23), new DateTime(2022, 4, 15), null));

    private static AfterEvent OpenTerm =>
        new(ScheduleForm, ScheduleProgram, "TermStart", ScheduleValues(new DateTime(2021, 6, 13), null, null));

    private static AfterEvent MidyearMark =>
        new(ScheduleForm, ScheduleProgram, "MarkDate", ScheduleValues(null, null, new DateTime(2024, 8, 21)));

    private static AfterEvent NewYearMark =>
        new(ScheduleForm, ScheduleProgram, "MarkDate", ScheduleValues(null, null, new DateTime(2022, 1, 1)));

    private static AfterEvent MissingMark =>
        new(ScheduleForm, ScheduleProgram, "MarkDate", ScheduleValues(null, null, null));

    // The Monday and default Sunday starts place the same date in different weeks.
    private static AfterEvent FirstDayTwo =>
        new(Synthetic, FirstDayTwoProgram, "D", WeekValues(new DateTime(2027, 1, 1)));

    private static AfterEvent DefaultFirstDay =>
        new(Synthetic, DefaultFirstDayProgram, "D", WeekValues(new DateTime(2027, 1, 1)));

    [Theory]
    [MemberData(nameof(CasePairs))]
    public void RunOnASharedInstanceInEitherOrderEqualsFreshInstances(string firstCase, string secondCase)
    {
        // State carried in an instance shows here. State in a static field is shared by the fresh instances too, so
        // TypeDeclaresNoMutableField and the expected values of the other cases guard against it.
        AfterEvent first = Case(firstCase);
        AfterEvent second = Case(secondCase);
        FieldEventResponse freshFirst = Fresh(first.RunOn);
        FieldEventResponse freshSecond = Fresh(second.RunOn);

        var forward = new CheckCodeInterpreter();
        FieldEventResponse forwardFirst = first.RunOn(forward);
        FieldEventResponse forwardSecond = second.RunOn(forward);

        var backward = new CheckCodeInterpreter();
        FieldEventResponse backwardSecond = second.RunOn(backward);
        FieldEventResponse backwardFirst = first.RunOn(backward);

        AssertSameResponse(freshFirst, forwardFirst);
        AssertSameResponse(freshFirst, backwardFirst);
        AssertSameResponse(freshSecond, forwardSecond);
        AssertSameResponse(freshSecond, backwardSecond);
    }

    [Fact]
    public void LayoutAfterFollowsOnlyTheLayoutValueOfItsOwnCall()
    {
        var shared = new CheckCodeInterpreter();

        FieldEventResponse compact = CompactLayout.RunOn(shared);
        FieldEventResponse expanded = ExpandedLayout.RunOn(shared);

        Assert.Equal(["DetailText"], expanded.Enabled);
        Assert.Empty(expanded.Disabled);
        Assert.Empty(expanded.Cleared);
        Assert.Empty(expanded.Assigned);
        Assert.Empty(expanded.Diagnostics);

        Assert.Empty(compact.Enabled);
        Assert.Equal(["DetailText"], compact.Disabled);
        Assert.Equal(["DetailText"], compact.Cleared);
        Assert.Empty(compact.Assigned);
        Assert.Empty(compact.Diagnostics);
    }

    [Theory]
    [InlineData(nameof(CompleteTerm), "FullYears", 4)]
    [InlineData(nameof(OpenTerm), "FullYears", null)]
    [InlineData(nameof(MidyearMark), "MarkWeek", 34)]
    [InlineData(nameof(NewYearMark), "MarkWeek", 52)]
    [InlineData(nameof(FirstDayTwo), "W", 53)]
    [InlineData(nameof(DefaultFirstDay), "W", 52)]
    public void AssignedValueComesFromTheArgumentsOfItsOwnCall(string caseName, string field, int? expected)
    {
        FieldEventResponse response = Fresh(Case(caseName).RunOn);

        // The response uses the stored casing, so ASSIGN FULLYEARS assigns FullYears.
        Assert.Equal([field], response.Assigned.Keys);
        object? assigned = response.Assigned[field];
        if (expected is null)
        {
            Assert.Null(assigned);
        }
        else
        {
            Assert.Equal(expected.Value, Assert.IsType<int>(assigned));
        }

        Assert.Empty(response.Enabled);
        Assert.Empty(response.Disabled);
        Assert.Empty(response.Cleared);
        Assert.Empty(response.Dialogs);
        Assert.Empty(response.Diagnostics);
    }

    [Fact]
    public void EpiWeekOfAMissingDateAfterADateIsAnErrorAndNeverThePreviousWeek()
    {
        var shared = new CheckCodeInterpreter();

        FieldEventResponse withDate = MidyearMark.RunOn(shared);
        FieldEventResponse withoutDate = MissingMark.RunOn(shared);

        Assert.Equal(34, Assert.IsType<int>(withDate.Assigned["MarkWeek"]));
        Assert.Empty(withDate.Diagnostics);

        // Legacy reused the previous call's date here and assigned the same week again.
        Assert.Empty(withoutDate.Assigned);
        Diagnostic error = Assert.Single(withoutDate.Diagnostics);
        Assert.Equal(DiagnosticSeverity.Error, error.Severity);
        Assert.Equal(ScheduleForm, error.Form);
        Assert.Equal(17, error.Line);
        Assert.Equal("EPIWEEK", error.Command);
        AssertSameResponse(Fresh(MissingMark.RunOn), withoutDate);
    }

    [Fact]
    public void RunNeverChangesTheValuesItIsGiven()
    {
        // Mutable dictionaries handed over as read-only views: a cast back to Dictionary would make a change visible.
        AfterEvent compact = CompactLayout;
        AfterEvent term = CompleteTerm;
        (string, object?)[] optionsBefore = Snapshot(compact.Values);
        (string, object?)[] scheduleBefore = Snapshot(term.Values);
        var interpreter = new CheckCodeInterpreter();

        FieldEventResponse cleared = compact.RunOn(interpreter);
        FieldEventResponse assigned = term.RunOn(interpreter);

        // Both programs did change their working values, so an unchanged input is not the result of a no-op run.
        Assert.Equal(["DetailText"], cleared.Cleared);
        Assert.Equal(4, Assert.IsType<int>(assigned.Assigned["FullYears"]));
        Assert.Empty(cleared.Diagnostics);
        Assert.Empty(assigned.Diagnostics);
        Assert.Equal(optionsBefore, Snapshot(compact.Values));
        Assert.Equal(scheduleBefore, Snapshot(term.Values));
    }

    [Fact]
    public void AnalyzeOfOneProgramNeverCarriesAnotherProgramsDiagnostics()
    {
        var shared = new CheckCodeInterpreter();

        IReadOnlyList<Diagnostic> firstHide = shared.Analyze(Synthetic, HideProgram);
        IReadOnlyList<Diagnostic> geocode = shared.Analyze(ScheduleForm, ScheduleProgram);
        IReadOnlyList<Diagnostic> secondHide = shared.Analyze(Synthetic, HideProgram);

        Diagnostic hide = Assert.Single(firstHide);
        Assert.Equal(DiagnosticSeverity.Warning, hide.Severity);
        Assert.Equal("HIDE", hide.Command, ignoreCase: true);
        Diagnostic info = Assert.Single(geocode);
        Assert.Equal(DiagnosticSeverity.Info, info.Severity);
        Assert.Equal(ScheduleForm, info.Form);
        Assert.Equal(10, info.Line);
        Assert.Equal("GEOCODE", info.Command);

        IReadOnlyList<Diagnostic> fresh = new CheckCodeInterpreter().Analyze(Synthetic, HideProgram);
        AssertSameDiagnostics(fresh, firstHide);
        AssertSameDiagnostics(fresh, secondHide);
    }

    [Fact]
    public void ListBlocksOfOneProgramIsUnaffectedByAnEarlierProgram()
    {
        var shared = new CheckCodeInterpreter();

        IReadOnlyList<CheckCodeBlock> scheduleBlocks = shared.ListBlocks(ScheduleProgram);
        IReadOnlyList<CheckCodeBlock> hideBlocks = shared.ListBlocks(HideProgram);

        // CheckCodeBlock holds only scalars, so record equality compares every member.
        Assert.Equal(
            [new CheckCodeBlock("TermStart", "After", 2), new CheckCodeBlock("LocateSite", "Click", 9),
                new CheckCodeBlock("MarkDate", "After", 15)],
            scheduleBlocks);
        Assert.Equal([new CheckCodeBlock("A", "After", 2)], hideBlocks);
        Assert.Equal(new CheckCodeInterpreter().ListBlocks(HideProgram), hideBlocks);
    }

    [Fact]
    public void RunAfterAnalysingAnotherProgramEqualsAFreshRun()
    {
        var shared = new CheckCodeInterpreter();

        IReadOnlyList<Diagnostic> scheduleDiagnostics = shared.Analyze(ScheduleForm, ScheduleProgram);
        _ = shared.ListBlocks(ScheduleProgram);
        FieldEventResponse layout = CompactLayout.RunOn(shared);

        _ = shared.Analyze(OptionsForm, OptionsProgram);
        _ = shared.Analyze(Synthetic, FirstDayTwoProgram);
        FieldEventResponse mark = MidyearMark.RunOn(shared);
        FieldEventResponse locate = shared.Run(ScheduleForm, ScheduleProgram, "FieldClick", "LocateSite",
            ScheduleValues(null, null, null));

        AssertSameResponse(Fresh(CompactLayout.RunOn), layout);
        AssertSameResponse(Fresh(MidyearMark.RunOn), mark);
        AssertSameResponse(FieldEventResponse.Empty with { Diagnostics = scheduleDiagnostics }, locate);
    }

    [Fact]
    public void ReusingSyntaxMatchesFreshParsingWithDifferentFormsAndValues()
    {
        var interpreter = new CheckCodeInterpreter();
        string program = new(ScheduleProgram.AsSpan());
        var cacheField = typeof(CheckCodeInterpreter).GetField("ParsedPrograms", BindingFlags.NonPublic | BindingFlags.Static);
        var cache = Assert.IsType<ConditionalWeakTable<string, ParsedProgram>>(cacheField?.GetValue(null));

        Assert.False(cache.TryGetValue(program, out _));
        var firstDiagnostics = interpreter.Analyze(ScheduleForm, program);
        Assert.True(cache.TryGetValue(program, out var firstTree));

        // Reuse that syntax across calls, but compare all outputs with an independent parse.
        string equalText = new(program.AsSpan());
        Assert.NotSame(program, equalText);
        Assert.False(cache.TryGetValue(equalText, out _));
        var freshTree = Parser.Parse(equalText);
        AssertSameDiagnostics(freshTree.Diagnostics.Select(item => item.ToDiagnostic(ScheduleForm)).ToArray(), firstDiagnostics);

        var expectedBlocks = freshTree.Blocks.Select(block => new CheckCodeBlock(block.Field, block.Event, block.Line)).ToArray();
        foreach (var fieldEvent in new[] { CompleteTerm, OpenTerm with { Form = Synthetic } })
        {
            var expectedDiagnostics = freshTree.Diagnostics.Select(item => item.ToDiagnostic(fieldEvent.Form)).ToArray();
            var expectedEffects = Evaluator.Run(freshTree, fieldEvent.Form, "After", fieldEvent.Field, fieldEvent.Values);

            AssertSameDiagnostics(expectedDiagnostics, interpreter.Analyze(fieldEvent.Form, program));
            Assert.Equal(expectedBlocks, interpreter.ListBlocks(program));
            AssertSameResponse(expectedEffects, (fieldEvent with { Program = program }).RunOn(interpreter));
            Assert.True(cache.TryGetValue(program, out var currentTree));
            Assert.Same(firstTree, currentTree);
        }
    }

    [Fact]
    public async Task ConcurrentRunsOnOneInstanceEqualFreshResults()
    {
        // Distinct values and dates distinguish the calls; the extra sections also exercise dialogs and diagnostics.
        AfterEvent[] cases =
        [
            ExpandedLayout with { Program = OptionsProgram + AfterBlock("LayoutOption", "DIALOG \"Expanded layout\"") },
            CompactLayout,
            MidyearMark,
            NewYearMark with { Program = ScheduleProgram + AfterBlock("MarkDate", "HIDE MarkWeek") },
        ];
        ImmutableArray<ResponseSnapshot> expected =
            cases.Select(item => Snapshot(Fresh(item.RunOn))).ToImmutableArray();
        var shared = new CheckCodeInterpreter();
        var rendezvous = new RunRendezvous(cases.Length);

        var runs = cases.Select(item => Task.Factory.StartNew(
            () =>
            {
                AfterEvent gated = item with { Values = new FirstReadValues(item.Values, rendezvous.ArriveAndWait) };
                FieldEventResponse response = gated.RunOn(shared);
                return (Response: response, AtReturn: Snapshot(response));
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default)).ToArray();

        var results = await Task.WhenAll(runs).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(rendezvous.AllArrived, "Every concurrent Run must reach its first values read.");
        for (int index = 0; index < results.Length; index++)
        {
            AssertSameResponse(expected[index], results[index].AtReturn);
        }

        // A later call must not change a response already returned to another caller.
        foreach (var (response, atReturn) in results)
        {
            AssertSameResponse(atReturn, Snapshot(response));
        }
    }

    [Fact]
    public void InterpreterTypesIncludeKeyHelpersAndOnlyProductTypes()
    {
        Type[] types = InterpreterTypes.Cast<object[]>().Select(row => (Type)row[0]).ToArray();
        Type[] requiredHelpers =
            [typeof(Keywords), typeof(Parser), typeof(Lexer), typeof(Evaluator), typeof(EpiWeek), typeof(Years)];

        foreach (Type helper in requiredHelpers)
        {
            Assert.Contains(helper, types);
        }

        Assert.All(types, type =>
        {
            if (type.Namespace != "EpiInfo.CheckCode")
            {
                Assert.StartsWith("EpiInfo.CheckCode.", type.Namespace, StringComparison.Ordinal);
            }
        });
    }

    [Theory]
    [MemberData(nameof(InterpreterTypes))]
    public void TypeDeclaresNoMutableField(Type type)
    {
        const BindingFlags declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        var violations = new List<string>();

        // Nested helpers may keep per-call instance state. Their static fields, including generated fields, are shared.
        foreach (Type current in TypeAndNestedTypes(type))
        {
            bool compilerGenerated = current.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false);
            foreach (FieldInfo field in current.GetFields(declared | BindingFlags.Static))
            {
                string name = $"{current.FullName}.{field.Name}";
                if (current.ContainsGenericParameters && !field.IsLiteral)
                {
                    violations.Add($"{name} (cannot verify the static value of an open generic type)");
                }
                else if (compilerGenerated)
                {
                    if (!IsStatelessLambdaCache(current, field))
                    {
                        violations.Add($"{name} (not a stateless compiler-generated lambda cache)");
                    }
                }
                else if (!field.IsInitOnly && !field.IsLiteral)
                {
                    violations.Add($"{name} (static field is writable)");
                }
                else
                {
                    object? value = field.IsLiteral ? field.GetRawConstantValue() : field.GetValue(null);
                    if (!IsAllowedSharedValue(field, value))
                    {
                        violations.Add($"{name} (static value type {value?.GetType()} is not allowed)");
                    }
                }
            }
        }

        if (type == typeof(CheckCodeInterpreter))
        {
            // The syntax cache is explicitly allowed below; the facade still declares no instance fields.
            for (Type? current = type; current is not null && current != typeof(object); current = current.BaseType)
            {
                foreach (FieldInfo field in current.GetFields(declared | BindingFlags.Instance))
                {
                    violations.Add($"{current.FullName}.{field.Name} (instance field on the shared facade)");
                }
            }
        }

        Assert.True(violations.Count == 0, $"{type.Name} declares disallowed fields:\n{string.Join("\n", violations)}");
    }

    private static IEnumerable<Type> TypeAndNestedTypes(Type type)
    {
        yield return type;
        foreach (Type nested in type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
        {
            foreach (Type descendant in TypeAndNestedTypes(nested))
            {
                yield return descendant;
            }
        }
    }

    private static bool IsStatelessLambdaCache(Type type, FieldInfo field)
    {
        const BindingFlags declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        // The generated singleton can be shared only if it has no state for the cached delegates to capture.
        if (!type.IsNested || type.Name != "<>c" || type.GetFields(declared | BindingFlags.Instance).Length != 0)
        {
            return false;
        }

        if (field.Name == "<>9")
        {
            return field.IsInitOnly && field.FieldType == type && field.GetValue(null)?.GetType() == type;
        }

        if (!field.Name.StartsWith("<>9__", StringComparison.Ordinal)
            || !typeof(Delegate).IsAssignableFrom(field.FieldType)
            || type.GetField("<>9", declared | BindingFlags.Static) is not { IsInitOnly: true } singleton
            || singleton.FieldType != type)
        {
            return false;
        }

        object? target = singleton.GetValue(null);
        object? value = field.GetValue(null);
        return target?.GetType() == type
            && (value is null || (value is Delegate cached
                && cached.GetInvocationList().All(invocation => ReferenceEquals(invocation.Target, target))));
    }

    private static bool IsAllowedSharedValue(FieldInfo field, object? value)
    {
        // Only this field may map program text to immutable syntax without retaining the text or evaluation state.
        if (field.DeclaringType == typeof(CheckCodeInterpreter) && field.Name == "ParsedPrograms")
        {
            return field.IsPrivate
                && field.FieldType == typeof(ConditionalWeakTable<string, ParsedProgram>)
                && value is ConditionalWeakTable<string, ParsedProgram>;
        }

        if (value is null or string or decimal or DateTime or TimeSpan
            || value.GetType() is { IsPrimitive: true } or { IsEnum: true })
        {
            return true;
        }

        // These exact wrappers own freshly built sets of strings. SyncRoot must not expose the backing set.
        if (field.DeclaringType == typeof(Keywords)
            && value.GetType() == typeof(System.Collections.ObjectModel.ReadOnlySet<string>)
            && ReferenceEquals(((System.Collections.ICollection)value).SyncRoot, value))
        {
            return ReferenceEquals(value, Keywords.StatementStarters)
                || ReferenceEquals(value, Keywords.Closers)
                || ReferenceEquals(value, Keywords.SectionTerminators)
                || ReferenceEquals(value, Keywords.SectionKeywords)
                || ReferenceEquals(value, Keywords.BlockStarters)
                || ReferenceEquals(value, Keywords.BlockEnds)
                || ReferenceEquals(value, Keywords.FunctionKeywords)
                || ReferenceEquals(value, Keywords.Reserved);
        }

        if (field.DeclaringType == typeof(Keywords)
            && value is ImmutableArray<string> { IsDefault: false }
            && ReferenceEquals(value, Keywords.Hyphenated))
        {
            return true;
        }

        // The shared empty syntax tree has only zero-length snapshots; there are no elements to change.
        return field.DeclaringType == typeof(ParsedProgram)
            && ReferenceEquals(value, ParsedProgram.Empty)
            && value is ParsedProgram
            {
                FieldBlocks: FieldBlock[] { Length: 0 },
                Blocks: BlockLocation[] { Length: 0 },
                Diagnostics: SourceDiagnostic[] { Length: 0 },
            };
    }

    [Theory]
    [InlineData(typeof(Condition))]
    [InlineData(typeof(IfStatement))]
    [InlineData(typeof(EnableStatement))]
    [InlineData(typeof(DisableStatement))]
    [InlineData(typeof(ClearStatement))]
    [InlineData(typeof(EventSection))]
    [InlineData(typeof(ParsedProgram))]
    public void SyntaxCollectionsOwnReadOnlySnapshots(Type nodeType)
    {
        var comparison = new Comparison(new IdentifierRef("A", 1), new FalseLiteral(1), false, 1);
        var condition = new Condition([comparison], 1);
        Statement statement = new EnableStatement(["A"], 2);
        var warning = new SourceDiagnostic(DiagnosticSeverity.Warning, 3, "HIDE", "Command HIDE was skipped.");

        switch (nodeType.Name)
        {
            case nameof(Condition):
                AssertSyntaxSnapshot(comparison, terms => new Condition(terms, 1), node => node.Terms,
                    nameof(Condition.Terms));
                break;
            case nameof(IfStatement):
                AssertSyntaxSnapshot(statement, then => new IfStatement(condition, then, [], 1), node => node.Then,
                    nameof(IfStatement.Then));
                AssertSyntaxSnapshot(statement, otherwise => new IfStatement(condition, [], otherwise, 1),
                    node => node.Else, nameof(IfStatement.Else));
                break;
            case nameof(EnableStatement):
                AssertSyntaxSnapshot("A", fields => new EnableStatement(fields, 1), node => node.Fields,
                    nameof(EnableStatement.Fields));
                break;
            case nameof(DisableStatement):
                AssertSyntaxSnapshot("A", fields => new DisableStatement(fields, 1), node => node.Fields,
                    nameof(DisableStatement.Fields));
                break;
            case nameof(ClearStatement):
                AssertSyntaxSnapshot("A", fields => new ClearStatement(fields, 1), node => node.Fields,
                    nameof(ClearStatement.Fields));
                break;
            case nameof(EventSection):
                AssertSyntaxSnapshot(statement, statements => new EventSection("After", 1, statements, [], false),
                    node => node.Statements, nameof(EventSection.Statements));
                AssertSyntaxSnapshot(warning, warnings => new EventSection("After", 1, [], warnings, false),
                    node => node.Warnings, nameof(EventSection.Warnings));
                break;
            case nameof(ParsedProgram):
                var section = new EventSection("After", 2, [statement], [], false);
                var field = new FieldBlock("A", 1, null, section, null);
                var location = new BlockLocation("A", "After", 2);
                AssertSyntaxSnapshot(field, fields => new ParsedProgram(fields, [location], []),
                    node => node.FieldBlocks, nameof(ParsedProgram.FieldBlocks));
                AssertSyntaxSnapshot(location, blocks => new ParsedProgram([field], blocks, []),
                    node => node.Blocks, nameof(ParsedProgram.Blocks));
                AssertSyntaxSnapshot(warning, diagnostics => new ParsedProgram([field], [location], diagnostics),
                    node => node.Diagnostics, nameof(ParsedProgram.Diagnostics));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(nodeType), nodeType, "No syntax collection case exists.");
        }
    }

    private static void AssertSyntaxSnapshot<TItem, TNode>(
        TItem item,
        Func<IReadOnlyList<TItem>, TNode> construct,
        Func<TNode, IReadOnlyList<TItem>> read,
        string propertyName)
    {
        var input = new List<TItem> { item };
        TNode node = construct(input);
        input.Clear();

        IList<TItem> snapshot = Assert.IsAssignableFrom<IList<TItem>>(read(node));
        Assert.Equal(item, Assert.Single(snapshot));
        Assert.True(snapshot.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => snapshot.Add(item));
        Assert.Throws<NotSupportedException>(() => snapshot[0] = item);

        PropertyInfo? property = typeof(TNode).GetProperty(propertyName);
        Assert.NotNull(property);
        Assert.Null(property.GetSetMethod(nonPublic: true));
        Assert.Throws<ArgumentNullException>(propertyName, () => construct(null!));

        TNode empty = construct(input);
        input.Add(item);
        Assert.Empty(read(empty));
    }

    private static string AfterBlock(string field, string statement) => string.Join(
        "\n",
        $"Field {field}",
        "\tAfter",
        $"\t\t{statement}",
        "\tEnd-After",
        "End-Field",
        string.Empty);

    private static IReadOnlyDictionary<string, object?> OptionsValues(string layout, string? detail) =>
        new Dictionary<string, object?> { ["LayoutOption"] = layout, ["DetailText"] = detail };

    private static IReadOnlyDictionary<string, object?> ScheduleValues(
        DateTime? termStart,
        DateTime? termEnd,
        DateTime? markDate) =>
        new Dictionary<string, object?>
        {
            ["TermStart"] = termStart,
            ["TermEnd"] = termEnd,
            ["FullYears"] = null,
            ["MarkDate"] = markDate,
            ["MarkWeek"] = null,
        };

    private static IReadOnlyDictionary<string, object?> WeekValues(DateTime date) =>
        new Dictionary<string, object?> { ["D"] = date, ["W"] = null };

    private static AfterEvent Case(string name) => name switch
    {
        nameof(ExpandedLayout) => ExpandedLayout,
        nameof(CompactLayout) => CompactLayout,
        nameof(CompleteTerm) => CompleteTerm,
        nameof(OpenTerm) => OpenTerm,
        nameof(MidyearMark) => MidyearMark,
        nameof(NewYearMark) => NewYearMark,
        nameof(MissingMark) => MissingMark,
        nameof(FirstDayTwo) => FirstDayTwo,
        nameof(DefaultFirstDay) => DefaultFirstDay,
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, "No field-event case has this name."),
    };

    private static FieldEventResponse Fresh(Func<CheckCodeInterpreter, FieldEventResponse> call) =>
        call(new CheckCodeInterpreter());

    private static (string, object?)[] Snapshot(IReadOnlyDictionary<string, object?> values) =>
        values.Select(entry => (entry.Key, entry.Value)).ToArray();

    // Detach every collection; fixture assignments contain only immutable scalar values.
    private static ResponseSnapshot Snapshot(FieldEventResponse response) => new(
        response.Enabled.ToImmutableArray(),
        response.Disabled.ToImmutableArray(),
        response.Cleared.ToImmutableArray(),
        response.Assigned.OrderBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(entry => (entry.Key, entry.Value)).ToImmutableArray(),
        response.Dialogs.Select(dialog => (dialog.Message, dialog.Title)).ToImmutableArray(),
        DiagnosticValues(response.Diagnostics).ToImmutableArray());

    private static void AssertSameResponse(FieldEventResponse expected, FieldEventResponse actual) =>
        AssertSameResponse(Snapshot(expected), Snapshot(actual));

    // Compare contents, not the collection identities in the snapshot record.
    private static void AssertSameResponse(ResponseSnapshot expected, ResponseSnapshot actual)
    {
        Assert.Equal(expected.Enabled.AsEnumerable(), actual.Enabled.AsEnumerable());
        Assert.Equal(expected.Disabled.AsEnumerable(), actual.Disabled.AsEnumerable());
        Assert.Equal(expected.Cleared.AsEnumerable(), actual.Cleared.AsEnumerable());
        Assert.Equal(expected.Assigned.AsEnumerable(), actual.Assigned.AsEnumerable());
        Assert.Equal(expected.Dialogs.AsEnumerable(), actual.Dialogs.AsEnumerable());
        Assert.Equal(expected.Diagnostics.AsEnumerable(), actual.Diagnostics.AsEnumerable());
    }

    private static void AssertSameDiagnostics(IReadOnlyList<Diagnostic> expected, IReadOnlyList<Diagnostic> actual) =>
        Assert.Equal(DiagnosticValues(expected), DiagnosticValues(actual));

    private static IEnumerable<(DiagnosticSeverity, string, int?, string, string)> DiagnosticValues(
        IReadOnlyList<Diagnostic> diagnostics) =>
        diagnostics.Select(item => (item.Severity, item.Form, item.Line, item.Command, item.Message));

    private sealed record ResponseSnapshot(
        ImmutableArray<string> Enabled,
        ImmutableArray<string> Disabled,
        ImmutableArray<string> Cleared,
        ImmutableArray<(string Key, object? Value)> Assigned,
        ImmutableArray<(string Message, string? Title)> Dialogs,
        ImmutableArray<(DiagnosticSeverity, string, int?, string, string)> Diagnostics);

    private sealed class RunRendezvous(int participants)
    {
        private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly int participantCount = participants;
        private int remaining = participants;

        public bool AllArrived => ready.Task.IsCompletedSuccessfully;

        public void ArriveAndWait()
        {
            if (Interlocked.Decrement(ref remaining) == 0)
            {
                ready.SetResult();
            }

            if (!ready.Task.Wait(TimeSpan.FromSeconds(10)))
            {
                throw new TimeoutException(
                    $"Not all {participantCount} concurrent Run calls reached their first values read.");
            }
        }
    }

    private sealed class FirstReadValues(IReadOnlyDictionary<string, object?> values, Action onFirstRead)
        : IReadOnlyDictionary<string, object?>
    {
        private Action? firstRead = onFirstRead;

        public object? this[string key] => Read()[key];
        public int Count => Read().Count;
        public IEnumerable<string> Keys => Read().Keys;
        public IEnumerable<object?> Values => Read().Values;

        public bool ContainsKey(string key) => Read().ContainsKey(key);
        public bool TryGetValue(string key, out object? value) => Read().TryGetValue(key, out value);
        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => Read().GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        private IReadOnlyDictionary<string, object?> Read()
        {
            Interlocked.Exchange(ref firstRead, null)?.Invoke();
            return values;
        }
    }

    /// <summary>One <c>FieldAfter</c> event: the form, its program, the field and the whole current record.</summary>
    private sealed record AfterEvent(
        string Form,
        string Program,
        string Field,
        IReadOnlyDictionary<string, object?> Values)
    {
        public FieldEventResponse RunOn(CheckCodeInterpreter interpreter) =>
            interpreter.Run(Form, Program, FieldAfter, Field, Values);
    }
}
