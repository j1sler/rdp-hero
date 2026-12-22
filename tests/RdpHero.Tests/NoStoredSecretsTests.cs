using System.IO;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RdpHero.Models;
using RdpHero.Services;
using RdpHero.Services.Import;
using RdpHero.Services.Passbolt;
using RdpHero.ViewModels;

namespace RdpHero.Tests;

/// <summary>
/// RDP Hero's main promise: it stores no credentials. These tests put recognisable secrets through every way of signing in
/// and then search everything that was written.
/// </summary>
public sealed class NoStoredSecretsTests : IDisposable
{
    private const string Password = "MARKER-password-7391", Passphrase = "MARKER-passphrase-5527", KeyPassphrase = "MARKER-keyphrase-8846";

    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("rdphero-nosecrets-");
    private readonly DirectoryInfo _keys = Directory.CreateTempSubdirectory("rdphero-keys-");

    public void Dispose()
    {
        foreach (var dir in new[] { _dir, _keys })
            try { dir.Delete(true); } catch (IOException) { }
    }

    /// <summary>
    /// Every property that reaches config.json or an export. A new one has to be added here, by someone who checked
    /// that it holds no secret.
    /// </summary>
    [Fact]
    public void OnlyKnownPropertiesAreSaved()
    {
        string[] allowed =
        [
            "AppConfig: AcceptedRdpCertificates Accounts Connections DefaultAccountId DefaultAccountServers Passbolt PassphraseEntries RdpDefaults Terminal Ui Version",
            "ConnectionExport: Accounts Connections Format Version",
            "CredentialAccount: Domain Id Label PassboltResourceId Username",
            "FolderNode: Children Environment Id IsFavorite KindLabel Name Rdp Ssh",
            "FolderRdpSettings: AccountId Domain PassboltResourceId Port Sharing SignIn Username",
            "FolderSshSettings: AskForCredentials KeyFile KeyPassphraseResourceId PassboltResourceId Port SetsSignIn Username",
            "PassboltSettings: Email KeyImported PinnedServerKeyFingerprint ServerUrl UserId",
            "RdpConnection: AccountId AskForCredentials Domain Host Id InheritPort InheritSharing InheritSignIn IsFavorite KindLabel MultiMonitor Name " +
                "PassboltResourceId Port RedirectClipboard RedirectDrives RedirectPrinters RemoteCredentialGuard RestrictedAdmin Username",
            "RdpDefaults: MultiMonitor RedirectClipboard RedirectDrives RedirectPrinters",
            "SerialConnection: BaudRate DataBits Handshake Id IsFavorite KindLabel Name Parity PortName StopBits",
            "SshConnection: AskForCredentials Host Id InheritPort InheritSignIn IsFavorite KeyFile KeyPassphraseResourceId KindLabel Name PassboltResourceId Port Username",
            "TerminalSettings: CopyOnSelect CursorBlink FontFamily FontSize RightClickPaste Scrollback WarnBeforeMultilinePaste",
            "UiSettings: AutoLockMinutes AutoReconnect ConfirmClose LeftPanelWidth LockOnMinimize PassboltLock RecentConnections ShowRecent Theme WindowHeight WindowWidth",
        ];
        var found = new SortedDictionary<string, string>(StringComparer.Ordinal);
        void Visit(Type type)
        {
            if (type.IsGenericType) { foreach (var argument in type.GetGenericArguments()) Visit(argument); return; }
            if (type == typeof(ConnectionNode))
            {
                foreach (var node in new[] { typeof(FolderNode), typeof(RdpConnection), typeof(SshConnection), typeof(SerialConnection) }) Visit(node);
                return;
            }
            if (type.Namespace?.StartsWith("RdpHero", StringComparison.Ordinal) != true || type.IsEnum || found.ContainsKey(type.Name)) return;
            var properties = ConfigService.JsonOptions.GetTypeInfo(type).Properties.Where(p => p.Get != null).ToList(); // without [JsonIgnore]
            found[type.Name] = string.Join(' ', properties.Select(p => p.Name).Where(n => n != "$type").Order(StringComparer.Ordinal));
            foreach (var property in properties) Visit(property.PropertyType);
        }
        Visit(typeof(AppConfig));
        Visit(typeof(ConnectionExport));
        Assert.Equal(allowed, found.Select(f => $"{f.Key}: {f.Value}"));
    }

