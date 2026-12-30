using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Exceptions;
using Titanium.Web.Proxy.Extensions;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Logging;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Options;
using Titanium.Web.Proxy.Network.Tcp;
using Titanium.Web.Proxy.StreamExtended.Network;
using SslExtensions = Titanium.Web.Proxy.Extensions.SslExtensions;

namespace Titanium.Web.Proxy;

/// <summary>
///     Translates an h2 client connection onto an HTTP/1.1-only origin (<see cref="UpstreamHttpProtocol.Http11" />
///     with <c>AllowHttpProtocolTranslation</c> enabled - see <see cref="ResolveHttp2ForClientAsync" />), one h2
///     stream at a time.
/// </summary>
/// <remarks>
///     Rather than duplicating <see cref="Http2Helper" />'s frame parsing/HPACK/flow-control machinery, this
///     drives the very same <see cref="Http2Helper.SendHttp2" /> relay used for a real h2-to-h2/h2-to-origin-h2
///     connection, but with a <see cref="NullOriginStream" /> standing in for "the server" - every request is
///     instead answered independently by <see cref="RunHttp2ToHttp11BridgeRoundTripAsync" />, which is what
///     gives every h2 stream its own, independently managed HTTP/1.1 origin connection/round trip rather than
///     coupling them to a single shared upstream connection (which would not be possible anyway: HTTP/1.1
///     connections are not multiplexed).
///     <para>
///         Known simplifications versus the full HTTP/1.1 request/response pipeline (the private
///         <c>HandleHttpSessionRequest</c>/<c>HandleHttpSessionResponse</c> methods a real HTTP/1.1 client
///         session goes through) that a real h2 client happens to exercise here: the request body is fully
///         buffered (via <see cref="SessionEventArgs.GetRequestBody(CancellationToken)" />) before the origin
///         round trip starts rather than streamed live, and Windows Authentication/expect-100-continue
///         relay/origin re-request-on-401-407/interim-response relay are not implemented - WinAuth in particular
///         is connection-oriented and, per RFC 7540 §9.2.3, not meaningful for an h2 client in the first place
///         (see the WinAuth remarks in wiki/Protocol-Support.md).
///     </para>
///     <para>
///         Auth constraint (per-stream connection binding): each h2 stream gets its own dedicated TCP
///         connection to the HTTP/1.1 origin, opened and closed within
///         <see cref="RunHttp2ToHttp11BridgeRoundTripAsync" />. NTLM/Kerberos authentication is
///         connection-bound — the full challenge-response handshake must complete within this single
///         per-stream connection. Keep-alive reuse is allowed only when the origin stream buffer is
///         empty after the body copy; residual buffered bytes force the socket closed so the shared
///         pool cannot hand a misaligned connection to the next stream (observed as
///         <c>Invalid chunk length</c> / header-parse failures under multiplexed load). The
///         <c>MaxAuthChallengeRounds</c> cap in <c>WinAuthHandler</c> prevents infinite retry loops
///         should a misbehaving origin continuously re-challenge a successfully authenticated
///         connection.
///     </para>
/// </remarks>
public partial class ProxyServer
{
    /// <summary>
    ///     Entry point for the h2-client-to-HTTP/1.1-origin bridge, invoked once per h2 client connection from
    ///     the explicit and transparent client handlers in place of the normal <see cref="Http2Helper.SendHttp2" />
    ///     call used when both sides speak h2.
    /// </summary>
    /// <param name="clientStream">The (already TLS-authenticated, ALPN="h2") client-facing stream.</param>
    /// <param name="endPoint">The proxy endpoint this connection arrived on.</param>
    /// <param name="connectRequest">The explicit CONNECT request that established this tunnel, if any.</param>
    /// <param name="userData">User data to seed every per-stream <see cref="SessionEventArgs" /> with.</param>
    /// <param name="remoteHostName">The origin identity used for TLS SNI/certificate validation.</param>
    /// <param name="remotePort">The origin identity port, paired with <paramref name="remoteHostName" />.</param>
    /// <param name="connectHost">The actual TCP connect destination override, if a fixed forward target applies.</param>
    /// <param name="connectPort">The actual TCP connect destination override port.</param>
    /// <param name="cancellationTokenSource">Cancellation for the whole client connection.</param>
    internal async Task SendHttp2ToHttp11Bridge(HttpClientStream clientStream, ProxyEndPoint endPoint, // NOSONAR S107 -- Bridge parameters mirror connection context and remain explicit for safe protocol routing.
        ConnectRequest? connectRequest, object? userData, string remoteHostName, int remotePort,
        string? connectHost, int? connectPort, CancellationTokenSource cancellationTokenSource)
    {
        var cancellationToken = cancellationTokenSource.Token;
        var originStream = new NullOriginStream(cancellationToken,
            maxDecodedHeaderListBytes: MaxDecodedHeaderListBytes);

        var sessionless = H2H1SessionlessFastPath.CreateContext(this, endPoint, clientStream, remoteHostName,
            remotePort, connectHost, connectPort);
        var clientCleartext = clientStream.Connection.Http2CleartextClient;
        var clientTlsDetachable = !clientCleartext && UseManagedTlsStack;
        var originCleartext = endPoint is TransparentBaseProxyEndPoint { ForwardCleartext: true }
                               && !sessionless.HoistedHttps;
        await Http2Helper.SendHttp2(clientStream, originStream,
            () => new SessionEventArgs(this, endPoint, clientStream, connectRequest, cancellationTokenSource)
            {
                UserData = userData
            },
            (sessionArgs, ctx) => BridgeOnBeforeRequest(sessionArgs, ctx, remoteHostName, remotePort, connectHost,
                connectPort),
            // never actually invoked: NullOriginStream never produces a real response HEADERS frame for
            // CopyHttp2FrameAsync's isClient=false direction to decode.
            (sessionArgs, ctx) => Task.CompletedTask,
            sessionArgs => OnAfterResponse(sessionArgs),
            // Transparent reverse matches the H1 path: do not rewrite Accept-Encoding / proxy headers.
            headers =>
            {
                if (endPoint is not TransparentBaseProxyEndPoint)
                    PrepareRequestHeaders(headers);
            },
            cancellationTokenSource, clientStream.Connection.Id, logger,
            MaxDecodedHeaderListBytes, EnableRfc8441, ResourceLimits,
            httpInterceptionEnabled: NeedsHttpInterception(endPoint),
            shouldInterceptHttp: ShouldInterceptHttp,
            advertisesConnectProtocol: AdvertisesExtendedConnect(endPoint),
            advertiseWebTransport: AdvertisesWebTransport(endPoint),
            sessionlessH2H1: sessionless,
            clientTlsDetachable: clientTlsDetachable,
            originCleartext: originCleartext);
    }

