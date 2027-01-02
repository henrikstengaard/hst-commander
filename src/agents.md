# Hst Commander - Agent Specification

## Project Overview

Hst Commander is a dual-pane file manager for .NET 10, inspired by Norton Commander and Midnight Commander. The distinguishing feature is a **pluggable volume abstraction** that lets any container — a local directory, an ISO 9660 image, a disk image, or a future plugin type — be browsed transparently in the same dual-pane UI.

There are two front-ends with the same functionality: a terminal UI (TUI) built with Terminal.Gui v2 and a desktop GUI built with Avalonia 12. Both share `NavigationContext` from Core. The earlier ASP.NET Core + React web prototype has been removed and is no longer relevant.

**Front-end parity:** user-facing features are implemented in both front-ends. Put navigation and volume logic in `Hst.Commander.Core` (e.g. `NavigationContext`) so the TUI and GUI only contain presentation and key handling. Exceptions where a terminal can't do what the GUI does: the TUI has no entry icons, navigation modes, drag and drop or start maximized setting (a terminal's window isn't the TUI's), doesn't view images (they are viewed as binary files) and only exchanges clipboard files with other applications on Windows.

---

## Feature Docs

The behavior of each feature is described in `docs/` at the repository root. Read the doc for the area you're changing before changing it, and update it afterwards:

| Doc | Covers |
|---|---|
| [`docs/plugin-api.md`](../docs/plugin-api.md) | The Abstractions interfaces in detail, plugin loading and load contexts, `IPluginHost` |
| [`docs/volumes.md`](../docs/volumes.md) | Volume implementations, images, writable images, going to the root, changing location, bookmarks and their credential stores, volume provider keys, Enter on files |
| [`docs/file-operations.md`](../docs/file-operations.md) | Copying, UAE metadata, moving and renaming, background operations, the clipboard, deleting, making directories, creating volumes, sorting the panes, selecting groups, searching, properties |
| [`docs/viewer.md`](../docs/viewer.md) | F3 viewer: text/hex/image views, search, selection and copying |
| [`docs/editor.md`](../docs/editor.md) | F4 editing: built-in editor, search and replace, external editors, editor settings |
| [`docs/command-line.md`](../docs/command-line.md) | The command line above the bottom area: Ctrl+T, inserting entries with Ctrl+Enter, running commands with the shell |
| [`docs/command-palette.md`](../docs/command-palette.md) | The Ctrl+Z command palette listing the menu commands |
| [`docs/icons-and-navigation-modes.md`](../docs/icons-and-navigation-modes.md) | Icon providers, GUI entry icons, navigation modes (list, thumbnails, Workbench, def icons) |
| [`docs/tui.md`](../docs/tui.md) | TUI files, key handling, dialogs, themes, terminal programs, supported terminals (PuTTY) |
| [`docs/gui.md`](../docs/gui.md) | GUI files, key handling, dialogs, themes, icons |
| [`docs/themes.md`](../docs/themes.md) | Built-in, JSON (opencode format) and plugin themes, the bottom area's buttons, parent buttons, the button editor, Directory Opus 4 |
| [`docs/application.md`](../docs/application.md) | Versioning, release workflows, install scripts, local publishing, settings files and their versions, About, licenses and third-party notices, error log and crash reports, quitting |
| [`docs/testing.md`](../docs/testing.md) | Test helpers, the manual smoke test before a release |
| [`docs/status.md`](../docs/status.md) | What works and what isn't implemented |

The code is the source of truth for constants, key lists and colors; the docs describe behavior and the reasons for it.

---

## Repository Layout

