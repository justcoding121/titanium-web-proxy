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

    internal ulong Number;

    internal ulong StreamId;

    internal QuicSendBuffer? Buffer;

    internal long Offset;

    internal int Length;

    internal byte Flags;

    internal readonly bool Fin => (Flags & FlagFin) != 0;

    internal readonly bool IsEmpty => Buffer is null;
}

/// <summary>
/// Contiguous power-of-two ring of compact sent-packet records for one connection. Records stay in send order, grow by
/// doubling, and the slots are reused after acknowledgement or loss.
/// </summary>
internal sealed class QuicCompactSentRing
{
    private const int InitialCapacity = 64;

    /// <summary>Largest ring: 1024 records stay well under the 65,536-byte array cap.</summary>
    internal const int MaxCapacity = 1024;

    private QuicCompactSentRecord[] _slots = new QuicCompactSentRecord[InitialCapacity];

    private int _head;

    private int _count;

    internal int Count => _count;

    internal int Capacity => _slots.Length;

    internal void Add(in QuicCompactSentRecord record)
    {
        if (_count == _slots.Length)
        {
            Grow();
        }

        _slots[(_head + _count) & (_slots.Length - 1)] = record;
        _count++;
    }

    internal bool TryGet(ulong number, out QuicCompactSentRecord record)
    {
        int mask = _slots.Length - 1;
        for (int i = 0; i < _count; i++)
        {
            QuicCompactSentRecord slot = _slots[(_head + i) & mask];
            if (slot.Number == number)
            {
                record = slot;
                return true;
            }
        }

        record = default;
        return false;
    }

    internal bool TryTake(ulong number, out QuicCompactSentRecord record)
    {
        int mask = _slots.Length - 1;
        for (int i = 0; i < _count; i++)
        {
            int index = (_head + i) & mask;
            if (_slots[index].Number != number)
            {
                continue;
            }

            record = _slots[index];
            RemoveAt(i);
            return true;
        }

        record = default;
        return false;
    }

    /// <summary>
    /// Walks the ring once and drops every record whose packet number sits in the acknowledgement. Each record
    /// releases its own retained range; a send block returns to the pool when the last hold on it drops.
    /// </summary>
    internal void Acknowledge(ulong largest, ReadOnlySpan<QuicAckRange> ranges, int rangeCount)
    {
        if (_count == 0 || rangeCount < 1)
        {
            return;
        }

        int mask = _slots.Length - 1;
        int write = 0;
        int read = 0;
        int count = _count;
        for (; read < count; read++)
        {
            int index = (_head + read) & mask;
            QuicCompactSentRecord slot = _slots[index];
            bool acked = AckContains(slot.Number, largest, ranges, rangeCount);

            if (acked)
            {
                ReleaseSlot(in slot);
                _slots[index] = default;
                continue;
            }

            if (write != read)
            {
                int dest = (_head + write) & mask;
                _slots[dest] = slot;
                _slots[index] = default;
            }

            write++;
        }
        _count = write;
        if (_count == 0)
        {
            _head = 0;
        }
    }

    /// <summary>Releases every remaining record's stream range and empties the ring. Used on connection close.</summary>
    internal void ReleaseAll()
    {
        int mask = _slots.Length - 1;
        for (int i = 0; i < _count; i++)
        {
            int index = (_head + i) & mask;
            ReleaseSlot(in _slots[index]);
            _slots[index] = default;
        }

        _count = 0;
        _head = 0;
    }

    internal void Clear()
    {
        int mask = _slots.Length - 1;
        for (int i = 0; i < _count; i++)
        {
            _slots[(_head + i) & mask] = default;
        }

        _count = 0;
        _head = 0;
    }

    private void RemoveAt(int offset)
    {
        int mask = _slots.Length - 1;
        for (int i = offset; i < _count - 1; i++)
        {
            int dest = (_head + i) & mask;
            int src = (_head + i + 1) & mask;
            _slots[dest] = _slots[src];
        }

        _slots[(_head + _count - 1) & mask] = default;
        _count--;
        if (_count == 0)
        {
            _head = 0;
        }
    }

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
        if (next > MaxCapacity)
        {
            next = MaxCapacity;
        }

        if (next <= _slots.Length)
        {
            throw new InvalidOperationException("The compact sent-packet ring is full.");
        }

        var grown = new QuicCompactSentRecord[next];
        int mask = _slots.Length - 1;
        for (int i = 0; i < _count; i++)
        {
            grown[i] = _slots[(_head + i) & mask];
        }

        _slots = grown;
        _head = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ReleaseSlot(in QuicCompactSentRecord slot)
    {
        slot.Buffer?.ReleaseRange(slot.Offset, slot.Length);
    }
}
