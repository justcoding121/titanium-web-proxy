using System;
using System.Buffers.Binary;
using System.Threading;
using System.Threading.Tasks;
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

    private readonly System.Threading.Lock _gate = new();
    private readonly Http2WireBufferPool _pool;
    private readonly byte[]?[] _buffers = new byte[]?[MaxQueuedBuffers];
    private readonly int[] _lengths = new int[MaxQueuedBuffers];
    private readonly int[] _offsets = new int[MaxQueuedBuffers];
    private int _head;
    private int _count;
    private long _rents;
    private long _returns;
    private long _pendingBytes;

    internal H2H1LoopWriterQueue(Http2WireBufferPool pool)
    {
        ArgumentNullException.ThrowIfNull(pool);
        _pool = pool;
    }

    internal int Count { get { lock (_gate) return _count; } }
    internal long Rents { get { lock (_gate) return _rents; } }
    internal long Returns { get { lock (_gate) return _returns; } }
    internal bool IsBalanced { get { lock (_gate) return _rents == _returns; } }
    internal long PendingBytes { get { lock (_gate) return _pendingBytes; } }

    /// <summary>Appends one already-framed write. Returns false without renting when the queue is full.</summary>
    internal bool TryEnqueue(ReadOnlySpan<byte> frame)
    {
        if (frame.IsEmpty)
            return false;

        lock (_gate)
        {
            if (_count == MaxQueuedBuffers)
                return false;

            byte[] buffer = _pool.Rent(frame.Length);
            frame.CopyTo(buffer);
            int tail = (_head + _count) % MaxQueuedBuffers;
            _buffers[tail] = buffer;
            _lengths[tail] = frame.Length;
            _offsets[tail] = 0;
            _count++;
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

            return written;
        }
    }

    /// <summary>Consumes bytes reported as sent by the flush and returns fully consumed buffers to the pool.</summary>
    internal void Consume(int bytes)
    {
        lock (_gate)
        {
            if (bytes < 0 || bytes > _pendingBytes)
                throw new ArgumentOutOfRangeException(nameof(bytes));

            while (bytes > 0)
            {
                int available = _lengths[_head] - _offsets[_head];
                int take = Math.Min(available, bytes);
                _offsets[_head] += take;
                bytes -= take;
                _pendingBytes -= take;
                if (_offsets[_head] == _lengths[_head])
                    ReturnHead();
            }
        }
    }

    /// <summary>Teardown path: drops every queued buffer back to the pool.</summary>
    internal void ReturnAll()
    {
        lock (_gate)
        {
            while (_count > 0)
                ReturnHead();
        }
    }

    private void ReturnHead()
    {
        byte[]? buffer = _buffers[_head];
        int remaining = _lengths[_head] - _offsets[_head];
        _buffers[_head] = null;
        _lengths[_head] = 0;
        _offsets[_head] = 0;
        _pendingBytes -= remaining;
        _head = (_head + 1) % MaxQueuedBuffers;
        _count--;
        if (buffer is not null)
        {
            _pool.Return(buffer);
            _returns++;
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
}

/// <summary>Loop-local TLS record codec used by the flush phase to encrypt queued plaintext.</summary>
internal interface IH2H1LoopTlsCodec
{
    /// <summary>Encrypts <paramref name="plaintext" /> into <paramref name="destination" /> and returns the ciphertext length.</summary>
    int Encrypt(ReadOnlySpan<byte> plaintext, Span<byte> destination);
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

    private readonly H2H1LoopWriterQueue _frames;
    private readonly IH2H1LoopClientSink _sink;
    private readonly IH2H1LoopTlsCodec? _tls;
    private readonly H2H1TurnReadyList<Action> _grants = new();
    private readonly System.Threading.Lock _grantGate = new();
    private readonly byte[] _scratch = new byte[MaxFlushChunkBytes];
    private readonly byte[] _cipher = new byte[MaxCipherBytes];
    private int _cipherSent;
    private int _cipherLength;
    private int _flushScheduled;
    private int _disposed;
    private long _bytesSent;
    private long _flushTurns;

    internal H2H1ShardLoop(IH2H1LoopClientSink sink, IH2H1LoopTlsCodec? tls = null,
        H2H1LoopWriterQueue? frames = null)
    {
        ArgumentNullException.ThrowIfNull(sink);
        _sink = sink;
        _tls = tls;
        _frames = frames ?? new H2H1LoopWriterQueue(Http2WireBufferPool.Shared);
    }

    internal int PendingFrames => _frames.Count;
    internal long PendingBytes => _frames.PendingBytes;
    internal bool RentsBalanced => _frames.IsBalanced;
    internal long Rents => _frames.Rents;
    internal long Returns => _frames.Returns;
    internal long BytesSent => Interlocked.Read(ref _bytesSent);
    internal long FlushTurns => Interlocked.Read(ref _flushTurns);
    internal int PendingGrantCount { get { lock (_grantGate) return _grants.Count; } }

    /// <summary>Queues a client-bound H2 wire frame and schedules a flush turn on the shard thread.</summary>
    internal bool TryEnqueueClientFrame(ReadOnlySpan<byte> frame)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return false;
        if (!_frames.TryEnqueue(frame))
            return false;

        ScheduleFlush();
        return true;
    }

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
        _ = _frames.TryEnqueue(frame);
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
    ///     turn without re-encrypting already-sealed records.
    /// </summary>
    internal async Task FlushAsync()
    {
        Interlocked.Exchange(ref _flushScheduled, 0);
        Interlocked.Increment(ref _flushTurns);
        if (Volatile.Read(ref _disposed) != 0)
            return;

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
                            return;
                        _cipherSent += n;
                        Interlocked.Add(ref _bytesSent, n);
                        if (_cipherSent < _cipherLength)
                            continue;
                        _cipherSent = 0;
                        _cipherLength = 0;
                    }

                    if (_frames.PendingBytes == 0)
                        return;

                    int plainLength = _frames.CopyTo(_scratch);
                    if (plainLength == 0)
                        return;

                    int cipherLength = _tls.Encrypt(_scratch.AsSpan(0, plainLength), _cipher);
                    _frames.Consume(plainLength);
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
                    return;
                _frames.Consume(sent);
                Interlocked.Add(ref _bytesSent, sent);
            }
        }
        catch (Exception)
        {
            // The writer fault path tears the connection down; keep the loop quiet.
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _frames.ReturnAll();
    }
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
}