    [Fact]
    public async Task NothingWrittenHoldsAPasswordPassphraseOrKey()
    {
        using var rsa = RSA.Create(2048);
        string keyFile = Path.Combine(_keys.FullName, "id_test"), openKeyFile = Path.Combine(_keys.FullName, "id_open");
        string plainKey = rsa.ExportPkcs8PrivateKeyPem();
        File.WriteAllText(openKeyFile, plainKey);
        File.WriteAllText(keyFile, rsa.ExportEncryptedPkcs8PrivateKeyPem(KeyPassphrase,
            new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 1000)));

        var dialogs = new FakeDialogService { CredentialPassword = Password, ConfirmResponse = true, Passphrase = KeyPassphrase };
        var config = new AppConfig();
        var log = new LogService(Path.Combine(_dir.FullName, "logs"));
        var services = new AppServices(config, new ConfigService(_dir.FullName), log, dialogs);

        // Every way to sign in that takes a secret: account, ask, folder, key with a passphrase, key without.
        var account = new CredentialAccount { Username = "alice", Domain = "CORP" };
        config.Accounts.Add(account);
        var folder = new FolderNode("Servers")
        {
            Rdp = new FolderRdpSettings { SignIn = RdpSignIn.Account, AccountId = account.Id },
            Ssh = new FolderSshSettings { SetsSignIn = true, Username = "alice", KeyFile = keyFile },
        };
        var follows = new RdpConnection { Name = "srv01", Host = "srv01", InheritSignIn = true };
        var asks = new RdpConnection { Name = "srv02", Host = "srv02" };
        asks.SetSignIn(RdpSignIn.Ask);
        var keyed = new SshConnection { Name = "box", Host = "box", InheritSignIn = true };
        var open = new SshConnection { Name = "box2", Host = "box2", Username = "alice", KeyFile = openKeyFile };
        foreach (var node in new ConnectionNode[] { follows, asks, keyed, open }) folder.Children.Add(node);
        config.Connections.Add(folder);
        foreach (var rdp in new[] { follows, asks })
        {
            var signIn = await services.Login.GetRdpSignInAsync(services.Effective(rdp), _ => { }, default);
            Assert.Equal(Password, signIn!.Password.Expose());
            signIn.Password.Dispose();
            log.Info($"{LogService.Tag(rdp)}: {signIn}"); // the record's own text
        }
        foreach (var ssh in new[] { keyed, open })
        {
            using var credential = await services.Login.GetSshCredentialAsync(services.Effective(ssh), _ => { }, default);
            Assert.NotNull(credential!.Key);
            Assert.Equal(ssh == open, credential.KeyIsUnprotected);
            log.Info($"{LogService.Tag(ssh)}: {credential}");
        }
        dialogs.Passphrase = "MARKER-wrong-passphrase";
        var refused = await Assert.ThrowsAsync<RdpHero.Services.Ssh.SshKeyException>(() =>
            services.Login.GetSshCredentialAsync(services.Effective(keyed), _ => { }, default));
        log.Error("sign-in failed", refused);
        Assert.DoesNotContain("MARKER", refused.ToString());

        // Things a user might type into the wrong place.
        var vm = new MainViewModel(services) { SearchQuery = $"ssh alice:{Password}@srv09" };
        vm.SubmitSearch();
        Assert.Empty(vm.Tabs);
        Assert.Contains("password", vm.QuickText);
        Assert.DoesNotContain(Password, vm.QuickText);
        open.KeyFile = plainKey;
        Assert.Equal("", open.KeyFile); // still a key sign-in, but nothing of the text is kept

        services.SaveConfig();
        ConnectionExport.Write(config, Path.Combine(_dir.FullName, "export.json"));
        AssertNoSecrets([Password, "MARKER", KeyPassphrase, .. KeyLines(plainKey)]);

