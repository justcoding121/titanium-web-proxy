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

    private readonly QuicConnectionCore _core;

    private readonly IUdpPacketTransport _transport;

    private readonly bool _ownsTransport;

    private readonly CancellationTokenSource _stop = new();

    private readonly TaskCompletionSource<bool> _handshake = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly List<ManagedQuicStream> _streams = [];

    // The same streams by id, so a wake for one stream finds it without a scan of every stream the connection carries.
    private readonly Dictionary<ulong, ManagedQuicStream> _streamsById = [];

    private readonly Queue<ulong> _pendingPeer = new();

    private TaskCompletionSource<ulong>? _peerAccept;

    private Task? _loop;

    private bool _disposed;

    internal QuicConnectionSession(QuicConnectionCore core, IUdpPacketTransport transport, IPEndPoint local, IPEndPoint remote, bool ownsTransport)
    {
        _core = core;
        _transport = transport;
        LocalEndPoint = local;
        RemoteEndPoint = remote;
        _ownsTransport = ownsTransport;
    }

    internal IPEndPoint LocalEndPoint { get; }

    internal IPEndPoint RemoteEndPoint { get; private set; }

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

    /// <summary>Describes the connection close state for test diagnostics.</summary>
    internal string CloseDiagnostics()
    {
        lock (_gate)
        {
            return "closed=" + _core.IsClosed
                + " error=0x" + _core.CloseError.ToString("x", System.Globalization.CultureInfo.InvariantCulture)
                + " statelessReset=" + _core.ClosedByStatelessReset
                + " detail=" + _core.HandshakeCloseDetail();
        }
    }

    internal void StartClientLoop() => _loop = RunClientAsync(_stop.Token);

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
    /// connection's datagram take a long time, so it can prove the listener reads the next datagram meanwhile.
    /// </summary>
    internal SemaphoreSlim? HoldForTest { get; set; }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void Handle(ReadOnlySpan<byte> datagram, in PathInfo path, DateTimeOffset now, bool holdAcknowledgement = false)
    {
        // Test hook: a stalled worker. See HoldForTest.
        HoldForTest?.Wait(TimeSpan.FromSeconds(30));
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (holdAcknowledgement)
            {
                _core.HoldAcknowledgement();
            }

            _core.HandleDatagram(now, datagram, path);
            ObserveHandshake();
            PublishPeerStreams();
            ReleaseStreamCreditWaitersIfRaised();
            if (!_pathProbeDone)
            {
                _pathProbeBytes += datagram.Length;
                AdvancePathMtu();
            }
        }
    }

    // The search for a larger datagram starts when the handshake is done and runs on the acknowledgements that come back, one probe at a time. The
    // transport names the largest size it may try (zero for none), so a path that cannot take more than the base size is never probed.
    private int _pathProbeLimit = -1;

    private bool _pathProbeCapped;

    // The search waits for a connection that moves data. A handshake that closes, or a few small exchanges, never pays for a probe.
    private long _pathProbeBytes;

    private const long PathProbeAfterBytes = 32 * 1024;

    private bool _pathProbeDone;

    private void AdvancePathMtu()
    {
        if (_pathProbeLimit < 0)
        {
            _pathProbeLimit = _transport.PathProbeLimit;
        }

        if (_pathProbeLimit == 0 || _core.IsClosed)
        {
            _pathProbeDone = true;
            return;
        }

        if (!_core.HandshakeComplete || _pathProbeBytes < PathProbeAfterBytes)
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
    internal void ReleaseAcknowledgement()
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                _core.ReleaseAcknowledgement();
            }
        }
    }

    /// <summary>Raises the flow-control window after the application read. Returns true when credit was staged and needs a flush.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool ExtendReadWindow(ulong streamId, long consumed)
    {
        lock (_gate)
        {
            if (!_core.TryExtendReadWindow(streamId, consumed, out ulong streamLimit, out ulong connectionLimit))
            {
                return false;
            }

            _core.GrantStreamCredit(streamId, streamLimit, connectionLimit);
            return true;
        }
    }

    internal bool TakePendingHello(out string serverName)
    {
        lock (_gate)
        {
            serverName = _core.PendingServerName;
            return _core.PendingHello;
        }
    }

    /// <summary>True while the core has a client hello waiting for the certificate callback.</summary>
    internal bool HasPendingHello
    {
        get
        {
            lock (_gate)
            {
                return _core.PendingHello;
            }
        }
    }

    internal bool EarlyDataAccepted => _core.EarlyDataAccepted;

    internal bool EarlyDataLacksForwardSecrecy => _core.EarlyDataLacksForwardSecrecy;

    internal void ApplyEarlyData(QuicEarlyDataSession session, ReadOnlySpan<byte> payload, bool fingerprintProfile) =>
        session.Apply(_core, payload, fingerprintProfile);

    internal void DisableEarlyData() => _core.DisableEarlyData();

    internal bool CompleteHello(X509Certificate2 certificate, string[]? applicationProtocols = null)
    {
        lock (_gate)
        {
            bool completed = _core.CompleteHello(certificate, applicationProtocols);
            ObserveHandshake();
            return completed;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void Timeout(DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (_core.NextTimeout() is DateTimeOffset due && due <= now)
            {
                _core.HandleTimeout(now);
                ObserveHandshake();
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal DateTimeOffset? NextTimeout()
    {
        lock (_gate)
        {
            return _disposed ? null : _core.NextTimeout();
        }
    }

    internal void Close(long errorCode)
    {
        lock (_gate)
        {
            _core.Close(errorCode < 0 ? 0 : (ulong)errorCode);
            FailPeerWaiter();
            ReleaseStreamCreditWaiters();
        }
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
            if (_core.TryAllocateLocal(type == QuicStreamType.Unidirectional, out ulong allocated))
            {
                id = (long)allocated;
                return true;
            }
        }

        id = 0;
        return false;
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

            if (_core.TryAllocateLocal(unidirectional, out ulong allocated))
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

                if (_core.TryAllocateLocal(unidirectional, out ulong allocated))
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

                waiter = slot!;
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

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal int CopyDelivered(ulong streamId, long offset, Span<byte> destination)
    {
        lock (_gate)
        {
            return _core.CopyDelivered(streamId, offset, destination);
        }
    }

    /// <summary>
    /// Copies what the stream has delivered at <paramref name="offset"/> and, when it copied any, extends the flow-control window for the
    /// new offset, all under one acquisition of the connection gate. A read takes this instead of <see cref="CopyDelivered"/> followed by
    /// <see cref="ExtendReadWindow"/> so the steady read pays one gate instead of two. <paramref name="extended"/> is the value
    /// <see cref="ExtendReadWindow"/> would return. When nothing was delivered, <paramref name="readClosed"/> and
    /// <paramref name="closed"/> are what <see cref="IsStreamReadClosed"/> and <see cref="IsClosed"/> would return, so the parking path does
    /// not take the gate again for two booleans.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal int CopyDeliveredAndExtend(
        ulong streamId, long offset, Span<byte> destination, out long newOffset, out bool extended, out bool readClosed, out bool closed)
    {
        newOffset = offset;
        extended = false;
        readClosed = false;
        closed = false;
        lock (_gate)
        {
            int count = _core.CopyDelivered(streamId, offset, destination);
            if (count > 0)
            {
                newOffset = offset + count;
                if (_core.TryExtendReadWindow(streamId, newOffset, out ulong streamLimit, out ulong connectionLimit))
                {
                    _core.GrantStreamCredit(streamId, streamLimit, connectionLimit);
                    extended = true;
                }

                return count;
            }

            readClosed = _core.IsStreamReadClosed(streamId, offset);
            closed = _core.IsClosed;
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
        }
    }

    internal void Finish(ulong streamId)
    {
        lock (_gate)
        {
            _core.ObserveTime(TimeProvider.System.GetUtcNow());
            _core.FinishStream(streamId);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void Send(ulong streamId, ReadOnlySpan<byte> data)
    {
        lock (_gate)
        {
            if (_core.IsClosed)
            {
                string why = _core.ClosedByStatelessReset
                    ? "a stateless reset"
                    : "error 0x" + _core.CloseError.ToString("x", System.Globalization.CultureInfo.InvariantCulture);
                throw new QuicException(QuicError.ConnectionAborted, (long)_core.CloseError, "The connection closed with " + why + ".");
            }

            _core.ObserveTime(TimeProvider.System.GetUtcNow());
            int queued = _core.SendStream(streamId, data);
            _pathProbeBytes += queued;
            if (queued != data.Length && !_core.StreamSendBlocked)
            {
                throw new QuicException(QuicError.InternalError, null, "The stream did not accept the write.");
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
        lock (_gate)
        {
            if (_core.IsClosed)
            {
                string why = _core.ClosedByStatelessReset
                    ? "a stateless reset"
                    : "error 0x" + _core.CloseError.ToString("x", System.Globalization.CultureInfo.InvariantCulture);
                throw new QuicException(QuicError.ConnectionAborted, (long)_core.CloseError, "The connection closed with " + why + ".");
            }

            _core.ObserveTime(TimeProvider.System.GetUtcNow());
            int queued = _core.SendStream(streamId, data, completeWrites);
            _pathProbeBytes += queued;
            if (queued != data.Length && !_core.StreamSendBlocked)
            {
                throw new QuicException(QuicError.InternalError, null, "The stream did not accept the write.");
            }
        }
    }

    // A flush with nothing queued is the common case after a datagram. The first drain runs here, so that case never
    // builds an async state machine, and the state machine only starts once there is a datagram to send.
    internal ValueTask FlushAsync()
    {
        byte[]? buffer = null;
        ReadOnlyMemory<byte>[]? slices = null;
        int count;
        bool more;
        bool flightHeld = false;
        lock (_gate)
        {
            if (_disposed || !_core.HasPendingTransmit())
            {
                return default;
            }

            slices = ArrayPool<ReadOnlyMemory<byte>>.Shared.Rent(DrainSlices);
            try
            {
                count = DrainHeld(ref buffer, slices, out more, ref flightHeld);
            }
            catch
            {
                ReturnDrainBuffers(buffer, slices, slices.Length);
                if (flightHeld)
                {
                    _core.EndFlightSend();
                }

                throw;
            }

            if (count == 0)
            {
                ReturnDrainBuffers(buffer, slices, 0);
                if (flightHeld)
                {
                    _core.EndFlightSend();
                }

                return default;
            }
        }

        return FlushQueuedAsync(buffer, slices, count, more, flightHeld);
    }

    private async ValueTask FlushQueuedAsync(byte[]? buffer, ReadOnlyMemory<byte>[] slices, int count, bool more, bool flightHeld)
    {
        int high = count;
        try
        {
            while (true)
            {
#if QUIC_TRACE
                QuicTrace.Record(QuicTrace.TraceKind.SendBegin, LocalEndPoint.Port, count);
#endif
                if (count == 1)
                {
                    await _transport.SendAsync(slices[0], RemoteEndPoint, _stop.Token).ConfigureAwait(false);
                }
                else
                {
                    await _transport.SendBatchAsync(slices.AsMemory(0, count), RemoteEndPoint, _stop.Token).ConfigureAwait(false);
                }

#if QUIC_TRACE
                QuicTrace.Record(QuicTrace.TraceKind.SendEnd, LocalEndPoint.Port, count);
#endif

                if (!more)
                {
                    return;
                }

                count = Drain(ref buffer, slices, out more, ref flightHeld);
                if (count > high)
                {
                    high = count;
                }

                if (count == 0)
                {
                    return;
                }
            }
        }
        finally
        {
            ReturnDrainBuffers(buffer, slices, high);
            if (flightHeld)
            {
                lock (_gate)
                {
                    _core.EndFlightSend();
                }
            }
        }
    }

    private static void ReturnDrainBuffers(byte[]? buffer, ReadOnlyMemory<byte>[] slices, int count)
    {
        // Datagrams are ciphertext. Only the slots this flush wrote keep a reference, so only those are cleared.
        if ((uint)count > (uint)slices.Length)
        {
            count = slices.Length;
        }

        if (count > 0)
        {
            slices.AsSpan(0, count).Clear();
        }

        ArrayPool<ReadOnlyMemory<byte>>.Shared.Return(slices);
        if (buffer is not null)
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal void AddStream(ManagedQuicStream stream)
    {
        lock (_gate)
        {
            _streams.Add(stream);
            _streamsById[(ulong)stream.Id] = stream;
        }
    }

    // A stream that is disposed, or whose connection is gone, has no reader left to wake. Leaving it in the list made
    // NotifyStreams walk every stream the connection had ever accepted, and the array copy that goes with it, on every
    // datagram: at tens of thousands of requests per second that is thousands of dead streams per connection.
    internal void RetireStream(ManagedQuicStream stream)
    {
        lock (_gate)
        {
            var id = (ulong)stream.Id;
            if (_streamsById.TryGetValue(id, out ManagedQuicStream? mapped) && ReferenceEquals(mapped, stream))
            {
                _streamsById.Remove(id);
            }

            for (int i = 0; i < _streams.Count; i++)
            {
                if (ReferenceEquals(_streams[i], stream))
                {
                    _streams.RemoveAt(i);
                    return;
                }
            }
        }
    }

    /// <summary>Test hook. The number of streams a <see cref="NotifyStreams"/> pass would walk.</summary>
    internal int NotifyStreamCount
    {
        get
        {
            lock (_gate)
            {
                return _streams.Count;
            }
        }
    }

    // One pass's scratch. A NotifyStreams can run on the listener's thread and on a flush continuation at once, so the
    // buffers are rented per call and one is kept for the common single-caller case, as the array copy used to be.
    private List<ManagedQuicStream>? _wakeTargets;

    private List<ulong>? _wakeIds;

    /// <summary>Test hook. How many bidirectional streams this endpoint may still open on the peer's current credit.</summary>
    internal ulong PeerBidirectionalStreamCreditForTest()
    {
        lock (_gate)
        {
            return _core.PeerBidirectionalStreamLimit;
        }
    }

    /// <summary>Test hook. The number of reader wakes the most recent <see cref="NotifyStreams"/> performed.</summary>
    internal int LastWakeCount { get; private set; }

    /// <summary>
    /// Wakes the readers that have work. Only the streams a datagram made readable, read-closed, or reset are woken, not every
    /// stream the connection has carried: on one shared origin connection at concurrency 64 this was 64 wakes per datagram,
    /// about 2.5 million thread-pool work items a second for 8.5 thousand requests a second (the origin-leg c=64 cliff).
    /// A closed connection still wakes every stream, because each parked read has to observe the close.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void NotifyStreams()
    {
        List<ManagedQuicStream>? targets = Interlocked.Exchange(ref _wakeTargets, null);
        List<ulong>? wake = Interlocked.Exchange(ref _wakeIds, null);
        targets ??= new List<ManagedQuicStream>(8);
        wake ??= new List<ulong>(8);
        targets.Clear();
        wake.Clear();
        try
        {
            lock (_gate)
            {
                if (_core.IsClosed)
                {
                    for (int i = 0; i < _streams.Count; i++)
                    {
                        targets.Add(_streams[i]);
                    }
                }
                else
                {
                    _core.DrainReadable(wake);
                    for (int i = 0; i < wake.Count; i++)
                    {
                        ManagedQuicStream? stream = FindStream(wake[i]);
                        if (stream is not null)
                        {
                            targets.Add(stream);
                        }
                    }
                }
            }

            LastWakeCount = targets.Count;
            // Every wake runs on the pool, so the stream's own lock is never taken while the connection gate is held.
            for (int i = 0; i < targets.Count; i++)
            {
                targets[i].Notify();
            }
        }
        finally
        {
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
        }
    }

    private ManagedQuicStream? FindStream(ulong streamId) =>
        _streamsById.TryGetValue(streamId, out ManagedQuicStream? stream) ? stream : null;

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
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            FailPeerWaiter();
            ReleaseStreamCreditWaiters();
        }

        _stop.Cancel();
        DisposeTransport();
        lock (_gate)
        {
            _core.Dispose();
        }

        _stop.Dispose();
    }

    internal async Task StopAsync()
    {
        _stop.Cancel();
        DisposeTransport();
        if (_loop is not null)
        {
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (SocketException)
            {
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

    internal static readonly TimeSpan StuckTimerRetry = TimeSpan.FromMilliseconds(1);

    private const int DrainBufferBytes = 65536;

    private const int DrainSlices = 64;

    // A datagram never exceeds the transport maximum, which is below this. A batch stops here and the next round continues.
    private const int DrainRoom = 2048;

    // The most datagrams one wake of the client loop handles. The same bound as the listener batch and the Linux batch read.
    private const int MaxReceiveBatch = 32;

    /// <summary>Polls datagrams into slices. <paramref name="more"/> is true when the batch stopped for space.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private int Drain(ref byte[]? buffer, ReadOnlyMemory<byte>[] slices, out bool more, ref bool flightHeld)
    {
        lock (_gate)
        {
            return DrainHeld(ref buffer, slices, out more, ref flightHeld);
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

        DateTimeOffset now = TimeProvider.System.GetUtcNow();
        _core.PrepareTransmit(now);
        int count = 0;
        int budgetUsed = 0;
        int copyAt = 0;
        while (true)
        {
            int budget = DrainBufferBytes - budgetUsed;
            if (count == slices.Length || budget < DrainRoom)
            {
                more = true;
                break;
            }

            if (!_core.PreviewTransmit(budget, out bool shared, out _))
            {
                break;
            }

            Span<byte> copyDest = Span<byte>.Empty;
            if (!shared)
            {
                buffer ??= ArrayPool<byte>.Shared.Rent(DrainBufferBytes);
                copyDest = buffer.AsSpan(copyAt);
            }

            int written = _core.DrainOne(budget, copyDest, out _, out ReadOnlyMemory<byte> slice, out bool aliased);
            if (written <= 0)
            {
                break;
            }

            if (aliased)
            {
                slices[count] = slice;
                if (!flightHeld)
                {
                    _core.HoldFlight();
                    flightHeld = true;
                }
            }
            else
            {
                slices[count] = buffer!.AsMemory(copyAt, written);
                copyAt += written;
            }

            count++;
            budgetUsed += written;
        }

        return count;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void ObserveHandshake()
    {
        if (_core.HandshakeComplete)
        {
            _handshake.TrySetResult(true);
        }
        else if (_core.IsClosed)
        {
            _handshake.TrySetException(new QuicException(QuicError.ConnectionAborted, (long)_core.CloseError, "The connection closed before the handshake completed (" + _core.HandshakeCloseDetail() + ")."));
        }
    }

    // Linux: only datagrams recvmmsg already buffered. Windows and macOS drain only after the socket has taken a run of
    // datagrams, so a handshake never rents the batch or issues ReceiveFrom. A bulk connection crosses that run in warm-up.
    // OperatingSystem.IsLinux is a constant for the JIT, so the Linux build keeps the batch handoff it had.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool MoreDatagramsBuffered()
    {
        if (_transport is not UdpSocketTransport udp)
        {
            return false;
        }

        if (OperatingSystem.IsLinux())
        {
            return udp.LinuxBatchPending;
        }

        return udp.PlainDrainArmed && udp.DatagramPending;
    }

    private async Task RunClientAsync(CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
        using var race = new QuicReceiveRace(cancellationToken);
        int immediate = 0;
        ValueTask<UdpReceived> carried = default;
        bool hasCarried = false;
        try
        {
            await FlushAsync().ConfigureAwait(false);
            while (!cancellationToken.IsCancellationRequested)
            {
                NotifyStreams();
                DateTimeOffset now = TimeProvider.System.GetUtcNow();
                DateTimeOffset? due = NextTimeout();
                TimeSpan? armed = null;
                bool timerDue = false;
                if (due is DateTimeOffset deadline)
                {
                    TimeSpan delay = deadline - now;
                    if (delay > TimeSpan.Zero)
                    {
                        immediate = 0;
                        armed = delay;
                    }
                    else
                    {
                        timerDue = true;
                    }
                }

                // The receive token is only the shutdown token. A timer must not cancel it: the cancelled
                // read drops a datagram the socket already queued.
                if (!hasCarried)
                {
                    carried = _transport.ReceiveAsync(buffer.AsMemory(0, 65536), cancellationToken);
                    hasCarried = true;
                }

                TimeSpan? raceFor = null;
                if (carried.IsCompleted)
                {
                    // The read already finished. Take it before any timer.
                    immediate = 0;
                }
                else if (timerDue)
                {
                    if (immediate < MaxImmediateTimeouts)
                    {
                        // The core moves its next deadline past now, so the next pass reads a future one.
                        // The receive stays posted, so a datagram that arrives during the timeout is taken next.
                        immediate++;
                        Timeout(now);
                        await FlushAsync().ConfigureAwait(false);
                        continue;
                    }

                    // A deadline that never advances would spin here. The receive stays posted.
                    raceFor = StuckTimerRetry;
                }
                else if (armed is not null)
                {
                    raceFor = armed;
                }

                if (raceFor is TimeSpan raceDelay)
                {
                    Task<UdpReceived> posted = carried.AsTask();
                    carried = new ValueTask<UdpReceived>(posted);
                    if (!await race.DataArrivedFirstAsync(posted, raceDelay, cancellationToken).ConfigureAwait(false)
                        && !posted.IsCompleted
                        && !_transport.DatagramPending)
                    {
                        Timeout(TimeProvider.System.GetUtcNow());
                        await FlushAsync().ConfigureAwait(false);
                        continue;
                    }
                }

                try
                {
                    ValueTask<UdpReceived> pending = carried;
                    carried = default;
                    hasCarried = false;
                    UdpReceived received = await pending.ConfigureAwait(false);
                    immediate = 0;
#if QUIC_TRACE
                    QuicTrace.Record(QuicTrace.TraceKind.RecvWake, LocalEndPoint.Port, 1);
#endif
                    // The datagram that woke this wait, then whatever is already buffered behind it, are one batch. The hold is the listener's:
                    // one release acknowledges them together when the threshold is met. One notification for the batch, so a datagram that
                    // delivered no stream bytes does not wake a reader of its own.
                    // Linux has already read the queue: ReceiveAsync's recvmmsg left the tail in the batch, and the next receive returns it
                    // with no syscall. Probing DatagramPending here is FIONREAD on every wake. That ioctl takes the UDP receive-queue lock
                    // and stalls the GRO softirq, which is a whole-cell tail on a path whose listener already batches. Windows and macOS
                    // drain only after a run of datagrams on that socket. A handshake never reaches it, so it does not rent a batch
                    // or call ReceiveFrom. Linux GRO keeps its own full-size history and is not this check.
                    int taken = 1;
                    PathInfo path = CurrentPath();
                    try
                    {
                        Handle(buffer.AsSpan(0, received.Count), path, TimeProvider.System.GetUtcNow(), holdAcknowledgement: true);
                        while (taken < MaxReceiveBatch && !cancellationToken.IsCancellationRequested && MoreDatagramsBuffered())
                        {
                            int queued = _transport.ReceiveQueued(MaxReceiveBatch - taken);
                            if (queued <= 0)
                            {
                                break;
                            }

                            try
                            {
                                for (int i = 0; i < queued; i++)
                                {
                                    Handle(_transport.QueuedDatagram(i), path, TimeProvider.System.GetUtcNow(), holdAcknowledgement: true);
                                }
                            }
                            finally
                            {
                                _transport.ReleaseQueued();
                            }

                            taken += queued;
                        }
                    }
                    finally
                    {
                        ReleaseAcknowledgement();
                    }

                    if (QuicPathCounters.Enabled)
                    {
                        QuicPathCounters.ClientPass(taken);
                    }

                    NotifyStreams();
                    await FlushAsync().ConfigureAwait(false);
#if QUIC_TRACE
                    QuicTrace.Record(QuicTrace.TraceKind.RecvPassEnd, LocalEndPoint.Port, taken);
#endif
                }
                catch (SocketException) when (!cancellationToken.IsCancellationRequested)
                {
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SocketException)
        {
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

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static PathInfo PathOf(IPEndPoint local, IPEndPoint remote)
    {
        return new PathInfo(local.Address.GetAddressBytes(), local.Port, remote.Address.GetAddressBytes(), remote.Port);
    }

    internal long DefaultStreamErrorCode { get; set; }

    internal void Reset(ulong streamId, long errorCode, ulong finalSize)
    {
        lock (_gate)
        {
            _core.ResetStream(streamId, errorCode, finalSize);
        }
    }

    internal void StopSending(ulong streamId, long errorCode)
    {
        lock (_gate)
        {
            _core.StopSending(streamId, errorCode);
        }
    }

    /// <summary>
    /// Waits until the peer opens a stream. Returns streams in the order their first frame arrived,
    /// bidirectional and unidirectional together. Does not allocate a stream the peer has not opened.
    /// </summary>
    internal ValueTask<ulong> WaitPeerStreamAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TaskCompletionSource<ulong> waiter;
        lock (_gate)
        {
            if (_disposed || _core.IsClosed)
            {
                throw PeerClosed();
            }

            if (_pendingPeer.Count > 0)
            {
                return new ValueTask<ulong>(_pendingPeer.Dequeue());
            }

            if (_peerAccept is not null)
            {
                throw new InvalidOperationException("A peer stream is already being accepted.");
            }

            waiter = new TaskCompletionSource<ulong>(TaskCreationOptions.RunContinuationsAsynchronously);
            _peerAccept = waiter;
        }

        if (!cancellationToken.CanBeCanceled)
        {
            return new ValueTask<ulong>(waiter.Task);
        }

        return WaitPeerCancelledAsync(waiter, cancellationToken);
    }

    private async ValueTask<ulong> WaitPeerCancelledAsync(TaskCompletionSource<ulong> waiter, CancellationToken cancellationToken)
    {
        await using CancellationTokenRegistration registration = cancellationToken.UnsafeRegister(
            static state =>
            {
                var pair = (Pair)state!;
                pair.Session.CancelPeerAccept(pair.Waiter);
            },
            new Pair(this, waiter));
        if (cancellationToken.IsCancellationRequested)
        {
            CancelPeerAccept(waiter);
        }

        return await waiter.Task.ConfigureAwait(false);
    }

    private void PublishPeerStreams()
    {
        while (_core.TryDequeuePeerOpened(out ulong id))
        {
            TaskCompletionSource<ulong>? waiter = _peerAccept;
            if (waiter is not null && waiter.TrySetResult(id))
            {
                _peerAccept = null;
                continue;
            }

            _pendingPeer.Enqueue(id);
        }

        if (_core.IsClosed)
        {
            FailPeerWaiter();
        }
    }

    private void FailPeerWaiter()
    {
        TaskCompletionSource<ulong>? waiter = _peerAccept;
        if (waiter is null)
        {
            return;
        }

        _peerAccept = null;
        waiter.TrySetException(PeerClosed());
    }

    private void CancelPeerAccept(TaskCompletionSource<ulong> waiter)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_peerAccept, waiter))
            {
                return;
            }

            _peerAccept = null;
        }

        waiter.TrySetCanceled();
    }

    private QuicException PeerClosed() =>
        new(QuicError.ConnectionAborted, (long)_core.CloseError, "The connection closed.");

    private sealed class Pair(QuicConnectionSession session, TaskCompletionSource<ulong> waiter)
    {
        internal QuicConnectionSession Session { get; } = session;

        internal TaskCompletionSource<ulong> Waiter { get; } = waiter;
    }

    internal static byte[] Parameters(bool client, byte[] localId, ulong maxStreamsBidi = 16, ulong maxStreamsUni = 16, ulong idleTimeoutMs = 0)
    {
        var parameters = new QuicTransportParameters
        {
            InitialSourceConnectionId = localId,
            MaxIdleTimeout = idleTimeoutMs,
            InitialMaxData = 1 << 20,
            InitialMaxStreamDataBidiLocal = 1 << 20,
            InitialMaxStreamDataBidiRemote = 1 << 20,
            InitialMaxStreamDataUni = 1 << 20,
            InitialMaxStreamsBidi = maxStreamsBidi,
            InitialMaxStreamsUni = maxStreamsUni,
        };
        if (!client)
        {
            parameters.OriginalDestinationConnectionId = localId;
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
}
