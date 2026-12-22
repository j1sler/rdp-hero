using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Windows;
using System.Windows.Forms.Integration;
using System.Windows.Threading;
using RdpHero.Controls;
using RdpHero.Models;
using RdpHero.Services;

namespace RdpHero.Tests;

/// <summary>
/// Drives the real Windows RDP control against a fake server on this PC and records what it sends:
/// it must give up before any sign-in data when the server does not offer NLA.
/// Not covered: with NLA, Windows answers the server's NTLM challenge before it checks the certificate
/// (see SECURITY.md).
/// </summary>
[Collection(WindowsDesktop.Name)]
public sealed class RdpEnforcementTests
{
    private const uint ProtocolRdp = 0, ProtocolSsl = 1, ProtocolHybrid = 2;

    private sealed class Recording
    {
        public uint Offered;
        public bool TlsDone;
        public int BytesAfterNegotiation;
        public readonly TaskCompletionSource Ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // Accepts one connection, answers the X.224 request with the chosen protocol, then only listens.
    private static async Task ServeAsync(TcpListener listener, uint protocol, X509Certificate2 certificate, Recording seen)
    {
        try
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            var header = new byte[4];
            await stream.ReadExactlyAsync(header);
            var request = new byte[(header[2] << 8 | header[3]) - 4];
            await stream.ReadExactlyAsync(request);
            seen.Offered = BitConverter.ToUInt32(request, request.Length - 4);
            byte[] confirm = [3, 0, 0, 19, 14, 0xD0, 0, 0, 0x12, 0x34, 0, 2, 0, 8, 0, .. BitConverter.GetBytes(protocol)];
            await stream.WriteAsync(confirm);

            Stream session = stream;
            if (protocol != ProtocolRdp)
            {
                var tls = new SslStream(stream);
                await tls.AuthenticateAsServerAsync(certificate, false, SslProtocols.Tls12, false);
                seen.TlsDone = true;
                session = tls;
            }
            var buffer = new byte[4096];
            int read;
            while ((read = await session.ReadAsync(buffer)) > 0) seen.BytesAfterNegotiation += read;
        }
        catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException or ObjectDisposedException) { }
        finally { seen.Ended.TrySetResult(); }
    }

    private static X509Certificate2 SelfSigned()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=untrusted.invalid", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), null);
    }

    [Theory]
    [InlineData(ProtocolRdp)]    // classic RDP security: no TLS, no server identity
    [InlineData(ProtocolSsl)]    // TLS without NLA, with a certificate Windows does not trust
    public async Task ServerWithoutNlaGetsNoSignIn(uint protocol)
    {
        using var certificate = SelfSigned();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var seen = new Recording();
        var server = ServeAsync(listener, protocol, certificate, seen);
        int? code = null;
        bool loggedIn = false;
        int refusals = 0;
        try
        {
            await WindowsDesktop.OnControlThread(() =>
            {
                using var host = new RdpHost();
                using var container = new WindowsFormsHost { Child = host };
                var window = new Window { Content = container, ShowInTaskbar = false, ShowActivated = false, Opacity = 0 };
                try
                {
                    window.Show();
                    window.UpdateLayout();
                    host.CreateControl();
                    var profile = new RdpConnection { Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port };
                    host.Configure(profile, 1024, 768);
                    var frame = new DispatcherFrame();
                    // Leave the control's own event before it is disposed, as RdpSessionView does.
                    void Finish() => window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
                    var giveUp = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
                    giveUp.Tick += (_, _) => frame.Continue = false;
                    giveUp.Start();
                    // Windows explains the refusal in a dialog without a way to continue; dismiss it.
                    var dismiss = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
                    dismiss.Tick += (_, _) => refusals += CloseThreadDialogs();
                    dismiss.Start();
                    host.Start(profile, new SignInResult("probe-user", "PROBE", new SecretValue("probe-password"), "test"),
                        () => { loggedIn = true; Finish(); },
                        reason => { code = reason; Finish(); });
                    Dispatcher.PushFrame(frame);
                    giveUp.Stop();
                    dismiss.Stop();
                }
                finally { window.Close(); }
            });
            await seen.Ended.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { listener.Stop(); }
        await server;

        string summary = $"offered {seen.Offered:X}, TLS {seen.TlsDone}, bytes after negotiation {seen.BytesAfterNegotiation}, refusals {refusals}, code {code}";
        Assert.False(loggedIn, summary);
        Assert.True((seen.Offered & ProtocolHybrid) != 0, "NLA was not offered: " + summary);
        Assert.True(code != null, "the control did not give up: " + summary);
        Assert.True(seen.BytesAfterNegotiation == 0, "sign-in data was sent: " + summary);
    }

    private sealed class VerifiedServer : RdpServerCheck
    {
        public override Task<RdpServerIdentity> ProbeAsync(string host, int port, CancellationToken ct) =>
            Task.FromResult(new RdpServerIdentity("", host, DateTime.MaxValue, null, true));
    }

    /// <summary>The whole tab: a lock while the server is still answering ends the attempt.</summary>
    [Fact]
    public async Task LockEndsAConnectionThatHasNotSignedIn()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0); // accepts, never answers
        listener.Start();
        var dir = Directory.CreateTempSubdirectory("rdphero-lock-");
        var accepted = listener.AcceptTcpClientAsync();
        try
        {
            await WindowsDesktop.OnControlThread(() =>
            {
                var services = new AppServices(new AppConfig(), new ConfigService(dir.FullName), new LogService(dir.FullName),
                    new FakeDialogService { CredentialPassword = "pw", CredentialUsername = "probe-user" });
                services.RdpTrust.Check = new VerifiedServer();
                var view = new RdpHero.Views.RdpSessionView(
                    new RdpConnection { Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port }, services);
                var window = new Window { Content = view, ShowInTaskbar = false, ShowActivated = false, Opacity = 0 };
                try
                {
                    window.Show();
                    var frame = new DispatcherFrame();
                    _ = accepted.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
                    Dispatcher.PushFrame(frame);
                    Assert.True(services.HoldsSecrets);
                    services.LockAll();
                    Assert.Contains("locked", view.StatusText.Text);
                    Assert.False(services.HoldsSecrets);
                    Assert.Empty(view.Display.Children.OfType<WindowsFormsHost>());
                }
                finally
                {
                    view.Cleanup();
                    window.Close();
                }
            });
            using var client = await accepted;
        }
        finally
        {
            listener.Stop();
            dir.Delete(true);
        }
    }

    private sealed class UnverifiedServer : RdpServerCheck
    {
        public override Task<RdpServerIdentity> ProbeAsync(string host, int port, CancellationToken ct) =>
            Task.FromResult(new RdpServerIdentity("ABCD", host, DateTime.MaxValue, "Self-signed.", true));
    }

    /// <summary>The whole tab with "Lock Passbolt: after each connection": open during the questions, locked after the attempt.</summary>
    [Fact]
    public async Task PassboltStaysOpenForTheSignInAndLocksWhenItEnds()
    {
        var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        int port = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();
        using var vault = new TestVault();
        await WindowsDesktop.OnControlThread(() =>
        {
            var services = vault.Services;
            services.Config.Ui.PassboltLock = PassboltLock.AfterEachConnection;
            services.RdpTrust.Check = new UnverifiedServer();
            var connection = new RdpConnection { Name = "srv01", Host = "127.0.0.1", Port = port };
            var open = new List<bool>();
            void Late()
            {
                vault.Now += TimeSpan.FromMinutes(30);
                services.LockPassboltIfDue();
                open.Add(services.Passbolt.IsUnlocked);
            }
            vault.Dialogs.OnConfirm = Late; // the certificate question
            vault.Dialogs.OnPick = Late; // the entry picker
            vault.Dialogs.PickIndex = 0;
            vault.Resources = [new { id = TestVault.Entry, name = "127.0.0.1", username = "alice", uri = "" }];
            var frame = new DispatcherFrame();
            var view = new RdpHero.Views.RdpSessionView(connection, services);
            var window = new Window { Content = view, ShowInTaskbar = false, ShowActivated = false, Opacity = 0 };
            var poll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            var limit = DateTime.UtcNow.AddSeconds(30);
            poll.Tick += (_, _) => frame.Continue = !view.StatusText.Text.StartsWith("Could not sign in", StringComparison.Ordinal) && DateTime.UtcNow < limit;
            try
            {
                Unlock();
                window.Show();
                poll.Start();
                Dispatcher.PushFrame(frame);
                Assert.StartsWith("Could not sign in", view.StatusText.Text);
                Assert.Equal([true, true], open);
                Assert.Equal((1, 1), (vault.Server.SecretCount, vault.Dialogs.PassphrasePromptCount));
                Assert.False(services.Passbolt.IsUnlocked);
            }
            finally
            {
                poll.Stop();
                view.Cleanup();
                window.Close();
            }

            void Unlock()
            {
                vault.Dialogs.OnConfirm = null; // the server key question comes first here
                var unlocking = new DispatcherFrame();
                var task = services.Passbolt.UnlockAsync();
                _ = task.ContinueWith(_ => unlocking.Continue = false, TaskScheduler.Default);
                Dispatcher.PushFrame(unlocking);
                task.GetAwaiter().GetResult();
                vault.Dialogs.OnConfirm = Late;
            }
        });
    }

    private delegate bool WindowCallback(IntPtr window, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern bool EnumThreadWindows(uint thread, WindowCallback callback, IntPtr parameter);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder name, int length);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    private static int CloseThreadDialogs()
    {
        int closed = 0;
        EnumThreadWindows(GetCurrentThreadId(), (window, _) =>
        {
            var name = new StringBuilder(64);
            GetClassName(window, name, name.Capacity);
            if (name.ToString() == "#32770" && PostMessage(window, 0x0010 /* WM_CLOSE */, 0, 0)) closed++;
            return true;
        }, 0);
        return closed;
    }
}
