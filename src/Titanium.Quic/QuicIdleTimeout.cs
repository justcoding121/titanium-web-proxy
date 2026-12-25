using System;
using System.Threading;

namespace Titanium.Quic;

/// <summary>Converts a configured idle timeout into the millisecond value QUIC advertises.</summary>
internal static class QuicIdleTimeout
{
    /// <summary>
    /// Zero and <see cref="Timeout.InfiniteTimeSpan"/> disable the timeout.
    /// A positive value below one millisecond rounds up to one millisecond.
    /// Other negative values are rejected.
    /// </summary>
    internal static bool TryMilliseconds(TimeSpan timeout, out ulong milliseconds)
    {
        milliseconds = 0;
        if (timeout == TimeSpan.Zero || timeout == Timeout.InfiniteTimeSpan)
        {
            return true;
        }

        if (timeout < TimeSpan.Zero)
        {
            return false;
        }

        double value = timeout.TotalMilliseconds;
        if (value < 1)
        {
            milliseconds = 1;
            return true;
        }

        milliseconds = (ulong)value;
        return true;
    }
}
