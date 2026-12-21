using System.Text;

namespace RdpHero.Controls;

/// <summary>
/// Bounded buffer between a session's reader thread and the terminal page. When it is full, a reader
/// thread is held back for a moment (which slows the server down through SSH flow control); if the page
/// still does not catch up, the oldest output is dropped and a note takes its place. The wait is
/// short and never happens on the UI thread, so a stuck page cannot freeze a session or RDP Hero.
/// </summary>
internal sealed class TerminalOutputQueue(int capacity, int batchSize, TimeSpan maxWait)
{
    // CAN first: it ends an escape sequence that lost its tail.
    internal const string SkippedNote = "\x18\r\n[RDP Hero skipped output that arrived too fast]\r\n";

    private readonly object _sync = new();
    private readonly LinkedList<ArraySegment<byte>> _chunks = new();
    private int _count;
    private bool _skipped;
    private bool _closed;

    internal int Count { get { lock (_sync) return _count; } }

    internal void Enqueue(byte[] data, bool mayWait)
    {
        if (data.Length == 0) return;
        lock (_sync)
        {
            if (mayWait)
            {
                var waited = System.Diagnostics.Stopwatch.StartNew();
                while (!_closed && _count > 0 && (long)_count + data.Length > capacity)
                {
                    var left = maxWait - waited.Elapsed;
                    if (left <= TimeSpan.Zero || !Monitor.Wait(_sync, left)) break;
                }
            }
            if (_closed) return;

            var chunk = new ArraySegment<byte>(data);
            if (chunk.Count > capacity)
            {
                chunk = chunk[^capacity..];
                _skipped = true;
            }
            while (_count + chunk.Count > capacity)
            {
                _count -= _chunks.First!.Value.Count;
                _chunks.RemoveFirst();
                _skipped = true;
            }
            _chunks.AddLast(chunk);
            _count += chunk.Count;
        }
    }

    /// <summary>The next bytes to show, or null when nothing is waiting.</summary>
    internal byte[]? NextBatch()
    {
        lock (_sync)
        {
            if (_count == 0) return null;
            var batch = new List<byte>(Math.Min(_count, batchSize) + SkippedNote.Length);
            if (_skipped) batch.AddRange(Encoding.UTF8.GetBytes(SkippedNote));
            _skipped = false;
            int room = batchSize;
            while (room > 0 && _chunks.First is { } first)
            {
                var chunk = first.Value;
                int take = Math.Min(room, chunk.Count);
                batch.AddRange(chunk[..take]);
                if (take == chunk.Count) _chunks.RemoveFirst();
                else first.Value = chunk[take..];
                room -= take;
                _count -= take;
            }
            Monitor.PulseAll(_sync);
            return batch.ToArray();
        }
    }

    /// <summary>Drops everything and releases a waiting reader.</summary>
    internal void Close()
    {
        lock (_sync)
        {
            _closed = true;
            _chunks.Clear();
            _count = 0;
            Monitor.PulseAll(_sync);
        }
    }
}
