using System;
using System.Runtime.CompilerServices;

namespace Titanium.Quic;

/// <summary>
/// Received packet numbers for one packet number space. RFC 9000 section 12.3 requires a
/// duplicate check, and a receiver must still accept a packet that the network reordered.
/// The largest number keeps a 64-wide bit mask of the numbers below it: a repeated number
/// is a replay, a number inside the mask is out of order, and a number below the mask is
/// older than any reordering this connection tolerates.
/// </summary>
internal struct QuicPacketReplayWindow
{
    internal const int Span = 64;

    private ulong? _largest;

    private ulong _received;

    internal ulong? Largest => _largest;

    /// <summary>True when this number already arrived, or is older than the window keeps.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool IsDuplicate(ulong number)
    {
        if (_largest is not ulong largest)
        {
            return false;
        }

        if (number > largest)
        {
            return false;
        }

        ulong behind = largest - number;
        return behind >= Span || (_received & (1UL << (int)behind)) != 0;
    }

    /// <summary>True when this number is new. A replay returns false and leaves the window unchanged.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool TryAccept(ulong number)
    {
        if (_largest is not ulong largest)
        {
            _largest = number;
            _received = 1;
            return true;
        }

        if (number > largest)
        {
            ulong advance = number - largest;
            _received = advance >= Span ? 1UL : (_received << (int)advance) | 1UL;
            _largest = number;
            return true;
        }

        ulong behind = largest - number;
        if (behind >= Span)
        {
            return false;
        }

        ulong bit = 1UL << (int)behind;
        if ((_received & bit) != 0)
        {
            return false;
        }

        _received |= bit;
        return true;
    }

    internal void Reset()
    {
        _largest = null;
        _received = 0;
    }
}
