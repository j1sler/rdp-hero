using System.Collections.ObjectModel;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace RdpHero.Models;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "$type")]
[JsonDerivedType(typeof(FolderNode), "folder")]
[JsonDerivedType(typeof(RdpConnection), "rdp")]
[JsonDerivedType(typeof(SshConnection), "ssh")]
[JsonDerivedType(typeof(SerialConnection), "serial")]
public abstract class ConnectionNode : ObservableObject
{
    [JsonInclude]
    public Guid Id { get; init; } = Guid.NewGuid();

    private string _name = "Untitled";
    public string Name
    {
        get => _name;
        set => SetProperty(ref _name, value ?? "Untitled"); // config.json can be edited by hand
    }

    private bool _isFavorite;

    /// <summary>Shown above the connection tree.</summary>
    public bool IsFavorite
    {
        get => _isFavorite;
        set => SetProperty(ref _isFavorite, value);
    }

    public abstract string KindLabel { get; }

    public override string ToString() => Name;
}

public sealed class FolderNode : ConnectionNode
{
    private ObservableCollection<ConnectionNode> _children = new();

    /// <summary>
    /// Settable so System.Text.Json can populate it on config load;
    /// never assign null.
    /// </summary>
    public ObservableCollection<ConnectionNode> Children
    {
        get => _children;
        set => SetProperty(ref _children, value ?? throw new ArgumentNullException(nameof(value)));
    }

    private HostEnvironment _environment;

    /// <summary>What the servers in here are used for; <see cref="HostEnvironment.None"/> leaves it to the folder above.</summary>
    public HostEnvironment Environment
    {
        get => _environment;
        set => SetProperty(ref _environment, Enum.IsDefined(value) ? value : HostEnvironment.None); // config.json can be edited by hand
    }

    /// <summary>Settings for the RDP connections in here, null for none.</summary>
    public FolderRdpSettings? Rdp { get; set; }

    /// <summary>Settings for the SSH connections in here, null for none.</summary>
    public FolderSshSettings? Ssh { get; set; }

    public override string KindLabel => "Folder";

    public FolderNode()
    {
        Name = "New folder";
    }

    public FolderNode(string name)
    {
        Name = name;
    }
}

public abstract class CredentialConnection : ConnectionNode
{
    private string? _passboltResourceId;

    /// <summary>
    /// Passbolt resource id whose secret fields hold the credentials for this
    /// connection. Never store passwords or keys here.
    /// </summary>
    public string? PassboltResourceId
    {
        get => _passboltResourceId;
        set => SetProperty(ref _passboltResourceId, value);
    }

    private bool _inheritSignIn;
    private bool _inheritPort;

    /// <summary>
    /// Take the sign-in from the nearest folder that sets one. The connection's own sign-in fields are then unused:
    /// read a connection through <see cref="Services.FolderDefaults"/> before connecting.
    /// </summary>
    public bool InheritSignIn
    {
        get => _inheritSignIn;
        set => SetProperty(ref _inheritSignIn, value);
    }

    /// <summary>Take the port from the nearest folder that sets one.</summary>
    public bool InheritPort
    {
        get => _inheritPort;
        set => SetProperty(ref _inheritPort, value);
    }
}

/// <summary>How an RDP connection obtains its sign-in.</summary>
public enum RdpSignIn
{
    /// <summary>Passbolt entry matching host or name, else the default account, else ask.</summary>
    Automatic,
    /// <summary>A saved <see cref="CredentialAccount"/> (<see cref="RdpConnection.AccountId"/>).</summary>
    Account,
    /// <summary>A fixed Passbolt resource (<see cref="CredentialConnection.PassboltResourceId"/>).</summary>
    Passbolt,
    /// <summary>Prompt for username and password on every connect.</summary>
    Ask,
    RemoteCredentialGuard,
    RestrictedAdmin,
}

public sealed class RdpConnection : CredentialConnection
{
    private Guid? _accountId;
    private bool _askForCredentials;

    /// <summary>Saved account to sign in with; null means automatic.</summary>
    public Guid? AccountId
    {
        get => _accountId;
        set => SetProperty(ref _accountId, value);
    }

    /// <summary>Prompt for a username and password on each connect.</summary>
    public bool AskForCredentials
    {
        get => _askForCredentials;
        set => SetProperty(ref _askForCredentials, value);
    }

    /// <summary>
    /// Effective sign-in mode. Derived from the stored fields so configs written
    /// before this property existed keep their behaviour.
    /// </summary>
    [JsonIgnore]
    public RdpSignIn SignIn
    {
        get
        {
            if (RemoteCredentialGuard) return RdpSignIn.RemoteCredentialGuard;
            if (RestrictedAdmin) return RdpSignIn.RestrictedAdmin;
            if (AskForCredentials) return RdpSignIn.Ask;
            if (!string.IsNullOrWhiteSpace(PassboltResourceId)) return RdpSignIn.Passbolt;
            if (AccountId != null) return RdpSignIn.Account;
            return RdpSignIn.Automatic;
        }
    }

