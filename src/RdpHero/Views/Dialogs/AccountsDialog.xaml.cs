using System.ComponentModel;
using System.Windows;
using RdpHero.Models;

namespace RdpHero.Views.Dialogs;

/// <summary>Edits <see cref="AppConfig.Accounts"/> in place. Rows without a username are dropped on close.</summary>
public partial class AccountsDialog : Window
{
    private readonly AppConfig _config;
    private bool _loading;

    public AccountsDialog(AppConfig config, CredentialAccount? select = null)
    {
        InitializeComponent();
        _config = config;
        AccountList.ItemsSource = config.Accounts;
        AccountList.SelectedItem = select ?? config.FindAccount(config.DefaultAccountId) ?? config.Accounts.FirstOrDefault();
        UpdateEditor();
        Closing += OnClosing;
    }

    /// <summary>Shows the dialog; returns the account selected when it closed.</summary>
    public static CredentialAccount? Show(Window owner, AppConfig config, bool startWithNew = false)
    {
        var dialog = new AccountsDialog(config) { Owner = owner };
        if (startWithNew) dialog.Loaded += (_, _) => dialog.Add_Click(dialog, new RoutedEventArgs());
        dialog.ShowDialog();
        return dialog.AccountList.SelectedItem as CredentialAccount;
    }

    private CredentialAccount? Selected => AccountList.SelectedItem as CredentialAccount;

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        var account = new CredentialAccount();
        _config.Accounts.Add(account);
        if (_config.FindAccount(_config.DefaultAccountId) == null) _config.DefaultAccountId = account.Id;
        AccountList.SelectedItem = account;
        UsernameBox.Focus();
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } account) return;
        int index = AccountList.SelectedIndex;
        _config.Accounts.Remove(account);
        if (_config.DefaultAccountId == account.Id) _config.DefaultAccountId = null;
        AccountList.SelectedIndex = Math.Min(index, _config.Accounts.Count - 1);
    }

    private void AccountList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) => UpdateEditor();

    private void UpdateEditor()
    {
        _loading = true;
        Editor.DataContext = Selected;
        Editor.IsEnabled = Selected != null;
        RemoveButton.IsEnabled = Selected != null;
        DefaultCheck.IsChecked = Selected != null && _config.DefaultAccountId == Selected.Id;
        _loading = false;
    }

    private void DefaultCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || Selected is not { } account) return;
        if (DefaultCheck.IsChecked == true) _config.DefaultAccountId = account.Id;
        else if (_config.DefaultAccountId == account.Id) _config.DefaultAccountId = null;
    }

    private void Done_Click(object sender, RoutedEventArgs e) => Close();

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        var invalid = _config.Accounts.FirstOrDefault(a => !string.IsNullOrWhiteSpace(a.PassboltResourceId) &&
            !Guid.TryParse(a.PassboltResourceId.Trim(), out _));
        if (invalid != null)
        {
            MessageBox.Show(this, $"The Passbolt resource ID for {invalid.DisplayName} is not a valid UUID. Fix it or clear the field.",
                "Saved accounts", MessageBoxButton.OK, MessageBoxImage.Warning);
            AccountList.SelectedItem = invalid;
            PassboltBox.Focus();
            e.Cancel = true;
            return;
        }
        foreach (var account in _config.Accounts.Where(a => string.IsNullOrWhiteSpace(a.Username)).ToList())
        {
            _config.Accounts.Remove(account);
            if (_config.DefaultAccountId == account.Id) _config.DefaultAccountId = null;
        }
        foreach (var account in _config.Accounts)
        {
            account.Username = account.Username.Trim();
            account.Domain = string.IsNullOrWhiteSpace(account.Domain) ? null : account.Domain.Trim();
            account.Label = string.IsNullOrWhiteSpace(account.Label) ? null : account.Label.Trim();
            account.PassboltResourceId = Guid.TryParse(account.PassboltResourceId?.Trim(), out var id) ? id.ToString() : null;
        }
    }
}
