using Hst.Commander.Abstractions;

namespace Hst.Commander.Plugins.Disk;

/// <summary>
/// Volume creator creating a SquashFS file system compressed with xz (.sqxz) from entries, written by
/// <see cref="SquashFsWriter" /> and opened by <see cref="FileSystemFileVolumeProvider" />. SquashFS is read-only, so
/// files can't be added afterwards.
/// </summary>
public class SquashFsVolumeCreator : IContentVolumeCreator
{
    public string Name => "SquashFS image (xz)";

    public string Description => "Read-only compressed image of the marked or all entries";

    public string FileExtension => ".sqxz";

    public IReadOnlyList<VolumeCreatorField> Fields { get; } = [];

    /// <summary>Creates an empty file system.</summary>
    public Task Create(Stream stream, VolumeCreatorValues values, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        return SquashFsWriter.WriteAsync(stream, null, [], null, cancellationToken);
    }

    public Task Create(Stream stream, VolumeCreatorValues values, IVolume source, IReadOnlyList<IEntry> entries,
        IProgress<VolumeCreatorProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(entries);

        return SquashFsWriter.WriteAsync(stream, source, entries, progress, cancellationToken);
    }
}