    /// <summary>Sets every sign-in field consistently for <paramref name="mode"/>.</summary>
    public void SetSignIn(RdpSignIn mode, Guid? accountId = null, string? passboltResourceId = null)
    {
        RemoteCredentialGuard = mode == RdpSignIn.RemoteCredentialGuard;
        RestrictedAdmin = mode == RdpSignIn.RestrictedAdmin;
        AskForCredentials = mode == RdpSignIn.Ask;
        AccountId = mode == RdpSignIn.Account ? accountId : null;
        PassboltResourceId = mode == RdpSignIn.Passbolt ? passboltResourceId : null;
    }

    private string _host = "";
    private int _port = 3389;
    private string? _username;
    private string? _domain;
    private bool _remoteCredentialGuard;
    private bool _restrictedAdmin;
    private bool _multiMonitor;
    private bool _redirectClipboard; // opt-in: a copied password should not reach the server by accident
    private bool _redirectPrinters;
    private bool _redirectDrives;

    public string Host
    {
        get => _host;
        set => SetProperty(ref _host, value ?? "");
    }

    public int Port
    {
        get => _port;
        set => SetProperty(ref _port, value);
    }

    /// <summary>
    /// Optional explicit username. When empty, the username comes from the
    /// Passbolt resource at connect time.
    /// </summary>
    public string? Username
    {
        get => _username;
        set => SetProperty(ref _username, value);
    }

    public string? Domain
    {
        get => _domain;
        set => SetProperty(ref _domain, value);
    }

    public bool RemoteCredentialGuard
    {
        get => _remoteCredentialGuard;
        set => SetProperty(ref _remoteCredentialGuard, value);
    }

    public bool RestrictedAdmin
    {
        get => _restrictedAdmin;
        set => SetProperty(ref _restrictedAdmin, value);
    }

    public bool MultiMonitor
    {
        get => _multiMonitor;
        set => SetProperty(ref _multiMonitor, value);
    }

    public bool RedirectClipboard
    {
        get => _redirectClipboard;
        set => SetProperty(ref _redirectClipboard, value);
    }

    public bool RedirectPrinters
    {
        get => _redirectPrinters;
        set => SetProperty(ref _redirectPrinters, value);
    }

    public bool RedirectDrives
    {
        get => _redirectDrives;
        set => SetProperty(ref _redirectDrives, value);
    }

    private bool _inheritSharing;

    /// <summary>Take clipboard, printers, drives and monitors from the nearest folder that sets them.</summary>
    public bool InheritSharing
    {
        get => _inheritSharing;
        set => SetProperty(ref _inheritSharing, value);
    }

    public override string KindLabel => "RDP";
}

public sealed class SshConnection : CredentialConnection
{
    private string _host = "";
    private int _port = 22;
    private bool _askForCredentials;
    private string? _username;

    public string Host
    {
        get => _host;
        set => SetProperty(ref _host, value ?? "");
    }

    public int Port
    {
        get => _port;
        set => SetProperty(ref _port, value);
    }

    /// <summary>Always ask for username and password; never look in Passbolt.</summary>
    public bool AskForCredentials
    {
        get => _askForCredentials;
        set => SetProperty(ref _askForCredentials, value);
    }

    /// <summary>
    /// Optional. Fills in the sign-in prompt and replaces the username of a Passbolt entry.
    /// </summary>
    public string? Username
    {
        get => _username;
        set => SetProperty(ref _username, value);
    }

    private string? _keyFile;

    /// <summary>
    /// Path of a private key file to sign in with instead of a password. RDP Hero reads the file when it connects and
    /// keeps neither the key nor its passphrase. Never a password sign-in while this is not null.
    /// </summary>
    public string? KeyFile
    {
        get => _keyFile;
        set => SetProperty(ref _keyFile, KeyFilePath.ToStore(value));
    }

    private string? _keyPassphraseResourceId;

    /// <summary>
    /// Passbolt entry with the passphrase of <see cref="KeyFile"/>. Not <see cref="CredentialConnection.PassboltResourceId"/>:
    /// that one's password goes to the server, and a passphrase must never.
    /// </summary>
    public string? KeyPassphraseResourceId
    {
        get => _keyPassphraseResourceId;
        set => SetProperty(ref _keyPassphraseResourceId, KeyFilePath.EntryId(value));
    }

    public override string KindLabel => "SSH";
}

public sealed class SerialConnection : ConnectionNode
{
    private string _portName = "";
    private int _baudRate = 115200;
    private System.IO.Ports.Parity _parity = System.IO.Ports.Parity.None;
    private int _dataBits = 8;
    private System.IO.Ports.StopBits _stopBits = System.IO.Ports.StopBits.One;
    private System.IO.Ports.Handshake _handshake = System.IO.Ports.Handshake.None;

    public string PortName
    {
        get => _portName;
        set => SetProperty(ref _portName, value ?? "");
    }

    public int BaudRate
    {
        get => _baudRate;
        set => SetProperty(ref _baudRate, value);
    }

    public System.IO.Ports.Parity Parity
    {
        get => _parity;
        set => SetProperty(ref _parity, value);
    }

    public int DataBits
    {
        get => _dataBits;
        set => SetProperty(ref _dataBits, value);
    }

    public System.IO.Ports.StopBits StopBits
    {
        get => _stopBits;
        set => SetProperty(ref _stopBits, value);
    }

    public System.IO.Ports.Handshake Handshake
    {
        get => _handshake;
        set => SetProperty(ref _handshake, value);
    }

    public override string KindLabel => "Serial";
}