#pragma warning disable CA1416 // QUIC APIs are platform-specific; runtime check guards usage
using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Quic;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Titanium.Quic;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Extensions;
using Titanium.Web.Proxy.Network.Quic;

namespace Titanium.Web.Proxy.Models;

/// <summary>
///     A proxy endpoint that the client is aware of.
///     So client application know that it is communicating with a proxy server.
///     <para>
///         When <see cref="EnableHttp3" /> is <see langword="true" /> and
///         <see cref="ProxyServer.EnableHttp3" /> is enabled, the endpoint also listens for HTTP/3 on the
///         same IP:port over UDP. The outer client-to-proxy handshake uses this endpoint's identity
///         certificate. Inner <c>CONNECT</c> still follows <see cref="ProxyEndPoint.DecryptSsl" />.
///     </para>
/// </summary>
[DebuggerDisplay("Explicit: {IpAddress}:{Port}")]
public class ExplicitProxyEndPoint : ProxyEndPoint, IQuicInboundEndPoint
{
    private int maxInboundUnidirectionalStreams = 3;
    private AltSvcOptions? altSvc;
    private ExplicitQuicProxyEndPoint? http3AltSvcEndPoint;
    private string? cachedAltSvcValue;

    /// <summary>
    ///     Constructor.
    /// </summary>
    /// <param name="ipAddress">Listening IP address.</param>
    /// <param name="port">Listening port.</param>
    /// <param name="decryptSsl">Should we decrypt ssl?</param>
    public ExplicitProxyEndPoint(IPAddress ipAddress, int port, bool decryptSsl = true) : base(ipAddress, port,
        decryptSsl)
    {
        GenericCertificateName = "localhost";
    }

    /// <summary>
    ///     Certificate host name used for the proxy's own HTTP/3 identity when
    ///     <see cref="ProxyEndPoint.GenericCertificate" /> is not set. Defaults to <c>localhost</c>.
    ///     Inner CONNECT targets still receive a per-origin certificate when decryption is on.
    /// </summary>
    public string GenericCertificateName { get; set; }

    /// <summary>
    ///     When <see langword="true" />, also accept inbound HTTP/3 (QUIC) on the same IP:port as the
    ///     TCP listener. Does not require <see cref="ProxyEndPoint.DecryptSsl" />: the outer handshake
    ///     uses the proxy identity certificate, and inner CONNECT follows decryption policy.
    ///     Default: <see langword="false" />.
    ///     <para>
    ///         <b>Experimental:</b> Suppress <c>TWP001</c> to opt in.
    ///     </para>
    /// </summary>
    [Experimental("TWP001")]
    public bool EnableHttp3 { get; set; }

    /// <summary>
    ///     Client-facing <c>Alt-Svc</c> for this explicit endpoint. Null (the default) injects nothing.
    ///     When <see cref="AltSvcOptions.Enabled" /> is <see langword="true" />, the advertisement needs
    ///     <see cref="EnableHttp3" /> or a backing UDP explicit endpoint
    ///     (<see cref="AltSvcOptions.Port" /> / <see cref="AltSvcOptions.Host" />, or
    ///     <see cref="Http3AltSvcEndPoint" />). <see cref="ProxyServer.Start" /> throws if neither is set.
    ///     Assign a new instance to apply changes; editing the fields of the current instance is ignored
    ///     because the header text is cached on assignment.
    /// </summary>
    [Experimental("TWP001")]
    public AltSvcOptions? AltSvc
    {
        get => altSvc;
        set
        {
            altSvc = value;
            cachedAltSvcValue = null;
        }
    }

    /// <summary>
    ///     Separate UDP explicit listener advertised by <see cref="AltSvc" /> when this TCP endpoint
    ///     does not itself set <see cref="EnableHttp3" />. Null (the default) does not advertise a
    ///     second port. The endpoint must be registered on the same <see cref="ProxyServer" /> or
    ///     already have a concrete port.
    /// </summary>
    [Experimental("TWP001")]
    public ExplicitQuicProxyEndPoint? Http3AltSvcEndPoint
    {
        get => http3AltSvcEndPoint;
        set
        {
            http3AltSvcEndPoint = value;
            cachedAltSvcValue = null;
        }
    }

    /// <summary>
    ///     Cached <c>Alt-Svc</c> header value. Built once per assignment so response injection does not
    ///     allocate. Cleared by <see cref="AltSvc" />.
    /// </summary>
    internal string ClientAltSvcValue
    {
        get
        {
            var cached = cachedAltSvcValue;
            if (cached is not null)
            {
                return cached;
            }

            var port = ResolveAdvertisedUdpPort();
            var maxAge = altSvc?.MaxAgeSeconds ?? 86400;
            var authority = FormatAltSvcAuthority(ResolveAdvertisedHost(), port);
            var value = string.Concat(
                "h3=\"",
                authority,
                "\"; ma=",
                maxAge.ToString(CultureInfo.InvariantCulture));
            if (port > 0)
            {
                cachedAltSvcValue = value;
            }

            return value;
        }
    }

