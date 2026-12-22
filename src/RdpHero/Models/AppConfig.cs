using System.Collections.ObjectModel;

namespace RdpHero.Models;

/// <summary>
/// Root of the on-disk configuration. Contains non-secret data only:
/// hosts, ports, folder structure, Passbolt resource ids and UI prefs.
/// Credentials are never stored here.
/// </summary>
public sealed class AppConfig
{
    public int Version { get; set; } = 1;

    public PassboltSettings Passbolt { get; set; } = new();

    public UiSettings Ui { get; set; } = new();

    private TerminalSettings _terminal = new();
    private RdpDefaults _rdpDefaults = new();

    public TerminalSettings Terminal { get => _terminal; set => _terminal = value ?? new(); }

    public RdpDefaults RdpDefaults { get => _rdpDefaults; set => _rdpDefaults = value ?? new(); }

    public ObservableCollection<ConnectionNode> Connections { get; set; } = new();

    /// <summary>Saved sign-in identities (username/domain only, never passwords).</summary>
    public ObservableCollection<CredentialAccount> Accounts { get; set; } = new();

    /// <summary>Account used by connections set to "Automatic" when no Passbolt entry matches.</summary>
    public Guid? DefaultAccountId { get; set; }

    /// <summary>
    /// Servers the user allowed "Automatic" to sign in to with a default account, as
    /// "account fingerprint@host:port". The default account is never sent to a server that is not listed.
    /// </summary>
    public List<string> DefaultAccountServers { get; set; } = new();

    /// <summary>
    /// RDP servers ("host:port") the user signs in to although Windows cannot verify their certificate, with the
    /// SHA-256 fingerprint of the certificate they accepted.
    /// </summary>
    public Dictionary<string, string> AcceptedRdpCertificates { get; set; } = new();

    private List<string> _passphraseEntries = new();

    /// <summary>
    /// Ids of Passbolt entries that hold, or once held, the passphrase of a key file. Automatic sign-in never takes one
    /// of them for a password, also after the connection that used it is gone.
    /// </summary>
    public List<string> PassphraseEntries { get => _passphraseEntries; set => _passphraseEntries = value ?? new(); }

    public CredentialAccount? FindAccount(Guid? id) =>
        id == null ? null : Accounts.FirstOrDefault(account => account.Id == id);
}

public sealed class PassboltSettings
{
    /// <summary>Base URL of the Passbolt server, e.g. https://passbolt.example.com</summary>
    public string? ServerUrl { get; set; }

    /// <summary>Account email used for Passbolt login.</summary>
    public string? Email { get; set; }

    /// <summary>
    /// UUID of the Passbolt user account.
    /// Sent with every JWT login/refresh request.
    /// </summary>
    public string? UserId { get; set; }

    /// <summary>
    /// Fingerprint (hex) of the Passbolt server key, pinned on first use.
    /// Passbolt may report SHA-1 (40 hex chars) or SHA-256 (64 hex chars);
    /// the primary key fingerprint is computed and checked on each unlock.
    /// </summary>
    public string? PinnedServerKeyFingerprint { get; set; }

    /// <summary>True once the private key file has been imported (DPAPI protected).</summary>
    public bool KeyImported { get; set; }

    /// <summary>Forgets the server, account and pinned key. In place: the API client holds this instance.</summary>
    public void Reset()
    {
        ServerUrl = null;
        Email = null;
        UserId = null;
        PinnedServerKeyFingerprint = null;
        KeyImported = false;
    }
}

public sealed class UiSettings
{
    public string Theme { get; set; } = "dark";

    public double WindowWidth { get; set; } = 1280;

    public double WindowHeight { get; set; } = 800;

    public double LeftPanelWidth { get; set; } = 300;

    /// <summary>Idle minutes before the app locks and wipes secrets. 0 disables auto-lock.</summary>
    public int AutoLockMinutes { get; set; } = 15;

    public bool LockOnMinimize { get; set; }

    private PassboltLock _passboltLock;

    /// <summary>Lock Passbolt sooner than the rest. Minutes count from its last use.</summary>
    public PassboltLock PassboltLock
    {
        get => _passboltLock;
        set => _passboltLock = Enum.IsDefined(value) ? value : PassboltLock.WithEverything;
    }

    /// <summary>Ask before a tab or the window with a connected session closes.</summary>
    public bool ConfirmClose { get; set; } = true;

    /// <summary>Connect again by itself after the network dropped a session.</summary>
    public bool AutoReconnect { get; set; } = true;

    private List<Guid> _recentConnections = new();

    /// <summary>Show the connections opened last above the tree. Off also forgets them.</summary>
    public bool ShowRecent { get; set; } = true;

    /// <summary>Ids of saved connections, latest first. Quick connections are never listed.</summary>
    public List<Guid> RecentConnections { get => _recentConnections; set => _recentConnections = value ?? new(); }
}