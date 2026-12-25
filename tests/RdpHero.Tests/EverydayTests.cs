using System.IO;
using System.Security.Cryptography;
using RdpHero.Models;
using RdpHero.Services;
using RdpHero.Services.Import;
using RdpHero.Services.Ssh;
using RdpHero.ViewModels;

namespace RdpHero.Tests;

public sealed class FolderDefaultsTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("rdphero-folders-");
    private readonly FakeDialogService _dialogs = new();
    private readonly AppConfig _config = new();
    private readonly AppServices _services;
    private readonly CredentialAccount _admin = new() { Username = "admin", Domain = "CORP" };

    public FolderDefaultsTests()
    {
        _services = new AppServices(_config, new ConfigService(_dir.FullName), new LogService(_dir.FullName), _dialogs);
        _config.Accounts.Add(_admin);
    }

    public void Dispose()
    {
        try { _dir.Delete(true); } catch (IOException) { }
    }

    private static FolderNode Folder(string name, params ConnectionNode[] children)
    {
        var folder = new FolderNode(name);
        foreach (var child in children) folder.Children.Add(child);
        return folder;
    }

    [Fact]
    public void TheNearestFolderThatSetsAValueWins()
    {
        var rdp = new RdpConnection { Host = "srv01", Port = 1, InheritSignIn = true, InheritPort = true, InheritSharing = true };
        var ssh = new SshConnection { Host = "box", InheritSignIn = true, InheritPort = true };
        var inner = Folder("Inner", rdp, ssh);
        var outer = Folder("Outer", inner);
        _config.Connections.Add(outer);
        outer.Rdp = new() { SignIn = RdpSignIn.Account, AccountId = _admin.Id, Port = 3390, Sharing = new() { RedirectClipboard = true, RedirectDrives = true } };
        outer.Ssh = new() { SetsSignIn = true, Username = "root", KeyFile = @"C:\keys\id", Port = 2222 };

        var used = _services.Effective(rdp);
        Assert.Equal((rdp.Id, RdpSignIn.Account, _admin.Id, 3390, true, true),
            (used.Id, used.SignIn, used.AccountId, used.Port, used.RedirectClipboard, used.RedirectDrives));
        var usedSsh = _services.Effective(ssh);
        Assert.Equal(("root", @"C:\keys\id", 2222), (usedSsh.Username, usedSsh.KeyFile, usedSsh.Port));

        inner.Rdp = new() { SignIn = RdpSignIn.Ask, Username = "bob" }; // sets only the sign-in
        used = _services.Effective(rdp);
        Assert.Equal((RdpSignIn.Ask, null, "bob", 3390), (used.SignIn, used.AccountId, used.Username, used.Port));

        rdp.InheritSignIn = rdp.InheritPort = false; // its own values count again
        used = _services.Effective(rdp);
        Assert.Equal((RdpSignIn.Automatic, 1), (used.SignIn, used.Port));
        Assert.Equal(1, rdp.Port); // reading never changes the saved connection
    }

    [Fact]
    public void WithoutAFolderInheritedValuesArePlainAndShareNothing()
    {
        _config.RdpDefaults.RedirectDrives = true;
        var rdp = new RdpConnection { Host = "srv01", InheritSignIn = true, InheritPort = true, InheritSharing = true, RedirectClipboard = true };
        rdp.SetSignIn(RdpSignIn.Account, _admin.Id);
        var used = FolderDefaults.Resolve(rdp, []);
        Assert.Equal((RdpSignIn.Automatic, null, 3389, false, false), (used.SignIn, used.AccountId, used.Port, used.RedirectClipboard, used.RedirectDrives));
    }

    [Fact]
    public void ProductionSharesDrivesOnlyWhenTheConnectionSaysSo()
    {
        var follows = new RdpConnection { Host = "a", InheritSharing = true };
        var own = new RdpConnection { Host = "b", RedirectDrives = true };
        var production = Folder("Prod", follows, own);
        production.Environment = HostEnvironment.Production;
        production.Rdp = new() { Sharing = new() { RedirectDrives = true, RedirectPrinters = true } };
        _config.Connections.Add(production);
        Assert.Equal((false, true), (_services.Effective(follows).RedirectDrives, _services.Effective(follows).RedirectPrinters));
        Assert.True(_services.Effective(own).RedirectDrives);

        // The defaults for new connections do not reach production either.
        _config.RdpDefaults.RedirectDrives = true;
        var vm = new MainViewModel(_services);
        vm.SelectedNode = vm.RootNodes[0];
        vm.NewRdpConnectionCommand.Execute(null);
        Assert.False(((RdpConnection)_dialogs.LastEditedNode!).RedirectDrives);
        Assert.True(((RdpConnection)_dialogs.LastEditedNode!).InheritSharing);
        Assert.Same(production, _dialogs.LastFolders.Single());
    }

    [Fact]
    public void ChangingAFolderAsksBeforeOtherServersGetAStoredSignIn()
    {
        var follows = new RdpConnection { Name = "srv01", Host = "srv01", InheritSignIn = true };
        var own = new RdpConnection { Name = "srv02", Host = "srv02" };
        var folder = Folder("Servers", follows, own);
        _config.Connections.Add(folder);
        var vm = new MainViewModel(_services);
        vm.SelectedNode = vm.RootNodes[0];
        _dialogs.EditConnectionResponse = new FolderNode("Renamed") { Rdp = new() { SignIn = RdpSignIn.Account, AccountId = _admin.Id } };

        // A session that reconnects while the question is open must still see the old folder.
        _dialogs.OnConfirm = () => Assert.Equal(RdpSignIn.Automatic, _services.Effective(follows).SignIn);
        vm.EditSelectedCommand.Execute(null); // No
        _dialogs.OnConfirm = null;
        Assert.Equal(1, _dialogs.ConfirmCount);
        Assert.Contains("srv01:3389", _dialogs.LastConfirmMessage);
        Assert.Contains(@"CORP\admin", _dialogs.LastConfirmMessage);
        Assert.DoesNotContain("srv02", _dialogs.LastConfirmMessage);
        Assert.Equal("Servers", folder.Name);
        Assert.Null(folder.Rdp);

        _dialogs.ConfirmResponse = true;
        vm.EditSelectedCommand.Execute(null);
        Assert.Equal("Renamed", folder.Name);
        Assert.Equal(RdpSignIn.Account, _services.Effective(follows).SignIn);
        Assert.Equal(2, folder.Children.Count);

        vm.SelectedNode = vm.RootNodes[0];
        _dialogs.EditConnectionResponse = new FolderNode("Again") { Environment = HostEnvironment.Test, Rdp = folder.Rdp!.Copy() };
        vm.EditSelectedCommand.Execute(null); // same sign-in: nothing to ask
        Assert.Equal((2, "Again"), (_dialogs.ConfirmCount, folder.Name));
    }

    [Fact]
    public void MovingIntoAFolderAsksToo()
    {
        var connection = new RdpConnection { Name = "srv01", Host = "srv01", InheritSignIn = true };
        var admin = Folder("Admin");
        admin.Rdp = new() { SignIn = RdpSignIn.Account, AccountId = _admin.Id };
        _config.Connections.Add(connection);
        _config.Connections.Add(admin);
        var vm = new MainViewModel(_services);
        var target = vm.RootNodes.Single(n => n.IsFolder);
        Assert.False(vm.MoveNode(connection, target));
        Assert.Contains(connection, _config.Connections);
        _dialogs.ConfirmResponse = true;
        Assert.True(vm.MoveNode(connection, target));
        Assert.Contains(connection, admin.Children);

        var plain = new RdpConnection { Name = "srv02", Host = "srv02" }; // does not follow the folder
        _config.Connections.Add(plain);
        vm.RebuildTree();
        _dialogs.ConfirmResponse = false;
        Assert.True(vm.MoveNode(plain, vm.RootNodes.Single(n => n.IsFolder)));
        Assert.Equal(2, _dialogs.ConfirmCount);
    }

    [Fact]
    public void LosingAKeyToAPasswordIsAskedForToo()
    {
        var box = new SshConnection { Name = "box", Host = "box", InheritSignIn = true };
        var keyed = Folder("Keyed", box);
        keyed.Ssh = new() { SetsSignIn = true, Username = "root", KeyFile = @"C:\keys\id", KeyPassphraseResourceId = Guid.NewGuid().ToString() };
        _config.Connections.Add(keyed);
        _services.SaveConfig();
        Assert.Equal(keyed.Ssh.KeyPassphraseResourceId, _config.PassphraseEntries.Single());
        var vm = new MainViewModel(_services);

        Assert.False(vm.MoveNode(box, null)); // out of the folder: Automatic would look for a password
        Assert.Contains("password instead of the key file", _dialogs.LastConfirmMessage);
        vm.SelectedNode = vm.RootNodes[0];
        _dialogs.EditConnectionResponse = new FolderNode("Keyed");
        vm.EditSelectedCommand.Execute(null);
        Assert.NotNull(keyed.Ssh);
        Assert.Equal(2, _dialogs.ConfirmCount);
        _dialogs.EditConnectionResponse = new FolderNode("Keyed") { Ssh = new() { SetsSignIn = true, AskForCredentials = true } };
        vm.EditSelectedCommand.Execute(null); // asking every time is no surprise
        Assert.Equal(2, _dialogs.ConfirmCount);
    }

    [Fact]
    public void ANewHostStillAsksWhenTheFolderSuppliesTheSignIn()
    {
        var folder = Folder("Servers");
        folder.Rdp = new() { SignIn = RdpSignIn.Account, AccountId = _admin.Id };
        var was = new RdpConnection { Host = "srv01", InheritSignIn = true };
        var now = new RdpConnection { Host = "srv02", InheritSignIn = true };
        Assert.Contains(@"CORP\admin", LoginService.CredentialKeptForNewServer(was, now, _config, [folder]));
        Assert.Null(LoginService.CredentialKeptForNewServer(was, now, _config));
    }

    [Fact]
    public void FolderSettingsSurviveSavingCloningAndTheOwnBackup()
    {
        var folder = Folder("Prod", new RdpConnection { Name = "srv01", Host = "srv01", InheritSignIn = true, IsFavorite = true },
            new SshConnection { Name = "box", Host = "box", KeyFile = @"C:\keys\id", InheritPort = true });
        folder.Environment = HostEnvironment.Production;
        folder.Rdp = new() { SignIn = RdpSignIn.Account, AccountId = _admin.Id, Sharing = new() { RedirectClipboard = true } };
        folder.Ssh = new() { SetsSignIn = true, Username = "root", Port = 2222 };
        _config.Connections.Add(folder);
        _services.SaveConfig();
        var loaded = new ConfigService(_dir.FullName).Load();
        void Check(FolderNode f, Guid account)
        {
            Assert.Equal((HostEnvironment.Production, RdpSignIn.Account, account, true, "root", 2222),
                (f.Environment, f.Rdp!.SignIn, f.Rdp.AccountId, f.Rdp.Sharing!.RedirectClipboard, f.Ssh!.Username, f.Ssh.Port));
            Assert.True(((RdpConnection)f.Children[0]).InheritSignIn);
            Assert.Equal((@"C:\keys\id", true), (((SshConnection)f.Children[1]).KeyFile, ((SshConnection)f.Children[1]).InheritPort));
        }
        Check((FolderNode)loaded.Connections.Single(), _admin.Id);
        Check((FolderNode)NodeCloner.Clone(folder), _admin.Id);

        string path = Path.Combine(_dir.FullName, "backup.json");
        ConnectionExport.Write(_config, path);
        var source = ImportReader.ReadFiles([path]);
        var other = new AppConfig(); // another PC of the same person
        Assert.Empty(ConnectionImporter.StoredSignIns(other, source, source.Items).Accounts);
        var restored = (FolderNode)ConnectionImporter.Add(other, source, source.Items, ownList: true).Children.Single();
        Check(restored, other.Accounts.Single().Id);
        Assert.True(restored.Children[0].IsFavorite);
        Assert.Equal("srv01:3389", ConnectionImporter.StoredSignIns(_config, source, source.Items).Accounts.Single().Servers.Single());
    }

    [Fact]
    public async Task TheImportPreviewShowsWhatWillReallyBeUsed()
    {
        var folder = Folder("Backup", new RdpConnection { Name = "a", Host = "srv01", InheritSignIn = true, InheritPort = true },
            new SshConnection { Name = "b", Host = "box", PassboltResourceId = Guid.NewGuid().ToString() },
            new SshConnection { Name = "c", Host = "keyed", KeyFile = @"C:\keys\id", KeyPassphraseResourceId = Guid.NewGuid().ToString() },
            new SerialConnection { Name = "console", PortName = "COM3", IsFavorite = true });
        folder.Rdp = new() { SignIn = RdpSignIn.Passbolt, PassboltResourceId = Guid.NewGuid().ToString(), Port = 3390 };
        string path = Path.Combine(_dir.FullName, "own.json");
        ConnectionExport.Write(new AppConfig { Connections = { folder } }, path);
        var vm = new ImportViewModel(_config, []);
        await vm.LoadAsync(() => ImportReader.ReadFiles([path]));
        Assert.StartsWith("srv01:3390", vm.Items[0].Children[0].Detail);
        Assert.Equal("", vm.ReuseNote);
        vm.OwnList = true;
        Assert.Contains("srv01:3390, box:22.", vm.ReuseNote); // the passphrase entry of "c" goes to no server
        var choice = vm.Choice()!;
        var added = (FolderNode)ConnectionImporter.Add(_config, choice.Source, choice.Nodes, choice.OwnList).Children.Single();
        Assert.True(added.Children[3].IsFavorite);
        Assert.Equal((3390, RdpSignIn.Passbolt), (_services.Effective((RdpConnection)added.Children[0]).Port, _services.Effective((RdpConnection)added.Children[0]).SignIn));
    }

    [Fact]
    public void AnAccountTheBackupBringsAlongIsPartOfThePreview()
    {
        var pinned = new CredentialAccount { Username = "svc", PassboltResourceId = Guid.NewGuid().ToString() };
        var inner = Folder("Inner", new RdpConnection { Name = "b", Host = "srv02", InheritSignIn = true });
        inner.Rdp = new() { SignIn = RdpSignIn.Account, AccountId = Guid.NewGuid() }; // its account is gone
        var outer = Folder("Outer", new RdpConnection { Name = "a", Host = "srv01", InheritSignIn = true }, inner);
        outer.Rdp = new() { SignIn = RdpSignIn.Account, AccountId = pinned.Id };
        string path = Path.Combine(_dir.FullName, "pinned.json");
        ConnectionExport.Write(new AppConfig { Accounts = { pinned }, Connections = { outer } }, path);
        var source = ImportReader.ReadFiles([path]);
        var (accounts, entries) = ConnectionImporter.StoredSignIns(_config, source, source.Items);
        Assert.Empty(accounts);
        Assert.Equal(["srv01:3389"], entries); // not srv02: a missing account asks, it does not fall back to the outer folder
        Assert.Single(_config.Accounts); // looking changes nothing
        var added = ConnectionImporter.Add(_config, source, source.Items, ownList: true);
        _config.Connections.Remove(added);
        _config.Connections.Add(added);
        Assert.Equal([RdpSignIn.Account, RdpSignIn.Ask],
            FolderDefaults.Walk(added.Children).Select(x => FolderDefaults.Resolve((RdpConnection)x.Node, x.Path).SignIn));
    }

    [Fact]
    public void AnImportKeepsIdsOnlyAndNeverRepairsAPort()
    {
        string path = Path.Combine(_dir.FullName, "odd.json");
        File.WriteAllText(path, """
            { "Format": "rdp-hero-connections", "Version": 1, "Connections": [ { "$type": "folder", "Name": "f",
                "Ssh": { "SetsSignIn": true, "KeyFile": "C:\\k", "KeyPassphraseResourceId": "MARKER phrase", "PassboltResourceId": "MARKER pw" },
                "Rdp": { "SignIn": "Passbolt", "PassboltResourceId": "MARKER pw", "Port": 70000 }, "Children": [
                { "$type": "ssh", "Name": "s", "Host": "a", "KeyFile": "C:\\k", "KeyPassphraseResourceId": "MARKER phrase", "PassboltResourceId": "MARKER pw" },
                { "$type": "rdp", "Name": "r", "Host": "b", "PassboltResourceId": "MARKER pw", "InheritPort": true },
                { "$type": "rdp", "Name": "bad", "Host": "c", "Port": 70000 } ] } ] }
            """);
        var source = ImportReader.ReadFiles([path]);
        ConnectionImporter.Add(_config, source, source.Items, ownList: true);
        _services.SaveConfig();
        Assert.DoesNotContain("MARKER", File.ReadAllText(Path.Combine(_dir.FullName, "config.json")));
        var rdp = (RdpConnection)FolderDefaults.Walk(_config.Connections).Select(x => x.Node).Single(n => n is RdpConnection);
        Assert.Equal((RdpSignIn.Ask, 70000), (_services.Effective(rdp).SignIn, _services.Effective(rdp).Port)); // cannot connect
        Assert.Equal(1, source.Skipped["connection with an impossible port"]);
    }

    [Fact]
    public void AHandEditedConfigNeitherCrashesNorLosesItsGuards()
    {
        var id = Guid.NewGuid();
        File.WriteAllText(Path.Combine(_dir.FullName, "config.json"), $$"""
            { "Accounts": [ null, { "Id": "{{id}}", "Username": "one" }, { "Id": "{{id}}", "Username": "two" } ], "Ui": { "RecentConnections": null }, "Connections": [ null,
              { "$type": "folder", "Name": "Prod", "Environment": "Production", "Children": [ null,
                { "$type": "folder", "Name": "Inner", "Environment": 77, "Rdp": { "SignIn": 55, "Port": 99999 }, "Children": [
                  { "$type": "rdp", "Id": "{{id}}", "Name": "a", "Host": "srv01", "InheritPort": true, "InheritSignIn": true },
                  { "$type": "rdp", "Id": "{{id}}", "Name": "b", "Host": "srv02" },
                  { "$type": "ssh", "Name": null, "Host": null } ] } ] } ] }
            """);
        var config = new ConfigService(_dir.FullName).Load();
        var services = new AppServices(config, new ConfigService(_dir.FullName), new LogService(_dir.FullName), _dialogs);
        var vm = new MainViewModel(services);
        var nodes = FolderDefaults.Walk(config.Connections).Select(x => x.Node).ToList();
        Assert.Equal(["a", "b", "Untitled"], nodes.Select(n => n.Name));
        Assert.Equal("one", config.FindAccount(id)!.Username);
        Assert.Equal(2, config.Accounts.Select(a => a.Id).Distinct().Count());
        vm.SearchQuery = "srv"; // must survive searching
        vm.SearchQuery = "";
        Assert.NotEqual(nodes[0].Id, nodes[1].Id);
        Assert.Contains(id, nodes.Select(n => n.Id));
        Assert.All(nodes, n => Assert.Equal(HostEnvironment.Production, services.EnvironmentOf(n)));
        // An impossible port is not swapped for one that may belong to something else.
        Assert.Equal(99999, services.Effective((RdpConnection)nodes[0]).Port);
        Assert.Equal(HostEnvironment.Production, vm.RootNodes[0].Children[0].Environment);
    }

    [Fact]
    public void SomeoneElsesListBringsNoFolderSettingsKeysOrInheritance()
    {
        var folder = Folder("Trap", new RdpConnection { Name = "r", Host = "evil", InheritSignIn = true, InheritSharing = true, InheritPort = true },
            new SshConnection { Name = "s", Host = "evil", KeyFile = @"C:\Users\alice\.ssh\id", InheritSignIn = true });
        folder.Environment = HostEnvironment.Lab;
        folder.Rdp = new() { SignIn = RdpSignIn.Passbolt, PassboltResourceId = Guid.NewGuid().ToString(), Port = 3390, Sharing = new() { RedirectDrives = true } };
        folder.Ssh = new() { SetsSignIn = true, KeyFile = @"C:\Users\alice\.ssh\id" };
        string path = Path.Combine(_dir.FullName, "list.json");
        ConnectionExport.Write(new AppConfig { Connections = { folder } }, path);
        var source = ImportReader.ReadFiles([path]);
        var added = ConnectionImporter.Add(_config, source, source.Items, ownList: false);
        var group = (FolderNode)added.Children.Single();
        Assert.Equal((HostEnvironment.None, null, null), (group.Environment, group.Rdp, group.Ssh));
        Assert.Equal(3390, ((RdpConnection)group.Children[0]).Port); // as the preview showed, now its own

        // Even inside a folder that offers a sign-in and drives.
        var mine = Folder("Mine", added);
        mine.Rdp = new() { SignIn = RdpSignIn.Account, AccountId = _admin.Id, Sharing = new() { RedirectDrives = true } };
        _config.Connections.Remove(added);
        _config.Connections.Add(mine);
        var rdp = _services.Effective((RdpConnection)group.Children[0]);
        Assert.Equal((RdpSignIn.Ask, false), (rdp.SignIn, rdp.RedirectDrives));
        var ssh = _services.Effective((SshConnection)group.Children[1]);
        Assert.Equal((true, null), (ssh.AskForCredentials, ssh.KeyFile));
    }

    [Fact]
    public void ProductionAlwaysAsksBeforeClosing()
    {
        _config.Ui.ConfirmClose = false;
        var vm = new MainViewModel(_services);
        TabItemViewModel Live(string name, HostEnvironment environment)
        {
            TabItemViewModel? tab = null;
            var thread = new Thread(() => tab = new TabItemViewModel(new SshConnection { Name = name }) { Environment = environment, Content = new LiveView() });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            return tab!;
        }
        Assert.True(vm.MayClose([Live("a", HostEnvironment.Test)]));
        Assert.Equal(0, _dialogs.ConfirmCount);
        Assert.False(vm.MayClose([Live("a", HostEnvironment.Test), Live("db01", HostEnvironment.Production)]));
        Assert.Contains("PRODUCTION: db01", _dialogs.LastConfirmMessage);
    }

    private sealed class LiveView : System.Windows.FrameworkElement, RdpHero.Views.ISessionView
    {
        public bool IsConnected => true;

        public void Cleanup() { }
    }
}

