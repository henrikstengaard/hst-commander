using Hst.Commander.Abstractions;

namespace Hst.Commander.Core.Volumes;

/// <summary>
///     Read-only view of a volume showing the Amiga names, protection bits and comments of its entries as UAE metadata:
///     names that need it are normal names and each directory has metadata files made for its entries. Used to fill
///     volumes not storing Amiga metadata, like copying to them does: metadata comes from directories storing it (e.g.
///     Amiga disks and lha archives), otherwise from the UAE metadata of the entries, which is written again for only the
///     entries shown. Entries without metadata keep their names.
/// </summary>
/// <param name="source">Volume to show the entries of.</param>
/// <param name="format">
///     Format of the metadata; with <see cref="UaeMetadataFormat.None" />, invalid characters in names of directories
///     storing Amiga metadata are replaced and entries of others are shown as they are.
/// </param>
internal sealed class UaeTargetVolume(IVolume source, UaeMetadataFormat format) : MappedSourceVolume(source)
{
    public override Task<bool> SupportsAmigaMetadata(CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    protected override async Task MapAsync(MappedDirectory directory, IReadOnlyCollection<IEntry> sourceEntries,
        IEnumerable<IEntry> entries, CancellationToken cancellationToken)
    {
        var mappedEntries = entries.ToList();
        var storesMetadata = await Source.SupportsAmigaMetadata(cancellationToken);
        var metadata = storesMetadata || format == UaeMetadataFormat.None
            ? UaeDirectoryMetadata.Empty
            : await UaeMetadataReader.ReadAsync(Source, sourceEntries, true, cancellationToken);

        // the metadata files are made in memory, as if the entries were copied to an empty directory
        var metadataVolume = new MetadataFileVolume();
        var writer = await UaeMetadataWriter.CreateAsync(metadataVolume, format, cancellationToken);

        // names used as they are come first, so a normal name made for another entry isn't one of them
        foreach (var entry in mappedEntries.Where(entry => !UaeMetadataWriter.RequiresNormalName(format, entry.Name)))
        {
            writer.GetName(entry.Name);
        }

        foreach (var entry in mappedEntries)
        {
            if (entry.Type == EntryType.Item && metadata.IsMetadataFile(entry.Name))
            {
                continue;
            }

            var node = metadata.Find(entry.Name);
            // entries can have Amiga metadata in a volume not storing it for all entries, e.g. in a zip archive
            if (!storesMetadata && node == null && entry.AmigaMetadata == null)
            {
                directory.Add(entry, entry.Name, null);
                continue;
            }

            var amigaName = node?.AmigaName ?? entry.Name;
            var name = writer.GetName(amigaName);
            directory.Add(entry, name, null);
            await writer.SetAsync(metadataVolume, amigaName, name, entry.AmigaMetadata ?? node?.Metadata,
                entry.ModifiedDate, cancellationToken);
        }

        await writer.FlushAsync(metadataVolume, cancellationToken);
        foreach (var (name, contents) in metadataVolume.Files)
        {
            directory.AddFile(name, contents);
        }
    }
}
