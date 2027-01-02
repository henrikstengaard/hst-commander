using System.Text.Json;
using System.Text.Json.Serialization;
using Hst.Commander.Abstractions;

namespace Hst.Commander.Core;

/// <summary>
///     Bookmarked location of a pane with a description, listed with the volume providers (Alt+F1/Alt+F2) and made by
///     <see cref="NavigationContext.CreateBookmark" />. The password of the credentials isn't part of it, only stored in
///     the secure credential store (see <see cref="BookmarkStore" />).
/// </summary>
/// <param name="Id">Id of the bookmark, also naming its password in the credential store.</param>
/// <param name="Description">Description shown in the volume provider list.</param>
/// <param name="VolumeProviderName">
///     Name of the volume provider, null for local directories. For a volume provider asking for a location (e.g. SMB),
///     the name of that provider.
/// </param>
/// <param name="Location">
///     Location connected to for a volume provider asking for one, e.g. "\\server\share\dir", otherwise null.
/// </param>
/// <param name="Path">Path changed to, e.g. "c:\images\disk.iso\dir1" or "\\server\share\disk.adf\dir".</param>
/// <param name="UserName">User name connected with, null for none.</param>
/// <param name="HasPassword">True when the password is stored in the credential store.</param>
public sealed record Bookmark(
    string Id,
    string Description,
    string? VolumeProviderName,
    string? Location,
    string Path,
    string? UserName,
    bool HasPassword)
{
    /// <summary>
    ///     Path of the private key file connected with, null for none. The stored password is then the passphrase of the
    ///     key. Only the path is stored, never the key.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PrivateKeyFile { get; init; }

    /// <summary>
    ///     Path of the bookmark in another location, e.g. "\server2\share\dir" for "\server2\share" when the
    ///     path is "\server\share\dir" in the location "\server\share"; null when the bookmark has no location or
    ///     its path isn't in it. Used by the edit bookmark dialog to change the path along with the location.
    /// </summary>
    public string? GetPathInLocation(string location)
    {
        ArgumentNullException.ThrowIfNull(location);

        return Location is { Length: > 0 } current && Path.StartsWith(current, StringComparison.OrdinalIgnoreCase)
            ? location.Trim() + Path[current.Length..]
            : null;
    }

    /// <summary>
    ///     Fields of the bookmark in the file this version doesn't know, e.g. added by a newer Hst Commander, written
    ///     back unchanged so running an older version doesn't lose them.
    /// </summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; init; }
}

/// <summary>
///     Changes made to a bookmark in the edit bookmark dialog (F4 in the bookmark list), saved with
///     <see cref="BookmarkStore.Edit" />.
/// </summary>
/// <param name="Description">Description shown in the bookmark list.</param>
/// <param name="Location">
///     Location connected to, for a bookmark of a volume provider asking for one (with a
///     <see cref="Bookmark.Location" />); ignored for other bookmarks.
/// </param>
/// <param name="Path">Path changed to.</param>
/// <param name="UserName">User name connected with, empty for none; ignored for bookmarks without a location.</param>
/// <param name="Password">New password to store, empty to keep the stored one.</param>
/// <param name="StorePassword">
///     True to store the password in the credential store, false to delete a stored password (the bookmark then asks
///     for it when opened).
/// </param>
public sealed record BookmarkChanges(
    string Description,
    string? Location,
    string Path,
    string? UserName,
    string? Password,
    bool StorePassword)
{
    /// <summary>
    ///     Private key file connected with, empty for none, null to keep the one of the bookmark (when the dialog doesn't
    ///     show it, as the volume provider has no protocol supporting private keys).
    /// </summary>
    public string? PrivateKeyFile { get; init; }

    /// <summary>
    ///     Message for input that can't be saved for a bookmark, e.g. an empty description or path, or storing the
    ///     password without one entered or stored; null when the changes can be saved.
    /// </summary>
    public string? GetError(Bookmark bookmark)
    {
        ArgumentNullException.ThrowIfNull(bookmark);

        if (string.IsNullOrWhiteSpace(Description))
        {
            return "Enter a description.";
        }

        if (bookmark.Location != null && string.IsNullOrWhiteSpace(Location))
        {
            return "Enter a location.";
        }

        if (string.IsNullOrWhiteSpace(Path))
        {
            return "Enter a path.";
        }

        if (bookmark.Location != null && StorePassword && !string.IsNullOrWhiteSpace(UserName) &&
            !bookmark.HasPassword && string.IsNullOrEmpty(Password))
        {
            return "Enter the password to store.";
        }

        return null;
    }
}