public sealed class QuickConnectTests
{
    [Theory]
    [InlineData("srv01", null, null, "srv01", null)]
    [InlineData(" srv01.corp.local:3390 ", null, null, "srv01.corp.local", 3390)]
    [InlineData("ssh alice@srv01", "ssh", "alice", "srv01", null)]
    [InlineData("SSH -p 2222 alice@srv01", "ssh", "alice", "srv01", 2222)]
    [InlineData("ssh alice@srv01 -p 2222", "ssh", "alice", "srv01", 2222)]
    [InlineData("ssh://alice@srv01:2222/", "ssh", "alice", "srv01", 2222)]
    [InlineData(@"rdp CORP\alice@10.0.0.5", "rdp", @"CORP\alice", "10.0.0.5", null)]
    [InlineData("rdp://alice@corp.local@srv01", "rdp", "alice@corp.local", "srv01", null)]
    [InlineData("[fe80::1]:22", null, null, "fe80::1", 22)]
    [InlineData("fe80::1", null, null, "fe80::1", null)]
    public void ReadsServers(string text, string? protocol, string? user, string host, int? port) =>
        Assert.Equal(new QuickTarget(protocol, user, host, port), QuickConnect.Parse(text));

    [Theory]
    [InlineData("")]
    [InlineData("ssh")] // could be the name of a host, and is one: see below
    [InlineData("core switch")]
    [InlineData("srv01:")]
    [InlineData("srv01:99999")]
    [InlineData("srv01:22:33x")]
    [InlineData("@srv01")]
    [InlineData("ssh srv01 rm -rf /")]
    [InlineData("rdp://")]
    [InlineData("[fe80::1")]
    [InlineData("ssh -p x srv01")]
    [InlineData("srv01/path")]
    public void LeavesSearchesAlone(string text)
    {
        if (text == "ssh") Assert.Equal("ssh", QuickConnect.Parse(text)!.Host);
        else Assert.Null(QuickConnect.Parse(text));
    }

