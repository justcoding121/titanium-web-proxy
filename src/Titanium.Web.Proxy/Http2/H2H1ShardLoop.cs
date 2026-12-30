using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Web.Proxy.Http2;

/// <summary>
///     Admission and shard choice for the connection-affine H2→H1 shard loop. A client connection is pinned
///     once to one reactor shard; every origin socket it dials registers on that same shard.
/// </summary>
internal static class H2H1ShardAdmission
{
    internal static bool IsEligible(
        bool connectionEligible,
        bool clientCleartext,
        bool clientTlsDetachable,
        bool originCleartext,
        bool linuxEpollEnabled)
    {
        if (!connectionEligible || !linuxEpollEnabled || !originCleartext)
            return false;

        return clientCleartext || clientTlsDetachable;
    }

    internal static bool TryResolveShard(
        bool connectionEligible,
        bool clientCleartext,
        bool clientTlsDetachable,
        bool originCleartext,
        bool linuxEpollEnabled,
        int clientDescriptor,
        int shardCount,
        out int shardIndex)
    {
        shardIndex = -1;
        if (clientDescriptor < 0 || shardCount <= 0)
            return false;
        if (!IsEligible(connectionEligible, clientCleartext, clientTlsDetachable, originCleartext, linuxEpollEnabled))
            return false;

        shardIndex = ((clientDescriptor % shardCount) + shardCount) % shardCount;
        return true;
    }

    internal static bool TryAdmit(
        Http2ConnectionState connectionState,
        H2H1BridgeContext context,
        bool clientCleartext,
        bool clientTlsDetachable,
        bool originCleartext,
        int clientDescriptor,
        bool linuxEpollEnabled,
        int shardCount)
    {
        ArgumentNullException.ThrowIfNull(connectionState);
        ArgumentNullException.ThrowIfNull(context);
        if (!TryResolveShard(context.Eligible, clientCleartext, clientTlsDetachable, originCleartext,
                linuxEpollEnabled, clientDescriptor, shardCount, out int shardIndex))
            return false;

        connectionState.LoopAffine = true;
        connectionState.LoopShardIndex = shardIndex;
        context.LoopShardIndex = shardIndex;
        return true;
    }
}

/// <summary>
///     Single-writer, zero-lock queue of client-bound H2 wire frames for one shard-loop turn. Buffers are
///     rented from <see cref="Http2WireBufferPool" /> and returned as soon as the non-blocking socket send
///     consumes them, so a partial send leaves the unconsumed tail queued without re-encrypting it.
/// </summary>
internal sealed class H2H1LoopWriterQueue
{
    internal const int MaxQueuedBuffers = 32;

    // A loop-affine connection can produce client-bound frames on the shard thread itself (origin-read
    // continuations). Blocking that producer on a full ring would deadlock the single-writer shard turn,
    // so frames beyond the ring wait in a bounded overflow tail that the same shard flush drains in order.
    internal const int MaxPendingBuffers = 512;

    private readonly System.Threading.Lock _gate = new();
    private readonly Http2WireBufferPool _pool;
    private readonly byte[]?[] _buffers = new byte[]?[MaxQueuedBuffers];
    private readonly int[] _lengths = new int[MaxQueuedBuffers];
    private readonly int[] _offsets = new int[MaxQueuedBuffers];
    private readonly Http2FrameWriter.IBatchWriteCompletion?[] _completions =
        new Http2FrameWriter.IBatchWriteCompletion?[MaxQueuedBuffers];
    private List<DeferredFrame>? _deferred;
    private int _deferredStart;
    private int _head;
    private int _count;
    private long _rents;
    private long _returns;
    private long _pendingBytes;

    private struct DeferredFrame
    {
        internal byte[] Buffer;
        internal int Offset;
        internal int Length;
        internal Http2FrameWriter.IBatchWriteCompletion? Completion;
    }

    internal H2H1LoopWriterQueue(Http2WireBufferPool pool)
    {
        ArgumentNullException.ThrowIfNull(pool);
        _pool = pool;
    }

    private int DeferredCount => _deferred == null ? 0 : _deferred.Count - _deferredStart;

    internal int Count { get { lock (_gate) return _count + DeferredCount; } }
    internal long Rents { get { lock (_gate) return _rents; } }
    internal long Returns { get { lock (_gate) return _returns; } }
    internal bool IsBalanced { get { lock (_gate) return _rents == _returns; } }
    internal long PendingBytes { get { lock (_gate) return _pendingBytes; } }

    /// <summary>Appends one already-framed write. Returns false without renting when the ring is full.</summary>
    internal bool TryEnqueue(ReadOnlySpan<byte> frame) => TryEnqueueCore(frame, allowDeferred: false, null);

    /// <summary>
    ///     Appends one already-framed write, using the bounded overflow tail when the primary ring is full.
    ///     Returns false without renting only when the total pending cap is reached.
    /// </summary>
    internal bool TryEnqueueOrDefer(ReadOnlySpan<byte> frame) =>
        TryEnqueueCore(frame, allowDeferred: true, null);

    internal bool TryEnqueueOrDefer(ReadOnlySpan<byte> frame, Http2FrameWriter.IBatchWriteCompletion? completion) =>
        TryEnqueueCore(frame, allowDeferred: true, completion);

    private bool TryEnqueueCore(ReadOnlySpan<byte> frame, bool allowDeferred,
        Http2FrameWriter.IBatchWriteCompletion? completion)
    {
        if (frame.IsEmpty)
            return false;

        lock (_gate)
        {
            if (DeferredCount == 0 && _count < MaxQueuedBuffers)
            {
                byte[] buffer = _pool.Rent(frame.Length);
                frame.CopyTo(buffer);
                int tail = (_head + _count) % MaxQueuedBuffers;
                _buffers[tail] = buffer;
                _lengths[tail] = frame.Length;
                _offsets[tail] = 0;
                _completions[tail] = completion;
                _count++;
                _rents++;
                _pendingBytes += frame.Length;
                return true;
            }

            if (!allowDeferred || _count + DeferredCount >= MaxPendingBuffers)
                return false;

            byte[] deferredBuffer = _pool.Rent(frame.Length);
            frame.CopyTo(deferredBuffer);
            _deferred ??= new List<DeferredFrame>();
            _deferred.Add(new DeferredFrame
            {
                Buffer = deferredBuffer, Offset = 0, Length = frame.Length, Completion = completion
            });
            _rents++;
            _pendingBytes += frame.Length;
            return true;
        }
    }

    /// <summary>Copies pending bytes from the head without consuming them, for a non-blocking send.</summary>
    internal int CopyTo(Span<byte> destination)
    {
        lock (_gate)
        {
            int written = 0;
            int slot = _head;
            for (int remaining = _count; remaining > 0 && written < destination.Length; remaining--)
            {
                byte[]? buffer = _buffers[slot];
                if (buffer is null)
                    break;

                int offset = _offsets[slot];
                int available = _lengths[slot] - offset;
                int copy = Math.Min(available, destination.Length - written);
                buffer.AsSpan(offset, copy).CopyTo(destination.Slice(written));
                written += copy;
                slot = (slot + 1) % MaxQueuedBuffers;
            }

            if (written < destination.Length && _deferred != null)
            {
                for (int i = _deferredStart; i < _deferred.Count && written < destination.Length; i++)
                {
                    DeferredFrame item = _deferred[i];
                    int available = item.Length - item.Offset;
                    int copy = Math.Min(available, destination.Length - written);
                    item.Buffer.AsSpan(item.Offset, copy).CopyTo(destination.Slice(written));
                    written += copy;
                }
            }

            return written;
        }
    }

