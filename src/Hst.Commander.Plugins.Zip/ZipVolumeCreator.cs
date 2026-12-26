using Hst.Commander.Abstractions;

namespace Hst.Commander.Plugins.Zip;

/// <summary>
/// Creates a zip archive (F9) from entries, with their names, contents and modified dates, compressed with deflate.
/// Files can be added to the archive afterwards (see <see cref="ZipVolume" />).
/// </summary>
public class ZipVolumeCreator : IContentVolumeCreator
{
    public string Name => "Zip archive";

    public string Description => "Zip archive of the marked or all entries";

    public string FileExtension => ".zip";

    public IReadOnlyList<VolumeCreatorField> Fields { get; } = [];

    /// <summary>Creates an empty archive: only the end of central directory record.</summary>
    public Task Create(Stream stream, VolumeCreatorValues values, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        ZipFormat.WriteCentralDirectory(stream, [], 0, []);
        return Task.CompletedTask;
    }

    public async Task Create(Stream stream, VolumeCreatorValues values, IVolume source, IReadOnlyList<IEntry> entries,
        IProgress<VolumeCreatorProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(entries);

        var creatorSource = new VolumeCreatorSource(source, progress, cancellationToken);
        var records = new List<ZipRecord>();
        long offset = 0;
        foreach (var item in await creatorSource.ListAsync(entries))
        {
            cancellationToken.ThrowIfCancellationRequested();
            ZipVolume.ValidateName(item.Entry.Name);
            var record = ZipVolume.CreateRecord(item.Path, item.IsDirectory,
                item.Entry.ModifiedDate ?? DateTime.UtcNow);
            if (item.IsDirectory)
            {
                (record, offset) = ZipVolume.WriteEntry(stream, offset, record, null);
            }
            else
            {
                await using var data = await creatorSource.OpenReadAsync(item);
                (record, offset) = ZipVolume.WriteEntry(stream, offset, record, data);
            }

            records.Add(record);
        }

        ZipFormat.WriteCentralDirectory(stream, records, offset, []);
    }
}
