using System.IO;
using System.Net;
using System.Text.Json;
using RdpHero.Models;
using RdpHero.Services;
using RdpHero.Services.Passbolt;

namespace RdpHero.Tests;

public sealed class ResourceMatcherTests
{
    [Theory]
    [InlineData("rdp://srv01.corp.local", "srv01.corp.local")]
    [InlineData("https://srv01.corp.local:8443/path?x=1", "srv01.corp.local")]
    [InlineData("srv01.corp.local:3389", "srv01.corp.local")]
    [InlineData("admin@10.0.0.5", "10.0.0.5")]
    [InlineData("[fe80::1]:22", "fe80::1")]
    [InlineData("SRV01.", "srv01")]
    [InlineData("Domain admin account", "")]
    public void NormalizesHosts(string input, string expected) =>
        Assert.Equal(expected, ResourceMatcher.NormalizeHost(input));

    [Fact]
    public void ScoresBestEvidenceFirst()
    {
        Assert.Equal(ResourceMatcher.UriHost, ResourceMatcher.Score("10.0.0.5", null, "Something", ["rdp://10.0.0.5"]).Score);
        Assert.Equal(ResourceMatcher.NameIsHost, ResourceMatcher.Score("srv01", null, "SRV01", []).Score);
        Assert.Equal(ResourceMatcher.UriShortName, ResourceMatcher.Score("srv01", null, "x", ["srv01.corp.local"]).Score);
        Assert.Equal(ResourceMatcher.NameIsConnectionName, ResourceMatcher.Score("10.0.0.9", "Hyper-V host", "hyper-v host", []).Score);
        Assert.Equal(ResourceMatcher.NameContainsHost, ResourceMatcher.Score("srv01", null, "Local admin srv01", []).Score);
    }

    [Fact]
    public void OnlyAVerifiedEndpointIsConfident()
    {
        Assert.Equal(ResourceMatcher.UriEndpoint, ResourceMatcher.Score("srv01", null, "x", ["rdp://srv01"], "rdp", 3389).Score);
        Assert.Equal(ResourceMatcher.UriEndpoint, ResourceMatcher.Score("localhost", null, "x", ["ssh://localhost:2222"], "ssh", 2222).Score);
        Assert.Equal(ResourceMatcher.UriHost, ResourceMatcher.Score("srv01", null, "x", ["srv01"], "rdp", 3389).Score); // service unknown
        Assert.Equal(ResourceMatcher.UriOtherService, ResourceMatcher.Score("srv01", null, "x", ["https://srv01/admin"], "rdp", 3389).Score);
        Assert.Equal(ResourceMatcher.UriOtherService, ResourceMatcher.Score("srv01", null, "x", ["ssh://srv01"], "ssh", 2222).Score);
        Assert.Equal(ResourceMatcher.UriOtherService, ResourceMatcher.Score("srv01", null, "x", ["srv01:8443"], "rdp", 3389).Score);
        // Malformed ports never verify an endpoint (they would otherwise fall back to the default).
        Assert.Equal(ResourceMatcher.UriOtherService, ResourceMatcher.Score("srv01", null, "x", ["ssh://srv01:65536"], "ssh", 22).Score);
        Assert.Equal(ResourceMatcher.UriOtherService, ResourceMatcher.Score("srv01", null, "x", ["rdp://srv01:abc"], "rdp", 3389).Score);
        Assert.Equal(ResourceMatcher.ServiceMatch.Verified, ResourceMatcher.CompareService("rdp://[fe80::1]:3389", "rdp", 3389));
        // A matching name never lifts an entry whose URL is for another service on this host.
        Assert.Equal(ResourceMatcher.UriOtherService, ResourceMatcher.Score("srv01", "srv01", "srv01", ["https://srv01/admin"], "rdp", 3389).Score);
        foreach (int score in new[] { ResourceMatcher.UriHost, ResourceMatcher.NameIsHost, ResourceMatcher.UriShortName, ResourceMatcher.UriOtherService })
            Assert.False(new PassboltMatch("id", "x", null, null, score, "").Confident);
        Assert.True(new PassboltMatch("id", "x", null, null, ResourceMatcher.UriEndpoint, "").Confident);
    }

    [Fact]
    public void IgnoresLookalikes()
    {
        Assert.Equal(0, ResourceMatcher.Score("10.0.0.5", null, "10.0.0.50", ["10.0.0.51"]).Score);
        Assert.Equal(0, ResourceMatcher.Score("srv01", null, "srv011", ["srv010.corp.local"]).Score);
        Assert.Equal(0, ResourceMatcher.Score("10.0.0.5", null, "x", ["10.0.0.5.example.com"]).Score);
        Assert.Equal(0, ResourceMatcher.Score("srv01.a.local", null, "x", ["srv01.b.local"]).Score);
        Assert.Equal(0, ResourceMatcher.Score("h", "ab", "ab", []).Score); // names under 3 chars never match
    }
}

