#pragma warning disable CA1416
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Net.Compatibility;
using Titanium.Quic;
using Titanium.Web.Proxy.Diagnostics;
using Titanium.Web.Proxy.Exceptions;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.Network.Quic;

/// <summary>
///     Creates outbound <see cref="QuicServerConnection" /> objects to origin HTTP/3 servers.
///     Analogous to <see cref="Tcp.TcpConnectionFactory" /> but for QUIC.
/// </summary>
internal sealed class QuicConnectionFactory : IQuicConnectionFactory
{
    private readonly ProxyServer _proxyServer;

    internal QuicConnectionFactory(ProxyServer proxyServer)
    {
        _proxyServer = proxyServer;
    }

    /// <summary>
    ///     Establishes a new QUIC connection to <paramref name="connectHost" />:<paramref name="port" />
    ///     and wraps it in a <see cref="QuicServerConnection" />.
    /// </summary>
    /// <param name="connectHost">
    ///     The DNS/hostname used for the UDP QUIC connection. When an HTTPS/SVCB record advertises a
    ///     <c>TargetName</c>, this will differ from <paramref name="sniHost" />.
    /// </param>
    /// <param name="sniHost">
    ///     The hostname presented in the TLS SNI extension and used for certificate validation.
    ///     This is always the origin authority host (the URI host from the HTTP request).
    /// </param>
    /// <exception cref="QuicProxyNotSupportedException">
    ///     Thrown when <paramref name="upStreamProxy" /> is non-null. <c>System.Net.Quic</c> does not
    ///     expose a mechanism for CONNECT tunnelling or SOCKS5 UDP ASSOCIATE; the caller must catch this
    ///     and fall back to a TCP-based bridge so proxy rules are honoured.
    /// </exception>
    public async Task<QuicServerConnection> CreateAsync(
        string connectHost,
        string sniHost,
        int port,
        IPEndPoint? upStreamEndPoint,
        IExternalProxy? upStreamProxy,
        string cacheKey,
        RemoteCertificateValidationCallback? remoteCertificateValidationCallback,
        CancellationToken cancellationToken,
        bool failFastHandshake = true,
        UpstreamTlsMaterial? tlsMaterial = null)
    {
        if (upStreamProxy != null)
            throw new QuicProxyNotSupportedException(upStreamProxy.ToString() ?? "unknown");

        // Same fail-closed rule as the TCP path: unusable cluster TLS files never fall back to defaults.
        tlsMaterial?.ThrowIfFaulted();

        // Auto-policy H3 (SVCB/Alt-Svc) and pool warmups must fail fast when UDP is filtered: the
        // .NET default HandshakeTimeout is 10s, which makes every first request to an H3-advertising
        // origin hang before TCP fallback. Cap at 3s so page loads stay responsive.
        // Forced H3 has no TCP fallback — use the full ConnectTimeOutSeconds budget (same as TCP).
        var handshakeSeconds = failFastHandshake
            ? Math.Clamp(_proxyServer.ConnectTimeOutSeconds, 1, 3)
            : Math.Max(1, _proxyServer.ConnectTimeOutSeconds);

        var clientOptions = new QuicClientConnectionOptions
        {
            // Connect to the SVCB TargetName (or the origin host when no TargetName).
            RemoteEndPoint = new DnsEndPoint(connectHost, port),
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                ApplicationProtocols = new List<SslApplicationProtocol> { SslApplicationProtocol.Http3 },
                // SNI and certificate validation use the origin authority, not the connect host.
                TargetHost = tlsMaterial?.ServerName ?? sniHost,
                RemoteCertificateValidationCallback = remoteCertificateValidationCallback
                    ?? DefaultValidationCallback
            },
            DefaultStreamErrorCode = (long)Titanium.Http3.Http3ErrorCode.RequestCancelled,
            DefaultCloseErrorCode = (long)Titanium.Http3.Http3ErrorCode.NoError,
            HandshakeTimeout = TimeSpan.FromSeconds(handshakeSeconds),
            // Keep idle pooled connections from being silently closed by MsQuic before our pool
            // TTL notices (see QuicConnectionPool.IdleConnectionTimeout / stale-retry path).
            KeepAliveInterval = TimeSpan.FromSeconds(Math.Clamp(_proxyServer.ConnectionTimeOutSeconds / 4, 5, 15)),
            // Do not bind LocalEndPoint from UpStreamEndPoint here: QuicConnection resolves via
            // Happy Eyeballs, and an IPv4-only local bind fails against IPv6-first hosts (Google).
            // TCP uses UpStreamEndPointSelector after DNS; QUIC lacks an equivalent hook today.
            // Loopback is the exception: an unbound UDP connect is reported as :: / 0.0.0.0 and
            // prompts Windows Defender Firewall. Pin both ends to the same loopback family.
            MaxInboundBidirectionalStreams = 0,
            MaxInboundUnidirectionalStreams = 3  // control, QPACK encoder, QPACK decoder
        };

