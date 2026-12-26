using DiscUtils.SquashFs;
using SharpCompress.Compressors.Xz;

namespace Hst.Commander.Plugins.Disk;

/// <summary>
/// Decompresses the blocks of SquashFS file systems compressed with xz (e.g. .sqxz files) using SharpCompress, as
/// DiscUtils only decompresses gzip (zlib) itself. Each block is a complete xz stream.
/// </summary>
internal static class SquashFsDecompressor
{
    /// <summary>Largest block of SquashFS.</summary>
    private const int MaxBlockSize = 1024 * 1024;

    private const int BufferSize = 32 * 1024;

    internal static SquashFileSystemReaderOptions CreateReaderOptions() => new()
    {
        // null leaves gzip to DiscUtils, which throws "Unsupported compression" for the others
        GetDecompressor = (kind, _) => kind == SquashFileSystemCompressionKind.Xz ? DecompressXz : null
    };

    /// <summary>
    /// Decompresses the whole block, so the errors of a damaged block (of various types) are thrown here as
    /// <see cref="IOException" />: blocks are also decompressed while files are read.
    /// </summary>
    private static Stream DecompressXz(MemoryStream block)
    {
        var decompressed = new MemoryStream();
        try
        {
            using var xzStream = new XZStream(block);
            var buffer = new byte[BufferSize];
            int length;
            while ((length = xzStream.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (decompressed.Length + length > MaxBlockSize)
                {
                    throw new IOException("The SquashFS block is larger than 1 MB decompressed");
                }

                decompressed.Write(buffer, 0, length);
            }
        }
        catch (Exception exception) when (exception is not (IOException or OutOfMemoryException))
        {
            throw new IOException($"The SquashFS block can't be decompressed: {exception.Message}", exception);
        }

        decompressed.Position = 0;
        return decompressed;
    }
}
