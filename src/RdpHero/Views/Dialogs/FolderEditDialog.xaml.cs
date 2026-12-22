using System.Windows;
using System.Windows.Controls;
using RdpHero.Models;
using RdpHero.Services;

namespace RdpHero.Views.Dialogs;

/// <summary>Name, environment and defaults of a folder. Works on a copy; the caller applies it.</summary>
public partial class FolderEditDialog : Window
{
    private readonly HostEnvironment _inherited;
    private readonly bool _loading = true;

    /// <summary>The edited folder, without its children; null until saved.</summary>
    internal FolderNode? Result { get; private set; }

    public FolderEditDialog(FolderNode folder, IReadOnlyList<FolderNode> around, AppConfig config)
    {
        InitializeComponent();
        MaxHeight = SystemParameters.WorkArea.Height; // it scrolls when everything is open on a small screen
        _inherited = FolderDefaults.EnvironmentOf(around);
        NameBox.Text = folder.Name;
        EnvironmentBox.ItemsSource = new ViewModels.Choice<HostEnvironment>[]
        {
            new(HostEnvironment.None, _inherited == HostEnvironment.None ? "Not set" : $"As the folder above: {_inherited}"),
            new(HostEnvironment.Production, "Production"),
            new(HostEnvironment.Test, "Test"),
            new(HostEnvironment.Lab, "Lab"),
        };
        EnvironmentBox.SelectedValue = folder.Environment;

        var rdp = folder.Rdp ?? new();
        RdpSignInCheck.IsChecked = rdp.SignIn != null;
        var options = SignInOption.All(config, folderText: null);
        RdpSignInBox.ItemsSource = options;
        RdpSignInBox.SelectedItem = SignInOption.Select(options, rdp.SignIn ?? RdpSignIn.Automatic, rdp.AccountId);
        RdpPassboltBox.Text = rdp.PassboltResourceId ?? "";
        RdpUsernameBox.Text = rdp.Username ?? "";
        RdpDomainBox.Text = rdp.Domain ?? "";
        RdpPortCheck.IsChecked = rdp.Port != null;
        RdpPortBox.Text = (rdp.Port ?? 3389).ToString();
        SharingCheck.IsChecked = rdp.Sharing != null;
        ClipboardCheck.IsChecked = rdp.Sharing?.RedirectClipboard == true;
        PrintersCheck.IsChecked = rdp.Sharing?.RedirectPrinters == true;
        DrivesCheck.IsChecked = rdp.Sharing?.RedirectDrives == true;
        MultiMonitorCheck.IsChecked = rdp.Sharing?.MultiMonitor == true;

        var ssh = folder.Ssh ?? new();
        SshSignInCheck.IsChecked = ssh.SetsSignIn;
        SshUsernameBox.Text = ssh.Username ?? "";
        SshKeyBox.Text = ssh.KeyFile ?? "";
        SshPassboltBox.Text = ssh.PassboltResourceId ?? "";
        SshPassphraseBox.Text = ssh.KeyPassphraseResourceId ?? "";
        SshAskCheck.IsChecked = ssh.AskForCredentials;
        SshPortCheck.IsChecked = ssh.Port != null;
        SshPortBox.Text = (ssh.Port ?? 22).ToString();

        _loading = false;
        UpdatePanels();
        Loaded += (_, _) => { NameBox.Focus(); NameBox.SelectAll(); };
    }

    public static FolderNode? Show(Window owner, FolderNode folder, IReadOnlyList<FolderNode> around, AppConfig config)
    {
        var dialog = new FolderEditDialog(folder, around, config) { Owner = owner };
        return dialog.ShowDialog() == true ? dialog.Result : null;
    }

    private void Changed(object sender, RoutedEventArgs e)
    {
        if (!_loading) UpdatePanels();
    }

