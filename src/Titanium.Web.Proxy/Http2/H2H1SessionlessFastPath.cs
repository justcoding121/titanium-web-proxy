using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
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
///     The frame loop calls <see cref="TryStart"/> and continues. A true result hands back a non-null task
///     that owns origin I/O.
/// </summary>
internal static partial class H2H1SessionlessFastPath
{
    private const string CanceledReason = "canceled";
    private static long fastRequests;
    internal static long FastRequests => Volatile.Read(ref fastRequests);
    private static long fallbackRequests;
    internal static long FallbackRequests => Volatile.Read(ref fallbackRequests);

    /// <summary>
    ///     Request bodies at or below this size are buffered and sent with the headers (the original fast
    ///     path); larger declared bodies and chunked/unknown-length bodies stream incrementally. Small
    ///     bodies pay a per-batch pump cost that outweighs the latency win of streaming, so they keep the
    ///     buffered path.
    /// </summary>
    internal const int StreamingBodyThresholdBytes = 1024 * 1024;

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
        int? connectPort)
    {
        var context = new H2H1BridgeContext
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
            Promotion = new H2H1InlinePromotion(ResolveOriginIsHttp1Lane(endPoint)),
            PromotionGate = server.GetInlineH2PromotionGate(endPoint),
        };
        if (context.Eligible)
            HoistStaticDestination(context);
        return context;
    }

    /// <summary>
    ///     Resolves the live origin lane for an H2-to-H1.x bridge connection. Cleartext origins and
    ///     re-encrypting origins that explicitly resolve HTTP/1.1 with translation are HTTP/1.x lanes;
    ///     H2 upstreams (HTTP/2 preference or coupled auto) are never promotion targets.
    /// </summary>
    internal static bool ResolveOriginIsHttp1Lane(ProxyEndPoint endPoint)
    {
        if (endPoint is not TransparentBaseProxyEndPoint transparent)
            return false;
        var upstreamProtocol = (endPoint as TransparentProxyEndPoint)?.UpstreamHttpProtocol
            ?? UpstreamHttpProtocol.Auto;
        var allowTranslation = (endPoint as TransparentProxyEndPoint)?.AllowHttpProtocolTranslation ?? false;
        return H2H1InlinePromotion.OriginIsHttp1Lane(transparent.ForwardCleartext, upstreamProtocol, allowTranslation);
    }

    private static void HoistStaticDestination(H2H1BridgeContext context)
    {
        var reverse = context.Server.ReverseProxy;
        if (reverse != null && ReverseProxyFastPath.IsFlatDispatchable(reverse))
            return;
        if (!TrySelectDestination(context, out var target) || target.DestinationId != null)
            return;

        context.DestinationHoisted = true;
        context.HoistedHost = target.Host;
        context.HoistedPort = target.Port;
        context.HoistedHttps = target.Https;
        context.HoistedUseDestinationHost = target.UseDestinationHost;
        context.HoistedRouteId = target.RouteId;
        context.HoistedClusterId = target.ClusterId;
        context.HoistedTransforms = target.Transforms;
    }

    internal static bool TryStart(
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
        ReadOnlySpan<byte> block,
        bool endStream,
        Http2StreamState? existing,
        out Task task)
    {
        _ = input;
        _ = output;
        _ = enableRfc8441;
        var context = connectionState.SessionlessH2H1;
        if (!isClient || context is not { Eligible: true } || existing != null || output is not NullOriginStream)
        {
            task = Task.CompletedTask;
            return false;
        }

        var decoded = context.Decoded;
        decoded.Reset();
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
            task = Task.CompletedTask;
            return true;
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
            task = Task.CompletedTask;
            return true;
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
            task = Task.CompletedTask;
            return true;
        }

        var enforce = connectionState.Http2RelayValidation != PolicyMode.Observe;
        if (decoded.RstReason != null && enforce)
        {
            ProxyDiagnostics.ReportException(logger, decoded.RstReason,
                new ProxyHttpException(decoded.RstReason, null, null));
            Rst(connectionState, streamId, Http2ErrorCode.ProtocolError);
            task = Task.CompletedTask;
            return true;
        }

        if (decoded.Method is "POST" or "PUT" && endStream && decoded.ContentLength > 0)
        {
            Rst(connectionState, streamId, Http2ErrorCode.ProtocolError);
            task = Task.CompletedTask;
            return true;
        }

        if (decoded.RstReason != null || !decoded.IsFast(endStream))
        {
            Interlocked.Increment(ref fallbackRequests);
            task = Fallback(connectionState, cancellationToken, syntheticStreams, sessionFactory, onBeforeRequest,
                streamId, decoded, endStream);
            return true;
        }

        var chunked = !endStream && decoded.ContentLength < 0;
        var streaming = !endStream && (chunked || decoded.ContentLength > StreamingBodyThresholdBytes);

        Http2StreamState state;
        if (endStream)
        {
            state = connectionState.StreamStatePool.RentSessionless(streamId);
            state.SessionlessUntracked = true;
            if (!connectionState.TrackBodiless(state))
            {
                connectionState.ReturnStreamState(state);
                Rst(connectionState, streamId, Http2ErrorCode.ProtocolError);
                task = Task.CompletedTask;
                return true;
            }
        }
        else
        {
            state = connectionState.RegisterSessionless(streamId);
            if (chunked)
                state.SessionlessBody = H2H1InboundBody.OpenStream();
            else if (streaming)
                state.SessionlessBody = H2H1InboundBody.OpenDeclaredStream((int)decoded.ContentLength);
            else
                state.SessionlessBody = new H2H1InboundBody((int)decoded.ContentLength);
        }
        // Bodiless END_STREAM requests never receive another frame. POST/PUT bodies are routed from
        // the stream registry (IsSessionlessH2H1), so this id is not inserted into syntheticStreams.
        var work = default(FastWork);
        if (TrySelectDestination(context, out var target))
        {
            var reserve = !endStream && !streaming && decoded.ContentLength > 0 ? (int)decoded.ContentLength : 0;
            var wired = BuildWire(decoded, ReadOnlySpan<byte>.Empty, target, context, reserve, chunked);
            string? pathLog = null;
            if (context.Server.LiteAccessLogSink != null)
                pathLog = decoded.PathLength == 0 ? "/" : decoded.Path;
            work = new FastWork(wired.Buffer, wired.Length, wired.ResponsePatch, decoded.Method,
                AllowsStaleRetry(decoded.Method), target, pathLog, true, streaming, !endStream && !streaming);
        }

        // The reader loop only needs the connection drain. Enter before the state machine starts and
        // Exit in its finally so a pooled ValueTask is not boxed into a Task.
        connectionState.PendingSynthetics.Enter();
        if (endStream && work.HasTarget && work.Idempotent && work.Wire != null
            && BodilessFastRunner.TryTake(out var runner))
        {
            runner.Begin(context, connectionState, logger, syntheticStreams, state, work, cancellationToken);
            task = Task.CompletedTask;
            return true;
        }

        var started = RunAsync(context, connectionState, logger, syntheticStreams, streamId, state, work, cancellationToken);
        connectionState.PendingSynthetics.Consume(started);
        task = Task.CompletedTask;
        return true;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private static async ValueTask RunAsync(
        H2H1BridgeContext context,
        Http2ConnectionState connectionState,
        ILogger logger,
        ConcurrentDictionary<int, byte> syntheticStreams,
        int streamId,
        Http2StreamState state,
        FastWork work,
        CancellationToken connectionToken,
        TcpServerConnection? resumeOrigin = null,
        bool resumeBuffered = false)
    {
        Interlocked.Increment(ref fastRequests);
        Interlocked.Increment(ref context.Server.SessionlessH2H1Requests);
        var started = context.Server.LiteAccessLogSink == null && !ProxyMetrics.RequestMetricsEnabled
            ? 0L
            : System.Diagnostics.Stopwatch.GetTimestamp();
        var wire = work.Wire;
        var wireLen = work.Length;
        TcpServerConnection? origin = null;
        var closeOrigin = true;
        var responseStarted = false;
        var status = 502;
        long bytesIn = 0;
        long bytesOut = 0;
        var error = "None";
        var routeId = work.HasTarget ? work.Target.RouteId : null;
        var clusterId = work.HasTarget ? work.Target.ClusterId : null;
        var destId = work.HasTarget ? work.Target.DestinationId : null;
        try
        {
            if (Stopped(state, connectionToken))
            {
                error = CanceledReason;
                return;
            }

            if (work.BodyPending)
            {
                await state.SessionlessBody!.WaitAsync(connectionToken).ConfigureAwait(false);
                if (Stopped(state, connectionToken))
                {
                    error = CanceledReason;
                    return;
                }

                var body = state.SessionlessBody.Payload.Span;
                if (wire == null)
                    throw new IOException("HTTP/1 origin request was not encoded.");
                if (wire.Length < wireLen + body.Length)
                {
                    var bigger = Http2WireBufferPool.Shared.Rent(wireLen + body.Length);
                    wire.AsSpan(0, wireLen).CopyTo(bigger);
                    Http2WireBufferPool.Shared.Return(wire);
                    wire = bigger;
                }

                body.CopyTo(wire.AsSpan(wireLen));
                wireLen += body.Length;
            }

            if (!work.HasTarget || wire == null)
            {
                await EmitStatusAsync(connectionState, streamId, 502, connectionToken).ConfigureAwait(false);
                error = "no_destination";
                status = 502;
                responseStarted = true;
                return;
            }

            if (destId != null)
                context.InFlight.AddOrUpdate(destId, 1, static (_, n) => n + 1);

            bytesIn = wireLen;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                if (Stopped(state, connectionToken))
                {
                    error = CanceledReason;
                    return;
                }

                var skipWrite = false;
                var skipRead = false;
                if (resumeOrigin != null)
                {
                    origin = resumeOrigin;
                    skipWrite = true;
                    skipRead = resumeBuffered;
                    resumeOrigin = null;
                    resumeBuffered = false;
                }
                else
                {
                    origin = TryRent(context, work.Target, attempt > 0);
                    if (origin == null)
                    {
                        origin = await DialAsync(context, work.Target, ResolvePoolKey(context, work.Target), attempt > 0,
                                connectionToken).ConfigureAwait(false)
                            ?? throw new IOException("HTTP/1 origin connection was not established.");
                        RememberPoolKey(context, work.Target, origin);
                    }
                }

                var stale = false;
                if (!skipWrite && work.StreamingBody)
                {
                    try
                    {
                        await origin.Stream.Transport.WriteAsync(wire.AsMemory(0, wireLen), connectionToken)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex) when (CanRetry(ex, work.Idempotent, attempt, responseStarted, state, connectionToken))
                    {
                        stale = true;
                    }

                    if (!stale)
                    {
                        // One writer pumps the request body. One reader relays the origin response.
                        // Both directions of the origin stream stay in flight together.
                        using var linked = CancellationTokenSource.CreateLinkedTokenSource(connectionToken);
                        var body = state.SessionlessBody!;
                        var pumpTask = body.IsChunked
                            ? body.WriteChunksAsync(origin.Stream.Transport, linked.Token)
                            : body.WriteRawAsync(origin.Stream.Transport, linked.Token);
                        var responseTask = ReadAndEmitAsync(
                            origin, connectionState, streamId, work.Method, work.ResponsePatch, state, linked.Token);
                        _ = pumpTask.ContinueWith(
                            static (task, gate) =>
                            {
                                if (task.IsFaulted || task.IsCanceled)
                                    CancelQuiet((CancellationTokenSource)gate!);
                            },
                            linked,
                            CancellationToken.None,
                            TaskContinuationOptions.ExecuteSynchronously,
                            TaskScheduler.Default);
                        _ = responseTask.ContinueWith(
                            static (task, gate) =>
                            {
                                if (task.IsFaulted || task.IsCanceled
                                    || (task.IsCompletedSuccessfully && task.Result.Error != null))
                                    CancelQuiet((CancellationTokenSource)gate!);
                            },
                            linked,
                            CancellationToken.None,
                            TaskContinuationOptions.ExecuteSynchronously,
                            TaskScheduler.Default);

                        long pumped;
                        ColdResult coldChunk;
                        try
                        {
                            await Task.WhenAll(pumpTask, responseTask).ConfigureAwait(false);
                            pumped = await pumpTask.ConfigureAwait(false);
                            coldChunk = await responseTask.ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException
                            or OperationCanceledException or AggregateException)
                        {
                            CancelQuiet(linked);
                            body.Cancel();
                            pumped = pumpTask.IsCompletedSuccessfully ? pumpTask.Result : 0;
                            if (responseTask.IsCompletedSuccessfully)
                            {
                                coldChunk = responseTask.Result;
                            }
                            else
                            {
                                coldChunk = new ColdResult
                                {
                                    Error = ex is AggregateException aggregate ? aggregate.GetBaseException() : ex,
                                };
                            }
                        }

                        bytesIn = wireLen + pumped;
                        if (coldChunk.Started)
                        {
                            responseStarted = true;
                            status = coldChunk.Status;
                            bytesOut = coldChunk.BytesOut;
                        }

                        if (coldChunk.Error != null)
                        {
                            if (CanRetry(coldChunk.Error, work.Idempotent, attempt, responseStarted, state, connectionToken))
                            {
                                closeOrigin = true;
                                await context.Server.TcpConnectionFactory.Release(origin, true).ConfigureAwait(false);
                                origin = null;
                                continue;
                            }

                            throw coldChunk.Error;
                        }

                        Http2WireBufferPool.Shared.Return(wire);
                        wire = null;
                        closeOrigin = !pumpTask.IsCompletedSuccessfully
                            || !coldChunk.CanPool
                            || origin.Stream.IsClosed
                            || origin.Stream.IsWriteClosed
                            || origin.Stream.UnreadCount != 0;
                        break;
                    }
                }
                else if (!skipWrite)
                {
                    try
                    {
                        await origin.Stream.Transport.WriteAsync(wire.AsMemory(0, wireLen), connectionToken)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex) when (CanRetry(ex, work.Idempotent, attempt, responseStarted, state, connectionToken))
                    {
                        stale = true;
                    }
                }

                if (!stale && !skipRead)
                {
                    var read = origin.Stream.UnreadCount;
                    if (read == 0)
                    {
                        if (origin.Stream.HasPendingHeaders)
                            await origin.Stream.FlushHeldHeadersAsync(connectionToken).ConfigureAwait(false);
                        if (!origin.Stream.TryPrepareFill(out var originMem))
                        {
                            read = -1;
                        }
                        else
                        {
                            try
                            {
                                read = await origin.Stream.Transport.ReadAsync(originMem, connectionToken)
                                    .ConfigureAwait(false);
                            }
                            catch (Exception ex) when (IsStale(ex) && !connectionToken.IsCancellationRequested)
                            {
                                read = -1;
                            }

                            if (read > 0)
                                origin.Stream.CommitDirectFill(read);
                            else
                                origin.Stream.MarkTransportClosed();
                        }
                    }

                    if (read <= 0 && CanRetry(new IOException("HTTP/1 origin closed before the response status line."),
                            work.Idempotent, attempt, false, state, connectionToken))
                        stale = true;
                    else if (read <= 0)
                        throw new IOException("HTTP/1 origin closed before the response status line.");
                }

                if (stale)
                {
                    closeOrigin = true;
                    await context.Server.TcpConnectionFactory.Release(origin, true).ConfigureAwait(false);
                    origin = null;
                    if (attempt == 0)
                        continue;
                    throw new IOException("HTTP/1 origin closed before the response status line.");
                }

                // Peers treat any non-SETTINGS first frame as a connection error. The origin
                // round trip can finish before the relayed preface is on the wire.
                await EnsureClientSettingsAsync(connectionState, connectionToken).ConfigureAwait(false);
                if (Stopped(state, connectionToken))
                {
                    error = CanceledReason;
                    closeOrigin = true;
                    return;
                }

                if (TryEmitCoalesced(origin, connectionState, state, work.Method, work.ResponsePatch,
                        out status, out var sentBytes, out var canPool))
                {
                    bytesOut = sentBytes;
                    responseStarted = true;
                    Http2WireBufferPool.Shared.Return(wire);
                    wire = null;
                    closeOrigin = !canPool || origin.Stream.IsClosed || origin.Stream.IsWriteClosed || origin.Stream.UnreadCount != 0;
                    _ = context.Server.TcpConnectionFactory.Release(origin, closeOrigin);
                    origin = null;
                    return;
                }

                var cold = await ReadAndEmitAsync(origin, connectionState, streamId, work.Method, work.ResponsePatch,
                    state, connectionToken).ConfigureAwait(false);
                if (cold.Started)
                {
                    responseStarted = true;
                    status = cold.Status;
                    bytesOut = cold.BytesOut;
                }

                if (cold.Error != null)
                {
                    if (CanRetry(cold.Error, work.Idempotent, attempt, responseStarted, state, connectionToken))
                    {
                        closeOrigin = true;
                        await context.Server.TcpConnectionFactory.Release(origin, true).ConfigureAwait(false);
                        origin = null;
                        continue;
                    }

                    throw cold.Error;
                }

                Http2WireBufferPool.Shared.Return(wire);
                wire = null;
                closeOrigin = !cold.CanPool || origin.Stream.IsClosed || origin.Stream.IsWriteClosed || origin.Stream.UnreadCount != 0;
                break;
            }
        }
        catch (Exception ex) when (state.IsReset || state.Cancellation.IsCancellationRequested || connectionToken.IsCancellationRequested)
        {
            error = CanceledReason;
            closeOrigin = true;
            _ = ex;
        }
        catch (Exception ex)
        {
            error = "origin";
            closeOrigin = true;
            ProxyDiagnostics.ReportException(logger, "HTTP/2-to-HTTP/1.1 fast round trip failed for stream " + streamId, ex);
            if (!responseStarted && !state.Cancellation.IsCancellationRequested && !state.IsReset)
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
            else if (!state.Cancellation.IsCancellationRequested && !state.IsReset)
            {
                Rst(connectionState, streamId, Http2ErrorCode.InternalError);
            }
        }
        finally
        {
            FinishExchange(context, connectionState, syntheticStreams, state, wire, origin, closeOrigin, destId, work,
                status, error, started, bytesIn, bytesOut, routeId, clusterId);
        }
    }

    private static void FinishExchange(
        H2H1BridgeContext context,
        Http2ConnectionState connectionState,
        ConcurrentDictionary<int, byte> syntheticStreams,
        Http2StreamState state,
        byte[]? wire,
        TcpServerConnection? origin,
        bool closeOrigin,
        string? destId,
        FastWork work,
        int status,
        string error,
        long started,
        long bytesIn,
        long bytesOut,
        string? routeId,
        string? clusterId)
    {
        try
        {
            if (started != 0)
                context.ObserveStreamCompletion(System.Diagnostics.Stopwatch.GetElapsedTime(started).Ticks / 10);
            state.SessionlessBody?.Return();
            state.SessionlessBody = null;
            if (wire != null)
                Http2WireBufferPool.Shared.Return(wire);
            if (origin != null)
                _ = context.Server.TcpConnectionFactory.Release(origin, closeOrigin);
            if (destId != null)
                context.InFlight.AddOrUpdate(destId, 0, static (_, n) => n > 0 ? n - 1 : 0);
            Record(context, work.Method, work.Path, status, error, started, bytesIn, bytesOut, routeId, clusterId, destId);
            FinishStream(connectionState, state, syntheticStreams);
        }
        finally
        {
            connectionState.PendingSynthetics.Exit();
        }
    }

    private readonly struct FastWork
    {
        public FastWork(byte[] wire, int length, HeaderWirePatch responsePatch, string method,
            bool idempotent, Target target, string? path, bool hasTarget, bool streamingBody = false,
            bool bodyPending = false)
        {
            Wire = wire;
            Length = length;
            ResponsePatch = responsePatch;
            Method = method.Length == 0 ? "GET" : method;
            Idempotent = idempotent;
            Target = target;
            Path = path;
            HasTarget = hasTarget;
            StreamingBody = streamingBody;
            BodyPending = bodyPending;
        }

        public byte[]? Wire { get; }
        public int Length { get; }
        public HeaderWirePatch ResponsePatch { get; }
        public string Method { get; }
        public bool Idempotent { get; }
        public Target Target { get; }
        public string? Path { get; }
        public bool HasTarget { get; }
        public bool StreamingBody { get; }
        public bool BodyPending { get; }
    }

    private readonly struct ColdResult
    {
        public bool CanPool { get; init; }
        public int Status { get; init; }
        public int BytesOut { get; init; }
        public bool Started { get; init; }
        public Exception? Error { get; init; }
    }

    private static bool Stopped(Http2StreamState state, CancellationToken connectionToken) =>
        state.IsReset || state.Cancellation.IsCancellationRequested || connectionToken.IsCancellationRequested;

    private static bool CanRetry(Exception ex, bool idempotent, int attempt, bool responseStarted, Http2StreamState state,
        CancellationToken connectionToken) =>
        idempotent && attempt == 0 && !responseStarted && !Stopped(state, connectionToken) && IsStale(ex);

    private static ValueTask EnsureClientSettingsAsync(Http2ConnectionState connectionState, CancellationToken cancellationToken)
    {
        var settingsTask = connectionState.ServerSettingsRelayed.Task;
        if (settingsTask.IsCompletedSuccessfully)
            return default;
        return new ValueTask(settingsTask.WaitAsync(cancellationToken));
    }

    private static void CancelQuiet(CancellationTokenSource source)
    {
        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The token source was already disposed; cancellation has already completed.
        }
    }

    private static async Task<ColdResult> ReadAndEmitAsync(
        TcpServerConnection origin,
        Http2ConnectionState connectionState,
        int streamId,
        string method,
        HeaderWirePatch responsePatch,
        Http2StreamState state,
        CancellationToken cancellationToken)
    {
        var canPool = true;
        var started = false;
        var status = 0;
        var bytesOut = 0;
        try
        {
        await EnsureClientSettingsAsync(connectionState, cancellationToken).ConfigureAwait(false);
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

            started = true;
            status = headers.StatusCode;
            if (headers.ConnectionClose)
                canPool = false;
            var block = headers.Hpack ?? Array.Empty<byte>();
            var hpackLength = headers.HpackLength;
            block = WithClientAltSvc(connectionState, block, ref hpackLength, out var grownAltSvc);
            var noBody = method == "HEAD" || headers.StatusCode is 204 or 304 || headers.ContentLength == 0;
            if (headers.IsInterim)
            {
                EnqueueBlock(connectionState, streamId, block.AsSpan(0, hpackLength), endStream: false);
                ReturnAltSvc(grownAltSvc);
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
                EnqueueBlock(connectionState, streamId, block.AsSpan(0, hpackLength), endStream: true);
                ReturnAltSvc(grownAltSvc);
                H2H1HpackResponseReader.ReturnHpack(headers);
                await DrainOriginAsync(origin, connectionState, headers, cancellationToken).ConfigureAwait(false);
                return new ColdResult
                {
                    CanPool = canPool && !origin.Stream.IsClosed && !origin.Stream.IsWriteClosed && origin.Stream.UnreadCount == 0,
                    Status = status,
                    BytesOut = bytesOut,
                    Started = true,
                };
            }

            if (noBody || headers.ContentLength == 0)
            {
                EnqueueBlock(connectionState, streamId, block.AsSpan(0, hpackLength), endStream: true);
                ReturnAltSvc(grownAltSvc);
                H2H1HpackResponseReader.ReturnHpack(headers);
                return new ColdResult { CanPool = canPool, Status = status, BytesOut = bytesOut, Started = true };
            }

            if (!headers.IsChunked && headers.ContentLength is >= 0 and <= CoalescedResponseBytes)
            {
                var captured = await H2H1HpackResponseReader.CaptureKnownBodyAsync(
                    origin.Stream, (int)headers.ContentLength, cancellationToken).ConfigureAwait(false);
                if (!captured.Complete)
                {
                    ReturnAltSvc(grownAltSvc);
                    H2H1HpackResponseReader.ReturnHpack(headers);
                    H2H1HpackResponseReader.ReturnBody(captured);
                    throw new IOException("HTTP/1 origin response body ended early.");
                }

                EnsureResponseFlow(connectionState, state);
                await EnqueueHeadersAndBody(connectionState, streamId, state, block, hpackLength,
                    captured.Buffer!, captured.Length, cancellationToken).ConfigureAwait(false);
                bytesOut += captured.Length;
                ReturnAltSvc(grownAltSvc);
                H2H1HpackResponseReader.ReturnHpack(headers);
                H2H1HpackResponseReader.ReturnBody(captured);
                return new ColdResult { CanPool = canPool, Status = status, BytesOut = bytesOut, Started = true };
            }

            EnsureResponseFlow(connectionState, state);
            var sent = await StreamRemainderAsync(origin, connectionState, streamId, state, headers, block,
                    hpackLength, cancellationToken)
                .ConfigureAwait(false);
            ReturnAltSvc(grownAltSvc);
            H2H1HpackResponseReader.ReturnHpack(headers);
            bytesOut += sent;
            if (headers.IsChunked)
            {
                return new ColdResult
                {
                    CanPool = canPool && !origin.Stream.IsClosed && origin.Stream.UnreadCount == 0,
                    Status = status,
                    BytesOut = bytesOut,
                    Started = true,
                };
            }

            // A fully read keep-alive body can go back to the origin pool. Closing it
            // after every 64 KiB response exhausts ephemeral ports and the next dial fails.
            var complete = headers.ContentLength < 0 || sent == headers.ContentLength;
            return new ColdResult
            {
                CanPool = complete && !origin.Stream.IsClosed && !origin.Stream.IsWriteClosed && origin.Stream.UnreadCount == 0,
                Status = status,
                BytesOut = bytesOut,
                Started = true,
            };
        }
        }
        catch (Exception ex)
        {
            return new ColdResult { CanPool = false, Status = status, BytesOut = bytesOut, Started = started, Error = ex };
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
        var buffer = Http2WireBufferPool.Shared.Rent(16 * 1024);
        try
        {
            while (true)
            {
                if (await limited.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false) <= 0)
                    break;
            }
        }
        finally
        {
            Http2WireBufferPool.Shared.Return(buffer);
        }

        await limited.Finish().ConfigureAwait(false);
    }

    private static bool ResponseAborted(Http2StreamState state) =>
        state.IsReset || state.Cancellation.IsCancellationRequested;

    private static async Task<int> StreamRemainderAsync(
        TcpServerConnection origin,
        Http2ConnectionState connectionState,
        int streamId,
        Http2StreamState state,
        H2H1HpackResponseReader.HeaderRead headers,
        byte[] block,
        int hpackLength,
        CancellationToken cancellationToken)
    {
        var sent = 0;
        var maxFrame = MaxFrame(connectionState);
        var aligned = Http2Helper.TlsAlignedDataFrame(maxFrame);
        var readCap = Http2Helper.PlanDataBatch(aligned, long.MaxValue, int.MaxValue).Payload;
        if (readCap <= 0)
            readCap = 16 * 1024;
        if (headers.IsChunked || headers.ContentLength < 0)
        {
            // A chunked or unknown-length body is a series of latency points, and the head is the first of them: it leaves
            // on its own immediate write, and every origin read flushes at once so a small event-stream chunk is never
            // held until a full-batch frame or EOF. A large read still fills up to readCap in one DATA batch.
            EnqueueBlock(connectionState, streamId, block.AsSpan(0, hpackLength), endStream: false);
            using var limited = new LimitedStream(origin.Stream, connectionState.SessionlessH2H1!.Server.BufferPool,
                headers.IsChunked, headers.ContentLength < 0 ? -1 : headers.ContentLength);
            var buffer = Http2WireBufferPool.Shared.Rent(readCap);
            try
            {
                while (true)
                {
                    if (ResponseAborted(state))
                        return sent;
                    var n = await limited.ReadAsync(buffer.AsMemory(0, readCap), cancellationToken)
                        .ConfigureAwait(false);
                    if (n == 0)
                    {
                        sent += await EmitDataAsync(connectionState, streamId, state, Memory<byte>.Empty, true, cancellationToken, flushImmediately: true)
                            .ConfigureAwait(false);
                        break;
                    }

                    sent += await EmitDataAsync(connectionState, streamId, state, buffer.AsMemory(0, n), false, cancellationToken, flushImmediately: true)
                        .ConfigureAwait(false);
                }
            }
            finally
            {
                Http2WireBufferPool.Shared.Return(buffer);
            }

            await limited.Finish().ConfigureAwait(false);
            return sent;
        }

        var plan = Http2Helper.PlanDataBatch(aligned, long.MaxValue, int.MaxValue);
        var wire = plan.Wire > 0 && plan.Wire <= MaxCoalescedFrameBytes ? plan.Wire : readCap;
        // The response HEADERS leave in the same transport write as the first DATA frame when the origin has already
        // delivered body bytes, so the head does not pay a transport write, a TLS record, and on a lossy path a whole extra
        // datagram the client must take serially before it has anything. Only bytes already in the origin buffer are read,
        // and only when the send window is already open, so the head never waits on the socket or on credit: a chunked,
        // bodiless, or not-yet-delivered body, or a peer still opening its window, flushes its head immediately as before.
        var headFrames = HeaderFramesLength(hpackLength, maxFrame);
        // The first DATA frame takes what the origin has already buffered, capped by the room the head leaves in the bucket.
        // Those bytes read synchronously, so the head never waits on the socket, and a shorter mid-body frame is legal HTTP/2
        // that the next batch simply continues. A batch below the DATA batcher's floor is not worth the coalesce: a frame
        // that small trains the peer onto tiny window increments.
        var room = MaxCoalescedFrameBytes - headFrames - 9;
        var buffered = origin.Stream.UnreadCount;
        var firstPayload = room > 0
            ? (int)Math.Min(Math.Min(buffered, room), headers.ContentLength)
            : 0;
        if (firstPayload < Http2FlowController.PartialDataFrameFloor
            || connectionState.ClientSendFlow.AvailableSendCredit(streamId) < firstPayload)
        {
            firstPayload = 0;
        }

        if (firstPayload == 0)
        {
            EnqueueBlock(connectionState, streamId, block.AsSpan(0, hpackLength), endStream: false);
            var plain = Http2WireBufferPool.Shared.Rent(wire);
            try
            {
                sent += await WriteLengthBodyAsync(origin, connectionState, streamId, state, headers.ContentLength, aligned,
                        plan.Payload, plan.Payload, plain, 0, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                Http2WireBufferPool.Shared.Return(plain);
            }

            return sent;
        }

        var framed = Http2WireBufferPool.Shared.Rent(Math.Max(headFrames + 9 + firstPayload, wire));
        try
        {
            var headWritten = WriteHeaderFrames(framed, block.AsSpan(0, hpackLength), endStream: false, maxFrame, streamId);
            sent += await WriteLengthBodyAsync(origin, connectionState, streamId, state, headers.ContentLength, aligned,
                    firstPayload, plan.Payload, framed, headWritten, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            Http2WireBufferPool.Shared.Return(framed);
        }

        return sent;
    }

    /// <summary>Wire length of the <c>HEADERS</c> frame and any <c>CONTINUATION</c> frames for a block.</summary>
    private static int HeaderFramesLength(int hpackLength, int maxFrame)
    {
        var frames = Math.Max(1, (hpackLength + maxFrame - 1) / maxFrame);
        return hpackLength + (9 * frames);
    }

    /// <summary>
    ///     DATA frames per bulk ping-pong slot. One slot is four TLS-aligned DATA frames
    ///     (<c>4 × (9 + 16,353) = 65,448</c> wire bytes), which is exactly one TLS 1.3 transport write
    ///     (four 16,384-byte ciphertext records) and still fits the shared pool's 64 KiB small-object bucket,
    ///     so it never reaches the large-object heap. While one slot is being written, the other is filled from the origin.
    /// </summary>
    private const int BulkSlotFrames = 4;
    private const int DataFrameHeaderBytes = 9;

    /// <summary>Bulk ping-pong slot buffers rented from the pool (tests assert rents balance returns).</summary>
    private static long bulkSlotRents;
    internal static long BulkSlotRents => Volatile.Read(ref bulkSlotRents);

    /// <summary>Bulk ping-pong slot buffers returned to the pool.</summary>
    private static long bulkSlotReturns;
    internal static long BulkSlotReturns => Volatile.Read(ref bulkSlotReturns);

    /// <summary>
    ///     Reads the origin body into TLS-aligned DATA batches, handing each batch's buffer straight to
    ///     <see cref="Http2FrameWriter" /> as it fills, so the read for batch <c>n+1</c> overlaps the
    ///     socket write of batch <c>n</c>.
    ///     <paramref name="headWritten" /> is the length of the response HEADERS frames already laid into
    ///     <paramref name="framed" />, which the first batch writes out ahead of its own frames, and
    ///     <paramref name="firstBatchPayload" /> caps that first batch so both still fit one rented buffer.
    /// </summary>
    private static async Task<int> WriteLengthBodyAsync(
        TcpServerConnection origin,
        Http2ConnectionState connectionState,
        int streamId,
        Http2StreamState state,
        long contentLength,
        int framePayload,
        int firstBatchPayload,
        int batchPayload,
        byte[] framed,
        int headWritten,
        CancellationToken cancellationToken)
    {
        if (framePayload <= 0)
            framePayload = 16384;
        if (batchPayload <= 0)
            batchPayload = framePayload;

        var sent = 0;
        var remaining = contentLength;
        var flow = connectionState.ClientSendFlow;
        var writer = Writer(connectionState);
        ThrowIfWriterFaulted(connectionState, writer);
        // A slot is a whole TLS record group, so the batch payload per slot stops at four frames.
        var slotPayload = Math.Min(batchPayload, BulkSlotFrames * framePayload);

        var first = new BulkBatchSlot();
        var second = new BulkBatchSlot();
        var slots = new[] { first, second };
        // The caller's buffer already holds the response HEADERS frames (when the head could be coalesced),
        // so the first batch fills it instead of a slot. Its write is awaited before this method returns,
        // because the caller returns that buffer to the pool.
        var head = new BulkBatchSlot(framed, ownsBuffer: false);
        var rotate = 0;
        var prefix = headWritten;
        var payloadCap = firstBatchPayload;
        try
        {
            var next = head;
            while (remaining > 0)
            {
                if (ResponseAborted(state))
                    return sent;

                var slot = next;
                next = null;
                if (slot == null)
                {
                    slot = slots[rotate];
                    rotate ^= 1;
                    payloadCap = slotPayload;
                    // Reuse only after the writer has finished the previous batch in this slot: that is the
                    // whole point of the pair, and reusing early would hand live bytes to the socket.
                    if (slot.Enqueued)
                        await slot.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                else if (slot == head)
                {
                    // The head's buffer carries HEADERS frames; the first batch appends after them.
                    payloadCap = firstBatchPayload;
                }

                var want = (int)Math.Min(payloadCap, remaining);
                var reserved = flow.TryReservePartial(streamId, want);
                if (reserved == 0)
                {
                    connectionState.SessionlessH2H1?.ObserveClientBackpressure();
                    var waitFor = Math.Min(want, Http2FlowController.PartialDataFrameFloor);
                    if (waitFor <= 0)
                        waitFor = 1;
                    await flow.ReserveAsync(streamId, waitFor, cancellationToken).ConfigureAwait(false);
                    reserved = waitFor;
                }

                // Reset after the wait, never before: Reset clears the slot's completion, and a slot whose
                // previous write is still in flight must keep it until that write signals.
                slot.Reset(slotPayload + (DataFrameHeaderBytes * BulkSlotFrames));

                var buffer = slot.Buffer!;
                var cursor = prefix;
                var produced = 0;
                while (produced < reserved)
                {
                    var take = Math.Min(framePayload, reserved - produced);
                    var end = remaining - produced == take;
                    var flags = end ? Http2FrameFlag.EndStream : (Http2FrameFlag)0;
                    Http2FrameHeader.Write(buffer.AsSpan(cursor), take, Http2FrameType.Data, flags, streamId);
                    cursor += 9;
                    var got = 0;
                    while (got < take)
                    {
                        var n = await origin.Stream.ReadAsync(buffer.AsMemory(cursor + got, take - got), cancellationToken)
                            .ConfigureAwait(false);
                        if (n == 0)
                            throw new IOException("HTTP/1 origin response body ended early.");
                        got += n;
                    }

                    cursor += take;
                    produced += take;
                }

                // Ownership of the slot's buffer stays with the slot (the completion keeps the writer from
                // returning it), so the loop can refill it the moment the write finishes.
                slot.Enqueue(writer, cursor);
                ThrowIfWriterFaulted(connectionState, writer);
                prefix = 0;
                remaining -= produced;
                sent += produced;
            }

            return sent;
        }
        finally
        {
            // Every batch already handed over is still owned by its slot; wait for the socket write before
            // the buffers go back to the pool. A timed-out drain keeps the buffer out of the pool rather
            // than handing live bytes to the next renter.
            foreach (var slot in slots)
            {
                if (await slot.TryDrainAsync().ConfigureAwait(false))
                    slot.Release();
            }

            // The first batch used the caller's buffer; only its write is awaited here.
            await head.TryDrainAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     One buffer of the bulk ping-pong pair: the framed DATA batch it holds, plus the completion the
    ///     frame writer signals once the socket write of that batch finished.
    /// </summary>
    private sealed class BulkBatchSlot : Http2FrameWriter.IBatchWriteCompletion, IValueTaskSource<bool>
    {
        private readonly bool ownsBuffer;
        private Http2FrameWriter? writer;
        // A class-held core: ValueTask<bool> takes the slot itself as the source, so no boxing per wait.
        private ManualResetValueTaskSourceCore<bool> written;

        public BulkBatchSlot()
            : this(null, ownsBuffer: true)
        {
        }

        public BulkBatchSlot(byte[]? buffer, bool ownsBuffer)
        {
            this.ownsBuffer = ownsBuffer;
            Buffer = buffer;
            // Completions are signalled outside every writer lock with socket ownership already released;
            // resume the body pump inline instead of paying a thread-pool hop per written slot.
            written.RunContinuationsAsynchronously = false;
        }

        /// <summary>The framed batch this slot currently owns, or <see langword="null" /> before its first rent.</summary>
        public byte[]? Buffer { get; private set; }

        /// <summary>True while a batch from this slot is queued or being written.</summary>
        public bool Enqueued { get; private set; }

        /// <summary>Prepares the slot for a new batch, renting <paramref name="rentBytes" /> when it has no buffer.</summary>
        public void Reset(int rentBytes)
        {
            written.Reset();
            Enqueued = false;
            if (Buffer == null && ownsBuffer)
            {
                Buffer = Http2WireBufferPool.Shared.Rent(Math.Max(rentBytes, 1));
                Interlocked.Increment(ref bulkSlotRents);
            }
        }

        /// <summary>Hands the framed batch to the writer; the completion releases the slot.</summary>
        public void Enqueue(Http2FrameWriter writer, int length)
        {
            Enqueued = true;
            this.writer = writer;
            writer.EnqueueRentedSlice(Buffer!, 0, length, flushImmediately: false, completeBatch: true,
                completion: this);
        }

        /// <summary>Waits for the in-flight batch before this slot is refilled.</summary>
        public Task WaitAsync(CancellationToken cancellationToken) =>
            new ValueTask<bool>(this, written.Version).AsTask().WaitAsync(cancellationToken);

        /// <summary>
        ///     Waits for the in-flight batch with a bounded wait, for the cleanup path. Returns
        ///     <see langword="false" /> when the write never completed, so the caller keeps the buffer out of
        ///     the pool instead of recycling bytes that may still be in use.
        /// </summary>
        public async ValueTask<bool> TryDrainAsync()
        {
            if (!Enqueued)
                return true;

            try
            {
                await new ValueTask<bool>(this, written.Version).AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                Enqueued = false;
                return true;
            }
            catch (TimeoutException)
            {
                return false;
            }
            catch (Exception)
            {
                Enqueued = false;
                return true;
            }
        }

        public void OnBatchWritten()
        {
            if (writer?.WriterFault is { } fault)
                written.SetException(fault);
            else
                written.SetResult(true);
        }

        /// <summary>Returns this slot's rented buffer to the pool once its batch is known to be written.</summary>
        public void Release()
        {
            if (!ownsBuffer || Buffer == null)
                return;
            Http2WireBufferPool.Shared.Return(Buffer);
            Buffer = null;
            Interlocked.Increment(ref bulkSlotReturns);
        }

        public bool GetResult(short token) => written.GetResult(token);

        public ValueTaskSourceStatus GetStatus(short token) => written.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags) => written.OnCompleted(continuation, state, token, flags);
    }

    private static void EnsureResponseFlow(Http2ConnectionState connectionState, Http2StreamState state)
    {
        if (!state.SessionlessUntracked || state.SessionlessFlowRegistered)
            return;

        connectionState.ClientSendFlow.RegisterStream(state.StreamId);
        state.SessionlessFlowRegistered = true;
    }

    internal static bool CancelBodiless(Http2ConnectionState connectionState, int streamId, out Http2StreamState? state)
    {
        if (!connectionState.TryRemoveBodiless(streamId, out state) || state == null)
            return false;

        state.IsReset = true;
        state.CompleteAndDrainRequestBodyChannel();
        state.Cancellation.Cancel();
        return true;
    }

    private static void FinishStream(Http2ConnectionState connectionState, Http2StreamState state,
        ConcurrentDictionary<int, byte> syntheticStreams)
    {
        syntheticStreams.TryRemove(state.StreamId, out _);
        if (state.SessionlessUntracked)
        {
            connectionState.ReleaseBodiless(state.StreamId);
            if (state.SessionlessFlowRegistered)
                connectionState.ClientSendFlow.RemoveStream(state.StreamId);
            state.RequestClosed = true;
            state.ResponseClosed = true;
            if (System.Threading.Interlocked.CompareExchange(ref state.FinalizedFlag, 1, 0) == 0)
                connectionState.ReturnStreamState(state);
            return;
        }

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
        if (context.DestinationHoisted && context.HoistedHost != null)
        {
            target = new Target
            {
                Host = context.HoistedHost,
                Port = context.HoistedPort,
                Https = context.HoistedHttps,
                UseDestinationHost = context.HoistedUseDestinationHost,
                RouteId = context.HoistedRouteId,
                ClusterId = context.HoistedClusterId,
                Transforms = context.HoistedTransforms,
            };
            return true;
        }

        var server = context.Server;
        var reverse = server.ReverseProxy;
        if (reverse != null && ReverseProxyFastPath.TryGetFlatCluster(reverse, out var route, out var cluster))
        {
            var snapshot = reverse.ClusterManager?.Snapshot;
            if (snapshot != null)
            {
                var picked = ReverseProxyFastPath.SelectFlatInFlight(cluster, snapshot,
                    context.InFlight, ref context.RoundRobin);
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

    private static TcpServerConnection? TryRent(H2H1BridgeContext context, in Target target, bool noCache)
    {
        if (noCache)
            return null;

        var server = context.Server;
        if (!server.TcpConnectionFactory.TryRentPooled(server, ResolvePoolKey(context, target), SslExtensions.Http11ProtocolAsList,
                out var rented) || rented == null)
            return null;

        if (!rented.Stream.IsClosed && !rented.Stream.IsWriteClosed && rented.Stream.UnreadCount == 0)
            return rented;

        _ = server.TcpConnectionFactory.Release(rented, true);
        return null;
    }

    private static string ResolvePoolKey(H2H1BridgeContext context, in Target target)
    {
        if (context.DestinationHoisted)
        {
            var hoisted = context.HoistedPoolKey;
            if (hoisted != null)
                return hoisted;
        }

        var key = PoolKey(context, target);
        if (context.DestinationHoisted)
            Interlocked.CompareExchange(ref context.HoistedPoolKey, key, null);
        return context.HoistedPoolKey ?? key;
    }

    private static void RememberPoolKey(H2H1BridgeContext context, in Target target, TcpServerConnection origin)
    {
        if (target.DestinationId != null)
            return;

        if (context.EndPoint is TransparentBaseProxyEndPoint transparent)
        {
            transparent.CachedHttp11PoolKey = origin.CacheKey;
            transparent.CachedHttp11PoolIsHttps = target.Https;
        }

        if (context.DestinationHoisted)
            context.HoistedPoolKey = origin.CacheKey;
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

    private static Wired BuildWire(H2H1DecodedRequest decoded, ReadOnlySpan<byte> body, Target target, H2H1BridgeContext context,
        int reserveTail = 0, bool chunked = false)
    {
        var method = decoded.Method.Length == 0 ? "GET" : decoded.Method;
        var path = decoded.PathSpan;
        var authority = decoded.AuthoritySpan;
        var cap = method.Length + path.Length + authority.Length + decoded.LineLength + body.Length + reserveTail + 96;
        var buffer = Http2WireBufferPool.Shared.Rent(Math.Max(cap, 128));
        var written = 0;
        written += Encoding.ASCII.GetBytes(method, buffer.AsSpan(written));
        buffer[written++] = (byte)' ';
        var targetOffset = written;
        path.CopyTo(buffer.AsSpan(written));
        written += path.Length;
        var targetLength = written - targetOffset;
        written += Encoding.ASCII.GetBytes(" HTTP/1.1\r\n", buffer.AsSpan(written));
        var hostOffset = -1;
        var hostLength = 0;
        if (!decoded.SawHost && authority.Length > 0)
        {
            written += Encoding.ASCII.GetBytes("Host: ", buffer.AsSpan(written));
            hostOffset = written;
            authority.CopyTo(buffer.AsSpan(written));
            written += authority.Length;
            hostLength = written - hostOffset;
            buffer[written++] = (byte)'\r';
            buffer[written++] = (byte)'\n';
        }

        decoded.Lines.AsSpan(0, decoded.LineLength).CopyTo(buffer.AsSpan(written));
        written += decoded.LineLength;
        if (chunked)
            written += Encoding.ASCII.GetBytes("Transfer-Encoding: chunked\r\n", buffer.AsSpan(written));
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
                clientIp, trusted, decoded.Authority, authority.Length > 0);
            if (!requestPatch.IsEmpty)
            {
                var dest = Http2WireBufferPool.Shared.Rent(headLength + requestPatch.EstimateExtra() + body.Length + 32);
                var spliced = requestPatch.Write(dest, buffer.AsSpan(0, headLength), headLength, body, body.Length, 0);
                if (spliced >= 0)
                {
                    Http2WireBufferPool.Shared.Return(buffer);
                    return new Wired { Buffer = dest, Length = spliced, ResponsePatch = responsePatch };
                }

                Http2WireBufferPool.Shared.Return(dest);
            }
        }

        if (body.Length > 0)
        {
            if (buffer.Length < written + body.Length)
            {
                var bigger = Http2WireBufferPool.Shared.Rent(written + body.Length);
                buffer.AsSpan(0, written).CopyTo(bigger);
                Http2WireBufferPool.Shared.Return(buffer);
                buffer = bigger;
            }

            body.CopyTo(buffer.AsSpan(written));
            written += body.Length;
        }

        return new Wired { Buffer = buffer, Length = written, ResponsePatch = responsePatch };
    }

    internal static bool TryReserveResponse(Http2ConnectionState connectionState, Http2StreamState state, int bytes)
    {
        if (bytes <= 0)
            return true;
        if (!state.SessionlessUntracked)
            return connectionState.ClientSendFlow.TryReserve(state.StreamId, bytes);
        if (connectionState.ClientSendFlow.TryReserveEphemeral(bytes))
            return true;
        if (!state.SessionlessFlowRegistered)
        {
            connectionState.ClientSendFlow.RegisterStream(state.StreamId);
            state.SessionlessFlowRegistered = true;
        }

        return connectionState.ClientSendFlow.TryReserve(state.StreamId, bytes);
    }

    /// <summary>
    ///     Dual-listen HTTP/3 advertises Alt-Svc on the HTTP/2 response. The session path does that in
    ///     the client handler; this path never builds a session, so the header is appended to the HPACK block.
    /// </summary>
    private static byte[] WithClientAltSvc(Http2ConnectionState connectionState, byte[] block, ref int length, out byte[]? grown)
    {
        grown = null;
        if (TryAppendClientAltSvc(connectionState, block, ref length))
            return block;

        var start = length;
        grown = Http2WireBufferPool.Shared.Rent(length + 96);
        if (length > 0)
            block.AsSpan(0, length).CopyTo(grown);
        if (!TryAppendClientAltSvc(connectionState, grown, ref length))
            length = start;
        return grown;
    }

    private static void ReturnAltSvc(byte[]? grown)
    {
        if (grown != null)
            Http2WireBufferPool.Shared.Return(grown);
    }

    private static bool TryAppendClientAltSvc(Http2ConnectionState connectionState, Span<byte> hpackRoom, ref int length)
    {
        if ((uint)length > (uint)hpackRoom.Length)
            return true;
        if (connectionState.SessionlessH2H1?.EndPoint is not TransparentProxyEndPoint { EnableHttp3: true } endpoint)
            return true;
        if (endpoint.AltSvc is { Enabled: false })
            return true;
        if (length > 0 && hpackRoom.Slice(0, length).IndexOf("alt-svc"u8) >= 0)
            return true;

        var value = endpoint.ClientAltSvcValue;
        var valueLength = Encoding.ASCII.GetByteCount(value);
        if (valueLength is <= 0 or > 96)
            return true;

        Span<byte> valueBytes = stackalloc byte[96];
        Encoding.ASCII.GetBytes(value, valueBytes);
        var encodedValue = valueBytes.Slice(0, valueLength);
        // Literal header without indexing, new name: 0x00, raw "alt-svc", raw value.
        var need = 2 + 7 + 1 + encodedValue.Length;
        if (length > hpackRoom.Length - need)
            return false;

        var dest = hpackRoom.Slice(length);
        dest[0] = 0x00;
        dest[1] = 7;
        "alt-svc"u8.CopyTo(dest.Slice(2));
        dest[9] = (byte)encodedValue.Length;
        encodedValue.CopyTo(dest.Slice(10));
        length += need;
        return true;
    }

    private static bool TryEmitCoalesced(
        TcpServerConnection origin,
        Http2ConnectionState connectionState,
        Http2StreamState state,
        string method,
        HeaderWirePatch responsePatch,
        out int status,
        out int bytesOut,
        out bool canPool)
    {
        status = 0;
        bytesOut = 0;
        canPool = false;
        var streamId = state.StreamId;
        var unread = origin.Stream.UnreadCount;
        if (unread <= 0)
            return false;

        var maxFrame = MaxFrame(connectionState);
        // Parse the head into a buffer just large enough for the HPACK block, then rent exactly the framed
        // response. Sizing one buffer for head + body up front would either over-rent (and leave the shared
        // pool's 64 KiB bucket) or have to guess the HPACK length before parsing.
        var hpackCap = Math.Min(unread + 64, 16 * 1024);
        var buf = Http2WireBufferPool.Shared.Rent(9 + hpackCap);
        var head = H2H1HpackResponseReader.TryParseInline(origin.Stream.UnreadSpan, responsePatch, buf, 9, hpackCap);
        if (head.Kind != H2H1HpackResponseReader.InlineKind.Ok)
        {
            Http2WireBufferPool.Shared.Return(buf);
            return false;
        }

        var headOnly = method == "HEAD" || head.StatusCode is 204 or 304 || head.ContentLength == 0;
        if (head.IsInterim || head.IsChunked || head.ContentLength < 0 || head.HpackLength > maxFrame
            || (method == "HEAD" && head.ContentLength > 0)
            || (headOnly && head.ContentLength > 0 && method != "HEAD"))
        {
            Http2WireBufferPool.Shared.Return(buf);
            return false;
        }

        var hpackLen = head.HpackLength;
        if (!TryAppendClientAltSvc(connectionState, buf.AsSpan(9, hpackCap), ref hpackLen)
            || hpackLen > maxFrame)
        {
            Http2WireBufferPool.Shared.Return(buf);
            return false;
        }

        var bodyLen = headOnly ? 0 : (int)head.ContentLength;
        if (bodyLen > CoalescedResponseBytes || unread - head.Consumed < bodyLen)
        {
            Http2WireBufferPool.Shared.Return(buf);
            return false;
        }

        var frames = bodyLen == 0 ? 0 : (bodyLen + maxFrame - 1) / maxFrame;
        var total = 9 + hpackLen + bodyLen + (9 * frames);
        if (total > MaxCoalescedFrameBytes)
        {
            // A header block big enough to push the framed response past one pooled bucket: stream the body
            // instead, so this path never rents from the large-object heap.
            Http2WireBufferPool.Shared.Return(buf);
            return false;
        }

        if (total > buf.Length)
        {
            // Re-rent once for the exact framed size rather than sizing every call for the worst case.
            var exact = Http2WireBufferPool.Shared.Rent(total);
            buf.AsSpan(0, 9 + hpackLen).CopyTo(exact);
            Http2WireBufferPool.Shared.Return(buf);
            buf = exact;
        }

        if (bodyLen > 0 && !TryReserveResponse(connectionState, state, bodyLen))
        {
            Http2WireBufferPool.Shared.Return(buf);
            return false;
        }

        WriteFrame(buf, hpackLen, (byte)Http2FrameType.Headers,
            (byte)(Http2FrameFlag.EndHeaders | (bodyLen == 0 ? Http2FrameFlag.EndStream : 0)), streamId);
        if (bodyLen > 0)
        {
            // Headers and every DATA frame of the body go out as one coalesced transport write, so a
            // 64 KiB response no longer pays a socket write (and a TLS record) per 16 KiB frame.
            var body = origin.Stream.UnreadSpan.Slice(head.Consumed, bodyLen);
            var offset = 9 + hpackLen;
            var cursor = 0;
            while (cursor < bodyLen)
            {
                var chunk = Math.Min(maxFrame, bodyLen - cursor);
                var last = cursor + chunk >= bodyLen;
                WriteFrame(buf.AsSpan(offset), chunk, (byte)Http2FrameType.Data,
                    (byte)(last ? Http2FrameFlag.EndStream : 0), streamId);
                offset += 9;
                body.Slice(cursor, chunk).CopyTo(buf.AsSpan(offset));
                offset += chunk;
                cursor += chunk;
            }
        }

        origin.Stream.ConsumeUnread(head.Consumed + bodyLen);
        var writer = Writer(connectionState);
        writer.EnqueueRented(buf, total, flushImmediately: true);
        AbortOnWriterFault(connectionState, writer);
        status = head.StatusCode;
        bytesOut = bodyLen;
        canPool = !head.ConnectionClose;
        return true;
    }

    private static void WriteFrame(Span<byte> dest, int length, byte type, byte flags, int streamId)
    {
        dest[0] = (byte)((length >> 16) & 0xff);
        dest[1] = (byte)((length >> 8) & 0xff);
        dest[2] = (byte)(length & 0xff);
        dest[3] = type;
        dest[4] = flags;
        dest[5] = (byte)((streamId >> 24) & 0x7f);
        dest[6] = (byte)((streamId >> 16) & 0xff);
        dest[7] = (byte)((streamId >> 8) & 0xff);
        dest[8] = (byte)streamId;
    }

    private static async Task EnqueueHeadersAndBody(
        Http2ConnectionState connectionState,
        int streamId,
        Http2StreamState state,
        byte[] hpack,
        int hpackLength,
        byte[] body,
        int bodyLength,
        CancellationToken cancellationToken)
    {
        var flow = connectionState.ClientSendFlow;
        var reserved = bodyLength > 0 && flow.TryReserve(streamId, bodyLength);
        if (!reserved)
        {
            EnqueueBlock(connectionState, streamId, hpack.AsSpan(0, hpackLength), endStream: bodyLength == 0);
            if (bodyLength > 0)
            {
                var copy = new byte[bodyLength];
                body.AsSpan(0, bodyLength).CopyTo(copy);
                await EmitDataAsync(connectionState, streamId, state, copy, true, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        // HEADERS and the whole body live in one rented buffer, in frame order, and leave as one
        // contiguous transport write: no pair copy, no per-frame allocation, no writer coalesce pass.
        var maxFrame = MaxFrame(connectionState);
        var framed = FrameHeadersAndBody(streamId, hpack, hpackLength, body, bodyLength, maxFrame, out var framedLength);
        if (framed != null)
        {
            var writer = Writer(connectionState);
            writer.EnqueueRented(framed, framedLength, flushImmediately: true);
            ThrowIfWriterFaulted(connectionState, writer);
            return;
        }

        // A header block large enough to push the framed response past one pooled bucket: send HEADERS first and
        // then the body in window-sized DATA runs. Credit for the whole body is already reserved above, so
        // EmitDataAsync never waits here, and it frames each run into one pooled bucket — this path therefore
        // never rents from the large-object heap.
        EnqueueBlock(connectionState, streamId, hpack.AsSpan(0, hpackLength), endStream: false);
        await EmitDataAsync(connectionState, streamId, state, body.AsMemory(0, bodyLength), true, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    ///     Lays out the response HEADERS frame followed by DATA frames for <paramref name="body"/> in one
    ///     rented buffer. Caller must have reserved send-window credit for every body byte. Returns
    ///     <see langword="null" /> when the framed result would not fit <see cref="MaxCoalescedFrameBytes" />.
    /// </summary>
    private static byte[]? FrameHeadersAndBody(int streamId, byte[] hpack, int hpackLength, byte[] body,
        int bodyLength, int maxFrame, out int length)
    {
        length = 0;
        if (maxFrame < 16384)
            maxFrame = 16384;

        var headerFrames = Math.Max(1, (hpackLength + maxFrame - 1) / maxFrame);
        var dataFrames = bodyLength > 0 ? (bodyLength + maxFrame - 1) / maxFrame : 0;
        var total = hpackLength + (9 * headerFrames) + bodyLength + (9 * dataFrames);
        if (total > MaxCoalescedFrameBytes)
            return null;

        var buffer = Http2WireBufferPool.Shared.Rent(Math.Max(total, 9));

        var offset = 0;
        var cursor = 0;
        for (var i = 0; i < headerFrames; i++)
        {
            var chunk = Math.Min(maxFrame, hpackLength - cursor);
            var last = i == headerFrames - 1;
            Http2FrameHeader.Write(buffer.AsSpan(offset), chunk,
                i == 0 ? Http2FrameType.Headers : Http2FrameType.Continuation,
                last ? Http2FrameFlag.EndHeaders : (Http2FrameFlag)0,
                streamId);
            offset += 9;
            if (chunk > 0)
            {
                hpack.AsSpan(cursor, chunk).CopyTo(buffer.AsSpan(offset));
                offset += chunk;
                cursor += chunk;
            }
        }

        cursor = 0;
        for (var i = 0; i < dataFrames; i++)
        {
            var chunk = Math.Min(maxFrame, bodyLength - cursor);
            var last = i == dataFrames - 1;
            Http2FrameHeader.Write(buffer.AsSpan(offset), chunk, Http2FrameType.Data,
                last ? Http2FrameFlag.EndStream : (Http2FrameFlag)0, streamId);
            offset += 9;
            body.AsSpan(cursor, chunk).CopyTo(buffer.AsSpan(offset));
            offset += chunk;
            cursor += chunk;
        }

        length = offset;
        return buffer;
    }

    private static async Task<int> EmitDataAsync(
        Http2ConnectionState connectionState,
        int streamId,
        Http2StreamState state,
        ReadOnlyMemory<byte> body,
        bool endStream,
        CancellationToken cancellationToken,
        bool flushImmediately = false)
    {
        if (ResponseAborted(state))
            return 0;
        var flow = connectionState.ClientSendFlow;
        var max = MaxFrame(connectionState);
        var offset = 0;
        if (body.Length == 0)
        {
            if (endStream && !ResponseAborted(state))
            {
                var w = Writer(connectionState);
                Http2Helper.EnqueueDataFrames(w, streamId, ReadOnlyMemory<byte>.Empty, true, max);
                ThrowIfWriterFaulted(connectionState, w);
            }

            return 0;
        }

        while (offset < body.Length)
        {
            if (ResponseAborted(state))
                return offset;
            var writer = Writer(connectionState);
            ThrowIfWriterFaulted(connectionState, writer);
            var batch = Http2Helper.PlanDataBatch(max, body.Length - offset, int.MaxValue).Payload;
            var want = batch > 0 ? batch : max;
            if (want > body.Length - offset)
                want = body.Length - offset;
            var reserved = flow.TryReservePartial(streamId, want);
            if (reserved == 0)
            {
                connectionState.SessionlessH2H1?.Promotion.ObserveClientWindowStall();
                var waitFor = Math.Min(want, Http2FlowController.PartialDataFrameFloor);
                if (waitFor <= 0)
                    waitFor = 1;
                await flow.ReserveAsync(streamId, waitFor, cancellationToken).ConfigureAwait(false);
                reserved = waitFor;
            }

            var last = endStream && offset + reserved >= body.Length;
            Http2Helper.EnqueueDataFrames(writer, streamId, body.Slice(offset, reserved), last, max, flushImmediately);
            ThrowIfWriterFaulted(connectionState, writer);
            offset += reserved;
        }

        return body.Length;
    }

    private static async Task EmitStatusAsync(
        Http2ConnectionState connectionState, int streamId, int status, CancellationToken cancellationToken)
    {
        await EnsureClientSettingsAsync(connectionState, cancellationToken).ConfigureAwait(false);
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
        var writer = Writer(connectionState);
        writer.EnqueueRented(framed, length);
        AbortOnWriterFault(connectionState, writer);
    }

    private static byte[] FrameBlock(int streamId, ReadOnlySpan<byte> block, bool endStream, int maxFrame, out int length)
    {
        if (maxFrame < 16384)
            maxFrame = 16384;
        var frames = Math.Max(1, (block.Length + maxFrame - 1) / maxFrame);
        var buffer = Http2WireBufferPool.Shared.Rent(Math.Max(block.Length + (9 * frames), 9));
        length = WriteHeaderFrames(buffer, block, endStream, maxFrame, streamId);
        return buffer;
    }

    /// <summary>
    ///     Lays the <c>HEADERS</c> frame and any <c>CONTINUATION</c> frames for <paramref name="block" /> into
    ///     <paramref name="dest" /> and returns the bytes written, so a caller that is about to append DATA frames can
    ///     frame the header block into the same rented buffer instead of paying a transport write of its own.
    /// </summary>
    private static int WriteHeaderFrames(Span<byte> dest, ReadOnlySpan<byte> block, bool endStream, int maxFrame,
        int streamId)
    {
        // Every caller passes MaxFrame(connectionState) or a value it already clamped, so no re-clamp here.
        var frames = Math.Max(1, (block.Length + maxFrame - 1) / maxFrame);
        var offset = 0;
        var cursor = 0;
        for (var i = 0; i < frames; i++)
        {
            var chunk = Math.Min(maxFrame, block.Length - cursor);
            var last = i == frames - 1;
            Http2FrameHeader.Write(dest.Slice(offset), chunk,
                i == 0 ? Http2FrameType.Headers : Http2FrameType.Continuation,
                (last ? Http2FrameFlag.EndHeaders : (Http2FrameFlag)0) |
                (last && endStream ? Http2FrameFlag.EndStream : (Http2FrameFlag)0),
                streamId);
            offset += 9;
            if (chunk > 0)
            {
                block.Slice(cursor, chunk).CopyTo(dest.Slice(offset));
                offset += chunk;
                cursor += chunk;
            }
        }

        return offset;
    }

    /// <summary>
    ///     Responses at most this large stay one headers+data write. Larger bodies stream as DATA arrives.
    /// </summary>
    /// <remarks>
    ///     Bounded so the worst-case framed response still fits the shared pool's 65,536-byte small-object
    ///     bucket: <c>9 + MaxHpackBytes + 32 KiB body + one 9-byte header per 16 KiB frame</c>. Raising it to
    ///     the full 64 KiB body would rent past that bucket, and <see cref="ArrayPool{T}.Shared" /> answers such
    ///     a rent with a 128 KiB large-object buffer on every coalesced response — a measured RSS regression
    ///     against the per-frame stream it was meant to replace.
    /// </remarks>
    internal const int CoalescedResponseBytes = 32 * 1024;

    /// <summary>Largest HPACK block the inline parser is given room for; bounds the coalesced response rent.</summary>
    internal const int MaxHpackBytes = 16 * 1024;

    /// <summary>Largest framed response the coalesced path will build, kept inside one 64 KiB pooled bucket.</summary>
    internal const int MaxCoalescedFrameBytes = 64 * 1024;

    private static int MaxFrame(Http2ConnectionState connectionState)
    {
        var size = connectionState.ClientSettings.MaxFrameSize;
        return size >= 16384 ? size : 16384;
    }

    private static void AbortOnWriterFault(Http2ConnectionState connectionState, Http2FrameWriter writer)
    {
        if (writer.WriterFault is { } fault)
            connectionState.AbortForWriterFault(fault);
    }

    private static void ThrowIfWriterFaulted(Http2ConnectionState connectionState, Http2FrameWriter writer)
    {
        if (writer.WriterFault is not { } fault)
            return;
        connectionState.AbortForWriterFault(fault);
        ExceptionDispatchInfo.Capture(fault).Throw();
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
        ex is RetryableServerConnectionException or IOException or SocketException or ObjectDisposedException ||
        ex.InnerException is IOException or SocketException or ObjectDisposedException;

    private static void Record(
        H2H1BridgeContext context,
        string method,
        string? path,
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
            string.IsNullOrEmpty(method) ? "GET" : method,
            string.IsNullOrEmpty(path) ? "/" : path,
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
    internal H2H1InlinePromotion Promotion { get; init; } = H2H1InlinePromotion.Disabled;
    internal H2H1InlinePromotionGate PromotionGate { get; init; } = H2H1InlinePromotionGate.Disabled;

    internal void ObserveClientBackpressure()
    {
        Promotion.ObserveClientWindowStall();
        if (PromotionGate.ObserveClientWindowStall())
            StartInlineReactorForPromotion();
    }

    internal void ObserveClientWriteLatency(long elapsedMicroseconds)
    {
        Promotion.ObserveClientWriteLatency(elapsedMicroseconds);
        if (PromotionGate.ObserveClientWriteLatency(elapsedMicroseconds))
            StartInlineReactorForPromotion();
    }

    internal void ObserveStreamCompletion(long elapsedMicroseconds)
    {
        Promotion.ObserveStreamCompletion(elapsedMicroseconds);
        if (PromotionGate.ObserveStreamCompletion(elapsedMicroseconds))
            StartInlineReactorForPromotion();
    }

    private void StartInlineReactorForPromotion()
    {
        if (EndPoint is TransparentBaseProxyEndPoint transparent)
            Server.EnsureInlineH2ReactorFor(transparent);
    }

    /// <summary>
    ///     Reads the promotion state once per stream to select the path the next stream runs on. A promoted
    ///     connection selects the inline origin-pool path; every unpromoted connection stays on the current path.
    /// </summary>
    internal H2H1InlinePromotionPath SelectStreamPath() =>
        Promotion.IsPromoted ? H2H1InlinePromotionPath.Inline : H2H1InlinePromotionPath.Current;
    public int RoundRobin;
    public ConcurrentDictionary<string, long> InFlight { get; } = new();
    internal readonly H2H1DecodedRequest Decoded = new();
    internal bool DestinationHoisted;
    internal string? HoistedHost;
    internal int HoistedPort;
    internal bool HoistedHttps;
    internal bool HoistedUseDestinationHost;
    internal string? HoistedRouteId;
    internal string? HoistedClusterId;
    internal IReadOnlyList<TransformConfig>? HoistedTransforms;
    internal string? HoistedPoolKey;
}

internal sealed class H2H1InboundBody
{
    private static readonly byte[] FinalChunk = "0\r\n\r\n"u8.ToArray();

    /// <summary>Most framed bytes the origin pump takes in one transport write. The ring already hands whole
    ///     records, so a batch of this size is 64 KiB of body behind one socket write instead of sixteen
    ///     4 KiB writes; going wider only delays the first byte reaching the origin.</summary>
    private const int OriginPumpBatchBytes = 64 * 1024;

    /// <summary>
    ///     Framed bytes accumulated before the origin stream is flushed: three pump batches. Network writes
    ///     are unbuffered, so this only bounds SslStream record flushes; flushing per 64 KiB batch stalled
    ///     the pump on every batch and cost more than the record it sealed. Stream credit is granted per
    ///     batch regardless, so the client is never held back by this timer.
    /// </summary>
    private const int OriginFlushBytes = 3 * OriginPumpBatchBytes;

    private readonly byte[] _buffer;
    private readonly int _declared;
    private readonly bool _streaming;
    private readonly bool _chunked;
    private readonly H2H1InboundRing? _ring;
    private int _length;
    private int _readers;
    private int _declaredReturned;
    private int _releasePending;
    private readonly TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public H2H1InboundBody(int declared)
        : this(declared, streaming: false, chunked: false)
    {
    }

    private H2H1InboundBody(int declared, bool streaming, bool chunked)
    {
        _streaming = streaming;
        _chunked = chunked;
        if (streaming)
        {
            _declared = chunked ? 0 : Math.Max(declared, 0);
            _buffer = Array.Empty<byte>();
            // Backpressure-free: the connection reader must never await the origin, so the ring refuses
            // an append past its ceiling instead. The pump drains it as fast as the origin accepts.
            _ring = new H2H1InboundRing(chunked);
            _ready.TrySetResult(true);
            return;
        }

        _declared = declared < 0 ? 0 : declared;
        _buffer = Http2WireBufferPool.Shared.Rent(Math.Max(_declared, 1));
    }

    internal static H2H1InboundBody OpenStream() => new(0, streaming: true, chunked: true);

    internal static H2H1InboundBody OpenDeclaredStream(int declared) => new(declared, streaming: true, chunked: false);

    internal bool IsStreaming => _streaming;

    internal bool IsChunked => _chunked;

    /// <summary>Stream id for <see cref="DeferredStreamCredit"/>.</summary>
    internal int CreditStreamId;

    /// <summary>
    /// Grants stream WINDOW_UPDATE after a chunk is written to the origin.
    /// Arguments are stream id, byte count, and whether this is the final chunk.
    /// </summary>
    internal Func<int, int, bool, ValueTask>? DeferredStreamCredit;

    public ReadOnlyMemory<byte> Payload => _buffer.AsMemory(0, _length);

    public Task WaitAsync(CancellationToken cancellationToken) => _ready.Task.WaitAsync(cancellationToken);

    public bool TryAppend(ReadOnlySpan<byte> data, bool endStream)
    {
        if (_streaming)
        {
            if (_chunked)
                return _ring!.TryAppend(data, endStream);
            if (data.Length > _declared - _length)
                return false;
            if (endStream && _length + data.Length != _declared)
                return false;
            if (!_ring!.TryAppend(data, endStream))
                return false;
            _length += data.Length;
            return true;
        }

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

    public void Cancel()
    {
        _ready.TrySetCanceled();
        _ring?.Cancel();
        ReleaseUnread();
    }

    public void Return()
    {
        _ring?.Complete();
        ReleaseUnread();
    }

    private void ReleaseUnread()
    {
        if (_streaming)
        {
            // A running pump owns the slab until it exits: returning a segment it is writing from would
            // hand live bytes to the next renter. Hand the release to the pump's own exit instead.
            if (Volatile.Read(ref _readers) != 0)
            {
                Interlocked.Exchange(ref _releasePending, 1);
                return;
            }

            _ring!.Release();
            return;
        }

        if (_buffer.Length > 0 && Interlocked.Exchange(ref _declaredReturned, 1) == 0)
            Http2WireBufferPool.Shared.Return(_buffer);
    }

    /// <summary>Writes batches already queued. Does not wait for the HTTP/2 stream to end.</summary>
    internal async Task<(long Bytes, bool Ended)> WriteQueuedAsync(Stream destination, CancellationToken cancellationToken)
    {
        long total = 0;
        var ring = _ring!;
        Interlocked.Increment(ref _readers);
        try
        {
            while (ring.TryTakeBatch(OriginPumpBatchBytes, out var batch, out var payloadBytes, out var ended))
            {
                await destination.WriteAsync(batch, cancellationToken).ConfigureAwait(false);
                ring.Consume(batch.Length, payloadBytes);
                total += payloadBytes;
                if (ended)
                    return (total, true);
            }
        }
        finally
        {
            Interlocked.Decrement(ref _readers);
            if (Interlocked.Exchange(ref _releasePending, 0) != 0)
                ring.Release();
        }

        return (total, false);
    }

    /// <summary>
    ///     Writes the queued request body to the origin as HTTP/1.1 chunks. Every batch is already framed in
    ///     the ring, so this is one transport write per <see cref="OriginPumpBatchBytes" /> of body with no
    ///     framing copy, and the terminal chunk arrives inside the last batch instead of as an extra write.
    /// </summary>
    internal async Task<long> WriteChunksAsync(Stream destination, CancellationToken cancellationToken)
    {
        long total = 0;
        var sinceFlush = 0;
        var ring = _ring!;
        Interlocked.Increment(ref _readers);
        try
        {
            // Prime the pump: take the first batch, waiting if the body has not started arriving.
            ReadOnlyMemory<byte> batch;
            int payloadBytes;
            bool ended;
            while (!ring.TryTakeBatch(OriginPumpBatchBytes, out batch, out payloadBytes, out ended))
            {
                if (ring.IsCompleted)
                    break;

                await ring.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            // A body that completed before any batch arrived has nothing to relay; fall through to the
            // terminal-chunk write below.
            while (batch.Length > 0)
            {
                await destination.WriteAsync(batch, cancellationToken).ConfigureAwait(false);
                total += payloadBytes;
                sinceFlush += batch.Length;

                if (DeferredStreamCredit != null)
                    await DeferredStreamCredit(CreditStreamId, payloadBytes, ended).ConfigureAwait(false);

                if (ended || sinceFlush >= OriginFlushBytes)
                {
                    await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
                    sinceFlush = 0;
                }

                if (ended)
                {
                    // The terminal chunk was part of this batch; release it before returning.
                    ring.Consume(batch.Length, payloadBytes);
                    return total;
                }

                // Consume the just-written batch and take the next one under a single lock acquisition.
                if (ring.ConsumeAndTakeBatch(batch.Length, OriginPumpBatchBytes, out batch, out payloadBytes, out ended))
                    continue;

                // Nothing queued yet; the previous batch is already consumed. Wait for the next batch.
                if (ring.IsCompleted)
                    break;

                await ring.WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!ring.TryTakeBatch(OriginPumpBatchBytes, out batch, out payloadBytes, out ended))
                    break;
            }
        }
        catch
        {
            ring.Cancel();
            throw;
        }
        finally
        {
            Interlocked.Decrement(ref _readers);
            if (Interlocked.Exchange(ref _releasePending, 0) != 0)
                ring.Release();
        }

        await destination.WriteAsync(FinalChunk, cancellationToken).ConfigureAwait(false);
        await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
        if (DeferredStreamCredit != null)
            await DeferredStreamCredit(CreditStreamId, 0, true).ConfigureAwait(false);
        return total;
    }

    /// <summary>
    ///     Writes a declared-length request body to the origin as raw bytes, forwarding each batch as it
    ///     arrives instead of waiting for the whole body. The pump stops once the declared length is on the
    ///     wire; a body that ends early is a protocol error.
    /// </summary>
    internal async Task<long> WriteRawAsync(Stream destination, CancellationToken cancellationToken)
    {
        long total = 0;
        var sinceFlush = 0;
        var ring = _ring!;
        Interlocked.Increment(ref _readers);
        try
        {
            while (total < _declared)
            {
                if (!ring.TryTakeBatch(OriginPumpBatchBytes, out var batch, out var payloadBytes, out _))
                {
                    if (ring.IsCompleted)
                        break;

                    await ring.WaitAsync(cancellationToken).ConfigureAwait(false);
                    continue;
                }

                await destination.WriteAsync(batch, cancellationToken).ConfigureAwait(false);
                ring.Consume(batch.Length, payloadBytes);
                total += payloadBytes;
                sinceFlush += batch.Length;
                var ended = total >= _declared;

                if (DeferredStreamCredit != null)
                    await DeferredStreamCredit(CreditStreamId, payloadBytes, ended).ConfigureAwait(false);

                if (ended || sinceFlush >= OriginFlushBytes)
                {
                    await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
                    sinceFlush = 0;
                }
            }
        }
        catch
        {
            ring.Cancel();
            throw;
        }
        finally
        {
            Interlocked.Decrement(ref _readers);
            if (Interlocked.Exchange(ref _releasePending, 0) != 0)
                ring.Release();
        }

        if (total != _declared)
            throw new IOException("HTTP/2 request body ended before content-length.");
        return total;
    }
}

internal sealed class H2H1DecodedRequest : IHeaderListener
{
    /// <inheritdoc />
    public bool RetainsHeaderBuffers => false;
    private byte[] _lines = Http2WireBufferPool.Shared.Rent(256);
    private byte[] _pseudo = Http2WireBufferPool.Shared.Rent(128);
    private int _pseudoLength;
    public string Method { get; private set; } = string.Empty;
    public string Path => PathLength == 0 ? string.Empty : Encoding.UTF8.GetString(_pseudo, PathOffset, PathLength);
    public string Authority => AuthorityLength == 0 ? string.Empty : Encoding.UTF8.GetString(_pseudo, AuthorityOffset, AuthorityLength);
    public ReadOnlySpan<byte> PathSpan => PathLength == 0 ? "/"u8 : _pseudo.AsSpan(PathOffset, PathLength);
    public ReadOnlySpan<byte> AuthoritySpan => _pseudo.AsSpan(AuthorityOffset, AuthorityLength);
    public int PathOffset { get; private set; }
    public int PathLength { get; private set; }
    public int AuthorityOffset { get; private set; }
    public int AuthorityLength { get; private set; }
    public bool IsHttps { get; private set; }
    public string Scheme { get; private set; } = string.Empty;
    public string? Protocol { get; private set; }
    public long ContentLength { get; private set; } = -1;
    public bool SawHost { get; private set; }
    public string? RstReason { get; private set; }
    public bool HasMethod => Method.Length > 0;
    public int LineLength { get; private set; }
    public byte[] Lines => _lines;

    public void Reset()
    {
        Method = string.Empty;
        Scheme = string.Empty;
        Protocol = null;
        ContentLength = -1;
        SawHost = false;
        RstReason = null;
        LineLength = 0;
        PathOffset = 0;
        PathLength = 0;
        AuthorityOffset = 0;
        AuthorityLength = 0;
        IsHttps = false;
        _pseudoLength = 0;
    }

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
        if (ContentLength < 0)
            return true;
        return ContentLength <= int.MaxValue;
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
        if (name.SequenceEqual(":method"u8))
            Method = InternMethod(value);
        else if (name.SequenceEqual(":path"u8))
        {
            var (offset, length) = CopyPseudo(value);
            PathOffset = offset;
            PathLength = length;
        }
        else if (name.SequenceEqual(":authority"u8))
        {
            var (offset, length) = CopyPseudo(value);
            AuthorityOffset = offset;
            AuthorityLength = length;
        }
        else if (name.SequenceEqual(":scheme"u8))
        {
            IsHttps = value.SequenceEqual("https"u8);
            if (value.SequenceEqual("https"u8))
                Scheme = "https";
            else if (value.SequenceEqual("http"u8))
                Scheme = "http";
            else
                Scheme = Encoding.UTF8.GetString(value);
        }
        else if (name.SequenceEqual(":protocol"u8))
            Protocol = Encoding.UTF8.GetString(value);
        else
            RstReason = "HTTP/2 pseudo-header is not recognized.";
    }

    private (int Offset, int Length) CopyPseudo(ReadOnlySpan<byte> value)
    {
        if (_pseudo.Length - _pseudoLength < value.Length)
        {
            var next = Http2WireBufferPool.Shared.Rent(Math.Max(_pseudo.Length * 2, _pseudoLength + value.Length));
            _pseudo.AsSpan(0, _pseudoLength).CopyTo(next);
            Http2WireBufferPool.Shared.Return(_pseudo);
            _pseudo = next;
        }

        var offset = _pseudoLength;
        value.CopyTo(_pseudo.AsSpan(_pseudoLength));
        _pseudoLength += value.Length;
        return (offset, value.Length);
    }

    private static string InternMethod(ReadOnlySpan<byte> value)
    {
        if (value.SequenceEqual("GET"u8)) return "GET";
        if (value.SequenceEqual("HEAD"u8)) return "HEAD";
        if (value.SequenceEqual("POST"u8)) return "POST";
        if (value.SequenceEqual("PUT"u8)) return "PUT";
        if (value.SequenceEqual("DELETE"u8)) return "DELETE";
        if (value.SequenceEqual("OPTIONS"u8)) return "OPTIONS";
        if (value.SequenceEqual("CONNECT"u8)) return "CONNECT";
        if (value.SequenceEqual("PATCH"u8)) return "PATCH";
        return Encoding.UTF8.GetString(value);
    }

    private void Append(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value)
    {
        var need = name.Length + value.Length + 4;
        if (_lines.Length - LineLength < need)
        {
            var next = Http2WireBufferPool.Shared.Rent(Math.Max(_lines.Length * 2, LineLength + need));
            _lines.AsSpan(0, LineLength).CopyTo(next);
            Http2WireBufferPool.Shared.Return(_lines);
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
