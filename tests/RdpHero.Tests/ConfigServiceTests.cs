using System.IO;
using System.Text.Json;
using RdpHero.Models;
using RdpHero.Services;

namespace RdpHero.Tests;

public sealed class ConfigServiceTests : IDisposable
{
    private readonly string _dir;
    private readonly ConfigService _service;

    public ConfigServiceTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "rdphero-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _service = new ConfigService(_dir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch
        {
            // best effort
        }
    }

    [Fact]
    public void Load_WithoutFile_ReturnsFreshConfig()
    {
        var config = _service.Load();
        Assert.NotNull(config);
        Assert.Empty(config.Connections);
        Assert.Equal(15, config.Ui.AutoLockMinutes);
    }

    [Fact]
    public void SaveLoad_RoundTrip_PreservesTreeAndTypes()
    {
        var config = new AppConfig();
        var folder = new FolderNode("Servers");
        var rdp = new RdpConnection { Name = "win-01", Host = "10.0.0.5", Username = "admin" };
        var ssh = new SshConnection { Name = "pi", Host = "10.0.0.9", PassboltResourceId = "res-123" };
        var serial = new SerialConnection { Name = "adapter", PortName = "COM3", BaudRate = 9600 };
        folder.Children.Add(rdp);
        folder.Children.Add(ssh);
        config.Connections.Add(folder);
        config.Connections.Add(serial);

        _service.Save(config);

        var loaded = _service.Load();
        Assert.Equal(2, loaded.Connections.Count);

        var loadedFolder = Assert.IsType<FolderNode>(loaded.Connections[0]);
        Assert.Equal("Servers", loadedFolder.Name);
        Assert.Equal(2, loadedFolder.Children.Count);
        Assert.IsType<RdpConnection>(loadedFolder.Children[0]);
        Assert.IsType<SshConnection>(loadedFolder.Children[1]);

        var loadedSsh = (SshConnection)loadedFolder.Children[1];
        Assert.Equal("res-123", loadedSsh.PassboltResourceId);
        Assert.Equal(22, loadedSsh.Port);

        var loadedSerial = Assert.IsType<SerialConnection>(loaded.Connections[1]);
        Assert.Equal("COM3", loadedSerial.PortName);
        Assert.Equal(9600, loadedSerial.BaudRate);
    }

    [Fact]
    public void Save_UsesPolymorphicTypeDiscriminators()
    {
        var config = new AppConfig();
        config.Connections.Add(new SshConnection { Name = "x", Host = "h" });
        config.Connections.Add(new FolderNode("f"));

        _service.Save(config);
        string json = File.ReadAllText(_service.ConfigPath);

        Assert.Contains("\"$type\": \"ssh\"", json);
        Assert.Contains("\"$type\": \"folder\"", json);
    }

    [Fact]
    public void Load_CorruptFile_BackupsAndReturnsFresh()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(_service.ConfigPath, "{ this is not json ]]]");

        var config = _service.Load();

        Assert.Empty(config.Connections);
        Assert.True(Directory.GetFiles(_dir, "config.json.corrupt-*").Length == 1);
    }

    [Fact]
    public void ConfigJson_NeverContainsSecretLikeFields()
    {
        // The config model has no password/key fields at all; this test
        // guards against someone adding one later.
        var config = new AppConfig();
        config.Connections.Add(new SshConnection { Name = "s", Host = "h", PassboltResourceId = "id" });
        _service.Save(config);
        string json = File.ReadAllText(_service.ConfigPath);

        Assert.DoesNotContain("\"password\"", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"privateKey\"", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"passphrase\"", json, StringComparison.OrdinalIgnoreCase);
    }
}