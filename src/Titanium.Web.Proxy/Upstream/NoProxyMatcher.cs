using System;
using System.Collections.Generic;
using System.Net;
using Titanium.Web.Proxy.Abstractions.Network;

namespace Titanium.Web.Proxy.Upstream;

/// <summary>
///     Matches a destination against a <c>NO_PROXY</c> (or <c>no_proxy</c>) value.
///     <para>
///         Supported entries: <c>*</c> (everything), <c>host</c>, <c>host:port</c>, bracketed IPv6 with
///         an optional port, <c>.suffix</c> and <c>*.suffix</c> (host and any subdomain), a CIDR prefix,
///         and a bare address. Matching is case-insensitive on the host and, when the entry names a
///         port, requires the request port to match. With no port in the entry, any port matches -
///         this is what every mainstream client library does for <c>NO_PROXY</c>, and it is what makes
///         <c>NO_PROXY=example.com</c> work for both 80 and 443.
///     </para>
///     Pure: no I/O, no environment reads, no exceptions for malformed entries.
/// </summary>
internal static class NoProxyMatcher
{
    /// <summary>
    ///     True when <paramref name="host" />:<paramref name="port" /> is listed in <paramref name="noProxy" />.
    /// </summary>
    /// <param name="noProxy">The raw <c>NO_PROXY</c> value (comma- or space-separated).</param>
    /// <param name="host">Destination host name or address literal.</param>
    /// <param name="port">Destination port.</param>
    /// <returns><see langword="true" /> when the destination bypasses the proxy.</returns>
    public static bool IsMatch(string? noProxy, string? host, int port)
    {
        if (string.IsNullOrWhiteSpace(noProxy)) return false;
        if (string.IsNullOrWhiteSpace(host)) return false;

        var name = TrimTrailingDot(host.Trim());
        var literal = IPAddress.TryParse(name, out var address) ? Normalize(address) : null;

        foreach (var raw in SplitEntries(noProxy))
        {
            if (TryMatchEntry(raw, name, literal, port)) return true;
        }

        return false;
    }

    /// <summary>
    ///     Splits a <c>NO_PROXY</c> value into trimmed, non-empty entries.
    /// </summary>
    /// <param name="noProxy">The raw value, or <see langword="null" />.</param>
    /// <returns>The entries in declaration order.</returns>
    public static IReadOnlyList<string> SplitEntries(string? noProxy)
    {
        if (string.IsNullOrWhiteSpace(noProxy)) return [];

        var result = new List<string>();
        foreach (var part in noProxy.Split([',', ' ', '\t', ';'], StringSplitOptions.RemoveEmptyEntries))
        {
            var entry = part.Trim();
            if (entry.Length > 0) result.Add(entry);
        }

        return result;
    }

    private static bool TryMatchEntry(string rawEntry, string name, IPAddress? literal, int port)
    {
        if (rawEntry == "*") return true;

        if (!TrySplitHostPort(rawEntry, out var pattern, out var entryPort))
        {
            // Unparseable port: treat the whole entry as a host pattern rather than dropping it.
            pattern = rawEntry;
            entryPort = 0;
        }

        var candidate = TrimTrailingDot(pattern);
        if (candidate.Length == 0) return false;

        // A CIDR entry is an address-range test, never a name test.
        if (candidate.Contains('/')) return MatchesCidr(candidate, literal, entryPort, port);

        return MatchesNameOrAddress(candidate, name, literal, entryPort, port);
    }

    private static bool MatchesCidr(string candidate, IPAddress? literal, int entryPort, int port) =>
        literal is not null &&
        CidrPrefix.TryParse(candidate, out var prefix) &&
        prefix!.Contains(literal) &&
        PortMatches(entryPort, port);

    private static bool MatchesNameOrAddress(string candidate, string name, IPAddress? literal, int entryPort, int port)
    {
        var suffixEntry = candidate[0] is '.' or '*';
        if (suffixEntry)
        {
            var suffix = candidate.TrimStart('*').TrimStart('.');
            if (suffix.Length == 0) return false;
            candidate = suffix;
        }

        if (IPAddress.TryParse(candidate, out var patternAddress))
        {
            if (literal is null || !PortMatches(entryPort, port)) return false;
            return Normalize(patternAddress).Equals(literal);
        }

        if (!PortMatches(entryPort, port)) return false;
        if (name.Equals(candidate, StringComparison.OrdinalIgnoreCase)) return true;

        return suffixEntry &&
               name.Length > candidate.Length &&
               name.EndsWith(candidate, StringComparison.OrdinalIgnoreCase) &&
               name[^(candidate.Length + 1)] == '.';
    }

    private static bool PortMatches(int entryPort, int port) => entryPort == 0 || entryPort == port;

    private static bool TrySplitHostPort(string entry, out string host, out int port)
    {
        host = entry;
        port = 0;

        if (entry.StartsWith('['))
        {
            var close = entry.IndexOf(']');
            if (close <= 0) return false;

            host = entry[1..close];
            if (close + 1 == entry.Length) return true;
            if (entry[close + 1] != ':') return false;
            return int.TryParse(entry[(close + 2)..], out port) && IsPort(port);
        }

        var colon = entry.IndexOf(':');
        if (colon < 0) return true;

        if (entry.IndexOf(':', colon + 1) >= 0)
        {
            // Unbracketed IPv6 literal: it carries no port.
            host = entry;
            return true;
        }

        host = entry[..colon];
        return int.TryParse(entry[(colon + 1)..], out port) && IsPort(port);
    }

    private static bool IsPort(int value) => value is >= 1 and <= 65535;

    private static IPAddress Normalize(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static string TrimTrailingDot(string value) =>
        value.EndsWith('.') ? value[..^1] : value;
}
