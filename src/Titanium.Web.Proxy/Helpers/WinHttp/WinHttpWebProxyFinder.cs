using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.Helpers.WinHttp;

[SupportedOSPlatform("windows")]
internal sealed class WinHttpWebProxyFinder : IDisposable
{
    private readonly WinHttpHandle? session;
    private bool autoDetectFailed;

    private bool disposed;
    private AutoWebProxyState state;

    public WinHttpWebProxyFinder()
    {
        session = NativeMethods.WinHttp.WinHttpOpen(null, NativeMethods.WinHttp.AccessType.NoProxy, null, null, 0);
        if (session == null || session.IsInvalid)
        {
            _ = GetLastWin32Error();
        }
        else
        {
            var downloadTimeout = 60 * 1000;
            if (NativeMethods.WinHttp.WinHttpSetTimeouts(session, downloadTimeout, downloadTimeout, downloadTimeout,
                    downloadTimeout))
                return;

            _ = GetLastWin32Error();
        }
    }

    public ICredentials? Credentials { get; set; }

    public ProxyInfo? ProxyInfo { get; internal set; }

    public bool BypassLoopback { get; internal set; }

    public bool BypassOnLocal { get; internal set; }

    public Uri? AutomaticConfigurationScript { get; internal set; }

    public bool AutomaticallyDetectSettings { get; internal set; }

    private WebProxy? Proxy { get; set; }

    public void Dispose()
    {
        if (disposed) return;

        disposed = true;

        if (session == null || session.IsInvalid) return;

        session.Close();
    }

    public bool GetAutoProxies(Uri destination, out IList<string>? proxyList)
    {
        proxyList = null;
        if (session == null || session.IsInvalid || state == AutoWebProxyState.UnrecognizedScheme) return false;

        string? proxyListString = null;
        var errorCode = NativeMethods.WinHttp.ErrorCodes.AudodetectionFailed;
        if (AutomaticallyDetectSettings && !autoDetectFailed)
        {
            errorCode = (NativeMethods.WinHttp.ErrorCodes)GetAutoProxies(destination, null, out proxyListString);
            autoDetectFailed = IsErrorFatalForAutoDetect(errorCode);
            if (errorCode == NativeMethods.WinHttp.ErrorCodes.UnrecognizedScheme)
            {
                state = AutoWebProxyState.UnrecognizedScheme;
                return false;
            }
        }

        if (AutomaticConfigurationScript != null && IsRecoverableAutoProxyError(errorCode))
            errorCode = (NativeMethods.WinHttp.ErrorCodes)GetAutoProxies(destination, AutomaticConfigurationScript,
                out proxyListString);

        state = GetStateFromErrorCode(errorCode);
        if (state != AutoWebProxyState.Completed) return false;

        if (!string.IsNullOrEmpty(proxyListString))
        {
            proxyListString = RemoveWhitespaces(proxyListString);
            proxyList = proxyListString.Split(';');
        }

        return true;
    }

    public IExternalProxy? GetProxy(Uri destination)
    {
        // PAC/static-bypass precedence (matches WinHTTP's own division of responsibility, not a
        // Titanium-specific choice): when auto-detect or an auto-config script resolves a proxy for
        // this URL, that result is authoritative and the static bypass list is not re-applied to it -
        // a PAC script is expected to return DIRECT itself for whatever it wants bypassed, and
        // WinHttpGetProxyForUrl performs no bypass filtering of its own. The static bypass list
        // (Proxy.IsBypassed / <-loopback>/<local>) governs only the static ProxyServer fallback below.
        if (GetAutoProxies(destination, out var proxies))
        {
            if (proxies == null) return null;

            if (!TryPickFirstUsableProxy(proxies, out var host, out var port)) return null;

            // Authenticate to the system proxy with the current user's default credentials via
            // integrated auth (NTLM/Negotiate). This only takes effect if the proxy issues a 407
            // challenge, and mirrors how Windows authenticates to auto-detected proxies. Explicit
            // Basic credentials cannot be recovered from WinHTTP auto-config, so they are not set.
            return new ExternalProxy(host, port) { UseDefaultCredentials = true };
        }

        if (IsBypassedByStaticRules(destination)) return null;

        var protocolType = ProxyInfo.ParseProtocolType(destination.Scheme);
        if (protocolType.HasValue)
        {
            // Prefer the entry that preserves the configured wire protocol (socks=, https=), then fall
            // back to the legacy HttpSystemProxyValue map that only knows HTTP/HTTPS.
            var staticEntries = ProxyInfo?.StaticProxies;
            if (staticEntries != null)
            {
                foreach (var (protocol, candidate) in staticEntries)
                {
                    if (protocol != protocolType.Value) continue;

                    return new ExternalProxy(candidate.HostName, candidate.Port)
                    {
                        ProxyType = candidate.ProxyType,
                        UseDefaultCredentials = candidate.ProxyType is ExternalProxyType.Http
                            or ExternalProxyType.Https,
                    };
                }
            }

            HttpSystemProxyValue? value = null;
            if (ProxyInfo?.Proxies?.TryGetValue(protocolType.Value, out value) == true)
            {
                var systemProxy = new ExternalProxy(value.HostName, value.Port);
                return systemProxy;
            }
        }

        return null;
    }

