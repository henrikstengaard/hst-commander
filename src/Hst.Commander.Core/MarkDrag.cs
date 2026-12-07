using Hst.Commander.Abstractions;

namespace Hst.Commander.Core;

/// <summary>
///     Marking entries by holding down the left mouse button and moving over them, in a selection mode where a click
///     marks (<see cref="PaneSelectionMode.ClickMarks" />, e.g. Directory Opus 4), shared by the front-ends. Pressing on
///     an entry toggles its mark (<see cref="Start" />); the entries passed while dragging then get the same mark, all
///     those between the last entry and the one under the pointer, so moving fast doesn't skip any
///     (<see cref="MoveTo" />). The parent entry ".." is never marked.
/// </summary>
public sealed class MarkDrag
{
    private readonly NavigationContext _navigationContext;
    private readonly IReadOnlyList<IEntry> _entries;
    private int _index;

    private MarkDrag(NavigationContext navigationContext, IReadOnlyList<IEntry> entries, int index, bool marked)
    {
        _navigationContext = navigationContext;
        _entries = entries;
        _index = index;
        Marked = marked;
    }

    /// <summary>True when the entries passed are marked, false when they are unmarked.</summary>
    public bool Marked { get; }

    /// <summary>Index of the last entry passed, e.g. to go on from it when the pointer leaves the entries.</summary>
    public int Index => _index;

    /// <summary>
    ///     Starts marking at the entry at an index of the pane's entries (in the order shown), toggling its mark. A
    ///     drag started on ".." marks the entries passed.
    /// </summary>
    public static MarkDrag Start(NavigationContext navigationContext, IReadOnlyList<IEntry> entries, int index)
    {
        ArgumentNullException.ThrowIfNull(navigationContext);
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, entries.Count);

        var entry = entries[index];
        var marked = entry.Name.Equals(Paths.Parent, StringComparison.Ordinal) ||
                     navigationContext.ToggleMark(entry);
        return new MarkDrag(navigationContext, entries, index, marked);
    }

    /// <summary>
    ///     Gives the entries from the last entry passed to the entry at an index (clamped to the entries) the mark of
    ///     the drag. Returns the entries whose mark changed, so the front-ends only update those.
    /// </summary>
    public IReadOnlyList<IEntry> MoveTo(int index)
    {
        if (_entries.Count == 0)
        {
            return [];
        }

        index = Math.Clamp(index, 0, _entries.Count - 1);
        var changed = new List<IEntry>();
        var step = index >= _index ? 1 : -1;
        for (var i = _index; i != index + step; i += step)
        {
            if (_navigationContext.SetMark(_entries[i], Marked))
            {
                changed.Add(_entries[i]);
            }
        }

        _index = index;
        return changed;
    }
}
