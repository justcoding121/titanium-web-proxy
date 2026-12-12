#pragma warning disable CA1416 // QUIC APIs are platform-specific; runtime check guards usage
#pragma warning disable TWP001 // UDP-only explicit HTTP/3 is this type's reason to exist.
using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Quic;

namespace Titanium.Web.Proxy.Models;

/// <summary>
///     An explicit proxy endpoint that listens only on UDP/QUIC and speaks HTTP/3 to a client that
///     knows it is talking to a proxy. There is no TCP listener on this port.
///     <para>
///         The outer handshake presents <see cref="ProxyEndPoint.GenericCertificate" /> or a certificate
///         for <see cref="ExplicitProxyEndPoint.GenericCertificateName" />. Classic <c>CONNECT</c> and
///         <c>:protocol = connect-tcp</c> then follow <see cref="ProxyEndPoint.DecryptSsl" /> and
///         <see cref="ExplicitProxyEndPoint.BeforeTunnelConnectRequest" />.
///     </para>
///     <para>
///         <b>Platform requirement:</b> <see cref="QuicListener.IsSupported" /> must be
///         <see langword="true" />. If it is <see langword="false" />, <see cref="ProxyServer.Start" />
///         throws <see cref="PlatformNotSupportedException" /> when <see cref="ProxyServer.EnableHttp3" />
///         is on.
///     </para>
///     <para>
///         <b>Experimental:</b> Suppress <c>TWP001</c> to opt in.
///     </para>
/// </summary>
[DebuggerDisplay("ExplicitQuic: {IpAddress}:{Port}")]
[Experimental("TWP001")]
public class ExplicitQuicProxyEndPoint : ExplicitProxyEndPoint
{
    /// <summary>
    ///     Initializes a new <see cref="ExplicitQuicProxyEndPoint" /> listening on all addresses at
    ///     the specified port.
    /// </summary>
    /// <param name="port">UDP port to listen on.</param>
    public ExplicitQuicProxyEndPoint(int port)
        : this(IPAddress.Any, port, true)
    {
    }

    /// <summary>
    ///     Initializes a new <see cref="ExplicitQuicProxyEndPoint" /> listening on all addresses at
    ///     the specified port.
    /// </summary>
    /// <param name="port">UDP port to listen on.</param>
    /// <param name="decryptSsl">
    ///     When <see langword="true" />, inner CONNECT tunnels are decrypted. The outer HTTP/3
    ///     handshake always uses the proxy identity certificate.
    /// </param>
    public ExplicitQuicProxyEndPoint(int port, bool decryptSsl)
        : this(IPAddress.Any, port, decryptSsl)
    {
    }

    /// <summary>
    ///     Initializes a new <see cref="ExplicitQuicProxyEndPoint" />.
    /// </summary>
    /// <param name="ipAddress">Local UDP address to listen on.</param>
    /// <param name="port">UDP port to listen on.</param>
    public ExplicitQuicProxyEndPoint(IPAddress ipAddress, int port)
        : this(ipAddress, port, true)
    {
    }

    /// <summary>
    ///     Initializes a new <see cref="ExplicitQuicProxyEndPoint" />.
    /// </summary>
    /// <param name="ipAddress">Local UDP address to listen on.</param>
    /// <param name="port">UDP port to listen on.</param>
    /// <param name="decryptSsl">
    ///     When <see langword="true" />, inner CONNECT tunnels are decrypted. The outer HTTP/3
    ///     handshake always uses the proxy identity certificate.
    /// </param>
    public ExplicitQuicProxyEndPoint(IPAddress ipAddress, int port, bool decryptSsl)
        : base(ipAddress, port, decryptSsl)
    {
        EnableHttp3 = true;
    }
}
#pragma warning restore TWP001
#pragma warning restore CA1416
