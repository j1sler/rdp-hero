using RdpHero.Models;

namespace RdpHero.Services;

/// <summary>
/// Deep-clones connection tree nodes (duplicate flow) and copies values
/// between nodes of the same type (edit dialog commit flow, which keeps
/// the original instance so open tabs stay in sync).
/// </summary>
public static class NodeCloner
{
    public static void CopyValues(ConnectionNode source, ConnectionNode target)
    {
        switch (source, target)
        {
            case (FolderNode s, FolderNode t):
                t.Name = s.Name;
                t.Environment = s.Environment;
                t.Rdp = s.Rdp?.Copy();
                t.Ssh = s.Ssh?.Copy();
                break;
            case (RdpConnection s, RdpConnection t):
                t.Name = s.Name;
                t.Host = s.Host;
                t.Port = s.Port;
                t.Username = s.Username;
                t.Domain = s.Domain;
                t.PassboltResourceId = s.PassboltResourceId;
                t.AccountId = s.AccountId;
                t.AskForCredentials = s.AskForCredentials;
                t.RemoteCredentialGuard = s.RemoteCredentialGuard;
                t.RestrictedAdmin = s.RestrictedAdmin;
                t.MultiMonitor = s.MultiMonitor;
                t.RedirectClipboard = s.RedirectClipboard;
                t.RedirectPrinters = s.RedirectPrinters;
                t.RedirectDrives = s.RedirectDrives;
                t.InheritSignIn = s.InheritSignIn;
                t.InheritPort = s.InheritPort;
                t.InheritSharing = s.InheritSharing;
                break;
            case (SshConnection s, SshConnection t):
                t.Name = s.Name;
                t.Host = s.Host;
                t.Port = s.Port;
                t.Username = s.Username;
                t.AskForCredentials = s.AskForCredentials;
                t.PassboltResourceId = s.PassboltResourceId;
                t.KeyFile = s.KeyFile;
                t.KeyPassphraseResourceId = s.KeyPassphraseResourceId;
                t.InheritSignIn = s.InheritSignIn;
                t.InheritPort = s.InheritPort;
                break;
            case (SerialConnection s, SerialConnection t):
                t.Name = s.Name;
                t.PortName = s.PortName;
                t.BaudRate = s.BaudRate;
                t.Parity = s.Parity;
                t.DataBits = s.DataBits;
                t.StopBits = s.StopBits;
                t.Handshake = s.Handshake;
                break;
            default:
                throw new NotSupportedException("Cannot copy values between mismatched node types");
        }
    }
    /// <summary>
    /// Copy for one connection attempt: same values and the same <see cref="ConnectionNode.Id"/>, so
    /// per-connection state (a picked Passbolt entry) is found again. Use <see cref="Clone"/> to duplicate.
    /// </summary>
    public static T Snapshot<T>(T node) where T : ConnectionNode => node switch
    {
        RdpConnection rdp => (T)(ConnectionNode)CloneRdp(rdp, rdp.Id),
        SshConnection ssh => (T)(ConnectionNode)CloneSsh(ssh, ssh.Id),
        _ => throw new NotSupportedException($"Cannot snapshot node type {node.GetType().Name}"),
    };

    public static ConnectionNode Clone(ConnectionNode node)
    {
        return node switch
        {
            FolderNode folder => CloneFolder(folder),
            RdpConnection rdp => CloneRdp(rdp),
            SshConnection ssh => CloneSsh(ssh),
            SerialConnection serial => CloneSerial(serial),
            _ => throw new NotSupportedException($"Cannot clone node type {node.GetType().Name}"),
        };
    }

    private static FolderNode CloneFolder(FolderNode folder)
    {
        var clone = new FolderNode(folder.Name) { Environment = folder.Environment, Rdp = folder.Rdp?.Copy(), Ssh = folder.Ssh?.Copy() };
        foreach (var child in folder.Children)
        {
            clone.Children.Add(Clone(child));
        }

        return clone;
    }

    private static RdpConnection CloneRdp(RdpConnection rdp, Guid? id = null) => new()
    {
        Id = id ?? Guid.NewGuid(),
        Name = rdp.Name,
        Host = rdp.Host,
        Port = rdp.Port,
        Username = rdp.Username,
        Domain = rdp.Domain,
        PassboltResourceId = rdp.PassboltResourceId,
        AccountId = rdp.AccountId,
        AskForCredentials = rdp.AskForCredentials,
        RemoteCredentialGuard = rdp.RemoteCredentialGuard,
        RestrictedAdmin = rdp.RestrictedAdmin,
        MultiMonitor = rdp.MultiMonitor,
        RedirectClipboard = rdp.RedirectClipboard,
        RedirectPrinters = rdp.RedirectPrinters,
        RedirectDrives = rdp.RedirectDrives,
        InheritSignIn = rdp.InheritSignIn,
        InheritPort = rdp.InheritPort,
        InheritSharing = rdp.InheritSharing,
    };

    private static SshConnection CloneSsh(SshConnection ssh, Guid? id = null) => new()
    {
        Id = id ?? Guid.NewGuid(),
        Name = ssh.Name,
        Host = ssh.Host,
        Port = ssh.Port,
        Username = ssh.Username,
        AskForCredentials = ssh.AskForCredentials,
        PassboltResourceId = ssh.PassboltResourceId,
        KeyFile = ssh.KeyFile,
        KeyPassphraseResourceId = ssh.KeyPassphraseResourceId,
        InheritSignIn = ssh.InheritSignIn,
        InheritPort = ssh.InheritPort,
    };

    private static SerialConnection CloneSerial(SerialConnection serial) => new()
    {
        Name = serial.Name,
        PortName = serial.PortName,
        BaudRate = serial.BaudRate,
        Parity = serial.Parity,
        DataBits = serial.DataBits,
        StopBits = serial.StopBits,
        Handshake = serial.Handshake,
    };
}