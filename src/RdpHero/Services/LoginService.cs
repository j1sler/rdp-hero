using System.Security.Cryptography;
using System.Text;
using RdpHero.Models;
using RdpHero.Services.Passbolt;

namespace RdpHero.Services;

/// <summary>A resolved sign-in. The caller owns <see cref="Password"/> and must dispose it.</summary>
/// <param name="Source">Human-readable origin for the status line, e.g. "Passbolt: srv01".</param>
/// <param name="AccountId">Saved account whose typed password was used (forgotten if sign-in fails).</param>
/// <param name="ResourceId">Passbolt entry the password came from.</param>
/// <param name="Typed">Username and password were typed for this attempt.</param>
public sealed record SignInResult(string Username, string? Domain, SecretValue Password, string Source, Guid? AccountId = null, string? ResourceId = null,
    bool Typed = false)
{
    /// <summary>See <see cref="SessionReconnector.IsSameSignIn"/>.</summary>
    public SignedIn By => new($"{LoginName}\n{ResourceId ?? AccountId?.ToString()}", $"{LoginName} ({Source})", Typed);

    public string LoginName => string.IsNullOrEmpty(Domain) ? Username : $"{Domain}\\{Username}";
}

/// <summary>Result of a Passbolt search: a match, nothing usable (fall back), or the user cancelled.</summary>
public sealed record MatchOutcome(PassboltMatch? Match, bool Cancelled)
{
    public static readonly MatchOutcome None = new(null, false);
    public static readonly MatchOutcome Cancel = new(null, true);
}

/// <summary>
/// Turns a connection's sign-in setting into a username and password:
/// a fixed Passbolt resource, a Passbolt entry matched by host or name,
/// a saved account, or a prompt. Windows authentication modes are handled
/// by the caller and never reach this service.
/// </summary>
public sealed class LoginService
{
    private readonly AppConfig _config;
    private readonly PassboltSession _passbolt;
    private readonly PassboltBootstrap _bootstrap;
    private readonly IDialogService _dialogs;
    private readonly CredentialCache _cache;
    private readonly Action? _saveConfig;

    public LoginService(AppConfig config, PassboltSession passbolt, PassboltBootstrap bootstrap,
        IDialogService dialogs, CredentialCache cache, Action? saveConfig = null)
    {
        _config = config;
        _passbolt = passbolt;
        _bootstrap = bootstrap;
        _dialogs = dialogs;
        _cache = cache;
        _saveConfig = saveConfig;
    }

    /// <summary>True once a Passbolt server and key are set up, so searching makes sense.</summary>
    public bool PassboltConfigured =>
        _config.Passbolt.KeyImported && PassboltBootstrap.IsValidServerUrl(_config.Passbolt.ServerUrl ?? "");

    /// <summary>
    /// False when a sign-in cannot need Passbolt, whatever the user answers. Takes the effective connection.
    /// </summary>
    public bool MayUsePassbolt(CredentialConnection connection)
    {
        bool HasEntry(Guid? account) => Guid.TryParse(_config.FindAccount(account)?.PassboltResourceId, out _);
        return connection switch
        {
            RdpConnection rdp => rdp.SignIn switch
            {
                RdpSignIn.Passbolt => true,
                RdpSignIn.Automatic => PassboltConfigured || HasEntry(_config.DefaultAccountId),
                RdpSignIn.Account => HasEntry(rdp.AccountId),
                _ => false,
            },
            SshConnection { AskForCredentials: true } => false,
            SshConnection { KeyFile: not null } key => Guid.TryParse(key.KeyPassphraseResourceId, out _),
            SshConnection ssh => PassboltConfigured || Guid.TryParse(ssh.PassboltResourceId, out _),
            _ => false,
        };
    }