    /// <summary>
    ///     The bridge's <c>onBeforeRequest</c> delegate: runs the real user <c>BeforeRequest</c> handlers exactly
    ///     like a normal h2 (or HTTP/1.1) session would, then - unless the request was already answered
    ///     synthetically - buffers the request body and hands the actual origin round trip off to a background
    ///     task (<see cref="RunHttp2ToHttp11BridgeRoundTripAsync" />) tracked the same way a BeforeRequest-time
    ///     synthetic response is (see <see cref="Http2ConnectionState.PendingSynthetics" /> and
    ///     <see cref="Http2StreamState.SyntheticTask" />), so that one stream's origin round trip never blocks
    ///     <see cref="Http2Helper" />'s frame-reading loop - and therefore every other multiplexed stream on this
    ///     same client connection - while it is in flight.
    /// </summary>
    private async Task BridgeOnBeforeRequest(SessionEventArgs sessionArgs, Http2StreamContext ctx, // NOSONAR S3776 -- This protocol/state-machine path shares mutable parsing or transport state; splitting it further would create disproportionate regression risk.
        string remoteHostName, int remotePort, string? connectHost, int? connectPort)
    {
        if (!sessionArgs.IsFastPath)
            await OnBeforeRequest(sessionArgs);

        // Per-stream destination when ReverseProxy routes are set (overrides connection ForwardHost).
        var routeDispatch = ReverseProxy is { HasAsyncPolicies: true }
            ? await Routing.ReverseProxySessionDispatch.ApplyWithExtAuthAsync(this, sessionArgs)
            : Routing.ReverseProxySessionDispatch.Apply(this, sessionArgs);
        if (routeDispatch is Routing.ReverseProxySessionDispatch.RouteDispatchResult.NoDestination
            or Routing.ReverseProxySessionDispatch.RouteDispatchResult.Handled)
        {
            if (routeDispatch == Routing.ReverseProxySessionDispatch.RouteDispatchResult.NoDestination)
            {
                Routing.ReverseProxySessionDispatch.SignalNoDestination(sessionArgs);
            }
            return;
        }

        if (routeDispatch == Routing.ReverseProxySessionDispatch.RouteDispatchResult.Routed &&
            sessionArgs.UpstreamConnectHost is { Length: > 0 } routedHost)
        {
            connectHost = routedHost;
            connectPort = sessionArgs.UpstreamConnectPort;
        }

        if (sessionArgs.HttpClient.Request.CancelRequest)
        {
            // answered synthetically (Ok/GenericResponse/Redirect/RespondStreaming) during BeforeRequest -
            // Http2Helper's own ProcessCompleteHeaderBlockAsync dispatches this exactly like it would for a
            // real h2-to-h2/h1.1 relay; there is nothing to bridge.
            return;
        }

        // This bridge performs its origin I/O outside Http2Helper's normal h2 forwarding path,
        // so apply Via loop detection and injection here while the inbound version is still h2.
        if (!sessionArgs.IsFastPath && !sessionArgs.IsTransparent && !sessionArgs.IsSocks &&
            !string.IsNullOrEmpty(ViaHeaderPseudonym))
        {
            if (HasLoopedVia(sessionArgs.HttpClient.Request.Headers, ViaHeaderPseudonym))
            {
                sessionArgs.GenericResponse(string.Empty, (HttpStatusCode)508);
                return;
            }

            AddViaHeader(sessionArgs.HttpClient.Request.Headers,
                sessionArgs.HttpClient.Request.HttpVersion, ViaHeaderPseudonym);
        }

        // This bridge launches origin work in the background. Normalize headers before
        // launching that task so Http2Helper cannot race a later mutation against the send.
        // Transparent reverse matches the H1 path (PrepareRequestHeaders is explicit-only).
        if (!sessionArgs.IsTransparent && !sessionArgs.IsSocks)
            PrepareRequestHeaders(sessionArgs.HttpClient.Request.Headers);

        // RFC 8441 extended CONNECT: the stream was opened as a tunnel (e.g. WebSocket-over-HTTP/2).
        // For the websocket protocol, translate to an HTTP/1.1 WebSocket upgrade on the origin.
        // Any other :protocol value is unsupported and gets a 501 so the client can retry over h1.
        if (ctx.ConnectionState.Streams.TryGetValue(ctx.StreamId, out var extStreamState) &&
            extStreamState.IsExtendedConnect)
        {
            var connectSupport = ConnectSupportFor(sessionArgs.ProxyEndPoint);
            if (!ExtendedConnectProtocols.IsSupported(extStreamState.ExtendedConnectProtocol, connectSupport))
            {
                sessionArgs.GenericResponse(
                    ExtendedConnectProtocols.UnsupportedMessage(
                        extStreamState.ExtendedConnectProtocol, connectSupport),
                    HttpStatusCode.NotImplemented);
                return;
            }

            // WebSocket DATA is written straight to the origin once the socket exists. Other extended
            // CONNECT protocols keep a bounded channel. Either one is installed before the tunnel task
            // so a DATA frame that arrives immediately after HEADERS is still routed. The bound resets
            // only this stream when the origin cannot keep up, so one slow tunnel neither grows memory
            // without limit nor blocks the frame-reading loop for every multiplexed stream.
            if (ExtendedConnectProtocols.IsWebSocket(extStreamState.ExtendedConnectProtocol))
                extStreamState.OriginSink = new ExtendedConnectOriginSink();
            else
            {
                extStreamState.InboundTunnelChannel = Channel.CreateBounded<ReadOnlyMemory<byte>>(
                    new BoundedChannelOptions(256)
                    {
                        SingleReader = true,
                        SingleWriter = true,
                        FullMode = BoundedChannelFullMode.Wait
                    });
            }

            if (!ctx.ConnectionState.Streams.TryGetValue(ctx.StreamId, out var tunnelStreamState))
                return; // stream already reset while we were in BeforeRequest

            var tunnelTask = RunExtendedConnectTunnelAsync(sessionArgs, ctx, tunnelStreamState,
                    remoteHostName, remotePort, connectHost, connectPort, ctx.CancellationToken)
                .ContinueWith(t =>
                {
                    if (t.IsFaulted)
                        ProxyDiagnostics.ReportException(logger,
                            $"RFC 8441 WebSocket tunnel failed for stream {ctx.StreamId}",
                            new ProxyHttpException(
                                $"RFC 8441 WebSocket tunnel failed for stream {ctx.StreamId}",
                                t.Exception.GetBaseException(), sessionArgs));
                }, TaskScheduler.Default);
            tunnelStreamState.SyntheticTask = tunnelTask;
            ctx.ConnectionState.PendingSynthetics.Track(tunnelTask);
            return;
        }

        // Stream the request body unless a BeforeRequest handler already buffered it via
        // GetRequestBody. Open the origin on HEADERS and pump DATA live (same invariant as
        // native H2↔H2 / H3↔H3). Calling GetRequestBody here would force store-and-forward.
        Channel<(byte[] Buffer, int Length)>? requestBodyChannel = null;
        if (sessionArgs.HttpClient.Request.HasBody && !sessionArgs.HttpClient.Request.IsBodyRead)
        {
            requestBodyChannel = Channel.CreateBounded<(byte[] Buffer, int Length)>(
                new BoundedChannelOptions(256)
                {
                    SingleReader = true,
                    SingleWriter = true,
                    FullMode = BoundedChannelFullMode.Wait
                });
        }

        if (!ctx.ConnectionState.Streams.TryGetValue(ctx.StreamId, out var streamState))
        {
            // the client already reset this stream (or the whole connection is tearing down) while the body
            // was being read; nothing left to answer.
            return;
        }

        // Same ownership flag as H2→H3: without it Http2Helper forwards HEADERS to NullOriginStream and
        // can race a second synthetic :status onto the client stream (observed as
        // "Received an HTTP/2 pseudo-header as a trailing header" under load).
        streamState.IsExternalBridge = true;
        streamState.InboundRequestBodyChannel = requestBodyChannel;

        // IsFastPath: no ContinueWith fault wrapper (catch inside the round trip already reports).
        // Saves one Task + continuation alloc per multiplexed GET under H2→H1 MITM.
        Task bridgeTask;
        if (sessionArgs.IsFastPath)
        {
            bridgeTask = RunHttp2ToHttp11BridgeRoundTripAsync(sessionArgs, ctx.StreamId, ctx.ConnectionState,
                ctx.ClientStream, new Http11BridgeOrigin(remoteHostName, remotePort, connectHost, connectPort),
                requestBodyChannel, streamState);
        }
        else
        {
            bridgeTask = RunHttp2ToHttp11BridgeRoundTripAsync(sessionArgs, ctx.StreamId, ctx.ConnectionState,
                    ctx.ClientStream, new Http11BridgeOrigin(remoteHostName, remotePort, connectHost, connectPort),
                    requestBodyChannel, streamState)
                .ContinueWith(t =>
                {
                    if (t.IsFaulted)
                        ProxyDiagnostics.ReportException(logger,
                            $"HTTP/2-to-HTTP/1.1 bridge round trip failed for stream {ctx.StreamId}",
                            new ProxyHttpException(
                                $"HTTP/2-to-HTTP/1.1 bridge round trip failed for stream {ctx.StreamId}",
                                t.Exception.GetBaseException(), sessionArgs));
                }, TaskScheduler.Default);
        }

        streamState.SyntheticTask = bridgeTask;
        ctx.ConnectionState.PendingSynthetics.Track(bridgeTask);
    }

    /// <summary>
    ///     Performs one independent HTTP/1.1 origin round trip for a single h2 stream and translates the result
    ///     back into h2 frames for the real client, using the same <see cref="Http2Helper.EmitSyntheticResponseAsync" />
    ///     primitive a BeforeRequest-time synthetic response uses. Every h2 stream that reaches this method gets
    ///     its own <see cref="TcpServerConnection" /> (pooled/released independently through
    ///     <see cref="TcpConnectionFactory" /> exactly like an HTTP/1.1 client's requests would), so multiple
    ///     concurrent streams on the same h2 client connection never contend on one shared origin connection.
    /// </summary>
    /// <summary>Origin address for one h2-to-HTTP/1.1 bridge round trip.</summary>
    private readonly record struct Http11BridgeOrigin(
        string RemoteHostName, int RemotePort, string? ConnectHost, int? ConnectPort);

    /// <summary>One attempt: origin address, optional streamed body, and whether a stale socket may be replayed.</summary>
    private readonly record struct Http11BridgeAttempt(
        Http11BridgeOrigin Origin,
        Channel<(byte[] Buffer, int Length)>? RequestBodyChannel,
        bool AllowReplay);

    private async Task RunHttp2ToHttp11BridgeRoundTripAsync(SessionEventArgs sessionArgs, int streamId,
        Http2ConnectionState connectionState, System.IO.Stream clientStream, Http11BridgeOrigin origin,
        Channel<(byte[] Buffer, int Length)>? requestBodyChannel, Http2StreamState streamState)
    {
        // Captured before the first await so a later pool reset cannot swap the token mid-round-trip.
        var streamToken = streamState.Cancellation.Token;

        // A reused (pooled keep-alive) origin connection may have been closed by the origin while idle; the
        // first attempt then fails with RetryableServerConnectionException before any response byte exists.
        // Replay once on a fresh connection (same single-replay rule the H1 path gets from RetryPolicy).
        // Stream CTS is cancelled on RST_STREAM and when the connection tears down, so the connection token
        // is not linked here (a linked source was one allocation per in-flight stream).
        var result = await RunHttp2ToHttp11BridgeAttemptAsync(sessionArgs, streamId, connectionState, clientStream,
            new Http11BridgeAttempt(origin, requestBodyChannel, AllowReplay: true), streamToken, streamState);

        // A stale-socket replay happens at most once (AllowReplay is off afterwards). Status replays are
        // bounded by the retry policy, which refuses once its attempts are spent.
        try
        {
            while (result != BridgeAttemptResult.Completed)
            {
                Http11BridgeOrigin next;
                if (result == BridgeAttemptResult.ReplayStatus)
                {
                    try
                    {
                        await Routing.ReverseProxySessionDispatch.WaitBeforeRetryAsync(this, sessionArgs, streamToken);
                    }
                    catch (OperationCanceledException) when (streamToken.IsCancellationRequested)
                    {
                        // The attempt below sees the cancelled token and tears the stream down.
                    }

                    await sessionArgs.ClearResponse(streamToken);
                    next = new Http11BridgeOrigin(origin.RemoteHostName, origin.RemotePort,
                        sessionArgs.UpstreamConnectHost, sessionArgs.UpstreamConnectPort);
                }
                else
                {
                    ProxyDiagnostics.ReportCaught(logger,
                        $"HTTP/2-to-HTTP/1.1 bridge replaying stream {streamId} on a fresh origin connection",
                        new RetryableServerConnectionException("Reused origin connection was closed before a response."));
                    next = origin;
                }

                result = await RunHttp2ToHttp11BridgeAttemptAsync(sessionArgs, streamId, connectionState,
                    clientStream, new Http11BridgeAttempt(next, requestBodyChannel, AllowReplay: false), streamToken,
                    streamState);
            }
        }
        finally
        {
            // The retry-budget slot is held from the first staged replay until the last one has answered.
            Routing.ReverseProxySessionDispatch.EndGatewayRetry(sessionArgs);
        }
    }

    private enum BridgeAttemptResult
    {
        Completed,
        ReplayStale,
        ReplayStatus,
    }

    /// <summary>
    ///     Replay is only offered for bodiless idempotent requests: nothing was streamed from the client, no
    ///     body has to be re-encoded, and re-sending cannot be applied twice by the origin.
    /// </summary>
    private static bool CanReplayBridgeRequest(SessionEventArgs sessionArgs,
        Channel<(byte[] Buffer, int Length)>? requestBodyChannel)
    {
        var request = sessionArgs.HttpClient.Request;
        return requestBodyChannel == null
               && !request.HasBody
               && !request.BodyAvailable
               && Routing.StreamDestinationDispatch.IsIdempotentMethod(request.Method)
               && !sessionArgs.HttpClient.Response.Locked
               && sessionArgs.HttpClient.Response.StatusCode == 0;
    }

