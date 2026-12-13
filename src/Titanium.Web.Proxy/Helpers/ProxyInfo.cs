using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Upstream;

namespace Titanium.Web.Proxy.Helpers;

internal class ProxyInfo
{
    internal ProxyInfo(bool? autoDetect, string? autoConfigUrl, int? proxyEnable, string? proxyServer,
        string? proxyOverride)
    {
        AutoDetect = autoDetect;
        AutoConfigUrl = autoConfigUrl;
        ProxyEnable = proxyEnable;
        ProxyServer = proxyServer;
        ProxyOverride = proxyOverride;

        if (proxyServer != null) Proxies = GetSystemProxyValues(proxyServer).ToDictionary(x => x.ProtocolType);

        // Pseudo-entries are matched case-insensitively: WinINet itself compares them that way, and a
        // hand-edited or group-policy-supplied override can spell them "<-Loopback>" or "<LOCAL>".
        var overrides = new List<string>();
        if (proxyOverride != null)
        {
            foreach (var overrideHost in proxyOverride.Split(';'))
            {
                var entry = overrideHost.Trim();
                if (entry.Equals("<-loopback>", StringComparison.OrdinalIgnoreCase))
                    BypassLoopback = true;
                else if (entry.Equals("<local>", StringComparison.OrdinalIgnoreCase))
                    BypassOnLocal = true;
                else if (entry.Length > 0)
                    overrides.Add(BypassStringEscape(entry));
            }

            if (overrides.Count > 0) BypassList = overrides.ToArray();
        }

        // The parsed bypass list, including the loopback and local-name pseudo-entries, is the single
        // source of truth for the system-upstream resolver. The regex list above is retained for the
        // legacy WebProxy fallback only.
        Bypass = SystemProxyBypass.Parse(proxyOverride);
        StaticProxies = ParseStaticProxies(proxyServer);
    }

    internal bool? AutoDetect { get; }

    internal string? AutoConfigUrl { get; }

    internal int? ProxyEnable { get; }

    internal string? ProxyServer { get; }

    internal string? ProxyOverride { get; }

    internal bool BypassLoopback { get; }

    internal bool BypassOnLocal { get; }

    internal Dictionary<ProxyProtocolType, HttpSystemProxyValue>? Proxies { get; }

    internal string[]? BypassList { get; }

    /// <summary>The bypass list with the loopback and local-name pseudo-entries applied.</summary>
    internal SystemProxyBypass Bypass { get; }

    /// <summary>
    ///     The static entries with their wire protocol preserved, so a <c>socks=</c> or <c>https=</c>
    ///     setting is not silently treated as a cleartext HTTP proxy.
    /// </summary>
    internal IReadOnlyList<(ProxyProtocolType Protocol, SystemProxyCandidate Candidate)> StaticProxies { get; }

