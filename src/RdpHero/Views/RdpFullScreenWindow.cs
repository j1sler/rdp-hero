using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Forms.Integration;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using RdpHero.Models;

namespace RdpHero.Views;

/// <summary>
/// Borderless window covering one monitor (taskbar included) that temporarily
/// hosts a live RDP control. The WindowsFormsHost is moved in and out, never
/// recreated, so the session survives. The exit bar is a Popup because WPF
/// cannot draw over the hosted HWND; it appears when the pointer touches the
/// top edge, like mstsc's connection bar.
/// </summary>
internal sealed class RdpFullScreenWindow : Window
{
    private readonly Grid _root = new() { Background = Brushes.Black };
    private readonly Popup _bar;
    private readonly DispatcherTimer _pointer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private WindowsFormsHost? _hosted;
    private DateTime _keepBarUntil;
    private bool _detached;
    private bool _exitQueued;

    /// <summary>Raised when the user asks to leave full screen (bar button or Alt+F4).</summary>
    public event Action? ExitRequested;

    /// <summary>Raised when the user clicks Disconnect on the bar.</summary>
    public event Action? DisconnectRequested;

    /// <summary>Full screen on the monitor that shows <paramref name="owner"/> (main or detached window).</summary>
    public RdpFullScreenWindow(string title, Window? owner, HostEnvironment environment = HostEnvironment.None)
        : this(title, new Rect(0, 0, 400, 300), placeOnMonitorOf: owner, environment)
    {
    }

    public RdpFullScreenWindow(string title, Rect ownerBounds) : this(title, ownerBounds, placeOnMonitorOf: null)
    {
    }

    private RdpFullScreenWindow(string title, Rect ownerBounds, Window? placeOnMonitorOf, HostEnvironment environment = HostEnvironment.None)
    {
        Title = title;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        Background = Brushes.Black;
        ShowInTaskbar = true;
        WindowStartupLocation = WindowStartupLocation.Manual;
        // Open on the monitor that holds the main window, then maximize there.
        Left = ownerBounds.Left + Math.Max(0, ownerBounds.Width / 2 - 200);
        Top = ownerBounds.Top + Math.Max(0, ownerBounds.Height / 2 - 150);
        Width = 400;
        Height = 300;
        Content = new Border { Child = _root, BorderBrush = EnvironmentStyle.BrushFor(environment), BorderThickness = EnvironmentStyle.Frame(environment) };
        _bar = BuildBar(title, environment);
        if (placeOnMonitorOf != null)
            // Physical-pixel placement: right even when the monitors use different scaling.
            ScreenPlacement.PlaceOn(this, ScreenPlacement.ScreenOf(placeOnMonitorOf), fraction: 0.3, maximize: true);
        else
            SourceInitialized += (_, _) => WindowState = WindowState.Maximized;
        Activated += (_, _) => _pointer.Start();
        Deactivated += (_, _) => { _pointer.Stop(); _bar.IsOpen = false; };
        Closing += (_, e) =>
        {
            if (_detached) return;
            // Alt+F4 etc.: keep the window, and let the session view detach the control and close
            // us after this event returns (WPF rejects Close() from inside Closing).
            e.Cancel = true;
            if (_exitQueued) return;
            _exitQueued = true;
            Dispatcher.BeginInvoke(() =>
            {
                _exitQueued = false;
                if (!_detached) ExitRequested?.Invoke();
            });
        };
        _pointer.Tick += (_, _) => UpdateBar();
    }

    public void Host(WindowsFormsHost host)
    {
        _hosted = host;
        _root.Children.Add(host);
        _keepBarUntil = DateTime.UtcNow.AddSeconds(2.5);
    }

    /// <summary>Removes the control so closing this window cannot destroy it.</summary>
    public WindowsFormsHost? Detach()
    {
        var host = _hosted;
        _hosted = null;
        if (host != null) _root.Children.Remove(host);
        _detached = true;
        _pointer.Stop();
        _bar.IsOpen = false;
        return host;
    }

