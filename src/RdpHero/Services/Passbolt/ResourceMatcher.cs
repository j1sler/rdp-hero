using System.Net;

namespace RdpHero.Services.Passbolt;

/// <summary>A Passbolt entry that matches a connection, with a relevance score.</summary>
public sealed record PassboltMatch(string ResourceId, string Name, string? Username, string? Uri, int Score, string Reason)
{
    public string Display => string.IsNullOrEmpty(Username) ? Name : $"{Name} — {Username}";

    /// <summary>
    /// Strong enough to send the password without asking: a URL with this host, protocol and port.
    /// Names and incomplete URLs are only suggestions the user confirms.
    /// </summary>
    public bool Confident => Score >= ResourceMatcher.UriEndpoint;
}

/// <summary>Result of a Passbolt search, including entries that could not be read.</summary>
public sealed record PassboltSearchResult(IReadOnlyList<PassboltMatch> Matches, int UnreadableCount)
{
    /// <summary>Matches sharing the highest score.</summary>
    public IReadOnlyList<PassboltMatch> Best =>
        Matches.Count == 0 ? [] : Matches.Where(m => m.Score == Matches[0].Score).ToList();
}

/// <summary>
/// Scores Passbolt entries against a connection's host and name. Pure and
/// side-effect free so the rules can be unit-tested.
/// </summary>
public static class ResourceMatcher
{
    /// <summary>URL with this host and this protocol/port: the only score used without asking.</summary>
    public const int UriEndpoint = 100;
    /// <summary>URL with this host but no scheme or port, so the service is unknown.</summary>
    public const int UriHost = 95;
    public const int NameIsHost = 90;
    public const int UriShortName = 80;
    public const int NameIsConnectionName = 70;
    public const int NameContainsHost = 60;
    /// <summary>The entry's URL names another service on this host (https://srv01 for RDP); never outranked by its name.</summary>
    public const int UriOtherService = 50;

    /// <param name="protocol">"rdp" or "ssh". Without it no URL counts as <see cref="UriEndpoint"/>.</param>
    /// <param name="port">The connection's port; compared with the URL's port or its scheme's default.</param>
    public static (int Score, string Reason) Score(string host, string? connectionName, string? resourceName,
        IEnumerable<string> uris, string? protocol = null, int? port = null)
    {
        string target = NormalizeHost(host);
        string name = (resourceName ?? "").Trim();
        int best = 0;
        string reason = "";
        bool otherService = false;
        void Take(int score, string why)
        {
            if (score > best) { best = score; reason = why; }
        }

        if (target.Length > 0)
        {
            foreach (string uri in uris)
            {
                string uriHost = NormalizeHost(uri);
                if (uriHost.Length == 0) continue;
                var service = CompareService(uri, protocol, port);
                if (uriHost == target)
                {
                    if (service == ServiceMatch.Different) otherService = true;
                    else Take(service == ServiceMatch.Verified ? UriEndpoint : UriHost,
                        service == ServiceMatch.Verified ? $"URL for {protocol} on this host" : "URL matches host");
                }
                else if (SameShortName(uriHost, target))
                {
                    if (service == ServiceMatch.Different) otherService = true;
                    else Take(UriShortName, "URL matches host name");
                }
            }

            string nameAsHost = NormalizeHost(name);
            if (nameAsHost == target) Take(NameIsHost, "name matches host");
            else if (nameAsHost.Length > 0 && SameShortName(nameAsHost, target)) Take(UriShortName, "name matches host name");
            else if (ContainsToken(name, target)) Take(NameContainsHost, "name contains host");
        }

        string connection = (connectionName ?? "").Trim();
        if (connection.Length >= 3 && string.Equals(connection, name, StringComparison.OrdinalIgnoreCase))
            Take(NameIsConnectionName, "name matches connection name");

        // An entry whose URL says "another service on this host" stays a weak suggestion,
        // whatever its name or other URLs say.
        if (otherService && best is 0 or > UriOtherService)
        {
            best = UriOtherService;
            reason = "URL is for another service on this host";
        }
        return (best, reason);
    }

