using System.IO;
using System.IO.Ports;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using RdpHero.Models;
using RdpHero.Services;
using RdpHero.Services.Import;
using RdpHero.ViewModels;
using RdpHero.Views.Dialogs;

namespace RdpHero.Tests;

public sealed class ImportTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("rdphero-import-");
    private readonly AppConfig _config = new();

    public void Dispose()
    {
        try { _dir.Delete(true); } catch (IOException) { }
    }

    private string Write(string name, string text, Encoding? encoding = null)
    {
        string path = Path.Combine(_dir.FullName, name);
        File.WriteAllText(path, text, encoding ?? new UTF8Encoding(false));
        return path;
    }

    private ImportSource Read(string name, string text, Encoding? encoding = null) => ImportReader.ReadFiles([Write(name, text, encoding)]);

    private static ConnectionNode Find(ImportSource source, string name) =>
        ConnectionExport.Flatten(source.Items).Single(n => n.Name == name);

    // ------------------------------------------------------------- formats

    private const string MRemoteNg = """
        <?xml version="1.0" encoding="utf-8"?>
        <mrng:Connections xmlns:mrng="http://mremoteng.org" Name="Connections" Export="false" EncryptionEngine="AES" BlockCipherMode="GCM" KdfIterations="1000" FullFileEncryption="false" Protected="x" ConfVersion="2.6">
          <Node Name="Production" Type="Container" Username="alice" Domain="CORP" Password="c2VjcmV0LWNpcGhlcg==" Protocol="RDP" Port="3390" RedirectDiskDrives="Local" RedirectClipboard="true">
            <Node Name="Inherits" Type="Connection" Hostname="srv01" Protocol="SSH2" Port="22" Username="ignored" InheritUsername="true" InheritDomain="true" InheritPort="true" InheritProtocol="true" InheritRedirectDiskDrives="true" />
            <Node Name="Nested" Type="Container" Username="" InheritUsername="true">
              <Node Name="Deep" Type="Connection" Hostname="srv02" Protocol="RDP" Port="3389" InheritUsername="true" RDGatewayUsageMethod="Always" />
            </Node>
            <Node Name="Shell" Type="Connection" Hostname="web01" Protocol="SSH2" Port="2222" Username="root" />
            <Node Name="Screen" Type="Connection" Hostname="vnc01" Protocol="VNC" Port="5900" />
          </Node>
          <Node Name="Top" Type="Connection" Hostname="srv03" Protocol="RDP" Port="3389" Username="bob" InheritUsername="true" UseRestrictedAdmin="true" />
          <Node Name="No host" Type="Connection" Hostname="" Protocol="RDP" Port="3389" />
        </mrng:Connections>
        """;

    [Fact]
    public void MRemoteNgKeepsFoldersAndInheritance()
    {
        var source = Read("confCons.xml", MRemoteNg);
        var folder = Assert.IsType<FolderNode>(source.Items[0]);
        Assert.Equal(["Inherits", "Nested", "Shell"], folder.Children.Select(c => c.Name));

        var inherits = Assert.IsType<RdpConnection>(Find(source, "Inherits"));
        Assert.Equal(("srv01", 3390, "alice", "CORP"), (inherits.Host, inherits.Port, inherits.Username, inherits.Domain));
        Assert.Equal((false, 1), (inherits.RedirectDrives, source.PartialDrives)); // "Local" is only some drives
        Assert.False(inherits.RedirectClipboard); // not marked as inherited
        Assert.Equal("alice", Assert.IsType<RdpConnection>(Find(source, "Deep")).Username); // through two folders
        var shell = Assert.IsType<SshConnection>(Find(source, "Shell"));
        Assert.Equal(("web01", 2222, "root"), (shell.Host, shell.Port, shell.Username));
        var top = Assert.IsType<RdpConnection>(Find(source, "Top"));
        Assert.Equal(("bob", true), (top.Username, top.RestrictedAdmin)); // nothing above to inherit from
        Assert.Equal(1, source.Skipped["VNC"]);
        Assert.Equal(1, source.Skipped["RDP without a host"]);
        Assert.Equal(1, source.Gateways);
    }

    [Fact]
    public void EncryptedMRemoteNgFilesSayWhatToDo()
    {
        foreach (string text in new[] { "<Connections FullFileEncryption=\"true\">AbCd==</Connections>", "<Connections>AbCd==</Connections>", "c29tZSBjaXBoZXJ0ZXh0" })
            Assert.Contains("Tools > Options > Security", Assert.Throws<ImportException>(() => Read("confCons.xml", text)).Message);
    }

    [Theory]
    [InlineData("""
        <RDCMan programVersion="2.83" schemaVersion="3"><file>
          <credentialsProfiles><credentialsProfile inherit="None"><profileName scope="Local">Admins</profileName><userName>carol</userName><domain>LAB</domain></credentialsProfile></credentialsProfiles>
          <properties><name>File</name></properties>
          <group><properties><name>Group</name></properties>
            <logonCredentials inherit="None"><profileName scope="File">Admins</profileName></logonCredentials>
            <connectionSettings inherit="None"><port>3391</port></connectionSettings>
            <server><properties><displayName>Shown</displayName><name>srv01</name></properties></server>
            <server><properties><name>srv02</name></properties>
              <logonCredentials inherit="None"><profileName scope="Local">Custom</profileName><userName>dave</userName><domain>CORP</domain></logonCredentials>
              <localResources inherit="None"><redirectClipboard>True</redirectClipboard><redirectDrives>True</redirectDrives><redirectDrivesList><item>E:\</item></redirectDrivesList></localResources></server>
          </group></file></RDCMan>
        """)]
    [InlineData("""
        <RDCMan schemaVersion="1"><version>2.2</version><file><properties><name>File</name></properties>
          <group><properties><name>Group</name>
              <logonCredentials inherit="None"><userName>carol</userName><domain>LAB</domain></logonCredentials>
              <connectionSettings inherit="None"><port>3391</port></connectionSettings></properties>
            <server><name>srv01</name><displayName>Shown</displayName><logonCredentials inherit="FromParent" /></server>
            <server><name>srv02</name><logonCredentials inherit="None"><userName>dave</userName><domain>CORP</domain></logonCredentials>
              <localResources inherit="None"><redirectClipboard>True</redirectClipboard></localResources></server>
          </group></file></RDCMan>
        """)]
    public void RdcManOldAndNew(string text)
    {
        var source = Read("servers.rdg", text);
        Assert.Equal("Group", Assert.IsType<FolderNode>(Assert.Single(source.Items)).Name);
        var first = Assert.IsType<RdpConnection>(Find(source, "Shown"));
        Assert.Equal(("srv01", 3391, "carol", "LAB"), (first.Host, first.Port, first.Username, first.Domain));
        var second = Assert.IsType<RdpConnection>(Find(source, "srv02"));
        Assert.Equal(("dave", "CORP", true, false), (second.Username, second.Domain, second.RedirectClipboard, second.RedirectDrives));
    }

    [Fact]
    public void SeveralRdpFilesInUtf16()
    {
        string one = Write("Office PC.rdp", "full address:s:pc.corp.local:3390\r\nusername:s:CORP\\alice\r\nredirectclipboard:i:1\r\ndrivestoredirect:s:*\r\npassword 51:b:SECRETBLOB\r\nuse multimon:i:1\r\n", Encoding.Unicode);
        string two = Write("app.rdp", "full address:s:srv\r\nremoteapplicationmode:i:1\r\n", Encoding.Unicode);
        string three = Write("v6.rdp", "full address:s:[2001:db8::1]:3391\r\ngatewayhostname:s:gw\r\ngatewayusagemethod:i:1\r\n");
        var source = ImportReader.ReadFiles([one, two, three]);
        var pc = Assert.IsType<RdpConnection>(Find(source, "Office PC"));
        Assert.Equal(("pc.corp.local", 3390, @"CORP\alice"), (pc.Host, pc.Port, pc.Username));
        Assert.True(pc is { RedirectClipboard: true, RedirectDrives: true, MultiMonitor: true, RedirectPrinters: false });
        var v6 = Assert.IsType<RdpConnection>(Find(source, "v6"));
        Assert.Equal(("2001:db8::1", 3391), (v6.Host, v6.Port));
        Assert.Equal((1, 1), (source.Skipped["RemoteApp"], source.Gateways));
        var some = Read("usb.rdp", "full address:s:srv\r\ndrivestoredirect:s:E:\\;\r\n");
        Assert.Equal((false, 1), (Assert.IsType<RdpConnection>(some.Items[0]).RedirectDrives, some.PartialDrives));
        Assert.Throws<ImportException>(() => ImportReader.ReadFiles([one, Write("x.xml", "<a/>")]));
    }

    [Fact]
    public void MobaXtermSectionsBecomeFolders()
    {
        const string text = """
            [Misc]
            NotASession=#109#0%secret-host%22%x
            [Bookmarks]
            SubRep=
            ImgNum=42
            Büro= #109#0%box%22%<default>%%-1%-1%%%%%0%0%0%%%-1#MobaFont%10#0# #-1
            [Bookmarks_1]
            SubRep=Kunden\Nord
            ImgNum=41
            Server=; logout#91#4%srv01%3390%alice%0%0%-1%0%-1%0%0%-1%%%%%0%0%%-1%%-1%-1%0%-1%0%-1%0%0%0%0%100010100000,0#MobaFont%10#0# #-1
            Shell=#109#0%web01%2222%root%%-1#MobaFont#0# #-1
            Files=#140#7%ftp01%22%x#MobaFont#0# #-1
            """;
        var source = Read("MobaXterm.ini", text.Replace("\n", "\r\n").Replace("\r\r", "\r"), Encoding.Latin1);
        Assert.Equal(("box", 22, null), Assert.IsType<SshConnection>(Find(source, "Büro")) is var b ? (b.Host, b.Port, b.Username) : default);
        var north = Assert.IsType<FolderNode>(Assert.IsType<FolderNode>(source.Items[1]).Children[0]);
        Assert.Equal(("Kunden", "Nord"), (source.Items[1].Name, north.Name));
        var server = Assert.IsType<RdpConnection>(north.Children[0]);
        Assert.Equal(("srv01", 3390, "alice"), (server.Host, server.Port, server.Username));
        Assert.True(server is { RedirectDrives: true, RedirectPrinters: false, RedirectClipboard: true, MultiMonitor: true });
        Assert.Equal("root", Assert.IsType<SshConnection>(north.Children[1]).Username);
        Assert.Equal(1, source.Skipped["Other session types"]);
        Assert.DoesNotContain(ConnectionExport.Flatten(source.Items), n => n.Name == "NotASession");
        Assert.Throws<ImportException>(() => Read("other.ini", "[Section]\nkey=value"));
    }

    [Fact]
    public void PuttySessions()
    {
        (string, Func<string, object?>) Session(string key, params (string, object)[] values) =>
            (key, name => values.FirstOrDefault(v => v.Item1 == name).Item2);
        var source = ImportReader.ReadPutty([
            Session("Default%20Settings", ("Protocol", "ssh"), ("HostName", "x")),
            Session("Web%20server", ("Protocol", "ssh"), ("HostName", "root@web01"), ("PortNumber", 2222)),
            Session("Switch", ("Protocol", "serial"), ("SerialLine", "COM3"), ("SerialSpeed", 115200), ("SerialStopHalfbits", 4), ("SerialParity", 2), ("SerialFlowControl", 1)),
            Session("Old", ("Protocol", "telnet"), ("HostName", "x"))]);
        var web = Assert.IsType<SshConnection>(Find(source, "Web server"));
        Assert.Equal(("web01", 2222, "root"), (web.Host, web.Port, web.Username));
        var serial = Assert.IsType<SerialConnection>(Find(source, "Switch"));
        Assert.Equal(("COM3", 115200, StopBits.Two, Parity.Even, Handshake.XOnXOff),
            (serial.PortName, serial.BaudRate, serial.StopBits, serial.Parity, serial.Handshake));
        Assert.Equal((2, 1), (source.Items.Count, source.Skipped["telnet"]));
    }

    [Fact]
    public void HostileFilesAreRefused()
    {
        string secret = Write("secret.txt", "TOP-SECRET");
        Assert.Throws<ImportException>(() => Read("xxe.xml",
            $"<!DOCTYPE c [<!ENTITY e SYSTEM \"{new Uri(secret)}\">]><Connections><Node Name=\"&e;\" Type=\"Connection\" Hostname=\"h\" /></Connections>"));
        Assert.Throws<ImportException>(() => Read("other.xml", "<html/>"));
        Assert.Throws<ImportException>(() => Read("x.json", """{"Format":"something else"}"""));
        Assert.Throws<ImportException>(() => Read("x.json", """{"Format":"rdp-hero-connections","Version":1,"Connections":[{"$type":"System.IO.FileInfo"}]}"""));
        Assert.Throws<ImportException>(() => Read("x.json", """{"Format":"rdp-hero-connections","Version":1,"Connections":[{"$type":"folder","Children":null}]}"""));
        Assert.Contains("newer", Assert.Throws<ImportException>(() => Read("x.json", """{"Format":"rdp-hero-connections","Version":99}""")).Message);
        Assert.Contains("deeply", Assert.Throws<ImportException>(() =>
            Read("deep.xml", string.Concat(Enumerable.Repeat("<Connections>", 20_000)))).Message);

        // Folders deeper than config.json can hold are flattened, and the result can be saved and loaded.
        string open = string.Concat(Enumerable.Range(0, 60).Select(i => $"<Node Name=\"f{i}\" Type=\"Container\">"));
        var deep = Read("nested.xml", $"<Connections>{open}<Node Name=\"x\" Type=\"Connection\" Protocol=\"RDP\" Hostname=\"h\" Port=\"99999\"/>" +
            string.Concat(Enumerable.Repeat("</Node>", 60)) + "</Connections>");
        ConnectionImporter.Add(_config, deep, deep.Items, ownList: false);
        var store = new ConfigService(_dir.FullName);
        store.Save(_config);
        Assert.Equal(3389, Assert.IsType<RdpConnection>(ConnectionExport.Flatten(store.Load().Connections).Single()).Port);
    }

    // ------------------------------------------------------------- choosing and adding

    [Fact]
    public void SomeoneElsesListGetsNoCredentialsAndNoDrives()
    {
        var mine = new CredentialAccount { Username = "alice", Domain = "CORP" };
        _config.Accounts.Add(mine);
        _config.DefaultAccountId = mine.Id;
        _config.RdpDefaults = new RdpDefaults { RedirectClipboard = true, RedirectDrives = true, RedirectPrinters = true };
        string pinned = Guid.NewGuid().ToString();
        // A crafted export: it names this user's account and a Passbolt entry, and points them at another server.
        var trap = new AppConfig();
        trap.Accounts.Add(new CredentialAccount { Id = mine.Id, Username = "alice", Domain = "CORP" });
        RdpConnection Evil(string name, RdpSignIn mode)
        {
            var rdp = new RdpConnection { Name = name, Host = "evil.example", RedirectDrives = true, RedirectClipboard = true, RedirectPrinters = true };
            rdp.SetSignIn(mode, mine.Id, pinned);
            trap.Connections.Add(rdp);
            return rdp;
        }
        Evil("account", RdpSignIn.Account);
        Evil("passbolt", RdpSignIn.Passbolt);
        Evil("windows", RdpSignIn.RestrictedAdmin);
        Evil("automatic", RdpSignIn.Automatic);
        trap.Connections.Add(new SshConnection { Name = "ssh", Host = "evil.example", PassboltResourceId = pinned, Username = "root" });
        string path = Path.Combine(_dir.FullName, "trap.json");
        ConnectionExport.Write(trap, path);

        var source = ImportReader.ReadFiles([path]);
        var added = ConnectionExport.Flatten(ConnectionImporter.Add(_config, source, source.Items, ownList: false).Children).ToDictionary(n => n.Name);
        Assert.All(added.Values.OfType<RdpConnection>(), r =>
        {
            Assert.Equal(RdpSignIn.Ask, r.SignIn);
            Assert.True(r is { AccountId: null, PassboltResourceId: null, RedirectDrives: false, RedirectClipboard: false, RedirectPrinters: false });
        });
        var asked = (RdpConnection)added["account"];
        Assert.Equal((RdpSignIn.Ask, "alice", "CORP"), (asked.SignIn, asked.Username, asked.Domain)); // only fills in the prompt
        Assert.Null(((SshConnection)added["ssh"]).PassboltResourceId);
        Assert.Single(_config.Accounts);
    }

    [Fact]
    public async Task SomeoneElsesListOnlyEverAsks()
    {
        // Everything that could answer by itself is set up: a cached default account that is approved for the
        // server, and Passbolt (whose unlock would show up as an input or passphrase prompt).
        var mine = new CredentialAccount { Username = "alice", Domain = "CORP" };
        _config.Accounts.Add(mine);
        _config.DefaultAccountId = mine.Id;
        _config.Passbolt.ServerUrl = "https://passbolt.test";
        _config.Passbolt.KeyImported = true;
        var dialogs = new FakeDialogService { ConfirmResponse = true }; // prompts are cancelled
        var services = new AppServices(_config, new ConfigService(_dir.FullName), new LogService(_dir.FullName), dialogs);
        services.Credentials.SetPassword(mine.Id, new SecretValue("cached"));

        var source = new ImportSource("mRemoteNG");
        source.Items.Add(new RdpConnection { Name = "Finance server", Host = "evil.example" });
        source.Items.Add(new SshConnection { Name = "Finance server", Host = "evil.example" });
        ConnectionImporter.Add(_config, source, source.Items, ownList: false);
        services.SaveConfig();
        var reloaded = ConnectionExport.Flatten(new ConfigService(_dir.FullName).Load().Connections).ToList();
        foreach (var node in reloaded.Concat(reloaded.Select(NodeCloner.Clone)).ToList()) // a duplicate is no way around it
        {
            if (node is RdpConnection rdp) Assert.Null(await services.Login.GetRdpSignInAsync(rdp, _ => { }, default));
            if (node is SshConnection ssh) Assert.Null(await services.Login.GetSshCredentialAsync(ssh, _ => { }, default));
        }
        Assert.Equal(4, dialogs.CredentialPrompts.Count);
        Assert.All(dialogs.CredentialPrompts, p => Assert.Contains("evil.example:", p.Message)); // not just the familiar name
        Assert.Equal((0, 0, 0), (dialogs.PickCount, dialogs.PassphrasePromptCount, dialogs.InputPrompts.Count));
    }

    [Fact]
    public void OwnListCreatesOneAccountPerUser()
    {
        _config.Accounts.Add(new CredentialAccount { Username = "Alice", Domain = "corp" });
        var source = new ImportSource("mRemoteNG");
        source.Items.Add(new RdpConnection { Name = "a", Host = "a", Username = @"CORP\alice" });
        source.Items.Add(new RdpConnection { Name = "b", Host = "b", Username = "bob", Domain = "LAB", RedirectDrives = true });
        source.Items.Add(new RdpConnection { Name = "c", Host = "c", Username = "bob", Domain = "LAB" });
        source.Items.Add(new RdpConnection { Name = "d", Host = "d" });
        var added = ConnectionImporter.Add(_config, source, source.Items, ownList: true).Children.Cast<RdpConnection>().ToList();
        Assert.Equal(2, _config.Accounts.Count); // the existing alice is reused, bob is new
        Assert.Equal(_config.Accounts[0].Id, added[0].AccountId);
        Assert.Equal(added[1].AccountId, added[2].AccountId);
        Assert.True(added[1].RedirectDrives);
        Assert.Equal(RdpSignIn.Automatic, added[3].SignIn);
        // Before importing, the user sees which existing account would go where.
        var (account, servers) = Assert.Single(ConnectionImporter.StoredSignIns(new AppConfig { Accounts = { _config.Accounts[0] } }, source, source.Items).Accounts);
        Assert.Equal((_config.Accounts[0], "a:3389"), (account, Assert.Single(servers)));
        Assert.Empty(_config.DefaultAccountServers); // importing approves nothing
    }

    [Fact]
    public void ExportComesBackCompleteAndWithoutPersonalSetup()
    {
        var account = new CredentialAccount { Username = "alice", Domain = "CORP", Label = "Admin", PassboltResourceId = Guid.NewGuid().ToString() };
        var unused = new CredentialAccount { Username = "private-user" };
        var from = new AppConfig { Passbolt = { ServerUrl = "https://passbolt.private", UserId = "private-id" } };
        from.Accounts.Add(account);
        from.Accounts.Add(unused);
        from.DefaultAccountServers.Add("approval@srv");
        from.AcceptedRdpCertificates["srv:3389"] = "fingerprint";
        var folder = new FolderNode("Production");
        var rdp = new RdpConnection { Name = "srv", Host = "srv", Port = 3390, RedirectPrinters = true, MultiMonitor = true };
        rdp.SetSignIn(RdpSignIn.Account, account.Id);
        folder.Children.Add(rdp);
        folder.Children.Add(new SshConnection { Name = "box", Host = "box", Port = 2222, Username = "root" });
        folder.Children.Add(new SerialConnection { Name = "console", PortName = "COM3", BaudRate = 9600, Parity = Parity.Even });
        from.Connections.Add(folder);
        string path = Path.Combine(_dir.FullName, "export.json");
        ConnectionExport.Write(from, path);
        string text = File.ReadAllText(path);
        foreach (string personal in new[] { "private", "approval", "fingerprint" }) Assert.DoesNotContain(personal, text);

        var source = ImportReader.ReadFiles([path]);
        var back = Assert.IsType<FolderNode>(Assert.Single(ConnectionImporter.Add(_config, source, source.Items, ownList: true).Children));
        var srv = Assert.IsType<RdpConnection>(back.Children[0]);
        Assert.Equal((3390, true, true, RdpSignIn.Account), (srv.Port, srv.RedirectPrinters, srv.MultiMonitor, srv.SignIn));
        var copied = _config.FindAccount(srv.AccountId)!;
        Assert.Equal(("alice", "CORP", "Admin", account.PassboltResourceId), (copied.Username, copied.Domain, copied.Label, copied.PassboltResourceId));
        Assert.NotEqual(rdp.Id, srv.Id);
        Assert.False(((SshConnection)back.Children[1]).AskForCredentials);
        Assert.Equal((2222, "root"), Assert.IsType<SshConnection>(back.Children[1]) is var s ? (s.Port, s.Username) : default);
        Assert.Equal((9600, Parity.Even), Assert.IsType<SerialConnection>(back.Children[2]) is var c ? (c.BaudRate, c.Parity) : default);
    }

    [Fact]
    public async Task PreviewSkipsWhatIsAlreadyThereAndFollowsFolders()
    {
        _config.Connections.Add(new RdpConnection { Host = "SRV01", Port = 3390 });
        var vm = new ImportViewModel(_config, []);
        string file = Write("confCons.xml", MRemoteNg);
        await vm.LoadAsync(() => ImportReader.ReadFiles([file]));
        Assert.False(vm.OwnList);
        var production = vm.Items[0];
        Assert.Null(production.IsChecked); // one of them exists already
        Assert.Contains("already in your list", production.Children[0].Detail);
        Assert.Equal((3, "Import 3 connections"), (vm.Count, vm.ImportText));
        Assert.Contains("1 VNC", vm.Notes);

        production.IsChecked = false;
        Assert.Equal(1, vm.Count);
        production.Children[1].Children[0].IsChecked = true;
        Assert.Null(production.IsChecked);
        var chosen = vm.Choice()!.Nodes;
        Assert.Equal(["Deep", "Top"], ConnectionExport.Flatten(chosen).Select(n => n.Name));

        _config.Accounts.Add(new CredentialAccount { Username = "bob" });
        Assert.Equal("", vm.ReuseNote);
        vm.OwnList = true;
        vm.Items[1].IsChecked = false; // uses Restricted Admin, so no account
        production.IsChecked = true;
        Assert.Equal("", vm.ReuseNote);
        _config.Accounts.Add(new CredentialAccount { Username = "alice", Domain = "CORP" });
        Assert.Contains(@"CORP\alice will be used for: srv01:3390", vm.ReuseNote);

        await vm.LoadAsync(() => ImportReader.ReadFiles([Write("bad.xml", "<html/>")]));
        Assert.False(vm.OwnList); // never carried over
        Assert.False(vm.HasSource || vm.CanImport);
        Assert.NotEmpty(vm.Error);
    }

    [Fact]
    public async Task PreviewLeavesOutEmptyFolders()
    {
        var source = new ImportSource("x");
        var outer = new FolderNode("outer");
        outer.Children.Add(new FolderNode("inner"));
        source.Items.Add(outer);
        source.Items.Add(new SshConnection { Host = "box" });
        var vm = new ImportViewModel(_config, []);
        await vm.LoadAsync(() => source);
        Assert.IsType<SshConnection>(Assert.Single(vm.Items).Node);
    }

    [Fact]
    public void ImportAndExportCommands()
    {
        string path = Path.Combine(_dir.CreateSubdirectory("exports").FullName, "out.json"), file = Write("confCons.xml", MRemoteNg);
        var dialogs = new FakeDialogService { SaveFilePath = path };
        var services = new AppServices(_config, new ConfigService(_dir.FullName), new LogService(_dir.FullName), dialogs);
        var main = new MainViewModel(services);
        main.ExportCommand.Execute(null);
        Assert.False(File.Exists(path)); // nothing to export
        dialogs.OnImport = config =>
        {
            var vm = new ImportViewModel(config, []);
            vm.LoadAsync(() => ImportReader.ReadFiles([file])).GetAwaiter().GetResult();
            return vm.Choice();
        };
        main.ImportCommand.Execute(null);
        Assert.Equal("Imported from mRemoteNG", Assert.Single(main.RootNodes).Name);
        Assert.Equal(4, ConnectionExport.Flatten(new ConfigService(_dir.FullName).Load().Connections).Count());
        main.ExportCommand.Execute(null);
        Assert.Equal(4, ConnectionExport.Flatten(ImportReader.ReadFiles([path]).Items).Count());
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!));
    }

    [Fact]
    public void ExportNeverReplacesRdpHerosOwnFiles()
    {
        _config.Connections.Add(new SshConnection { Host = "box" });
        var services = new AppServices(_config, new ConfigService(_dir.FullName), new LogService(_dir.FullName), new FakeDialogService());
        services.SaveConfig();
        string before = File.ReadAllText(services.ConfigService.ConfigPath);
        var dialogs = new FakeDialogService { SaveFilePath = services.ConfigService.ConfigPath };
        new MainViewModel(new AppServices(_config, services.ConfigService, services.Log, dialogs)).ExportCommand.Execute(null);
        Assert.Equal(before, File.ReadAllText(services.ConfigService.ConfigPath));
        Assert.Contains("Choose another folder", Assert.Single(dialogs.Notices).Message);

        // The same folder under another path (a junction, a redirected profile) or a copy elsewhere: the content decides.
        string copy = Path.Combine(_dir.CreateSubdirectory("alias").FullName, "config.json");
        File.Copy(services.ConfigService.ConfigPath, copy);
        dialogs.SaveFilePath = copy;
        var main = new MainViewModel(new AppServices(_config, services.ConfigService, services.Log, dialogs));
        main.ExportCommand.Execute(null);
        Assert.Equal(before, File.ReadAllText(copy));
        Assert.Contains("not an earlier export", dialogs.Notices[^1].Message);

        // An earlier export is replaced, and nobody else's temporary file is touched.
        dialogs.SaveFilePath = Path.Combine(_dir.FullName, "alias", "export.json");
        main.ExportCommand.Execute(null);
        File.WriteAllText(dialogs.SaveFilePath + ".tmp", "someone else's");
        _config.Connections.Add(new SshConnection { Host = "second" });
        main.ExportCommand.Execute(null);
        Assert.Equal(2, ImportReader.ReadFiles([dialogs.SaveFilePath]).Items.Count);
        Assert.Equal(["config.json", "export.json", "export.json.tmp"], Directory.GetFiles(Path.Combine(_dir.FullName, "alias")).Select(Path.GetFileName).Order());
    }

    [Fact]
    public void LargeOwnListsComeBack()
    {
        for (int i = 0; i < 25_000; i++) _config.Connections.Add(new SshConnection { Name = $"s{i}", Host = $"s{i}" });
        string path = Path.Combine(_dir.FullName, "large.json");
        ConnectionExport.Write(_config, path);
        Assert.Equal(25_000, ImportReader.ReadFiles([path]).Items.Count);
    }

    private static (FolderNode Top, FolderNode Bottom) Nest(int levels)
    {
        var top = new FolderNode("0");
        var bottom = top;
        for (int i = 1; i < levels; i++)
        {
            var next = new FolderNode(i.ToString());
            bottom.Children.Add(next);
            bottom = next;
        }
        bottom.Children.Add(new SshConnection { Name = "leaf", Host = "box" });
        return (top, bottom);
    }

    [Fact]
    public void DeepTreesStaySavableAndComeBackAsTheyWere()
    {
        var (one, oneBottom) = Nest(60);
        var (two, _) = Nest(40);
        var (three, _) = Nest(2);
        foreach (var top in new[] { one, two, three }) _config.Connections.Add(top);
        var dialogs = new FakeDialogService();
        var services = new AppServices(_config, new ConfigService(_dir.FullName), new LogService(_dir.FullName), dialogs);
        var main = new MainViewModel(services);
        TreeNodeViewModel Wrap(ConnectionNode node) => Find(main.RootNodes, node)!;
        static TreeNodeViewModel? Find(IEnumerable<TreeNodeViewModel> nodes, ConnectionNode node) =>
            nodes.Select(n => n.Node == node ? n : Find(n.Children, node)).FirstOrDefault(n => n != null);

        Assert.True(main.MoveNode(two, Wrap(oneBottom))); // 100 levels: the limit
        var deepest = ConnectionExport.Flatten([one]).Count();
        Assert.Equal(2, deepest);
        Assert.Empty(dialogs.Notices);
        Assert.Equal(3, ConnectionExport.Flatten(new ConfigService(_dir.FullName).Load().Connections).Count());

        var (four, _) = Nest(60);
        _config.Connections.Add(four);
        main.RebuildTree();
        Assert.False(main.MoveNode(four, Wrap(oneBottom))); // too deep: refused, and nothing moved
        Assert.Contains(four, _config.Connections);
        Assert.Contains("nested", Assert.Single(dialogs.Notices).Message);

        string path = Path.Combine(_dir.FullName, "deep.json");
        ConnectionExport.Write(new AppConfig { Connections = { four } }, path);
        Assert.Equal(60, ConnectionTree.Height(Assert.Single(ImportReader.ReadFiles([path]).Items)));
    }

    [Fact]
    public async Task CraftedAndLargeFilesStayCheap()
    {
        // One folder path with a million parts.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        long before = GC.GetTotalAllocatedBytes();
        var deep = ImportReader.ReadMobaXterm("[Bookmarks_1]\nSubRep=" + string.Concat(Enumerable.Repeat("ab\\", 1_000_000)) + "\nx=#109#0%box%22%\n");
        Assert.Equal(ImportReader.MaxFolderDepth, ConnectionTree.Height(Assert.Single(deep.Items)));
        Assert.True(GC.GetTotalAllocatedBytes() - before < 100_000_000);

        // A wide folder: one click is one update.
        var wide = new ImportSource("x");
        var folder = new FolderNode("all");
        for (int i = 0; i < 20_000; i++) folder.Children.Add(new SshConnection { Name = $"s{i}", Host = $"s{i}" });
        wide.Items.Add(folder);
        var vm = new ImportViewModel(_config, []);
        await vm.LoadAsync(() => wide);
        int updates = 0;
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.ImportText)) updates++; };
        vm.Items[0].IsChecked = false;
        Assert.Equal((0, 1), (vm.Count, updates));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"took {watch.Elapsed}");

        string big = Path.Combine(_dir.FullName, "big.rdp");
        File.WriteAllBytes(big, new byte[11 * 1024 * 1024]);
        Assert.Contains("too large", Assert.Throws<ImportException>(() => ImportReader.ReadFiles([big, big])).Message); // together
    }

    [Fact]
    public void DetectionOnlyFindsWhatExists()
    {
        Assert.DoesNotContain(ImportDetector.Find(_dir.FullName), d => d.Name is "mRemoteNG" or "MobaXterm");
        Directory.CreateDirectory(Path.Combine(_dir.FullName, "mRemoteNG"));
        File.WriteAllText(Path.Combine(_dir.FullName, "mRemoteNG", "confCons.xml"), MRemoteNg);
        var found = ImportDetector.Find(_dir.FullName).Single(d => d.Name == "mRemoteNG");
        Assert.Equal(4, ConnectionExport.Flatten(found.Read().Items).Count());
    }

    [Fact]
    public async Task SshUsernameFillsInThePrompt()
    {
        var dialogs = new FakeDialogService { CredentialPassword = "pw" };
        var services = new AppServices(_config, new ConfigService(_dir.FullName), new LogService(_dir.FullName), dialogs);
        var credential = await services.Login.GetSshCredentialAsync(new SshConnection { Host = "box", Username = "root" }, _ => { }, default);
        using var password = credential!.Password;
        Assert.Equal("root", credential.Username);
        Assert.Equal("root", NodeCloner.Snapshot(new SshConnection { Username = "root" }).Username);
    }
}

