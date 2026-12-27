namespace Hst.Commander.Abstractions;

/// <summary>
/// Item or container in a volume, listed by <see cref="IVolume.ListEntries" />.
/// </summary>
public interface IEntry
{
    /// <summary>
    /// Name of the entry in its directory, used in paths and by the members of <see cref="IVolume" />.
    /// </summary>
    string Name { get; }

    /// <summary>
    /// Whether the entry is a container (e.g. a directory or a partition) or an item (e.g. a file).
    /// </summary>
    EntryType Type { get; }

    /// <summary>
    /// Size in bytes of an item, or of a container that is a volume or a disk, e.g. a drive, a partition table or a partition, shown in the size
    /// column. Null for other containers (shown as "&lt;DIR&gt;") and items of unknown size.
    /// </summary>
    long? Size { get; }

    /// <summary>
    /// Date the entry was last modified, preferably in UTC (<see cref="DateTimeKind.Utc" />); dates of kind
    /// unspecified are treated as UTC, local dates are converted. Null when unknown.
    /// </summary>
    DateTime? ModifiedDate { get; }

    /// <summary>
    /// Name shown in the panes and at the top of the properties dialog, e.g. "1 - DH0 - Workbench" for the RDB
    /// partition named "1" with drive name DH0 and volume name Workbench. Paths and file operations always use
    /// <see cref="Name" />. Defaults to the name.
    /// </summary>
    string DisplayName => Name;

    /// <summary>
    /// Details shown in the properties dialog that only the volume knows, e.g. the partition number, drive name and
    /// volume name of an RDB partition. Defaults to null (none).
    /// </summary>
    EntryDetails? Details => null;

    /// <summary>
    /// True for a container that is the root of a volume of its own, e.g. a partition of a hard disk image, which can
    /// hold its own icon inside it (see <see cref="IIconProvider.GetVolumeIconFileName" />). Defaults to false.
    /// </summary>
    bool IsVolume => false;

    /// <summary>
    /// Amiga protection bits and comment of an entry in an Amiga file system, null for volumes without them (see
    /// <see cref="IVolume.SupportsAmigaMetadata" />). Volumes not storing them for all entries can have them for some,
    /// e.g. entries added to a zip archive on an Amiga; they are copied like those of an Amiga file system. Defaults to
    /// null.
    /// </summary>
    AmigaMetadata? AmigaMetadata => null;

    /// <summary>
    /// DOS/Windows attributes of an entry, e.g. in a FAT or NTFS partition, null for volumes without them. Shown as
    /// check boxes in the properties dialog, which can change them when <see cref="IVolume.GetChangeableAttributes" />
    /// has them. Defaults to null.
    /// </summary>
    EntryAttributes? Attributes => null;
}
