using System.Reflection;
using System.Runtime.Loader;
using Hst.Commander.Abstractions;
using Hst.Commander.Plugins.Smb;
using Hst.Commander.Plugins.Zip;

namespace Hst.Commander.Core.Tests;

public class GivenPluginLoader
{
    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hst-commander-{Guid.NewGuid()}");
        Directory.CreateDirectory(path);
        return path;
    }


    /// <summary>Deletes a plugin directory, if possible: loaded plugin assemblies stay locked on Windows.</summary>
    private static void DeleteDirectory(string path)
    {
        try
        {
            Directory.Delete(path, true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
    /// <summary>Copies the zip plugin assembly to a plugin directory, as the plugin to load.</summary>
    private static string CopyZipPlugin(string directory, string fileName)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, fileName);
        File.Copy(typeof(ZipPlugin).Assembly.Location, path);
        return path;
    }

    [Fact]
    public async Task When_PluginIsInDirectoryOfItsOwn_Then_PluginIsLoadedWithSharedAbstractions()
    {
        // arrange
        var pluginsPath = CreateTempDirectory();
        CopyZipPlugin(Path.Combine(pluginsPath, "Zip"), "Zip.dll");
        try
        {
            // act
            var result = PluginLoader.Load([pluginsPath], []);

            // assert - loaded in a load context of its own, but implementing the same interfaces
            Assert.Empty(result.Errors);
            var plugin = Assert.Single(result.Plugins);
            Assert.Equal(typeof(ZipPlugin).FullName, plugin.GetType().FullName);
            Assert.NotSame(typeof(ZipPlugin), plugin.GetType());
            var fileVolumeProvider = Assert.Single(plugin.FileVolumeProviders);
            var volume = await fileVolumeProvider.CreateVolume(
                new MemoryStream(ZipTestData.CreateZipWithDirectoriesAndFiles()));
            Assert.Equal(3, (await volume.ListEntries().ToListAsync()).Count);
        }
        finally
        {
            DeleteDirectory(pluginsPath);
        }
    }

    [Fact]
    public void When_PluginIsSingleAssemblyInPluginDirectory_Then_PluginIsLoaded()
    {
        // arrange
        var pluginsPath = CreateTempDirectory();
        CopyZipPlugin(pluginsPath, "Zip.dll");
        try
        {
            // act
            var result = PluginLoader.Load([pluginsPath], []);

            // assert
            Assert.Empty(result.Errors);
            Assert.Single(result.Plugins);
        }
        finally
        {
            DeleteDirectory(pluginsPath);
        }
    }

    [Fact]
    public void When_PluginIsAlreadyLoadedOrDirectoryListedTwice_Then_PluginIsLoadedOnce()
    {
        // arrange
        var pluginsPath = CreateTempDirectory();
        CopyZipPlugin(Path.Combine(pluginsPath, "Zip"), "Zip.dll");
        CopyZipPlugin(pluginsPath, "Zip.dll");
        try
        {
            // act
            var builtInResult = PluginLoader.Load([pluginsPath], Plugins.BuiltIn);
            var result = PluginLoader.Load([pluginsPath, pluginsPath + Path.DirectorySeparatorChar], []);

            // assert - a copy of a built-in plugin isn't loaded again
            Assert.Empty(builtInResult.Plugins);
            Assert.Empty(builtInResult.Errors);
            Assert.Single(result.Plugins);
        }
        finally
        {
            DeleteDirectory(pluginsPath);
        }
    }

    [Fact]
    public void When_PluginAssemblyIsInvalid_Then_ErrorIsReportedAndOtherPluginsAreLoaded()
    {
        // arrange - an invalid plugin in a directory of its own and a native library (not a plugin) next to plugins
        var pluginsPath = CreateTempDirectory();
        Directory.CreateDirectory(Path.Combine(pluginsPath, "Broken"));
        File.WriteAllText(Path.Combine(pluginsPath, "Broken", "Broken.dll"), "not an assembly");
        File.WriteAllText(Path.Combine(pluginsPath, "native.dll"), "not an assembly");
        CopyZipPlugin(Path.Combine(pluginsPath, "Zip"), "Zip.dll");
        try
        {
            // act
            var result = PluginLoader.Load([pluginsPath], []);

            // assert
            Assert.Single(result.Plugins);
            var error = Assert.Single(result.Errors);
            Assert.Contains("Broken.dll", error);
        }
        finally
        {
            DeleteDirectory(pluginsPath);
        }
    }

    [Fact]
    public void When_GettingApiVersion_Then_ItIsTheAbstractionsVersionIndependentOfTheAppVersion()
    {
        // the app version's last part is the commit count; the plugin API version is set in the Abstractions project
        var abstractionsVersion = typeof(IPlugin).Assembly.GetName().Version!;
        Assert.Equal(new Version(abstractionsVersion.Major, abstractionsVersion.Minor, 0, 0), abstractionsVersion);
        Assert.Equal(new Version(abstractionsVersion.Major, abstractionsVersion.Minor), PluginLoader.ApiVersion);
        Assert.True(PluginLoader.ApiVersion.Major >= 1);

        // plugins record it in their reference to Abstractions
        var reference = typeof(ZipPlugin).Assembly.GetReferencedAssemblies()
            .Single(name => name.Name == typeof(IPlugin).Assembly.GetName().Name);
        Assert.Equal(abstractionsVersion, reference.Version);
    }

    [Theory]
    [InlineData("1.0", "1.0", true)]
    [InlineData("1.0", "1.3", true)]
    [InlineData("1.3", "1.3", true)]
    [InlineData("1.3", "1.0", false)]
    [InlineData("0.9", "1.0", false)]
    [InlineData("1.0", "2.0", false)]
    [InlineData("2.0", "1.0", false)]
    public void When_CheckingPluginApiVersion_Then_SameMajorAndNoNewerMinorIsCompatible(string pluginApiVersion,
        string apiVersion, bool expected) =>
        Assert.Equal(expected, PluginLoader.IsCompatible(Version.Parse(pluginApiVersion), Version.Parse(apiVersion)));

    [Theory]
    [InlineData(2, 0, "was built for plugin API 1.10, this version of Hst Commander has plugin API 2.0")]
    [InlineData(0, 9, "needs plugin API 1.10, this version of Hst Commander has plugin API 0.9")]
    public void When_PluginIsBuiltForIncompatibleApiVersion_Then_ItIsNotLoadedAndErrorIsReported(int major, int minor,
        string expectedMessage)
    {
        // arrange - the zip plugin is built for plugin API 1.7
        var pluginsPath = CreateTempDirectory();
        CopyZipPlugin(Path.Combine(pluginsPath, "Zip"), "Zip.dll");
        try
        {
            // act
            var result = PluginLoader.Load([pluginsPath], [], null, new Version(major, minor));

            // assert
            Assert.Empty(result.Plugins);
            var error = Assert.Single(result.Errors);
            Assert.Contains("Zip.dll' wasn't loaded", error);
            Assert.Contains(expectedMessage, error);
        }
        finally
        {
            DeleteDirectory(pluginsPath);
        }
    }

    [Fact]
    public void When_PluginIsBuiltForOlderMinorApiVersion_Then_PluginIsLoaded()
    {
        // arrange
        var pluginsPath = CreateTempDirectory();
        CopyZipPlugin(Path.Combine(pluginsPath, "Zip"), "Zip.dll");
        try
        {
            // act
            var apiVersion = new Version(PluginLoader.ApiVersion.Major, PluginLoader.ApiVersion.Minor + 1);
            var result = PluginLoader.Load([pluginsPath], [], null, apiVersion);

            // assert
            Assert.Empty(result.Errors);
            Assert.Single(result.Plugins);
        }
        finally
        {
            DeleteDirectory(pluginsPath);
        }
    }

    [Fact]
    public void When_PluginDirectoryIsMissing_Then_NoPluginsAreLoaded()
    {
        var result = PluginLoader.Load([Path.Combine(Path.GetTempPath(), $"hst-commander-{Guid.NewGuid()}")], []);

        Assert.Empty(result.Plugins);
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void When_PluginDirectories_Then_UserAndExecutableDirectoriesAreScanned()
    {
        Assert.Equal(
        [
            Path.Combine(SettingsPaths.Directory, "plugins"),
            Path.Combine(AppContext.BaseDirectory, "plugins")
        ], PluginLoader.Directories);
        Assert.IsAssignableFrom<IPlugin>(Plugins.BuiltIn[0]);
    }
    [Fact]
    public void When_SmbPluginIsInstalledWithSmbLibrary_Then_ItIsLoadedWithItsNotices()
    {
        // arrange - installed like the release: the plugin and SMBLibrary.dll in a directory of their own
        var pluginsPath = CreateTempDirectory();
        var pluginPath = Path.Combine(pluginsPath, "Hst.Commander.Plugins.Smb");
        Directory.CreateDirectory(pluginPath);
        File.Copy(typeof(SmbPlugin).Assembly.Location, Path.Combine(pluginPath, "Hst.Commander.Plugins.Smb.dll"));
        File.Copy(typeof(SMBLibrary.NTStatus).Assembly.Location, Path.Combine(pluginPath, "SMBLibrary.dll"));
        try
        {
            // act
            var result = PluginLoader.Load([pluginsPath], []);

            // assert - SMBLibrary is resolved from the plugin's directory in its load context
            Assert.Empty(result.Errors);
            var plugin = Assert.Single(result.Plugins);
            Assert.NotSame(typeof(SmbPlugin), plugin.GetType());
            var volumeProvider = Assert.IsAssignableFrom<ILocationVolumeProvider>(Assert.Single(plugin.VolumeProviders));
            Assert.Equal("SMB", volumeProvider.Name);
            // the notices name the version of SMBLibrary included, updated with the package
            var smbLibraryVersion = typeof(SMBLibrary.NTStatus).Assembly.GetName().Version!.ToString();
            Assert.Contains($"SMBLibrary {smbLibraryVersion}", plugin.ThirdPartyNotices);
            Assert.Contains($"SMBLibrary-source-{smbLibraryVersion}.zip", plugin.ThirdPartyNotices);
            Assert.Contains("GNU LESSER GENERAL PUBLIC LICENSE", plugin.ThirdPartyNotices);
            Assert.Contains("GNU GENERAL PUBLIC LICENSE", plugin.ThirdPartyNotices);
            var loadContext = AssemblyLoadContext.GetLoadContext(plugin.GetType().Assembly)!;
            var smbLibrary = loadContext.LoadFromAssemblyName(new AssemblyName("SMBLibrary"));
            // compared from the temp directory's unique name on, as the temp path can be a symlink
            // (/var is /private/var on macOS)
            Assert.EndsWith(
                Path.Combine(Path.GetFileName(pluginsPath), "Hst.Commander.Plugins.Smb", "SMBLibrary.dll"),
                smbLibrary.Location);
        }
        finally
        {
            DeleteDirectory(pluginsPath);
        }
    }

    [Fact]
    public void When_ListingBuiltInPlugins_Then_SmbPluginIsNotIncluded() =>
        Assert.DoesNotContain(Plugins.BuiltIn, plugin => plugin.Name == "Smb");
}
