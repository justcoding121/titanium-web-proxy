using System;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication.ExtendedProtection;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Web.Proxy.Diagnostics;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.Network.Tcp;

/// <summary>
///     An object that holds TcpConnection to a particular server and port
/// </summary>
internal class TcpServerConnection : IDisposable
{
    private bool disposed;

    private bool immediateDispose;

    private int disposalScheduled;

    private int firstUseClaimed;

    /// <summary>
    /// Exclusive lease flag for the connection pool. 0 = free / pooled, 1 = leased to a session.
    /// Detects use-after-release and double-lease races that corrupt keep-alive framing.
    /// </summary>
    private int leaseState;

    internal TcpServerConnection(ProxyServer proxyServer, Socket tcpSocket, HttpServerStream stream, // NOSONAR S107 -- Constructor captures the established connection state without changing internal wiring.
        string hostName, int port, bool isHttps, SslApplicationProtocol negotiatedApplicationProtocol,
        Version version, IExternalProxy? upStreamProxy, IPEndPoint? upStreamEndPoint, string cacheKey)
    {
        TcpSocket = tcpSocket;
        LastAccess = DateTime.UtcNow;
        LastAccessTick64 = Environment.TickCount64;
        ProxyServer = proxyServer;
        ProxyServer.UpdateServerConnectionCount(true);
        Stream = stream;
        HostName = hostName;
        Port = port;
        IsHttps = isHttps;
        NegotiatedApplicationProtocol = negotiatedApplicationProtocol;
        Version = version;
        UpStreamProxy = upStreamProxy;
        UpStreamEndPoint = upStreamEndPoint;

        CacheKey = cacheKey;
        // Fresh connections start leased to the creating session.
        leaseState = 1;
    }

    /// <summary>
    /// Optional per-endpoint pool depth captured at create time from
    /// <see cref="Models.ProxyEndPoint.MaxCachedConnections"/>. Null = use server default.
    /// </summary>
    internal int? PoolSizeLimit { get; set; }

    /// <summary>
    ///     Set only when the pool key has a concurrent connection cap. Null on the hot path.
    /// </summary>
    internal ConnectionBudget? Budget { get; private set; }

    private int budgetSlotHeld;

    internal void AttachBudget(ConnectionBudget budget)
    {
        Budget = budget;
        budgetSlotHeld = 1;
    }

    /// <summary>Releases the cap slot once. Disposal is single-shot, so the decrement is too.</summary>
    internal void ReleaseBudgetSlotOnce()
    {
        if (Budget is null || Interlocked.Exchange(ref budgetSlotHeld, 0) != 1)
        {
            return;
        }

        Budget.ReleaseSlot();
    }

    public long Id { get; } = ConnectionId.Next();

    /// <summary>
    ///     Structured establishment timing for this connection (DNS/TCP/upstream-proxy/TLS), populated only
    ///     when <see cref="ProxyServer.EnableRequestTimingCapture" /> was enabled at the moment this
    ///     connection was created. Set once by <see cref="Tcp.TcpConnectionFactory" /> right after
    ///     construction and never mutated afterwards; shared by every session that later reuses this
    ///     connection from the pool. Exposed publicly via
    ///     <see cref="EventArguments.SessionEventArgsBase.UpstreamConnectionTiming" />.
    /// </summary>
    internal UpstreamConnectionTiming? Timing { get; set; }

    private ProxyServer ProxyServer { get; }

    internal bool IsClosed => Stream.IsClosed;

    internal IExternalProxy? UpStreamProxy { get; set; }

    internal string HostName { get; set; }

    internal int Port { get; set; }

    internal bool IsHttps { get; set; }

    internal SslApplicationProtocol NegotiatedApplicationProtocol { get; set; }

    /// <summary>
    ///     Local NIC via connection is made
    /// </summary>
    internal IPEndPoint? UpStreamEndPoint { get; set; }

    /// <summary>
    ///     Http version
    /// </summary>
    internal Version Version { get; set; }

    /// <summary>
    ///     The TcpClient.
    /// </summary>
    internal Socket TcpSocket { get; }

    /// <summary>
    ///     True once ownership of the underlying socket descriptor has been transferred to another owner (the inline
    ///     origin-TLS reactor), so disposal must not close it.
    /// </summary>
    internal bool SocketOwnershipTransferred { get; set; }

