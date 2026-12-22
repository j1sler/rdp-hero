using CommunityToolkit.Mvvm.ComponentModel;
using RdpHero.Models;
using RdpHero.Services;
using RdpHero.Services.Import;

namespace RdpHero.ViewModels;

/// <summary>What the user chose in the import assistant.</summary>
public sealed record ImportChoice(ImportSource Source, IReadOnlyList<ConnectionNode> Nodes, bool OwnList);

/// <summary>One line in the preview, with a check box. Folders are checked, unchecked or mixed.</summary>
public sealed class ImportItem : ObservableObject
{
    private readonly ImportItem? _parent;
    private readonly Action _changed;
    private bool? _isChecked;

    public ImportItem(ConnectionNode node, IReadOnlySet<string> existing, Action changed, ImportItem? parent = null)
    {
        Node = node;
        _parent = parent;
        _changed = changed;
        Children = node is FolderNode folder ? folder.Children.Select(c => new ImportItem(c, existing, changed, this)).ToList() : [];
        // With the port and username it takes from its folders.
        if (node is CredentialConnection connection) node = FolderDefaults.Resolve(connection, Folders());
        bool known = ConnectionImporter.Target(node) is { } target && existing.Contains(target);
        Detail = node switch
        {
            RdpConnection r => Describe(r.Host, r.Port, ImportReader.DefaultRdpPort, r.Username, known),
            SshConnection s => Describe(s.Host, s.Port, ImportReader.DefaultSshPort, s.Username, known),
            SerialConnection s => Describe($"{s.PortName}, {s.BaudRate} baud", 0, 0, null, known),
            _ => "",
        };
        _isChecked = Children.Count > 0 ? FromChildren() : !known;
    }

    private List<FolderNode> Folders()
    {
        var path = new List<FolderNode>();
        for (var above = _parent; above != null; above = above._parent) path.Add((FolderNode)above.Node);
        return path;
    }

    private static string Describe(string host, int port, int usual, string? user, bool known) =>
        host + (port == usual ? "" : $":{port}") + (string.IsNullOrEmpty(user) ? "" : $", {user}") + (known ? " (already in your list)" : "");

    public ConnectionNode Node { get; }

    public IReadOnlyList<ImportItem> Children { get; }

    public string Name => Node.Name;

    public string Detail { get; }

    /// <summary>Null: some of the folder's connections.</summary>
    public bool? IsChecked
    {
        get => _isChecked;
        set
        {
            SetDown(value ?? false); // clicking a mixed folder clears it
            _parent?.UpdateFromChildren();
            _changed(); // once per click, however many lines it changed
        }
    }

    private void SetDown(bool value)
    {
        SetProperty(ref _isChecked, value, nameof(IsChecked));
        foreach (var child in Children) child.SetDown(value);
    }

    private bool? FromChildren() =>
        Children.All(c => c._isChecked == true) ? true : Children.All(c => c._isChecked == false) ? false : null;

    private void UpdateFromChildren()
    {
        SetProperty(ref _isChecked, FromChildren(), nameof(IsChecked));
        _parent?.UpdateFromChildren();
    }

    /// <summary>Number of checked connections, without folders.</summary>
    public int Count => Node is FolderNode ? Children.Sum(c => c.Count) : _isChecked == true ? 1 : 0;

    /// <summary>The checked part of the tree; folders that end up empty are left out.</summary>
    public ConnectionNode? Selected()
    {
        if (Node is not FolderNode) return _isChecked == true ? Node : null;
        var folder = new FolderNode();
        NodeCloner.CopyValues(Node, folder);
        foreach (var child in Children)
            if (child.Selected() is { } node) folder.Children.Add(node);
        return folder.Children.Count > 0 ? folder : null;
    }
}

/// <summary>The import assistant: pick a source, look at its connections, choose.</summary>
public sealed class ImportViewModel : ObservableObject
{
    private readonly AppConfig _config;
    private readonly HashSet<string> _existing;
    private ImportSource? _source;
    private bool _ownList;

    public ImportViewModel(AppConfig config, IReadOnlyList<DetectedSource> detected)
    {
        _config = config;
        Detected = detected;
        _existing = ConnectionExport.Flatten(config.Connections).Select(ConnectionImporter.Target).OfType<string>().ToHashSet();
    }

    public IReadOnlyList<DetectedSource> Detected { get; }