    private void UpdatePanels()
    {
        static Visibility If(bool shown) => shown ? Visibility.Visible : Visibility.Collapsed;
        var environment = EnvironmentBox.SelectedValue is HostEnvironment chosen and not HostEnvironment.None ? chosen : _inherited;
        EnvironmentHint.Text = environment switch
        {
            HostEnvironment.Production => "Production sessions have a red frame. RDP Hero always asks before it closes them or pastes line breaks " +
                "into a terminal, and shares drives only when a connection itself says so.",
            HostEnvironment.None => "Production adds a red frame and extra questions.",
            _ => "Shown as a coloured dot in the tree and on tabs.",
        };
        var mode = ((SignInOption)RdpSignInBox.SelectedItem).Mode;
        RdpSignInPanel.Visibility = If(RdpSignInCheck.IsChecked == true);
        RdpPassboltPanel.Visibility = If(mode == RdpSignIn.Passbolt);
        RdpUserPanel.Visibility = If(mode is RdpSignIn.Passbolt or RdpSignIn.Ask or RdpSignIn.Automatic);
        RdpUsernameColumn.Visibility = If(mode != RdpSignIn.Automatic);
        RdpPortBox.IsEnabled = RdpPortCheck.IsChecked == true;
        SharingPanel.Visibility = If(SharingCheck.IsChecked == true);
        SshSignInPanel.Visibility = If(SshSignInCheck.IsChecked == true);
        bool withKey = SshKeyBox.Text.Trim().Length > 0;
        SshPassboltPanel.Visibility = If(!withKey);
        SshPassphrasePanel.Visibility = If(withKey);
        SshPortBox.IsEnabled = SshPortCheck.IsChecked == true;
    }

    private void BrowseKey_Click(object sender, RoutedEventArgs e)
    {
        if (DialogFields.PickKeyFile(this) is { } path) SshKeyBox.Text = path;
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        string name = NameBox.Text.Trim();
        if (name.Length == 0)
        {
            DialogFields.Refuse(this, NameBox, "Name must not be empty.");
            return;
        }
        var rdp = new FolderRdpSettings();
        if (RdpSignInCheck.IsChecked == true)
        {
            var option = (SignInOption)RdpSignInBox.SelectedItem;
            rdp.SignIn = option.Mode;
            rdp.AccountId = option.AccountId;
            if (option.Mode == RdpSignIn.Passbolt)
            {
                if (!DialogFields.ReadResource(this, RdpPassboltBox, required: true, out string? entry)) return;
                rdp.PassboltResourceId = entry;
            }
            if (option.Mode is RdpSignIn.Passbolt or RdpSignIn.Ask) rdp.Username = DialogFields.OrNull(RdpUsernameBox.Text);
            if (option.Mode is RdpSignIn.Passbolt or RdpSignIn.Ask or RdpSignIn.Automatic) rdp.Domain = DialogFields.OrNull(RdpDomainBox.Text);
        }
        if (RdpPortCheck.IsChecked == true)
        {
            if (!DialogFields.ReadPort(this, RdpPortBox, out int port)) return;
            rdp.Port = port;
        }
        if (SharingCheck.IsChecked == true)
            rdp.Sharing = new RdpDefaults
            {
                RedirectClipboard = ClipboardCheck.IsChecked == true, RedirectPrinters = PrintersCheck.IsChecked == true,
                RedirectDrives = DrivesCheck.IsChecked == true, MultiMonitor = MultiMonitorCheck.IsChecked == true,
            };
        var ssh = new FolderSshSettings { SetsSignIn = SshSignInCheck.IsChecked == true };
        if (ssh.SetsSignIn)
        {
            if (!DialogFields.ReadKeyFile(this, SshKeyBox, out string? key) ||
                !DialogFields.ReadResource(this, key == null ? SshPassboltBox : SshPassphraseBox, required: false, out string? id)) return;
            (ssh.Username, ssh.KeyFile, ssh.AskForCredentials) = (DialogFields.OrNull(SshUsernameBox.Text), key, SshAskCheck.IsChecked == true);
            ssh.PassboltResourceId = key == null ? id : null;
            ssh.KeyPassphraseResourceId = key == null ? null : id;
        }
        if (SshPortCheck.IsChecked == true)
        {
            if (!DialogFields.ReadPort(this, SshPortBox, out int port)) return;
            ssh.Port = port;
        }
        Result = new FolderNode(name)
        {
            Environment = EnvironmentBox.SelectedValue as HostEnvironment? ?? HostEnvironment.None,
            Rdp = rdp.IsEmpty ? null : rdp,
            Ssh = ssh.IsEmpty ? null : ssh,
        };
        DialogResult = true;
    }
}
