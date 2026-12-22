using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RdpHero.Models;
using RdpHero.Services;
using RdpHero.Services.Import;
using RdpHero.Views;

namespace RdpHero.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private readonly AppServices _services;
    private readonly ExpansionTracker _expansion = new();

    public MainViewModel(AppServices services)
    {
        _services = services;
        services.Passbolt.StateChanged += () => OnPropertyChanged(nameof(VaultLabel));
        services.Credentials.Changed += () => OnPropertyChanged(nameof(VaultLabel));
        RebuildTree();
    }

    public ObservableCollection<TreeNodeViewModel> RootNodes { get; } = new();

    public ObservableCollection<TabItemViewModel> Tabs { get; } = new();

    /// <summary>Exposed for the shell (window size persistence etc.).</summary>
    public AppConfig Config => _services.Config;

    public string VaultLabel => _services.Passbolt.IsUnlocked ? "Lock Passbolt"
        : _services.Credentials.IsEmpty ? "Unlock Passbolt" : "Lock";

    [RelayCommand]
    private async Task ToggleVault()
    {
        if (_services.Passbolt.IsUnlocked || !_services.Credentials.IsEmpty) _services.LockAll();
        else
        {
            try { await _services.Bootstrap.EnsureReadyAsync(); }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _services.Log.Error("Unlock failed", ex);
                _services.Dialogs.Notice("Passbolt", "Unlock failed. Check the key and server settings.");
            }
        }
    }

    [RelayCommand]
    private void ManageAccounts()
    {
        _services.Dialogs.ManageAccounts(Config);
        SaveConfig();
    }

    [RelayCommand]
    private void OpenSettings()
    {
        var tab = Tabs.FirstOrDefault(item => item.Content is SettingsView);
        if (tab == null)
        {
            tab = new TabItemViewModel(new FolderNode("Settings")) { Content = new SettingsView(_services, ImportCommand, ExportCommand) };
            Tabs.Add(tab);
        }
        SelectedTab = tab;
    }

    [RelayCommand]
    private void Import()
    {
        if (_services.Dialogs.ImportConnections(Config) is not { } choice) return;
        var folder = ConnectionImporter.Add(Config, choice.Source, choice.Nodes, choice.OwnList);
        _expansion.SetExpanded(folder.Id, true);
        SearchQuery = "";
        RebuildTree();
        SaveConfig();
        int count = ConnectionExport.Flatten(folder.Children).Count();
        _services.Log.Info($"Imported {count} connections from {choice.Source.Name}.");
    }

    [RelayCommand]
    private void Export()
    {
        if (!ConnectionExport.Flatten(Config.Connections).Any())
        {
            _services.Dialogs.Notice("Export connections", "There are no connections to export yet.");
            return;
        }
        string? path = _services.Dialogs.PickSaveFile("Export connections", "RDP Hero connections (*.json)|*.json",
            $"rdp-hero-connections-{DateTime.Now:yyyy-MM-dd}.json");
        if (path == null) return;
        // Overwriting config.json or known_hosts.json with an export would lose the settings in them.
        if (string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), Path.GetFullPath(_services.ConfigService.ConfigDirectory).TrimEnd('\\'),
            StringComparison.OrdinalIgnoreCase))
        {
            _services.Dialogs.Notice("Export connections", "Choose another folder. This one holds RDP Hero's own settings.");
            return;
        }
        try
        {
            if (!ConnectionExport.MayReplace(path))
            {
                _services.Dialogs.Notice("Export connections", "That file is not an earlier export of RDP Hero, so it was left alone. Choose another name.");
                return;
            }
            ConnectionExport.Write(Config, path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _services.Log.Error("Export failed", ex);
            _services.Dialogs.Notice("Export connections", "The file could not be written. " + ex.Message);
            return;
        }
        _services.Dialogs.Notice("Export connections", "Exported. The file contains hostnames, usernames and Passbolt entry IDs, but no passwords. " +
            "Share it only with people who may know them.");
    }

    /// <summary>Called when the window is minimized.</summary>
    public void OnMinimized()
    {
        if (Config.Ui.LockOnMinimize) _services.LockAll();
    }

    /// <summary>False when the user wants to keep the live sessions among <paramref name="tabs"/>.</summary>
    public bool MayClose(IEnumerable<TabItemViewModel> tabs)
    {
        if (!Config.Ui.ConfirmClose) return true;
        var live = tabs.Where(tab => tab.IsConnected).ToList();
        return live.Count == 0 || _services.Dialogs.Confirm("Close connected sessions?", live.Count == 1
            ? $"{live[0].Title} is still connected. Close it?"
            : $"{live.Count} sessions are still connected. Close them all?");
    }

    [RelayCommand]
    private void PreviewTerminal()
    {
        var tab = Tabs.FirstOrDefault(item => item.Content is TerminalPreview);
        if (tab == null)
        {
            tab = new TabItemViewModel(new SshConnection { Name = "Offline terminal" })
            {
                Content = new TerminalPreview(_services)
            };
            Tabs.Add(tab);
        }
        SelectedTab = tab;
    }

    public void SaveConfig() => _services.SaveConfig();

    private string _searchQuery = "";

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            if (SetProperty(ref _searchQuery, value))
            {
                RebuildTree();
            }
        }
    }

    private TreeNodeViewModel? _selectedNode;

    public TreeNodeViewModel? SelectedNode
    {
        get => _selectedNode;
        set => SetProperty(ref _selectedNode, value);
    }

    private TabItemViewModel? _selectedTab;

    public TabItemViewModel? SelectedTab
    {
        get => _selectedTab;
        set => SetProperty(ref _selectedTab, value);
    }

    public void RebuildTree()
    {
        var built = TreeFilter.Build(_services.Config.Connections, SearchQuery, _expansion);
        RootNodes.Clear();
        foreach (var node in built)
        {
            SubscribeExpansion(node);
            RootNodes.Add(node);
        }
    }

    private void SubscribeExpansion(TreeNodeViewModel wrapper)
    {
        wrapper.ExpandedChanged += (s, _) =>
        {
            if (s is TreeNodeViewModel w)
            {
                _expansion.SetExpanded(w.Node.Id, w.IsExpanded);
            }
        };
        foreach (var child in wrapper.Children)
        {
            SubscribeExpansion(child);
        }
    }

    // ---------------------------------------------------------------- tabs

    public void OpenConnection(ConnectionNode node)
    {
        if (node is FolderNode)
        {
            return;
        }

        var existing = Tabs.FirstOrDefault(t => t.Connection.Id == node.Id);
        if (existing != null)
        {
            SelectedTab = existing;
            return;
        }

        var tab = new TabItemViewModel(node);
        tab.Content = SessionViewFactory.Create(node, _services);
        Tabs.Add(tab);
        SelectedTab = tab;
    }

    [RelayCommand]
    private void OpenSelected()
    {
        if (SelectedNode != null)
        {
            OpenConnection(SelectedNode.Node);
        }
    }

    [RelayCommand]
    private void CloseTab(TabItemViewModel? tab)
    {
        if (tab == null)
        {
            return;
        }

        if (!MayClose([tab])) return;
        int index = Tabs.IndexOf(tab);
        if (index < 0) return; // closed while the question was open
        Tabs.Remove(tab);
        tab.Dispose();
        if (Tabs.Count > 0)
        {
            SelectedTab = Tabs[Math.Min(index, Tabs.Count - 1)];
        }
    }

    [RelayCommand]
    private void CloseSelectedTab()
    {
        CloseTab(SelectedTab);
    }

    [RelayCommand]
    private void NextTab()
    {
        if (Tabs.Count == 0)
        {
            return;
        }

        int index = SelectedTab == null ? -1 : Tabs.IndexOf(SelectedTab);
        SelectedTab = Tabs[(index + 1) % Tabs.Count];
    }

    [RelayCommand]
    private void PrevTab()
    {
        if (Tabs.Count == 0)
        {
            return;
        }

        int index = SelectedTab == null ? 0 : Tabs.IndexOf(SelectedTab);
        SelectedTab = Tabs[(index - 1 + Tabs.Count) % Tabs.Count];
    }

    // ------------------------------------------------------- tree commands

    private FolderNode? GetTargetFolder()
    {
        var selected = SelectedNode?.Node;
        return selected switch
        {
            FolderNode folder => folder,
            ConnectionNode conn => FindParentFolder(_services.Config.Connections, conn),
            _ => null,
        };
    }

    private static FolderNode? FindParentFolder(System.Collections.Generic.IReadOnlyList<ConnectionNode> nodes, ConnectionNode target)
    {
        foreach (var node in nodes)
        {
            if (node is FolderNode folder)
            {
                if (folder.Children.Contains(target))
                {
                    return folder;
                }

                var found = FindParentFolder(folder.Children, target);
                if (found != null)
                {
                    return found;
                }
            }
        }

        return null;
    }

    private bool Fits(FolderNode? destination, ConnectionNode node)
    {
        if (ConnectionTree.Fits(Config.Connections, destination, node)) return true;
        _services.Dialogs.Notice("Too many folders", $"Folders can be nested {ConnectionTree.MaxDepth} levels deep.");
        return false;
    }

    private void AddToTarget(ConnectionNode node)
    {
        var target = GetTargetFolder();
        if (!Fits(target, node)) return;
        if (target != null)
        {
            target.Children.Add(node);
            _expansion.SetExpanded(target.Id, true);
        }
        else
        {
            _services.Config.Connections.Add(node);
        }

        SearchQuery = "";
        RebuildTree();
        _services.SaveConfig();
    }

    [RelayCommand]
    private void NewFolder()
    {
        var folder = new FolderNode("New folder");
        var name = _services.Dialogs.Input("New folder", "Folder name:", folder.Name);
        if (name != null)
        {
            folder.Name = name;
            AddToTarget(folder);
        }
    }

    [RelayCommand]
    private void NewRdpConnection()
    {
        CreateViaDialog(Config.RdpDefaults.ApplyTo(new RdpConnection { Name = "New RDP connection" }));
    }

    [RelayCommand]
    private void NewSshConnection()
    {
        CreateViaDialog(new SshConnection { Name = "New SSH connection" });
    }

    [RelayCommand]
    private void NewSerialConnection()
    {
        CreateViaDialog(new SerialConnection { Name = "New serial connection" });
    }

    private void CreateViaDialog(ConnectionNode node)
    {
        var edited = _services.Dialogs.EditConnection(node);
        if (edited != null)
        {
            AddToTarget(edited);
        }
    }

    [RelayCommand]
    private void EditSelected()
    {
        var node = SelectedNode?.Node;
        if (node == null)
        {
            return;
        }

        var edited = _services.Dialogs.EditConnection(node);
        if (edited != null)
        {
            NodeCloner.CopyValues(edited, node);
            RebuildTree();
            _services.SaveConfig();
        }
    }

    [RelayCommand]
    private void RenameSelected()
    {
        var node = SelectedNode?.Node;
        if (node == null)
        {
            return;
        }

        if (node is FolderNode)
        {
            var name = _services.Dialogs.Input("Rename folder", "Folder name:", node.Name);
            if (name != null)
            {
                node.Name = name;
                RebuildTree();
                _services.SaveConfig();
            }
        }
        else
        {
            EditSelected();
        }
    }

    [RelayCommand]
    private void DeleteSelected()
    {
        var node = SelectedNode?.Node;
        if (node == null)
        {
            return;
        }

        bool confirmed = _services.Dialogs.Confirm(
            "Delete",
            $"Delete '{node.Name}'?{(node is FolderNode ? " All items inside it will be deleted too." : "")}");
        if (!confirmed)
        {
            return;
        }

        RemoveNode(_services.Config.Connections, node);
        RebuildTree();
        _services.SaveConfig();
    }

    private static bool RemoveNode(System.Collections.Generic.IList<ConnectionNode> nodes, ConnectionNode node)
    {
        if (nodes.Contains(node))
        {
            nodes.Remove(node);
            return true;
        }

        foreach (var child in nodes.OfType<FolderNode>())
        {
            if (RemoveNode(child.Children, node))
            {
                return true;
            }
        }

        return false;
    }

    [RelayCommand]
    private void DuplicateSelected()
    {
        var node = SelectedNode?.Node;
        if (node == null)
        {
            return;
        }

        var clone = NodeCloner.Clone(node);
        clone.Name = node.Name + " (copy)";

        // Insert right after the original in whichever collection holds it.
        if (TryInsertAfter(_services.Config.Connections, node, clone))
        {
            RebuildTree();
            _services.SaveConfig();
        }
    }

    private static bool TryInsertAfter(System.Collections.Generic.IList<ConnectionNode> nodes, ConnectionNode target, ConnectionNode insert)
    {
        int index = nodes.IndexOf(target);
        if (index >= 0)
        {
            nodes.Insert(index + 1, insert);
            return true;
        }

        foreach (var folder in nodes.OfType<FolderNode>())
        {
            if (TryInsertAfter(folder.Children, target, insert))
            {
                return true;
            }
        }

        return false;
    }

    // ------------------------------------------------------ drag and drop

    /// <summary>
    /// Moves <paramref name="node"/> into <paramref name="target"/>'s folder
    /// (or next to it when the target is a connection; null target = root).
    /// Returns false when the move is invalid (e.g. folder into own descendant).
    /// </summary>
    public bool MoveNode(ConnectionNode node, TreeNodeViewModel? target)
    {
        if (target != null && target.Node == node)
        {
            return false;
        }

        FolderNode? destination = target?.Node switch
        {
            FolderNode folder => folder,
            ConnectionNode conn => FindParentFolder(_services.Config.Connections, conn),
            null => null,
        };

        // Reject cycles: the destination must not live inside the moved node.
        if (destination != null && ContainsNode(node, destination))
        {
            return false;
        }

        if (!Fits(destination, node)) return false;

        if (!RemoveNode(_services.Config.Connections, node))
        {
            return false;
        }

        if (destination != null)
        {
            if (target != null && target.Node is ConnectionNode sibling)
            {
                int index = destination.Children.IndexOf(sibling);
                destination.Children.Insert(index >= 0 ? index : destination.Children.Count, node);
            }
            else
            {
                destination.Children.Add(node);
            }
        }
        else
        {
            _services.Config.Connections.Add(node);
        }

        RebuildTree();
        _services.SaveConfig();
        return true;
    }

    private static bool ContainsNode(ConnectionNode ancestor, ConnectionNode possibleDescendant)
    {
        if (ancestor == possibleDescendant)
        {
            return true;
        }

        if (ancestor is FolderNode folder)
        {
            foreach (var child in folder.Children)
            {
                if (ContainsNode(child, possibleDescendant))
                {
                    return true;
                }
            }
        }

        return false;
    }
}