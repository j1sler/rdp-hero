using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Forms.Integration;
using RdpHero.Controls;
using RdpHero.Models;
using RdpHero.Services;
using RdpHero.ViewModels;
using RdpHero.Views;

namespace RdpHero.Tests;

/// <summary>
/// Real sessions inside a process that is protected like RDP Hero itself: RDP with the clipboard in both directions, a
/// detached window and full screen, then an SSH tab. Runs in <see cref="ProtectionTarget"/>. Uses the clipboard of this PC
/// and puts its text back.
/// </summary>
internal static class ProtectedSessions
{
    public static async Task RunAsync(string dir)
    {
        var dialogs = new FakeDialogService { ConfirmResponse = true };
        var services = new AppServices(new AppConfig(), new ConfigService(dir), new LogService(dir), dialogs);
        services.Config.Ui.ConfirmClose = false;
        var model = new MainViewModel(services);
        var window = new MainWindow(model) { ShowInTaskbar = false };
        string? clipboard = Clipboard.ContainsText() ? Clipboard.GetText() : null;
        try
        {
            window.Show();

            (dialogs.CredentialUsername, dialogs.CredentialPassword) = (@"LAB\labuser", Environment.GetEnvironmentVariable("RDPHERO_LAB_RDP_PASSWORD"));
            var rdp = new RdpConnection { Name = "srv01", Host = "srv01.lab.local", RedirectClipboard = true };
            rdp.SetSignIn(RdpSignIn.Ask);
            model.OpenConnection(rdp);
            var view = (RdpSessionView)model.SelectedTab!.Content!;
            await Until(() => view.IsConnected, 60, () => "RDP: " + view.StatusText.Text);
            var host = (RdpHost)view.Display.Children.OfType<WindowsFormsHost>().Single().Child;

            // The server's own Run dialog gets the command by paste; its answer comes back through the clipboard.
            string answer = "answer " + Guid.NewGuid().ToString("N");
            bool answered = false;
            for (int attempt = 0; attempt < 4 && !answered; attempt++) // the desktop may still be starting
            {
                await Task.Delay(8000);
                Clipboard.SetText($"powershell -w hidden -c \"scb '{answer}'\"");
                await Task.Delay(1500);
                host.Focus();
                Press(host, Windows, R);
                await Task.Delay(2500);
                Press(host, Control, V);
                await Task.Delay(1000);
                Press(host, Enter);
                for (int i = 0; i < 40 && !answered; i++)
                {
                    await Task.Delay(500);
                    try { answered = Clipboard.GetText() == answer; }
                    catch (COMException) { } // in use at the moment
                }
                if (!answered) Press(host, Escape);
            }
            Check(answered, "clipboard");

            Click(view.DetachButton);
            await Task.Delay(1500);
            var detached = Application.Current.Windows.OfType<RdpDetachedWindow>().Single();
            Check(view.IsConnected && detached.Display.Children.OfType<WindowsFormsHost>().Any(), "detached window");
            detached.Close(); // docks it again
            await Task.Delay(1500);
            Check(view.IsConnected && view.Display.Children.OfType<WindowsFormsHost>().Any(), "docked again");
            Click(view.FullScreenButton);
            await Task.Delay(2500);
            Check(view.IsConnected && host.IsFullScreen && Application.Current.Windows.OfType<RdpFullScreenWindow>().Any(), "full screen");
            Click(view.ConnectButton); // Disconnect, also leaves full screen
            await Task.Delay(500);
            Check(!view.IsConnected && !Application.Current.Windows.OfType<RdpFullScreenWindow>().Any(), "disconnect");

            (dialogs.CredentialUsername, dialogs.CredentialPassword) = ("labssh", Environment.GetEnvironmentVariable("RDPHERO_LAB_SSH_PASSWORD"));
            var ssh = new SshConnection { Name = "ssh", Host = "localhost", Port = 2222, AskForCredentials = true };
            model.OpenConnection(ssh);
            var shell = (SshSessionView)model.SelectedTab!.Content!;
            await Until(() => shell.IsConnected, 30, () => "SSH: " + shell.StatusText.Text);
            // Typed in the page, so it goes through WebView2 in both directions.
            await shell.Terminal.Web.ExecuteScriptAsync("term.input('echo $((40+2))-done\\r')");
            string screen = "";
            for (int i = 0; i < 40 && !screen.Contains("42-done"); i++)
            {
                await Task.Delay(250);
                screen = await shell.Terminal.Web.ExecuteScriptAsync(
                    "(() => { const b = term.buffer.active; let t = ''; for (let i = 0; i < b.length; i++) t += b.getLine(i).translateToString(true) + '\\n'; return t; })()");
            }
            Check(screen.Contains("42-done"), "SSH terminal");
        }
        finally
        {
            if (clipboard != null) Clipboard.SetText(clipboard);
            else Clipboard.Clear();
            window.Close();
        }
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static void Check(bool ok, string what)
    {
        if (!ok) throw new InvalidOperationException("Failed: " + what);
    }

    private static async Task Until(Func<bool> done, int seconds, Func<string> state)
    {
        for (int i = 0; i < seconds * 10 && !done(); i++) await Task.Delay(100);
        if (!done()) throw new TimeoutException(state());
    }

    // Scan codes, the same on every keyboard layout. 0x100 marks the extended keys.
    private const int Windows = 0x15B, R = 0x13, Control = 0x1D, V = 0x2F, Enter = 0x1C, Escape = 0x01;

    /// <summary>Sent into the session, not to this PC.</summary>
    private static void Press(RdpHost host, params int[] keys)
    {
        int[] codes = [.. keys, .. keys.Reverse()];
        short[] up = [.. keys.Select(_ => (short)0), .. keys.Select(_ => (short)-1)];
        ((INonScriptable)host.GetOcx()!).SendKeys(codes.Length, up, codes);
    }

    /// <summary>IMsRdpClientNonScriptable from the type library of mstscax.dll.</summary>
    [ComImport, Guid("2F079C4C-87B2-4AFD-97AB-20CDB43038AE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface INonScriptable
    {
        void PutClearTextPassword();
        void PutPortablePassword();
        void GetPortablePassword();
        void PutPortableSalt();
        void GetPortableSalt();
        void PutBinaryPassword();
        void GetBinaryPassword();
        void PutBinarySalt();
        void GetBinarySalt();
        void ResetPassword();
        void NotifyRedirectDeviceChange();
        void SendKeys(int count, [In, MarshalAs(UnmanagedType.LPArray)] short[] up, [In, MarshalAs(UnmanagedType.LPArray)] int[] keys);
    }
}
