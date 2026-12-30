using System;
using System.Collections.Generic;
using System.Globalization;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.Upstream;

/// <summary>
///     Pure parser for KDE's <c>kioslaverc</c> proxy configuration.
///     <para>
///         The file is an INI document. Under <c>[Proxy Settings]</c> the relevant keys are
///         <c>ProxyType</c> (0 none, 1 manual, 2 auto-configuration URL, 3 WPAD), <c>httpProxy</c>,
///         <c>httpsProxy</c>, <c>ftpProxy</c>, <c>socksProxy</c>, <c>Proxy Config Script</c>, and
///         <c>NoProxyFor</c>. KDE writes an entry as <c>http://host port</c> - a space, not a colon,
///         before the port - so both forms must be accepted.
///     </para>
///     Pure: takes text, returns a snapshot, never reads the file and never throws.
/// </summary>
internal static class KdeProxyConfigurationParser
{
    /// <summary>KDE proxy type: proxy disabled.</summary>
    public const int ProxyTypeNone = 0;

    /// <summary>KDE proxy type: manually configured entries.</summary>
    public const int ProxyTypeManual = 1;

    /// <summary>KDE proxy type: an auto-configuration script URL.</summary>
    public const int ProxyTypeAutoConfig = 2;

    /// <summary>KDE proxy type: WPAD auto-discovery.</summary>
    public const int ProxyTypeAutoDetect = 3;

    /// <summary>
    ///     Parses <c>kioslaverc</c> content.
    /// </summary>
    /// <param name="text">The file content, or <see langword="null" />.</param>
    /// <returns>The settings; empty when the file is blank, has no proxy section, or disables proxying.</returns>
    public static SystemProxyConfiguration Parse(string? text)
    {
        var settings = new SystemProxyConfiguration { Source = SystemProxySource.Kde };
        if (string.IsNullOrWhiteSpace(text)) return settings;

        var keys = ReadProxySettingsSection(text);
        if (keys.Count == 0) return settings;

        var proxyType = keys.TryGetValue("ProxyType", out var rawType) &&
                        int.TryParse(rawType.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture,
                            out var parsedType)
            ? parsedType
            : ProxyTypeNone;

        settings.WithBypass(keys.TryGetValue("NoProxyFor", out var noProxy) ? noProxy : null);

        if (proxyType == ProxyTypeAutoDetect)
        {
            settings.AutoDetect = true;
            return settings;
        }

        if (proxyType == ProxyTypeAutoConfig)
        {
            if (keys.TryGetValue("Proxy Config Script", out var script) &&
                Uri.TryCreate(script.Trim(), UriKind.Absolute, out var pacUri))
            {
                settings.AutoConfigUrl = pacUri;
            }

            return settings;
        }

        if (proxyType != ProxyTypeManual) return settings;

        AddEntry(settings, keys, "httpProxy", ExternalProxyProtocol.Http);
        AddEntry(settings, keys, "httpsProxy", ExternalProxyProtocol.Https);

        if (keys.TryGetValue("socksProxy", out var socksValue) &&
            TryParseKdeEntry(socksValue, out var socksHost, out var socksPort))
        {
            var socks = SystemProxyCandidate.Create(socksHost, socksPort, ExternalProxyType.Socks5);
            settings.WithProxy(ExternalProxyProtocol.Http, socks);
            settings.WithProxy(ExternalProxyProtocol.Https, socks);
        }

        return settings;
    }

    /// <summary>
    ///     Reads the <c>[Proxy Settings]</c> section, returning its keys. The first section wins, which
    ///     matches how a KDE app reads the group.
    /// </summary>
    /// <param name="text">The file content.</param>
    /// <returns>The key/value pairs of that section, case-insensitive.</returns>
    public static Dictionary<string, string> ReadProxySettingsSection(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(text)) return result;

        var inSection = false;
        foreach (var rawLine in text.Split(['\r', '\n'], StringSplitOptions.None))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;