    /// <summary>Consumes bytes reported as sent by the flush and returns fully consumed buffers to the pool.</summary>
    internal void Consume(int bytes)
    {
        List<Http2FrameWriter.IBatchWriteCompletion>? completed = null;
        lock (_gate)
        {
            ConsumeLocked(bytes, ref completed);
        }

        InvokeCompletions(completed);
    }

    /// <summary>
    ///     Consumes plaintext sealed into the loop's cipher buffer and collects the completions of frames
    ///     whose last byte just sealed, so the caller can signal them only after the ciphertext is sent.
    /// </summary>
    internal void Consume(int bytes, List<Http2FrameWriter.IBatchWriteCompletion> collected)
    {
        List<Http2FrameWriter.IBatchWriteCompletion>? completed = null;
        lock (_gate)
        {
            ConsumeLocked(bytes, ref completed);
        }

        if (completed != null)
            collected.AddRange(completed);
    }

    private void ConsumeLocked(int bytes, ref List<Http2FrameWriter.IBatchWriteCompletion>? completed)
    {
        if (bytes < 0 || bytes > _pendingBytes)
            throw new ArgumentOutOfRangeException(nameof(bytes));

        while (bytes > 0)
        {
            if (_count > 0)
            {
                int available = _lengths[_head] - _offsets[_head];
                int take = Math.Min(available, bytes);
                _offsets[_head] += take;
                bytes -= take;
                _pendingBytes -= take;
                if (_offsets[_head] == _lengths[_head])
                    ReturnHead(ref completed);
                continue;
            }

            if (_deferred != null && _deferredStart < _deferred.Count)
            {
                DeferredFrame item = _deferred[_deferredStart];
                int available = item.Length - item.Offset;
                int take = Math.Min(available, bytes);
                item.Offset += take;
                bytes -= take;
                _pendingBytes -= take;
                if (item.Offset == item.Length)
                {
                    _deferredStart++;
                    _pool.Return(item.Buffer);
                    _returns++;
                    if (item.Completion != null)
                        (completed ??= new()).Add(item.Completion);
                    if (_deferredStart == _deferred.Count)
                    {
                        _deferred.Clear();
                        _deferredStart = 0;
                    }
                    else if (_deferredStart >= 64 && _deferredStart * 2 >= _deferred.Count)
                    {
                        _deferred.RemoveRange(0, _deferredStart);
                        _deferredStart = 0;
                    }
                }
                else
                {
                    _deferred[_deferredStart] = item;
                }

                continue;
            }

            break;
        }
    }

    /// <summary>Teardown path: drops every queued buffer back to the pool and abandons its completion.</summary>
    internal void ReturnAll()
    {
        List<Http2FrameWriter.IBatchWriteCompletion>? completed = null;
        lock (_gate)
        {
            while (_count > 0)
                ReturnHead(ref completed);
            if (_deferred != null && _deferredStart < _deferred.Count)
            {
                for (int i = _deferredStart; i < _deferred.Count; i++)
                {
                    DeferredFrame item = _deferred[i];
                    _pendingBytes -= item.Length - item.Offset;
                    _pool.Return(item.Buffer);
                    _returns++;
                    if (item.Completion != null)
                        (completed ??= new()).Add(item.Completion);
                }

                _deferred.Clear();
                _deferredStart = 0;
            }
        }

        InvokeCompletions(completed);
    }

    private void ReturnHead(ref List<Http2FrameWriter.IBatchWriteCompletion>? completed)
    {
        byte[]? buffer = _buffers[_head];
        int remaining = _lengths[_head] - _offsets[_head];
        var completion = _completions[_head];
        _buffers[_head] = null;
        _lengths[_head] = 0;
        _offsets[_head] = 0;
        _completions[_head] = null;
        _pendingBytes -= remaining;
        _head = (_head + 1) % MaxQueuedBuffers;
        _count--;
        if (buffer is not null)
        {
            _pool.Return(buffer);
            _returns++;
        }

        if (completion != null)
            (completed ??= new()).Add(completion);
    }

    internal static void InvokeCompletions(List<Http2FrameWriter.IBatchWriteCompletion>? completed)
    {
        if (completed == null)
            return;

        foreach (var completion in completed)
        {
            try
            {
                completion.OnBatchWritten();
            }
            catch (Exception)
            {
                // A failed completion must not block draining the remaining queued slots.
            }
        }
    }
}

/// <summary>
///     Turn-local list of work ready to be granted after the read phase. Frames append during parsing; the
///     grant phase walks and clears it, so a slow origin write never runs inline in the frame reader.
/// </summary>
internal sealed class H2H1TurnReadyList<T>
{
    private T[] _items = new T[4];

    internal int Count { get; private set; }

    internal T this[int index] => _items[index];

    internal void Add(T item)
    {
        if (Count == _items.Length)
            Array.Resize(ref _items, _items.Length * 2);
        _items[Count++] = item;
    }

    internal void Clear()
    {
        if (Count > 0)
            Array.Clear(_items, 0, Count);
        Count = 0;
    }
}

/// <summary>
///     One complete HTTP/2 frame parsed from the admitted client socket on the shard turn. The buffer holds the
///     full wire frame (9-byte header + payload) rented from <see cref="Http2WireBufferPool" /> and is returned
///     once the frame has been handed to the frame reader.
/// </summary>
internal readonly struct H2H1ParsedFrame
{
    internal H2H1ParsedFrame(byte[] buffer, int totalLength, Http2FrameType type, Http2FrameFlag flags, int streamId,
        int payloadLength)
    {
        Buffer = buffer;
        TotalLength = totalLength;
        Type = type;
        Flags = flags;
        StreamId = streamId;
        PayloadLength = payloadLength;
    }

    internal byte[] Buffer { get; }
    internal int TotalLength { get; }
    internal Http2FrameType Type { get; }
    internal Http2FrameFlag Flags { get; }
    internal int StreamId { get; }
    internal int PayloadLength { get; }
}

/// <summary>
///     Non-blocking client-leg sink owned by the shard loop. The loop thread is the only writer, so
///     no <c>ClientWriteLock</c> is taken.
/// </summary>
internal interface IH2H1LoopClientSink
{
    /// <summary>Posts a flush turn onto the owning reactor shard thread.</summary>
    bool TryPost(Action work);

