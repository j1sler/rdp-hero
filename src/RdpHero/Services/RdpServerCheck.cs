using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using RdpHero.Models;

namespace RdpHero.Services;

/// <summary>The server cannot be used; the message is meant for the user.</summary>
public sealed class RdpServerException(string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>The server did not get as far as an answer, as while it starts. Trying again later can help.</summary>
    public bool NoAnswer { get; init; }
}

/// <param name="Fingerprint">SHA-256 of the certificate, hex.</param>
/// <param name="Problem">Why the certificate does not prove the server's identity; null when it does.</param>
/// <param name="Nla">The server signs in through NLA (CredSSP).</param>
/// <param name="Rejected">Revoked or distrusted: the user cannot accept it either.</param>
public sealed record RdpServerIdentity(string Fingerprint, string Subject, DateTime ValidUntil, string? Problem, bool Nla, bool Rejected = false);

/// <summary>
/// Looks at an RDP server's certificate before the Windows control connects. Needed because, with NLA, the
/// control answers the server's NTLM challenge first and checks the certificate afterwards: a fake server
/// would get material for guessing the password offline.
///
/// This is a connection of its own that ends after the TLS handshake and sends nothing about the user. An
/// attacker who controls the network path can still let it pass and take over the next connection.
/// </summary>
public class RdpServerCheck
{
    private const uint Tls = 1, Nla = 2, NlaExtended = 8;
    private const string ServerAuthentication = "1.3.6.1.5.5.7.3.1", RemoteDesktopAuthentication = "1.3.6.1.4.1.311.54.1.2";

    internal TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(15);

    internal TimeSpan JudgeTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>For tests: runs on the worker thread before a certificate is judged.</summary>
    internal Action? JudgeStarted { get; init; }

    /// <summary>Roots to trust instead of the Windows store, for tests.</summary>
    internal X509Certificate2Collection? TestRoots { get; init; }

    public virtual async Task<RdpServerIdentity> ProbeAsync(string host, int port, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Timeout);
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(host, port, limit.Token);
            await using var stream = client.GetStream();
            uint protocol = await NegotiateAsync(stream, limit.Token);
            if (protocol == 0)
                throw new RdpServerException($"{host} only offers old RDP security, which cannot prove the server's identity. " +
                    "RDP Hero did not sign in. Turn on Network Level Authentication on the server.");

