#pragma warning disable CA1416
using System;
using System.Net;
using System.Net.Security;
using System.Security.Authentication;

namespace Titanium.Web.Proxy.Network.Tcp;

/// <summary>
///     Represents the client side of an HTTP/3 QUIC connection for use within the proxy's
///     <see cref="Titanium.Web.Proxy.EventArguments.SessionEventArgsBase" /> hierarchy.
///     Adapts the QUIC connection's endpoint information into the
///     <see cref="TcpClientConnection" /> contract so that the same
///     <see cref="Titanium.Web.Proxy.EventArguments.SessionEventArgs" /> and proxy-event pipeline
///     can be used for both TCP and QUIC sessions.
/// </summary>
internal sealed class QuicClientConnection : TcpClientConnection
{
    internal QuicClientConnection(
        ProxyServer proxyServer,
        IPEndPoint localEndPoint,
        IPEndPoint remoteEndPoint)
        // QUIC clients are counted via Http3ClientConnectionCount, not the TCP client counter.
        : base(proxyServer, localEndPoint, remoteEndPoint, trackClientConnectionCount: false)
    {
        // Seed with TLS 1.3 and H3 since QUIC mandates both.
        SslProtocol = SslProtocols.Tls13;
        NegotiatedApplicationProtocol = SslApplicationProtocol.Http3;
    }

    /// <summary>Last H3→H1 origin pool slot rented on this connection. The bucket is reused without rebuilding a cache key.</summary>
    internal H3FlatOriginCache? FlatOriginCache { get; set; }
}

/// <summary>One kept-alive HTTP/1.1 origin bucket for an HTTP/3 connection.</summary>
internal sealed class H3FlatOriginCache
{
    internal string Host = "";

    internal int Port;

    internal bool IsHttps;

    internal string? ConnectHost;

    internal int ConnectPort;

    internal string? PoolKey;

    internal TcpConnectionFactory.ConnectionBucket? Bucket;

    internal bool Matches(string host, int port, bool isHttps, string? connectHost, int? connectPort) =>
        Port == port
        && IsHttps == isHttps
        && ConnectPort == (connectPort ?? 0)
        && string.Equals(Host, host, StringComparison.Ordinal)
        && string.Equals(ConnectHost, connectHost, StringComparison.Ordinal);
}
#pragma warning restore CA1416
