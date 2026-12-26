namespace Hst.Commander.Abstractions;

/// <summary>
/// Volume creator filling the new volume with entries (e.g. an archive or SquashFS): the marked entries of the active pane, or all entries of its current location when none are marked. Hst Commander
/// shows the progress while creating and lets the user cancel it.
/// <see cref="IVolumeCreator.Create" /> creates an empty volume.
/// </summary>
public interface IContentVolumeCreator : IVolumeCreator
{
    /// <summary>
    /// True when the volume stores Amiga names, protection bits and comments (e.g. lha archives). The entries of
    /// a source not storing them, like a local directory, then have the ones of their UAE metadata
    /// (<see cref="IEntry.AmigaMetadata" />) and the metadata files are left out, unless turned off in the settings.
    /// When false, the source has them as UAE metadata files among its entries, like copying writes them.
    /// </summary>
    bool StoresAmigaMetadata => false;

    /// <summary>
    /// Writes the new volume with the entries to a stream, containers with everything in them. Like
    /// <see cref="IVolumeCreator.Create" />, throw <see cref="IOException" /> with a message for the user when it can't
    /// be created; the partially created file is deleted, also when cancelled.
    /// </summary>
    /// <param name="stream">Empty stream of the new file, seekable, readable and writable.</param>
    /// <param name="values">Values entered for the <see cref="IVolumeCreator.Fields" />.</param>
    /// <param name="source">
    /// Volume to read the entries from, used by nothing else while creating. Its current directory may be changed.
    /// </param>
    /// <param name="entries">Entries in the current directory of the source volume, without "..".</param>
    /// <param name="progress">Receives the progress, as often as suits the creator.</param>
    /// <param name="cancellationToken"></param>
    Task Create(Stream stream, VolumeCreatorValues values, IVolume source, IReadOnlyList<IEntry> entries,
        IProgress<VolumeCreatorProgress>? progress = null, CancellationToken cancellationToken = default);
}

/// <summary>Progress of creating a volume with an <see cref="IContentVolumeCreator" />.</summary>
/// <param name="CurrentName">Name of the item being added.</param>
/// <param name="CurrentBytes">Bytes read of the current item.</param>
/// <param name="CurrentSize">Size of the current item in bytes.</param>
/// <param name="CompletedBytes">Bytes added of all items, before compression.</param>
/// <param name="TotalBytes">Total size of all items in bytes.</param>
/// <param name="CompletedItems">Number of items added.</param>
/// <param name="TotalItems">Total number of items to add.</param>
public sealed record VolumeCreatorProgress(
    string CurrentName,
    long CurrentBytes,
    long CurrentSize,
    long CompletedBytes,
    long TotalBytes,
    int CompletedItems,
    int TotalItems);
