using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Web.Proxy.Abstractions.Routing;
using Titanium.Web.Proxy.Diagnostics;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Exceptions;
using Titanium.Web.Proxy.Extensions;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Logging;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Options;
using Titanium.Web.Proxy.Network.Tcp;
using Titanium.Web.Proxy.Routing;
using Titanium.Web.Proxy.Transforms;

namespace Titanium.Web.Proxy.Network;

internal static partial class H1FlatWireRelay
{
    private enum FillStop : byte
    {
        Data = 0,
        Eof = 1,
        Fault = 2,
        Full = 3,
    }

    private enum OriginReadKind : byte
    {
        Ready = 0,
        Stale = 1,
        Failed = 2,
    }

    private struct CapturedRequest
    {
        public bool Closed;
        public bool Handoff;
        public H1FlatRequestHead Head;
        public int PrefixLength;
        public byte[]? Tail;
        public int TailLength;
    }

    private struct OriginOutcome
    {
        public OriginReadKind Kind;
        public H1FlatResponseHead Head;
        public bool CloseClient;
    }

    private readonly struct FlatDestination
    {
        public bool Handoff { get; init; }
        public string Host { get; init; }
        public int Port { get; init; }
        public bool OriginHttps { get; init; }
        public string? ConnectHost { get; init; }
        public int? ConnectPort { get; init; }
        public IExternalProxy? Upstream { get; init; }
        public H1FlatRewrite Rewrite { get; init; }
        public string? RouteId { get; init; }
        public string? ClusterId { get; init; }
        public string? DestinationId { get; init; }
        public bool UseDestinationHost { get; init; }
        public bool ClientHttps { get; init; }
    }

    internal static long Exchanges;
    internal static long Handoffs;

    internal static void ResetCounters()
    {
        Interlocked.Exchange(ref Exchanges, 0);
        Interlocked.Exchange(ref Handoffs, 0);
    }

    internal static bool IsConnectionEligible(
        ProxyServer server,
        ProxyEndPoint endPoint,
        ConnectRequest? connectRequest,
        UpstreamHttpProtocol? upstreamProtocol)
    {
        if (BlockedByServerPolicy(server, endPoint, upstreamProtocol))
            return false;

        if (server.ReverseProxy?.Routes is { Count: > 0 } && !RouteConfigIsRelayable(server, endPoint))
            return false;

        if (endPoint is TransparentBaseProxyEndPoint transparent)
        {
            if (transparent.Passthrough || connectRequest != null)
                return false;

            // A reverse listener with no ForwardHost still relays when the route table can pick
            // a destination per request. An empty host used to miss this pattern and fall through
            // to the session path.
            if (transparent.ForwardHost is { Length: > 0 })
            {
                // A cleartext forward through a hop that may answer 407 needs the session path's
                // Digest/Negotiate challenge-response; the relay only ever offers Basic.
                var https = !transparent.ForwardCleartext;
                var port = transparent.ForwardPort ?? (https ? 443 : 80);
                if (!https && CleartextLegBehindAuthenticatingHop(server.UpStreamHttpProxy,
                        transparent.ForwardHost, port))
                    return false;

                return ForwardTargetIsStable(server, transparent) ||
                       Routing.ReverseProxyFastPath.IsFlatDispatchable(server.ReverseProxy);
            }

            return Routing.ReverseProxyFastPath.IsFlatDispatchable(server.ReverseProxy);
        }

        if (connectRequest != null)
        {
            var (host, port) = connectRequest.GetOriginHostPort(443);
            return host.Length > 0 && port > 0;
        }

        // Absolute-form explicit HTTP must run the session auth check. A configured
        // proxy authenticator would otherwise be skipped on this path.
        return endPoint is ExplicitProxyEndPoint && !server.ProxyAuthenticationRequired;
    }

