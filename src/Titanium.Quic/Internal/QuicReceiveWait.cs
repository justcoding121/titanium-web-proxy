using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Titanium.Quic;

/// <summary>
///     The cancellation source a receive loop waits on. It follows the loop's outer token and fires after the next
///     timer delay. One instance lives as long as the loop, and each iteration moves its deadline instead of building a new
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

    /// <summary>Moves the deadline for the next receive. A source that already fired is replaced.</summary>
    /// <remarks>
    ///     A receive that is still pending from the last pass registered its cancellation on this source. The source is therefore never reset:
    ///     <see cref="CancellationTokenSource.TryReset" /> returns true and quietly drops every registered callback, so a receive carried
    ///     across a pass would never see the new deadline or the outer token, and a lost datagram would leave the loop asleep for good.
    ///     <see cref="CancellationTokenSource.CancelAfter(TimeSpan)" /> re-schedules the one timer and keeps the registrations.
    /// </remarks>
    /// <param name="delay">The time after which the receive is cancelled, or <see langword="null" /> to wait without a timer.</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void Arm(TimeSpan? delay)
    {
        if (_source.IsCancellationRequested)
        {
            // Whatever was registered on it has been cancelled already.
            _registration.Dispose();
            _source.Dispose();
            _source = Create(_outer, out _registration);
        }

        _source.CancelAfter(delay ?? Timeout.InfiniteTimeSpan);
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

/// <summary>
/// Races a posted receive against a timer without cancelling the receive.
/// Cancelling the socket read drops a datagram that was already queued, and the acknowledgement
/// in that datagram is what opens the congestion window.
/// </summary>
/// <remarks>
/// One instance lives as long as the receive loop, so the timer and the timer's task are built once. Each wait only re-arms the
/// timer and does one <see cref="Task.WhenAny(Task, Task)"/>; <see cref="Task.WaitAsync(TimeSpan, CancellationToken)"/> built a
/// cancellation promise and a registration on every wake, and a linked source with <see cref="Task.Delay(TimeSpan, CancellationToken)"/>
/// before that was several kilobytes per 64 KiB transfer.
/// </remarks>
internal sealed class QuicReceiveRace : IDisposable
{
    private readonly Timer _timer;

    private readonly CancellationToken _outer;

    private CancellationTokenRegistration _registration;

    // Completed by the timer, replaced only once it has been completed. A wait the receive wins leaves it pending, so the next wait
    // reuses it; a late timer fire after the receive won is ignored because the deadline is disarmed before that path returns.
    private TaskCompletionSource<bool> _timerSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal QuicReceiveRace(CancellationToken outer)
    {
        _outer = outer;
        _timer = new Timer(static state => ((QuicReceiveRace)state!).Fire(), this, Timeout.Infinite, Timeout.Infinite);
        if (outer.CanBeCanceled)
        {
            _registration = outer.UnsafeRegister(static state => ((QuicReceiveRace)state!).Fire(), this);
        }
    }

    /// <summary>
    /// Waits for <paramref name="receive"/> or <paramref name="delay"/>, whichever finishes first. True when the receive finished,
    /// which means a datagram is there to take. The receive is never cancelled, so a datagram the socket already holds survives.
    /// </summary>
    internal async ValueTask<bool> DataArrivedFirstAsync(Task<UdpReceived> receive, TimeSpan delay, CancellationToken cancellationToken)
    {
        if (receive.IsCompleted)
        {
            return true;
        }

        cancellationToken.ThrowIfCancellationRequested();
        Task signal = _timerSignal.Task;
        _timer.Change(delay, Timeout.InfiniteTimeSpan);

        Task winner;
        try
        {
            winner = await Task.WhenAny(receive, signal).ConfigureAwait(false);
        }
        finally
        {
            _timer.Change(Timeout.Infinite, Timeout.Infinite);
        }

        if (ReferenceEquals(winner, receive))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return true;
        }

        // The timer fired. Its task is spent, so the next wait gets a fresh one.
        _timerSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        cancellationToken.ThrowIfCancellationRequested();
        return false;
    }

    private void Fire()
    {
        // The timer, and the outer token through its registration: both end the wait, and the token check above reports the
        // cancellation rather than a timeout.
        _timerSignal.TrySetResult(true);
    }

    public void Dispose()
    {
        _registration.Dispose();
        _timer.Dispose();
    }
}
