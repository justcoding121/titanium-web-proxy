using System;
using System.Collections.Generic;
using System.Net;
using System.Runtime.InteropServices;
using System.Threading;
using System.Net.Sockets;
using Titanium.Quic.UdpOffload;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.Network;

/// <summary>
///     One plain reverse-proxy listener that the inline reactor owns. It dials its own origin descriptors and
///     returns a client descriptor to the session path when a request is not a simple keep-alive exchange.
/// </summary>
internal sealed class H1InlineEndpoint
{
    private readonly TransparentBaseProxyEndPoint _endPoint;
    private readonly byte[] _originAddress = new byte[H1InlineNative.SockAddrInBytes];

    internal H1InlineEndpoint(ProxyServer owner, TransparentBaseProxyEndPoint endPoint, IPAddress originAddress,
        int originPort, H1FlatWireRelay.InlineRelayLane lane, bool allowH2OriginTlsAuthenticate = false)
    {
        _endPoint = endPoint;
        Owner = owner;
        AllowH2OriginTlsAuthenticate = allowH2OriginTlsAuthenticate;
        Lane = lane;
        RouteTable = InlineRouteTable.For(owner, endPoint);
        H1InlineNative.WriteAddress(_originAddress, originAddress, originPort);

        // The listener binds the address the endpoint asked for, so 0.0.0.0 and a specific NIC both work.
        _listenAddress = new byte[H1InlineNative.SockAddrInBytes];
        H1InlineNative.WriteAddress(_listenAddress, endPoint.IpAddress, endPoint.Port);
    }

    private readonly byte[] _listenAddress;

    internal byte[] ListenAddress => _listenAddress;

    /// <summary>The server that owns this listener, for the policy and configuration re-check per connection.</summary>
    internal ProxyServer Owner { get; }

    /// <summary>
    ///     The single-destination lane the session path would serve for this listener, computed once at listener
    ///     start because it cannot change while the listener lives. A per-request value would have kept the
    ///     connection on the session path instead.
    /// </summary>
    internal H1FlatWireRelay.InlineRelayLane Lane { get; }

    /// <summary>The static route snapshot this listener was admitted with, or null for a plain forward listener.</summary>
    internal InlineRouteTable? RouteTable { get; }

    /// <summary>
    ///     Adopts the port the first shard actually bound, so an ephemeral listener (port 0) is one port for
    ///     every shard rather than one per shard.
    /// </summary>
    internal void AdoptPort(int port)
    {
        if (port <= 0 || port == _endPoint.Port)
        {
            return;
        }

        _endPoint.Port = port;
        H1InlineNative.WriteAddress(_listenAddress, _endPoint.IpAddress, port);
    }

    internal TransparentBaseProxyEndPoint EndPoint => _endPoint;

    internal bool AllowH2OriginTlsAuthenticate { get; }

    internal int Port => _endPoint.Port;

    /// <summary>True when this listener terminates TLS and the reactor decrypts the client leg inline.</summary>
    internal bool IsTls => _endPoint.DecryptSsl;

    /// <summary>
    ///     True when this listener can run without user code: a cleartext transparent reverse listener with a
    ///     fixed literal-address forward target, no callback, and no policy the session path owns.
    /// </summary>
    /// <param name="lane">
    ///     The lane the inline relay must reproduce. Its Host override is always present for a cleartext forward
    ///     listener, because the session path rewrites Host to the forward target; the inline relay applies the same
    ///     substitution instead of skipping it.
    /// </param>
    internal static bool IsEligible(ProxyServer server, ProxyEndPoint endPoint, out string originHost,
        out int originPort, out H1FlatWireRelay.InlineRelayLane lane) =>
        IsEligible(server, endPoint, out originHost, out originPort, out lane, out _);

