using System.IO;
using System.Net;
using RdpHero.Models;
using RdpHero.Services;
using RdpHero.Services.Passbolt;
using RdpHero.ViewModels;

namespace RdpHero.Tests;

/// <summary>The whole app without its windows, connected to a simulated Passbolt, with a clock that only moves by hand.</summary>
internal sealed class TestVault : IDisposable
{
    public const string Entry = "aaaaaaaa-0000-0000-0000-000000000001";

    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("rdphero-vault-");
    private readonly PassboltClient _client;

    public TestVault()
    {
        var config = new AppConfig
        {
            Passbolt = new() { ServerUrl = MockPassbolt.ExpectedDomain, UserId = "00000000-0000-4000-8000-000000000001", KeyImported = true },
        };
        var handler = Server.CreateHandler();
        var respond = handler.Responder!;
        handler.Responder = async (request, body) =>
        {
            OnRequest?.Invoke(request.RequestUri!.AbsolutePath);
            if (Answer != null) await Answer.Task;
            return request.RequestUri!.AbsolutePath == "/resources.json"
                ? MockHttpHandler.Json(HttpStatusCode.OK, new { body = Resources })
                : await respond(request, body);
        };
        _client = new PassboltClient(config.Passbolt, handler);
        Services = new AppServices(config, new ConfigService(_dir.FullName), new LogService(_dir.FullName), Dialogs, _client);
        Services.Passbolt.Clock = () => (long)Now.TotalMilliseconds;
        using var key = new SecretValue(TestKeys.User.SecretArmored);
        Services.KeyStore.Save(key);
    }

    public MockPassbolt Server { get; } = new() { RequireMatchingUserId = false };

    public FakeDialogService Dialogs { get; } = new() { ConfirmResponse = true, Passphrase = TestKeys.UserPassphrase };

    public AppServices Services { get; }

    public TimeSpan Now { get; set; } = TimeSpan.FromHours(1);

    public object[] Resources { get; set; } = [new { id = Entry, name = "srv01", username = "alice", uri = "ssh://srv01" }];

    public Action<string>? OnRequest { get; set; }

    /// <summary>Set to make the server take its time.</summary>
    public TaskCompletionSource? Answer { get; set; }

    /// <summary>What the timer of the app does every two seconds.</summary>
    public bool IsOpenAfter(double minutes)
    {
        Now += TimeSpan.FromMinutes(minutes);
        Services.LockPassboltIfDue();
        return Services.Passbolt.IsUnlocked;
    }

    public void Dispose()
    {
        Services.Passbolt.Dispose();
        _client.Dispose();
        try { _dir.Delete(true); } catch (IOException) { }
    }
}

public sealed class PassboltLockTests : IDisposable
{
    private static readonly SshConnection Ssh = new() { Name = "srv01", Host = "srv01", Port = 22 };

    private readonly TestVault _vault = new();

    private AppServices Services => _vault.Services;

    public void Dispose() => _vault.Dispose();

    private Task UnlockAsync(PassboltLock when)
    {
        Services.Config.Ui.PassboltLock = when;
        return Services.Passbolt.UnlockAsync();
    }

    [Theory]
    [InlineData(PassboltLock.AfterOneMinute, 1)]
    [InlineData(PassboltLock.AfterFiveMinutes, 5)]
    [InlineData(PassboltLock.AfterEachConnection, 1)] // unlocked by hand, and no connection followed
    public async Task MinutesCountFromTheLastUse(PassboltLock when, int minutes)
    {
        await UnlockAsync(when);
        Assert.True(_vault.IsOpenAfter(minutes - 0.1));
        await Services.Passbolt.ListEntriesAsync();
        Assert.True(_vault.IsOpenAfter(minutes - 0.1));
        Assert.False(_vault.IsOpenAfter(0.1));
    }

