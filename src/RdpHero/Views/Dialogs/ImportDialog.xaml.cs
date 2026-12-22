using System.Windows;
using RdpHero.Models;
using RdpHero.Services.Import;
using RdpHero.ViewModels;

namespace RdpHero.Views.Dialogs;

/// <summary>The import assistant. Changes nothing itself; returns the user's choice.</summary>
public partial class ImportDialog : Window
{
    private readonly ImportViewModel _viewModel;

    internal ImportDialog(ImportViewModel viewModel)
    {
        InitializeComponent();
        DataContext = _viewModel = viewModel;
    }

    public static ImportChoice? Show(Window owner, AppConfig config)
    {
        var dialog = new ImportDialog(new ImportViewModel(config, ImportDetector.Find())) { Owner = owner };
        return dialog.ShowDialog() == true ? dialog._viewModel.Choice() : null;
    }

    private async void Detected_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is DetectedSource source) await _viewModel.LoadAsync(source.Read);
    }

    private async void File_Click(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Import connections",
            Filter = ImportReader.FileFilter,
            CheckFileExists = true,
            Multiselect = true,
        };
        if (picker.ShowDialog(this) == true) await _viewModel.LoadAsync(() => ImportReader.ReadFiles(picker.FileNames));
    }

    private void Import_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