        services.LockAll();
        Assert.True(services.Credentials.IsEmpty);
    }

    /// <summary>Lists from other tools may carry a password in the address. Neither kind of import may keep it.</summary>
    [Fact]
    public void AnImportedAddressLosesItsPassword()
    {
        string own = Path.Combine(_keys.FullName, "list.json"), rdpFile = Path.Combine(_keys.FullName, "a.rdp");
        File.WriteAllText(own, $$"""
            { "Format": "rdp-hero-connections", "Version": 1, "Connections": [
                { "$type": "ssh", "Name": "s", "Host": "alice:{{Password}}@srv01" }, { "$type": "rdp", "Name": "r", "Host": "alice:{{Password}}@srv02" },
                { "$type": "ssh", "Name": "u", "Host": "ssh://bob:{{Password}}@srv03" }, { "$type": "ssh", "Name": "plain", "Host": "carol@srv04" } ] }
            """);
        File.WriteAllText(rdpFile, $"full address:s:alice:{Password}@srv05:3390");
        var config = new AppConfig();
        foreach (string file in new[] { own, rdpFile })
            foreach (bool ownList in new[] { true, false })
            {
                var source = ImportReader.ReadFiles([file]);
                ConnectionImporter.Add(config, source, source.Items, ownList);
            }
        new LogService(Path.Combine(_dir.FullName, "logs")).Info("imported");
        new ConfigService(_dir.FullName).Save(config);
        AssertNoSecrets([Password]);
        var ssh = FolderDefaults.Walk(config.Connections).Select(x => x.Node).OfType<SshConnection>().Take(3);
        Assert.Equal([("srv01", "alice"), ("srv03", "bob"), ("srv04", "carol")], ssh.Select(s => (s.Host, s.Username!)));
        Assert.Contains(FolderDefaults.Walk(config.Connections), x => x.Node is RdpConnection { Host: "srv05", Port: 3390 });
    }

    /// <summary>What the import of 0.2.0 may have left behind disappears with the next save.</summary>
    [Fact]
    public void ALeakedPasswordIsCleanedOutOfAnOldConfig()
    {
        string path = Path.Combine(_dir.FullName, "config.json");
        File.WriteAllText(path, $$"""
            { "Connections": [ { "$type": "folder", "Name": "Imported", "Children": [
                { "$type": "ssh", "Name": "s", "Host": "srv01", "Username": "alice:{{Password}}" },
                { "$type": "rdp", "Name": "r", "Host": "alice:{{Password}}@srv02" },
                { "$type": "ssh", "Name": "fine", "Host": "2001:db8::1", "Username": "CORP\\bob" } ] } ] }
            """);
        var store = new ConfigService(_dir.FullName);
        var config = store.Load();
        store.Save(config);
        Assert.DoesNotContain("MARKER", File.ReadAllText(path));
        var nodes = FolderDefaults.Walk(config.Connections).Select(x => x.Node).ToList();
        Assert.Equal(("srv01", "alice"), (((SshConnection)nodes[0]).Host, ((SshConnection)nodes[0]).Username));
        Assert.Equal("srv02", ((RdpConnection)nodes[1]).Host);
        Assert.Equal(("2001:db8::1", @"CORP\bob"), (((SshConnection)nodes[2]).Host, ((SshConnection)nodes[2]).Username));
    }

    /// <summary>Passbolt: passphrase, tokens, fetched password and the organisation's metadata key.</summary>
    [Fact]
    public async Task NothingFromPassboltIsWritten()
    {
        var server = new MockPassbolt { RequireMatchingUserId = false, SecretPayload = $$"""{"username":"alice","password":"{{Password}}"}""" };
        var config = new AppConfig
        {
            Passbolt = new() { ServerUrl = MockPassbolt.ExpectedDomain, UserId = SharedMetadata.UserId, KeyImported = true },
        };
        var store = new DpapiKeyStore(Path.Combine(_dir.FullName, "passbolt"));
        using (var key = new SecretValue(TestKeys.User.SecretArmored)) store.Save(key);
        var log = new LogService(Path.Combine(_dir.FullName, "logs"));
        using var session = new PassboltSession(config, log, store, new FakeDialogService { ConfirmResponse = true, Passphrase = TestKeys.UserPassphrase },
            new PassboltClient(config.Passbolt, SharedMetadata.Handler(server)));
        await session.UnlockAsync();
        Assert.Contains((await session.ListEntriesAsync()).Entries, e => e.Name == "Shared switch");
        using (var credential = await session.GetCredentialAsync(SharedMetadata.EntryId)) Assert.Equal(Password, credential.Password.Expose());
        new ConfigService(_dir.FullName).Save(config);

        AssertNoSecrets([Password, TestKeys.UserPassphrase, server.AccessToken, server.RefreshToken,
            .. KeyLines(SharedMetadata.PlainMetadataKey), .. KeyLines(TestKeys.User.SecretArmored)]);
        Assert.False(File.ReadAllBytes(store.KeyFilePath).AsSpan().IndexOf("PGP SECRET KEY"u8) >= 0);
    }

    /// <summary>All secrets live in SecretValue or a library key object: no field of a saved type or a view model is one.</summary>
    [Fact]
    public void SavedTypesHoldNoSecretFields()
    {
        foreach (var type in typeof(AppConfig).Assembly.GetTypes().Where(t => t.Namespace == typeof(AppConfig).Namespace))
            foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public))
            {
                Assert.NotEqual(typeof(SecretValue), field.FieldType);
                Assert.NotEqual(typeof(byte[]), field.FieldType);
                Assert.DoesNotContain("passw", field.Name, StringComparison.OrdinalIgnoreCase);
                // These hold ids of Passbolt entries.
                if (field.Name is not ("_keyPassphraseResourceId" or "_passphraseEntries"))
                    Assert.DoesNotContain("passphrase", field.Name, StringComparison.OrdinalIgnoreCase);
            }
    }

    private static IEnumerable<string> KeyLines(string pem) =>
        pem.Split('\n', StringSplitOptions.TrimEntries).Where(l => l.Length >= 60 && !l.StartsWith("--", StringComparison.Ordinal)).Take(20);

    /// <summary>Looks for each secret as UTF-8, UTF-16 and base64 in every file below RDP Hero's folder.</summary>
    private void AssertNoSecrets(string[] secrets)
    {
        var files = _dir.GetFiles("*", SearchOption.AllDirectories);
        Assert.Contains(files, f => f.Name == "config.json");
        Assert.Contains(files, f => f.Extension == ".log");
        foreach (var file in files)
        {
            byte[] content = File.ReadAllBytes(file.FullName);
            foreach (string secret in secrets)
                foreach (byte[] form in new[] { Encoding.UTF8.GetBytes(secret), Encoding.Unicode.GetBytes(secret),
                             Encoding.UTF8.GetBytes(Convert.ToBase64String(Encoding.UTF8.GetBytes(secret)).TrimEnd('=')[..^1]) })
                    Assert.False(content.AsSpan().IndexOf(form) >= 0, $"{file.Name} holds a secret");
        }
    }
}

