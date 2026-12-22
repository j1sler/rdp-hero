using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using RdpHero.Models;

namespace RdpHero.Views;

/// <summary>Colours of the environments. Every use also shows the name or a tooltip, never the colour alone.</summary>
internal static class EnvironmentStyle
{
    private static readonly Brush Production = Frozen(0xE5, 0x4B, 0x4B), Test = Frozen(0xE0, 0xA5, 0x3A), Lab = Frozen(0x3F, 0xB9, 0x8A);

    private static SolidColorBrush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public static Brush BrushFor(HostEnvironment environment) => environment switch
    {
        HostEnvironment.Production => Production,
        HostEnvironment.Test => Test,
        HostEnvironment.Lab => Lab,
        _ => Brushes.Transparent,
    };

    /// <summary>Only production sessions get a frame, so that it keeps standing out.</summary>
    public static Thickness Frame(HostEnvironment environment) => new(environment == HostEnvironment.Production ? 3 : 0);

    public static string Title(string name, HostEnvironment environment) =>
        environment == HostEnvironment.Production ? $"PRODUCTION: {name} - RDP Hero" : $"{name} - RDP Hero";
}

/// <summary>Parameter: "Brush", "Frame", or "Visible" (visible for any environment but None).</summary>
public sealed class EnvironmentConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var environment = value as HostEnvironment? ?? HostEnvironment.None;
        return parameter switch
        {
            "Frame" => EnvironmentStyle.Frame(environment),
            "Visible" => environment == HostEnvironment.None ? Visibility.Collapsed : Visibility.Visible,
            _ => EnvironmentStyle.BrushFor(environment),
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
