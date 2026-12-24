using System.IO;
using RdpHero.Models;
using RdpHero.Services.Passbolt;

namespace RdpHero.Services;

/// <summary>
/// UI-agnostic dialogs so view models stay testable. Implemented by the WPF layer.
/// </summary>
public interface IDialogService
{
    /// <summary>
    /// Edit dialog for a connection or folder. Returns the edited clone, or null when cancelled.
    /// <paramref name="folders"/> are the folders around it, innermost first, for what it inherits.
    /// </summary>
    ConnectionNode? EditConnection(ConnectionNode node, IReadOnlyList<FolderNode> folders);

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

/// <summary>What one sign-in sends. The caller owns it: dispose it when the sign-in is over.</summary>
public sealed record ManualCredential(string Username, SecretValue Password) : IDisposable
{
    /// <summary>SSH: sign in with this key; <see cref="Password"/> is empty and not sent.</summary>
    public Renci.SshNet.PrivateKeyFile? Key { get; init; }

    /// <summary>See <see cref="SignInResult.Identity"/>.</summary>
    public string Identity { get; init; } = "";

    /// <summary>See <see cref="SignInResult"/>.</summary>
    public string Source { get; init; } = "";

    /// <summary>The key file has no passphrase.</summary>
    public bool KeyIsUnprotected { get; init; }

    public void Dispose()
    {
        Password.Dispose();
        Key?.Dispose();
    }