/// <summary>
///     Bookmarks stored in a JSON file shared by both front-ends (<see cref="Default" />,
///     <c>~/.hst-commander/bookmarks.json</c>), read again on each call, so both can run at once. Passwords are only
///     stored in a secure credential store (see <see cref="CredentialStores" />), never in the file. The file is an
///     object with the <see cref="CurrentVersion" /> of its format and the bookmarks; a file written before it had a
///     version, a list of bookmarks, is read too and written in the new format when bookmarks change.
/// </summary>
public sealed class BookmarkStore(string filePath, ICredentialStore credentialStore)
{
    /// <summary>Version of the format of the bookmarks file written by this version of Hst Commander.</summary>
    public const int CurrentVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private static readonly Lock FileLock = new();

    /// <summary>Bookmarks in the settings directory with the credential store of the operating system.</summary>
    public static BookmarkStore Default { get; } =
        new(System.IO.Path.Combine(SettingsPaths.Directory, "bookmarks.json"), CredentialStores.Default);

    /// <summary>Path of the bookmarks file.</summary>
    public string FilePath => filePath;

    /// <summary>Credential store holding the passwords.</summary>
    public ICredentialStore CredentialStore => credentialStore;

    /// <summary>The bookmarks, sorted by description; empty when the file doesn't exist or can't be read.</summary>
    public IReadOnlyList<Bookmark> Load()
    {
        lock (FileLock)
        {
            return Read().OrderBy(bookmark => bookmark.Description, StringComparer.CurrentCultureIgnoreCase).ToList();
        }
    }

    /// <summary>Adds a bookmark. Throws <see cref="IOException" /> when the file can't be written.</summary>
    public void Add(Bookmark bookmark)
    {
        ArgumentNullException.ThrowIfNull(bookmark);

        Update(bookmarks => bookmarks.Add(bookmark with { HasPassword = false }));
    }

    /// <summary>
    ///     Stores the password of a bookmark in the credential store and marks the bookmark as having it. Throws
    ///     <see cref="IOException" /> when the credential store isn't available or fails, e.g. no keyring is running.
    /// </summary>
    public void StorePassword(Bookmark bookmark, string password)
    {
        ArgumentNullException.ThrowIfNull(bookmark);
        ArgumentNullException.ThrowIfNull(password);

        if (!credentialStore.IsAvailable)
        {
            throw new IOException(GetUnavailableMessage());
        }

        credentialStore.Save(bookmark.Id, password);
        Update(bookmarks =>
        {
            var index = bookmarks.FindIndex(existing => existing.Id == bookmark.Id);
            if (index >= 0)
            {
                bookmarks[index] = bookmarks[index] with { HasPassword = true };
            }
        });
    }

    /// <summary>
    ///     Changes a bookmark (see <see cref="BookmarkChanges" />): its description and path, and for a bookmark with a
    ///     location, the location, user name and stored password. The password is deleted from the credential store when
    ///     it's no longer to be stored or there is no user name, and replaced when a new one is entered. Throws
    ///     <see cref="IOException" /> when the bookmark no longer exists, the file can't be written or the new password
    ///     can't be stored (the other changes are then saved, keeping the password stored before, if any).
    /// </summary>
    public void Edit(string id, BookmarkChanges changes)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(changes);

        Bookmark? edited = null;
        var hadPassword = false;
        Update(bookmarks =>
        {
            var index = bookmarks.FindIndex(existing => existing.Id == id);
            if (index < 0)
            {
                return;
            }

            var existing = bookmarks[index];
            var hasLocation = existing.Location != null;
            var userName = hasLocation
                ? string.IsNullOrWhiteSpace(changes.UserName) ? null : changes.UserName.Trim()
                : existing.UserName;
            hadPassword = existing.HasPassword;
            edited = existing with
            {
                Description = changes.Description.Trim(),
                Location = hasLocation && !string.IsNullOrWhiteSpace(changes.Location)
                    ? changes.Location.Trim()
                    : existing.Location,
                Path = changes.Path.Trim(),
                UserName = userName,
                PrivateKeyFile = !hasLocation || changes.PrivateKeyFile == null
                    ? existing.PrivateKeyFile
                    : string.IsNullOrWhiteSpace(changes.PrivateKeyFile)
                        ? null
                        : changes.PrivateKeyFile.Trim(),
                HasPassword = existing.HasPassword && (!hasLocation || userName != null && changes.StorePassword)
            };
            bookmarks[index] = edited;
        });

