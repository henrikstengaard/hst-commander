using System.Buffers.Binary;
using SharpCompress.Compressors.LZMA;

namespace Hst.Commander.Plugins.Disk;

/// <summary>
/// Compresses a block of a SquashFS file system (see <see cref="SquashFsWriter" />) as a complete xz stream with one
/// xz block, a dictionary of 128 KB and a CRC32 check, which is what Linux reads. SharpCompress can't write xz or LZMA2,
/// so the output of its LZMA encoder is wrapped in LZMA2 chunks here.
/// </summary>
internal static class XzBlockEncoder
{
    /// <summary>Largest block compressed, the size of the dictionary.</summary>
    internal const int MaxBlockSize = 128 * 1024;

    /// <summary>Largest compressed size of an LZMA2 chunk and largest size of an uncompressed one.</summary>
    private const int MaxChunkSize = 64 * 1024;

    private const byte Lzma2FilterId = 0x21;

    /// <summary>Dictionary size of 128 KB in the LZMA2 filter's properties: 2 shifted left by 10 / 2 + 11.</summary>
    private const byte DictionarySizeProperty = 10;

    private const byte Crc32Check = 1;

    /// <summary>LZMA2 chunk resetting the dictionary, state and properties, with bits 16-20 of the size - 1.</summary>
    private const byte LzmaChunk = 0xE0;

    /// <summary>Uncompressed LZMA2 chunk resetting the dictionary.</summary>
    private const byte UncompressedChunk = 1;

    private static readonly uint[] Crc32Table = CreateCrc32Table();

    /// <summary>Xz stream decompressing to the block, which may be larger than the block when it can't be compressed.</summary>
    internal static byte[] Encode(byte[] block, int length)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(length, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, MaxBlockSize);

        using var output = new MemoryStream(length / 2);
        Span<byte> buffer = stackalloc byte[12];

        // stream header: magic, flags and their CRC32
        ReadOnlySpan<byte> streamFlags = [0, Crc32Check];
        output.Write([0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00]);
        output.Write(streamFlags);
        WriteCrc32(output, streamFlags);

        // block header of 12 bytes: its size / 4 - 1, flags (one filter), the filter with a byte of properties, padding
        buffer[..8].Clear();
        buffer[0] = 2;
        buffer[2] = Lzma2FilterId;
        buffer[3] = 1;
        buffer[4] = DictionarySizeProperty;
        output.Write(buffer[..8]);
        WriteCrc32(output, buffer[..8]);

        var blockStart = output.Position - 12;
        WriteChunks(output, block, 0, length);
        output.WriteByte(0);
        var unpaddedSize = output.Position - blockStart + 4;
        WritePadding(output);
        WriteCrc32(output, block.AsSpan(0, length));

        // index: indicator, number of blocks, sizes of the block, padding and CRC32
        var indexStart = (int)output.Position;
        output.WriteByte(0);
        output.WriteByte(1);
        WriteVarint(output, unpaddedSize);
        WriteVarint(output, length);
        WritePadding(output);
        WriteCrc32(output, output.GetBuffer().AsSpan(indexStart, (int)output.Position - indexStart));

        // footer: CRC32 of the size of the index / 4 - 1 and the flags, both, magic
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, (uint)((output.Position - indexStart) / 4 - 1));
        streamFlags.CopyTo(buffer[4..]);
        WriteCrc32(output, buffer[..6]);
        output.Write(buffer[..6]);
        output.Write("YZ"u8);
        return output.ToArray();
    }

    /// <summary>
    /// Writes data as an LZMA chunk, or in halves when it's compressed to more than a chunk can hold. Each chunk resets
    /// the dictionary, as SharpCompress' encoder can't continue where the last one stopped. Data that can't be
    /// compressed is an uncompressed chunk.
    /// </summary>
    private static void WriteChunks(MemoryStream output, byte[] data, int offset, int length)
    {
        using var compressed = new MemoryStream(length);
        byte properties;
        using (var encoder = LzmaStream.Create(new LzmaEncoderProperties(false, MaxBlockSize), false, compressed))
        {
            properties = encoder.Properties[0];
            encoder.Write(data, offset, length);
        }

        // read from the buffer, as the encoder may close the stream
        var compressedData = compressed.ToArray();
        Span<byte> header = stackalloc byte[6];
        if (compressedData.Length <= MaxChunkSize && compressedData.Length < length)
        {
            header[0] = (byte)(LzmaChunk | ((length - 1) >> 16));
            BinaryPrimitives.WriteUInt16BigEndian(header[1..], (ushort)(length - 1));
            BinaryPrimitives.WriteUInt16BigEndian(header[3..], (ushort)(compressedData.Length - 1));
            header[5] = properties;
            output.Write(header);
            output.Write(compressedData);
        }
        else if (compressedData.Length < length)
        {
            WriteChunks(output, data, offset, MaxChunkSize);
            WriteChunks(output, data, offset + MaxChunkSize, length - MaxChunkSize);
        }
        else
        {
            // not tried again in halves, as data that can't be compressed is slow to compress
            for (var end = offset + length; offset < end; offset += MaxChunkSize)
            {
                var chunkLength = Math.Min(MaxChunkSize, end - offset);
                header[0] = UncompressedChunk;
                BinaryPrimitives.WriteUInt16BigEndian(header[1..], (ushort)(chunkLength - 1));
                output.Write(header[..3]);
                output.Write(data, offset, chunkLength);
            }
        }
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFF;
        foreach (var value in data)
        {
            crc = Crc32Table[(crc ^ value) & 0xFF] ^ (crc >> 8);
        }

        return ~crc;
    }

    private static uint[] CreateCrc32Table()
    {
        var table = new uint[256];
        for (uint index = 0; index < table.Length; index++)
        {
            var crc = index;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? 0xEDB88320 ^ (crc >> 1) : crc >> 1;
            }

            table[index] = crc;
        }

        return table;
    }

    private static void WriteCrc32(MemoryStream output, ReadOnlySpan<byte> data)
    {
        Span<byte> crc = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(crc, ComputeCrc32(data));
        output.Write(crc);
    }

    /// <summary>Pads to a multiple of 4 bytes with zeros (all parts of the stream start at multiples of 4).</summary>
    private static void WritePadding(MemoryStream output)
    {
        while (output.Position % 4 != 0)
        {
            output.WriteByte(0);
        }
    }

    private static void WriteVarint(MemoryStream output, long value)
    {
        while (value >= 0x80)
        {
            output.WriteByte((byte)(value | 0x80));
            value >>= 7;
        }

        output.WriteByte((byte)value);
    }
}
