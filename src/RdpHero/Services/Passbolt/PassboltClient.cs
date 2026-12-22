using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using RdpHero.Models;

namespace RdpHero.Services.Passbolt;

/// <summary>Server identity as reported by <c>GET /auth/verify.json</c>.</summary>
/// <param name="Fingerprint">Server key fingerprint (hex; SHA-1 or SHA-256, as reported).</param>
/// <param name="ArmoredPublicKey">Armored OpenPGP public key of the Passbolt server.</param>
public sealed record PassboltServerKeyInfo(string Fingerprint, string ArmoredPublicKey);

/// <summary>Result of a token refresh.</summary>
/// <param name="AccessToken">The new access token.</param>
/// <param name="NewRefreshToken">New refresh token issued via Set-Cookie, or null when the server did not send one.</param>
public sealed record PassboltTokens(string AccessToken, string? NewRefreshToken);

/// <summary>One row of <c>GET /resources.json</c>; <paramref name="Metadata"/> is still encrypted.</summary>
public sealed record PassboltResourceEntry(
    string Id, string? Name, string? Username, IReadOnlyList<string> Uris, string? Metadata, string? MetadataKeyType,
    string? MetadataKeyId = null);

/// <summary>
/// One of the organisation's shared metadata keys. <paramref name="PrivateKeys"/> are this user's encrypted copies of
/// its private half.
/// </summary>
public sealed record PassboltMetadataKey(string Id, string Fingerprint, IReadOnlyList<string> PrivateKeys);

