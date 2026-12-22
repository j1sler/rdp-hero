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
            return config ?? new AppConfig();
        }
        catch (Exception ex)
        {
            // Corrupt or unreadable config: back it up and start fresh rather than crash.
            TryBackupCorruptConfig();
            System.Diagnostics.Debug.WriteLine($"Config load failed: {ex.GetType().Name}");
            return new AppConfig();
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