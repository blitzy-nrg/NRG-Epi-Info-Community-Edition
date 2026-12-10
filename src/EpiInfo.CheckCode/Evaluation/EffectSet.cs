using System.Collections.ObjectModel;
using EpiInfo.Domain.Contracts;

namespace EpiInfo.CheckCode.Evaluation;

/// <summary>
/// Collects the field-state changes of one field-event run and turns them into a <see cref="FieldEventResponse"/>.
/// </summary>
/// <remarks>
/// <para>
/// Field names are matched ignoring case; an entry keeps the casing it was added with while it remains in its list, and
/// a name added again after removal takes the casing supplied then (the evaluator supplies the stored casing of the
/// values key). A field is in at most one of the enabled and disabled lists, and in at most one of the cleared list and
/// the assignments: the later statement wins. A name that is already present keeps its position, and a name added again
/// after its removal goes to the end, so each list keeps the first-occurrence order of its remaining members.
/// </para>
/// <para>
/// An instance belongs to one evaluation and is not thread-safe. The evaluator creates a new one for every run and
/// never shares or caches it.
/// </para>
/// </remarks>
public sealed class EffectSet
{
    private readonly OrderedFields enabled;
    private readonly OrderedFields disabled;
    private readonly OrderedFields cleared;

    // Assignments also use linked entries so CLEAR can remove a field without shifting the remaining entries.
    private readonly OrderedFields assigned;

    private readonly List<DialogMessage> dialogs;

    /// <summary>Creates an empty set: no field enabled, disabled, cleared or assigned, and no dialog.</summary>
    public EffectSet()
    {
        enabled = new OrderedFields();
        disabled = new OrderedFields();
        cleared = new OrderedFields();
        assigned = new OrderedFields();
        dialogs = [];
    }

    /// <summary>Records <c>ENABLE</c> of <paramref name="field"/>, which leaves the disabled list.</summary>
    /// <param name="field">The field name in stored casing.</param>
    /// <exception cref="ArgumentNullException"><paramref name="field"/> is null.</exception>
    public void Enable(string field)
    {
        ArgumentNullException.ThrowIfNull(field);
        disabled.Remove(field);
        enabled.AddOrUpdate(field);
    }

    /// <summary>Records <c>DISABLE</c> of <paramref name="field"/>, which leaves the enabled list.</summary>
    /// <param name="field">The field name in stored casing.</param>
    /// <exception cref="ArgumentNullException"><paramref name="field"/> is null.</exception>
    public void Disable(string field)
    {
        ArgumentNullException.ThrowIfNull(field);
        enabled.Remove(field);
        disabled.AddOrUpdate(field);
    }

    /// <summary>Records <c>CLEAR</c> of <paramref name="field"/>, which drops any earlier assignment to it.</summary>
    /// <param name="field">The field name in stored casing.</param>
    /// <exception cref="ArgumentNullException"><paramref name="field"/> is null.</exception>
    public void Clear(string field)
    {
        ArgumentNullException.ThrowIfNull(field);
        assigned.Remove(field);
        cleared.AddOrUpdate(field);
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
        assigned.AddOrUpdate(field, value);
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
            new OrderedDictionary<string, object?>(assigned.Entries, StringComparer.OrdinalIgnoreCase));

        return new FieldEventResponse(
            enabled.CopyNames(),
            disabled.CopyNames(),
            cleared.CopyNames(),
            assignments,
            dialogs.ToArray(),
            diagnostics.ToArray());
    }

    /// <summary>Distinct field names in first-occurrence order, with values used only for assignments.</summary>
    /// <remarks>
    /// The dictionary indexes linked entries by name for amortized O(1) lookup, addition, and removal.
    /// </remarks>
    private sealed class OrderedFields
    {
        private readonly Dictionary<string, LinkedListNode<KeyValuePair<string, object?>>> nodes =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly LinkedList<KeyValuePair<string, object?>> entries = new();

        /// <summary>Enumerates the entries in their current order.</summary>
        public IEnumerable<KeyValuePair<string, object?>> Entries => entries;

        /// <summary>Appends a new name or updates its value in place, preserving its original casing.</summary>
        public void AddOrUpdate(string name, object? value = null)
        {
            if (nodes.TryGetValue(name, out var node))
            {
                node.Value = new KeyValuePair<string, object?>(node.Value.Key, value);
                return;
            }

            node = new LinkedListNode<KeyValuePair<string, object?>>(new KeyValuePair<string, object?>(name, value));
            nodes.Add(name, node);
            entries.AddLast(node);
        }

        public void Remove(string name)
        {
            if (nodes.Remove(name, out var node))
            {
                entries.Remove(node);
            }
        }

        /// <summary>Copies the names, in their current order, into a new array.</summary>
        public string[] CopyNames()
        {
            var names = new string[entries.Count];
            int index = 0;
            foreach (var entry in entries)
            {
                names[index++] = entry.Key;
            }

            return names;
        }
    }
}
