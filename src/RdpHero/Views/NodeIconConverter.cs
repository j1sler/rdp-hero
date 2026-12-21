using System;
using System.Globalization;
using System.Windows.Data;
using RdpHero.Models;
using Wpf.Ui.Controls;

namespace RdpHero.Views;

/// <summary>
/// Maps a connection node to a Fluent symbol used in the tree.
/// </summary>
public sealed class NodeIconConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value switch
        {
            FolderNode => SymbolRegular.Folder24,
            RdpConnection => SymbolRegular.Desktop24,
            SshConnection => SymbolRegular.Code24,
            SerialConnection => SymbolRegular.PlugConnected24,
            _ => SymbolRegular.Info24,
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}