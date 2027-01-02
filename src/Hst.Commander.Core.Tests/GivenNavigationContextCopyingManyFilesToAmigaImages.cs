using Hst.Commander.Abstractions;
using Hst.Commander.Core.Volumes;

namespace Hst.Commander.Core.Tests;

/// <summary>
/// File operations with more changes than an Amiga file system keeps while deferring its flushes, so it's flushed while
/// they run and at the end.
/// </summary>
public class GivenNavigationContextCopyingManyFilesToAmigaImages : IDisposable
{
    private const int Directories = 4;
    private const int FilesInDirectory = 60;
    private static readonly DateTime ModifiedDate = new(2020, 2, 3, 4, 5, 6, DateTimeKind.Utc);
    private static readonly AmigaMetadata Metadata = new(0x40, "A comment");

    private readonly string _rootPath =
        Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"hst-commander-{Guid.NewGuid()}")).FullName;

    public void Dispose()
    {
        Directory.Delete(_rootPath, true);
        GC.SuppressFinalize(this);
    }

    public static TheoryData<byte[]> DosTypes =>
        new() { AmigaTestData.Dos3DosType, AmigaTestData.Pfs3DosType, AmigaTestData.SfsDosType };

    private string GetPartitionPath(string image, int partition) =>
        Path.Combine(_rootPath, image, "rdb", partition.ToString());

    private async Task<NavigationContext> OpenAsync(string path)
    {
        var context = new NavigationContext(_rootPath);
        await context.ChangeLocationAsync(path);
        return context;
    }

    private static async Task<IReadOnlyList<IEntry>> GetEntriesAsync(NavigationContext context) =>
        (await context.ListEntriesAsync()).Where(entry => entry.Name != Paths.Parent).ToList();

    private static byte[] GetContent(int directory, int file) =>
        Enumerable.Range(0, 100 + file * 37).Select(index => (byte)(index * 7 + directory * 31 + file)).ToArray();

    /// <summary>Writes the files to the first partition of an image.</summary>
    private async Task CreateFilesAsync(string image)
    {
        using var context = await OpenAsync(GetPartitionPath(image, 1));
        using var location = await context.OpenLocationAsync();
        var volume = location.Volume;
        for (var directory = 0; directory < Directories; directory++)
        {
            await volume.CreateContainer($"dir{directory}");
            await volume.ChangeDirectory([$"dir{directory}"]);
            for (var file = 0; file < FilesInDirectory; file++)
            {
                await using (var stream = await volume.OpenWrite($"file{file}"))
                {
                    await stream.WriteAsync(GetContent(directory, file));
                }

                await volume.SetAmigaMetadata($"file{file}", Metadata);
                await volume.SetModifiedDate($"file{file}", ModifiedDate);
            }

            await volume.ChangeDirectory([Paths.Parent]);
        }
    }

    /// <summary>Opens an image again and checks all its files.</summary>
    private async Task AssertFilesAsync(string image, int partition)
    {
        using var context = await OpenAsync(GetPartitionPath(image, partition));
        using var location = await context.OpenLocationAsync();
        var volume = location.Volume;
        Assert.Equal(Directories, await volume.ListEntries().CountAsync());
        for (var directory = 0; directory < Directories; directory++)
        {
            await volume.ChangeDirectory([$"dir{directory}"]);
            var entries = await volume.ListEntries().ToListAsync();
            Assert.Equal(FilesInDirectory, entries.Count);
            Assert.All(entries, entry =>
            {
                Assert.Equal(Metadata, entry.AmigaMetadata);
                Assert.Equal(ModifiedDate, entry.ModifiedDate);
            });
            for (var file = 0; file < FilesInDirectory; file++)
            {
                await using var stream = await volume.OpenRead($"file{file}");
                using var content = new MemoryStream();
                await stream.CopyToAsync(content);
                Assert.Equal(GetContent(directory, file), content.ToArray());
            }

            await volume.ChangeDirectory([Paths.Parent]);
        }
    }

    [Theory]
    [MemberData(nameof(DosTypes))]
    public async Task When_FilesAreCopiedBetweenVhdImages_Then_AllAreWrittenWithTheirMetadata(byte[] dosType)
    {
        // arrange
        await AmigaTestData.CreateVhdRdbImage(Path.Combine(_rootPath, "source.vhd"), dosType);
        await AmigaTestData.CreateVhdRdbImage(Path.Combine(_rootPath, "destination.vhd"), dosType);
        await CreateFilesAsync("source.vhd");

        // act
        using (var source = await OpenAsync(GetPartitionPath("source.vhd", 1)))
        using (var destination = await OpenAsync(GetPartitionPath("destination.vhd", 1)))
        {
            await source.CopyAsync(await GetEntriesAsync(source), destination, destination.CurrentPath, "*");
        }

        // assert
        await AssertFilesAsync("destination.vhd", 1);
    }

    [Theory]
    [MemberData(nameof(DosTypes))]
    public async Task When_FilesAreMovedBetweenPartitionsOfAnImage_Then_TheyAreOnlyInTheDestination(byte[] dosType)
    {
        // arrange
        await AmigaTestData.CreateVhdRdbImage(Path.Combine(_rootPath, "disk.vhd"), dosType, dosType);
        await CreateFilesAsync("disk.vhd");

        // act
        using (var source = await OpenAsync(GetPartitionPath("disk.vhd", 1)))
        using (var destination = await OpenAsync(GetPartitionPath("disk.vhd", 2)))
        {
            await source.MoveAsync(await GetEntriesAsync(source), destination, destination.CurrentPath, "*");
        }

        // assert
        await AssertFilesAsync("disk.vhd", 2);
        using var reopened = await OpenAsync(GetPartitionPath("disk.vhd", 1));
        Assert.Empty(await GetEntriesAsync(reopened));
    }

    [Theory]
    [MemberData(nameof(DosTypes))]
    public async Task When_CopyIsCancelled_Then_FilesCopiedAreInTheImageWhileItsStillOpen(byte[] dosType)
    {
        // arrange
        const int filesToCopy = 100;
        await AmigaTestData.CreateVhdRdbImage(Path.Combine(_rootPath, "source.vhd"), dosType);
        await AmigaTestData.CreateVhdRdbImage(Path.Combine(_rootPath, "destination.vhd"), dosType);
        await CreateFilesAsync("source.vhd");
        using var cancellation = new CancellationTokenSource();
        var progress = new CancellingProgress(filesToCopy, cancellation);

        using var source = await OpenAsync(GetPartitionPath("source.vhd", 1));
        using var destination = await OpenAsync(GetPartitionPath("destination.vhd", 1));

        // act
        var entries = await GetEntriesAsync(source);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.CopyAsync(entries, destination,
            destination.CurrentPath, "*", progress, null, cancellationToken: cancellation.Token));

        // assert: a copy of the file as it is now has the files, so they were flushed when the copy stopped
        await using (var image = new FileStream(Path.Combine(_rootPath, "destination.vhd"), FileMode.Open,
                         FileAccess.Read, FileShare.ReadWrite))
        await using (var copy = File.Create(Path.Combine(_rootPath, "copy.vhd")))
        {
            await image.CopyToAsync(copy);
        }

        using var reopened = await OpenAsync(GetPartitionPath("copy.vhd", 1));
        using var location = await reopened.OpenLocationAsync();
        var files = 0;
        foreach (var directory in await location.Volume.ListEntries().ToListAsync())
        {
            await location.Volume.ChangeDirectory([directory.Name]);
            files += await location.Volume.ListEntries().CountAsync();
            await location.Volume.ChangeDirectory([Paths.Parent]);
        }

        Assert.Equal(filesToCopy, files);
    }

    [Theory]
    [MemberData(nameof(DosTypes))]
    public async Task When_FilesAreDeleted_Then_TheSpaceCanBeUsedAgain(byte[] dosType)
    {
        // arrange
        await AmigaTestData.CreateVhdRdbImage(Path.Combine(_rootPath, "disk.vhd"), dosType);
        await CreateFilesAsync("disk.vhd");

        // act
        using (var context = await OpenAsync(GetPartitionPath("disk.vhd", 1)))
        {
            await context.DeleteAsync(await GetEntriesAsync(context));
        }

        // assert
        using (var reopened = await OpenAsync(GetPartitionPath("disk.vhd", 1)))
        {
            Assert.Empty(await GetEntriesAsync(reopened));
        }

        await CreateFilesAsync("disk.vhd");
        await AssertFilesAsync("disk.vhd", 1);
    }

    private sealed class CancellingProgress(int items, CancellationTokenSource cancellation) : IProgress<CopyProgress>
    {
        public void Report(CopyProgress value)
        {
            if (value.CopiedItems == items)
            {
                cancellation.Cancel();
            }
        }
    }
}
