using Hst.Commander.Abstractions;

namespace Hst.Commander.Plugins.DirectoryOpus;

/// <summary>
/// Plugin adding the Directory Opus 4 theme: the colors of Directory Opus 4 on the Amiga, a bank of buttons in columns
/// the user can change in the settings, parent buttons at the outer side of the panes, and the Directory Opus 4
/// selection mode of the panes, where a click marks entries. Included with Hst Commander
/// by default.
/// </summary>
public class DirectoryOpusPlugin : IPlugin
{
    private readonly DirectoryOpus4Theme _theme = new();

    public string Name => "DirectoryOpus";

    public IEnumerable<ITheme> Themes => [_theme];

    /// <summary>
    /// The Directory Opus 4 selection mode: like Directory Opus 4, a click marks or unmarks an entry and holding the
    /// button down while moving marks or unmarks all entries passed, so entries aren't dragged.
    /// </summary>
    public IEnumerable<PaneSelectionMode> SelectionModes =>
    [
        new("DirectoryOpus4", "Directory Opus 4")
        {
            ClickMarks = true,
            Description = "click or drag to mark; no drag and drop"
        }
    ];

    public void Initialize(IPluginHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        _theme.Directory = host.GetPluginDirectory(Name);
    }
}
