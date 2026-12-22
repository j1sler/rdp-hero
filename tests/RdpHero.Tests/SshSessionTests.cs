using System.IO;
using RdpHero.Models;
using RdpHero.Services;
using RdpHero.Services.Ssh;

namespace RdpHero.Tests;

/// <summary>
/// Smoke tests for the SSH session object graph that do not need a live
/// server: the connect path must fail fast and cleanly against a closed
/// port, and the host-key prompt callback must be consulted before trust.
/// </summary>
public sealed class SshSessionTests : IDisposable
{
    private readonly string _dir;

    public SshSessionTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "rdphero-ssh-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, true);
        }
        catch
        {
            // best effort
        }
    }

    private AppServices Services() => new(
        new AppConfig(),
        new ConfigService(_dir),
        new LogService(_dir),
        new FakeDialogService());

    [Fact]
    public void Connect_AfterLock_SendsNothingAndWipesThePassword()
    {
        using var session = new SshSession(new SshConnection { Host = "127.0.0.1", Port = 1 }, Services(),
            new HostKeyStore(Path.Combine(_dir, "known_hosts.json")), (_, _) => true);
        var credential = new ManualCredential("tester", new SecretValue("secret"));
        Assert.Throws<OperationCanceledException>(() => session.Connect(credential, ct: new CancellationToken(true)));
        Assert.False(credential.Password.HasValue);
    }

    /// <summary>
    /// Needs the lab SSH target (lab/start-lab.ps1 -Only Ssh) and its password in RDPHERO_LAB_SSH_PASSWORD.
    /// </summary>
    [LabFact("RDPHERO_LAB_SSH_PASSWORD")]
    public void Lab_LockAtTheHostKeyPromptStopsTheSignIn()
    {
        string password = Environment.GetEnvironmentVariable("RDPHERO_LAB_SSH_PASSWORD")!;
        var store = new HostKeyStore(Path.Combine(_dir, "known_hosts.json"));
        var connection = new SshConnection { Host = "localhost", Port = 2222 };
        using (var locked = new CancellationTokenSource())
        using (var session = new SshSession(connection, Services(), store, (_, _) => { locked.Cancel(); return true; }))
        {
            Assert.ThrowsAny<Exception>(() =>
                session.Connect(new ManualCredential("labssh", new SecretValue(password)), ct: locked.Token));
            Assert.False(store.TryGetKnown("localhost", 2222, out _)); // a Yes after the lock trusts nothing
        }

        // Same server, no lock: the sign-in works, so the failure above came from the lock.
        using var normal = new SshSession(connection, Services(), store, (_, _) => true);
        normal.Connect(new ManualCredential("labssh", new SecretValue(password)));
        Assert.True(normal.IsConnected);
        normal.Send("exit\n");
        Assert.True(SpinWait.SpinUntil(() => !normal.IsConnected, TimeSpan.FromSeconds(10)), "still connected after exit");
        Assert.True(store.TryGetKnown("localhost", 2222, out _));

        // Lock after the host key was accepted, just before the password goes out: the server gets a wiped
        // one and refuses. (Had it received the real one, this would end in OperationCanceledException.)
        using var late = new CancellationTokenSource();
        using var third = new SshSession(connection, Services(), store, (_, _) => true) { HostKeyAccepted = late.Cancel };
        var error = Assert.ThrowsAny<Exception>(() =>
            third.Connect(new ManualCredential("labssh", new SecretValue(password)), ct: late.Token));
        Assert.IsNotType<OperationCanceledException>(error);
    }

    /// <summary>
    /// Signs in with an OpenSSH key that has a passphrase, tells a dropped connection from an ended shell, and
    /// removes the key from the lab account again.
    /// </summary>
    [LabFact("RDPHERO_LAB_SSH_PASSWORD")]
    public async Task Lab_KeySignInAndLostConnections()
    {
        string password = Environment.GetEnvironmentVariable("RDPHERO_LAB_SSH_PASSWORD")!;
        string keyFile = Path.Combine(_dir, "id_ed25519"), mark = "rdphero-test-" + Guid.NewGuid().ToString("N");
        using (var keygen = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                   Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh-keygen.exe"), ["-q", "-t", "ed25519", "-N", "key phrase", "-C", mark, "-f", keyFile])
                   { CreateNoWindow = true })!)
            await keygen.WaitForExitAsync();
        var store = new HostKeyStore(Path.Combine(_dir, "known_hosts.json"));
        var direct = new SshConnection { Host = "localhost", Port = 2222 };

        async Task Shell(string command)
        {
            using var session = new SshSession(direct, Services(), store, (_, _) => true);
            session.Connect(new ManualCredential("labssh", new SecretValue(password)));
            session.Send(command + "; exit\n");
            for (int i = 0; i < 100 && session.IsConnected; i++) await Task.Delay(100);
            Assert.False(session.IsConnected);
            Assert.False(session.WasLost); // the shell ended by itself
        }
        ManualCredential Key()
        {
            Assert.Null(SshKeyFile.Open(keyFile, null));
            using var phrase = new SecretValue("key phrase");
            return new ManualCredential("labssh", new SecretValue("")) { Key = SshKeyFile.Open(keyFile, phrase) };
        }

        await Shell($"umask 077; mkdir -p ~/.ssh; echo '{File.ReadAllText(keyFile + ".pub").Trim()}' >> ~/.ssh/authorized_keys");
        try
        {
            using (var session = new SshSession(direct, Services(), store, (_, _) => true))
            {
                session.Connect(Key());
                Assert.True(session.IsConnected);
            }
            // Asked right before the sign-in: No ends it although host key and credential are fine.
            using (var session = new SshSession(direct, Services(), store, (_, _) => true) { MaySignIn = () => false })
            {
                var stopped = Assert.ThrowsAny<Exception>(() => session.Connect(Key()));
                Assert.Contains("no longer wanted", stopped.ToString());
                Assert.False(session.IsConnected);
            }

            // Through a relay that can be cut, like a network that goes away.
            foreach (bool reset in new[] { false, true })
            {
                using var relay = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
                relay.Start();
                var sockets = new List<System.Net.Sockets.TcpClient>();
                _ = Task.Run(async () =>
                {
                    var near = await relay.AcceptTcpClientAsync();
                    var far = new System.Net.Sockets.TcpClient();
                    sockets.AddRange([near, far]);
                    await far.ConnectAsync("localhost", 2222);
                    try { await Task.WhenAny(near.GetStream().CopyToAsync(far.GetStream()), far.GetStream().CopyToAsync(near.GetStream())); }
                    catch (IOException) { }
                });
                var through = new SshConnection { Host = "127.0.0.1", Port = ((System.Net.IPEndPoint)relay.LocalEndpoint).Port };
                using var session = new SshSession(through, Services(), store, (_, _) => true);
                int ended = 0;
                session.Disconnected += () => Interlocked.Increment(ref ended);
                session.Connect(Key());
                Assert.True(session.IsConnected);
                foreach (var socket in sockets)
                {
                    if (reset) socket.Client.LingerState = new System.Net.Sockets.LingerOption(true, 0);
                    socket.Close();
                }
                Assert.True(SpinWait.SpinUntil(() => !session.IsConnected, TimeSpan.FromSeconds(10)), "the cut went unnoticed");
                await Task.Delay(300);
                Assert.True(session.WasLost, $"reset: {reset}");
                Assert.Equal(1, ended);
            }
        }
        finally { await Shell($"sed -i '/{mark}/d' ~/.ssh/authorized_keys"); }
    }

    [Fact]
    public void Connect_ClosedPort_ThrowsQuickly()
    {
        var services = Services();

        var connection = new SshConnection { Name = "closed", Host = "127.0.0.1", Port = 1 };
        using var session = new SshSession(
            connection,
            services,
            new HostKeyStore(Path.Combine(_dir, "known_hosts.json")),
            (_, _) => true);
        session.ConnectTimeout = TimeSpan.FromSeconds(3);

        var credential = new ManualCredential("tester", new SecretValue("secret"));
        var start = DateTime.UtcNow;
        Assert.ThrowsAny<Exception>(() => session.Connect(credential));
        Assert.True((DateTime.UtcNow - start) < TimeSpan.FromSeconds(10), "connect should fail fast");
    }
}

/// <summary>A test against the home lab: skipped unless the named environment variable is set.</summary>
public sealed class LabFactAttribute : FactAttribute
{
    public LabFactAttribute(string variable)
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(variable))) Skip = $"Lab test: set {variable}.";
    }
}