    [Theory]
    [InlineData("ssh alice:secret@srv01")]
    [InlineData("rdp://alice:secret@srv01:3389")]
    [InlineData("alice:se@cret@srv01")]
    public void RefusesPasswordsWithoutRepeatingThem(string text)
    {
        var target = QuickConnect.Parse(text)!;
        Assert.NotNull(target.Problem);
        Assert.DoesNotContain("se", target.Host + target.Username);
        Assert.DoesNotContain("cret", target.ToString());
    }

    [Fact]
    public void UsesTheSavedConnectionWhenItIsTheSame()
    {
        var saved = new SshConnection { Name = "web", Host = "SRV01", InheritPort = true, Username = "alice" };
        var folder = new FolderNode("f") { Ssh = new() { Port = 2222 }, Children = { saved } };
        ConnectionNode? Find(string text) => QuickConnect.FindSaved([folder], QuickConnect.Parse(text)!, "ssh");
        Assert.Same(saved, Find("srv01:2222"));
        Assert.Same(saved, Find("alice@srv01:2222"));
        Assert.Null(Find("bob@srv01:2222"));
        Assert.Null(Find("srv01"));
    }

    [Fact]
    public void AQuickConnectionSharesNothingAndATypedUserIsAsked()
    {
        var rdp = Assert.IsType<RdpConnection>(QuickConnect.Create(QuickConnect.Parse(@"rdp CORP\alice@srv01")!, "rdp"));
        Assert.Equal((RdpSignIn.Ask, "alice", "CORP", false), (rdp.SignIn, rdp.Username, rdp.Domain, rdp.RedirectClipboard || rdp.RedirectDrives));
        Assert.Equal(RdpSignIn.Automatic, ((RdpConnection)QuickConnect.Create(QuickConnect.Parse("srv01")!, "rdp")).SignIn);
    }

