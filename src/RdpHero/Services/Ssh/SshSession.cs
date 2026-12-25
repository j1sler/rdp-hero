using Renci.SshNet;
using Renci.SshNet.Common;
using RdpHero.Models;

namespace RdpHero.Services.Ssh;

/// <summary>
/// One SSH connection: password (or keyboard-interactive) or private key auth, host key
/// verification via <see cref="HostKeyStore"/>, and an interactive shell
/// stream. Secrets are only ever held in a <see cref="SecretValue"/> and
/// zeroed on dispose. Connect() blocks and must run off the UI thread;
/// events fire on SSH.NET worker threads — callers marshal as needed.
/// </summary>
public sealed class SshSession : IDisposable
{
    private readonly SshConnection _connection;
    private readonly AppServices _services;
    private readonly HostKeyStore _hostKeys;
    private readonly Func<string, string, bool> _promptHostKey;

    private SshClient? _client;
    private ShellStream? _shell;
    private SecretValue? _password;
    private bool _answered; // a question of the server for the password
    private CancellationToken _signIn;
    private volatile bool _disposed;
    private volatile bool _ended;
    private volatile bool _lost;
    private int _endReported;

    public SshSession(
        SshConnection connection,
        AppServices services,
        HostKeyStore hostKeys,
        Func<string, string, bool> promptHostKey)
    {
        _connection = connection;
        _services = services;
        _hostKeys = hostKeys;
        _promptHostKey = promptHostKey;
    }

    /// <summary>True while the shell is open.</summary>
    public bool IsConnected => _shell != null && !_ended && !_disposed;

    /// <summary>True when the connection broke off, false when the shell ended (exit, or closed from here).</summary>
    public bool WasLost => _lost;

