using System;
using System.Collections.Generic;

namespace Titanium.Quic;

/// <summary>
/// Small-object-heap buffers for one connection's send path: the sealed datagram of each staged packet, the retransmission
/// copy of each 1-RTT payload, and the joined acknowledgement-plus-payload buffer.
/// <para>
/// Every one of those used to come from <see cref="System.Buffers.ArrayPool{T}.Shared"/>. With 64 concurrent bulk connections
/// that pool is empty most of the time, so each rent ran the pool's refill path and allocated a fresh array: an allocation
/// profile of a 256 KiB body transfer put 84% of every allocation inside the array allocator, under <c>PackReady</c>, and the
/// 64 KiB drain buffer per flush put the same traffic through the large-object heap on macOS.
/// </para>
/// <para>
/// A slab owned by the connection removes the shared pool from that path entirely. The slab is touched only by the connection
/// gate, so there is no contention and no lock, and a buffer is allocated at most once per slot for the life of the connection.
/// Every slab size stays far under the 85,000-byte large-object threshold, so nothing here reaches the large-object heap.
/// </para>
/// <para>
/// <see cref="Trim"/> returns surplus slots to the shared pool when a connection closes, so an idle or dead connection does not
/// hold a full slab.
/// </para>
/// </summary>
internal sealed class QuicBufferCache
{
    /// <summary>
    /// Bytes in a small slot. A sealed 1-RTT datagram is the path ceiling plus the short header and the AEAD tag, and a
    /// retransmission copy is the packet's frames, both bounded by the path ceiling. 2 KiB covers the largest of either.
    /// </summary>
    internal const int SmallBytes = 2048;

    /// <summary>Bytes in a large slot, for a joined acknowledgement and payload that outgrew a small slot.</summary>
    internal const int LargeBytes = 8192;

    /// <summary>
    /// Small slots the slab keeps, sized from measurement rather than from the congestion window.
    /// <para>
    /// The window is a byte bound, not a buffer bound, but it is also not an upper bound on how many of these buffers are
    /// live at once: a busy connection holds the sealed buffer and the payload copy of every packet in flight, and it hands a
    /// batch of them to the socket before any is acknowledged. A slab smaller than that working set does not save a connection
    /// anything — it moves the same bytes to the shared pool, which refills by allocating, and the arrays it allocates are then
    /// held by the pool for the life of the process. That is the opposite of the intent: on the 256 KiB body cell at
    /// <c>c=64</c> a 48-slot slab measured 1584 MiB of resident memory, 256 slots measured 668 MiB, and 512 slots measured
    /// 594 MiB, against 389 to 393 rps in every case. The small cell (<c>h3-h1c</c>) was flat at about 24.7k rps and 149 MiB
    /// across all three, so this bound only matters for bulk.
    /// </para>
    /// <para>
    /// 512 is where the curve turned: it beat 256 on both repeats of an interleaved comparison, and 1024 measured worse
    /// (657 MiB) because a slab wider than a connection can use is idle heap that 64 connections multiply. At 2 KiB a slot
    /// this is 1 MiB per connection at its widest, which is still small-object heap and still trims on close.
    /// </para>
    /// </summary>
    internal const int SmallSlots = 512;

    /// <summary>Large slots the slab keeps. Only a joined acknowledgement and payload needs one, and only one at a time.</summary>
    internal const int LargeSlots = 4;

    /// <summary>Small slots a closed connection leaves behind. An idle connection keeps its slab, so a keep-alive costs nothing.</summary>
    private const int RetainedSmallSlots = 16;

    /// <summary>Largest span-array capacity a pooled span list keeps. A packet with more spans is rare and its list is left to the collector.</summary>
    private const int MaxRetainedSpanCapacity = 64;

    private readonly byte[]?[] _small = new byte[]?[SmallSlots];

    private int _smallCount;

    private readonly byte[]?[] _large = new byte[]?[LargeSlots];

    private int _largeCount;

    private readonly Stack<QuicPlaintextSpans> _spans = new();

    /// <summary>Bytes in a stream send slot. The 64 KiB relay write is the largest single small-object-heap rent.</summary>
    internal const int StreamBytes = 64 * 1024;

    /// <summary>Stream send slots the connection keeps. A bulk body holds a few 64 KiB blocks in flight at once.</summary>
    private const int StreamSlots = 8;

    private readonly Stack<byte[]> _stream = new();

