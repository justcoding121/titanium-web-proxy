#pragma warning disable CA1416 // QUIC APIs are platform-specific; runtime check guards usage
using System;
using System.Net;
using System.Net.Quic;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Titanium.Quic;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.Network.Quic;

/// <summary>
///     Internal surface shared by UDP-only QUIC endpoints
///     (<see cref="TransparentQuicProxyEndPoint" />, <see cref="ExplicitQuicProxyEndPoint" />)
///     and dual-listen endpoints (<see cref="TransparentProxyEndPoint" />,
///     <see cref="ExplicitProxyEndPoint" /> when <c>EnableHttp3</c> is on).
/// </summary>
internal interface IQuicInboundEndPoint
{
    IPAddress IpAddress { get; }

    int Port { get; }

    /// <summary>
    ///     Assigns the local listen port after the OS binds an ephemeral port.
    /// </summary>
    void AssignPort(int port);

    string GenericCertificateName { get; }

    string? ForwardHost { get; }

    int? ForwardPort { get; }

    int MaxInboundBidirectionalStreams { get; }

    int MaxInboundUnidirectionalStreams { get; }

    TimeSpan HandshakeTimeout { get; }

    TimeSpan IdleTimeout { get; }

    /// <summary>
    ///     Primary inbound listener. For a loopback endpoint this is <c>::1</c>.
    /// </summary>
    QuicListener? QuicListener { get; set; }

    /// <summary>
    ///     <c>127.0.0.1</c> listener paired with <see cref="QuicListener" /> when the endpoint
    ///     address is loopback. <see langword="null" /> for a single-address listen.
    /// </summary>
    QuicListener? LoopbackV4QuicListener { get; set; }

    /// <summary>Primary managed listener. Set only when <c>UseManagedQuicStack</c> is on.</summary>
    ManagedQuicListener? ManagedQuicListener { get; set; }

    /// <summary>Paired <c>127.0.0.1</c> managed listener. <see langword="null" /> for a single-address listen.</summary>
    ManagedQuicListener? LoopbackV4ManagedQuicListener { get; set; }

    ConditionalWeakTable<QuicConnection, BeforeQuicAuthenticateEventArgs> PendingQuicAuthArgs { get; }

    /// <summary>Auth args for a managed connection, released if that connection is collected first.</summary>
    ConditionalWeakTable<ManagedQuicConnection, BeforeQuicAuthenticateEventArgs> PendingManagedQuicAuthArgs { get; }

    /// <summary>
    ///     Optional NAT original-destination resolver. Dual-listen reverse endpoints return null and
    ///     rely on <see cref="ForwardHost" />.
    /// </summary>
    IOriginalDestinationResolver? OriginalDestinationResolver { get; }

    /// <summary>
    ///     The <see cref="ProxyEndPoint" /> instance passed into session event args.
    /// </summary>
    ProxyEndPoint ProxyEndPoint { get; }

    Task InvokeBeforeQuicAuthenticate(ProxyServer proxyServer, BeforeQuicAuthenticateEventArgs args,
        ILogger logger);
}
