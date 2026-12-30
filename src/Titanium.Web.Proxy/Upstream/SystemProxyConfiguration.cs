using System;
using System.Collections.Generic;
using System.Text;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.Upstream;

/// <summary>
///     A platform-neutral snapshot of one operating system's proxy configuration, as read from WinINet,
///     <c>scutil --proxy</c>, gsettings, kioslaverc, or the process environment.
///     <para>
///         Everything on this type is parsed data: the readers that produce it do the I/O, and the
///         resolvers turn it into ordered candidates. Keeping the two apart is what makes the platform
///         formats testable on any host.
///     </para>
/// </summary>
internal sealed class SystemProxyConfiguration
{
    /// <summary>Per-protocol static proxies, keyed by the protocol they serve.</summary>
    public Dictionary<ExternalProxyProtocol, SystemProxyCandidate> Proxies { get; } = new();

    /// <summary>The bypass list that governs <see cref="Proxies" />.</summary>
    public SystemProxyBypass Bypass { get; private set; } = SystemProxyBypass.Empty;

    /// <summary>The auto-configuration script URI, or <see langword="null" />.</summary>
    public Uri? AutoConfigUrl { get; set; }

    /// <summary>True when the platform asks for WPAD auto-discovery.</summary>
    public bool AutoDetect { get; set; }

    /// <summary>Raw bypass text before parsing, for diagnostics and round-tripping.</summary>
    public string? RawBypass { get; private set; }

    /// <summary>Where this snapshot came from.</summary>
    public SystemProxySource Source { get; set; } = SystemProxySource.Unknown;

    /// <summary>True when no static proxy, script, and discovery mechanism is configured.</summary>
    public bool IsEmpty => Proxies.Count == 0 && AutoConfigUrl is null && !AutoDetect;

    /// <summary>Applies a raw bypass string, replacing any previous list.</summary>
    /// <param name="rawBypass">The bypass text, or <see langword="null" />.</param>
    /// <returns>This instance, for chaining.</returns>
    public SystemProxyConfiguration WithBypass(string? rawBypass)
    {
        RawBypass = rawBypass;
        Bypass = SystemProxyBypass.Parse(rawBypass);
        return this;
    }

    /// <summary>Records a static proxy for one protocol.</summary>
    /// <param name="protocol">The protocol the proxy serves.</param>
    /// <param name="candidate">The upstream it names.</param>
    /// <returns>This instance, for chaining.</returns>
    public SystemProxyConfiguration WithProxy(ExternalProxyProtocol protocol, SystemProxyCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        Proxies[protocol] = candidate;
        return this;
    }

    /// <summary>
    ///     The static proxy that serves <paramref name="isHttps" />, or <see langword="null" /> when that
    ///     protocol has no entry.
    ///     <para>
    ///         Deliberately exact: a setting that means "one proxy for everything" is already recorded under
    ///         both protocols by the parser (a bare <c>host:port</c> entry), so a missing key really means
    ///         the platform routes that protocol directly. Falling back across protocols here would send a
    ///         TLS tunnel to an FTP- or HTTP-only proxy.
    ///     </para>
    /// </summary>
    /// <param name="isHttps">Whether the destination is a TLS origin.</param>
    /// <returns>The candidate, or <see langword="null" /> when no static proxy applies to that protocol.</returns>
    public SystemProxyCandidate? FindStatic(bool isHttps)
    {
        var wanted = isHttps ? ExternalProxyProtocol.Https : ExternalProxyProtocol.Http;
        return Proxies.TryGetValue(wanted, out var exact) ? exact : null;
    }

    /// <summary>
    ///     Parses a <c>protocol=host:port</c> / bare <c>host:port</c> setting value, as stored by
    ///     WinINet <c>ProxyServer</c> and by the macOS / GNOME manual proxy fields.
    ///     <para>
    ///         Recognised protocol prefixes: <c>http</c>, <c>https</c>, <c>socks</c>, <c>socks4</c>,
    ///         <c>socks5</c>, <c>ftp</c> (mapped to HTTP), and <c>ws</c>/<c>wss</c>. A bare entry with no
    ///         prefix applies to both HTTP and HTTPS. Unrecognised or malformed entries are dropped
    ///         individually so one bad entry cannot discard the rest.
    ///     </para>
    /// </summary>
    /// <param name="value">The raw setting value.</param>
    /// <returns>The parsed entries in declaration order.</returns>
    public static IReadOnlyList<(ExternalProxyProtocol Protocol, SystemProxyCandidate Candidate)> ParseProxyList(
        string? value)
    {
        var result = new List<(ExternalProxyProtocol, SystemProxyCandidate)>();
        if (string.IsNullOrWhiteSpace(value)) return result;

        foreach (var rawEntry in value.Split(';'))
        {
            var entry = rawEntry.Trim();
            if (entry.Length > 0) AddProxyListEntry(entry, result);
        }

        return result;
    }

