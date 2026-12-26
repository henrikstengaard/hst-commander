using System.IO.Compression;
using Hst.Amiga.DataTypes.UaeMetafiles;
using Hst.Commander.Abstractions;
using Hst.Commander.Core.Volumes;
using Hst.Commander.Plugins.LhaLzx;
using Hst.Commander.Plugins.Zip;

namespace Hst.Commander.Core.Tests;

/// <summary>Creating zip and lha archives filled with the marked or all entries (F9).</summary>
public sealed class GivenArchiveVolumeCreators : IDisposable
{
    private static readonly Dictionary<string, object?> NoInput = new();
    private static readonly DateTime Date = new(2024, 5, 17, 13, 37, 42, DateTimeKind.Utc);
    private readonly string _rootPath =
        Path.Combine(Path.GetTempPath(), $"hst-commander-tests-{Guid.NewGuid():N}");

    public GivenArchiveVolumeCreators()
    {
        Directory.CreateDirectory(Path.Combine(_rootPath, "dir", "sub"));
        Directory.CreateDirectory(Path.Combine(_rootPath, "empty"));
        var random = new byte[300_000];
        new Random(1).NextBytes(random);
        File.WriteAllBytes(Path.Combine(_rootPath, "random.bin"), random);
        File.WriteAllBytes(Path.Combine(_rootPath, "zero.txt"), []);
        File.WriteAllText(Path.Combine(_rootPath, "dir", "text.txt"), new string('a', 500_000));
        File.WriteAllText(Path.Combine(_rootPath, "dir", "sub", "blåbær.txt"), "b");
        foreach (var path in Directory.GetFiles(_rootPath, "*", SearchOption.AllDirectories))
        {
            File.SetLastWriteTimeUtc(path, Date);
        }

        Directory.SetLastWriteTimeUtc(Path.Combine(_rootPath, "dir"), Date);
    }

    public void Dispose() => Directory.Delete(_rootPath, true);

    private static IContentVolumeCreator GetCreator(string extension) =>
        VolumeProviders.Creators.OfType<IContentVolumeCreator>().Single(creator => creator.FileExtension == extension);

    private static async Task OpenAsync(NavigationContext context, string name) =>
        await context.OpenEntryAsync((await context.ListEntriesAsync()).Single(entry => entry.Name == name));

    /// <summary>Reads all files and directories of a volume by path, directories without contents.</summary>
    private static async Task<Dictionary<string, (byte[]? Data, IEntry Entry)>> ReadAllAsync(IVolume volume,
        string path = "")
    {
        var result = new Dictionary<string, (byte[]?, IEntry)>();
        foreach (var entry in await volume.ListEntries().ToListAsync())
        {
            if (entry.Type == EntryType.Item)
            {
                await using var stream = await volume.OpenRead(entry.Name);
                var data = new MemoryStream();
                await stream.CopyToAsync(data);
                result[path + entry.Name] = (data.ToArray(), entry);
                continue;
            }

            result[path + entry.Name + "/"] = (null, entry);
            await volume.ChangeDirectory([entry.Name]);
            foreach (var (childPath, child) in await ReadAllAsync(volume, path + entry.Name + "/"))
            {
                result[childPath] = child;
            }

            await volume.ChangeDirectory([Paths.Parent]);
        }

        return result;
    }

    private async Task<Dictionary<string, (byte[]? Data, IEntry Entry)>> ReadArchiveAsync(string name)
    {
        var stream = new MemoryStream(await File.ReadAllBytesAsync(Path.Combine(_rootPath, name)), false);
        return await ReadAllAsync(name.EndsWith(".zip") ? ZipVolume.Create(stream) : await LhaVolume.Create(stream));
    }

