#pragma warning disable CA1416 // QuicException is the BCL error type. This library does not start the platform QUIC stack.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Net;
using System.Net.Quic;
using System.Net.Sockets;
using System.Net.Security;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Tls;

namespace Titanium.Quic;

/// <summary>One connection, its socket sends, and the single wait that drives loss and idle.</summary>
internal sealed class QuicConnectionSession : IDisposable
{
    internal const int ConnectionIdLength = 8;

    private readonly object _gate = new();

    // Stream list and id map only. Never held across the core or AEAD, and never acquired while _gate is waited on
    // from the opposite order: callers take _gate first when they need both.
    private readonly System.Threading.Lock _streamsLock = new();

    // Serializes handing received bytes to stream objects. Not the connection gate, and never held across AEAD.
    private readonly System.Threading.Lock _dispatchLock = new();

    private readonly QuicConnectionCore _core;

    private readonly IUdpPacketTransport _transport;

    // Shipping one-thread listeners bind UdpSocketTransport. Caching the sealed type keeps per-packet send and
    // queued-receive off the interface dispatch stub. Other transports stay on the interface.
    private readonly UdpSocketTransport? _udpTransport;

    private readonly IoUringUdpTransport? _uringTransport;

    private readonly bool _ownsTransport;

    private QuicSessionTestFaults? _faults;

    private readonly CancellationTokenSource _stop = new();

    private readonly TaskCompletionSource<bool> _handshake = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly List<ManagedQuicStream> _streams = [];

    // The same streams by id, so a wake for one stream finds it without a scan of every stream the connection carries.
    private readonly Dictionary<ulong, ManagedQuicStream> _streamsById = [];

    private readonly Queue<ulong> _pendingPeer = new();

    private readonly PeerStreamWait _peerWait = new();

    // Streams whose writer is parked because unsent bytes reached the pause mark. Resumed after the gate drops.
    private readonly List<ManagedQuicStream> _sendPauses = [];

    private int _sendPauseCount;

    private bool _forcePauseOnce;

    private bool _holdSendResume;

    private readonly CancellationTokenRegistration _peerStopRegistration;

    private CancellationToken _peerStickyToken;

    private CancellationTokenRegistration _peerStickyReg;

    private int _peerStickyAdopts;

    private bool _peerArmedStop;

    private Task? _loop;

    private bool _disposed;

    private volatile bool _transportStopped;

    // One send is in flight. A multiplexed writer does not take _gate to join it: the actor state is Idle, Scheduled,
    // Running, or RunningMore. A writer that arrives during a send only moves Running to RunningMore and returns. The
    // pass after the send packs every stream, acknowledgement, and stream-count update that queued while the datagram
    // was leaving. Two concurrent Pump calls, or a wakeup that is dropped on the way back to Idle, would lose a flight.
    private const int ActorIdle = 0;

    private const int ActorScheduled = 1;

    private const int ActorRunning = 2;

    private const int ActorRunningMore = 3;

    private int _actorState;

    private TaskCompletionSource<bool>? _flushIdle;

    // The send reactor: a small fixed pool of threads shared by every connection runs the actor turns and posted
    // flushes instead of one dedicated thread per connection. _sendWakeSignaled coalesces repeated wakes into one
    // pool enqueue; _sendClaimed serializes the pool so two threads never drain the same session at once.
    private int _sendWakeSignaled;

    private int _sendClaimed;

    private int _reactorThreadId;

    private int _reactorRuns;

    // Client bidirectional opens claim the next id (0, 4, 8, …) with one compare-exchange. The limit is the peer's
    // MAX_STREAMS, published under _gate whenever it rises. The flow creates the stream entry on the first write.
    private int _clientFastBidi;

    private long _fastNextBidi;

    private long _fastBidiLimit;

    private int _alive = 1;

    private int _disposedFlag;

    // The core's next deadline, published as UtcTicks under the gate every time the core can move it (0 means none). The receive
    // loop reads this instead of taking the gate for a timer it almost never fires, and it is written every time that loop
    // finishes a batch, so a deadline armed by a send is visible before the loop waits again.
    private long _nextTimeoutTicks;

    // Optional observer told the published next-timeout deadline (UTC ticks, 0 for none) whenever it changes. The
    // listener uses it to keep an O(1) lower bound on the earliest deadline across its connections.
    private Action<long>? _nextTimeoutObserver;

    // Optional observer run once when the session is disposed. The listener uses it to drop the connection from its
    // tracking map immediately instead of waiting for a timeout tick that may never come.
    private Action? _disposedObserver;

    // Client receive loop only. A server session is covered by the listener timer.
    private QuicDeadlineWake? _wake;

    // The one-thread loop that owns this connection, or null on today's path. Other threads post; they never send.
    // The concrete type keeps the per-flush owner check off a cast from object.
    private ManagedQuicListener.OneThreadLoop? _oneThreadLoop;

    private int _pendingHello;

    private int _peerAbortEpoch;

    private bool _receiveBatchHeld;

    // 1 while the core is holding the 1-RTT acknowledgement. ReleaseAcknowledgement reads this without the gate.
    private int _ackHeld;

    // Count of peer streams waiting to be accepted. FlushPeerAccept skips the gate when this is zero.
    private int _pendingPeerCount;

    // 1 while a no-wait flush is already posted to the owning loop. Extra writers coalesce onto that one flag.
    private int _loopFlushPending;

    // Snapshot of HasPendingTransmit, published under the gate whenever the core can stage or retire a packet.
    // The owning loop reads this after a flush so NotePendingSend does not take the gate a second time.
    private int _pendingTransmit;

    // Bumped under the gate whenever send backlog can move. GetStreamSendBacklog reuses the last locked read
    // while this generation is unchanged, so a slow writer does not take the gate on every high-water check.
    private int _sendEpoch;

    private int _cachedSendEpoch;

    private ulong _cachedBacklogStream;

    private int _cachedUnsent;

    private int _cachedPending;

    // Count of writers parked in WaitForStreamSendRoom. NotifyStreamSendRoom skips the gate when this is zero.
    private int _sendRoomWaitCount;

    // Count of writers this session has parked on its owning loop. NoteSendProgress skips the pause map when this is zero.
    private int _loopPausedWriters;

    /// <summary>True while the owning loop still holds a paused writer for this session.</summary>
    internal bool HasLoopPausedWriters => Volatile.Read(ref _loopPausedWriters) != 0;

    internal void NoteLoopPausedWriter(int delta)
    {
        int next = Interlocked.Add(ref _loopPausedWriters, delta);
        if (next < 0)
        {
            Interlocked.Exchange(ref _loopPausedWriters, 0);
        }
    }

    /// <summary>The one-thread loop that owns this session, or null.</summary>
    internal object? OneThreadLoop => OwnedLoop;

    private ManagedQuicListener.OneThreadLoop? OwnedLoop => Volatile.Read(ref _oneThreadLoop);

    /// <summary>True when the core still has a packet staged.</summary>
    internal bool HasPendingTransmit
    {
        get
        {
            lock (_gate)
            {
                return !_disposed && _core.HasPendingTransmit();
            }
        }
    }

    /// <summary>Last published pending-transmit snapshot. Read without the gate after a loop flush.</summary>
    internal bool HasPendingTransmitFast =>
        Volatile.Read(ref _disposedFlag) == 0 && Volatile.Read(ref _pendingTransmit) != 0;

    /// <summary>Test hook. When true, <see cref="HasPendingTransmitForTest"/> reports no staged packet.</summary>
    internal bool HidePendingTransmitForTest;

    /// <summary>Test hook. Same as <see cref="HasPendingTransmit"/> unless a test hides the staged packet.</summary>
    internal bool HasPendingTransmitForTest => !HidePendingTransmitForTest && HasPendingTransmit;

    internal void AttachOneThreadLoop(ManagedQuicListener.OneThreadLoop loop) => Volatile.Write(ref _oneThreadLoop, loop);

    /// <summary>Marks a coalesced no-wait flush. Returns true when this caller is the one that must wake the loop.</summary>
    internal bool TryMarkLoopFlushPending() => Interlocked.CompareExchange(ref _loopFlushPending, 1, 0) == 0;

    private int _loopDirty;

    /// <summary>Marks this session dirty for the owning loop's end-of-turn flush. Returns true once.</summary>
    internal bool TryMarkLoopDirty() => Interlocked.CompareExchange(ref _loopDirty, 1, 0) == 0;

    /// <summary>Clears the dirty flag so a later write can mark the session again.</summary>
    internal void ClearLoopDirty() => Volatile.Write(ref _loopDirty, 0);

    /// <summary>Clears the coalesced flush flag so a later writer can post again.</summary>
    internal void ClearLoopFlushPending() => Volatile.Write(ref _loopFlushPending, 0);

    /// <summary>True when a no-wait flush is waiting for the owning loop.</summary>
    internal bool LoopFlushPending => Volatile.Read(ref _loopFlushPending) != 0;

    /// <summary>Test hook. The next loop flush on this session returns this task so an incomplete send can be observed.</summary>
    internal Task? IncompleteFlushForTest;

    private int _loopFlushCalls;
    private int _lastFlushTurn;

    /// <summary>Test hook. How many loop flushes this session was asked to perform.</summary>
    internal int LoopFlushCountForTest => Volatile.Read(ref _loopFlushCalls);

    /// <summary>Test hook. The turn of the owning loop that last flushed this session.</summary>
    internal int LastFlushTurnForTest => Volatile.Read(ref _lastFlushTurn);

    /// <summary>Runs a flush on the owning loop. The caller is that loop.</summary>
    internal Task FlushOnLoop()
    {
        if (OwnedLoop is { } loop)
        {
            Volatile.Write(ref _lastFlushTurn, loop.TurnCountForTest);
        }

        // The turn queued every ready stream. Packing happens here, once, so HEADERS, DATA, FIN, and a
        // piggybacked acknowledgement share packets up to the path datagram.
        _core.HoldStaging = false;
        Interlocked.Increment(ref _loopFlushCalls);
        Task? pending = Interlocked.Exchange(ref IncompleteFlushForTest, null);
        return pending ?? StartFlush(wait: true).AsTask();
    }

    private bool IsOwnedLoopCurrent()
    {
        if (OwnedLoop is not { } loop)
        {
            return true;
        }

        return loop.IsCurrent;
    }

    // Mixed mode: a writer that is not the owning loop posts the send. The inline send of an owned
    // connection runs only on that loop, including after a request was handed off.
    private bool TryDeferFlushToLoop(bool wait, out ValueTask posted)
    {
        posted = default;
        if (OwnedLoop is not { } loop)
        {
            return false;
        }

        if (loop.IsCurrent)
        {
            return false;
        }

        Interlocked.Increment(ref _offLoopFlushPosts);
        posted = loop.PostFlush(this, wait);
        return true;
    }

    private int _offLoopFlushPosts;

    // A loop-owned session never wakes the shared send reactor. The owning loop marks it dirty for the end of
    // its turn; another thread posts a coalesced flush to the owning loop instead.
    private bool TryRouteToOwnedLoop()
    {
        if (TryDeferFlushToLoop(wait: false, out _))
        {
            return true;
        }

        if (OwnedLoop is not { } loop)
        {
            return false;
        }

        loop.MarkDirty(this);
        return true;
    }

    // On the owning loop, a turn stages every write and acknowledgement and sends once at the end.
    private bool TryDeferSendToTurnEnd()
    {
        if (OwnedLoop is not { } loop)
        {
            return false;
        }

        if (!loop.IsCurrent || !loop.DeferSends)
        {
            return false;
        }

        loop.MarkDirty(this);
        return true;
    }

    /// <summary>True while this session's owning loop is inside a turn that flushes once at the end.</summary>
    private bool LoopDefersStaging =>
        OwnedLoop is { } loop && loop.IsCurrent && loop.DeferSends;

    // Writes and inbound frames queue during the turn. The flush at the end of the same epoll_wait packs them.
    private void NoteLoopStagingHold() => _core.HoldStaging = LoopDefersStaging;

    /// <summary>Test hook. How many flushes were posted to the loop from another thread.</summary>
    internal int OffLoopFlushPostsForTest => Volatile.Read(ref _offLoopFlushPosts);

    // Reads detached by the client wake that is running, woken after the gate drops. Only the client receive loop uses this
    // one, and it is the only thread that runs a wake, so no second caller can be inside it.
    private readonly List<ManagedQuicStream.ReadOp> _directWakes = new(8);

    // The listener's copy of the same scratch. A listener notifies from more than one socket thread, so this list is taken
    // with the same exchange the stream list uses, and a caller that finds it busy rents its own.
    private List<ManagedQuicStream.ReadOp>? _wakeDirect;

    // The slab the listener's wake path hands to a parked read, reused across datagrams so the pool is not touched per read.
    private byte[]? _listenerSpare;

    // Client connections pack concurrent request streams in one actor turn. A server connection leaves this off, so an
    // inbound response still sends on the writer that produced it.
    private int _coalesceWrites;

    // Bidirectional streams only. A control stream is unidirectional and must not by itself turn a single request into a
    // queued turn. One request (the bulk cell, concurrency 1) stays inline. Two or more share one turn.
    private int _activeBidi;

    // Intrusive stack of streams with bytes, a FIN, or a large write the actor has not copied yet. Treiber push, reversed
    // on drain. The flag on the stream stops a second push while the first is still queued.
    private ManagedQuicStream? _dirtyHead;

    // Write completions captured under _gate. Taken before the gate drops and run as one pool item, so SetResult never
    // runs while the gate is held. Dispose and abort still complete inline and do not touch this list.
    private readonly List<WriteSignal> _writeSignals = new(4);

    internal QuicConnectionSession(QuicConnectionCore core, IUdpPacketTransport transport, IPEndPoint local, IPEndPoint remote, bool ownsTransport)
    {
        _core = core;
        _transport = transport;
        _udpTransport = transport as UdpSocketTransport;
        _uringTransport = transport as IoUringUdpTransport;
        LocalEndPoint = local;
        RemoteEndPoint = remote;
        _ownsTransport = ownsTransport;
        if (IPAddress.IsLoopback(local.Address) || IPAddress.IsLoopback(remote.Address))
        {
            // The unprobed QUIC path stays at 1200 bytes. Loopback can carry an inner QUIC packet
            // (at least 1200, often ~1472) inside one DATAGRAM frame, which needs room for the outer header.
            const int loopbackDatagramPacket = 2048;
            _core.UseDatagramPacketBudget(Math.Min(transport.MaximumDatagramSize, loopbackDatagramPacket));
        }

        _peerStopRegistration = _stop.Token.UnsafeRegister(static state => ((QuicConnectionSession)state!).OnPeerConnectionStop(), this);
    }

    internal IPEndPoint LocalEndPoint { get; }

    internal IPEndPoint RemoteEndPoint { get; private set; }

    /// <summary>The receive buffer this connection's socket holds, in bytes, or zero for a session that reads no socket.</summary>
    internal int ReceiveBufferBytes => _transport.ReceiveBufferBytes;

    internal int SendBufferBytes => _transport.SendBufferBytes;

    internal Task Handshake => _handshake.Task;

    internal int PathMtu
    {
        get
        {
            lock (_gate)
            {
                return _core.PathMtu;
            }
        }
    }

    /// <summary>Test hook. Stages a path-MTU probe and posts the flush that sends it.</summary>
    internal void RestartPathMtuProbeForTest()
    {
        lock (_gate)
        {
            _core.ReportTunnelMaximum(1476);
            _ = _core.RestartPathMtuProbeForTest();
            PublishNextTimeoutLocked();
        }

        RequestFlush();
    }

    internal bool AcknowledgesEveryFourthInOrderPacket
    {
        get
        {
            lock (_gate)
            {
                return _core.AcknowledgeEveryFourthInOrderPacket;
            }
        }
    }

    internal void ConfigureAcknowledgementExperiment(bool requested, bool fingerprintProfileConfigured)
    {
        lock (_gate)
        {
            _core.ConfigureAcknowledgementExperiment(requested, fingerprintProfileConfigured);
        }
    }

    internal bool IsClosed
    {
        get
        {
            lock (_gate)
            {
                return _core.IsClosed;
            }
        }
    }

    internal bool IsClosing => Volatile.Read(ref _faults)?.ForceClosing == true || _disposed || IsClosed || _stop.IsCancellationRequested;

    /// <summary>Test hook. Treats this session as closing without disposing it.</summary>
    internal bool ForceClosingForTest
    {
        get => Volatile.Read(ref _faults)?.ForceClosing ?? false;
        set => Faults.ForceClosing = value;
    }

    internal bool IdleTimedOut
    {
        get
        {
            lock (_gate)
            {
                return _core.IdleTimedOut;
            }
        }
    }

    /// <summary>
    /// True once the connection is closed, read without the gate. A read that has seen nothing notified to its stream parks
    /// only when this is false: a connection that died before the stream was opened moves no generation, so parking on it
    /// would wait for a Notify that never comes. Every path that closes the core clears <see cref="_alive"/> under the gate, so
    /// a stale true here is followed by a pull that reports the close.
    /// </summary>
    internal bool FastClosed => Volatile.Read(ref _alive) == 0;

    /// <summary>Test hook. The gate that every operation on this session takes.</summary>
    internal object GateForTest => _gate;

    /// <summary>Describes the connection close state for test diagnostics.</summary>
    internal string CloseDiagnostics()
    {
        lock (_gate)
        {
            Exception? fault = Volatile.Read(ref _lastFault);
            return "closed=" + _core.IsClosed
                + " error=0x" + _core.CloseError.ToString("x", System.Globalization.CultureInfo.InvariantCulture)
                + " statelessReset=" + _core.ClosedByStatelessReset
                + " detail=" + _core.HandshakeCloseDetail()
                + " fault=" + (fault is null ? "none" : fault.GetType().Name + ":" + fault.Message);
        }
    }

    internal void StartClientLoop()
    {
        Volatile.Write(ref _coalesceWrites, 1);
        Volatile.Write(ref _clientFastBidi, 1);
        _loop = RunClientAsync(_stop.Token);
        long ticks = Volatile.Read(ref _nextTimeoutTicks);
        if (ticks != 0 && Volatile.Read(ref _disposedFlag) == 0)
        {
            EnsureWake().Note(ticks);
        }
    }

    internal bool CoalesceWrites => Volatile.Read(ref _coalesceWrites) != 0;

    internal int ActiveBidirectionalStreams => Volatile.Read(ref _activeBidi);

    internal int InlineFlushes { get; private set; }

    internal int QueuedFlushes { get; private set; }

    // 1 while a receive-loop flush is waiting for a pool thread. The receive thread must not send:
    // a full socket buffer blocks until the peer's acknowledgement is read, and only this loop can read it.
    private int _flushPosted;

    private Exception? _lastFault;

    // Test hook: counts the pool items RequestFlush actually queued.
    private int _flushPosts;

    // Set when a large response write is queued, so the receive drain for this connection's acknowledgements runs on
    // the shared receive reactor instead of queueing a thread-pool work item per acknowledgement burst.
    private int _preferReceiveReactor;

    // Test hook: counts actor turns a posted flush ran on its own pool item instead of queueing a second one.
    private int _actorInlineRuns;

    internal int FlushPostsForTest => Volatile.Read(ref _flushPosts);

    internal bool PreferReceiveReactor => Volatile.Read(ref _preferReceiveReactor) != 0;

    /// <summary>Test hook. The next drain prefers the receive reactor.</summary>
    internal void PreferReceiveReactorForTest() => Volatile.Write(ref _preferReceiveReactor, 1);

    /// <summary>Test hook. The next 1-RTT ACK carries a delay near 2^62.</summary>
    internal void ForceHugeAckDelayForTest() => _core.ForceAckDelayUnitsForTest = (1UL << 62) - 1;

    internal ulong PeerAckDelayExponent => _core.PeerAckDelayExponent;

    internal int ActorInlineRunsForTest => Volatile.Read(ref _actorInlineRuns);

    // 1 while the client loop is inside a receive wait that has no deadline, 2 while that wait has a deadline, otherwise 0.
    private int _receiveWaitForTest;

    internal int ReceiveWaitForTest => Volatile.Read(ref _receiveWaitForTest);

    /// <summary>Test hook. Runs the timer wake callback on the caller's thread.</summary>
    internal void WakeDueForTest(DateTimeOffset now) => OnWakeDue(now);

    /// <summary>Packs concurrent bidirectional writes into one actor turn.</summary>
    internal void EnableCoalescedWrites() => Volatile.Write(ref _coalesceWrites, 1);

    /// <summary>Test hook. Turns on multiplexed write coalescing without starting the receive loop.</summary>
    internal void EnableCoalesceForTest() => EnableCoalescedWrites();

    /// <summary>Test hook. Runs the posted-flush body on the caller's thread.</summary>
    internal void PostedFlushForTest() => PostedFlush();

    /// <summary>Test hook. Runs <paramref name="action"/> while this session holds the send gate.</summary>
    internal void RunWithGate(Action action)
    {
        lock (_gate)
        {
            action();
        }
    }

    internal void SetRemote(IPEndPoint remote) => RemoteEndPoint = remote;

    // The path of a datagram is this session's local and remote end points, which do not change between datagrams, so it is built once
    // for a remote end point instead of once per datagram (two address arrays each). A new remote (SetRemote) is a new reference and
    // builds a new path. The end points are not changed in place anywhere in the stack. A reader on another thread sees the old memo or
    // the new one, each complete, because the memo is one immutable object behind one reference.
    private PathMemo? _pathMemo;

    internal PathInfo CurrentPath()
    {
        IPEndPoint remote = RemoteEndPoint;
        PathMemo? memo = _pathMemo;
        if (memo is null || !ReferenceEquals(memo.Remote, remote))
        {
            memo = new PathMemo(remote, PathOf(LocalEndPoint, remote));
            _pathMemo = memo;
        }

        return memo.Path;
    }

    private sealed class PathMemo(IPEndPoint remote, PathInfo path)
    {
        internal IPEndPoint Remote { get; } = remote;

        internal PathInfo Path { get; } = path;
    }

    /// <summary>The same answer as <see cref="IsDisposed" />, read without the gate.</summary>
    internal bool DisposedFast => Volatile.Read(ref _disposedFlag) != 0;

    /// <summary>True once the owner disposed this session. A listener drops such a session instead of driving it.</summary>
    internal bool IsDisposed
    {
        get
        {
            lock (_gate)
            {
                return _disposed;
            }
        }
    }

