using System.IO;
using System.Windows.Threading;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using RdpHero.Services;
using RdpHero.ViewModels;
using RdpHero.Views;
using System.Windows;
using System.Windows.Forms.Integration;
using RdpHero.Controls;
using RdpHero.Models;

namespace RdpHero.Tests;

[Collection(WindowsDesktop.Name)]
public sealed class WindowsPrototypeTests
{
    [Fact]
    public Task ConfigureRealActiveXWithoutConnecting() => WindowsDesktop.OnControlThread(() =>
    {
        foreach (var mode in new[] { "Passbolt", "Guard", "Admin", "Multi" })
        {
            using var host = new RdpHost();
            using var container = new WindowsFormsHost { Child = host };
            var window = new Window { Content = container, ShowInTaskbar = false, Opacity = 0, ShowActivated = false };
            try
            {
                window.Show();
                window.UpdateLayout();
                host.CreateControl();
                host.Configure(new RdpConnection
                {
                    Host = "test.invalid",
                    RemoteCredentialGuard = mode == "Guard",
                    MultiMonitor = mode == "Multi",
                    RestrictedAdmin = mode == "Admin"
                }, 1280, 800);
                host.ClearPassword();
            }
            finally { window.Close(); }
        }
    });

    [Fact]
    public Task FullScreenMovesTheLiveControlWithoutRecreatingIt() => WindowsDesktop.OnControlThread(() =>
    {
        using var host = new RdpHost();
        var container = new WindowsFormsHost { Child = host };
        var panel = new Grid();
        panel.Children.Add(container);
        var window = new Window { Content = panel, Width = 900, Height = 600, ShowInTaskbar = false, ShowActivated = false,
            Left = -30000, Top = -30000, WindowStartupLocation = WindowStartupLocation.Manual };
        RdpFullScreenWindow? full = null;
        try
        {
            window.Show();
            window.UpdateLayout();
            host.CreateControl();
            host.Configure(new RdpConnection { Name = "lab", Host = "test.invalid" }, 1280, 800, 150);
            Assert.True(host.ContainerHandlesFullScreen);
            var handle = host.Handle;

            panel.Children.Remove(container);
            full = new RdpFullScreenWindow("lab - RDP Hero", new Rect(0, 0, 900, 600)) { ShowActivated = false };
            full.Host(container);
            full.Show();
            full.UpdateLayout();
            Assert.Equal(WindowState.Maximized, full.WindowState);
            Assert.Equal(handle, host.Handle);
            Assert.True(host.IsHandleCreated);
            var (width, height, _) = full.PixelSize();
            var screen = System.Windows.Forms.Screen.FromHandle(new System.Windows.Interop.WindowInteropHelper(full).Handle).Bounds;
            Assert.True(width == screen.Width && height == screen.Height,
                $"full screen is {width}x{height}, monitor is {screen.Width}x{screen.Height}");
            Assert.False(host.TryResizeSession(width, height, 100)); // not connected: refused, not thrown

            Assert.Same(container, full.Detach());
            full.Close();
            panel.Children.Add(container);
            window.UpdateLayout();
            Assert.Equal(handle, host.Handle);
            Assert.True(host.IsHandleCreated);
        }
        finally
        {
            full?.Detach();
            full?.Close();
            window.Close();
            container.Dispose();
        }
    });

    [Fact]
    public Task DetachedWindowKeepsTheControlAndClosingMeansDock() => WindowsDesktop.OnControlThread(() =>
    {
        using var host = new RdpHost();
        var container = new WindowsFormsHost { Child = host };
        var panel = new Grid();
        panel.Children.Add(container);
        var main = new Window { Content = panel, Width = 900, Height = 600, ShowInTaskbar = false, ShowActivated = false,
            Left = -30000, Top = -30000, WindowStartupLocation = WindowStartupLocation.Manual };
        RdpDetachedWindow? detached = null;
        try
        {
            main.Show();
            main.UpdateLayout();
            host.CreateControl();
            host.Configure(new RdpConnection { Name = "lab", Host = "test.invalid" }, 1280, 800);
            var handle = host.Handle;

            detached = new RdpDetachedWindow("lab - RDP Hero", main) { ShowActivated = false };
            int dockRequests = 0;
            detached.DockRequested += () => dockRequests++;
            detached.Show();
            panel.Children.Remove(container);
            detached.Display.Children.Add(container);
            detached.UpdateLayout();
            Assert.Equal(handle, host.Handle);
            Assert.True(detached.Display.ActualWidth > 0);

            detached.Close(); // the user closes the window: it must stay open and ask to dock
            var frame = new DispatcherFrame();
            detached.Dispatcher.BeginInvoke(DispatcherPriority.Background, () => frame.Continue = false);
            Dispatcher.PushFrame(frame);
            Assert.True(detached.IsVisible);
            Assert.Equal(1, dockRequests);

            detached.Display.Children.Remove(container);
            panel.Children.Add(container);
            detached.CloseForGood();
            main.UpdateLayout();
            Assert.False(detached.IsVisible);
            Assert.Equal(handle, host.Handle);
            Assert.True(host.IsHandleCreated);
        }
        finally
        {
            detached?.CloseForGood();
            main.Close();
            container.Dispose();
        }
    });