    /// <summary>
    ///     Applies the static bypass rules to one destination.
    ///     <para>
    ///         WinINet bypasses loopback unless the override list contains <c>&lt;-loopback&gt;</c>. That
    ///         pseudo-entry is what makes "send localhost through the proxy" work, so it has to be
    ///         honored here rather than folded away by <see cref="WebProxy" />'s own local-bypass flag,
    ///         which has no way to express "do not bypass loopback".
    ///     </para>
    /// </summary>
    private bool IsBypassedByStaticRules(Uri destination)
    {
        var bypass = ProxyInfo?.Bypass;
        if (bypass != null)
            return bypass.IsBypassed(destination.Host, destination.IsDefaultPort ? DefaultPort(destination) : destination.Port);

        return Proxy?.IsBypassed(destination) == true;
    }

    private static int DefaultPort(Uri destination) =>
        destination.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ? 443 : 80;

    /// <summary>
    ///     Picks the first usable "host:port" entry from an ordered PAC/auto-detect proxy candidate
    ///     list. <c>WinHttpGetProxyForUrl</c> returns an ordered, semicolon-separated list of proxy
    ///     servers (WinHTTP itself strips the "PROXY"/"SOCKS" access-type keyword before returning it),
    ///     and a caller is expected to try them in order. This proxy has no failover-on-connect-failure
    ///     path today, so the practical fix is to walk the list for the first entry that actually
    ///     parses as a valid authority rather than blindly trusting index 0 - a PAC script can return
    ///     garbage for one entry and a usable proxy for the next, and a hard <c>int.Parse</c> on index 0
    ///     would crash proxy resolution for every request instead of falling back to a later entry.
    /// </summary>
    internal static bool TryPickFirstUsableProxy(IList<string> candidates, out string host, out int port)
    {
        foreach (var candidate in candidates)
            if (AuthorityParser.TryParse(candidate, 80, out host, out port))
                return true;

        host = string.Empty;
        port = 0;
        return false;
    }

    public void LoadFromIe()
    {
        var pi = GetProxyInfo();
        ProxyInfo = pi;
        AutomaticallyDetectSettings = pi.AutoDetect == true;
        AutomaticConfigurationScript = pi.AutoConfigUrl == null ? null : new Uri(pi.AutoConfigUrl);
        BypassLoopback = pi.BypassLoopback;
        BypassOnLocal = pi.BypassOnLocal;
        Proxy = new WebProxy(new Uri("http://localhost"), BypassOnLocal, pi.BypassList); // NOSONAR S1075 -- WinHTTP fallback proxy fixture requires an absolute URI.
    }

    internal void UsePacFile(Uri upstreamProxyConfigurationScript)
    {
        AutomaticallyDetectSettings = true;
        AutomaticConfigurationScript = upstreamProxyConfigurationScript;
        BypassLoopback = true;
        BypassOnLocal = false;
        Proxy = new WebProxy(new Uri("http://localhost"), BypassOnLocal); // NOSONAR S1075 -- WinHTTP PAC fallback requires an absolute URI.
    }

    private static ProxyInfo GetProxyInfo()
    {
        var proxyConfig = new NativeMethods.WinHttp.WinhttpCurrentUserIeProxyConfig();
        try
        {
            ProxyInfo result;
            if (NativeMethods.WinHttp.WinHttpGetIEProxyConfigForCurrentUser(ref proxyConfig))
            {
                result = new ProxyInfo(
                    proxyConfig.AutoDetect,
                    Marshal.PtrToStringUni(proxyConfig.AutoConfigUrl),
                    null,
                    Marshal.PtrToStringUni(proxyConfig.Proxy),
                    Marshal.PtrToStringUni(proxyConfig.ProxyBypass));
            }
            else
            {
                if (Marshal.GetLastWin32Error() == 8)
                    throw new InvalidOperationException("WinHTTP could not allocate the proxy configuration.");

                result = new ProxyInfo(true, null, null, null, null);
            }

            return result;
        }
        finally
        {
            Marshal.FreeHGlobal(proxyConfig.Proxy);
            Marshal.FreeHGlobal(proxyConfig.ProxyBypass);
            Marshal.FreeHGlobal(proxyConfig.AutoConfigUrl);
        }
    }

    public void Reset()
    {
        state = AutoWebProxyState.Uninitialized;
        autoDetectFailed = false;
    }