/// <summary>A Passbolt v5 with one entry whose metadata is encrypted with the organisation's shared key.</summary>
internal static class SharedMetadata
{
    public const string UserId = "00000000-0000-4000-8000-000000000001", KeyId = "99999999-0000-4000-8000-000000000001",
        EntryId = "66666666-6666-6666-6666-666666666666";

    // Any key pair will do as the shared one. Passbolt gives its private half an empty passphrase.
    private static readonly Lazy<(string Secret, TestKeys.KeyRing Ring)> Shared = new(() =>
    {
        var ring = TestKeys.Generate("Metadata <metadata@rdphero.test>", "");
        return (ring.SecretArmored, ring);
    });

    public static string PlainMetadataKey => Shared.Value.Secret;

    public static string Fingerprint => Shared.Value.Ring.Fingerprint;

    public static string EncryptFor(TestKeys.KeyRing ring, object value) => PgpHelper.ToArmor(
        PgpHelper.Encrypt(JsonSerializer.Serialize(value), PgpHelper.FindEncryptionKeys(ring.PublicRing)), "PGP MESSAGE");

    public static object Entry(string id = EntryId, string keyId = KeyId) => new
    {
        id, metadata_key_type = "shared_key", metadata_key_id = keyId,
        metadata = EncryptFor(Shared.Value.Ring, new { name = "Shared switch", username = "netadmin", uris = new[] { "ssh://10.0.0.9" } }),
    };

    public static object Key(string? domain = null, string? fingerprint = null, string? listedFingerprint = null, string type = "PASSBOLT_METADATA_PRIVATE_KEY",
        string userId = UserId) => new
    {
        id = KeyId, fingerprint = listedFingerprint ?? Fingerprint, armored_key = Shared.Value.Ring.PublicArmored,
        metadata_private_keys = new object[]
        {
            new { id = Guid.NewGuid().ToString(), user_id = (string?)null, data = "-----BEGIN PGP MESSAGE-----" }, // the server's own copy
            new
            {
                id = Guid.NewGuid().ToString(), user_id = userId, metadata_key_id = KeyId,
                data = EncryptFor(TestKeys.User, new
                {
                    object_type = type, domain = domain ?? MockPassbolt.ExpectedDomain, fingerprint = fingerprint ?? Fingerprint,
                    armored_key = PlainMetadataKey, passphrase = "",
                }),
            },
        },
    };