/// <summary>
/// Thin HTTP client for the Passbolt JWT API. Knows the wire protocol only —
/// no crypto, no state. All errors surface as <see cref="PassboltApiException"/>
/// (non-2xx / network) or <see cref="PassboltConfigurationException"/> (missing server URL).
/// </summary>
public sealed class PassboltClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Largest answer accepted for one key, token or secret.</summary>
    internal const int MaxResponseBytes = 4 * 1024 * 1024;

    /// <summary>Largest resource list: tens of thousands of entries with encrypted metadata.</summary>
    internal const int MaxListBytes = 64 * 1024 * 1024;

    /// <summary>An organisation has one shared key, and more only while it replaces it.</summary>
    private const int MaxMetadataKeys = 50;

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    private readonly PassboltSettings _settings;
    private readonly HttpClient _http;

    public PassboltClient(PassboltSettings settings, HttpMessageHandler? handler = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
        _http = handler == null
            ? new HttpClient(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false })
            : new HttpClient(handler);
        _http.Timeout = RequestTimeout;
    }

    /// <summary>Fetches the server key fingerprint and armored public key. No authentication required.</summary>
    public async Task<PassboltServerKeyInfo> VerifyAsync(CancellationToken ct = default)
    {
        (JsonElement body, _) = await SendAsync(HttpMethod.Get, "/auth/verify.json", body: null, bearerToken: null, ct);

        string? fingerprint = GetString(body, "fingerprint");
        string? keyData = GetString(body, "keydata");
        if (keyData == null)
        {
            keyData = GetString(body, "key_data");
        }

        if (string.IsNullOrWhiteSpace(fingerprint) || string.IsNullOrWhiteSpace(keyData))
        {
            throw new PassboltException("The Passbolt server did not return a server key (fingerprint/keydata).");
        }

        return new PassboltServerKeyInfo(fingerprint, keyData);
    }

    /// <summary>
    /// Sends the signed+encrypted login challenge and returns the server's
    /// encrypted response (armored PGP MESSAGE). Decryption/verification is
    /// the caller's job (<see cref="PassboltSession"/>).
    /// </summary>
    public async Task<string> LoginAsync(string userId, string challenge, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(userId);
        ArgumentException.ThrowIfNullOrEmpty(challenge);

        (JsonElement body, _) = await SendAsync(
            HttpMethod.Post,
            "/auth/jwt/login.json",
            body: new { user_id = userId, challenge },
            bearerToken: null,
            ct);

        string? responseChallenge = GetString(body, "challenge");
        if (string.IsNullOrWhiteSpace(responseChallenge))
        {
            throw new PassboltException("The Passbolt server returned no challenge in its login response.");
        }

        return responseChallenge;
    }

    /// <summary>Exchanges a refresh token for a new access token.</summary>
    public async Task<PassboltTokens> RefreshAsync(string userId, string refreshToken, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(userId);
        ArgumentException.ThrowIfNullOrEmpty(refreshToken);

        (JsonElement body, string? setCookie) = await SendAsync(
            HttpMethod.Post,
            "/auth/jwt/refresh.json",
            body: new { user_id = userId, refresh_token = refreshToken },
            bearerToken: null,
            ct);

        string? accessToken = GetString(body, "access_token");
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            throw new PassboltException("The Passbolt server returned no access token on refresh.");
        }

        return new PassboltTokens(accessToken, ExtractRefreshTokenCookie(setCookie));
    }

    /// <summary>
    /// Fetches the encrypted secret payload for a resource. The returned string is
    /// the raw JSON text of <c>body.data</c> (an armored PGP MESSAGE or, depending
    /// on server configuration, the payload itself). Does NOT decrypt.
    /// </summary>
    public async Task<string> GetSecretAsync(string resourceId, string accessToken, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(resourceId);
        ArgumentException.ThrowIfNullOrEmpty(accessToken);

        (JsonElement body, _) = await SendAsync(
            HttpMethod.Get,
            $"/secrets/resource/{Uri.EscapeDataString(resourceId)}.json",
            body: null,
            bearerToken: accessToken,
            ct);

        string? actualId = GetString(body, "resource_id");
        if (actualId != null && !string.Equals(actualId, resourceId, StringComparison.OrdinalIgnoreCase))
            throw new PassboltSecurityException("The secret belongs to a different resource.");
        if (!body.TryGetProperty("data", out JsonElement data))
        {
            throw new PassboltException($"The secret resource '{resourceId}' has no 'data' field.");
        }

        return data.ValueKind == JsonValueKind.String
            ? data.GetString()!
            : data.GetRawText();
    }

    /// <summary>
    /// Lists the resources visible to the user. v4 servers return plain name/username/uri;
    /// v5 servers return an armored <c>metadata</c> message instead (not decrypted here).
    /// </summary>
    public async Task<IReadOnlyList<PassboltResourceEntry>> ListResourcesAsync(string accessToken, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(accessToken);
        var (body, _) = await SendAsync(HttpMethod.Get, "/resources.json", null, accessToken, ct, MaxListBytes);
        if (body.ValueKind != JsonValueKind.Array)
            throw new PassboltException("The Passbolt server returned an unexpected resource list.");
        var entries = new List<PassboltResourceEntry>();
        foreach (JsonElement item in body.EnumerateArray())
        {
            string? id = GetString(item, "id");
            if (string.IsNullOrEmpty(id)) continue;
            var uris = new List<string>();
            if (GetString(item, "uri") is { Length: > 0 } uri) uris.Add(uri);
            entries.Add(new PassboltResourceEntry(id, GetString(item, "name"), GetString(item, "username"), uris,
                GetString(item, "metadata"), GetString(item, "metadata_key_type"), GetString(item, "metadata_key_id")));
        }
        return entries;
    }

    /// <summary>The shared metadata keys with <paramref name="userId"/>'s copies of their private halves, still encrypted.</summary>
    public async Task<IReadOnlyList<PassboltMetadataKey>> ListMetadataKeysAsync(string userId, string accessToken, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(accessToken);
        var (body, _) = await SendAsync(HttpMethod.Get, "/metadata/keys.json?contain[metadata_private_keys]=1", null, accessToken, ct);
        if (body.ValueKind != JsonValueKind.Array)
            throw new PassboltException("The Passbolt server returned an unexpected list of metadata keys.");
        var keys = new List<PassboltMetadataKey>();
        foreach (JsonElement item in body.EnumerateArray().Take(MaxMetadataKeys))
        {
            if (GetString(item, "id") is not { Length: > 0 } id || GetString(item, "fingerprint") is not { Length: > 0 } fingerprint) continue;
            var copies = new List<string>();
            if (item.TryGetProperty("metadata_private_keys", out var list) && list.ValueKind == JsonValueKind.Array)
                copies.AddRange(list.EnumerateArray()
                    .Where(k => string.Equals(GetString(k, "user_id"), userId, StringComparison.OrdinalIgnoreCase))
                    .Select(k => GetString(k, "data")).OfType<string>().Take(4));
            keys.Add(new PassboltMetadataKey(id, fingerprint, copies));
        }
        return keys;
    }

    public async Task<PassboltResourceEntry> GetMetadataAsync(
        string resourceId, string token, CancellationToken ct)
    {
        var (body, _) = await SendAsync(HttpMethod.Get,
            $"/resources/{Uri.EscapeDataString(resourceId)}.json", null, token, ct);
        return new PassboltResourceEntry(resourceId, GetString(body, "name"), GetString(body, "username"), [],
            GetString(body, "metadata"), GetString(body, "metadata_key_type"), GetString(body, "metadata_key_id"));
    }

    private async Task<(JsonElement Body, string? SetCookie)> SendAsync(
        HttpMethod method,
        string path,
        object? body,
        string? bearerToken,
        CancellationToken ct,
        int maxBytes = MaxResponseBytes)
    {
        string url = BuildUrl(path);

        using var request = new HttpRequestMessage(method, url);
        if (bearerToken != null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        }

        if (body != null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8, "application/json");
        }

        // The body is streamed, so the timeout has to cover reading it as well.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RequestTimeout);
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new PassboltApiException($"The request to {url} timed out.") { StatusCode = 0 };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            throw new PassboltApiException($"Network error calling {url}.", ex) { StatusCode = 0 };
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw new PassboltApiException(
                    $"The Passbolt server returned {(int)response.StatusCode} {response.ReasonPhrase} for {method} {url}.")
                {
                    StatusCode = (int)response.StatusCode,
                };
            }

            string text;
            try
            {
                text = await ReadLimitedAsync(response.Content, maxBytes, timeout.Token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                throw new PassboltApiException($"Failed to read the response from {url}.", ex)
                {
                    StatusCode = (int)response.StatusCode,
                };
            }

            string? setCookie = null;
            if (response.Headers.TryGetValues("Set-Cookie", out IEnumerable<string>? cookieValues))
            {
                setCookie = string.Join("; ", cookieValues);
            }

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text);
            }
            catch (JsonException ex)
            {
                throw new PassboltApiException($"The Passbolt server returned malformed JSON for {method} {url}.", ex)
                {
                    StatusCode = (int)response.StatusCode,
                };
            }

            using (document)
            {
                JsonElement envelope = document.RootElement.Clone();
                return (GetBody(envelope), setCookie);
            }
        }
    }

    /// <summary>Reads a UTF-8 body and stops as soon as it exceeds <paramref name="maxBytes"/>.</summary>
    private static async Task<string> ReadLimitedAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength > maxBytes) throw new InvalidDataException("The response is too large.");
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var body = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            if (body.Length + read > maxBytes) throw new InvalidDataException("The response is too large.");
            body.Write(buffer, 0, read);
        }
        return Encoding.UTF8.GetString(body.GetBuffer(), 0, (int)body.Length).TrimStart('\uFEFF');
    }

    private string BuildUrl(string path)
    {
        if (_settings.ServerUrl == null || !PassboltBootstrap.IsValidServerUrl(_settings.ServerUrl))
        {
            throw new PassboltConfigurationException("Configure a valid HTTPS Passbolt server URL.");
        }

        return _settings.ServerUrl.TrimEnd('/') + path;
    }

    /// <summary>Passbolt wraps responses in <c>{header, body}</c>; tolerate bare bodies.</summary>
    private static JsonElement GetBody(JsonElement envelope)
    {
        if (envelope.ValueKind == JsonValueKind.Object && envelope.TryGetProperty("body", out JsonElement body))
        {
            return body;
        }

        return envelope;
    }

    private static string? GetString(JsonElement element, string name)
    {
        if (element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(name, out JsonElement value) &&
            value.ValueKind == JsonValueKind.String)
        {
            return value.GetString();
        }

        return null;
    }

    /// <summary>Parses <c>refresh_token=...</c> out of a Set-Cookie header value.</summary>
    internal static string? ExtractRefreshTokenCookie(string? setCookie)
    {
        if (string.IsNullOrWhiteSpace(setCookie))
        {
            return null;
        }

        foreach (string part in setCookie.Split(';', StringSplitOptions.TrimEntries))
        {
            const string prefix = "refresh_token=";
            if (part.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                string value = part[prefix.Length..].Trim();
                return value.Length == 0 ? null : Uri.UnescapeDataString(value);
            }
        }

        return null;
    }

    public void Dispose()
    {
        _http.Dispose();
        GC.SuppressFinalize(this);
    }
}