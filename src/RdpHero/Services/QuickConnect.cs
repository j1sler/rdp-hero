using RdpHero.Models;

namespace RdpHero.Services;

/// <summary>A server typed into the search box.</summary>
/// <param name="Protocol">"rdp", "ssh", or null when it was not said.</param>
/// <param name="Problem">Why it cannot be used; the other values are then empty.</param>
public sealed record QuickTarget(string? Protocol, string? Username, string Host, int? Port, string? Problem = null)
{
    public string Display => (Username == null ? "" : Username + "@") + (Host.Contains(':') ? $"[{Host}]" : Host) + (Port == null ? "" : $":{Port}");
}

/// <summary>
/// Reads "srv01", "srv01:3390", "ssh alice@srv01", "ssh -p 2222 srv01", "rdp://CORP\alice@srv01" and the like.
/// </summary>
public static class QuickConnect
{
    private const string PasswordProblem = "Leave the password out. RDP Hero asks for it, so it never ends up in a list or on the screen.";

    /// <summary>Null when the text is a search and not a server.</summary>
    public static QuickTarget? Parse(string? text)
    {
        text = (text ?? "").Trim();
        string? protocol = null;
        foreach (string name in new[] { "rdp", "ssh" })
        {
            string? rest = After(name + "://") ?? After(name + " ");
            if (rest == null) continue;
            (protocol, text) = (name, rest.Trim());
            break;
        }

        int? port = null;
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToList();
        int option = words.IndexOf("-p");
        if (protocol == "ssh" && option >= 0 && option + 1 < words.Count)
        {
            if (ReadPort(words[option + 1]) is not { } value) return null;
            port = value;
            words.RemoveRange(option, 2);
        }
        if (words.Count != 1) return null;
        text = words[0];

        string? user = null;
        int at = text.LastIndexOf('@');
        if (at >= 0)
        {
            user = text[..at];
            text = text[(at + 1)..];
            if (user.Contains(':')) return new QuickTarget(protocol, null, "", null, PasswordProblem);
            if (user.Length == 0) return null;
        }
        if (protocol != null) text = text.TrimEnd('/');

        string host = text, digits = "";
        if (text.StartsWith('['))
        {
            int close = text.IndexOf(']');
            if (close < 0 || (close + 1 < text.Length && text[close + 1] != ':')) return null;
            host = text[1..close];
            if (close + 1 < text.Length) digits = text[(close + 2)..];
            else if (text.EndsWith(':')) return null;
        }
        else if (text.Count(c => c == ':') == 1)
        {
            (host, digits) = (text[..text.IndexOf(':')], text[(text.IndexOf(':') + 1)..]);
            if (digits.Length == 0) return null;
        }
        if (digits.Length > 0)
        {
            if (port != null || ReadPort(digits) is not { } value) return null;
            port = value;
        }
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown) return null;
        return new QuickTarget(protocol, user, host, port);

        string? After(string prefix) => text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? text[prefix.Length..] : null;
    }

    private static int? ReadPort(string text) =>
        int.TryParse(text, System.Globalization.NumberStyles.None, null, out int port) && port is > 0 and < 65536 ? port : null;

    /// <summary>The saved connection this is, or null. A typed username has to be the one it signs in with.</summary>
    public static ConnectionNode? FindSaved(IEnumerable<ConnectionNode> tree, QuickTarget target, string protocol)
    {
        string host = FolderDefaults.HostKey(target.Host);
        foreach (var (node, path) in FolderDefaults.Walk(tree))
        {
            if (node is not CredentialConnection connection || (protocol == "ssh") != (node is SshConnection)) continue;
            var (savedHost, savedPort, savedUser) = FolderDefaults.Resolve(connection, path) switch
            {
                RdpConnection r => (r.Host, r.Port, string.IsNullOrEmpty(r.Domain) ? r.Username : $"{r.Domain}\\{r.Username}"),
                SshConnection s => (s.Host, s.Port, s.Username),
                _ => ("", 0, null),
            };
            if (FolderDefaults.HostKey(savedHost) == host && savedPort == (target.Port ?? DefaultPort(protocol)) &&
                (target.Username == null || string.Equals(target.Username, savedUser, StringComparison.OrdinalIgnoreCase)))
                return node;
        }
        return null;
    }

    public static int DefaultPort(string protocol) => protocol == "ssh" ? 22 : 3389;

    /// <summary>A connection that is not saved. It shares nothing with the server, whatever the defaults are.</summary>
    public static CredentialConnection Create(QuickTarget target, string protocol)
    {
        int port = target.Port ?? DefaultPort(protocol);
        string name = target.Username == null ? target.Host : $"{target.Username}@{target.Host}";
        if (protocol == "ssh") return new SshConnection { Name = name, Host = target.Host, Port = port, Username = target.Username };
        var rdp = new RdpConnection { Name = name, Host = target.Host, Port = port };
        if (target.Username != null)
        {
            // Automatic could pick someone else's entry or the default account.
            (rdp.Username, rdp.Domain) = LoginService.SplitLogin(target.Username, null);
            rdp.SetSignIn(RdpSignIn.Ask);
        }
        return rdp;
    }
}
