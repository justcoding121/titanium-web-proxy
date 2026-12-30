using System;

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
    internal const int MaxQueuedBuffers = 16;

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

    internal int Count => _count;
    internal long Rents => _rents;
    internal long Returns => _returns;
    internal bool IsBalanced => _rents == _returns;
    internal long PendingBytes => _pendingBytes;

    /// <summary>Appends one already-framed write. Returns false without renting when the queue is full.</summary>
    internal bool TryEnqueue(ReadOnlySpan<byte> frame)
    {
        if (frame.IsEmpty || _count == MaxQueuedBuffers)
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

    /// <summary>Copies pending bytes from the head without consuming them, for a non-blocking send.</summary>
    internal int CopyTo(Span<byte> destination)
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

    /// <summary>Consumes bytes reported as sent by the flush and returns fully consumed buffers to the pool.</summary>
    internal void Consume(int bytes)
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

    /// <summary>Teardown path: drops every queued buffer back to the pool.</summary>
    internal void ReturnAll()
    {
        while (_count > 0)
            ReturnHead();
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
