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

    /// <summary>
    /// The whole tab: what counts is where the password came from, not what the account says while the server is still
    /// answering. The account gains or loses its Passbolt entry before or after the password is fetched.
    /// </summary>
    [Theory]
    [InlineData(RdpSignIn.Account, true, null, false)] // removed after the fetch
    [InlineData(RdpSignIn.Automatic, false, true, null)] // added while RDP Hero asks about the default account
    [InlineData(RdpSignIn.Automatic, true, false, null)] // removed there: what the question showed still counts
    [InlineData(RdpSignIn.Automatic, false, null, true)] // added after the password was typed
    public async Task PassboltStaysOpenForWhatTheSignInReallyUsed(RdpSignIn mode, bool atFirst, bool? atTheQuestion, bool? afterwards)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var vault = new TestVault { Resources = [] };
        await vault.Services.Passbolt.UnlockAsync();
        try
        {
            await WindowsDesktop.OnControlThread(() =>
            {
                var services = vault.Services;
                services.Config.Ui.PassboltLock = PassboltLock.AfterEachConnection;
                services.Config.Passbolt.KeyImported = mode != RdpSignIn.Automatic; // else the search alone would decide
                services.RdpTrust.Check = new VerifiedServer();
                var account = new CredentialAccount { Username = "alice" };
                void Link(bool? linked) { if (linked is { } on) account.PassboltResourceId = on ? TestVault.Entry : null; }
                Link(atFirst);
                services.Config.Accounts.Add(account);
                services.Config.DefaultAccountId = account.Id;
                vault.Dialogs.CredentialPassword = "typed";
                vault.Dialogs.OnConfirm = () => { Link(atTheQuestion); services.Config.Passbolt.KeyImported = true; };
                var connection = new RdpConnection { Name = "srv01", Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port };
                connection.SetSignIn(mode, account.Id);
                var view = new RdpHero.Views.RdpSessionView(connection, services);
                var window = new Window { Content = view, ShowInTaskbar = false, ShowActivated = false, Opacity = 0 };
                try
                {
                    window.Show();
                    PumpUntil(() => listener.Pending()); // the password is there, the control waits for the server
                    bool used = vault.Server.SecretCount == 1;
                    Assert.Equal(atFirst, used);
                    Assert.Equal(used ? 0 : 1, vault.Dialogs.CredentialPrompts.Count);
                    Link(afterwards);
                    // Used: it stays open for the sign-in, however long that takes. Not used: nothing holds it.
                    Assert.Equal(used, vault.IsOpenAfter(30));
                    view.ConnectButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); // Disconnect
                    Assert.False(services.Passbolt.IsUnlocked);
                }
                finally
                {
                    view.Cleanup();
                    window.Close();
                }
            });
        }
        finally { listener.Stop(); }
    }

    /// <summary>The whole tab: a sign-in without Passbolt that waits at a question does not keep it open.</summary>
    [Fact]
    public async Task ASignInWithoutPassboltDoesNotKeepItOpen()
    {
        using var vault = new TestVault();
        await vault.Services.Passbolt.UnlockAsync();
        await WindowsDesktop.OnControlThread(() =>
        {
            vault.Services.Config.Ui.PassboltLock = PassboltLock.AfterOneMinute;
            vault.Services.RdpTrust.Check = new UnverifiedServer();
            var connection = new RdpConnection { Name = "srv01", Host = "127.0.0.1", Port = 1 };
            connection.SetSignIn(RdpSignIn.RemoteCredentialGuard);
            bool? open = null;
            vault.Dialogs.ConfirmResponse = false; // the certificate question: No
            vault.Dialogs.OnConfirm = () => open = vault.IsOpenAfter(1);
            var view = new RdpHero.Views.RdpSessionView(connection, vault.Services);
            var window = new Window { Content = view, ShowInTaskbar = false, ShowActivated = false, Opacity = 0 };
            try
            {
                window.Show();
                PumpUntil(() => view.StatusText.Text.StartsWith("Not connected", StringComparison.Ordinal));
                Assert.False(open);
            }
            finally
            {
                view.Cleanup();
                window.Close();
            }
        });
    }

    /// <summary>The whole tab: the server is back, Passbolt is locked, and nothing asks for the passphrase.</summary>
    [Fact]
    public async Task ReconnectingWithALockedPassboltWaitsForTheUser()
    {
        using var vault = new TestVault();
        await WindowsDesktop.OnControlThread(() =>
        {
            vault.Services.RdpTrust.Check = new VerifiedServer();
            var connection = new RdpConnection { Name = "srv01", Host = "127.0.0.1", Port = 1 };
            connection.SetSignIn(RdpSignIn.Passbolt, passboltResourceId: TestVault.Entry);
            var view = new RdpHero.Views.RdpSessionView(connection, vault.Services);
            view._reconnector.Knock = (_, _, _) => Task.FromResult(true);
            view._reconnector.Delay = (_, _) => Task.CompletedTask;
            var window = new Window { Content = view, ShowInTaskbar = false, ShowActivated = false, Opacity = 0 };
            try
            {
                vault.Dialogs.Passphrase = null; // the first, normal attempt asks, and the user cancels
                window.Show();
                PumpUntil(() => vault.Dialogs.Notices.Count > 0 && view.WaitButton.IsVisible);
                Assert.Equal(1, vault.Dialogs.PassphrasePromptCount);
                view.WaitButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                PumpUntil(() => view.StatusText.Text.Contains("answers again"));
                Assert.Equal((1, 1), (vault.Dialogs.PassphrasePromptCount, vault.Dialogs.Notices.Count));
            }
            finally
            {
                view.Cleanup();
                window.Close();
            }
        });
    }

    /// <summary>The whole tab, RDP and SSH: the connection breaks off, and by then the sign-in would be another one than before.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATabReconnectsOnlyWithTheSignInItHad(bool rdp)
    {
        using var vault = new TestVault();
        await vault.Services.Passbolt.UnlockAsync();
        await WindowsDesktop.OnControlThread(() =>
        {
            vault.Services.RdpTrust.Check = new VerifiedServer();
            CredentialConnection connection = rdp ? new RdpConnection { Name = "srv01", Host = "127.0.0.1", Port = 1 }
                : new SshConnection { Name = "srv01", Host = "127.0.0.1", Port = 1 };
            connection.PassboltResourceId = TestVault.Entry;
            var view = RdpHero.Views.SessionViewFactory.Create(connection, vault.Services);
            var reconnector = view is RdpHero.Views.RdpSessionView r ? r._reconnector : ((RdpHero.Views.SshSessionView)view)._reconnector;
            string Status() => view is RdpHero.Views.RdpSessionView v ? v.StatusText.Text : ((RdpHero.Views.SshSessionView)view).StatusText.Text;
            reconnector.Knock = (_, _, _) => Task.FromResult(true);
            reconnector.Delay = (_, _) => Task.CompletedTask;
            var window = new Window { Content = view, ShowInTaskbar = false, ShowActivated = false, Opacity = 0 };
            try
            {
                window.Show();
                PumpUntil(() => vault.Server.SecretCount == 1 && !vault.Services.IsSigningIn); // the first attempt failed: the port is closed
                string failed = Status();
                Assert.DoesNotContain("answers again", failed);
                reconnector.SessionStarted(("127.0.0.1:1", new SignedIn("x", "someone else"))); // as if it had worked, as someone else
                reconnector.ConnectionLost("127.0.0.1", 1);
                PumpUntil(() => Status().Contains("answers again"));
                Assert.Equal(2, vault.Server.SecretCount); // it looked, and sent nothing
                // Now the user connects. They were only told that the server is back, so they are asked.
                vault.Dialogs.ConfirmResponse = false;
                var button = view is RdpHero.Views.RdpSessionView tab ? tab.ConnectButton : ((RdpHero.Views.SshSessionView)view).Retry;
                button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                PumpUntil(() => Status() == "Sign-in cancelled");
                Assert.Contains("Before: someone else", vault.Dialogs.LastConfirmMessage);
            }
            finally
            {
                ((RdpHero.Views.ISessionView)view).Cleanup();
                window.Close();
            }
        });
    }

    /// <summary>
    /// The whole tab, with a server on this PC that refuses the password. Closing the connection looks like the network, but it can be a refusal
    /// too, and repeating it could lock the account.
    /// </summary>
    [Theory]
    [InlineData(SshAnswer.Refuse)]
    [InlineData(SshAnswer.Disconnect)]
    [InlineData(SshAnswer.Drop)]
    [InlineData(SshAnswer.AskAgain)]
    public async Task AnSshSignInThatMayBeRefusedIsNotRepeated(SshAnswer answer)
    {
        using var server = new RefusingSshServer { Answer = answer };
        using var vault = new TestVault();
        await vault.Services.Passbolt.UnlockAsync();
        await WindowsDesktop.OnControlThread(() =>
        {
            var connection = new SshConnection { Name = "srv01", Host = "127.0.0.1", Port = server.Port, PassboltResourceId = TestVault.Entry };
            var view = new RdpHero.Views.SshSessionView(connection, vault.Services);
            view._reconnector.Knock = (_, _, _) => Task.FromResult(true);
            view._reconnector.Delay = (_, ct) => Task.Delay(10, ct); // not at once: the attempt before has to end first
            var window = new Window { Content = view, ShowInTaskbar = false, ShowActivated = false, Opacity = 0 };
            void GoesOutOnce(int tried)
            {
                PumpUntil(() => server.Tried >= tried && !vault.Services.IsSigningIn);
                var until = DateTime.UtcNow.AddSeconds(1); // a repetition would come after a few hundredths of a second
                PumpUntil(() => DateTime.UtcNow > until);
                Assert.True(server.Tried == tried, $"{server.Tried} instead of {tried}: {view.StatusText.Text}");
                Assert.False(view._reconnector.IsWaiting);
            }
            try
            {
                window.Show();
                GoesOutOnce(1);
                view._reconnector.ConnectionLost("127.0.0.1", server.Port); // as if a session had broken off
                GoesOutOnce(2);
                Assert.Contains("does not try again by itself", view.StatusText.Text);
                view.WaitButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                GoesOutOnce(3);
            }
            finally
            {
                view.Cleanup();
                window.Close();
            }
        });
    }

    /// <summary>The other way round: the network cuts a session, and the server needs a moment until it speaks SSH again.</summary>
    [Fact]
    public async Task ACutSshSessionComesBack()
    {
        using var server = new RefusingSshServer { Answer = SshAnswer.Accept };
        using var vault = new TestVault();
        await vault.Services.Passbolt.UnlockAsync();
        await WindowsDesktop.OnControlThread(() =>
        {
            var connection = new SshConnection { Name = "srv01", Host = "127.0.0.1", Port = server.Port, PassboltResourceId = TestVault.Entry };
            var view = new RdpHero.Views.SshSessionView(connection, vault.Services);
            view._reconnector.Delay = (_, ct) => Task.Delay(10, ct);
            var window = new Window { Content = view, ShowInTaskbar = false, ShowActivated = false, Opacity = 0 };
            try
            {
                window.Show();
                PumpUntil(() => view.StatusText.Text.StartsWith("Connected", StringComparison.Ordinal));
                // The first connection only looks whether the port answers.
                foreach (var _ in Enumerable.Range(0, 3)) server.Next.Enqueue(SshAnswer.NoGreeting);
                server.Cut();
                PumpUntil(() => server.Next.IsEmpty && view.StatusText.Text.StartsWith("Connected", StringComparison.Ordinal));
                Assert.Equal(2, server.Tried);
            }
            finally
            {
                view.Cleanup();
                window.Close();
            }
        });
    }

    private static void PumpUntil(Func<bool> done)
    {
        var frame = new DispatcherFrame();
        var poll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        var limit = DateTime.UtcNow.AddSeconds(20);
        poll.Tick += (_, _) => frame.Continue = !done() && DateTime.UtcNow < limit;
        poll.Start();
        Dispatcher.PushFrame(frame);
        poll.Stop();
        Assert.True(done(), "timed out");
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
