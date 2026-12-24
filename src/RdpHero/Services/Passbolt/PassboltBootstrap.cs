using System.IO;
using RdpHero.Models;
using RdpHero.Services;

namespace RdpHero.Services.Passbolt;

/// <summary>
/// First-run guide for the Passbolt integration: makes sure a server URL and
/// user id are configured, the private key file has been imported (DPAPI
/// protected) and the session is unlocked. All interaction happens through
/// <see cref="IDialogService"/> so the flow stays UI-agnostic.
/// </summary>
public sealed class PassboltBootstrap
{
    private readonly AppConfig _config;
    private readonly PassboltSession _session;
    private readonly LogService _log;
    private readonly IDialogService _dialogs;
    private readonly Action _saveConfig;
    private readonly DpapiKeyStore _keyStore;

    public PassboltBootstrap(
        AppConfig config,
        PassboltSession session,
        LogService log,
        IDialogService dialogs,
        Action saveConfig,
        DpapiKeyStore? keyStore = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _dialogs = dialogs ?? throw new ArgumentNullException(nameof(dialogs));
        _saveConfig = saveConfig ?? throw new ArgumentNullException(nameof(saveConfig));
        _keyStore = keyStore ?? new DpapiKeyStore();
    }

    /// <summary>What other programs could get at, or null. Then unlocking takes a Yes, once until RDP Hero closes.</summary>
    internal string? ProtectionProblem { get; set; } = ProcessProtection.Describe(ProcessProtection.Gaps);

    private bool _riskAccepted;

    /// <summary>
    /// The keys are worth more than one password: they open every entry the account can see. So they are only loaded into a
    /// process without its full protection when the user wants that.
    /// </summary>
    private bool MayUnlock(Action stillWanted)
    {
        if (ProtectionProblem == null || _riskAccepted) return true;
        bool yes = _dialogs.Confirm("Unlock Passbolt with less protection?",
            $"{ProtectionProblem}\n\nUnlock Passbolt anyway? RDP Hero asks once until you close it.");
        stillWanted();
        return _riskAccepted = yes;
    }

    // The unlock under way. Its result is null when only that caller gave up. Never faulted or cancelled.
    private (Task<bool?> Result, CancellationToken UntilLocked)? _running;

