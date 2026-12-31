#pragma warning disable CA1416 // QuicException and QuicAbortDirection are the BCL stream types. This library does not start the platform QUIC stack.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Net.Quic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

namespace Titanium.Quic;

/// <summary>A managed QUIC stream. Names follow <see cref="QuicStream"/>.</summary>
// RS0026: WriteAsync has the same two shapes QuicStream exposes, and both take the token as optional exactly as the platform
// type does. The two-argument call binds the older overload by arity, so nothing that compiled before changes meaning.
#pragma warning disable RS0026
public sealed class ManagedQuicStream : Stream
{
    private const string StreamAborted = "The stream was aborted.";

    private const string WriteAlreadyWaiting = "A write is already waiting for send room on this stream.";

    internal static QuicException StreamAbortedException(long applicationError) =>
        new(QuicError.OperationAborted, applicationError, StreamAborted);

    private readonly QuicConnectionSession _session;

    private readonly System.Threading.Lock _readGate = new();

    // Every Notify moves the generation on. A reader reads the generation before it looks at the buffered bytes, and parks only if the
    // generation is still the same, so a Notify that lands between the look and the park is never missed.
    private int _generation;

    // The generation at which the connection's stream receive ring was observed completely empty (every delivered byte already
    // moved into _readAhead or handed to the reader). When _generation == _drainedGeneration and _readAhead is empty, the next
    // read parks directly without acquiring the connection gate.
    private int _drainedGeneration;

    // The reads that are parked, taken and cleared by the next Notify. Nearly always one. A second reader at the same time is
    // not a supported use, but it still gets woken, so the extra ones go to a list that is built only then.
    private ReadOp? _parked;

    private List<ReadOp>? _parkedMore;

    // A read operation that is free. A read takes it, and gives it back when its result has been taken, so a stream that is read for a while builds one.
    private ReadOp? _spare;

    private long _offset;

    // Bytes a read pulls out of the connection beyond the ones it hands back. An HTTP/3 response arrives in one packet, so the
    // frame type, the frame length, the header block, and the DATA payload are all in the receive ring when the first read
    // looks. Pulling a slab covers them in one acquisition of the connection gate instead of one per field. The platform stream
    // buffers the same way (System.Net.Quic keeps its own chunk), and these bytes are pulled through the same
    // CopyDeliveredAndExtend, so the flow-control credit is granted exactly as it was.
    internal const int ReadAheadBytes = 512;

    private byte[]? _readAhead;

    private int _readAheadStart;

    private int _readAheadEnd;

    // The peer sent the end of the stream. A read after this returns zero without taking the connection gate.
    private int _readAheadClosed;

    // The peer reset the stream. The next read that has no bytes left throws, instead of looking like a clean end.
    private int _peerReset;

    private int _peerStopped;

    private int _seenPeerStopEpoch;

    private int _seenPeerAbortEpoch;

    private long _peerResetError;

    private const string PeerResetMessage = "The stream was aborted by the peer.";

    // The connection is gone. A read with no FIN after this delivers what arrived, then throws the closed-connection
    // error instead of reporting the end of the stream.
    private int _connClosed;

    // 1 while a single small read is parked (or a stream actively doing small reads has no pull in flight) and no slab is
    // held, so the connection may hand bytes directly under its existing gate. _pulling prevents any ReadOp.Pull from racing
    // an unparked pre-pull.
    private int _hasParkedSmall;

    // 1 while one bulk read (destination at least a slab) is parked with nothing else in flight. Separate from the small
    // flag: a bulk handoff copies into the caller's buffer and must not take the small-read path.
    private int _hasParkedBulk;

    // 1 while this stream sits on a drain's deferred bulk list, so a later batch of the same drain does not add it twice.
    private int _bulkDeferred;

    private bool _sawSmallRead;

    private int _pulling;

    // The highest absolute receive offset already reported to the connection as consumed, so a read reports only its own gain.
    private long _notedOffset;

    // The peer's window this stream last heard about, so a test hook can publish one without a datagram.
    private long _knownReceiveLimit = (long)QuicFlow.ReceiveWindowBytes;

    private ulong _written;

    private bool _writesCompleted;

    // 1 once Abort or Dispose has taken responsibility for the terminal send frame.
    private int _sendClosed;

    private int _readAborted;

    private int _writeAborted;

    private long _abortError;

    private bool _disposed;

    private bool IsDisposed => Volatile.Read(ref _disposed);

    // Connection actor ingress. The session links streams that have bytes or a FIN waiting, and the flag keeps a stream
    // on that stack once.
    internal ManagedQuicStream? ActorNext;

    // Slot in the session's stream list. Retire swaps the last stream into this slot, so removal does not scan the list.
    internal int SessionListIndex { get; set; } = -1;

    // Actor ownership state: 0 idle, queued (on the dirty stack), active (the actor owns the staged work), or retired (claimed
    // for the pool). Pooling only wins from idle, and an active actor only releases the shell after taking staged work to FinishHeld.
    private const int ActorQueuedFlag = 1;

    private const int ActorActiveFlag = 2;

    private const int ActorRetiredFlag = 4;

    private int _actorQueued;

    internal bool IsActorQueued => (Volatile.Read(ref _actorQueued) & ActorQueuedFlag) != 0;

