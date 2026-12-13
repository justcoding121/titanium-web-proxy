namespace Titanium.Web.Proxy.Models;

public interface IExternalProxy
{
    /// <summary>
    ///     Use default windows credentials?
    /// </summary>
    bool UseDefaultCredentials { get; set; }

    /// <summary>
    ///     Bypass this proxy for connections to localhost?
    /// </summary>
    bool BypassLocalhost { get; set; }

    ExternalProxyType ProxyType { get; set; }

    bool ProxyDnsRequests { get; set; }

    /// <summary>
    ///     Username.
    /// </summary>
    string? UserName { get; set; }

    /// <summary>
    ///     Password.
    /// </summary>
    string? Password { get; set; }

    /// <summary>
    ///     Host name.
    /// </summary>
    string HostName { get; set; }

    /// <summary>
    ///     Port.
    /// </summary>
    int Port { get; set; }

    /// <summary>
    ///     Optional service principal name used for Negotiate/Kerberos when authenticating to this
    ///     upstream proxy. When unset, <c>HTTP/{HostName}</c> is used, which is what SSPI expects for
    ///     an HTTP hop. Set this only when the proxy's Kerberos identity differs from its host name.
    /// </summary>
    string? TargetSpn { get; set; }

    /// <summary>
    ///     Optional next hop for an ordered two-hop upstream chain (issue #909).
    ///     When set, the proxy TCP-connects to this proxy, asks it to reach
    ///     <c>NextHop.HostName:NextHop.Port</c>, then reaches the origin through that tunnel. Each hop may be
    ///     an HTTP/HTTPS proxy (CONNECT) or a SOCKS4/SOCKS5 proxy (RFC 1928 CONNECT), in either order.
    /// </summary>
    IExternalProxy? NextHop { get; set; }

    string ToString();
}