    /// <summary>
    /// Returns null when the user cancels a prompt or RDP Hero locks meanwhile. With <paramref name="quiet"/> it
    /// throws <see cref="UserNeededException"/> instead of asking anything.
    /// </summary>
    /// <param name="usesPassbolt">Called when it turns to Passbolt, also for a search that finds nothing.</param>
    public Task<SignInResult?> GetRdpSignInAsync(RdpConnection connection, Action<string> status, CancellationToken ct, bool quiet = false,
        Action? usesPassbolt = null) =>
        UnlessLocked(ResolveRdpAsync(connection, status, ct, quiet, usesPassbolt), _cache.Generation);

    private static void AskOnlyIfAllowed(bool quiet)
    {
        if (quiet) throw new UserNeededException();
    }

    /// <summary>Unlocking asks for the passphrase.</summary>
    private Task<bool> UnlockAsync(bool quiet, CancellationToken ct, Action? usesPassbolt)
    {
        usesPassbolt?.Invoke();
        // Quiet: use the open session and stay out of the setup guide, which can ask for files and addresses.
        if (quiet) return _passbolt.IsUnlocked ? Task.FromResult(true) : throw new UserNeededException();
        return _bootstrap.EnsureReadyAsync(ct);
    }

    // A lock can land between the last check inside and the caller's continuation: drop the result then.
    private async Task<SignInResult?> UnlessLocked(Task<SignInResult?> signIn, int generation)
    {
        var result = await signIn;
        if (result == null || _cache.Generation == generation) return result;
        result.Password.Dispose();
        return null;
    }

    private async Task<SignInResult?> ResolveRdpAsync(RdpConnection connection, Action<string> status, CancellationToken ct, bool quiet,
        Action? usesPassbolt)
    {
        switch (connection.SignIn)
        {
            case RdpSignIn.Passbolt:
                return await FromPassbolt(connection.PassboltResourceId!, connection.Username, connection.Domain,
                    "Passbolt", status, ct, quiet, usesPassbolt);
            case RdpSignIn.Account:
                var account = _config.FindAccount(connection.AccountId) ?? throw new InvalidOperationException(
                    "The saved account for this connection was removed. Edit the connection to pick another one.");
                return await FromAccount(Snapshot(account), status, ct, quiet, usesPassbolt);
            case RdpSignIn.Ask:
                return Prompt(Describe(connection.Name, connection.Host, connection.Port), connection.Username, connection.Domain, quiet);
            case RdpSignIn.Automatic:
                var outcome = await FindMatchAsync(connection.Id, "rdp", connection.Host, connection.Port, connection.Name, status, ct, quiet, usesPassbolt);
                if (outcome.Cancelled) return null;
                if (outcome.Match is { } match)
                    return await FromPassbolt(match.ResourceId, connection.Username ?? NullIfEmpty(match.Username),
                        connection.Domain, $"Passbolt: {match.Name}", status, ct, quiet, usesPassbolt);
                if (_config.FindAccount(_config.DefaultAccountId) is { } current)
                {
                    var fallback = Snapshot(current);
                    int generation = _cache.Generation;
                    bool allowed = AllowDefaultAccount(fallback, connection.Host, connection.Port, quiet);
                    if (_cache.Generation != generation) return null;
                    if (allowed) return await FromAccount(fallback, status, ct, quiet, usesPassbolt);
                }
                return Prompt(Describe(connection.Name, connection.Host, connection.Port), connection.Username, connection.Domain, quiet);
            default:
                throw new InvalidOperationException("Windows authentication does not use a password.");
        }
    }

