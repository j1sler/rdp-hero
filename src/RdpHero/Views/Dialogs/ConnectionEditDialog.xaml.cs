using System;
using System.IO.Ports;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using RdpHero.Models;
using RdpHero.Services;
using RdpHero.Services.Passbolt;

namespace RdpHero.Views.Dialogs;

public partial class ConnectionEditDialog : Window
{
    private static readonly int[] CommonBaudRates =
    [
        300, 1200, 2400, 4800, 9600, 14400, 19200, 38400, 57600,
        115200, 128000, 230400, 256000, 460800, 921600,
    ];

    /// <summary>One entry of the "Sign in as" list.</summary>
    private sealed record SignInOption(RdpSignIn Mode, Guid? AccountId, string Text);

    private readonly ConnectionNode _original;
    private readonly ConnectionNode _edited;
    private readonly AppServices? _services;
    private readonly AppConfig _config;

    public ConnectionNode? EditedNode { get; private set; }

    public ConnectionEditDialog(ConnectionNode original, AppServices? services = null)
    {
        InitializeComponent();
        _original = original;
        _edited = NodeCloner.Clone(original);
        _services = services;
        _config = services?.Config ?? new AppConfig();

        Title = original is FolderNode ? "Edit folder" : $"Edit {original.KindLabel} connection";

        switch (_edited)
        {
            case FolderNode:
                Title = "Edit folder";
                RdpPanel.Visibility = Visibility.Collapsed;
                SshPanel.Visibility = Visibility.Collapsed;
                SerialPanel.Visibility = Visibility.Collapsed;
                break;
            case RdpConnection rdp:
                RdpPanel.Visibility = Visibility.Visible;
                PopulateRdp(rdp);
                break;
            case SshConnection ssh:
                SshPanel.Visibility = Visibility.Visible;
                PopulateSsh(ssh);
                break;
            case SerialConnection serial:
                SerialPanel.Visibility = Visibility.Visible;
                PopulateSerial(serial);
                break;
        }

        NameBox.Text = _edited.Name;
        Loaded += (_, _) => { NameBox.Focus(); NameBox.SelectAll(); };
        SetUpSuggestions();
    }

    // ------------------------------------------------------- Passbolt servers

    private IReadOnlyList<ServerSuggestion> _suggestions = [];
    private bool _suggestionsLoaded;
    private bool _applyingSuggestion;
    private string _suggestNote = "";

    private string? SuggestProtocol => _edited switch { RdpConnection => "rdp", SshConnection => "ssh", _ => null };

    /// <summary>New RDP/SSH connections only: offer the servers stored in Passbolt as starting points.</summary>
    private void SetUpSuggestions()
    {
        bool isNew = _edited switch
        {
            RdpConnection rdp => string.IsNullOrWhiteSpace(rdp.Host),
            SshConnection ssh => string.IsNullOrWhiteSpace(ssh.Host),
            _ => false,
        };
        if (!isNew || _services?.Login.PassboltConfigured != true) return;
        SuggestPanel.Visibility = Visibility.Visible;
        NameBox.TextChanged += (_, _) => UpdateSuggestions();
        RdpHostBox.TextChanged += (_, _) => UpdateSuggestions();
        SshHostBox.TextChanged += (_, _) => UpdateSuggestions();
        if (_services.Passbolt.IsUnlocked)
        {
            Loaded += async (_, _) => await LoadSuggestionsAsync();
        }
        else
        {
            // Never pop a passphrase prompt just because the dialog opened.
            SuggestUnlockButton.Visibility = Visibility.Visible;
            SuggestHint.Text = "Passbolt is locked.";
        }
    }

    private async void SuggestUnlock_Click(object sender, RoutedEventArgs e)
    {
        SuggestUnlockButton.IsEnabled = false;
        try
        {
            if (!await _services!.Bootstrap.EnsureReadyAsync()) return;
            SuggestUnlockButton.Visibility = Visibility.Collapsed;
            await LoadSuggestionsAsync();
        }
        finally { SuggestUnlockButton.IsEnabled = true; }
    }

