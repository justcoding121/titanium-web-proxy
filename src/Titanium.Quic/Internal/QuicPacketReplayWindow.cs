using System;
using System.Runtime.CompilerServices;

namespace Titanium.Quic;

/// <summary>
/// Received packet numbers for one packet number space. RFC 9000 section 12.3 requires a
/// duplicate check, and a receiver must still accept a packet that the network reordered.
/// The largest number keeps a 1,024-wide bit mask of the numbers below it: a repeated number
/// is a replay, a number inside the mask is out of order, and a number below the mask is
/// older than any reordering this connection tolerates. The mask is sixteen inline words, so
/// a check or an update does not allocate.
/// </summary>
internal struct QuicPacketReplayWindow
{
    internal const int Span = 1024;

    private const int WordBits = 64;

    private const int WordCount = Span / WordBits;

    private ulong? _largest;

    private Mask _received;

    internal ulong? Largest => _largest;

    /// <summary>True when this number already arrived, or is older than the window keeps.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool IsDuplicate(ulong number)
    {
        if (_largest is not ulong largest || number > largest)
        {
            return false;
        }

        ulong behind = largest - number;
        return behind >= (ulong)Span || BitSet(behind);
    }

    /// <summary>True when this number is new. A replay returns false and leaves the window unchanged.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool TryAccept(ulong number)
    {
        if (_largest is not ulong largest)
        {
            _largest = number;
            SetOnlyNewest();
            return true;
        }

        if (number > largest)
        {
            ulong advance = number - largest;
            if (advance >= (ulong)Span)
            {
                SetOnlyNewest();
            }
            else
            {
                ShiftLeft((int)advance);
            }

            _largest = number;
            return true;
        }

        ulong behind = largest - number;
        if (behind >= (ulong)Span || BitSet(behind))
        {
            return false;
        }

        SetBit(behind);
        return true;
    }

    internal void Reset()
    {
        _largest = null;
        Clear();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool BitSet(ulong behind)
    {
        int word = (int)(behind >> 6);
        int bit = (int)(behind & (WordBits - 1));
        return (_received[word] & (1UL << bit)) != 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetBit(ulong behind)
    {
        int word = (int)(behind >> 6);
        int bit = (int)(behind & (WordBits - 1));
        _received[word] |= 1UL << bit;
    }

    private void SetOnlyNewest()
    {
        Clear();
        _received[0] = 1;
    }

    private void Clear()
    {
        for (int i = 0; i < WordCount; i++)
        {
            _received[i] = 0;
        }
    }

    /// <summary>Moves every received bit <paramref name="advance"/> places toward older numbers and marks the new largest.</summary>
    private void ShiftLeft(int advance)
    {
        int wordShift = advance >> 6;
        int bitShift = advance & (WordBits - 1);
        if (bitShift == 0)
        {
            for (int i = WordCount - 1; i >= 0; i--)
            {
                int source = i - wordShift;
                _received[i] = (uint)source < (uint)WordCount ? _received[source] : 0;
            }
        }
        else
        {
            int inverse = WordBits - bitShift;
            for (int i = WordCount - 1; i >= 0; i--)
            {
                int source = i - wordShift;
                ulong high = (uint)source < (uint)WordCount ? _received[source] : 0;
                int lower = source - 1;
                ulong low = (uint)lower < (uint)WordCount ? _received[lower] : 0;
                _received[i] = (high << bitShift) | (low >> inverse);
            }
        }

        _received[0] |= 1;
    }

    [InlineArray(WordCount)]
    private struct Mask
    {
        private ulong _element0;
    }
}
