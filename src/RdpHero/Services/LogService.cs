using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace RdpHero.Services;

/// <summary>
/// Minimal file logger. Writes to %APPDATA%\RdpHero\logs\rdphero-yyyyMMdd.log.
/// Secret values must never reach this logger: wrap them in SecretValue
/// (whose ToString is redacted) and pass only non-secret context around it.
/// Hostnames, usernames and Passbolt ids do not belong here either, so a log can be attached to a bug
/// report: identify a connection with <see cref="Tag"/>.
/// </summary>
public sealed partial class LogService
{
    private readonly string _logDir;
    private readonly object _sync = new();

    public LogService(string? logDir = null)
    {
        _logDir = logDir ?? Path.Combine(ConfigService.AppDataDir, "logs");
    }

    public string LogDirectory => _logDir;

    /// <summary>Short id for a connection, e.g. "RDP 1a2b3c4d": the start of its "id" in config.json.</summary>
    public static string Tag(Models.ConnectionNode connection) => $"{connection.KindLabel} {connection.Id.ToString("N")[..8]}";

    // " in C:\\src\\File.cs:line 12": debug builds add source paths, which can contain a user name.
    [GeneratedRegex(@" in ([A-Za-z]:[\\/]|[\\/]).*$")]
    private static partial Regex SourcePath();

    public void Debug(string message) => Write("DEBUG", message);

    public void Info(string message) => Write("INFO", message);

    public void Warn(string message) => Write("WARN", message);

    public void Error(string message, Exception? ex = null)
    {
        var sb = new StringBuilder(message);
        if (ex != null)
        {
            // Type, HRESULT and the call stack (method names only). The message is left out on purpose:
            // libraries sometimes echo input into it, and logs must never hold secrets.
            sb.Append(" | ").Append(ex.GetType().Name).Append(" 0x").Append(ex.HResult.ToString("X8"));
            if (ex.StackTrace is { } stack)
            {
                foreach (var frame in stack.Split('\n', StringSplitOptions.RemoveEmptyEntries).Take(8))
                    sb.Append(Environment.NewLine).Append("    ").Append(SourcePath().Replace(frame.Trim(), ""));
            }
            if (ex.InnerException is { } inner)
                sb.Append(Environment.NewLine).Append("    inner: ").Append(inner.GetType().Name).Append(" 0x").Append(inner.HResult.ToString("X8"));
        }

        Write("ERROR", sb.ToString());
    }

    private void Write(string level, string message)
    {
        try
        {
            Directory.CreateDirectory(_logDir);
            var path = Path.Combine(_logDir, $"rdphero-{DateTime.Now:yyyyMMdd}.log");
            var line = $"{DateTime.Now:HH:mm:ss.fff} [{level,-5}] {message}{Environment.NewLine}";
            lock (_sync)
            {
                File.AppendAllText(path, line, Encoding.UTF8);
            }
        }
        catch
        {
            // Logging must never crash the app.
        }
    }
}