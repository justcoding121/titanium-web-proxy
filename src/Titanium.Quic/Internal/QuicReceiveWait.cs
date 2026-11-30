using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Titanium.Quic;

/// <summary>
///     The cancellation source a receive loop waits on. It follows the loop's outer token and fires after the next
///     timer delay. One instance lives as long as the loop, and each iteration resets it instead of building a new
///     linked source.
/// </summary>
internal sealed class QuicReceiveWait : IDisposable
{
    private readonly CancellationToken _outer;

    private CancellationTokenSource _source;

    private CancellationTokenRegistration _registration;

    // The deadline that the timer was armed for by ArmAt, and whether any timer is armed at all.
    private DateTimeOffset? _armedDue;

    private bool _timerArmed;

    internal QuicReceiveWait(CancellationToken outer)
    {
        _outer = outer;
        _source = Create(outer, out _registration);
    }

    /// <summary>Gets the token the receive waits on.</summary>
    internal CancellationToken Token => _source.Token;

    /// <summary>Prepares the source for the next receive. A source that already fired is replaced. The timer is always re-armed.</summary>
    /// <param name="delay">The time after which the receive is cancelled, or <see langword="null" /> to wait without a timer.</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void Arm(TimeSpan? delay)
    {
        if (!_source.TryReset())
        {
            _registration.Dispose();
            _source.Dispose();
            _source = Create(_outer, out _registration);
        }

        _armedDue = null;
        _timerArmed = false;
        if (delay is TimeSpan after)
        {
            _source.CancelAfter(after);
            _timerArmed = true;
        }
    }

    /// <summary>
    ///     Prepares the source for the next receive, and leaves the timer alone when it is already armed for this deadline. A loop that
    ///     takes a datagram and comes back with the same earliest deadline does not reset the source and arm a timer again. A source that
    ///     already fired is replaced, and a deadline that moved, or that went away, is re-armed.
    /// </summary>
    /// <param name="due">The earliest deadline, or <see langword="null" /> when nothing is waiting for a timer.</param>
    /// <param name="now">The time that <paramref name="due" /> is measured from.</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void ArmAt(DateTimeOffset? due, DateTimeOffset now)
    {
        if (_source.IsCancellationRequested)
        {
            // Fired, or the outer token was cancelled. Arm builds a new source.
            _armedDue = null;
        }
        else if (due is DateTimeOffset same && _armedDue is DateTimeOffset armed && same == armed)
        {
            return;
        }
        else if (due is null && !_timerArmed)
        {
            return;
        }

        if (due is DateTimeOffset deadline)
        {
            Arm(deadline - now);
            _armedDue = deadline;
        }
        else
        {
            Arm(null);
        }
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