    /// <summary>Lower-cased host without scheme, credentials, port, path or trailing dot.</summary>
    public static string NormalizeHost(string? value)
    {
        string text = (value ?? "").Trim();
        if (text.Length == 0) return "";
        int sep = text.IndexOf("://", StringComparison.Ordinal);
        if (sep > 0)
        {
            if (Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Host.Length > 0)
                return uri.Host.Trim('[', ']').TrimEnd('.').ToLowerInvariant();
            text = text[(sep + 3)..]; // unparsable (e.g. port 65536): keep the host, not the scheme
        }
        int slash = text.IndexOfAny(['/', '?', '#']);
        if (slash >= 0) text = text[..slash];
        int at = text.LastIndexOf('@');
        if (at >= 0) text = text[(at + 1)..];
        if (text.StartsWith('['))
        {
            int close = text.IndexOf(']');
            return close > 0 ? text[1..close].ToLowerInvariant() : "";
        }
        if (text.Count(c => c == ':') == 1) text = text[..text.IndexOf(':')];
        if (text.Length == 0) return "";
        if (text.Contains(' ')) return "";
        return text.TrimEnd('.').ToLowerInvariant();
    }

    public enum ServiceMatch { Verified, Unknown, Different }

    /// <summary>
    /// Verified: the URL's scheme is this protocol and its port (explicit or the scheme default) is the
    /// connection's. Different: another scheme or port. Unknown: no scheme and no port to compare.
    /// </summary>
    public static ServiceMatch CompareService(string uri, string? protocol, int? port)
    {
        string text = uri.Trim();
        int sep = text.IndexOf("://", StringComparison.Ordinal);
        string? scheme = sep > 0 ? text[..sep].ToLowerInvariant() : null;
        if (scheme == "ms-rd") scheme = "rdp";
        var (hasPort, explicitPort) = ExplicitPort(sep > 0 ? text[(sep + 3)..] : text);
        if (hasPort && explicitPort == null) return ServiceMatch.Different; // "srv01:65536" names no usable endpoint
        if (scheme != null && protocol != null && scheme != protocol) return ServiceMatch.Different;
        int? uriPort = explicitPort ?? DefaultPort(scheme);
        if (uriPort != null && port != null && uriPort != port) return ServiceMatch.Different;
        bool parses = scheme != null && Uri.TryCreate(text, UriKind.Absolute, out var parsed) && parsed.Host.Length > 0;
        return parses && scheme == protocol && (port == null || uriPort == port)
            ? ServiceMatch.Verified : ServiceMatch.Unknown;
    }

    private static int? DefaultPort(string? scheme) => scheme switch
    {
        "rdp" => 3389,
        "ssh" or "sftp" => 22,
        "https" => 443,
        "http" => 80,
        _ => null,
    };

    /// <summary>(true, null) when a port is written but is not 1-65535; (false, null) when none is written.</summary>
    private static (bool Present, int? Value) ExplicitPort(string authorityAndPath)
    {
        string authority = authorityAndPath;
        int end = authority.IndexOfAny(['/', '?', '#']);
        if (end >= 0) authority = authority[..end];
        int at = authority.LastIndexOf('@');
        if (at >= 0) authority = authority[(at + 1)..];
        int colon;
        if (authority.StartsWith('['))
        {
            int close = authority.IndexOf(']');
            if (close < 0) return (false, null);
            colon = close + 1 < authority.Length && authority[close + 1] == ':' ? close + 1 : -1;
        }
        else
        {
            if (authority.Count(c => c == ':') > 1) return (false, null); // bare IPv6 address, no port
            colon = authority.IndexOf(':');
        }
        if (colon < 0) return (false, null);
        string digits = authority[(colon + 1)..];
        return int.TryParse(digits, System.Globalization.NumberStyles.None, null, out int value) && value is > 0 and < 65536
            ? (true, value) : (true, null);
    }

    // "srv01" matches "srv01.corp.local" (one side unqualified); IP addresses never do.
    private static bool SameShortName(string a, string b)
    {
        if (IPAddress.TryParse(a, out _) || IPAddress.TryParse(b, out _)) return false;
        bool aQualified = a.Contains('.'), bQualified = b.Contains('.');
        if (aQualified == bQualified) return false;
        return string.Equals(a.Split('.')[0], b.Split('.')[0], StringComparison.Ordinal);
    }

    private static bool ContainsToken(string name, string host)
    {
        if (host.Length < 3) return false;
        var tokens = name.ToLowerInvariant().Split([' ', '\t', ',', ';', '(', ')', '[', ']', '|', '/', '\\', '"', '\''],
            StringSplitOptions.RemoveEmptyEntries);
        return tokens.Any(token => NormalizeHost(token) == host);
    }
}
