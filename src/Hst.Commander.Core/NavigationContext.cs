using System.Runtime.ExceptionServices;
using Hst.Commander.Core.Volumes;
using Hst.Commander.Abstractions;

namespace Hst.Commander.Core;

public sealed class NavigationContext : IDisposable
{
    private IVolumeProvider _volumeProvider;
    private IVolume _rootVolume;
    private NestedVolume _nestedVolume;
    private readonly Stack<OpenedImage> _images = new();

    private readonly Dictionary<string, IEntry> _markedEntries = new(StringComparer.Ordinal);

    /// <summary>Sizes of directories calculated with Space by name, null while calculating, see <see cref="CalculateDirectorySizeAsync" />.</summary>
    private readonly Dictionary<string, long?> _directorySizes = new(StringComparer.Ordinal);
    private CancellationTokenSource _directorySizeCancellation = new();
    private IReadOnlyList<IEntry> _listedEntries = [];
    private readonly PaneColumnContext _columnContext;
    private readonly HashSet<string> _executableNames = new(StringComparer.Ordinal);
    private readonly HashSet<string> _volumeFileNames = new(StringComparer.Ordinal);
    private readonly Action<string> _startFile;
    private readonly IReadOnlyList<IFileVolumeProvider> _fileVolumeProviders;
    private readonly IReadOnlyList<IIconProvider> _iconProviders;
    private readonly Dictionary<string, IconFile> _iconFiles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<VolumeIconFile>> _volumeIconFiles = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _iconLocationLock = new(1, 1);
    private Task<VolumeLocation>? _iconLocation;
    private string? _newEntryName;

    /// <summary>True for a context made by <see cref="CaptureLocation" />, whose volumes can't be read.</summary>
    private bool _isCaptured;

    private bool _selectFirstEntry;

    /// <summary>Connection the volume provider was connected with, see <see cref="ConnectedLocation" />.</summary>
    private LocationConnection? _connectedLocation;

    /// <summary>Space of the current volume read when listing, shown by <see cref="DiskSpace" />.</summary>
    private VolumeSpace? _volumeSpace;

    /// <param name="initialPath">Local directory to start in, empty for the drive list.</param>
    /// <param name="startFile">
    ///     Starts a local file opened with <see cref="OpenEntryAsync" />, given its full path. Defaults to starting it
    ///     with the shell, which executes programs and opens other files with their associated application.
    /// </param>
    /// <param name="fileVolumeProviders">
    ///     File volume providers asked in order whether a file opened with <see cref="OpenEntryAsync" /> is browsed as a
    ///     volume (an image), e.g. an ISO image or a zip archive. Defaults to <see cref="VolumeProviders.Files" />.
    /// </param>
    /// <param name="iconProviders">
    ///     Icon providers reading icons from icon files next to the listed entries, e.g. Amiga .info files (see
    ///     <see cref="GetIconFile" />). Defaults to <see cref="VolumeProviders.Icons" />.
    /// </param>
    public NavigationContext(string initialPath, Action<string>? startFile = null,
        IReadOnlyList<IFileVolumeProvider>? fileVolumeProviders = null,
        IReadOnlyList<IIconProvider>? iconProviders = null)
    {
        _columnContext = new PaneColumnContext(this);
        _startFile = startFile ?? FileStarter.StartWithShell;
        _fileVolumeProviders = fileVolumeProviders ?? VolumeProviders.Files;
        _iconProviders = iconProviders ?? VolumeProviders.Icons;
        _volumeProvider = VolumeProviders.Local;
        _rootVolume = new LocalVolume(initialPath);
        _nestedVolume = new NestedVolume(_rootVolume);
    }

    /// <summary>Volume provider of the volume shown, changed with <see cref="ChangeVolumeProviderAsync" />.</summary>
    public IVolumeProvider VolumeProvider => _volumeProvider;

    /// <summary>
    ///     True when listed files are read in the background, to detect volume files and read icons from icon files and
    ///     files: false when the root volume provider doesn't read them (<see cref="IVolumeProvider.ReadListedFiles" />,
    ///     e.g. FTP servers allowing one connection per user), also inside images opened from it.
    /// </summary>
    public bool ReadsListedFiles => _volumeProvider.ReadListedFiles;

    /// <summary>
    ///     Shows a new volume from a volume provider at its root, e.g. chosen with Alt+F1/Alt+F2. Images opened in the
    ///     current volume are closed and marks are cleared.
    /// </summary>
    public async Task ChangeVolumeProviderAsync(IVolumeProvider volumeProvider,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(volumeProvider);

        SetRootVolume(volumeProvider, await volumeProvider.CreateVolume(cancellationToken));
    }

    /// <summary>
    ///     Shows a new volume of a volume provider connected to a location (see
    ///     <see cref="ILocationVolumeProvider.Connect" /> and <see cref="VolumeConnector" />) at its path components,
    ///     e.g. the share of an SMB server. The location is unchanged when the path can't be opened. Images opened in
    ///     the current volume are closed and marks are cleared.
    /// </summary>
    public async Task ChangeVolumeProviderAsync(VolumeConnection connection,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);

        var volume = await connection.VolumeProvider.CreateVolume(cancellationToken);
        try
        {
            if (connection.PathComponents.Count > 0)
            {
                await volume.ChangeDirectory([Paths.Root, ..connection.PathComponents], cancellationToken);
            }
        }
        catch
        {
            (volume as IDisposable)?.Dispose();
            throw;
        }

