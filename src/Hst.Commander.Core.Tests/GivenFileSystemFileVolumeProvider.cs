using System.Text;
using Hst.Commander.Abstractions;
using Hst.Commander.Core.Volumes;
using Hst.Commander.Plugins.Disk;

namespace Hst.Commander.Core.Tests;

public class GivenFileSystemFileVolumeProvider : IDisposable
{
    private readonly string _rootPath =
        Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"hst-commander-{Guid.NewGuid()}")).FullName;

    private readonly FileSystemFileVolumeProvider _provider = new();

    public void Dispose()
    {
        Directory.Delete(_rootPath, true);
        GC.SuppressFinalize(this);
    }

    private static async Task<Stream> CreateImage(string fileSystem)
    {
        switch (fileSystem)
        {
            case "FAT":
                return DiskTestData.CreateFatImage();
            case "NTFS":
                return DiskTestData.CreateNtfsImage();
            case "exFAT":
                var creator = new ExFatVolumeCreator();
                var stream = new MemoryStream();
                await creator.Create(stream, VolumeCreation.GetValues(creator, new Dictionary<string, object?>
                {
                    [ExFatVolumeCreator.SizeField] = new VolumeCreatorSizeInput("4", "MB"),
                    [ExFatVolumeCreator.VolumeLabelField] = DiskTestData.ExFatLabel,
                    [ExFatVolumeCreator.ClusterSizeField] = ExFatVolumeCreator.DefaultClusterSize
                }));
                stream.Position = 0;
                return stream;
            default:
                return await DiskTestData.CreateExtImage();
        }
    }

    [Theory]
    [InlineData("FAT", DiskTestData.FatLabel)]
    [InlineData("NTFS", DiskTestData.NtfsLabel)]
    [InlineData("exFAT", DiskTestData.ExFatLabel)]
    public async Task When_FileSystemWithoutPartitionTableIsOpened_Then_FilesCanBeWrittenAndReadAgain(
        string fileSystem, string volumeLabel)
    {
        // arrange
        await using var stream = await CreateImage(fileSystem);
        await using var nonSeekableStream = new NonSeekableStream(new MemoryStream(((MemoryStream)stream).ToArray()));

        // act
        var isMatch = await _provider.IsMatch("disk.img", nonSeekableStream);
        stream.Position = 0;
        using (var volume = (DiscFileSystemVolume)await _provider.CreateVolume(stream))
        {
            Assert.Equal(fileSystem, volume.Name);
            Assert.Equal(volumeLabel, volume.VolumeLabel.Trim());
            await volume.CreateContainer("dir1");
            await using var writeStream = await volume.OpenWrite("file1.txt");
            await writeStream.WriteAsync("Disk"u8.ToArray());
        }

        stream.Position = 0;
        using var reopenedVolume = (DiscFileSystemVolume)await _provider.CreateVolume(stream);
        var names = await reopenedVolume.ListEntries().Select(entry => entry.Name)
            .Where(name => !name.StartsWith('$') && name != "System Volume Information").OrderBy(name => name)
            .ToListAsync();
        await using var readStream = await reopenedVolume.OpenRead("file1.txt");
        using var reader = new StreamReader(readStream, Encoding.ASCII);

        // assert
        Assert.True(isMatch);
        Assert.Equal(["dir1", "file1.txt"], names);
        Assert.Equal("Disk", await reader.ReadToEndAsync());
    }

    [Theory]
    [InlineData("FAT")]
    [InlineData("NTFS")]
    [InlineData("exFAT")]
    public async Task When_EntriesWithCharactersAboveU007FAreCopiedBetweenImages_Then_TheyKeepTheirNames(
        string fileSystem)
    {
        // arrange: U+007F-U+009F are control characters for char.IsControl but allowed by the file systems
        const string fileName = "file\u0085\u009f\u007f.txt";
        const string directoryName = "dir\u0090";
        await using var sourceStream = await CreateImage(fileSystem);
        await using var destinationStream = await CreateImage(fileSystem);
        using var source = (DiscFileSystemVolume)await _provider.CreateVolume(sourceStream);
        using var destination = (DiscFileSystemVolume)await _provider.CreateVolume(destinationStream);
        await source.CreateContainer(directoryName);
        await source.ChangeDirectory([directoryName]);
        await using (var writeStream = await source.OpenWrite(fileName))
        {
            await writeStream.WriteAsync("Disk"u8.ToArray());
        }

        await source.ChangeDirectory([Paths.Root]);
        var entries = await source.ListEntries().Where(entry => entry.Name == directoryName).ToListAsync();

        // act
        await VolumeCopy.CopyToAsync(source, entries, destination);

        // assert
        await destination.ChangeDirectory([directoryName]);
        await using var readStream = await destination.OpenRead(fileName);
        using var reader = new StreamReader(readStream, Encoding.ASCII);
        Assert.Equal("Disk", await reader.ReadToEndAsync());
    }

    [Theory]
    [InlineData("file\u0001.txt", "U+0001")]
    [InlineData("file?.txt", "U+003F")]
    public async Task When_FileWithInvalidCharacterIsWritten_Then_ErrorNamesTheCharacter(string name,
        string character)
    {
        // arrange
        await using var stream = DiskTestData.CreateFatImage();
        using var volume = (DiscFileSystemVolume)await _provider.CreateVolume(stream);

        // act
        var exception = await Assert.ThrowsAsync<IOException>(() => volume.OpenWrite(name));

        // assert
        Assert.Contains(character, exception.Message);
    }

    [Theory]
    [InlineData("h.")]
    [InlineData("h..")]
    public async Task When_NameEndingWithDotIsUsedOnFat_Then_IOExceptionIsThrownAndTheFileSystemIsUnchanged(
        string name)
    {
        // arrange: DiscUtils drops trailing dots on FAT, so "h." would add a second "h" entry
        await using var stream = DiskTestData.CreateFatImage();
        using (var volume = (DiscFileSystemVolume)await _provider.CreateVolume(stream))
        {
            await using (var writeStream = await volume.OpenWrite("h"))
            {
                await writeStream.WriteAsync("FAT"u8.ToArray());
            }

            await volume.CreateContainer("dir1");

            // act
            var write = await Record.ExceptionAsync(() => volume.OpenWrite(name));
            var createDirectory = await Record.ExceptionAsync(() => volume.CreateContainer(name));
            var rename = await Record.ExceptionAsync(() => volume.Rename("dir1", name));

            // assert
            Assert.Contains("can't end with '.'", Assert.IsType<IOException>(write).Message);
            Assert.IsType<IOException>(createDirectory);
            Assert.IsType<IOException>(rename);
        }

        stream.Position = 0;
        using var reopenedVolume = (DiscFileSystemVolume)await _provider.CreateVolume(stream);
        var entries = await reopenedVolume.ListEntries().ToListAsync();
        Assert.Equal(["dir1", "h"], entries.Select(entry => entry.Name));
        Assert.Equal(3, entries.Single(entry => entry.Name == "h").Size);
    }

    [Theory]
    [InlineData("NTFS")]
    [InlineData("exFAT")]
    public async Task When_NameEndingWithDotIsUsedOnNtfsOrExFat_Then_ItIsKept(string fileSystem)
    {
        // arrange
        await using var stream = await CreateImage(fileSystem);
        using var volume = (DiscFileSystemVolume)await _provider.CreateVolume(stream);
        await using (var writeStream = await volume.OpenWrite("h"))
        {
            await writeStream.WriteAsync("old"u8.ToArray());
        }

        // act
        await using (var writeStream = await volume.OpenWrite("h."))
        {
            await writeStream.WriteAsync("new!"u8.ToArray());
        }

        await volume.CreateContainer("dir1.");

        // assert
        var entries = await volume.ListEntries().Where(entry => !entry.Name.StartsWith('$') &&
                                                               entry.Name != "System Volume Information")
            .ToListAsync();
        Assert.Equal(["dir1.", "h", "h."], entries.Select(entry => entry.Name));
        Assert.Equal(3, entries.Single(entry => entry.Name == "h").Size);
        Assert.Equal(4, entries.Single(entry => entry.Name == "h.").Size);
    }

    [Theory]
    [InlineData("FAT")]
    [InlineData("NTFS")]
    [InlineData("exFAT")]
    public async Task When_NameLongerThan255CharactersIsUsed_Then_IOExceptionIsThrownAndTheFileSystemIsUnchanged(
        string fileSystem)
    {
        // arrange: DiscUtils would write longer exFAT names with their length cut to a byte, which Windows sees as a
        // damaged directory; an emoji is two UTF-16 code units
        var maxName = new string('a', 251) + ".txt";
        var longNames = new[] { new string('a', 252) + ".txt", string.Concat(Enumerable.Repeat("😀", 128)) };
        await using var stream = await CreateImage(fileSystem);
        using (var volume = (DiscFileSystemVolume)await _provider.CreateVolume(stream))
        {
            await volume.CreateContainer("dir1");

            // act
            var exceptions = new List<Exception?>();
            foreach (var longName in longNames)
            {
                exceptions.Add(await Record.ExceptionAsync(() => volume.OpenWrite(longName)));
                exceptions.Add(await Record.ExceptionAsync(() => volume.CreateContainer(longName)));
                exceptions.Add(await Record.ExceptionAsync(() => volume.Rename("dir1", longName)));
            }

            await using (var writeStream = await volume.OpenWrite(maxName))
            {
                await writeStream.WriteAsync("Disk"u8.ToArray());
            }

            // assert
            Assert.All(exceptions, exception =>
                Assert.Contains("longer than 255 characters", Assert.IsType<IOException>(exception).Message));
        }

        stream.Position = 0;
        using var reopenedVolume = (DiscFileSystemVolume)await _provider.CreateVolume(stream);
        Assert.Equal([maxName, "dir1"],
            await reopenedVolume.ListEntries().Select(entry => entry.Name)
                .Where(name => !name.StartsWith('$') && name != "System Volume Information")
                .OrderBy(name => name, StringComparer.Ordinal).ToListAsync());
    }

    [Fact]
    public async Task When_ExtWithoutPartitionTableIsOpened_Then_FilesAreListedAndItIsReadOnly()
    {
        // arrange
        await using var stream = await DiskTestData.CreateExtImage();
        await using var nonSeekableStream = new NonSeekableStream(new MemoryStream(((MemoryStream)stream).ToArray()));

        // act
        var isMatch = await _provider.IsMatch("ext4.img", nonSeekableStream);
        stream.Position = 0;
        using var volume = (DiscFileSystemVolume)await _provider.CreateVolume(stream);
        var names = await volume.ListEntries().Select(entry => entry.Name).ToListAsync();
        var writeException = await Record.ExceptionAsync(() => volume.CreateContainer("dir2"));

        // assert
        Assert.True(isMatch);
        Assert.Equal("ext", volume.Name);
        Assert.Equal(DiskTestData.ExtLabel, volume.VolumeLabel);
        Assert.Contains("file1.txt", names);
        Assert.Contains("dir1", names);
        Assert.IsType<NotSupportedException>(writeException);
    }

    [Fact]
    public async Task When_DiskAndFileSystemImagesAreChecked_Then_OnlyTheMatchingProviderMatches()
    {
        // arrange
        await using var mbrDisk = DiskTestData.CreateMbrDisk();
        await using var gptDisk = DiskTestData.CreateGptDisk();
        await using var fat = DiskTestData.CreateFatImage();
        await using var ntfs = DiskTestData.CreateNtfsImage();
        await using var ext = await DiskTestData.CreateExtImage();
        var diskProvider = new DiskFileVolumeProvider();

        async Task<bool> IsMatch(IFileVolumeProvider provider, Stream stream)
        {
            stream.Position = 0;
            return await provider.IsMatch("disk.img", stream);
        }

        // act & assert
        Assert.False(await IsMatch(_provider, mbrDisk));
        Assert.False(await IsMatch(_provider, gptDisk));
        Assert.False(await IsMatch(diskProvider, fat));
        Assert.False(await IsMatch(diskProvider, ntfs));
        Assert.False(await IsMatch(diskProvider, ext));
        Assert.False(await IsMatch(_provider, new MemoryStream(new byte[4096])));
    }

    [Fact]
    public async Task When_FatImageIsOpenedFromLocalDirectory_Then_ItIsAWritableImage()
    {
        // arrange
        var path = Path.Combine(_rootPath, "floppy.img");
        await using (var stream = DiskTestData.CreateFatImage())
        await using (var fileStream = File.Create(path))
        {
            await stream.CopyToAsync(fileStream);
        }

        using (var navigationContext = new NavigationContext(_rootPath))
        {
            // act
            await navigationContext.OpenEntryAsync(
                (await navigationContext.ListEntriesAsync()).First(entry => entry.Name == "floppy.img"));
            var isInImage = navigationContext.IsInImage;
            await navigationContext.CreateDirectoryAsync("dir1");
            var names = (await navigationContext.ListEntriesAsync()).Select(entry => entry.Name).ToList();
            await navigationContext.OpenEntryAsync(
                (await navigationContext.ListEntriesAsync()).First(entry => entry.Name == Paths.Parent));

            // assert
            Assert.True(isInImage);
            Assert.Equal([Paths.Parent, "dir1"], names);
            Assert.False(navigationContext.IsInImage);
        }

        // the directory is written to the file
        await using var reopenedStream = File.OpenRead(path);
        using var volume = (DiscFileSystemVolume)await _provider.CreateVolume(reopenedStream);
        Assert.Equal(["dir1"], await volume.ListEntries().Select(entry => entry.Name).ToListAsync());
    }
}