    /// <summary>
    ///     Awaits a write of <paramref name="buffer" /> on the reactor thread, returning the bytes accepted.
    ///     A short return (partial write) leaves the remainder for the next flush phase.
    /// </summary>
    ValueTask<int> WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken);

    /// <summary>
    ///     Attempts one non-blocking read of client inbound bytes on the reactor thread. Returns
    ///     <see langword="false" /> when the stream has no non-blocking reader and must use the async path.
    /// </summary>
    bool TryReadNonBlocking(Span<byte> destination, out int count, out bool wouldBlock, out bool eof,
        out Exception? error);

    /// <summary>Installs or clears the reactor read-edge callback that schedules the intake turn.</summary>
    void SetReadReadyCallback(Action? callback);
}

/// <summary>Loop-local TLS record codec used by the flush phase to encrypt queued plaintext.</summary>
internal interface IH2H1LoopTlsCodec
{
    /// <summary>Encrypts <paramref name="plaintext" /> into <paramref name="destination" /> and returns the ciphertext length.</summary>
    int Encrypt(ReadOnlySpan<byte> plaintext, Span<byte> destination);
}

/// <summary>Loop-local TLS record codec that also decrypts inbound ciphertext records on the shard turn.</summary>
internal interface IH2H1LoopTlsInbound
{
    /// <summary>Free ciphertext buffer space for the next non-blocking socket read.</summary>
    Span<byte> GetCipherWriteSpan();

    /// <summary>Commits ciphertext bytes read from the socket into the decoder buffer.</summary>
    void CommitCipher(int count);

    /// <summary>
    ///     Decrypts complete buffered records into <paramref name="destination" />. Returns the plaintext bytes
    ///     written; <paramref name="error" /> is set on a TLS record failure.
    /// </summary>
    int DecryptInto(Span<byte> destination, out Exception? error);
}

/// <summary>Loop-local TLS control-record support, such as answering a KeyUpdate request.</summary>
internal interface IH2H1LoopTlsControl
{
    bool HasPendingControl { get; }

    /// <summary>Seals the pending control record into <paramref name="destination" /> and applies any key rotation.</summary>
    int SealPendingControl(Span<byte> destination);
}

/// <summary>
///     Connection-affine H2-to-H1 turn state machine state for one admitted connection. It owns the loop-local
///     writer queue and the deferred grant list: frames appended by the async frame reader are flushed on the
///     shard thread, and grants run only in the grant phase, never inline in the reader. When a managed-TLS
///     codec is supplied, already-encrypted ciphertext is always drained before another record is encrypted.
/// </summary>
internal sealed class H2H1ShardLoop : IDisposable
{
    internal const int MaxFlushChunkBytes = 16 * 1024;
    internal const int MaxCipherBytes = MaxFlushChunkBytes + 512;
    private const int InboundBufferBytes = 32 * 1024;

    private readonly H2H1LoopWriterQueue _frames;
    private readonly List<Http2FrameWriter.IBatchWriteCompletion> _cipherCompletions = new();
    private readonly System.Threading.Lock _cipherCompletionGate = new();
    private readonly IH2H1LoopClientSink _sink;
    private readonly IH2H1LoopTlsCodec? _tls;
    private readonly IH2H1LoopTlsInbound? _tlsInbound;
    private readonly IH2H1LoopTlsControl? _tlsControl;
    private readonly Http2WireBufferPool _wirePool = Http2WireBufferPool.Shared;
    private readonly H2H1TurnReadyList<Action> _grants = new();
    private readonly System.Threading.Lock _grantGate = new();
    private readonly byte[] _scratch = new byte[MaxFlushChunkBytes];
    private readonly byte[] _cipher = new byte[MaxCipherBytes];
    private readonly byte[] _inbound = new byte[InboundBufferBytes];
    private readonly H2H1TurnReadyList<int> _inboundReady = new();
    private readonly H2H1TurnReadyList<H2H1ParsedFrame> _parsedReady = new();
    private readonly Queue<H2H1ParsedFrame> _delivery = new();
    private readonly LoopReadSource _readSource = new();
    private H2H1ParsedFrame _currentFrame;
    private int _currentFrameOffset;
    private int _cipherSent;
    private int _cipherLength;
    private int _flushScheduled;
    private int _flushActive;
    private int _flushPending;
    private int _disposed;
    private long _bytesSent;
    private long _flushTurns;
    private int _inboundStart;
    private int _inboundEnd;
    private int _rawFrameRemaining;
    private int _inboundWaiting;
    private int _inboundReadScheduled;
    private int _parsedHeadersFrames;
    private int _parsedDataFrames;
    private int _parsedSettingsFrames;
    private int _parsedWindowUpdateFrames;
    private int _parsedOtherFrames;
    private Memory<byte> _pendingRead;
    private CancellationToken _pendingToken;
    private CancellationTokenRegistration _readCancellation;

    internal H2H1ShardLoop(IH2H1LoopClientSink sink, IH2H1LoopTlsCodec? tls = null,
        H2H1LoopWriterQueue? frames = null)
    {
        ArgumentNullException.ThrowIfNull(sink);
        _sink = sink;
        _tls = tls;
        _tlsInbound = tls as IH2H1LoopTlsInbound;
        _tlsControl = tls as IH2H1LoopTlsControl;
        _frames = frames ?? new H2H1LoopWriterQueue(Http2WireBufferPool.Shared);
        _sink.SetReadReadyCallback(ScheduleInboundRead);
    }

    internal int PendingFrames => _frames.Count;
    internal long PendingBytes => _frames.PendingBytes;
    internal bool RentsBalanced => _frames.IsBalanced;
    internal long Rents => _frames.Rents;
    internal long Returns => _frames.Returns;
    internal long BytesSent => Interlocked.Read(ref _bytesSent);
    internal long FlushTurns => Interlocked.Read(ref _flushTurns);
    internal int PendingGrantCount { get { lock (_grantGate) return _grants.Count; } }
    internal int PendingInboundReady => _inboundReady.Count;
    internal int PendingParsedReady => _parsedReady.Count;
    internal int BufferedInboundBytes => _inboundEnd - _inboundStart;
    internal int ParsedHeadersFrames => Volatile.Read(ref _parsedHeadersFrames);
    internal int ParsedDataFrames => Volatile.Read(ref _parsedDataFrames);
    internal int ParsedSettingsFrames => Volatile.Read(ref _parsedSettingsFrames);
    internal int ParsedWindowUpdateFrames => Volatile.Read(ref _parsedWindowUpdateFrames);
    internal bool HasDeliverable => _currentFrame.TotalLength > 0 || _delivery.Count > 0
                                    || (_rawFrameRemaining > 0 && _inboundStart < _inboundEnd);

