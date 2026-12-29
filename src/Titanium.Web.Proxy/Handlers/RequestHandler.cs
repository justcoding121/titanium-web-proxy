using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Web.Proxy.Diagnostics;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Exceptions;
using Titanium.Web.Proxy.Extensions;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Http.Responses;
using Titanium.Web.Proxy.Logging;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Options;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.Network.Quic;
using Titanium.Web.Proxy.Network.Streams;
using Titanium.Web.Proxy.Network.Tcp;
using Titanium.Web.Proxy.Shared;

namespace Titanium.Web.Proxy;

/// <summary>
///     Handle the request
/// </summary>
public partial class ProxyServer
{
    /// <summary>
    ///     This is the core request handler method for a particular connection from client.
    ///     Will create new session (request/response) sequence until
    ///     client/server abruptly terminates connection or by normal HTTP termination.
    /// </summary>
    /// <param name="endPoint">The proxy endpoint.</param>
    /// <param name="clientStream">The client stream.</param>
    /// <param name="cancellationTokenSource">The cancellation token source for this async task.</param>
    /// <param name="connectArgs">The Connect request if this is a HTTPS request from explicit endpoint.</param>
    /// <param name="prefetchConnectionTask">Prefetched server connection for current client using Connect/SNI headers.</param>
    /// <param name="isHttps">Is HTTPS</param>
    private async Task HandleHttpSessionRequest(ProxyEndPoint endPoint, HttpClientStream clientStream, // NOSONAR S3776 -- This protocol/state-machine path shares mutable parsing or transport state; splitting it further would create disproportionate regression risk.
        CancellationTokenSource cancellationTokenSource, TunnelConnectSessionEventArgs? connectArgs = null,
        Task<TcpServerConnection?>? prefetchConnectionTask = null, bool isHttps = false,
        UpstreamHttpProtocol? upstreamHttpProtocol = null)
    {
        var connectRequest = connectArgs?.HttpClient.ConnectRequest;

        var prefetchTask = prefetchConnectionTask;
        TcpServerConnection? connection = null;
        var closeServerConnection = false;
        SessionEventArgs? reusable = null;
        var allowMitmUnchangedRecycle = false;

        try
        {
            var cancellationToken = cancellationTokenSource.Token;

            // One registry for every keep-alive request on this client socket. Reset() clears a
            // prior firing so we do not allocate a new registry per GET.
            var headerDeadlineRegistry = new DeadlineRegistry();
            // Reused across KA on the H1 terminate lite path (ResetForKeepAlive); NC exits after one GET.
            Request? liteRequest = null;

            // Loop through each subsequent request on this particular client connection
            // (assuming HTTP connection is kept alive by client)
            while (true)
            {
                if (clientStream.IsClosed) return;

                var flatUpstream = upstreamHttpProtocol ?? connectArgs?.UpstreamHttpProtocol;
                if (Network.H1FlatWireRelay.IsConnectionEligible(this, endPoint, connectRequest, flatUpstream))
                {
                    var flatResult = await Network.H1FlatWireRelay.RunAsync(
                        this, endPoint, clientStream, connectRequest, isHttps, cancellationToken);
                    if (flatResult == Network.H1FlatLoopResult.Closed)
                        return;
                }

                allowMitmUnchangedRecycle = false;

                // Bounds the request line and header read together as one continuous window - not
                // Socket.ReceiveTimeout, which only bounds a single blocking Receive and does nothing for
                // the asynchronous reads actually issued here. A standalone registry (rather than
                // args.Deadlines) because no SessionEventArgs exists yet for a request line that never
                // arrives at all - the common, entirely expected "client closed its idle keep-alive
                // connection" case below, which must stay silent and args-free exactly as before.
                RequestStatusInfo requestLine;
                SessionEventArgs? args = null;
                var headersAlreadyRead = false;
                headerDeadlineRegistry.Reset();
                using (var headerDeadline = headerDeadlineRegistry.Start(cancellationToken,
                           ResolveClientHeaderTimeout(), ProxyTimeoutKind.ClientHeader))
                {
                    try
                    {
                        // read the request line (cancel returns a value; deadline timeout still throws)
                        clientStream.PrepareRequestCapture();
                        var requestLineRead =
                            await clientStream.ReadRequestLineWithResultAsync(headerDeadline.Token);
                        if (requestLineRead.Cancelled)
                        {
                            ThrowIfHeaderDeadlineTimedOut(headerDeadline);
                            return;
                        }

                        requestLine = requestLineRead.Status;
                        if (requestLine.IsEmpty()) return;

                        // Transparent reverse + no interception: try session-lite before SessionEventArgs
                        // (avoids building the full session graph for every new TLS-terminated connection).
                        // Never lite when the connection-level upstream is H2/H3 — ForwardH1TerminateLite
                        // always opens HTTP/1.1 TCP (H1→H3/H2 bridges were 100% err after session-lite).
                        var connectionUpstream = upstreamHttpProtocol ?? connectArgs?.UpstreamHttpProtocol;
                        var tryH1TerminateLite = connectRequest == null
                                                 && endPoint is TransparentBaseProxyEndPoint
                                                 {
                                                     ForwardHost.Length: > 0
                                                 }
                                                 && connectionUpstream is not UpstreamHttpProtocol.Http2
                                                 && connectionUpstream is not UpstreamHttpProtocol.Http3
                                                 && !NeedsHttpInterception(endPoint)
                                                 && !Enable100ContinueBehaviour
                                                 && !EnableWinAuth
                                                 && GetCustomUpStreamProxyFunc == null;

                        Request? preparedRequest = null;
                        // Skip lite prefetch when a fast-path session is recycled: lite would consume
                        // headers into preparedRequest, then the reusable branch discards them and
                        // re-parses — for POST that reads the body as headers (keep-alive hang).
                        if (tryH1TerminateLite && reusable == null)
                        {
                            if (liteRequest == null)
                                liteRequest = new Request();
                            else
                                liteRequest.ResetForKeepAlive();

                            preparedRequest = liteRequest;
                            preparedRequest.Method = requestLine.Method;
                            preparedRequest.RequestUriString8 = requestLine.RequestUri;
                            preparedRequest.HttpVersion = requestLine.Version;
                            if (isHttps)
                                preparedRequest.IsHttps = true;

                            clientStream.AttachHeaderCapture(preparedRequest);
                            if (!await HeaderParser.TryReadHeadersAsync(clientStream, preparedRequest.Headers,
                                    headerDeadline.Token, clientStream.HeaderBudget(isRequest: true)))
                            {
                                ThrowIfHeaderDeadlineTimedOut(headerDeadline);
                                return;
                            }

                            clientStream.EndHeaderCapture();
                            headersAlreadyRead = true;

                            if (CanUseH1TerminateLite(endPoint, preparedRequest, Enable100ContinueBehaviour,
                                    EnableWinAuth, hasCustomUpstreamProxyFunc: false, connectionUpstream))
                            {
                                try
                                {
                                    Http1FramingValidator.Validate(preparedRequest,
                                        FramingSource.Http1WireTransparent,
                                        PolicyModes.AllowAmbiguousFraming);
                                }
                                catch (Http1FramingException framingEx)
                                {
                                    ProxyMetrics.ParserError("framing");
                                    ProxyDiagnostics.ReportCaught(logger,
                                        "Request framing rejected; returning client error response", framingEx);
                                    var err = new GenericResponse(framingEx.StatusCode)
                                    {
                                        HttpVersion = preparedRequest.HttpVersion
                                    };
                                    err.Headers.AddHeader(KnownHeaders.Connection,
                                        KnownHeaders.ConnectionClose);
                                    await clientStream.WriteResponseAsync(err, cancellationToken);
                                    return;
                                }

                                preparedRequest.SetOriginalHeaders();
                                try
                                {
                                    var keepClient = await ForwardH1TerminateLiteAsync(
                                        (TransparentBaseProxyEndPoint)endPoint, clientStream, preparedRequest,
                                        cancellationToken);
                                    if (!keepClient)
                                    {
                                        await clientStream.ShutdownWriteAsync();
                                        return;
                                    }

                                    continue;
                                }
                                catch (H1TerminateLiteFallbackException)
                                {
                                    // 1xx (e.g. 103 Early Hints): fall through to the full session path.
                                }
                            }

                            // Gate failed after headers (e.g. body) — fall through with prepared request.
                        }

                        if (reusable != null)
                        {
                            args = reusable;
                            reusable = null;
                            args.ResetForKeepAlive(connectArgs,
                                upstreamHttpProtocol ?? connectArgs?.UpstreamHttpProtocol);
                            headersAlreadyRead = false;
                        }
                        else if (preparedRequest != null)
                        {
                            args = new SessionEventArgs(this, endPoint, clientStream, connectRequest,
                                cancellationTokenSource, preparedRequest)
                            {
                                UserData = connectArgs?.UserData,
                                UpstreamHttpProtocol = upstreamHttpProtocol ?? connectArgs?.UpstreamHttpProtocol
                            };
                            // Ownership transferred into session; do not ResetForKeepAlive this instance
                            // on the next lite attempt — allocate a fresh liteRequest.
                            liteRequest = null;
                        }
                        else
                        {
                            args = new SessionEventArgs(this, endPoint, clientStream, connectRequest,
                                cancellationTokenSource)
                            {
                                UserData = connectArgs?.UserData,
                                // Transparent BeforeSslAuthenticate / explicit CONNECT policy for H1→H3 etc.
                                UpstreamHttpProtocol = upstreamHttpProtocol ?? connectArgs?.UpstreamHttpProtocol
                            };
                        }

                        // Read the request headers in to unique and non-unique header collections
                        // (skipped when preparedRequest already filled them above).
                        if (!headersAlreadyRead)
                        {
                            clientStream.AttachHeaderCapture(args.HttpClient.Request);
                            var headersOk = await HeaderParser.TryReadHeadersAsync(clientStream, args.HttpClient.Request.Headers,
                                headerDeadline.Token, clientStream.HeaderBudget(isRequest: true));
                            clientStream.EndHeaderCapture();
                            if (!headersOk)
                            {
                                args.Dispose();
                                args = null;
                                ThrowIfHeaderDeadlineTimedOut(headerDeadline);
                                return;
                            }
                        }
                    }
                    catch (Exception ex) when (ex is HeaderLimitsExceededException
                        || (ex is ProxyHttpException &&
                            ex.Message.Contains("header/request line exceeded", StringComparison.Ordinal)))
                    {
                        // Single-line MaxHeaderLineBytes breaches throw ProxyHttpException from HttpStream;
                        // count/aggregate breaches throw HeaderLimitsExceededException. Both are 431.
                        var rejected = new GenericResponse(HttpStatusCode.RequestHeaderFieldsTooLarge)
                        {
                            HttpVersion = HttpHeader.Version11
                        };
                        rejected.Headers.AddHeader(KnownHeaders.Connection, KnownHeaders.ConnectionClose);
                        await clientStream.WriteResponseAsync(rejected, cancellationToken);
                        args?.Dispose();
                        return;
                    }
                    catch (OperationCanceledException ex)
                    {
                        // No response was ever attempted (there may be no request line at all yet, or no
                        // Host/Method to safely answer with) and no OnAfterResponse subscriber should see a
                        // session that never had a request - dispose directly rather than falling through
                        // to the try/finally below that pairs a real attempt with AfterResponse.
                        // Terminal Explicit/Transparent handlers already log session cancel at Debug.
                        args?.Dispose();
                        headerDeadline.ThrowIfTimedOut(ex);
                        throw; // unreachable: ThrowIfTimedOut always throws; satisfies definite-assignment analysis.
                    }
                }

                var request = args.HttpClient.Request;
                if (isHttps) request.IsHttps = true;

                try
                {
                    try
                    {
                        if (connectRequest != null)
                        {
                            request.IsHttps = connectRequest.IsHttps;
                            request.Authority = connectRequest.Authority;
                        }

                        request.RequestUriString8 = requestLine.RequestUri;

                        request.Method = requestLine.Method;
                        request.HttpVersion = requestLine.Version;

                        // Validate wire framing (Content-Length/Transfer-Encoding ambiguity) before
                        // anything - SetOriginalHeaders, BeforeRequest, body reads, forwarding - can
                        // observe pre-normalization values. A framing-ambiguous request can never be
                        // safely forwarded or its connection reused: the reader and the peer no longer
                        // agree where this message ends.
                        try
                        {
                            Http1FramingValidator.Validate(request, ResolveHttp1WireFramingSource(args),
                                args.Server.PolicyModes.AllowAmbiguousFraming);
                        }
                        catch (Http1FramingException framingEx)
                        {
                            ProxyMetrics.ParserError("framing");
                            ProxyDiagnostics.ReportCaught(logger,
                                "Request framing rejected; returning client error response", framingEx);
                            args.HttpClient.Response = new GenericResponse(framingEx.StatusCode)
                            {
                                HttpVersion = request.HttpVersion
                            };
                            args.HttpClient.Response.Headers.AddHeader(KnownHeaders.Connection,
                                KnownHeaders.ConnectionClose);
                            closeServerConnection = true;
                            await clientStream.WriteResponseAsync(args.HttpClient.Response, cancellationToken);
                            args.IsClientResponseCommitted = true;
                            return;
                        }

                        // we need this to syphon out data from connection if API user changes them.
                        request.SetOriginalHeaders();

                        // Fill in a default Host header BEFORE BeforeRequest fires so that handlers
                        // can read it and optionally override it.  The value is derived from the raw
                        // RequestUriString8 bytes (not from System.Uri, which may normalise the host)
                        // to stay consistent with the #931 raw-target-preservation fix.
                        if (!args.IsTransparent && !args.IsSocks && request.Host == null)
                        {
                            var rawAuthority = UriExtensions.GetRawAuthority(request.RequestUriString8)
                                               ?? (request.Authority.Length > 0
                                                   ? request.Authority.GetString()
                                                   : null);
                            if (rawAuthority != null)
                                request.Host = rawAuthority;
                        }

                        // Probe / no-handlers: NeedsHttpInterception is false — do not touch
                        // RequestUri (new Uri(Url) per get) or allocate PathAndQuery strings.
                        bool fastPath;
                        if (!NeedsHttpInterception(endPoint))
                        {
                            fastPath = true;
                        }
                        else
                        {
                            var interceptionCtx = new HttpInterceptionContext
                            {
                                Hostname = request.Host
                                           ?? UriExtensions.GetRawAuthority(request.RequestUriString8)
                                           ?? (request.Authority.Length > 0
                                               ? request.Authority.GetString()
                                               : string.Empty),
                                Port = connectRequest?.RequestUri?.Port ?? endPoint.Port,
                                IsHttps = isHttps || request.IsHttps,
                                Method = request.Method ?? string.Empty,
                                PathAndQuery = request.RequestUriString8.GetString(),
                                HttpVersion = request.HttpVersion,
                                ProxyEndPoint = endPoint,
                                ClientRemoteEndPoint = args.ClientRemoteEndPoint,
                                ClientProcessId = null
                            };
                            fastPath = !ShouldIntercept(interceptionCtx, endPoint);
                        }

                        args.IsFastPath = fastPath;

                        // Middleware / gRPC-JSON transcoder require BeforeRequest; never skip when configured.
                        if (fastPath &&
                            (ReverseProxy?.Middleware is { Count: > 0 } ||
                             ReverseProxy?.GrpcJsonTranscoder is not null))
                        {
                            fastPath = false;
                            args.IsFastPath = false;
                        }

                        request.Headers.ArmMitmRelayBaseline();
                        var capturedRequestMethod = request.Method;
                        var capturedRequestPath = request.RequestUriString8;
                        var capturedRequestAuthority = request.Authority;

                        // If user requested interception do it
                        try
                        {
                            if (!fastPath)
                                await OnBeforeRequest(args);
                        }
                        catch (BodySizeLimitExceededException bodyLimitEx)
                        {
                            // A request-body breach is caught here, before anything has been sent to
                            // the origin: nothing has committed the response yet, so unlike a response
                            // breach (which can only close the connection - see the catch-all further
                            // down and DowngradeChunkedFramingForHttp10OriginIfNeeded's caller) this one
                            // can still produce a normal 413 to the client.
                            ProxyLog.LimitExceeded(logger, LimitId.BufferedBody, PolicyMode.Enforce,
                                MaxBufferedBodyBytes, MaxBufferedBodyBytes, "413");
                            ProxyDiagnostics.ReportCaught(logger,
                                "Request body size limit exceeded in BeforeRequest; returning 413", bodyLimitEx);
                            args.HttpClient.Response = new GenericResponse(System.Net.HttpStatusCode.RequestEntityTooLarge)
                            {
                                HttpVersion = request.HttpVersion
                            };
                            args.HttpClient.Response.Headers.AddHeader(KnownHeaders.Connection,
                                KnownHeaders.ConnectionClose);
                            closeServerConnection = true;
                            await clientStream.WriteResponseAsync(args.HttpClient.Response, cancellationToken);
                            args.IsClientResponseCommitted = true;
                            return;
                        }

                        // Route transforms (RequestHeaderSet / PathPrefix / …) must run while the
                        // Mitm COW baseline is still armed so append-only sets stay on terminate-lite.
                        // Taking the baseline before TryApply made MutationCount diverge and forced
                        // the full, slower session path.
                        var routeDispatch = ReverseProxy is { HasAsyncPolicies: true }
                            ? await Routing.ReverseProxySessionDispatch.ApplyWithExtAuthAsync(this, args)
                            : Routing.ReverseProxySessionDispatch.Apply(this, args);
                        if (routeDispatch == Routing.ReverseProxySessionDispatch.RouteDispatchResult.NoDestination)
                        {
                            closeServerConnection = true;
                            await Routing.ReverseProxySessionDispatch.WriteNoDestinationAsync(args, clientStream, cancellationToken);
                            return;
                        }

                        if (routeDispatch == Routing.ReverseProxySessionDispatch.RouteDispatchResult.Handled)
                        {
                            await clientStream.WriteResponseAsync(args.HttpClient.Response, cancellationToken);
                            args.IsClientResponseCommitted = true;
                            // Local replies (login redirects, auth challenges, direct responses) are complete
                            // HTTP messages. Ending the client socket here without Connection: close lets an
                            // HTTP/1.1 client pool the connection and then take a reset on the next request.
                            if (!args.HttpClient.Response.KeepAlive)
                            {
                                closeServerConnection = true;
                                return;
                            }

                            continue;
                        }

                        var requestHeaderRelayBaseline = request.Headers.TakeMitmRelayBaseline();

                        // Total per-request deadline starts after BeforeRequest so session overrides apply.
                        using var requestDeadline = args.Deadlines.Start(cancellationToken,
                            ResolveRequestTimeout(args), ProxyTimeoutKind.Request);
                        var requestToken = requestDeadline.Token;
                        args.OperationCancellationToken = requestToken;

                        try
                        {
                            if (!args.IsTransparent && !args.IsSocks)
                            {
                                // proxy authorization check
                                if (connectRequest == null && !await CheckAuthorization(args))
                                {
                                    await OnBeforeResponse(args);

                                    // send the response
                                    await clientStream.WriteResponseAsync(args.HttpClient.Response, requestToken);
                                    args.IsClientResponseCommitted = true;
                                    return;
                                }

                                PrepareRequestHeaders(request.Headers);
                                // Do NOT overwrite Host here — any value set by the BeforeRequest handler
                                // must be preserved.  The default was already filled in above.
                            }

                            // Via loop detection and injection (RFC 9110 §7.6.3). Explicit and reverse.
                            if (!fastPath && !string.IsNullOrEmpty(ViaHeaderPseudonym))
                            {
                                if (HasLoopedVia(request.Headers, ViaHeaderPseudonym))
                                {
                                    args.HttpClient.Response = new Response
                                    {
                                        HttpVersion = request.HttpVersion,
                                        StatusCode = 508,
                                        StatusDescription = "Loop Detected"
                                    };
                                    // Drain any request body first so the client stream is clean.
                                    if (!(Enable100ContinueBehaviour && request.ExpectContinue))
                                        await args.SyphonOutBodyAsync(true, requestToken);
                                    await clientStream.WriteResponseAsync(args.HttpClient.Response, requestToken);
                                    args.IsClientResponseCommitted = true;
                                    return;
                                }

                                AddViaHeader(request.Headers, request.HttpVersion, ViaHeaderPseudonym);
                            }

                            // if win auth is enabled
                            // we need a cache of request body
                            // so that we can send it after authentication in WinAuthHandler.cs
                            if (args.EnableWinAuth && request.HasBody)
                                try
                                {
                                    await args.GetRequestBody(requestToken);
                                }
                                catch (BodySizeLimitExceededException bodyLimitEx)
                                {
                                    // Still request-side and still nothing sent to the origin yet, same
                                    // as the BeforeRequest breach above.
                                    ProxyLog.LimitExceeded(logger, LimitId.BufferedBody, PolicyMode.Enforce,
                                        MaxBufferedBodyBytes, MaxBufferedBodyBytes, "413");
                                    ProxyDiagnostics.ReportCaught(logger,
                                        "Request body size limit exceeded buffering for WinAuth; returning 413",
                                        bodyLimitEx);
                                    args.HttpClient.Response =
                                        new GenericResponse(System.Net.HttpStatusCode.RequestEntityTooLarge)
                                        {
                                            HttpVersion = request.HttpVersion
                                        };
                                    args.HttpClient.Response.Headers.AddHeader(KnownHeaders.Connection,
                                        KnownHeaders.ConnectionClose);
                                    closeServerConnection = true;
                                    await clientStream.WriteResponseAsync(args.HttpClient.Response, requestToken);
                                    args.IsClientResponseCommitted = true;
                                    return;
                                }

                            // Bounded request-body decompression (server.requestDecompression). Null when off.
                            // Same position as the WinAuth buffering above: before Locked, before the origin
                            // sees a byte, so a breach can still be answered with a normal 4xx.
                            if (RequestDecompressionPolicy is { } requestDecompressionPolicy && request.HasBody)
                            {
                                var decompression = await args.DecompressRequestBodyAsync(
                                    requestDecompressionPolicy, requestToken);
                                if (decompression is { } decompressionOutcome
                                    && decompressionOutcome != Compression.RequestDecompressionOutcome.Decompressed)
                                {
                                    await RejectRequestDecompressionAsync(args, decompressionOutcome, clientStream,
                                        requestToken);
                                    closeServerConnection = true;
                                    return;
                                }
                            }

                            // Must run before Request.Locked is set (a few lines below, inside the
                            // Locked = true overload) - GetRequestBody() throws once Locked, exactly like
                            // the WinAuth buffering immediately above it.
                            await DowngradeChunkedFramingForHttp10OriginIfNeeded(args, requestToken);

                            var response = args.HttpClient.Response;

                            if (request.CancelRequest)
                            {
                                if (!(Enable100ContinueBehaviour && request.ExpectContinue))
                                    // syphon out the request body from client before setting the new body
                                    await args.SyphonOutBodyAsync(true, requestToken);

                                await HandleHttpSessionResponse(args);

                                if (!response.KeepAlive) return;

                                continue;
                            }

                            // True MITM noop-safe H1 terminate: after handlers left the request unchanged,
                            // reuse terminate-lite origin exchange + enable KA session recycle.
                            var sessionUpstream = args.UpstreamHttpProtocol
                                                  ?? upstreamHttpProtocol
                                                  ?? connectArgs?.UpstreamHttpProtocol;
                            if (!fastPath
                                && connectRequest == null
                                && sessionUpstream is not UpstreamHttpProtocol.Http2
                                && sessionUpstream is not UpstreamHttpProtocol.Http3
                                && endPoint is TransparentBaseProxyEndPoint mitmTerminateEp
                                && CanUseH1TerminateLite(endPoint, request, Enable100ContinueBehaviour,
                                    EnableWinAuth, GetCustomUpStreamProxyFunc != null, sessionUpstream)
                                && !request.IsBodyRead
                                && !request.BodyAvailable
                                && MitmCompressedRelayHelper.AllowsCompressedRelay(
                                    requestHeaderRelayBaseline, request.Headers,
                                    MitmCompressedRelayHelper.DefaultMaxAppendHeaders, out _)
                                && string.Equals(request.Method, capturedRequestMethod, StringComparison.Ordinal)
                                && request.RequestUriString8.Equals(capturedRequestPath)
                                && request.Authority.Equals(capturedRequestAuthority)
                                && !args.HttpClient.Response.Locked)
                            {
                                try
                                {
                                    var keepClient = await ForwardH1TerminateSessionLiteAsync(
                                        mitmTerminateEp, clientStream, args, requestToken);
                                    args.IsClientResponseCommitted = true;
                                    if (!keepClient)
                                    {
                                        await clientStream.ShutdownWriteAsync();
                                        return;
                                    }

                                    allowMitmUnchangedRecycle = true;
                                    continue;
                                }
                                catch (H1TerminateLiteFallbackException)
                                {
                                    // 1xx: fall through to the full session response path below.
                                }
                            }

                            // A speculative TCP prefetch (HTTP/2 probe or CONNECT-time connection) must not fail or
                            // delay a request routed over HTTP/3. Give it up now: Release observes a failure and
                            // pools a usable connection, and a later TCP request never sees this old outcome.
                            if (connection == null && prefetchTask != null
                                && ResolveRequestHttp3Route(args, allowDnsProbe: false).UseH3)
                            {
                                _ = TcpConnectionFactory.Release(prefetchTask, false);
                                prefetchTask = null;
                            }

                            // If prefetch task is available
                            if (connection == null && prefetchTask != null)
                            {
                                try
                                {
                                    connection = await prefetchTask;
                                }
                                catch (ProxyTimeoutException timeoutEx) when (
                                    ConnectHandshakeBudget.ShouldRetryConnectWithRequestLimit(this, args,
                                        timeoutEx))
                                {
                                    ProxyDiagnostics.ReportCaught(logger,
                                        "RequestHandler prefetch connect timed out under a shorter limit; " +
                                        "retrying with the request connect limit", timeoutEx);
                                }
                                catch (SocketException e)
                                {
                                    if (e.SocketErrorCode != SocketError.HostNotFound)
                                    {
                                        ProxyDiagnostics.ReportCaught(logger,
                                            "RequestHandler prefetch connection failed; rethrowing", e);
                                        throw;
                                    }

                                    ProxyDiagnostics.ReportCaught(logger,
                                        "RequestHandler prefetch HostNotFound; continuing without prefetch", e);
                                }

                                prefetchTask = null;
                            }

                            // Transparent reverse with a fixed ForwardHost keeps the origin socket sticky
                            // (see release path below). Multi-destination route tables must not pin.
                            var stickyForwardUpstream =
                                Routing.ReverseProxySessionDispatch.AllowsStickyForwardUpstream(this, args.ProxyEndPoint);

                            // A socket pinned to another client session's NTLM/Negotiate handshake must never
                            // be used here; that can only happen if a pin outlived its session, and reusing it
                            // would send this client's request inside someone else's authenticated context.
                            if (connection != null && connection.IsAuthenticationPinned
                                && !ReferenceEquals(connection.PinnedClientConnection, args.ClientStream.Connection))
                            {
                                await TcpConnectionFactory.Release(connection, true);
                                connection = null;
                            }

                            if (connection != null)
                            {
                                // Poll(0): non-blocking half-close check. Poll(1000) waited up to 1ms
                                // whenever the origin socket was idle — catastrophic for sticky reverse
                                // keep-alive (every GET paid that delay; Linux H1 plain dropped ~20%).
                                // Skip on a hot sticky socket: LastAccess is updated on SetConnection
                                // each GET, so under load this avoids a kernel poll per request.
                                // Idle (>1s) still polls; write-fail retries handle a rare stale miss.
                                var idleMs = (DateTime.UtcNow - connection.LastAccess).TotalMilliseconds;
                                if (idleMs >= 1000)
                                {
                                    var socket = connection.TcpSocket;
                                    if (socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0)
                                    {
                                        await TcpConnectionFactory.Release(connection, true);
                                        connection = null;
                                    }
                                }
                            }

                            // create a new connection if cache key changes.
                            // only gets hit when connection pool is disabled.
                            // or when prefetch task has a unexpectedly different connection.
                            if (connection != null
                                && !stickyForwardUpstream
                                && await Network.Tcp.TcpConnectionFactory.GetConnectionCacheKey(this, args,
                                    clientStream.Connection.NegotiatedApplicationProtocol)
                                != connection.CacheKey)
                            {
                                await TcpConnectionFactory.Release(connection);
                                connection = null;
                            }

                            var result = await HandleHttpSessionRequest(args, connection,
                                clientStream.Connection.NegotiatedApplicationProtocol,
                                requestToken, cancellationTokenSource);

                            var newConnection = result.LatestConnection;

                            // A status retry swapped the origin socket inside the request. Track the new one.
                            if (args.Extras is { StatusRetries: > 0 } && args.HttpClient.HasConnection)
                                newConnection = args.HttpClient.Connection;

                            if (connection != newConnection && connection != null)
                                await TcpConnectionFactory.Release(connection);

                            // update connection to latest used
                            connection = newConnection;

                            closeServerConnection = !result.Continue;

                            // throw if exception happened
                            if (result.Exception != null) throw result.Exception;

                            if (!result.Continue) return;

                            // A synthetic answer (cached stale-if-error, 304 merge) drops an unread origin
                            // socket. That socket cannot be pooled, but the client response is complete,
                            // so keep-alive on the client must continue. A non-synthetic close still ends
                            // the client connection (short read / ambiguous framing).
                            if (args.HttpClient.CloseServerConnection)
                            {
                                var served = args.HttpClient.Response;
                                if (served.IsSynthetic && served.KeepAlive)
                                {
                                    args.HttpClient.CloseServerConnection = false;
                                    if (connection != null)
                                    {
                                        await TcpConnectionFactory.Release(connection, true);
                                        connection = null;
                                    }

                                    // Same cancel check as the normal keep-alive fall-through: a cancelled
                                    // session must not start another request on this client socket.
                                    if (cancellationTokenSource.IsCancellationRequested)
                                    {
                                        closeServerConnection = true;
                                        return;
                                    }

                                    continue;
                                }

                                closeServerConnection = true;
                                return;
                            }

                            // if connection is closing exit
                            if (!response.KeepAlive)
                            {
                                closeServerConnection = true;
                                return;
                            }

                            if (cancellationTokenSource.IsCancellationRequested)
                            {
                                closeServerConnection = true;
                                return;
                            }

                            // Release the server connection back to the shared pool after each HTTP session
                            // (rather than holding it for the whole client connection). This is more efficient
                            // when a client idly holds a server connection between sessions without using it.
                            // We only get here when the response was persistent (response.KeepAlive above) and its
                            // body was fully received, so the connection is at a clean message boundary and safe to reuse.
                            // WinAuth (NTLM/Negotiate) connections are deliberately NOT returned to the shared pool:
                            // they are authenticated to a specific identity and are connection-oriented, so they stay
                            // bound to this client session (reused for its subsequent requests) and are closed when
                            // the client connection ends, never shared with another client.
                            //
                            // Sticky ForwardHost (computed above): keep the upstream socket pinned for
                            // this reverse listener — avoid pool Get/Release + IsGoodConnection on every
                            // tiny keep-alive GET.
                            if (EnableConnectionPool && connection != null
                                                     && !connection.IsWinAuthenticated
                                                     && !stickyForwardUpstream)
                            {
                                await TcpConnectionFactory.Release(connection);
                                connection = null;
                            }
                        }
                        catch (HeaderLimitsExceededException)
                        {
                            closeServerConnection = true;
                            if (!args.IsClientResponseCommitted && !args.HttpClient.Response.Locked)
                            {
                                args.GenericResponse("Bad Gateway", HttpStatusCode.BadGateway,
                                    closeServerConnection: true);
                                await args.ClientStream.WriteResponseAsync(args.HttpClient.Response, cancellationToken);
                                args.IsClientResponseCommitted = true;
                            }

                            return;
                        }
                        catch (ProxyTimeoutException timeoutEx)
                        {
                            await HandleProxyTimeoutAsync(args, timeoutEx, cancellationToken);
                            closeServerConnection = true;
                            return;
                        }
                        catch (FormatException headerEx) when (!args.IsClientResponseCommitted
                                                               && !args.HttpClient.Response.Locked
                                                               && !cancellationTokenSource.IsCancellationRequested)
                        {
                            // A truncated origin header block (no colon, then FIN) is a failed response,
                            // not a line the client should wait on. Answer 502 before the socket is torn down.
                            closeServerConnection = true;
                            await TryWriteOriginFailureResponseAsync(args, headerEx, cancellationToken);
                            throw;
                        }
                        catch (Exception originEx) when (ShouldAnswerOriginFailure(args, originEx,
                                                             cancellationTokenSource))
                        {
                            // Origin unreachable / dropped before any response byte reached the client:
                            // answer 502/504 instead of silently closing the tunnel (browsers surface a silent
                            // close as ERR_EMPTY_RESPONSE / ERR_CONNECTION_CLOSED, indistinguishable from a
                            // proxy crash). The exception still propagates so ExceptionFunc / diagnostics are
                            // unchanged; exception-only path, zero cost on successful sessions.
                            closeServerConnection = true;
                            await TryWriteOriginFailureResponseAsync(args, originEx, cancellationToken);
                            throw;
                        }
                        catch (Exception ex) when (ex is OperationCanceledException ||
                                                    requestDeadline.TryGetTimeoutException(ex, out _))
                        {
                            if (requestDeadline.TryGetTimeoutException(ex, out var timeoutEx))
                            {
                                await HandleProxyTimeoutAsync(args, timeoutEx!, cancellationToken);
                                closeServerConnection = true;
                                return;
                            }

                            throw;
                        }
                    }
                    // Do not wrap cancellation or retryable connection failures: they are expected
                    // control-flow outcomes (or already typed) and wrapping them as ProxyHttpException
                    // only adds allocations and can elevate severity in diagnostics.
                    catch (Exception e) when (!(e is ProxyHttpException)
                                              && !(e is ProxyTimeoutException)
                                              && !(e is OperationCanceledException)
                                              && !(e is RetryableServerConnectionException)
                                              && !(e is UpstreamCapacityException))
                    {
                        ProxyDiagnostics.ReportCaught(logger,
                            $"RequestHandler wrapping unexpected failure as ProxyHttpException " +
                            $"({args.HttpClient.Request.Method} {args.HttpClient.Request.Host})", e);
                        throw new ProxyHttpException("Error occured whilst handling session request", e, args);
                    }
                }
                catch (Exception e)
                {
                    ProxyDiagnostics.ReportCaught(logger,
                        "RequestHandler session failed; rethrowing", e);
                    args.Exception = e;
                    closeServerConnection = true;
                    throw;
                }
                finally
                {
                    await OnAfterResponse(args);
                    // Fast-path keep-alive: reuse the session shell + request HeaderCollection.
                    // Always replace Response (StreamBodyWriter leftover hung a prior recycle).
                    if (args.Exception == null && !closeServerConnection
                                               && (args.IsFastPath || allowMitmUnchangedRecycle))
                        reusable = args;
                    else
                        args.Dispose();
                }
            }
        }
        finally
        {
            reusable?.Dispose();
            if (connection != null) await TcpConnectionFactory.Release(connection, closeServerConnection);

            await TcpConnectionFactory.Release(prefetchTask, closeServerConnection);
        }
    }

