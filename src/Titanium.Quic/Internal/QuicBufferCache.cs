using System;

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
    /// Small slots the slab keeps. The congestion window admits 256 KiB of data in flight, which is about 220 packets at a
    /// 1200-byte path, and every unsent packet holds one sealed buffer and one payload copy at once.
    /// </summary>
    internal const int SmallSlots = 256;

    /// <summary>Large slots the slab keeps. Only a joined acknowledgement and payload needs one, and only one at a time.</summary>
    internal const int LargeSlots = 4;

    /// <summary>Small slots a closed connection leaves behind. An idle connection keeps its slab, so a keep-alive costs nothing.</summary>
    private const int RetainedSmallSlots = 16;

    private readonly byte[]?[] _small = new byte[]?[SmallSlots];

    private int _smallCount;

    private readonly byte[]?[] _large = new byte[]?[LargeSlots];

    private int _largeCount;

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
    }

    /// <summary>Buffers the slab is holding, for a test that asserts the send path stopped allocating.</summary>
    internal int CountForTest => _smallCount + _largeCount;
}
