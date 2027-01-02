using Hst.Commander.Abstractions;
using Hst.Commander.Core.Volumes;

namespace Hst.Commander.Core.Tests;

public class GivenCopyErrorHandler
{
    private readonly FailingVolume source = new();
    private readonly FailingVolume destination = new();
    private readonly List<CopyErrorRequest> requests = [];

    public GivenCopyErrorHandler()
    {
        // arrange - dir1 has two files and dir2 with one file, next to two files and dir3 with one file
        source.Volume.AddEntry([], CreateFile("file1.txt", 10));
        source.Volume.AddEntry([], new TestEntry("dir1", EntryType.Container));
        source.Volume.AddEntry(["dir1"], CreateFile("file2.txt", 20));
        source.Volume.AddEntry(["dir1"], new TestEntry("dir2", EntryType.Container));
        source.Volume.AddEntry(["dir1", "dir2"], CreateFile("file3.txt", 30));
        source.Volume.AddEntry(["dir1"], CreateFile("file4.txt", 40));
        source.Volume.AddEntry([], new TestEntry("dir3", EntryType.Container));
        source.Volume.AddEntry(["dir3"], CreateFile("file5.txt", 50));
        source.Volume.AddEntry([], CreateFile("file6.txt", 60));
    }

    [Fact]
    public async Task When_ReadingFailsAndIsSkipped_Then_OtherEntriesAreCopied()
    {
        // arrange
        source.Fail("OpenRead", "file3.txt");
        var handler = CreateHandler(CopyErrorAnswer.Skip);
        var progress = new ListProgress();

        // act
        await CopyAsync(handler, progress);

        // assert - only file3.txt is missing, and it's removed from the totals
        AssertDestination("file1.txt", "dir1/file2.txt", "dir1/file4.txt", "dir3/file5.txt", "file6.txt");
        Assert.Equal(Path.Combine("dir1", "dir2", "file3.txt"), Assert.Single(handler.SkippedErrors).Path);
        Assert.Single(requests);
        Assert.Equal((180, 180, 5, 5), progress.LastTotals);
    }

    [Fact]
    public async Task When_ReadingFailsHalfwayAndIsRetried_Then_FileIsCopiedOnceInTotals()
    {
        // arrange - the contents fail after 10 bytes the first time
        source.Fail("Read", "file6.txt", 1);
        var handler = CreateHandler(CopyErrorAnswer.Retry);
        var progress = new ListProgress();

        // act
        await CopyAsync(handler, progress);

        // assert
        Assert.Equal(60, destination.Volume.GetEntry(["file6.txt"])?.Data?.Length);
        Assert.Empty(handler.SkippedErrors);
        Assert.Null(handler.Summary);
        Assert.Equal((210, 210, 6, 6), progress.LastTotals);
    }

    [Fact]
    public async Task When_ReadingFailsHalfwayAndIsSkipped_Then_PartialFileIsDeleted()
    {
        // arrange
        source.Fail("Read", "file6.txt");

        // act
        await CopyAsync(CreateHandler(CopyErrorAnswer.Skip));

        // assert
        Assert.Null(destination.Volume.GetEntry(["file6.txt"]));
    }

    [Fact]
    public async Task When_SkipAllIsAnswered_Then_FollowingErrorsAreSkippedWithoutAsking()
    {
        // arrange
        source.Fail("OpenRead", "file1.txt");
        source.Fail("OpenRead", "file2.txt");
        source.Fail("OpenRead", "file5.txt");
        var handler = CreateHandler(CopyErrorAnswer.SkipAll);

        // act
        await CopyAsync(handler);

        // assert
        Assert.Single(requests);
        Assert.Equal(3, handler.SkippedErrors.Count);
        AssertDestination("dir1/dir2/file3.txt", "dir1/file4.txt", "file6.txt");
    }

    [Fact]
    public async Task When_CancelIsAnswered_Then_CopyStops()
    {
        // arrange
        source.Fail("OpenRead", "file2.txt");

        // act & assert - the files copied before are kept
        await Assert.ThrowsAsync<OperationCanceledException>(() => CopyAsync(CreateHandler(CopyErrorAnswer.Cancel)));
        AssertDestination("file1.txt");
    }

    [Fact]
    public async Task When_CopyFailsWithoutHandler_Then_ErrorIsThrown()
    {
        // arrange
        source.Fail("OpenRead", "file2.txt");

        // act & assert
        await Assert.ThrowsAsync<IOException>(() => CopyAsync(null));
    }