    private async Task<RetryResult> HandleHttpSessionRequest(SessionEventArgs args, // NOSONAR S3776, CA1068 -- Protocol flow and established token position are retained.
        TcpServerConnection? serverConnection, SslApplicationProtocol sslApplicationProtocol,
        CancellationToken cancellationToken, CancellationTokenSource cancellationTokenSource)
    {
        // do not cache server connections for WebSockets
        var noCache = args.HttpClient.Request.UpgradeToWebSocket;

        if (noCache) serverConnection = null;

        // H1.1 client → H3 origin bridge: resolve route from cache, warming SVCB in the background.
        // Body must be buffered before Locked=true — GetRequestBody throws once the request is locked.
        // Skip when HTTP/3 is off so plain H1 reverse does not pay ResolveHttp3Origin every GET.
        if (EnableHttp3 && !args.HttpClient.Request.UpgradeToWebSocket)
        {
            var h3Route = ResolveRequestHttp3Route(args, allowDnsProbe: true);

            if (h3Route.UseH3)
            {
                // A known length is copied onto the HTTP/3 request stream, so the HTTP/1.1 socket
                // stops at the next request line without holding the body. GET and HEAD have no body.
                // Chunked and unknown lengths are still buffered so the framing is consumed exactly.
                Func<Http3QuicStream, CancellationToken, Task>? copyBody = null;
                var h3Request = args.HttpClient.Request;
                if (h3Request.HasBody && !h3Request.IsBodyRead
                    && h3Request.Method is not "GET" and not "HEAD"
                    && h3Request.ContentLength > 0 && !h3Request.IsChunked)
                {
                    var length = h3Request.ContentLength;
                    var client = args.ClientStream;
                    copyBody = async (origin, token) =>
                    {
                        await Http3.Http3RequestBodyForwarder.CopyContentLengthAsync(client, length, origin, token);
                        h3Request.IsBodyRead = true;
                        h3Request.IsBodyReceived = true;
                    };
                }
                else if (h3Request.HasBody && !h3Request.IsBodyRead)
                {
                    await args.GetRequestBody(cancellationToken);
                }

                args.HttpClient.Request.Locked = true;

                await Http3.Http3OriginBridge.ForwardAsync(args, this, h3Route, logger, cancellationToken,
                    onInterimResponse: async (interim, ct) =>
                    {
                        interim.HttpVersion = args.HttpClient.Request.HttpVersion;
                        await args.ClientStream.WriteResponseAsync(interim, ct);
                    },
                    copyRequestBody: copyBody);

                // Http3OriginBridge only fetches/buffers the origin response into args.HttpClient.Response -
                // unlike the TCP path below, it never touches args.ClientStream. Mirror the H2->H3 bridge's
                // response commit (Http2ToHttp3BridgeHandler.RunHttp2ToHttp3BridgeRoundTripAsync) but write
                // H1.1 wire bytes instead of synthetic H2 frames; without this the client never receives the
                // response and hangs waiting for bytes that were already consumed from the origin.
                var h3Response = args.HttpClient.Response;

                // Http3OriginBridge builds the response with HttpVersion 3.0 (the origin's protocol) - fine
                // for the H2->H3 bridge, which never writes a textual status line, but the client here is
                // HTTP/1.1 and WriteResponseAsync writes response.HttpVersion verbatim into the status line
                // ("HTTP/3.0 200 ..."), which curl and other strict HTTP/1.1 clients don't recognize. Mirror
                // Http2OriginConnection's H1.1-bridge convention (always the client-facing wire version, not
                // the origin's) so the status line matches the actual protocol on this leg.
                // Keep the origin leg observable before it is overwritten: 3.0 for QUIC, or whatever a
                // TCP fallback recorded / parsed. A fallback that already recorded its leg (HTTP/2) wins.
                if (!args.HttpClient.HasRecordedOriginHttpVersion)
                    args.HttpClient.RecordOriginHttpVersion(h3Response.HttpVersion);
                h3Response.HttpVersion = args.HttpClient.Request.HttpVersion;

                // This response was decoded from real HTTP/3 frames (Http3OriginBridge), never from
                // HttpStream-read bytes, so it is explicitly out of scope for the HTTP/1 wire validator -
                // see Http1FramingValidator's remarks. The call is still made (as a documented no-op) so
                // this remains one of the five insertion points the isolation test suite enumerates.
                Http1FramingValidator.Validate(h3Response, FramingSource.SynthesizedFromH3);
                h3Response.SetOriginalHeaders();

                if (!h3Response.Locked && !args.IsFastPath) await OnBeforeResponse(args);

                h3Response = args.HttpClient.Response;
                var h3ClientStream = args.ClientStream;

                if (h3Response.Locked)
                {
                    // user set a custom response by ignoring the original response from the origin.
                    await h3ClientStream.WriteResponseAsync(h3Response, cancellationToken);
                    args.IsClientResponseCommitted = true;

                    if (h3Response.StreamBodyWriter != null && !h3Response.IsBodySent)
                    {
                        var bodyWriter = new BodyStreamWriter(h3ClientStream, h3Response.IsChunked);
                        await h3Response.StreamBodyWriter(bodyWriter, cancellationToken);
                        await bodyWriter.CompleteAsync(
                            h3Response.HasTrailingHeaders ? h3Response.TrailingHeaders : null, cancellationToken);
                        h3Response.IsBodySent = true;
                    }
                }
                else
                {
                    if (!args.IsTransparent && !args.IsSocks)
                    {
                        h3Response.Headers.FixProxyHeaders();
                        if (!args.IsFastPath && !string.IsNullOrEmpty(ViaHeaderPseudonym))
                            AddViaHeader(h3Response.Headers, h3Response.HttpVersion, ViaHeaderPseudonym);
                    }
                    else
                    {
                        h3Response.Headers.NormalizeMessageFraming();
                    }

                    // HTTP/1.0 clients do not support chunked transfer encoding (RFC 7230 §4.1 / RFC 1945).
                    if (args.HttpClient.Request.HttpVersion == HttpHeader.Version10 && h3Response.IsChunked)
                    {
                        await args.GetResponseBody(cancellationToken);
                        h3Response.ContentLength = h3Response.Body.Length;
                    }

                    h3Response.Locked = true;

                    // IsFastPath + already-buffered fixed body: coalesce without CompressBody.
                    if (args.IsFastPath
                        && h3Response.IsBodyRead
                        && h3Response.BodyAvailable
                        && !h3Response.IsChunked
                        && !h3Response.HasTrailingHeaders
                        && h3Response.StreamBodyWriter == null)
                    {
                        var wire = h3Response.Body;
                        h3Response.ClearBodyReference();
                        await h3ClientStream.WriteResponseWithWireBodyAsync(h3Response, wire, cancellationToken);
                        args.IsClientResponseCommitted = true;
                        h3Response.IsBodyReceived = true;
                    }
                    else
                    {
                        await h3ClientStream.WriteResponseAsync(h3Response, cancellationToken);
                        args.IsClientResponseCommitted = true;

                        if (h3Response.StreamBodyWriter != null && !h3Response.IsBodySent)
                        {
                            var bodyWriter = new BodyStreamWriter(h3ClientStream, h3Response.IsChunked);
                            await h3Response.StreamBodyWriter(bodyWriter, cancellationToken);
                            await bodyWriter.CompleteAsync(
                                h3Response.HasTrailingHeaders ? h3Response.TrailingHeaders : null, cancellationToken);
                            h3Response.IsBodySent = true;
                        }

                        h3Response.IsBodyReceived = true;
                    }
                }

                return new RetryResult(null, null, h3Response.KeepAlive);
            }
        }

        args.HttpClient.Request.Locked = true;

        // True once an origin connection for this request has already failed before any response
        // byte. From then on the next connection must be dialed, not rented: sockets idle-closed by
        // the origin are not detected by the pool (the liveness poll only proves the local side is
        // writable), and a burst leaves several of them queued, so a second rent fails the same way.
        var replayAttempt = false;

        // Sticky keep-alive (already leased) or reverse fast-path tiny GET: skip RetryPolicy +
        // two closures per request. New-connection TLS terminate hits the null-serverConnection
        // branch every time — Schannel is the dominant cost; do not wrap it in ExecuteAsync.
        if (!args.HttpClient.Request.UpgradeToWebSocket
            && (serverConnection != null
                || (args.IsFastPath
                    && !args.HttpClient.Request.HasBody
                    && !Enable100ContinueBehaviour
                    && !args.EnableWinAuth)))
        {
            TcpServerConnection? connection = serverConnection;
            // Sticky keep-alive already served a request on this socket — do not remap mid-response
            // IO into a retry (that would replay a consumed body). Just-rented (including skip-poll
            // pool hits) may be dead; first-IO IOException/SocketException falls through to RetryPolicy.
            var justRented = serverConnection == null;
            try
            {
                connection ??= await TcpConnectionFactory.GetServerConnection(this, args, false,
                    sslApplicationProtocol, noCache, cancellationToken);
                args.HttpClient.SetConnection(connection);
                if (args.Timing != null)
                    args.Timing.MarkConnectionReady(connection.Id, !connection.ClaimFirstUse());

                await HandleHttpSessionRequest(args);
                return new RetryResult(connection, null, true);
            }
            catch (RetryableServerConnectionException)
            {
                if (connection != null)
                    await TcpConnectionFactory.Release(connection, true);
                serverConnection = null;
                replayAttempt = true;
            }
            catch (IOException) when (justRented)
            {
                if (connection != null)
                    await TcpConnectionFactory.Release(connection, true);
                serverConnection = null;
                replayAttempt = true;
            }
            catch (SocketException) when (justRented)
            {
                if (connection != null)
                    await TcpConnectionFactory.Release(connection, true);
                serverConnection = null;
                replayAttempt = true;
            }
        }

        // RetryPolicy calls the generator for the first attempt (no connection yet: pooling applies as
        // normal, this is the hot path for every intercepted new-connection request) and again to replace
        // a failed connection. Only the replacement, or a replay after the fast-path block above failed,
        // skips the pool.
        var generator = () =>
        {
            var skipPool = noCache || replayAttempt;
            replayAttempt = true;
            return TcpConnectionFactory.GetServerConnection(this,
                args,
                false,
                sslApplicationProtocol,
                skipPool,
                cancellationToken);
        };

        // Retry with new connection if the initial stream.WriteAsync call to server fails.
        // i.e if request line and headers failed to get send.
        // Do not retry after reading data from client stream,
        // because subsequent try will not have data to read from client
        // and will hang at clientStream.ReadAsync call.
        // So, throw RetryableServerConnectionException only when we are sure we can retry safely.
        return await RetryPolicy<RetryableServerConnectionException>(args).ExecuteAsync(async connection =>
        {
            // set the connection and send request headers
            args.HttpClient.SetConnection(connection);

            if (args.Timing != null)
                args.Timing.MarkConnectionReady(connection.Id, !connection.ClaimFirstUse());

            if (args.HttpClient.Request.UpgradeToWebSocket)
            {
                // connectRequest can be null for SOCKS connection
                if (args.HttpClient.ConnectRequest != null)
                    args.HttpClient.ConnectRequest.TunnelType = TunnelType.Websocket;

                // if upgrading to websocket then relay the request without reading the contents
                await HandleWebSocketUpgrade(args, args.ClientStream, connection, cancellationTokenSource,
                    cancellationToken);
                return false;
            }

            // construct the web request that we are going to issue on behalf of the client.
            await HandleHttpSessionRequest(args);
            return true;
        }, generator, serverConnection);
    }

