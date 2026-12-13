using System;
using System.Net;

namespace Titanium.Web.Proxy.Models;

/// <summary>
///     An upstream proxy this proxy uses if any.
/// </summary>
public class ExternalProxy : IExternalProxy
{
    private static readonly Lazy<NetworkCredential> defaultCredentials =
        new(() => CredentialCache.DefaultNetworkCredentials);

    private string? password;

    private string? userName;

    /// <summary>
    ///     Initializes a new instance of the <see cref="ExternalProxy" /> class.
    /// </summary>
    public ExternalProxy()
    {
    }

    /// <summary>
    ///     Initializes a new instance of the <see cref="ExternalProxy" /> class.
    /// </summary>
    /// <param name="hostName">Name of the host.</param>
    /// <param name="port">The port.</param>
    public ExternalProxy(string hostName, int port)
    {
        HostName = hostName;
        Port = port;
    }

    /// <summary>
    ///     Initializes a new instance of the <see cref="ExternalProxy" /> class.
    /// </summary>
    /// <param name="hostName">Name of the host.</param>
    /// <param name="port">The port.</param>
    /// <param name="userName">Name of the user.</param>
    /// <param name="password">The password.</param>
    public ExternalProxy(string hostName, int port, string userName, string password)
    {
        HostName = hostName;
        Port = port;
        UserName = userName;
        Password = password;
    }

    /// <summary>
    ///     Use default windows credentials?
    ///     <para>
    ///         This is an alternative credential source, not an overlay on
    ///         <see cref="UserName" />/<see cref="Password" />: setting it explicitly always wins, and
    ///         supplying an explicit user name or password turns it off again, so the result never
    ///         depends on the order the properties were assigned in.
    ///     </para>
    /// </summary>
    public bool UseDefaultCredentials { get; set; }

    /// <summary>
    ///     Bypass this proxy for connections to localhost?
    /// </summary>
    public bool BypassLocalhost { get; set; }

    public ExternalProxyType ProxyType { get; set; }

    public bool ProxyDnsRequests { get; set; }

    /// <summary>
    ///     Username. Falls back to the process identity only while
    ///     <see cref="UseDefaultCredentials" /> is on.
    /// </summary>
    public string? UserName
    {
        get => UseDefaultCredentials ? defaultCredentials.Value.UserName : userName;
        set
        {
            userName = value;

            // An explicit user name means the caller wants that identity, so it disables the
            // default-credentials shortcut instead of being masked by it.
            if (!string.IsNullOrEmpty(value)) UseDefaultCredentials = false;
        }
    }

    /// <summary>
    ///     Password. Falls back to the process identity's credential only while
    ///     <see cref="UseDefaultCredentials" /> is on.
    /// </summary>
    public string? Password
    {
        get => UseDefaultCredentials ? defaultCredentials.Value.Password : password;
        set
        {
            password = value;

            if (value != null) UseDefaultCredentials = false;
        }
    }

    /// <summary>
    ///     Host name.
    /// </summary>
    public string HostName { get; set; } = string.Empty;

    /// <summary>
    ///     Port.
    /// </summary>
    public int Port { get; set; }

    /// <summary>
    ///     Optional service principal name used for Negotiate/Kerberos when authenticating to this
    ///     upstream proxy. When unset, <c>HTTP/{HostName}</c> is used.
    /// </summary>
    public string? TargetSpn { get; set; }

    /// <summary>
    ///     Optional next hop for an ordered two-hop HTTP upstream chain.
    ///     See <see cref="IExternalProxy.NextHop" />.
    /// </summary>
    public IExternalProxy? NextHop { get; set; }

    /// <summary>
    ///     returns data in Hostname:port format.
    /// </summary>
    /// <returns></returns>
    public override string ToString()
    {
        return NextHop == null ? $"{HostName}:{Port}" : $"{HostName}:{Port}->{NextHop}";
    }
}

public enum ExternalProxyType
{
    /// <summary>A plaintext HTTP proxy server.</summary>
    Http,

    /// <summary>A SOCKS4[A] proxy server.</summary>
    Socks4,

    /// <summary>A SOCKS5 proxy server.</summary>
    Socks5,

    /// <summary>
    ///     An HTTP proxy reached over TLS. Titanium completes the TLS handshake with the proxy (validating
    ///     its certificate like any origin) before sending <c>Proxy-Authorization</c>, <c>CONNECT</c>, or a
    ///     plain HTTP request, so the proxy credentials and request never travel in the clear.
    /// </summary>
    Https
}