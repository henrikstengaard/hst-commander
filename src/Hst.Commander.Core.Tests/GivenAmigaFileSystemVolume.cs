using System.Reflection;
using Hst.Amiga.FileSystems;
using Hst.Amiga.FileSystems.FastFileSystem;
using Hst.Commander.Plugins.Amiga;

namespace Hst.Commander.Core.Tests;

public class GivenAmigaFileSystemVolume : IAsyncLifetime
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"hst-commander-{Guid.NewGuid()}.adf");
    private FileStream _stream = null!;
    private CountingProxy _proxy = null!;
    private AmigaFileSystemVolume _volume = null!;

    public async Task InitializeAsync()
    {
        await AmigaTestData.CreateAdf(_path);
        _stream = File.Open(_path, System.IO.FileMode.Open);
        var counting = DispatchProxy.Create<IFileSystemVolume, CountingProxy>();
        _proxy = (CountingProxy)(object)counting;
        _proxy.Target = await FastFileSystemVolume.MountAdf(_stream);
        _volume = new AmigaFileSystemVolume("Adf", counting, true, 30);
    }

    public Task DisposeAsync()
    {
        _volume.Dispose();
        _stream.Dispose();
        File.Delete(_path);
        return Task.CompletedTask;
    }

    private async Task WriteFileAsync(string name)
    {
        await using var stream = await _volume.OpenWrite(name);
        await stream.WriteAsync("file"u8.ToArray());
    }

    [Fact]
    public async Task When_FlushesAreNotDeferred_Then_EachChangeIsFlushed()
    {
        // act
        await _volume.CreateContainer("dir1");
        await WriteFileAsync("file1");
        await _volume.SetModifiedDate("file1", DateTime.UtcNow);

        // assert
        Assert.Equal(3, _proxy.Flushes);
    }

    [Fact]
    public async Task When_FlushesAreDeferred_Then_ChangesAreFlushedTogether()
    {
        // arrange
        _volume.SetDeferFlush(true);

        // act
        await _volume.CreateContainer("dir1");
        await WriteFileAsync("file1");
        var flushesBefore = _proxy.Flushes;
        await _volume.FlushAsync();
        var flushesAfter = _proxy.Flushes;
        await _volume.FlushAsync();

        // assert
        Assert.Equal(0, flushesBefore);
        Assert.Equal(1, flushesAfter);
        Assert.Equal(1, _proxy.Flushes);
    }

    [Fact]
    public async Task When_ManyChangesAreDeferred_Then_TheyAreFlushedNowAndThenButNotWithAnOpenFile()
    {
        // arrange
        _volume.SetDeferFlush(true);
        await _volume.CreateContainer("dir1");

        // act
        int flushesWithOpenFile;
        await using (await _volume.OpenWrite("file1"))
        {
            for (var i = 0; i < 150; i++)
            {
                await _volume.SetModifiedDate("dir1", DateTime.UtcNow);
            }

            flushesWithOpenFile = _proxy.Flushes;
        }

        // assert
        Assert.Equal(0, flushesWithOpenFile);
        Assert.Equal(1, _proxy.Flushes);
    }

    [Fact]
    public async Task When_FlushFails_Then_NextFlushTriesAgain()
    {
        // arrange
        _volume.SetDeferFlush(true);
        await _volume.CreateContainer("dir1");
        _proxy.FlushException = new IOException("Disk error");

        // act
        await Assert.ThrowsAsync<IOException>(() => _volume.FlushAsync());
        _proxy.FlushException = null;
        await _volume.FlushAsync();

        // assert
        Assert.Equal(1, _proxy.Flushes);
    }

    [Fact]
    public async Task When_EntriesAreFoundByName_Then_CaseIsIgnoredAndTheDirectoryIsNotListed()
    {
        // arrange
        await WriteFileAsync("File1");

        // act
        await using (await _volume.OpenRead("fILE1"))
        {
        }

        // assert
        Assert.Equal(0, _proxy.Listings);
        await Assert.ThrowsAsync<FileNotFoundException>(() => _volume.OpenRead("file2"));
        await Assert.ThrowsAsync<FileNotFoundException>(() => _volume.OpenRead(""));
    }

    [Fact]
    public async Task When_NameHasBackslash_Then_ItIsLookedUpWithoutError()
    {
        // act & assert
        await Assert.ThrowsAsync<FileNotFoundException>(() => _volume.OpenRead(@"a\b"));
        Assert.Equal(1, _proxy.Listings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task When_LinkIsOpened_Then_FileItLinksToIsRead(bool isPfs3)
    {
        // arrange
        var path = _path + ".hdf";
        try
        {
            await AmigaTestData.CreatePartitionImage(path,
                isPfs3 ? AmigaTestData.Pfs3DosType : AmigaTestData.Dos3DosType);
            await using var stream = File.Open(path, System.IO.FileMode.Open);
            using var volume = await AmigaFileSystems.MountPartitionImage(stream, "1");
            await using (var file = await volume.OpenWrite("file1"))
            {
                await file.WriteAsync("file"u8.ToArray());
            }

            var fileSystemVolume = (IFileSystemVolume)typeof(AmigaFileSystemVolume)
                .GetField("_fileSystemVolume", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(volume)!;
            await fileSystemVolume.CreateLink("link1", "file1");

            // act
            await using var link = await volume.OpenRead("LINK1");
            using var reader = new StreamReader(link);

            // assert
            Assert.Equal("file", await reader.ReadToEndAsync());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task When_NameIsLongerThanPfs3Allows_Then_EntryStartingWithItIsNotFound()
    {
        // arrange
        var path = _path + ".hdf";
        try
        {
            await AmigaTestData.CreatePartitionImage(path, AmigaTestData.Pfs3DosType);
            await using var stream = File.Open(path, System.IO.FileMode.Open);
            using var volume = await AmigaFileSystems.MountPartitionImage(stream, "1");
            var longestName = new string('a', 106);
            await using (await volume.OpenWrite(longestName))
            {
            }

            // act & assert
            await using (await volume.OpenRead(longestName))
            {
            }

            await Assert.ThrowsAsync<FileNotFoundException>(() => volume.OpenRead(longestName + "b"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>Passes calls to a file system, counting flushes and listings.</summary>
    public class CountingProxy : DispatchProxy
    {
        public IFileSystemVolume Target { get; set; } = null!;
        public Exception? FlushException { get; set; }
        public int Flushes { get; private set; }
        public int Listings { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod!.Name)
            {
                case nameof(IFileSystemVolume.Flush) when FlushException != null:
                    return Task.FromException(FlushException);
                case nameof(IFileSystemVolume.Flush):
                    Flushes++;
                    break;
                case nameof(IFileSystemVolume.ListEntries):
                    Listings++;
                    break;
            }

            return targetMethod.Invoke(Target, args);
        }
    }
}
