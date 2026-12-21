using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Org.BouncyCastle.Bcpg.OpenPgp;
using RdpHero.Services;
using RdpHero.Services.Passbolt;

namespace RdpHero.Tests;

/// <summary>
/// HttpMessageHandler double that records every request and delegates the
/// response to a configurable responder (defaults to 404).
/// </summary>
internal sealed class MockHttpHandler : HttpMessageHandler
{
    public List<HttpRequestMessage> Requests { get; } = new();

    public List<string> RequestBodies { get; } = new();

    /// <summary>When set, every request is answered by this function.</summary>
    public Func<HttpRequestMessage, string, Task<HttpResponseMessage>>? Responder { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string body = request.Content != null
            ? await request.Content.ReadAsStringAsync(cancellationToken)
            : string.Empty;

        lock (Requests)
        {
            Requests.Add(request);
            RequestBodies.Add(body);
        }

        if (Responder != null)
        {
            return await Responder(request, body);
        }

        return Json(HttpStatusCode.NotFound, new { header = new { status = "error" }, body = new { message = "not found" } });
    }

    public static HttpResponseMessage Json(HttpStatusCode status, object payload) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
    };
}

/// <summary>
/// In-memory Passbolt server double implementing the JWT wire protocol with
/// real OpenPGP operations: it decrypts and verifies the login challenge with
/// the server key, signs and encrypts the response with the server key to the
/// user key, and encrypts secret payloads to the user key.
/// </summary>
internal sealed class MockPassbolt
{
    public const string ExpectedUserId = "test-user-id";
    public const string ExpectedDomain = "https://passbolt.test";

    private static readonly Lazy<IList<PgpPrivateKey>> ServerPrivateKeysLazy = new(() =>
        PgpHelper.ExtractPrivateKeys(TestKeys.Server.SecretRing, new SecretValue(TestKeys.ServerPassphrase)));

    private string _accessToken = "access-token-initial";
    private string _refreshToken = "refresh-token-initial";
    private int _tokenCounter;

    public string AccessToken => _accessToken;

    public string RefreshToken => _refreshToken;

    public int LoginCount { get; private set; }

    public int RefreshCount { get; private set; }

    public int SecretCount { get; private set; }

    /// <summary>When true, the next secret request answers 401 (then resets).</summary>
    public bool FailNextSecretWith401 { get; set; }

    /// <summary>The plaintext JSON that gets encrypted into secret responses.</summary>
    public string SecretPayload { get; set; } = """{"username":"alice","password":"s3cret!42"}""";

    /// <summary>When true (default), logins with a different user_id are rejected.</summary>
    public bool RequireMatchingUserId { get; set; } = true;

    public MockHttpHandler CreateHandler() => new() { Responder = HandleAsync };

    private Task<HttpResponseMessage> HandleAsync(HttpRequestMessage request, string bodyText)
    {
        string path = request.RequestUri!.AbsolutePath;

        HttpResponseMessage response = path switch
        {
            "/auth/verify.json" => Verify(),
            "/auth/jwt/login.json" => Login(bodyText),
            "/auth/jwt/refresh.json" => Refresh(bodyText),
            _ when path.StartsWith("/secrets/resource/", StringComparison.Ordinal) => Secret(request),
            _ => Error(HttpStatusCode.NotFound, "not found"),
        };

        return Task.FromResult(response);
    }

    private static HttpResponseMessage Verify() => MockHttpHandler.Json(HttpStatusCode.OK, new
    {
        header = new { status = "ok" },
        body = new
        {
            fingerprint = TestKeys.Server.Fingerprint,
            keydata = TestKeys.Server.PublicArmored,
        },
    });

