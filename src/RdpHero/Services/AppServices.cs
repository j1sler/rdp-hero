using System.IO;
using RdpHero.Models;
using RdpHero.Services.Passbolt;

namespace RdpHero.Services;

/// <summary>
/// UI-agnostic dialogs so view models stay testable. Implemented by the WPF layer.
/// </summary>
public interface IDialogService
{
    /// <summary>Connection edit dialog. Returns the edited clone, or null when cancelled.</summary>
    ConnectionNode? EditConnection(ConnectionNode node);

    /// <summary>Simple single-line text input (rename etc.). Returns null when cancelled.</summary>
    string? Input(string title, string prompt, string initialValue);

    /// <summary>Yes/No confirmation. Defaults to No.</summary>
    bool Confirm(string title, string message);

    /// <summary>
    /// Passphrase prompt for the imported Passbolt private key.
    /// Returns null when cancelled.
    /// </summary>
    SecretValue? PromptPassphrase(string title, string message);

    /// <summary>Information-only dialog (OK button).</summary>
    void Notice(string title, string message);

    /// <summary>Open-file picker. Returns the chosen path, or null when cancelled.</summary>
    string? PickFile(string title, string filter);

    /// <summary>
    /// Username and password prompt. When <paramref name="usernameEditable"/> is false the
    /// username is shown read-only. Returns null when cancelled; the caller owns the password.
    /// </summary>
    ManualCredential? PromptCredential(string title, string message, string username, bool usernameEditable);

    /// <summary>
    /// Lets the user choose a Passbolt match. Returns null for "none of these" (fall back to the next
    /// sign-in option); <paramref name="cancelled"/> is true when the user cancelled the connection.
    /// </summary>
    Passbolt.PassboltMatch? PickPassboltEntry(string title, string message, IReadOnlyList<Passbolt.PassboltMatch> matches,
        out bool cancelled);

    /// <summary>Save-file picker. Returns the chosen path, or null when cancelled.</summary>
    string? PickSaveFile(string title, string filter, string fileName);

    /// <summary>The import assistant. Returns what the user chose, or null when cancelled; changes nothing itself.</summary>
    ViewModels.ImportChoice? ImportConnections(AppConfig config);

    /// <summary>Opens the saved-accounts editor. Changes apply to <paramref name="config"/> directly.</summary>
    void ManageAccounts(AppConfig config);
}

public sealed record ManualCredential(string Username, SecretValue Password);

/// <summary>
/// Composition root: everything that needs to be reachable from view models
/// and session views lives here.
/// </summary>
public sealed class AppServices
{
    public AppServices(AppConfig config, ConfigService configService, LogService log, IDialogService dialogs)
    {
        Config = config;
        ConfigService = configService;
        Log = log;
        Dialogs = dialogs;

        HostKeys = new Ssh.HostKeyStore(Path.Combine(configService.ConfigDirectory, "known_hosts.json"));
        KeyStore = new DpapiKeyStore(Path.Combine(configService.ConfigDirectory, "passbolt"));
        Passbolt = new PassboltSession(config, log, KeyStore, dialogs);
        Bootstrap = new PassboltBootstrap(config, Passbolt, log, dialogs, SaveConfig, KeyStore);
        Login = new LoginService(config, Passbolt, Bootstrap, dialogs, Credentials, SaveConfig);
        RdpTrust = new RdpTrustService(config, dialogs, SaveConfig);
        Credentials.Watch(config.Accounts);
    }

    public AppConfig Config { get; }

    public ConfigService ConfigService { get; }

    public Ssh.HostKeyStore HostKeys { get; }

    public LogService Log { get; }

    public IDialogService Dialogs { get; }

    /// <summary>DPAPI-protected store for the imported Passbolt private key.</summary>
    public DpapiKeyStore KeyStore { get; }

    /// <summary>Unlocked Passbolt session (tokens, keys). Lock on app exit / idle.</summary>
    public PassboltSession Passbolt { get; }

    /// <summary>First-run setup guide for the Passbolt integration.</summary>
    public PassboltBootstrap Bootstrap { get; }

    /// <summary>Typed account passwords and picked Passbolt matches, memory only.</summary>
    public CredentialCache Credentials { get; } = new();

    /// <summary>Resolves a connection's sign-in (Passbolt, saved account or prompt).</summary>
    public LoginService Login { get; }

    /// <summary>Checks an RDP server's certificate before anything about the user is sent.</summary>
    public RdpTrustService RdpTrust { get; }

    /// <summary>
    /// True while any secret is held: an unlocked Passbolt session, typed passwords or a sign-in under way.
    /// </summary>
    public bool HoldsSecrets => Passbolt.HasActiveSession || !Credentials.IsEmpty || _signIns.Count > 0;

    private readonly List<PendingSignIn> _signIns = [];

    /// <summary>
    /// Registers a sign-in that has not finished, so that a lock (idle included) stops it.
    /// UI thread only. Dispose the result once the session is signed in or has failed.
    /// </summary>
    public IDisposable BeginSignIn(Action stop)
    {
        var pending = new PendingSignIn(this, stop);
        _signIns.Add(pending);
        return pending;
    }

    private sealed class PendingSignIn(AppServices owner, Action stop) : IDisposable
    {
        public void Stop() => stop();

        public void Dispose() => owner._signIns.Remove(this);
    }

    /// <summary>Locks Passbolt, wipes typed passwords and stops unfinished sign-ins. Open sessions stay connected.</summary>
    public void LockAll()
    {
        Passbolt.Lock();
        Credentials.Clear();
        foreach (var signIn in _signIns.ToList()) signIn.Stop();
    }

    /// <summary>
    /// Locks, then deletes the protected private key and forgets the Passbolt server and account. Nothing on
    /// the server changes. Throws when the key file cannot be deleted; the settings then stay as they were.
    /// </summary>
    public void RemovePassbolt()
    {
        LockAll();
        KeyStore.Delete();
        Config.Passbolt.Reset();
        SaveConfig();
        Log.Info("Passbolt setup removed from this PC.");
    }

    public void SaveConfig()
    {
        try
        {
            ConfigService.Save(Config);
        }
        catch (Exception ex)
        {
            Log.Error("Failed to save config", ex);
            Dialogs.Notice("Save failed", "RDP Hero could not save changes. Check the permissions on the configuration folder.");
        }
    }
}