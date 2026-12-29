#pragma warning disable CA1416
using System;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Quic;
using Titanium.Web.Proxy.Diagnostics;
using Titanium.Web.Proxy.Http3;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.Network.Quic;

/// <summary>
///     Holds an open QUIC connection to an origin server. Unlike HTTP/1.1 and HTTP/2 where one
///     <see cref="Tcp.TcpServerConnection" /> carries exactly one concurrent request (HTTP/1.1) or
///     multiplexed streams (HTTP/2), a <see cref="QuicServerConnection" /> carries arbitrarily many
///     concurrent HTTP/3 request streams opened via <see cref="OpenRequestStreamAsync" />.
/// </summary>
internal sealed class QuicServerConnection : IAsyncDisposable
{
    private bool _disposed;
    private int _disposalScheduled;
    private int _firstUseClaimed;
    private int _inFlightStreams;
    private int _creditExhausted;
    private long lastResponseTicks;
    private Func<long>? clock;
    private Http3OriginClientSession? _http3ClientSession;
    private readonly ManagedQuicConnection? _managed;

    internal QuicServerConnection(
        ProxyServer proxyServer,
        QuicConnection connection,
        string hostName,
        int port,
        IExternalProxy? upStreamProxy,
        IPEndPoint? upStreamEndPoint,
        string cacheKey)
    {
        Connection = connection;
        LastAccess = DateTime.UtcNow;
        ProxyServer = proxyServer;
        ProxyServer.UpdateServerConnectionCount(true);
        ProxyServer.UpdateHttp3ServerConnectionCount(true);
        HostName = hostName;
        Port = port;
        UpStreamProxy = upStreamProxy;
        UpStreamEndPoint = upStreamEndPoint;
        CacheKey = cacheKey;
        NegotiatedApplicationProtocol = SslApplicationProtocol.Http3;
    }

    /// <summary>A response just reached the proxy on this connection.</summary>
    internal void NoteResponse() => Volatile.Write(ref lastResponseTicks, Now());

    /// <summary>True when a response arrived within <paramref name="windowMs"/>.</summary>
    internal bool HasDeliveredRecently(long windowMs)
    {
        var last = Volatile.Read(ref lastResponseTicks);
        return last != 0 && Now() - last <= windowMs;
    }

    internal void UseClockForTests(Func<long> clock) => this.clock = clock;

    private long Now() => clock?.Invoke() ?? Environment.TickCount64;

    /// <summary>
    ///     Detached instance for pool unit tests — no live <see cref="QuicConnection" />.
    /// </summary>
    internal static QuicServerConnection CreateDetachedForTests(
        ProxyServer proxyServer, string hostName, int port, string cacheKey)
    {
        return new QuicServerConnection(proxyServer, hostName, port, cacheKey);
    }

    private QuicServerConnection(ProxyServer proxyServer, string hostName, int port, string cacheKey)
    {
        Connection = null;
        LastAccess = DateTime.UtcNow;
        ProxyServer = proxyServer;
        ProxyServer.UpdateServerConnectionCount(true);
        ProxyServer.UpdateHttp3ServerConnectionCount(true);
        HostName = hostName;
        Port = port;
        CacheKey = cacheKey;
        NegotiatedApplicationProtocol = SslApplicationProtocol.Http3;
    }

    internal QuicServerConnection(
        ProxyServer proxyServer,
        ManagedQuicConnection connection,
        string hostName,
        int port,
        IExternalProxy? upStreamProxy,
        IPEndPoint? upStreamEndPoint,
        string cacheKey)
    {
        _managed = connection;
        LastAccess = DateTime.UtcNow;
        ProxyServer = proxyServer;
        ProxyServer.UpdateServerConnectionCount(true);
        ProxyServer.UpdateHttp3ServerConnectionCount(true);
        HostName = hostName;
        Port = port;
        UpStreamProxy = upStreamProxy;
        UpStreamEndPoint = upStreamEndPoint;
        CacheKey = cacheKey;
        NegotiatedApplicationProtocol = SslApplicationProtocol.Http3;
    }

    public long Id { get; } = ConnectionId.Next();

    private ProxyServer ProxyServer { get; }