    /// <summary>
    /// How often an idle connection is checked. Without it a dead network is only noticed at the next key press.
    /// </summary>
    public TimeSpan KeepAlive { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Raw shell output.</summary>
    public event Action<byte[]>? OutputReceived;

    /// <summary>Status line changes (connected, failed, ...).</summary>
    public event Action<string>? StatusChanged;

    /// <summary>Raised once when the connection ends (server close or cleanup).</summary>
    public event Action? Disconnected;

    /// <summary>Asked once the server is known and before anything is sent to sign in; false stops. On the SSH thread.</summary>
    public Func<bool>? MaySignIn { get; set; }

    /// <summary>
    /// The sign-in may have gone out: the server showed its host key, and what comes next is the sign-in. When that fails then, in whatever way,
    /// the server may have refused it. Many just close the connection, or say nothing for a long time.
    /// </summary>
    public bool MayHaveSignedIn { get; private set; }

    /// <summary>For tests: the host key is accepted, the password not yet sent.</summary>
    internal Action? HostKeyAccepted { get; set; }

    /// <summary>TCP/connect timeout. Defaults to 15 seconds.</summary>
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Connects, verifies the host key and opens a shell. Blocking.
    /// Throws on any failure (auth, host key, network) — caller reports it.
    /// Cancelling <paramref name="ct"/> (RDP Hero locked) stops the sign-in: no host key is trusted
    /// and no password is sent afterwards, and a connection that just finished is closed again.
    /// </summary>
    public void Connect(ManualCredential credential, uint columns = 120, uint rows = 30, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(credential);

        using var owned = credential;
        var password = credential.Password;
        ct.ThrowIfCancellationRequested();
        _password = password;
        _signIn = ct;

        var keyboard = new KeyboardInteractiveAuthenticationMethod(credential.Username);
        keyboard.AuthenticationPrompt += OnKeyboardInteractive;

        // With a key, only the key: a password prompt in a server's clothing gets nothing.
        AuthenticationMethod[] methods = credential.Key != null
            ? [new PrivateKeyAuthenticationMethod(credential.Username, credential.Key)]
            : [new PasswordAuthenticationMethod(credential.Username, password.Utf8Bytes), keyboard];

        var info = new ConnectionInfo(_connection.Host, _connection.Port, credential.Username, methods)
        {
            Timeout = ConnectTimeout,
        };

        // SSH.NET borrows the password buffer, so wiping it on a lock reaches a sign-in that is already
        // under way: whatever is sent after that is not the password.
        using var wipeOnLock = ct.Register(credential.Dispose);

        var client = new SshClient(info) { KeepAliveInterval = KeepAlive };
        client.HostKeyReceived += OnHostKeyReceived;
        client.ErrorOccurred += (_, e) =>
        {
            _services.Log.Error("SSH error", e.Exception);
            if (_shell == null || _disposed) return; // still connecting: Connect throws
            if (!_ended) _lost = true;
            OnShellClosed();
        };

        try
        {
            try { client.Connect(); }
            finally
            {
                keyboard.AuthenticationPrompt -= OnKeyboardInteractive;
                credential.Dispose();
                _password = null;
            }
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();

            var shell = client.CreateShellStream("xterm-256color", columns, rows, 0, 0, 65536);
            shell.DataReceived += (_, e) => OutputReceived?.Invoke(e.Data);
            shell.Closed += (_, _) => OnShellClosed();
            shell.ErrorOccurred += (_, e) => _services.Log.Error("SSH shell error", e.Exception);

            _client = client;
            _shell = shell;
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();

            _services.Log.Info($"{LogService.Tag(_connection)}: connected");
            StatusChanged?.Invoke($"Connected to {_connection.Host}:{_connection.Port} as {credential.Username}");
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>Sends terminal input (escape sequences included) to the shell.</summary>
    public void Send(string text)
    {
        _shell?.Write(text);
    }

    /// <summary>Propagates a terminal resize to the server (pty window-change).</summary>
    public void Resize(uint columns, uint rows)
    {
        if (columns == 0 || rows == 0)
        {
            return;
        }

        try
        {
            _shell?.ChangeWindowSize(columns, rows, 0, 0);
        }
        catch (ObjectDisposedException)
        {
            // Session already gone; nothing to resize.
        }
    }

    private void OnHostKeyReceived(object? sender, HostKeyEventArgs e)
    {
        _signIn.ThrowIfCancellationRequested();
        bool trusted = _hostKeys.Verify(
            _connection.Host,
            _connection.Port,
            e.FingerPrintSHA256,
            e.HostKeyName,
            // An answer given across a lock does not count: neither trust the key nor sign in.
            (host, fingerprint) => _promptHostKey(host, fingerprint) && !_signIn.IsCancellationRequested,
            _signIn);
        _signIn.ThrowIfCancellationRequested();

        if (!trusted)
        {
            _services.Log.Warn($"{LogService.Tag(_connection)}: host key verification failed");
            // Throwing aborts the key exchange and therefore Connect().
            throw new SshConnectionException(
                $"Host key for {_connection.Host}:{_connection.Port} could not be verified (unknown key rejected or key changed). " +
                "If the server was reinstalled, confirm its new key with the administrator and remove the old one under Settings.");
        }

        if (MaySignIn?.Invoke() == false) throw new SshConnectionException("The sign-in is no longer wanted.");
        e.CanTrust = true;
        MayHaveSignedIn = true;
        HostKeyAccepted?.Invoke();
    }

    private void OnKeyboardInteractive(object? sender, AuthenticationPromptEventArgs e)
    {
        if (_signIn.IsCancellationRequested) return;
        foreach (var prompt in e.Prompts)
        {
            if (_password != null && !prompt.IsEchoed && prompt.Request.Contains("password", StringComparison.OrdinalIgnoreCase))
            {
                // Asked again: it was refused, or a new one is wanted. Repeating it can lock the account, and so can an empty answer.
                if (_answered)
                    throw new SshAuthenticationException("The server asked for a password again: it refused this one, or wants a new one. RDP Hero stopped.");
                _answered = true;
                prompt.Response = _password.Expose();
            }
        }
    }

    private void OnShellClosed()
    {
        _ended = true;
        if (Interlocked.Exchange(ref _endReported, 1) != 0) return;
        _services.Log.Info($"{LogService.Tag(_connection)}: shell closed");
        StatusChanged?.Invoke(_lost ? "Connection lost" : "Connection closed");
        Disconnected?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        try
        {
            _shell?.Dispose();
        }
        catch
        {
            // best effort
        }

        try
        {
            if (_client?.IsConnected == true)
            {
                _client.Disconnect();
            }
        }
        catch
        {
            // best effort
        }

        _client?.Dispose();
        _shell = null;
        _client = null;

        _password?.Dispose();
        _password = null;
    }
}