    private readonly object _streamGate = new();

    /// <summary>Bytes in a drain buffer. Matches the 64 KiB stream slot; the drain path rents one per flush.</summary>
    internal const int DrainBytes = 64 * 1024;

    /// <summary>Drain buffers the connection keeps. The actor serializes drains, so one is normally live.</summary>
    private const int DrainSlots = 4;

    private readonly Stack<byte[]> _drain = new();

    private readonly object _drainGate = new();

    /// <summary>Send-buffer slab sizes. Bulk streams grow through these powers of two up to 16 KiB.</summary>
    internal const int SendSlabSmall = 1024;

    internal const int SendSlabMid = 4096;

    internal const int SendSlabLarge = 16 * 1024;

    /// <summary>Slabs of each size a connection keeps. A 256 KiB body holds about sixteen 16 KiB blocks until they are acknowledged.</summary>
    private const int SendSlabSlots = 32;

    private readonly Stack<byte[]> _send1k = new();

    private readonly Stack<byte[]> _send2k = new();

    private readonly Stack<byte[]> _send4k = new();

    private readonly Stack<byte[]> _send8k = new();

    private readonly Stack<byte[]> _send16k = new();

    /// <summary>A buffer of at least <paramref name="minimum"/> bytes, or a shared-pool rent above the largest slab slot.</summary>
    internal byte[] Rent(int minimum)
    {
        if (minimum <= SmallBytes)
        {
            int count = _smallCount;
            if (count > 0)
            {
                byte[]? cached = _small[--count];
                _small[count] = null;
                _smallCount = count;
                if (cached is not null)
                {
                    return cached;
                }
            }

            return GC.AllocateUninitializedArray<byte>(SmallBytes);
        }

        if (minimum <= LargeBytes)
        {
            int count = _largeCount;
            if (count > 0)
            {
                byte[]? cached = _large[--count];
                _large[count] = null;
                _largeCount = count;
                if (cached is not null)
                {
                    return cached;
                }
            }

            return GC.AllocateUninitializedArray<byte>(LargeBytes);
        }

        return System.Buffers.ArrayPool<byte>.Shared.Rent(minimum);
    }

    /// <summary>Takes a buffer back into its slab, or to the shared pool when it is not a slab size.</summary>
    internal void Return(byte[]? buffer)
    {
        if (buffer is null)
        {
            return;
        }

        if (buffer.Length == SmallBytes)
        {
            int count = _smallCount;
            if (count < _small.Length)
            {
                _small[count] = buffer;
                _smallCount = count + 1;
                return;
            }

            return;
        }

        if (buffer.Length == LargeBytes)
        {
            int count = _largeCount;
            if (count < _large.Length)
            {
                _large[count] = buffer;
                _largeCount = count + 1;
            }

            return;
        }

        System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
    }

    /// <summary>Rents a 64 KiB stream send buffer, reusing a returned one when the pool has it. Thread-safe: the send path rents outside the connection gate.</summary>
    internal byte[] RentStream(int minimum)
    {
        if (minimum > StreamBytes)
        {
            return System.Buffers.ArrayPool<byte>.Shared.Rent(minimum);
        }

        lock (_streamGate)
        {
            if (_stream.Count > 0)
            {
                return _stream.Pop();
            }
        }

        return GC.AllocateUninitializedArray<byte>(StreamBytes);
    }

    /// <summary>Returns a stream send buffer to its pool, or to the shared pool when it is not a stream slot.</summary>
    internal void ReturnStream(byte[]? buffer)
    {
        if (buffer is null)
        {
            return;
        }

        if (buffer.Length == StreamBytes)
        {
            lock (_streamGate)
            {
                if (_stream.Count < StreamSlots)
                {
                    _stream.Push(buffer);
                    return;
                }
            }
        }

        System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
    }

    /// <summary>Rents a 64 KiB drain buffer, reusing a returned one when the pool has it.</summary>
    internal byte[] RentDrain()
    {
        lock (_drainGate)
        {
            if (_drain.Count > 0)
            {
                return _drain.Pop();
            }
        }

        return GC.AllocateUninitializedArray<byte>(DrainBytes);
    }

    /// <summary>Returns a drain buffer to its pool, or to the shared pool when it is not a drain slot.</summary>
    internal void ReturnDrain(byte[]? buffer)
    {
        if (buffer is null)
        {
            return;
        }

        if (buffer.Length == DrainBytes)
        {
            lock (_drainGate)
            {
                if (_drain.Count < DrainSlots)
                {
                    _drain.Push(buffer);
                    return;
                }
            }
        }

        System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
    }

