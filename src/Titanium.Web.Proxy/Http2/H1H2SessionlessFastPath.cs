using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Titanium.Web.Proxy.Abstractions.Routing;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Exceptions;
using Titanium.Web.Proxy.Extensions;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.Network.Streams;
using Titanium.Web.Proxy.Network.Tcp;
using Titanium.Web.Proxy.Routing;

namespace Titanium.Web.Proxy.Http2;

internal enum H1H2FastResult : byte
{
    Continue = 0,
    Closed = 1,
    Fallback = 2,
}

/// <summary>
///     HTTP/1.1 client to HTTP/2 origin exchange that never builds a <see cref="SessionEventArgs" />
///     on the request path. A cold origin dial still uses a throwaway session for the connection factory.
/// </summary>
internal static class H1H2SessionlessFastPath
{
    private static long exchanges;
    internal static long Exchanges => Volatile.Read(ref exchanges);
    private static long fallbacks;
    internal static long Fallbacks => Volatile.Read(ref fallbacks);

    internal sealed class RelayState
    {
        internal int RoundRobin;
        internal readonly List<(int Code, HeaderCollection Headers)> Interims = new();
        internal readonly Func<int, HeaderCollection, CancellationToken, Task> On1xx;

        internal RelayState()
        {
            On1xx = (code, headers, _) =>
            {
                Interims.Add((code, headers));
                return Task.CompletedTask;
            };
        }
    }

    internal static bool ConnectionEligible(ProxyServer server, ProxyEndPoint endPoint)
    {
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
            if (reverse.HasSessionOnlyMiddleware || reverse.HasScriptHooks || reverse.Middleware is { Count: > 0 })
                return false;
            if (RoutePolicies.RequiresSessionPath(reverse))
                return false;
            if (reverse.Policies is { Count: > 0 } &&
                (RoutePolicies.HoldsConnectionSlot(reverse) || RoutePolicies.AnyRouteUsesPolicies(reverse)))
                return false;
            if (ReverseProxyFastPath.IsFlatDispatchable(reverse))
                return true;
            if (endPoint is TransparentBaseProxyEndPoint transparent &&
                ReverseProxyFastPath.RequiresPerRequestDispatch(reverse, transparent))
                return false;
        }