    /// <returns>Why the attempt stopped. <see cref="BridgeAttemptResult.Completed"/> means the client was answered.</returns>
    private async Task<BridgeAttemptResult> RunHttp2ToHttp11BridgeAttemptAsync(SessionEventArgs sessionArgs, int streamId, // NOSONAR S3776 -- This protocol/state-machine path shares mutable parsing or transport state; splitting it further would create disproportionate regression risk.
        Http2ConnectionState connectionState, System.IO.Stream clientStream, Http11BridgeAttempt attempt,
        CancellationToken streamToken, Http2StreamState streamState)
    {
        var remoteHostName = attempt.Origin.RemoteHostName;
        var remotePort = attempt.Origin.RemotePort;
        var connectHost = attempt.Origin.ConnectHost;
        var connectPort = attempt.Origin.ConnectPort;
        var requestBodyChannel = attempt.RequestBodyChannel;
        var allowReplay = attempt.AllowReplay;
        var replayRequested = false;
        var result = BridgeAttemptResult.Completed;
        var reusedConnection = false;
        // Stream CTS is cancelled on RST_STREAM and when the connection tears down (all streams
        // cancelled in CopyHttp2FrameAsync). Skip CreateLinkedTokenSource — dumpheap on H2→H1 MITM
        // showed ~1 Linked2CancellationTokenSource per in-flight stream.
        var cancellationToken = streamToken;

        var request = sessionArgs.HttpClient.Request;
        TcpServerConnection? connection = null;
        var closeConnection = true;

        // Client-facing version (almost always HTTP/2). Origin wire needs HTTP/1.1 below; restore
        // afterward so AfterResponse / traffic tape report H2↔H1.1 instead of H1.1↔H1.1. Same pattern
        // as Http3OriginBridge.ForwardOverTcpAsync.
        var clientHttpVersion = request.HttpVersion;
        // The rewrite below is wire-local, but BeforeResponse still runs while it is in effect. Record the real
        // client leg so hosts can label and branch on it (the origin leg is the HTTP/1.1 response as parsed).
        sessionArgs.HttpClient.RecordClientHttpVersion(clientHttpVersion);

        try
        {
            // Translate the h2 request onto the wire shape an HTTP/1.1 origin expects: h2 clients send
            // ":authority" (already copied into Request.Authority by Http2Helper) instead of a literal Host
            // header, and the request line HttpWebClient.SendRequest below builds needs an HTTP/1.1 version.
            request.HttpVersion = HttpHeader.Version11;
            if (string.IsNullOrEmpty(request.Host))
            {
                if (sessionArgs.ProxyEndPoint is TransparentBaseProxyEndPoint cacheEp
                    && cacheEp.CachedForwardHttpHost != null
                    && request.Authority.Equals(cacheEp.CachedHostAuthority))
                {
                    request.Host = cacheEp.CachedForwardHttpHost;
                }
                else
                {
                    var host = request.Authority.GetString();
                    request.Host = host;
                    if (sessionArgs.ProxyEndPoint is TransparentBaseProxyEndPoint storeEp)
                    {
                        storeEp.CachedForwardHttpHost = host;
                        storeEp.CachedHostAuthority = request.Authority;
                    }
                }
            }

            request.ApplyTransparentForwardCleartextHost(sessionArgs.ProxyEndPoint);

            // RFC 7540 §8.1.2.5: an h2 client may split Cookie across several HEADERS field lines.
            // Only allocate when multiple Cookie lines actually exist (probe GETs have none).
            if (request.Headers.NonUniqueHeaders.TryGetValue("Cookie", out var cookieLines)
                && cookieLines.Count > 1)
            {
                var combinedCookie = string.Join("; ", cookieLines.Select(h => h.Value));
                request.Headers.RemoveHeader("Cookie");
                request.Headers.AddHeader("Cookie", combinedCookie);
            }

            var customUpStreamProxy = sessionArgs.CustomUpStreamProxy;
            if (customUpStreamProxy == null && GetCustomUpStreamProxyFunc != null)
                customUpStreamProxy = await GetCustomUpStreamProxyFunc(sessionArgs);
            sessionArgs.CustomUpStreamProxyUsed = customUpStreamProxy;

            var upstreamIsHttps = sessionArgs.HttpClient.Request.IsHttps;
            // Transparent fixed-forward reverse: origin TLS follows ForwardCleartext, not the client's
            // :scheme / Request.IsHttps. Cleartext-listen h2c clients use http:// (:scheme=http) even when
            // forwarding to an HTTPS origin (ForwardCleartext=false) — matching TransparentClientHandler
            // (originIsHttps: !ForwardCleartext) and the cleartext H1 reverse isHttps assignment.
            if (sessionArgs.ProxyEndPoint is TransparentBaseProxyEndPoint
                {
                    ForwardHost.Length: > 0
                } forwardEp)
            {
                upstreamIsHttps = !forwardEp.ForwardCleartext;
            }

            // Shared pool is required under multiplexed fan-out (noCache caused ephemeral-port storms).
            // Residual framing is detected after the body copy via HttpStream.DataAvailable (below).
            // HTTPS: SoftCap only around Create (pool miss) — see GetServerConnection createGate.
            string? poolKey = null;
            if (sessionArgs.IsFastPath
                && sessionArgs.ProxyEndPoint is TransparentBaseProxyEndPoint poolEp
                && poolEp.CachedHttp11PoolKey != null
                && poolEp.CachedHttp11PoolIsHttps == upstreamIsHttps)
            {
                poolKey = poolEp.CachedHttp11PoolKey;
            }

            // H3→H1 session-lite analogue: warm pool hit without SessionEventArgs factory work.
            // The replay attempt must not rent another (possibly equally stale) pooled socket.
            var isReplayAttempt = !allowReplay;
            if (poolKey != null
                && !isReplayAttempt
                && sessionArgs.IsFastPath
                && TcpConnectionFactory.TryRentPooled(this, poolKey, SslExtensions.Http11ProtocolAsList,
                    out var pooled))
            {
                connection = pooled;
            }
            else
            {
                var newConnection = await TcpConnectionFactory.GetServerConnection(this, remoteHostName, remotePort,
                    HttpHeader.Version11, upstreamIsHttps, SslExtensions.Http11ProtocolAsList, false, sessionArgs,
                    sessionArgs.HttpClient.UpStreamEndPoint ?? UpStreamEndPoint,
                    customUpStreamProxy ?? (upstreamIsHttps ? UpStreamHttpsProxy : UpStreamHttpProxy), isReplayAttempt,
                    false,
                    cancellationToken, connectHost, connectPort,
                    createGate: upstreamIsHttps ? Http2ToHttp11HttpsOriginCreateGate : null,
                    precomputedCacheKey: poolKey)
                    ?? throw new InvalidOperationException($"Failed to establish an HTTP/1.1 origin connection to '{remoteHostName}:{remotePort}'.");
                connection = newConnection;

                if (poolKey == null
                    && allowReplay
                    && sessionArgs.IsFastPath
                    && sessionArgs.ProxyEndPoint is TransparentBaseProxyEndPoint storePoolEp
                    && customUpStreamProxy == null
                    && (sessionArgs.HttpClient.UpStreamEndPoint ?? UpStreamEndPoint) == null)
                {
                    storePoolEp.CachedHttp11PoolKey = newConnection.CacheKey;
                    storePoolEp.CachedHttp11PoolIsHttps = upstreamIsHttps;
                }
            }

            sessionArgs.HttpClient.SetConnection(connection!);
            var firstUse = connection!.ClaimFirstUse();
            reusedConnection = !firstUse;
            if (sessionArgs.Timing != null)
                sessionArgs.Timing.MarkConnectionReady(connection.Id, !firstUse);

            // Interception-off bodiless: HeaderBuilder write like H3→H1 ForwardOverTcpFastAsync
            // (skip HttpWebClient.SendRequest request-line rebuild).
            var useH2H1LiteWire = sessionArgs.IsFastPath
                && requestBodyChannel == null
                && !request.HasBody
                && !request.BodyAvailable
                && !Enable100ContinueBehaviour
                && IsH2BridgeLiteMethod(request.Method);

            if (requestBodyChannel is not null
                && RequestDecompressionPolicy is not null
                && request.ExtendedConnectProtocol is null)
            {
                if (!await TryDecompressChannelBodyAsync(sessionArgs, requestBodyChannel, cancellationToken)
                        .ConfigureAwait(false))
                {
                    await Http2Helper.EmitSyntheticResponseAsync(sessionArgs, streamId, connectionState, clientStream,
                        cancellationToken).ConfigureAwait(false);
                    return BridgeAttemptResult.Completed;
                }

                requestBodyChannel = null;
            }

            byte[]? body = null;
            var streamRequestBody = requestBodyChannel != null && !request.IsBodyRead;
            if (useH2H1LiteWire)
            {
                request.Headers.RemoveHeader(KnownHeaders.Connection);
                var headerBuilder = HeaderBuilder.Rent();
                try
                {
                    headerBuilder.WriteRequestLine(request.Method, request.RequestUriString8,
                        HttpHeader.Version11);
                    headerBuilder.WriteHeaders(request.Headers, sendProxyAuthorization: false,
                        hostHeaderOverride: request.UpstreamCleartextHostOverride);
                    await connection.Stream.WriteHeadersAsync(headerBuilder, cancellationToken);
                }
                finally
                {
                    HeaderBuilder.Return(headerBuilder);
                }

                request.IsBodyReceived = true;
            }
            else if (!streamRequestBody)
            {
                // Bodiless fast-path GET: skip CompressBodyAndUpdateContentLength (no body, no CL stamp).
                if (sessionArgs.IsFastPath && !request.HasBody && !request.BodyAvailable)
                    body = null;
                else
                    body = request.CompressBodyAndUpdateContentLength();
            }
            else if (request.ContentLength < 0 && !request.IsChunked)
            {
                // Unknown length over H2 → chunked on the H1 wire.
                request.Headers.AddHeader(KnownHeaders.TransferEncoding, "chunked");
            }
            // else: the client-declared content-length header is already the correct H1 framing for
            // the streamed body. UpdateContentLength() must NOT be called here - it stamps
            // BodyInternal?.Length ?? 0, and a live-streamed body has no BodyInternal, so it would
            // rewrite content-length to 0 and make the origin skip the entire request body.

            if (!useH2H1LiteWire)
            {
                await sessionArgs.HttpClient.SendRequest(Enable100ContinueBehaviour, true,
                    sessionArgs.OriginHttpVersionPolicy ?? OriginHttpVersionPolicy,
                    cancellationToken);
            }

            if (!useH2H1LiteWire && request.HasBody && !request.ExpectationFailed)
            {
                if (streamRequestBody && requestBodyChannel is { } bodyChannel)
                {
                    // The pump is the single reader. Reset and protocol-error teardown also drain this
                    // channel; claiming first keeps those paths from TryRead-ing alongside the pump.
                    if (!streamState.TryClaimRequestBodyReader())
                    {
                        sessionArgs.HttpClient.CloseServerConnection = true;
                        throw new OperationCanceledException(cancellationToken);
                    }

                    // One write per frame, plus the terminator on the final write: an 8 KiB DATA cadence would
                    // otherwise cost a writer call per frame and two more for the terminator.
                    var bodyWriter = new Helpers.BodyStreamWriter(connection.Stream, request.IsChunked);
                    var written = await bodyWriter.PumpAsync(bodyChannel.Reader,
                        request.HasTrailingHeaders ? request.TrailingHeaders : null, cancellationToken,
                        bodyChannel.Writer);

                    // Declared Content-Length must match bytes actually streamed; a short body would leave
                    // the H1 origin waiting and desync the pooled keep-alive socket.
                    if (!request.IsChunked && request.ContentLength >= 0 && written != request.ContentLength)
                    {
                        sessionArgs.HttpClient.CloseServerConnection = true;
                        Http2Helper.QueueRstStreamFrame(connectionState, clientStream, streamId,
                            Http2ErrorCode.ProtocolError);
                        throw new ProxyHttpException(
                            $"HTTP/2→HTTP/1.1 streamed body length {written} did not match Content-Length {request.ContentLength}.",
                            null, sessionArgs);
                    }

                    request.IsBodyReceived = true;
                }
                else
                {
                    await connection.Stream.WriteBodyAsync(body ?? Array.Empty<byte>(), request.IsChunked,
                        request.HasTrailingHeaders ? request.TrailingHeaders : null, cancellationToken);
                }
            }

            sessionArgs.Timing?.MarkRequestSent();

            // Honour the response-header deadline (server-wide or per-session) so a stalled origin yields a 504
            // instead of an unbounded wait; only paid for when a deadline is configured.
            ProxyTimeoutException? perTryTimeout = null;
            if (ResponseHeaderTimeoutSeconds > 0 || sessionArgs.ResponseHeaderTimeout.HasValue)
            {
                try
                {
                    await ReceiveOriginResponseWithTimeout(sessionArgs, cancellationToken);
                }
                catch (ProxyTimeoutException ex) when (ex.Kind == ProxyTimeoutKind.ResponseHeader
                                                       && sessionArgs.Extras is { PerTryTimeoutActive: true })
                {
                    perTryTimeout = ex;
                }
            }
            else
                await sessionArgs.HttpClient.ReceiveResponse(cancellationToken);
            if (perTryTimeout is null)
                sessionArgs.Timing?.MarkResponseHeadersReceived();
            if (sessionArgs.Extras is not null
                && (perTryTimeout is null
                    ? Routing.ReverseProxySessionDispatch.TryStageGatewayRetry(this, sessionArgs)
                    : Routing.ReverseProxySessionDispatch.TryStageGatewayRetry(this, sessionArgs, 504,
                        timedOut: true)))
            {
                closeConnection = true;
                replayRequested = true;
                return BridgeAttemptResult.ReplayStatus;
            }

            // No retry left: the deadline ends the exchange exactly as it would without a retry policy.
            if (perTryTimeout is not null)
                throw perTryTimeout;

            // A connection-bound NTLM/Negotiate challenge cannot be answered on an HTTP/2 stream: the
            // handshake is bound to one TCP connection, and RFC 7540 §9.1.2 forbids carrying it across
            // streams. Reset this stream with HTTP_1_1_REQUIRED so the client retries over HTTP/1.1
            // instead of watching the handshake fail here.
            if (TryDowngradeHttp2ForConnectionBoundAuth(sessionArgs, streamId, connectionState, clientStream))
            {
                closeConnection = true;
                return BridgeAttemptResult.Completed;
            }

            // The origin here is always HTTP/1.1 (see the GetServerConnection call above), so this
            // response is genuine wire bytes even though the client leg is h2 - the same wire-framing
            // rules ResponseHandler applies to a plain HTTP/1.1-to-HTTP/1.1 exchange apply here too.
            // A framing exception intentionally propagates to this method's own catch block below,
            // which already answers with a clean synthetic 502 when headers have not reached the
            // client yet - exactly the right behavior for ambiguous origin framing.
            if (!sessionArgs.IsFastPath)
            {
                Http1FramingValidator.Validate(sessionArgs.HttpClient.Response,
                    ResolveHttp1WireFramingSource(sessionArgs),
                    sessionArgs.Server.PolicyModes.AllowAmbiguousFraming);
            }

            if (!sessionArgs.IsFastPath)
                sessionArgs.HttpClient.Response.SetOriginalHeaders();

            // Dual-listen reverse H3 must advertise Alt-Svc on the H2 response even when
            // interception is off (IsFastPath). Same policy as ResponseHandler / H1→H2.
            MaybeInjectClientAltSvc(sessionArgs);

            if (!sessionArgs.IsFastPath && !sessionArgs.HttpClient.Response.Locked)
                await OnBeforeResponse(sessionArgs, mayCompress: true);

            var response = sessionArgs.HttpClient.Response;
            closeConnection = !response.KeepAlive;
            var restoreResponseVersionAfterEmit = false;
            byte[]? eagerWireBody = null;
            var eagerWireBodyLength = 0;
            byte[]? eagerWireBodyRented = null;

            // Streaming compression decides last, so BeforeResponse handlers saw the origin's headers.
            StreamingCompressionPlan? streamingCompression = null;
            if (!response.Locked && !sessionArgs.IsFastPath && CompressionPolicy is { Streaming: true } streamingPolicy)
                streamingCompression = TryBeginStreamingCompression(sessionArgs, streamingPolicy, clientIsHttp2: true);

            if (!response.Locked)
            {
                // HTTP/2 forbids connection-specific header fields (RFC 7540 §8.1.2.2) that an HTTP/1.1
                // origin may legitimately send; EmitSyntheticResponseAsync already strips Transfer-Encoding
                // (h2 framing never uses it - length is implicit from DATA frames + END_STREAM), the rest
                // are stripped here. Skip RemoveHeader work when none of these fields are present.
                if (!sessionArgs.IsFastPath
                    || response.Headers.HeaderExists(KnownHeaders.Connection.String)
                    || response.Headers.HeaderExists(KnownHeaders.ProxyConnection.String)
                    || response.Headers.HeaderExists(KnownHeaders.Upgrade.String)
                    || response.Headers.HeaderExists("Keep-Alive"))
                {
                    response.Headers.RemoveHeader(KnownHeaders.Connection);
                    response.Headers.RemoveHeader("Keep-Alive");
                    response.Headers.RemoveHeader(KnownHeaders.ProxyConnection);
                    response.Headers.RemoveHeader(KnownHeaders.Upgrade);
                }

                if (!sessionArgs.IsFastPath && !sessionArgs.IsTransparent && !sessionArgs.IsSocks &&
                    !string.IsNullOrEmpty(ViaHeaderPseudonym))
                {
                    AddViaHeader(response.Headers, response.HttpVersion, ViaHeaderPseudonym);
                }

                var originConnection = connection;

                // Prefer Original* snapshots when SetOriginalHeaders ran; fast path uses live fields.
                var originHasBody = sessionArgs.IsFastPath ? response.HasBody : response.OriginalHasBody;
                var originIsChunked = sessionArgs.IsFastPath ? response.IsChunked : response.OriginalIsChunked;
                var originContentLength = sessionArgs.IsFastPath ? response.ContentLength : response.OriginalContentLength;

                // Eager-buffer known-CL bodies up to min(64 KiB, MaxBufferedBodyBytes); larger bodies
                // stream via LimitedStream. 64 KiB matches the lossy compare-bodies GET size so
                // EmitSyntheticResponseAsync can flatten HEADERS+DATA (userspace delay shim).
                var eagerBodyThreshold = EagerBufferBodyThreshold(
                    sessionArgs.MaxBufferedBodyBytes ?? MaxBufferedBodyBytes);
                if (originHasBody && !response.IsBodyRead
                    && streamingCompression is null
                    && !originIsChunked
                    && originContentLength >= 0
                    && originContentLength <= eagerBodyThreshold)
                {
                    byte[] bodyBytes;
                    byte[]? rentedBody = null;
                    // originContentLength is a long but is bounded by eagerBodyThreshold (≤ 64 KiB), so the
                    // int conversion is safe here; the guard above already proved it is non-negative.
                    var bodyLength = (int)originContentLength;
                    if (bodyLength == 0)
                    {
                        bodyBytes = Array.Empty<byte>();
                    }
                    else
                    {
                        // Pooled: this buffer is read once and emitted once below, so it does not need to
                        // outlive the attempt. Allocating it fresh cost a 64 KiB LOH object per request,
                        // which on this arm (82% of all bytes allocated) drove the RSS climb with
                        // concurrency. Only the fast-path branch hands it to the emitter and releases it
                        // immediately after; the hooked branch stores it on Response.Body, where a
                        // BeforeResponse/AfterResponse handler can still read it, so that branch keeps a
                        // private array.
                        // Pooled rentals are returned if ReadAsync throws or the origin ends short, before
                        // ownership moves to eagerWireBodyRented.
                        var readBody = await ReadEagerOriginBodyAsync(
                            originConnection.Stream, bodyLength, sessionArgs.IsFastPath, cancellationToken);
                        bodyBytes = readBody.Buffer;
                        if (readBody.Pooled)
                            rentedBody = bodyBytes;
                    }

                    response.HttpVersion = clientHttpVersion;
                    // Fast path: keep wire bytes local and emit via wireBody — avoid Body stamp
                    // (coalesce without dual Body materialization). Full MITM / GetResponseBody keep Body.
                    if (sessionArgs.IsFastPath)
                    {
                        response.IsBodyRead = true;
                        response.ContentLength = bodyLength;
                        response.HttpVersion = HttpHeader.Version11;
                        if (response.Headers.HeaderExists(KnownHeaders.TransferEncoding.String))
                            response.Headers.RemoveHeader(KnownHeaders.TransferEncoding);
                        response.StreamBodyWriter = null;
                        LowercaseHeaderNames(response.Headers);
                        if (response.HasTrailingHeaders) LowercaseHeaderNames(response.TrailingHeaders);
                        response.Locked = true;
                        // Rent may return a larger array than requested; the emitter must see exactly the
                        // declared length.
                        eagerWireBody = bodyBytes;
                        eagerWireBodyLength = bodyLength;
                        eagerWireBodyRented = rentedBody;
                    }
                    else
                    {
                        response.Body = bodyBytes;
                        response.BodyIsWireEncoded = true;
                        response.IsBodyRead = true;
                        response.ContentLength = bodyBytes.Length;
                        response.HttpVersion = HttpHeader.Version11;
                        if (response.Headers.HeaderExists(KnownHeaders.TransferEncoding.String))
                            response.Headers.RemoveHeader(KnownHeaders.TransferEncoding);
                        response.StreamBodyWriter = null;
                        LowercaseHeaderNames(response.Headers);
                        if (response.HasTrailingHeaders) LowercaseHeaderNames(response.TrailingHeaders);
                        response.Locked = true;
                    }
                }
                // If BeforeResponse buffered via GetResponseBody, emit the in-memory body. Otherwise
                // stream origin→client DATA live (frames queued on the dedicated client frame writer).
                else if (originHasBody && !response.IsBodyRead)
                {
                    response.Headers.RemoveHeader(KnownHeaders.TransferEncoding);
                    // The emitter needs the client (h2) version for correct HasBody semantics and
                    // lowercase content-length publishing; restored to the origin wire version after
                    // emission so AfterResponse / traffic tape report H2↔H1.1 (the buffered branch
                    // below restores it inline instead).
                    response.HttpVersion = clientHttpVersion;
                    restoreResponseVersionAfterEmit = true;
                    LowercaseHeaderNames(response.Headers);
                    if (response.HasTrailingHeaders) LowercaseHeaderNames(response.TrailingHeaders);
                    response.Locked = true;

                    response.StreamBodyWriter = async (clientBodyStream, ct) =>
                    {
                        // Streaming compression: the response headers were rewritten above; compress each
                        // origin read into DATA frames. The emitter ends the stream afterwards.
                        if (streamingCompression is { } compressionPlan && CompressionPolicy is { } compressionPolicy)
                        {
                            await RelayCompressedBodyAsync(sessionArgs, compressionPolicy, compressionPlan,
                                clientBodyStream, null, ct).ConfigureAwait(false);
                            return;
                        }

                        // Known-CL non-chunked: read origin HttpStream directly into pre-framed DATA
                        // buffers (skip LimitedStream + QueueDataFrame payload memcpy). Chunked /
                        // close-delimited still need LimitedStream for framing + trailers.
                        if (!originIsChunked && originContentLength >= 0
                            && clientBodyStream is Http2Helper.Http2BodyStreamWriter framed)
                        {
                            var remaining = originContentLength;
                            var originStream = originConnection.Stream;
                            await framed.CopyFromAsync(async (dest, token) =>
                            {
                                if (remaining <= 0)
                                    return 0;
                                var toRead = (int)Math.Min(dest.Length, remaining);
                                var n = await originStream.ReadAsync(dest.Slice(0, toRead), token)
                                    .ConfigureAwait(false);
                                if (n > 0)
                                    remaining -= n;
                                else
                                    // Origin closed before the declared Content-Length: abort the stream
                                    // (RST_STREAM via the round-trip catch) instead of ending it cleanly.
                                    throw new IOException(
                                        $"Origin response body ended with {remaining} declared bytes missing.");
                                return n;
                            }, ct).ConfigureAwait(false);
                            return;
                        }

                        IHttpStreamReader reader = originConnection.Stream;
                        using var limited = new LimitedStream(reader, BufferPool, originIsChunked,
                            originContentLength, response.TrailingHeaders);
                        const int frameBytes = 16 * 1024;
                        var buffer = BufferPool.GetBuffer(frameBytes);
                        try
                        {
                            var filled = 0;
                            while (true)
                            {
                                var read = await limited.ReadAsync(buffer.AsMemory(filled, frameBytes - filled), ct);
                                if (read == 0)
                                {
                                    if (filled > 0)
                                        await clientBodyStream.WriteAsync(buffer.AsMemory(0, filled), ct);
                                    break;
                                }

                                filled += read;
                                if (filled == frameBytes)
                                {
                                    await clientBodyStream.WriteAsync(buffer.AsMemory(0, filled), ct);
                                    filled = 0;
                                }
                            }

                            await limited.Finish();
                        }
                        finally
                        {
                            BufferPool.ReturnBuffer(buffer);
                        }
                    };
                }
                else
                {
                    byte[] bodyBytes = Array.Empty<byte>();
                    if (originHasBody)
                    {
                        bodyBytes = response.BodyAvailable ? response.Body : Array.Empty<byte>();
                    }

                    // Emit onto the client H2 leg: briefly use HTTP/2 so ContentLength publishes the
                    // lowercase "content-length" name (avoids undoing LowercaseHeaderNames + SendHeader
                    // ToLowerInvariant). Restore HTTP/1.1 afterward so AfterResponse / traffic tape still
                    // report the origin protocol (H2↔H1.1), not H2↔H2.
                    // Preserve BodyIsWireEncoded across Body reassignment (setter clears the flag).
                    var wasWireEncoded = response.BodyIsWireEncoded;
                    response.HttpVersion = clientHttpVersion;
                    response.Body = bodyBytes;
                    if (wasWireEncoded)
                        response.BodyIsWireEncoded = true;
                    response.IsBodyRead = true;
                    response.ContentLength = bodyBytes.Length;
                    response.HttpVersion = HttpHeader.Version11;
                    response.Headers.RemoveHeader(KnownHeaders.TransferEncoding);
                    response.StreamBodyWriter = null;

                    // RFC 7540 §8.1.2: header field names MUST be lowercase in HTTP/2. An HTTP/1.1 origin
                    // may send mixed-case names; normalize after any ContentLength mutation above.
                    LowercaseHeaderNames(response.Headers);
                    if (response.HasTrailingHeaders) LowercaseHeaderNames(response.TrailingHeaders);

                    response.Locked = true;
                }
            }

            try
            {
                await Http2Helper.EmitSyntheticResponseAsync(sessionArgs, streamId, connectionState, clientStream,
                    cancellationToken,
                    wireBody: eagerWireBody is { } bytes
                        ? (ReadOnlyMemory<byte>?)bytes.AsMemory(0, eagerWireBodyLength)
                        : null);
            }
            finally
            {
                // The wire body is consumed by the emitter; return the rental even when emission throws.
                if (eagerWireBodyRented is { } rented)
                    ArrayPool<byte>.Shared.Return(rented);
            }

            if (restoreResponseVersionAfterEmit)
                sessionArgs.HttpClient.Response.HttpVersion = HttpHeader.Version11;

            // Refuse to pool a socket that still has unread bytes in HttpStream's buffer — residual
            // framing (pipelined bytes, trailers, CL mismatch). Always close; do not special-case
            // IsFastPath (pooling with unread bytes corrupts the next keep-alive exchange).
            if (connection?.Stream is Helpers.HttpStream httpStream && httpStream.DataAvailable)
                closeConnection = true;
        }
        catch (Exception ex) when (allowReplay && reusedConnection
                                   && ex is RetryableServerConnectionException
                                   && !streamToken.IsCancellationRequested
                                   && CanReplayBridgeRequest(sessionArgs, requestBodyChannel))
        {
            // Stale pooled keep-alive socket: nothing reached the client, replay once on a fresh connection.
            closeConnection = true;
            replayRequested = true;
            result = BridgeAttemptResult.ReplayStale;
        }
        catch (Exception ex)
        {
            closeConnection = true;

            // A stream/connection cancellation (RST_STREAM, GOAWAY, or the client connection itself ending)
            // is an expected teardown path, not a bug - and the client is not waiting for an error response
            // in that case either. Classify via ReportException so idle peer closes (IOException) stay
            // Debug while unexpected failures remain Error.
            if (!cancellationToken.IsCancellationRequested)
            {
                ProxyDiagnostics.ReportException(logger,
                    $"HTTP/2-to-HTTP/1.1 bridge origin round trip failed for stream {streamId}",
                    new ProxyHttpException(
                        $"HTTP/2-to-HTTP/1.1 bridge origin round trip failed for stream {streamId}", ex,
                        sessionArgs));

                try
                {
                    if (!sessionArgs.HttpClient.Response.Locked)
                    {
                        // headers not sent yet - answer with a clean synthetic error response, matching how
                        // a normal forwarded request that fails to connect/negotiate is reported elsewhere
                        // (see the ProxyConnectException call sites in Http2NegotiationHandler).
                        OriginFailureResponses.Apply(sessionArgs, ex);
                        await Http2Helper.EmitSyntheticResponseAsync(sessionArgs, streamId, connectionState,
                            clientStream, CancellationToken.None);
                    }
                    else
                    {
                        // headers (and maybe part of the body) already reached the client before the origin
                        // round trip failed (e.g. the origin dropped the connection mid-body) - an
                        // already-sent HEADERS frame cannot be replaced, so the best this can do is tell the
                        // client the stream ended abnormally instead of silently truncating the body.
                        // Queue through the FIFO so RST cannot overtake still-queued HEADERS/DATA.
                        Http2Helper.QueueRstStreamFrame(connectionState, clientStream, streamId,
                            Http2ErrorCode.InternalError);
                    }
                }
                catch (Exception clientErrorFrameEx)
                {
                    // best-effort error reporting only - if the client connection itself is already gone
                    // there is nothing further to do; Http2Helper.SendHttp2's own teardown handles cleanup.
                    ProxyDiagnostics.ReportCaught(logger,
                        "Http2ToHttp11Bridge best-effort client error frame failed", clientErrorFrameEx);
                }
            }
        }
        finally
        {
            // Wire translation is local to the origin send/receive above. Restore before AfterResponse
            // so session observers / traffic tape still see the client protocol (H2↔H1.1).
            request.HttpVersion = clientHttpVersion;

            if (connection != null) await TcpConnectionFactory.Release(connection, closeConnection);

            // Finalize (AfterResponse + Dispose) this stream immediately rather than deferring to connection
            // teardown: unlike a normally forwarded request, a bridged stream's response never flows through
            // CopyHttp2FrameAsync's isClient=false direction, so the generic "both directions closed"
            // bookkeeping there never observes it - without this, the stream would only ever be finalized
            // once the whole (potentially long-lived, multiplexed) h2 connection itself ends.
            // Http2StreamState.FinalizedFlag (checked inside FinalizeStreamAsync) makes this race-safe
            // against RST_STREAM/GOAWAY teardown finalizing the very same stream first.
            // A pending replay defers finalization to the replay attempt.
            if (!replayRequested && connectionState.TryTakeStream(streamId, out var finalStreamState))
            {
                connectionState.ClientSendFlow.RemoveStream(streamId);
                connectionState.ServerSendFlow.RemoveStream(streamId);
                await Http2Helper.FinalizeStreamAsync(finalStreamState,
                    args => OnAfterResponse(args), logger);
            }
        }

        return result;
    }

