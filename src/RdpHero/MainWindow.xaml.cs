using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using RdpHero.Models;
using RdpHero.ViewModels;

namespace RdpHero;

public partial class MainWindow
{
    private readonly MainViewModel _viewModel;
    private Point _dragStart;
    private ConnectionNode? _dragNode;
    private bool _windowsEnding;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;

        var ui = viewModel.Config.Ui;
        Width = Math.Min(ui.WindowWidth, SystemParameters.WorkArea.Width);
        Height = Math.Min(ui.WindowHeight, SystemParameters.WorkArea.Height);
        TreeColumn.Width = new GridLength(Math.Max(200, ui.LeftPanelWidth));

        PreviewKeyDown += OnPreviewKeyDown;
        Closing += OnClosing;
        StateChanged += (_, _) => { if (WindowState == WindowState.Minimized) _viewModel.OnMinimized(); };
        var app = Application.Current;
        app.SessionEnding += OnSessionEnding;
        Closed += (_, _) => app.SessionEnding -= OnSessionEnding;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;

        if (ctrl && e.Key == Key.K)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
        else if (SearchBox.IsKeyboardFocused && e.Key == Key.Enter)
        {
            var match = FirstConnection(_viewModel.RootNodes);
            if (match != null) _viewModel.OpenConnection(match);
            e.Handled = true;
        }
        else if (ctrl && e.Key == Key.Tab)
        {
            if (shift)
            {
                _viewModel.PrevTabCommand.Execute(null);
            }
            else
            {
                _viewModel.NextTabCommand.Execute(null);
            }

            e.Handled = true;
        }
    }

    private static ConnectionNode? FirstConnection(IEnumerable<TreeNodeViewModel> nodes)
    {
        foreach (var node in nodes)
        {
            if (!node.IsFolder) return node.Node;
            if (FirstConnection(node.Children) is { } child) return child;
        }
        return null;
    }

    // Never hold up signing out or shutting down with a question.
    private void OnSessionEnding(object sender, SessionEndingCancelEventArgs e) => _windowsEnding = true;

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_windowsEnding && !_viewModel.MayClose(_viewModel.Tabs))
        {
            e.Cancel = true;
            return;
        }

        var ui = _viewModel.Config.Ui;
        ui.WindowWidth = RestoreBounds.Width;
        ui.WindowHeight = RestoreBounds.Height;
        if (TreeColumn.Width.Value > 0)
        {
            ui.LeftPanelWidth = TreeColumn.Width.Value;
        }

        foreach (var tab in _viewModel.Tabs) tab.Dispose();
        _viewModel.SaveConfig();
    }

    // ------------------------------------------------------------- tree UX

    private void Tree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        _viewModel.SelectedNode = e.NewValue as TreeNodeViewModel;
    }

    private void Tree_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var item = FindTreeViewItem(e.OriginalSource as DependencyObject);
        _dragStart = e.GetPosition(ConnectionTree);
        _dragNode = item?.DataContext is TreeNodeViewModel wrapper ? wrapper.Node : null;
    }

    private void ShowMenu(object sender, RoutedEventArgs e)
    {
        var menu = AddButton.ContextMenu;
        menu.PlacementTarget = AddButton;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void Tree_MouseMove(object sender, MouseEventArgs e)
    {
        if (_dragNode == null || e.LeftButton != MouseButtonState.Pressed) return;
        var delta = e.GetPosition(ConnectionTree) - _dragStart;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        try { DragDrop.DoDragDrop(ConnectionTree, _dragNode, DragDropEffects.Move); }
        finally { _dragNode = null; }
    }

    private void Tree_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = _dragNode != null ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void Tree_Drop(object sender, DragEventArgs e)
    {
        if (_dragNode != null)
        {
            var target = FindTreeViewItem(e.OriginalSource as DependencyObject)?.DataContext as TreeNodeViewModel;
            _viewModel.MoveNode(_dragNode, target);
        }

        _dragNode = null;
        e.Handled = true;
    }

    private void Tree_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        // Right-click should select the item under the pointer so the
        // context menu commands act on it.
        if (FindTreeViewItem(e.OriginalSource as DependencyObject) is { } item &&
            item.DataContext is TreeNodeViewModel wrapper)
        {
            item.IsSelected = true;
            _viewModel.SelectedNode = wrapper;
        }
    }

    private void Tree_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_viewModel.SelectedNode is { } selected && selected.Node is not FolderNode)
        {
            _viewModel.OpenConnection(selected.Node);
        }
    }

    private static TreeViewItem? FindTreeViewItem(DependencyObject? source)
    {
        while (source != null && source is not TreeViewItem)
        {
            source = source is Visual
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }

        return source as TreeViewItem;
    }
}