    /// <summary>
    ///     Loop-owned client inbound read. Delivered bytes come from frames parsed on the shard turn (or from
    ///     the raw passthrough tail of an oversized frame). Buffered bytes return synchronously; otherwise the
    ///     read parks and a shard turn performs the non-blocking recv, parses complete frames into the
    ///     turn-local ready list, and publishes them from the turn's ready phase.
    /// </summary>
    internal ValueTask<int> ReadClientAsync(Memory<byte> destination, CancellationToken cancellationToken)
    {
        if (destination.Length == 0)
            return new ValueTask<int>(0);
        if (cancellationToken.IsCancellationRequested)
            return ValueTask.FromCanceled<int>(cancellationToken);
        if (HasDeliverable)
            return new ValueTask<int>(CopyInboundOut(destination.Span));
        if (Volatile.Read(ref _disposed) != 0)
            return ValueTask.FromException<int>(new ObjectDisposedException(nameof(H2H1ShardLoop)));
        if (Volatile.Read(ref _inboundWaiting) != 0)
            throw new InvalidOperationException("Overlapping loop-affine inbound reads are not supported.");

        _pendingRead = destination;
        _pendingToken = cancellationToken;
        _readSource.Reset();
        short version = _readSource.Version;
        Volatile.Write(ref _inboundWaiting, 1);
        if (cancellationToken.CanBeCanceled)
        {
            _readCancellation = cancellationToken.UnsafeRegister(static state =>
            {
                var loop = (H2H1ShardLoop)state!;
                loop.CompletePendingRead(0, new OperationCanceledException(loop._pendingToken),
                    fromCancellation: true);
            }, this);
        }

        ScheduleInboundRead();
        return new ValueTask<int>(_readSource, version);
    }

