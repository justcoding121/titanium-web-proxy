using System;
using System.Net;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.Network;

/// <summary>
///     The Darwin half of one inline reverse listener: the listen address the shards bind and the origin address they
///     dial. The lane, the owner, and the adopted port come from the platform-neutral
///     <see cref="H1InlineEndpoint.IsEligible" /> decision, so macOS cannot drift from Linux about what a listener is
///     allowed to relay.
/// </summary>
internal sealed class MacH1InlineEndpoint
{
    private readonly TransparentBaseProxyEndPoint _endPoint;
    private readonly byte[] _originAddress = new byte[MacKqueueInterop.SockAddrInBytes];

    internal MacH1InlineEndpoint(ProxyServer owner, TransparentBaseProxyEndPoint endPoint, IPAddress originAddress,
        int originPort, H1FlatWireRelay.InlineRelayLane lane)
    {
        _endPoint = endPoint;
        Owner = owner;
        Lane = lane;
        RouteTable = InlineRouteTable.For(owner, endPoint);
        MacKqueueInterop.WriteAddress(_originAddress, originAddress, originPort);

        _listenAddress = new byte[MacKqueueInterop.SockAddrInBytes];
        MacKqueueInterop.WriteAddress(_listenAddress, endPoint.IpAddress, endPoint.Port);
    }

    private readonly byte[] _listenAddress;

    internal byte[] ListenAddress => _listenAddress;

    internal ProxyServer Owner { get; }

    /// <summary>
    ///     The single-destination lane the session path would serve for this listener, computed once at listener start
    ///     because it cannot change while the listener lives.
    /// </summary>
    internal H1FlatWireRelay.InlineRelayLane Lane { get; }

    /// <summary>The static route snapshot this listener was admitted with, or null for a plain forward listener.</summary>
    internal InlineRouteTable? RouteTable { get; }

    internal TransparentBaseProxyEndPoint EndPoint => _endPoint;

    /// <summary>
    ///     Adopts the port the first shard actually bound, so an ephemeral listener (port 0) is one port for every
    ///     shard rather than one per shard.
    /// </summary>
    internal void AdoptPort(int port)
    {
        if (port <= 0 || port == _endPoint.Port)
        {
            return;
        }

        _endPoint.Port = port;
        MacKqueueInterop.WriteAddress(_listenAddress, _endPoint.IpAddress, port);
    }

    /// <summary>
    ///     Re-derives the lane for a newly accepted connection. Configuration can change after the listener starts, so
    ///     the inline path has to check as the asynchronous relay does; a listener that now needs a rewrite hands the
    ///     connection over instead of relaying verbatim under a configuration that wants something else.
    /// </summary>
    internal bool LaneStillApplies()
    {
        if (Owner.HasInlineBlockingFeature || Owner.InlineListenerBlocked(_endPoint))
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

        var origin = MacKqueueInterop.Socket(MacKqueueInterop.AfInet, MacKqueueInterop.SockStream, 0);
        if (origin < 0)
        {
            return -1;
        }

        // Darwin has no SO_NOSIGPIPE default: a peer that vanishes mid-send raises SIGPIPE unless the socket opts
        // out. It is set before the dial so no later write can race the option.
        MacKqueueInterop.SetSocketOption(origin, MacKqueueInterop.SolSocket, MacKqueueInterop.SoNoSigPipe, 1);
        if (!ConnectWithTimeout(origin))
        {
            MacKqueueInterop.Close(origin);
            return -1;
        }

        MacKqueueInterop.PrepareDescriptor(origin);
        return origin;
    }

    /// <summary>
    ///     Non-blocking dial bounded by the configured <see cref="ProxyServer.ConnectTimeOutSeconds" />, mirroring the
    ///     Linux endpoint so a slow origin cannot park the kqueue shard for the full SYN retry window.
    /// </summary>
    private bool ConnectWithTimeout(int origin)
    {
        if (!MacKqueueInterop.SetNonBlocking(origin))
        {
            return false;
        }

        if (MacKqueueInterop.Connect(origin, ref _originAddress[0], MacKqueueInterop.SockAddrInBytes) == 0)
        {
            return true;
        }

        var error = System.Runtime.InteropServices.Marshal.GetLastPInvokeError();
        if (error != MacKqueueInterop.EInProgress && error != MacKqueueInterop.EAlready)
        {
            return false;
        }

        var poll = new MacKqueueInterop.PollFd { Fd = origin, Events = MacKqueueInterop.PollOut };
        var timeout = H1InlineEndpoint.ResolveConnectTimeoutMilliseconds(Owner.ConnectTimeOutSeconds);
        if (MacKqueueInterop.Poll(ref poll, 1, timeout) <= 0)
        {
            return false;
        }

        var socketError = 0;
        uint length = sizeof(int);
        if (MacKqueueInterop.GetSockOpt(origin, MacKqueueInterop.SolSocket, MacKqueueInterop.SoError,
                ref socketError, ref length) != 0)
        {
            return false;
        }

        return socketError == 0;
    }
}
