using System.Collections.Specialized;
using System.ComponentModel;
using RdpHero.Models;

namespace RdpHero.Services;

/// <summary>
/// Passwords typed for saved accounts, plus Passbolt matches the user picked,
/// kept in memory only until the app locks (idle, Windows lock, Lock button, exit).
/// Never persisted.
/// </summary>
public sealed class CredentialCache
{
    private readonly Dictionary<Guid, SecretValue> _passwords = new();
    private readonly Dictionary<string, string> _chosenResources = new(StringComparer.OrdinalIgnoreCase);

    public event Action? Changed;

    public bool IsEmpty => _passwords.Count == 0 && _chosenResources.Count == 0;

    /// <summary>Changes on every <see cref="Clear"/>, so a prompt that was open during a lock can tell.</summary>
    public int Generation { get; private set; }

    /// <summary>Returns a copy the caller owns and must dispose.</summary>
    public SecretValue? TryGetPassword(Guid accountId) =>
        _passwords.TryGetValue(accountId, out var secret) ? secret.Copy() : null;

    /// <summary>Stores a copy of <paramref name="password"/>; the caller keeps its own.</summary>
    public void SetPassword(Guid accountId, SecretValue password)
    {
        if (_passwords.Remove(accountId, out var old)) old.Dispose();
        _passwords[accountId] = password.Copy();
        Changed?.Invoke();
    }

    public void Forget(Guid accountId)
    {
        if (_passwords.Remove(accountId, out var old))
        {
            old.Dispose();
            Changed?.Invoke();
        }
    }

    /// <summary>
    /// The Passbolt entry the user picked for this connection at this exact endpoint
    /// (e.g. "rdp://srv01.lab.local:3389"); editing the host or port forgets it.
    /// </summary>
    public string? ChosenResource(Guid connectionId, string endpoint) =>
        _chosenResources.TryGetValue(Key(connectionId, endpoint), out var id) ? id : null;

    public void SetChosenResource(Guid connectionId, string endpoint, string resourceId)
    {
        _chosenResources[Key(connectionId, endpoint)] = resourceId;
        Changed?.Invoke();
    }

    public void ForgetChosenResource(Guid connectionId)
    {
        foreach (var key in _chosenResources.Keys.Where(k => k.StartsWith(connectionId + "|", StringComparison.Ordinal)).ToList())
            _chosenResources.Remove(key);
    }

    private static string Key(Guid connectionId, string endpoint) => $"{connectionId}|{endpoint}";

    /// <summary>
    /// Forgets an account's typed password as soon as its identity changes (username, domain,
    /// Passbolt entry) or it is deleted, so the old password is never sent for a different user.
    /// </summary>
    public void Watch(System.Collections.ObjectModel.ObservableCollection<CredentialAccount> accounts)
    {
        foreach (var account in accounts) account.PropertyChanged += OnAccountChanged;
        accounts.CollectionChanged += (_, e) =>
        {
            foreach (CredentialAccount removed in e.OldItems ?? Array.Empty<CredentialAccount>())
            {
                removed.PropertyChanged -= OnAccountChanged;
                Forget(removed.Id);
            }
            foreach (CredentialAccount added in e.NewItems ?? Array.Empty<CredentialAccount>())
                added.PropertyChanged += OnAccountChanged;
            if (e.Action == NotifyCollectionChangedAction.Reset) ClearPasswordsOnly();
        };
    }

    private void OnAccountChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is CredentialAccount account && e.PropertyName is nameof(CredentialAccount.Username)
                or nameof(CredentialAccount.Domain) or nameof(CredentialAccount.PassboltResourceId))
            Forget(account.Id);
    }

    private void ClearPasswordsOnly()
    {
        foreach (var secret in _passwords.Values) secret.Dispose();
        _passwords.Clear();
        Changed?.Invoke();
    }

    public void Clear()
    {
        Generation++;
        if (IsEmpty) return;
        foreach (var secret in _passwords.Values) secret.Dispose();
        _passwords.Clear();
        _chosenResources.Clear();
        Changed?.Invoke();
    }
}
