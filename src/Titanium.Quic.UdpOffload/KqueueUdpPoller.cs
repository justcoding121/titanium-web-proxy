using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Titanium.Quic.UdpOffload;

/// <summary>
///     A reader parked on a socket's kqueue slot. Called on the shard thread when the descriptor reported readable; the
///     implementation drains the socket there and either publishes its result or parks again for the next report.
/// </summary>
internal interface IKqueueWaiter
{
    /// <summary>
    ///     The descriptor reported readable. Runs on the shard thread. Returns true when the callback left datagrams
    ///     buffered for another parked reader, so the shard serves the next waiter without waiting for another report.
    /// </summary>
    bool OnReadable();

    /// <summary>
    ///     No report will come: the registration is going away (its socket is closing) or the shard stopped. A parked
    ///     reader is told rather than left waiting for an event that cannot arrive.
    /// </summary>
    void OnShardClosed();

    /// <summary>
    ///     A previous report on this descriptor could not be delivered: the reader's own callback threw, so the
    ///     registration was retired and its filter removed. This is never a benign close — the socket may still be open —
    ///     so the reader must fail rather than treat it as disposal, or a dead reader becomes an invisible hang.
    /// </summary>
    void OnShardFaulted(Exception error);
}

/// <summary>
///     One socket's slot on a <see cref="KqueueUdpPoller" /> shard. The read filter is added <b>once</b> and is <b>level
///     triggered</b>. A steady run of receives issues no <c>kevent</c> change: while a waiter is parked the filter stays
///     enabled, so a datagram that arrives between a drain and the next park still reports. When a report lands with nobody
///     parked the filter is disabled, which keeps a level-triggered ready socket from waking every wait while no reader is
///     there; the next park re-enables it and the still-queued datagram reports at once.
/// </summary>
internal sealed class KqueueUdpRegistration : IDisposable
{
    private readonly Lock _gate = new();

    // Readers waiting for a report, in the order they parked. A QUIC socket overlaps a few reads, so a registration may
    // hold more than one; each report goes to the reader that has waited longest.
    private readonly Queue<IKqueueWaiter> _waiters = new();

    // The waiter taken off the queue and being served right now. A retirement caused by that very callback has to fail it
    // too: it has already left the queue, so it would otherwise be the one reader a fault never reaches.
    private IKqueueWaiter? _inFlight;

    private int _registered;

    // 1 while the read filter is enabled. It starts enabled after EV_ADD and is disabled only when a report lands with no
    // parked waiter, so a level-triggered ready socket cannot spin the shard until a reader parks again.
    private int _armed = 1;

    // Set when a report arrived and no reader took it, which happens between the drain that emptied the socket and the
    // park that follows. It is what DatagramPending answers, so the connection loop does not need a poll(2) per receive.
    private int _pending;

    // The exception a retired registration carries. A retired registration is not a closed socket: the filter was removed
    // because a reader's callback threw, and the socket may still be open. Recording it lets a reader tell a shard fault
    // ("this connection is broken") apart from disposal ("the app closed me"), which is the difference between a failed
    // request and a hang nobody ever observes.
    private Exception? _fault;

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

    /// <summary>
    ///     The fault that retired this registration, or null. A non-null value means the filter was removed because a
    ///     reader's callback threw: the socket is not necessarily closed, so a reader must treat this as a connection fault.
    /// </summary>
    internal Exception? Fault => Volatile.Read(ref _fault);

    /// <summary>True when a report arrived that no reader has drained since.</summary>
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

    internal void MarkRegistered() => Volatile.Write(ref _registered, 1);

    /// <summary>
    ///     Parks <paramref name="waiter" /> for the next readable report. Returns false when a datagram already arrived and
    ///     no reader took it, which leaves the caller to drain at once instead of waiting for a report it would miss.
    /// </summary>
    internal bool TryPark(IKqueueWaiter waiter)
    {
        lock (_gate)
        {
            if (!QueueLocked(waiter))
            {
                return false;
            }

            // The count is raised under this same gate, in the same critical section as the enqueue, so the shard can never
            // dequeue and decrement before the increment lands. Raising it after releasing the gate let the shard take the
            // waiter first and drive the shard-wide parked count negative, which made the loop believe a reader was still
            // waiting when none was.
            if (Volatile.Read(ref _armed) == 0)
            {
                // The filter was disabled when a report found no reader. Re-enable it under the same gate that records the
                // park so an earlier disable cannot land after this enable and leave the parked reader asleep.
                Volatile.Write(ref _armed, 1);
                Shard.EnableRead(Descriptor);
            }

            Shard.NoteParked();
            return true;
        }
    }

