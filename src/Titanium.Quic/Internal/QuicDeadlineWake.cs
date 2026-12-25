using System;
using System.Threading;

namespace Titanium.Quic;

/// <summary>
/// One lazy one-shot timer for a receive loop that may already be waiting. A published deadline that is earlier than
/// the time this timer is armed for moves the timer. A later deadline, or none, leaves it alone. The receive loop is
/// not woken on every arm.
/// </summary>
internal sealed class QuicDeadlineWake : IDisposable
{
    private readonly object _gate = new();

    private readonly Func<long> _earliestTicks;

    private readonly Action<DateTimeOffset> _onDue;

    private Timer? _timer;

    private long _armedFor = long.MaxValue;

    private int _disposed;

    internal QuicDeadlineWake(Func<long> earliestTicks, Action<DateTimeOffset> onDue)
    {
        _earliestTicks = earliestTicks;
        _onDue = onDue;
    }

    internal long ArmedForTicks => Volatile.Read(ref _armedFor);

    /// <summary>Moves the timer only when <paramref name="dueTicks"/> is earlier than the time it is already armed for.</summary>
    internal void Note(long dueTicks)
    {
        if (dueTicks == 0 || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        lock (_gate)
        {
            if (_disposed != 0 || dueTicks >= _armedFor)
            {
                return;
            }

            ArmLocked(dueTicks);
        }
    }

    public void Dispose()
    {
        Timer? timer;
        lock (_gate)
        {
            if (_disposed != 0)
            {
                return;
            }

            _disposed = 1;
            _armedFor = long.MaxValue;
            timer = _timer;
            _timer = null;
        }

        timer?.Dispose();
    }

    private void ArmLocked(long dueTicks)
    {
        long now = TimeProvider.System.GetUtcNow().UtcTicks;
        long delayTicks = dueTicks - now;
        long minimum = QuicConnectionSession.StuckTimerRetry.Ticks;
        if (delayTicks < minimum)
        {
            delayTicks = minimum;
        }

        // Timer.Change rejects a due time above 4294967294 ms. A clamped idle deadline can sit further out than that.
        long timerDueMaxTicks = TimeSpan.FromMilliseconds(uint.MaxValue - 1).Ticks;
        if (delayTicks > timerDueMaxTicks)
        {
            delayTicks = timerDueMaxTicks;
        }

        // An overdue deadline is published again with every packet. The time already armed for stays, or it would never come.
        long target = now + delayTicks;
        if (target >= _armedFor)
        {
            return;
        }

        _armedFor = target;
        EnsureTimerLocked();
        _timer!.Change(TimeSpan.FromTicks(delayTicks), Timeout.InfiniteTimeSpan);
    }

    private void EnsureTimerLocked()
    {
        if (_timer is not null)
        {
            return;
        }

        // The callback must not capture the publisher's execution context, and the timer is created once.
        using (ExecutionContext.SuppressFlow())
        {
            _timer = new Timer(static state => ((QuicDeadlineWake)state!).Fire(), this, Timeout.Infinite, Timeout.Infinite);
        }
    }

    private void Fire()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        lock (_gate)
        {
            if (_disposed != 0)
            {
                return;
            }

            _armedFor = long.MaxValue;
        }

        try
        {
            long earliest = _earliestTicks();
            DateTimeOffset now = TimeProvider.System.GetUtcNow();
            if (earliest != long.MaxValue && earliest <= now.UtcTicks)
            {
                _onDue(now);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The callback must not leave this thread. The owner closes the failed connection.
        }
        finally
        {
            RearmAfterFire();
        }
    }

    private void RearmAfterFire()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        long earliest;
        DateTimeOffset now;
        try
        {
            earliest = _earliestTicks();
            now = TimeProvider.System.GetUtcNow();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Note(TimeProvider.System.GetUtcNow().UtcTicks + QuicConnectionSession.StuckTimerRetry.Ticks);
            return;
        }

        if (earliest == long.MaxValue)
        {
            return;
        }

        if (earliest > now.UtcTicks)
        {
            Note(earliest);
            return;
        }

        // The deadline did not move into the future. Retry on the same floor the receive loop uses so a stuck timer cannot spin.
        Note(now.UtcTicks + QuicConnectionSession.StuckTimerRetry.Ticks);
    }
}
