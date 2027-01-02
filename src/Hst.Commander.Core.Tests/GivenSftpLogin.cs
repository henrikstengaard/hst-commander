using System.Security.Cryptography;
using Hst.Commander.Abstractions;
using Hst.Commander.Plugins.Ftp;
using Renci.SshNet;

namespace Hst.Commander.Core.Tests;

public class GivenSftpLogin : IDisposable
{
    private readonly string _rootPath = Directory.CreateTempSubdirectory("hst-commander-").FullName;

    public void Dispose()
    {
        Directory.Delete(_rootPath, true);
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void When_NoPrivateKeyIsEntered_Then_PasswordIsUsed()
    {
        // act
        using var login = SftpLogin.Create(new VolumeCredentials("user", "secret"));

        // assert
        Assert.Equal([typeof(PasswordAuthenticationMethod), typeof(KeyboardInteractiveAuthenticationMethod)],
            login.Methods.Select(method => method.GetType()));
    }

    [Fact]
    public void When_PrivateKeyIsNotEncrypted_Then_KeyIsUsed()
    {
        // act
        using var login = Create(WritePrivateKey(null), string.Empty);

        // assert
        Assert.IsType<PrivateKeyAuthenticationMethod>(Assert.Single(login.Methods));
    }

    [Fact]
    public void When_PrivateKeyIsNotEncryptedAndPasswordIsEntered_Then_KeyAndPasswordAreUsed()
    {
        // act
        using var login = Create(WritePrivateKey(null), "secret");

        // assert
        Assert.Equal([
            typeof(PrivateKeyAuthenticationMethod), typeof(PasswordAuthenticationMethod),
            typeof(KeyboardInteractiveAuthenticationMethod)
        ], login.Methods.Select(method => method.GetType()));
    }

    [Fact]
    public void When_PrivateKeyIsEncrypted_Then_PassphraseIsNotUsedAsPassword()
    {
        // act
        using var login = Create(WritePrivateKey("passphrase"), "passphrase");

        // assert - only the key, so the passphrase isn't sent to the server
        Assert.IsType<PrivateKeyAuthenticationMethod>(Assert.Single(login.Methods));
    }

    [Theory]
    [InlineData("", "enter its passphrase")]
    [InlineData("wrong", "check its passphrase")]
    public void When_PassphraseIsMissingOrWrong_Then_ItIsAskedForWithoutShowingIt(string passphrase, string message)
    {
        // act
        var exception = Assert.Throws<CredentialsRequiredException>(() =>
            Create(WritePrivateKey("passphrase"), passphrase));

        // assert
        Assert.Contains(message, exception.Message);
        Assert.DoesNotContain("wrong", exception.Message);
    }

    [Fact]
    public void When_PrivateKeyFileIsMissing_Then_ItIsAskedForAgain() =>
        Assert.Contains("wasn't found", Assert.Throws<CredentialsRequiredException>(() =>
            Create(Path.Combine(_rootPath, "missing", "id_rsa"), string.Empty)).Message);

    [Fact]
    public void When_FileIsNotAPrivateKey_Then_ItIsAskedForAgain()
    {
        // arrange
        var path = Path.Combine(_rootPath, "id_rsa.pub");
        File.WriteAllText(path, "ssh-rsa AAAAB3NzaC1yc2E= user@host");

        // act and assert
        Assert.Contains("isn't a private key", Assert.Throws<CredentialsRequiredException>(() =>
            Create(path, "secret")).Message);
    }

    [Fact]
    public void When_PathStartsWithTilde_Then_ItIsInTheHomeDirectory()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Equal(Path.Combine(home, ".ssh", "id_rsa"), SftpLogin.GetPrivateKeyPath(" ~/.ssh/id_rsa "));
        Assert.Equal(Path.Combine(_rootPath, "~id"), SftpLogin.GetPrivateKeyPath($"\"{Path.Combine(_rootPath, "~id")}\""));
    }

    private static SftpLogin Create(string privateKeyFile, string password) =>
        SftpLogin.Create(new VolumeCredentials("user", password) { PrivateKeyFile = privateKeyFile });

    /// <summary>Writes a new PKCS#8 private key, encrypted when it has a passphrase.</summary>
    private string WritePrivateKey(string? passphrase)
    {
        using var rsa = RSA.Create(2048);
        var path = Path.Combine(_rootPath, "id_rsa");
        File.WriteAllText(path, passphrase == null
            ? rsa.ExportPkcs8PrivateKeyPem()
            : rsa.ExportEncryptedPkcs8PrivateKeyPem(passphrase, new PbeParameters(
                PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 1000)));
        return path;
    }
}
