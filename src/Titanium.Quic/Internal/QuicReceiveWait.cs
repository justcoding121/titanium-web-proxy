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
internal static class QuicReceiveRace
{
    internal static async ValueTask<bool> DataArrivedFirstAsync(Task<UdpReceived> receive, TimeSpan delay, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task delayTask = Task.Delay(delay, linked.Token);
        Task winner = await Task.WhenAny(receive, delayTask).ConfigureAwait(false);
        if (winner == receive)
        {
            linked.Cancel();
            return true;
        }

        cancellationToken.ThrowIfCancellationRequested();
        return false;
    }
}
