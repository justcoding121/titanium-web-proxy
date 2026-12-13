using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Titanium.Web.Proxy.Helpers.WinHttp;

namespace Titanium.Web.Proxy.Upstream;

/// <summary>
///     Reads the Windows per-user proxy configuration the browser stack itself uses.
///     <para>
///         Two sources, in this order: <c>WinHttpGetIEProxyConfigForCurrentUser</c> (the "Internet
///         Options" per-user settings, which honour a PAC script and WPAD), then - only when that
///         returns nothing usable - <c>WinHttpGetDefaultProxyConfiguration</c> (the machine-wide WinHTTP
///         configuration that <c>netsh winhttp set proxy</c> writes). The machine-wide value is the only
///         place a service account (LocalSystem) can have proxy settings at all, because it has no
///         per-user hive entry.
///     </para>
///     <para>
///         Both WinINet values are <c>protocol=host:port</c> lists that may mix <c>http=</c>,
///         <c>https=</c>, and <c>socks=</c> entries, plus the <c>&lt;-loopback&gt;</c> /
///         <c>&lt;local&gt;</c> pseudo-entries in the bypass list. Parsing is delegated to
///         <see cref="SystemProxyConfiguration.ParseProxyList" /> and <see cref="SystemProxyBypass" />, which
///         are pure and unit-tested independently of this platform.
///     </para>
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WinInetProxyConfigurationReader
{
    /// <summary>
    ///     Reads the current user's WinINet configuration, falling back to the machine-wide WinHTTP
    ///     configuration.
    /// </summary>
    /// <returns>The settings; empty when neither source names a proxy.</returns>
    public static SystemProxyConfiguration Read()
    {
        var perUser = ReadCurrentUser();
        if (!perUser.IsEmpty) return perUser;

        var machine = ReadDefault();
        return machine.IsEmpty ? perUser : machine;
    }

    /// <summary>Reads only the per-user "Internet Options" configuration.</summary>
    /// <returns>The settings; empty when WinINet reports nothing.</returns>
    public static SystemProxyConfiguration ReadCurrentUser()
    {
        var config = new NativeMethods.WinHttp.WinhttpCurrentUserIeProxyConfig();
        bool read;
        try
        {
            read = NativeMethods.WinHttp.WinHttpGetIEProxyConfigForCurrentUser(ref config);
        }
        catch (DllNotFoundException)
        {
            return new SystemProxyConfiguration { Source = SystemProxySource.WindowsWinInet };
        }
        catch (EntryPointNotFoundException)
        {
            return new SystemProxyConfiguration { Source = SystemProxySource.WindowsWinInet };
        }

        try
        {
            var autoDetect = read && config.AutoDetect;
            var autoConfigUrl = read ? Marshal.PtrToStringUni(config.AutoConfigUrl) : null;
            var proxyServer = read ? Marshal.PtrToStringUni(config.Proxy) : null;
            var proxyBypass = read ? Marshal.PtrToStringUni(config.ProxyBypass) : null;

            return ParseCurrentUser(autoDetect, autoConfigUrl, proxyServer, proxyBypass);
        }
        finally
        {
            // WinINet allocates each returned string with GlobalAlloc; every one must be freed even on
            // the early-return paths above.
            FreeGlobal(config.Proxy);
            FreeGlobal(config.ProxyBypass);
            FreeGlobal(config.AutoConfigUrl);
        }
    }

    /// <summary>Reads only the machine-wide WinHTTP configuration (<c>netsh winhttp</c>).</summary>
    /// <returns>The settings; empty when the machine has no WinHTTP proxy.</returns>
    public static SystemProxyConfiguration ReadDefault()
    {
        var config = new NativeMethods.WinHttp.WinhttpProxyInfo();
        bool read;
        try
        {
            read = NativeMethods.WinHttp.WinHttpGetDefaultProxyConfiguration(ref config);
        }
        catch (DllNotFoundException)
        {
            return new SystemProxyConfiguration { Source = SystemProxySource.WindowsWinHttp };
        }
        catch (EntryPointNotFoundException)
        {
            return new SystemProxyConfiguration { Source = SystemProxySource.WindowsWinHttp };
        }

        try
        {
            if (!read || config.AccessType == NativeMethods.WinHttp.AccessType.NoProxy)
                return new SystemProxyConfiguration { Source = SystemProxySource.WindowsWinHttp };

            var proxyServer = Marshal.PtrToStringUni(config.Proxy);
            var proxyBypass = Marshal.PtrToStringUni(config.ProxyBypass);
            return ParseMachineWide(proxyServer, proxyBypass);
        }
        finally
        {
            FreeGlobal(config.Proxy);
            FreeGlobal(config.ProxyBypass);
        }
    }

    /// <summary>
    ///     Builds settings from the four WinINet values. Pure, so the whole mapping - including
    ///     <c>socks=</c> entries and the loopback pseudo-entry - is testable without touching the
    ///     registry.
    /// </summary>
    /// <param name="autoDetect">Whether "Automatically detect settings" (WPAD) is on.</param>
    /// <param name="autoConfigUrl">The PAC URL, or <see langword="null" />.</param>
    /// <param name="proxyServer">The <c>ProxyServer</c> value, or <see langword="null" />.</param>
    /// <param name="proxyBypass">The <c>ProxyOverride</c> value, or <see langword="null" />.</param>
    /// <returns>The settings.</returns>
    public static SystemProxyConfiguration ParseCurrentUser(bool autoDetect, string? autoConfigUrl,
        string? proxyServer, string? proxyBypass)
    {
        var settings = new SystemProxyConfiguration
        {
            Source = SystemProxySource.WindowsWinInet,
            AutoDetect = autoDetect,
        };

        if (!string.IsNullOrWhiteSpace(autoConfigUrl) &&
            Uri.TryCreate(autoConfigUrl.Trim(), UriKind.Absolute, out var pacUri))
        {
            settings.AutoConfigUrl = pacUri;
        }

        foreach (var (protocol, candidate) in SystemProxyConfiguration.ParseProxyList(proxyServer))
        {
            settings.WithProxy(protocol, candidate);
        }

        settings.WithBypass(proxyBypass);

        // WinINet's own precedence: a PAC script or WPAD wins over the manual entries.
        return settings.AutoConfigUrl is not null || settings.AutoDetect
            ? WithoutStaticEntries(settings)
            : settings;
    }

    /// <summary>Builds settings from the machine-wide <c>netsh winhttp</c> values. Pure.</summary>
    /// <param name="proxyServer">The proxy server value, or <see langword="null" />.</param>
    /// <param name="proxyBypass">The bypass list value, or <see langword="null" />.</param>
    /// <returns>The settings.</returns>
    public static SystemProxyConfiguration ParseMachineWide(string? proxyServer, string? proxyBypass)
    {
        var settings = new SystemProxyConfiguration { Source = SystemProxySource.WindowsWinHttp };
        foreach (var (protocol, candidate) in SystemProxyConfiguration.ParseProxyList(proxyServer))
        {
            settings.WithProxy(protocol, candidate);
        }

        settings.WithBypass(proxyBypass);
        return settings;
    }

    /// <summary>
    ///     Parses the text form <c>netsh winhttp show proxy</c> prints, so the machine-wide setting can
    ///     also be read on a host where the WinHTTP interop call is unavailable.
    /// </summary>
    /// <param name="output">The command's standard output.</param>
    /// <returns>The settings; empty when the output says "Direct access".</returns>
    public static SystemProxyConfiguration ParseNetshShowProxy(string? output)
    {
        var settings = new SystemProxyConfiguration { Source = SystemProxySource.WindowsWinHttp };
        if (string.IsNullOrWhiteSpace(output)) return settings;

        string? proxyServer = null;
        string? proxyBypass = null;

        foreach (var rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = rawLine.IndexOf(':');
            if (separator <= 0) continue;

            var key = rawLine[..separator].Trim();
            var value = rawLine[(separator + 1)..].Trim();
            if (value.Length == 0) continue;

            if (key.Contains("Proxy Server", StringComparison.OrdinalIgnoreCase)) proxyServer = value;
            else if (key.Contains("Bypass List", StringComparison.OrdinalIgnoreCase)) proxyBypass = value;
        }

        if (proxyServer is null) return settings;
        if (proxyServer.Equals("(null)", StringComparison.OrdinalIgnoreCase)) return settings;

        return ParseMachineWide(proxyServer, proxyBypass);
    }

    private static SystemProxyConfiguration WithoutStaticEntries(SystemProxyConfiguration settings)
    {
        var stripped = new SystemProxyConfiguration
        {
            Source = settings.Source,
            AutoConfigUrl = settings.AutoConfigUrl,
            AutoDetect = settings.AutoDetect,
        };
        stripped.WithBypass(settings.RawBypass);
        return stripped;
    }

    private static void FreeGlobal(IntPtr pointer)
    {
        if (pointer != IntPtr.Zero) Marshal.FreeHGlobal(pointer);
    }

    /// <summary>
    ///     Formats a resolved upstream as the <c>protocol=host:port</c> value WinINet stores, for logging
    ///     and for round-trip tests. A SOCKS upstream is emitted as <c>socks=</c>.
    /// </summary>
    /// <param name="protocol">The protocol the entry serves.</param>
    /// <param name="candidate">The upstream.</param>
    /// <returns>The formatted entry.</returns>
    public static string FormatEntry(ExternalProxyProtocol protocol, SystemProxyCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        var scheme = candidate.ProxyType switch
        {
            Models.ExternalProxyType.Socks4 => "socks",
            Models.ExternalProxyType.Socks5 => "socks",
            _ => protocol == ExternalProxyProtocol.Https ? "https" : "http",
        };

        return string.Concat(scheme, "=", candidate.HostName, ":",
            candidate.Port.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>
    ///     True when a bypass value carries the <c>&lt;-loopback&gt;</c> pseudo-entry, which is what makes
    ///     WinINet send loopback traffic through the proxy instead of around it.
    /// </summary>
    /// <param name="proxyBypass">The <c>ProxyOverride</c> value.</param>
    /// <returns><see langword="true" /> when loopback is NOT bypassed.</returns>
    public static bool HonoursLoopbackThroughProxy(string? proxyBypass) =>
        SystemProxyBypass.Parse(proxyBypass).BypassLoopback;

    /// <summary>The entries of a bypass value, for diagnostics.</summary>
    /// <param name="proxyBypass">The <c>ProxyOverride</c> value.</param>
    /// <returns>The parsed entries.</returns>
    public static IReadOnlyList<string> DescribeBypass(string? proxyBypass)
    {
        if (string.IsNullOrWhiteSpace(proxyBypass)) return [];

        var result = new List<string>();
        foreach (var part in proxyBypass.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var entry = part.Trim();
            if (entry.Length > 0) result.Add(entry);
        }

        return result;
    }
}
