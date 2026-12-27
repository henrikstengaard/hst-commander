using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Hst.Commander.Core.Tests;

/// <summary>
/// Creates zip archives for tests.
/// </summary>
public static class ZipTestData
{
    /// <summary>
    /// Creates a zip archive with entries by name, e.g. "dir1/file1.txt". Names ending with "/" are directories.
    /// </summary>
    public static byte[] CreateZip(params (string Name, string Content)[] entries)
    {
        using var stream = new MemoryStream();
        using (var zipArchive = new ZipArchive(stream, ZipArchiveMode.Create, true))
        {
            foreach (var (name, content) in entries)
            {
                var zipArchiveEntry = zipArchive.CreateEntry(name);
                if (name.EndsWith('/'))
                {
                    continue;
                }

                using var entryStream = zipArchiveEntry.Open();
                using var writer = new StreamWriter(entryStream);
                writer.Write(content);
            }
        }

        return stream.ToArray();
    }

    /// <summary>
    /// Creates a zip archive like Info-ZIP's zip does on an Amiga: made by host system 1, with ISO 8859-1 names and
    /// comments and the external attributes given. Entries with null attributes are made by host system 0 (MS-DOS).
    /// Names ending with "/" are directories, the content of others is their name.
    /// </summary>
    public static byte[] CreateAmigaZip(params (string Name, uint? Attributes, string Comment)[] entries)
    {
        using var stream = new MemoryStream();
        using (var zipArchive = new ZipArchive(stream, ZipArchiveMode.Create, true, Encoding.Latin1))
        {
            foreach (var (name, attributes, comment) in entries)
            {
                var zipArchiveEntry = zipArchive.CreateEntry(name);
                zipArchiveEntry.ExternalAttributes = (int)(attributes ?? 0);
                zipArchiveEntry.Comment = comment;
                if (!name.EndsWith('/'))
                {
                    using var entryStream = zipArchiveEntry.Open();
                    entryStream.Write(Encoding.UTF8.GetBytes(name));
                }
            }
        }

        // the host system is the high byte of the version made by of each central directory record
        var data = stream.ToArray();
        var position = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(data.Length - 22 + 16));
        foreach (var (_, attributes, _) in entries)
        {
            data[position + 5] = (byte)(attributes != null ? 1 : 0);
            position += 46 + BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(position + 28)) +
                        BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(position + 30)) +
                        BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(position + 32));
        }

        return data;
    }

    /// <summary>
    /// Creates a zip archive with "file1.txt", "dir1/file2.txt" and the directory "dir2/".
    /// </summary>
    public static byte[] CreateZipWithDirectoriesAndFiles() => CreateZip(
        ("file1.txt", "zip-file1"),
        ("dir1/file2.txt", "zip-file2"),
        ("dir2/", string.Empty));
}
