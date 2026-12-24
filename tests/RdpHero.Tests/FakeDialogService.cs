using RdpHero.Models;
using RdpHero.Services;

namespace RdpHero.Tests;

/// <summary>
/// UI-free <see cref="IDialogService"/> double. Every prompt result is
/// configurable; prompts are counted so tests can assert no dialog was shown
/// (e.g. on the wrong-passphrase path).
/// </summary>
internal sealed class FakeDialogService : IDialogService
{
    /// <summary>Passphrase returned by <see cref="PromptPassphrase"/>; null simulates cancel.</summary>
    public string? Passphrase { get; set; }

    public int PassphrasePromptCount { get; private set; }

    /// <summary>Value returned by <see cref="Input"/>; null simulates cancel.</summary>
    public string? InputResponse { get; set; }

    public bool ConfirmResponse { get; set; }

    /// <summary>Path returned by <see cref="PickFile"/>; null simulates cancel.</summary>
    public string? PickedFilePath { get; set; }


    public ConnectionNode? EditConnectionResponse { get; set; }

    public List<(string Title, string Message)> Notices { get; } = new();

    public List<string> InputPrompts { get; } = new();

    /// <summary>The node last passed to <see cref="EditConnection"/>.</summary>
    public ConnectionNode? LastEditedNode { get; private set; }

    public IReadOnlyList<FolderNode> LastFolders { get; private set; } = [];

    public ConnectionNode? EditConnection(ConnectionNode node, IReadOnlyList<FolderNode> folders)
    {
        LastEditedNode = node;
        LastFolders = folders;
        return EditConnectionResponse;
    }

    /// <summary>Runs while the fake prompt is "open", e.g. to simulate a Windows lock.</summary>
    public Action? OnInput { get; set; }

    public int PickFileCount { get; private set; }

    public string? Input(string title, string prompt, string initialValue)
    {
        InputPrompts.Add(prompt);
        OnInput?.Invoke();
        return InputResponse;
    }

    public int ConfirmCount { get; private set; }

    public string? LastConfirmMessage { get; private set; }

    public List<string> ConfirmMessages { get; } = [];

    /// <summary>Runs while the fake question is "open", e.g. to simulate a Windows lock.</summary>
    public Action? OnConfirm { get; set; }

    public bool Confirm(string title, string message)
    {
        ConfirmCount++;
        LastConfirmMessage = message;
        ConfirmMessages.Add(message);
        OnConfirm?.Invoke();
        return ConfirmResponse;
    }


    /// <summary>Runs while the fake passphrase prompt is "open".</summary>
    public Action? OnPassphrase { get; set; }

    public SecretValue? PromptPassphrase(string title, string message)
    {
        PassphrasePromptCount++;
        OnPassphrase?.Invoke();
        return Passphrase == null ? null : new SecretValue(Passphrase);
    }

    /// <summary>Runs while the fake notice is "open".</summary>
    public Action? OnNotice { get; set; }

    public void Notice(string title, string message)
    {
        Notices.Add((title, message));
        OnNotice?.Invoke();
    }

    public string? PickFile(string title, string filter)
    {
        PickFileCount++;
        return PickedFilePath;
    }

    /// <summary>Password returned by <see cref="PromptCredential"/>; null simulates cancel.</summary>
    public string? CredentialPassword { get; set; }

    /// <summary>Username returned by <see cref="PromptCredential"/>; null keeps the prefilled one.</summary>
    public string? CredentialUsername { get; set; }

    public List<(string Message, string Username, bool Editable)> CredentialPrompts { get; } = new();

    /// <summary>Runs while the fake prompt is "open", e.g. to simulate a Windows lock.</summary>
    public Action? OnPrompt { get; set; }

    public ManualCredential? PromptCredential(string title, string message, string username, bool usernameEditable)
    {
        CredentialPrompts.Add((message, username, usernameEditable));
        OnPrompt?.Invoke();
        return CredentialPassword == null ? null
            : new ManualCredential(CredentialUsername ?? username, new SecretValue(CredentialPassword));
    }

    /// <summary>Picks the match at this index; null simulates "none of these" (or Cancel with <see cref="PickCancels"/>).</summary>
    public int? PickIndex { get; set; }

    public bool PickCancels { get; set; }

    public int PickCount { get; private set; }

    /// <summary>Runs while the fake picker is "open", e.g. to simulate a Windows lock.</summary>
    public Action? OnPick { get; set; }

    public RdpHero.Services.Passbolt.PassboltMatch? PickPassboltEntry(string title, string message,
        IReadOnlyList<RdpHero.Services.Passbolt.PassboltMatch> matches, out bool cancelled)
    {
        PickCount++;
        OnPick?.Invoke();
        cancelled = PickIndex == null && PickCancels;
        return PickIndex is { } index ? matches[index] : null;
    }

    /// <summary>Path returned by <see cref="PickSaveFile"/>; null simulates cancel.</summary>
    public string? SaveFilePath { get; set; }

    public string? PickSaveFile(string title, string filter, string fileName) => SaveFilePath;

    /// <summary>Stands in for the user at the import assistant.</summary>
    public Func<AppConfig, RdpHero.ViewModels.ImportChoice?>? OnImport { get; set; }

    public RdpHero.ViewModels.ImportChoice? ImportConnections(AppConfig config) => OnImport?.Invoke(config);

    public int ManageAccountsCount { get; private set; }

    public void ManageAccounts(AppConfig config) => ManageAccountsCount++;
}