    private async Task LoadSuggestionsAsync()
    {
        SuggestHint.Text = "Looking for servers in Passbolt...";
        try
        {
            var listing = await _services!.Passbolt.ListEntriesAsync();
            if (!IsLoaded) return; // dialog closed meanwhile
            _suggestions = ServerSuggestions.From(listing.Entries, SuggestProtocol!, ExistingHosts());
            _suggestNote = listing.UnreadableCount > 0
                ? $" {listing.UnreadableCount} entries use shared encrypted metadata and are not listed yet."
                : "";
            _suggestionsLoaded = true;
            UpdateSuggestions();
        }
        catch (Exception ex)
        {
            _services!.Log.Error("Loading Passbolt servers failed", ex);
            SuggestHint.Text = "Could not load servers from Passbolt. Check that it is unlocked and reachable.";
        }
    }

    private void UpdateSuggestions()
    {
        if (_applyingSuggestion || !_suggestionsLoaded) return;
        if (_suggestions.Count == 0)
        {
            SuggestList.Visibility = Visibility.Collapsed;
            SuggestHint.Text = $"No {SuggestProtocol?.ToUpperInvariant()} servers in Passbolt that are not already in your list.{_suggestNote}";
            return;
        }
        string host = _edited is SshConnection ? SshHostBox.Text : RdpHostBox.Text;
        string? name = NameBox.Text == _original.Name ? null : NameBox.Text; // the default name filters nothing
        var shown = ServerSuggestions.Filter(_suggestions, name, host).Take(50).ToList();
        SuggestList.ItemsSource = shown;
        SuggestList.Visibility = shown.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SuggestHint.Text = (shown.Count > 0
            ? $"{_suggestions.Count} servers found. Click one to fill in this connection; typing in Name or Host narrows the list."
            : "No Passbolt server matches what you typed.") + _suggestNote;
    }