    /// <summary>
    /// Test hook. A datagram for this session waits on this gate before it is handled. A test uses this to make one
    /// connection's datagram take a long time, so it can prove the listener reads the next datagram meanwhile, or to
    /// keep a peer from answering so a loss probe has to leave on its own.
    /// </summary>
    internal SemaphoreSlim? HoldForTest
    {
        get => Volatile.Read(ref _faults)?.Hold;
        set => Faults.Hold = value;
    }

    /// <summary>Test hook. The next <see cref="Handle"/> throws, so a listener test can fault one connection.</summary>
    internal bool FaultNextHandleForTest
    {
        get => Volatile.Read(ref _faults)?.FaultNextHandle ?? false;
        set => Faults.FaultNextHandle = value;
    }

    /// <summary>Test hook. The next <see cref="Handle"/> throws this exception.</summary>
    internal Exception? NextHandleExceptionForTest
    {
        get => Volatile.Read(ref _faults)?.NextHandleException;
        set => Faults.NextHandleException = value;
    }

    /// <summary>Test hook. The next <see cref="Timeout(DateTimeOffset, out bool, out bool)"/> throws.</summary>
    internal bool FaultNextTimeoutForTest
    {
        get => Volatile.Read(ref _faults)?.FaultNextTimeout ?? false;
        set => Faults.FaultNextTimeout = value;
    }

    /// <summary>Test hook. The next <see cref="Timeout(DateTimeOffset, out bool, out bool)"/> throws this exception.</summary>
    internal Exception? NextTimeoutExceptionForTest
    {
        get => Volatile.Read(ref _faults)?.NextTimeoutException;
        set => Faults.NextTimeoutException = value;
    }

    /// <summary>Test hook. The next <see cref="ReleaseAcknowledgement"/> throws.</summary>
    internal bool FaultNextReleaseForTest
    {
        get => Volatile.Read(ref _faults)?.FaultNextRelease ?? false;
        set => Faults.FaultNextRelease = value;
    }

    /// <summary>Test hook. The next <see cref="ReleaseAcknowledgement"/> throws this exception.</summary>
    internal Exception? NextReleaseExceptionForTest
    {
        get => Volatile.Read(ref _faults)?.NextReleaseException;
        set => Faults.NextReleaseException = value;
    }

    /// <summary>Test hook. The next <see cref="StartFlush"/> throws.</summary>
    internal bool FaultNextFlushForTest
    {
        get => Volatile.Read(ref _faults)?.FaultNextFlush ?? false;
        set => Faults.FaultNextFlush = value;
    }

    /// <summary>Test hook. The next <see cref="PostedFlush"/> throws this exception.</summary>
    internal Exception? NextPostedFlushExceptionForTest
    {
        get => Volatile.Read(ref _faults)?.NextPostedFlushException;
        set => Faults.NextPostedFlushException = value;
    }

    /// <summary>Test hook. The next <see cref="Close"/> throws.</summary>
    internal bool FaultNextCloseForTest
    {
        get => Volatile.Read(ref _faults)?.FaultNextClose ?? false;
        set => Faults.FaultNextClose = value;
    }

    private QuicSessionTestFaults Faults
    {
        get
        {
            QuicSessionTestFaults? faults = Volatile.Read(ref _faults);
            if (faults is not null)
            {
                return faults;
            }

            var created = new QuicSessionTestFaults();
            return Interlocked.CompareExchange(ref _faults, created, null) ?? created;
        }
    }

    private sealed class QuicSessionTestFaults
    {
        internal SemaphoreSlim? Hold;

        internal bool FaultNextHandle;

        internal Exception? NextHandleException;

        internal bool FaultNextTimeout;

        internal Exception? NextTimeoutException;

        internal bool FaultNextRelease;

        internal Exception? NextReleaseException;

        internal bool FaultNextFlush;

        internal Exception? NextPostedFlushException;

        internal bool FaultNextClose;

        internal bool ForceClosing;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void Handle(ReadOnlySpan<byte> datagram, in PathInfo path, DateTimeOffset now, bool holdAcknowledgement = false, int knownCidLength = 0)
    {
        if (Volatile.Read(ref _faults) is { } faults)
        {
            // Test hook: a stalled worker. See HoldForTest.
            faults.Hold?.Wait(TimeSpan.FromSeconds(30), _stop.Token);
            if (faults.NextHandleException is { } handleError)
            {
                faults.NextHandleException = null;
                throw handleError;
            }

            if (faults.FaultNextHandle)
            {
                faults.FaultNextHandle = false;
                throw new InvalidOperationException("injected handle fault");
            }
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (holdAcknowledgement)
            {
                HoldAckLocked();
            }

            NoteLoopStagingHold();
            AcceptLocked(datagram, path, now, knownCidLength);

            // A listener drives this path one datagram at a time, and a send here can arm a loss deadline.
            PublishNextTimeoutLocked();
        }

        // Accept is flushed once at the end of the drain pass, after inbound delivery and the
        // acknowledgement. Flushing here would start request work in the middle of a datagram batch.
        ResumeSendPauses();
    }

    /// <summary>Takes the connection gate once for a run of datagrams that share one clock sample.</summary>
    internal void BeginReceiveBatch(DateTimeOffset now)
    {
        Monitor.Enter(_gate);
        _receiveBatchHeld = true;
        if (_disposed)
        {
            return;
        }

        HoldAckLocked();
        NoteLoopStagingHold();
        _core.BeginReceiveBatch();
        _ = now;
    }

    /// <summary>Accepts one datagram while <see cref="BeginReceiveBatch"/> holds the gate.</summary>
    internal void HandleReceiveBatchDatagram(ReadOnlySpan<byte> datagram, in PathInfo path, DateTimeOffset now, int knownCidLength)
    {
        if (!_receiveBatchHeld || _disposed)
        {
            return;
        }

        if (Volatile.Read(ref _faults) is { } faults)
        {
            faults.Hold?.Wait(TimeSpan.FromSeconds(30), _stop.Token);
            if (faults.NextHandleException is { } handleError)
            {
                faults.NextHandleException = null;
                throw handleError;
            }

            if (faults.FaultNextHandle)
            {
                faults.FaultNextHandle = false;
                throw new InvalidOperationException("injected handle fault");
            }
        }

        AcceptLocked(datagram, path, now, knownCidLength);
    }

    /// <summary>Releases the acknowledgement, publishes the deadline, and drops the gate taken by <see cref="BeginReceiveBatch"/>.</summary>
    internal void EndReceiveBatch()
    {
        if (!_receiveBatchHeld)
        {
            return;
        }

        try
        {
            if (!_disposed)
            {
                _core.EndReceiveBatch();
                ReleaseAckLocked();
                PublishNextTimeoutLocked();
            }
        }
        finally
        {
            _receiveBatchHeld = false;
            Monitor.Exit(_gate);
            ResumeSendPauses();
        }
    }

    // The caller holds _gate.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void AcceptLocked(ReadOnlySpan<byte> datagram, in PathInfo path, DateTimeOffset now, int knownCidLength = 0)
    {
        CatchUpCoreBidi();
        _core.HandleDatagram(now, datagram, path, knownCidLength);
        ObserveHandshake();
        PublishPeerStreams();
        NoteVolatilePeerStateLocked();
        ReleaseStreamCreditWaitersIfRaised();
        if (!_pathProbeDone)
        {
            AdvancePathMtu();
        }
    }

    private void NoteVolatilePeerStateLocked()
    {
        Volatile.Write(ref _pendingHello, _core.PendingHello ? 1 : 0);
        if (_core.TakePeerAbortNoted())
        {
            Interlocked.Increment(ref _peerAbortEpoch);
        }
    }

    /// <summary>
    /// Handles one client wake: the datagram that completed the receive, then up to <paramref name="queued"/> datagrams already
    /// drained behind it, and then the flush that this connection owes for them. One acquisition of the connection gate covers
    /// the whole pass: the batch, the acknowledgement release, the reader handoff, the drain, and the deadline.
    /// </summary>
    /// <remarks>
    /// A stream whose reader is parked on a small destination is served here: its bytes are copied out of the ring, its window
    /// is extended, and its read is detached, all inside this one acquisition. Once the gate drops, that reader resumes on
    /// memory it already owns and never takes the connection gate for the rest of the frame. A read that is not parked, or
    /// that asked for a slab or more, goes on the notify list and pulls under the gate as before. The readers are woken before
    /// the send, so they make progress on other cores while the socket call runs.
    /// </remarks>
    /// <param name="first">The datagram that completed the receive.</param>
    /// <param name="queued">How many more datagrams behind it are already drained.</param>
    /// <param name="path">The path the datagrams arrived on.</param>
    /// <param name="now">The time the wake was observed.</param>
    /// <param name="wakes">Filled with the streams to notify after the gate is dropped.</param>
    /// <param name="spare">A slab reused across wakes for the handoff, so the pool is touched once per connection, not once per read.</param>
    /// <returns>What is left of the flush this wake started, which is already complete when there was nothing to send.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal ValueTask HandleClientWake(
        ReadOnlySpan<byte> first,
        int queued,
        in PathInfo path,
        DateTimeOffset now,
        List<ManagedQuicStream> wakes,
        ref byte[]? spare)
    {
        wakes.Clear();
        _directWakes.Clear();
        ClientWakeWork work = default;
        WriteSignal[]? writeSignals = null;
        try
        {
            try
            {
                lock (_gate)
                {
                    try
                    {
                        work.ClosedEarly = !AcceptClientWakeLocked(first, queued, in path, now, wakes, ref spare, ref work);
                    }
                    finally
                    {
                        writeSignals = TakeWriteSignalsLocked();
                    }
                }
            }
            finally
            {
                // Completions leave the gate before the send. Bulk reads already own their bytes, so they finish here
                // and are not woken. Write results share one pool item.
                DispatchWriteSignals(writeSignals);
                ResumeSendPauses();
                if (work.BulkDone is not null)
                {
                    CompleteBulk(work.BulkDone, work.BulkExtended);
                }
            }
        }
        catch (Exception error)
        {
            if (work.Inline)
            {
                ReturnDrainBuffers(work.Buffer, work.Slices!, 0);
                FailFlush(work.FlightHeld, error);
            }

            throw;
        }

        if (work.ClosedEarly)
        {
            FlushPeerAccept(resumeInline: true);
            return default;
        }

        // The gate ends before any reader runs, and the readers run before the send so they do not queue behind it. The
        // handed-off readers go first: they already own their bytes, so they resume without taking any lock at all.
        if (_directWakes.Count > 0)
        {
            for (int i = 0; i < _directWakes.Count; i++)
            {
                _directWakes[i].Wake();
            }

            _directWakes.Clear();
        }

        if (wakes.Count > 0)
        {
            DispatchInbound(wakes);
        }

        // Accept resumes on this thread only after the connection lock is released, and after the
        // datagram's stream bytes are visible to the reader.
        FlushPeerAccept();

        if (!work.Inline)
        {
            // Accept resumes after inbound delivery and after this pass has started the acknowledgement flush.
            FlushPeerAccept(resumeInline: true);
            return work.Idle is null ? default : new ValueTask(work.Idle.Task);
        }

        if (work.Count == 0)
        {
            // The turn was taken for a flush that had nothing left to send. FinishFlush hands it back, and hands it on to a
            // queued turn when work arrived while it was being given up.
            ReturnDrainBuffers(work.Buffer, work.Slices!, 0);
            FinishFlush(work.FlightHeld);
            FlushPeerAccept(resumeInline: true);
            return default;
        }

        ValueTask send = SendPump(work.Slices!, work.Buffer, work.Count, work.More, work.FlightHeld, wait: true);
        FlushPeerAccept(resumeInline: true);
        return send;
    }

    private record struct ClientWakeWork
    {
        internal ReadOnlyMemory<byte>[]? Slices;
        internal byte[]? Buffer;
        internal bool FlightHeld;
        internal int Count;
        internal bool More;
        internal bool Inline;
        internal TaskCompletionSource<bool>? Idle;
        internal bool BulkExtended;
        internal List<BulkDone>? BulkDone;
        internal bool ClosedEarly;
    }

    private bool AcceptClientWakeLocked(
        ReadOnlySpan<byte> first,
        int queued,
        in PathInfo path,
        DateTimeOffset now,
        List<ManagedQuicStream> wakes,
        ref byte[]? spare,
        ref ClientWakeWork work)
    {
        if (_disposed)
        {
            return false;
        }

        AcceptQueuedLocked(first, queued, in path, now);
        if (_disposed)
        {
            return false;
        }

        if (_core.IsClosed)
        {
            // Every parked read has to observe the close, and none of them may take the gate to learn it.
            Volatile.Write(ref _alive, 0);
            MarkAllClosedLocked(_directWakes);
        }
        else
        {
            CollectClientWakesLocked(wakes, ref spare, ref work);
        }

        ArmClientFlushLocked(ref work);
        PublishNextTimeoutLocked();
        return true;
    }

    private void AcceptQueuedLocked(ReadOnlySpan<byte> first, int queued, in PathInfo path, DateTimeOffset now)
    {
        HoldAckLocked();
        try
        {
            AcceptLocked(first, in path, now);
            for (int i = 0; i < queued; i++)
            {
                AcceptLocked(QueuedDatagramTransport(i), in path, now);
            }
        }
        finally
        {
            if (!_disposed)
            {
                ReleaseAckLocked();
            }
        }
    }

    private void CollectClientWakesLocked(List<ManagedQuicStream> wakes, ref byte[]? spare, ref ClientWakeWork work)
    {
        _clientWakeIds.Clear();
        _core.DrainReadable(_clientWakeIds);
        lock (_streamsLock)
        {
            for (int i = 0; i < _clientWakeIds.Count; i++)
            {
                if (!_streamsById.TryGetValue(_clientWakeIds[i], out ManagedQuicStream? stream))
                {
                    continue;
                }

                if (TakeClientStreamLocked(stream, ref spare, ref work))
                {
                    continue;
                }

                wakes.Add(stream);
            }
        }
    }

    private bool TakeClientStreamLocked(ManagedQuicStream stream, ref byte[]? spare, ref ClientWakeWork work)
    {
        if (stream.MayTakePrePulledRead && TryPrePullLocked(stream, ref spare, _directWakes))
        {
            return true;
        }

        if (!stream.MayTakeBulkHandoff
            || !stream.TryBulkHandoff(out ManagedQuicStream.ReadOp? handed, out int handedCount, out bool grew))
        {
            return false;
        }

        if (grew)
        {
            work.BulkExtended = true;
        }

        if (handed is not null)
        {
            work.BulkDone ??= new List<BulkDone>(1);
            work.BulkDone.Add(new BulkDone(handed, handedCount));
        }

        return true;
    }

    private void ArmClientFlushLocked(ref ClientWakeWork work)
    {
        // The flush this wake owes, taken here so the loop does not drop the gate and take it again two instructions
        // later against the readers this pass just detached. Nothing queued means nothing is taken at all.
        if (!HasDirty && !HasPendingTransmitFast && !_core.HasPendingTransmit())
        {
            return;
        }

        int state = Volatile.Read(ref _actorState);
        if (state == ActorRunning)
        {
            Interlocked.CompareExchange(ref _actorState, ActorRunningMore, ActorRunning);
            state = Volatile.Read(ref _actorState);
        }

        if (state == ActorIdle && Interlocked.CompareExchange(ref _actorState, ActorRunning, ActorIdle) == ActorIdle)
        {
            work.Inline = true;
            ReadOnlyMemory<byte>[] slices = RentSlices();
            work.Slices = slices;
            work.Count = DrainHeld(ref work.Buffer, slices, out bool more, ref work.FlightHeld);
            work.More = more;
            return;
        }

        if (state == ActorIdle)
        {
            state = Volatile.Read(ref _actorState);
        }

        if (!work.Inline)
        {
            if (state == ActorRunning)
            {
                Interlocked.CompareExchange(ref _actorState, ActorRunningMore, ActorRunning);
            }

            // A turn is already in flight. Join the wait it completes, exactly as a waiting flush would.
            _flushIdle ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            work.Idle = _flushIdle;
        }
    }

    private bool TryPrePullLocked(ManagedQuicStream stream, ref byte[]? spare, List<ManagedQuicStream.ReadOp> direct)
    {
        ulong streamId = (ulong)stream.Id;
        if (!stream.TryPrePull(_core, streamId, ref spare, out bool consumed, out ManagedQuicStream.ReadOp? woken, out long newOffset, out bool countPositive))
        {
            return false;
        }

        if (consumed)
        {
            spare = null;
        }

        if (countPositive)
        {
            // Advance offset and window credit for BOTH parked and unparked pre-pulls so MAX_DATA / MAX_STREAM_DATA frames
            // stay strictly synchronized with the bytes removed from the core ring and ride out in the flush that follows.
            stream.AdvanceReadOffset(newOffset);
            if (_core.TryExtendReadWindow(streamId, newOffset, out ulong streamLimit, out ulong connectionLimit))
            {
                _core.GrantStreamCredit(streamId, streamLimit, connectionLimit);
            }
        }

        if (woken is not null)
        {
            direct.Add(woken);
            if (QuicPathCounters.Enabled)
            {
                QuicPathCounters.ReaderNotify();
            }
        }

        return true;
    }

    // The caller holds _gate. Detaches in every parked read so it can observe the close without taking the gate.
    private void MarkAllClosedLocked(List<ManagedQuicStream.ReadOp> wakes)
    {
        lock (_streamsLock)
        {
            for (int i = 0; i < _streams.Count; i++)
            {
                _streams[i].MarkConnectionClosed(wakes);
            }
        }
    }

    // The search for a larger datagram starts when the handshake is done and runs on the acknowledgements that come back, one probe at a time. The
    // transport names the largest size it may try (zero for none), so a path that cannot take more than the base size is never probed.
    private int _pathProbeLimit = -1;

    private bool _pathProbeCapped;

    private bool _pathProbeDone;

    /// <summary>
    /// Starts the path-MTU search as soon as the handshake is confirmed. Waiting for a byte count on the connection made the
    /// first probe land after a 64 KiB response had already left at 1200 bytes, so a short or medium connection never saw a
    /// larger datagram at all. RFC 8899 still governs the fallback: a lost probe puts the path back at the 1200-byte base.
    /// </summary>
    private void AdvancePathMtu()
    {
        if (_pathProbeLimit < 0)
        {
            _pathProbeLimit = PathProbeLimitTransport();
        }

        if (_pathProbeLimit == 0 || _core.IsClosed)
        {
            _pathProbeDone = true;
            return;
        }

        // A probe needs 1-RTT keys on both sides, which is what confirmation means. Probing on handshake completion alone
        // spends a datagram before the client has the server's Finished.
        if (!_core.HandshakeConfirmed)
        {
            return;
        }

        if (!_pathProbeCapped)
        {
            _core.ReportTunnelMaximum(_pathProbeLimit);
            _pathProbeCapped = true;
        }

        if (_core.PathMtuProbeInFlight)
        {
            return;
        }

        if (_core.PathMtuSearchFinished)
        {
            _pathProbeDone = true;
            return;
        }

        _core.SendPathMtuProbe();
    }

    /// <summary>Ends the hold that <see cref="Handle"/> started. The packets taken since the last acknowledgement are acknowledged once.</summary>
    internal int ApplicationUnacked
    {
        get
        {
            lock (_gate)
            {
                return _disposed ? 0 : _core.ApplicationUnacked;
            }
        }
    }

    /// <summary>True once after <c>MAX_DATA</c> was sealed, so the listener does not defer that datagram.</summary>
    internal bool TakeFlowCreditPending()
    {
        lock (_gate)
        {
            return !_disposed && _core.TakeFlowCreditPending();
        }
    }

    /// <summary>True once after an upload passed the prompt budget, so the listener does not defer that acknowledgement.</summary>
    internal bool TakeUploadFlowActive()
    {
        lock (_gate)
        {
            return !_disposed && _core.TakeUploadFlowActive();
        }
    }

    /// <summary>True once after an acknowledgement opened another send flight, so the listener sends it in this turn.</summary>
    internal bool TakeSendRoomOpened()
    {
        lock (_gate)
        {
            return !_disposed && _core.TakeSendRoomOpened();
        }
    }

    internal int StreamSendPending(ulong streamId)
    {
        lock (_gate)
        {
            return _disposed ? 0 : _core.StreamSendPending(streamId);
        }
    }

    internal int StreamSendUnsent(ulong streamId)
    {
        lock (_gate)
        {
            return _disposed ? 0 : _core.StreamSendUnsent(streamId);
        }
    }

    /// <summary>Returns unsent and pending stream send bytes under one gate acquisition.</summary>
    internal void GetStreamSendBacklog(ulong streamId, out int unsent, out int pending)
    {
        int epoch = Volatile.Read(ref _sendEpoch);
        if (epoch == Volatile.Read(ref _cachedSendEpoch)
            && streamId == _cachedBacklogStream
            && Volatile.Read(ref _disposedFlag) == 0)
        {
            unsent = _cachedUnsent;
            pending = _cachedPending;
            if (epoch == Volatile.Read(ref _sendEpoch))
            {
                return;
            }
        }

        lock (_gate)
        {
            if (_disposed)
            {
                unsent = 0;
                pending = 0;
                return;
            }

            _core.GetStreamSendBacklog(streamId, out unsent, out pending);
            _cachedBacklogStream = streamId;
            _cachedUnsent = unsent;
            _cachedPending = pending;
            Volatile.Write(ref _cachedSendEpoch, Volatile.Read(ref _sendEpoch));
        }
    }