    /// <summary>
    ///     webtransport over HTTP/1.1 (RFC 9297): send <c>Upgrade: webtransport</c> with
    ///     <c>Capsule-Protocol: ?1</c> to the origin and return the connection after a 101.
    ///     The caller then relays capsule bytes unchanged.
    /// </summary>
    private async Task<TcpServerConnection?> OpenWebTransportHttp11Async(
        SessionEventArgs sessionArgs, string remoteHostName, int remotePort, CancellationToken cancellationToken)
    {
        var request = sessionArgs.HttpClient.Request;
        var capsule = request.Headers.GetFirstHeader("capsule-protocol")?.Value;
        if (capsule != null && !string.Equals(capsule, "?1", StringComparison.Ordinal))
        {
            sessionArgs.GenericResponse("capsule-protocol must be ?1", HttpStatusCode.BadRequest);
            return null;
        }

        var customUpStreamProxy = sessionArgs.CustomUpStreamProxy;
        if (customUpStreamProxy == null && GetCustomUpStreamProxyFunc != null)
            customUpStreamProxy = await GetCustomUpStreamProxyFunc(sessionArgs);
        sessionArgs.CustomUpStreamProxyUsed = customUpStreamProxy;

        var (host, port) = request.GetOriginHostPort(remotePort);
        if (string.IsNullOrEmpty(host))
        {
            host = remoteHostName;
            port = remotePort;
        }

        var isHttps = request.IsHttps;
        var opened = await TcpConnectionFactory.GetServerConnection(this, host, port,
            HttpHeader.Version11, isHttps, SslExtensions.Http11ProtocolAsList, false, sessionArgs,
            sessionArgs.HttpClient.UpStreamEndPoint ?? UpStreamEndPoint,
            customUpStreamProxy ?? (isHttps ? UpStreamHttpsProxy : UpStreamHttpProxy),
            true, false, cancellationToken, host, port)
            ?? throw new InvalidOperationException(
                $"Failed to open HTTP/1.1 to '{host}:{port}' for WebTransport.");

        var path = request.RequestUri.PathAndQuery;
        if (string.IsNullOrEmpty(path))
            path = "/";
        if (HttpHeaderHygiene.ContainsForbiddenDelimiter(path))
            throw new InvalidOperationException("Request path contains CR, LF, or NUL.");
        var authority = request.Host
            ?? (request.Authority.Length > 0 ? request.Authority.GetString() : null)
            ?? $"{host}:{port}";
        if (HttpHeaderHygiene.ContainsForbiddenDelimiter(authority))
            throw new InvalidOperationException("Authority contains CR, LF, or NUL.");

        var sb = new StringBuilder();
        sb.Append($"GET {path} HTTP/1.1\r\n");
        sb.Append($"Host: {authority}\r\n");
        sb.Append("Connection: Upgrade\r\n");
        sb.Append("Upgrade: webtransport\r\n");
        sb.Append("Capsule-Protocol: ?1\r\n\r\n");
        var bytes = Encoding.ASCII.GetBytes(sb.ToString());
        await opened.Stream.WriteAsync(bytes, cancellationToken);
        await opened.Stream.FlushAsync(cancellationToken);

        var statusLine = await ReadLineAsync(opened.Stream, cancellationToken);
        if (!TryParseHttp11StatusLine(statusLine, out var status) || status != 101)
        {
            sessionArgs.GenericResponse(
                $"WebTransport upgrade failed: {statusLine ?? "no response from origin"}",
                status > 0 ? (HttpStatusCode)status : HttpStatusCode.BadGateway);
            await TcpConnectionFactory.Release(opened, true);
            return null;
        }

        while (await ReadLineAsync(opened.Stream, cancellationToken) is { Length: > 0 })
        {
            // Drain origin response headers. Capsules follow the blank line.
        }

        return opened;
    }