    /// <summary>The keys are not loaded into a process other programs can read unless the user says so, once.</summary>
    [Fact]
    public async Task WithoutFullProtectionUnlockingTakesAYes()
    {
        Services.Bootstrap.ProtectionProblem = "Something is missing.";
        _vault.Dialogs.ConfirmResponse = false;
        Assert.False(await Services.Bootstrap.EnsureReadyAsync());
        Assert.False(await Services.Bootstrap.EnsureReadyAsync()); // a No is not remembered
        Assert.Equal((2, 0), (_vault.Dialogs.ConfirmCount, _vault.Dialogs.PassphrasePromptCount));
        Assert.False(Services.Passbolt.IsUnlocked);
        Assert.StartsWith("Something is missing.", _vault.Dialogs.LastConfirmMessage);

        _vault.Dialogs.ConfirmResponse = true;
        Assert.True(await Services.Bootstrap.EnsureReadyAsync());
        Services.LockAll();
        int asked = _vault.Dialogs.ConfirmCount; // this one and the server's fingerprint
        Assert.True(await Services.Bootstrap.EnsureReadyAsync());
        Assert.Equal(asked, _vault.Dialogs.ConfirmCount);
    }

    [Fact]
    public async Task ALockDuringThatQuestionStopsTheUnlock()
    {
        Services.Bootstrap.ProtectionProblem = "Something is missing.";
        using var attempt = new CancellationTokenSource();
        _vault.Dialogs.OnConfirm = attempt.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Services.Bootstrap.EnsureReadyAsync(attempt.Token));
        Assert.Equal(0, _vault.Dialogs.PassphrasePromptCount);
        Assert.False(Services.Passbolt.IsUnlocked);
    }

    /// <summary>From the toolbar, settings and the editor: they pass no token, so only the lock itself can stop them.</summary>
    [Fact]
    public async Task AYesGivenAcrossALockDoesNotCount()
    {
        Services.Bootstrap.ProtectionProblem = "Something is missing.";
        _vault.Dialogs.OnConfirm = Services.LockAll;
        Assert.False(await Services.Bootstrap.EnsureReadyAsync());
        Assert.Equal((1, 0), (_vault.Dialogs.ConfirmCount, _vault.Dialogs.PassphrasePromptCount));
        _vault.Dialogs.OnConfirm = null;
        Assert.True(await Services.Bootstrap.EnsureReadyAsync());
        Assert.StartsWith("Something is missing.", _vault.Dialogs.ConfirmMessages[1]);
    }

    /// <summary>The same for the questions of the first setup: nothing is saved and no key is read.</summary>
    [Fact]
    public async Task SetupStopsWhenRdpHeroLocks()
    {
        Services.Config.Passbolt.UserId = null;
        _vault.Dialogs.InputResponse = Guid.NewGuid().ToString();
        _vault.Dialogs.OnInput = Services.LockAll;
        Assert.False(await Services.Bootstrap.EnsureReadyAsync());
        Assert.Null(Services.Config.Passbolt.UserId);
        Assert.Equal(0, _vault.Dialogs.PassphrasePromptCount);
    }

    /// <summary>Both tabs wait for one unlock: the question, the setup and the passphrase come once, whatever the answer is.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TwoTabsShareOneUnlock(bool answer)
    {
        Services.Bootstrap.ProtectionProblem = "Something is missing.";
        string user = Guid.NewGuid().ToString();
        Services.Config.Passbolt.UserId = null;
        _vault.Dialogs.InputResponse = user;
        _vault.Dialogs.ConfirmResponse = answer;
        var others = new List<Task<bool>>();
        void Another() { if (others.Count < 3) others.Add(Services.Bootstrap.EnsureReadyAsync()); }
        _vault.Dialogs.OnConfirm = _vault.Dialogs.OnInput = _vault.Dialogs.OnPassphrase = Another;

        Assert.Equal(answer, await Services.Bootstrap.EnsureReadyAsync());
        Assert.NotEmpty(others);
        Assert.All(await Task.WhenAll(others), ready => Assert.Equal(answer, ready));
        Assert.Equal(1, _vault.Dialogs.ConfirmMessages.Count(m => m.StartsWith("Something is missing.", StringComparison.Ordinal)));
        Assert.Equal((answer ? 1 : 0, answer ? 1 : 0), (_vault.Dialogs.InputPrompts.Count, _vault.Dialogs.PassphrasePromptCount));
        Assert.Equal((answer, answer ? user : null), (Services.Passbolt.IsUnlocked, Services.Config.Passbolt.UserId));
    }

    /// <summary>
    /// A question that a lock left behind belongs to the attempt before the lock. That one ends, and a new one asks again
    /// instead of taking over the old answer. A tab passes a token, the toolbar does not.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ANewAttemptDoesNotTakeOverAnAnswerFromBeforeTheLock(bool cancelled)
    {
        Services.Bootstrap.ProtectionProblem = "Something is missing.";
        using var old = new CancellationTokenSource();
        Task<bool>? fresh = null;
        _vault.Dialogs.OnConfirm = () =>
        {
            _vault.Dialogs.OnConfirm = null;
            Services.LockAll();
            if (cancelled) old.Cancel();
            fresh = Services.Bootstrap.EnsureReadyAsync();
        };
        var first = Services.Bootstrap.EnsureReadyAsync(old.Token);
        if (cancelled) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        else Assert.False(await first);
        Assert.True(await fresh!);
        Assert.Equal(2, _vault.Dialogs.ConfirmMessages.Count(m => m.StartsWith("Something is missing.", StringComparison.Ordinal)));
    }

    /// <summary>One tab is closed while it asks. The other one still wants to connect.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)] // its prompt was closed with it
    public async Task ACallerThatGivesUpDoesNotAnswerForTheOthers(bool typed)
    {
        if (!typed) _vault.Dialogs.Passphrase = null;
        using var closed = new CancellationTokenSource();
        Task<bool>? other = null;
        _vault.Dialogs.OnPassphrase = () =>
        {
            _vault.Dialogs.OnPassphrase = null;
            other = Services.Bootstrap.EnsureReadyAsync();
            closed.Cancel();
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            var first = Services.Bootstrap.EnsureReadyAsync(closed.Token);
            _vault.Dialogs.Passphrase = TestKeys.UserPassphrase; // for the other one
            await first;
        });
        Assert.True(await other!);
        Assert.Equal(2, _vault.Dialogs.PassphrasePromptCount);
    }

    [Fact]
    public async Task ALockDuringASetupNoticeOpensNothingElse()
    {
        Services.Config.Passbolt.KeyImported = false;
        _vault.Dialogs.OnNotice = Services.LockAll;
        Assert.False(await Services.Bootstrap.EnsureReadyAsync());
        Assert.Equal((1, 0, 0), (_vault.Dialogs.Notices.Count, _vault.Dialogs.PickFileCount, _vault.Dialogs.PassphrasePromptCount));
    }

    /// <summary>
    /// Saving fails and says so, and RDP Hero locks while that notice is open. An unlock that started after it would belong to the
    /// time after the lock and succeed.
    /// </summary>
    [Fact]
    public async Task ALockDuringTheNoticeOfAFailedSaveStopsTheUnlock()
    {
        Services.Config.Passbolt.UserId = null;
        _vault.Dialogs.InputResponse = Guid.NewGuid().ToString();
        _vault.Dialogs.OnNotice = Services.LockAll;
        using (new FileStream(Services.ConfigService.ConfigPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None)) // held by a scanner
            Assert.False(await Services.Bootstrap.EnsureReadyAsync());
        Assert.Equal("Save failed", _vault.Dialogs.Notices[0].Title);
        Assert.Single(_vault.Dialogs.Notices);
        Assert.Equal(0, _vault.Dialogs.PassphrasePromptCount);
        Assert.False(Services.Passbolt.IsUnlocked);
    }

    /// <summary>The lock closes the passphrase prompt. That is not a No from the user, so nothing is said about it.</summary>
    [Fact]
    public async Task APromptClosedByTheLockIsNotReported()
    {
        _vault.Dialogs.Passphrase = null;
        _vault.Dialogs.OnPassphrase = Services.LockAll;
        Assert.False(await Services.Bootstrap.EnsureReadyAsync());
        Assert.Empty(_vault.Dialogs.Notices);
    }

    /// <summary>A lock does not close every window of the setup. The other tabs must not wait for someone to do it.</summary>
    [Fact]
    public async Task ALockEndsTheOthersAtOnce()
    {
        Services.Config.Passbolt.UserId = null;
        _vault.Dialogs.InputResponse = Guid.NewGuid().ToString();
        bool? ended = null;
        _vault.Dialogs.OnInput = () =>
        {
            var other = Services.Bootstrap.EnsureReadyAsync();
            Services.LockAll();
            ended = SpinWait.SpinUntil(() => other.IsCompletedSuccessfully && !other.Result, TimeSpan.FromSeconds(5));
        };
        Assert.False(await Services.Bootstrap.EnsureReadyAsync());
        Assert.True(ended);
    }

    /// <summary>The unlock succeeded, but RDP Hero locked before anyone could use it.</summary>
    [Fact]
    public async Task ALockRightAfterTheUnlockIsNotReady()
    {
        void LockOnce()
        {
            if (!Services.Passbolt.IsUnlocked) return;
            Services.Passbolt.StateChanged -= LockOnce;
            Services.LockAll();
        }
        Services.Passbolt.StateChanged += LockOnce;
        Assert.False(await Services.Bootstrap.EnsureReadyAsync());
        Assert.False(Services.Passbolt.IsUnlocked);
    }

    [Fact]
    public async Task ReconnectingByItselfNeverAsksThatQuestion()
    {
        Services.Bootstrap.ProtectionProblem = "Something is missing.";
        await Assert.ThrowsAsync<UserNeededException>(() => Services.Login.GetSshCredentialAsync(Ssh, _ => { }, default, quiet: true));
        Assert.Equal(0, _vault.Dialogs.ConfirmCount);
    }

    [Fact]
    public async Task ByDefaultItLocksWithTheRest()
    {
        await UnlockAsync(default);
        Services.BeginSignIn(() => { }).Dispose();
        Assert.True(_vault.IsOpenAfter(10_000));
        Services.LockAll();
        Assert.False(Services.Passbolt.IsUnlocked);
    }

    [Fact]
    public async Task OnlyPassboltLocks()
    {
        var account = Guid.NewGuid();
        using (var typed = new SecretValue("pw")) Services.Credentials.SetPassword(account, typed);
        int generation = Services.Credentials.Generation, stopped = 0;
        using var reconnect = Services.BeginSignIn(() => stopped++, needsPassbolt: () => false);
        await UnlockAsync(PassboltLock.AfterOneMinute);

        Assert.False(_vault.IsOpenAfter(1)); // a tab that waits for its server does not keep it open
        using (var kept = Services.Credentials.TryGetPassword(account)) Assert.Equal("pw", kept!.Expose());
        Assert.Equal((generation, 0), (Services.Credentials.Generation, stopped));
    }

    [Fact]
    public async Task AfterEachConnectionItLocksOnceTheLastSignInEnds()
    {
        await UnlockAsync(PassboltLock.AfterEachConnection);
        var first = Services.BeginSignIn(() => { });
        var second = Services.BeginSignIn(() => { });
        first.Dispose();
        Assert.True(_vault.IsOpenAfter(60));
        second.Dispose();
        Assert.False(Services.Passbolt.IsUnlocked); // at once, not at the next tick
        second.Dispose(); // ending twice changes nothing

        // The connection before does not count against the next unlock.
        await UnlockAsync(PassboltLock.AfterEachConnection);
        Assert.True(_vault.IsOpenAfter(0));
    }

    [Theory]
    [InlineData(PassboltLock.AfterOneMinute)]
    [InlineData(PassboltLock.AfterFiveMinutes)]
    [InlineData(PassboltLock.AfterEachConnection)]
    public async Task ASignInIsNeverCutOff(PassboltLock when)
    {
        await UnlockAsync(when);
        _vault.Resources = [new { id = TestVault.Entry, name = "srv01", username = "alice", uri = "" }]; // not sure: opens the picker
        _vault.Dialogs.PickIndex = 0;
        bool open = false;
        _vault.Dialogs.OnPick = () => open = _vault.IsOpenAfter(30);
        _vault.OnRequest = _ => { if (!_vault.IsOpenAfter(30)) open = false; };
        using (Services.BeginSignIn(() => { }))
        {
            Assert.True(_vault.IsOpenAfter(30)); // for example at the certificate question
            using var credential = await Services.Login.GetSshCredentialAsync(Ssh, _ => { }, default);
            Assert.Equal("s3cret!42", credential!.Password.Expose());
            Assert.True(open);
        }
        Assert.Equal(1, _vault.Dialogs.PassphrasePromptCount);
        Assert.False(_vault.IsOpenAfter(30));
    }

    [Fact]
    public void OnlySignInsThatMayNeedPassboltKeepItOpen()
    {
        CredentialAccount typed = new() { Username = "alice" }, stored = new() { Username = "bob", PassboltResourceId = TestVault.Entry };
        Services.Config.Accounts.Add(typed);
        Services.Config.Accounts.Add(stored);
        bool Rdp(RdpSignIn mode, Guid? account = null, string? entry = null)
        {
            var rdp = new RdpConnection { Host = "srv01" };
            rdp.SetSignIn(mode, account, entry);
            return Services.Login.MayUsePassbolt(rdp);
        }
        Assert.True(Rdp(RdpSignIn.Automatic));
        Assert.True(Rdp(RdpSignIn.Passbolt, entry: TestVault.Entry));
        Assert.True(Rdp(RdpSignIn.Account, stored.Id));
        Assert.False(Rdp(RdpSignIn.Account, typed.Id));
        Assert.False(Rdp(RdpSignIn.Ask));
        Assert.False(Rdp(RdpSignIn.RemoteCredentialGuard));
        Assert.False(Rdp(RdpSignIn.RestrictedAdmin));
        Assert.True(Services.Login.MayUsePassbolt(Ssh));
        Assert.False(Services.Login.MayUsePassbolt(new SshConnection { Host = "srv01", AskForCredentials = true }));
        Assert.False(Services.Login.MayUsePassbolt(new SshConnection { Host = "srv01", KeyFile = @"C:\keys\id" }));
        Assert.True(Services.Login.MayUsePassbolt(new SshConnection { Host = "srv01", KeyFile = @"C:\keys\id", KeyPassphraseResourceId = TestVault.Entry }));
        Services.Config.Passbolt.KeyImported = false; // not set up: only the default account could need it
        Assert.False(Rdp(RdpSignIn.Automatic));
        Services.Config.DefaultAccountId = stored.Id;
        Assert.True(Rdp(RdpSignIn.Automatic));
    }

    /// <summary>The account gets a Passbolt entry while the server is still being checked.</summary>
    [Fact]
    public async Task AnAccountEditedDuringTheSignInCounts()
    {
        await UnlockAsync(PassboltLock.AfterEachConnection);
        var account = new CredentialAccount { Username = "alice" };
        Services.Config.Accounts.Add(account);
        var rdp = new RdpConnection { Host = "srv01" };
        rdp.SetSignIn(RdpSignIn.Account, account.Id);
        var signIn = Services.BeginSignIn(() => { }, () => Services.Login.MayUsePassbolt(rdp));
        account.PassboltResourceId = TestVault.Entry;
        Assert.True(_vault.IsOpenAfter(30));
        signIn.Dispose();
        Assert.False(Services.Passbolt.IsUnlocked);
    }

    [Fact]
    public async Task ARunningRequestIsNeverCutOff()
    {
        await UnlockAsync(PassboltLock.AfterOneMinute);
        _vault.Answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Services.Passbolt.ListEntriesAsync();
        var second = Services.Passbolt.ListEntriesAsync(); // waits for its turn
        Assert.True(_vault.IsOpenAfter(30));
        _vault.Answer.SetResult();
        Assert.Single((await first).Entries);
        Assert.Single((await second).Entries);
        Assert.True(_vault.IsOpenAfter(0.9)); // counted from the end of the last request
        Assert.False(_vault.IsOpenAfter(0.1));
    }

    [Fact]
    public async Task ASignInThatEndsDuringAnUnlockByHandDoesNotUndoIt()
    {
        var other = Services.BeginSignIn(() => { });
        _vault.Dialogs.OnPassphrase = () =>
        {
            other.Dispose();
            Assert.False(_vault.IsOpenAfter(30));
        };
        await UnlockAsync(PassboltLock.AfterEachConnection);
        Assert.True(_vault.IsOpenAfter(0));
    }

    [Fact]
    public async Task TheEditorKeepsItOpenBetweenUnlockAndSearch()
    {
        await UnlockAsync(PassboltLock.AfterEachConnection);
        var hold = Services.HoldPassbolt();
        Services.BeginSignIn(() => { }).Dispose(); // a tab connects meanwhile
        Assert.True(_vault.IsOpenAfter(30));
        hold.Dispose();
        hold.Dispose();
        Assert.False(Services.Passbolt.IsUnlocked);
        await UnlockAsync(PassboltLock.AfterEachConnection);
        using (Services.HoldPassbolt())
        {
            Services.LockAll(); // everything: nothing holds that up
            Assert.False(Services.Passbolt.IsUnlocked);
        }
    }

    /// <summary>With automatic, fixed and account sign-in: the user is needed, and nothing is asked.</summary>
    [Fact]
    public async Task ReconnectingWithALockedPassboltAsksNothing()
    {
        await UnlockAsync(PassboltLock.AfterEachConnection);
        Assert.False(_vault.IsOpenAfter(1));
        int prompts = _vault.Dialogs.PassphrasePromptCount;
        var account = new CredentialAccount { Username = "alice", PassboltResourceId = TestVault.Entry };
        Services.Config.Accounts.Add(account);
        Services.Config.DefaultAccountId = account.Id;
        RdpConnection automatic = new() { Host = "srv01" }, fixedEntry = new() { Host = "srv01" }, saved = new() { Host = "srv01" };
        fixedEntry.SetSignIn(RdpSignIn.Passbolt, passboltResourceId: TestVault.Entry);
        saved.SetSignIn(RdpSignIn.Account, account.Id);
        foreach (var rdp in new[] { automatic, fixedEntry, saved })
            await Assert.ThrowsAsync<UserNeededException>(() => Services.Login.GetRdpSignInAsync(rdp, _ => { }, default, quiet: true));
        await Assert.ThrowsAsync<UserNeededException>(() => Services.Login.GetSshCredentialAsync(Ssh, _ => { }, default, quiet: true));

        Assert.Equal(prompts, _vault.Dialogs.PassphrasePromptCount);
        Assert.Equal((0, 0, 0), (_vault.Dialogs.CredentialPrompts.Count, _vault.Dialogs.PickCount, _vault.Dialogs.Notices.Count));
        Assert.Equal(0, _vault.Server.SecretCount);
    }

    [Fact]
    public void TheSettingIsSavedAndOddValuesMeanTheDefault()
    {
        using var settings = new SettingsViewModel(Services);
        Assert.Equal(PassboltLock.WithEverything, settings.PassboltLock);
        Assert.Equal(Enum.GetValues<PassboltLock>().Order(), settings.PassboltLockChoices.Select(c => c.Value).Order());
        settings.PassboltLock = PassboltLock.AfterEachConnection;
        Assert.Equal(PassboltLock.AfterEachConnection, Services.ConfigService.Load().Ui.PassboltLock);

        File.WriteAllText(Services.ConfigService.ConfigPath, """{"Ui":{"PassboltLock":17}}""");
        Assert.Equal(PassboltLock.WithEverything, Services.ConfigService.Load().Ui.PassboltLock);
    }
}