    /// <summary>Returns owned send buffers after the peer acknowledges them. The owning loop calls this once a turn.</summary>
    internal void CollectAcknowledgedSends()
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                _core.CollectAcknowledgedSends();
                BumpSendEpochLocked();
            }
        }
    }

    /// <summary>
    /// One gate for the owning loop after a receive batch: release the acknowledgement, reclaim acknowledged send
    /// buffers, and collect readable streams. Readers are published after the gate drops, same as <see cref="NotifyStreams(List{ManagedQuicStream}, bool)"/>.
    /// </summary>
    internal void FinishReceiveOnLoop()
    {
        ThrowIfReleaseFaults();
        NotifyStreams(deferBulk: null, resumeInline: true, finishReceive: true);
    }

    private List<(ulong StreamId, TaskCompletionSource<bool> Wait)>? _sendRoomWaits;

    internal ValueTask WaitForStreamSendRoom(ulong streamId)
    {
        lock (_gate)
        {
            if (_disposed || _core.StreamSendPending(streamId) <= 0)
            {
                return default;
            }

            var wait = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _sendRoomWaits ??= [];
            _sendRoomWaits.Add((streamId, wait));
            Volatile.Write(ref _sendRoomWaitCount, _sendRoomWaits.Count);
            return new ValueTask(wait.Task);
        }
    }

    internal void NotifyStreamSendRoom()
    {
        if (Volatile.Read(ref _sendRoomWaitCount) == 0)
        {
            return;
        }

        List<TaskCompletionSource<bool>>? done = null;
        lock (_gate)
        {
            if (_sendRoomWaits is null || _sendRoomWaits.Count == 0)
            {
                Volatile.Write(ref _sendRoomWaitCount, 0);
                return;
            }

            for (int i = _sendRoomWaits.Count - 1; i >= 0; i--)
            {
                (ulong streamId, TaskCompletionSource<bool> wait) = _sendRoomWaits[i];
                if (_disposed || _core.StreamSendPending(streamId) <= 0)
                {
                    done ??= [];
                    done.Add(wait);
                    _sendRoomWaits.RemoveAt(i);
                }
            }

            Volatile.Write(ref _sendRoomWaitCount, _sendRoomWaits.Count);
        }

        if (done is null)
        {
            return;
        }

        for (int i = 0; i < done.Count; i++)
        {
            done[i].TrySetResult(true);
        }
    }

    internal void ReleaseAcknowledgement()
    {
        ThrowIfReleaseFaults();
        if (Volatile.Read(ref _ackHeld) == 0)
        {
            return;
        }

        lock (_gate)
        {
            if (!_disposed)
            {
                ReleaseAckLocked();
            }
        }
    }

    private void ThrowIfReleaseFaults()
    {
        if (Volatile.Read(ref _faults) is { } faults)
        {
            if (faults.NextReleaseException is { } releaseFault)
            {
                faults.NextReleaseException = null;
                faults.FaultNextRelease = false;
                throw releaseFault;
            }

            if (faults.FaultNextRelease)
            {
                faults.FaultNextRelease = false;
                throw new InvalidOperationException("injected release fault");
            }
        }
    }

    // The caller holds _gate.
    private void HoldAckLocked()
    {
        _core.HoldAcknowledgement();
        Volatile.Write(ref _ackHeld, 1);
    }

    // The caller holds _gate.
    private void ReleaseAckLocked()
    {
        _core.ReleaseAcknowledgement();
        Volatile.Write(ref _ackHeld, 0);
    }

    // The caller holds _gate.
    private void PublishPendingPeerCountLocked()
    {
        Volatile.Write(ref _pendingPeerCount, _pendingPeer.Count);
    }

    internal bool TakePendingHello(out string serverName)
    {
        lock (_gate)
        {
            serverName = _core.PendingServerName;
            bool pending = _core.PendingHello;
            Volatile.Write(ref _pendingHello, pending ? 1 : 0);
            return pending;
        }
    }

    /// <summary>True while the core has a client hello waiting for the certificate callback.</summary>
    internal bool HasPendingHello => Volatile.Read(ref _pendingHello) != 0;

    /// <summary>Generation of peer STOP_SENDING or RESET_STREAM. Readers skip the gate while this is unchanged.</summary>
    internal int PeerAbortEpoch => Volatile.Read(ref _peerAbortEpoch);

    /// <summary>Test hook. Publishes a peer-abort generation after a forced STOP_SENDING.</summary>
    internal void RefreshPeerAbortEpochForTest()
    {
        lock (_gate)
        {
            NoteVolatilePeerStateLocked();
        }
    }

    internal bool EarlyDataAccepted => _core.EarlyDataAccepted;

    internal bool EarlyDataLacksForwardSecrecy => _core.EarlyDataLacksForwardSecrecy;

    internal void ApplyEarlyData(QuicEarlyDataSession session, ReadOnlySpan<byte> payload, bool fingerprintProfile) =>
        session.Apply(_core, payload, fingerprintProfile);

    internal void DisableEarlyData() => _core.DisableEarlyData();

    internal void UseRevocationMode(X509RevocationMode mode)
    {
        lock (_gate)
        {
            _core.UseRevocationMode(mode);
        }
    }

    internal bool CompleteHello(X509Certificate2 certificate, string[]? applicationProtocols = null)
    {
        lock (_gate)
        {
            bool completed = _core.CompleteHello(certificate, applicationProtocols);
            Volatile.Write(ref _pendingHello, _core.PendingHello ? 1 : 0);
            ObserveHandshake();
            // The server flight can arm a loss deadline after the last datagram publish. The receive loop
            // reads the published value, so a deadline that stays only on the core never wakes a silent peer.
            PublishNextTimeoutLocked();
            return completed;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void Timeout(DateTimeOffset now) => Timeout(now, out _, out _);

    /// <summary>
    /// Runs the connection's due timers and reports what the timeout left for the listener to do: a flush when the core
    /// staged a packet, and a reader wake when the connection is closed. A tick with no due deadline, or one that staged
    /// nothing and did not close, reports neither, so an idle connection does not queue a pool item or scan its streams.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void Timeout(DateTimeOffset now, out bool flush, out bool notify)
    {
        flush = false;
        notify = false;
        if (Volatile.Read(ref _faults) is { } faults)
        {
            if (faults.NextTimeoutException is { } timeoutFault)
            {
                faults.NextTimeoutException = null;
                faults.FaultNextTimeout = false;
                throw timeoutFault;
            }

            if (faults.FaultNextTimeout)
            {
                faults.FaultNextTimeout = false;
                throw new InvalidOperationException("injected timeout fault");
            }
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            bool due = _core.NextTimeout() is DateTimeOffset deadline && deadline <= now;
            if (due)
            {
                _core.HandleTimeout(now);
                ObserveHandshake();
                if (_core.IsClosed)
                {
                    // An idle timeout and a stateless reset both land here. The loop's next pass sees the flag and wakes every
                    // parked read through NotifyStreams, which is where a close is published to them without the gate.
                    Volatile.Write(ref _alive, 0);
                    FailPeerWaiter();
                }
            }

            // A connection closed by the application moves the closed flag but wakes nobody; the listener's tick is where
            // parked reads observe the close. An open connection with no due deadline has nothing to flush or notify.
            notify = _core.IsClosed;
            flush = _core.HasPendingTransmit();
            PublishPendingTransmitLocked();
            if (due)
            {
                // Nothing moved the deadline when no timer was due, so the published value is still current.
                PublishNextTimeoutLocked();
            }
        }
    }

    private void TimeoutOrClose(DateTimeOffset now)
    {
        try
        {
            Timeout(now);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            CloseAfterFault(error);
        }
    }

    // The receive loop must keep reading while a send is outstanding. A flush that waits here cannot take the
    // acknowledgement that would finish that send. The listener already posts the send for the same reason.
    private void RequestFlushOrClose()
    {
        try
        {
            RequestFlush();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            CloseAfterFault(error);
        }
    }

    internal DateTimeOffset? NextTimeout()
    {
        lock (_gate)
        {
            return _disposed ? null : _core.NextTimeout();
        }
    }

    /// <summary>
    /// The core's next deadline, read without the gate. The value is published under the gate whenever the core can move it,
    /// including at the end of every client wake and every drain, so a deadline armed by a send is visible before the receive
    /// loop waits again. A stale value costs one pass that finds the timer not due; it never drops a datagram.
    /// </summary>
    internal DateTimeOffset? NextTimeoutFast()
    {
        long ticks = Volatile.Read(ref _nextTimeoutTicks);
        return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
    }

    /// <summary>The published next deadline in UTC ticks, or zero when none is armed. Read without the gate.</summary>
    internal long NextTimeoutTicksFast() => Volatile.Read(ref _nextTimeoutTicks);

    // The caller holds _gate.
    private void PublishPendingTransmitLocked()
    {
        Volatile.Write(ref _pendingTransmit, !_disposed && _core.HasPendingTransmit() ? 1 : 0);
        BumpSendEpochLocked();
    }

    // The caller holds _gate.
    private void BumpSendEpochLocked() => Interlocked.Increment(ref _sendEpoch);

    // The caller holds _gate.
    private void PublishNextTimeoutLocked()
    {
        PublishPendingTransmitLocked();
        DateTimeOffset? due = _disposed ? null : _core.NextTimeout();
        long ticks = due is DateTimeOffset value ? value.UtcTicks : 0;
        if (ticks == Volatile.Read(ref _nextTimeoutTicks))
        {
            return;
        }

        Volatile.Write(ref _nextTimeoutTicks, ticks);
        Volatile.Read(ref _nextTimeoutObserver)?.Invoke(ticks);
        if (ticks != 0 && _loop is not null && Volatile.Read(ref _disposedFlag) == 0)
        {
            EnsureWake().Note(ticks);
        }
    }

    private QuicDeadlineWake EnsureWake()
    {
        QuicDeadlineWake? wake = Volatile.Read(ref _wake);
        if (wake is not null)
        {
            if (Volatile.Read(ref _disposedFlag) != 0)
            {
                wake.Dispose();
                return ClosedWake;
            }

            return wake;
        }

        if (Volatile.Read(ref _disposedFlag) != 0)
        {
            return ClosedWake;
        }

        var created = new QuicDeadlineWake(EarliestWakeTicks, OnWakeDue);
        QuicDeadlineWake? winner = Interlocked.CompareExchange(ref _wake, created, null);
        if (winner is null)
        {
            if (Volatile.Read(ref _disposedFlag) != 0)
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
        long ticks = Volatile.Read(ref _nextTimeoutTicks);
        return ticks == 0 ? long.MaxValue : ticks;
    }

    private void OnWakeDue(DateTimeOffset now)
    {
        // The receive loop may be parked in TakeClientDatagramAsync. Timeout takes the same gate that loop uses, and
        // RequestFlush only posts the send, so this callback can run beside that wait.
        if (Volatile.Read(ref _disposedFlag) != 0)
        {
            return;
        }

        try
        {
            Timeout(now, out bool flush, out bool notify);
            if (flush)
            {
                RequestFlush();
            }

            if (notify)
            {
                NotifyStreams(resumeInline: false);
            }

            FlushPeerAccept(resumeInline: false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The receive loop closes a live connection on the same fault. The timer thread must not end the process.
            CloseAfterFault(exception);
        }
    }

    // The listener attaches an observer so it can keep an O(1) lower bound on the earliest deadline across its
    // connections. Set once before the session is shared, so the read in PublishNextTimeoutLocked sees it.
    internal void SetNextTimeoutObserver(Action<long>? observer) => Volatile.Write(ref _nextTimeoutObserver, observer);

    internal void SetDisposedObserver(Action observer) => Volatile.Write(ref _disposedObserver, observer);

    // Test hook. Sets the published deadline directly so a listener test can drive the cached-minimum logic without a
    // live handshake.
    internal void SetNextTimeoutTicksForTest(long ticks) => Volatile.Write(ref _nextTimeoutTicks, ticks);

    internal void Close(long errorCode)
    {
        if (Volatile.Read(ref _faults) is { } faults && faults.FaultNextClose)
        {
            faults.FaultNextClose = false;
            throw new InvalidOperationException("injected close fault");
        }

        lock (_gate)
        {
            _core.Close(errorCode < 0 ? 0 : (ulong)errorCode);
            Volatile.Write(ref _alive, 0);
            FailPeerWaiter();
            ReleaseStreamCreditWaiters();
            PublishNextTimeoutLocked();
        }

        ResumeSendPauses();
    }

    internal int CopyReceived(int offset, Span<byte> destination)
    {
        lock (_gate)
        {
            byte[] all = _core.ReceivedStream;
            if (offset >= all.Length || destination.IsEmpty)
            {
                return 0;
            }

            int count = Math.Min(destination.Length, all.Length - offset);
            all.AsSpan(offset, count).CopyTo(destination);
            return count;
        }
    }

    internal bool TryOpenLocal(QuicStreamType type, out long id)
    {
        lock (_gate)
        {
            if (AllocateLocal(type == QuicStreamType.Unidirectional, out ulong allocated))
            {
                id = (long)allocated;
                return true;
            }
        }

        id = 0;
        return false;
    }

    /// <summary>
    /// Claims the next client bidirectional id without the connection gate. False when the peer's stream credit is
    /// exhausted or the connection is closed; the caller then waits under the gate.
    /// </summary>
    internal bool TryClaimClientBidirectional(out long id)
    {
        id = 0;
        if (Volatile.Read(ref _clientFastBidi) == 0 || Volatile.Read(ref _alive) == 0 || Volatile.Read(ref _disposedFlag) != 0)
        {
            return false;
        }

        long limit = Volatile.Read(ref _fastBidiLimit);
        while (true)
        {
            long next = Volatile.Read(ref _fastNextBidi);
            if (next >= limit)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _fastNextBidi, next + 1, next) == next)
            {
                _core.CatchUpLocalBidirectional((ulong)(next + 1));
                id = next << 2;
                return true;
            }
        }
    }

    // The caller holds _gate.
    private bool AllocateLocal(bool unidirectional, out ulong id)
    {
        // Client bidirectional ids come from the same counter as the lock-free open. Allocating again through the flow
        // would hand the waiting caller an id the fast path can claim in the same window.
        if (!unidirectional && Volatile.Read(ref _clientFastBidi) != 0)
        {
            if (!TryClaimClientBidirectional(out long claimed))
            {
                id = 0;
                return false;
            }

            CatchUpCoreBidi();
            id = (ulong)claimed;
            return true;
        }

        if (!unidirectional)
        {
            CatchUpCoreBidi();
        }

        return _core.TryAllocateLocal(unidirectional, out id);
    }

    // The caller holds _gate.
    private void CatchUpCoreBidi()
    {
        if (Volatile.Read(ref _clientFastBidi) == 0)
        {
            return;
        }

        _core.CatchUpLocalBidirectional((ulong)Volatile.Read(ref _fastNextBidi));
    }

    // The caller holds _gate.
    private void PublishFastBidiLimit()
    {
        if (_core.IsClosed)
        {
            Volatile.Write(ref _alive, 0);
        }

        if (Volatile.Read(ref _clientFastBidi) == 0)
        {
            return;
        }

        long limit = (long)_core.PeerBidirectionalStreamLimit;
        long seen;
        do
        {
            seen = Volatile.Read(ref _fastBidiLimit);
            if (seen >= limit)
            {
                return;
            }
        }
        while (Interlocked.CompareExchange(ref _fastBidiLimit, limit, seen) != seen);

        ReleaseStreamCreditWaiters();
    }

    /// <summary>
    /// Opens a locally initiated stream, waiting for peer <c>MAX_STREAMS</c> credit when the limit is reached by streams
    /// still open. <see cref="System.Net.Quic.QuicConnection.OpenOutboundStreamAsync"/> waits the same way; throwing instead
    /// ended the pooled origin session and produced reconnect storms at concurrency 64. A closed connection ends the wait
    /// with <see cref="QuicError.ConnectionAborted"/>, and the token cancels it.
    /// </summary>
    internal ValueTask<long> OpenLocalAsync(QuicStreamType type, CancellationToken cancellationToken)
    {
        bool unidirectional = type == QuicStreamType.Unidirectional;
        cancellationToken.ThrowIfCancellationRequested();
        TaskCompletionSource<bool>? waiter = null;
        lock (_gate)
        {
            if (_disposed || _core.IsClosed)
            {
                throw PeerClosed();
            }

            if (AllocateLocal(unidirectional, out ulong allocated))
            {
                return new ValueTask<long>((long)allocated);
            }

            // One waiter per stream kind: the peer's next MAX_STREAMS for that kind is what lets the open retry.
            ref TaskCompletionSource<bool>? slot = ref (unidirectional ? ref _uniCreditWait : ref _bidiCreditWait);
            slot ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            waiter = slot;
        }

        return WaitForCreditAsync(waiter, type, cancellationToken);
    }

    private TaskCompletionSource<bool>? _bidiCreditWait;

    private TaskCompletionSource<bool>? _uniCreditWait;

    private async ValueTask<long> WaitForCreditAsync(
        TaskCompletionSource<bool> waiter, QuicStreamType type, CancellationToken cancellationToken)
    {
        bool unidirectional = type == QuicStreamType.Unidirectional;
        while (true)
        {
            if (cancellationToken.CanBeCanceled)
            {
                await waiter.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await waiter.Task.ConfigureAwait(false);
            }

            lock (_gate)
            {
                if (_disposed || _core.IsClosed)
                {
                    throw PeerClosed();
                }

                if (AllocateLocal(unidirectional, out ulong allocated))
                {
                    return (long)allocated;
                }

                // Another waiter took the credit first, or this waiter is the one whose release cleared the slot. Park on a
                // fresh wait rather than spinning: the next MAX_STREAMS is what wakes it. A different waiter's slot already
                // in place is adopted, so all waiters share the one that will be completed.
                ref TaskCompletionSource<bool>? slot = ref (unidirectional ? ref _uniCreditWait : ref _bidiCreditWait);
                if (slot is null || ReferenceEquals(slot, waiter))
                {
                    slot = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                }

                waiter = slot;
            }
        }
    }

    // A MAX_STREAMS frame arrived (or the connection closed): let the waiters look again. Called under the gate.
    private void ReleaseStreamCreditWaiters()
    {
        TaskCompletionSource<bool>? bidi = _bidiCreditWait;
        TaskCompletionSource<bool>? uni = _uniCreditWait;
        _bidiCreditWait = null;
        _uniCreditWait = null;
        bidi?.TrySetResult(true);
        uni?.TrySetResult(true);
    }

    // Called under the gate right after a datagram. Only a MAX_STREAMS that actually raised a limit wakes the openers.
    private void ReleaseStreamCreditWaitersIfRaised()
    {
        long generation = _core.PeerStreamCreditGeneration;
        PublishFastBidiLimit();
        if (generation != _peerCreditGeneration)
        {
            _peerCreditGeneration = generation;
            ReleaseStreamCreditWaiters();
        }

        if (_core.IsClosed)
        {
            ReleaseStreamCreditWaiters();
        }
    }

    private long _peerCreditGeneration;

    internal bool TryAcceptRemote(QuicStreamType type, out long id)
    {
        lock (_gate)
        {
            if (_core.TryAllocateRemote(type == QuicStreamType.Unidirectional, out ulong allocated))
            {
                id = (long)allocated;
                return true;
            }
        }

        id = 0;
        return false;
    }

    // Caller holds _gate. These do not take it again: a bulk handoff already holds the gate and may hold _readGate.
    internal int CopyDeliveredHeld(ulong streamId, long offset, Span<byte> destination) =>
        _core.CopyDelivered(streamId, offset, destination);

    internal int AvailableDeliveredHeld(ulong streamId, long offset) => _core.AvailableDelivered(streamId, offset);

    internal bool IsStreamReadClosedHeld(ulong streamId, long offset) => _core.IsStreamReadClosed(streamId, offset);

    internal bool TryGetPeerReset(ulong streamId, long offset, out long applicationError)
    {
        lock (_gate)
        {
            return _core.TryGetPeerReset(streamId, offset, out applicationError);
        }
    }

    internal bool TryGetPeerStop(ulong streamId, out long applicationError)
    {
        lock (_gate)
        {
            return _core.TryGetPeerStop(streamId, out applicationError);
        }
    }

    internal bool PeerResetSeen(ulong streamId)
    {
        lock (_gate)
        {
            return !_disposed && _core.PeerResetSeen(streamId);
        }
    }

    // Caller holds _gate.
    internal bool TryGetPeerResetHeld(ulong streamId, long offset, out long applicationError) =>
        _core.TryGetPeerReset(streamId, offset, out applicationError);

    internal bool IsClosedHeld => _disposed || _core.IsClosed;

    internal bool ExtendReadWindowHeld(ulong streamId, long newOffset)
    {
        if (!_core.TryExtendReadWindow(streamId, newOffset, out ulong streamLimit, out ulong connectionLimit))
        {
            return false;
        }

        _core.GrantStreamCredit(streamId, streamLimit, connectionLimit);
        return true;
    }

    // Caller holds _gate.
    internal void CaptureWriteSignal(ManagedQuicStream stream, Exception? error) =>
        _writeSignals.Add(new WriteSignal(stream, error));

    private WriteSignal[]? TakeWriteSignalsLocked()
    {
        int count = _writeSignals.Count;
        if (count == 0)
        {
            return null;
        }

        var batch = new WriteSignal[count];
        for (int i = 0; i < count; i++)
        {
            batch[i] = _writeSignals[i];
        }

        _writeSignals.Clear();
        return batch;
    }

    internal bool WriteShouldPause(ulong streamId, bool resume)
    {
        lock (_gate)
        {
            return !_disposed && !_core.IsClosed && _core.ShouldPauseWrite(streamId, resume);
        }
    }

    internal int StreamUnsentForTest(ulong streamId)
    {
        lock (_gate)
        {
            return _disposed ? 0 : _core.StreamUnsent(streamId);
        }
    }

    internal void SetSendOffsetsForTest(ulong streamId, long framed, long end)
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                _core.SetSendOffsetsForTest(streamId, framed, end);
            }
        }
    }

    internal void SetUnsentForTest(ulong streamId, long unsent)
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                _core.SetUnsentForTest(streamId, unsent);
            }
        }
    }

    internal int ConnectionUnsentForTest
    {
        get
        {
            lock (_gate)
            {
                return _disposed ? 0 : _core.ConnectionUnsent;
            }
        }
    }

    internal QuicConnectionCore CoreForTest => _core;

    internal Action? AfterResumeSendPauseCopyForTest;

    internal void ForcePauseOnceForTest() => Volatile.Write(ref _forcePauseOnce, true);

    /// <summary>Test hook. True while a parked write must stay parked even after unsent bytes drain.</summary>
    internal bool HoldSendResumeForTest => Volatile.Read(ref _holdSendResume);

    /// <summary>Test hook. Holds or releases parked writes. Releasing resumes any writer whose marks already allow it.</summary>
    internal void SetHoldSendResumeWithoutResumeForTest(bool hold) => Volatile.Write(ref _holdSendResume, hold);

    internal void SetHoldSendResumeForTest(bool hold)
    {
        Volatile.Write(ref _holdSendResume, hold);
        if (!hold)
        {
            ResumeSendPauses();
        }
    }

    internal int ConnectionUnsentWalkForTest
    {
        get
        {
            lock (_gate)
            {
                return _disposed ? 0 : _core.ConnectionUnsentWalk;
            }
        }
    }

    internal int SendingStreamCountForTest
    {
        get
        {
            lock (_gate)
            {
                return _disposed ? 0 : _core.SendingStreamCount;
            }
        }
    }

    internal void ArmSendPause(ManagedQuicStream stream)
    {
        lock (_gate)
        {
            if (_disposed || _core.IsClosed)
            {
                return;
            }

            for (int i = 0; i < _sendPauses.Count; i++)
            {
                if (ReferenceEquals(_sendPauses[i], stream))
                {
                    return;
                }
            }

            _sendPauses.Add(stream);
            Volatile.Write(ref _sendPauseCount, _sendPauses.Count);
        }
    }

    internal void DisarmSendPause(ManagedQuicStream stream)
    {
        lock (_gate)
        {
            RemoveSendPauseLocked(stream);
        }
    }

    // Caller holds _gate.
    private void RemoveSendPauseLocked(ManagedQuicStream stream)
    {
        for (int i = 0; i < _sendPauses.Count; i++)
        {
            if (!ReferenceEquals(_sendPauses[i], stream))
            {
                continue;
            }

            int last = _sendPauses.Count - 1;
            _sendPauses[i] = _sendPauses[last];
            _sendPauses.RemoveAt(last);
            Volatile.Write(ref _sendPauseCount, _sendPauses.Count);
            return;
        }
    }

    private readonly struct SendPauseEntry
    {
        internal SendPauseEntry(ManagedQuicStream stream, int generation)
        {
            Stream = stream;
            Generation = generation;
        }

        internal ManagedQuicStream Stream { get; }

        internal int Generation { get; }
    }

    /// <summary>
    /// Wakes writers whose unsent bytes have drained. Completions run after <see cref="_gate"/> is released, and
    /// each wait publishes its continuation asynchronously so the relay never runs under the connection lock.
    /// </summary>
    internal void ResumeSendPauses()
    {
        if (Volatile.Read(ref _sendPauseCount) == 0)
        {
            return;
        }

        ManagedQuicStream? single = null;
        int singleGeneration = 0;
        SendPauseEntry[]? batch = null;
        bool closed;
        lock (_gate)
        {
            int count = _sendPauses.Count;
            if (count == 0)
            {
                return;
            }

            closed = _disposed || _core.IsClosed;
            if (count == 1)
            {
                single = _sendPauses[0];
                singleGeneration = single.PauseGeneration;
            }
            else
            {
                batch = new SendPauseEntry[count];
                for (int i = 0; i < count; i++)
                {
                    ManagedQuicStream stream = _sendPauses[i];
                    batch[i] = new SendPauseEntry(stream, stream.PauseGeneration);
                }
            }

            if (closed)
            {
                _sendPauses.Clear();
                Volatile.Write(ref _sendPauseCount, 0);
            }
        }

        FinishResumeSendPauses(single, singleGeneration, batch, closed);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void FinishResumeSendPauses(
        ManagedQuicStream? single,
        int singleGeneration,
        SendPauseEntry[]? batch,
        bool closed)
    {
        Exception? closedError = closed
            ? new QuicException(QuicError.ConnectionAborted, null, "The connection closed.")
            : null;
        AfterResumeSendPauseCopyForTest?.Invoke();
        if (single is not null)
        {
            CompleteSendPause(single, singleGeneration, closedError);
            return;
        }

        for (int i = 0; i < batch!.Length; i++)
        {
            SendPauseEntry entry = batch[i];
            CompleteSendPause(entry.Stream, entry.Generation, closedError);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CompleteSendPause(ManagedQuicStream stream, int generation, Exception? closedError)
    {
        if (closedError is not null)
        {
            stream.FailSendPause(closedError, generation);
        }
        else
        {
            stream.TryResumeSendPause(generation);
        }
    }

    private static void DispatchWriteSignals(WriteSignal[]? batch)
    {
        if (batch is null)
        {
            return;
        }

        if (QuicPathCounters.Enabled)
        {
            QuicPathCounters.ActorSchedule();
        }

        // Complete the captured writes on the thread that already holds the batch instead of queueing a pool item per burst.
        // Each completion publishes its continuation asynchronously, so no reader code runs on this thread.
        for (int i = 0; i < batch.Length; i++)
        {
            batch[i].Stream.CompleteCapturedWrite(batch[i].Error);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal int CopyDelivered(ulong streamId, long offset, Span<byte> destination)
    {
        lock (_gate)
        {
            return _core.CopyDelivered(streamId, offset, destination);
        }
    }

    /// <summary>
    /// Copies what the stream has delivered at its own receive offset and, when it copied any, extends the flow-control window for the
    /// new offset, all under one acquisition of the connection gate. The stream's receive offset moves inside that same
    /// acquisition, so a handoff on the receive loop that holds the gate can never observe a half-advanced offset.
    /// <paramref name="extended"/> reports whether window credit was staged and needs the caller to flush. When nothing was
    /// delivered, <paramref name="readClosed"/> and <paramref name="closed"/> are what <see cref="IsStreamReadClosed"/> and
    /// <see cref="IsClosed"/> would return, so the parking path does not take the gate again for two booleans.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal int CopyDeliveredAndExtend(
        ManagedQuicStream stream, Span<byte> destination, out bool extended, out bool readClosed, out bool closed)
    {
        extended = false;
        readClosed = false;
        closed = false;
        ulong streamId = (ulong)stream.Id;
        lock (_gate)
        {
            long offset = stream.ReadOffset;
            int count = _core.CopyDelivered(streamId, offset, destination);
            if (count > 0)
            {
                long newOffset = offset + count;
                stream.AdvanceReadOffset(newOffset);
                if (_core.TryExtendReadWindow(streamId, newOffset, out ulong streamLimit, out ulong connectionLimit))
                {
                    // The caller flushes after this returns, outside the gate: the frames queued here ride that drain.
                    _core.GrantStreamCredit(streamId, streamLimit, connectionLimit);
                    extended = true;
                }

                // The FIN rides the last bytes, so the read that takes them already knows the stream ended. Reporting it here
                // saves the end-of-stream read a separate gate acquisition for no bytes at all.
                readClosed = _core.IsStreamReadClosed(streamId, newOffset);
                return count;
            }

            readClosed = _core.IsStreamReadClosed(streamId, offset);
            closed = _disposed || _core.IsClosed;
            return 0;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool IsStreamReadClosed(ulong streamId, long offset)
    {
        lock (_gate)
        {
            return _core.IsStreamReadClosed(streamId, offset);
        }
    }

    internal void FastForwardReceiveForTest(ulong streamId, long offset, ulong ahead)
    {
        lock (_gate)
        {
            _core.FastForwardReceiveForTest(streamId, offset, ahead);
        }
    }

    internal void FastForwardSendForTest(ulong streamId, long offset, ulong ahead)
    {
        lock (_gate)
        {
            _core.FastForwardSendForTest(streamId, offset, ahead);
        }
    }

    internal void Ping()
    {
        lock (_gate)
        {
            _core.SendKeepAlive();
            PublishNextTimeoutLocked();
        }
    }

    internal long PeerMaxDatagramFrameSize
    {
        get
        {
            lock (_gate)
            {
                return (long)_core.PeerMaxDatagramFrameSize;
            }
        }
    }

    internal long LocalMaxDatagramFrameSize
    {
        get
        {
            lock (_gate)
            {
                return (long)_core.LocalMaxDatagramFrameSize;
            }
        }
    }

    internal void SetLocalMaxDatagramFrameSize(ulong size)
    {
        lock (_gate)
        {
            _core.SetLocalMaxDatagramFrameSize(size);
        }
    }

    internal void SetLocalIdleTimeout(ulong milliseconds)
    {
        lock (_gate)
        {
            // ArmIdle leaves the deadline unset while the core clock is still default. The listener applies the
            // timeout from the certificate callback, after datagrams have already set that clock; observe now so a
            // callback that races the first datagram still arms a real deadline.
            _core.ObserveTime(TimeProvider.System.GetUtcNow());
            _core.SetLocalIdleTimeout(milliseconds);
            PublishNextTimeoutLocked();
        }
    }

    internal void SendDatagram(ReadOnlySpan<byte> payload)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            switch (_core.TrySendDatagram(payload))
            {
                case DatagramSendStatus.Sent:
                    PublishNextTimeoutLocked();
                    return;
                case DatagramSendStatus.NotNegotiated:
                    throw new InvalidOperationException("The peer did not enable QUIC datagrams.");
                case DatagramSendStatus.TooLarge:
                    throw new ArgumentOutOfRangeException(nameof(payload), "The datagram does not fit the peer's max_datagram_frame_size or the path MTU.");
                default:
                    throw new QuicException(QuicError.InternalError, null, "QUIC datagrams require a completed handshake.");
            }
        }
    }

    internal async ValueTask<ReadOnlyMemory<byte>> ReceiveDatagramAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            Task wait;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);

                if (_core.TryReceiveDatagram(out byte[] ready))
                {
                    return ready;
                }

                if (_core.IsClosed)
                {
                    throw PeerClosed();
                }

                wait = _core.ArmDatagramWait();
            }

            try
            {
                await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                lock (_gate)
                {
                    _core.DisarmDatagramWait(wait);
                }

                throw;
            }
        }
    }

    internal void Finish(ulong streamId)
    {
        lock (_gate)
        {
            CatchUpCoreBidi();
            NoteLoopStagingHold();
            _core.ObserveTime(TimeProvider.System.GetUtcNow());
            _core.FinishStream(streamId);
            PublishNextTimeoutLocked();
        }
    }

    // Copies at least this large happen before the connection gate is taken. The Linux profile spent
    // more than a quarter of a core inside the gate on concurrent 64 KiB stream writes.
    private const int CopyOutsideLockBytes = 4096;

    // A write at least this large is a streamed response body; its acknowledgements arrive in many small bursts, so
    // the receive drain for this connection runs on the shared receive reactor instead of a thread-pool work item per burst.
    private const int LargeResponseWriteBytes = 16 * 1024;

    private QuicException ConnectionClosedException()
    {
        string why = _core.ClosedByStatelessReset
            ? "a stateless reset"
            : "error 0x" + _core.CloseError.ToString("x", System.Globalization.CultureInfo.InvariantCulture);
        return new QuicException(QuicError.ConnectionAborted, (long)_core.CloseError, "The connection closed with " + why + ".");
    }

    // The caller holds _gate and the core refused the write without back-pressure.
    private void ThrowWriteRefused(ulong streamId)
    {
        if (_core.TryGetPeerStop(streamId, out long peerStop))
        {
            throw ManagedQuicStream.StreamAbortedException(peerStop);
        }

        if (_core.TryGetLocalReset(streamId, out long resetError))
        {
            throw ManagedQuicStream.StreamAbortedException(resetError);
        }

        if (_core.IsClosed)
        {
            throw ConnectionClosedException();
        }

        throw new QuicException(QuicError.InternalError, null, "The stream did not accept the write.");
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void Send(ulong streamId, ReadOnlySpan<byte> data)
    {
        byte[]? owned = null;
        int ownedLength = 0;
        if (data.Length >= CopyOutsideLockBytes)
        {
            owned = _core.Buffers.RentStream(data.Length);
            data.CopyTo(owned);
            ownedLength = data.Length;
        }

        try
        {
            lock (_gate)
            {
                if (_core.IsClosed)
                {
                    throw ConnectionClosedException();
                }

                CatchUpCoreBidi();
                NoteLoopStagingHold();
                _core.ObserveTime(TimeProvider.System.GetUtcNow());
                int queued;
                if (owned is null)
                {
                    queued = _core.SendStream(streamId, data);
                }
                else
                {
                    byte[] taken = owned;
                    owned = null;
                    queued = _core.SendStreamOwned(streamId, taken, 0, ownedLength);
                }

                if (queued != (ownedLength > 0 ? ownedLength : data.Length) && !_core.StreamSendBlocked)
                {
                    ThrowWriteRefused(streamId);
                }

                BumpSendEpochLocked();
            }
        }
        finally
        {
            if (owned is not null)
            {
                _core.Buffers.ReturnStream(owned);
            }
        }
    }

    /// <summary>
    /// Queues a write and, when <paramref name="completeWrites"/> is set, the end of the stream in the same STREAM frame, so
    /// payload and FIN leave in one packet instead of a data packet followed by a zero-length FIN-only packet.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void Send(ulong streamId, ReadOnlySpan<byte> data, bool completeWrites)
    {
        byte[]? owned = null;
        int ownedLength = 0;
        if (data.Length >= CopyOutsideLockBytes)
        {
            owned = _core.Buffers.RentStream(data.Length);
            data.CopyTo(owned);
            ownedLength = data.Length;
        }

        try
        {
            lock (_gate)
            {
                if (_core.IsClosed)
                {
                    throw ConnectionClosedException();
                }

                CatchUpCoreBidi();
                NoteLoopStagingHold();
                _core.ObserveTime(TimeProvider.System.GetUtcNow());
                int queued;
                if (owned is null)
                {
                    queued = _core.SendStream(streamId, data, completeWrites);
                }
                else
                {
                    byte[] taken = owned;
                    owned = null;
                    queued = _core.SendStreamOwned(streamId, taken, 0, ownedLength, completeWrites);
                }

                if (queued != data.Length && !_core.StreamSendBlocked)
                {
                    ThrowWriteRefused(streamId);
                }

                PublishNextTimeoutLocked();
            }
        }
        finally
        {
            if (owned is not null)
            {
                _core.Buffers.ReturnStream(owned);
            }
        }
    }

    /// <summary>
    /// Queues a write and starts the send under one acquisition of the connection gate. A non-coalesced response
    /// otherwise queues under the gate, drops it, and takes it again to start the flush.
    /// <paramref name="writesCompleted"/> and <paramref name="written"/> move only after the bytes are queued, so a
    /// flush that then fails still reports the send side as finished.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool SendAndScheduleFlush(ulong streamId, ReadOnlySpan<byte> data, bool completeWrites, ref bool writesCompleted, ref ulong written)
    {
        return SendAndScheduleFlush(null, streamId, data, completeWrites, ref writesCompleted, ref written);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool SendAndScheduleFlush(ManagedQuicStream stream, ReadOnlySpan<byte> data, bool completeWrites, ref bool writesCompleted, ref ulong written)
    {
        return SendAndScheduleFlush(stream, (ulong)stream.Id, data, completeWrites, ref writesCompleted, ref written);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool SendAndScheduleFlush(ManagedQuicStream? stream, ulong streamId, ReadOnlySpan<byte> data, bool completeWrites, ref bool writesCompleted, ref ulong written)
    {
        OwnedWrite owned = default;
        if (data.Length >= CopyOutsideLockBytes)
        {
            byte[] rented = _core.Buffers.RentStream(data.Length);
            data.CopyTo(rented);
            owned = new OwnedWrite(rented, 0, data.Length, null);
        }

        return SendAndScheduleFlushCore(stream, streamId, data, in owned, completeWrites, ref writesCompleted, ref written);
    }

    /// <summary>An owned write buffer and the callback that receives it once the bytes are acknowledged.</summary>
    internal readonly struct OwnedWrite
    {
        internal readonly byte[] Buffer;
        internal readonly int Offset;
        internal readonly int Length;
        internal readonly Action<byte[]>? ReturnBuffer;

        internal OwnedWrite(byte[] buffer, int offset, int length, Action<byte[]>? returnBuffer)
        {
            Buffer = buffer;
            Offset = offset;
            Length = length;
            ReturnBuffer = returnBuffer;
        }
    }

    /// <summary>
    /// Queues a write whose buffer was filled outside the connection gate and hands that buffer to the stream instead of
    /// copying it. The stream returns the buffer to <see cref="OwnedWrite.ReturnBuffer"/> once the bytes are acknowledged.
    /// Returns false when the write must park; ownership of <see cref="OwnedWrite.Buffer"/> then stays with the caller.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool SendAndScheduleFlushOwned(ManagedQuicStream stream, in OwnedWrite owned, bool completeWrites, ref bool writesCompleted, ref ulong written)
    {
        return SendAndScheduleFlushCore(stream, (ulong)stream.Id, default, in owned, completeWrites, ref writesCompleted, ref written);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool SendAndScheduleFlushCore(ManagedQuicStream? stream, ulong streamId, ReadOnlySpan<byte> data, in OwnedWrite owned, bool completeWrites, ref bool writesCompleted, ref ulong written)
    {
        ExclusiveFlush flush = default;
        WriteSignal[]? writeSignals = null;
        var job = new WriteJob
        {
            Stream = stream,
            StreamId = streamId,
            Owned = owned.Buffer,
            OwnedOffset = owned.Offset,
            OwnedLength = owned.Length,
            CompleteWrites = completeWrites,
            ReturnBuffer = owned.ReturnBuffer,
        };
        int length = job.Owned is not null ? job.OwnedLength : data.Length;
        if (length >= LargeResponseWriteBytes)
        {
            Volatile.Write(ref _preferReceiveReactor, 1);
        }

        bool queued = false;
        try
        {
            try
            {
                lock (_gate)
                {
                    try
                    {
                        queued = QueueWriteLocked(ref job, data, length, ref writesCompleted, ref written, ref flush);
                    }
                    finally
                    {
                        writeSignals = TakeWriteSignalsLocked();
                    }
                }
            }
            finally
            {
                DispatchWriteSignals(writeSignals);
                ResumeSendPauses();
            }
        }
        catch (Exception error)
        {
            if (flush.Inline)
            {
                ReturnDrainBuffers(flush.Buffer, flush.Slices!, 0);
                FailFlush(flush.FlightHeld, error);
            }

            throw;
        }
        finally
        {
            if (job.Owned is not null)
            {
                ReturnOwnedBuffer(job.Owned, job.ReturnBuffer);
            }
        }

        if (!queued)
        {
            return false;
        }

        CompleteInlineFlush(ref flush);
        return true;
    }

    private struct WriteJob
    {
        internal ManagedQuicStream? Stream;
        internal ulong StreamId;
        internal byte[]? Owned;
        internal int OwnedOffset;
        internal int OwnedLength;
        internal bool CompleteWrites;
        internal Action<byte[]>? ReturnBuffer;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool QueueWriteLocked(
        ref WriteJob job,
        ReadOnlySpan<byte> data,
        int length,
        ref bool writesCompleted,
        ref ulong written,
        ref ExclusiveFlush flush)
    {
        if (_core.IsClosed)
        {
            throw ConnectionClosedException();
        }

        job.Stream?.ThrowIfSendClosed();
        if (MustPauseWriteLocked(job.StreamId))
        {
            if (job.ReturnBuffer is not null)
            {
                job.Owned = null;
            }

            return false;
        }

        CatchUpCoreBidi();
        NoteLoopStagingHold();
        _core.ObserveTime(WorkNow());
        int queued = QueueStreamLocked(ref job, data);
        if (queued != length && !_core.StreamSendBlocked)
        {
            ThrowWriteRefused(job.StreamId);
        }

        PublishNextTimeoutLocked();
        PublishPendingTransmitLocked();
        written += (ulong)length;
        if (job.CompleteWrites)
        {
            writesCompleted = true;
        }

        // Bytes may be queued on any thread. The send of a loop-owned connection runs on that loop.
        // During a turn the bytes stay staged until the loop flushes each dirty session once.
        if (IsOwnedLoopCurrent() && !TryDeferSendToTurnEnd())
        {
            TryStartExclusiveTurn(wait: false, ref flush);
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool MustPauseWriteLocked(ulong streamId)
    {
        if (Volatile.Read(ref _forcePauseOnce))
        {
            Volatile.Write(ref _forcePauseOnce, false);
            return true;
        }

        return _core.ShouldPauseWrite(streamId, resume: false);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int QueueStreamLocked(ref WriteJob job, ReadOnlySpan<byte> data)
    {
        byte[]? owned = job.Owned;
        if (owned is null)
        {
            return _core.SendStream(job.StreamId, data, job.CompleteWrites);
        }

        job.Owned = null;
        return _core.SendStreamOwned(job.StreamId, owned, job.OwnedOffset, job.OwnedLength, job.CompleteWrites, job.ReturnBuffer);
    }

    private void ReturnOwnedBuffer(byte[] owned, Action<byte[]>? returnBuffer)
    {
        if (returnBuffer is not null)
        {
            returnBuffer(owned);
        }
        else
        {
            _core.Buffers.ReturnStream(owned);
        }
    }

    private void CompleteInlineFlush(ref ExclusiveFlush flush)
    {
        if (!flush.Inline)
        {
            if (!IsOwnedLoopCurrent())
            {
                ScheduleFlush();
            }

            return;
        }

        ValueTask pending = FinishPump(flush.Slices!, flush.Buffer, flush.Count, flush.More, flush.FlightHeld, wait: false);
        if (pending.IsCompleted)
        {
            pending.GetAwaiter().GetResult();
            return;
        }

        ObserveFlush(pending);
    }

    // A flush with nothing queued returns before any buffer is rented. When a send is already in flight this only sets the
    // request bit, so a concurrent writer does not rent, stage, or wait. Close and the receive loop wait until the actor has
    // sent what was queued for them.
    internal ValueTask FlushAsync()
    {
        if (TryDeferFlushToLoop(wait: true, out ValueTask posted))
        {
            return posted;
        }

        if (TryDeferSendToTurnEnd())
        {
            return default;
        }

        return StartFlush(wait: true);
    }

    // A flush whose wait can be abandoned when the caller's token fires. The actor turn keeps running; only the wait ends.
    internal ValueTask FlushAsync(CancellationToken cancellationToken) =>
        AwaitFlush(FlushAsync(), cancellationToken);

    private static ValueTask AwaitFlush(ValueTask flush, CancellationToken cancellationToken) =>
        flush.IsCompleted || !cancellationToken.CanBeCanceled
            ? flush
            : new ValueTask(flush.AsTask().WaitAsync(cancellationToken));

    /// <summary>
    /// Queues a send without waiting. Bytes are already in the connection send buffer; a synchronous socket send finishes
    /// before this returns, and a send that has to wait is finished by the actor after the caller has moved on.
    /// </summary>
    internal void ScheduleFlush()
    {
        if (TryDeferFlushToLoop(wait: false, out _))
        {
            return;
        }

        if (TryDeferSendToTurnEnd())
        {
            return;
        }

        ScheduleFlush(runActorInline: false);
    }

    private void ScheduleFlush(bool runActorInline)
    {
        if (!runActorInline && TryDeferFlushToLoop(wait: false, out _))
        {
            return;
        }

        if (TryDeferSendToTurnEnd())
        {
            return;
        }

        ValueTask flush = StartFlush(wait: false, runActorInline);
        if (flush.IsCompletedSuccessfully)
        {
            flush.GetAwaiter().GetResult();
            return;
        }

        if (flush.IsCompleted)
        {
            flush.GetAwaiter().GetResult();
            return;
        }

        ObserveFlush(flush);
    }

    /// <summary>
    /// Wakes a send without doing it on the caller. The receive loop uses this so a full socket buffer
    /// cannot stall the thread that has to read the acknowledgement.
    /// </summary>
    internal void RequestFlush()
    {
        if (TryRouteToOwnedLoop())
        {
            return;
        }

        // A turn that is already running or queued drains the new work on its own: the in-flight pump re-checks the
        // actor state after its current send completes, and a queued turn runs the drain. Waking the reactor here
        // would only park it on the gate to set a bit, which is the per-flush semaphore round-trip a slow client
        // pays on every acknowledgement.
        if (TryMarkActorBusy())
        {
            return;
        }

        if (Interlocked.Exchange(ref _flushPosted, 1) != 0)
        {
            return;
        }

        Interlocked.Increment(ref _flushPosts);
        // Signal the send reactor instead of queueing a pool item per receive burst. The reactor runs the flush on its
        // own thread, so the receive loop is never parked on a send.
        SignalReactor();
    }

    // Marks the actor as having more work when a turn is already running or queued. Returns false when the actor is
    // idle and a new turn must be started.
    private bool TryMarkActorBusy()
    {
        int state = Volatile.Read(ref _actorState);
        while (true)
        {
            if (state == ActorRunning)
            {
                if (Interlocked.CompareExchange(ref _actorState, ActorRunningMore, ActorRunning) == ActorRunning)
                {
                    return true;
                }

                state = Volatile.Read(ref _actorState);
                continue;
            }

            if (state == ActorRunningMore || state == ActorScheduled)
            {
                return true;
            }

            return false;
        }
    }

    private void PostedFlush()
    {
        Interlocked.Exchange(ref _flushPosted, 0);
        try
        {
            if (Volatile.Read(ref _faults) is { } faults && faults.NextPostedFlushException is { } injected)
            {
                faults.NextPostedFlushException = null;
                throw injected;
            }

            // This is already a pool item, so an actor turn it would schedule runs here instead of queueing a second
            // item. One posted flush is one pool item, not two.
            ScheduleFlush(runActorInline: true);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // The receive loop queued this send and does not await it. An exception that leaves this pool item
            // takes the process down. A socket send fault is loss recovery's to retry; a disposed or cancelled
            // fault while closing ends quietly; the same fault on an open session closes that connection.
            if (error is SocketException)
            {
                return;
            }

            if (error is OperationCanceledException or ObjectDisposedException && IsClosing)
            {
                return;
            }

            CloseAfterFault(error);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private ValueTask StartFlush(bool wait, bool runActorInline = false)
    {
        if (Volatile.Read(ref _faults) is { } faults && faults.FaultNextFlush)
        {
            faults.FaultNextFlush = false;
            return ValueTask.FromException(new InvalidOperationException("injected flush fault"));
        }

        // A multiplexed client writer must not seal or send, and must not take _gate just to set a bit. The turn is one
        // pool item, and every stream that dirtied itself before that item runs is packed by the same StageReady. A flush
        // that waits (the receive loop, close) still runs the turn on its own thread so an acknowledgement is not parked
        // behind the queue.
        bool multiplex = !wait && CoalesceWrites && ActiveBidirectionalStreams > 1;
        if (multiplex)
        {
            // This thread is already inside the gate. TryEnter would succeed and the matching Exit would
            // drop the outer hold, so queue instead of re-entering the drain.
            if (Monitor.IsEntered(_gate))
            {
                QueuedFlushes++;
                ScheduleActor(runActorInline: false);
                return default;
            }

            if (!TrySampleGateState(out bool idle, out bool dirty))
            {
                QueuedFlushes++;
                ScheduleActor(runActorInline);
                return default;
            }

            // Dirty streams are already staged. An inline drain would seal one datagram per writer.
            // The actor turn packs every stream that lands before it runs.
            if (!idle || dirty)
            {
                if (!idle)
                    QueuedFlushes++;
                ScheduleActor(runActorInline);
                return default;
            }

            InlineFlushes++;
        }

        return StartFlushExclusive(wait);
    }

    private bool TrySampleGateState(out bool idle, out bool dirty)
    {
        if (Monitor.TryEnter(_gate))
        {
            try
            {
                idle = Volatile.Read(ref _actorState) == ActorIdle;
                dirty = HasDirty;
                return true;
            }
            finally
            {
                Monitor.Exit(_gate);
            }
        }

        idle = false;
        dirty = false;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void ScheduleActor(bool runActorInline = false)
    {
        if (Volatile.Read(ref _disposedFlag) != 0)
        {
            return;
        }

        int state = Volatile.Read(ref _actorState);
        while (true)
        {
            if (TryClaimActor(state, runActorInline))
            {
                return;
            }

            state = Volatile.Read(ref _actorState);
        }
    }

    private bool TryClaimActor(int state, bool runActorInline)
    {
        if (state == ActorIdle)
        {
            return TryClaimIdleActor(runActorInline);
        }

        if (state == ActorRunning)
        {
            return Interlocked.CompareExchange(ref _actorState, ActorRunningMore, ActorRunning) == ActorRunning;
        }

        // Scheduled, or already marked to run again. The in-flight turn observes the dirty streams.
        return true;
    }

    private bool TryClaimIdleActor(bool runActorInline)
    {
        if (Interlocked.CompareExchange(ref _actorState, ActorScheduled, ActorIdle) != ActorIdle)
        {
            return false;
        }

        if (QuicPathCounters.Enabled)
        {
            QuicPathCounters.ActorSchedule();
        }

        if (runActorInline)
        {
            Interlocked.Increment(ref _actorInlineRuns);
        }

        // Run the turn on the reactor thread, or signal the reactor from a writer thread, instead of queueing a
        // pool work item per burst.
        if (ThreadFacts.ManagedThreadId == _reactorThreadId)
        {
            ExecuteActor();
        }
        else
        {
            SignalReactor();
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [SkipLocalsInit]
    private ValueTask StartFlushExclusive(bool wait)
    {
        ExclusiveFlush flush = default;
        WriteSignal[]? writeSignals = null;
        try
        {
            try
            {
                lock (_gate)
                {
                    try
                    {
                        if (!TryStartExclusiveTurn(wait, ref flush))
                        {
                            return default;
                        }
                    }
                    finally
                    {
                        writeSignals = TakeWriteSignalsLocked();
                    }
                }
            }
            finally
            {
                DispatchWriteSignals(writeSignals);
                ResumeSendPauses();
            }
        }
        catch (Exception error)
        {
            if (flush.Inline)
            {
                ReturnDrainBuffers(flush.Buffer, flush.Slices!, 0);
                FailFlush(flush.FlightHeld, error);
            }

            throw;
        }

        if (!flush.Inline)
        {
            return new ValueTask(flush.Joined!);
        }

        return FinishPump(flush.Slices!, flush.Buffer, flush.Count, flush.More, flush.FlightHeld, wait);
    }

    private struct ExclusiveFlush
    {
        internal Task? Joined;
        internal ReadOnlyMemory<byte>[]? Slices;
        internal byte[]? Buffer;
        internal bool Inline;
        internal int Count;
        internal bool More;
        internal bool FlightHeld;
    }

    // The caller holds _gate.
    private bool TryStartExclusiveTurn(bool wait, ref ExclusiveFlush flush)
    {
        if (_disposed)
        {
            return false;
        }

        int state = Volatile.Read(ref _actorState);
        // The owning loop is the only sender. An idle actor does not need the RunningMore compare-exchange that
        // multiplexed writers use to join an in-flight turn.
        bool loopOwnedIdle = state == ActorIdle
            && OwnedLoop is { } loop
            && loop.IsCurrent;
        if (!loopOwnedIdle && state == ActorRunning)
        {
            Interlocked.CompareExchange(ref _actorState, ActorRunningMore, ActorRunning);
            state = Volatile.Read(ref _actorState);
        }

        if (state == ActorIdle)
        {
            if (!HasDirty && !HasPendingTransmitFast && !_core.HasPendingTransmit())
            {
                PublishPendingTransmitLocked();
                return false;
            }

            if (Interlocked.CompareExchange(ref _actorState, ActorRunning, ActorIdle) == ActorIdle)
            {
                // One acquisition takes the turn and fills it. Dropping the gate here and taking it again in Pump was
                // the second gate this loop paid on every datagram, straight against the readers the wake just woke.
                flush.Inline = true;
                ReadOnlyMemory<byte>[] slices = RentSlices();
                flush.Slices = slices;
                flush.Count = DrainHeld(ref flush.Buffer, slices, out bool more, ref flush.FlightHeld);
                flush.More = more;
            }
            else
            {
                state = Volatile.Read(ref _actorState);
            }
        }

        if (flush.Inline)
        {
            return true;
        }

        if (!loopOwnedIdle && state == ActorRunning)
        {
            Interlocked.CompareExchange(ref _actorState, ActorRunningMore, ActorRunning);
        }

        if (!wait)
        {
            return false;
        }

        _flushIdle ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        flush.Joined = _flushIdle.Task;
        return true;
    }

    private void ExecuteActor()
    {
        if (Interlocked.CompareExchange(ref _actorState, ActorRunning, ActorScheduled) != ActorScheduled)
        {
            return;
        }

        try
        {
            while (true)
            {
                if (ShouldDeferCoalescedBurst())
                {
                    // Writers are still landing in this burst. Hand the turn back to the reactor instead of spinning on the
                    // reactor thread: the next turn sees the whole burst and packs it into one datagram. The slot stays
                    // claimed (Scheduled), so no second turn is queued behind this one.
                    Interlocked.Exchange(ref _actorState, ActorScheduled);
                    SignalReactor();
                    return;
                }

                ValueTask flush = Pump(wait: false);
                if (flush.IsCompletedSuccessfully)
                {
                    flush.GetAwaiter().GetResult();
                }
                else if (flush.IsCompleted)
                {
                    try
                    {
                        flush.GetAwaiter().GetResult();
                    }
                    catch (Exception error)
                    {
                        CloseAfterFault(error);
                    }
                }

                // Pump leaves the state Idle when the turn is done, or Scheduled when TakeNext/FinishFlush asked for
                // another turn. Run that turn on this thread instead of queueing a pool item.
                if (Volatile.Read(ref _actorState) != ActorScheduled)
                {
                    return;
                }

                if (Interlocked.CompareExchange(ref _actorState, ActorRunning, ActorScheduled) != ActorScheduled)
                {
                    return;
                }
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            CloseAfterFault(error);
        }
    }

    // Signals the send reactor that the actor has work. The reactor is a small fixed pool shared by every connection,
    // so a burst costs one coalesced pool enqueue instead of a dedicated thread per connection.
    private void SignalReactor()
    {
        if (Volatile.Read(ref _disposedFlag) != 0)
        {
            return;
        }

        if (TryRouteToOwnedLoop())
        {
            return;
        }

        WakeSendReactor();
    }

    private void WakeSendReactor()
    {
        if (OwnedLoop is not null)
        {
            return;
        }

        if (Interlocked.Exchange(ref _sendWakeSignaled, 1) == 0)
        {
            SendReactorPool.Enqueue(this);
        }
    }

    /// <summary>
    /// Runs this session's send reactor work on a shared send reactor thread. Only one pool thread owns the session at
    /// a time; a wake that arrives while the drain runs is observed before the claim is released.
    /// </summary>
    internal void RunSendReactorDrain()
    {
        if (Interlocked.CompareExchange(ref _sendClaimed, 1, 0) != 0)
        {
            return;
        }

        try
        {
            while (Interlocked.Exchange(ref _sendWakeSignaled, 0) != 0)
            {
                if (Volatile.Read(ref _disposedFlag) != 0)
                {
                    return;
                }

                Volatile.Write(ref _reactorThreadId, ThreadFacts.ManagedThreadId);
                Interlocked.Increment(ref _reactorRuns);
                try
                {
                    if (Interlocked.Exchange(ref _flushPosted, 0) != 0)
                    {
                        ScheduleFlush(runActorInline: true);
                    }

                    if (Volatile.Read(ref _actorState) == ActorScheduled)
                    {
                        ExecuteActor();
                    }
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    CloseAfterFault(error);
                }
            }
        }
        finally
        {
            Volatile.Write(ref _sendClaimed, 0);
            if (OwnedLoop is null
                && Volatile.Read(ref _sendWakeSignaled) != 0
                && Volatile.Read(ref _disposedFlag) == 0)
            {
                SendReactorPool.Enqueue(this);
            }
        }
    }

    // Hands a rescheduled actor back to the send reactor pool. The pool coalesces repeated wakes, so a caller on any
    // thread (including a pool thread that is already draining) can signal without a thread-id fast path.
    private void RescheduleActor()
    {
        SignalReactor();
    }

    /// <summary>Test hook. How many times the send reactor woke and processed a signal.</summary>
    internal int ReactorRunsForTest => Volatile.Read(ref _reactorRuns);

    /// <summary>Test hook. Hands the actor back to its scheduler as a reschedule does.</summary>
    internal void RescheduleActorForTest() => RescheduleActor();

    /// <summary>Test hook. The managed id of the send reactor thread, or 0 before it starts.</summary>
    internal int ReactorThreadIdForTest => Volatile.Read(ref _reactorThreadId);

    /// <summary>Test hook. Whether a pool thread currently owns this session's send drain.</summary>
    internal bool SendClaimedForTest => Volatile.Read(ref _sendClaimed) != 0;

    /// <summary>Test hook. Whether a send reactor wake is pending for this session.</summary>
    internal bool SendWakeSignaledForTest => Volatile.Read(ref _sendWakeSignaled) != 0;

    /// <summary>Test hook. Enqueues this session on the shared send reactor pool.</summary>
    internal void WakeSendReactorForTest() => WakeSendReactor();

    internal void EnqueueDirty(ManagedQuicStream stream)
    {
        if (!stream.TryMarkQueued())
        {
            return;
        }

        ManagedQuicStream? head;
        do
        {
            head = Volatile.Read(ref _dirtyHead);
            stream.ActorNext = head;
        }
        while (Interlocked.CompareExchange(ref _dirtyHead, stream, head) != head);
    }

    private bool HasDirty => Volatile.Read(ref _dirtyHead) is not null;

    // The dirty count the previous deferral of this burst observed, or -1 when the next turn must drain.
    private int _burstDirtySeen = -1;

    // Deferrals one burst may take. Writers that are still staging grow the count, so a couple of turns pack the burst.
    private const int MaxBurstDeferrals = 4;

    private int _burstDeferrals;

    // Writers stage without the gate. When many bidirectional streams are open, the first writer to arrive takes a turn that
    // can run before the rest have staged, and a pass that seals one stream's bytes per datagram is exactly what the coalescing
    // exists to avoid. This looks at the burst once and, while writers are still landing, hands the slot back to the pool so a
    // later turn packs them.
    //
    // This used to be a Thread.SpinWait(64) + Thread.Yield() loop of up to 32 iterations. Each iteration is a busy spin and a
    // sched_yield syscall on a pool worker, and on a three- or four-vCPU runner that is a core the receive pump, the load
    // generator, and the kernel's own drain work all need: a profile of the datagram cells put 79.5% of the wait in
    // LowLevelLifoSemaphore.WaitForSignal with about forty workers churning. One extra pool item per coalesced burst costs a
    // handful of microseconds and no CPU, and a writer that is already staged is packed by the turn that follows.
    private bool ShouldDeferCoalescedBurst()
    {
        if (_disposed || !CoalesceWrites || ActiveBidirectionalStreams <= 1)
        {
            _burstDirtySeen = -1;
            _burstDeferrals = 0;
            return false;
        }

        int queued = CountDirty();
        if (queued == 0 || queued >= ActiveBidirectionalStreams)
        {
            _burstDirtySeen = -1;
            _burstDeferrals = 0;
            return false;
        }

        // No writer landed since the previous deferral: the burst has stopped growing, so this turn packs what is here. The cap
        // stops a stream that stays open with nothing to write from holding the turn open, and both bounds make the loop finite.
        if (queued == _burstDirtySeen || _burstDeferrals >= MaxBurstDeferrals)
        {
            _burstDirtySeen = -1;
            _burstDeferrals = 0;
            return false;
        }

        _burstDirtySeen = queued;
        _burstDeferrals++;
        return true;
    }

    private int CountDirty()
    {
        int count = 0;
        for (ManagedQuicStream? node = Volatile.Read(ref _dirtyHead); node is not null && count < 128; node = node.ActorNext)
        {
            count++;
        }

        return count;
    }

    /// <summary>Test hook. The decision one pool turn makes about a coalesced burst, without queueing the turn.</summary>
    internal bool ShouldDeferCoalescedBurstForTest() => ShouldDeferCoalescedBurst();

    /// <summary>Test hook. The dirty streams a burst has queued.</summary>
    internal int DirtyCountForTest() => CountDirty();

    // The caller holds _gate.
    private void IngestDirtyLocked()
    {
        if (_disposed)
        {
            DropDirtyLocked(new ObjectDisposedException(nameof(QuicConnectionSession)));
            return;
        }

        CatchUpCoreBidi();
        for (int round = 0; round < 4 && HasDirty; round++)
        {
            AcceptDirtyBatch(Interlocked.Exchange(ref _dirtyHead, null));
        }
    }

    private void AcceptDirtyBatch(ManagedQuicStream? head)
    {
        ManagedQuicStream? ordered = null;
        while (head is not null)
        {
            ManagedQuicStream? next = head.ActorNext;
            head.ActorNext = ordered;
            ordered = head;
            head = next;
        }

        for (ManagedQuicStream? stream = ordered; stream is not null;)
        {
            stream = AcceptOneDirty(stream);
        }
    }

    private ManagedQuicStream? AcceptOneDirty(ManagedQuicStream stream)
    {
        ManagedQuicStream? next = stream.ActorNext;
        stream.ActorNext = null;
        stream.BeginActor();
        bool accepted;
        try
        {
            accepted = stream.AcceptPending(this);
        }
        catch (Exception error)
        {
            stream.FailPendingDeferred(error);
            if (!stream.TryEndActorIdle())
            {
                stream.ReleaseActorKeepingQueued();
            }

            return next;
        }

        if (!accepted)
        {
            if (stream.TryRequeueFromActor())
            {
                PushDirty(stream);
            }

            return next;
        }

        CompleteAcceptedActor(stream);
        return next;
    }

    private void CompleteAcceptedActor(ManagedQuicStream stream)
    {
        while (true)
        {
            if (stream.IsActorQueued)
            {
                stream.ReleaseActorKeepingQueued();
                return;
            }

            if (stream.ProbeDirty())
            {
                if (stream.TryRequeueFromActor())
                {
                    PushDirty(stream);
                }

                return;
            }

            if (stream.TryEndActorIdle())
            {
                return;
            }
        }
    }

    private void PushDirty(ManagedQuicStream stream)
    {
        ManagedQuicStream? head;
        do
        {
            head = Volatile.Read(ref _dirtyHead);
            stream.ActorNext = head;
        }
        while (Interlocked.CompareExchange(ref _dirtyHead, stream, head) != head);
    }

    private void DropDirtyLocked(Exception error)
    {
        ManagedQuicStream? head = Interlocked.Exchange(ref _dirtyHead, null);
        while (head is not null)
        {
            ManagedQuicStream? next = head.ActorNext;
            head.ActorNext = null;
            head.ClearQueued();
            head.FailPending(error);
            head = next;
        }
    }

    // The caller holds _gate.
    internal void QueueOutgoingHeld(ulong streamId, ReadOnlySpan<byte> data, bool completeWrites)
    {
        CatchUpCoreBidi();
        NoteLoopStagingHold();
        _core.ObserveTime(TimeProvider.System.GetUtcNow());
        int queued = _core.QueueOutgoing(streamId, data, completeWrites);
        if (data.Length > 0 && queued != data.Length && !_core.StreamSendBlocked)
        {
            ThrowWriteRefused(streamId);
        }

        PublishNextTimeoutLocked();
    }

    // The caller holds _gate.
    internal void FinishHeld(ulong streamId)
    {
        CatchUpCoreBidi();
        NoteLoopStagingHold();
        _core.ObserveTime(TimeProvider.System.GetUtcNow());
        _core.FinishStream(streamId);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private ValueTask Pump(bool wait)
    {
        ReadOnlyMemory<byte>[] slices = RentSlices();
        byte[]? buffer = null;
        int count;
        bool more;
        bool flightHeld = false;
        WriteSignal[]? writeSignals = null;
        try
        {
            try
            {
                lock (_gate)
                {
                    try
                    {
                        count = DrainHeld(ref buffer, slices, out more, ref flightHeld);
                    }
                    finally
                    {
                        writeSignals = TakeWriteSignalsLocked();
                    }
                }
            }
            finally
            {
                DispatchWriteSignals(writeSignals);
                ResumeSendPauses();
            }
        }
        catch (Exception error)
        {
            ReturnDrainBuffers(buffer, slices, 0);
            FailFlush(flightHeld, error);
            throw;
        }

        return FinishPump(slices, buffer, count, more, flightHeld, wait);
    }

    // The turn is already running and its first drain is done. This finishes it: either the drain had something to send, or
    // the actor gives itself up. Nothing here takes the gate for a flush that has nothing to send.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private ValueTask FinishPump(ReadOnlyMemory<byte>[] slices, byte[]? buffer, int count, bool more, bool flightHeld, bool wait)
    {
        if (count == 0)
        {
            // A writer can queue between the drain and the idle transition. Fold that into this pass before giving the actor up.
            // The snapshots published at the end of the drain stay off the gate when nothing arrived.
            int pendingState = Volatile.Read(ref _actorState);
            if (pendingState == ActorRunningMore || HasDirty || HasPendingTransmitFast)
            {
                WriteSignal[]? writeSignals = null;
                try
                {
                    lock (_gate)
                    {
                        try
                        {
                            int state = Volatile.Read(ref _actorState);
                            if (!_disposed && (state == ActorRunningMore || HasDirty || _core.HasPendingTransmit()))
                            {
                                if (state == ActorRunningMore)
                                {
                                    Interlocked.CompareExchange(ref _actorState, ActorRunning, ActorRunningMore);
                                }

                                count = DrainHeld(ref buffer, slices, out more, ref flightHeld);
                            }
                        }
                        finally
                        {
                            writeSignals = TakeWriteSignalsLocked();
                        }
                    }
                }
                finally
                {
                    DispatchWriteSignals(writeSignals);
                    ResumeSendPauses();
                }
            }
        }

        if (count == 0)
        {
            ReturnDrainBuffers(buffer, slices, 0);
            FinishFlush(flightHeld);
            return default;
        }

        return SendPump(slices, buffer, count, more, flightHeld, wait);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private ValueTask SendPump(ReadOnlyMemory<byte>[] slices, byte[]? buffer, int count, bool more, bool flightHeld, bool wait)
    {
        var cursor = new SendCursor { Count = count, More = more, FlightHeld = flightHeld, High = count };
        while (true)
        {
            if (!AdvanceSendPump(slices, ref buffer, ref cursor, wait, out ValueTask returned))
            {
                return returned;
            }
        }
    }

    private struct SendCursor
    {
        internal int Count;
        internal bool More;
        internal bool FlightHeld;
        internal int High;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [SkipLocalsInit]
    private bool AdvanceSendPump(ReadOnlyMemory<byte>[] slices, ref byte[]? buffer, ref SendCursor cursor, bool wait, out ValueTask returned)
    {
        returned = default;
        if (!TryTransmit(slices, cursor.Count, out ValueTask<int> send, out Exception? error))
        {
            if (error is SocketException socket && IsNoBuffer(socket))
            {
                returned = SendPumpSlow(ValueTask.FromException<int>(socket), slices, buffer, PumpOf(cursor));
                return false;
            }

            ReturnDrainBuffers(buffer, slices, cursor.High);
            FailFlush(cursor.FlightHeld, error!);
            throw error!;
        }

        if (!send.IsCompletedSuccessfully)
        {
            ValueTask pending = SendPumpSlow(send, slices, buffer, PumpOf(cursor));
            if (!wait)
            {
                ObserveFlush(pending);
                return false;
            }

            returned = pending;
            return false;
        }

        try
        {
            send.GetAwaiter().GetResult();
        }
        catch (SocketException socket) when (IsNoBuffer(socket))
        {
            returned = SendPumpSlow(ValueTask.FromException<int>(socket), slices, buffer, PumpOf(cursor));
            return false;
        }
        catch (Exception sendError)
        {
            ReturnDrainBuffers(buffer, slices, cursor.High);
            FailFlush(cursor.FlightHeld, sendError);
            throw;
        }

#if QUIC_TRACE
        QuicTrace.Record(QuicTrace.TraceKind.SendEnd, LocalEndPoint.Port, cursor.Count);
#endif
        if (!TakeNext(ref buffer, slices, ref cursor.Count, ref cursor.More, ref cursor.FlightHeld, ref cursor.High))
        {
            // TakeNext already released the drained owned buffers under the gate.
            ReturnDrainBuffers(buffer, slices, cursor.High, releaseOwned: false);
            return false;
        }

        return true;
    }

    private static PumpCursor PumpOf(SendCursor cursor) =>
        new() { Count = cursor.Count, More = cursor.More, FlightHeld = cursor.FlightHeld, High = cursor.High };

    private readonly struct PumpCursor
    {
        internal int Count { get; init; }

        internal bool More { get; init; }

        internal bool FlightHeld { get; init; }

        internal int High { get; init; }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask SendPumpSlow(ValueTask<int> send, ReadOnlyMemory<byte>[] slices, byte[]? buffer, PumpCursor cursor)
    {
        var pump = new SlowPump
        {
            Buffer = buffer,
            Count = cursor.Count,
            More = cursor.More,
            FlightHeld = cursor.FlightHeld,
            High = cursor.High,
        };
        ValueTask<int> pending = send;
        int attempt = 0;
        try
        {
            while (true)
            {
                ValueTask<int> current = pending;
                try
                {
                    if (!current.IsCompletedSuccessfully)
                    {
                        await current.ConfigureAwait(false);
                    }
                    else
                    {
                        current.GetAwaiter().GetResult();
                    }
                }
                catch (SocketException socket) when (IsNoBuffer(socket) && attempt < MaxNoBufferRetries)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(1 << attempt), _stop.Token).ConfigureAwait(false);
                    attempt++;
                    pending = RetryAfterNoBuffer(slices, pump.Count, attempt);
                    continue;
                }

                attempt = 0;
#if QUIC_TRACE
                QuicTrace.Record(QuicTrace.TraceKind.SendEnd, LocalEndPoint.Port, pump.Count);
#endif
                if (!ContinueSlowPump(slices, ref pump, attempt, out pending))
                {
                    return;
                }
            }
        }
        catch (Exception error)
        {
            ReturnDrainBuffers(pump.Buffer, slices, pump.High);
            FailFlush(pump.FlightHeld, error);
            throw;
        }
    }

    private struct SlowPump
    {
        internal byte[]? Buffer;
        internal int Count;
        internal bool More;
        internal bool FlightHeld;
        internal int High;
    }

    private ValueTask<int> RetryAfterNoBuffer(ReadOnlyMemory<byte>[] slices, int count, int attempt)
    {
        if (TryTransmit(slices, count, out ValueTask<int> pending, out Exception? error))
        {
            return pending;
        }

        if (error is SocketException again && IsNoBuffer(again) && attempt < MaxNoBufferRetries)
        {
            return ValueTask.FromException<int>(again);
        }

        throw error!;
    }

    private bool ContinueSlowPump(ReadOnlyMemory<byte>[] slices, ref SlowPump pump, int attempt, out ValueTask<int> pending)
    {
        if (!TakeNext(ref pump.Buffer, slices, ref pump.Count, ref pump.More, ref pump.FlightHeld, ref pump.High))
        {
            // TakeNext already released the drained owned buffers under the gate.
            ReturnDrainBuffers(pump.Buffer, slices, pump.High, releaseOwned: false);
            pending = default;
            return false;
        }

        if (TryTransmit(slices, pump.Count, out pending, out Exception? nextError))
        {
            return true;
        }

        if (nextError is SocketException socket && IsNoBuffer(socket) && attempt < MaxNoBufferRetries)
        {
            pending = ValueTask.FromException<int>(socket);
            return true;
        }

        throw nextError!;
    }

    private bool TryTransmit(ReadOnlyMemory<byte>[] slices, int count, out ValueTask<int> send, out Exception? error)
    {
        try
        {
            ObjectDisposedException.ThrowIf(_transportStopped, this);

#if QUIC_TRACE
            QuicTrace.Record(QuicTrace.TraceKind.SendBegin, LocalEndPoint.Port, count);
#endif
            send = SendTransport(slices, count);
            error = null;
            return true;
        }
        catch (Exception exception)
        {
            send = default;
            error = exception;
            return false;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ValueTask<int> SendTransport(ReadOnlyMemory<byte>[] slices, int count)
    {
        if (count == 1)
        {
            if (_udpTransport is not null)
            {
                return _udpTransport.SendAsync(slices[0], RemoteEndPoint, _stop.Token);
            }

            if (_uringTransport is not null)
            {
                return _uringTransport.SendAsync(slices[0], RemoteEndPoint, _stop.Token);
            }

            return _transport.SendAsync(slices[0], RemoteEndPoint, _stop.Token);
        }

        if (_udpTransport is not null)
        {
            return _udpTransport.SendBatchAsync(slices.AsMemory(0, count), RemoteEndPoint, _stop.Token);
        }

        if (_uringTransport is not null)
        {
            return _uringTransport.SendBatchAsync(slices.AsMemory(0, count), RemoteEndPoint, _stop.Token);
        }

        return _transport.SendBatchAsync(slices.AsMemory(0, count), RemoteEndPoint, _stop.Token);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ReadOnlySpan<byte> QueuedDatagramTransport(int index)
    {
        if (_udpTransport is not null)
        {
            return _udpTransport.QueuedDatagram(index);
        }

        if (_uringTransport is not null)
        {
            return _uringTransport.QueuedDatagram(index);
        }

        return _transport.QueuedDatagram(index);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ReceiveQueuedTransport(int limit)
    {
        if (_udpTransport is not null)
        {
            return _udpTransport.ReceiveQueued(limit);
        }

        if (_uringTransport is not null)
        {
            return _uringTransport.ReceiveQueued(limit);
        }

        return _transport.ReceiveQueued(limit);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ReleaseQueuedTransport()
    {
        if (_udpTransport is not null)
        {
            _udpTransport.ReleaseQueued();
            return;
        }

        if (_uringTransport is not null)
        {
            _uringTransport.ReleaseQueued();
            return;
        }

        _transport.ReleaseQueued();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool DatagramPendingTransport()
    {
        if (_udpTransport is not null)
        {
            return _udpTransport.DatagramPending;
        }

        if (_uringTransport is not null)
        {
            return _uringTransport.DatagramPending;
        }

        return _transport.DatagramPending;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int PathProbeLimitTransport()
    {
        if (_udpTransport is not null)
        {
            return _udpTransport.PathProbeLimit;
        }

        if (_uringTransport is not null)
        {
            return _uringTransport.PathProbeLimit;
        }

        return _transport.PathProbeLimit;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ValueTask<UdpReceived> ReceiveTransport(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        if (_udpTransport is not null)
        {
            return _udpTransport.ReceiveAsync(buffer, cancellationToken);
        }

        if (_uringTransport is not null)
        {
            return _uringTransport.ReceiveAsync(buffer, cancellationToken);
        }

        return _transport.ReceiveAsync(buffer, cancellationToken);
    }

    private static bool IsNoBuffer(SocketException exception) =>
        exception.SocketErrorCode == SocketError.NoBufferSpaceAvailable;

    // The caller does not hold _gate. False when the actor has gone idle and the buffers may be returned.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool TakeNext(ref byte[]? buffer, ReadOnlyMemory<byte>[] slices, ref int count, ref bool more, ref bool flightHeld, ref int high)
    {
        var cursor = new DrainCursor
        {
            Buffer = buffer,
            Count = count,
            More = more,
            FlightHeld = flightHeld,
            High = high,
        };
        WriteSignal[]? writeSignals = null;
        lock (_gate)
        {
            try
            {
                _core.ReleaseDrainedOwned();
                DrainUntilIdle(slices, ref cursor);
            }
            finally
            {
                writeSignals = TakeWriteSignalsLocked();
            }
        }

        buffer = cursor.Buffer;
        count = cursor.Count;
        more = cursor.More;
        flightHeld = cursor.FlightHeld;
        high = cursor.High;
        DispatchWriteSignals(writeSignals);
        ResumeSendPauses();
        if (cursor.Produced > 0)
        {
            return true;
        }

        if (cursor.Reschedule)
        {
            if (QuicPathCounters.Enabled)
            {
                QuicPathCounters.ActorSchedule();
            }

            RescheduleActor();
            return false;
        }

        cursor.Idle?.TrySetResult(true);
        return false;
    }

    private struct DrainCursor
    {
        internal byte[]? Buffer;
        internal int Count;
        internal bool More;
        internal bool FlightHeld;
        internal int High;
        internal int Produced;
        internal bool Reschedule;
        internal TaskCompletionSource<bool>? Idle;
    }

    private void DrainUntilIdle(ReadOnlyMemory<byte>[] slices, ref DrainCursor cursor)
    {
        IngestDirtyLocked();
        for (int pass = 0; pass < 8 && cursor.Produced == 0; pass++)
        {
            if (!ProduceOrIdle(slices, ref cursor, pass))
            {
                break;
            }
        }

        // GoIdle reclaimed the turn and every drain was empty. Leaving the state at Running with this pump
        // returning would drop the wakeup the receive loop is waiting on.
        if (cursor.Produced == 0 && Volatile.Read(ref _actorState) == ActorRunning)
        {
            Interlocked.Exchange(ref _actorState, ActorScheduled);
            cursor.Reschedule = true;
            cursor.Idle = null;
        }
    }

    private bool ProduceOrIdle(ReadOnlyMemory<byte>[] slices, ref DrainCursor cursor, int pass)
    {
        int state = Volatile.Read(ref _actorState);
        if (ShouldDrain(pass, cursor.More, state))
        {
            if (Volatile.Read(ref _actorState) == ActorRunningMore)
            {
                Interlocked.CompareExchange(ref _actorState, ActorRunning, ActorRunningMore);
            }

            cursor.Produced = DrainHeld(ref cursor.Buffer, slices, out cursor.More, ref cursor.FlightHeld);
            cursor.Count = cursor.Produced;
            if (cursor.Produced > cursor.High)
            {
                cursor.High = cursor.Produced;
            }

            if (cursor.Produced > 0)
            {
                return false;
            }
        }

        cursor.Idle = GoIdle(cursor.FlightHeld, out bool stay);
        cursor.FlightHeld = false;
        return stay && !_disposed;
    }

    private bool ShouldDrain(int pass, bool more, int state)
    {
        if (_disposed)
        {
            return false;
        }

        if (pass == 0)
        {
            return more || state == ActorRunningMore || _core.HasPendingTransmit() || HasDirty;
        }

        return state == ActorRunningMore || HasDirty || _core.HasPendingTransmit();
    }

    private void FinishFlush(bool flightHeld)
    {
        TaskCompletionSource<bool>? idle;
        bool stay;
        lock (_gate)
        {
            idle = GoIdle(flightHeld, out stay);
            if (stay)
            {
                // This turn already returned its buffers. Hand the actor back to the pool so the new bytes are not stuck
                // in Running with nobody pumping, and let that turn complete anyone waiting on the flush.
                Interlocked.Exchange(ref _actorState, ActorScheduled);
            }
        }

        if (stay)
        {
            if (QuicPathCounters.Enabled)
            {
                QuicPathCounters.ActorSchedule();
            }

            RescheduleActor();
            return;
        }

        idle?.TrySetResult(true);
    }

    private void FailFlush(bool flightHeld, Exception error)
    {
        TaskCompletionSource<bool>? idle;
        lock (_gate)
        {
            if (flightHeld)
            {
                _core.EndFlightSend();
            }

            Interlocked.Exchange(ref _actorState, ActorIdle);
            PublishPendingTransmitLocked();
            idle = _flushIdle;
            _flushIdle = null;
        }

        idle?.TrySetException(error);
    }

    // The caller holds _gate. stay is true when new work arrived as this turn tried to publish Idle, and this turn still owns it.
    private TaskCompletionSource<bool>? GoIdle(bool flightHeld, out bool stay)
    {
        stay = false;
        if (flightHeld)
        {
            _core.EndFlightSend();
        }

        if (_disposed)
        {
            Interlocked.Exchange(ref _actorState, ActorIdle);
            PublishPendingTransmitLocked();
            TaskCompletionSource<bool>? dead = _flushIdle;
            _flushIdle = null;
            return dead;
        }

        int observed = Interlocked.CompareExchange(ref _actorState, ActorIdle, ActorRunning);
        if (observed != ActorRunning)
        {
            if (observed == ActorRunningMore)
            {
                Interlocked.CompareExchange(ref _actorState, ActorRunning, ActorRunningMore);
                stay = true;
            }

            return null;
        }

        if (HasDirty && Interlocked.CompareExchange(ref _actorState, ActorRunning, ActorIdle) == ActorIdle)
        {
            stay = true;
            return null;
        }

        // A scheduler that moved Idle to Scheduled owns the waiter and the bytes. Completing the waiter here would
        // release a flush that is still queued.
        if (Volatile.Read(ref _actorState) != ActorIdle)
        {
            return null;
        }

        PublishPendingTransmitLocked();
        TaskCompletionSource<bool>? idle = _flushIdle;
        _flushIdle = null;
        return idle;
    }

    private void ObserveFlush(ValueTask flush)
    {
        _ = flush.AsTask().ContinueWith(
            task =>
            {
                Exception? error = task.Exception?.InnerException ?? task.Exception;
                if (error is not null)
                {
                    CloseAfterFault(error);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void ReturnDrainBuffers(byte[]? buffer, ReadOnlyMemory<byte>[] slices, int count, bool releaseOwned = true)
    {
        // The slots this flush wrote are overwritten before the next flush reads them, and the array is only ever read
        // up to the count a flush wrote, so stale entries beyond that count are never observed. The drain buffer is
        // pooled per connection, so the references it held are already kept alive by the connection.
        _ = count;
        if (releaseOwned)
        {
            lock (_gate)
            {
                _core.ReleaseDrainedOwned();
            }
        }

        ReturnSlices(slices);
        _core.Buffers.ReturnDrain(buffer);
    }

    internal void AddStream(ManagedQuicStream stream)
    {
        lock (_streamsLock)
        {
            stream.SessionListIndex = _streams.Count;
            _streams.Add(stream);
            _streamsById[(ulong)stream.Id] = stream;
            if (stream.Type == QuicStreamType.Bidirectional)
            {
                Interlocked.Increment(ref _activeBidi);
            }
        }
    }

    /// <summary>Copies bytes that arrived before the stream object existed. The connection gate is not held with the stream list.</summary>
    internal void PullExistingInbound(ManagedQuicStream stream)
    {
        List<ManagedQuicStream.ReadOp>? deferred = null;
        lock (_dispatchLock)
        {
            stream.Notify(ref deferred);
        }

        PublishDeferredInline(deferred);
    }

    // A stream that is disposed, or whose connection is gone, has no reader left to wake. Leaving it in the list made
    // NotifyStreams walk every stream the connection had ever accepted, and the array copy that goes with it, on every
    // datagram: at tens of thousands of requests per second that is thousands of dead streams per connection.
    internal void RetireStream(ManagedQuicStream stream)
    {
        lock (_streamsLock)
        {
            var id = (ulong)stream.Id;
            if (_streamsById.TryGetValue(id, out ManagedQuicStream? mapped) && ReferenceEquals(mapped, stream))
            {
                _streamsById.Remove(id);
            }

            int index = stream.SessionListIndex;
            if ((uint)index >= (uint)_streams.Count || !ReferenceEquals(_streams[index], stream))
            {
                return;
            }

            int last = _streams.Count - 1;
            if (index != last)
            {
                ManagedQuicStream moved = _streams[last];
                _streams[index] = moved;
                moved.SessionListIndex = index;
            }

            _streams.RemoveAt(last);
            stream.SessionListIndex = -1;
            if (stream.Type == QuicStreamType.Bidirectional)
            {
                Interlocked.Decrement(ref _activeBidi);
            }
        }
    }

    private ManagedQuicStream[]? _streamShells;

    private int _streamShellCount;

    private const int StreamShellCap = 64;

    internal int PooledStreamShells
    {
        get
        {
            lock (_streamsLock)
            {
                return _streamShellCount;
            }
        }
    }

    internal ManagedQuicStream RentStream(long id, QuicStreamType type)
    {
        if (ManagedQuicStream.IsClientBidirectional(id, type))
        {
            lock (_streamsLock)
            {
                if (_streamShellCount > 0)
                {
                    ManagedQuicStream shell = _streamShells![--_streamShellCount];
                    _streamShells[_streamShellCount] = null!;
                    shell.Rebind(id, type);
                    return shell;
                }
            }
        }

        return new ManagedQuicStream(this, id, type);
    }

    internal void OfferStreamShell(ManagedQuicStream stream)
    {
        if (Volatile.Read(ref _disposedFlag) != 0 || !ManagedQuicStream.IsClientBidirectional(stream.Id, stream.Type))
        {
            return;
        }

        if (!stream.TryScrubForPool())
        {
            return;
        }

        lock (_streamsLock)
        {
            if (_disposed || _streamShellCount >= StreamShellCap)
            {
                return;
            }

            _streamShells ??= new ManagedQuicStream[StreamShellCap];
            _streamShells[_streamShellCount++] = stream;
        }
    }

    /// <summary>Test hook. The number of streams a <see cref="NotifyStreams(List{ManagedQuicStream}, bool)"/> pass would walk.</summary>
    internal int NotifyStreamCount
    {
        get
        {
            lock (_streamsLock)
            {
                return _streams.Count;
            }
        }
    }

    // One pass's scratch. A NotifyStreams can run on the listener's thread and on a flush continuation at once, so the
    // buffers are rented per call and one is kept for the common single-caller case, as the array copy used to be.
    private List<ManagedQuicStream>? _wakeTargets;

    private List<ulong>? _wakeIds;

    // Only the client receive loop fills this, and only while it holds _gate. It is not the listener's wake list.
    private readonly List<ulong> _clientWakeIds = new(8);

    /// <summary>Test hook. How many bidirectional streams this endpoint may still open on the peer's current credit.</summary>
    internal ulong PeerBidirectionalStreamCreditForTest()
    {
        lock (_gate)
        {
            return _core.PeerBidirectionalStreamLimit;
        }
    }

    /// <summary>The peer's initial <c>initial_max_streams_bidi</c> transport parameter.</summary>
    internal ulong PeerInitialBidirectionalStreamLimit()
    {
        lock (_gate)
        {
            return _core.PeerInitialBidirectionalStreamLimit;
        }
    }

    /// <summary>
    /// How many more bidirectional streams the client may open. Null until the peer has advertised a limit.
    /// </summary>
    internal long? ClientBidirectionalCreditRemaining()
    {
        if (Volatile.Read(ref _clientFastBidi) != 0)
        {
            long limit = Volatile.Read(ref _fastBidiLimit);
            if (limit <= 0)
                return null;

            long next = Volatile.Read(ref _fastNextBidi);
            long remaining = limit - next;
            return remaining < 0 ? 0 : remaining;
        }

        lock (_gate)
        {
            long limit = (long)_core.PeerBidirectionalStreamLimit;
            if (limit <= 0)
                return null;

            long used = (long)_core.LocalBidirectionalAllocated;
            long remaining = limit - used;
            return remaining < 0 ? 0 : remaining;
        }
    }

    /// <summary>Test hook. The number of reader wakes the most recent <see cref="NotifyStreams(List{ManagedQuicStream}, bool)"/> performed.</summary>
    internal int LastWakeCount { get; private set; }

    /// <summary>
    /// Wakes the readers that have work. Only the streams a datagram made readable, read-closed, or reset are woken, not every
    /// stream the connection has carried: on one shared origin connection at concurrency 64 this was 64 wakes per datagram,
    /// about 2.5 million thread-pool work items a second for 8.5 thousand requests a second (the origin-leg c=64 cliff).
    /// A closed connection still wakes every stream, because each parked read has to observe the close.
    /// A parked bulk read is copied here and completed after the gate drops. Pass <paramref name="deferBulk"/> to keep those
    /// reads parked until <see cref="FinishDeferredBulk"/>; small reads and every other stream are still listed immediately.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void NotifyStreams(List<ManagedQuicStream>? deferBulk = null, bool resumeInline = true) =>
        NotifyStreams(deferBulk, resumeInline, finishReceive: false);

    private void NotifyStreams(List<ManagedQuicStream>? deferBulk, bool resumeInline, bool finishReceive)
    {
        List<ManagedQuicStream>? targets = Interlocked.Exchange(ref _wakeTargets, null);
        List<ulong>? wake = Interlocked.Exchange(ref _wakeIds, null);
        List<ManagedQuicStream.ReadOp> direct = Interlocked.Exchange(ref _wakeDirect, null) ?? [];
        targets ??= new List<ManagedQuicStream>(8);
        wake ??= new List<ulong>(8);
        direct.Clear();
        targets.Clear();
        wake.Clear();
        try
        {
            CollectInbound(deferBulk, targets, direct, wake, resumeInline, finishReceive);
            PublishInbound(targets, direct, resumeInline);
        }
        finally
        {
            direct.Clear();

            // The list must not keep a stream alive, and the kept one is only a cache.
            targets.Clear();
            wake.Clear();
            if (Volatile.Read(ref _wakeTargets) is null)
            {
                Volatile.Write(ref _wakeTargets, targets);
            }

            if (Volatile.Read(ref _wakeIds) is null)
            {
                Volatile.Write(ref _wakeIds, wake);
            }

            if (Volatile.Read(ref _wakeDirect) is null)
            {
                Volatile.Write(ref _wakeDirect, direct);
            }
        }

        ResumeSendPauses();
    }

    /// <summary>
    /// Classifies readable streams under the gate. Small reads are pre-pulled into <paramref name="direct"/>. Bulk reads are
    /// copied now, unless <paramref name="deferBulk"/> is set, in which case they are remembered and left parked. Everyone
    /// else is added to <paramref name="notify"/> and is not woken here.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void CollectInbound(
        List<ManagedQuicStream>? deferBulk,
        List<ManagedQuicStream> notify,
        List<ManagedQuicStream.ReadOp> direct,
        List<ulong>? wakeIds = null,
        bool resumeInline = true,
        bool finishReceive = false)
    {
        // The spare slab is claimed, not read: a listener notifies from more than one socket thread, and two callers
        // sharing one slab would hand the same bytes to two streams. A caller that finds it taken rents its own.
        byte[]? spare = Interlocked.Exchange(ref _listenerSpare, null);
        List<ulong>? wake = wakeIds;
        bool borrowedWake = false;
        if (wake is null)
        {
            wake = Interlocked.Exchange(ref _wakeIds, null) ?? new List<ulong>(8);
            wake.Clear();
            borrowedWake = true;
        }

        List<BulkDone>? bulkDone = null;
        bool bulkExtended = false;
        try
        {
            lock (_gate)
            {
                if (finishReceive && !_disposed)
                {
                    ReleaseAckLocked();
                    _core.CollectAcknowledgedSends();
                    BumpSendEpochLocked();
                }

                if (_core.IsClosed)
                {
                    CollectClosedInbound(deferBulk, direct);
                }
                else
                {
                    bulkDone = CollectOpenInbound(wake, deferBulk, notify, direct, ref spare, ref bulkExtended);
                }
            }

            LastWakeCount = notify.Count;
            if (bulkDone is not null)
            {
                CompleteBulk(bulkDone, bulkExtended, resumeInline);
            }
        }
        finally
        {
            if (borrowedWake)
            {
                wake.Clear();
                if (Volatile.Read(ref _wakeIds) is null)
                {
                    Volatile.Write(ref _wakeIds, wake);
                }
            }

            if (spare is not null)
            {
                Interlocked.CompareExchange(ref _listenerSpare, spare, null);
            }
        }
    }

    private void CollectClosedInbound(List<ManagedQuicStream>? deferBulk, List<ManagedQuicStream.ReadOp> direct)
    {
        Volatile.Write(ref _alive, 0);
        if (deferBulk is not null)
        {
            for (int i = 0; i < deferBulk.Count; i++)
            {
                deferBulk[i].ClearBulkDeferred();
            }

            deferBulk.Clear();
        }

        lock (_streamsLock)
        {
            for (int i = 0; i < _streams.Count; i++)
            {
                _streams[i].MarkConnectionClosed(direct);
            }
        }
    }

    private List<BulkDone>? CollectOpenInbound(
        List<ulong> wake,
        List<ManagedQuicStream>? deferBulk,
        List<ManagedQuicStream> notify,
        List<ManagedQuicStream.ReadOp> direct,
        ref byte[]? spare,
        ref bool bulkExtended)
    {
        _core.DrainReadable(wake);
        List<BulkDone>? bulkDone = null;
        lock (_streamsLock)
        {
            for (int i = 0; i < wake.Count; i++)
            {
                if (!_streamsById.TryGetValue(wake[i], out ManagedQuicStream? stream))
                {
                    continue;
                }

                if (TakeInboundStream(stream, deferBulk, direct, ref spare, ref bulkDone, ref bulkExtended))
                {
                    continue;
                }

                notify.Add(stream);
            }
        }

        return bulkDone;
    }

    private bool TakeInboundStream(
        ManagedQuicStream stream,
        List<ManagedQuicStream>? deferBulk,
        List<ManagedQuicStream.ReadOp> direct,
        ref byte[]? spare,
        ref List<BulkDone>? bulkDone,
        ref bool bulkExtended)
    {
        // A parked small read is served here, so its owner never takes the gate for the rest of the frame.
        if (stream.MayTakePrePulledRead && TryPrePullLocked(stream, ref spare, direct))
        {
            return true;
        }

        if (!stream.MayTakeBulkHandoff)
        {
            return false;
        }

        if (deferBulk is not null)
        {
            if (stream.TryMarkBulkDeferred())
            {
                deferBulk.Add(stream);
            }

            return true;
        }

        if (!stream.TryBulkHandoff(out ManagedQuicStream.ReadOp? handed, out int handedCount, out bool grew))
        {
            return false;
        }

        if (grew)
        {
            bulkExtended = true;
        }

        if (handed is not null)
        {
            bulkDone ??= new List<BulkDone>(1);
            bulkDone.Add(new BulkDone(handed, handedCount));
        }

        return true;
    }

    internal bool FinishDeferredBulk(
        List<ManagedQuicStream> deferred,
        bool force,
        List<ManagedQuicStream> notify,
        List<ManagedQuicStream.ReadOp> direct)
    {
        if (deferred.Count == 0)
        {
            return false;
        }

        List<BulkDone>? done = null;
        bool extended = false;
        bool ran = false;
        lock (_gate)
        {
            if (!_disposed && !force && !AnyBulkDestinationFullLocked(deferred))
            {
                return false;
            }

            ran = true;
            if (_disposed || _core.IsClosed)
            {
                CloseDeferredLocked(deferred, direct);
            }
            else
            {
                HandoffDeferredLocked(deferred, notify, ref done, ref extended);
            }
        }

        if (done is not null)
        {
            CompleteBulk(done, extended);
        }
        else if (extended)
        {
            ScheduleFlush();
        }

        return ran;
    }

    private void CloseDeferredLocked(List<ManagedQuicStream> deferred, List<ManagedQuicStream.ReadOp> direct)
    {
        Volatile.Write(ref _alive, 0);
        for (int i = 0; i < deferred.Count; i++)
        {
            ManagedQuicStream stream = deferred[i];
            stream.ClearBulkDeferred();
            if (!_disposed)
            {
                stream.MarkConnectionClosed(direct);
            }
        }

        deferred.Clear();
    }

    private void HandoffDeferredLocked(List<ManagedQuicStream> deferred, List<ManagedQuicStream> notify, ref List<BulkDone>? done, ref bool extended)
    {
        lock (_streamsLock)
        {
            for (int i = 0; i < deferred.Count; i++)
            {
                ManagedQuicStream stream = deferred[i];
                stream.ClearBulkDeferred();
                if (!stream.TryBulkHandoff(out ManagedQuicStream.ReadOp? handed, out int handedCount, out bool grew))
                {
                    notify.Add(stream);
                    continue;
                }

                if (grew)
                {
                    extended = true;
                }

                if (handed is not null)
                {
                    done ??= new List<BulkDone>(deferred.Count);
                    done.Add(new BulkDone(handed, handedCount));
                }
            }

            deferred.Clear();
        }
    }

    /// <summary>True when a deferred bulk read already has enough bytes to fill its destination.</summary>
    internal bool DeferredBulkCanFill(List<ManagedQuicStream> deferred)
    {
        if (deferred.Count == 0)
        {
            return false;
        }

        lock (_gate)
        {
            return AnyBulkDestinationFullLocked(deferred);
        }
    }

    // Caller holds _gate. Takes _readGate per stream and never takes _streamsLock.
    private static bool AnyBulkDestinationFullLocked(List<ManagedQuicStream> deferred)
    {
        for (int i = 0; i < deferred.Count; i++)
        {
            if (deferred[i].BulkDestinationFull())
            {
                return true;
            }
        }

        return false;
    }

    private void CompleteBulk(List<BulkDone> done, bool extended, bool resumeInline = true)
    {
        for (int i = 0; i < done.Count; i++)
        {
            done[i].Operation.CompleteFromDelivery(done[i].Count, resumeInline);
            if (QuicPathCounters.Enabled)
            {
                QuicPathCounters.ReaderNotify();
            }
        }

        if (extended)
        {
            ScheduleFlush();
        }
    }

    internal void PublishInbound(List<ManagedQuicStream> notify, List<ManagedQuicStream.ReadOp> direct, bool resumeInline = true)
    {
        // A pre-pulled read already has its bytes in the destination, so it is completed on this thread instead of
        // queueing a pool item to run Step. The continuation is still published asynchronously.
        for (int i = 0; i < direct.Count; i++)
        {
            direct[i].CompletePrePulled(resumeInline);
        }

        if (notify.Count > 0)
        {
            DispatchInbound(notify, resumeInline);
        }
    }

    internal void SignalClosedHandshake()
    {
        if (_core.IsClosed && !_core.HandshakeComplete)
        {
            _handshake.TrySetException(new QuicException(QuicError.ConnectionAborted, (long)_core.CloseError, "The connection closed before the handshake completed (" + _core.HandshakeCloseDetail() + ")."));
        }
    }

    public void Dispose()
    {
        // The flag and the core change together under the gate. A listener that still tracks this
        // session sees the flag instead of driving a core whose keys are gone.
        List<ManagedQuicStream.ReadOp> wakes;
        TaskCompletionSource<bool>? flushIdle = null;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Volatile.Write(ref _disposedFlag, 1);
            Volatile.Write(ref _alive, 0);
            Volatile.Write(ref _pendingTransmit, 0);
            Volatile.Write(ref _sendRoomWaitCount, 0);
            DropDirtyLocked(new ObjectDisposedException(nameof(QuicConnectionSession)));
            wakes = new List<ManagedQuicStream.ReadOp>();
            lock (_streamsLock)
            {
                for (int i = 0; i < _streams.Count; i++)
                {
                    _streams[i].MarkConnectionClosed(wakes);
                }

                _streamShellCount = 0;
                _streamShells = null;
            }

            FailPeerWaiter();
            ReleaseStreamCreditWaiters();
            // A flush that already decided to wait on the actor must not outlive the session. SendGoAway and an open
            // tunnel's FlushAsync otherwise sit on _flushIdle after the socket is gone, and the connection task never
            // reaches the point that drops the inbound HTTP/3 count.
            flushIdle = _flushIdle;
            _flushIdle = null;
            Interlocked.Exchange(ref _actorState, ActorIdle);
        }

        flushIdle?.TrySetResult(true);

        ResumeSendPauses();

        for (int i = 0; i < wakes.Count; i++)
        {
            wakes[i].Wake();
        }

        Volatile.Read(ref _wake)?.Dispose();
        _peerStickyReg.Dispose();
        _stop.Cancel();
        _peerStopRegistration.Dispose();
        DisposeTransport();
        ReadOnlyMemory<byte>[]? cachedSlices = Interlocked.Exchange(ref _sliceCache, null);
        if (cachedSlices is not null)
        {
            ArrayPool<ReadOnlyMemory<byte>>.Shared.Return(cachedSlices);
        }

        lock (_gate)
        {
            _core.Dispose();
        }

        if (OwnedLoop is { } loop)
        {
            loop.NotifyDisposed();
        }

        Action? disposed = Interlocked.Exchange(ref _disposedObserver, null);
        if (disposed is not null)
        {
            try
            {
                disposed();
            }
            catch (Exception)
            {
                // The listener must not keep a disposed connection only because its removal callback failed.
            }
        }

        _stop.Dispose();
    }

    private void FaultIfAlive(CancellationToken cancellationToken)
    {
        if (!_disposed && !_core.IsClosed && !cancellationToken.IsCancellationRequested)
        {
            Close(QuicTransportFault);
        }
    }

    /// <summary>
    /// Closes this session after an unexpected timeout or flush fault. The timer path uses the same helper.
    /// Out of memory is left to the caller. A failed socket send stays with loss recovery. A disposed or cancelled
    /// fault while closing stays quiet; the same fault on an open session closes that connection.
    /// </summary>
    internal void CloseAfterFault(Exception exception)
    {
        // A failed socket send is loss: the packet stays in flight and loss recovery sends it again. On develop every
        // send path swallowed this socket error and kept the connection open.
        if (exception is SocketException)
        {
            return;
        }

        if (exception is OperationCanceledException or ObjectDisposedException && IsClosing)
        {
            return;
        }

        Volatile.Write(ref _lastFault, exception);

        try
        {
            FaultIfAlive(CancellationToken.None);
        }
        catch (Exception closeError) when (closeError is not OutOfMemoryException)
        {
            // Closing after a fault is best-effort. The session still wakes its streams.
        }

        try
        {
            if (!_disposed)
            {
                RequestFlush();
            }
        }
        catch (Exception closeError) when (closeError is not OutOfMemoryException)
        {
            // Closing after a fault is best-effort. The session is already marked closed.
        }

        try
        {
            NotifyStreams();
        }
        catch (Exception notifyError) when (notifyError is not OutOfMemoryException)
        {
            // A wake failure after a fault must not leave the timer or pool thread.
        }
    }

    private static readonly TimeSpan LoopShutdownTimeout = TimeSpan.FromSeconds(5);

    // A receive loop that ignores cancellation must not hang disposal. The bound is generous enough for a healthy
    // shutdown, and a timeout is swallowed so the caller can still release the session.
    internal static async Task AwaitLoopShutdownAsync(Task loop, TimeSpan timeout)
    {
        try
        {
            await loop.WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // The loop did not observe cancellation in time; disposal continues.
        }
    }

    internal Task WaitForSendIdle()
    {
        Task? wait = null;
        bool schedule = false;
        lock (_gate)
        {
            if (!_disposed
                && Volatile.Read(ref _actorState) == ActorIdle
                && (HasDirty || _core.HasPendingTransmit())
                && Interlocked.CompareExchange(ref _actorState, ActorScheduled, ActorIdle) == ActorIdle)
            {
                schedule = true;
            }

            if (Volatile.Read(ref _actorState) != ActorIdle)
            {
                _flushIdle ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                wait = _flushIdle.Task;
            }
        }

        if (schedule)
        {
            RescheduleActor();
        }

        return wait ?? Task.CompletedTask;
    }

    internal void StopSendingForTransportClose()
    {
        lock (_gate)
        {
            _transportStopped = true;
        }

        try
        {
            _stop.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The session was already disposed.
        }
    }

    internal async Task StopAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        DisposeTransport();
        if (_loop is not null)
        {
            try
            {
                await AwaitLoopShutdownAsync(_loop, LoopShutdownTimeout).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Stop already cancelled the receive loop.
            }
            catch (ObjectDisposedException)
            {
                // The transport is closed before the loop finishes.
            }
            catch (SocketException)
            {
                // A socket error during shutdown is the close itself.
            }
        }
    }

    private bool _transportDisposed;

    private void DisposeTransport()
    {
        if (_ownsTransport && !_transportDisposed)
        {
            _transportDisposed = true;
            _transport.Dispose();
        }
    }

    // Timers that are all due at once are handled in one pass. More back-to-back passes than this mean a stuck deadline.
    internal const int MaxImmediateTimeouts = 16;

    // A Windows receive that is already queued is taken on this thread. After this many in a row the loop yields, so one busy
    // connection does not keep the thread from a loss timer, cancellation, or other work. MsQuic inlines a short run the same way.
    private const int MaxInlineReceives = 64;

    internal static readonly TimeSpan StuckTimerRetry = TimeSpan.FromMilliseconds(1);

    /// <summary>
    ///     The application close code used when the receive path itself fails: the transport the connection reads from is
    ///     gone while the connection is neither closed nor disposing. RFC 9000 section 20.1 puts INTERNAL_ERROR at
    ///     <c>0x01</c>, which is what a peer should see when this endpoint can no longer carry its half of the connection.
    /// </summary>
    internal const long QuicTransportFault = 0x01;

    private const int MaxNoBufferRetries = 4;

    private const int DrainBufferBytes = 65536;

    private const int DrainSlices = 64;

    // One cached slice array per session. Exclusive turns already serialize drains, so the cache stays off a monitor.
    private ReadOnlyMemory<byte>[]? _sliceCache;

    private ReadOnlyMemory<byte>[] RentSlices()
    {
        ReadOnlyMemory<byte>[]? cached = Interlocked.Exchange(ref _sliceCache, null);
        return cached ?? ArrayPool<ReadOnlyMemory<byte>>.Shared.Rent(DrainSlices);
    }

    private void ReturnSlices(ReadOnlyMemory<byte>[] slices)
    {
        if (slices.Length == DrainSlices
            && Interlocked.CompareExchange(ref _sliceCache, slices, null) is null)
        {
            return;
        }

        ArrayPool<ReadOnlyMemory<byte>>.Shared.Return(slices);
    }

    // The most 1-RTT packets one drain seals before it drops the connection gate, so the receive loop can apply
    // acknowledgements while the next datagrams are sealed. 32 full-MTU packets stay inside the 64 KiB flight and\n    // drain buffers, so a bulk body leaves in one batched sendmmsg/GSO call instead of several.
    internal const int MaxPacketsPerDrain = 32;

    // A datagram never exceeds the transport maximum, which is below this. A batch stops here and the next round continues.
    private const int DrainRoom = 2048;

    // The most datagrams one wake of the client loop handles. The same bound as the listener batch and the Linux batch read.
    private const int MaxReceiveBatch = 32;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void DispatchInbound(List<ManagedQuicStream> streams, bool resumeInline = true)
    {
        List<ManagedQuicStream.ReadOp>? deferred = null;
        try
        {
            lock (_dispatchLock)
            {
                for (int i = 0; i < streams.Count; i++)
                {
                    streams[i].Notify(ref deferred, resumeInline);
                }
            }
        }
        finally
        {
            PublishDeferredInline(deferred);
        }
    }

    // Publishes inline continuations collected under _dispatchLock after the lock is released, so an opted-in
    // reader's origin write never runs under the dispatch lock.
    private static void PublishDeferredInline(List<ManagedQuicStream.ReadOp>? deferred)
    {
        if (deferred is null)
        {
            return;
        }

        for (int i = 0; i < deferred.Count; i++)
        {
            deferred[i].PublishDeferred();
        }
    }


    // The caller holds _gate. One clock reading and one StageReady cover the whole batch.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private int DrainHeld(ref byte[]? buffer, ReadOnlyMemory<byte>[] slices, out bool more, ref bool flightHeld)
    {
        more = false;
        if (_disposed)
        {
            return 0;
        }

        IngestDirtyLocked();
        DateTimeOffset now = TimeProvider.System.GetUtcNow();
        _core.PrepareTransmit(now);
        int count = 0;
        int budgetUsed = 0;
        _core.BeginSendBatch();
        try
        {
            while (count < MaxPacketsPerDrain)
            {
                DrainStep step = AppendDrain(slices, ref count, ref budgetUsed, ref flightHeld);
                if (step == DrainStep.More)
                {
                    more = true;
                    break;
                }

                if (step == DrainStep.Stop)
                {
                    break;
                }
            }
        }
        finally
        {
            _core.EndSendBatch();
        }

        if (count >= MaxPacketsPerDrain && _core.HasPendingTransmit())
            more = true;

        // A send in this drain can arm a loss deadline, and the receive loop reads the deadline without the gate.
        PublishNextTimeoutLocked();
        PublishPendingTransmitLocked();
        return count;
    }

    private enum DrainStep : byte
    {
        Stored,
        More,
        Stop,
    }

    private DrainStep AppendDrain(ReadOnlyMemory<byte>[] slices, ref int count, ref int budgetUsed, ref bool flightHeld)
    {
        int budget = DrainBufferBytes - budgetUsed;
        if (count == slices.Length || budget < DrainRoom)
        {
            return DrainStep.More;
        }

        if (!_core.PreviewTransmit(budget, out bool shared, out _))
        {
            return DrainStep.Stop;
        }

        int written = _core.DrainOne(budget, Span<byte>.Empty, out _, out ReadOnlyMemory<byte> slice, out bool aliased);
        if (written <= 0)
        {
            return DrainStep.Stop;
        }

        if (!aliased)
        {
            throw new InvalidOperationException("A drained packet must alias its staged buffer.");
        }

        slices[count] = slice;
        if (shared && !flightHeld)
        {
            _core.HoldFlight();
            flightHeld = true;
        }

        count++;
        budgetUsed += written;
        return DrainStep.Stored;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void ObserveHandshake()
    {
        PublishFastBidiLimit();
        if (_core.HandshakeComplete)
        {
            _handshake.TrySetResult(true);
        }
        else if (_core.IsClosed)
        {
            _handshake.TrySetException(new QuicException(QuicError.ConnectionAborted, (long)_core.CloseError, "The connection closed before the handshake completed (" + _core.HandshakeCloseDetail() + ")."));
        }
    }

    // Linux drains with recvmmsg(MSG_DONTWAIT) once a short run of any size has arrived, or when GRO already buffered a tail.
    // That call returns zero when the queue is empty, so it is not an FIONREAD and it does not wait. Windows skips Available
    // when the socket is already non-blocking and stops the ReceiveFrom on WouldBlock. The handshake is over before the run
    // that arms this: a drain on the first backlog stalled the cell.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool MoreDatagramsBuffered()
    {
        if (_udpTransport is not null)
        {
            return _udpTransport.HasBufferedDatagrams;
        }

        if (_uringTransport is not null)
        {
            return _uringTransport.HasBufferedDatagrams;
        }

        return _transport is IBatchReceiveUdpTransport batch && batch.HasBufferedDatagrams;
    }

    private readonly record struct ClientLoop
    {
        internal readonly bool ContinueLoop;
        internal readonly int Immediate;
        internal readonly int InlineCount;
        internal readonly ValueTask<UdpReceived> Carried;
        internal readonly bool HasCarried;
        internal readonly UdpReceived Received;

        internal ClientLoop(bool continueLoop, int immediate, int inlineCount, ValueTask<UdpReceived> carried, bool hasCarried, UdpReceived received = default)
        {
            ContinueLoop = continueLoop;
            Immediate = immediate;
            InlineCount = inlineCount;
            Carried = carried;
            HasCarried = hasCarried;
            Received = received;
        }
    }

    private static void MarkReceiveConsumed(ref bool hasCarried) => hasCarried = false;

    private async Task RunClientAsync(CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
        var wakes = new List<ManagedQuicStream>(8);
        // One slab for the handoff, reused across wakes: it is handed to a stream only when that stream takes it, so a wake
        // that serves nothing pays no rent and a wake that serves one read pays no rent either after the first.
        byte[]? spare = null;
        using var race = new QuicReceiveRace(cancellationToken);
        int immediate = 0;
        int inlineCount = 0;
        ValueTask<UdpReceived> carried = default;
        bool hasCarried = false;
        try
        {
            await FlushAsync(cancellationToken).ConfigureAwait(false);
            while (!cancellationToken.IsCancellationRequested)
            {
                NotifyStreamsIfClosed();
                if (!hasCarried)
                {
                    carried = PostClientReceive(buffer, ref inlineCount, cancellationToken);
                    hasCarried = true;
                }

                ClientLoop wait = await WaitForClientDatagramAsync(race, immediate, inlineCount, carried, cancellationToken).ConfigureAwait(false);
                immediate = wait.Immediate;
                inlineCount = wait.InlineCount;
                if (wait.ContinueLoop)
                {
                    continue;
                }

                try
                {
                    ValueTask<UdpReceived> pending = carried;
                    MarkReceiveConsumed(ref hasCarried);
                    ClientLoop taken = await TakeClientDatagramAsync(race, pending, inlineCount, cancellationToken).ConfigureAwait(false);
                    Volatile.Write(ref _receiveWaitForTest, 0);
                    immediate = taken.Immediate;
                    inlineCount = taken.InlineCount;
                    carried = taken.Carried;
                    hasCarried = taken.HasCarried;
                    ValueTask flush = AcceptClientDatagram(buffer, taken.Received, wakes, ref spare);
                    await FinishClientFlush(flush, cancellationToken).ConfigureAwait(false);
                }
                catch (SocketException) when (!cancellationToken.IsCancellationRequested)
                {
                    // A transient socket error retries the next receive.
                }
            }
        }
        catch (Exception error)
        {
            // The receive loop ends when the connection is cancelled; a socket error after cancel is the close itself.
            // Any other fault leaves the connection unable to read, so closing it makes that visible to every parked
            // reader instead of faulting this loop's task and hanging them.
            if (error is not OperationCanceledException and not SocketException)
            {
                CloseAfterFault(error);
            }
        }
        finally
        {
            // A receive still in flight owns the buffer. Returning it now would let the next renter observe that read.
            if (!hasCarried)
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            SignalClosedHandshake();
        }
    }

    // A close from the application side moves the closed flag but wakes nobody, and a wake path is what wakes the
    // readers parked on the streams. One volatile read stands in for the pass over the stream list that used to
    // run after every datagram and found nothing, because a wake already drained the readable set.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void NotifyStreamsIfClosed()
    {
        if (FastClosed)
        {
            NotifyStreams();
        }
    }

    private ValueTask FinishClientFlush(ValueTask flush, CancellationToken cancellationToken)
    {
        if (flush.IsCompletedSuccessfully)
        {
            flush.GetAwaiter().GetResult();
            return default;
        }

        if (flush.IsCompleted)
        {
            return AwaitFlush(flush, cancellationToken);
        }

        ObserveFlush(flush);
        return default;
    }

    private ValueTask<UdpReceived> PostClientReceive(byte[] buffer, ref int inlineCount, CancellationToken cancellationToken)
    {
        // The receive token is only the shutdown token. A timer must not cancel it: the cancelled
        // read drops a datagram the socket already queued. After a run of inline copies the next
        // post is overlapped, so this thread returns to the pool instead of keeping the connection.
        if (_udpTransport is not null)
        {
            bool inline = inlineCount < MaxInlineReceives;
            _udpTransport.InlineReceive = inline;
            if (!inline)
            {
                inlineCount = 0;
            }
        }

        return ReceiveTransport(buffer.AsMemory(0, 65536), cancellationToken);
    }

    private async Task<ClientLoop> WaitForClientDatagramAsync(
        QuicReceiveRace race,
        int immediate,
        int inlineCount,
        ValueTask<UdpReceived> carried,
        CancellationToken cancellationToken)
    {
        DateTimeOffset now = TimeProvider.System.GetUtcNow();
        TimeSpan? raceFor = DescribeClientDeadline(ref immediate, now, out bool timerDue);
        bool ready = race.Watching ? race.Ready : carried.IsCompleted;
        if (ready)
        {
            ApplyReadyClientTimer(timerDue, now);
            immediate = 0;
        }
        else if (timerDue && immediate < MaxImmediateTimeouts)
        {
            immediate++;
            TimeoutOrClose(now);
            RequestFlushOrClose();
            return new ClientLoop(true, immediate, inlineCount, carried, true);
        }
        else if (timerDue)
        {
            raceFor = StuckTimerRetry;
        }
        else
        {
            // The deadline is still ahead, so the delay from DescribeClientDeadline stays in raceFor.
            ready = false;
        }

        if (!ready)
        {
            Volatile.Write(ref _receiveWaitForTest, raceFor is null ? 1 : 2);
        }

        if (raceFor is TimeSpan raceDelay
            && !ready
            && !await race.WaitForReceiveAsync(carried, raceDelay, cancellationToken).ConfigureAwait(false)
            && !race.Ready
            && !DatagramPendingTransport())
        {
            Volatile.Write(ref _receiveWaitForTest, 0);
            TimeoutOrClose(TimeProvider.System.GetUtcNow());
            RequestFlushOrClose();
            return new ClientLoop(true, immediate, inlineCount, carried, true);
        }

        if (raceFor is not null || ready)
        {
            Volatile.Write(ref _receiveWaitForTest, 0);
        }

        return new ClientLoop(false, immediate, inlineCount, carried, true);
    }

    private TimeSpan? DescribeClientDeadline(ref int immediate, DateTimeOffset now, out bool timerDue)
    {
        timerDue = false;
        DateTimeOffset? due = NextTimeoutFast();
        if (due is not DateTimeOffset deadline)
        {
            return null;
        }

        TimeSpan delay = deadline - now;
        if (delay > TimeSpan.Zero)
        {
            immediate = 0;
            return delay;
        }

        timerDue = true;
        return null;
    }

    // The flush is only posted, so this thread has not been given back and the count of inline receives goes on.
    private void ApplyReadyClientTimer(bool timerDue, DateTimeOffset now)
    {
        if (timerDue)
        {
            // The read already finished, so it is taken below and the race is not armed. A deadline that is also due
            // still runs: a socket that always has a datagram would otherwise skip Timeout, and loss, acknowledgement,
            // and idle would stall for the whole burst. Timeout reads NextTimeout under the gate and does not cancel
            // the datagram already copied into the buffer.
            TimeoutOrClose(now);
            RequestFlushOrClose();
        }
    }

    private static async Task<ClientLoop> TakeClientDatagramAsync(
        QuicReceiveRace race,
        ValueTask<UdpReceived> pending,
        int inlineCount,
        CancellationToken cancellationToken)
    {
        bool useWatch = race.Watching;
        UdpReceived received;
        int immediate;
        if (!useWatch && pending.IsCompletedSuccessfully && !cancellationToken.IsCancellationRequested)
        {
            // The datagram is already in the buffer. Arming the race or awaiting would hop to the thread pool for a
            // result this thread already has. The overlapped post above is what yields the thread.
            inlineCount++;
            received = pending.GetAwaiter().GetResult();
            immediate = 0;
        }
        else
        {
            inlineCount = 0;
            if (useWatch)
            {
                // A callback from the previous receive can complete this wait while the receive just hooked is still
                // pending. GetResult on that operation throws, and the loop would stop reading.
                while (!race.Ready)
                {
                    await race.WaitReceiveOnlyAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            received = useWatch
                ? race.Take()
                : await pending.ConfigureAwait(false);
            immediate = 0;
        }

        if (OperatingSystem.IsLinux() && !ThreadFacts.IsThreadPoolThread)
        {
            // The datagram is already in the buffer. Linux completed that read on the shared poll
            // thread, and decrypting it there stalls every other socket on the same thread. One pool
            // hop puts this connection back beside the others and lets the poll thread wait again.
            await Task.Yield();
        }

        return new ClientLoop(false, immediate, inlineCount, default, false, received);
    }

    private ValueTask AcceptClientDatagram(byte[] buffer, UdpReceived received, List<ManagedQuicStream> wakes, ref byte[]? spare)
    {
#if QUIC_TRACE
        QuicTrace.Record(QuicTrace.TraceKind.RecvWake, LocalEndPoint.Port, 1);
#endif
        // Same stall seam as Handle: a test can keep this client from answering a datagram it has already read.
        HoldForTest?.Wait(TimeSpan.FromSeconds(30), _stop.Token);
        // The datagram that woke this wait, then whatever is already buffered behind it, are one batch under one lock.
        // The acknowledgement is released at the end of that lock, before the flush and before the next receive is posted,
        // so a batch never holds it into the next wake. Releasing after every datagram, and draining before the handshake
        // had finished, both stalled this loop; the drain stays dark until a short run has arrived.
        int queued = 0;
        int taken = CountClientDatagrams(ref queued);
        PathInfo path = CurrentPath();
        ValueTask flush;
        try
        {
            flush = HandleClientWake(buffer.AsSpan(0, received.Count), queued, path, TimeProvider.System.GetUtcNow(), wakes, ref spare);
        }
        finally
        {
            if (queued > 0)
            {
                ReleaseQueuedTransport();
            }
        }

        if (QuicPathCounters.Enabled)
        {
            QuicPathCounters.ClientPass(taken);
        }

        wakes.Clear();
#if QUIC_TRACE
        QuicTrace.Record(QuicTrace.TraceKind.RecvPassEnd, LocalEndPoint.Port, taken);
#endif
        return flush;
    }

    private int CountClientDatagrams(ref int queued)
    {
        int taken = 1;
        if (MoreDatagramsBuffered())
        {
            queued = ReceiveQueuedTransport(MaxReceiveBatch - 1);
            if (queued < 0)
            {
                queued = 0;
            }
        }

        if (queued > 0)
        {
            taken += queued;
        }

        return taken;
    }

    internal static PathInfo PathOf(IPEndPoint local, IPEndPoint remote)
    {
        return new PathInfo(local.Address.GetAddressBytes(), local.Port, remote.Address.GetAddressBytes(), remote.Port);
    }

    // One-thread turns sample the clock once. Owned writes reuse that sample instead of calling GetUtcNow per chunk.
    private DateTimeOffset WorkNow()
    {
        if (OwnedLoop is { } loop)
        {
            DateTimeOffset turn = loop.TurnNow;
            if (turn != default)
            {
                return turn;
            }
        }

        return TimeProvider.System.GetUtcNow();
    }

    internal long DefaultStreamErrorCode { get; set; }

    internal void Reset(ulong streamId, long errorCode, ulong finalSize)
    {
        lock (_gate)
        {
            CatchUpCoreBidi();
            _core.ResetStream(streamId, errorCode, finalSize);
            PublishNextTimeoutLocked();
        }
    }

    internal void StopSending(ulong streamId, long errorCode)
    {
        lock (_gate)
        {
            CatchUpCoreBidi();
            _core.StopSending(streamId, errorCode);
            PublishNextTimeoutLocked();
        }
    }

    internal CancellationToken StopToken => _stop.Token;

    internal int PendingPeerCount => Volatile.Read(ref _pendingPeerCount);

    /// <summary>
    /// Waits until the peer opens a stream. Returns streams in the order their first frame arrived,
    /// bidirectional and unidirectional together. Does not allocate a stream the peer has not opened.
    /// The steady state reuses one <see cref="PeerStreamWait"/> and, for a repeated caller token, one
    /// registration. A second waiter while one is already parked is still rejected.
    /// </summary>
    internal ValueTask<ulong> WaitPeerStreamAsync(CancellationToken cancellationToken, bool? resumeInline = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        bool inline = resumeInline ?? OwnedLoop is null;
        lock (_gate)
        {
            if (_disposed || _core.IsClosed)
            {
                throw PeerClosed();
            }

            if (_pendingPeer.Count > 0)
            {
                ulong ready = _pendingPeer.Dequeue();
                PublishPendingPeerCountLocked();
                return new ValueTask<ulong>(ready);
            }

            if (_peerWait.IsArmed)
            {
                throw new InvalidOperationException("A peer stream is already being accepted.");
            }

            bool connectionToken = cancellationToken.CanBeCanceled && cancellationToken.Equals(_stop.Token);
            if (!cancellationToken.CanBeCanceled || connectionToken || _peerStickyToken.Equals(cancellationToken))
            {
                _peerArmedStop = connectionToken;
                return _peerWait.Arm(inline);
            }
        }

        return AdoptStickyPeerWait(inline, cancellationToken);
    }

    /// <summary>How many times a new caller token took the reusable accept registration.</summary>
    internal int PeerStickyAdopts => _peerStickyAdopts;

    /// <summary>Test seam that runs after an accept id is dequeued and before the wait is completed.</summary>
    internal Action? AfterPeerAcceptDequeueForTest { get; set; }

    /// <summary>Completes the parked accept. Tests use this to start a second wait on the same token.</summary>
    internal bool CompletePeerAcceptForTest(ulong id, bool resumeInline = true)
    {
        lock (_gate)
        {
            if (!_peerWait.IsArmed)
            {
                return false;
            }

            _pendingPeer.Enqueue(id);
            PublishPendingPeerCountLocked();
            _peerArmedStop = false;
        }

        ulong dequeued = 0;
        bool have = false;
        lock (_gate)
        {
            if (_peerWait.IsArmed && _pendingPeer.Count > 0)
            {
                dequeued = _pendingPeer.Dequeue();
                PublishPendingPeerCountLocked();
                have = true;
            }
        }

        if (have)
        {
            AfterPeerAcceptDequeueForTest?.Invoke();
            if (!_peerWait.TryComplete(dequeued, resumeInline))
            {
                RequeuePeerAccept(dequeued);
            }
        }

        return true;
    }

    /// <summary>True while this thread holds the connection lock. Tests use this to prove accept resume is outside it.</summary>
    internal bool IsGateHeldByCurrentThread => Monitor.IsEntered(_gate);

    private ValueTask<ulong> AdoptStickyPeerWait(bool resumeInline, CancellationToken cancellationToken)
    {
        CancellationTokenRegistration registration = cancellationToken.UnsafeRegister(
            static state => ((QuicConnectionSession)state!).OnStickyPeerCancel(), this);
        lock (_gate)
        {
            if (_disposed || _core.IsClosed)
            {
                registration.Dispose();
                throw PeerClosed();
            }

            if (_pendingPeer.Count > 0)
            {
                registration.Dispose();
                ulong ready = _pendingPeer.Dequeue();
                PublishPendingPeerCountLocked();
                return new ValueTask<ulong>(ready);
            }

            if (_peerWait.IsArmed)
            {
                registration.Dispose();
                throw new InvalidOperationException("A peer stream is already being accepted.");
            }

            CancellationTokenRegistration previous = _peerStickyReg;
            _peerStickyReg = registration;
            _peerStickyToken = cancellationToken;
            _peerStickyAdopts++;
            _peerArmedStop = false;
            ValueTask<ulong> wait = _peerWait.Arm(resumeInline);
            if (cancellationToken.IsCancellationRequested)
            {
                _peerWait.TryCancel(cancellationToken);
            }

            previous.Dispose();
            return wait;
        }
    }

    private void OnStickyPeerCancel()
    {
        lock (_gate)
        {
            _peerWait.TryCancel(_peerStickyToken);
        }
    }

    private void OnPeerConnectionStop()
    {
        lock (_gate)
        {
            if (!_peerArmedStop)
            {
                return;
            }

            _peerArmedStop = false;
            _peerWait.TryCancel(_stop.Token);
        }
    }

    private void PublishPeerStreams()
    {
        // Queue only. Completing the wait here would resume the accept loop while _gate is held.
        while (_core.TryDequeuePeerOpened(out ulong id))
        {
            _pendingPeer.Enqueue(id);
        }

        PublishPendingPeerCountLocked();

        if (_core.IsClosed)
        {
            FailPeerWaiter();
        }
    }

    /// <summary>
    /// Completes a parked accept after <see cref="_gate"/> is released, so the accept loop can resume
    /// on this thread. Extra streams stay queued; the accept loop dequeues them without another wait.
    /// <paramref name="resumeInline"/> is false on the listener thread, where a certificate callback
    /// already runs and a request must not start.
    /// </summary>
    internal void FlushPeerAccept(bool? resumeInline = null)
    {
        if (Volatile.Read(ref _pendingPeerCount) == 0)
        {
            return;
        }

        ulong id = 0;
        bool have = false;
        lock (_gate)
        {
            if (_peerWait.IsArmed && _pendingPeer.Count > 0)
            {
                id = _pendingPeer.Dequeue();
                PublishPendingPeerCountLocked();
                _peerArmedStop = false;
                have = true;
            }
        }

        if (!have)
        {
            return;
        }

        if (_peerWait.TryComplete(id, resumeInline))
        {
            return;
        }

        // The wait was cancelled or failed after this id was dequeued. Put the id back so a later
        // accept still sees the stream the peer already opened.
        RequeuePeerAccept(id);
    }

    private void RequeuePeerAccept(ulong id)
    {

        lock (_gate)
        {
            var rest = new Queue<ulong>();
            rest.Enqueue(id);
            while (_pendingPeer.Count > 0)
            {
                rest.Enqueue(_pendingPeer.Dequeue());
            }

            while (rest.Count > 0)
            {
                _pendingPeer.Enqueue(rest.Dequeue());
            }

            PublishPendingPeerCountLocked();
        }
    }

    private void FailPeerWaiter()
    {
        _peerArmedStop = false;
        if (_peerWait.IsArmed)
        {
            _peerWait.TryFail(PeerClosed());
        }
    }

    private QuicException PeerClosed() =>
        new(
            QuicError.ConnectionAborted,
            (long)_core.CloseError,
            "The connection closed with error 0x" + _core.CloseError.ToString("x", System.Globalization.CultureInfo.InvariantCulture) + ".");

    internal readonly struct TransportParameterOptions
    {
        internal readonly ulong MaxStreamsBidi;
        internal readonly ulong MaxStreamsUni;
        internal readonly ulong IdleTimeoutMs;
        internal readonly ulong MaxDatagramFrameSize;
        internal readonly ulong AckDelayExponent;
        internal readonly byte[]? OriginalDestinationId;

        internal TransportParameterOptions(
            ulong maxStreamsBidi = 16,
            ulong maxStreamsUni = 16,
            ulong idleTimeoutMs = 0,
            ulong maxDatagramFrameSize = 0,
            ulong ackDelayExponent = 3,
            byte[]? originalDestinationId = null)
        {
            MaxStreamsBidi = maxStreamsBidi;
            MaxStreamsUni = maxStreamsUni;
            IdleTimeoutMs = idleTimeoutMs;
            MaxDatagramFrameSize = maxDatagramFrameSize;
            AckDelayExponent = ackDelayExponent;
            OriginalDestinationId = originalDestinationId;
        }
    }

    internal static byte[] Parameters(bool client, byte[] localId) =>
        Parameters(client, localId, new TransportParameterOptions(16, 16, 0, 0, 3, null));

    internal static byte[] Parameters(bool client, byte[] localId, in TransportParameterOptions options)
    {
        var parameters = new QuicTransportParameters
        {
            InitialSourceConnectionId = localId,
            AckDelayExponent = options.AckDelayExponent,
            MaxIdleTimeout = options.IdleTimeoutMs,
            InitialMaxData = QuicFlow.ReceiveWindowBytes,
            InitialMaxStreamDataBidiLocal = QuicFlow.ReceiveWindowBytes,
            InitialMaxStreamDataBidiRemote = QuicFlow.ReceiveWindowBytes,
            InitialMaxStreamDataUni = QuicFlow.ReceiveWindowBytes,
            InitialMaxStreamsBidi = options.MaxStreamsBidi,
            InitialMaxStreamsUni = options.MaxStreamsUni,
            MaxDatagramFrameSize = options.MaxDatagramFrameSize,
        };
        if (!client)
        {
            parameters.OriginalDestinationConnectionId = options.OriginalDestinationId ?? localId;
        }

        byte[] buffer = new byte[512];
        int written = QuicTransportParametersCodec.Write(parameters, buffer);
        return buffer[..written];
    }

    internal static byte[] NewConnectionId()
    {
        byte[] id = new byte[ConnectionIdLength];
        RandomNumberGenerator.Fill(id);
        return id;
    }

    internal static string[]? ProtocolNames(IList<SslApplicationProtocol>? protocols)
    {
        if (protocols is null || protocols.Count == 0)
        {
            return null;
        }

        var names = new string[protocols.Count];
        for (int i = 0; i < protocols.Count; i++)
        {
            names[i] = protocols[i].ToString();
        }

        return names;
    }

    internal static void RejectFips(bool allow)
    {
        if (FipsEnvironment.IsEnabled() && !allow && !FipsEnvironment.OverrideIsSet())
        {
            throw new QuicException(
                QuicError.ConnectionRefused,
                null,
                "The managed QUIC stack is disabled while FIPS mode is on. Set AllowManagedStackUnderFips or TITANIUM_MANAGED_STACK_FIPS_OVERRIDE=1.");
        }
    }

    private readonly struct BulkDone(ManagedQuicStream.ReadOp operation, int count)
    {
        internal ManagedQuicStream.ReadOp Operation { get; } = operation;

        internal int Count { get; } = count;
    }

    private readonly struct WriteSignal(ManagedQuicStream stream, Exception? error)
    {
        internal ManagedQuicStream Stream { get; } = stream;

        internal Exception? Error { get; } = error;
    }

}

/// <summary>
/// A small fixed pool of send reactor threads shared by every connection. A sustained send hands its actor turns and
/// posted flushes to this pool instead of starting a dedicated thread per connection, so the thread count stays
/// bounded no matter how many connections are sending at once.
/// </summary>
internal sealed class SendReactorPool : ReactorPoolBase<QuicConnectionSession>
{
    private static readonly SendReactorPool Instance = new();

    private SendReactorPool()
        : base("Titanium.Quic.SendReactor")
    {
    }

    /// <summary>Test hook. The fixed number of reactor threads in the shared pool.</summary>
    internal static int ThreadCountForTest => Instance.ThreadCount;

    /// <summary>Test hook. Reactor threads currently parked waiting for work.</summary>
    internal static int ParkedForTest => Instance.ParkedCount;

    internal static void Enqueue(QuicConnectionSession session) => Instance.EnqueueItem(session);

    protected override void Process(QuicConnectionSession item) => item.RunSendReactorDrain();
}
