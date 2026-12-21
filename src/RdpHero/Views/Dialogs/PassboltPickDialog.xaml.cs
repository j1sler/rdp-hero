using System.Windows;
using RdpHero.Services.Passbolt;

namespace RdpHero.Views.Dialogs;

/// <summary>Lists Passbolt entries that match a connection; returns the chosen one.</summary>
public partial class PassboltPickDialog : Window
{
    private PassboltMatch? _result;
    private bool _fallback;

    private PassboltPickDialog(string title, string message, IReadOnlyList<PassboltMatch> matches, string? footnote)
    {
        InitializeComponent();
        Title = title;
        PromptText.Text = message;
        MatchList.ItemsSource = matches;
        MatchList.SelectedIndex = matches.Count > 0 ? 0 : -1;
        if (!string.IsNullOrEmpty(footnote))
        {
            FootnoteText.Text = footnote;
            FootnoteText.Visibility = Visibility.Visible;
        }
        Loaded += (_, _) => MatchList.Focus();
    }

    /// <summary>
    /// Returns the chosen match, or null. <paramref name="cancelled"/> is false only for "None of these"
    /// (the caller falls back to the next sign-in option); Cancel, Esc and closing the window cancel.
    /// </summary>
    public static PassboltMatch? Show(Window owner, string title, string message, IReadOnlyList<PassboltMatch> matches,
        out bool cancelled, string? footnote = null, bool offerFallback = true, string cancelText = "Cancel")
    {
        var dialog = new PassboltPickDialog(title, message, matches, footnote) { Owner = owner };
        dialog.FallbackButton.Visibility = offerFallback ? Visibility.Visible : Visibility.Collapsed;
        dialog.CancelButton.Content = cancelText;
        dialog.ShowDialog();
        cancelled = dialog._result == null && !dialog._fallback;
        return dialog._result;
    }

    private void FallbackButton_Click(object sender, RoutedEventArgs e)
    {
        _fallback = true;
        DialogResult = false;
    }

    private void OkButton_Click(object sender, RoutedEventArgs e) => Accept();

    private void MatchList_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e) => Accept();

    private void Accept()
    {
        if (MatchList.SelectedItem is not PassboltMatch match) return;
        _result = match;
        DialogResult = true;
    }
}
