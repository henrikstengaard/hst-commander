using Hst.Commander.Abstractions;
using Hst.Compression.Lha;

namespace Hst.Commander.Plugins.LhaLzx;

/// <summary>
/// Creates a lha archive (F9) from entries as Amiga entries with header level 2, with their names, contents, modified
/// dates, protection bits and comments, compressed with -lh5-. Files can be added to the archive afterwards (see
/// <see cref="LhaVolume" />).
/// </summary>
public class LhaVolumeCreator : IContentVolumeCreator
{
    public string Name => "Lha archive";

    public string Description => "Lha archive (Amiga format) of the marked or all entries";

    public string FileExtension => ".lha";

    public bool StoresAmigaMetadata => true;

    public IReadOnlyList<VolumeCreatorField> Fields { get; } = [];

    /// <summary>Creates an empty archive: only the end of archive marker, a zero byte.</summary>
    public async Task Create(Stream stream, VolumeCreatorValues values, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        await stream.WriteAsync(new byte[] { 0 }, cancellationToken);
    }

    public async Task Create(Stream stream, VolumeCreatorValues values, IVolume source, IReadOnlyList<IEntry> entries,
        IProgress<VolumeCreatorProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(entries);

        var creatorSource = new VolumeCreatorSource(source, progress, cancellationToken);
        using var lhaWriter = new LhaWriter(stream, LhaVolume.CreateWriterOptions(LhaVolume.DefaultHeaderLevel), true);
        foreach (var item in await creatorSource.ListAsync(entries))
        {
            cancellationToken.ThrowIfCancellationRequested();
            LhaVolume.ValidateName(item.Entry.Name);
            var name = LhaVolume.GetLhaName(item.Path, item.IsDirectory, string.Empty);
            var options = new LhaEntryOptions
            {
                LastModified = LhaVolume.ToUtc(item.Entry.ModifiedDate ?? DateTime.UtcNow),
                Attributes = (item.Entry.AmigaMetadata?.ProtectionBits ?? 0) & 0xff,
                Comment = item.Entry.AmigaMetadata?.Comment ?? string.Empty
            };
            try
            {
                if (item.IsDirectory)
                {
                    lhaWriter.AddDirectory(name, options);
                    continue;
                }

                await using var data = await creatorSource.OpenReadAsync(item);
                if (data.Length > uint.MaxValue)
                {
                    throw new IOException($"'{item.Entry.Name}' is larger than 4 GB, the maximum of lha archives");
                }

                lhaWriter.AddFile(name, data, options);
            }
            catch (ArgumentException exception)
            {
                // the path is too long for the header
                throw new IOException($"'{string.Join('/', item.Path)}' can't be added: {exception.Message}",
                    exception);
            }
        }

        lhaWriter.Finish();
    }
}
