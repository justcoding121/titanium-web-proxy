using System;
using System.Diagnostics;
using System.Threading;

namespace Titanium.Quic;

/// <summary>
///     The condition a drain parks on between the batches of a burst.
///     <para>
///         A drain that has emptied its connection's queue waits here for the next datagram of the burst instead of spinning on
///         the thread-pool worker it runs on. <see cref="Set" /> records the post before it wakes anyone, so a datagram queued
///         between a waiter's check and its wait is never missed: the waiter sees the record and returns at once.
///     </para>
///     <para>
///         Nothing here calls back into the queue that owns it, and it takes no other lock. A wait therefore cannot be part of a
///         cycle with the queue's gate, which is what a callback from inside <see cref="WaitOne" /> would build.
///     </para>
///     <para>
///         The wait is bounded, because the acknowledgement the drain holds has to leave even when no datagram follows. An idle
///         socket therefore costs one parked thread for that window and no CPU, where a <c>Thread.SpinWait</c> loop cost the
///         whole window on a core the receive pump, the load generator, and the kernel's own drain work all need.
///     </para>
/// </summary>
internal sealed class QuicDatagramSignal
{
    private readonly object _gate = new();

    private int _pending;

    private int _parked;

    private int _closed;

    /// <summary>True while a drain is parked here, for a test that proves the wait did not spin.</summary>
    internal bool Parked => Volatile.Read(ref _parked) > 0;

    /// <summary>True when a post has been recorded and not yet taken.</summary>
    internal bool Pending => Volatile.Read(ref _pending) != 0;

    /// <summary>Records a post and wakes a parked drain.</summary>
    internal void Set()
    {
        Volatile.Write(ref _pending, 1);
        if (Volatile.Read(ref _parked) != 0)
        {
            lock (_gate)
            {
                Monitor.PulseAll(_gate);
            }
        }
    }

    /// <summary>Takes the recorded post, if one is waiting. Called by a drain once it has its datagrams.</summary>
    internal void Take() => Volatile.Write(ref _pending, 0);

    /// <summary>Releases every wait and refuses later ones, so a parked drain does not sit out its window as the queue closes.</summary>
    internal void Close()
    {
        Volatile.Write(ref _closed, 1);
        lock (_gate)
        {
            Monitor.PulseAll(_gate);
        }
    }

    /// <summary>
    ///     Waits for a post for at most <paramref name="budgetTicks" />. Returns true when one was recorded, so the caller does
    ///     not have to guess whether the wake was its own; the recorded post is left for the caller's <see cref="Take" />.
    /// </summary>
    /// <param name="budgetTicks">The longest to wait, in <see cref="Stopwatch" /> ticks.</param>
    /// <returns>True when a post was recorded, false when the budget ran out or the signal was closed.</returns>
    internal bool WaitOne(long budgetTicks)
    {
        long start = Stopwatch.GetTimestamp();
        lock (_gate)
        {
            if (Volatile.Read(ref _pending) != 0)
            {
                return true;
            }

            if (Volatile.Read(ref _closed) != 0)
            {
                return false;
            }

            Interlocked.Increment(ref _parked);
            try
            {
                while (Volatile.Read(ref _pending) == 0 && Volatile.Read(ref _closed) == 0)
                {
                    long remaining = budgetTicks - (Stopwatch.GetTimestamp() - start);
                    if (remaining <= 0)
                    {
                        return false;
                    }

                    long milliseconds = remaining * 1000 / Stopwatch.Frequency;
                    Monitor.Wait(_gate, TimeSpan.FromMilliseconds(milliseconds < 1 ? 1 : milliseconds));
                }

                return Volatile.Read(ref _pending) != 0;
            }
            finally
            {
                Interlocked.Decrement(ref _parked);
            }
        }
    }
}