    private void SuggestList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SuggestList.SelectedItem is not ServerSuggestion s) return;
        _applyingSuggestion = true;
        try
        {
            NameBox.Text = s.Name;
            if (_edited is RdpConnection)
            {
                RdpHostBox.Text = s.Host;
                RdpPortBox.Text = s.Port.ToString();
                // A URL for this exact service: Automatic finds it by itself. Otherwise pin the entry.
                if (s.Verified) FillSignInOptions(RdpSignIn.Automatic, null);
                else
                {
                    RdpPassboltBox.Text = s.ResourceId;
                    FillSignInOptions(RdpSignIn.Passbolt, null);
                }
            }
            else
            {
                SshHostBox.Text = s.Host;
                SshPortBox.Text = s.Port.ToString();
                SshPassboltBox.Text = s.Verified ? "" : s.ResourceId;
                SshAskCheck.IsChecked = false;
            }
        }
        finally { _applyingSuggestion = false; }
        bool noDomain = _edited is RdpConnection && !string.IsNullOrEmpty(s.Username) &&
                        !s.Username.Contains('\\') && !s.Username.Contains('@');
        SuggestHint.Text = (s.Verified
                ? $"Filled in from \"{s.Name}\". Sign-in is Automatic: its URL matches this server."
                : $"Filled in from \"{s.Name}\". Its URL does not name the service, so the entry is pinned.")
            + (noDomain ? $" Its username \"{s.Username}\" has no domain: set the domain below." : "");
    }

    private IEnumerable<string> ExistingHosts()
    {
        IEnumerable<ConnectionNode> Flatten(IEnumerable<ConnectionNode> nodes) =>
            nodes.SelectMany(n => n is FolderNode f ? Flatten(f.Children) : [n]);
        return Flatten(_config.Connections).Select(n => n switch
        {
            RdpConnection r => r.Host,
            SshConnection h => h.Host,
            _ => "",
        });
    }

    public static ConnectionNode? Show(Window owner, ConnectionNode original, AppServices? services = null)
    {
        var dialog = new ConnectionEditDialog(original, services) { Owner = owner };
        dialog.ShowDialog();
        return dialog.EditedNode;
    }

    // ------------------------------------------------------------------ RDP

    private void PopulateRdp(RdpConnection rdp)
    {
        RdpHostBox.Text = rdp.Host;
        RdpPortBox.Text = rdp.Port.ToString();
        RdpUsernameBox.Text = rdp.Username ?? "";
        RdpDomainBox.Text = rdp.Domain ?? "";
        RdpPassboltBox.Text = rdp.PassboltResourceId ?? "";
        RdpClipboardCheck.IsChecked = rdp.RedirectClipboard;
        RdpPrintersCheck.IsChecked = rdp.RedirectPrinters;
        RdpDrivesCheck.IsChecked = rdp.RedirectDrives;
        RdpMultiMonitorCheck.IsChecked = rdp.MultiMonitor;
        FillSignInOptions(rdp.SignIn, rdp.AccountId);
    }

    private void FillSignInOptions(RdpSignIn mode, Guid? accountId)
    {
        var defaultAccount = _config.FindAccount(_config.DefaultAccountId);
        var options = new List<SignInOption>
        {
            new(RdpSignIn.Automatic, null, defaultAccount == null
                ? "Automatic"
                : $"Automatic (default: {defaultAccount.DisplayName})"),
        };
        options.AddRange(_config.Accounts.Select(a => new SignInOption(RdpSignIn.Account, a.Id, a.DisplayName)));
        options.Add(new(RdpSignIn.Passbolt, null, "Passbolt entry (fixed ID)"));
        options.Add(new(RdpSignIn.Ask, null, "Ask every time"));
        options.Add(new(RdpSignIn.RemoteCredentialGuard, null, "Current Windows user (Remote Credential Guard)"));
        options.Add(new(RdpSignIn.RestrictedAdmin, null, "Current Windows user (Restricted Admin)"));
        RdpSignInBox.ItemsSource = options;
        RdpSignInBox.SelectedItem =
            options.FirstOrDefault(o => o.Mode == mode && (mode != RdpSignIn.Account || o.AccountId == accountId))
            ?? options[0];
        UpdateSignIn();
    }

    private SignInOption SelectedSignIn => (SignInOption)RdpSignInBox.SelectedItem;

    private void RdpSignIn_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (RdpSignInBox.SelectedItem != null) UpdateSignIn();
    }

    private void UpdateSignIn()
    {
        var option = SelectedSignIn;
        bool passboltReady = _services?.Login.PassboltConfigured == true;
        var account = _config.FindAccount(option.AccountId);
        var defaultAccount = _config.FindAccount(_config.DefaultAccountId);
        string fallback = defaultAccount != null
            ? $"the default account {defaultAccount.LoginName}"
            : "asking for a username and password";
        RdpSignInHint.Text = option.Mode switch
        {
            RdpSignIn.Automatic when passboltReady =>
                $"Uses the Passbolt entry whose URL or name matches the host. If none matches, falls back to {fallback}" +
                (defaultAccount != null ? " after asking once per server." : "."),
            RdpSignIn.Automatic => defaultAccount != null
                ? $"Signs in as {defaultAccount.LoginName} after asking once per server. Set up Passbolt to match entries by host automatically."
                : "Asks for a username and password. Add an account and make it the default to skip the prompt.",
            RdpSignIn.Account when account?.PassboltResourceId != null =>
                "Password comes from this account's Passbolt entry.",
            RdpSignIn.Account =>
                "Password is asked once and kept in memory until RDP Hero locks. It is never saved.",
            RdpSignIn.Passbolt => "Username and domain below override the Passbolt entry when set.",
            RdpSignIn.Ask => "Asks every time. Nothing is saved. Username and domain below prefill the prompt.",
            RdpSignIn.RemoteCredentialGuard =>
                "Uses your Windows sign-in without sending the password. The server must allow Remote Credential Guard.",
            _ => "Uses your Windows sign-in; credentials stay on this PC. The server must allow Restricted Admin mode.",
        };
        RdpPassboltPanel.Visibility = option.Mode == RdpSignIn.Passbolt ? Visibility.Visible : Visibility.Collapsed;
        RdpUserPanel.Visibility = option.Mode is RdpSignIn.Passbolt or RdpSignIn.Ask or RdpSignIn.Automatic
            ? Visibility.Visible : Visibility.Collapsed;
        // Automatic: only the domain, used when a Passbolt username has none (otherwise Windows sends
        // this PC's account domain, e.g. "MicrosoftAccount\user", and the server rejects the sign-in).
        RdpUsernameColumn.Visibility = option.Mode == RdpSignIn.Automatic ? Visibility.Collapsed : Visibility.Visible;
        RdpDomainLabel.Text = option.Mode == RdpSignIn.Automatic ? "Domain for Passbolt usernames without one" : "Domain (optional)";
        RdpFindButton.Visibility = passboltReady && option.Mode is RdpSignIn.Automatic or RdpSignIn.Passbolt
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ManageAccounts_Click(object sender, RoutedEventArgs e)
    {
        var current = SelectedSignIn;
        var picked = AccountsDialog.Show(this, _config, startWithNew: _config.Accounts.Count == 0);
        _services?.SaveConfig();
        bool selectPicked = picked != null && (current.Mode == RdpSignIn.Account || _config.Accounts.Count == 1);
        FillSignInOptions(selectPicked ? RdpSignIn.Account : current.Mode, selectPicked ? picked!.Id : current.AccountId);
    }

    private async void FindPassbolt_Click(object sender, RoutedEventArgs e)
    {
        if (_services == null) return;
        string host = (RdpHostBox.Text ?? "").Trim();
        if (host.Length == 0)
        {
            MessageBox.Show(this, "Enter the host first.", "Passbolt", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        RdpFindButton.IsEnabled = false;
        try
        {
            if (!await _services.Bootstrap.EnsureReadyAsync()) return;
            int.TryParse(RdpPortBox.Text.Trim(), out int port);
            var search = await _services.Passbolt.SearchAsync(host, NameBox.Text.Trim(), "rdp", port > 0 ? port : 3389);
            string? note = search.UnreadableCount > 0
                ? $"{search.UnreadableCount} entries use shared encrypted metadata, which RDP Hero cannot read yet."
                : null;
            if (search.Matches.Count == 0)
            {
                MessageBox.Show(this, $"No Passbolt entry matches {host}." + (note == null ? "" : "\n\n" + note),
                    "Passbolt", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            string message = SelectedSignIn.Mode == RdpSignIn.Automatic && search.Best.Count == 1 && search.Best[0].Confident
                ? $"Automatic sign-in will use \"{search.Best[0].Name}\". Select an entry to pin it to this connection, or close to keep Automatic."
                : "Automatic sign-in will ask which entry to use. Select one to pin it to this connection.";
            var picked = PassboltPickDialog.Show(this, "Passbolt matches", message, search.Matches, out _, note,
                offerFallback: false, cancelText: "Close");
            if (picked == null) return;
            RdpPassboltBox.Text = picked.ResourceId;
            FillSignInOptions(RdpSignIn.Passbolt, null);
        }
        catch (Exception ex)
        {
            _services.Log.Error("Passbolt search failed", ex);
            MessageBox.Show(this, $"Passbolt search failed: {ex.Message}", "Passbolt", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { RdpFindButton.IsEnabled = true; }
    }

    private bool TryApplyRdp(RdpConnection rdp)
    {
        string host = (RdpHostBox.Text ?? "").Trim();
        if (host.Length == 0)
        {
            MessageBox.Show(this, "Host must not be empty.", "Validation", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        if (!int.TryParse((RdpPortBox.Text ?? "").Trim(), out int port) || port is < 1 or > 65535)
        {
            MessageBox.Show(this, "Port must be a number between 1 and 65535.", "Validation", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        var option = SelectedSignIn;
        if (option.Mode == RdpSignIn.Passbolt && !ValidateResource(RdpPassboltBox, required: true)) return false;
        bool keepUser = option.Mode is RdpSignIn.Passbolt or RdpSignIn.Ask;
        bool keepDomain = keepUser || option.Mode == RdpSignIn.Automatic;
        rdp.Host = host;
        rdp.Port = port;
        rdp.Username = keepUser ? EmptyToNull(RdpUsernameBox.Text) : null;
        rdp.Domain = keepDomain ? EmptyToNull(RdpDomainBox.Text) : null;
        rdp.SetSignIn(option.Mode, option.AccountId, EmptyToNull(RdpPassboltBox.Text));
        rdp.RedirectClipboard = RdpClipboardCheck.IsChecked == true;
        rdp.RedirectPrinters = RdpPrintersCheck.IsChecked == true;
        rdp.RedirectDrives = RdpDrivesCheck.IsChecked == true;
        rdp.MultiMonitor = RdpMultiMonitorCheck.IsChecked == true;
        return true;
    }

    // ------------------------------------------------------------------ SSH

    private void PopulateSsh(SshConnection ssh)
    {
        SshHostBox.Text = ssh.Host;
        SshPortBox.Text = ssh.Port.ToString();
        SshUsernameBox.Text = ssh.Username ?? "";
        SshAskCheck.IsChecked = ssh.AskForCredentials;
        SshPassboltBox.Text = ssh.PassboltResourceId ?? "";
    }

    private bool TryApplySsh(SshConnection ssh)
    {
        string host = (SshHostBox.Text ?? "").Trim();
        if (host.Length == 0)
        {
            MessageBox.Show(this, "Host must not be empty.", "Validation", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        if (!int.TryParse((SshPortBox.Text ?? "").Trim(), out int port) || port is < 1 or > 65535)
        {
            MessageBox.Show(this, "Port must be a number between 1 and 65535.", "Validation", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        if (!ValidateResource(SshPassboltBox, required: false)) return false;
        ssh.Host = host;
        ssh.Port = port;
        ssh.Username = EmptyToNull(SshUsernameBox.Text);
        ssh.AskForCredentials = SshAskCheck.IsChecked == true;
        ssh.PassboltResourceId = EmptyToNull(SshPassboltBox.Text);
        return true;
    }

    private bool ValidateResource(TextBox field, bool required)
    {
        string text = field.Text.Trim();
        if (!required && text.Length == 0) return true;
        if (Guid.TryParse(text, out var id) && id != Guid.Empty)
        {
            field.Text = id.ToString();
            return true;
        }
        MessageBox.Show(this, "Enter the resource UUID from Passbolt.", "Passbolt");
        field.Focus();
        return false;
    }

    // --------------------------------------------------------------- Serial

    private void PopulateSerial(SerialConnection serial)
    {
        var ports = SerialPort.GetPortNames();
        SerialPortBox.Items.Clear();
        foreach (var port in ports)
        {
            SerialPortBox.Items.Add(port);
        }

        if (!string.IsNullOrEmpty(serial.PortName) && !ports.Contains(serial.PortName))
        {
            SerialPortBox.Items.Add(serial.PortName);
        }

        SerialPortBox.Text = serial.PortName;

        SerialBaudBox.Items.Clear();
        foreach (var baud in CommonBaudRates)
        {
            SerialBaudBox.Items.Add(baud);
        }

        if (!CommonBaudRates.Contains(serial.BaudRate))
        {
            SerialBaudBox.Items.Add(serial.BaudRate);
        }

        SerialBaudBox.Text = serial.BaudRate.ToString();

        SerialParityBox.ItemsSource = Enum.GetValues<Parity>();
        SerialParityBox.SelectedItem = serial.Parity;

        SerialDataBitsBox.ItemsSource = new[] { 5, 6, 7, 8 };
        SerialDataBitsBox.SelectedItem = serial.DataBits;

        SerialStopBitsBox.ItemsSource = Enum.GetValues<StopBits>().Where(value => value != StopBits.None);
        SerialStopBitsBox.SelectedItem = serial.StopBits;

        SerialHandshakeBox.ItemsSource = Enum.GetValues<Handshake>();
        SerialHandshakeBox.SelectedItem = serial.Handshake;
    }

    private bool TryApplySerial(SerialConnection serial)
    {
        string portName = (SerialPortBox.Text ?? "").Trim();
        if (portName.Length == 0)
        {
            MessageBox.Show(this, "Select or type a serial port.", "Validation", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        if (!int.TryParse((SerialBaudBox.Text ?? "").Trim(), out int baud) || baud <= 0)
        {
            MessageBox.Show(this, "Baud rate must be a positive number.", "Validation", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        serial.PortName = portName;
        serial.BaudRate = baud;
        serial.Parity = SerialParityBox.SelectedItem is Parity p ? p : Parity.None;
        serial.DataBits = SerialDataBitsBox.SelectedItem is int d ? d : 8;
        serial.StopBits = SerialStopBitsBox.SelectedItem is StopBits s ? s : StopBits.One;
        serial.Handshake = SerialHandshakeBox.SelectedItem is Handshake h ? h : Handshake.None;
        return true;
    }

    // --------------------------------------------------------------- common

    private void OkButton_Click(object sender, RoutedEventArgs e)
    {
        string name = (NameBox.Text ?? "").Trim();
        if (name.Length == 0)
        {
            MessageBox.Show(this, "Name must not be empty.", "Validation", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _edited.Name = name;

        bool valid = _edited switch
        {
            RdpConnection rdp => TryApplyRdp(rdp),
            SshConnection ssh => TryApplySsh(ssh),
            SerialConnection serial => TryApplySerial(serial),
            _ => true,
        };
        if (!valid) return;

        if (LoginService.CredentialKeptForNewServer(_original, _edited, _config) is { } credential &&
            !ConfirmDialog.Show(this, "Keep the sign-in for the new server?",
                $"The host or port changed, but this connection still signs in with {credential}. " +
                "Its password will be sent to the new server.\n\nKeep it? Choose No to pick another sign-in."))
            return;

        EditedNode = _edited;
        DialogResult = true;
    }

    private static string? EmptyToNull(string? value)
    {
        value = value?.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        EditedNode = null;
        DialogResult = false;
    }
}
