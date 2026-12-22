using RdpHero.Models;
using RdpHero.Services.Passbolt;

namespace RdpHero.Services;

/// <summary>
/// Settings that connections take from the folders they are in. A path lists those folders, innermost first.
/// Sessions connect with <see cref="Resolve"/>'s copy, never with the saved connection itself.
/// </summary>
public static class FolderDefaults
{
    /// <summary>Every connection in the tree with its folders, innermost first.</summary>
    public static IEnumerable<(ConnectionNode Node, IReadOnlyList<FolderNode> Path)> Walk(IEnumerable<ConnectionNode> nodes,
        IReadOnlyList<FolderNode>? path = null)
    {
        path ??= [];
        foreach (var node in nodes)
        {
            if (node is not FolderNode folder) yield return (node, path);
            else foreach (var below in Walk(folder.Children, [folder, .. path])) yield return below;
        }
    }

    /// <summary>The folders around <paramref name="node"/> (a folder or connection), innermost first. Empty when it is not in the tree.</summary>
    public static IReadOnlyList<FolderNode> PathOf(IEnumerable<ConnectionNode> tree, ConnectionNode node) => Find(tree, node) ?? [];

    private static List<FolderNode>? Find(IEnumerable<ConnectionNode> nodes, ConnectionNode wanted)
    {
        foreach (var node in nodes)
        {
            if (node == wanted) return [];
            if (node is FolderNode folder && Find(folder.Children, wanted) is { } path)
            {
                path.Add(folder);
                return path;
            }
        }
        return null;
    }

    public static HostEnvironment EnvironmentOf(IReadOnlyList<FolderNode> path) =>
        path.FirstOrDefault(f => f.Environment != HostEnvironment.None)?.Environment ?? HostEnvironment.None;

    /// <summary>
    /// The strictest environment of each host in the tree. A production server stays one when it is typed by hand
    /// or also saved somewhere else.
    /// </summary>
    public static IReadOnlyDictionary<string, HostEnvironment> HostEnvironments(IEnumerable<ConnectionNode> tree)
    {
        var strictest = new Dictionary<string, HostEnvironment>();
        foreach (var (node, path) in Walk(tree))
        {
            if (HostOf(node) is not { } host) continue;
            host = HostKey(host);
            var environment = EnvironmentOf(path);
            if (host.Length > 0 && environment > strictest.GetValueOrDefault(host)) strictest[host] = environment;
        }
        return strictest;
    }

    /// <summary>One spelling per host: also for the many ways to write an IPv6 address.</summary>
    public static string HostKey(string host)
    {
        host = ResourceMatcher.NormalizeHost(host);
        return System.Net.IPAddress.TryParse(host, out var address) ? address.ToString() : host;
    }

    /// <summary>What a connection counts as: its folders or its host, whichever is stricter.</summary>
    public static HostEnvironment EnvironmentOf(ConnectionNode node, IReadOnlyList<FolderNode> path,
        IReadOnlyDictionary<string, HostEnvironment> hosts)
    {
        var environment = EnvironmentOf(path);
        var byHost = HostOf(node) is { } host ? hosts.GetValueOrDefault(HostKey(host)) : HostEnvironment.None;
        return byHost > environment ? byHost : environment;
    }

    /// <summary>"srv01:3389" of a resolved connection.</summary>
    public static string ServerOf(CredentialConnection resolved) =>
        $"{HostOf(resolved)}:{(resolved is RdpConnection rdp ? rdp.Port : ((SshConnection)resolved).Port)}";

    private static string? HostOf(ConnectionNode node) => node switch { RdpConnection r => r.Host, SshConnection s => s.Host, _ => null };

    public static FolderNode? SignInFolder(IReadOnlyList<FolderNode> path, ConnectionNode node) => node is SshConnection
        ? path.FirstOrDefault(f => f.Ssh?.SetsSignIn == true)
        : path.FirstOrDefault(f => f.Rdp?.SignIn != null);

    public static FolderNode? PortFolder(IReadOnlyList<FolderNode> path, ConnectionNode node) => node is SshConnection
        ? path.FirstOrDefault(f => f.Ssh?.Port != null)
        : path.FirstOrDefault(f => f.Rdp?.Port != null);

    public static FolderNode? SharingFolder(IReadOnlyList<FolderNode> path) => path.FirstOrDefault(f => f.Rdp?.Sharing != null);

    /// <summary>
    /// A copy with the same id and every inherited value filled in. Something inherited that no folder sets (any
    /// more) becomes the plain default: automatic sign-in, standard port, nothing shared.
    /// </summary>
    public static T Resolve<T>(T connection, IReadOnlyList<FolderNode> path) where T : CredentialConnection
    {
        var copy = NodeCloner.Snapshot(connection);
        switch (copy)
        {
            case RdpConnection rdp:
                if (rdp.InheritSignIn)
                {
                    var from = SignInFolder(path, rdp)?.Rdp;
                    rdp.SetSignIn(from?.SignIn ?? RdpSignIn.Automatic, from?.AccountId, from?.PassboltResourceId);
                    (rdp.Username, rdp.Domain) = (from?.Username, from?.Domain);
                }
                if (rdp.InheritPort) rdp.Port = PortFolder(path, rdp)?.Rdp?.Port ?? 3389; // an impossible one fails to connect
                if (rdp.InheritSharing)
                {
                    (SharingFolder(path)?.Rdp?.Sharing ?? new RdpDefaults()).ApplyTo(rdp);
                    // Opening this PC's drives to a production server takes a choice for that very connection.
                    if (EnvironmentOf(path) == HostEnvironment.Production) rdp.RedirectDrives = false;
                }
                rdp.InheritSharing = false;
                break;
            case SshConnection ssh:
                if (ssh.InheritSignIn)
                {
                    var from = SignInFolder(path, ssh)?.Ssh;
                    ssh.AskForCredentials = from?.AskForCredentials ?? false;
                    (ssh.Username, ssh.PassboltResourceId) = (from?.Username, from?.PassboltResourceId);
                    (ssh.KeyFile, ssh.KeyPassphraseResourceId) = (from?.KeyFile, from?.KeyPassphraseResourceId);
                }
                if (ssh.InheritPort) ssh.Port = PortFolder(path, ssh)?.Ssh?.Port ?? 22;
                break;
        }
        (copy.InheritSignIn, copy.InheritPort) = (false, false);
        return copy;
    }