    // The record's own text would list the members.
    public override string ToString() => "[redacted]";
}

/// <summary>
/// Composition root: everything that needs to be reachable from view models
/// and session views lives here.
/// </summary>
public sealed class AppServices
{
    /// <param name="passboltClient">For tests; the caller disposes it.</param>
    public AppServices(AppConfig config, ConfigService configService, LogService log, IDialogService dialogs,
        PassboltClient? passboltClient = null)
    {
        Config = config;
        ConfigService = configService;
        Log = log;
        Dialogs = dialogs;

        HostKeys = new Ssh.HostKeyStore(Path.Combine(configService.ConfigDirectory, "known_hosts.json"));
        KeyStore = new DpapiKeyStore(Path.Combine(configService.ConfigDirectory, "passbolt"));
        Passbolt = new PassboltSession(config, log, KeyStore, dialogs, passboltClient);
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

    /// <summary>
    /// What the protection against other programs lacks, for the user; null when it is complete. Settable for tests.
    /// </summary>
    public string? ProtectionProblem
    {
        get => Bootstrap.ProtectionProblem;
        internal init => Bootstrap.ProtectionProblem = value;
    }

    /// <summary>First-run setup guide for the Passbolt integration.</summary>
    public PassboltBootstrap Bootstrap { get; }

    /// <summary>Typed account passwords and picked Passbolt matches, memory only.</summary>
    public CredentialCache Credentials { get; } = new();

    /// <summary>Resolves a connection's sign-in (Passbolt, saved account or prompt).</summary>
    public LoginService Login { get; }

    /// <summary>Checks an RDP server's certificate before anything about the user is sent.</summary>
    public RdpTrustService RdpTrust { get; }

    /// <summary>The connection as it is used: with everything it takes from its folders filled in.</summary>
    public T Effective<T>(T connection) where T : CredentialConnection
    {
        var used = FolderDefaults.Resolve(connection, FolderDefaults.PathOf(Config.Connections, connection));
        // Production by its host: inherited drive sharing is off there as well.
        if (used is RdpConnection rdp && connection is RdpConnection { InheritSharing: true } &&
            EnvironmentOf(connection) == HostEnvironment.Production) rdp.RedirectDrives = false;
        return used;
    }

    /// <summary>
    /// What the server behind a connection is used for: what its folders say, or what any saved connection to the same
    /// host counts as if that is stricter. That covers quick connections, which are in no folder.
    /// </summary>
    /// <param name="live">Its running session, which keeps the guards it started with and those its server got since.</param>
    public HostEnvironment EnvironmentOf(ConnectionNode connection, Views.LiveServer? live = null)
    {
        var hosts = FolderDefaults.HostEnvironments(Config.Connections);
        var environment = FolderDefaults.EnvironmentOf(connection, FolderDefaults.PathOf(Config.Connections, connection), hosts);
        if (live == null) return environment;
        return new[] { environment, live.Environment, hosts.GetValueOrDefault(FolderDefaults.HostKey(live.Host)) }.Max();
    }

    /// <summary>
    /// True while any secret is held: an unlocked Passbolt session, typed passwords or a sign-in under way.
    /// </summary>
    public bool HoldsSecrets => Passbolt.HasActiveSession || !Credentials.IsEmpty || _signIns.Count > 0;

    /// <summary>For tests: a sign-in is under way.</summary>
    internal bool IsSigningIn => _signIns.Count > 0;

    private readonly List<PendingSignIn> _signIns = [];

    /// <summary>
    /// Registers a sign-in that has not finished, so that a lock (idle included) stops it.
    /// UI thread only. Dispose the result once the session is signed in or has failed.
    /// </summary>
    /// <param name="needsPassbolt">
    /// While it says yes, Passbolt does not lock early. No for sign-ins without Passbolt and while only waiting for a server.
    /// Asked again each time, because accounts can be edited while a server is being checked. Always yes when left out.
    /// </param>
    public IDisposable BeginSignIn(Action stop, Func<bool>? needsPassbolt = null)
    {
        var pending = new PendingSignIn(this, stop, needsPassbolt ?? (() => true));
        _signIns.Add(pending);
        return pending;
    }

    private sealed class PendingSignIn(AppServices owner, Action stop, Func<bool> needsPassbolt) : IDisposable
    {
        public bool NeedsPassbolt => needsPassbolt();

        public void Stop() => stop();

        public void Dispose()
        {
            if (!owner._signIns.Remove(this) || !needsPassbolt()) return;
            // Not while it is locked: an unlock by hand that is just under way would be undone at once.
            if (owner.Passbolt.IsUnlocked) owner._connectionEnded = true;
            owner.LockPassboltIfDue();
        }
    }

    private bool _connectionEnded; // since Passbolt was unlocked
    private int _passboltHolds;

    /// <summary>
    /// Keeps Passbolt from locking early between an unlock and the request it was for. Sign-ins do that by themselves.
    /// A lock of everything still goes through. UI thread only.
    /// </summary>
    public IDisposable HoldPassbolt()
    {
        _passboltHolds++;
        return new PassboltHold(this);
    }

    private sealed class PassboltHold(AppServices owner) : IDisposable
    {
        private bool _released;

        public void Dispose()
        {
            if (_released) return;
            _released = true;
            owner._passboltHolds--;
            owner.LockPassboltIfDue();
        }
    }

    /// <summary>
    /// Locks Passbolt alone when the user wants that sooner than the rest and nothing is using it. Typed passwords, sign-ins
    /// and open sessions stay. Called every few seconds and when a sign-in ends. UI thread only.
    /// </summary>
    public void LockPassboltIfDue()
    {
        if (!Passbolt.IsUnlocked)
        {
            _connectionEnded = false;
            return;
        }
        if (Passbolt.IsBusy || _passboltHolds > 0 || _signIns.Any(signIn => signIn.NeedsPassbolt)) return;
        bool due = Config.Ui.PassboltLock switch
        {
            PassboltLock.AfterOneMinute => Passbolt.Unused >= TimeSpan.FromMinutes(1),
            PassboltLock.AfterFiveMinutes => Passbolt.Unused >= TimeSpan.FromMinutes(5),
            // The minute is for an unlock that no connection follows.
            PassboltLock.AfterEachConnection => _connectionEnded || Passbolt.Unused >= TimeSpan.FromMinutes(1),
            _ => false,
        };
        if (!due) return;
        _connectionEnded = false;
        Passbolt.Lock();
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
            Config.PassphraseEntries = FolderDefaults.PassphraseEntries(Config).Order(StringComparer.Ordinal).ToList();
            ConfigService.Save(Config);
        }
        catch (Exception ex)
        {
            Log.Error("Failed to save config", ex);
            Dialogs.Notice("Save failed", "RDP Hero could not save changes. Check the permissions on the configuration folder.");
        }
    }
}