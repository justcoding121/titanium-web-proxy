using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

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
/// One instance lives as long as the receive loop. The receive is hooked once, with a cached continuation, and the wait is a
/// reusable <see cref="ManualResetValueTaskSourceCore{TResult}"/>. The timer stays armed across wakes: it is moved only when the
/// new deadline is more than a millisecond earlier than the one already armed, and a fire while datagrams are still arriving
/// re-arms instead of taking the timer-queue lock on every datagram.
/// </remarks>
internal sealed class QuicReceiveRace : IValueTaskSource<bool>, IDisposable
{
    private readonly Timer _timer;

    private readonly Hook _hookA;

    private readonly Hook _hookB;

    private readonly CancellationToken _outer;

    private readonly long _oneMillisecond;

    private CancellationTokenRegistration _registration;

    private ManualResetValueTaskSourceCore<bool> _core;

    private ValueTask<UdpReceived> _pending;

    private CancellationToken _waitToken;

    private long _armedDeadlineTicks;

    private long _waitDeadlineTicks;

    private int _activeWait;

    private int _waitSerial;

    private int _hookToggle;

    // Bumped when a receive is hooked and again when it is taken, so a callback queued for the previous receive cannot
    // complete the wait that belongs to the next one.
    private int _liveGeneration;

    // Set on the loop thread, read on the IO thread that completes a receive. A bool is not a volatile location.
    private int _watching;

    // Set by the receive's own completion callback, which runs as part of publishing the result. Polling the awaiter's
    // IsCompleted and then calling GetResult races that publish and throws from the socket operation.
    private int _dataReady;

    private int _disposed;

    // Test seam: observes a timer move and lets a test interleave a wait with the timer callback without sleeps.
    internal Action<long>? TimerChangeForTest;

    internal Action? BeforeOnTimerChangeForTest;

    internal Action? AfterOnTimerChangeForTest;

    internal QuicReceiveRace(CancellationToken outer)
    {
        _outer = outer;
        _hookA = new Hook(this);
        _hookB = new Hook(this);
        _oneMillisecond = Stopwatch.Frequency / 1000;
        if (_oneMillisecond < 1)
        {
            _oneMillisecond = 1;
        }

        // The continuation of a wait must not run inside the timer callback: the next wait arms the timer, and
        // Timer.Change from inside its own callback can deadlock on the timer queue.
        _core.RunContinuationsAsynchronously = true;
        _timer = new Timer(static state => ((QuicReceiveRace)state!).OnTimer(), this, Timeout.Infinite, Timeout.Infinite);
        if (outer.CanBeCanceled)
        {
            _registration = outer.UnsafeRegister(static state => ((QuicReceiveRace)state!).Signal(false), this);
        }
    }

    /// <summary>True once <see cref="WaitForReceiveAsync"/> has taken the receive's awaiter. The result then comes from <see cref="Take"/>.</summary>
    internal bool Watching => Volatile.Read(ref _watching) != 0;

    /// <summary>True when the watched receive's callback has published the result. A timer that also fired must not drop it.</summary>
    internal bool Ready => Volatile.Read(ref _dataReady) != 0;

    internal long WaitDeadlineTicksForTest => Volatile.Read(ref _waitDeadlineTicks);

    internal void OnTimerForTest() => OnTimer();