    private async Task<TcpServerConnection> OpenConnectTcpOriginAsync(
        SessionEventArgs sessionArgs, string remoteHostName, int remotePort,
        CancellationToken cancellationToken)
    {
        var customUpStreamProxy = sessionArgs.CustomUpStreamProxy;
        if (customUpStreamProxy == null && GetCustomUpStreamProxyFunc != null)
            customUpStreamProxy = await GetCustomUpStreamProxyFunc(sessionArgs);
        sessionArgs.CustomUpStreamProxyUsed = customUpStreamProxy;

        var request = sessionArgs.HttpClient.Request;
        var (host, port) = request.GetOriginHostPort(remotePort);
        if (string.IsNullOrEmpty(host))
        {
            host = remoteHostName;
            port = remotePort;
        }

        var opened = await TcpConnectionFactory.GetServerConnection(this, host, port,
            HttpHeader.Version11, false, null, true, sessionArgs,
            sessionArgs.HttpClient.UpStreamEndPoint ?? UpStreamEndPoint,
            customUpStreamProxy ?? UpStreamHttpProxy, true, false, cancellationToken, host, port);
        return opened ?? throw new InvalidOperationException(
            $"Failed to open a TCP connection to '{host}:{port}' for connect-tcp.");
    }

    private async Task EstablishConnectTcpAndRelayAsync(
        SessionEventArgs sessionArgs, Http2StreamContext ctx, Http2StreamState streamState,
        Stream originStream, CancellationToken cancellationToken)
    {
        var response200 = new Response
        {
            HttpVersion = HttpHeader.Version20,
            StatusCode = 200,
            StatusDescription = "OK"
        };
        sessionArgs.HttpClient.Response = response200;
        await OnBeforeResponse(sessionArgs);
        var intercepted = sessionArgs.HttpClient.Response;
        if (!ReferenceEquals(intercepted, response200) || intercepted.StatusCode is < 200 or >= 300)
        {
            await Http2Helper.EmitSyntheticResponseAsync(sessionArgs, ctx.StreamId,
                ctx.ConnectionState, ctx.ClientStream, cancellationToken);
            return;
        }

        if (!sessionArgs.IsTransparent && !sessionArgs.IsSocks && !string.IsNullOrEmpty(ViaHeaderPseudonym))
            AddViaHeader(response200.Headers, HttpHeader.Version11, ViaHeaderPseudonym);

        sessionArgs.RespondStreaming(response200, async (bodyStream, ct) =>
        {
            using var relayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var toOriginTask = RelayChannelToStreamAsync(
                streamState.InboundTunnelChannel!.Reader, originStream, sessionArgs, relayCts.Token).AsTask();
            var toClientTask = RelayStreamToClientAsync(originStream, bodyStream, sessionArgs, ct).AsTask();
            await Task.WhenAny(toOriginTask, toClientTask);
            await relayCts.CancelAsync();
            try { originStream.Close(); }
            catch (Exception closeEx)
            {
                ProxyDiagnostics.ReportCaught(logger,
                    "connect-tcp best-effort origin close", closeEx);
            }

            await Task.WhenAll(
                toOriginTask.ContinueWith(_ => { }, TaskScheduler.Default),
                toClientTask.ContinueWith(_ => { }, TaskScheduler.Default));
        });

        await Http2Helper.EmitSyntheticResponseAsync(sessionArgs, ctx.StreamId,
            ctx.ConnectionState, ctx.ClientStream, cancellationToken);
    }