    internal static async Task<H1FlatLoopResult> RunAsync(
        ProxyServer server,
        ProxyEndPoint endPoint,
        HttpClientStream client,
        ConnectRequest? connectRequest,
        bool originIsHttps,
        CancellationToken cancellationToken)
    {
        if (endPoint is TransparentBaseProxyEndPoint transparent
            && connectRequest == null
            && TryBeginTransparent(server, transparent, originIsHttps, out var lane))
        {
            return await RunFlatLoopAsync(server, transparent, client, lane, cancellationToken).ConfigureAwait(false);
        }

        return await RunGeneralLoopAsync(server, endPoint, client, connectRequest, originIsHttps, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<H1FlatLoopResult> RunGeneralLoopAsync(
        ProxyServer server,
        ProxyEndPoint endPoint,
        HttpClientStream client,
        ConnectRequest? connectRequest,
        bool originIsHttps,
        CancellationToken cancellationToken)
    {
        var mode = ResolveMode(endPoint, connectRequest, originIsHttps);
        var clientCache = FlatClientCache.Capture(server, client);
        TcpServerConnection? origin = null;
        string? poolKey = null;
        var poolCache = new LanePool();
        string? poolHost = null;
        var poolPort = 0;
        var poolHttps = false;
        try
        {
            while (true)
            {
                if (client.UnreadCount == 0 && BlockedByServerPolicy(server, endPoint, null))
                {
                    NoteHandoff();
                    return H1FlatLoopResult.Handoff;
                }

                var request = await ReadRequestAsync(client, cancellationToken).ConfigureAwait(false);
                if (request.Closed)
                    return H1FlatLoopResult.Closed;
                if (request.Handoff)
                {
                    NoteHandoff();
                    return H1FlatLoopResult.Handoff;
                }

                if (EnforceHeaderCount(server, request.Head.HeaderCount, isRequest: true))
                {
                    await WriteStatusAsync(client.Transport, 431, cancellationToken).ConfigureAwait(false);
                    return H1FlatLoopResult.Closed;
                }

                var message = client.UnreadSpan;
                var destination = ResolveDestination(server, endPoint, mode, connectRequest, originIsHttps, message, request.Head);
                if (destination.Handoff)
                {
                    NoteHandoff();
                    return H1FlatLoopResult.Handoff;
                }

                if (request.Head.IsChunked || request.Head.ContentLength > MaxFlatBodyBytes)
                {
                    NoteHandoff();
                    return H1FlatLoopResult.Handoff;
                }

                var bodyLength = request.Head.ContentLength < 0 ? 0 : (int)request.Head.ContentLength;
                var buffered = await BufferBodySlowAsync(client, request.Head.HeadLength + bodyLength, cancellationToken)
                    .ConfigureAwait(false);
                if (!buffered.Ok)
                {
                    ReturnBodyTail(buffered.Tail);
                    return H1FlatLoopResult.Closed;
                }

                request.PrefixLength = buffered.PrefixLength;
                request.Tail = buffered.Tail;
                request.TailLength = buffered.TailLength;
                if (BlockedByServerPolicy(server, endPoint, null))
                {
                    if (request.Tail != null)
                        ArrayPool<byte>.Shared.Return(request.Tail);
                    NoteHandoff();
                    return H1FlatLoopResult.Handoff;
                }

                try
                {
                    var exchanged = await ExchangeOnceAsync(
                        server, endPoint, client, request, destination, origin, poolKey, poolHost, poolPort, poolHttps,
                        clientCache, poolCache, cancellationToken).ConfigureAwait(false);
                    origin = exchanged.Origin;
                    poolKey = exchanged.PoolKey;
                    poolHost = destination.Host;
                    poolPort = destination.Port;
                    poolHttps = destination.OriginHttps;
                    if (exchanged.Result != null)
                        return exchanged.Result.Value;

                    client.ConsumeUnread(request.PrefixLength);
                    client.ShiftUnreadToStart();
                    if (request.Head.CloseAfter || client.IsWriteClosed)
                        return H1FlatLoopResult.Closed;
                }
                finally
                {
                    if (request.Tail != null)
                        ArrayPool<byte>.Shared.Return(request.Tail);
                }
            }
        }
        catch (OperationCanceledException)
        {
            NoteFlatExchange(server, 0, nameof(Abstractions.Diagnostics.ForwarderError.None));
            return H1FlatLoopResult.Closed;
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            return H1FlatLoopResult.Closed;
        }
        finally
        {
            if (origin != null)
                await server.TcpConnectionFactory.Release(origin, true).ConfigureAwait(false);
        }
    }

    private struct TransparentLane
    {
        public FlatDestination Destination;
        public string? PoolKey;
        public byte[]? HostOverrideBytes;
        public string? HostOverride;
        public string? AbsolutePrefix;
        public string? ProxyAuthorization;
        public bool StripProxyHeaders;
        public bool Dynamic;
        public bool SelectEachRequest;
        public bool ClusterSuppliesHost;
        public string? RouteId;
        public string? ClusterId;
    }

    private struct PreparedWire
    {
        public ReadOnlyMemory<byte> Memory;
        public byte[]? Rented;
    }

    private readonly struct OriginRecovery
    {
        public TcpServerConnection? Origin { get; init; }
        public bool Stop { get; init; }
    }

    private static bool TryBeginTransparent(
        ProxyServer server,
        TransparentBaseProxyEndPoint transparent,
        bool originIsHttps,
        out TransparentLane lane)
    {
        lane = default;
        if (transparent.Passthrough)
            return false;

        if (transparent.ForwardHost is not { Length: > 0 } host)
            return TryBeginClusterSupplied(server, transparent, ref lane);

        var https = originIsHttps && !transparent.ForwardCleartext;
        var port = transparent.ForwardPort ?? (https ? 443 : 80);
        var upstream = https ? server.UpStreamHttpsProxy : server.UpStreamHttpProxy;

        // A cleartext leg to a hop that may answer 407 needs the session path's Digest/Negotiate
        // challenge-response; the relay would only ever offer the Basic credentials it injects itself.
        if (!https && CleartextLegBehindAuthenticatingHop(upstream, host, port))
            return false;

        var destination = new FlatDestination
        {
            Host = host,
            Port = port,
            OriginHttps = https,
            ConnectHost = host,
            ConnectPort = transparent.ForwardPort,
            Upstream = upstream,
        };

        string? hostHeader = null;
        var effective = TcpConnectionFactory.GetEffectiveUpstreamProxy(upstream, host, port);
        var upstreamHttp = !https && effective is { ProxyType: ExternalProxyType.Http };
        if (transparent.ForwardCleartext || upstreamHttp)
            hostHeader = HttpHostHeader.Format(host, port);

        if (transparent.ForwardCleartext && hostHeader != null)
        {
            lane.HostOverride = hostHeader;
            lane.HostOverrideBytes = Encoding.ASCII.GetBytes(hostHeader);
        }

        if (upstreamHttp && hostHeader != null)
        {
            lane.AbsolutePrefix = "http://" + hostHeader;
            lane.StripProxyHeaders = true;
            if (effective != null
                && !effective.UseDefaultCredentials
                && !string.IsNullOrEmpty(effective.UserName)
                && effective.Password != null)
            {
                var token = Convert.ToBase64String(Encoding.UTF8.GetBytes(effective.UserName + ":" + effective.Password));
                lane.ProxyAuthorization = "Basic " + token;
            }
        }

        lane.Destination = destination;
        lane.PoolKey = PoolKeyFor(server, transparent, destination);
        return ApplyFlatCluster(server, transparent, ref lane);
    }

    /// <summary>
    ///     The single-destination lane an inline listener relays, computed once at listener start.
    /// </summary>
    /// <param name="HostOverrideBytes">
    ///     The Host value to substitute, or <see langword="null" /> when the head can leave verbatim.
    /// </param>
    /// <param name="RouteId">Route the lane is bound to, for the request metric. Null when unowned.</param>
    /// <param name="ClusterId">Cluster the lane is bound to, for the request metric. Null when unowned.</param>
    /// <param name="OriginHttps">
    ///     True when the session path would re-encrypt to the origin. The inline reactor dials and writes cleartext, so
    ///     a lane with this set is never relaid: it is refused rather than served as plaintext to a TLS origin.
    /// </param>
    /// <param name="StripsCloseConnection">
    ///     True when the session path removes the client's <c>Connection</c> header before dialing the origin, which is
    ///     the cleartext-forward shape. The relay reproduces that one line removal itself, so an HTTP/1.0 close request
    ///     stays on the fast path instead of paying a session handoff.
    /// </param>
    internal readonly record struct InlineRelayLane(byte[]? HostOverrideBytes, string? RouteId, string? ClusterId,
        bool OriginHttps = false, bool StripsCloseConnection = false, string? DestinationId = null)
    {
        /// <summary>
        ///     True when both lanes would put the same bytes on the wire and report the same route, which is the only
        ///     thing that can change between accepting two connections. Compared by value because the Host array is a
        ///     fresh allocation each time the lane is recomputed.
        /// </summary>
        internal bool SameBytesAs(in InlineRelayLane other) =>
            string.Equals(RouteId, other.RouteId, StringComparison.Ordinal)
            && string.Equals(ClusterId, other.ClusterId, StringComparison.Ordinal)
            && string.Equals(DestinationId, other.DestinationId, StringComparison.Ordinal)
            && OriginHttps == other.OriginHttps
            && StripsCloseConnection == other.StripsCloseConnection
            && HostOverrideBytes.AsSpan().SequenceEqual(other.HostOverrideBytes);
    }

    /// <summary>
    ///     Decides whether a listener can be relayed by a shard that builds the request head itself, and reports the
    ///     lane it must reproduce.
    ///     <para>
    ///         This reuses <see cref="TryBeginTransparent" />, so there is exactly one computation of the lane and the
    ///         inline relay cannot drift from the asynchronous one. The only rewrite a head-building relay can apply
    ///         is a Host-value substitution (<see cref="IsHostOnlyRewrite" /> shape), which is the shape
    ///         <c>ForwardCleartext</c> produces: the bytes are otherwise identical to what the session path sends.
    ///         Anything else — origin-form or absolute-form rewriting, injected upstream credentials, proxy-header
    ///         stripping, a header patch, or a per-request cluster/route pick — means the listener keeps the session
    ///         path, because those change bytes the inline relay does not know how to produce.
    ///     </para>
    /// </summary>
    internal static bool TryGetInlineRelayLane(
        ProxyServer server,
        TransparentBaseProxyEndPoint endPoint,
        out InlineRelayLane laneInfo,
        bool allowOriginTls = false)
    {
        laneInfo = default;

        // The origin scheme comes from the listener, exactly as the asynchronous relay derives it. Passing a hardcoded
        // cleartext here described a lane the session path would never serve: a re-encrypting listener was judged
        // eligible, and the reactor then dialled a TLS origin in plaintext.
        var originIsHttps = !endPoint.ForwardCleartext;
        if (!TryBeginTransparent(server, endPoint, originIsHttps, out var lane))
        {
            return false;
        }

        // A static single-destination cluster still records RouteId/ClusterId, and that alone rewrites nothing, so
        // it stays eligible; a per-request pick (Dynamic/SelectEachRequest) or a cluster that supplies the host
        // does not, because then the bytes depend on this request.
        if (lane.AbsolutePrefix is not null
            || lane.ProxyAuthorization is not null
            || lane.StripProxyHeaders
            || lane.Dynamic
            || lane.SelectEachRequest
            || lane.ClusterSuppliesHost)
        {
            return false;
        }

        // A cleartext forward listener is the one shape whose only rewrite is a Host substitution plus the removal of
        // the client's Connection header. The relay reproduces that removal byte for byte, so an HTTP/1.0 close request
        // keeps the fast path instead of paying a session handoff for a single line.
        laneInfo = new InlineRelayLane(lane.HostOverrideBytes, lane.RouteId, lane.ClusterId,
            OriginHttps: lane.Destination.OriginHttps,
            StripsCloseConnection: endPoint.ForwardCleartext,
            DestinationId: lane.Destination.DestinationId);

        // Belt and braces with the scheme above: a re-encrypting origin is refused unless the caller explicitly
        // admits the origin-TLS WebSocket path. The lane is still reported so a caller can see why.
        return allowOriginTls || !lane.Destination.OriginHttps;
    }

    /// <summary>
    ///     Records one inline-relayed exchange in the same request metric and audit sink the asynchronous relay
    ///     writes, so an inline listener does not silently lose its request accounting. The exchange counter is the
    ///     same one the asynchronous relay increments, so an observer cannot tell the two paths apart by counting.
    /// </summary>
    internal static void NoteInlineExchange(
        ProxyServer server,
        int status,
        long startedTimestamp,
        long bytesIn,
        long bytesOut,
        string? routeId,
        string? clusterId,
        string? method = null,
        string? target = null,
        string protocol = "HTTP/1.1",
        string? clientIp = null,
        string? destinationId = null,
        string error = nameof(Abstractions.Diagnostics.ForwarderError.None))
    {
        Interlocked.Increment(ref Exchanges);
        NoteFlatExchange(server, status, error, startedTimestamp,
            bytesIn, bytesOut, null, default,
            new FlatDestination { RouteId = routeId, ClusterId = clusterId, DestinationId = destinationId });

        var sink = server.LiteAccessLogSink;
        if (sink == null)
            return;

        var elapsed = startedTimestamp == 0
            ? 0d
            : (Stopwatch.GetTimestamp() - startedTimestamp) * 1000d / Stopwatch.Frequency;
        sink.Record(new LiteAccessLogRecord(
            DateTimeOffset.UtcNow,
            method ?? string.Empty,
            string.IsNullOrEmpty(target) ? "/" : target,
            protocol,
            status,
            elapsed,
            bytesIn,
            bytesOut,
            clientIp,
            routeId,
            clusterId,
            destinationId,
            error == nameof(Abstractions.Diagnostics.ForwarderError.None) ? null : error,
            null,
            null));
    }
    private static bool TryBeginClusterSupplied(
        ProxyServer server,
        TransparentBaseProxyEndPoint transparent,
        ref TransparentLane lane)
    {
        lane.ClusterSuppliesHost = true;
        if (!ApplyFlatCluster(server, transparent, ref lane))
            return false;

        return lane.SelectEachRequest || lane.Destination.Host is { Length: > 0 };
    }

    /// <summary>
    ///     True when this leg would put a <em>cleartext</em> request on a hop that may answer
    ///     <c>407 Proxy Authentication Required</c>. The relay only ever offers the Basic credentials it
    ///     injects itself, so a Digest or Negotiate challenge from that hop would reach the client instead
    ///     of being answered here and retried; the session path owns that state machine.
    /// </summary>
    private static bool CleartextLegBehindAuthenticatingHop(IExternalProxy? upstream, string host, int port)
    {
        if (upstream == null)
            return false;

        var effective = TcpConnectionFactory.GetEffectiveUpstreamProxy(upstream, host, port);
        return effective != null
               && TcpConnectionFactory.IsHttpUpstreamHop(effective.ProxyType)
               && ProxyServer.UpstreamHopNeedsAuth(effective);
    }

    /// <summary>
    ///     True when the hop holds credentials for any destination, so any cleartext leg through it may be
    ///     answered with a <c>407</c> challenge.
    /// </summary>
    private static bool MayChallenge(IExternalProxy? upstream) =>
        upstream != null
        && TcpConnectionFactory.IsHttpUpstreamHop(upstream.ProxyType)
        && ProxyServer.UpstreamHopNeedsAuth(upstream);

    /// <summary>
    ///     Applies the cluster's static destination. Returns <see langword="false" /> when the resulting
    ///     cleartext leg sits behind a hop that may answer <c>407</c>, which the session path must own.
    /// </summary>
    private static bool ApplyFlatCluster(ProxyServer server, TransparentBaseProxyEndPoint endPoint, ref TransparentLane lane)
    {
        if (!Routing.ReverseProxyFastPath.TryGetFlatCluster(server.ReverseProxy, out var route, out var cluster))
            return true;

        lane.RouteId = route.Id;
        lane.ClusterId = cluster.Id;
        if (cluster.Destinations.Count == 1)
            ApplyStaticDestination(server, endPoint, cluster.Destinations[0], ref lane);
        else
            lane.SelectEachRequest = true;

        if (lane.SelectEachRequest || route.Transforms is { Count: > 0 } ||
            Routing.FlatWirePlan.ForwardedIsActive(server.ForwardedHeaders))
            lane.Dynamic = true;

        return !LaneNeedsSessionPath(server, endPoint, cluster, lane);
    }

    /// <summary>
    ///     A cleartext leg to a hop that may answer <c>407</c> has to run the session path's Digest/Negotiate
    ///     challenge-response instead of being relayed (the relay only ever offers Basic). A single static
    ///     destination can be checked exactly; a per-request pick cannot, so any cleartext destination in
    ///     that cluster keeps the whole lane off the relay.
    /// </summary>
    private static bool LaneNeedsSessionPath(ProxyServer server, TransparentBaseProxyEndPoint endPoint,
        Abstractions.Clusters.ClusterConfig cluster, in TransparentLane lane)
    {
        if (!MayChallenge(server.UpStreamHttpProxy))
            return false;

        if (!lane.SelectEachRequest)
            return !lane.Destination.OriginHttps;

        if (endPoint.ForwardCleartext)
            return true;

        var destinations = cluster.Destinations;
        for (var i = 0; i < destinations.Count; i++)
        {
            if (!destinations[i].UseHttps)
                return true;
        }

        return false;
    }

    private static void ApplyStaticDestination(
        ProxyServer server,
        TransparentBaseProxyEndPoint endPoint,
        Abstractions.Clusters.DestinationConfig dest,
        ref TransparentLane lane)
    {
        var https = dest.UseHttps && !endPoint.ForwardCleartext;
        var port = dest.Port;
        if (port == 0)
        {
            port = https ? 443 : 80;
        }
        var prior = lane.Destination;
        IExternalProxy? upstream;
        if (lane.ClusterSuppliesHost)
        {
            upstream = https ? server.UpStreamHttpsProxy : server.UpStreamHttpProxy;
        }
        else
        {
            upstream = prior.Upstream;
        }
        var destination = new FlatDestination
        {
            Host = dest.Address,
            Port = port,
            OriginHttps = https,
            ConnectHost = dest.Address,
            ConnectPort = port,
            Upstream = upstream,
            RouteId = lane.RouteId,
            ClusterId = lane.ClusterId,
            DestinationId = dest.Id,
            UseDestinationHost = dest.UseDestinationHost && !https,
        };
        lane.Destination = destination;
        lane.PoolKey = PoolKeyFor(server, endPoint, destination);
        if (destination.UseDestinationHost || endPoint.ForwardCleartext)
        {
            var host = HttpHostHeader.Format(dest.Address, port);
            lane.HostOverride = host;
            lane.HostOverrideBytes = Encoding.ASCII.GetBytes(host);
        }
        else if (!string.Equals(prior.Host, dest.Address, StringComparison.OrdinalIgnoreCase))
        {
            lane.HostOverride = null;
            lane.HostOverrideBytes = null;
        }
    }

    private static bool TryFlatClusterDestination(
        ProxyServer server,
        ProxyEndPoint endPoint,
        H1FlatModeKind mode,
        ReadOnlySpan<byte> message,
        in H1FlatRequestHead head,
        out FlatDestination destination)
    {
        destination = default;
        if (!Routing.ReverseProxyFastPath.TryGetFlatCluster(server.ReverseProxy, out var route, out var cluster))
            return false;

        var snapshot = server.ReverseProxy!.ClusterManager!.Snapshot;
        Func<string, long>? active = server.ReverseProxy.LoadBalancer is Clusters.LoadBalancer balancer
            ? balancer.Health.GetActiveRequests
            : null;
        var picked = Routing.ReverseProxyFastPath.SelectFlatDestination(
            cluster, snapshot, active, ref endPoint.FlatRoundRobin);
        if (picked == null)
        {
            destination = new FlatDestination { Handoff = true };
            return true;
        }

        var https = picked.UseHttps;
        if (endPoint is TransparentBaseProxyEndPoint { ForwardCleartext: true })
            https = false;
        var port = picked.Port;
        if (port == 0)
        {
            port = https ? 443 : 80;
        }
        var rewrite = BaseRewrite(server, head, mode);
        var upstream = https ? server.UpStreamHttpsProxy : server.UpStreamHttpProxy;

        // A cleartext leg to a hop that may challenge us needs the session path's 407 state machine.
        if (!https && CleartextLegBehindAuthenticatingHop(upstream, picked.Address, port))
        {
            destination = new FlatDestination { Handoff = true };
            return true;
        }

        if (mode == H1FlatModeKind.Explicit)
        {
            rewrite.StripProxyHeaders = true;
            ApplyUpstreamForm(upstream, picked.Address, port, https, message, head, ref rewrite);
            if (rewrite.AbsolutePrefix == null)
                rewrite.ToOriginForm = true;
        }

        destination = new FlatDestination
        {
            Host = picked.Address,
            Port = port,
            OriginHttps = https,
            ConnectHost = picked.Address,
            ConnectPort = port,
            Upstream = upstream,
            Rewrite = rewrite,
            RouteId = route.Id,
            ClusterId = cluster.Id,
            DestinationId = picked.Id,
            UseDestinationHost = picked.UseDestinationHost && !https,
            ClientHttps = endPoint.DecryptSsl,
        };
        return true;
    }

    private static (Http.HeaderWirePatch Request, Http.HeaderWirePatch Response) BuildDestinationPatches(
        ProxyServer server,
        HttpClientStream client,
        in H1FlatRequestHead head,
        in FlatDestination destination,
        FlatClientCache clientCache)
    {
        Http.HeaderWirePatch request = default;
        Http.HeaderWirePatch response = default;
        var transforms = server.ReverseProxy?.Routes is { Count: 1 } routes ? routes[0].Transforms : null;
        if (!destination.UseDestinationHost && !Routing.FlatWirePlan.ForwardedIsActive(server.ForwardedHeaders) &&
            transforms is not { Count: > 0 })
            return (request, response);

        var host = destination.UseDestinationHost
            ? HttpHostHeader.Format(destination.Host, destination.Port)
            : null;
        var address = client.Connection.RemoteEndPoint is IPEndPoint remote ? remote.Address : null;
        var message = client.UnreadSpan;
        BindClientHost(clientCache, server.ForwardedHeaders, transforms, message, head, out var hostText, out var hostKnown);
        Routing.FlatWirePlan.Build(
            transforms,
            server.ForwardedHeaders,
            message,
            head,
            host,
            destination.UseDestinationHost,
            address,
            destination.ClientHttps,
            ref request,
            ref response,
            clientCache.ClientIp,
            clientCache.TrustKnown ? clientCache.ClientTrusted : null,
            hostText,
            hostKnown);
        return (request, response);
    }

    private static async Task<H1FlatLoopResult> RunFlatLoopAsync(
        ProxyServer server,
        TransparentBaseProxyEndPoint endPoint,
        HttpClientStream client,
        TransparentLane lane,
        CancellationToken cancellationToken)
    {
        var scratch = ArrayPool<byte>.Shared.Rent(16 * 1024);
        var clientCache = FlatClientCache.Capture(server, client);
        var poolKey = lane.PoolKey;
        var poolCache = new LanePool();
        var routes = InlineRouteTable.For(server, endPoint);
        TcpServerConnection? origin = null;
        TcpServerConnection? stickyOrigin = null;
        var idleTimeout = server.ConnectionTimeOutSeconds;
        try
        {
            while (true)
            {
                if (client.UnreadCount == 0 && BlockedByServerPolicy(server, endPoint, null))
                {
                    NoteHandoff();
                    return H1FlatLoopResult.Handoff;
                }

                if (client.UnreadCount == 0)
                {
                    if (client.HasPendingHeaders)
                        await client.FlushHeldHeadersAsync(cancellationToken).ConfigureAwait(false);
                    if (!client.TryPrepareFill(out var clientMemory))
                        return H1FlatLoopResult.Closed;

                    int read;
                    try
                    {
                        read = await client.Transport.ReadAsync(clientMemory, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (IsTransportFault(ex))
                    {
                        client.MarkTransportClosed();
                        return H1FlatLoopResult.Closed;
                    }

                    if (read <= 0)
                    {
                        client.MarkTransportClosed();
                        return H1FlatLoopResult.Closed;
                    }

                    client.CommitDirectFill(read);
                }

                if (!HeadBoundary(client.UnreadSpan))
                {
                    var filled = await FillRequestHeadSlowAsync(client, cancellationToken).ConfigureAwait(false);
                    if (filled != null)
                        return filled.Value;
                }

                var head = TryScanRequestHead(client.UnreadSpan);
                if (head.Kind != H1FlatHeadKind.Ready)
                {
                    if (head.Kind == H1FlatHeadKind.Fallback)
                        NoteHandoff();
                    return head.Kind == H1FlatHeadKind.Fallback ? H1FlatLoopResult.Handoff : H1FlatLoopResult.Closed;
                }

                if (EnforceHeaderCount(server, head.HeaderCount, isRequest: true))
                {
                    await WriteStatusAsync(client.Transport, 431, cancellationToken).ConfigureAwait(false);
                    return H1FlatLoopResult.Closed;
                }

                if (head.TargetLength == 1 && client.UnreadSpan[head.TargetOffset] == (byte)'*')
                {
                    NoteHandoff();
                    return H1FlatLoopResult.Handoff;
                }

                if (routes is { HasEligibleRoute: true } routeTable && !routeTable.AllowsRequest(head, client.UnreadSpan))
                {
                    NoteHandoff();
                    return H1FlatLoopResult.Handoff;
                }

                // A known length past 2 GiB cannot be addressed as one flat prefix. Everything else,
                // including bodies above <see cref="MaxFlatBodyBytes"/>, stays here and streams.
                if (head.ContentLength > int.MaxValue - head.HeadLength)
                {
                    NoteHandoff();
                    return H1FlatLoopResult.Handoff;
                }

                var bodyLength = head.ContentLength < 0 ? 0 : (int)head.ContentLength;
                var total = head.HeadLength + bodyLength;
                var streaming = head.IsChunked
                    || head.ContentLength > MaxFlatBodyBytes
                    || (bodyLength > 0 && client.UnreadCount < total);
                byte[]? tail = null;
                byte[]? rented = null;
                var tailLength = 0;
                var prefix = total;
                try
                {
                    if (streaming)
                    {
                        // Headers (and any body bytes already buffered) go out now. The rest is copied
                        // while the origin response is read, so an early reply is not stuck behind the body.
                        prefix = head.IsChunked
                            ? head.HeadLength
                            : Math.Min(client.UnreadCount, total);
                        if (prefix < head.HeadLength)
                            prefix = head.HeadLength;
                    }
                    else if (client.UnreadCount < total)
                    {
                        var buffered = await BufferBodySlowAsync(client, total, cancellationToken).ConfigureAwait(false);
                        if (!buffered.Ok)
                        {
                            ReturnBodyTail(buffered.Tail);
                            return H1FlatLoopResult.Closed;
                        }
                        prefix = buffered.PrefixLength;
                        tail = buffered.Tail;
                        tailLength = buffered.TailLength;
                    }

                    if (BlockedByServerPolicy(server, endPoint, null))
                    {
                        if (tail != null)
                            ArrayPool<byte>.Shared.Return(tail);
                        NoteHandoff();
                        return H1FlatLoopResult.Handoff;
                    }

                    var hop = lane.Destination;
                    Http.HeaderWirePatch requestPatch = default;
                    Http.HeaderWirePatch responsePatch = default;
                    var accessStarted = server.LiteAccessLogSink == null ? 0L : Stopwatch.GetTimestamp();
                    if (stickyOrigin != null)
                    {
                        origin = stickyOrigin;
                        stickyOrigin = null;
                    }

                    if (lane.Dynamic && !TryBindDynamic(
                            server, endPoint, client, ref lane, ref hop, ref origin, ref poolKey, head, clientCache,
                            out requestPatch, out responsePatch))
                    {
                        await WriteStatusAsync(client.Transport, 503, cancellationToken).ConfigureAwait(false);
                        NoteFlatExchange(server, 503, nameof(Abstractions.Diagnostics.ForwarderError.NoAvailableDestination));
                        return H1FlatLoopResult.Closed;
                    }

                    if (head.CloseAfter)
                    {
                        responsePatch.TrySet("Connection", "close");
                    }

                    if (origin != null && !StickyReusable(origin, idleTimeout))
                    {
                        _ = server.TcpConnectionFactory.Release(origin, true);
                        origin = null;
                    }

                    var fromPool = origin != null;
                    if (origin == null && !TryRentLane(server, poolKey, poolCache, out origin))
                    {
                        try
                        {
                            origin = await DialOriginAsync(server, endPoint, client, hop, false, cancellationToken)
                                .ConfigureAwait(false);
                        }
                        catch (ProxyTimeoutException ex)
                        {
                            await FailDeadlineAsync(server, client, ex, cancellationToken).ConfigureAwait(false);
                            return H1FlatLoopResult.Closed;
                        }
                        catch (Exception ex) when (IsOriginDialFault(ex))
                        {
                            await WriteStatusAsync(client.Transport, 502, cancellationToken).ConfigureAwait(false);
                            return H1FlatLoopResult.Closed;
                        }

                        if (origin == null)
                        {
                            await FailOriginAsync(server, client, cancellationToken).ConfigureAwait(false);
                            return H1FlatLoopResult.Closed;
                        }

                        poolKey = origin.CacheKey;
                        endPoint.CachedHttp11PoolKey = origin.CacheKey;
                        endPoint.CachedHttp11PoolIsHttps = hop.OriginHttps;
                    }
                    else
                    {
                        fromPool = true;
                    }

                    var rewrite = RewriteForLane(server, head, client.UnreadSpan.Slice(head.TargetOffset, head.TargetLength), lane);
                    var prepared = PrepareHotRequest(scratch, client, head, rewrite, tail, tailLength, prefix, bodyLength, requestPatch);
                    rented = prepared.Rented;
                    origin!.MarkExchangeStarted();
                    var wrote = false;
                    try
                    {
                        await origin.Stream.Transport.WriteAsync(prepared.Memory, cancellationToken).ConfigureAwait(false);
                        wrote = true;
                    }
                    catch (Exception ex) when (IsTransportFault(ex))
                    {
                        wrote = false;
                    }

                    if (streaming && wrote)
                    {
                        client.ConsumeUnread(prefix);
                        var streamed = await DuplexFlatExchangeAsync(
                            client, origin, head, prefix, bodyLength, responsePatch, cancellationToken)
                            .ConfigureAwait(false);
                        var returned = origin;
                        origin = null;
                        if (streamed.Failed)
                        {
                            await WriteStatusAsync(client.Transport, 502, cancellationToken).ConfigureAwait(false);
                            _ = server.TcpConnectionFactory.Release(returned, true);
                            NoteFlatExchange(server, 502, nameof(Abstractions.Diagnostics.ForwarderError.Other),
                                accessStarted, prefix, 0, client, head, hop, clientCache.ClientIp);
                            return H1FlatLoopResult.Closed;
                        }

                        if (streamed.CanPool && !head.CloseAfter && !client.IsWriteClosed && StickyReusable(returned, idleTimeout))
                        {
                            returned.MarkPoolAccess();
                            stickyOrigin = returned;
                        }
                        else
                        {
                            _ = server.TcpConnectionFactory.Release(returned, !streamed.CanPool);
                            poolCache.Remember(returned);
                        }

                        NoteFlatExchange(server, streamed.Status, nameof(Abstractions.Diagnostics.ForwarderError.None),
                            accessStarted, head.IsChunked ? prefix : head.HeadLength + bodyLength, 0, client, head, hop, clientCache.ClientIp);
                        if (client.UnreadCount > 0)
                            client.ShiftUnreadToStart();
                        if (streamed.CloseClient || head.CloseAfter || client.IsWriteClosed)
                        {
                            await ShutdownClientWriteAsync(client).ConfigureAwait(false);
                            return H1FlatLoopResult.Closed;
                        }

                        continue;
                    }

                    var ready = wrote && origin.Stream.UnreadCount > 0 && HeadBoundary(origin.Stream.UnreadSpan);
                    if (wrote && !ready && origin.Stream.UnreadCount == 0)
                    {
                        if (origin.Stream.HasPendingHeaders)
                            await origin.Stream.FlushHeldHeadersAsync(cancellationToken).ConfigureAwait(false);
                        if (origin.Stream.TryPrepareFill(out var originMemory))
                        {
                            int read;
                            try
                            {
                                read = await origin.Stream.Transport.ReadAsync(originMemory, cancellationToken).ConfigureAwait(false);
                            }
                            catch (Exception ex) when (IsTransportFault(ex))
                            {
                                read = -1;
                            }

                            if (read > 0)
                            {
                                origin.Stream.CommitDirectFill(read);
                                ready = HeadBoundary(origin.Stream.UnreadSpan);
                            }
                            else
                            {
                                origin.Stream.MarkTransportClosed();
                            }
                        }
                    }

                    if (!ready)
                    {
                        var recovery = await CompleteOrRetryOriginSlowAsync(
                            server, endPoint, client, origin, fromPool, head.IsIdempotent, prepared.Memory, hop, cancellationToken)
                            .ConfigureAwait(false);
                        if (recovery.Stop)
                        {
                            origin = null;
                            return H1FlatLoopResult.Closed;
                        }

                        origin = recovery.Origin;
                    }

                    if (origin == null)
                    {
                        await FailOriginAsync(server, client, cancellationToken).ConfigureAwait(false);
                        return H1FlatLoopResult.Closed;
                    }

                    var response = TryScanResponseHead(origin.Stream.UnreadSpan);
                    if (response.Kind == H1FlatHeadKind.Ready
                        && EnforceHeaderCount(server, response.HeaderCount, isRequest: false))
                    {
                        var rejected = origin;
                        origin = null;
                        _ = server.TcpConnectionFactory.Release(rejected, true);
                        await WriteStatusAsync(client.Transport, 502, cancellationToken).ConfigureAwait(false);
                        return H1FlatLoopResult.Closed;
                    }

                    if (response.Kind == H1FlatHeadKind.Ready && head.IsWebSocketUpgrade && response.StatusCode == 101)
                    {
                        var tunnel = origin;
                        origin = null;
                        await RelayWebSocketTunnelAsync(
                            client, tunnel, response, responsePatch, prefix, cancellationToken).ConfigureAwait(false);
                        _ = server.TcpConnectionFactory.Release(tunnel, true);
                        NoteFlatExchange(server, 101, nameof(Abstractions.Diagnostics.ForwarderError.None),
                            accessStarted, prefix, response.HeadLength, client, head, hop, clientCache.ClientIp);
                        return H1FlatLoopResult.Closed;
                    }

                    if (response.Kind == H1FlatHeadKind.Ready && IsFastFinalResponse(head, response, origin.Stream.UnreadCount))
                    {
                        var responseLength = FastResponseLength(head, response);
                        Interlocked.Increment(ref Exchanges);
                        if (responsePatch.IsEmpty)
                        {
                            await client.Transport.WriteAsync(origin.Stream.UnreadMemory.Slice(0, responseLength), cancellationToken)
                                .ConfigureAwait(false);
                        }
                        else
                        {
                            await WritePatchedResponseAsync(
                                client.Transport, origin.Stream.UnreadMemory.Slice(0, responseLength), response.HeadLength,
                                responseLength - response.HeadLength, responsePatch, cancellationToken).ConfigureAwait(false);
                        }
                        origin.Stream.ConsumeUnread(responseLength);
                        var canPool = !response.CloseAfter && origin.Stream.UnreadCount == 0 && !origin.Stream.IsClosed;
                        var returned = origin;
                        origin = null;
                        if (canPool && !head.CloseAfter && !client.IsWriteClosed && StickyReusable(returned, idleTimeout))
                        {
                            returned.MarkPoolAccess();
                            stickyOrigin = returned;
                        }
                        else
                        {
                            _ = server.TcpConnectionFactory.Release(returned, !canPool);
                            poolCache.Remember(returned);
                        }
                        NoteFlatExchange(server, response.StatusCode, nameof(Abstractions.Diagnostics.ForwarderError.None),
                            accessStarted, prefix + tailLength, responseLength, client, head, hop, clientCache.ClientIp);
                        if (response.CloseAfter)
                        {
                            await ShutdownClientWriteAsync(client).ConfigureAwait(false);
                            return H1FlatLoopResult.Closed;
                        }
                    }
                    else
                    {
                        var handed = origin;
                        var stop = await FinishSlowResponseAsync(
                            server, client, origin, response, head, cancellationToken, responsePatch,
                            accessStarted, prefix + tailLength, hop, clientCache.ClientIp).ConfigureAwait(false);
                        poolCache.Remember(handed);
                        origin = null;
                        if (stop != null)
                        {
                            if (head.CloseAfter || client.IsWriteClosed)
                            {
                                await ShutdownClientWriteAsync(client).ConfigureAwait(false);
                            }

                            return stop.Value;
                        }
                    }

                    client.ConsumeUnread(prefix);
                    if (client.UnreadCount > 0)
                        client.ShiftUnreadToStart();
                    if (head.CloseAfter || client.IsWriteClosed)
                    {
                        await ShutdownClientWriteAsync(client).ConfigureAwait(false);
                        return H1FlatLoopResult.Closed;
                    }
                }
                finally
                {
                    if (tail != null)
                        ArrayPool<byte>.Shared.Return(tail);
                    if (rented != null)
                        ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }
        catch (OperationCanceledException)
        {
            NoteFlatExchange(server, 0, nameof(Abstractions.Diagnostics.ForwarderError.None));
            return H1FlatLoopResult.Closed;
        }
        catch (Exception ex) when (IsTransportFault(ex))
        {
            return H1FlatLoopResult.Closed;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
            if (stickyOrigin != null)
                _ = server.TcpConnectionFactory.Release(stickyOrigin, !StickyReusable(stickyOrigin, idleTimeout));
            if (origin != null)
                _ = server.TcpConnectionFactory.Release(origin, true);
        }
    }

    private static async Task<H1FlatLoopResult?> FillRequestHeadSlowAsync(HttpClientStream client, CancellationToken cancellationToken)
    {
        if (await FillUntilHeadAsync(client, cancellationToken).ConfigureAwait(false))
            return null;

        if (client.UnreadCount == 0 || !client.HasFillRoom && !HeadBoundary(client.UnreadSpan))
        {
            await WriteStatusAsync(client.Transport, 400, cancellationToken).ConfigureAwait(false);
            return H1FlatLoopResult.Closed;
        }

        NoteHandoff();
        return H1FlatLoopResult.Handoff;
    }

    private static H1FlatRewrite RewriteForLane(
        ProxyServer server,
        in H1FlatRequestHead head,
        ReadOnlySpan<byte> target,
        in TransparentLane lane)
    {
        var rewrite = BaseRewrite(server, head, H1FlatModeKind.Transparent);
        if (lane.HostOverrideBytes != null)
        {
            rewrite.HostOverride = lane.HostOverride;
            rewrite.HostOverrideBytes = lane.HostOverrideBytes;
        }

        if (lane.StripProxyHeaders)
            rewrite.StripProxyHeaders = true;
        if (lane.ProxyAuthorization != null)
            rewrite.ProxyAuthorizationValue = lane.ProxyAuthorization;
        if (lane.AbsolutePrefix != null && !IsAbsoluteHttp(target))
            rewrite.AbsolutePrefix = lane.AbsolutePrefix;
        return rewrite;
    }

    internal sealed class LanePool
    {
        private string? _key;
        private TcpConnectionFactory.ConnectionBucket? _bucket;

        internal void Remember(TcpServerConnection? connection)
        {
            if (connection == null)
            {
                return;
            }

            var bucket = connection.PoolBucket;
            if (bucket == null || bucket.IsRemoved)
            {
                return;
            }

            _key = connection.CacheKey;
            _bucket = bucket;
        }

        internal bool TryGet(string? poolKey, out TcpConnectionFactory.ConnectionBucket? bucket)
        {
            if (_bucket != null && _bucket.IsRemoved)
            {
                _bucket = null;
            }

            if (_bucket != null && poolKey != null && string.Equals(_key, poolKey, StringComparison.Ordinal))
            {
                bucket = _bucket;
                return true;
            }

            if (!string.Equals(_key, poolKey, StringComparison.Ordinal))
            {
                _bucket = null;
                _key = poolKey;
            }

            bucket = null;
            return false;
        }
    }

    /// <summary>
    ///     A sticky keep-alive socket can be reused when it is still open and younger than the idle timeout.
    /// </summary>
    internal static bool StickyReusable(TcpServerConnection origin, int timeoutSeconds)
    {
        if (origin.IsClosed || origin.Stream.IsClosed || origin.Stream.IsWriteClosed)
            return false;
        if (timeoutSeconds <= 0)
            return true;
        var age = Environment.TickCount64 - origin.LastAccessTick64;
        return age >= 0 && age < timeoutSeconds * 1000L;
    }

    /// <summary>
    /// Rents a keep-alive socket. A cached bucket for this key skips the pool dictionary.
    /// </summary>
    internal static bool TryRentLane(ProxyServer server, string? poolKey, LanePool poolCache, out TcpServerConnection? origin)
    {
        origin = null;
        if (poolKey == null)
        {
            return false;
        }

        var factory = server.TcpConnectionFactory;
        TcpServerConnection? rented;
        bool found = poolCache.TryGet(poolKey, out var bucket) && bucket != null
            ? factory.TryRentFromBucket(server, bucket, SslExtensions.Http11ProtocolAsList, out rented)
            : factory.TryRentPooled(server, poolKey, SslExtensions.Http11ProtocolAsList, out rented);
        if (!found || rented == null)
        {
            return false;
        }

        poolCache.Remember(rented);
        if (rented.Stream.UnreadCount == 0 && !rented.IsClosed)
        {
            origin = rented;
            return true;
        }

        _ = factory.Release(rented, true);
        poolCache.Remember(rented);
        return false;
    }

    private static PreparedWire PrepareHotRequest(
        byte[] scratch,
        HttpClientStream client,
        in H1FlatRequestHead head,
        in H1FlatRewrite rewrite,
        byte[]? tail,
        int tailLength,
        int prefix,
        int bodyLength,
        Http.HeaderWirePatch patch = default)
    {
        var message = client.UnreadSpan.Slice(0, prefix);
        var tailSpan = tail == null || tailLength <= 0 ? ReadOnlySpan<byte>.Empty : tail.AsSpan(0, tailLength);
        if (!patch.IsEmpty)
        {
            var merged = MergeRewrite(patch, head, rewrite, message);
            var spliceNeed = prefix + tailLength + merged.EstimateExtra() + 64;
            var spliceBuffer = scratch;
            byte[]? spliceRented = null;
            if (spliceNeed > scratch.Length)
            {
                spliceRented = ArrayPool<byte>.Shared.Rent(spliceNeed);
                spliceBuffer = spliceRented;
            }

            var spliceInBuffer = prefix - head.HeadLength;
            if (spliceInBuffer < 0)
                spliceInBuffer = 0;
            if (spliceInBuffer > bodyLength)
                spliceInBuffer = bodyLength;
            var spliced = merged.Write(spliceBuffer, message, head.HeadLength, tailSpan, bodyLength, spliceInBuffer);
            if (spliced > 0)
                return new PreparedWire { Memory = spliceBuffer.AsMemory(0, spliced), Rented = spliceRented };
            if (spliceRented != null)
                ArrayPool<byte>.Shared.Return(spliceRented);
        }

        var host = rewrite.HostOverrideBytes;
        if (tailSpan.IsEmpty && host != null && IsHostOnlyRewrite(head, rewrite) && head.HostValueOffset >= 0)
        {
            var actual = message.Slice(head.HostValueOffset, head.HostValueLength);
            if (HostBytesEqual(actual, host))
                return new PreparedWire { Memory = client.UnreadMemory.Slice(0, prefix) };

            var need = prefix - head.HostValueLength + host.Length;
            var buffer = scratch;
            byte[]? rented = null;
            if (need > scratch.Length)
            {
                rented = ArrayPool<byte>.Shared.Rent(need);
                buffer = rented;
            }

            var written = SpliceHostValue(buffer, message, head.HostValueOffset, head.HostValueLength, host);
            return new PreparedWire { Memory = buffer.AsMemory(0, written), Rented = rented };
        }

        if (tailSpan.IsEmpty && !NeedsRequestRewrite(head, rewrite))
            return new PreparedWire { Memory = client.UnreadMemory.Slice(0, prefix) };

        var assembleNeed = prefix + tailLength + EstimateRewriteExtra(rewrite) + 64;
        var destination = scratch;
        byte[]? rentedAssemble = null;
        if (assembleNeed > scratch.Length)
        {
            rentedAssemble = ArrayPool<byte>.Shared.Rent(assembleNeed);
            destination = rentedAssemble;
        }

        var inBuffer = prefix - head.HeadLength;
        if (inBuffer < 0)
            inBuffer = 0;
        if (inBuffer > bodyLength)
            inBuffer = bodyLength;
        var count = AssembleRequest(destination, message, tailSpan, head, rewrite, bodyLength, inBuffer);
        return new PreparedWire { Memory = destination.AsMemory(0, count), Rented = rentedAssemble };
    }

    private static bool IsFastFinalResponse(in H1FlatRequestHead request, in H1FlatResponseHead response, int unread)
    {
        if (response.IsInterim || response.IsChunked)
            return false;
        if (request.IsHead || response.StatusCode is 204 or 304 || response.ContentLength == 0)
            return true;
        return response.ContentLength > 0
               && response.ContentLength <= MaxFlatBodyBytes
               && unread >= response.HeadLength + (int)response.ContentLength;
    }

    private static int FastResponseLength(in H1FlatRequestHead request, in H1FlatResponseHead response)
    {
        if (request.IsHead || response.StatusCode is 204 or 304 || response.ContentLength == 0)
            return response.HeadLength;
        return response.HeadLength + (int)response.ContentLength;
    }

    private static async Task<OriginRecovery> CompleteOrRetryOriginSlowAsync(
        ProxyServer server,
        ProxyEndPoint endPoint,
        HttpClientStream client,
        TcpServerConnection? origin,
        bool fromPool,
        bool idempotent,
        ReadOnlyMemory<byte> request,
        FlatDestination destination,
        CancellationToken cancellationToken)
    {
        if (origin != null && !origin.Stream.IsClosed && origin.Stream.UnreadCount > 0
            && !HeadBoundary(origin.Stream.UnreadSpan)
            && await FillUntilHeadAsync(origin.Stream, cancellationToken).ConfigureAwait(false)
            && TryScanResponseHead(origin.Stream.UnreadSpan).Kind == H1FlatHeadKind.Ready)
        {
            return new OriginRecovery { Origin = origin };
        }

        var stale = origin == null || origin.Stream.IsClosed || origin.Stream.UnreadCount == 0;
        if (stale && fromPool && idempotent)
        {
            if (origin != null)
                _ = server.TcpConnectionFactory.Release(origin, true);

            var dialed = await DialOriginAsync(server, endPoint, client, destination, true, cancellationToken).ConfigureAwait(false);
            if (dialed == null)
            {
                await FailOriginAsync(server, client, cancellationToken).ConfigureAwait(false);
                return new OriginRecovery { Stop = true };
            }

            try
            {
                dialed.MarkExchangeStarted();
                await dialed.Stream.Transport.WriteAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsTransportFault(ex))
            {
                _ = server.TcpConnectionFactory.Release(dialed, true);
                await FailOriginAsync(server, client, cancellationToken).ConfigureAwait(false);
                return new OriginRecovery { Stop = true };
            }

            var read = await ReadResponseHeadAsync(dialed.Stream, cancellationToken).ConfigureAwait(false);
            if (read.Kind != OriginReadKind.Ready)
            {
                _ = server.TcpConnectionFactory.Release(dialed, true);
                await FailOriginAsync(server, client, cancellationToken).ConfigureAwait(false);
                return new OriginRecovery { Stop = true };
            }

            if (endPoint is TransparentBaseProxyEndPoint transparent)
            {
                transparent.CachedHttp11PoolKey = dialed.CacheKey;
                transparent.CachedHttp11PoolIsHttps = destination.OriginHttps;
            }

            return new OriginRecovery { Origin = dialed };
        }

        if (origin != null)
            _ = server.TcpConnectionFactory.Release(origin, true);
        await FailOriginAsync(server, client, cancellationToken).ConfigureAwait(false);
        return new OriginRecovery { Stop = true };
    }

    private static async Task<H1FlatLoopResult?> FinishSlowResponseAsync(
        ProxyServer server,
        HttpClientStream client,
        TcpServerConnection? origin,
        H1FlatResponseHead response,
        H1FlatRequestHead request,
        CancellationToken cancellationToken,
        Http.HeaderWirePatch responsePatch = default,
        long accessStarted = 0,
        long bytesIn = 0,
        FlatDestination hop = default,
        string? clientIp = null)
    {
        if (origin == null || response.Kind != H1FlatHeadKind.Ready)
        {
            await FailOriginAsync(server, client, cancellationToken).ConfigureAwait(false);
            if (origin != null)
                _ = server.TcpConnectionFactory.Release(origin, true);
            return H1FlatLoopResult.Closed;
        }

        var pool = false;
        var closeClient = false;
        var failed = false;
        var status = 0;
        try
        {
            var outcome = await ContinueResponseAsync(origin.Stream, client.Transport, response, request.IsHead, cancellationToken, responsePatch)
                .ConfigureAwait(false);
            failed = outcome.Kind != OriginReadKind.Ready;
            closeClient = outcome.CloseClient;
            status = outcome.Head.StatusCode;
            pool = !failed
                   && !outcome.Head.CloseAfter
                   && !outcome.CloseClient
                   && origin.Stream.UnreadCount == 0
                   && !origin.Stream.IsClosed;
        }
        catch (Exception ex) when (IsTransportFault(ex))
        {
            failed = true;
        }

        if (failed)
            await WriteStatusAsync(client.Transport, 502, cancellationToken).ConfigureAwait(false);
        _ = server.TcpConnectionFactory.Release(origin, !pool);
        if (failed)
            return H1FlatLoopResult.Closed;

        NoteFlatExchange(server, status, nameof(Abstractions.Diagnostics.ForwarderError.None),
            accessStarted, bytesIn, 0, client, request, hop, clientIp);
        if (closeClient)
        {
            await ShutdownClientWriteAsync(client).ConfigureAwait(false);
            return H1FlatLoopResult.Closed;
        }

        return null;
    }

    private static Task ShutdownClientWriteAsync(HttpClientStream client) => client.ShutdownWriteAsync();

    private static async Task FailOriginAsync(ProxyServer server, HttpClientStream client, CancellationToken cancellationToken)
    {
        await WriteStatusAsync(client.Transport, 502, cancellationToken).ConfigureAwait(false);
        NoteFlatExchange(server, 0, nameof(Abstractions.Diagnostics.ForwarderError.Other));
    }

    private static bool IsTransportFault(Exception ex) =>
        ex is IOException or SocketException or ObjectDisposedException;

    private readonly struct ExchangeStep
    {
        public TcpServerConnection? Origin { get; init; }
        public string? PoolKey { get; init; }
        public H1FlatLoopResult? Result { get; init; }
    }

    private static async Task<ExchangeStep> ExchangeOnceAsync(
        ProxyServer server,
        ProxyEndPoint endPoint,
        HttpClientStream client,
        CapturedRequest request,
        FlatDestination destination,
        TcpServerConnection? origin,
        string? poolKey,
        string? poolHost,
        int poolPort,
        bool poolHttps,
        FlatClientCache clientCache,
        LanePool poolCache,
        CancellationToken cancellationToken)
    {
        var fromPool = false;
        if (!SamePool(poolKey, poolHost, poolPort, poolHttps, destination))
        {
            if (origin != null)
            {
                await server.TcpConnectionFactory.Release(origin, false).ConfigureAwait(false);
                origin = null;
            }

            poolKey = PoolKeyFor(server, endPoint, destination);
        }

        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (origin == null)
            {
                try
                {
                    (origin, fromPool) = await AcquireOriginAsync(
                        server, endPoint, client, destination, poolKey, attempt > 0, poolCache, cancellationToken).ConfigureAwait(false);
                }
                catch (ProxyTimeoutException ex)
                {
                    await FailDeadlineAsync(server, client, ex, cancellationToken).ConfigureAwait(false);
                    return new ExchangeStep { Result = H1FlatLoopResult.Closed };
                }
                catch (Exception ex) when (IsOriginDialFault(ex))
                {
                    // Dial throws (refused, DNS, TLS) instead of returning null. Answering here keeps
                    // the client from seeing a bare close (ResponseEnded) on an explicit or MITM tunnel.
                    await WriteStatusAsync(client.Transport, 502, cancellationToken).ConfigureAwait(false);
                    return new ExchangeStep { Result = H1FlatLoopResult.Closed };
                }

                if (origin == null)
                {
                    await WriteStatusAsync(client.Transport, 502, cancellationToken).ConfigureAwait(false);
                    return new ExchangeStep { Result = H1FlatLoopResult.Closed };
                }
            }

            var responseStarted = false;
            try
            {
                origin.MarkExchangeStarted();
                var tail = request.Tail == null
                    ? ReadOnlyMemory<byte>.Empty
                    : request.Tail.AsMemory(0, request.TailLength);
                var accessStarted = server.LiteAccessLogSink == null ? 0L : Stopwatch.GetTimestamp();
                var (requestPatch, responsePatch) = BuildDestinationPatches(server, client, request.Head, destination, clientCache);
                if (request.Head.CloseAfter)
                {
                    responsePatch.TrySet("Connection", "close");
                }

                await WriteWireRequestAsync(
                    origin.Stream.Transport,
                    client.UnreadMemory.Slice(0, request.PrefixLength),
                    tail,
                    request.Head,
                    destination.Rewrite,
                    cancellationToken,
                    requestPatch).ConfigureAwait(false);

                HeadRead headRead;
                using (var headerTimeout = BeginResponseHeaderTimeout(server, cancellationToken))
                {
                    var readToken = headerTimeout?.Token ?? cancellationToken;
                    try
                    {
                        headRead = await ReadResponseHeadAsync(origin.Stream, readToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException ex) when (HeaderTimeoutFired(headerTimeout, cancellationToken))
                    {
                        await server.TcpConnectionFactory.Release(origin, true).ConfigureAwait(false);
                        origin = null;
                        await FailDeadlineAsync(server, client, HeaderTimeoutException(server, ex), cancellationToken)
                            .ConfigureAwait(false);
                        return new ExchangeStep { Result = H1FlatLoopResult.Closed };
                    }
                }

                if (headRead.Kind == OriginReadKind.Stale && attempt == 0 && fromPool && request.Head.IsIdempotent)
                {
                    await server.TcpConnectionFactory.Release(origin, true).ConfigureAwait(false);
                    origin = null;
                    fromPool = false;
                    continue;
                }

                if (headRead.Kind != OriginReadKind.Ready
                    || EnforceHeaderCount(server, headRead.Head.HeaderCount, isRequest: false))
                {
                    await server.TcpConnectionFactory.Release(origin, true).ConfigureAwait(false);
                    origin = null;
                    NoteFlatExchange(server, 0, nameof(Abstractions.Diagnostics.ForwarderError.Other));
                    await WriteStatusAsync(client.Transport, 502, cancellationToken).ConfigureAwait(false);
                    return new ExchangeStep { Result = H1FlatLoopResult.Closed };
                }

                responseStarted = true;
                var outcome = await ContinueResponseAsync(
                    origin.Stream, client.Transport, headRead.Head, request.Head.IsHead, cancellationToken, responsePatch)
                    .ConfigureAwait(false);
                var cacheKey = origin.CacheKey;
                var pool = outcome.Kind == OriginReadKind.Ready
                           && !outcome.Head.CloseAfter
                           && !outcome.CloseClient
                           && origin.Stream.UnreadCount == 0
                           && !origin.Stream.IsClosed;
                var returned = origin;
                await server.TcpConnectionFactory.Release(returned, !pool).ConfigureAwait(false);
                poolCache.Remember(returned);
                origin = null;
                if (outcome.Kind != OriginReadKind.Ready)
                {
                    await WriteStatusAsync(client.Transport, 502, cancellationToken).ConfigureAwait(false);
                    return new ExchangeStep { PoolKey = cacheKey, Result = H1FlatLoopResult.Closed };
                }

                NoteFlatExchange(server, outcome.Head.StatusCode, nameof(Abstractions.Diagnostics.ForwarderError.None),
                    accessStarted, request.PrefixLength + request.TailLength, 0, client, request.Head, destination, clientCache.ClientIp);
                var closeClient = outcome.CloseClient || request.Head.CloseAfter || client.IsWriteClosed;
                if (closeClient)
                {
                    await ShutdownClientWriteAsync(client).ConfigureAwait(false);
                }

                return new ExchangeStep
                {
                    PoolKey = cacheKey,
                    Result = closeClient ? H1FlatLoopResult.Closed : null,
                };
            }
            catch (Exception ex) when (ex is IOException or SocketException)
            {
                if (origin != null)
                {
                    await server.TcpConnectionFactory.Release(origin, true).ConfigureAwait(false);
                    origin = null;
                }

                if (!responseStarted && attempt == 0 && fromPool && request.Head.IsIdempotent)
                    continue;

                if (!responseStarted)
                    NoteFlatExchange(server, 0, nameof(Abstractions.Diagnostics.ForwarderError.Other));
                await WriteStatusAsync(client.Transport, 502, cancellationToken).ConfigureAwait(false);
                return new ExchangeStep { Result = H1FlatLoopResult.Closed };
            }
        }

        await WriteStatusAsync(client.Transport, 502, cancellationToken).ConfigureAwait(false);
        return new ExchangeStep { Result = H1FlatLoopResult.Closed };
    }

    private static bool SamePool(string? poolKey, string? poolHost, int poolPort, bool poolHttps, FlatDestination destination) =>
        poolKey != null && poolHost == destination.Host && poolPort == destination.Port && poolHttps == destination.OriginHttps;

    private static string? PoolKeyFor(ProxyServer server, ProxyEndPoint endPoint, FlatDestination destination)
    {
        if (endPoint is TransparentBaseProxyEndPoint { CachedHttp11PoolKey: { } cached } transparent
            && transparent.CachedHttp11PoolIsHttps == destination.OriginHttps
            && string.Equals(transparent.ForwardHost, destination.Host, StringComparison.OrdinalIgnoreCase))
            return cached;

        var effective = TcpConnectionFactory.GetEffectiveUpstreamProxy(destination.Upstream, destination.Host, destination.Port);
        return TcpConnectionFactory.GetConnectionCacheKey(
            destination.Host,
            destination.Port,
            destination.OriginHttps,
            SslExtensions.Http11ProtocolAsList,
            server.UpStreamEndPoint,
            effective,
            destination.ConnectHost,
            destination.ConnectPort,
            server.UpStreamEndPointIPv4,
            server.UpStreamEndPointIPv6,
            clusterKey: null);
    }

    private static async Task<(TcpServerConnection? Connection, bool FromPool)> AcquireOriginAsync(
        ProxyServer server,
        ProxyEndPoint endPoint,
        HttpClientStream client,
        FlatDestination destination,
        string? poolKey,
        bool noCache,
        LanePool poolCache,
        CancellationToken cancellationToken)
    {
        if (!noCache && TryRentLane(server, poolKey, poolCache, out var rented) && rented != null)
        {
            return (rented, true);
        }

        var dialed = await DialOriginAsync(server, endPoint, client, destination, noCache, cancellationToken)
            .ConfigureAwait(false);
        return (dialed, false);
    }

    private static async Task<TcpServerConnection?> DialOriginAsync(
        ProxyServer server,
        ProxyEndPoint endPoint,
        HttpClientStream client,
        FlatDestination destination,
        bool noCache,
        CancellationToken cancellationToken)
    {
        var stub = new CancellationTokenSource();
        var placeholder = new HttpClientStream(server, client.Connection, Stream.Null, server.BufferPool, CancellationToken.None, rentReadBuffer: false);
        var session = new SessionEventArgs(server, endPoint, placeholder, null, stub) { IsFastPath = true };
        try
        {
            return await server.TcpConnectionFactory.GetServerConnection(
                server,
                destination.Host,
                destination.Port,
                HttpHeader.Version11,
                destination.OriginHttps,
                SslExtensions.Http11ProtocolAsList,
                false,
                session,
                server.UpStreamEndPoint,
                destination.Upstream,
                noCache,
                false,
                cancellationToken,
                destination.ConnectHost,
                destination.ConnectPort,
                server.UpStreamEndPointIPv4,
                server.UpStreamEndPointIPv6).ConfigureAwait(false);
        }
        finally
        {
            session.Dispose();
            stub.Dispose();
            await placeholder.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task<CapturedRequest> ReadRequestAsync(HttpClientStream client, CancellationToken cancellationToken)
    {
        if (client.UnreadCount == 0)
        {
            var stop = await ReadTransportAsync(client, cancellationToken).ConfigureAwait(false);
            if (stop != FillStop.Data)
                return new CapturedRequest { Closed = true };
        }

        if (!HeadBoundary(client.UnreadSpan) && !await FillUntilHeadAsync(client, cancellationToken).ConfigureAwait(false))
        {
            if (client.UnreadCount == 0 || !client.HasFillRoom && !HeadBoundary(client.UnreadSpan))
            {
                await WriteStatusAsync(client.Transport, 400, cancellationToken).ConfigureAwait(false);
                return new CapturedRequest { Closed = true };
            }

            return new CapturedRequest { Handoff = true };
        }

        var head = TryScanRequestHead(client.UnreadSpan);
        if (head.Kind != H1FlatHeadKind.Ready)
            return new CapturedRequest { Handoff = head.Kind == H1FlatHeadKind.Fallback, Closed = head.Kind == H1FlatHeadKind.NeedMore };

        return new CapturedRequest { Head = head };
    }

    private readonly struct BodyBuffer
    {
        public bool Ok { get; init; }
        public int PrefixLength { get; init; }
        public byte[]? Tail { get; init; }
        public int TailLength { get; init; }
    }

    private static async ValueTask<BodyBuffer> BufferBodySlowAsync(HttpStream stream, int total, CancellationToken cancellationToken)
    {
        while (stream.UnreadCount < total && stream.HasFillRoom)
        {
            var stop = await ReadTransportAsync(stream, cancellationToken).ConfigureAwait(false);
            if (stop != FillStop.Data)
                return new BodyBuffer { PrefixLength = stream.UnreadCount };
        }

        if (stream.UnreadCount >= total)
            return new BodyBuffer { Ok = true, PrefixLength = total };

        var need = total - stream.UnreadCount;
        var tail = ArrayPool<byte>.Shared.Rent(need);
        var got = 0;
        try
        {
            while (got < need)
            {
                var read = await stream.Transport.ReadAsync(tail.AsMemory(got, need - got), cancellationToken)
                    .ConfigureAwait(false);
                if (read <= 0)
                {
                    stream.MarkTransportClosed();
                    if (got == 0)
                    {
                        ArrayPool<byte>.Shared.Return(tail);
                        return new BodyBuffer { PrefixLength = stream.UnreadCount };
                    }

                    return new BodyBuffer
                    {
                        PrefixLength = stream.UnreadCount,
                        Tail = tail,
                        TailLength = got,
                    };
                }

                got += read;
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            stream.MarkTransportClosed();
            if (got == 0)
            {
                ArrayPool<byte>.Shared.Return(tail);
                return new BodyBuffer { PrefixLength = stream.UnreadCount };
            }

            return new BodyBuffer
            {
                PrefixLength = stream.UnreadCount,
                Tail = tail,
                TailLength = got,
            };
        }

        return new BodyBuffer
        {
            Ok = true,
            PrefixLength = stream.UnreadCount,
            Tail = tail,
            TailLength = need,
        };
    }

    private static async Task<OriginOutcome> ContinueResponseAsync(
        HttpStream origin,
        Stream client,
        H1FlatResponseHead first,
        bool requestIsHead,
        CancellationToken cancellationToken,
        Http.HeaderWirePatch responsePatch = default)
    {
        Interlocked.Increment(ref Exchanges);
        var head = first;
        for (var interim = 0; interim < 8; interim++)
        {
            if (head.StatusCode == 101)
            {
                await WriteWireResponseAsync(client, origin.UnreadMemory.Slice(0, head.HeadLength), ReadOnlyMemory<byte>.Empty, cancellationToken)
                    .ConfigureAwait(false);
                origin.ConsumeUnread(head.HeadLength);
                origin.ReleaseIdleParseBuffer();
                return new OriginOutcome { Kind = OriginReadKind.Ready, Head = head, CloseClient = true };
            }

            if (head.IsInterim)
            {
                await WriteWireResponseAsync(client, origin.UnreadMemory.Slice(0, head.HeadLength), ReadOnlyMemory<byte>.Empty, cancellationToken)
                    .ConfigureAwait(false);
                origin.ConsumeUnread(head.HeadLength);
                var next = await ReadResponseHeadAsync(origin, cancellationToken).ConfigureAwait(false);
                if (next.Kind != OriginReadKind.Ready)
                    return new OriginOutcome { Kind = next.Kind };
                head = next.Head;
                continue;
            }

            var closeClient = await RelayFinalResponseAsync(origin, client, head, requestIsHead, cancellationToken, responsePatch)
                .ConfigureAwait(false);
            return new OriginOutcome { Kind = OriginReadKind.Ready, Head = head, CloseClient = closeClient || head.CloseAfter };
        }

        return new OriginOutcome { Kind = OriginReadKind.Failed };
    }

    private readonly struct HeadRead
    {
        public OriginReadKind Kind { get; init; }
        public H1FlatResponseHead Head { get; init; }
    }

    private static async Task<HeadRead> ReadResponseHeadAsync(HttpStream origin, CancellationToken cancellationToken)
    {
        if (origin.UnreadCount == 0)
        {
            var stop = await ReadTransportAsync(origin, cancellationToken).ConfigureAwait(false);
            if (stop != FillStop.Data)
                return new HeadRead { Kind = origin.UnreadCount == 0 ? OriginReadKind.Stale : OriginReadKind.Failed };
        }

        if (!HeadBoundary(origin.UnreadSpan))
        {
            var filled = await FillUntilHeadAsync(origin, cancellationToken).ConfigureAwait(false);
            if (!filled)
                return new HeadRead { Kind = origin.UnreadCount == 0 ? OriginReadKind.Stale : OriginReadKind.Failed };
        }

        var head = TryScanResponseHead(origin.UnreadSpan);
        if (head.Kind != H1FlatHeadKind.Ready)
            return new HeadRead { Kind = OriginReadKind.Failed };

        return new HeadRead { Kind = OriginReadKind.Ready, Head = head };
    }

    private static async Task<bool> RelayFinalResponseAsync(
        HttpStream origin,
        Stream client,
        H1FlatResponseHead head,
        bool requestIsHead,
        CancellationToken cancellationToken,
        Http.HeaderWirePatch responsePatch = default)
    {
        var headOnly = requestIsHead || head.StatusCode is 204 or 304 || head.ContentLength == 0;
        if (headOnly)
        {
            if (responsePatch.IsEmpty)
            {
                await WriteWireResponseAsync(client, origin.UnreadMemory.Slice(0, head.HeadLength), ReadOnlyMemory<byte>.Empty, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                await WritePatchedResponseAsync(client, origin.UnreadMemory.Slice(0, head.HeadLength), head.HeadLength, 0, responsePatch, cancellationToken)
                    .ConfigureAwait(false);
            }

            origin.ConsumeUnread(head.HeadLength);
            return false;
        }

        if (head.IsChunked)
        {
            if (!responsePatch.IsEmpty && origin.UnreadCount >= head.HeadLength)
            {
                await WritePatchedResponseAsync(client, origin.UnreadMemory.Slice(0, head.HeadLength), head.HeadLength, 0, responsePatch, cancellationToken)
                    .ConfigureAwait(false);
                origin.ConsumeUnread(head.HeadLength);
                return !await CopyChunkedAsync(origin, client, 0, cancellationToken).ConfigureAwait(false);
            }

            return !await CopyChunkedAsync(origin, client, head.HeadLength, cancellationToken).ConfigureAwait(false);
        }

        if (head.ContentLength < 0)
        {
            await CopyUntilEofAsync(origin, client, cancellationToken).ConfigureAwait(false);
            return true;
        }

        if (head.ContentLength > MaxFlatBodyBytes)
            return await StreamLargeBodyAsync(origin, client, head, cancellationToken).ConfigureAwait(false);

        var total = head.HeadLength + (int)head.ContentLength;
        var buffered = await BufferBodySlowAsync(origin, total, cancellationToken).ConfigureAwait(false);
        if (!buffered.Ok)
        {
            // Headers already arrived. Forward them and whatever body bytes did, then close.
            // A 502 here would replace the 200 the client was given.
            await WritePartialOriginAsync(origin, client, buffered, responsePatch, cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        var tail = buffered.Tail == null ? ReadOnlyMemory<byte>.Empty : buffered.Tail.AsMemory(0, buffered.TailLength);
        try
        {
            if (responsePatch.IsEmpty)
            {
                await WriteWireResponseAsync(client, origin.UnreadMemory.Slice(0, buffered.PrefixLength), tail, cancellationToken)
                    .ConfigureAwait(false);
            }
            else if (tail.IsEmpty)
            {
                await WritePatchedResponseAsync(
                    client, origin.UnreadMemory.Slice(0, buffered.PrefixLength), head.HeadLength,
                    buffered.PrefixLength - head.HeadLength, responsePatch, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var joined = ArrayPool<byte>.Shared.Rent(buffered.PrefixLength + tail.Length);
                try
                {
                    origin.UnreadSpan.Slice(0, buffered.PrefixLength).CopyTo(joined);
                    tail.Span.CopyTo(joined.AsSpan(buffered.PrefixLength));
                    await WritePatchedResponseAsync(
                        client, joined.AsMemory(0, buffered.PrefixLength + tail.Length), head.HeadLength,
                        (int)head.ContentLength, responsePatch, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(joined);
                }
            }
        }
        finally
        {
            if (buffered.Tail != null)
                ArrayPool<byte>.Shared.Return(buffered.Tail);
        }

        origin.ConsumeUnread(buffered.PrefixLength);
        return false;
    }

    private static async Task<bool> StreamLargeBodyAsync(
        HttpStream origin,
        Stream client,
        H1FlatResponseHead head,
        CancellationToken cancellationToken)
    {
        var availableBody = Math.Max(0, origin.UnreadCount - head.HeadLength);
        var prefix = (int)Math.Min(availableBody, head.ContentLength);
        var writeLen = head.HeadLength + prefix;
        await WriteWireResponseAsync(client, origin.UnreadMemory.Slice(0, writeLen), ReadOnlyMemory<byte>.Empty, cancellationToken)
            .ConfigureAwait(false);
        origin.ConsumeUnread(writeLen);
        var rest = head.ContentLength - prefix;
        if (rest > 0 && !await CopyExactAsync(origin, client, rest, cancellationToken).ConfigureAwait(false))
            return true;

        return false;
    }

    private static async Task WritePartialOriginAsync(
        HttpStream origin,
        Stream client,
        BodyBuffer buffered,
        Http.HeaderWirePatch responsePatch,
        CancellationToken cancellationToken)
    {
        _ = responsePatch;
        var prefix = Math.Clamp(buffered.PrefixLength, 0, Math.Max(origin.UnreadCount, 0));
        var tail = buffered.Tail == null || buffered.TailLength <= 0
            ? ReadOnlyMemory<byte>.Empty
            : buffered.Tail.AsMemory(0, buffered.TailLength);
        try
        {
            if (prefix > 0 || !tail.IsEmpty)
            {
                await WriteWireResponseAsync(client, origin.UnreadMemory.Slice(0, prefix), tail, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            if (prefix > 0)
                origin.ConsumeUnread(prefix);
            ReturnBodyTail(buffered.Tail);
        }
    }

    private static void ReturnBodyTail(byte[]? tail)
    {
        if (tail != null)
            ArrayPool<byte>.Shared.Return(tail);
    }

    private readonly struct StreamedExchange
    {
        public bool Failed { get; init; }
        public bool CloseClient { get; init; }
        public bool CanPool { get; init; }
        public int Status { get; init; }
    }

    private readonly struct StreamingForward
    {
        public bool Ok { get; init; }
        public int Status { get; init; }
        public bool CloseClient { get; init; }
        public bool CloseOrigin { get; init; }
    }

    /// <summary>
    /// Writes the rest of a request body while the origin response is copied back.
    /// The body pump and the response relay each own one direction of the full-duplex streams.
    /// </summary>
    private static async Task<StreamedExchange> DuplexFlatExchangeAsync(
        HttpClientStream client,
        TcpServerConnection origin,
        H1FlatRequestHead head,
        int prefix,
        int bodyLength,
        Http.HeaderWirePatch responsePatch,
        CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var body = new StreamingBody(head, prefix, bodyLength);
        var pumpTask = body.PumpAsync(client, origin.Stream.Transport, linked.Token);
        var responseTask = ForwardStreamingResponseAsync(
            origin.Stream, client.Transport, head, responsePatch, linked.Token);
        _ = pumpTask.ContinueWith(
            static (task, state) =>
            {
                var gate = (DuplexGate)state!;
                if (task.IsFaulted || task.IsCanceled || gate.Body.Failed || !gate.Body.Done)
                    CancelQuiet(gate.Linked);
            },
            new DuplexGate(body, linked),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        _ = responseTask.ContinueWith(
            static (task, gate) =>
            {
                if (task.IsFaulted || task.IsCanceled || (task.IsCompletedSuccessfully && !task.Result.Ok))
                    CancelQuiet((CancellationTokenSource)gate!);
            },
            linked,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        var forwarded = default(StreamingForward);
        try
        {
            await Task.WhenAll(pumpTask, responseTask).ConfigureAwait(false);
            forwarded = await responseTask.ConfigureAwait(false);
        }
        catch (Exception ex) when (IsStreamStop(ex))
        {
            CancelQuiet(linked);
            if (responseTask.IsCompletedSuccessfully)
                forwarded = responseTask.Result;
        }

        var bodyOk = body.Done && !body.Failed;
        var canPool = bodyOk
                      && forwarded.Ok
                      && !forwarded.CloseClient
                      && !forwarded.CloseOrigin
                      && origin.Stream.UnreadCount == 0
                      && !origin.Stream.IsClosed
                      && !origin.Stream.IsWriteClosed;
        return new StreamedExchange
        {
            Failed = !forwarded.Ok,
            CloseClient = forwarded.CloseClient || !bodyOk,
            CanPool = canPool,
            Status = forwarded.Status,
        };
    }

    private readonly struct DuplexGate
    {
        public DuplexGate(StreamingBody body, CancellationTokenSource linked)
        {
            Body = body;
            Linked = linked;
        }

        public StreamingBody Body { get; }
        public CancellationTokenSource Linked { get; }
    }

    private static void CancelQuiet(CancellationTokenSource source)
    {
        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Disposed concurrently; cancellation is already complete.
        }
    }

    /// <summary>
    /// Relays a <c>101 Switching Protocols</c> and then copies frames both ways until either peer
    /// closes. The origin socket is never pooled — a tunnelled connection has no message boundary to
    /// return to — and the client connection is closed by the caller.
    /// <para>
    /// Any bytes the origin buffered past its response head, and any request bytes still unread on the
    /// client stream, are forwarded before the raw copy starts so no frame is lost at the switch.
    /// </para>
    /// </summary>
    private static async Task RelayWebSocketTunnelAsync(
        HttpClientStream client,
        TcpServerConnection origin,
        H1FlatResponseHead response,
        Http.HeaderWirePatch responsePatch,
        int requestPrefix,
        CancellationToken cancellationToken)
    {
        client.ConsumeUnread(requestPrefix);

        ReadOnlyMemory<byte> responseHead = origin.Stream.UnreadMemory.Slice(0, response.HeadLength);
        if (responsePatch.IsEmpty)
        {
            await client.Transport.WriteAsync(responseHead, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await WritePatchedResponseAsync(client.Transport, responseHead, response.HeadLength, 0, responsePatch,
                cancellationToken).ConfigureAwait(false);
        }

        origin.Stream.ConsumeUnread(response.HeadLength);

        // Bytes the origin already sent past the 101 head belong to the tunnel.
        var originStream = origin.Stream;
        if (originStream.UnreadCount > 0)
        {
            await client.Transport.WriteAsync(originStream.UnreadMemory.Slice(0, originStream.UnreadCount), cancellationToken)
                .ConfigureAwait(false);
            originStream.ConsumeUnread(originStream.UnreadCount);
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task clientToOrigin = client.CopyToNoTapAsync(origin.Stream.Transport, linked.Token, WebSocketTunnelBytes).AsTask();
        Task originToClient = originStream.Transport.CopyToNoTapAsync(client.Transport, linked.Token, WebSocketTunnelBytes).AsTask();
        try
        {
            // Whichever direction ends first, carry EOF to the opposite peer instead of just cancelling
            // the other pump. A tunnelled peer reads raw bytes with no message boundary, so the only way
            // it can observe the close is a half-close on the socket it is reading from.
            await Task.WhenAny(clientToOrigin, originToClient).ConfigureAwait(false);

            // Always deliver a FIN to the origin first: half-closing the proxy->origin write side is safe
            // (it does not affect the origin->proxy direction) and guarantees the origin's read side
            // observes EOF even when cancellation wins the Task.WhenAny race.
            await ProxyServer.TryHalfCloseWriteAsync(origin.Stream.Transport).ConfigureAwait(false);
            if (originToClient.IsCompleted)
            {
                // Origin already finished sending: deliver its FIN to the client promptly.
                await ProxyServer.TryHalfCloseWriteAsync(client.Transport).ConfigureAwait(false);
            }

            try
            {
                // Let the other pump finish on the EOF the half-close just delivered. Awaiting both keeps
                // a transport fault observed here rather than unobserved on a returned task.
                await Task.WhenAll(clientToOrigin, originToClient)
                    .WaitAsync(TunnelDrainTimeout, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                // After the drain (or on timeout), the origin is done sending: deliver its FIN to the
                // client. Half-closing the client transport earlier would drop the origin's remaining
                // frames when the client half-closed its write side first.
                await ProxyServer.TryHalfCloseWriteAsync(client.Transport).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (IsTransportFault(ex) || ex is OperationCanceledException or TimeoutException)
        {
            // Either peer closing ends the tunnel; the caller closes the client connection next. A peer
            // that ignores the FIN reaches this through the bounded wait instead of pinning the tunnel.
        }
        finally
        {
            // Idempotent, so this runs unconditionally rather than behind a guard that the normal
            // path would leave unexercised.
            await linked.CancelAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Copy buffer for a tunnelled WebSocket. A frame is small, so 16 KiB keeps latency low.</summary>
    private const int WebSocketTunnelBytes = 16 * 1024;

    /// <summary>How long the surviving pump may run after its peer was half-closed.</summary>
    private static readonly TimeSpan TunnelDrainTimeout = TimeSpan.FromSeconds(5);

    private static bool IsStreamStop(Exception ex) =>
        ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException
            or AggregateException;

    /// <summary>Copies a request body that is still arriving, waiting on <see cref="Stream.ReadAsync"/>.</summary>
    private sealed class StreamingBody
    {
        private enum Phase : byte { Size, Payload, Delimiter, Trailers }

        private readonly bool _chunked;
        private long _remain;
        private Phase _phase;
        private int _left;

        public StreamingBody(H1FlatRequestHead head, int prefix, int bodyLength)
        {
            _chunked = head.IsChunked;
            if (_chunked)
                return;
            _remain = (long)bodyLength - (prefix - head.HeadLength);
            if (_remain <= 0)
                Done = true;
        }

        public bool Done { get; private set; }
        public bool Failed { get; private set; }

        public async Task PumpAsync(HttpStream source, Stream destination, CancellationToken cancellationToken)
        {
            try
            {
                if (_chunked)
                    await PumpChunkedAsync(source, destination, cancellationToken).ConfigureAwait(false);
                else
                    await PumpFixedAsync(source, destination, cancellationToken).ConfigureAwait(false);
                if (Done)
                    await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsTransportFault(ex))
            {
                Failed = true;
            }
        }

        private async Task PumpFixedAsync(HttpStream source, Stream destination, CancellationToken cancellationToken)
        {
            var batch = ArrayPool<byte>.Shared.Rent(StreamChunkBytes);
            try
            {
                while (!Done && _remain > 0)
                {
                    // The duplex start already consumed every byte that was buffered with the headers,
                    // so the remainder is read straight from the transport.
                    var want = (int)Math.Min(_remain, StreamChunkBytes);
                    var n = await ReadTransportIntoAsync(source, batch.AsMemory(0, want), cancellationToken).ConfigureAwait(false);
                    if (n <= 0)
                    {
                        Failed = true;
                        return;
                    }

                    await destination.WriteAsync(batch.AsMemory(0, n), cancellationToken).ConfigureAwait(false);
                    _remain -= n;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(batch);
            }

            if (_remain <= 0)
                Done = true;
        }

        private async Task PumpChunkedAsync(HttpStream source, Stream destination, CancellationToken cancellationToken)
        {
            while (!Done)
            {
                if (_phase == Phase.Size)
                {
                    var unread = source.UnreadSpan;
                    var crlf = unread.IndexOf("\r\n"u8);
                    if (crlf < 0)
                    {
                        if (unread.Length > 4096)
                        {
                            Failed = true;
                            return;
                        }

                        if (!await FillAsync(source, cancellationToken).ConfigureAwait(false))
                            return;
                        continue;
                    }

                    if (!TryChunkSize(unread.Slice(0, crlf), out var size))
                    {
                        Failed = true;
                        return;
                    }

                    if (size == 0)
                    {
                        await destination.WriteAsync(source.UnreadMemory.Slice(0, crlf + 2), cancellationToken).ConfigureAwait(false);
                        source.ConsumeUnread(crlf + 2);
                        _phase = Phase.Trailers;
                        continue;
                    }

                    var header = crlf + 2;
                    var whole = header + size + 2;
                    if (unread.Length >= whole)
                    {
                        await destination.WriteAsync(source.UnreadMemory.Slice(0, whole), cancellationToken).ConfigureAwait(false);
                        source.ConsumeUnread(whole);
                        continue;
                    }

                    if (!await WriteFramedChunkAsync(source, destination, header, size, cancellationToken).ConfigureAwait(false))
                        return;
                    continue;
                }

                if (_phase is Phase.Payload or Phase.Delimiter)
                {
                    if (!await CopyCountAsync(source, destination, cancellationToken).ConfigureAwait(false))
                        return;
                    if (_phase == Phase.Payload)
                    {
                        _phase = Phase.Delimiter;
                        _left = 2;
                        continue;
                    }

                    _phase = Phase.Size;
                    continue;
                }

                var trailer = source.UnreadSpan;
                var end = trailer.IndexOf("\r\n"u8);
                if (end < 0)
                {
                    if (trailer.Length > 65536)
                    {
                        Failed = true;
                        return;
                    }

                    if (!await FillAsync(source, cancellationToken).ConfigureAwait(false))
                        return;
                    continue;
                }

                await destination.WriteAsync(source.UnreadMemory.Slice(0, end + 2), cancellationToken).ConfigureAwait(false);
                source.ConsumeUnread(end + 2);
                if (end == 0)
                    Done = true;
            }
        }

        private async Task<bool> WriteFramedChunkAsync(
            HttpStream source, Stream destination, int header, int size, CancellationToken cancellationToken)
        {
            var whole = header + size + 2;
            var framed = ArrayPool<byte>.Shared.Rent(whole);
            try
            {
                source.UnreadSpan.Slice(0, header).CopyTo(framed);
                source.ConsumeUnread(header);
                var filled = header;
                var left = size;
                while (left > 0)
                {
                    if (source.UnreadCount == 0 && !await FillAsync(source, cancellationToken).ConfigureAwait(false))
                        return false;
                    var take = Math.Min(left, source.UnreadCount);
                    if (take <= 0)
                    {
                        Failed = true;
                        return false;
                    }

                    source.UnreadSpan.Slice(0, take).CopyTo(framed.AsSpan(filled));
                    source.ConsumeUnread(take);
                    filled += take;
                    left -= take;
                }

                var delim = 0;
                while (delim < 2)
                {
                    if (source.UnreadCount == 0 && !await FillAsync(source, cancellationToken).ConfigureAwait(false))
                        return false;
                    var take = Math.Min(2 - delim, source.UnreadCount);
                    if (take <= 0)
                    {
                        Failed = true;
                        return false;
                    }

                    source.UnreadSpan.Slice(0, take).CopyTo(framed.AsSpan(filled));
                    source.ConsumeUnread(take);
                    filled += take;
                    delim += take;
                }

                await destination.WriteAsync(framed.AsMemory(0, filled), cancellationToken).ConfigureAwait(false);
                return true;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(framed);
            }
        }

        private async Task<bool> CopyCountAsync(
            HttpStream source, Stream destination, CancellationToken cancellationToken)
        {
            while (_left > 0)
            {
                if (source.UnreadCount == 0 && !await FillAsync(source, cancellationToken).ConfigureAwait(false))
                    return false;
                var take = Math.Min(_left, source.UnreadCount);
                if (take <= 0)
                {
                    Failed = true;
                    return false;
                }

                await destination.WriteAsync(source.UnreadMemory.Slice(0, take), cancellationToken).ConfigureAwait(false);
                source.ConsumeUnread(take);
                _left -= take;
            }

            return true;
        }

        private async Task<bool> FillAsync(HttpStream source, CancellationToken cancellationToken)
        {
            if (await ReadTransportAsync(source, cancellationToken).ConfigureAwait(false) != FillStop.Data)
            {
                Failed = true;
                return false;
            }

            return true;
        }
    }

    private static async Task<StreamingForward> ForwardStreamingResponseAsync(
        HttpStream origin,
        Stream client,
        H1FlatRequestHead request,
        Http.HeaderWirePatch responsePatch,
        CancellationToken cancellationToken)
    {
        var read = await ReadResponseHeadAsync(origin, cancellationToken).ConfigureAwait(false);
        if (read.Kind != OriginReadKind.Ready)
            return default;

        var outcome = await ContinueResponseAsync(
            origin, client, read.Head, request.IsHead, cancellationToken, responsePatch).ConfigureAwait(false);
        if (outcome.Kind != OriginReadKind.Ready)
            return default;

        await client.FlushAsync(cancellationToken).ConfigureAwait(false);
        return new StreamingForward
        {
            Ok = true,
            Status = outcome.Head.StatusCode,
            CloseClient = outcome.CloseClient,
            CloseOrigin = outcome.Head.CloseAfter,
        };
    }

    private static async Task<bool> CopyChunkedAsync(
        HttpStream source, Stream destination, int headLength, CancellationToken cancellationToken)
    {
        if (source.UnreadCount < headLength)
            return false;

        await destination.WriteAsync(source.UnreadMemory.Slice(0, headLength), cancellationToken).ConfigureAwait(false);
        source.ConsumeUnread(headLength);
        while (true)
        {
            var size = await TakeChunkSizeAsync(source, destination, cancellationToken).ConfigureAwait(false);
            if (size < 0)
                return false;
            if (size == 0)
                return await CopyTrailersAsync(source, destination, cancellationToken).ConfigureAwait(false);
            if (!await CopyExactAsync(source, destination, size, cancellationToken).ConfigureAwait(false))
                return false;
            if (!await CopyExactAsync(source, destination, 2, cancellationToken).ConfigureAwait(false))
                return false;
        }
    }

    private static async Task<int> TakeChunkSizeAsync(
        HttpStream source, Stream destination, CancellationToken cancellationToken)
    {
        while (true)
        {
            var unread = source.UnreadSpan;
            var crlf = unread.IndexOf("\r\n"u8);
            if (crlf >= 0)
            {
                if (!TryChunkSize(unread.Slice(0, crlf), out var size))
                    return -1;
                await destination.WriteAsync(source.UnreadMemory.Slice(0, crlf + 2), cancellationToken).ConfigureAwait(false);
                source.ConsumeUnread(crlf + 2);
                return size;
            }

            if (unread.Length > 4096)
                return -1;
            if (await ReadTransportAsync(source, cancellationToken).ConfigureAwait(false) != FillStop.Data)
                return -1;
        }
    }

    private static bool TryChunkSize(ReadOnlySpan<byte> line, out int size)
    {
        size = 0;
        if (line.IsEmpty)
            return false;

        var hex = line;
        var semi = line.IndexOf((byte)';');
        if (semi >= 0)
            hex = line.Slice(0, semi);
        hex = TrimAscii(hex);
        if (hex.IsEmpty)
            return false;

        var acc = 0;
        for (var i = 0; i < hex.Length; i++)
        {
            var b = hex[i];
            int digit;
            if ((uint)(b - (byte)'0') <= 9)
                digit = b - (byte)'0';
            else if ((uint)(b - (byte)'a') <= 5)
                digit = b - (byte)'a' + 10;
            else if ((uint)(b - (byte)'A') <= 5)
                digit = b - (byte)'A' + 10;
            else
                return false;
            acc = (acc << 4) + digit;
            if (acc < 0)
                return false;
        }

        size = acc;
        return true;
    }

    private static ReadOnlySpan<byte> TrimAscii(ReadOnlySpan<byte> value)
    {
        var start = 0;
        var end = value.Length;
        while (start < end && (value[start] == (byte)' ' || value[start] == (byte)'\t'))
            start++;
        while (end > start && (value[end - 1] == (byte)' ' || value[end - 1] == (byte)'\t'))
            end--;
        return value.Slice(start, end - start);
    }

    private static async Task<bool> CopyTrailersAsync(
        HttpStream source, Stream destination, CancellationToken cancellationToken)
    {
        while (true)
        {
            var unread = source.UnreadSpan;
            var crlf = unread.IndexOf("\r\n"u8);
            if (crlf >= 0)
            {
                await destination.WriteAsync(source.UnreadMemory.Slice(0, crlf + 2), cancellationToken).ConfigureAwait(false);
                source.ConsumeUnread(crlf + 2);
                if (crlf == 0)
                    return true;
                continue;
            }

            if (unread.Length > 65536)
                return false;
            if (await ReadTransportAsync(source, cancellationToken).ConfigureAwait(false) != FillStop.Data)
                return false;
        }
    }

    private static async Task<bool> CopyExactAsync(
        HttpStream source, Stream destination, long count, CancellationToken cancellationToken)
    {
        if (count > 8192)
            return await CopyExactLargeAsync(source, destination, count, cancellationToken).ConfigureAwait(false);

        while (count > 0)
        {
            if (source.UnreadCount == 0 && await ReadTransportAsync(source, cancellationToken).ConfigureAwait(false) != FillStop.Data)
                return false;

            var take = (int)Math.Min(count, source.UnreadCount);
            if (take <= 0)
                return false;
            await destination.WriteAsync(source.UnreadMemory.Slice(0, take), cancellationToken).ConfigureAwait(false);
            source.ConsumeUnread(take);
            count -= take;
        }

        return true;
    }

    private static async Task<bool> CopyExactLargeAsync(
        HttpStream source, Stream destination, long count, CancellationToken cancellationToken)
    {
        // One chunk is four TLS 1.3 records, so a socket stream seals them into a single send.
        var chunk = StreamChunkBytes;
        var batch = ArrayPool<byte>.Shared.Rent(chunk);
        try
        {
            while (count > 0)
            {
                var want = (int)Math.Min(count, chunk);
                var filled = 0;
                if (source.UnreadCount > 0)
                {
                    var take = Math.Min(want, source.UnreadCount);
                    source.UnreadSpan.Slice(0, take).CopyTo(batch);
                    source.ConsumeUnread(take);
                    filled = take;
                }

                while (filled < want)
                {
                    var n = await ReadTransportIntoAsync(source, batch.AsMemory(filled, want - filled), cancellationToken)
                        .ConfigureAwait(false);
                    if (n <= 0)
                        break;
                    filled += n;
                }

                if (filled == 0)
                    return false;

                await destination.WriteAsync(batch.AsMemory(0, filled), cancellationToken).ConfigureAwait(false);
                count -= filled;
                if (filled < want)
                    return false;
            }

            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(batch);
        }
    }

    private static async Task CopyUntilEofAsync(HttpStream source, Stream destination, CancellationToken cancellationToken)
    {
        while (true)
        {
            if (source.UnreadCount > 0)
            {
                var count = source.UnreadCount;
                await destination.WriteAsync(source.UnreadMemory.Slice(0, count), cancellationToken).ConfigureAwait(false);
                source.ConsumeUnread(count);
                continue;
            }

            if (await ReadTransportAsync(source, cancellationToken).ConfigureAwait(false) != FillStop.Data)
                return;
        }
    }

    private static async ValueTask<bool> FillUntilHeadAsync(HttpStream stream, CancellationToken cancellationToken)
    {
        while (!HeadBoundary(stream.UnreadSpan))
        {
            if (await ReadTransportAsync(stream, cancellationToken).ConfigureAwait(false) != FillStop.Data)
                return false;
        }

        return true;
    }

    private static bool HeadBoundary(ReadOnlySpan<byte> data) =>
        data.IndexOf("\r\n\r\n"u8) >= 0 || ContainsBareLf(data);

    private static async ValueTask<FillStop> ReadTransportAsync(HttpStream stream, CancellationToken cancellationToken)
    {
        if (stream.HasPendingHeaders)
            await stream.FlushHeldHeadersAsync(cancellationToken).ConfigureAwait(false);

        if (!stream.TryPrepareFill(out var memory))
            return FillStop.Full;

        try
        {
            var read = await stream.Transport.ReadAsync(memory, cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                stream.MarkTransportClosed();
                return FillStop.Eof;
            }

            stream.CommitDirectFill(read);
            return FillStop.Data;
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            stream.MarkTransportClosed();
            return FillStop.Fault;
        }
    }

    /// <summary>
    /// Reads straight from the transport into <paramref name="destination"/> once the stream buffer is empty.
    /// A streaming body is read straight into the TLS batch chunk, not the 8 KiB stream buffer.
    /// </summary>
    private static async ValueTask<int> ReadTransportIntoAsync(
        HttpStream stream, Memory<byte> destination, CancellationToken cancellationToken)
    {
        if (stream.HasPendingHeaders)
            await stream.FlushHeldHeadersAsync(cancellationToken).ConfigureAwait(false);
        if (destination.Length == 0)
            return 0;

        try
        {
            var read = await stream.Transport.ReadAsync(destination, cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                stream.MarkTransportClosed();
                return 0;
            }

            return read;
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            stream.MarkTransportClosed();
            return 0;
        }
    }

    private static readonly byte[] Status400 =
        "HTTP/1.1 400 Bad Request\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"u8.ToArray();

    private static readonly byte[] Status431 =
        "HTTP/1.1 431 Request Header Fields Too Large\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"u8.ToArray();

    private static readonly byte[] Status503 =
        "HTTP/1.1 503 Service Unavailable\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"u8.ToArray();

    private static readonly byte[] Status504 =
        "HTTP/1.1 504 Gateway Timeout\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"u8.ToArray();

    private static readonly byte[] Status502 = BuildPlainStatus(
        "HTTP/1.1 502 Bad Gateway",
        "502 Bad Gateway: the origin could not be reached.");

    internal static bool IsOriginDialFault(Exception ex) =>
        ex is IOException or SocketException or AuthenticationException or RetryableServerConnectionException;

    private static bool EnforceHeaderCount(ProxyServer server, int count, bool isRequest)
    {
        var mode = server.PolicyModes[PolicyFamily.HeaderLimits];
        var limit = server.ResourceLimits.MaxHeaderCount;
        if (mode == PolicyMode.Disabled || (uint)count <= (uint)limit)
            return false;

        var status = isRequest ? "431" : "502";
        if (mode == PolicyMode.Observe)
            status = "passed";
        ProxyLog.LimitExceeded(
            server.Logger,
            LimitId.HeaderCount,
            mode,
            count,
            limit,
            status);
        return mode == PolicyMode.Enforce;
    }

    private static CancellationTokenSource? BeginResponseHeaderTimeout(ProxyServer server, CancellationToken cancellationToken)
    {
        if (server.ResponseHeaderTimeoutSeconds <= 0)
            return null;

        var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(server.ResponseHeaderTimeoutSeconds));
        return timeout;
    }

    private static bool HeaderTimeoutFired(CancellationTokenSource? timeout, CancellationToken caller) =>
        timeout != null && timeout.IsCancellationRequested && !caller.IsCancellationRequested;

    private static ProxyTimeoutException HeaderTimeoutException(ProxyServer server, Exception inner)
    {
        var limit = TimeSpan.FromSeconds(Math.Max(1, server.ResponseHeaderTimeoutSeconds));
        return new ProxyTimeoutException("Proxy responseheader timeout elapsed.", ProxyTimeoutKind.ResponseHeader, inner)
        {
            ConfiguredTimeout = limit,
            ObservedElapsed = limit,
        };
    }

    private static async Task FailDeadlineAsync(
        ProxyServer server, HttpClientStream client, ProxyTimeoutException ex, CancellationToken cancellationToken)
    {
        var limitId = ex.Kind == ProxyTimeoutKind.Connect ? LimitId.TimeoutConnect : LimitId.TimeoutResponseHeader;
        ProxyLog.LimitExceeded(
            server.Logger,
            limitId,
            PolicyMode.Enforce,
            (long)(ex.ObservedElapsed?.TotalMilliseconds ?? 0),
            ProxyServer.FormatConfiguredLimit(ex),
            "504");
        await WriteStatusAsync(client.Transport, 504, cancellationToken).ConfigureAwait(false);
        NoteFlatExchange(server, 504, nameof(Abstractions.Diagnostics.ForwarderError.RequestTimedOut));
    }

    private static byte[] BuildPlainStatus(string statusLine, string body)
    {
        var payload = Encoding.ASCII.GetBytes(body);
        var head = Encoding.ASCII.GetBytes(
            statusLine + "\r\nConnection: close\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: " +
            payload.Length.ToString(CultureInfo.InvariantCulture) + "\r\n\r\n");
        var all = new byte[head.Length + payload.Length];
        Buffer.BlockCopy(head, 0, all, 0, head.Length);
        Buffer.BlockCopy(payload, 0, all, head.Length, payload.Length);
        return all;
    }

    private static async ValueTask WriteStatusAsync(Stream destination, int status, CancellationToken cancellationToken)
    {
        ReadOnlyMemory<byte> bytes = status switch
        {
            400 => Status400,
            431 => Status431,
            503 => Status503,
            504 => Status504,
            _ => Status502,
        };
        try
        {
            await destination.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            // The client is already gone.
        }
    }

    private static void NoteHandoff() => Interlocked.Increment(ref Handoffs);

    private static void NoteFlatExchange(ProxyServer server, int status, string error) =>
        NoteFlatExchange(server, status, error, 0, 0, 0, null, default, default);

    private static void NoteFlatExchange(
        ProxyServer server,
        int status,
        string error,
        long startedTimestamp,
        long bytesIn,
        long bytesOut,
        HttpClientStream? client,
        in H1FlatRequestHead head,
        in FlatDestination destination,
        string? clientIp = null)
    {
        if (ProxyMetrics.RequestMetricsEnabled)
        {
            ProxyMetrics.AddActiveRequest(1);
            ProxyMetrics.AddActiveRequest(-1);
            var routes = server.ReverseProxy?.Routes;
            var route = routes is { Count: > 0 } ? routes[0] : null;
            ProxyMetrics.RecordRequest(new ProxyMetrics.RequestSample
            {
                Route = destination.RouteId ?? route?.Id ?? "_none",
                Cluster = destination.ClusterId ?? route?.ClusterId ?? "_none",
                Status = status,
                Protocol = "h1",
                Error = error,
                DurationSeconds = startedTimestamp == 0
                    ? 1d / Stopwatch.Frequency
                    : (Stopwatch.GetTimestamp() - startedTimestamp) / (double)Stopwatch.Frequency,
                BytesIn = bytesIn,
                BytesOut = bytesOut,
            });
        }

        var sink = server.LiteAccessLogSink;
        if (sink == null || client == null)
            return;

        var message = client.UnreadSpan;
        var method = head.MethodLength > 0 && head.MethodOffset + head.MethodLength <= message.Length
            ? MethodToken(message.Slice(head.MethodOffset, head.MethodLength))
            : string.Empty;
        var target = head.TargetLength > 0 && head.TargetOffset + head.TargetLength <= message.Length
            ? Encoding.ASCII.GetString(message.Slice(head.TargetOffset, head.TargetLength))
            : "/";
        var elapsed = startedTimestamp == 0
            ? 0d
            : (Stopwatch.GetTimestamp() - startedTimestamp) * 1000d / Stopwatch.Frequency;
        sink.Record(new LiteAccessLogRecord(
            DateTimeOffset.UtcNow,
            method,
            target,
            "HTTP/1.1",
            status,
            elapsed,
            bytesIn,
            bytesOut,
            clientIp,
            destination.RouteId,
            destination.ClusterId,
            destination.DestinationId,
            error == nameof(Abstractions.Diagnostics.ForwarderError.None) ? null : error,
            null,
            null));
    }

    private static async ValueTask WritePatchedResponseAsync(
        Stream client,
        ReadOnlyMemory<byte> message,
        int headLength,
        int bodyLength,
        Http.HeaderWirePatch patch,
        CancellationToken cancellationToken)
    {
        var need = message.Length + patch.EstimateExtra() + 32;
        var rented = ArrayPool<byte>.Shared.Rent(Math.Max(need, 64));
        try
        {
            if (!TrySpliceResponse(rented, message.Span, headLength, bodyLength, patch, out var written))
            {
                await client.WriteAsync(message, cancellationToken).ConfigureAwait(false);
                return;
            }

            await client.WriteAsync(rented.AsMemory(0, written), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static bool TryBindDynamic(
        ProxyServer server,
        TransparentBaseProxyEndPoint endPoint,
        HttpClientStream client,
        ref TransparentLane lane,
        ref FlatDestination hop,
        ref TcpServerConnection? origin,
        ref string? poolKey,
        in H1FlatRequestHead head,
        FlatClientCache clientCache,
        out Http.HeaderWirePatch requestPatch,
        out Http.HeaderWirePatch responsePatch)
    {
        requestPatch = default;
        responsePatch = default;
        if (!Routing.ReverseProxyFastPath.TryGetFlatCluster(server.ReverseProxy, out var route, out var cluster))
            return false;

        var snapshot = server.ReverseProxy!.ClusterManager!.Snapshot;
        Abstractions.Clusters.DestinationConfig? picked;
        if (!lane.SelectEachRequest)
        {
            picked = cluster.Destinations[0];
        }
        else
        {
            Func<string, long>? active = server.ReverseProxy.LoadBalancer is Clusters.LoadBalancer balancer
                ? balancer.Health.GetActiveRequests
                : null;
            picked = Routing.ReverseProxyFastPath.SelectFlatDestination(
                cluster, snapshot, active, ref endPoint.FlatRoundRobin);
        }

        if (picked == null)
            return false;

        var https = picked.UseHttps && !endPoint.ForwardCleartext;
        var port = picked.Port;
        if (port == 0)
            port = https ? 443 : 80;
        if (origin != null && (!string.Equals(hop.Host, picked.Address, StringComparison.OrdinalIgnoreCase) ||
                                hop.Port != port || hop.OriginHttps != https))
        {
            _ = server.TcpConnectionFactory.Release(origin, !StickyReusable(origin, server.ConnectionTimeOutSeconds));
            origin = null;
            poolKey = null;
        }

        IExternalProxy? upstream;
        if (lane.ClusterSuppliesHost)
        {
            upstream = https ? server.UpStreamHttpsProxy : server.UpStreamHttpProxy;
        }
        else
        {
            upstream = hop.Upstream;
        }
        hop = new FlatDestination
        {
            Host = picked.Address,
            Port = port,
            OriginHttps = https,
            ConnectHost = picked.Address,
            ConnectPort = port,
            Upstream = upstream,
            Rewrite = hop.Rewrite,
            RouteId = route.Id,
            ClusterId = cluster.Id,
            DestinationId = picked.Id,
            UseDestinationHost = picked.UseDestinationHost && !https,
        };
        poolKey ??= PoolKeyFor(server, endPoint, hop);
        var hostHeader = hop.UseDestinationHost ? HttpHostHeader.Format(picked.Address, port) : null;
        var address = client.Connection.RemoteEndPoint is IPEndPoint remote ? remote.Address : null;
        BindClientHost(clientCache, server.ForwardedHeaders, route.Transforms, client.UnreadSpan, head, out var hostText, out var hostKnown);
        Routing.FlatWirePlan.Build(
            route.Transforms,
            server.ForwardedHeaders,
            client.UnreadSpan,
            head,
            hostHeader,
            hop.UseDestinationHost,
            address,
            endPoint.DecryptSsl,
            ref requestPatch,
            ref responsePatch,
            clientCache.ClientIp,
            clientCache.TrustKnown ? clientCache.ClientTrusted : null,
            hostText,
            hostKnown);
        return true;
    }

    internal static string MethodToken(ReadOnlySpan<byte> method)
    {
        if (method.SequenceEqual("GET"u8)) return "GET";
        if (method.SequenceEqual("POST"u8)) return "POST";
        if (method.SequenceEqual("HEAD"u8)) return "HEAD";
        if (method.SequenceEqual("PUT"u8)) return "PUT";
        if (method.SequenceEqual("DELETE"u8)) return "DELETE";
        if (method.SequenceEqual("OPTIONS"u8)) return "OPTIONS";
        return method.IsEmpty ? string.Empty : Encoding.ASCII.GetString(method);
    }

    internal static bool NeedsClientHost(ForwardedHeadersConfig? forwarded, IReadOnlyList<TransformConfig>? transforms)
    {
        if (forwarded is not null && forwarded.XForwardedHost != ForwardedHeaderAction.Off)
            return true;
        if (transforms is not { Count: > 0 })
            return false;
        for (var i = 0; i < transforms.Count; i++)
        {
            if (transforms[i].Kind == TransformKinds.RequestHeaderOriginalHost)
                return true;
        }

        return false;
    }

    internal static void BindClientHost(
        FlatClientCache cache,
        ForwardedHeadersConfig? forwarded,
        IReadOnlyList<TransformConfig>? transforms,
        ReadOnlySpan<byte> message,
        in H1FlatRequestHead head,
        out string? hostText,
        out bool hostKnown)
    {
        hostText = null;
        hostKnown = false;
        if (!NeedsClientHost(forwarded, transforms))
            return;

        hostKnown = true;
        if (head.HostValueLength <= 0 || head.HostValueOffset < 0)
            return;

        var offset = head.HostValueOffset;
        var length = head.HostValueLength;
        if ((uint)offset > (uint)message.Length || offset + length > message.Length)
            return;

        hostText = cache.RememberHost(message.Slice(offset, length));
    }

    internal sealed class FlatClientCache
    {
        public string? ClientIp { get; private set; }
        public bool ClientTrusted { get; private set; }
        public bool TrustKnown { get; private set; }
        private string? _host;
        private byte[]? _hostBytes;
        private int _hostLength;

        internal static FlatClientCache Capture(ProxyServer server, HttpClientStream client)
        {
            var cache = new FlatClientCache();
            if (client.Connection.RemoteEndPoint is not IPEndPoint remote) return cache;

            var address = remote.Address;
            cache.ClientIp = address.IsIPv4MappedToIPv6 ? address.MapToIPv4().ToString() : address.ToString();
            if (server.ForwardedHeaders is { } forwarded && FlatWirePlan.ForwardedIsActive(forwarded))
            {
                cache.ClientTrusted = ForwardedHeadersApplier.IsTrusted(address, forwarded.TrustedProxies);
                cache.TrustKnown = true;
            }

            return cache;
        }

        internal string? RememberHost(ReadOnlySpan<byte> value)
        {
            if (value.IsEmpty)
                return null;
            if (_host != null && _hostLength == value.Length && _hostBytes.AsSpan(0, _hostLength).SequenceEqual(value))
                return _host;

            _host = Encoding.Latin1.GetString(value);
            if (_hostBytes == null || _hostBytes.Length < value.Length)
                _hostBytes = new byte[Math.Max(value.Length, 128)];
            value.CopyTo(_hostBytes);
            _hostLength = value.Length;
            return _host;
        }
    }

    private static bool BlockedByServerPolicy(ProxyServer server, ProxyEndPoint endPoint, UpstreamHttpProtocol? upstreamProtocol)
    {
        if (server.NeedsHttpInterception(endPoint))
            return true;
        if (server.Enable100ContinueBehaviour || server.EnableWinAuth || server.GetCustomUpStreamProxyFunc != null)
            return true;
        if (server.CompressionPolicy != null || server.RequestDecompressionPolicy != null || server.ResponseHeaderContributor != null)
            return true;
        if (upstreamProtocol is UpstreamHttpProtocol.Http2 or UpstreamHttpProtocol.Http3)
            return true;

        var reverse = server.ReverseProxy;
        if (reverse == null)
            return false;
        if (reverse.HasSessionOnlyMiddleware || reverse.HasScriptHooks)
            return true;
        if (reverse.Middleware is { Count: > 0 } || reverse.GlobalMiddleware is { Count: > 0 })
            return true;
        if (RoutePolicies.RequiresSessionPath(reverse))
            return true;
        return reverse.Policies is { Count: > 0 }
               && (RoutePolicies.HoldsConnectionSlot(reverse) || RoutePolicies.AnyRouteUsesPolicies(reverse));
    }

    /// <summary>
    ///     True when a routed listener has at least one relayable route configuration and no route the inline
    ///     matcher cannot evaluate. A flat, unconstrained single route keeps the unrestricted lane; a static
    ///     host/prefix table is admitted only when it yields an eligible route, no unmatchable route, and a
    ///     reproducible inline lane. Everything else stays on the session path.
    /// </summary>
    private static bool RouteConfigIsRelayable(ProxyServer server, ProxyEndPoint endPoint)
    {
        if (Routing.ReverseProxyFastPath.IsFlatDispatchable(server.ReverseProxy))
            return FlatDestinationsHealthy(server);

        if (endPoint is not TransparentBaseProxyEndPoint transparent
            || transparent.ForwardHost is not { Length: > 0 })
            return false;

        var table = InlineRouteTable.For(server, transparent);
        if (table is not { HasEligibleRoute: true, HasUnmatchableRoute: false })
            return false;

        return TryGetInlineRelayLane(server, transparent, out _, allowOriginTls: !transparent.ForwardCleartext);
    }

    private static bool FlatDestinationsHealthy(ProxyServer server)
    {
        if (!Routing.ReverseProxyFastPath.TryGetFlatCluster(server.ReverseProxy, out _, out var cluster))
            return false;

        var snapshot = server.ReverseProxy?.ClusterManager?.Snapshot;
        if (snapshot is null)
            return false;

        var destinations = cluster.Destinations;
        for (var i = 0; i < destinations.Count; i++)
        {
            if (snapshot.DestinationStates.TryGetValue(destinations[i].Id, out var state)
                && state != Abstractions.Clusters.DestinationState.Healthy)
            {
                return false;
            }
        }

        return destinations.Count > 0;
    }

    private static bool ForwardTargetIsStable(ProxyServer server, TransparentBaseProxyEndPoint transparent)
    {
        if (server.ReverseProxy?.Routes is not { Count: > 0 })
            return true;

        var routeTable = InlineRouteTable.For(server, transparent);
        return routeTable is not null && routeTable.HasEligibleRoute && !routeTable.HasUnmatchableRoute;
    }

    private static H1FlatModeKind ResolveMode(ProxyEndPoint endPoint, ConnectRequest? connectRequest, bool originIsHttps)
    {
        if (connectRequest != null)
            return H1FlatModeKind.Tunnel;
        if (endPoint is ExplicitProxyEndPoint)
            return H1FlatModeKind.Explicit;
        _ = originIsHttps;
        return H1FlatModeKind.Transparent;
    }

    private static FlatDestination ResolveDestination(
        ProxyServer server,
        ProxyEndPoint endPoint,
        H1FlatModeKind mode,
        ConnectRequest? connectRequest,
        bool originIsHttps,
        ReadOnlySpan<byte> message,
        H1FlatRequestHead head)
    {
        _ = originIsHttps;
        if (message.Slice(head.TargetOffset, head.TargetLength).SequenceEqual("*"u8))
            return new FlatDestination { Handoff = true };

        if (TryFlatClusterDestination(server, endPoint, mode, message, head, out var clustered))
            return clustered;

        return mode switch
        {
            H1FlatModeKind.Explicit => ResolveExplicit(server, message, head),
            H1FlatModeKind.Tunnel => ResolveTunnel(server, connectRequest, head),
            _ => new FlatDestination { Handoff = true },
        };
    }

    private static FlatDestination ResolveTunnel(ProxyServer server, ConnectRequest? connectRequest, H1FlatRequestHead head)
    {
        if (connectRequest == null)
            return new FlatDestination { Handoff = true };

        var (host, port) = connectRequest.GetOriginHostPort(443);
        if (host.Length == 0 || port <= 0)
            return new FlatDestination { Handoff = true };

        var https = connectRequest.IsHttps;
        var rewrite = BaseRewrite(server, head, H1FlatModeKind.Tunnel);
        return new FlatDestination
        {
            Host = host,
            Port = port,
            OriginHttps = https,
            Upstream = https ? server.UpStreamHttpsProxy : server.UpStreamHttpProxy,
            Rewrite = rewrite,
        };
    }

    private static FlatDestination ResolveExplicit(ProxyServer server, ReadOnlySpan<byte> message, H1FlatRequestHead head)
    {
        var target = message.Slice(head.TargetOffset, head.TargetLength);
        if (!TryExplicitHost(message, head, target, out var host, out var port))
            return new FlatDestination { Handoff = true };

        var rewrite = BaseRewrite(server, head, H1FlatModeKind.Explicit);
        rewrite.StripProxyHeaders = true;
        var upstream = server.UpStreamHttpProxy;

        // Explicit plain HTTP is always a cleartext leg, and this destination is only known now.
        if (CleartextLegBehindAuthenticatingHop(upstream, host, port))
            return new FlatDestination { Handoff = true };

        ApplyUpstreamForm(upstream, host, port, false, message, head, ref rewrite);
        if (rewrite.AbsolutePrefix == null)
            rewrite.ToOriginForm = true;

        return new FlatDestination
        {
            Host = host,
            Port = port,
            OriginHttps = false,
            Upstream = upstream,
            Rewrite = rewrite,
        };
    }

    private static bool TryExplicitHost(ReadOnlySpan<byte> message, H1FlatRequestHead head, ReadOnlySpan<byte> target, out string host, out int port)
    {
        host = string.Empty;
        port = 80;
        if (IsAbsoluteHttp(target))
            return TrySplitAbsolute(target, out host, out port);

        if (target.Length == 0 || target[0] != (byte)'/' || head.HostValueOffset < 0)
            return false;

        var text = Encoding.ASCII.GetString(message.Slice(head.HostValueOffset, head.HostValueLength));
        return AuthorityParser.TryParse(text, 80, out host, out port) && host.Length > 0;
    }

    private static bool TrySplitAbsolute(ReadOnlySpan<byte> target, out string host, out int port)
    {
        host = string.Empty;
        port = 80;
        var rest = target.Slice(7);
        var slash = rest.IndexOf((byte)'/');
        var authority = slash < 0 ? rest : rest.Slice(0, slash);
        if (authority.IsEmpty)
            return false;

        var text = Encoding.ASCII.GetString(authority);
        return AuthorityParser.TryParse(text, 80, out host, out port) && host.Length > 0;
    }

    internal static H1FlatRewrite BaseRewrite(ProxyServer server, H1FlatRequestHead head, H1FlatModeKind mode)
    {
        var rewrite = new H1FlatRewrite();
        if (mode == H1FlatModeKind.Transparent && !head.IsWebSocketUpgrade)
        {
            // A WebSocket upgrade must reach the origin with its own handshake fields intact: stripping
            // `Connection` or the hop-by-hop `Upgrade` token would turn it into an ordinary GET.
            rewrite.StripConnection = head.HasConnection && !(head.IsHttp10 && head.ConnectionKeepAlive);
            rewrite.StripHopByHop = rewrite.StripConnection;
        }

        // An HTTP/1.0 client must not force a fresh origin connection per request when the policy says
        // the origin declaration is HTTP/1.1: the client still gets its own version and close
        // semantics, while the origin connection stays persistent and poolable. A WebSocket upgrade
        // already declares HTTP/1.1 by definition, so it is never rewritten.
        if (server.OriginHttpVersionPolicy == OriginHttpVersionPolicy.NormalizeToHttp11 && head.IsHttp10
            && !head.IsWebSocketUpgrade)
        {
            rewrite.ForceHttp11 = true;
            rewrite.AddKeepAlive = !head.HasConnection;
        }

        return rewrite;
    }

    private static void ApplyUpstreamForm(
        IExternalProxy? upstream,
        string host,
        int port,
        bool originHttps,
        ReadOnlySpan<byte> message,
        H1FlatRequestHead head,
        ref H1FlatRewrite rewrite)
    {
        var effective = TcpConnectionFactory.GetEffectiveUpstreamProxy(upstream, host, port);
        if (originHttps || effective is not { ProxyType: ExternalProxyType.Http })
            return;

        var target = message.Slice(head.TargetOffset, head.TargetLength);
        if (!IsAbsoluteHttp(target))
            rewrite.AbsolutePrefix = "http://" + HttpHostHeader.Format(host, port);

        rewrite.StripProxyHeaders = true;
        if (effective.UseDefaultCredentials || string.IsNullOrEmpty(effective.UserName) || effective.Password == null)
            return;

        var token = Convert.ToBase64String(Encoding.UTF8.GetBytes(effective.UserName + ":" + effective.Password));
        rewrite.ProxyAuthorizationValue = "Basic " + token;
    }
}
