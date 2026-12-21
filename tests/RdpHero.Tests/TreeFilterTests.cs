using RdpHero.Models;
using RdpHero.ViewModels;

namespace RdpHero.Tests;

public sealed class TreeFilterTests
{
    private static (List<ConnectionNode> roots, FolderNode folder, SshConnection ssh, RdpConnection rdp) BuildTree()
    {
        var folder = new FolderNode("Lab");
        var ssh = new SshConnection { Name = "raspi", Host = "192.168.1.50" };
        var rdp = new RdpConnection { Name = "winbox", Host = "192.168.1.10" };
        folder.Children.Add(ssh);
        folder.Children.Add(rdp);
        var roots = new List<ConnectionNode> { folder, new SerialConnection { Name = "usb-adapter", PortName = "COM4" } };
        return (roots, folder, ssh, rdp);
    }

    [Fact]
    public void NoQuery_ReturnsEverything()
    {
        var (roots, _, _, _) = BuildTree();
        var built = TreeFilter.Build(roots, null, new ExpansionTracker());
        Assert.Equal(2, built.Count);
    }

    [Fact]
    public void Query_MatchesByName()
    {
        var (roots, _, _, _) = BuildTree();
        var built = TreeFilter.Build(roots, "winbox", new ExpansionTracker());
        Assert.Single(built);
        Assert.Equal("Lab", built[0].Name);
        Assert.Single(built[0].Children);
        Assert.Equal("winbox", built[0].Children[0].Name);
    }

    [Fact]
    public void Query_MatchesByHost()
    {
        var (roots, _, _, _) = BuildTree();
        var built = TreeFilter.Build(roots, "192.168.1.5", new ExpansionTracker());
        Assert.Single(built);
        Assert.Equal("Lab", built[0].Name);
        Assert.Equal("raspi", built[0].Children[0].Name);
    }

    [Fact]
    public void Query_KeepsFoldersWithMatchingDescendants()
    {
        var (roots, _, _, _) = BuildTree();
        var built = TreeFilter.Build(roots, "raspi", new ExpansionTracker());
        Assert.Single(built);
        Assert.Equal("Lab", built[0].Name);
        Assert.True(built[0].IsExpanded, "matches must be visible: folder auto-expands while searching");
        Assert.Single(built[0].Children);
    }

    [Fact]
    public void Query_DropsFoldersWithoutMatches()
    {
        var (roots, _, _, _) = BuildTree();
        var built = TreeFilter.Build(roots, "com4", new ExpansionTracker());
        Assert.Single(built);
        Assert.Equal("usb-adapter", built[0].Name);
    }

    [Fact]
    public void ExpansionTracker_CollapsedFolderStaysCollapsedWithoutQuery()
    {
        var (roots, folder, _, _) = BuildTree();
        var tracker = new ExpansionTracker();
        tracker.SetExpanded(folder.Id, expanded: false);

        var built = TreeFilter.Build(roots, null, tracker);
        Assert.False(built[0].IsExpanded);

        var searched = TreeFilter.Build(roots, "raspi", tracker);
        Assert.True(searched[0].IsExpanded, "search forces expansion even for collapsed folders");
    }
}