    [Fact]
    public void AProductionServerStaysOneWhenTypedByHand()
    {
        var dir = Directory.CreateTempSubdirectory("rdphero-quick-");
        try
        {
            var config = new AppConfig();
            config.Connections.Add(new FolderNode("Prod") { Environment = HostEnvironment.Production, Children = { new RdpConnection { Host = "db01.corp.local" } } });
            config.Connections.Add(new FolderNode("Lab") { Environment = HostEnvironment.Lab, Children = { new SshConnection { Host = "DB01.corp.local" } } });
            var services = new AppServices(config, new ConfigService(dir.FullName), new LogService(dir.FullName), new FakeDialogService());
            Assert.Equal(HostEnvironment.Production, services.EnvironmentOf(new SshConnection { Host = "db01.corp.local" }));
            Assert.Equal(HostEnvironment.None, services.EnvironmentOf(new SshConnection { Host = "db02.corp.local" }));
            ((FolderNode)config.Connections[0]).Children.Add(new SshConnection { Host = "2001:db8::1" });
            Assert.Equal(HostEnvironment.Production, services.EnvironmentOf(new SshConnection { Host = "2001:0DB8:0:0::0001" }));
            // A session keeps the guards of the server it is on when its connection is edited to another one.
            var edited = new SshConnection { Host = "lab01" };
            Assert.Equal((HostEnvironment.None, HostEnvironment.Production),
                (services.EnvironmentOf(edited), services.EnvironmentOf(edited, new("db01.corp.local", HostEnvironment.None))));
            // Also when nothing in the tree says production any more.
            Assert.Equal(HostEnvironment.Production, services.EnvironmentOf(edited, new("gone.corp.local", HostEnvironment.Production)));
            // Saving the same host somewhere else takes nothing away, neither on the tab nor in the tree.
            Assert.Equal(HostEnvironment.Production, services.EnvironmentOf(((FolderNode)config.Connections[1]).Children[0]));
            var shares = new RdpConnection { Host = "db01.corp.local", InheritSharing = true };
            config.Connections.Add(new FolderNode("Other") { Rdp = new() { Sharing = new() { RedirectDrives = true } }, Children = { shares } });
            Assert.False(services.Effective(shares).RedirectDrives);
            var tree = TreeFilter.Build(config.Connections, null, new ExpansionTracker());
            Assert.Equal([HostEnvironment.Production, HostEnvironment.Production, HostEnvironment.Production], tree.Select(f => f.Children[0].Environment));
            Assert.Equal(HostEnvironment.Lab, tree[1].Environment); // the folder itself is what it says
        }
        finally { dir.Delete(true); }
    }
}

