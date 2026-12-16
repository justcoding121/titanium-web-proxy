using System;
using System.Collections.Generic;
using System.Threading;

namespace Titanium.Quic.UdpOffload;

/// <summary>
///     A reader parked on a socket's kqueue slot. Called on the shard thread when the descriptor reported readable; the
///     implementation drains the socket there and either publishes its result or parks again for the next report.
/// </summary>
internal interface IKqueueWaiter
{
    /// <summary>The descriptor reported readable. Runs on the shard thread.</summary>
    void OnReadable();

    /// <summary>
    ///     No report will come: the registration is going away (its socket is closing) or the shard stopped. A parked
    ///     reader is told rather than left waiting for an event that cannot arrive.
    /// </summary>
    void OnShardClosed();
}

/// <summary>
///     One socket's slot on a <see cref="KqueueUdpPoller" /> shard. The read filter is added once and is level triggered,
///     so the steady state issues no <c>kevent</c> change and a datagram that arrives between a drain and the next park is
///     still reported.
/// </summary>
internal sealed class KqueueUdpRegistration : IDisposable
{
    private readonly object _gate = new();

    // Readers waiting for a report, in the order they parked. A QUIC socket overlaps a few reads, so a registration may
    // hold more than one; each report goes to the reader that has waited longest.
    private readonly Queue<IKqueueWaiter> _waiters = new();

    private int _registered;

    // Set when the descriptor reported readable and no drain has taken the bytes since. This is what
    // UdpSocketTransport.DatagramPending answers on Darwin, in place of a poll(2) per receive.
    private int _pending;

    // 1 while the kernel is reporting this descriptor. A level-triggered filter stays ready while the socket holds bytes,
    // so a socket whose datagram arrives with nobody reading it would make every later wait return at once for nobody.
    // The filter is masked for exactly that transition and re-armed when a reader parks, so a socket with a posted
    // receive never pays a change.
    private int _armed;

    private int _disposed;

    internal KqueueUdpRegistration(KqueueUdpPoller shard, int descriptor)
    {
        Shard = shard;
        Descriptor = descriptor;
    }

    internal KqueueUdpPoller Shard { get; }

    internal int Descriptor { get; }

    /// <summary>True while the filter is registered on the shard.</summary>
    internal bool IsRegistered => Volatile.Read(ref _registered) != 0;

    /// <summary>True while the kernel reports this descriptor. False once it was masked for having no reader.</summary>
    internal bool IsArmed => Volatile.Read(ref _armed) != 0;

    /// <summary>True when the descriptor reported readable and no drain has taken the bytes since.</summary>
    internal bool HasBuffered => Volatile.Read(ref _pending) != 0;

    /// <summary>The reader that has waited longest, or null.</summary>
    internal IKqueueWaiter? ParkedWaiter
    {
        get
        {
            lock (_gate)
            {
                return _waiters.Count == 0 ? null : _waiters.Peek();
            }
        }
    }

    /// <summary>Readers parked for this descriptor. Test hook.</summary>
    internal int ParkedWaiters
    {
        get
        {
            lock (_gate)
            {
                return _waiters.Count;
            }
        }
    }

    internal void MarkRegistered()
    {
        Volatile.Write(ref _registered, 1);
        Volatile.Write(ref _armed, 1);
    }

