using Hst.Commander.Core.Volumes;
using Hst.Commander.Abstractions;

namespace Hst.Commander.Core;

/// <summary>
///     Volume providers listed when choosing what a pane shows (Alt+F1/Alt+F2), the local volume provider first, and file
///     volume providers opening files as volumes, the built-in ones first followed by those of the <see cref="Plugins" />,
///     the volume creators of the plugins creating new volumes as files, the icon providers and the navigation modes of the
///     plugins, the image providers of the viewer, those of the plugins first followed by the built-in ones, and the
///     properties tab providers of the plugins.
/// </summary>
public static class VolumeProviders
{
    // the lists are created again when the plugins change, i.e. after plugins are loaded at startup
    private static Lists? _lists;

    public static IVolumeProvider Local { get; } = new LocalVolumeProvider();

    public static IFileVolumeProvider Iso9660 { get; } = new Iso9660FileVolumeProvider();

    /// <summary>Built-in image provider of Windows icon files (.ico).</summary>
    public static IImageProvider WindowsIcons { get; } = new WindowsIconImageProvider();

    /// <summary>Built-in image provider of the standard image formats (PNG, JPEG, GIF, BMP, WebP).</summary>
    public static IImageProvider StandardImages { get; } = new StandardImageProvider();

    public static IReadOnlyList<IVolumeProvider> All => GetLists().All;

    /// <summary>
    ///     File volume providers asked in order whether an opened file is a volume, e.g. an ISO image or a zip archive.
    /// </summary>
    public static IReadOnlyList<IFileVolumeProvider> Files => GetLists().Files;

    /// <summary>
    ///     Volume creators listed in the create dialog (F9): those of the plugins (<see cref="IPlugin.VolumeCreators" />),
    ///     in plugin order.
    /// </summary>
    public static IReadOnlyList<IVolumeCreator> Creators => GetLists().Creators;

    /// <summary>
    ///     Icon providers reading icons from icon files next to entries, e.g. Amiga .info files, in plugin order.
    /// </summary>
    public static IReadOnlyList<IIconProvider> Icons => GetLists().Icons;

    /// <summary>
    ///     Navigation modes of the plugins added to the GUI panes after the built-in list and thumbnail modes, e.g. the
    ///     Amiga Workbench, in plugin order.
    /// </summary>
    public static IReadOnlyList<INavigationMode> NavigationModes => GetLists().NavigationModes;

    /// <summary>
    ///     Image providers asked in order for the images of a file viewed with F3: those of the plugins first (e.g.
    ///     Amiga icons, which can be PNG files), then the built-in Windows icons and standard image formats.
    /// </summary>
    public static IReadOnlyList<IImageProvider> Images => GetLists().Images;

    /// <summary>
    ///     Properties tab providers of the plugins adding tabs to the properties dialog, e.g. the comment and tooltypes
    ///     of Amiga entries, in plugin order.
    /// </summary>
    public static IReadOnlyList<IPropertiesTabProvider> PropertiesTabs => GetLists().PropertiesTabs;

    /// <summary>
    ///     Columns of the plugins the user can add to the panes, e.g. the Amiga protection bits, in plugin order (see
    ///     <see cref="Core.EntryColumns" />).
    /// </summary>
    public static IReadOnlyList<IEntryColumn> EntryColumns => GetLists().EntryColumns;

    /// <summary>
    ///     Selection modes of the plugins the user can choose for the panes, e.g. Directory Opus 4, in plugin order (see
    ///     <see cref="PaneSelectionModes" />).
    /// </summary>
    public static IReadOnlyList<PaneSelectionMode> SelectionModes => GetLists().SelectionModes;

    private static Lists GetLists()
    {
        var plugins = Plugins.All;
        if (_lists is { } lists && ReferenceEquals(lists.Plugins, plugins))
        {
            return lists;
        }

        lists = new Lists(plugins,
            [Local, ..plugins.SelectMany(plugin => plugin.VolumeProviders)],
            [Iso9660, ..plugins.SelectMany(plugin => plugin.FileVolumeProviders)],
            [..plugins.SelectMany(plugin => plugin.VolumeCreators)],
            [..plugins.SelectMany(plugin => plugin.IconProviders)],
            [..plugins.SelectMany(plugin => plugin.NavigationModes)],
            [..plugins.SelectMany(plugin => plugin.ImageProviders), WindowsIcons, StandardImages],
            [..plugins.SelectMany(plugin => plugin.PropertiesTabProviders)],
            [..plugins.SelectMany(plugin => plugin.EntryColumns)],
            [..plugins.SelectMany(plugin => plugin.SelectionModes)]);
        _lists = lists;
        return lists;
    }

    private sealed record Lists(
        IReadOnlyList<IPlugin> Plugins,
        IReadOnlyList<IVolumeProvider> All,
        IReadOnlyList<IFileVolumeProvider> Files,
        IReadOnlyList<IVolumeCreator> Creators,
        IReadOnlyList<IIconProvider> Icons,
        IReadOnlyList<INavigationMode> NavigationModes,
        IReadOnlyList<IImageProvider> Images,
        IReadOnlyList<IPropertiesTabProvider> PropertiesTabs,
        IReadOnlyList<IEntryColumn> EntryColumns,
        IReadOnlyList<PaneSelectionMode> SelectionModes);
}