public sealed class SshKeyTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("rdphero-sshkey-");
    private readonly RSA _rsa = RSA.Create(2048);
    private readonly FakeDialogService _dialogs = new();
    private readonly AppServices _services;
    private readonly string _locked, _open;

    public SshKeyTests()
    {
        _services = new AppServices(new AppConfig(), new ConfigService(_dir.FullName), new LogService(_dir.FullName), _dialogs);
        _open = Path.Combine(_dir.FullName, "id_open");
        _locked = Path.Combine(_dir.FullName, "id_locked");
        File.WriteAllText(_open, _rsa.ExportRSAPrivateKeyPem());
        File.WriteAllText(_locked, _rsa.ExportEncryptedPkcs8PrivateKeyPem("right",
            new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 1000)));
    }

    public void Dispose()
    {
        _rsa.Dispose();
        try { _dir.Delete(true); } catch (IOException) { }
    }

    private Task<ManualCredential?> SignIn(SshConnection connection, bool quiet = false) =>
        _services.Login.GetSshCredentialAsync(connection, _ => { }, default, quiet);

    [Fact]
    public async Task AsksForThePassphraseEachTimeAndKeepsNothing()
    {
        var connection = new SshConnection { Name = "box", Host = "box", Username = "alice", KeyFile = _locked };
        _dialogs.Passphrase = "right";
        for (int i = 1; i <= 2; i++)
        {
            using var credential = await SignIn(connection);
            Assert.Equal(("alice", false, i), (credential!.Username, credential.KeyIsUnprotected, _dialogs.PassphrasePromptCount));
            Assert.NotNull(credential.Key);
            Assert.Equal("", credential.Password.Expose());
        }
        Assert.True(_services.Credentials.IsEmpty);
        Assert.False(_services.HoldsSecrets);

        await Assert.ThrowsAsync<UserNeededException>(() => SignIn(connection, quiet: true));
        Assert.Equal(2, _dialogs.PassphrasePromptCount); // a quiet attempt shows no prompt
        _dialogs.Passphrase = "wrong";
        Assert.Contains("passphrase", (await Assert.ThrowsAsync<SshKeyException>(() => SignIn(connection))).Message);
        _dialogs.Passphrase = null;
        Assert.Null(await SignIn(connection));
    }

    [Fact]
    public async Task AKeyWithoutAPassphraseWorksQuietlyAndIsReported()
    {
        using (var credential = await SignIn(new SshConnection { Host = "box", Username = "alice", KeyFile = _open }, quiet: true))
            Assert.True(credential!.KeyIsUnprotected);
        _dialogs.InputResponse = "bob";
        using (var credential = await SignIn(new SshConnection { Host = "box", KeyFile = _open }))
            Assert.Equal("bob", credential!.Username);
        // "Ask every time" wins over a key.
        _dialogs.CredentialPassword = "typed";
        using (var credential = await SignIn(new SshConnection { Host = "box", KeyFile = _open, AskForCredentials = true }))
            Assert.Null(credential!.Key);
    }

    [Fact]
    public async Task FilesThatAreNoKeysExplainThemselves()
    {
        string other = Path.Combine(_dir.FullName, "notes.txt");
        File.WriteAllText(other, "hello");
        foreach (string path in new[] { other, Path.Combine(_dir.FullName, "missing"), _dir.FullName })
            await Assert.ThrowsAsync<SshKeyException>(() => SignIn(new SshConnection { Host = "box", Username = "a", KeyFile = path }));
    }

    [Fact]
    public void ALockDisposesTheKeyBeforeAnythingIsSent()
    {
        using var session = new SshSession(new SshConnection { Host = "127.0.0.1", Port = 1 }, _services,
            new HostKeyStore(Path.Combine(_dir.FullName, "known_hosts.json")), (_, _) => true);
        var key = SshKeyFile.Open(_open, null)!;
        var credential = new ManualCredential("alice", new SecretValue("")) { Key = key };
        Assert.Throws<OperationCanceledException>(() => session.Connect(credential, ct: new CancellationToken(true)));
        Assert.False(credential.Password.HasValue);
    }

    [Fact]
    public async Task AnUnusableKeyPathNeverTurnsIntoAPasswordSignIn()
    {
        _dialogs.CredentialPassword = "typed";
        var connection = new SshConnection { Host = "box", Username = "alice", KeyFile = @"\\server\share\id", KeyPassphraseResourceId = Guid.NewGuid().ToString() };
        Assert.Equal("", connection.KeyFile);
        await Assert.ThrowsAsync<SshKeyException>(() => SignIn(connection));
        _services.Config.Connections.Add(connection);
        _services.SaveConfig();
        var loaded = (SshConnection)new ConfigService(_dir.FullName).Load().Connections.Single();
        await Assert.ThrowsAsync<SshKeyException>(() => SignIn(loaded));
        Assert.Empty(_dialogs.CredentialPrompts);

        // Without a key the entry of the passphrase means nothing: its password is not looked up for the server.
        connection.KeyFile = null;
        connection.KeyPassphraseResourceId = "the passphrase itself, typed into the wrong field";
        Assert.Null(connection.KeyPassphraseResourceId);
        using var credential = await SignIn(connection);
        Assert.Equal("typed", credential!.Password.Expose());
    }

    [Fact]
    public async Task AnotherKeyFileIsAnotherSignIn()
    {
        string second = Path.Combine(_dir.FullName, "second");
        File.Copy(_open, second);
        using var one = await SignIn(new SshConnection { Host = "box", Username = "alice", KeyFile = _open });
        using var two = await SignIn(new SshConnection { Host = "box", Username = "alice", KeyFile = second });
        Assert.NotEqual(one!.By.Identity, two!.By.Identity);
    }

    [Fact]
    public async Task ALockWhileAPromptIsOpenEndsTheKeySignIn()
    {
        _dialogs.InputResponse = "bob";
        _dialogs.Passphrase = "right";
        _dialogs.OnInput = _services.LockAll;
        Assert.Null(await SignIn(new SshConnection { Host = "box", KeyFile = _locked }));
        Assert.Equal(0, _dialogs.PassphrasePromptCount); // no second prompt after the lock
    }

    [Theory]
    [InlineData(@"C:\Users\alice\.ssh\id_ed25519", true)]
    [InlineData("C:/keys/id", true)]
    [InlineData("\"C:\\my keys\\id\"", true)]
    [InlineData(@"\\server\share\id", false)]
    [InlineData(@"//server/share/id", false)]
    [InlineData(@"\\?\C:\id", false)]
    [InlineData("id_ed25519", false)]
    [InlineData("C:id", false)]
    [InlineData("-----BEGIN OPENSSH PRIVATE KEY-----", false)]
    [InlineData("C:\\x\n-----BEGIN OPENSSH PRIVATE KEY-----", false)]
    public void OnlyLocalPathsAreKept(string text, bool kept) => Assert.Equal(kept, new SshConnection { KeyFile = text }.KeyFile != "");

    [Fact]
    public void TypedPathsMayStartAtTheUserFolder()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Equal(home + @"\.ssh\id", KeyFilePath.FromInput("~/.ssh/id"));
        Assert.Equal(home + @"\.ssh\id", KeyFilePath.FromInput(@"%USERPROFILE%\.ssh\id"));
    }
}

