using System;
using System.Runtime.CompilerServices;

namespace Titanium.Quic;

/// <summary>
/// One in-flight packet. The loss detector stores these in a ring indexed by packet number so an
/// acknowledgement looks a packet up in constant time and does not compact a list of survivors.
/// </summary>
internal struct QuicSentPacket
{
    internal ulong Number;

    internal DateTimeOffset Sent;

    internal int Bytes;

    internal QuicPacketKind Kind;

    internal QuicPlaintextSpans? Payload;

    internal bool Pmtu;

    internal bool Unreliable;
}

/// <summary>
/// In-flight packets of one packet-number space, stored in a ring indexed by packet number.
/// Insert, lookup, acknowledgement and loss removal are constant time in the packet number.
/// Untracked numbers leave holes; the ring grows when the span from the oldest to the newest
/// packet no longer fits, and it does not compact survivors after an acknowledgement.
/// </summary>
internal sealed class QuicSentPacketRing
{
    /// <summary>Slots a new ring starts with. A 256 KiB flight of ~1,200-byte packets fits without growing.</summary>
    internal const int InitialCapacity = 256;

    private QuicSentPacket[] _slots = new QuicSentPacket[InitialCapacity];

    private bool[] _occupied = new bool[InitialCapacity];

    private ulong _oldest;

    private ulong _newest;

    private int _count;

    internal int Count => _count;

    internal int Capacity => _slots.Length;

    internal ulong OldestNumber => _oldest;

    internal ulong NewestNumber => _newest;

    internal bool IsEmpty => _count == 0;

    /// <summary>Places <paramref name="packet"/> in the slot for its number, growing the ring when the span no longer fits.</summary>
    internal void Add(in QuicSentPacket packet)
    {
        ulong number = packet.Number;
        if (_count == 0)
        {
            _oldest = number;
            _newest = number;
        }
        else
        {
            if (number < _oldest)
            {
                _oldest = number;
            }

            if (number > _newest)
            {
                _newest = number;
            }
        }

        EnsureSpan();
        int index = IndexOf(number);
        if (_occupied[index])
        {
            return;
        }

        _slots[index] = packet;
        _occupied[index] = true;
        _count++;
    }

    /// <summary>True when <paramref name="number"/> is still in flight.</summary>
    internal bool TryGet(ulong number, out QuicSentPacket packet)
    {
        if (_count == 0 || number < _oldest || number > _newest)
        {
            packet = default;
            return false;
        }

        int index = IndexOf(number);
        if (!_occupied[index] || _slots[index].Number != number)
        {
            packet = default;
            return false;
        }

        packet = _slots[index];
        return true;
    }

    /// <summary>Removes the packet with <paramref name="number"/> when it is still in flight.</summary>
    internal bool TryRemove(ulong number, out QuicSentPacket packet)
    {
        if (!TryGet(number, out packet))
        {
            return false;
        }

        int index = IndexOf(number);
        _slots[index] = default;
        _occupied[index] = false;
        _count--;
        if (_count == 0)
        {
            _oldest = 0;
            _newest = 0;
            return true;
        }

        if (number == _oldest)
        {
            AdvanceOldest();
        }

        if (number == _newest)
        {
            RetreatNewest();
        }

        return true;
    }

    /// <summary>The oldest packet still in flight, skipping holes left by untracked numbers.</summary>
    internal bool TryOldest(out QuicSentPacket packet)
    {
        if (_count == 0)
        {
            packet = default;
            return false;
        }

        return TryGet(_oldest, out packet);
    }

    /// <summary>Drops every packet without releasing payloads. The caller releases them first.</summary>
    internal void Clear()
    {
        if (_count == 0)
        {
            return;
        }

        Array.Clear(_slots);
        Array.Clear(_occupied);
        _count = 0;
        _oldest = 0;
        _newest = 0;
    }

    /// <summary>Enumerates occupied packets from the oldest number to the newest.</summary>
    public Enumerator GetEnumerator() => new(this);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int IndexOf(ulong number) => (int)(number % (ulong)_slots.Length);

    private void EnsureSpan()
    {
        ulong span = _newest - _oldest + 1;
        if (span <= (ulong)_slots.Length)
        {
            return;
        }

        int next = _slots.Length;
        while ((ulong)next < span)
        {
            next *= 2;
        }

        Grow(next);
    }

    private void Grow(int capacity)
    {
        var slots = new QuicSentPacket[capacity];
        var occupied = new bool[capacity];
        if (_count > 0)
        {
            ulong number = _oldest;
            ulong end = _newest;
            while (true)
            {
                int oldIndex = (int)(number % (ulong)_slots.Length);
                if (_occupied[oldIndex] && _slots[oldIndex].Number == number)
                {
                    int newIndex = (int)(number % (ulong)capacity);
                    slots[newIndex] = _slots[oldIndex];
                    occupied[newIndex] = true;
                }

                if (number == end)
                {
                    break;
                }

                number++;
            }
        }

        _slots = slots;
        _occupied = occupied;
    }

    private void AdvanceOldest()
    {
        ulong number = _oldest + 1;
        ulong end = _newest;
        while (number <= end)
        {
            int index = IndexOf(number);
            if (_occupied[index] && _slots[index].Number == number)
            {
                _oldest = number;
                return;
            }

            number++;
        }

        _oldest = _newest;
    }

    private void RetreatNewest()
    {
        if (_newest == 0)
        {
            return;
        }

        ulong number = _newest - 1;
        while (number >= _oldest)
        {
            int index = IndexOf(number);
            if (_occupied[index] && _slots[index].Number == number)
            {
                _newest = number;
                return;
            }

            if (number == 0)
            {
                break;
            }

            number--;
        }

        _newest = _oldest;
    }

    internal struct Enumerator
    {
        private readonly QuicSentPacketRing _ring;

        private ulong _next;

        private int _remaining;

        private QuicSentPacket _current;

        internal Enumerator(QuicSentPacketRing ring)
        {
            _ring = ring;
            _next = ring._oldest;
            _remaining = ring._count;
            _current = default;
        }

        public readonly QuicSentPacket Current => _current;

        public bool MoveNext()
        {
            if (_remaining == 0)
            {
                return false;
            }

            ulong end = _ring._newest;
            ulong number = _next;
            while (true)
            {
                if (_ring.TryGet(number, out _current))
                {
                    _remaining--;
                    _next = number + 1;
                    return true;
                }

                if (number == end)
                {
                    _remaining = 0;
                    return false;
                }

                number++;
            }
        }
    }
}
