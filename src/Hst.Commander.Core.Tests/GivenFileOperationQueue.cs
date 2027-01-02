using System.IO.Compression;
using Hst.Commander.Abstractions;
using Hst.Commander.Core.Volumes;

namespace Hst.Commander.Core.Tests;

public class GivenFileOperationQueue : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly string _rootPath = Directory.CreateTempSubdirectory("hst-commander-").FullName;
    private readonly string _sourcePath;
    private readonly string _destinationPath;
    private readonly FileOperationQueue _queue = new();

    public GivenFileOperationQueue()
    {
        // arrange - two files to copy to an empty directory
        _sourcePath = Directory.CreateDirectory(Path.Combine(_rootPath, "source")).FullName;
        _destinationPath = Directory.CreateDirectory(Path.Combine(_rootPath, "destination")).FullName;
        File.WriteAllText(Path.Combine(_sourcePath, "a.txt"), "a");
        File.WriteAllText(Path.Combine(_sourcePath, "b.txt"), "b");
    }

    public void Dispose()
    {
        _queue.CloseAsync(Timeout).GetAwaiter().GetResult();
        Directory.Delete(_rootPath, true);
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task When_OperationsAreQueued_Then_TheyRunOneAtATimeInOrder()
    {
        // arrange
        var (first, releaseFirst) = CreateBlocked("first");
        var (second, releaseSecond) = CreateBlocked("second");

        // act and assert - the second waits for the first
        _queue.Enqueue(first);
        _queue.Enqueue(second);
        Assert.Equal(FileOperationState.Running, first.State);
        Assert.Equal(FileOperationState.Waiting, second.State);
        Assert.Equal("Copy 0%, 1 waiting", _queue.StatusText);
        releaseFirst.SetResult();
        await WaitForAsync(() => second.State == FileOperationState.Running);
        Assert.True(first.IsSuccessful);
        releaseSecond.SetResult();
        await WaitForAsync(() => second.IsFinished);
        Assert.Null(_queue.StatusText);
        Assert.Null(_queue.QuitWarning);
    }

    [Fact]
    public async Task When_OperationIsStarted_Then_ItDoesNotWait()
    {
        // arrange
        var (first, releaseFirst) = CreateBlocked("first");
        var (second, releaseSecond) = CreateBlocked("second");
        _queue.Enqueue(first);

        // act
        _queue.Start(second);

        // assert
        Assert.Equal(FileOperationState.Running, second.State);
        releaseFirst.SetResult();
        releaseSecond.SetResult();
        await WaitForAsync(() => !_queue.IsActive);
    }

    [Fact]
    public async Task When_WaitingOperationIsOnHold_Then_TheNextRunsAndItRunsWhenResumed()
    {
        // arrange
        var (first, releaseFirst) = CreateBlocked("first");
        var held = Create("held", () => Task.CompletedTask);
        var last = Create("last", () => Task.CompletedTask);
        _queue.Enqueue(first);
        _queue.Enqueue(held);
        _queue.Enqueue(last);

        // act and assert
        held.Pause();
        releaseFirst.SetResult();
        await WaitForAsync(() => last.IsFinished);
        Assert.Equal(FileOperationState.Waiting, held.State);
        _queue.Resume(held);
        await WaitForAsync(() => held.IsSuccessful);
    }

    [Fact]
    public async Task When_OperationFails_Then_TheNextRunsAndItCanBeRetried()
    {
        // arrange
        var fail = true;
        var failing = Create("failing", () => fail ? throw new IOException("Disk is full") : Task.CompletedTask);
        var next = Create("next", () => Task.CompletedTask);

        // act and assert
        _queue.Enqueue(failing);
        _queue.Enqueue(next);
        await WaitForAsync(() => failing.IsFinished && next.IsFinished);
        Assert.Equal(FileOperationState.Failed, failing.State);
        Assert.Equal("Disk is full", failing.Exception?.Message);
        Assert.Equal("1 failed", _queue.StatusText);
        Assert.False(next.CanRetry);
        fail = false;
        _queue.Retry(failing);
        await WaitForAsync(() => failing.IsSuccessful);
        Assert.Null(failing.Exception);
    }

    [Fact]
    public async Task When_QueueIsClosed_Then_OperationsAreCancelledAndNoneStart()
    {
        // arrange
        var (running, _) = CreateBlocked("running");
        var waiting = Create("waiting", () => Task.CompletedTask);
        _queue.Enqueue(running);
        _queue.Enqueue(waiting);
        Assert.StartsWith("2 file operations", _queue.QuitWarning);

        // act
        await _queue.CloseAsync(Timeout);

        // assert
        Assert.Equal(FileOperationState.Cancelled, running.State);
        Assert.Equal(FileOperationState.Cancelled, waiting.State);
        var late = Create("late", () => Task.CompletedTask);
        _queue.Enqueue(late);
        Assert.Equal(FileOperationState.Cancelled, late.State);
    }

    [Fact]
    public async Task When_OperationIsDone_Then_ItsPathsAreTakenOnceAndItCanBeCleared()
    {
        // arrange
        var operation = Create("copy", () => Task.CompletedTask);
        _queue.Enqueue(operation);
        await WaitForAsync(() => operation.IsFinished);

        // act and assert - cleared before the panes were listed, the paths are still returned
        _queue.Clear();
        Assert.Equal(["path of copy"], _queue.TakeChangedPaths());
        Assert.Empty(_queue.TakeChangedPaths());
        Assert.Empty(_queue.Operations);
    }

    [Fact]
    public async Task When_PanesChangeLocationWhileCopyWaits_Then_CapturedLocationsAreUsed()
    {
        // arrange
        using var source = new NavigationContext(_sourcePath);
        using var destination = new NavigationContext(_destinationPath);
        var (blocking, release) = CreateBlocked("blocking");
        _queue.Enqueue(blocking);
        var copy = await CreateAsync(false, source, destination);

        // act
        _queue.Enqueue(copy);
        await source.ChangeLocationAsync(_rootPath);
        await destination.ChangeLocationAsync(_rootPath);
        release.SetResult();
        await WaitForAsync(() => copy.IsFinished);

        // assert
        Assert.Null(copy.Exception);
        Assert.Equal(["a.txt", "b.txt"], GetFileNames(_destinationPath));
        Assert.Equal([_sourcePath, _destinationPath], copy.Paths);
    }

    [Fact]
    public async Task When_DestinationImageIsClosedWhileMoveWaits_Then_FilesAreMovedIntoImage()
    {
        // arrange - a directory in a writable zip archive, left before the move runs
        var archivePath = Path.Combine(_destinationPath, "archive.zip");
        await using (var archive = await ZipFile.OpenAsync(archivePath, ZipArchiveMode.Create))
        {
            archive.CreateEntry("dir/");
        }

        using var source = new NavigationContext(_sourcePath);
        using var destination = new NavigationContext(_rootPath);
        await destination.ChangeLocationAsync(Path.Combine(archivePath, "dir"));
        var (blocking, release) = CreateBlocked("blocking");
        _queue.Enqueue(blocking);
        var move = await CreateAsync(true, source, destination);

        // act
        _queue.Enqueue(move);
        await destination.ChangeLocationAsync(_rootPath);
        release.SetResult();
        await WaitForAsync(() => move.IsFinished);

        // assert
        Assert.Null(move.Exception);
        Assert.Empty(GetFileNames(_sourcePath));
        await using var result = await ZipFile.OpenReadAsync(archivePath);
        Assert.Equal(["dir/a.txt", "dir/b.txt"],
            result.Entries.Select(entry => entry.FullName).Where(name => !name.EndsWith('/')).Order());
    }

    [Fact]
    public async Task When_CopyIsPaused_Then_ItStopsUntilResumed()
    {
        // arrange - paused before it starts, so nothing may be copied
        using var source = new NavigationContext(_sourcePath);
        using var destination = new NavigationContext(_destinationPath);
        var copy = await CreateAsync(false, source, destination);
        copy.Pause();

        // act and assert
        _queue.Start(copy);
        await Task.Delay(200);
        Assert.Equal("Paused 0%", copy.StateText);
        Assert.Empty(GetFileNames(_destinationPath));
        _queue.Resume(copy);
        await WaitForAsync(() => copy.IsSuccessful);
        Assert.Equal(["a.txt", "b.txt"], GetFileNames(_destinationPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task When_PausedInTheMiddleOfAFile_Then_ItContinuesOrThePartialFileIsDeleted(bool isCancelled)
    {
        // arrange - blocks of 1 MB, paused by the progress of the file
        var data = new byte[8 * 1024 * 1024 + 3];
        new Random(1).NextBytes(data);
        using var source = new TestStreamVolume(data);
        var destination = new LocalVolume(_destinationPath);
        FileOperation? operation = null;
        operation = new FileOperation("Copy", "copy", (progress, _, errorHandler, cancellationToken) =>
            source.CopyToAsync([new Entry("big.bin", EntryType.Item, data.Length)], destination,
                new CopyOptions(ErrorHandler: errorHandler), progress, cancellationToken));
        source.BlockRead = () => operation.Pause();

        // act and assert
        _queue.Start(operation);
        await WaitForAsync(() => operation.IsPaused && source.BlocksRead > 0);
        await Task.Delay(100);
        var blocksRead = source.BlocksRead;
        await Task.Delay(100);
        Assert.Equal(blocksRead, source.BlocksRead);
        source.BlockRead = null;
        if (isCancelled)
        {
            operation.Cancel();
            await WaitForAsync(() => operation.IsFinished);
            Assert.Equal(FileOperationState.Cancelled, operation.State);
            Assert.Empty(GetFileNames(_destinationPath));
            return;
        }

        operation.Resume();
        await WaitForAsync(() => operation.IsFinished);
        Assert.Equal(data, await File.ReadAllBytesAsync(Path.Combine(_destinationPath, "big.bin")));
    }

    [Fact]
    public async Task When_FileExists_Then_OperationWaitsForAnswer()
    {
        // arrange
        await File.WriteAllTextAsync(Path.Combine(_destinationPath, "a.txt"), "old");
        using var source = new NavigationContext(_sourcePath);
        using var destination = new NavigationContext(_destinationPath);
        var copy = await CreateAsync(false, source, destination);

        // act and assert
        _queue.Enqueue(copy);
        await WaitForAsync(() => copy.Question != null);
        Assert.Equal("a.txt", copy.Question?.Overwrite?.Name);
        Assert.Equal("Copy needs answer", _queue.StatusText);
        copy.Question?.Answer(OverwriteAnswer.Yes);
        await WaitForAsync(() => copy.IsSuccessful);
        Assert.Equal("a", await File.ReadAllTextAsync(Path.Combine(_destinationPath, "a.txt")));
    }

    [Fact]
    public async Task When_QuestionIsAnswered_Then_ItIsNotAskedAgainAndTheFirstAnswerCounts()
    {
        // arrange - the answer is given while the operation can't go on yet
        await File.WriteAllTextAsync(Path.Combine(_destinationPath, "a.txt"), "old");
        using var source = new NavigationContext(_sourcePath);
        using var destination = new NavigationContext(_destinationPath);
        for (var i = 0; i < 20; i++)
        {
            var copy = await CreateAsync(false, source, destination);
            _queue.Start(copy);
            await WaitForAsync(() => copy.Question != null);
            var question = copy.Question!;

            // act
            question.Answer(OverwriteAnswer.No);
            var next = copy.Question;
            question.Answer(OverwriteAnswer.Yes);

            // assert
            Assert.NotSame(question, next);
            await WaitForAsync(() => copy.IsFinished || copy.Question != null);
            copy.Cancel();
            await WaitForAsync(() => copy.IsFinished);
            Assert.Equal("old", await File.ReadAllTextAsync(Path.Combine(_destinationPath, "a.txt")));
        }
    }

    [Theory]
    [InlineData(CopyErrorAnswer.Cancel, FileOperationState.Cancelled)]
    [InlineData(CopyErrorAnswer.Skip, FileOperationState.Completed)]
    public async Task When_ErrorIsAnswered_Then_OperationStopsOrCompletesWithErrors(CopyErrorAnswer answer,
        FileOperationState state)
    {
        // arrange - a file deleted after it was listed
        using var source = new NavigationContext(_sourcePath);
        using var destination = new NavigationContext(_destinationPath);
        var copy = await CreateAsync(false, source, destination);
        File.Delete(Path.Combine(_sourcePath, "a.txt"));

        // act
        _queue.Enqueue(copy);
        await WaitForAsync(() => copy.Question != null);
        copy.Question?.Answer(answer);
        await WaitForAsync(() => copy.IsFinished);

        // assert
        Assert.Equal(state, copy.State);
        Assert.True(copy.CanRetry);
        Assert.Equal(answer == CopyErrorAnswer.Skip, copy.SkippedErrors != null);
    }

    [Fact]
    public async Task When_StoppedMoveIsRetried_Then_EntriesMovedBeforeAreLeftOut()
    {
        // arrange - b.txt exists, so a.txt is moved by renaming before asking about b.txt
        await File.WriteAllTextAsync(Path.Combine(_destinationPath, "b.txt"), "old");
        using var source = new NavigationContext(_sourcePath);
        using var destination = new NavigationContext(_destinationPath);
        var move = await CreateAsync(true, source, destination);
        _queue.Enqueue(move);
        await WaitForAsync(() => move.Question != null);
        move.Cancel();
        await WaitForAsync(() => move.IsFinished);
        Assert.Equal(["b.txt"], GetFileNames(_sourcePath));

        // act
        _queue.Retry(move);
        await WaitForAsync(() => move.Question != null);
        Assert.Equal("b.txt", move.Question?.Overwrite?.Name);
        move.Question?.Answer(OverwriteAnswer.Yes);
        await WaitForAsync(() => move.IsFinished);

        // assert
        Assert.Null(move.Exception);
        Assert.Empty(GetFileNames(_sourcePath));
        Assert.Equal("b", await File.ReadAllTextAsync(Path.Combine(_destinationPath, "b.txt")));
    }

    private static async Task<FileOperation> CreateAsync(bool isMove, NavigationContext source,
        NavigationContext destination)
    {
        var entries = (await source.ListEntriesAsync()).Where(entry => entry.Name != Paths.Parent).ToList();
        return FileOperationQueue.Create(isMove, entries, source, destination, destination.CurrentPath,
            EntryFilter.All);
    }

    private static FileOperation Create(string name, Func<Task> work) =>
        new("Copy", name, async (_, _, _, _) => await work(), [$"path of {name}"]);

    /// <summary>Operation running until it's released or cancelled.</summary>
    private static (FileOperation Operation, TaskCompletionSource Release) CreateBlocked(string name)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return (new FileOperation("Copy", name,
            (_, _, _, cancellationToken) => release.Task.WaitAsync(cancellationToken)), release);
    }

    private static IEnumerable<string?> GetFileNames(string path) =>
        Directory.GetFiles(path).Select(Path.GetFileName).Order();

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var start = Environment.TickCount64;
        while (!condition())
        {
            Assert.True(Environment.TickCount64 - start < Timeout.TotalMilliseconds, "Timed out");
            await Task.Delay(5);
        }
    }

    /// <summary>Volume with one file, telling when a block of it has been read.</summary>
    private sealed class TestStreamVolume(byte[] data) : IVolume, IDisposable
    {
        private int _blocksRead;

        public Action? BlockRead { get; set; }
        public int BlocksRead => Volatile.Read(ref _blocksRead);
        public string Name => "Test";
        public IReadOnlyList<string> CurrentPathComponents => [];

        public Task<Stream> OpenRead(string name, CancellationToken cancellationToken = default) =>
            Task.FromResult<Stream>(new BlockStream(data, this));

        public IAsyncEnumerable<IEntry> ListEntries(CancellationToken cancellationToken = default) =>
            AsyncEnumerable.Empty<IEntry>();

        public Task ChangeDirectory(IEnumerable<string> pathComponents, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<Stream> OpenWrite(string name, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task CreateContainer(string name, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Delete(string name, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Rename(string name, string newName, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task SetModifiedDate(string name, DateTime modifiedDate, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public void Dispose()
        {
        }

        private sealed class BlockStream(byte[] data, TestStreamVolume volume) : MemoryStream(data)
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                var count = await base.ReadAsync(buffer, cancellationToken);
                Interlocked.Increment(ref volume._blocksRead);
                volume.BlockRead?.Invoke();
                return count;
            }
        }
    }
}