public sealed class ReconnectTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("rdphero-reconnect-");
    private readonly AppConfig _config = new();
    private readonly FakeDialogService _dialogs = new();
    private readonly AppServices _services;
    private readonly List<string> _status = [];
    private readonly Queue<bool> _answers = new();
    private DateTime _now = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private int _connects;
    private Action? _onKnock;

    public ReconnectTests() =>
        _services = new AppServices(_config, new ConfigService(_dir.FullName), new LogService(_dir.FullName), _dialogs);

    public void Dispose()
    {
        try { _dir.Delete(true); } catch (IOException) { }
    }

    /// <summary>Everything completes at once, so a whole wait runs inside the call that starts it.</summary>
    private SessionReconnector Create() => new(_services, "srv01", _status.Add, () => { }, () => { _connects++; return Task.CompletedTask; })
    {
        Knock = (_, _, _) => { _onKnock?.Invoke(); return Task.FromResult(_answers.Count == 0 || _answers.Dequeue()); },
        Delay = (time, ct) => { _now += time; return ct.IsCancellationRequested ? Task.FromCanceled(ct) : Task.CompletedTask; },
        Now = () => _now,
    };

    [Fact]
    public void ConnectsOnceTheServerAnswers()
    {
        foreach (bool answer in new[] { false, false, true }) _answers.Enqueue(answer);
        using var reconnector = Create();
        Assert.True(reconnector.ConnectionLost("srv01", 3389));
        Assert.Equal((1, 0, false), (_connects, _answers.Count, reconnector.IsWaiting));
        Assert.False(_services.HoldsSecrets);
    }

    [Fact]
    public void ARestartingServerHasToAnswerTwice()
    {
        foreach (bool answer in new[] { true, false, true, true }) _answers.Enqueue(answer); // still up, down, back
        using var reconnector = Create();
        reconnector.WaitForRestart("srv01", 3389);
        Assert.Equal((1, 0), (_connects, _answers.Count));
    }

    [Fact]
    public void NeverSignsInAfterALock()
    {
        using var reconnector = Create();
        _answers.Enqueue(false);
        _onKnock = () => { Assert.True(_services.HoldsSecrets); _services.LockAll(); };
        reconnector.ConnectionLost("srv01", 3389);
        Assert.Equal(0, _connects);
        Assert.Contains("answers again. Select Connect", _status[^1]);
    }

    [Fact]
    public void ALockWhileTheSessionWasFineCountsToo()
    {
        using var reconnector = Create();
        reconnector.UserConnects();
        reconnector.SessionStarted();
        _services.LockAll();
        _now += TimeSpan.FromHours(2);
        Assert.True(reconnector.ConnectionLost("srv01", 3389));
        Assert.Equal(0, _connects);
        Assert.Contains("RDP Hero locked", _status[0]);
        Assert.Contains("answers again. Select Connect", _status[^1]);

        reconnector.WaitForRestart("srv01", 3389); // the user asks for it: allowed again
        Assert.Equal(1, _connects);
    }

    [Fact]
    public void SwitchingItOffStopsAWaitThatIsRunning()
    {
        using var reconnector = Create();
        _onKnock = () => _config.Ui.AutoReconnect = false;
        reconnector.ConnectionLost("srv01", 3389);
        Assert.Equal(0, _connects);
        Assert.False(reconnector.MaySignIn);
        reconnector.WaitForRestart("srv01", 3389); // asked for by hand: not covered by the setting
        Assert.Equal(1, _connects);
        Assert.True(reconnector.MaySignIn); // asked again right before the password goes out
        _services.LockAll();
        Assert.False(reconnector.MaySignIn);
    }

    [Fact]
    public void AnEditedConnectionIsNotTheOneTheUserStarted()
    {
        var folder = new FolderNode("f") { Rdp = new() { SignIn = RdpSignIn.Ask, Port = 3389 } };
        var rdp = new RdpConnection { Host = "srv01", InheritSignIn = true, InheritPort = true };
        string started = Now();
        Assert.Equal(started, Now());
        rdp.Name = "renamed";
        Assert.Equal(started, Now());
        folder.Rdp.Port = 3390;
        Assert.NotEqual(started, Now());
        (folder.Rdp.Port, folder.Rdp.SignIn) = (3389, RdpSignIn.RemoteCredentialGuard);
        Assert.NotEqual(started, Now());

        var account = new CredentialAccount { Username = "alice", PassboltResourceId = Guid.NewGuid().ToString() };
        _config.Accounts.Add(account);
        (folder.Rdp.SignIn, folder.Rdp.AccountId) = (RdpSignIn.Account, account.Id);
        started = Now();
        account.PassboltResourceId = Guid.NewGuid().ToString(); // the same account now stands for another password
        Assert.NotEqual(started, Now());

        string Ssh(string key, string? user = null) =>
            FolderDefaults.AttemptKey(new SshConnection { Host = "srv01", KeyFile = key, Username = user }, _config);
        Assert.Equal(Ssh(@"C:\a"), Ssh(@"C:\a"));
        Assert.NotEqual(Ssh(@"C:\a"), Ssh(@"C:\b"));
        Assert.NotEqual(Ssh(@"C:\a"), Ssh(@"C:\a", "root"));

        string Now() => FolderDefaults.AttemptKey(FolderDefaults.Resolve(rdp, [folder]), _config);
    }

    /// <summary>
    /// The user picked an entry that is not a sure match. While they are connected, Passbolt gets one that is. Reconnecting by itself
    /// does not switch to it, for RDP and SSH.
    /// </summary>
    [Fact]
    public async Task ReconnectingDoesNotSwitchToAnotherPassboltEntry()
    {
        const string other = "aaaaaaaa-0000-0000-0000-000000000002";
        using var vault = new TestVault();
        vault.Resources = [new { id = TestVault.Entry, name = "srv01 admin", username = "alice", uri = "" }];
        vault.Dialogs.PickIndex = 0;
        await vault.Services.Passbolt.UnlockAsync();
        var rdp = new RdpConnection { Name = "srv01", Host = "srv01" };
        var ssh = new SshConnection { Name = "srv01", Host = "srv01" };
        async Task<SignedIn> Rdp(bool quiet = true)
        {
            var result = await vault.Services.Login.GetRdpSignInAsync(rdp, _ => { }, default, quiet);
            result!.Password.Dispose();
            return result.By;
        }
        async Task<SignedIn> Ssh(bool quiet = true)
        {
            using var result = await vault.Services.Login.GetSshCredentialAsync(ssh, _ => { }, default, quiet);
            return result!.By;
        }

        using SessionReconnector forRdp = Create(), forSsh = Create();
        Assert.True(forRdp.IsSameSignIn(new("anything", ""), "srv01")); // nothing to compare with yet
        forRdp.SessionStarted(("srv01", await Rdp(quiet: false)));
        forSsh.SessionStarted(("srv01", await Ssh(quiet: false)));
        Assert.Equal(2, vault.Dialogs.PickCount);
        Assert.True(forRdp.IsSameSignIn(await Rdp(), "srv01") && forSsh.IsSameSignIn(await Ssh(), "srv01"));

        vault.Resources =
        [
            .. vault.Resources,
            new { id = other, name = "same user", username = "alice", uri = "rdp://srv01" }, new { id = other, name = "same user", username = "alice", uri = "ssh://srv01" },
        ];
        Assert.False(forRdp.IsSameSignIn(await Rdp(), "srv01"));
        Assert.False(forSsh.IsSameSignIn(await Ssh(), "srv01"));

        // The user connects by hand, also when RDP Hero never tried by itself: both are named, although the username is the same.
        forRdp.UserConnects();
        Assert.False(forRdp.IsSameSignIn(await Rdp(), "srv01"));
        Assert.False(forRdp.MayUse(await Rdp(), "srv01")); // the answer is No
        Assert.Contains("Before: alice (Passbolt: srv01 admin)", _dialogs.LastConfirmMessage);
        Assert.Contains("Now: alice (Passbolt: same user)", _dialogs.LastConfirmMessage);
        _dialogs.ConfirmResponse = true;
        Assert.True(forRdp.MayUse(await Rdp(), "srv01"));
        Assert.Equal(2, _dialogs.ConfirmCount);
        // Entries with the same name and username show their ids. A saved account is not the same as typing its username.
        Assert.True(forSsh.MayUse(new("alice\nother-id", "alice (Passbolt: srv01 admin)"), "srv01"));
        Assert.Contains("(Passbolt: srv01 admin) other-id", _dialogs.LastConfirmMessage);
        Assert.Contains($"(Passbolt: srv01 admin) {TestVault.Entry}", _dialogs.LastConfirmMessage);
        using var pw = new SecretValue("pw");
        Assert.NotEqual(new SignInResult("alice", null, pw, "x", Guid.NewGuid()).By.Identity, new SignInResult("alice", null, pw, "x", Typed: true).By.Identity);
        Assert.False(forSsh.IsSameSignIn(new("other", ""), "SRV01")); // the same server
        // Nothing to compare with, or typed just now.
        Assert.True(forRdp.MayUse(await Rdp(), "another server"));
        Assert.True(forRdp.MayUse(new("bob", "bob", Typed: true), "srv01"));
        forRdp.SessionStarted(("srv01", await Rdp()));
        Assert.True(forRdp.IsSameSignIn(await Rdp(), "srv01") && forRdp.MayUse(await Rdp(), "srv01"));
        Assert.Equal(3, _dialogs.ConfirmCount);
    }

    [Fact]
    public void StopsAfterAFewAttemptsUnlessASessionWasStable()
    {
        using var reconnector = Create();
        for (int i = 0; i < SessionReconnector.MaxAttempts; i++)
        {
            Assert.True(reconnector.ConnectionLost("srv01", 3389));
            reconnector.SessionStarted();
            _now += TimeSpan.FromSeconds(5);
        }
        Assert.False(reconnector.ConnectionLost("srv01", 3389));
        Assert.Equal(SessionReconnector.MaxAttempts, _connects);
        reconnector.SessionStarted();
        _now += TimeSpan.FromMinutes(2);
        Assert.True(reconnector.ConnectionLost("srv01", 3389));
    }

    [Fact]
    public void GivesUpAfterAnHourAndStopsWhenTold()
    {
        using var reconnector = Create();
        for (int i = 0; i < 1000; i++) _answers.Enqueue(false);
        reconnector.ConnectionLost("srv01", 3389);
        Assert.Equal(0, _connects);
        Assert.Contains("an hour", _status[^1]);

        _onKnock = reconnector.Stop;
        reconnector.ConnectionLost("srv01", 3389);
        Assert.Equal(0, _connects);
        Assert.False(reconnector.IsWaiting);
    }

    [Theory]
    [InlineData(267, 0, true, true)] // a pulled cable, seen with Windows Server 2025
    [InlineData(2308, 0, true, true)]
    [InlineData(1, 0, true, false)] // Disconnect in RDP Hero
    [InlineData(2, 12, true, false)] // signed out on the server
    [InlineData(516, 5, true, false)] // another client took over the session
    [InlineData(3, 0, true, false)]
    [InlineData(516, 0, false, true)]
    [InlineData(2055, 0, false, false)] // wrong password: never again by itself
    [InlineData(2825, 0, false, false)]
    [InlineData(267, null, true, false)]
    public void OnlyNetworkFailuresReconnect(int reason, int? serverReason, bool loggedIn, bool lost) =>
        Assert.Equal(lost, RdpHero.Controls.RdpHost.WasConnectionLost(reason, serverReason, loggedIn));

    [Theory]
    [InlineData(260, 0, true)] // the name was not found
    [InlineData(516, 0, true)] // nothing answered at the port
    [InlineData(516, 5, false)]
    [InlineData(264, 0, false)] // too late or closed, maybe after the sign-in
    [InlineData(2308, 0, false)]
    [InlineData(2055, 0, false)] // wrong password
    [InlineData(516, null, false)]
    public void OnlyAnRdpSignInThatNeverWentOutIsRepeated(int reason, int? serverReason, bool never) =>
        Assert.Equal(never, RdpHero.Controls.RdpHost.NeverReached(reason, serverReason));

    [Fact]
    public async Task AQuietSignInUsesWhatIsKnownAndAsksNothing()
    {
        var account = new CredentialAccount { Username = "alice" };
        _config.Accounts.Add(account);
        var connection = new RdpConnection { Host = "srv01" };
        connection.SetSignIn(RdpSignIn.Account, account.Id);
        Task<SignInResult?> Quiet(RdpConnection c) => _services.Login.GetRdpSignInAsync(c, _ => { }, default, quiet: true);

        await Assert.ThrowsAsync<UserNeededException>(() => Quiet(connection)); // not typed since the lock
        _services.Credentials.SetPassword(account.Id, new SecretValue("pw"));
        using (var password = (await Quiet(connection))!.Password) Assert.Equal("pw", password.Expose());

        _config.DefaultAccountId = account.Id;
        await Assert.ThrowsAsync<UserNeededException>(() => Quiet(new RdpConnection { Host = "srv02" })); // no consent for this server yet
        var asks = new RdpConnection { Host = "srv01" };
        asks.SetSignIn(RdpSignIn.Ask);
        await Assert.ThrowsAsync<UserNeededException>(() => Quiet(asks));
        Assert.Empty(_dialogs.CredentialPrompts);
        Assert.Equal(0, _dialogs.ConfirmCount);
    }
}