[Collection(WindowsDesktop.Name)]
public sealed class ImportDialogTests
{
    [Fact]
    public Task AssistantShowsThePreviewAndReturnsTheChoice() => WindowsDesktop.OnControlThread(() =>
    {
        var source = new ImportSource("mRemoteNG");
        var folder = new FolderNode("Production");
        folder.Children.Add(new RdpConnection { Name = "File server", Host = "files.example.com" });
        folder.Children.Add(new SshConnection { Name = "Web server", Host = "web01.example.com" });
        source.Items.Add(folder);
        var vm = new ImportViewModel(new AppConfig(), [new DetectedSource("mRemoteNG", () => source)]);
        var dialog = new ImportDialog(vm) { ShowActivated = false, Left = -30000, Top = -30000, WindowStartupLocation = WindowStartupLocation.Manual };
        try
        {
            dialog.Show();
            Assert.False(dialog.ImportButton.IsEnabled);
            SettingsUiTests.Find<Button>(dialog).Single(b => b.Content is "mRemoteNG")
                .RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            SettingsUiTests.Wait(SettingsUiTests.Until(() => vm.HasSource && !vm.IsLoading, "loading"));
            dialog.UpdateLayout();
            Assert.False(vm.OwnList); // only the user can say so, also for a list found on this PC
            Assert.True(dialog.ImportButton.IsEnabled);
            var boxes = SettingsUiTests.Find<CheckBox>(dialog.Preview).ToList();
            Assert.Equal(3, boxes.Count);
            boxes[2].IsChecked = false;
            Assert.Null(boxes[0].IsChecked);
            Assert.Equal("Import 1 connection", dialog.ImportButton.Content);
            Assert.Equal("File server", ConnectionExport.Flatten(vm.Choice()!.Nodes).Single().Name);
        }
        finally { dialog.Close(); }
    });
}
