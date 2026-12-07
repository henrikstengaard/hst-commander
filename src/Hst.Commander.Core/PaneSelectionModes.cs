using Hst.Commander.Abstractions;

namespace Hst.Commander.Core;

/// <summary>
///     Selection modes of the panes chosen in the settings (Mouse selection), shared by the front-ends: the built-in
///     <see cref="Standard" /> mode followed by those of the plugins (<see cref="IPlugin.SelectionModes" />), e.g. the
///     Directory Opus 4 mode. See docs/file-operations.md (Marking with the mouse).
/// </summary>
public static class PaneSelectionModes
{
    public const string StandardId = "Standard";

    /// <summary>A click moves the cursor, Ctrl+click toggles the mark, and entries can be dragged.</summary>
    public static PaneSelectionMode Standard { get; } = new(StandardId, "Standard")
    {
        Description = "Ctrl+click to mark; drag and drop"
    };

    /// <summary>The standard mode followed by those of the plugins, in plugin order.</summary>
    public static IReadOnlyList<PaneSelectionMode> All => [Standard, ..VolumeProviders.SelectionModes];

    /// <summary>The mode with an id, <see cref="Standard" /> for null or an unknown id, e.g. of a plugin that isn't loaded.</summary>
    public static PaneSelectionMode Find(string? id) =>
        All.FirstOrDefault(mode => mode.Id.Equals(id, StringComparison.Ordinal)) ?? Standard;
}