    private void ScheduleInboundRead()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        if (Volatile.Read(ref _inboundWaiting) == 0)
            return;
        if (Interlocked.CompareExchange(ref _inboundReadScheduled, 1, 0) != 0)
            return;
        if (!_sink.TryPost(RunInboundReadOnShard))
            Interlocked.Exchange(ref _inboundReadScheduled, 0);
    }

    /// <summary>
    ///     Shard turn for an admitted connection: non-blocking recv, parse complete frames into the turn-local
    ///     ready list, publish them in the ready phase, then complete the parked frame-reader read inline so the
    ///     frame dispatch (HEADERS decode, sessionless stream start) runs on this shard thread, followed by the
    ///     deferred grant and flush phases.
    /// </summary>
    private void RunInboundReadOnShard()
    {
        Interlocked.Exchange(ref _inboundReadScheduled, 0);
        if (Volatile.Read(ref _disposed) != 0)
            return;
        if (Volatile.Read(ref _inboundWaiting) == 0)
            return;

        for (int reads = 0; reads < 32; reads++)
        {
            CompactInbound();
            if (_inboundEnd == _inbound.Length)
                break;

            if (_tlsInbound is { } tlsInbound)
            {
                int produced = DecryptTlsInbound(tlsInbound, out Exception? decryptError);
                if (decryptError != null)
                {
                    CompletePendingRead(0, decryptError);
                    return;
                }

                if (produced > 0)
                {
                    RunInboundReadyPhase();
                    if (HasDeliverable)
                    {
                        CompletePendingRead(CopyInboundOut(_pendingRead.Span), null);
                        RunGrantPhase();
                        _ = FlushAsync();
                        return;
                    }
                }

                if (_inboundEnd == _inbound.Length)
                    break;

                Span<byte> cipherSpan = tlsInbound.GetCipherWriteSpan();
                if (cipherSpan.IsEmpty)
                    break;
                if (!_sink.TryReadNonBlocking(cipherSpan, out int cipherCount, out bool cipherWouldBlock,
                        out bool cipherEof, out Exception? cipherError))
                {
                    CompletePendingRead(0, new IOException("The client leg does not support loop-affine intake."));
                    return;
                }

                if (cipherError != null)
                {
                    CompletePendingRead(0, cipherError);
                    return;
                }

                if (cipherCount > 0)
                {
                    tlsInbound.CommitCipher(cipherCount);
                    int delivered = DecryptTlsInbound(tlsInbound, out decryptError);
                    if (decryptError != null)
                    {
                        CompletePendingRead(0, decryptError);
                        return;
                    }

                    if (delivered > 0)
                    {
                        RunInboundReadyPhase();
                        if (HasDeliverable)
                        {
                            CompletePendingRead(CopyInboundOut(_pendingRead.Span), null);
                            RunGrantPhase();
                            _ = FlushAsync();
                            return;
                        }
                    }

                    if (cipherWouldBlock)
                        break;
                    continue;
                }

                if (cipherEof)
                {
                    CompletePendingRead(0, null);
                    return;
                }

                if (!cipherWouldBlock)
                {
                    CompletePendingRead(0, null);
                    return;
                }

                break;
            }

            if (!_sink.TryReadNonBlocking(_inbound.AsSpan(_inboundEnd), out int count, out bool wouldBlock,
                    out bool eof, out Exception? error))
            {
                CompletePendingRead(0, new IOException("The client leg does not support loop-affine intake."));
                return;
            }

            if (error != null)
            {
                CompletePendingRead(0, error);
                return;
            }

            if (count > 0)
            {
                _inboundEnd += count;
                _inboundReady.Add(count);
                if (_rawFrameRemaining == 0)
                    ParseInboundFrames();
                RunInboundReadyPhase();
                if (HasDeliverable)
                {
                    CompletePendingRead(CopyInboundOut(_pendingRead.Span), null);
                    RunGrantPhase();
                    _ = FlushAsync();
                    return;
                }

                if (wouldBlock)
                    break;
                continue;
            }

            if (eof)
            {
                CompletePendingRead(0, null);
                return;
            }

            if (!wouldBlock)
            {
                CompletePendingRead(0, null);
                return;
            }

            break;
            // wouldBlock: the epoll read-edge callback re-schedules this turn when bytes arrive.
        }
    }

    private int DecryptTlsInbound(IH2H1LoopTlsInbound tlsInbound, out Exception? error)
    {
        error = null;
        int total = 0;
        while (_inboundEnd < _inbound.Length)
        {
            int written = tlsInbound.DecryptInto(_inbound.AsSpan(_inboundEnd), out error);
            if (error != null)
                return total;
            if (written <= 0)
                break;
            _inboundEnd += written;
            _inboundReady.Add(written);
            if (_rawFrameRemaining == 0)
                ParseInboundFrames();
            total += written;
        }

        return total;
    }

    private void CompactInbound()
    {
        if (_inboundStart == _inboundEnd)
        {
            _inboundStart = 0;
            _inboundEnd = 0;
            return;
        }

        if (_inboundStart > 0 && _inboundEnd == _inbound.Length)
        {
            int available = _inboundEnd - _inboundStart;
            Buffer.BlockCopy(_inbound, _inboundStart, _inbound, 0, available);
            _inboundStart = 0;
            _inboundEnd = available;
        }
    }

    /// <summary>
    ///     Parses complete HTTP/2 frames from the shard-owned inbound buffer and appends each one to the
    ///     turn-local ready list. Never runs grants or origin I/O. A frame larger than the inbound buffer
    ///     switches to raw passthrough until its remaining wire bytes have been handed to the reader.
    /// </summary>
    private void ParseInboundFrames()
    {
        while (true)
        {
            int available = _inboundEnd - _inboundStart;
            if (available < 9)
                return;

            ReadOnlySpan<byte> span = _inbound.AsSpan(_inboundStart, available);
            int length = (span[0] << 16) | (span[1] << 8) | span[2];
            var type = (Http2FrameType)span[3];
            var flags = (Http2FrameFlag)span[4];
            int streamId = ((span[5] & 0x7f) << 24) | (span[6] << 16) | (span[7] << 8) | span[8];
            int total = 9 + length;
            if (total > _inbound.Length)
            {
                _rawFrameRemaining = total;
                return;
            }

            if (available < total)
                return;

            byte[] buffer = _wirePool.Rent(total);
            span.Slice(0, total).CopyTo(buffer);
            _parsedReady.Add(new H2H1ParsedFrame(buffer, total, type, flags, streamId, length));
            switch (type)
            {
                case Http2FrameType.Headers:
                    Interlocked.Increment(ref _parsedHeadersFrames);
                    break;
                case Http2FrameType.Data:
                    Interlocked.Increment(ref _parsedDataFrames);
                    break;
                case Http2FrameType.Settings:
                    Interlocked.Increment(ref _parsedSettingsFrames);
                    break;
                case Http2FrameType.WindowUpdate:
                    Interlocked.Increment(ref _parsedWindowUpdateFrames);
                    break;
                default:
                    Interlocked.Increment(ref _parsedOtherFrames);
                    break;
            }

            _inboundStart += total;
            if (_inboundStart == _inboundEnd)
            {
                _inboundStart = 0;
                _inboundEnd = 0;
            }
        }
    }

    private void RunInboundReadyPhase()
    {
        _inboundReady.Clear();
        for (int i = 0; i < _parsedReady.Count; i++)
            _delivery.Enqueue(_parsedReady[i]);
        _parsedReady.Clear();
    }

    private int CopyInboundOut(Span<byte> destination)
    {
        int written = 0;
        while (written < destination.Length)
        {
            if (_currentFrame.TotalLength > 0)
            {
                int remainingInFrame = _currentFrame.TotalLength - _currentFrameOffset;
                int takeFrame = Math.Min(remainingInFrame, destination.Length - written);
                _currentFrame.Buffer.AsSpan(_currentFrameOffset, takeFrame).CopyTo(destination.Slice(written));
                _currentFrameOffset += takeFrame;
                written += takeFrame;
                if (_currentFrameOffset == _currentFrame.TotalLength)
                {
                    _wirePool.Return(_currentFrame.Buffer);
                    _currentFrame = default;
                    _currentFrameOffset = 0;
                }

                continue;
            }

            int take = CopyNextSource(destination.Slice(written));
            if (take == 0)
                break;
            written += take;
        }

        return written;
    }

    private int CopyNextSource(Span<byte> destination)
    {
        if (_delivery.Count > 0)
        {
            _currentFrame = _delivery.Dequeue();
            _currentFrameOffset = 0;
            int take = Math.Min(_currentFrame.TotalLength, destination.Length);
            _currentFrame.Buffer.AsSpan(0, take).CopyTo(destination);
            _currentFrameOffset = take;
            if (_currentFrameOffset == _currentFrame.TotalLength)
            {
                _wirePool.Return(_currentFrame.Buffer);
                _currentFrame = default;
                _currentFrameOffset = 0;
            }

            return take;
        }

        if (_rawFrameRemaining > 0 && _inboundStart < _inboundEnd)
        {
            int available = _inboundEnd - _inboundStart;
            int take = Math.Min(Math.Min(available, destination.Length), _rawFrameRemaining);
            _inbound.AsSpan(_inboundStart, take).CopyTo(destination);
            _inboundStart += take;
            _rawFrameRemaining -= take;
            if (_inboundStart == _inboundEnd)
            {
                _inboundStart = 0;
                _inboundEnd = 0;
            }

            return take;
        }

        return 0;
    }

    private void CompletePendingRead(int count, Exception? error, bool fromCancellation = false)
    {
        if (Interlocked.Exchange(ref _inboundWaiting, 0) != 1)
            return;

        if (!fromCancellation)
        {
            CancellationTokenRegistration registration = _readCancellation;
            _readCancellation = default;
            try { registration.Dispose(); }
            catch (ObjectDisposedException) { }
        }
        else
        {
            _readCancellation = default;
        }

        if (error == null)
            _readSource.Complete(count);
        else
            _readSource.Fail(error);
    }

    /// <summary>Queues a client-bound H2 wire frame and schedules a flush turn on the shard thread.</summary>
    internal bool TryEnqueueClientFrame(ReadOnlySpan<byte> frame) =>
        TryEnqueueClientFrame(frame, null);

    /// <summary>
    ///     Queues a client-bound H2 wire frame and schedules a flush turn on the shard thread. When
    ///     <paramref name="completion" /> is non-null it is signalled only after the queued frame's bytes
    ///     reach the socket, or when the queue is abandoned on teardown.
    /// </summary>
    internal bool TryEnqueueClientFrame(ReadOnlySpan<byte> frame,
        Http2FrameWriter.IBatchWriteCompletion? completion)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return false;
        if (!_frames.TryEnqueueOrDefer(frame, completion))
            return false;

        ScheduleFlush();
        return true;
    }

    internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>Appends a grant/flow-control action to run after the read phase (never inline).</summary>
    internal void EnqueueGrant(Action grant)
    {
        ArgumentNullException.ThrowIfNull(grant);
        lock (_grantGate)
            _grants.Add(grant);
        ScheduleFlush();
    }

    /// <summary>
    ///     Defers the receive-credit WINDOW_UPDATEs for one grant to the turn flow-control phase. The frames are
    ///     queued on the loop-local writer, so no <c>ClientWriteLock</c> is taken and the shard thread remains
    ///     the sole writer.
    /// </summary>
    internal void EnqueueClientWindowUpdateGrant(int streamId, int connectionBytes, int streamBytes)
    {
        if (connectionBytes <= 0 && (streamBytes <= 0 || streamId == 0))
            return;

        EnqueueGrant(() =>
        {
            if (connectionBytes > 0)
                EnqueueClientWindowUpdateFrame(0, connectionBytes);
            if (streamBytes > 0 && streamId != 0)
                EnqueueClientWindowUpdateFrame(streamId, streamBytes);
        });
    }

    /// <summary>Encodes one WINDOW_UPDATE frame into the loop-local writer queue (grant phase only).</summary>
    internal void EnqueueClientWindowUpdateFrame(int streamId, int increment)
    {
        if (increment <= 0)
            return;

        Span<byte> frame = stackalloc byte[13];
        Http2FrameHeader.Write(frame, 4, Http2FrameType.WindowUpdate, 0, streamId);
        BinaryPrimitives.WriteInt32BigEndian(frame.Slice(9, 4), increment & 0x7fffffff);
        _ = _frames.TryEnqueueOrDefer(frame);
    }

    /// <summary>Runs the deferred grant list and clears it. Returns the number of grants executed.</summary>
    internal int RunGrantPhase()
    {
        lock (_grantGate)
        {
            int count = _grants.Count;
            try
            {
                for (int i = 0; i < count; i++)
                    _grants[i]();
            }
            finally
            {
                _grants.Clear();
            }

            return count;
        }
    }

    private void ScheduleFlush()
    {
        if (Interlocked.CompareExchange(ref _flushScheduled, 1, 0) != 0)
            return;
        if (!_sink.TryPost(RunFlushOnShard))
            Interlocked.Exchange(ref _flushScheduled, 0);
    }

    private void RunFlushOnShard()
    {
        RunGrantPhase();
        _ = FlushAsync();
    }

    /// <summary>
    ///     Flush phase: drains pending ciphertext first (for TLS), then encrypts the next queued plaintext group,
    ///     or writes queued plaintext directly for h2c. Partial writes leave the remainder queued for the next
    ///     turn without re-encrypting already-sealed records. Serialized so an inline dispatch that queues more
    ///     frames cannot run a second flush over the shared scratch/cipher buffers.
    /// </summary>
    internal async Task FlushAsync()
    {
        Interlocked.Exchange(ref _flushScheduled, 0);
        Interlocked.Increment(ref _flushTurns);
        if (Volatile.Read(ref _disposed) != 0)
            return;

        if (Interlocked.CompareExchange(ref _flushActive, 1, 0) != 0)
        {
            Interlocked.Exchange(ref _flushPending, 1);
            return;
        }

        try
        {
            do
            {
                Interlocked.Exchange(ref _flushPending, 0);
                await FlushCoreAsync().ConfigureAwait(false);
            }
            while (Volatile.Read(ref _flushPending) != 0 && Volatile.Read(ref _disposed) == 0);
        }
        finally
        {
            Interlocked.Exchange(ref _flushActive, 0);
            if (Volatile.Read(ref _flushPending) != 0 && Volatile.Read(ref _disposed) == 0)
                ScheduleFlush();
        }
    }

    private async Task FlushCoreAsync()
    {
        try
        {
            while (true)
            {
                if (_tls != null)
                {
                    if (_cipherSent < _cipherLength)
                    {
                        int n = await _sink.WriteAsync(
                            _cipher.AsMemory(_cipherSent, _cipherLength - _cipherSent), CancellationToken.None)
                            .ConfigureAwait(false);
                        if (n <= 0)
                        {
                            AbandonPending();
                            return;
                        }
                        _cipherSent += n;
                        Interlocked.Add(ref _bytesSent, n);
                        if (_cipherSent < _cipherLength)
                            continue;
                        _cipherSent = 0;
                        _cipherLength = 0;
                        CompleteCipherWrites();
                    }

                    if (_tlsControl is { HasPendingControl: true } control)
                    {
                        int controlLength = control.SealPendingControl(_cipher);
                        if (controlLength <= 0)
                            return;
                        _cipherSent = 0;
                        _cipherLength = controlLength;
                        continue;
                    }

                    if (_frames.PendingBytes == 0)
                        return;

                    int plainLength = _frames.CopyTo(_scratch);
                    if (plainLength == 0)
                        return;

                    int cipherLength = _tls.Encrypt(_scratch.AsSpan(0, plainLength), _cipher);
                    lock (_cipherCompletionGate)
                        _frames.Consume(plainLength, _cipherCompletions);
                    _cipherSent = 0;
                    _cipherLength = cipherLength;
                    continue;
                }

                if (_frames.PendingBytes == 0)
                    return;

                int copied = _frames.CopyTo(_scratch);
                if (copied == 0)
                    return;

                int sent = await _sink.WriteAsync(_scratch.AsMemory(0, copied), CancellationToken.None)
                    .ConfigureAwait(false);
                if (sent <= 0)
                {
                    AbandonPending();
                    return;
                }
                _frames.Consume(sent);
                Interlocked.Add(ref _bytesSent, sent);
            }
        }
        catch (Exception)
        {
            // The writer fault path tears the connection down; keep the loop quiet.
            AbandonPending();
        }
    }

    private void CompleteCipherWrites()
    {
        List<Http2FrameWriter.IBatchWriteCompletion>? completed = null;
        lock (_cipherCompletionGate)
        {
            if (_cipherCompletions.Count == 0)
                return;
            completed = new List<Http2FrameWriter.IBatchWriteCompletion>(_cipherCompletions);
            _cipherCompletions.Clear();
        }

        H2H1LoopWriterQueue.InvokeCompletions(completed);
    }

    private void AbandonPending()
    {
        _frames.ReturnAll();
        CompleteCipherWrites();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _sink.SetReadReadyCallback(null);
        CompletePendingRead(0, new ObjectDisposedException(nameof(H2H1ShardLoop)));
        _inboundReady.Clear();
        for (int i = 0; i < _parsedReady.Count; i++)
            _wirePool.Return(_parsedReady[i].Buffer);
        _parsedReady.Clear();
        while (_delivery.Count > 0)
            _wirePool.Return(_delivery.Dequeue().Buffer);
        if (_currentFrame.TotalLength > 0)
        {
            _wirePool.Return(_currentFrame.Buffer);
            _currentFrame = default;
            _currentFrameOffset = 0;
        }

        _inboundStart = 0;
        _inboundEnd = 0;
        _rawFrameRemaining = 0;
        _frames.ReturnAll();
        CompleteCipherWrites();
        (_tls as IDisposable)?.Dispose();
    }

    /// <summary>Single-slot pooled value-task source for the one parked loop-affine inbound read.</summary>
    private sealed class LoopReadSource : IValueTaskSource<int>
    {
        // Run the frame reader's continuation inline on the shard thread that completes the read. That makes
        // dispatch of the parsed frames (HEADERS decode, sessionless stream start) part of the shard turn
        // instead of a thread-pool hop. The continuation parks again at its next inbound read, so it cannot
        // recurse past the turn.
        private ManualResetValueTaskSourceCore<int> _core = new() { RunContinuationsAsynchronously = false };

        internal short Version => _core.Version;
        internal void Reset() => _core.Reset();
        internal void Complete(int count) => _core.SetResult(count);
        internal void Fail(Exception error) => _core.SetException(error);

        public int GetResult(short token) => _core.GetResult(token);

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);
    }
}

