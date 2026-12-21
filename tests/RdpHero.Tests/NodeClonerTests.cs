using RdpHero.Models;
using RdpHero.Services;

namespace RdpHero.Tests;

public sealed class NodeClonerTests
{
    [Fact]
    public void Clone_Folder_DeepCopiesChildrenAndGetsNewId()
    {
        var folder = new FolderNode("Lab");
        folder.Children.Add(new SshConnection { Name = "a", Host = "h1" });
        var inner = new FolderNode("Inner");
        inner.Children.Add(new RdpConnection { Name = "b", Host = "h2" });
        folder.Children.Add(inner);

        var clone = Assert.IsType<FolderNode>(NodeCloner.Clone(folder));

        Assert.NotEqual(folder.Id, clone.Id);
        Assert.Equal(2, clone.Children.Count);
        Assert.Equal("a", Assert.IsType<SshConnection>(clone.Children[0]).Name);

        var clonedInner = Assert.IsType<FolderNode>(clone.Children[1]);
        Assert.NotEqual(inner.Id, clonedInner.Id);
        Assert.Single(clonedInner.Children);
    }

    [Fact]
    public void Clone_Ssh_CopiesAllFields()
    {
        var ssh = new SshConnection { Name = "s", Host = "host", Port = 2222, PassboltResourceId = "res" };
        var clone = Assert.IsType<SshConnection>(NodeCloner.Clone(ssh));
        Assert.Equal("s", clone.Name);
        Assert.Equal("host", clone.Host);
        Assert.Equal(2222, clone.Port);
        Assert.Equal("res", clone.PassboltResourceId);
    }

    [Fact]
    public void CopyValues_Rdp_CopiesEveryFieldOntoTarget()
    {
        var source = new RdpConnection
        {
            Name = "n", Host = "h", Port = 3390, Username = "u", Domain = "d",
            PassboltResourceId = "r", RemoteCredentialGuard = true, RestrictedAdmin = true,
            MultiMonitor = true, RedirectClipboard = false, RedirectPrinters = true, RedirectDrives = true,
        };
        var target = new RdpConnection();

        NodeCloner.CopyValues(source, target);

        Assert.Equal(source.Name, target.Name);
        Assert.Equal(source.Host, target.Host);
        Assert.Equal(source.Port, target.Port);
        Assert.Equal(source.Username, target.Username);
        Assert.Equal(source.Domain, target.Domain);
        Assert.Equal(source.PassboltResourceId, target.PassboltResourceId);
        Assert.True(target.RemoteCredentialGuard);
        Assert.True(target.RestrictedAdmin);
        Assert.True(target.MultiMonitor);
        Assert.False(target.RedirectClipboard);
        Assert.True(target.RedirectPrinters);
        Assert.True(target.RedirectDrives);
    }

    [Fact]
    public void CopyValues_MismatchedTypes_Throws()
    {
        Assert.Throws<NotSupportedException>(() =>
            NodeCloner.CopyValues(new SshConnection(), new RdpConnection()));
    }

    [Fact]
    public void CopyValues_Serial_CopiesSettings()
    {
        var source = new SerialConnection { Name = "p", PortName = "COM9", BaudRate = 19200 };
        var target = new SerialConnection();
        NodeCloner.CopyValues(source, target);
        Assert.Equal("COM9", target.PortName);
        Assert.Equal(19200, target.BaudRate);
    }
}