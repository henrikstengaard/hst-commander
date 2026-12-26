using System.Buffers.Binary;
using System.Text;
using Hst.Commander.Abstractions;
using Hst.Commander.Core.Volumes;
using Hst.Commander.Plugins.Disk;

namespace Hst.Commander.Core.Tests;

/// <summary>
/// SquashFS file systems created by <see cref="SquashFsVolumeCreator" />, read back with the Disk plugin. They're
/// checked with unsquashfs and Linux by hand (see docs/testing.md).
/// </summary>
public class GivenSquashFsVolumeCreator
{
    private const int BlockSize = 128 * 1024;
    private static readonly DateTime Date = new(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc);
    private readonly SquashFsVolumeCreator _creator = new();
    private readonly FileSystemFileVolumeProvider _provider = new();
    private readonly TestVolume _source = new();

    private static byte[] CreateData(int length, int seed = 1)
    {
        // half compressible
        var random = new Random(seed);
        var data = new byte[length];
        random.NextBytes(data.AsSpan(0, length / 2));
        return data;
    }

    private async Task<(IVolume Volume, MemoryStream Stream)> CreateAsync(
        IProgress<VolumeCreatorProgress>? progress = null)
    {
        var stream = new MemoryStream();
        await _creator.Create(stream, new VolumeCreatorValues(new Dictionary<string, object?>()), _source,
            await _source.ListEntries().ToListAsync(), progress);
        stream.Position = 0;
        Assert.True(await _provider.IsMatch("test.sqxz", stream));
        stream.Position = 0;
        return (await _provider.CreateVolume(stream), stream);
    }

    private static async Task<byte[]> ReadAsync(IVolume volume, string name)
    {
        await using var stream = await volume.OpenRead(name);
        using var data = new MemoryStream();
        await stream.CopyToAsync(data);
        return data.ToArray();
    }

    [Fact]
    public async Task When_FilesOfDifferentSizesAreAdded_Then_TheyAreReadBack()
    {
        // arrange
        int[] sizes = [0, 1, 5, 8192, BlockSize - 1, BlockSize, BlockSize + 1, 3 * BlockSize, 5 * BlockSize + 77, 100_000, 60_000];
        foreach (var size in sizes)
        {
            _source.AddEntry([], new TestEntry($"file{size}", EntryType.Item, size, Date, CreateData(size, size)));
        }

        // act
        var (volume, stream) = await CreateAsync();

        // assert
        var entries = await volume.ListEntries().ToListAsync();
        Assert.Equal(sizes.Length, entries.Count);
        Assert.All(entries, entry => Assert.Equal(Date, entry.ModifiedDate));
        foreach (var size in sizes)
        {
            Assert.Equal(size, entries.Single(entry => entry.Name == $"file{size}").Size);
            Assert.Equal(CreateData(size, size), await ReadAsync(volume, $"file{size}"));
        }

        Assert.Equal(0, stream.Length % 4096);
        (volume as IDisposable)?.Dispose();
    }

    [Fact]
    public async Task When_DirectoriesAreAdded_Then_TheirEntriesAndDatesAreReadBack()
    {
        // arrange
        _source.AddEntry([], new TestEntry("dir", EntryType.Container, null, Date));
        _source.AddEntry([], new TestEntry("empty", EntryType.Container, null, Date));
        _source.AddEntry(["dir"], new TestEntry("nested", EntryType.Container, null, Date.AddDays(1)));
        _source.AddEntry(["dir"], new TestEntry("a.txt", EntryType.Item, 1, Date, "a"u8.ToArray()));
        _source.AddEntry(["dir", "nested"], new TestEntry("b.txt", EntryType.Item, 2, Date, "bb"u8.ToArray()));
        _source.AddEntry([], new TestEntry("last.txt", EntryType.Item, 3, Date, "ccc"u8.ToArray()));

        // act
        var (volume, _) = await CreateAsync();

        // assert
        Assert.Equal(["dir", "empty", "last.txt"],
            (await volume.ListEntries().ToListAsync()).Select(entry => entry.Name));
        Assert.Equal("ccc"u8.ToArray(), await ReadAsync(volume, "last.txt"));
        await volume.ChangeDirectory(["empty"]);
        Assert.Empty(await volume.ListEntries().ToListAsync());
        await volume.ChangeDirectory([Paths.Root, "dir"]);
        var entries = await volume.ListEntries().ToListAsync();
        Assert.Equal(["nested", "a.txt"], entries.Select(entry => entry.Name));
        Assert.Equal(Date.AddDays(1), entries[0].ModifiedDate);
        await volume.ChangeDirectory(["nested"]);
        Assert.Equal("bb"u8.ToArray(), await ReadAsync(volume, "b.txt"));
        (volume as IDisposable)?.Dispose();
    }

    [Fact]
    public async Task When_DirectoryHasThousandsOfEntries_Then_AllAreReadBack()
    {
        // arrange
        // the listing is larger than 64 KB, so the directory needs an extended inode
        _source.AddEntry([], new TestEntry("many", EntryType.Container));
        for (var number = 0; number < 3000; number++)
        {
            _source.AddEntry(["many"], new TestEntry($"a file with a long name, number {number:D5}.txt", EntryType.Item, 5, Date,
                Encoding.ASCII.GetBytes($"{number:D5}")));
        }

        // act
        var (volume, _) = await CreateAsync();

        // assert
        await volume.ChangeDirectory(["many"]);
        var entries = await volume.ListEntries().ToListAsync();
        Assert.Equal(3000, entries.Count);
        foreach (var number in new[] { 0, 255, 256, 1234, 2999 })
        {
            Assert.Equal($"{number:D5}", Encoding.ASCII.GetString(
                await ReadAsync(volume, $"a file with a long name, number {number:D5}.txt")));
        }

        (volume as IDisposable)?.Dispose();
    }