    /// <summary>
    /// Waits until <paramref name="receive"/> completes or <paramref name="delay"/> elapses, whichever is first.
    /// True when the receive has completed. The receive is never cancelled.
    /// </summary>
    internal ValueTask<bool> WaitForReceiveAsync(in ValueTask<UdpReceived> receive, TimeSpan delay, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _watching) == 0)
        {
            Watch(in receive);
        }

        if (Ready)
        {
            return new ValueTask<bool>(true);
        }

        return Park(delay, cancellationToken);
    }

    /// <summary>Waits for the watched receive with no timer. Used when a datagram is already queued and the timer lost the race.</summary>
    internal ValueTask<bool> WaitReceiveOnlyAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Ready)
        {
            return new ValueTask<bool>(true);
        }

        return Park(Timeout.InfiniteTimeSpan, cancellationToken);
    }

    /// <summary>Takes the watched receive. The watch ends, so the next datagram is hooked on its own.</summary>
    internal UdpReceived Take()
    {
        // Clear the watch and retire the hooked generation before consuming the result. A completion callback queued for
        // this receive can still run after GetResult, and it must not signal the next wait as if that receive had finished.
        Volatile.Write(ref _watching, 0);
        Volatile.Write(ref _dataReady, 0);
        Interlocked.Increment(ref _liveGeneration);
        // Ready is published by the completion callback before this runs. One branch consumes the task.
        // A faulted receive throws, which is how the loop observes the socket error.
        ValueTask<UdpReceived> pending = _pending;
        if (!pending.IsCompleted)
        {
            throw new InvalidOperationException("The receive is not complete.");
        }

        return Consume(pending);
    }

    private static UdpReceived Consume(ValueTask<UdpReceived> pending)
    {
        if (pending.IsCompletedSuccessfully)
        {
            return pending.Result;
        }

        return pending.AsTask().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _disposed, 1);
        _registration.Dispose();
        _timer.Dispose();
    }

    private void Watch(in ValueTask<UdpReceived> receive)
    {
        Hook hook = (Interlocked.Increment(ref _hookToggle) & 1) == 0 ? _hookA : _hookB;
        int generation = Interlocked.Increment(ref _liveGeneration);
        Volatile.Write(ref hook.Generation, generation);
        _pending = receive;
        // The awaiter only has to live until the continuation is registered. The pending task and the hook keep
        // the callback reachable after this method returns; the awaiter itself is not read again.
        ValueTaskAwaiter<UdpReceived> awaiter = _pending.GetAwaiter();
        Volatile.Write(ref _watching, 1);
        // Always hook. A completed awaiter runs the callback before this returns, after its result was published.
        // Skipping the hook and reading IsCompleted lets the loop call GetResult while SetResult is still on the other thread.
        awaiter.UnsafeOnCompleted(hook.Run);
    }

    private ValueTask<bool> Park(TimeSpan delay, CancellationToken cancellationToken)
    {
        _core.Reset();
        short version = _core.Version;
        int id = Interlocked.Increment(ref _waitSerial);
        // A full fence, paired with the one in Hook.Invoke. The parked wait is published and the ready flag is read after it;
        // the completion sets the flag and then looks for a parked wait. With a plain release store the read can pass the
        // write, both sides miss each other, and a wait without a timer sleeps for good while its datagram is ready.
        Interlocked.Exchange(ref _activeWait, id);
        Arm(delay);
        if (Volatile.Read(ref _activeWait) != id || Ready || cancellationToken.IsCancellationRequested)
        {
            if (Interlocked.CompareExchange(ref _activeWait, 0, id) != id)
            {
                _waitToken = cancellationToken;
                return new ValueTask<bool>(this, version);
            }

            cancellationToken.ThrowIfCancellationRequested();
            return new ValueTask<bool>(Ready);
        }

        _waitToken = cancellationToken;
        return new ValueTask<bool>(this, version);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Arm(TimeSpan delay)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (delay == Timeout.InfiniteTimeSpan)
        {
            // No deadline of our own. A timer armed for an earlier wait keeps running; its fire re-arms or clears itself.
            Volatile.Write(ref _waitDeadlineTicks, long.MaxValue);
            return;
        }

        if (delay < TimeSpan.Zero)
        {
            delay = TimeSpan.Zero;
        }

        // Timer.Change rejects a due time above 4294967294 ms. A clamped idle deadline can sit further out than that.
        TimeSpan timerDueMax = TimeSpan.FromMilliseconds(uint.MaxValue - 1);
        if (delay > timerDueMax)
        {
            delay = timerDueMax;
        }

        long now = Stopwatch.GetTimestamp();
        long deadline = now + (long)(delay.TotalSeconds * Stopwatch.Frequency);
        if (deadline < now)
        {
            deadline = long.MaxValue;
        }

        // A full fence, paired with the one in OnTimer: either this sees that the timer has fired, or the fire sees this deadline.
        Interlocked.Exchange(ref _waitDeadlineTicks, deadline);
        long armed = Volatile.Read(ref _armedDeadlineTicks);
        // A deadline that is later than the one already armed is left alone. The fire re-arms when this wait is still in the future,
        // so a 25 ms acknowledgement timer is not reprogrammed on every datagram.
        if (armed == 0 || deadline + _oneMillisecond < armed)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            // Publish the deadline before moving the timer so a fire in between leaves it cleared instead of
            // letting this thread write a past deadline over the zero.
            Interlocked.Exchange(ref _armedDeadlineTicks, deadline);
            if (_timer.Change(delay, Timeout.InfiniteTimeSpan))
            {
                TimerChangeForTest?.Invoke(deadline);
            }
            else
            {
                Interlocked.Exchange(ref _armedDeadlineTicks, 0);
            }
        }
    }

    private void OnTimer()
    {
        // Cleared before the wait is read. Clearing it afterwards could wipe out what a wait parked in between relied on,
        // and that wait would then have no timer at all.
        Interlocked.Exchange(ref _armedDeadlineTicks, 0);
        if (Volatile.Read(ref _activeWait) == 0)
        {
            return;
        }

        long waitDeadline = Volatile.Read(ref _waitDeadlineTicks);
        if (waitDeadline == long.MaxValue)
        {
            return;
        }

        long now = Stopwatch.GetTimestamp();
        if (now + _oneMillisecond >= waitDeadline)
        {
            Signal(data: false);
            return;
        }

        while (true)
        {
            long remain = waitDeadline - Stopwatch.GetTimestamp();
            if (remain <= _oneMillisecond)
            {
                // A deadline published while the timer was being moved is already due.
                Interlocked.Exchange(ref _armedDeadlineTicks, 0);
                Signal(data: false);
                return;
            }

            var remaining = TimeSpan.FromSeconds(remain / (double)Stopwatch.Frequency);
            if (remaining < TimeSpan.FromMilliseconds(1))
            {
                remaining = TimeSpan.FromMilliseconds(1);
            }

            BeforeOnTimerChangeForTest?.Invoke();
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            // Publish the deadline before moving the timer so a fire in between leaves it cleared instead of
            // letting this thread write a past deadline over the zero.
            Interlocked.Exchange(ref _armedDeadlineTicks, waitDeadline);
            if (!_timer.Change(remaining, Timeout.InfiniteTimeSpan))
            {
                Interlocked.Exchange(ref _armedDeadlineTicks, 0);
                return;
            }

            TimerChangeForTest?.Invoke(waitDeadline);
            AfterOnTimerChangeForTest?.Invoke();
            Interlocked.MemoryBarrier();
            long wanted = Volatile.Read(ref _waitDeadlineTicks);
            if (wanted == waitDeadline)
            {
                return;
            }

            if (wanted == long.MaxValue)
            {
                Interlocked.Exchange(ref _armedDeadlineTicks, 0);
                return;
            }

            waitDeadline = wanted;
        }
    }

    private sealed class Hook
    {
        internal readonly Action Run;

        internal int Generation;

        private readonly QuicReceiveRace _race;

        internal Hook(QuicReceiveRace race)
        {
            _race = race;
            Run = Invoke;
        }

        private void Invoke()
        {
            // Generation is the receive this callback was hooked for. Take moves the live generation, and the next watch
            // writes its own generation into the other hook, so this field still names the receive that queued us.
            int generation = Volatile.Read(ref Generation);
            if (generation == 0 || generation != Volatile.Read(ref _race._liveGeneration))
            {
                return;
            }

            // A full fence, paired with the one in Park.
            Interlocked.Exchange(ref _race._dataReady, 1);
            int id = Volatile.Read(ref _race._activeWait);
            // The loop can see the flag, take this receive, and park for the next one before this line. That wait is not this
            // receive's to end: ended early it leaves the loop waiting for a datagram without its timer. Take moves the generation
            // before a new wait is published, so a wait read here that belongs to the next receive always shows the move.
            if (generation == Volatile.Read(ref _race._liveGeneration))
            {
                _race.Complete(id, data: true);
            }
        }
    }

    private void Signal(bool data) => Complete(Volatile.Read(ref _activeWait), data);

    private void Complete(int id, bool data)
    {
        if (id == 0 || Interlocked.CompareExchange(ref _activeWait, 0, id) != id)
        {
            return;
        }

        // A datagram resumes the waiter on this thread. The socket completion already hopped once, and a second pool
        // item was the rest of the park. The timer and the outer cancellation stay asynchronous: the next wait arms
        // the timer, and Timer.Change from inside its own callback can deadlock the timer queue.
        _core.RunContinuationsAsynchronously = !data;
        _core.SetResult(data);
    }

    bool IValueTaskSource<bool>.GetResult(short token)
    {
        bool data = _core.GetResult(token);
        _waitToken.ThrowIfCancellationRequested();
        _outer.ThrowIfCancellationRequested();
        return data || Ready;
    }

    ValueTaskSourceStatus IValueTaskSource<bool>.GetStatus(short token) => _core.GetStatus(token);

    void IValueTaskSource<bool>.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        => _core.OnCompleted(continuation, state, token, flags);
}
