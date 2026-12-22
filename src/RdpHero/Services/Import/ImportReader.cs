using System.Globalization;
using System.IO;
using System.IO.Ports;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using RdpHero.Models;

namespace RdpHero.Services.Import;

/// <summary>The file cannot be imported; the message is meant for the user.</summary>
public sealed class ImportException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>What a file or another program contains, before the user has chosen anything.</summary>
public sealed class ImportSource(string name)
{
    /// <summary>Program the connections come from, e.g. "mRemoteNG".</summary>
    public string Name { get; } = name;

    public List<ConnectionNode> Items { get; } = new();

    /// <summary>Accounts that RDP Hero's own export refers to.</summary>
    public List<CredentialAccount> Accounts { get; } = new();

    /// <summary>Entries RDP Hero has no equivalent for, by kind ("VNC").</summary>
    public SortedDictionary<string, int> Skipped { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Connections that shared only some drives. RDP Hero can share all or none, so these share none.</summary>
    public int PartialDrives { get; set; }

    /// <summary>Connections that went through an RD Gateway, which RDP Hero does not support.</summary>
    public int Gateways { get; set; }

    public void Skip(string kind) => Skipped[kind] = Skipped.GetValueOrDefault(kind) + 1;
}

/// <summary>
/// Reads the connection lists of RDP Hero and other programs. Passwords, encrypted or not, are
/// skipped. Files are untrusted: no DTDs or external entities, bounded sizes, and every value is checked.
/// </summary>
public static class ImportReader
{
    private const long MaxFileBytes = 20 * 1024 * 1024;
    internal const int MaxNodes = 20_000;

    // RDP Hero's own exports: whatever it can export must come back.
    private const long MaxOwnFileBytes = 200 * 1024 * 1024;
    private const int MaxOwnNodes = 200_000;
    private const int MaxOwnFolderDepth = ConnectionTree.MaxDepth + 10;
    public const int DefaultRdpPort = 3389, DefaultSshPort = 22;

    /// <summary>Deeper folders are flattened: no real list needs them, and the tree must stay usable.</summary>
    internal const int MaxFolderDepth = 15;

    private static readonly HashSet<string> RdpFileKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "full address", "server port", "username", "domain", "redirectclipboard", "redirectprinters", "redirectdrives",
        "drivestoredirect", "use multimon", "gatewayhostname", "gatewayusagemethod", "remoteapplicationmode",
    };

    /// <summary>The only registry values read from a PuTTY session.</summary>
    internal static readonly string[] PuttyValues =
    [
        "Protocol", "HostName", "PortNumber", "UserName", "SerialLine", "SerialSpeed", "SerialDataBits", "SerialStopHalfbits",
        "SerialParity", "SerialFlowControl",
    ];

    public const string FileFilter =
        "All supported files|*.xml;*.rdg;*.rdp;*.mxtsessions;*.ini;*.json|" +
        "mRemoteNG (confCons.xml)|*.xml|Remote Desktop Connection Manager (*.rdg)|*.rdg|" +
        "Remote Desktop files (*.rdp)|*.rdp|MobaXterm (*.mxtsessions;*.ini)|*.mxtsessions;*.ini|RDP Hero (*.json)|*.json";

    /// <summary>One file of any supported kind, or several .rdp files.</summary>
    public static ImportSource ReadFiles(IReadOnlyList<string> paths)
    {
        if (paths.Count > 1 && !paths.All(p => Path.GetExtension(p).Equals(".rdp", StringComparison.OrdinalIgnoreCase)))
            throw new ImportException("Choose one file, or several .rdp files.");
        ImportSource? result = null;
        Tree? tree = null;
        bool own = Path.GetExtension(paths.FirstOrDefault() ?? "").Equals(".json", StringComparison.OrdinalIgnoreCase);
        long budget = own ? MaxOwnFileBytes : MaxFileBytes; // for all files together
        foreach (string path in paths)
        {
            byte[] data = ReadBytes(path, ref budget);
            string extension = Path.GetExtension(path).ToLowerInvariant();
            switch (extension)
            {
                case ".rdp":
                    result ??= new ImportSource("Remote Desktop files");
                    tree ??= new Tree(result);
                    ReadRdpFile(result, tree, Path.GetFileNameWithoutExtension(path), Decode(data));
                    break;
                case ".mxtsessions" or ".ini":
                    result = ReadMobaXterm(DecodeAnsi(data));
                    break;
                case ".json":
                    result = ReadOwn(Decode(data));
                    break;
                default:
                    result = ReadXml(Decode(data));
                    break;
            }
        }
        return result ?? throw new ImportException("Choose a file to import.");
    }

