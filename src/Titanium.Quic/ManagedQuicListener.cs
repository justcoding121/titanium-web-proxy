#pragma warning disable CA1416 // QuicException is the BCL error type. This library does not start the platform QUIC stack.
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Quic.UdpOffload;

namespace Titanium.Quic;

/// <summary>A UDP listener that accepts managed QUIC connections.</summary>
public sealed partial class ManagedQuicListener : IAsyncDisposable
{
    // Datagrams one wake of the receive loop takes before it goes back to the timers.
    private const int MaxBatch = 32;

    // Consecutive unknown receive errors before waiting between receives, and the longest wait.
    private const int SocketErrorWaitThreshold = 16;

    private const int MaxSocketErrorWaitMilliseconds = 1000;

    private const int MaxBenignSocketErrorWaitMilliseconds = 100;

    // Receive buffer for the shared listener socket. The host may clamp the request.
    //
    // This stays at 4 MiB because the flow-control window depends on it: QuicFlow.ReceiveWindowBytes advertises a 2 MiB
    // receive window, so the peer may have 2 MiB of flow-controlled data on the wire before it needs more credit. The socket
    // buffer has to hold that data until this loop reads it, and a datagram the kernel drops for want of room is a datagram
    // the connection retransmits. A 1 MiB buffer was measured and rejected on that ground, not on cost: it is one socket, so
    // the whole saving was 3 MiB, and it would have put the advertised window above the buffer that backstops it.
    private const int ListenerReceiveBufferBytes = 4 * 1024 * 1024;

    /// <summary>
    ///     Send buffer for the shared listener socket. Every client connection sends through this one socket, so its send
    ///     queue is wider than a single client's: 1 MiB holds roughly eight hundred full-size datagrams, enough that a
    ///     burst of responses is not dropped for want of kernel room while still leaving the 4 MiB receive window it
    ///     backstops untouched.
    /// </summary>
    private const int ListenerSendBufferBytes = 1024 * 1024;

    private readonly Lock _gate = new();

    private readonly UdpShard[] _shards;

    private readonly ManagedQuicConnectionOptionsCallback _callback;

    private readonly TimeSpan _handshakeTimeout;

    private readonly CancellationTokenSource _stop = new();

    private readonly ConcurrentDictionary<string, Tracked> _connections = new(StringComparer.Ordinal);

    // Server-chosen connection IDs that differ from the client's original destination ID. Kept separate so the
    // primary map holds exactly one entry per connection and its scans stay proportional to the connection count.
    private readonly ConcurrentDictionary<string, Tracked> _scidConnections = new(StringComparer.Ordinal);

    // The earliest next-timeout deadline across live connections, in UTC ticks, or long.MaxValue when none. Sessions
    // update it when they publish a new deadline, so the receive loop reads the earliest deadline in O(1) instead of
    // walking the connection map every pass. When the connection holding the minimum moves later or is removed, the
    // cache is marked dirty and the next pass recomputes the true minimum.
    private readonly Lock _deadlineGate = new();

    private long _cachedMin = long.MaxValue;

    private Tracked? _minHolder;

    private volatile bool _deadlineDirty;

    private long _timeoutPasses;

    private long _timeoutPassesNothingDue;

    private long _wakeTimeoutPasses;

    // How many live connections use each destination connection ID length. A short header omits the length, so the
    // lookup tries only the lengths that exist, longest first, instead of scanning every connection.
    private readonly int[] _idLengthCounts = new int[QuicDatagramReader.MaxConnectionIdLength + 1];

    // How many distinct destination-id lengths currently have at least one live connection.
    // A last-hit match can skip the longer-id scan when this is 1.
    private int _liveIdLengths;

    /// <summary>Test hook. The next new server connection throws on its first handled datagram.</summary>
    internal bool FaultNextHandshakeForTest { get; set; }

    /// <summary>Test hook. The next listener receive pass throws before it routes a datagram.</summary>
    internal bool FaultNextPassForTest { get; set; }

    /// <summary>Test hook. The next received datagram throws this exception while it is processed.</summary>
    internal Exception? NextProcessingExceptionForTest { get; set; }

    /// <summary>Test hook. The next <see cref="CompleteAsync"/> throws.</summary>
    internal bool FaultNextCompleteForTest { get; set; }

    /// <summary>Test hook. The next <see cref="CompleteAsync"/> throws this exception.</summary>
    internal Exception? NextCompleteExceptionForTest { get; set; }

    /// <summary>Test hook. The next <see cref="StartServer"/> throws before a connection is stored.</summary>
    internal bool FaultNextStartServerForTest { get; set; }

    /// <summary>Test hook. The next <see cref="StartServer"/> throws this exception.</summary>
    internal Exception? NextStartServerExceptionForTest { get; set; }

    /// <summary>True once every shard has died and accepts can no longer succeed.</summary>
    internal bool HasFailed
    {
        get
        {
            lock (_gate)
            {
                return _shardFailure is not null;
            }
        }
    }

    /// <summary>Test hook. The next new server connection throws this exception on its first handled datagram.</summary>
    internal Exception? NextHandshakeExceptionForTest { get; set; }

    private readonly Queue<ManagedQuicConnection> _ready = new();

    private readonly Queue<AcceptWaiter> _waiters = new();

    // Orders accept waiters against connection attempts under _gate. A waiter registered after a connection started
    // must not be failed by that earlier connection's handshake failure.
    private long _nextSequence;

    private bool _shardFailureRecorded;

    private Exception? _shardFailure;

    private readonly bool _injected;

    private readonly bool _enableEarlyData;

    private readonly QuicEarlyDataSession? _earlySession;

    private readonly byte _scidShardMask;

    private bool _scidRoutingActive;

    private int _nextShard;

    // The transport parameter a new connection advertises. The default is the fingerprint value. A test raises it so
    // many request streams can be open together.
    internal ulong AdvertisedBidirectionalStreams { get; set; } = 16;

    private ManagedQuicListener(UdpShard[] shards, ManagedQuicConnectionOptionsCallback callback, TimeSpan handshakeTimeout, bool injected, bool enableEarlyData, QuicEarlyDataSession? earlySession)
    {
        _shards = shards;
        _callback = callback;
        _handshakeTimeout = handshakeTimeout <= TimeSpan.Zero ? TimeSpan.FromSeconds(10) : handshakeTimeout;
        _injected = injected;
        _enableEarlyData = enableEarlyData;
        _earlySession = earlySession;
        byte[] mask = new byte[1];
        RandomNumberGenerator.Fill(mask);
        _scidShardMask = mask[0];
        if (!injected
            && shards.Length > 1
            && shards[0].Transport is UdpSocketTransport socketTransport
            && SocketOptionInterop.TryAttachReusePortScidRouting(socketTransport.Socket, shards.Length, _scidShardMask))
        {
            _scidRoutingActive = true;
        }

        LocalEndPoint = shards[0].Transport.LocalEndpoint;
        if (!injected)
        {
            // Linux with the one-thread switch on takes the epoll loops. A start failure, or the switch
            // off, keeps today's receive loops and shard count.
            if (!TryStartOneThreadLoops())
            {
                for (int i = 0; i < shards.Length; i++)
                {
                    Task loop = RunShardAsync(shards[i], _stop.Token);
                    shards[i].Loop = loop;
                    _ = loop.ContinueWith(
                        static async (task, state) =>
                        {
                            var pair = ((ManagedQuicListener Listener, UdpShard Shard))state!;
                            await pair.Listener.OnShardLoopFaultedAsync(pair.Shard, task).ConfigureAwait(false);
                        },
                        (this, shards[i]),
                        CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
            }
        }
    }

    /// <summary>Gets the bound local endpoint.</summary>
    public IPEndPoint LocalEndPoint { get; }

    /// <summary>The receive buffer of the listening socket in bytes, or zero for a listener that reads no socket.</summary>
    internal int ReceiveBufferBytes => _shards[0].Transport.ReceiveBufferBytes;

    internal int SendBufferBytes => _shards[0].Transport.SendBufferBytes;

    /// <summary>Binds a UDP socket and starts accepting.</summary>
    /// <param name="options">The endpoint, the certificate callback, and the FIPS switch.</param>
    /// <param name="cancellationToken">A token that cancels binding.</param>
    /// <returns>The listening socket.</returns>
    public static ValueTask<ManagedQuicListener> ListenAsync(ManagedQuicListenerOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.ListenEndPoint);
        ArgumentNullException.ThrowIfNull(options.ConnectionOptionsCallback);
        cancellationToken.ThrowIfCancellationRequested();
        QuicConnectionSession.RejectFips(options.AllowManagedStackUnderFips);
        UdpShard[] shards = OpenShards(options);
        try
        {
            return ValueTask.FromResult(new ManagedQuicListener(shards, options.ConnectionOptionsCallback, options.HandshakeTimeout, injected: false, options.EnableEarlyData, options.EarlyDataSession));
        }
        catch
        {
            for (int i = 0; i < shards.Length; i++)
            {
                DisposeShardTransport(shards[i]);
            }

            throw;
        }
    }

    // One UDP socket per core, all bound to the same port with SO_REUSEPORT. The kernel hashes the four-tuple to pick
    // a socket, so every datagram of a connection lands on the same shard and the receive loop is no longer serialized
    // on one thread. Only Linux applies SO_REUSEPORT here; other platforms keep a single socket.
    private static UdpShard[] OpenShards(ManagedQuicListenerOptions options)
    {
        int count = ShardCount();
        var shards = new List<UdpShard>(count);
        // The one-thread loop reads a socket with epoll. io_uring stays on today's path, which the switch leaves alone.
        IUdpPacketTransport first = OpenListenerTransport(options, options.ListenEndPoint!);
        try
        {
            if (first is UdpSocketTransport socketTransport)
            {
                socketTransport.EnableReceiveOffload();
            }

            shards.Add(new UdpShard(first, new ReceiveReactorPool("Titanium.Quic.ReceiveReactor.Shard0", 1)));
            IPEndPoint bound = first.LocalEndpoint;
            IPEndPoint shared = new(bound.Address, bound.Port);
            for (int i = 1; i < count; i++)
            {
                IUdpPacketTransport next;
                try
                {
                    next = OpenListenerTransport(options, shared);
                }
                catch (SocketException)
                {
                    // SO_REUSEPORT is unavailable or the kernel refused another socket; keep the shards already bound.
                    break;
                }

                if (next is UdpSocketTransport nextSocket)
                {
                    nextSocket.EnableReceiveOffload();
                }

                shards.Add(new UdpShard(next, new ReceiveReactorPool("Titanium.Quic.ReceiveReactor.Shard" + i, 1)));
            }

            return shards.ToArray();
        }
        catch
        {
            for (int i = 0; i < shards.Count; i++)
            {
                shards[i].Transport.Dispose();
            }

            if (shards.Count == 0)
            {
                first.Dispose();
            }

            throw;
        }
    }

    // Each shard owns a socket, a receive loop, and a single-thread receive reactor. Capping the shard count keeps the
    // SO_REUSEPORT receive parallelism that fixed the upload path while bounding the dedicated reactor threads and the
    // per-shard socket buffers, which otherwise regressed the body-transfer arms and RSS.
    private const int MaxShardCount = 4;
    private const int MaxOneThreadShardCount = 6;

    private static IUdpPacketTransport OpenListenerTransport(ManagedQuicListenerOptions options, IPEndPoint local)
    {
        if (H3OneThreadGate.IsEnabled)
        {
            var socket = new UdpSocketTransport(local, ListenerReceiveBufferBytes, ListenerSendBufferBytes, reusePort: true);
            socket.EnableReceiveOffload();
            return socket;
        }

        return UdpTransports.Open(local, ListenerReceiveBufferBytes, options.UseIoUring, ListenerSendBufferBytes, reusePort: true);
    }

    private static int ShardCount() => ShardCountForProcessorCount(EffectiveProcessorCount());

    // Linux reports every host CPU through Environment.ProcessorCount even when the process is pinned with taskset.
    // Reading sched_getaffinity keeps one-thread shards from oversubscribing the cores the process may actually use.
    internal static int EffectiveProcessorCount()
    {
        int affinity = LinuxEpollNative.AffinityCpuCount();
        return Math.Min(Environment.ProcessorCount, affinity);
    }

    internal static int ShardCountForProcessorCount(int processorCount)
    {
        if (!OperatingSystem.IsLinux())
        {
            return 1;
        }

        int maxShards = H3OneThreadGate.IsEnabled ? MaxOneThreadShardCount : MaxShardCount;
        return Math.Clamp(processorCount, 1, maxShards);
    }

    /// <summary>Test hook. The number of UDP receive shards this process would open.</summary>
    internal static int ShardCountForTest => ShardCount();

    /// <summary>Test hook. How many connections this listener still tracks.</summary>
    internal int ConnectionCountForTest => _connections.Count;

    /// <summary>Test hook. The transport of the first UDP receive shard.</summary>
    internal IUdpPacketTransport FirstShardTransportForTest => _shards[0].Transport;

    /// <summary>Test hook. True when SCID shard routing is active for this listener.</summary>
    internal bool ScidRoutingActiveForTest => _scidRoutingActive;

    /// <summary>Test hook. The per-listener SCID shard mask.</summary>
    internal byte ScidShardMaskForTest => _scidShardMask;

    private int NextOwnerShard() => (int)((uint)Interlocked.Increment(ref _nextShard) % (uint)_shards.Length);

    private int ShardIndexOf(UdpShard shard)
    {
        for (int i = 0; i < _shards.Length; i++)
        {
            if (ReferenceEquals(_shards[i], shard))
            {
                return i;
            }
        }

        return 0;
    }

    /// <summary>
    /// Accepts datagrams from the caller. Each reply is handed to <paramref name="send"/> before the creating call returns.
    /// The listener does not open a socket.
    /// </summary>
    /// <param name="options">The certificate callback and the FIPS switch. The listen endpoint is not bound.</param>
    /// <param name="local">The virtual local address. Path checks use this tuple.</param>
    /// <param name="send">Receives one outbound datagram and the virtual remote address.</param>
    /// <param name="maximumDatagramSize">The largest payload <paramref name="send"/> will be offered. A tunnel lowers this.</param>
    /// <returns>A listener that reads only through <see cref="HandleDatagramAsync"/>.</returns>
    public static ManagedQuicListener CreateInjected(
        ManagedQuicListenerOptions options,
        IPEndPoint local,
        Func<ReadOnlyMemory<byte>, IPEndPoint, CancellationToken, ValueTask> send,
        int maximumDatagramSize = 65507)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(send);
        ArgumentNullException.ThrowIfNull(options.ConnectionOptionsCallback);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumDatagramSize, 1200);

