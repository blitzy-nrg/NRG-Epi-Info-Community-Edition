using System.Collections.ObjectModel;
using EpiInfo.Domain.Contracts;

namespace EpiInfo.CheckCode.Evaluation;

/// <summary>
/// Collects the field-state changes of one field-event run and turns them into a <see cref="FieldEventResponse"/>.
/// </summary>
/// <remarks>
/// <para>
/// Field names are matched ignoring case, and the first casing seen is the one kept. A field is in at most one of
/// the enabled and disabled lists, and in at most one of the cleared list and the assignments: the later statement
/// wins. A name that is already present keeps its position, and a name added again after its removal goes to the
/// end, so each list keeps the first-occurrence order of its remaining members.
/// </para>
/// <para>
/// An instance belongs to one evaluation and is not thread-safe. The evaluator creates a new one for every run and
/// never shares or caches it.
/// </para>
/// </remarks>
public sealed class EffectSet
{
    private readonly OrderedNames enabled;
    private readonly OrderedNames disabled;
    private readonly OrderedNames cleared;

    // OrderedDictionary rather than Dictionary: replacing a value keeps the key's position and first casing, and
    // enumeration order is guaranteed, which Dictionary does not document.
    private readonly OrderedDictionary<string, object?> assigned;

    private readonly List<DialogMessage> dialogs;

    /// <summary>Creates an empty set: no field enabled, disabled, cleared or assigned, and no dialog.</summary>
    public EffectSet()
    {
        enabled = new OrderedNames();
        disabled = new OrderedNames();
        cleared = new OrderedNames();
        assigned = new OrderedDictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        dialogs = [];
    }

    /// <summary>Records <c>ENABLE</c> of <paramref name="field"/>, which leaves the disabled list.</summary>
    /// <param name="field">The field name in stored casing.</param>
    /// <exception cref="ArgumentNullException"><paramref name="field"/> is null.</exception>
    public void Enable(string field)
    {
        ArgumentNullException.ThrowIfNull(field);
        disabled.Remove(field);
        enabled.Add(field);
    }

    /// <summary>Records <c>DISABLE</c> of <paramref name="field"/>, which leaves the enabled list.</summary>
    /// <param name="field">The field name in stored casing.</param>
    /// <exception cref="ArgumentNullException"><paramref name="field"/> is null.</exception>
    public void Disable(string field)
    {
        ArgumentNullException.ThrowIfNull(field);
        enabled.Remove(field);
        disabled.Add(field);
    }

    /// <summary>Records <c>CLEAR</c> of <paramref name="field"/>, which drops any earlier assignment to it.</summary>
    /// <param name="field">The field name in stored casing.</param>
    /// <exception cref="ArgumentNullException"><paramref name="field"/> is null.</exception>
    public void Clear(string field)
    {
        ArgumentNullException.ThrowIfNull(field);
        assigned.Remove(field);
        cleared.Add(field);
    }

    /// <summary>
    /// Records <c>ASSIGN</c> of <paramref name="value"/> to <paramref name="field"/>, which leaves the cleared list.
    /// A field assigned again keeps its position and takes the new value.
    /// </summary>
    /// <param name="field">The field name in stored casing.</param>
    /// <param name="value">
    /// The evaluated CLR value (<see cref="string"/>, <see cref="double"/>, <see cref="bool"/>, <see cref="short"/>,
    /// <see cref="DateTime"/>, <see cref="int"/>), or null for a missing value. It is kept as given; the API
    /// converts it to the field's JSON scalar.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="field"/> is null.</exception>
    public void Assign(string field, object? value)
    {
        ArgumentNullException.ThrowIfNull(field);
        cleared.Remove(field);
        assigned[field] = value;
    }

    /// <summary>Appends a <c>DIALOG</c> message. Dialogs keep execution order, and repeats are kept.</summary>
    /// <param name="message">The dialog text as written in the program.</param>
    /// <param name="title">The <c>TITLETEXT</c> value, or null when the program gives none.</param>
    /// <exception cref="ArgumentNullException"><paramref name="message"/> is null.</exception>
    public void AddDialog(string message, string? title)
    {
        ArgumentNullException.ThrowIfNull(message);
        dialogs.Add(new DialogMessage(message, title));
    }

    /// <summary>
    /// Builds the response from the effects recorded so far. Every collection is a new copy, so later calls on this
    /// set never change a response already returned.
    /// </summary>
    /// <param name="diagnostics">The diagnostics of the run, copied in the order given.</param>
    /// <returns>The response; with no effects every list and the assignments are empty, never null.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="diagnostics"/> is null.</exception>
    public FieldEventResponse ToResponse(IReadOnlyList<Diagnostic> diagnostics)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);

        // The read-only wrapper keeps the copy from being changed through a cast, as FieldEventResponse.Empty does.
        var assignments = new ReadOnlyDictionary<string, object?>(
            new OrderedDictionary<string, object?>(assigned, StringComparer.OrdinalIgnoreCase));

        return new FieldEventResponse(
            enabled.ToArray(),
            disabled.ToArray(),
            cleared.ToArray(),
            assignments,
            dialogs.ToArray(),
            diagnostics.ToArray());
    }

    /// <summary>Distinct names in first-occurrence order, matched ignoring case.</summary>
    /// <remarks>
    /// A linear search is enough: one event touches at most the fields of one form.
    /// </remarks>
    private sealed class OrderedNames
    {
        private readonly List<string> names = [];

        /// <summary>Appends <paramref name="name"/> unless it is present, in which case its position is kept.</summary>
        public void Add(string name)
        {
            if (IndexOf(name) < 0)
            {
                names.Add(name);
            }
        }

        /// <summary>Removes <paramref name="name"/> when it is present.</summary>
        public void Remove(string name)
        {
            int index = IndexOf(name);
            if (index >= 0)
            {
                names.RemoveAt(index);
            }
        }

        /// <summary>Copies the names, in their current order, into a new array.</summary>
        public string[] ToArray() => names.ToArray();

        private int IndexOf(string name) =>
            names.FindIndex(existing => string.Equals(existing, name, StringComparison.OrdinalIgnoreCase));
    }
}