    /// <summary>
    ///     Replays the request onto the destination <see cref="Routing.ReverseProxySessionDispatch.TryStageGatewayRetry" />
    ///     already staged, and keeps going while the answer is retryable and attempts remain. Call only after
    ///     a retry was staged. Returns false when the last try ran out of time and the 504 has been written.
    /// </summary>
    private async Task<bool> ReplayStagedGatewayRetriesAsync(SessionEventArgs args, CancellationToken cancellationToken)
    {
        ProxyTimeoutException? timeout;
        bool staged;
        do
        {
            try
            {
                await ReplayGatewayStatusAsync(args, cancellationToken).ConfigureAwait(false);
                timeout = null;
            }
            catch (ProxyTimeoutException ex)
            {
                timeout = ex;
            }
            finally
            {
                Routing.ReverseProxySessionDispatch.EndGatewayRetry(args);
            }

            staged = timeout is null
                ? Routing.ReverseProxySessionDispatch.TryStageGatewayRetry(this, args)
                : timeout.Kind == ProxyTimeoutKind.ResponseHeader
                  && Routing.ReverseProxySessionDispatch.TryStageGatewayRetry(this, args, 504, timedOut: true);
        }
        while (staged);

        if (timeout is null)
        {
            return true;
        }

        await HandleProxyTimeoutAsync(args, timeout, cancellationToken);
        return false;
    }

