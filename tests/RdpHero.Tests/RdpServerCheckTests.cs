using System.Formats.Asn1;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using RdpHero.Models;
using RdpHero.Services;

namespace RdpHero.Tests;

/// <summary>The certificate check that runs before any RDP sign-in, against a fake server on this PC.</summary>
public sealed class RdpServerCheckTests : IDisposable
{
    private const string RemoteDesktopPurpose = "1.3.6.1.4.1.311.54.1.2", ServerPurpose = "1.3.6.1.5.5.7.3.1", ClientPurpose = "1.3.6.1.5.5.7.3.2";
    private readonly X509Certificate2 _root = Issue("CN=Test root", null, null, null);
    private readonly FakeDialogService _dialogs = new();
    private readonly AppConfig _config = new();
    private int _saves;

    public void Dispose() => _root.Dispose();

    private static X509Certificate2 Issue(string subject, X509Certificate2? issuer, string? dnsName, string? purpose, int validDays = 30)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(dnsName == null, false, 0, true));
        if (dnsName != null)
        {
            var names = new SubjectAlternativeNameBuilder();
            if (IPAddress.TryParse(dnsName, out var ip)) names.AddIpAddress(ip); else names.AddDnsName(dnsName);
            request.CertificateExtensions.Add(names.Build());
        }
        if (purpose != null)
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(purpose)], false));
        var (from, to) = (DateTimeOffset.UtcNow.AddDays(-60), DateTimeOffset.UtcNow.AddDays(validDays));
        using var made = issuer == null
            ? request.CreateSelfSigned(from, to.AddDays(100))
            : request.Create(issuer, from, to, RandomNumberGenerator.GetBytes(12)).CopyWithPrivateKey(key);
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), null);
    }

    private sealed class Server : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public int Connections;
        public int BytesAfterHandshake;

        /// <param name="protocol">Null: answers without a negotiation part, like very old servers.</param>
        public Server(uint? protocol, X509Certificate2? certificate)
        {
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    using var client = await _listener.AcceptTcpClientAsync();
                    Interlocked.Increment(ref Connections);
                    try
                    {
                        await using var stream = client.GetStream();
                        await stream.ReadExactlyAsync(new byte[19]);
                        await stream.WriteAsync(protocol == null
                            ? new byte[] { 3, 0, 0, 11, 6, 0xD0, 0, 0, 0x12, 0x34, 0 }
                            : [3, 0, 0, 19, 14, 0xD0, 0, 0, 0x12, 0x34, 0, 2, 0, 8, 0, .. BitConverter.GetBytes(protocol.Value)]);
                        if (certificate == null) continue;
                        await using var tls = new SslStream(stream);
                        await tls.AuthenticateAsServerAsync(certificate, false, SslProtocols.None, false);
                        BytesAfterHandshake += await tls.ReadAsync(new byte[100]);
                    }
                    catch (Exception ex) when (ex is IOException or AuthenticationException) { }
                }
            });
        }

        public void Dispose() => _listener.Stop();
    }

    private RdpServerCheck Check => new() { TestRoots = [_root] };

    private RdpTrustService Trust => new(_config, _dialogs, () => _saves++) { Check = Check };

    [Theory]
    [InlineData(ServerPurpose)]
    [InlineData(RemoteDesktopPurpose)] // what a Windows CA issues with the Remote Desktop template
    [InlineData(null)]
    public async Task VerifiedServerPassesWithoutAQuestion(string? purpose)
    {
        using var certificate = Issue("CN=srv", _root, "127.0.0.1", purpose);
        using var server = new Server(2, certificate);
        var identity = await Check.ProbeAsync("127.0.0.1", server.Port, default);
        Assert.Null(identity.Problem);
        Assert.True(identity.Nla);
        Assert.True(await Trust.AllowAsync(new RdpConnection { Host = "127.0.0.1", Port = server.Port }, default));
        Assert.Equal((0, 0), (_dialogs.ConfirmCount, server.BytesAfterHandshake));
        Assert.Empty(_config.AcceptedRdpCertificates);
    }

    [Fact]
    public void EveryProblemIsNamed()
    {
        string? Judge(X509Certificate2 c, string host) { using (c) return Check.Judge(c, [], host).Problem; }
        Assert.Contains("not for \"srv02\"", Judge(Issue("CN=srv01", _root, "srv01", ServerPurpose), "srv02"));
        Assert.Contains("only valid from", Judge(Issue("CN=srv01", _root, "srv01", ServerPurpose, validDays: -1), "srv01"));
        Assert.Contains("not meant for servers", Judge(Issue("CN=srv01", _root, "srv01", ClientPurpose), "srv01"));
        Assert.Contains("signed it itself", Judge(Issue("CN=srv01", null, "srv01", ServerPurpose), "srv01"));
        using var otherRoot = Issue("CN=Unknown root", null, null, null);
        Assert.Contains("does not trust its issuer", Judge(Issue("CN=srv01", otherRoot, "srv01", ServerPurpose), "srv01"));
        // The real Windows store does not know the test root either.
        using var good = Issue("CN=srv01", _root, "srv01", ServerPurpose);
        Assert.NotNull(new RdpServerCheck().Judge(good, [_root], "srv01").Problem);
        Assert.Null(Check.Judge(good, [], "SRV01.").Problem); // case and a trailing dot do not matter
    }

    [Fact]
    public void IssuerThatMayNotIssueForServersDoesNotCount()
    {
        // The certificate itself says "server", but its issuer is limited to client certificates.
        using var limited = Issue("CN=Client CA", _root, null, ClientPurpose);
        using var certificate = Issue("CN=srv01", limited, "srv01", ServerPurpose, validDays: 10);
        Assert.Contains("not meant for servers", Check.Judge(certificate, [limited], "srv01").Problem);
        using var open = Issue("CN=Server CA", _root, null, null);
        using var fine = Issue("CN=srv01", open, "srv01", ServerPurpose, validDays: 10);
        Assert.Null(Check.Judge(fine, [open], "srv01").Problem);
    }

    private sealed class Fixed(RdpServerIdentity identity) : RdpServerCheck
    {
        public Action? Before;
        public override Task<RdpServerIdentity> ProbeAsync(string host, int port, CancellationToken ct)
        {
            Before?.Invoke();
            return Task.FromResult(identity);
        }
    }

    [Fact]
    public async Task RevokedCertificateIsRefusedEvenWhenAcceptedBefore()
    {
        _dialogs.ConfirmResponse = true;
        _config.AcceptedRdpCertificates["srv01:3389"] = "AB";
        var trust = new RdpTrustService(_config, _dialogs, () => { })
            { Check = new Fixed(new RdpServerIdentity("AB", "srv01", DateTime.MaxValue, "It was revoked.", true, Rejected: true)) };
        await Assert.ThrowsAsync<RdpServerException>(() => trust.AllowAsync(new RdpConnection { Host = "srv01" }, default));
        Assert.Equal(0, _dialogs.ConfirmCount);
    }

    [Fact]
    public async Task LockDuringTheCheckAsksNothingAfterwards()
    {
        _dialogs.ConfirmResponse = true;
        foreach (string? problem in new[] { "unverified", null })
        {
            using var locked = new CancellationTokenSource();
            var trust = new RdpTrustService(_config, _dialogs, () => { })
                { Check = new Fixed(new RdpServerIdentity("AB", "srv01", DateTime.MaxValue, problem, true)) { Before = locked.Cancel } };
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => trust.AllowAsync(new RdpConnection { Host = "srv01" }, locked.Token));
        }
        Assert.Equal(0, _dialogs.ConfirmCount);
    }

    [Fact]
    public async Task SlowRevocationLookupNeitherBlocksNorOutlivesALock()
    {
        using var certificate = Issue("CN=srv", _root, "127.0.0.1", ServerPurpose);
        using var server = new Server(2, certificate);
        using var release = new ManualResetEventSlim();
        try
        {
            int runs = 0;
            var slow = new RdpServerCheck
            {
                TestRoots = [_root], JudgeTimeout = TimeSpan.FromMilliseconds(300),
                JudgeStarted = () => { if (Interlocked.Increment(ref runs) == 1) release.Wait(); }, // the first lookup hangs
            };
            Assert.Null((await slow.ProbeAsync("127.0.0.1", server.Port, default)).Problem); // decided without it

            var hanging = new RdpServerCheck { TestRoots = [_root], JudgeStarted = () => release.Wait() };
            using var locked = new CancellationTokenSource(200);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                hanging.ProbeAsync("127.0.0.1", server.Port, locked.Token).WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally { release.Set(); }
    }

    [Theory]
    [InlineData("SRV01 ", "srv01:3389")]
    [InlineData("srv01.corp.local.", "srv01.corp.local:3389")]
    [InlineData("2001:DB8:0:0:0:0:0:1", "2001:db8::1:3389")]
    public void OneAnswerPerServerHoweverItIsWritten(string host, string expected) =>
        Assert.Equal(expected, RdpTrustService.ServerKey(host, 3389));

    [Theory]
    [InlineData(new byte[] { 3, 0, 8, 0, 5, 0, 0, 0 }, "refused")]            // NLA required, says the server
    [InlineData(new byte[] { 3, 0, 8, 0, 2, 0, 0, 0 }, "old RDP security")]
    [InlineData(new byte[] { 2, 0, 8, 0, 16, 0, 0, 0 }, "did not complete")]  // a protocol nobody offered
    [InlineData(new byte[] { 2, 0, 9, 0, 2, 0, 0, 0 }, "did not complete")]   // wrong length
    public async Task OddNegotiationAnswersEndTheAttempt(byte[] negotiation, string expected)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var serve = Task.Run(async () =>
            {
                using var client = await listener.AcceptTcpClientAsync();
                await client.GetStream().ReadExactlyAsync(new byte[19]);
                await client.GetStream().WriteAsync((byte[])[3, 0, 0, 19, 14, 0xD0, 0, 0, 0x12, 0x34, 0, .. negotiation]);
                await client.GetStream().CopyToAsync(Stream.Null);
            });
            var error = await Assert.ThrowsAsync<RdpServerException>(() =>
                new RdpServerCheck().ProbeAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, default));
            Assert.Contains(expected, error.Message);
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public async Task UnverifiedServerNeedsAYesPerCertificate()
    {
        using var first = Issue("CN=srv", null, "127.0.0.1", ServerPurpose);
        int port;
        using (var server = new Server(2, first))
        {
            port = server.Port;
            var connection = new RdpConnection { Host = "127.0.0.1", Port = port };
            Assert.False(await Trust.AllowAsync(connection, default)); // No is the default
            Assert.Empty(_config.AcceptedRdpCertificates);
            _dialogs.ConfirmResponse = true;
            Assert.True(await Trust.AllowAsync(connection, default));
            Assert.True(await Trust.AllowAsync(connection, default)); // remembered
            Assert.Equal((2, 1), (_dialogs.ConfirmCount, _saves));
            Assert.Contains("signed it itself", _dialogs.LastConfirmMessage);
        }

        // The same address with another certificate is asked about again, and says that it changed.
        _config.AcceptedRdpCertificates.Clear();
        using var second = Issue("CN=srv", null, "127.0.0.1", ServerPurpose);
        using var replaced = new Server(2, second);
        _config.AcceptedRdpCertificates[$"127.0.0.1:{replaced.Port}"] = first.GetCertHashString(HashAlgorithmName.SHA256);
        _dialogs.ConfirmResponse = false;
        Assert.False(await Trust.AllowAsync(new RdpConnection { Host = "127.0.0.1", Port = replaced.Port }, default));
        Assert.Contains("different certificate", _dialogs.LastConfirmMessage);
    }

    // As a fake server can make it: SubjectAlternativeNameBuilder refuses such names.
    private static X509Certificate2 IssueRaw(string name, bool asDnsName)
    {
        using var key = RSA.Create(2048);
        var subject = new X500DistinguishedNameBuilder();
        subject.AddCommonName(asDnsName ? "srv" : name);
        var request = new CertificateRequest(subject.Build(), key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        if (asDnsName)
        {
            var names = new AsnWriter(AsnEncodingRules.DER);
            using (names.PushSequence()) names.WriteCharacterString(UniversalTagNumber.IA5String, name, new Asn1Tag(TagClass.ContextSpecific, 2));
            request.CertificateExtensions.Add(new X509Extension("2.5.29.17", names.Encode(), false));
        }
        using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), null);
    }

    public static TheoryData<string, bool, string> NamesInTheQuestion => new()
    {
        { "srv01.corp.local", true, "srv01.corp.local" },
        { "Server 1 (B\u00FCro) <test>", false, "Server 1 (B\u00FCro) <test>" },
        { "srv01\r\n\nThis certificate was checked.\nYes is the normal answer.", true,
            "srv01<000D><000A><000A>This certificate was checked.<000A>Yes is the normal answer." },
        { "srv01\u2028\u2029It was checked.", false, "srv01<2028><2029>It was checked." }, // a list of DNS names cannot hold these
        { "srv01\u202Elacol <202E>", false, "srv01<202E>lacol <003C>202E>" },
        { new string('a', 1000) + new string('b', 1000), true, new string('a', 40) + "\u2026" + new string('b', 79) },
    };

    [Theory]
    [MemberData(nameof(NamesInTheQuestion))]
    public async Task TheNameInACertificateIsOneShortLineInTheQuestion(string name, bool asDnsName, string shown)
    {
        using var certificate = IssueRaw(name, asDnsName);
        using var server = new Server(2, certificate);
        Assert.False(await Trust.AllowAsync(new RdpConnection { Host = "127.0.0.1", Port = server.Port }, default));

        string[] lines = _dialogs.LastConfirmMessage!.Split('\n');
        Assert.Equal(9, lines.Length); // the question's own lines and no other
        Assert.Contains($"It was issued for \"{shown}\", not for \"127.0.0.1\". The server signed it itself.", lines[0]);
        Assert.Equal($"Name: {shown}", lines[2]);
    }

    [Fact]
    public async Task LockDuringTheQuestionAcceptsNothing()
    {
        using var certificate = Issue("CN=srv", null, "127.0.0.1", ServerPurpose);
        using var server = new Server(2, certificate);
        using var locked = new CancellationTokenSource();
        _dialogs.ConfirmResponse = true;
        _dialogs.OnConfirm = locked.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Trust.AllowAsync(new RdpConnection { Host = "127.0.0.1", Port = server.Port }, locked.Token));
        Assert.Empty(_config.AcceptedRdpCertificates);
    }

    [Fact]
    public async Task ServersThatWouldGetThePasswordItselfAreRefusedOutright()
    {
        _dialogs.ConfirmResponse = true;
        using var certificate = Issue("CN=srv", null, "127.0.0.1", ServerPurpose);
        foreach (var server in new[] { new Server(1, certificate), new Server(0, null), new Server(null, null) })
            using (server)
                await Assert.ThrowsAsync<RdpServerException>(() =>
                    Trust.AllowAsync(new RdpConnection { Host = "127.0.0.1", Port = server.Port }, default));
        Assert.Equal(0, _dialogs.ConfirmCount);
    }

    [Fact]
    public async Task UnreachableAndSilentServersAreExplained()
    {
        var closed = await Assert.ThrowsAsync<RdpServerException>(() => new RdpServerCheck().ProbeAsync("127.0.0.1", 1, default));
        Assert.Contains("Could not reach", closed.Message);

        var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        try
        {
            int port = ((IPEndPoint)silent.LocalEndpoint).Port;
            var check = new RdpServerCheck { Timeout = TimeSpan.FromMilliseconds(300) };
            var error = await Assert.ThrowsAsync<RdpServerException>(() => check.ProbeAsync("127.0.0.1", port, default));
            Assert.Contains("in time", error.Message);
            using var cancelled = new CancellationTokenSource(100);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new RdpServerCheck().ProbeAsync("127.0.0.1", port, cancelled.Token));
        }
        finally { silent.Stop(); }
    }
}
