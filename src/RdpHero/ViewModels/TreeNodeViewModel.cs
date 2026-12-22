using System.Collections.ObjectModel;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using RdpHero.Models;
using RdpHero.Services;

namespace RdpHero.ViewModels;

/// <summary>
/// Display wrapper around a ConnectionNode for the TreeView.
/// Wrappers are rebuilt whenever the tree or the search query changes;
/// the underlying ConnectionNode instances are shared, so commands and
/// drag & drop always operate on the real model.
/// </summary>
public sealed class TreeNodeViewModel : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public ConnectionNode Node { get; }

    public ObservableCollection<TreeNodeViewModel> Children { get; } = new();

    private bool _isExpanded;

    public TreeNodeViewModel(ConnectionNode node)
    {
        Node = node;
    }

    public string Name => Node.Name;

    /// <summary>What the server or folder is used for, inherited or its own.</summary>
    public HostEnvironment Environment { get; init; }

    /// <summary>Its name, on the folder that sets it.</summary>
    public string EnvironmentLabel => Node is FolderNode { Environment: not HostEnvironment.None } folder ? folder.Environment.ToString() : "";

    public bool IsFolder => Node is FolderNode;

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded != value)
            {
                _isExpanded = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsExpanded)));
                ExpandedChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    public event EventHandler? ExpandedChanged;
}

/// <summary>
/// Remembers which folders the user collapsed. Folders default to expanded.
/// </summary>
public sealed class ExpansionTracker
{
    private readonly HashSet<Guid> _collapsed = new();

    public bool IsExpanded(Guid nodeId, bool forceExpanded) => forceExpanded || !_collapsed.Contains(nodeId);

    public void SetExpanded(Guid nodeId, bool expanded)
    {
        if (expanded)
        {
            _collapsed.Remove(nodeId);
        }
        else
        {
            _collapsed.Add(nodeId);
        }
    }
}

/// <summary>
/// Builds the display tree, optionally filtered by a search query.
/// Folders are kept when they match or when any descendant matches.
/// </summary>
public static class TreeFilter
{
    public static List<TreeNodeViewModel> Build(
        IReadOnlyList<ConnectionNode> nodes,
        string? query,
        ExpansionTracker expansion)
    {
        var hosts = FolderDefaults.HostEnvironments(nodes);
        var result = new List<TreeNodeViewModel>();
        foreach (var node in nodes)
        {
            var wrapped = Wrap(node, query, expansion, [], hosts);
            if (wrapped != null)
            {
                result.Add(wrapped);
            }
        }

        return result;
    }

    private static TreeNodeViewModel? Wrap(ConnectionNode node, string? query, ExpansionTracker expansion,
        IReadOnlyList<FolderNode> path, IReadOnlyDictionary<string, HostEnvironment> hosts)
    {
        if (node is FolderNode folder)
        {
            path = [folder, .. path];
            var childWrappers = new List<TreeNodeViewModel>();
            foreach (var child in folder.Children)
            {
                var wrapped = Wrap(child, query, expansion, path, hosts);
                if (wrapped != null)
                {
                    childWrappers.Add(wrapped);
                }
            }

            bool searching = !string.IsNullOrEmpty(query);
            if (searching && !Matches(node, query) && childWrappers.Count == 0)
            {
                return null;
            }

            var wrapper = new TreeNodeViewModel(folder) { Environment = FolderDefaults.EnvironmentOf(path) };
            foreach (var child in childWrappers)
            {
                wrapper.Children.Add(child);
            }

            // Auto-expand everything while searching so matches are visible.
            wrapper.IsExpanded = expansion.IsExpanded(folder.Id, forceExpanded: searching);
            return wrapper;
        }

        if (!string.IsNullOrEmpty(query) && !Matches(node, query))
        {
            return null;
        }

        return new TreeNodeViewModel(node) { Environment = FolderDefaults.EnvironmentOf(node, path, hosts) };
    }

    private static bool Matches(ConnectionNode node, string? query)
    {
        if (string.IsNullOrEmpty(query))
        {
            return true;
        }

        if (node.Name.Contains(query, System.StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return node switch
        {
            SshConnection ssh => Contains(ssh.Host) || ssh.Port.ToString().Contains(query),
            RdpConnection rdp => Contains(rdp.Host) || rdp.Port.ToString().Contains(query),
            SerialConnection serial => Contains(serial.PortName),
            _ => false,
        };

        bool Contains(string? value) =>
            !string.IsNullOrEmpty(value) && value.Contains(query, System.StringComparison.OrdinalIgnoreCase);
    }
}