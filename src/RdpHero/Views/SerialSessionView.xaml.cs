using System.IO;
using System.IO.Ports;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using RdpHero.Models;
using RdpHero.Services;

namespace RdpHero.Views;

public partial class SerialSessionView : UserControl, ISessionView
{
    private readonly SerialConnection _profile;
    private SerialPort? _port;
    private bool _closed;
    private bool _terminalGone;

    public SerialSessionView(SerialConnection connection, AppServices services)
    {
        InitializeComponent();
        _profile = connection;
        Terminal.Logger = services.Log;
        Terminal.Settings = services.Config.Terminal;
        Terminal.GuardedServer = () => services.EnvironmentOf(connection) == HostEnvironment.Production
            ? $"{connection.Name} ({connection.PortName})" : null;
        Terminal.InputReceived += Send;
        Terminal.Failed += () =>
        {
            _terminalGone = true;
            Disconnect();
            StatusText.Text = "Disconnected";
            Retry.IsEnabled = false;
        };
        Loaded += Start;
        Retry.IsEnabled = false;
    }

    public bool IsConnected => _port != null;

    private async void Start(object sender, RoutedEventArgs e)
    {
        Loaded -= Start;
        StatusText.Text = "Starting terminal...";
        try { await Terminal.InitializeAsync(); }
        catch (Exception ex) { StatusText.Text = ex.Message; return; }
        if (!_closed && !_terminalGone) Reconnect(sender, e);
    }

    private async void Reconnect(object sender, RoutedEventArgs e)
    {
        if (_port != null)
        {
            Disconnect();
            StatusText.Text = "Disconnected";
            return;
        }
        Retry.IsEnabled = false;
        StatusText.Text = $"Opening {_profile.PortName}...";
        SerialPort? pending = null;
        try
        {
            pending = new SerialPort(_profile.PortName, _profile.BaudRate, _profile.Parity,
                _profile.DataBits, _profile.StopBits)
            {
                Handshake = _profile.Handshake,
                Encoding = Encoding.UTF8,
                WriteTimeout = 500,
                ReadTimeout = 500
            };
            await Task.Run(pending.Open);
            if (_closed || _terminalGone) return;
            _port = pending;
            pending = null;
            Retry.Content = "Disconnect";
            StatusText.Text = $"{_port.PortName}  \u00b7  {_port.BaudRate} baud  \u00b7  {_port.DataBits} bits  \u00b7  {_port.Parity} parity";
            var port = _port;
            _ = Task.Run(() => ReadLoop(port));
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
            Retry.Content = "Retry";
        }
        finally
        {
            pending?.Dispose();
            Retry.IsEnabled = !_terminalGone;
        }
    }

    private void ReadLoop(SerialPort port)
    {
        var buffer = new byte[4096];
        try
        {
            while (port.IsOpen)
            {
                int count;
                try { count = port.Read(buffer, 0, buffer.Length); }
                catch (TimeoutException) { continue; }
                if (count == 0) break;
                byte[] chunk = buffer[..count];
                if (_port == port) Terminal.Write(chunk); // on this thread: a full terminal slows the reader
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            Terminal.Logger?.Error("Serial read stopped", ex);
        }
        Dispatcher.BeginInvoke(() =>
        {
            if (_port != port) return;
            Disconnect();
            StatusText.Text = "Serial port closed";
        });
    }

    private void Send(string input)
    {
        try { _port?.Write(input); }
        catch (Exception ex)
        {
            Disconnect();
            StatusText.Text = ex.Message;
        }
    }

    private void Disconnect()
    {
        var port = _port;
        _port = null;
        Retry.Content = "Reconnect";
        try { port?.Dispose(); }
        catch (IOException ex) { Terminal.Logger?.Error("Serial port close failed", ex); }
    }

    public void Cleanup()
    {
        _closed = true;
        Disconnect();
        Terminal.Close();
    }
}