    private async Task ReplayGatewayStatusAsync(SessionEventArgs args, CancellationToken cancellationToken)
    {
        // The first origin answered with an unread body, so that socket is finished. Close it now. The
        // replacement is returned through HttpClient and released by the session loop like any other.
        if (args.HttpClient.HasConnection)
        {
            await TcpConnectionFactory.Release(args.HttpClient.Connection, true);
        }

        // Backoff runs after the old socket is gone, so a waiting retry does not hold pool capacity.
        await Routing.ReverseProxySessionDispatch.WaitBeforeRetryAsync(this, args, cancellationToken)
            .ConfigureAwait(false);

        var connection = await TcpConnectionFactory.GetServerConnection(
            this, args, false, SslApplicationProtocol.Http11, true, cancellationToken);
        args.HttpClient.SetConnection(connection);
        // ReceiveResponse no-ops when a status is already set, so the failed attempt must be discarded
        // or the replay would return the first 502/503/504.
        args.HttpClient.Response = new Response();
        try
        {
            await args.HttpClient.SendRequest(
                false, args.IsTransparent, args.OriginHttpVersionPolicy ?? OriginHttpVersionPolicy, cancellationToken);
            if (ResponseHeaderTimeoutSeconds > 0 || args.ResponseHeaderTimeout.HasValue)
            {
                await ReceiveOriginResponseWithTimeout(args, cancellationToken);
            }
            else
            {
                await args.HttpClient.ReceiveResponse(cancellationToken);
            }
        }
        catch
        {
            await TcpConnectionFactory.Release(connection, true);
            throw;
        }
    }

