using System;
using System.Collections.Generic;
using System.Net;
using Titanium.Web.Proxy.Abstractions.Network;

namespace Titanium.Web.Proxy.Upstream;

/// <summary>
///     Parses and matches operating-system proxy bypass lists ("proxy override" on Windows, the
///     gsettings <c>ignore-hosts</c> array on Linux, <c>ExceptionsList</c> on macOS).
///     <para>
///         Supported entry forms: a bare host (<c>example.com</c>), a leading-dot or wildcard suffix
///         (<c>.example.com</c>, <c>*.example.com</c>), a host with a port (<c>example.com:8443</c>),
///         a CIDR prefix or bare address (<c>10.0.0.0/8</c>, <c>::1</c>), the WinINet pseudo-entries
///         <c>&lt;local&gt;</c> and <c>&lt;-loopback&gt;</c>, and the single wildcard <c>*</c>.
///     </para>
///     <para>
///         This type performs no I/O and never throws for malformed input, so it is safe to exercise
///         from unit tests on any platform.
///     </para>
/// </summary>
internal sealed class SystemProxyBypass
{
    private readonly List<Entry> entries;

    private SystemProxyBypass(List<Entry> entries, bool bypassLoopback, bool bypassLocalNames)
    {
        this.entries = entries;
        BypassLoopback = bypassLoopback;
        BypassLocalNames = bypassLocalNames;
    }

    /// <summary>An empty bypass list that bypasses nothing.</summary>
    public static SystemProxyBypass Empty { get; } = new([], false, false);

    /// <summary>
    ///     True when a <c>&lt;-loopback&gt;</c> entry removed the implicit loopback bypass, so loopback
    ///     destinations are sent through the upstream proxy.
    /// </summary>
    public bool BypassLoopback { get; }

    /// <summary>True when a <c>&lt;local&gt;</c> entry bypasses single-label (dotless) host names.</summary>
    public bool BypassLocalNames { get; }

    /// <summary>True when any entry matched everything.</summary>
    public bool MatchesEverything => entries.Exists(e => e.Kind == EntryKind.Everything);

    /// <summary>Number of parsed entries, excluding the WinINet pseudo-entries.</summary>
    public int Count => entries.Count;

    /// <summary>
    ///     Parses a bypass list. <c>;</c> and <c>,</c> separate entries on every platform, because a
    ///     Windows override string pasted into a Linux config (or the reverse) should still work.
    /// </summary>
    /// <param name="text">The raw bypass string, or <see langword="null" />.</param>
    /// <returns>The parsed list; never throws.</returns>
    public static SystemProxyBypass Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return Empty;

        var entries = new List<Entry>();
        var bypassLoopback = false;
        var bypassLocal = false;

        foreach (var rawEntry in text.Split([';', ','], StringSplitOptions.RemoveEmptyEntries))
        {
            var entry = rawEntry.Trim();
            if (entry.Length == 0) continue;

            if (entry.Equals("<-loopback>", StringComparison.OrdinalIgnoreCase))
            {
                bypassLoopback = true;
                continue;
            }

            if (entry.Equals("<local>", StringComparison.OrdinalIgnoreCase))
            {
                bypassLocal = true;
                continue;
            }

            if (entry == "*")
            {
                entries.Add(new Entry(EntryKind.Everything, string.Empty, null, 0));
                continue;
            }

            if (CidrPrefix.TryParse(entry, out var prefix) && entry.IndexOf('/') >= 0)
            {
                entries.Add(new Entry(EntryKind.Cidr, string.Empty, prefix, 0));
                continue;
            }

            if (TrySplitHostPort(entry, out var host, out var port))
            {
                var normalized = NormalizeHostPattern(host);
                if (normalized.Length == 0) continue;

                if (IPAddress.TryParse(normalized, out var literal))
                {
                    entries.Add(new Entry(EntryKind.Address, normalized, new FixedAddress(literal), port));
                    continue;
                }

                entries.Add(new Entry(EntryKind.Suffix, normalized, null, port));
            }
        }

