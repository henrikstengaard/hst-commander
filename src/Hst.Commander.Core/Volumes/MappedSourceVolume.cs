using System.Runtime.CompilerServices;
using Hst.Commander.Abstractions;

namespace Hst.Commander.Core.Volumes;

/// <summary>
///     Read-only view of a volume listing its entries with other names, used to fill volumes created with an
///     <see cref="IContentVolumeCreator" />. A directory is listed once, so its names stay the same.
/// </summary>
internal abstract class MappedSourceVolume(IVolume source) : IVolume
{
    private const string ReadOnlyMessage = "The source volume is read-only";

    /// <summary>Directories listed, by path in the source.</summary>
    private readonly Dictionary<string, MappedDirectory> _directories = [];

    protected IVolume Source => source;

    public string Name => source.Name;

    public IReadOnlyList<string> CurrentPathComponents => source.CurrentPathComponents;

    public abstract Task<bool> SupportsAmigaMetadata(CancellationToken cancellationToken = default);

    /// <summary>Entries of the current directory as this volume lists them, only the ones given.</summary>
    public async Task<IReadOnlyList<IEntry>> GetEntriesAsync(IEnumerable<IEntry> entries,
        CancellationToken cancellationToken)
    {
        var sourceEntries = await source.ListEntries(cancellationToken).ToListAsync(cancellationToken);
        return (await MapDirectoryAsync(sourceEntries, entries, cancellationToken)).Entries;
    }

    public async IAsyncEnumerable<IEntry> ListEntries(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (!_directories.TryGetValue(GetPath(), out var directory))
        {
            var entries = await source.ListEntries(cancellationToken).ToListAsync(cancellationToken);
            directory = await MapDirectoryAsync(entries, entries, cancellationToken);
        }

        foreach (var entry in directory.Entries)
        {
            yield return entry;
        }
    }

    private async Task<MappedDirectory> MapDirectoryAsync(IReadOnlyCollection<IEntry> sourceEntries,
        IEnumerable<IEntry> entries, CancellationToken cancellationToken)
    {
        var directory = new MappedDirectory();
        await MapAsync(directory, sourceEntries,
            entries.Where(entry => !entry.Name.Equals(Paths.Parent, StringComparison.Ordinal)), cancellationToken);
        _directories[GetPath()] = directory;
        return directory;
    }

    /// <summary>Adds the entries of the source's current directory to a directory of this volume.</summary>
    /// <param name="directory">Directory to add to.</param>
    /// <param name="sourceEntries">All entries of the source's current directory.</param>
    /// <param name="entries">The entries to add.</param>
    /// <param name="cancellationToken"></param>
    protected abstract Task MapAsync(MappedDirectory directory, IReadOnlyCollection<IEntry> sourceEntries,
        IEnumerable<IEntry> entries, CancellationToken cancellationToken);

    public async Task ChangeDirectory(IEnumerable<string> pathComponents,
        CancellationToken cancellationToken = default)
    {
        foreach (var pathComponent in pathComponents)
        {
            await source.ChangeDirectory([GetSourceName(pathComponent)], cancellationToken);
        }
    }

    public Task<Stream> OpenRead(string name, CancellationToken cancellationToken = default) =>
        GetContents(name) is { } contents
            ? Task.FromResult<Stream>(new MemoryStream(contents, false))
            : source.OpenRead(GetSourceName(name), cancellationToken);

    public long? GetReadOrder(string name) =>
        GetContents(name) == null ? source.GetReadOrder(GetSourceName(name)) : null;

    private string GetPath() => string.Join('\0', source.CurrentPathComponents);

    private string GetSourceName(string name) =>
        _directories.TryGetValue(GetPath(), out var directory) ? directory.Names.GetValueOrDefault(name, name) : name;

    private byte[]? GetContents(string name) =>
        _directories.TryGetValue(GetPath(), out var directory) ? directory.Files.GetValueOrDefault(name) : null;

    public Task<Stream> OpenWrite(string name, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException(ReadOnlyMessage);

    public Task CreateContainer(string name, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException(ReadOnlyMessage);

    public Task Delete(string name, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException(ReadOnlyMessage);

    public Task Rename(string name, string newName, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException(ReadOnlyMessage);

    public Task SetModifiedDate(string name, DateTime modifiedDate, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException(ReadOnlyMessage);

    /// <summary>Entries of a directory of the source with the names they have in this volume.</summary>
    protected sealed class MappedDirectory
    {
        public List<IEntry> Entries { get; } = [];

        /// <summary>Names in the source by name in this volume.</summary>
        public Dictionary<string, string> Names { get; } = new(StringComparer.Ordinal);

        /// <summary>Contents of the files only in this volume.</summary>
        public Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);

        /// <summary>Adds an entry of the source.</summary>
        public void Add(IEntry entry, string name, AmigaMetadata? metadata)
        {
            Names[name] = entry.Name;
            Entries.Add(new MappedEntry(name, entry.Type, entry.Size, entry.ModifiedDate, metadata));
        }

        /// <summary>Adds a file that isn't in the source, replacing an entry with its name.</summary>
        public void AddFile(string name, byte[] contents)
        {
            Entries.RemoveAll(entry => entry.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            Files[name] = contents;
            Entries.Add(new MappedEntry(name, EntryType.Item, contents.Length, DateTime.UtcNow, null));
        }
    }

    private sealed record MappedEntry(string Name, EntryType Type, long? Size, DateTime? ModifiedDate,
        AmigaMetadata? AmigaMetadata) : IEntry;
}
