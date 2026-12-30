using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.Upstream;

/// <summary>
///     Pure parser for the output of <c>scutil --proxy</c>.
///     <para>
///         macOS reports its effective proxy configuration as a property-list dictionary printed with
///         <c>Key : Value</c> lines. The keys this proxy cares about are <c>HTTPEnable</c>/<c>HTTPProxy</c>/
///         <c>HTTPPort</c>, the <c>HTTPS*</c> family, <c>SOCKS*</c>, <c>ProxyAutoConfigEnable</c>/
///         <c>ProxyAutoConfigURLString</c>, <c>ProxyAutoDiscoveryEnable</c>, and <c>ExceptionsList</c>.
///         Address and domain exceptions appear in two separate arrays.
///     </para>
///     Pure: takes text, returns a snapshot, never launches <c>scutil</c> and never throws.
/// </summary>
internal static class MacOsProxyConfigurationParser
{
    /// <summary>
    ///     Parses <c>scutil --proxy</c> output.
    /// </summary>
    /// <param name="output">The command's standard output, or <see langword="null" />.</param>
    /// <returns>The settings; empty when the output is blank or names nothing.</returns>
    public static SystemProxyConfiguration Parse(string? output)
    {
        var settings = new SystemProxyConfiguration { Source = SystemProxySource.MacOs };
        if (string.IsNullOrWhiteSpace(output)) return settings;

        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var exceptions = new List<string>();

        var lines = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        ParseLines(lines, values, exceptions);
        ApplyStaticProxies(settings, values);
        ApplyAutoConfig(settings, values);

        // macOS keeps "*.corp.example" and "10.0.0.0/8" entries in both arrays; join them into the one
        // bypass list the rest of the pipeline understands.
        settings.WithBypass(exceptions.Count == 0 ? null : string.Join(';', exceptions));
        return settings;
    }

