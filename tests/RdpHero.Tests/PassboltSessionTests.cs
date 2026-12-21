using System.IO;
using System.Net;
using RdpHero.Models;
using RdpHero.Services;
using RdpHero.Services.Passbolt;

namespace RdpHero.Tests;

public sealed class PassboltSessionTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("rdphero-test-");
    private readonly MockPassbolt _server = new();
    private readonly FakeDialogService _dialogs = new() { ConfirmResponse = true, Passphrase = TestKeys.UserPassphrase };
    private readonly AppConfig _config = new()
    {
        Passbolt = new() { ServerUrl = MockPassbolt.ExpectedDomain, UserId = MockPassbolt.ExpectedUserId }
    };
    private readonly DpapiKeyStore _store;
    private readonly MockHttpHandler _handler;
    private readonly PassboltClient _client;
    private readonly PassboltSession _session;

    public PassboltSessionTests()
    {
        _store = new DpapiKeyStore(_dir.FullName);
        using var key = new SecretValue(TestKeys.User.SecretArmored);
        _store.Save(key);
        _handler = _server.CreateHandler();
        _client = new PassboltClient(_config.Passbolt, _handler);
        _session = new PassboltSession(_config, new LogService(_dir.FullName), _store, _dialogs, _client);
    }

    [Fact]
    public async Task UnlockFetchRotateAndRelock()
    {
        await _session.UnlockAsync();
        Assert.Equal(TestKeys.Server.Fingerprint, _config.Passbolt.PinnedServerKeyFingerprint);
        for (int i = 0; i < 2; i++)
        {
            _server.FailNextSecretWith401 = true;
            var credential = await _session.GetCredentialAsync("test");
            using var password = credential.Password;
            Assert.Equal("alice", credential.Username);
            Assert.Equal("s3cret!42", password.Expose());
        }
        Assert.Equal(2, _server.RefreshCount);
        Assert.Equal(4, _server.SecretCount);
        Assert.Equal(1, _dialogs.PassphrasePromptCount);
        _session.Lock();
        await Assert.ThrowsAsync<PassboltException>(() => _session.GetCredentialAsync("test"));
        await _session.UnlockAsync();
        Assert.Equal(2, _dialogs.PassphrasePromptCount);
        var logs = string.Join("", _dir.GetFiles("*.log").Select(f => File.ReadAllText(f.FullName)));
        foreach (var secret in new[] { "s3cret!42", TestKeys.UserPassphrase, "access-token-", "refresh-token-" })
            Assert.DoesNotContain(secret, logs);
    }

    [Fact]
    public async Task UsernameCanComeFromResource()
    {
        _server.SecretPayload = """{"password":"example"}""";
        var respond = _handler.Responder!;
        _handler.Responder = (request, body) => request.RequestUri!.AbsolutePath == "/resources/test.json"
            ? Task.FromResult(MockHttpHandler.Json(HttpStatusCode.OK, new { body = new { username = "operator" } }))
            : respond(request, body);
        await _session.UnlockAsync();
        var credential = await _session.GetCredentialAsync("test");
        using var password = credential.Password;
        Assert.Equal("operator", credential.Username);
        Assert.Equal("example", password.Expose());
    }

    [Fact]
    public async Task ForgedFingerprintCannotReplaceKey()
    {
        _config.Passbolt.PinnedServerKeyFingerprint = TestKeys.Server.Fingerprint;
        _handler.Responder = (_, _) => Task.FromResult(MockHttpHandler.Json(HttpStatusCode.OK,
            new { body = new { fingerprint = TestKeys.Server.Fingerprint, keydata = TestKeys.User.PublicArmored } }));
        await Assert.ThrowsAsync<PassboltSecurityException>(() => _session.UnlockAsync());
        Assert.Single(_handler.Requests);
        Assert.False(_session.IsUnlocked);
    }

    [Fact]
    public async Task DeclineDoesNotPinOrLogin()
    {
        _dialogs.ConfirmResponse = false;
        await Assert.ThrowsAsync<PassboltSecurityException>(() => _session.UnlockAsync());
        Assert.Null(_config.Passbolt.PinnedServerKeyFingerprint);
        Assert.Equal(0, _server.LoginCount);
    }

    [Fact]
    public async Task LockDuringLoginCancelsUnlock()
    {
        var respond = _handler.Responder!;
        _handler.Responder = (request, body) =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("login")) _session.Lock();
            return respond(request, body);
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _session.UnlockAsync());
        Assert.False(_session.IsUnlocked);
    }

    [Fact]
    public async Task RejectInsecureUrlBeforeHttp()
    {
        _config.Passbolt.ServerUrl = "http://passbolt.test";
        await Assert.ThrowsAsync<PassboltConfigurationException>(() => _client.VerifyAsync());
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task RejectSecretFromDifferentResource()
    {
        _handler.Responder = (_, _) => Task.FromResult(MockHttpHandler.Json(HttpStatusCode.OK,
            new { body = new { resource_id = "other", data = "example" } }));
        await Assert.ThrowsAsync<PassboltSecurityException>(() => _client.GetSecretAsync("wanted", "example"));
    }

    [Fact]
    public async Task RdpUsernameOverrideAvoidsMetadataRequest()
    {
        _server.SecretPayload = """{"password":"example"}""";
        await _session.UnlockAsync();
        var credential = await _session.GetCredentialAsync("test", usernameOverride: "operator");
        using var password = credential.Password;
        Assert.Equal("operator", credential.Username);
        Assert.Equal("example", password.Expose());
        Assert.Equal(3, _handler.Requests.Count);
    }

    [Fact]
    public void CorruptDpapiFileFailsClosed()
    {
        File.WriteAllBytes(_store.KeyFilePath, [1, 2, 3]);
        Assert.Throws<PassboltException>(() => _store.Load());
        _store.Delete();
        Assert.False(_store.Exists);
    }

    public void Dispose()
    {
        _session.Dispose();
        _client.Dispose();
        _dir.Delete(true);
    }
}