    public bool HasDetected => Detected.Count > 0;

    public IReadOnlyList<ImportItem> Items { get; private set; } = [];

    public string Error { get; private set; } = "";

    public bool HasSource => _source != null;

    public string Title => _source == null ? "" : $"Connections in {_source.Name}";

    /// <summary>What will be missing, so nobody finds out later.</summary>
    public string Notes
    {
        get
        {
            if (_source == null) return "";
            var notes = new List<string>();
            if (Items.Count == 0) notes.Add("No connections that RDP Hero can use.");
            if (_source.Skipped.Count > 0)
                notes.Add("Left out: " + string.Join(", ", _source.Skipped.Select(s => $"{s.Value} {s.Key}")) + ".");
            if (_source.PartialDrives > 0)
                notes.Add($"Shared only some drives, which RDP Hero cannot do, so drive sharing is off: {_source.PartialDrives}.");
            if (_source.Gateways > 0)
                notes.Add($"Went through an RD Gateway, which RDP Hero does not support: {_source.Gateways}. These need a direct route to the server.");
            if (_source.Name != "RDP Hero") notes.Add("Passwords are never imported.");
            return string.Join(' ', notes);
        }
    }

    /// <summary>See <see cref="ConnectionImporter.Add"/>.</summary>
    public bool OwnList
    {
        get => _ownList;
        set { if (SetProperty(ref _ownList, value)) OnPropertyChanged(nameof(ReuseNote)); }
    }

    /// <summary>Which existing accounts the ticked connections would use, and where their passwords would go.</summary>
    public string ReuseNote
    {
        get
        {
            if (_source == null || !OwnList) return "";
            var chosen = Items.Select(i => i.Selected()).OfType<ConnectionNode>().ToList();
            static string List(IReadOnlyList<string> servers) =>
                string.Join(", ", servers.Take(5)) + (servers.Count > 5 ? $" and {servers.Count - 5} more" : "") + ".";
            var (accounts, pinned) = ConnectionImporter.StoredSignIns(_config, _source, chosen);
            var lines = accounts.Select(x => $"Your existing account {x.Account.DisplayName} will be used for: {List(x.Servers)}").ToList();
            if (pinned.Count > 0)
                lines.Add($"Passbolt entries named in the file will be used for: {List(pinned)}");
            return string.Join('\n', lines);
        }
    }

    public int Count { get; private set; }

    public bool IsLoading { get; private set; }

    public bool CanChoose => !IsLoading;

    public bool CanImport => Count > 0 && !IsLoading;

    public string ImportText => Count switch { 0 => "Import", 1 => "Import 1 connection", var n => $"Import {n} connections" };

    /// <summary>
    /// Reads on a worker thread. The list always starts as someone else's, also when it was found on this PC:
    /// only the user can say whose it is.
    /// </summary>
    public async Task LoadAsync(Func<ImportSource> read)
    {
        IsLoading = true;
        OnPropertyChanged(string.Empty); // every property
        try
        {
            var (source, items) = await Task.Run(() =>
            {
                var loaded = read();
                RemoveEmptyFolders(loaded.Items);
                return (loaded, loaded.Items.Select(n => new ImportItem(n, _existing, SelectionChanged)).ToList());
            });
            (_source, Items, Error) = (source, items, "");
        }
        catch (ImportException ex) { (_source, Items, Error) = (null, [], ex.Message); }
        finally
        {
            IsLoading = false;
            _ownList = false;
            Count = Items.Sum(i => i.Count);
            OnPropertyChanged(string.Empty);
        }
    }

    private void SelectionChanged()
    {
        Count = Items.Sum(i => i.Count);
        OnPropertyChanged(nameof(CanImport));
        OnPropertyChanged(nameof(ImportText));
        OnPropertyChanged(nameof(ReuseNote));
    }

    private static void RemoveEmptyFolders(IList<ConnectionNode> nodes)
    {
        for (int i = nodes.Count - 1; i >= 0; i--)
        {
            if (nodes[i] is not FolderNode folder) continue;
            RemoveEmptyFolders(folder.Children);
            if (folder.Children.Count == 0) nodes.RemoveAt(i);
        }
    }

    public ImportChoice? Choice() => _source == null || Count == 0 ? null
        : new ImportChoice(_source, Items.Select(i => i.Selected()).OfType<ConnectionNode>().ToList(), OwnList);
}