        if (edited == null)
        {
            throw new IOException($"The bookmark '{changes.Description.Trim()}' no longer exists.");
        }

        if (hadPassword && !edited.HasPassword)
        {
            DeletePassword(id);
        }

        if (edited is { Location: not null, UserName: not null } && changes is
                { StorePassword: true, Password.Length: > 0 })
        {
            StorePassword(edited, changes.Password);
        }
    }

    /// <summary>Deletes a bookmark and its password from the credential store.</summary>
    public void Delete(string id)
    {
        ArgumentNullException.ThrowIfNull(id);

        var hasPassword = false;
        Update(bookmarks =>
        {
            hasPassword = bookmarks.Any(bookmark => bookmark.Id == id && bookmark.HasPassword);
            bookmarks.RemoveAll(bookmark => bookmark.Id == id);
        });

        if (hasPassword)
        {
            DeletePassword(id);
        }
    }

    private void DeletePassword(string id)
    {
        if (!credentialStore.IsAvailable)
        {
            return;
        }

        try
        {
            credentialStore.Delete(id);
        }
        catch (IOException)
        {
            // the bookmark no longer uses it; a password left behind can't be used by Hst Commander
        }
    }

    /// <summary>
    ///     Credentials of a bookmark with a stored password, null when it has none or there is no credential store (the
    ///     user is then asked for them). A bookmark with a private key has credentials without a password then, as the key
    ///     may not need a passphrase. Throws <see cref="IOException" /> with a message for the credentials dialog
    ///     when the stored password can't be read, e.g. from a locked keyring, or is missing from the store.
    /// </summary>
    public VolumeCredentials? GetCredentials(Bookmark bookmark)
    {
        ArgumentNullException.ThrowIfNull(bookmark);

        if (bookmark.UserName is not { } userName)
        {
            return null;
        }

        if (!bookmark.HasPassword || !credentialStore.IsAvailable)
        {
            return bookmark.PrivateKeyFile == null
                ? null
                : VolumeConnector.CreateCredentials(userName, string.Empty, bookmark.PrivateKeyFile);
        }

        string? password;
        try
        {
            password = credentialStore.Load(bookmark.Id);
        }
        catch (IOException exception)
        {
            // the store's own error (e.g. a traceback from secret-tool) means little to the user
            throw new IOException(
                $"The stored password couldn't be read from {credentialStore.Name}, which may be locked. " +
                "Enter it to connect.", exception);
        }

        return password != null
            ? VolumeConnector.CreateCredentials(userName, password, bookmark.PrivateKeyFile)
            : throw new IOException(
                $"The stored password wasn't found in {credentialStore.Name}. Enter it to connect.");
    }

    /// <summary>Question asked when bookmarking a location connected to with a user name and password.</summary>
    public string GetStorePasswordQuestion(Bookmark bookmark) =>
        $"Store the {(bookmark.PrivateKeyFile == null ? "password" : "password or passphrase")} of " +
        $"'{bookmark.UserName}' for {bookmark.Location ?? bookmark.Path} securely in " +
        $"{credentialStore.Name}? Otherwise the bookmark asks for it when opened.";

    /// <summary>
    ///     False when there is no password to store with a bookmark of a location connected to with the credentials: a
    ///     private key without a passphrase.
    /// </summary>
    public static bool HasPasswordToStore(VolumeCredentials credentials)
    {
        ArgumentNullException.ThrowIfNull(credentials);

        return credentials.PrivateKeyFile == null || credentials.Password.Length > 0;
    }

    /// <summary>Message shown when credentials can't be stored securely on this system.</summary>
    public static string GetUnavailableMessage() =>
        "The user name and password can't be stored securely on this system, as there is no credential store " +
        "(e.g. a keyring with secret-tool on Linux). The bookmark asks for them when opened.";

    private List<Bookmark> Read() => ReadFile().Bookmarks ?? [];

    /// <summary>
    ///     The bookmarks file, empty when it doesn't exist or can't be read. A list of bookmarks is a file written before
    ///     it had a version (version 0).
    /// </summary>
    private BookmarksFile ReadFile()
    {
        try
        {
            if (!File.Exists(filePath))
            {
                return new BookmarksFile();
            }

            var json = File.ReadAllText(filePath);
            var file = json.TrimStart().StartsWith('[')
                ? new BookmarksFile { Bookmarks = JsonSerializer.Deserialize<List<Bookmark>>(json, JsonOptions) }
                : JsonSerializer.Deserialize<BookmarksFile>(json, JsonOptions) ?? new BookmarksFile();
            return file with
            {
                Bookmarks = file.Bookmarks?
                    .Where(bookmark => bookmark is { Id: not null, Description: not null, Path: not null })
                    .ToList()
            };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                              or JsonException)
        {
            return new BookmarksFile();
        }
    }

    private void Update(Action<List<Bookmark>> change)
    {
        lock (FileLock)
        {
            var file = ReadFile();
            var bookmarks = file.Bookmarks ?? [];
            change(bookmarks);
            try
            {
                if (System.IO.Path.GetDirectoryName(filePath) is { Length: > 0 } directory)
                {
                    Directory.CreateDirectory(directory);
                }

                File.WriteAllText(filePath, JsonSerializer.Serialize(
                    file with { Version = CurrentVersion, Bookmarks = bookmarks }, JsonOptions));
            }
            catch (UnauthorizedAccessException exception)
            {
                throw new IOException(exception.Message, exception);
            }
        }
    }

    /// <summary>
    ///     The bookmarks file: the version of its format, the bookmarks and the fields this version doesn't know (e.g.
    ///     added by a newer Hst Commander), written back unchanged.
    /// </summary>
    private sealed record BookmarksFile
    {
        public int Version { get; init; }

        public List<Bookmark>? Bookmarks { get; init; }

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? ExtensionData { get; init; }
    }
}

