using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace RdpHero.Tests;

/// <summary>What <see cref="RefusingSshServer"/> does with a connection.</summary>
public enum SshAnswer
{
    /// <summary>Says no to every sign-in.</summary>
    Refuse,

    /// <summary>Says no by closing with a reason, as OpenSSH does after too many attempts.</summary>
    Disconnect,

    /// <summary>Takes the sign-in and closes the connection without a word.</summary>
    Drop,

    /// <summary>Takes the sign-in and says nothing.</summary>
    Silence,

    /// <summary>Asks for the password itself, and again after every answer.</summary>
    AskAgain,

    /// <summary>Takes every sign-in, opens a terminal that shows nothing, and forwards like a jump host.</summary>
    Accept,

    /// <summary>Closes the connection at once, as while it starts.</summary>
    NoGreeting,

    /// <summary>Ends the key exchange with a reason, before it shows a host key.</summary>
    NoKeys,
}

/// <summary>
/// A server on this PC that speaks just enough SSH to refuse a sign-in in many ways, or to take it: ecdh-sha2-nistp256, ecdsa-sha2-nistp256,
/// aes128-gcm.
/// </summary>
internal sealed class RefusingSshServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly ECDsa _hostKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly ConcurrentQueue<TcpClient> _clients = [];
    private int _tried;

    public RefusingSshServer()
    {
        _listener.Start();
        _ = AcceptAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public string HostKey => Convert.ToBase64String(SHA256.HashData(KeyBlob())).TrimEnd('=');

    private byte[] KeyBlob() => [.. Text("ecdsa-sha2-nistp256"), .. Text("nistp256"), .. Bytes(Point(_hostKey.ExportParameters(false).Q))];

    /// <summary>Passwords and keys that arrived.</summary>
    public int Tried => Volatile.Read(ref _tried);

    public SshAnswer Answer { get; set; }

    /// <summary>For the next connections, before <see cref="Answer"/> counts again.</summary>
    public ConcurrentQueue<SshAnswer> Next { get; } = [];

    /// <summary>The network fails: every connection breaks off.</summary>
    public void Cut()
    {
        while (_clients.TryDequeue(out var client)) client.Close();
    }

    public void Dispose()
    {
        _listener.Dispose();
        Cut();
        _hostKey.Dispose();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync();
                var answer = Next.TryDequeue(out var next) ? next : Answer;
                _clients.Enqueue(client);
                _ = Task.Run(() =>
                {
                    try { using (client) if (answer != SshAnswer.NoGreeting) Serve(client.GetStream(), answer); }
                    catch (Exception ex) when (ex is IOException or ObjectDisposedException or CryptographicException or InvalidOperationException) { }
                });
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
    }

    private void Serve(NetworkStream stream, SshAnswer answer)
    {
        const string version = "SSH-2.0-refuses";
        stream.Write(Encoding.ASCII.GetBytes(version + "\r\n"));
        var line = new StringBuilder();
        for (int c; (c = stream.ReadByte()) != '\n';) line.Append((char)(c < 0 ? throw new EndOfStreamException() : c));

        byte[] mine = [20, .. new byte[16], .. Text("ecdh-sha2-nistp256"), .. Text("ecdsa-sha2-nistp256"), .. Text("aes128-gcm@openssh.com"),
            .. Text("aes128-gcm@openssh.com"), .. Text("hmac-sha2-256"), .. Text("hmac-sha2-256"), .. Text("none"), .. Text("none"), .. Text(""), .. Text(""), 0, .. new byte[4]];
        Send(stream, mine, null);
        if (answer == SshAnswer.NoKeys)
        {
            Read(stream, null);
            Send(stream, [1, 0, 0, 0, 3, .. Text("Key exchange failed"), .. Text("")], null);
            return;
        }
        byte[] theirs = Read(stream, null), init = Read(stream, null); // 30: their half of the key exchange
        byte[] point = init[5..];
        using var exchange = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        using var other = ECDiffieHellman.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = point[1..33], Y = point[33..] } });
        byte[] secret = Number(exchange.DeriveRawSecretAgreement(other.PublicKey));
        byte[] mineHalf = Point(exchange.ExportParameters(false).Q), key = KeyBlob();
        byte[] hash = SHA256.HashData([.. Text(line.ToString().TrimEnd('\r')), .. Text(version), .. Bytes(theirs), .. Bytes(mine), .. Bytes(key), .. Bytes(point), .. Bytes(mineHalf), .. secret]);
        byte[] signature = _hostKey.SignData(hash, HashAlgorithmName.SHA256);
        Send(stream, [31, .. Bytes(key), .. Bytes(mineHalf), .. Bytes([.. Text("ecdsa-sha2-nistp256"), .. Bytes([.. Number(signature[..32]), .. Number(signature[32..])])])], null);
        Send(stream, [21], null);
        Read(stream, null);

        byte[] Derive(char use, int length) => SHA256.HashData([.. secret, .. hash, (byte)use, .. hash])[..length];
        using Sealed incoming = new(Derive('C', 16), Derive('A', 12)), outgoing = new(Derive('D', 16), Derive('B', 12));
        void Say(params byte[] message) { lock (outgoing) Send(stream, message, outgoing); }
        byte[] question = [60, .. Text(""), .. Text(""), .. Text(""), 0, 0, 0, 1, .. Text("Password: "), 0];
        var behind = new Dictionary<uint, TcpClient>(); // by channel, what this forwards to
        try
        {
            while (true)
            {
                byte[] message = Read(stream, incoming);
                int at = 1;
                uint UInt() { at += 4; return BinaryPrimitives.ReadUInt32BigEndian(message.AsSpan(at - 4)); }
                byte[] Part() { int length = (int)UInt(); at += length; return message[(at - length)..at]; }
                string Word() => Encoding.UTF8.GetString(Part());
                switch (message[0])
                {
                    case 5:
                        Say([6, .. message[1..]]);
                        break;
                    case 50: // user, service, method: "none" only asks what there is
                        _ = (Word(), Word());
                        string method = Word();
                        if (answer == SshAnswer.AskAgain)
                        {
                            Say(method == "keyboard-interactive" ? question : [51, .. Text("keyboard-interactive"), 0]);
                            break;
                        }
                        bool tried = method is not "none";
                        if (tried) Interlocked.Increment(ref _tried);
                        if (tried && answer == SshAnswer.Drop) return;
                        if (tried && answer == SshAnswer.Accept) Say(52);
                        else if (tried && answer == SshAnswer.Disconnect) Say([1, 0, 0, 0, 2, .. Text("Too many authentication failures"), .. Text("")]);
                        else if (!tried || answer != SshAnswer.Silence) Say([51, .. Text("password,publickey"), 0]);
                        break;
                    case 61: // the answer to the question
                        if (UInt() > 0) Interlocked.Increment(ref _tried);
                        Say(question);
                        break;
                    case 90: // a channel: a terminal, or on to another server
                        bool forward = Word() == "direct-tcpip";
                        byte[] channel = message[at..(at + 4)];
                        uint id = UInt();
                        _ = (UInt(), UInt());
                        if (forward)
                        {
                            _ = Word(); // only ever to this PC, whatever the client asks for
                            try { behind[id] = new TcpClient("127.0.0.1", (int)UInt()); }
                            catch (SocketException)
                            {
                                Say([92, .. channel, 0, 0, 0, 2, .. Text("nobody there"), .. Text("")]);
                                break;
                            }
                        }
                        Say([91, .. channel, .. channel, 0x7F, 0xFF, 0xFF, 0xFF, 0, 0, 0x40, 0]);
                        if (forward) _ = Task.Run(() => Forward(behind[id].GetStream(), channel, Say));
                        break;
                    case 94 when behind.TryGetValue(UInt(), out var to):
                        try { to.GetStream().Write(Part()); }
                        catch (Exception ex) when (ex is IOException or InvalidOperationException) { } // Forward says so
                        break;
                    case 97 when behind.Remove(UInt(), out var ended):
                        ended.Dispose();
                        break;
                    case 98: // a request for a channel, such as "shell"
                        byte[] about = message[at..(at + 4)];
                        _ = (UInt(), Word());
                        if (message[at] != 0) Say([99, .. about]);
                        break;
                }
            }
        }
        finally { foreach (var to in behind.Values) to.Dispose(); }
    }

    private static void Forward(NetworkStream from, byte[] channel, Action<byte[]> say)
    {
        try
        {
            var buffer = new byte[8192];
            try { for (int read; (read = from.Read(buffer)) > 0;) say([94, .. channel, .. Bytes(buffer[..read])]); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
            say([97, .. channel]);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { } // the client is gone too
    }

    private sealed class Sealed(byte[] key, byte[] nonce) : IDisposable
    {
        public AesGcm Cipher { get; } = new(key, 16);

        public byte[] Next()
        {
            byte[] now = [.. nonce];
            BinaryPrimitives.WriteUInt64BigEndian(nonce.AsSpan(4), BinaryPrimitives.ReadUInt64BigEndian(nonce.AsSpan(4)) + 1);
            return now;
        }

        public void Dispose() => Cipher.Dispose();
    }

    private static byte[] Read(Stream stream, Sealed? sealedWith)
    {
        var length = new byte[4];
        stream.ReadExactly(length);
        var packet = new byte[BinaryPrimitives.ReadInt32BigEndian(length)];
        stream.ReadExactly(packet);
        if (sealedWith != null)
        {
            var tag = new byte[16];
            stream.ReadExactly(tag);
            sealedWith.Cipher.Decrypt(sealedWith.Next(), packet, tag, packet, length);
        }
        return packet[1..^packet[0]];
    }

    private static void Send(Stream stream, byte[] payload, Sealed? sealedWith)
    {
        int block = sealedWith == null ? 8 : 16, counted = payload.Length + (sealedWith == null ? 5 : 1), padding = block - counted % block;
        if (padding < 4) padding += block;
        byte[] packet = [(byte)padding, .. payload, .. new byte[padding]], length = new byte[4], tag = new byte[sealedWith == null ? 0 : 16];
        BinaryPrimitives.WriteInt32BigEndian(length, packet.Length);
        sealedWith?.Cipher.Encrypt(sealedWith.Next(), packet, packet, tag, length);
        stream.Write([.. length, .. packet, .. tag]);
    }

    private static byte[] Point(ECPoint q) => [4, .. q.X!, .. q.Y!];

    private static byte[] Text(string text) => Bytes(Encoding.UTF8.GetBytes(text));

    private static byte[] Bytes(byte[] value)
    {
        var length = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, value.Length);
        return [.. length, .. value];
    }

    private static byte[] Number(byte[] unsigned)
    {
        byte[] short_ = unsigned.SkipWhile(b => b == 0).ToArray();
        return Bytes(short_.Length > 0 && short_[0] >= 0x80 ? [0, .. short_] : short_);
    }
}