```
.github/workflows/              build-and-test.yml (every push, Windows/macOS/Linux), build-and-release.yml (manual, packages, signs and drafts a release or prerelease)
.github/scripts/                macOS code signing and notarization scripts used by build-and-release.yml
docs/                           Feature docs (see above)
src/
  Hst.Commander.sln             Solution file (14 projects)
  Directory.Build.props         Shared product name, version, authors and copyright
  Directory.Build.targets       Replaces the last version part with the git commit count
  packaging/                    Release packaging scripts (Linux AppImage/.deb/.tar.gz, macOS .dmg, Windows Inno Setup for the apps and the SMB plugin)
  install/                      One-line install scripts for the TUI and SMB plugin from a release (install.ps1, install.sh), attached to releases
  publish/                      Local publish scripts for testing, PowerShell and bash per platform (output in publish/ at the root, ignored)
  icon/                         App icon sources, rendered sizes and make scripts
  Hst.Commander.Abstractions/   Plugin API: IVolume, IEntry, IVolumeProvider, IFileVolumeProvider, IPlugin, IPluginHost, IWriteCache, ITheme, PaneSelectionMode, ..., Paths, the ArchiveVolume<T> base class and VolumeOpening (entries read while opening) (no external deps)
  Hst.Commander.Plugins.Zip/    Zip archives, writable zip archives and the zip F9 creator (default plugin)
  Hst.Commander.Plugins.LhaLzx/ Lha and lzx archives, writable lha archives and the lha F9 creator (default plugin)
  Hst.Commander.Plugins.Archives/ Rar, 7z and tar archives and gzip, xz, bzip2, zstd and compress (.Z) files, including compressed tar (default plugin)
  Hst.Commander.Plugins.Disk/   MBR/GPT disk images (raw, VHD, VHDX, VDI, DMG) with FAT/exFAT/NTFS and read-only ext/XFS/Btrfs/HFS+/SquashFS/UDF partitions, hybrid MBR/RDB disks, unpartitioned file systems and the exFAT and SquashFS F9 creators (default plugin)
  Hst.Commander.Plugins.Amiga/  Writable adf, RDB and partition images, .info icons, Workbench navigation mode, Amiga images, comment and tooltypes properties tabs, protection bits and attributes / protection bits pane columns (default plugin)
  Hst.Commander.Plugins.PhysicalDisk/ Internal and external physical disks on Windows, Linux and macOS (default plugin)
  Hst.Commander.Plugins.Ftp/    FTP, FTPS and SFTP servers (default plugin)
  Hst.Commander.Plugins.DirectoryOpus/ Directory Opus 4 theme with a customizable button bank and the Directory Opus 4 selection mode (default plugin)
  Hst.Commander.Plugins.Smb/    Windows file shares and other SMB 2/3 servers (external plugin, released separately: SMBLibrary is LGPL)
  Hst.Commander.Core/           Volume implementations, NavigationContext, copy/move/delete, UAE metadata, viewer, plugin loading
  Hst.Commander.Tui/            Terminal.Gui TUI application
  Hst.Commander.Gui/            Avalonia 12 desktop GUI application
  Hst.Commander.Core.Tests/     xUnit unit tests
```

---

## Architecture

### Layer Diagram

```
[IVolumeProvider / IFileVolumeProvider / IPlugin / IVolume / IEntry / Paths / ArchiveVolume<T>]  <- Hst.Commander.Abstractions
        |                                    \
        |                          [ZipPlugin, ZipFileVolumeProvider, ZipVolume,
        |                           ZipVolumeCreator]  <- Hst.Commander.Plugins.Zip
        |                          [LhaLzxPlugin, Lha/LzxFileVolumeProvider,
        |                           LhaVolume, LzxVolume,
        |                           LhaVolumeCreator]  <- Hst.Commander.Plugins.LhaLzx
        |                          [ArchivesPlugin, Rar/SevenZip/TarFileVolumeProvider,
        |                           Gzip/Xz/Bzip2/Zstd/CompressFileVolumeProvider,
        |                           SharpCompressVolume]  <- Hst.Commander.Plugins.Archives
        |                          [DiskPlugin, DiskFileVolumeProvider, VirtualDisks,
        |                           FileSystemFileVolumeProvider, ExFatVolumeCreator,
        |                           SquashFsVolumeCreator, SquashFsWriter,
        |                           ExFatFormatter,
        |                           PartitionTableVolume, HybridDiskVolume,
        |                           DiscFileSystemVolume]  <- Hst.Commander.Plugins.Disk
        |                          [AmigaPlugin, Adf/RdbFileVolumeProvider,
        |                           AmigaPartitionFileVolumeProvider,
        |                           AmigaFileSystemVolume, RdbVolume]  <- Hst.Commander.Plugins.Amiga
        |                          [PhysicalDiskPlugin, PhysicalDiskVolumeProvider,
        |                           PhysicalDiskVolume, DiskStream,
        |                           CachedDiskStream]  <- Hst.Commander.Plugins.PhysicalDisk
        |                          [FtpPlugin, FtpVolumeProvider,
        |                           FtpServerVolumeProvider, RemoteVolume,
        |                           Ftp/SftpRemoteClient]  <- Hst.Commander.Plugins.Ftp
        |                          [DirectoryOpusPlugin,
        |                           DirectoryOpus4Theme, Directory Opus 4 selection mode]  <- Hst.Commander.Plugins.DirectoryOpus
        |                          [SmbPlugin, SmbVolumeProvider,
        |                           SmbServerVolumeProvider, SmbVolume,
        |                           SmbFileStream]  <- Hst.Commander.Plugins.Smb (external)
        |                                    /    (default plugins, Plugins.All)
[Volume Implementations]  <- Hst.Commander.Core
  LocalVolumeProvider (VolumeProviders.All),
  Iso9660FileVolumeProvider (VolumeProviders.Files),
  LocalVolume, Iso9660Volume, NestedVolume,
  EntryVolumeProvider, NullVolume
        |
[NavigationContext]  <- Hst.Commander.Core
  Wraps NestedVolume, owns pane-level state
        |
[MainWindow (TUI)]  <- Hst.Commander.Tui
  Two TableView panes, key bindings, Terminal.Gui
[MainWindow (GUI)]  <- Hst.Commander.Gui
  Two PaneView (ListBox) panes, key bindings, Avalonia
```

