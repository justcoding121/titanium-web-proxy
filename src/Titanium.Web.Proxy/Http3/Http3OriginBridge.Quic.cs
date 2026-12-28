#pragma warning disable CA1416
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Quic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Exceptions;
using Titanium.Web.Proxy.Extensions;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Http3.Qpack;
using Titanium.Web.Proxy.Logging;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.Network.Quic;
using Titanium.Web.Proxy.Network.Tcp;
using Titanium.Web.Proxy.Options;

namespace Titanium.Web.Proxy.Http3;

/// <summary>
///     Handles forwarding an already-decoded inbound HTTP/3 request to the origin server, implementing
///     all necessary protocol bridges:
///     <list type="bullet">
///       <item><description>H3→H3: QUIC origin via <see cref="QuicConnectionPool" />.</description></item>
///       <item><description>H3→H2: TCP origin via <c>Http2OriginConnection</c>.</description></item>
///       <item><description>H3→H1.1: TCP origin via the normal HTTP/1.1 server pipeline.</description></item>
///     </list>
///     Protocol selection is delegated entirely to <see cref="ProxyServer.ResolveHttp3Origin" />;
///     callers that have a pre-resolved <see cref="Http3OriginRoute" /> should use the route-based
///     overload to avoid redundant cache/DNS lookups.
/// </summary>
internal static partial class Http3OriginBridge
{
    // H3 → H3 (QUIC)
    // ────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    ///     Sends the request to the origin over QUIC.
    /// </summary>
    /// <param name="connectHost">
    ///     The DNS name or IP used for the QUIC UDP socket. May be a SVCB TargetName distinct from
    ///     the origin authority.
    /// </param>
    /// <param name="sniHost">
    ///     The TLS SNI hostname and HTTP/3 <c>:authority</c> value — always the origin authority.
    /// </param>
    /// <param name="port">The QUIC port (may be an alternative port from Alt-Svc or SVCB).</param>
    /// <param name="isForcedH3">
    ///     When <see langword="true" />, QUIC failures are terminal (return 502); no TCP fallback.
    ///     When <see langword="false" /> (Auto policy), evict the stale cache entry and fall back to TCP.
    /// </param>
    /// <returns>True when a gateway status retry was staged and the caller should send the request again.</returns>
    private static async Task<bool> ForwardOverQuicAsync( // NOSONAR S3776 -- This protocol/state-machine path shares mutable parsing or transport state; splitting it further would create disproportionate regression risk.
        SessionEventArgs sessionArgs,
        ProxyServer server,
        string connectHost,
        string sniHost,
        int port,
        bool isForcedH3,
        ILogger logger,
        CancellationToken cancellationToken,
        Func<Response, CancellationToken, Task>? onInterimResponse = null,
        Func<Http3QuicStream, CancellationToken, Task>? copyRequestBody = null)
    {
        var request = sessionArgs.HttpClient.Request;
        var upStreamEndPoint = sessionArgs.HttpClient.UpStreamEndPoint ?? server.UpStreamEndPoint;

        // Mirror TcpConnectionFactory proxy-resolution logic.
        var upstreamProxy = sessionArgs.CustomUpStreamProxy;
        if (upstreamProxy == null && server.GetCustomUpStreamProxyFunc != null)
            upstreamProxy = await server.GetCustomUpStreamProxyFunc(sessionArgs);

        // Set BOTH fields so the TCP fallback path does not re-invoke GetCustomUpStreamProxyFunc.
        sessionArgs.CustomUpStreamProxy = upstreamProxy;
        sessionArgs.CustomUpStreamProxyUsed = upstreamProxy;
        upstreamProxy ??= server.UpStreamHttpsProxy;
        // Null unless the cluster sets a client certificate, CA, SNI, hostname, or accept-any option.
        var tlsMaterial = UpstreamTlsMaterial.For(sessionArgs.UpstreamHttpClient);
        var poolKey = QuicConnectionFactory.GetCacheKey(connectHost, port, sniHost, upstreamProxy, upStreamEndPoint,
            tlsMaterial?.Fingerprint);

        QuicServerConnection? quicConn = null;
        // When true, StreamBodyWriter owns originStream + quicConn release (do not dispose/release here).
        var streamHandedOff = false;
        // Invoked by StreamBodyWriter's finally, or by the outer finally if the writer never ran
        // (BeforeResponse replaced the response / cancellation before emit).
        Func<Task>? pendingHandoffRelease = null;
        // A pooled connection can go stale between requests: MsQuic's own (server-negotiated) idle
        // timeout is often shorter than QuicConnectionPool's bookkeeping window, and a silently
        // dead connection isn't reflected by QuicServerConnection.IsClosed until it's actually used.
        // If OpenRequestStreamAsync/write fails on a *reused* connection before anything has been
        // sent to the client, retrying with another connection is safe and avoids needlessly evicting
        // the H3 capability (and downgrading the origin to TCP) over a stale pooled connection.
        // Several retries may be needed: QuicConnectionPool can hand out more than one *different*
        // pooled connection before it is forced to fall through to a guaranteed-fresh one, and if a
        // whole browsing-idle gap elapsed, all of them may have gone stale together.
        var reused = false;
        var staleConnectionRetries = 0;
        var requestSent = false;

        try
        {
        while (true)
        {
        Http3QuicStream? originStream = null;
        try
        {
            // Pass the session so ServerCertificateValidationCallback is honoured. The factory's
            // default path supplies sessionArgs: null, which skips the user callback and rejects
            // any chain that is not already trusted by the OS (breaking MITM-test and custom-CA
            // deployments for every H3→H3 origin connect).
            if (staleConnectionRetries == 0
                && ShouldRaceTcp(sessionArgs, server, isForcedH3, poolKey))
            {
                // Cold QUIC origin: a handshake that never completes (UDP/443 dropped) must not hold the
                // request for the whole timeout while a working TCP path is available.
                var (racedConn, tcpWon) = await AcquireQuicRacingTcpAsync(
                    sessionArgs, server, logger,
                    new QuicRaceTarget
                    {
                        ConnectHost = connectHost,
                        SniHost = sniHost,
                        Port = port,
                        UpStreamEndPoint = upStreamEndPoint,
                        UpstreamProxy = upstreamProxy,
                        PoolKey = poolKey,
                        TlsMaterial = tlsMaterial,
                    },
                    cancellationToken);
                if (tcpWon)
                {
                    try
                    {
                        await FallbackToTcpOriginAsync(sessionArgs, server, logger, cancellationToken,
                            onInterimResponse);
                    }
                    catch (Exception tcpEx) when (tcpEx is not OperationCanceledException)
                    {
                        sessionArgs.HttpClient.Response = MakeBadGatewayResponse(tcpEx.Message);
                    }

                    return false;
                }

                quicConn = racedConn!; // non-null whenever TCP did not win
            }
            else
            {
                // Cold Auto-mode dial: requests queue behind one handshake. Passing the capability key lets those
                // waiters see the origin marked unreachable by the first failure and fall back to TCP at once,
                // instead of each serially paying its own doomed handshake. The key is only built when cold, so
                // a warm connection (the RPS case) allocates nothing extra.
                var coldCapabilityKey = !isForcedH3 && !server.QuicConnectionPool.HasLiveConnection(poolKey)
                    ? $"{sniHost}:{request.GetOriginHostPort(port).Port}"
                    : null;
                try
                {
                    quicConn = await server.QuicConnectionPool.GetOrCreateAsync(
                        connectHost, port, upStreamEndPoint, upstreamProxy,
                        (sender, certificate, chain, errors) =>
                            server.ValidateServerCertificate(sender, sessionArgs, certificate, chain, errors),
                        cancellationToken,
                        sniHost: sniHost,
                        failFastHandshake: !isForcedH3,
                        capabilityKey: coldCapabilityKey,
                        precomputedCacheKey: poolKey,
                        tlsMaterial: tlsMaterial);
                }
                catch (OperationCanceledException ex) when (coldCapabilityKey != null
                                                            && !cancellationToken.IsCancellationRequested)
                {
                    // The pool declined to dial because the origin was marked unreachable while this call
                    // queued. A failure, not a cancelled request: the TCP fallback below handles it.
                    throw new InvalidOperationException("QUIC unavailable: origin marked unreachable.", ex);
                }
            }

            reused = !quicConn.ClaimFirstUse();
            sessionArgs.Timing?.MarkConnectionReady(quicConn.Id, reused);
            // Multiplexed QUIC origin: bind metadata without SetConnection (TCP-only ownership API).
            // SetConnection on TCP fallback overwrites it if QUIC fails later in the loop.
            sessionArgs.HttpClient.BindUpstreamConnection(quicConn);

            originStream = await quicConn.OpenRequestStreamAsync(cancellationToken);

            // Do not start reading client DATA until the origin stream is open (stale-pool retry).
            Func<Http3QuicStream, CancellationToken, Task>? pendingCopy = null;
            byte[]? body = null;
            if (copyRequestBody != null && !request.IsBodyRead && !request.BodyAvailable)
            {
                pendingCopy = copyRequestBody;
            }
            else
            {
                // GetRequestBody() leaves plain bytes (EnsurePlainBodyAsync); CompressBody respects
                // BodyIsWireEncoded so eager wire buffers are not double-compressed.
                body = request.HasBody || request.BodyAvailable
                    ? request.CompressBodyAndUpdateContentLength()
                    : null;
            }

            // Use the origin authority (sniHost) for the :authority pseudo-header, not the connect host.
            var encodedHeaders = EncodeOriginRequestHeaders(quicConn, request, sniHost);
            var finOnHeaders = pendingCopy == null && body is not { Length: > 0 };
            await Http3Frame.WriteAsync(originStream, Http3FrameType.Headers, encodedHeaders,
                cancellationToken, completeWrites: finOnHeaders);
            // HEADERS are on the wire — client DATA may be consumed next; retry is no longer safe.
            requestSent = true;

            try
            {
                if (pendingCopy != null)
                {
                    await pendingCopy(originStream, cancellationToken);
                }
                else if (body is { Length: > 0 })
                {
                    await Http3Frame.WriteAsync(originStream, Http3FrameType.Data, body, cancellationToken,
                        completeWrites: true);
                }

                // Http3QuicStream WriteAsync may buffer; without Flush the peer can see the request hundreds of
                // ms late, so always Flush on every OS (skipping it on macOS measurably lowered RPS). When HEADERS/DATA
                // already packed STREAM+FIN via completeWrites:true, CompleteWrites is a no-op / throw —
                // only finish the write side if it is still open (body copy path).
                await originStream.FlushAsync(cancellationToken);
                if (originStream.CanWrite)
                    originStream.CompleteWrites();
            }
            catch (Exception uploadEx) when (IsPeerStreamAbort(uploadEx, originStream))
            {
                // The origin rejected the upload with STOP_SENDING but may still have sent an early
                // response (413, 401, ...) on the read side of this same stream. Read it instead of
                // tearing down the shared origin connection and turning the exchange into a 502.
                if (logger.IsEnabled(LogLevel.Debug))
                    logger.LogDebug(uploadEx,
                        "Origin stopped reading the HTTP/3 upload for {Host}:{Port}; reading its early response.",
                        sniHost, port);
            }

            sessionArgs.Timing?.MarkRequestSent();

            var maxInterimResponses = server.ResourceLimits.MaxInterimResponses;
            int interimCount = 0;

            Http3Frame? responseHeadersFrame;
            List<(string Name, string Value)> decodedResponseHeaders;
            int finalStatus;

            // A silent QUIC path (handshake fine, no response) would otherwise hold the request until the
            // idle timeout. Bound only the very first frame, and only when replaying over TCP is safe.
            // Auto policy only. Forced HTTP/3, including the session-less ForwardOverQuicFastAsync path, must
            // fail closed and never replay on TCP, so its lack of this guard is by design.
            // The cheap liveness test goes first: a warm connection (the RPS case) never looks at headers.
            var guardFirstFrame = !isForcedH3 && !quicConn.HasDeliveredRecently(30_000)
                && IsReplayableOnStall(request, finOnHeaders);

            while (true)
            {
                var responseRead = await ReadResponseFrameAsync(originStream,
                    server.MaxDecodedHeaderListBytes, guardFirstFrame, quicConn, cancellationToken);
                if (responseRead.Stalled)
                {
                    var stalledConn = quicConn;
                    quicConn = null;
                    await ReplayStalledRequestOverTcpAsync(sessionArgs, server, logger, originStream, stalledConn,
                        sniHost, port, cancellationToken, onInterimResponse);
                    return false;
                }

                responseHeadersFrame = responseRead.Frame;
                guardFirstFrame = false; // the peer is alive once any frame arrives

                try
                {
                    if (responseHeadersFrame == null)
                        throw new Http3StreamException(Http3ErrorCode.FrameUnexpected,
                            "Expected HEADERS frame as first frame on origin response stream.");

                    // RFC 9114 §9: ignore unknown/GREASE frames. DATA before HEADERS is a protocol error.
                    if (responseHeadersFrame.Type != Http3FrameType.Headers)
                    {
                        if (responseHeadersFrame.Type == Http3FrameType.Data)
                            throw new Http3StreamException(Http3ErrorCode.FrameUnexpected,
                                "DATA frame received before response HEADERS.");
                        if (IsForbiddenOnRequestStream(responseHeadersFrame.Type))
                            throw new Http3StreamException(Http3ErrorCode.FrameUnexpected,
                                $"Frame type 0x{responseHeadersFrame.Type:X} not permitted on request stream.");
                        continue; // GREASE / unknown / PRIORITY_UPDATE etc.
                    }

                    decodedResponseHeaders = QpackDecoder.Decode(responseHeadersFrame.Payload.Span);
                    finalStatus = ParseStatusCode(decodedResponseHeaders);
                    if (finalStatus is < 100 or > 599)
                        throw new Http3StreamException(Http3ErrorCode.MessageError,
                            $"Origin response :status is missing or invalid ({finalStatus}).");

                    if (finalStatus is >= 100 and < 200)
                    {
                        if (++interimCount > maxInterimResponses)
                        {
                            ProxyLog.LimitExceeded(logger, LimitId.InterimResponses, PolicyMode.Enforce,
                                interimCount, maxInterimResponses, "stream reset");
                            throw new Http3StreamException(Http3ErrorCode.InternalError,
                                $"Origin sent more than {maxInterimResponses} interim responses.");
                        }

                        if (onInterimResponse != null)
                        {
                            var interim = BuildResponseFromHeaders(decodedResponseHeaders, HttpHeader.Version30);
                            await onInterimResponse(interim, cancellationToken);
                        }
                        continue;
                    }

                    break;
                }
                finally
                {
                    responseHeadersFrame?.ReturnPayload();
                }
            }

            sessionArgs.Timing?.MarkResponseHeadersReceived();
            quicConn.NoteResponse();

            var response = BuildResponseFromHeaders(decodedResponseHeaders, HttpHeader.Version30);
            response.RequestMethod = request.Method;
            if (QuicStatusRetryEligible(request, requestSent)
                && sessionArgs.Extras is not null
                && Routing.ReverseProxySessionDispatch.TryStageGatewayRetry(
                    server, sessionArgs, finalStatus, response, bufferedBodyReplayable: true))
            {
                if (originStream != null)
                {
                    await originStream.DisposeAsync().ConfigureAwait(false);
                    originStream = null;
                }

                if (quicConn != null)
                {
                    await QuicConnectionPool.ReleaseAsync(quicConn).ConfigureAwait(false);
                    quicConn = null;
                }

                return true;
            }

            // Cache Alt-Svc from response headers immediately (no need to wait for the body).
            var altSvcHeaders = response.Headers.GetHeaders("Alt-Svc");
            var altSvc = altSvcHeaders is { Count: > 0 }
                ? string.Join(", ", altSvcHeaders.Select(header => header.Value))
                : null;
            if (!string.IsNullOrEmpty(altSvc))
            {
                var entries = AltSvcParser.Parse(altSvc);
                var originPort = request.GetOriginHostPort(port).Port;
                var capabilityKey = $"{sniHost}:{originPort}";
                foreach (var entry in entries)
                {
                    if (entry.MaxAgeSeconds <= 0)
                    {
                        server.Http3OriginCapabilityCache.EvictUnlessBroken(capabilityKey);
                        continue;
                    }
                    var ttlSeconds = Math.Min(entry.MaxAgeSeconds, Http3OriginCapabilityCache.DefaultTtl.TotalSeconds * 2);
                    var ttl = TimeSpan.FromSeconds(ttlSeconds);
                    // This response arrived on a completed QUIC connection, so it may clear a
                    // broken mark. Alt-Svc on a TCP fallback must not (see CacheHttp3CapabilityFromAltSvc).
                    server.Http3OriginCapabilityCache.Set(capabilityKey,
                        entry.Port == originPort ? int.MinValue : entry.Port, ttl, overrideBroken: true);
                    break;
                }
            }

            var maxPayload = server.ResourceLimits.MaxHttp3FramePayloadBytes;
            var fieldSectionLimit = server.MaxDecodedHeaderListBytes;

            // Stream large / unknown-length bodies as DATA arrives (TTFB on big HTML). Tiny known-CL
            // must materialize first: H1 WriteResponseAsync + StreamBodyWriter emits a header-only
            // TLS record then body (lossy H1 dig / compare-bridges H1→H3). Same ≤64 KiB budget as
            // H1 terminate coalesce and H3→H1 ForwardOverTcpFastAsync.
            if (!response.HasBody)
            {
                response.IsBodyRead = true;
                sessionArgs.HttpClient.Response = response;
                await originStream.DisposeAsync();
                originStream = null;
                break;
            }

            // H1 clients need chunked framing when Content-Length is absent; H2/H3 strip TE later.
            if (response.ContentLength < 0 && !response.IsChunked)
                response.Headers.AddHeader(KnownHeaders.TransferEncoding, KnownHeaders.TransferEncodingChunked);

            if (originStream is null || quicConn is null)
                throw new InvalidOperationException("HTTP/3 origin stream or connection missing after response headers.");

            const int eagerBodyThreshold = 64 * 1024;
            if (!response.IsChunked
                && response.ContentLength >= 0
                && response.ContentLength <= eagerBodyThreshold
                && !server.HasOnResponseBodyWriteSubscribers)
            {
                var length = response.ContentLength == 0 ? 0 : (int)response.ContentLength;
                byte[]? rented = length == 0 ? null : ArrayPool<byte>.Shared.Rent(length);
                var bodyBytes = rented ?? Array.Empty<byte>();
                var offset = 0;
                try
                {
                while (offset < length)
                {
                    var header = await Http3Frame.ReadFrameHeaderAsync(originStream, cancellationToken);
                    if (header is null)
                        break;
                    var payloadLimit = Http3Frame.PayloadLimitForFrameType(
                        header.Value.Type, fieldSectionLimit, maxPayload);
                    var frame = await Http3Frame.ReadPayloadAfterHeaderAsync(
                        originStream, header.Value, payloadLimit, cancellationToken);
                    try
                    {
                        if (frame.Type == Http3FrameType.Headers)
                        {
                            // Decode trailers (grpc-status, grpc-message, checksums).
                            foreach (var (n, v) in QpackDecoder.Decode(frame.Payload.Span))
                            {
                                if (!n.StartsWith(':'))
                                    response.TrailingHeaders.AddHeader(new HttpHeader(n, v));
                            }

                            break;
                        }
                        if (frame.Type != Http3FrameType.Data || frame.Payload.Length == 0)
                            continue;
                        var toCopy = Math.Min(frame.Payload.Length, length - offset);
                        frame.Payload.Span[..toCopy].CopyTo(bodyBytes.AsSpan(offset));
                        offset += toCopy;
                    }
                    finally
                    {
                        frame.ReturnPayload();
                    }
                }

                // Drain to FIN so Dispose does not reset a live H3 request stream; a reset poisons the pooled
                // connection and forces a new handshake per request under load.
                while (true)
                {
                    var header = await Http3Frame.ReadFrameHeaderAsync(originStream, cancellationToken);
                    if (header is null)
                        break;
                    var payloadLimit = Http3Frame.PayloadLimitForFrameType(
                        header.Value.Type, fieldSectionLimit, maxPayload);
                    var frame = await Http3Frame.ReadPayloadAfterHeaderAsync(
                        originStream, header.Value, payloadLimit, cancellationToken);
                    frame.ReturnPayload();
                }

                if (rented is null)
                {
                    response.Body = bodyBytes;
                    response.BodyIsWireEncoded = true;
                    response.IsBodyRead = true;
                    response.ContentLength = 0;
                }
                else
                {
                    response.AdoptPooledBody(rented, offset);
                    rented = null;
                }
                }
                finally
                {
                    if (rented != null)
                        ArrayPool<byte>.Shared.Return(rented);
                }
                response.Headers.RemoveHeader(KnownHeaders.TransferEncoding);
                sessionArgs.HttpClient.Response = response;
                await originStream.DisposeAsync();
                originStream = null;
                break;
            }

            Http3QuicStream streamToClient = originStream;
            QuicServerConnection connToRelease = quicConn;
            originStream = null;
            quicConn = null;
            streamHandedOff = true;

            var handoffReleased = 0;
            pendingHandoffRelease = async () =>
            {
                if (Interlocked.Exchange(ref handoffReleased, 1) != 0)
                    return;
                try { await streamToClient.DisposeAsync(); } catch { /* best effort */ }
                try { await QuicConnectionPool.ReleaseAsync(connToRelease); } catch { /* best effort */ }
            };

            var hasBodyWriteHook = server.HasOnResponseBodyWriteSubscribers;

            // Wire-byte drain with no OnResponseBodyWrite hook. Shared by the unhooked emit path and by
            // GetResponseBody (Http3RawBodyDrain): the origin body lives on this QUIC stream, so a
            // BeforeResponse handler that buffers it must read it from here, not from an HTTP/1.x connection.
            async Task DrainRawBodyAsync(Stream dest, CancellationToken ct)
            {
                while (true)
                {
                    var header = await Http3Frame.ReadFrameHeaderAsync(streamToClient, ct);
                    if (header is null) break;
                    if (header.Value.Type == Http3FrameType.Data)
                    {
                        if (header.Value.Length > 0)
                                    await Http3Frame.CopyPayloadAsync(streamToClient, header.Value.Length, Http3Frame.RelayUnitBytes,
                                (slice, token) => dest.WriteAsync(slice, token), ct);
                        continue;
                    }

                    var payloadLimit = Http3Frame.PayloadLimitForFrameType(
                        header.Value.Type, fieldSectionLimit, maxPayload);
                    var frame = await Http3Frame.ReadPayloadAfterHeaderAsync(
                        streamToClient, header.Value, payloadLimit, ct);
                    try
                    {
                        if (frame.Type == Http3FrameType.Headers)
                        {
                            foreach (var (n, v) in QpackDecoder.Decode(frame.Payload.Span))
                            {
                                if (!n.StartsWith(':'))
                                    response.TrailingHeaders.AddHeader(new HttpHeader(n, v));
                            }

                            break;
                        }
                    }
                    finally
                    {
                        frame.ReturnPayload();
                    }
                }
            }

            response.Http3RawBodyDrain = async (dest, ct) =>
            {
                try
                {
                    await DrainRawBodyAsync(dest, ct);
                }
                finally
                {
                    // Idempotent; the stream is fully consumed (or failed) either way.
                    if (pendingHandoffRelease != null)
                        await pendingHandoffRelease();
                }
            };

            response.StreamBodyWriter = async (clientBodyStream, ct) =>
            {
                try
                {
                    if (!hasBodyWriteHook)
                    {
                        await DrainRawBodyAsync(clientBodyStream, ct);
                    }
                    else
                    {
                        async ValueTask<Http3Frame?> ReadBodyOrTrailerFrameAsync()
                        {
                            var hdr = await Http3Frame.ReadFrameHeaderAsync(streamToClient, ct);
                            if (hdr is null) return null;
                            var limit = Http3Frame.PayloadLimitForFrameType(
                                hdr.Value.Type, fieldSectionLimit, maxPayload);
                            return await Http3Frame.ReadPayloadAfterHeaderAsync(
                                streamToClient, hdr.Value, limit, ct);
                        }

                        var current = await ReadBodyOrTrailerFrameAsync();
                        while (current != null)
                        {
                            var next = await ReadBodyOrTrailerFrameAsync();
                            var isLast = next == null || next.Type == Http3FrameType.Headers;

                            try
                            {
                                if (current.Type == Http3FrameType.Data)
                                {
                                    var hookArgs = new BeforeBodyWriteEventArgs(
                                        sessionArgs, current.Payload.ToArray(), isChunked: true, isLastChunk: isLast);
                                    await server.OnBeforeResponseBodyWrite(hookArgs);

                                    if (hookArgs.BodyBytes is { Length: > 0 })
                                        await clientBodyStream.WriteAsync(hookArgs.BodyBytes, ct);

                                    if (hookArgs.IsLastChunk && next is { } toRelease
                                        && toRelease.Type != Http3FrameType.Headers)
                                    {
                                        streamToClient.Abort(QuicAbortDirection.Read, (long)Http3ErrorCode.RequestCancelled);
                                        toRelease.ReturnPayload();
                                        break;
                                    }
                                }
                                else if (current.Type == Http3FrameType.Headers)
                                {
                                    foreach (var (n, v) in QpackDecoder.Decode(current.Payload.Span))
                                    {
                                        if (!n.StartsWith(':'))
                                            response.TrailingHeaders.AddHeader(new HttpHeader(n, v));
                                    }
                                }
                            }
                            finally
                            {
                                current.ReturnPayload();
                            }

                            current = next;
                        }
                    }
                }
                finally
                {
                    if (pendingHandoffRelease != null)
                        await pendingHandoffRelease();
                }
            };

            sessionArgs.HttpClient.Response = response;
            break; // success — exit the retry loop; body drains when the client emit path runs StreamBodyWriter
        }
        catch (QuicProxyNotSupportedException ex)
        {
            // System.Net.Quic cannot route via a proxy.
            // For Auto policy: fall back to TCP so proxy rules are honoured.
            // For forced H3:   a proxy was explicitly configured but cannot carry QUIC — return 502.
            if (logger.IsEnabled(LogLevel.Debug))
                logger.LogDebug(ex,
                    "QUIC cannot route via proxy; {Behavior} for {Host}:{Port}",
                    isForcedH3 ? "returning 502 (forced H3)" : "falling back to TCP",
                    sniHost, port);

            quicConn = null; // GetOrCreateAsync threw before creating a connection

            if (!isForcedH3)
            {
                var originPort = request.GetOriginHostPort(port).Port;
                server.NoteHttp3OriginUnreachable($"{sniHost}:{originPort}");
                try
                {
                    await FallbackToTcpOriginAsync(sessionArgs, server, logger, cancellationToken, onInterimResponse);
                }
                catch (Exception tcpEx) when (tcpEx is not OperationCanceledException)
                {
                    sessionArgs.HttpClient.Response = MakeBadGatewayResponse(tcpEx.Message);
                }

                return false;
            }

            sessionArgs.HttpClient.Response = MakeBadGatewayResponse("QUIC cannot be routed via the configured upstream proxy (forced Http3).");
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (logger.IsEnabled(LogLevel.Debug) && ex is not IOException)
                logger.LogDebug(ex, "H3→H3 origin forwarding failed for {Host}:{Port}", sniHost, port);

            if (originStream != null)
            {
                try { await originStream.DisposeAsync(); } catch { /* best effort */ }
            }

            if (quicConn != null && !requestSent && QuicServerConnection.IsPeerStreamCreditFailure(ex))
            {
                // Stream credit is not a dead connection. Leave siblings and in-flight streams alone and
                // ask the pool for a different member (it dials when this one is at the peer's limit).
                quicConn.NotePeerStreamCreditExhausted();
                await QuicConnectionPool.ReleaseAsync(quicConn);
                quicConn = null;
                if (staleConnectionRetries < QuicConnectionPool.MaxStaleConnectionRetries)
                {
                    staleConnectionRetries++;
                    continue;
                }
            }

            if (quicConn != null)
            {
                // Any exception while using the request stream makes the connection suspect.
                // In particular, a peer-closed connection is not reflected by
                // QuicServerConnection.IsClosed, which only tracks local disposal state.
                // Leaving it shared causes every later request to retry the same dead QUIC
                // connection and produces intermittent 502s after an otherwise healthy H3 run.
                // Invalidate rather than dispose: other requests may still be streaming over this
                // connection, and they get to finish even though no new request will join them.
                await server.QuicConnectionPool.InvalidateAsync(quicConn);
                quicConn = null;
            }

            // The failure happened while acquiring/opening the stream on a *pooled* connection and
            // nothing was written to the origin yet (see requestSent) — most likely the connection
            // silently went idle-dead between requests (MsQuic's idle timeout tends to be shorter than
            // QuicConnectionPool's bookkeeping window; see QuicServerConnection.IsClosed remarks).
            // A single retry with a freshly created connection is safe (no request bytes were sent)
            // and avoids evicting the H3 capability / downgrading the origin to TCP for what is really
            // just a stale pooled connection, not a genuine H3 unreachability.
            if (reused && !requestSent && staleConnectionRetries < QuicConnectionPool.MaxStaleConnectionRetries)
            {
                staleConnectionRetries++;
                if (logger.IsEnabled(LogLevel.Debug))
                    logger.LogDebug(
                        "Pooled QUIC connection to {Host}:{Port} was stale ({ExceptionType}); retrying (attempt {Attempt}/{Max}).",
                        sniHost, port, ex.GetType().Name, staleConnectionRetries, QuicConnectionPool.MaxStaleConnectionRetries);
                continue;
            }

            if (!isForcedH3 && !requestSent)
            {
                // Auto policy: the cached H3 capability is stale or unusable — evict and fall back to TCP.
                // Only when no request bytes were written: replaying a POST/PUT after HEADERS were sent
                // would double-submit. Evict by origin identity (request URI port), not the QUIC connect
                // port, which may differ when Alt-Svc / SVCB advertised an alternative port.
                var originPort = request.GetOriginHostPort(port).Port;
                var hostAndPort = $"{sniHost}:{originPort}";
                MarkUnreachableAndLog(server, logger, hostAndPort);
                try
                {
                    await FallbackToTcpOriginAsync(sessionArgs, server, logger, cancellationToken, onInterimResponse);
                }
                catch (Exception tcpEx) when (tcpEx is not OperationCanceledException)
                {
                    if (logger.IsEnabled(LogLevel.Debug))
                        logger.LogDebug(tcpEx, "TCP fallback after H3 failure also failed for {Host}:{Port}",
                            sniHost, originPort);
                    sessionArgs.HttpClient.Response = MakeBadGatewayResponse(
                        $"QUIC failed: {ex.Message}; TCP fallback failed: {tcpEx.Message}");
                }

                return false;
            }

            // Forced H3, or Auto after the request was already on the wire: surface as a 502 —
            // never silently replay a non-idempotent exchange on TCP. A QUIC idle timeout means the path
            // stopped delivering though, so remember that and keep later requests off QUIC.
            if (!isForcedH3 && requestSent && ex is QuicException { QuicError: QuicError.ConnectionTimeout })
            {
                server.NoteHttp3OriginUnreachable($"{sniHost}:{request.GetOriginHostPort(port).Port}");
            }

            sessionArgs.HttpClient.Response = MakeBadGatewayResponse(ex.Message);
            return false;
        }
        } // end retry loop
        }
        finally
        {
            // When StreamBodyWriter owns the stream/connection, only that writer may release.
            // Calling pendingHandoffRelease here races EmitSyntheticResponseAsync / the bridge body
            // pump: ForwardOverQuicAsync returns before StreamBodyWriter runs, so an eager release
            // disposes Http3QuicStream under the reader (ObjectDisposedException → H2→H3 stream failure,
            // observed on api.x.com 2026-10-01). Callers that replace the response without invoking
            // StreamBodyWriter must drain it to Stream.Null (see H2→H3 bridge After BeforeResponse).
            if (!streamHandedOff && quicConn != null)
                await QuicConnectionPool.ReleaseAsync(quicConn);
        }

        return false;
    }

