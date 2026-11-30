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

    internal QuicReceiveWait(CancellationToken outer)
    {
        _outer = outer;
        _source = Create(outer, out _registration);
    }

    /// <summary>Gets the token the receive waits on.</summary>
    internal CancellationToken Token => _source.Token;

    /// <summary>Prepares the source for the next receive. A source that already fired is replaced.</summary>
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

        if (delay is TimeSpan after)
        {
            _source.CancelAfter(after);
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