    [Theory]
    [InlineData(".zip")]
    [InlineData(".lha")]
    public async Task When_NothingIsMarked_Then_ArchiveHasAllEntriesButItself(string extension)
    {
        // arrange
        using var context = new NavigationContext(_rootPath);
        await context.ListEntriesAsync();
        var creator = GetCreator(extension);
        var text = context.GetVolumeCreatorContentsText(creator);
        var progress = new List<CopyProgress>();

        // act
        await context.CreateVolumeAsync(creator, "all", NoInput, context.GetVolumeCreatorEntries(),
            new ActionProgress(progress.Add));

        // assert
        Assert.Equal("All 4 entries will be included", text);
        var archive = await ReadArchiveAsync("all" + extension);
        Assert.Equal(["dir/", "dir/sub/", "dir/sub/blåbær.txt", "dir/text.txt", "empty/", "random.bin", "zero.txt"],
            archive.Keys.Order(StringComparer.Ordinal));
        foreach (var (path, (data, entry)) in archive.Where(item => item.Value.Data != null))
        {
            Assert.Equal(await File.ReadAllBytesAsync(Path.Combine(_rootPath, path)), data);
            Assert.InRange((entry.ModifiedDate!.Value - Date).Duration(), TimeSpan.Zero, TimeSpan.FromSeconds(2));
        }

        Assert.InRange((archive["dir/"].Entry.ModifiedDate!.Value - Date).Duration(), TimeSpan.Zero,
            TimeSpan.FromSeconds(2));
        Assert.Equal((4, 4, 800_001L, 800_001L), (progress[^1].CopiedItems, progress[^1].TotalItems,
            progress[^1].CopiedBytes, progress[^1].TotalBytes));
    }

    [Theory]
    [InlineData(".zip")]
    [InlineData(".lha")]
    public async Task When_EntriesAreMarked_Then_ArchiveHasOnlyThemAndIsWritable(string extension)
    {
        // arrange
        using var context = new NavigationContext(_rootPath);
        using var source = new NavigationContext(_rootPath);
        var entries = await context.ListEntriesAsync();
        context.SetMark(entries.Single(entry => entry.Name == "dir"), true);
        context.SetMark(entries.Single(entry => entry.Name == "zero.txt"), true);
        var creator = GetCreator(extension);
        var text = context.GetVolumeCreatorContentsText(creator);

        // act
        await context.CreateVolumeAsync(creator, "marked", NoInput, context.GetVolumeCreatorEntries(), null);
        await OpenAsync(context, "marked" + extension);
        await source.CopyAsync((await source.ListEntriesAsync()).Where(entry => entry.Name == "random.bin").ToList(),
            context, context.CurrentPath, "*");

        // assert
        Assert.Equal("2 marked entries will be included", text);
        Assert.Equal(["..", "dir", "random.bin", "zero.txt"],
            (await context.ListEntriesAsync()).Select(entry => entry.Name));
    }