    private static void ParseLines(string[] lines, Dictionary<string, string> values, List<string> exceptions)
    {
        var inExceptions = false;
        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;
            ParseLine(line, values, exceptions, ref inExceptions);
        }
    }

    private static void ParseLine(string line, Dictionary<string, string> values, List<string> exceptions,
        ref bool inExceptions)
    {
        if (inExceptions)
        {
            if (TryReadExceptionItem(line, exceptions, out var stillInExceptions)) return;
            inExceptions = stillInExceptions;
        }

        var separator = line.IndexOf(':');
        if (separator <= 0) return;

        var key = line[..separator].Trim();
        var value = Unquote(line[(separator + 1)..].Trim());

        if (key.Equals("ExceptionsList", StringComparison.OrdinalIgnoreCase))
        {
            inExceptions = true;
            return;
        }

        values[key] = value;
    }

    private static bool TryReadExceptionItem(string line, List<string> exceptions, out bool stillInExceptions)
    {
        stillInExceptions = true;
        var separator = line.IndexOf(':');
        if (separator <= 0) return false;

        var arrayKey = line[..separator].Trim();
        if (!int.TryParse(arrayKey, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
        {
            stillInExceptions = false;
            return false;
        }

        var item = Unquote(line[(separator + 1)..].Trim());
        if (item.Length > 0) exceptions.Add(item);
        return true;
    }

    private static void ApplyStaticProxies(SystemProxyConfiguration settings, Dictionary<string, string> values)
    {
        if (IsEnabled(values, "HTTPEnable"))
            AddStatic(settings, ExternalProxyProtocol.Http, values, "HTTPProxy", "HTTPPort", ExternalProxyType.Http);
        if (IsEnabled(values, "HTTPSEnable"))
            AddStatic(settings, ExternalProxyProtocol.Https, values, "HTTPSProxy", "HTTPSPort", ExternalProxyType.Http);
        if (IsEnabled(values, "SOCKSEnable") &&
            TryRead(values, "SOCKSProxy", "SOCKSPort", out var socksHost, out var socksPort))
        {
            var socks = SystemProxyCandidate.Create(socksHost, socksPort, ExternalProxyType.Socks5);
            settings.WithProxy(ExternalProxyProtocol.Http, socks);
            settings.WithProxy(ExternalProxyProtocol.Https, socks);
        }
    }

    private static void ApplyAutoConfig(SystemProxyConfiguration settings, Dictionary<string, string> values)
    {
        if (IsEnabled(values, "ProxyAutoConfigEnable") &&
            values.TryGetValue("ProxyAutoConfigURLString", out var pacUrl) &&
            Uri.TryCreate(pacUrl, UriKind.Absolute, out var pacUri))
        {
            settings.AutoConfigUrl = pacUri;
        }

        if (IsEnabled(values, "ProxyAutoDiscoveryEnable")) settings.AutoDetect = true;
    }

    private static void AddStatic(SystemProxyConfiguration settings, ExternalProxyProtocol protocol,
        Dictionary<string, string> values, string hostKey, string portKey, ExternalProxyType proxyType)
    {
        if (!TryRead(values, hostKey, portKey, out var host, out var port)) return;
        settings.WithProxy(protocol, SystemProxyCandidate.Create(host, port, proxyType));
    }

    private static bool TryRead(Dictionary<string, string> values, string hostKey, string portKey,
        out string host, out int port)
    {
        host = string.Empty;
        port = 0;
        if (!values.TryGetValue(hostKey, out var rawHost) || string.IsNullOrWhiteSpace(rawHost)) return false;
        if (!values.TryGetValue(portKey, out var rawPort)) return false;
        if (!int.TryParse(rawPort, NumberStyles.Integer, CultureInfo.InvariantCulture, out port)) return false;
        if (port is < 1 or > 65535) return false;

        host = rawHost.Trim();
        return host.Length > 0;
    }

    /// <summary>True when a <c>*Enable</c> value means "on": <c>1</c>, <c>true</c>, or <c>yes</c>.</summary>
    /// <param name="values">The parsed key/value pairs.</param>
    /// <param name="key">The enable key.</param>
    /// <returns><see langword="true" /> when the setting is on.</returns>
    public static bool IsEnabled(IReadOnlyDictionary<string, string> values, string key) =>
        values.TryGetValue(key, out var raw) && IsEnabledValue(raw);

    /// <summary>True when a single enable value means "on".</summary>
    /// <param name="value">The raw value.</param>
    /// <returns><see langword="true" /> when the value is <c>1</c>, <c>true</c>, or <c>yes</c>.</returns>
    public static bool IsEnabledValue(string? value) =>
        value is not null &&
        (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
         value.Equals("yes", StringComparison.OrdinalIgnoreCase));

    private static string Unquote(string value)
    {
        if (value.Length >= 2 && (value[0] == '"' && value[^1] == '"' || value[0] == '\'' && value[^1] == '\''))
            return value[1..^1];
        return value;
    }

    /// <summary>
    ///     Splits the <c>SCDynamicStoreCopyProxies</c> exception list value, which may arrive as one
    ///     comma- or semicolon-separated string when a caller flattens the arrays.
    /// </summary>
    /// <param name="value">The raw value.</param>
    /// <returns>The individual exception entries.</returns>
    public static IReadOnlyList<string> SplitExceptions(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return [];
        var result = new List<string>();
        foreach (var part in value.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries))
        {
            var entry = part.Trim();
            if (entry.Length > 0) result.Add(entry);
        }

        return result;
    }

    /// <summary>
    ///     Builds the effective upstream settings for macOS: a static manual proxy wins only when no
    ///     auto-configuration script and no discovery is enabled, because CFNetwork gives PAC precedence.
    /// </summary>
    /// <param name="settings">The parsed snapshot.</param>
    /// <returns>The settings the resolver should act on.</returns>
    public static SystemProxyConfiguration Normalize(SystemProxyConfiguration settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.AutoConfigUrl is null && !settings.AutoDetect) return settings;

        // Keep the PAC source but drop the manual entries: a destination routed by a script must not be
        // routed by a leftover manual proxy at the same time.
        var normalized = new SystemProxyConfiguration
        {
            Source = settings.Source,
            AutoConfigUrl = settings.AutoConfigUrl,
            AutoDetect = settings.AutoDetect,
        };
        normalized.WithBypass(settings.RawBypass);
        return normalized;
    }

    /// <inheritdoc cref="FormatExceptions" />
    /// <param name="entries">The exception entries.</param>
    /// <returns>A semicolon-joined bypass string.</returns>
    public static string FormatExceptions(IEnumerable<string> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var builder = new StringBuilder();
        foreach (var entry in entries)
        {
            var trimmed = entry.Trim();
            if (trimmed.Length == 0) continue;
            if (builder.Length > 0) builder.Append(';');
            builder.Append(trimmed);
        }

        return builder.ToString();
    }
}