    // Counts while reading: the size reported beforehand can be out of date.
    private static byte[] ReadBytes(string path, ref long budget)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var data = new MemoryStream();
            var buffer = new byte[81920];
            int read;
            while ((read = file.Read(buffer)) > 0)
            {
                if ((budget -= read) < 0) throw new ImportException($"{Path.GetFileName(path)} is too large for a connection list.");
                data.Write(buffer, 0, read);
            }
            return data.ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ImportException($"{Path.GetFileName(path)} could not be read. {ex.Message}", ex);
        }
    }

    // Follows a byte-order mark (.rdp files are UTF-16), else UTF-8.
    private static string Decode(byte[] data)
    {
        using var reader = new StreamReader(new MemoryStream(data), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static string DecodeAnsi(byte[] data) => CodePagesEncodingProvider.Instance.GetEncoding(1252)!.GetString(data);

    // ------------------------------------------------------------- values

    /// <summary>A trimmed single-line value without control characters, or "" when it is unusable.</summary>
    private static string Clean(string? value, int maxLength = 255)
    {
        value = value?.Trim() ?? "";
        return value.Length > maxLength || value.Any(char.IsControl) ? "" : value;
    }

    private static string? CleanOrNull(string? value) => Clean(value) is { Length: > 0 } text ? text : null;

    private static int Port(string? value, int fallback) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int port) && port is > 0 and <= 65535 ? port : fallback;

    /// <summary>Splits "server:3390"; leaves names, addresses and bare IPv6 alone.</summary>
    private static (string Host, int Port) Endpoint(string? value, string? port, int fallback)
    {
        string host = Clean(value);
        int number = Port(port, fallback);
        int colon = host.LastIndexOf(':');
        bool single = colon > 0 && (host.IndexOf(':') == colon || host[colon - 1] == ']');
        if (single && Port(host[(colon + 1)..], 0) is > 0 and var own) (host, number) = (host[..colon], own);
        return (host.Trim('[', ']'), number);
    }

    /// <summary>
    /// "user@server" in a host field. Some lists have "user:password@server": the password is dropped right here.
    /// </summary>
    private static (string? User, string? Host) SplitUser(string? value)
    {
        int at = value?.LastIndexOf('@') ?? -1;
        if (at < 0) return (null, value);
        string user = value![..at];
        int scheme = user.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) user = user[(scheme + 3)..];
        int colon = user.IndexOf(':');
        return (CleanOrNull(colon < 0 ? user : user[..colon]), value[(at + 1)..]);
    }

    private static bool Flag(string? value) => value?.Trim().ToLowerInvariant() is "true" or "1" or "-1" or "yes";

    private static RdpConnection? Rdp(string? name, string? host, string? port, string? username, string? domain)
    {
        var (server, number) = Endpoint(SplitUser(host).Host, port, DefaultRdpPort);
        return server.Length == 0 ? null : new RdpConnection
        {
            Name = CleanOrNull(name) ?? server, Host = server, Port = number,
            Username = CleanOrNull(username), Domain = CleanOrNull(domain),
        };
    }

    private static SshConnection? Ssh(string? name, string? host, string? port, string? username)
    {
        (string? user, host) = SplitUser(host);
        username = CleanOrNull(username) ?? user;
        string text = Clean(host);
        var (server, number) = Endpoint(text, port, DefaultSshPort);
        return server.Length == 0 ? null : new SshConnection
        {
            Name = CleanOrNull(name) ?? server, Host = server, Port = number, Username = CleanOrNull(username),
        };
    }

    /// <summary>Adds nodes to folders, up to the depth and count limits.</summary>
    private sealed class Tree(ImportSource source, int maxDepth = MaxFolderDepth, int maxNodes = MaxNodes)
    {
        private int _count;

        public void Add(IList<ConnectionNode> parent, ConnectionNode? node, string kind)
        {
            if (node == null) source.Skip(kind + " without a host");
            else AddNode(parent, node);
        }

        /// <summary>The collection for the folder's children: the parent itself once folders are too deep.</summary>
        public IList<ConnectionNode> Folder(IList<ConnectionNode> parent, string? name, int depth)
        {
            if (depth > maxDepth) return parent;
            var folder = new FolderNode(CleanOrNull(name) ?? "Folder");
            AddNode(parent, folder);
            return folder.Children;
        }

        private void AddNode(IList<ConnectionNode> parent, ConnectionNode node)
        {
            if (++_count > maxNodes) throw new ImportException($"The file has more than {maxNodes:N0} entries.");
            parent.Add(node);
        }
    }

    // ------------------------------------------------------------- XML files

    private static ImportSource ReadXml(string text)
    {
        XElement root;
        try
        {
            using var reader = XmlReader.Create(new StringReader(text.TrimStart()),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            // Parsing nested elements is not recursive in LINQ to XML, but walking them below is.
            int deepest = 0;
            while (reader.Read())
                if ((deepest = Math.Max(deepest, reader.Depth)) > 500) throw new ImportException("The file is nested too deeply.");
            using var again = XmlReader.Create(new StringReader(text.TrimStart()),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            root = XElement.Load(again);
        }
        catch (XmlException ex)
        {
            // mRemoteNG's oldest "encrypt the whole file" option leaves no XML at all.
            throw new ImportException("This is not a readable connection file. If mRemoteNG encrypts the complete file, turn that off " +
                "under Tools > Options > Security, save, and import it again.", ex);
        }
        return root.Name.LocalName switch
        {
            "Connections" => ReadMRemoteNg(root),
            "RDCMan" => ReadRdcMan(root),
            _ => throw new ImportException("This XML file is not a connection list of mRemoteNG or Remote Desktop Connection Manager."),
        };
    }

    private static ImportSource ReadMRemoteNg(XElement root)
    {
        var source = new ImportSource("mRemoteNG");
        if (Flag((string?)root.Attribute("FullFileEncryption")) || (!root.HasElements && root.Value.Trim().Length > 0))
            throw new ImportException("mRemoteNG encrypted this file completely. Turn off \"Encrypt complete connection file\" " +
                "under Tools > Options > Security, save, and import it again. Passwords are not imported either way.");
        var tree = new Tree(source);

        // A value marked "Inherit..." comes from the folder above; mRemoteNG ignores the mark at the top level.
        static string? Value(XElement node, string name, string? mark = null)
        {
            while (Flag((string?)node.Attribute("Inherit" + (mark ?? name))) && node.Parent is { } parent && parent.Name.LocalName == "Node")
                node = parent;
            return (string?)node.Attribute(name);
        }

        void Walk(XElement parent, IList<ConnectionNode> target, int depth)
        {
            foreach (var node in parent.Elements().Where(e => e.Name.LocalName == "Node"))
            {
                string? name = (string?)node.Attribute("Name");
                if ((string?)node.Attribute("Type") == "Container")
                {
                    Walk(node, tree.Folder(target, name, depth), depth + 1);
                    continue;
                }
                string? host = (string?)node.Attribute("Hostname"), port = Value(node, "Port"), user = Value(node, "Username");
                string protocol = Value(node, "Protocol") ?? "RDP";
                switch (protocol)
                {
                    case "RDP":
                        var rdp = Rdp(name, host, port, user, Value(node, "Domain"));
                        if (rdp != null)
                        {
                            // Older files: true or false. Newer: None, Local, All or Custom.
                            switch (Value(node, "RedirectDiskDrives")?.ToLowerInvariant())
                            {
                                case "true" or "all": rdp.RedirectDrives = true; break;
                                case "local" or "custom": source.PartialDrives++; break;
                            }
                            rdp.RedirectPrinters = Flag(Value(node, "RedirectPrinters"));
                            rdp.RedirectClipboard = Flag(Value(node, "RedirectClipboard"));
                            if (Flag(Value(node, "UseRCG"))) rdp.RemoteCredentialGuard = true;
                            else if (Flag(Value(node, "UseRestrictedAdmin"))) rdp.RestrictedAdmin = true;
                            if (Value(node, "RDGatewayUsageMethod") is not (null or "" or "Never")) source.Gateways++;
                        }
                        tree.Add(target, rdp, protocol);
                        break;
                    case "SSH1" or "SSH2":
                        tree.Add(target, Ssh(name, host, port, user), "SSH");
                        break;
                    default:
                        source.Skip(Clean(protocol, 30) is { Length: > 0 } kind ? kind : "Unknown");
                        break;
                }
            }
        }

        Walk(root, source.Items, 1);
        return source;
    }

    private static ImportSource ReadRdcMan(XElement root)
    {
        var source = new ImportSource("Remote Desktop Connection Manager");
        var tree = new Tree(source);

        // Version 2.2 keeps a group's settings inside <properties> and a server's directly below it; 2.7 and
        // newer swap that. Looking in both places covers either.
        static XElement? Part(XElement node, string name) => node.Element(name) ?? node.Element("properties")?.Element(name);
        static XElement? Section(XElement node, string name)
        {
            for (XElement? at = node; at != null && at.Name.LocalName != "RDCMan"; at = at.Parent)
                if (Part(at, name) is { } section && (string?)section.Attribute("inherit") == "None") return section;
            return null;
        }

        var profiles = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var profile in root.Descendants("credentialsProfile"))
            if (profile.Element("profileName")?.Value is { Length: > 0 } key) profiles.TryAdd(key, profile);

        void Walk(XElement parent, IList<ConnectionNode> target, int depth)
        {
            foreach (var node in parent.Elements())
            {
                if (node.Name.LocalName == "group")
                {
                    Walk(node, tree.Folder(target, Part(node, "name")?.Value, depth), depth + 1);
                    continue;
                }
                if (node.Name.LocalName != "server") continue;
                var logon = Section(node, "logonCredentials");
                if (logon?.Element("profileName")?.Value is { Length: > 0 } used && profiles.TryGetValue(used, out var shared)) logon = shared;
                string? host = Part(node, "name")?.Value;
                var rdp = Rdp(Part(node, "displayName")?.Value, host, Section(node, "connectionSettings")?.Element("port")?.Value,
                    logon?.Element("userName")?.Value, logon?.Element("domain")?.Value);
                if (rdp != null && Section(node, "localResources") is { } local)
                {
                    rdp.RedirectClipboard = Flag(local.Element("redirectClipboard")?.Value);
                    // Newer versions list the chosen drives.
                    if (Flag(local.Element("redirectDrives")?.Value))
                    {
                        if (local.Element("redirectDrivesList")?.HasElements == true) source.PartialDrives++;
                        else rdp.RedirectDrives = true;
                    }
                    rdp.RedirectPrinters = Flag(local.Element("redirectPrinters")?.Value);
                }
                if (rdp != null && Flag(Section(node, "gatewaySettings")?.Element("enabled")?.Value)) source.Gateways++;
                tree.Add(target, rdp, "RDP");
            }
        }

        foreach (var file in root.Elements("file")) Walk(file, source.Items, 1);
        return source;
    }

    // ------------------------------------------------------------- .rdp

    private static void ReadRdpFile(ImportSource source, Tree tree, string name, string text)
    {
        // "name:type:value", one per line. Others, such as the encrypted password, are dropped here.
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var lines = new StringReader(text);
        while (lines.ReadLine() is { } line)
        {
            string[] parts = line.Trim().Split(':', 3);
            if (parts.Length == 3 && RdpFileKeys.Contains(parts[0].Trim())) values[parts[0].Trim()] = parts[2].Trim();
        }
        string? Get(string key) => values.GetValueOrDefault(key);

        if (Flag(Get("remoteapplicationmode")))
        {
            source.Skip("RemoteApp");
            return;
        }
        var rdp = Rdp(name, Get("full address"), Get("server port"), Get("username"), Get("domain"));
        if (rdp != null)
        {
            rdp.RedirectClipboard = Flag(Get("redirectclipboard"));
            rdp.RedirectPrinters = Flag(Get("redirectprinters"));
            // "*" is every drive; anything else is a selection.
            string drives = Get("drivestoredirect")?.TrimEnd(';') ?? "";
            rdp.RedirectDrives = drives == "*" || (drives.Length == 0 && Flag(Get("redirectdrives")));
            if (drives.Length > 0 && !rdp.RedirectDrives) source.PartialDrives++;
            rdp.MultiMonitor = Flag(Get("use multimon"));
            if (!string.IsNullOrEmpty(Get("gatewayhostname")) && Get("gatewayusagemethod") is "1" or "2") source.Gateways++;
        }
        tree.Add(source.Items, rdp, "RDP");
    }

    // ------------------------------------------------------------- MobaXterm

    /// <summary>
    /// MobaXterm.ini or an exported .mxtsessions file. The format is undocumented; the field positions follow
    /// https://gist.github.com/Ruzgfpegk/ab597838e4abbe8de30d7224afd062ea.
    /// </summary>
    internal static ImportSource ReadMobaXterm(string text)
    {
        var source = new ImportSource("MobaXterm");
        var tree = new Tree(source);
        var folders = new Dictionary<string, IList<ConnectionNode>>(StringComparer.OrdinalIgnoreCase) { [""] = source.Items };
        IList<ConnectionNode>? target = null; // null outside the [Bookmarks...] sections
        bool found = false;

        IList<ConnectionNode> FolderFor(string path)
        {
            string at = "";
            int depth = 0;
            // The rest of an absurdly deep path stays unsplit and is dropped.
            foreach (string part in path.Split('\\', MaxFolderDepth + 1, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(MaxFolderDepth))
            {
                var parent = folders[at];
                at += "\\" + part;
                if (!folders.ContainsKey(at)) folders[at] = tree.Folder(parent, part, ++depth);
                else depth++;
            }
            return folders[at];
        }

        using var lines = new StringReader(text);
        while (lines.ReadLine() is { } line)
        {
            if (line.StartsWith('['))
            {
                bool bookmarks = line.StartsWith("[Bookmarks", StringComparison.OrdinalIgnoreCase);
                found |= bookmarks;
                target = bookmarks ? source.Items : null;
                continue;
            }
            int equals = line.IndexOf('=');
            if (target == null || equals <= 0) continue;
            string name = line[..equals], value = line[(equals + 1)..];
            if (name == "SubRep") { target = FolderFor(value); continue; }
            if (name == "ImgNum") continue;

            // <prefix>#<icon>#<type>%<host>%<port>%<user>%...#<terminal settings>#...
            string[] groups = value.Split('#', 5);
            if (groups.Length < 3) continue;
            string[] f = groups[2].Split('%', 40);
            string? Field(int index) => index < f.Length ? f[index] : null;
            // "<default>" is a setting of MobaXterm, "[name]" one of its stored logins.
            string? user = Field(3) is { Length: > 0 } login && login[0] is not ('<' or '[') ? login : null;
            switch (f[0].Trim())
            {
                case "0":
                    tree.Add(target, Ssh(name, Field(1), Field(2), user), "SSH");
                    break;
                case "4":
                    var rdp = Rdp(name, Field(1), Field(2), user, null);
                    if (rdp != null)
                    {
                        rdp.RedirectDrives = Flag(Field(6));
                        rdp.RedirectPrinters = Flag(Field(7));
                        rdp.RedirectClipboard = Flag(Field(19));
                        string features = Field(31)?.Split(',')[0] ?? "";
                        rdp.MultiMonitor = features.Length > 4 && features[4] == '1';
                        if (features.Length > 1 && features[1] == '1') rdp.RemoteCredentialGuard = true;
                        else if (features.Length > 5 && features[5] == '1') rdp.RestrictedAdmin = true;
                        if (!string.IsNullOrWhiteSpace(Field(20))) source.Gateways++;
                    }
                    tree.Add(target, rdp, "RDP");
                    break;
                default:
                    source.Skip("Other session types");
                    break;
            }
        }
        if (!found) throw new ImportException("This file has no MobaXterm sessions.");
        return source;
    }

    // ------------------------------------------------------------- PuTTY

    /// <param name="sessions">Registry key name of each session, and a lookup for its values.</param>
    internal static ImportSource ReadPutty(IEnumerable<(string Key, Func<string, object?> Value)> sessions)
    {
        var source = new ImportSource("PuTTY");
        var tree = new Tree(source);
        foreach (var (key, value) in sessions)
        {
            string name = Uri.UnescapeDataString(key);
            if (name == "Default Settings") continue;
            string? Text(string setting) => value(setting)?.ToString();
            int Number(string setting, int fallback) => value(setting) is int number ? number : fallback;
            switch (Text("Protocol"))
            {
                case "ssh":
                    tree.Add(source.Items, Ssh(name, Text("HostName"), Text("PortNumber"), Text("UserName")), "SSH");
                    break;
                case "serial":
                    string line = Clean(Text("SerialLine"), 30);
                    tree.Add(source.Items, line.Length == 0 ? null : new SerialConnection
                    {
                        Name = CleanOrNull(name) ?? line,
                        PortName = line,
                        BaudRate = Math.Clamp(Number("SerialSpeed", 9600), 1, 10_000_000),
                        DataBits = Math.Clamp(Number("SerialDataBits", 8), 5, 8),
                        StopBits = Number("SerialStopHalfbits", 2) switch { 3 => StopBits.OnePointFive, 4 => StopBits.Two, _ => StopBits.One },
                        Parity = Number("SerialParity", 0) switch { 1 => Parity.Odd, 2 => Parity.Even, 3 => Parity.Mark, 4 => Parity.Space, _ => Parity.None },
                        // RDP Hero has no DSR/DTR flow control.
                        Handshake = Number("SerialFlowControl", 0) switch { 1 => Handshake.XOnXOff, 2 => Handshake.RequestToSend, _ => Handshake.None },
                    }, "Serial");
                    break;
                case var other:
                    source.Skip(CleanOrNull(other) ?? "Unknown");
                    break;
            }
        }
        return source;
    }

    // ------------------------------------------------------------- RDP Hero

    private static ImportSource ReadOwn(string text)
    {
        ConnectionExport? file;
        try { file = JsonSerializer.Deserialize<ConnectionExport>(text, ConfigService.JsonOptions); }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException or InvalidOperationException)
        {
            throw new ImportException("This file is not a connection export of RDP Hero, or it is damaged.", ex);
        }
        if (file?.Format != ConnectionExport.FormatName)
            throw new ImportException("This file is not a connection export of RDP Hero.");
        if (file.Version > ConnectionExport.CurrentVersion)
            throw new ImportException("This file was made by a newer version of RDP Hero. Update RDP Hero first.");

        var source = new ImportSource("RDP Hero");
        var tree = new Tree(source, MaxOwnFolderDepth, MaxOwnNodes);
        void Walk(IEnumerable<ConnectionNode?>? nodes, IList<ConnectionNode> target, int depth)
        {
            foreach (var node in nodes ?? [])
            {
                switch (node)
                {
                    case FolderNode folder:
                        var children = tree.Folder(target, folder.Name, depth);
                        if (children != target && target[^1] is FolderNode made)
                            (made.Environment, made.Rdp, made.Ssh) = (folder.Environment, CleanRdp(folder.Rdp), CleanSsh(folder.Ssh));
                        Walk(folder.Children, children, depth + 1);
                        break;
                    // A usual port in its place could be another service that then gets the sign-in.
                    case RdpConnection { InheritPort: false, Port: < 1 or > 65535 } or SshConnection { InheritPort: false, Port: < 1 or > 65535 }:
                        source.Skip("connection with an impossible port");
                        break;
                    case RdpConnection rdp:
                        var clean = Rdp(rdp.Name, rdp.Host, rdp.Port.ToString(CultureInfo.InvariantCulture), rdp.Username, rdp.Domain);
                        if (clean != null)
                        {
                            string? entry = KeyFilePath.EntryId(rdp.PassboltResourceId);
                            clean.SetSignIn(rdp.SignIn == RdpSignIn.Passbolt && entry == null ? RdpSignIn.Ask : rdp.SignIn, rdp.AccountId, entry);
                            (clean.RedirectClipboard, clean.RedirectDrives, clean.RedirectPrinters, clean.MultiMonitor) =
                                (rdp.RedirectClipboard, rdp.RedirectDrives, rdp.RedirectPrinters, rdp.MultiMonitor);
                            (clean.InheritSignIn, clean.InheritPort, clean.InheritSharing, clean.IsFavorite) =
                                (rdp.InheritSignIn, rdp.InheritPort, rdp.InheritSharing, rdp.IsFavorite);
                        }
                        tree.Add(target, clean, "RDP");
                        break;
                    case SshConnection ssh:
                        var copy = Ssh(ssh.Name, ssh.Host, ssh.Port.ToString(CultureInfo.InvariantCulture), ssh.Username);
                        if (copy != null)
                        {
                            (copy.PassboltResourceId, copy.AskForCredentials) = (KeyFilePath.EntryId(ssh.PassboltResourceId), ssh.AskForCredentials);
                            (copy.KeyFile, copy.KeyPassphraseResourceId) = (ssh.KeyFile, ssh.KeyPassphraseResourceId);
                            (copy.InheritSignIn, copy.InheritPort, copy.IsFavorite) = (ssh.InheritSignIn, ssh.InheritPort, ssh.IsFavorite);
                        }
                        tree.Add(target, copy, "SSH");
                        break;
                    case SerialConnection serial:
                        tree.Add(target, Clean(serial.PortName, 30).Length == 0 ? null : CloneSerial(serial), "Serial");
                        break;
                }
            }
        }
        static FolderRdpSettings? CleanRdp(FolderRdpSettings? settings)
        {
            if (settings?.Copy() is not { } copy) return null;
            (copy.Username, copy.Domain, copy.PassboltResourceId) =
                (CleanOrNull(copy.Username), CleanOrNull(copy.Domain), KeyFilePath.EntryId(copy.PassboltResourceId));
            if (copy.SignIn is { } mode && (!Enum.IsDefined(mode) || (mode == RdpSignIn.Passbolt && copy.PassboltResourceId == null)))
                copy.SignIn = RdpSignIn.Ask;
            return copy.IsEmpty ? null : copy;
        }
        static FolderSshSettings? CleanSsh(FolderSshSettings? settings)
        {
            if (settings?.Copy() is not { } copy) return null;
            (copy.Username, copy.PassboltResourceId) = (CleanOrNull(copy.Username), KeyFilePath.EntryId(copy.PassboltResourceId));
            return copy.IsEmpty ? null : copy;
        }
        static ConnectionNode CloneSerial(SerialConnection serial)
        {
            var copy = NodeCloner.Clone(serial);
            copy.Name = CleanOrNull(serial.Name) ?? Clean(serial.PortName);
            copy.IsFavorite = serial.IsFavorite;
            return copy;
        }
        Walk(file.Connections, source.Items, 1);
        source.Accounts.AddRange((file.Accounts ?? []).Where(a => a != null && Clean(a.Username).Length > 0));
        foreach (var account in source.Accounts) account.PassboltResourceId = KeyFilePath.EntryId(account.PassboltResourceId);
        return source;
    }
}
