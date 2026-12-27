using System.Text;
using Hst.Commander.Abstractions;

namespace Hst.Commander.Plugins.Zip;

/// <summary>
/// Reads and changes the Amiga protection bits, comments and names of entries added to a zip archive on an Amiga, as
/// Info-ZIP's Amiga zip and unzip store them: the entry is made by host system 1, the high 16 bits of its external
/// attributes are the protection bits and its comment is the comment of the entry ("zip -N"). Names and comments are
/// ISO 8859-1, unless the UTF-8 flag is set.
/// </summary>
internal static class ZipAmiga
{
    private const int HostSystem = 1;
    private const int ProtectionBitsMask = 0xff;

    /// <summary>Bits of r, w, e and d, set by Info-ZIP when allowed but on Amiga disks when not allowed.</summary>
    private const int ReadWriteExecuteDelete = 0x0f;

    private const uint ReadOnlyAttribute = 0x01;
    private const int WriteBit = 0x04;

    /// <summary>True when an entry was added on an Amiga, so it has Amiga metadata.</summary>
    public static bool IsAmiga(ZipRecord record) => record.VersionMadeBy >> 8 == HostSystem;

    private static Encoding GetEncoding(ZipRecord record) =>
        (record.Flags & ZipFormat.Utf8Flag) != 0 ? Encoding.UTF8 : Encoding.Latin1;

    /// <summary>Name of an Amiga entry.</summary>
    public static string GetFullName(ZipRecord record) => GetEncoding(record).GetString(record.NameBytes);

    /// <summary>Protection bits as Amiga file systems store them and comment of an Amiga entry.</summary>
    public static AmigaMetadata GetMetadata(ZipRecord record)
    {
        var attributes = record.ExternalAttributes;
        var protectionBits = (int)(attributes >> 16) & ProtectionBitsMask;

        // Info-ZIP sets the MS-DOS read-only attribute when the write bit isn't set. When they don't match, the bits
        // are from a tool storing them like Amiga disks do (e.g. PKZip), which Info-ZIP's unzip detects the same way
        var isReadOnly = (attributes & ReadOnlyAttribute) != 0;
        var isWriteBitSet = (protectionBits & WriteBit) != 0;
        if (isReadOnly != isWriteBitSet)
        {
            protectionBits ^= ReadWriteExecuteDelete;
        }

        return new AmigaMetadata(protectionBits, GetEncoding(record).GetString(record.Comment).TrimEnd('\0'));
    }

    /// <summary>Changes the protection bits and comment of an Amiga entry, stored like Info-ZIP does.</summary>
    public static ZipRecord WithMetadata(ZipRecord record, AmigaMetadata metadata)
    {
        var protectionBits = metadata.ProtectionBits & ProtectionBitsMask;
        var attributes = record.ExternalAttributes & ~((uint)ProtectionBitsMask << 16 | ReadOnlyAttribute);
        attributes |= (uint)(protectionBits ^ ReadWriteExecuteDelete) << 16;
        if ((protectionBits & WriteBit) != 0)
        {
            attributes |= ReadOnlyAttribute;
        }

        return WithText(record, record.FullName, metadata.Comment ?? string.Empty) with
        {
            ExternalAttributes = attributes
        };
    }

    /// <summary>
    /// Changes the name and comment of an Amiga entry: ISO 8859-1 like on an Amiga, or UTF-8 with the UTF-8 flag set,
    /// which is for both, when one of them has other characters.
    /// </summary>
    public static ZipRecord WithText(ZipRecord record, string fullName, string comment)
    {
        var isLatin1 = fullName.Concat(comment).All(character => character <= 0xff);
        var encoding = isLatin1 ? Encoding.Latin1 : Encoding.UTF8;
        var nameBytes = encoding.GetBytes(fullName);
        var commentBytes = encoding.GetBytes(comment);
        if (nameBytes.Length > ushort.MaxValue)
        {
            throw new IOException($"Name '{fullName}' is too long");
        }

        if (commentBytes.Length > ushort.MaxValue)
        {
            throw new IOException($"The comment of '{fullName}' is too long");
        }

        return record with
        {
            NameBytes = nameBytes,
            FullName = fullName,
            Comment = commentBytes,
            Flags = (ushort)(isLatin1 ? record.Flags & ~ZipFormat.Utf8Flag : record.Flags | ZipFormat.Utf8Flag)
        };
    }
}
