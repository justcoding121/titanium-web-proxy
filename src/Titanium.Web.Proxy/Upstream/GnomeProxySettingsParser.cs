using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.Upstream;

/// <summary>
///     Pure parser for the GNOME <c>org.gnome.system.proxy</c> schema, as read through
///     <c>gsettings get</c>.
///     <para>
///         Keys read: <c>mode</c> (<c>none</c> / <c>manual</c> / <c>auto</c>), <c>autoconfig-url</c>,
///         <c>ignore-hosts</c>, and the <c>http</c>/<c>https</c>/<c>socks</c>/<c>ftp</c> sub-schemas with
///         their <c>host</c>/<c>port</c>/<c>enabled</c> keys. <c>gsettings</c> prints string values in
///         single quotes and arrays with bracket syntax, which this parser unwraps.
///     </para>
///     Pure: the caller supplies the raw values, so this runs on any platform.
/// </summary>
internal static class GnomeProxySettingsParser
{
    /// <summary>The GNOME proxy mode that means "use the static entries".</summary>
    public const string ManualMode = "manual";

    /// <summary>The GNOME proxy mode that means "use the auto-configuration URL".</summary>
    public const string AutoMode = "auto";

    /// <summary>
    ///     Parses a GNOME snapshot.
    /// </summary>
    /// <param name="lookup">
    ///     Reads one key: first argument is the schema suffix (<c>""</c> for <c>org.gnome.system.proxy</c>
    ///     itself, otherwise <c>".http"</c> etc.), second is the key name. Returns the raw
    ///     <c>gsettings get</c> output, or <see langword="null" /> when unavailable.
    /// </param>
    /// <returns>The settings; empty when the mode names nothing usable.</returns>
    public static SystemProxyConfiguration Parse(Func<string, string, string?> lookup)
    {
        ArgumentNullException.ThrowIfNull(lookup);

        var settings = new SystemProxyConfiguration { Source = SystemProxySource.Gnome };
        var mode = Unquote(lookup(string.Empty, "mode"));
        settings.WithBypass(ParseGsettingsArray(lookup(string.Empty, "ignore-hosts")));

        if (mode.Equals(AutoMode, StringComparison.OrdinalIgnoreCase) &&
            Uri.TryCreate(Unquote(lookup(string.Empty, "autoconfig-url")), UriKind.Absolute, out var pacUri))
        {
            settings.AutoConfigUrl = pacUri;
            return settings;
        }

        if (!mode.Equals(ManualMode, StringComparison.OrdinalIgnoreCase)) return settings;

        AddStatic(settings, lookup, ".http", ExternalProxyProtocol.Http, ExternalProxyType.Http, 80);
        AddStatic(settings, lookup, ".https", ExternalProxyProtocol.Https, ExternalProxyType.Http, 443);

        // A SOCKS hop in GNOME serves both schemes; register it for both so a TLS destination through it
        // does not silently fall back to DIRECT.
        if (TryRead(lookup, ".socks", out var socksHost, out var socksPort))
        {
            var socks = SystemProxyCandidate.Create(socksHost, socksPort, ExternalProxyType.Socks5);
            settings.WithProxy(ExternalProxyProtocol.Http, socks);
            settings.WithProxy(ExternalProxyProtocol.Https, socks);
        }

        return settings;
    }

    /// <summary>
    ///     Unwraps the single quotes <c>gsettings get</c> puts around string values.
    /// </summary>
    /// <param name="value">The raw value.</param>
    /// <returns>The unquoted value, or the input when it is not quoted.</returns>
    public static string Unquote(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;

        var trimmed = value.Trim();
        if (trimmed.Length == 0) return string.Empty;

        if (trimmed.Length >= 2 && trimmed[0] == '\'' && trimmed[^1] == '\'')
        {
            // gsettings escapes an embedded quote as \' inside the single-quoted form.
            return trimmed[1..^1].Replace("\\'", "'", StringComparison.Ordinal);
        }

        if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"') return trimmed[1..^1];
        return trimmed;
    }

