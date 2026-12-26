using System.Runtime.CompilerServices;
using Hst.Commander.Abstractions;

namespace Hst.Commander.Core.Volumes;

/// <summary>
///     Read-only view of a volume not storing Amiga metadata, e.g. a local directory, showing its entries with the Amiga
///     names, protection bits and comments of their UAE metadata and without the metadata files. Used to fill volumes
///     storing Amiga metadata (<see cref="IContentVolumeCreator.StoresAmigaMetadata" />), like copying to them does.
/// </summary>
internal sealed class UaeSourceVolume(IVolume source) : IVolume
{
    private const string ReadOnlyMessage = "The source volume is read-only";

    /// <summary>Names in the source by Amiga name of the directories listed, by path.</summary>
    private readonly Dictionary<string, Dictionary<string, string>> _names = [];

    public string Name => source.Name;

    public IReadOnlyList<string> CurrentPathComponents => source.CurrentPathComponents;

    public Task<bool> SupportsAmigaMetadata(CancellationToken cancellationToken = default) => Task.FromResult(true);

    /// <summary>Entries of the current directory as this volume lists them, only the ones given.</summary>
    public async Task<IReadOnlyList<IEntry>> GetEntriesAsync(IEnumerable<IEntry> entries,
        CancellationToken cancellationToken)
    {
        var sourceEntries = await source.ListEntries(cancellationToken).ToListAsync(cancellationToken);
        return await MapAsync(sourceEntries, entries, cancellationToken);
    }

    public async IAsyncEnumerable<IEntry> ListEntries(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var entries = await source.ListEntries(cancellationToken).ToListAsync(cancellationToken);
        foreach (var entry in await MapAsync(entries, entries, cancellationToken))
        {
            yield return entry;
        }
    }

    private async Task<IReadOnlyList<IEntry>> MapAsync(IReadOnlyCollection<IEntry> sourceEntries,
        IEnumerable<IEntry> entries, CancellationToken cancellationToken)
    {
        var metadata = await UaeMetadataReader.ReadAsync(source, sourceEntries, true, cancellationToken);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var mapped = new List<IEntry>();
        foreach (var entry in entries)
        {
            if (entry.Type == EntryType.Item && metadata.IsMetadataFile(entry.Name))
            {
                continue;
            }

            var node = metadata.Find(entry.Name);
            var name = node?.AmigaName ?? entry.Name;
            names[name] = entry.Name;
            mapped.Add(new AmigaEntry(name, entry.Type, entry.Size, entry.ModifiedDate,
                entry.AmigaMetadata ?? node?.Metadata));
        }

        _names[GetPath()] = names;
        return mapped;
    }

    public async Task ChangeDirectory(IEnumerable<string> pathComponents,
        CancellationToken cancellationToken = default)
    {
        foreach (var pathComponent in pathComponents)
        {
            await source.ChangeDirectory([GetSourceName(pathComponent)], cancellationToken);
        }
    }

    public Task<Stream> OpenRead(string name, CancellationToken cancellationToken = default) =>
        source.OpenRead(GetSourceName(name), cancellationToken);

    public long? GetReadOrder(string name) => source.GetReadOrder(GetSourceName(name));

    private string GetPath() => string.Join('\0', source.CurrentPathComponents);

    private string GetSourceName(string name) =>
        _names.TryGetValue(GetPath(), out var names) ? names.GetValueOrDefault(name, name) : name;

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

    private sealed record AmigaEntry(string Name, EntryType Type, long? Size, DateTime? ModifiedDate,
        AmigaMetadata? AmigaMetadata) : IEntry;
}
