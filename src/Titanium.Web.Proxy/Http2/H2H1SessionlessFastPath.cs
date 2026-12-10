using System;
using System.Buffers;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Titanium.Web.Proxy.Abstractions.Routing;
using Titanium.Web.Proxy.Diagnostics;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Exceptions;
using Titanium.Web.Proxy.Extensions;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Http2.Hpack;
using Titanium.Web.Proxy.Logging;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.Options;
using Titanium.Web.Proxy.Network.Tcp;
using Titanium.Web.Proxy.Routing;
using Titanium.Web.Proxy.Transforms;
using Decoder = Titanium.Web.Proxy.Http2.Hpack.Decoder;

namespace Titanium.Web.Proxy.Http2;

/// <summary>
///     H2→H1 reverse exchanges that never allocate a session, a response, or a header collection.
///     The frame loop calls <see cref="TryStart"/> and continues; the returned task owns origin I/O.
/// </summary>
internal static class H2H1SessionlessFastPath
{
    internal static long FastRequests;
    internal static long FallbackRequests;

    internal static bool AllowsStaleRetry(string method) =>
        method is "GET" or "HEAD" or "DELETE" or "OPTIONS";

    internal static bool ConnectionEligible(ProxyServer server, ProxyEndPoint endPoint)
    {
        if (endPoint is not TransparentBaseProxyEndPoint)
            return false;
        if (server.NeedsHttpInterception(endPoint))
            return false;
        if (server.Enable100ContinueBehaviour || server.EnableWinAuth || server.GetCustomUpStreamProxyFunc != null)
            return false;
        if (server.CompressionPolicy != null || server.RequestDecompressionPolicy != null ||
            server.ResponseHeaderContributor != null)
            return false;

        var reverse = server.ReverseProxy;
        if (reverse != null)
        {
            if (reverse.HasSessionOnlyMiddleware || reverse.HasScriptHooks)
                return false;
            if (reverse.Middleware is { Count: > 0 })
                return false;
            if (RoutePolicies.RequiresSessionPath(reverse))
                return false;
            if (reverse.Policies is { Count: > 0 } &&
                (RoutePolicies.HoldsConnectionSlot(reverse) || RoutePolicies.AnyRouteUsesPolicies(reverse)))
                return false;
            if (ReverseProxyFastPath.IsFlatDispatchable(reverse))
                return true;
        }

        return endPoint is TransparentBaseProxyEndPoint { ForwardHost.Length: > 0 } transparent
               && !ReverseProxyFastPath.RequiresPerRequestDispatch(reverse, transparent);
    }

    internal static H2H1BridgeContext CreateContext(
        ProxyServer server,
        ProxyEndPoint endPoint,
        HttpClientStream clientStream,
        string remoteHostName,
        int remotePort,
        string? connectHost,
        int? connectPort) =>
        new()
        {
            Server = server,
            EndPoint = endPoint,
            ClientStream = clientStream,
            ClientRemote = clientStream.Connection.RemoteEndPoint as IPEndPoint,
            ClientHttps = !clientStream.Connection.Http2CleartextClient,
            RemoteHostName = remoteHostName,
            RemotePort = remotePort,
            ConnectHost = connectHost,
            ConnectPort = connectPort,
            Eligible = ConnectionEligible(server, endPoint),
        };

    internal static Task? TryStart(
        Http2ConnectionState connectionState,
        Stream input,
        Stream output,
        bool isClient,
        CancellationToken cancellationToken,
        Decoder decoder,
        ILogger logger,
        ConcurrentDictionary<int, byte> syntheticStreams,
        Func<SessionEventArgs> sessionFactory,
        Func<SessionEventArgs, Http2StreamContext, Task> onBeforeRequest,
        bool enableRfc8441,
        int streamId,
        byte[] block,
        bool endStream,
        Http2StreamState? existing)
    {
        _ = input;
        _ = output;
        _ = enableRfc8441;
        var context = connectionState.SessionlessH2H1;
        if (!isClient || context is not { Eligible: true } || existing != null || output is not NullOriginStream)
            return null;

        var decoded = new H2H1DecodedRequest();
        try
        {
            decoder.Decode(block, decoded);
            if (decoder.EndHeaderBlock())
                throw new Http2HeaderListTooLargeException("Decoded header list exceeded the configured limit.");
        }
        catch (Http2HeaderListTooLargeException ex)
        {
            ProxyDiagnostics.ReportException(logger, "HTTP/2 header list too large", ex);
            Rst(connectionState, streamId, Http2ErrorCode.EnhanceYourCalm);
            return Task.CompletedTask;
        }
        catch (Exception ex)
        {
            ProxyDiagnostics.ReportException(logger, "Failed to decode HTTP/2 headers", ex);
            GoAway(connectionState, Http2ErrorCode.CompressionError);
            throw;
        }

        if (!decoded.HasMethod)
        {
            Rst(connectionState, streamId, Http2ErrorCode.ProtocolError);
            return Task.CompletedTask;
        }

        if (streamId % 2 == 0 || streamId <= connectionState.LastClientStreamId)
        {
            ProxyDiagnostics.ReportException(logger, "HTTP/2 protocol error: invalid client-initiated stream id",
                new ProxyHttpException("Invalid client stream id " + streamId, null, null));
            GoAway(connectionState, Http2ErrorCode.ProtocolError);
            throw new InvalidDataException("Invalid client stream id " + streamId);
        }

        connectionState.LastClientStreamId = streamId;
        if (connectionState.ServerGoingAway && streamId > connectionState.ServerLastStreamId)
        {
            Rst(connectionState, streamId, Http2ErrorCode.RefusedStream);
            return Task.CompletedTask;
        }

        var enforce = connectionState.Http2RelayValidation != PolicyMode.Observe;
        if (decoded.RstReason != null && enforce)
        {
            ProxyDiagnostics.ReportException(logger, decoded.RstReason,
                new ProxyHttpException(decoded.RstReason, null, null));
            Rst(connectionState, streamId, Http2ErrorCode.ProtocolError);
            return Task.CompletedTask;
        }

        if (decoded.Method is "POST" or "PUT" && endStream && decoded.ContentLength > 0)
        {
            Rst(connectionState, streamId, Http2ErrorCode.ProtocolError);
            return Task.CompletedTask;
        }

        if (decoded.RstReason != null || !decoded.IsFast(endStream))
        {
            Interlocked.Increment(ref FallbackRequests);
            return Fallback(connectionState, cancellationToken, syntheticStreams, sessionFactory, onBeforeRequest,
                streamId, decoded, endStream);
        }

        var state = connectionState.RegisterSessionless(streamId);
        if (!endStream)
            state.SessionlessBody = new H2H1InboundBody((int)decoded.ContentLength);
        syntheticStreams.TryAdd(streamId, 0);
        var task = RunAsync(context, connectionState, logger, streamId, state, decoded, endStream, cancellationToken);
        state.SyntheticTask = task;
        return task;
    }

