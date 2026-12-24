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
    private TaskCompletionSource<bool>? _asking;

    /// <summary>
    /// The keys are worth more than one password: they open every entry the account can see. So they are only loaded into a
    /// process without its full protection when the user wants that.
    /// </summary>
    private async Task<bool> MayUnlockAsync(CancellationToken untilLocked)
    {
        if (ProtectionProblem == null || _riskAccepted) return true;
        // Other tabs go on while the question is open: one question, one answer for all of them.
        if (_asking is { } open) return await open.Task;
        var asking = _asking = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool yes = false;
        try
        {
            yes = _dialogs.Confirm("Unlock Passbolt with less protection?",
                $"{ProtectionProblem}\n\nUnlock Passbolt anyway? RDP Hero asks once until you close it.") && !untilLocked.IsCancellationRequested;
            if (yes) _riskAccepted = true;
            return yes;
        }
        finally
        {
            _asking = null;
            asking.SetResult(yes);
        }
    }

    /// <summary>
    /// Ensures Passbolt is ready to serve credentials, guiding the user through
    /// any missing setup step. Returns true when the session is unlocked,
    /// false when setup failed or was cancelled (the reason is logged and shown), or when RDP Hero locked meanwhile:
    /// an answer given across a lock does not count.
    /// </summary>
    public async Task<bool> EnsureReadyAsync(CancellationToken ct = default)
    {
        var untilLocked = _session.UntilLocked;
        void StillWanted()
        {
            ct.ThrowIfCancellationRequested();
            untilLocked.ThrowIfCancellationRequested();
        }
        try
        {
            if (!_session.IsUnlocked && !await MayUnlockAsync(untilLocked)) return false;
            StillWanted();
            EnsureServerUrlConfigured(StillWanted);
            EnsureUserIdConfigured(StillWanted);
            EnsureKeyImported(StillWanted);

            if (!_session.IsUnlocked)
            {
                await _session.UnlockAsync(ct);
                _saveConfig();
            }

            return true;
        }
        catch (OperationCanceledException) when (untilLocked.IsCancellationRequested && !ct.IsCancellationRequested) { return false; }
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