    /// <summary>
    ///     Parks <paramref name="waiter" /> for the next readable report. Returns false when a datagram is already waiting,
    ///     which leaves the caller to drain at once instead of waiting for an event that was delivered before the park.
    /// </summary>
    internal bool TryPark(IKqueueWaiter waiter)
    {
        bool arm = false;
        bool parked = false;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _registered) == 0)
            {
                return false;
            }

            if (Volatile.Read(ref _armed) == 0)
            {
                // A datagram arrived while nothing was reading and masked the filter. Re-arming reports it, because the
                // filter is level triggered: the socket still holds the bytes.
                Volatile.Write(ref _armed, 1);
                arm = true;
            }

            if (Volatile.Read(ref _pending) != 0)
            {
                Volatile.Write(ref _pending, 0);
            }
            else
            {
                _waiters.Enqueue(waiter);
                parked = true;
            }
        }

        if (arm)
        {
            Shard.SetArmed(this, armed: true);
        }

        if (parked)
        {
            Shard.NoteParked();
        }

        return parked;
    }

    /// <summary>Takes a parked waiter back, completing nothing. Safe when that waiter is not parked.</summary>
    internal void Unpark(IKqueueWaiter waiter)
    {
        bool removed = false;
        lock (_gate)
        {
            if (_waiters.Count == 0)
            {
                return;
            }

            if (ReferenceEquals(_waiters.Peek(), waiter))
            {
                _ = _waiters.Dequeue();
                removed = true;
            }
            else if (_waiters.Contains(waiter))
            {
                // A later reader unparked first. Rebuild without it, which is a handful of entries at most.
                IKqueueWaiter[] held = [.. _waiters];
                _waiters.Clear();
                foreach (IKqueueWaiter candidate in held)
                {
                    if (!ReferenceEquals(candidate, waiter))
                    {
                        _waiters.Enqueue(candidate);
                    }
                }

                removed = true;
            }
        }

        if (removed)
        {
            Shard.NoteUnparked();
        }
    }

    /// <summary>Clears the pending flag once a drain has taken every datagram the socket held, or found none.</summary>
    internal void ClearPending() => Volatile.Write(ref _pending, 0);

    /// <summary>
    ///     Called on the shard thread for a readable report. Hands the report to the parked reader; with none parked it
    ///     records the datagram and masks the filter, so the shard is not woken for a socket nobody is reading.
    /// </summary>
    internal void Deliver()
    {
        IKqueueWaiter? waiter = null;
        bool disarm = false;
        lock (_gate)
        {
            if (_waiters.Count > 0)
            {
                waiter = _waiters.Dequeue();
            }
            else
            {
                Volatile.Write(ref _pending, 1);
                if (Volatile.Read(ref _armed) != 0)
                {
                    Volatile.Write(ref _armed, 0);
                    disarm = true;
                }
            }
        }

        if (disarm)
        {
            Shard.SetArmed(this, armed: false);
        }

        if (waiter is null)
        {
            return;
        }

        Shard.NoteUnparked();
        waiter.OnReadable();
    }

    /// <summary>
    ///     Tells a parked reader that no report will come: the shard stopped, or the registration is going away. The
    ///     waiter is taken out first so the callback cannot park itself again.
    /// </summary>
    internal void NotifyClosed()
    {
        Volatile.Write(ref _registered, 0);
        IKqueueWaiter[] waiters;
        lock (_gate)
        {
            waiters = [.. _waiters];
            _waiters.Clear();
        }

        foreach (IKqueueWaiter waiter in waiters)
        {
            Shard.NoteUnparked();
            waiter.OnShardClosed();
        }
    }

    /// <summary>Removes the filter from the shard and releases the waiter, if any.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Shard.Remove(this);
        NotifyClosed();
    }
}

/// <summary>
///     One shard of the shared Darwin read poller: a queue, one dedicated thread, and one reused
///     <see cref="EventsPerShard" />-entry event buffer (256 × 32 B = 8 KiB, allocated once per shard and reused by every
///     wait).
///     <para>
///         Every socket it watches is registered <b>once</b> with <c>EVFILT_READ | EV_ADD</c> and is <b>level</b>
///         triggered, and every wait is <c>kevent(nchanges = 0)</c>. A receive issues no change at all, and it no longer
///         calls <c>poll(2)</c>: the shard's own report is the pending flag.
///     </para>
///     <para>
///         The thread waits on a monitor while no reader is parked, so a socket that still holds bytes cannot spin the
///         shard. A park wakes the thread, and because the filter is armed the wait answers immediately when the datagram
///         is already queued.
///     </para>
/// </summary>
internal sealed class KqueueUdpPoller : IDisposable
{
    /// <summary>Shards a host runs: one per physical core, never more than eight.</summary>
    internal const int MaxShards = 8;

    /// <summary>Events one wait may return. 256 records of 32 bytes is the 8 KiB buffer this shard reuses.</summary>
    internal const int EventsPerShard = 256;

    /// <summary>Bytes one shard's event buffer occupies.</summary>
    internal const int EventBufferBytes = EventsPerShard * 32;

    /// <summary>The identity the wake event is registered under, which no descriptor can collide with.</summary>
    internal const int WakeIdent = 0x4B51;

    internal const short FilterRead = -1;

    internal const short FilterUser = -10;

    internal const ushort FlagAdd = 1;

    internal const ushort FlagDelete = 2;

    internal const ushort FlagEnable = 4;

    internal const ushort FlagDisable = 8;

    internal const ushort FlagClear = 0x0020;

    internal const uint NoteTrigger = 0x01000000;

    /// <summary><c>ENOENT</c>: a filter the kernel already removed. Deleting one is the desired end state.</summary>
    internal const int NoEntry = 2;