    private static void AddProxyListEntry(string entry,
        List<(ExternalProxyProtocol, SystemProxyCandidate)> result)
    {
        var equals = entry.IndexOf('=');
        if (equals < 0)
        {
            if (!TryParseAuthority(entry, out var host, out var port)) return;
            result.Add((ExternalProxyProtocol.Http, SystemProxyCandidate.Create(host, port)));
            result.Add((ExternalProxyProtocol.Https, SystemProxyCandidate.Create(host, port)));
            return;
        }

        var scheme = entry[..equals].Trim();
        if (!TryParseAuthority(entry[(equals + 1)..].Trim(), out var proxyHost, out var proxyPort)) return;

        var (protocol, proxyType) = MapScheme(scheme.ToLowerInvariant());
        if (protocol == ExternalProxyProtocol.None) return;
        result.Add((protocol, SystemProxyCandidate.Create(proxyHost, proxyPort, proxyType)));

        // A SOCKS entry serves both HTTP and HTTPS destinations: the SOCKS hop carries either.
        if (proxyType is ExternalProxyType.Socks4 or ExternalProxyType.Socks5)
            result.Add((ExternalProxyProtocol.Https, SystemProxyCandidate.Create(proxyHost, proxyPort, proxyType)));
    }

    private static (ExternalProxyProtocol Protocol, ExternalProxyType ProxyType) MapScheme(string scheme) =>
        scheme switch
        {
            "http" or "ws" or "ftp" => (ExternalProxyProtocol.Http, ExternalProxyType.Http),
            "https" or "wss" => (ExternalProxyProtocol.Https, ExternalProxyType.Http),
            "socks" or "socks5" or "socks5h" => (ExternalProxyProtocol.Http, ExternalProxyType.Socks5),
            "socks4" => (ExternalProxyProtocol.Http, ExternalProxyType.Socks4),
            _ => (ExternalProxyProtocol.None, ExternalProxyType.Http),
        };

    /// <summary>
    ///     Splits <c>host:port</c>, <c>[v6]:port</c>, or a bare host (using the scheme default port).
    /// </summary>
    /// <param name="text">The authority text.</param>
    /// <param name="host">The parsed host, without brackets.</param>
    /// <param name="port">The parsed or defaulted port.</param>
    /// <returns><see langword="true" /> when the text is a usable authority.</returns>
    public static bool TryParseAuthority(string text, out string host, out int port)
    {
        var value = text.Trim();
        if (value.Length == 0)
        {
            host = string.Empty;
            port = 0;
            return false;
        }

        // Strip a scheme prefix so "http://10.0.0.1:8080" is accepted as well as "10.0.0.1:8080".
        var schemeSeparator = value.IndexOf("://", StringComparison.Ordinal);
        if (schemeSeparator >= 0) value = value[(schemeSeparator + 3)..];

        // Drop any path or trailing slash: a proxy setting is an authority, not a URL.
        var slash = value.IndexOf('/');
        if (slash >= 0) value = value[..slash];

        value = value.TrimEnd('/');
        if (value.Length == 0)
        {
            host = string.Empty;
            port = 0;
            return false;
        }

        return Helpers.AuthorityParser.TryParse(value, DefaultPortForText(text), out host, out port);
    }

    private static int DefaultPortForText(string text)
    {
        if (text.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
        {
            return 443;
        }

        if (text.StartsWith("socks://", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("socks5://", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("socks4://", StringComparison.OrdinalIgnoreCase))
        {
            return 1080;
        }

        return 8080;
    }

    /// <inheritdoc />
    public override string ToString()
    {
        var builder = new StringBuilder("SystemProxy{");
        builder.Append(Source).Append(", static=").Append(Proxies.Count);
        if (AutoConfigUrl is not null) builder.Append(", pac=").Append(AutoConfigUrl);
        if (AutoDetect) builder.Append(", wpad");
        if (Bypass.Count > 0) builder.Append(", bypass=").Append(Bypass.Count);
        return builder.Append('}').ToString();
    }
}

/// <summary>The protocol a static system proxy serves.</summary>
internal enum ExternalProxyProtocol
{
    /// <summary>No protocol.</summary>
    None = 0,

    /// <summary>The <c>http=</c> entry: cleartext and absolute-form HTTP requests.</summary>
    Http = 1,

    /// <summary>The <c>https=</c> entry: CONNECT tunnels to TLS origins.</summary>
    Https = 2,
}
