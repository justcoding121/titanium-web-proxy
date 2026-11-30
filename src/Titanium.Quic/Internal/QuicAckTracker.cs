using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Titanium.Quic;

/// <summary>
/// Received packet numbers for one packet number space, kept as descending ranges so one ACK
/// frame can acknowledge everything that arrived. A receiver that acknowledged only the largest
/// number would strand every older packet as permanently lost once a single ACK was dropped.
/// </summary>
internal sealed class QuicAckTracker
{
    internal const int MaxRanges = QuicFrameReader.MaxAckRanges;

    private readonly List<Range> _ranges = [];

    internal ulong? Largest => _ranges.Count == 0 ? null : _ranges[0].Largest;

    /// <summary>Records a received number. The caller has already rejected duplicates.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void Accept(ulong number)
    {
        for (int i = 0; i < _ranges.Count; i++)
        {
            Range range = _ranges[i];
            if (number > range.Largest)
            {
                if (number == range.Largest + 1)
                {
                    range.Largest = number;
                    _ranges[i] = range;
                    Join(i);
                    return;
                }

                _ranges.Insert(i, new Range(number, number));
                Prune();
                return;
            }

            if (number >= range.Smallest)
            {
                return;
            }

            if (number == range.Smallest - 1)
            {
                range.Smallest = number;
                _ranges[i] = range;
                Join(i);
                return;
            }
        }

        _ranges.Add(new Range(number, number));
        Prune();
    }

    /// <summary>Writes the ranges newest first. Returns the count, or 0 when nothing is held.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal int Fill(Span<QuicAckRange> destination, out ulong largest)
    {
        largest = 0;
        if (_ranges.Count == 0 || destination.Length == 0)
        {
            return 0;
        }

        int count = Math.Min(_ranges.Count, destination.Length);
        largest = _ranges[0].Largest;
        destination[0] = new QuicAckRange { Length = _ranges[0].Largest - _ranges[0].Smallest };
        for (int i = 1; i < count; i++)
        {
            Range previous = _ranges[i - 1];
            Range current = _ranges[i];
            destination[i] = new QuicAckRange
            {
                // RFC 9000 section 19.3.1: the gap counts the unacknowledged numbers between ranges.
                Gap = previous.Smallest - current.Largest - 2,
                Length = current.Largest - current.Smallest,
            };
        }

        return count;
    }

    internal void Clear() => _ranges.Clear();

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Join(int index)
    {
        if (index + 1 >= _ranges.Count)
        {
            return;
        }

        Range upper = _ranges[index];
        Range lower = _ranges[index + 1];
        if (upper.Smallest > lower.Largest && upper.Smallest - 1 != lower.Largest)
        {
            return;
        }

        _ranges[index] = new Range(upper.Largest, lower.Smallest);
        _ranges.RemoveAt(index + 1);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Prune()
    {
        if (_ranges.Count <= MaxRanges)
        {
            return;
        }

        _ranges.RemoveRange(MaxRanges, _ranges.Count - MaxRanges);
    }

    private struct Range
    {
        internal Range(ulong largest, ulong smallest)
        {
            Largest = largest;
            Smallest = smallest;
        }

        internal ulong Largest;

        internal ulong Smallest;
    }
}
