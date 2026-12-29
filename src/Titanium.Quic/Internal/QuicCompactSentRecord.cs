using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Titanium.Quic;

/// <summary>
/// One 1-RTT packet that carried only STREAM data of a single stream. The record is 40 bytes: packet number, stream id,
/// the send buffer, stream offset, length, and flags. Frame headers are rebuilt on loss; stream bytes stay in the send
/// buffer until the range is released.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct QuicCompactSentRecord
{
    internal const byte FlagFin = 1;
    internal const byte FlagPmtu = 2;
    internal const byte FlagProbe = 4;
    internal const byte FlagRemoved = 8;

    internal ulong Number;

    internal ulong StreamId;

    internal QuicSendBuffer? Buffer;

    internal long Offset;

    internal int Length;

    internal byte Flags;

    internal readonly bool Fin => (Flags & FlagFin) != 0;

    internal readonly bool Removed => (Flags & FlagRemoved) != 0;

    internal readonly bool IsEmpty => Buffer is null;
}

/// <summary>
/// Contiguous power-of-two ring of compact sent-packet records for one connection. Records stay in send order, grow by
/// doubling, and the slots are reused after acknowledgement or loss. Removed slots keep their packet number as a
/// tombstone so the live records stay searchable in packet-number order without compacting the ring on every ACK.
/// </summary>
internal sealed class QuicCompactSentRing
{
    private const int InitialCapacity = 64;

    private QuicCompactSentRecord[] _slots = new QuicCompactSentRecord[InitialCapacity];

    // Monotonic logical positions. Live records and tombstones occupy [_start, _end); leading and trailing tombstones
    // are trimmed after every removal, so the span only keeps interior holes from sparse acknowledgements.
    private long _start;

    private long _end;

    private int _count;

    private bool _ascending = true;

    internal int Count => _count;

