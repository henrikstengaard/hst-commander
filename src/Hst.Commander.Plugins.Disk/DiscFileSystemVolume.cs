using System.Runtime.CompilerServices;
using System.Text;
using DiscUtils;
using DiscUtils.Ext;
using DiscUtils.Fat;
using Hst.Commander.Abstractions;

namespace Hst.Commander.Plugins.Disk;

/// <summary>
/// Volume browsing a file system read by DiscUtils, e.g. FAT, exFAT, NTFS or ext4 of a partition, writable when the file
/// system is (FAT, exFAT and NTFS mounted from a writable stream; ext2/3/4, XFS, Btrfs, HFS+, SquashFS and UDF are
/// read-only). Names are case-insensitive like FAT, exFAT and
/// NTFS, or case-sensitive like ext2/3/4 (DiscUtils lists ext names with characters Windows doesn't allow, e.g. ':',
/// replaced by '_', and opens them by those names). Entries have their attributes, which can be changed when writable.
/// Errors of the file system are thrown as <see cref="IOException" />.
/// </summary>
public sealed class DiscFileSystemVolume : IVolume, IDisposable
{
    private const char Separator = '\\';
    private static readonly char[] InvalidNameCharacters = ['\\', '/', ':', '*', '?', '"', '<', '>', '|'];

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>Maximum length of names on FAT, exFAT and NTFS in UTF-16 code units.</summary>
    private const int MaxNameLength = 255;

    /// <summary>Attributes of the file systems shown and changed as <see cref="EntryAttributes" />.</summary>
    private const EntryAttributes ChangeableAttributes =
        EntryAttributes.ReadOnly | EntryAttributes.Hidden | EntryAttributes.System | EntryAttributes.Archive;

    private readonly DiscFileSystem _fileSystem;
    private readonly bool _caseSensitive;
    private readonly string? _volumeLabel;
    private readonly IDisposable? _resource;
    private readonly VolumeSpace? _space;
    private readonly bool _utf8Names;

    /// <summary>
    /// Names read as Latin-1 that aren't UTF-8 and are shown as DiscUtils reads them (see <see cref="DecodeName" />).
    /// </summary>
    private readonly HashSet<string> _latin1Names = new(StringComparer.Ordinal);

    private List<string> _currentPathComponents = [];

