using Hst.Commander.Abstractions;

namespace Hst.Commander.Core.Volumes;

/// <summary>
///     Read-only view of a volume not storing Amiga metadata, e.g. a local directory, showing its entries with the Amiga
///     names, protection bits and comments of their UAE metadata and without the metadata files. Used to fill volumes
///     storing Amiga metadata (<see cref="IContentVolumeCreator.StoresAmigaMetadata" />), like copying to them does.
/// </summary>
internal sealed class UaeSourceVolume(IVolume source) : MappedSourceVolume(source)
{
    public override Task<bool> SupportsAmigaMetadata(CancellationToken cancellationToken = default) =>
        Task.FromResult(true);

    protected override async Task MapAsync(MappedDirectory directory, IReadOnlyCollection<IEntry> sourceEntries,
        IEnumerable<IEntry> entries, CancellationToken cancellationToken)
    {
        var metadata = await UaeMetadataReader.ReadAsync(Source, sourceEntries, true, cancellationToken);
        foreach (var entry in entries)
        {
            if (entry.Type == EntryType.Item && metadata.IsMetadataFile(entry.Name))
            {
                continue;
            }

            var node = metadata.Find(entry.Name);
            directory.Add(entry, node?.AmigaName ?? entry.Name, entry.AmigaMetadata ?? node?.Metadata);
        }
    }
}