/// <summary>
///     Opens bookmarks (see <see cref="Bookmark" />) in a pane for both front-ends: local paths, paths of volume providers
///     and locations of volume providers asking for one (e.g. SMB), connected with the stored credentials, asking for
///     them when there are none or they are rejected.
/// </summary>
public static class BookmarkOpener
{
    /// <summary>
    ///     Volume provider of a bookmark: <see cref="VolumeProviders.Local" /> for local paths, otherwise the volume
    ///     provider with its name. Throws <see cref="IOException" /> when there is none, e.g. a plugin not loaded.
    /// </summary>
    public static IVolumeProvider GetVolumeProvider(Bookmark bookmark,
        IReadOnlyList<IVolumeProvider>? volumeProviders = null)
    {
        ArgumentNullException.ThrowIfNull(bookmark);

        if (bookmark.VolumeProviderName == null)
        {
            return VolumeProviders.Local;
        }

        return (volumeProviders ?? VolumeProviders.All).FirstOrDefault(volumeProvider =>
                   volumeProvider.Name.Equals(bookmark.VolumeProviderName, StringComparison.OrdinalIgnoreCase)) ??
               throw new IOException(
                   $"Volume '{bookmark.VolumeProviderName}' of bookmark '{bookmark.Description}' isn't available");
    }