    internal static bool IsEligible(ProxyServer server, ProxyEndPoint endPoint, out string originHost,
        out int originPort, out H1FlatWireRelay.InlineRelayLane lane, out bool originTls,
        bool allowH2OriginTlsAuthenticate = false)
    {
        originHost = string.Empty;
        originPort = 0;
        lane = default;
        originTls = false;

        if (!IsSupportedHost())
        {
            return false;
        }

        if (endPoint is not TransparentBaseProxyEndPoint transparent
            || transparent.ForwardHost is not { Length: > 0 } host)
        {
            return false;
        }

        var reEncrypt = !transparent.ForwardCleartext;
        if (!IsTlsConfigurationEligible(server, transparent, reEncrypt))
        {
            return false;
        }

        if (!IsServerFeatureEligible(server, transparent, allowH2OriginTlsAuthenticate))
        {
            return false;
        }

        // The inline relay builds the request head itself, so it may only take a listener whose lane needs no rewrite
        // beyond a Host substitution. An absolute-form rewrite with injected upstream credentials, proxy header
        // stripping, or any per-request cluster dispatch hands the connection to the session path instead. Without
        // this, inline silently skipped the rewrite the session path performs.
        if (!H1FlatWireRelay.TryGetInlineRelayLane(server, transparent, out lane, allowOriginTls: reEncrypt))
        {
            return false;
        }

        // A re-encrypting listener is only admitted when the lane actually re-encrypts to the origin.
        if (reEncrypt && !lane.OriginHttps)
        {
            return false;
        }

        // A literal address only: the inline dial resolves it once, so a hostname would freeze DNS at start.
        if (!IPAddress.TryParse(host, out var parsed) || parsed.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        originHost = host;
        originPort = transparent.ForwardPort ?? (reEncrypt ? 443 : 80);
        originTls = reEncrypt;
        return true;
    }

    private static bool IsSupportedHost()
    {
        // Both hosts run an inline relay, each on its own readiness primitive: epoll shards on Linux, kqueue shards on
        // Darwin. Every other platform keeps the session path, so this is the one place the two are allowed through.
        return OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();
    }

    private static bool IsTlsConfigurationEligible(ProxyServer server, TransparentBaseProxyEndPoint transparent,
        bool reEncrypt)
    {
        // A TLS leg — client or origin — is admitted only when it runs on the managed stack: the reactor decrypts the
        // client leg and encrypts the origin leg with detached traffic keys. A cleartext client with a re-encrypting
        // origin (h1c-h1tls) only needs the managed origin stack, not a client-side TLS termination.
        return (!transparent.DecryptSsl && !reEncrypt) || server.UseManagedTlsStack;
    }

    private static bool IsServerFeatureEligible(ProxyServer server, TransparentBaseProxyEndPoint transparent,
        bool allowH2OriginTlsAuthenticate)
    {
        // A per-request authenticate callback needs a seam this path does not have, so it keeps the session path.
        // HTTP/2 is decided per connection by the ALPN gate on TLS handoff and by the cleartext upgrade/preface
        // checks, so a server with EnableHttp2 enabled still admits its HTTP/1-origin lanes here. A re-encrypting
        // HTTP/2 lane may carry a BeforeSslAuthenticate callback when the caller resolved HTTP/1.1 + translation.
        if (transparent.HasBeforeHttpAuthenticateHandlers
            || (!allowH2OriginTlsAuthenticate && transparent.HasBeforeSslAuthenticateHandlers))
        {
            return false;
        }

        // One eligibility implementation: the same predicate the asynchronous relay uses to decide whether this
        // connection can be relayed without the session path. Reusing it keeps the two paths from drifting apart.
        if (!H1FlatWireRelay.IsConnectionEligible(server, transparent, null, null))
        {
            return false;
        }

        // Any configured feature that runs user code or emits a log line has to see the session path, because the
        // inline relay has no seam to call it. Without this check a server with handlers silently skipped them.
        return !server.HasInlineBlockingFeature;
    }

    /// <summary>
    ///     Re-derives the lane for a newly accepted connection. Configuration can change after the listener starts —
    ///     routes added, forwarded-header rules set — and the asynchronous relay decides eligibility per connection,
    ///     so the inline path has to as well or it would keep relaying verbatim under a configuration that now
    ///     requires rewriting. Cheap on purpose: no syscalls, and it runs once per connection rather than per request.
    /// </summary>
    /// <returns>
    ///     <see langword="true" /> when the connection can be relayed with the lane this endpoint was built for;
    ///     <see langword="false" /> when the caller must hand the client to the session path instead.
    /// </returns>
    internal bool LaneStillApplies()
    {
        var blocked = AllowH2OriginTlsAuthenticate
            ? Owner.HasInlineBlockingFeature || Owner.InlineListenerBlockedForH2OriginTls(_endPoint)
            : Owner.HasInlineBlockingFeature || Owner.InlineListenerBlocked(_endPoint);
        if (blocked)
        {
            return false;
        }

        return H1FlatWireRelay.TryGetInlineRelayLane(Owner, _endPoint, out var lane, allowOriginTls: Lane.OriginHttps)
               && lane.SameBytesAs(Lane)
               && ReferenceEquals(InlineRouteTable.For(Owner, _endPoint), RouteTable);
    }

    /// <summary>Dials one origin descriptor for a fresh client pair. Returns -1 when the dial fails.</summary>
    internal int TryDialOrigin()
    {
        // Defence in depth: every re-encrypting lane must satisfy the generalized origin-TLS inline eligibility before a
        // socket is created, so no future eligibility change can send plaintext to a TLS origin.
        if (Lane.OriginHttps && !Owner.IsOriginTlsInlineEligible(_endPoint))
        {
            return -1;
        }

        var origin = H1InlineNative.Socket(H1InlineNative.AfInet, H1InlineNative.SockStream, 0);
        if (origin < 0)
        {
            return -1;
        }

        if (!ConnectWithTimeout(origin))
        {
            LinuxEpollNative.Close(origin);
            return -1;
        }

        return origin;
    }

    /// <summary>
    ///     The connect wait in milliseconds for the configured <see cref="ProxyServer.ConnectTimeOutSeconds" />,
    ///     or <c>-1</c> when the timeout is disabled. Shared with the Darwin endpoint so both hosts enforce the same
    ///     configured deadline instead of a hardcoded constant.
    /// </summary>
    internal static int ResolveConnectTimeoutMilliseconds(int connectTimeoutSeconds)
    {
        if (connectTimeoutSeconds <= 0)
        {
            return -1;
        }

        var milliseconds = (long)connectTimeoutSeconds * 1000L;
        return milliseconds >= int.MaxValue ? int.MaxValue : (int)milliseconds;
    }

    /// <summary>
    ///     Connects the descriptor without ever parking the shard thread in the kernel. A blocking <c>connect</c> to a
    ///     slow or unreachable origin can wait for the full SYN retry window, which wedges the epoll shard and makes
    ///     <c>Stop()</c> block in <c>JoinThread()</c>. The socket is switched to non-blocking, the connect is started,
    ///     and the wait for completion is bounded by the configured <see cref="ProxyServer.ConnectTimeOutSeconds" />.
    /// </summary>
    private bool ConnectWithTimeout(int origin)
    {
        var flags = H1InlineNative.Fcntl(origin, H1InlineNative.FGetFl, 0);
        if (flags < 0
            || H1InlineNative.Fcntl(origin, H1InlineNative.FSetFl, flags | H1InlineNative.ONonBlock) < 0)
        {
            return false;
        }

        if (H1InlineNative.Connect(origin, _originAddress, H1InlineNative.SockAddrInBytes) == 0)
        {
            return true;
        }

        var error = Marshal.GetLastPInvokeError();
        if (error != H1InlineNative.EinProgress && error != H1InlineNative.EAlready)
        {
            return false;
        }

        var poll = new H1InlineNative.PollFd { Fd = origin, Events = H1InlineNative.PollOut };
        if (H1InlineNative.Poll(ref poll, 1,
                ResolveConnectTimeoutMilliseconds(Owner.ConnectTimeOutSeconds)) <= 0)
        {
            return false;
        }

        var socketError = 0;
        uint length = sizeof(int);
        if (H1InlineNative.GetSockOpt(origin, H1InlineNative.SolSocket, H1InlineNative.SoError,
                ref socketError, ref length) != 0)
        {
            return false;
        }

        return socketError == 0;
    }
}