    /// <summary>
    ///     Parses a gsettings array value such as <c>['localhost', '127.0.0.1']</c> into a
    ///     semicolon-joined bypass string. <c>@as []</c> and <c>[]</c> are both empty.
    /// </summary>
    /// <param name="value">The raw array value.</param>
    /// <returns>The bypass string, or <see langword="null" /> when the array is empty.</returns>
    public static string? ParseGsettingsArray(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;

        var trimmed = value.Trim();
        var open = trimmed.IndexOf('[');
        var close = trimmed.LastIndexOf(']');
        if (open < 0 || close <= open) return null;

        var inner = trimmed[(open + 1)..close];
        if (inner.Trim().Length == 0) return null;

        var builder = new StringBuilder();
        foreach (var rawEntry in SplitArrayEntries(inner))
        {
            var entry = Unquote(rawEntry.Trim());
            if (entry.Length == 0) continue;
            if (builder.Length > 0) builder.Append(';');
            builder.Append(entry);
        }

        return builder.Length == 0 ? null : builder.ToString();
    }

    /// <summary>
    ///     Splits the inside of a gsettings array on commas that are not inside a quoted string.
    /// </summary>
    /// <param name="inner">The text between the brackets.</param>
    /// <returns>The raw entries.</returns>
    public static IReadOnlyList<string> SplitArrayEntries(string inner)
    {
        var entries = new List<string>();
        if (string.IsNullOrEmpty(inner)) return entries;

        var current = new StringBuilder();
        var quote = '\0';
        var i = 0;
        while (i < inner.Length)
        {
            if (quote != '\0')
            {
                i = ConsumeQuoted(inner, i, quote, current, out quote);
                continue;
            }

            var c = inner[i];
            if (ReadQuote(c, ref quote))
            {
                current.Append(c);
                i++;
                continue;
            }

            if (c == ',')
            {
                entries.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(c);
            }

            i++;
        }

        if (current.Length > 0) entries.Add(current.ToString());
        return entries;
    }

    private static int ConsumeQuoted(string inner, int index, char quote, StringBuilder current, out char nextQuote)
    {
        var c = inner[index];
        if (c == '\\' && index + 1 < inner.Length)
        {
            current.Append(c).Append(inner[index + 1]);
            nextQuote = quote;
            return index + 2;
        }

        current.Append(c);
        nextQuote = c == quote ? '\0' : quote;
        return index + 1;
    }

    private static bool ReadQuote(char c, ref char quote)
    {
        if (c is not ('\'' or '"')) return false;
        quote = c;
        return true;
    }

    private static void AddStatic(SystemProxyConfiguration settings, Func<string, string, string?> lookup,
        string schemaSuffix, ExternalProxyProtocol protocol, ExternalProxyType proxyType, int defaultPort)
    {
        if (!TryRead(lookup, schemaSuffix, out var host, out var port)) return;
        _ = defaultPort;
        settings.WithProxy(protocol, SystemProxyCandidate.Create(host, port, proxyType));
    }

    private static bool TryRead(Func<string, string, string?> lookup, string schemaSuffix, out string host,
        out int port)
    {
        host = string.Empty;
        port = 0;

        // GNOME marks a manual entry disabled with enabled=false; that entry must not be used.
        var enabled = lookup(schemaSuffix, "enabled");
        if (!string.IsNullOrWhiteSpace(enabled) && !ParseBoolean(enabled)) return false;

        var rawHost = Unquote(lookup(schemaSuffix, "host"));
        if (rawHost.Length == 0 || rawHost == "''") return false;

        var rawPort = Unquote(lookup(schemaSuffix, "port"));
        if (!int.TryParse(rawPort, NumberStyles.Integer, CultureInfo.InvariantCulture, out port)) return false;
        if (port is < 1 or > 65535) return false;

        host = rawHost;
        return true;
    }

    /// <summary>Parses a gsettings boolean: <c>true</c>, <c>false</c>, <c>1</c>, <c>0</c>.</summary>
    /// <param name="value">The raw value.</param>
    /// <returns><see langword="true" /> when the value is truthy.</returns>
    public static bool ParseBoolean(string? value)
    {
        var text = Unquote(value);
        if (text.Length == 0) return false;
        if (text.Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
        if (text.Equals("false", StringComparison.OrdinalIgnoreCase)) return false;
        return text == "1";
    }
}