    [Fact]
    public Task ShellCommandsAndTabs() => WindowsDesktop.OnControlThread(() =>
    {
        var dir = Directory.CreateTempSubdirectory("rdphero-ui-");
        var app = Application.Current;
        var dialogs = new FakeDialogService();
        var services = new AppServices(new AppConfig(), new ConfigService(dir.FullName),
            new LogService(dir.FullName), dialogs);
        var vm = new MainViewModel(services);
        var window = new MainWindow(vm) { ShowInTaskbar = false, Opacity = 0, ShowActivated = false };
        try
        {
            window.Show();
            window.UpdateLayout();
            Render((FrameworkElement)window.Content, "shell");
            var previewButton = (Button)window.FindName("PreviewButton");
            previewButton.Command.Execute(null);
            window.UpdateLayout();
            var preview = Assert.IsType<TerminalPreview>(vm.SelectedTab!.Content);
            var frame = new DispatcherFrame();
            _ = preview.Ready.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
            Dispatcher.PushFrame(frame);
            preview.Ready.GetAwaiter().GetResult();
            vm.CloseSelectedTabCommand.Execute(null);
            window.UpdateLayout();

            foreach (var profile in new ConnectionNode[] { new RdpConnection(), new SshConnection(), new SerialConnection() })
            {
                var dialog = new RdpHero.Views.Dialogs.ConnectionEditDialog(profile)
                    { ShowActivated = false, Left = -30000, Top = -30000, WindowStartupLocation = WindowStartupLocation.Manual };
                dialog.Show();

                dialog.UpdateLayout();
                Render(dialog, profile.KindLabel);
                dialog.Close();
                profile.Name = profile switch
                {
                    SshConnection => "Core switch",
                    RdpConnection => "Hyper-V",
                    _ => "Console"
                };
                dialogs.EditConnectionResponse = profile;
                var button = (Button)window.FindName(("New" + profile.KindLabel) switch
                {
                    "NewRDP" => "NewRdp",
                    "NewSSH" => "NewSsh",
                    _ => "NewSerial"
                });
                Assert.True(button.IsVisible);
                Assert.NotNull(button.Command);
                button.Command.Execute(null);
            }
            // The real Yes/No window: Yes trusts, and closing it (what a lock does) means No.
            var real = new WpfDialogService();
            real.SetOwner(window);
            bool Ask(Action<RdpHero.Views.Dialogs.ConfirmDialog> answer)
            {
                app.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
                    answer(app.Windows.OfType<RdpHero.Views.Dialogs.ConfirmDialog>().Single()));
                return real.Confirm("Unknown host key", "The host key of box:22 is not known yet.\n\nSHA-256 fingerprint:\n" +
                    "bm90IGEgcmVhbCBmaW5nZXJwcmludA\n\nCompare it with the server console, then trust and save it?");
            }
            Assert.False(Ask(d => { Render((FrameworkElement)d.Content, "confirm"); d.Close(); }));
            Assert.True(Ask(d => ((StackPanel)((StackPanel)d.Content).Children[1]).Children.OfType<Button>().First()
                .RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent))));