    /// <param name="name">Name of the volume.</param>
    /// <param name="fileSystem">File system at its root, disposed with the volume.</param>
    /// <param name="caseSensitive">True for case-sensitive file systems (e.g. ext2/3/4), false for FAT, exFAT and NTFS.</param>
    /// <param name="volumeLabel">
    /// Volume label for file systems whose DiscUtils implementation doesn't read it (exFAT), null to read it from the
    /// file system.
    /// </param>
    /// <param name="resource">Resource disposed with the volume after the file system, e.g. a virtual disk.</param>
    /// <param name="space">
    /// Free space and size of a read-only file system whose DiscUtils implementation doesn't tell them (XFS), null to
    /// read them from the file system.
    /// </param>
    /// <param name="utf8Names">
    /// True for file systems storing names in UTF-8 whose DiscUtils implementation reads them as Latin-1 (SquashFS).
    /// Only for read-only file systems.
    /// </param>
    public DiscFileSystemVolume(string name, DiscFileSystem fileSystem, bool caseSensitive = false,
        string? volumeLabel = null, IDisposable? resource = null, VolumeSpace? space = null,
        bool utf8Names = false)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);

        Name = name;
        _fileSystem = fileSystem;
        _caseSensitive = caseSensitive;
        _volumeLabel = volumeLabel;
        _resource = resource;
        _space = space;
        _utf8Names = utf8Names;
    }

    private StringComparer NameComparer => _caseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    public string Name { get; }

    public IReadOnlyList<string> CurrentPathComponents => _currentPathComponents.ToList();

    /// <summary>Name of the file system, e.g. "Microsoft FAT".</summary>
    public string FileSystemName => _fileSystem.FriendlyName;

    /// <summary>Volume label of the file system, e.g. "EMU68BOOT".</summary>
    public string VolumeLabel => _volumeLabel ?? Run(() => _fileSystem.VolumeLabel ?? string.Empty);

    /// <summary>
    /// Size of the file system in bytes; null when the file system doesn't tell it. DiscUtils returns too small a size
    /// for ext2/3/4 (less than the free space), so it's the number of blocks times the block size.
    /// </summary>
    public long? Size => _space?.Total ?? RunIfSupported(() => _fileSystem is ExtFileSystem extFileSystem
        ? extFileSystem.TotalClusters * extFileSystem.ClusterSize
        : _fileSystem.Size);

    /// <summary>Free space of the file system in bytes; null when the file system doesn't tell it.</summary>
    public long? Free => _space?.Free ?? RunIfSupported(() => _fileSystem.AvailableSpace);

    public Task<VolumeSpace?> GetSpace(CancellationToken cancellationToken = default) =>
        Task.FromResult(Size is { } size && Free is { } free ? new VolumeSpace(Math.Clamp(free, 0, size), size) : null);

    /// <summary>
    /// Runs a file system operation like <see cref="Run{T}" />, null when the file system doesn't support it (e.g. the
    /// size of XFS).
    /// </summary>
    private static long? RunIfSupported(Func<long> operation)
    {
        try
        {
            return Run(operation);
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    public async IAsyncEnumerable<IEntry> ListEntries(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var entries = Run(() =>
        {
            var directoryInfo = _fileSystem.GetDirectoryInfo(GetPath(_currentPathComponents));
            return directoryInfo.GetDirectories()
                .Select(directory => (IEntry)new DiscEntry(DecodeName(directory.Name), EntryType.Container, null,
                    directory.LastWriteTimeUtc, ToEntryAttributes(directory.Attributes)))
                .OrderBy(entry => entry.Name, NameComparer)
                .Concat(directoryInfo.GetFiles()
                    .Select(file => new DiscEntry(DecodeName(file.Name), EntryType.Item, file.Length, file.LastWriteTimeUtc,
                        ToEntryAttributes(file.Attributes)))
                    .OrderBy(entry => entry.Name, NameComparer))
                .ToList();
        });

        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return entry;
        }

        await Task.CompletedTask;
    }

    public Task ChangeDirectory(IEnumerable<string> pathComponents, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pathComponents);

        var changedPathComponents = _currentPathComponents.ToList();
        foreach (var pathComponent in pathComponents)
        {
            if (pathComponent.Equals(Paths.Root, StringComparison.OrdinalIgnoreCase))
            {
                changedPathComponents.Clear();
            }
            else if (pathComponent.Equals(Paths.Parent, StringComparison.OrdinalIgnoreCase))
            {
                if (changedPathComponents.Count > 0)
                {
                    changedPathComponents.RemoveAt(changedPathComponents.Count - 1);
                }
            }
            else
            {
                var info = FindEntry(changedPathComponents, pathComponent);
                if (info is not { IsDirectory: true })
                {
                    throw new DirectoryNotFoundException($"Directory '{pathComponent}' not found");
                }

                changedPathComponents.Add(info.Name);
            }
        }

        _currentPathComponents = changedPathComponents;
        return Task.CompletedTask;
    }

    public Task<Stream> OpenRead(string name, CancellationToken cancellationToken = default)
    {
        if (FindEntry(_currentPathComponents, name) is not { IsDirectory: false } fileInfo)
        {
            throw new FileNotFoundException($"File '{name}' not found");
        }

        return Task.FromResult<Stream>(Run(() =>
            _fileSystem.OpenFile(GetPath(fileInfo.Name), FileMode.Open, FileAccess.Read)));
    }

    public Task<Stream> OpenWrite(string name, CancellationToken cancellationToken = default)
    {
        ThrowIfReadOnly();
        ValidateName(name);
        ValidateFatName(name);

        var info = FindEntry(_currentPathComponents, name);
        if (info is { IsDirectory: true })
        {
            throw new IOException($"'{info.Name}' is a directory");
        }

        return Task.FromResult<Stream>(Run(() =>
            _fileSystem.OpenFile(GetPath(info?.Name ?? name), FileMode.Create, FileAccess.ReadWrite)));
    }

    public Task CreateContainer(string name, CancellationToken cancellationToken = default)
    {
        ThrowIfReadOnly();
        ValidateName(name);
        ValidateFatName(name);

        switch (FindEntry(_currentPathComponents, name))
        {
            case { IsDirectory: true }:
                return Task.CompletedTask;
            case { } info:
                throw new IOException($"'{info.Name}' already exists");
        }

        Run(() => _fileSystem.CreateDirectory(GetPath(name)));
        return Task.CompletedTask;
    }

    public Task Delete(string name, CancellationToken cancellationToken = default)
    {
        ThrowIfReadOnly();

        switch (FindEntry(_currentPathComponents, name))
        {
            case { IsDirectory: true } directoryInfo:
                Run(() =>
                {
                    var path = GetPath(directoryInfo.Name);
                    if (_fileSystem.GetFileSystemEntries(path).Any())
                    {
                        throw new IOException($"Directory '{directoryInfo.Name}' is not empty");
                    }

                    _fileSystem.DeleteDirectory(path);
                });
                break;
            case { } info:
                Run(() => _fileSystem.DeleteFile(GetPath(info.Name)));
                break;
            default:
                throw new FileNotFoundException($"Entry '{name}' not found");
        }

        return Task.CompletedTask;
    }

    public Task Rename(string name, string newName, CancellationToken cancellationToken = default)
    {
        ThrowIfReadOnly();
        ValidateName(newName);
        ValidateFatName(newName);

        var info = FindEntry(_currentPathComponents, name) ?? throw new FileNotFoundException($"Entry '{name}' not found");
        if (info.Name.Equals(newName, StringComparison.Ordinal))
        {
            return Task.CompletedTask;
        }

        // names are case-insensitive, so only the case is changed by renaming to a temporary name first
        if (!_caseSensitive && info.Name.Equals(newName, StringComparison.OrdinalIgnoreCase))
        {
            var temporaryName = GetTemporaryName();
            Move(info, info.Name, temporaryName);
            Move(info, temporaryName, newName);
        }
        else
        {
            if (FindEntry(_currentPathComponents, newName) is { } existingInfo)
            {
                throw new IOException($"'{existingInfo.Name}' already exists");
            }

            Move(info, info.Name, newName);
        }

        return Task.CompletedTask;
    }

    private void Move(FoundEntry info, string name, string newName) => Run(() =>
    {
        if (info.IsDirectory)
        {
            _fileSystem.MoveDirectory(GetPath(name), GetPath(newName));
        }
        else
        {
            _fileSystem.MoveFile(GetPath(name), GetPath(newName), false);
        }
    });

    private string GetTemporaryName()
    {
        for (var number = 0;; number++)
        {
            var temporaryName = $"~hst-commander-{number}";
            if (FindEntry(_currentPathComponents, temporaryName) == null)
            {
                return temporaryName;
            }
        }
    }

    public Task SetModifiedDate(string name, DateTime modifiedDate, CancellationToken cancellationToken = default)
    {
        ThrowIfReadOnly();

        var info = FindEntry(_currentPathComponents, name) ?? throw new FileNotFoundException($"Entry '{name}' not found");
        var utcDate = modifiedDate.Kind == DateTimeKind.Local
            ? modifiedDate.ToUniversalTime()
            : DateTime.SpecifyKind(modifiedDate, DateTimeKind.Utc);
        Run(() => _fileSystem.SetLastWriteTimeUtc(GetPath(info.Name), utcDate));
        return Task.CompletedTask;
    }

    public Task<EntryAttributes> GetChangeableAttributes(CancellationToken cancellationToken = default) =>
        Task.FromResult(_fileSystem.CanWrite ? ChangeableAttributes : EntryAttributes.None);

    public Task SetAttributes(string name, EntryAttributes attributes, CancellationToken cancellationToken = default)
    {
        ThrowIfReadOnly();

        var info = FindEntry(_currentPathComponents, name) ?? throw new FileNotFoundException($"Entry '{name}' not found");
        var path = GetPath(info.Name);
        Run(() =>
        {
            var fileAttributes = _fileSystem.GetAttributes(path) & ~(FileAttributes)ChangeableAttributes;
            _fileSystem.SetAttributes(path, fileAttributes | (FileAttributes)(attributes & ChangeableAttributes));
        });
        return Task.CompletedTask;
    }

    private static EntryAttributes ToEntryAttributes(FileAttributes attributes) =>
        (EntryAttributes)attributes & ChangeableAttributes;

    /// <summary>
    /// Finds an entry in a directory, case-insensitive like FAT, exFAT and NTFS (preferring the exact name) or
    /// case-sensitive like ext2/3/4, with the name as stored. Null when not found or the name can't be in a path (a
    /// separator, "." or ".."); other characters are allowed, as names written by other tools may have them (e.g.
    /// DiscUtils allows a long FAT name starting with '*' or '?').
    /// </summary>
    private FoundEntry? FindEntry(IReadOnlyList<string> directoryPathComponents, string name)
    {
        if (name.Length == 0 || name.IndexOfAny(['\\', '/']) >= 0 || name is "." or "..")
        {
            return null;
        }

        return Run(() =>
        {
            var directoryInfo = _fileSystem.GetDirectoryInfo(GetPath(directoryPathComponents));
            var entries = directoryInfo.GetDirectories().Select(info => new FoundEntry(DecodeName(info.Name), true))
                .Concat(directoryInfo.GetFiles().Select(info => new FoundEntry(DecodeName(info.Name), false)))
                .ToList();
            return entries.FirstOrDefault(entry => entry.Name.Equals(name, StringComparison.Ordinal)) ??
                   (_caseSensitive
                       ? null
                       : entries.FirstOrDefault(entry => entry.Name.Equals(name, StringComparison.OrdinalIgnoreCase)));
        });
    }

    private string GetPath(string name) => GetPath([.._currentPathComponents, name]);

    private string GetPath(IEnumerable<string> pathComponents) =>
        string.Join(Separator, pathComponents.Select(EncodeName));

    /// <summary>
    /// Name of an entry read by DiscUtils, decoded from UTF-8 when it reads the names as Latin-1. A name that isn't UTF-8
    /// is kept, and remembered for <see cref="EncodeName" />.
    /// </summary>
    private string DecodeName(string name)
    {
        if (!_utf8Names || Ascii.IsValid(name))
        {
            return name;
        }

        try
        {
            return StrictUtf8.GetString(Encoding.Latin1.GetBytes(name));
        }
        catch (DecoderFallbackException)
        {
            _latin1Names.Add(name);
            return name;
        }
    }

    /// <summary>Name DiscUtils finds an entry by, the reverse of <see cref="DecodeName" />.</summary>
    private string EncodeName(string name) => !_utf8Names || _latin1Names.Contains(name)
        ? name
        : Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(name));

    /// <summary>
    /// Checks a new name: FAT, exFAT, NTFS and DiscUtils don't allow the invalid characters and characters below
    /// U+0020, while other characters (e.g. U+007F-U+009F, which <see cref="char.IsControl(char)" /> counts as control
    /// characters) are allowed. The message names the invalid character, as it may not be visible. Names can be up to
    /// 255 UTF-16 code units long, so a character outside the BMP (e.g. an emoji) counts as two.
    /// </summary>
    private static void ValidateName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);

        if (name.Length == 0 || name is "." or "..")
        {
            throw new IOException($"Invalid name '{name}'");
        }

        var index = name.AsSpan().IndexOfAny(InvalidNameCharacters);
        if (index < 0)
        {
            index = name.AsSpan().IndexOfAnyInRange('\0', (char)0x1F);
        }

        if (index >= 0)
        {
            throw new IOException(
                $"Invalid name '{name}' (character U+{(int)name[index]:X4}), names can't contain " +
                $"{string.Join(' ', InvalidNameCharacters)} or control characters");
        }

        // DiscUtils writes longer exFAT names with their length and the number of directory entries cut to a byte, so
        // other systems (e.g. Windows) see a damaged directory; FAT and NTFS have the same maximum
        if (name.Length > MaxNameLength)
        {
            throw new IOException(
                $"Name '{name}' is longer than {MaxNameLength} characters, the maximum of the file system");
        }
    }

    /// <summary>
    /// Checks a new name on FAT, which can't end with '.': DiscUtils (like Windows and Linux) drops trailing dots, so
    /// the entry couldn't be found by its name afterwards, and writing e.g. "h." in a directory with "h" would add a
    /// second "h" entry, after which the file system can't be mounted. exFAT and NTFS keep trailing dots.
    /// </summary>
    private void ValidateFatName(string name)
    {
        if (_fileSystem is FatFileSystem && name.EndsWith('.'))
        {
            throw new IOException($"Invalid name '{name}', names on FAT can't end with '.'");
        }
    }

    private void ThrowIfReadOnly()
    {
        if (!_fileSystem.CanWrite)
        {
            throw new NotSupportedException($"The file system ({FileSystemName}) is read-only");
        }
    }

    /// <summary>Runs a file system operation, throwing its errors as <see cref="IOException" />.</summary>
    private static T Run<T>(Func<T> operation)
    {
        try
        {
            return operation();
        }
        catch (Exception exception) when (IsFileSystemError(exception))
        {
            throw new IOException(exception.Message, exception);
        }
    }

    /// <summary>Runs a file system operation, throwing its errors as <see cref="IOException" />.</summary>
    private static void Run(Action operation) => Run(() =>
    {
        operation();
        return true;
    });

    private static bool IsFileSystemError(Exception exception) =>
        exception is not (IOException or NotSupportedException or OperationCanceledException);

    public void Dispose()
    {
        _fileSystem.Dispose();
        _resource?.Dispose();
    }

    /// <summary>Entry found in a directory, with its name as stored.</summary>
    private sealed record FoundEntry(string Name, bool IsDirectory);

    private sealed record DiscEntry(string Name, EntryType Type, long? Size, DateTime? ModifiedDate,
        EntryAttributes? Attributes) : IEntry;
}
