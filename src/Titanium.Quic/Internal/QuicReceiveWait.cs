using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Titanium.Quic;

/// <summary>
///     The cancellation source a receive loop waits on. It follows the loop's outer token and fires at the next timer
///     deadline. One instance lives as long as the loop. Its timer stays armed across receives, and it is re-armed only
///     when a deadline earlier than the armed one appears, so a datagram does not touch the timer queue.
/// </summary>
internal sealed class QuicReceiveWait : IDisposable
{
    /// <summary>The value a deadline has when nothing is due.</summary>
    internal const long NoDeadline = long.MaxValue;

    private readonly CancellationToken _outer;

    private CancellationTokenSource _source;

    private CancellationTokenRegistration _registration;

    private long _armedDue = NoDeadline;

    internal QuicReceiveWait(CancellationToken outer)
    {
        _outer = outer;
        _source = Create(outer, out _registration);
    }

    /// <summary>Gets the token the receive waits on.</summary>
    internal CancellationToken Token => _source.Token;

    /// <summary>
    ///     True when the armed timer already covers <paramref name="dueTicks"/>: the source has not fired and its timer
    ///     fires no later than that deadline. A timer that fires early only costs one spurious wake.
    /// </summary>
    /// <param name="dueTicks">The earliest deadline as UTC ticks, or <see cref="NoDeadline"/>.</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool Covers(long dueTicks)
    {
        if (_source.IsCancellationRequested)
        {
            return false;
        }

        return dueTicks == NoDeadline || _armedDue <= dueTicks;
    }

    /// <summary>Prepares the source for the next receive. A source that already fired is replaced.</summary>
    /// <param name="dueTicks">The earliest deadline as UTC ticks, or <see cref="NoDeadline"/> to wait without a timer.</param>
    /// <param name="nowTicks">The current time as UTC ticks.</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void Arm(long dueTicks, long nowTicks)
    {
        if (_source.IsCancellationRequested)
        {
            _registration.Dispose();
            _source.Dispose();
            _source = Create(_outer, out _registration);
            _armedDue = NoDeadline;
        }

        if (dueTicks == NoDeadline || dueTicks >= _armedDue)
        {
            return;
        }

        _source.CancelAfter(TimeSpan.FromTicks(Math.Max(0, dueTicks - nowTicks)));
        _armedDue = dueTicks;
    }

    public void Dispose()
    {
        _registration.Dispose();
        _source.Dispose();
    }

    private static CancellationTokenSource Create(CancellationToken outer, out CancellationTokenRegistration registration)
    {
        var source = new CancellationTokenSource();
        registration = outer.CanBeCanceled
            ? outer.UnsafeRegister(static state => ((CancellationTokenSource)state!).Cancel(), source)
            : default;
        return source;
    }
}
