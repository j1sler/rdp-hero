using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RdpHero.Models;
using RdpHero.Services;

namespace RdpHero.ViewModels;

public sealed record Choice<T>(T Value, string Text);

public sealed record HostKeyItem(string Server, string Fingerprint, string Detail);

/// <summary>
/// The settings tab. Every change is applied and saved at once; there is no OK button.
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject, IDisposable
{
    private const string Website = "https://github.com/j1sler/rdp-hero";
    private static readonly string[] KnownFonts =
        ["Cascadia Mono", "Cascadia Code", "Consolas", "Courier New", "JetBrains Mono", "Fira Code", "Lucida Console"];

    private readonly AppServices _services;

    public SettingsViewModel(AppServices services)
    {
        _services = services;
        AutoLockChoices = WithCurrent(AutoLockMinutes,
            [5, 10, 15, 30, 60, 240, 0], m => m == 0 ? "Never" : m % 60 == 0 ? $"{m / 60} h" : $"{m} min");
        FontSizes = WithCurrent(Terminal.FontSize, [10, 11, 12, 13, 14, 15, 16, 18, 20, 24], s => $"{s} px");
        ScrollbackChoices = WithCurrent(Terminal.Scrollback, [1000, 5000, 10_000, 50_000, 100_000], n => string.Create(CultureInfo.InvariantCulture, $"{n:N0} lines"));
        var installed = Fonts.SystemFontFamilies.Select(f => f.Source).ToHashSet(StringComparer.OrdinalIgnoreCase);
        FontChoices = KnownFonts.Where(installed.Contains).Append(Terminal.FontFamily).Distinct().ToList();
        Terminal.PropertyChanged += SaveTerminal;
        _services.Passbolt.StateChanged += Refresh;
        Refresh();
    }

    // A value typed into config.json stays selectable.
    private static IReadOnlyList<Choice<int>> WithCurrent(int current, int[] values, Func<int, string> text) =>
        values.Append(current).Distinct().OrderBy(v => v == 0 ? int.MaxValue : v)
            .Select(v => new Choice<int>(v, text(v))).ToList();

    private void SaveTerminal(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => _services.SaveConfig();

    private void Change(Action apply, [CallerMemberName] string? property = null)
    {
        apply();
        _services.SaveConfig();
        OnPropertyChanged(property);
    }

    // ------------------------------------------------------------- security

    private UiSettings Ui => _services.Config.Ui;

    public IReadOnlyList<Choice<int>> AutoLockChoices { get; }

    public int AutoLockMinutes { get => Ui.AutoLockMinutes; set => Change(() => Ui.AutoLockMinutes = value); }

    public IReadOnlyList<Choice<PassboltLock>> PassboltLockChoices { get; } =
    [
        new(PassboltLock.WithEverything, "With the rest"),
        new(PassboltLock.AfterFiveMinutes, "After 5 min"),
        new(PassboltLock.AfterOneMinute, "After 1 min"),
        new(PassboltLock.AfterEachConnection, "After each connection"),
    ];

    public PassboltLock PassboltLock { get => Ui.PassboltLock; set => Change(() => Ui.PassboltLock = value); }

    public bool LockOnMinimize { get => Ui.LockOnMinimize; set => Change(() => Ui.LockOnMinimize = value); }

    public bool ConfirmClose { get => Ui.ConfirmClose; set => Change(() => Ui.ConfirmClose = value); }

    public bool AutoReconnect { get => Ui.AutoReconnect; set => Change(() => Ui.AutoReconnect = value); }

    public bool ShowRecent
    {
        get => Ui.ShowRecent;
        set
        {
            Change(() =>
            {
                Ui.ShowRecent = value;
                if (!value) Ui.RecentConnections.Clear();
            });
            ShowRecentChanged?.Invoke();
        }
    }

    public Action? ShowRecentChanged { get; init; }

    [RelayCommand]
    private void ManageAccounts()
    {
        _services.Dialogs.ManageAccounts(_services.Config);
        _services.SaveConfig();
        Refresh();
    }

    public string AccountsSummary
    {
        get
        {
            int count = _services.Config.Accounts.Count;
            var standard = _services.Config.FindAccount(_services.Config.DefaultAccountId);
            return (count switch { 0 => "None saved.", 1 => "1 account.", _ => $"{count} accounts." }) +
                (standard == null ? "" : $" Default: {standard.DisplayName}.") + " Passwords are never saved.";
        }
    }

    public string ApprovedServersSummary => _services.Config.DefaultAccountServers.Count switch
    {
        0 => "None yet. RDP Hero asks before it uses the default account on a new server.",
        1 => "1 server. After forgetting it, RDP Hero asks again.",
        var n => $"{n} servers. After forgetting them, RDP Hero asks again for each one.",
    };

    private bool HasApprovedServers => _services.Config.DefaultAccountServers.Count > 0;

    [RelayCommand(CanExecute = nameof(HasApprovedServers))]
    private void ForgetApprovedServers()
    {
        _services.Config.DefaultAccountServers.Clear();
        _services.SaveConfig();
        Refresh();
    }

    // ------------------------------------------------------------- SSH host keys

    public ObservableCollection<HostKeyItem> HostKeys { get; } = new();

    public string HostKeysNote { get; private set; } = "";

    [RelayCommand]
    private void RemoveHostKey(HostKeyItem? item)
    {
        if (item == null || !_services.Dialogs.Confirm("Remove SSH host key",
            $"Remove the saved key of {item.Server}?\n\nThe next connection shows the server's key and asks whether to trust it. " +
            "Only do this if you know why the key changed, for example because the server was reinstalled.")) return;
        try { _services.HostKeys.Remove(item.Server, item.Fingerprint); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _services.Log.Error("Removing an SSH host key failed", ex);
            _services.Dialogs.Notice("SSH host keys", "The key could not be removed. " + ex.Message);
        }
        Refresh();
    }

    // ------------------------------------------------------------- RDP certificates

    public ObservableCollection<HostKeyItem> RdpCertificates { get; } = new();

    public bool HasRdpCertificates => RdpCertificates.Count > 0;

    [RelayCommand]
    private void RemoveRdpCertificate(HostKeyItem? item)
    {
        if (item == null) return;
        _services.Config.AcceptedRdpCertificates.Remove(item.Server);
        _services.SaveConfig();
        Refresh();
    }

    // ------------------------------------------------------------- Passbolt

    private PassboltSettings Passbolt => _services.Config.Passbolt;

    /// <summary>Any part of the setup exists, even one that was cancelled halfway.</summary>
    public bool HasPassboltSetup => _services.KeyStore.Exists || Passbolt.KeyImported ||
        !string.IsNullOrEmpty(Passbolt.ServerUrl) || !string.IsNullOrEmpty(Passbolt.UserId);

    private bool PassboltComplete => _services.Login.PassboltConfigured && _services.KeyStore.Exists;

    public string PassboltState => _services.Passbolt.IsUnlocked ? "Connected and unlocked"
        : PassboltComplete ? "Set up, locked"
        : HasPassboltSetup ? "Setup not finished" : "Not set up";

    public string PassboltServer => string.IsNullOrEmpty(Passbolt.ServerUrl)
        ? "Fetches passwords from your Passbolt server when you connect." : Passbolt.ServerUrl;

    public string PassboltFingerprint => string.IsNullOrEmpty(Passbolt.PinnedServerKeyFingerprint)
        ? "Not trusted yet: you confirm it on the first unlock."
        : string.Join(' ', Passbolt.PinnedServerKeyFingerprint.ToUpperInvariant().Chunk(4).Select(c => new string(c)));

    public string PassboltAction => _services.Passbolt.IsUnlocked ? "Lock" : PassboltComplete ? "Unlock" : "Set up";

    [RelayCommand]
    private async Task TogglePassbolt()
    {
        if (_services.Passbolt.IsUnlocked) _services.LockAll();
        else
        {
            try { await _services.Bootstrap.EnsureReadyAsync(); }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _services.Log.Error("Unlock failed", ex);
                _services.Dialogs.Notice("Passbolt", "Unlock failed. Check the key and server settings.");
            }
        }
        Refresh();
    }

    [RelayCommand(CanExecute = nameof(HasPassboltSetup))]
    private void RemovePassbolt()
    {
        if (!_services.Dialogs.Confirm("Remove Passbolt from this PC",
            "This locks RDP Hero, deletes the protected copy of your private key and forgets the server, your user id and " +
            "the trusted server key.\n\nNothing changes on the Passbolt server. You need your private key file to set it up again.")) return;
        try { _services.RemovePassbolt(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _services.Log.Error("Removing Passbolt failed", ex);
            _services.Dialogs.Notice("Passbolt", "The private key file could not be deleted, so nothing was removed.");
        }
        Refresh();
    }

    // ------------------------------------------------------------- sessions

    private RdpDefaults Rdp => _services.Config.RdpDefaults;

    public bool RdpClipboard { get => Rdp.RedirectClipboard; set => Change(() => Rdp.RedirectClipboard = value); }

    public bool RdpPrinters { get => Rdp.RedirectPrinters; set => Change(() => Rdp.RedirectPrinters = value); }

    public bool RdpDrives { get => Rdp.RedirectDrives; set => Change(() => Rdp.RedirectDrives = value); }

    public bool RdpMultiMonitor { get => Rdp.MultiMonitor; set => Change(() => Rdp.MultiMonitor = value); }

    public TerminalSettings Terminal => _services.Config.Terminal;

    public IReadOnlyList<string> FontChoices { get; }

    public IReadOnlyList<Choice<int>> FontSizes { get; }

    public IReadOnlyList<Choice<int>> ScrollbackChoices { get; }

    // ------------------------------------------------------------- connections

    /// <summary>Commands of the main window, which owns the connection tree.</summary>
    public System.Windows.Input.ICommand? ImportCommand { get; init; }

    public System.Windows.Input.ICommand? ExportCommand { get; init; }

    // ------------------------------------------------------------- about

    public string VersionText { get; } = "Version " + (typeof(SettingsViewModel).Assembly.GetName().Version?.ToString(3) ?? "unknown");

    [RelayCommand]
    private void OpenConfigFolder() => Open(_services.ConfigService.ConfigDirectory, folder: true);

    [RelayCommand]
    private void OpenLogFolder() => Open(_services.Log.LogDirectory, folder: true);

    [RelayCommand]
    private void OpenWebsite() => Open(Website, folder: false);

    private void Open(string target, bool folder)
    {
        try
        {
            if (folder) Directory.CreateDirectory(target);
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex)
        {
            _services.Log.Error("Opening a folder or link failed", ex);
            _services.Dialogs.Notice("Settings", $"Could not open {target}");
        }
    }

    /// <summary>Reloads everything other parts of the app, or another RDP Hero, may have changed.</summary>
    public void Refresh()
    {
        HostKeys.Clear();
        try
        {
            foreach (var (server, key) in _services.HostKeys.List())
                HostKeys.Add(new HostKeyItem(server, key.Fingerprint, $"{key.KeyName}, trusted {key.AddedUtc.ToLocalTime():yyyy-MM-dd}"));
            HostKeysNote = HostKeys.Count == 0 ? "No server trusted yet." : "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { HostKeysNote = ex.Message; }
        RdpCertificates.Clear();
        foreach (var (server, fingerprint) in _services.Config.AcceptedRdpCertificates.OrderBy(c => c.Key, StringComparer.Ordinal))
            RdpCertificates.Add(new HostKeyItem(server, fingerprint, "Certificate accepted, but not verified by Windows"));
        OnPropertyChanged(string.Empty); // every property
        ForgetApprovedServersCommand.NotifyCanExecuteChanged();
        RemovePassboltCommand.NotifyCanExecuteChanged();
    }

    public void Dispose()
    {
        Terminal.PropertyChanged -= SaveTerminal;
        _services.Passbolt.StateChanged -= Refresh;
    }
}