    /// <summary>
    ///     Longest a wait or a monitor wait blocks, so a stop is observed without a wake and a shard whose reader moved to
    ///     another shard re-checks the parked count.
    /// </summary>
    private const int WaitMilliseconds = 200;

    private readonly KqueueHook _hook;

    private readonly object _gate = new();

    private readonly Dictionary<int, KqueueUdpRegistration> _registrations = [];

    private readonly MacKevent[] _events = new MacKevent[EventsPerShard];

    private readonly Thread _thread;

    private int _queue = -1;

    private int _parked;

    private int _stopped;

    private int _disposed;

    private int _waits;

    private int _changes;

    private readonly bool _started;

    internal KqueueUdpPoller(KqueueHook hook, int index)
    {
        _hook = hook;
        Index = index;
        _thread = new Thread(Loop)
        {
            IsBackground = true,
            Name = "titanium-quic-kqueue-" + index.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };

        _queue = hook.Create(out _);
        if (_queue < 0)
        {
            // A host with no queue answers every registration with null, and the transport stays on the portable read.
            return;
        }

        if (!AddWake())
        {
            hook.Close(_queue);
            _queue = -1;
            return;
        }

        _started = true;
        _thread.Start();
    }

    internal int Index { get; }

    /// <summary>True when this shard has a queue and has not been stopped.</summary>
    internal bool IsRunning => _started && Volatile.Read(ref _stopped) == 0;

    /// <summary>The shard's queue descriptor, or -1.</summary>
    internal int QueueDescriptor => _queue;

    /// <summary>Waits this shard has issued. Test hook.</summary>
    internal int Waits => Volatile.Read(ref _waits);

    /// <summary>Changes this shard has issued since it was created. Test hook, for the steady-state cost.</summary>
    internal int Changes => Volatile.Read(ref _changes);

    /// <summary>Readers parked right now. Test hook.</summary>
    internal int Parked => Volatile.Read(ref _parked);

    /// <summary>Registrations this shard currently watches. Test hook, for the leak assertions.</summary>
    internal int RegistrationCount
    {
        get
        {
            lock (_gate)
            {
                return _registrations.Count;
            }
        }
    }

    /// <summary>True while the shard thread is alive.</summary>
    internal bool ThreadAlive => _thread.IsAlive;

    /// <summary>
    ///     Registers <paramref name="descriptor" /> for readable events, once, level triggered. Returns null when this
    ///     shard has no queue, which leaves the caller on the portable read.
    /// </summary>
    internal KqueueUdpRegistration? Register(int descriptor)
    {
        if (descriptor < 0 || !IsRunning)
        {
            return null;
        }

        var change = new MacKevent
        {
            Ident = (nuint)descriptor,
            Filter = FilterRead,
            // EV_ADD alone: no EV_CLEAR and no EV_ONESHOT, so the filter reports while the socket has bytes. That is the
            // property the read wait needs; a one-shot or edge-triggered filter loses a datagram that arrives between a
            // drain and the next park.
            Flags = FlagAdd,
            UserData = descriptor,
        };

        if (Change(ref change) != 0)
        {
            return null;
        }

        var registration = new KqueueUdpRegistration(this, descriptor);
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                RemoveFilter(descriptor);
                return null;
            }

