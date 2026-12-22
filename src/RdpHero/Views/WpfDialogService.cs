using System.Windows;
using RdpHero.Models;
using RdpHero.Services;
using RdpHero.Views.Dialogs;

namespace RdpHero.Views;

public sealed class WpfDialogService : IDialogService
{
    private Window? _owner;
    private AppServices? _services;

    /// <summary>Set once the main window exists so dialogs can be owned by it.</summary>
    public void SetOwner(Window owner) => _owner = owner;

    /// <summary>Gives the connection editor access to saved accounts and Passbolt search.</summary>
    public void Attach(AppServices services) => _services = services;

    public ConnectionNode? EditConnection(ConnectionNode node, IReadOnlyList<FolderNode> folders) => node is FolderNode folder
        ? FolderEditDialog.Show(CurrentOwner, folder, folders, _services?.Config ?? new AppConfig())
        : ConnectionEditDialog.Show(CurrentOwner, node, _services, folders);

    public ManualCredential? PromptCredential(string title, string message, string username, bool usernameEditable) =>
        CredentialPromptDialog.Show(CurrentOwner, title, message, username, usernameEditable);

    public Services.Passbolt.PassboltMatch? PickPassboltEntry(string title, string message,
        IReadOnlyList<Services.Passbolt.PassboltMatch> matches, out bool cancelled) =>
        PassboltPickDialog.Show(CurrentOwner, title, message, matches, out cancelled);

    public void ManageAccounts(AppConfig config) => AccountsDialog.Show(CurrentOwner, config);

    public string? Input(string title, string prompt, string initialValue) =>
        InputDialog.Show(CurrentOwner, title, prompt, initialValue);

    public bool Confirm(string title, string message) =>
        ConfirmDialog.Show(CurrentOwner, title, message);

    public SecretValue? PromptPassphrase(string title, string message) =>
        PassphraseDialog.Show(CurrentOwner, title, message);

    public void Notice(string title, string message) =>
        MessageBox.Show(CurrentOwner, message, title, MessageBoxButton.OK, MessageBoxImage.Information);

    public string? PickFile(string title, string filter)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = title,
            Filter = filter,
            CheckFileExists = true,
        };
        return dialog.ShowDialog(CurrentOwner) == true ? dialog.FileName : null;
    }

    public string? PickSaveFile(string title, string filter, string fileName)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog { Title = title, Filter = filter, FileName = fileName, OverwritePrompt = true };
        return dialog.ShowDialog(CurrentOwner) == true ? dialog.FileName : null;
    }

    public ViewModels.ImportChoice? ImportConnections(AppConfig config) => ImportDialog.Show(CurrentOwner, config);

    private Window CurrentOwner => _owner ?? new Window { WindowStartupLocation = WindowStartupLocation.CenterScreen };
}