        return endPoint is TransparentBaseProxyEndPoint { ForwardHost.Length: > 0 };
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal static async ValueTask ReleaseSeedAsync(ProxyServer server, Task<TcpServerConnection?> seed)
    {
        try
        {
            var connection = await seed.ConfigureAwait(false);
            if (connection != null)
                await server.TcpConnectionFactory.Release(connection, true).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException
                                       or ProxyHttpException or OperationCanceledException)
        {
            // The negotiation probe is optional. The fast path opens its own origin connection.
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal static async ValueTask<H1H2FastResult> TryRelayAsync(
        ProxyServer server,
        ILogger logger,
        HttpClientStream client,
        ProxyEndPoint endPoint,
        string remoteHostName,
        int remotePort,
        string? connectHost,
        int? connectPort,
        RelayState state,
        CancellationToken cancellationToken)
    {
        if (!await ReadHeadAsync(client, cancellationToken).ConfigureAwait(false))
            return client.UnreadCount == 0 ? H1H2FastResult.Closed : H1H2FastResult.Fallback;

        var head = H1FlatWireRelay.TryScanRequestHead(client.UnreadSpan);
        if (head.Kind != H1FlatHeadKind.Ready)
        {
            NoteFallback();
            return H1H2FastResult.Fallback;
        }

        var bodyLength = BodyLength(head);
        if (bodyLength < 0)
        {
            NoteFallback();
            return H1H2FastResult.Fallback;
        }

        if (!await ReadBodyAsync(client, head.HeadLength + bodyLength, cancellationToken).ConfigureAwait(false))
            return H1H2FastResult.Closed;

        if (!TrySelect(server, endPoint, remoteHostName, remotePort, connectHost, connectPort, state, out var target))
        {
            await WriteStatusAsync(client, 503, "Service Unavailable", head, cancellationToken).ConfigureAwait(false);
            NoteExchange();
            return head.CloseAfter ? H1H2FastResult.Closed : H1H2FastResult.Continue;
        }

        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        if (CanUseDirectWire(target, bodyLength))
        {
            try
            {
                Request? logged = server.LiteAccessLogSink == null
                    ? null
                    : BuildRequest(client.UnreadSpan, head, 0, target, server, client, endPoint, out _);
                var direct = await SendDirectAsync(server, logger, client, endPoint, client.UnreadMemory, head, bodyLength, target,
                    cancellationToken).ConfigureAwait(false);
                await WriteDirectAsync(client, head, direct, cancellationToken).ConfigureAwait(false);
                if (logged != null)
                    NoteAccess(server, logged, head, target, direct.Status, started, null, client);

                NoteExchange();
                return head.CloseAfter || direct.CloseAfter ? H1H2FastResult.Closed : H1H2FastResult.Continue;
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException
                                           or ProxyHttpException or Http2OriginGoAwayException)
            {
                await WriteStatusAsync(client, 502, "Bad Gateway", head, cancellationToken).ConfigureAwait(false);
                NoteExchange();
                return H1H2FastResult.Closed;
            }
        }

        var request = BuildRequest(client.UnreadSpan, head, bodyLength, target, server, client, endPoint, out var responsePatch);
        client.ConsumeUnread(head.HeadLength + bodyLength);

        try
        {
            var sent = await SendAsync(server, logger, client, endPoint, request, target, head.IsIdempotent, state, cancellationToken)
                .ConfigureAwait(false);
            await WriteClientAsync(client, head, sent.Exchange, responsePatch, sent.Interims, cancellationToken)
                .ConfigureAwait(false);
            NoteAccess(server, request, head, target, sent.Exchange.Response.StatusCode, started, null, client);
            NoteExchange();
            return head.CloseAfter ? H1H2FastResult.Closed : H1H2FastResult.Continue;
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException
                                       or ProxyHttpException or Http2OriginGoAwayException)
        {
            await WriteStatusAsync(client, 502, "Bad Gateway", head, cancellationToken).ConfigureAwait(false);
            NoteAccess(server, request, head, target, 502, started, "origin", client);
            NoteExchange();
            return H1H2FastResult.Closed;
        }
    }

    private static bool CanUseDirectWire(Target target, int bodyLength) =>
        bodyLength <= DirectH1PendingStream.InlineCap && (target.Transforms == null || target.Transforms.Count == 0);

    private static void NoteExchange() => Interlocked.Increment(ref exchanges);

    private static void NoteFallback() => Interlocked.Increment(ref fallbacks);

    private static int BodyLength(in H1FlatRequestHead head)
    {
        if (head.ContentLength > H1FlatWireRelay.MaxFlatBodyBytes)
            return -1;
        if (head.ContentLength >= 0)
            return (int)head.ContentLength;
        return head.IsIdempotent ? 0 : -1;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<bool> ReadHeadAsync(HttpClientStream client, CancellationToken cancellationToken)
    {
        while (true)
        {
            var span = client.UnreadSpan;
            if (span.IndexOf("\r\n\r\n"u8) >= 0)
                return true;
            if (span.Length > 0 && H1FlatWireRelay.TryScanRequestHead(span).Kind == H1FlatHeadKind.Fallback)
                return true;
            if (!await TryFillAsync(client, cancellationToken).ConfigureAwait(false))
                return false;
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<bool> ReadBodyAsync(HttpClientStream client, int need, CancellationToken cancellationToken)
    {
        while (client.UnreadCount < need)
        {
            if (!await TryFillAsync(client, cancellationToken).ConfigureAwait(false))
                return false;
        }

        return true;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<bool> TryFillAsync(HttpClientStream client, CancellationToken cancellationToken)
    {
        if (client.HasPendingHeaders)
            await client.FlushHeldHeadersAsync(cancellationToken).ConfigureAwait(false);
        if (!client.TryPrepareFill(out var memory))
            return false;

        try
        {
            var read = await client.Transport.ReadAsync(memory, cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                client.MarkTransportClosed();
                return false;
            }

            client.CommitDirectFill(read);
            return true;
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            client.MarkTransportClosed();
            return false;
        }
    }

    internal readonly struct Target
    {
        public string Host { get; init; }
        public int Port { get; init; }
        public string? ConnectHost { get; init; }
        public int? ConnectPort { get; init; }
        public bool Https { get; init; }
        public bool UseDestinationHost { get; init; }
        public string? RouteId { get; init; }
        public string? ClusterId { get; init; }
        public string? DestinationId { get; init; }
        public IReadOnlyList<TransformConfig>? Transforms { get; init; }
    }

    internal static bool TrySelect(
        ProxyServer server,
        ProxyEndPoint endPoint,
        string remoteHostName,
        int remotePort,
        string? connectHost,
        int? connectPort,
        RelayState state,
        out Target target)
    {
        var reverse = server.ReverseProxy;
        if (reverse != null && ReverseProxyFastPath.TryGetFlatCluster(reverse, out var route, out var cluster))
        {
            var snapshot = reverse.ClusterManager?.Snapshot;
            if (snapshot != null)
            {
                var picked = ReverseProxyFastPath.SelectFlatDestination(cluster, snapshot, null, ref endPoint.FlatRoundRobin);
                if (picked == null)
                {
                    target = default;
                    return false;
                }

                // TLS SNI stays the client name (often the listener certificate name when the
                // client connected by address). The destination address is connect-only, matching
                // the session bridge. UseHttps defaults to false and must not decide the scheme.
                var sni = picked.UseDestinationHost || remoteHostName.Length == 0
                    ? picked.Address
                    : remoteHostName;
                target = new Target
                {
                    Host = sni,
                    Port = remotePort > 0 ? remotePort : picked.Port,
                    ConnectHost = picked.Address,
                    ConnectPort = picked.Port,
                    Https = ListenerOriginHttps(endPoint),
                    UseDestinationHost = picked.UseDestinationHost,
                    RouteId = route.Id,
                    ClusterId = cluster.Id,
                    DestinationId = picked.Id,
                    Transforms = route.Transforms,
                };
                return picked.Port > 0 && picked.Address.Length > 0;
            }
        }

        var host = remoteHostName.Length > 0 ? remoteHostName : connectHost ?? remoteHostName;
        var port = connectPort ?? remotePort;
        if (host.Length == 0 || (connectPort ?? port) <= 0)
        {
            target = default;
            return false;
        }

        target = new Target
        {
            Host = host,
            Port = port,
            ConnectHost = connectHost,
            ConnectPort = connectPort,
            Https = ListenerOriginHttps(endPoint),
        };
        return true;
    }

    /// <summary>True when the HTTP/1.1-to-HTTP/2 bridge should open a TLS origin.</summary>
    private static int DefaultPort(Target target) => target.Https ? 443 : 80;

    internal static bool ListenerOriginHttps(ProxyEndPoint endPoint) =>
        endPoint is not TransparentBaseProxyEndPoint { ForwardCleartext: true };

    internal static Request BuildRequest(
        ReadOnlySpan<byte> message,
        H1FlatRequestHead head,
        int bodyLength,
        Target target,
        ProxyServer server,
        HttpClientStream? client,
        ProxyEndPoint endPoint,
        out HeaderWirePatch responsePatch)
    {
        var request = new Request
        {
            Method = Encoding.ASCII.GetString(message.Slice(head.MethodOffset, head.MethodLength)).ToUpperInvariant(),
            HttpVersion = HttpHeader.Version11,
            IsHttps = target.Https,
        };
        request.RequestUriString = OriginPath(message.Slice(head.TargetOffset, head.TargetLength));
        CopyHeaders(message, head, request, out var host);

        responsePatch = default;
        if (NeedsPlan(server, target))
        {
            var requestPatch = default(HeaderWirePatch);
            var clientAddress = TryClientAddress(client);
            var clientHttps = endPoint is not TransparentBaseProxyEndPoint { ForwardCleartext: true };
            var planHost = target.ConnectHost ?? target.Host;
            var planPort = target.ConnectPort ?? target.Port;
            var destHost = HttpHostHeader.Format(planHost, planPort, target.Https ? 443 : 80);
            FlatWirePlan.Build(target.Transforms, server.ForwardedHeaders, message, head, destHost,
                target.UseDestinationHost, clientAddress, clientHttps, ref requestPatch, ref responsePatch,
                clientAddress?.ToString(), null, host, host != null);
            ApplyRequestPatch(request, requestPatch, ref host);
        }

        var authority = host is { Length: > 0 } ? host : HttpHostHeader.Format(target.Host, target.Port, DefaultPort(target));
        request.Host = authority;
        request.Authority = authority.GetByteString();

        if (bodyLength > 0)
        {
            var body = new byte[bodyLength];
            message.Slice(head.HeadLength, bodyLength).CopyTo(body);
            request.Body = body;
            request.IsBodyRead = true;
            request.BodyIsWireEncoded = true;
        }

        return request;
    }

    private static bool NeedsPlan(ProxyServer server, Target target) =>
        target.Transforms is { Count: > 0 }
        || target.UseDestinationHost
        || FlatWirePlan.ForwardedIsActive(server.ForwardedHeaders);

    private static void ApplyRequestPatch(Request request, HeaderWirePatch patch, ref string? host)
    {
        if (patch.MethodOverride != null)
            request.Method = patch.MethodOverride;
        if (patch.TargetOverride != null)
            request.RequestUriString = patch.TargetOverride;

        for (var i = 0; i < patch.Count; i++)
        {
            var op = patch.OpAt(i);
            if (op.Name.Equals("Host", StringComparison.OrdinalIgnoreCase))
            {
                if (op.Kind == HeaderWireOpKind.Set)
                    host = op.Value;
                continue;
            }

            if (op.Kind == HeaderWireOpKind.Remove)
            {
                request.Headers.RemoveHeader(op.Name);
                continue;
            }

            if (op.Value == null)
                continue;
            if (op.Kind == HeaderWireOpKind.Set)
                request.Headers.RemoveHeader(op.Name);
            request.Headers.AddHeader(op.Name, op.Value);
        }
    }

    private static string OriginPath(ReadOnlySpan<byte> target)
    {
        var text = Encoding.ASCII.GetString(target);
        if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            var scheme = text.IndexOf("://", StringComparison.Ordinal);
            var slash = scheme < 0 ? -1 : text.IndexOf('/', scheme + 3);
            return slash < 0 ? "/" : text[slash..];
        }

        return text.Length == 0 ? "/" : text;
    }

    private static void CopyHeaders(ReadOnlySpan<byte> message, H1FlatRequestHead head, Request request, out string? host)
    {
        host = head.HostValueLength > 0
            ? Encoding.Latin1.GetString(message.Slice(head.HostValueOffset, head.HostValueLength))
            : null;
        var pos = message.IndexOf("\r\n"u8);
        if (pos < 0)
            return;
        pos += 2;
        var end = head.HeadLength - 2;
        while (pos < end)
        {
            var next = message.Slice(pos).IndexOf("\r\n"u8);
            if (next < 0)
                return;
            var line = message.Slice(pos, next);
            var colon = line.IndexOf((byte)':');
            if (colon > 0)
            {
                var name = line.Slice(0, colon);
                if (!IsHop(name) && !NameIs(name, "host"u8))
                    request.Headers.AddHeader(Encoding.Latin1.GetString(name), Encoding.Latin1.GetString(Trim(line.Slice(colon + 1))));
            }

            pos += next + 2;
        }
    }

    private static bool IsHop(ReadOnlySpan<byte> name) =>
        NameIs(name, "connection"u8) || NameIs(name, "keep-alive"u8) || NameIs(name, "proxy-connection"u8) ||
        NameIs(name, "transfer-encoding"u8) || NameIs(name, "te"u8) || NameIs(name, "trailer"u8) ||
        NameIs(name, "upgrade"u8) || NameIs(name, "proxy-authorization"u8);

    private static bool NameIs(ReadOnlySpan<byte> name, ReadOnlySpan<byte> expected)
    {
        if (name.Length != expected.Length)
            return false;
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (c is >= (byte)'A' and <= (byte)'Z')
                c += 32;
            if (c != expected[i])
                return false;
        }

        return true;
    }

    private static ReadOnlySpan<byte> Trim(ReadOnlySpan<byte> value)
    {
        var start = 0;
        var end = value.Length;
        while (start < end && (value[start] == (byte)' ' || value[start] == (byte)'\t'))
            start++;
        while (end > start && (value[end - 1] == (byte)' ' || value[end - 1] == (byte)'\t'))
            end--;
        return value.Slice(start, end - start);
    }

    private readonly struct Sent
    {
        public Http2OriginExchange Exchange { get; init; }
        public List<(int Code, HeaderCollection Headers)>? Interims { get; init; }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<DirectH1Send> SendDirectAsync(
        ProxyServer server,
        ILogger logger,
        HttpClientStream client,
        ProxyEndPoint endPoint,
        ReadOnlyMemory<byte> message,
        H1FlatRequestHead head,
        int bodyLength,
        Target target,
        CancellationToken cancellationToken)
    {
        var key = PoolKey(server, endPoint, target);
        var bytes = head.HeadLength + Math.Max(bodyLength, 0);
        var rented = System.Buffers.ArrayPool<byte>.Shared.Rent(Math.Max(bytes, 1));
        message.Span.Slice(0, bytes).CopyTo(rented);
        client.ConsumeUnread(bytes);
        var copy = rented.AsMemory(0, bytes);
        var origin = await RentAsync(server, logger, client, endPoint, target, key, cancellationToken).ConfigureAwait(false);
        ReadOnlyMemory<byte> authority = head.HostValueLength > 0
            ? ReadOnlyMemory<byte>.Empty
            : Http2OriginConnection.AuthorityBytes(target.Host, target.Port, target.Https);
        try
        {
            try
            {
                return await origin.SendDirectH1Async(copy, head, bodyLength, target.Https, authority, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (head.IsIdempotent && IsRetryable(ex, origin))
            {
                server.Http2OriginConnectionPool.Invalidate(key, origin);
                origin = await RentAsync(server, logger, client, endPoint, target, key, cancellationToken).ConfigureAwait(false);
                return await origin.SendDirectH1Async(copy, head, bodyLength, target.Https, authority, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static async ValueTask WriteDirectAsync(
        HttpClientStream client,
        H1FlatRequestHead head,
        DirectH1Send direct,
        CancellationToken cancellationToken)
    {
        if (direct.UsedWire && direct.Wire != null)
        {
            try
            {
                await client.WriteAsync(direct.Wire, 0, direct.WireLength, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(direct.Wire);
            }

            return;
        }

        if (direct.Exchange == null)
            throw new IOException("The origin HTTP/2 response was empty.");
        await WriteClientAsync(client, head, direct.Exchange, default, direct.Interims, cancellationToken).ConfigureAwait(false);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<Sent> SendAsync(
        ProxyServer server,
        ILogger logger,
        HttpClientStream client,
        ProxyEndPoint endPoint,
        Request request,
        Target target,
        bool idempotent,
        RelayState state,
        CancellationToken cancellationToken)
    {
        state.Interims.Clear();
        var key = PoolKey(server, endPoint, target);
        var origin = await RentAsync(server, logger, client, endPoint, target, key, cancellationToken).ConfigureAwait(false);
        try
        {
            var exchange = await origin.SendAsync(request, on1xx: null, cancellationToken).ConfigureAwait(false);
            return new Sent { Exchange = exchange, Interims = state.Interims };
        }
        catch (Exception ex) when (idempotent && IsRetryable(ex, origin))
        {
            state.Interims.Clear();
            server.Http2OriginConnectionPool.Invalidate(key, origin);
            origin = await RentAsync(server, logger, client, endPoint, target, key, cancellationToken).ConfigureAwait(false);
            var exchange = await origin.SendAsync(request, on1xx: null, cancellationToken).ConfigureAwait(false);
            return new Sent { Exchange = exchange, Interims = state.Interims };
        }
    }

    private static bool IsRetryable(Exception ex, Http2OriginConnection origin) =>
        ex is Http2OriginGoAwayException || (ex is IOException && !origin.IsUsable);

    private static string PoolKey(ProxyServer server, ProxyEndPoint endPoint, Target target) =>
        Http2OriginConnectionPool.BuildPoolKey(server, endPoint, null, server.UpStreamEndPoint,
            target.Host, target.Port, target.ConnectHost, target.ConnectPort);

    private static async Task<Http2OriginConnection> RentAsync(
        ProxyServer server,
        ILogger logger,
        HttpClientStream client,
        ProxyEndPoint endPoint,
        Target target,
        string key,
        CancellationToken cancellationToken)
    {
        return await server.Http2OriginConnectionPool.RentAsync(key, async ct =>
        {
            var tcp = await DialAsync(server, client, endPoint, target, ct).ConfigureAwait(false);
            return await Http2OriginConnection.CreateAsync(tcp, logger, ct, server.ResourceLimits, server.MaxDecodedHeaderListBytes)
                .ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<TcpServerConnection> DialAsync(
        ProxyServer server,
        HttpClientStream client,
        ProxyEndPoint endPoint,
        Target target,
        CancellationToken cancellationToken)
    {
        var stubCts = new CancellationTokenSource();
        var placeholder = new HttpClientStream(server, client.Connection, Stream.Null, server.BufferPool,
            CancellationToken.None, rentReadBuffer: false);
        // Cold open only. Disposed before the request path continues, and never handed to a handler.
        var session = new SessionEventArgs(server, endPoint, placeholder, null, stubCts) { IsFastPath = true };
        try
        {
            var tcp = await server.TcpConnectionFactory.GetServerConnection(server, target.Host, target.Port,
                HttpHeader.Version20, target.Https,
                target.Https ? SslExtensions.Http2ProtocolAsList : null, false, session,
                server.UpStreamEndPoint, target.Https ? server.UpStreamHttpsProxy : server.UpStreamHttpProxy,
                true, false, cancellationToken, target.ConnectHost, target.ConnectPort).ConfigureAwait(false);
            if (tcp != null && !target.Https)
                tcp.Http2Cleartext = true;
            if (tcp == null || (target.Https
                    ? tcp.NegotiatedApplicationProtocol != SslApplicationProtocol.Http2
                    : !tcp.Http2Cleartext))
            {
                if (tcp != null)
                    await server.TcpConnectionFactory.Release(tcp, true).ConfigureAwait(false);
                throw new ProxyHttpException($"The origin '{target.Host}:{target.Port}' did not accept HTTP/2.", null, session);
            }

            return tcp;
        }
        finally
        {
            session.Dispose();
            stubCts.Dispose();
            await placeholder.DisposeAsync().ConfigureAwait(false);
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private static async ValueTask WriteClientAsync(
        HttpClientStream client,
        H1FlatRequestHead head,
        Http2OriginExchange exchange,
        HeaderWirePatch responsePatch,
        List<(int Code, HeaderCollection Headers)>? interims,
        CancellationToken cancellationToken)
    {
        if (interims != null)
        {
            foreach (var interim in interims)
                await WriteInterimAsync(client, interim.Code, interim.Headers, cancellationToken).ConfigureAwait(false);
        }

        HeaderCollection? trailers = exchange.TrailingHeaders;
        if (exchange.LateTrailerSource != null && exchange.Response.StreamBodyWriter == null)
        {
            await exchange.LateTrailerSource.WhenInboundCompleteAsync(cancellationToken).ConfigureAwait(false);
            trailers = exchange.LateTrailerSource.CurrentTrailers ?? trailers;
        }

        var response = exchange.Response;
        response.HttpVersion = head.IsHttp10 ? HttpHeader.Version10 : HttpHeader.Version11;
        response.RequestMethod = head.IsHead ? "HEAD" : response.RequestMethod;
        ApplyResponsePatch(response, responsePatch);
        if (head.CloseAfter)
            response.Headers.AddHeader("Connection", "close");

        if (response.StreamBodyWriter != null)
        {
            if (trailers != null)
            {
                foreach (var header in trailers)
                    response.TrailingHeaders.AddHeader(header);
                response.IsChunked = true;
            }
            else if (response.ContentLength < 0)
            {
                response.IsChunked = true;
            }

            await client.WriteResponseAsync(response, cancellationToken).ConfigureAwait(false);
            if (!response.IsBodySent && response.StreamBodyWriter != null)
            {
                var writer = new BodyStreamWriter(client, response.IsChunked);
                await response.StreamBodyWriter(writer, cancellationToken).ConfigureAwait(false);
                if (exchange.LateTrailerSource != null)
                    await exchange.LateTrailerSource.WhenInboundCompleteAsync(cancellationToken).ConfigureAwait(false);
                var late = exchange.LateTrailerSource?.CurrentTrailers;
                if (late != null)
                {
                    foreach (var header in late)
                        response.TrailingHeaders.AddHeader(header);
                }

                await writer.CompleteAsync(response.HasTrailingHeaders ? response.TrailingHeaders : null, cancellationToken)
                    .ConfigureAwait(false);
            }

            return;
        }

        var body = exchange.Body ?? Array.Empty<byte>();
        if (head.IsHead || response.StatusCode is 204 or 304)
            body = Array.Empty<byte>();
        if (trailers != null)
        {
            response.Headers.RemoveHeader("content-length");
            response.Headers.RemoveHeader("Content-Length");
            response.Headers.AddHeader("Transfer-Encoding", "chunked");
            var chunked = EncodeChunked(body, trailers);
            await client.WriteResponseWithWireBodyAsync(response, chunked, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!head.IsHead && response.StatusCode is not (204 or 304))
            response.ContentLength = body.Length;
        await client.WriteResponseWithWireBodyAsync(response, body, cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteInterimAsync(HttpClientStream client, int code, HeaderCollection headers, CancellationToken cancellationToken)
    {
        var interim = new Response
        {
            StatusCode = code,
            StatusDescription = "Interim",
            HttpVersion = HttpHeader.Version11,
        };
        foreach (var header in headers)
        {
            if (!IsHop(Encoding.ASCII.GetBytes(header.Name)))
                interim.Headers.AddHeader(header.Name, header.Value);
        }

        await client.WriteResponseWithWireBodyAsync(interim, ReadOnlyMemory<byte>.Empty, cancellationToken).ConfigureAwait(false);
    }

    private static void ApplyResponsePatch(Response response, HeaderWirePatch patch)
    {
        for (var i = 0; i < patch.Count; i++)
        {
            var op = patch.OpAt(i);
            if (op.Kind == HeaderWireOpKind.Remove)
            {
                response.Headers.RemoveHeader(op.Name);
                continue;
            }

            if (op.Value == null)
                continue;
            if (op.Kind == HeaderWireOpKind.Set)
                response.Headers.RemoveHeader(op.Name);
            response.Headers.AddHeader(op.Name, op.Value);
        }
    }

    private static byte[] EncodeChunked(ReadOnlySpan<byte> body, HeaderCollection trailers)
    {
        var estimated = body.Length + 32;
        foreach (var header in trailers)
            estimated += header.Name.Length + header.Value.Length + 4;
        var buffer = new byte[estimated];
        var written = 0;
        if (body.Length > 0)
        {
            written += Encoding.ASCII.GetBytes(body.Length.ToString("x"), buffer.AsSpan(written));
            buffer[written++] = (byte)'\r';
            buffer[written++] = (byte)'\n';
            body.CopyTo(buffer.AsSpan(written));
            written += body.Length;
            buffer[written++] = (byte)'\r';
            buffer[written++] = (byte)'\n';
        }

        buffer[written++] = (byte)'0';
        buffer[written++] = (byte)'\r';
        buffer[written++] = (byte)'\n';
        foreach (var header in trailers)
        {
            written += Encoding.ASCII.GetBytes(header.Name, buffer.AsSpan(written));
            buffer[written++] = (byte)':';
            buffer[written++] = (byte)' ';
            written += Encoding.Latin1.GetBytes(header.Value, buffer.AsSpan(written));
            buffer[written++] = (byte)'\r';
            buffer[written++] = (byte)'\n';
        }

        buffer[written++] = (byte)'\r';
        buffer[written++] = (byte)'\n';
        return buffer.AsSpan(0, written).ToArray();
    }

    private static async Task WriteStatusAsync(HttpClientStream client, int status, string reason, H1FlatRequestHead head, CancellationToken cancellationToken)
    {
        var response = new Response
        {
            StatusCode = status,
            StatusDescription = reason,
            HttpVersion = head.IsHttp10 ? HttpHeader.Version10 : HttpHeader.Version11,
        };
        response.Headers.AddHeader("Content-Length", "0");
        response.Headers.AddHeader("Connection", "close");
        try
        {
            await client.WriteResponseWithWireBodyAsync(response, ReadOnlyMemory<byte>.Empty, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            // The client is already gone.
        }
    }

    private static void NoteAccess(
        ProxyServer server,
        Request request,
        H1FlatRequestHead head,
        Target target,
        int status,
        long started,
        string? error,
        HttpClientStream client)
    {
        var sink = server.LiteAccessLogSink;
        if (sink == null)
            return;

        var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        sink.Record(new LiteAccessLogRecord(
            DateTimeOffset.UtcNow,
            request.Method,
            request.RequestUriString8.GetString(),
            head.IsHttp10 ? "HTTP/1.0" : "HTTP/1.1",
            status,
            elapsed,
            head.HeadLength + Math.Max(head.ContentLength, 0),
            0,
            TryClientAddress(client)?.ToString(),
            target.RouteId,
            target.ClusterId,
            target.DestinationId,
            error,
            null,
            null));
    }

    private static IPAddress? TryClientAddress(HttpClientStream? client)
    {
        if (client == null)
        {
            IPAddress? absent = null;
            return absent;
        }

        try
        {
            return (client.Connection.RemoteEndPoint as IPEndPoint)?.Address;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or SocketException or InvalidOperationException)
        {
            return null;
        }
    }
}
