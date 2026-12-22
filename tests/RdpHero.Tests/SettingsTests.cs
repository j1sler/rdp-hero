using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using RdpHero.Controls;
using RdpHero.Models;
using RdpHero.Services;
using RdpHero.ViewModels;
using RdpHero.Views;

namespace RdpHero.Tests;

public sealed class SettingsTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("rdphero-settings-");
    private readonly FakeDialogService _dialogs = new() { ConfirmResponse = true };
    private readonly AppConfig _config = new();
    private readonly AppServices _services;

    public SettingsTests() =>
        _services = new AppServices(_config, new ConfigService(_dir.FullName), new LogService(_dir.FullName), _dialogs);

    public void Dispose()
    {
        try { _dir.Delete(true); } catch (IOException) { }
    }

    private AppConfig Reload() => new ConfigService(_dir.FullName).Load();

    [Fact]
    public void ChangesAreSavedAtOnce()
    {
        using var settings = new SettingsViewModel(_services);
        settings.AutoLockMinutes = 30;
        settings.LockOnMinimize = true;
        settings.ConfirmClose = false;
        settings.RdpDrives = true;
        settings.Terminal.FontSize = 18;

        var saved = Reload();
        Assert.Equal((30, true, false), (saved.Ui.AutoLockMinutes, saved.Ui.LockOnMinimize, saved.Ui.ConfirmClose));
        Assert.True(saved.RdpDefaults.RedirectDrives);
        Assert.Equal(18, saved.Terminal.FontSize);
    }

    [Fact]
    public void OlderAndHandEditedConfigsStayUsable()
    {
        File.WriteAllText(Path.Combine(_dir.FullName, "config.json"), """{"Ui":{"AutoLockMinutes":7},"RdpDefaults":null}""");
        var old = Reload();
        Assert.True(old.Ui.ConfirmClose);
        Assert.False(old.RdpDefaults.RedirectClipboard);
        Assert.Equal(TerminalSettings.DefaultFont, old.Terminal.FontFamily);

        File.WriteAllText(Path.Combine(_dir.FullName, "config.json"),
            """{"Terminal":{"FontSize":4000,"Scrollback":-1,"FontFamily":"x'; } body { background: url(//evil)"}}""");
        var odd = Reload().Terminal;
        Assert.Equal((32, 100, TerminalSettings.DefaultFont), (odd.FontSize, odd.Scrollback, odd.FontFamily));

        _config.Ui.AutoLockMinutes = 7; // not in the list: still shown and selectable
        using var settings = new SettingsViewModel(_services);
        Assert.Contains(settings.AutoLockChoices, c => c is { Value: 7, Text: "7 min" });
        Assert.Equal("Never", settings.AutoLockChoices[^1].Text);
    }

    [Fact]
    public void RemovingPassboltDeletesTheKeyAndForgetsTheServer()
    {
        using (var key = new SecretValue("key")) _services.KeyStore.Save(key);
        Assert.StartsWith(_dir.FullName, _services.KeyStore.KeyFilePath); // never the real one
        var passbolt = _config.Passbolt; // the API client holds this instance
        passbolt.ServerUrl = "https://passbolt.test";
        passbolt.UserId = Guid.NewGuid().ToString();
        passbolt.PinnedServerKeyFingerprint = "ABCD1234";
        passbolt.KeyImported = true;
        _services.Credentials.SetPassword(Guid.NewGuid(), new SecretValue("typed"));
        using var settings = new SettingsViewModel(_services);
        Assert.Equal(("Set up, locked", "Unlock", "ABCD 1234"),
            (settings.PassboltState, settings.PassboltAction, settings.PassboltFingerprint));

        _dialogs.ConfirmResponse = false;
        settings.RemovePassboltCommand.Execute(null);
        Assert.True(_services.KeyStore.Exists);

        _dialogs.ConfirmResponse = true;
        settings.RemovePassboltCommand.Execute(null);
        Assert.False(_services.KeyStore.Exists);
        Assert.Same(passbolt, _config.Passbolt);
        Assert.Null(passbolt.ServerUrl);
        Assert.Null(Reload().Passbolt.PinnedServerKeyFingerprint);
        Assert.True(_services.Credentials.IsEmpty); // it locked
        Assert.Equal(("Not set up", "Set up", false),
            (settings.PassboltState, settings.PassboltAction, settings.RemovePassboltCommand.CanExecute(null)));
    }

    [Fact]
    public void RemovedHostKeyIsAskedForAgain()
    {
        _services.HostKeys.Add("box", 22, "old", "ssh-ed25519");
        _services.HostKeys.Add("other", 22, "fp", "ssh-ed25519");
        Assert.False(_services.HostKeys.Verify("box", 22, "new", "ssh-ed25519", (_, _) => true)); // blocked
        using var settings = new SettingsViewModel(_services);

        settings.RemoveHostKeyCommand.Execute(settings.HostKeys.Single(k => k.Server == "box:22"));
        Assert.Equal("other:22", Assert.Single(settings.HostKeys).Server);
        bool asked = false;
        Assert.True(_services.HostKeys.Verify("box", 22, "new", "ssh-ed25519", (_, _) => asked = true));
        Assert.True(asked);

        // A key that changed since the list was drawn is not the one the user agreed to remove.
        Assert.False(_services.HostKeys.Remove("box:22", "old"));
        Assert.True(_services.HostKeys.TryGetKnown("box", 22, out _));
    }

    [Fact]
    public void UnreadableHostKeysAreExplained()
    {
        File.WriteAllText(Path.Combine(_dir.FullName, "known_hosts.json"), "not json");
        using var settings = new SettingsViewModel(_services);
        Assert.Contains("Repair", settings.HostKeysNote);
        Assert.Empty(settings.HostKeys);
    }

    [Fact]
    public void ApprovedServersCanBeForgotten()
    {
        using var settings = new SettingsViewModel(_services);
        Assert.False(settings.ForgetApprovedServersCommand.CanExecute(null));
        _config.DefaultAccountServers.Add("x@srv01:3389");
        settings.Refresh();
        settings.ForgetApprovedServersCommand.Execute(null);
        Assert.Empty(Reload().DefaultAccountServers);
    }

    [Fact]
    public void NewRdpConnectionsStartWithTheDefaults()
    {
        _config.RdpDefaults.RedirectClipboard = true;
        _config.RdpDefaults.MultiMonitor = true;
        new MainViewModel(_services).NewRdpConnectionCommand.Execute(null);
        var offered = Assert.IsType<RdpConnection>(_dialogs.LastEditedNode);
        Assert.Equal((true, true, false, false),
            (offered.RedirectClipboard, offered.MultiMonitor, offered.RedirectDrives, offered.RedirectPrinters));
    }
}

