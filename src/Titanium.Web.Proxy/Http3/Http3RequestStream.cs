#pragma warning disable CA1416
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Linq;
using System.IO;
using System.Net;
using System.Net.Quic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Titanium.Web.Proxy.Diagnostics;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Http3.Qpack;
using Titanium.Web.Proxy.Logging;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Quic;
using Titanium.Web.Proxy.Network.Streams;
using Titanium.Web.Proxy.Network.Tcp;
using Titanium.Web.Proxy.Options;

namespace Titanium.Web.Proxy.Http3;

/// <summary>
///     Handles the full lifecycle of one HTTP/3 bidirectional request/response stream (a single
///     request/response pair on a QUIC stream). Called once per accepted bidirectional stream.
///     <para>
///         Flow: read HEADERS → decode QPACK → build Request → fire BeforeRequest →
///         (synthetic response OR origin forwarding) → fire BeforeResponse → send HEADERS + DATA →
///         fire AfterResponse.
///     </para>
/// </summary>
internal static partial class Http3RequestStream
{
    /// <summary>
    ///     Processes one HTTP/3 bidirectional stream from receipt of the initial HEADERS frame through
    ///     completion of the response, invoking BeforeRequest, BeforeResponse, and AfterResponse hooks.
    /// </summary>
    /// <param name="stream">The inbound QUIC bidirectional stream.</param>
    /// <param name="connection">The parent QUIC connection (for metadata only).</param>
    /// <param name="endPoint">The endpoint configuration.</param>
    /// <param name="authArgs">The per-connection QUIC authentication context (upstream policy, overrides, etc.).</param>
    /// <param name="server">The owning proxy server.</param>
    /// <param name="logger">Logger instance.</param>
    /// <param name="cancellationToken">Connection-level cancellation.</param>
    /// <param name="onSessionCreated">
    ///     Callback invoked immediately after <see cref="SessionEventArgs" /> is created, before
    ///     BeforeRequest fires, so the connection can register the stream state for finalization.
    /// </param>
    /// <param name="onBeforeRequest">Proxy BeforeRequest event dispatcher.</param>
    /// <param name="onBeforeResponse">Proxy BeforeResponse event dispatcher.</param>
    /// <param name="onAfterResponse">Proxy AfterResponse event dispatcher.</param>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public static async ValueTask HandleAsync( // NOSONAR S3776, CA1068 -- Protocol flow and established token position are retained.
        Http3QuicStream stream,
        IHttp3QuicConnection connection,
        ProxyEndPoint endPoint,
        BeforeQuicAuthenticateEventArgs authArgs,
        ProxyServer server,
        ILogger logger,
        CancellationToken cancellationToken,
        Action<SessionEventArgs?, Http3StreamState>? onSessionCreated,
        Func<SessionEventArgs, Task> onBeforeRequest,
        Func<SessionEventArgs, Task> onBeforeResponse,
        Func<SessionEventArgs, Task> onAfterResponse,
        QpackContext? qpackContext = null,
        QuicClientConnection? clientConnection = null,
        Http3DatagramRelay? datagrams = null,
        Http3AuthorityCache? authorityCache = null,
        Http3Frame? prefetchedHeaders = null,
        Http3Connection? streamOwner = null)
    {
        await using (stream)
        {
            SessionEventArgs? sessionArgs = null;
            Http3StreamState? streamState = null;
            CancellationTokenSource? cts = null;
            CancellationTokenSource? linkedCts = null;
            List<(string Name, string Value)>? headerScratch = null;
            string? method = null;

            try
            {
                // 1. Read HEADERS frame (the first frame on a request stream MUST be HEADERS per RFC 9114 §4.1).
                // A pooled flat runner may already have consumed the frame; it hands the bytes over instead of reading twice.
                var headersFrame = prefetchedHeaders ?? await Http3Frame.ReadAsync(stream, maxPayloadBytes: server.MaxDecodedHeaderListBytes, cancellationToken);
                if (headersFrame is null) return;

                if (headersFrame.Type != Http3FrameType.Headers)
                {
                    headersFrame.ReturnPayload();
                    throw new Http3StreamException(Http3ErrorCode.FrameUnexpected,
                        $"Expected HEADERS frame as first frame on request stream, got type 0x{headersFrame.Type:X}.");
                }

                // 2. Decode QPACK headers → extract HTTP/3 pseudo-headers and regular headers.
                // Decoding is synchronous (SETTINGS_QPACK_BLOCKED_STREAMS = 0; missing inserts are errors).
                headerScratch = RentHeaderList();
                QpackDecoder.DecodeInto(headersFrame.Payload, qpackContext, headerScratch, authorityCache ?? qpackContext?.AuthorityCache, cancellationToken);
                headersFrame.ReturnPayload();
                qpackContext?.EnqueueSectionAck(stream.Id);
                var (parsedMethod, scheme, authority, path, protocol) = ExtractPseudoHeaders(headerScratch);
                method = parsedMethod;
                var regularHeaders = headerScratch;

                if (method is null || authority is null)
                    throw new Http3StreamException(Http3ErrorCode.MessageError,
                        "Mandatory pseudo-headers :method or :authority are missing.");

                if (protocol is not null)
                {
                    if (method != "CONNECT")
                        throw new Http3StreamException(Http3ErrorCode.MessageError,
                            ":protocol is only valid on CONNECT requests.");
                    // Match SETTINGS_ENABLE_CONNECT_PROTOCOL on this connection. AcceptConnectUdp
                    // advertises the setting without flipping ProxyServer.EnableRfc8441, so tiny-GET
                    // stays open for GET/HEAD. Unsupported tokens still 501 after BeforeRequest.
                    if (!server.AdvertisesHttp3ConnectProtocol(endPoint))
                        throw new Http3StreamException(Http3ErrorCode.MessageError,
                            ":protocol requires SETTINGS_ENABLE_CONNECT_PROTOCOL to be advertised.");
                    if (string.IsNullOrEmpty(scheme) || string.IsNullOrEmpty(path) ||
                        string.IsNullOrEmpty(authority))
                        throw new Http3StreamException(Http3ErrorCode.MessageError,
                            "Extended CONNECT requires non-empty :scheme, :path, and :authority.");
                }

                // Classic CONNECT and connect-tcp on an explicit HTTP/3 listener are tunnels.
                // The payload is HTTP/3 DATA frames (RFC 9114 §4.4), handled in Http3ConnectTunnel.
                if (server.ShouldHandleExplicitHttp3Connect(endPoint, method, protocol))
                {
                    clientConnection ??= new QuicClientConnection(
                        server, connection.LocalEndPoint, connection.RemoteEndPoint);
                    await server.RunExplicitHttp3ConnectAsync(
                        stream, (ExplicitProxyEndPoint)endPoint, clientConnection, cancellationToken,
                        qpackContext, authority, scheme, protocol, regularHeaders);
                    return;
                }

                // 3. Build a Request; reuse the connection-scoped QuicClientConnection so multiplexed
                // streams share one ClientConnectionId (caller owns dispose).
                clientConnection ??= new QuicClientConnection(
                    server,
                    connection.LocalEndPoint,
                    connection.RemoteEndPoint);

                // Fast path gate is known before session construction when interception is off.
                var interceptionOff = !server.NeedsHttpInterception(endPoint);
                var isConnect = method == "CONNECT";
                var connectSupport = server.ConnectSupportFor(endPoint);
                var isWsTunnel = ExtendedConnectProtocols.IsWebSocket(protocol) && connectSupport.WebSocket;
                var isConnectUdpTunnel = ExtendedConnectProtocols.IsConnectUdp(protocol) && connectSupport.ConnectUdp;
                var isUnsupportedEcProtocol = protocol is not null && !isWsTunnel && !isConnectUdpTunnel;
                if (!isConnect && path is null)
                    throw new Http3StreamException(Http3ErrorCode.MessageError,
                        "RFC 9114 §4.3.1: non-CONNECT requests must include :path.");
                var normalizedPath = isConnect && protocol is null ? string.Empty : path!;
                if (!isConnect && !normalizedPath.StartsWith('/'))
                    normalizedPath = "/" + normalizedPath; // NOSONAR S1075 -- Slash is the HTTP origin-form delimiter, not a filesystem path.

                // Session-less H3→origin reverse: no SessionEventArgs / HttpWebClient / Null stream.
                // Bodiless methods, plus POST/PUT whose Content-Length is known and ≤ 16 KiB.
                // A larger, unknown, or compressed body stays on the session path (bytes not consumed yet).
                var smallBodyLength = -1;
                var smallBody = method is "POST" or "PUT"
                    && H3SessionlessDispatch.TrySmallContentLength(regularHeaders, out smallBodyLength);
                if (interceptionOff
                    && !server.ProxyAuthenticationRequired
                    && !DeclaresDecompressibleBody(server, regularHeaders)
                    && H3SessionlessDispatch.AllowsSessionless(server, endPoint)
                    && !server.EnableRfc8441
                    && (method is "GET" or "HEAD" or "DELETE" or "OPTIONS" || smallBody)
                    && authArgs.UpstreamHttpProtocol is UpstreamHttpProtocol.Http2
                        or UpstreamHttpProtocol.Http3
                        or UpstreamHttpProtocol.Http11)
                {
                    byte[]? requestBody = null;
                    if (smallBody)
                        requestBody = await ReadSmallRequestBodyAsync(stream, smallBodyLength, server, cancellationToken);

                    IPAddress? clientIp = connection.RemoteEndPoint is IPEndPoint remote ? remote.Address : null;
                    if (authArgs.UpstreamHttpProtocol == UpstreamHttpProtocol.Http11
                        && server.ReverseProxy == null
                        && server.LiteAccessLogSink == null)
                    {
                        // Same session-less exchange as the H2/H3 fast path. The flat TCP forward
                        // returns before that path, so the counters have to move here.
                        Interlocked.Increment(ref H3SessionlessDispatch.Exchanges);
                        if (requestBody != null)
                            Interlocked.Increment(ref H3SessionlessDispatch.SmallBodies);
                        await HandleH3ToH1FlatAsync(
                            stream, endPoint, authArgs, server, logger, cancellationToken,
                            onSessionCreated, qpackContext, clientConnection,
                            method, scheme, authority, normalizedPath, regularHeaders,
                            requestBody, streamOwner);
                        return;
                    }

                    await HandleH3OriginFastPathAsync(
                        stream, endPoint, authArgs, server, logger, cancellationToken,
                        onSessionCreated, qpackContext, clientConnection,
                        method, scheme, authority, normalizedPath, regularHeaders,
                        requestBody, clientIp, streamOwner);
                    return;
                }

                // 4. Create SessionEventArgs using a null-backed HttpClientStream, then populate
                // the session's Request. SessionEventArgs always constructs its own Request; a
                // discarded local Request previously left Host/URI empty so H3→origin forwarding
                // failed with Invalid URI: 'http://'.
                // Always link stream CTS ↔ connection token: FinalizeAllStreamsAsync Cancel()s the
                // stream CTS, and sessionArgs.CancellationToken must observe that (skipping the
                // link and setting OperationCancellationToken to the connection token alone left
                // abortable waiters stuck).
                cts = new CancellationTokenSource();
                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, cancellationToken);

                var nullHttpClientStream = new HttpClientStream(
                    server, clientConnection, System.IO.Stream.Null,
                    server.BufferPool, linkedCts.Token, rentReadBuffer: false);

                sessionArgs = new SessionEventArgs(server, endPoint, nullHttpClientStream, null, cts);

                var request = sessionArgs.HttpClient.Request;
                request.Method = method;
                // Mirror Http2Helper: keep :authority and :path separate (origin-form RequestUriString8).
                // Storing an absolute URL here made transparent H3→H1 SendRequest write absolute-form
                // request targets ("GET https://host/path HTTP/1.1"), which strict ASP.NET Core origins reject with 400.
                request.Authority = (ByteString)authority;
                request.RequestUriString8 = (ByteString)normalizedPath;
                request.HttpVersion = HttpHeader.Version30;
                request.IsHttps = string.Equals(scheme, "https", StringComparison.OrdinalIgnoreCase);

                foreach (var (name, value) in regularHeaders)
                    request.Headers.AddHeader(new HttpHeader(name, value));

                if (protocol is not null)
                    request.ExtendedConnectProtocol = protocol;

                // Fast path when the server-wide interception gate is off: skip InterceptionContext
                // alloc (hostname/port parse) — ShouldIntercept would always return false.
                if (interceptionOff)
                {
                    sessionArgs.IsFastPath = true;
                }
                else
                {
                    var host = authority;
                    var port = request.IsHttps ? 443 : 80;
                    if (authority.Length > 0 && authority[0] == '[')
                    {
                        var closingBracket = authority.IndexOf(']');
                        if (closingBracket > 0)
                        {
                            host = authority[1..closingBracket];
                            if (closingBracket + 2 < authority.Length &&
                                authority[closingBracket + 1] == ':' &&
                                int.TryParse(authority.AsSpan(closingBracket + 2), out var parsedPort))
                                port = parsedPort;
                        }
                    }
                    else
                    {
                        var colon = authority.LastIndexOf(':');
                        if (colon > 0 && int.TryParse(authority.AsSpan(colon + 1), out var parsedPort))
                        {
                            host = authority[..colon];
                            port = parsedPort;
                        }
                    }

                    var interceptionContext = new HttpInterceptionContext
                    {
                        Hostname = host,
                        Port = port,
                        IsHttps = request.IsHttps,
                        Method = method,
                        PathAndQuery = normalizedPath,
                        HttpVersion = HttpHeader.Version30,
                        ProxyEndPoint = endPoint,
                        ClientRemoteEndPoint = sessionArgs.ClientRemoteEndPoint,
                        ClientProcessId = null
                    };
                    sessionArgs.IsFastPath = !server.ShouldIntercept(interceptionContext, endPoint);
                }

                // Seed per-connection overrides from the auth event.
                // CustomUpStreamProxy is the typed proxy field read by the bridge; UserData is
                // intentionally left null so the public API is not polluted with internal state.
                sessionArgs.CustomUpStreamProxy = authArgs.CustomUpStreamProxy;
                sessionArgs.UpstreamHttpProtocol = authArgs.UpstreamHttpProtocol;

                streamState = new Http3StreamState(stream.Id, sessionArgs, cts);
                PublishStream(streamOwner, onSessionCreated, sessionArgs, streamState);

                // Bodiless methods (probe GETs): drain client FIN eagerly and skip installing
                // Http3BufferedBodyReader / Http3RequestBodyPump lambdas (two async closures per
                // request). ForwardOverHttp2 then sends HEADERS+END_STREAM without an empty DATA.
                var bodilessFastPath = sessionArgs.IsFastPath
                    && method is "GET" or "HEAD" or "DELETE" or "OPTIONS";
                if (bodilessFastPath)
                {
                    await DrainClientFinOnlyAsync(stream, cancellationToken);
                    streamState.RequestClosed = true;
                    request.IsBodyReceived = true;
                }
                else
                {
                    // 5. Leave the inbound Http3QuicStream readable. BeforeRequest runs on headers only
                    // (matching HTTP/1.1 / HTTP/2). GetRequestBody() buffers remaining DATA; otherwise
                    // the origin bridge streams DATA frames as they arrive.
                    InstallRequestBodyPumps(sessionArgs, stream, streamState, server);
                }

                // Proxy Basic / scheme auth. HTTP/3 407 has no Proxy-Connection header.
                if (!await server.CheckHttp3AuthorizationAsync(sessionArgs))
                {
                    sessionArgs.Http3BufferedBodyReader = null;
                    sessionArgs.Http3RequestBodyPump = null;
                    stream.Abort(QuicAbortDirection.Read, (long)Http3ErrorCode.RequestCancelled);
                    await SendResponseAsync(stream, sessionArgs.HttpClient.Response, qpackContext, cancellationToken);
                    return;
                }

                if (!sessionArgs.IsFastPath && !string.IsNullOrEmpty(server.ViaHeaderPseudonym)
                    && ProxyServer.HasLoopedVia(request.Headers, server.ViaHeaderPseudonym))
                {
                    sessionArgs.Http3BufferedBodyReader = null;
                    sessionArgs.Http3RequestBodyPump = null;
                    await SendSimpleStatusResponseAsync(stream, 508, qpackContext, cancellationToken);
                    streamState.RequestClosed = true;
                    return;
                }

                // 6. Fire BeforeRequest (stamp timing milestone just before).
                request.Headers.ArmMitmRelayBaseline();
                var capturedRequestMethod = request.Method;
                var capturedRequestPath = request.RequestUriString8;
                var capturedRequestAuthority = request.Authority;
                // Snapshot before handlers strip Content-Length (gzip recompress). GET/HEAD omit CL
                // and stay bodiless — do not treat omitted CL as a body (H2/H3 GET hang).
                if (!bodilessFastPath && request.ContentLength > 0)
                    request.OriginalHasBody = true;
                sessionArgs.Timing?.MarkRequestHeadersReceived();
                try
                {
                    await onBeforeRequest(sessionArgs);
                }
                catch (BodySizeLimitExceededException)
                {
                    // GetRequestBody() during BeforeRequest hit MaxBufferedBodyBytes.
                    ProxyLog.LimitExceeded(server.Logger, LimitId.BufferedBody, PolicyMode.Enforce,
                        server.MaxBufferedBodyBytes, server.MaxBufferedBodyBytes, "413");
                    await SendSimpleStatusResponseAsync(stream, 413, qpackContext, cancellationToken);
                    stream.Abort(QuicAbortDirection.Read, (long)Http3ErrorCode.ExcessiveLoad);
                    streamState.RequestClosed = true;
                    sessionArgs.Http3BufferedBodyReader = null;
                    sessionArgs.Http3RequestBodyPump = null;
                    return;
                }

                // Per-stream route → destination (no-op when ReverseProxy routes unset).
                var routeDispatch = server.ReverseProxy is { HasAsyncPolicies: true }
                    ? await Routing.ReverseProxySessionDispatch.ApplyWithExtAuthAsync(server, sessionArgs)
                    : Routing.ReverseProxySessionDispatch.Apply(server, sessionArgs);
                if (routeDispatch == Routing.ReverseProxySessionDispatch.RouteDispatchResult.NoDestination
                    && sessionArgs is SessionEventArgs noDestSession)
                {
                    Routing.ReverseProxySessionDispatch.SignalNoDestination(noDestSession);
                }

                // A policy denial, redirect, or direct response is already staged as a locked synthetic
                // response. It must reach the synthetic-response branch below. Returning here left the
                // client stream open with no response until the connection idled out.
                var routeAnswered = routeDispatch == Routing.ReverseProxySessionDispatch.RouteDispatchResult.Handled;

                // Inject Via only when we stay on the full session forward path (not MITM
                // unchanged-lite / IsFastPath). Adding Via before the unchanged check would
                // dirtied MutationCount and defeat the lite finish.
                var requestHeaderRelayBaseline = request.Headers.TakeMitmRelayBaseline();
                if (isUnsupportedEcProtocol && !sessionArgs.HttpClient.HasResponse)
                {
                    sessionArgs.GenericResponse(
                        ExtendedConnectProtocols.UnsupportedMessage(protocol, connectSupport, rfc: "9220"),
                        HttpStatusCode.NotImplemented);
                }

                // The three unchanged-lite gates veto themselves when a gateway retry is armed.
                var mitmUnchangedH3H1 = !routeAnswered && !isWsTunnel && TryMitmUnchangedH3ToH1Lite(
                    sessionArgs, authArgs, request, requestHeaderRelayBaseline,
                    capturedRequestMethod, capturedRequestPath, capturedRequestAuthority, method);
                var mitmUnchangedH3H3 = !routeAnswered && !mitmUnchangedH3H1 && !isWsTunnel
                                        && TryMitmUnchangedH3ToH3Lite(
                                            sessionArgs, authArgs, request, requestHeaderRelayBaseline,
                                            capturedRequestMethod, capturedRequestPath, capturedRequestAuthority,
                                            method);
                var mitmUnchangedH3H2 = !routeAnswered && !mitmUnchangedH3H1 && !mitmUnchangedH3H3
                                        && !isWsTunnel && TryMitmUnchangedH3ToH2Lite(
                                            sessionArgs, authArgs, request, requestHeaderRelayBaseline,
                                            capturedRequestMethod, capturedRequestPath, capturedRequestAuthority,
                                            method);

                if (!mitmUnchangedH3H1 && !mitmUnchangedH3H3 && !mitmUnchangedH3H2
                                       && !sessionArgs.IsFastPath
                                       && !string.IsNullOrEmpty(server.ViaHeaderPseudonym))
                    sessionArgs.HttpClient.Request.Headers.AddHeader(
                        new HttpHeader("via", $"3.0 {server.ViaHeaderPseudonym}"));

                if (sessionArgs.HttpClient.HasResponse && sessionArgs.HttpClient.Response.Locked)
                {
                    // Synthetic response: abort unread request DATA rather than draining an
                    // endless upload (matches RespondStreaming closeServerConnection guidance).
                    sessionArgs.Http3BufferedBodyReader = null;
                    sessionArgs.Http3RequestBodyPump = null;
                    if (!streamState.RequestClosed)
                    {
                        stream.Abort(QuicAbortDirection.Read, (long)Http3ErrorCode.RequestCancelled);
                        streamState.RequestClosed = true;
                    }

                    await onBeforeResponse(sessionArgs);
                    await server.ApplyHttp3ClientResponseCompressionAsync(sessionArgs);
                    if (!sessionArgs.IsFastPath && !string.IsNullOrEmpty(server.ViaHeaderPseudonym))
                        sessionArgs.HttpClient.Response.Headers.AddHeader(
                            new HttpHeader("via", $"3.0 {server.ViaHeaderPseudonym}"));
                    await SendResponseAsync(stream, sessionArgs.HttpClient.Response, qpackContext, cancellationToken);
                }
                else if (isConnectUdpTunnel)
                {
                    // Capsules stay on this request stream. Ordinary GET/HEAD never reach here,
                    // so the session-less tiny-GET path is unchanged.
                    sessionArgs.Http3BufferedBodyReader = null;
                    sessionArgs.Http3RequestBodyPump = null;
                    await RunHttp3ConnectUdpAsync(stream, sessionArgs, qpackContext, connection, datagrams, cancellationToken);
                }
                else if (isWsTunnel)
                {
                    sessionArgs.HttpClient.Request.Locked = true;
                    sessionArgs.Http3BufferedBodyReader = null;
                    sessionArgs.Http3RequestBodyPump = null;

                    await Http3ExtendedConnectTunnel.RunAsync(
                        new TunnelScope(stream, sessionArgs, server, logger, qpackContext, streamState, onBeforeResponse),
                        cancellationToken);
                }
                else if (mitmUnchangedH3H1 || mitmUnchangedH3H3 || mitmUnchangedH3H2)
                {
                    // True MITM noop-safe: H3→H1 uses ForwardOverTcpFastAsync; H3→H2 uses
                    // ForwardOverHttp2FastAsync; H3→H3 captures QPACK via
                    // ForwardOverQuicFastAsync(clientStream: null). All three finish with
                    // SendPreencoded after BeforeResponse — never emit before the handler.
                    if (!streamState.RequestClosed)
                    {
                        sessionArgs.Http3BufferedBodyReader = null;
                        sessionArgs.Http3RequestBodyPump = null;
                        await DrainClientFinOnlyAsync(stream, cancellationToken);
                        streamState.RequestClosed = true;
                        request.IsBodyReceived = true;
                    }

                    request.Locked = true;

                    var originAuthorityHost = authority;
                    var colonAuth = authority.LastIndexOf(':');
                    if (colonAuth > 0 && int.TryParse(authority.AsSpan(colonAuth + 1), out _))
                        originAuthorityHost = authority[..colonAuth];
                    else if (authority.Length > 0 && authority[0] == '[')
                    {
                        var closing = authority.IndexOf(']');
                        if (closing > 0)
                            originAuthorityHost = authority[1..closing];
                    }

                    var fwd = new H3H2FastForward
                    {
                        Request = request,
                        Response = sessionArgs.HttpClient.Response,
                        ProxyEndPoint = endPoint,
                        CustomUpStreamProxy = sessionArgs.CustomUpStreamProxy ?? authArgs.CustomUpStreamProxy,
                        UpStreamEndPoint = server.UpStreamEndPoint,
                        MaxBufferedBodyBytes = server.MaxBufferedBodyBytes,
                        OriginAuthorityHost = originAuthorityHost
                    };

                    SessionEventArgs ColdOpenSessionFactory()
                    {
                        var nullStream = new HttpClientStream(
                            server, clientConnection, System.IO.Stream.Null,
                            server.BufferPool, CancellationToken.None, rentReadBuffer: false);
                        var stubCts = new CancellationTokenSource();
                        var stub = new SessionEventArgs(server, endPoint, nullStream, null, stubCts);
                        stub.IsFastPath = true;
                        stub.CustomUpStreamProxy = fwd.CustomUpStreamProxy;
                        if (mitmUnchangedH3H3)
                            stub.UpstreamHttpProtocol = UpstreamHttpProtocol.Http3;
                        else if (mitmUnchangedH3H2)
                            stub.UpstreamHttpProtocol = UpstreamHttpProtocol.Http2;
                        else
                            stub.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
                        return stub;
                    }

                    if (mitmUnchangedH3H3)
                    {
                        var captured = await Http3OriginBridge.ForwardOverQuicFastAsync(
                            fwd, server, logger, cancellationToken, ColdOpenSessionFactory,
                            clientStream: null);
                        if (!captured)
                        {
                            // Bad gateway was assigned onto fwd.Response — sync onto the session bag.
                            sessionArgs.HttpClient.Response = fwd.Response
                                                              ?? sessionArgs.HttpClient.Response;
                            await onBeforeResponse(sessionArgs);
                            await server.ApplyHttp3ClientResponseCompressionAsync(sessionArgs);
                            await SendResponseAsync(stream, sessionArgs.HttpClient.Response, qpackContext,
                                cancellationToken);
                        }
                        else
                        {
                            await FinishMitmPreencodedResponseAsync(sessionArgs, fwd, stream, server,
                                onBeforeResponse, qpackContext, cancellationToken);
                        }
                    }
                    else if (mitmUnchangedH3H2)
                    {
                        await Http3OriginBridge.ForwardOverHttp2FastAsync(fwd, server, logger,
                            cancellationToken, ColdOpenSessionFactory);

                        // ForwardOverHttp2FastAsync assigns a new Response onto fwd (unlike
                        // Tcp/Quic in-place populate). Point the session bag at it before
                        // BeforeResponse / static QPACK finish.
                        sessionArgs.HttpClient.Response = fwd.Response
                                                          ?? sessionArgs.HttpClient.Response;

                        await FinishMitmPreencodedResponseAsync(sessionArgs, fwd, stream, server,
                            onBeforeResponse, qpackContext, cancellationToken);
                    }
                    else
                    {
                        await Http3OriginBridge.ForwardOverTcpFastAsync(fwd, server, logger, cancellationToken,
                            ColdOpenSessionFactory, qpackContext);

                        await FinishMitmPreencodedResponseAsync(sessionArgs, fwd, stream, server,
                            onBeforeResponse, qpackContext, cancellationToken);
                    }
                }
                else
                {
                    // Lock after BeforeRequest so GetResponseBody (TCP fallback) and API contracts
                    // agree the request has been committed to the origin pipeline.
                    if (server.RequestDecompressionPolicy is { } decompression
                        && request.ExtendedConnectProtocol is null
                        && request.HasBody)
                    {
                        var outcome = await sessionArgs.DecompressRequestBodyAsync(decompression, cancellationToken);
                        if (outcome is { } failed && failed != Compression.RequestDecompressionOutcome.Decompressed)
                        {
                            sessionArgs.GenericResponse("request body could not be decompressed",
                                failed == Compression.RequestDecompressionOutcome.Corrupt
                                    ? HttpStatusCode.BadRequest
                                    : HttpStatusCode.RequestEntityTooLarge);
                            await SendResponseAsync(stream, sessionArgs.HttpClient.Response, qpackContext, cancellationToken);
                            return;
                        }
                    }

                    // gRPC-Web only when this request's route opted in. Native gRPC is left alone.
                    if (!sessionArgs.IsFastPath)
                        Grpc.GrpcWebTranslation.TryTranslateRequest(sessionArgs);

                    sessionArgs.HttpClient.Request.Locked = true;

                    // Stream unread client DATA to the origin when the body was not buffered
                    // during BeforeRequest. Bodiless fast path already drained FIN above.
                    // Closures live in the helper so a bodiless fast GET does not allocate them.
                    BindColdForwardCallbacks(
                        sessionArgs, stream, streamState, server, endPoint, qpackContext,
                        out Func<Http3QuicStream, CancellationToken, Task>? copyRequestBody,
                        out Func<Response, CancellationToken, Task>? onInterimResponse);

                    await Http3OriginBridge.ForwardAsync(sessionArgs, server, logger, cancellationToken,
                        onInterimResponse: onInterimResponse,
                        copyRequestBody: copyRequestBody);

                    if (!sessionArgs.IsFastPath)
                        Grpc.GrpcWebTranslation.TranslateBufferedResponse(sessionArgs);

                    // If the TCP fallback buffered via GetRequestBody / drain, RequestClosed may
                    // already be set; otherwise the copy callback set it.
                    if (!streamState.RequestClosed && sessionArgs.HttpClient.Request.IsBodyReceived)
                        streamState.RequestClosed = true;

                    await onBeforeResponse(sessionArgs);
                    await server.ApplyHttp3ClientResponseCompressionAsync(sessionArgs);

                    // Inject Via header on the response (RFC 9110 §7.6.3). Skip on fast path.
                    if (!sessionArgs.IsFastPath && !string.IsNullOrEmpty(server.ViaHeaderPseudonym))
                        sessionArgs.HttpClient.Response.Headers.AddHeader(
                            new HttpHeader("via", $"3.0 {server.ViaHeaderPseudonym}"));
                    await SendResponseAsync(stream, sessionArgs.HttpClient.Response, qpackContext, cancellationToken);
                }

                // Unpin dynamic table entries for this stream after the response is sent.
                qpackContext?.InFlightMinAbsoluteIndex.TryRemove(stream.Id, out _);

                streamState.ResponseClosed = true;
                // SendResponse often already FINed via completeWrites:true; only finish if still open.
                if (stream.CanWrite)
                    stream.CompleteWrites();
            }
            catch (Http3ConnectionException ex)
            {
                // Unlike Http3StreamException, this signals a connection-level violation (a QPACK
                // decompression failure corrupts the shared inbound dynamic table for every other
                // stream on the connection too) - abort this stream for good measure, but rethrow so
                // Http3Connection.HandleRequestStreamAsync can tear down the whole connection with
                // the same error code rather than letting the other streams continue against
                // corrupted shared state.
                if (logger.IsEnabled(LogLevel.Debug))
                    logger.LogDebug(ex,
                        "HTTP/3 stream {StreamId} hit a connection-level error: {ErrorCode}",
                        stream.Id, ex.ErrorCode);
                stream.Abort(QuicAbortDirection.Write, (long)ex.ErrorCode);
                stream.Abort(QuicAbortDirection.Read, (long)ex.ErrorCode);
                throw;
            }
            catch (Http3StreamException ex)
            {
                ProxyMetrics.ParserError("http3");
                if (logger.IsEnabled(LogLevel.Debug))
                    logger.LogDebug(ex, "HTTP/3 stream {StreamId} aborted: {ErrorCode}",
                        stream.Id, ex.ErrorCode);
                stream.Abort(QuicAbortDirection.Write, (long)ex.ErrorCode);
                stream.Abort(QuicAbortDirection.Read, (long)ex.ErrorCode);
            }
            catch (OperationCanceledException) { /* shutdown */ }
            catch (Exception ex) when (ex is QuicException || ex.GetBaseException() is QuicException)
            {
                // Peer already reset/cancelled the stream (load-gen concurrency steps, client timeout),
                // or our own connection closed it. Re-aborting as H3_INTERNAL_ERROR made slow-consumer
                // fail the 0.1% error SLO. Do not report the exception as an error.
                if (logger.IsEnabled(LogLevel.Debug))
                    logger.LogDebug(ex, "HTTP/3 stream {StreamId} ended with QuicException", stream.Id);
            }
            catch (Exceptions.UpstreamCapacityException ex) when (sessionArgs is not null)
            {
                // Cap timeout is backpressure. A 503 (no Retry-After: this helper sends status only)
                // keeps the client from seeing an internal error, and Exception stops health ejection.
                sessionArgs.Exception = ex;
                try
                {
                    await SendSimpleStatusResponseAsync(stream, 503, qpackContext, CancellationToken.None);
                }
                catch (Exception)
                {
                    // client already gone
                }

                if (streamState != null)
                    streamState.ResponseClosed = true;
            }
            catch (Exception ex)
            {
                await HandleStreamExceptionAsync(
                    stream, ex, sessionArgs, streamState, qpackContext, method, logger, cancellationToken);
            }
            finally
            {
                if (headerScratch != null)
                    ReturnHeaderList(headerScratch);
                linkedCts?.Dispose();
                cts?.Dispose();
                if (streamState != null &&
                    Interlocked.CompareExchange(ref streamState.FinalizedFlag, 1, 0) == 0 &&
                    sessionArgs != null)
                {
                    try
                    {
                        await onAfterResponse(sessionArgs);
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "AfterResponse handler error on HTTP/3 stream {StreamId}", stream.Id);
                    }
                    finally
                    {
                        sessionArgs.Timing?.MarkComplete();
                        sessionArgs.Dispose();
                    }
                }

                streamOwner?.UnregisterActiveStream(stream.Id);
            }
        }
    }

    private static async Task HandleStreamExceptionAsync(
        Http3QuicStream stream, Exception ex, SessionEventArgs? sessionArgs, Http3StreamState? streamState,
        QpackContext? qpackContext, string? method, ILogger logger, CancellationToken cancellationToken)
    {
        if (!stream.ResponseStarted
            && !cancellationToken.IsCancellationRequested
            && !IsQuicAbort(ex))
        {
            logger.LogWarning(ex, "HTTP/3 stream {StreamId} origin failure before response", stream.Id);
            try
            {
                Response response;
                if (sessionArgs != null)
                {
                    OriginFailureResponses.Apply(sessionArgs, ex);
                    response = sessionArgs.HttpClient.Response;
                }
                else
                {
                    response = OriginFailureResponses.CreateResponse(ex, HttpHeader.Version30);
                }

                response.RequestMethod = method ?? string.Empty;
                if (streamState is { RequestClosed: false })
                {
                    if (sessionArgs != null)
                    {
                        sessionArgs.Http3BufferedBodyReader = null;
                        sessionArgs.Http3RequestBodyPump = null;
                    }

                    stream.Abort(QuicAbortDirection.Read, (long)Http3ErrorCode.NoError);
                    streamState.RequestClosed = true;
                }

                await SendResponseAsync(stream, response, qpackContext, cancellationToken);
                qpackContext?.InFlightMinAbsoluteIndex.TryRemove(stream.Id, out _);
                if (streamState != null)
                    streamState.ResponseClosed = true;
                if (stream.CanWrite)
                    stream.CompleteWrites();
                return;
            }
            catch (Exception writeEx)
            {
                // client already gone
                if (logger.IsEnabled(LogLevel.Debug))
                    logger.LogDebug(writeEx, "HTTP/3 stream {StreamId} failed to send error response", stream.Id);
                try
                {
                    stream.Abort(QuicAbortDirection.Write, (long)Http3ErrorCode.InternalError);
                }
                catch (Exception)
                {
                    // already aborted / disposed
                }

                return;
            }
        }

        logger.LogError(ex, "Unhandled error on HTTP/3 stream {StreamId}", stream.Id);
        try
        {
            stream.Abort(QuicAbortDirection.Write, (long)Http3ErrorCode.InternalError);
        }
        catch (Exception)
        {
            // already aborted / disposed
        }
    }

    /// <summary>
    ///     H3→H1 GET/HEAD/small-POST. Returns the origin exchange task directly so this hop does not
    ///     add its own state machine.
    /// </summary>
    private static ValueTask<Http3OriginBridge.FlatTcpResult> HandleH3ToH1FlatAsync(
        Http3QuicStream stream,
        ProxyEndPoint endPoint,
        BeforeQuicAuthenticateEventArgs authArgs,
        ProxyServer server,
        ILogger logger,
        CancellationToken cancellationToken,
        Action<SessionEventArgs?, Http3StreamState>? onSessionCreated,
        QpackContext? qpackContext,
        QuicClientConnection clientConnection,
        string method,
        string? scheme,
        string authority,
        string normalizedPath,
        List<(string Name, string Value)> regularHeaders,
        byte[]? requestBody,
        Http3Connection? streamOwner = null)
    {
        var isHttps = string.Equals(scheme, "https", StringComparison.OrdinalIgnoreCase);
        return Http3OriginBridge.ForwardOverTcpFlatAsync(
            endPoint, method, authority, normalizedPath, isHttps, regularHeaders, requestBody,
            server, logger, cancellationToken, qpackContext, clientConnection, authArgs,
            stream, onSessionCreated, streamOwner);
    }

    internal static void InstallRequestBodyPumps(
        SessionEventArgs sessionArgs,
        Http3QuicStream stream,
        Http3StreamState streamState,
        ProxyServer server)
    {
        sessionArgs.Http3BufferedBodyReader = async ct =>
        {
            var bytes = await BufferRequestBodyAsync(
                stream, sessionArgs.HttpClient.Request, server, sessionArgs, ct);
            streamState.RequestClosed = true;
            sessionArgs.Http3BufferedBodyReader = null;
            sessionArgs.Http3RequestBodyPump = null;
            return bytes;
        };
        sessionArgs.Http3RequestBodyPump = async (writeData, ct) =>
        {
            sessionArgs.Http3BufferedBodyReader = null;
            sessionArgs.Http3RequestBodyPump = null;
            await StreamRequestBodyToWriteAsync(stream, writeData, server, sessionArgs, ct);
            streamState.RequestClosed = true;
        };
    }

    internal static void BindColdForwardCallbacks(
        SessionEventArgs sessionArgs,
        Http3QuicStream stream,
        Http3StreamState streamState,
        ProxyServer server,
        ProxyEndPoint endPoint,
        QpackContext? qpackContext,
        out Func<Http3QuicStream, CancellationToken, Task>? copyRequestBody,
        out Func<Response, CancellationToken, Task>? onInterimResponse)
    {
        copyRequestBody = null;
        if (!sessionArgs.HttpClient.Request.IsBodyRead
            && !sessionArgs.HttpClient.Request.IsBodyReceived)
        {
            copyRequestBody = async (originStream, ct) =>
            {
                sessionArgs.Http3BufferedBodyReader = null;
                sessionArgs.Http3RequestBodyPump = null;
                try
                {
                    await StreamRequestBodyToOriginAsync(stream, originStream, server, sessionArgs, ct);
                    streamState.RequestClosed = true;
                }
                catch (Exception ex) when (Http3OriginBridge.IsPeerStreamAbort(ex, originStream))
                {
                    // The origin answered early and sent STOP_SENDING for the upload. Stop reading
                    // the client's body too so its unread bytes do not pin connection flow control.
                    if (!streamState.RequestClosed)
                    {
                        stream.Abort(QuicAbortDirection.Read, (long)Http3ErrorCode.RequestCancelled);
                        streamState.RequestClosed = true;
                    }

                    throw;
                }
            };
        }

        onInterimResponse = null;
        if (server.NeedsHttpInterception(endPoint) || server.EnableRfc8441)
        {
            onInterimResponse = (interim, ct) =>
                SendInterimResponseAsync(stream, interim, qpackContext, ct);
        }
    }

    /// <summary>
    ///     Interception-off H3→origin bodiless path: one <see cref="Request" /> + stream CTS, no
    ///     <see cref="SessionEventArgs" /> graph.
    ///     Dispatches to H3→H2 / H3→H3 / H3→H1 session-lite forwards.
    /// </summary>
    private static async Task HandleH3OriginFastPathAsync( // NOSONAR S107 -- Parameters kept explicit to avoid allocating options bags on hot bridge/pool paths.
        Http3QuicStream stream,
        ProxyEndPoint endPoint,
        BeforeQuicAuthenticateEventArgs authArgs,
        ProxyServer server,
        ILogger logger,
        CancellationToken cancellationToken,
        Action<SessionEventArgs?, Http3StreamState>? onSessionCreated,
        QpackContext? qpackContext,
        QuicClientConnection clientConnection,
        string method,
        string? scheme,
        string authority,
        string normalizedPath,
        List<(string Name, string Value)> regularHeaders,
        byte[]? requestBody = null,
        IPAddress? clientIp = null,
        Http3Connection? streamOwner = null)
    {
        var cts = server.RentSessionCancellation();
        // Link so connection teardown cancels stream waits even before FinalizeAllStreams runs.
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, cancellationToken);
        var streamToken = linkedCts.Token;

        var request = new Request
        {
            Method = method,
            Authority = (ByteString)authority,
            RequestUriString8 = (ByteString)normalizedPath,
            HttpVersion = HttpHeader.Version30,
            IsHttps = string.Equals(scheme, "https", StringComparison.OrdinalIgnoreCase),
            IsBodyReceived = true,
            Locked = true,
            // QPACK decode always yields lowercase names (RFC 9114); skip HPACK AsciiToLower
            // scans under the origin writeLock on H3→H2.
            HeaderNamesAreHttp2Normalized = true
        };
        foreach (var (name, value) in regularHeaders)
            request.Headers.AddHeader(new HttpHeader(name, value));
        if (requestBody is { Length: > 0 })
        {
            request.Body = requestBody;
            request.IsBodyRead = true;
            request.BodyIsWireEncoded = true;
            request.IsBodyReceived = true;
        }

        var streamState = new Http3StreamState(stream.Id, sessionArgs: null, cts);
        PublishStream(streamOwner, onSessionCreated, null, streamState);
        H3H2FastForward? fwd = null;
        var accessLog = server.LiteAccessLogSink;
        var started = accessLog == null ? 0L : System.Diagnostics.Stopwatch.GetTimestamp();
        var logged = false;

        try
        {
            if (requestBody == null && !stream.IsAtReadEnd)
                await DrainClientFinOnlyAsync(stream, streamToken);
            streamState.RequestClosed = true;

            var originAuthorityHost = authority;
            var colon = authority.LastIndexOf(':');
            if (colon > 0 && int.TryParse(authority.AsSpan(colon + 1), out _))
                originAuthorityHost = authority[..colon];
            else if (authority.Length > 0 && authority[0] == '[')
            {
                var closing = authority.IndexOf(']');
                if (closing > 0)
                    originAuthorityHost = authority[1..closing];
            }

            fwd = new H3H2FastForward
            {
                Request = request,
                ProxyEndPoint = endPoint,
                CustomUpStreamProxy = authArgs.CustomUpStreamProxy,
                UpStreamEndPoint = server.UpStreamEndPoint,
                MaxBufferedBodyBytes = server.MaxBufferedBodyBytes,
                OriginAuthorityHost = originAuthorityHost,
                SmallBody = requestBody,
            };
            fwd.CaptureOriginStatus = accessLog != null;
            Interlocked.Increment(ref H3SessionlessDispatch.Exchanges);
            if (requestBody != null)
                Interlocked.Increment(ref H3SessionlessDispatch.SmallBodies);

            // Allocate the cold-open factory only when a pool miss actually needs a session stub.
            // Warm reverse never invokes it — avoid per-stream closure+delegate on the hot path.
            SessionEventArgs? coldStub = null;
            SessionEventArgs ColdOpenSessionFactory()
            {
                if (coldStub is not null)
                    return coldStub;
                var nullStream = new HttpClientStream(
                    server, clientConnection, System.IO.Stream.Null,
                    server.BufferPool, CancellationToken.None, rentReadBuffer: false);
                var stubCts = new CancellationTokenSource();
                coldStub = new SessionEventArgs(server, endPoint, nullStream, null, stubCts);
                coldStub.IsFastPath = true;
                coldStub.CustomUpStreamProxy = authArgs.CustomUpStreamProxy;
                coldStub.UpstreamHttpProtocol = authArgs.UpstreamHttpProtocol;
                return coldStub;
            }

            if (!H3SessionlessDispatch.TryPrepare(server, endPoint, request, clientIp, fwd))
            {
                fwd.PreencodedQpackHeaders = H3SessionlessDispatch.StatusBlock(503);
                fwd.OriginStatus = 503;
            }
            else switch (authArgs.UpstreamHttpProtocol)
            {
                case UpstreamHttpProtocol.Http2:
                    await Http3OriginBridge.ForwardOverHttp2FastAsync(fwd, server, logger, streamToken,
                        ColdOpenSessionFactory);
                    break;
                case UpstreamHttpProtocol.Http3:
                    // Forced HTTP/3 only (Auto resolves elsewhere): no TCP fallback or stall replay by design,
                    // see the remarks on ForwardOverQuicFastAsync.
                    var relayed = await Http3OriginBridge.ForwardOverQuicFastAsync(
                        fwd, server, logger, streamToken, ColdOpenSessionFactory, stream);
                    if (relayed)
                    {
                        qpackContext?.InFlightMinAbsoluteIndex.TryRemove(stream.Id, out _);
                        streamState.ResponseClosed = true;
                        // Match SendResponseAsync / origin bridge: Flush before FIN so Darwin MsQuic
                        // actually emits the verbatim HEADERS(+DATA) frames (skip-Flush was banned).
                        // Verbatim coalesce may already have FINed via completeWrites:true.
                        await stream.FlushAsync(streamToken);
                        if (stream.CanWrite)
                            stream.CompleteWrites();
                        if (accessLog != null)
                        {
                            H3SessionlessDispatch.NoteAccess(accessLog, request, fwd, clientIp, started,
                                fwd.OriginStatus == 0 ? 200 : fwd.OriginStatus, null);
                            logged = true;
                        }

                        return;
                    }
                    break;
                case UpstreamHttpProtocol.Http11:
                    await Http3OriginBridge.ForwardOverTcpFastAsync(fwd, server, logger, streamToken,
                        ColdOpenSessionFactory, qpackContext);
                    break;
                default:
                    throw new InvalidOperationException(
                        $"H3 origin fast path does not support {authArgs.UpstreamHttpProtocol}.");
            }

            try
            {
                if (fwd.PreencodedQpackHeaders != null)
                {
                    var body = fwd.PreencodedBody;
                    var bodyLen = fwd.PreencodedBodyLength > 0
                        ? fwd.PreencodedBodyLength
                        : body?.Length ?? 0;
                    ReadOnlyMemory<byte> bodyMem = body is { Length: > 0 }
                        ? body.AsMemory(0, Math.Min(bodyLen, body.Length))
                        : ReadOnlyMemory<byte>.Empty;
                    try
                    {
                        if (fwd.InterimQpack != null)
                        {
                            var responseStarted = stream.ResponseStarted;
                            try
                            {
                                foreach (var interim in fwd.InterimQpack)
                                {
                                    await Http3Frame.WriteAsync(stream, Http3FrameType.Headers, interim, streamToken);
                                    await stream.FlushAsync(streamToken);
                                }
                            }
                            finally
                            {
                                stream.ResponseStarted = responseStarted;
                            }
                        }

                        await SendPreencodedResponseAsync(stream, fwd.PreencodedQpackHeaders,
                            bodyMem, fwd.PreencodedStreamBodyWriter, streamToken,
                            fwd.TrailerQpack, fwd.TrailersAfterBody, fwd.PreencodedQpackLength);
                        fwd.TrailersAfterBody = null;
                    }
                    finally
                    {
                        if (fwd.PreencodedBodyRented && body != null)
                            server.BufferPool.ReturnBuffer(body);
                        ReturnRentedQpack(fwd);
                    }
                }
                else
                {
                    var response = fwd.Response
                                   ?? new Response { StatusCode = 502, StatusDescription = "Bad Gateway", HttpVersion = HttpHeader.Version30 };
                    await SendResponseAsync(stream, response, qpackContext, streamToken);
                }

                qpackContext?.InFlightMinAbsoluteIndex.TryRemove(stream.Id, out _);
                streamState.ResponseClosed = true;
                // SendPreencoded / SendResponse often already FIN via completeWrites:true + Flush.
                // Only CompleteWrites when the write side is still open (streamed body path).
                if (stream.CanWrite)
                    stream.CompleteWrites();
                if (accessLog != null)
                {
                    var status = fwd.OriginStatus != 0
                        ? fwd.OriginStatus
                        : fwd.Response?.StatusCode ?? 200;
                    H3SessionlessDispatch.NoteAccess(accessLog, request, fwd, clientIp, started, status, null);
                    logged = true;
                }
            }
            catch (Exception ex) when (ex is QuicException || ex.GetBaseException() is QuicException)
            {
                // Client cancelled mid-body (concurrency step / throttle), or our connection closed
                // it. Do not escalate or report the exception as an error.
                if (logger.IsEnabled(LogLevel.Debug))
                    logger.LogDebug(ex, "HTTP/3 fast-path stream {StreamId} write aborted by peer", stream.Id);
            }
        }
        finally
        {
            if (fwd != null)
            {
                var lateTrailers = fwd.TrailersAfterBody;
                fwd.TrailersAfterBody = null;
                if (lateTrailers != null)
                {
                    try
                    {
                        await lateTrailers(CancellationToken.None);
                    }
                    catch (Exception)
                    {
                        // The response copy already failed; still release the origin stream.
                    }
                }

                fwd.ActiveRequest?.Dispose();
                if (accessLog != null && !logged)
                {
                    H3SessionlessDispatch.NoteAccess(accessLog, request, fwd, clientIp, started,
                        fwd.OriginStatus == 0 ? 502 : fwd.OriginStatus, "origin");
                }
            }

            if (Interlocked.CompareExchange(ref streamState.FinalizedFlag, 1, 0) == 0)
            {
                try
                {
                    // Sync Cancel runs registered callbacks on this thread and returns before the
                    // CTS is pooled. CancelAsync queues those callbacks and allocates a Task.
                    if (!cts.IsCancellationRequested)
                        cts.Cancel(); // NOSONAR S6966 -- Keep teardown inline on the H3 fast path.
                }
                catch (ObjectDisposedException)
                {
                    // Already torn down.
                }

                server.ReturnSessionCancellation(cts);
            }
        }
    }

    /// <summary>
    ///     True when the QPACK block used no dynamic-table inserts (RIC prefix 0x00 0x00).
    ///     Required before <see cref="QpackEncoder.AppendLiteralHeader"/>.
    /// </summary>
    private static bool IsStaticOnlyQpackBlock(byte[] block) =>
        block.Length >= 2 && block[0] == 0 && block[1] == 0;

    /// <summary>
    ///     True MITM H3→H1: after BeforeRequest left the exchange unchanged, reuse reverse's
    ///     <see cref="Http3OriginBridge.ForwardOverTcpFastAsync"/> instead of full session forward.
    /// </summary>
    private static bool TryMitmUnchangedH3ToH1Lite( // NOSONAR S107 -- Baseline capture args kept explicit to avoid allocating context structs on the H3 MITM hot path.
        SessionEventArgs sessionArgs,
        BeforeQuicAuthenticateEventArgs authArgs,
        Request request,
        MitmCompressedRelayHelper.HeaderRelayBaseline requestHeaderRelayBaseline,
        string? capturedRequestMethod,
        ByteString capturedRequestPath,
        ByteString capturedRequestAuthority,
        string method)
    {
        if (sessionArgs.Extras?.Retry is { Attempts: > 0 }
            || sessionArgs.MatchedRoute?.Retry is { Attempts: > 0 })
            return false;
        if (sessionArgs.IsFastPath)
            return false;
        if (authArgs.UpstreamHttpProtocol != UpstreamHttpProtocol.Http11)
            return false;
        return MitmUnchangedLiteRequestMatches(
            sessionArgs, request, requestHeaderRelayBaseline,
            capturedRequestMethod, capturedRequestPath, capturedRequestAuthority, method);
    }

    /// <summary>
    ///     True MITM H3→H3: same unchanged gate as H3→H1, but capture QPACK via
    ///     <see cref="Http3OriginBridge.ForwardOverQuicFastAsync"/> (<c>clientStream: null</c>)
    ///     then <see cref="FinishMitmPreencodedResponseAsync"/> after BeforeResponse.
    /// </summary>
    private static bool TryMitmUnchangedH3ToH3Lite( // NOSONAR S107 -- Baseline capture args kept explicit to avoid allocating context structs on the H3 MITM hot path.
        SessionEventArgs sessionArgs,
        BeforeQuicAuthenticateEventArgs authArgs,
        Request request,
        MitmCompressedRelayHelper.HeaderRelayBaseline requestHeaderRelayBaseline,
        string? capturedRequestMethod,
        ByteString capturedRequestPath,
        ByteString capturedRequestAuthority,
        string method)
    {
        if (sessionArgs.Extras?.Retry is { Attempts: > 0 }
            || sessionArgs.MatchedRoute?.Retry is { Attempts: > 0 })
            return false;
        if (sessionArgs.IsFastPath)
            return false;
        // Explicitly forced HTTP/3 only. A forced origin fails closed, so the lite forward has no TCP fallback
        // and no stall replay (see ForwardOverQuicFastAsync remarks); Auto takes the full bridge instead.
        if (authArgs.UpstreamHttpProtocol != UpstreamHttpProtocol.Http3)
            return false;
        return MitmUnchangedLiteRequestMatches(
            sessionArgs, request, requestHeaderRelayBaseline,
            capturedRequestMethod, capturedRequestPath, capturedRequestAuthority, method);
    }

    /// <summary>
    ///     True MITM H3→H2: after BeforeRequest left the exchange unchanged, reuse reverse's
    ///     <see cref="Http3OriginBridge.ForwardOverHttp2FastAsync"/> then
    ///     <see cref="FinishMitmPreencodedResponseAsync"/> after BeforeResponse.
    /// </summary>
    private static bool TryMitmUnchangedH3ToH2Lite( // NOSONAR S107 -- Baseline capture args kept explicit to avoid allocating context structs on the H3 MITM hot path.
        SessionEventArgs sessionArgs,
        BeforeQuicAuthenticateEventArgs authArgs,
        Request request,
        MitmCompressedRelayHelper.HeaderRelayBaseline requestHeaderRelayBaseline,
        string? capturedRequestMethod,
        ByteString capturedRequestPath,
        ByteString capturedRequestAuthority,
        string method)
    {
        if (sessionArgs.Extras?.Retry is { Attempts: > 0 }
            || sessionArgs.MatchedRoute?.Retry is { Attempts: > 0 })
            return false;
        if (sessionArgs.IsFastPath)
            return false;
        if (authArgs.UpstreamHttpProtocol != UpstreamHttpProtocol.Http2)
            return false;
        return MitmUnchangedLiteRequestMatches(
            sessionArgs, request, requestHeaderRelayBaseline,
            capturedRequestMethod, capturedRequestPath, capturedRequestAuthority, method);
    }

    private static bool MitmUnchangedLiteRequestMatches( // NOSONAR S107
        SessionEventArgs sessionArgs,
        Request request,
        MitmCompressedRelayHelper.HeaderRelayBaseline requestHeaderRelayBaseline,
        string? capturedRequestMethod,
        ByteString capturedRequestPath,
        ByteString capturedRequestAuthority,
        string method)
    {
        // Lite copies origin DATA without OnResponseBodyWrite; intercept body hooks need the full forward.
        if (sessionArgs.Server.HasOnResponseBodyWriteSubscribers)
            return false;
        if (request.CancelRequest
            || (sessionArgs.HttpClient.HasResponse && sessionArgs.HttpClient.Response.Locked))
            return false;
        if (request.IsBodyRead || request.BodyAvailable)
            return false;
        if (method is not ("GET" or "HEAD" or "DELETE" or "OPTIONS"))
            return false;
        if (!MitmCompressedRelayHelper.AllowsCompressedRelay(
                requestHeaderRelayBaseline, request.Headers,
                MitmCompressedRelayHelper.DefaultMaxAppendHeaders, out _))
            return false;
        if (!string.Equals(request.Method, capturedRequestMethod, StringComparison.Ordinal))
            return false;
        if (!request.RequestUriString8.Equals(capturedRequestPath))
            return false;
        return request.Authority.Equals(capturedRequestAuthority);
    }

    /// <summary>
    ///     After H3→H1 / H3→H2 / H3→H3 MITM lite origin fetch: BeforeResponse, then static QPACK
    ///     relay or full re-encode. Never emits before the response handler (noop-safe).
    /// </summary>
    private static async Task FinishMitmPreencodedResponseAsync( // NOSONAR S3776 -- MITM lite emit stays one method; splitting adds await/state-machine risk.
        SessionEventArgs sessionArgs,
        H3H2FastForward fwd,
        Http3QuicStream stream,
        ProxyServer server,
        Func<SessionEventArgs, Task> onBeforeResponse,
        QpackContext? qpackContext,
        CancellationToken cancellationToken)
    {
        MaterializeRentedQpack(fwd);
        var response = sessionArgs.HttpClient.Response;
        response.Headers.ArmMitmRelayBaseline();
        var respStatusBaseline = response.StatusCode;
        var respBodyRead = response.IsBodyRead;
        var respBodyAvailable = response.BodyAvailable;
        var respWriter = response.StreamBodyWriter;

        await onBeforeResponse(sessionArgs);
        await server.ApplyHttp3ClientResponseCompressionAsync(sessionArgs);

        var respHeaderRelayBaseline = response.Headers.TakeMitmRelayBaseline();
        var responseBodyUnchanged = response.StatusCode == respStatusBaseline
                                    && response.IsBodyRead == respBodyRead
                                    && response.BodyAvailable == respBodyAvailable
                                    && response.StreamBodyWriter == respWriter;

        // Match H2 fast-path: skip Via on transparent/SOCKS; append handler/Via literals
        // onto static QPACK instead of full re-encode when handlers left body unchanged.
        var injectVia = !sessionArgs.IsFastPath
                        && !sessionArgs.IsTransparent
                        && !sessionArgs.IsSocks
                        && !string.IsNullOrEmpty(server.ViaHeaderPseudonym);
        byte[] qpackHeaders = null!;
        MitmCompressedRelayHelper.AddedHeaderBuffer addedRespHeaders = default;
        var canRelayPreencoded = responseBodyUnchanged
                                 && fwd.PreencodedQpackHeaders != null
                                 && IsStaticOnlyQpackBlock(fwd.PreencodedQpackHeaders)
                                 && MitmStaticRebuildHelper.TryPrepareStaticQpackRelay(
                                     fwd.PreencodedQpackHeaders, respHeaderRelayBaseline,
                                     response.Headers, out qpackHeaders, out addedRespHeaders);

        if (canRelayPreencoded)
        {
            for (var i = 0; i < addedRespHeaders.Count; i++)
            {
                var h = addedRespHeaders[i];
                qpackHeaders = QpackEncoder.AppendLiteralHeader(qpackHeaders, h.Name, h.Value);
            }

            if (injectVia && !addedRespHeaders.ContainsName("via")
                           && !response.Headers.HeaderExists("via"))
            {
                qpackHeaders = QpackEncoder.AppendLiteralHeader(qpackHeaders, "via",
                    $"3.0 {server.ViaHeaderPseudonym}");
            }

            var body = fwd.PreencodedBody;
            var bodyLen = fwd.PreencodedBodyLength > 0
                ? fwd.PreencodedBodyLength
                : body?.Length ?? 0;
            ReadOnlyMemory<byte> bodyMem = body is { Length: > 0 }
                ? body.AsMemory(0, Math.Min(bodyLen, body.Length))
                : ReadOnlyMemory<byte>.Empty;
            try
            {
                await SendPreencodedResponseAsync(stream, qpackHeaders,
                    bodyMem, fwd.PreencodedStreamBodyWriter, cancellationToken);
            }
            finally
            {
                if (fwd.PreencodedBodyRented && body != null)
                    server.BufferPool.ReturnBuffer(body);
            }
        }
        else
        {
            if (injectVia)
                response.Headers.AddHeader(
                    new HttpHeader("via", $"3.0 {server.ViaHeaderPseudonym}"));

            // H2 MITM stamps Body in ForwardOverHttp2FastAsync; H1 Tcp copies onto the seed.
            // H3 Quic capture may leave Body null with payload only in PreencodedBody — materialize
            // before SendResponseAsync so Content-Length is not emitted without DATA.
            if (!response.BodyAvailable && fwd.PreencodedBody != null)
            {
                var len = fwd.PreencodedBodyLength > 0
                    ? fwd.PreencodedBodyLength
                    : fwd.PreencodedBody.Length;
                if (len <= 0)
                {
                    response.Body = [];
                }
                else if (!fwd.PreencodedBodyRented && fwd.PreencodedBody.Length == len)
                {
                    response.Body = fwd.PreencodedBody;
                }
                else
                {
                    var copy = new byte[len];
                    Buffer.BlockCopy(fwd.PreencodedBody, 0, copy, 0, len);
                    response.Body = copy;
                    if (fwd.PreencodedBodyRented)
                    {
                        server.BufferPool.ReturnBuffer(fwd.PreencodedBody);
                        fwd.PreencodedBodyRented = false;
                    }
                }

                response.BodyIsWireEncoded = true;
                fwd.PreencodedBody = null;
            }
            else if (fwd.PreencodedBodyRented && fwd.PreencodedBody != null)
            {
                // Response.Body holds an owned copy; return the rented Preencoded buffer.
                server.BufferPool.ReturnBuffer(fwd.PreencodedBody);
                fwd.PreencodedBodyRented = false;
            }

            await SendResponseAsync(stream, response, qpackContext, cancellationToken);
        }
    }

    internal static bool IsQuicAbort(Exception ex) =>
        ex is QuicException || ex.GetBaseException() is QuicException;

    /// <summary>
    ///     Consumes remaining client DATA until END_STREAM without exposing a body (bodiless GET/HEAD).
    ///     Used on the interception-off fast path so we never allocate Http3RequestBodyPump closures.
    /// </summary>
    internal static async Task DrainClientFinOnlyAsync(Http3QuicStream stream, CancellationToken ct)
    {
        while (true)
        {
            var frame = await Http3Frame.ReadAsync(stream, maxPayloadBytes: 0, ct);
            if (frame is null)
                return;
            try
            {
                if (frame.Type == Http3FrameType.Headers)
                    return; // trailers; nothing to forward on bodiless GET
                if (frame.Type != Http3FrameType.Data)
                    throw new Http3StreamException(Http3ErrorCode.FrameUnexpected,
                        $"Unexpected frame type 0x{frame.Type:X} while draining bodiless request FIN.");
                if (frame.Payload.Length > 0)
                    throw new Http3StreamException(Http3ErrorCode.MessageError,
                        "Bodiless request received non-empty DATA.");
            }
            finally
            {
                frame.ReturnPayload();
            }
        }
    }

    /// <summary>
    ///     Reads DATA frames from the client stream until END_STREAM into a bounded buffer (wire bytes).
    ///     Used by <see cref="SessionEventArgs.GetRequestBody" />; does <b>not</b> fire
    ///     <c>OnRequestBodyWrite</c> (whole-body read bypasses the streaming hook, matching HTTP/1.1).
    /// </summary>
    private static async Task<byte[]> BufferRequestBodyAsync(
        Http3QuicStream stream,
        Request request,
        ProxyServer server,
        SessionEventArgs sessionArgs,
        CancellationToken ct)
    {
        var body = new MemoryStream();
        var maxBufferedBodyBytes = sessionArgs.MaxBufferedBodyBytes ?? server.MaxBufferedBodyBytes;
        var maxFrame = server.ResourceLimits.MaxHttp3FramePayloadBytes;
        var fieldSectionLimit = server.MaxDecodedHeaderListBytes;
        var boundedBody = new BoundedWriteStream(body, maxBufferedBodyBytes, server.PolicyModes[PolicyFamily.BodyBudget]);
        try
        {
            while (true)
            {
                var header = await Http3Frame.ReadFrameHeaderAsync(stream, ct);
                if (header is null) break;
                var payloadLimit = Http3Frame.PayloadLimitForFrameType(
                    header.Value.Type, fieldSectionLimit, maxFrame);
                var frame = await Http3Frame.ReadPayloadAfterHeaderAsync(
                    stream, header.Value, payloadLimit, ct);
                try
                {
                    switch (frame.Type)
                    {
                        case Http3FrameType.Data:
                            await boundedBody.WriteAsync(frame.Payload, ct);
                            break;
                        case Http3FrameType.Headers:
                            var trailers = QpackDecoder.Decode(frame.Payload.Span);
                            foreach (var (name, value) in trailers)
                                request.TrailingHeaders.AddHeader(new HttpHeader(name, value));
                            break;
                    }
                }
                finally
                {
                    frame.ReturnPayload();
                }
            }

            request.IsBodyReceived = true;
            return body.ToArray();
        }
        finally
        {
            await body.DisposeAsync();
        }
    }

    /// <summary>
    ///     Streams client DATA frames to the origin QUIC stream as they arrive, optionally firing
    ///     <c>OnRequestBodyWrite</c> per frame (one-frame lookahead for accurate <c>IsLastChunk</c>).
    ///     Wire bytes are passed through without decompression/recompression. Consumes until FIN
    ///     even when there are zero DATA frames (GET).
    /// </summary>
    private static async Task StreamRequestBodyToOriginAsync( // NOSONAR S3776 -- Protocol/state-machine path; splitting further creates disproportionate regression risk.
        Http3QuicStream clientStream,
        Http3QuicStream originStream,
        ProxyServer server,
        SessionEventArgs sessionArgs,
        CancellationToken ct)
    {
        await StreamRequestBodyToWriteAsync(
            clientStream,
            async (data, writeCt) =>
            {
                await Http3Frame.WriteAsync(originStream, Http3FrameType.Data, data, writeCt);
            },
            server,
            sessionArgs,
            ct,
            onTrailerFrame: async (payload, writeCt) =>
            {
                await Http3Frame.WriteAsync(originStream, Http3FrameType.Headers, payload, writeCt);
            });
        await originStream.FlushAsync(ct);
    }

    /// <summary>
    ///     Streams client DATA payloads to <paramref name="writeData"/> (H3→H1 / H3→H2 / shared pump).
    /// </summary>
    private static async Task StreamRequestBodyToWriteAsync( // NOSONAR S3776 -- Protocol/state-machine path; splitting further creates disproportionate regression risk.
        Http3QuicStream clientStream,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> writeData,
        ProxyServer server,
        SessionEventArgs sessionArgs,
        CancellationToken ct,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask>? onTrailerFrame = null)
    {
        var request = sessionArgs.HttpClient.Request;
        var hasHook = !sessionArgs.IsFastPath && server.HasOnRequestBodyWriteSubscribers;

        if (!hasHook)
        {
            var maxFrame = server.ResourceLimits.MaxHttp3FramePayloadBytes;
            while (true)
            {
                var header = await Http3Frame.ReadFrameHeaderAsync(clientStream, ct);
                if (header is null) break;
                if (header.Value.Type == Http3FrameType.Data)
                {
                    if (header.Value.Length > 0)
                        await Http3Frame.CopyPayloadAsync(clientStream, header.Value.Length, Http3Frame.RelayUnitBytes, writeData, ct);
                    continue;
                }

                var frame = await Http3Frame.ReadPayloadAfterHeaderAsync(clientStream, header.Value, maxFrame, ct);
                try
                {
                    if (frame.Type == Http3FrameType.Headers)
                    {
                        if (onTrailerFrame != null)
                            await onTrailerFrame(frame.Payload, ct);
                        var trailers = QpackDecoder.Decode(frame.Payload.Span);
                        foreach (var (name, value) in trailers)
                            request.TrailingHeaders.AddHeader(new HttpHeader(name, value));
                    }
                }
                finally
                {
                    frame.ReturnPayload();
                }
            }
        }
        else
        {
            var maxFrame = server.ResourceLimits.MaxHttp3FramePayloadBytes;
            var current = await Http3Frame.ReadAsync(clientStream, maxPayloadBytes: maxFrame, ct);
            while (current != null)
            {
                var next = await Http3Frame.ReadAsync(clientStream, maxPayloadBytes: maxFrame, ct);
                var isLast = next == null || next.Type == Http3FrameType.Headers;

                try
                {
                    if (current.Type == Http3FrameType.Data)
                    {
                        var hookArgs = new BeforeBodyWriteEventArgs(
                            sessionArgs, current.Payload.ToArray(), isChunked: true, isLastChunk: isLast);
                        await server.OnBeforeRequestBodyWrite(hookArgs);

                        if (hookArgs.BodyBytes is { Length: > 0 })
                            await writeData(hookArgs.BodyBytes, ct);

                        if (hookArgs.IsLastChunk && !isLast)
                        {
                            clientStream.Abort(QuicAbortDirection.Read, (long)Http3ErrorCode.RequestCancelled);
                            next?.ReturnPayload();
                            break;
                        }
                    }
                    else if (current.Type == Http3FrameType.Headers)
                    {
                        if (onTrailerFrame != null)
                            await onTrailerFrame(current.Payload, ct);
                        var trailerList = QpackDecoder.Decode(current.Payload.Span);
                        foreach (var (name, value) in trailerList)
                            request.TrailingHeaders.AddHeader(new HttpHeader(name, value));
                    }
                }
                finally
                {
                    current.ReturnPayload();
                }

                current = next;
            }
        }

        request.IsBodyReceived = true;
    }

    /// <summary>
    ///     Sends a minimal, headers-only response (no body) with the given status code and immediately
    ///     completes the stream's write side. Used for error paths detected before any real response is
    ///     available, e.g. a request-body budget breach (RFC 9110 §15.5.14, status 413).
    /// </summary>
    private static async Task SendSimpleStatusResponseAsync(
        Http3QuicStream stream, int statusCode, QpackContext? qpackContext, CancellationToken ct)
    {
        var headers = new List<(string, string)> { (":status", statusCode.ToString()) };
        var encoded = QpackEncoder.Encode(headers, qpackContext);
        var scratch = Http3FrameScratch.Rent();
        try
        {
            await Http3Frame.WriteAsync(stream, Http3FrameType.Headers, encoded, ct, completeWrites: true,
                scratch: scratch);
            await stream.FlushAsync(ct);
        }
        finally
        {
            scratch.Return();
        }
        // completeWrites:true already FINed the Http3QuicStream write side.
    }

    /// <summary>
    ///     Sends a single HTTP/3 1xx interim response HEADERS frame to the client without closing the
    ///     stream write side. <c>CompleteWrites()</c> is intentionally NOT called — the response is still
    ///     in progress.
    /// </summary>
    private static async Task SendInterimResponseAsync(
        Http3QuicStream stream, Response response, QpackContext? qpackContext, CancellationToken ct)
    {
        var responseStarted = stream.ResponseStarted;
        var headers = new List<(string, string)> { (":status", StatusCodeString(response.StatusCode)) };
        foreach (var header in response.Headers)
        {
            var name = HasUpperAscii(header.Name) ? header.Name.ToLowerInvariant() : header.Name;
            if (name is "connection" or "keep-alive" or "proxy-connection"
                or "transfer-encoding" or "upgrade")
                continue;
            headers.Add((name, header.Value));
        }
        var encoded = QpackEncoder.Encode(headers, qpackContext);
        var scratch = Http3FrameScratch.Rent();
        try
        {
            await Http3Frame.WriteAsync(stream, Http3FrameType.Headers, encoded, ct, scratch: scratch);
            await stream.FlushAsync(ct);
        }
        finally
        {
            stream.ResponseStarted = responseStarted;
            scratch.Return();
        }
    }

    /// <summary>
    ///     Writes a pre-encoded QPACK HEADERS block (+ optional DATA) from the H3→H1 one-pass path.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal static async ValueTask SendPreencodedResponseAsync(
        Http3QuicStream stream,
        byte[] qpackHeaders,
        ReadOnlyMemory<byte> body,
        Func<Stream, CancellationToken, Task>? streamBodyWriter,
        CancellationToken ct,
        byte[]? trailerQpack = null,
        Func<CancellationToken, Task<byte[]?>>? trailersAfterBody = null,
        int qpackLength = 0)
    {
        if (qpackLength <= 0 || qpackLength > qpackHeaders.Length)
            qpackLength = qpackHeaders.Length;
        ReadOnlyMemory<byte> headers = qpackHeaders.AsMemory(0, qpackLength);
        var scratch = Http3FrameScratch.Rent();
        try
        {
            if (streamBodyWriter != null)
            {
                await Http3Frame.WriteAsync(stream, Http3FrameType.Headers, headers, ct, scratch: scratch);
                var bodyWriter = new Http3DataBodyWriter(stream, scratch);
                await streamBodyWriter(bodyWriter, ct);
                var lateTrailers = trailersAfterBody == null ? null : await trailersAfterBody(ct);
                var trailers = lateTrailers ?? trailerQpack;
                if (trailers is { Length: > 0 })
                    await Http3Frame.WriteAsync(stream, Http3FrameType.Headers, trailers, ct, completeWrites: true,
                        scratch: scratch);
                await stream.FlushAsync(ct);
                return;
            }

            var hasTrailers = trailerQpack is { Length: > 0 };
            // HEADERS and a small DATA body share one STREAM write with FIN. A second write plus Flush
            // was three schedule hops on the managed stack.
            var packed = 16 + headers.Length + (body.Length > 0 ? 16 + body.Length : 0);
            if (!hasTrailers && packed <= 16 * 1024)
            {
                if (body.Length > 0)
                    await Http3Frame.WriteHeadersAndDataAsync(stream, headers, body, ct, completeWrites: true);
                else
                    await Http3Frame.WriteAsync(stream, Http3FrameType.Headers, headers, ct, completeWrites: true);
                if (stream.RequiresExplicitFlush)
                    await stream.FlushAsync(ct);
                return;
            }

            if (body.Length >= 16 * 1024 && !hasTrailers)
            {
                await Http3Frame.WriteHeadersAndDataAsync(stream, headers, body, ct, completeWrites: true);
                if (stream.RequiresExplicitFlush)
                    await stream.FlushAsync(ct);
                return;
            }

            if (body.Length > 0)
            {
                await Http3Frame.WriteAsync(stream, Http3FrameType.Headers, headers, ct, scratch: scratch);
                await Http3Frame.WriteAsync(stream, Http3FrameType.Data, body, ct, completeWrites: !hasTrailers,
                    scratch: scratch);
            }
            else
            {
                await Http3Frame.WriteAsync(stream, Http3FrameType.Headers, headers, ct, completeWrites: !hasTrailers,
                    scratch: scratch);
            }

            if (hasTrailers)
                await Http3Frame.WriteAsync(stream, Http3FrameType.Headers, trailerQpack, ct, completeWrites: true,
                    scratch: scratch);

            await stream.FlushAsync(ct);
        }
        finally
        {
            scratch.Return();
        }
    }

    /// <summary>
    ///     Reads a known-length POST/PUT body of at most <see cref="H3SessionlessDispatch.MaxSmallBodyBytes"/>
    ///     directly into a single exact-length buffer, so the stream payload is copied exactly once.
    /// </summary>
    private static async Task<byte[]> ReadSmallRequestBodyAsync(
        Http3QuicStream stream, int length, ProxyServer server, CancellationToken ct)
    {
        if (length == 0)
        {
            await DrainClientFinOnlyAsync(stream, ct);
            return [];
        }

        var exact = new byte[length];
        var filled = 0;
        while (filled < length)
        {
            var frame = await Http3Frame.ReadAsync(stream, Math.Max(length, 1), ct);
            if (frame is null)
                throw new Http3StreamException(Http3ErrorCode.MessageError, "Small request body ended early.");
            try
            {
                if (frame.Type == Http3FrameType.Data)
                {
                    if (filled + frame.Payload.Length > length)
                    {
                        throw new Http3StreamException(Http3ErrorCode.MessageError,
                            "Small request body exceeded content-length.");
                    }

                    frame.Payload.Span.CopyTo(exact.AsSpan(filled));
                    filled += frame.Payload.Length;
                }
                else if (frame.Type == Http3FrameType.Headers)
                {
                    if (filled != length)
                    {
                        throw new Http3StreamException(Http3ErrorCode.MessageError,
                            "Request trailers arrived before the declared body.");
                    }

                    break;
                }
                else
                {
                    throw new Http3StreamException(Http3ErrorCode.FrameUnexpected,
                        $"Unexpected frame type 0x{frame.Type:X} in a small request body.");
                }
            }
            finally
            {
                frame.ReturnPayload();
            }
        }

        while (true)
        {
            var fin = await Http3Frame.ReadAsync(stream, 16 * 1024, ct);
            if (fin is null)
                break;
            try
            {
                if (fin.Type == Http3FrameType.Headers)
                    continue;
                if (fin.Type != Http3FrameType.Data || fin.Payload.Length > 0)
                {
                    throw new Http3StreamException(Http3ErrorCode.MessageError,
                        "Small request body continued after content-length.");
                }
            }
            finally
            {
                fin.ReturnPayload();
            }
        }

        return exact;
    }

    /// <summary>
    ///     Sends the HTTP/3 response (HEADERS frame + optional DATA frames) to the client stream.
    /// </summary>
    private static async Task SendResponseAsync(Http3QuicStream stream, Response response, QpackContext? qpackContext, CancellationToken ct)
    {
        // EncodeResponse already omits transfer-encoding; avoid a RemoveHeader scan on the hot path
        // when HPACK already produced lowercase names (H3→H2).
        if (!response.HeaderNamesAreHttp2Normalized)
            response.Headers.RemoveHeader("transfer-encoding");

        var qpackHeaders = QpackEncoder.EncodeResponse(response, qpackContext);
        var hasTrailers = response.HasTrailingHeaders;

        if (response.StreamBodyWriter != null && !response.IsBodySent)
        {
            await SendStreamedResponseAsync(stream, response, qpackHeaders, qpackContext, hasTrailers, ct);
            return;
        }

        var scratch = Http3FrameScratch.Rent();
        try
        {
            await SendBufferedResponseAsync(stream, response, qpackHeaders, qpackContext, hasTrailers, ct, scratch);
        }
        finally
        {
            scratch.Return();
        }
    }

    private static async Task SendBufferedResponseAsync(
        Http3QuicStream stream, Response response, byte[] qpackHeaders, QpackContext? qpackContext, bool hasTrailers,
        CancellationToken ct, Http3FrameScratch scratch)
    {

        // Send body if present. Ok()/Respond assign Body without setting IsBodyRead (H1 uses
        // BodyAvailable); requiring IsBodyRead alone dropped every synthetic H3 response body.
        // Match H1 WriteResponseAsync / H2 EmitBuffered: recompress when Body is plain and
        // Content-Encoding is set (SetResponseBody after GetResponseBody). Wire-eager buffers
        // set BodyIsWireEncoded and must not be recompressed.
        // 204/304/HEAD may set IsBodyRead with no BodyInternal — never call Body (throws
        // BodyNotFoundException) when BodyAvailable is false.
        byte[]? body;
        if (response.RequestMethod == "HEAD")
        {
            body = Array.Empty<byte>();
        }
        else if (response.BodyAvailable)
        {
            body = !response.BodyIsWireEncoded && response.ContentEncoding != null
                ? response.CompressBodyAndUpdateContentLength()
                : response.Body;
        }
        else if (response.IsBodyRead)
        {
            body = Array.Empty<byte>();
        }
        else
        {
            body = null;
        }

        // Size-gated HEADERS+DATA coalesce for already-buffered medium/large bodies only
        // (lossy / compare-bodies ≥ 16 KiB). Tiny GET keeps separate writes — full coalesce
        // there raised cool absolutes and missed Windows CI (latency bundle revert).
        // A pooled body may be longer than the bytes that were read. Send that prefix, then
        // return the array once the write has consumed it.
        try
        {
            var payload = WirePayload(response, body);
            if (payload.Length >= 16 * 1024 && !hasTrailers)
            {
                await Http3Frame.WriteHeadersAndDataAsync(stream, qpackHeaders, payload, ct, completeWrites: true);
                await stream.FlushAsync(ct);
                return;
            }

            if (payload.Length > 0)
            {
                await Http3Frame.WriteAsync(stream, Http3FrameType.Headers, qpackHeaders, ct, scratch: scratch);
                await Http3Frame.WriteAsync(stream, Http3FrameType.Data, payload, ct, completeWrites: !hasTrailers,
                    scratch: scratch);
            }
            else
            {
                await Http3Frame.WriteAsync(stream, Http3FrameType.Headers, qpackHeaders, ct, completeWrites: !hasTrailers,
                    scratch: scratch);
            }

            if (hasTrailers)
            {
                var trailerBlock = QpackEncoder.Encode(
                    response.TrailingHeaders.Select(h => (h.Name, h.Value)), qpackContext);
                await Http3Frame.WriteAsync(stream, Http3FrameType.Headers, trailerBlock, ct, completeWrites: true,
                    scratch: scratch);
            }

            await stream.FlushAsync(ct);
        }
        finally
        {
            response.ReturnPooledBody();
        }
    }

    private static ReadOnlyMemory<byte> WirePayload(Response response, byte[]? body)
    {
        if (body is not { Length: > 0 })
        {
            return ReadOnlyMemory<byte>.Empty;
        }

        if (response.ReleaseBodyToArrayPool && ReferenceEquals(body, response.Body))
        {
            var count = response.PooledBodyCount;
            if ((uint)count > (uint)body.Length)
            {
                count = body.Length;
            }

            return count <= 0 ? ReadOnlyMemory<byte>.Empty : body.AsMemory(0, count);
        }

        return body;
    }

    /// <summary>
    ///     HEADERS + streamed DATA (+ optional trailer HEADERS) for origin-bridged H3 bodies.
    /// </summary>
    private static async Task SendStreamedResponseAsync(
        Http3QuicStream stream, Response response, ReadOnlyMemory<byte> qpackHeaders,
        QpackContext? qpackContext, bool hasTrailers, CancellationToken ct)
    {
        var scratch = Http3FrameScratch.Rent();
        try
        {
            await Http3Frame.WriteAsync(stream, Http3FrameType.Headers, qpackHeaders, ct, scratch: scratch);
            // Http3OriginBridge streams the origin body; drain it as DATA frames (same contract as
            // H1 BodyStreamWriter / H2 EmitSyntheticResponseAsync).
            // Http3DataBodyWriter never FINs (completeWrites stays false) so trailers can follow.
            var bodyWriter = new Http3DataBodyWriter(stream, scratch);
            await response.StreamBodyWriter!(bodyWriter, ct);
            response.IsBodySent = true;
            if (hasTrailers)
            {
                var trailerBlock = QpackEncoder.Encode(
                    response.TrailingHeaders.Select(h => (h.Name, h.Value)), qpackContext);
                await Http3Frame.WriteAsync(stream, Http3FrameType.Headers, trailerBlock, ct, completeWrites: true,
                    scratch: scratch);
            }
        }
        finally
        {
            scratch.Return();
        }

        // Always Flush — Darwin MsQuic requires an explicit Flush before FIN is observed.
        await stream.FlushAsync(ct);
    }

    private static string StatusCodeString(int statusCode) => statusCode switch
    {
        200 => "200",
        204 => "204",
        301 => "301",
        302 => "302",
        304 => "304",
        400 => "400",
        404 => "404",
        500 => "500",
        502 => "502",
        503 => "503",
        _ => statusCode.ToString()
    };

    private static bool HasUpperAscii(string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c is >= 'A' and <= 'Z') return true;
        }

        return false;
    }

    /// <summary>
    ///     Adapts <see cref="Response.StreamBodyWriter"/> writes into HTTP/3 DATA frames on a request stream.
    /// </summary>
    private sealed class Http3DataBodyWriter : Stream
    {
        private readonly Http3QuicStream _stream;
        private readonly Http3FrameScratch? _scratch;

        public Http3DataBodyWriter(Http3QuicStream stream, Http3FrameScratch? scratch = null)
        {
            _stream = stream;
            _scratch = scratch;
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override Task FlushAsync(CancellationToken cancellationToken) =>
            _stream.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) =>
            throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException("Use WriteAsync.");

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (buffer.IsEmpty) return default;
            return Http3Frame.WriteAsync(_stream, Http3FrameType.Data, buffer, cancellationToken, scratch: _scratch);
        }
    }

    /// <summary>
    ///     Extracts HTTP/3 pseudo-headers from the decoded field section and returns them alongside
    ///     the remaining regular headers.
    /// </summary>
    internal static (string? Method, string? Scheme, string? Authority, string? Path, string? Protocol)
        ExtractPseudoHeaders(List<(string Name, string Value)> fields)
    {
        string? method = null, scheme = null, authority = null, path = null, protocol = null;
        var write = 0;
        var sawRegularField = false;
        for (var i = 0; i < fields.Count; i++)
        {
            var (name, value) = fields[i];
            // RFC 9114 §4.3: every pseudo-header precedes the regular fields, and none repeats. A repeated
            // :path/:authority/:method would otherwise be resolved last-wins here while another hop on the
            // path may pick the first, which is a request-smuggling / cache-poisoning primitive.
            if (name.StartsWith(':') && sawRegularField)
                throw new Http3StreamException(Http3ErrorCode.MessageError,
                    $"Pseudo-header {name} appears after a regular field.");

            switch (name)
            {
                case ":method": method = SetOnce(method, value, name); break;
                case ":scheme": scheme = SetOnce(scheme, value, name); break;
                case ":authority": authority = SetOnce(authority, value, name); break;
                case ":path": path = SetOnce(path, value, name); break;
                case ":protocol": protocol = SetOnce(protocol, value, name); break;
                default:
                    if (!name.StartsWith(':'))
                    {
                        sawRegularField = true;
                        fields[write++] = fields[i];
                    }

                    break;
            }
        }

        if (write < fields.Count)
            fields.RemoveRange(write, fields.Count - write);
        return (method, scheme, authority, path, protocol);
    }

    private static readonly Stack<List<(string Name, string Value)>> HeaderListPool = new();

    private static readonly System.Threading.Lock HeaderListGate = new();

    private static void PublishStream(
        Http3Connection? owner,
        Action<SessionEventArgs?, Http3StreamState>? callback,
        SessionEventArgs? args,
        Http3StreamState state)
    {
        owner?.RegisterActiveStream(state.StreamId, state);
        callback?.Invoke(args, state);
    }

    internal static List<(string Name, string Value)> RentHeaderList()
    {
        lock (HeaderListGate)
        {
            if (HeaderListPool.Count > 0)
            {
                var pooled = HeaderListPool.Pop();
                pooled.Clear();
                return pooled;
            }
        }

        return new List<(string, string)>(8);
    }

    internal static void ReturnHeaderList(List<(string Name, string Value)> list)
    {
        if (list.Capacity > 64)
            return;
        list.Clear();
        lock (HeaderListGate)
        {
            if (HeaderListPool.Count < 64)
                HeaderListPool.Push(list);
        }
    }

    internal static void MaterializeRentedQpack(H3H2FastForward fwd)
    {
        if (!fwd.PreencodedQpackRented || fwd.PreencodedQpackHeaders == null)
            return;
        var len = fwd.PreencodedQpackLength;
        if (len <= 0 || len > fwd.PreencodedQpackHeaders.Length)
            len = fwd.PreencodedQpackHeaders.Length;
        if (len == fwd.PreencodedQpackHeaders.Length)
            return;

        var exact = GC.AllocateUninitializedArray<byte>(len);
        fwd.PreencodedQpackHeaders.AsSpan(0, len).CopyTo(exact);
        System.Buffers.ArrayPool<byte>.Shared.Return(fwd.PreencodedQpackHeaders);
        fwd.PreencodedQpackHeaders = exact;
        fwd.PreencodedQpackLength = len;
        fwd.PreencodedQpackRented = false;
    }

    internal static void ReturnRentedQpack(H3H2FastForward fwd)
    {
        if (!fwd.PreencodedQpackRented || fwd.PreencodedQpackHeaders == null)
            return;
        var len = fwd.PreencodedQpackLength > 0
            ? Math.Min(fwd.PreencodedQpackLength, fwd.PreencodedQpackHeaders.Length)
            : fwd.PreencodedQpackHeaders.Length;
        System.Security.Cryptography.CryptographicOperations.ZeroMemory(fwd.PreencodedQpackHeaders.AsSpan(0, len));
        System.Buffers.ArrayPool<byte>.Shared.Return(fwd.PreencodedQpackHeaders);
        fwd.PreencodedQpackHeaders = null;
        fwd.PreencodedQpackRented = false;
    }

    private static string SetOnce(string? current, string value, string name) =>
        current is null
            ? value
            : throw new Http3StreamException(Http3ErrorCode.MessageError, $"Duplicate {name} pseudo-header.");

    internal static Task SendSimpleStatusForTunnelAsync(
        Http3QuicStream stream, int statusCode, QpackContext? qpackContext, CancellationToken ct) =>
        SendSimpleStatusResponseAsync(stream, statusCode, qpackContext, ct);

    internal static Task SendResponseForTunnelAsync(
        Http3QuicStream stream, Response response, QpackContext? qpackContext, CancellationToken ct) =>
        SendResponseAsync(stream, response, qpackContext, ct);

}
#pragma warning restore CA1416