    public static MockHttpHandler Handler(MockPassbolt server, Func<object>? key = null, Func<object[]>? entries = null)
    {
        var handler = server.CreateHandler();
        var rest = handler.Responder!;
        handler.Responder = (request, body) => request.RequestUri!.AbsolutePath switch
        {
            "/resources.json" => Task.FromResult(MockHttpHandler.Json(HttpStatusCode.OK, new { body = entries?.Invoke() ?? [Entry()] })),
            "/metadata/keys.json" => Task.FromResult(MockHttpHandler.Json(HttpStatusCode.OK, new { body = new[] { key?.Invoke() ?? Key() } })),
            $"/resources/{EntryId}.json" => Task.FromResult(MockHttpHandler.Json(HttpStatusCode.OK, new { body = Entry() })),
            _ => rest(request, body),
        };
        return handler;
    }
}

public sealed class SharedMetadataTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("rdphero-shared-");
    private readonly MockPassbolt _server = new() { RequireMatchingUserId = false, SecretPayload = """{"password":"pw"}""" };
    private MockHttpHandler _handler = null!;

    public void Dispose()
    {
        try { _dir.Delete(true); } catch (IOException) { }
    }

    private async Task<PassboltSession> Unlock(Func<object>? key = null, Func<object[]>? entries = null)
    {
        var config = new AppConfig { Passbolt = new() { ServerUrl = MockPassbolt.ExpectedDomain + "/", UserId = SharedMetadata.UserId, KeyImported = true } };
        var store = new DpapiKeyStore(_dir.FullName);
        using (var material = new SecretValue(TestKeys.User.SecretArmored)) store.Save(material);
        _handler = SharedMetadata.Handler(_server, key, entries);
        var session = new PassboltSession(config, new LogService(_dir.FullName), store,
            new FakeDialogService { ConfirmResponse = true, Passphrase = TestKeys.UserPassphrase }, new PassboltClient(config.Passbolt, _handler));
        await session.UnlockAsync();
        return session;
    }

    private int KeyRequests => _handler.Requests.Count(r => r.RequestUri!.AbsolutePath == "/metadata/keys.json");

    [Fact]
    public async Task SharedEntriesMatchAndKeysAreFetchedOncePerUnlock()
    {
        using var session = await Unlock();
        for (int i = 0; i < 2; i++)
        {
            var search = await session.SearchAsync("10.0.0.9", null, "ssh", 22);
            Assert.Equal(("Shared switch", "netadmin", 0), (search.Best.Single().Name, search.Best.Single().Username, search.UnreadableCount));
            Assert.True(search.Best.Single().Confident);
        }
        using (var credential = await session.GetCredentialAsync(SharedMetadata.EntryId)) // no username in the secret: taken from the metadata
            Assert.Equal(("netadmin", "pw"), (credential.Username, credential.Password.Expose()));
        Assert.Equal(1, KeyRequests);

        session.Lock();
        await session.UnlockAsync();
        await session.ListEntriesAsync();
        Assert.Equal(2, KeyRequests); // the lock forgot them
    }

    [Fact]
    public async Task AKeyThatDoesNotFitIsNotUsed()
    {
        foreach (var key in new Func<object>[]
                 {
                     () => SharedMetadata.Key(domain: "https://other.test"),
                     () => SharedMetadata.Key(fingerprint: new string('a', 40)),
                     () => SharedMetadata.Key(listedFingerprint: new string('a', 40)),
                     () => SharedMetadata.Key(type: "SOMETHING_ELSE"),
                     () => SharedMetadata.Key(userId: Guid.NewGuid().ToString()), // a colleague's copy
                 })
        {
            using var session = await Unlock(key);
            var listing = await session.ListEntriesAsync();
            Assert.Equal((0, 1), (listing.Entries.Count, listing.UnreadableCount));
            await Assert.ThrowsAsync<PassboltException>(() => session.GetCredentialAsync(SharedMetadata.EntryId));
        }
    }

    [Fact]
    public async Task AnUnknownKeyLeavesTheOtherEntriesReadable()
    {
        using var session = await Unlock(entries: () =>
            [SharedMetadata.Entry(), SharedMetadata.Entry("77777777-7777-7777-7777-777777777777", keyId: "not-listed")]);
        for (int i = 0; i < 3; i++)
        {
            var listing = await session.ListEntriesAsync();
            Assert.Equal((1, 1), (listing.Entries.Count, listing.UnreadableCount));
        }
        Assert.Equal(1, KeyRequests);
    }
}