public sealed class ServerSuggestionTests
{
    private static PassboltEntryInfo Entry(string id, string? name, string? user, params string[] uris) => new(id, name, user, uris);

    private static readonly PassboltEntryInfo[] Vault =
    [
        Entry("a", "srv01.lab.local", @"LAB\labadmin", "rdp://srv01.lab.local"),
        Entry("b", "SRV02 local admin", @"SRV02\Administrator", "srv02.lab.local"),
        Entry("c", "Intranet", "alice", "https://intranet.lab.local"),
        Entry("d", "wsl ssh", "labssh", "ssh://localhost:2222"),
        Entry("e", "10.0.0.5", "root"),
        Entry("f", "Domain admin", "admin"),
        Entry("g", "web01.lab.local", "x", "https://web01.lab.local/admin"),
    ];

    [Fact]
    public void RdpSuggestionsSkipWebAndOtherProtocols()
    {
        var rdp = ServerSuggestions.From(Vault, "rdp", []);
        Assert.Equal(["a", "e", "b"], rdp.Select(s => s.ResourceId)); // verified first, then by name
        var a = rdp[0];
        Assert.Equal(("srv01.lab.local", 3389, true), (a.Host, a.Port, a.Verified));
        Assert.False(rdp.Single(s => s.ResourceId == "b").Verified); // bare host URL: service unknown
        Assert.Equal("10.0.0.5", rdp.Single(s => s.ResourceId == "e").Host); // named like a host
    }

    [Fact]
    public void SshSuggestionsUseTheUrlPortAndSkipKnownHosts()
    {
        var ssh = ServerSuggestions.From(Vault, "ssh", ["SRV02.lab.local", "10.0.0.5"]);
        var wsl = ssh.Single(s => s.ResourceId == "d");
        Assert.Equal(("localhost", 2222, true), (wsl.Host, wsl.Port, wsl.Verified));
        Assert.DoesNotContain(ssh, s => s.ResourceId is "b" or "e"); // already in the connection list
        Assert.DoesNotContain(ssh, s => s.ResourceId == "a"); // an rdp:// entry is not an SSH server
    }

    [Fact]
    public void FilterNarrowsByNameHostOrUsername()
    {
        var rdp = ServerSuggestions.From(Vault, "rdp", []);
        Assert.Equal(["a"], ServerSuggestions.Filter(rdp, "srv01").Select(s => s.ResourceId));
        Assert.Equal(["b"], ServerSuggestions.Filter(rdp, null, "Administrator").Select(s => s.ResourceId));
        Assert.Equal(3, ServerSuggestions.Filter(rdp, null, " ").Count());
    }
}

