using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RdpHero.Models;
using RdpHero.Services;
using RdpHero.ViewModels;
using RdpHero.Views;
using RdpHero.Views.Dialogs;

namespace RdpHero.Tests;

[Collection(WindowsDesktop.Name)]
public sealed class EverydayUiTests
{
    private static readonly CredentialAccount Admin = new() { Username = "admin", Domain = "CORP" };

    private static (AppServices Services, FakeDialogService Dialogs, DirectoryInfo Dir) Create(params ConnectionNode[] nodes)
    {
        var dir = Directory.CreateTempSubdirectory("rdphero-daily-");
        var config = new AppConfig();
        config.Accounts.Add(Admin);
        foreach (var node in nodes) config.Connections.Add(node);
        var dialogs = new FakeDialogService();
        return (new AppServices(config, new ConfigService(dir.FullName), new LogService(dir.FullName), dialogs), dialogs, dir);
    }

    private static void Delete(DirectoryInfo dir)
    {
        try { dir.Delete(true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static T Offscreen<T>(T window) where T : Window
    {
        (window.ShowActivated, window.ShowInTaskbar, window.Left, window.Top, window.WindowStartupLocation) =
            (false, false, -30000, -30000, WindowStartupLocation.Manual);
        return window;
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static IEnumerable<T> Find<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var below in Find<T>(child)) yield return below;
        }
    }

    private static void Render(FrameworkElement element, string name)
    {
        if (Environment.GetEnvironmentVariable("RDPHERO_RENDER") is not { } path) return;
        var target = new RenderTargetBitmap((int)element.ActualWidth, (int)element.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        target.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(target));
        using var file = File.Create(Path.Combine(path, name + ".png"));
        encoder.Save(file);
    }

    [Fact]
    public Task TheWindowSaysWhenItsProtectionIsNotComplete() => WindowsDesktop.OnControlThread(() =>
    {
        foreach (var gaps in new[] { ProtectionGap.None, ProtectionGap.Memory })
        {
            var (services, _, dir) = Create();
            services.Bootstrap.ProtectionProblem = ProcessProtection.Describe(gaps);
            var window = Offscreen(new MainWindow(new MainViewModel(services)));
            try
            {
                window.Show();
                window.UpdateLayout();
                var bar = (Border)window.FindName("ProtectionBar");
                var text = (TextBlock)window.FindName("ProtectionText");
                Assert.Equal(gaps != ProtectionGap.None, bar.IsVisible);
                if (!bar.IsVisible) continue;
                Assert.Contains("could not close its memory", text.Text);
                var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(text);
                Assert.Equal((text.Text, System.Windows.Automation.AutomationLiveSetting.Assertive), (peer.GetName(), peer.GetLiveSetting()));
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle); // first drawing, and what the window raises after it
                Render((FrameworkElement)window.Content, "protection-bar");
                window.Width = window.MinWidth;
                window.UpdateLayout();
                Assert.True(text.ActualWidth > 300 && bar.ActualHeight < 120, $"{text.ActualWidth} x {bar.ActualHeight}");
            }
            finally
            {
                window.Close();
                Delete(dir);
            }
        }
    });