    /// <summary>Size of the hosted area in physical pixels.</summary>
    public (int Width, int Height, uint ScalePercent) PixelSize()
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        return ((int)(_root.ActualWidth * dpi.DpiScaleX), (int)(_root.ActualHeight * dpi.DpiScaleY), (uint)Math.Round(dpi.DpiScaleX * 100));
    }

    private Popup BuildBar(string title, HostEnvironment environment)
    {
        var exit = new Button { Content = "Exit full screen", Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(12, 0, 6, 0) };
        exit.Click += (_, _) => ExitRequested?.Invoke();
        var disconnect = new Button { Content = "Disconnect", Padding = new Thickness(12, 4, 12, 4) };
        disconnect.Click += (_, _) => DisconnectRequested?.Invoke();
        if (Application.Current?.TryFindResource("Capsule") is Style capsule)
        {
            exit.Style = capsule;
            disconnect.Style = capsule;
        }
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(new TextBlock
        {
            Text = title, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center,
            FontWeight = FontWeights.SemiBold, MaxWidth = 360, TextTrimming = TextTrimming.CharacterEllipsis,
        });
        row.Children.Add(exit);
        row.Children.Add(disconnect);
        row.Children.Add(new TextBlock
        {
            Text = "Ctrl+Alt+Break", Foreground = new SolidColorBrush(Color.FromArgb(0xA0, 0xFF, 0xFF, 0xFF)),
            FontSize = 11, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
        });
        var border = new Border
        {
            Child = row,
            Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x15, 0x23, 0x3A)),
            BorderBrush = environment == HostEnvironment.Production
                ? EnvironmentStyle.BrushFor(environment) : new SolidColorBrush(Color.FromArgb(0x66, 0x9E, 0xBF, 0xFC)),
            BorderThickness = environment == HostEnvironment.Production ? new Thickness(3, 0, 3, 3) : new Thickness(1, 0, 1, 1),
            CornerRadius = new CornerRadius(0, 0, 12, 12),
            Padding = new Thickness(16, 6, 8, 8),
        };
        return new Popup
        {
            Child = border,
            PlacementTarget = _root,
            Placement = PlacementMode.Top,
            AllowsTransparency = true,
            StaysOpen = true,
        };
    }

    private void UpdateBar()
    {
        if (_detached || !IsActive) return;
        bool near = false;
        if (GetCursorPos(out var cursor) && PresentationSource.FromVisual(this) != null)
        {
            var topLeft = _root.PointToScreen(new Point(0, 0));
            var bottomRight = _root.PointToScreen(new Point(_root.ActualWidth, _root.ActualHeight));
            bool inside = cursor.X >= topLeft.X && cursor.X < bottomRight.X;
            near = inside && cursor.Y <= topLeft.Y + 2;
            if (_bar.IsOpen && _bar.Child is FrameworkElement bar && PresentationSource.FromVisual(bar) != null)
            {
                var barTopLeft = bar.PointToScreen(new Point(0, 0));
                var barBottomRight = bar.PointToScreen(new Point(bar.ActualWidth, bar.ActualHeight));
                near |= cursor.X >= barTopLeft.X - 24 && cursor.X <= barBottomRight.X + 24 &&
                        cursor.Y <= barBottomRight.Y + 24 && cursor.Y >= topLeft.Y;
            }
        }
        if (near) _keepBarUntil = DateTime.UtcNow.AddSeconds(1);
        bool show = DateTime.UtcNow < _keepBarUntil;
        if (show && !_bar.IsOpen)
        {
            _bar.IsOpen = true;
            _bar.UpdateLayout();
            if (_bar.Child is FrameworkElement child)
            {
                child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                _bar.HorizontalOffset = Math.Max(0, (_root.ActualWidth - child.DesiredSize.Width) / 2);
                _bar.VerticalOffset = child.DesiredSize.Height; // Placement=Top puts it above; pull it inside the edge
            }
        }
        else if (!show && _bar.IsOpen)
        {
            _bar.IsOpen = false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);
}