    internal int Capacity => _slots.Length;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Add(in QuicCompactSentRecord record)
    {
        if (_count == 0)
        {
            _start = 0;
            _end = 0;
            _ascending = true;
        }
        else if (_end - _start >= _slots.Length)
        {
            Grow();
        }

        if (_ascending && _count > 0 && record.Number <= _slots[Index(_end - 1)].Number)
        {
            _ascending = false;
        }

        ref QuicCompactSentRecord slot = ref _slots[Index(_end)];
        slot.Number = record.Number;
        slot.StreamId = record.StreamId;
        if (!ReferenceEquals(slot.Buffer, record.Buffer))
        {
            slot.Buffer = record.Buffer;
        }

        slot.Offset = record.Offset;
        slot.Length = record.Length;
        slot.Flags = record.Flags;
        _end++;
        _count++;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool TryGet(ulong number, out QuicCompactSentRecord record)
    {
        if (_ascending)
        {
            long end = _end;
            for (long pos = LowerBound(number); pos < end; pos++)
            {
                ref readonly QuicCompactSentRecord slot = ref _slots[Index(pos)];
                if (slot.Number != number)
                {
                    break;
                }

                if (!slot.Removed)
                {
                    record = slot;
                    return true;
                }
            }

            record = default;
            return false;
        }

        long linearEnd = _end;
        for (long pos = _start; pos < linearEnd; pos++)
        {
            ref readonly QuicCompactSentRecord slot = ref _slots[Index(pos)];
            if (!slot.Removed && slot.Number == number)
            {
                record = slot;
                return true;
            }
        }

        record = default;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool TryTake(ulong number, out QuicCompactSentRecord record)
    {
        if (_ascending)
        {
            long end = _end;
            for (long pos = LowerBound(number); pos < end; pos++)
            {
                if (_slots[Index(pos)].Number != number)
                {
                    break;
                }

                if (_slots[Index(pos)].Removed)
                {
                    continue;
                }

                record = _slots[Index(pos)];
                RemoveAt(pos, release: false);
                return true;
            }

            record = default;
            return false;
        }

        long linearEnd = _end;
        for (long pos = _start; pos < linearEnd; pos++)
        {
            ref readonly QuicCompactSentRecord slot = ref _slots[Index(pos)];
            if (slot.Removed || slot.Number != number)
            {
                continue;
            }

            record = slot;
            RemoveAt(pos, release: false);
            return true;
        }

        record = default;
        return false;
    }

    /// <summary>
    /// Drops every record whose packet number sits in the acknowledgement. With ascending packet numbers each range is
    /// found by binary search and only the acknowledged slots are released, so an ACK of a small tail does not walk
    /// the whole live flight. Each record releases its own retained range; a send block returns to the pool when the
    /// last hold on it drops.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void Acknowledge(ulong largest, ReadOnlySpan<QuicAckRange> ranges, int rangeCount)
    {
        if (_count == 0 || rangeCount < 1)
        {
            return;
        }

        if (_ascending)
        {
            AcknowledgeAscending(largest, ranges, rangeCount);
            return;
        }

        AcknowledgeUnordered(largest, ranges, rangeCount);
    }

    private void AcknowledgeAscending(ulong largest, ReadOnlySpan<QuicAckRange> ranges, int rangeCount)
    {
        ulong smallest = 0;
        for (int i = 0; i < rangeCount; i++)
        {
            if (!TryNextAckRange(largest, ranges, i, smallest, out ulong rangeStart, out ulong rangeEnd))
            {
                break;
            }

            if (rangeStart <= rangeEnd)
            {
                AcknowledgeRange(rangeStart, rangeEnd);
                if (_count == 0)
                {
                    return;
                }
            }

            smallest = rangeStart;
        }
    }

    private static bool TryNextAckRange(ulong largest, ReadOnlySpan<QuicAckRange> ranges, int index, ulong smallest, out ulong rangeStart, out ulong rangeEnd)
    {
        if (index == 0)
        {
            rangeEnd = largest;
            rangeStart = largest - ranges[0].Length;
            return true;
        }

        if (ranges[index].Gap + 2 > smallest)
        {
            rangeStart = 0;
            rangeEnd = 0;
            return false;
        }

        rangeEnd = smallest - ranges[index].Gap - 2;
        if (ranges[index].Length > rangeEnd)
        {
            rangeStart = 0;
            return false;
        }

        rangeStart = rangeEnd - ranges[index].Length;
        return true;
    }

    private void AcknowledgeUnordered(ulong largest, ReadOnlySpan<QuicAckRange> ranges, int rangeCount)
    {
        long limit = _end;
        for (long pos = _start; pos < limit; pos++)
        {
            ref readonly QuicCompactSentRecord slot = ref _slots[Index(pos)];
            if (slot.Removed)
            {
                continue;
            }

            if (!AckContains(slot.Number, largest, ranges, rangeCount))
            {
                continue;
            }

            RemoveAt(pos);
            if (_count == 0)
            {
                return;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void AcknowledgeRange(ulong rangeStart, ulong rangeEnd)
    {
        long lo = LowerBound(rangeStart);
        long hi = UpperBound(rangeEnd);
        for (long pos = lo; pos < hi; pos++)
        {
            if (_slots[Index(pos)].Removed)
            {
                continue;
            }

            RemoveAt(pos);
            if (_count == 0)
            {
                return;
            }
        }
    }

    /// <summary>Releases every remaining record's stream range and empties the ring. Used on connection close.</summary>
    internal void ReleaseAll()
    {
        long limit = _end;
        for (long pos = _start; pos < limit; pos++)
        {
            ref readonly QuicCompactSentRecord slot = ref _slots[Index(pos)];
            if (!slot.Removed)
            {
                ReleaseSlot(in slot);
            }
        }

        Array.Clear(_slots);
        _count = 0;
        _start = 0;
        _end = 0;
        _ascending = true;
    }

    internal void Clear()
    {
        Array.Clear(_slots);
        _count = 0;
        _start = 0;
        _end = 0;
        _ascending = true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void RemoveAt(long position, bool release = true)
    {
        int index = Index(position);
        QuicCompactSentRecord slot = _slots[index];
        if (release)
        {
            ReleaseSlot(in slot);
        }

        _slots[index] = new QuicCompactSentRecord { Number = slot.Number, Flags = QuicCompactSentRecord.FlagRemoved };
        _count--;
        if (_count == 0)
        {
            _start = 0;
            _end = 0;
            _ascending = true;
            return;
        }

        while (_start < _end && _slots[Index(_start)].Removed)
        {
            _start++;
        }

        while (_end > _start && _slots[Index(_end - 1)].Removed)
        {
            _end--;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private long LowerBound(ulong number)
    {
        long lo = _start;
        long hi = _end;
        while (lo < hi)
        {
            long mid = lo + ((hi - lo) >> 1);
            if (_slots[Index(mid)].Number < number)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private long UpperBound(ulong number)
    {
        long lo = _start;
        long hi = _end;
        while (lo < hi)
        {
            long mid = lo + ((hi - lo) >> 1);
            if (_slots[Index(mid)].Number <= number)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int Index(long position) => (int)(position & (_slots.Length - 1));

    // Tests every ACK range on its own, so a ring that is no longer strictly ascending still releases the right packets.
    private static bool AckContains(ulong number, ulong largest, ReadOnlySpan<QuicAckRange> ranges, int rangeCount)
    {
        ulong end = largest;
        ulong start = largest - ranges[0].Length;
        if (number >= start && number <= end)
        {
            return true;
        }

        ulong smallest = start;
        for (int i = 1; i < rangeCount; i++)
        {
            if (ranges[i].Gap + 2 > smallest)
            {
                return false;
            }

            ulong rangeEnd = smallest - ranges[i].Gap - 2;
            if (ranges[i].Length > rangeEnd)
            {
                return false;
            }

            ulong rangeStart = rangeEnd - ranges[i].Length;
            if (number >= rangeStart && number <= rangeEnd)
            {
                return true;
            }

            smallest = rangeStart;
        }

        return false;
    }

    private void Grow()
    {
        int next = _slots.Length * 2;
        if (next <= _slots.Length)
        {
            throw new InvalidOperationException("The compact sent-packet ring cannot grow further.");
        }

        var grown = new QuicCompactSentRecord[next];
        int live = 0;
        long limit = _end;
        for (long pos = _start; pos < limit; pos++)
        {
            QuicCompactSentRecord slot = _slots[Index(pos)];
            if (!slot.Removed)
            {
                grown[live++] = slot;
            }
        }

        _slots = grown;
        _start = 0;
        _end = live;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ReleaseSlot(in QuicCompactSentRecord slot)
    {
        slot.Buffer?.ReleaseRange(slot.Offset, slot.Length);
    }
}