    /// <summary>
    ///     True when the volume provider of a bookmark has a protocol supporting private keys, e.g. FTP/SFTP, so the edit
    ///     bookmark dialog shows the private key file; the location may be changed to another protocol in it.
    /// </summary>
    public static bool SupportsPrivateKey(Bookmark bookmark, IReadOnlyList<IVolumeProvider>? volumeProviders = null)
    {
        try
        {
            return bookmark.Location != null &&
                   GetVolumeProvider(bookmark, volumeProviders) is IConnectionVolumeProvider volumeProvider &&
                   volumeProvider.Protocols.Any(protocol => protocol.SupportsPrivateKey);
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>
    ///     Opens a bookmark in a pane's navigation context. The location is unchanged when it can't be opened, throwing
    ///     <see cref="IOException" />, or when the credentials dialog is cancelled, returning false. When a stored
    ///     password can't be read (see <see cref="BookmarkStore.GetCredentials" />), the credentials dialog says so.
    /// </summary>
    /// <param name="context">Navigation context of the pane.</param>
    /// <param name="bookmark">Bookmark to open.</param>
    /// <param name="store">Bookmark store with the stored credentials.</param>
    /// <param name="askCredentials">Asks the user for credentials (see <see cref="VolumeConnector.ConnectAsync" />).</param>
    /// <param name="show">Shows the progress while connecting.</param>
    /// <param name="hide">Hides the progress.</param>
    /// <param name="volumeProviders">Volume providers, defaults to <see cref="VolumeProviders.All" />.</param>
    /// <param name="cancellationToken"></param>
    public static async Task<bool> OpenAsync(NavigationContext context, Bookmark bookmark, BookmarkStore store,
        Func<CredentialsRequest, Task<VolumeCredentials?>> askCredentials, Action<string> show, Action hide,
        IReadOnlyList<IVolumeProvider>? volumeProviders = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(bookmark);
        ArgumentNullException.ThrowIfNull(store);

        var volumeProvider = GetVolumeProvider(bookmark, volumeProviders);
        if (volumeProvider is not ILocationVolumeProvider locationVolumeProvider)
        {
            await context.ChangeLocationAsync(volumeProvider, bookmark.Path, cancellationToken);
            return true;
        }

        VolumeCredentials? credentials = null;
        string? readFailure = null;
        try
        {
            credentials = store.GetCredentials(bookmark);
        }
        catch (IOException exception)
        {
            readFailure = exception.Message;
        }

        // the first time credentials are asked for, the dialog says why the stored password wasn't used
        var ask = askCredentials;
        if (readFailure != null)
        {
            var explained = false;
            ask = request =>
            {
                var first = !explained;
                explained = true;
                return askCredentials(first ? request with { Message = readFailure } : request);
            };
        }

        var connection = await VolumeConnector.ConnectAsync(locationVolumeProvider,
            bookmark.Location ?? bookmark.Path, ask, show, hide, credentials, bookmark.UserName,
            bookmark.PrivateKeyFile, cancellationToken);
        if (connection == null)
        {
            return false;
        }

        await context.ChangeVolumeProviderAsync(connection, bookmark.Path, cancellationToken);
        return true;
    }
}

/// <summary>
///     Item of the volume provider list (Alt+F1/Alt+F2): a volume provider, the bookmarks item opening the bookmark
///     list (<see cref="Bookmarks" />), or a bookmark of the bookmark list.
/// </summary>
public sealed record VolumeChoice(IVolumeProvider? VolumeProvider, Bookmark? Bookmark)
{
    /// <summary>The item of the volume provider list opening the bookmark list.</summary>
    public static VolumeChoice Bookmarks { get; } = new(null, null);

    /// <summary>Message shown instead of the bookmark list when there are no bookmarks.</summary>
    public const string NoBookmarksMessage = "There are no bookmarks. Add one with Ctrl+B or File > Add bookmark.";

    /// <summary>Name shown: the volume provider's name, the bookmark's description or "Bookmarks".</summary>
    public string Name => VolumeProvider?.Name ?? Bookmark?.Description ?? "Bookmarks";

    /// <summary>Description shown: the volume provider's description, the bookmark's path or the bookmarks item's.</summary>
    public string Description => VolumeProvider?.Description ?? Bookmark?.Path ?? "Bookmarked locations";

    /// <summary>True for the bookmarks item opening the bookmark list.</summary>
    public bool IsBookmarks => VolumeProvider == null && Bookmark == null;

    /// <summary>The bookmarks item followed by the volume providers.</summary>
    public static IReadOnlyList<VolumeChoice> List(IEnumerable<IVolumeProvider> volumeProviders) =>
        [Bookmarks, ..volumeProviders.Select(volumeProvider => new VolumeChoice(volumeProvider, null))];

    /// <summary>The bookmarks of the bookmark list.</summary>
    public static IReadOnlyList<VolumeChoice> List(IEnumerable<Bookmark> bookmarks) =>
        [..bookmarks.Select(bookmark => new VolumeChoice(null, bookmark))];

    /// <summary>
    ///     The bookmarks of the bookmark list matching a typed query, in their order: a bookmark matches when every word
    ///     of the query is part of its description or path, case-insensitively; an empty query matches every bookmark.
    /// </summary>
    public static IReadOnlyList<VolumeChoice> Filter(IEnumerable<Bookmark> bookmarks, string? query)
    {
        ArgumentNullException.ThrowIfNull(bookmarks);
        return Filter(List(bookmarks), query);
    }

    /// <summary>
    ///     The items of the volume provider or bookmark list matching a typed query, in their order: an item matches when
    ///     every word of the query is part of its <see cref="Name" /> or <see cref="Description" />, case-insensitively;
    ///     an empty query matches every item.
    /// </summary>
    public static IReadOnlyList<VolumeChoice> Filter(IEnumerable<VolumeChoice> choices, string? query)
    {
        ArgumentNullException.ThrowIfNull(choices);
        var words = CommandPalette.QueryWords(query);
        return [..choices.Where(choice => CommandPalette.MatchesWords(words, choice.Name, choice.Description))];
    }
}