            _registrations[descriptor] = registration;
        }

        registration.MarkRegistered();
        return registration;
    }

    /// <summary>Masks or re-arms one registration's read filter.</summary>
    internal void SetArmed(KqueueUdpRegistration registration, bool armed)
    {
        if (_queue < 0 || !registration.IsRegistered)
        {
            return;
        }

        var change = new MacKevent
        {
            Ident = (nuint)registration.Descriptor,
            Filter = FilterRead,
            Flags = armed ? FlagEnable : FlagDisable,
            UserData = registration.Descriptor,
        };
        _ = Change(ref change);
    }

    /// <summary>Removes a registration and deletes its filter. Idempotent.</summary>
    internal void Remove(KqueueUdpRegistration registration)
    {
        bool present;
        lock (_gate)
        {
            present = _registrations.TryGetValue(registration.Descriptor, out KqueueUdpRegistration? held)
                && ReferenceEquals(held, registration);
            if (present)
            {
                _registrations.Remove(registration.Descriptor);
            }
        }

        if (!present)
        {
            return;
        }

        RemoveFilter(registration.Descriptor);
    }

    private void RemoveFilter(int descriptor)
    {
        if (_queue < 0)
        {
            return;
        }

        var change = new MacKevent
        {
            Ident = (nuint)descriptor,
            Filter = FilterRead,
            Flags = FlagDelete,
            UserData = descriptor,
        };

        // ENOENT means the filter was already gone, which is the end state this call wants; EBADF means the descriptor
        // was closed first. Either way no filter is left behind.
        _ = Change(ref change);
    }

    /// <summary>Signals the shard's wake event, so a stop is observed without waiting out the deadline.</summary>
    internal void Wake()
    {
        if (_queue < 0)
        {
            return;
        }

        var change = new MacKevent
        {
            Ident = (nuint)WakeIdent,
            Filter = FilterUser,
            FilterFlags = NoteTrigger,
        };
        _ = Change(ref change);
    }

    /// <summary>Counts a parked reader so the loop waits on the queue instead of the monitor.</summary>
    internal void NoteParked()
    {
        if (Interlocked.Increment(ref _parked) == 1)
        {
            // The loop may be on the monitor. It must pick up the wait, because the filter is already armed.
            lock (_gate)
            {
                Monitor.Pulse(_gate);
            }
        }
    }

    /// <summary>Counts a reader that is no longer parked.</summary>
    internal void NoteUnparked() => Interlocked.Decrement(ref _parked);

    private int Change(ref MacKevent change)
    {
        Interlocked.Increment(ref _changes);
        return _hook.Change(_queue, ref change, out _);
    }

    private bool AddWake()
    {
        var change = new MacKevent
        {
            Ident = (nuint)WakeIdent,
            Filter = FilterUser,
            Flags = (ushort)(FlagAdd | FlagClear),
            UserData = WakeIdent,
        };
        return Change(ref change) == 0;
    }

    private void Loop()
    {
        try
        {
            while (Volatile.Read(ref _stopped) == 0)
            {
                if (Volatile.Read(ref _parked) == 0)
                {
                    // No reader is parked anywhere on this shard, so a wait could only return for a socket nobody reads.
                    // A park pulses this monitor first, and the armed filter answers the wait immediately when the
                    // datagram is already queued.
                    lock (_gate)
                    {
                        if (Volatile.Read(ref _parked) == 0 && Volatile.Read(ref _stopped) == 0)
                        {
                            _ = Monitor.Wait(_gate, WaitMilliseconds);
                        }
                    }

                    continue;
                }

                Interlocked.Increment(ref _waits);
                int ready = _hook.Wait(_queue, _events, WaitMilliseconds, out _);
                if (ready <= 0)
                {
                    continue;
                }

                int count = ready < _events.Length ? ready : _events.Length;
                for (int i = 0; i < count; i++)
                {
                    ref MacKevent record = ref _events[i];
                    if (record.Filter != FilterRead)
                    {
                        continue;
                    }

                    int descriptor = record.Ident <= int.MaxValue ? (int)record.Ident : -1;
                    KqueueUdpRegistration? registration;
                    lock (_gate)
                    {
                        _registrations.TryGetValue(descriptor, out registration);
                    }

                    registration?.Deliver();
                }
            }
        }
        catch (Exception)
        {
            // A shard must not take the process down. Its registrations stop being served, and the stop path below still
            // closes the queue so the descriptor is not leaked.
        }

        CloseQueue();
    }

    private void CloseQueue()
    {
        KqueueUdpRegistration[] registrations;
        lock (_gate)
        {
            // Closing the queue drops every filter registered on it, so no filter needs an explicit delete here.
            registrations = [.. _registrations.Values];
            _registrations.Clear();
        }

        int queue = _queue;
        _queue = -1;
        if (queue >= 0)
        {
            _hook.Close(queue);
        }

        // A parked reader is told rather than left waiting on a queue that is gone.
        foreach (KqueueUdpRegistration registration in registrations)
        {
            registration.NotifyClosed();
        }
    }

    /// <summary>Stops the thread, closes the queue, and joins it. Idempotent.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Volatile.Write(ref _stopped, 1);
        lock (_gate)
        {
            Monitor.PulseAll(_gate);
        }

        Wake();

        if (_started && _thread.IsAlive && _thread != Thread.CurrentThread)
        {
            if (!_thread.Join(TimeSpan.FromSeconds(5)))
            {
                // A queue that never returned from a wait keeps its descriptor, and the thread is a background thread, so
                // it cannot hold the process open.
            }
        }
    }
}