    /// <summary>
    ///     Physical peer of the established upstream TCP socket.
    ///     When an upstream proxy is used this is the proxy hop, not the origin.
    /// </summary>
    internal IPEndPoint? RemoteEndPoint => TcpSocket.RemoteEndPoint as IPEndPoint;

    /// <summary>
    ///     Used to write lines to server
    /// </summary>
    internal HttpServerStream Stream { get; }

    /// <summary>
    ///     Last time this connection was used. Pool admission uses <see cref="LastAccessTick64" />
    ///     so the rent and release path does not call <see cref="DateTime.UtcNow" />.
    /// </summary>
    internal DateTime LastAccess { get; set; }

    /// <summary>
    ///     <see cref="Environment.TickCount64" /> at the last pool touch. Monotonic for the process lifetime.
    /// </summary>
    internal long LastAccessTick64 { get; set; }

    /// <summary>Stamps the pool clock without a wall-clock read.</summary>
    internal void MarkPoolAccess()
    {
        LastAccessTick64 = Environment.TickCount64;
    }

    private int exchangesStarted;

    /// <summary>
    ///     True once at least one HTTP/1.x request has been written on this connection: a request sent now is
    ///     a keep-alive reuse. An origin that idle-closed the socket in the meantime ends such a request with
    ///     EOF before any response byte, which is the one failure where replaying even a POST is safe.
    /// </summary>
    internal bool HasServedExchange => Volatile.Read(ref exchangesStarted) > 0;

    /// <summary>Records that a request is about to be written; returns whether the connection was already used.</summary>
    internal bool MarkExchangeStarted()
    {
        // TickCount64 is the pool clock. The idle windows are whole seconds, so a performance counter is wasted here.
        Volatile.Write(ref lastExchangeStartTick64, Environment.TickCount64);
        return Interlocked.Increment(ref exchangesStarted) > 1;
    }

    private long lastExchangeStartTick64;

    /// <summary>Time since the most recent request was written on this connection.</summary>
    internal TimeSpan SinceLastExchangeStarted
    {
        get
        {
            long started = Volatile.Read(ref lastExchangeStartTick64);
            if (started == 0)
            {
                return TimeSpan.MaxValue;
            }

            long elapsed = Environment.TickCount64 - started;
            if (elapsed < 0)
            {
                elapsed = 0;
            }

            return TimeSpan.FromMilliseconds(elapsed);
        }
    }

    /// <summary>
    ///     True when the connection already served a request and has been quiet for at least
    ///     <paramref name="minimumIdle" /> since it started. A connection the origin idle-closes was idle for
    ///     the origin's keep-alive timeout (seconds); one that served a request milliseconds ago is not at risk,
    ///     so hot keep-alive traffic never pays for replay protection.
    /// </summary>
    internal bool HasBeenIdleSinceLastExchange(TimeSpan minimumIdle) =>
        HasServedExchange && SinceLastExchangeStarted >= minimumIdle;

    /// <summary>
    ///     True once the HTTP/2 connection preface has been written on this connection, i.e. it carries a
    ///     real h2 session rather than being an ALPN-negotiated-but-never-started socket. An h2 connection
    ///     opened only for capability probing/prefetching never starts its session, and origins terminate
    ///     such a connection (typically with GOAWAY/INTERNAL_ERROR) once their preface timeout elapses -
    ///     so it must never be pooled and resurrected later. See <see cref="Tcp.TcpConnectionFactory.Release" />.
    /// </summary>
    internal bool Http2SessionStarted { get; set; }

    /// <summary>
    ///     True when this connection is intended for cleartext HTTP/2 (h2c prior-knowledge): no TLS/ALPN,
    ///     <see cref="IsHttps"/> is false, and the session starts with the connection preface. Distinct from
    ///     TLS ALPN <c>h2</c> so pool keys and <see cref="Tcp.TcpConnectionFactory.Release"/> unstarted
    ///     guards treat both flavors correctly.
    /// </summary>
    internal bool Http2Cleartext { get; set; }

    /// <summary>
    ///     The cache key used to uniquely identify this connection properties
    /// </summary>
    internal string CacheKey { get; set; }