    private Http3.Http3OriginRoute ResolveRequestHttp3Route(SessionEventArgs args, bool allowDnsProbe)
    {
        if (!EnableHttp3 || args.HttpClient.Request.UpgradeToWebSocket)
            return Http3.Http3OriginRoute.None;

        string reqHost;
        int reqPort;
        if (args.ProxyEndPoint is TransparentBaseProxyEndPoint
            {
                ForwardHost: { Length: > 0 } forwardHost,
                ForwardPort: { } forwardPort
            })
        {
            reqHost = forwardHost;
            reqPort = forwardPort;
        }
        else
        {
            (reqHost, reqPort) = args.HttpClient.Request.GetOriginHostPort(443);
        }

        return ResolveHttp3Origin(reqHost, reqPort, args.UpstreamHttpProtocol, allowDnsProbe);
    }

    private async Task HandleHttpSessionRequest(SessionEventArgs args) // NOSONAR S3776 -- This protocol/state-machine path shares mutable parsing or transport state; splitting it further would create disproportionate regression risk.
    {
        var cancellationToken = args.CancellationToken;
        var request = args.HttpClient.Request;
        request.ApplyTransparentForwardCleartextHost(args.ProxyEndPoint);

        // Transparent reverse tiny GET: send + receive + write without WinAuth / 1xx loop /
        // SetOriginalHeaders / BeforeResponse. Probe and no-interception servers hit this.
        // An upstream hop that can challenge us (407) must not take this path: the relay below would
        // hand the hop's own challenge to the client instead of authenticating to it.
        if (args.IsFastPath
            && !request.HasBody
            && !Enable100ContinueBehaviour
            && !args.EnableWinAuth
            && !UpstreamProxyAuthenticationConfigured)
        {
            await args.HttpClient.SendRequest(false, args.IsTransparent,
                args.OriginHttpVersionPolicy ?? OriginHttpVersionPolicy, cancellationToken);
            args.Timing?.MarkRequestSent();

            // Pass-through NTLM/Negotiate/Kerberos (client supplied Authorization token) is
            // connection-oriented even with EnableWinAuth off: pin the socket before the exchange so
            // it is never pooled between legs.
            PinOriginConnectionForPassThroughAuth(args, null);

            // The fast path used to skip the response-header deadline entirely, so a stalled origin hung
            // the client forever even with ResponseHeaderTimeoutSeconds set. Only pay for the deadline when
            // one is configured (server-wide or per-session) so the default RPS path is unchanged.
            ProxyTimeoutException? firstTimeout = null;
            if (ResponseHeaderTimeoutSeconds > 0 || args.ResponseHeaderTimeout.HasValue)
            {
                try
                {
                    await ReceiveOriginResponseWithTimeout(args, cancellationToken);
                }
                catch (ProxyTimeoutException ex)
                {
                    firstTimeout = ex;
                }
            }
            else
            {
                await args.HttpClient.ReceiveResponse(cancellationToken);
            }

            // Async only after a retry is staged, so an unset policy does not allocate a state machine.
            var stagedRetry = firstTimeout is null
                ? args.Extras is not null && Routing.ReverseProxySessionDispatch.TryStageGatewayRetry(this, args)
                : firstTimeout.Kind == ProxyTimeoutKind.ResponseHeader
                  && Routing.ReverseProxySessionDispatch.TryStageGatewayRetry(this, args, 504, timedOut: true);
            if (stagedRetry)
            {
                if (!await ReplayStagedGatewayRetriesAsync(args, cancellationToken).ConfigureAwait(false))
                {
                    return;
                }
            }
            else if (firstTimeout is not null)
            {
                await HandleProxyTimeoutAsync(args, firstTimeout, cancellationToken);
                return;
            }

            var fastResponse = args.HttpClient.Response;
            if (fastResponse.StatusCode is >= 100 and <= 199)
            {
                await HandleHttpSessionResponse(args);
                return;
            }

            try
            {
                Http1FramingValidator.Validate(fastResponse, ResolveHttp1WireFramingSource(args),
                    args.Server.PolicyModes.AllowAmbiguousFraming);
            }
            catch (Http1FramingException framingEx)
            {
                ProxyMetrics.ParserError("framing");
                args.Exception = framingEx;
                ProxyDiagnostics.ReportBenign(logger, "Origin response has ambiguous HTTP/1 framing", framingEx);
                args.GenericResponse($"Bad Gateway. {framingEx.Message}", HttpStatusCode.BadGateway,
                    closeServerConnection: true);
                await args.ClientStream.WriteResponseAsync(args.HttpClient.Response, cancellationToken);
                args.IsClientResponseCommitted = true;
                return;
            }

            MaybeInjectClientAltSvc(args);
            fastResponse.Locked = true;
            if (!args.IsTransparent && !args.IsSocks)
                fastResponse.Headers.FixProxyHeaders();
            // Transparent/SOCKS: FramingValidator already ran wire rules (CL/TE). Skip
            // NormalizeMessageFraming — it only repeats those checks and can allocate on TE.

            if (request.HttpVersion == HttpHeader.Version10 && fastResponse.IsChunked)
            {
                await args.GetResponseBody(cancellationToken);
                fastResponse.ContentLength = fastResponse.Body.Length;
            }

            // Known-CL bodies up to one large-copy grain: coalesce headers+body without assigning Body.
            // Skip when the body is already buffered (e.g. HTTP/1.0 chunked reframe above) —
            // another ReadAsync would pull the next keep-alive response off the pooled socket.
            const int coalesceBodyLimit = 64 * 1024;
            if (!fastResponse.IsBodyRead
                && fastResponse.HasBody
                && !fastResponse.IsChunked
                && !fastResponse.HasTrailingHeaders
                && fastResponse.ContentLength is > 0 and <= coalesceBodyLimit)
            {
                var serverStream = args.HttpClient.Connection.Stream;
                var length = (int)fastResponse.ContentLength;
                var (coalescedBody, pooled, poolKind) = RentH1CoalesceBodyBuffer(length);
                try
                {
                    using var idleDeadline = args.Deadlines.Start(cancellationToken,
                        ResolveIdleReadTimeout(args), ProxyTimeoutKind.IdleRead);
                    try
                    {
                        var read = 0;
                        while (read < length)
                        {
                            var n = await serverStream.ReadAsync(coalescedBody.AsMemory(read, length - read),
                                idleDeadline.Token);
                            if (n == 0)
                                break;
                            read += n;
                        }

                        // Short CL read, or extra bytes after a known-CL body: framing is ambiguous, so do not
                        // return this socket to the pool. Keep the declared Content-Length (never present a
                        // truncated body as complete). CloseServerConnection ends the client connection after
                        // this exchange, so a short read is observed as a premature end.
                        if (read != length || serverStream.DataAvailable)
                        {
                            args.HttpClient.CloseServerConnection = true;
                        }

                        await args.ClientStream.WriteResponseWithWireBodyAsync(fastResponse,
                            coalescedBody.AsMemory(0, read), cancellationToken);
                        args.IsClientResponseCommitted = true;
                        return;
                    }
                    catch (OperationCanceledException ex)
                    {
                        idleDeadline.ThrowIfTimedOut(ex);
                    }
                }
                catch (ProxyTimeoutException ex)
                {
                    await HandleProxyTimeoutAsync(args, ex, cancellationToken);
                    return;
                }
                finally
                {
                    ReturnH1CoalesceBodyBuffer(pooled, poolKind);
                }
            }

            await args.ClientStream.WriteResponseAsync(fastResponse,
                deferHeadersForBody: fastResponse.HasBody
                                     && CanDeferResponseHeadersForBodyCopy(args.HttpClient.Connection.Stream, isFastPath: true),
                cancellationToken);
            args.IsClientResponseCommitted = true;

            if (fastResponse.HasBody)
            {
                var serverStream = args.HttpClient.Connection.Stream;
                try
                {
                    using var idleDeadline = args.Deadlines.Start(cancellationToken,
                        ResolveIdleReadTimeout(args), ProxyTimeoutKind.IdleRead);
                    try
                    {
                        await serverStream.CopyBodyAsync(fastResponse, false, args.ClientStream,
                            TransformationMode.None, false, args, idleDeadline.Token);
                    }
                    catch (OperationCanceledException ex)
                    {
                        idleDeadline.ThrowIfTimedOut(ex);
                    }
                }
                catch (ProxyTimeoutException ex)
                {
                    await HandleProxyTimeoutAsync(args, ex, cancellationToken);
                    return;
                }

                fastResponse.IsBodyReceived = true;
            }

            return;
        }

        // A keep-alive socket the origin idle-closed fails only after the request was written, and a streamed
        // body cannot be sent again. Hold a small body so that failure can be replayed on a fresh connection.
        if (ShouldBufferBodyForReplay(args))
            await args.BufferRequestBodyForReplayAsync(cancellationToken);

        var body = request.CompressBodyAndUpdateContentLength();

        // A request body that is already in memory, or already buffered behind the client headers, is sent in
        // the same write as the request headers. Expect: 100-continue, multipart observers, and a body-write
        // hook (which can pause before the first write) keep the headers separate.
        var deferRequestHeaders = request.HasBody && !request.ExpectContinue
                                  && (request.IsBodyRead || args.ClientStream.DataAvailable)
                                  && !(args.HasMulipartEventSubscribers && request.IsMultipartFormData)
                                  && (args.IsFastPath || request.IsBodyRead || !ShouldCallBeforeRequestBodyWrite());

        await args.HttpClient.SendRequest(Enable100ContinueBehaviour, args.IsTransparent,
            args.OriginHttpVersionPolicy ?? OriginHttpVersionPolicy, deferRequestHeaders, cancellationToken);

        // See the fast-path call above: a pass-through connection-oriented auth leg pins this socket
        // to the client session before any response can return it to the pool.
        PinOriginConnectionForPassThroughAuth(args, null);

        // If a successful 100 continue request was made, inform that to the client and reset response
        if (request.ExpectationSucceeded)
        {
            var writer = args.ClientStream;
            var response = args.HttpClient.Response;

            var headerBuilder = new HeaderBuilder();
            headerBuilder.WriteResponseLine(response.HttpVersion, response.StatusCode, response.StatusDescription);
            headerBuilder.WriteHeaders(response.Headers);
            await writer.WriteHeadersAsync(headerBuilder, cancellationToken);
            args.IsClientResponseCommitted = true;

            await args.ClearResponse(cancellationToken);
        }

        // send body to server if available (idle-write window on stalled transfers)
        if (request.HasBody)
        {
            // In compatibility mode, send a synthetic 100 Continue to the client before reading
            // the body so that a strict Expect: 100-continue client does not deadlock waiting
            // for a 100 that the proxy would never send (because Enable100ContinueBehaviour=false).
            if (CompatibilityMode100Continue && !Enable100ContinueBehaviour && request.ExpectContinue
                && !request.IsBodyRead && !request.ExpectationFailed)
            {
                var continueBuilder = new HeaderBuilder();
                continueBuilder.WriteResponseLine(request.HttpVersion, 100, "Continue");
                // WriteHeaders writes the empty terminator line; with no actual headers, this emits
                // just the final \r\n that completes a valid 100 Continue response.
                continueBuilder.WriteHeaders(new HeaderCollection());
                await args.ClientStream.WriteHeadersAsync(continueBuilder, cancellationToken);
            }

            using var idleWriteDeadline = args.Deadlines.Start(cancellationToken,
                ResolveIdleWriteTimeout(args), ProxyTimeoutKind.IdleWrite);
            try
            {
                if (request.IsBodyRead)
                    await args.HttpClient.Connection.Stream.WriteBodyAsync(body!, request.IsChunked,
                        request.HasTrailingHeaders ? request.TrailingHeaders : null, idleWriteDeadline.Token);
                else if (!request.ExpectationFailed)
                    // get the request body unless an unsuccessful 100 continue request was made
                    await args.CopyRequestBodyAsync(args.HttpClient.Connection.Stream, TransformationMode.None,
                        idleWriteDeadline.Token);
            }
            catch (OperationCanceledException ex)
            {
                idleWriteDeadline.ThrowIfTimedOut(ex);
            }
        }

        args.Timing?.MarkRequestSent();

        // parse and send response
        await HandleHttpSessionResponse(args);
    }