            // Copies of the bytes, so nothing needs disposing when the handshake fails or the caller stops waiting.
            byte[]? presented = null;
            var extra = new List<byte[]>();
            // Accepts anything here: nothing is sent over this connection, and the real verdict is Judge's.
            await using var tls = new SslStream(stream, false, (_, certificate, chain, _) =>
            {
                presented = certificate?.GetRawCertData();
                foreach (var element in chain?.ChainElements ?? Enumerable.Empty<X509ChainElement>()) extra.Add(element.Certificate.RawData);
                return true;
            });
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, limit.Token);
            if (presented == null) throw new RdpServerException($"{host} did not show a certificate.");
            var identity = await JudgeWithinAsync(presented, extra, host, ct);
            return identity with { Nla = protocol is Nla or NlaExtended };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new RdpServerException($"{host}:{port} did not answer in time.") { NoAnswer = true };
        }
        catch (TimeoutException ex)
        {
            throw new RdpServerException($"The certificate of {host} could not be checked in time.", ex);
        }
        catch (SocketException ex)
        {
            throw new RdpServerException($"Could not reach {host}:{port}. {ex.Message}", ex) { NoAnswer = true };
        }
        catch (Exception ex) when (ex is IOException or AuthenticationException)
        {
            throw new RdpServerException($"{host}:{port} did not complete a secure RDP handshake. RDP Hero did not sign in.", ex) { NoAnswer = ex is IOException };
        }
    }

    /// <summary>The X.224 exchange that opens every RDP connection. Returns the protocol the server chose.</summary>
    private static async Task<uint> NegotiateAsync(Stream stream, CancellationToken ct)
    {
        byte[] request = [3, 0, 0, 19, 14, 0xE0, 0, 0, 0, 0, 0, 1, 0, 8, 0, (byte)(Tls | Nla | NlaExtended), 0, 0, 0];
        await stream.WriteAsync(request, ct);

        var header = new byte[4];
        await stream.ReadExactlyAsync(header, ct);
        int length = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2)) - header.Length;
        if (header[0] != 3 || length is < 7 or > 512) throw new IOException("Not an RDP server.");
        var reply = new byte[length];
        await stream.ReadExactlyAsync(reply, ct);
        if (reply[0] != length - 1 || reply[1] != 0xD0) throw new IOException("Not an RDP server.");
        if (reply.Length == 7) return 0; // no negotiation part: old RDP security
        if (reply.Length != 15 || BinaryPrimitives.ReadUInt16LittleEndian(reply.AsSpan(9)) != 8) throw new IOException("Malformed RDP answer.");
        uint value = BinaryPrimitives.ReadUInt32LittleEndian(reply.AsSpan(11));
        return (reply[7], value) switch
        {
            (2, 0 or Tls or Nla or NlaExtended) => value,
            (3, 2) => 0, // "TLS not allowed by server"
            (3, 3) => throw new RdpServerException("The server has no certificate for secure RDP. RDP Hero did not sign in."),
            (3, _) => throw new RdpServerException($"The server refused a secure RDP connection (code {value})."),
            _ => throw new IOException("Malformed RDP answer."),
        };
    }

    /// <summary>
    /// Judges on a worker thread and never waits longer than <see cref="JudgeTimeout"/>: looking up revocation
    /// lists can hang on servers that are not reachable from here. In that case it decides without them.
    /// </summary>
    private async Task<RdpServerIdentity> JudgeWithinAsync(byte[] presented, List<byte[]> extra, string host, CancellationToken ct)
    {
        RdpServerIdentity Run(bool online)
        {
            JudgeStarted?.Invoke();
            using var certificate = X509CertificateLoader.LoadCertificate(presented);
            var others = new X509Certificate2Collection(extra.Select(X509CertificateLoader.LoadCertificate).ToArray());
            try
            {
                var (problem, rejected) = Judge(certificate, others, host, online);
                return new RdpServerIdentity(certificate.GetCertHashString(HashAlgorithmName.SHA256),
                    NameOf(certificate),
                    certificate.NotAfter, problem, false, rejected);
            }
            finally { foreach (var other in others) other.Dispose(); }
        }

        try { return await Task.Run(() => Run(true), ct).WaitAsync(JudgeTimeout, ct); }
        catch (TimeoutException) { return await Task.Run(() => Run(false), ct).WaitAsync(JudgeTimeout, ct); }
    }

    /// <summary>Only for showing: whoever made the certificate chose the name.</summary>
    private static string NameOf(X509Certificate2 certificate) =>
        OneShortLine(certificate.GetNameInfo(X509NameType.DnsName, false) is { Length: > 0 } name ? name : certificate.Subject);

    /// <summary>
    /// Characters that cannot be seen, break the line or turn the reading direction show as their code, and a long text is cut in the
    /// middle. So a name cannot pass for a part of the question or push the rest of it away.
    /// </summary>
    private static string OneShortLine(string text)
    {
        // A "<202E>" that is really in the name gets a code for its bracket, so the two never look the same.
        text = string.Concat(Regex.Replace(text, "<(?=[0-9A-F]{4,6}>)", "<003C>").EnumerateRunes().Select(rune =>
            rune.Value == 0xFFFD || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator
                or UnicodeCategory.ParagraphSeparator or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned
                ? $"<{rune.Value:X4}>" : rune.ToString()));
        if (text.Length <= 120) return text;
        int start = char.IsLowSurrogate(text[40]) ? 39 : 40, end = text.Length - 79;
        if (char.IsLowSurrogate(text[end])) end++;
        return text[..start] + "\u2026" + text[end..];
    }

    /// <summary>
    /// No problem when Windows trusts the certificate for this host, else the reason in one or two sentences.
    /// An unreachable revocation list is no reason: the control applies its own rule for that when it connects.
    /// </summary>
    internal (string? Problem, bool Rejected) Judge(X509Certificate2 certificate, X509Certificate2Collection extra, string host, bool online = true)
    {
        // The chain must allow one of these purposes from the root down. Certificates made for Remote Desktop
        // often carry only their own.
        var status = Build(ServerAuthentication);
        if (status.HasFlag(X509ChainStatusFlags.NotValidForUsage)) status = Build(RemoteDesktopAuthentication);

        var reasons = new List<string>();
        bool rejected = (status & (X509ChainStatusFlags.Revoked | X509ChainStatusFlags.ExplicitDistrust)) != 0;
        if (rejected) reasons.Add("It was revoked or is distrusted on this PC.");
        if (!certificate.MatchesHostname(host.TrimEnd('.')))
            reasons.Add($"It was issued for \"{NameOf(certificate)}\", not for \"{host}\".");
        if (status.HasFlag(X509ChainStatusFlags.NotValidForUsage)) reasons.Add("It is not meant for servers.");
        if (status.HasFlag(X509ChainStatusFlags.NotTimeValid)) reasons.Add($"It is only valid from {certificate.NotBefore:yyyy-MM-dd} to {certificate.NotAfter:yyyy-MM-dd}.");
        if ((status & (X509ChainStatusFlags.UntrustedRoot | X509ChainStatusFlags.PartialChain)) != 0)
            reasons.Add(certificate.SubjectName.RawData.AsSpan().SequenceEqual(certificate.IssuerName.RawData)
                ? "The server signed it itself." : "This PC does not trust its issuer.");
        if (status != X509ChainStatusFlags.NoError && reasons.Count == 0) reasons.Add($"Windows rejects it ({status}).");
        return (reasons.Count == 0 ? null : string.Join(' ', reasons), rejected);

        X509ChainStatusFlags Build(string purpose)
        {
            using var chain = new X509Chain();
            chain.ChainPolicy.ApplicationPolicy.Add(new Oid(purpose));
            chain.ChainPolicy.ExtraStore.AddRange(extra);
            chain.ChainPolicy.RevocationMode = online ? X509RevocationMode.Online : X509RevocationMode.Offline;
            chain.ChainPolicy.RevocationFlag = X509RevocationFlag.ExcludeRoot;
            chain.ChainPolicy.UrlRetrievalTimeout = TimeSpan.FromSeconds(5);
            chain.ChainPolicy.DisableCertificateDownloads = !online;
            if (TestRoots != null)
            {
                chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.AddRange(TestRoots);
            }
            chain.Build(certificate);
            var result = chain.ChainStatus.Aggregate(X509ChainStatusFlags.NoError, (all, x) => all | x.Status)
                & ~(X509ChainStatusFlags.RevocationStatusUnknown | X509ChainStatusFlags.OfflineRevocation);
            foreach (var element in chain.ChainElements) element.Certificate.Dispose();
            return result;
        }
    }
}

