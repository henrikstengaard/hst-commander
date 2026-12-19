using Hst.Commander.Abstractions;

namespace Hst.Commander.Core.Tests;

public class GivenSharedImages
{
    private readonly List<string> _calls = [];

    private async Task<SharedImageVolume> OpenAsync(string id) =>
        await SharedImages.OpenAsync(id, "image", new ImageFileVolume(_calls), new ImageProvider(_calls), default);

    [Fact]
    public async Task When_BatchEnds_Then_VolumeIsFlushedBeforeTheStreamIsCommitted()
    {
        // arrange
        using var view = await OpenAsync(Guid.NewGuid().ToString());

        // act
        await view.BeginBatchAsync();
        await view.EndBatchAsync();

        // assert
        Assert.Equal(["defer True", "defer False", "flush", "commit"], _calls);
    }

    [Fact]
    public async Task When_CacheAsksToBeFlushedDuringBatch_Then_VolumeIsFlushedBeforeTheStreamIsCommitted()
    {
        // arrange
        using var view = await OpenAsync(Guid.NewGuid().ToString());
        await view.BeginBatchAsync();

        // act
        await view.SupportsAmigaMetadata();

        // assert
        Assert.Equal(["defer True", "flush", "commit"], _calls);
        await view.EndBatchAsync();
    }

    [Fact]
    public async Task When_TwoBatchesUseAnImage_Then_FlushesAreDeferredUntilBothHaveEnded()
    {
        // arrange
        var id = Guid.NewGuid().ToString();
        using var view1 = await OpenAsync(id);
        using var view2 = await OpenAsync(id);

        // act
        await view1.BeginBatchAsync();
        await view2.BeginBatchAsync();
        await view1.EndBatchAsync();
        await view2.EndBatchAsync();

        // assert
        Assert.Equal(["defer True", "flush", "commit", "defer False", "flush", "commit"], _calls);
    }

    private sealed class ImageFileVolume(List<string> calls) : TestVolume, IVolume
    {
        Task<Stream> IVolume.OpenReadWrite(string name, CancellationToken cancellationToken) =>
            Task.FromResult<Stream>(new CachingStream(calls));
    }

    private sealed class ImageProvider(List<string> calls) : IFileVolumeProvider
    {
        public string Name => "Image";
        public string Description => "Image";

        public Task<bool> IsMatch(string name, Stream stream, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public Task<IVolume> CreateVolume(Stream stream, CancellationToken cancellationToken = default) =>
            Task.FromResult<IVolume>(CreateVolume());

        private DeferringVolume CreateVolume()
        {
            // a test volume has its root when it has entries
            var volume = new DeferringVolume(calls);
            volume.AddEntry([], new TestEntry("dir1", EntryType.Container));
            return volume;
        }
    }

    private sealed class DeferringVolume(List<string> calls) : TestVolume, IVolume
    {
        void IVolume.SetDeferFlush(bool deferFlush) => calls.Add($"defer {deferFlush}");

        Task IVolume.FlushAsync(CancellationToken cancellationToken)
        {
            calls.Add("flush");
            return Task.CompletedTask;
        }
    }

    /// <summary>Stream always asking to be flushed.</summary>
    private sealed class CachingStream(List<string> calls) : MemoryStream, IWriteCache
    {
        public bool HasCachedWrites => true;
        public long CachedWriteBytes => 1;
        public bool ShouldFlush => true;

        public void Commit(IProgress<long>? progress = null) => calls.Add("commit");
    }
}
