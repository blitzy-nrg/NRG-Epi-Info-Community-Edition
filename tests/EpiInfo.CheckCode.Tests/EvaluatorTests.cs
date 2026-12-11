using System.Globalization;
using EpiInfo.CheckCode.Evaluation;
using EpiInfo.CheckCode.Parsing;
using EpiInfo.Domain.Contracts;
using Xunit;

namespace EpiInfo.CheckCode.Tests;

/// <summary>
/// Tests of <see cref="Evaluator"/>, directly through <see cref="Evaluator.CompareEquals"/> and through
/// <see cref="CheckCodeInterpreter.Run"/>: the eight branches of the legacy <c>=</c> comparison in legacy order
/// (<c>Epi.Core.EnterInterpreter/Rules/Rule_CompareExp.cs</c> L73-230, with the Boolean words of
/// <c>EnterRule.cs</c> L64-85), the invariant culture that replaces legacy's workstation culture, <c>NOT</c> and
/// <c>AND</c> (<c>Rule_AndExp.cs</c>), the literals of <c>Rule_Value.cs</c> L74-82, the effect rules of every
/// supported command, identifier resolution, event selection, runtime errors and all-or-nothing work limits.
/// Every case is database-free.
/// </summary>
/// <remarks>
/// Values carry the CLR types of the column families (<see cref="string"/>, <see cref="double"/>,
/// <see cref="bool"/>, <see cref="DateTime"/>, <see cref="short"/>) or null, as the API passes them; <c>YEARS</c>
/// yields an <see cref="int"/>.
/// </remarks>
public sealed class EvaluatorTests
{
    private const string FormName = "Synthetic";
    private const string EventField = "T";

    // Run wraps its body in "Field T" and "After" lines, so body line n is program line n + 2.
    private const int BodyLineOffset = 2;

    private const string SampleGuid = "0f8fad5b-d9cb-469f-a165-70867728950e";

    // The invariant text of 2011-01-15, which de-DE writes as "15.01.2011 00:00:00".
    private const string InvariantDateText = "01/15/2011 00:00:00";

    // Synthetic programs exercise evaluator behavior independently of stored form programs.
    private static readonly string DeliveryModeProgram = Lines(
        "Field DeliveryMode After",
        "    // Only courier deliveries need a drop point.",
        "    IF DeliveryMode = \"courier\" THEN ENABLE DropPoint",
        "    ELSE DISABLE DropPoint CLEAR DropPoint END-IF",
        "End-After End-Field");

    private static readonly string ElapsedYearsProgram = Lines(
        "Field InstalledOn After",
        "    // Store the elapsed years at the inspection date.",
        "    ASSIGN ELAPSEDYEARS = YEARS(InstalledOn, InspectedOn)",
        "End-After End-Field");

    private static readonly string PreferredSlotProgram = Lines(
        "Field PreferredSlot Click",
        "    ASSIGN EveningSlot = (-)",
        "    ASSIGN MorningSlot = (-)",
        "    ASSIGN MiddaySlot = (-)",
        "    ASSIGN WeekendSlot = (-)",
        "    ASSIGN WeekdaySlot = (-)",
        "    ASSIGN FlexibleSlot = (-)",
        "End-Click End-Field");

    private static readonly string RateConfirmationProgram = Lines(
        "Field MeasuredRate After",
        "    // Ask for confirmation only when a reading exists.",
        "    IF NOT MeasuredRate = (.) AND RateConfirmed = (-) THEN",
        "        DIALOG \"Confirm the reading before continuing.\" END-IF",
        "End-After End-Field");

    // One Field T block with all three sections, each enabling a different field.
    private static readonly string ThreeSectionProgram = string.Join(
        "\n",
        "Field T",
        "\tBefore",
        "\t\tENABLE A",
        "\tEnd-Before",
        "\tAfter",
        "\t\tENABLE B",
        "\tEnd-After",
        "\tClick",
        "\t\tENABLE C",
        "\tEnd-Click",
        "End-Field");

