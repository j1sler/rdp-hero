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