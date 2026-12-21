using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using Org.BouncyCastle.Bcpg;
using Org.BouncyCastle.Bcpg.OpenPgp;
using RdpHero.Controls;
using RdpHero.Models;
using RdpHero.Services.Passbolt;

namespace RdpHero.Tests;

/// <summary>Size limits on data that comes from servers.</summary>
public sealed class InputLimitTests
{
    private static TerminalOutputQueue Queue(int capacity, int batch, int waitMs = 0) =>
        new(capacity, batch, TimeSpan.FromMilliseconds(waitMs));

    [Fact]
    public void OutputIsBatchedInOrder()
    {
        var queue = Queue(100, 4);
        queue.Enqueue("abc"u8.ToArray(), mayWait: false);
        queue.Enqueue("defgh"u8.ToArray(), mayWait: false);
        Assert.Equal("abcd", Encoding.UTF8.GetString(queue.NextBatch()!));
        Assert.Equal("efgh", Encoding.UTF8.GetString(queue.NextBatch()!));
        Assert.Null(queue.NextBatch());
    }

    [Fact]
    public void FullQueueDropsTheOldestAndSaysSo()
    {
        var queue = Queue(10, 100);
        for (char c = 'a'; c <= 'd'; c++) queue.Enqueue(Encoding.UTF8.GetBytes(new string(c, 4)), mayWait: false);
        Assert.Equal(8, queue.Count);
        Assert.Equal(TerminalOutputQueue.SkippedNote + "ccccdddd", Encoding.UTF8.GetString(queue.NextBatch()!));

        queue.Enqueue(Encoding.UTF8.GetBytes("0123456789ABCDEF"), mayWait: false); // larger than the queue
        Assert.Equal(TerminalOutputQueue.SkippedNote + "6789ABCDEF", Encoding.UTF8.GetString(queue.NextBatch()!));
    }

    [Fact]
    public async Task FullQueueHoldsTheReaderBackUntilThePageCatchesUp()
    {
        var queue = Queue(4, 4, waitMs: 10_000);
        queue.Enqueue("1234"u8.ToArray(), mayWait: true);
        var reader = Task.Run(() => queue.Enqueue("5678"u8.ToArray(), mayWait: true));
        await Task.Delay(100);
        Assert.False(reader.IsCompleted);
        Assert.Equal("1234", Encoding.UTF8.GetString(queue.NextBatch()!));
        await reader.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("5678", Encoding.UTF8.GetString(queue.NextBatch()!)); // nothing lost
    }

    [Fact]
    public async Task ClosingReleasesAWaitingReader()
    {
        var queue = Queue(4, 4, waitMs: 60_000);
        queue.Enqueue("1234"u8.ToArray(), mayWait: true);
        var reader = Task.Run(() => queue.Enqueue("5678"u8.ToArray(), mayWait: true));
        await Task.Delay(50);
        queue.Close();
        await reader.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(queue.NextBatch());
    }

    [Theory]
    [InlineData(80, 24, true)]
    [InlineData(0, 24, false)]
    [InlineData(80, -1, false)]
    [InlineData(1001, 24, false)]
    [InlineData(80, int.MaxValue, false)]
    public void TerminalSizesAreChecked(int cols, int rows, bool valid) =>
        Assert.Equal(valid, TerminalControl.IsValidSize(cols, rows));

    /// <summary>A body that never ends and has no Content-Length.</summary>
    private sealed class EndlessContent : HttpContent
    {
        public long Sent;

        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new Endless(this));

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new InvalidOperationException("The whole response was buffered.");

        protected override bool TryComputeLength(out long length) { length = 0; return false; }

        private sealed class Endless(EndlessContent owner) : MemoryStream
        {
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
            {
                buffer.Span.Fill((byte)' ');
                owner.Sent += buffer.Length;
                return ValueTask.FromResult(buffer.Length);
            }
        }
    }

    [Fact]
    public async Task EndlessPassboltResponseIsCutOff()
    {
        var content = new EndlessContent();
        var handler = new MockHttpHandler { Responder = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content }) };
        using var client = new PassboltClient(new PassboltSettings { ServerUrl = MockPassbolt.ExpectedDomain }, handler);
        await Assert.ThrowsAsync<PassboltApiException>(() => client.VerifyAsync());
        Assert.InRange(content.Sent, PassboltClient.MaxResponseBytes, PassboltClient.MaxResponseBytes + 1024 * 1024);
    }

    private static byte[] EncryptCompressed(Action<Stream> writePackets)
    {
        var encrypted = new PgpEncryptedDataGenerator(SymmetricKeyAlgorithmTag.Aes256, withIntegrityPacket: true);
        foreach (var key in PgpHelper.FindEncryptionKeys(TestKeys.User.PublicRing)) encrypted.AddMethod(key);
        using var output = new MemoryStream();
        using (var clear = encrypted.Open(output, new byte[4096]))
        {
            var compressor = new PgpCompressedDataGenerator(CompressionAlgorithmTag.Zip);
            using (var packed = compressor.Open(clear)) writePackets(packed);
        }
        return output.ToArray();
    }

    private static PgpHelperException DecryptFails(byte[] message) =>
        Assert.Throws<PgpHelperException>(() => PgpHelper.DecryptAndVerify(message,
            PgpHelper.ExtractPrivateKeys(TestKeys.User.SecretRing, new RdpHero.Services.SecretValue(TestKeys.UserPassphrase)), null));

    [Fact]
    public void CompressionBombIsRejected()
    {
        const int size = 200 * 1024 * 1024;
        byte[] message = EncryptCompressed(s =>
        {
            s.Write([0xFC, 0xFF, size >> 24, (size >> 16) & 0xFF, (size >> 8) & 0xFF, size & 0xFF]); // private-use packet
            var zeros = new byte[1024 * 1024];
            for (int i = 0; i < size / zeros.Length; i++) s.Write(zeros);
        });
        Assert.True(message.Length < 1024 * 1024); // small on the wire
        long before = GC.GetAllocatedBytesForCurrentThread();
        DecryptFails(message);
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 150L * 1024 * 1024);
    }

    [Fact]
    public void TooManyRecipientsAreRejected()
    {
        var encrypted = new PgpEncryptedDataGenerator(SymmetricKeyAlgorithmTag.Aes256, withIntegrityPacket: true);
        var key = PgpHelper.FindEncryptionKeys(TestKeys.User.PublicRing)[0];
        for (int i = 0; i < 65; i++) encrypted.AddMethod(key);
        using var output = new MemoryStream();
        using (var clear = encrypted.Open(output, new byte[4096])) clear.WriteByte(0);
        Assert.Contains("too many packets", DecryptFails(output.ToArray()).Message);
    }

    [Fact]
    public void EndlessPacketsAreRejected()
    {
        byte[] marker = [0xCA, 3, (byte)'P', (byte)'G', (byte)'P'];
        var error = DecryptFails(EncryptCompressed(s => { for (int i = 0; i < 100_000; i++) s.Write(marker); }));
        Assert.Contains("too many packets", error.Message);
    }
}
