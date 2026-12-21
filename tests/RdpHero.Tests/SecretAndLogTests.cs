using System.IO;
using RdpHero.Services;

namespace RdpHero.Tests;

public sealed class SecretAndLogTests : IDisposable
{
    private readonly string _dir;

    public SecretAndLogTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "rdphero-logtests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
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
    public void SecretValue_ToString_IsRedacted()
    {
        using var secret = new SecretValue("hunter2");
        Assert.Equal("[redacted]", secret.ToString());
        Assert.Equal("hunter2", secret.Expose());
        Assert.Contains("[redacted]", $"password={secret}");
    }

    [Fact]
    public void SecretValue_Dispose_ZeroesAndBlocksExpose()
    {
        var secret = new SecretValue("hunter2");
        secret.Dispose();
        Assert.False(secret.HasValue);
        Assert.Throws<ObjectDisposedException>(() => secret.Expose());
    }

    [Fact]
    public void LogService_NeverWritesSecretWhenWrappedInSecretValue()
    {
        var log = new LogService(_dir);
        using var secret = new SecretValue("s3cr3t-pass");

        // The only safe way to log around a secret: interpolate the wrapper,
        // whose ToString is redacted.
        log.Info($"Connecting to host with credential {secret}");

        string content = File.ReadAllText(Directory.GetFiles(_dir, "*.log")[0]);
        Assert.DoesNotContain("s3cr3t-pass", content);
        Assert.Contains("[redacted]", content);
    }

    [Fact]
    public void LogService_LeavesOutSourcePathsAndHostnames()
    {
        var log = new LogService(_dir);
        try { throw new InvalidOperationException(); }
        catch (Exception ex) { log.Error("failed", ex); }
        var connection = new RdpHero.Models.RdpConnection { Name = "secret-name", Host = "srv01.corp.local" };
        log.Info($"{LogService.Tag(connection)}: connected");

        string content = File.ReadAllText(Directory.GetFiles(_dir, "*.log")[0]);
        Assert.Contains(nameof(LogService_LeavesOutSourcePathsAndHostnames), content); // the frame itself stays
        Assert.DoesNotContain(".cs", content);
        Assert.DoesNotContain("srv01", content);
        Assert.DoesNotContain("secret-name", content);
        Assert.Contains($"RDP {connection.Id.ToString("N")[..8]}: connected", content);
    }

    [Fact]
    public void LogService_WritesLevelsAndNeverThrows()
    {
        var log = new LogService(_dir);
        log.Debug("d");
        log.Info("i");
        log.Warn("w");
        log.Error("e", new InvalidOperationException("boom"));

        string content = File.ReadAllText(Directory.GetFiles(_dir, "*.log")[0]);
        Assert.Contains("[DEBUG]", content);
        Assert.Contains("[ERROR]", content);
        Assert.Contains("InvalidOperationException", content);
        Assert.DoesNotContain("boom", content);
    }
}