/// <summary>
///     Read-only stream facade handed to the H2 frame reader for an admitted h2c connection so inbound bytes
///     come from the shard loop intake instead of the async socket read path. Writes delegate to the wrapped
///     transport so same-leg control replies keep their existing ownership rules.
/// </summary>
internal sealed class H2H1LoopClientStream : Stream
{
    private readonly Stream _inner;
    private readonly H2H1ShardLoop _loop;

    internal H2H1LoopClientStream(Stream inner, H2H1ShardLoop loop)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(loop);
        _inner = inner;
        _loop = loop;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => _inner.CanWrite;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() => _inner.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count)
        => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_inner is HttpStream buffered && buffered.Available > 0)
            return new ValueTask<int>(buffered.TakeBuffered(buffer.Span));
        return _loop.ReadClientAsync(buffer, cancellationToken);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (buffer.IsEmpty)
            return;
        if (!_loop.TryEnqueueClientFrame(buffer))
            throw new IOException("The loop-affine client writer queue rejected a direct write.");
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return ValueTask.FromCanceled(cancellationToken);
        if (buffer.IsEmpty)
            return default;
        if (!_loop.TryEnqueueClientFrame(buffer.Span))
            return ValueTask.FromException(new IOException(
                "The loop-affine client writer queue rejected a direct write."));
        return default;
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    protected override void Dispose(bool disposing)
    {
        // The wrapped transport is owned by the connection; only this facade is released here.
        base.Dispose(disposing);
    }
}