    /// <summary>
    ///     Implements the RFC 8441 h2-client → HTTP/1.1-origin WebSocket tunnel. Opens a dedicated
    ///     HTTP/1.1 TCP connection to the origin, performs the WebSocket upgrade handshake (GET +
    ///     Upgrade: websocket), and if the origin responds 101, signals the h2 client with 200 OK and
    ///     relays DATA frames bidirectionally until either side closes. Uses <c>RespondStreaming</c>
    ///     so the 200 HEADERS frame carries no END_STREAM and the h2 stream stays open for DATA relay;
    ///     END_STREAM is sent automatically when the streaming body completes.
    /// </summary>
    private async Task RunExtendedConnectTunnelAsync( // NOSONAR S3776 -- This protocol/state-machine path shares mutable parsing or transport state; splitting it further would create disproportionate regression risk.
        SessionEventArgs sessionArgs,
        Http2StreamContext ctx,
        Http2StreamState streamState,
        string remoteHostName, int remotePort,
        string? connectHost, int? connectPort,
        CancellationToken connectionToken)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            connectionToken, streamState.Cancellation.Token);
        var cancellationToken = linkedCts.Token;

        TcpServerConnection? connection = null;

        try
        {
            if (ExtendedConnectProtocols.IsConnectUdp(sessionArgs.HttpClient.Request.ExtendedConnectProtocol))
            {
                await RunConnectUdpOnListenerAsync(sessionArgs, ctx, streamState, cancellationToken);
                return;
            }

            if (ExtendedConnectProtocols.IsWebTransport(sessionArgs.HttpClient.Request.ExtendedConnectProtocol))
            {
                connection = await OpenWebTransportHttp11Async(sessionArgs, remoteHostName, remotePort, cancellationToken);
                if (connection == null)
                {
                    await Http2Helper.EmitSyntheticResponseAsync(sessionArgs, ctx.StreamId,
                        ctx.ConnectionState, ctx.ClientStream, cancellationToken);
                    return;
                }
                await EstablishConnectTcpAndRelayAsync(sessionArgs, ctx, streamState, connection.Stream, cancellationToken);
                return;
            }

            if (ExtendedConnectProtocols.IsConnectTcp(sessionArgs.HttpClient.Request.ExtendedConnectProtocol))
            {
                connection = await OpenConnectTcpOriginAsync(sessionArgs, remoteHostName, remotePort, cancellationToken);
                await EstablishConnectTcpAndRelayAsync(sessionArgs, ctx, streamState, connection.Stream, cancellationToken);
                return;
            }

            var customUpStreamProxy = sessionArgs.CustomUpStreamProxy;
            if (customUpStreamProxy == null && GetCustomUpStreamProxyFunc != null)
                customUpStreamProxy = await GetCustomUpStreamProxyFunc(sessionArgs);
            sessionArgs.CustomUpStreamProxyUsed = customUpStreamProxy;

            // Use the :scheme pseudo-header to decide whether TLS is needed toward the origin,
            // matching how the normal bridge round-trip handler uses the request's IsHttps flag.
            var isHttps = sessionArgs.HttpClient.Request.IsHttps;
            connection = await TcpConnectionFactory.GetServerConnection(this,
                remoteHostName, remotePort,
                HttpHeader.Version11, isHttps, SslExtensions.Http11ProtocolAsList, false,
                sessionArgs, sessionArgs.HttpClient.UpStreamEndPoint ?? UpStreamEndPoint,
                customUpStreamProxy ?? UpStreamHttpsProxy, false, false, cancellationToken,
                connectHost, connectPort)
                ?? throw new InvalidOperationException(
                    $"Failed to establish an HTTP/1.1 connection to '{remoteHostName}:{remotePort}' for RFC 8441 tunnel.");

            // Build and send the WebSocket upgrade request toward the h1 origin.
            var request = sessionArgs.HttpClient.Request;
            if (HttpHeaderHygiene.ContainsForbiddenDelimiter(request.RequestUri.PathAndQuery))
                throw new InvalidOperationException("Request path contains CR, LF, or NUL.");
            var wsKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
            var sb = new StringBuilder();
            sb.Append($"GET {request.RequestUri.PathAndQuery} HTTP/1.1\r\n");
            // Prefer the :authority pseudo-header value (already parsed into Request.Authority by
            // Http2Helper) for the Host header, falling back to the connect target identity.
            var authorityStr = request.Host
                ?? (request.Authority.Length > 0 ? request.Authority.GetString() : null)
                ?? $"{remoteHostName}:{remotePort}";
            if (HttpHeaderHygiene.ContainsForbiddenDelimiter(authorityStr))
                throw new InvalidOperationException("Authority contains CR, LF, or NUL.");
            sb.Append($"Host: {authorityStr}\r\n");
            sb.Append("Upgrade: websocket\r\n");
            sb.Append("Connection: Upgrade\r\n");
            sb.Append($"Sec-WebSocket-Key: {wsKey}\r\n");
            sb.Append("Sec-WebSocket-Version: 13\r\n");

            // Forward application headers from the extended CONNECT request (e.g. subprotocol,
            // authorization), skipping pseudo-headers and hop-by-hop headers that are specific to
            // the h2 request or that we are setting ourselves above.
            foreach (var header in request.Headers)
            {
                var lname = header.Name.ToLowerInvariant();
                if (lname.StartsWith(':') || lname == "host" || lname == "upgrade" ||
                    lname == "connection" || lname == "sec-websocket-key" ||
                    lname == "sec-websocket-version")
                    continue;
                HttpHeaderHygiene.ThrowIfForbidden(header.Name, header.Value);
                sb.Append($"{header.Name}: {header.Value}\r\n");
            }

            sb.Append("\r\n");
            var upgradeRequestBytes = Encoding.ASCII.GetBytes(sb.ToString());
            await connection.Stream.WriteAsync(upgradeRequestBytes, cancellationToken);
            await connection.Stream.FlushAsync(cancellationToken);

            // Read origin's response line + headers.
            var responseLine = await ReadLineAsync(connection.Stream, cancellationToken);
            bool validStatusLine = TryParseHttp11StatusLine(responseLine, out int statusCode);
            if (!validStatusLine || statusCode != 101)
            {
                sessionArgs.GenericResponse(
                    $"WebSocket upgrade failed: {responseLine ?? "no response from origin"}",
                    validStatusLine ? (HttpStatusCode)statusCode : HttpStatusCode.BadGateway);
                await Http2Helper.EmitSyntheticResponseAsync(sessionArgs, ctx.StreamId,
                    ctx.ConnectionState, ctx.ClientStream, cancellationToken);
                return;
            }

            // Parse and validate the origin's upgrade response, and retain negotiated
            // WebSocket options that must be translated back to the h2 client.
            var upgradeResponseHeaders = new HeaderCollection();
            int upgradeHeaderBytes = 0;
            int upgradeHeaderCount = 0;
            var maxUpgradeHeaders = ResourceLimits.MaxHeaderCount;
            var maxUpgradeHeaderBytes = (int)Math.Min(int.MaxValue, ResourceLimits.MaxHeaderAggregateBytes);
            string? headerLine;
            while ((headerLine = await ReadLineAsync(connection.Stream, cancellationToken)) is { Length: > 0 })
            {
                upgradeHeaderBytes += headerLine.Length + 2;
                if (++upgradeHeaderCount > maxUpgradeHeaders || upgradeHeaderBytes > maxUpgradeHeaderBytes)
                {
                    ProxyLog.LimitExceeded(logger, LimitId.UpgradeHandshakeHeaders, PolicyMode.Enforce,
                        upgradeHeaderCount > maxUpgradeHeaders ? upgradeHeaderCount : upgradeHeaderBytes,
                        upgradeHeaderCount > maxUpgradeHeaders ? maxUpgradeHeaders : maxUpgradeHeaderBytes,
                        "upgrade failed");
                    throw new InvalidDataException("WebSocket upgrade response headers exceeded safety limits.");
                }

                int colon = headerLine.IndexOf(':');
                if (colon <= 0) continue;
                upgradeResponseHeaders.AddHeader(
                    headerLine.Substring(0, colon).Trim(),
                    headerLine.Substring(colon + 1).Trim());
            }

            var upgrade = upgradeResponseHeaders.GetFirstHeader("Upgrade")?.Value;
            var responseConnection = upgradeResponseHeaders.GetFirstHeader("Connection")?.Value;
            var expectedAccept = WebSocketHandshake.ComputeAccept(wsKey);
            var actualAccept = upgradeResponseHeaders.GetFirstHeader("Sec-WebSocket-Accept")?.Value;
            if (!string.Equals(actualAccept, expectedAccept, StringComparison.Ordinal) ||
                !string.Equals(upgrade, "websocket", StringComparison.OrdinalIgnoreCase) ||
                responseConnection == null ||
                !responseConnection.Split(',').Any(token =>
                    string.Equals(token.Trim(), "upgrade", StringComparison.OrdinalIgnoreCase)))
            {
                sessionArgs.GenericResponse(
                    "WebSocket upgrade failed: origin returned an invalid RFC 6455 handshake.",
                    HttpStatusCode.BadGateway);
                await Http2Helper.EmitSyntheticResponseAsync(sessionArgs, ctx.StreamId,
                    ctx.ConnectionState, ctx.ClientStream, cancellationToken);
                return;
            }

            // Capture the origin stream before the lambda so the closure does not accidentally
            // capture the local `connection` variable which may be reassigned on later iterations.
            var originStreamForRelay = connection.Stream;

            // Prepare a 200 OK streaming response (RFC 8441 §4): the HEADERS frame must NOT carry
            // END_STREAM so the stream stays open for DATA relay. RespondStreaming achieves this
            // naturally - the stream writer stays open until the relay below completes, at which
            // point EmitSyntheticResponseAsync calls CompleteAsync() and sends END_STREAM.
            var response200 = new Response
            {
                HttpVersion = HttpHeader.Version20,
                StatusCode = 200,
                StatusDescription = "OK"
            };

            // Preserve origin-negotiated WebSocket options on the extended CONNECT response.
            foreach (var name in new[] { "Sec-WebSocket-Protocol", "Sec-WebSocket-Extensions" })
            {
                foreach (var header in upgradeResponseHeaders.GetHeaders(name) ?? Enumerable.Empty<HttpHeader>())
                    response200.Headers.AddHeader(header.Name.ToLowerInvariant(), header.Value);
            }

            sessionArgs.HttpClient.Response = response200;
            await OnBeforeResponse(sessionArgs);
            var interceptedResponse = sessionArgs.HttpClient.Response;
            if (!ReferenceEquals(interceptedResponse, response200) ||
                interceptedResponse.StatusCode is < 200 or >= 300)
            {
                // A BeforeResponse subscriber denied or replaced the tunnel response.
                // Emit that response normally and never start the byte relay.
                await Http2Helper.EmitSyntheticResponseAsync(sessionArgs, ctx.StreamId,
                    ctx.ConnectionState, ctx.ClientStream, cancellationToken);
                return;
            }

            if (!sessionArgs.IsTransparent && !sessionArgs.IsSocks &&
                !string.IsNullOrEmpty(ViaHeaderPseudonym))
            {
                // The origin response being translated was HTTP/1.1, so Via records 1.1 even
                // though the response sent to the client is represented as h2 HEADERS.
                AddViaHeader(response200.Headers, HttpHeader.Version11, ViaHeaderPseudonym);
            }

            sessionArgs.RespondStreaming(response200, async (bodyStream, ct) =>
            {
                using var relayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var relayCt = relayCts.Token;

                // Task A: writes inbound DATA to the origin, in order. The sink was installed before this
                // task started, so payloads that arrived during the handshake are already queued.
                Task toOriginTask;
                if (streamState.OriginSink is { } originSink)
                {
                    originSink.Attach(originStreamForRelay, sessionArgs, relayCt);
                    toOriginTask = originSink.Completed;
                }
                else
                {
                    toOriginTask = RelayChannelToStreamAsync(
                        streamState.InboundTunnelChannel!.Reader, originStreamForRelay, sessionArgs, relayCt)
                        .AsTask();
                }

                // Task B: reads the origin's raw TCP bytes and forwards them to the h2 client.
                // Uses CancellationToken.None for the source read and closes the socket below to
                // unblock a pending ReadAsync immediately. Token cancellation alone would throw
                // OperationCanceledException from HttpStream.FillBufferAsync without poisoning the
                // stream, but closing the socket is a more reliable exit signal for this relay
                // (avoids racing cancel against data that still needs to be echoed).
                var toClientTask = RelayStreamToClientAsync(originStreamForRelay, bodyStream, sessionArgs, ct)
                    .AsTask();

                await Task.WhenAny(toOriginTask, toClientTask);
                await relayCts.CancelAsync();

                // Close the origin socket to unblock any pending socket ReadAsync in
                // toClientTask immediately rather than relying on the cancellation-token
                // callback chain, which HttpStream can be slow to propagate.
                try { originStreamForRelay.Close(); }
                catch (Exception closeEx)
                {
                    // Best-effort close used only to unblock the pending relay read.
                    ProxyDiagnostics.ReportCaught(logger,
                        "Http2ToHttp11Bridge best-effort origin stream close during WebSocket relay", closeEx);
                }

                await Task.WhenAll(
                    toOriginTask.ContinueWith(_ => { }, TaskScheduler.Default),
                    toClientTask.ContinueWith(_ => { }, TaskScheduler.Default));
            });

            await Http2Helper.EmitSyntheticResponseAsync(sessionArgs, ctx.StreamId,
                ctx.ConnectionState, ctx.ClientStream, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                ProxyDiagnostics.ReportException(logger,
                    $"RFC 8441 WebSocket tunnel error for stream {ctx.StreamId}",
                    new ProxyHttpException(
                        $"RFC 8441 WebSocket tunnel error for stream {ctx.StreamId}", ex, sessionArgs));

                try
                {
                    if (!sessionArgs.HttpClient.Response.Locked)
                    {
                        OriginFailureResponses.Apply(sessionArgs, ex);
                        await Http2Helper.EmitSyntheticResponseAsync(sessionArgs, ctx.StreamId,
                            ctx.ConnectionState, ctx.ClientStream, CancellationToken.None);
                    }
                    else
                    {
                        Http2Helper.QueueRstStreamFrame(ctx.ConnectionState, ctx.ClientStream,
                            ctx.StreamId, Http2ErrorCode.InternalError);
                    }
                }
                catch (Exception rstEx)
                {
                    // best-effort only
                    ProxyDiagnostics.ReportCaught(logger,
                        "Http2ToHttp11Bridge best-effort RST_STREAM after WebSocket relay failure", rstEx);
                }
            }
        }
        finally
        {
            // Always close WebSocket tunnel connections - they are stateful and cannot be pooled.
            if (connection != null)
                await TcpConnectionFactory.Release(connection, close: true);

            // Unblock whichever inbound path this tunnel used.
            streamState.OriginSink?.CompleteInput();
            streamState.InboundTunnelChannel?.Writer.TryComplete();

            // Finalize this stream immediately (same as RunHttp2ToHttp11BridgeRoundTripAsync) because
            // the bridged response never flows through CopyHttp2FrameAsync's isClient=false direction.
            if (ctx.ConnectionState.TryTakeStream(ctx.StreamId, out var finalStreamState))
            {
                ctx.ConnectionState.ClientSendFlow.RemoveStream(ctx.StreamId);
                ctx.ConnectionState.ServerSendFlow.RemoveStream(ctx.StreamId);
                await Http2Helper.FinalizeStreamAsync(finalStreamState,
                    args => OnAfterResponse(args), logger);
            }
        }
    }

    /// <summary>
    ///     Reads <see cref="ReadOnlyMemory{T}"/> chunks from <paramref name="reader"/> and writes
    ///     each one to <paramref name="destination"/> until the channel completes or the token fires.
    /// </summary>
    private static async ValueTask RelayChannelToStreamAsync(
        ChannelReader<ReadOnlyMemory<byte>> reader,
        Stream destination,
        SessionEventArgs sessionArgs,
        CancellationToken cancellationToken)
    {
        await foreach (var chunk in reader.ReadAllAsync(cancellationToken))
        {
            if (chunk.IsEmpty) continue;
            var writeVt = destination.WriteAsync(chunk, cancellationToken);
            if (!writeVt.IsCompletedSuccessfully)
                await writeVt.ConfigureAwait(false);
            // Flush kept (measure-gated removal only — plan W2).
            var flushVt = destination.FlushAsync(cancellationToken);
            if (!flushVt.IsCompletedSuccessfully)
                await flushVt.ConfigureAwait(false);
            if (MemoryMarshal.TryGetArray(chunk, out var segment) && segment.Array != null)
                sessionArgs.OnDataSent(segment.Array, segment.Offset, segment.Count);
        }
    }

    /// <summary>
    ///     Reads raw bytes from <paramref name="source"/> until it signals EOF (socket closed or
    ///     read returns 0) and writes each chunk to <paramref name="destination"/> as h2 DATA frames.
    ///     <para>
    ///         <see cref="CancellationToken.None"/> is intentionally passed to
    ///         <see cref="Stream.ReadAsync(System.Memory{byte}, CancellationToken)"/>: the caller
    ///         closes the socket explicitly to unblock the pending read. Relying on token
    ///         cancellation alone can race with arriving data that still needs to be echoed.
    ///     </para>
    /// </summary>
    internal static async ValueTask RelayStreamToClientAsync(
        Stream source,
        Stream destination,
        SessionEventArgs sessionArgs,
        CancellationToken writeCancellationToken)
    {
        var buf = ArrayPool<byte>.Shared.Rent(16384);
        try
        {
            while (true)
            {
                int read;
                try
                {
                    var readVt = source.ReadAsync(buf.AsMemory(0, 16384), CancellationToken.None);
                    if (readVt.IsCompletedSuccessfully)
                        read = readVt.Result;
                    else
                        read = await readVt.ConfigureAwait(false);
                }
                catch (Exception readEx)
                {
                    ProxyDiagnostics.ReportCaught(ProxyDiagnostics.Logger,
                        "Http2ToHttp11Bridge relay read ended (socket closed or disposed)", readEx);
                    break; // socket closed or disposed while the read was pending
                }

                if (read == 0) break;

                try
                {
                    var writeVt = destination.WriteAsync(buf.AsMemory(0, read), writeCancellationToken);
                    if (!writeVt.IsCompletedSuccessfully)
                        await writeVt.ConfigureAwait(false);
                    if (StreamExtensions.RequiresExplicitFlush(destination))
                    {
                        var flushVt = destination.FlushAsync(writeCancellationToken);
                        if (!flushVt.IsCompletedSuccessfully)
                            await flushVt.ConfigureAwait(false);
                    }

                    sessionArgs.OnDataReceived(buf, 0, read);
                }
                catch (Exception writeEx)
                {
                    ProxyDiagnostics.ReportCaught(ProxyDiagnostics.Logger,
                        "Http2ToHttp11Bridge relay write ended (client disconnected or cancelled)", writeEx);
                    break; // h2 client disconnected or write was cancelled
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    /// <summary>
    ///     Reads one CRLF- or LF-terminated line from <paramref name="stream"/>, returning
    ///     <see langword="null"/> on EOF. Used to parse the origin's HTTP/1.1 response line and headers.
    /// </summary>
    private static async Task<string?> ReadLineAsync(Stream stream, CancellationToken cancellationToken)
    {
        var sb = new StringBuilder();
        var oneByte = new byte[1];
        while (true)
        {
            var r = await stream.ReadAsync(oneByte.AsMemory(), cancellationToken);
            if (r == 0) return sb.Length > 0 ? sb.ToString() : null;
            var c = (char)oneByte[0];
            if (c == '\n') return sb.ToString().TrimEnd('\r');
            sb.Append(c);
            if (sb.Length > 16 * 1024)
                throw new InvalidDataException("HTTP/1.1 response line exceeded the maximum length.");
        }
    }

    private static readonly char[] separator = new[] { ' ' };

    /// <summary>
    ///     Eager-buffer known-CL bodies up to min(64 KiB, <paramref name="maxBufferedBodyBytes" />).
    ///     Matches H1 terminate coalesce budget so lossy 64 KiB GETs materialize once and
    ///     <see cref="Http2Helper.EmitSyntheticResponseAsync"/> can flatten HEADERS+DATA (shim pays
    ///     delayMs per read — streaming 16 KiB fills tax ~4 extra trips vs one buffered response).
    /// </summary>
    private static int EagerBufferBodyThreshold(int maxBufferedBodyBytes) =>
        Math.Min(64 * 1024, Math.Max(0, maxBufferedBodyBytes));

    /// <summary>
    ///     Reads <paramref name="bodyLength"/> origin bytes. When <paramref name="usePooledBody"/> is set,
    ///     the <see cref="ArrayPool{T}.Shared"/> rental is returned if <see cref="Stream.ReadAsync"/> throws
    ///     or the origin ends before the declared length. On success the caller owns the buffer.
    /// </summary>
    internal static async Task<(byte[] Buffer, bool Pooled)> ReadEagerOriginBodyAsync(
        Stream origin, int bodyLength, bool usePooledBody, CancellationToken cancellationToken)
    {
        var bodyBytes = usePooledBody
            ? ArrayPool<byte>.Shared.Rent(bodyLength)
            : new byte[bodyLength];
        var returnToPool = usePooledBody;
        try
        {
            var offset = 0;
            while (offset < bodyLength)
            {
                var read = await origin.ReadAsync(bodyBytes.AsMemory(offset, bodyLength - offset), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                    break;
                offset += read;
            }

            if (offset != bodyLength)
            {
                // Short read: do not pool — framing is ambiguous. Nothing has reached the client
                // yet, so fail the exchange instead of rewriting the length.
                throw new IOException(
                    $"Origin response body ended after {offset} of {bodyLength} declared bytes.");
            }

            returnToPool = false;
            return (bodyBytes, usePooledBody);
        }
        finally
        {
            if (returnToPool)
                ArrayPool<byte>.Shared.Return(bodyBytes);
        }
    }

    private static bool TryParseHttp11StatusLine(string? line, out int statusCode)
    {
        statusCode = 0;
        if (line == null) return false;

        var parts = line.Split(separator, 3, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 &&
               string.Equals(parts[0], "HTTP/1.1", StringComparison.OrdinalIgnoreCase) &&
               parts[1].Length == 3 &&
               int.TryParse(parts[1], out statusCode) &&
               statusCode is >= 100 and <= 999;
    }

    /// <summary>
    ///     Renames every header in <paramref name="headers" /> to its lowercase form in place, preserving values
    ///     and relative order. <see cref="HttpHeader.NameData" /> is get-only, so each header is removed and
    ///     re-added rather than mutated - safe here because <see cref="HeaderCollection" />'s name lookups are
    ///     already case-insensitive (see its <c>StringComparer.OrdinalIgnoreCase</c> dictionaries), so no other
    ///     header access is affected by the rename.
    /// </summary>
    private static void LowercaseHeaderNames(HeaderCollection headers)
    {
        // Fast path: origin already sent lowercase names (common for modern server stacks).
        // Use foreach on HeaderCollection (struct enumerator) — LINQ Any/Select boxes IEnumerator.
        var needsRename = false;
        foreach (var header in headers) // NOSONAR S3267 -- Explicit loop avoids LINQ enumerator allocation on hot path.
        {
            if (HeaderNameDataHasUpperCaseAscii(header.NameData))
            {
                needsRename = true;
                break;
            }
        }

        if (!needsRename)
            return;

        // Rare mixed-case path: rewrite NameData via ASCII byte copy (no string.ToLowerInvariant).
        var renamed = new List<HttpHeader>(8);
        foreach (var header in headers)
        {
            var nameData = header.NameData;
            if (HeaderNameDataHasUpperCaseAscii(nameData))
                nameData = AsciiToLowerByteString(nameData);
            renamed.Add(new HttpHeader(nameData, header.ValueData));
        }

        headers.Clear();
        foreach (var header in renamed)
            headers.AddHeader(header);
    }

    private static bool IsH2BridgeLiteMethod(string? method) =>
        method is not null
        && (method.Equals("GET", StringComparison.OrdinalIgnoreCase)
            || method.Equals("HEAD", StringComparison.OrdinalIgnoreCase)
            || method.Equals("DELETE", StringComparison.OrdinalIgnoreCase)
            || method.Equals("OPTIONS", StringComparison.OrdinalIgnoreCase));

    private static bool HeaderNameDataHasUpperCaseAscii(ByteString name)
    {
        var span = name.Span;
        for (var i = 0; i < span.Length; i++)
        {
            if (span[i] is >= (byte)'A' and <= (byte)'Z')
                return true;
        }

        return false;
    }

    private static ByteString AsciiToLowerByteString(ByteString name)
    {
        var span = name.Span;
        var buf = new byte[span.Length];
        for (var i = 0; i < span.Length; i++)
        {
            var c = span[i];
            buf[i] = c is >= (byte)'A' and <= (byte)'Z' ? (byte)(c + 32) : c;
        }

        return new ByteString(buf);
    }
}