    /// <summary>
    /// The default account was not chosen for this server, so its password only goes there after the
    /// user agreed once. The answer is remembered for this account, host and port, and only as long as the
    /// account keeps its username, domain and Passbolt entry.
    /// </summary>
    private bool AllowDefaultAccount(AccountSnapshot account, string host, int port, bool quiet)
    {
        string server = $"{ResourceMatcher.NormalizeHost(host)}:{port}";
        string entry = $"{account.Fingerprint}@{server}";
        if (_config.DefaultAccountServers.Contains(entry, StringComparer.OrdinalIgnoreCase)) return true;
        AskOnlyIfAllowed(quiet);
        if (!_dialogs.Confirm("Use the default account?",
            $"No Passbolt entry was found for {server}.\n\nSign in with your default account {account.LoginName}? " +
            "Its password is sent to this server. RDP Hero remembers a Yes for this server.\n\n" +
            "Choose No to type other credentials."))
            return false;
        _config.DefaultAccountServers.Add(entry);
        _saveConfig?.Invoke();
        return true;
    }

    private static string CanonicalId(string? id) =>
        Guid.TryParse(id, out var guid) ? guid.ToString() : id?.Trim().ToUpperInvariant() ?? "";

    /// <summary>Changes when the account would sign in as someone else or with another Passbolt entry.</summary>
    private static string AccountFingerprint(CredentialAccount account) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', account.Id, account.Username, account.Domain,
            CanonicalId(account.PassboltResourceId)))))[..32];

    /// <summary>
    /// The stored credential an edited connection would now send to a different server, or null when the
    /// host and port are unchanged or the user picked another credential in the same edit. Automatic
    /// sign-in is not listed: it looks up the new host itself and asks before using the default account.
    /// </summary>
    /// <param name="folders">Folders the connection is in, for what it inherits.</param>
    public static string? CredentialKeptForNewServer(ConnectionNode original, ConnectionNode edited, AppConfig config,
        IReadOnlyList<FolderNode>? folders = null)
    {
        if (original is CredentialConnection a && edited is CredentialConnection b)
            (original, edited) = (FolderDefaults.Resolve(a, folders ?? []), FolderDefaults.Resolve(b, folders ?? []));
        static bool Moved(string oldHost, int oldPort, string newHost, int newPort) =>
            !string.IsNullOrWhiteSpace(oldHost) &&
            (oldPort != newPort || !string.Equals(oldHost.Trim(), newHost.Trim(), StringComparison.OrdinalIgnoreCase));
        // The editor rewrites ids in canonical form, so compare the ids and not their spelling.
        static bool SameEntry(string? a, string? b) => !string.IsNullOrWhiteSpace(b) && CanonicalId(a) == CanonicalId(b);

        switch (original, edited)
        {
            case (RdpConnection was, RdpConnection now) when Moved(was.Host, was.Port, now.Host, now.Port) && was.SignIn == now.SignIn:
                if (now.SignIn == RdpSignIn.Passbolt && SameEntry(was.PassboltResourceId, now.PassboltResourceId))
                    return "the pinned Passbolt entry";
                if (now.SignIn == RdpSignIn.Account && was.AccountId == now.AccountId)
                    return $"the saved account {config.FindAccount(now.AccountId)?.LoginName}".TrimEnd();
                return null;
            // A key file: the server learns the public key, never the private one or its passphrase.
            case (SshConnection, SshConnection { AskForCredentials: true } or SshConnection { KeyFile: not null }):
                return null;
            case (SshConnection was, SshConnection now) when Moved(was.Host, was.Port, now.Host, now.Port) &&
                                                            SameEntry(was.PassboltResourceId, now.PassboltResourceId):
                return "the pinned Passbolt entry";
            default:
                return null;
        }
    }

    /// <summary>
    /// SSH: fixed Passbolt resource, else a Passbolt match, else a prompt. Null when cancelled or when
    /// RDP Hero locks meanwhile.
    /// </summary>
    public async Task<ManualCredential?> GetSshCredentialAsync(SshConnection connection, Action<string> status, CancellationToken ct,
        bool quiet = false)
    {
        int generation = _cache.Generation;
        if (connection is { KeyFile: not null, AskForCredentials: false })
        {
            var key = await OpenKeyAsync(connection, status, ct, quiet);
            if (key == null || _cache.Generation == generation) return key;
            key.Dispose();
            return null;
        }
        var result = await UnlessLocked(ResolveSshAsync(connection, status, ct, quiet), generation);
        // SSH takes "DOMAIN\user" as one name (Windows OpenSSH accepts it); keep the domain if there is one.
        return result == null ? null : new ManualCredential(result.LoginName, result.Password) { By = result.By };
    }

    /// <summary>
    /// Reads the key file for this one sign-in. The passphrase comes from the pinned Passbolt entry or a prompt; neither it
    /// nor the key is kept.
    /// </summary>
    private async Task<ManualCredential?> OpenKeyAsync(SshConnection connection, Action<string> status, CancellationToken ct, bool quiet)
    {
        string path = connection.KeyFile!;
        string? username = NullIfEmpty(connection.Username);
        bool pinned = Guid.TryParse(connection.KeyPassphraseResourceId, out _);
        int generation = _cache.Generation;
        var key = await Task.Run(() => Ssh.SshKeyFile.Open(path, null), ct);
        bool open = key != null, typedName = false;
        bool Stopped() => _cache.Generation != generation || ct.IsCancellationRequested; // locked: no prompt after that
        try
        {
            if (Stopped()) return Cancelled();
            if (pinned && (key == null || username == null))
            {
                var stored = await FromPassbolt(connection.KeyPassphraseResourceId!, username, null, "Passbolt", status, ct, quiet);
                using var passphrase = stored.Password;
                username ??= stored.LoginName;
                if (Stopped()) return Cancelled();
                key ??= await Task.Run(() => Ssh.SshKeyFile.Open(path, passphrase), ct);
                if (Stopped()) return Cancelled();
            }
            string target = Describe(connection.Name, connection.Host, connection.Port);
            if (username == null)
            {
                AskOnlyIfAllowed(quiet);
                username = NullIfEmpty(_dialogs.Input("Sign in", $"Username for {target}:", ""))?.Trim();
                typedName = true;
                if (username == null || Stopped()) return Cancelled();
            }
            if (key == null)
            {
                AskOnlyIfAllowed(quiet);
                using var typed = _dialogs.PromptPassphrase("SSH key",
                    $"Passphrase of the key file {System.IO.Path.GetFileName(path)}, to sign in to {target}. Not saved.");
                if (typed == null || Stopped()) return Cancelled();
                key = await Task.Run(() => Ssh.SshKeyFile.Open(path, typed), ct);
            }
            if (key == null) throw new Ssh.SshKeyException("The key file could not be opened.");
            return new ManualCredential(username, new SecretValue("")) { Key = key, KeyIsUnprotected = open, By = new SignedIn($"{username}\n{path}", $"{username} (key file)", typedName) };
        }
        catch
        {
            key?.Dispose();
            throw;
        }

        ManualCredential? Cancelled()
        {
            key?.Dispose();
            return null;
        }
    }

    private async Task<SignInResult?> ResolveSshAsync(SshConnection connection, Action<string> status, CancellationToken ct, bool quiet)
    {
        SignInResult? result;
        if (connection.AskForCredentials)
            result = Prompt(Describe(connection.Name, connection.Host, connection.Port), connection.Username, null, quiet, allowDomain: false);
        else if (Guid.TryParse(connection.PassboltResourceId, out _))
            result = await FromPassbolt(connection.PassboltResourceId!, NullIfEmpty(connection.Username), null, "Passbolt", status, ct, quiet);
        else
        {
            var outcome = await FindMatchAsync(connection.Id, "ssh", connection.Host, connection.Port, connection.Name, status, ct, quiet);
            if (outcome.Cancelled) return null;
            result = outcome.Match is { } match
                ? await FromPassbolt(match.ResourceId, NullIfEmpty(connection.Username) ?? NullIfEmpty(match.Username), null, $"Passbolt: {match.Name}", status, ct, quiet)
                : Prompt(Describe(connection.Name, connection.Host, connection.Port), connection.Username, null, quiet, allowDomain: false);
        }
        return result;
    }

    /// <summary>Call when the server rejected the sign-in so a typed password is asked for again.</summary>
    public void ReportFailedSignIn(SignInResult result, Guid connectionId)
    {
        if (result.AccountId is { } id) _cache.Forget(id);
        _cache.ForgetChosenResource(connectionId);
    }

    /// <summary>
    /// Searches Passbolt for the connection. A single confident match (URL for this protocol, host and
    /// port, or a name equal to the host) is used directly. Weaker or tied matches ask the user, once per
    /// unlocked session. <see cref="MatchOutcome.Cancelled"/> means the user stopped the connection.
    /// </summary>
    public async Task<MatchOutcome> FindMatchAsync(Guid connectionId, string protocol, string host, int port, string? name,
        Action<string> status, CancellationToken ct, bool quiet = false, Action? usesPassbolt = null)
    {
        if (!PassboltConfigured) return MatchOutcome.None;
        status("Unlocking Passbolt...");
        int unlockGeneration = _cache.Generation;
        if (!await UnlockAsync(quiet, ct, usesPassbolt))
        {
            // A lock closed the passphrase prompt: stop this attempt instead of falling back.
            return _cache.Generation != unlockGeneration ? MatchOutcome.Cancel : MatchOutcome.None;
        }
        status($"Searching Passbolt for {host}...");
        var search = await _passbolt.SearchAsync(host, name, protocol, port, ct);
        // An entry that holds a key's passphrase is never a password for a server, whatever its URL says.
        var passphrases = FolderDefaults.PassphraseEntries(_config);
        search = search with { Matches = search.Matches.Where(m => !passphrases.Contains(m.ResourceId)).ToList() };
        var best = search.Best;
        if (best.Count == 0) return MatchOutcome.None;
        if (best.Count == 1 && best[0].Confident) return new MatchOutcome(best[0], false);
        string target = $"{protocol}://{ResourceMatcher.NormalizeHost(host)}:{port}";
        if (_cache.ChosenResource(connectionId, target) is { } chosen && search.Matches.FirstOrDefault(m => m.ResourceId == chosen) is { } known)
            return new MatchOutcome(known, false);
        string message = best.Count == 1
            ? $"The closest Passbolt entry for {target} is not a sure match. Use it only if it is the right account."
            : $"Several Passbolt entries match {target}. Pick the one to use until RDP Hero locks. Its password is sent to that server.";
        AskOnlyIfAllowed(quiet);
        int generation = _cache.Generation;
        var picked = _dialogs.PickPassboltEntry($"Sign in to {name ?? host}", message, search.Matches, out bool cancelled);
        if (cancelled || _cache.Generation != generation) return MatchOutcome.Cancel; // a lock while it was open stops too
        if (picked == null) return MatchOutcome.None;
        _cache.SetChosenResource(connectionId, target, picked.ResourceId);
        return new MatchOutcome(picked, false);
    }

    private async Task<SignInResult> FromPassbolt(string resourceId, string? username, string? domain, string source,
        Action<string> status, CancellationToken ct, bool quiet, Action? usesPassbolt = null)
    {
        status("Unlocking Passbolt...");
        if (!await UnlockAsync(quiet, ct, usesPassbolt)) throw new InvalidOperationException("Passbolt is locked.");
        status("Fetching credential from Passbolt...");
        var credential = await _passbolt.GetCredentialAsync(resourceId, ct, username);
        // "LAB\labadmin" in Passbolt: send user and domain separately; a bare name takes the connection's domain.
        var (user, userDomain) = SplitLogin(credential.Username, domain);
        return new SignInResult(user, userDomain, credential.Password, source, ResourceId: CanonicalId(resourceId));
    }

    /// <summary>
    /// A saved account as it was when its sign-in began. Accounts can be edited, replaced or removed while a question, a notice or a
    /// prompt about them is open. What the user saw there is what is sent, so nothing after the first look reads the account again.
    /// </summary>
    private sealed record AccountSnapshot(Guid Id, string Username, string? Domain, string? PassboltResourceId, string LoginName, string DisplayName,
        string Fingerprint);

    private static AccountSnapshot Snapshot(CredentialAccount account) => new(account.Id, account.Username, account.Domain, account.PassboltResourceId,
        account.LoginName, account.DisplayName, AccountFingerprint(account));

    /// <summary>The typed password in memory belongs to what the account is now.</summary>
    private bool IsCurrent(AccountSnapshot account) =>
        _config.FindAccount(account.Id) is { } now && AccountFingerprint(now) == account.Fingerprint;

    private async Task<SignInResult?> FromAccount(AccountSnapshot account, Action<string> status, CancellationToken ct, bool quiet,
        Action? usesPassbolt)
    {
        if (Guid.TryParse(account.PassboltResourceId, out _))
        {
            var result = await FromPassbolt(account.PassboltResourceId!, account.Username, account.Domain,
                account.DisplayName, status, ct, quiet, usesPassbolt);
            return result;
        }
        if (IsCurrent(account) && _cache.TryGetPassword(account.Id) is { } cached)
            return new SignInResult(account.Username, account.Domain, cached, account.DisplayName, account.Id);
        AskOnlyIfAllowed(quiet);
        int generation = _cache.Generation;
        var typed = _dialogs.PromptCredential("Sign in",
            $"Password for {account.LoginName}. RDP Hero keeps it in memory until it locks.",
            account.LoginName, usernameEditable: false);
        if (typed == null) return null;
        if (LockedDuringPrompt(generation, typed)) return null;
        bool current = IsCurrent(account);
        if (current) _cache.SetPassword(account.Id, typed.Password);
        return new SignInResult(account.Username, account.Domain, typed.Password, account.DisplayName, current ? account.Id : null);
    }

    // The name alone can say anything, above all in an imported list: always show where the password goes.
    private static string Describe(string name, string host, int port) =>
        string.Equals(name, host, StringComparison.OrdinalIgnoreCase) ? $"{host}:{port}" : $"{name} ({host}:{port})";

    private SignInResult? Prompt(string target, string? username, string? domain, bool quiet, bool allowDomain = true)
    {
        AskOnlyIfAllowed(quiet);
        string prefill = string.IsNullOrEmpty(domain) || string.IsNullOrEmpty(username) ? username ?? "" : $"{domain}\\{username}";
        int generation = _cache.Generation;
        string added = allowDomain && !string.IsNullOrWhiteSpace(domain) ? $" A username without a domain is sent as {domain}\\username." : "";
        var typed = _dialogs.PromptCredential("Sign in", $"Credentials for {target}. Not saved.{added}", prefill, usernameEditable: true);
        if (typed == null || LockedDuringPrompt(generation, typed)) return null;
        var (user, typedDomain) = allowDomain ? SplitLogin(typed.Username, domain) : (typed.Username.Trim(), null);
        return new SignInResult(user, typedDomain, typed.Password, "typed credentials", Typed: true);
    }

    // A lock (idle, Windows lock) while the modal prompt was open must win: drop what was typed.
    private bool LockedDuringPrompt(int generation, ManualCredential typed)
    {
        if (_cache.Generation == generation) return false;
        typed.Password.Dispose();
        return true;
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    /// <summary>"CORP\alice" → (alice, CORP); "alice@corp.local" stays a UPN; "alice" keeps the fallback domain.</summary>
    public static (string Username, string? Domain) SplitLogin(string login, string? fallbackDomain)
    {
        login = login.Trim();
        int slash = login.IndexOf('\\');
        if (slash > 0) return (login[(slash + 1)..], login[..slash]);
        if (login.Contains('@')) return (login, null);
        return (login, string.IsNullOrWhiteSpace(fallbackDomain) ? null : fallbackDomain);
    }
}