    /// <summary>
    ///     True when <see cref="AltSvc" /> names a UDP port or a linked explicit QUIC endpoint that
    ///     already has a concrete port. A registered endpoint whose port is still 0 is checked by
    ///     <see cref="ProxyServer" /> at startup, after that listener binds.
    /// </summary>
    internal bool HasConfiguredAltSvcBacking =>
        altSvc?.Port is >= 1 and <= 65535
        || http3AltSvcEndPoint?.Port is >= 1 and <= 65535;

    /// <summary>
    ///     True when this endpoint should inject <c>Alt-Svc</c>. Off unless <see cref="AltSvc" />
    ///     is enabled and same-port HTTP/3 or a backing UDP port is configured.
    /// </summary>
    internal bool AdvertisesClientAltSvc =>
        altSvc is { Enabled: true } && (EnableHttp3 || HasConfiguredAltSvcBacking);

    private int ResolveAdvertisedUdpPort()
    {
        if (altSvc?.Port is >= 1 and <= 65535)
        {
            return altSvc.Port.Value;
        }

        if (http3AltSvcEndPoint?.Port is >= 1 and <= 65535)
        {
            return http3AltSvcEndPoint.Port;
        }

        return Port;
    }

    private string? ResolveAdvertisedHost()
    {
        if (!string.IsNullOrWhiteSpace(altSvc?.Host))
        {
            return altSvc.Host;
        }

        if (http3AltSvcEndPoint is { } linked && !linked.IpAddress.Equals(IpAddress))
        {
            return linked.IpAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
                ? "[" + linked.IpAddress + "]"
                : linked.IpAddress.ToString();
        }

        return null;
    }

    private static string FormatAltSvcAuthority(string? host, int port)
    {
        var portText = port.ToString(CultureInfo.InvariantCulture);
        if (string.IsNullOrWhiteSpace(host))
        {
            return ":" + portText;
        }

        host = host.Trim();
        if (host.Contains(':') && !host.StartsWith('['))
        {
            host = "[" + host + "]";
        }

        return host + ":" + portText;
    }

    /// <summary>
    ///     Maximum concurrent inbound client-initiated bidirectional streams per QUIC connection when
    ///     <see cref="EnableHttp3" /> is on. Default: 100.
    /// </summary>
    [Experimental("TWP001")]
    public int MaxInboundBidirectionalStreams { get; set; } = 100;

    /// <summary>
    ///     Maximum concurrent inbound client-initiated unidirectional streams per QUIC connection when
    ///     <see cref="EnableHttp3" /> is on. Values below 3 are clamped to 3. Default: 3.
    /// </summary>
    [Experimental("TWP001")]
    public int MaxInboundUnidirectionalStreams
    {
        get => maxInboundUnidirectionalStreams;
        set => maxInboundUnidirectionalStreams = Math.Max(3, value);
    }

    /// <summary>
    ///     Maximum time allowed for the QUIC handshake when <see cref="EnableHttp3" /> is on.
    ///     Default: 30 seconds.
    /// </summary>
    [Experimental("TWP001")]
    public TimeSpan HandshakeTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    ///     QUIC connection idle timeout when <see cref="EnableHttp3" /> is on. Default: 60 seconds.
    /// </summary>
    [Experimental("TWP001")]
    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    ///     Fired before the QUIC TLS handshake completes for each inbound HTTP/3 connection when
    ///     <see cref="EnableHttp3" /> is on.
    /// </summary>
    [Experimental("TWP001")]
    public event AsyncEventHandler<BeforeQuicAuthenticateEventArgs>? BeforeQuicAuthenticate; // NOSONAR S3264 -- Public extension event invoked by the QUIC pipeline.

    internal QuicListener? QuicListener { get; set; }

    internal QuicListener? LoopbackV4QuicListener { get; set; }

    internal ManagedQuicListener? ManagedQuicListener { get; set; }

    internal ManagedQuicListener? LoopbackV4ManagedQuicListener { get; set; }

    internal ConditionalWeakTable<QuicConnection, BeforeQuicAuthenticateEventArgs> PendingQuicAuthArgs { get; } =
        new();

    internal ConditionalWeakTable<ManagedQuicConnection, BeforeQuicAuthenticateEventArgs> PendingManagedQuicAuthArgs { get; } =
        new();

    QuicListener? IQuicInboundEndPoint.QuicListener
    {
        get => QuicListener;
        set => QuicListener = value;
    }

