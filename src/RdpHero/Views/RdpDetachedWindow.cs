using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using RdpHero.Models;

namespace RdpHero.Views;

/// <summary>
/// A normal, movable window that temporarily holds a live RDP session taken out of its tab, e.g. to
/// put it on another monitor. Closing it docks the session back; it never disconnects.
/// The session view moves the WindowsFormsHost in and out of <see cref="Display"/>.
/// </summary>
internal sealed class RdpDetachedWindow : Window
{
    private bool _closeForGood;
    private bool _dockQueued;

    public Grid Display { get; } = new() { Background = new SolidColorBrush(Color.FromRgb(0x09, 0x0F, 0x19)) };

    public TextBlock Status { get; } = new()
    {
        Foreground = new SolidColorBrush(Color.FromRgb(0xED, 0xF6, 0xFF)),
        VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis,
    };

    public event Action? DockRequested;
    public event Action? FullScreenRequested;
    public event Action? DisconnectRequested;

    public RdpDetachedWindow(string title, Window? mainWindow, HostEnvironment environment = HostEnvironment.None)
    {
        Title = title;
        Background = new SolidColorBrush(Color.FromRgb(0x0A, 0x12, 0x20));
        DarkTitleBar.SetEnabled(this, true);
        ShowInTaskbar = true;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Width = 1280;
        Height = 800;
        if (mainWindow?.Icon != null) Icon = mainWindow.Icon;

        var bar = new DockPanel { Margin = new Thickness(10, 6, 10, 8) };
        foreach (var (text, tip, action) in new (string, string, Action)[]
                 {
                     ("Disconnect", "End this session", () => DisconnectRequested?.Invoke()),
                     ("Dock", "Put the session back into its tab in RDP Hero", () => DockRequested?.Invoke()),
                     ("Full screen", "Full screen on this monitor", () => FullScreenRequested?.Invoke()),
                 })
        {
            var button = new Button { Content = text, ToolTip = tip, Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(12, 4, 12, 4) };
            if (Application.Current?.TryFindResource("Capsule") is Style capsule) button.Style = capsule;
            button.Click += (_, _) => action();
            DockPanel.SetDock(button, Dock.Right);
            bar.Children.Add(button);
        }
        bar.Children.Add(Status);
        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        root.Children.Add(bar);
        root.Children.Add(Display);
        Content = new Border { Child = root, BorderBrush = EnvironmentStyle.BrushFor(environment), BorderThickness = EnvironmentStyle.Frame(environment) };

        // Open on another monitor when there is one (that is usually why you detach), else beside RDP Hero.
        var mainScreen = ScreenPlacement.ScreenOf(mainWindow);
        var target = ScreenPlacement.OtherThan(mainScreen);
        ScreenPlacement.PlaceOn(this, target, fraction: 0.8, maximize: target.DeviceName != mainScreen.DeviceName);

        Closing += (_, e) =>
        {
            if (_closeForGood) return;
            // Closing the window means "put it back", never "disconnect". The session view moves the
            // control out first and then closes us for good (Close() is not allowed inside Closing).
            e.Cancel = true;
            if (_dockQueued) return;
            _dockQueued = true;
            Dispatcher.BeginInvoke(() =>
            {
                _dockQueued = false;
                if (!_closeForGood) DockRequested?.Invoke();
            });
        };
    }

    /// <summary>Closes the window after the session view has taken its control back.</summary>
    public void CloseForGood()
    {
        _closeForGood = true;
        Close();
    }
}
