using System.Windows;
using System.Windows.Controls;
using RdpHero.Models;
using RdpHero.Services;
using RdpHero.Services.Ssh;

namespace RdpHero.Views;

/// <summary>
/// SSH tab verifies the host key and
/// bridges an interactive shell between the xterm.js terminal and
/// <see cref="SshSession"/>.
/// </summary>
public partial class SshSessionView : UserControl, ISessionView
{
    private readonly SshConnection _connection;
    private readonly AppServices _services;
    private SshSession? _session;
    private bool _cleanupDone;
    private bool _terminalGone;
    private CancellationTokenSource? _signIn;
    private readonly CancellationTokenSource _closed = new();
    private (int Cols, int Rows) _size;

    public SshSessionView(SshConnection connection, AppServices services)
    {
        InitializeComponent();
        _connection = connection;
        _services = services;
        StatusText.Text = $"SSH session to {_connection.Host}:{_connection.Port}";
        Loaded += OnLoaded;
    }

    public bool IsConnected => _session?.IsConnected == true;

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;

        StatusText.Text = "Starting terminal...";
        Terminal.Logger = _services.Log;
        Terminal.Settings = _services.Config.Terminal;
        Terminal.Failed += () =>
        {
            _terminalGone = true;
            _signIn?.Cancel();
            var session = _session;
            _session = null; // its last status messages no longer matter
            session?.Dispose();
            StatusText.Text = "Disconnected";
            Retry.Visibility = Visibility.Collapsed;
        };
        try { _size = await Terminal.InitializeAsync(); }
        catch (Exception ex) { StatusText.Text = ex.Message; return; }
        Terminal.InputReceived += text => _session?.Send(text);
        Terminal.ResizeReceived += (cols, rows) =>
        {
            _size = (cols, rows);
            _session?.Resize((uint)cols, (uint)rows);
        };
        if (!_cleanupDone && !_terminalGone) Reconnect(sender, e);
    }

    private async void Reconnect(object sender, RoutedEventArgs e)
    {
        if (_terminalGone) return;
        Retry.Visibility = Visibility.Collapsed;
        _session?.Dispose();
        _session = null;
        var profile = NodeCloner.Snapshot(_connection);
        // Locking ends a sign-in that is still under way, including one waiting at the host-key prompt.
        using var signIn = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
        using var pending = _services.BeginSignIn(signIn.Cancel);
        _signIn = signIn;
        try
        {
            var credential = await _services.Login.GetSshCredentialAsync(profile, text => StatusText.Text = text, signIn.Token);
            if (credential == null)
            {
                if (_terminalGone) return;
                StatusText.Text = "Sign-in cancelled";
                Retry.Visibility = Visibility.Visible;
                return;
            }
            using var password = credential.Password;
            if (_cleanupDone) return;
            signIn.Token.ThrowIfCancellationRequested();

            _session = new SshSession(
                profile,
                _services,
                _services.HostKeys,
                PromptHostKey);

            var session = _session;
            session.OutputReceived += data => Terminal.Write(data);
            session.StatusChanged += message => Dispatcher.BeginInvoke(() =>
            {
                if (_session == session) StatusText.Text = message;
            });
            session.Disconnected += () => Dispatcher.BeginInvoke(() =>
            {
                if (_session == session) Retry.Visibility = Visibility.Visible;
            });
            StatusText.Text = $"Connecting to {profile.Host}:{profile.Port}...";
            var (cols, rows) = _size;
            await Task.Run(() => session.Connect(credential, (uint)cols, (uint)rows, signIn.Token));
        }
        catch (Exception ex)
        {
            if (_cleanupDone) return;
            if (_terminalGone) return;
            if (signIn.IsCancellationRequested)
            {
                StatusText.Text = "Sign-in stopped because RDP Hero locked";
            }
            else
            {
                _services.Log.Error($"{LogService.Tag(profile)}: connection failed", ex);
                StatusText.Text = ex.Message;
            }
            Retry.Visibility = Visibility.Visible;
        }
        finally { if (_signIn == signIn) _signIn = null; }
    }

    /// <summary>
    /// Host-key prompt for unknown hosts. Runs on the UI thread (marshalled
    /// by WPF-UI dialog owner); returns false when the user rejects.
    /// </summary>
    private bool PromptHostKey(string hostLabel, string sha256Fingerprint)
    {
        return Dispatcher.Invoke(() => !_cleanupDone && _services.Dialogs.Confirm(
            "Unknown host key",
            $"The host key of {hostLabel} is not known yet.\n\n" +
            $"SHA-256 fingerprint:\n{sha256Fingerprint}\n\n" +
            "Compare it with the server console, then trust and save it?"));
    }

    public void Cleanup()
    {
        _cleanupDone = true;
        _closed.Cancel();
        _closed.Dispose();
        Terminal.Close();
        _session?.Dispose();
        _session = null;
    }
}