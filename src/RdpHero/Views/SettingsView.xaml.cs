using System.Windows.Controls;
using System.Windows.Input;
using RdpHero.Services;
using RdpHero.ViewModels;

namespace RdpHero.Views;

/// <summary>The settings tab. Reads its data again each time it is shown.</summary>
public partial class SettingsView : UserControl, ISessionView
{
    private readonly SettingsViewModel _viewModel;

    public SettingsView(AppServices services, ICommand? import = null, ICommand? export = null, Action? showRecentChanged = null)
    {
        InitializeComponent();
        DataContext = _viewModel = new SettingsViewModel(services) { ImportCommand = import, ExportCommand = export, ShowRecentChanged = showRecentChanged };
        Loaded += (_, _) => _viewModel.Refresh();
        // In the window these keys open, delete and rename the connection selected in the tree.
        KeyDown += (_, e) => e.Handled |= e.Key is Key.Enter or Key.Delete or Key.F2;
    }

    public void Cleanup() => _viewModel.Dispose();
}