    private static async Task RunAsync(
        H2H1BridgeContext context,
        Http2ConnectionState connectionState,
        ILogger logger,
        int streamId,
        Http2StreamState state,
        H2H1DecodedRequest decoded,
        bool endStream,
        CancellationToken connectionToken)
    {
        Interlocked.Increment(ref FastRequests);
        Interlocked.Increment(ref context.Server.SessionlessH2H1Requests);
        var started = context.Server.LiteAccessLogSink == null && !ProxyMetrics.RequestMetricsEnabled
            ? 0L
            : System.Diagnostics.Stopwatch.GetTimestamp();
        byte[]? wire = null;
        TcpServerConnection? origin = null;
        var closeOrigin = true;
        var responseStarted = false;
        var status = 502;
        long bytesIn = 0;
        long bytesOut = 0;
        string error = "None";
        string? routeId = null;
        string? clusterId = null;
        string? destId = null;
        var token = state.Cancellation.Token;
        try
        {
            ReadOnlyMemory<byte> requestBody = default;
            if (state.SessionlessBody != null)
            {
                await state.SessionlessBody.WaitAsync(token).ConfigureAwait(false);
                requestBody = state.SessionlessBody.Payload;
            }

            if (!TrySelectDestination(context, out var target))
            {
                await EmitStatusAsync(connectionState, streamId, 502, token).ConfigureAwait(false);
                error = "no_destination";
                status = 502;
                responseStarted = true;
                return;
            }

            routeId = target.RouteId;
            clusterId = target.ClusterId;
            destId = target.DestinationId;
            if (destId != null)
                context.InFlight.AddOrUpdate(destId, 1, static (_, n) => n + 1);

            var wired = BuildWire(decoded, requestBody.Span, target, context);
            wire = wired.Buffer;
            bytesIn = wired.Length;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, connectionToken);
            var attemptToken = linked.Token;
            var idempotent = AllowsStaleRetry(decoded.Method);
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    origin = await AcquireAsync(context, target, attempt > 0, attemptToken).ConfigureAwait(false)
                             ?? throw new IOException("HTTP/1 origin connection was not established.");
                    await origin.Stream.WriteAsync(wire.AsMemory(0, wired.Length), attemptToken).ConfigureAwait(false);
                    var canPool = await ReadAndEmitAsync(origin, connectionState, streamId, decoded.Method, wired.ResponsePatch,
                        attemptToken, response =>
                        {
                            responseStarted = true;
                            status = response;
                        },
                        sent => bytesOut += sent).ConfigureAwait(false);
                    closeOrigin = !canPool || origin.Stream.IsClosed || origin.Stream.IsWriteClosed || origin.Stream.UnreadCount != 0;
                    break;
                }
                catch (Exception ex) when (idempotent && attempt == 0 && !responseStarted && IsStale(ex) &&
                                           !attemptToken.IsCancellationRequested)
                {
                    closeOrigin = true;
                    if (origin != null)
                    {
                        await context.Server.TcpConnectionFactory.Release(origin, true).ConfigureAwait(false);
                        origin = null;
                    }
                }
            }
        }
        catch (Exception ex) when (token.IsCancellationRequested || connectionToken.IsCancellationRequested)
        {
            error = "canceled";
            closeOrigin = true;
            _ = ex;
        }
        catch (Exception ex)
        {
            error = "origin";
            closeOrigin = true;
            ProxyDiagnostics.ReportException(logger, "HTTP/2-to-HTTP/1.1 fast round trip failed for stream " + streamId, ex);
            if (!responseStarted && !token.IsCancellationRequested)
            {
                try
                {
                    await EmitStatusAsync(connectionState, streamId, 502, CancellationToken.None).ConfigureAwait(false);
                    status = 502;
                }
                catch (Exception emitEx)
                {
                    ProxyDiagnostics.ReportCaught(logger, "H2H1 fast path client error frame failed", emitEx);
                }
            }
            else if (!token.IsCancellationRequested)
            {
                Rst(connectionState, streamId, Http2ErrorCode.InternalError);
            }
        }
        finally
        {
            state.SessionlessBody?.Return();
            state.SessionlessBody = null;
            if (wire != null)
                ArrayPool<byte>.Shared.Return(wire);
            if (origin != null)
                _ = context.Server.TcpConnectionFactory.Release(origin, closeOrigin);
            if (destId != null)
                context.InFlight.AddOrUpdate(destId, 0, static (_, n) => n > 0 ? n - 1 : 0);
            Record(context, decoded, status, error, started, bytesIn, bytesOut, routeId, clusterId, destId);
            FinishStream(connectionState, state);
        }
    }

    private static async Task<bool> ReadAndEmitAsync(
        TcpServerConnection origin,
        Http2ConnectionState connectionState,
        int streamId,
        string method,
        HeaderWirePatch responsePatch,
        CancellationToken cancellationToken,
        Action<int> onStatus,
        Action<int> onBytes)
    {
        var canPool = true;
        while (true)
        {
            var headers = await H2H1HpackResponseReader.ReadHeadersAsync(origin.Stream, responsePatch, cancellationToken)
                .ConfigureAwait(false);
            if (headers.Cancelled)
                throw new OperationCanceledException(cancellationToken);
            if (!headers.Ok || headers.StatusCode == 101)
            {
                H2H1HpackResponseReader.ReturnHpack(headers);
                throw new IOException(headers.Error ?? "HTTP/1 origin response was not usable.");
            }

            onStatus(headers.StatusCode);
            if (headers.ConnectionClose)
                canPool = false;
            var block = headers.Hpack ?? Array.Empty<byte>();
            var noBody = method == "HEAD" || headers.StatusCode is 204 or 304 || headers.ContentLength == 0;
            if (headers.IsInterim)
            {
                EnqueueBlock(connectionState, streamId, block.AsSpan(0, headers.HpackLength), endStream: false);
                H2H1HpackResponseReader.ReturnHpack(headers);
                continue;
            }

            if (noBody && (headers.IsChunked || headers.ContentLength > 0) && method != "HEAD")
            {
                origin.Stream.MarkWriteClosed();
                canPool = false;
            }

            if (method == "HEAD" && (headers.IsChunked || headers.ContentLength > 0))
            {
                EnqueueBlock(connectionState, streamId, block.AsSpan(0, headers.HpackLength), endStream: true);
                H2H1HpackResponseReader.ReturnHpack(headers);
                await DrainOriginAsync(origin, connectionState, headers, cancellationToken).ConfigureAwait(false);
                return canPool && !origin.Stream.IsClosed && !origin.Stream.IsWriteClosed && origin.Stream.UnreadCount == 0;
            }

            if (noBody || headers.ContentLength == 0)
            {
                EnqueueBlock(connectionState, streamId, block.AsSpan(0, headers.HpackLength), endStream: true);
                H2H1HpackResponseReader.ReturnHpack(headers);
                return canPool;
            }

            if (!headers.IsChunked && headers.ContentLength is >= 0 and <= H2H1HpackResponseReader.MaxCoalescedBody)
            {
                var captured = await H2H1HpackResponseReader.CaptureKnownBodyAsync(
                    origin.Stream, (int)headers.ContentLength, cancellationToken).ConfigureAwait(false);
                if (!captured.Complete)
                {
                    H2H1HpackResponseReader.ReturnHpack(headers);
                    H2H1HpackResponseReader.ReturnBody(captured);
                    throw new IOException("HTTP/1 origin response body ended early.");
                }

                await EnqueueHeadersAndBody(connectionState, streamId, block, headers.HpackLength,
                    captured.Buffer!, captured.Length, cancellationToken).ConfigureAwait(false);
                onBytes(captured.Length);
                H2H1HpackResponseReader.ReturnHpack(headers);
                H2H1HpackResponseReader.ReturnBody(captured);
                return canPool;
            }

            EnqueueBlock(connectionState, streamId, block.AsSpan(0, headers.HpackLength), endStream: false);
            H2H1HpackResponseReader.ReturnHpack(headers);
            var sent = await StreamRemainderAsync(origin, connectionState, streamId, headers, cancellationToken)
                .ConfigureAwait(false);
            onBytes(sent);
            if (headers.IsChunked)
                return canPool && !origin.Stream.IsClosed && origin.Stream.UnreadCount == 0;
            return false;
        }
    }

    private static async Task DrainOriginAsync(
        TcpServerConnection origin,
        Http2ConnectionState connectionState,
        H2H1HpackResponseReader.HeaderRead headers,
        CancellationToken cancellationToken)
    {
        using var limited = new LimitedStream(origin.Stream, connectionState.SessionlessH2H1!.Server.BufferPool,
            headers.IsChunked, headers.ContentLength);
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            while (await limited.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false) > 0)
            {
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        await limited.Finish().ConfigureAwait(false);
    }

    private static async Task<int> StreamRemainderAsync(
        TcpServerConnection origin,
        Http2ConnectionState connectionState,
        int streamId,
        H2H1HpackResponseReader.HeaderRead headers,
        CancellationToken cancellationToken)
    {
        var sent = 0;
        if (headers.IsChunked || headers.ContentLength < 0)
        {
            using var limited = new LimitedStream(origin.Stream, connectionState.SessionlessH2H1!.Server.BufferPool,
                headers.IsChunked, headers.ContentLength < 0 ? -1 : headers.ContentLength);
            var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
            try
            {
                var filled = 0;
                while (true)
                {
                    var n = await limited.ReadAsync(buffer.AsMemory(filled, buffer.Length - filled), cancellationToken)
                        .ConfigureAwait(false);
                    if (n == 0)
                    {
                        if (filled > 0)
                            sent += await EmitDataAsync(connectionState, streamId, buffer.AsMemory(0, filled), true, cancellationToken)
                                .ConfigureAwait(false);
                        else
                            sent += await EmitDataAsync(connectionState, streamId, Memory<byte>.Empty, true, cancellationToken)
                                .ConfigureAwait(false);
                        break;
                    }

                    filled += n;
                    if (filled == buffer.Length)
                    {
                        sent += await EmitDataAsync(connectionState, streamId, buffer.AsMemory(0, filled), false, cancellationToken)
                            .ConfigureAwait(false);
                        filled = 0;
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            await limited.Finish().ConfigureAwait(false);
            return sent;
        }

        var remaining = headers.ContentLength;
        var chunk = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            while (remaining > 0)
            {
                var toRead = (int)Math.Min(chunk.Length, remaining);
                var filled = 0;
                while (filled < toRead)
                {
                    var n = await origin.Stream.ReadAsync(chunk.AsMemory(filled, toRead - filled), cancellationToken)
                        .ConfigureAwait(false);
                    if (n == 0)
                        throw new IOException("HTTP/1 origin response body ended early.");
                    filled += n;
                }

                remaining -= filled;
                sent += await EmitDataAsync(connectionState, streamId, chunk.AsMemory(0, filled), remaining == 0, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }

        return sent;
    }

    private static void FinishStream(Http2ConnectionState connectionState, Http2StreamState state)
    {
        connectionState.TryTakeStream(state.StreamId, out _);
        connectionState.ClientSendFlow.RemoveStream(state.StreamId);
        connectionState.ServerSendFlow.RemoveStream(state.StreamId);
        state.RequestClosed = true;
        state.ResponseClosed = true;
        if (System.Threading.Interlocked.CompareExchange(ref state.FinalizedFlag, 1, 0) == 0)
            connectionState.ReturnStreamState(state);
    }

    private static Task Fallback(
        Http2ConnectionState connectionState,
        CancellationToken cancellationToken,
        ConcurrentDictionary<int, byte> syntheticStreams,
        Func<SessionEventArgs> sessionFactory,
        Func<SessionEventArgs, Http2StreamContext, Task> onBeforeRequest,
        int streamId,
        H2H1DecodedRequest decoded,
        bool endStream)
    {
        var args = sessionFactory();
        args.IsFastPath = !args.Server.NeedsHttpInterception(args.ProxyEndPoint);
        var request = args.HttpClient.Request;
        request.HttpVersion = HttpVersion.Version20;
        request.Method = decoded.Method;
        request.IsHttps = string.Equals(decoded.Scheme, "https", StringComparison.Ordinal);
        request.Authority = (ByteString)decoded.Authority;
        request.RequestUriString8 = (ByteString)(decoded.Path.Length == 0 ? "/" : decoded.Path);
        request.OriginalHasBody = !endStream;
        decoded.CopyHeaders(request.Headers);
        if (decoded.Protocol != null)
            request.ExtendedConnectProtocol = decoded.Protocol;

        var state = connectionState.RegisterStream(streamId, args);
        if (decoded.Protocol != null)
        {
            state.IsExtendedConnect = true;
            state.ExtendedConnectProtocol = decoded.Protocol;
        }

        syntheticStreams.TryAdd(streamId, 0);
        var ctx = new Http2StreamContext(streamId, connectionState, connectionState.SessionlessH2H1!.ClientStream, cancellationToken);
        var task = onBeforeRequest(args, ctx);
        request.Http2BeforeHandlerTask = task;
        state.SyntheticTask = task;
        return task;
    }

    private readonly struct Target
    {
        public string Host { get; init; }
        public int Port { get; init; }
        public bool Https { get; init; }
        public bool UseDestinationHost { get; init; }
        public string? RouteId { get; init; }
        public string? ClusterId { get; init; }
        public string? DestinationId { get; init; }
        public IReadOnlyList<TransformConfig>? Transforms { get; init; }
    }

    private static bool TrySelectDestination(H2H1BridgeContext context, out Target target)
    {
        var server = context.Server;
        var reverse = server.ReverseProxy;
        if (reverse != null && ReverseProxyFastPath.TryGetFlatCluster(reverse, out var route, out var cluster))
        {
            var snapshot = reverse.ClusterManager?.Snapshot;
            if (snapshot != null)
            {
                var picked = ReverseProxyFastPath.SelectFlatDestination(cluster, snapshot,
                    id => context.InFlight.TryGetValue(id, out var n) ? n : 0, ref context.RoundRobin);
                if (picked != null)
                {
                    target = new Target
                    {
                        Host = picked.Address,
                        Port = picked.Port,
                        Https = picked.UseHttps,
                        UseDestinationHost = picked.UseDestinationHost,
                        RouteId = route.Id,
                        ClusterId = cluster.Id,
                        DestinationId = picked.Id,
                        Transforms = route.Transforms,
                    };
                    return true;
                }
            }
        }

        if (context.EndPoint is TransparentBaseProxyEndPoint transparent && transparent.ForwardHost is { Length: > 0 } forward)
        {
            target = new Target
            {
                Host = context.ConnectHost ?? forward,
                Port = context.ConnectPort ?? transparent.ForwardPort ?? context.RemotePort,
                Https = !transparent.ForwardCleartext,
                RouteId = reverse?.Routes is { Count: > 0 } routes ? routes[0].Id : null,
                ClusterId = reverse?.Routes is { Count: > 0 } routed ? routed[0].ClusterId : null,
            };
            return target.Port > 0;
        }

        if (context.ConnectHost is { Length: > 0 } connect)
        {
            target = new Target
            {
                Host = connect,
                Port = context.ConnectPort ?? context.RemotePort,
                Https = false,
            };
            return target.Port > 0;
        }

        target = default;
        return false;
    }

    private static async Task<TcpServerConnection?> AcquireAsync(
        H2H1BridgeContext context,
        Target target,
        bool noCache,
        CancellationToken cancellationToken)
    {
        var server = context.Server;
        var poolKey = PoolKey(context, target);
        if (!noCache &&
            server.TcpConnectionFactory.TryRentPooled(server, poolKey, SslExtensions.Http11ProtocolAsList, out var rented) &&
            rented != null)
        {
            if (!rented.Stream.IsClosed && rented.Stream.UnreadCount == 0)
                return rented;
            await server.TcpConnectionFactory.Release(rented, true).ConfigureAwait(false);
        }

        var dialed = await DialAsync(context, target, poolKey, noCache, cancellationToken).ConfigureAwait(false);
        if (dialed != null && context.EndPoint is TransparentBaseProxyEndPoint transparent && target.DestinationId == null)
        {
            transparent.CachedHttp11PoolKey = dialed.CacheKey;
            transparent.CachedHttp11PoolIsHttps = target.Https;
        }

        return dialed;
    }

    private static string PoolKey(H2H1BridgeContext context, Target target)
    {
        if (target.DestinationId == null &&
            context.EndPoint is TransparentBaseProxyEndPoint { CachedHttp11PoolKey: { } key } transparent &&
            transparent.CachedHttp11PoolIsHttps == target.Https)
            return key;

        var server = context.Server;
        return TcpConnectionFactory.GetConnectionCacheKey(target.Host, target.Port, target.Https,
            SslExtensions.Http11ProtocolAsList, server.UpStreamEndPoint, null, null, null,
            server.UpStreamEndPointIPv4, server.UpStreamEndPointIPv6);
    }

    private static async Task<TcpServerConnection?> DialAsync(
        H2H1BridgeContext context,
        Target target,
        string poolKey,
        bool noCache,
        CancellationToken cancellationToken)
    {
        var server = context.Server;
        var stub = new CancellationTokenSource();
        var placeholder = new HttpClientStream(server, context.ClientStream.Connection, Stream.Null, server.BufferPool,
            CancellationToken.None, rentReadBuffer: false);
        var session = new SessionEventArgs(server, context.EndPoint, placeholder, null, stub) { IsFastPath = true };
        try
        {
            return await server.TcpConnectionFactory.GetServerConnection(server, target.Host, target.Port,
                HttpHeader.Version11, target.Https, SslExtensions.Http11ProtocolAsList, false, session,
                server.UpStreamEndPoint, target.Https ? server.UpStreamHttpsProxy : server.UpStreamHttpProxy,
                noCache, false, cancellationToken, null, null,
                server.UpStreamEndPointIPv4, server.UpStreamEndPointIPv6, null, poolKey).ConfigureAwait(false);
        }
        finally
        {
            session.Dispose();
            stub.Dispose();
            await placeholder.DisposeAsync().ConfigureAwait(false);
        }
    }

    private readonly struct Wired
    {
        public byte[] Buffer { get; init; }
        public int Length { get; init; }
        public HeaderWirePatch ResponsePatch { get; init; }
    }

    private static Wired BuildWire(H2H1DecodedRequest decoded, ReadOnlySpan<byte> body, Target target, H2H1BridgeContext context)
    {
        var method = decoded.Method.Length == 0 ? "GET" : decoded.Method;
        var path = decoded.Path.Length == 0 ? "/" : decoded.Path;
        var authority = decoded.Authority;
        var cap = method.Length + path.Length + authority.Length + decoded.LineLength + body.Length + 64;
        var buffer = ArrayPool<byte>.Shared.Rent(Math.Max(cap, 128));
        var written = 0;
        written += Encoding.ASCII.GetBytes(method, buffer.AsSpan(written));
        buffer[written++] = (byte)' ';
        var targetOffset = written;
        written += Encoding.UTF8.GetBytes(path, buffer.AsSpan(written));
        var targetLength = written - targetOffset;
        written += Encoding.ASCII.GetBytes(" HTTP/1.1\r\n", buffer.AsSpan(written));
        var hostOffset = -1;
        var hostLength = 0;
        if (!decoded.SawHost && authority.Length > 0)
        {
            written += Encoding.ASCII.GetBytes("Host: ", buffer.AsSpan(written));
            hostOffset = written;
            written += Encoding.ASCII.GetBytes(authority, buffer.AsSpan(written));
            hostLength = written - hostOffset;
            buffer[written++] = (byte)'\r';
            buffer[written++] = (byte)'\n';
        }

        decoded.Lines.AsSpan(0, decoded.LineLength).CopyTo(buffer.AsSpan(written));
        written += decoded.LineLength;
        buffer[written++] = (byte)'\r';
        buffer[written++] = (byte)'\n';
        var headLength = written;

        var requestPatch = default(HeaderWirePatch);
        var responsePatch = default(HeaderWirePatch);
        var forwarded = context.Server.ForwardedHeaders;
        var transforms = target.Transforms;
        if (transforms is { Count: > 0 } || FlatWirePlan.ForwardedIsActive(forwarded) || target.UseDestinationHost)
        {
            var head = new H1FlatRequestHead
            {
                Kind = H1FlatHeadKind.Ready,
                HeadLength = headLength,
                MethodOffset = 0,
                MethodLength = method.Length,
                TargetOffset = targetOffset,
                TargetLength = targetLength,
                ContentLength = decoded.ContentLength,
                HostValueOffset = hostOffset,
                HostValueLength = hostLength,
                IsHead = method == "HEAD",
                IsIdempotent = AllowsStaleRetry(method),
            };
            var client = context.ClientRemote?.Address;
            string? clientIp = null;
            bool? trusted = null;
            if (client != null)
            {
                clientIp = client.IsIPv4MappedToIPv6 ? client.MapToIPv4().ToString() : client.ToString();
                if (FlatWirePlan.ForwardedIsActive(forwarded))
                    trusted = ForwardedHeadersApplier.IsTrusted(client, forwarded!.TrustedProxies);
            }

            var destHost = HttpHostHeader.Format(target.Host, target.Port, target.Https ? 443 : 80);
            FlatWirePlan.Build(transforms, forwarded, buffer.AsSpan(0, headLength), head, destHost,
                target.UseDestinationHost, client, context.ClientHttps, ref requestPatch, ref responsePatch,
                clientIp, trusted, authority, authority.Length > 0);
            if (!requestPatch.IsEmpty)
            {
                var dest = ArrayPool<byte>.Shared.Rent(headLength + requestPatch.EstimateExtra() + body.Length + 32);
                var spliced = requestPatch.Write(dest, buffer.AsSpan(0, headLength), headLength, body, body.Length, 0);
                if (spliced >= 0)
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                    return new Wired { Buffer = dest, Length = spliced, ResponsePatch = responsePatch };
                }

                ArrayPool<byte>.Shared.Return(dest);
            }
        }

        if (body.Length > 0)
        {
            if (buffer.Length < written + body.Length)
            {
                var bigger = ArrayPool<byte>.Shared.Rent(written + body.Length);
                buffer.AsSpan(0, written).CopyTo(bigger);
                ArrayPool<byte>.Shared.Return(buffer);
                buffer = bigger;
            }

            body.CopyTo(buffer.AsSpan(written));
            written += body.Length;
        }

        return new Wired { Buffer = buffer, Length = written, ResponsePatch = responsePatch };
    }

    private static async Task EnqueueHeadersAndBody(
        Http2ConnectionState connectionState,
        int streamId,
        byte[] hpack,
        int hpackLength,
        byte[] body,
        int bodyLength,
        CancellationToken cancellationToken)
    {
        var flow = connectionState.ClientSendFlow;
        if (bodyLength == 0 || !flow.TryReserve(streamId, bodyLength))
        {
            EnqueueBlock(connectionState, streamId, hpack.AsSpan(0, hpackLength), endStream: bodyLength == 0);
            if (bodyLength > 0)
            {
                var copy = new byte[bodyLength];
                body.AsSpan(0, bodyLength).CopyTo(copy);
                await EmitDataAsync(connectionState, streamId, copy, true, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        var headers = FrameBlock(streamId, hpack.AsSpan(0, hpackLength), endStream: false, MaxFrame(connectionState), out var headerLength);
        var data = FrameData(streamId, body.AsSpan(0, bodyLength), true, MaxFrame(connectionState), out var dataLength);
        var writer = Writer(connectionState);
        writer.EnqueueCopiedPair(headers.AsSpan(0, headerLength), data.AsSpan(0, dataLength));
        ArrayPool<byte>.Shared.Return(headers);
        ArrayPool<byte>.Shared.Return(data);
    }

    private static async Task<int> EmitDataAsync(
        Http2ConnectionState connectionState,
        int streamId,
        ReadOnlyMemory<byte> body,
        bool endStream,
        CancellationToken cancellationToken)
    {
        var flow = connectionState.ClientSendFlow;
        var max = MaxFrame(connectionState);
        var offset = 0;
        if (body.Length == 0)
        {
            if (endStream)
                Http2Helper.EnqueueDataFrames(Writer(connectionState), streamId, ReadOnlyMemory<byte>.Empty, true, max);
            return 0;
        }

        while (offset < body.Length)
        {
            var want = Math.Min(max, body.Length - offset);
            var reserved = flow.TryReservePartial(streamId, want);
            if (reserved == 0)
            {
                var waitFor = Math.Min(want, Http2FlowController.PartialDataFrameFloor);
                if (waitFor <= 0)
                    waitFor = 1;
                await flow.ReserveAsync(streamId, waitFor, cancellationToken).ConfigureAwait(false);
                reserved = waitFor;
            }

            var last = endStream && offset + reserved >= body.Length;
            Http2Helper.EnqueueDataFrames(Writer(connectionState), streamId, body.Slice(offset, reserved), last, max);
            offset += reserved;
        }

        return body.Length;
    }

    private static async Task EmitStatusAsync(
        Http2ConnectionState connectionState, int streamId, int status, CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        Span<byte> block = stackalloc byte[16];
        var len = EncodeStatus(block, status);
        EnqueueBlock(connectionState, streamId, block.Slice(0, len), endStream: true);
        await Task.CompletedTask;
    }

    private static int EncodeStatus(Span<byte> dest, int status)
    {
        var indexed = status switch
        {
            200 => 8,
            204 => 9,
            400 => 12,
            404 => 13,
            500 => 14,
            _ => 0,
        };
        if (indexed != 0)
        {
            dest[0] = (byte)(0x80 | indexed);
            return 1;
        }

        dest[0] = 0x08;
        dest[1] = 3;
        dest[2] = (byte)('0' + status / 100);
        dest[3] = (byte)('0' + status / 10 % 10);
        dest[4] = (byte)('0' + status % 10);
        return 5;
    }

    private static void EnqueueBlock(Http2ConnectionState connectionState, int streamId, ReadOnlySpan<byte> block, bool endStream)
    {
        var framed = FrameBlock(streamId, block, endStream, MaxFrame(connectionState), out var length);
        Writer(connectionState).EnqueueRented(framed, length);
    }

    private static byte[] FrameBlock(int streamId, ReadOnlySpan<byte> block, bool endStream, int maxFrame, out int length)
    {
        if (maxFrame < 16384)
            maxFrame = 16384;
        var frames = Math.Max(1, (block.Length + maxFrame - 1) / maxFrame);
        var total = block.Length + (9 * frames);
        var buffer = ArrayPool<byte>.Shared.Rent(Math.Max(total, 9));
        var offset = 0;
        var cursor = 0;
        for (var i = 0; i < frames; i++)
        {
            var chunk = Math.Min(maxFrame, block.Length - cursor);
            var last = i == frames - 1;
            var header = new Http2FrameHeader
            {
                Length = chunk,
                Type = i == 0 ? Http2FrameType.Headers : Http2FrameType.Continuation,
                Flags = (last ? Http2FrameFlag.EndHeaders : (Http2FrameFlag)0) |
                        (last && endStream ? Http2FrameFlag.EndStream : (Http2FrameFlag)0),
                StreamId = streamId,
            };
            header.CopyToBuffer(buffer.AsSpan(offset));
            offset += 9;
            if (chunk > 0)
            {
                block.Slice(cursor, chunk).CopyTo(buffer.AsSpan(offset));
                offset += chunk;
                cursor += chunk;
            }
        }

        length = offset;
        return buffer;
    }

    private static byte[] FrameData(int streamId, ReadOnlySpan<byte> body, bool endStream, int maxFrame, out int length)
    {
        if (maxFrame < 16384)
            maxFrame = 16384;
        var frames = Math.Max(1, (body.Length + maxFrame - 1) / maxFrame);
        var buffer = ArrayPool<byte>.Shared.Rent(body.Length + (9 * frames));
        var offset = 0;
        var cursor = 0;
        for (var i = 0; i < frames; i++)
        {
            var chunk = Math.Min(maxFrame, body.Length - cursor);
            var last = i == frames - 1;
            var header = new Http2FrameHeader
            {
                Length = chunk,
                Type = Http2FrameType.Data,
                Flags = last && endStream ? Http2FrameFlag.EndStream : 0,
                StreamId = streamId,
            };
            header.CopyToBuffer(buffer.AsSpan(offset));
            offset += 9;
            body.Slice(cursor, chunk).CopyTo(buffer.AsSpan(offset));
            offset += chunk;
            cursor += chunk;
        }

        length = offset;
        return buffer;
    }

    private static int MaxFrame(Http2ConnectionState connectionState)
    {
        var size = connectionState.ClientSettings.MaxFrameSize;
        return size >= 16384 ? size : 16384;
    }

    private static Http2FrameWriter Writer(Http2ConnectionState connectionState) =>
        connectionState.ClientFrameWriter ?? throw new InvalidOperationException("HTTP/2 client frame writer is not attached.");

    private static void Rst(Http2ConnectionState connectionState, int streamId, Http2ErrorCode error)
    {
        if (connectionState.ClientFrameWriter != null)
            Http2Helper.EnqueueRstStream(connectionState.ClientFrameWriter, streamId, error);
    }

    private static void GoAway(Http2ConnectionState connectionState, Http2ErrorCode error)
    {
        if (connectionState.ClientFrameWriter == null)
            return;
        Span<byte> payload = stackalloc byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(payload, connectionState.LastClientStreamId);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(payload.Slice(4), (int)error);
        Http2Helper.EnqueueControlFrame(connectionState.ClientFrameWriter, Http2FrameType.GoAway, 0, 0, payload);
    }

    private static bool IsStale(Exception ex) =>
        ex is RetryableServerConnectionException or IOException or SocketException ||
        ex.InnerException is IOException or SocketException;

    private static void Record(
        H2H1BridgeContext context,
        H2H1DecodedRequest decoded,
        int status,
        string error,
        long started,
        long bytesIn,
        long bytesOut,
        string? routeId,
        string? clusterId,
        string? destId)
    {
        if (ProxyMetrics.RequestMetricsEnabled)
        {
            ProxyMetrics.AddActiveRequest(1);
            ProxyMetrics.AddActiveRequest(-1);
            var elapsed = started == 0
                ? 1d / System.Diagnostics.Stopwatch.Frequency
                : (System.Diagnostics.Stopwatch.GetTimestamp() - started) / (double)System.Diagnostics.Stopwatch.Frequency;
            ProxyMetrics.RecordRequest(new ProxyMetrics.RequestSample
            {
                Route = routeId ?? "_none",
                Cluster = clusterId ?? "_none",
                Status = status,
                Protocol = "h2",
                Error = error,
                DurationSeconds = elapsed,
                BytesIn = bytesIn,
                BytesOut = bytesOut,
            });
        }

        var sink = context.Server.LiteAccessLogSink;
        if (sink == null)
            return;

        var ms = started == 0
            ? 0d
            : (System.Diagnostics.Stopwatch.GetTimestamp() - started) * 1000d / System.Diagnostics.Stopwatch.Frequency;
        string? clientIp = null;
        if (context.ClientRemote != null)
        {
            var address = context.ClientRemote.Address;
            clientIp = address.IsIPv4MappedToIPv6 ? address.MapToIPv4().ToString() : address.ToString();
        }

        sink.Record(new LiteAccessLogRecord(
            DateTimeOffset.UtcNow,
            decoded.Method,
            decoded.Path.Length == 0 ? "/" : decoded.Path,
            "HTTP/2",
            status,
            ms,
            bytesIn,
            bytesOut,
            clientIp,
            routeId,
            clusterId,
            destId,
            error == "None" ? null : error,
            null,
            null));
    }
}

internal sealed class H2H1BridgeContext
{
    public required ProxyServer Server { get; init; }
    public required ProxyEndPoint EndPoint { get; init; }
    public required HttpClientStream ClientStream { get; init; }
    public IPEndPoint? ClientRemote { get; init; }
    public bool ClientHttps { get; init; }
    public required string RemoteHostName { get; init; }
    public int RemotePort { get; init; }
    public string? ConnectHost { get; init; }
    public int? ConnectPort { get; init; }
    public bool Eligible { get; init; }
    public int RoundRobin;
    public ConcurrentDictionary<string, long> InFlight { get; } = new();
}

internal sealed class H2H1InboundBody
{
    private readonly byte[] _buffer;
    private readonly int _declared;
    private int _length;
    private readonly TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public H2H1InboundBody(int declared)
    {
        _declared = declared < 0 ? 0 : declared;
        _buffer = ArrayPool<byte>.Shared.Rent(Math.Max(_declared, 1));
    }

    public ReadOnlyMemory<byte> Payload => _buffer.AsMemory(0, _length);

    public Task WaitAsync(CancellationToken cancellationToken) => _ready.Task.WaitAsync(cancellationToken);

    public bool TryAppend(ReadOnlySpan<byte> data, bool endStream)
    {
        if ((uint)(_length + data.Length) > (uint)_declared)
            return false;
        data.CopyTo(_buffer.AsSpan(_length));
        _length += data.Length;
        if (!endStream)
            return true;
        if (_length != _declared)
            return false;
        _ready.TrySetResult(true);
        return true;
    }

    public void Cancel() => _ready.TrySetCanceled();

    public void Return() => ArrayPool<byte>.Shared.Return(_buffer);
}

internal sealed class H2H1DecodedRequest : IHeaderListener
{
    private byte[] _lines = ArrayPool<byte>.Shared.Rent(256);
    public string Method { get; private set; } = string.Empty;
    public string Path { get; private set; } = string.Empty;
    public string Authority { get; private set; } = string.Empty;
    public string Scheme { get; private set; } = string.Empty;
    public string? Protocol { get; private set; }
    public long ContentLength { get; private set; } = -1;
    public bool SawHost { get; private set; }
    public string? RstReason { get; private set; }
    public bool HasMethod => Method.Length > 0;
    public int LineLength { get; private set; }
    public byte[] Lines => _lines;

    public bool IsFast(bool endStream)
    {
        if (RstReason != null || Protocol != null)
            return false;
        if (Method is "GET" or "HEAD" or "DELETE" or "OPTIONS")
            return endStream;
        if (Method is not ("POST" or "PUT"))
            return false;
        if (endStream)
            return ContentLength <= 0;
        return ContentLength >= 0 && ContentLength <= H2H1HpackResponseReader.MaxCoalescedBody;
    }

    public void AddHeader(ByteString name, ByteString value, bool sensitive) => Add(name.Span, value.Span);

    public void AddHeader(HttpHeader header, bool sensitive) => Add(header.NameData.Span, header.ValueData.Span);

    public void CopyHeaders(HeaderCollection headers)
    {
        var span = _lines.AsSpan(0, LineLength);
        while (!span.IsEmpty)
        {
            var end = span.IndexOf((byte)'\n');
            if (end < 0)
                break;
            var line = span.Slice(0, end > 0 && span[end - 1] == (byte)'\r' ? end - 1 : end);
            span = span.Slice(end + 1);
            var colon = line.IndexOf((byte)':');
            if (colon <= 0)
                continue;
            var name = Encoding.ASCII.GetString(line.Slice(0, colon));
            var valueStart = colon + 1;
            if (valueStart < line.Length && line[valueStart] == (byte)' ')
                valueStart++;
            headers.AddHeader(name, Encoding.UTF8.GetString(line.Slice(valueStart)));
        }
    }

    private void Add(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value)
    {
        if (RstReason != null)
            return;
        if (name.IsEmpty || HasUpper(name))
        {
            RstReason = "HTTP/2 header name is empty or not lowercase.";
            return;
        }

        if (name[0] == (byte)':')
        {
            if (LineLength > 0)
            {
                RstReason = "HTTP/2 pseudo-header followed a regular header.";
                return;
            }

            AssignPseudo(name, value);
            return;
        }

        if (IsForbidden(name))
        {
            RstReason = "HTTP/2 connection-specific header is forbidden.";
            return;
        }

        if (name.SequenceEqual("te"u8) && !value.SequenceEqual("trailers"u8))
        {
            RstReason = "HTTP/2 TE header must be trailers.";
            return;
        }

        if (name.SequenceEqual("content-length"u8))
        {
            if (ContentLength >= 0 || !Utf8Parser.TryParse(value, out long parsed, out var used) || used != value.Length || parsed < 0)
            {
                RstReason = "HTTP/2 content-length is duplicated or invalid.";
                return;
            }

            ContentLength = parsed;
        }

        if (name.SequenceEqual("host"u8))
            SawHost = true;
        Append(name, value);
    }

    private void AssignPseudo(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value)
    {
        var text = Encoding.UTF8.GetString(value);
        if (name.SequenceEqual(":method"u8))
            Method = text is "GET" or "HEAD" or "POST" or "PUT" or "DELETE" or "OPTIONS" or "CONNECT" ? text : text;
        else if (name.SequenceEqual(":path"u8))
            Path = text;
        else if (name.SequenceEqual(":authority"u8))
            Authority = text;
        else if (name.SequenceEqual(":scheme"u8))
            Scheme = text;
        else if (name.SequenceEqual(":protocol"u8))
            Protocol = text;
        else
            RstReason = "HTTP/2 pseudo-header is not recognized.";
    }

    private void Append(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value)
    {
        var need = name.Length + value.Length + 4;
        if (_lines.Length - LineLength < need)
        {
            var next = ArrayPool<byte>.Shared.Rent(Math.Max(_lines.Length * 2, LineLength + need));
            _lines.AsSpan(0, LineLength).CopyTo(next);
            ArrayPool<byte>.Shared.Return(_lines);
            _lines = next;
        }

        name.CopyTo(_lines.AsSpan(LineLength));
        LineLength += name.Length;
        _lines[LineLength++] = (byte)':';
        _lines[LineLength++] = (byte)' ';
        value.CopyTo(_lines.AsSpan(LineLength));
        LineLength += value.Length;
        _lines[LineLength++] = (byte)'\r';
        _lines[LineLength++] = (byte)'\n';
    }

    private static bool HasUpper(ReadOnlySpan<byte> name)
    {
        foreach (var b in name)
        {
            if (b is >= (byte)'A' and <= (byte)'Z')
                return true;
        }

        return false;
    }

    private static bool IsForbidden(ReadOnlySpan<byte> name) =>
        name.SequenceEqual("connection"u8) || name.SequenceEqual("keep-alive"u8) ||
        name.SequenceEqual("proxy-connection"u8) || name.SequenceEqual("transfer-encoding"u8) ||
        name.SequenceEqual("upgrade"u8);
}