        if (TryLoopbackBind(connectHost, port, out var loopbackRemote, out var loopbackLocal))
        {
            clientOptions.RemoteEndPoint = loopbackRemote;
            clientOptions.LocalEndPoint = loopbackLocal;
        }

        if (tlsMaterial?.ClientCertificate is { } clientCertificate)
        {
            clientOptions.ClientAuthenticationOptions.ClientCertificates =
                new X509CertificateCollection { clientCertificate };
        }

        var connectStartedAt = DateTime.UtcNow;
        if (_proxyServer.UseManagedQuicStack)
        {
            return await CreateManagedAsync(
                new ManagedConnect
                {
                    ClientOptions = clientOptions,
                    SniHost = sniHost,
                    Port = port,
                    UpStreamProxy = upStreamProxy,
                    UpStreamEndPoint = upStreamEndPoint,
                    CacheKey = cacheKey,
                    ConnectStartedAt = connectStartedAt,
                },
                cancellationToken);
        }

        var connection = await QuicConnection.ConnectAsync(clientOptions, cancellationToken);

        // Store the SNI host as the canonical HostName so Alt-Svc / capability cache keying is
        // consistent with the origin identity rather than the transport connect address.
        var serverConnection = new QuicServerConnection(
            _proxyServer, connection, sniHost, port,
            upStreamProxy, upStreamEndPoint, cacheKey);

        // RFC 9114: open client control stream + SETTINGS and drain peer uni streams before any
        // request. Without this, Cloudflare (and others) can stall response HEADERS for hundreds of
        // ms under connection-level flow control when SETTINGS/QPACK bytes are never read.
        await serverConnection.StartHttp3ClientSessionAsync(cancellationToken);

        if (_proxyServer.EnableRequestTimingCapture)
        {
            var timing = new UpstreamConnectionTiming(connectStartedAt);
            timing.MarkTlsHandshakeCompleted();
            timing.MarkEstablished();
            serverConnection.Timing = timing;
        }