            if (line[0] == '[')
            {
                var name = ParseSectionName(line);
                inSection = name.Equals("Proxy Settings", StringComparison.OrdinalIgnoreCase);
                if (inSection && result.Count > 0) break; // a second section is a later duplicate
                continue;
            }

            if (!inSection || !TryReadKeyValue(line, out var key, out var value)) continue;
            result[key] = value;
        }

        return result;
    }

    private static string ParseSectionName(string line)
    {
        var close = line.IndexOf(']');
        return close > 1 ? line[1..close].Trim() : string.Empty;
    }

    private static bool TryReadKeyValue(string line, out string key, out string value)
    {
        key = string.Empty;
        value = string.Empty;
        var equals = line.IndexOf('=');
        if (equals <= 0) return false;

        key = line[..equals].Trim();
        value = line[(equals + 1)..].Trim();
        return key.Length > 0;
    }

    /// <summary>
    ///     Parses one KDE proxy entry: <c>http://host port</c>, <c>http://host:port</c>,
    ///     <c>socks://host 1080</c>, or a bare <c>host:port</c>.
    /// </summary>
    /// <param name="value">The raw entry.</param>
    /// <param name="host">The parsed host.</param>
    /// <param name="port">The parsed port.</param>
    /// <returns><see langword="true" /> when the entry is usable.</returns>
    public static bool TryParseKdeEntry(string? value, out string host, out int port)
    {
        host = string.Empty;
        port = 0;
        if (string.IsNullOrWhiteSpace(value)) return false;

        var text = value.Trim();
        if (text.Length == 0) return false;

        var defaultPort = ResolveDefaultPort(ref text);

        // KDE separates the port with a space; a colon form is also accepted for hand-edited files.
        var explicitPort = false;
        var space = text.IndexOf(' ');
        if (space > 0)
        {
            host = text[..space].Trim();
            explicitPort = int.TryParse(text[(space + 1)..].Trim(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out port);
            if (!explicitPort) port = 0;
        }
        else if (!SystemProxyConfiguration.TryParseAuthority(text, out host, out port))
        {
            return false;
        }
        else
        {
            explicitPort = HasExplicitPort(text);
        }

        host = host.Trim();
        if (host.Length == 0) return false;

        // A host with a space, or one that is only digits, is a malformed entry rather than a proxy.
        if (host.Contains(' ') || AllDigits(host)) return false;

        if (!explicitPort || port is < 1 or > 65535) port = defaultPort;
        return port is >= 1 and <= 65535;
    }

    private static int ResolveDefaultPort(ref string text)
    {
        var schemeSeparator = text.IndexOf("://", StringComparison.Ordinal);
        if (schemeSeparator <= 0) return 8080;

        var scheme = text[..schemeSeparator].ToLowerInvariant();
        text = text[(schemeSeparator + 3)..];
        return scheme switch
        {
            "https" => 443,
            "socks" or "socks5" => 1080,
            _ => 8080,
        };
    }

    private static bool AllDigits(string value)
    {
        if (value.Length == 0) return false;
        foreach (var c in value)
        {
            if (!char.IsDigit(c)) return false;
        }

        return true;
    }

    private static bool HasExplicitPort(string authority)
    {
        if (authority.StartsWith('['))
        {
            var close = authority.IndexOf(']');
            return close > 0 && close + 1 < authority.Length && authority[close + 1] == ':' &&
                   authority.Length > close + 2;
        }

        var colon = authority.LastIndexOf(':');
        return colon >= 0 && authority.IndexOf(':') == colon && colon + 1 < authority.Length;
    }

    private static void AddEntry(SystemProxyConfiguration settings, Dictionary<string, string> keys, string key,
        ExternalProxyProtocol protocol)
    {
        if (!keys.TryGetValue(key, out var value)) return;
        if (!TryParseKdeEntry(value, out var host, out var port)) return;
        settings.WithProxy(protocol, SystemProxyCandidate.Create(host, port));
    }
}
