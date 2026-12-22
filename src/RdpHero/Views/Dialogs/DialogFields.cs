using System.IO;
using System.Windows;
using System.Windows.Controls;
using RdpHero.Models;

namespace RdpHero.Views.Dialogs;

/// <summary>One entry of a "Sign in as" list for RDP. <paramref name="Inherit"/>: as the folder says.</summary>
internal sealed record SignInOption(RdpSignIn Mode, Guid? AccountId, string Text, bool Inherit = false)
{
    /// <param name="folderText">What the folder offers; null leaves that choice out.</param>
    public static List<SignInOption> All(AppConfig config, string? folderText)
    {
        var defaultAccount = config.FindAccount(config.DefaultAccountId);
        var options = new List<SignInOption>();
        if (folderText != null) options.Add(new(RdpSignIn.Automatic, null, folderText, Inherit: true));
        options.Add(new(RdpSignIn.Automatic, null, defaultAccount == null ? "Automatic" : $"Automatic (default: {defaultAccount.DisplayName})"));
        options.AddRange(config.Accounts.Select(a => new SignInOption(RdpSignIn.Account, a.Id, a.DisplayName)));
        options.Add(new(RdpSignIn.Passbolt, null, "Passbolt entry (fixed ID)"));
        options.Add(new(RdpSignIn.Ask, null, "Ask every time"));
        options.Add(new(RdpSignIn.RemoteCredentialGuard, null, "Current Windows user (Remote Credential Guard)"));
        options.Add(new(RdpSignIn.RestrictedAdmin, null, "Current Windows user (Restricted Admin)"));
        return options;
    }

    public static SignInOption Select(List<SignInOption> options, RdpSignIn mode, Guid? accountId, bool inherit = false) =>
        (inherit ? options.FirstOrDefault(o => o.Inherit) : null)
        ?? options.FirstOrDefault(o => !o.Inherit && o.Mode == mode && (mode != RdpSignIn.Account || o.AccountId == accountId))
        ?? options.First(o => !o.Inherit);
}

/// <summary>Reads and checks input for the connection and folder editors.</summary>
internal static class DialogFields
{
    public static string? OrNull(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public static void Refuse(Window owner, Control field, string message)
    {
        MessageBox.Show(owner, message, "Validation", MessageBoxButton.OK, MessageBoxImage.Warning);
        field.Focus();
    }

    /// <summary>Only the host: "user:password@srv01" would put the password into config.json.</summary>
    public static bool ReadHost(Window owner, TextBox field, out string host)
    {
        host = field.Text.Trim();
        if (host.Length > 0 && !host.Contains('@')) return true;
        if (host.Length > 0) field.Text = host[(host.LastIndexOf('@') + 1)..];
        Refuse(owner, field, host.Length == 0 ? "Host must not be empty."
            : "Enter only the server here. A username has its own field, and a password is never saved.");
        return false;
    }

    public static bool ReadPort(Window owner, TextBox field, out int port)
    {
        if (int.TryParse(field.Text.Trim(), out port) && port is >= 1 and <= 65535) return true;
        Refuse(owner, field, "Port must be a number between 1 and 65535.");
        return false;
    }

    public static bool ReadResource(Window owner, TextBox field, bool required, out string? id)
    {
        id = null;
        string text = field.Text.Trim();
        if (!required && text.Length == 0) return true;
        if (Guid.TryParse(text, out var guid) && guid != Guid.Empty)
        {
            field.Text = id = guid.ToString();
            return true;
        }
        Refuse(owner, field, "Enter the resource UUID from Passbolt.");
        return false;
    }

    public static bool ReadKeyFile(Window owner, TextBox field, out string? path)
    {
        path = null;
        if (field.Text.Trim().Length == 0) return true;
        path = KeyFilePath.FromInput(field.Text);
        if (path == null)
        {
            field.Clear(); // it may be the key itself
            Refuse(owner, field, "Enter the full path of the private key file, for example C:\\Users\\alice\\.ssh\\id_ed25519. " +
                "Files on a network share need a drive letter. Never paste the key itself.");
            return false;
        }
        field.Text = path;
        return true;
    }

    /// <summary>
    /// Asks when an edit drops a key: from then on a password goes to the server. Also when the saved path was unusable
    /// and the field therefore empty, so that an edit of something else does not change that unnoticed.
    /// </summary>
    public static bool MayDropKey(Window owner, string? before, string? now) => before == null || now != null ||
        ConfirmDialog.Show(owner, "Sign in with a password?", (before.Length == 0
            ? "The saved path of the key file is unusable, so signing in is blocked. "
            : "You removed the key file. ") + "Without a key RDP Hero signs in with a password, from Passbolt or typed.\n\nContinue?");

    public static string? PickKeyFile(Window owner)
    {
        string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Private key file", Filter = "All files (*.*)|*.*", CheckFileExists = true,
            InitialDirectory = Directory.Exists(folder) ? folder : null,
        };
        return dialog.ShowDialog(owner) == true ? dialog.FileName : null;
    }
}