    /// <summary>
    ///     Underlying MsQuic connection. <see langword="null" /> for a detached test double and for a
    ///     connection that holds <see cref="ManagedQuicConnection"/> instead.
    /// </summary>
    internal QuicConnection? Connection { get; }

    internal string HostName { get; set; }

    internal int Port { get; set; }

    internal static bool IsHttps => true; // QUIC always uses TLS

    internal SslApplicationProtocol NegotiatedApplicationProtocol { get; }

    internal IExternalProxy? UpStreamProxy { get; set; }

    internal IPEndPoint? UpStreamEndPoint { get; set; }

    internal DateTime LastAccess { get; set; }

    internal string CacheKey { get; }

    /// <summary>
    ///     Structured establishment timing (DNS/UDP/QUIC-handshake), populated when
    ///     <see cref="ProxyServer.EnableRequestTimingCapture" /> is enabled.
    /// </summary>
    internal UpstreamConnectionTiming? Timing { get; set; }

    /// <summary>
    ///     Physical peer of the established QUIC connection, mirroring
    ///     <see cref="Tcp.TcpServerConnection.RemoteEndPoint" />. When an upstream proxy is used this is
    ///     the proxy hop, not the origin. <see langword="null" /> once the underlying handle is gone.
    /// </summary>
    internal IPEndPoint? RemoteEndPoint
    {
        get
        {
            if (_managed is not null)
            {
                try
                {
                    return _managed.RemoteEndPoint;
                }
                catch (ObjectDisposedException)
                {
                    return null;
                }
            }

            if (Connection is null) return null;
            try
            {
                return Connection.RemoteEndPoint;
            }
            catch (ObjectDisposedException)
            {
                return null;
            }
        }
    }

    /// <summary>
    ///     <see langword="true" /> if the connection has been closed by the remote or is otherwise
    ///     unusable. Quick check using the QUIC connection state (not a round-trip).
    /// </summary>
    internal bool IsClosed => _disposed || _disposalScheduled != 0 || (_managed?.IsClosed ?? false);

    internal void TrimIdle() => _managed?.TrimIdle();

    /// <summary>
    ///     Opens a new bidirectional HTTP/3 request stream on this QUIC connection.
    /// </summary>
    internal async System.Threading.Tasks.ValueTask<Http3QuicStream> OpenRequestStreamAsync(
        System.Threading.CancellationToken cancellationToken)
    {
        LastAccess = DateTime.UtcNow;
        try
        {
            if (_managed is not null)
            {
                ManagedQuicStream stream = await _managed.OpenOutboundStreamAsync(
                    QuicStreamType.Bidirectional, cancellationToken).ConfigureAwait(false);
                return Http3QuicStream.Rent(stream);
            }

            if (Connection is null)
                throw new InvalidOperationException("Detached QuicServerConnection cannot open streams.");
            QuicStream streamPlatform = await Connection.OpenOutboundStreamAsync(
                QuicStreamType.Bidirectional, cancellationToken).ConfigureAwait(false);
            return new Http3QuicStream(streamPlatform);
        }
        catch (QuicException ex) when (IsPeerStreamCreditFailure(ex))
        {
            NotePeerStreamCreditExhausted();
            throw;
        }
    }

    /// <summary>
    ///     Test hook. When set, <see cref="ApproachesPeerStreamLimit" /> follows this remaining
    ///     bidirectional credit instead of the live connection.
    /// </summary>
    internal int? TestPeerBidiCreditRemaining { get; set; }

    /// <summary>
    ///     The peer cannot grant another bidirectional stream, or this connection was told that
    ///     <see cref="OpenRequestStreamAsync" /> failed for that reason.
    /// </summary>
    internal bool ApproachesPeerStreamLimit
    {
        get
        {
            if (TestPeerBidiCreditRemaining is int test)
                return test <= 1;

            if (_managed is not null)
            {
                var remaining = _managed.ClientBidirectionalCreditRemaining();
                if (remaining is > 1)
                {
                    Volatile.Write(ref _creditExhausted, 0);
                    return false;
                }

                if (remaining is <= 1)
                    return true;
            }

            return Volatile.Read(ref _creditExhausted) != 0;
        }
    }

