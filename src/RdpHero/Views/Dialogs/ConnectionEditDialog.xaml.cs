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

    private readonly ConnectionNode _original;
    private readonly ConnectionNode _edited;
    private readonly AppServices? _services;
    private readonly AppConfig _config;
    private readonly IReadOnlyList<FolderNode> _folders;

    public ConnectionNode? EditedNode { get; private set; }

    public ConnectionEditDialog(ConnectionNode original, AppServices? services = null, IReadOnlyList<FolderNode>? folders = null)
    {
        InitializeComponent();
        _original = original;
        _edited = NodeCloner.Clone(original);
        _services = services;
        _config = services?.Config ?? new AppConfig();
        _folders = folders ?? [];

        Title = $"Edit {original.KindLabel} connection";

        switch (_edited)
        {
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
            using var hold = _services!.HoldPassbolt();
            if (!await _services.Bootstrap.EnsureReadyAsync()) return;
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
                ? $" {listing.UnreadableCount} entries could not be decrypted and are not listed."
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
                RdpFolderPortCheck.IsChecked = false;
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
                SshFolderPortCheck.IsChecked = SshFolderSignInCheck.IsChecked = false;
                SshKeyBox.Text = "";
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

    public static ConnectionNode? Show(Window owner, ConnectionNode original, AppServices? services = null,
        IReadOnlyList<FolderNode>? folders = null)
    {
        var dialog = new ConnectionEditDialog(original, services, folders) { Owner = owner };
        dialog.ShowDialog();
        return dialog.EditedNode;
    }

    // --------------------------------------------------------- from the folder

    /// <summary>Offers the folder's value when a folder sets one, or when the connection already follows it.</summary>
    private static void OfferFolder(CheckBox box, FolderNode? folder, bool inherits, Func<FolderNode, string> text)
    {
        if (folder == null && !inherits) return;
        box.Visibility = Visibility.Visible;
        // A TextBlock: as plain text, "_" would mark an access key and disappear.
        box.Content = new TextBlock
        {
            Text = folder == null ? "From the folder (none sets it)" : $"From the folder \"{folder.Name}\": {text(folder)}",
            TextWrapping = TextWrapping.Wrap,
        };
        box.IsChecked = inherits;
    }

    private void Inherit_Changed(object sender, RoutedEventArgs e)
    {
        RdpPortBox.IsEnabled = RdpFolderPortCheck.IsChecked != true;
        RdpSharingPanel.Visibility = RdpFolderSharingCheck.IsChecked == true ? Visibility.Collapsed : Visibility.Visible;
        SshPortBox.IsEnabled = SshFolderPortCheck.IsChecked != true;
        SshSignInPanel.Visibility = SshFolderSignInCheck.IsChecked == true ? Visibility.Collapsed : Visibility.Visible;
    }

    private string DescribeSharing(RdpDefaults sharing)
    {
        bool production = FolderDefaults.EnvironmentOf(_folders) == HostEnvironment.Production;
        var parts = new List<string>();
        if (sharing.RedirectClipboard) parts.Add("clipboard");
        if (sharing.RedirectPrinters) parts.Add("printers");
        if (sharing.RedirectDrives && !production) parts.Add("drives");
        if (sharing.MultiMonitor) parts.Add("all monitors");
        return parts.Count == 0 ? "nothing shared" : string.Join(", ", parts);
    }

    private static string DescribeSsh(FolderSshSettings ssh) => ssh.AskForCredentials ? "ask every time" : string.Join(", ", new[]
    {
        ssh.Username, ssh.KeyFile == null ? null : "key " + System.IO.Path.GetFileName(ssh.KeyFile),
        ssh.KeyFile != null || ssh.PassboltResourceId == null ? null : "Passbolt entry",
    }.OfType<string>().DefaultIfEmpty("automatic"));

    /// <summary>Text of the "as the folder says" choice; null when no folder says anything and it is not chosen.</summary>
    private string? FolderSignInText()
    {
        if (_edited is not RdpConnection rdp) return null;
        var folder = FolderDefaults.SignInFolder(_folders, rdp);
        if (folder?.Rdp is not { } settings) return rdp.InheritSignIn ? "From the folder (none sets it: Automatic)" : null;
        string what = settings.SignIn switch
        {
            RdpSignIn.Account => _config.FindAccount(settings.AccountId)?.DisplayName ?? "an account that was removed",
            RdpSignIn.Passbolt => "fixed Passbolt entry",
            RdpSignIn.Ask => "ask every time",
            RdpSignIn.RemoteCredentialGuard => "current Windows user (Remote Credential Guard)",
            RdpSignIn.RestrictedAdmin => "current Windows user (Restricted Admin)",
            _ => "Automatic",
        };
        return $"From the folder \"{folder.Name}\": {what}";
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
        FillSignInOptions(rdp.SignIn, rdp.AccountId, rdp.InheritSignIn);
        OfferFolder(RdpFolderPortCheck, FolderDefaults.PortFolder(_folders, rdp), rdp.InheritPort, f => f.Rdp!.Port.ToString()!);
        OfferFolder(RdpFolderSharingCheck, FolderDefaults.SharingFolder(_folders), rdp.InheritSharing, f => DescribeSharing(f.Rdp!.Sharing!));
    }

    private void FillSignInOptions(RdpSignIn mode, Guid? accountId, bool inherit = false)
    {
        var options = SignInOption.All(_config, FolderSignInText());
        RdpSignInBox.ItemsSource = options;
        RdpSignInBox.SelectedItem = SignInOption.Select(options, mode, accountId, inherit);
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
            _ when option.Inherit => "Changes with the folder. RDP Hero asks before a change there sends a stored sign-in to other servers.",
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
        RdpUserPanel.Visibility = !option.Inherit && option.Mode is RdpSignIn.Passbolt or RdpSignIn.Ask or RdpSignIn.Automatic
            ? Visibility.Visible : Visibility.Collapsed;
        // Automatic: only the domain, used when a Passbolt username has none (otherwise Windows sends
        // this PC's account domain, e.g. "MicrosoftAccount\user", and the server rejects the sign-in).
        RdpUsernameColumn.Visibility = option.Mode == RdpSignIn.Automatic ? Visibility.Collapsed : Visibility.Visible;
        RdpDomainLabel.Text = option.Mode == RdpSignIn.Automatic ? "Domain for Passbolt usernames without one" : "Domain (optional)";
        RdpFindButton.Visibility = passboltReady && !option.Inherit && option.Mode is RdpSignIn.Automatic or RdpSignIn.Passbolt
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ManageAccounts_Click(object sender, RoutedEventArgs e)
    {
        var current = SelectedSignIn;
        var picked = AccountsDialog.Show(this, _config, startWithNew: _config.Accounts.Count == 0);
        _services?.SaveConfig();
        bool selectPicked = picked != null && (current.Mode == RdpSignIn.Account || _config.Accounts.Count == 1);
        FillSignInOptions(selectPicked ? RdpSignIn.Account : current.Mode, selectPicked ? picked!.Id : current.AccountId, inherit: !selectPicked && current.Inherit);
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
            int.TryParse(RdpPortBox.Text.Trim(), out int port);
            Services.Passbolt.PassboltSearchResult search;
            using (_services.HoldPassbolt())
            {
                if (!await _services.Bootstrap.EnsureReadyAsync()) return;
                search = await _services.Passbolt.SearchAsync(host, NameBox.Text.Trim(), "rdp", port > 0 ? port : 3389);
            }
            string? note = search.UnreadableCount > 0
                ? $"{search.UnreadableCount} entries could not be decrypted."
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
        if (!DialogFields.ReadHost(this, RdpHostBox, out string host)) return false;

        if (!DialogFields.ReadPort(this, RdpPortBox, out int port)) return false;

        var option = SelectedSignIn;
        if (option.Mode == RdpSignIn.Passbolt && !DialogFields.ReadResource(this, RdpPassboltBox, required: true, out _)) return false;
        bool keepUser = option.Mode is RdpSignIn.Passbolt or RdpSignIn.Ask;
        bool keepDomain = !option.Inherit && (keepUser || option.Mode == RdpSignIn.Automatic);
        rdp.InheritSignIn = option.Inherit;
        rdp.InheritPort = RdpFolderPortCheck.IsChecked == true;
        rdp.InheritSharing = RdpFolderSharingCheck.IsChecked == true;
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
        SshKeyBox.Text = ssh.KeyFile ?? "";
        SshPassphraseBox.Text = ssh.KeyPassphraseResourceId ?? "";
        UpdateSshHint();
        OfferFolder(SshFolderPortCheck, FolderDefaults.PortFolder(_folders, ssh), ssh.InheritPort, f => f.Ssh!.Port.ToString()!);
        OfferFolder(SshFolderSignInCheck, FolderDefaults.SignInFolder(_folders, ssh), ssh.InheritSignIn, f => "sign-in " + DescribeSsh(f.Ssh!));
    }

    private void SshKey_Changed(object sender, TextChangedEventArgs e) => UpdateSshHint();

    private void UpdateSshHint()
    {
        bool key = SshKeyBox.Text.Trim().Length > 0;
        // Two fields: the password of one entry goes to the server, the passphrase in the other never does.
        SshPassboltPanel.Visibility = key ? Visibility.Collapsed : Visibility.Visible;
        SshPassphrasePanel.Visibility = key ? Visibility.Visible : Visibility.Collapsed;
        SshHint.Text = key
            ? "RDP Hero saves the path only. It reads the key when it connects and asks for the passphrase, unless Passbolt has it. Nothing of it is kept."
            : "Leave empty to use the Passbolt entry whose URL or name matches the host, or to type a username and password when connecting.";
    }

    private void BrowseKey_Click(object sender, RoutedEventArgs e)
    {
        if (DialogFields.PickKeyFile(this) is { } path) SshKeyBox.Text = path;
    }

    private bool TryApplySsh(SshConnection ssh)
    {
        if (!DialogFields.ReadHost(this, SshHostBox, out string host)) return false;

        if (!DialogFields.ReadPort(this, SshPortBox, out int port)) return false;
        if (!DialogFields.ReadKeyFile(this, SshKeyBox, out string? keyFile) ||
            !DialogFields.ReadResource(this, keyFile == null ? SshPassboltBox : SshPassphraseBox, required: false, out string? entry)) return false;
        if (SshFolderSignInCheck.IsChecked != true && SshAskCheck.IsChecked != true &&
            !DialogFields.MayDropKey(this, FolderDefaults.Resolve((SshConnection)_original, _folders).KeyFile, keyFile)) return false;
        ssh.InheritPort = SshFolderPortCheck.IsChecked == true;
        ssh.InheritSignIn = SshFolderSignInCheck.IsChecked == true;
        ssh.KeyFile = keyFile;
        ssh.PassboltResourceId = keyFile == null ? entry : null;
        ssh.KeyPassphraseResourceId = keyFile == null ? null : entry;
        ssh.Host = host;
        ssh.Port = port;
        ssh.Username = EmptyToNull(SshUsernameBox.Text);
        ssh.AskForCredentials = SshAskCheck.IsChecked == true;
        return true;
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

        if (LoginService.CredentialKeptForNewServer(_original, _edited, _config, _folders) is { } credential &&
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