    [Fact]
    public async Task When_CopyIsCancelledAndFails_Then_ErrorIsNotAsked()
    {
        // arrange - cancelled by the read that fails
        using var cancellation = new CancellationTokenSource();
        source.Fail("OpenRead", "file2.txt", onFail: cancellation.Cancel);

        // act & assert
        await Assert.ThrowsAnyAsync<Exception>(() =>
            CopyAsync(CreateHandler(CopyErrorAnswer.Skip), cancellationToken: cancellation.Token));
        Assert.Empty(requests);
    }

    [Theory]
    [InlineData("ChangeDirectory")]
    [InlineData("ListEntries")]
    public async Task When_DirectoryCannotBeReadAndIsSkipped_Then_OnlyItsEntriesAreMissing(string operation)
    {
        // arrange
        source.Fail(operation, "dir2");

        // act
        await CopyAsync(CreateHandler(CopyErrorAnswer.Skip));

        // assert
        AssertDestination("file1.txt", "dir1/file2.txt", "dir1/file4.txt", "dir3/file5.txt", "file6.txt");
        Assert.Null(destination.Volume.GetEntry(["dir1", "dir2"]));
        Assert.Equal(Path.Combine("dir1", "dir2"), Assert.Single(requests).Path);
    }

    [Fact]
    public async Task When_DirectoryCannotBeCreatedAndIsSkipped_Then_EverythingInItIsSkippedAskingOnce()
    {
        // arrange
        destination.Fail("CreateContainer", "dir1");
        var progress = new ListProgress();

        // act - moving, as entries must not be deleted from the source without being copied
        await MoveAsync(CreateHandler(CopyErrorAnswer.Skip), progress);

        // assert
        Assert.Single(requests);
        AssertDestination("file1.txt", "dir3/file5.txt", "file6.txt");
        AssertSource("dir1/file2.txt", "dir1/dir2/file3.txt", "dir1/file4.txt");
        Assert.Equal((120, 120, 3, 3), progress.LastTotals);
    }