    /// <summary>
    ///     A status retry is safe when the body was not half-sent. A bodiless request can be sent
    ///     again. A body can be sent again only when it is already fully buffered.
    /// </summary>
    private static bool QuicStatusRetryEligible(Request request, bool requestSent) =>
        !requestSent || !request.HasBody || (request.IsBodyRead && request.BodyAvailable);

    /// <summary>
    ///     True when the origin stopped the request send side of this stream (STOP_SENDING / stream abort)
    ///     rather than the QUIC connection failing. Its response read side may still carry an early response.
    /// </summary>
    internal static bool IsPeerStreamAbort(Exception exception, Http3QuicStream stream) =>
        stream.WriteStoppedByPeer
        && exception.GetBaseException() is QuicException
        {
            QuicError: QuicError.OperationAborted or QuicError.StreamAborted
        };

    // ────────────────────────────────────────────────────────────────────────────────────────
    // H3 → H2 (TLS ALPN h2, or cleartext h2c when ForwardCleartext)
    // ────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    ///     Session-less H3→H3 forward for the bodiless reverse and MITM-unchanged fast paths.
    ///     <paramref name="coldOpenSessionFactory"/> is invoked only when the pool must dial a new QUIC
    ///     connection and needs a session stub for certificate validation (warm-pool RPS never hits it).
    ///     <para>
    ///         <b>Deliberately has no TCP fallback, TCP race, or stall-guard replay.</b> The callers reach this
    ///         method only when the operator forced <see cref="UpstreamHttpProtocol.Http3"/> (reverse listener
    ///         or <c>BeforeQuicAuthenticate</c>), and forced HTTP/3 fails closed (see
    ///         <c>ProxyServer.EnableHttp3</c>: "no TCP fallback"). Replaying on TCP would silently downgrade a
    ///         pinned protocol. Auto-policy traffic never comes here: it goes through
    ///         <see cref="ForwardOverQuicAsync"/>, which has the stall guard, the TCP race and the fallback,
    ///         all gated on <c>!isForcedH3</c>. A silent forced-H3 origin therefore ends at the QUIC idle
    ///         timeout with a 502. That is the intended behaviour, not a missing feature.
    ///     </para>
    /// </summary>
    internal static async Task<bool> ForwardOverQuicFastAsync( // NOSONAR S3776 -- This protocol/state-machine path shares mutable parsing or transport state; splitting it further would create disproportionate regression risk.
        H3H2FastForward fwd,
        ProxyServer server,
        ILogger logger,
        CancellationToken cancellationToken,
        Func<SessionEventArgs> coldOpenSessionFactory,
        Http3QuicStream? clientStream)
    {
        var request = fwd.Request;
        var sniHost = fwd.OriginAuthorityHost ?? "localhost";
        var colon = sniHost.LastIndexOf(':');
        if (colon > 0 && int.TryParse(sniHost.AsSpan(colon + 1), out _))
            sniHost = sniHost[..colon];

        string connectHost = sniHost;
        var port = request.IsHttps ? 443 : 80;
        if (fwd.FlatConnectHost is { Length: > 0 } flatHost && fwd.FlatConnectPort > 0)
        {
            connectHost = flatHost;
            port = fwd.FlatConnectPort;
        }
        else if (fwd.ProxyEndPoint is TransparentBaseProxyEndPoint
            {
                ForwardHost: { Length: > 0 } forwardHost,
                ForwardPort: { } forwardPort
            })
        {
            connectHost = forwardHost;
            port = forwardPort;
        }
        else if (request.Authority.Length > 0)
        {
            var authority = request.Authority.GetString();
            var idx = authority.LastIndexOf(':');
            if (idx > 0 && int.TryParse(authority.AsSpan(idx + 1), out var parsedPort))
            {
                connectHost = authority[..idx];
                port = parsedPort;
                sniHost = connectHost;
            }
            else
            {
                connectHost = authority;
                sniHost = authority;
            }
        }

        if (fwd.ProxyEndPoint is TransparentBaseProxyEndPoint { ForwardCleartext: true })
            request.IsHttps = false;

        var upStreamEndPoint = fwd.UpStreamEndPoint ?? server.UpStreamEndPoint;
        var upstreamProxy = fwd.CustomUpStreamProxy ?? server.UpStreamHttpsProxy;

        QuicServerConnection? quicConn = null;
        var reused = false;
        var staleConnectionRetries = 0;
        var requestSent = false;
        SessionEventArgs? certSession = null;

        try
        {
            while (true)
            {
                Http3QuicStream? originStream = null;
                try
                {
                    quicConn = await server.QuicConnectionPool.GetOrCreateAsync(
                        connectHost, port, upStreamEndPoint, upstreamProxy,
                        (sender, certificate, chain, errors) =>
                        {
                            certSession ??= coldOpenSessionFactory();
                            return server.ValidateServerCertificate(
                                sender, certSession, certificate, chain, errors);
                        },
                        cancellationToken,
                        sniHost: sniHost);

                    reused = !quicConn.ClaimFirstUse();
                    originStream = await quicConn.OpenRequestStreamAsync(cancellationToken);

                    var encodedHeaders = EncodeOriginRequestHeaders(quicConn, request, sniHost);
                    // POST/PUT are not replayed once the origin write has started, including a throw
                    // from the write itself. GET/HEAD still retry a stale connection that fails first.
                    if (request.Method is "POST" or "PUT")
                        requestSent = true;
                    var smallBody = fwd.SmallBody;
                    if (smallBody is { Length: > 0 })
                    {
                        await Http3Frame.WriteHeadersAndDataAsync(
                            originStream, encodedHeaders, smallBody, cancellationToken, completeWrites: true);
                    }
                    else
                    {
                        await Http3Frame.WriteAsync(originStream, Http3FrameType.Headers, encodedHeaders,
                            cancellationToken, completeWrites: true);
                    }

                    requestSent = true;
                    // Http3QuicStream WriteAsync may buffer; without Flush the peer can stall indefinitely under
                    // multiplex load on Linux and Windows, and skipping it on macOS lowered RPS. Keep Flush on
                    // every OS. completeWrites:true already sends the FIN.
                    await originStream.FlushAsync(cancellationToken);

                    // Verbatim origin→client frame copy, or MITM capture when clientStream is null.
                    // Tiny GET: coalesce HEADERS+DATA into one Quic write (origin probe sends both).
                    const int relayCoalesceMaxBytes = 16 * 1024;
                    var fieldSectionLimit = server.MaxDecodedHeaderListBytes;
                    var captureForMitm = clientStream is null;
                    var sawFinalHeaders = false;
                    var frameCap = server.ResourceLimits.MaxHttp3FramePayloadBytes;
                    while (true)
                    {
                        var header = await Http3Frame.ReadFrameHeaderAsync(originStream, cancellationToken);
                        if (header is null)
                            break;

                        // No-hook DATA above the cap streams in relay-unit slices. The session drain
                        // already did this; the fast-forward path used to reject the same frame.
                        if (Http3Frame.StreamsPastFrameCap(header.Value.Type, header.Value.Length, frameCap,
                                captureForMitm))
                        {
                            if (!sawFinalHeaders)
                                throw new Http3StreamException(Http3ErrorCode.FrameUnexpected,
                                    "DATA frame received before response HEADERS.");
                            if (header.Value.Length > 0)
                                await Http3Frame.CopyPayloadAsync(originStream, header.Value.Length,
                                    Http3Frame.RelayUnitBytes,
                                    (slice, token) => Http3Frame.WriteAsync(clientStream!, Http3FrameType.Data,
                                        slice, token),
                                    cancellationToken);
                            continue;
                        }

                        var payloadLimit = Http3Frame.PayloadLimitForFrameType(
                            header.Value.Type, fieldSectionLimit, frameCap);
                        var frame = await Http3Frame.ReadPayloadAfterHeaderAsync(
                            originStream, header.Value, payloadLimit, cancellationToken);
                        try
                        {
                            if (frame.Type == Http3FrameType.Headers)
                            {
                                // Ignore interim 1xx on the fast path (probes never send them).
                                // Still forward/capture the first HEADERS block and any trailers.
                                if (!sawFinalHeaders)
                                {
                                    var headersPayload = AdjustFirstResponseHeaders(fwd, frame.Payload);
                                    var nextHeader = await Http3Frame.ReadFrameHeaderAsync(originStream,
                                        cancellationToken);
                                    if (nextHeader is { } streamed
                                        && Http3Frame.StreamsPastFrameCap(streamed.Type, streamed.Length, frameCap,
                                            captureForMitm))
                                    {
                                        await Http3Frame.WriteAsync(clientStream!, Http3FrameType.Headers,
                                            headersPayload, cancellationToken);
                                        if (streamed.Length > 0)
                                            await Http3Frame.CopyPayloadAsync(originStream, streamed.Length,
                                                Http3Frame.RelayUnitBytes,
                                                (slice, token) => Http3Frame.WriteAsync(clientStream!,
                                                    Http3FrameType.Data, slice, token),
                                                cancellationToken);
                                        sawFinalHeaders = true;
                                        continue;
                                    }

                                    var next = nextHeader is { } present
                                        ? await Http3Frame.ReadPayloadAfterHeaderAsync(
                                            originStream, present,
                                            Http3Frame.PayloadLimitForFrameType(
                                                present.Type, fieldSectionLimit, frameCap),
                                            cancellationToken)
                                        : null;
                                    if (next is { Type: Http3FrameType.Data }
                                        && headersPayload.Length + next.Payload.Length <= relayCoalesceMaxBytes)
                                    {
                                        try
                                        {
                                            if (captureForMitm)
                                            {
                                                CaptureMitmQuicResponse(fwd, headersPayload, next.Payload);
                                            }
                                            else
                                            {
                                                await Http3Frame.WriteHeadersAndDataAsync(clientStream!,
                                                    headersPayload, next.Payload, cancellationToken);
                                            }
                                        }
                                        finally
                                        {
                                            next.ReturnPayload();
                                        }

                                        sawFinalHeaders = true;
                                        continue;
                                    }

                                    if (next != null)
                                    {
                                        if (captureForMitm)
                                        {
                                            CaptureMitmQuicResponse(fwd, headersPayload,
                                                next.Type == Http3FrameType.Data
                                                    ? next.Payload
                                                    : ReadOnlyMemory<byte>.Empty);
                                            if (next.Type != Http3FrameType.Data
                                                && IsForbiddenOnRequestStream(next.Type))
                                                throw new Http3StreamException(Http3ErrorCode.FrameUnexpected,
                                                    $"Frame type 0x{next.Type:X} not permitted on request stream.");
                                        }
                                        else
                                        {
                                            await Http3Frame.WriteAsync(clientStream!, Http3FrameType.Headers,
                                                headersPayload, cancellationToken);
                                            if (next.Type == Http3FrameType.Data)
                                            {
                                                if (next.Payload.Length > 0)
                                                    await Http3Frame.WriteAsync(clientStream!, Http3FrameType.Data,
                                                        next.Payload, cancellationToken);
                                            }
                                            else if (IsForbiddenOnRequestStream(next.Type))
                                                throw new Http3StreamException(Http3ErrorCode.FrameUnexpected,
                                                    $"Frame type 0x{next.Type:X} not permitted on request stream.");
                                        }

                                        sawFinalHeaders = true;
                                        next.ReturnPayload();
                                        continue;
                                    }

                                    if (captureForMitm)
                                        CaptureMitmQuicResponse(fwd, headersPayload, ReadOnlyMemory<byte>.Empty);
                                    else
                                        await Http3Frame.WriteAsync(clientStream!, Http3FrameType.Headers,
                                            headersPayload, cancellationToken);
                                    sawFinalHeaders = true;
                                    continue;
                                }

                                if (captureForMitm)
                                {
                                    if (!sawFinalHeaders)
                                        CaptureMitmQuicResponse(fwd, frame.Payload, ReadOnlyMemory<byte>.Empty);
                                    // Trailers after final headers: MITM capture drops them for tiny GET
                                    // (probe responses have no trailers). Mutating handlers fall back.
                                }
                                else
                                {
                                    await Http3Frame.WriteAsync(clientStream!, Http3FrameType.Headers,
                                        frame.Payload, cancellationToken);
                                }

                                sawFinalHeaders = true;
                                continue;
                            }

                            if (frame.Type == Http3FrameType.Data)
                            {
                                if (!sawFinalHeaders)
                                    throw new Http3StreamException(Http3ErrorCode.FrameUnexpected,
                                        "DATA frame received before response HEADERS.");
                                if (frame.Payload.Length > 0)
                                {
                                    if (captureForMitm)
                                        AppendMitmQuicBody(fwd, frame.Payload);
                                    else
                                        await Http3Frame.WriteAsync(clientStream!, Http3FrameType.Data,
                                            frame.Payload, cancellationToken);
                                }

                                continue;
                            }

                            if (IsForbiddenOnRequestStream(frame.Type))
                                throw new Http3StreamException(Http3ErrorCode.FrameUnexpected,
                                    $"Frame type 0x{frame.Type:X} not permitted on request stream.");
                            // GREASE / unknown: drop
                        }
                        finally
                        {
                            frame.ReturnPayload();
                        }
                    }

                    if (!sawFinalHeaders)
                        throw new Http3StreamException(Http3ErrorCode.FrameUnexpected,
                            "Expected HEADERS frame as first frame on origin response stream.");

                    await originStream.DisposeAsync();
                    return true;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    if (logger.IsEnabled(LogLevel.Debug) && ex is not IOException)
                        logger.LogDebug(ex, "H3→H3 fast forward failed for {Host}:{Port}", connectHost, port);

                    if (originStream != null)
                    {
                        try { await originStream.DisposeAsync(); } catch { /* best effort */ }
                    }

                    if (quicConn != null && !requestSent && QuicServerConnection.IsPeerStreamCreditFailure(ex))
                    {
                        quicConn.NotePeerStreamCreditExhausted();
                        await QuicConnectionPool.ReleaseAsync(quicConn);
                        quicConn = null;
                        if (staleConnectionRetries < QuicConnectionPool.MaxStaleConnectionRetries)
                        {
                            staleConnectionRetries++;
                            requestSent = false;
                            continue;
                        }

                        fwd.Response = MakeBadGatewayResponse(ex.Message);
                        return false;
                    }

                    if (quicConn != null)
                    {
                        await server.QuicConnectionPool.InvalidateAsync(quicConn);
                        quicConn = null;
                    }

                    if (reused && !requestSent
                        && staleConnectionRetries < QuicConnectionPool.MaxStaleConnectionRetries)
                    {
                        staleConnectionRetries++;
                        requestSent = false;
                        continue;
                    }

                    // Terminal on purpose: forced HTTP/3 has no TCP fallback (see the method remarks), and no
                    // unreachable mark is written because the capability cache is not consulted for forced routes.
                    // Once response bytes reached the client, a second header block is forbidden; let the
                    // caller abort the client stream instead of answering with a synthetic 502.
                    if (clientStream is { ResponseStarted: true })
                    {
                        clientStream.Abort(QuicAbortDirection.Write, (long)Http3ErrorCode.InternalError);
                        throw;
                    }

                    fwd.Response = MakeBadGatewayResponse(ex.Message);
                    return false;
                }
            }
        }
        finally
        {
            if (quicConn != null)
                await QuicConnectionPool.ReleaseAsync(quicConn);

            if (certSession != null)
            {
                certSession.CancellationTokenSource.Dispose();
                certSession.Dispose();
            }
        }
    }