    internal void NotePeerStreamCreditExhausted() => Volatile.Write(ref _creditExhausted, 1);

    internal static bool IsPeerStreamCreditFailure(Exception exception)
    {
        return exception is QuicException quic
               && quic.Message.Contains("stream limit", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     Claims this connection for use by a session (for timing capture; safe to call once per reuse).
    /// </summary>
    internal bool ClaimFirstUse() => System.Threading.Interlocked.Exchange(ref _firstUseClaimed, 1) == 0;

    /// <summary>
    ///     Number of request streams currently using this connection. A shared connection is only
    ///     eligible for idle eviction, and a retired one only for disposal, once this reaches zero.
    /// </summary>
    internal int InFlightStreams => Volatile.Read(ref _inFlightStreams);

    /// <summary>
    ///     HTTP/3 client session (control SETTINGS + inbound uni drain). Null for detached test doubles.
    /// </summary>
    internal Http3OriginClientSession? Http3ClientSession => _http3ClientSession;

    /// <summary>
    ///     Opens the client control stream (SETTINGS) and starts draining peer unidirectional streams.
    ///     Must complete before the first request stream is opened.
    /// </summary>
    internal async Task StartHttp3ClientSessionAsync(CancellationToken cancellationToken)
    {
        if (_http3ClientSession != null || (_managed is null && Connection is null)) return;
        IHttp3QuicConnection transport = _managed is not null
            ? new ManagedHttp3Connection(_managed)
            : new PlatformHttp3Connection(Connection!);
        _http3ClientSession = new Http3OriginClientSession(transport, ProxyServer);
        await _http3ClientSession.StartAsync(cancellationToken);
    }

    /// <summary>
    ///     Registers a request's intent to open a stream on this connection, returning
    ///     <see langword="false" /> if the connection has been retired or disposed and the caller must
    ///     obtain a different one. Every successful call must be paired with <see cref="ReleaseStream" />.
    /// </summary>
    internal bool TryAcquireStream()
    {
        // Increment before testing so that a concurrent retire cannot observe zero in-flight streams
        // and dispose the connection underneath a caller that is about to use it. The two orderings
        // are mutually exclusive: whichever of the flag write and the counter increment lands first,
        // the other side observes it and backs off.
        System.Threading.Interlocked.Increment(ref _inFlightStreams);

        if (IsClosed)
        {
            System.Threading.Interlocked.Decrement(ref _inFlightStreams);
            return false;
        }

        LastAccess = DateTime.UtcNow;
        return true;
    }

    /// <summary>
    ///     Releases a stream registered by <see cref="TryAcquireStream" />, returning the number of
    ///     streams still in flight.
    /// </summary>
    internal int ReleaseStream()
    {
        LastAccess = DateTime.UtcNow;
        return System.Threading.Interlocked.Decrement(ref _inFlightStreams);
    }

    /// <summary>
    ///     Schedules this connection for disposal after the current request finishes.
    ///     Returns <see langword="true" /> if the caller was the one to schedule it (i.e. it was
    ///     previously unscheduled), <see langword="false" /> if already scheduled.
    /// </summary>
    internal bool TryScheduleDisposal()
        => System.Threading.Interlocked.CompareExchange(ref _disposalScheduled, 1, 0) == 0;

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        ProxyServer.UpdateServerConnectionCount(false);
        ProxyServer.UpdateHttp3ServerConnectionCount(false);
        if (_http3ClientSession != null)
        {
            try { await _http3ClientSession.DisposeAsync(); } catch { /* best effort */ }
            _http3ClientSession = null;
        }
        if (_managed is not null)
        {
            try
            {
                await _managed.CloseAsync((long)Titanium.Http3.Http3ErrorCode.NoError).AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch { /* best effort */ }
            finally
            {
                await _managed.DisposeAsync();
            }

            return;
        }

        if (Connection is null) return;
        try
        {
            await Connection.CloseAsync((long)Titanium.Http3.Http3ErrorCode.NoError).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch { /* best effort */ }
        finally
        {
            await Connection.DisposeAsync();
        }
    }
}
#pragma warning restore CA1416