/// <summary>
///     Non-blocking origin-leg sink owned by the shard loop. Like the client sink, work is posted onto the
///     shard turn; reads and writes perform one non-blocking syscall and park on the epoll edge callbacks.
/// </summary>
internal interface IH2H1LoopOriginSink
{
    bool TryPost(Action work);

    bool TryReadNonBlocking(Span<byte> destination, out int count, out bool wouldBlock, out bool eof,
        out Exception? error);

    bool TryWriteNonBlocking(ReadOnlySpan<byte> buffer, out int count, out bool wouldBlock, out Exception? error);

    void SetReadReadyCallback(Action? callback);

    void SetWriteReadyCallback(Action? callback);
}

/// <summary>
///     Runs origin H1 request-write and response-read continuations on the owning connection's shard turn.
///     Completions resume inline on the shard thread, so the response encode and client-frame enqueue that
///     follow an origin read stay on the same turn instead of hopping through the thread pool.
/// </summary>
internal sealed class H2H1OriginLoop : IDisposable
{
    private readonly IH2H1LoopOriginSink _sink;
    private readonly OriginReadSource _readSource = new();
    private readonly OriginWriteSource _writeSource = new();
    private Memory<byte> _readBuffer;
    private CancellationToken _readToken;
    private CancellationTokenRegistration _readCancellation;
    private ReadOnlyMemory<byte> _writeBuffer;
    private int _writeOffset;
    private CancellationToken _writeToken;
    private CancellationTokenRegistration _writeCancellation;
    private int _readBusy;
    private int _writeBusy;
    private int _readScheduled;
    private int _writeScheduled;
    private int _disposed;
    private long _writeTurns;
    private long _readTurns;

    internal H2H1OriginLoop(IH2H1LoopOriginSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        _sink = sink;
        _sink.SetReadReadyCallback(OnReadReady);
        _sink.SetWriteReadyCallback(OnWriteReady);
    }

    internal long WriteTurns => Interlocked.Read(ref _writeTurns);
    internal long ReadTurns => Interlocked.Read(ref _readTurns);

    internal ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
    {
        if (buffer.IsEmpty)
            return default;
        if (cancellationToken.IsCancellationRequested)
            return ValueTask.FromCanceled(cancellationToken);
        if (Volatile.Read(ref _disposed) != 0)
            return ValueTask.FromException(new ObjectDisposedException(nameof(H2H1OriginLoop)));
        if (Interlocked.CompareExchange(ref _writeBusy, 1, 0) != 0)
            return ValueTask.FromException(new InvalidOperationException("Overlapping origin loop writes are not supported."));

        _writeBuffer = buffer;
        _writeOffset = 0;
        _writeToken = cancellationToken;
        _writeSource.Reset();
        short version = _writeSource.Version;
        if (cancellationToken.CanBeCanceled)
        {
            _writeCancellation = cancellationToken.UnsafeRegister(static state =>
            {
                var loop = (H2H1OriginLoop)state!;
                loop.CompleteWrite(new OperationCanceledException(loop._writeToken), fromCancellation: true);
            }, this);
        }

        ScheduleWrite();
        return new ValueTask(_writeSource, version);
    }

    internal ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        if (buffer.Length == 0)
            return new ValueTask<int>(0);
        if (cancellationToken.IsCancellationRequested)
            return ValueTask.FromCanceled<int>(cancellationToken);
        if (Volatile.Read(ref _disposed) != 0)
            return ValueTask.FromException<int>(new ObjectDisposedException(nameof(H2H1OriginLoop)));
        if (Interlocked.CompareExchange(ref _readBusy, 1, 0) != 0)
            return ValueTask.FromException<int>(new InvalidOperationException("Overlapping origin loop reads are not supported."));

        _readBuffer = buffer;
        _readToken = cancellationToken;
        _readSource.Reset();
        short version = _readSource.Version;
        if (cancellationToken.CanBeCanceled)
        {
            _readCancellation = cancellationToken.UnsafeRegister(static state =>
            {
                var loop = (H2H1OriginLoop)state!;
                loop.CompleteRead(0, new OperationCanceledException(loop._readToken), fromCancellation: true);
            }, this);
        }

