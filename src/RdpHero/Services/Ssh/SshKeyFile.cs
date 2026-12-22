using System.IO;
using System.Security.Cryptography;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace RdpHero.Services.Ssh;

/// <summary>The key file cannot be used; the message is meant for the user.</summary>
public sealed class SshKeyException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Opens a private key file for one sign-in. The key is read from where the user keeps it and is never copied.
/// </summary>
public static class SshKeyFile
{
    private const int MaxBytes = 256 * 1024; // the largest RSA keys take some 15 KB

    /// <summary>
    /// The key, or null when it needs a passphrase and <paramref name="passphrase"/> is null.
    /// The caller disposes the result.
    /// </summary>
    public static PrivateKeyFile? Open(string path, SecretValue? passphrase)
    {
        byte[] bytes = Read(path);
        try
        {
            // SSH.NET tries such a key with an empty passphrase and then calls it damaged.
            if (passphrase == null && bytes.AsSpan().IndexOf("-----BEGIN ENCRYPTED PRIVATE KEY-----"u8) >= 0) return null;
            using var stream = new MemoryStream(bytes, writable: false);
            return passphrase == null ? new PrivateKeyFile(stream) : new PrivateKeyFile(stream, passphrase.Expose());
        }
        catch (SshPassPhraseNullOrEmptyException) { return null; }
        catch (Exception ex) when (passphrase != null)
        {
            throw new SshKeyException($"The passphrase does not open the key file {Path.GetFileName(path)}.", ex);
        }
        catch (Exception ex)
        {
            throw new SshKeyException($"{Path.GetFileName(path)} is not a private key RDP Hero can read. " +
                "It takes OpenSSH, PEM and PuTTY (.ppk) keys. The file ending in .pub is the public half.", ex);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static byte[] Read(string path)
    {
        if (Models.KeyFilePath.OrNull(path) == null) throw new SshKeyException("The key file needs a full path on a drive of this PC.");
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 0); // no second copy in a buffer
            if (file.Length is 0 or > MaxBytes) throw new SshKeyException($"{Path.GetFileName(path)} is not a private key.");
            var bytes = new byte[file.Length];
            file.ReadExactly(bytes);
            return bytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new SshKeyException($"The key file {Path.GetFileName(path)} could not be read. {ex.Message}", ex);
        }
    }
}