    private HttpResponseMessage Login(string bodyText)
    {
        LoginCount++;

        using JsonDocument doc = JsonDocument.Parse(bodyText);
        JsonElement root = doc.RootElement;
        string? userId = ReadString(root, "user_id");
        string? challenge = ReadString(root, "challenge");

        if (RequireMatchingUserId && userId != ExpectedUserId)
        {
            return Error(HttpStatusCode.Forbidden, "unknown user");
        }

        if (string.IsNullOrEmpty(challenge))
        {
            return Error(HttpStatusCode.BadRequest, "missing challenge");
        }

        // Decrypt the challenge with the server key and verify the user's signature.
        PgpHelper.PgpDecryptResult result;
        try
        {
            result = PgpHelper.DecryptAndVerify(
                Encoding.UTF8.GetBytes(challenge),
                ServerPrivateKeysLazy.Value,
                TestKeys.User.PublicRing);
        }
        catch (PassboltException ex)
        {
            return Error(HttpStatusCode.BadRequest, "challenge could not be decrypted: " + ex.Message);
        }

        if (!result.SignatureVerified)
        {
            return Error(HttpStatusCode.Unauthorized, "challenge signature could not be verified");
        }

        string verifyToken;
        string domain;
        using (JsonDocument challengeDoc = JsonDocument.Parse(Encoding.UTF8.GetString(result.Data)))
        {
            verifyToken = ReadString(challengeDoc.RootElement, "verify_token") ?? string.Empty;
            domain = ReadString(challengeDoc.RootElement, "domain") ?? string.Empty;
        }

        if (!string.Equals(domain, ExpectedDomain, StringComparison.OrdinalIgnoreCase))
        {
            return Error(HttpStatusCode.BadRequest, $"unexpected domain '{domain}'");
        }

        _accessToken = $"access-token-{++_tokenCounter}";
        _refreshToken = $"refresh-token-{_tokenCounter}";

        string payloadJson = JsonSerializer.Serialize(new
        {
            version = "1.0.0",
            domain = ExpectedDomain,
            verify_token = verifyToken,
            access_token = _accessToken,
            refresh_token = _refreshToken,
        });

        byte[] signed = PgpHelper.SignAndEncrypt(
            payloadJson,
            TestKeys.Server.MasterPrivateKey,
            TestKeys.Server.MasterPublicKey,
            PgpHelper.FindEncryptionKeys(TestKeys.User.PublicRing));

        string armored = PgpHelper.ToArmor(signed, "PGP MESSAGE");

        return MockHttpHandler.Json(HttpStatusCode.OK, new
        {
            header = new { status = "ok" },
            body = new { challenge = armored },
        });
    }

    private HttpResponseMessage Refresh(string bodyText)
    {
        RefreshCount++;

        using JsonDocument doc = JsonDocument.Parse(bodyText);
        string? refreshToken = ReadString(doc.RootElement, "refresh_token");
        if (refreshToken != _refreshToken)
        {
            return Error(HttpStatusCode.Unauthorized, "invalid refresh token");
        }

        _accessToken = $"access-token-{++_tokenCounter}";
        string newRefreshToken = $"refresh-token-{_tokenCounter}";
        _refreshToken = newRefreshToken;

        HttpResponseMessage response = MockHttpHandler.Json(HttpStatusCode.OK, new
        {
            header = new { status = "ok" },
            body = new { access_token = _accessToken },
        });
        response.Headers.TryAddWithoutValidation("Set-Cookie", $"refresh_token={newRefreshToken}; Path=/; HttpOnly");
        return response;
    }

    private HttpResponseMessage Secret(HttpRequestMessage request)
    {
        SecretCount++;

        string? bearer = request.Headers.Authorization?.Parameter;
        if (bearer != _accessToken)
        {
            return Error(HttpStatusCode.Unauthorized, "invalid access token");
        }

        if (FailNextSecretWith401)
        {
            FailNextSecretWith401 = false;
            return Error(HttpStatusCode.Unauthorized, "access token expired");
        }

        byte[] encrypted = PgpHelper.Encrypt(
            SecretPayload,
            PgpHelper.FindEncryptionKeys(TestKeys.User.PublicRing));
        string armored = PgpHelper.ToArmor(encrypted, "PGP MESSAGE");

        return MockHttpHandler.Json(HttpStatusCode.OK, new
        {
            header = new { status = "ok" },
            body = new { data = armored },
        });
    }

    private static HttpResponseMessage Error(HttpStatusCode status, string message) =>
        MockHttpHandler.Json(status, new { header = new { status = "error" }, body = new { message } });

    private static string? ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out JsonElement value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}