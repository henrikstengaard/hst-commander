using System.Runtime.CompilerServices;
using Hst.Commander.Abstractions;

namespace Hst.Commander.Core.Volumes;

public class LocalVolume(string path) : IVolume
{
    private string? _currentPath = string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path);
    private IList<string> _currentPathComponents = new List<string>(string.IsNullOrWhiteSpace(path)
        ? []
        : Path.GetFullPath(path).Split(Path.DirectorySeparatorChar));

    public string Name => "Local";

    public IReadOnlyList<string> CurrentPathComponents => _currentPathComponents.ToList();

    /// <summary>Full path of the current directory, null in the drive list.</summary>
    public string? LocalPath => _currentPath;

    public async IAsyncEnumerable<IEntry> ListEntries([EnumeratorCancellation] CancellationToken cancellationToken =
        default)
    {
        var entries = _currentPath == null
            ? await GetDriveEntries()
            : await GetDirectoryEntries(_currentPath);
        
        foreach (var entry in entries)
        {
            yield return entry;
        }
    }

    public Task ChangeDirectory(IEnumerable<string> pathComponents, CancellationToken cancellationToken = default)
    {
        var pathComponentsArray = pathComponents as string[] ?? pathComponents.ToArray();
        var currentPath = _currentPath;
        
        foreach (var pathComponent in pathComponentsArray)
        {
            if (pathComponent.Equals(Paths.Root, StringComparison.OrdinalIgnoreCase))
            {
                currentPath = currentPath == null && Path.IsPathRooted(pathComponent) &&
                              Directory.Exists(pathComponent)
                    ? Path.GetFullPath(pathComponent)
                    : null;
                continue;
            }
            
            if (pathComponent.Equals(Paths.Parent, StringComparison.OrdinalIgnoreCase))
            {
                currentPath = currentPath == null ? null : Directory.GetParent(currentPath)?.FullName;
                continue;
            }
            
            var path = Path.GetFullPath(Path.Combine(currentPath ?? string.Empty, pathComponent));
            if (!Directory.Exists(path))
            {
                throw new IOException($"Dir not found '{pathComponent}'");
            }
            
            currentPath = path;
        }

        // a directory that can't be listed (e.g. c:\recovery, access denied) throws before changing to it, so the
        // volume stays at the directory shown
        if (currentPath != null && currentPath != _currentPath)
        {
            using var enumerator = Directory.EnumerateFileSystemEntries(currentPath).GetEnumerator();
            enumerator.MoveNext();
        }

        SetCurrentPath(currentPath);
        
        return Task.CompletedTask;
    }
    
    /// <summary>
    /// Change current path to container. The container must exist in order to change to it.
    /// </summary>
    /// <param name="name">Name of container to change to.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns></returns>
    /// <exception cref="IOException"></exception>
    public Task ChangeContainer(string name, CancellationToken cancellationToken = default)
    {
        var path = Path.GetFullPath(Path.Combine(_currentPath ?? string.Empty, name));
        var directoryInfo = new DirectoryInfo(path);

        if (!directoryInfo.Exists)
        {
            throw new IOException("Container not found");
        }

        SetCurrentPath(path);
        
        return Task.CompletedTask;
    }

    /// <summary>
    /// Change to root container.
    /// </summary>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    public Task ChangeRoot(CancellationToken cancellationToken = default)
    {
        SetCurrentPath(null);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Change to parent container. If current container is root, it will stay root.
    /// </summary>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    public Task ChangeParent(CancellationToken cancellationToken = default)
    {
        return ChangeDirectory([Paths.Parent], cancellationToken);
    }
    
    /// <summary>
    /// Opens an item for reading, shared with writers, e.g. a writable image opened in a pane (see
    /// <c>SharedImages</c>), so it can still be detected as an image or copied.
    /// </summary>
    public Task<Stream> OpenRead(string name, CancellationToken cancellationToken = default) =>
        Task.FromResult<Stream>(new FileStream(GetItemPath(name), FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite, BufferSize, true));

    public Task<Stream> OpenWrite(string name, CancellationToken cancellationToken = default)
    {
        ValidateName(name);
        return Task.FromResult<Stream>(new FileStream(GetItemPath(name), FileMode.Create, FileAccess.Write,
            FileShare.None, BufferSize, true));
    }

    /// <summary>Full path of an item, the id of a writable image of a local file; null in the drive list.</summary>
    public string? GetWritableImageId(string name) =>
        _currentPath == null ? null : Path.GetFullPath(Path.Combine(_currentPath, name));

    /// <summary>Full path of an item, which the host can open; null in the drive list.</summary>
    public string? GetHostPath(string name) => _currentPath == null ? null : Path.Combine(_currentPath, name);

    /// <summary>
    /// Opens an item for reading and writing, shared with other readers and writers, e.g. a pane copying the file.
    /// It's unbuffered, so changes are written to the file right away and seen by others reading it.
    /// </summary>
    public Task<Stream> OpenReadWrite(string name, CancellationToken cancellationToken = default) =>
        Task.FromResult<Stream>(new FileStream(GetItemPath(name), FileMode.Open, FileAccess.ReadWrite,
            FileShare.ReadWrite, 0));

    public Task CreateContainer(string name, CancellationToken cancellationToken = default)
    {
        if (_currentPath == null)
        {
            throw new NotSupportedException("Creating a directory is not supported in the drive list");
        }

        ValidateName(name);
        Directory.CreateDirectory(GetItemPath(name));
        return Task.CompletedTask;
    }

    public Task Delete(string name, CancellationToken cancellationToken = default)
    {
        var path = GetItemPath(name);
        if (Directory.Exists(path))
        {
            Directory.Delete(path);
        }
        else
        {
            File.Delete(path);
        }

        return Task.CompletedTask;
    }

    public Task Rename(string name, string newName, CancellationToken cancellationToken = default)
    {
        ValidateName(newName);
        var path = GetItemPath(name);
        var newPath = GetItemPath(newName);
        var caseOnly = path.Equals(newPath, StringComparison.OrdinalIgnoreCase) &&
                       !path.Equals(newPath, StringComparison.Ordinal);
        if (!caseOnly && (File.Exists(newPath) || Directory.Exists(newPath)))
        {
            throw new IOException($"'{newName}' already exists");
        }

        if (Directory.Exists(path))
        {
            Directory.Move(path, newPath);
        }
        else
        {
            File.Move(path, newPath);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Attributes of local entries that can be changed: read-only, hidden, system and archive on Windows, none on
    /// other systems, where the properties dialog changes the permissions instead. None in the drive list.
    /// </summary>
    public Task<EntryAttributes> GetChangeableAttributes(CancellationToken cancellationToken = default) =>
        Task.FromResult(_currentPath == null ? EntryAttributes.None : ChangeableAttributes);

    public Task SetAttributes(string name, EntryAttributes attributes, CancellationToken cancellationToken = default)
    {
        var path = GetItemPath(name);
        var fileAttributes = File.GetAttributes(path);
        var changedAttributes = fileAttributes & ~(FileAttributes)ChangeableAttributes |
                                (FileAttributes)(attributes & ChangeableAttributes);
        if (changedAttributes != fileAttributes)
        {
            File.SetAttributes(path, changedAttributes);
        }

        return Task.CompletedTask;
    }

    /// <summary>Attributes of local entries that can be changed on the host OS.</summary>
    public static EntryAttributes ChangeableAttributes { get; } = OperatingSystem.IsWindows()
        ? EntryAttributes.ReadOnly | EntryAttributes.Hidden | EntryAttributes.System | EntryAttributes.Archive
        : EntryAttributes.None;

    public Task SetModifiedDate(string name, DateTime modifiedDate, CancellationToken cancellationToken = default)
    {
        var path = GetItemPath(name);
        var modifiedDateUtc = modifiedDate.Kind == DateTimeKind.Local ? modifiedDate.ToUniversalTime() : modifiedDate;
        if (Directory.Exists(path))
        {
            Directory.SetLastWriteTimeUtc(path, modifiedDateUtc);
        }
        else
        {
            File.SetLastWriteTimeUtc(path, modifiedDateUtc);
        }

        return Task.CompletedTask;
    }

    private const int BufferSize = 81920;

    /// <summary>
    /// Checks a new name of a local entry by the rules of the host OS (<see cref="Path.GetInvalidFileNameChars" />:
    /// e.g. <c>\ / : * ? " &lt; &gt; |</c> and characters below U+0020 on Windows, where ':' would otherwise write an
    /// alternate data stream; '/' and the zero character elsewhere), throwing <see cref="IOException" /> naming the
    /// invalid character, as it may not be visible.
    /// </summary>
    public static void ValidateName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);

        if (name.Length == 0 || name is "." or "..")
        {
            throw new IOException($"Invalid name '{name}'");
        }

        var invalidCharacters = Path.GetInvalidFileNameChars();
        var index = name.IndexOfAny(invalidCharacters);
        if (index >= 0)
        {
            var printableCharacters = string.Join(' ', invalidCharacters.Where(character => character >= ' '));
            var controlCharacters = invalidCharacters.Any(character => character is > '\0' and < ' ')
                ? "control characters"
                : "the zero character";
            throw new IOException($"Invalid name '{name}' (character U+{(int)name[index]:X4}), names can't " +
                                  $"contain {printableCharacters} or {controlCharacters} here");
        }
    }

    /// <summary>
    /// Path of an entry in the current directory. Entries can't be read or written in the drive list.
    /// </summary>
    private string GetItemPath(string name)
    {
        if (_currentPath == null)
        {
            throw new IOException("Entries can't be read or written in the drive list");
        }

        return Path.Combine(_currentPath, name);
    }

    private static Task<IEnumerable<IEntry>> GetDriveEntries() => 
        Task.FromResult(DriveInfo.GetDrives().Select(CreateEntry));

    private static Task<List<IEntry>> GetDirectoryEntries(string path)
    {
        var directoryInfo = new DirectoryInfo(path);
        var entries = new List<IEntry>();
        
        entries.AddRange(directoryInfo.GetDirectories().OrderBy(directory => directory.Name)
            .Select(CreateEntry));

        entries.AddRange(directoryInfo.GetFiles().OrderBy(directory => directory.Name)
            .Select(CreateEntry));
        
        return Task.FromResult(entries);
    }
    
    /// <summary>Drive with its size shown in the size column; a drive without media has no size.</summary>
    private static IEntry CreateEntry(DriveInfo driveInfo) =>
        new Entry(driveInfo.Name, EntryType.Container, GetTotalSize(driveInfo),
            displayName: GetDriveDisplayName(driveInfo.Name));

    /// <summary>
    /// Name of a drive shown in the drive list: on macOS and Linux drives are mount points starting with a slash
    /// (e.g. "/" and "/mnt/usb"), which is trimmed, as the TUI already shows a slash before directories ("//").
    /// </summary>
    public static string GetDriveDisplayName(string name) => name.StartsWith('/') ? name[1..] : name;

    private static long? GetTotalSize(DriveInfo driveInfo)
    {
        try
        {
            return driveInfo.IsReady ? driveInfo.TotalSize : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Directory without a size, shown as "&lt;DIR&gt;".</summary>
    private static IEntry CreateEntry(DirectoryInfo directoryInfo) =>
        new Entry(directoryInfo.Name, EntryType.Container, null, directoryInfo.LastWriteTimeUtc)
        {
            Attributes = GetAttributes(directoryInfo),
            UnixMode = GetUnixMode(directoryInfo)
        };

    private static IEntry CreateEntry(FileInfo fileInfo) =>
        new Entry(fileInfo.Name, EntryType.Item, fileInfo.Length, fileInfo.LastWriteTimeUtc)
        {
            Attributes = GetAttributes(fileInfo),
            UnixMode = GetUnixMode(fileInfo)
        };

    /// <summary>
    /// DOS/Windows attributes of a local entry on Windows, shown in the Attributes column (read while listing, so
    /// they're cheap), null on Linux and macOS, which have permissions instead.
    /// </summary>
    private static EntryAttributes? GetAttributes(FileSystemInfo info) => OperatingSystem.IsWindows()
        ? (EntryAttributes)info.Attributes & (EntryAttributes.ReadOnly | EntryAttributes.Hidden |
                                              EntryAttributes.System | EntryAttributes.Archive)
        : null;

    /// <summary>Permissions of a local entry on Linux and macOS, null on Windows.</summary>
    private static UnixFileMode? GetUnixMode(FileSystemInfo info)
    {
        if (OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            return info.UnixFileMode;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void SetCurrentPath(string? path)
    {
        _currentPath = path;
        _currentPathComponents = path == null
            ? []
            : Path.GetFullPath(path).Split(Path.DirectorySeparatorChar);
    }
}