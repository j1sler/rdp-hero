using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Screen = System.Windows.Forms.Screen;

namespace RdpHero.Views;

/// <summary>
/// Puts windows on a given monitor using physical pixels, so placement is right even when the
/// monitors use different scaling (WPF's Left/Top are in DIPs of whichever monitor applies).
/// </summary>
internal static class ScreenPlacement
{
    /// <summary>The monitor showing most of <paramref name="window"/>, or the primary one.</summary>
    public static Screen ScreenOf(Window? window)
    {
        var handle = window == null ? IntPtr.Zero : new WindowInteropHelper(window).Handle;
        return handle == IntPtr.Zero ? Screen.PrimaryScreen! : Screen.FromHandle(handle);
    }

    /// <summary>Another monitor than <paramref name="current"/> if there is one (for detaching).</summary>
    public static Screen OtherThan(Screen current) =>
        Screen.AllScreens.FirstOrDefault(s => s.DeviceName != current.DeviceName) ?? current;

    /// <summary>
    /// Once <paramref name="window"/> has a handle, moves it into <paramref name="screen"/>'s work area:
    /// centered at <paramref name="fraction"/> of its size, then optionally maximized there.
    /// </summary>
    public static void PlaceOn(Window window, Screen screen, double fraction, bool maximize)
    {
        void Place()
        {
            var area = screen.WorkingArea;
            int width = (int)(area.Width * fraction), height = (int)(area.Height * fraction);
            SetWindowPos(new WindowInteropHelper(window).Handle, IntPtr.Zero,
                area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2, width, height,
                NoZOrder | NoActivate);
            if (maximize) window.WindowState = WindowState.Maximized;
        }

        if (new WindowInteropHelper(window).Handle != IntPtr.Zero) Place();
        else window.SourceInitialized += (_, _) => Place();
    }

    private const uint NoZOrder = 0x0004, NoActivate = 0x0010;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
}