    /// <summary>
    /// A stream send slab of exactly <paramref name="size"/> bytes. These used to come from
    /// <see cref="System.Buffers.ArrayPool{T}.Shared"/>, and the last acknowledgement of a finished stream returned
    /// them there from <see cref="QuicPlaintextSpans.Release"/>. The connection slab keeps that return off the shared pool.
    /// </summary>
    internal byte[] RentSendSlab(int size)
    {
        Stack<byte[]>? pool = SendSlabPool(size);
        if (pool is not null && pool.Count > 0)
        {
            return pool.Pop();
        }

        if (pool is not null)
        {
            return GC.AllocateUninitializedArray<byte>(size);
        }

        return System.Buffers.ArrayPool<byte>.Shared.Rent(size);
    }

    /// <summary>Returns a stream send slab to its pool, or to the shared pool when it is not a slab size.</summary>
    internal void ReturnSendSlab(byte[]? buffer)
    {
        if (buffer is null)
        {
            return;
        }

        Stack<byte[]>? pool = SendSlabPool(buffer.Length);
        if (pool is not null)
        {
            if (pool.Count < SendSlabSlots)
            {
                pool.Push(buffer);
            }

            return;
        }

        System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
    }

    private Stack<byte[]>? SendSlabPool(int size) => size switch
    {
        SendSlabSmall => _send1k,
        SmallBytes => _send2k,
        SendSlabMid => _send4k,
        LargeBytes => _send8k,
        SendSlabLarge => _send16k,
        _ => null,
    };

    /// <summary>Rents a span list for one packet, reusing a released instance when the pool has one.</summary>
    internal QuicPlaintextSpans RentSpans()
    {
        if (_spans.Count > 0)
        {
            QuicPlaintextSpans spans = _spans.Pop();
            spans.ResetForRent();
            return spans;
        }

        return new QuicPlaintextSpans();
    }

    /// <summary>Returns a released span list to the pool unless its span array grew past the retained capacity.</summary>
    internal void ReturnSpans(QuicPlaintextSpans spans)
    {
        if (spans.Capacity <= MaxRetainedSpanCapacity)
        {
            _spans.Push(spans);
        }
    }

    /// <summary>
    /// Returns every slot above the retained floor to the shared pool. Called when a connection closes, so its slab does not
    /// outlive it while the process keeps running.
    /// </summary>
    internal void Trim()
    {
        while (_smallCount > RetainedSmallSlots)
        {
            byte[]? buffer = _small[--_smallCount];
            _small[_smallCount] = null;
            if (buffer is not null)
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        while (_largeCount > 0)
        {
            byte[]? buffer = _large[--_largeCount];
            _large[_largeCount] = null;
            if (buffer is not null)
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        _spans.Clear();
        _send1k.Clear();
        _send2k.Clear();
        _send4k.Clear();
        _send8k.Clear();
        _send16k.Clear();
        lock (_streamGate)
        {
            while (_stream.Count > 0)
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(_stream.Pop());
            }
        }

        lock (_drainGate)
        {
            while (_drain.Count > 0)
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(_drain.Pop());
            }
        }
    }

    /// <summary>Buffers the slab is holding, for a test that asserts the send path stopped allocating.</summary>
    internal int CountForTest => _smallCount + _largeCount;

    /// <summary>Span lists the pool is holding, for a test that asserts the send path stopped allocating.</summary>
    internal int SpanPoolCountForTest => _spans.Count;

    /// <summary>Stream send buffers the pool is holding, for a test that asserts the send path stopped allocating.</summary>
    internal int StreamPoolCountForTest
    {
        get
        {
            lock (_streamGate)
            {
                return _stream.Count;
            }
        }
    }

    /// <summary>Drain buffers the pool is holding, for a test that asserts the drain path stopped allocating.</summary>
    internal int DrainPoolCountForTest
    {
        get
        {
            lock (_drainGate)
            {
                return _drain.Count;
            }
        }
    }

    /// <summary>Stream send slabs the pool is holding, for a test that asserts the acknowledgement path stopped sharing the process pool.</summary>
    internal int SendSlabCountForTest => _send1k.Count + _send2k.Count + _send4k.Count + _send8k.Count + _send16k.Count;
}