/// <summary>
/// Decides whether RDP Hero may sign in to an RDP server. A verified certificate passes silently. Otherwise the
/// user decides, once per server and certificate.
/// </summary>
public sealed class RdpTrustService(AppConfig config, IDialogService dialogs, Action saveConfig)
{
    /// <summary>Replaceable for tests.</summary>
    internal RdpServerCheck Check { get; set; } = new();

    /// <summary>One spelling per server: "SRV01 " and "srv01", or two ways to write the same IPv6 address.</summary>
    internal static string ServerKey(string host, int port)
    {
        host = host.Trim().TrimEnd('.');
        return $"{(System.Net.IPAddress.TryParse(host, out var address) ? address.ToString() : host.ToLowerInvariant())}:{port}";
    }

    /// <summary>False when the user declines; <paramref name="quiet"/> throws <see cref="UserNeededException"/> instead of asking. Throws <see cref="RdpServerException"/> when there is nothing to decide.</summary>
    public async Task<bool> AllowAsync(RdpConnection connection, CancellationToken ct, bool quiet = false)
    {
        var identity = await Check.ProbeAsync(connection.Host, connection.Port, ct);
        ct.ThrowIfCancellationRequested(); // locked or closed meanwhile: no late question
        if (identity.Problem == null) return true;
        if (identity.Rejected)
            throw new RdpServerException($"The certificate of {connection.Host} must not be used. {identity.Problem} RDP Hero did not sign in.");
        // Without NLA the password itself would go to whoever holds this certificate.
        if (!identity.Nla)
            throw new RdpServerException($"The certificate of {connection.Host} cannot be verified, and the server does not use " +
                $"Network Level Authentication. RDP Hero did not sign in. {identity.Problem}");

        string server = ServerKey(connection.Host, connection.Port);
        bool known = config.AcceptedRdpCertificates.TryGetValue(server, out var accepted);
        if (known && string.Equals(accepted, identity.Fingerprint, StringComparison.OrdinalIgnoreCase)) return true;

        if (quiet) throw new UserNeededException();
        string message =
            (known ? "This server shows a different certificate than the one you accepted before. Windows renews its own certificates " +
                "about twice a year, but a fake server would look the same.\n\n" : "") +
            $"The certificate of {server} does not prove that this is the right server. {identity.Problem}\n\n" +
            $"Name: {identity.Subject}\nValid until: {identity.ValidUntil:yyyy-MM-dd}\nSHA-256: {identity.Fingerprint}\n\n" +
            "A fake server could use the sign-in to guess your password. Windows may still refuse the connection.\n\n" +
            "Sign in anyway? RDP Hero remembers a Yes for this certificate.";
        if (!dialogs.Confirm(known ? "The server's certificate changed" : "Server not verified", message)) return false;
        ct.ThrowIfCancellationRequested(); // locked while the question was open
        config.AcceptedRdpCertificates[server] = identity.Fingerprint;
        saveConfig();
        return true;
    }
}