public sealed class LoginServiceTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("rdphero-login-");
    private readonly FakeDialogService _dialogs = new();
    private readonly AppConfig _config = new();
    private readonly AppServices _services;

    public LoginServiceTests()
    {
        _services = new AppServices(_config, new ConfigService(_dir.FullName), new LogService(_dir.FullName), _dialogs);
    }

    public void Dispose()
    {
        _services.LockAll();
        try { _dir.Delete(true); } catch (IOException) { }
    }

    private Task<SignInResult?> SignIn(RdpConnection connection) =>
        _services.Login.GetRdpSignInAsync(connection, _ => { }, CancellationToken.None);

    /// <summary>
    /// Typed for one user while the account becomes another one or goes away: it goes out under the name the prompt showed, and is
    /// not kept for the account.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATypedPasswordStaysWithTheNameThePromptShowed(bool removed)
    {
        var account = new CredentialAccount { Username = "alice", Domain = "CORP" };
        _config.Accounts.Add(account);
        var rdp = new RdpConnection { Name = "srv01", Host = "srv01" };
        rdp.SetSignIn(RdpSignIn.Account, account.Id);
        _dialogs.CredentialPassword = "pw";
        _dialogs.OnPrompt = () => { if (removed) _config.Accounts.Remove(account); else account.Username = "bob"; };
        var first = await SignIn(rdp);
        first!.Password.Dispose();
        Assert.Null(first.AccountId); // a refusal must not make it forget a newer password
        Assert.Equal((@"CORP\alice", @"CORP\alice"), (first.LoginName, _dialogs.CredentialPrompts[0].Username));
        Assert.Null(_services.Credentials.TryGetPassword(account.Id));
        if (removed) return;
        _dialogs.OnPrompt = null;
        using var password = (await SignIn(rdp))!.Password;
        Assert.Equal(@"CORP\bob", _dialogs.CredentialPrompts[^1].Username);
    }

    /// <summary>The domain of the connection is added to a bare username, so the prompt has to say so.</summary>
    [Fact]
    public async Task ThePromptNamesTheDomainItAdds()
    {
        var rdp = new RdpConnection { Name = "srv01", Host = "srv01", Domain = "CORP" };
        rdp.SetSignIn(RdpSignIn.Ask);
        (_dialogs.CredentialUsername, _dialogs.CredentialPassword) = ("alice", "pw");
        var result = await SignIn(rdp);
        result!.Password.Dispose();
        Assert.Equal(@"CORP\alice", result.LoginName);
        Assert.Contains(@"sent as CORP\username", _dialogs.CredentialPrompts[0].Message);
        rdp.Domain = null;
        (await SignIn(rdp))!.Password.Dispose();
        Assert.DoesNotContain("without a domain", _dialogs.CredentialPrompts[1].Message);
    }

    /// <summary>
    /// A Yes counts for the account the question showed. It is edited or replaced while the question is open, or while the notice about a
    /// failed save after it is.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AYesSendsWhatTheQuestionShowed(bool atTheNotice, bool replaced)
    {
        var account = new CredentialAccount { Username = "alice", Domain = "CORP" };
        _config.Accounts.Add(account);
        _config.DefaultAccountId = account.Id;
        _dialogs.ConfirmResponse = true;
        _dialogs.CredentialPassword = "pw";
        void Change()
        {
            if (!replaced) { account.Username = "bob"; account.PassboltResourceId = Guid.NewGuid().ToString(); return; }
            var other = new CredentialAccount { Username = "bob", Domain = "CORP" };
            _config.Accounts.Add(other);
            _config.Accounts.Remove(account);
            _config.DefaultAccountId = other.Id;
        }
        if (atTheNotice) _dialogs.OnNotice = Change; else _dialogs.OnConfirm = Change;
        SignInResult? result;
        using (atTheNotice ? new FileStream(_services.ConfigService.ConfigPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None) : null)
            result = await SignIn(new RdpConnection { Name = "srv01", Host = "srv01" });
        result!.Password.Dispose();
        Assert.Contains(@"CORP\alice", _dialogs.LastConfirmMessage);
        Assert.Equal((@"CORP\alice", @"CORP\alice"), (_dialogs.CredentialPrompts.Single().Username, result.LoginName));
        Assert.Equal(atTheNotice ? 1 : 0, _dialogs.Notices.Count);

        // The changed account was not what the user agreed to, so it is a new question.
        (_dialogs.OnConfirm, _dialogs.OnNotice, _dialogs.ConfirmResponse) = (null, null, false);
        (await SignIn(new RdpConnection { Name = "srv01", Host = "srv01" }))?.Password.Dispose();
        Assert.Equal(2, _dialogs.ConfirmCount);
        Assert.Contains(@"CORP\bob", _dialogs.LastConfirmMessage);
    }

    [Fact]
    public async Task AutomaticWithoutPassboltOrDefaultAsks()
    {
        _dialogs.CredentialPassword = "pw";
        _dialogs.CredentialUsername = @"CORP\alice";
        var result = await SignIn(new RdpConnection { Name = "srv01", Host = "srv01" });
        Assert.NotNull(result);
        using var password = result!.Password;
        Assert.Equal(("alice", "CORP"), (result.Username, result.Domain));
        Assert.True(_dialogs.CredentialPrompts.Single().Editable);
        Assert.True(_services.Credentials.IsEmpty); // ad-hoc credentials are never cached
    }

    [Fact]
    public async Task DefaultAccountAsksOnceUntilLock()
    {
        var account = new CredentialAccount { Username = "alice", Domain = "CORP" };
        _config.Accounts.Add(account);
        _config.DefaultAccountId = account.Id;
        _dialogs.CredentialPassword = "Winter2026!";
        _dialogs.ConfirmResponse = true; // allow the default account on each server

        for (int i = 0; i < 3; i++)
        {
            var result = await SignIn(new RdpConnection { Name = $"srv0{i}", Host = $"srv0{i}" });
            using var password = result!.Password;
            Assert.Equal("Winter2026!", password.Expose());
            Assert.Equal(("alice", "CORP", account.Id), (result.Username, result.Domain, result.AccountId));
        }
        Assert.Single(_dialogs.CredentialPrompts);
        Assert.False(_dialogs.CredentialPrompts[0].Editable);

        _services.LockAll();
        Assert.True(_services.Credentials.IsEmpty);
        using (var again = (await SignIn(new RdpConnection { Host = "srv09" }))!.Password) { }
        Assert.Equal(2, _dialogs.CredentialPrompts.Count);
    }

    [Fact]
    public async Task DefaultAccountNeedsConsentOncePerServer()
    {
        var account = new CredentialAccount { Username = "alice", Domain = "CORP" };
        _config.Accounts.Add(account);
        _config.DefaultAccountId = account.Id;
        _dialogs.CredentialPassword = "pw";
        async Task Connect(string host, int port = 3389)
        {
            using var password = (await SignIn(new RdpConnection { Name = host, Host = host, Port = port }))!.Password;
        }

        _dialogs.ConfirmResponse = false; // No: ask for other credentials, never use the account
        await Connect("srv01");
        Assert.True(_dialogs.CredentialPrompts.Single().Editable);
        Assert.True(_services.Credentials.IsEmpty);
        Assert.Empty(_config.DefaultAccountServers);

        _dialogs.ConfirmResponse = true;
        await Connect("srv01");
        await Connect("SRV01"); // same server: remembered
        Assert.Equal(2, _dialogs.ConfirmCount);
        Assert.Contains("srv01:3389", _dialogs.LastConfirmMessage);
        await Connect("srv01", 3390);
        await Connect("srv02");
        Assert.Equal(4, _dialogs.ConfirmCount);

        var reloaded = new ConfigService(_dir.FullName).Load(); // the answer was saved
        Assert.Contains(reloaded.DefaultAccountServers, s => s.EndsWith("@srv01:3389", StringComparison.Ordinal));

        var other = new CredentialAccount { Username = "bob" }; // a new default account asks again
        _config.Accounts.Add(other);
        _config.DefaultAccountId = other.Id;
        await Connect("srv01");
        Assert.Equal(5, _dialogs.ConfirmCount);

        other.Label = "cosmetic";
        await Connect("srv01");
        Assert.Equal(5, _dialogs.ConfirmCount);
        other.Domain = "CORP"; // the same account row now signs in as someone else
        await Connect("srv01");
        Assert.Equal(6, _dialogs.ConfirmCount);
    }

    [Fact]
    public async Task LockWhileAskingForTheDefaultAccountStops()
    {
        var account = new CredentialAccount { Username = "alice" };
        _config.Accounts.Add(account);
        _config.DefaultAccountId = account.Id;
        _dialogs.CredentialPassword = "pw";
        _dialogs.OnConfirm = () => _services.LockAll();
        Assert.Null(await SignIn(new RdpConnection { Host = "srv01" }));
        Assert.Empty(_dialogs.CredentialPrompts);
    }

    [Fact]
    public void SignInUnderWayCountsAsASecretAndIsStoppedByALock()
    {
        int stopped = 0;
        Assert.False(_services.HoldsSecrets);
        var finished = _services.BeginSignIn(() => stopped += 100);
        var pending = _services.BeginSignIn(() => stopped++);
        finished.Dispose();
        Assert.True(_services.HoldsSecrets); // the idle lock has something to do
        _services.LockAll();
        Assert.Equal(1, stopped);
        pending.Dispose();
        Assert.False(_services.HoldsSecrets);
    }

    [Fact]
    public void EditingTheServerReportsTheCredentialThatWouldFollow()
    {
        var account = new CredentialAccount { Username = "alice", Domain = "CORP" };
        _config.Accounts.Add(account);
        string? Kept(ConnectionNode a, ConnectionNode b) => LoginService.CredentialKeptForNewServer(a, b, _config);
        RdpConnection Rdp(string host, int port, RdpSignIn mode, Guid? accountId = null, string? resource = null)
        {
            var rdp = new RdpConnection { Host = host, Port = port };
            rdp.SetSignIn(mode, accountId, resource);
            return rdp;
        }
        string one = Guid.NewGuid().ToString(), two = Guid.NewGuid().ToString();

        var saved = Rdp("srv01", 3389, RdpSignIn.Account, account.Id);
        Assert.Contains(@"CORP\alice", Kept(saved, Rdp("srv02", 3389, RdpSignIn.Account, account.Id)));
        Assert.NotNull(Kept(saved, Rdp("srv01", 3390, RdpSignIn.Account, account.Id)));
        Assert.Null(Kept(saved, Rdp("SRV01 ", 3389, RdpSignIn.Account, account.Id))); // same server
        Assert.Null(Kept(saved, Rdp("srv02", 3389, RdpSignIn.Ask)));                  // new choice
        Assert.Null(Kept(saved, Rdp("srv02", 3389, RdpSignIn.Account, Guid.NewGuid())));

        var pinned = Rdp("srv01", 3389, RdpSignIn.Passbolt, resource: one);
        Assert.NotNull(Kept(pinned, Rdp("srv02", 3389, RdpSignIn.Passbolt, resource: one)));
        Assert.Null(Kept(pinned, Rdp("srv02", 3389, RdpSignIn.Passbolt, resource: two)));
        Assert.Null(Kept(Rdp("", 3389, RdpSignIn.Passbolt, resource: one), pinned)); // new connection

        // The editor rewrites "{UUID}" as "uuid": still the same entry.
        var braces = Rdp("srv01", 3389, RdpSignIn.Passbolt, resource: Guid.Parse(one).ToString("B").ToUpperInvariant());
        Assert.NotNull(Kept(braces, Rdp("srv02", 3389, RdpSignIn.Passbolt, resource: one)));

        var ssh = new SshConnection { Host = "box", PassboltResourceId = one };
        Assert.NotNull(Kept(ssh, new SshConnection { Host = "other", PassboltResourceId = one }));
        Assert.Null(Kept(ssh, new SshConnection { Host = "other" }));
    }

    [Fact]
    public async Task FailedSignInForgetsTypedPassword()
    {
        var account = new CredentialAccount { Username = "alice" };
        _config.Accounts.Add(account);
        var connection = new RdpConnection { Host = "srv01" };
        connection.SetSignIn(RdpSignIn.Account, account.Id);
        _dialogs.CredentialPassword = "wrong";
        var first = await SignIn(connection);
        first!.Password.Dispose();
        _services.Login.ReportFailedSignIn(first, connection.Id);
        Assert.True(_services.Credentials.IsEmpty);
        _dialogs.CredentialPassword = "right";
        using var second = (await SignIn(connection))!.Password;
        Assert.Equal("right", second.Expose());
        Assert.Equal(2, _dialogs.CredentialPrompts.Count);
    }

    [Fact]
    public async Task LockDuringPromptDiscardsTheTypedPassword()
    {
        var account = new CredentialAccount { Username = "alice" };
        _config.Accounts.Add(account);
        _config.DefaultAccountId = account.Id;
        _dialogs.CredentialPassword = "typed-before-lock";
        _dialogs.ConfirmResponse = true;
        _dialogs.OnPrompt = () => _services.LockAll(); // Windows locks while the dialog is open
        Assert.Null(await SignIn(new RdpConnection { Host = "srv01" }));
        Assert.True(_services.Credentials.IsEmpty);
    }

    [Fact]
    public async Task EditingOrDeletingAnAccountForgetsItsPassword()
    {
        var account = new CredentialAccount { Username = "alice", Domain = "CORP" };
        _config.Accounts.Add(account);
        _services.Credentials.SetPassword(account.Id, new SecretValue("old"));
        account.Label = "renamed"; // cosmetic: keeps it
        Assert.False(_services.Credentials.IsEmpty);
        account.Username = "admin"; // new identity: must not reuse the old password
        Assert.True(_services.Credentials.IsEmpty);

        _services.Credentials.SetPassword(account.Id, new SecretValue("x"));
        _config.Accounts.Remove(account);
        Assert.True(_services.Credentials.IsEmpty);

        var added = new CredentialAccount { Username = "later" }; // accounts added after start are watched too
        _config.Accounts.Add(added);
        _services.Credentials.SetPassword(added.Id, new SecretValue("y"));
        added.Domain = "LAB";
        Assert.True(_services.Credentials.IsEmpty);
        await Task.CompletedTask;
    }

    [Fact]
    public void SnapshotKeepsTheIdAndCloneDoesNot()
    {
        var rdp = new RdpConnection { Name = "srv01", Host = "srv01" };
        Assert.Equal(rdp.Id, NodeCloner.Snapshot(rdp).Id);
        Assert.NotEqual(rdp.Id, NodeCloner.Clone(rdp).Id);
        var ssh = new SshConnection { Host = "h" };
        Assert.Equal(ssh.Id, NodeCloner.Snapshot(ssh).Id);
    }

    [Fact]
    public async Task CancelReturnsNullAndRemovedAccountExplains()
    {
        Assert.Null(await SignIn(new RdpConnection { Host = "srv01" })); // prompt cancelled
        var orphan = new RdpConnection { Host = "srv01" };
        orphan.SetSignIn(RdpSignIn.Account, Guid.NewGuid());
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SignIn(orphan));
        Assert.Contains("removed", error.Message);
    }

    [Fact]
    public void SignInModeSurvivesLegacyConfigAndSetSignIn()
    {
        Assert.Equal(RdpSignIn.Automatic, new RdpConnection().SignIn);
        Assert.Equal(RdpSignIn.Passbolt, new RdpConnection { PassboltResourceId = Guid.NewGuid().ToString() }.SignIn);
        Assert.Equal(RdpSignIn.RemoteCredentialGuard, new RdpConnection { RemoteCredentialGuard = true }.SignIn);
        var connection = new RdpConnection { PassboltResourceId = "x", RestrictedAdmin = true };
        connection.SetSignIn(RdpSignIn.Ask);
        Assert.Equal((RdpSignIn.Ask, null, false, (Guid?)null), (connection.SignIn, connection.PassboltResourceId,
            connection.RestrictedAdmin, connection.AccountId));
    }

    [Theory]
    [InlineData(@"CORP\alice", null, "alice", "CORP")]
    [InlineData("alice@corp.local", "CORP", "alice@corp.local", null)]
    [InlineData("alice", "CORP", "alice", "CORP")]
    [InlineData(" alice ", null, "alice", null)]
    public void SplitsLogins(string login, string? fallback, string user, string? domain) =>
        Assert.Equal((user, domain), LoginService.SplitLogin(login, fallback));

    [Fact]
    public void AccountsRoundTripWithoutSecrets()
    {
        var account = new CredentialAccount { Username = "alice", Domain = "CORP", Label = "Admin" };
        _config.Accounts.Add(account);
        _config.DefaultAccountId = account.Id;
        var connection = new RdpConnection { Name = "srv01", Host = "srv01" };
        connection.SetSignIn(RdpSignIn.Account, account.Id);
        _config.Connections.Add(connection);
        _services.Credentials.SetPassword(account.Id, new SecretValue("Winter2026!"));
        var store = new ConfigService(_dir.FullName);
        store.Save(_config);
        Assert.DoesNotContain("Winter2026!", File.ReadAllText(store.ConfigPath));
        var loaded = store.Load();
        Assert.Equal(account.Id, loaded.DefaultAccountId);
        Assert.Equal(@"Admin (CORP\alice)", Assert.Single(loaded.Accounts).DisplayName);
        var rdp = Assert.IsType<RdpConnection>(Assert.Single(loaded.Connections));
        Assert.Equal((RdpSignIn.Account, account.Id), (rdp.SignIn, rdp.AccountId));
    }
}

