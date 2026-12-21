using System.Windows;

namespace RdpHero.Views.Dialogs;

/// <summary>
/// Yes/No question, No by default. A window rather than a message box, so that locking RDP Hero can
/// close it: closing means No.
/// </summary>
public partial class ConfirmDialog : Window
{
    private ConfirmDialog(string title, string message)
    {
        InitializeComponent();
        Title = title;
        MessageText.Text = message;
        Loaded += (_, _) => NoButton.Focus();
    }

    public static bool Show(Window owner, string title, string message) =>
        new ConfirmDialog(title, message) { Owner = owner }.ShowDialog() == true;

    private void Yes_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
