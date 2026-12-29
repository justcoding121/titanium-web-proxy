using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Titanium.Quic;

/// <summary>
/// The packet numbers one side has sent in one packet number space, kept as descending ranges of
/// consecutive numbers. Numbers are issued in order and nearly always sent in order, so the list stays
/// at one or a few entries however many packets a connection sends, and a membership check costs
/// the number of ranges rather than the number of packets.
/// </summary>
internal sealed class QuicNumberRanges
{
    private readonly List<Range> _ranges = [];

    internal int RangeCount => _ranges.Count;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void Add(ulong number)
    {
        if (TryExtendNewest(number))
        {
            return;
        }

        for (int i = 0; i < _ranges.Count; i++)
        {
            Range range = _ranges[i];
            if (number > range.Largest)
            {
                if (number - range.Largest == 1)
                {
                    _ranges[i] = new Range(range.Smallest, number);
                    Join(i);
                    return;
                }

                _ranges.Insert(i, new Range(number, number));
                return;
            }

            if (number >= range.Smallest)
            {
                return;
            }

            if (range.Smallest - number == 1)
            {
                _ranges[i] = new Range(number, range.Largest);
                Join(i);
                return;
            }
        }

        _ranges.Add(new Range(number, number));
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool TryExtendNewest(ulong number)
    {
        if (_ranges.Count == 0)
        {
            return false;
        }

        Range newest = _ranges[0];
        ulong largest = newest.Largest;
        if (number == largest)
        {
            return true;
        }

        if (largest != ulong.MaxValue && number == largest + 1)
        {
            _ranges[0] = new Range(newest.Smallest, number);
            return true;
        }

        return false;
    }

    /// <summary>True when every number from <paramref name="smallest"/> through <paramref name="largest"/> was added.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool ContainsAll(ulong smallest, ulong largest)
    {
        for (int i = 0; i < _ranges.Count; i++)
        {
            Range range = _ranges[i];
            if (range.Largest < largest)
            {
                return false;
            }

            if (range.Smallest <= largest)
            {
                return range.Smallest <= smallest;
            }
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Join(int index)
    {
        if (index + 1 >= _ranges.Count)
        {
            return;
        }

        Range upper = _ranges[index];
        Range lower = _ranges[index + 1];
        if (upper.Smallest - lower.Largest > 1)
        {
            return;
        }

        _ranges[index] = new Range(lower.Smallest, upper.Largest);
        _ranges.RemoveAt(index + 1);
    }

    private readonly struct Range
    {
        internal Range(ulong smallest, ulong largest)
        {
            Smallest = smallest;
            Largest = largest;
        }

        internal ulong Smallest { get; }

        internal ulong Largest { get; }
    }
}