/// <summary>
///     The process-wide set of poller shards. A host creates it once from the physical core count clamped to
///     <see cref="KqueueUdpPoller.MaxShards" />, and every UDP socket is hashed onto one shard, so the thread count is
///     bounded by the shard count and not by the number of sockets.
/// </summary>
internal sealed class KqueuePollerSet : IDisposable
{
    private static KqueuePollerSet? _shared;

    private readonly KqueueUdpPoller[] _shards;

    private KqueuePollerSet(KqueueHook hook, int shardCount)
    {
        _shards = new KqueueUdpPoller[shardCount];
        for (int i = 0; i < shardCount; i++)
        {
            _shards[i] = new KqueueUdpPoller(hook, i);
        }
    }

    /// <summary>The set this process uses, or null when this host has none.</summary>
    internal static KqueuePollerSet? Current => Volatile.Read(ref _shared);

    /// <summary>
    ///     Installs the shared set, or returns the one already installed. Only a Darwin host creates a set unless a
    ///     <paramref name="hook" /> stands in for the kernel, which is how the poller is exercised elsewhere.
    /// </summary>
    internal static KqueuePollerSet? Install(KqueueHook? hook = null, int shardCount = 0)
    {
        KqueuePollerSet? existing = Volatile.Read(ref _shared);
        if (existing is not null)
        {
            return existing;
        }

        if (hook is null)
        {
            if (!OperatingSystem.IsMacOS())
            {
                return null;
            }

            hook = MacNativeKqueueHook.Instance;
        }

        var created = new KqueuePollerSet(hook, shardCount > 0 ? shardCount : RecommendedShardCount());
        KqueuePollerSet? raced = Interlocked.CompareExchange(ref _shared, created, null);
        if (raced is not null)
        {
            created.Dispose();
            return raced;
        }

        return created;
    }

    /// <summary>Removes the shared set and stops every shard.</summary>
    internal static void Reset()
    {
        KqueuePollerSet? held = Interlocked.Exchange(ref _shared, null);
        held?.Dispose();
    }

    /// <summary>One shard per physical core, clamped to <see cref="KqueueUdpPoller.MaxShards" />.</summary>
    internal static int RecommendedShardCount() =>
        ShardCountFor(Environment.ProcessorCount, MacNativeKqueueHook.PhysicalCoreCount());

    /// <summary>
    ///     Shard count for a host, from its logical and physical core counts. A host that cannot report a physical count
    ///     uses half its logical count: an SMT sibling pair shares one core's caches, so two shards there would put both
    ///     on the same silicon.
    /// </summary>
    internal static int ShardCountFor(int logical, int physical)
    {
        int cores = physical > 0 ? physical : Math.Max(1, logical / 2);
        return Math.Clamp(cores, 1, KqueueUdpPoller.MaxShards);
    }

    /// <summary>Shards in this set.</summary>
    internal int ShardCount => _shards.Length;

    /// <summary>Total registrations across every shard. Test hook, for the leak assertions.</summary>
    internal int LiveRegistrations
    {
        get
        {
            int total = 0;
            foreach (KqueueUdpPoller shard in _shards)
            {
                total += shard.RegistrationCount;
            }

            return total;
        }
    }

    /// <summary>Shards whose thread is still alive. Test hook.</summary>
    internal int RunningShards
    {
        get
        {
            int running = 0;
            foreach (KqueueUdpPoller shard in _shards)
            {
                if (shard.ThreadAlive)
                {
                    running++;
                }
            }

            return running;
        }
    }

    /// <summary>Total changes across every shard. Test hook, for the steady-state cost.</summary>
    internal int TotalChanges
    {
        get
        {
            int total = 0;
            foreach (KqueueUdpPoller shard in _shards)
            {
                total += shard.Changes;
            }

            return total;
        }
    }

    /// <summary>The shard a descriptor is hashed onto.</summary>
    internal KqueueUdpPoller ShardFor(int descriptor) =>
        _shards[(int)((uint)descriptor % (uint)_shards.Length)];

    /// <summary>Registers a descriptor on its shard, or returns null when this set cannot serve it.</summary>
    internal KqueueUdpRegistration? Register(int descriptor) => ShardFor(descriptor).Register(descriptor);

    /// <summary>Registers a descriptor on a named shard, for a test that needs two sockets on one thread.</summary>
    internal KqueueUdpRegistration? RegisterOn(int shard, int descriptor) => _shards[shard % _shards.Length].Register(descriptor);

    public void Dispose()
    {
        foreach (KqueueUdpPoller shard in _shards)
        {
            shard.Dispose();
        }
    }
}