    QuicListener? IQuicInboundEndPoint.LoopbackV4QuicListener
    {
        get => LoopbackV4QuicListener;
        set => LoopbackV4QuicListener = value;
    }

    ManagedQuicListener? IQuicInboundEndPoint.ManagedQuicListener
    {
        get => ManagedQuicListener;
        set => ManagedQuicListener = value;
    }

    ManagedQuicListener? IQuicInboundEndPoint.LoopbackV4ManagedQuicListener
    {
        get => LoopbackV4ManagedQuicListener;
        set => LoopbackV4ManagedQuicListener = value;
    }

    ConditionalWeakTable<QuicConnection, BeforeQuicAuthenticateEventArgs> IQuicInboundEndPoint.PendingQuicAuthArgs =>
        PendingQuicAuthArgs;

    ConditionalWeakTable<ManagedQuicConnection, BeforeQuicAuthenticateEventArgs> IQuicInboundEndPoint.PendingManagedQuicAuthArgs =>
        PendingManagedQuicAuthArgs;

    IOriginalDestinationResolver? IQuicInboundEndPoint.OriginalDestinationResolver => null;

    string? IQuicInboundEndPoint.ForwardHost => null;

    int? IQuicInboundEndPoint.ForwardPort => null;

    ProxyEndPoint IQuicInboundEndPoint.ProxyEndPoint => this;

    void IQuicInboundEndPoint.AssignPort(int port) => Port = port;

    internal Task InvokeBeforeQuicAuthenticate(ProxyServer proxyServer,
        BeforeQuicAuthenticateEventArgs args, ILogger logger)
    {
        return BeforeQuicAuthenticate != null
            ? BeforeQuicAuthenticate.InvokeAsync(proxyServer, args, logger)
            : Task.CompletedTask;
    }

    Task IQuicInboundEndPoint.InvokeBeforeQuicAuthenticate(ProxyServer proxyServer,
        BeforeQuicAuthenticateEventArgs args, ILogger logger) =>
        InvokeBeforeQuicAuthenticate(proxyServer, args, logger);

    internal bool IsSystemHttpProxy { get; set; }

    internal bool IsSystemHttpsProxy { get; set; }

    /// <summary>
    ///     Intercept tunnel connect request.
    ///     Valid only for explicit endpoints.
    ///     Set the <see cref="TunnelConnectSessionEventArgs.DecryptSsl" /> property to false if this HTTP connect request
    ///     shouldn't be decrypted and instead be relayed.
    /// </summary>
    public event AsyncEventHandler<TunnelConnectSessionEventArgs>? BeforeTunnelConnectRequest; // NOSONAR S3264 -- Public extension event invoked by the proxy pipeline.

    /// <summary>
    ///     Intercept tunnel connect response.
    ///     Valid only for explicit endpoints.
    /// </summary>
    public event AsyncEventHandler<TunnelConnectSessionEventArgs>? BeforeTunnelConnectResponse; // NOSONAR S3264 -- Public extension event invoked by the proxy pipeline.

    /// <summary>
    ///     Fired when <see cref="TunnelConnectSessionEventArgs.EstablishServerConnectionBeforeResponse" />
    ///     is enabled and upstream connectivity verification fails (DNS, TCP refusal, or upstream-proxy
    ///     CONNECT rejection). Replace <see cref="TunnelConnectFailureEventArgs.Response" /> to customize
    ///     the HTTP error sent to the client before any TLS.
    /// </summary>
    public event AsyncEventHandler<TunnelConnectFailureEventArgs>? BeforeTunnelConnectFailure; // NOSONAR S3264 -- Public extension event invoked by the proxy pipeline.

    internal Task InvokeBeforeTunnelConnectRequest(ProxyServer proxyServer,
        TunnelConnectSessionEventArgs connectArgs, ILogger logger)
    {
        return BeforeTunnelConnectRequest != null
            ? BeforeTunnelConnectRequest.InvokeAsync(proxyServer, connectArgs, logger)
            : Task.CompletedTask;
    }

    internal Task InvokeBeforeTunnelConnectResponse(ProxyServer proxyServer,
        TunnelConnectSessionEventArgs connectArgs, ILogger logger, bool isClientHello = false)
    {
        if (BeforeTunnelConnectResponse == null)
            return Task.CompletedTask;

        connectArgs.IsHttpsConnect = isClientHello;
        return BeforeTunnelConnectResponse.InvokeAsync(proxyServer, connectArgs, logger);
    }

    internal Task InvokeBeforeTunnelConnectFailure(ProxyServer proxyServer,
        TunnelConnectFailureEventArgs failureArgs, ILogger logger)
    {
        return BeforeTunnelConnectFailure != null
            ? BeforeTunnelConnectFailure.InvokeAsync(proxyServer, failureArgs, logger)
            : Task.CompletedTask;
    }
}
#pragma warning restore CA1416