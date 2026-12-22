using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using RdpHero.Models;

namespace RdpHero.Services;

/// <summary>
/// Loads and saves the JSON configuration in %APPDATA%\RdpHero.
/// The config must never contain secret values; credentials live in Passbolt.
/// </summary>
public sealed class ConfigService
{
    private readonly string _configDir;

    public ConfigService(string? configDir = null)
    {
        _configDir = configDir ?? AppDataDir;
    }

    public static readonly JsonSerializerOptions JsonOptions = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
            MaxDepth = 256, // two levels per folder: see ConnectionTree.MaxDepth
            Converters = { new JsonStringEnumConverter() },
        };
        return options;
    }

    public static string AppDataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RdpHero");

    /// <summary>Folder that holds config.json, known_hosts.json and the protected Passbolt key.</summary>
    public string ConfigDirectory => _configDir;

    internal string BrowserDirectory => Path.Combine(_configDir, "webview2");

    public string ConfigPath => Path.Combine(_configDir, "config.json");

    public AppConfig Load()
    {
        try
        {
            if (!File.Exists(ConfigPath))
            {
                return new AppConfig();
            }

            var json = File.ReadAllText(ConfigPath);
            var config = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions);
            return config == null ? new AppConfig() : Repair(config);
        }
        catch (Exception ex)
        {
            // Corrupt or unreadable config: back it up and start fresh rather than crash.
            TryBackupCorruptConfig();
            System.Diagnostics.Debug.WriteLine($"Config load failed: {ex.GetType().Name}");
            return new AppConfig();
        }
    }

    /// <summary>Takes out what a hand-edited file can contain and the rest of the program does not expect.</summary>
    private static AppConfig Repair(AppConfig config)
    {
        config.Connections ??= new();
        config.Accounts ??= new();
        config.DefaultAccountServers ??= new();
        config.AcceptedRdpCertificates ??= new();
        config.Passbolt ??= new();
        config.Ui ??= new();
        for (int i = config.Accounts.Count - 1; i >= 0; i--) if (config.Accounts[i] == null) config.Accounts.RemoveAt(i);
        // The first of two accounts with the same id is the one that was used so far.
        var accounts = new HashSet<Guid>();
        for (int i = 0; i < config.Accounts.Count; i++)
            if (!accounts.Add(config.Accounts[i].Id))
                config.Accounts[i] = new CredentialAccount
                {
                    Username = config.Accounts[i].Username, Domain = config.Accounts[i].Domain, Label = config.Accounts[i].Label,
                    PassboltResourceId = config.Accounts[i].PassboltResourceId,
                };
        var seen = new HashSet<Guid>();
        void Visit(IList<ConnectionNode> nodes)
        {
            for (int i = nodes.Count - 1; i >= 0; i--)
            {
                if (nodes[i] == null) { nodes.RemoveAt(i); continue; }
                if (nodes[i] is FolderNode folder) Visit(folder.Children);
                // Tabs and recent connections find a connection by its id; a copied block has the same one twice.
                else if (!seen.Add(nodes[i].Id)) nodes[i] = NodeCloner.Clone(nodes[i]);
            }
        }
        Visit(config.Connections);
        foreach (var (node, _) in FolderDefaults.Walk(config.Connections)) DropPassword(node);
        return config;
    }

    /// <summary>
    /// The import of 0.2.0 could keep the password of an address like "alice:password@srv01": in the username of an SSH
    /// connection, or in the host of an RDP one. It is gone from the file at the next save, at the latest on exit.
    /// </summary>
    private static void DropPassword(ConnectionNode node)
    {
        static string AfterUser(string host) => host[(host.LastIndexOf('@') + 1)..];
        switch (node)
        {
            case SshConnection ssh:
                ssh.Host = AfterUser(ssh.Host);
                if (ssh.Username?.IndexOf(':') is >= 0 and var colon) ssh.Username = colon == 0 ? null : ssh.Username[..colon];
                break;
            case RdpConnection rdp:
                rdp.Host = AfterUser(rdp.Host);
                break;
        }
    }

    public void Save(AppConfig config)
    {
        Directory.CreateDirectory(_configDir);
        var tmpPath = ConfigPath + ".tmp";
        var json = JsonSerializer.Serialize(config, JsonOptions);
        File.WriteAllText(tmpPath, json);
        File.Move(tmpPath, ConfigPath, overwrite: true);
    }

    private void TryBackupCorruptConfig()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var backup = ConfigPath + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss");
                File.Move(ConfigPath, backup);
            }
        }
        catch
        {
            // best effort only
        }
    }
}