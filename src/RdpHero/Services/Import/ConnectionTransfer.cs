using System.IO;
using System.Text.Json;
using Microsoft.Win32;
using RdpHero.Models;

namespace RdpHero.Services.Import;

/// <summary>
/// File format of RDP Hero's own export: connections and the accounts they use. No passwords, no Passbolt
/// setup, no trusted servers or approvals: those belong to one PC and one person.
/// </summary>
public sealed class ConnectionExport
{
    public const string FormatName = "rdp-hero-connections";
    public const int CurrentVersion = 1;

    public string Format { get; set; } = "";

    public int Version { get; set; }

    public List<ConnectionNode>? Connections { get; set; }

    public List<CredentialAccount>? Accounts { get; set; }

    /// <summary>
    /// True when nothing would be lost at <paramref name="path"/>: no file yet, or an earlier export. Looks at the
    /// content, because config.json can be reached under more than one path (redirected or linked folders).
    /// </summary>
    public static bool MayReplace(string path)
    {
        if (!File.Exists(path)) return true;
        using var reader = new StreamReader(path);
        var start = new char[200]; // "Format" is the first property
        int length = reader.ReadBlock(start);
        return new string(start, 0, length).Contains($"\"{FormatName}\"", StringComparison.Ordinal);
    }

    /// <summary>Writes to a temporary file first, so a failure leaves an older export intact.</summary>
    public static void Write(AppConfig config, string path)
    {
        var used = Flatten(config.Connections).OfType<RdpConnection>().Select(c => c.AccountId).ToHashSet();
        var file = new ConnectionExport
        {
            Format = FormatName,
            Version = CurrentVersion,
            Connections = config.Connections.ToList(),
            Accounts = config.Accounts.Where(a => used.Contains(a.Id)).ToList(),
        };
        string temporary = $"{path}.{Guid.NewGuid():N}.tmp"; // not shared with another export into the same folder
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(file, ConfigService.JsonOptions));
            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temporary); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    public static IEnumerable<ConnectionNode> Flatten(IEnumerable<ConnectionNode> nodes) =>
        nodes.SelectMany(n => n is FolderNode f ? Flatten(f.Children) : [n]);
}

/// <summary>Limits of the connection tree.</summary>
public static class ConnectionTree
{
    /// <summary>Folders inside folders. Below what config.json can hold (<see cref="ConfigService.JsonOptions"/>).</summary>
    public const int MaxDepth = 100;

    /// <summary>Levels of folders in <paramref name="node"/>, itself included; 0 for a connection.</summary>
    public static int Height(ConnectionNode node) =>
        node is FolderNode folder ? 1 + folder.Children.Select(Height).DefaultIfEmpty().Max() : 0;

    /// <summary>Levels of folders from the top down to <paramref name="folder"/>; 0 for null or when it is not found.</summary>
    public static int Level(IEnumerable<ConnectionNode> nodes, FolderNode? folder)
    {
        if (folder == null) return 0;
        foreach (var candidate in nodes.OfType<FolderNode>())
        {
            if (candidate == folder) return 1;
            if (Level(candidate.Children, folder) is > 0 and var below) return below + 1;
        }
        return 0;
    }

    public static bool Fits(IEnumerable<ConnectionNode> tree, FolderNode? destination, ConnectionNode node) =>
        Level(tree, destination) + Height(node) <= MaxDepth;
}

/// <summary>Another connection manager found on this PC.</summary>
/// <param name="Read">Reads its connections; throws <see cref="ImportException"/>.</param>
public sealed record DetectedSource(string Name, Func<ImportSource> Read);

public static class ImportDetector
{
    private const string PuttySessions = @"Software\SimonTatham\PuTTY\Sessions";

    /// <summary>Only looks whether the files and keys exist; nothing is read before the user picks one.</summary>
    public static IReadOnlyList<DetectedSource> Find(string? appData = null)
    {
        appData ??= Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var found = new List<DetectedSource>();
        void File_(string name, params string[] path)
        {
            string file = Path.Combine([appData, .. path]);
            if (File.Exists(file)) found.Add(new DetectedSource(name, () => ImportReader.ReadFiles([file])));
        }
        File_("mRemoteNG", "mRemoteNG", "confCons.xml");
        File_("MobaXterm", "MobaXterm", "MobaXterm.ini");
        try
        {
            using var putty = Registry.CurrentUser.OpenSubKey(PuttySessions);
            if (putty?.SubKeyCount > 0) found.Add(new DetectedSource("PuTTY", ReadPutty));
        }
        catch (Exception ex) when (IsRegistryFailure(ex)) { } // not readable: not offered
        return found;
    }

    private static bool IsRegistryFailure(Exception ex) => ex is IOException or UnauthorizedAccessException or System.Security.SecurityException;

    private static ImportSource ReadPutty()
    {
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(PuttySessions);
            var sessions = new List<(string, Func<string, object?>)>();
            foreach (string name in (root?.GetSubKeyNames() ?? []).Take(ImportReader.MaxNodes + 1))
            {
                using var key = root!.OpenSubKey(name);
                if (key == null) continue;
                var values = ImportReader.PuttyValues.ToDictionary(v => v, v => key.GetValue(v));
                sessions.Add((name, setting => values.GetValueOrDefault(setting)));
            }
            return ImportReader.ReadPutty(sessions);
        }
        catch (Exception ex) when (IsRegistryFailure(ex))
        {
            throw new ImportException("The PuTTY sessions could not be read. " + ex.Message, ex);
        }
    }
}

