using Hst.Commander.Abstractions;
using Hst.Commander.Core.Volumes;
using Hst.Commander.Plugins.Disk;
using Hst.Commander.Plugins.Zip;

namespace Hst.Commander.Core.Tests;

/// <summary>Creating volumes filled with entries (<see cref="IContentVolumeCreator" />), e.g. SquashFS.</summary>
public sealed class GivenNavigationContextCreatingContentVolume : IDisposable
{
    private static readonly Dictionary<string, object?> NoInput = new();
    private readonly SquashFsVolumeCreator _creator = new();
    private readonly string _rootPath =
        Path.Combine(Path.GetTempPath(), $"hst-commander-tests-{Guid.NewGuid():N}");

    public GivenNavigationContextCreatingContentVolume()
    {
        Directory.CreateDirectory(Path.Combine(_rootPath, "dir"));
        File.WriteAllText(Path.Combine(_rootPath, "a.txt"), "a");
        File.WriteAllText(Path.Combine(_rootPath, "b.txt"), "b");
        File.WriteAllText(Path.Combine(_rootPath, "dir", "c.txt"), "c");
    }

    public void Dispose() => Directory.Delete(_rootPath, true);

    private static async Task<List<string>> OpenAndListAsync(NavigationContext context, string name)
    {
        var entry = (await context.ListEntriesAsync()).Single(entry => entry.Name == name);
        await context.OpenEntryAsync(entry);
        return (await context.ListEntriesAsync()).Select(listed => listed.Name).ToList();
    }

    [Fact]
    public async Task When_NothingIsMarked_Then_VolumeHasAllEntriesButItself()
    {
        // arrange
        using var context = new NavigationContext(_rootPath);
        await context.ListEntriesAsync();
        var contentsText = context.GetVolumeCreatorContentsText(_creator);

        // act
        await context.CreateVolumeAsync(_creator, "all", NoInput, context.GetVolumeCreatorEntries(), null);

        // assert
        Assert.Equal("All 3 entries will be included", contentsText);
        Assert.Equal(["..", "dir", "a.txt", "b.txt"], await OpenAndListAsync(context, "all.sqxz"));
    }

    [Fact]
    public async Task When_EntriesAreMarked_Then_VolumeHasOnlyThem()
    {
        // arrange
        using var context = new NavigationContext(_rootPath);
        var entries = await context.ListEntriesAsync();
        context.SetMark(entries.Single(entry => entry.Name == "b.txt"), true);
        var contentsText = context.GetVolumeCreatorContentsText(_creator);

        // act
        await context.CreateVolumeAsync(_creator, "marked", NoInput, context.GetVolumeCreatorEntries(), null);

        // assert
        Assert.Equal("1 marked entry will be included", contentsText);
        Assert.Null(context.GetVolumeCreatorContentsText(new ExFatVolumeCreator()));
        Assert.Equal(["..", "b.txt"], await OpenAndListAsync(context, "marked.sqxz"));
    }

    [Fact]
    public async Task When_FileExists_Then_ItIsKeptAndIOExceptionIsThrown()
    {
        // arrange
        await File.WriteAllTextAsync(Path.Combine(_rootPath, "old.sqxz"), "old");
        using var context = new NavigationContext(_rootPath);
        await context.ListEntriesAsync();

        // act & assert
        await Assert.ThrowsAsync<IOException>(() =>
            context.CreateVolumeAsync(_creator, "old", NoInput, context.GetVolumeCreatorEntries(), null));
        Assert.Equal("old", await File.ReadAllTextAsync(Path.Combine(_rootPath, "old.sqxz")));
    }

    [Fact]
    public async Task When_CreatingIsCancelled_Then_PartialFileIsDeleted()
    {
        // arrange
        using var context = new NavigationContext(_rootPath);
        await context.ListEntriesAsync();
        using var cancellation = new CancellationTokenSource();
        var progress = new ActionProgress(_ => cancellation.Cancel());

        // act & assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => context.CreateVolumeAsync(_creator, "cancelled",
            NoInput, context.GetVolumeCreatorEntries(), progress, cancellation.Token));
        Assert.False(File.Exists(Path.Combine(_rootPath, "cancelled.sqxz")));
    }

    [Fact]
    public async Task When_CreatingInWritableImage_Then_VolumeIsCopiedIntoIt()
    {
        // arrange
        await using (var stream = File.Create(Path.Combine(_rootPath, "archive.zip")))
        {
            await new ZipVolumeCreator().Create(stream, new VolumeCreatorValues(NoInput));
        }

        using var source = new NavigationContext(_rootPath);
        using var context = new NavigationContext(_rootPath);
        await OpenAndListAsync(context, "archive.zip");
        var sourceEntries = (await source.ListEntriesAsync()).Where(entry => entry.Name is "a.txt" or "dir").ToList();
        await source.CopyAsync(sourceEntries, context, context.CurrentPath, "*");
        await context.ListEntriesAsync();
        var progress = new List<CopyProgress>();

        // act
        await context.CreateVolumeAsync(_creator, "inside", NoInput, context.GetVolumeCreatorEntries(),
            new ActionProgress(progress.Add));

        // assert
        Assert.Equal("inside.sqxz", progress[^1].CurrentName);
        Assert.Equal(["..", "dir", "a.txt"], await OpenAndListAsync(context, "inside.sqxz"));
    }

    private sealed class ActionProgress(Action<CopyProgress> report) : IProgress<CopyProgress>
    {
        public void Report(CopyProgress value) => report(value);
    }
}