        SetRootVolume(connection.VolumeProvider, volume);
    }

    /// <summary>
    ///     Shows a new volume of a volume provider connected to a location by <see cref="VolumeConnector" /> (e.g. the
    ///     share of an SMB server) like <see cref="ChangeVolumeProviderAsync(VolumeConnection, CancellationToken)" />,
    ///     remembering the connection (see <see cref="ConnectedLocation" />), e.g. to bookmark the location. With a
    ///     <paramref name="path" />, changes to it in the connected volumes like
    ///     <see cref="ChangeLocationAsync(string, CancellationToken)" />, e.g. "\\server\share\disk.adf\dir" of a
    ///     bookmark. The location is unchanged when the connection or the path can't be opened.
    /// </summary>
    public async Task ChangeVolumeProviderAsync(LocationConnection connection, string? path = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);

        var context = CreateChildContext(string.Empty);
        try
        {
            await context.ChangeVolumeProviderAsync(connection.Connection, cancellationToken);
            context._connectedLocation = connection;
            if (path != null)
            {
                await context.ChangeLocationAsync(path, cancellationToken);
            }
        }
        catch
        {
            context.Dispose();
            throw;
        }

        Adopt(context);
    }

    /// <summary>
    ///     Connection the shown volume provider was connected with by <see cref="VolumeConnector" />, e.g. to an SMB
    ///     server with the user name and password entered; null for other volume providers.
    /// </summary>
    public LocationConnection? ConnectedLocation =>
        _connectedLocation is { } connection && connection.Connection.VolumeProvider == _volumeProvider
            ? connection
            : null;

    /// <summary>
    ///     Shows a new volume of a volume provider at a path in it, resolved like
    ///     <see cref="ChangeLocationAsync(string, CancellationToken)" />, e.g. a bookmarked location: a local path for
    ///     <see cref="VolumeProviders.Local" />, otherwise a path from the root of the provider's volumes, also going
    ///     into images. The location is unchanged when the path can't be opened.
    /// </summary>
    public async Task ChangeLocationAsync(IVolumeProvider volumeProvider, string path,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(volumeProvider);
        ArgumentNullException.ThrowIfNull(path);

        var context = CreateChildContext(string.Empty);
        try
        {
            if (volumeProvider != VolumeProviders.Local)
            {
                await context.ChangeVolumeProviderAsync(volumeProvider, cancellationToken);
            }

            await context.ChangeLocationAsync(path, cancellationToken);
        }
        catch
        {
            context.Dispose();
            throw;
        }

        Adopt(context);
    }

    /// <summary>
    ///     Bookmark of the current location with a description (see <see cref="BookmarkStore" />): the volume provider
    ///     and the current path, and for a volume provider connected to a location (e.g. SMB) the location to connect to
    ///     again, without images or credentials (e.g. "\\server\share\dir" of an image in it), the user name and the private key file.
    /// </summary>
    public Bookmark CreateBookmark(string description)
    {
        ArgumentNullException.ThrowIfNull(description);

        var id = Guid.NewGuid().ToString("N");
        description = description.Trim();
        if (_rootVolume is LocalVolume)
        {
            return new Bookmark(id, description, null, null, CurrentPath, null, false);
        }

        if (ConnectedLocation is not { } connection)
        {
            return new Bookmark(id, description, _volumeProvider.Name, null, CurrentPath, null, false);
        }

        // the directory of the root volume, outside images, e.g. "\\server\share\dir"
        var rootPathComponents = _rootVolume.CurrentPathComponents
            .Where(pathComponent => !pathComponent.Equals(Paths.Root, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var location = _volumeProvider.PathRoot is { Length: > 0 } pathRoot
            ? JoinPathRoot(pathRoot, rootPathComponents)
            : connection.Location;
        var userName = connection.Credentials is { UserName.Length: > 0 } credentials ? credentials.UserName : null;
        return new Bookmark(id, description, connection.LocationVolumeProvider.Name, location, CurrentPath, userName,
            false)
        {
            PrivateKeyFile = connection.Credentials?.PrivateKeyFile
        };
    }

    /// <summary>
    ///     Description suggested when bookmarking the current location: its last path component, e.g. "dir1" of
    ///     "c:\temp\dir1", or the current path of a root, e.g. "c:\".
    /// </summary>
    public string GetDefaultBookmarkDescription()
    {
        var currentPath = CurrentPath;
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(currentPath));
        return name.Length > 0 ? name : currentPath;
    }

    /// <summary>
    ///     New context with the same file volume providers, icon providers and settings, e.g. to change to a path that
    ///     is shown with <see cref="Adopt" /> only when it can be opened.
    /// </summary>
    private NavigationContext CreateChildContext(string initialPath) =>
        new(initialPath, _startFile, _fileVolumeProviders, _iconProviders)
        {
            TemporaryCopyLimit = TemporaryCopyLimit,
            ProgressIndicator = ProgressIndicator,
            EnterFileAction = EnterFileAction,
            DetectVolumeFiles = DetectVolumeFiles,
            UaeMetadata = UaeMetadata,
            _connectedLocation = _connectedLocation
        };

    /// <summary>
    ///     Opens a new context at the current location with the same providers and settings, e.g. to paste entries put
    ///     on the clipboard (<see cref="EntryClipboard" />) after this context has changed location. Images are opened
    ///     again, and a connected location (e.g. an SMB share) is connected again with its credentials.
    /// </summary>
    public async Task<NavigationContext> CloneAsync(CancellationToken cancellationToken = default)
    {
        var context = CreateChildContext(string.Empty);
        try
        {
            if (ConnectedLocation is { } connection)
            {
                await context.ChangeVolumeProviderAsync(connection, CurrentPath, cancellationToken);
            }
            else
            {
                await context.ChangeLocationAsync(_volumeProvider, CurrentPath, cancellationToken);
            }

            return context;
        }
        catch
        {
            context.Dispose();
            throw;
        }
    }

    /// <summary>
    ///     Context describing the current location with the same providers and settings, for a file operation that may
    ///     run after this context has changed location (see <see cref="FileOperationQueue" />). Nothing is opened, so an
    ///     operation waiting doesn't keep a connection or an image open: only <see cref="OpenLocationAsync" /> and the
    ///     operations using it (copying and moving) can be used, which open the location when they run. It needn't be
    ///     disposed.
    /// </summary>
    internal NavigationContext CaptureLocation()
    {
        var context = CreateChildContext(LocalPath ?? string.Empty);
        context._isCaptured = true;
        context._volumeProvider = _volumeProvider;
        if (_rootVolume is not LocalVolume)
        {
            context._rootVolume = new CapturedVolume(_rootVolume.Name, _rootVolume.CurrentPathComponents.ToList());
            context._nestedVolume = new NestedVolume(context._rootVolume);
        }

        foreach (var image in _images.Reverse())
        {
            var volume = new CapturedVolume(image.Volume.Name, image.Volume.CurrentPathComponents.ToList());
            context._nestedVolume.PushVolume(
                new EntryVolumeProvider(new Entry(image.Name, EntryType.Item), volume));
            context._images.Push(new OpenedImage(image.FileVolumeProvider, image.Name, image.ParentPathComponents,
                volume, null, image.SharedId, image.IsWritable));
        }

        return context;
    }

    /// <summary>
    ///     Shows the location of another context, e.g. of the other pane (Ctrl+D), like <see cref="CloneAsync" />:
    ///     images are opened again and a connected location (e.g. an SMB share) is connected again with its
    ///     credentials. This context keeps its own settings. The location is unchanged when it can't be opened.
    /// </summary>
    public async Task ChangeLocationAsync(NavigationContext other, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(other);

        if (other.ConnectedLocation is { } connection)
        {
            await ChangeVolumeProviderAsync(connection, other.CurrentPath, cancellationToken);
        }
        else
        {
            await ChangeLocationAsync(other._volumeProvider, other.CurrentPath, cancellationToken);
        }
    }

    /// <summary>Shows the location of a context made by <see cref="CreateChildContext" />, taking its volumes.</summary>
    private void Adopt(NavigationContext context)
    {
        SetRootVolume(context._volumeProvider, context._rootVolume);
        _nestedVolume = context._nestedVolume;
        foreach (var image in context._images.Reverse())
        {
            _images.Push(image);
        }

        _connectedLocation = context._connectedLocation;
    }

    /// <summary>
    ///     Changes to a location entered by the user, e.g. in the location dialog (Ctrl+L). The location is unchanged
    ///     when the path fails or equals <see cref="CurrentPath" />. A path is resolved as:
    ///     <list type="bullet">
    ///         <item>empty or "Computer" (in a local volume): the local drive list;</item>
    ///         <item>a local directory, relative paths relative to the current local directory;</item>
    ///         <item>
    ///             a local path going into an image (a file opened as a volume), e.g. "c:\images\disk.iso\dir1" or
    ///             "c:\images\disk.iso\archive.zip\dir1";
    ///         </item>
    ///         <item>
    ///             otherwise, when another volume provider is shown, a path in its volume from the root, e.g. "dir1"
    ///             or the provider name for the root, also going into images, e.g. "PhysicalDrive2\mbr" of a
    ///             physical disk, or a path starting with its <see cref="IVolumeProvider.PathRoot" />, e.g.
    ///             "\\server\share\dir" of an SMB server.
    ///         </item>
    ///     </list>
    /// </summary>
    public async Task ChangeLocationAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);

        path = path.Trim();
        if (path.Equals(CurrentPath, StringComparison.Ordinal))
        {
            return;
        }

        var isLocal = _rootVolume is LocalVolume;
        if (path.Length == 0 || (isLocal && path.Equals("Computer", StringComparison.OrdinalIgnoreCase)))
        {
            SetRootVolume(VolumeProviders.Local, new LocalVolume(string.Empty));
            return;
        }

        if (!isLocal && GetPathInVolume(path) is { } pathInVolume)
        {
            await ChangeVolumeLocationAsync(pathInVolume, cancellationToken);
            return;
        }

        // a drive like "c:" is its root directory, not the current directory of the drive
        if (OperatingSystem.IsWindows() && path.Length == 2 && path[1] == ':')
        {
            path += Path.DirectorySeparatorChar;
        }

        var basePath = LocalPath;
        if (basePath == null && !Path.IsPathRooted(path))
        {
            throw new IOException($"Location '{path}' is not a full path");
        }

        await ChangeLocalLocationAsync(Path.GetFullPath(basePath == null ? path : Path.Combine(basePath, path)),
            cancellationToken);
    }

    /// <summary>
    ///     Changes to a path from the root of a new volume of the current (non-local) volume provider, where path
    ///     components are directories or images.
    /// </summary>
    private async Task ChangeVolumeLocationAsync(string path, CancellationToken cancellationToken)
    {
        var pathComponents = path.Equals(_volumeProvider.Name, StringComparison.OrdinalIgnoreCase)
            ? []
            : SplitPath(path);
        var volume = await _volumeProvider.CreateVolume(cancellationToken);
        var context = CreateChildContext(string.Empty);
        context.SetRootVolume(_volumeProvider, volume);
        await ChangeToPathAsync(context, pathComponents, path, cancellationToken);
    }

    /// <summary>
    ///     Path of a location in the volumes of the current (non-local) volume provider, null for a local path: a path
    ///     starting with <see cref="IVolumeProvider.PathRoot" />, e.g. "\\server\share" of an SMB server, without it,
    ///     or a path that isn't rooted.
    /// </summary>
    private string? GetPathInVolume(string path)
    {
        if (_volumeProvider.PathRoot is { Length: > 0 } pathRoot &&
            path.StartsWith(pathRoot, StringComparison.OrdinalIgnoreCase) &&
            (path.Length == pathRoot.Length || path[pathRoot.Length] is '\\' or '/'))
        {
            var rest = path[pathRoot.Length..].TrimStart('\\', '/');
            return rest.Length == 0 ? _volumeProvider.Name : rest;
        }

        return Path.IsPathRooted(path) ? null : path;
    }

    /// <summary>Changes to a local directory or a directory inside a local image.</summary>
    private async Task ChangeLocalLocationAsync(string fullPath, CancellationToken cancellationToken)
    {
        if (Directory.Exists(fullPath))
        {
            SetRootVolume(VolumeProviders.Local, new LocalVolume(fullPath));
            return;
        }

        // the closest existing file in the path must be an image, e.g. "c:\images\disk.iso" of
        // "c:\images\disk.iso\dir1"
        var imagePath = Path.TrimEndingDirectorySeparator(fullPath);
        while (imagePath != null && !File.Exists(imagePath) && !Directory.Exists(imagePath))
        {
            imagePath = Path.GetDirectoryName(imagePath);
        }

        if (imagePath == null || !File.Exists(imagePath) || Path.GetDirectoryName(imagePath) is not { } imageDirectory)
        {
            throw new IOException($"Location '{fullPath}' not found");
        }

        // the path is opened in a context of its own, so the location is unchanged when it fails. Path components
        // inside the image are directories or images, e.g. "archive.zip" of "c:\images\disk.iso\archive.zip\dir1",
        // detected regardless of their extension like opening them as volumes
        List<string> pathComponents =
        [
            Path.GetFileName(imagePath),
            ..SplitPath(Path.GetRelativePath(imagePath, fullPath)).Where(pathComponent => pathComponent != ".")
        ];
        var context = CreateChildContext(imageDirectory);
        await ChangeToPathAsync(context, pathComponents, fullPath, cancellationToken);
    }

    /// <summary>
    ///     Changes a new context to path components that are directories or images and then shows its location. The
    ///     context is disposed when a path component isn't found, leaving this location unchanged.
    /// </summary>
    private async Task ChangeToPathAsync(NavigationContext context, IEnumerable<string> pathComponents,
        string location, CancellationToken cancellationToken)
    {
        try
        {
            foreach (var pathComponent in pathComponents)
            {
                var entry = await context.FindEntryAsync(pathComponent, cancellationToken);
                if (entry is { Type: EntryType.Container })
                {
                    await context._nestedVolume.ChangeDirectory([entry.Name], cancellationToken);
                }
                else if (entry == null ||
                         !await context.OpenImageAsync(entry, _fileVolumeProviders, ReadErrorHandling.Ignore,
                             cancellationToken))
                {
                    throw new IOException($"Location '{location}' not found");
                }
            }
        }
        catch
        {
            context.Dispose();
            throw;
        }

        Adopt(context);
    }

    private static string[] SplitPath(string path) => path.Split(
        [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Shows a root volume, closing the current one and clearing the marks.</summary>
    private void SetRootVolume(IVolumeProvider volumeProvider, IVolume volume)
    {
        CloseVolumes();
        _volumeProvider = volumeProvider;
        _rootVolume = volume;
        _nestedVolume = new NestedVolume(volume);
        PreviousEntryName = null;
        LeaveLocation();
    }

    /// <summary>
    ///     Name of the entry that was left when navigating to the parent, e.g. "dir1" when going up from
    ///     "c:	emp\dir1". Front-ends select this entry after the parent is listed. Null after other navigation.
    /// </summary>
    public string? PreviousEntryName { get; private set; }

    /// <summary>
    ///     Entries selected (marked) by the user in the current location, e.g. for file operations. The entry under the
    ///     cursor is not marked unless toggled. Cleared when the location changes.
    /// </summary>
    public IReadOnlyCollection<IEntry> MarkedEntries => _markedEntries.Values;

    /// <summary>Total size of the marked entries in bytes. Entries without a size, like directories, count as 0.</summary>
    /// <remarks>Directories count with their size calculated by <see cref="CalculateDirectorySizeAsync" /> when calculated.</remarks>
    public long MarkedSize => _markedEntries.Values.Sum(entry =>
        entry.Size ?? (_directorySizes.TryGetValue(entry.Name, out var size) ? size ?? 0 : 0));

    /// <summary>
    ///     Summary of the marked entries shown below the current path, e.g. "12K in 3 selected".
    ///     Null when no entries are marked.
    /// </summary>
    public string? MarkedSummary => _markedEntries.Count == 0
        ? null
        : $"{SizeFormatter.FormatHumanized(MarkedSize)} in {_markedEntries.Count} selected";

    public bool IsMarked(IEntry entry) => _markedEntries.ContainsKey(entry.Name);

    /// <summary>
    ///     True when the entry is an executable local file, shown in the executable color. On Windows by its extension
    ///     (see <see cref="IsExecutableName" />), on other systems by its execute permission. Updated when entries are
    ///     listed.
    /// </summary>
    public bool IsExecutable(IEntry entry) => _executableNames.Contains(entry.Name);

    /// <summary>File extensions of executable files on Windows.</summary>
    public static IReadOnlyCollection<string> ExecutableExtensions { get; } = [".exe", ".com", ".bat", ".cmd", ".msi"];

    /// <summary>True when the file name has an executable extension, e.g. "setup.exe" or "build.cmd".</summary>
    public static bool IsExecutableName(string name) =>
        ExecutableExtensions.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase);

    /// <summary>Toggles the mark of an entry. The parent entry ".." can't be marked. Returns true when marked.</summary>
    public bool ToggleMark(IEntry entry)
    {
        if (entry.Name.Equals(Paths.Parent, StringComparison.Ordinal))
        {
            return false;
        }

        if (_markedEntries.Remove(entry.Name))
        {
            return false;
        }

        _markedEntries[entry.Name] = entry;
        return true;
    }

    /// <summary>
    ///     Marks or unmarks an entry, e.g. while dragging over entries with the mouse (<see cref="MarkDrag" />). The
    ///     parent entry ".." can't be marked. Returns true when the mark changed.
    /// </summary>
    public bool SetMark(IEntry entry, bool marked)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (IsMarked(entry) == marked || (marked && entry.Name.Equals(Paths.Parent, StringComparison.Ordinal)))
        {
            return false;
        }

        ToggleMark(entry);
        return true;
    }

    /// <summary>
    ///     Marks the entries from one index of the pane's entries (in the order shown) to another, both included and in
    ///     either order (clamped to the entries), e.g. with Shift+click from the current entry to the entry clicked.
    ///     Entries already marked stay marked and ".." isn't marked. Returns the entries marked now, so the front-ends
    ///     only update those.
    /// </summary>
    public IReadOnlyList<IEntry> MarkRange(IReadOnlyList<IEntry> entries, int from, int to)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0)
        {
            return [];
        }

        from = Math.Clamp(from, 0, entries.Count - 1);
        to = Math.Clamp(to, 0, entries.Count - 1);
        var changed = new List<IEntry>();
        for (var i = Math.Min(from, to); i <= Math.Max(from, to); i++)
        {
            if (SetMark(entries[i], true))
            {
                changed.Add(entries[i]);
            }
        }

        return changed;
    }

    /// <summary>
    ///     Calculates the size of a directory in the current location in the background, when Space marks it. Until it
    ///     completes <see cref="FormatEntrySize" /> shows <see cref="SizeFormatter.CalculatingSize" />, so front-ends
    ///     redraw the row right after calling it, and afterwards the calculated size, also counted in
    ///     <see cref="MarkedSize" />. The size is kept when the directory is unmarked, until the location changes.
    ///     Files, "..", containers with a size of their own (e.g. drives) and directories already calculated or being
    ///     calculated aren't calculated. Returns true when a size was calculated, false when nothing was calculated or
    ///     the location changed meanwhile. Counted like the properties dialog (<see cref="CountContentsAsync" />), so
    ///     the pane's volume isn't used.
    /// </summary>
    public async Task<bool> CalculateDirectorySizeAsync(IEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        if (entry.Type != EntryType.Container || entry.Size != null ||
            entry.Name.Equals(Paths.Parent, StringComparison.Ordinal) || _directorySizes.ContainsKey(entry.Name))
        {
            return false;
        }

        _directorySizes[entry.Name] = null;
        var cancellation = _directorySizeCancellation;
        var cancellationToken = cancellation.Token;
        EntryContents contents;
        try
        {
            contents = await Task.Run(() => CountContentsAsync([entry], null, cancellationToken), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch
        {
            if (ReferenceEquals(cancellation, _directorySizeCancellation))
            {
                _directorySizes.Remove(entry.Name);
            }

            throw;
        }

        if (!ReferenceEquals(cancellation, _directorySizeCancellation) || cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        _directorySizes[entry.Name] = contents.Size;
        return true;
    }

    /// <summary>
    ///     Size column of an entry: <see cref="SizeFormatter.CalculatingSize" /> while its directory size is calculated
    ///     (<see cref="CalculateDirectorySizeAsync" />), then the calculated size, otherwise
    ///     <see cref="SizeFormatter.FormatEntrySize" />.
    /// </summary>
    public string FormatEntrySize(IEntry entry) => _directorySizes.TryGetValue(entry.Name, out var size) &&
                                                   entry.Type == EntryType.Container && entry.Size == null
        ? size is { } calculatedSize ? SizeFormatter.FormatHumanized(calculatedSize) : SizeFormatter.CalculatingSize
        : SizeFormatter.FormatEntrySize(entry);

    /// <summary>Clears the marks and calculated directory sizes when the location changes, cancelling calculations.</summary>
    private void LeaveLocation()
    {
        _markedEntries.Clear();
        _directorySizes.Clear();
        _directorySizeCancellation.Cancel();
        _directorySizeCancellation.Dispose();
        _directorySizeCancellation = new CancellationTokenSource();
    }

    /// <summary>
    ///     Marks the listed entries whose names match the filter of the select group dialog (+), adding to the entries
    ///     already marked. Directories are marked too unless <see cref="SelectGroupOptions.FilesOnly" />; the parent
    ///     entry ".." is never marked. Returns the number of matching entries. Throws <see cref="IOException" /> when
    ///     the filter is an invalid regular expression.
    /// </summary>
    public int MarkGroup(IEnumerable<IEntry> entries, SelectGroupOptions options)
    {
        var matchingEntries = FindGroup(entries, options);
        foreach (var entry in matchingEntries)
        {
            _markedEntries[entry.Name] = entry;
        }

        return matchingEntries.Count;
    }

    /// <summary>
    ///     Marks all listed entries, files and directories, except the parent entry "..", e.g. with the "All" button of
    ///     the Directory Opus 4 theme. Returns the number of entries.
    /// </summary>
    public int MarkAll(IEnumerable<IEntry> entries) => MarkGroup(entries, SelectGroupOptions.Default);

    /// <summary>
    ///     Unmarks the listed entries whose names match the filter of the unselect group dialog (-), matched like
    ///     <see cref="MarkGroup" />; other marks are kept. Returns the number of matching entries. Throws
    ///     <see cref="IOException" /> when the filter is an invalid regular expression.
    /// </summary>
    public int UnmarkGroup(IEnumerable<IEntry> entries, SelectGroupOptions options)
    {
        var matchingEntries = FindGroup(entries, options);
        foreach (var entry in matchingEntries)
        {
            _markedEntries.Remove(entry.Name);
        }

        return matchingEntries.Count;
    }

    /// <summary>
    ///     Inverts the marks of the listed entries (*): marked entries are unmarked and the others are marked,
    ///     directories included. The parent entry ".." is never marked.
    /// </summary>
    public void InvertMarks(IEnumerable<IEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        foreach (var entry in entries.ToList())
        {
            ToggleMark(entry);
        }
    }

    /// <summary>Listed entries, except "..", matching select group options.</summary>
    private static List<IEntry> FindGroup(IEnumerable<IEntry> entries, SelectGroupOptions options)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(options);

        var filter = new NameFilter(options.Filter, options.CaseSensitive);
        return entries
            .Where(entry => !entry.Name.Equals(Paths.Parent, StringComparison.Ordinal) &&
                            (!options.FilesOnly || entry.Type == EntryType.Item) &&
                            filter.IsMatch(entry.Name))
            .ToList();
    }

    /// <summary>Clears the marks of all entries, e.g. after the marked entries are copied.</summary>
    public void ClearMarks() => _markedEntries.Clear();

    /// <summary>
    ///     Entries a file operation like copy applies to: the marked entries or, when none are marked, the entry under
    ///     the cursor. The parent entry ".." is never included.
    /// </summary>
    public IReadOnlyList<IEntry> GetOperationEntries(IEntry? currentEntry)
    {
        if (_markedEntries.Count > 0)
        {
            return _markedEntries.Values.ToList();
        }

        return currentEntry == null || currentEntry.Name.Equals(Paths.Parent, StringComparison.Ordinal)
            ? []
            : [currentEntry];
    }

    /// <summary>Description of the entries to copy shown in the copy dialog, e.g. "Copy 3 entries" or "Copy 'a.txt'".</summary>
    public static string GetCopyDescription(IReadOnlyCollection<IEntry> entries) => entries.Count == 1
        ? $"Copy '{entries.First().Name}'"
        : $"Copy {entries.Count} entries";

    /// <summary>Description of the entries to move shown in the move dialog, e.g. "Move 3 entries" or "Move 'a.txt'".</summary>
    public static string GetMoveDescription(IReadOnlyCollection<IEntry> entries) => entries.Count == 1
        ? $"Move '{entries.First().Name}'"
        : $"Move {entries.Count} entries";

    /// <summary>Question shown in the delete confirm dialog, e.g. "Delete 3 entries?" or "Delete 'a.txt'?".</summary>
    public static string GetDeleteDescription(IReadOnlyCollection<IEntry> entries) => entries.Count == 1
        ? $"Delete '{entries.First().Name}'?"
        : $"Delete {entries.Count} entries?";

    public bool HasParent =>_nestedVolume.CurrentPathComponents.Any();

    /// <summary>True when listing the local drives, where the entries are drive roots.</summary>
    public bool IsDriveList => _rootVolume is LocalVolume && !HasParent;

    public string CurrentPath
    {
        get
        {
            var pathComponents = _nestedVolume.CurrentPathComponents.ToArray();
            if (pathComponents.Length == 0)
            {
                return _rootVolume is LocalVolume ? "Computer" : _volumeProvider.Name;
            }

            // e.g. "\\server\share\dir" of an SMB server
            return _rootVolume is not LocalVolume && _volumeProvider.PathRoot is { Length: > 0 } pathRoot
                ? JoinPathRoot(pathRoot, pathComponents)
                : string.Join(Path.DirectorySeparatorChar, pathComponents);
        }
    }

    /// <summary>
    ///     Path of path components below the <see cref="IVolumeProvider.PathRoot" /> of a volume provider: separated
    ///     by slashes after a URL, e.g. "sftp://server/home/user", otherwise by the directory separator of the
    ///     operating system, e.g. "\\server\share\dir" of an SMB server on Windows.
    /// </summary>
    public static string JoinPathRoot(string pathRoot, IEnumerable<string> pathComponents) =>
        string.Join(pathRoot.Contains("://", StringComparison.Ordinal) ? '/' : Path.DirectorySeparatorChar,
            [pathRoot, ..pathComponents]);

    /// <summary>
    ///     True inside an image: a file opened as a volume by a file volume provider, e.g. an ISO image or a zip archive.
    /// </summary>
    public bool IsInImage => _images.Count > 0;

    /// <summary>Local directory of the current path or containing the current image. Null in the drive list.</summary>
    private string? LocalPath => _rootVolume is LocalVolume localVolume && localVolume.CurrentPathComponents.Any()
        ? string.Join(Path.DirectorySeparatorChar, localVolume.CurrentPathComponents)
        : null;

    /// <summary>
    ///     Free and total space at the current path formatted as "free/total", e.g. "87G/256G": of the local drive, or
    ///     of the file system of a volume (<see cref="IVolume.GetSpace" />) read when listing, e.g. a FAT partition in
    ///     an image. Null when listing drives, when the volume has no space or when the drive is unavailable.
    /// </summary>
    public string? DiskSpace
    {
        get
        {
            if (IsInImage || _rootVolume is not LocalVolume)
            {
                return _volumeSpace is { } volumeSpace ? FormatSpace(volumeSpace.Free, volumeSpace.Total) : null;
            }

            if (LocalPath is not { } localPath)
            {
                return null;
            }

            try
            {
                var currentPath = Path.GetFullPath(localPath);
                var driveInfo = FindDrive(currentPath);
                return driveInfo is { IsReady: true }
                    ? FormatSpace(driveInfo.AvailableFreeSpace, driveInfo.TotalSize)
                    : null;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return null;
            }
        }
    }

    private static string FormatSpace(long free, long total) =>
        $"{SizeFormatter.FormatHumanized(free)}/{SizeFormatter.FormatHumanized(total)}";

    /// <summary>Reads the space of the current volume when it isn't a local directory, null when it has none.</summary>
    private async Task<VolumeSpace?> GetVolumeSpaceAsync(CancellationToken cancellationToken)
    {
        if (!IsInImage && _rootVolume is LocalVolume)
        {
            return null;
        }

        try
        {
            return await _nestedVolume.GetSpace(cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or NotSupportedException)
        {
            // the space is only shown, listing still works
            return null;
        }
    }

    /// <summary>Finds the drive or mount point with the longest root directory containing the path.</summary>
    private static DriveInfo? FindDrive(string path)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return DriveInfo.GetDrives()
            .Where(drive => IsInDirectory(path, drive.RootDirectory.FullName, comparison))
            .MaxBy(drive => drive.RootDirectory.FullName.Length);
    }

    private static bool IsInDirectory(string path, string directory, StringComparison comparison)
    {
        var directoryWithSeparator = Path.EndsInDirectorySeparator(directory)
            ? directory
            : directory + Path.DirectorySeparatorChar;
        return path.Equals(directory, comparison) ||
               (path + Path.DirectorySeparatorChar).StartsWith(directoryWithSeparator, comparison);
    }

    /// <summary>
    ///     Full local path of a listed entry, e.g. to get its icon from the OS: the drive root in the drive list. Null
    ///     for "..", inside images and in other volume providers.
    /// </summary>
    public string? GetLocalPath(IEntry entry)
    {
        if (IsInImage || _rootVolume is not LocalVolume ||
            entry.Name.Equals(Paths.Parent, StringComparison.Ordinal))
        {
            return null;
        }

        return LocalPath is { } localPath ? Path.Combine(localPath, entry.Name) : entry.Name;
    }

    /// <summary>
    ///     Path of a listed item the host operating system can open, so it's started with the host like a local file:
    ///     the full path of a local file, or the path of the volume (<see cref="IVolume.GetHostPath" />), e.g. the UNC
    ///     path of a file in an SMB share on Windows. Null for containers, "..", in the drive list and inside images.
    /// </summary>
    public string? GetHostPath(IEntry entry)
    {
        if (IsInImage || entry.Type != EntryType.Item || entry.Name.Equals(Paths.Parent, StringComparison.Ordinal))
        {
            return null;
        }

        if (_rootVolume is LocalVolume)
        {
            return LocalPath is { } localPath ? Path.Combine(localPath, entry.Name) : null;
        }

        return _rootVolume.GetHostPath(entry.Name);
    }

    /// <summary>
    ///     Local directory of the current path, where commands typed in the command line run. Null in the drive list,
    ///     inside images and in other volume providers, e.g. FTP, where the shell can't run.
    /// </summary>
    public string? CurrentHostDirectory => !IsInImage ? LocalPath : null;

    /// <summary>
    ///     Text inserted in the command line for a listed entry: its name (Ctrl+Enter), or its full path in
    ///     <see cref="CurrentHostDirectory" /> (Ctrl+Shift+Enter, the name when there is none). Null for "..".
    /// </summary>
    public string? GetCommandLineText(IEntry entry, bool fullPath)
    {
        if (entry.Name.Equals(Paths.Parent, StringComparison.Ordinal))
        {
            return null;
        }

        return fullPath && CurrentHostDirectory is { } directory ? Path.Combine(directory, entry.Name) : entry.Name;
    }

    /// <summary>
    ///     Opens a listed item in the current location for reading, e.g. to read its icon. Uses the pane's own volume,
    ///     so it must not run concurrently with navigation.
    /// </summary>
    public Task<Stream> OpenReadAsync(IEntry entry, CancellationToken cancellationToken = default) =>
        _nestedVolume.OpenRead(entry.Name, cancellationToken);

    /// <summary>Order of the listed entries, see <see cref="ListEntriesAsync" /> and <see cref="ToggleSort" />.</summary>
    public EntrySort Sort { get; set; } = EntrySort.Default;

    /// <summary>
    ///     Columns the pane shows, in order (see <see cref="EntryColumns.Resolve" />), set by the front-ends from the
    ///     settings. The UAE metadata of the listed directory is read when one of them uses Amiga metadata
    ///     (<see cref="IEntryColumn.UsesAmigaMetadata" />), so list the entries again after changing them.
    /// </summary>
    public IReadOnlyList<IEntryColumn> Columns { get; set; } = EntryColumns.Resolve(null);

    /// <summary>The location of the listed entries given to the columns, see <see cref="GetColumnText" />.</summary>
    public IEntryColumnContext ColumnContext => _columnContext;

    /// <summary>
    ///     Text of a column for a listed entry, empty for ".." (except its name) and when a plugin's column fails.
    /// </summary>
    public string GetColumnText(IEntryColumn column, IEntry entry)
    {
        ArgumentNullException.ThrowIfNull(column);
        ArgumentNullException.ThrowIfNull(entry);

        if (entry.Name == Paths.Parent && column != EntryColumns.Name && column != EntryColumns.Size)
        {
            return string.Empty;
        }

        try
        {
            return column.GetText(entry, _columnContext);
        }
        catch (Exception)
        {
            // a plugin's column failing just shows nothing
            return string.Empty;
        }
    }

    /// <summary>
    ///     Sorts the entries last listed by a column clicked in the header (<see cref="EntrySort.Toggle" />, given the
    ///     column's id) and returns them in the new order, without listing them again.
    /// </summary>
    public IReadOnlyList<IEntry> ToggleSort(string column)
    {
        Sort = Sort.Toggle(column);
        return Sort.Sort(_listedEntries, _columnContext);
    }

    /// <summary>Lists the entries of the current location, with ".." first when it has a parent, in <see cref="Sort" /> order.</summary>
    public async Task<IReadOnlyList<IEntry>> ListEntriesAsync(CancellationToken cancellationToken = default)
    {
        var entries = new List<IEntry>();

        if (HasParent)
        {
            entries.Add(new Entry(Paths.Parent, EntryType.Container));
        }

        await foreach (var entry in _nestedVolume.ListEntries(cancellationToken))
        {
            entries.Add(entry);
        }

        _volumeSpace = await GetVolumeSpaceAsync(cancellationToken);
        await UpdateColumnContextAsync(entries, cancellationToken);
        _volumeFileNames.Clear();
        UpdateExecutableNames(entries);
        UpdateIconFiles(entries);

        // keep marks of entries still present, refreshed with the listed entries so sizes are current
        var markedEntries = entries.Where(IsMarked).ToList();
        _markedEntries.Clear();
        foreach (var entry in markedEntries)
        {
            _markedEntries[entry.Name] = entry;
        }

        _listedEntries = entries;
        return Sort.Sort(entries, _columnContext);
    }

    /// <summary>
    ///     Updates the location given to the columns after listing: whether it stores Amiga metadata and, while a column
    ///     uses Amiga metadata, the UAE metadata of the listed directory (not with <see cref="UaeMetadataFormat.None" />).
    ///     Unreadable metadata is none, as the listing shouldn't fail for a column.
    /// </summary>
    private async Task UpdateColumnContextAsync(IReadOnlyCollection<IEntry> entries,
        CancellationToken cancellationToken)
    {
        var supportsAmigaMetadata = await _nestedVolume.SupportsAmigaMetadata(cancellationToken);
        _columnContext.SupportsAmigaMetadata = supportsAmigaMetadata;
        var uaeMetadata = new Dictionary<string, AmigaMetadata>(StringComparer.Ordinal);
        if (!supportsAmigaMetadata && UaeMetadata != UaeMetadataFormat.None && !IsDriveList &&
            Columns.Any(column => column.UsesAmigaMetadata))
        {
            try
            {
                var localDirectory = !IsInImage ? LocalPath : null;
                var listed = entries.Where(entry => entry.Name != Paths.Parent).ToList();
                var metadata = await UaeMetadataReader.ReadAsync(_nestedVolume, listed, localDirectory != null,
                    cancellationToken, localDirectory);
                foreach (var node in metadata.Nodes)
                {
                    uaeMetadata.TryAdd(node.NormalName, node.Metadata);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // listed without UAE metadata
            }
        }

        _columnContext.SetUaeMetadata(uaeMetadata);
    }

    /// <summary>The column context of a pane, showing the calculated sizes of directories in the Size column.</summary>
    private sealed class PaneColumnContext(NavigationContext navigationContext) : EntryColumnContext
    {
        public override string FormatEntrySize(IEntry entry) => navigationContext.FormatEntrySize(entry);
    }

    private void UpdateExecutableNames(IEnumerable<IEntry> entries)
    {
        _executableNames.Clear();

        // only files the host can open can be executed, not files inside images or on e.g. FTP servers
        foreach (var entry in entries.Where(entry => entry.Type == EntryType.Item))
        {
            if (GetHostPath(entry) is not { } hostPath)
            {
                continue;
            }

            if (OperatingSystem.IsWindows()
                    ? IsExecutableName(entry.Name)
                    : FileStarter.HasExecutePermission(hostPath))
            {
                _executableNames.Add(entry.Name);
            }
        }
    }

    /// <summary>Largest icon file read by <see cref="ReadIconAsync" />, larger files have no icon.</summary>
    private const long MaxIconFileSize = 4 * 1024 * 1024;

    private sealed record IconFile(IIconProvider Provider, IEntry Entry);

    /// <summary>
    ///     Finds the icon files of the listed entries with the icon providers: the first provider whose icon file for
    ///     an entry (e.g. "file.info" for "file" and for "file.info" itself) is a listed file, matched exactly,
    ///     otherwise case-insensitive. Not in the drive list, nor when listed files aren't read
    ///     (<see cref="ReadsListedFiles" />, e.g. FTP servers), so entries have no icon files there.
    /// </summary>
    private void UpdateIconFiles(IReadOnlyList<IEntry> entries)
    {
        _iconFiles.Clear();
        _volumeIconFiles.Clear();
        CloseIconLocation();
        if (_iconProviders.Count == 0 || IsDriveList || !ReadsListedFiles)
        {
            return;
        }

        var exactItems = new Dictionary<string, IEntry>(StringComparer.Ordinal);
        var items = new Dictionary<string, IEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in entries.Where(entry => entry.Type == EntryType.Item))
        {
            exactItems.TryAdd(item.Name, item);
            items.TryAdd(item.Name, item);
        }

        foreach (var entry in entries.Where(entry => !entry.Name.Equals(Paths.Parent, StringComparison.Ordinal)))
        {
            foreach (var provider in _iconProviders)
            {
                if (provider.GetIconFileName(entry.Name) is { } iconFileName &&
                    (exactItems.GetValueOrDefault(iconFileName) ?? items.GetValueOrDefault(iconFileName)) is
                    { } iconFile)
                {
                    _iconFiles[entry.Name] = new IconFile(provider, iconFile);
                    break;
                }
            }

            // volumes, e.g. partitions, can hold their icon inside, looked up when the icon is read
            if (!_iconFiles.ContainsKey(entry.Name) && entry is { IsVolume: true, Type: EntryType.Container })
            {
                var volumeIconFiles = _iconProviders
                    .Select(provider => (Provider: provider, FileName: provider.GetVolumeIconFileName(entry.Name)))
                    .Where(volumeIconFile => volumeIconFile.FileName != null)
                    .Select(volumeIconFile => new VolumeIconFile(volumeIconFile.Provider, volumeIconFile.FileName!))
                    .ToList();
                if (volumeIconFiles.Count > 0)
                {
                    _volumeIconFiles[entry.Name] = volumeIconFiles;
                }
            }
        }
    }

    /// <summary>Icon file inside a volume entry, e.g. Disk.info in an Amiga partition.</summary>
    private sealed record VolumeIconFile(IIconProvider Provider, string FileName);

    /// <summary>
    ///     Icon file holding the icon of a listed entry, e.g. "file.info" for "file" and for "file.info" itself, null
    ///     when no icon provider has an icon file listed for it. Updated by <see cref="ListEntriesAsync" />.
    /// </summary>
    public IEntry? GetIconFile(IEntry entry) => _iconFiles.GetValueOrDefault(entry.Name)?.Entry;

    /// <summary>
    ///     True when a listed entry can have an icon read by <see cref="ReadIconAsync" />: it has an icon file (see
    ///     <see cref="GetIconFile" />), or it is a volume (<see cref="IEntry.IsVolume" />, e.g. a partition) and an icon
    ///     provider has an icon file inside volumes (e.g. Disk.info), which may not exist.
    /// </summary>
    public bool HasIcon(IEntry entry) =>
        _iconFiles.ContainsKey(entry.Name) || _volumeIconFiles.ContainsKey(entry.Name);

    /// <summary>
    ///     Reads the icon of a listed entry from its icon file (see <see cref="GetIconFile" />) with the icon provider,
    ///     null when it has no icon file or the icon can't be read. Local files are read on a background thread, files
    ///     inside images and other volumes with the pane's own volume, so it must not run concurrently with navigation.
    /// </summary>
    /// <param name="entry">Listed entry.</param>
    /// <param name="size">Wanted width/height in pixels.</param>
    /// <param name="cancellationToken"></param>
    public Task<IconImage?> ReadIconAsync(IEntry entry, int size, CancellationToken cancellationToken = default) =>
        ReadIconFileAsync(entry, (provider, name, stream) => provider.ReadIcon(name, stream, size, cancellationToken),
            null, cancellationToken);

    /// <summary>
    ///     Reads all icons of the icon file of a listed entry (see <see cref="GetIconFile" />) with the icon provider,
    ///     e.g. the normal and the selected image of an Amiga icon, empty when it has no icon file or the icons can't be
    ///     read. Like <see cref="ReadIconAsync" />, it must not run concurrently with navigation.
    /// </summary>
    public async Task<IReadOnlyList<EntryIcon>> ReadIconsAsync(IEntry entry,
        CancellationToken cancellationToken = default) =>
        await ReadIconFileAsync(entry, (provider, name, stream) => provider.ReadIcons(name, stream, cancellationToken),
            [], cancellationToken) ?? [];

    /// <summary>
    ///     Reads the icon file of a listed entry into memory and reads it with the icon provider on the thread pool,
    ///     returning <paramref name="none" /> when there is no icon file, it can't be read or the provider fails.
    /// </summary>
    private async Task<T?> ReadIconFileAsync<T>(IEntry entry, Func<IIconProvider, string, Stream, Task<T>> read,
        T? none, CancellationToken cancellationToken)
    {
        if (_volumeIconFiles.TryGetValue(entry.Name, out var volumeIconFiles))
        {
            return await ReadVolumeIconFileAsync(entry, volumeIconFiles, read, none, cancellationToken);
        }

        if (!_iconFiles.TryGetValue(entry.Name, out var iconFile) || iconFile.Entry.Size > MaxIconFileSize)
        {
            return none;
        }

        try
        {
            var localPath = GetLocalPath(iconFile.Entry);
            var data = new MemoryStream();
            if (localPath != null)
            {
                await Task.Run(async () =>
                {
                    await using var stream = new FileStream(localPath, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite);
                    await CopyIconFileAsync(stream, data, cancellationToken);
                }, cancellationToken);
            }
            else
            {
                await using var stream = await OpenReadAsync(iconFile.Entry, cancellationToken);
                await CopyIconFileAsync(stream, data, cancellationToken);
            }

            data.Position = 0;
            return await Task.Run(() => read(iconFile.Provider, iconFile.Entry.Name, data), cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // an unreadable or invalid icon file just has no icon, also when a plugin fails reading it
            return none;
        }
    }

    /// <summary>
    ///     Reads the icon file inside a volume entry (e.g. Disk.info in an Amiga partition) with the first provider whose
    ///     icon file exists. The volume entry is opened on a volume of its own (<see cref="OpenLocationAsync" />, opened
    ///     once per listing and shared by the volume entries), on the thread pool, so the pane's volume isn't changed.
    /// </summary>
    private async Task<T?> ReadVolumeIconFileAsync<T>(IEntry entry, IReadOnlyList<VolumeIconFile> volumeIconFiles,
        Func<IIconProvider, string, Stream, Task<T>> read, T? none, CancellationToken cancellationToken)
    {
        // opened on the calling (UI) thread, as it reads the pane's state
        var locationTask = _iconLocation ??= OpenLocationAsync(CancellationToken.None);
        try
        {
            return await Task.Run(async () =>
            {
                await _iconLocationLock.WaitAsync(cancellationToken);
                try
                {
                    var volume = (await locationTask).Volume;
                    // a failing change keeps the directory, so only a successful one is changed back
                    await volume.ChangeDirectory([entry.Name], cancellationToken);
                    try
                    {
                        foreach (var volumeIconFile in volumeIconFiles)
                        {
                            var data = new MemoryStream();
                            try
                            {
                                await using var stream = await volume.OpenRead(volumeIconFile.FileName,
                                    cancellationToken);
                                await CopyIconFileAsync(stream, data, cancellationToken);
                            }
                            catch (Exception exception) when (exception is IOException
                                                                  or UnauthorizedAccessException
                                                                  or NotSupportedException)
                            {
                                // e.g. the volume has no icon file of this provider
                                continue;
                            }

                            data.Position = 0;
                            return await read(volumeIconFile.Provider, volumeIconFile.FileName, data);
                        }

                        return none;
                    }
                    finally
                    {
                        await volume.ChangeDirectory([Paths.Parent], CancellationToken.None);
                    }
                }
                finally
                {
                    _iconLocationLock.Release();
                }
            }, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // e.g. a partition that can't be mounted just has no icon
            return none;
        }
    }

    /// <summary>
    ///     Closes the location volume icons are read from, once no icon is read from it, e.g. when the entries are
    ///     listed again.
    /// </summary>
    private void CloseIconLocation()
    {
        if (_iconLocation is not { } locationTask)
        {
            return;
        }

        _iconLocation = null;
        _ = CloseAsync();
        return;

        async Task CloseAsync()
        {
            await _iconLocationLock.WaitAsync();
            try
            {
                (await locationTask).Dispose();
            }
            catch (Exception)
            {
                // the location failed to open, nothing to close
            }
            finally
            {
                _iconLocationLock.Release();
            }
        }
    }

    private static async Task CopyIconFileAsync(Stream source, MemoryStream destination,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[81920];
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (destination.Length + read > MaxIconFileSize)
            {
                throw new IOException("Icon file is too large");
            }

            destination.Write(buffer, 0, read);
        }
    }

    /// <summary>
    ///     Index of the entry named <see cref="PreviousEntryName" /> in the entries, or -1 when not found.
    ///     Trailing directory separators are ignored, so a drive root like "C:" matches the drive entry "C:\".
    /// </summary>
    public int IndexOfPreviousEntry(IReadOnlyList<IEntry> entries)
    {
        if (PreviousEntryName == null)
        {
            return -1;
        }

        for (var index = 0; index < entries.Count; index++)
        {
            if (Path.TrimEndingDirectorySeparator(entries[index].Name)
                .Equals(PreviousEntryName, StringComparison.Ordinal))
            {
                return index;
            }
        }

        return -1;
    }

    /// <summary>
    ///     Selects an entry by name when the entries are listed again in the same location, as its index may change, e.g.
    ///     when a background operation has added entries before it.
    /// </summary>
    public void KeepSelected(IEntry? entry) => _newEntryName = entry?.Name;

    /// <summary>
    ///     Index of the entry to select after listing entries. When the location changed since
    ///     <paramref name="previousPath" />, the entry left when going to the parent is selected, otherwise the first
    ///     entry. When the location is unchanged, the selected index is kept within the entries. -1 when empty.
    /// </summary>
    public int GetSelectedIndex(IReadOnlyList<IEntry> entries, string? previousPath, int selectedIndex)
    {
        if (entries.Count == 0)
        {
            return -1;
        }

        // going to the root selects the first entry once, also when the location is unchanged
        if (_selectFirstEntry)
        {
            _selectFirstEntry = false;
            return 0;
        }

        if (CurrentPath.Equals(previousPath, StringComparison.Ordinal))
        {
            // a directory just created or an entry just renamed is selected once
            var newEntryName = _newEntryName;
            _newEntryName = null;
            var newIndex = newEntryName == null
                ? -1
                : entries.ToList().FindIndex(entry => entry.Name.Equals(newEntryName, StringComparison.Ordinal));
            return newIndex >= 0 ? newIndex : Math.Clamp(selectedIndex, 0, entries.Count - 1);
        }

        return Math.Max(IndexOfPreviousEntry(entries), 0);
    }

    public async Task OpenEntryAsync(IEntry entry, CancellationToken cancellationToken = default)
    {
        if (entry.Name.Equals(Paths.Parent, StringComparison.Ordinal))
        {
            await GoParentAsync(cancellationToken);
            return;
        }

        if (entry.Type == EntryType.Container)
        {
            await _nestedVolume.ChangeDirectory([entry.Name], cancellationToken);
            PreviousEntryName = null;
            LeaveLocation();
            return;
        }

        // files the host can open (local files, files in SMB shares on Windows) are started without detecting images
        // when set to start them with the host
        var localFilePath = !IsInImage && LocalPath is { } localPath ? Path.Combine(localPath, entry.Name) : null;
        var hostPath = GetHostPath(entry);
        if (EnterFileAction == EnterFileAction.StartWithHost && hostPath != null)
        {
            _startFile(hostPath);
            return;
        }

        // files detected by any file volume provider, e.g. ISO images or zip archives (also with other extensions like
        // .nupkg), are browsed as images; local files that can't be read are started, except files in use by another
        // application; errors reading other files, e.g. a physical disk without access, are thrown
        if (await OpenImageAsync(entry, _fileVolumeProviders,
                localFilePath != null ? ReadErrorHandling.IgnoreUnlessInUse : ReadErrorHandling.Throw,
                cancellationToken))
        {
            return;
        }

        // files the host can open are started, e.g. executing a program; files inside images can't be started
        if (hostPath != null)
        {
            _startFile(hostPath);
        }
    }

    /// <summary>
    ///     What <see cref="OpenEntryAsync" /> does with files: browse detected images as volumes (default) or start
    ///     local files with the host operating system.
    /// </summary>
    public EnterFileAction EnterFileAction { get; set; } = EnterFileAction.OpenAsVolume;

    /// <summary>
    ///     True when <see cref="DetectVolumeFilesAsync" /> reads the listed files to show which can be opened as volumes
    ///     (default). When false, nothing is read in the background; <see cref="OpenEntryAsync" /> still opens files
    ///     detected by a file volume provider as volumes.
    /// </summary>
    public bool DetectVolumeFiles { get; set; } = true;

    /// <summary>
    ///     How <see cref="CopyAsync" /> and <see cref="MoveAsync" /> store Amiga names, protection bits and comments
    ///     when copying from an Amiga volume to other volumes, e.g. a local directory (see
    ///     <see cref="CopyOptions.UaeMetadata" />).
    /// </summary>
    public UaeMetadataFormat UaeMetadata { get; set; } = UaeMetadataFormat.UaeFsDb;

    /// <summary>
    ///     Opens an entry as a volume (Ctrl+PageDown): a file detected by any file volume provider is browsed as an
    ///     image regardless of its extension, e.g. a .docx document as a zip archive. Directories and ".." are opened
    ///     like <see cref="OpenEntryAsync" />. Throws <see cref="IOException" /> when no file volume provider detects
    ///     the file.
    /// </summary>
    public async Task OpenAsVolumeAsync(IEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);

        if (entry.Type == EntryType.Container || entry.Name.Equals(Paths.Parent, StringComparison.Ordinal))
        {
            await OpenEntryAsync(entry, cancellationToken);
            return;
        }

        if (!await OpenImageAsync(entry, _fileVolumeProviders, ReadErrorHandling.Throw, cancellationToken))
        {
            throw new IOException($"'{entry.Name}' can't be opened as a volume");
        }
    }

    /// <summary>
    ///     True when <see cref="DetectVolumeFilesAsync" /> has detected the listed file as a volume, e.g. an ISO image
    ///     or a zip archive.
    /// </summary>
    public bool IsVolumeFile(IEntry entry) => _volumeFileNames.Contains(entry.Name);

    /// <summary>
    ///     Detects which listed files can be opened as volumes by a file volume provider (by its magic signature, see
    ///     <see cref="IFileVolumeProvider.IsMatch" />), calling <paramref name="detected" /> on the calling thread for
    ///     each detected file. The files are read on the thread pool from a volume of their own
    ///     (<see cref="OpenLocationAsync" />), so the pane's volume isn't used and navigating needn't wait. Files that
    ///     can't be read or fail detection are not volumes. Stops when cancelled, e.g. when the entries are listed again.
    ///     Nothing is detected when listed files aren't read (<see cref="ReadsListedFiles" />, e.g. FTP servers) or
    ///     detecting is turned off (<see cref="DetectVolumeFiles" />).
    /// </summary>
    public async Task DetectVolumeFilesAsync(IReadOnlyList<IEntry> entries, Action<IEntry> detected,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(detected);

        var files = entries.Where(entry => entry.Type == EntryType.Item).ToList();
        if (!DetectVolumeFiles || files.Count == 0 || _fileVolumeProviders.Count == 0 || IsDriveList ||
            !ReadsListedFiles)
        {
            return;
        }

        // local files are read directly, others from a volume of their own opened on the calling thread, as it reads
        // the pane's state
        var localPath = !IsInImage ? LocalPath : null;
        VolumeLocation? location = null;
        try
        {
            if (localPath == null)
            {
                location = await OpenLocationAsync(cancellationToken);
            }

            foreach (var entry in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Func<CancellationToken, Task<Stream>> openRead = localPath != null
                    ? _ => Task.FromResult(SplitFile.OpenLocal(Path.Combine(localPath, entry.Name)) ??
                                           new FileStream(Path.Combine(localPath, entry.Name), FileMode.Open,
                                               FileAccess.Read, FileShare.ReadWrite))
                    : token => OpenFileAsync(location!.Volume, entry.Name, token);
                IFileVolumeProvider? fileVolumeProvider;
                try
                {
                    fileVolumeProvider = await Task.Run(() => DetectFileVolumeProviderAsync(entry.Name,
                        _fileVolumeProviders, openRead, ReadErrorHandling.Ignore, cancellationToken), cancellationToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    // e.g. a plugin failing to detect a file, which then just isn't a volume
                    continue;
                }

                if (fileVolumeProvider != null && !cancellationToken.IsCancellationRequested)
                {
                    _volumeFileNames.Add(entry.Name);
                    detected(entry);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // listed again or closed
        }
        catch (Exception)
        {
            // e.g. the location can't be opened, the files are then not shown as volumes
        }
        finally
        {
            location?.Dispose();
        }
    }

    /// <summary>What detecting a file as an image does when the file can't be read.</summary>
    private enum ReadErrorHandling
    {
        /// <summary>The error is thrown.</summary>
        Throw,

        /// <summary>The file isn't detected.</summary>
        Ignore,

        /// <summary>
        ///     The file isn't detected, except that a file in use by another application throws an
        ///     <see cref="IOException" /> saying so (see <see cref="GetFileInUseMessage" />).
        /// </summary>
        IgnoreUnlessInUse
    }

    /// <summary>Error shown when opening a local file another application has open without sharing it.</summary>
    public static string GetFileInUseMessage(string name) =>
        $"'{name}' is in use by another application. Close it there and try again.";

    /// <summary>
    ///     True for the Windows errors ERROR_SHARING_VIOLATION and ERROR_LOCK_VIOLATION. Other systems don't stop
    ///     files open in other applications from being read.
    /// </summary>
    private static bool IsFileInUse(Exception exception) =>
        exception is IOException { HResult: unchecked((int)0x80070020) or unchecked((int)0x80070021) };

    /// <summary>
    ///     Opens an item in the current location as an image when one of the file volume providers detects it, e.g.
    ///     by its magic signature, and pushes its volume. Returns false when none detects it, or when the file can't
    ///     be read and <paramref name="readErrorHandling" /> ignores the error.
    /// </summary>
    private async Task<bool> OpenImageAsync(IEntry entry, IEnumerable<IFileVolumeProvider> fileVolumeProviders,
        ReadErrorHandling readErrorHandling, CancellationToken cancellationToken)
    {
        var volume = _nestedVolume;
        var fileVolumeProvider = await DetectFileVolumeProviderAsync(entry.Name, fileVolumeProviders.ToList(),
            token => OpenFileAsync(volume, entry.Name, token), readErrorHandling, cancellationToken);
        if (fileVolumeProvider == null)
        {
            return false;
        }

        // a file of the root volume with an id, e.g. a local file or a physical disk, is shared when it can be
        // written, otherwise an image inside another image is opened again from the directory it's in, e.g. for copying;
        // the parts of a split file are read-only
        var parentPathComponents = IsInImage ? _images.Peek().Volume.CurrentPathComponents.ToList() : [];
        var sharedId = fileVolumeProvider.CanWrite && !IsInImage && !SplitFile.IsFirstPart(entry.Name)
            ? volume.GetWritableImageId(entry.Name)
            : null;
        var image = await OpenImageAsync(fileVolumeProvider, entry.Name, parentPathComponents, sharedId, volume,
            entry.Size, true, cancellationToken);
        _nestedVolume.PushVolume(new EntryVolumeProvider(entry, image.Volume));
        _images.Push(image);
        PreviousEntryName = null;
        LeaveLocation();
        return true;
    }

    /// <summary>
    ///     The first file volume provider detecting a file, null when none does. <paramref name="readErrorHandling" />
    ///     tells whether files that can't be read throw or aren't detected.
    /// </summary>
    private static async Task<IFileVolumeProvider?> DetectFileVolumeProviderAsync(string name,
        IReadOnlyList<IFileVolumeProvider> fileVolumeProviders, Func<CancellationToken, Task<Stream>> openRead,
        ReadErrorHandling readErrorHandling, CancellationToken cancellationToken)
    {
        if (fileVolumeProviders.Count == 0)
        {
            return null;
        }

        Stream? stream = null;
        try
        {
            foreach (var fileVolumeProvider in fileVolumeProviders)
            {
                // a seekable stream is read again from the start, otherwise the file is opened again
                if (stream is { CanSeek: true })
                {
                    stream.Position = 0;
                }
                else
                {
                    if (stream != null)
                    {
                        await stream.DisposeAsync();
                    }

                    stream = await openRead(cancellationToken);
                }

                if (await fileVolumeProvider.IsMatch(name, stream, cancellationToken))
                {
                    return fileVolumeProvider;
                }
            }
        }
        catch (Exception exception) when (readErrorHandling == ReadErrorHandling.IgnoreUnlessInUse &&
                                          IsFileInUse(exception))
        {
            throw new IOException(GetFileInUseMessage(name), exception);
        }
        catch (Exception exception) when (readErrorHandling != ReadErrorHandling.Throw &&
                                          exception is IOException or UnauthorizedAccessException
                                              or NotSupportedException)
        {
            return null;
        }
        finally
        {
            if (stream != null)
            {
                await stream.DisposeAsync();
            }
        }

        return null;
    }

    /// <summary>
    ///     Opens a file in the current directory of a volume as an image with a file volume provider. A file with an id
    ///     opened by a file volume provider that can write (<paramref name="sharedId" />), e.g. a local file or a
    ///     physical disk, is shared with the other pane and file operations (see <see cref="SharedImages" />), other
    ///     files are opened for reading, through a temporary copy when needed (see <see cref="OpenSeekableAsync" />).
    /// </summary>
    private async Task<OpenedImage> OpenImageAsync(IFileVolumeProvider fileVolumeProvider, string name,
        IReadOnlyList<string> parentPathComponents, string? sharedId, IVolume parentVolume, long? size,
        bool showProgress, CancellationToken cancellationToken)
    {
        if (sharedId != null)
        {
            var sharedVolume = await SharedImages.OpenAsync(sharedId, name, parentVolume, fileVolumeProvider,
                cancellationToken);
            return new OpenedImage(fileVolumeProvider, name, parentPathComponents, sharedVolume, null, sharedId,
                sharedVolume.IsWritable);
        }

        var stream = await OpenSeekableAsync(name, SplitFile.IsFirstPart(name) ? null : size,
            token => OpenFileAsync(parentVolume, name, token), showProgress, cancellationToken);
        try
        {
            // a file volume provider that can write gets a read-only stream, e.g. of a temporary copy of the file
            var volume = await CreateVolumeAsync(fileVolumeProvider, name,
                fileVolumeProvider.CanWrite ? new ReadOnlyStream(stream) : stream, showProgress, cancellationToken);
            return new OpenedImage(fileVolumeProvider, name, parentPathComponents, volume, stream, null, false);
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    ///     Opens a file in the current directory of a volume for reading; the first part of a split file (e.g.
    ///     "archive.7z.001") is read joined with its other parts (see <see cref="SplitFile" />).
    /// </summary>
    private static async Task<Stream> OpenFileAsync(IVolume volume, string name, CancellationToken cancellationToken) =>
        await SplitFile.OpenAsync(volume, name, cancellationToken) ?? await volume.OpenRead(name, cancellationToken);

    /// <summary>
    ///     Creates the volume of a file on the thread pool, as reading e.g. the entries of a large archive can take
    ///     long. With <paramref name="showProgress" />, <see cref="ProgressIndicator" /> shows the number of entries read
    ///     (see <see cref="VolumeOpening" />) when it takes longer than <see cref="ListingProgress.Delay" />, with a
    ///     cancel button throwing <see cref="OperationCanceledException" />.
    /// </summary>
    private async Task<IVolume> CreateVolumeAsync(IFileVolumeProvider fileVolumeProvider, string name, Stream stream,
        bool showProgress, CancellationToken cancellationToken)
    {
        if (!showProgress || ProgressIndicator is not { } progressIndicator)
        {
            return await Task.Run(() => VolumeOpening.RunAsync(
                () => fileVolumeProvider.CreateVolume(name, stream, cancellationToken), null, cancellationToken),
                cancellationToken);
        }

        // reported on the calling (UI) thread
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var entriesRead = new Progress<long>(count => progressIndicator.ReportMessage(GetOpeningMessage(name, count)));
        var createTask = Task.Run(() => VolumeOpening.RunAsync(
            () => fileVolumeProvider.CreateVolume(name, stream, cancellation.Token), entriesRead, cancellation.Token),
            cancellation.Token);
        return await ListingProgress.RunAsync(createTask, GetOpeningMessage(name, 0),
            message => progressIndicator.ShowIndeterminate(message, cancellation.Cancel), progressIndicator.Hide,
            ListingProgress.Delay);
    }

    /// <summary>Text shown with the progress while a file takes long to open, with the entries read so far.</summary>
    public static string GetOpeningMessage(string name, long entriesRead) =>
        entriesRead > 0 ? $"Opening {name}... {entriesRead:N0} entries read" : $"Opening {name}...";

    /// <summary>Default of <see cref="TemporaryCopyLimit" />, 1 GB.</summary>
    public const long DefaultTemporaryCopyLimit = 1024L * 1024 * 1024;

    /// <summary>
    ///     Largest file copied to a temporary file by <see cref="OpenSeekableAsync" />, e.g. a zip archive inside a zip
    ///     archive opened as an image or viewed; opening a larger file fails. 0 for no limit.
    /// </summary>
    public long TemporaryCopyLimit { get; set; } = DefaultTemporaryCopyLimit;

    /// <summary>
    ///     Progress shown in the pane while it opens a file that takes long to open, e.g. making a temporary copy of a
    ///     large image inside another image; shown after <see cref="ListingProgress.Delay" /> like listing, with a
    ///     cancel button.
    /// </summary>
    public IProgressIndicator? ProgressIndicator { get; set; }

    /// <summary>
    ///     Opens a file as a seekable stream for a file volume provider or the viewer. A stream that isn't seekable,
    ///     e.g. of a file inside a zip archive, is copied on the thread pool to a temporary file deleted when the
    ///     stream is closed. A file larger than <see cref="TemporaryCopyLimit" /> throws <see cref="IOException" />,
    ///     before copying when its <paramref name="size" /> is known. With <paramref name="showProgress" />,
    ///     <see cref="ProgressIndicator" /> shows the progress while copying takes long and can cancel it, throwing
    ///     <see cref="OperationCanceledException" />.
    /// </summary>
    private async Task<Stream> OpenSeekableAsync(string name, long? size,
        Func<CancellationToken, Task<Stream>> openRead, bool showProgress, CancellationToken cancellationToken)
    {
        var stream = await openRead(cancellationToken);
        if (stream.CanSeek)
        {
            return stream;
        }

        await using (stream)
        {
            var limit = TemporaryCopyLimit;
            if (limit > 0 && size > limit)
            {
                throw new IOException(GetTemporaryCopyLimitMessage(name, limit));
            }

            if (!showProgress || ProgressIndicator is not { } progressIndicator)
            {
                return await Task.Run(() => CopyToTemporaryFileAsync(name, stream, limit, null, null,
                    cancellationToken), cancellationToken);
            }

            // reported on the calling (UI) thread
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var progress = new Progress<double>(progressIndicator.Report);
            var copyTask = Task.Run(() => CopyToTemporaryFileAsync(name, stream, limit, size, progress,
                cancellation.Token), cancellation.Token);
            return await ListingProgress.RunAsync(copyTask, GetTemporaryCopyMessage(name),
                message => progressIndicator.Show(message, cancellation.Cancel), progressIndicator.Hide,
                ListingProgress.Delay);
        }
    }

    /// <summary>Text shown with the progress while a file is copied to a temporary file.</summary>
    public static string GetTemporaryCopyMessage(string name) => $"Copying {name} to a temporary file...";

    /// <summary>Error of a file larger than the temporary copy limit.</summary>
    public static string GetTemporaryCopyLimitMessage(string name, long limit) =>
        $"'{name}' is larger than the temporary copy limit of {SizeFormatter.FormatHumanized(limit)}, which can be changed in Settings";

    /// <summary>Time between progress reports while copying to a temporary file.</summary>
    private static readonly TimeSpan TemporaryCopyReportInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>
    ///     Copies a stream to a temporary file, reporting the fraction copied of <paramref name="size" /> when known.
    /// </summary>
    private static async Task<Stream> CopyToTemporaryFileAsync(string name, Stream stream, long limit, long? size,
        IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var temporaryStream = new FileStream(Path.GetTempFileName(), FileMode.Create, FileAccess.ReadWrite,
            FileShare.None, 81920, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        try
        {
            var buffer = new byte[81920];
            long length = 0;
            var lastReport = System.Diagnostics.Stopwatch.StartNew();
            int read;
            while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
            {
                length += read;
                if (limit > 0 && length > limit)
                {
                    throw new IOException(GetTemporaryCopyLimitMessage(name, limit));
                }

                await temporaryStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                if (progress != null && size > 0 && lastReport.Elapsed >= TemporaryCopyReportInterval)
                {
                    progress.Report(Math.Min(1, (double)length / size.Value));
                    lastReport.Restart();
                }
            }

            temporaryStream.Position = 0;
            return temporaryStream;
        }
        catch
        {
            await temporaryStream.DisposeAsync();
            throw;
        }
    }

    public async Task GoParentAsync(CancellationToken cancellationToken = default)
    {
        // the last non-empty path component is the entry being left, e.g. "C:" for the drive root "C:\"
        var previousEntryName = _nestedVolume.CurrentPathComponents
            .LastOrDefault(pathComponent => pathComponent.Length > 0);

        if (IsInImage && _nestedVolume.CurrentVolumeIsAtRoot)
        {
            _nestedVolume.PopVolume();
            _images.Pop().Dispose();
        }
        else
        {
            await _nestedVolume.ChangeDirectory([Paths.Parent], cancellationToken);
        }

        PreviousEntryName = previousEntryName;
        LeaveLocation();
    }

    /// <summary>
    ///     Home directory of the user, e.g. "C:\Users\name" on Windows, "/Users/name" on macOS or "/home/name" on Linux:
    ///     the user profile folder, otherwise the HOME or USERPROFILE environment variable. Null when there is none.
    /// </summary>
    public static string? HomeDirectory =>
        new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Environment.GetEnvironmentVariable("HOME"),
                Environment.GetEnvironmentVariable("USERPROFILE")
            }
            .FirstOrDefault(path => !string.IsNullOrWhiteSpace(path) && Path.IsPathRooted(path));

    /// <summary>
    ///     Goes to the home directory of the user (<see cref="HomeDirectory" />, Home in the location dialog), switching
    ///     to the Local volume provider like <see cref="ChangeLocationAsync" />.
    /// </summary>
    /// <exception cref="IOException">There is no home directory.</exception>
    public Task GoHomeAsync(CancellationToken cancellationToken = default) =>
        HomeDirectory is { } homeDirectory
            ? ChangeLocationAsync(homeDirectory, cancellationToken)
            : throw new IOException("Home directory not found");

    /// <summary>
    ///     Goes to the root of the current volume (Ctrl+\): the root of the local drive, e.g. "c:\" or "/", the root of
    ///     an image or the root of another volume provider's volume. At the root of an image, it goes to the root of the
    ///     drive or volume the image is in. The location is unchanged in the drive list or at the root. Either way the
    ///     first entry is selected once by <see cref="GetSelectedIndex" />.
    /// </summary>
    public async Task GoRootAsync(CancellationToken cancellationToken = default)
    {
        _selectFirstEntry = true;

        if (IsInImage && !_nestedVolume.CurrentVolumeIsAtRoot)
        {
            await _images.Peek().Volume.ChangeDirectory([Paths.Root], cancellationToken);
        }
        else if (_rootVolume is LocalVolume)
        {
            if (LocalPath is not { } localPath || Path.GetPathRoot(localPath) is not { Length: > 0 } driveRoot ||
                (!IsInImage && Path.TrimEndingDirectorySeparator(localPath)
                    .Equals(Path.TrimEndingDirectorySeparator(driveRoot), StringComparison.Ordinal)))
            {
                return;
            }

            SetRootVolume(_volumeProvider, new LocalVolume(driveRoot));
        }
        else
        {
            if (!IsInImage && !HasParent)
            {
                return;
            }

            while (IsInImage)
            {
                _nestedVolume.PopVolume();
                _images.Pop().Dispose();
            }

            await _rootVolume.ChangeDirectory([Paths.Root], cancellationToken);
        }

        PreviousEntryName = null;
        LeaveLocation();
    }

    /// <summary>
    ///     Opens a listed file for viewing (F3). Local files are read directly (shared with writers), files inside
    ///     images and other volumes with a volume of their own (<see cref="OpenLocationAsync" />), so the viewer can read
    ///     and search on a background thread; a file that isn't seekable (e.g. inside a zip archive) is copied to a
    ///     temporary file first. The images of the file are read with the image providers (default
    ///     <see cref="VolumeProviders.Images" />; none, e.g. for the TUI, views images as binary files), so an image
    ///     starts in the image view. Directories throw
    ///     <see cref="IOException" />.
    /// </summary>
    public async Task<ViewerSession> OpenViewerAsync(IEntry entry, IEnumerable<IImageProvider>? imageProviders = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var document = await OpenViewerDocumentAsync(entry, cancellationToken);
        try
        {
            var images = await document.ReadImagesAsync(entry.Name, imageProviders ?? VolumeProviders.Images,
                cancellationToken);
            return new ViewerSession(document, images);
        }
        catch
        {
            document.Dispose();
            throw;
        }
    }

    private async Task<ViewerDocument> OpenViewerDocumentAsync(IEntry entry, CancellationToken cancellationToken)
    {
        if (entry.Type == EntryType.Container)
        {
            throw new IOException($"'{entry.Name}' is a directory and can't be viewed");
        }

        if (GetLocalPath(entry) is { } localPath)
        {
            return await Task.Run(() => ViewerDocument.Open(new FileStream(localPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 0, FileOptions.RandomAccess)), cancellationToken);
        }

        var location = await OpenLocationAsync(cancellationToken);
        Stream stream;
        try
        {
            stream = await OpenSeekableAsync(entry.Name, entry.Size,
                token => location.Volume.OpenRead(entry.Name, token), true, cancellationToken);
        }
        catch
        {
            location.Dispose();
            throw;
        }

        // the document owns the stream and the location, also when opening fails
        return await Task.Run(() => ViewerDocument.Open(stream, location), CancellationToken.None);
    }

    /// <summary>
    ///     Opens a listed file in the built-in editor (F4). Local files are read and written directly, files inside
    ///     images and other volumes through a volume of their own (<see cref="OpenLocationAsync" />), owned by the
    ///     session, and the cached writes of a shared image are committed after saving. A file in a read-only image opens
    ///     read-only. Directories, binary files and files larger than <see cref="EditorDocument.MaxLength" /> throw
    ///     <see cref="IOException" />.
    /// </summary>
    public async Task<EditorSession> OpenEditorAsync(IEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ThrowIfNotEditable(entry);

        if (GetLocalPath(entry) is { } localPath)
        {
            var localDocument = await Task.Run(async () =>
            {
                await using var stream = new FileStream(localPath, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                return await EditorDocument.ReadAsync(stream, cancellationToken);
            }, cancellationToken);
            return new EditorSession(entry.Name, localDocument,
                (bytes, token) => Task.Run(() => WriteLocalFileAsync(localPath, bytes, token), token), null, null);
        }

        var location = await OpenLocationAsync(cancellationToken);
        try
        {
            var document = await Task.Run(async () =>
            {
                await using var stream = await location.Volume.OpenRead(entry.Name, cancellationToken);
                return await EditorDocument.ReadAsync(stream, cancellationToken);
            }, cancellationToken);
            var readOnlyReason = SaveNotSupportedMessage;
            Func<byte[], CancellationToken, Task>? write = readOnlyReason == null
                ? (bytes, token) => WriteVolumeFileAsync(location, entry.Name,
                    (destination, writeToken) => destination.WriteAsync(bytes, writeToken).AsTask(), token)
                : null;
            return new EditorSession(entry.Name, document, write, readOnlyReason, location);
        }
        catch
        {
            location.Dispose();
            throw;
        }
    }

    /// <summary>
    ///     Opens a listed file for an external editor (see <see cref="ExternalEditor" />): local files are edited in
    ///     place, files inside images and other volumes are copied to a temporary file, written back by
    ///     <see cref="ExternalEditFile.SaveChangesAsync" /> through a volume of its own. Directories throw
    ///     <see cref="IOException" /> and files in read-only images <see cref="NotSupportedException" />, as the
    ///     changes would be lost.
    /// </summary>
    public async Task<ExternalEditFile> OpenExternalEditAsync(IEntry entry,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ThrowIfNotEditable(entry);

        if (GetLocalPath(entry) is { } localPath)
        {
            return ExternalEditFile.ForLocalFile(localPath);
        }

        if (SaveNotSupportedMessage is { } message)
        {
            throw new NotSupportedException($"'{entry.Name}' can't be edited with an external editor: {message}");
        }

        using var location = await OpenLocationAsync(cancellationToken);
        return await Task.Run(async () =>
        {
            await using var stream = await location.Volume.OpenRead(entry.Name, cancellationToken);
            return await ExternalEditFile.CreateTemporaryAsync(entry.Name, stream,
                (path, token) => WriteBackAsync(entry.Name, path, token), cancellationToken);
        }, cancellationToken);
    }

    /// <summary>Why files in the current location can't be saved, e.g. in a read-only image; null when they can.</summary>
    private string? SaveNotSupportedMessage =>
        IsInImage && !_images.Peek().IsWritable ? "The file is in a read-only image" : null;

    private static void ThrowIfNotEditable(IEntry entry)
    {
        if (entry.Type == EntryType.Container || entry.Name.Equals(Paths.Parent, StringComparison.Ordinal))
        {
            throw new IOException($"'{entry.Name}' is a directory and can't be edited");
        }
    }

    /// <summary>
    ///     Writes a local file in place, so its attributes (e.g. hidden, which can't be overwritten by creating the file)
    ///     and permissions are kept.
    /// </summary>
    private static async Task WriteLocalFileAsync(string path, byte[] bytes, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
        await stream.WriteAsync(bytes, cancellationToken);
        stream.SetLength(bytes.Length);
    }

    /// <summary>Writes the temporary copy of a file edited with an external editor back to the current location.</summary>
    private async Task WriteBackAsync(string name, string path, CancellationToken cancellationToken)
    {
        using var location = await OpenLocationAsync(cancellationToken);
        await WriteVolumeFileAsync(location, name, async (destination, token) =>
        {
            // shared with the editor, which may still have the file open
            await using var source = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            await source.CopyToAsync(destination, token);
        }, cancellationToken);
    }

    /// <summary>
    ///     Writes a file in a location on the thread pool (the lock of a shared image is only held there), committing the
    ///     cached writes of its shared image afterwards.
    /// </summary>
    private static Task WriteVolumeFileAsync(VolumeLocation location, string name,
        Func<Stream, CancellationToken, Task> write, CancellationToken cancellationToken) =>
        Task.Run(() => RunCommittingAsync([location], null, async () =>
        {
            await using var stream = await location.Volume.OpenWrite(name, cancellationToken);
            await write(stream, cancellationToken);
        }), cancellationToken);

    /// <summary>
    ///     Opens a volume of its own at the current location, so it can be used, e.g. for copying, without changing the
    ///     current directory of this context. Images are opened again from their files, images inside images from the
    ///     image they are in.
    /// </summary>
    public async Task<VolumeLocation> OpenLocationAsync(CancellationToken cancellationToken = default)
    {
        var rootLocation = await OpenRootLocationAsync(cancellationToken);
        if (!IsInImage)
        {
            return rootLocation;
        }

        var resources = new Stack<IDisposable>([rootLocation]);
        try
        {
            var volume = rootLocation.Volume;
            SharedImageVolume? sharedImage = null;
            foreach (var image in _images.Reverse())
            {
                // the first image is in the root location, the others in a directory of the image before
                if (resources.Count > 1)
                {
                    await volume.ChangeDirectory([Paths.Root, ..image.ParentPathComponents], cancellationToken);
                }

                var openedImage = await OpenImageAsync(image.FileVolumeProvider, image.Name,
                    image.ParentPathComponents, image.SharedId, volume, null, false, cancellationToken);
                resources.Push(openedImage);
                volume = openedImage.Volume;
                sharedImage ??= volume as SharedImageVolume;
            }

            await volume.ChangeDirectory([Paths.Root, .._images.Peek().Volume.CurrentPathComponents],
                cancellationToken);
            return new VolumeLocation(volume, CurrentPath, new Resources(resources)) { SharedImage = sharedImage };
        }
        catch
        {
            new Resources(resources).Dispose();
            throw;
        }
    }

    /// <summary>Opens a volume of its own at the current location of the root volume, e.g. the directory of an image.</summary>
    private async Task<VolumeLocation> OpenRootLocationAsync(CancellationToken cancellationToken)
    {
        if (_rootVolume is LocalVolume)
        {
            var localPath = LocalPath ?? throw new IOException("The drive list is not a directory");
            return CreateLocalLocation(localPath);
        }

        // other volumes are created again by their provider and changed to the current directory
        var volume = await _volumeProvider.CreateVolume(cancellationToken);
        try
        {
            var pathComponents = _rootVolume.CurrentPathComponents
                .Where(pathComponent => !pathComponent.Equals(Paths.Root, StringComparison.OrdinalIgnoreCase));
            await volume.ChangeDirectory([Paths.Root, ..pathComponents], cancellationToken);
            return new VolumeLocation(volume, CurrentPath, volume as IDisposable);
        }
        catch
        {
            (volume as IDisposable)?.Dispose();
            throw;
        }
    }

    /// <summary>
    ///     Copies entries in the current location to a destination. When the destination path is the current path of
    ///     <paramref name="destinationContext" /> (the other pane), entries are copied to its location, which may be
    ///     inside an image. Otherwise the destination is a local directory; a relative path is relative to the current
    ///     local directory and a missing directory is created. A single file copied to a path that isn't a directory
    ///     is copied with that name. Existing files are overwritten only when <paramref name="confirmOverwrite" />
    ///     answers yes or all (or is null). What fails is retried or skipped by <paramref name="errorHandler" />; without
    ///     one the first error stops the copy.
    /// </summary>
    public async Task CopyAsync(IReadOnlyCollection<IEntry> entries, NavigationContext destinationContext,
        string destinationPath, string filter, IProgress<CopyProgress>? progress = null,
        Func<OverwriteRequest, CancellationToken, Task<OverwriteAnswer>>? confirmOverwrite = null,
        CopyErrorHandler? errorHandler = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(destinationContext);

        using var source = await OpenLocationAsync(cancellationToken);
        var (destination, targetName) = await OpenDestinationAsync(entries, destinationContext, destinationPath,
            cancellationToken);
        using (destination)
        {
            ThrowIfCopyingOntoItself(source.Path, entries, destination.Path, targetName, "copy");
            var operationProgress = CreateOperationProgress(progress);
            await RunCommittingAsync([destination], operationProgress?.DiskWrite, () =>
                source.Volume.CopyToAsync(entries, destination.Volume,
                    new CopyOptions(filter, targetName, confirmOverwrite, UaeMetadata, errorHandler),
                    operationProgress,
                    cancellationToken));
        }
    }

    /// <summary>
    ///     Deletes entries in the current location, directories with everything in them. Like copying, it uses a volume
    ///     of its own, so it can run on a background thread. Read-only images throw
    ///     <see cref="NotSupportedException" />. The UAE metadata of deleted entries is removed (see
    ///     <see cref="UaeMetadata" />).
    /// </summary>
    public async Task DeleteAsync(IReadOnlyCollection<IEntry> entries, IProgress<DeleteProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);

        using var location = await OpenLocationAsync(cancellationToken);
        var operationProgress = progress == null
            ? null
            : new OperationProgress<DeleteProgress>(progress, new DeleteProgress(string.Empty, 0, 0),
                (value, diskWrite) => value with { DiskWrite = diskWrite });
        await RunCommittingAsync([location], operationProgress?.DiskWrite, async () =>
        {
            var metadata = await UaeMetadataUpdater.ReadAsync(location.Volume, UaeMetadata, false, null,
                cancellationToken);
            try
            {
                await location.Volume.DeleteAsync(entries, operationProgress, cancellationToken);
            }
            catch
            {
                // the metadata of the entries deleted so far is removed, also when deleting fails
                await UaeMetadataUpdater.TryRemoveMissingAsync(location.Volume, metadata);
                throw;
            }

            await UaeMetadataReader.RemoveMissingAsync(location.Volume, metadata, cancellationToken);
        });
    }

    /// <summary>
    ///     Runs a file operation as a batch in the shared images of its locations, whose volumes defer their flushes
    ///     while it runs, flushing them and committing the cached writes when it has stopped (see <see cref="SharedImages" />), also when it fails or is cancelled, so they are written while the
    ///     progress dialog is shown instead of after it's closed. Commits while the operation runs (when the cache is
    ///     filling up) and at the end report their progress to <paramref name="progress" />.
    /// </summary>
    private static async Task RunCommittingAsync(IReadOnlyList<VolumeLocation> locations,
        IProgress<DiskWriteProgress>? progress, Func<Task> operation)
    {
        foreach (var location in locations)
        {
            location.DiskWriteProgress = progress;
            await location.BeginBatchAsync();
        }

        try
        {
            await operation();
        }
        catch
        {
            // the error of the operation is shown; changes that can't be written are kept for the next flush
            await EndBatchesAsync(locations);
            throw;
        }

        if (await EndBatchesAsync(locations) is { } exception)
        {
            ExceptionDispatchInfo.Throw(exception);
        }
    }

    /// <summary>Ends the file operation in all locations, returning the first error.</summary>
    private static async Task<Exception?> EndBatchesAsync(IReadOnlyList<VolumeLocation> locations)
    {
        Exception? firstException = null;
        foreach (var location in locations)
        {
            try
            {
                await location.EndBatchAsync();
            }
            catch (Exception exception)
            {
                firstException ??= exception;
            }
        }

        return firstException;
    }

    private static OperationProgress<CopyProgress>? CreateOperationProgress(IProgress<CopyProgress>? progress) =>
        progress == null
            ? null
            : new OperationProgress<CopyProgress>(progress, new CopyProgress(string.Empty, 0, 0, 0, 0, 0, 0, 0, null),
                (value, diskWrite) => value with { DiskWrite = diskWrite });

    /// <summary>
    ///     Properties of entries in the current location shown in the properties dialog (Alt+Enter), e.g. of
    ///     <see cref="GetOperationEntries" />. Local files and directories get details from the file system, drives in
    ///     the drive list their space, entries inside images and other volumes the details of the entries. Count the
    ///     size and contents with <see cref="CountContentsAsync" /> when <see cref="EntryProperties.HasContents" />.
    /// </summary>
    public EntryProperties GetProperties(IReadOnlyList<IEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var localDirectory = !IsInImage ? LocalPath : null;
        return EntryProperties.Create(entries, CurrentPath, localDirectory, IsDriveList);
    }

    /// <summary>
    ///     Properties like <see cref="GetProperties" />, with the Amiga name and protection bits of a single entry from
    ///     the UAE metadata of the current directory (see <see cref="UaeMetadataReader" />) in volumes not storing
    ///     them, e.g. a file copied from an Amiga volume to a local directory, and the tabs of the plugins
    ///     (<see cref="EntryProperties.Tabs" />, see <see cref="VolumeProviders.PropertiesTabs" />). Reads with the
    ///     pane's volume, so call it on the thread using the pane. Not with <see cref="UaeMetadataFormat.None" />. The
    ///     check boxes of a single entry (<see cref="EntryProperties.FlagGroups" />) can be changed when the volume can
    ///     change its attributes (<see cref="IVolume.GetChangeableAttributes" />) or Amiga protection bits
    ///     (<see cref="IVolume.CanSetAmigaMetadata" />, or UAE metadata in a writable location), and the permissions
    ///     of local files on Linux and macOS.
    /// </summary>
    public async Task<EntryProperties> GetPropertiesAsync(IReadOnlyList<IEntry> entries,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);

        if (entries is not [var entry] || IsDriveList || entry.Name == Paths.Parent)
        {
            return GetProperties(entries);
        }

        var uaeMetadata = entry.AmigaMetadata == null ? await FindUaeMetadataAsync(entry, cancellationToken) : null;
        // entries in volumes not storing Amiga metadata get UAE metadata when it's changed, e.g. by adding a comment
        var canSetAmigaMetadata = entry.AmigaMetadata != null
            ? await _nestedVolume.CanSetAmigaMetadata(cancellationToken)
            : (uaeMetadata != null || await CanCreateUaeMetadataAsync(cancellationToken)) &&
              MoveNotSupportedMessage == null;
        var localDirectory = !IsInImage ? LocalPath : null;
        var changes = new PropertyChanges(await _nestedVolume.GetChangeableAttributes(cancellationToken),
            canSetAmigaMetadata, localDirectory != null && !OperatingSystem.IsWindows());
        var context = new EntryPropertiesContext(_nestedVolume, entry, GetIconFile(entry),
            CreateDirectoryNotSupportedMessage == null, entry.AmigaMetadata ?? uaeMetadata?.Metadata,
            canSetAmigaMetadata
                ? (metadata, token) => SetAmigaMetadataAsync(entry, metadata, token)
                : null);
        var iconProperties = await ReadIconPropertiesAsync(entry, cancellationToken);
        // the protection bits are shown for all entries, like the comment tab of the Amiga plugin, while a plugin adds
        // tabs (entries without Amiga metadata as "----rwed")
        return EntryProperties.Create(entries, CurrentPath, localDirectory, IsDriveList, uaeMetadata, changes,
            iconProperties, await GetPropertiesTabsAsync(context, cancellationToken), context,
            VolumeProviders.PropertiesTabs.Count > 0);
    }

    /// <summary>
    ///     Tabs of the properties dialog of an entry from the properties tab providers of the plugins, in plugin order.
    ///     A provider failing is left out, as the tabs aren't essential.
    /// </summary>
    private static async Task<IReadOnlyList<PropertiesTab>> GetPropertiesTabsAsync(EntryPropertiesContext context,
        CancellationToken cancellationToken)
    {
        var tabs = new List<PropertiesTab>();
        foreach (var provider in VolumeProviders.PropertiesTabs)
        {
            try
            {
                tabs.AddRange(await provider.GetTabs(context, cancellationToken));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // a plugin failing to read its tabs just has none
            }
        }

        return tabs;
    }

    /// <summary>
    ///     True when UAE metadata can be created for entries in the current directory: the volume doesn't store Amiga
    ///     metadata and the UAE metadata format isn't <see cref="UaeMetadataFormat.None" />.
    /// </summary>
    private async Task<bool> CanCreateUaeMetadataAsync(CancellationToken cancellationToken) =>
        UaeMetadata != UaeMetadataFormat.None && !await _nestedVolume.SupportsAmigaMetadata(cancellationToken);

    /// <summary>
    ///     Changes the Amiga metadata of an entry in the current directory, with <see cref="IVolume.SetAmigaMetadata" />
    ///     when the volume stores it, otherwise in the UAE metadata of the entry, created when it has none and removed
    ///     when no longer needed (see <see cref="UaeMetadataUpdater.SetMetadataAsync" />).
    /// </summary>
    private Task SetAmigaMetadataAsync(IEntry entry, AmigaMetadata metadata, CancellationToken cancellationToken) =>
        entry.AmigaMetadata != null
            ? _nestedVolume.SetAmigaMetadata(entry.Name, metadata, cancellationToken)
            : UaeMetadataUpdater.SetMetadataAsync(_nestedVolume, entry, metadata, UaeMetadata,
                !IsInImage ? LocalPath : null, cancellationToken);

    /// <summary>
    ///     Properties of the icon file of a listed entry read by its icon provider
    ///     (<see cref="IIconProvider.ReadIconProperties" />), e.g. the type and position of an Amiga icon, after the name
    ///     of the icon file, for the entry and the icon file itself (e.g. "file" and "file.info") and volume entries
    ///     (e.g. the Disk.info of a partition). Empty when it has none.
    /// </summary>
    private async Task<IReadOnlyList<EntryProperty>> ReadIconPropertiesAsync(IEntry entry,
        CancellationToken cancellationToken)
    {
        if (!HasIcon(entry))
        {
            return [];
        }

        var properties = await ReadIconFileAsync(entry,
            (provider, name, stream) => provider.ReadIconProperties(name, stream, cancellationToken), [],
            cancellationToken) ?? [];
        return properties.Count > 0 && GetIconFile(entry) is { } iconFile
            ? [new EntryProperty("Icon file", iconFile.Name), ..properties]
            : properties;
    }

    /// <summary>
    ///     Saves the properties dialog of properties from <see cref="GetPropertiesAsync" />: changes the attributes and
    ///     Amiga protection bits of the entry to its check boxes, given whether each check box of each
    ///     <see cref="EntryProperties.FlagGroups" /> is checked, then saves the texts of
    ///     <see cref="EntryProperties.Tabs" /> that changed (see <see cref="PropertiesTab.Save" />), given the text of
    ///     each tab (null when it has none). Only groups that can be changed and differ are changed: attributes with
    ///     <see cref="IVolume.SetAttributes" />, protection bits with <see cref="IVolume.SetAmigaMetadata" /> or in the
    ///     UAE metadata of the entry (see <see cref="UaeMetadataUpdater.SetMetadataAsync" />), permissions of local
    ///     files with <see cref="File.SetUnixFileMode(string, UnixFileMode)" /> (other mode bits, e.g. setuid, are kept). Empty texts are no text
    ///     and texts are saved with "\n" line breaks. Changes with the pane's volume, so call it on the thread using
    ///     the pane. Returns true when something was changed.
    /// </summary>
    public async Task<bool> ChangePropertiesAsync(EntryProperties properties,
        IReadOnlyList<IReadOnlyList<bool>> isChecked, IReadOnlyList<string?>? tabTexts = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(properties);
        ArgumentNullException.ThrowIfNull(isChecked);

        if (properties.Entry is not { } entry)
        {
            return false;
        }

        var changed = await ChangeFlagsAsync(properties, entry, isChecked, cancellationToken);
        for (var index = 0; tabTexts != null && index < properties.Tabs.Count && index < tabTexts.Count; index++)
        {
            var tab = properties.Tabs[index];
            var text = NormalizeTabText(tabTexts[index]);
            if (tab.Save == null || text == NormalizeTabText(tab.Text))
            {
                continue;
            }

            await tab.Save(text, cancellationToken);
            changed = true;
        }

        return changed;
    }

    /// <summary>Text of a tab with "\n" line breaks, null when empty.</summary>
    private static string? NormalizeTabText(string? text) =>
        string.IsNullOrEmpty(text) ? null : text.ReplaceLineEndings("\n");

    private async Task<bool> ChangeFlagsAsync(EntryProperties properties, IEntry entry,
        IReadOnlyList<IReadOnlyList<bool>> isChecked, CancellationToken cancellationToken)
    {
        var changed = false;
        for (var index = 0; index < properties.FlagGroups.Count && index < isChecked.Count; index++)
        {
            var group = properties.FlagGroups[index];
            if (!group.CanChange)
            {
                continue;
            }

            switch (group.Kind)
            {
                case PropertyFlagKind.Attributes:
                {
                    var attributes = group.Flags.Where(flag => flag.IsSet).Sum(flag => flag.Value);
                    var newAttributes = EntryProperties.GetValue(group, attributes, isChecked[index]);
                    if (newAttributes != attributes)
                    {
                        await _nestedVolume.SetAttributes(entry.Name, (EntryAttributes)newAttributes,
                            cancellationToken);
                        changed = true;
                    }

                    break;
                }
                case PropertyFlagKind.Permissions when !OperatingSystem.IsWindows() && LocalPath is { } localPath:
                {
                    // each line changes the permissions of its class, keeping those changed by the lines before
                    var path = Path.Combine(localPath, entry.Name);
                    var mode = (int)File.GetUnixFileMode(path);
                    var newMode = EntryProperties.GetValue(group, mode, isChecked[index]);
                    if (newMode != mode)
                    {
                        File.SetUnixFileMode(path, (UnixFileMode)newMode);
                        changed = true;
                    }

                    break;
                }
                case PropertyFlagKind.ProtectionBits when properties.Context is { } context:
                {
                    // entries without Amiga metadata get it with the changed protection bits and no comment
                    var metadata = context.AmigaMetadata ?? EntryProperties.DefaultAmigaMetadata;
                    var protectionBits = EntryProperties.GetValue(group, metadata.ProtectionBits, isChecked[index]);
                    if (protectionBits == metadata.ProtectionBits)
                    {
                        break;
                    }

                    // through the context, so a comment saved by a tab keeps the changed protection bits
                    await context.SetAmigaMetadata(metadata with { ProtectionBits = protectionBits },
                        cancellationToken);
                    changed = true;
                    break;
                }
            }
        }

        return changed;
    }

    /// <summary>
    ///     True when icon positions of a navigation mode can be saved in the current location (see
    ///     <see cref="SaveIconPositionsAsync" />): not in the drive list or inside a read-only image.
    /// </summary>
    public bool CanSaveIconPositions => CreateDirectoryNotSupportedMessage == null;

    /// <summary>
    ///     Lays out listed entries of the current location as icons of a navigation mode of a plugin (see
    ///     <see cref="INavigationMode.Layout" />), without the parent entry "..". Reads with the pane's volume, so call it
    ///     on the thread using the pane. The options are the values of <see cref="INavigationMode.Options" /> by name.
    /// </summary>
    public Task<NavigationLayout> LayoutAsync(INavigationMode navigationMode, IReadOnlyList<IEntry> entries,
        IReadOnlyDictionary<string, bool>? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(navigationMode);
        ArgumentNullException.ThrowIfNull(entries);

        return navigationMode.Layout(_nestedVolume, LayoutEntries(entries), options, cancellationToken);
    }

    /// <summary>
    ///     Saves the positions of icons of a navigation mode moved by the user in the current location (see
    ///     <see cref="INavigationMode.SavePositions" />). Writes with the pane's volume, so call it on the thread using
    ///     the pane. Throws <see cref="NotSupportedException" /> when <see cref="CanSaveIconPositions" /> is false.
    /// </summary>
    public Task SaveIconPositionsAsync(INavigationMode navigationMode, IReadOnlyList<IEntry> entries,
        IReadOnlyList<NavigationIconPosition> positions, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(navigationMode);
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(positions);

        if (!CanSaveIconPositions)
        {
            throw new NotSupportedException("Icon positions can't be saved in a read-only location");
        }

        return navigationMode.SavePositions(_nestedVolume, LayoutEntries(entries), positions, cancellationToken);
    }

    private static List<IEntry> LayoutEntries(IEnumerable<IEntry> entries) =>
        entries.Where(entry => entry.Name != Paths.Parent).ToList();

    private async Task<UaeMetadataNode?> FindUaeMetadataAsync(IEntry entry, CancellationToken cancellationToken)
    {
        if (UaeMetadata == UaeMetadataFormat.None || await _nestedVolume.SupportsAmigaMetadata(cancellationToken))
        {
            return null;
        }

        // only the entry and the metadata files it can have are read
        var metafileName = entry.Name + Hst.Amiga.DataTypes.UaeMetafiles.Constants.UaeMetafileExtension;
        var entries = await _nestedVolume.ListEntries(cancellationToken)
            .Where(listedEntry => listedEntry.Name.Equals(entry.Name, StringComparison.Ordinal) ||
                                  listedEntry.Name.Equals(Hst.Amiga.DataTypes.UaeFsDbs.Constants.UaeFsDbFileName,
                                      StringComparison.OrdinalIgnoreCase) ||
                                  listedEntry.Name.Equals(metafileName, StringComparison.OrdinalIgnoreCase))
            .ToListAsync(cancellationToken);
        var localDirectory = !IsInImage ? LocalPath : null;
        var metadata = await UaeMetadataReader.ReadAsync(_nestedVolume, entries, localDirectory != null,
            cancellationToken, localDirectory);
        return metadata.Find(entry.Name);
    }

    /// <summary>
    ///     Counts the size and number of entries of entries in the current location for the properties dialog,
    ///     directories recursively. Like copying, it doesn't use the pane's volume, so it can run on a background
    ///     thread: local directories are read from the file system (with the size on disk on Windows), other
    ///     locations with a volume of their own (see <see cref="VolumeContents.CountContentsAsync" />).
    /// </summary>
    public async Task<EntryContents> CountContentsAsync(IReadOnlyCollection<IEntry> entries,
        IProgress<EntryContents>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);

        if (!IsInImage && _rootVolume is LocalVolume)
        {
            return LocalPath is { } localPath
                ? FileSystemDetails.CountContents(localPath, entries, progress, cancellationToken)
                : new EntryContents(0, null, 0, 0, true);
        }

        using var location = await OpenLocationAsync(cancellationToken);
        return await location.Volume.CountContentsAsync(entries, progress, cancellationToken);
    }

    /// <summary>
    ///     Searches for entries (Ctrl+S) from <see cref="SearchOptions.StartPath" />, resolved like
    ///     <see cref="ChangeLocationAsync(string, CancellationToken)" /> from the current location, in a context of its
    ///     own so it can run on a background thread. Entries are found by their names and, when searching contents,
    ///     files by their contents (<see cref="ContentMatcher" />); subdirectories are searched as deep as
    ///     <see cref="SearchOptions.Depth" /> and images and archives as levels too with
    ///     <see cref="SearchOptions.SearchInImages" />. Directories and files that can't be read are counted and
    ///     skipped. Linked local directories are found but not searched, as they may link to a parent.
    /// </summary>
    /// <exception cref="IOException">Invalid name pattern, contents or start path.</exception>
    public async Task SearchAsync(SearchOptions options, IProgress<SearchResult>? results,
        IProgress<SearchProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        var nameFilter = new NameFilter(options.NamePattern, options.CaseSensitive, options.NameIsRegex);
        var contentMatcher = options.SearchesContent
            ? ContentMatcher.Create(options.ContentType, options.Content, options.CaseSensitive)
            : null;
        var counter = new SearchCounter(progress);
        using var context = await CloneAsync(cancellationToken);
        // a temporary copy of an image inside an image isn't shown by the pane searched from
        context.ProgressIndicator = null;
        await context.ChangeLocationAsync(options.StartPath, cancellationToken);
        await context.SearchDirectoryAsync(new EntrySearch(nameFilter, contentMatcher, options, results, counter), 0,
            cancellationToken);
        counter.Complete();
    }

    private sealed record EntrySearch(
        NameFilter NameFilter,
        ContentMatcher? ContentMatcher,
        SearchOptions Options,
        IProgress<SearchResult>? Results,
        SearchCounter Counter);

    /// <summary>Searches the current directory, at a level below the start directory, and its subdirectories.</summary>
    private async Task SearchDirectoryAsync(EntrySearch search, int level, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var directoryPath = CurrentPath;
        search.Counter.AddDirectory(directoryPath);
        List<IEntry> entries;
        try
        {
            entries = await _nestedVolume.ListEntries(cancellationToken).ToListAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            search.Counter.AddError();
            return;
        }

        var searchDeeper = search.Options.MaxLevels is not { } maxLevels || level < maxLevels;
        foreach (var entry in entries.Where(entry => !entry.Name.Equals(Paths.Parent, StringComparison.Ordinal)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.Type == EntryType.Container)
            {
                if (search.ContentMatcher == null && search.NameFilter.IsMatch(entry.Name))
                {
                    AddSearchResult(search, directoryPath, entry);
                }

                if (searchDeeper && !IsLinkedDirectory(entry))
                {
                    await SearchSubdirectoryAsync(search, entry, level, cancellationToken);
                }

                continue;
            }

            search.Counter.AddFile();
            if (search.NameFilter.IsMatch(entry.Name) &&
                (search.ContentMatcher == null ||
                 await MatchesContentAsync(search, entry, cancellationToken)))
            {
                AddSearchResult(search, directoryPath, entry);
            }

            if (searchDeeper && search.Options.SearchInImages)
            {
                await SearchImageAsync(search, entry, level, cancellationToken);
            }
        }
    }

    private void AddSearchResult(EntrySearch search, string directoryPath, IEntry entry)
    {
        search.Counter.AddFound();
        search.Results?.Report(new SearchResult(directoryPath, entry, _volumeProvider, _connectedLocation));
    }

    private async Task SearchSubdirectoryAsync(EntrySearch search, IEntry entry, int level,
        CancellationToken cancellationToken)
    {
        try
        {
            await _nestedVolume.ChangeDirectory([entry.Name], cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            search.Counter.AddError();
            return;
        }

        try
        {
            await SearchDirectoryAsync(search, level + 1, cancellationToken);
        }
        finally
        {
            // change back also when cancelled or failed, so the search goes on in this directory
            await _nestedVolume.ChangeDirectory([Paths.Parent], CancellationToken.None);
        }
    }

    private async Task SearchImageAsync(EntrySearch search, IEntry entry, int level,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!await OpenImageAsync(entry, _fileVolumeProviders, ReadErrorHandling.Ignore, cancellationToken))
            {
                return;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            search.Counter.AddError();
            return;
        }

        try
        {
            await SearchDirectoryAsync(search, level + 1, cancellationToken);
        }
        finally
        {
            // at the root of the image again, so going to the parent closes it
            await GoParentAsync(CancellationToken.None);
        }
    }

    private async Task<bool> MatchesContentAsync(EntrySearch search, IEntry entry,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = await _nestedVolume.OpenRead(entry.Name, cancellationToken);
            return await search.ContentMatcher!.IsMatchAsync(stream, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            search.Counter.AddError();
            return false;
        }
    }

    /// <summary>True for a local directory that is a link (symbolic link or junction), which may link to a parent.</summary>
    private bool IsLinkedDirectory(IEntry entry)
    {
        if (GetLocalPath(entry) is not { } localPath || IsDriveList)
        {
            return false;
        }

        try
        {
            return new DirectoryInfo(localPath).LinkTarget != null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    ///     Goes to an entry found by <see cref="SearchAsync" />: changes to the directory it was found in, in the volume
    ///     provider it was found in, and selects it when the entries are listed.
    /// </summary>
    public async Task GoToSearchResultAsync(SearchResult result, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(result);

        var previousPath = CurrentPath;
        if (result.VolumeProvider == _volumeProvider)
        {
            await ChangeLocationAsync(result.DirectoryPath, cancellationToken);
        }
        else if (result.Connection is { } connection)
        {
            await ChangeVolumeProviderAsync(connection, result.DirectoryPath, cancellationToken);
        }
        else
        {
            await ChangeLocationAsync(result.VolumeProvider, result.DirectoryPath, cancellationToken);
        }

        if (CurrentPath.Equals(previousPath, StringComparison.Ordinal))
        {
            _newEntryName = result.Name;
        }
        else
        {
            PreviousEntryName = result.Name;
        }
    }

    /// <summary>
    ///     Why a directory can't be created in the current location, e.g. in the local drive list or inside a read-only
    ///     image (images are writable when their file volume provider can write and their local file can be written).
    ///     Null when creating a directory is supported, front-ends then ask for its name.
    /// </summary>
    public string? CreateDirectoryNotSupportedMessage =>
        _rootVolume is LocalVolume && !_nestedVolume.CurrentPathComponents.Any()
            ? "Creating a directory is not supported in the drive list"
            : IsInImage && !_images.Peek().IsWritable
                ? "Creating a directory is not supported in a read-only image"
                : null;

    /// <summary>
    ///     Creates a directory in the current location. The created directory is selected by
    ///     <see cref="GetSelectedIndex" /> when the entries are listed again. Throws <see cref="NotSupportedException" />
    ///     when the location doesn't support it (see <see cref="CreateDirectoryNotSupportedMessage" />) and
    ///     <see cref="IOException" /> when the name is invalid or an entry with the name already exists.
    /// </summary>
    public async Task CreateDirectoryAsync(string name, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(name);

        if (CreateDirectoryNotSupportedMessage is { } message)
        {
            throw new NotSupportedException(message);
        }

        name = ValidateName(name, "Directory name");
        if (await FindEntryAsync(name, cancellationToken) is { } existingEntry)
        {
            throw new IOException($"'{existingEntry.Name}' already exists");
        }

        await _nestedVolume.CreateContainer(name, cancellationToken);
        _newEntryName = name;
    }

    /// <summary>
    ///     Why a volume can't be created in the current location, e.g. in the local drive list, inside a read-only image
    ///     or when no plugin can create volumes. Null when supported, front-ends then show the create dialog.
    /// </summary>
    public string? GetCreateVolumeNotSupportedMessage(IReadOnlyCollection<IVolumeCreator> creators)
    {
        ArgumentNullException.ThrowIfNull(creators);

        return creators.Count == 0
            ? "No plugin can create volumes"
            : _rootVolume is LocalVolume && !_nestedVolume.CurrentPathComponents.Any()
                ? "Creating a volume is not supported in the drive list"
                : IsInImage && !_images.Peek().IsWritable
                    ? "Creating a volume is not supported in a read-only image"
                    : null;
    }

    /// <summary>
    ///     Creates a volume as a file in the current location with a volume creator, e.g. an empty Amiga disk file. The
    ///     file name gets the creator's extension when missing (see <see cref="VolumeCreation.GetFileName" />) and the
    ///     input entered for the creator's fields is checked (see <see cref="VolumeCreation.GetValues" />). Local files are
    ///     written directly, otherwise the volume is created in a temporary file and copied. The created file is selected
    ///     by <see cref="GetSelectedIndex" /> when the entries are listed again. Throws <see cref="NotSupportedException" />
    ///     when the location doesn't support it and <see cref="IOException" /> when the name or input is invalid or an
    ///     entry with the name already exists; a partially created file is deleted.
    /// </summary>
    public async Task CreateVolumeAsync(IVolumeCreator creator, string fileName,
        IReadOnlyDictionary<string, object?> input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(creator);
        ArgumentNullException.ThrowIfNull(fileName);
        ArgumentNullException.ThrowIfNull(input);

        if (GetCreateVolumeNotSupportedMessage([creator]) is { } message)
        {
            throw new NotSupportedException(message);
        }

        var name = ValidateName(VolumeCreation.GetFileName(creator, fileName), "File name");
        var values = VolumeCreation.GetValues(creator, input);
        if (await FindEntryAsync(name, cancellationToken) is { } existingEntry)
        {
            throw new IOException($"'{existingEntry.Name}' already exists");
        }

        if (!IsInImage && LocalPath is { } localPath)
        {
            // written without the local volume, so its name is checked here
            LocalVolume.ValidateName(name);
            await CreateLocalVolumeAsync(creator, Path.Combine(localPath, name),
                stream => creator.Create(stream, values, cancellationToken), cancellationToken);
        }
        else
        {
            await CreateVolumeInVolumeAsync(creator, name, values, cancellationToken);
        }

        _newEntryName = name;
    }

    /// <summary>
    ///     Entries a volume created with an <see cref="IContentVolumeCreator" /> is filled with: the marked entries or,
    ///     when none are marked, all entries listed. Unlike <see cref="GetOperationEntries" />, the entry under the cursor
    ///     doesn't matter. The parent entry ".." is never included.
    /// </summary>
    public IReadOnlyList<IEntry> GetVolumeCreatorEntries() => _markedEntries.Count > 0
        ? _markedEntries.Values.ToList()
        : _listedEntries.Where(entry => !entry.Name.Equals(Paths.Parent, StringComparison.Ordinal)).ToList();

    /// <summary>
    ///     Text of the entries a volume is filled with shown in the create dialog, e.g. "3 marked entries will be
    ///     included" or "All 20 entries will be included"; null for creators of empty volumes.
    /// </summary>
    public string? GetVolumeCreatorContentsText(IVolumeCreator creator)
    {
        ArgumentNullException.ThrowIfNull(creator);

        if (creator is not IContentVolumeCreator)
        {
            return null;
        }

        var count = GetVolumeCreatorEntries().Count;
        var entries = count == 1 ? "entry" : "entries";
        return _markedEntries.Count > 0
            ? $"{count} marked {entries} will be included"
            : count switch
            {
                0 => "Nothing will be included (empty directory)",
                1 => "1 entry will be included",
                _ => $"All {count} entries will be included"
            };
    }

    /// <summary>
    ///     Creates a volume filled with entries of the current location (see <see cref="GetVolumeCreatorEntries" />) as a
    ///     file in it, like <see cref="CreateVolumeAsync(IVolumeCreator,string,IReadOnlyDictionary{string,object?},CancellationToken)" />.
    ///     Like copying, it uses a volume of its own, so it can run on a background thread, and reports its progress; the
    ///     partially created file is deleted when it fails or is cancelled.
    /// </summary>
    public async Task CreateVolumeAsync(IContentVolumeCreator creator, string fileName,
        IReadOnlyDictionary<string, object?> input, IReadOnlyList<IEntry> entries,
        IProgress<CopyProgress>? progress, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(creator);
        ArgumentNullException.ThrowIfNull(fileName);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(entries);

        if (GetCreateVolumeNotSupportedMessage([creator]) is { } message)
        {
            throw new NotSupportedException(message);
        }

        var name = ValidateName(VolumeCreation.GetFileName(creator, fileName), "File name");
        var values = VolumeCreation.GetValues(creator, input);
        using var location = await OpenLocationAsync(cancellationToken);
        await foreach (var entry in location.Volume.ListEntries(cancellationToken))
        {
            if (entry.Name.Equals(name, NameComparison))
            {
                throw new IOException($"'{entry.Name}' already exists");
            }
        }

        var creatorProgress = progress == null ? null : new VolumeCreationProgress(progress);
        var uaeMetadata = UaeMetadata;
        if (!IsInImage && LocalPath is { } localPath)
        {
            LocalVolume.ValidateName(name);
            await CreateLocalVolumeAsync(creator, Path.Combine(localPath, name), CreateAsync, cancellationToken);
        }
        else
        {
            await CreateVolumeInLocationAsync(creator, name, CreateAsync, location, progress, cancellationToken);
        }

        _newEntryName = name;
        return;

        async Task CreateAsync(Stream stream)
        {
            var source = location.Volume;
            var sourceEntries = entries;
            MappedSourceVolume? mappedSource = null;
            if (!creator.StoresAmigaMetadata)
            {
                mappedSource = new UaeTargetVolume(source, uaeMetadata);
            }
            else if (uaeMetadata != UaeMetadataFormat.None && !await source.SupportsAmigaMetadata(cancellationToken))
            {
                mappedSource = new UaeSourceVolume(source);
            }

            if (mappedSource != null)
            {
                sourceEntries = await mappedSource.GetEntriesAsync(entries, cancellationToken);
                source = mappedSource;
            }

            await creator.Create(stream, values, source, sourceEntries, creatorProgress, cancellationToken);
        }
    }

    /// <summary>
    ///     Creates a volume filled with entries of a location in a temporary file and copies it to the location, e.g. a
    ///     writable image, as the volume's streams may not be seekable.
    /// </summary>
    private static async Task CreateVolumeInLocationAsync(IContentVolumeCreator creator, string name,
        Func<Stream, Task> create, VolumeLocation location, IProgress<CopyProgress>? progress,
        CancellationToken cancellationToken)
    {
        var pathComponents = location.Volume.CurrentPathComponents
            .Where(pathComponent => !pathComponent.Equals(Paths.Root, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var temporaryDirectory = Directory.CreateTempSubdirectory("hst-commander-");
        try
        {
            // not the name of the volume, which may not be valid in a local directory
            var temporaryPath = Path.Combine(temporaryDirectory.FullName, "volume");
            await CreateLocalVolumeAsync(creator, temporaryPath, create, cancellationToken);
            await location.Volume.ChangeDirectory([Paths.Root, ..pathComponents], cancellationToken);

            using var temporaryLocation = CreateLocalLocation(temporaryDirectory.FullName);
            var temporaryEntries =
                await temporaryLocation.Volume.ListEntries(cancellationToken).ToListAsync(cancellationToken);
            var operationProgress = CreateOperationProgress(
                progress == null ? null : new NamedCopyProgress(progress, name));
            await Task.Run(() => RunCommittingAsync([location], operationProgress?.DiskWrite, () =>
                temporaryLocation.Volume.CopyToAsync(temporaryEntries.Where(entry => entry.Name == "volume"),
                    location.Volume, new CopyOptions(TargetName: name, UaeMetadata: UaeMetadataFormat.None),
                    operationProgress, cancellationToken)), cancellationToken);
        }
        finally
        {
            try
            {
                temporaryDirectory.Delete(true);
            }
            catch (Exception)
            {
                // left in the temporary directory
            }
        }
    }

    /// <summary>
    ///     Creates a volume in a new local file, on the thread pool as creating may take a while. The file is sparse when
    ///     the creator asks for it and the file system supports it, otherwise a regular file.
    /// </summary>
    private static async Task CreateLocalVolumeAsync(IVolumeCreator creator, string path, Func<Stream, Task> create,
        CancellationToken cancellationToken)
    {
        await Task.Run(async () =>
        {
            var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            try
            {
                await using (stream)
                {
                    if (creator.CreatesSparseFile)
                    {
                        SparseFile.TryMakeSparse(stream);
                    }

                    await create(stream);
                }
            }
            catch (Exception)
            {
                TryDeleteFile(path);
                throw;
            }
        }, cancellationToken);
    }

    /// <summary>
    ///     Creates a volume in a temporary file and copies it to the current volume, e.g. a writable image, as the
    ///     volume's streams may not be seekable. The temporary file is sparse when the creator asks for it, but the copy
    ///     is written in full.
    /// </summary>
    private async Task CreateVolumeInVolumeAsync(IVolumeCreator creator, string name, VolumeCreatorValues values,
        CancellationToken cancellationToken)
    {
        await using var temporaryStream = new FileStream(Path.GetTempFileName(), FileMode.Create,
            FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose);
        if (creator.CreatesSparseFile)
        {
            SparseFile.TryMakeSparse(temporaryStream);
        }

        await Task.Run(() => creator.Create(temporaryStream, values, cancellationToken), cancellationToken);
        temporaryStream.Position = 0;

        var written = false;
        try
        {
            await using var stream = await _nestedVolume.OpenWrite(name, cancellationToken);
            written = true;
            await temporaryStream.CopyToAsync(stream, cancellationToken);
        }
        catch (Exception) when (written)
        {
            try
            {
                await _nestedVolume.Delete(name, CancellationToken.None);
            }
            catch (Exception)
            {
                // keep the original error
            }

            throw;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception)
        {
            // keep the original error
        }
    }

    /// <summary>
    ///     Why entries can't be moved from the current location, e.g. in the local drive list or inside a read-only
    ///     image. Null when moving is supported, front-ends then show the move dialog.
    /// </summary>
    public string? MoveNotSupportedMessage =>
        _rootVolume is LocalVolume && !_nestedVolume.CurrentPathComponents.Any()
            ? "Moving is not supported in the drive list"
            : IsInImage && !_images.Peek().IsWritable
                ? "Moving is not supported in a read-only image"
                : null;

    /// <summary>
    ///     The new name when a move destination entered in the move dialog renames the entry instead: a single entry
    ///     moved to a name without path separators, which isn't the other pane's path or an existing directory in the
    ///     current location (entries are moved into an existing directory). Null when the entries are moved.
    /// </summary>
    public async Task<string?> GetRenameNameAsync(IReadOnlyCollection<IEntry> entries,
        NavigationContext destinationContext, string destinationPath, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(destinationContext);
        ArgumentNullException.ThrowIfNull(destinationPath);

        var name = destinationPath.Trim();
        if (entries.Count != 1 || name.Length == 0 || name is "." or ".." || name.IndexOfAny(['/', '\\']) >= 0 ||
            Path.IsPathRooted(name) || name.Equals(destinationContext.CurrentPath, StringComparison.Ordinal))
        {
            return null;
        }

        var entry = entries.First();
        var existingEntry = await FindEntryAsync(name, cancellationToken);
        return existingEntry is { Type: EntryType.Container } && !existingEntry.Name.Equals(entry.Name, NameComparison)
            ? null
            : name;
    }

    /// <summary>
    ///     Renames an entry in the current location. The renamed entry is selected by <see cref="GetSelectedIndex" />
    ///     when the entries are listed again. Throws <see cref="NotSupportedException" /> when the location doesn't
    ///     support it (see <see cref="MoveNotSupportedMessage" />) and <see cref="IOException" /> when the name is
    ///     invalid or another entry with the name already exists. When UAE metadata is handled (see
    ///     <see cref="UaeMetadata" />) in a volume not storing Amiga metadata, the name is the new Amiga name of
    ///     entries with UAE metadata and can contain characters the volume can't store, see
    ///     <see cref="UaeMetadataUpdater.RenameAsync" />.
    /// </summary>
    public async Task RenameAsync(IEntry entry, string newName, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(newName);

        if (MoveNotSupportedMessage is { } message)
        {
            throw new NotSupportedException(message);
        }

        var handlesUaeMetadata = UaeMetadata != UaeMetadataFormat.None &&
                                 !await _nestedVolume.SupportsAmigaMetadata(cancellationToken);
        newName = ValidateName(newName, "Name");
        if (newName.Equals(entry.Name, StringComparison.Ordinal))
        {
            return;
        }

        // only the case of the name may change, e.g. "a.txt" to "A.txt" on Windows
        if (await FindEntryAsync(newName, cancellationToken) is { } existingEntry &&
            !existingEntry.Name.Equals(entry.Name, StringComparison.Ordinal))
        {
            throw new IOException($"'{existingEntry.Name}' already exists");
        }

        var localDirectory = !IsInImage ? LocalPath : null;
        var normalName = handlesUaeMetadata
            ? await UaeMetadataUpdater.RenameAsync(_nestedVolume, entry, newName, UaeMetadata, localDirectory,
                cancellationToken)
            : null;
        if (normalName == null)
        {
            await _nestedVolume.Rename(entry.Name, newName, cancellationToken);
        }

        _markedEntries.Remove(entry.Name);
        _directorySizes.Remove(entry.Name);
        _newEntryName = normalName ?? newName;
    }

    /// <summary>
    ///     Moves entries in the current location to a destination, resolved like <see cref="CopyAsync" />. When the
    ///     destination is a new name for a single entry (see <see cref="GetRenameNameAsync" />), the entry is renamed
    ///     instead. Entries are moved by renaming them when the source and destination are on the same local drive,
    ///     the filter matches all items and the destination has no entry with the name; otherwise they are copied and
    ///     deleted from the source (see <see cref="VolumeMove.MoveToAsync" />), asking
    ///     <paramref name="confirmOverwrite" /> before overwriting existing files. Errors are handled like copying.
    /// </summary>
    public async Task MoveAsync(IReadOnlyCollection<IEntry> entries, NavigationContext destinationContext,
        string destinationPath, string filter, IProgress<CopyProgress>? progress = null,
        Func<OverwriteRequest, CancellationToken, Task<OverwriteAnswer>>? confirmOverwrite = null,
        CopyErrorHandler? errorHandler = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(destinationContext);

        if (MoveNotSupportedMessage is { } message)
        {
            throw new NotSupportedException(message);
        }

        // the front-ends rename before making a file operation, which has a captured location
        if (!_isCaptured &&
            await GetRenameNameAsync(entries, destinationContext, destinationPath, cancellationToken) is { } newName)
        {
            await RenameAsync(entries.First(), newName, cancellationToken);
            return;
        }

        using var source = await OpenLocationAsync(cancellationToken);
        var (destination, targetName) = await OpenDestinationAsync(entries, destinationContext, destinationPath,
            cancellationToken);
        using (destination)
        {
            ThrowIfCopyingOntoItself(source.Path, entries, destination.Path, targetName, "move");
            if (FileOperation.Current is { IsRetry: true })
            {
                // those moved before it failed or was stopped are gone
                var names = await source.Volume.ListEntries(cancellationToken).Select(entry => entry.Name)
                    .ToHashSetAsync(cancellationToken: cancellationToken);
                entries = entries.Where(entry => names.Contains(entry.Name)).ToList();
            }

            var operationProgress = CreateOperationProgress(progress);
            await RunCommittingAsync([destination, source], operationProgress?.DiskWrite, async () =>
            {
                var remainingEntries = await MoveOnSameDriveAsync(source, entries, destination, filter, targetName,
                    operationProgress, errorHandler, cancellationToken);
                if (remainingEntries.Count > 0)
                {
                    await source.Volume.MoveToAsync(remainingEntries, destination.Volume,
                        new CopyOptions(filter, targetName, confirmOverwrite, UaeMetadata, errorHandler),
                    operationProgress,
                        cancellationToken);
                }
            });
        }
    }

    /// <summary>
    ///     Moves entries by renaming them when both locations are local directories on the same drive and all items
    ///     are moved, which is fast and needs no extra space. Returns the entries left to move by copying: all entries
    ///     when renaming isn't possible, otherwise entries that exist in the destination (to confirm overwriting and
    ///     merge directories). When UAE metadata is handled, the metadata of moved entries is moved too, while
    ///     entries with metadata moved to another name or whose Amiga name is in the destination's metadata are left
    ///     to copy, which gives them their names in the destination. The metadata files themselves aren't moved.
    /// </summary>
    private async Task<IReadOnlyList<IEntry>> MoveOnSameDriveAsync(VolumeLocation source,
        IReadOnlyCollection<IEntry> entries, VolumeLocation destination, string filter, string? targetName,
        IProgress<CopyProgress>? progress, CopyErrorHandler? errorHandler, CancellationToken cancellationToken)
    {
        if (source.Volume is not LocalVolume || destination.Volume is not LocalVolume ||
            !(string.IsNullOrWhiteSpace(filter) || filter.Trim() is EntryFilter.All or "*.*") ||
            FindDrive(source.Path) is not { } sourceDrive || FindDrive(destination.Path) is not { } destinationDrive ||
            !sourceDrive.RootDirectory.FullName.Equals(destinationDrive.RootDirectory.FullName, NameComparison))
        {
            return entries.ToList();
        }

        // alternate data streams move with the entries
        var sourceMetadata = await UaeMetadataUpdater.ReadAsync(source.Volume, UaeMetadata, false, null,
            cancellationToken);
        var destinationMetadata = sourceMetadata.IsEmpty
            ? UaeDirectoryMetadata.Empty
            : await UaeMetadataUpdater.ReadAsync(destination.Volume, UaeMetadata, false, null, cancellationToken);

        var remainingEntries = new List<IEntry>();
        var movedEntries = new List<IEntry>();
        try
        {
            foreach (var entry in entries)
            {
                await FileOperation.WaitWhilePausedAsync(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (entry.Type == EntryType.Item && sourceMetadata.IsMetadataFile(entry.Name))
                {
                    continue;
                }

                var sourcePath = Path.Combine(source.Path, entry.Name);
                var destinationPath = Path.Combine(destination.Path, targetName ?? entry.Name);
                var node = sourceMetadata.Find(entry.Name);
                if (File.Exists(destinationPath) || Directory.Exists(destinationPath) ||
                    (node != null && (targetName != null ||
                                      destinationMetadata.FindOtherByAmigaName(node.AmigaName, null) != null)))
                {
                    remainingEntries.Add(entry);
                    continue;
                }

                progress?.Report(new CopyProgress(entry.Name, 0, 0, 0, 0, movedEntries.Count, entries.Count, 0,
                    null));
                if (await CopyErrorHandler.TryAsync(errorHandler, entry.Name, "Moving", () =>
                    {
                        if (entry.Type == EntryType.Container)
                        {
                            Directory.Move(sourcePath, destinationPath);
                        }
                        else
                        {
                            File.Move(sourcePath, destinationPath);
                        }

                        return Task.CompletedTask;
                    }, cancellationToken))
                {
                    movedEntries.Add(entry);
                }
            }
        }
        catch when (!sourceMetadata.IsEmpty)
        {
            // the metadata of the entries moved so far is moved too, keeping the error that stopped the move
            try
            {
                await UaeMetadataUpdater.MoveAsync(source.Volume, sourceMetadata, destination.Volume, movedEntries,
                    CancellationToken.None);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                                  or NotSupportedException)
            {
            }

            throw;
        }

        if (!sourceMetadata.IsEmpty)
        {
            await UaeMetadataUpdater.MoveAsync(source.Volume, sourceMetadata, destination.Volume, movedEntries,
                cancellationToken);
        }

        if (movedEntries.Count > 0)
        {
            progress?.Report(new CopyProgress(string.Empty, 0, 0, 0, 0, movedEntries.Count, entries.Count, 0,
                null));
        }

        return remainingEntries;
    }

    private static StringComparison NameComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    ///     Trims spaces, tabs and line breaks from an entry name entered by the user and checks the rules every volume
    ///     shares: an empty name, "." and "..",
    ///     and names with path separators or characters below U+0020 throw <see cref="IOException" />. Each volume
    ///     checks the other characters its file system can't store (e.g. '*' on FAT, ':' on Amiga), not the rules of the
    ///     host OS, so e.g. "a*b" can be used in an Amiga image or a zip archive on Windows.
    /// </summary>
    private static string ValidateName(string name, string description)
    {
        // only spaces, tabs and line breaks are trimmed: Trim() would also remove characters names can have, e.g.
        // U+0085 and U+00A0
        name = name.Trim(' ', '\t', '\r', '\n');
        if (name.Length == 0)
        {
            throw new IOException($"{description} is empty");
        }

        if (name is "." or ".." || name.IndexOfAny(['/', '\\']) >= 0 ||
            name.AsSpan().IndexOfAnyInRange('\0', (char)0x1F) >= 0)
        {
            throw new IOException($"Invalid {description.ToLowerInvariant()} '{name}'");
        }

        return name;
    }

    /// <summary>Finds an entry in the current location by name, case-insensitive on Windows.</summary>
    private async Task<IEntry?> FindEntryAsync(string name, CancellationToken cancellationToken)
    {
        await foreach (var entry in _nestedVolume.ListEntries(cancellationToken))
        {
            if (entry.Name.Equals(name, NameComparison))
            {
                return entry;
            }
        }

        return null;
    }

    private async Task<(VolumeLocation Location, string? TargetName)> OpenDestinationAsync(
        IReadOnlyCollection<IEntry> entries, NavigationContext destinationContext, string destinationPath,
        CancellationToken cancellationToken)
    {
        var path = destinationPath.Trim();
        if (path.Length == 0)
        {
            throw new IOException("Destination is empty");
        }

        if (path.Equals(destinationContext.CurrentPath, StringComparison.Ordinal))
        {
            return (await destinationContext.OpenLocationAsync(cancellationToken), null);
        }

        if (await destinationContext.OpenSubdirectoryLocationAsync(path, cancellationToken) is { } subdirectory)
        {
            return (subdirectory, null);
        }

        var basePath = LocalPath;
        if (basePath == null && !Path.IsPathRooted(path))
        {
            throw new IOException($"Destination '{path}' is not a full path");
        }

        var fullPath = Path.GetFullPath(basePath == null ? path : Path.Combine(basePath, path));
        if (Directory.Exists(fullPath))
        {
            return (CreateLocalLocation(fullPath), null);
        }

        // a single file copied to a path that isn't a directory, e.g. "c:\temp\b.txt", is copied as that file
        var parentPath = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(fullPath));
        if (entries.Count == 1 && entries.First().Type == EntryType.Item && !Path.EndsInDirectorySeparator(path) &&
            parentPath != null && Directory.Exists(parentPath))
        {
            return (CreateLocalLocation(parentPath), Path.GetFileName(Path.TrimEndingDirectorySeparator(fullPath)));
        }

        Directory.CreateDirectory(fullPath);
        return (CreateLocalLocation(fullPath), null);
    }

    /// <summary>
    ///     Opens a volume of its own at a directory below the current location when the path is the current path
    ///     followed by directory names, e.g. "c:\disk.adf\dir1" in "c:\disk.adf" where a dropped entry is copied into
    ///     "dir1". Null for other paths and for local directories, which are found by their full path.
    /// </summary>
    private async Task<VolumeLocation?> OpenSubdirectoryLocationAsync(string path,
        CancellationToken cancellationToken)
    {
        if (!IsInImage && _rootVolume is LocalVolume)
        {
            return null;
        }

        var prefix = Path.EndsInDirectorySeparator(CurrentPath)
            ? CurrentPath
            : CurrentPath + Path.DirectorySeparatorChar;
        if (!path.StartsWith(prefix, StringComparison.Ordinal))
        {
            return null;
        }

        var pathComponents = path[prefix.Length..]
            .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        if (pathComponents.Length == 0 || pathComponents.Any(component => component == "." || component == Paths.Parent))
        {
            return null;
        }

        var location = await OpenLocationAsync(cancellationToken);
        try
        {
            await location.Volume.ChangeDirectory(pathComponents, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            location.Dispose();
            throw new IOException($"Destination '{path}' was not found", exception);
        }

        return new VolumeLocation(location.Volume, path, location) { SharedImage = location.SharedImage };
    }

    /// <summary>
    ///     Full local paths of entries in the current location, e.g. to drag them to another application; null when
    ///     any entry isn't a local file or directory (inside images, other volume providers and "..").
    /// </summary>
    public IReadOnlyList<string>? GetLocalPaths(IReadOnlyCollection<IEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        if (IsDriveList)
        {
            return null;
        }

        var paths = new List<string>();
        foreach (var entry in entries)
        {
            if (GetLocalPath(entry) is not { } path)
            {
                return null;
            }

            paths.Add(path);
        }

        return paths;
    }

    private static VolumeLocation CreateLocalLocation(string path)
    {
        var localVolume = new LocalVolume(path);
        return new VolumeLocation(localVolume,
            string.Join(Path.DirectorySeparatorChar, localVolume.CurrentPathComponents));
    }

    private static void ThrowIfCopyingOntoItself(string sourcePath, IEnumerable<IEntry> entries,
        string destinationPath, string? targetName, string operation)
    {
        var comparison = NameComparison;
        sourcePath = Path.TrimEndingDirectorySeparator(sourcePath);
        destinationPath = Path.TrimEndingDirectorySeparator(destinationPath);
        var entryList = entries.ToList();

        if (destinationPath.Equals(sourcePath, comparison) &&
            (targetName == null || entryList.Any(entry => entry.Name.Equals(targetName, comparison))))
        {
            throw new IOException($"Cannot {operation} entries onto themselves");
        }

        foreach (var entry in entryList.Where(entry => entry.Type == EntryType.Container))
        {
            if (IsInDirectory(destinationPath, Path.Combine(sourcePath, entry.Name), comparison))
            {
                throw new IOException($"Cannot {operation} directory '{entry.Name}' into itself");
            }
        }
    }

    /// <summary>Closes images opened in the current volume and the volume itself, when disposable.</summary>
    private void CloseVolumes()
    {
        while (IsInImage)
        {
            _images.Pop().Dispose();
        }

        (_rootVolume as IDisposable)?.Dispose();
    }

    public void Dispose()
    {
        // only cancelled, as the context may be disposed more than once
        _directorySizeCancellation.Cancel();
        CloseIconLocation();
        CloseVolumes();
    }

    /// <summary>Copy progress with a name shown instead of the name of the item copied, e.g. of a temporary file.</summary>
    private sealed class NamedCopyProgress(IProgress<CopyProgress> progress, string name) : IProgress<CopyProgress>
    {
        public void Report(CopyProgress value) => progress.Report(value with { CurrentName = name });
    }

    /// <summary>
    ///     Progress of a file operation that also reports the progress of committing cached writes, as the last
    ///     progress of the operation with the disk write (e.g. <see cref="CopyProgress.DiskWrite" />), so the progress
    ///     dialog shows it.
    /// </summary>
    private sealed class OperationProgress<T> : IProgress<T>
    {
        private readonly IProgress<T> _progress;
        private T _last;

        public OperationProgress(IProgress<T> progress, T initial, Func<T, DiskWriteProgress, T> withDiskWrite)
        {
            _progress = progress;
            _last = initial;
            DiskWrite = new ActionProgress<DiskWriteProgress>(value => _progress.Report(withDiskWrite(_last, value)));
        }

        /// <summary>Reports the progress of committing cached writes.</summary>
        public IProgress<DiskWriteProgress> DiskWrite { get; }

        public void Report(T value)
        {
            _last = value;
            _progress.Report(value);
        }

        private sealed class ActionProgress<TValue>(Action<TValue> handler) : IProgress<TValue>
        {
            public void Report(TValue value) => handler(value);
        }
    }

    /// <summary>
    ///     A file opened as a volume (an image) by a file volume provider.
    /// </summary>
    /// <param name="fileVolumeProvider">File volume provider that detected the file and created the volume.</param>
    /// <param name="name">Name of the file.</param>
    /// <param name="parentPathComponents">
    ///     Directory of the file in the image it's in, used to open it again. Empty for a file in the root volume.
    /// </param>
    /// <param name="volume">Volume of the image, a view of a shared image when shared.</param>
    /// <param name="stream">Stream of the file, closed after the volume. Null when shared.</param>
    /// <param name="sharedId">Id of the file of a shared image (see <see cref="SharedImages" />).</param>
    /// <param name="isWritable">True when the image can be changed.</param>
    private sealed class OpenedImage(IFileVolumeProvider fileVolumeProvider, string name,
        IReadOnlyList<string> parentPathComponents, IVolume volume, Stream? stream, string? sharedId,
        bool isWritable) : IDisposable
    {
        public IFileVolumeProvider FileVolumeProvider { get; } = fileVolumeProvider;

        public string Name { get; } = name;

        public IReadOnlyList<string> ParentPathComponents { get; } = parentPathComponents;

        public IVolume Volume { get; } = volume;

        public string? SharedId { get; } = sharedId;

        public bool IsWritable { get; } = isWritable;

        public void Dispose()
        {
            (Volume as IDisposable)?.Dispose();
            stream?.Dispose();
        }
    }

    /// <summary>Resources disposed in reverse order of opening, e.g. images inside images.</summary>
    private sealed class Resources(Stack<IDisposable> resources) : IDisposable
    {
        public void Dispose()
        {
            while (resources.Count > 0)
            {
                resources.Pop().Dispose();
            }
        }
    }
}
