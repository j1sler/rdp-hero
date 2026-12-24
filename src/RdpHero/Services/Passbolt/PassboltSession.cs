using System.Text;
using System.Text.Json;
using Org.BouncyCastle.Bcpg.OpenPgp;
using RdpHero.Models;
using RdpHero.Services;

namespace RdpHero.Services.Passbolt;

/// <summary>
/// Holds the unlocked Passbolt state for one app session: the extracted private keys, the
/// organisation's metadata keys and JWT tokens, all in memory only. Release the passphrase immediately after key extraction.
/// </summary>
public sealed class PassboltSession : IDisposable
{
    private const string ChallengeVersion = "1.0.0";
    private const int ChallengeValiditySeconds = 120;

    private readonly AppConfig _config;
    private readonly LogService _log;
    private readonly DpapiKeyStore _keyStore;
    private readonly IDialogService _dialogs;
    private readonly PassboltClient _client;
    private readonly bool _ownsClient;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private CancellationTokenSource _lifetime = new();
    private bool _disposed;
    private IList<PgpPrivateKey>? _privateKeys;
    // By key id; an empty list is a key this user has no usable copy of. Null until an entry needs one.
    private Dictionary<string, IList<PgpPrivateKey>>? _metadataKeys;
    private string? _accessToken;
    private string? _refreshToken;

    public PassboltSession(
        AppConfig config,
        LogService log,
        DpapiKeyStore keyStore,
        IDialogService dialogs,
        PassboltClient? client = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _keyStore = keyStore ?? throw new ArgumentNullException(nameof(keyStore));
        _dialogs = dialogs ?? throw new ArgumentNullException(nameof(dialogs));
        _ownsClient = client == null;
        _client = client ?? new PassboltClient(config.Passbolt);
    }

    /// <summary>True when the session is unlocked and holds a valid access token.</summary>
    public bool IsUnlocked => _accessToken != null && _privateKeys != null && _privateKeys.Count > 0;

    public event Action? StateChanged;

    /// <summary>Cancelled by the next <see cref="Lock"/>, also while nothing is unlocked yet.</summary>
    internal CancellationToken UntilLocked => _lifetime.Token;

    internal bool HasActiveSession => IsUnlocked || _gate.CurrentCount == 0;

    private int _operations;
    private long _lastUsed;

    /// <summary>True while a request or an unlock runs or waits for its turn, an open passphrase prompt included.</summary>
    internal bool IsBusy => Volatile.Read(ref _operations) > 0;

    /// <summary>Time since the last request or unlock ended. Goes on while the PC sleeps.</summary>
    internal TimeSpan Unused => TimeSpan.FromMilliseconds(Clock() - Volatile.Read(ref _lastUsed));

    /// <summary>Milliseconds, replaceable for tests.</summary>
    internal Func<long> Clock { get; set; } = () => Environment.TickCount64;

    /// <summary>
    /// Runs the full unlock flow: validate configuration, load the DPAPI key
    /// file, prompt for the passphrase, verify/pin the server key fingerprint,
    /// send the signed+encrypted challenge and decrypt the server's response.
    /// Throws <see cref="PassboltException"/> subclasses on any failure; the
    /// session stays locked unless the whole flow succeeds.
    /// </summary>
    public async Task UnlockAsync(CancellationToken ct = default)
    {
        using var operation = BeginOperation(ct);
        await _gate.WaitAsync(operation.Token);
        try { await UnlockCoreAsync(operation.Token); }
        finally { _gate.Release(); }
    }

