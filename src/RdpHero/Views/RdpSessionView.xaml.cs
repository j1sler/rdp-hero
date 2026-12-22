using System.Windows;
using System.Windows.Controls;
using System.Windows.Forms.Integration;
using System.Windows.Media;
using System.Windows.Threading;
using RdpHero.Controls;
using RdpHero.Models;
using RdpHero.Services;

namespace RdpHero.Views;

/// <summary>
/// One RDP tab. The live control (inside <see cref="_container"/>) lives in a "home" panel: the
/// tab's own display, or the display of a detached window. Full screen borrows it from home and
/// gives it back. It is moved between windows, never recreated, so the session stays connected.
/// </summary>
public partial class RdpSessionView : UserControl, ISessionView
{
    private readonly RdpConnection _profile;
    private readonly AppServices _services;
    private readonly CancellationTokenSource _closed = new();
    private readonly DispatcherTimer _resizeDebounce = new() { Interval = TimeSpan.FromMilliseconds(450) };
    private WindowsFormsHost? _container;
    private RdpHost? _host;
    private RdpFullScreenWindow? _fullScreen;
    private RdpDetachedWindow? _detached;
    private bool _loggedIn;
    private IDisposable? _pendingSignIn;
    private bool _dynamicResize = true;

    public RdpSessionView(RdpConnection connection, AppServices services)
    {
        InitializeComponent();
        _profile = connection;
        _services = services;
        Loaded += FirstLoad;
        Display.SizeChanged += (_, _) => { if (Home == Display) RestartResizeTimer(); };
        _resizeDebounce.Tick += (_, _) =>
        {
            _resizeDebounce.Stop();
            ResizeSessionToDisplay();
        };
    }

    public bool IsConnected => _host != null && _loggedIn;

    /// <summary>Where the control lives when it is not full screen.</summary>
    private Grid Home => _detached?.Display ?? Display;

    /// <summary>Status line, shown in the tab and, when detached, in the detached window too.</summary>
    private string Status
    {
        set
        {
            StatusText.Text = value;
            if (_detached != null) _detached.Status.Text = value;
        }
    }

    private void FirstLoad(object sender, RoutedEventArgs e)
    {
        Loaded -= FirstLoad;
        Connect(sender, e);
    }

    // Registered from the click until the server accepts the sign-in (or the attempt ends). A lock ends the
    // attempt at any point in between; a signed-in session stays open.
    private void EndSignIn()
    {
        _pendingSignIn?.Dispose();
        _pendingSignIn = null;
    }