        return serverConnection;
    }

    private readonly struct ManagedConnect
    {
        internal QuicClientConnectionOptions ClientOptions { get; init; }

        internal string SniHost { get; init; }

        internal int Port { get; init; }

        internal IExternalProxy? UpStreamProxy { get; init; }

        internal IPEndPoint? UpStreamEndPoint { get; init; }

        internal string CacheKey { get; init; }

        internal DateTime ConnectStartedAt { get; init; }
    }

    private async Task<QuicServerConnection> CreateManagedAsync(ManagedConnect connect, CancellationToken cancellationToken)
    {
        QuicClientConnectionOptions clientOptions = connect.ClientOptions;
        string sniHost = connect.SniHost;
        int port = connect.Port;
        IExternalProxy? upStreamProxy = connect.UpStreamProxy;
        IPEndPoint? upStreamEndPoint = connect.UpStreamEndPoint;
        string cacheKey = connect.CacheKey;
        DateTime connectStartedAt = connect.ConnectStartedAt;
        IPEndPoint resolved = await ResolveRemoteAsync(clientOptions.RemoteEndPoint, cancellationToken).ConfigureAwait(false);
        var translated = new QuicClientConnectionOptions
        {
            RemoteEndPoint = resolved,
            LocalEndPoint = clientOptions.LocalEndPoint ?? WildcardLocal(resolved),
            ClientAuthenticationOptions = clientOptions.ClientAuthenticationOptions,
            DefaultStreamErrorCode = clientOptions.DefaultStreamErrorCode,
            HandshakeTimeout = clientOptions.HandshakeTimeout,
            KeepAliveInterval = clientOptions.KeepAliveInterval,
            IdleTimeout = clientOptions.IdleTimeout,
            MaxInboundBidirectionalStreams = clientOptions.MaxInboundBidirectionalStreams,
            MaxInboundUnidirectionalStreams = clientOptions.MaxInboundUnidirectionalStreams,
        };
        ManagedQuicClientConnectionOptions managedOptions = ManagedOptions(translated);
        if (_proxyServer.AllowManagedStackUnderFips)
        {
            managedOptions.AllowManagedStackUnderFips = true;
        }

        ManagedQuicConnection managed = await ManagedQuicConnection.ConnectAsync(
            managedOptions, cancellationToken).ConfigureAwait(false);
        var serverConnection = new QuicServerConnection(
            _proxyServer, managed, sniHost, port, upStreamProxy, upStreamEndPoint, cacheKey);
        await serverConnection.StartHttp3ClientSessionAsync(cancellationToken).ConfigureAwait(false);
        if (_proxyServer.EnableRequestTimingCapture)
        {
            var timing = new UpstreamConnectionTiming(connectStartedAt);
            timing.MarkTlsHandshakeCompleted();
            timing.MarkEstablished();
            serverConnection.Timing = timing;
        }

        return serverConnection;
    }

    /// <summary>
    ///     The managed client options for one dial. The adapter copies the platform settings, and the proxy's
    ///     configured ClientHello profile and Linux transport switch are applied on top, because
    ///     <see cref="QuicClientConnectionOptions" /> has no place for either.
    /// </summary>
    /// <param name="platformOptions">The platform options the dial was built with.</param>
    /// <returns>The managed options for <see cref="ManagedQuicConnection.ConnectAsync" />.</returns>
    internal ManagedQuicClientConnectionOptions ManagedOptions(QuicClientConnectionOptions platformOptions)
    {
        ArgumentNullException.ThrowIfNull(platformOptions);
        ManagedQuicClientConnectionOptions managed = QuicClientOptionsAdapter.ToManaged(platformOptions);
        managed.FingerprintProfile = _proxyServer.ManagedFingerprintProfile();
        managed.UseIoUring = _proxyServer.ResolveQuicUseIoUring();
        return managed;
    }

    /// <summary>
    ///     The managed client takes an IP endpoint. An address literal is parsed. Any other host uses
    ///     the first address from DNS. The platform dial keeps its own name resolution.
    /// </summary>
    internal static async Task<IPEndPoint> ResolveRemoteAsync(EndPoint remote, CancellationToken cancellationToken)
    {
        if (remote is IPEndPoint ip)
        {
            return ip;
        }

        if (remote is DnsEndPoint dns)
        {
            if (IPAddress.TryParse(dns.Host, out IPAddress? literal))
            {
                return new IPEndPoint(literal, dns.Port);
            }

            IPAddress[] addresses = await Dns.GetHostAddressesAsync(dns.Host, cancellationToken).ConfigureAwait(false);
            if (addresses is null || addresses.Length == 0)
            {
                throw new IOException($"Could not resolve the hostname {dns.Host}");
            }

            return new IPEndPoint(addresses[0], dns.Port);
        }

        throw new ArgumentException("The managed client takes an IP endpoint. Resolve the name first.", nameof(remote));
    }

    private static IPEndPoint WildcardLocal(IPEndPoint remote) =>
        new(remote.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);

    /// <summary>
    ///     Loopback QUIC must bind the client socket to <c>127.0.0.1</c> or <c>::1</c> before connect.
    ///     An unbound UDP socket is an inbound listen on <c>0.0.0.0</c> or <c>::</c>, which prompts the firewall.
    ///     <c>localhost</c> uses <c>::1</c>, matching the origin helper that listens on both families.
    ///     Any other host stays a <see cref="DnsEndPoint"/> so address selection is unchanged.
    /// </summary>
    internal static bool TryLoopbackBind(string connectHost, int port, out IPEndPoint remote, out IPEndPoint local)
    {
        IPAddress? address = null;
        if (IPAddress.TryParse(connectHost, out var parsed) && IPAddress.IsLoopback(parsed))
        {
            address = parsed;
        }
        else if (string.Equals(connectHost, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            address = IPAddress.IPv6Loopback;
        }

        if (address is null)
        {
            remote = new IPEndPoint(IPAddress.None, 0);
            local = remote;
            return false;
        }

        var localAddress = address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
            ? IPAddress.IPv6Loopback
            : IPAddress.Loopback;
        remote = new IPEndPoint(address, port);
        local = new IPEndPoint(localAddress, 0);
        return true;
    }

    private bool DefaultValidationCallback(object sender, X509Certificate? certificate,
        X509Chain? chain, SslPolicyErrors sslPolicyErrors)
        => _proxyServer.ValidateServerCertificate(sender, null, certificate, chain, sslPolicyErrors);

    /// <summary>
    ///     Builds the pool cache key for a QUIC origin connection.
    ///     The key encodes the connect target (<paramref name="connectHost" />:<paramref name="port" />),
    ///     the TLS identity (<paramref name="sniHost" />), and the proxy/endpoint coordinates so that
    ///     connections to different SVCB TargetNames for the same origin are kept separate and
    ///     connections to the same target for different origins are never coalesced.
    /// </summary>
    internal static string GetCacheKey(
        string connectHost, int port, string sniHost,
        IExternalProxy? upStreamProxy, IPEndPoint? upStreamEndPoint, string? tlsFingerprint = null)
    {
        var key = $"h3:{connectHost}:{port}:{sniHost}:{upStreamProxy?.ToString() ?? string.Empty}:{upStreamEndPoint?.ToString() ?? string.Empty}";

        // A cluster with its own client certificate or trust anchors must never share a connection with
        // another identity.
        return tlsFingerprint is null ? key : key + ":tls:" + tlsFingerprint;
    }
}
#pragma warning restore CA1416