    [Fact]
    public async Task When_NamesAreNotAscii_Then_TheyAreStoredInUtf8AndReadBack()
    {
        // arrange
        string[] names = ["blåbær.txt", "日本語.txt", "😀.txt"];
        _source.AddEntry([], new TestEntry("Ærø", EntryType.Container));
        foreach (var name in names)
        {
            _source.AddEntry(["Ærø"], new TestEntry(name, EntryType.Item, name.Length, Date, Encoding.UTF8.GetBytes(name)));
        }

        // act
        var (volume, _) = await CreateAsync();

        // assert
        Assert.Equal("Ærø", Assert.Single(await volume.ListEntries().ToListAsync()).Name);
        await volume.ChangeDirectory(["Ærø"]);
        Assert.Equal(["Ærø"], volume.CurrentPathComponents);
        Assert.Equal(names.Order(StringComparer.Ordinal), (await volume.ListEntries().ToListAsync())
            .Select(entry => entry.Name).Order(StringComparer.Ordinal));
        foreach (var name in names)
        {
            Assert.Equal(Encoding.UTF8.GetBytes(name), await ReadAsync(volume, name));
        }

        (volume as IDisposable)?.Dispose();
    }

    [Fact]
    public async Task When_NameIsTooLong_Then_IOExceptionIsThrown()
    {
        // arrange
        _source.AddEntry([], new TestEntry(new string('ø', 129), EntryType.Item, 0, Date, []));

        // act & assert
        await Assert.ThrowsAsync<IOException>(() => CreateAsync());
    }

    [Fact]
    public async Task When_CreatedWithoutEntries_Then_FileSystemIsEmpty()
    {
        // arrange
        using var stream = new MemoryStream();

        // act
        await _creator.Create(stream, new VolumeCreatorValues(new Dictionary<string, object?>()));

        // assert
        stream.Position = 0;
        var volume = await _provider.CreateVolume(stream);
        Assert.Empty(await volume.ListEntries().ToListAsync());
        (volume as IDisposable)?.Dispose();
    }

    [Fact]
    public async Task When_Creating_Then_ProgressEndsWithEverythingCompleted()
    {
        // arrange
        _source.AddEntry([], new TestEntry("a", EntryType.Item, 10 * BlockSize, Date, CreateData(10 * BlockSize)));
        _source.AddEntry([], new TestEntry("b", EntryType.Item, 10, Date, CreateData(10)));
        var progress = new ListProgress();

        // act
        var (volume, _) = await CreateAsync(progress);

        // assert
        var last = progress.Values[^1];
        Assert.Equal((10L * BlockSize + 10, 10L * BlockSize + 10, 2, 2),
            (last.CompletedBytes, last.TotalBytes, last.CompletedItems, last.TotalItems));
        Assert.Equal(["a", "b"], progress.Values.Select(value => value.CurrentName).Distinct());
        (volume as IDisposable)?.Dispose();
    }

    [Fact]
    public async Task When_Cancelled_Then_CreatingStops()
    {
        // arrange
        using var cancellation = new CancellationTokenSource();
        _source.AddEntry([], new TestEntry("a", EntryType.Item, 100 * BlockSize, Date, CreateData(100 * BlockSize)));
        _source.AddEntry([], new TestEntry("b", EntryType.Item, 10, Date, CreateData(10)));
        var progress = new ListProgress(value =>
        {
            if (value.CurrentName == "b")
            {
                cancellation.Cancel();
            }
        });

        // act & assert
        using var stream = new MemoryStream();
        var entries = await _source.ListEntries().ToListAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _creator.Create(stream,
            new VolumeCreatorValues(new Dictionary<string, object?>()), _source, entries, progress,
            cancellation.Token));
    }

    [Fact]
    public void When_FileStartsAfter4Gb_Then_ItsInodeIsExtended()
    {
        // arrange
        var file = new SquashFsWriter.Node("a"u8.ToArray(), "a", null, false) { Start = 5L << 30, Size = 6L << 30 };
        file.BlockSizes.Add(1234);
        var inodes = new SquashFsWriter.MetadataWriter();

        // act
        new SquashFsWriter(Stream.Null, null, null, CancellationToken.None).WriteFileInode(file, inodes);

        // assert
        Assert.Equal(16 + 40 + 4, inodes.Position.Offset);
        var table = inodes.Complete().ToArray();
        Assert.True(table.Length > 2);
        using var decoded = new MemoryStream();
        if ((BinaryPrimitives.ReadUInt16LittleEndian(table) & 0x8000) != 0)
        {
            decoded.Write(table.AsSpan(2));
        }
        else
        {
            using var xzStream = new SharpCompress.Compressors.Xz.XZStream(new MemoryStream(table[2..]));
            xzStream.CopyTo(decoded);
        }

        var inode = decoded.ToArray();
        Assert.Equal(9, BinaryPrimitives.ReadUInt16LittleEndian(inode));
        Assert.Equal(5L << 30, BinaryPrimitives.ReadInt64LittleEndian(inode.AsSpan(16)));
        Assert.Equal(6L << 30, BinaryPrimitives.ReadInt64LittleEndian(inode.AsSpan(24)));
        Assert.Equal(1234u, BinaryPrimitives.ReadUInt32LittleEndian(inode.AsSpan(56)));
    }

    private sealed class ListProgress(Action<VolumeCreatorProgress>? report = null) : IProgress<VolumeCreatorProgress>
    {
        public List<VolumeCreatorProgress> Values { get; } = [];

        public void Report(VolumeCreatorProgress value)
        {
            Values.Add(value);
            report?.Invoke(value);
        }
    }
}