    private int GetAutoProxies(Uri destination, Uri? scriptLocation, out string? proxyListString)
    {
        var num = 0;
        var autoProxyOptions = new NativeMethods.WinHttp.WinhttpAutoproxyOptions();
        autoProxyOptions.AutoLogonIfChallenged = false;
        if (scriptLocation == null)
        {
            autoProxyOptions.Flags = NativeMethods.WinHttp.AutoProxyFlags.AutoDetect;
            autoProxyOptions.AutoConfigUrl = null;
            autoProxyOptions.AutoDetectFlags =
                NativeMethods.WinHttp.AutoDetectType.Dhcp | NativeMethods.WinHttp.AutoDetectType.DnsA;
        }
        else
        {
            autoProxyOptions.Flags = NativeMethods.WinHttp.AutoProxyFlags.AutoProxyConfigUrl;
            autoProxyOptions.AutoConfigUrl = scriptLocation.ToString();
            autoProxyOptions.AutoDetectFlags = NativeMethods.WinHttp.AutoDetectType.None;
        }

        if (!WinHttpGetProxyForUrl(destination.ToString(), ref autoProxyOptions, out proxyListString))
        {
            num = GetLastWin32Error();

            if (num == (int)NativeMethods.WinHttp.ErrorCodes.LoginFailure && Credentials != null)
            {
                autoProxyOptions.AutoLogonIfChallenged = true;
                if (!WinHttpGetProxyForUrl(destination.ToString(), ref autoProxyOptions, out proxyListString))
                    num = GetLastWin32Error();
            }
        }

        return num;
    }

    private bool WinHttpGetProxyForUrl(string destination,
        ref NativeMethods.WinHttp.WinhttpAutoproxyOptions autoProxyOptions, out string? proxyListString)
    {
        proxyListString = null;
        var currentSession = session;
        if (currentSession == null || currentSession.IsInvalid) return false;

        bool flag;
        var proxyInfo = new NativeMethods.WinHttp.WinhttpProxyInfo();
        try
        {
            flag = NativeMethods.WinHttp.WinHttpGetProxyForUrl(currentSession, destination, ref autoProxyOptions,
                out proxyInfo);
            if (flag) proxyListString = Marshal.PtrToStringUni(proxyInfo.Proxy);
        }
        finally
        {
            Marshal.FreeHGlobal(proxyInfo.Proxy);
            Marshal.FreeHGlobal(proxyInfo.ProxyBypass);
        }

        return flag;
    }

    private static int GetLastWin32Error()
    {
        var lastWin32Error = Marshal.GetLastWin32Error();
        if (lastWin32Error == 8)
            throw new InvalidOperationException("WinHTTP could not allocate proxy discovery data.");

        return lastWin32Error;
    }

    private static bool IsRecoverableAutoProxyError(NativeMethods.WinHttp.ErrorCodes errorCode)
    {
        switch (errorCode)
        {
            case NativeMethods.WinHttp.ErrorCodes.AutoProxyServiceError:
            case NativeMethods.WinHttp.ErrorCodes.AudodetectionFailed:
            case NativeMethods.WinHttp.ErrorCodes.BadAutoProxyScript:
            case NativeMethods.WinHttp.ErrorCodes.UnableToDownloadScript:
            case NativeMethods.WinHttp.ErrorCodes.LoginFailure:
            case NativeMethods.WinHttp.ErrorCodes.OperationCancelled:
            case NativeMethods.WinHttp.ErrorCodes.Timeout:
            case NativeMethods.WinHttp.ErrorCodes.UnrecognizedScheme:
                return true;
            default:
                return false;
        }
    }

    private static AutoWebProxyState GetStateFromErrorCode(NativeMethods.WinHttp.ErrorCodes errorCode)
    {
        if (errorCode == 0L) return AutoWebProxyState.Completed;

        switch (errorCode)
        {
            case NativeMethods.WinHttp.ErrorCodes.UnableToDownloadScript:
                return AutoWebProxyState.DownloadFailure;
            case NativeMethods.WinHttp.ErrorCodes.AutoProxyServiceError:
            case NativeMethods.WinHttp.ErrorCodes.InvalidUrl:
            case NativeMethods.WinHttp.ErrorCodes.BadAutoProxyScript:
                return AutoWebProxyState.Completed;
            case NativeMethods.WinHttp.ErrorCodes.AudodetectionFailed:
                return AutoWebProxyState.DiscoveryFailure;
            case NativeMethods.WinHttp.ErrorCodes.UnrecognizedScheme:
                return AutoWebProxyState.UnrecognizedScheme;
            default:
                return AutoWebProxyState.CompilationFailure;
        }
    }

    private static string RemoveWhitespaces(string value)
    {
        return string.Concat(value.Where(c => !char.IsWhiteSpace(c)));
    }

    private static bool IsErrorFatalForAutoDetect(NativeMethods.WinHttp.ErrorCodes errorCode)
    {
        switch (errorCode)
        {
            case NativeMethods.WinHttp.ErrorCodes.BadAutoProxyScript:
            case NativeMethods.WinHttp.ErrorCodes.AutoProxyServiceError:
            case NativeMethods.WinHttp.ErrorCodes.Success:
            case NativeMethods.WinHttp.ErrorCodes.InvalidUrl:
                return false;
            default:
                return true;
        }
    }

    private enum AutoWebProxyState
    {
        Uninitialized,
        DiscoveryFailure,
        DownloadFailure,
        CompilationFailure,
        UnrecognizedScheme,
        Completed
    }
}