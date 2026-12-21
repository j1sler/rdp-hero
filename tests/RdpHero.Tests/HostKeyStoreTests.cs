using System.IO;
using RdpHero.Services.Ssh;

namespace RdpHero.Tests;

public sealed class HostKeyStoreTests : IDisposable
{
    private readonly string _path;
    private readonly HostKeyStore _store;

    public HostKeyStoreTests()
    {
        _path = Path.Combine(Path.GetTempPath(), "rdphero-knownhosts-" + Guid.NewGuid().ToString("N") + ".json");
        _store = new HostKeyStore(_path);
    }

    public void Dispose()
    {
        try
        {
            File.Delete(_path);
            File.Delete(_path + ".lock");
        }
        catch
        {
            // best effort
        }
    }

    [Fact]
    public void UnknownHost_PromptAccept_StoredAndTrusted()
    {
        bool prompted = false;
        bool trusted = _store.Verify("box", 22, "abc123", "ssh-ed25519", (host, fp) =>
        {
            prompted = true;
            Assert.Equal("box:22", host);
            Assert.Equal("abc123", fp);
            return true;
        });

        Assert.True(trusted);
        Assert.True(prompted);
        Assert.True(_store.TryGetKnown("box", 22, out var stored));
        Assert.Equal("abc123", stored);
    }

    [Fact]
    public void UnknownHost_PromptReject_NotStored()
    {
        bool trusted = _store.Verify("box", 22, "abc123", "ssh-ed25519", (_, _) => false);

        Assert.False(trusted);
        Assert.False(_store.TryGetKnown("box", 22, out _));
    }

    [Fact]
    public void KnownHost_MatchingKey_TrustedWithoutPrompt()
    {
        _store.Add("box", 22, "abc123", "ssh-ed25519");
        bool prompted = false;

        bool trusted = _store.Verify("box", 22, "abc123", "ssh-ed25519", (_, _) =>
        {
            prompted = true;
            return true;
        });

        Assert.True(trusted);
        Assert.False(prompted);
    }

    [Fact]
    public void KnownHost_ChangedKey_HardBlockedWithoutPrompt()
    {
        _store.Add("box", 22, "abc123", "ssh-ed25519");
        bool prompted = false;

        bool trusted = _store.Verify("box", 22, "DIFFERENT", "ssh-ed25519", (_, _) =>
        {
            prompted = true;
            return true;
        });

        Assert.False(trusted, "a changed host key must never be accepted silently");
        Assert.False(prompted, "a mismatch must hard-block, not offer an escape hatch");
        _store.TryGetKnown("box", 22, out var stored);
        // The original key must stay on record for audit.
        Assert.Equal("abc123", stored);
    }

    [Fact]
    public void Store_PersistsAcrossInstances()
    {
        _store.Add("box", 2222, "fp", "ssh-rsa");

        var reopened = new HostKeyStore(_path);
        Assert.True(reopened.TryGetKnown("box", 2222, out var fp));
        Assert.Equal("fp", fp);
    }

    [Fact]
    public void Store_CorruptFile_BlocksTrust()
    {
        File.WriteAllText(_path, "not json {{{");
        var reopened = new HostKeyStore(_path);
        Assert.Throws<IOException>(() => reopened.Verify("box", 22, "xyz", "ssh-rsa", (_, _) => true));
        Assert.Equal("not json {{{", File.ReadAllText(_path));
    }

    [Fact]
    public void HostIsCaseInsensitiveButFingerprintIsExact()
    {
        _store.Add("Switch", 22, "AbCd", "ssh-ed25519");
        Assert.False(_store.Verify("SWITCH", 22, "abcd", "ssh-ed25519", (_, _) => true));
    }

    [Fact]
    public void TwoInstancesKeepEachOthersKeys()
    {
        var other = new HostKeyStore(_path); // a second RDP Hero, started before any key was saved
        _store.Add("one", 22, "fp-1", "ssh-ed25519");
        other.Add("two", 22, "fp-2", "ssh-ed25519");

        var reopened = new HostKeyStore(_path);
        Assert.True(reopened.TryGetKnown("one", 22, out _));
        Assert.True(reopened.TryGetKnown("two", 22, out _));
        // The other instance's key blocks a changed one here too, without a first-use prompt.
        Assert.False(other.Verify("one", 22, "CHANGED", "ssh-ed25519", (_, _) => throw new InvalidOperationException("prompted")));
    }

    [Fact]
    public void KeySavedElsewhereDuringThePromptWins()
    {
        var other = new HostKeyStore(_path);
        Assert.False(_store.Verify("box", 22, "mine", "ssh-ed25519", (_, _) =>
        {
            other.Add("box", 22, "theirs", "ssh-ed25519");
            return true;
        }));
        Assert.True(new HostKeyStore(_path).TryGetKnown("box", 22, out var saved));
        Assert.Equal("theirs", saved);
    }

    [Fact]
    public void FileThatDisappearsBlocksInsteadOfAskingAgain()
    {
        _store.Add("one", 22, "fp-1", "ssh-ed25519");
        File.Delete(_path);
        Assert.Throws<IOException>(() => _store.Verify("two", 22, "fp-2", "ssh-ed25519", (_, _) => true));
        Assert.False(File.Exists(_path)); // not recreated from what this instance remembers
        Assert.True(new HostKeyStore(_path).Verify("two", 22, "fp-2", "ssh-ed25519", (_, _) => true)); // after a restart
    }

    [Fact]
    public void LockAfterYesSavesNothing()
    {
        using var locked = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => _store.Verify("box", 22, "fp", "ssh-ed25519", (_, _) =>
        {
            locked.Cancel();
            return true;
        }, locked.Token));
        Assert.False(_store.TryGetKnown("box", 22, out _));
        Assert.False(File.Exists(_path));
    }

    [Fact]
    public void ParallelWritersLoseNothing()
    {
        Parallel.For(0, 40, i => new HostKeyStore(_path).Add($"host{i}", 22, $"fp{i}", "ssh-ed25519"));
        var all = new HostKeyStore(_path);
        for (int i = 0; i < 40; i++) Assert.True(all.TryGetKnown($"host{i}", 22, out _), $"host{i} was lost");
    }

    [Fact]
    public void Store_DifferentPortsAreDifferentKeys()
    {
        _store.Add("box", 22, "fp-22", "ssh-rsa");
        Assert.False(_store.TryGetKnown("box", 2222, out _));
    }
}