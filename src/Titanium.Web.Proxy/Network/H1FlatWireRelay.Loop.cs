using System;
using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Web.Proxy.Diagnostics;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Extensions;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Tcp;
using Titanium.Web.Proxy.Routing;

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

        if (endPoint is TransparentBaseProxyEndPoint { ForwardHost.Length: > 0 } transparent)
            return connectRequest == null && ForwardTargetIsStable(server, endPoint, transparent);

        if (connectRequest != null)
        {
            var (host, port) = connectRequest.GetOriginHostPort(443);
            return host.Length > 0 && port > 0;
        }

        return endPoint is ExplicitProxyEndPoint;
    }

    internal static async Task<H1FlatLoopResult> RunAsync(
        ProxyServer server,
        ProxyEndPoint endPoint,
        HttpClientStream client,
        ConnectRequest? connectRequest,
        bool originIsHttps,
        CancellationToken cancellationToken)
    {
        var mode = ResolveMode(endPoint, connectRequest, originIsHttps);
        TcpServerConnection? origin = null;
        string? poolKey = null;
        string? poolHost = null;
        var poolPort = 0;
        var poolHttps = false;
        long started = 0;
        try
        {
            while (true)
            {
                started = Stopwatch.GetTimestamp();
                var request = await ReadRequestAsync(client, cancellationToken).ConfigureAwait(false);
                if (request.Closed)
                    return H1FlatLoopResult.Closed;
                if (request.Handoff)
                {
                    NoteHandoff();
                    return H1FlatLoopResult.Handoff;
                }

                var message = client.UnreadSpan;
                var destination = ResolveDestination(server, endPoint, mode, connectRequest, originIsHttps, message, request.Head);
                if (destination.Handoff)
                {
                    NoteHandoff();
                    return H1FlatLoopResult.Handoff;
                }

                if (request.Head.ContentLength > MaxFlatBodyBytes)
                {
                    NoteHandoff();
                    return H1FlatLoopResult.Handoff;
                }

                var bodyLength = request.Head.ContentLength < 0 ? 0 : (int)request.Head.ContentLength;
                var buffered = await BufferBodyAsync(client, request.Head.HeadLength + bodyLength, cancellationToken)
                    .ConfigureAwait(false);
                if (!buffered.Ok)
                    return H1FlatLoopResult.Closed;

                request.PrefixLength = buffered.PrefixLength;
                request.Tail = buffered.Tail;
                request.TailLength = buffered.TailLength;
                try
                {
                    var exchanged = await ExchangeOnceAsync(
                        server, endPoint, client, request, destination, origin, poolKey, poolHost, poolPort, poolHttps,
                        started, cancellationToken).ConfigureAwait(false);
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
            NoteFlatExchange(server, 0, nameof(Abstractions.Diagnostics.ForwarderError.None), started);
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
        long started,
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
                (origin, fromPool) = await AcquireOriginAsync(
                    server, endPoint, client, destination, poolKey, attempt > 0, cancellationToken).ConfigureAwait(false);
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
                await WriteWireRequestAsync(
                    origin.Stream.Transport,
                    client.UnreadMemory.Slice(0, request.PrefixLength),
                    tail,
                    request.Head,
                    destination.Rewrite,
                    cancellationToken).ConfigureAwait(false);

                var headRead = await ReadResponseHeadAsync(origin.Stream, cancellationToken).ConfigureAwait(false);
                if (headRead.Kind == OriginReadKind.Stale && attempt == 0 && fromPool && request.Head.IsIdempotent)
                {
                    await server.TcpConnectionFactory.Release(origin, true).ConfigureAwait(false);
                    origin = null;
                    fromPool = false;
                    continue;
                }

                if (headRead.Kind != OriginReadKind.Ready)
                {
                    await server.TcpConnectionFactory.Release(origin, true).ConfigureAwait(false);
                    origin = null;
                    NoteFlatExchange(server, 0, nameof(Abstractions.Diagnostics.ForwarderError.Other), started);
                    await WriteStatusAsync(client.Transport, 502, cancellationToken).ConfigureAwait(false);
                    return new ExchangeStep { Result = H1FlatLoopResult.Closed };
                }

                responseStarted = true;
                var outcome = await ContinueResponseAsync(
                    origin.Stream, client.Transport, headRead.Head, request.Head.IsHead, cancellationToken)
                    .ConfigureAwait(false);
                var cacheKey = origin.CacheKey;
                var pool = outcome.Kind == OriginReadKind.Ready
                           && !outcome.Head.CloseAfter
                           && !outcome.CloseClient
                           && origin.Stream.UnreadCount == 0
                           && !origin.Stream.IsClosed;
                await server.TcpConnectionFactory.Release(origin, !pool).ConfigureAwait(false);
                origin = null;
                if (outcome.Kind != OriginReadKind.Ready)
                {
                    await WriteStatusAsync(client.Transport, 502, cancellationToken).ConfigureAwait(false);
                    return new ExchangeStep { PoolKey = cacheKey, Result = H1FlatLoopResult.Closed };
                }

                NoteFlatExchange(server, outcome.Head.StatusCode, nameof(Abstractions.Diagnostics.ForwarderError.None), started);
                return new ExchangeStep
                {
                    PoolKey = cacheKey,
                    Result = outcome.CloseClient ? H1FlatLoopResult.Closed : null,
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
                    NoteFlatExchange(server, 0, nameof(Abstractions.Diagnostics.ForwarderError.Other), started);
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
        CancellationToken cancellationToken)
    {
        if (!noCache && poolKey != null
            && server.TcpConnectionFactory.TryRentPooled(server, poolKey, SslExtensions.Http11ProtocolAsList, out var rented)
            && rented != null)
        {
            if (rented.Stream.UnreadCount == 0 && !rented.IsClosed)
                return (rented, true);

            await server.TcpConnectionFactory.Release(rented, true).ConfigureAwait(false);
        }

        var dialed = await DialOriginAsync(server, endPoint, client, destination, noCache, cancellationToken)
            .ConfigureAwait(false);
        if (dialed != null && endPoint is TransparentBaseProxyEndPoint transparent)
        {
            transparent.CachedHttp11PoolKey = dialed.CacheKey;
            transparent.CachedHttp11PoolIsHttps = destination.OriginHttps;
        }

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

    private static async ValueTask<BodyBuffer> BufferBodyAsync(HttpStream stream, int total, CancellationToken cancellationToken)
    {
        while (stream.UnreadCount < total && stream.HasFillRoom)
        {
            var stop = await ReadTransportAsync(stream, cancellationToken).ConfigureAwait(false);
            if (stop != FillStop.Data)
                return default;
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
                    ArrayPool<byte>.Shared.Return(tail);
                    return default;
                }

                got += read;
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            stream.MarkTransportClosed();
            ArrayPool<byte>.Shared.Return(tail);
            return default;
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
        CancellationToken cancellationToken)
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

            var closeClient = await RelayFinalResponseAsync(origin, client, head, requestIsHead, cancellationToken)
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
        CancellationToken cancellationToken)
    {
        var headOnly = requestIsHead || head.StatusCode is 204 or 304 || head.ContentLength == 0;
        if (headOnly)
        {
            await WriteWireResponseAsync(client, origin.UnreadMemory.Slice(0, head.HeadLength), ReadOnlyMemory<byte>.Empty, cancellationToken)
                .ConfigureAwait(false);
            origin.ConsumeUnread(head.HeadLength);
            return false;
        }

        if (head.IsChunked)
            return !await CopyChunkedAsync(origin, client, head.HeadLength, cancellationToken).ConfigureAwait(false);

        if (head.ContentLength < 0)
        {
            await CopyUntilEofAsync(origin, client, cancellationToken).ConfigureAwait(false);
            return true;
        }

        if (head.ContentLength > MaxFlatBodyBytes)
        {
            await StreamLargeBodyAsync(origin, client, head, cancellationToken).ConfigureAwait(false);
            return false;
        }

        var total = head.HeadLength + (int)head.ContentLength;
        var buffered = await BufferBodyAsync(origin, total, cancellationToken).ConfigureAwait(false);
        if (!buffered.Ok)
            throw new IOException("The origin closed before the response body finished.");

        var tail = buffered.Tail == null ? ReadOnlyMemory<byte>.Empty : buffered.Tail.AsMemory(0, buffered.TailLength);
        try
        {
            await WriteWireResponseAsync(client, origin.UnreadMemory.Slice(0, buffered.PrefixLength), tail, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            if (buffered.Tail != null)
                ArrayPool<byte>.Shared.Return(buffered.Tail);
        }

        origin.ConsumeUnread(buffered.PrefixLength);
        return false;
    }

    private static async Task StreamLargeBodyAsync(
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
            throw new IOException("The origin closed before the response body finished.");
    }

    private static async Task<bool> CopyChunkedAsync(HttpStream source, Stream destination, int headLength, CancellationToken cancellationToken)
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

    private static async Task<int> TakeChunkSizeAsync(HttpStream source, Stream destination, CancellationToken cancellationToken)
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

    private static async Task<bool> CopyTrailersAsync(HttpStream source, Stream destination, CancellationToken cancellationToken)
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

    private static async Task<bool> CopyExactAsync(HttpStream source, Stream destination, long count, CancellationToken cancellationToken)
    {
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

    private static async ValueTask WriteStatusAsync(Stream destination, int status, CancellationToken cancellationToken)
    {
        ReadOnlyMemory<byte> bytes = status == 400
            ? "HTTP/1.1 400 Bad Request\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"u8.ToArray()
            : "HTTP/1.1 502 Bad Gateway\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"u8.ToArray();
        try
        {
            await destination.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            // The client is already gone.
        }
    }

    private static void NoteHandoff() => Interlocked.Increment(ref Handoffs);

    private static void NoteFlatExchange(ProxyServer server, int status, string error, long started)
    {
        if (started == 0 || !ProxyMetrics.RequestMetricsEnabled)
            return;

        var elapsed = Stopwatch.GetTimestamp() - started;
        if (elapsed <= 0)
            elapsed = 1;

        ProxyMetrics.AddActiveRequest(1);
        ProxyMetrics.AddActiveRequest(-1);
        var routes = server.ReverseProxy?.Routes;
        var route = routes is { Count: > 0 } ? routes[0] : null;
        ProxyMetrics.RecordRequest(new ProxyMetrics.RequestSample
        {
            Route = route?.Id ?? "_none",
            Cluster = route?.ClusterId ?? "_none",
            Status = status,
            Protocol = "h1",
            Error = error,
            DurationSeconds = elapsed / (double)Stopwatch.Frequency,
            BytesIn = 0,
            BytesOut = 0,
        });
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

    private static bool ForwardTargetIsStable(ProxyServer server, ProxyEndPoint endPoint, TransparentBaseProxyEndPoint transparent)
    {
        if (server.ReverseProxy?.Routes is not { Count: > 0 } routes)
            return true;

        return ReverseProxyFastPath.IsForwardHostEquivalentCached(
            endPoint,
            routes,
            server.ReverseProxy.ClusterManager?.Snapshot,
            transparent.ForwardHost,
            transparent.ForwardPort ?? 80);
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
        if (message.Slice(head.TargetOffset, head.TargetLength).SequenceEqual("*"u8))
            return new FlatDestination { Handoff = true };

        return mode switch
        {
            H1FlatModeKind.Explicit => ResolveExplicit(server, message, head),
            H1FlatModeKind.Tunnel => ResolveTunnel(server, connectRequest, head),
            _ => ResolveTransparent(server, endPoint, originIsHttps, message, head),
        };
    }

    private static FlatDestination ResolveTransparent(
        ProxyServer server,
        ProxyEndPoint endPoint,
        bool originIsHttps,
        ReadOnlySpan<byte> message,
        H1FlatRequestHead head)
    {
        if (endPoint is not TransparentBaseProxyEndPoint { ForwardHost: { Length: > 0 } host } transparent)
            return new FlatDestination { Handoff = true };

        var https = originIsHttps && !transparent.ForwardCleartext;
        var port = transparent.ForwardPort ?? (https ? 443 : 80);
        var rewrite = BaseRewrite(server, head, H1FlatModeKind.Transparent);
        if (transparent.ForwardCleartext)
            rewrite.HostOverride = HttpHostHeader.Format(host, port);

        var upstream = https ? server.UpStreamHttpsProxy : server.UpStreamHttpProxy;
        ApplyUpstreamForm(upstream, host, port, https, message, head, ref rewrite);
        return new FlatDestination
        {
            Host = host,
            Port = port,
            OriginHttps = https,
            ConnectHost = transparent.ForwardHost,
            ConnectPort = transparent.ForwardPort,
            Upstream = upstream,
            Rewrite = rewrite,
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

    private static H1FlatRewrite BaseRewrite(ProxyServer server, H1FlatRequestHead head, H1FlatModeKind mode)
    {
        var rewrite = new H1FlatRewrite();
        if (mode == H1FlatModeKind.Transparent)
        {
            rewrite.StripConnection = head.HasConnection && !(head.IsHttp10 && head.ConnectionKeepAlive);
            rewrite.StripHopByHop = rewrite.StripConnection;
        }

        if (server.OriginHttpVersionPolicy == OriginHttpVersionPolicy.NormalizeToHttp11 && head.IsHttp10)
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