    /// <summary>
    ///     Reactor shard this origin socket is pinned to for a loop-affine client connection, or -1 when unpinned.
    ///     Pool rent and release qualify the cache key with this index so pinned origins stay shard-affine.
    /// </summary>
    internal int PinnedShardIndex { get; init; } = -1;

    /// <summary>
    ///     Pool bucket this connection was last stored in. Set once it is associated, so a later release
    ///     does not look the key up again. Cleared when that bucket has been removed.
    /// </summary>
    internal TcpConnectionFactory.ConnectionBucket? PoolBucket { get; set; }

    /// <summary>
    ///     Is this connection authenticated via WinAuth
    /// </summary>
    internal bool IsWinAuthenticated { get; set; }

    /// <summary>
    ///     Endpoint channel binding (<c>tls-server-end-point</c>, RFC 5929) of the origin TLS handshake,
    ///     or <see langword="null" /> for a cleartext hop, a managed TLS stack that does not expose a
    ///     transport context, or before the handshake completed.
    ///     <para>
    ///         Extended protection (EPA/CBT) binds an NTLM/Negotiate token to the exact origin TLS
    ///         endpoint, so an origin that enforces it rejects a token that was produced without the
    ///         binding. Kept on the connection (not per session) because the binding describes this
    ///         TLS socket and every session that later reuses the socket needs the same one.
    ///     </para>
    ///     <para>Owned by this connection and disposed with it.</para>
    /// </summary>
    internal ChannelBinding? OriginChannelBinding { get; set; }

    /// <summary>True when this connection carries a usable origin endpoint channel binding.</summary>
    internal bool HasOriginChannelBinding => OriginChannelBinding != null;

    /// <summary>
    ///     True once <see cref="AuthDiagnosticKind.ChannelBindingUnavailable" /> has been reported for this
    ///     connection. Extended protection cannot work on a TLS hop whose handshake exposed no binding, and
    ///     every re-authentication on the socket would hit the same condition, so the signal is reported once
    ///     per connection instead of once per request.
    /// </summary>
    internal bool ChannelBindingUnavailableReported { get; set; }

    /// <summary>
    ///     Client connection this origin socket is pinned to because a connection-oriented
    ///     (NTLM/Negotiate/Kerberos) authentication handshake is in progress on it, or
    ///     <see langword="null" /> when the socket is not pinned. A pinned socket belongs to exactly
    ///     one client session: it is never returned to the shared pool and is closed when that
    ///     session ends (or when a handshake leg fails), because every further leg of the handshake
    ///     is only valid on this same TCP connection.
    /// </summary>
    internal TcpClientConnection? PinnedClientConnection { get; private set; }

    /// <summary>
    ///     True while this connection is pinned to a connection-oriented authentication handshake.
    /// </summary>
    internal bool IsAuthenticationPinned => PinnedClientConnection != null;

    /// <summary>
    ///     Pins this origin connection to <paramref name="clientConnection" /> for a pass-through
    ///     NTLM/Negotiate/Kerberos handshake. Marking the connection authenticated as well means a
    ///     socket abandoned mid-handshake is disposed by <see cref="Tcp.TcpConnectionFactory.Release" />
    ///     instead of being pooled for an unrelated client.
    ///     <para>
    ///         A socket only ever belongs to the session that started the handshake: a second call -
    ///         whether a repeat leg from the same session or a stray call from another one - must not
    ///         transfer ownership, because the SSPI context in flight is bound to the original peer.
    ///     </para>
    /// </summary>
    internal void PinToClientConnection(TcpClientConnection clientConnection)
    {
        // First writer wins; only the empty case adopts the caller.
        PinnedClientConnection ??= clientConnection;
        IsWinAuthenticated = true;
    }

    /// <summary>
    ///     True when a per-session client certificate was presented on this TLS connection.
    ///     Such connections are identity-specific and must not be reused from the shared pool.
    /// </summary>
    internal bool UsedClientCertificate { get; set; }

    /// <summary>
    ///     True once this connection has been scheduled for disposal.
    ///     A scheduled connection must never be returned to the pool.
    /// </summary>
    internal bool IsDisposalScheduled => Volatile.Read(ref disposalScheduled) != 0;