        return entries.Count == 0 && !bypassLoopback && !bypassLocal
            ? Empty
            : new SystemProxyBypass(entries, bypassLoopback, bypassLocal);
    }

    /// <summary>
    ///     True when the destination should skip the upstream proxy.
    /// </summary>
    /// <param name="host">Destination host name or address literal.</param>
    /// <param name="port">Destination port; zero means "any port".</param>
    /// <returns><see langword="true" /> when the destination is bypassed.</returns>
    public bool IsBypassed(string? host, int port = 0)
    {
        if (string.IsNullOrEmpty(host)) return false;

        var literal = IPAddress.TryParse(host, out var address) ? address : null;
        var isLoopback = literal is not null && IPAddress.IsLoopback(literal);

        // WinINet bypasses loopback unless <-loopback> asked for it to go through the proxy.
        if (isLoopback && !BypassLoopback) return true;

        var name = TrimTrailingDot(host);
        foreach (var entry in entries)
        {
            if (entry.Port != 0 && port != 0 && entry.Port != port) continue;

            switch (entry.Kind)
            {
                case EntryKind.Everything:
                    return true;
                case EntryKind.Address when literal is not null:
                    if (entry.Address!.Value.Equals(literal)) return true;
                    break;
                case EntryKind.Cidr:
                    if (literal is not null && entry.Prefix!.Contains(literal)) return true;
                    break;
                case EntryKind.Suffix:
                    if (MatchesSuffix(name, entry.Host)) return true;
                    break;
            }
        }

        if (BypassLocalNames && name.IndexOf('.') < 0) return true;

        return false;
    }

    private static bool MatchesSuffix(string name, string pattern)
    {
        if (pattern.Length == 0) return false;

        // ".example.com" and "*.example.com" keep the host and every subdomain on the bypass side, which
        // is what every platform's own matcher does; a bare "example.com" matches only the exact host.
        var bare = pattern[0] == '.' ? pattern[1..] : pattern;
        if (bare.Length == 0) return false;
        if (name.Equals(bare, StringComparison.OrdinalIgnoreCase)) return true;

        return pattern[0] == '.' && name.EndsWith(pattern, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeHostPattern(string host)
    {
        var value = TrimTrailingDot(host.Trim());
        if (value.Length == 0) return value;

        if (value.StartsWith("*.", StringComparison.Ordinal))
            value = value[1..];
        else if (value.StartsWith('*'))
            value = value[1..];

        // A leading-dot pattern (or a bare leading dot) always means "suffix".
        if (value.StartsWith('.')) return "." + value.TrimStart('.');

        return value;
    }

    private static string TrimTrailingDot(string value) =>
        value.EndsWith('.') ? value[..^1] : value;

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

            return TryParsePort(entry[(close + 2)..], out port);
        }

        var colon = entry.IndexOf(':');
        if (colon < 0) return true;

        // More than one colon is an unbracketed IPv6 literal, which carries no port.
        if (entry.IndexOf(':', colon + 1) >= 0)
        {
            host = entry;
            return true;
        }

        host = entry[..colon];
        return TryParsePort(entry[(colon + 1)..], out port);
    }

    private static bool TryParsePort(string text, out int port)
    {
        port = 0;
        if (!int.TryParse(text, out var parsed) || parsed is < 1 or > 65535) return false;
        port = parsed;
        return true;
    }

    private enum EntryKind
    {
        Everything,
        Suffix,
        Address,
        Cidr,
    }

    private sealed class FixedAddress
    {
        public FixedAddress(IPAddress address)
        {
            Value = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        }

        public IPAddress Value { get; }

        public bool Equals(IPAddress other)
        {
            var normalized = other.IsIPv4MappedToIPv6 ? other.MapToIPv4() : other;
            return Value.Equals(normalized);
        }
    }

    private sealed class Entry
    {
        public Entry(EntryKind kind, string host, object? matcher, int port)
        {
            Kind = kind;
            Host = host;
            Port = port;
            Address = matcher as FixedAddress;
            Prefix = matcher as CidrPrefix;
        }

        public EntryKind Kind { get; }

        public string Host { get; }

        public int Port { get; }

        public FixedAddress? Address { get; }

        public CidrPrefix? Prefix { get; }
    }
}
