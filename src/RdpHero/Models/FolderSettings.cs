using System.Text.Json.Serialization;

namespace RdpHero.Models;

/// <summary>What a folder's servers are used for. Production adds guards, see docs/PROGRESS.md.</summary>
public enum HostEnvironment
{
    /// <summary>Not said here: the folder above decides.</summary>
    None,
    Lab,
    Test,
    Production,
}

/// <summary>
/// What a folder passes on to the RDP connections in it that ask for it. Null means "not set here", so the
/// folder above decides. Like a connection it only refers to credentials, it never holds one.
/// </summary>
public sealed class FolderRdpSettings
{
    public RdpSignIn? SignIn { get; set; }

    /// <summary>With <see cref="RdpSignIn.Account"/>.</summary>
    public Guid? AccountId { get; set; }

    /// <summary>With <see cref="RdpSignIn.Passbolt"/>.</summary>
    public string? PassboltResourceId { get; set; }

    public string? Username { get; set; }

    public string? Domain { get; set; }

    public int? Port { get; set; }

    public RdpDefaults? Sharing { get; set; }

    [JsonIgnore]
    public bool IsEmpty => SignIn == null && Port == null && Sharing == null;

    public FolderRdpSettings Copy() => new()
    {
        SignIn = SignIn, AccountId = AccountId, PassboltResourceId = PassboltResourceId, Username = Username, Domain = Domain, Port = Port,
        Sharing = Sharing?.Copy(),
    };
}

/// <summary>The same for SSH connections.</summary>
public sealed class FolderSshSettings
{
    private string? _keyFile, _keyPassphraseResourceId;

    /// <summary>True when the sign-in fields below apply.</summary>
    public bool SetsSignIn { get; set; }

    public bool AskForCredentials { get; set; }

    public string? Username { get; set; }

    public string? PassboltResourceId { get; set; }

    /// <summary>See <see cref="SshConnection.KeyFile"/>.</summary>
    public string? KeyFile { get => _keyFile; set => _keyFile = KeyFilePath.ToStore(value); }

    /// <summary>See <see cref="SshConnection.KeyPassphraseResourceId"/>.</summary>
    public string? KeyPassphraseResourceId { get => _keyPassphraseResourceId; set => _keyPassphraseResourceId = KeyFilePath.EntryId(value); }

    public int? Port { get; set; }

    [JsonIgnore]
    public bool IsEmpty => !SetsSignIn && Port == null;

    public FolderSshSettings Copy() => new()
    {
        SetsSignIn = SetsSignIn, AskForCredentials = AskForCredentials, Username = Username, PassboltResourceId = PassboltResourceId,
        KeyFile = KeyFile, KeyPassphraseResourceId = KeyPassphraseResourceId, Port = Port,
    };
}

/// <summary>
/// Where a private key file lies. Only a path is ever kept; text that is not one, such as a pasted key, is refused.
/// </summary>
public static class KeyFilePath
{
    /// <summary>
    /// The value when it is a full path on a drive, else null. No network paths (\\server\share): just opening one
    /// makes Windows sign in to that server, and a list from someone else could name any.
    /// </summary>
    public static string? OrNull(string? value)
    {
        value = value?.Trim().Trim('"');
        bool valid = value is { Length: > 3 and <= 1024 } && char.IsAsciiLetter(value[0]) && value[1] == ':' && value[2] is '\\' or '/'
            && !value.Any(char.IsControl) && value.IndexOfAny(['<', '>', '|', '?', '*', '"']) < 0;
        return valid ? value : null;
    }

    /// <summary>The id of a Passbolt entry, or null: next to a key file, someone could type the passphrase itself.</summary>
    public static string? EntryId(string? value) => Guid.TryParse(value?.Trim(), out var id) && id != Guid.Empty ? id.ToString() : null;

    /// <summary>
    /// What a profile keeps: the path, null for none, or "" for something unusable. The last one stays a key sign-in
    /// that fails, so a damaged path never turns into sending a password.
    /// </summary>
    public static string? ToStore(string? value) => string.IsNullOrWhiteSpace(value) ? (value == null ? null : "") : OrNull(value) ?? "";

    /// <summary>For typed paths: also takes "~\.ssh\id_ed25519" and "%USERPROFILE%\...".</summary>
    public static string? FromInput(string? value)
    {
        value = Environment.ExpandEnvironmentVariables(value?.Trim().Trim('"') ?? "");
        if (value.StartsWith("~/", StringComparison.Ordinal) || value.StartsWith("~\\", StringComparison.Ordinal))
            value = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + "\\" + value[2..];
        return OrNull(value)?.Replace('/', '\\');
    }
}