    [Theory]
    [InlineData(".zip")]
    [InlineData(".lha")]
    public async Task When_CreatingIsCancelledInFile_Then_PartialFileIsDeleted(string extension)
    {
        // arrange
        using var context = new NavigationContext(_rootPath);
        await context.ListEntriesAsync();
        using var cancellation = new CancellationTokenSource();
        var progress = new ActionProgress(value =>
        {
            if (value.CurrentBytes > 0)
            {
                cancellation.Cancel();
            }
        });

        // act & assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => context.CreateVolumeAsync(GetCreator(extension),
            "cancelled", NoInput, context.GetVolumeCreatorEntries(), progress, cancellation.Token));
        Assert.False(File.Exists(Path.Combine(_rootPath, "cancelled" + extension)));
    }

    [Theory]
    [InlineData(".zip")]
    [InlineData(".lha")]
    public async Task When_DirectoryIsEmpty_Then_EmptyArchiveIsCreated(string extension)
    {
        // arrange
        using var context = new NavigationContext(Path.Combine(_rootPath, "empty"));
        await context.ListEntriesAsync();
        var creator = GetCreator(extension);
        var text = context.GetVolumeCreatorContentsText(creator);

        // act
        await context.CreateVolumeAsync(creator, "new", NoInput, context.GetVolumeCreatorEntries(), null);
        await OpenAsync(context, "new" + extension);

        // assert
        Assert.Equal("Nothing will be included (empty directory)", text);
        Assert.Equal([".."], (await context.ListEntriesAsync()).Select(entry => entry.Name));
    }

    [Fact]
    public async Task When_CreatingInsideZip_Then_StreamsThatCantSeekAreRead()
    {
        // arrange
        using var context = new NavigationContext(_rootPath);
        await context.ListEntriesAsync();
        await context.CreateVolumeAsync(GetCreator(".zip"), "outer", NoInput, context.GetVolumeCreatorEntries(), null);
        await OpenAsync(context, "outer.zip");
        await context.ListEntriesAsync();

        // act
        await context.CreateVolumeAsync(GetCreator(".lha"), "inner", NoInput, context.GetVolumeCreatorEntries(), null);
        await OpenAsync(context, "inner.lha");

        // assert
        Assert.Equal(["..", "dir", "empty", "random.bin", "zero.txt"],
            (await context.ListEntriesAsync()).Select(entry => entry.Name));
        using var location = await context.OpenLocationAsync();
        Assert.Equal(await File.ReadAllBytesAsync(Path.Combine(_rootPath, "random.bin")),
            (await ReadAllAsync(location.Volume))["random.bin"].Data);
    }

    [Theory]
    [InlineData(UaeMetadataFormat.UaeFsDb)]
    [InlineData(UaeMetadataFormat.None)]
    public async Task When_EntriesHaveUaeMetadata_Then_LhaHasItUnlessTurnedOff(UaeMetadataFormat format)
    {
        // arrange: a file and a directory with names that need encoding, and a file in the directory
        var path = Path.Combine(_rootPath, "uae");
        Directory.CreateDirectory(Path.Combine(path, "what%3f"));
        await File.WriteAllTextAsync(Path.Combine(path, "what%3f", "s%2a"), "script");
        foreach (var name in new[] { "what%3f", Path.Combine("what%3f", "s%2a") })
        {
            await File.WriteAllBytesAsync(Path.Combine(path, name + ".uaem"), UaeMetafileWriter.Build(
                new UaeMetafile { ProtectionBits = "-s--rwed", Date = Date, Comment = "note" }));
        }

        using var context = new NavigationContext(path) { UaeMetadata = format };
        await context.ListEntriesAsync();

        // act
        await context.CreateVolumeAsync(GetCreator(".lha"), "amiga", NoInput, context.GetVolumeCreatorEntries(), null);

        // assert
        var archive = await ReadArchiveAsync(Path.Combine("uae", "amiga.lha"));
        if (format == UaeMetadataFormat.None)
        {
            Assert.Equal(["what%3f.uaem", "what%3f/", "what%3f/s%2a", "what%3f/s%2a.uaem"],
                archive.Keys.Order(StringComparer.Ordinal));
            return;
        }

        Assert.Equal(["what?/", "what?/s*"], archive.Keys.Order(StringComparer.Ordinal));
        Assert.All(archive.Values, item => Assert.Equal(new AmigaMetadata(0x40, "note"), item.Entry.AmigaMetadata));
        Assert.Equal("script"u8.ToArray(), archive["what?/s*"].Data);
    }

    [Fact]
    public async Task When_SourceStoresAmigaMetadata_Then_LhaKeepsIt()
    {
        // arrange
        var source = await LhaVolume.Create(new MemoryStream());
        await using (var stream = await source.OpenWrite("file"))
        {
            stream.WriteByte(1);
        }

        await source.SetAmigaMetadata("file", new AmigaMetadata(0x20, "pure"));
        var target = new MemoryStream();

        // act
        await new LhaVolumeCreator().Create(target, new VolumeCreatorValues(NoInput), source,
            await source.ListEntries().ToListAsync());

        // assert
        var entry = (await ReadAllAsync(await LhaVolume.Create(target)))["file"].Entry;
        Assert.Equal(new AmigaMetadata(0x20, "pure"), entry.AmigaMetadata);
    }

    /// <summary>
    /// Creates an archive in a lha archive with Amiga names, protection bits and comments, and returns its files and
    /// the files and Amiga metadata copying them to an Amiga volume gives.
    /// </summary>
    private async Task<(List<string> Names, Dictionary<string, (byte[]? Data, IEntry Entry)> Copied)>
        CreateFromAmigaVolumeAsync(string extension, UaeMetadataFormat format)
    {
        var lhaPath = Path.Combine(_rootPath, "source.lha");
        await using (var stream = new FileStream(lhaPath, FileMode.Create, FileAccess.ReadWrite))
        {
            var lhaVolume = await LhaVolume.Create(stream);
            await WriteAsync("a_b", "plain");
            await WriteAsync("a*b", "star");
            await lhaVolume.SetAmigaMetadata("a*b", new AmigaMetadata(0x40, "a note"));
            await lhaVolume.CreateContainer("what?");
            await lhaVolume.SetAmigaMetadata("what?", new AmigaMetadata(0, "a directory"));
            await lhaVolume.ChangeDirectory(["what?"]);
            await WriteAsync("pure", "nested");
            await lhaVolume.SetAmigaMetadata("pure", new AmigaMetadata(0x20, string.Empty));

            async Task WriteAsync(string name, string text)
            {
                await using var writer = new StreamWriter(await lhaVolume.OpenWrite(name));
                await writer.WriteAsync(text);
            }
        }

        using var context = new NavigationContext(_rootPath) { UaeMetadata = format };
        await OpenAsync(context, "source.lha");
        await context.ListEntriesAsync();
        await context.CreateVolumeAsync(GetCreator(extension), "new", NoInput, context.GetVolumeCreatorEntries(), null);
        await OpenAsync(context, "new" + extension);
        using var location = await context.OpenLocationAsync();
        var names = (await ReadAllAsync(location.Volume)).Keys.ToList();
        var target = await LhaVolume.Create(new MemoryStream());
        await location.Volume.CopyToAsync(await location.Volume.ListEntries().ToListAsync(), target,
            new CopyOptions(UaeMetadata: format), null);
        return (names, await ReadAllAsync(target));
    }

    [Theory]
    [InlineData(".zip", UaeMetadataFormat.UaeFsDb)]
    [InlineData(".zip", UaeMetadataFormat.UaeMetafile)]
    [InlineData(".sqxz", UaeMetadataFormat.UaeFsDb)]
    [InlineData(".sqxz", UaeMetadataFormat.UaeMetafile)]
    public async Task When_SourceStoresAmigaMetadata_Then_VolumeHasItAsUaeMetadata(string extension,
        UaeMetadataFormat format)
    {
        // act
        var (names, copied) = await CreateFromAmigaVolumeAsync(extension, format);

        // assert
        Assert.DoesNotContain(names, name => name.Contains('*') || name.Contains('?'));
        Assert.Equal(format == UaeMetadataFormat.UaeFsDb ? 2 : 3, names.Count(name =>
            name.EndsWith(format == UaeMetadataFormat.UaeFsDb ? "_UAEFSDB.___" : ".uaem")));
        Assert.Equal(["a*b", "a_b", "what?/", "what?/pure"], copied.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("star"u8.ToArray(), copied["a*b"].Data);
        Assert.Equal("nested"u8.ToArray(), copied["what?/pure"].Data);
        Assert.Equal(new AmigaMetadata(0x40, "a note"), copied["a*b"].Entry.AmigaMetadata);
        Assert.Equal(new AmigaMetadata(0, "a directory"), copied["what?/"].Entry.AmigaMetadata);
        Assert.Equal(new AmigaMetadata(0x20, string.Empty), copied["what?/pure"].Entry.AmigaMetadata);
    }

    [Fact]
    public async Task When_SourceStoresAmigaMetadataAndUaeMetadataIsOff_Then_ZipHasSafeUniqueNamesOnly()
    {
        // act
        var (names, copied) = await CreateFromAmigaVolumeAsync(".zip", UaeMetadataFormat.None);

        // assert
        Assert.Equal(4, names.Count);
        Assert.Contains("what_/pure", names);
        Assert.Equal("plain"u8.ToArray(), copied["a_b"].Data);
        var renamed = Assert.Single(names, name => name.StartsWith("a_b") && name != "a_b");
        Assert.Equal("star"u8.ToArray(), copied[renamed].Data);
    }

    [Fact]
    public async Task When_MarkedEntriesHaveUaeMetadata_Then_ZipHasOnlyTheirs()
    {
        // arrange: metafiles, written again in the format of the settings
        foreach (var name in new[] { "random.bin", "zero.txt" })
        {
            await File.WriteAllBytesAsync(Path.Combine(_rootPath, name + ".uaem"), UaeMetafileWriter.Build(
                new UaeMetafile { ProtectionBits = "-s--rwed", Date = Date, Comment = name }));
        }

        using var context = new NavigationContext(_rootPath) { UaeMetadata = UaeMetadataFormat.UaeFsDb };
        context.SetMark((await context.ListEntriesAsync()).Single(entry => entry.Name == "zero.txt"), true);

        // act
        await context.CreateVolumeAsync(GetCreator(".zip"), "marked", NoInput, context.GetVolumeCreatorEntries(), null);

        // assert
        var archive = await ReadArchiveAsync("marked.zip");
        Assert.Equal(["_UAEFSDB.___", "zero.txt"], archive.Keys.Order(StringComparer.Ordinal));
        var node = Assert.Single(UaeMetadataReader.ReadFsDbNodes(archive["_UAEFSDB.___"].Data!)!).Node;
        Assert.Equal(("zero.txt", new AmigaMetadata(0x40, "zero.txt")), (node.NormalName, node.Metadata));
    }

    [Fact]
    public async Task When_NameCantBeStoredInLha_Then_IOExceptionIsThrownAndFileIsDeleted()
    {
        // arrange
        await File.WriteAllTextAsync(Path.Combine(_rootPath, "dir", "日本.txt"), "j");
        using var context = new NavigationContext(_rootPath);
        await context.ListEntriesAsync();

        // act & assert
        var exception = await Assert.ThrowsAsync<IOException>(() => context.CreateVolumeAsync(GetCreator(".lha"),
            "names", NoInput, context.GetVolumeCreatorEntries(), null));
        Assert.Contains("日本.txt", exception.Message);
        Assert.False(File.Exists(Path.Combine(_rootPath, "names.lha")));
    }

    [Fact]
    public async Task When_ZipIsCreated_Then_DotNetReadsIt()
    {
        // arrange
        using var context = new NavigationContext(_rootPath);
        await context.ListEntriesAsync();

        // act
        await context.CreateVolumeAsync(GetCreator(".zip"), "all", NoInput, context.GetVolumeCreatorEntries(), null);

        // assert
        using var zipArchive = ZipFile.OpenRead(Path.Combine(_rootPath, "all.zip"));
        Assert.Equal(7, zipArchive.Entries.Count);
        Assert.Equal(300_000, zipArchive.GetEntry("random.bin")!.CompressedLength);
        Assert.InRange(zipArchive.GetEntry("dir/text.txt")!.CompressedLength, 1, 5_000);
    }

    private sealed class ActionProgress(Action<CopyProgress> report) : IProgress<CopyProgress>
    {
        public void Report(CopyProgress value) => report(value);
    }
}
