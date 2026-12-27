using System.Text;
using Hst.Commander.Abstractions;
using Hst.Commander.Core.Volumes;
using Hst.Commander.Plugins.LhaLzx;
using Hst.Commander.Plugins.Zip;

namespace Hst.Commander.Core.Tests;

/// <summary>Zip archives with entries added on an Amiga, with protection bits and comments in the zip fields.</summary>
public class GivenAmigaZipVolume : IDisposable
{
    // Info-ZIP sets r, w, e and d (0x0f) when allowed, 0x0400 for files and 0x0800 for directories, and the MS-DOS
    // read-only attribute (1) when writing isn't allowed
    private const uint ScriptAttributes = 0x044f0000;
    private const uint NotWritableAttributes = 0x040b0001;
    private const uint DirectoryAttributes = 0x080f0010;

    private readonly string _rootPath =
        Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"hst-commander-{Guid.NewGuid()}")).FullName;

    public void Dispose()
    {
        Directory.Delete(_rootPath, true);
        GC.SuppressFinalize(this);
    }

    private static byte[] CreateZip() => ZipTestData.CreateAmigaZip(
        ("a*b", ScriptAttributes, "Kør mig"),
        ("dir/", DirectoryAttributes, "A directory"),
        ("dir/blå", NotWritableAttributes, string.Empty),
        ("dos", null, "Not a filenote"));

    private static async Task<(ZipVolume Volume, MemoryStream Stream)> OpenAsync(byte[] zip, bool writable = true)
    {
        var stream = writable ? new MemoryStream() : new MemoryStream(zip, false);
        if (writable)
        {
            stream.Write(zip);
        }

        return ((ZipVolume)await new ZipFileVolumeProvider().CreateVolume(stream), stream);
    }

    private static async Task<IEntry> GetEntryAsync(IVolume volume, string name) =>
        (await volume.ListEntries().ToListAsync()).Single(entry => entry.Name == name);

    private static async Task<string> ReadAsync(IVolume volume, string name)
    {
        using var reader = new StreamReader(await volume.OpenRead(name));
        return await reader.ReadToEndAsync();
    }

    /// <summary>Asserts a volume storing Amiga metadata has the entries of <see cref="CreateZip" />.</summary>
    private static async Task AssertCopiedAsync(IVolume volume)
    {
        Assert.Equal(["a*b", "dir", "dos"], (await volume.ListEntries().ToListAsync()).Select(entry => entry.Name)
            .Order(StringComparer.Ordinal));
        Assert.Equal(new AmigaMetadata(0x40, "Kør mig"), (await GetEntryAsync(volume, "a*b")).AmigaMetadata);
        Assert.Equal("a*b", await ReadAsync(volume, "a*b"));
        Assert.Equal(new AmigaMetadata(0, "A directory"), (await GetEntryAsync(volume, "dir")).AmigaMetadata);
        Assert.True((await GetEntryAsync(volume, "dos")).AmigaMetadata is null or { IsDefault: true });
        await volume.ChangeDirectory(["dir"]);
        Assert.Equal(new AmigaMetadata(0x04, string.Empty), (await GetEntryAsync(volume, "blå")).AmigaMetadata);
        Assert.Equal("dir/blå", await ReadAsync(volume, "blå"));
        await volume.ChangeDirectory([Paths.Parent]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task When_ListEntries_Then_AmigaEntriesHaveNamesProtectionBitsAndComments(bool writable)
    {
        // act
        var (volume, _) = await OpenAsync(CreateZip(), writable);

        // assert
        await AssertCopiedAsync(volume);
        Assert.Null((await GetEntryAsync(volume, "dos")).AmigaMetadata);
        Assert.False(await volume.SupportsAmigaMetadata());
        Assert.Equal(writable, await volume.CanSetAmigaMetadata());
    }

    [Theory]
    [InlineData(0x040f0000u, 0x00)]
    [InlineData(0x04ff0000u, 0xf0)]
    [InlineData(0x04000001u, 0x0f)]
    [InlineData(0x040d0000u, 0x02)]
    // stored like on Amiga disks by other tools, so the read-only attribute doesn't match the write bit
    [InlineData(0x00000000u, 0x00)]
    [InlineData(0x00420000u, 0x42)]
    [InlineData(0x00040001u, 0x04)]
    public async Task When_AttributesAreStoredByAmigaTools_Then_ProtectionBitsAreAsOnDisk(uint attributes,
        int protectionBits)
    {
        // act
        var (volume, _) = await OpenAsync(ZipTestData.CreateAmigaZip(("file", attributes, string.Empty)));

        // assert
        Assert.Equal(new AmigaMetadata(protectionBits, string.Empty),
            (await GetEntryAsync(volume, "file")).AmigaMetadata);
    }

    [Fact]
    public async Task When_ArchiveIsMadeOnAnAmiga_Then_NamesAndProtectionBitsAreReadAndKept()
    {
        // arrange: made with Info-ZIP's zip 2.3 on an Amiga, without comments
        var (volume, _) = await OpenAsync(await File.ReadAllBytesAsync(ArchiveTestData.GetPath("special_chars.zip")));
        var local = new LocalVolume(_rootPath);
        var destination = await LhaVolume.Create(new MemoryStream());

        // act: through a local directory, which can't store all of the names on Windows
        await volume.CopyToAsync(await volume.ListEntries().ToListAsync(), local);
        await local.CopyToAsync(await local.ListEntries().ToListAsync(), destination);

        // assert
        foreach (var readVolume in new IVolume[] { volume, destination })
        {
            var entries = await readVolume.ListEntries().ToListAsync();
            Assert.Equal(["dir1*", "dir2", "file1*", "file2<", "file3", "file4.", "file5..", "file6.t", "file7..t"],
                entries.Select(entry => entry.Name).Order(StringComparer.Ordinal));
            Assert.All(entries, entry => Assert.Equal(
                new AmigaMetadata(entry.Name is "dir2" or "file1*" ? 0x40 : 0, string.Empty), entry.AmigaMetadata));
        }
    }

    [Theory]
    [InlineData(UaeMetadataFormat.UaeFsDb)]
    [InlineData(UaeMetadataFormat.None)]
    public async Task When_CopyingToAmigaVolume_Then_MetadataIsKept(UaeMetadataFormat format)
    {
        // arrange
        var (volume, _) = await OpenAsync(CreateZip());
        var destination = await LhaVolume.Create(new MemoryStream());

        // act
        await volume.CopyToAsync(await volume.ListEntries().ToListAsync(), destination,
            new CopyOptions(UaeMetadata: format));

        // assert
        await AssertCopiedAsync(destination);
    }

    [Theory]
    [InlineData(UaeMetadataFormat.UaeFsDb)]
    [InlineData(UaeMetadataFormat.UaeMetafile)]
    public async Task When_CopyingToLocalDirectory_Then_MetadataIsWrittenAsUaeMetadata(UaeMetadataFormat format)
    {
        // arrange
        var (volume, _) = await OpenAsync(CreateZip());
        var local = new LocalVolume(_rootPath);
        var options = new CopyOptions(UaeMetadata: format);

        // act
        await volume.CopyToAsync(await volume.ListEntries().ToListAsync(), local, options);

        // assert: safe names, and copied to an Amiga volume from there
        Assert.DoesNotContain(await local.ListEntries().ToListAsync(), entry => entry.Name.Contains('*'));
        var destination = await LhaVolume.Create(new MemoryStream());
        await local.CopyToAsync(await local.ListEntries().ToListAsync(), destination, options);
        await AssertCopiedAsync(destination);
    }

    [Fact]
    public async Task When_CopyingToLocalDirectoryWithoutUaeMetadata_Then_NamesAreSafe()
    {
        // arrange
        var (volume, _) = await OpenAsync(CreateZip());

        // act
        await volume.CopyToAsync(await volume.ListEntries().ToListAsync(), new LocalVolume(_rootPath),
            new CopyOptions(UaeMetadata: UaeMetadataFormat.None));

        // assert
        Assert.Equal(["a_b", "dir", "dos"], Directory.EnumerateFileSystemEntries(_rootPath)
            .Select(path => Path.GetFileName(path)).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(".zip")]
    [InlineData(".lha")]
    public async Task When_CreatingVolumeFromEntries_Then_MetadataIsKept(string extension)
    {
        // arrange
        await File.WriteAllBytesAsync(Path.Combine(_rootPath, "amiga.zip"), CreateZip());
        using var context = new NavigationContext(_rootPath);
        await context.OpenEntryAsync((await context.ListEntriesAsync()).Single(entry => entry.Name == "amiga.zip"));
        await context.ListEntriesAsync();
        var creator = VolumeProviders.Creators.OfType<IContentVolumeCreator>()
            .Single(creator => creator.FileExtension == extension);

        // act: created inside the archive, whose entries are the source
        await context.CreateVolumeAsync(creator, "new", new Dictionary<string, object?>(),
            context.GetVolumeCreatorEntries(), null);

        // assert
        await context.OpenEntryAsync((await context.ListEntriesAsync()).Single(entry =>
            entry.Name == "new" + extension));
        using var location = await context.OpenLocationAsync();
        var destination = await LhaVolume.Create(new MemoryStream());
        await location.Volume.CopyToAsync(await location.Volume.ListEntries().ToListAsync(), destination);
        await AssertCopiedAsync(destination);
    }

    [Fact]
    public async Task When_DraggingEntries_Then_UaeMetadataIsIncluded()
    {
        // arrange
        await File.WriteAllBytesAsync(Path.Combine(_rootPath, "amiga.zip"), CreateZip());
        using var context = new NavigationContext(_rootPath);
        await context.OpenEntryAsync((await context.ListEntriesAsync()).Single(entry => entry.Name == "amiga.zip"));
        var entries = (await context.ListEntriesAsync()).Where(entry => entry.Name != Paths.Parent).ToList();

        // act
        using var source = await VolumeDragSource.OpenAsync(context, entries);
        var files = await source.ListFilesAsync();

        // assert
        Assert.Contains(files, file => file.RelativePath == "_UAEFSDB.___");
        Assert.DoesNotContain(files, file => file.RelativePath.Contains('*'));
    }

    [Theory]
    [InlineData("Ændret")]
    [InlineData("日本")]
    [InlineData("")]
    public async Task When_SetAmigaMetadata_Then_ItIsStoredInTheZipFields(string comment)
    {
        // arrange
        var (volume, stream) = await OpenAsync(CreateZip());
        await volume.ChangeDirectory(["dir"]);
        var metadata = new AmigaMetadata(0x25, comment);

        // act
        await volume.SetAmigaMetadata("blå", metadata);
        await volume.ChangeDirectory([Paths.Root]);
        await volume.SetAmigaMetadata("dir", new AmigaMetadata(0x01, comment));

        // assert: names, contents and other entries are the same
        foreach (var readVolume in new[] { volume, (await OpenAsync(stream.ToArray(), false)).Volume })
        {
            Assert.Equal(new AmigaMetadata(0x01, comment), (await GetEntryAsync(readVolume, "dir")).AmigaMetadata);
            Assert.Equal(new AmigaMetadata(0x40, "Kør mig"),
                (await GetEntryAsync(readVolume, "a*b")).AmigaMetadata);
            await readVolume.ChangeDirectory(["dir"]);
            Assert.Equal(metadata, (await GetEntryAsync(readVolume, "blå")).AmigaMetadata);
            Assert.Equal("dir/blå", await ReadAsync(readVolume, "blå"));
        }
    }

    [Fact]
    public async Task When_SetAmigaMetadataOfOtherEntry_Then_NotSupportedExceptionIsThrown()
    {
        // arrange
        var (volume, _) = await OpenAsync(CreateZip());

        // act & assert
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            volume.SetAmigaMetadata("dos", new AmigaMetadata(0x40, string.Empty)));
    }

    [Theory]
    [InlineData("grøn")]
    [InlineData("日本")]
    public async Task When_Rename_Then_MetadataIsKept(string newName)
    {
        // arrange
        var (volume, stream) = await OpenAsync(CreateZip());

        // act
        await volume.Rename("a*b", newName);

        // assert: ISO 8859-1 like on an Amiga when possible
        var entry = await GetEntryAsync((await OpenAsync(stream.ToArray(), false)).Volume, newName);
        Assert.Equal(new AmigaMetadata(0x40, "Kør mig"), entry.AmigaMetadata);
        Assert.Equal(newName == "grøn", stream.ToArray().AsSpan().IndexOf(Encoding.Latin1.GetBytes("grøn")) >= 0);
    }
}
