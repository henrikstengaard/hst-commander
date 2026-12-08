namespace Hst.Commander.Abstractions;

/// <summary>
/// Interface for a plugin extending Hst Commander with volume providers, file volume providers, volume creators, icon
/// providers, navigation modes, image providers, properties tabs and themes. A plugin only implements the members of
/// what it adds; the others default to none.
/// </summary>
public interface IPlugin
{
    /// <summary>
    /// Name of the plugin, e.g. "Zip".
    /// </summary>
    string Name { get; }

    /// <summary>
    /// Volume providers listed when choosing what a pane shows (Alt+F1/Alt+F2), after the built-in ones.
    /// </summary>
    IEnumerable<IVolumeProvider> VolumeProviders => [];

    /// <summary>
    /// File volume providers registering files that open as volumes, e.g. zip archives, asked after the built-in ones.
    /// </summary>
    IEnumerable<IFileVolumeProvider> FileVolumeProviders => [];

    /// <summary>
    /// Volume creators creating new volumes as files, e.g. an empty Amiga disk file, listed in the create dialog (F9)
    /// in plugin order. A plugin can create several kinds of volumes.
    /// </summary>
    IEnumerable<IVolumeCreator> VolumeCreators => [];

    /// <summary>
    /// Icon providers reading icons from icon files next to entries, e.g. Amiga .info files, shown left of the entry
    /// names in the GUI. Asked in plugin order; the first provider with an icon file listed for an entry is used.
    /// </summary>
    IEnumerable<IIconProvider> IconProviders => [];

    /// <summary>
    /// Navigation modes added to the panes of the GUI after the built-in list and thumbnail modes, e.g. the Amiga
    /// Workbench showing icons at their positions.
    /// </summary>
    IEnumerable<INavigationMode> NavigationModes => [];

    /// <summary>
    /// Image providers reading the images of files viewed with F3, e.g. Amiga icons and IFF ILBM pictures. Asked in
    /// plugin order before the built-in ones (standard image formats and Windows icon files); the first provider
    /// reading images from a file is used.
    /// </summary>
    IEnumerable<IImageProvider> ImageProviders => [];

    /// <summary>
    /// Properties tab providers adding tabs to the properties dialog of a single entry, e.g. the comment and the
    /// tooltypes of Amiga entries, after the General tab in plugin order.
    /// </summary>
    IEnumerable<IPropertiesTabProvider> PropertiesTabProviders => [];

    /// <summary>
    /// Themes listed in the settings after the built-in themes, e.g. Directory Opus 4 with its colors and buttons.
    /// </summary>
    IEnumerable<ITheme> Themes => [];

    /// <summary>
    /// Columns the user can add to the panes in the settings after the built-in ones, e.g. the Amiga protection bits.
    /// Added in plugin API 1.4.
    /// </summary>
    IEnumerable<IEntryColumn> EntryColumns => [];

    /// <summary>
    /// Selection modes of the panes the user can choose in the settings after the standard one, e.g. the Directory Opus
    /// 4 mode where a click marks entries. Added in plugin API 1.7.
    /// </summary>
    IEnumerable<PaneSelectionMode> SelectionModes => [];

    /// <summary>
    /// Notices of the third-party components the plugin uses, e.g. their copyright notices and licenses, shown in the
    /// Licenses section of the About dialog while the plugin is loaded, as some licenses require (e.g. the LGPL).
    /// Defaults to null (none).
    /// </summary>
    string? ThirdPartyNotices => null;

    /// <summary>
    /// Called once by Hst Commander when the plugin is loaded, before it is used, with the services of Hst Commander,
    /// e.g. to open partitions with the file volume providers of other plugins. Defaults to doing nothing.
    /// </summary>
    void Initialize(IPluginHost host)
    {
    }
}