    /// <summary>
    ///     Session-lite H3→H1 forward: Request bag + stub <see cref="SessionEventArgs"/> for
    ///     <see cref="TcpConnectionFactory"/> only (no inbound H3 pumps, BeforeRequest, or Via).
    ///     Warm keep-alive still pools origin sockets. Does not allocate <see cref="HttpWebClient"/> —
    ///     the socket is already leased; only a <see cref="Response"/> is needed for QPACK.
    /// </summary>
    internal static ReadOnlyMemory<byte> AdjustFirstResponseHeaders(H3H2FastForward fwd, ReadOnlyMemory<byte> headers)
    {
        if (fwd.ResponsePatch.IsEmpty && !fwd.CaptureOriginStatus)
            return headers;

        if (!fwd.ResponsePatch.IsEmpty)
        {
            var patched = H3SessionlessDispatch.PatchQpack(headers, fwd.ResponsePatch);
            if (fwd.CaptureOriginStatus)
                fwd.OriginStatus = H3SessionlessDispatch.ReadStatus(patched);
            return patched;
        }

        fwd.OriginStatus = H3SessionlessDispatch.ReadStatus(headers.Span);
        return headers;
    }

    private static void CaptureMitmQuicResponse(H3H2FastForward fwd, ReadOnlyMemory<byte> headersPayload,
        ReadOnlyMemory<byte> bodyPayload)
    {
        var qpack = headersPayload.ToArray();
        fwd.PreencodedQpackHeaders = qpack;
        if (fwd.Response != null)
            PopulateResponseFromQpack(fwd.Response, qpack);

        if (bodyPayload.Length == 0)
        {
            fwd.PreencodedBody = null;
            fwd.PreencodedBodyLength = 0;
            fwd.PreencodedBodyRented = false;
            if (fwd.Response != null)
            {
                // Skip Body stamp — emit uses Preencoded; headers-only for BeforeResponse.
                fwd.Response.IsBodyReceived = true;
                fwd.Response.IsBodyRead = true;
                fwd.Response.ContentLength = 0;
            }

            return;
        }

        var body = bodyPayload.ToArray();
        fwd.PreencodedBody = body;
        fwd.PreencodedBodyLength = body.Length;
        fwd.PreencodedBodyRented = false;
        if (fwd.Response != null)
        {
            // Skip dual Body copy — PreencodedBody is the wire buffer for SendPreencoded.
            fwd.Response.IsBodyReceived = true;
            fwd.Response.IsBodyRead = true;
            fwd.Response.ContentLength = body.Length;
        }
    }