    /// <summary>Largest request body held in memory so a stale keep-alive socket can be replayed.</summary>
    private const long MaxReplayBufferedBodyBytes = 64 * 1024;

    /// <summary>
    ///     A keep-alive connection must have been quiet this long before its next body is held for replay.
    ///     Origins idle-close after seconds; connections serving back-to-back requests skip the buffering, so
    ///     high-rate POST traffic keeps streaming its bodies.
    /// </summary>
    private static readonly TimeSpan MinIdleForReplayBuffering = TimeSpan.FromSeconds(1);

    private static bool ShouldBufferBodyForReplay(SessionEventArgs args)
    {
        var request = args.HttpClient.Request;
        return args.HttpClient.HasConnection
               && args.HttpClient.Connection.HasBeenIdleSinceLastExchange(MinIdleForReplayBuffering)
               && request.HasBody
               && !request.IsBodyRead
               && !request.IsChunked
               && request.ContentLength is > 0 and <= MaxReplayBufferedBodyBytes
               // Buffering decodes the body and sending re-encodes it; with no Content-Encoding the bytes are unchanged.
               && request.ContentEncoding == null
               && !request.ExpectContinue
               && !request.UpgradeToWebSocket
               && request.HttpVersion.Major == 1;
    }

    /// <summary>True when the <c>;</c>-separated parameters of an Accept-Encoding entry carry <c>q=0</c>.</summary>
    private static bool IsZeroWeight(ReadOnlySpan<char> parameters)
    {
        foreach (var range in parameters.Split(';'))
        {
            var parameter = parameters[range].Trim();
            if (parameter.Length > 2 && (parameter[0] is 'q' or 'Q') && parameter[1] == '='
                && double.TryParse(parameter.Slice(2), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var weight)
                && weight <= 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     Prepare the request headers so that we can avoid encodings not parseable by this proxy
    /// </summary>
    private static void PrepareRequestHeaders(HeaderCollection requestHeaders) // NOSONAR S3776 -- This protocol/state-machine path shares mutable parsing or transport state; splitting it further would create disproportionate regression risk.
    {
        var acceptEncoding = requestHeaders.GetHeaderValueOrNull(KnownHeaders.AcceptEncoding);

        if (acceptEncoding != null)
        {
            var supportedAcceptEncoding = new List<string>();
            var remaining = acceptEncoding.AsSpan();
            while (remaining.Length > 0)
            {
                int comma = remaining.IndexOf(',');
                var token = (comma < 0 ? remaining : remaining.Slice(0, comma)).Trim();
                if (token.Length > 0)
                {
                    // Chrome often sends "gzip;q=1.0" — match the coding token only, not the full
                    // parameter list, so we do not collapse Accept-Encoding to identity.
                    var coding = token;
                    var semicolon = coding.IndexOf(';');
                    var refused = false;
                    if (semicolon >= 0)
                    {
                        // A zero weight forbids the coding (RFC 9110 section 12.5.3); keep it out of the list so
                        // response compression, which reads this header, cannot pick it.
                        refused = IsZeroWeight(coding.Slice(semicolon + 1));
                        coding = coding.Slice(0, semicolon).Trim();
                    }

                    if (coding.Length > 0 && !refused)
                    {
                        var s = coding.ToString();
                        if (ProxyConstants.ProxySupportedCompressions.Contains(s))
                            supportedAcceptEncoding.Add(s);
                    }
                }

                if (comma < 0) break;
                remaining = remaining.Slice(comma + 1);
            }

            // uncompressed is always supported by proxy
            supportedAcceptEncoding.Add("identity");

            requestHeaders.SetOrAddHeaderValue(KnownHeaders.AcceptEncoding,
                string.Join(", ", supportedAcceptEncoding));
        }

        requestHeaders.FixProxyHeaders();
    }

    /// <summary>
    ///     Invoke before request handler if it is set.
    /// </summary>
    /// <param name="args">The session event arguments.</param>
    /// <returns></returns>
    private Task OnBeforeRequest(SessionEventArgs args)
    {
        if (args.IsFastPath)
            return Task.CompletedTask;

        args.Timing?.MarkRequestHeadersReceived();

        // Rewrite REST/JSON → gRPC before middleware / user handlers / routing when configured.
        if (ReverseProxy?.GrpcJsonTranscoder is { } transcoder)
            return OnBeforeRequestWithTranscoderAsync(args, transcoder);

        var middleware = ReverseProxy?.Middleware;
        if (middleware is { Count: > 0 })
            return OnBeforeRequestWithMiddlewareAsync(args, middleware);

        if (BeforeRequest != null)
            return BeforeRequest.InvokeAsync(this, args, logger);

        return Task.CompletedTask;
    }

    private async Task OnBeforeRequestWithTranscoderAsync(
        SessionEventArgs args,
        Abstractions.Plugins.IGrpcJsonTranscoder transcoder)
    {
        await transcoder.TryRewriteRequestAsync(args, args.CancellationToken).ConfigureAwait(false);

        var middleware = ReverseProxy?.Middleware;
        if (middleware is { Count: > 0 })
        {
            await OnBeforeRequestWithMiddlewareAsync(args, middleware).ConfigureAwait(false);
            return;
        }

        if (BeforeRequest != null)
            await BeforeRequest.InvokeAsync(this, args, logger).ConfigureAwait(false);
    }

    private async Task OnBeforeRequestWithMiddlewareAsync(
        SessionEventArgs args,
        IReadOnlyList<Abstractions.Middleware.IProxyMiddleware> middleware)
    {
        var ctx = new Abstractions.Middleware.ProxyMiddlewareContext { Session = args };
        Abstractions.Middleware.ProxyMiddlewareDelegate terminus = async (_, _) =>
        {
            if (BeforeRequest != null)
                await BeforeRequest.InvokeAsync(this, args, logger);
        };
        await Middleware.ProxyMiddlewarePipeline.Build(middleware, terminus)(ctx, args.CancellationToken);
    }

    /// <summary>
    ///     Invoke before request handler if it is set.
    /// </summary>
    /// <param name="request">The COONECT request.</param>
    /// <returns></returns>
    internal Task OnBeforeUpStreamConnectRequest(ConnectRequest request)
    {
        return BeforeUpStreamConnectRequest != null
            ? BeforeUpStreamConnectRequest.InvokeAsync(this, request, logger)
            : Task.CompletedTask;
    }

    internal bool ShouldCallBeforeRequestBodyWrite()
    {
        return OnRequestBodyWrite != null || ReverseProxy?.ScriptPipeline is { } script && StreamsBody(script, true);
    }

    internal Task OnBeforeRequestBodyWrite(BeforeBodyWriteEventArgs args)
    {
        if (ReverseProxy?.ScriptPipeline is { } script && StreamsBody(script, true))
            return ScriptedBodyWriteAsync(script, args, isRequest: true);

        return OnRequestBodyWrite != null
            ? OnRequestBodyWrite.InvokeAsync(this, args, logger)
            : Task.CompletedTask;
    }

    /// <summary>True when the script host wants body pieces as they stream (not one buffered body).</summary>
    private static bool StreamsBody(Abstractions.Scripting.IScriptPhaseHost script, bool isRequest) =>
        script.BodyMode == Abstractions.Scripting.ScriptBodyMode.Streaming &&
        (script.Phases & (isRequest
            ? Abstractions.Scripting.ScriptPhases.RequestBody | Abstractions.Scripting.ScriptPhases.RequestTrailers
            : Abstractions.Scripting.ScriptPhases.ResponseBody | Abstractions.Scripting.ScriptPhases.ResponseTrailers)) != 0;

    /// <summary>Script phase first, then the application handler on whatever bytes the script left.</summary>
    private async Task ScriptedBodyWriteAsync(
        Abstractions.Scripting.IScriptPhaseHost script, BeforeBodyWriteEventArgs args, bool isRequest)
    {
        await Routing.ScriptPhaseDispatch.RunBodyChunkAsync(script, args, isRequest).ConfigureAwait(false);
        var handler = isRequest ? OnRequestBodyWrite : OnResponseBodyWrite;
        if (handler != null)
            await handler.InvokeAsync(this, args, logger).ConfigureAwait(false);
    }

    /// <summary>
    ///     Appends a Via header entry to <paramref name="headers" /> per RFC 9110 §7.6.3.
    ///     If a Via header already exists its value is extended with a comma-separated suffix.
    /// </summary>
    internal static void AddViaHeader(HeaderCollection headers, Version httpVersion, string pseudonym) // NOSONAR S3776 -- This protocol/state-machine path shares mutable parsing or transport state; splitting it further would create disproportionate regression risk.
    {
        // Via uses HTTP's protocol-version token, whose canonical form includes both digits
        // (RFC 9110 §2.5/§7.6.3): 1.1, 2.0, 3.0. Sending "2" is accepted by many origins,
        // but strict servers such as play.google.com reject it with RST_STREAM(PROTOCOL_ERROR).
        var protocol = $"{httpVersion.Major}.{httpVersion.Minor}";
        var entry = $"{protocol} {pseudonym}";

        var existing = headers.GetHeaders("Via");
        if (existing is { Count: > 0 })
        {
            // Keep this operation idempotent only for the exact received-protocol
            // entry. The same pseudonym with a different protocol represents a
            // distinct hop and must not suppress the correct entry.
            bool alreadyPresent = false;
            foreach (var header in existing)
            {
                var remaining = header.Value.AsSpan();
                while (remaining.Length > 0)
                {
                    int comma = remaining.IndexOf(',');
                    var token = (comma < 0 ? remaining : remaining.Slice(0, comma)).Trim();
                    if (token.Length > 0 && ViaEntryMatches(token.ToString(), protocol, pseudonym))
                    {
                        alreadyPresent = true;
                        break;
                    }

                    if (comma < 0) break;
                    remaining = remaining.Slice(comma + 1);
                }

                if (alreadyPresent) break;
            }

            if (!alreadyPresent)
                existing[0].SetValue($"{existing[0].Value}, {entry}");

            // Re-create all Via fields with a lowercase name. Lowercase is harmless
            // for HTTP/1.x and mandatory when this collection is HPACK-encoded.
            headers.RemoveHeader("Via");
            foreach (var header in existing)
                headers.AddHeader("via", header.Value);
        }
        else
        {
            // Lowercase is valid for HTTP/1.x and required when this collection is encoded as HTTP/2.
            headers.AddHeader("via", entry);
        }
    }

    private static readonly char[] ViaWhitespaceChars = { ' ', '\t' };

    private static bool ViaEntryMatches(string viaEntry, string protocol, string pseudonym)
    {
        int whitespaceIndex = viaEntry.IndexOfAny(ViaWhitespaceChars);
        if (whitespaceIndex <= 0 ||
            !string.Equals(viaEntry.Substring(0, whitespaceIndex), protocol, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return ViaTokenMatches(viaEntry, pseudonym);
    }

    /// <summary>
    ///     Returns true if the received-by host in a single Via list entry matches
    ///     <paramref name="pseudonym" /> exactly (case-insensitive), ignoring any optional port suffix.
    ///     Prevents false positives from suffix substring matches (e.g. "proxy" matching "my-proxy").
    /// </summary>
    private static bool ViaTokenMatches(string viaEntry, string pseudonym) // NOSONAR S3776 -- This protocol/state-machine path shares mutable parsing or transport state; splitting it further would create disproportionate regression risk.
    {
        // A Via entry is: received-protocol RWS received-by [ RWS comment ].
        // RFC 9110 RWS permits SP or HTAB, and received-by can include an optional port.
        int whitespaceIndex = viaEntry.IndexOfAny(ViaWhitespaceChars);
        if (whitespaceIndex < 0) return false;

        int receivedByStart = whitespaceIndex;
        while (receivedByStart < viaEntry.Length &&
               (viaEntry[receivedByStart] == ' ' || viaEntry[receivedByStart] == '\t'))
        {
            receivedByStart++;
        }

        int receivedByEnd = receivedByStart;
        while (receivedByEnd < viaEntry.Length &&
               viaEntry[receivedByEnd] != ' ' && viaEntry[receivedByEnd] != '\t')
        {
            receivedByEnd++;
        }

        if (receivedByEnd == receivedByStart) return false;

        var receivedBy = viaEntry.Substring(receivedByStart, receivedByEnd - receivedByStart);
        if (string.Equals(receivedBy, pseudonym, StringComparison.OrdinalIgnoreCase)) return true;

        // Normalize bracketed IPv6 received-by values before comparing with a bare
        // IPv6 pseudonym. Any suffix after ']' must be an optional numeric port.
        if (receivedBy.Length > 2 && receivedBy[0] == '[')
        {
            int closingBracket = receivedBy.IndexOf(']');
            if (closingBracket > 1)
            {
                var host = receivedBy.Substring(1, closingBracket - 1);
                var suffix = receivedBy.Substring(closingBracket + 1);
                if (string.Equals(host, pseudonym, StringComparison.OrdinalIgnoreCase) &&
                    (suffix.Length == 0 || IsNumericPortSuffix(suffix)))
                {
                    return true;
                }
            }
        }

        // A configured pseudonym denotes the received-by host/token. Match an optional
        // numeric port, but never suffixes such as "my-proxy" or "proxy.example".
        if (receivedBy.Length <= pseudonym.Length ||
            !receivedBy.StartsWith(pseudonym, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return IsNumericPortSuffix(receivedBy.Substring(pseudonym.Length));
    }

    private static bool IsNumericPortSuffix(string suffix)
    {
        if (suffix.Length < 2 || suffix[0] != ':') return false;

        for (int i = 1; i < suffix.Length; i++)
        {
            if (suffix[i] < '0' || suffix[i] > '9') return false;
        }

        return true;
    }

    /// <summary>
    ///     Returns true if any token in any Via header field already names <paramref name="pseudonym" />,
    ///     indicating a proxy loop. Checks all Via header fields (RFC 9110 allows multiple field lines).
    /// </summary>
    internal static bool HasLoopedVia(HeaderCollection headers, string pseudonym)
    {
        var viaHeaders = headers.GetHeaders("Via");
        if (viaHeaders == null || viaHeaders.Count == 0) return false;

        foreach (var header in viaHeaders)
        {
            var remaining = header.Value.AsSpan();
            while (remaining.Length > 0)
            {
                int comma = remaining.IndexOf(',');
                var token = (comma < 0 ? remaining : remaining.Slice(0, comma)).Trim();
                if (token.Length > 0 && ViaTokenMatches(token.ToString(), pseudonym)) return true;
                if (comma < 0) break;
                remaining = remaining.Slice(comma + 1);
            }
        }

        return false;
    }

    /// <summary>
    ///     Maps a session's endpoint mode to the matching wire <see cref="FramingSource" /> for
    ///     <see cref="Http1FramingValidator.Validate" />. Shared by every handler that parses HTTP/1
    ///     bytes directly off a client or origin connection - the validation rules are identical across
    ///     explicit/transparent/SOCKS; the distinct enum members exist for auditability of which mode
    ///     produced a given rejection, not because the rules differ.
    /// </summary>
    internal static FramingSource ResolveHttp1WireFramingSource(SessionEventArgs args)
    {
        if (args.IsSocks) return FramingSource.Http1WireSocks;
        if (args.IsTransparent) return FramingSource.Http1WireTransparent;
        return FramingSource.Http1Wire;
    }

    /// <summary>
    ///     When a cancel-shaped buffer fill returns without throwing, still promote a fired client-header
    ///     deadline to <see cref="ProxyTimeoutException" />. User cancel returns to the caller.
    /// </summary>
    private static void ThrowIfHeaderDeadlineTimedOut(DeadlineRegistry.Deadline headerDeadline)
    {
        var synthetic = new OperationCanceledException();
        if (headerDeadline.TryGetTimeoutException(synthetic, out var timeoutException))
            throw timeoutException!;
    }

    /// <summary>
    ///     HTTP/1.0 has no <c>chunked</c> transfer-coding at all (it predates RFC 2616's introduction of
    ///     it), so a request that is still <c>Request.IsChunked</c> when
    ///     <see cref="HttpWebClient.ResolveOriginHttpVersion" /> says the origin will be declared "HTTP/1.0"
    ///     on the wire cannot be forwarded as-is: <see cref="OriginHttpVersionPolicy.PreserveClientVersion" />
    ///     (the default) mirrors whatever version the client declared, so an HTTP/1.0 client whose request
    ///     was itself re-chunked by this proxy - or a non-conformant HTTP/1.0 client that sent
    ///     <c>Transfer-Encoding: chunked</c> anyway - would otherwise have that chunked framing relayed
    ///     verbatim to a peer that cannot parse it.
    ///     <para>
    ///         The fix is to buffer the whole request body (the same bounded whole-body read every other
    ///         whole-body API in this class already performs, e.g. WinAuth) and switch to
    ///         <c>Content-Length</c> framing before <see cref="HttpWebClient.SendRequest" /> writes the
    ///         request line/headers, rather than attempting to translate the chunked wire encoding
    ///         mid-stream. Applies uniformly to the explicit, transparent and SOCKS paths, since all three
    ///         share this single call site.
    ///     </para>
    /// </summary>
    private static Task DowngradeChunkedFramingForHttp10OriginIfNeeded(SessionEventArgs args,
        CancellationToken cancellationToken)
    {
        var request = args.HttpClient.Request;
        if (!request.IsChunked) return Task.CompletedTask;

        var originHttpVersion = HttpWebClient.ResolveOriginHttpVersion(request.HttpVersion,
            args.OriginHttpVersionPolicy ?? args.Server.OriginHttpVersionPolicy);
        if (originHttpVersion != HttpHeader.Version10) return Task.CompletedTask;

        return DowngradeChunkedFramingForHttp10OriginAsync(args, request, cancellationToken);
    }

    private static async Task DowngradeChunkedFramingForHttp10OriginAsync(SessionEventArgs args, Request request,
        CancellationToken cancellationToken)
    {
        if (!request.IsBodyRead) await args.GetRequestBody(cancellationToken);

        // The ContentLength setter also clears IsChunked (removes Transfer-Encoding), so this single
        // assignment performs the whole downgrade.
        request.ContentLength = request.Body.Length;
    }
}