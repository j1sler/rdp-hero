using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace RdpHero.Models;

/// <summary>
/// A reusable sign-in identity, e.g. one domain user shared by many servers.
/// Holds no secret: the password comes from <see cref="PassboltResourceId"/>
/// or is typed once per unlocked session and kept in memory only.
/// </summary>
public sealed class CredentialAccount : ObservableObject
{
    private string _username = "";
    private string? _domain;
    private string? _label;
    private string? _passboltResourceId;

    [JsonInclude]
    public Guid Id { get; init; } = Guid.NewGuid();

    public string Username
    {
        get => _username;
        set { if (SetProperty(ref _username, value ?? "")) Changed(); }
    }

    public string? Domain
    {
        get => _domain;
        set { if (SetProperty(ref _domain, value)) Changed(); }
    }

    /// <summary>Optional friendly name, e.g. "Domain admin".</summary>
    public string? Label
    {
        get => _label;
        set { if (SetProperty(ref _label, value)) Changed(); }
    }

    /// <summary>Optional Passbolt resource holding this account's password.</summary>
    public string? PassboltResourceId
    {
        get => _passboltResourceId;
        set => SetProperty(ref _passboltResourceId, value);
    }

    /// <summary>DOMAIN\user, or just the username when no domain is set.</summary>
    [JsonIgnore]
    public string LoginName => string.IsNullOrWhiteSpace(Domain) ? Username : $"{Domain}\\{Username}";

    [JsonIgnore]
    public string DisplayName => string.IsNullOrWhiteSpace(Label) ? LoginName : $"{Label} ({LoginName})";

    private void Changed()
    {
        OnPropertyChanged(nameof(LoginName));
        OnPropertyChanged(nameof(DisplayName));
    }

    public override string ToString() => DisplayName;
}
