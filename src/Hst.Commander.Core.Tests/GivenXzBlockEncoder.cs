using Hst.Commander.Plugins.Disk;
using SharpCompress.Compressors.Xz;

namespace Hst.Commander.Core.Tests;

public class GivenXzBlockEncoder
{
    /// <summary>Blocks by the share of random bytes in them: 0 compresses well, 100 not at all.</summary>
    [Theory]
    [InlineData(1, 0)]
    [InlineData(1, 100)]
    [InlineData(1000, 0)]
    [InlineData(8192, 100)]
    [InlineData(65536, 50)]
    [InlineData(65537, 100)]
    [InlineData(131072, 0)]
    [InlineData(131072, 70)]
    [InlineData(131072, 100)]
    [InlineData(131071, 90)]
    public void When_BlockIsEncoded_Then_XzStreamDecompressesToBlock(int length, int randomPercent)
    {
        // arrange
        var random = new Random(1);
        var block = new byte[length];
        for (var index = 0; index < length; index++)
        {
            block[index] = random.Next(100) < randomPercent ? (byte)random.Next(256) : (byte)'a';
        }

        // act
        var encoded = XzBlockEncoder.Encode(block, length);

        // assert
        using var xzStream = new XZStream(new MemoryStream(encoded));
        using var decoded = new MemoryStream();
        xzStream.CopyTo(decoded);
        Assert.Equal(block, decoded.ToArray());
        Assert.Equal(0, encoded.Length % 4);
        Assert.InRange(encoded.Length, 1, length + 100);
    }

    [Fact]
    public void When_CompressedBlockIsLargerThanAChunk_Then_ItIsStillSmallerThanTheBlock()
    {
        // arrange
        // 6 random bits per byte, compressed to about 96 KB, more than the 64 KB of an LZMA2 chunk
        var random = new Random(1);
        var block = Enumerable.Range(0, XzBlockEncoder.MaxBlockSize).Select(_ => (byte)random.Next(64)).ToArray();

        // act
        var encoded = XzBlockEncoder.Encode(block, block.Length);

        // assert
        Assert.InRange(encoded.Length, 65536, 110000);
        using var xzStream = new XZStream(new MemoryStream(encoded));
        using var decoded = new MemoryStream();
        xzStream.CopyTo(decoded);
        Assert.Equal(block, decoded.ToArray());
    }
}