    private Operation BeginOperation(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return new Operation(this, CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token));
    }

    private sealed class Operation : IDisposable
    {
        private readonly PassboltSession _session;
        private readonly CancellationTokenSource _cancel;

        public Operation(PassboltSession session, CancellationTokenSource cancel)
        {
            (_session, _cancel) = (session, cancel);
            Interlocked.Increment(ref session._operations);
        }

        public CancellationToken Token => _cancel.Token;

        public void Dispose()
        {
            _cancel.Dispose();
            Volatile.Write(ref _session._lastUsed, _session.Clock());
            Interlocked.Decrement(ref _session._operations);
        }
    }

    private async Task UnlockCoreAsync(CancellationToken ct)
    {
        if (IsUnlocked)
        {
            return;
        }

        PassboltSettings settings = _config.Passbolt;
        if (string.IsNullOrWhiteSpace(settings.ServerUrl))
        {
            throw new PassboltConfigurationException("No Passbolt server URL is configured.");
        }

        if (string.IsNullOrWhiteSpace(settings.UserId))
        {
            throw new PassboltConfigurationException("No Passbolt user id is configured.");
        }

        if (!_keyStore.Exists)
        {
            throw new PassboltConfigurationException(
                "No Passbolt private key has been imported yet. Run the Passbolt setup first.");
        }

        // 1. Load the protected key file and parse the user key ring.
        SecretValue keyMaterial = _keyStore.Load();
        PgpSecretKeyRing userRing;
        try
        {
            userRing = PgpHelper.ParseSecretKeyRing(keyMaterial.Utf8Bytes);
        }
        finally
        {
            keyMaterial.Dispose();
        }

        IList<PgpPrivateKey> privateKeys;
        using (var passphrase = _dialogs.PromptPassphrase("Passbolt private key",
                   "Enter the passphrase for your imported Passbolt private key."))
        {
            if (passphrase == null) throw new PassboltException("Passphrase entry was cancelled.");
            ct.ThrowIfCancellationRequested();
            privateKeys = PgpHelper.ExtractPrivateKeys(userRing, passphrase);
        }

        // 4. Verify (and on first run pin) the server key fingerprint.
        PassboltServerKeyInfo serverKey = await _client.VerifyAsync(ct);
        PgpPublicKeyRing serverRing = PgpHelper.ParsePublicKeyRing(serverKey.ArmoredPublicKey);

        ct.ThrowIfCancellationRequested();
        string fingerprint = PgpHelper.FingerprintHex(serverRing.GetPublicKey());
        if (!PgpHelper.FingerprintsMatch(serverKey.Fingerprint, fingerprint))
            throw new PassboltSecurityException("The advertised fingerprint does not match the Passbolt public key.");
        PgpHelper.CheckServerSubkeys(serverRing);
        VerifyServerFingerprint(fingerprint);
        ct.ThrowIfCancellationRequested();

        // 5. Build the challenge: sign with the user's master key, encrypt to the server key.
        PgpPublicKey signerPublicKey = userRing.GetPublicKey();
        var signingKey = privateKeys.FirstOrDefault(k => k.KeyId == signerPublicKey.KeyId)
            ?? throw new PassboltException("Unable to unlock the signing key.");
        IList<PgpPublicKey> recipients = PgpHelper.FindEncryptionKeys(serverRing);
        string verifyToken = Guid.NewGuid().ToString("D");
        string domain = NormalizeDomain(settings.ServerUrl);
        string challengeJson = JsonSerializer.Serialize(new
        {
            version = ChallengeVersion,
            domain,
            verify_token = verifyToken,
            verify_token_expiry = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + ChallengeValiditySeconds,
        });
        byte[] challengeBytes = PgpHelper.SignAndEncrypt(
            challengeJson,
            signingKey,
            signerPublicKey,
            recipients,
            useOnePass: true,
            compress: true);
        string challenge = PgpHelper.ToArmor(challengeBytes, "PGP MESSAGE");
        string response = await _client.LoginAsync(settings.UserId!, challenge, ct);
        ct.ThrowIfCancellationRequested();
        var result = PgpHelper.DecryptAndVerify(Encoding.UTF8.GetBytes(response), privateKeys, serverRing);
        try
        {
            if (!result.SignatureVerified)
                throw new PassboltSecurityException("Missing Passbolt server signature.");
            var tokens = ParseLoginPayload(result.Data, verifyToken, settings);
            ct.ThrowIfCancellationRequested();
            settings.PinnedServerKeyFingerprint = fingerprint;
            _privateKeys = privateKeys;
            _accessToken = tokens.AccessToken;
            _refreshToken = tokens.RefreshToken;
        }
        finally { Array.Clear(result.Data); }

        StateChanged?.Invoke();
        _log.Info("Passbolt session unlocked.");
    }

    /// <summary>
    /// Fetches a credential from Passbolt and decrypts it. The caller owns the
    /// returned <see cref="SecretValue"/> and must dispose it when done.
    /// On a 401 the access token is refreshed once and the request retried.
    /// </summary>
    public async Task<ManualCredential> GetCredentialAsync(string resourceId, CancellationToken ct = default, string? usernameOverride = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(resourceId);
        using var operation = BeginOperation(ct);
        ct = operation.Token;
        await _gate.WaitAsync(ct);
        try
        {
            RequireUnlocked();
            try { return await FetchCredentialAsync(resourceId, ct, usernameOverride); }
            catch (PassboltApiException ex) when (ex.StatusCode == 401)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await RefreshTokensAsync(ct);
                    return await FetchCredentialAsync(resourceId, ct, usernameOverride);
                }
                catch
                {
                    if (!ct.IsCancellationRequested) Lock();
                    throw;
                }
            }
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Finds entries whose URL or name matches <paramref name="host"/> or
    /// <paramref name="connectionName"/>, best first. Entries whose metadata cannot be decrypted are counted.
    /// </summary>
    public async Task<PassboltSearchResult> SearchAsync(string host, string? connectionName, string? protocol = null,
        int? port = null, CancellationToken ct = default)
    {
        var listing = await ListEntriesAsync(ct);
        var matches = new List<PassboltMatch>();
        foreach (var entry in listing.Entries)
        {
            var (score, reason) = ResourceMatcher.Score(host, connectionName, entry.Name, entry.Uris, protocol, port);
            if (score > 0)
                matches.Add(new PassboltMatch(entry.Id, entry.Name ?? entry.Id, entry.Username, entry.Uris.FirstOrDefault(), score, reason));
        }
        return new PassboltSearchResult(
            matches.OrderByDescending(m => m.Score).ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList(),
            listing.UnreadableCount);
    }

    /// <summary>
    /// Every entry the user can see, with name, username and URLs readable (v4 plain, or v5 encrypted for the user
    /// or with the organisation's shared key). No secrets are fetched. Unreadable entries are counted, not returned.
    /// </summary>
    public async Task<PassboltEntryListing> ListEntriesAsync(CancellationToken ct = default)
    {
        using var operation = BeginOperation(ct);
        ct = operation.Token;
        await _gate.WaitAsync(ct);
        try
        {
            RequireUnlocked();
            var entries = await RetryOnExpiredTokenAsync(() => _client.ListResourcesAsync(_accessToken!, ct), ct);
            var metadataKeys = await MetadataKeysForAsync(entries, ct);
            ct.ThrowIfCancellationRequested();

            // Decrypting a whole vault is CPU work: keep it off the UI thread. The key lists are
            // captured now; Lock() swaps the fields and cancels ct, so a locked listing stops.
            var keys = _privateKeys!;
            var result = await Task.Run(() =>
            {
                var readable = new List<PassboltEntryInfo>();
                int unreadable = 0;
                foreach (var entry in entries)
                {
                    ct.ThrowIfCancellationRequested();
                    string? name = entry.Name, username = entry.Username;
                    IReadOnlyList<string> uris = entry.Uris;
                    if (entry.Metadata != null)
                    {
                        if (KeysFor(entry, keys, metadataKeys) is not { Count: > 0 } usable) { unreadable++; continue; }
                        try { (name, username, uris) = DecryptMetadata(entry.Metadata, usable); }
                        catch (Exception ex) when (ex is PassboltException or JsonException or PgpException)
                        {
                            unreadable++;
                            continue;
                        }
                    }
                    readable.Add(new PassboltEntryInfo(entry.Id, name, username, uris));
                }
                if (unreadable > 0) _log.Warn($"Passbolt: {unreadable} entries have unreadable metadata and were skipped.");
                return new PassboltEntryListing(readable, unreadable);
            }, ct);
            ct.ThrowIfCancellationRequested(); // locked meanwhile: drop the results
            return result;
        }
        finally { _gate.Release(); }
    }

    private async Task<T> RetryOnExpiredTokenAsync<T>(Func<Task<T>> request, CancellationToken ct)
    {
        try { return await request(); }
        catch (PassboltApiException ex) when (ex.StatusCode == 401)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await RefreshTokensAsync(ct);
                return await request();
            }
            catch
            {
                if (!ct.IsCancellationRequested) Lock();
                throw;
            }
        }
    }

    // ------------------------------------------------- shared metadata (Passbolt v5)

    private const string SharedKey = "shared_key";

    private static IList<PgpPrivateKey>? KeysFor(PassboltResourceEntry entry, IList<PgpPrivateKey> own,
        IReadOnlyDictionary<string, IList<PgpPrivateKey>> metadataKeys) =>
        entry.MetadataKeyType != SharedKey ? own : metadataKeys.GetValueOrDefault(entry.MetadataKeyId ?? "");

    /// <summary>
    /// The organisation's metadata keys, fetched when <paramref name="entries"/> need one that is not known yet. They
    /// stay in memory until the session locks. Entries stay unreadable when the server does not hand them out.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, IList<PgpPrivateKey>>> MetadataKeysForAsync(
        IEnumerable<PassboltResourceEntry> entries, CancellationToken ct)
    {
        var known = _metadataKeys;
        var wanted = entries.Where(e => e.Metadata != null && e.MetadataKeyType == SharedKey).Select(e => e.MetadataKeyId ?? "").ToHashSet();
        if (wanted.All(id => known?.ContainsKey(id) == true)) return known ?? [];

        IReadOnlyList<PassboltMetadataKey> listed;
        try { listed = await RetryOnExpiredTokenAsync(() => _client.ListMetadataKeysAsync(_config.Passbolt.UserId!, _accessToken!, ct), ct); }
        catch (PassboltException ex) when (IsUnlocked && !ct.IsCancellationRequested)
        {
            _log.Error("Passbolt: the shared metadata keys could not be fetched", ex);
            return known ?? [];
        }
        ct.ThrowIfCancellationRequested();
        var own = _privateKeys!;
        string domain = NormalizeDomain(_config.Passbolt.ServerUrl!);
        var opened = await Task.Run(() =>
        {
            var result = new Dictionary<string, IList<PgpPrivateKey>>(StringComparer.OrdinalIgnoreCase);
            foreach (var key in listed) result[key.Id] = OpenMetadataKey(key, own, domain);
            foreach (string id in wanted) result.TryAdd(id, []); // unknown to the server: do not ask for it every time
            return result;
        }, ct);
        ct.ThrowIfCancellationRequested(); // locked meanwhile: keep nothing
        return _metadataKeys = opened;
    }

    /// <summary>
    /// Decrypts this user's copy of a metadata key. It has to be for this server and be the key that is listed. Who
    /// signed the copy is not checked: like the rest of the metadata, it is as trustworthy as the Passbolt server.
    /// </summary>
    private IList<PgpPrivateKey> OpenMetadataKey(PassboltMetadataKey key, IList<PgpPrivateKey> own, string domain)
    {
        foreach (string copy in key.PrivateKeys)
        {
            byte[]? bytes = null;
            try
            {
                bytes = PgpHelper.DecryptAndVerify(Encoding.UTF8.GetBytes(copy), own, null).Data;
                using var document = JsonDocument.Parse(bytes);
                var root = document.RootElement;
                if (ReadString(root, "object_type") != "PASSBOLT_METADATA_PRIVATE_KEY" ||
                    ReadString(root, "armored_key") is not { Length: > 0 } armored ||
                    !string.Equals(NormalizeDomain(ReadString(root, "domain") ?? ""), domain, StringComparison.OrdinalIgnoreCase))
                    continue;
                var ring = PgpHelper.ParseSecretKeyRing(armored);
                string actual = PgpHelper.FingerprintHex(ring.GetPublicKey());
                if (!PgpHelper.FingerprintsMatch(actual, key.Fingerprint) ||
                    !PgpHelper.FingerprintsMatch(actual, ReadString(root, "fingerprint") ?? "")) continue;
                using var passphrase = new SecretValue(ReadString(root, "passphrase") ?? "");
                return PgpHelper.ExtractPrivateKeys(ring, passphrase);
            }
            catch (Exception ex) when (ex is PassboltException or JsonException or PgpException)
            {
                _log.Error("Passbolt: a shared metadata key could not be opened", ex);
            }
            finally { if (bytes != null) Array.Clear(bytes); }
        }
        return [];
    }

    private static (string? Name, string? Username, IReadOnlyList<string> Uris) DecryptMetadata(string armored,
        IList<PgpPrivateKey> keys)
    {
        byte[] bytes = PgpHelper.DecryptAndVerify(Encoding.UTF8.GetBytes(armored), keys, null).Data;
        try
        {
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            var uris = new List<string>();
            if (root.TryGetProperty("uris", out var list) && list.ValueKind == JsonValueKind.Array)
                uris.AddRange(list.EnumerateArray().Where(u => u.ValueKind == JsonValueKind.String).Select(u => u.GetString()!));
            if (ReadString(root, "uri") is { Length: > 0 } single) uris.Add(single);
            return (ReadString(root, "name"), ReadString(root, "username"), uris);
        }
        finally { Array.Clear(bytes); }
    }

    private async Task RefreshTokensAsync(CancellationToken ct)
    {
        PassboltTokens tokens = await _client.RefreshAsync(_config.Passbolt.UserId!, _refreshToken!, ct);
        ct.ThrowIfCancellationRequested();
        _accessToken = tokens.AccessToken;
        if (tokens.NewRefreshToken != null)
        {
            _refreshToken = tokens.NewRefreshToken;
        }
        else
        {
            _log.Warn("The Passbolt server did not issue a new refresh token; reusing the previous one.");
        }
    }

    // UI thread owns state transitions. Cancel queued and in-flight work on lock.
    public void Lock()
    {
        if (_disposed) return;
        var previous = _lifetime;
        _lifetime = new CancellationTokenSource();
        _accessToken = null;
        _refreshToken = null;
        _privateKeys = null;
        _metadataKeys = null;
        previous.Cancel();
        previous.Dispose();
        StateChanged?.Invoke();
        _log.Info("Passbolt session locked.");
    }

    private async Task<ManualCredential> FetchCredentialAsync(string resourceId, CancellationToken ct, string? usernameOverride)
    {
        string encrypted = await _client.GetSecretAsync(resourceId, _accessToken!, ct);
        ct.ThrowIfCancellationRequested();
        var fields = DecryptFields(encrypted);
        string? username = usernameOverride ?? FirstMatch(fields, "username", "user", "login");
        string? password = FirstMatch(fields, "password", "pass", "secret", "passwd");
        if (string.IsNullOrEmpty(password))
            throw new PassboltException("The selected resource has no password.");
        if (string.IsNullOrWhiteSpace(username))
        {
            var entry = await _client.GetMetadataAsync(resourceId, _accessToken!, ct);
            ct.ThrowIfCancellationRequested();
            username = entry.Username;
            if (entry.Metadata != null)
            {
                var metadataKeys = await MetadataKeysForAsync([entry], ct);
                ct.ThrowIfCancellationRequested();
                if (KeysFor(entry, _privateKeys!, metadataKeys) is not { Count: > 0 } usable)
                    throw new PassboltException("This entry is encrypted with a shared key that your Passbolt account cannot open.");
                username = DecryptMetadata(entry.Metadata, usable).Username;
            }
        }
        if (string.IsNullOrWhiteSpace(username))
            throw new PassboltException("Set a username on the Passbolt resource.");
        return new ManualCredential(username, new SecretValue(password));
    }

    private Dictionary<string, string> DecryptFields(string armored)
    {
        byte[] bytes = PgpHelper.DecryptAndVerify(Encoding.UTF8.GetBytes(armored), _privateKeys!, null).Data;
        try
        {
            using var document = JsonDocument.Parse(bytes);
            var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            CollectFields(document.RootElement, fields);
            return fields;
        }
        catch (JsonException)
        {
            throw new PassboltException("Select a Passbolt resource with a JSON password secret.");
        }
        finally { Array.Clear(bytes); }
    }

    private void VerifyServerFingerprint(string fingerprint)
    {
        string? pinned = _config.Passbolt.PinnedServerKeyFingerprint;
        if (string.IsNullOrWhiteSpace(pinned))
        {
            if (!_dialogs.Confirm("Trust Passbolt server?",
                $"{_config.Passbolt.ServerUrl}\n\n{fingerprint.ToUpperInvariant()}\n\n" +
                "Compare this fingerprint with the server administrator's copy. Trust and save this key?"))
                throw new PassboltSecurityException("The server key was declined.");
            return;
        }

        if (!PgpHelper.FingerprintsMatch(pinned, fingerprint))
        {
            throw new PassboltSecurityException(
                "The Passbolt server key fingerprint does not match the pinned value. " +
                "This could indicate a man-in-the-middle attack or a server key rotation.");
        }
    }

    private (string AccessToken, string RefreshToken) ParseLoginPayload(
        byte[] payload,
        string expectedVerifyToken,
        PassboltSettings settings)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(payload);
        }
        catch (JsonException ex)
        {
            throw new PassboltSecurityException("The Passbolt login response payload is not valid JSON.", ex);
        }

        using (document)
        {
            JsonElement root = document.RootElement;

            if (ReadString(root, "version") != ChallengeVersion)
                throw new PassboltSecurityException("Unexpected Passbolt challenge version.");

            string? verifyToken = ReadString(root, "verify_token");
            if (!string.Equals(verifyToken, expectedVerifyToken, StringComparison.Ordinal))
            {
                throw new PassboltSecurityException(
                    "The verify token in the Passbolt login response does not match the one we sent.");
            }

            string? domain = ReadString(root, "domain");
            if (domain == null ||
                !string.Equals(NormalizeDomain(domain), NormalizeDomain(settings.ServerUrl!), StringComparison.OrdinalIgnoreCase))
            {
                throw new PassboltSecurityException(
                    $"The domain in the Passbolt login response ('{domain}') does not match the configured server.");
            }

            string? accessToken = ReadString(root, "access_token");
            string? refreshToken = ReadString(root, "refresh_token");
            if (string.IsNullOrWhiteSpace(accessToken) || string.IsNullOrWhiteSpace(refreshToken))
            {
                throw new PassboltException("The Passbolt login response is missing an access or refresh token.");
            }

            return (accessToken!, refreshToken!);
        }
    }

    /// <summary>
    /// Lenient field collection: plain string properties are taken as-is;
    /// objects with a "name"/"value" pair (Passbolt's field layout) are
    /// recorded under the name. Nested objects and arrays are walked.
    /// </summary>
    private static void CollectFields(JsonElement element, Dictionary<string, string> fields)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                if (element.TryGetProperty("name", out JsonElement nameElement) &&
                    nameElement.ValueKind == JsonValueKind.String &&
                    element.TryGetProperty("value", out JsonElement valueElement) &&
                    valueElement.ValueKind == JsonValueKind.String)
                {
                    fields.TryAdd(nameElement.GetString()!, valueElement.GetString()!);
                }

                foreach (JsonProperty property in element.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.Object ||
                        property.Value.ValueKind == JsonValueKind.Array)
                    {
                        CollectFields(property.Value, fields);
                    }
                    else if (property.Value.ValueKind == JsonValueKind.String)
                    {
                        fields.TryAdd(property.Name, property.Value.GetString()!);
                    }
                }

                break;

            case JsonValueKind.Array:
                foreach (JsonElement item in element.EnumerateArray())
                {
                    CollectFields(item, fields);
                }

                break;
        }
    }

    private static string? FirstMatch(Dictionary<string, string> fields, params string[] names)
    {
        foreach (string name in names)
        {
            if (fields.TryGetValue(name, out string? value) && !string.IsNullOrEmpty(value))
            {
                return value;
            }
        }

        return null;
    }

    private static string? ReadString(JsonElement element, string name)
    {
        if (element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(name, out JsonElement value) &&
            value.ValueKind == JsonValueKind.String)
        {
            return value.GetString();
        }

        return null;
    }

    private static string NormalizeDomain(string url) => url.TrimEnd('/');

    private void RequireUnlocked()
    {
        if (!IsUnlocked)
        {
            throw new PassboltException("The Passbolt session is locked. Unlock it first.");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        Lock();
        _disposed = true;
        _lifetime.Dispose();
        if (_ownsClient)
        {
            _client.Dispose();
        }

        GC.SuppressFinalize(this);
    }
}