### Key Interfaces

All are in `Hst.Commander.Abstractions`; see [`docs/plugin-api.md`](../docs/plugin-api.md) for the full contracts.

| Interface | Purpose |
|---|---|
| `IVolume` | A browsable container with a current directory: list, change directory, open/read/write, create container, delete, rename, set dates, Amiga metadata and attributes, host paths for starting files with the host OS. Write members throw `NotSupportedException` when read-only |
| `IEntry` | An entry: `Name`, `Type` (container/item), `Size`, `ModifiedDate`, plus optional `DisplayName`, `Details`, `IsVolume`, `AmigaMetadata`, `Attributes` |
| `IVolumeProvider` | What a pane can show (F1/F2); `CreateVolume` returns a new, independent volume on each call; optional `PathRoot` shows paths like `\\server\share\dir`; `ReadListedFiles` false skips reading listed files in the background for volume detection and icons (e.g. FTP) |
| `IConnectionVolumeProvider` | A location volume provider asking for the protocol, host, port, path, user name, private key file (for protocols supporting it) and password in one connection dialog (e.g. FTP/SFTP), formatting them as a location with `FormatLocation` |
| `ILocationVolumeProvider` | A volume provider asking for a location when chosen (e.g. an SMB path); `Connect` returns a `VolumeConnection` or throws `CredentialsRequiredException` to ask for a user name and password |
| `IFileVolumeProvider` | Opens files as volumes (images), detected by magic signature with `IsMatch`; `CreateVolume(name, stream)` also gets the file's name; `CanWrite` for writable images |
| `IVolumeCreator` | Creates a new volume file (F9) from input fields |
| `IContentVolumeCreator` | An `IVolumeCreator` filling the volume with the marked or all entries, with progress (zip, lha, SquashFS); `VolumeCreatorSource` reads the entries |
| `IIconProvider` | Reads icons from icon files next to entries (e.g. `.info`) |
| `INavigationMode` | Lays out a directory as icons at positions in the GUI (e.g. Workbench) |
| `IImageProvider` | Reads the images of a file for the viewer (F3) |
| `IEntryColumn` | A column the user can add to the panes in the settings (e.g. the Amiga protection bits), with its text and comparison for each entry, a header that can change with the location and an `IEntryColumnContext` giving Amiga/UAE metadata and the regular attributes |
| `IPropertiesTabProvider` | Adds tabs to the properties dialog of an entry with a text that can be added, edited and deleted (`PropertiesTab`, e.g. the Amiga comment and tooltypes), saved when the user clicks Save |
| `ITheme` | A theme: colors (`ThemeColors`), the buttons of the bottom area (`ButtonPanel` of columns of `PanelButton`s running `CommanderActions`) optional parent buttons beside the panes and an optional GUI font |
| `ICustomizableButtonPanel` | A theme whose buttons the user changes in a settings tab with the button editor; the plugin saves the layout |
| `IPlugin` | Returns a plugin's providers, creators, modes, themes, properties tab providers, pane columns and selection modes (`PaneSelectionMode`, e.g. Directory Opus 4's click marking) and its `ThirdPartyNotices` (shown in About > Licenses); `Initialize(IPluginHost)` |
| `IPluginHost` | Lets plugins work together without sharing types (e.g. the Disk plugin opens a PiStorm partition with the Amiga plugin) |
| `IWriteCache` | A writable image stream caching writes (e.g. physical disks), committed by Hst Commander when the file system is consistent (`Flush` doesn't write it) |

### Core Rules

These apply across features and aren't obvious from a single file:

- **Plugins reference only `Hst.Commander.Abstractions`.** Each loads in its own `AssemblyLoadContext` sharing Abstractions with the host, so plugins can't use each other's types and work together through `IPluginHost`. Abstractions' `AssemblyVersion` is the plugin API version, checked when loading plugins: increase the minor version for additions old plugins keep working with (e.g. interface members with default implementations) and the major version for any other change to Abstractions; records of the plugin API take optional values as init properties, so new ones can be added in a minor version (see [Plugin API versions](../docs/plugin-api.md#plugin-api-versions)). Built-in plugins are listed in `Plugins.BuiltIn`, and the order matters (Disk before Amiga, so hybrid disks open as hybrid disks).
- **Each `NavigationContext` owns a `NestedVolume`.** Opening an image pushes a volume (wrapped in `EntryVolumeProvider`); going up from its root pops and disposes it.
- **Background work never uses the pane's volume.** Copy, move, delete, viewing, editing, counting contents and reading icons inside volume entries open an independent volume with `NavigationContext.OpenLocationAsync`, because volumes aren't thread safe.
- **Writable images are shared.** A file of the root volume with an id (`IVolume.GetWritableImageId`, e.g. a local file, a file on an SMB share or a physical disk) opened by a provider with `CanWrite` is opened once (`SharedImages`) and shared by both panes and file operations through `SharedImageVolume` views serialized by a semaphore; two volumes writing one file would damage its file system. The lock is only held on the thread pool, never by work waiting for a UI thread. A stream caching writes (`IWriteCache`, e.g. `CachedDiskStream` of physical disks) is committed (`IWriteCache.Commit`, not `Flush`) only between operations, when the file system is consistent. Images inside other images are read-only.
- **Every third-party component the apps include has a notice.** `THIRD-PARTY-NOTICES.txt` lists each package with its license text, made by `src/notices/make-notices.py` (add a section there for a new component, and rerun it after changing packages); `GivenLicenses` fails for a new package that isn't listed; components included as files (the opencode themes) are in its `SOURCE_SECTIONS`. LGPL/GPL libraries go in external plugins (e.g. SMB) with their notices in `IPlugin.ThirdPartyNotices`, never in the apps. See [Licenses](../docs/application.md#licenses).
- **File operations only use `IVolume`.** `VolumeCopy`, `VolumeMove` and `VolumeDelete` work between any two volumes, so a new volume type gets copy, move and delete for free.
- **Amiga metadata handling depends on `SupportsAmigaMetadata` of both sides** (copied as is, written as UAE metadata, read from UAE metadata, or both); see [`docs/file-operations.md`](../docs/file-operations.md#uae-metadata).
- **Marked vs. selected:** in code, "marked" means entries picked with Insert/Space and "selected" means the row under the cursor.

### Path Conventions

- `Paths.Root` = `"/"`
- `Paths.Parent` = `".."`
- `CurrentPathComponents` returns path segments as an `IReadOnlyList<string>`, not a joined string.
- The empty array represents the root of a volume.

---

## Not Implemented

- Other file-management operations (e.g. creating a new file with Shift+F4); changing the viewer's encoding and going to an offset; changing the editor's encoding and line breaks.
- SMB 1, SMB ports other than 445 and browsing the network for servers (SMB credentials are only saved with bookmarks).
- Implicit FTPS, SFTP keys of an SSH agent, confirming new server keys and writable images on FTP/SFTP servers.
- Writing to images other than Amiga adf, RDB and partition images, FAT, exFAT and NTFS images (also in VHD, VHDX and VDI images) and zip and lha archives; ISO images, lzx, rar, 7z and tar archives and gzip, xz, bzip2, zstd and compress (.Z) files are read-only, as are Amiga images inside other images.
- Changing RDB, MBR and GPT partitions, other Amiga file systems (e.g. SFS\2), writing ext2/3/4, XFS, Btrfs, HFS+, SquashFS and UDF, APFS, Apple partition maps, differencing VHDX/VDI and vmdk images.
- Unloading or reloading plugins while running, and a list of loaded plugins in the UI.

---

## Coding Conventions

### Language and Style
- C# / .NET 10 (`net10.0`). Enable nullable reference types (`<Nullable>enable</Nullable>`).
- Use primary constructor syntax where appropriate: `public class Foo(IVolume volume)`.
- Use `record` types for simple data carriers (e.g., `Entry`, `Location`).
- `async`/`await` and `IAsyncEnumerable<T>` for I/O. Use `System.Linq.Async` (`ToListAsync()`, etc.).
- Prefer expression bodies for trivial members.

### Naming
- Classes: `PascalCase`. Interfaces: `I` prefix (`IVolume`, `IEntry`).
- Test classes: `Given<Context>` (e.g., `GivenLocalVolume`, `GivenNestedVolumeWithTestVolume`).
- Test methods: `When_<action>_Then_<expectation>` (e.g., `When_ListEntries_Then_EntriesAreReturned`).

### Namespaces
- Abstractions: `Hst.Commander.Abstractions` (interfaces, `Paths`, `ArchiveVolume<T>`)
- Zip plugin: `Hst.Commander.Plugins.Zip`
- Lha and lzx plugin: `Hst.Commander.Plugins.LhaLzx`
- Rar, 7z, tar, gzip, xz, bzip2, zstd and compress plugin: `Hst.Commander.Plugins.Archives`
- Disk plugin: `Hst.Commander.Plugins.Disk`
- Amiga plugin: `Hst.Commander.Plugins.Amiga`
- Physical disk plugin: `Hst.Commander.Plugins.PhysicalDisk`
- FTP plugin: `Hst.Commander.Plugins.Ftp`
- Directory Opus plugin: `Hst.Commander.Plugins.DirectoryOpus`
- SMB plugin: `Hst.Commander.Plugins.Smb`
- Core: `Hst.Commander.Core` (`AppInfo`, `CrashHandler`, `CrashMarker`, `ErrorLog`, `ErrorReport`, `EditorDocument`, `EditorKind`, `EditorSearch`, `EditorSession`, `EmbeddedIconReader`, `EnterFileAction`, `ExternalEditFile`, `ExternalEditor`, `Elevation`, `DroppedEntries`, `EntryProperties`, `EntryColumns`, `EntryColumnContext`, `ColumnListEditor`, `FileSystemDetails`, `IconImage`, `ListingProgress`, `NavigationContext`, `NameFilter`, `EntrySort`, `PluginHost`, `PluginLoader`, `Plugins`, `IProgressIndicator`, `ITaskbarProgress`, `TaskbarProgressReporter`, `TaskbarProgressState`, `TerminalProgress`, `SelectGroupOptions`, `MarkDrag`, `PaneSelectionModes`, `SearchOptions`, `SearchResult`, `SearchResultSort`, `SearchProgress`, `QuickSearch`, `ContentMatcher`, `FileOperation`, `FileOperationQueue`, `FileStarter`, `ImagePixels`, `SettingsPaths`, `SizeFormatter`, `StandardImageProvider`, `StartupOptions`, `PaneStartup`, `PaneLocations`, `PathText`, `UaeMetadataFormat`, `ViewerDocument`, `ViewerSession`, `WindowsIconImageProvider`, `VolumeConnector`, `VolumeDragSource`, `CredentialsRequest`, `ConnectionRequest`, `LocationConnection`, `Bookmark`, `BookmarkChanges`, `BookmarkStore`, `BookmarkOpener`, `VolumeChoice`, `ICredentialStore`, `CredentialStores`, `Licenses`, `LicenseNotice`, `VolumeCreation`, `VolumeCreationProgress`, `VolumeCreatorInput`, `VolumeCreatorSizeInput`, `SizeUnit`, `SparseFile`, `Themes`, `ThemeChoice`, `JsonTheme`, `ThemeColor`, `FunctionKeyBar`, `ButtonPanelEditor`, `FontDownloader`, `EntryClipboard`, `PasteSource`, `WindowsFileClipboard`, `WindowsVirtualFileDrag`, `CommandLine`, `CommandPalette`, `PaletteCommand`, `PaletteRow`, `ShellCommand`, `ShellHere`, `ShellHereKind`), `Hst.Commander.Core.Volumes` (volumes, copying, UAE metadata)
- Tui: `Hst.Commander.Tui`
- Gui: `Hst.Commander.Gui`, `Hst.Commander.Gui.Icons` (entry icons)
- Tests: `Hst.Commander.Core.Tests`

### Error Handling
- Throw `ArgumentNullException.ThrowIfNull(arg)` for null guard checks.
- Surface errors to the TUI via `ErrorBox.Show(exception)` (or `ErrorBox.Show(message, exception)`), which logs them and shows `TuiMessageBox.ErrorQuery`, or `ErrorBox.ShowNotice(message)` for messages that aren't failures, e.g. invalid input or an action the location doesn't support (not logged); don't call `TuiMessageBox.ErrorQuery` directly.
- Surface errors to the GUI via `PaneView.NavigationFailed`, which `MainWindow` shows with `ErrorDialog`; pass the exception to `ErrorDialog` so it's logged with its stack trace, or use `ErrorDialog.Notice(message)` for messages that aren't failures (not logged).
- Unhandled exceptions are logged and shown with `UnexpectedErrorDialog` (with a GitHub issue report), and a crash is offered to be reported on the next start; see [Errors and crash reports](../docs/application.md#errors-and-crash-reports).

---

## How to Add a New Volume Type

1. **Create the class** in `Hst.Commander.Core/Volumes/` or a plugin project, implementing `IVolume` (and `IDisposable` when it holds resources).
2. **Implement all members**: `Name`, `CurrentPathComponents`, `ListEntries`, `ChangeDirectory`, `OpenRead`, `OpenWrite`, `CreateContainer`, `Delete`, `Rename`, `SetModifiedDate` (throw `NotSupportedException` from the write members when the volume is read-only). Copying and moving to and from the volume then works through `VolumeCopy.CopyToAsync` and `VolumeMove.MoveToAsync`.
3. **Handle `Paths.Root` and `Paths.Parent`** in `ChangeDirectory` — both are case-insensitive string comparisons.
4. **Add unit tests** in `Hst.Commander.Core.Tests/` using the `Given<YourVolume>` naming pattern.
5. **To make it selectable with F1/F2**, implement `IVolumeProvider` (see `LocalVolumeProvider`) and add it to `VolumeProviders.All`. To ask for a location (e.g. a server path) and credentials when chosen, implement `ILocationVolumeProvider` instead (see `SmbVolumeProvider` and [`docs/plugin-api.md`](../docs/plugin-api.md#ilocationvolumeprovider)).
6. **Or open files as the volume** (images): implement `IFileVolumeProvider` with `IsMatch` checking the file's magic signature (see `Iso9660FileVolumeProvider` and `ZipFileVolumeProvider`; for an archive, derive the volume from `ArchiveVolume<T>` like `SharpCompressVolume`, overriding its write members for a writable one like `ZipVolume`) and add it to `VolumeProviders.Files`, or return it from `IPlugin.FileVolumeProviders` of a plugin. `NavigationContext` then opens matching files as images (see [Images](../docs/volumes.md#images)). Return true from `CanWrite` when the volume can write to the file (see [Writable images](../docs/volumes.md#writable-images) and `AdfFileVolumeProvider`).

7. **To create new volumes as files with F9**, implement `IVolumeCreator` (see `AdfVolumeCreator`) with its input fields and return it from `IPlugin.VolumeCreators` (see [Creating volumes](../docs/file-operations.md#creating-volumes)). Implement `IContentVolumeCreator` (see `SquashFsVolumeCreator`) for a volume filled with entries when created.

8. **To show icons from icon files next to entries** (like Amiga `.info` files), implement `IIconProvider` (see `AmigaIconProvider`) and return it from `IPlugin.IconProviders` (see [Entry icons](../docs/icons-and-navigation-modes.md#entry-icons)).

9. **To show directories as icons at positions in the GUI** (like the Amiga Workbench), implement `INavigationMode` (see `WorkbenchNavigationMode`) and return it from `IPlugin.NavigationModes` (see [Navigation modes](../docs/icons-and-navigation-modes.md#navigation-modes)).

10. **To view images of a file format with F3** (like Amiga icons and IFF ILBM pictures), implement `IImageProvider` (see `AmigaImageProvider`) and return it from `IPlugin.ImageProviders` (see [Viewer](../docs/viewer.md#images)).

11. **To add tabs to the properties dialog** (like the Amiga comment and tooltypes), implement `IPropertiesTabProvider` (see `AmigaPropertiesTabProvider`) and return it from `IPlugin.PropertiesTabProviders` (see [Tabs of plugins](../docs/file-operations.md#tabs-of-plugins)).

12. **To add a column to the panes** (like the Amiga protection bits), implement `IEntryColumn` (see `AmigaEntryColumns`) and return it from `IPlugin.EntryColumns`; the user adds it in Settings > Columns (see [Pane columns](../docs/file-operations.md#pane-columns)).

13. **To add a theme** with only its own colors, write a JSON theme file (built-in ones are embedded from `Hst.Commander.Core/Themes`, users put theirs in `~/.hst-commander/themes`; see [JSON themes](../docs/themes.md#json-themes)). With its own bottom-area buttons, implement `ITheme` (see `DirectoryOpus4Theme`), plus `ICustomizableButtonPanel` to let the user change its buttons, and return it from `IPlugin.Themes` (see [Themes](../docs/themes.md)).

Plugins are separate projects referencing only `Hst.Commander.Abstractions`, e.g. `Hst.Commander.Plugins.Zip`: implement `IPlugin` returning the plugin's volume providers, file volume providers, volume creators and icon providers, and either add it to `Plugins.BuiltIn` (`Hst.Commander.Core`, which references the plugins included by default) or build it and copy its output to `~/.hst-commander/plugins/<Name>/` or `plugins/<Name>/` next to the executable, with `<Name>.dll` as the plugin assembly (reference `Hst.Commander.Abstractions` with `<Private>false</Private>` and `<ExcludeAssets>runtime</ExcludeAssets>` so it isn't copied; a copy is ignored anyway).

Example test pattern (from `GivenNestedVolumeWithTestVolume.cs`):
```csharp
[Fact]
public async Task When_VolumeIsPushed_Then_NestedVolumeListsEntriesFromNewVolume()
{
    // arrange
    var testVolume = new TestVolume();
    testVolume.AddEntry([], new TestEntry("dir1", EntryType.Container));

    // act
    nestedVolume.PushVolume(testVolume);
    var entries = await nestedVolume.ListEntries().ToListAsync();

    // assert
    Assert.Single(entries);
}
```

See [`docs/testing.md`](../docs/testing.md) for the test helpers (`TestVolume`, `TestVolumeProvider`, `ZipTestData`, `AmigaTestData`, `DiskTestData`, ...).

---

## Front-End Patterns

The details for each front-end are in [`docs/tui.md`](../docs/tui.md) and [`docs/gui.md`](../docs/gui.md). The essentials:

- TUI color conversion belongs in `TuiColors` (RGB, indexed 256 or named 16 colors), shared by palettes and custom buttons. `TuiColorOutput` extends Terminal.Gui's public output hooks; reapply the effective mode and palettes after every `TuiApp.Start` (see [`docs/tui.md`](../docs/tui.md)).
- **TUI:** Terminal.Gui **v2** (`2.6.0`). Its API differs from v1 and the v2 pre-alphas, so consult the installed package, not online v1 docs. The TUI uses an application instance (`TuiApp.App`, created with `Application.Create()` by `TuiApp.Start`), never the obsolete static `Application`, which can't be mixed with instances. Each pane is a private `Pane` class holding its `NavigationContext`; pane keys are handled in `tableView.KeyDown`. Dialogs derive from `TuiDialog` (keeping the default button and leaving closing to the buttons) and are run with `TuiApp.App.Run(dialog)`; message boxes are `TuiMessageBox`; background work reports back with `UiThread.Post`, a queue run by the main loop that is also the UI thread's synchronization context (never `IApplication.Invoke` or `AddTimeout` from other threads, which wait while a dialog shown from a timeout is open; see [`docs/tui.md`](../docs/tui.md)).
- **GUI:** Avalonia 12 with the Fluent theme and plain code-behind (no MVVM). `PaneView` holds a `NavigationContext`; most keys are handled at window level with tunnelling `KeyDown` handlers. Dialogs are shown with `ShowDialog(owner)`; background work reports through a `Progress<T>` created on the UI thread. Theme brushes are added to `ThemeDictionaries` by `ThemeManager` and referenced with `DynamicResource`.
- Both front-ends have the same menus (File, Mark, Go, Commands and Help; the GUI also has View for the navigation modes), command line above the bottom area (see [`docs/command-line.md`](../docs/command-line.md)), bottom area (`ButtonPanelView`: the function key bar F1-F10, or a plugin theme's buttons), themes (Midnight Commander, Light, Dark, the included opencode themes, the user's JSON themes and plugin themes) and settings dialog with tabs (Appearance, Panes, Columns, Copying, Editor; stored separately in `~/.hst-commander/tui-settings.json` and `gui-settings.json`).

## Git Workflow

- Always create a new branch from `main` before making changes (e.g. `feature/<name>`, `fix/<name>`, `docs/<name>`); never commit directly to `main`. Changes reach `main` through a pull request.

## Build and Test Commands

```shell
# Build the solution
dotnet build src/Hst.Commander.sln

# Run the GUI app
dotnet run --project src/Hst.Commander.Gui/Hst.Commander.Gui.csproj

# Run the TUI app
dotnet run --project src/Hst.Commander.Tui/Hst.Commander.Tui.csproj
# (local builds of both apps include the external SMB plugin; publishing leaves it out)

# Publish the TUI and GUI locally for testing (also .sh, and publish-windows/-macos; see docs/application.md)
pwsh src/publish/publish-linux.ps1 -Runtime linux-arm64

# Package the macOS apps as .dmg like build-and-release.yml, for testing (on a Mac, needs create-dmg for the GUI)
bash src/publish/publish-macos-dmg.sh --app gui

# Run unit tests
dotnet test src/Hst.Commander.Core.Tests/Hst.Commander.Core.Tests.csproj

# Run tests with verbose output
dotnet test src/Hst.Commander.Core.Tests/Hst.Commander.Core.Tests.csproj --logger "console;verbosity=normal"
```

> **Note:** `src/Directory.Build.props` stops MSBuild from importing a `Directory.Build.props` from a parent folder, so build output lands in each project's `bin/`. A leftover `src/net10.0/` folder is old build output, ignored by `.gitignore`; do not commit build output. The build prints each project's version (`<project> version: 0.1.29`) and needs `git` on the path for the commit count (otherwise the version from `Directory.Build.props` is used).

---

## Dependencies

| Package | Version | Used in |
|---|---|---|
| `LTRData.DiscUtils.Iso9660` | 1.0.90 | `Hst.Commander.Core` — ISO 9660 reading |
| `SkiaSharp`, `SkiaSharp.NativeAssets.Linux` | 3.119.4 | `Hst.Commander.Core` — decoding PNG, JPEG, GIF, BMP and WebP images viewed with F3 in the GUI (the version Avalonia uses; part of the TUI too, as it references Core) |
| `System.Linq.Async` | 6.0.1 | `Hst.Commander.Core` — async LINQ |
| `Hst.Compression` | 1.0.105 | `Hst.Commander.Plugins.LhaLzx` — lha and lzx archive reading, lha archive writing (Amiga entries) |
| `SharpCompress` | 0.50.8 | `Hst.Commander.Plugins.Archives` — rar, 7z and tar archive reading, xz, bzip2, zstd, LZW (.Z) and deflate (checking gzip members) decompression; `Hst.Commander.Plugins.Disk` — xz compressed SquashFS (LZMA compression) |
| `Hst.Amiga` | 1.0.300 | `Hst.Commander.Plugins.Amiga` — Amiga rigid disk block, Fast File System, PFS3 and Smart File System reading and writing, .info icons; `Hst.Commander.Core` — UAE metadata (UAEFSDB and metafiles) |
| `LTRData.DiscUtils.Vhd` | 1.0.90 | `Hst.Commander.Plugins.Amiga`, `Hst.Commander.Plugins.Disk` — vhd images |
| `LTRData.DiscUtils.Core`, `.Fat`, `.ExFat`, `.Ntfs`, `.Ext`, `.Xfs`, `.Btrfs`, `.HfsPlus`, `.SquashFs`, `.Udf` | 1.0.90 | `Hst.Commander.Plugins.Disk` — MBR/GPT partition tables, FAT, exFAT and NTFS reading and writing, ext2/3/4, XFS, Btrfs (with `ZstdSharp.Port`, `lzo.net`), HFS+, SquashFS and UDF reading |
| `LTRData.DiscUtils.Vhdx`, `.Vdi`, `.Dmg` | 1.0.90 | `Hst.Commander.Plugins.Disk` — VHDX and VDI images (read and write), DMG images (read, with `LzfseSharp`) |
| `FluentFTP` | 55.1.0 | `Hst.Commander.Plugins.Ftp` — FTP and FTPS client |
| `SSH.NET` | 2026.0.0 | `Hst.Commander.Plugins.Ftp` — SFTP client (with `BouncyCastle.Cryptography`) |
| `SMBLibrary` | 1.5.8.1 | `Hst.Commander.Plugins.Smb` (external plugin, not included with the apps) — SMB 2/3 client (LGPL-3.0-or-later); its version and source commit are also in the plugin's `THIRD-PARTY-NOTICES.txt` and `build-and-release.yml` |
| `Terminal.Gui` | 2.6.0 | `Hst.Commander.Tui` — TUI framework |
| `Terminal.Gui.Editor` | 2.5.7 | `Hst.Commander.Tui` — multi-line text views (the built-in editor, properties tabs, licenses, error reports), replacing Terminal.Gui's obsolete `TextView` (alpha) |
| `System.Text.Json` | 11.0.1 | `Hst.Commander.Tui` — only referenced to replace 11.0.0 of Terminal.Gui, which has known vulnerabilities; remove when Terminal.Gui uses a later version |
| `Avalonia`, `Avalonia.Desktop`, `Avalonia.Themes.Fluent` | 12.1.4 | `Hst.Commander.Gui` — desktop GUI framework |
| `xunit` | 2.5.3 | `Hst.Commander.Core.Tests` |
| `coverlet.collector` | 6.0.0 | `Hst.Commander.Core.Tests` — coverage |