    [Fact]
    public Task ShellShowsProductionShortcutsAndQuickConnect() => WindowsDesktop.OnControlThread(() =>
    {
        // Port 1 on this PC: every connection attempt fails at once.
        var db = new RdpConnection { Name = "db01", Host = "127.0.0.1", Port = 1, IsFavorite = true };
        db.SetSignIn(RdpSignIn.Ask);
        var web = new SshConnection { Name = "web01", Host = "web01" };
        var (services, dialogs, dir) = Create(
            new FolderNode("Datacenter") { Environment = HostEnvironment.Production, Children = { db } },
            new FolderNode("Staging") { Environment = HostEnvironment.Test, Children = { web } });
        services.Config.Ui.RecentConnections.AddRange([web.Id, Guid.NewGuid()]);
        var vm = new MainViewModel(services);
        var window = Offscreen(new MainWindow(vm));
        try
        {
            window.Show();
            window.UpdateLayout();
            Assert.Equal([("db01", true, HostEnvironment.Production), ("web01", false, HostEnvironment.Test)],
                vm.Shortcuts.Select(s => (s.Name, s.IsFavorite, s.Environment)));

            vm.OpenShortcutCommand.Execute(vm.Shortcuts[0]);
            window.UpdateLayout();
            var tab = vm.SelectedTab!;
            Assert.Equal((HostEnvironment.Production, false), (tab.Environment, tab.IsTemporary));
            Border Frame() => Find<Border>((DependencyObject)window.FindName("TabArea")).Single(b => b.Child is ContentControl { Content: RdpSessionView });
            Assert.Equal(3, Frame().BorderThickness.Left);
            Render((FrameworkElement)window.Content, "production");

            // Moving the folder out of production takes the frame away from the open tab as well.
            ((FolderNode)services.Config.Connections[0]).Environment = HostEnvironment.Lab;
            vm.RebuildTree();
            Assert.Equal(0, Frame().BorderThickness.Left);
            ((FolderNode)services.Config.Connections[0]).Environment = HostEnvironment.Production;
            vm.RebuildTree();

            var panel = (DockPanel)window.FindName("QuickPanel");
            Assert.False(panel.IsVisible);
            vm.SearchQuery = "127.0.0.1:1";
            window.UpdateLayout();
            Assert.True(panel.IsVisible && ((Button)window.FindName("QuickRdpButton")).IsVisible && ((Button)window.FindName("QuickSshButton")).IsVisible);
            Assert.Empty(vm.Shortcuts);
            Render((FrameworkElement)window.Content, "quick");
            vm.QuickRdpCommand.Execute(null); // the saved one, which is open already
            Assert.Same(tab, vm.SelectedTab);
            Assert.Equal("", vm.SearchQuery);

            vm.SearchQuery = "rdp bob@127.0.0.1:1";
            vm.SubmitSearch();
            window.UpdateLayout();
            var quick = vm.SelectedTab!;
            Assert.Equal((true, HostEnvironment.Production, "bob@127.0.0.1"), (quick.IsTemporary, quick.Environment, quick.Title));
            Assert.DoesNotContain(quick.Connection.Id, services.Config.Ui.RecentConnections);
            Assert.Equal(2, ConnectionCount());
            vm.SelectedNode = null;
            vm.SaveQuickConnectionCommand.Execute(quick);
            Assert.Equal((false, 3), (quick.IsTemporary, ConnectionCount()));
            Assert.Equal(HostEnvironment.Production, quick.Environment); // saving it outside the folder keeps the guards
            vm.SaveQuickConnectionCommand.Execute(quick); // once
            Assert.Equal(3, ConnectionCount());

            vm.SearchQuery = "web";
            Assert.True(vm.HasQuick); // could be a host, but a saved match comes first
            vm.SearchQuery = "no such server";
            Assert.False(vm.HasQuick);
            vm.SubmitSearch();
            Assert.Equal(2, vm.Tabs.Count);

            int ConnectionCount() => FolderDefaults.Walk(services.Config.Connections).Count();
        }
        finally
        {
            window.Close();
            Delete(dir);
        }
    });

