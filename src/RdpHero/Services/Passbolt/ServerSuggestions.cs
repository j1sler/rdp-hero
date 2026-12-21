using System.Net;

namespace RdpHero.Services.Passbolt;

/// <summary>A Passbolt entry as read from its (decrypted) metadata. Holds no secret.</summary>
public sealed record PassboltEntryInfo(string Id, string? Name, string? Username, IReadOnlyList<string> Uris);

/// <summary>All readable entries, plus how many could not be read (shared-key metadata).</summary>
public sealed record PassboltEntryListing(IReadOnlyList<PassboltEntryInfo> Entries, int UnreadableCount);

/// <summary>
/// A server found in Passbolt, ready to prefill a new connection. <see cref="Verified"/> means the
/// entry's URL names this protocol, host and port, so Automatic sign-in will pick it without asking.
/// </summary>
public sealed record ServerSuggestion(string ResourceId, string Name, string? Username, string Host, int Port,
    string Protocol, bool Verified)
{
    public string Display => string.IsNullOrEmpty(Username) ? Name : $"{Name} — {Username}";

    public string Detail => $"{Protocol}://{Host}:{Port}" + (Verified ? "" : " (from the entry's name or a URL without scheme)");
}

/// <summary>
/// Picks the Passbolt entries that look like servers for one protocol. Pure, so the rules are testable.
/// </summary>
public static class ServerSuggestions
{
    /// <param name="protocol">"rdp" or "ssh".</param>
    /// <param name="existingHosts">Hosts already in the connection tree; they are not suggested again.</param>
    public static IReadOnlyList<ServerSuggestion> From(IEnumerable<PassboltEntryInfo> entries, string protocol,
        IEnumerable<string> existingHosts)
    {
        int defaultPort = protocol == "ssh" ? 22 : 3389;
        var known = new HashSet<string>(existingHosts.Select(ResourceMatcher.NormalizeHost).Where(h => h.Length > 0),
            StringComparer.OrdinalIgnoreCase);
        var result = new List<ServerSuggestion>();
        foreach (var entry in entries)
        {
            var suggestion = FromUris(entry, protocol, defaultPort) ?? FromName(entry, protocol, defaultPort);
            if (suggestion != null && !known.Contains(suggestion.Host)) result.Add(suggestion);
        }
        return result
            .GroupBy(s => (s.Host, s.Port, s.ResourceId)).Select(g => g.First())
            .OrderByDescending(s => s.Verified).ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Case-insensitive filter on name, host and username, for the "type to narrow" box.</summary>
    public static IEnumerable<ServerSuggestion> Filter(IEnumerable<ServerSuggestion> suggestions, params string?[] terms)
    {
        var words = terms.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t!.Trim()).ToList();
        return suggestions.Where(s => words.All(w =>
            s.Name.Contains(w, StringComparison.OrdinalIgnoreCase) ||
            s.Host.Contains(w, StringComparison.OrdinalIgnoreCase) ||
            (s.Username?.Contains(w, StringComparison.OrdinalIgnoreCase) ?? false)));
    }

    // A URL for this protocol (verified), or a bare host[:port] URL. Web and other-protocol URLs are skipped.
    private static ServerSuggestion? FromUris(PassboltEntryInfo entry, string protocol, int defaultPort)
    {
        ServerSuggestion? fallback = null;
        foreach (string uri in entry.Uris)
        {
            string host = ResourceMatcher.NormalizeHost(uri);
            if (!LooksLikeHost(host)) continue;
            string text = uri.Trim();
            int sep = text.IndexOf("://", StringComparison.Ordinal);
            string? scheme = sep > 0 ? text[..sep].ToLowerInvariant() : null;
            if (scheme == "ms-rd") scheme = "rdp";
            if (scheme != null && scheme != protocol) continue;
            int port = PortOf(sep > 0 ? text[(sep + 3)..] : text) ?? defaultPort;
            var suggestion = new ServerSuggestion(entry.Id, entry.Name ?? host, entry.Username, host, port, protocol,
                Verified: scheme == protocol);
            if (suggestion.Verified) return suggestion;
            fallback ??= suggestion;
        }
        return fallback;
    }

    // An entry named like a host ("srv01.corp.local", "10.0.0.5") and with no URL for another service.
    private static ServerSuggestion? FromName(PassboltEntryInfo entry, string protocol, int defaultPort)
    {
        if (entry.Uris.Any(u => u.Contains("://", StringComparison.Ordinal))) return null;
        string host = ResourceMatcher.NormalizeHost(entry.Name);
        return LooksLikeHost(host) && (host.Contains('.') || IPAddress.TryParse(host, out _))
            ? new ServerSuggestion(entry.Id, entry.Name!, entry.Username, host, defaultPort, protocol, Verified: false)
            : null;
    }

    private static bool LooksLikeHost(string host) =>
        host.Length > 0 && host.Length <= 253 && host.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or ':');

    private static int? PortOf(string authority)
    {
        int end = authority.IndexOfAny(['/', '?', '#']);
        if (end >= 0) authority = authority[..end];
        int at = authority.LastIndexOf('@');
        if (at >= 0) authority = authority[(at + 1)..];
        if (authority.Count(c => c == ':') != 1) return null;
        return int.TryParse(authority[(authority.IndexOf(':') + 1)..], out int port) && port is > 0 and < 65536 ? port : null;
    }
}