        ScheduleRead();
        return new ValueTask<int>(_readSource, version);
    }

    private void OnReadReady() => ScheduleRead();

    private void OnWriteReady() => ScheduleWrite();

    private void ScheduleRead()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        if (Volatile.Read(ref _readBusy) == 0)
            return;
        if (Interlocked.CompareExchange(ref _readScheduled, 1, 0) != 0)
            return;
        if (!_sink.TryPost(RunReadTurn))
            Interlocked.Exchange(ref _readScheduled, 0);
    }

    private void ScheduleWrite()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        if (Volatile.Read(ref _writeBusy) == 0)
            return;
        if (Interlocked.CompareExchange(ref _writeScheduled, 1, 0) != 0)
            return;
        if (!_sink.TryPost(RunWriteTurn))
            Interlocked.Exchange(ref _writeScheduled, 0);
    }

    private void RunReadTurn()
    {
        Interlocked.Exchange(ref _readScheduled, 0);
        Interlocked.Increment(ref _readTurns);
        if (Volatile.Read(ref _disposed) != 0)
        {
            CompleteRead(0, new ObjectDisposedException(nameof(H2H1OriginLoop)));
            return;
        }

        if (Volatile.Read(ref _readBusy) == 0)
            return;

        if (!_sink.TryReadNonBlocking(_readBuffer.Span, out int count, out bool wouldBlock, out bool eof,
                out Exception? error))
        {
            CompleteRead(0, new IOException("The origin leg does not support loop-affine intake."));
            return;
        }

        if (error != null)
        {
            CompleteRead(0, error);
            return;
        }

        if (count > 0)
        {
            CompleteRead(count, null);
            return;
        }

        if (eof)
        {
            CompleteRead(0, null);
            return;
        }

        // wouldBlock: the epoll read-edge callback re-schedules this turn when bytes arrive.
        if (!wouldBlock)
            CompleteRead(0, null);
    }

    private void RunWriteTurn()
    {
        Interlocked.Exchange(ref _writeScheduled, 0);
        Interlocked.Increment(ref _writeTurns);
        if (Volatile.Read(ref _disposed) != 0)
        {
            CompleteWrite(new ObjectDisposedException(nameof(H2H1OriginLoop)));
            return;
        }

        if (Volatile.Read(ref _writeBusy) == 0)
            return;

        int emptyRetries = 0;
        while (_writeOffset < _writeBuffer.Length)
        {
            ReadOnlySpan<byte> remaining = _writeBuffer.Span.Slice(_writeOffset);
            if (!_sink.TryWriteNonBlocking(remaining, out int count, out bool wouldBlock, out Exception? error))
            {
                CompleteWrite(new IOException("The origin leg does not support loop-affine output."));
                return;
            }

            if (error != null)
            {
                CompleteWrite(error);
                return;
            }

            if (count > 0)
            {
                _writeOffset += count;
                emptyRetries = 0;
                continue;
            }

            // wouldBlock parks: the epoll write-ready callback re-posts this turn. A zero count without
            // wouldBlock is a retryable EINTR, so spin a bounded number of times like ReadNonBlocking.
            if (wouldBlock)
                return;

            if (++emptyRetries < 8)
                continue;

            CompleteWrite(new IOException("Origin loop write made no progress."));
            return;
        }

        CompleteWrite(null);
    }

    private void CompleteRead(int count, Exception? error, bool fromCancellation = false)
    {
        if (Interlocked.Exchange(ref _readBusy, 0) != 1)
            return;

        if (!fromCancellation)
        {
            CancellationTokenRegistration registration = _readCancellation;
            _readCancellation = default;
            try { registration.Dispose(); }
            catch (ObjectDisposedException) { }
        }
        else
        {
            _readCancellation = default;
        }

        if (error == null)
            _readSource.Complete(count);
        else
            _readSource.Fail(error);
    }

    private void CompleteWrite(Exception? error, bool fromCancellation = false)
    {
        if (Interlocked.Exchange(ref _writeBusy, 0) != 1)
            return;

        if (!fromCancellation)
        {
            CancellationTokenRegistration registration = _writeCancellation;
            _writeCancellation = default;
            try { registration.Dispose(); }
            catch (ObjectDisposedException) { }
        }
        else
        {
            _writeCancellation = default;
        }

        if (error == null)
            _writeSource.Complete();
        else
            _writeSource.Fail(error);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _sink.SetReadReadyCallback(null);
        _sink.SetWriteReadyCallback(null);
        CompleteRead(0, new ObjectDisposedException(nameof(H2H1OriginLoop)));
        CompleteWrite(new ObjectDisposedException(nameof(H2H1OriginLoop)));
    }

    private sealed class OriginReadSource : IValueTaskSource<int>
    {
        private ManualResetValueTaskSourceCore<int> _core = new() { RunContinuationsAsynchronously = false };

        internal short Version => _core.Version;
        internal void Reset() => _core.Reset();
        internal void Complete(int count) => _core.SetResult(count);
        internal void Fail(Exception error) => _core.SetException(error);

        public int GetResult(short token) => _core.GetResult(token);

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);
    }

    private sealed class OriginWriteSource : IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> _core = new() { RunContinuationsAsynchronously = false };

        internal short Version => _core.Version;
        internal void Reset() => _core.Reset();
        internal void Complete() => _core.SetResult(true);
        internal void Fail(Exception error) => _core.SetException(error);

        public void GetResult(short token) => _core.GetResult(token);

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);
    }
}

/// <summary>
///     Stream facade that adopts a shard-pinned origin transport and routes its reads and writes through
///     <see cref="H2H1OriginLoop" />, so the origin H1 request-write and response-read continuations run on
///     the owning connection's shard turn instead of the thread pool.
/// </summary>
internal sealed class H2H1LoopOriginStream : Stream
{
    private readonly Stream _inner;
    private readonly H2H1OriginLoop _loop;

    internal H2H1LoopOriginStream(Stream inner, H2H1OriginLoop loop)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(loop);
        _inner = inner;
        _loop = loop;
    }

    public override bool CanRead => _inner.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => _inner.CanWrite;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() { }

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        => _loop.ReadAsync(buffer, cancellationToken);

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        => _loop.WriteAsync(buffer, cancellationToken);

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <summary>True when this facade owns a shard-pinned origin socket and must stay shard-affine in the pool.</summary>
    internal bool IsShardPinnedOrigin => PinnedShardIndex >= 0;

    /// <summary>The pinned reactor shard index of the wrapped origin socket, or -1 when unpinned.</summary>
    internal int PinnedShardIndex => _inner is LinuxEpollStream epoll ? epoll.PinnedShardIndex : -1;

    /// <summary>Wraps <paramref name="transport" /> when it is a shard-pinned Linux epoll stream.</summary>
    internal static bool TryWrap(Stream transport, out Stream wrapped, out H2H1OriginLoop? loop)
    {
        wrapped = null!;
        loop = null;
        if (transport is not LinuxEpollStream { IsShardPinned: true } epoll)
            return false;
        var sink = new H2H1EpollOriginSink(epoll);
        if (!sink.CanPost)
            return false;
        loop = new H2H1OriginLoop(sink);
        wrapped = new H2H1LoopOriginStream(epoll, loop);
        return true;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _loop.Dispose();
            _inner.Dispose();
        }
        base.Dispose(disposing);
    }
}

/// <summary>Adapts a pinned <see cref="LinuxEpollStream" /> to the origin loop's shard-turn sink.</summary>
internal sealed class H2H1EpollOriginSink : IH2H1LoopOriginSink
{
    private readonly LinuxEpollStream _stream;

    internal H2H1EpollOriginSink(LinuxEpollStream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        _stream = stream;
    }

    internal bool CanPost => _stream.CanPostToShard;

    public bool TryPost(Action work) => _stream.TryPostToShard(work);

    public bool TryReadNonBlocking(Span<byte> destination, out int count, out bool wouldBlock, out bool eof,
        out Exception? error)
        => _stream.TryReadNonBlocking(destination, out count, out wouldBlock, out eof, out error);

    public bool TryWriteNonBlocking(ReadOnlySpan<byte> buffer, out int count, out bool wouldBlock, out Exception? error)
        => _stream.TryWriteNonBlocking(buffer, out count, out wouldBlock, out error);

    public void SetReadReadyCallback(Action? callback) => _stream.SetReadReadyCallback(callback);

    public void SetWriteReadyCallback(Action? callback) => _stream.SetWriteReadyCallback(callback);
}

/// <summary>
///     Adapts a <see cref="LinuxEpollStream" /> to the shard loop: the flush turn is posted onto the stream's
///     reactor shard and writes park on the epoll registration, resuming on the same shard thread.
/// </summary>
internal sealed class H2H1EpollClientSink : IH2H1LoopClientSink
{
    private readonly LinuxEpollStream _stream;

    internal H2H1EpollClientSink(LinuxEpollStream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        _stream = stream;
    }

    internal bool CanPost => _stream.CanPostToShard;

    public bool TryPost(Action work) => _stream.TryPostToShard(work);

    public async ValueTask<int> WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
    {
        await _stream.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        return buffer.Length;
    }

    public bool TryReadNonBlocking(Span<byte> destination, out int count, out bool wouldBlock, out bool eof,
        out Exception? error)
        => _stream.TryReadNonBlocking(destination, out count, out wouldBlock, out eof, out error);

    public void SetReadReadyCallback(Action? callback) => _stream.SetReadReadyCallback(callback);
}
