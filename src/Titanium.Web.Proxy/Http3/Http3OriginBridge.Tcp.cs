#pragma warning disable CA1416
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Exceptions;
using Titanium.Web.Proxy.Extensions;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Http.Responses;
using Titanium.Web.Proxy.Http3.Qpack;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Quic;
using Titanium.Web.Proxy.Network.Tcp;
using Titanium.Web.Proxy.StreamExtended.Network;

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
    private const string ServerClosedBeforeResponseMessage = "Server connection was closed before any response was received.";

    internal static async Task ForwardOverTcpFastAsync( // NOSONAR S3776 -- This protocol/state-machine path shares mutable parsing or transport state; splitting it further would create disproportionate regression risk.
        H3H2FastForward fwd,
        ProxyServer server,
        ILogger logger,
        CancellationToken cancellationToken,
        Func<SessionEventArgs> coldOpenSessionFactory,
        QpackContext? qpackContext = null)
    {
        var request = fwd.Request;
        request.HttpVersion = HttpHeader.Version11;
        request.IsBodyReceived = true;
        request.Locked = true;
        if (string.IsNullOrEmpty(request.Host) && request.Authority.Length > 0)
            request.Host = request.Authority.GetString();
        request.ApplyTransparentForwardCleartextHost(fwd.ProxyEndPoint);

        // Match H3→H2 / H3→H3: SNI / Host stay on client :authority (OriginAuthorityHost,
        // typically "localhost"). ForwardHost is connect-only via connectHost/connectPort.
        // Using ForwardHost (127.0.0.1) as SslStream.TargetHost fails name checks against a
        // localhost leaf (integration TestCertificateAuthority; also macOS Network.framework).
        var isHttps = request.IsHttps;
        string? connectHost = null;
        int? connectPort = null;
        if (fwd.FlatConnectHost is { Length: > 0 } flatHost)
        {
            connectHost = flatHost;
            connectPort = fwd.FlatConnectPort;
        }
        else if (fwd.ProxyEndPoint is TransparentBaseProxyEndPoint ep)
        {
            if (ep.ForwardCleartext)
                isHttps = false;
            if (!string.IsNullOrEmpty(ep.ForwardHost))
            {
                connectHost = ep.ForwardHost;
                connectPort = ep.ForwardPort;
            }
        }

        if (fwd.ProxyEndPoint is TransparentBaseProxyEndPoint clearEp && clearEp.ForwardCleartext)
            isHttps = false;

        string? poolKey = null;
        if (fwd.FlatConnectHost == null
            && fwd.ProxyEndPoint is TransparentBaseProxyEndPoint poolEp
            && poolEp.CachedHttp11PoolKey != null
            && poolEp.CachedHttp11PoolIsHttps == isHttps)
            poolKey = poolEp.CachedHttp11PoolKey;

        TcpServerConnection? connection = null;
        SessionEventArgs? openSession = null;
        var closeConnection = false;
        try
        {
            if (poolKey != null)
                server.TcpConnectionFactory.TryRentPooled(server, poolKey,
                    SslExtensions.Http11ProtocolAsList, out connection);

            if (connection == null)
            {
                // Resolve SNI host/port only on pool miss — warm keep-alive hits skip GetOriginHostPort.
                string host;
                int port;
                var sni = fwd.OriginAuthorityHost;
                if (!string.IsNullOrEmpty(sni))
                {
                    var colon = sni.LastIndexOf(':');
                    if (colon > 0 && int.TryParse(sni.AsSpan(colon + 1), out _))
                        sni = sni[..colon];
                    host = sni;
                    port = connectPort ?? (isHttps ? 443 : 80);
                }
                else
                {
                    (host, port) = request.GetOriginHostPort(isHttps ? 443 : 80);
                }

                openSession = coldOpenSessionFactory();
                connection = await server.TcpConnectionFactory.GetServerConnection(
                    server, host, port, HttpHeader.Version11, isHttps,
                    SslExtensions.Http11ProtocolAsList, false, openSession,
                    fwd.UpStreamEndPoint ?? server.UpStreamEndPoint,
                    fwd.CustomUpStreamProxy ?? (isHttps ? server.UpStreamHttpsProxy : server.UpStreamHttpProxy),
                    false, false, cancellationToken, connectHost, connectPort,
                    precomputedCacheKey: poolKey)
                    ?? throw new InvalidOperationException(
                        $"Failed to establish an HTTP/1.1 origin connection to '{host}:{port}'.");

                if (fwd.FlatConnectHost == null
                    && fwd.ProxyEndPoint is TransparentBaseProxyEndPoint store
                    && fwd.CustomUpStreamProxy == null
                    && (fwd.UpStreamEndPoint ?? server.UpStreamEndPoint) == null)
                {
                    store.CachedHttp11PoolKey = connection.CacheKey;
                    store.CachedHttp11PoolIsHttps = isHttps;
                }
            }

            // Inline H1 exchange — skip HttpWebClient + InternalDataStore on the warm path.
            request.Headers.RemoveHeader(KnownHeaders.Connection);
            var headerBuilder = HeaderBuilder.Rent();
            var bodyWritten = false;
            try
            {
                headerBuilder.WriteRequestLine(request.Method, request.RequestUriString8,
                    HttpHeader.Version11);
                headerBuilder.WriteHeaders(request.Headers, sendProxyAuthorization: false,
                    hostHeaderOverride: request.UpstreamCleartextHostOverride);
                var smallBody = fwd.SmallBody;
                if (smallBody is { Length: > 0 } && connection.Stream.TryDeferHeaders(headerBuilder))
                {
                    await connection.Stream.WriteAsync(smallBody, cancellationToken);
                    bodyWritten = true;
                }
                else
                {
                    await connection.Stream.WriteHeadersAsync(headerBuilder, cancellationToken);
                    if (smallBody is { Length: > 0 })
                    {
                        await connection.Stream.WriteAsync(smallBody, cancellationToken);
                        bodyWritten = true;
                    }
                }
            }
            finally
            {
                HeaderBuilder.Return(headerBuilder);
            }

            var httpStatus = await connection.Stream.ReadResponseStatus(cancellationToken);
                if (httpStatus == null)
                {
                    // A non-idempotent body is already on the wire. Do not classify that as retryable.
                    if (bodyWritten && request.Method is "POST" or "PUT")
                    {
                        throw new ProxyHttpException(
                            "Server connection was closed after the request body was written.", null, null);
                    }

                    throw new RetryableServerConnectionException(
                        ServerClosedBeforeResponseMessage);
                }

            // One-pass H1 headers → QPACK (no Response/HeaderCollection) for the interception-off
            // path. When fwd.Response is set (MITM unchanged-after-handlers), also seed that graph
            // so BeforeResponse can inspect/mutate before Preencoded or EncodeResponse emit.
            var populate = fwd.Response?.Headers;
            var parsed = await H3H1QpackResponseReader.TryReadAsync(
                connection.Stream, httpStatus.Value.StatusCode, qpackContext, cancellationToken,
                populate, fwd.ResponsePatch);
            if (parsed is null)
                throw new OperationCanceledException(cancellationToken);

            var statusCode = httpStatus.Value.StatusCode;
            if (fwd.Response != null)
            {
                fwd.Response.HttpVersion = HttpHeader.Version30;
                fwd.Response.StatusCode = statusCode;
                fwd.Response.StatusDescription =
                    GenericResponse.Get(statusCode) ?? string.Empty;
            }

            var method = request.Method;
            fwd.OriginStatus = statusCode;
            var contentLength = parsed.Value.ContentLength;
            var isChunked = parsed.Value.IsChunked;
            var connectionClose = parsed.Value.ConnectionClose;
            var mayHaveBody = ResponseMayHaveBody(statusCode, method, contentLength, isChunked,
                connectionClose);

            if (mayHaveBody)
            {
                if (!isChunked && contentLength >= 0 && contentLength <= 64 * 1024)
                {
                    byte[] bodyBytes;
                    var bodyLength = (int)contentLength;
                    var rented = false;
                    if (contentLength == 0)
                    {
                        bodyBytes = [];
                    }
                    else if (connection.Stream.Available >= bodyLength)
                    {
                        bodyBytes = server.BufferPool.GetBuffer(bodyLength);
                        if (!connection.Stream.TryCopyAvailableExact(bodyBytes.AsSpan(0, bodyLength)))
                        {
                            server.BufferPool.ReturnBuffer(bodyBytes);
                            bodyBytes = server.BufferPool.GetBuffer(bodyLength);
                            rented = true;
                            var offset = 0;
                            while (offset < bodyLength)
                            {
                                var read = await connection.Stream.ReadAsync(
                                    bodyBytes.AsMemory(offset, bodyLength - offset), cancellationToken);
                                if (read == 0)
                                    break;
                                offset += read;
                            }

                            if (offset != bodyLength)
                            {
                                closeConnection = true;
                                bodyLength = offset;
                            }
                        }
                        else
                        {
                            rented = true;
                        }
                    }
                    else
                    {
                        bodyBytes = server.BufferPool.GetBuffer(bodyLength);
                        rented = true;
                        var offset = 0;
                        while (offset < bodyLength)
                        {
                            var read = await connection.Stream.ReadAsync(
                                bodyBytes.AsMemory(offset, bodyLength - offset), cancellationToken);
                            if (read == 0)
                                break;
                            offset += read;
                        }

                        if (offset != bodyLength)
                        {
                            closeConnection = true;
                            bodyLength = offset;
                        }
                    }

                    fwd.PreencodedQpackHeaders = parsed.Value.QpackHeaders;
                    fwd.PreencodedQpackLength = parsed.Value.QpackLength;
                    fwd.PreencodedQpackRented = parsed.Value.QpackRented;
                    fwd.PreencodedBody = bodyBytes;
                    fwd.PreencodedBodyLength = bodyLength;
                    fwd.PreencodedBodyRented = rented;
                    if (fwd.Response != null)
                    {
                        // Copy for BeforeResponse; PreencodedBody remains the wire emit when unchanged.
                        var copy = bodyLength == 0 ? Array.Empty<byte>() : new byte[bodyLength];
                        if (bodyLength > 0)
                            Buffer.BlockCopy(bodyBytes, 0, copy, 0, bodyLength);
                        fwd.Response.Body = copy;
                        fwd.Response.BodyIsWireEncoded = true;
                        fwd.Response.IsBodyReceived = true;
                        fwd.Response.IsBodyRead = true;
                    }
                }
                else
                {
                    // Large / chunked / close-delimited: stream via PreencodedStreamBodyWriter.
                    var originConnection = connection;
                    var originIsChunked = isChunked;
                    var originContentLength = contentLength;
                    var trailingHeaders = new HeaderCollection();
                    fwd.PreencodedQpackHeaders = parsed.Value.QpackHeaders;
                    fwd.PreencodedQpackLength = parsed.Value.QpackLength;
                    fwd.PreencodedQpackRented = parsed.Value.QpackRented;
                    fwd.PreencodedStreamBodyWriter = async (clientBodyStream, ct) =>
                    {
                        IHttpStreamReader reader = originConnection.Stream;
                        using var limited = new LimitedStream(reader, server.BufferPool, originIsChunked,
                            originContentLength, trailingHeaders);
                        const int frameBytes = Http3Frame.RelayUnitBytes;
                        var buffer = server.BufferPool.GetBuffer(frameBytes);
                        try
                        {
                            var filled = 0;
                            while (true)
                            {
                                var read = await limited.ReadAsync(
                                    buffer.AsMemory(filled, frameBytes - filled), ct);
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
                            server.BufferPool.ReturnBuffer(buffer);
                        }
                    };
                    if (fwd.Response != null)
                        fwd.Response.StreamBodyWriter = fwd.PreencodedStreamBodyWriter;
                }
            }
            else
            {
                fwd.PreencodedQpackHeaders = parsed.Value.QpackHeaders;
                fwd.PreencodedQpackLength = parsed.Value.QpackLength;
                fwd.PreencodedQpackRented = parsed.Value.QpackRented;
                fwd.PreencodedBody = null;
                if (fwd.Response != null)
                {
                    fwd.Response.IsBodyReceived = true;
                    fwd.Response.IsBodyRead = true;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            closeConnection = true;
            throw;
        }
        finally
        {
            if (connection != null)
            {
                // Stream body writer owns the socket until the client DATA copy finishes.
                if (fwd.PreencodedStreamBodyWriter != null)
                {
                    var owned = connection;
                    var shouldClose = closeConnection;
                    var inner = fwd.PreencodedStreamBodyWriter;
                    fwd.PreencodedStreamBodyWriter = async (dest, ct) =>
                    {
                        var copyCompleted = false;
                        try
                        {
                            await inner(dest, ct);
                            copyCompleted = true;
                        }
                        finally
                        {
                            // Incomplete copy may leave unread CL bytes on the socket while
                            // HttpStream.Available is 0 (bytes already in the pump buffer). Pooling
                            // that connection poisons the next H3→H1 request into H3_INTERNAL_ERROR
                            // (seen with a slow consumer after the request was cancelled).
                            if (!copyCompleted
                                || (owned.Stream is Helpers.HttpStream residual && residual.DataAvailable))
                                shouldClose = true;
                            await server.TcpConnectionFactory.Release(owned, shouldClose);
                        }
                    };
                }
                else
                {
                    await server.TcpConnectionFactory.Release(connection, closeConnection);
                }
            }

            if (openSession != null)
            {
                openSession.CancellationTokenSource.Dispose();
                openSession.Dispose();
            }
        }

        _ = logger;
    }

    internal readonly struct FlatTcpResult
    {
        public byte[]? QpackHeaders { get; init; }

        public int QpackLength { get; init; }

        public bool QpackRented { get; init; }

        public byte[]? Body { get; init; }

        public int BodyLength { get; init; }

        public bool BodyRented { get; init; }

        public Func<Stream, CancellationToken, Task>? StreamBody { get; init; }
    }

    internal readonly struct FlatOriginTarget
    {
        internal string Host { get; init; }

        internal int Port { get; init; }

        internal bool IsHttps { get; init; }

        internal string HostHeader { get; init; }

        internal string? ConnectHost { get; init; }

        internal int? ConnectPort { get; init; }
    }

    internal static FlatOriginTarget ResolveFlatOriginTarget(ProxyEndPoint endPoint, string authority, bool isHttps, Http3AuthorityCache? authorities = null)
    {
        var hostHeader = authority;
        string? connectHost = null;
        int? connectPort = null;
        if (endPoint is TransparentBaseProxyEndPoint ep)
        {
            if (ep.ForwardCleartext)
                isHttps = false;
            if (!string.IsNullOrEmpty(ep.ForwardHost))
            {
                connectHost = ep.ForwardHost;
                connectPort = ep.ForwardPort;
                if (ep.ForwardCleartext)
                    hostHeader = Helpers.HttpHostHeader.Format(ep.ForwardHost, ep.ForwardPort ?? 80);
            }
        }

        var lookup = string.IsNullOrEmpty(authority) ? hostHeader : authority;
        var host = authorities != null && authorities.TryGetHost(lookup, out var cachedHost)
            ? cachedHost
            : HostFromAuthority(lookup);
        var port = connectPort ?? PortFromAuthority(string.IsNullOrEmpty(authority) ? hostHeader : authority, isHttps ? 443 : 80);
        return new FlatOriginTarget
        {
            Host = host,
            Port = port,
            IsHttps = isHttps,
            HostHeader = hostHeader,
            ConnectHost = connectHost,
            ConnectPort = connectPort,
        };
    }

    private static int PortFromAuthority(string authority, int fallback)
    {
        if (authority.Length > 0 && authority[0] == '[')
        {
            var closing = authority.IndexOf(']');
            if (closing > 1 && closing + 1 < authority.Length && authority[closing + 1] == ':'
                && int.TryParse(authority.AsSpan(closing + 2), out var v6)
                && v6 is > 0 and <= 65535)
                return v6;
            return fallback;
        }

        var colon = authority.LastIndexOf(':');
        if (colon > 0 && int.TryParse(authority.AsSpan(colon + 1), out var port) && port is > 0 and <= 65535)
            return port;
        return fallback;
    }

    /// <summary>
    ///     True when the unread window already holds a complete origin header block.
    ///     Leading blank lines are ignored: RFC 9112 allows them before the status line, and a
    ///     bare <c>\n\n</c> is not a finished response head.
    /// </summary>
    internal static bool HeaderBlockReady(HttpStream stream)
    {
        var span = stream.UnreadSpan;
        var i = SkipLeadingBlankLines(span);

        var sawStatus = false;
        var lineStart = i;
        for (; i < span.Length; i++)
        {
            if (span[i] != (byte)'\n')
            {
                continue;
            }

            var lineLen = i - lineStart;
            if (lineLen > 0 && span[i - 1] == (byte)'\r')
            {
                lineLen--;
            }

            if (lineLen == 0)
            {
                return sawStatus;
            }

            sawStatus = true;
            lineStart = i + 1;
        }

        return false;
    }

    internal static int SkipLeadingBlankLines(ReadOnlySpan<byte> span)
    {
        var i = 0;
        while (i < span.Length)
        {
            if (span[i] == (byte)'\n')
            {
                i++;
                continue;
            }

            if (span[i] == (byte)'\r' && i + 1 < span.Length && span[i + 1] == (byte)'\n')
            {
                i += 2;
                continue;
            }

            break;
        }

        return i;
    }

    /// <summary>
    ///     Reads the transport straight into the wire window until the header block is complete.
    ///     Used only when the first read did not already contain it.
    /// </summary>
    internal static async Task<bool> FillUntilHeaderBlockAsync(HttpStream stream, CancellationToken cancellationToken)
    {
        while (!HeaderBlockReady(stream))
        {
            if (!stream.TryPrepareFill(out var window))
                return false;

            int read;
            try
            {
                read = await stream.Transport.ReadAsync(window, cancellationToken);
            }
            catch (IOException)
            {
                stream.MarkTransportClosed();
                return false;
            }

            if (read == 0)
            {
                stream.MarkTransportClosed();
                return HeaderBlockReady(stream);
            }

            stream.CommitDirectFill(read);
        }

        return true;
    }

    internal static bool TryRentFlatOrigin(
        QuicClientConnection client, ProxyServer server, FlatOriginTarget target, out TcpServerConnection? connection)
    {
        connection = null;
        var cache = client.FlatOriginCache;
        if (cache == null || !cache.Matches(target.Host, target.Port, target.IsHttps, target.ConnectHost, target.ConnectPort))
            return false;

        var factory = server.TcpConnectionFactory;
        for (var i = 0; i < 4; i++)
        {
            TcpServerConnection? rented = null;
            var found = cache.Bucket != null
                && !cache.Bucket.IsRemoved
                && factory.TryRentFromBucket(server, cache.Bucket, SslExtensions.Http11ProtocolAsList, out rented);
            if (!found && cache.PoolKey != null)
                found = factory.TryRentPooled(server, cache.PoolKey, SslExtensions.Http11ProtocolAsList, out rented);
            if (!found || rented == null)
                return false;
            if (!rented.IsClosed && rented.Stream.UnreadCount == 0)
            {
                if (rented.PoolBucket != null && !rented.PoolBucket.IsRemoved)
                    cache.Bucket = rented.PoolBucket;
                connection = rented;
                return true;
            }

            ReleaseFlatOrigin(server, rented, true);
        }

        return false;
    }

    internal static void RememberFlatOrigin(QuicClientConnection client, FlatOriginTarget target, TcpServerConnection connection)
    {
        var cache = client.FlatOriginCache ??= new H3FlatOriginCache();
        cache.Host = target.Host;
        cache.Port = target.Port;
        cache.IsHttps = target.IsHttps;
        cache.ConnectHost = target.ConnectHost;
        cache.ConnectPort = target.ConnectPort ?? 0;
        if (!string.IsNullOrEmpty(connection.CacheKey))
            cache.PoolKey = connection.CacheKey;
        if (connection.PoolBucket != null && !connection.PoolBucket.IsRemoved)
            cache.Bucket = connection.PoolBucket;
    }

    internal static void RememberEndpointPoolKey(
        ProxyEndPoint endPoint, BeforeQuicAuthenticateEventArgs authArgs, ProxyServer server,
        FlatOriginTarget target, TcpServerConnection connection)
    {
        if (target.ConnectHost != null || authArgs.CustomUpStreamProxy != null || server.UpStreamEndPoint != null)
            return;
        if (endPoint is not TransparentBaseProxyEndPoint store)
            return;
        store.CachedHttp11PoolKey = connection.CacheKey;
        store.CachedHttp11PoolIsHttps = target.IsHttps;
    }

    internal static void ReleaseFlatOrigin(ProxyServer server, TcpServerConnection? connection, bool close)
    {
        if (connection == null)
            return;
        var pending = server.TcpConnectionFactory.Release(connection, close, immediateClose: close);
        if (!pending.IsCompleted)
            pending.GetAwaiter().GetResult();
    }

    internal static async Task<TcpServerConnection?> DialFlatOriginAsync(
        ProxyServer server, QuicClientConnection client, FlatOriginTarget target,
        BeforeQuicAuthenticateEventArgs authArgs, CancellationToken cancellationToken,
        ProxyEndPoint endPoint)
    {
        var cache = client.FlatOriginCache;
        string? key = cache != null
            && cache.Matches(target.Host, target.Port, target.IsHttps, target.ConnectHost, target.ConnectPort)
            ? cache.PoolKey
            : null;
        var external = authArgs.CustomUpStreamProxy
            ?? (target.IsHttps ? server.UpStreamHttpsProxy : server.UpStreamHttpProxy);
        // A null session skips ServerCertificateValidationCallback, so an untrusted origin fails
        // the handshake and the HTTP/3 stream ends as H3_INTERNAL_ERROR. The stub exists only so
        // that callback runs. target.Host stays the SNI name; ConnectHost and ConnectPort stay the
        // TCP target (ForwardHost 127.0.0.1 with SNI localhost).
        if (target.IsHttps
            && (server.HasServerCertificateValidationCallback || server.HasClientCertificateSelectionCallback))
        {
            return await DialFlatOriginWithCertificateCallbacksAsync(
                server, client, endPoint, target, external, key, cancellationToken);
        }

        return await server.TcpConnectionFactory.GetServerConnection(
            server, target.Host, target.Port, target.IsHttps,
            SslExtensions.Http11ProtocolAsList, server.UpStreamEndPoint, external, cancellationToken,
            target.ConnectHost, target.ConnectPort, key);
    }

    internal static Task<TcpServerConnection?> DialInlineHttp2OriginAsync(
        ProxyServer server, QuicClientConnection client, ProxyEndPoint endPoint,
        FlatOriginTarget target, BeforeQuicAuthenticateEventArgs authArgs, CancellationToken cancellationToken)
    {
        var external = authArgs.CustomUpStreamProxy
            ?? (target.IsHttps ? server.UpStreamHttpsProxy : server.UpStreamHttpProxy);
        var protocols = target.IsHttps ? SslExtensions.Http2ProtocolAsList : null;
        return DialInlineHttp2OriginWithCallbacksAsync(
            server, client, endPoint, target, external, protocols, cancellationToken);
    }

    private static async Task<TcpServerConnection?> DialInlineHttp2OriginWithCallbacksAsync(
        ProxyServer server, QuicClientConnection client, ProxyEndPoint endPoint,
        FlatOriginTarget target, IExternalProxy? external, List<System.Net.Security.SslApplicationProtocol>? protocols,
        CancellationToken cancellationToken)
    {
        var stub = new CancellationTokenSource();
        var placeholder = new HttpClientStream(server, client, Stream.Null, server.BufferPool,
            CancellationToken.None, rentReadBuffer: false);
        var session = new SessionEventArgs(server, endPoint, placeholder, null, stub) { IsFastPath = true };
        try
        {
            return await server.TcpConnectionFactory.GetServerConnection(
                server, target.Host, target.Port, HttpHeader.Version20, target.IsHttps,
                protocols, false, session, server.UpStreamEndPoint, external,
                noCache: true, prefetch: false, cancellationToken,
                target.ConnectHost, target.ConnectPort,
                server.UpStreamEndPointIPv4, server.UpStreamEndPointIPv6, null, null).ConfigureAwait(false);
        }
        finally
        {
            session.Dispose();
            stub.Dispose();
            await placeholder.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task<TcpServerConnection?> DialFlatOriginWithCertificateCallbacksAsync(
        ProxyServer server, QuicClientConnection client, ProxyEndPoint endPoint, FlatOriginTarget target,
        IExternalProxy? external, string? poolKey, CancellationToken cancellationToken)
    {
        var stub = new CancellationTokenSource();
        var placeholder = new HttpClientStream(server, client, Stream.Null, server.BufferPool,
            CancellationToken.None, rentReadBuffer: false);
        var session = new SessionEventArgs(server, endPoint, placeholder, null, stub) { IsFastPath = true };
        try
        {
            return await server.TcpConnectionFactory.GetServerConnection(
                server, target.Host, target.Port, HttpHeader.Version11, target.IsHttps,
                SslExtensions.Http11ProtocolAsList, false, session, server.UpStreamEndPoint, external,
                false, false, cancellationToken, target.ConnectHost, target.ConnectPort,
                server.UpStreamEndPointIPv4, server.UpStreamEndPointIPv6, null, poolKey);
        }
        finally
        {
            session.Dispose();
            stub.Dispose();
            await placeholder.DisposeAsync();
        }
    }

    private static bool CanRetryFlatOrigin(string method, int attempt, bool bodyCommitted) =>
        attempt == 0 && !bodyCommitted && method is "GET" or "HEAD" or "DELETE" or "OPTIONS";

    private static bool IsStaleOriginIo(Exception ex) =>
        ex is IOException or ObjectDisposedException or RetryableServerConnectionException;

    private static void FreeHeldFlat(
        ProxyServer server, ref byte[]? qpack, ref bool qpackRented, ref byte[]? body, ref bool bodyRented)
    {
        if (qpackRented && qpack != null)
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(qpack);
            System.Buffers.ArrayPool<byte>.Shared.Return(qpack);
        }

        qpack = null;
        qpackRented = false;
        if (bodyRented && body != null)
            server.BufferPool.ReturnBuffer(body);
        body = null;
        bodyRented = false;
    }

    /// <summary>
    ///     H3→H1 exchange. The origin socket is rented from the connection's cached bucket.
    ///     No <see cref="SessionEventArgs"/>, <see cref="Request"/>, or <see cref="HeaderCollection"/> on the small-response path.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal static async ValueTask<FlatTcpResult> ForwardOverTcpFlatAsync(
        ProxyEndPoint endPoint,
        string method,
        string authority,
        string path,
        bool isHttps,
        List<(string Name, string Value)> headers,
        byte[]? smallBody,
        ProxyServer server,
        ILogger logger,
        CancellationToken cancellationToken,
        QpackContext? qpackContext,
        QuicClientConnection clientConnection,
        BeforeQuicAuthenticateEventArgs authArgs,
        Http3QuicStream? respondOn = null,
        Action<SessionEventArgs?, Http3StreamState>? onSessionCreated = null,
        Http3Connection? streamOwner = null,
        TcpServerConnection? preconnected = null,
        bool skipOriginWrite = false)
    {
        var target = ResolveFlatOriginTarget(endPoint, authority, isHttps, qpackContext?.AuthorityCache);
        CancellationTokenSource? cts = null;
        CancellationTokenRegistration link = default;
        Http3StreamState? streamState = null;
        var token = cancellationToken;
        TcpServerConnection? connection = null;
        var closeConnection = false;
        byte[]? qpack = null;
        var qpackRented = false;
        byte[]? bodyBytes = null;
        var bodyRented = false;
        var transferred = false;
        try
        {
            if (respondOn != null)
            {
                if (FlatOriginTimeoutActive(
                        server.RequestTimeoutSeconds, server.IdleReadTimeoutSeconds, server.ResponseHeaderTimeoutSeconds))
                {
                    cts = BindFlatOriginTimeout(server, cancellationToken, out token, out link);
                    streamState = new Http3StreamState(respondOn.Id, sessionArgs: null, cts);
                    streamOwner?.RegisterActiveStream(respondOn.Id, streamState);
                    onSessionCreated?.Invoke(null, streamState);
                }
                else
                {
                    token = SharedFlatReadToken(cancellationToken);
                }

                if (smallBody == null && !respondOn.IsAtReadEnd)
                    await Http3RequestStream.DrainClientFinOnlyAsync(respondOn, token);
                if (streamState != null)
                    streamState.RequestClosed = true;
            }

            FlatTcpResult flat = default;
            var produced = false;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var bodyCommitted = smallBody is { Length: > 0 } && method is "POST" or "PUT";
                try
                {
                    if (attempt == 0 && preconnected != null)
                    {
                        connection = preconnected;
                        preconnected = null;
                    }
                    else if (!(attempt == 0
                          && TryRentFlatOrigin(clientConnection, server, target, out var rented)
                          && rented != null))
                    {
                        connection = await DialFlatOriginAsync(server, clientConnection, target, authArgs, token, endPoint)
                            ?? throw new InvalidOperationException(
                                $"Failed to establish an HTTP/1.1 origin connection to '{target.Host}:{target.Port}'.");
                        RememberFlatOrigin(clientConnection, target, connection);
                        RememberEndpointPoolKey(endPoint, authArgs, server, target, connection);
                    }
                    else
                    {
                        connection = rented;
                    }

                    if (!skipOriginWrite)
                    {
                    var headerBuilder = HeaderBuilder.Rent();
                    try
                    {
                        WriteFlatRequest(headerBuilder, method, path, target.HostHeader, headers);
                        var segment = headerBuilder.GetBuffer();
                        if (smallBody is { Length: > 0 })
                        {
                            var total = segment.Count + smallBody.Length;
                            var combined = System.Buffers.ArrayPool<byte>.Shared.Rent(total);
                            try
                            {
                                segment.AsSpan().CopyTo(combined);
                                smallBody.AsSpan().CopyTo(combined.AsSpan(segment.Count));
                                await connection.Stream.Transport.WriteAsync(combined.AsMemory(0, total), token);
                            }
                            finally
                            {
                                System.Buffers.ArrayPool<byte>.Shared.Return(combined);
                            }
                        }
                        else
                        {
                            await connection.Stream.Transport.WriteAsync(segment.AsMemory(), token);
                        }
                    }
                    finally
                    {
                        HeaderBuilder.Return(headerBuilder);
                    }
                    }

                    skipOriginWrite = false;

                    if (!HeaderBlockReady(connection.Stream))
                    {
                        if (connection.Stream.TryPrepareFill(out var window))
                        {
                            int read;
                            try
                            {
                                read = await connection.Stream.Transport.ReadAsync(window, token);
                            }
                            catch (IOException)
                            {
                                connection.Stream.MarkTransportClosed();
                                read = 0;
                            }

                            if (read == 0)
                                connection.Stream.MarkTransportClosed();
                            else
                                connection.Stream.CommitDirectFill(read);
                        }

                        if (!HeaderBlockReady(connection.Stream) && !connection.Stream.IsClosed)
                            await FillUntilHeaderBlockAsync(connection.Stream, token);
                    }

                    if (!HeaderBlockReady(connection.Stream))
                    {
                        ReleaseFlatOrigin(server, connection, true);
                        connection = null;
                        if (CanRetryFlatOrigin(method, attempt, bodyCommitted))
                            continue;
                        if (bodyCommitted)
                            throw new ProxyHttpException(
                                "Server connection was closed after the request body was written.", null, null);
                        throw new RetryableServerConnectionException(
                            ServerClosedBeforeResponseMessage);
                    }

                    ResponseStatusInfo? httpStatus = null;
                    H3H1QpackResponseReader.Result? parsed = null;
                    while (true)
                    {
                        httpStatus = await connection.Stream.ReadResponseStatus(token);
                        if (httpStatus == null)
                        {
                            ReleaseFlatOrigin(server, connection, true);
                            connection = null;
                            if (CanRetryFlatOrigin(method, attempt, bodyCommitted))
                                break;
                            if (bodyCommitted)
                                throw new ProxyHttpException(
                                    "Server connection was closed after the request body was written.", null, null);
                            throw new RetryableServerConnectionException(
                                ServerClosedBeforeResponseMessage);
                        }

                        parsed = await H3H1QpackResponseReader.TryReadAsync(
                            connection.Stream, httpStatus.Value.StatusCode, qpackContext, token);
                        if (parsed is null)
                            throw new OperationCanceledException(token);

                        if (httpStatus.Value.StatusCode is >= 100 and < 200)
                        {
                            if (parsed.Value.QpackRented)
                            {
                                System.Security.Cryptography.CryptographicOperations.ZeroMemory(parsed.Value.QpackHeaders);
                                System.Buffers.ArrayPool<byte>.Shared.Return(parsed.Value.QpackHeaders);
                            }
                            parsed = null;
                            if (!HeaderBlockReady(connection.Stream) && !connection.Stream.IsClosed)
                                await FillUntilHeaderBlockAsync(connection.Stream, token);
                            continue;
                        }

                        break;
                    }

                    if (connection == null)
                        continue;

                    qpack = parsed!.Value.QpackHeaders;
                    qpackRented = parsed.Value.QpackRented;
                    var qpackLength = parsed.Value.QpackLength;
                    var contentLength = parsed.Value.ContentLength;
                    var isChunked = parsed.Value.IsChunked;
                    var connectionClose = parsed.Value.ConnectionClose;
                    closeConnection |= connectionClose;
                    var mayHaveBody = ResponseMayHaveBody(
                        httpStatus!.Value.StatusCode, method, contentLength, isChunked, connectionClose);
                    var bodyLength = 0;
                    Func<Stream, CancellationToken, Task>? streamBody = null;
                    if (mayHaveBody)
                    {
                        if (!isChunked && contentLength >= 0 && contentLength <= 64 * 1024)
                        {
                            bodyLength = (int)contentLength;
                            if (bodyLength == 0)
                            {
                                bodyBytes = [];
                            }
                            else
                            {
                                bodyBytes = server.BufferPool.GetBuffer(bodyLength);
                                bodyRented = true;
                                var offset = 0;
                                while (offset < bodyLength)
                                {
                                    var unread = connection.Stream.UnreadCount;
                                    if (unread > 0)
                                    {
                                        var take = Math.Min(unread, bodyLength - offset);
                                        if (!connection.Stream.TryCopyAvailableExact(bodyBytes.AsSpan(offset, take)))
                                            break;
                                        offset += take;
                                        continue;
                                    }

                                    var read = await connection.Stream.Transport.ReadAsync(
                                        bodyBytes.AsMemory(offset, bodyLength - offset), token);
                                    if (read == 0)
                                        break;
                                    offset += read;
                                }

                                if (offset != bodyLength)
                                {
                                    closeConnection = true;
                                    bodyLength = offset;
                                }
                            }
                        }
                        else
                        {
                            var originConnection = connection;
                            var originIsChunked = isChunked;
                            var originContentLength = contentLength;
                            var trailingHeaders = new HeaderCollection();
                            streamBody = async (clientBodyStream, ct) =>
                            {
                                IHttpStreamReader reader = originConnection.Stream;
                                using var limited = new LimitedStream(reader, server.BufferPool, originIsChunked,
                                    originContentLength, trailingHeaders);
                                const int frameBytes = Http3Frame.RelayUnitBytes;
                                var buffer = server.BufferPool.GetBuffer(frameBytes);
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
                                    server.BufferPool.ReturnBuffer(buffer);
                                }
                            };
                        }
                    }

                    if (connection.Stream.IsClosed)
                        closeConnection = true;

                    if (streamBody != null && connection != null)
                    {
                        var owned = connection;
                        var shouldClose = closeConnection;
                        var inner = streamBody;
                        streamBody = async (dest, ct) =>
                        {
                            var copyCompleted = false;
                            try
                            {
                                await inner(dest, ct);
                                copyCompleted = true;
                            }
                            finally
                            {
                                if (!copyCompleted
                                    || (owned.Stream is Helpers.HttpStream residual && residual.DataAvailable))
                                    shouldClose = true;
                                ReleaseFlatOrigin(server, owned, shouldClose);
                            }
                        };
                        connection = null;
                    }

                    if (connection != null)
                    {
                        var closing = closeConnection || connection.Stream.IsClosed;
                        ReleaseFlatOrigin(server, connection, closing);
                        RememberFlatOrigin(clientConnection, target, connection);
                        connection = null;
                    }

                    var ownedQpack = qpack;
                    var ownedQpackRented = qpackRented;
                    var ownedBody = bodyBytes;
                    var ownedBodyRented = bodyRented;
                    qpack = null;
                    qpackRented = false;
                    bodyBytes = null;
                    bodyRented = false;
                    flat = new FlatTcpResult
                    {
                        QpackHeaders = ownedQpack,
                        QpackLength = qpackLength,
                        QpackRented = ownedQpackRented,
                        Body = ownedBody,
                        BodyLength = bodyLength,
                        BodyRented = ownedBodyRented,
                        StreamBody = streamBody,
                    };
                    produced = true;
                    break;
                }
                catch (Exception ex) when (attempt == 0 && connection != null && !bodyCommitted
                    && CanRetryFlatOrigin(method, attempt, bodyCommitted) && IsStaleOriginIo(ex))
                {
                    ReleaseFlatOrigin(server, connection, true);
                    connection = null;
                    FreeHeldFlat(server, ref qpack, ref qpackRented, ref bodyBytes, ref bodyRented);
                }
            }

            if (!produced)
                throw new RetryableServerConnectionException(
                    ServerClosedBeforeResponseMessage);

            if (respondOn == null)
            {
                transferred = true;
                return flat;
            }

            try
            {
                if (flat.QpackHeaders == null)
                {
                    await Http3RequestStream.SendPreencodedResponseAsync(
                        respondOn, H3SessionlessDispatch.StatusBlock(503), ReadOnlyMemory<byte>.Empty, null, token);
                }
                else
                {
                    var body = flat.Body;
                    var bodyLen = flat.BodyLength;
                    ReadOnlyMemory<byte> bodyMem = body is { Length: > 0 }
                        ? body.AsMemory(0, Math.Min(bodyLen, body.Length))
                        : ReadOnlyMemory<byte>.Empty;
                    await Http3RequestStream.SendPreencodedResponseAsync(
                        respondOn, flat.QpackHeaders, bodyMem, flat.StreamBody, token, qpackLength: flat.QpackLength);
                }
            }
            finally
            {
                if (flat.BodyRented && flat.Body != null)
                    server.BufferPool.ReturnBuffer(flat.Body);
                if (flat.QpackRented && flat.QpackHeaders != null)
                {
                    var len = flat.QpackLength > 0
                        ? Math.Min(flat.QpackLength, flat.QpackHeaders.Length)
                        : flat.QpackHeaders.Length;
                    System.Security.Cryptography.CryptographicOperations.ZeroMemory(flat.QpackHeaders.AsSpan(0, len));
                    System.Buffers.ArrayPool<byte>.Shared.Return(flat.QpackHeaders);
                }
            }

            qpackContext?.InFlightMinAbsoluteIndex.TryRemove(respondOn.Id, out _);
            if (streamState != null)
                streamState.ResponseClosed = true;
            if (respondOn.CanWrite)
                respondOn.CompleteWrites();
            return default;
        }
        catch (Exception ex) when (respondOn != null && Http3RequestStream.IsQuicAbort(ex))
        {
            closeConnection = true;
            if (logger.IsEnabled(LogLevel.Debug))
                logger.LogDebug(ex, "HTTP/3 flat H1 stream {StreamId} write aborted by peer", respondOn.Id);
            return default;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            closeConnection = true;
            throw;
        }
        finally
        {
            if (!transferred)
                FreeHeldFlat(server, ref qpack, ref qpackRented, ref bodyBytes, ref bodyRented);
            if (connection != null)
                ReleaseFlatOrigin(server, connection, closeConnection);
            await link.DisposeAsync().ConfigureAwait(false);
            if (cts != null && streamState != null
                && Interlocked.CompareExchange(ref streamState.FinalizedFlag, 1, 0) == 0)
            {
                try
                {
                    if (!cts.IsCancellationRequested)
                        await cts.CancelAsync().ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                    // Already torn down.
                }

                server.ReturnSessionCancellation(cts);
            }
        }
    }

    internal static void WriteFlatRequest(
        HeaderBuilder builder,
        string method,
        string path,
        string hostHeader,
        List<(string Name, string Value)> headers,
        bool chunkedBody = false)
    {
        builder.WriteRequestLine(method, string.IsNullOrEmpty(path) ? "/" : path, HttpHeader.Version11);
        var wroteHost = false;
        foreach (var (name, value) in headers)
        {
            if (name.Equals("connection", StringComparison.OrdinalIgnoreCase)
                || name.Equals("keep-alive", StringComparison.OrdinalIgnoreCase)
                || name.Equals("proxy-connection", StringComparison.OrdinalIgnoreCase))
                continue;
            if (chunkedBody && name.Equals("content-length", StringComparison.OrdinalIgnoreCase))
                continue;
            if (name.Equals("host", StringComparison.OrdinalIgnoreCase))
            {
                builder.WriteHeader("host", hostHeader);
                wroteHost = true;
                continue;
            }

            builder.WriteHeader(name, value);
        }

        if (!wroteHost && hostHeader.Length > 0)
            builder.WriteHeader("host", hostHeader);
        if (chunkedBody)
            builder.WriteHeader("transfer-encoding", "chunked");
        builder.WriteLine();
    }

    internal static bool FlatOriginTimeoutActive(int requestTimeoutSeconds, int idleReadTimeoutSeconds, int responseHeaderTimeoutSeconds) =>
        PositiveTimeout(requestTimeoutSeconds) || PositiveTimeout(idleReadTimeoutSeconds) || PositiveTimeout(responseHeaderTimeoutSeconds);

    internal static int FlatOriginTimeoutMilliseconds(int requestTimeoutSeconds, int idleReadTimeoutSeconds, int responseHeaderTimeoutSeconds)
    {
        var chosen = 0;
        Consider(requestTimeoutSeconds);
        Consider(idleReadTimeoutSeconds);
        Consider(responseHeaderTimeoutSeconds);
        return chosen;

        void Consider(int seconds)
        {
            if (!PositiveTimeout(seconds))
                return;
            var ms = seconds > int.MaxValue / 1000 ? int.MaxValue : seconds * 1000;
            if (chosen == 0 || ms < chosen)
                chosen = ms;
        }
    }

    internal static CancellationToken SharedFlatReadToken(CancellationToken caller) =>
        caller.CanBeCanceled ? caller : CancellationToken.None;

    internal static CancellationTokenSource BindFlatOriginTimeout(
        ProxyServer server, CancellationToken caller, out CancellationToken token, out CancellationTokenRegistration link)
    {
        var cts = server.RentSessionCancellation();
        var ms = FlatOriginTimeoutMilliseconds(
            server.RequestTimeoutSeconds, server.IdleReadTimeoutSeconds, server.ResponseHeaderTimeoutSeconds);
        if (ms > 0)
            cts.CancelAfter(ms);
        link = default;
        if (caller.CanBeCanceled)
        {
            link = caller.UnsafeRegister(static state =>
            {
                var source = (CancellationTokenSource)state!;
                try
                {
                    if (!source.IsCancellationRequested)
                        source.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // The stream CTS was already returned.
                }
            }, cts);
        }

        token = cts.Token;
        return cts;
    }

    private static bool PositiveTimeout(int seconds) => seconds > 0;

    private static string HostFromAuthority(string authority) => Http3AuthorityCache.HostOf(authority);

    /// <summary>
    ///     Reads the origin's status and headers. This bridge has no response-header deadline of its own, so
    ///     only the per-try deadline from a retry policy applies here.
    /// </summary>
    private static async Task ReceiveOriginHeadersAsync(SessionEventArgs sessionArgs, CancellationToken cancellationToken)
    {
        if (sessionArgs.Extras is not { PerTryTimeoutActive: true } || sessionArgs.ResponseHeaderTimeout is not { } perTry)
        {
            await sessionArgs.HttpClient.ReceiveResponse(cancellationToken);
            return;
        }

        using var deadline = sessionArgs.Deadlines.Start(cancellationToken, perTry, ProxyTimeoutKind.ResponseHeader);
        try
        {
            await sessionArgs.HttpClient.ReceiveResponse(deadline.Token);
        }
        catch (OperationCanceledException ex)
        {
            deadline.ThrowIfTimedOut(ex);
        }
    }

    private static async Task<bool> ForwardOverTcpAsync( // NOSONAR S3776 -- This protocol/state-machine path shares mutable parsing or transport state; splitting it further would create disproportionate regression risk.
        SessionEventArgs sessionArgs,
        ProxyServer server,
        CancellationToken cancellationToken,
        Func<Response, CancellationToken, Task>? onInterimResponse = null,
        bool allowStatusRetry = true)
    {
        var request = sessionArgs.HttpClient.Request;

        // Prefer live pump (H3 client DATA → H1 body). Fall back to full buffer only when a
        // BeforeRequest handler already called GetRequestBody, or no pump is available.
        var streamRequestBody = !request.IsBodyRead && sessionArgs.Http3RequestBodyPump != null;
        var smallBody = streamRequestBody
            && request.HasBody
            && request.ContentLength >= 0
            && request.ContentLength <= H3SessionlessDispatch.MaxSmallBodyBytes;
        if (!streamRequestBody && !request.IsBodyReceived && sessionArgs.Http3BufferedBodyReader != null)
        {
            if (request.HasBody)
            {
                await sessionArgs.GetRequestBody(cancellationToken);
            }
            else
            {
                // Consume FIN for bodiless requests (GET) without exposing a body.
                _ = await sessionArgs.Http3BufferedBodyReader(cancellationToken);
                sessionArgs.Http3BufferedBodyReader = null;
                sessionArgs.Http3RequestBodyPump = null;
                request.IsBodyReceived = true;
            }
        }
        else if (!request.HasBody && !request.IsBodyReceived && sessionArgs.Http3RequestBodyPump != null)
        {
            // Drain client FIN with no body octets (GET) so MsQuic is not left with unread DATA.
            await sessionArgs.Http3RequestBodyPump(static (_, _) => default, cancellationToken);
        }

        // SendRequest uses HTTP/1.x framing. Translate H2/H3-shaped requests the same way
        // Http2ToHttp11BridgeHandler does before hitting the wire.
        var needsHttp11Wire = request.HttpVersion.Major >= 2;
        var clientHttpVersion = request.HttpVersion;
        byte[]? body = null;
        if (needsHttp11Wire)
        {
            request.HttpVersion = HttpHeader.Version11;
            if (string.IsNullOrEmpty(request.Host) && request.Authority.Length > 0)
                request.Host = request.Authority.GetString();

            var cookieHeaders = request.Headers.GetHeaders("Cookie");
            if (cookieHeaders is { Count: > 1 })
            {
                var combined = string.Join("; ", cookieHeaders.Select(h => h.Value));
                request.Headers.RemoveHeader("Cookie");
                request.Headers.AddHeader("Cookie", combined);
            }

            if (!streamRequestBody)
            {
                // GetRequestBody() leaves plain bytes; CompressBody respects BodyIsWireEncoded so
                // any remaining wire buffer is not double-compressed onto the H1 origin.
                body = request.BodyAvailable || request.HasBody
                    ? request.CompressBodyAndUpdateContentLength()
                    : null;
            }
            else if (request.ContentLength < 0 && !request.IsChunked)
            {
                // Unknown length over H3 → chunked on the H1 wire.
                request.Headers.AddHeader(KnownHeaders.TransferEncoding, KnownHeaders.TransferEncodingChunked);
            }
            // else: client-declared content-length is already correct for the streamed body.
            // UpdateContentLength() must NOT run here — it stamps BodyInternal?.Length ?? 0 and
            // would rewrite content-length to 0 (same bug H2→H1 already documents).
        }

        // Small known-length upload: buffer the whole body in one pooled buffer and write it
        // in one go, bypassing the SPSC ring (same fast path as the session-less H3 origin).
        byte[]? smallBodyBuffer = null;
        int smallBodyFilled = 0;
        if (smallBody && sessionArgs.Http3RequestBodyPump is { } smallPump)
        {
            smallBodyBuffer = ArrayPool<byte>.Shared.Rent((int)request.ContentLength);
            try
            {
                await smallPump((data, ct) =>
                {
                    if (!data.IsEmpty)
                    {
                        data.Span.CopyTo(smallBodyBuffer.AsSpan(smallBodyFilled));
                        smallBodyFilled += data.Length;
                    }
                    return default;
                }, cancellationToken);
            }
            catch
            {
                ArrayPool<byte>.Shared.Return(smallBodyBuffer);
                smallBodyBuffer = null;
                throw;
            }
        }

        TcpServerConnection? connection = null;
        var closeConnection = true;
        SohSpscRingBuffer? earlyBodyChannel = null;
        Task? earlyBodyPump = null;
        Task? uploadTask = null;
        try
        {
            var isHttps = sessionArgs.IsHttps;
            if (sessionArgs.ProxyEndPoint is TransparentBaseProxyEndPoint { ForwardCleartext: true })
                isHttps = false;

            var (host, port) = request.GetOriginHostPort(isHttps ? 443 : 80);

            var (connectHost, connectPort) = ResolveTransparentForwardTarget(sessionArgs);

            // Shared pool under multiplexed H3 fan-out — same as H2→H1 (noCache caused port storms).
            string? poolKey = null;
            if (sessionArgs.ProxyEndPoint is TransparentBaseProxyEndPoint poolEp
                && poolEp.CachedHttp11PoolKey != null
                && poolEp.CachedHttp11PoolIsHttps == isHttps)
            {
                poolKey = poolEp.CachedHttp11PoolKey;
            }

            // Phase 3: when streaming an upload, start reading client DATA into a bounded SPSC
            // ring in parallel with the origin TCP/TLS connect so MsQuic is not stalled on a
            // full window. Small known-length bodies are already buffered and skip the ring.
            if (streamRequestBody && request.HasBody && sessionArgs.Http3RequestBodyPump != null && !smallBody)
            {
                earlyBodyChannel = new SohSpscRingBuffer(256);
                var pump = sessionArgs.Http3RequestBodyPump;
                var ring = earlyBodyChannel;
                earlyBodyPump = pump(
                    async (data, ct) =>
                    {
                        if (data.IsEmpty)
                            return;
                        await ring.WriteAsync(data, ct);
                    },
                    cancellationToken).ContinueWith(t =>
                {
                    ring.Complete(t.Exception?.GetBaseException());
                }, TaskScheduler.Default);
            }

            try
            {
                connection = await server.TcpConnectionFactory.GetServerConnection(
                    server, host, port, HttpHeader.Version11, isHttps, SslExtensions.Http11ProtocolAsList,
                    false, sessionArgs, sessionArgs.HttpClient.UpStreamEndPoint ?? server.UpStreamEndPoint,
                    sessionArgs.CustomUpStreamProxyUsed ?? (isHttps ? server.UpStreamHttpsProxy : server.UpStreamHttpProxy),
                    false, false, cancellationToken, connectHost, connectPort,
                    precomputedCacheKey: poolKey);
            }
            catch
            {
                // Connect failed: stop the early pump so MsQuic is not left with unread DATA.
                earlyBodyChannel?.Complete(null);
                if (earlyBodyPump != null)
                {
                    try { await earlyBodyPump; }
                    catch { /* best effort */ }
                }

                throw;
            }

            if (poolKey == null
                && sessionArgs.ProxyEndPoint is TransparentBaseProxyEndPoint storePoolEp
                && sessionArgs.CustomUpStreamProxyUsed == null
                && (sessionArgs.HttpClient.UpStreamEndPoint ?? server.UpStreamEndPoint) == null)
            {
                storePoolEp.CachedHttp11PoolKey = connection!.CacheKey;
                storePoolEp.CachedHttp11PoolIsHttps = isHttps;
            }

            sessionArgs.HttpClient.SetConnection(connection
                ?? throw new InvalidOperationException(
                    $"Failed to establish an HTTP/1.1 origin connection to '{host}:{port}'."));
            sessionArgs.HttpClient.Request.ApplyTransparentForwardCleartextHost(sessionArgs.ProxyEndPoint);
            await sessionArgs.HttpClient.SendRequest(
                server.Enable100ContinueBehaviour, sessionArgs.IsTransparent,
                sessionArgs.OriginHttpVersionPolicy ?? server.OriginHttpVersionPolicy, cancellationToken);

            // Streamed uploads: start the origin body write in parallel with ReceiveResponse so an
            // early-responding origin can push response headers/body while the remaining request
            // bytes are still in flight (full duplex).
            // Buffered bodies stay half-duplex (write then read).
            if (needsHttp11Wire && request.HasBody && !request.ExpectationFailed)
            {
                if (streamRequestBody)
                {
                    var bodyWriter = new Helpers.BodyStreamWriter(connection.Stream, request.IsChunked);
                    var trailing = request.HasTrailingHeaders ? request.TrailingHeaders : null;
                    if (smallBody)
                    {
                        // Buffered small body: one write, no ring, no pump.
                        await bodyWriter.WriteAsync(smallBodyBuffer!.AsMemory(0, smallBodyFilled), cancellationToken);
                        await bodyWriter.CompleteAsync(trailing, cancellationToken);
                    }
                    else
                    {
                        var earlyChannel = earlyBodyChannel;
                        var earlyPump = earlyBodyPump;
                        var bodyPump = sessionArgs.Http3RequestBodyPump;
                        uploadTask = PumpUploadAsync().AsTask();

                        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
                        async ValueTask PumpUploadAsync()
                        {
                            try
                            {
                                if (earlyChannel != null)
                                {
                                    const int CoalesceBytes = 64 * 1024;
                                    var coalesce = ArrayPool<byte>.Shared.Rent(CoalesceBytes);
                                    try
                                    {
                                        while (true)
                                        {
                                            var chunk = await earlyChannel.ReadAsync(cancellationToken);
                                            if (chunk is null)
                                                break;

                                            var batchLength = 0;
                                            var (buffer, length) = chunk.Value;
                                            try
                                            {
                                                if (length > 0)
                                                {
                                                    buffer.AsSpan(0, length).CopyTo(coalesce);
                                                    batchLength = length;
                                                }
                                            }
                                            finally
                                            {
                                                Array.Clear(buffer, 0, length);
                                                ArrayPool<byte>.Shared.Return(buffer);
                                            }

                                            // Drain every slot already published into the same coalescing buffer so
                                            // the origin sees one write per batch instead of one per 16 KiB slot.
                                            while (batchLength < CoalesceBytes && earlyChannel.TryRead(out var next))
                                            {
                                                var (nextBuffer, nextLength) = next;
                                                try
                                                {
                                                    if (nextLength > 0)
                                                    {
                                                        if (batchLength + nextLength > CoalesceBytes)
                                                        {
                                                            await bodyWriter.WriteAsync(
                                                                coalesce.AsMemory(0, batchLength), cancellationToken);
                                                            batchLength = 0;
                                                        }

                                                        nextBuffer.AsSpan(0, nextLength)
                                                            .CopyTo(coalesce.AsSpan(batchLength));
                                                        batchLength += nextLength;
                                                    }
                                                }
                                                finally
                                                {
                                                    Array.Clear(nextBuffer, 0, nextLength);
                                                    ArrayPool<byte>.Shared.Return(nextBuffer);
                                                }
                                            }

                                            if (batchLength > 0)
                                                await bodyWriter.WriteAsync(
                                                    coalesce.AsMemory(0, batchLength), cancellationToken);
                                        }
                                    }
                                    finally
                                    {
                                        Array.Clear(coalesce, 0, CoalesceBytes);
                                        ArrayPool<byte>.Shared.Return(coalesce);
                                    }

                                    if (earlyPump != null)
                                        await earlyPump;
                                }
                                else if (bodyPump != null)
                                {
                                    await bodyPump(
                                        (data, ct) =>
                                        {
                                            if (data.IsEmpty) return default;
                                            return bodyWriter.WriteAsync(data, ct);
                                        },
                                        cancellationToken);
                                }

                                await bodyWriter.CompleteAsync(trailing, cancellationToken);
                            }
                            catch (Exception ex)
                            {
                                earlyChannel?.Complete(ex);
                                throw;
                            }
                        }
                    }
                }
                else
                {
                    await connection.Stream.WriteBodyAsync(body ?? Array.Empty<byte>(), request.IsChunked,
                        request.HasTrailingHeaders ? request.TrailingHeaders : null, cancellationToken);
                }
            }

            ProxyTimeoutException? perTryTimeout = null;
            try
            {
                await ReceiveOriginHeadersAsync(sessionArgs, cancellationToken);

                while (sessionArgs.HttpClient.Response.StatusCode is >= 100 and < 200)
                {
                    if (onInterimResponse != null)
                        await onInterimResponse(sessionArgs.HttpClient.Response, cancellationToken);

                    await sessionArgs.ClearResponse(cancellationToken);
                    await ReceiveOriginHeadersAsync(sessionArgs, cancellationToken);
                }
            }
            catch (ProxyTimeoutException ex) when (ex.Kind == ProxyTimeoutKind.ResponseHeader
                                                   && sessionArgs.Extras is { PerTryTimeoutActive: true })
            {
                perTryTimeout = ex;
            }
            catch
            {
                if (uploadTask != null)
                {
                    try { await uploadTask; }
                    catch { /* surface ReceiveResponse failure */ }
                }

                throw;
            }

            if (allowStatusRetry && sessionArgs.Extras is not null
                && (perTryTimeout is null
                    ? Routing.ReverseProxySessionDispatch.TryStageGatewayRetry(server, sessionArgs)
                    : Routing.ReverseProxySessionDispatch.TryStageGatewayRetry(server, sessionArgs, 504,
                        timedOut: true)))
            {
                closeConnection = true;
                return true;
            }

            // No retry left: the per-try deadline surfaces like any other origin failure.
            if (perTryTimeout is not null)
                throw perTryTimeout;

            var response = sessionArgs.HttpClient.Response;
            // Stream the response unless a handler already buffered it. H3 client emit path
            // (SendResponseAsync) honours StreamBodyWriter the same way H2 EmitSynthetic does.
            // Eager-buffer known-CL bodies up to min(64 KiB, MaxBufferedBodyBytes); larger stream
            // (matches H2→H1 / ForwardOverTcpFastAsync and compare-bodies GET size).
            var eagerBodyThreshold = Math.Min(64 * 1024,
                Math.Max(0, sessionArgs.MaxBufferedBodyBytes ?? server.MaxBufferedBodyBytes));
            // Eager buffering is half-duplex by construction: it awaits the whole upload and reads
            // the body before the client sees a single header byte. That is fine once the upload has
            // already finished (the common case — the client body is smaller than the origin's
            // think time), but an origin that answers after the first request chunk would then stall
            // on a full response socket while this bridge still waits for the client to finish
            // uploading (the early-response / duplex arms). Keep buffering only when no upload is in
            // flight; otherwise fall through to the duplex stream writer below, which copies the
            // response concurrently with the remaining request bytes.
            if (response.HasBody && !response.IsBodyRead
                && !response.IsChunked
                && response.ContentLength >= 0
                && response.ContentLength <= eagerBodyThreshold
                && (uploadTask is null || uploadTask.IsCompleted))
            {
                // The upload has already finished (or failed), so draining the response on this
                // socket cannot stall. Await it to keep the previous failure semantics: a faulted
                // upload surfaces before any response byte reaches the client.
                if (uploadTask != null)
                    await uploadTask;

                byte[] bodyBytes;
                if (response.ContentLength == 0)
                {
                    bodyBytes = Array.Empty<byte>();
                }
                else
                {
                    // Read CL bytes directly into a pooled buffer — avoids LimitedStream and a
                    // fresh 64 KiB array on every known-length response.
                    var length = (int)response.ContentLength;
                    byte[]? rented = ArrayPool<byte>.Shared.Rent(length);
                    try
                    {
                        var offset = 0;
                        while (offset < length)
                        {
                            var read = await connection.Stream.ReadAsync(
                                rented.AsMemory(offset, length - offset), cancellationToken);
                            if (read == 0)
                                break;
                            offset += read;
                        }

                        if (offset != length)
                            closeConnection = true;
                        response.AdoptPooledBody(rented, offset);
                        rented = null;
                    }
                    finally
                    {
                        if (rented != null)
                            ArrayPool<byte>.Shared.Return(rented);
                    }

                    bodyBytes = response.Body;
                }

                if (!response.ReleaseBodyToArrayPool)
                {
                    response.Body = bodyBytes;
                    response.BodyIsWireEncoded = true;
                    response.IsBodyRead = true;
                    response.ContentLength = bodyBytes.Length;
                }
                response.Headers.RemoveHeader(KnownHeaders.TransferEncoding);
                response.StreamBodyWriter = null;
            }
            else if (response.HasBody && !response.IsBodyRead)
            {
                var originConnection = connection;
                var originIsChunked = response.IsChunked;
                var originContentLength = response.ContentLength;
                var pendingUpload = uploadTask;
                if (response.ContentLength < 0 && !response.IsChunked)
                    response.Headers.AddHeader(KnownHeaders.TransferEncoding, KnownHeaders.TransferEncodingChunked);

                response.StreamBodyWriter = async (clientBodyStream, ct) =>
                {
                    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
                    async ValueTask CopyResponseAsync()
                    {
                        IHttpStreamReader reader = originConnection.Stream;
                        using var limited = new LimitedStream(reader, server.BufferPool, originIsChunked,
                            originContentLength, response.TrailingHeaders);
                        var buffer = server.BufferPool.GetBuffer();
                        try
                        {
                            int read;
                            while ((read = await limited.ReadAsync(buffer.AsMemory(), ct)) > 0)
                                await clientBodyStream.WriteAsync(buffer.AsMemory(0, read), ct);
                            await limited.Finish();
                        }
                        finally
                        {
                            server.BufferPool.ReturnBuffer(buffer);
                        }
                    }

                    // Keep request upload live while copying the response (true duplex).
                    // Each branch consumes its own ValueTask once. The no-upload path awaits
                    // directly so it does not allocate the Task that WhenAll needs.
                    if (pendingUpload != null)
                    {
                        // The response HEADERS are on the client stream but not yet sent. This writer
                        // may block for as long as the client keeps uploading, so flush now or an
                        // origin that answers early would still wait for the full request body —
                        // exactly the half-duplex stall this branch exists to avoid.
                        await clientBodyStream.FlushAsync(ct);
                        await Task.WhenAll(pendingUpload, CopyResponseAsync().AsTask());
                    }
                    else
                    {
                        await CopyResponseAsync();
                    }
                };
            }
            else if (uploadTask != null)
            {
                await uploadTask;
            }

            closeConnection = !response.KeepAlive;

            // Do not probe residual bytes while a stream body writer still owns the origin socket —
            // buffered DATA after headers would look like leftover framing and force-close keep-alive
            // under multiplexed POST. Probe only after the body drain (eager path below, or the
            // stream-body wrapper in finally).
            if (sessionArgs.HttpClient.Response.StreamBodyWriter == null
                && connection?.Stream is Helpers.HttpStream httpStream && httpStream.DataAvailable)
                closeConnection = true;
        }
        finally
        {
            // FinishSession only nulls the HttpClient reference. Without Release, every H3→H1
            // GET paid a new origin TLS handshake (Windows ~300 ms / tens of RPS).
            // When StreamBodyWriter owns the body copy, delay release until after the client emit
            // path finishes — mark closeConnection so keep-alive is not reused with unread bytes.
            var deferRingCleanup = false;
            if (connection != null)
            {
                if (sessionArgs.HttpClient.Response.StreamBodyWriter != null &&
                    !sessionArgs.HttpClient.Response.IsBodyRead)
                {
                    // Hand off: StreamBodyWriter will finish the socket read; release after copy
                    // by wrapping the writer. The ring cleanup is deferred to the same wrapper:
                    // awaiting the pump here would deadlock the duplex path (the client waits for
                    // response HEADERS before sending the remaining body, but HEADERS are only
                    // emitted after this method returns).
                    deferRingCleanup = true;
                    var owned = connection;
                    var shouldClose = closeConnection;
                    var inner = sessionArgs.HttpClient.Response.StreamBodyWriter;
                    var ring = earlyBodyChannel;
                    var pump = earlyBodyPump;
                    var upload = uploadTask;
                    sessionArgs.HttpClient.Response.StreamBodyWriter = async (dest, ct) =>
                    {
                        var copyCompleted = false;
                        try
                        {
                            await inner(dest, ct);
                            copyCompleted = true;
                        }
                        finally
                        {
                            // Incomplete copy may leave unread CL bytes on the socket while
                            // HttpStream.Available is 0 (bytes already in the pump buffer). Never pool.
                            if (!copyCompleted
                                || (owned.Stream is Helpers.HttpStream residual && residual.DataAvailable))
                                shouldClose = true;
                            await server.TcpConnectionFactory.Release(owned, shouldClose);

                            // The pump's ContinueWith already completed the ring once the upload
                            // finished, so Complete/await/Dispose is safe now.
                            ring?.Complete(null);
                            if (pump != null)
                            {
                                try { await pump; }
                                catch { /* best effort */ }
                            }
                            if (upload != null)
                            {
                                try { await upload; }
                                catch { /* best effort */ }
                            }
                            ring?.Dispose();
                        }
                    };
                }
                else
                {
                    await server.TcpConnectionFactory.Release(connection, closeConnection);
                }
            }

            // Translation is wire-local. Preserve the protocol observed from the client for
            // downstream response handling, callbacks, and the traffic tape.
            request.HttpVersion = clientHttpVersion;

            if (!deferRingCleanup)
            {
                // Unblock the producer first, then wait for it, then wait for the consumer, then
                // dispose the ring (returning any slots the consumer never read).
                earlyBodyChannel?.Complete(null);
                if (earlyBodyPump != null)
                {
                    try { await earlyBodyPump; }
                    catch { /* best effort */ }
                }
                if (uploadTask != null)
                {
                    try { await uploadTask; }
                    catch { /* best effort */ }
                }
                earlyBodyChannel?.Dispose();
            }

            if (smallBodyBuffer != null)
            {
                Array.Clear(smallBodyBuffer, 0, smallBodyFilled);
                ArrayPool<byte>.Shared.Return(smallBodyBuffer);
            }
        }

        return false;
    }

    // ────────────────────────────────────────────────────────────────────────────────────────
    // Helpers
    // ────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    ///     Builds the QPACK name/value list for an origin request (test seam + EncodeRequest source of truth).
    /// </summary>
    private static List<(string, string)> BuildRequestHeaders(Request request, string authorityHost) // NOSONAR S1144 -- reflection test seam
    {
        string authority;
        if (request.Authority.Length > 0)
            authority = request.Authority.GetString();
        else if (!string.IsNullOrEmpty(request.Host))
            authority = request.Host;
        else
            authority = authorityHost;
        var path = request.RequestUriString8.Length > 0
            ? request.RequestUriString8.GetString()
            : "/";
        if (UriExtensions.GetScheme(request.RequestUriString8).Length > 0)
        {
            try
            {
                var uri = request.RequestUri;
                authority = uri.Authority;
                path = uri.PathAndQuery;
            }
            catch
            {
                // Keep ByteString-derived authority/path.
            }
        }

        var headers = new List<(string, string)>
        {
            (":method", request.Method),
            (":scheme", request.IsHttps ? "https" : "http"),
            (":authority", authority),
            (":path", path.Length > 0 ? path : "/")
        };

        foreach (var header in request.Headers.GetAllHeaders())
        {
            var name = header.Name.ToLowerInvariant();
            if (name is "connection" or "keep-alive" or "proxy-connection"
                or "transfer-encoding" or "upgrade" or "te" or "host"
                or "http2-settings" or "proxy-authorization" or "proxy-authenticate")
                continue;
            headers.Add((name, header.Value));
        }

        return headers;
    }


    /// <summary>
    ///     QPACK-encode an origin request, reusing a connection-scoped block when the fingerprint
    ///     and identity match (identical reverse tiny-GET multiplex).
    /// </summary>
    private static byte[] EncodeOriginRequestHeaders(
        QuicServerConnection quicConn, Request request, string sniHost)
    {
        var session = quicConn.Http3ClientSession;
        var fingerprint = ComputeOriginRequestQpackFingerprint(request, sniHost);
        var authority = OriginRequestAuthorityBytes(request, sniHost);
        var path = OriginRequestPathBytes(request);
        if (session != null)
        {
            var cached = session.TryGetCachedEncodedRequestHeaders(
                fingerprint, request.Method, authority, path);
            if (cached != null)
                return cached;
        }

        var encoded = QpackEncoder.EncodeRequest(request, sniHost);
        session?.SetCachedEncodedRequestHeaders(
            fingerprint, request.Method, authority, path, encoded);
        return encoded;
    }

    private static ReadOnlySpan<byte> OriginRequestAuthorityBytes(Request request, string sniHost)
    {
        if (request.Authority.Length > 0)
            return request.Authority.Span;
        if (!string.IsNullOrEmpty(request.Host))
            return System.Text.Encoding.ASCII.GetBytes(request.Host);
        return System.Text.Encoding.ASCII.GetBytes(sniHost);
    }

    private static ReadOnlySpan<byte> OriginRequestPathBytes(Request request)
        => request.RequestUriString8.Length > 0
            ? request.RequestUriString8.Span
            : "/"u8;

    private static int ComputeOriginRequestQpackFingerprint(Request request, string sniHost)
    {
        var hash = new HashCode();
        hash.Add(request.Method);
        hash.Add(request.IsHttps);
        hash.AddBytes(OriginRequestAuthorityBytes(request, sniHost));
        hash.AddBytes(OriginRequestPathBytes(request));
        foreach (var header in request.Headers.GetAllHeaders())
        {
            hash.Add(header.Name);
            hash.Add(header.Value);
        }
        return hash.ToHashCode();
    }

}
