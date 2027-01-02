using Hst.Commander.Abstractions;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Hst.Commander.Plugins.Ftp;

/// <summary>
/// Authentication methods logging in to an SFTP server with the credentials entered: the password (password and
/// keyboard-interactive authentication), or a private key file (<see cref="VolumeCredentials.PrivateKeyFile" />), whose
/// passphrase is entered as the password. Disposing disposes the methods with the private key, which aren't used after
/// logging in.
/// </summary>
internal sealed class SftpLogin : IDisposable
{
    private readonly PrivateKeyFile? _privateKey;

    private SftpLogin(PrivateKeyFile? privateKey, AuthenticationMethod[] methods)
    {
        _privateKey = privateKey;
        Methods = methods;
    }

    /// <summary>Methods in the order tried.</summary>
    public AuthenticationMethod[] Methods { get; }

    /// <summary>
    /// Creates the methods, reading the private key file. Throws <see cref="CredentialsRequiredException" /> when it
    /// can't be read or needs another passphrase, so the user is asked for them again.
    /// The messages don't name the file, as the dialog asking shows it and has little room for a long path.
    /// </summary>
    public static SftpLogin Create(VolumeCredentials credentials)
    {
        ArgumentNullException.ThrowIfNull(credentials);

        if (string.IsNullOrWhiteSpace(credentials.PrivateKeyFile))
        {
            return new SftpLogin(null, CreatePasswordMethods(credentials));
        }

        var (privateKey, isEncrypted) = ReadPrivateKey(credentials.PrivateKeyFile, credentials.Password);
        var keyMethod = new PrivateKeyAuthenticationMethod(credentials.UserName, privateKey);

        // the password entered for an encrypted key is its passphrase, which must never be sent to the server; for other
        // keys it's the password of the user, for servers asking for both or rejecting the key
        return new SftpLogin(privateKey, isEncrypted || credentials.Password.Length == 0
            ? [keyMethod]
            : [keyMethod, ..CreatePasswordMethods(credentials)]);
    }

    /// <summary>
    /// Full path of a private key file entered by the user, e.g. "~/.ssh/id_ed25519" in the user's home directory,
    /// also with the quotes of a path copied in Explorer.
    /// </summary>
    internal static string GetPrivateKeyPath(string path)
    {
        path = path.Trim().Trim('"');
        if (path == "~" || path.StartsWith("~/", StringComparison.Ordinal) ||
            path.StartsWith("~\\", StringComparison.Ordinal))
        {
            path = Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[1..]);
        }

        return Path.GetFullPath(path);
    }

    public void Dispose()
    {
        foreach (var method in Methods.OfType<IDisposable>())
        {
            method.Dispose();
        }

        _privateKey?.Dispose();
    }

    private static AuthenticationMethod[] CreatePasswordMethods(VolumeCredentials credentials)
    {
        // servers asking for the password with keyboard-interactive authentication get the password
        var keyboardInteractive = new KeyboardInteractiveAuthenticationMethod(credentials.UserName);
        keyboardInteractive.AuthenticationPrompt += (_, e) =>
        {
            foreach (var prompt in e.Prompts)
            {
                prompt.Response = credentials.Password;
            }
        };
        return [new PasswordAuthenticationMethod(credentials.UserName, credentials.Password), keyboardInteractive];
    }

    private static (PrivateKeyFile PrivateKey, bool IsEncrypted) ReadPrivateKey(string file, string passphrase)
    {
        byte[] contents;
        try
        {
            contents = File.ReadAllBytes(GetPrivateKeyPath(file));
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new CredentialsRequiredException("The private key file wasn't found", exception);
        }
        catch (UnauthorizedAccessException exception)
        {
            throw new CredentialsRequiredException("Access to the private key file is denied", exception);
        }
        catch (Exception exception) when (exception is IOException or ArgumentException
                                              or NotSupportedException)
        {
            throw new CredentialsRequiredException($"The private key file can't be read: {exception.Message}",
                exception);
        }

        try
        {
            // SSH.NET decrypts PKCS#8 keys without a passphrase too, failing like for a file that isn't a key
            if (contents.AsSpan().IndexOf("-----BEGIN ENCRYPTED PRIVATE KEY-----"u8) < 0)
            {
                return (new PrivateKeyFile(new MemoryStream(contents, false)), false);
            }
        }
        catch (SshPassPhraseNullOrEmptyException)
        {
            // encrypted, read with the passphrase below
        }
        catch (Exception exception)
        {
            throw new CredentialsRequiredException(
                $"The file isn't a private key that can be used: {exception.Message}",
                exception);
        }

        if (passphrase.Length == 0)
        {
            throw new CredentialsRequiredException(
                "The private key is encrypted, enter its passphrase as the password");
        }

        try
        {
            return (new PrivateKeyFile(new MemoryStream(contents, false), passphrase), true);
        }
        catch (Exception exception)
        {
            // a wrong passphrase fails with different exceptions depending on the format of the key
            throw new CredentialsRequiredException(
                "The private key can't be decrypted, check its passphrase", exception);
        }
    }
}