    private async void Connect(object sender, RoutedEventArgs e)
    {
        if (_host != null)
        {
            ReleaseHost();
            Status = "Disconnected";
            return;
        }

        ConnectButton.IsEnabled = false;
        var profile = NodeCloner.Snapshot(_profile);
        using var attemptEnd = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
        var ct = attemptEnd.Token;
        bool starting = true;
        SignInResult? signIn = null;
        _pendingSignIn = _services.BeginSignIn(() =>
        {
            if (starting) attemptEnd.Cancel();
            ReleaseHost();
            Status = LockedStatus;
        });
        try
        {
            Status = $"Checking the certificate of {profile.Host}...";
            if (!await _services.RdpTrust.AllowAsync(profile, ct))
            {
                Status = ct.IsCancellationRequested ? LockedStatus : "Not connected: the server's certificate was not accepted";
                return;
            }

            ct.ThrowIfCancellationRequested();
            bool windowsAuth = profile.RemoteCredentialGuard || profile.RestrictedAdmin;
            if (!windowsAuth)
            {
                signIn = await _services.Login.GetRdpSignInAsync(profile, text => Status = text, ct);
                if (signIn == null)
                {
                    Status = "Sign-in cancelled";
                    return;
                }
            }

            ct.ThrowIfCancellationRequested();
            string who = signIn == null ? "your Windows sign-in" : $"{signIn.LoginName} ({signIn.Source})";
            Status = $"Connecting to {profile.Host}:{profile.Port} as {who}...";
            var host = new RdpHost();
            _host = host;
            _loggedIn = false;
            _dynamicResize = true;
            _container = new WindowsFormsHost { Child = host };
            Home.Children.Add(_container);
            Home.UpdateLayout();
            host.CreateControl();
            var (width, height, scale) = DisplayPixels();
            _services.Log.Info($"{LogService.Tag(profile)}: starting at {width}x{height} at {scale}%.");
            host.Configure(profile, width, height, scale);
            var attempt = signIn;
            host.Start(profile, signIn, () => Dispatcher.BeginInvoke(() =>
            {
                if (_host != host) return;
                _loggedIn = true;
                EndSignIn();
                UpdateButtons();
                Status = $"Connected to {profile.Host} as {who}";
                _services.Log.Info($"{LogService.Tag(profile)}: logged in.");
                if (!host.ClearPassword()) _services.Log.Info($"{LogService.Tag(profile)}: the control had already released the password.");
                ResizeSessionToDisplay();
            }), reason => Dispatcher.BeginInvoke(() =>
            {
                if (_host != host) return;
                if (!_loggedIn && attempt != null) _services.Login.ReportFailedSignIn(attempt, profile.Id);
                string? text = host.DescribeDisconnect(reason) ?? KnownDisconnect(reason);
                string detail = text != null ? $" {text}" : "";
                _services.Log.Warn($"{LogService.Tag(profile)}: disconnected, code {reason}, logged in: {_loggedIn}.");
                bool noDomain = attempt != null && string.IsNullOrEmpty(attempt.Domain) &&
                                !attempt.Username.Contains('\\') && !attempt.Username.Contains('@');
                string message = _loggedIn
                    ? $"Disconnected from {profile.Host} (RDP code {reason}).{detail}"
                    : $"Could not sign in to {profile.Host} (RDP code {reason}).{detail}" + (noDomain
                        ? $" No domain was sent for \"{attempt!.Username}\", so Windows used this PC's account domain. " +
                          @"Add it as DOMAIN\user in the account or Passbolt entry, or set the connection's domain."
                        : " Check the username and password, then Connect again.");
                ReleaseHost();
                Status = message;
            }),
            requestFullScreen: () => Dispatcher.BeginInvoke(() => { if (_host == host) EnterFullScreen(); }),
            requestLeaveFullScreen: () => Dispatcher.BeginInvoke(() => { if (_host == host) ExitFullScreen(); }));
            ConnectButton.Content = "Disconnect";
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            if (!_closed.IsCancellationRequested) Status = LockedStatus;
        }
        catch (RdpServerException ex)
        {
            _services.Log.Error($"{LogService.Tag(profile)}: server check failed", ex);
            Status = ex.Message;
        }
        catch (Exception ex)
        {
            ReleaseHost();
            _services.Log.Error("RDP session failed", ex);
            Status = $"RDP - {ex.Message} (0x{ex.HResult:X8})";
        }
        finally
        {
            starting = false;
            if (_host == null) EndSignIn();
            signIn?.Password.Dispose();
            ConnectButton.IsEnabled = true;
        }
    }

    private const string LockedStatus = "Sign-in stopped because RDP Hero locked";

    // Fallback when Windows returns no description (seen with mstscax for NLA failures).
    private static string? KnownDisconnect(int reason) => reason switch
    {
        2055 => "Windows did not accept the username, domain or password (logon failure).",
        _ => null,
    };

