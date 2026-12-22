using System.IO;
using System.Text.Json;

namespace RdpHero.Services.Ssh;

/// <summary>
/// Known-hosts store: maps "host:port" to the SHA-256 fingerprint of the
/// server host key, so a changed key (MITM signal) can be hard-blocked.
/// Stored as JSON in %APPDATA%\RdpHero\known_hosts.json (non-secret).
/// </summary>
public sealed class HostKeyStore
{
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(5);
    private readonly string _path;
    private readonly object _sync = new();
    private Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private bool _onDisk;

    public HostKeyStore(string? path = null)
    {
        _path = path ?? DefaultPath;
        // An unreadable store is reported by Verify/Add, which reload it and refuse to continue.
        _onDisk = File.Exists(_path);
        if (!_onDisk) return;
        try
        {
            using var file = LockFile(); // an unlocked read could make another instance's save fail
            Reload();
        }
        catch (Exception ex) when (IsUnreadable(ex)) { }
    }

    public static string DefaultPath => Path.Combine(ConfigService.AppDataDir, "known_hosts.json");

    public bool TryGetKnown(string host, int port, out string fingerprint)
    {
        lock (_sync)
        {
            if (_entries.TryGetValue(Key(host, port), out var entry))
            {
                fingerprint = entry.Fingerprint;
                return true;
            }
        }

        fingerprint = string.Empty;
        return false;
    }

    public void Add(string host, int port, string fingerprint, string keyName)
    {
        if (!TryAdd(host, port, fingerprint, keyName))
            throw new InvalidOperationException("The saved SSH host key has changed.");
    }

    /// <summary>
    /// Verifies the presented host key.
    /// Known + matching  → true, no prompt.
    /// Known + different → false, hard block, no prompt (MITM signal).
    /// Unknown           → asks <paramref name="promptUnknown"/> (host label,
    ///                     SHA-256 fingerprint); true stores the key and trusts it.
    /// Keys saved by another running RDP Hero are honoured, before and after the prompt.
    /// Cancelling <paramref name="ct"/> (RDP Hero locked) saves nothing, even after a Yes.
    /// </summary>
    public bool Verify(string host, int port, string sha256Fingerprint, string keyName, Func<string, string, bool> promptUnknown,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sha256Fingerprint);
        lock (_sync)
        {
            using var file = LockFile();
            Reload();
        }

        if (TryGetKnown(host, port, out var known))
        {
            return string.Equals(known, sha256Fingerprint, StringComparison.Ordinal);
        }

        // No lock is held while the user decides; TryAdd checks again.
        return promptUnknown($"{host}:{port}", sha256Fingerprint) && TryAdd(host, port, sha256Fingerprint, keyName, ct);
    }

    /// <summary>Saves the key unless a different one is already on record. Returns false on a conflict.</summary>
    private bool TryAdd(string host, int port, string fingerprint, string keyName, CancellationToken ct = default)
    {
        lock (_sync)
        {
            using var file = LockFile();
            Reload();
            string key = Key(host, port);
            if (_entries.TryGetValue(key, out var saved))
                return string.Equals(saved.Fingerprint, fingerprint, StringComparison.Ordinal);
            _entries[key] = new Entry
            {
                Fingerprint = fingerprint,
                KeyName = keyName,
                AddedUtc = DateTime.UtcNow,
            };
            try
            {
                Save(ct);
                _onDisk = true;
            }
            catch
            {
                _entries.Remove(key);
                throw;
            }
            return true;
        }
    }

    /// <summary>Everything on record now, by "host:port". Throws <see cref="IOException"/> when unreadable.</summary>
    public IReadOnlyList<KeyValuePair<string, Entry>> List()
    {
        lock (_sync)
        {
            using var file = LockFile();
            Reload();
            return _entries.OrderBy(e => e.Key, StringComparer.OrdinalIgnoreCase).ToList();
        }
    }

    /// <summary>
    /// Forgets the key of <paramref name="server"/> ("host:port") if it still is the one the user saw.
    /// The next connection asks to trust the server again.
    /// </summary>
    public bool Remove(string server, string fingerprint)
    {
        lock (_sync)
        {
            using var file = LockFile();
            Reload();
            if (!_entries.TryGetValue(server, out var saved) || saved.Fingerprint != fingerprint) return false;
            _entries.Remove(server);
            try { Save(CancellationToken.None); }
            catch
            {
                _entries[server] = saved;
                throw;
            }
            return true;
        }
    }

    private static string Key(string host, int port) => $"{host.ToLowerInvariant()}:{port}";

    private static bool IsUnreadable(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException;

    /// <summary>
    /// Takes the saved keys from disk. An unreadable file blocks every connection, and so does one that
    /// disappears while RDP Hero runs: this instance may not have seen every key that was in it.
    /// </summary>
    private void Reload()
    {
        Dictionary<string, Entry>? saved;
        try { saved = Load(_path); }
        catch (Exception ex) when (IsUnreadable(ex))
        {
            throw new IOException("Cannot verify SSH host keys. Repair known_hosts.json.", ex);
        }
        if (saved == null)
        {
            if (_onDisk) throw new IOException("known_hosts.json disappeared. Restore it, or restart RDP Hero to start a new one.");
            return;
        }
        _entries = saved;
        _onDisk = true;
    }

    /// <summary>One reader or writer at a time across all RDP Hero processes of this user.</summary>
    private FileStream LockFile()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try { return new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (waited.Elapsed < LockTimeout) { Thread.Sleep(25); }
        }
    }

    /// <summary>Null when there is no file yet.</summary>
    private static Dictionary<string, Entry>? Load(string path)
    {
        try
        {
            var entries = JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(path));
            if (entries == null || entries.Values.Any(e => string.IsNullOrWhiteSpace(e?.Fingerprint)))
                throw new JsonException("Invalid host key store.");
            return new Dictionary<string, Entry>(entries, StringComparer.OrdinalIgnoreCase);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private void Save(CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var json = JsonSerializer.Serialize(_entries, new JsonSerializerOptions { WriteIndented = true });
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, json);
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            ct.ThrowIfCancellationRequested(); // the lock file or a scanner can hold this up for a while
            try
            {
                File.Move(tmp, _path, overwrite: true);
                return;
            }
            // Not another RDP Hero (the lock file keeps those out), but e.g. a virus scanner reading it.
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && waited.Elapsed < TimeSpan.FromSeconds(1))
            {
                Thread.Sleep(25);
            }
        }
    }

    public sealed class Entry
    {
        public string Fingerprint { get; set; } = string.Empty;
        public string KeyName { get; set; } = string.Empty;
        public DateTime AddedUtc { get; set; }
    }
}