    /// <summary>
    /// The stored credential this resolved connection sends, for questions to the user; null when it asks, looks one
    /// up by host, or uses the Windows sign-in.
    /// </summary>
    public static string? StoredSignIn(CredentialConnection resolved, AppConfig config) => resolved switch
    {
        RdpConnection { SignIn: RdpSignIn.Account } rdp => $"the saved account {config.FindAccount(rdp.AccountId)?.LoginName}".TrimEnd(),
        RdpConnection { SignIn: RdpSignIn.Passbolt } rdp => $"the pinned Passbolt entry {rdp.PassboltResourceId}",
        // A key file: the server learns the public key, never the private one.
        SshConnection { AskForCredentials: true } or SshConnection { KeyFile: not null } => null,
        SshConnection ssh when !string.IsNullOrWhiteSpace(ssh.PassboltResourceId) => $"the pinned Passbolt entry {ssh.PassboltResourceId}",
        _ => null,
    };

    /// <summary>What decides which credential goes to which server. Equal keys: nothing new is sent anywhere.</summary>
    private static string Key(CredentialConnection resolved) => resolved switch
    {
        RdpConnection r => $"{r.SignIn}|{r.AccountId}|{r.PassboltResourceId}|{r.Host}|{r.Port}",
        SshConnection s => $"{s.AskForCredentials}|{s.PassboltResourceId}|{s.KeyFile}|{s.Host}|{s.Port}",
        _ => "",
    };

    /// <summary>Passbolt entries that hold a key's passphrase, now or earlier.</summary>
    public static HashSet<string> PassphraseEntries(AppConfig config)
    {
        static IEnumerable<string?> In(IEnumerable<ConnectionNode> nodes) => nodes.SelectMany(n => n switch
        {
            FolderNode f => In(f.Children).Append(f.Ssh?.KeyPassphraseResourceId),
            SshConnection s => [s.KeyPassphraseResourceId],
            _ => Enumerable.Empty<string?>(),
        });
        return In(config.Connections).Concat(config.PassphraseEntries).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Everything that decides where a resolved connection goes, who signs in and what is shared. Reconnecting by itself is
    /// only allowed while this is what the user started, so it includes what the saved account stands for right now.
    /// </summary>
    public static string AttemptKey(CredentialConnection resolved, AppConfig config) => string.Join('\n', resolved switch
    {
        RdpConnection r => new object?[]
        {
            Key(r), r.Username, r.Domain, r.RedirectClipboard, r.RedirectDrives, r.RedirectPrinters,
            // Automatic can use the default account.
            (r.SignIn == RdpSignIn.Automatic ? config.FindAccount(config.DefaultAccountId) : config.FindAccount(r.AccountId)) is { } a
                ? $"{a.Id}|{a.LoginName}|{a.PassboltResourceId}" : "",
        },
        SshConnection s => [Key(s), s.Username, s.KeyPassphraseResourceId],
        _ => [],
    });

    /// <summary>
    /// The question to ask when changing folders makes connections send a stored credential they did not send
    /// before, or null. <paramref name="before"/> and <paramref name="after"/> list the same connections.
    /// </summary>
    public static string? NewlySent(IEnumerable<(ConnectionNode Node, IReadOnlyList<FolderNode> Path)> before,
        IEnumerable<(ConnectionNode Node, IReadOnlyList<FolderNode> Path)> after, AppConfig config)
    {
        var old = new Dictionary<Guid, CredentialConnection>();
        foreach (var (node, path) in before)
            if (node is CredentialConnection connection) old[node.Id] = Resolve(connection, path);
        var changed = new List<(string Server, string SignIn)>();
        foreach (var (node, path) in after)
        {
            if (node is not CredentialConnection { } connection) continue;
            var resolved = Resolve(connection, path);
            var was = old.GetValueOrDefault(node.Id);
            string? signIn = StoredSignIn(resolved, config);
            // From a key to a password: until now nothing secret went to that server.
            if (signIn == null && was is SshConnection { KeyFile: not null } && resolved is SshConnection { KeyFile: null, AskForCredentials: false })
                signIn = "a password instead of the key file, from Passbolt or typed";
            if (signIn == null || (was != null && Key(was) == Key(resolved))) continue;
            changed.Add((ServerOf(resolved), signIn));
        }
        if (changed.Count == 0) return null;
        return "These servers will get a sign-in from the folder that they do not get now.\n\n" + string.Join("\n\n", changed.GroupBy(c => c.SignIn).Select(g =>
        {
            var servers = g.Select(c => c.Server).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            return $"With {g.Key}:\n" + string.Join(", ", servers.Take(10)) + (servers.Count > 10 ? $" and {servers.Count - 10} more" : "");
        })) + "\n\nContinue?";
    }
}
