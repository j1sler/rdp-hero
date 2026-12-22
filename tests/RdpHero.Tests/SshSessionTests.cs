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
