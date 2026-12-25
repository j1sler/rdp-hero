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
    internal readonly SessionReconnector _reconnector;
    private string? _started; // what the user last connected to, and as whom
    private LiveServer? _live;

    public SshSessionView(SshConnection connection, AppServices services)
    {
        InitializeComponent();
        _connection = connection;
        _services = services;
        StatusText.Text = $"SSH session to {_connection.Host}";
        _reconnector = new SessionReconnector(services, connection.Name, text => StatusText.Text = text, UpdateButtons, () => ConnectAsync(quiet: true));
        Loaded += OnLoaded;
    }

    public bool IsConnected => _session?.IsConnected == true;

    public LiveServer? Live => IsConnected ? _live : null;

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;

        StatusText.Text = "Starting terminal...";
        Terminal.Logger = _services.Log;
        Terminal.Settings = _services.Config.Terminal;
        Terminal.GuardedServer = () => _services.EnvironmentOf(_connection, Live) == HostEnvironment.Production
            ? $"{_connection.Name} ({Live?.Host ?? _connection.Host})" : null;
        Terminal.Failed += () =>
        {
            _terminalGone = true;
            _reconnector.Stop();
            _signIn?.Cancel();
            var session = _session;
            _session = null; // its last status messages no longer matter
            session?.Dispose();
            StatusText.Text = "Disconnected";
            UpdateButtons();
        };
        try { _size = await Terminal.InitializeAsync(); }
        catch (Exception ex) { StatusText.Text = ex.Message; return; }
        Terminal.InputReceived += text => _session?.Send(text);
        Terminal.ResizeReceived += (cols, rows) =>
        {
            _size = (cols, rows);
            _session?.Resize((uint)cols, (uint)rows);
        };
        if (_cleanupDone || _terminalGone) return;
        if (_reconnector.LockedSince) // the terminal took a moment to start: that click is from before the lock
        {
            StatusText.Text = "RDP Hero locked. Select Reconnect to sign in.";
            SetReady(true);
        }
        else Reconnect(sender, e);
    }

    private async void Reconnect(object sender, RoutedEventArgs e)
    {
        _reconnector.UserConnects();
        await ConnectAsync(quiet: false);
    }

    private void WaitForServer(object sender, RoutedEventArgs e)
    {
        if (_reconnector.IsWaiting)
        {
            _reconnector.Stop();
            StatusText.Text = "Disconnected";
            return;
        }
        var profile = _services.Effective(_connection);
        _started = FolderDefaults.AttemptKey(profile, _services.Config);
        _reconnector.WaitForRestart(profile.Host, profile.Port);
    }

    private bool _ready; // disconnected, and a new attempt is possible

    private void UpdateButtons()
    {
        Retry.Content = _reconnector.IsWaiting ? "Connect now" : "Reconnect";
        WaitButton.Content = _reconnector.IsWaiting ? "Stop waiting" : "Connect when back";
        Retry.Visibility = WaitButton.Visibility = _ready && !_terminalGone ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetReady(bool ready)
    {
        _ready = ready;
        UpdateButtons();
    }

    /// <summary>For an attempt the user did not start: nothing changed since they did, and it is still wanted.</summary>
    private bool MayGoOn()
    {
        bool same = _started == FolderDefaults.AttemptKey(_services.Effective(_connection), _services.Config);
        if (same && _reconnector.MaySignIn) return true;
        StatusText.Text = same ? $"{_connection.Name} answers again. Select Reconnect to sign in."
            : $"{_connection.Name} was changed meanwhile. Select Reconnect to sign in.";
        SetReady(true);
        return false;
    }

    /// <param name="quiet">Started by the reconnector: must not ask anything.</param>
    private async Task ConnectAsync(bool quiet)
    {
        if (_terminalGone || _cleanupDone || _signIn != null) return;
        var profile = _services.Effective(_connection);
        if (!quiet) _started = FolderDefaults.AttemptKey(profile, _services.Config);
        else if (!MayGoOn()) return;
        SetReady(false);
        _session?.Dispose();
        _session = null;
        // Locking ends a sign-in that is still under way, including one waiting at the host-key prompt.
        using var signIn = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
        using var pending = _services.BeginSignIn(signIn.Cancel, () => _services.Login.MayUsePassbolt(profile));
        _signIn = signIn;
        bool stopped = false; // the reason is shown already
        try
        {
            var credential = await _services.Login.GetSshCredentialAsync(profile, text => StatusText.Text = text, signIn.Token, quiet);
            if (credential == null)
            {
                if (_terminalGone) return;
                StatusText.Text = "Sign-in cancelled";
                SetReady(true);
                return;
            }
            using var owned = credential;
            bool unprotectedKey = credential.KeyIsUnprotected;
            if (_cleanupDone) return;
            signIn.Token.ThrowIfCancellationRequested();
            string server = FolderDefaults.ServerOf(profile);
            if (quiet && !_reconnector.IsSameSignIn(credential.By, server)) throw new UserNeededException();
            if (quiet && !MayGoOn()) return;
            if (!quiet && !_reconnector.MayUse(credential.By, server))
            {
                StatusText.Text = signIn.IsCancellationRequested ? "Sign-in stopped because RDP Hero locked" : "Sign-in cancelled";
                SetReady(true);
                return;
            }
            signIn.Token.ThrowIfCancellationRequested();
            _live = new LiveServer(profile.Host, _services.EnvironmentOf(_connection));

            _session = new SshSession(
                profile,
                _services,
                _services.HostKeys,
                quiet ? (_, _) => false : PromptHostKey);

            var session = _session;
            if (quiet) session.MaySignIn = () => Dispatcher.Invoke(() => !(stopped = !MayGoOn()));
            session.OutputReceived += data => Terminal.Write(data);
            session.StatusChanged += message => Dispatcher.BeginInvoke(() =>
            {
                if (_session == session)
                    StatusText.Text = message + (unprotectedKey && session.IsConnected
                        ? ". The key file has no passphrase: whoever copies it can sign in." : "");
            });
            session.Disconnected += () => Dispatcher.BeginInvoke(() =>
            {
                if (_session != session || _cleanupDone) return;
                SetReady(true);
                if (session.WasLost && _services.Config.Ui.AutoReconnect && !_reconnector.ConnectionLost(profile.Host, profile.Port))
                    StatusText.Text = "The connection keeps breaking off. Select Reconnect to try again.";
            });
            StatusText.Text = $"Connecting to {profile.Host}:{profile.Port}...";
            var (cols, rows) = _size;
            await Task.Run(() => session.Connect(credential, (uint)cols, (uint)rows, signIn.Token));
            _reconnector.SessionStarted((server, credential.By));
        }
        catch (UserNeededException)
        {
            if (_cleanupDone || _terminalGone) return;
            StatusText.Text = $"{_connection.Name} answers again. Select Reconnect to sign in.";
            SetReady(true);
        }
        catch (Exception ex)
        {
            if (_cleanupDone) return;
            if (_terminalGone || stopped) return;
            if (signIn.IsCancellationRequested)
            {
                StatusText.Text = "Sign-in stopped because RDP Hero locked";
            }
            else
            {
                _services.Log.Error($"{LogService.Tag(profile)}: connection failed", ex);
                StatusText.Text = quiet && _session?.MayHaveSignedIn == true
                    ? $"{ex.Message.TrimEnd('.')}. The server may have refused the sign-in, so RDP Hero does not try again by itself. Select Reconnect."
                    : ex.Message;
            }
            SetReady(true);
            // The network failed again, before any sign-in. One that may have been refused is never repeated: that locks accounts.
            if (quiet && _session?.MayHaveSignedIn != true && !signIn.IsCancellationRequested && IsNetworkFailure(ex)) _reconnector.ConnectionLost(profile.Host, profile.Port);
        }
        finally { if (_signIn == signIn) _signIn = null; }
    }

    internal static bool IsNetworkFailure(Exception ex) => ex is System.Net.Sockets.SocketException
        or Renci.SshNet.Common.SshOperationTimeoutException
        or Renci.SshNet.Common.SshConnectionException { DisconnectReason: Renci.SshNet.Messages.Transport.DisconnectReason.ConnectionLost };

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
        _reconnector.Dispose();
        _closed.Cancel();
        _closed.Dispose();
        Terminal.Close();
        _session?.Dispose();
        _session = null;
    }
}