    private static void AppendMitmQuicBody(H3H2FastForward fwd, ReadOnlyMemory<byte> chunk)
    {
        if (chunk.Length == 0)
            return;

        var existing = fwd.PreencodedBody;
        var existingLen = fwd.PreencodedBodyLength > 0
            ? fwd.PreencodedBodyLength
            : existing?.Length ?? 0;
        var combined = new byte[existingLen + chunk.Length];
        if (existingLen > 0 && existing != null)
            Buffer.BlockCopy(existing, 0, combined, 0, existingLen);
        chunk.Span.CopyTo(combined.AsSpan(existingLen));
        fwd.PreencodedBody = combined;
        fwd.PreencodedBodyLength = combined.Length;
        fwd.PreencodedBodyRented = false;
        if (fwd.Response != null)
        {
            fwd.Response.IsBodyReceived = true;
            fwd.Response.IsBodyRead = true;
            fwd.Response.ContentLength = combined.Length;
        }
    }

    private static void PopulateResponseFromQpack(Response response, ReadOnlySpan<byte> qpack)
    {
        response.HttpVersion = HttpHeader.Version30;
        response.Headers.Clear();
        foreach (var (name, value) in QpackDecoder.Decode(qpack))
        {
            if (name == ":status" && int.TryParse(value, out var statusCode))
                response.StatusCode = statusCode;
            else if (name.Length == 0 || name[0] != ':')
                response.Headers.AddHeader(new HttpHeader(name, value));
        }
    }

    private static int ParseStatusCode(List<(string Name, string Value)> headers)
    {
        foreach (var (name, value) in headers)
            if (name == ":status" && int.TryParse(value, out var code))
                return code;
        return 0;
    }

    private static Response BuildResponseFromHeaders(
        List<(string Name, string Value)> headers, Version httpVersion)
    {
        var response = new Response { HttpVersion = httpVersion };
        foreach (var (name, value) in headers)
        {
            if (name == ":status" && int.TryParse(value, out var statusCode))
                response.StatusCode = statusCode;
            else if (!name.StartsWith(':'))
                response.Headers.AddHeader(new HttpHeader(name, value));
        }
        return response;
    }

    private static Response MakeBadGatewayResponse(string detail) => new()
    {
        HttpVersion = HttpHeader.Version30,
        StatusCode = 502,
        StatusDescription = "Bad Gateway",
        IsBodyRead = true,
        Body = System.Text.Encoding.UTF8.GetBytes($"HTTP/3 origin forwarding error: {detail}")
    };

}