    private void UpdateButtons()
    {
        bool live = _host != null && _loggedIn;
        FullScreenButton.IsEnabled = live && _fullScreen == null;
        DetachButton.IsEnabled = live && _fullScreen == null && _detached == null;
        DetachedNote.Visibility = _detached != null ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Moves the control from wherever it is into <paramref name="target"/>.</summary>
    private void MoveContainer(Panel target)
    {
        if (_container == null) return;
        if (_container.Parent is Panel current && current != target) current.Children.Remove(_container);
        if (_container.Parent == null) target.Children.Add(_container);
    }

    // ------------------------------------------------------------ detach

    private void Detach(object sender, RoutedEventArgs e) => Detach();

    private void BringBack(object sender, RoutedEventArgs e) => Dock();

    /// <summary>Moves the live session into its own movable window (opens on another monitor if any).</summary>
    private void Detach()
    {
        if (_host == null || _container == null || _detached != null || _fullScreen != null) return;
        var window = new RdpDetachedWindow($"{_profile.Name} - RDP Hero", Window.GetWindow(this));
        _detached = window;
        window.DockRequested += Dock;
        window.FullScreenRequested += EnterFullScreen;
        window.DisconnectRequested += () =>
        {
            ReleaseHost();
            Status = "Disconnected";
        };
        window.Status.Text = StatusText.Text;
        window.Display.SizeChanged += (_, _) => { if (Home == window.Display) RestartResizeTimer(); };
        window.Show();
        MoveContainer(window.Display);
        window.Activate();
        _host.Focus();
        UpdateButtons();
        _services.Log.Info($"{LogService.Tag(_profile)}: detached into its own window.");
        Dispatcher.BeginInvoke(DispatcherPriority.Background, ResizeSessionToDisplay);
    }

    /// <summary>Puts a detached session back into its tab and closes the window.</summary>
    private void Dock()
    {
        var window = _detached;
        if (window == null) return;
        if (_fullScreen != null) ExitFullScreen();
        _detached = null;
        MoveContainer(Display);
        window.CloseForGood();
        UpdateButtons();
        Window.GetWindow(this)?.Activate();
        Display.UpdateLayout();
        ResizeSessionToDisplay();
    }

    // ------------------------------------------------------------ full screen

    private void FullScreen(object sender, RoutedEventArgs e) => EnterFullScreen();

    private void EnterFullScreen()
    {
        if (_host == null || _container == null || _fullScreen != null) return;
        if (!_host.ContainerHandlesFullScreen)
        {
            _host.SetFullScreen(true); // "All monitors": the control spans every screen itself
            return;
        }

        // Full screen on the monitor the session is on now: the tab's window or the detached one.
        var owner = Window.GetWindow(Home);
        var window = new RdpFullScreenWindow($"{_profile.Name} - RDP Hero", owner);
        _fullScreen = window;
        window.ExitRequested += ExitFullScreen;
        window.DisconnectRequested += () =>
        {
            ExitFullScreen();
            ReleaseHost();
            Status = "Disconnected";
        };
        Home.Children.Remove(_container);
        window.Host(_container);
        window.Show();
        window.Activate();
        window.UpdateLayout();
        _host.SetFullScreen(true); // keyboard hooking: Windows key, Alt+Tab go to the server
        _host.Focus();
        UpdateButtons();
        // The window settles to the monitor size after maximizing.
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (_fullScreen == window) ResizeSession(window.PixelSize());
        });
    }

    private void ExitFullScreen()
    {
        var window = _fullScreen;
        if (window == null) return;
        _fullScreen = null;
        var container = window.Detach();
        _host?.SetFullScreen(false);
        if (container != null && container == _container) MoveContainer(Home);
        window.Close();
        UpdateButtons();
        Window.GetWindow(Home)?.Activate();
        Home.UpdateLayout();
        ResizeSessionToDisplay();
    }

    // ------------------------------------------------------------- resizing

    private void RestartResizeTimer()
    {
        _resizeDebounce.Stop();
        if (_loggedIn && _dynamicResize) _resizeDebounce.Start();
    }

    private void ResizeSessionToDisplay()
    {
        if (_fullScreen != null || Home.ActualWidth < 1 || Home.ActualHeight < 1) return;
        ResizeSession(DisplayPixels());
    }

    private void ResizeSession((int Width, int Height, uint Scale) size)
    {
        if (_host == null || !_loggedIn || !_dynamicResize || !_host.ContainerHandlesFullScreen) return;
        if (_host.TryResizeSession(size.Width, size.Height, size.Scale))
        {
            _services.Log.Info($"{LogService.Tag(_profile)}: session resized to {size.Width}x{size.Height} at {size.Scale}%.");
        }
        else
        {
            _dynamicResize = false; // older server: smart sizing scales instead
            _services.Log.Info($"{LogService.Tag(_profile)}: server refused {size.Width}x{size.Height} at {size.Scale}%; using smart sizing.");
        }
    }

    // Physical pixels and scale of the home panel's monitor (the detached window may be on another one).
    private (int Width, int Height, uint Scale) DisplayPixels()
    {
        var home = Home;
        var dpi = VisualTreeHelper.GetDpi(home);
        return ((int)(home.ActualWidth * dpi.DpiScaleX), (int)(home.ActualHeight * dpi.DpiScaleY),
            (uint)Math.Round(dpi.DpiScaleX * 100));
    }

    private void ReleaseHost()
    {
        _resizeDebounce.Stop();
        EndSignIn();
        if (_fullScreen != null) ExitFullScreen();
        if (_detached != null) Dock(); // a disconnected session always returns to its tab
        var host = _host;
        _host = null;
        _loggedIn = false;
        try { host?.DisconnectSession(); }
        catch (Exception ex) { _services.Log.Error("RDP disconnect failed", ex); }
        if (_container != null)
        {
            (_container.Parent as Panel)?.Children.Remove(_container);
            _container.Dispose();
            _container = null;
        }
        UpdateButtons();
        ConnectButton.Content = "Connect";
    }

    public void Cleanup()
    {
        _closed.Cancel();
        ReleaseHost();
        _closed.Dispose();
    }
}