    private static string BypassStringEscape(string rawString)
    {
        var match =
            new Regex("^(?<scheme>.*://)?(?<host>[^:]*)(?<port>:[0-9]{1,5})?$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                TimeSpan.FromSeconds(1)).Match(rawString);
        string empty1;
        string rawString1;
        string empty2;
        if (match.Success)
        {
            empty1 = match.Groups["scheme"].Value;
            rawString1 = match.Groups["host"].Value;
            empty2 = match.Groups["port"].Value;
        }
        else
        {
            empty1 = string.Empty;
            rawString1 = rawString;
            empty2 = string.Empty;
        }

        var str1 = ConvertRegexReservedChars(empty1);
        var str2 = ConvertRegexReservedChars(rawString1);
        var str3 = ConvertRegexReservedChars(empty2);
        if (str1 == string.Empty) str1 = "(?:.*://)?";

        if (str3 == string.Empty) str3 = "(?::[0-9]{1,5})?";

        return "^" + str1 + str2 + str3 + "$";
    }

    private static string ConvertRegexReservedChars(string rawString)
    {
        if (rawString.Length == 0) return rawString;

        var stringBuilder = new StringBuilder();
        foreach (var ch in rawString)
        {
            if ("#$()+.?[\\^{|".Contains(ch))
                stringBuilder.Append('\\');
            else if (ch == 42) stringBuilder.Append('.');

            stringBuilder.Append(ch);
        }

        return stringBuilder.ToString();
    }

    internal static ProxyProtocolType? ParseProtocolType(string protocolTypeStr)
    {
        if (protocolTypeStr == null) return null;

        ProxyProtocolType? protocolType = null;
        if (protocolTypeStr.Equals(Proxy.ProxyServer.UriSchemeHttp, StringComparison.InvariantCultureIgnoreCase))
            protocolType = ProxyProtocolType.Http;
        else if (protocolTypeStr.Equals(Proxy.ProxyServer.UriSchemeHttps,
                     StringComparison.InvariantCultureIgnoreCase))
            protocolType = ProxyProtocolType.Https;

        return protocolType;
    }

    /// <summary>
    ///     Parse the system proxy setting values. The registry/WinINet <c>ProxyServer</c> value takes
    ///     two forms: either a semicolon-separated list of <c>protocol=host:port</c> entries (the
    ///     "Use different proxy for each protocol" case), or - the common case when a user sets a
    ///     single proxy without expanding "Advanced" - one bare <c>host:port</c> entry with no
    ///     protocol prefix at all, meaning "use this proxy for every protocol". Every entry is parsed
    ///     independently so a mix of both forms across ';'-separated entries still resolves correctly.
    /// </summary>
    /// <param name="proxyServerValues"></param>
    /// <returns></returns>
    internal static List<HttpSystemProxyValue> GetSystemProxyValues(string? proxyServerValues)
    {
        var result = new List<HttpSystemProxyValue>();

        if (string.IsNullOrWhiteSpace(proxyServerValues)) return result;

        foreach (var str in proxyServerValues.Split(';'))
            result.AddRange(ParseProxyValue(str));

        return result;
    }

    /// <summary>
    ///     Parses the static entries while keeping the wire protocol: a <c>socks=</c> entry becomes a
    ///     SOCKS5 candidate and an <c>https=</c> entry keeps <see cref="ExternalProxyType.Http" /> (it is
    ///     the CONNECT target scheme, not a TLS-wrapped proxy). The protocol key is the destination
    ///     protocol the entry serves.
    /// </summary>
    /// <param name="proxyServerValues">The <c>ProxyServer</c> value.</param>
    /// <returns>The parsed entries in declaration order; empty for a blank value.</returns>
    internal static IReadOnlyList<(ProxyProtocolType Protocol, SystemProxyCandidate Candidate)>
        ParseStaticProxies(string? proxyServerValues)
    {
        var result = new List<(ProxyProtocolType, SystemProxyCandidate)>();
        if (string.IsNullOrWhiteSpace(proxyServerValues)) return result;

        foreach (var (protocol, candidate) in SystemProxyConfiguration.ParseProxyList(proxyServerValues))
        {
            var mapped = protocol == ExternalProxyProtocol.Https ? ProxyProtocolType.Https : ProxyProtocolType.Http;
            var existing = result.FindIndex(x => x.Item1 == mapped);
            if (existing >= 0) result[existing] = (mapped, candidate);
            else result.Add((mapped, candidate));
        }

        return result;
    }

    /// <summary>
    ///     Parses one <c>ProxyServer</c> entry, returning one <see cref="HttpSystemProxyValue" /> for a
    ///     <c>protocol=host:port</c> entry, or two (HTTP and HTTPS) for a bare global <c>host:port</c>
    ///     entry. Returns an empty sequence - never throws - for a malformed entry, so a single bad
    ///     entry cannot take down proxy resolution for every other entry in the list.
    /// </summary>
    /// <param name="value"></param>
    /// <returns></returns>
    private static IEnumerable<HttpSystemProxyValue> ParseProxyValue(string value)
    {
        var tmp = Regex.Replace(value, @"\s+", " ", RegexOptions.None, TimeSpan.FromSeconds(1)).Trim();
        if (tmp.Length == 0) yield break;

        var equalsIndex = tmp.IndexOf('=');
        if (equalsIndex >= 0)
        {
            var protocolTypeStr = tmp.Substring(0, equalsIndex);
            var protocolType = ParseProtocolType(protocolTypeStr);

            // An unrecognized protocol prefix (e.g. "ftp=", "socks="): Titanium only forwards
            // HTTP/HTTPS via this path, so silently skip rather than misattributing the entry.
            if (!protocolType.HasValue) yield break;

            if (!AuthorityParser.TryParse(tmp.Substring(equalsIndex + 1), -1, out var host, out var port) ||
                port < 0)
                yield break;

            yield return new HttpSystemProxyValue(host, port, protocolType.Value);
        }
        else
        {
            // Bare "host:port" (or bracketed "[::1]:port") with no protocol prefix - applies to both.
            if (!AuthorityParser.TryParse(tmp, -1, out var host, out var port) || port < 0) yield break;

            yield return new HttpSystemProxyValue(host, port, ProxyProtocolType.Http);
            yield return new HttpSystemProxyValue(host, port, ProxyProtocolType.Https);
        }
    }
}