    /// <summary>
    /// Ensures Passbolt is ready to serve credentials, guiding the user through
    /// any missing setup step. Returns true when the session is unlocked,
    /// false when setup failed or was cancelled (the reason is logged and shown), or when RDP Hero locked meanwhile:
    /// an answer given across a lock does not count.
    ///
    /// One at a time: other tabs go on while a question is open, and they wait for its result instead of asking the same again.
    /// UI thread only.
    /// </summary>
    public async Task<bool> EnsureReadyAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var untilLocked = _session.UntilLocked;
        while (!_session.IsUnlocked && _running is { } running)
        {
            bool? result;
            using (var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct, untilLocked))
            {
                try { result = await running.Result.WaitAsync(waiting.Token); }
                // Not until someone closes the other one's window: this attempt is over now.
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
            }
            if (untilLocked.IsCancellationRequested) return false;
            // From before the last lock, it says nothing about this attempt.
            if (result is { } known && running.UntilLocked == untilLocked) return known;
        }
        if (_session.IsUnlocked) return true;

        var done = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _running = (done.Task, untilLocked);
        bool? ready = false;
        try
        {
            bool unlocked = await SetUpAndUnlockAsync(untilLocked, ct);
            ready = unlocked;
            return unlocked;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            ready = null;
            throw;
        }
        finally
        {
            _running = null;
            done.SetResult(ready);
        }
    }

    private async Task<bool> SetUpAndUnlockAsync(CancellationToken untilLocked, CancellationToken ct)
    {
        // Most callers pass no token, so only this notices a lock. The unlock gets it too: on its own it would belong to the time
        // after a lock that came before it.
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct, untilLocked);
        var wanted = attempt.Token;
        void StillWanted() => wanted.ThrowIfCancellationRequested(); // after everything that waits for the user
        try
        {
            if (!MayUnlock(StillWanted)) return false;
            EnsureServerUrlConfigured(StillWanted);
            StillWanted(); // saving shows a notice when it fails
            EnsureUserIdConfigured(StillWanted);
            StillWanted();
            EnsureKeyImported(StillWanted);
            await _session.UnlockAsync(wanted);
            _saveConfig(); // the server key the user confirmed
            StillWanted();
            return true;
        }
        // A closed passphrase prompt counts as cancelled by the user, but here it was the lock or the caller.
        catch (Exception ex) when (wanted.IsCancellationRequested && ex is OperationCanceledException or PassboltException)
        {
            ct.ThrowIfCancellationRequested();
            return false;
        }
        catch (PassboltException ex)
        {
            _log.Error("Passbolt setup failed", ex);
            _dialogs.Notice("Passbolt", ex.Message);
            return false;
        }
    }

    private void EnsureServerUrlConfigured(Action stillWanted)
    {
        while (!IsValidServerUrl(_config.Passbolt.ServerUrl ?? ""))
        {
            string? input = _dialogs.Input(
                "Passbolt server",
                "Server URL (e.g. https://passbolt.example.com):",
                string.Empty);
            stillWanted();
            if (input == null)
            {
                throw new PassboltException("Passbolt setup was cancelled.");
            }

            input = input.Trim();
            if (!IsValidServerUrl(input))
            {
                _dialogs.Notice("Passbolt", "Please enter a valid HTTPS URL, e.g. https://passbolt.example.com");
                stillWanted();
                continue;
            }

            _config.Passbolt.ServerUrl = input;
            _saveConfig();
            _log.Info("Passbolt server URL configured.");
        }
    }

    private void EnsureUserIdConfigured(Action stillWanted)
    {
        while (!Guid.TryParse(_config.Passbolt.UserId, out _))
        {
            string? input = _dialogs.Input(
                "Passbolt user id",
                "User id (UUID) of your Passbolt account.\n" +
                "Find it in the Passbolt web app under your profile / account settings.",
                string.Empty);
            stillWanted();
            if (input == null)
            {
                throw new PassboltException("Passbolt setup was cancelled.");
            }

            input = input.Trim();
            if (!Guid.TryParse(input, out _))
            {
                _dialogs.Notice("Passbolt", "Enter your Passbolt user UUID.");
                stillWanted();
                continue;
            }

            _config.Passbolt.UserId = input;
            _saveConfig();
            _log.Info("Passbolt user id configured.");
        }
    }

    private void EnsureKeyImported(Action stillWanted)
    {
        if (_keyStore.Exists && _config.Passbolt.KeyImported)
        {
            return;
        }

        _dialogs.Notice(
            "Passbolt private key",
            "RdpHero needs your Passbolt private key to fetch credentials.\n\n" +
            "Export it from the Passbolt web app (My Profile → Private Key) and select the file here. " +
            "The key is protected with Windows DPAPI and never leaves this user account in plaintext.");
        stillWanted();

        while (true)
        {
            string? path = _dialogs.PickFile(
                "Select your Passbolt private key file",
                "OpenPGP secret keys (*.asc;*.pgp;*.gpg)|*.asc;*.pgp;*.gpg|All files (*.*)|*.*");
            stillWanted(); // before the key is read
            if (path == null)
            {
                throw new PassboltException("Passbolt key import was cancelled.");
            }

            string armored;
            try
            {
                armored = File.ReadAllText(path);
                PgpHelper.ParseSecretKeyRing(armored); // validate before storing
            }
            catch (Exception ex) when (ex is PgpHelperException or IOException or UnauthorizedAccessException)
            {
                _log.Error("Could not import the private key", ex);
                _dialogs.Notice(
                    "Passbolt private key",
                    "That file could not be read or is not a valid OpenPGP secret key.\n\nPlease try again.");
                stillWanted();
                continue;
            }

            using var material = new SecretValue(armored);
            _keyStore.Save(material);
            _config.Passbolt.KeyImported = true;
            _saveConfig();
            _log.Info("Passbolt private key imported and protected with DPAPI.");
            return;
        }
    }

    internal static bool IsValidServerUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) &&
        uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0 &&
        uri.Query.Length == 0 && uri.Fragment.Length == 0;
}