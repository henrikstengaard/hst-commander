namespace Hst.Commander.Abstractions;

/// <summary>
/// How the mouse marks entries in the panes, chosen by the user in the settings (Mouse selection) after the built-in
/// standard mode, where Ctrl+click toggles the mark of an entry and entries can be dragged. A plugin adds a mode with
/// <see cref="IPlugin.SelectionModes" />, e.g. the Directory Opus 4 mode. Added in plugin API 1.7.
/// </summary>
/// <param name="Id">Identifier of the mode stored in the settings, unique and never changed, e.g. "DirectoryOpus4".</param>
/// <param name="Name">Name shown when choosing the mode, e.g. "Directory Opus 4".</param>
public sealed record PaneSelectionMode(string Id, string Name)
{
    /// <summary>
    /// True when a left click toggles the mark of an entry and holding the left button down while moving over entries
    /// marks or unmarks them all, like the first entry clicked. Entries can't be dragged to the other pane or out of
    /// Hst Commander then. False for the standard behavior: a click moves the cursor and Ctrl+click toggles the mark.
    /// </summary>
    public bool ClickMarks { get; init; }

    /// <summary>Short description shown below the choice in the settings, null for none.</summary>
    public string? Description { get; init; }
}