    /// <summary>Branch 1 (L73-76): both operands empty, where empty is null or an empty text.</summary>
    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData(null, "")]
    [InlineData("", "")]
    public void BothEmptyOperandsAreEqual(object? left, object? right) =>
        Assert.True(Evaluator.CompareEquals(left, right));

    /// <summary>Legacy <c>Util.IsEmpty</c> also treats <see cref="DBNull"/> as empty.</summary>
    [Fact]
    public void DbNullIsEmpty()
    {
        Assert.True(Evaluator.CompareEquals(DBNull.Value, null));
        Assert.True(Evaluator.CompareEquals("", DBNull.Value));
        Assert.False(Evaluator.CompareEquals(DBNull.Value, "a"));
    }

    /// <summary>
    /// Branch 2 (L81-91): exactly one operand empty. <c>false</c> is not empty, so an unchecked box never equals a
    /// missing value.
    /// </summary>
    [Theory]
    [InlineData("a", null)]
    [InlineData(null, 5.0)]
    [InlineData(false, null)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData(0.0, "")]
    public void ExactlyOneEmptyOperandIsNotEqual(object? left, object? right) =>
        Assert.False(Evaluator.CompareEquals(left, right));

    /// <summary>
    /// Branch 3 (L111-115): two numbers of any numeric type compare as <see cref="double"/>; <c>YEARS</c> yields an
    /// <see cref="int"/>, a number column a <see cref="double"/> and an option column a <see cref="short"/>.
    /// </summary>
    [Theory]
    [InlineData(25, 25.0, true)]
    [InlineData((short)2, 2.0, true)]
    [InlineData(2.0, (short)2, true)]
    [InlineData(25, (short)25, true)]
    [InlineData(1.5, 2.0, false)]
    [InlineData(1, 1.5, false)]
    public void NumbersCompareAsDouble(object left, object right, bool expected) =>
        Assert.Equal(expected, Evaluator.CompareEquals(left, right));

    /// <summary>
    /// Branch 4 (L117-122): with a Boolean on the right and a non-empty left of another type, legacy computes
    /// <c>right == !IsEmpty(left)</c>, so the result is the right value itself and the left text is never read:
    /// <c>"abc" = (-)</c> and <c>5 = (-)</c> are false, and even <c>"no" = true</c> is true.
    /// </summary>
    [Theory]
    [InlineData("abc", false, false)]
    [InlineData(5.0, false, false)]
    [InlineData("abc", true, true)]
    [InlineData(5.0, true, true)]
    [InlineData("no", true, true)]
    [InlineData("yes", false, false)]
    public void BooleanOnTheRightIsTheResult(object left, bool right, bool expected) =>
        Assert.Equal(expected, Evaluator.CompareEquals(left, right));

    /// <summary>
    /// Branch 5 (L123-175): text that parses as a number against a number, in either order, compares numerically.
    /// These cases run under the invariant culture and cover exponent notation and surrounding spaces.
    /// </summary>
    [Theory]
    [InlineData("5", 5.0, true)]
    [InlineData(5.0, "5", true)]
    [InlineData("5.0", 5.0, true)]
    [InlineData("6", 5.0, false)]
    [InlineData(5.0, "6", false)]
    [InlineData("1e1", 10.0, true)]
    [InlineData("2", (short)2, true)]
    [InlineData((short)3, " 3 ", true)]
    [InlineData(25, "25", true)]
    public void NumericTextAgainstANumberComparesNumerically(object left, object right, bool expected) =>
        InCulture("", () => Assert.Equal(expected, Evaluator.CompareEquals(left, right)));

    /// <summary>
    /// Branch 6 (L176-190): a Boolean on the left reads the right text as a Boolean word, ignoring case:
    /// <c>(+) YES Y TRUE T</c> are true and <c>(-) NO N FALSE F</c> are false (<c>EnterRule.cs</c> L64-85).
    /// </summary>
    [Theory]
    [InlineData(true, "YES", true)]
    [InlineData(true, "y", true)]
    [InlineData(true, "TRUE", true)]
    [InlineData(true, "t", true)]
    [InlineData(true, "(+)", true)]
    [InlineData(false, "NO", true)]
    [InlineData(false, "n", true)]
    [InlineData(false, "False", true)]
    [InlineData(false, "f", true)]
    [InlineData(false, "(-)", true)]
    [InlineData(true, "no", false)]
    [InlineData(false, "Yes", false)]
    [InlineData(true, "(-)", false)]
    [InlineData(false, "T", false)]
    public void BooleanOnTheLeftReadsTheTextAsABooleanWord(bool left, string right, bool expected) =>
        Assert.Equal(expected, Evaluator.CompareEquals(left, right));

    /// <summary>
    /// Branch 6 with text that is no Boolean word: legacy threw, and the evaluator documents a
    /// <see cref="CheckCodeRuntimeException"/>. The words are matched untrimmed, so <c>" yes"</c> is no word.
    /// The message never quotes the value.
    /// </summary>
    [Theory]
    [InlineData("maybe")]
    [InlineData("1")]
    [InlineData(" yes")]
    public void BooleanOnTheLeftAgainstUnconvertibleTextIsARuntimeError(string right)
    {
        CheckCodeRuntimeException exception =
            Assert.Throws<CheckCodeRuntimeException>(() => Evaluator.CompareEquals(true, right));

        Assert.False(string.IsNullOrWhiteSpace(exception.Message));
        Assert.DoesNotContain(right, exception.Message, StringComparison.Ordinal);
    }

    /// <summary>Different types that no earlier branch settles: texts that branch 7 compares.</summary>
    public static TheoryData<object, object, bool> OtherDifferentTypes => new()
    {
        { Guid.Parse(SampleGuid), SampleGuid.ToUpperInvariant(), true },
        { Guid.Parse(SampleGuid), SampleGuid.ToUpperInvariant() + " ", false },
        { 5.0, "five", false },
        { new DateTime(2011, 1, 15), InvariantDateText, true },
        { new DateTime(2011, 1, 15), "2011-01-15", false },
        { 'i', "I", true },
        { true, 1.0, false },
        { true, (short)1, false },
        { true, new DateTime(2011, 1, 1), false },
        { false, 0.0, false },
    };

    /// <summary>
    /// Branch 7 (L191-218): other different types compare their invariant texts ignoring case and untrimmed, so a
    /// trailing space makes texts that differ only by case unequal.
    /// </summary>
    [Theory]
    [MemberData(nameof(OtherDifferentTypes))]
    public void OtherDifferentTypesCompareTheirTextsUntrimmedIgnoringCase(object left, object right, bool expected) =>
        Assert.Equal(expected, Evaluator.CompareEquals(left, right));

    /// <summary>Values of one type that branch 8 compares.</summary>
    public static TheoryData<object, object, bool> SameTypeValues => new()
    {
        { " 1 ", "1", true },
        { "a", "A", true },
        { "a ", "A", true },
        { "a", "b", false },
        { false, false, true },
        { true, true, true },
        { true, false, false },
        { new DateTime(2011, 1, 1), new DateTime(2011, 1, 1), true },
        { new DateTime(2011, 1, 1), new DateTime(2011, 1, 2), false },
        { new object(), new object(), true },
    };

    /// <summary>
    /// Branch 8 (L220-230): two strings compare trimmed and ignoring case; other values compare with
    /// <see cref="IComparable"/>, so <c>ToggleOption = (-)</c> holds for an unchecked box; two values that are not
    /// comparable are equal, because legacy left its comparison result at 0.
    /// </summary>
    [Theory]
    [MemberData(nameof(SameTypeValues))]
    public void SameTypesCompareTrimmedTextOrByComparable(object left, object right, bool expected) =>
        Assert.Equal(expected, Evaluator.CompareEquals(left, right));

    /// <summary>Branch 5 parses numeric text with the current culture, in either operand order.</summary>
    [Theory]
    [InlineData("de-DE", "1,5", 1.5, true)]
    [InlineData("de-DE", "1.5", 1.5, false)]
    [InlineData("de-DE", "1.234,5", 1234.5, true)]
    [InlineData("tr-TR", "1,5", 1.5, true)]
    [InlineData("en-US", "1.5", 1.5, true)]
    [InlineData("en-US", "1,5", 1.5, false)]
    [InlineData("", "1.5", 1.5, true)]
    public void NumericTextUsesTheCurrentCulture(string cultureName, string text, double number, bool expected) =>
        InCulture(cultureName, () =>
        {
            Assert.Equal(expected, Evaluator.CompareEquals(text, number));
            Assert.Equal(expected, Evaluator.CompareEquals(number, text));
        });

    /// <summary>
    /// Branches 7 and 8 use the invariant culture for text comparison, including branch 7 text formatting,
    /// whatever the server's current culture.
    /// </summary>
    [Theory]
    [InlineData("tr-TR")]
    [InlineData("de-DE")]
    [InlineData("en-US")]
    public void ComparisonsIgnoreTheCurrentCulture(string cultureName) =>
        InCulture(cultureName, () =>
        {
            Assert.True(Evaluator.CompareEquals("file", "FILE"));
            Assert.True(Evaluator.CompareEquals('i', "I"));
            Assert.True(Evaluator.CompareEquals(Guid.Parse(SampleGuid), SampleGuid.ToUpperInvariant()));
            Assert.False(Evaluator.CompareEquals(Guid.Parse(SampleGuid), SampleGuid.ToUpperInvariant() + " "));
            Assert.True(Evaluator.CompareEquals(new DateTime(2011, 1, 15), InvariantDateText));
        });

    /// <summary>
    /// Under tr-TR the dotted and dotless i are different letters, so legacy's
    /// <c>StringComparer.CurrentCultureIgnoreCase</c> would find <c>"file"</c> and <c>"FILE"</c> unequal.
    /// </summary>
    [Fact]
    public void TurkishCasingDoesNotChangeTheResult() =>
        InCulture("tr-TR", () =>
        {
            Assert.NotEqual(0, StringComparer.CurrentCultureIgnoreCase.Compare("file", "FILE"));

            Assert.True(Evaluator.CompareEquals("file", "FILE"));
            Assert.True(Evaluator.CompareEquals("FILE", "file"));
            Assert.True(Evaluator.CompareEquals('i', "I"));
        });

    /// <summary>
    /// Under de-DE, branch 7 still uses invariant date text, while branch 5 follows German numeric formatting
    /// and the resulting comparison controls which IF branch runs.
    /// </summary>
    [Fact]
    public void GermanFormattingAffectsNumericTextButNotDateText() =>
        InCulture("de-DE", () =>
        {
            var date = new DateTime(2011, 1, 15);
            Assert.NotEqual(InvariantDateText, date.ToString(CultureInfo.CurrentCulture));

            Assert.True(Evaluator.CompareEquals(date, InvariantDateText));
            Assert.True(Evaluator.CompareEquals("1,5", 1.5));
            Assert.False(Evaluator.CompareEquals("1.5", 1.5));

            FieldEventResponse response = Run(
                "IF N = T THEN ENABLE X ELSE ENABLE Y END-IF", ("N", 1.5), ("T", "1,5"), ("X", null), ("Y", null));
            Assert.Equal(new[] { "X" }, response.Enabled);
            Assert.Empty(response.Diagnostics);
        });

    /// <summary>One representative pair per branch, with the result the branch gives.</summary>
    public static TheoryData<object?, object?, bool> BranchRepresentatives => new()
    {
        { null, null, true },
        { "a", null, false },
        { null, false, false },
        { (short)2, 2.0, true },
        { 5.0, true, true },
        { "abc", false, false },
        { "5", 5.0, true },
        { 5.0, "6", false },
        { true, "YES", true },
        { false, "Yes", false },
        { new DateTime(2011, 1, 15), InvariantDateText, true },
        { 5.0, "five", false },
        { " 1 ", "1", true },
        { false, false, true },
        { new DateTime(2011, 1, 1), new DateTime(2011, 1, 2), false },
    };

    /// <summary>An <c>IF</c> runs its THEN statements exactly when the comparison of its two fields holds.</summary>
    [Theory]
    [MemberData(nameof(BranchRepresentatives))]
    public void IfFollowsTheComparisonOfTwoFields(object? a, object? b, bool expected)
    {
        FieldEventResponse response = Run("IF A = B THEN ENABLE X END-IF", ("A", a), ("B", b), ("X", null));

        Assert.Equal(expected, Evaluator.CompareEquals(a, b));
        Assert.Equal(expected ? new[] { "X" } : Array.Empty<string>(), response.Enabled);
        Assert.Empty(response.Disabled);
        Assert.Empty(response.Diagnostics);
    }

    /// <summary>
    /// <c>(-)</c> is false: it matches an unchecked box, not a checked one, and not a missing value (branch 2).
    /// </summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(null, false)]
    public void FalseLiteralMatchesOnlyAnUncheckedBox(object? toggleOption, bool enabled)
    {
        FieldEventResponse response = Run("IF ToggleOption = (-) THEN ENABLE X END-IF", ("ToggleOption", toggleOption), ("X", null));

        Assert.Equal(enabled ? new[] { "X" } : Array.Empty<string>(), response.Enabled);
        Assert.Empty(response.Diagnostics);
    }

    /// <summary>
    /// Branch 4 through a field: <c>"abc" = (-)</c> and <c>5 = (-)</c> are false, because a filled value is not
    /// false.
    /// </summary>
    [Theory]
    [InlineData("abc")]
    [InlineData(5.0)]
    [InlineData((short)0)]
    public void FalseLiteralNeverMatchesFilledTextOrNumbers(object value)
    {
        FieldEventResponse response = Run("IF S = (-) THEN ENABLE X END-IF", ("S", value), ("X", null));

        Assert.Empty(response.Enabled);
        Assert.Empty(response.Diagnostics);
    }

    /// <summary><c>(.)</c> is missing: it matches null and empty text, and never <c>false</c>.</summary>
    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData(false, false)]
    [InlineData("0", false)]
    [InlineData(0.0, false)]
    public void MissingLiteralMatchesOnlyEmptyValues(object? value, bool enabled)
    {
        FieldEventResponse response = Run("IF S = (.) THEN ENABLE X END-IF", ("S", value), ("X", null));

        Assert.Equal(enabled ? new[] { "X" } : Array.Empty<string>(), response.Enabled);
        Assert.Empty(response.Diagnostics);
    }

    /// <summary>Number and date field values that reach branch 7 with a Boolean on the left.</summary>
    public static TheoryData<object> BooleanLeftNonStringValues => new()
    {
        5.0,
        1.0,
        (short)1,
        new DateTime(2011, 1, 1),
    };

    /// <summary>A Boolean compared with a number or date takes the ELSE branch without skipping the IF.</summary>
    [Theory]
    [MemberData(nameof(BooleanLeftNonStringValues))]
    public void BooleanOnTheLeftAgainstNumberOrDateRunsElse(object right)
    {
        FieldEventResponse response = Run(
            "ENABLE W IF F = R THEN ENABLE X ELSE ENABLE Y END-IF ENABLE Z",
            ("F", true),
            ("R", right),
            ("W", null),
            ("X", null),
            ("Y", null),
            ("Z", null));

        Assert.Equal(new[] { "W", "Y", "Z" }, response.Enabled);
        Assert.Empty(response.Diagnostics);
    }

    /// <summary>
    /// A Boolean compared with text that is no Boolean word is a runtime error: the IF is skipped with an error
    /// diagnostic on its line, earlier effects are kept, and the section runs on.
    /// </summary>
    [Fact]
    public void UnconvertibleBooleanTextSkipsTheIfAndTheSectionContinues()
    {
        FieldEventResponse response = Run(
            Lines("ENABLE W", "IF ToggleOption = \"maybe\" THEN", "ENABLE X", "END-IF", "ENABLE V"),
            ("ToggleOption", true),
            ("W", null),
            ("X", null),
            ("V", null));

        Assert.Equal(new[] { "W", "V" }, response.Enabled);
        Assert.Empty(response.Disabled);
        Diagnostic error = Assert.Single(response.Diagnostics);
        AssertDiagnostic(error, DiagnosticSeverity.Error, BodyLine(2), "IF");
        Assert.DoesNotContain("maybe", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The same error raised on one line keeps the statements before and after it on that line.</summary>
    [Fact]
    public void UnconvertibleBooleanTextOnOneLineKeepsTheNeighbouringStatements()
    {
        FieldEventResponse response = Run(
            "ENABLE W IF ToggleOption = \"maybe\" THEN ENABLE X END-IF ENABLE V",
            ("ToggleOption", true),
            ("W", null),
            ("X", null),
            ("V", null));

        Assert.Equal(new[] { "W", "V" }, response.Enabled);
        AssertDiagnostic(Assert.Single(response.Diagnostics), DiagnosticSeverity.Error, BodyLine(1), "IF");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void WorkBoundaryKeepsEarlierEffectsAndSkipsRemainingStatements(int excess)
    {
        const int Comparisons = 32;
        const int TextLength = CheckCodeLimits.MaxEvaluationWork / Comparisons - 6;
        string text = new string(' ', TextLength - 1) + "a";
        string lastLiteral = "a" + new string(' ', excess);
        string body = "ENABLE First\n"
            + string.Concat(Enumerable.Repeat("IF X = \" a\" THEN ENABLE Last END-IF\n", Comparisons - 1))
            + $"IF X = \"{lastLiteral}\" THEN ENABLE Final END-IF";

        // One earlier ENABLE, then each IF, both operands (one plus text length), and its THEN ENABLE.
        int work = 1 + (Comparisons - 1) * ComparisonWork(text.Length, 2) + ComparisonWork(text.Length, lastLiteral.Length);
        Assert.Equal(CheckCodeLimits.MaxEvaluationWork + excess, work);
        Assert.False(CheckCodeLimits.IsTooLong(Wrap(body)));

        var response = Run(body, ("X", text), ("First", null), ("Last", null), ("Final", null));
        if (excess == 0)
        {
            Assert.Equal(new[] { "First", "Last", "Final" }, response.Enabled);
            Assert.Empty(response.Diagnostics);
        }
        else
        {
            Assert.Equal(new[] { "First", "Last" }, response.Enabled);
            Assert.Equal(WorkLimitError(), Assert.Single(response.Diagnostics));
        }

        static int ComparisonWork(int leftLength, int rightLength) => 1 + (1 + leftLength) + (1 + rightLength) + 1;
    }

    [Theory]
    [InlineData("ignore-case text")]
    [InlineData("padded text")]
    [InlineData("numeric text")]
    [InlineData("Boolean text")]
    [InlineData("assignment")]
    public void RepeatedLongOperandsExhaustTheWorkBudgetOfAnInLimitProgram(string shape)
    {
        const int Length = 500_000;
        (string Statement, string Text, object? Right) input = shape switch
        {
            "ignore-case text" => ("IF X = Y THEN ENABLE B END-IF", new string('a', Length), new string('A', Length)),
            "padded text" => ("IF X = Y THEN ENABLE B END-IF", new string(' ', Length - 1) + "a", "a"),
            "numeric text" => ("IF X = Y THEN ENABLE B END-IF", new string(' ', Length - 1) + "5", 5.0),
            "Boolean text" => ("IF Y = X THEN ENABLE B END-IF", new string('a', Length), true),
            "assignment" => ("ASSIGN B = X", new string('a', Length), null),
            _ => throw new ArgumentOutOfRangeException(nameof(shape)),
        };
        string body = "ENABLE B\n" + string.Concat(Enumerable.Repeat(input.Statement + "\n", 8_000));
        Assert.False(CheckCodeLimits.IsTooLong(Wrap(body)));

        var response = Run(body, ("X", input.Text), ("Y", input.Right), ("B", null));
        Assert.Equal("B", Assert.Single(response.Enabled));
        Assert.Empty(response.Disabled);
        Assert.Empty(response.Cleared);
        Assert.Empty(response.Dialogs);
        if (shape == "assignment")
        {
            var assignment = Assert.Single(response.Assigned);
            Assert.Equal("B", assignment.Key);
            Assert.Equal(input.Text, Assert.IsType<string>(assignment.Value));
        }
        else
        {
            Assert.Empty(response.Assigned);
        }

        // Each Boolean comparison charges one work unit for the IF and one per operand, plus the text length.
        // The leading ENABLE costs one, and none of the comparisons reaches its THEN branch.
        const int CompletedBooleanComparisons = (CheckCodeLimits.MaxEvaluationWork - 1) / (Length + 3);
        IEnumerable<Diagnostic> earlierDiagnostics = shape == "Boolean text"
            ? Enumerable.Range(BodyLine(2), CompletedBooleanComparisons).Select(line =>
                new Diagnostic(DiagnosticSeverity.Error, FormName, line, "IF",
                    "A Boolean cannot be compared with this text; the statement was skipped."))
            : [];
        Assert.Equal(earlierDiagnostics.Append(WorkLimitError()), response.Diagnostics);
    }

    private static Diagnostic WorkLimitError() => new(DiagnosticSeverity.Error, FormName, null, "CHECKCODE",
        "The field event exceeds the check-code evaluation work limit; its remaining statements were skipped.");

    [Theory]
    [InlineData(65, false)]
    [InlineData(65, true)]
    [InlineData(500, false)]
    [InlineData(500, true)]
    [InlineData(1_000, false)]
    [InlineData(1_000, true)]
    [InlineData(20_000, false)]
    [InlineData(20_000, true)]
    [InlineData(150_000, true)]
    public void DeepIfsAndYearsRunOnDefaultAndSmallStacks(int depth, bool smallStack)
    {
        string body = "ENABLE First "
            + NestingTestStack.Repeat("IF A = \"1\" THEN ", depth)
            + "ASSIGN Result = " + NestingTestStack.Repeat("YEARS(", depth) + "Start"
            + NestingTestStack.Repeat(", Finish)", depth)
            + " ENABLE Inner ELSE ASSIGN Result = " + NestingTestStack.Repeat("EPIWEEK(", depth) + "(.)"
            + new string(')', depth) + " END-IF ENABLE Parent "
            + NestingTestStack.Repeat("END-IF ", depth - 1) + "ENABLE Last";

        NestingTestStack.Run(depth, smallStack, () =>
        {
            FieldEventResponse response = RunDeepProgram(body,
                ("A", "1"), ("Start", new DateTime(2000, 1, 1)), ("Finish", new DateTime(2020, 1, 1)),
                ("Result", 123), ("First", null), ("Inner", null), ("Parent", null), ("Last", null));

            Assert.Empty(response.Diagnostics);
            Assert.Equal(new[] { "First", "Inner", "Parent", "Last" }, response.Enabled);
            KeyValuePair<string, object?> assignment = Assert.Single(response.Assigned);
            Assert.Equal("Result", assignment.Key);
            // The innermost YEARS returns a number; every enclosing YEARS therefore returns null.
            Assert.Null(assignment.Value);
        });
    }

    [Theory]
    [InlineData(65, false)]
    [InlineData(65, true)]
    [InlineData(1_000, false)]
    [InlineData(1_000, true)]
    [InlineData(20_000, false)]
    [InlineData(20_000, true)]
    [InlineData(150_000, true)]
    public void RuntimeErrorInDeepEpiWeekCallsRetainsItsDiagnosticAndSurroundingEffects(int depth, bool smallStack)
    {
        string body = Lines("ENABLE First",
            "ASSIGN Result = " + NestingTestStack.Repeat("EPIWEEK(", depth) + "(.)" + new string(')', depth),
            "ENABLE Last");

        NestingTestStack.Run(depth, smallStack, () =>
        {
            FieldEventResponse response = RunDeepProgram(body, ("Result", 123), ("First", null), ("Last", null));

            Assert.Equal(new[] { "First", "Last" }, response.Enabled);
            Assert.Empty(response.Assigned);
            Assert.Equal(
                new Diagnostic(DiagnosticSeverity.Error, FormName, BodyLine(2), "EPIWEEK",
                    "EPIWEEK needs a date; the statement was skipped."),
                Assert.Single(response.Diagnostics));
        });
    }

    [Theory]
    [InlineData("UnknownFirst", "ASSIGN", "Field UnknownFirst is not on this form; the statement was skipped.")]
    [InlineData("(.)", "EPIWEEK", "EPIWEEK needs a date; the statement was skipped.")]
    public void YearsEvaluatesItsFirstArgumentBeforeItsSecond(string first, string command, string message)
    {
        FieldEventResponse response = Run($"ASSIGN X = YEARS({first}, EPIWEEK((.)))", ("X", null));

        Assert.Empty(response.Assigned);
        Assert.Equal(new Diagnostic(DiagnosticSeverity.Error, FormName, BodyLine(1), command, message),
            Assert.Single(response.Diagnostics));
    }

    /// <summary><c>NOT</c> negates its comparison; a missing value is not "1", so its negation holds.</summary>
    [Theory]
    [InlineData("2", true)]
    [InlineData("1", false)]
    [InlineData(null, true)]
    public void NotNegatesTheComparison(string? a, bool enabled)
    {
        FieldEventResponse response = Run("IF NOT A = \"1\" THEN ENABLE X END-IF", ("A", a), ("X", null));

        Assert.Equal(enabled ? new[] { "X" } : Array.Empty<string>(), response.Enabled);
        Assert.Empty(response.Diagnostics);
    }

    /// <summary><c>AND</c> holds only when both comparisons hold.</summary>
    [Theory]
    [InlineData("1", "2", true)]
    [InlineData("1", "3", false)]
    [InlineData("0", "2", false)]
    [InlineData("0", "3", false)]
    public void AndHoldsOnlyWhenBothComparisonsHold(string a, string b, bool enabled)
    {
        FieldEventResponse response =
            Run("IF A = \"1\" AND B = \"2\" THEN ENABLE X END-IF", ("A", a), ("B", b), ("X", null));

        Assert.Equal(enabled ? new[] { "X" } : Array.Empty<string>(), response.Enabled);
        Assert.Empty(response.Diagnostics);
    }

    /// <summary>
    /// <c>NOT</c> binds to one comparison, below <c>AND</c>: with <c>A = "2"</c> and <c>B = "3"</c>,
    /// <c>NOT A = "1" AND B = "2"</c> is <c>true AND false</c>, where a <c>NOT</c> over the whole condition would
    /// make it true.
    /// </summary>
    [Theory]
    [InlineData("2", "2", true)]
    [InlineData("2", "3", false)]
    [InlineData("1", "2", false)]
    [InlineData("1", "3", false)]
    public void NotBindsToOneComparisonBelowAnd(string a, string b, bool enabled)
    {
        FieldEventResponse response =
            Run("IF NOT A = \"1\" AND B = \"2\" THEN ENABLE X END-IF", ("A", a), ("B", b), ("X", null));

        Assert.Equal(enabled ? new[] { "X" } : Array.Empty<string>(), response.Enabled);
    }

    /// <summary>
    /// Legacy <c>AND</c> executed both operands before combining them, so a runtime error in the second comparison
    /// skips the IF even when the first comparison is false.
    /// </summary>
    [Fact]
    public void AndEvaluatesEveryComparison()
    {
        FieldEventResponse response = Run(
            Lines("IF A = \"0\" AND ToggleOption = \"maybe\" THEN", "ENABLE X", "END-IF", "ENABLE V"),
            ("A", "1"),
            ("ToggleOption", true),
            ("X", null),
            ("V", null));

        Assert.Equal(new[] { "V" }, response.Enabled);
        AssertDiagnostic(Assert.Single(response.Diagnostics), DiagnosticSeverity.Error, BodyLine(1), "IF");
    }

    /// <summary>A present but unconfirmed reading shows a titleless dialog and changes no fields.</summary>
    [Theory]
    [InlineData(37.625, false, true)]
    [InlineData(37.625, true, false)]
    [InlineData(null, false, false)]
    [InlineData(null, true, false)]
    public void DialogPromptsOnlyForAnUnconfirmedReading(double? measuredRate, bool rateConfirmed, bool prompts)
    {
        FieldEventResponse response = RunProgram(
            RateConfirmationProgram,
            "FieldAfter",
            "MeasuredRate",
            ("MeasuredRate", measuredRate),
            ("RateConfirmed", rateConfirmed));

        if (prompts)
        {
            DialogMessage dialog = Assert.Single(response.Dialogs);
            Assert.Equal("Confirm the reading before continuing.", dialog.Message);
            Assert.Null(dialog.Title);
        }
        else
        {
            Assert.Empty(response.Dialogs);
        }

        Assert.Empty(response.Assigned);
        Assert.Empty(response.Cleared);
        Assert.Empty(response.Enabled);
        Assert.Empty(response.Disabled);
        Assert.Empty(response.Diagnostics);
    }

    /// <summary>
    /// THEN enables the drop point for courier delivery; ELSE disables and clears it for all other values,
    /// including a missing delivery mode.
    /// </summary>
    [Theory]
    [InlineData("courier", true)]
    [InlineData("pickup", false)]
    [InlineData(null, false)]
    public void IfElseEnablesOrDisablesAndClearsTheDropPoint(string? deliveryMode, bool dropPointEnabled)
    {
        FieldEventResponse response = RunProgram(
            DeliveryModeProgram, "FieldAfter", "DeliveryMode", ("DeliveryMode", deliveryMode), ("DropPoint", "bay C"));

        if (dropPointEnabled)
        {
            Assert.Equal(new[] { "DropPoint" }, response.Enabled);
            Assert.Empty(response.Disabled);
            Assert.Empty(response.Cleared);
        }
        else
        {
            Assert.Empty(response.Enabled);
            Assert.Equal(new[] { "DropPoint" }, response.Disabled);
            Assert.Equal(new[] { "DropPoint" }, response.Cleared);
        }

        Assert.Empty(response.Assigned);
        Assert.Empty(response.Dialogs);
        Assert.Empty(response.Diagnostics);
    }

    /// <summary>
    /// A field is in at most one of the enabled and disabled lists and the later statement wins; each list holds
    /// distinct names in first-occurrence order, and a name added again after its removal goes to the end. The
    /// identifier list of <c>ENABLE</c> and <c>DISABLE</c> is whitespace-separated (grammar L168-171), so
    /// <c>ENABLE A B A</c> is the repeated-name list; a comma there is unsupported syntax.
    /// </summary>
    [Theory]
    [InlineData("ENABLE A ENABLE B DISABLE A", new[] { "B" }, new[] { "A" })]
    [InlineData("DISABLE A ENABLE A", new[] { "A" }, new string[0])]
    [InlineData("ENABLE A ENABLE B ENABLE A", new[] { "A", "B" }, new string[0])]
    [InlineData("ENABLE A B A", new[] { "A", "B" }, new string[0])]
    [InlineData("ENABLE A ENABLE B DISABLE A ENABLE A", new[] { "B", "A" }, new string[0])]
    [InlineData("DISABLE A B ENABLE B", new[] { "B" }, new[] { "A" })]
    [InlineData("DISABLE B A DISABLE B", new string[0], new[] { "B", "A" })]
    public void EnableAndDisableAreExclusiveAndTheLaterStatementWins(
        string body,
        string[] enabled,
        string[] disabled)
    {
        FieldEventResponse response = Run(body, ("A", null), ("B", null));

        Assert.Equal(enabled, response.Enabled);
        Assert.Equal(disabled, response.Disabled);
        Assert.Empty(response.Diagnostics);
    }

    /// <summary>A cleared field leaves the assignments, and an assigned field leaves the cleared list.</summary>
    [Fact]
    public void ClearAfterAssignWins()
    {
        FieldEventResponse response = Run("ASSIGN X = \"1\" CLEAR X", ("X", "0"));

        Assert.Equal(new[] { "X" }, response.Cleared);
        Assert.DoesNotContain("X", response.Assigned);
        Assert.Empty(response.Assigned);
    }

    [Fact]
    public void AssignAfterClearWins()
    {
        FieldEventResponse response = Run("CLEAR X ASSIGN X = \"1\"", ("X", "0"));

        Assert.Equal("1", Assert.Contains("X", response.Assigned));
        Assert.Empty(response.Cleared);
    }

    /// <summary>
    /// A field assigned again keeps its first position and takes the last value; the cleared list holds distinct
    /// names in first-occurrence order.
    /// </summary>
    [Fact]
    public void RepeatedAssignmentsAndClearsKeepFirstOccurrenceOrder()
    {
        FieldEventResponse assigned = Run(
            "ASSIGN X = \"1\" ASSIGN Y = \"2\" ASSIGN X = \"3\"",
            ("X", null),
            ("Y", null));
        FieldEventResponse cleared = Run("CLEAR X Y X", ("X", "1"), ("Y", "2"));

        Assert.Equal(new[] { "X", "Y" }, assigned.Assigned.Keys);
        Assert.Equal("3", assigned.Assigned["X"]);
        Assert.Equal("2", assigned.Assigned["Y"]);
        Assert.Equal(new[] { "X", "Y" }, cleared.Cleared);
    }

    /// <summary>
    /// Later statements read the values that earlier <c>ASSIGN</c> and <c>CLEAR</c> statements left, while the
    /// caller's dictionary is never changed.
    /// </summary>
    [Fact]
    public void LaterStatementsSeeEarlierAssignmentsAndClears()
    {
        FieldEventResponse assigned =
            Run("ASSIGN X = \"1\" IF X = \"1\" THEN ENABLE A END-IF", ("X", null), ("A", null));
        FieldEventResponse cleared =
            Run("CLEAR X IF X = (.) THEN ENABLE A END-IF", ("X", "5"), ("A", null));
        FieldEventResponse copied = Run("CLEAR X ASSIGN Y = X", ("X", "5"), ("Y", "7"));

        Assert.Equal(new[] { "A" }, assigned.Enabled);
        Assert.Equal(new[] { "A" }, cleared.Enabled);
        Assert.Null(Assert.Contains("Y", copied.Assigned));

        var record = new Dictionary<string, object?> { ["X"] = "5", ["Y"] = "7", [EventField] = null };
        _ = new CheckCodeInterpreter()
            .Run(FormName, Wrap("CLEAR X ASSIGN Y = \"1\""), "FieldAfter", EventField, record);
        Assert.Equal("5", record["X"]);
        Assert.Equal("7", record["Y"]);
    }

    /// <summary>A rejected assignment leaves the previous effect and working value intact only when checked.</summary>
    [Theory]
    [InlineData("ASSIGN x = Source", "Source", false, "\n")]
    [InlineData("ASSIGN x = Source", "Source", false, " ")]
    [InlineData("CLEAR x", "(.)", true, "\n")]
    [InlineData("CLEAR x", "(.)", true, " ")]
    public void RejectedAssignmentPreservesEarlierEffectsAndWorkingValue(
        string earlierStatement, string expectedValue, bool cleared, string separator)
    {
        const string RejectedOperand = "type-check-operand";
        const double SourceValue = 5.5;
        string program = Wrap(string.Join(separator,
            earlierStatement,
            $"ASSIGN x = \"{RejectedOperand}\"",
            $"IF X = {expectedValue} THEN ENABLE A ELSE ENABLE B END-IF"));
        var record = ToRecord([(EventField, null), ("X", 27d), ("Source", SourceValue), ("A", null), ("B", null)]);
        ICheckCodeInterpreter interpreter = new CheckCodeInterpreter();

        FieldEventResponse checkedResponse = interpreter.Run(
            FormName, program, "FieldAfter", EventField, new NumericTargetRecord(record));

        Assert.Equal(new[] { "A" }, checkedResponse.Enabled);
        if (cleared)
        {
            Assert.Equal(new[] { "X" }, checkedResponse.Cleared);
            Assert.Empty(checkedResponse.Assigned);
        }
        else
        {
            Assert.Empty(checkedResponse.Cleared);
            var assignment = Assert.Single(checkedResponse.Assigned);
            Assert.Equal("X", assignment.Key);
            Assert.Equal(SourceValue, Assert.IsType<double>(assignment.Value));
        }

        Diagnostic error = Assert.Single(checkedResponse.Diagnostics);
        AssertDiagnostic(error, DiagnosticSeverity.Error, BodyLine(separator == "\n" ? 2 : 1), "ASSIGN");
        Assert.Contains("assigned to X", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(RejectedOperand, error.Message, StringComparison.Ordinal);

        FieldEventResponse uncheckedResponse = interpreter.Run(FormName, program, "FieldAfter", EventField, record);

        Assert.Empty(uncheckedResponse.Diagnostics);
        Assert.Empty(uncheckedResponse.Cleared);
        Assert.Equal(new[] { "B" }, uncheckedResponse.Enabled);
        var uncheckedAssignment = Assert.Single(uncheckedResponse.Assigned);
        Assert.Equal("X", uncheckedAssignment.Key);
        Assert.Equal(RejectedOperand, Assert.IsType<string>(uncheckedAssignment.Value));
    }

    /// <summary>
    /// <c>ASSIGN</c> records the value as evaluated: <c>(.)</c> is null, <c>(-)</c> is <c>false</c>, a string
    /// literal is its text, and a field keeps its column family's CLR type.
    /// </summary>
    [Fact]
    public void AssignRecordsTheEvaluatedValue()
    {
        var scheduled = new DateTime(2022, 8, 24);
        FieldEventResponse response = Run(
            "ASSIGN X = (.) ASSIGN Pending = (-) ASSIGN S = \"a b\" ASSIGN N = Length ASSIGN D = ScheduledOn",
            ("X", "5"),
            ("Pending", true),
            ("S", null),
            ("N", null),
            ("D", null),
            ("Length", 64.375),
            ("ScheduledOn", scheduled));

        Assert.Equal(new[] { "X", "Pending", "S", "N", "D" }, response.Assigned.Keys);
        Assert.Null(response.Assigned["X"]);
        Assert.False(Assert.IsType<bool>(response.Assigned["Pending"]));
        Assert.Equal("a b", Assert.IsType<string>(response.Assigned["S"]));
        Assert.Equal(64.375, Assert.IsType<double>(response.Assigned["N"]));
        Assert.Equal(scheduled, Assert.IsType<DateTime>(response.Assigned["D"]));
        Assert.Empty(response.Cleared);
        Assert.Empty(response.Diagnostics);
    }

    /// <summary>Click assigns false to every other slot in program order and leaves the clicked slot unchanged.</summary>
    [Fact]
    public void ClickUnchecksTheOtherSlotsInProgramOrder()
    {
        FieldEventResponse response = RunProgram(
            PreferredSlotProgram,
            "FieldClick",
            "preferredslot",
            ("FlexibleSlot", true),
            ("PreferredSlot", true),
            ("MiddaySlot", false),
            ("MorningSlot", null),
            ("EveningSlot", true),
            ("WeekdaySlot", false),
            ("WeekendSlot", null));

        Assert.Equal(
            new[] { "EveningSlot", "MorningSlot", "MiddaySlot", "WeekendSlot", "WeekdaySlot", "FlexibleSlot" },
            response.Assigned.Keys);
        Assert.All(response.Assigned.Values, value => Assert.False(Assert.IsType<bool>(value)));
        Assert.Empty(response.Cleared);
        Assert.Empty(response.Enabled);
        Assert.Empty(response.Disabled);
        Assert.Empty(response.Dialogs);
        Assert.Empty(response.Diagnostics);
    }

    /// <summary>Dialogs keep execution order and repeats; the title is null without <c>TITLETEXT</c>.</summary>
    [Fact]
    public void DialogsKeepExecutionOrderAndTitles()
    {
        FieldEventResponse response = Run("DIALOG \"a\" DIALOG \"b\" TITLETEXT = \"t\" DIALOG \"a\"");

        Assert.Equal(
            new (string, string?)[] { ("a", null), ("b", "t"), ("a", null) },
            response.Dialogs.Select(dialog => (dialog.Message, dialog.Title)));
        Assert.Empty(response.Diagnostics);
    }

    /// <summary>
    /// <c>GEOCODE</c> is skipped with one info diagnostic on its line; its fields need not exist, nothing is
    /// assigned or cleared, and the statements around it run.
    /// </summary>
    [Fact]
    public void GeocodeIsSkippedWithAnInfoAndTheStatementsAroundItRun()
    {
        FieldEventResponse response = Run(
            Lines("ENABLE A", "GEOCODE P, L1, L2", "ENABLE B"),
            ("A", null),
            ("B", null));

        Assert.Equal(new[] { "A", "B" }, response.Enabled);
        Assert.Empty(response.Assigned);
        Assert.Empty(response.Cleared);
        AssertDiagnostic(Assert.Single(response.Diagnostics), DiagnosticSeverity.Info, BodyLine(2), "GEOCODE");
    }

    /// <summary>
    /// Program identifiers resolve to the record's keys ignoring case, and every effect carries the key's stored
    /// casing: <c>ASSIGN BATCHCODE</c> assigns <c>BatchCode</c>.
    /// </summary>
    [Fact]
    public void IdentifiersResolveIgnoringCaseAndEffectsUseStoredCasing()
    {
        FieldEventResponse assigned = Run("ASSIGN BATCHCODE = \"box-7\"", ("BatchCode", "box-3"));
        FieldEventResponse states = Run(
            "ENABLE shelf DISABLE binlabel CLEAR BINLABEL IF zone = \"north\" THEN ENABLE x END-IF",
            ("Shelf", null),
            ("BinLabel", "old label"),
            ("Zone", "north"),
            ("X", null));

        Assert.Equal("BatchCode", Assert.Single(assigned.Assigned.Keys), StringComparer.Ordinal);
        Assert.Equal("box-7", assigned.Assigned["BatchCode"]);
        Assert.Equal(new[] { "Shelf", "X" }, states.Enabled, StringComparer.Ordinal);
        Assert.Equal(new[] { "BinLabel" }, states.Disabled, StringComparer.Ordinal);
        Assert.Equal(new[] { "BinLabel" }, states.Cleared, StringComparer.Ordinal);
        Assert.Empty(states.Diagnostics);
    }

    /// <summary>Synthetic date pairs and the signed year counts from the legacy span formula.</summary>
    public static TheoryData<DateTime, DateTime?, int?> ElapsedYearCases => new()
    {
        // The 3053-day span from 0001-01-01 lands on 0009-05-12, giving 9 - 1 years.
        { new DateTime(1993, 10, 9), new DateTime(2002, 2, 17), 8 },
        { new DateTime(2002, 2, 17), new DateTime(1993, 10, 9), -8 },
        { new DateTime(1993, 10, 9), null, null },
    };

    /// <summary><c>YEARS</c> assigns a signed integer or, if the second date is missing, null without error.</summary>
    [Theory]
    [MemberData(nameof(ElapsedYearCases))]
    public void YearsAssignsATypedCountOrNull(DateTime installedOn, DateTime? inspectedOn, int? expected)
    {
        FieldEventResponse response = RunProgram(
            ElapsedYearsProgram,
            "FieldAfter",
            "InstalledOn",
            ("InstalledOn", installedOn),
            ("InspectedOn", inspectedOn),
            ("ElapsedYears", 17.0));

        KeyValuePair<string, object?> assignment = Assert.Single(response.Assigned);
        Assert.Equal("ElapsedYears", assignment.Key, StringComparer.Ordinal);
        if (expected is int years)
        {
            Assert.Equal(years, Assert.IsType<int>(assignment.Value));
        }
        else
        {
            Assert.Null(assignment.Value);
        }

        Assert.Empty(response.Cleared);
        Assert.Empty(response.Diagnostics);
    }

    /// <summary>
    /// An identifier that names no field of the record is a runtime error: the statement is skipped with an error
    /// on its line naming the identifier and no value, earlier effects are kept, and the section runs on.
    /// </summary>
    [Fact]
    public void UnknownIdentifierSkipsTheStatementAndTheSectionContinues()
    {
        const string Sentinel = "kept-value-7f3a";
        FieldEventResponse response = Run(
            Lines("ENABLE A", "ASSIGN X = Nope", "ENABLE B"),
            ("A", null),
            ("B", null),
            ("X", Sentinel));

        Assert.Equal(new[] { "A", "B" }, response.Enabled);
        Assert.Empty(response.Assigned);
        Diagnostic error = Assert.Single(response.Diagnostics);
        AssertDiagnostic(error, DiagnosticSeverity.Error, BodyLine(2), "ASSIGN");
        Assert.Contains("Nope", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Sentinel, error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A statement resolves every field before it records an effect, so an unknown name in an <c>ENABLE</c> list
    /// leaves none of the list's fields enabled.
    /// </summary>
    [Fact]
    public void UnknownIdentifierInAFieldListLeavesNothingBehind()
    {
        FieldEventResponse response = Run(
            Lines("ENABLE A", "ENABLE B Nope C", "ENABLE D"),
            ("A", null),
            ("B", null),
            ("C", null),
            ("D", null));

        Assert.Equal(new[] { "A", "D" }, response.Enabled);
        AssertDiagnostic(Assert.Single(response.Diagnostics), DiagnosticSeverity.Error, BodyLine(2), "ENABLE");
    }

    /// <summary>A runtime error inside an IF branch skips only that inner statement; the branch runs on.</summary>
    [Fact]
    public void RuntimeErrorInsideABranchSkipsOnlyThatStatement()
    {
        FieldEventResponse response = Run(
            Lines("IF A = \"1\" THEN", "ENABLE X", "ASSIGN Y = Nope", "ENABLE Z", "END-IF"),
            ("A", "1"),
            ("X", null),
            ("Y", null),
            ("Z", null));

        Assert.Equal(new[] { "X", "Z" }, response.Enabled);
        Assert.Empty(response.Assigned);
        AssertDiagnostic(Assert.Single(response.Diagnostics), DiagnosticSeverity.Error, BodyLine(3), "ASSIGN");
    }

    /// <summary>
    /// A function that cannot be evaluated is reported with the function as the command: <c>EPIWEEK</c> of a
    /// missing date, which a stateless evaluator cannot answer as legacy did, skips the assignment.
    /// </summary>
    [Fact]
    public void FailingFunctionIsReportedAsTheCommand()
    {
        FieldEventResponse response = Run(
            Lines("ENABLE A", "ASSIGN W = EPIWEEK(D)"),
            ("A", null),
            ("W", 3.0),
            ("D", null));

        Assert.Equal(new[] { "A" }, response.Enabled);
        Assert.Empty(response.Assigned);
        AssertDiagnostic(Assert.Single(response.Diagnostics), DiagnosticSeverity.Error, BodyLine(2), "EPIWEEK");
    }

    /// <summary>
    /// Each event runs its own section of the block whose identifier equals the field name ignoring case.
    /// </summary>
    [Theory]
    [InlineData("FieldBefore", "A")]
    [InlineData("FieldAfter", "B")]
    [InlineData("FieldClick", "C")]
    public void EachEventRunsItsOwnSection(string eventName, string enabled)
    {
        FieldEventResponse response =
            RunProgram(ThreeSectionProgram, eventName, "t", ("A", null), ("B", null), ("C", null), ("T", null));

        Assert.Equal(new[] { enabled }, response.Enabled);
        Assert.Empty(response.Diagnostics);
    }

    /// <summary>
    /// Matching blocks share working values in program order, so later effects can read and override earlier
    /// ones. The intervening block for another field changes neither values nor effects.
    /// </summary>
    [Fact]
    public void EveryMatchingBlockRunsInProgramOrder()
    {
        string program = Lines(
            "Field T",
            "After",
            "ENABLE FirstHint OptionsPanel",
            "ASSIGN FlowStage = \"ready\"",
            "CLEAR OldNote",
            "ASSIGN DraftNote = \"temporary\"",
            "End-After",
            "End-Field",
            "Field U",
            "After",
            "ASSIGN FlowStage = \"blocked\"",
            "ASSIGN OldNote = \"restored\"",
            "ENABLE UnusedHint",
            "End-After",
            "End-Field",
            "Field t",
            "After",
            "IF FLOWSTAGE = \"ready\" AND OLDNOTE = (.) THEN",
            "    ENABLE NextHint",
            "    DISABLE OPTIONSPANEL",
            "    ASSIGN StageCopy = flowstage",
            "    CLEAR DraftNote",
            "END-IF",
            "End-After",
            "End-Field");

        FieldEventResponse response = RunProgram(
            program,
            "FieldAfter",
            "T",
            ("T", null),
            ("U", null),
            ("FirstHint", null),
            ("NextHint", null),
            ("OptionsPanel", null),
            ("UnusedHint", null),
            ("FlowStage", "idle"),
            ("OldNote", "original"),
            ("DraftNote", null),
            ("StageCopy", "previous"));

        Assert.Equal(new[] { "FirstHint", "NextHint" }, response.Enabled);
        Assert.Equal(new[] { "OptionsPanel" }, response.Disabled);
        Assert.Equal(new[] { "OldNote", "DraftNote" }, response.Cleared);
        Assert.Equal(new[] { "FlowStage", "StageCopy" }, response.Assigned.Keys);
        Assert.Equal("ready", Assert.IsType<string>(response.Assigned["FlowStage"]));
        Assert.Equal("ready", Assert.IsType<string>(response.Assigned["StageCopy"]));
        Assert.Empty(response.Dialogs);
        Assert.Empty(response.Diagnostics);
    }

    /// <summary>
    /// An event with no matching section (another field, a missing section, an empty section, or a null, blank or
    /// comment-only program) returns every array and the assignments empty.
    /// </summary>
    [Theory]
    [InlineData("Field T\nAfter\nENABLE A\nEnd-After\nEnd-Field", "FieldAfter", "U")]
    [InlineData("Field T\nAfter\nENABLE A\nEnd-After\nEnd-Field", "FieldClick", "T")]
    [InlineData("Field T\nAfter\nEnd-After\nEnd-Field", "FieldAfter", "T")]
    [InlineData(null, "FieldAfter", "T")]
    [InlineData("  \n\t ", "FieldBefore", "T")]
    [InlineData("// no blocks", "FieldClick", "T")]
    public void EventWithoutAMatchingSectionHasNoEffects(string? program, string eventName, string fieldName)
    {
        FieldEventResponse response = RunProgram(program, eventName, fieldName, ("A", null), ("T", null));

        Assert.Empty(response.Enabled);
        Assert.Empty(response.Disabled);
        Assert.Empty(response.Cleared);
        Assert.Empty(response.Assigned);
        Assert.Empty(response.Dialogs);
        Assert.Empty(response.Diagnostics);
    }

    /// <summary>An unknown section keyword is a caller error, even if the program has no sections.</summary>
    [Fact]
    public void DirectRunRejectsAnUnknownSectionKeyword()
    {
        ArgumentException exception = Assert.Throws<ArgumentException>(
            "eventKeyword",
            () => Evaluator.Run(ParsedProgram.Empty, FormName, "Unknown", EventField, ToRecord([])));

        Assert.StartsWith(
            "The event keyword must be Before, After or Click.", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>Every invalid wire event paired with absent, blank and runnable programs.</summary>
    public static TheoryData<string, string?> InvalidWireEventCalls
    {
        get
        {
            string[] events = ["FieldChange", "fieldafter", "FIELDCLICK", " FieldAfter", "FieldBefore ", "", " \t"];
            var cases = new TheoryData<string, string?>();
            foreach (string eventName in events)
            {
                cases.Add(eventName, null);
                cases.Add(eventName, string.Empty);
                cases.Add(eventName, " \n\t ");
                cases.Add(eventName, ThreeSectionProgram);
            }

            return cases;
        }
    }

    /// <summary>The facade rejects invalid wire events before returning for an absent or blank program.</summary>
    [Theory]
    [MemberData(nameof(InvalidWireEventCalls))]
    public void FacadeRunRejectsInvalidWireEvents(string eventName, string? program)
    {
        ICheckCodeInterpreter interpreter = new CheckCodeInterpreter();
        Dictionary<string, object?> record = ToRecord([("A", null), ("B", null), ("C", null), (EventField, null)]);

        ArgumentException exception = Assert.Throws<ArgumentException>(
            "eventName", () => interpreter.Run(FormName, program, eventName, EventField, record));

        Assert.StartsWith(
            "The event name must be exactly FieldBefore, FieldAfter or FieldClick.",
            exception.Message,
            StringComparison.Ordinal);
    }

    /// <summary>The facade validates every required argument even when there is no program to run.</summary>
    [Theory]
    [InlineData("formName")]
    [InlineData("eventName")]
    [InlineData("fieldName")]
    [InlineData("values")]
    public void FacadeRunRejectsNullRequiredArguments(string parameterName)
    {
        ICheckCodeInterpreter interpreter = new CheckCodeInterpreter();

        Assert.Throws<ArgumentNullException>(parameterName, () => interpreter.Run(
            parameterName == "formName" ? null! : FormName,
            null,
            parameterName == "eventName" ? null! : "FieldAfter",
            parameterName == "fieldName" ? null! : EventField,
            parameterName == "values" ? null! : ToRecord([(EventField, null)])));
    }

    /// <summary>Analysis requires a form name even when the program is absent.</summary>
    [Fact]
    public void FacadeAnalyzeRejectsANullFormName()
    {
        ICheckCodeInterpreter interpreter = new CheckCodeInterpreter();

        Assert.Throws<ArgumentNullException>("formName", () => interpreter.Analyze(null!, null));
    }

    /// <summary>
    /// Runs <paramref name="body"/> as the <c>After</c> section of <c>Field T</c> for <c>FieldAfter</c> on
    /// <c>T</c>, over a record holding <paramref name="values"/> and <c>T</c> (null) when they do not name it.
    /// </summary>
    private static FieldEventResponse Run(string body, params (string Name, object? Value)[] values)
    {
        Dictionary<string, object?> record = ToRecord(values);
        if (!record.Keys.Any(key => string.Equals(key, EventField, StringComparison.OrdinalIgnoreCase)))
        {
            record.Add(EventField, null);
        }

        return new CheckCodeInterpreter().Run(FormName, Wrap(body), "FieldAfter", EventField, record);
    }

    // Exercise the same nesting even when the public interpreter rejects the program on length alone.
    private static FieldEventResponse RunDeepProgram(string body, params (string Name, object? Value)[] values)
    {
        string program = Wrap(body);
        if (!CheckCodeLimits.IsTooLong(program))
        {
            return Run(body, values);
        }

        var record = ToRecord(values);
        record.TryAdd(EventField, null);
        return Evaluator.Run(Parser.Parse(program), FormName, "After", EventField, record);
    }

    /// <summary>Runs <paramref name="program"/> for one event over a record of <paramref name="values"/>.</summary>
    private static FieldEventResponse RunProgram(
        string? program,
        string eventName,
        string fieldName,
        params (string Name, object? Value)[] values) =>
        new CheckCodeInterpreter().Run(FormName, program, eventName, fieldName, ToRecord(values));

    // Ordinal keys, so every case-insensitive match is the evaluator's own.
    private static Dictionary<string, object?> ToRecord((string Name, object? Value)[] values)
    {
        var record = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach ((string name, object? value) in values)
        {
            record.Add(name, value);
        }

        return record;
    }

    private static string Wrap(string body) => Lines("Field " + EventField, "After", body, "End-After", "End-Field");

    private static string Lines(params string[] lines) => string.Join("\n", lines);

    private static int BodyLine(int line) => line + BodyLineOffset;

    private sealed class NumericTargetRecord(Dictionary<string, object?> record)
        : Dictionary<string, object?>(record, record.Comparer), IAssignmentTargetCheck
    {
        public bool Accepts(string field, object? value) => field == "X" && value is null or double;
    }

    private static void AssertDiagnostic(Diagnostic diagnostic, DiagnosticSeverity severity, int line, string command)
    {
        Assert.Equal(severity, diagnostic.Severity);
        Assert.Equal(FormName, diagnostic.Form);
        Assert.Equal<int?>(line, diagnostic.Line);
        Assert.Equal(command, diagnostic.Command);
        Assert.False(string.IsNullOrWhiteSpace(diagnostic.Message));
    }

    /// <summary>
    /// Runs <paramref name="action"/> with <paramref name="cultureName"/> as the current culture and UI culture of
    /// the test thread, restoring both afterwards.
    /// </summary>
    private static void InCulture(string cultureName, Action action)
    {
        CultureInfo originalCulture = CultureInfo.CurrentCulture;
        CultureInfo originalUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo culture = CultureInfo.GetCultureInfo(cultureName);
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = culture;
            action();
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }
}