[Collection(WindowsDesktop.Name)]
public sealed class SettingsUiTests
{
    private sealed class LiveSession : UserControl, ISessionView
    {
        public bool Cleaned;
        public bool IsConnected => !Cleaned;
        public void Cleanup() => Cleaned = true;
    }

    internal static void Wait(Task task)
    {
        var frame = new DispatcherFrame();
        _ = task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }

    internal static async Task Until(Func<bool> condition, string what)
    {
        for (int i = 0; i < 250; i++)
        {
            if (condition()) return;
            await Task.Delay(20);
        }
        Assert.Fail("Timed out: " + what);
    }

    private static (AppServices, MainViewModel, FakeDialogService, DirectoryInfo) Create()
    {
        var dir = Directory.CreateTempSubdirectory("rdphero-settings-ui-");
        var dialogs = new FakeDialogService();
        var services = new AppServices(new AppConfig(), new ConfigService(dir.FullName), new LogService(dir.FullName), dialogs);
        return (services, new MainViewModel(services), dialogs, dir);
    }

    [Fact]
    public Task SettingsTabOpensOnceAndLeavesTreeShortcutsAlone() => WindowsDesktop.OnControlThread(() =>
    {
        var (services, vm, dialogs, dir) = Create();
        services.Config.Connections.Add(new FolderNode("Keep me"));
        services.HostKeys.Add("switch01.example.com", 22, "bm90IGEgcmVhbCBmaW5nZXJwcmludA", "ssh-ed25519");
        vm.RebuildTree();
        vm.SelectedNode = vm.RootNodes[0];
        var window = new MainWindow(vm) { ShowInTaskbar = false, Opacity = 0, ShowActivated = false };
        try
        {
            window.Show();
            ((Button)window.FindName("SettingsButton")).Command.Execute(null);
            vm.OpenSettingsCommand.Execute(null);
            window.UpdateLayout();
            var view = Assert.IsType<SettingsView>(Assert.Single(vm.Tabs).Content);

            var toggles = Find<Wpf.Ui.Controls.ToggleSwitch>(view).ToList();
            Assert.Equal(12, toggles.Count);
            Assert.All(toggles, t => Assert.False(string.IsNullOrEmpty(System.Windows.Automation.AutomationProperties.GetName(t))));
            var minimize = toggles.Single(t => System.Windows.Automation.AutomationProperties.GetName(t) == "Lock when minimized");
            minimize.IsChecked = true;
            Assert.True(services.Config.Ui.LockOnMinimize); // the switch really is bound
            Assert.All(Find<ComboBox>(view), c => Assert.NotNull(c.SelectedItem));

            foreach (var key in new[] { Key.Delete, Key.Enter, Key.F2 })
            {
                var e = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(view)!, 0, key) { RoutedEvent = Keyboard.KeyDownEvent };
                view.RaiseEvent(e);
                Assert.True(e.Handled, $"{key} reached the connection tree");
            }
            Assert.Equal(0, dialogs.ConfirmCount);

            services.Credentials.SetPassword(Guid.NewGuid(), new SecretValue("typed"));
            window.WindowState = WindowState.Minimized;
            Assert.True(services.Credentials.IsEmpty);
        }
        finally
        {
            window.Close();
            try { dir.Delete(true); } catch (IOException) { }
        }
    });

    [Fact]
    public Task ClosingALiveSessionAsksFirst() => WindowsDesktop.OnControlThread(() =>
    {
        var (services, vm, dialogs, dir) = Create();
        var session = new LiveSession();
        var tab = new TabItemViewModel(new SshConnection { Name = "box" }) { Content = session };
        vm.Tabs.Add(tab);
        var window = new MainWindow(vm) { ShowInTaskbar = false, Opacity = 0, ShowActivated = false };
        try
        {
            window.Show();
            vm.CloseTabCommand.Execute(tab); // No
            window.Close();
            Assert.True(window.IsVisible);
            Assert.False(session.Cleaned);
            Assert.Equal(2, dialogs.ConfirmCount);

            services.Config.Ui.ConfirmClose = false;
            vm.CloseTabCommand.Execute(tab);
            Assert.True(session.Cleaned);
            Assert.Empty(vm.Tabs);
            Assert.Equal(2, dialogs.ConfirmCount);
        }
        finally
        {
            window.Close();
            Assert.False(window.IsVisible); // nothing live: closes without a question
            try { dir.Delete(true); } catch (IOException) { }
        }
    });

    [Fact]
    public Task TerminalFollowsSettingsAndGuardsTheClipboard() => WindowsDesktop.OnControlThread(() =>
    {
        var dir = Directory.CreateTempSubdirectory("rdphero-clip-");
        string clipboard = "";
        var questions = new List<string>();
        bool answer = false;
        var input = new System.Text.StringBuilder();
        var settings = new TerminalSettings { FontSize = 20 };
        var terminal = new TerminalControl
        {
            Settings = settings,
            ReadClipboard = () => clipboard,
            WriteClipboard = text => clipboard = text,
            ConfirmPaste = q => { questions.Add(q); return answer; },
        };
        var window = new Window { Content = terminal, Width = 900, Height = 600, ShowInTaskbar = false, ShowActivated = false,
            Left = -30000, Top = -30000, WindowStartupLocation = WindowStartupLocation.Manual };
        string Script(string code)
        {
            var task = terminal.Web.ExecuteScriptAsync(code);
            Wait(task);
            return task.Result;
        }
        const string RightClick = "document.querySelector('.xterm-screen').dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, button: 2 }))";
        try
        {
            window.Show();
            var start = terminal.InitializeAsync(dir.FullName);
            Wait(start);
            terminal.InputReceived += text => input.Append(text);
            var size = start.Result;
            Assert.Equal("20", Script("term.options.fontSize"));

            // A smaller font at once, and the server hears about the new size.
            (int Cols, int Rows) resized = default;
            terminal.ResizeReceived += (cols, rows) => resized = (cols, rows);
            settings.FontSize = 10;
            settings.Scrollback = 1000;
            Wait(Until(() => resized.Cols > size.Cols && resized.Rows > size.Rows, "resize"));
            Assert.Equal("1000", Script("term.options.scrollback"));

            // One line: pasted without a question.
            clipboard = "ls -la";
            Script(RightClick);
            Wait(Until(() => input.Length > 0, "paste"));
            Assert.Equal("ls -la", input.ToString());
            Assert.Empty(questions);

            // Line breaks: No pastes nothing, by right-click and by the browser's own paste.
            clipboard = "echo one\r\necho two\r\n";
            Script(RightClick);
            Script("document.querySelector('textarea').dispatchEvent(new ClipboardEvent('paste', { bubbles: true, cancelable: true }))");
            Wait(Until(() => questions.Count == 2, "questions"));
            Assert.Contains("2 lines", questions[0]);
            Assert.Equal("ls -la", input.ToString());
            answer = true;
            Script(RightClick);
            Wait(Until(() => input.Length > 6, "confirmed paste"));
            Assert.Equal("ls -laecho one\recho two\r", input.ToString());

            // Right-click with a selection copies it instead.
            terminal.Write("copy me");
            Wait(Until(() => terminal.IsDrained, "output"));
            Script("term.select(0, 0, 7)");
            Script(RightClick);
            Wait(Until(() => clipboard == "copy me", "copy"));
            Assert.Equal("false", Script("term.hasSelection()"));

            // Switched off: the click does nothing.
            settings.RightClickPaste = false;
            Wait(Until(() => Script("settings.rightClickPaste") == "false", "option"));
            int before = input.Length;
            Script(RightClick);
            Wait(Task.Delay(200));
            Assert.Equal(before, input.Length);
        }
        finally
        {
            terminal.Close();
            window.Close();
            settings.FontSize = 12; // a closed terminal no longer listens
            try { dir.Delete(true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    });

    internal static IEnumerable<T> Find<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var inner in Find<T>(child)) yield return inner;
        }
    }
}