    [Fact]
    public async Task When_ChangingToDestinationDirectoryFails_Then_FollowingEntriesAreMovedToTheirDirectories()
    {
        // arrange - entering dir2 in the destination fails once after leaving the directory of the entry before
        destination.Fail("ChangeDirectory", "dir2", 1);

        // act
        await MoveAsync(CreateHandler(CopyErrorAnswer.Skip));

        // assert - file3.txt is the only one left
        AssertDestination("file1.txt", "dir1/file2.txt", "dir1/file4.txt", "dir3/file5.txt", "file6.txt");
        AssertSource("dir1/dir2/file3.txt");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public async Task When_AnyDirectoryChangeFailsWhileMoving_Then_EveryFileIsInSourceOrDestination(int failAt)
    {
        // arrange - the directory change with the number fails in both volumes, e.g. a connection lost
        source.FailChangeDirectoryAt = failAt;
        destination.FailChangeDirectoryAt = failAt;

        // act - a change back after an error may fail too, which stops the move
        try
        {
            await MoveAsync(CreateHandler(CopyErrorAnswer.Skip));
        }
        catch (IOException)
        {
        }

        // assert - no file is lost or ends in another directory
        foreach (var (path, size) in Files)
        {
            var file = destination.Volume.GetEntry(path.Split('/')) ?? source.Volume.GetEntry(path.Split('/'));
            Assert.Equal(size, file?.Data?.Length);
        }

        var count = CountFiles(source) + CountFiles(destination);
        Assert.Equal(Files.Count, count);
    }

    [Fact]
    public async Task When_SettingDateFailsWhileMovingAndIsSkipped_Then_FileIsKeptInBoth()
    {
        // arrange
        destination.Fail("SetModifiedDate", "file1.txt");

        // act
        await MoveAsync(CreateHandler(CopyErrorAnswer.Skip));

        // assert
        Assert.NotNull(source.Volume.GetEntry(["file1.txt"]));
        Assert.NotNull(destination.Volume.GetEntry(["file1.txt"]));
        Assert.Null(source.Volume.GetEntry(["file6.txt"]));
    }

    [Fact]
    public async Task When_DeletingMovedFileIsRetried_Then_FileIsNotCopiedAgain()
    {
        // arrange - the destination has the file, so copying it again would ask to overwrite again
        destination.Volume.AddEntry([], CreateFile("file1.txt", 1));
        source.Fail("Delete", "file1.txt", 1);
        var overwriteRequests = 0;

        // act
        await MoveAsync(CreateHandler(CopyErrorAnswer.Retry), confirmOverwrite: (_, _) =>
        {
            overwriteRequests++;
            return Task.FromResult(OverwriteAnswer.Yes);
        });

        // assert
        Assert.Equal(1, overwriteRequests);
        Assert.Null(source.Volume.GetEntry(["file1.txt"]));
        Assert.Equal(10, destination.Volume.GetEntry(["file1.txt"])?.Data?.Length);
        Assert.Equal("file1.txt", Assert.Single(requests).Path);
    }

    [Fact]
    public async Task When_ManyErrorsAreSkipped_Then_SummaryHasTheFirstAndTheCount()
    {
        // arrange
        foreach (var path in Files.Keys)
        {
            source.Fail("OpenRead", path.Split('/')[^1]);
        }

        var handler = CreateHandler(CopyErrorAnswer.SkipAll);

        // act
        await CopyAsync(handler);

        // assert
        Assert.StartsWith("6 errors were skipped:\n\nfile1.txt: OpenRead failed\n", handler.Summary);
        Assert.EndsWith("\n... and 1 more, see the error log", handler.Summary);
    }

    [Fact]
    public async Task When_LocalFileIsInUseWhileMovingOnSameDrive_Then_ItIsSkippedAndOthersAreMoved()
    {
        // arrange - Windows doesn't move a file opened without sharing; other systems do
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var rootPath = Directory.CreateTempSubdirectory("hst-commander-").FullName;
        try
        {
            var sourcePath = Directory.CreateDirectory(Path.Combine(rootPath, "source")).FullName;
            var destinationPath = Directory.CreateDirectory(Path.Combine(rootPath, "destination")).FullName;
            await File.WriteAllTextAsync(Path.Combine(sourcePath, "a.txt"), "a");
            await File.WriteAllTextAsync(Path.Combine(sourcePath, "b.txt"), "b");
            using var context = new NavigationContext(sourcePath);
            using var destinationContext = new NavigationContext(destinationPath);
            var entries = (await context.ListEntriesAsync()).Where(entry => entry.Name != Paths.Parent).ToList();
            var handler = CreateHandler(CopyErrorAnswer.Skip);

            // act
            await using (File.Open(Path.Combine(sourcePath, "a.txt"), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                await context.MoveAsync(entries, destinationContext, destinationPath, "*", errorHandler: handler);
            }

            // assert
            Assert.Equal("a.txt", Assert.Single(handler.SkippedErrors).Path);
            Assert.True(File.Exists(Path.Combine(sourcePath, "a.txt")));
            Assert.True(File.Exists(Path.Combine(destinationPath, "b.txt")));
        }
        finally
        {
            Directory.Delete(rootPath, true);
        }
    }

    private static readonly Dictionary<string, int> Files = new()
    {
        ["file1.txt"] = 10, ["dir1/file2.txt"] = 20, ["dir1/dir2/file3.txt"] = 30, ["dir1/file4.txt"] = 40,
        ["dir3/file5.txt"] = 50, ["file6.txt"] = 60
    };

    private CopyErrorHandler CreateHandler(CopyErrorAnswer answer) => new((request, _) =>
    {
        requests.Add(request);
        return Task.FromResult(answer);
    });

    private async Task CopyAsync(CopyErrorHandler? handler, IProgress<CopyProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        await source.CopyToAsync(await source.Volume.ListEntries().ToListAsync(), destination,
            new CopyOptions(ErrorHandler: handler), progress, cancellationToken);

    private async Task MoveAsync(CopyErrorHandler? handler, IProgress<CopyProgress>? progress = null,
        Func<OverwriteRequest, CancellationToken, Task<OverwriteAnswer>>? confirmOverwrite = null) =>
        await source.MoveToAsync(await source.Volume.ListEntries().ToListAsync(), destination,
            new CopyOptions(ConfirmOverwrite: confirmOverwrite, ErrorHandler: handler), progress);

    private void AssertDestination(params string[] paths) => AssertFiles(destination, paths);

    private void AssertSource(params string[] paths) => AssertFiles(source, paths);

    private static void AssertFiles(FailingVolume volume, string[] paths)
    {
        foreach (var (path, size) in Files)
        {
            Assert.Equal(paths.Contains(path) ? size : null, volume.Volume.GetEntry(path.Split('/'))?.Data?.Length);
        }

        Assert.Equal(paths.Length, CountFiles(volume));
    }

    private static int CountFiles(FailingVolume volume) =>
        new[] { "", "dir1/", "dir1/dir2/", "dir3/", "dir2/" }.Sum(directory =>
            Files.Keys.Select(path => path.Split('/')[^1]).Count(name =>
                volume.Volume.GetEntry((directory + name).Split('/')) != null));

    private static TestEntry CreateFile(string name, int size) => new(name, EntryType.Item, size,
        new DateTime(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc), new byte[size]);

    private sealed class ListProgress : IProgress<CopyProgress>
    {
        private CopyProgress? _last;

        public (long, long, int, int) LastTotals =>
            (_last!.CopiedBytes, _last.TotalBytes, _last.CopiedItems, _last.TotalItems);

        public void Report(CopyProgress value) => _last = value;
    }

    /// <summary>Test volume whose operations fail for the names set with <see cref="Fail" />.</summary>
    private sealed class FailingVolume : IVolume
    {
        private readonly Dictionary<(string Operation, string Name), (int Count, Action? OnFail)> _failures = new();
        private int _directoryChanges;

        public TestVolume Volume { get; } = new();

        /// <summary>Number of the directory change that fails, 0 for none.</summary>
        public int FailChangeDirectoryAt { get; set; }

        public string Name => Volume.Name;
        public IReadOnlyList<string> CurrentPathComponents => Volume.CurrentPathComponents;

        public void Fail(string operation, string name, int count = int.MaxValue, Action? onFail = null) =>
            _failures[(operation, name)] = (count, onFail);

        public IAsyncEnumerable<IEntry> ListEntries(CancellationToken cancellationToken = default)
        {
            ThrowIfFailing("ListEntries", CurrentPathComponents[^1]);
            return Volume.ListEntries(cancellationToken);
        }

        /// <summary>Changes one directory at a time, staying in the last one when it fails.</summary>
        public async Task ChangeDirectory(IEnumerable<string> pathComponents,
            CancellationToken cancellationToken = default)
        {
            foreach (var pathComponent in pathComponents)
            {
                if (++_directoryChanges == FailChangeDirectoryAt)
                {
                    throw new IOException("ChangeDirectory failed");
                }

                ThrowIfFailing("ChangeDirectory", pathComponent);
                await Volume.ChangeDirectory([pathComponent], cancellationToken);
            }
        }

        public async Task<Stream> OpenRead(string name, CancellationToken cancellationToken = default)
        {
            ThrowIfFailing("OpenRead", name);
            return new FailingStream(await Volume.OpenRead(name, cancellationToken),
                () => ThrowIfFailing("Read", name));
        }

        public Task<Stream> OpenWrite(string name, CancellationToken cancellationToken = default) =>
            Run("OpenWrite", name, () => Volume.OpenWrite(name, cancellationToken));

        public Task CreateContainer(string name, CancellationToken cancellationToken = default) =>
            Run("CreateContainer", name, () => Volume.CreateContainer(name, cancellationToken));

        public Task Delete(string name, CancellationToken cancellationToken = default) =>
            Run("Delete", name, () => Volume.Delete(name, cancellationToken));

        public Task Rename(string name, string newName, CancellationToken cancellationToken = default) =>
            Volume.Rename(name, newName, cancellationToken);

        public Task SetModifiedDate(string name, DateTime modifiedDate,
            CancellationToken cancellationToken = default) =>
            Run("SetModifiedDate", name, () => Volume.SetModifiedDate(name, modifiedDate, cancellationToken));

        private T Run<T>(string operation, string name, Func<T> run)
        {
            ThrowIfFailing(operation, name);
            return run();
        }

        private void ThrowIfFailing(string operation, string name)
        {
            if (!_failures.TryGetValue((operation, name), out var failure) || failure.Count == 0)
            {
                return;
            }

            _failures[(operation, name)] = (failure.Count - 1, failure.OnFail);
            failure.OnFail?.Invoke();
            throw new IOException($"{operation} failed");
        }
    }

    /// <summary>Stream reading 10 bytes before it fails.</summary>
    private sealed class FailingStream(Stream stream, Action throwIfFailing) : MemoryStream
    {
        private long _position;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (_position >= 10)
            {
                throwIfFailing();
            }

            var bytesRead = await stream.ReadAsync(buffer[..Math.Min(10, buffer.Length)], cancellationToken);
            _position += bytesRead;
            return bytesRead;
        }
    }
}
