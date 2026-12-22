using System.ComponentModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using RdpHero.Models;
using RdpHero.Views;

namespace RdpHero.ViewModels;

/// <summary>
/// One open tab. Hosts a session view (terminal / RDP / serial) created by
/// SessionViewFactory for the connection this tab represents.
/// </summary>
public sealed partial class TabItemViewModel : ObservableObject, IDisposable
{
    private FrameworkElement? _content;

    public TabItemViewModel(ConnectionNode connection)
    {
        Connection = connection;
        connection.PropertyChanged += OnConnectionPropertyChanged;
    }

    public ConnectionNode Connection { get; }

    public bool IsConnected => Content is ISessionView { IsConnected: true };

    private HostEnvironment _environment;
    private bool _isTemporary;

    /// <summary>What the server is used for, as the folders say. Kept up to date by the main view model.</summary>
    public HostEnvironment Environment
    {
        get => _environment;
        set => SetProperty(ref _environment, value);
    }

    /// <summary>A quick connection that is not in the tree.</summary>
    public bool IsTemporary
    {
        get => _isTemporary;
        set => SetProperty(ref _isTemporary, value);
    }

    public LiveServer? Live => (Content as ISessionView)?.Live;

    public string Title => Connection.Name;

    public FrameworkElement? Content
    {
        get => _content;
        set => SetProperty(ref _content, value);
    }

    private void OnConnectionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ConnectionNode.Name))
        {
            OnPropertyChanged(nameof(Title));
        }
    }

    public void Dispose()
    {
        Connection.PropertyChanged -= OnConnectionPropertyChanged;
        if (Content is ISessionView sessionView)
        {
            sessionView.Cleanup();
            Content = null;
        }
    }
}