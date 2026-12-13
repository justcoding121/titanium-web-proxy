using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.Upstream;

/// <summary>
///     Parser for the environment-variable proxy convention
///     (<c>HTTP_PROXY</c>, <c>HTTPS_PROXY</c>, <c>ALL_PROXY</c>, <c>NO_PROXY</c>, <c>FTP_PROXY</c>).
///     <para>
///         Both the upper-case and the lower-case spelling are accepted, with the lower-case form
///         winning when both are present because that is the form the CGI-safe convention expects.
///         <c>ALL_PROXY</c> (and its historical <c>ALL_PROXY</c>-as-<c>SOCKS_PROXY</c> alias) is a
///         fallback for any protocol without a specific variable.
///     </para>
/// </summary>
internal static class EnvironmentProxyParser
{
    /// <summary>The variable names this parser reads, in precedence order within each group.</summary>
    public static IReadOnlyList<string> VariableNames { get; } =
    [
        "http_proxy", "HTTP_PROXY",
        "https_proxy", "HTTPS_PROXY",
        "all_proxy", "ALL_PROXY",
        "ftp_proxy", "FTP_PROXY",
        "no_proxy", "NO_PROXY",
    ];

    /// <summary>
    ///     Builds settings from a variable lookup.
    /// </summary>
    /// <param name="lookup">Reads one variable; returns <see langword="null" /> when unset.</param>
    /// <returns>The settings; empty when no variable names a proxy.</returns>
    public static SystemProxyConfiguration Parse(Func<string, string?> lookup)
    {
        ArgumentNullException.ThrowIfNull(lookup);

        var settings = new SystemProxyConfiguration { Source = SystemProxySource.Environment };

        var http = FirstSet(lookup, "http_proxy", "HTTP_PROXY");
        var https = FirstSet(lookup, "https_proxy", "HTTPS_PROXY");
        var all = FirstSet(lookup, "all_proxy", "ALL_PROXY", "socks_proxy", "SOCKS_PROXY");
        var ftp = FirstSet(lookup, "ftp_proxy", "FTP_PROXY");

        // An ftp_proxy is only a last-resort HTTP hop: this proxy has no FTP support, and inventing one
        // for HTTPS would send a TLS tunnel to an FTP-only proxy.
        Add(settings, ExternalProxyProtocol.Http, http ?? all ?? ftp);
        Add(settings, ExternalProxyProtocol.Https, https ?? all);

        settings.WithBypass(FirstSet(lookup, "no_proxy", "NO_PROXY"));
        return settings;
    }

    /// <summary>
    ///     Builds settings from the process environment.
    /// </summary>
    /// <returns>The settings; empty when no variable names a proxy.</returns>
    public static SystemProxyConfiguration Parse() => Parse(Environment.GetEnvironmentVariable);

    private static void Add(SystemProxyConfiguration settings, ExternalProxyProtocol protocol, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        if (!TryParseValue(value, protocol, out var candidate)) return;
        settings.WithProxy(protocol, candidate);
    }

    /// <summary>
    ///     Parses one variable value: <c>host:port</c>, <c>[v6]:port</c>, or a full URL with an optional
    ///     scheme that selects the protocol (<c>socks5://host:1080</c> → SOCKS5).
    /// </summary>
    /// <param name="value">The raw variable value.</param>
    /// <param name="protocol">The protocol the variable names, used to pick a default port.</param>
    /// <param name="candidate">The parsed candidate.</param>
    /// <returns><see langword="true" /> when the value is a usable proxy.</returns>
    public static bool TryParseValue(string? value, ExternalProxyProtocol protocol,
        out SystemProxyCandidate candidate)
    {
        candidate = SystemProxyCandidate.Direct;
        if (string.IsNullOrWhiteSpace(value)) return false;

        var text = value.Trim();
        if (text.Length == 0) return false;

        var proxyType = ExternalProxyType.Http;
        var defaultPort = protocol == ExternalProxyProtocol.Https ? 443 : 8080;

        var schemeSeparator = text.IndexOf("://", StringComparison.Ordinal);
        if (schemeSeparator > 0)
        {
            var scheme = text[..schemeSeparator].ToLowerInvariant();
            switch (scheme)
            {
                case "http":
                    defaultPort = 80;
                    break;
                case "https":
                    defaultPort = 443;
                    break;
                case "socks":
                case "socks4":
                case "socks4a":
                    proxyType = ExternalProxyType.Socks4;
                    defaultPort = 1080;
                    break;
                case "socks5":
                case "socks5h":
                    proxyType = ExternalProxyType.Socks5;
                    defaultPort = 1080;
                    break;
                default:
                    // An unknown scheme is not a proxy this proxy can speak; reject rather than guess.
                    return false;
            }
        }

        // Strip a scheme, any user info (credentials in the URL are not read from the environment), and
        // a path, so only the authority remains for the splitter.
        var authority = text;
        if (schemeSeparator > 0) authority = authority[(schemeSeparator + 3)..];

        var at = authority.LastIndexOf('@');
        if (at >= 0) authority = authority[(at + 1)..];

        var slash = authority.IndexOf('/');
        if (slash >= 0) authority = authority[..slash];

        if (!SystemProxyConfiguration.TryParseAuthority(authority, out var host, out var port)) return false;
        if (host.Length == 0) return false;

        // An authority with no explicit port takes the scheme default; TryParseAuthority already
        // applied its own default, so only override when the text genuinely had no port.
        if (!HasExplicitPort(authority)) port = defaultPort;
        if (port is < 1 or > 65535) return false;

        candidate = SystemProxyCandidate.Create(host, port, proxyType);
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
        if (colon < 0) return false;
        // More than one colon with no brackets is an unbracketed IPv6 literal, which has no port.
        return authority.IndexOf(':') == colon && colon + 1 < authority.Length;
    }

    private static string? FirstSet(Func<string, string?> lookup, params string[] names)
    {
        foreach (var name in names)
        {
            var value = lookup(name);
            if (!string.IsNullOrWhiteSpace(value)) return value;
        }

        return null;
    }
}
