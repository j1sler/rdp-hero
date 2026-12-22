using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace RdpHero.Views;

/// <summary>
/// Gives an ordinary window a title bar that fits the dark design. Windows 11 takes the exact colour, Windows 10 its own
/// dark one; versions that know neither keep the light bar.
/// </summary>
public static class DarkTitleBar
{
    private const int UseImmersiveDarkMode = 20, CaptionColor = 35;
    internal const int Color = 0x00513923; // 0x00BBGGRR: #233951, the top of the "Sheet" style

    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled", typeof(bool), typeof(DarkTitleBar), new PropertyMetadata(false, OnEnabled));

    public static bool GetEnabled(DependencyObject target) => (bool)target.GetValue(EnabledProperty);

    public static void SetEnabled(DependencyObject target, bool value) => target.SetValue(EnabledProperty, value);

    private static void OnEnabled(DependencyObject target, DependencyPropertyChangedEventArgs e)
    {
        if (target is not Window window || e.NewValue is not true) return;
        if (new WindowInteropHelper(window).Handle != IntPtr.Zero) Apply(window);
        else window.SourceInitialized += (_, _) => Apply(window); // before it is visible, so nothing flashes
    }

    private static void Apply(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        int on = 1, color = Color;
        _ = DwmSetWindowAttribute(handle, UseImmersiveDarkMode, ref on, sizeof(int)); // a failure only leaves it light
        _ = DwmSetWindowAttribute(handle, CaptionColor, ref color, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
}