    /// <summary>
    ///     Atomically marks this connection as scheduled for disposal.
    ///     Returns true only for the first caller, so the connection is added to the
    ///     disposal bag exactly once (avoids duplicate disposal and an O(n) membership scan).
    /// </summary>
    internal bool TryScheduleDisposal()
    {
        if (Interlocked.CompareExchange(ref disposalScheduled, 1, 0) != 0)
        {
            return false;
        }

        // Free the cap before the 1 second close delay, or waiters time out while the socket lingers.
        ReleaseBudgetSlotOnce();
        return true;
    }

    /// <summary>
    /// Marks this connection leased by a session. Returns <see langword="false" /> if it was already leased
    /// (double-lease / use-after-free from the pool).
    /// </summary>
    internal bool TryEnterLease() => Interlocked.CompareExchange(ref leaseState, 1, 0) == 0;

    /// <summary>
    /// Releases the exclusive lease before the connection is returned to the pool or disposed.
    /// </summary>
    internal void ExitLease() => Interlocked.Exchange(ref leaseState, 0);

    /// <summary>
    /// Claims this connection for use by a session, for <see cref="ProxyServer.EnableRequestTimingCapture" />'s
    ///     "was the upstream connection reused" bookkeeping. Returns <see langword="true" /> only the very
    ///     first time it is called for this connection's entire lifetime (i.e. the caller is establishing it
    ///     fresh); every subsequent call returns <see langword="false" /> (i.e. the caller is reusing an
    ///     already-claimed connection - whether pooled-and-reacquired, retried, or a multiplexed HTTP/2
    ///     stream sharing a connection another stream already claimed). Cheap and side-effect-free to call
    ///     even when timing capture is disabled.
    /// </summary>
    internal bool ClaimFirstUse()
    {
        return Interlocked.CompareExchange(ref firstUseClaimed, 1, 0) == 0;
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    ///     Closes the transport synchronously and releases the parse buffer now. Use only when the
    ///     caller is already finished with the socket (dead, reset, or aborted origin connections),
    ///     never for a graceful eviction where the peer may still be reading a FIN or response.
    /// </summary>
    internal void DisposeImmediate()
    {
        immediateDispose = true;
        Dispose();
    }

    protected virtual void Dispose(bool disposing)
    {
        if (disposed) return;

        // ClearPools disposes pooled sockets directly. The slot has to drop here, before the
        // one-second close delay, or a capped cluster keeps the slot after the socket is gone.
        ReleaseBudgetSlotOnce();

        if (disposing)
        {
            // The channel binding wraps a platform handle for this TLS endpoint; it is released with the
            // connection rather than left to finalization, because every session that re-authenticated
            // through this socket already copied what it needed.
            OriginChannelBinding?.Dispose();
            OriginChannelBinding = null;

            if (immediateDispose)
            {
                ProxyServer.UpdateServerConnectionCount(false);
                CloseTransport();
            }
            else
            {
                // No finalizer: sockets/streams already have their own finalization, and scheduling
                // Task.Run / logging from a finalizer thread is unsafe.
                Task.Run(async () =>
                {
                    // delay calling tcp connection close()
                    // so that server have enough time to call close first.
                    // This way we can push tcp Time_Wait to server side when possible.
                    await Task.Delay(1000);

                    ProxyServer.UpdateServerConnectionCount(false);
                    CloseTransport();
                });
            }
        }

        disposed = true;
    }

    internal void CloseTransport()
    {
        if (SocketOwnershipTransferred)
        {
            // The descriptor now belongs to the inline reactor. Dispose the managed stream wrapper to release its
            // buffers, but do not touch the socket or its io_uring registration.
            Stream.Dispose();
            return;
        }

        // Claim the io_uring socket before the HTTP stream dispose, so Close does not run
        // while the registration still holds DangerousAddRef.
        bool uringOwnsSocket = Stream.TryTakeIoUringSocketClose();
        Stream.Dispose();
        if (uringOwnsSocket)
        {
            return;
        }

        try
        {
            TcpSocket.Close();
        }
        catch (Exception ex)
        {
            Logging.ProxyDiagnostics.ReportBenign(ProxyServer.Logger,
                "Failed to close a server socket during disposal.", ex);
        }
    }
}