    /// <summary>
    ///     Admits <paramref name="waiter" /> to the queue without raising the shard-wide parked count. The caller must hold
    ///     nothing and must raise the count itself; <see cref="TryPark" /> is the only product caller and does both inside
    ///     one gate. It is exposed so a test can compose the pre-fix ordering (queue, release, then count) and show that it
    ///     diverges, without any behaviour switch in a shipping process.
    /// </summary>
    internal bool QueueForTest(IKqueueWaiter waiter)
    {
        lock (_gate)
        {
            return QueueLocked(waiter);
        }
    }

    // The admission half of TryPark. The caller holds _gate.
    private bool QueueLocked(IKqueueWaiter waiter)
    {
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _registered) == 0)
        {
            return false;
        }

        if (Volatile.Read(ref _pending) != 0)
        {
            // The bytes are already here. The caller drains at once rather than waiting for a report, and the drain clears
            // the flag when it finds the socket empty. The flag is deliberately not cleared here: the datagram that set it
            // is still queued, and clearing it would let DatagramPending answer "none" for a socket that has one.
            return false;
        }

        _waiters.Enqueue(waiter);
        return true;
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
                foreach (IKqueueWaiter candidate in held.Where(c => !ReferenceEquals(c, waiter)))
                {
                    _waiters.Enqueue(candidate);
                }

                removed = true;
            }
        }

        if (removed)
        {
            Shard.NoteUnparked();
        }
    }

    /// <summary>Clears the flag once a drain has taken every datagram the socket held, or found none.</summary>
    internal void ClearPending() => Volatile.Write(ref _pending, 0);

    /// <summary>
    ///     Called on the shard thread for a readable report. Hands it to the reader that has waited longest, or records it
    ///     for the next park when nobody is waiting.
    /// </summary>
    internal void Deliver()
    {
        while (true)
        {
            IKqueueWaiter? waiter;
            lock (_gate)
            {
                if (_waiters.Count == 0)
                {
                    Volatile.Write(ref _pending, 1);
                    if (Volatile.Read(ref _armed) != 0)
                    {
                        // Nobody is reading. Leave a level-triggered filter armed and the next wait returns the same ready
                        // descriptor forever, spending a core in kevent. Disable it here, under the same gate that re-arms
                        // on park, and the queued datagram is reported when a reader parks again.
                        Volatile.Write(ref _armed, 0);
                        Shard.DisableRead(Descriptor);
                    }

                    return;
                }

                waiter = _waiters.Dequeue();

                // Recorded while it is being served, so a retirement caused by this very callback can fail it too. The waiter
                // that threw has already left the queue, and without this it would be the one reader a fault never reaches.
                // It is deliberately not cleared on the way out: the unwinding path is exactly the one that needs it, and
                // Retire clears it once it has failed the reader.
                _inFlight = waiter;
            }

            Shard.NoteUnparked();
            bool more = waiter.OnReadable();

            lock (_gate)
            {
                if (ReferenceEquals(_inFlight, waiter))
                {
                    _inFlight = null;
                }
            }

            if (!more)
            {
                return;
            }
        }
    }

    /// <summary>
    ///     Tells every parked reader that no report will come: the shard stopped, or the registration is going away. The
    ///     waiters are taken out first so a callback cannot park itself again.
    /// </summary>
    internal void NotifyClosed()
    {
        Volatile.Write(ref _registered, 0);
        // A closed socket has nothing to drain, so it must not report a datagram as waiting either.
        Volatile.Write(ref _pending, 0);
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

    /// <summary>
    ///     Retires this registration after a reader's callback threw. The filter is removed, every parked reader is failed
    ///     with <paramref name="error" />, and the pending flag is cleared.
    ///     <para>
    ///         Clearing the flag is what lets the connection's recovery timer fire. A retired socket keeps answering
    ///         <see cref="HasBuffered" /> true if the flag is left set — nothing drains a socket no shard watches — and both
    ///         loops gate their timeout on that answer, so a queued datagram would suppress the timeout that would have
    ///         noticed the dead reader.
    ///     </para>
    /// </summary>
    internal void Retire(Exception error)
    {
        Volatile.Write(ref _fault, error);
        Volatile.Write(ref _registered, 0);
        // No shard will report this descriptor again, so nothing would ever drain the queued datagram and clear the flag.
        Volatile.Write(ref _pending, 0);

        IKqueueWaiter? inFlight;
        IKqueueWaiter[] parked;
        lock (_gate)
        {
            // The reader whose callback caused this retirement has already left the queue, so it is failed from here too —
            // otherwise the one reader that actually saw the fault would be the one reader never told about it. Its parked
            // count was already released by Deliver, so only the queued readers are released here.
            inFlight = _inFlight;
            _inFlight = null;
            parked = [.. _waiters];
            _waiters.Clear();
        }

        inFlight?.OnShardFaulted(error);

        foreach (IKqueueWaiter waiter in parked)
        {
            Shard.NoteUnparked();
            waiter.OnShardFaulted(error);
        }
    }

    /// <summary>Removes the filter from the shard and releases the readers, if any.</summary>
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
    ///         triggered, and a steady receive issues no change at all. When a report lands with nobody parked its filter
    ///         is disabled and re-enabled on the next park, so a ready socket with no reader cannot spin the shard's wait.
///     </para>
///     <para>
///         The thread waits on the queue only while a reader is parked. With nobody parked, a level-triggered filter on a
///         socket that still holds bytes stays ready, so a wait would return at once for a socket nobody is reading and the
///         shard would spin a core; the monitor is used instead, and a park pulses it. Nothing is lost by that: a report
///         that finds no parked waiter disables the filter, and the next park re-enables it, so a datagram that arrived
///         in between is still queued and the wait that follows reports it at once.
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
    ///     Longest the idle pass blocks on the queue. With nobody reading, the wait still wakes the moment a socket
    ///     becomes readable, so a datagram is recorded at once; the timeout only bounds how long an idle shard sleeps
    ///     before re-checking, instead of waking two hundred times a second.
    /// </summary>
    private const int IdleWaitMilliseconds = 250;

    /// <summary>Longest one queue wait blocks, so a stop is observed even if a wake is missed.</summary>
    private const int WaitMilliseconds = 200;

    private readonly IKqueueHook _hook;

    private readonly object _gate = new();

    // The monitor the shard thread waits on when no reader is parked, kept separate from _gate so the park path never
    // nests a registration's gate inside the shard's gate.
    private readonly object _idle = new();

    private readonly Dictionary<int, KqueueUdpRegistration> _registrations = [];

    private readonly MacKevent[] _events = new MacKevent[EventsPerShard];

    private readonly Thread _thread;

    private int _queue;

    private int _parked;

    private int _stopped;

    private int _disposed;

    private int _waits;

    private int _changes;

    private int _faults;

    private readonly bool _started;

    internal KqueueUdpPoller(IKqueueHook hook, int index)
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

    /// <summary>
    ///     Faults this shard has survived: a wait that threw, or a reader callback that threw. Test hook. A nonzero count
    ///     is a shard that kept serving after a fault instead of taking the process down or closing its queue.
    /// </summary>
    internal int Faults => Volatile.Read(ref _faults);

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
            // property the read wait depends on; a one-shot or edge-triggered filter loses a datagram that arrives between
            // a drain and the next park.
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

    /// <summary>Enables the read filter for a registration that just gained a parked waiter.</summary>
    internal void EnableRead(int descriptor) => SetReadEnabled(descriptor, true);

    /// <summary>Disables the read filter for a registration whose report found no parked waiter.</summary>
    internal void DisableRead(int descriptor) => SetReadEnabled(descriptor, false);

    private void SetReadEnabled(int descriptor, bool enabled)
    {
        if (_queue < 0)
        {
            return;
        }

        var change = new MacKevent
        {
            Ident = (nuint)descriptor,
            Filter = FilterRead,
            Flags = enabled ? FlagEnable : FlagDisable,
            UserData = descriptor,
        };

        _ = Change(ref change);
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
        // The caller raises this under its own registration gate, so it must not take this shard's _gate here: that would
        // nest the two locks. _idle is a leaf monitor — nothing is acquired while it is held except by the shard thread
        // re-entering its own loop — so the park path cannot deadlock against the dispatch path.
        if (Interlocked.Increment(ref _parked) == 1)
        {
            // The loop may be on the monitor. It must pick up the wait, because the filter is already armed.
            lock (_idle)
            {
                Monitor.Pulse(_idle);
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
        while (Volatile.Read(ref _stopped) == 0)
        {
            try
            {
                if (Volatile.Read(ref _parked) == 0)
                {
                    // Nobody is reading, so this pass blocks on the kernel queue with a long idle timeout: a datagram
                    // arriving on a watched socket wakes it immediately and is recorded, while an idle shard sleeps
                    // instead of polling five milliseconds at a time. A report that no reader drained leaves the
                    // level-triggered filter ready, so the monitor wait below holds the thread after one recorded pass
                    // rather than spinning on the same readiness.
                    int idleReady = Wait(IdleWaitMilliseconds);
                    _ = Dispatch(idleReady);
                    if (idleReady > 0)
                    {
                        lock (_idle)
                        {
                            if (Volatile.Read(ref _parked) == 0 && Volatile.Read(ref _stopped) == 0)
                            {
                                _ = Monitor.Wait(_idle, IdleWaitMilliseconds);
                            }
                        }
                    }

                    continue;
                }

                Interlocked.Increment(ref _waits);
                _ = Dispatch(Wait(WaitMilliseconds));
            }
            catch (Exception)
            {
                // The wait itself faulted, which is a report this shard did not deliver. It must not take the shard down and
                // it must not close the queue: every registration on this shard is an unrelated socket, and closing the
                // queue would silently stop UDP delivery for all of them for the life of the process. The fault is counted,
                // the thread backs off briefly so a persistently failing call cannot spin, and the loop tries again. A
                // stopped shard leaves through the condition at the top of the loop and closes its queue there.
                Interlocked.Increment(ref _faults);
                Backoff();
            }
        }

        CloseQueue();
    }

    // One queue wait. A negative return is a failed call, not an empty one: it is counted as a fault and backed off here so
    // a kernel that keeps refusing the call cannot spin this core with no signal that anything is wrong. A zero return is
    // the ordinary timeout and is not a fault.
    private int Wait(int timeoutMilliseconds)
    {
        int ready = _hook.Wait(_queue, _events, timeoutMilliseconds, out int error);
        if (ready >= 0)
        {
            return ready;
        }

        _ = error;
        Interlocked.Increment(ref _faults);
        Backoff();
        return 0;
    }

    // Hands every readable record to its registration. A record for a descriptor this shard no longer watches is skipped:
    // the socket was unregistered between the report and the dispatch. Returns the number of records dispatched.
    private int Dispatch(int ready)
    {
        if (ready <= 0)
        {
            return 0;
        }

        int dispatched = 0;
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

            if (registration is null)
            {
                continue;
            }

            dispatched++;
            try
            {
                registration.Deliver();
            }
            catch (Exception error)
            {
                // A reader's callback faulted while draining on this thread. The exception belongs to that one connection
                // and this shard must survive it: the registration is retired and every other socket on the shard keeps
                // being served. The fault is carried onto the registration so its reader fails loudly rather than reading a
                // removed filter as its own disposal — that mistake is what turned a dead reader into a silent hang.
                Interlocked.Increment(ref _faults);
                RetireFaulted(registration, error);
            }
        }

        return dispatched;
    }

    // Removes one registration whose callback threw, without touching its siblings. The fault is carried onto the
    // registration so its reader can fail loudly instead of interpreting a removed filter as its own disposal.
    private void RetireFaulted(KqueueUdpRegistration registration, Exception error)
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
        registration.Retire(error);
    }

    // A short pause after a faulted wait: long enough that a call failing every pass cannot spin a core, short enough that
    // a one-off interruption costs one scheduler quantum.
    private void Backoff()
    {
        int faults = Volatile.Read(ref _faults);
        int milliseconds;
        if (faults >= 32)
        {
            milliseconds = 50;
        }
        else if (faults >= 8)
        {
            milliseconds = 10;
        }
        else
        {
            milliseconds = 1;
        }

        Thread.Sleep(milliseconds);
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
        // The loop waits on _idle when no reader is parked, so that is the monitor a stop has to wake. _gate is pulsed as
        // well for a thread inside the dispatch section, which is the only other place it can be parked.
        lock (_idle)
        {
            Monitor.PulseAll(_idle);
        }

        lock (_gate)
        {
            Monitor.PulseAll(_gate);
        }

        Wake();

        if (_started && _thread.IsAlive && _thread != Thread.CurrentThread
            && !_thread.Join(TimeSpan.FromSeconds(5)))
        {
            // A queue that never returned from a wait keeps its descriptor, and the thread is a background thread, so
            // it cannot hold the process open.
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

    private KqueuePollerSet(IKqueueHook hook, int shardCount)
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
    internal static KqueuePollerSet? Install(IKqueueHook? hook = null, int shardCount = 0)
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
    ///     uses half its logical count: an SMT sibling pair shares one core's caches, so two shards there would put both on
    ///     the same silicon.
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