public sealed class PassboltSearchTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("rdphero-search-");
    private readonly MockPassbolt _server = new();
    private readonly FakeDialogService _dialogs = new() { ConfirmResponse = true, Passphrase = TestKeys.UserPassphrase };
    private readonly AppConfig _config = new()
    {
        // A syntactically valid (synthetic) UUID so the setup guide does not ask for one.
        Passbolt = new() { ServerUrl = MockPassbolt.ExpectedDomain, UserId = "00000000-0000-4000-8000-000000000001", KeyImported = true }
    };
    private readonly MockHttpHandler _handler;
    private readonly PassboltSession _session;
    private readonly LoginService _login;
    private readonly RdpHero.Services.CredentialCache _cache = new();

    public PassboltSearchTests()
    {
        _server.RequireMatchingUserId = false;
        var store = new DpapiKeyStore(_dir.FullName);
        using (var key = new SecretValue(TestKeys.User.SecretArmored)) store.Save(key);
        _handler = _server.CreateHandler();
        var respond = _handler.Responder!;
        _handler.Responder = (request, body) => request.RequestUri!.AbsolutePath == "/resources.json"
            ? Task.FromResult(MockHttpHandler.Json(HttpStatusCode.OK, new { body = Resources() }))
            : respond(request, body);
        var log = new LogService(_dir.FullName);
        _session = new PassboltSession(_config, log, store, _dialogs, new PassboltClient(_config.Passbolt, _handler));
        var bootstrap = new PassboltBootstrap(_config, _session, log, _dialogs, () => { }, store);
        _login = new LoginService(_config, _session, bootstrap, _dialogs, _cache);
    }

    public void Dispose()
    {
        _session.Dispose();
        try { _dir.Delete(true); } catch (IOException) { }
    }

    private static string EncryptForUser(object metadata) => PgpHelper.ToArmor(
        PgpHelper.Encrypt(JsonSerializer.Serialize(metadata), PgpHelper.FindEncryptionKeys(TestKeys.User.PublicRing)),
        "PGP MESSAGE");

    private static object[] Resources() =>
    [
        new { id = "11111111-1111-1111-1111-111111111111", name = "srv01 local admin", username = "Administrator", uri = "" },
        new { id = "22222222-2222-2222-2222-222222222222", name = "Domain admin", username = "alice", uri = "rdp://srv01.corp.local" },
        new
        {
            id = "33333333-3333-3333-3333-333333333333", metadata_key_type = "user_key",
            metadata = EncryptForUser(new { name = "Core switch", username = "netadmin", uris = new[] { "ssh://10.0.0.2" } }),
        },
        new { id = "44444444-4444-4444-4444-444444444444", metadata_key_type = "shared_key", metadata = "-----BEGIN PGP MESSAGE-----" },
        new { id = "55555555-5555-5555-5555-555555555555", name = "printer", username = "x", uri = "10.0.0.20" },
    ];

    [Fact]
    public async Task MatchesPlainAndPersonalMetadataAndCountsSharedKey()
    {
        await _session.UnlockAsync();
        var byUri = await _session.SearchAsync("srv01.corp.local", null, "rdp", 3389);
        Assert.Equal("22222222-2222-2222-2222-222222222222", Assert.Single(byUri.Best).ResourceId);
        Assert.Equal(1, byUri.UnreadableCount);

        var shortName = await _session.SearchAsync("srv01", null, "rdp", 3389);
        Assert.Equal(2, shortName.Matches.Count); // URI short name (80) beats name token (60)
        Assert.Equal("22222222-2222-2222-2222-222222222222", Assert.Single(shortName.Best).ResourceId);

        var encrypted = await _session.SearchAsync("10.0.0.2", null, "ssh", 22);
        var match = Assert.Single(encrypted.Matches);
        Assert.Equal(("Core switch", "netadmin"), (match.Name, match.Username));
    }

    [Fact]
    public async Task ListingReturnsReadableEntriesWithoutSecrets()
    {
        await _session.UnlockAsync();
        int before = _server.SecretCount;
        var listing = await _session.ListEntriesAsync();
        Assert.Equal(4, listing.Entries.Count);
        Assert.Equal(1, listing.UnreadableCount); // shared-key metadata
        Assert.Contains(listing.Entries, e => e.Name == "Core switch" && e.Uris.Contains("ssh://10.0.0.2"));
        Assert.Equal(before, _server.SecretCount); // suggestions never fetch a password
    }

    [Fact]
    public async Task AutomaticSignInUsesAConfidentMatch()
    {
        _server.SecretPayload = """{"password":"from-passbolt"}""";
        var connection = new SshConnection { Name = "Switch", Host = "10.0.0.2", Port = 22 };
        var credential = await _login.GetSshCredentialAsync(connection, _ => { }, CancellationToken.None);
        using var password = credential!.Password;
        Assert.Equal("from-passbolt", password.Expose());
        Assert.Equal("netadmin", credential.Username);
        Assert.Equal(0, _dialogs.PickCount);
        Assert.Empty(_dialogs.CredentialPrompts);
        Assert.Contains(_handler.Requests, r => r.RequestUri!.AbsolutePath.EndsWith("33333333-3333-3333-3333-333333333333.json"));
    }

    [Fact]
    public async Task AQuietSignInUsesTheOpenVaultAndStaysOutOfTheSetup()
    {
        _server.SecretPayload = """{"password":"from-passbolt"}""";
        var connection = new SshConnection { Name = "Switch", Host = "10.0.0.2", Port = 22 };
        await Assert.ThrowsAsync<UserNeededException>(() => _login.GetSshCredentialAsync(connection, _ => { }, default, quiet: true));
        Assert.Equal(0, _dialogs.PassphrasePromptCount);
        await _session.UnlockAsync();
        new DpapiKeyStore(_dir.FullName).Delete(); // the setup guide would now ask for the key file
        using (var credential = await _login.GetSshCredentialAsync(connection, _ => { }, default, quiet: true))
            Assert.Equal("from-passbolt", credential!.Password.Expose());
        Assert.Equal((0, 0), (_dialogs.PickFileCount, _dialogs.Notices.Count));
    }

    [Fact]
    public async Task APassphraseEntryIsNeverUsedAsAPassword()
    {
        // Its URL names this very server, but another connection uses it for a key's passphrase.
        _config.Connections.Add(new FolderNode("f") { Ssh = new() { KeyPassphraseResourceId = "33333333-3333-3333-3333-333333333333" } });
        _dialogs.CredentialPassword = "typed";
        using var credential = await _login.GetSshCredentialAsync(new SshConnection { Host = "10.0.0.2", Port = 22 }, _ => { }, default);
        Assert.Equal("typed", credential!.Password.Expose());
        // Still true after that connection is gone.
        _config.PassphraseEntries = [.. FolderDefaults.PassphraseEntries(_config)]; // what saving does
        _config.Connections.Clear();
        using var again = await _login.GetSshCredentialAsync(new SshConnection { Host = "10.0.0.2", Port = 22 }, _ => { }, default);
        Assert.Equal("typed", again!.Password.Expose());
        Assert.DoesNotContain(_handler.Requests, r => r.RequestUri!.AbsolutePath.StartsWith("/secrets/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PassboltDomainUsernamesAreSplitForRdpAndKeptForSsh()
    {
        _server.SecretPayload = """{"username":"LAB\\netadmin","password":"pw"}"""; // JSON-escaped backslash
        var rdp = new RdpConnection { Name = "Switch", Host = "10.0.0.2" };
        rdp.SetSignIn(RdpSignIn.Passbolt, passboltResourceId: "33333333-3333-3333-3333-333333333333");
        var result = await _login.GetRdpSignInAsync(rdp, _ => { }, CancellationToken.None);
        using (result!.Password)
            Assert.Equal(("netadmin", "LAB"), (result.Username, result.Domain)); // never "MicrosoftAccount\..."

        // Fixed id: the username comes from the secret (a search match would use the entry's metadata username).
        var ssh = new SshConnection { Host = "10.0.0.2", Port = 22, PassboltResourceId = "33333333-3333-3333-3333-333333333333" };
        var credential = await _login.GetSshCredentialAsync(ssh, _ => { }, CancellationToken.None);
        using (credential!.Password)
            Assert.Equal(@"LAB\netadmin", credential.Username);
    }

    [Fact]
    public async Task AnEntryForAnotherServiceIsConfirmedAndCancelStops()
    {
        // The only match is an ssh:// entry; RDP must not send its password without asking.
        var connection = new RdpConnection { Name = "Switch", Host = "10.0.0.2" };
        _dialogs.PickCancels = true;
        Assert.Null(await _login.GetRdpSignInAsync(connection, _ => { }, CancellationToken.None));
        Assert.Equal(1, _dialogs.PickCount);
        Assert.Empty(_dialogs.CredentialPrompts); // cancel stops; it does not fall back to a prompt
        Assert.DoesNotContain(_handler.Requests, r => r.RequestUri!.AbsolutePath.StartsWith("/secrets/"));

        _dialogs.PickCancels = false; // "None of these": falls back to typing credentials
        _dialogs.CredentialPassword = "typed";
        var typed = await _login.GetRdpSignInAsync(connection, _ => { }, CancellationToken.None);
        using var password = typed!.Password;
        Assert.Equal("typed credentials", typed.Source);
    }

    [Fact]
    public async Task TiesAskOnceAndNoMatchFallsBack()
    {
        _handler.Responder = (request, body) => request.RequestUri!.AbsolutePath == "/resources.json"
            ? Task.FromResult(MockHttpHandler.Json(HttpStatusCode.OK, new
            {
                body = new object[]
                {
                    new { id = "aaaaaaaa-0000-0000-0000-000000000001", name = "web01", username = "a", uri = "" },
                    new { id = "aaaaaaaa-0000-0000-0000-000000000002", name = "WEB01", username = "b", uri = "" },
                }
            }))
            : _server.CreateHandler().Responder!(request, body);
        await _session.UnlockAsync();
        _dialogs.PickIndex = 1;
        var id = Guid.NewGuid();
        var first = (await _login.FindMatchAsync(id, "rdp", "web01", 3389, null, _ => { }, CancellationToken.None)).Match;
        var second = (await _login.FindMatchAsync(id, "rdp", "web01", 3389, null, _ => { }, CancellationToken.None)).Match;
        Assert.Equal("aaaaaaaa-0000-0000-0000-000000000002", first!.ResourceId);
        Assert.Equal(first.ResourceId, second!.ResourceId);
        Assert.Equal(1, _dialogs.PickCount);
        var none = await _login.FindMatchAsync(id, "rdp", "db01", 3389, null, _ => { }, CancellationToken.None);
        Assert.Equal((null, false), (none.Match, none.Cancelled));
        // The remembered pick belongs to rdp://web01:3389; another port asks again.
        await _login.FindMatchAsync(id, "rdp", "web01", 3390, null, _ => { }, CancellationToken.None);
        Assert.Equal(2, _dialogs.PickCount);
        // A lock while the picker is open stops the connection and remembers nothing.
        _dialogs.OnPick = () => _cache.Clear();
        var locked = await _login.FindMatchAsync(Guid.NewGuid(), "rdp", "web01", 3389, null, _ => { }, CancellationToken.None);
        Assert.Equal((null, true), (locked.Match, locked.Cancelled));
    }
}