    internal bool TryMarkQueued()
    {
        while (true)
        {
            int state = Volatile.Read(ref _actorQueued);
            if ((state & (ActorQueuedFlag | ActorRetiredFlag)) != 0)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _actorQueued, state | ActorQueuedFlag, state) == state)
            {
                return true;
            }
        }
    }

    internal void BeginActor() => Interlocked.Exchange(ref _actorQueued, ActorActiveFlag);

    internal bool TryRequeueFromActor()
    {
        while (true)
        {
            int state = Volatile.Read(ref _actorQueued);
            if ((state & ActorQueuedFlag) != 0)
            {
                if (Interlocked.CompareExchange(ref _actorQueued, state & ~ActorActiveFlag, state) == state)
                {
                    return false;
                }

                continue;
            }

            int next = (state & ~ActorActiveFlag) | ActorQueuedFlag;
            if (Interlocked.CompareExchange(ref _actorQueued, next, state) == state)
            {
                return true;
            }
        }
    }

    internal void ReleaseActorKeepingQueued()
    {
        while (true)
        {
            int state = Volatile.Read(ref _actorQueued);
            if (Interlocked.CompareExchange(ref _actorQueued, state & ~ActorActiveFlag, state) == state)
            {
                return;
            }
        }
    }

    internal bool TryEndActorIdle() =>
        Interlocked.CompareExchange(ref _actorQueued, 0, ActorActiveFlag) == ActorActiveFlag;

    internal void ClearQueued() => Interlocked.Exchange(ref _actorQueued, 0);

    private bool TryClaimForPool() =>
        Interlocked.CompareExchange(ref _actorQueued, ActorRetiredFlag, 0) == 0;

    private const int SmallWriteBytes = 512;

    private byte[]? _stage;

    private int _stageLen;

    private int _stageFin;

    private int _stageGate;

    private ReadOnlyMemory<byte> _large;

    private int _largeFin;

    // The owned buffer handed to the large slot and the returner that gives it back once the bytes are copied.
    private byte[]? _largeReturnBuffer;

    private Action<byte[]>? _largeReturner;

    // 0 idle, 1 waiting for the actor, 2 the actor owns the bytes.
    private int _largeState;

    private WriteWait? _writeWait;

    private CancellationTokenRegistration _writeRegistration;

    private int _writeRegistered;

    private SendPause? _sendPause;

    private ReadOnlyMemory<byte> _pausedWrite;

    private int _pausedFin;

    private int _sendPaused;

    private CancellationToken _pausedToken;

    private byte[]? _pausedOwnedBuffer;

    private int _pausedOwnedOffset;

    private Action<byte[]>? _pausedReturner;

    private CancellationTokenRegistration _pauseRegistration;

    private int _pauseRegistered;

    private int _pauseGeneration;

    private int _finAfterPause;

    private TaskCompletionSource? _finWait;

    private CancellationTokenRegistration _finRegistration;

    private int _finRegistered;

    /// <summary>Test hook. Runs after a write decides to park and before the paused flag is published.</summary>
    internal Action? BeforeParkSendPauseForTest;

    /// <summary>Test hook. Runs after a resume disarms the pause and before the queued write is retried.</summary>
    internal Action? AfterDisarmSendPauseForTest;

    /// <summary>Test hook. Runs after a staged FIN is taken and before FinishHeld sends it on the captured stream id.</summary>
    internal Action? AfterStagedFinTakenForTest;

    /// <summary>Test hook. Sends the next coalesced writes through <see cref="WriteDirect"/>.</summary>
    internal bool ForceWriteDirectForTest;

    /// <summary>Test hook. The generation of the current or most recent send-pause wait.</summary>
    internal int PauseGenerationForTest => PauseGeneration;

    internal int PauseGeneration => Volatile.Read(ref _pauseGeneration);

    /// <summary>Test hook. Invokes the pause-cancel path for <paramref name="generation"/>.</summary>
    internal void FirePauseCancelForTest(int generation) => CancelSendPause(generation);

    internal ManagedQuicStream(QuicConnectionSession session, long id, QuicStreamType type)
    {
        _session = session;
        Id = id;
        Type = type;
        _drainedGeneration = -1;
    }

    /// <summary>The connection that owns this stream. The one-thread loop scopes paused writers to it.</summary>
    internal QuicConnectionSession Session => _session;

    /// <summary>Gets the stream identifier.</summary>
    public long Id { get; private set; }

    /// <summary>Gets the stream type.</summary>
    public QuicStreamType Type { get; private set; }

    internal static bool IsClientBidirectional(long id, QuicStreamType type) =>
        type == QuicStreamType.Bidirectional && (id & 3) == 0;

    /// <summary>True when this stream has copied every byte and the peer already finished it.</summary>
    internal bool IsAtReadEnd()
    {
        if (_readAheadEnd > _readAheadStart || Volatile.Read(ref _peerReset) != 0)
        {
            return false;
        }

        if (Volatile.Read(ref _readAheadClosed) != 0)
        {
            return true;
        }

        return _session.IsStreamReadClosed((ulong)Id, _offset);
    }

    /// <summary>Throws when this stream no longer accepts send bytes. Called with the connection gate held.</summary>
    internal void ThrowIfSendClosed()
    {
        if (_writesCompleted
            || Volatile.Read(ref _writeAborted) != 0
            || Volatile.Read(ref _disposed)
            || Volatile.Read(ref _sendClosed) != 0)
        {
            throw new QuicException(QuicError.OperationAborted, _abortError, StreamAborted);
        }
    }

    /// <summary>True when a completed client bidirectional shell can return to the connection pool.</summary>
    internal bool TryScrubForPool()
    {
        if (_parked is not null || _parkedMore is not null)
        {
            return false;
        }

        if (Volatile.Read(ref _sendPaused) != 0 || _sendPause is { IsBusy: true } || Volatile.Read(ref _finAfterPause) != 0 || _finWait is not null)
        {
            return false;
        }

        if (_writeWait is { IsBusy: true } || Volatile.Read(ref _largeState) != 0 || Volatile.Read(ref _writeRegistered) != 0)
        {
            return false;
        }

        if (!TryClaimForPool())
        {
            return false;
        }

        ReleaseReadAhead();
        _stageLen = 0;
        _stageFin = 0;
        Volatile.Write(ref _stageGate, 0);
        _large = default;
        _largeFin = 0;
        return true;
    }

    /// <summary>Binds a pooled shell to a new stream id. Every flag and buffer from the previous lease is cleared.</summary>
    internal void Rebind(long id, QuicStreamType type)
    {
        ReleaseReadAhead();
        ClearPauseRegistration();
        ClearFinRegistration();
        _stageLen = 0;
        _stageFin = 0;
        Volatile.Write(ref _stageGate, 0);
        _large = default;
        _largeFin = 0;
        _largeReturnBuffer = null;
        _largeReturner = null;
        Volatile.Write(ref _largeState, 0);
        Volatile.Write(ref _sendPaused, 0);
        _sendPause = null;
        _pausedWrite = default;
        _pausedFin = 0;
        _pausedToken = default;
        _pausedOwnedBuffer = null;
        _pausedOwnedOffset = 0;
        _pausedReturner = null;
        _finAfterPause = 0;
        _finWait = null;
        _writeWait = null;
        _parked = null;
        _parkedMore = null;
        Interlocked.Increment(ref _pauseGeneration);
        Id = id;
        Type = type;
        _generation = 0;
        _drainedGeneration = -1;
        _offset = 0;
        Volatile.Write(ref _readAheadClosed, 0);
        Volatile.Write(ref _peerReset, 0);
        Volatile.Write(ref _peerStopped, 0);
        _seenPeerStopEpoch = 0;
        _seenPeerAbortEpoch = 0;
        _peerResetError = 0;
        Volatile.Write(ref _connClosed, 0);
        Volatile.Write(ref _hasParkedSmall, 0);
        Volatile.Write(ref _hasParkedBulk, 0);
        Volatile.Write(ref _bulkDeferred, 0);
        _sawSmallRead = false;
        Volatile.Write(ref _pulling, 0);
        _notedOffset = 0;
        _knownReceiveLimit = (long)QuicFlow.ReceiveWindowBytes;
        _written = 0;
        _writesCompleted = false;
        Volatile.Write(ref _sendClosed, 0);
        Volatile.Write(ref _readAborted, 0);
        Volatile.Write(ref _writeAborted, 0);
        _abortError = 0;
        _disposed = false;
        InlineBulkReadContinuation = false;
        ActorNext = null;
        SessionListIndex = -1;
        Volatile.Write(ref _actorQueued, 0);
    }

    /// <inheritdoc />
    public override bool CanRead => true;

    /// <inheritdoc />
    public override bool CanSeek => false;

    /// <inheritdoc />
    public override bool CanWrite => !_writesCompleted && Volatile.Read(ref _writeAborted) == 0;

    /// <inheritdoc />
    public override long Length => throw new NotSupportedException();

    /// <inheritdoc />
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <inheritdoc />
    public override void Flush()
    {
    }

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("Use ReadAsync.");

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException("Use WriteAsync.");

    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <summary>Reads bytes that have arrived on this stream.</summary>
    /// <param name="buffer">The destination.</param>
    /// <param name="cancellationToken">A token that cancels the read.</param>
    /// <returns>The number of bytes copied, or zero when the connection is closed and nothing remains.</returns>
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        ReadCore(buffer, cancellationToken);

    /// <summary>Direct read that stays off the <see cref="Stream"/> dispatch stub.</summary>
    internal ValueTask<int> ReadCore(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        ReadCore(buffer, buffer.Length, cancellationToken);

    /// <summary>
    /// Direct read of at most <paramref name="count"/> bytes into the start of <paramref name="buffer"/> without
    /// slicing the destination descriptor. The HTTP/3 body pump uses this so a chunked DATA read does not copy a
    /// sliced <see cref="Memory{T}"/> value on every chunk.
    /// </summary>
    internal ValueTask<int> ReadCore(Memory<byte> buffer, int count, CancellationToken cancellationToken = default)
    {
        if ((uint)count > (uint)buffer.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

#if QUIC_TRACE
        QuicTrace.Record(QuicTrace.TraceKind.ReadEnter, _session.LocalEndPoint.Port, 0);
#endif
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromException<int>(new OperationCanceledException(cancellationToken));
        }

        // Not an async method: a read that has to wait would box an async state machine each time (about 1 KB per 64 KiB transfer).
        // The read is a reusable operation that parks itself on the stream and finishes its own loop when the stream is notified.
        ReadOp operation = Interlocked.Exchange(ref _spare, null) ?? new ReadOp(this);
        return operation.Start(buffer, count, cancellationToken);
    }

    /// <summary>Writes bytes on this stream.</summary>
    /// <param name="buffer">The bytes to send.</param>
    /// <param name="cancellationToken">A token that cancels the write.</param>
    /// <returns>A task that completes when the bytes have been accepted into the connection send buffer.</returns>
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
        WriteAsync(buffer, completeWrites: false, cancellationToken);

    /// <summary>
    /// Writes bytes and, when <paramref name="completeWrites"/> is set, ends the send side in the same frame.
    /// Names follow <see cref="QuicStream.WriteAsync(ReadOnlyMemory{byte}, bool, CancellationToken)"/>.
    /// </summary>
    /// <param name="buffer">The bytes to send.</param>
    /// <param name="completeWrites">Whether the send side ends with the last byte of <paramref name="buffer"/>.</param>
    /// <param name="cancellationToken">A token that cancels the write.</param>
    /// <returns>A task that completes when the bytes have been accepted into the connection send buffer.</returns>
    /// <remarks>
    /// With <paramref name="completeWrites"/> the payload and the <c>FIN</c> bit travel in one STREAM frame in one packet: the
    /// write and the completion are one flight instead of a data packet followed by a zero-length FIN-only packet. An empty
    /// buffer still ends the stream, with a zero-length STREAM frame.
    /// </remarks>
    // RS0026: the two overloads take their last parameter as optional exactly as QuicStream does, because the shape is the
    // platform type's. Source that names all three arguments is unambiguous, and the two-argument call binds the older
    // overload by arity, so nothing that compiled before changes meaning.
    public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, bool completeWrites, CancellationToken cancellationToken = default) =>
        WriteCore(buffer, completeWrites, cancellationToken);

    /// <summary>Direct write that stays off the public <see cref="WriteAsync(ReadOnlyMemory{byte}, bool, CancellationToken)"/> entry.</summary>
    internal ValueTask WriteCore(ReadOnlyMemory<byte> buffer, bool completeWrites, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfPeerStoppedWrite();

        if (_writesCompleted || Volatile.Read(ref _writeAborted) != 0 || Volatile.Read(ref _finAfterPause) != 0)
        {
            if (!completeWrites)
            {
                throw StreamAbortedException(_abortError);
            }

            // A completion after the send side already ended has nothing left to do, which is what CompleteWritesAsync does.
            return default;
        }

        if (Volatile.Read(ref _sendPaused) != 0)
        {
            throw new InvalidOperationException(WriteAlreadyWaiting);
        }

        if (buffer.IsEmpty && !completeWrites)
        {
            return default;
        }

        // Several request streams share one connection. Copy the small write into this stream and let the connection actor
        // pack every stream that arrives before the turn runs. One request, or a server response, still sends below.
        if (_session.CoalesceWrites && _session.ActiveBidirectionalStreams > 1)
        {
            return WriteCoalesced(buffer, completeWrites, cancellationToken);
        }

#if QUIC_TRACE
        QuicTrace.Record(QuicTrace.TraceKind.WriteBegin, _session.LocalEndPoint.Port, buffer.Length);
#endif
        // Queue and start the send under one gate. The written counters move inside that call, after the bytes are accepted
        // and before the flush runs, so a flush that throws still leaves the send side finished.
        // A stream that already holds too many unsent bytes parks here. The check sits inside the same gate the send
        // already takes, so the fast path pays no extra lock, allocation, or thread hop.
        ValueTask pending = SendDirectOrPark(buffer, completeWrites, cancellationToken);
        if (pending.IsCompletedSuccessfully)
        {
            pending.GetAwaiter().GetResult();
#if QUIC_TRACE
            QuicTrace.Record(QuicTrace.TraceKind.WriteStaged, _session.LocalEndPoint.Port, buffer.Length);
            QuicTrace.Record(QuicTrace.TraceKind.WriteEnd, _session.LocalEndPoint.Port, buffer.Length);
#endif
            return default;
        }

        return pending;
    }

    /// <summary>
    /// Writes bytes from a buffer the caller filled outside the connection gate and hands that buffer to the stream
    /// instead of copying it. The stream returns the buffer to <paramref name="returnBuffer"/> once the bytes are
    /// acknowledged. The caller must not touch <paramref name="buffer"/> after this call.
    /// </summary>
    internal ValueTask WriteOwnedAsync(byte[] buffer, int offset, int length, bool completeWrites, Action<byte[]> returnBuffer, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            returnBuffer(buffer);
            return ValueTask.FromException(new OperationCanceledException(cancellationToken));
        }

        try
        {
            ThrowIfPeerStoppedWrite();
        }
        catch (QuicException)
        {
            returnBuffer(buffer);
            throw;
        }

        if (_writesCompleted || Volatile.Read(ref _writeAborted) != 0 || Volatile.Read(ref _finAfterPause) != 0)
        {
            returnBuffer(buffer);
            if (!completeWrites)
            {
                throw StreamAbortedException(_abortError);
            }

            return default;
        }

        if (Volatile.Read(ref _sendPaused) != 0)
        {
            returnBuffer(buffer);
            throw new InvalidOperationException(WriteAlreadyWaiting);
        }

        if (length <= 0 && !completeWrites)
        {
            returnBuffer(buffer);
            return default;
        }

        // Several request streams share one connection. Copy the small write into this stream and let the connection actor
        // pack every stream that arrives before the turn runs. One request, or a server response, still sends below.
        if (_session.CoalesceWrites && _session.ActiveBidirectionalStreams > 1)
        {
            return WriteCoalesced(buffer.AsMemory(offset, length), completeWrites, cancellationToken, buffer, returnBuffer, offset);
        }

        return SendDirectOrPark(buffer.AsMemory(offset, length), completeWrites, cancellationToken, buffer, returnBuffer, offset);
    }

    /// <summary>Sends bytes already accepted into the connection buffer. A coalesced write stays queued until this runs.</summary>
    internal ValueTask FlushBufferedAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _session.FlushAsync(cancellationToken);
    }

    /// <summary>Sends the end of the stream.</summary>
    /// <param name="cancellationToken">A token that cancels the send.</param>
    /// <returns>A task that completes when the final frame has been accepted into the connection send buffer.</returns>
    public ValueTask CompleteWritesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_writesCompleted || Volatile.Read(ref _writeAborted) != 0)
        {
            return default;
        }

        if (Volatile.Read(ref _sendPaused) != 0)
        {
            return ParkFinAfterPause(cancellationToken);
        }

        _writesCompleted = true;
        if (TryCoalesceFin())
        {
            return default;
        }

        _session.Finish((ulong)Id);
        _session.ScheduleFlush();
        return default;
    }

    /// <summary>Sends the end of the stream without waiting. A second call does nothing.</summary>
    public void CompleteWrites()
    {
        if (_writesCompleted || Volatile.Read(ref _writeAborted) != 0)
        {
            return;
        }

        if (Volatile.Read(ref _sendPaused) != 0)
        {
            Volatile.Write(ref _finAfterPause, 1);
            return;
        }

        _writesCompleted = true;
        if (TryCoalesceFin())
        {
            return;
        }

        _session.Finish((ulong)Id);
        _session.ScheduleFlush();
    }

    /// <summary>Aborts one or both directions. Names follow <see cref="QuicStream.Abort"/>.</summary>
    /// <param name="direction">Which direction to abort.</param>
    /// <param name="errorCode">The application error code.</param>
    public void Abort(QuicAbortDirection direction, long errorCode)
    {
        if (errorCode < 0)
        {
            errorCode = 0;
        }

        _abortError = errorCode;
        FailPending(StreamAbortedException(errorCode));
        if (direction is QuicAbortDirection.Read or QuicAbortDirection.Both)
        {
            AbortRead(errorCode);
        }

        if (direction is QuicAbortDirection.Write or QuicAbortDirection.Both)
        {
            AbortWrite(errorCode);

            // After the abort flag is set, so a resume that is running now sees it if it parks again.
            FailSendPause(new QuicException(QuicError.OperationAborted, errorCode, StreamAborted));
        }

        _session.ScheduleFlush();
    }

    private void AbortRead(long errorCode)
    {
        // Publish the abort before taking the read gate. A handoff already inside the gate, or one that
        // runs while StopSending waits, observes the flag and must not complete the parked read with
        // bytes or a clean end. The flag stays set for every later read.
        Volatile.Write(ref _readAborted, 1);
        ReadOp? parked;
        List<ReadOp>? parkedMore;
        byte[]? slab;
        lock (_readGate)
        {
            _generation++;
            parked = _parked;
            parkedMore = _parkedMore;
            _parked = null;
            _parkedMore = null;
            slab = _readAhead;
            _readAhead = null;
            _readAheadStart = 0;
            _readAheadEnd = 0;
            Volatile.Write(ref _hasParkedSmall, 0);
            Volatile.Write(ref _hasParkedBulk, 0);
        }

        if (slab is not null)
        {
            ArrayPool<byte>.Shared.Return(slab);
        }

        // Fail the reads that were still parked before STOP_SENDING is staged. The peer's RESET_STREAM
        // can otherwise be handed off as bytes or a zero-length end while this call is still flushing.
        QuicException abort = ReadAbortException();
        parked?.FailFromDelivery(abort);
        FailParkedReads(parkedMore, abort);
        _session.StopSending((ulong)Id, errorCode);
    }

    private static void FailParkedReads(List<ReadOp>? parkedMore, QuicException abort)
    {
        if (parkedMore is null)
        {
            return;
        }

        for (int i = 0; i < parkedMore.Count; i++)
        {
            parkedMore[i].FailFromDelivery(abort);
        }
    }

    private void AbortWrite(long errorCode)
    {
        Volatile.Write(ref _writeAborted, 1);
        // Abort and Dispose both run on this stream. One of them sends the terminal frame.
        if (!_writesCompleted && Interlocked.Exchange(ref _sendClosed, 1) == 0)
        {
            _writesCompleted = true;
            _session.Reset((ulong)Id, errorCode, _written);
            return;
        }

        _writesCompleted = true;
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            Volatile.Write(ref _disposed, true);
            bool droppedPaused = Volatile.Read(ref _sendPaused) != 0;
            if (droppedPaused)
            {
                Volatile.Write(ref _writeAborted, 1);
            }

            // FailPending only signals a large write that is still parked. Building the exception
            // when nothing is parked allocated a QuicException on every completed request dispose.
            if (Volatile.Read(ref _largeState) != 0)
            {
                FailPending(StreamAbortedException(_abortError));
            }

            if (droppedPaused)
            {
                FailSendPause(new QuicException(QuicError.OperationAborted, _abortError, StreamAborted));
            }

            ReleaseReadAhead();
            // QuicStream.DisposeAsync ends a send side the app did not abort with FIN. RESET is Abort. A reader
            // waiting on that FIN must see end-of-stream. Abort and Dispose share one terminal frame: sending both
            // is a final-size error and the peer closes the connection. A session the listener already disposed has
            // released its keys; building a packet then throws and used to skip the HTTP/3 connection-count drop.
            if (!_writesCompleted && !_session.IsDisposed && Interlocked.Exchange(ref _sendClosed, 1) == 0)
            {
                _writesCompleted = true;
                if (Volatile.Read(ref _writeAborted) != 0)
                {
                    _session.Reset((ulong)Id, _abortError, _written);
                }
                else
                {
                    // Stage the FIN only. The connection already drains a staged packet on its next wake, which is how
                    // Abort's RESET leaves as well. Flushing here sends one datagram per disposed stream and pulls
                    // those apart from the writes the actor had packed.
                    _session.Finish((ulong)Id);
                }
            }

            // The stream is done. It leaves the connection's notify list so a long-lived connection does not walk every
            // stream it has ever carried on each datagram.
            _session.RetireStream(this);
            _session.OfferStreamShell(this);
        }

        base.Dispose(disposing);
    }

    internal string CloseDiagnostics() => _session.CloseDiagnostics();

    /// <summary>Test hook. Moves this stream's receive offset to <paramref name="offset"/> without moving that many bytes on the wire.</summary>
    internal void FastForwardReceiveForTest(long offset, ulong ahead)
    {
        _session.FastForwardReceiveForTest((ulong)Id, offset, ahead);
        _offset = offset;
        // The skipped prefix was never read through this stream, so it must not be reported as newly consumed.
        Interlocked.Exchange(ref _notedOffset, offset);
        PublishReceiveLimit(offset + (long)ahead);
    }

    /// <summary>Test hook. Moves this stream's send offset to <paramref name="offset"/> without moving that many bytes on the wire.</summary>
    internal void FastForwardSendForTest(long offset, ulong ahead)
    {
        _session.FastForwardSendForTest((ulong)Id, offset, ahead);
        _written = (ulong)offset;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void Notify(ref List<ReadOp>? deferredInline, bool resumeInline = true)
    {
        if (Volatile.Read(ref _sendPaused) != 0)
        {
            if (TryObservePeerStop(out long peerStop))
            {
                FailSendPause(new QuicException(QuicError.OperationAborted, peerStop, StreamAborted));
            }
            else if (Volatile.Read(ref _connClosed) != 0 || _session.IsClosed)
            {
                FailSendPause(new QuicException(QuicError.ConnectionAborted, null, "The connection closed."));
            }
        }

        ReadOp? first;
        List<ReadOp>? more;
        lock (_readGate)
        {
            _generation++;
            _drainedGeneration = -1;
            first = _parked;
            more = _parkedMore;
            _parked = null;
            _parkedMore = null;
            UpdateCanPrePullLocked();
        }

#if QUIC_TRACE
        QuicTrace.Record(QuicTrace.TraceKind.Notify, _session.LocalEndPoint.Port, 0);
#endif
        // A read that did not opt in resumes on the pool, so its code never runs on the thread that called
        // Notify. An opted-in bulk read publishes its continuation inline, but the caller defers that publish
        // until after the dispatch lock is released so the origin write never runs under it.
        first?.WakeDeferred(ref deferredInline, resumeInline);
        if (more is not null)
        {
            for (int i = 0; i < more.Count; i++)
            {
                more[i].WakeDeferred(ref deferredInline, resumeInline);
            }
        }

        if (QuicPathCounters.Enabled)
        {
            QuicPathCounters.ReaderNotify();
        }
    }

    /// <summary>Records that the peer sent the end of the stream, so a later read is answered without the connection gate.</summary>
    private void MarkReadClosed()
    {
        if (Volatile.Read(ref _peerReset) != 0)
        {
            return;
        }

        // A reset is not a FIN. Remembering it as a clean close made the next read return zero.
        if (_session.TryGetPeerReset((ulong)Id, _offset, out long error))
        {
            _peerResetError = error;
            Volatile.Write(ref _peerReset, 1);
            return;
        }

        Volatile.Write(ref _readAheadClosed, 1);
    }

    private bool PeerResetPending => Volatile.Read(ref _peerReset) != 0;

    private QuicException PeerResetException() =>
        new(QuicError.OperationAborted, _peerResetError, PeerResetMessage);

    private static QuicException ConnectionClosedException() =>
        new(QuicError.ConnectionAborted, null, "The connection closed.");

    /// <summary>
    /// Records that the connection closed and detaches the reads parked here, so their owner wakes them without the
    /// connection gate. Called with the connection gate held, which is when the session learns of the close.
    /// </summary>
    /// <param name="wakes">The list the detached reads are added to.</param>
    internal void MarkConnectionClosed(List<ReadOp> wakes)
    {
        ReadOp? first;
        List<ReadOp>? more;
        lock (_readGate)
        {
            Volatile.Write(ref _connClosed, 1);

            _generation++;
            first = _parked;
            more = _parkedMore;
            _parked = null;
            _parkedMore = null;
            Volatile.Write(ref _hasParkedSmall, 0);
            Volatile.Write(ref _hasParkedBulk, 0);
        }

        if (first is not null)
        {
            wakes.Add(first);
        }

        if (more is not null)
        {
            for (int i = 0; i < more.Count; i++)
            {
                wakes.Add(more[i]);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool CanPrePullLocked() =>
        _readAhead is null && _parkedMore is null && _pulling == 0
        && Volatile.Read(ref _readAborted) == 0 && !_disposed && Volatile.Read(ref _connClosed) == 0
        && (_parked is not null ? _parked.DestinationLength < ReadAheadBytes : _sawSmallRead);

    // True only under _readGate. A bulk handoff copies into the parked destination and never rents a slab.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool CanBulkHandoffLocked() =>
        _parked is not null && _parkedMore is null && _readAhead is null && _pulling == 0
        && Volatile.Read(ref _readAborted) == 0 && !_disposed && Volatile.Read(ref _connClosed) == 0
        && !_parked.Token.IsCancellationRequested
        && _parked.DestinationLength >= ReadAheadBytes;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void UpdateCanPrePullLocked()
    {
        Volatile.Write(ref _hasParkedSmall, CanPrePullLocked() ? 1 : 0);
        Volatile.Write(ref _hasParkedBulk, CanBulkHandoffLocked() ? 1 : 0);
    }

    // Serves a read from the slab this stream already pulled. True means the read is answered here, either with bytes or with
    // the end of the stream, and no connection gate was taken. False means nothing is buffered and the read checks coreDrained
    // (captured atomically under _readGate) to decide whether to park directly or pull from the connection. When the caller
    // will enter Pull (!willPark), _pulling is incremented under _readGate so no concurrent unparked pre-pull can race it.
    private bool TryServeFromReadAhead(
        Span<byte> destination, bool fastClosed, out int count, out bool drained, out int generation, out bool willPark)
    {
        count = 0;
        drained = false;
        generation = 0;
        willPark = false;
        byte[]? slab;
        bool small = destination.Length < ReadAheadBytes;
        lock (_readGate)
        {
            _sawSmallRead = small;
            slab = _readAhead;
            if (Volatile.Read(ref _readAborted) != 0)
            {
                // Checked under the same gate Abort uses to detach a parked read. A FIN or a reset that arrived
                // with the abort must not complete this read as zero bytes.
                throw ReadAbortException();
            }

            if (slab is null)
            {
                if (TryPrepareWithoutSlabLocked(fastClosed, out generation, out willPark))
                {
                    return true;
                }

                return false;
            }

            int start = _readAheadStart;
            int take = Math.Min(_readAheadEnd - start, destination.Length);
            if (take > 0)
            {
                slab.AsSpan(start, take).CopyTo(destination);
                start += take;
                _readAheadStart = start;
                count = take;
            }

            if (start >= _readAheadEnd)
            {
                _readAhead = null;
                _readAheadStart = 0;
                _readAheadEnd = 0;
                drained = true;
                UpdateCanPrePullLocked();
            }
        }

        // The pool never runs under the gate.
        if (drained)
        {
            ArrayPool<byte>.Shared.Return(slab);
        }

        return true;
    }

    private bool TryPrepareWithoutSlabLocked(bool fastClosed, out int generation, out bool willPark)
    {
        // Nothing buffered. The end of the stream, and a connection that is gone, are answered without the
        // connection gate; anything else parks if the core ring was already drained at this generation, or pulls.
        // A peer reset is not that end: the read that finds it throws the application error.
        if (Volatile.Read(ref _peerReset) != 0)
        {
            throw PeerResetException();
        }

        if (Volatile.Read(ref _readAheadClosed) != 0)
        {
            generation = 0;
            willPark = false;
            return true;
        }

        if (Volatile.Read(ref _connClosed) != 0 && IsDisposed)
        {
            generation = 0;
            willPark = false;
            return true;
        }

        bool abruptClose = Volatile.Read(ref _connClosed) != 0;
        generation = _generation;
        willPark = _generation == _drainedGeneration && !fastClosed && !abruptClose;
        if (!willPark)
        {
            _pulling++;
            Volatile.Write(ref _hasParkedSmall, 0);
            Volatile.Write(ref _hasParkedBulk, 0);
        }
        else
        {
            UpdateCanPrePullLocked();
        }

        return false;
    }

    private void EndPull()
    {
        lock (_readGate)
        {
            _pulling--;
            UpdateCanPrePullLocked();
        }
    }

    // Keeps the bytes a pull took beyond what the caller asked for. A read drains the slab before it pulls again, so the slot
    // is free here; the swap and the return stay outside the lock so the pool never runs under it.
    private void StashReadAhead(byte[] slab, int start, int end, int pulledAtGeneration, bool coreDrained)
    {
        byte[]? displaced;
        lock (_readGate)
        {
            displaced = _readAhead;
            _readAhead = slab;
            _readAheadStart = start;
            _readAheadEnd = end;
            if (coreDrained && _generation == pulledAtGeneration)
            {
                _drainedGeneration = pulledAtGeneration;
            }

            Volatile.Write(ref _hasParkedSmall, 0);
            Volatile.Write(ref _hasParkedBulk, 0);
        }

        if (displaced is not null)
        {
            ArrayPool<byte>.Shared.Return(displaced);
        }
    }

    private void NoteCoreDrainedAt(int pulledAtGeneration)
    {
        lock (_readGate)
        {
            if (_generation == pulledAtGeneration)
            {
                _drainedGeneration = pulledAtGeneration;
            }
        }
    }

    // Gives the slab back without a read. An aborted or disposed stream owes its reader nothing, so the buffered bytes go with
    // it: a read after a read abort has to report the abort, not hand back bytes the application already gave up on.
    private void ReleaseReadAhead()
    {
        byte[]? slab;
        lock (_readGate)
        {
            slab = _readAhead;
            _readAhead = null;
            _readAheadStart = 0;
            _readAheadEnd = 0;
            Volatile.Write(ref _hasParkedSmall, 0);
            Volatile.Write(ref _hasParkedBulk, 0);
        }

        if (slab is not null)
        {
            ArrayPool<byte>.Shared.Return(slab);
        }
    }

    // Parks a read for the next Notify. Returns false, with nothing parked, when a Notify already came after the read took the generation
    // or the read was cancelled; the read then looks again.
    private bool Park(ReadOp operation, int generation)
    {
        lock (_readGate)
        {
            if (generation != _generation || operation.Token.IsCancellationRequested || Volatile.Read(ref _readAborted) != 0)
            {
                return false;
            }

            if (_parked is null)
            {
                _parked = operation;
            }
            else
            {
                (_parkedMore ??= new List<ReadOp>(1)).Add(operation);
            }

            UpdateCanPrePullLocked();
        }

        return true;
    }

    // Takes a parked read back out. False when a Notify already took it, and that Notify finishes the read.
    private bool Unpark(ReadOp operation)
    {
        lock (_readGate)
        {
            if (ReferenceEquals(_parked, operation))
            {
                _parked = null;
                UpdateCanPrePullLocked();
                return true;
            }

            if (_parkedMore is not null && _parkedMore.Remove(operation))
            {
                if (_parkedMore.Count == 0)
                {
                    _parkedMore = null;
                }

                UpdateCanPrePullLocked();
                return true;
            }

            return false;
        }
    }

    /// <summary>
    /// True when a read that a handoff can serve is parked here: one reader, a small destination, and nothing pulled yet.
    /// The connection reads this before it copies anything, so a stream with no reader waiting answers with one load.
    /// </summary>
    internal bool MayTakePrePulledRead => Volatile.Read(ref _hasParkedSmall) != 0;

    /// <summary>
    /// True when one bulk read is parked and a handoff can copy straight into its buffer. The small-read flag is a
    /// different load, so a stream doing small reads never takes this path.
    /// </summary>
    internal bool MayTakeBulkHandoff => Volatile.Read(ref _hasParkedBulk) != 0;

    /// <summary>
    /// When set, a bulk read that completes on the delivering thread publishes its continuation inline on that thread
    /// instead of queueing a pool work item. Only the H3 relay no-hook DATA copy opts in; arbitrary user reads keep
    /// the asynchronous publish so a blocking continuation never runs on the receive loop.
    /// </summary>
    internal bool InlineBulkReadContinuation { get; set; }

    internal bool TryMarkBulkDeferred() => Interlocked.CompareExchange(ref _bulkDeferred, 1, 0) == 0;

    internal void ClearBulkDeferred() => Interlocked.Exchange(ref _bulkDeferred, 0);

    /// <summary>
    /// True when the parked bulk destination can take every byte the ring already holds. Caller holds the connection gate.
    /// </summary>
    internal bool BulkDestinationFull()
    {
        lock (_readGate)
        {
            if (!CanBulkHandoffLocked())
            {
                return false;
            }

            int available = _session.AvailableDeliveredHeld((ulong)Id, _offset);
            return available >= _parked!.DestinationLength;
        }
    }

    /// <summary>
    /// Copies delivered bytes into the parked bulk read. Caller holds the connection gate. False means the read is no
    /// longer a bulk handoff and the caller notifies instead. True with a null <paramref name="completed"/> leaves the
    /// read parked (nothing delivered and the stream is still open). True with a read operation detaches it; the caller
    /// completes that operation after the gate drops and does not wake it.
    /// </summary>
    internal bool TryBulkHandoff(out ReadOp? completed, out int count, out bool extended)
    {
        completed = null;
        count = 0;
        extended = false;
        ReadOp? parked;
        long newOffset = 0;
        BulkCopy outcome;
        lock (_readGate)
        {
            outcome = CopyBulkLocked(out parked, ref count, ref newOffset);
        }

        if (outcome == BulkCopy.Reject)
        {
            return false;
        }

        if (outcome == BulkCopy.LeaveParked)
        {
            return true;
        }

        if (count > 0)
        {
            extended = _session.ExtendReadWindowHeld((ulong)Id, newOffset);
        }

        completed = parked;
        return true;
    }

    private enum BulkCopy : byte
    {
        Reject,
        LeaveParked,
        Copied,
    }

    private BulkCopy CopyBulkLocked(out ReadOp? parked, ref int count, ref long newOffset)
    {
        if (!CanBulkHandoffLocked())
        {
            UpdateCanPrePullLocked();
            parked = null;
            return BulkCopy.Reject;
        }

        parked = _parked!;
        Span<byte> destination = parked.DestinationSpan;
        long offset = _offset;
        ulong streamId = (ulong)Id;
        count = _session.CopyDeliveredHeld(streamId, offset, destination);
        bool readClosed = _session.IsStreamReadClosedHeld(streamId, count > 0 ? offset + count : offset);
        bool connectionClosed = _session.IsClosedHeld;
        if (count == 0 && !readClosed && !connectionClosed)
        {
            _drainedGeneration = _generation;
            UpdateCanPrePullLocked();
            return BulkCopy.LeaveParked;
        }

        if (count > 0)
        {
            newOffset = offset + count;
            _offset = newOffset;
        }

        NoteBulkClose(parked, streamId, offset, newOffset, count, readClosed);
        if (count == 0 && !readClosed && !IsDisposed)
        {
            parked.ArmPeerReset(ConnectionClosedException());
        }

        AdvanceBulkGeneration(destination.Length, count);
        return BulkCopy.Copied;
    }

    private void AdvanceBulkGeneration(int destinationLength, int count)
    {
        _parked = null;
        _generation++;
        if (count < destinationLength)
        {
            // The ring gave less than the caller asked for, so the next ReadExactly iteration parks with no gate.
            _drainedGeneration = _generation;
        }

        UpdateCanPrePullLocked();
    }

    private void NoteBulkClose(ReadOp parked, ulong streamId, long offset, long newOffset, int count, bool readClosed)
    {
        if (readClosed)
        {
            long at = count > 0 ? newOffset : offset;
            if (_session.TryGetPeerResetHeld(streamId, at, out long resetError))
            {
                _peerResetError = resetError;
                Volatile.Write(ref _peerReset, 1);
                if (count == 0)
                {
                    parked.ArmPeerReset(new QuicException(QuicError.OperationAborted, resetError, PeerResetMessage));
                }
            }
            else
            {
                Volatile.Write(ref _readAheadClosed, 1);
            }
        }

        if (Volatile.Read(ref _readAborted) != 0)
        {
            // Abort won while this copy held the gate. The read reports the abort. Count stays so the
            // window credit for bytes already taken from the ring is still extended below.
            parked.ArmPeerReset(ReadAbortException());
        }
    }

    /// <summary>The receive offset this stream has handed to the application, in bytes. Read with the connection gate held.</summary>
    internal long ReadOffset => _offset;

    /// <summary>Moves the receive offset forward. Called with the connection gate held, next to the copy that produced the bytes.</summary>
    /// <param name="offset">The new offset, which is the old one plus the bytes just copied.</param>
    internal void AdvanceReadOffset(long offset) => _offset = offset;

    /// <summary>
    /// Reports the offset a handoff should copy from, or -1 when this stream must be notified instead. Called with the
    /// connection gate held; the stream's own gate is taken only for this read of the parked state.
    /// </summary>
    internal long TryBeginPrePull()
    {
        lock (_readGate)
        {
            if (!CanPrePullLocked())
            {
                UpdateCanPrePullLocked();
                return -1;
            }

            return _offset;
        }
    }

    /// <summary>
    /// Installs the bytes the connection copied for this stream (either waking a parked small read or staging one slab for an
    /// active small-read stream with no pull in flight), inside the caller's connection gate. When the facts say the core is
    /// drained, records that the core receive ring holds no further bytes at the new generation so the following read can park
    /// without taking the gate.
    /// </summary>
    internal readonly struct PrePullFacts
    {
        internal bool ReadClosed { get; init; }

        internal bool CoreDrained { get; init; }

        internal bool PeerReset { get; init; }

        internal long PeerResetError { get; init; }
    }

    internal bool FinishPrePull(byte[]? slab, int count, PrePullFacts facts, out bool consumed, out ReadOp? woken)
    {
        bool readClosed = facts.ReadClosed;
        bool coreDrained = facts.CoreDrained;
        bool peerReset = facts.PeerReset;
        long peerResetError = facts.PeerResetError;
        consumed = false;
        woken = null;
        lock (_readGate)
        {
            if (!CanPrePullLocked())
            {
                // A cancel, a Notify, a concurrent Pull, or a bulk/second reader got here first. Nothing was stored, so the
                // connection's copy is simply dropped: the ring still holds the bytes at the same offset.
                UpdateCanPrePullLocked();
                return false;
            }

            if (count <= 0 && !readClosed)
            {
                if (coreDrained)
                {
                    _drainedGeneration = _generation;
                }

                // Nothing was delivered and the stream has not ended, so any parked read stays parked for the next datagram.
                return true;
            }

            if (count > 0)
            {
                _readAhead = slab;
                _readAheadStart = 0;
                _readAheadEnd = count;
                consumed = true;
            }

            if (readClosed)
            {
                if (peerReset)
                {
                    _peerResetError = peerResetError;
                    Volatile.Write(ref _peerReset, 1);
                }
                else
                {
                    Volatile.Write(ref _readAheadClosed, 1);
                }
            }

            woken = _parked;
            _parked = null;
            _generation++;
            if (coreDrained)
            {
                _drainedGeneration = _generation;
            }

            UpdateCanPrePullLocked();
            return true;
        }
    }

    /// <summary>
    /// Copies the delivered bytes for a parked or active small read and installs them under one acquisition of the read
    /// gate. The core copy runs while the gate is held so the drain does not take the gate twice per stream per batch and
    /// the state the copy was planned against cannot change underneath it. Caller holds the connection gate.
    /// </summary>
    private bool EnsureCanPrePullLocked()
    {
        if (CanPrePullLocked())
        {
            return true;
        }

        UpdateCanPrePullLocked();
        return false;
    }

    internal bool TryPrePull(
        QuicConnectionCore core,
        ulong streamId,
        ref byte[]? spare,
        out bool consumed,
        out ReadOp? woken,
        out long newOffset,
        out bool countPositive)
    {
        consumed = false;
        woken = null;
        newOffset = 0;
        countPositive = false;
        lock (_readGate)
        {
            if (!EnsureCanPrePullLocked())
            {
                return false;
            }

            long offset = _offset;
            spare ??= ArrayPool<byte>.Shared.Rent(ReadAheadBytes);
            int count = core.CopyDelivered(streamId, offset, spare.AsSpan(0, ReadAheadBytes));
            bool coreDrained = count < ReadAheadBytes;
            long next = offset + count;
            bool readClosed = core.IsStreamReadClosed(streamId, count > 0 ? next : offset);
            // A wake that copied nothing while bytes are waiting has to notify. Swallowing it leaves the
            // reader parked on a generation that already observed this datagram.
            if (count == 0 && !readClosed && core.AvailableDelivered(streamId, offset) > 0)
            {
                return false;
            }

            // An abort or dispose can set its flag without the gate, so the plan is re-checked before anything is installed.
            if (!EnsureCanPrePullLocked())
            {
                return false;
            }

            long resetAt = count > 0 ? next : offset;
            long peerResetError = 0;
            bool peerReset = readClosed && core.TryGetPeerReset(streamId, resetAt, out peerResetError);
            if (count <= 0 && !readClosed)
            {
                if (coreDrained)
                {
                    _drainedGeneration = _generation;
                }

                return true;
            }

            if (count > 0)
            {
                _readAhead = spare;
                _readAheadStart = 0;
                _readAheadEnd = count;
                consumed = true;
                newOffset = next;
                countPositive = true;
            }

            if (readClosed)
            {
                if (peerReset)
                {
                    _peerResetError = peerResetError;
                    Volatile.Write(ref _peerReset, 1);
                }
                else
                {
                    Volatile.Write(ref _readAheadClosed, 1);
                }
            }

            woken = _parked;
            _parked = null;
            _generation++;
            if (coreDrained)
            {
                _drainedGeneration = _generation;
            }

            UpdateCanPrePullLocked();
            return true;
        }
    }

    internal bool StreamCreditTight(long offset)
    {
        long limit = Volatile.Read(ref _knownReceiveLimit);
        return limit <= offset || limit - offset < QuicFlow.ReceiveCreditRefreshAt;
    }

    internal void PublishReceiveLimit(long limit)
    {
        long seen;
        do
        {
            seen = Volatile.Read(ref _knownReceiveLimit);
            if (seen >= limit)
            {
                return;
            }
        }
        while (Interlocked.CompareExchange(ref _knownReceiveLimit, limit, seen) != seen);
    }

    private ValueTask WriteCoalesced(ReadOnlyMemory<byte> buffer, bool completeWrites, CancellationToken cancellationToken, byte[]? ownedBuffer = null, Action<byte[]>? returner = null, int ownedOffset = 0)
    {
        if (Volatile.Read(ref _sendPaused) != 0)
        {
            if (ownedBuffer is not null)
            {
                returner!(ownedBuffer);
            }

            throw new InvalidOperationException(WriteAlreadyWaiting);
        }

        if (_session.WriteShouldPause((ulong)Id, resume: false))
        {
            return ParkSendPause(buffer, completeWrites, cancellationToken, ownedBuffer, returner, ownedOffset);
        }

        if (TryStageSmallWrite(buffer, completeWrites, ownedBuffer, returner))
        {
            return default;
        }

        ValueTask pending = default;
        bool armed;
        try
        {
            armed = !ForceWriteDirectForTest && TryArmLarge(buffer, completeWrites, cancellationToken, out pending, ownedBuffer, returner);
        }
        catch
        {
            if (ownedBuffer is not null)
            {
                returner!(ownedBuffer);
            }

            throw;
        }

        if (armed)
        {
            _written += (ulong)buffer.Length;
            if (completeWrites)
            {
                _writesCompleted = true;
            }

            _session.EnqueueDirty(this);
            _session.ScheduleFlush();
            return pending;
        }

        // The one large slot is already owned. Deliver this write on the direct path so the bytes are not dropped.
        return WriteDirect(buffer, completeWrites, cancellationToken, ownedBuffer, returner, ownedOffset);
    }

    private bool TryStageSmallWrite(ReadOnlyMemory<byte> buffer, bool completeWrites, byte[]? ownedBuffer, Action<byte[]>? returner)
    {
        if (buffer.Length > SmallWriteBytes || !TryStageSmall(buffer.Span, completeWrites))
        {
            return false;
        }

        // TryStageSmall copied the bytes into the stream's stage buffer, so the owned buffer is free to return now.
        if (ownedBuffer is not null)
        {
            returner!(ownedBuffer);
        }

        _written += (ulong)buffer.Length;
        if (completeWrites)
        {
            _writesCompleted = true;
        }

        _session.EnqueueDirty(this);
        _session.ScheduleFlush();
        return true;
    }

    private bool TryCoalesceFin()
    {
        if (!_session.CoalesceWrites || _session.ActiveBidirectionalStreams <= 1 || !TryStageSmall(default, fin: true))
        {
            return false;
        }

        _session.EnqueueDirty(this);
        _session.ScheduleFlush();
        return true;
    }

    private ValueTask WriteDirect(ReadOnlyMemory<byte> buffer, bool completeWrites, CancellationToken cancellationToken, byte[]? ownedBuffer = null, Action<byte[]>? returner = null, int ownedOffset = 0) =>
        SendDirectOrPark(buffer, completeWrites, cancellationToken, ownedBuffer, returner, ownedOffset);

    private ValueTask SendDirectOrPark(ReadOnlyMemory<byte> buffer, bool completeWrites, CancellationToken cancellationToken, byte[]? ownedBuffer = null, Action<byte[]>? returner = null, int ownedOffset = 0)
    {
        if (Volatile.Read(ref _sendPaused) != 0)
        {
            if (ownedBuffer is not null)
            {
                returner!(ownedBuffer);
            }

            throw new InvalidOperationException(WriteAlreadyWaiting);
        }

        if (!TrySendWrite(buffer, completeWrites, ownedBuffer, returner, ownedOffset))
        {
            return ParkSendPause(buffer, completeWrites, cancellationToken, ownedBuffer, returner, ownedOffset);
        }

        return default;
    }

    private bool TrySendWrite(ReadOnlyMemory<byte> buffer, bool completeWrites, byte[]? ownedBuffer, Action<byte[]>? returner, int ownedOffset)
    {
        if (ownedBuffer is not null)
        {
            var owned = new QuicConnectionSession.OwnedWrite(ownedBuffer, ownedOffset, buffer.Length, returner!);
            return _session.SendAndScheduleFlushOwned(this, in owned, completeWrites, ref _writesCompleted, ref _written);
        }

        return _session.SendAndScheduleFlush(this, buffer.Span, completeWrites, ref _writesCompleted, ref _written);
    }

    private bool TryStageSmall(ReadOnlySpan<byte> data, bool fin)
    {
        if (data.Length > SmallWriteBytes || (data.IsEmpty && !fin))
        {
            return false;
        }

        if (Interlocked.CompareExchange(ref _stageGate, 1, 0) != 0)
        {
            return false;
        }

        _stage ??= new byte[SmallWriteBytes];
        if (_stageLen + data.Length > SmallWriteBytes)
        {
            Volatile.Write(ref _stageGate, 0);
            return false;
        }

        if (data.Length > 0)
        {
            data.CopyTo(_stage.AsSpan(_stageLen));
            _stageLen += data.Length;
        }

        if (fin)
        {
            _stageFin = 1;
        }

        Volatile.Write(ref _stageGate, 0);
        return true;
    }

    private int TakeSmall(Span<byte> destination, out bool fin)
    {
        fin = false;
        if (Interlocked.CompareExchange(ref _stageGate, 2, 0) != 0)
        {
            return -1;
        }

        int count = _stageLen;
        fin = _stageFin != 0;
        if (count > 0 && _stage is not null)
        {
            _stage.AsSpan(0, count).CopyTo(destination);
        }

        _stageLen = 0;
        _stageFin = 0;
        Volatile.Write(ref _stageGate, 0);
        return count;
    }

    private bool TryArmLarge(ReadOnlyMemory<byte> data, bool fin, CancellationToken cancellationToken, out ValueTask pending, byte[]? ownedBuffer = null, Action<byte[]>? returner = null)
    {
        if (Volatile.Read(ref _sendPaused) != 0)
        {
            throw new InvalidOperationException(WriteAlreadyWaiting);
        }

        _writeWait ??= new WriteWait(this);
        if (!_writeWait.TryBegin(out pending))
        {
            return false;
        }

        _large = data;
        _largeFin = fin ? 1 : 0;
        _largeReturnBuffer = ownedBuffer;
        _largeReturner = returner;
        if (cancellationToken.CanBeCanceled)
        {
            _writeRegistration = cancellationToken.UnsafeRegister(static state => ((ManagedQuicStream)state!).CancelLarge(), this);
            _writeRegistered = 1;
        }

        // Published after the bytes are visible. The actor swaps 1 to 2 before it reads them.
        Volatile.Write(ref _largeState, 1);
        return true;
    }

    private void CancelLarge()
    {
        if (Interlocked.CompareExchange(ref _largeState, 0, 1) != 1)
        {
            return;
        }

        _large = default;
        ReturnLargeBuffer();
        _writeWait?.Fail(new OperationCanceledException());
    }

    internal bool ProbeDirty()
    {
        if (Volatile.Read(ref _largeState) == 1)
        {
            return true;
        }

        if (Interlocked.CompareExchange(ref _stageGate, 2, 0) != 0)
        {
            return true;
        }

        bool dirty = _stageLen != 0 || _stageFin != 0;
        Volatile.Write(ref _stageGate, 0);
        return dirty;
    }

    [SkipLocalsInit]
    internal bool AcceptPending(QuicConnectionSession session)
    {
        long streamId = Id;
        Span<byte> copy = stackalloc byte[SmallWriteBytes];
        int count = TakeSmall(copy, out bool fin);
        if (count < 0)
        {
            return false;
        }

        if (count > 0)
        {
            session.QueueOutgoingHeld((ulong)streamId, copy[..count], fin);
        }
        else if (fin)
        {
            AfterStagedFinTakenForTest?.Invoke();
            session.FinishHeld((ulong)streamId);
        }

        if (Interlocked.CompareExchange(ref _largeState, 2, 1) == 1)
        {
            ReadOnlyMemory<byte> large = _large;
            bool largeFin = _largeFin != 0;
            Exception? error = null;
            try
            {
                if (!large.IsEmpty)
                {
                    session.QueueOutgoingHeld((ulong)streamId, large.Span, largeFin);
                }
                else if (largeFin)
                {
                    session.FinishHeld((ulong)streamId);
                }
            }
            catch (Exception exception)
            {
                error = exception;
            }

            FinishOwnedLarge(error);
        }

        return true;
    }

    internal void FailPending(Exception error) => CompletePendingFailure(error, defer: false);

    /// <summary>
    /// Same mutual exclusion as <see cref="FailPending"/>, but the completion is recorded for the caller to run after
    /// the connection gate drops. Only the ingest path uses this. Dispose and abort still complete inline.
    /// </summary>
    internal void FailPendingDeferred(Exception error) => CompletePendingFailure(error, defer: true);

    internal void CompleteCapturedWrite(Exception? error)
    {
        if (error is null)
        {
            _writeWait?.Succeed();
        }
        else
        {
            _writeWait?.Fail(error);
        }
    }

    private void CompletePendingFailure(Exception error, bool defer)
    {
        int state = Interlocked.Exchange(ref _largeState, 0);
        if (state == 0)
        {
            return;
        }

        _large = default;
        ClearWriteRegistration();
        // State 2 means the actor already took the bytes and is copying them; it returns the owned buffer in
        // FinishOwnedLarge once the copy is done. Only return it here when the actor never took it (state 1).
        if (state == 1)
        {
            ReturnLargeBuffer();
        }

        if (defer)
        {
            _session.CaptureWriteSignal(this, error);
        }
        else
        {
            _writeWait?.Fail(error);
        }
    }

    private void FinishOwnedLarge(Exception? error)
    {
        // The actor has finished copying the large bytes (or failed to). Return the owned buffer now, exactly once,
        // even if a concurrent FailPending already cleared the state.
        ReturnLargeBuffer();
        if (Interlocked.CompareExchange(ref _largeState, 0, 2) != 2)
        {
            return;
        }

        _large = default;
        ClearWriteRegistration();
        // The compare-exchange above won against cancel and dispose. The result itself runs after the gate drops.
        _session.CaptureWriteSignal(this, error);
    }

    private void ReturnLargeBuffer()
    {
        var buffer = Interlocked.Exchange(ref _largeReturnBuffer, null);
        if (buffer is null)
        {
            return;
        }

        var returner = Interlocked.Exchange(ref _largeReturner, null);
        if (returner is not null)
        {
            returner(buffer);
        }
    }

    private void ClearWriteRegistration()
    {
        if (Interlocked.Exchange(ref _writeRegistered, 0) == 1)
        {
            _writeRegistration.Dispose();
        }
    }

    private sealed class WriteWait : IValueTaskSource
    {
        private readonly ManagedQuicStream _owner;

        private ManualResetValueTaskSourceCore<bool> _core;

        private int _busy;

        internal WriteWait(ManagedQuicStream owner) => _owner = owner;

        internal bool IsBusy => Volatile.Read(ref _busy) != 0;

        internal bool TryBegin(out ValueTask pending)
        {
            if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            {
                pending = default;
                return false;
            }

            pending = new ValueTask(this, _core.Version);
            return true;
        }

        internal void Succeed()
        {
            _core.RunContinuationsAsynchronously = true;
            _core.SetResult(true);
        }

        internal void Fail(Exception error)
        {
            _core.RunContinuationsAsynchronously = true;
            _core.SetException(error);
        }

        void IValueTaskSource.GetResult(short token)
        {
            try
            {
                _core.GetResult(token);
            }
            finally
            {
                _core.Reset();
                _owner.ClearWriteRegistration();
                Volatile.Write(ref _busy, 0);
            }
        }

        ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => _core.GetStatus(token);

        void IValueTaskSource.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);
    }

    private ValueTask ParkSendPause(ReadOnlyMemory<byte> buffer, bool completeWrites, CancellationToken cancellationToken, byte[]? ownedBuffer = null, Action<byte[]>? returner = null, int ownedOffset = 0)
    {
        _sendPause ??= new SendPause(this);
        if (!_sendPause.TryBegin(out ValueTask pending))
        {
            if (ownedBuffer is not null)
            {
                returner!(ownedBuffer);
            }

            throw new InvalidOperationException(WriteAlreadyWaiting);
        }

        _pausedWrite = buffer;
        _pausedFin = completeWrites ? 1 : 0;
        _pausedToken = cancellationToken;
        _pausedOwnedBuffer = ownedBuffer;
        _pausedOwnedOffset = ownedOffset;
        _pausedReturner = ownedBuffer is not null ? returner : null;
        Volatile.Write(ref _sendPaused, 1);
        Interlocked.Increment(ref _pauseGeneration);
        BeforeParkSendPauseForTest?.Invoke();
        RegisterPauseCancel();
        ArmAndRecheckSendPause();
        return pending;
    }

    private void ReturnPausedBuffer()
    {
        byte[]? buffer = Interlocked.Exchange(ref _pausedOwnedBuffer, null);
        _pausedOwnedOffset = 0;
        if (buffer is null)
        {
            return;
        }

        Action<byte[]>? returner = Interlocked.Exchange(ref _pausedReturner, null);
        returner?.Invoke(buffer);
    }

    private void RegisterPauseCancel()
    {
        if (!_pausedToken.CanBeCanceled || Interlocked.CompareExchange(ref _pauseRegistered, 1, 0) != 0)
        {
            return;
        }

        int generation = Volatile.Read(ref _pauseGeneration);
        CancellationTokenRegistration registration = _pausedToken.UnsafeRegister(
            static state =>
            {
                var wait = ((ManagedQuicStream Stream, int Generation))state!;
                wait.Stream.CancelSendPause(wait.Generation);
            },
            (this, generation));
        if (Volatile.Read(ref _pauseGeneration) != generation || Volatile.Read(ref _sendPaused) != 1)
        {
            registration.Dispose();
            Interlocked.Exchange(ref _pauseRegistered, 0);
            return;
        }

        _pauseRegistration = registration;
        if (_pausedToken.IsCancellationRequested)
        {
            CancelSendPause(generation);
        }
    }

    private void ArmAndRecheckSendPause()
    {
        _session.ArmSendPause(this);
        RecheckSendPause();
    }

    private void RecheckSendPause()
    {
        if (Volatile.Read(ref _sendPaused) != 1)
        {
            return;
        }

        if (TryObservePeerStop(out long peerStop))
        {
            FailSendPause(new QuicException(QuicError.OperationAborted, peerStop, StreamAborted));
            return;
        }

        if (_session.IsClosed || Volatile.Read(ref _connClosed) != 0 || Volatile.Read(ref _writeAborted) != 0
            || Volatile.Read(ref _disposed))
        {
            FailSendPause(new QuicException(QuicError.OperationAborted, _abortError, StreamAborted));
            return;
        }

        if (_pausedToken.IsCancellationRequested)
        {
            CancelSendPause(Volatile.Read(ref _pauseGeneration));
            return;
        }

        if (!_session.HoldSendResumeForTest && !_session.WriteShouldPause((ulong)Id, resume: true))
        {
            TryResumeSendPause();
        }
    }

    internal void TryResumeSendPause() => TryResumeSendPause(Volatile.Read(ref _pauseGeneration));

    internal void TryResumeSendPause(int generation)
    {
        if (generation != Volatile.Read(ref _pauseGeneration) || Volatile.Read(ref _sendPaused) != 1)
        {
            return;
        }

        if (TryObservePeerStop(out long peerStop))
        {
            FailSendPause(new QuicException(QuicError.OperationAborted, peerStop, StreamAborted));
            return;
        }

        if (_session.HoldSendResumeForTest || _session.WriteShouldPause((ulong)Id, resume: true))
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _sendPaused, 2, 1) != 1)
        {
            return;
        }

        ReadOnlyMemory<byte> buffer = _pausedWrite;
        bool completeWrites = _pausedFin != 0;
        byte[]? ownedBuffer = Interlocked.Exchange(ref _pausedOwnedBuffer, null);
        int ownedOffset = _pausedOwnedOffset;
        Action<byte[]>? returner = ownedBuffer is not null ? Interlocked.Exchange(ref _pausedReturner, null) : null;
        _pausedWrite = default;
        _pausedFin = 0;
        _pausedOwnedOffset = 0;
        ClearPauseRegistration();
        _session.DisarmSendPause(this);
        bool handedToSend = false;
        try
        {
            AfterDisarmSendPauseForTest?.Invoke();
            _pausedToken.ThrowIfCancellationRequested();
            handedToSend = true;
            if (!TrySendWrite(buffer, completeWrites, ownedBuffer, returner, ownedOffset))
            {
                _pausedWrite = buffer;
                _pausedFin = completeWrites ? 1 : 0;
                _pausedOwnedBuffer = ownedBuffer;
                _pausedOwnedOffset = ownedOffset;
                _pausedReturner = returner;
                Volatile.Write(ref _sendPaused, 1);
                Interlocked.Increment(ref _pauseGeneration);
                RegisterPauseCancel();
                ArmAndRecheckSendPause();
                return;
            }

            ownedBuffer = null;
            Volatile.Write(ref _sendPaused, 0);
            _sendPause?.Succeed();
            FinishAfterPause();
        }
        catch (Exception error)
        {
            if (!handedToSend && ownedBuffer is not null)
            {
                returner!(ownedBuffer);
            }

            Volatile.Write(ref _sendPaused, 0);
            _sendPause?.Fail(error);
            FailFinWait(error);
        }
    }

    internal void FailSendPause(Exception error) => FailSendPause(error, Volatile.Read(ref _pauseGeneration));

    internal void FailSendPause(Exception error, int generation)
    {
        if (generation != Volatile.Read(ref _pauseGeneration))
        {
            return;
        }

        // State 2 is a resume that is copying the caller's buffer. It owns the wait: ending the wait here would hand
        // the buffer back during the copy. If that resume parks again, RecheckSendPause sees the reason for this call.
        if (Interlocked.CompareExchange(ref _sendPaused, 3, 1) != 1)
        {
            return;
        }

        _pausedWrite = default;
        _pausedFin = 0;
        ReturnPausedBuffer();
        ClearPauseRegistration();
        _session.DisarmSendPause(this);
        Volatile.Write(ref _sendPaused, 0);
        _sendPause?.Fail(error);
        FailFinWait(error);
    }

    private ValueTask ParkFinAfterPause(CancellationToken cancellationToken)
    {
        Volatile.Write(ref _finAfterPause, 1);
        TaskCompletionSource? wait = _finWait;
        if (wait is null || wait.Task.IsCompleted)
        {
            wait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _finWait = wait;
        }

        if (cancellationToken.CanBeCanceled)
        {
            _finRegistration = cancellationToken.UnsafeRegister(static state => ((ManagedQuicStream)state!).CancelFinWait(), this);
            _finRegistered = 1;
        }

        if (Volatile.Read(ref _sendPaused) == 0)
        {
            FinishAfterPause();
        }

        return new ValueTask(wait.Task);
    }

    private void FinishAfterPause()
    {
        if (Interlocked.Exchange(ref _finAfterPause, 0) == 0)
        {
            return;
        }

        if (_writesCompleted || Volatile.Read(ref _writeAborted) != 0)
        {
            CompleteFinWait();
            return;
        }

        _writesCompleted = true;
        if (!TryCoalesceFin())
        {
            _session.Finish((ulong)Id);
            _session.ScheduleFlush();
        }

        CompleteFinWait();
    }

    private void CancelFinWait() => FailFinWait(new OperationCanceledException());

    private void CompleteFinWait()
    {
        ClearFinRegistration();
        TaskCompletionSource? wait = _finWait;
        _finWait = null;
        wait?.TrySetResult();
    }

    private void FailFinWait(Exception error)
    {
        if (Interlocked.Exchange(ref _finAfterPause, 0) == 0 && _finWait is null)
        {
            return;
        }

        ClearFinRegistration();
        TaskCompletionSource? wait = _finWait;
        _finWait = null;
        wait?.TrySetException(error);
    }

    private void ClearFinRegistration()
    {
        if (Interlocked.Exchange(ref _finRegistered, 0) == 1)
        {
            _finRegistration.Dispose();
        }
    }

    private void CancelSendPause(int generation)
    {
        if (generation != Volatile.Read(ref _pauseGeneration))
        {
            return;
        }

        FailSendPause(new OperationCanceledException(_pausedToken));
    }

    private void ClearPauseRegistration()
    {
        if (Interlocked.Exchange(ref _pauseRegistered, 0) == 1)
        {
            _pauseRegistration.Dispose();
        }
    }

    /// <summary>Test hook. Bytes queued on this stream that have not been handed to a STREAM frame.</summary>
    internal int UnsentSendBytes => _session.StreamUnsentForTest((ulong)Id);

    internal void SetSendOffsetsForTest(long framed, long end) => _session.SetSendOffsetsForTest((ulong)Id, framed, end);

    internal void SetUnsentForTest(long unsent) => _session.SetUnsentForTest((ulong)Id, unsent);

    /// <summary>Test hook. True while a write is parked for send room.</summary>
    internal bool SendPaused => Volatile.Read(ref _sendPaused) != 0;

    /// <summary>Test hook. Unsent bytes queued on every stream of this connection.</summary>
    internal int ConnectionUnsentSendBytes => _session.ConnectionUnsentForTest;

    private sealed class SendPause : IValueTaskSource
    {
        private readonly ManagedQuicStream _owner;

        private ManualResetValueTaskSourceCore<bool> _core;

        private int _busy;

        internal SendPause(ManagedQuicStream owner) => _owner = owner;

        internal bool IsBusy => Volatile.Read(ref _busy) != 0;

        internal bool TryBegin(out ValueTask pending)
        {
            if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            {
                pending = default;
                return false;
            }

            pending = new ValueTask(this, _core.Version);
            return true;
        }

        internal void Succeed()
        {
            _core.RunContinuationsAsynchronously = true;
            _core.SetResult(true);
        }

        internal void Fail(Exception error)
        {
            _core.RunContinuationsAsynchronously = true;
            _core.SetException(error);
        }

        void IValueTaskSource.GetResult(short token)
        {
            try
            {
                _core.GetResult(token);
            }
            finally
            {
                _core.Reset();
                _owner.ClearPauseRegistration();
                Volatile.Write(ref _busy, 0);
            }
        }

        ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => _core.GetStatus(token);

        void IValueTaskSource.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);
    }

    private enum StepResult
    {
        Done,
        Pending,

        // The look came up empty but a Notify landed before the park could take it, so the read has to look again.
        LookAgain,
    }

    // One read call. The operation is reset and reused for the next read of this stream, so a read that has to wait builds no task, no task
    // source and no state machine. It copies what has arrived; when nothing has, it parks on the stream, and the Notify that wakes it queues
    // it to the pool, where it looks again (a Notify is for every stream of the connection, so the look can come up empty and park again).
    // Its result is taken by the reader's await, on the pool thread that finished it, as the continuation of the task source it replaces was.
    internal sealed class ReadOp : IValueTaskSource<int>
    {
        private readonly ManagedQuicStream _owner;

        private ManualResetValueTaskSourceCore<int> _core;

        private Memory<byte> _buffer;

        private int _bufferLength;

        private bool _inlineContinuation;

        private CancellationTokenRegistration _registration;

        private bool _registered;

        internal ReadOp(ManagedQuicStream owner)
        {
            _owner = owner;
        }

        internal CancellationToken Token { get; private set; }

        internal int DestinationLength => _bufferLength;

        internal Span<byte> DestinationSpan => _buffer.Span[.._bufferLength];

        private Exception? _deliveryError;

        // Version of _core that already published a result. -1 until the first publish. A second Finish for the
        // same read (abort versus a handoff) must not call SetResult after SetException.
        private short _postedVersion = -1;

        // Result held between posting under the read gate and publishing after the caller's lock is released.
        private int _deferredResult;

        private Exception? _deferredError;

        internal void ArmPeerReset(Exception error) => _deliveryError = error;

        internal void CompleteFromDelivery(int count, bool resumeInline = true)
        {
            Exception? error = _deliveryError;
            _deliveryError = null;
            Finish(count, error, _inlineContinuation && resumeInline);
        }

        internal void FailFromDelivery(Exception error) => Finish(0, error);

        internal ValueTask<int> Start(Memory<byte> buffer, int length, CancellationToken token)
        {
            _buffer = buffer;
            _bufferLength = length;
            Token = token;
            // An opted-in stream (the H3 relay body pump) runs its continuation inline regardless of the
            // destination size: the chunked pump's read destination can be smaller than a read-ahead slab.
            // The pump itself yields to the pool as soon as an origin write does not complete synchronously.
            _inlineContinuation = _owner.InlineBulkReadContinuation;
            short version = _core.Version;
            if (Step(out int result, out Exception? error) == StepResult.Pending)
            {
                // Parked. A completion may already be running on another thread, so nothing here touches this operation again.
                return new ValueTask<int>(this, version);
            }

            Unregister();
            _owner.Release(this);
            if (error is null && _owner.IsReadAborted)
            {
                error = _owner.ReadAbortException();
            }

            return error is null ? new ValueTask<int>(result) : ValueTask.FromException<int>(error);
        }

        internal void Wake()
        {
#if QUIC_TRACE
            QuicTrace.Record(QuicTrace.TraceKind.ReadResume, _owner._session.LocalEndPoint.Port, 0);
#endif
            if (QuicPathCounters.Enabled)
            {
                QuicPathCounters.ReaderResume();
            }

            if (Step(out int result, out Exception? error) == StepResult.Done)
            {
                Finish(result, error, _inlineContinuation);
            }
        }

        // Wakes a read from Notify, which runs under the connection's dispatch lock. An opted-in inline
        // continuation is collected here and published by the caller after that lock is released, so the
        // origin write never runs under the dispatch lock.
        internal void WakeDeferred(ref List<ReadOp>? deferredInline, bool resumeInline = true)
        {
#if QUIC_TRACE
            QuicTrace.Record(QuicTrace.TraceKind.ReadResume, _owner._session.LocalEndPoint.Port, 0);
#endif
            if (QuicPathCounters.Enabled)
            {
                QuicPathCounters.ReaderResume();
            }

            if (Step(out int result, out Exception? error) == StepResult.Done)
            {
                if (_inlineContinuation && resumeInline)
                {
                    deferredInline ??= new List<ReadOp>(1);
                    Finish(result, error, inlineContinuation: true, deferredInline);
                }
                else
                {
                    Finish(result, error);
                }
            }
        }

        // Completes a read whose bytes the connection already copied into its destination (a pre-pull), on the
        // thread that delivered them, instead of queueing a separate pool item to run Step. An opted-in bulk
        // read publishes its continuation inline on this thread; every other read keeps the asynchronous publish.
        internal void CompletePrePulled(bool resumeInline = true)
        {
            if (QuicPathCounters.Enabled)
            {
                QuicPathCounters.ReaderInline();
            }

            if (Step(out int result, out Exception? error) == StepResult.Done)
            {
                Finish(result, error, _inlineContinuation && resumeInline);
            }
        }

        private void Cancel()
        {
            if (_owner.Unpark(this))
            {
                // Run on the pool: a cancel runs in the thread that cancelled, and the reader's code must not run there.
                Finish(0, new OperationCanceledException(Token));
            }
        }

        // Copies what has arrived, or parks. Pending means the operation is parked and a later Notify finishes it.
        private StepResult Step(out int result, out Exception? error)
        {
            result = 0;
            error = null;
            try
            {
                ManagedQuicStream owner = _owner;
                while (true)
                {
                    StepGate gate = GateStep(owner, out result, out error, out StepResult done, out int generation);
                    if (gate == StepGate.Done)
                    {
                        return done;
                    }

                    if (gate == StepGate.Again)
                    {
                        continue;
                    }

                    StepResult pulled = PullUnderGate(owner, generation, out result, out error);
                    if (pulled != StepResult.LookAgain)
                    {
                        return pulled;
                    }
                }
            }
            catch (Exception exception)
            {
                error = exception;
                return StepResult.Done;
            }
        }

        private enum StepGate : byte
        {
            Done,
            Again,
            Pull,
        }

        private StepGate GateStep(ManagedQuicStream owner, out int result, out Exception? error, out StepResult done, out int generation)
        {
            result = 0;
            error = null;
            done = StepResult.Done;
            generation = 0;
            if (Token.IsCancellationRequested)
            {
                error = new OperationCanceledException(Token);
                return StepGate.Done;
            }

            if (owner.IsReadAborted)
            {
                error = StreamAbortedException(owner.AbortError);
                return StepGate.Done;
            }

            if (_bufferLength == 0)
            {
                // Nothing was asked for, so nothing can be delivered and nothing may park: a stream that never sends
                // again would hold this read forever for zero bytes.
                return StepGate.Done;
            }

            // Bytes this stream already pulled are served here, with no connection gate at all. An HTTP/3 response
            // arrives in one or two packets, so every frame field and payload comes out of pre-pulled slabs instead of
            // taking the connection gate. When the slab is empty and the core ring was already drained at this
            // generation, the read parks directly without taking the connection gate.
            if (owner.TryServeFromReadAhead(
                _buffer.Span[.._bufferLength], owner._session.FastClosed, out int buffered, out _, out generation, out bool willPark))
            {
                if (buffered > 0)
                {
#if QUIC_TRACE
                    QuicTrace.Record(QuicTrace.TraceKind.ReadReturn, owner._session.LocalEndPoint.Port, buffered);
#endif
                    result = buffered;
                }

                return StepGate.Done;
            }

            if (!willPark)
            {
                return StepGate.Pull;
            }

            done = Wait(generation);
            if (done == StepResult.LookAgain)
            {
                return StepGate.Again;
            }

            return StepGate.Done;
        }

        private StepResult PullUnderGate(ManagedQuicStream owner, int generation, out int result, out Exception? error)
        {
            try
            {
                return Pull(generation, out result, out error);
            }
            finally
            {
                owner.EndPull();
            }
        }

        // One acquisition of the connection gate pulls everything the connection has delivered, up to the read-ahead slab.
        // A small destination is handed the first bytes and the slab is kept for the reads that follow, which is what makes the
        // frame headers of a response free. A destination at least a slab long takes the bytes directly, so a bulk copy is not
        // copied twice.
        private StepResult Pull(int generation, out int result, out Exception? error)
        {
            result = 0;
            error = null;
            ManagedQuicStream owner = _owner;
            Span<byte> destination = _buffer.Span[.._bufferLength];
            if (destination.Length >= ReadAheadBytes)
            {
                return PullWide(owner, destination, generation, out result, out error);
            }

            return PullSlab(owner, destination, generation, out result, out error);
        }

        private StepResult PullWide(ManagedQuicStream owner, Span<byte> destination, int generation, out int result, out Exception? error)
        {
            int count = owner._session.CopyDeliveredAndExtend(
                owner, destination,
                out bool extended, out bool readClosed, out bool connectionClosed);
            if (count > 0)
            {
                if (readClosed)
                {
                    // The last bytes and the FIN travel in one packet, so the read that takes them already knows the
                    // stream ended. The read after it returns zero without the gate.
                    owner.MarkReadClosed();
                }

                if (extended)
                {
                    owner._session.ScheduleFlush();
                }

#if QUIC_TRACE
                QuicTrace.Record(QuicTrace.TraceKind.ReadReturn, owner._session.LocalEndPoint.Port, count);
#endif
                result = count;
                error = null;
                return StepResult.Done;
            }

            result = 0;
            return EndOrPark(generation, readClosed, connectionClosed, out error);
        }

        private StepResult PullSlab(ManagedQuicStream owner, Span<byte> destination, int generation, out int result, out Exception? error)
        {
            byte[] slab = ArrayPool<byte>.Shared.Rent(ReadAheadBytes);
            int pulled;
            try
            {
                pulled = owner._session.CopyDeliveredAndExtend(
                    owner, slab.AsSpan(0, ReadAheadBytes),
                    out bool extended, out bool readClosed, out bool connectionClosed);
                if (pulled > 0)
                {
                    error = null;
                    return KeepSlab(slab, destination, generation, pulled, extended, readClosed, out result);
                }

                ArrayPool<byte>.Shared.Return(slab);
                result = 0;
                return EndOrPark(generation, readClosed, connectionClosed, out error);
            }
            catch
            {
                // The slab is only stored when the pull returned bytes, so nothing else can own it here.
                ArrayPool<byte>.Shared.Return(slab);
                throw;
            }
        }

        private StepResult KeepSlab(byte[] slab, Span<byte> destination, int generation, int pulled, bool extended, bool readClosed, out int result)
        {
            ManagedQuicStream owner = _owner;
            if (readClosed)
            {
                owner.MarkReadClosed();
            }

            if (extended)
            {
                owner._session.ScheduleFlush();
            }

            bool coreDrained = pulled < ReadAheadBytes;
            int take = Math.Min(pulled, destination.Length);
            slab.AsSpan(0, take).CopyTo(destination);
            if (pulled > take)
            {
                owner.StashReadAhead(slab, take, pulled, generation, coreDrained);
            }
            else
            {
                ArrayPool<byte>.Shared.Return(slab);
                if (coreDrained)
                {
                    owner.NoteCoreDrainedAt(generation);
                }
            }

            result = take;
#if QUIC_TRACE
            QuicTrace.Record(QuicTrace.TraceKind.ReadReturn, owner._session.LocalEndPoint.Port, take);
#endif
            return StepResult.Done;
        }

        // Nothing was delivered: report the end of the stream, or wait for the next Notify.
        private StepResult EndOrPark(int generation, bool readClosed, bool connectionClosed, out Exception? error)
        {
            error = null;
            if (readClosed || connectionClosed)
            {
                if (readClosed)
                {
                    _owner.MarkReadClosed();
                }

                if (_owner.IsReadAborted)
                {
                    error = _owner.ReadAbortException();
                }
                else if (_owner.PeerResetPending)
                {
                    error = _owner.PeerResetException();
                }
                else if (!readClosed && !_owner.IsDisposed)
                {
                    error = ConnectionClosedException();
                }

                return StepResult.Done;
            }

            return Wait(generation);
        }

        // Registers the cancel token if needed, then parks. LookAgain means a Notify landed between the look and the park.
        private StepResult Wait(int generation)
        {
            // The registration comes before the park, so a cancel that lands in between is seen by the park, which refuses a cancelled token.
            if (!_registered && Token.CanBeCanceled)
            {
                _registration = Token.UnsafeRegister(static state => ((ReadOp)state!).Cancel(), this);
                _registered = true;
            }

#if QUIC_TRACE
            QuicTrace.Record(QuicTrace.TraceKind.ReadWait, _owner._session.LocalEndPoint.Port, 0);
#endif
            if (_owner.Park(this, generation))
            {
                return StepResult.Pending;
            }

            // A Notify came between the look and the park. Look again rather than report an end that was never observed.
            return StepResult.LookAgain;
        }

        private void Unregister()
        {
            if (_registered)
            {
                // Disposed first, so a cancel that is still running ends before the operation is reused.
                _registration.Dispose();
                _registered = false;
            }
        }

        private void Finish(int result, Exception? error, bool inlineContinuation = false, List<ReadOp>? deferredInline = null)
        {
            Unregister();
            // A direct handoff publishes on the receive thread and does not return through Step. Abort may have
            // already won, or may win while this result is still unpublished. A successful byte count or a clean
            // end is not delivered once the local read abort is visible. Cancel stays a cancellation.
            // The result is published under the same gate Abort uses to detach the read. A continuation that ran
            // inline could re-enter that gate, so the default path queues it even when the caller is already on
            // the pool. The opted-in bulk path below publishes outside the gate instead.
            if (!inlineContinuation)
            {
                lock (_owner._readGate)
                {
                    if (!TryPostLocked(ref result, ref error))
                    {
                        return;
                    }

                    _core.RunContinuationsAsynchronously = true;
                    Publish(result, error);
                }

                return;
            }

            lock (_owner._readGate)
            {
                if (!TryPostLocked(ref result, ref error))
                {
                    return;
                }

                _core.RunContinuationsAsynchronously = false;
            }

            if (deferredInline is not null)
            {
                // The caller holds a lock that must not span the continuation (the connection dispatch lock).
                // The result is already posted under the read gate, so a later Abort cannot publish a second
                // result; the caller publishes this one after releasing its lock.
                _deferredResult = result;
                _deferredError = error;
                deferredInline.Add(this);
                return;
            }

            // The hot-path copy continuation runs inline on the delivering thread. Publish outside the read gate so
            // the continuation's next read can take the gate without re-entering it.
            Publish(result, error);
        }

        internal void PublishDeferred() => Publish(_deferredResult, _deferredError);

        private bool TryPostLocked(ref int result, ref Exception? error)
        {
            short version = _core.Version;
            if (_postedVersion == version)
            {
                return false;
            }

            if (error is not OperationCanceledException && _owner.IsReadAborted)
            {
                error = _owner.ReadAbortException();
                result = 0;
            }

            _postedVersion = version;
            return true;
        }

        private void Publish(int result, Exception? error)
        {
            if (error is null)
            {
                _core.SetResult(result);
            }
            else
            {
                _core.SetException(error);
            }
        }

        int IValueTaskSource<int>.GetResult(short token)
        {
            try
            {
                return _core.GetResult(token);
            }
            finally
            {
                _core.Reset();
                _owner.Release(this);
            }
        }

        ValueTaskSourceStatus IValueTaskSource<int>.GetStatus(short token) => _core.GetStatus(token);

        void IValueTaskSource<int>.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);
    }

    internal bool PeerStoppedSending => TryObservePeerStop(out _);

    // STOP_SENDING is rare. While the abort generation is unchanged, a write or a paused-writer check stays off the
    // connection gate. A moved generation still takes the gate once and caches the stop on this stream.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryObservePeerStop(out long peerStop)
    {
        peerStop = 0;
        if (Volatile.Read(ref _peerStopped) != 0)
        {
            peerStop = _abortError;
            return true;
        }

        int epoch = _session.PeerAbortEpoch;
        if (epoch == _seenPeerStopEpoch)
        {
            return false;
        }

        if (_session.TryGetPeerStop((ulong)Id, out peerStop))
        {
            _abortError = peerStop;
            Volatile.Write(ref _peerStopped, 1);
            return true;
        }

        _seenPeerStopEpoch = epoch;
        return false;
    }

    private void ThrowIfPeerStoppedWrite()
    {
        if (!TryObservePeerStop(out long peerStop))
        {
            return;
        }

        // STOP_SENDING already closed this send side. A later write, including one that also ends the stream,
        // reports that abort. Treating it as a finished completion would drop the bytes and return success.
        _abortError = peerStop;
        Volatile.Write(ref _writeAborted, 1);
        throw StreamAbortedException(peerStop);
    }

    internal int StreamSendPending => _session.StreamSendPending((ulong)Id);

    internal int StreamSendUnsent => _session.StreamSendUnsent((ulong)Id);

    internal void GetStreamSendBacklog(out int unsent, out int pending) =>
        _session.GetStreamSendBacklog((ulong)Id, out unsent, out pending);

    internal bool ClientResetObserved
    {
        get
        {
            if (PeerStoppedSending || Volatile.Read(ref _writeAborted) != 0 || PeerResetPending)
            {
                return true;
            }

            int epoch = _session.PeerAbortEpoch;
            if (epoch == _seenPeerAbortEpoch)
            {
                return false;
            }

            if (_session.TryGetPeerReset((ulong)Id, _offset, out long error))
            {
                _peerResetError = error;
                Volatile.Write(ref _peerReset, 1);
                _seenPeerAbortEpoch = epoch;
                return true;
            }

            // The session flag survives a retired stream. Copy it onto this stream so a later
            // session dispose cannot hide a reset the driver already observed.
            if (_session.PeerResetSeen((ulong)Id))
            {
                if (_session.TryGetPeerReset((ulong)Id, _offset, out long resetError))
                {
                    _peerResetError = resetError;
                }

                Volatile.Write(ref _peerReset, 1);
                _seenPeerAbortEpoch = epoch;
                return true;
            }

            _seenPeerAbortEpoch = epoch;
            return false;
        }
    }

    internal ValueTask WaitForSendRoomAsync() => _session.WaitForStreamSendRoom((ulong)Id);

    private bool IsReadAborted => Volatile.Read(ref _readAborted) != 0;

    private long AbortError => _abortError;

    private QuicException ReadAbortException() =>
        StreamAbortedException(_abortError);

    private void Release(ReadOp operation) => Interlocked.CompareExchange(ref _spare, operation, null);
}
#pragma warning restore CA1416