    [Fact]
    public Task DialogsHaveADarkTitleBar() => WindowsDesktop.OnControlThread(() =>
    {
        foreach (var window in new Window[] { new FolderEditDialog(new FolderNode("f"), [], new AppConfig()), new ConnectionEditDialog(new SshConnection()),
                     new RdpDetachedWindow("db01", null) })
        {
            Offscreen(window).Show();
            var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            Assert.Equal((0, 1), (DwmGetWindowAttribute(handle, 20, out int dark, sizeof(int)), dark));
            if (window is RdpDetachedWindow detached) detached.CloseForGood();
            else window.Close();
        }
    });

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);

    [Fact]
    public Task FolderEditorReadsAndWritesEverySetting() => WindowsDesktop.OnControlThread(() =>
    {
        var folder = new FolderNode("Servers")
        {
            Environment = HostEnvironment.Production,
            Rdp = new() { SignIn = RdpSignIn.Account, AccountId = Admin.Id, Port = 3390, Sharing = new() { RedirectClipboard = true } },
            Ssh = new() { SetsSignIn = true, Username = "root", KeyFile = @"C:\keys\id", Port = 2222 },
        };
        var config = new AppConfig { Accounts = { Admin } };
        var dialog = Offscreen(new FolderEditDialog(folder, [], config));
        dialog.Show();
        dialog.UpdateLayout();
        Render(dialog, "folder");
        void Save(FolderEditDialog d)
        {
            // DialogResult only works for a modal window; the result is set before it.
            try { Click(Find<Button>(d).Single(b => (string)b.Content == "Save")); }
            catch (InvalidOperationException) { }
            d.Close();
        }
        Save(dialog);
        string Text(FolderNode f) => System.Text.Json.JsonSerializer.Serialize(new { f.Name, f.Environment, f.Rdp, f.Ssh });
        Assert.Equal(Text(folder), Text(dialog.Result!));

        // "Ask every time" survives an edit of something else, and a passphrase entry is not a password entry.
        string entry = Guid.NewGuid().ToString();
        foreach (var ssh in new FolderSshSettings[]
                 {
                     new() { SetsSignIn = true, AskForCredentials = true, Username = "root" },
                     new() { SetsSignIn = true, PassboltResourceId = entry },
                     new() { SetsSignIn = true, KeyFile = @"C:\keys\id", KeyPassphraseResourceId = entry },
                 })
        {
            var original = new FolderNode("Asks") { Ssh = ssh };
            var again = Offscreen(new FolderEditDialog(original, [], config));
            again.Show();
            Save(again);
            Assert.Equal(Text(original), Text(again.Result!));
        }

        var empty = Offscreen(new FolderEditDialog(new FolderNode("Plain"), [folder], config));
        empty.Show();
        empty.UpdateLayout();
        Render(empty, "folder-empty");
        Assert.Contains("red frame", ((TextBlock)empty.FindName("EnvironmentHint")).Text); // the folder above is production
        Save(empty);
        Assert.Equal((null, null, HostEnvironment.None), (empty.Result!.Rdp, empty.Result.Ssh, empty.Result.Environment));
    });

    [Fact]
    public Task ConnectionEditorOffersTheFolder() => WindowsDesktop.OnControlThread(() =>
    {
        var folder = new FolderNode("Servers")
        {
            Environment = HostEnvironment.Production,
            Rdp = new() { SignIn = RdpSignIn.Account, AccountId = Admin.Id, Port = 3390, Sharing = new() { RedirectClipboard = true, RedirectDrives = true } },
            Ssh = new() { SetsSignIn = true, Username = "root", KeyFile = @"C:\keys\id_ed25519" },
        };
        var (services, _, dir) = Create(folder);
        ConnectionNode Edit(ConnectionNode node, string name, Action<ConnectionEditDialog>? act = null)
        {
            var dialog = Offscreen(new ConnectionEditDialog(node, services, [folder]));
            dialog.Show();
            act?.Invoke(dialog);
            dialog.UpdateLayout();
            Render(dialog, name);
            try { Click((Button)dialog.FindName("OkButton")); }
            catch (InvalidOperationException) { }
            dialog.Close();
            return dialog.EditedNode!;
        }
        try
        {
            var rdp = (RdpConnection)Edit(new RdpConnection { Host = "srv01", InheritSignIn = true, InheritPort = true, InheritSharing = true }, "rdp-inherit", d =>
            {
                Assert.Contains(@"""Servers"": CORP\admin", ((ComboBox)d.FindName("RdpSignInBox")).Text);
                Assert.EndsWith("clipboard", ((TextBlock)((CheckBox)d.FindName("RdpFolderSharingCheck")).Content).Text); // no drives in production
                Assert.False(((TextBox)d.FindName("RdpPortBox")).IsEnabled);
            });
            Assert.Equal((true, true, true), (rdp.InheritSignIn, rdp.InheritPort, rdp.InheritSharing));

            rdp = (RdpConnection)Edit(rdp, "rdp-own", d =>
            {
                var box = (ComboBox)d.FindName("RdpSignInBox");
                box.SelectedItem = box.Items.Cast<SignInOption>().Single(o => o.Mode == RdpSignIn.Ask);
                ((CheckBox)d.FindName("RdpFolderPortCheck")).IsChecked = false;
            });
            Assert.Equal((false, false, true, RdpSignIn.Ask), (rdp.InheritSignIn, rdp.InheritPort, rdp.InheritSharing, rdp.SignIn));

            var ssh = (SshConnection)Edit(new SshConnection { Host = "box", InheritSignIn = true }, "ssh-inherit", d =>
                Assert.Contains("root, key id_ed25519", ((TextBlock)((CheckBox)d.FindName("SshFolderSignInCheck")).Content).Text));
            Assert.True(ssh.InheritSignIn);
            ssh = (SshConnection)Edit(ssh, "ssh-key", d =>
            {
                ((CheckBox)d.FindName("SshFolderSignInCheck")).IsChecked = false;
                ((TextBox)d.FindName("SshUsernameBox")).Text = "alice";
                ((TextBox)d.FindName("SshKeyBox")).Text = @"C:\keys\mine";
            });
            Assert.Equal((false, "alice", @"C:\keys\mine"), (ssh.InheritSignIn, ssh.Username, ssh.KeyFile));

            // Taking the key away must not leave its passphrase entry behind as the password for the server.
            ssh.KeyPassphraseResourceId = Guid.NewGuid().ToString();
            void Answer(bool yes, List<string> asked) => Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
            {
                var question = Application.Current.Windows.OfType<ConfirmDialog>().Single();
                asked.Add(question.Title);
                if (yes) Click(Find<Button>(question).First(b => !b.IsCancel));
                else question.Close();
            });
            var asked = new List<string>();
            // The key may also have come from the folder.
            Assert.Null(Edit(new SshConnection { Host = "box", InheritSignIn = true }, "ssh-leaves-folder", d =>
            {
                ((CheckBox)d.FindName("SshFolderSignInCheck")).IsChecked = false;
                Answer(false, asked);
            }));
            Assert.Single(asked);
            asked.Clear();
            Assert.Null(Edit(ssh, "ssh-key-kept", d => { ((TextBox)d.FindName("SshKeyBox")).Text = ""; Answer(false, asked); }));
            var without = (SshConnection)Edit(ssh, "ssh-key-removed", d => { ((TextBox)d.FindName("SshKeyBox")).Text = ""; Answer(true, asked); });
            Assert.Equal((null, null, null), (without.KeyFile, without.PassboltResourceId, without.KeyPassphraseResourceId));
            // A damaged path shows as an empty field: changing only the name must not turn it into a password sign-in.
            ssh.KeyFile = "not a path";
            Assert.Null(Edit(ssh, "ssh-key-damaged", d => { ((TextBox)d.FindName("NameBox")).Text = "new name"; Answer(false, asked); }));
            Assert.Equal(["Sign in with a password?", "Sign in with a password?", "Sign in with a password?"], asked);
        }
        finally { Delete(dir); }
    });

    [Fact]
    public Task ALockWhileTheTerminalStartsStopsTheFirstSignIn() => WindowsDesktop.OnControlThread(() =>
    {
        var connection = new SshConnection { Name = "box", Host = "127.0.0.1", Port = 1, AskForCredentials = true };
        var (services, dialogs, dir) = Create(connection);
        var vm = new MainViewModel(services);
        var window = Offscreen(new MainWindow(vm));
        try
        {
            window.Show();
            vm.OpenConnection(connection);
            window.UpdateLayout();
            services.LockAll(); // the terminal is still starting
            var view = (SshSessionView)vm.SelectedTab!.Content!;
            var frame = new DispatcherFrame();
            var poll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            var started = DateTime.UtcNow;
            poll.Tick += (_, _) => frame.Continue = view.StatusText.Text.StartsWith("Starting", StringComparison.Ordinal) && DateTime.UtcNow - started < TimeSpan.FromSeconds(20);
            poll.Start();
            Dispatcher.PushFrame(frame);
            poll.Stop();
            Assert.Equal("RDP Hero locked. Select Reconnect to sign in.", view.StatusText.Text);
            Assert.Empty(dialogs.CredentialPrompts);
            Assert.True(view.Retry.IsVisible);
        }
        finally
        {
            window.Close();
            Delete(dir);
        }
    });

    [Fact]
    public Task TheSettingsPageOffersAnEarlierPassboltLock() => WindowsDesktop.OnControlThread(() =>
    {
        using var vault = new TestVault();
        var view = new SettingsView(vault.Services, null!, null!, () => { });
        var window = Offscreen(new Window { Content = view, Width = 800, Height = 1000, Background = Brushes.Black, Foreground = Brushes.White });
        try
        {
            window.Show();
            window.UpdateLayout();
            var box = Find<ComboBox>(view).Single(b => System.Windows.Automation.AutomationProperties.GetName(b) == "Lock Passbolt");
            Assert.True(box.IsVisible);
            Assert.Equal(PassboltLock.WithEverything, box.SelectedValue);
            box.SelectedValue = PassboltLock.AfterEachConnection;
            Assert.Equal(PassboltLock.AfterEachConnection, vault.Services.Config.Ui.PassboltLock);
            Render(view, "settings-passbolt");
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task FullScreenKeepsTheProductionFrame() => WindowsDesktop.OnControlThread(() =>
    {
        var owner = Offscreen(new Window { Content = new Grid(), Width = 300, Height = 200 });
        owner.Show();
        var sizes = new List<int>();
        foreach (var environment in new[] { HostEnvironment.None, HostEnvironment.Production })
        {
            var full = new RdpFullScreenWindow("db01", owner, environment) { ShowActivated = false };
            full.Show();
            full.UpdateLayout();
            Assert.Equal(environment == HostEnvironment.Production ? 3 : 0, ((Border)full.Content).BorderThickness.Left);
            sizes.Add(full.PixelSize().Width); // the session gets what is left inside the frame
            full.Detach();
            full.Close();
        }
        owner.Close();
        Assert.InRange(sizes[0] - sizes[1], 6, 24);
    });

    [Fact]
    public Task PastingIntoProductionAlwaysAsks() => WindowsDesktop.OnControlThread(() =>
    {
        var dir = Directory.CreateTempSubdirectory("rdphero-paste-");
        var terminal = new RdpHero.Controls.TerminalControl { Settings = new() { WarnBeforeMultilinePaste = false } };
        var window = Offscreen(new Window { Content = terminal, Width = 700, Height = 400 });
        void Wait(Task task)
        {
            var frame = new DispatcherFrame();
            _ = task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
            Dispatcher.PushFrame(frame);
            task.GetAwaiter().GetResult();
        }
        try
        {
            window.Show();
            Wait(terminal.InitializeAsync(dir.FullName));
            var questions = new List<string>();
            terminal.ConfirmPaste = q => { questions.Add(q); return false; };
            terminal.ReadClipboard = () => "one\ntwo\n";
            Wait(terminal.Web.ExecuteScriptAsync("window.chrome.webview.postMessage({type:'paste'})"));
            Wait(Task.Delay(300));
            Assert.Empty(questions); // switched off, and not production
            terminal.GuardedServer = () => "db01 (db01.corp.local)";
            Wait(terminal.Web.ExecuteScriptAsync("window.chrome.webview.postMessage({type:'paste'})"));
            Wait(Task.Delay(300));
            Assert.Contains("db01 (db01.corp.local) is a PRODUCTION server", Assert.Single(questions));
        }
        finally
        {
            terminal.Close();
            window.Close();
            Delete(dir);
        }
    });
}
