using System.Windows;
using RdpHero.Services;

namespace RdpHero.Views.Dialogs;

/// <summary>
/// Asks for the passphrase protecting the imported Passbolt private key.
/// The entered value is wrapped in a <see cref="SecretValue"/> and never logged.
/// </summary>
public partial class PassphraseDialog : Window
{
    private SecretValue? _result;

    private PassphraseDialog(string title, string message)
    {
        InitializeComponent();
        Title = title;
        PromptText.Text = message;
        PassphraseBox.Focus();
    }

    public static SecretValue? Show(Window owner, string title, string message)
    {
        var dialog = new PassphraseDialog(title, message) { Owner = owner };
        try { dialog.ShowDialog(); }
        finally { dialog.PassphraseBox.Clear(); }
        return dialog._result;
    }

    private void OkButton_Click(object sender, RoutedEventArgs e)
    {
        string passphrase = PassphraseBox.Password;
        if (passphrase.Length == 0)
        {
            MessageBox.Show(this, "The passphrase must not be empty.", "Validation", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _result = new SecretValue(passphrase);
        PassphraseBox.Password = "";
        DialogResult = true;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        _result = null;
        DialogResult = false;
    }
}