        QuicConnectionSession.RejectFips(options.AllowManagedStackUnderFips);
        return new ManagedQuicListener([new UdpShard(new CallbackTransport(local, send, maximumDatagramSize), ReceiveReactorPool.Shared)], options.ConnectionOptionsCallback, options.HandshakeTimeout, injected: true, options.EnableEarlyData, options.EarlyDataSession);
    }

    /// <summary>Starts a listener over a caller-supplied transport. Used by tests to drive the receive loop without a socket.</summary>
    internal static ManagedQuicListener CreateForTest(
        IUdpPacketTransport transport,
        ManagedQuicConnectionOptionsCallback callback,
        TimeSpan handshakeTimeout)
    {
        return CreateForTest([transport], callback, handshakeTimeout);
    }

    internal static ManagedQuicListener CreateForTest(
        IUdpPacketTransport[] transports,
        ManagedQuicConnectionOptionsCallback callback,
        TimeSpan handshakeTimeout)
    {
        ArgumentNullException.ThrowIfNull(transports);
        if (transports.Length == 0)
        {
            throw new ArgumentException("A listener needs at least one transport.", nameof(transports));
        }

        var shards = new UdpShard[transports.Length];
        for (int i = 0; i < transports.Length; i++)
        {
            shards[i] = new UdpShard(transports[i], ReceiveReactorPool.Shared);
        }

        return new ManagedQuicListener(shards, callback, handshakeTimeout, injected: false, enableEarlyData: false, earlySession: null);
    }

    /// <summary>Feeds one datagram from a relay. Replies leave through the callback passed to <see cref="CreateInjected"/>.</summary>
    /// <param name="datagram">The UDP payload. The caller may reuse the buffer after this task completes.</param>
    /// <param name="remote">The virtual remote address.</param>
    /// <param name="cancellationToken">A token that cancels the certificate callback.</param>
    /// <returns>A task that completes after the replies for this datagram have been offered.</returns>
    public ValueTask HandleDatagramAsync(ReadOnlyMemory<byte> datagram, IPEndPoint remote, CancellationToken cancellationToken = default)
    {
        if (!_injected)
        {
            throw new InvalidOperationException("This listener reads its own socket.");
        }

        ArgumentNullException.ThrowIfNull(remote);
        cancellationToken.ThrowIfCancellationRequested();
        var copy = new byte[datagram.Length];
        datagram.Span.CopyTo(copy);
        return new ValueTask(OnDatagramAsync(copy, remote, cancellationToken));
    }

    /// <summary>Runs handshake and loss timers for an injected listener. The caller supplies the clock tick.</summary>
    /// <param name="cancellationToken">A token that cancels the flush.</param>
    /// <returns>A task that completes after the replies for this tick have been offered.</returns>
    public ValueTask DriveAsync(CancellationToken cancellationToken = default)
    {
        if (!_injected)
        {
            throw new InvalidOperationException("This listener reads its own socket.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        return new ValueTask(OnTimeoutAsync(TimeProvider.System.GetUtcNow()));
    }

    /// <summary>Waits for the next connection to finish its handshake.</summary>
    /// <param name="cancellationToken">A token that cancels the wait.</param>
    /// <returns>The accepted connection.</returns>
    public async ValueTask<ManagedQuicConnection> AcceptConnectionAsync(CancellationToken cancellationToken = default)
    {
        TaskCompletionSource<ManagedQuicConnection> created = new(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_shardFailure is { } failure)
            {
                throw failure;
            }

            if (_ready.Count > 0)
            {
                return _ready.Dequeue();
            }

            _waiters.Enqueue(new AcceptWaiter(created, ++_nextSequence));
        }

        try
        {
            return await created.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            lock (_gate)
            {
                var kept = new Queue<AcceptWaiter>();
                while (_waiters.Count > 0)
                {
                    AcceptWaiter waiter = _waiters.Dequeue();
                    if (!ReferenceEquals(waiter.Completion, created))
                    {
                        kept.Enqueue(waiter);
                    }
                }

                while (kept.Count > 0)
                {
                    _waiters.Enqueue(kept.Dequeue());
                }
            }

            throw;
        }
    }

    private static readonly TimeSpan LoopShutdownTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Stops the socket and the connections it accepted.</summary>
    /// <returns>A task that completes when the socket is closed.</returns>
    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        StopOneThreadLoops();
        for (int i = 0; i < _shards.Length; i++)
        {
            CloseShardWake(_shards[i]);
        }

        for (int i = 0; i < _shards.Length; i++)
        {
            DisposeShardTransport(_shards[i]);
        }

        for (int i = 0; i < _shards.Length; i++)
        {
            try
            {
                await QuicConnectionSession.AwaitLoopShutdownAsync(_shards[i].Loop, LoopShutdownTimeout).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Dispose already cancelled the accept loop.
            }
            catch (ObjectDisposedException)
            {
                // The transport is closed before the loop finishes.
            }
        }

        Tracked[] tracked;
        AcceptWaiter[] waiters;
        lock (_gate)
        {
            tracked = new Tracked[_connections.Count];
            _connections.Values.CopyTo(tracked, 0);
            _connections.Clear();
            _scidConnections.Clear();
            waiters = _waiters.ToArray();
            _waiters.Clear();
        }

        for (int i = 0; i < waiters.Length; i++)
        {
            waiters[i].Completion.TrySetCanceled(_stop.Token);
        }

        for (int i = 0; i < tracked.Length; i++)
        {
            tracked[i].Queue?.Close();
            tracked[i].Session.Dispose();
        }

        // Nothing reads this listener's socket now, so the batch slabs the offload pool is holding idle go back before
        // the process keeps them pinned for a listener that will never drain again.
        if (OperatingSystem.IsLinux())
        {
            UdpOffloadBatch.ReleaseIdleBatches();
        }

        _stop.Dispose();
    }

    private readonly record struct ListenerStep(bool ContinueLoop, int Immediate);

    private async Task RunShardAsync(UdpShard shard, CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
        using var receiveRace = new QuicReceiveRace(cancellationToken);
        int immediate = 0;
        var carry = new ShardCarry();
        var touched = new List<Tracked>(4);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    if (!carry.HasCarried)
                    {
                        // The receive token is only the shutdown token. A timer must not cancel it: the cancelled
                        // read drops a datagram the socket already queued, and that datagram is often the
                        // acknowledgement that would open the congestion window.
                        carry.SetValue(PostReceive(shard, buffer, cancellationToken));
                        carry.HasCarried = true;
                    }

                    ListenerStep wait;
                    try
                    {
                        wait = await WaitListenerAsync(shard, receiveRace, carry.PeekValue(), immediate, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception error) when (!IsStopping && error is SocketException or ObjectDisposedException)
                    {
                        throw new ReceiveFault(error);
                    }

                    immediate = wait.Immediate;
                    if (wait.ContinueLoop)
                    {
                        continue;
                    }

                    ListenerStep pass = await ReceiveListenerPassAsync(shard, buffer, receiveRace, carry, touched, cancellationToken).ConfigureAwait(false);
                    immediate = pass.Immediate;
                }
                catch (ReceiveFault fault)
                {
                    if (!await HandleReceiveFaultAsync(shard, fault.InnerException!, cancellationToken).ConfigureAwait(false))
                    {
                        return;
                    }
                }
                catch (Exception error) when (!IsStopping && IsProcessingTransient(error))
                {
                    // A disposal or cancellation belonging to one connection while its datagram is processed stays
                    // with that connection and is never counted as a receive failure.
                }
            }
        }
        catch (OperationCanceledException) when (IsStopping)
        {
            // The accept loop ends when the listener is cancelled.
        }
        catch (ObjectDisposedException) when (IsStopping)
        {
            // Dispose closes the socket under this loop.
        }
        catch (SocketException) when (IsStopping)
        {
            // A socket error after cancel is the close itself.
        }
        finally
        {
            // A kept receive still owns the buffer, so that buffer is left to the collector instead of going back to the pool.
            if (!carry.HasCarried)
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            if (IsStopping)
            {
                CancelWaiters();
            }
        }
    }

    private static ValueTask<UdpReceived> PostReceive(UdpShard shard, byte[] buffer, CancellationToken cancellationToken)
    {
        try
        {
            return shard.Transport.ReceiveAsync(buffer.AsMemory(0, 65536), cancellationToken);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            throw new ReceiveFault(error);
        }
    }

    private static bool IsBenignSocketError(SocketError error) =>
        error is SocketError.ConnectionReset
            or SocketError.NetworkReset
            or SocketError.HostUnreachable
            or SocketError.NetworkUnreachable
            or SocketError.MessageSize
            or SocketError.ConnectionRefused;

    private static bool IsProcessingTransient(Exception exception) =>
        exception is SocketException or OperationCanceledException or ObjectDisposedException;

    private bool IsSocketClosed(UdpShard shard) => IsStopping || shard.Transport.IsClosed;

    private async ValueTask<bool> HandleReceiveFaultAsync(UdpShard shard, Exception error, CancellationToken cancellationToken)
    {
        if (IsStopping)
        {
            return false;
        }

        if (error is UdpTransportFaultException)
        {
            await FailShardAsync(shard, error).ConfigureAwait(false);
            return false;
        }

        if (error is ObjectDisposedException && IsSocketClosed(shard))
        {
            await FailShardAsync(shard, error).ConfigureAwait(false);
            return false;
        }

        bool benign = error is SocketException benignSocket && IsBenignSocketError(benignSocket.SocketErrorCode);
        if (error is SocketException socket)
        {
            if (socket.SocketErrorCode is SocketError.NotSocket or SocketError.OperationAborted && IsSocketClosed(shard))
            {
                await FailShardAsync(shard, error).ConfigureAwait(false);
                return false;
            }
        }

        shard.SocketErrorSeries++;
        if (!benign && !shard.SocketErrorReported)
        {
            shard.SocketErrorReported = true;
            ReportFault(error);
        }

        if (shard.SocketErrorSeries >= SocketErrorWaitThreshold)
        {
            int exponent = Math.Min(shard.SocketErrorSeries - SocketErrorWaitThreshold, 10);
            int cap = benign ? MaxBenignSocketErrorWaitMilliseconds : MaxSocketErrorWaitMilliseconds;
            TimeSpan delay = TimeSpan.FromMilliseconds(Math.Min(cap, 1 << exponent));
            await WaitBeforeReceiveAsync(delay, cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    // Waits before the next receive, serving any QUIC timer that falls due during the wait.
    private async ValueTask WaitBeforeReceiveAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        DateTimeOffset end = TimeProvider.System.GetUtcNow() + delay;
        int immediate = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DateTimeOffset now = TimeProvider.System.GetUtcNow();
            TimeSpan remaining = end - now;
            if (remaining <= TimeSpan.Zero)
            {
                return;
            }

            TimeSpan timer = NextDelay(now);
            if (timer <= TimeSpan.Zero && immediate < QuicConnectionSession.MaxImmediateTimeouts)
            {
                immediate++;
                await OnTimeoutAsync(now).ConfigureAwait(false);
                continue;
            }

            TimeSpan wait = timer > TimeSpan.Zero ? timer : QuicConnectionSession.StuckTimerRetry;
            if (wait > remaining)
            {
                wait = remaining;
            }

            await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
            immediate = 0;
        }
    }

    private static readonly TimeSpan TransportCloseWait = TimeSpan.FromSeconds(1);

    private async Task FailShardAsync(UdpShard shard, Exception error, Exception? acceptError = null)
    {
        if (IsStopping || Interlocked.Exchange(ref shard.Died, 1) != 0)
        {
            return;
        }

        CloseShardWake(shard);
        MoveWakeToLivingShard(shard);
        ReportFault(error);

        AcceptWaiter[]? waiters = null;
        Exception? failure = null;
        lock (_gate)
        {
            if (!_shardFailureRecorded && AllShardsDead())
            {
                _shardFailureRecorded = true;
                _shardFailure = acceptError ?? error;
                failure = _shardFailure;
                waiters = _waiters.ToArray();
                _waiters.Clear();
            }
        }

        if (waiters is not null && failure is not null)
        {
            for (int i = 0; i < waiters.Length; i++)
            {
                waiters[i].Completion.TrySetException(failure);
            }
        }

        var deadSessions = new List<QuicConnectionSession>();
        foreach (KeyValuePair<string, Tracked> entry in _connections)
        {
            Tracked tracked = entry.Value;
            if (ReferenceEquals(tracked.Shard, shard))
            {
                deadSessions.Add(tracked.Session);
                Contain(tracked, error, force: true);
            }
        }

        if (deadSessions.Count > 0)
        {
            var waits = new List<Task>(deadSessions.Count);
            for (int i = 0; i < deadSessions.Count; i++)
            {
                try
                {
                    waits.Add(deadSessions[i].WaitForSendIdle());
                }
                catch (Exception waitError) when (ShouldCloseFault(waitError))
                {
                    // The session is already closed; nothing is left to wait for.
                }
            }

            if (waits.Count > 0)
            {
                await WaitForSendsAsync(waits, TransportCloseWait).ConfigureAwait(false);
            }

            for (int i = 0; i < deadSessions.Count; i++)
            {
                deadSessions[i].StopSendingForTransportClose();
            }
        }

        DisposeShardTransport(shard);
    }

    private static async Task WaitForSendsAsync(List<Task> waits, TimeSpan timeout)
    {
        Task all = Task.WhenAll(waits);
        Task finished = await Task.WhenAny(all, Task.Delay(timeout)).ConfigureAwait(false);
        if (finished == all)
        {
            try
            {
                await all.ConfigureAwait(false);
            }
            catch (Exception waitError) when (ShouldCloseFault(waitError))
            {
                // The session is already closed; its pending send finished or was cancelled.
            }

            return;
        }

        _ = all.ContinueWith(
            static task => _ = task.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static void DisposeShardTransport(UdpShard shard)
    {
        if (Interlocked.Exchange(ref shard.TransportDisposed, 1) == 0)
        {
            shard.Transport.Dispose();
        }
    }

    private bool AllShardsDead()
    {
        for (int i = 0; i < _shards.Length; i++)
        {
            if (Volatile.Read(ref _shards[i].Died) == 0)
            {
                return false;
            }
        }

        return true;
    }

    private static void CloseShardWake(UdpShard shard)
    {
        Volatile.Write(ref shard.WakeClosed, 1);
        QuicDeadlineWake? wake = Volatile.Read(ref shard.Wake);
        shard.AfterCloseWakeReadForTest?.Invoke();
        wake?.Dispose();
        // A publisher that installed after the read above still owns a live timer unless this second pass disposes it.
        Volatile.Read(ref shard.Wake)?.Dispose();
    }

    private sealed class ReceiveFault : Exception
    {
        internal ReceiveFault(Exception inner)
            : base(inner.Message, inner)
        {
        }
    }

    private sealed class ShardCarry
    {
        private ValueTask<UdpReceived> _value;

        internal bool HasCarried;

        internal bool IsCompleted => _value.IsCompleted;

        internal void SetValue(ValueTask<UdpReceived> value) => _value = value;

        internal ValueTask<UdpReceived> PeekValue() => _value;

        internal ValueTask<UdpReceived> Consume(QuicReceiveRace receiveRace, bool useWatch)
        {
            ValueTask<UdpReceived> pending = _value;
            _value = default;
            HasCarried = false;
            if (useWatch)
            {
                return new ValueTask<UdpReceived>(receiveRace.Take());
            }

            return pending;
        }
    }

    private void CancelWaiters()
    {
        AcceptWaiter[] waiters;
        lock (_gate)
        {
            waiters = _waiters.ToArray();
            _waiters.Clear();
        }

        for (int i = 0; i < waiters.Length; i++)
        {
            waiters[i].Completion.TrySetCanceled(_stop.Token);
        }
    }

    internal const int ListenerFairnessPackets = 8;

    internal static bool YieldListenerBurst(bool pollThread, int packetsTaken) =>
        pollThread && packetsTaken >= ListenerFairnessPackets;

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<ListenerStep> WaitListenerAsync(
        UdpShard shard,
        QuicReceiveRace receiveRace,
        ValueTask<UdpReceived> carried,
        int immediate,
        CancellationToken cancellationToken)
    {
        DateTimeOffset now = TimeProvider.System.GetUtcNow();
        TimeSpan waitFor = NextDelay(now);
        TimeSpan? race = null;
        bool ready = receiveRace.Watching ? receiveRace.Ready : carried.IsCompleted;
        if (ready)
        {
            // The read already finished, so it is taken below and is not cancelled. A deadline that is already due still
            // runs: once receives complete on this thread, a busy socket would otherwise never reach OnTimeoutAsync.
            if (waitFor <= TimeSpan.Zero)
            {
                await OnTimeoutAsync(now).ConfigureAwait(false);
            }

            immediate = 0;
        }
        else if (waitFor <= TimeSpan.Zero && immediate < QuicConnectionSession.MaxImmediateTimeouts)
        {
            // Each session moves its next deadline past now, so the next pass reads a future one.
            // The receive stays posted, so a datagram that arrives during the timeout is taken next.
            immediate++;
            await OnTimeoutAsync(now).ConfigureAwait(false);
            return new ListenerStep(true, immediate);
        }
        else if (waitFor <= TimeSpan.Zero)
        {
            // A deadline that never advances would spin here. The receive stays posted.
            race = QuicConnectionSession.StuckTimerRetry;
        }
        else if (waitFor < TimeSpan.MaxValue)
        {
            immediate = 0;
            race = waitFor;
        }
        else
        {
            // No timer is armed. The posted receive is the only way out of this pass.
        }

        // The receive stays posted. A timer must not cancel it: the cancelled read drops a datagram the socket
        // already queued, and the acknowledgement in it is what opens the congestion window. race is set only on
        // the not-ready branches above, so a second ready check would always be false here.
        if (!ready)
        {
            Volatile.Write(ref shard.ReceiveWaitForTest, race is null ? 1 : 2);
        }

        if (race is TimeSpan delay
            && !await receiveRace.WaitForReceiveAsync(carried, delay, cancellationToken).ConfigureAwait(false)
            && !receiveRace.Ready
            && !shard.Transport.DatagramPending)
        {
            Volatile.Write(ref shard.ReceiveWaitForTest, 0);
            await OnTimeoutAsync(TimeProvider.System.GetUtcNow()).ConfigureAwait(false);
            return new ListenerStep(true, immediate);
        }

        Volatile.Write(ref shard.ReceiveWaitForTest, race is null && !ready ? 1 : 0);
        return new ListenerStep(false, immediate);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<ListenerStep> ReceiveListenerPassAsync(
        UdpShard shard,
        byte[] buffer,
        QuicReceiveRace receiveRace,
        ShardCarry carry,
        List<Tracked> touched,
        CancellationToken cancellationToken)
    {
        if (FaultNextPassForTest)
        {
            FaultNextPassForTest = false;
            throw new InvalidOperationException("injected listener pass fault");
        }

        bool useWatch = receiveRace.Watching;
        bool backlog = useWatch ? receiveRace.Ready : carry.IsCompleted;
        if (useWatch)
        {
            while (!receiveRace.Ready)
            {
                await receiveRace.WaitReceiveOnlyAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        UdpReceived received;
        try
        {
            received = await carry.Consume(receiveRace, useWatch).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            throw new ReceiveFault(error);
        }

        Volatile.Write(ref shard.ReceiveWaitForTest, 0);
        shard.SocketErrorSeries = 0;
        shard.SocketErrorReported = false;
        if (NextProcessingExceptionForTest is { } processingError)
        {
            NextProcessingExceptionForTest = null;
            throw processingError;
        }

#if QUIC_TRACE
        QuicTrace.Record(QuicTrace.TraceKind.RecvWake, LocalEndPoint.Port, 1);
#endif
        if (QuicPathCounters.Enabled)
        {
            QuicPathCounters.ListenerPass(1);
        }

        // The datagrams of one wake form a batch: each goes to its connection's core as it arrives, and each connection that took
        // one is sent, woken, and checked once when the batch ends. A batch ends when the queue looks empty or at MaxBatch datagrams.
        // A receive that does not finish at once is kept and awaited at the top of the next pass, so no datagram waits behind a
        // timer check, and what the cores staged is sent before that receive is posted.
        //
        // The drain below is a tight non-blocking loop: every datagram the socket already holds is taken and routed without an
        // await per datagram, so a burst costs one wake and one batch completion instead of a continuation per packet. Only a
        // datagram whose handling genuinely waits (a certificate callback, a full connection queue, an unknown-version reply)
        // falls back to an await, and the next socket readiness is awaited once at the top of the next pass.
        touched.Clear();
        ValueTask<Tracked?> firstAccept = AcceptReceivedAsync(shard, buffer, received, cancellationToken);
        Tracked? first = firstAccept.IsCompletedSuccessfully
            ? firstAccept.Result
            : await firstAccept.ConfigureAwait(false);
        if (!backlog)
        {
            if (first is not null)
            {
                await CompleteAsync(first).ConfigureAwait(false);
            }
        }
        else
        {
            NoteTouched(touched, first);
        }

        int taken = 1;
        bool drainQueued = backlog;
        while (taken < MaxBatch && !cancellationToken.IsCancellationRequested)
        {
            if (drainQueued)
            {
#if QUIC_TRACE
                QuicTrace.Record(QuicTrace.TraceKind.RecvBatchBegin, LocalEndPoint.Port, 0);
#endif
                // Linux ReceiveQueued is a no-op until GRO's own history gate. Windows and macOS drain only after a run of
                // datagrams on this socket, so a short handshake flight does not take that path.
                int queued = ShouldDrainQueued(shard) ? shard.Transport.ReceiveQueued(MaxBatch - taken) : 0;
#if QUIC_TRACE
                QuicTrace.Record(QuicTrace.TraceKind.RecvBatchEnd, LocalEndPoint.Port, queued);
#endif
                if (queued > 0)
                {
                    if (QuicPathCounters.Enabled)
                    {
                        QuicPathCounters.ListenerDrained(queued);
                    }

                    try
                    {
                        for (int i = 0; i < queued; i++)
                        {
                            ValueTask<Tracked?> accept = AcceptDatagramAsync(shard, shard.Transport.QueuedDatagram(i), shard.Transport.QueuedRemote(i), cancellationToken);
                            if (accept.IsCompletedSuccessfully)
                            {
                                NoteTouched(touched, accept.Result);
                            }
                            else
                            {
                                NoteTouched(touched, await accept.ConfigureAwait(false));
                            }
                        }
                    }
                    finally
                    {
                        shard.Transport.ReleaseQueued();
                    }

                    taken += queued;
                    continue;
                }
            }

            drainQueued = true;
            await CompleteBatchAsync(touched).ConfigureAwait(false);
            ValueTask<UdpReceived> more = PostReceive(shard, buffer, cancellationToken);
            if (!more.IsCompleted)
            {
                carry.SetValue(more);
                carry.HasCarried = true;
                break;
            }

            if (YieldListenerBurst(OperatingSystem.IsLinux() && !ThreadFacts.IsThreadPoolThread, taken))
            {
                // A short burst stays on this thread. Only a run that has already taken the fairness cap
                // hops to the pool, so one packet does not pay for a yield.
                await Task.Yield();
            }

            UdpReceived again;
            try
            {
                again = await more.ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                throw new ReceiveFault(error);
            }

            shard.SocketErrorSeries = 0;
            shard.SocketErrorReported = false;
            if (QuicPathCounters.Enabled)
            {
                QuicPathCounters.ListenerDrained(1);
            }

            ValueTask<Tracked?> next = AcceptReceivedAsync(shard, buffer, again, cancellationToken);
            if (next.IsCompletedSuccessfully)
            {
                NoteTouched(touched, next.Result);
            }
            else
            {
                NoteTouched(touched, await next.ConfigureAwait(false));
            }

            taken++;
        }

        await CompleteBatchAsync(touched).ConfigureAwait(false);

#if QUIC_TRACE
        QuicTrace.Record(QuicTrace.TraceKind.RecvPassEnd, LocalEndPoint.Port, taken);
#endif
        return new ListenerStep(false, 0);
    }

    private ValueTask<Tracked?> AcceptReceivedAsync(UdpShard shard, byte[] buffer, UdpReceived received, CancellationToken cancellationToken)
    {
        return AcceptDatagramAsync(shard, buffer.AsSpan(0, received.Count), received.Remote, cancellationToken);
    }

    // A fake transport has no socket history. Linux decides inside ReceiveQueued. Windows and macOS drain only once
    // the socket has taken a run of datagrams, so a handshake does not take that path.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ShouldDrainQueued(UdpShard shard)
    {
        if (shard.Transport is not UdpSocketTransport udp)
        {
            return true;
        }

        if (OperatingSystem.IsLinux())
        {
            return true;
        }

        return udp.PlainDrainArmed;
    }

    private static void NoteTouched(List<Tracked> touched, Tracked? tracked)
    {
        if (tracked is not null && !touched.Contains(tracked))
        {
            touched.Add(tracked);
        }
    }

    private ValueTask CompleteBatchAsync(List<Tracked> touched)
    {
        if (touched.Count == 0)
        {
            return ValueTask.CompletedTask;
        }

        return CompleteBatchSlowAsync(touched);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask CompleteBatchSlowAsync(List<Tracked> touched)
    {
        for (int i = 0; i < touched.Count; i++)
        {
            await CompleteAsync(touched[i]).ConfigureAwait(false);
        }

        touched.Clear();
    }

    private async Task OnDatagramAsync(byte[] datagram, IPEndPoint remote, CancellationToken cancellationToken)
    {
        Tracked? tracked = await AcceptDatagramAsync(_shards[0], datagram, remote, cancellationToken).ConfigureAwait(false);
        if (tracked is not null)
        {
            await CompleteAsync(tracked).ConfigureAwait(false);
        }
    }

    // Routes one datagram to its connection by the connection ID and hands it to that connection's core, with the source address the
    // socket reported for this datagram. Nothing is sent and no reader is woken here, so a batch of datagrams can share one flush.
    // The datagram span is used only before this method returns. The one step that waits (the unknown-version reply, or the certificate
    // callback) runs in a helper that never sees the span, so the caller's buffer is free again as soon as the call returns.
    private ValueTask<Tracked?> AcceptDatagramAsync(UdpShard shard, ReadOnlySpan<byte> datagram, IPEndPoint remote, CancellationToken cancellationToken)
    {
        if (!TryDestination(datagram, out ReadOnlySpan<byte> id, out Tracked? known, out bool initial, out int knownCidLength))
        {
            byte[] reply = ArrayPool<byte>.Shared.Rent(64);
            if (!QuicDatagramReader.TryVersionNegotiation(datagram, reply, out int written))
            {
                ArrayPool<byte>.Shared.Return(reply);
                return new ValueTask<Tracked?>((Tracked?)null);
            }

            return ReplyToUnknownVersionAsync(shard, reply, written, remote, cancellationToken);
        }

        // A short-header datagram was matched to its connection by the lookup in TryDestination, so it needs no key. A long-header
        // datagram is looked up by its hex ID built in a stack buffer and used as a span key, so no string is allocated per datagram.
        Tracked? tracked = known;
        bool created = false;
        if (tracked is null)
        {
            Span<char> hex = id.Length <= 128 ? stackalloc char[id.Length * 2] : new char[id.Length * 2];
            Convert.TryToHexString(id, hex, out int hexLength);
            lock (_gate)
            {
                if (!TryLookupConnection(hex[..hexLength], out tracked) && initial)
                {
                    string key = new string(hex[..hexLength]);
                    try
                    {
                        int ownerShard = _scidRoutingActive ? NextOwnerShard() : -1;
                        tracked = StartServer(shard, id.ToArray(), remote, key, ownerShard);
                    }
                    catch (Exception exception) when (ShouldContain(exception))
                    {
                        ReportFault(exception);
                        tracked = null;
                    }

                    if (tracked is not null)
                    {
                        RegisterConnection(tracked);
                        created = true;
                    }
                }
            }
        }

        if (tracked is null)
        {
            return new ValueTask<Tracked?>((Tracked?)null);
        }

        if (tracked.Session.IsDisposed)
        {
            // The owner disposed this connection. A late datagram for it is dropped, and it must
            // not reach a core whose keys are gone, or the exception ends the receive loop.
            Forget(tracked.Key, tracked);
            tracked.Queue?.Close();
            return new ValueTask<Tracked?>((Tracked?)null);
        }

        if (created)
        {
            tracked.Session.SetRemote(remote);
            if (NextHandshakeExceptionForTest is { } handshakeError)
            {
                NextHandshakeExceptionForTest = null;
                tracked.Session.NextHandleExceptionForTest = handshakeError;
            }
            else if (FaultNextHandshakeForTest)
            {
                FaultNextHandshakeForTest = false;
                tracked.Session.FaultNextHandleForTest = true;
            }
        }
        else if (!remote.Equals(tracked.Session.RemoteEndPoint))
        {
            // RFC 9000 section 9: a new source address is a candidate path. Record it so replies follow the peer.
            tracked.Session.SetRemote(remote);
        }

        // A long-header datagram, or the one that finishes the handshake, stays on the listener: the certificate callback and the
        // handshake deadline are the listener's. An established short-header datagram goes to the connection's own queue so one
        // connection that is slow to decrypt or send cannot delay the next receive for every other connection. An injected
        // listener has no receive loop to keep responsive, and its caller expects the replies before the handle call returns.
        if (_injected || TrackHandshakeOnListener(tracked))
        {
            return HandleHereAsync(tracked, datagram, cancellationToken, knownCidLength);
        }

        _ = knownCidLength;
        return AcceptShortHeaderAsync(tracked, datagram, cancellationToken);
    }

    // The one-thread loop already owns this datagram. Handshake and established packets stay on that thread.
    // The certificate callback is posted off the loop; the result is posted back.
    private ValueTask<Tracked?> AcceptDatagramOnLoopAsync(UdpShard shard, ReadOnlySpan<byte> datagram, IPEndPoint remote, bool routeToOwner = true, int ownerShardOverride = -1, DateTimeOffset now = default, bool receiveBatch = false)
    {
        if (!TryDestination(datagram, out ReadOnlySpan<byte> id, out Tracked? known, out bool initial, out int knownCidLength))
        {
            byte[] reply = ArrayPool<byte>.Shared.Rent(64);
            if (!QuicDatagramReader.TryVersionNegotiation(datagram, reply, out int written))
            {
                ArrayPool<byte>.Shared.Return(reply);
                return new ValueTask<Tracked?>((Tracked?)null);
            }

            ReplyToUnknownVersionOnLoop(shard, reply, written, remote);
            return new ValueTask<Tracked?>((Tracked?)null);
        }

        Tracked? tracked = known;
        bool created = false;
        int forwardShard = -1;
        if (tracked is null)
        {
            Span<char> hex = id.Length <= 128 ? stackalloc char[id.Length * 2] : new char[id.Length * 2];
            Convert.TryToHexString(id, hex, out int hexLength);
            lock (_gate)
            {
                if (!TryLookupConnection(hex[..hexLength], out tracked) && initial)
                {
                    int ownerShard = -1;
                    if (_scidRoutingActive)
                    {
                        ownerShard = ownerShardOverride >= 0 ? ownerShardOverride : NextOwnerShard();
                        if (routeToOwner
                            && _oneThreadLoops is { } loops
                            && ownerShard != ShardIndexOf(shard)
                            && (uint)ownerShard < (uint)loops.Length)
                        {
                            forwardShard = ownerShard;
                        }
                    }

                    if (forwardShard < 0)
                    {
                        string key = new string(hex[..hexLength]);
                        tracked = StartServer(shard, id.ToArray(), remote, key, ownerShard);
                        RegisterConnection(tracked);
                        created = true;
                    }
                }
            }
        }

        if (forwardShard >= 0)
        {
            _oneThreadLoops![forwardShard].RouteInitialForShard(datagram, remote, forwardShard);
            return new ValueTask<Tracked?>((Tracked?)null);
        }

        if (tracked is null)
        {
            return new ValueTask<Tracked?>((Tracked?)null);
        }

        if (tracked.Session.IsDisposed)
        {
            Forget(tracked.Key, tracked);
            tracked.Queue?.Close();
            return new ValueTask<Tracked?>((Tracked?)null);
        }

        if (created)
        {
            tracked.Session.SetRemote(remote);
            if (NextHandshakeExceptionForTest is { } handshakeError)
            {
                NextHandshakeExceptionForTest = null;
                tracked.Session.NextHandleExceptionForTest = handshakeError;
            }
            else if (FaultNextHandshakeForTest)
            {
                FaultNextHandshakeForTest = false;
                tracked.Session.FaultNextHandleForTest = true;
            }
        }

        if (routeToOwner && tracked.Loop is OneThreadLoop owner && !owner.IsCurrent)
        {
            // A rebound source tuple can hash to another SO_REUSEPORT shard. The connection
            // stays owned by the loop that accepted it, so hand the datagram to that loop.
            owner.RouteDatagram(datagram, remote);
            return new ValueTask<Tracked?>((Tracked?)null);
        }

        try
        {
            if (!remote.Equals(tracked.Session.RemoteEndPoint))
            {
                // RFC 9000 section 9: a new source address is a candidate path. Record it so replies follow the peer.
                tracked.Session.SetRemote(remote);
            }

            PathInfo path = tracked.Session.CurrentPath();
            DateTimeOffset stamp = now == default ? TimeProvider.System.GetUtcNow() : now;
            if (receiveBatch)
            {
                tracked.Session.HandleReceiveBatchDatagram(datagram, path, stamp, knownCidLength);
            }
            else
            {
                tracked.Session.Handle(datagram, path, stamp, holdAcknowledgement: true, knownCidLength);
            }

            if (tracked.Session.HasPendingHello && tracked.Session.TakePendingHello(out string serverName))
            {
                StartHelloOffLoop(tracked, serverName);
            }

            return new ValueTask<Tracked?>(tracked);
        }
        catch (Exception exception) when (ShouldContain(exception))
        {
            Contain(tracked, exception);
            return new ValueTask<Tracked?>((Tracked?)null);
        }
    }

    private void StartHelloOffLoop(Tracked tracked, string serverName)
    {
        if (Interlocked.CompareExchange(ref tracked.HelloPosted, 1, 0) != 0)
        {
            return;
        }

        OneThreadLoop? loop = tracked.Loop as OneThreadLoop;
        ThreadPool.UnsafeQueueUserWorkItem(
            _ =>
            {
                FinishHelloAsync(tracked, serverName, _stop.Token).ContinueWith(
                    task =>
                    {
                        if (task.IsFaulted)
                        {
                            tracked.Session.Close(0);
                        }

                        loop?.Post(() =>
                        {
                            try
                            {
                                tracked.Session.ReleaseAcknowledgement();
                                if (loop is not null)
                                {
                                    loop.FlushPosted(tracked.Session);
                                }

                                tracked.Session.NotifyStreams();
                                Publish(tracked);
                            }
                            catch (Exception)
                            {
                                tracked.Session.Close(0);
                            }
                        });
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            },
            null);
    }

    private void ReplyToUnknownVersionOnLoop(UdpShard shard, byte[] reply, int written, IPEndPoint remote)
    {
        ValueTask<Tracked?> pending = ReplyToUnknownVersionAsync(shard, reply, written, remote, _stop.Token);
        if (!pending.IsCompleted)
        {
            _ = pending.AsTask();
        }
    }

    // True while the connection still has work only the listener can do: a handshake in progress, or a server hello waiting for
    // the certificate callback.
    private static bool TrackHandshakeOnListener(Tracked tracked) =>
        !tracked.Connection.HandshakeCompleted || tracked.Session.HasPendingHello;
    private ValueTask<Tracked?> HandleHereAsync(Tracked tracked, ReadOnlySpan<byte> datagram, CancellationToken cancellationToken, int knownCidLength = 0)
    {
        try
        {
            PathInfo path = tracked.Session.CurrentPath();
            tracked.Session.Handle(datagram, path, TimeProvider.System.GetUtcNow(), holdAcknowledgement: true, knownCidLength);
            if (tracked.Session.HasPendingHello && tracked.Session.TakePendingHello(out string serverName))
            {
                return AcceptHelloAsync(tracked, serverName, cancellationToken);
            }

            return new ValueTask<Tracked?>(tracked);
        }
        catch (Exception exception) when (ShouldContain(exception))
        {
            Contain(tracked, exception);
            return new ValueTask<Tracked?>((Tracked?)null);
        }
    }

    // Copies the datagram onto the connection's queue and returns at once, so the listener posts its next receive without waiting
    // for this connection. The copy is the price of leaving the listener thread: the receive buffer is reused by the next read.
    // An established short-header datagram is copied onto the connection's bounded queue and drained on a thread pool worker
    // (queued to the posting thread's local queue, not inline), so one connection that is slow to decrypt or send cannot hold
    // the listener for every other connection while global-queue contention stays low. Handshake datagrams, the certificate
    // callback and the injected listener path stay on the listener, which is where their ordering and replies belong.
    private ValueTask<Tracked?> AcceptShortHeaderAsync(Tracked tracked, ReadOnlySpan<byte> datagram, CancellationToken cancellationToken)
    {
        ShortHeaderQueue queue = tracked.Queue ??= NewQueue(tracked);
        // Non-blocking backpressure: a full per-connection queue drops this datagram instead of parking the shared
        // listener on a waiter. QUIC retransmits a lost datagram, so the connection stays correct and the listener
        // keeps reading for every other connection.
        if (!queue.TryReserve())
        {
            return new ValueTask<Tracked?>((Tracked?)null);
        }

        byte[] copy = queue.Slab.Rent(datagram.Length);
        datagram.CopyTo(copy);
        queue.Post(copy, datagram.Length);
        return new ValueTask<Tracked?>((Tracked?)null);
    }

    private ShortHeaderQueue NewQueue(Tracked tracked)
    {
        // A real connection always carries its owning shard; the shared pool is a safe fallback for a shard-less
        // placeholder so this path can never NRE.
        ReceiveReactorPool reactor = tracked.Shard?.Reactor ?? ReceiveReactorPool.Shared;
        var queue = new ShortHeaderQueue { Owner = this, Session = tracked.Session, Reactor = reactor };
        return queue;
    }

    // The most datagrams one drain pass handles before it completes and goes back for more. The same bound the listener's batch
    // used: one wake and one flush cover the burst, so the number of notifications and flushes per transfer does not grow when
    // the work moved off the listener thread.
    private const int DrainBatch = 32;

    // A deferred bulk read is completed at least this often, even when the queue never sits empty.
    private const int BulkHandoffDatagrams = DrainBatch * 2;

    // Returns true when the drain handed itself off to the shared receive reactor pool. The drain slot stays
    // claimed across the handoff, so the reactor continues the same drain and no second drain can start.
    private static bool DrainQueue(ShortHeaderQueue queue)
    {
        if (queue.NextDrainExceptionForTest is { } injected)
        {
            queue.NextDrainExceptionForTest = null;
            throw injected;
        }

        byte[][] batch = queue.Batch;
        int[] lengths = queue.Lengths;
        while (true)
        {
            if (queue.TryHandoffToReactor())
            {
                return true;
            }

            int taken = FillDrainBatch(queue, batch, lengths);
            if (taken == 0)
            {
                if (StopEmptyDrain(queue))
                {
                    return false;
                }

                continue;
            }

            int bytes = 0;
            for (int i = 0; i < taken; i++)
            {
                bytes += lengths[i];
            }

            queue.NoteDrainBytes(bytes);
            if (ProcessDrainBatch(queue, batch, lengths, taken))
            {
                return false;
            }
        }
    }

    private static int FillDrainBatch(ShortHeaderQueue queue, byte[][] batch, int[] lengths)
    {
        int taken = queue.TakeBatch(batch, lengths, DrainBatch);
        if (taken > 0)
        {
            // These datagrams are the posts the signal recorded. Clearing here, before the drain can park, is what keeps the
            // next wait from returning on a post it has already handled.
            queue.Signal.Take();
        }

        return taken;
    }

    private static bool StopEmptyDrain(ShortHeaderQueue queue)
    {
        // Only the drain's own end check ends it, so a datagram posted during this pass keeps it alive and a queue never
        // runs two drains over the same scratch. An empty queue is also the point a deferred bulk read is completed.
        return queue.TryEndDrain();
    }

    private static bool ProcessDrainBatch(ShortHeaderQueue queue, byte[][] batch, int[] lengths, int taken)
    {
        bool held = false;
        bool leave = false;
        try
        {
            DeliverDrainBatch(queue, batch, lengths, taken, ref held, out leave);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A connection that faults on its own thread must not take the drain down: the next datagram is still the
            // listener's to route, and the connection's own close path reports the fault to its reader.
            if (!IsQuietClose(queue, exception) && queue.Owner is not null)
            {
                queue.Owner.Contain(queue, exception);
            }

            DeliverPending(queue);
        }

        if (leave)
        {
            return true;
        }

        if (held)
        {
            TryRelease(queue);
        }

        ReturnBatch(queue, batch, taken);
        if (taken < DrainBatch && queue.TryEndDrain())
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Ack-eliciting packets that may still ride on the response. Matches the default two-packet acknowledgement threshold.
    /// </summary>
    internal const int StandaloneAckDeferLimit = 2;

    /// <summary>
    /// A stream delivery below the acknowledgement threshold keeps the acknowledgement on the response packet.
    /// The threshold, an upload that has filled a small send buffer, pending <c>MAX_DATA</c>, or an acknowledgement
    /// that opened send room all flush in this turn instead of waiting out <c>max_ack_delay</c>.
    /// </summary>
    internal static bool DeferStandaloneAckFlush(
        bool streamsWaiting,
        int awaitingAck,
        bool flowCreditPending = false,
        bool uploadFlowActive = false,
        bool sendRoomOpened = false)
        => streamsWaiting
            && awaitingAck < StandaloneAckDeferLimit
            && !flowCreditPending
            && !uploadFlowActive
            && !sendRoomOpened;

    private static void DeliverDrainBatch(ShortHeaderQueue queue, byte[][] batch, int[] lengths, int taken, ref bool held, out bool leave)
    {
        leave = false;
        if (queue.Session.IsDisposed)
        {
            return;
        }

        // One hold and one release for the batch, then one flush, as the listener did for the datagrams it read in
        // one pass. Small reads and ordinary notifies still run on every batch. Bulk reads stay parked across
        // batches until the queue is empty, a destination can be filled, or the datagram cap is reached.
        for (int i = 0; i < taken && !queue.Session.IsDisposed; i++)
        {
            PathInfo path = queue.Session.CurrentPath();
            queue.Session.Handle(batch[i].AsSpan(0, lengths[i]), path, TimeProvider.System.GetUtcNow(), holdAcknowledgement: true);
            held = true;
        }

        if (queue.Session.IsDisposed)
        {
            return;
        }

        queue.Session.ReleaseAcknowledgement();
        held = false;
        queue.Session.CollectInbound(queue.DeferredBulk, queue.PendingNotify, queue.PendingDirect);
        NoteBulkProgress(queue, taken);
        // A packet that opened a stream leaves the acknowledgement queued so the response can carry it.
        // Two ack-eliciting packets, an upload past the prompt budget, pending MAX_DATA, or an acknowledgement
        // that opened the send window flush now. Otherwise the max_ack_delay timer still fires.
        bool streamsWaiting = queue.PendingNotify.Count > 0 || queue.PendingDirect.Count > 0;
        bool flowCreditPending = queue.Session.TakeFlowCreditPending();
        bool uploadFlowActive = queue.Session.TakeUploadFlowActive();
        bool sendRoomOpened = queue.Session.TakeSendRoomOpened();
        if (DeferStandaloneAckFlush(streamsWaiting, queue.Session.ApplicationUnacked, flowCreditPending, uploadFlowActive, sendRoomOpened))
        {
            DeliverPending(queue);
            queue.Session.FlushPeerAccept(resumeInline: true);
            return;
        }

        if (FlushDrain(queue, batch, taken))
        {
            queue.Session.FlushPeerAccept(resumeInline: true);
            leave = true;
            return;
        }

        DeliverPending(queue);
        queue.Session.FlushPeerAccept(resumeInline: true);
    }

    private static void NoteBulkProgress(ShortHeaderQueue queue, int taken)
    {
        if (queue.DeferredBulk.Count == 0)
        {
            queue.DatagramsSinceBulk = 0;
            return;
        }

        queue.DatagramsSinceBulk += taken;
        // Complete a parked bulk read as soon as the queue is empty or the datagram cap is reached. Parking the drain
        // for a follow-on datagram burned CPU on every batch of an upload; the next batch re-parks the read instead.
        bool queueEmpty = queue.Count == 0;
        bool cap = queue.DatagramsSinceBulk >= BulkHandoffDatagrams;
        if (queue.Session.FinishDeferredBulk(queue.DeferredBulk, cap || queueEmpty, queue.PendingNotify, queue.PendingDirect))
        {
            queue.DatagramsSinceBulk = 0;
        }
    }

    private static bool FlushDrain(ShortHeaderQueue queue, byte[][] batch, int taken)
    {
        ValueTask flush = queue.Session.FlushAsync();
        if (flush.IsCompletedSuccessfully)
        {
            flush.GetAwaiter().GetResult();
            return false;
        }

        DrainAfterFlush(queue, batch, taken, flush);
        return true;
    }

    private static void FinishBulk(ShortHeaderQueue queue, bool force)
    {
        if (queue.DeferredBulk.Count == 0)
        {
            queue.DatagramsSinceBulk = 0;
            return;
        }

        if (queue.Session.FinishDeferredBulk(queue.DeferredBulk, force, queue.PendingNotify, queue.PendingDirect))
        {
            queue.DatagramsSinceBulk = 0;
        }
    }

    private static void DeliverPending(ShortHeaderQueue queue)
    {
        if (queue.PendingDirect.Count == 0 && queue.PendingNotify.Count == 0)
        {
            return;
        }

        try
        {
            queue.Session.PublishInbound(queue.PendingNotify, queue.PendingDirect);
        }
        finally
        {
            // Clear even when a completion faults so a second delivery cannot publish the same wake twice.
            queue.PendingNotify.Clear();
            queue.PendingDirect.Clear();
        }
    }

    // A drain that ends because the session stopped (a cancelled flush or a fault) must still finish its deferred bulk
    // reads and publish pending wakes, or a parked bulk read is left with no drain to complete it. StopDrain is safe to
    // call more than once. Only out of memory may leave it: the deferred and pending lists are taken out before the work
    // runs, so a second call sees empty lists, and any other fault is contained or ends quietly.
    private static void StopDrain(ShortHeaderQueue queue)
    {
        try
        {
            if (queue.NextStopDrainExceptionForTest is { } injected)
            {
                queue.NextStopDrainExceptionForTest = null;
                throw injected;
            }

            List<ManagedQuicStream> deferred = queue.TakeDeferredBulk();
            if (deferred.Count > 0)
            {
                queue.Session.FinishDeferredBulk(deferred, force: true, queue.PendingNotify, queue.PendingDirect);
            }

            queue.DatagramsSinceBulk = 0;
            DeliverPending(queue);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            HandleStopDrainFault(queue, exception);
        }
        finally
        {
            queue.Stop();
        }
    }

    // StopDrain already ends the drain. A closing disposed or cancelled fault stays quiet; an open session is contained
    // without calling StopDrain again.
    private static void HandleStopDrainFault(ShortHeaderQueue queue, Exception exception)
    {
        if (IsQuietClose(queue, exception) || queue.Owner is null)
        {
            return;
        }

        queue.Owner.Contain(queue, exception);
    }

    private static void TryRelease(ShortHeaderQueue queue)
    {
        try
        {
            queue.Session.ReleaseAcknowledgement();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            HandleDrainException(queue, exception);
        }
    }

    // A drain fault belongs to one connection. Close and forget that connection, then stop its drain.
    // Only out of memory may leave the drain. A disposed or cancelled fault while the session or listener is
    // closing ends the drain quietly; the same fault on an open session closes that connection.
    private static void ContainDrainFault(ShortHeaderQueue queue, Exception exception)
    {
        if (queue.Owner is not null)
        {
            queue.Owner.Contain(queue, exception);
        }

        StopDrain(queue);
    }

    private static void HandleDrainException(ShortHeaderQueue queue, Exception exception)
    {
        if (IsQuietClose(queue, exception))
        {
            StopDrain(queue);
            return;
        }

        ContainDrainFault(queue, exception);
    }

    private static bool IsQuietClose(ShortHeaderQueue queue, Exception exception) =>
        exception is OperationCanceledException or ObjectDisposedException
        && DrainIsClosing(queue);

    private static bool DrainIsClosing(ShortHeaderQueue queue) =>
        queue.IsClosed
        || queue.Session.IsDisposed
        || queue.Session.IsClosed
        || queue.Session.IsClosing
        || (queue.Owner is not null && queue.Owner.IsStopping);

    private static void ReturnBatch(ShortHeaderQueue queue, byte[][] batch, int taken)
    {
        for (int i = 0; i < taken; i++)
        {
            queue.Slab.Return(batch[i]);
            batch[i] = null!;
        }

        queue.ReleaseBatch(taken);
    }

    // A flush that had to wait finishes its own pass inline on the thread that completes the flush, instead of bouncing
    // through a thread-pool continuation. A cancelled flush is a closing connection, and it ends the drain: nothing more
    // is handled for a session whose socket is gone.
    private static void DrainAfterFlush(ShortHeaderQueue queue, byte[][] batch, int taken, ValueTask flush)
    {
        // The continuation is driven by the flush completion and the method observes its own failures, so the pooled
        // ValueTask is consumed only when it already finished; a pending one is left to complete on the flush thread.
        ValueTask pending = DrainAfterFlushAsync(queue, batch, taken, flush);
        if (pending.IsCompleted)
        {
            pending.GetAwaiter().GetResult();
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private static async ValueTask DrainAfterFlushAsync(ShortHeaderQueue queue, byte[][] batch, int taken, ValueTask flush)
    {
        try
        {
            await flush.ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ReturnBatch(queue, batch, taken);
            HandleDrainException(queue, exception);
            return;
        }

        try
        {
            ReturnBatch(queue, batch, taken);
            DeliverPending(queue);
            if (queue.DrainOnReactor)
            {
                if (!queue.ResumeDrain())
                {
                    StopDrain(queue);
                }

                return;
            }

            if (DrainQueue(queue))
            {
                if (!queue.WakeDrainThread())
                {
                    StopDrain(queue);
                }
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            HandleDrainException(queue, exception);
        }
    }

    private async ValueTask<Tracked?> AcceptHelloAsync(Tracked tracked, string serverName, CancellationToken cancellationToken)
    {
        await FinishHelloAsync(tracked, serverName, cancellationToken).ConfigureAwait(false);
        return tracked;
    }

    // The part of a datagram's work that waits for the end of a batch: send what the core staged, wake the readers once, and check the
    // handshake deadline. The send is queued, not awaited: this runs on the receive loop, and a flush that waits cannot read the
    // acknowledgement that would free the socket.
    private Task CompleteAsync(Tracked tracked)
    {
        try
        {
            if (NextCompleteExceptionForTest is { } completeError)
            {
                NextCompleteExceptionForTest = null;
                throw completeError;
            }

            if (FaultNextCompleteForTest)
            {
                FaultNextCompleteForTest = false;
                throw new InvalidOperationException("injected complete fault");
            }

            tracked.Session.ReleaseAcknowledgement();
            tracked.Session.RequestFlush();
            tracked.Session.NotifyStreams(resumeInline: false);
            // Handshake datagrams stay on the listener. Resume the accept asynchronously so request
            // work never starts on that shared thread.
            tracked.Session.FlushPeerAccept(resumeInline: false);
            if (Expire(tracked))
            {
                tracked.Session.RequestFlush();
                return Task.CompletedTask;
            }

            Publish(tracked);
            return Task.CompletedTask;
        }
        catch (Exception exception) when (ShouldContain(exception))
        {
            Contain(tracked, exception);
            return Task.CompletedTask;
        }
    }

    private Tracked StartServer(UdpShard shard, byte[] localId, IPEndPoint remote, string key, int ownerShard = -1)
    {
        if (NextStartServerExceptionForTest is { } startError)
        {
            NextStartServerExceptionForTest = null;
            throw startError;
        }

        if (FaultNextStartServerForTest)
        {
            FaultNextStartServerForTest = false;
            throw new InvalidOperationException("injected start fault");
        }

        UdpShard owner = ownerShard >= 0 && _scidRoutingActive && (uint)ownerShard < (uint)_shards.Length ? _shards[ownerShard] : shard;
        byte[] serverId = localId;
        bool stamped = ownerShard >= 0 && _scidRoutingActive;
        if (stamped)
        {
            serverId = new byte[QuicConnectionSession.ConnectionIdLength];
            RandomNumberGenerator.Fill(serverId);
            serverId[0] = QuicIdentity.StampShardByte(serverId[0], ownerShard, _shards.Length, _scidShardMask);
        }

        var core = new QuicConnectionCore();
        if (_enableEarlyData && _earlySession is not null)
        {
            _earlySession.Apply(core, default, fingerprintProfile: false);
        }

        var parameters = new QuicConnectionSession.TransportParameterOptions(
            maxStreamsBidi: AdvertisedBidirectionalStreams,
            originalDestinationId: localId);
        core.StartServer(
            serverId,
            null,
            QuicConnectionSession.Parameters(client: false, serverId, in parameters),
            originalDestinationId: localId);
        if (stamped)
        {
            core.ConfigureScidShardRouting(ownerShard, _shards.Length, _scidShardMask);
        }

        var session = new QuicConnectionSession(core, owner.Transport, owner.Transport.LocalEndpoint, remote, ownsTransport: false);
        var tracked = new Tracked(session, new ManagedQuicConnection(session), serverId, key, TimeProvider.System.GetUtcNow() + _handshakeTimeout, this, owner);
        session.SetDisposedObserver(() => Forget(tracked.Key, tracked));
        if (stamped)
        {
            tracked.SecondaryKey = Convert.ToHexString(serverId);
        }

        session.SetNextTimeoutObserver(ticks => NoteNextTimeout(tracked, ticks));
        NoteNextTimeout(tracked, tracked.Deadline.UtcTicks);
        BindOneThreadLoop(tracked);
        // A server response sends on the writer that produced it. Packing several responses into one actor
        // turn made each of them wait out the others, which cut the flat H3→H1 rate on Linux.
        return tracked;
    }

    private void RegisterConnection(Tracked tracked)
    {
        tracked.Sequence = ++_nextSequence;
        _connections[tracked.Key] = tracked;
        if (tracked.SecondaryKey is { } secondary)
        {
            _scidConnections[secondary] = tracked;
        }

        NoteIdLength(tracked.LocalId.Length, 1);
    }

    private async Task FinishHelloAsync(Tracked tracked, string serverName, CancellationToken cancellationToken)
    {
        Volatile.Write(ref tracked.HelloRunning, 1);
        try
        {
            await FinishHelloCoreAsync(tracked, serverName, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref tracked.HelloRunning, 0);
        }
    }

    private async Task FinishHelloCoreAsync(Tracked tracked, string serverName, CancellationToken cancellationToken)
    {
        ManagedQuicServerConnectionOptions chosen;
        try
        {
            chosen = await _callback(tracked.Connection, new SslClientHelloInfo(serverName, SslProtocols.Tls13), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            tracked.Session.Close(0);
            tracked.Session.RequestFlush();
            Fail(tracked, new QuicException(QuicError.CallbackError, null, exception.Message));
            return;
        }

        try
        {
            QuicConnectionSession.RejectFips(chosen.AllowManagedStackUnderFips);
            tracked.Session.ConfigureAcknowledgementExperiment(chosen.AcknowledgeEveryFourthInOrderPacket, chosen.FingerprintProfile is not null);
            if (chosen.FingerprintProfile is not null)
            {
                tracked.Session.DisableEarlyData();
            }
            else if (chosen.EnableEarlyData && chosen.EarlyDataSession is not null)
            {
                tracked.Session.ApplyEarlyData(chosen.EarlyDataSession, default, fingerprintProfile: false);
            }
            X509Certificate2 certificate = Certificate(chosen);
            tracked.Session.UseRevocationMode(chosen.ServerAuthenticationOptions?.CertificateRevocationCheckMode ?? X509RevocationMode.NoCheck);
            if (chosen.MaxDatagramFrameSize is < 0 or > 65536)
            {
                throw new ArgumentOutOfRangeException(nameof(tracked), "max_datagram_frame_size must be between 0 and 65536.");
            }

            if (chosen.MaxDatagramFrameSize > 0)
            {
                tracked.Session.SetLocalMaxDatagramFrameSize((ulong)chosen.MaxDatagramFrameSize);
            }

            if (!QuicIdleTimeout.TryMilliseconds(chosen.IdleTimeout, out ulong idleMs))
            {
                throw new ArgumentOutOfRangeException(nameof(tracked), "The idle timeout is negative.");
            }

            if (idleMs != 0)
            {
                tracked.Session.SetLocalIdleTimeout(idleMs);
            }

            if (!tracked.Session.CompleteHello(certificate, QuicConnectionSession.ProtocolNames(chosen.ServerAuthenticationOptions?.ApplicationProtocols)))
            {
                Fail(tracked, new QuicException(QuicError.ConnectionAborted, null, "The handshake did not continue."));
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Fail(tracked, exception as QuicException ?? new QuicException(QuicError.CallbackError, null, exception.Message));
        }
    }

    // The receive loop calls this on its own thread. A send here deadlocks when the socket buffer is full: the
    // acknowledgement that frees it can only be read by this loop. RequestFlush runs the send on the pool.
    private Task OnTimeoutAsync(DateTimeOffset now)
    {
        // Test counters: one increment per timeout pass, not per packet.
        Interlocked.Increment(ref _timeoutPasses);
        bool quicDue = EarliestWakeTicks() <= now.UtcTicks;
        if (!quicDue)
        {
            Interlocked.Increment(ref _timeoutPassesNothingDue);
        }

        // The connection map is concurrent, so the tick walks it without copying a snapshot array or taking the gate.
        foreach (KeyValuePair<string, Tracked> entry in _connections)
        {
            Tracked tracked = entry.Value;
            if (tracked.Session.IsDisposed)
            {
                Forget(entry.Key, tracked);
                continue;
            }

            try
            {
                // A close with no due deadline still has to wake parked reads. Open connections with nothing due skip Timeout.
                bool serve = quicDue || tracked.Session.FastClosed;
                if (serve)
                {
                    tracked.Session.Timeout(now, out bool flush, out bool notify);
                    if (flush)
                    {
                        tracked.Session.RequestFlush();
                    }

                    if (notify)
                    {
                        tracked.Session.NotifyStreams(resumeInline: false);
                    }

                    tracked.Session.FlushPeerAccept(resumeInline: false);
                }

                // RFC 9000 section 10.1: an idle timeout discards the connection without a close packet, so no later
                // datagram arrives to retire the map entry. Drop it on the tick that closed it.
                if (tracked.Session.IdleTimedOut)
                {
                    Forget(entry.Key, tracked);
                    continue;
                }

                if (tracked.Session.IsClosed && !tracked.Connection.HandshakeCompleted)
                {
                    // A peer that closed during the handshake will never produce an accepted connection.
                    tracked.Session.Dispose();
                    Forget(entry.Key, tracked);
                    continue;
                }

                if (tracked.Session.IsClosed && tracked.Queue is null)
                {
                    Forget(entry.Key, tracked);
                    continue;
                }

                if (Expire(tracked))
                {
                    tracked.Session.RequestFlush();
                }
                else if (serve)
                {
                    Publish(tracked);
                }
            }
            catch (Exception exception) when (ShouldCloseFault(exception))
            {
                if (IsQuietClose(tracked, exception))
                {
                    Forget(entry.Key, tracked);
                    continue;
                }

                Contain(tracked, exception);
            }
        }

        return Task.CompletedTask;
    }

    // Called by a session under its gate whenever it publishes a new next-timeout deadline (UTC ticks, 0 for none).
    // The cache holds the earliest deadline across all connections. A new earlier deadline replaces it; when the
    // connection that held the minimum moves later (or loses its deadline), the cache is marked dirty so the next
    // NextDelay recomputes the true minimum. A connection that is not the minimum moving later leaves the cache alone.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void NoteNextTimeout(Tracked tracked, long dueTicks)
    {
        // A loop-owned connection drives its own deadlines through its epoll_wait timeout. Arming the listener's
        // timer here would wake the timer thread on every send/deadline change for no gain.
        if (tracked.Loop is not null)
        {
            // Loop-owned sessions keep their deadlines on the loop. The listener cache is unused while the one-thread loops run.
            PublishLoopDeadline(tracked, dueTicks);
            return;
        }

        bool earliest = false;
        lock (_deadlineGate)
        {
            if (dueTicks == 0)
            {
                if (ReferenceEquals(_minHolder, tracked))
                {
                    _deadlineDirty = true;
                }

                PublishLoopDeadline(tracked, 0);
                return;
            }

            if (dueTicks < _cachedMin)
            {
                _cachedMin = dueTicks;
                _minHolder = tracked;
                _deadlineDirty = false;
                PublishLoopDeadline(tracked, dueTicks);
                earliest = true;
            }
            else if (dueTicks == _cachedMin)
            {
                // Another thread's recompute can read the published deadline before this call. It does not arm the timer.
                PublishLoopDeadline(tracked, dueTicks);
                earliest = true;
            }
            else
            {
                PublishLoopDeadline(tracked, dueTicks);
                if (ReferenceEquals(_minHolder, tracked) && dueTicks > _cachedMin)
                {
                    _deadlineDirty = true;
                }
            }
        }

        // Only the earliest deadline can move a one-shot timer earlier. A later deadline is already covered by the armed
        // earliest (or sooner), and when that timer fires it recomputes the earliest across all connections. A deadline
        // that disappeared or moved later also leaves the timer alone. An injected listener has no receive loop to miss
        // the arm.
        if (earliest && !_injected)
        {
            ArmWake(tracked.Shard ?? _shards[0], dueTicks);
        }
    }

    // One armed timer covers the connections of every shard, so a deadline whose own shard is gone goes to a living one.
    private void ArmWake(UdpShard preferred, long dueTicks)
    {
        if (Volatile.Read(ref preferred.WakeClosed) == 0)
        {
            QuicDeadlineWake wake = EnsureWake(preferred);
            if (!ReferenceEquals(wake, ClosedWake))
            {
                wake.Note(dueTicks);
                if (Volatile.Read(ref preferred.WakeClosed) != 0)
                {
                    Volatile.Read(ref preferred.Wake)?.Dispose();
                }

                return;
            }
        }

        for (int i = 0; i < _shards.Length; i++)
        {
            UdpShard shard = _shards[i];
            if (Volatile.Read(ref shard.WakeClosed) == 0)
            {
                QuicDeadlineWake wake = EnsureWake(shard);
                if (!ReferenceEquals(wake, ClosedWake))
                {
                    wake.Note(dueTicks);
                    if (Volatile.Read(ref shard.WakeClosed) != 0)
                    {
                        Volatile.Read(ref shard.Wake)?.Dispose();
                    }

                    return;
                }
            }
        }
    }

    // The timer of a dead shard may have been the only one armed. Taking the deadline gate after the shard's wake closed
    // orders this against NoteNextTimeout: a deadline noted before is read here, and one noted after sees the closed wake.
    private void MoveWakeToLivingShard(UdpShard dead)
    {
        if (_injected)
        {
            return;
        }

        long dueTicks;
        lock (_deadlineGate)
        {
            dueTicks = EarliestWakeTicks();
        }

        if (dueTicks != long.MaxValue)
        {
            ArmWake(dead, dueTicks);
        }
    }

    private QuicDeadlineWake EnsureWake(UdpShard shard)
    {
        QuicDeadlineWake? wake = Volatile.Read(ref shard.Wake);
        if (wake is not null)
        {
            if (Volatile.Read(ref shard.WakeClosed) != 0)
            {
                wake.Dispose();
                return ClosedWake;
            }

            return wake;
        }

        if (Volatile.Read(ref shard.WakeClosed) != 0)
        {
            return ClosedWake;
        }

        BeforeWakeInstallForTest?.Invoke();
        var created = new QuicDeadlineWake(EarliestWakeTicks, OnWakeDue);
        QuicDeadlineWake? winner = Interlocked.CompareExchange(ref shard.Wake, created, null);
        if (winner is null)
        {
            if (Volatile.Read(ref shard.WakeClosed) != 0)
            {
                created.Dispose();
                return ClosedWake;
            }

            return created;
        }

        created.Dispose();
        return winner;
    }

    private static readonly QuicDeadlineWake ClosedWake = CreateClosedWake();

    private static QuicDeadlineWake CreateClosedWake()
    {
        var wake = new QuicDeadlineWake(static () => long.MaxValue, static _ => { });
        wake.Dispose();
        return wake;
    }

    private long EarliestWakeTicks()
    {
        long earliest = _deadlineDirty ? RecomputeEarliestDeadline() : Volatile.Read(ref _cachedMin);
        return earliest;
    }

    private void OnWakeDue(DateTimeOffset now)
    {
        // Several shards already call this at the same time on Linux. Timeout takes the session gate, and RequestFlush
        // only posts the send, so a timer callback beside the Windows or macOS receive loop is the same exclusion.
        // Test counter: one increment per wake callback, which is one timeout pass.
        Interlocked.Increment(ref _wakeTimeoutPasses);
        try
        {
            OnTimeoutAsync(now).GetAwaiter().GetResult();
        }
        catch (Exception exception) when (ShouldCloseFault(exception))
        {
            // Per-connection faults are contained inside the pass. Anything else still must not leave this thread,
            // and QuicDeadlineWake re-arms after this callback returns.
            ReportFault(exception);
        }
    }

    private static bool ShouldCloseFault(Exception exception) =>
        exception is not OutOfMemoryException;

    // Recomputes the earliest deadline across the connection map when the cached minimum went stale. The scan reads
    // each session's published deadline without taking its gate, so it never blocks a connection's wake or drain.
    private long RecomputeEarliestDeadline()
    {
        lock (_deadlineGate)
        {
            if (!_deadlineDirty)
            {
                return _cachedMin;
            }

            long earliest = long.MaxValue;
            Tracked? holder = null;
            foreach (KeyValuePair<string, Tracked> entry in _connections)
            {
                Tracked tracked = entry.Value;
                if (tracked.Removed)
                {
                    continue;
                }

                long dueTicks = tracked.Session.NextTimeoutTicksFast();
                if (!tracked.Connection.HandshakeCompleted)
                {
                    long handshakeTicks = tracked.Deadline.UtcTicks;
                    if (dueTicks == 0 || handshakeTicks < dueTicks)
                    {
                        dueTicks = handshakeTicks;
                    }
                }

                if (dueTicks != 0 && dueTicks < earliest)
                {
                    earliest = dueTicks;
                    holder = tracked;
                }
            }

            _cachedMin = earliest;
            _minHolder = holder;
            _deadlineDirty = false;
            return earliest;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void Forget(string key, Tracked tracked)
    {
        lock (_gate)
        {
            bool matched = false;
            if (_connections.TryGetValue(key, out Tracked? current) && ReferenceEquals(current, tracked))
            {
                _connections.TryRemove(key, out _);
                matched = true;
            }

            if (tracked.SecondaryKey is { } secondary
                && _scidConnections.TryGetValue(secondary, out Tracked? secondaryCurrent)
                && ReferenceEquals(secondaryCurrent, tracked))
            {
                _scidConnections.TryRemove(secondary, out _);
                matched = true;
            }

            if (!matched)
            {
                return;
            }

            NoteIdLength(tracked.LocalId.Length, -1);
            tracked.MarkRemoved();
            if (tracked.Loop is OneThreadLoop loop)
            {
                loop.NotifyCleanup();
            }

            lock (_deadlineGate)
            {
                if (ReferenceEquals(_minHolder, tracked))
                {
                    _deadlineDirty = true;
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private TimeSpan NextDelay(DateTimeOffset now)
    {
        // The receive loop runs this every pass. The cached minimum is O(1) while it is current; it is recomputed
        // only when the connection that held it moved its deadline later or was removed, so the loop never walks the
        // connection map on a pass where the earliest deadline did not change.
        long earliest = _deadlineDirty ? RecomputeEarliestDeadline() : Volatile.Read(ref _cachedMin);
        return earliest == long.MaxValue ? TimeSpan.MaxValue : TimeSpan.FromTicks(earliest - now.UtcTicks);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool Expire(Tracked tracked)
    {
        if (tracked.Connection.HandshakeCompleted || TimeProvider.System.GetUtcNow() <= tracked.Deadline)
        {
            return false;
        }

        // Claim the single publish/fail transition atomically. A shard timer and the owning shard's handshake
        // completion can both reach here, and only the first may close and fail the connection.
        if (!tracked.TryMarkPublished())
        {
            return false;
        }

        tracked.Session.Close(0);
        FailClaimed(tracked, new QuicException(QuicError.ConnectionTimeout, null, "The handshake timed out."));
        tracked.Session.Dispose();
        Forget(tracked.Key, tracked);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Publish(Tracked tracked)
    {
        if (!tracked.Connection.HandshakeCompleted)
        {
            if (Volatile.Read(ref tracked.HelloRunning) == 0 && tracked.Session.Handshake.IsFaulted)
            {
                Exception error = tracked.Session.Handshake.Exception?.InnerException
                    ?? new QuicException(QuicError.ConnectionAborted, null, "The handshake failed.");
                Fail(tracked, error);
            }

            return;
        }

        // The check-and-set is one atomic claim: two shard loops can both see a completed handshake, and only the
        // first may enqueue the connection or hand it to a waiter.
        if (!tracked.TryMarkPublished())
        {
            return;
        }

        TaskCompletionSource<ManagedQuicConnection>? waiter = null;
        lock (_gate)
        {
            if (_waiters.Count > 0)
            {
                waiter = _waiters.Dequeue().Completion;
            }
            else
            {
                _ready.Enqueue(tracked.Connection);
            }
        }

        waiter?.TrySetResult(tracked.Connection);
    }

    private void Fail(Tracked tracked, Exception error)
    {
        if (!tracked.TryMarkPublished())
        {
            return;
        }

        FailClaimed(tracked, error);
        tracked.Session.Close(0);
        tracked.Session.Dispose();
        Forget(tracked.Key, tracked);
    }

    private bool ShouldContain(Exception exception) =>
        exception is not OutOfMemoryException
        && !IsStopping;

    internal bool IsStopping => _stop.IsCancellationRequested;

    private void Contain(ShortHeaderQueue queue, Exception exception)
    {
        foreach (KeyValuePair<string, Tracked> entry in _connections)
        {
            if (ReferenceEquals(entry.Value.Session, queue.Session) || ReferenceEquals(entry.Value.Queue, queue))
            {
                Contain(entry.Value, exception);
                return;
            }
        }

        try
        {
            queue.Close();
        }
        catch (Exception closeError) when (ShouldCloseFault(closeError))
        {
            // Closing the queue after a fault is best-effort.
        }

        CloseFaulted(queue.Session);
        ReportFault(exception);
    }

    private void Contain(Tracked tracked, Exception exception, bool force = false)
    {
        if (!force && exception is SocketException)
        {
            return;
        }

        if (!force && IsQuietClose(tracked, exception))
        {
            Forget(tracked.Key, tracked);
            return;
        }

        CloseFaulted(tracked.Session);
        try
        {
            tracked.Queue?.Close();
        }
        catch (Exception closeError) when (ShouldCloseFault(closeError))
        {
            // Closing the queue after a fault is best-effort. The connection is still forgotten.
        }

        Forget(tracked.Key, tracked);
        if (tracked.TryMarkFaulted())
        {
            ReportFault(tracked, exception);
        }
    }

    private bool IsQuietClose(Tracked tracked, Exception exception) =>
        exception is OperationCanceledException or ObjectDisposedException
        && (tracked.Session.IsDisposed || tracked.Session.IsClosed || tracked.Session.IsClosing || IsStopping);

    private static void CloseFaulted(QuicConnectionSession session)
    {
        try
        {
            if (!session.IsDisposed)
            {
                session.Close(QuicConnectionSession.QuicTransportFault);
            }
        }
        catch (Exception closeError) when (ShouldCloseFault(closeError))
        {
            // Closing after a fault is best-effort. The streams are still woken and the connection forgotten.
        }

        try
        {
            if (!session.IsDisposed)
            {
                session.RequestFlush();
            }
        }
        catch (Exception flushError) when (ShouldCloseFault(flushError))
        {
            // A faulted connection does not have to flush; a parked write still observes the close.
        }

        try
        {
            session.NotifyStreams(resumeInline: false);
        }
        catch (Exception notifyError) when (ShouldCloseFault(notifyError))
        {
            // A wake failure must not escape a drain, timer, or pool thread.
        }
    }

    private int _faultReports;
    private long _faultWindowTicks;

    private void ReportFault(Tracked tracked, Exception exception)
    {
        var reported = new QuicException(QuicError.InternalError, null, exception.GetType().Name);
        if (!tracked.Connection.HandshakeCompleted)
        {
            Fail(tracked, reported);
        }

        ReportFault(exception);
    }

    private void ReportFault(Exception exception)
    {
        long now = Environment.TickCount64;
        long window = Volatile.Read(ref _faultWindowTicks);
        if (now - window >= 1000)
        {
            Volatile.Write(ref _faultWindowTicks, now);
            Volatile.Write(ref _faultReports, 0);
        }

        if (Interlocked.Increment(ref _faultReports) > 8)
        {
            return;
        }

        QuicEventSource.Log.ConnectionFault(FormatFault(exception));
    }

    private async Task OnShardLoopFaultedAsync(UdpShard shard, Task loop)
    {
        Exception? error = loop.Exception?.InnerException ?? loop.Exception;
        if (error is null || IsStopping)
        {
            return;
        }

        try
        {
            await FailShardAsync(shard, error, error as QuicException ?? new QuicException(QuicError.InternalError, null, error.GetType().Name)).ConfigureAwait(false);
        }
        catch (Exception cleanupError) when (cleanupError is not OutOfMemoryException)
        {
            // Nobody awaits this continuation. Without the report a failed cleanup would go unnoticed.
            ReportFault(cleanupError);
        }
    }

    private void FailClaimed(Tracked tracked, Exception error)
    {
        // Only an accept that was already waiting when this connection started may observe its failure. A waiter that
        // arrived later belongs to the next connection attempt; failing it with an abandoned handshake's error hides
        // the fresh connection it is waiting for.
        TaskCompletionSource<ManagedQuicConnection>? waiter;
        lock (_gate)
        {
            waiter = _waiters.Count > 0 && _waiters.Peek().Sequence < tracked.Sequence
                ? _waiters.Dequeue().Completion
                : null;
        }

        waiter?.TrySetException(error);
    }

    private static X509Certificate2 Certificate(ManagedQuicServerConnectionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        X509Certificate? certificate = options.ServerAuthenticationOptions?.ServerCertificate
            ?? options.ServerAuthenticationOptions?.ServerCertificateContext?.TargetCertificate;
        if (certificate is not X509Certificate2 concrete)
        {
            throw new QuicException(QuicError.CallbackError, null, "The server certificate is missing.");
        }

        return concrete;
    }

    private static async ValueTask<Tracked?> ReplyToUnknownVersionAsync(UdpShard shard, byte[] reply, int written, IPEndPoint remote, CancellationToken cancellationToken)
    {
        try
        {
            await shard.Transport.SendAsync(reply.AsMemory(0, written), remote, cancellationToken).ConfigureAwait(false);
        }
        catch (SocketException)
        {
            // A version-negotiation reply is best-effort.
        }
        catch (ObjectDisposedException)
        {
            // The listener is closing. The reply is dropped.
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(reply);
        }

        return null;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool TryDestination(ReadOnlySpan<byte> datagram, out ReadOnlySpan<byte> id, out Tracked? known, out bool initial)
        => TryDestination(datagram, out id, out known, out initial, out _);

    private bool TryDestination(ReadOnlySpan<byte> datagram, out ReadOnlySpan<byte> id, out Tracked? known, out bool initial, out int knownCidLength)
    {
        id = default;
        known = null;
        initial = false;
        knownCidLength = 0;
        if (datagram.IsEmpty)
        {
            return false;
        }

        if ((datagram[0] & 0x80) == 0)
        {
            if (!TryMatchShort(datagram, out Tracked? match, out knownCidLength) || match is null)
            {
                return false;
            }

            id = match.LocalId;
            known = match;
            return true;
        }

        if (!QuicDatagramReader.TryParse(datagram, 0, out QuicPacket packet)
            || packet.DestinationConnectionId.IsEmpty)
        {
            return false;
        }

        id = packet.DestinationConnectionId;
        initial = packet.Kind == QuicPacketKind.Initial;
        return true;
    }

    // The caller does not hold _gate. A short header has no length, so each live length is looked up, longest first.
    // One byte must remain after the identifier for the packet number, matching the previous scan. The connection map
    // is a concurrent dictionary, so the per-datagram lookup takes no listener-wide lock.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool TryMatchShort(ReadOnlySpan<byte> datagram, out Tracked? known)
        => TryMatchShort(datagram, out known, out _);

    private bool TryMatchShort(ReadOnlySpan<byte> datagram, out Tracked? known, out int matchedLength)
    {
        known = null;
        matchedLength = 0;
        int max = Math.Min(datagram.Length - 2, QuicDatagramReader.MaxConnectionIdLength);
        if (max < 1)
        {
            return false;
        }

        Span<char> hex = stackalloc char[QuicDatagramReader.MaxConnectionIdLength * 2];
        var lookup = _connections.GetAlternateLookup<ReadOnlySpan<char>>();
        var scidLookup = _scidConnections.GetAlternateLookup<ReadOnlySpan<char>>();
        for (int length = max; length >= 1; length--)
        {
            if (Volatile.Read(ref _idLengthCounts[length]) == 0)
            {
                continue;
            }

            Convert.TryToHexString(datagram.Slice(1, length), hex, out int written);
            if (scidLookup.TryGetValue(hex[..written], out Tracked? tracked)
                || lookup.TryGetValue(hex[..written], out tracked))
            {
                known = tracked;
                matchedLength = length;
                return true;
            }
        }

        return false;
    }

    private bool TryLookupConnection(ReadOnlySpan<char> hex, out Tracked? tracked)
    {
        if (_scidConnections.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(hex, out tracked))
        {
            return true;
        }

        return _connections.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(hex, out tracked);
    }

    // The caller holds _gate. The count is read without the gate on the short-header lookup path, so publish it with a
    // volatile write.
    private void NoteIdLength(int length, int delta)
    {
        if ((uint)length - 1u >= (uint)QuicDatagramReader.MaxConnectionIdLength)
        {
            return;
        }

        int previous = _idLengthCounts[length];
        int updated = previous + delta;
        if (updated < 0)
        {
            updated = 0;
        }

        Volatile.Write(ref _idLengthCounts[length], updated);
        if (previous == 0 && updated > 0)
        {
            Volatile.Write(ref _liveIdLengths, _liveIdLengths + 1);
        }
        else if (previous > 0 && updated == 0)
        {
            int kinds = _liveIdLengths - 1;
            Volatile.Write(ref _liveIdLengths, kinds < 0 ? 0 : kinds);
        }
    }

    // True when a live connection uses a destination id longer than <paramref name="length"/>. A last-hit
    // short-header match must then fall through so a longer id is not stolen by a shorter prefix.
    internal bool HasLiveIdLongerThan(int length)
    {
        if (Volatile.Read(ref _liveIdLengths) <= 1)
        {
            return false;
        }

        int max = QuicDatagramReader.MaxConnectionIdLength;
        for (int candidate = length + 1; candidate <= max; candidate++)
        {
            if (Volatile.Read(ref _idLengthCounts[candidate]) != 0)
            {
                return true;
            }
        }

        return false;
    }

    // Test hooks for the lock-free short-header lookup. They exercise the same connection map and lookup path the
    // receive loop uses, without a live handshake.
    internal object AddConnectionForTest(byte[] id)
    {
        lock (_gate)
        {
            string key = Convert.ToHexString(id);
            var tracked = new Tracked(null!, null!, id, key, DateTimeOffset.MaxValue, this)
            {
                Sequence = ++_nextSequence,
            };
            NoteIdLength(id.Length, 1);
            _connections[key] = tracked;
            return tracked;
        }
    }

    // Test hook for the atomic publish/fail claim. Returns true only for the first caller on a connection.
    internal static bool TryMarkPublishedForTest(object tracked) => ((Tracked)tracked).TryMarkPublished();

    internal bool RemoveConnectionForTest(byte[] id, object tracked)
    {
        string key = Convert.ToHexString(id);
        if (!_connections.TryGetValue(key, out Tracked? current) || !ReferenceEquals(current, tracked))
        {
            return false;
        }

        Forget(key, (Tracked)tracked);
        return true;
    }

    internal bool TryMatchShortForTest(byte[] datagram, out object? tracked)
    {
        bool matched = TryMatchShort(datagram, out Tracked? known);
        tracked = known;
        return matched;
    }

    internal void ReportFaultForTest()
    {
        try
        {
            throw new InvalidOperationException("injected report");
        }
        catch (InvalidOperationException exception)
        {
            ReportFault(exception);
        }
    }

    internal static string FormatFault(Exception exception)
    {
        var text = new System.Text.StringBuilder(exception.GetType().Name);
        StackTrace trace = new(exception, fNeedFileInfo: false);
        int frames = Math.Min(8, trace.FrameCount);
        for (int i = 0; i < frames; i++)
        {
            string? name = trace.GetFrame(i)?.GetMethod()?.Name;
            if (!string.IsNullOrEmpty(name))
            {
                text.Append(' ').Append(name);
            }
        }

        return text.ToString();
    }

    internal void ContainOrphanQueueForTest(QuicConnectionSession session)
    {
        foreach (KeyValuePair<string, Tracked> entry in _connections)
        {
            if (ReferenceEquals(entry.Value.Session, session))
            {
                Forget(entry.Key, entry.Value);
                break;
            }
        }

        var queue = new ShortHeaderQueue { Owner = this, Session = session };
        Contain(queue, new InvalidOperationException("injected orphan fault"));
    }

    internal void TryReleaseForTest(ManagedQuicConnection connection)
    {
        ShortHeaderQueue? queue = FindQueue(connection);
        if (queue is not null)
        {
            TryRelease(queue);
        }
    }

    internal void FaultNextDrainForTest(ManagedQuicConnection connection, bool preferReactor)
    {
        FaultNextDrainForTest(connection, preferReactor, new InvalidOperationException("injected drain fault"));
    }

    internal void FaultNextDrainForTest(ManagedQuicConnection connection, bool preferReactor, Exception exception)
    {
        if (preferReactor)
        {
            connection.SessionForTest.PreferReceiveReactorForTest();
        }

        ShortHeaderQueue? queue = FindQueue(connection);
        if (queue is not null)
        {
            if (preferReactor)
            {
                queue.PreferReactor();
            }

            queue.NextDrainExceptionForTest = exception;
        }
    }

    // path 0 = thread-pool DrainItem, 1 = reactor RunReactorDrain, 2 = DrainAfterFlush continuation.
    internal void RunDrainFaultForTest(ManagedQuicConnection connection, int path, Exception exception)
    {
        ShortHeaderQueue? queue = FindQueue(connection);
        if (queue is null)
        {
            return;
        }

        if (path == 2)
        {
            DrainAfterFlush(queue, queue.Batch, 0, ValueTask.FromException(exception));
            return;
        }

        if (path == 3)
        {
            queue.NextDrainExceptionForTest = exception;
            DrainAfterFlush(queue, queue.Batch, 0, ValueTask.CompletedTask);
            return;
        }

        queue.NextDrainExceptionForTest = exception;
        if (path == 1)
        {
            queue.PreferReactor();
            queue.WakeDrainForTest();
            queue.RunReactorDrain();
            return;
        }

        queue.ExecutePoolDrainForTest();
    }

    internal void StopDrainForTest(ManagedQuicConnection connection, Exception exception)
    {
        ShortHeaderQueue? queue = FindQueue(connection);
        if (queue is null)
        {
            return;
        }

        queue.NextStopDrainExceptionForTest = exception;
        StopDrain(queue);
    }

    private ShortHeaderQueue? FindQueue(ManagedQuicConnection connection)
    {
        foreach (KeyValuePair<string, Tracked> entry in _connections)
        {
            if (ReferenceEquals(entry.Value.Connection, connection) || ReferenceEquals(entry.Value.Session, connection.SessionForTest))
            {
                return entry.Value.Queue;
            }
        }

        return null;
    }

    // Test hooks for the cached earliest-deadline tracker. They exercise the same update and recompute the receive loop uses.
    internal void NoteNextTimeoutForTest(object tracked, long dueTicks) => NoteNextTimeout((Tracked)tracked, dueTicks);

    internal Task TickTimeoutsForTest() => OnTimeoutAsync(TimeProvider.System.GetUtcNow());

    internal TimeSpan NextDelayForTest(DateTimeOffset now) => NextDelay(now);

    internal long EarliestDeadlineTicksForTest
    {
        get
        {
            lock (_deadlineGate)
            {
                return _cachedMin;
            }
        }
    }

    // 1 while a shard is inside a receive wait that has no deadline, 2 while that wait has a deadline, otherwise 0.
    internal int ReceiveWaitForTest
    {
        get
        {
            bool parked = false;
            for (int i = 0; i < _shards.Length; i++)
            {
                int wait = Volatile.Read(ref _shards[i].ReceiveWaitForTest);
                if (wait == 2)
                {
                    return 2;
                }

                if (wait == 1)
                {
                    parked = true;
                }
            }

            return parked ? 1 : 0;
        }
    }

    internal long TimeoutPassesForTest => Volatile.Read(ref _timeoutPasses);

    internal long TimeoutPassesNothingDueForTest => Volatile.Read(ref _timeoutPassesNothingDue);

    internal long WakeTimeoutPassesForTest => Volatile.Read(ref _wakeTimeoutPasses);

    internal bool WakeClosedForTest
    {
        get
        {
            for (int i = 0; i < _shards.Length; i++)
            {
                if (Volatile.Read(ref _shards[i].WakeClosed) == 0)
                {
                    return false;
                }
            }

            return true;
        }
    }

    internal bool WakeCreatedForTest
    {
        get
        {
            for (int i = 0; i < _shards.Length; i++)
            {
                if (Volatile.Read(ref _shards[i].Wake) is not null)
                {
                    return true;
                }
            }

            return false;
        }
    }

    internal long WakeArmedForTest
    {
        get
        {
            long earliest = long.MaxValue;
            for (int i = 0; i < _shards.Length; i++)
            {
                QuicDeadlineWake? wake = Volatile.Read(ref _shards[i].Wake);
                long armed = wake?.ArmedForTicks ?? long.MaxValue;
                if (armed < earliest)
                {
                    earliest = armed;
                }
            }

            return earliest;
        }
    }

    internal string WakeDumpForTest()
    {
        var parts = new System.Text.StringBuilder();
        for (int i = 0; i < _shards.Length; i++)
        {
            QuicDeadlineWake? wake = Volatile.Read(ref _shards[i].Wake);
            parts.Append(" shard").Append(i)
                .Append(" closed=").Append(Volatile.Read(ref _shards[i].WakeClosed))
                .Append(" wake=").Append(wake is null ? "null" : wake.GetHashCode().ToString(System.Globalization.CultureInfo.InvariantCulture))
                .Append(" armed=").Append(wake?.ArmedForTicks ?? long.MaxValue);
        }

        return parts.ToString();
    }

    internal Action? BeforeWakeInstallForTest;

    internal Action? AfterCloseWakeReadForTest
    {
        get => _shards[0].AfterCloseWakeReadForTest;
        set => _shards[0].AfterCloseWakeReadForTest = value;
    }

    internal void ArmWakeForTest(long dueTicks)
    {
        if (dueTicks == 0 || _injected)
        {
            return;
        }

        for (int i = 0; i < _shards.Length; i++)
        {
            UdpShard shard = _shards[i];
            if (Volatile.Read(ref shard.WakeClosed) == 0)
            {
                EnsureWake(shard).Note(dueTicks);
                if (Volatile.Read(ref shard.WakeClosed) != 0)
                {
                    Volatile.Read(ref shard.Wake)?.Dispose();
                }
            }
        }
    }

    internal bool DeadlineDirtyForTest
    {
        get
        {
            lock (_deadlineGate)
            {
                return _deadlineDirty;
            }
        }
    }

    internal Task TimeoutTickForTest(DateTimeOffset now) => OnTimeoutAsync(now);

    internal object AddConnectionForTest(byte[] id, QuicConnectionSession session)
    {
        lock (_gate)
        {
            string key = Convert.ToHexString(id);
            var tracked = new Tracked(session, new ManagedQuicConnection(session), id, key, DateTimeOffset.MaxValue, this)
            {
                Sequence = ++_nextSequence,
            };
            NoteIdLength(id.Length, 1);
            _connections[key] = tracked;
            return tracked;
        }
    }

    internal object AddConnectionForTest(byte[] id, QuicConnectionSession session, int shardIndex)
    {
        lock (_gate)
        {
            string key = Convert.ToHexString(id);
            var tracked = new Tracked(session, new ManagedQuicConnection(session), id, key, DateTimeOffset.MaxValue, this, _shards[shardIndex])
            {
                Sequence = ++_nextSequence,
            };
            NoteIdLength(id.Length, 1);
            _connections[key] = tracked;
            return tracked;
        }
    }

    /// <summary>One UDP receive shard: its own socket, its own receive loop, and its own receive reactor.</summary>
    internal sealed class UdpShard
    {
        internal UdpShard(IUdpPacketTransport transport, ReceiveReactorPool reactor)
        {
            Transport = transport;
            Reactor = reactor;
        }

        internal IUdpPacketTransport Transport { get; }

        internal ReceiveReactorPool Reactor { get; }

        internal int ReceiveWaitForTest;

        internal Task Loop { get; set; } = Task.CompletedTask;

        internal int SocketErrorSeries;

        internal bool SocketErrorReported;

        internal QuicDeadlineWake? Wake;

        internal int WakeClosed;

        internal int Died;

        internal int TransportDisposed;

        internal Action? AfterCloseWakeReadForTest;
    }

    private readonly struct AcceptWaiter
    {
        internal AcceptWaiter(TaskCompletionSource<ManagedQuicConnection> completion, long sequence)
        {
            Completion = completion;
            Sequence = sequence;
        }

        internal TaskCompletionSource<ManagedQuicConnection> Completion { get; }

        internal long Sequence { get; }
    }

    internal sealed class Tracked
    {
        internal Tracked(QuicConnectionSession session, ManagedQuicConnection connection, byte[] localId, string key, DateTimeOffset deadline, ManagedQuicListener owner, UdpShard? shard = null)
        {
            Session = session;
            Connection = connection;
            LocalId = localId;
            Key = key;
            Deadline = deadline;
            Owner = owner;
            Shard = shard;
        }

        internal ManagedQuicListener Owner { get; }

        /// <summary>The shard that owns this connection's socket, or null for a test-only placeholder.</summary>
        internal UdpShard? Shard { get; }

        internal byte[] LocalId { get; }

        /// <summary>True after this turn already recorded the connection in the drain list.</summary>
        internal bool TurnNoted;

        internal string Key { get; }

        /// <summary>The stamped server SCID lookup key when SCID shard routing is active, or null.</summary>
        internal string? SecondaryKey { get; set; }

        internal DateTimeOffset Deadline { get; }

        /// <summary>Order of this connection attempt against accept waiters, assigned under the listener gate.</summary>
        internal long Sequence { get; set; }

        internal QuicConnectionSession Session { get; }

        internal ManagedQuicConnection Connection { get; }

        private int _published;

        private int _faulted;

        private volatile bool _removed;

        private volatile bool _onLoop;

        /// <summary>True while a one-thread loop owns this connection. A deadline noted after that is ignored.</summary>
        internal bool OnLoop
        {
            get => _onLoop;
            set => _onLoop = value;
        }

        /// <summary>
        /// Atomically claims the single publish/fail transition for this connection. Returns true only for the first
        /// caller, so concurrent shard timer and handshake-completion paths cannot both accept or fail it.
        /// </summary>
        internal bool TryMarkPublished() => Interlocked.CompareExchange(ref _published, 1, 0) == 0;

        internal bool TryMarkFaulted() => Interlocked.Exchange(ref _faulted, 1) == 0;

        /// <summary>True once the connection has been removed from the listener's map, so a cached deadline skips it.</summary>
        internal bool Removed => _removed;

        internal void MarkRemoved() => _removed = true;

        /// <summary>
        /// Established short-header datagrams for this connection, handled off the listener thread. Created the first time one
        /// arrives, so a handshake never pays for it.
        /// </summary>
        internal ShortHeaderQueue? Queue { get; set; }

        /// <summary>The one-thread loop that accepted this connection, or null on today's path.</summary>
        internal object? Loop { get; set; }

        /// <summary>1 after the certificate callback has been posted off the loop.</summary>
        internal int HelloPosted;

        /// <summary>1 while FinishHelloAsync is choosing the options and completing the hello.</summary>
        internal int HelloRunning;
    }

    /// <summary>
    /// A small fixed pool of receive reactor threads shared by every connection's short-header queue. A sustained
    /// upload hands its drain to this pool instead of starting a dedicated thread per connection, so the thread count
    /// stays bounded no matter how many connections are uploading at once.
    /// </summary>
    internal sealed class ReceiveReactorPool : ReactorPoolBase<ShortHeaderQueue>
    {
        private static readonly ReceiveReactorPool Instance = new();

        private ReceiveReactorPool()
            : base("Titanium.Quic.ReceiveReactor")
        {
        }

        internal ReceiveReactorPool(string threadName, int threadCount)
            : base(threadName, threadCount)
        {
        }

        /// <summary>The shared pool used by a single-socket listener and by tests.</summary>
        internal static ReceiveReactorPool Shared => Instance;

        /// <summary>Test hook. The fixed number of reactor threads in the shared pool.</summary>
        internal static int ThreadCountForTest => Instance.ThreadCount;

        /// <summary>Test hook. Reactor threads currently parked waiting for work.</summary>
        internal static int ParkedForTest => Instance.ParkedCount;


        protected override void Process(ShortHeaderQueue item) => item.RunReactorDrain();
    }

    /// <summary>
    /// An ordered, bounded queue of established short-header datagrams for one connection, drained on the thread pool.
    /// A connection that stalls while it decrypts or sends cannot hold up the listener, which is what a single receive loop with
    /// every connection on it did: one slow worker stopped the next datagram from being read for every other connection.
    /// </summary>
    internal sealed class ShortHeaderQueue
    {
        // Datagrams in flight for one connection: queued plus the batch being handled. Past this the listener drops the
        // datagram instead of parking on a waiter, so a slow connection never head-of-line blocks the shared listener.
        // QUIC retransmits a lost datagram, so the connection stays correct and memory stays bounded.
        internal const int Capacity = 512;

        // Queue depth at which a drain is long enough to move to the shared receive reactor pool. A short
        // drain (a request or two) stays on the thread pool so it keeps the posting thread's local-queue locality; a sustained
        // burst (an upload) hands off to the reactor so the long drain does not pay a pool work item per pass.
        internal const int ReactorQueueThreshold = 8;

        // Incoming bytes processed in one drain before the connection prefers the receive reactor. A request/response
        // drain (a small request) stays on the thread pool; a sustained upload hands off once it passes this volume.
        internal const int ReactorDrainBytesThreshold = 65_536;

        // Single-producer/single-consumer ring. The listener thread is the only producer and the drain is the only
        // consumer, so the per-datagram enqueue and dequeue need no monitor. Capacity is a power of two.
        private readonly Queued[] _ring = new Queued[Capacity];

        private int _head;

        private int _tail;

        internal int _reserved;

        // 1 while a drain owns the queue's scratch, 0 otherwise. The producer claims it with a compare-exchange and the
        // consumer releases it only when the ring is empty, so a queue never runs two drains at once.
        private int _running;

        // The condition a drain parks on for the next datagram of a burst. Signalled from Post after the datagram is
        // published to the ring.
        private readonly QuicDatagramSignal _signal = new();

        // 1 while a shared receive reactor thread owns this queue's drain, 0 otherwise. Serializes the shared pool so
        // two reactor threads never drain the same queue at once.
        private int _reactorClaimed;

        // Set when a wake is pending for the shared receive reactor pool, so repeated posts coalesce into one enqueue.
        private int _drainWakeSignaled;

        private int _drainThreadId;

        private int _drainRuns;

        private int _closedFlag;

        // 1 while the current drain runs on a shared reactor thread, 0 while it runs on the thread pool.
        private int _drainOnReactor;

        // Set by Post when a running thread-pool drain's queue grows past ReactorQueueThreshold, so the drain hands off.
        private int _reactorHandoffRequested;

        // Sticky per connection: set once a drain proves long, so later drains start on the reactor.
        private int _preferReactor;

        // Incoming bytes processed in the current drain, reset when a new drain starts.
        private int _drainBytes;

        // Datagrams dropped because the queue was at Capacity. Test hook.
        private int _dropped;

        /// <summary>The one work item this queue's drain runs on, kept so a burst does not allocate one per pass.</summary>
        internal IThreadPoolWorkItem Work { get; }

        /// <summary>
        /// Scratch for one drain pass. Only one drain runs for a queue at a time (the slot is claimed in <see cref="Post"/> and
        /// released by <see cref="Stop"/> under the same gate), so the pass owns these arrays for its whole life.
        /// </summary>
        internal byte[][] Batch { get; } = new byte[ManagedQuicListener.DrainBatch][];

        internal int[] Lengths { get; } = new int[ManagedQuicListener.DrainBatch];

        // Bulk reads deferred across consecutive batches of this drain. One drain owns the queue, so these lists are not shared.
        internal List<ManagedQuicStream> DeferredBulk { get; } = new(2);

        /// <summary>
        /// Moves the deferred bulk reads out of the queue so a second stop sees an empty list. The drain slot
        /// serializes access to the list, so no lock is needed.
        /// </summary>
        internal List<ManagedQuicStream> TakeDeferredBulk()
        {
            if (DeferredBulk.Count == 0)
            {
                return DeferredBulk;
            }

            var taken = new List<ManagedQuicStream>(DeferredBulk);
            DeferredBulk.Clear();
            return taken;
        }

        internal List<ManagedQuicStream> PendingNotify { get; } = new(4);

        internal List<ManagedQuicStream.ReadOp> PendingDirect { get; } = new(2);

        internal int DatagramsSinceBulk;

        internal ShortHeaderQueue() => Work = new DrainItem(this);

        /// <summary>Bounded pool of datagram buffers for this connection's short-header queue.</summary>
        internal ShortHeaderDatagramSlab Slab { get; } = new();

        internal int Count => Volatile.Read(ref _tail) - Volatile.Read(ref _head);

        /// <summary>
        /// Takes one of the connection's slots without waiting. Returns false when the queue is closed or at its cap;
        /// the caller drops the datagram rather than parking the shared listener on a waiter.
        /// </summary>
        internal bool TryReserve()
        {
            while (true)
            {
                if (Volatile.Read(ref _closedFlag) != 0)
                {
                    Interlocked.Increment(ref _dropped);
                    return false;
                }

                int current = Volatile.Read(ref _reserved);
                if (current >= Capacity)
                {
                    Interlocked.Increment(ref _dropped);
                    return false;
                }

                if (Interlocked.CompareExchange(ref _reserved, current + 1, current) == current)
                {
                    return true;
                }
            }
        }

        /// <summary>Test hook. Datagrams dropped because the queue was at capacity.</summary>
        internal int DroppedForTest => Volatile.Read(ref _dropped);

        /// <summary>Queues a datagram whose slot the caller already reserved, and starts a drain if none is running.</summary>
        internal void Post(byte[] datagram, int length)
        {
            if (Volatile.Read(ref _closedFlag) != 0)
            {
                Interlocked.Decrement(ref _reserved);
                Slab.Return(datagram);
                return;
            }

            int tail = _tail;
            _ring[tail & (Capacity - 1)] = new Queued(datagram, length);
            Volatile.Write(ref _tail, tail + 1);

            int depth = (tail + 1) - Volatile.Read(ref _head);
            // A drain is already taking items, or this starts one. Either way the datagram is recorded on the queue's
            // signal after it is published, so a drain parked on an empty queue for the next datagram of a burst wakes
            // at once instead of sitting out its window.
            bool start = Interlocked.CompareExchange(ref _running, 1, 0) == 0;
            bool useReactor = false;
            if (start)
            {
                // A drain that starts with a backlog, or on a connection that already proved heavy, runs on the reactor.
                // A drain that starts on a single datagram stays on the thread pool and hands off later only if the
                // queue grows past the threshold or the drain processes past the byte-volume threshold.
                useReactor = Volatile.Read(ref _preferReactor) != 0
                    || depth > ReactorQueueThreshold
                    || Session?.PreferReceiveReactor == true;
                Volatile.Write(ref _drainOnReactor, useReactor ? 1 : 0);
                Volatile.Write(ref _reactorHandoffRequested, 0);
                Volatile.Write(ref _drainBytes, 0);
            }
            else if (depth > ReactorQueueThreshold)
            {
                Volatile.Write(ref _reactorHandoffRequested, 1);
            }

            _signal.Set();
            if (!start)
            {
                return;
            }

            if (QuicPathCounters.Enabled)
            {
                QuicPathCounters.QueueSchedule();
            }

            if (useReactor)
            {
                WakeDrainThread();
            }
            else
            {
                ThreadPool.UnsafeQueueUserWorkItem(Work, preferLocal: true);
            }
        }

        /// <summary>True while the current drain runs on the dedicated receive reactor thread.</summary>
        internal bool DrainOnReactor => Volatile.Read(ref _drainOnReactor) != 0;

        /// <summary>Marks this connection as preferring the receive reactor for its drains.</summary>
        internal void PreferReactor() => Volatile.Write(ref _preferReactor, 1);

        /// <summary>Test hook. True once this connection has preferred the receive reactor.</summary>
        internal bool PrefersReactorForTest => Volatile.Read(ref _preferReactor) != 0;

        /// <summary>Counts the incoming bytes of the current drain and marks the connection as preferring the reactor past the threshold.</summary>
        internal void NoteDrainBytes(int bytes)
        {
            if (Interlocked.Add(ref _drainBytes, bytes) > ReactorDrainBytesThreshold)
            {
                PreferReactor();
            }
        }

        /// <summary>
        /// Hands a running thread-pool drain to the dedicated receive reactor once its queue has grown past
        /// <see cref="ReactorQueueThreshold"/> or the drain has processed past <see cref="ReactorDrainBytesThreshold"/>.
        /// The drain slot stays claimed, so the reactor continues the same drain.
        /// </summary>
        internal bool TryHandoffToReactor()
        {
            if (Volatile.Read(ref _drainOnReactor) != 0)
            {
                return false;
            }

            if (Volatile.Read(ref _reactorHandoffRequested) == 0 && Volatile.Read(ref _preferReactor) == 0)
            {
                return false;
            }

            Volatile.Write(ref _reactorHandoffRequested, 0);
            Volatile.Write(ref _drainOnReactor, 1);
            return true;
        }

        // Signals the shared receive reactor pool that this queue has a drain to run. The pool is a small fixed set of
        // threads shared by every connection, so a sustained upload does not start a dedicated thread per connection.
        internal bool WakeDrainThread()
        {
            if (Volatile.Read(ref _closedFlag) != 0)
            {
                return false;
            }

            if (Interlocked.Exchange(ref _drainWakeSignaled, 1) == 0)
            {
                Reactor.EnqueueItem(this);
            }

            return true;
        }

        /// <summary>
        /// Runs this queue's drain on a shared receive reactor thread. Only one reactor thread owns the queue at a time;
        /// a wake that arrives while the drain runs is observed before the claim is released.
        /// </summary>
        internal void RunReactorDrain()
        {
            if (Interlocked.CompareExchange(ref _reactorClaimed, 1, 0) != 0)
            {
                return;
            }

            try
            {
                while (true)
                {
                    if (Interlocked.Exchange(ref _drainWakeSignaled, 0) == 0)
                    {
                        return;
                    }

                    if (Volatile.Read(ref _closedFlag) != 0)
                    {
                        StopDrain(this);
                        return;
                    }

                    Volatile.Write(ref _drainThreadId, ThreadFacts.ManagedThreadId);
                    Interlocked.Increment(ref _drainRuns);
                    try
                    {
                        if (DrainQueue(this))
                        {
                            // The drain handed itself back to the reactor; run it again.
                            Interlocked.Exchange(ref _drainWakeSignaled, 1);
                        }
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        HandleDrainException(this, exception);
                        return;
                    }
                }
            }
            finally
            {
                Volatile.Write(ref _reactorClaimed, 0);
                if (Volatile.Read(ref _drainWakeSignaled) != 0 && Volatile.Read(ref _closedFlag) == 0)
                {
                    Reactor.EnqueueItem(this);
                }
            }
        }

        /// <summary>Test hook. How many times the receive reactor woke and ran a drain.</summary>
        internal int DrainRunsForTest => Volatile.Read(ref _drainRuns);

        /// <summary>Test hook. The managed id of the receive reactor thread, or 0 before it starts.</summary>
        internal int DrainThreadIdForTest => Volatile.Read(ref _drainThreadId);

        /// <summary>Signals the receive reactor to continue a drain that was deferred behind a flush.</summary>
        internal bool ResumeDrain() => WakeDrainThread();

        /// <summary>
        /// Takes up to <paramref name="max"/> datagrams under one gate acquisition, in FIFO order. An empty queue does not end
        /// the drain: <see cref="Stop"/> does, under the same gate.
        /// </summary>
        internal int TakeBatch(byte[][] batch, int[] lengths, int max)
        {
            int head = _head;
            int tail = Volatile.Read(ref _tail);
            int taken = 0;
            while (taken < max && head != tail)
            {
                Queued item = _ring[head & (Capacity - 1)];
                batch[taken] = item.Buffer!;
                lengths[taken] = item.Length;
                head++;
                taken++;
            }

            if (taken > 0)
            {
                Volatile.Write(ref _head, head);
            }

            return taken;
        }

        /// <summary>The signal a drain parks on between two batches of a burst.</summary>
        internal QuicDatagramSignal Signal => _signal;

        /// <summary>Ends the drain if the queue is empty, atomically with respect to <see cref="Post"/>. A datagram that arrived while
        /// the last pass was running keeps the drain alive, so a queue never has two drains at once.</summary>
        internal bool Stop()
        {
            if (Volatile.Read(ref _head) != Volatile.Read(ref _tail))
            {
                return false;
            }

            return ReleaseDrain();
        }

        /// <summary>
        /// Ends the drain if the queue is empty, running the deferred-bulk and pending-delivery finish work while the
        /// drain still owns the queue's scratch. Returns true when the drain ended; false when a datagram posted during
        /// the release was reclaimed so the same drain continues.
        /// </summary>
        internal bool TryEndDrain()
        {
            if (Volatile.Read(ref _head) != Volatile.Read(ref _tail))
            {
                return false;
            }

            try
            {
                FinishBulk(this, force: true);
                DeliverPending(this);
            }
            catch
            {
                // A faulting finish must not leave the drain slot claimed.
                Interlocked.Exchange(ref _running, 0);
                throw;
            }

            return ReleaseDrain();
        }

        // Releases the drain slot. Returns true when the drain ended, false when a datagram posted during the release
        // was reclaimed so the same drain continues.
        private bool ReleaseDrain()
        {
            if (Interlocked.CompareExchange(ref _running, 0, 1) != 1)
            {
                return true;
            }

            // A producer that enqueued and observed _running == 1 before the exchange did not start a drain. Re-check
            // the ring and reclaim the drain if no producer has already started a new one.
            if (Volatile.Read(ref _head) != Volatile.Read(ref _tail)
                && Interlocked.CompareExchange(ref _running, 1, 0) == 0)
            {
                return false;
            }

            return true;
        }

        /// <summary>Gives <paramref name="count"/> slots back under one gate acquisition.</summary>
        internal void ReleaseBatch(int count)
        {
            if (count <= 0)
            {
                return;
            }

            Interlocked.Add(ref _reserved, -count);
        }

        internal void Close()
        {
            Volatile.Write(ref _closedFlag, 1);

            // A drain parked for the next datagram of a burst has to observe the close now, not when its budget ends.
            _signal.Close();

            // With no drain active, no consumer can be touching the ring, so return the queued buffers here. An active
            // drain observes the close and returns the remaining buffers as it drains.
            if (Volatile.Read(ref _running) == 0)
            {
                int head = _head;
                int tail = Volatile.Read(ref _tail);
                while (head != tail)
                {
                    int slot = head & (Capacity - 1);
                    Queued item = _ring[slot];
                    _ring[slot] = default;
                    Slab.Return(item.Buffer!);
                    head++;
                }

                Volatile.Write(ref _head, head);
            }
        }

        /// <summary>One queued datagram: a pooled buffer and the bytes of it that are the datagram.</summary>
        internal readonly struct Queued(byte[] buffer, int length)
        {
            internal byte[]? Buffer { get; } = buffer;

            internal int Length { get; } = length;
        }

        private sealed class DrainItem(ShortHeaderQueue queue) : IThreadPoolWorkItem
        {
            void IThreadPoolWorkItem.Execute()
            {
                try
                {
                    if (DrainQueue(queue))
                    {
                        if (!queue.WakeDrainThread())
                        {
                            StopDrain(queue);
                        }
                    }
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    HandleDrainException(queue, exception);
                }
            }
        }

        internal ManagedQuicListener Owner { get; set; } = null!;

        /// <summary>Test hook. The next <see cref="DrainQueue"/> throws this exception.</summary>
        internal Exception? NextDrainExceptionForTest { get; set; }

        /// <summary>Test hook. The next <see cref="StopDrain"/> throws this exception.</summary>
        internal Exception? NextStopDrainExceptionForTest { get; set; }

        internal bool IsClosed => Volatile.Read(ref _closedFlag) != 0;

        internal void WakeDrainForTest() => Interlocked.Exchange(ref _drainWakeSignaled, 1);

        internal void ExecutePoolDrainForTest() => ((IThreadPoolWorkItem)new DrainItem(this)).Execute();

        internal QuicConnectionSession Session { get; set; } = null!;

        /// <summary>The reactor that drains this queue. A sharded listener gives each connection its shard's reactor.</summary>
        internal ReactorPoolBase<ShortHeaderQueue> Reactor { get; set; } = ReceiveReactorPool.Shared;
    }

    private sealed class CallbackTransport : IUdpPacketTransport
    {
        private readonly Func<ReadOnlyMemory<byte>, IPEndPoint, CancellationToken, ValueTask> _send;

        internal CallbackTransport(IPEndPoint local, Func<ReadOnlyMemory<byte>, IPEndPoint, CancellationToken, ValueTask> send, int maximumDatagramSize)
        {
            LocalEndpoint = local;
            _send = send;
            MaximumDatagramSize = maximumDatagramSize;
        }

        public IPEndPoint LocalEndpoint { get; }

        public int MaximumDatagramSize { get; }

        public bool DatagramPending => false;

        public async ValueTask<int> SendAsync(ReadOnlyMemory<byte> datagram, IPEndPoint destination, CancellationToken cancellationToken)
        {
            if (datagram.Length > MaximumDatagramSize)
            {
                throw new ArgumentOutOfRangeException(nameof(datagram));
            }

            await _send(datagram, destination, cancellationToken).ConfigureAwait(false);
            return datagram.Length;
        }

        public async ValueTask<int> SendBatchAsync(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint destination, CancellationToken cancellationToken)
        {
            int bytes = 0;
            for (int i = 0; i < datagrams.Length; i++)
            {
                bytes += await SendAsync(datagrams.Span[i], destination, cancellationToken).ConfigureAwait(false);
            }

            return bytes;
        }

        public ValueTask<UdpReceived> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("An injected listener does not read a socket.");

        public void Dispose()
        {
        }
    }
}

/// <summary>
/// A bounded, thread-safe pool of short-header datagram buffers owned by one connection's queue.
/// Buffers are grouped into four power-of-two size classes (2 KiB, 4 KiB, 16 KiB, 64 KiB) so a
/// typical ~1.2 KiB QUIC datagram does not pin a 64 KiB slot. Every buffer is SOH (at most 65,536 B, no LOH).
/// A rent from an empty class and a return to a full class fall back to <see cref="ArrayPool{T}.Shared"/>.
/// The smallest class holds 256 ordinary datagrams, because every ordinary packet uses it and a smaller
/// class sends each burst above it through the shared pool, which refills by allocating. The larger classes
/// keep at most <see cref="MaxPerLargeClass"/> each, so one connection cannot hold tens of megabytes.
/// </summary>
internal sealed class ShortHeaderDatagramSlab
{
    // The 2 KiB class: 512 KiB at most. Half the receive-queue capacity, still four times the previous 64.
    internal const int MaxSmall = 256;

    // Each of the 4, 16 and 64 KiB classes: 5.25 MiB at most for the three together.
    internal const int MaxPerLargeClass = 64;

    // Power-of-two class sizes, all <= 65,536 B (SOH). ArrayPool<byte>.Shared returns the smallest
    // power-of-two bucket >= the request, so a buffer's Length maps back to its class unambiguously.
    private static readonly int[] ClassSizes = [2048, 4096, 16384, 65536];

    private readonly Lock _gate = new();

    private readonly byte[][][] _stacks = new byte[ClassSizes.Length][][];

    private readonly int[] _counts = new int[ClassSizes.Length];

    internal ShortHeaderDatagramSlab()
    {
        for (int i = 0; i < _stacks.Length; i++)
        {
            _stacks[i] = new byte[i == 0 ? MaxSmall : MaxPerLargeClass][];
        }
    }

    /// <summary>Total buffers currently held by the slab across all classes.</summary>
    internal int PooledCount
    {
        get
        {
            lock (_gate)
            {
                int total = 0;
                for (int i = 0; i < _counts.Length; i++)
                {
                    total += _counts[i];
                }

                return total;
            }
        }
    }

    /// <summary>Returns a buffer of at least <paramref name="length"/> bytes, reusing a pooled slot when one is free.</summary>
    internal byte[] Rent(int length)
    {
        int cls = ClassOf(length);
        if (cls < 0)
        {
            return ArrayPool<byte>.Shared.Rent(length);
        }

        lock (_gate)
        {
            int count = _counts[cls];
            if (count > 0)
            {
                count--;
                byte[] buffer = _stacks[cls][count];
                _stacks[cls][count] = null!;
                _counts[cls] = count;
                return buffer;
            }
        }

        return ArrayPool<byte>.Shared.Rent(ClassSizes[cls]);
    }

    /// <summary>Returns a buffer to the slab, or to <see cref="ArrayPool{T}.Shared"/> when its class is full.</summary>
    internal void Return(byte[] buffer)
    {
        int cls = ClassOf(buffer.Length);
        if (cls < 0 || buffer.Length < ClassSizes[cls])
        {
            ArrayPool<byte>.Shared.Return(buffer);
            return;
        }

        lock (_gate)
        {
            int count = _counts[cls];
            if (count < _stacks[cls].Length)
            {
                _stacks[cls][count] = buffer;
                _counts[cls] = count + 1;
                return;
            }
        }

        ArrayPool<byte>.Shared.Return(buffer);
    }

    private static int ClassOf(int length)
    {
        if (length <= ClassSizes[0])
        {
            return 0;
        }

        if (length <= ClassSizes[1])
        {
            return 1;
        }

        if (length <= ClassSizes[2])
        {
            return 2;
        }

        if (length <= ClassSizes[3])
        {
            return 3;
        }

        return -1;
    }
}