/// <summary>
/// Turns what the user picked from an <see cref="ImportSource"/> into connections of this RDP Hero.
/// </summary>
public static class ConnectionImporter
{
    /// <summary>"rdp srv01:3389" and the like, to recognise connections that already exist.</summary>
    public static string? Target(ConnectionNode node) => node switch
    {
        RdpConnection r => $"rdp {r.Host.Trim().ToLowerInvariant()}:{r.Port}",
        SshConnection s => $"ssh {s.Host.Trim().ToLowerInvariant()}:{s.Port}",
        SerialConnection s => $"serial {s.PortName.Trim().ToLowerInvariant()}",
        _ => null,
    };

    /// <summary>
    /// Adds <paramref name="chosen"/> in a new folder and returns it.
    /// </summary>
    /// <param name="ownList">
    /// The user says this is their own list. Only then may it use saved accounts, Passbolt or the Windows sign-in,
    /// and share drives, printers or the clipboard. Otherwise every connection asks for its sign-in and shares
    /// nothing, whatever the user's defaults are: a list from someone else must not be able to get a saved
    /// password sent to a server of their choice, or this PC's drives opened to it.
    /// </param>
    public static FolderNode Add(AppConfig config, ImportSource source, IEnumerable<ConnectionNode> chosen, bool ownList)
    {
        var folder = new FolderNode($"Imported from {source.Name}");
        foreach (var node in chosen) folder.Children.Add(Convert(node));
        config.Connections.Add(folder);
        return folder;

        ConnectionNode Convert(ConnectionNode node)
        {
            if (node is FolderNode group)
            {
                var copy = new FolderNode(group.Name);
                foreach (var child in group.Children) copy.Children.Add(Convert(child));
                return copy;
            }
            var clone = NodeCloner.Clone(node); // a new id: the original may already be in the list
            if (clone is RdpConnection rdp) SetUp(rdp);
            else if (clone is SshConnection ssh && !ownList) (ssh.PassboltResourceId, ssh.AskForCredentials) = (null, true);
            return clone;
        }

        void SetUp(RdpConnection rdp)
        {
            var account = AccountFor(source, rdp);
            if (!ownList)
            {
                rdp.SetSignIn(RdpSignIn.Ask); // not Automatic: that searches Passbolt and uses the default account
                (rdp.Username, rdp.Domain) = (account?.Username, account?.Domain);
                (rdp.RedirectClipboard, rdp.RedirectDrives, rdp.RedirectPrinters) = (false, false, false);
                return;
            }
            if (rdp.SignIn == RdpSignIn.Account && account == null) rdp.SetSignIn(RdpSignIn.Automatic); // its account is not in the file
            else if (rdp.SignIn is RdpSignIn.Account or RdpSignIn.Automatic && account != null)
                UseAccount(rdp, Existing(config, account) ?? AddAccount(account));
        }

        static void UseAccount(RdpConnection rdp, CredentialAccount account)
        {
            rdp.SetSignIn(RdpSignIn.Account, account.Id);
            (rdp.Username, rdp.Domain) = (null, null);
        }

        CredentialAccount AddAccount(CredentialAccount wanted)
        {
            var added = new CredentialAccount
            {
                Username = wanted.Username, Domain = wanted.Domain, Label = wanted.Label, PassboltResourceId = wanted.PassboltResourceId,
            };
            config.Accounts.Add(added);
            return added;
        }
    }

    /// <summary>The account in the file, or one made from the connection's own username. Null without a username.</summary>
    private static CredentialAccount? AccountFor(ImportSource source, RdpConnection rdp)
    {
        if (source.Accounts.FirstOrDefault(a => a.Id == rdp.AccountId) is { } account) return account;
        if (string.IsNullOrEmpty(rdp.Username)) return null;
        var (user, domain) = LoginService.SplitLogin(rdp.Username, rdp.Domain);
        return new CredentialAccount { Username = user, Domain = domain };
    }

    // One account per username and domain, so its password is asked once and not per server.
    private static CredentialAccount? Existing(AppConfig config, CredentialAccount wanted)
    {
        static bool Same(string? a, string? b) => string.Equals(a?.Trim() ?? "", b?.Trim() ?? "", StringComparison.OrdinalIgnoreCase);
        return config.Accounts.FirstOrDefault(a => Same(a.Username, wanted.Username) && Same(a.Domain, wanted.Domain) &&
            (string.IsNullOrWhiteSpace(wanted.PassboltResourceId) || Same(a.PassboltResourceId, wanted.PassboltResourceId)));
    }

    /// <summary>
    /// The user's existing accounts that <paramref name="chosen"/> would sign in with as their own list, each with
    /// the servers that would get its password. Shown before importing.
    /// </summary>
    public static IReadOnlyList<(CredentialAccount Account, IReadOnlyList<string> Servers)> ReusedAccounts(
        AppConfig config, ImportSource source, IEnumerable<ConnectionNode> chosen)
    {
        // Thousands of connections usually share a few usernames: look each one up once.
        var known = new Dictionary<(string, string?, string?), CredentialAccount?>();
        CredentialAccount? Lookup(RdpConnection rdp)
        {
            if (AccountFor(source, rdp) is not { } wanted) return null;
            var key = (wanted.Username, wanted.Domain, wanted.PassboltResourceId);
            if (!known.TryGetValue(key, out var match)) known[key] = match = Existing(config, wanted);
            return match;
        }

        return ConnectionExport.Flatten(chosen).OfType<RdpConnection>()
            .Where(rdp => rdp.SignIn is RdpSignIn.Account or RdpSignIn.Automatic)
            .Select(rdp => (Account: Lookup(rdp), Server: $"{rdp.Host}:{rdp.Port}"))
            .Where(x => x.Account != null)
            .GroupBy(x => x.Account!)
            .Select(g => (g.Key, (IReadOnlyList<string>)g.Select(x => x.Server).Distinct(StringComparer.OrdinalIgnoreCase).ToList()))
            .ToList();
    }
}