            Assert.Equal(3, vm.RootNodes.Count);
            vm.OpenConnection(vm.RootNodes[0].Node);
            window.UpdateLayout();
            Assert.IsType<RdpSessionView>(vm.SelectedTab!.Content);
            vm.OpenConnection(vm.RootNodes[1].Node);
            window.UpdateLayout();
            Assert.IsType<SshSessionView>(vm.SelectedTab!.Content);
            Render((FrameworkElement)window.Content, "tabs");
            vm.PrevTabCommand.Execute(null);
            Assert.IsType<RdpSessionView>(vm.SelectedTab!.Content);
            vm.CloseSelectedTabCommand.Execute(null);
            vm.CloseSelectedTabCommand.Execute(null);
            Assert.Empty(vm.Tabs);
        }
        finally
        {
            window.Close();
            // The WebView2 process may release the isolated profile after the window closes.
            try { dir.Delete(true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    });

    [Fact]
    public Task TerminalDrawsMoreOutputThanItsQueueHoldsWithoutLosingAny() => WindowsDesktop.OnControlThread(() =>
    {
        var dir = Directory.CreateTempSubdirectory("rdphero-term-");
        var terminal = new TerminalControl();
        var window = new Window { Content = terminal, Width = 900, Height = 600, ShowInTaskbar = false, ShowActivated = false,
            Left = -30000, Top = -30000, WindowStartupLocation = WindowStartupLocation.Manual };

        T Wait<T>(Task<T> task)
        {
            var frame = new DispatcherFrame();
            _ = task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
            Dispatcher.PushFrame(frame);
            return task.GetAwaiter().GetResult();
        }
        async Task<int> Drain()
        {
            while (!terminal.IsDrained) await Task.Delay(20);
            return 0;
        }

        try
        {
            window.Show();
            var (cols, rows) = Wait(terminal.InitializeAsync(dir.FullName));
            Assert.True(cols > 20 && rows > 5, $"{cols}x{rows}"); // the page laid itself out

            // 6 MB from a reader thread, more than the queue: it is held back instead of losing lines.
            var line = System.Text.Encoding.UTF8.GetBytes(new string('x', 62) + "\r\n");
            var chunk = Enumerable.Repeat(line, 512).SelectMany(b => b).ToArray();
            Wait(Task.Run(() =>
            {
                for (int i = 0; i < 192; i++) terminal.Write(chunk);
                terminal.Write("last line");
                return 0;
            }));
            Wait(Drain());
            string tail = Wait(terminal.Web.ExecuteScriptAsync(
                "(() => { const b = term.buffer.active; let t = []; for (let i = 0; i < b.length; i++) t.push(b.getLine(i).translateToString(true)); " +
                "return [t.filter(l => l.includes('skipped')).length, t[b.baseY + b.cursorY]].join('|'); })()"));
            Assert.Equal("\"0|last line\"", tail);
            // The page refuses script that is not one of the bundled files.
            string inline = Wait(terminal.Web.ExecuteScriptAsync(
                "(() => { const s = document.createElement('script'); s.textContent = 'window.injected = 1'; document.body.append(s); return window.injected === undefined; })()"));
            Assert.Equal("true", inline);

            // A page that dies is reported, so the session behind it can be closed.
            var failed = new TaskCompletionSource<int>();
            terminal.Failed += () => failed.TrySetResult(0);
            using (var browser = System.Diagnostics.Process.GetProcessById((int)terminal.Web.CoreWebView2.BrowserProcessId))
                browser.Kill();
            Wait(failed.Task.WaitAsync(TimeSpan.FromSeconds(10)));
            terminal.Write("ignored"); // must neither throw nor wait
        }
        finally
        {
            terminal.Close();
            window.Close();
            try { dir.Delete(true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    });

    private static void Render(FrameworkElement element, string name)
    {
        string? path = Environment.GetEnvironmentVariable("RDPHERO_RENDER");
        if (path == null) return;
        var target = new RenderTargetBitmap((int)element.ActualWidth, (int)element.ActualHeight,
            96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        target.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(target));
        using var file = File.Create(Path.Combine(path, name + ".png"));
        encoder.Save(file);
    }
}

/// <summary>Tests that open windows run one after another.</summary>
[CollectionDefinition(Name)]
public sealed class WindowsDesktop
{
    public const string Name = "Windows desktop";

    // All of them share one UI thread with the app's resources, like the real program. .NET caches COM type information from the
    // first thread that uses the control; it becomes invalid when that thread ends.
    private static readonly Lazy<Dispatcher> ControlThread = new(() =>
    {
        var started = new TaskCompletionSource<Dispatcher>();
        var thread = new Thread(() =>
        {
            var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown, ResourcesOnly = true };
            app.InitializeComponent();
            App.ApplyAccent();
            started.SetResult(app.Dispatcher);
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return started.Task.GetAwaiter().GetResult();
    });

    internal static Task OnControlThread(Action run, int seconds = 60) =>
        ControlThread.Value.InvokeAsync(run).Task.WaitAsync(TimeSpan.FromSeconds(seconds));
}
