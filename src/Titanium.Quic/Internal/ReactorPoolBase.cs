using System;
using System.Collections.Concurrent;
using System.Threading;

namespace Titanium.Quic;

/// <summary>
/// Shared machinery for a small fixed pool of reactor threads. A sustained drain hands its work to this pool instead
/// of starting a dedicated thread per connection, so the thread count stays bounded no matter how many connections
/// are draining at once.
/// </summary>
/// <typeparam name="TItem">The work item type drained by the pool.</typeparam>
internal abstract class ReactorPoolBase<TItem>
    where TItem : class
{
    // Lock-free handoff: a producer enqueues and a reactor thread dequeues. The queue stays bounded by the number of
    // items that have a drain pending.
    private readonly ConcurrentQueue<TItem> _pending = new();

    // The reactor parks on this monitor instead of spinning on a SemaphoreSlim. A SemaphoreSlim.Wait spins before it
    // blocks, which showed up as sched_yield on the drain path; Monitor.Wait blocks without spinning.
    private readonly object _gate = new();

    private readonly string _threadName;

    // Items in _pending not yet dequeued, threads parked in Monitor.Wait, and threads already pulsed for an item.
    // A wake is only issued when a parked thread has no token yet, so a burst of enqueues coalesces into at most one
    // pulse per parked reactor instead of one per item.
    private int _pendingCount;

    private int _waiters;

    private int _wakeTokens;

    private int _started;

    // Shutdown seam for the reactor loop. Normal operation never sets it; it gives the loop a real exit condition.
    private volatile bool _stopped;

    protected ReactorPoolBase(string threadName)
        : this(threadName, Math.Clamp(Environment.ProcessorCount, 2, 8))
    {
    }

    protected ReactorPoolBase(string threadName, int threadCount)
    {
        _threadName = threadName;
        ThreadCount = Math.Max(1, threadCount);
    }

    /// <summary>The fixed number of reactor threads in the shared pool.</summary>
    internal int ThreadCount { get; }

    /// <summary>Reactor threads currently parked waiting for work.</summary>
    internal int ParkedCount => Volatile.Read(ref _waiters);

    internal void EnqueueItem(TItem item)
    {
        EnsureStarted();
        lock (_gate)
        {
            _pending.Enqueue(item);
            _pendingCount++;
            if (_waiters > _wakeTokens)
            {
                _wakeTokens++;
                Monitor.Pulse(_gate);
            }
        }
    }

    /// <summary>Stops the reactor threads. Normal operation never calls this; it is the loop's shutdown seam.</summary>
    protected void Stop()
    {
        _stopped = true;
        lock (_gate)
        {
            Monitor.PulseAll(_gate);
        }
    }

    protected abstract void Process(TItem item);

    private void EnsureStarted()
    {
        if (Interlocked.CompareExchange(ref _started, 1, 0) != 0)
        {
            return;
        }

        for (int i = 0; i < ThreadCount; i++)
        {
            var thread = new Thread(Loop)
            {
                IsBackground = true,
                Name = _threadName,
            };
            thread.Start();
        }
    }

    private void Loop()
    {
        while (!_stopped)
        {
            TItem? item = null;
            lock (_gate)
            {
                while (_pendingCount == 0 && !_stopped)
                {
                    _waiters++;
                    try
                    {
                        Monitor.Wait(_gate);
                    }
                    finally
                    {
                        _waiters--;
                    }
                }

                if (_stopped)
                {
                    break;
                }

                if (_pending.TryDequeue(out item))
                {
                    _pendingCount--;
                    if (_wakeTokens > 0)
                    {
                        _wakeTokens--;
                    }
                }
            }

            if (item != null)
            {
                Process(item);
            }
        }
    }
}
