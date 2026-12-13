using System;
using System.Collections.Generic;

namespace Titanium.Web.Proxy.Network.WinAuth;

/// <summary>
///     Matching and normalization for <see cref="ProxyServer.WinAuthHosts" />.
///     <para>
///         The configured entries answer one question at connect time: should the origin TLS handshake
///         offer HTTP/2 at all? A host that authenticates each request with NTLM/Negotiate cannot complete
///         that handshake on an HTTP/2 stream (RFC 7540 §9.1.2 forbids connection-specific authentication),
///         so offering only <c>http/1.1</c> up front avoids a guaranteed stream reset for every request.
///     </para>
///     <para>
///         Holds an immutable snapshot swapped atomically: matching runs on the connection hot path and
///         must never see a half-replaced list or take a lock. One instance per
///         <see cref="ProxyServer" />, so two servers in one process never share a host allow-list.
///     </para>
/// </summary>
internal sealed class WinAuthHostMatcher
{
    private Entry[] entries = Array.Empty<Entry>();

    /// <summary>
    ///     The normalized patterns. Assigning replaces the snapshot; a null value clears it.
    /// </summary>
    internal IReadOnlyCollection<string> Hosts
    {
        get
        {
            var snapshot = entries;
            if (snapshot.Length == 0) return Array.Empty<string>();

            var names = new string[snapshot.Length];
            for (var i = 0; i < snapshot.Length; i++) names[i] = snapshot[i].Pattern;
            return names;
        }
        set
        {
            var parsed = new List<Entry>();
            if (value != null)
            {
                foreach (var raw in value)
                {
                    if (TryParse(raw, out var entry)) parsed.Add(entry);
                }
            }

            entries = parsed.Count == 0 ? Array.Empty<Entry>() : parsed.ToArray();
        }
    }

    /// <summary>True when nothing is configured, so callers can skip the check entirely.</summary>
    internal bool IsEmpty => entries.Length == 0;

    /// <summary>
    ///     True when <paramref name="host" /> (a request authority host, without brackets or port) matches
    ///     any configured entry. Matching is case-insensitive and ignores a trailing root dot.
    /// </summary>
    internal bool IsMatch(string? host)
    {
        var snapshot = entries;
        if (snapshot.Length == 0 || string.IsNullOrEmpty(host)) return false;

        var candidate = Normalize(host!);
        if (candidate.Length == 0) return false;

        foreach (var entry in snapshot)
        {
            if (entry.Wildcard)
            {
                // The pattern keeps its leading dot (".corp.example"), so "a.corp.example" and
                // "a.b.corp.example" match while the bare parent domain does not: the operator listed
                // subdomains, not the domain itself.
                if (candidate.Length <= entry.Pattern.Length) continue;
                if (candidate.EndsWith(entry.Pattern, StringComparison.OrdinalIgnoreCase)) return true;
                continue;
            }

            if (candidate.Equals(entry.Pattern, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    /// <summary>
    ///     Parses one configured entry: trims whitespace and a trailing root dot, strips a scheme if an
    ///     operator pasted a URL, splits off a port, and records a leading <c>*.</c> as a wildcard.
    ///     An entry that is not a usable host (a bare <c>*</c>, an embedded space, a path) is rejected
    ///     rather than matched loosely, because a too-broad pattern would silently force HTTP/1.1 on
    ///     hosts the operator never named.
    /// </summary>
    private static bool TryParse(string? raw, out Entry entry)
    {
        entry = default;

        if (string.IsNullOrWhiteSpace(raw)) return false;

        var value = raw!.Trim();

        var scheme = value.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) value = value[(scheme + 3)..];

        var slash = value.IndexOf('/');
        if (slash >= 0) value = value[..slash];

        var wildcard = value.StartsWith("*.", StringComparison.Ordinal);
        if (wildcard) value = value[1..];

        var port = value.LastIndexOf(':');
        if (port > 0 && port < value.Length - 1 && !value.Contains("::", StringComparison.Ordinal))
            value = value[..port];

        // An IPv6 literal arrives bracketed from an authority; keep the address, drop the brackets.
        if (value.Length > 1 && value[0] == '[' && value[^1] == ']') value = value[1..^1];

        value = Normalize(value);

        // A wildcard keeps the dot it was written with ("*.corp.example" -> ".corp.example") so the
        // boundary check against a candidate host is a plain suffix comparison.
        if (value.Length == 0 || value.Contains(' ', StringComparison.Ordinal)
            || value.Contains('*', StringComparison.Ordinal) || value == ".")
            return false;
        entry = new Entry(value, wildcard);
        return true;
    }

    private static string Normalize(string host)
    {
        var trimmed = host.Trim();
        if (trimmed.EndsWith('.')) trimmed = trimmed[..^1];

        // Host names are case-insensitive on the wire, so the stored form is the canonical lower-case
        // one; matching is case-insensitive either way.
        return trimmed.ToLowerInvariant();
    }

    /// <summary>
    ///     A parsed pattern: an exact host, or — when <see cref="Wildcard" /> is set — the <c>.suffix</c> a
    ///     host must end with (plus at least one further label).
    /// </summary>
    private readonly struct Entry
    {
        internal Entry(string pattern, bool wildcard)
        {
            Pattern = pattern;
            Wildcard = wildcard;
        }

        /// <summary>The normalized pattern text, as returned by <see cref="Hosts" />.</summary>
        internal string Pattern { get; }

        /// <summary>True when <see cref="Pattern" /> is a <c>.suffix</c> wildcard body.</summary>
        internal bool Wildcard { get; }
    }
}
