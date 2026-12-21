using System.Windows;
using RdpHero.Services;

namespace RdpHero.Views.Dialogs;

/// <summary>Username and password prompt. The password goes straight into a <see cref="SecretValue"/>.</summary>
public partial class CredentialPromptDialog : Window
{
    private ManualCredential? _result;

    private CredentialPromptDialog(string title, string message, string username, bool usernameEditable)
    {
        InitializeComponent();
        Title = title;
        PromptText.Text = message;
        UsernameBox.Text = username;
        UsernameBox.IsReadOnly = !usernameEditable;
        UsernameBox.Opacity = usernameEditable ? 1 : 0.75;
        UsernameHint.Visibility = usernameEditable ? Visibility.Visible : Visibility.Collapsed;
        Loaded += (_, _) =>
        {
            if (usernameEditable && username.Length == 0) UsernameBox.Focus();
            else PasswordBox.Focus();
        };
    }

    public static ManualCredential? Show(Window owner, string title, string message, string username, bool usernameEditable)
    {
        var dialog = new CredentialPromptDialog(title, message, username, usernameEditable) { Owner = owner };
        try { dialog.ShowDialog(); }
        finally { dialog.PasswordBox.Clear(); }
        return dialog._result;
    }

    private void OkButton_Click(object sender, RoutedEventArgs e)
    {
        string username = UsernameBox.Text.Trim();
        if (username.Length == 0)
        {
            MessageBox.Show(this, "Enter a username.", "Sign in", MessageBoxButton.OK, MessageBoxImage.Warning);
            UsernameBox.Focus();
            return;
        }
        if (PasswordBox.SecurePassword.Length == 0)
        {
            MessageBox.Show(this, "Enter the password.", "Sign in", MessageBoxButton.OK, MessageBoxImage.Warning);
            PasswordBox.Focus();
            return;
        }
        _result = new ManualCredential(username, new SecretValue(PasswordBox.Password));
        PasswordBox.Clear();
        DialogResult = true;
    }
}
