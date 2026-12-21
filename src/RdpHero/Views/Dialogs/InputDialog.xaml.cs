using System.Windows;

namespace RdpHero.Views.Dialogs;

public partial class InputDialog : Window
{
    private string? _result;

    private InputDialog(string title, string prompt, string initialValue)
    {
        InitializeComponent();
        Title = title;
        PromptText.Text = prompt;
        InputBox.Text = initialValue;
        InputBox.SelectAll();
        InputBox.Focus();
    }

    public static string? Show(Window owner, string title, string prompt, string initialValue)
    {
        var dialog = new InputDialog(title, prompt, initialValue) { Owner = owner };
        dialog.ShowDialog();
        return dialog._result;
    }

    private void OkButton_Click(object sender, RoutedEventArgs e)
    {
        _result = InputBox.Text;
        DialogResult = true;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        _result = null;
        DialogResult = false;
    }
}