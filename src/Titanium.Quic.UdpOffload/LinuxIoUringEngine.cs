using System;
using System.Collections.Concurrent;
using System.IO;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

namespace Titanium.Quic.UdpOffload;

/// <summary>
/// Sharded single-issuer <c>io_uring</c> reactors for Linux TCP.
/// The first successful start keeps its shard and buffer counts.
/// </summary>
internal static class LinuxIoUringEngine
{
    private const string IoUringStreamName = "LinuxIoUringStream";

    private static readonly System.Threading.Lock StartGate = new();

    private static Shard?[]? _shards;

    private static int _ready;

    private static bool _startOk;

    internal static bool IsSelected => LinuxIoUringProbe.TcpReady && EnsureStarted();

    internal static int ActiveShards => _shards?.Length ?? 0;

    internal static bool TryRegister(Socket socket, out Registration? registration, int shards = 0, int buffers = 0)
    {
        registration = null;
        if (!EnsureStarted(shards, buffers) || _shards == null)
        {
            return false;
        }

        if (!TryLease(socket, out int descriptor, out SafeSocketHandle? handle) || handle == null)
        {
            return false;
        }

        Shard? shard = _shards[(uint)descriptor % (uint)_shards.Length];
        if (shard == null || !shard.Adopt(descriptor, handle, out registration))
        {
            handle.DangerousRelease();
            registration = null;
            return false;
        }

        return true;
    }

    internal static Shard? StartPrivate(int buffers, int bufferBytes)
    {
        if (LinuxIoUringProbe.IsEnvDisabled() || !LinuxIoUringProbe.TryProbeTcp())
        {
            return null;
        }

        var shard = new Shard(0, buffers, bufferBytes, privateRing: true);
        if (!shard.Start())
        {
            shard.Dispose();
            return null;
        }

        return shard;
    }

    internal static bool EnsureStarted(int shards = 0, int buffers = 0)
    {
        if (Volatile.Read(ref _ready) == 1)
        {
            return _startOk;
        }

        lock (StartGate)
        {
            if (_ready == 1)
            {
                return _startOk;
            }

            shards = ResolveCount(shards, 1, 16, "TITANIUM_IO_URING_SHARDS", DefaultShardCount(Environment.ProcessorCount));
            buffers = ResolveCount(buffers, 8, 4096, "TITANIUM_IO_URING_BUFFERS", 256);

            var created = new Shard[shards];
            bool ok = true;
            for (int i = 0; i < shards; i++)
            {
                created[i] = new Shard(i, buffers, 16 * 1024, privateRing: false);
                if (!created[i].Start())
                {
                    ok = false;
                }
            }

            if (!ok)
            {
                for (int i = 0; i < shards; i++)
                {
                    created[i].Dispose();
                }

                _startOk = false;
            }
            else
            {
                _shards = created;
                _startOk = true;
            }

            Volatile.Write(ref _ready, 1);
            return _startOk;
        }
    }

    /// <summary>
    ///     Default shard count. Ceiling of (2*n+2)/3, clamped to 2..8:
    ///     4 processors → 4, 8 → 6, 12 or more → 8.
    /// </summary>
    internal static int DefaultShardCount(int processorCount) =>
        Math.Clamp((processorCount * 2 + 4) / 3, 2, 8);

    private static int ResolveCount(int configured, int minimum, int maximum, string variable, int fallback)
    {
        if (configured >= minimum && configured <= maximum)
        {
            return configured;
        }

        if (configured <= 0
            && int.TryParse(Environment.GetEnvironmentVariable(variable), out int parsed)
            && parsed >= minimum
            && parsed <= maximum)
        {
            return parsed;
        }

        return fallback;
    }

    private static bool TryLease(Socket socket, out int descriptor, out SafeSocketHandle? handle)
    {
        descriptor = -1;
        handle = null;
        try
        {
            handle = socket.SafeHandle;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }

        bool added = false;
        try
        {
            handle.DangerousAddRef(ref added);
            if (!added)
            {
                handle = null;
                return false;
            }

            // The descriptor is the socket handle. AddRef above keeps it alive for the ring lease.
            long raw = socket.Handle.ToInt64();
            if (raw <= 0 || raw > int.MaxValue)
            {
                handle.DangerousRelease();
                handle = null;
                return false;
            }

            descriptor = (int)raw;
            return true;
        }
        catch (ObjectDisposedException)
        {
            if (added && handle != null)
            {
                handle.DangerousRelease();
            }

            handle = null;
            return false;
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Vulnerability", "S6640:Unsafe code blocks should not be used", Justification = "The shard posts io_uring SQEs into a kernel-shared ring. Offsets stay inside that ring.")]
    internal sealed unsafe class Shard : IDisposable // NOSONAR S6640 -- SQEs stay inside the kernel-shared ring.
    {
        /// <summary>Linux <c>EALREADY</c>: the cancel target is still running in the kernel.</summary>
        private const int Ealready = 114;

        private const int SlotBytes = 16 * 1024;

        private const int SendSlots = 128;

        /// <summary>
        /// How long a receive the kernel refused with <c>-ENOBUFS</c> may stay parked before it fails.
        /// A returned buffer pokes the reactor and retries immediately; this covers the case where the
        /// buffers never come back at all, so a missed wake is bounded instead of being a hang.
        /// </summary>
        internal const int StarvedParkLimitMilliseconds = 30_000;

        /// <summary>
        /// How long a parked receive waits before the safety net retries its arm with no buffer returned in
        /// between. It matches <see cref="IoUringRing.IdleEnterTimeoutNanoseconds" />, so the retry rides an
        /// idle wake the reactor already takes instead of adding a poll.
        /// </summary>
        internal const int StarvedRetryMilliseconds = 100;

        /// <summary><c>user_data</c> keeps 24 bits of generation. Values outside 1..that range alias on the wire.</summary>
        private const int PackedGenerationMax = 0xFFFFFF;

        private readonly int _index;

        private readonly int _buffers;

        private readonly int _bufferBytes;

        private readonly bool _private;

        private readonly Registration?[] _slots = new Registration?[4096];

        private readonly int[] _generations = new int[4096];

        private readonly int[] _free = new int[4096];

        private readonly ConcurrentQueue<Registration> _arms = new();

        private readonly ConcurrentQueue<Ticket> _sends = new();

        private readonly ConcurrentQueue<Ticket> _again = new();

        private readonly ConcurrentQueue<ulong> _cancels = new();

        /// <summary>
        /// Reads whose multishot receive ended with <c>-ENOBUFS</c>. A durable set inspected on every
        /// reactor pass, never a one-shot latch: a latch can be cleared before the entry lands here, and the
        /// read is then parked with no wake source and no timer, which is the hang.
        /// <para>
        /// Invariant: every parked read has either a registered wake source (a returned provided buffer
        /// bumps <see cref="_bufferReturns" /> and pokes the reactor) or a bound on how long it can stay
        /// parked (<see cref="StarvedParkLimitMilliseconds" />, after which the read fails instead of
        /// waiting).
        /// </para>
        /// </summary>
        private readonly ConcurrentDictionary<Registration, StarvedPark> _starved = new();

        private readonly ConcurrentDictionary<int, Ticket> _live = new();

        private readonly System.Threading.Lock _table = new();

        private readonly System.Threading.Lock _slabGate = new();

        private readonly ManualResetEventSlim _loopReady = new(false);

        private readonly int[] _slabFree = new int[SendSlots];

        private Thread? _thread;

        private IoUringRing? _ring;

        private byte* _sendSlab;

        private int _freeCount;

        private int _nextTicket;

        private int _slabFreeCount;

        private int _asleep;

        private int _stop;

        private int _closed;

        private int _recycledForTests;

        private int _lastRecycledForTests = -1;

        private int _starvedExpiredForTests;

        private int _separateLive;

        /// <summary>Buffers that went back to the kernel ring. A bump is the wake source for a parked read.</summary>
        private long _bufferReturns;

        /// <summary>Test-only clock for the starvation deadline. Null reads <see cref="Environment.TickCount64" />.</summary>
        internal Func<long>? StarvedClockForTests;

        /// <summary>
        /// One <c>-ENOBUFS</c> park.
        /// <para>
        /// <see cref="Armed" /> is load-bearing: false means no receive is in the kernel, so the read is
        /// waiting on nothing and <see cref="DrainStarved" /> must post one. true means a receive is
        /// registered with the kernel, which is itself the wake source, so the entry is inert until that
        /// receive completes. Without it the safety net would re-post an arm every pass and spin.
        /// </para>
        /// <para>
        /// <see cref="StalledSince" /> measures how long the read has been stuck rather than parked: every
        /// returned provided buffer resets it, so a slow consumer never trips the deadline while a read that
        /// nothing ever revives does. <see cref="AttemptReturns" /> and <see cref="AttemptTick" /> throttle
        /// the retry so one recycle posts one arm.
        /// </para>
        /// </summary>
        private sealed class StarvedPark
        {
            internal StarvedPark(long stalledSince, long attemptReturns)
            {
                StalledSince = stalledSince;
                AttemptReturns = attemptReturns;
                AttemptTick = stalledSince;
            }

            internal long StalledSince { get; set; }

            internal long AttemptReturns { get; set; }

            internal long AttemptTick { get; set; }

            internal bool Armed { get; set; }
        }

        internal Shard(int index, int buffers, int bufferBytes, bool privateRing)
        {
            _index = index;
            _buffers = buffers;
            _bufferBytes = bufferBytes;
            _private = privateRing;
            for (int i = 0; i < _free.Length; i++)
            {
                _free[i] = i;
                _generations[i] = 1;
            }

            _freeCount = _free.Length;
            for (int i = 0; i < SendSlots; i++)
            {
                _slabFree[i] = i;
            }

            _slabFreeCount = SendSlots;
        }

        internal int BufferCount => _ring?.BufferCount ?? _buffers;

        internal bool Adopt(int descriptor, SafeSocketHandle handle, out Registration? registration)
        {
            registration = null;
            if (_ring == null || Volatile.Read(ref _stop) != 0)
            {
                return false;
            }

            lock (_table)
            {
                if (_freeCount == 0)
                {
                    return false;
                }

                int slot = _free[--_freeCount];
                int generation = UsableGeneration(_generations[slot]);
                _generations[slot] = generation;
                registration = new Registration(this, slot, generation, descriptor, handle, BufferCount);
                _slots[slot] = registration;
                return true;
            }
        }

        internal Registration? Register(Socket socket)
        {
            if (!LinuxIoUringEngine.TryLease(socket, out int descriptor, out SafeSocketHandle? handle) || handle == null)
            {
                return null;
            }

            if (!Adopt(descriptor, handle, out Registration? registration))
            {
                handle.DangerousRelease();
                return null;
            }

            return registration;
        }

        internal void RequestArm(Registration registration)
        {
            _arms.Enqueue(registration);
            Wake();
        }

        internal void RequestCancel(ulong target)
        {
            _cancels.Enqueue(target);
            Wake();
        }

        internal void Submit(Ticket ticket)
        {
            _sends.Enqueue(ticket);
            Wake();
        }

        internal byte* Buffer(ushort bid)
        {
            return _ring!.BufferAddress(bid);
        }

        internal void Recycle(ushort bid)
        {
            _ring?.Recycle(bid);
            // Every return is the wake source for a parked read. The one-shot latch that used to gate this
            // poke could already be cleared when the starved entry landed, so the read then parked with no
            // wake and no timer. The counter lets the safety net tell "nothing came back" from "one did".
            Interlocked.Increment(ref _bufferReturns);
            if (!_starved.IsEmpty)
            {
                Wake();
            }
        }

        internal bool Start()
        {
            _thread = new Thread(Run)
            {
                IsBackground = true,
                Name = _private ? "titanium-uring-private" : "titanium-uring-" + _index.ToString(System.Globalization.CultureInfo.InvariantCulture),
            };
            _thread.Start();
            _loopReady.Wait();
            return _ring != null;
        }

        internal bool TryAlloc(int length, out byte* data, out int slot, out bool separate)
        {
            data = null;
            slot = -1;
            separate = false;
            if (length <= SlotBytes && _sendSlab != null)
            {
                lock (_slabGate)
                {
                    if (_slabFreeCount > 0)
                    {
                        slot = _slabFree[--_slabFreeCount];
                        data = _sendSlab + (slot * SlotBytes);
                        return true;
                    }
                }
            }

            try
            {
                separate = true;
                data = (byte*)NativeMemory.Alloc((nuint)Math.Max(length, 1));
                Interlocked.Increment(ref _separateLive);
                return true;
            }
            catch (OutOfMemoryException)
            {
                return false;
            }
        }

        internal void FreeSend(byte* data, int slot, bool separate)
        {
            if (data == null)
            {
                return;
            }

            if (separate)
            {
                NativeMemory.Free(data);
                Interlocked.Decrement(ref _separateLive);
                return;
            }

            lock (_slabGate)
            {
                _slabFree[_slabFreeCount++] = slot;
            }
        }

        internal Ticket CreateTicket()
        {
            int id = Interlocked.Increment(ref _nextTicket);
            var ticket = new Ticket(id, this);
            _live[id] = ticket;
            return ticket;
        }

        internal void ReleaseTicket(Ticket ticket)
        {
            _live.TryRemove(ticket.Id, out _);
        }

        internal void Release(Registration registration)
        {
            _starved.TryRemove(registration, out _);
            lock (_table)
            {
                int slot = registration.Slot;
                if ((uint)slot < (uint)_slots.Length && ReferenceEquals(_slots[slot], registration))
                {
                    _slots[slot] = null;
                    _generations[slot] = NextGeneration(_generations[slot]);
                    _free[_freeCount++] = slot;
                }
            }
        }

        internal bool IsStopped => Volatile.Read(ref _stop) != 0;

        internal bool IsReactorThread => _thread == Thread.CurrentThread;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
            {
                return;
            }

            Volatile.Write(ref _stop, 1);
            WakeForStop();
            NotifyWaiters();
            if (_thread is not null && _thread != Thread.CurrentThread)
            {
                _thread.Join();
            }

            FinalizeDisposing();
            _loopReady.Dispose();
        }

        private void FinalizeDisposing()
        {
            var pending = new Registration[_slots.Length];
            int count = 0;
            lock (_table)
            {
                for (int i = 0; i < _slots.Length; i++)
                {
                    Registration? registration = _slots[i];
                    if (registration != null)
                    {
                        pending[count++] = registration;
                    }
                }
            }

            for (int i = 0; i < count; i++)
            {
                pending[i].FinishIfDisposing();
            }
        }

        private void NotifyWaiters()
        {
            lock (_table)
            {
                for (int i = 0; i < _slots.Length; i++)
                {
                    _slots[i]?.NotifyShardStopped();
                }
            }
        }

        private static int UsableGeneration(int generation)
        {
            if (generation <= 0 || generation > PackedGenerationMax)
            {
                return 1;
            }

            return generation;
        }

        private static int NextGeneration(int generation)
        {
            int next = unchecked(generation + 1);
            if (next <= 0 || next > PackedGenerationMax)
            {
                return 1;
            }

            return next;
        }

        private void Run()
        {
            try
            {
                _ring = IoUringRing.TryCreate(1024, _buffers, _bufferBytes, 1, out _);
                if (_ring != null)
                {
                    nuint bytes = (nuint)SendSlots * SlotBytes;
                    _sendSlab = (byte*)NativeMemory.AlignedAlloc(bytes, LinuxIoUringNative.Page);
                }
            }
            catch (OutOfMemoryException)
            {
                _ring?.Dispose();
                _ring = null;
            }
            finally
            {
                _loopReady.Set();
            }

            if (_ring == null)
            {
                return;
            }

            try
            {
                Loop();
            }
            finally
            {
                FailAll();
                _ring?.Dispose();
                _ring = null;
                if (_sendSlab != null)
                {
                    NativeMemory.AlignedFree(_sendSlab);
                    _sendSlab = null;
                }
            }
        }

        private void Loop()
        {
            _ring!.EnsureWake();
            while (Volatile.Read(ref _stop) == 0)
            {
                bool queued = Drain();
                bool completed = Reap();
                if (WaitIdle(queued, completed))
                {
                    continue;
                }

                if (_ring.PendingSubmissions > 0)
                {
                    int entered = _ring.Submit(0, false);
                    if (entered < 0 && entered != -LinuxIoUringNative.Eagain && entered != -LinuxIoUringNative.Eintr)
                    {
                        Volatile.Write(ref _stop, 1);
                    }
                }
            }
        }

        private bool WaitIdle(bool queued, bool completed)
        {
            if (queued || completed || Pending())
            {
                return false;
            }

            // Submit the wake poll before noticing stop. Dispose only writes the eventfd; it cannot touch this submission queue.
            // A count-0 timeout SQE in the same enter waits out its full second after that write.
            _ring!.EnsureWake();
            if (_ring.PendingSubmissions > 0)
            {
                _ = _ring.Submit(0, false);
            }

            Volatile.Write(ref _asleep, 1);
            if (Pending() || Volatile.Read(ref _stop) != 0)
            {
                Volatile.Write(ref _asleep, 0);
                return true;
            }

            int entered = _ring.Submit(1, true);
            // -ETIME means the idle wait expired. The multishot level poll is still in the kernel;
            // clearing the flag here submits a fresh wake poll on every idle wait until the queue overflows.
            if (!IoUringRing.IdleWaitLeftWakeArmed(entered))
            {
                _ring.DisarmWake();
            }

            Volatile.Write(ref _asleep, 0);
            _ = Reap();
            return true;
        }

        private bool Pending()
        {
            return !_arms.IsEmpty || !_sends.IsEmpty || !_again.IsEmpty || !_cancels.IsEmpty;
        }

        private long StarvedNow() => StarvedClockForTests?.Invoke() ?? Environment.TickCount64;

        private bool Drain()
        {
            IoUringRing ring = _ring!;
            bool any = DrainStarved();
            any |= DrainArms(ring);
            any |= DrainSends(ring);
            any |= DrainCancels(ring);
            return any;
        }

        /// <summary>
        /// Re-posts the receive for an unarmed <c>-ENOBUFS</c> park: immediately when a provided buffer has
        /// come back, otherwise on the safety-net interval, so a lost wake costs a retry rather than a parked
        /// read. A park that has stalled past <see cref="StarvedParkLimitMilliseconds" /> fails instead of
        /// waiting forever. An armed entry is left alone — its receive is the wake source.
        /// <para>
        /// Reading a durable set on every pass is what the removed one-shot latch could not do: the latch was
        /// cleared before the entry became visible, so a late recycle never poked the reactor and the read
        /// parked with no wake source and no timer. That was the hang.
        /// </para>
        /// </summary>
        private bool DrainStarved()
        {
            if (_starved.IsEmpty)
            {
                return false;
            }

            bool any = false;
            long returns = Interlocked.Read(ref _bufferReturns);
            long now = StarvedNow();
            foreach (KeyValuePair<Registration, StarvedPark> entry in _starved)
            {
                if (entry.Value.Armed)
                {
                    continue;
                }

                bool returned = returns > entry.Value.AttemptReturns;
                if (now - entry.Value.StalledSince >= StarvedParkLimitMilliseconds)
                {
                    if (_starved.TryRemove(entry.Key, out _))
                    {
                        Interlocked.Increment(ref _starvedExpiredForTests);
                        entry.Key.FailStarved();
                        any = true;
                    }

                    continue;
                }

                if (!returned && now - entry.Value.AttemptTick < StarvedRetryMilliseconds)
                {
                    continue;
                }

                // Consuming the return snapshot before the arm lands keeps the next pass from re-posting for
                // the same recycle, and marking it armed keeps the pass after that from re-posting at all
                // until the kernel hands the receive back. A buffer that did come back resets the stall
                // clock: a slow consumer is progress, not a livelock.
                entry.Value.AttemptReturns = returns;
                entry.Value.AttemptTick = now;
                entry.Value.Armed = true;
                if (returned)
                {
                    entry.Value.StalledSince = now;
                }

                _arms.Enqueue(entry.Key);
                any = true;
            }

            return any;
        }

        private bool DrainArms(IoUringRing ring)
        {
            bool any = false;
            int guard = 0;
            while (guard++ < 256 && _arms.TryDequeue(out Registration? registration))
            {
                any = true;
                if (!PostArm(ring, registration))
                {
                    break;
                }
            }

            return any;
        }

        private bool PostArm(IoUringRing ring, Registration registration)
        {
            if (!registration.TryCommitArm(out ulong userData))
            {
                // The park cannot be re-posted: the registration is disposed, at end of stream, or already
                // has a receive in the kernel. All three end the park. The last one is safe because that
                // receive reports -ENOBUFS again if it still needs a buffer, so nothing is lost by ending
                // this entry — and keeping it would leave an entry that every later pass skips as armed
                // without ever failing it.
                _starved.TryRemove(registration, out _);
                return true;
            }

            byte* sqe = ring.Prepare();
            if (sqe == null)
            {
                if (registration.RollbackArm())
                {
                    _arms.Enqueue(registration);
                }

                return false;
            }

            LinuxIoUringNative.PrepareRecv(
                sqe,
                registration.Descriptor,
                ring.BufferLength,
                ring.Group,
                userData,
                true);
            return true;
        }

        private bool DrainSends(IoUringRing ring)
        {
            bool any = false;
            int guard = 0;
            while (guard++ < 256 && (_sends.TryDequeue(out Ticket? ticket) || _again.TryDequeue(out ticket)))
            {
                any = true;
                if (!PostSend(ring, ticket))
                {
                    break;
                }
            }

            return any;
        }

        private bool PostSend(IoUringRing ring, Ticket ticket)
        {
            if (!ticket.TrySubmit())
            {
                return true;
            }

            ulong userData = LinuxIoUringNative.Pack(LinuxIoUringNative.KindSend, ticket.Generation, ticket.Id);
            if (!ticket.TryCommitSend(userData))
            {
                ticket.FailUntracked();
                return true;
            }

            byte* sqe = ring.Prepare();
            if (sqe == null)
            {
                ticket.Unsubmit();
                if (ticket.RollbackSend())
                {
                    _again.Enqueue(ticket);
                }

                return false;
            }

            LinuxIoUringNative.PrepareSend(
                sqe,
                ticket.Descriptor,
                ticket.Data + ticket.Offset,
                ticket.Length - ticket.Offset,
                userData);
            return true;
        }

        private bool DrainCancels(IoUringRing ring)
        {
            bool any = false;
            int guard = 0;
            while (guard++ < 64 && _cancels.TryDequeue(out ulong target))
            {
                any = true;
                byte* sqe = ring.Prepare();
                if (sqe == null)
                {
                    _cancels.Enqueue(target);
                    break;
                }

                LinuxIoUringNative.Unpack(target, out int targetKind, out int generation, out int id);
                int cancelKind = targetKind == LinuxIoUringNative.KindSend
                    ? LinuxIoUringNative.KindCancelSend
                    : LinuxIoUringNative.KindCancelRecv;
                LinuxIoUringNative.PrepareCancel(sqe, target, LinuxIoUringNative.Pack(cancelKind, generation, id));
            }

            return any;
        }

        private bool Reap()
        {
            bool any = false;
            IoUringRing ring = _ring!;
            while (ring.TryRead(out ulong userData, out int result, out uint flags))
            {
                any = true;
                LinuxIoUringNative.Unpack(userData, out int kind, out _, out _);
                if (kind == LinuxIoUringNative.KindEvent)
                {
                    ring.NoteEvent((flags & LinuxIoUringNative.CqeMore) != 0, result);
                    ring.DrainEvent();
                    continue;
                }

                if (kind == LinuxIoUringNative.KindTimeout)
                {
                    ring.NoteTimeout();
                    continue;
                }

                if (kind == LinuxIoUringNative.KindSend || kind == LinuxIoUringNative.KindRecv
                    || kind == LinuxIoUringNative.KindCancelRecv || kind == LinuxIoUringNative.KindCancelSend)
                {
                    Dispatch(userData, result, flags);
                }
            }

            return any;
        }

        internal void DeliverForTests(ulong userData, int result, uint flags) => Dispatch(userData, result, flags);

        private void Dispatch(ulong userData, int result, uint flags)
        {
            LinuxIoUringNative.Unpack(userData, out int kind, out int generation, out int id);
            if (kind == LinuxIoUringNative.KindSend)
            {
                OnSend(id, generation, result, flags);
                return;
            }

            if (kind == LinuxIoUringNative.KindRecv)
            {
                AcceptRecv(id, generation, result, flags);
                return;
            }

            if (kind == LinuxIoUringNative.KindCancelRecv)
            {
                ReleaseRecvCancel(id, generation, result);
                return;
            }

            if (kind == LinuxIoUringNative.KindCancelSend)
            {
                ReleaseSendCancel(id, generation, result);
            }
        }

        /// <summary>
        /// <c>IORING_ASYNC_CANCEL_ALL</c> completes with the match count (Linux 6.6 <c>__io_async_cancel</c>).
        /// Zero means the target is not in the kernel, so no <c>-ECANCELED</c> completion will follow and the
        /// descriptor is not in a kernel request. <c>-ENOENT</c> is that same fact on the single-cancel path.
        /// A result of zero on the single-cancel path means the op was cancelled and its <c>-ECANCELED</c>
        /// completion is already queued; releasing here is idempotent with that completion.
        /// A positive count leaves the hold for those <c>-ECANCELED</c> completions. <c>-EALREADY</c> means the request is still running.
        /// </summary>
        private static bool CancelDropsHold(int result)
        {
            return result == 0 || result == -LinuxIoUringNative.Enoent || result == -LinuxIoUringNative.Ecanceled;
        }

        private void ReleaseRecvCancel(int id, int generation, int result)
        {
            if (result == -Ealready)
            {
                // The target is still running in the kernel. Re-enqueue the cancel so a multishot
                // receive that stays armed eventually retires the flight instead of dropping the hold.
                if ((uint)id < (uint)_slots.Length)
                {
                    Registration? pending = _slots[id];
                    if (pending != null && pending.Generation == generation)
                    {
                        RequestCancel(LinuxIoUringNative.Pack(LinuxIoUringNative.KindRecv, generation, id));
                    }
                }

                return;
            }

            if (!CancelDropsHold(result) || (uint)id >= (uint)_slots.Length)
            {
                return;
            }

            Registration? registration = _slots[id];
            if (registration == null || registration.Generation != generation)
            {
                return;
            }

            registration.ReleaseCancelledRecv();
        }

        private void ReleaseSendCancel(int id, int generation, int result)
        {
            if (result == -Ealready)
            {
                if (_live.TryGetValue(id, out Ticket? pending) && pending.Generation == generation)
                {
                    RequestCancel(LinuxIoUringNative.Pack(LinuxIoUringNative.KindSend, generation, id));
                }

                return;
            }

            if (!CancelDropsHold(result) || !_live.TryGetValue(id, out Ticket? ticket) || ticket.Generation != generation)
            {
                return;
            }

            ticket.Complete(result == 0 ? -LinuxIoUringNative.Ecanceled : result);
        }

        private void AcceptRecv(int id, int generation, int result, uint flags)
        {
            Registration? registration = null;
            if ((uint)id < (uint)_slots.Length)
            {
                registration = _slots[id];
            }

            if (registration == null || registration.Generation != generation)
            {
                RecycleIfProvided(flags);
                return;
            }

            bool buffered = (flags & LinuxIoUringNative.CqeBuffer) != 0 && result > 0;
            ushort bid = (ushort)(flags >> LinuxIoUringNative.CqeBufferShift);
            registration.OnRecv(result, flags, buffered ? bid : (ushort)0, buffered);
        }

        private void OnSend(int id, int generation, int result, uint flags)
        {
            if (!_live.TryGetValue(id, out Ticket? ticket) || ticket.Generation != generation)
            {
                RecycleIfProvided(flags);
                return;
            }

            if (result > 0 && result < ticket.Length - ticket.Offset && !ticket.Abandoned)
            {
                ticket.Advance(result);
                ticket.LeaveKernel();
                ticket.Unsubmit();
                _again.Enqueue(ticket);
                return;
            }

            ticket.Complete(result);
        }

        private void RecycleIfProvided(uint flags)
        {
            if ((flags & LinuxIoUringNative.CqeBuffer) == 0)
            {
                return;
            }

            ushort bid = (ushort)(flags >> LinuxIoUringNative.CqeBufferShift);
            Volatile.Write(ref _lastRecycledForTests, bid);
            Interlocked.Increment(ref _recycledForTests);
            Recycle(bid);
        }

        private void FailAll()
        {
            for (int i = 0; i < _slots.Length; i++)
            {
                _slots[i]?.Fail(new IOException("The io_uring reactor stopped."));
            }
        }

        private void Wake()
        {
            // A cancel queued while the reactor is between its idle check and io_uring_enter never sees _asleep == 1.
            // Always write the eventfd, matching WakeForStop, or that cancel waits out the idle enter timeout.
            Volatile.Write(ref _asleep, 0);
            _ring?.Poke();
        }

        private void WakeForStop()
        {
            Volatile.Write(ref _asleep, 0);
            _ring?.Poke();
        }

        /// <summary>
        /// Records that the kernel refused this receive with <c>-ENOBUFS</c>: no provided buffer was free.
        /// The entry is durable and inspected on every reactor pass, so there is no one-shot latch to miss.
        /// A repeated report clears the armed mark and keeps the original stall clock, so a receive that keeps
        /// being refused converges on the deadline instead of resetting it.
        /// </summary>
        internal void NoteStarved(Registration registration)
        {
            long now = StarvedNow();
            StarvedPark park = _starved.GetOrAdd(registration, _ => new StarvedPark(now, Interlocked.Read(ref _bufferReturns)));
            park.Armed = false;
            Wake();
        }

        internal void ClearStarved(Registration registration) => _starved.TryRemove(registration, out _);
        internal void AttachRingForTests(IoUringRing ring) => _ring = ring;

        internal void MarkStoppedForTests() => Volatile.Write(ref _stop, 1);

        internal bool DrainForTests() => Drain();

        internal bool ReapForTests() => Reap();

        internal int AsleepForTests => Volatile.Read(ref _asleep);

        internal void SetAsleepForTests(int asleep) => Volatile.Write(ref _asleep, asleep);

        internal int FillRingForTests()
        {
            int count = 0;
            while (_ring!.Prepare() != null)
            {
                count++;
            }

            return count;
        }

        internal void MarkReactorForTests() => _thread = Thread.CurrentThread;

        internal void ClearReactorForTests() => _thread = null;

        internal int GenerationForTests(int slot) => _generations[slot];

        internal void SetGenerationForTests(int slot, int generation) => _generations[slot] = generation;

        internal int FreeCountForTests => _freeCount;

        internal int NextFreeSlotForTests => _freeCount > 0 ? _free[_freeCount - 1] : -1;

        internal bool SlotOccupiedForTests(int slot) => (uint)slot < (uint)_slots.Length && _slots[slot] != null;

        internal int PendingArmsForTests => _arms.Count;

        internal int RecycledForTests => Volatile.Read(ref _recycledForTests);

        internal int LastRecycledForTests => Volatile.Read(ref _lastRecycledForTests);

        internal int StarvedCountForTests => _starved.Count;

        internal int StarvedExpiredForTests => Volatile.Read(ref _starvedExpiredForTests);

        /// <summary>Send allocations that took the <c>separate</c> path and have not been freed yet.</summary>
        internal int SeparateLiveForTests => Volatile.Read(ref _separateLive);

        internal int SlabFreeCountForTests
        {
            get
            {
                lock (_slabGate)
                {
                    return _slabFreeCount;
                }
            }
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Vulnerability", "S6640:Unsafe code blocks should not be used", Justification = "Completion records are read from the kernel-shared ring. The index is masked to the queue length.")]
    internal sealed unsafe class Registration : IDisposable // NOSONAR S6640 -- completion records stay inside the ring.
    {
        /// <summary>Upper bound on <see cref="WaitForFinalize" /> so a lost wake cannot hang the handoff forever.</summary>
        internal int FinalizeDeadlineMilliseconds = 5_000;

        private readonly Shard _shard;

        private readonly SafeSocketHandle _handle;

        private readonly System.Threading.Lock _gate = new();

        private readonly System.Threading.Lock _sendGate = new();

        private readonly Held[] _held;

        private readonly List<Ticket> _writes = new();

        private int _sendQueued;

        private bool _readerStaged;

        private int _readerStagedResult;

        internal delegate int SendProbeDelegate(ReadOnlySpan<byte> buffer);

        internal SendProbeDelegate? SendProbeForTests;

        private readonly int _slot;

        private readonly int _descriptor;

        private readonly int _generation;

        private readonly ManualResetEventSlim _idle = new(true);

        private Socket? _ownedSocket;

        private int _disposed;

        private int _disposeArmed;

        private int _finalized;

        private int _inFlight;

        private int _recvHeld;

        private int _recvInKernel;

        private int _hopped;

        private ulong _recvUserData;

        private int _head;

        private int _count;

        private bool _eof;

        private bool _armOnce;

        private Exception? _error;

        private readonly ParkedRead _reads = new();

        private Memory<byte> _readerBuffer;

        private CancellationTokenRegistration _readerCancel;

        private CancellationTokenRegistration _detachedReaderCancel;

        private CancellationTokenRegistration _stickyReg;

        private CancellationToken _stickyToken;

        private int _readerRegistrations;

        internal int ReaderRegistrations => _readerRegistrations;

        internal Registration(Shard shard, int slot, int generation, int descriptor, SafeSocketHandle handle, int buffers)
        {
            _shard = shard;
            _slot = slot;
            _generation = generation;
            _descriptor = descriptor;
            _handle = handle;
            _held = new Held[Math.Max(buffers, 1)];
        }

        internal int Slot => _slot;

        internal int Descriptor => _descriptor;

        internal int Generation => _generation;

        internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        internal int InFlightForTests => Volatile.Read(ref _inFlight);

        internal int FinalizedForTests => Volatile.Read(ref _finalized);

        internal ulong ArmedRecvUserDataForTests => _recvUserData;

        internal bool TryCommitArm(out ulong userData)
        {
            lock (_gate)
            {
                if (_disposed != 0 || _eof || _recvInKernel != 0)
                {
                    userData = 0;
                    return false;
                }

                userData = LinuxIoUringNative.Pack(LinuxIoUringNative.KindRecv, _generation, _slot);
                _recvUserData = userData;
                _recvInKernel = 1;
                if (_recvHeld == 0)
                {
                    _recvHeld = 1;
                    EnterFlight();
                }

                return true;
            }
        }

        internal bool RollbackArm()
        {
            lock (_gate)
            {
                _recvInKernel = 0;
                bool requeue = _disposed == 0 && !_eof;
                if (!requeue)
                {
                    ReleaseRecvHold();
                }

                return requeue;
            }
        }

        internal void NotifyShardStopped() => _idle.Set();

        internal void FinishIfDisposing()
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                return;
            }

            FinishDispose(closeInline: !_shard.IsReactorThread);
        }

        internal bool TryTrackSend(Ticket ticket, ulong userData)
        {
            lock (_gate)
            {
                if (_disposed != 0 || ticket.Abandoned)
                {
                    return false;
                }

                ticket.MarkInKernel(userData);
                if (!ticket.Counted)
                {
                    ticket.MarkCounted();
                    EnterFlight();
                }

                return true;
            }
        }

        internal bool RollbackTrackedSend(Ticket ticket)
        {
            bool drop;
            lock (_gate)
            {
                ticket.LeaveKernel();
                drop = _disposed != 0 || ticket.Abandoned;
            }

            if (drop)
            {
                ticket.FinishCounted();
            }

            return !drop;
        }

        internal void EnterFlight() => Interlocked.Increment(ref _inFlight);

        internal void ExitFlight()
        {
            if (Interlocked.Decrement(ref _inFlight) != 0)
            {
                return;
            }

            _idle.Set();
            if (Volatile.Read(ref _disposeArmed) != 0)
            {
                FinishDispose(closeInline: false);
            }
        }

        internal Ticket? QueuedSendForTests()
        {
            lock (_gate)
            {
                return _writes.Count == 0 ? null : _writes[0];
            }
        }

        internal ulong PostedSendUserDataForTests
        {
            get
            {
                lock (_gate)
                {
                    for (int i = 0; i < _writes.Count; i++)
                    {
                        if (_writes[i].InKernel)
                        {
                            return _writes[i].UserData;
                        }
                    }

                    return 0;
                }
            }
        }

        internal void OnRecv(int result, uint flags, ushort bid, bool buffered)
        {
            bool more = (flags & LinuxIoUringNative.CqeMore) != 0;
            bool terminal = !more || result < 0;
            CancellationTokenRegistration detached = default;
            if (result != -LinuxIoUringNative.Enobufs)
            {
                // Any other outcome ends the park: the receive is armed again below or the read completes.
                // Leaving the entry behind would let the safety net fail a registration that recovered.
                _shard.ClearStarved(this);
            }

            lock (_gate)
            {
                try
                {
                    if (terminal)
                    {
                        _recvInKernel = 0;
                    }

                    if (_disposed != 0)
                    {
                        if (buffered)
                        {
                            _shard.Recycle(bid);
                        }

                        if (!more && _disposed == 0)
                        {
                            _shard.RequestArm(this);
                        }
                    }
                    else if (result == 0)
                    {
                        _eof = true;
                        CompleteReader(0);
                    }
                    else if (result == -LinuxIoUringNative.Enobufs)
                    {
                        _shard.NoteStarved(this);
                    }
                    else if (result < 0)
                    {
                        _error = Io(-result);
                        CompleteReader(-1);
                    }
                    else if (buffered)
                    {
                        Accept(bid, result);
                    }

                    if (_disposed == 0 && !more && !_eof && result != -LinuxIoUringNative.Enobufs)
                    {
                        _shard.RequestArm(this);
                    }

                    if (terminal && !KeepRecvFlight(result, more))
                    {
                        ReleaseRecvHold();
                    }
                }
                finally
                {
                    detached = TakeDetachedReaderCancel();
                }
            }

            // Dispose waits for an in-flight callback. CancelRead takes _gate, so disposing here deadlocks the reactor.
            detached.Dispose();
            PublishStagedReader();
        }

        public int Read(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            ValueTask<int> read = ReadAsync(buffer, cancellationToken);
            if (read.IsCompletedSuccessfully)
            {
                return read.Result;
            }

            return read.AsTask().GetAwaiter().GetResult();
        }

        public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return ValueTask.FromCanceled<int>(cancellationToken);
            }

            EnsureArmed();
            short version;
            lock (_gate)
            {
                if (_disposed != 0)
                {
                    return ValueTask.FromException<int>(new ObjectDisposedException(IoUringStreamName));
                }

                if (_error != null && _count == 0)
                {
                    return ValueTask.FromException<int>(_error);
                }

                int filled = Fill(buffer.Span);
                if (filled > 0)
                {
                    return new ValueTask<int>(filled);
                }

                if (_eof)
                {
                    return new ValueTask<int>(0);
                }

                if (_error != null)
                {
                    return ValueTask.FromException<int>(_error);
                }

                if (!_reads.TryBegin(out version))
                {
                    return ValueTask.FromException<int>(new InvalidOperationException("Overlapping reads are not supported."));
                }

                _readerBuffer = buffer;
            }

            if (cancellationToken.CanBeCanceled)
            {
                bool reuse;
                lock (_gate)
                {
                    reuse = _stickyToken.CanBeCanceled && _stickyToken.Equals(cancellationToken);
                }

                if (!reuse)
                {
                    CancellationTokenRegistration registration = cancellationToken.UnsafeRegister(static state => ((Registration)state!).CancelRead(), this);
                    Interlocked.Increment(ref _readerRegistrations);
                    CancellationTokenRegistration stale = default;
                    CancellationTokenRegistration replaced = default;
                    lock (_gate)
                    {
                        if (_reads.IsCurrent(version))
                        {
                            replaced = _stickyReg;
                            _readerCancel = registration;
                            _stickyReg = registration;
                            _stickyToken = cancellationToken;
                        }
                        else
                        {
                            stale = registration;
                        }
                    }

                    stale.Dispose();
                    if (!stale.Equals(replaced))
                    {
                        replaced.Dispose();
                    }
                }
                else
                {
                    lock (_gate)
                    {
                        if (_reads.IsCurrent(version))
                        {
                            _readerCancel = _stickyReg;
                        }
                    }
                }
            }

            return new ValueTask<int>(_reads, version);
        }

        public void Write(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
        {
            ValueTask write = WriteAsync(buffer, cancellationToken);
            if (!write.IsCompletedSuccessfully)
            {
                write.AsTask().GetAwaiter().GetResult();
            }
        }

        public void Write(ReadOnlySpan<byte> buffer, CancellationToken cancellationToken)
        {
            ValueTask write = WriteSpan(buffer, cancellationToken);
            if (!write.IsCompletedSuccessfully)
            {
                write.AsTask().GetAwaiter().GetResult();
            }
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
        {
            if (buffer.Length == 0)
            {
                return default;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return ValueTask.FromCanceled(cancellationToken);
            }

            // One writer. A full send with nothing queued skips the registration lock.
            lock (_sendGate)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return ValueTask.FromException(new ObjectDisposedException(IoUringStreamName));
                }

                if (Volatile.Read(ref _sendQueued) != 0)
                {
                    return QueueWrite(buffer, cancellationToken);
                }

                int sent = DirectSend(buffer.Span, out Exception? error);
                if (error != null)
                {
                    return ValueTask.FromException(error);
                }

                if (sent >= buffer.Length)
                {
                    return default;
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    return ValueTask.FromCanceled(cancellationToken);
                }

                return QueueWrite(buffer.Slice(sent), cancellationToken);
            }
        }

        private ValueTask WriteSpan(ReadOnlySpan<byte> buffer, CancellationToken cancellationToken)
        {
            if (buffer.Length == 0)
            {
                return default;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return ValueTask.FromCanceled(cancellationToken);
            }

            lock (_sendGate)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return ValueTask.FromException(new ObjectDisposedException(IoUringStreamName));
                }

                if (Volatile.Read(ref _sendQueued) != 0)
                {
                    return QueueWrite(buffer.ToArray(), cancellationToken);
                }

                int sent = DirectSend(buffer, out Exception? error);
                if (error != null)
                {
                    return ValueTask.FromException(error);
                }

                if (sent >= buffer.Length)
                {
                    return default;
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    return ValueTask.FromCanceled(cancellationToken);
                }

                return QueueWrite(buffer.Slice(sent).ToArray(), cancellationToken);
            }
        }

        private int DirectSend(ReadOnlySpan<byte> buffer, out Exception? error)
        {
            error = null;
            if (SendProbeForTests != null)
            {
                try
                {
                    return SendProbeForTests(buffer);
                }
                catch (Exception ex)
                {
                    error = ex;
                    return 0;
                }
            }

            int sent = 0;
            fixed (byte* pointer = &MemoryMarshal.GetReference(buffer))
            {
                while (sent < buffer.Length)
                {
                    nint n = LinuxEpollNative.Send(
                        _descriptor,
                        pointer + sent,
                        (nuint)(buffer.Length - sent),
                        LinuxEpollNative.MsgDontWait | LinuxEpollNative.MsgNoSignal);
                    if (n > 0)
                    {
                        sent += (int)n;
                        continue;
                    }

                    int err = n == 0 ? LinuxEpollNative.EPipe : Marshal.GetLastPInvokeError();
                    if (err == LinuxEpollNative.EIntr)
                    {
                        continue;
                    }

                    if (err == LinuxEpollNative.EAgain)
                    {
                        return sent;
                    }

                    error = WriteIo(err);
                    return sent;
                }
            }

            return sent;
        }

        private ValueTask QueueWrite(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
        {
            if (buffer.Length == 0)
            {
                return default;
            }

            if (!_shard.TryAlloc(buffer.Length, out byte* data, out int slot, out bool separate))
            {
                return ValueTask.FromException(new IOException("The send slab is exhausted."));
            }

            try
            {
                buffer.Span.CopyTo(new Span<byte>(data, buffer.Length));
            }
            catch
            {
                _shard.FreeSend(data, slot, separate);
                throw;
            }

            Ticket ticket = _shard.CreateTicket();
            var signal = new IoSignal();
            ticket.Bind(this, _descriptor, data, buffer.Length, slot, separate, signal);
            lock (_gate)
            {
                if (_disposed != 0)
                {
                    ticket.Abandon(new ObjectDisposedException(IoUringStreamName));
                    return ValueTask.FromException(new ObjectDisposedException(IoUringStreamName));
                }

                _writes.Add(ticket);
                Volatile.Write(ref _sendQueued, _sendQueued + 1);
            }

            if (cancellationToken.CanBeCanceled)
            {
                ticket.Registration = cancellationToken.UnsafeRegister(static state => ((Ticket)state!).Cancel(), ticket);
            }

            _shard.Submit(ticket);
            return new ValueTask(signal, signal.Version);
        }

        /// <summary>
        /// Fails the parked read the kernel refused for lack of provided buffers when no returned buffer
        /// revived it within <see cref="Shard.StarvedParkLimitMilliseconds" />. The socket stays open and the
        /// registration stays usable; the reader sees an <see cref="IOException" /> instead of a read that
        /// never completes. The receive hold is released, or disposing the registration would wait for a
        /// completion that is never coming.
        /// </summary>
        internal void FailStarved()
        {
            CancellationTokenRegistration detached = default;
            _shard.ClearStarved(this);
            lock (_gate)
            {
                try
                {
                    if (_disposed != 0 || _eof)
                    {
                        return;
                    }

                    if (_error == null)
                    {
                        _error = new IOException("The io_uring receive made no progress: no provided buffer came back to the ring.");
                    }

                    _recvInKernel = 0;
                    StageReader(-1);
                    ReleaseRecvHold();
                }
                finally
                {
                    detached = TakeDetachedReaderCancel();
                }
            }

            detached.Dispose();
            PublishStagedReader();
        }

        public void Fail(Exception error)
        {
            Ticket[] pending;
            CancellationTokenRegistration detached = default;
            CancellationTokenRegistration sticky = default;
            _shard.ClearStarved(this);
            lock (_gate)
            {
                try
                {
                    _disposed = 1;
                    _error = error;
                    StageReader(-1);
                    pending = _writes.ToArray();
                    _writes.Clear();
                    Volatile.Write(ref _sendQueued, 0);
                    ReleaseHeld();
                }
                finally
                {
                    detached = TakeDetachedReaderCancel();
                    sticky = TakeSticky();
                }
            }

            detached.Dispose();
            sticky.Dispose();
            PublishStagedReader();
            foreach (Ticket ticket in pending)
            {
                ticket.Abandon(error);
            }
        }

        public void Dispose() => Dispose(null);

        internal void Dispose(Socket? ownedSocketToClose)
        {
            DisposeCore(ownedSocketToClose, out _);
        }

        /// <summary>
        ///     Captures any bytes already received into the held queue and disposes the registration without
        ///     closing the socket. Used when the descriptor is handed to the inline reactor: the held bytes
        ///     arrived after the TLS stream's last read and must be replayed to the reactor.
        /// </summary>
        internal byte[] DisposeForHandoff()
        {
            if (!_shard.IsReactorThread && Volatile.Read(ref _finalized) == 0)
            {
                try
                {
                    _idle.Reset();
                }
                catch (ObjectDisposedException)
                {
                    // Already finalized.
                }
            }

            DisposeCore(null, out byte[] buffered);
            if (!_shard.IsReactorThread)
            {
                WaitForFinalize();
            }

            return buffered;
        }

        private void DisposeCore(Socket? ownedSocketToClose, out byte[] buffered)
        {
            buffered = Array.Empty<byte>();
            if (ownedSocketToClose != null)
            {
                Interlocked.CompareExchange(ref _ownedSocket, ownedSocketToClose, null);
            }

            if (_shard.IsReactorThread)
            {
                if (Interlocked.Exchange(ref _hopped, 1) == 0)
                {
                    ThreadPool.UnsafeQueueUserWorkItem(static state => ((Registration)state!).Dispose(null), this);
                }

                return;
            }

            if (!TryBeginDispose(out ulong recvCancel, out ulong[] sendCancels, out Ticket[] pending, out buffered))
            {
                CloseLateSocket();
                return;
            }

            Socket? shutdown = Volatile.Read(ref _ownedSocket);
            if (shutdown != null)
            {
                try
                {
                    // FIN only. The descriptor stays open until the kernel drops the multishot recv.
                    shutdown.Shutdown(SocketShutdown.Send);
                }
                catch (SocketException)
                {
                    // A reset peer still leaves the descriptor until the kernel drops the recv.
                }
                catch (ObjectDisposedException)
                {
                }
            }

            PublishStagedReader();
            AbandonWrites(pending);
            CancelInFlight(recvCancel, sendCancels);
            Interlocked.Exchange(ref _disposeArmed, 1);
            if (Volatile.Read(ref _inFlight) == 0 || _shard.IsStopped)
            {
                FinishDispose(closeInline: true);
            }
        }

        private void WaitForFinalize()
        {
            long deadline = Environment.TickCount64 + FinalizeDeadlineMilliseconds;
            while (Volatile.Read(ref _finalized) == 0)
            {
                if (_shard.IsStopped)
                {
                    // The shard stopped after DisposeCore's check. A stopped shard will never retire
                    // the remaining flight, so finalize here instead of waiting for a completion that
                    // cannot come.
                    FinishDispose(closeInline: true);
                    return;
                }

                if (Environment.TickCount64 >= deadline)
                {
                    // Safety net: never spin forever on a lost wake. FinishDispose finalizes when the
                    // shard is stopped or the flight is gone; otherwise the handoff returns without
                    // finalizing rather than hanging.
                    FinishDispose(closeInline: true);
                    return;
                }

                try
                {
                    _idle.Wait(50, CancellationToken.None);
                }
                catch (ObjectDisposedException)
                {
                    // FinishDispose disposes the event after setting _finalized.
                }
            }
        }

        private void FinishDispose(bool closeInline)
        {
            if (Volatile.Read(ref _inFlight) != 0 && !_shard.IsStopped)
            {
                return;
            }

            if (Interlocked.Exchange(ref _finalized, 1) != 0)
            {
                return;
            }

            _shard.Release(this);
            Socket? socket = Interlocked.Exchange(ref _ownedSocket, null);
            _idle.Dispose();
            Action<int>? step = _closeStep;
            if (closeInline && !_shard.IsReactorThread)
            {
                CloseHandle(_handle, socket, step);
                return;
            }

            ThreadPool.UnsafeQueueUserWorkItem(
                static state =>
                {
                    var work = (CloseWork)state!;
                    CloseHandle(work.Handle, work.Socket, work.Step);
                },
                new CloseWork(_handle, socket, step));
        }

        private void CloseLateSocket()
        {
            // The registration already dropped DangerousAddRef. Dispose now sees one ref and does not spin.
            if (Volatile.Read(ref _finalized) == 0)
            {
                return;
            }

            Socket? late = Interlocked.Exchange(ref _ownedSocket, null);
            late?.Dispose();
        }

        private static void CloseHandle(SafeSocketHandle handle, Socket? socket, Action<int>? step)
        {
            // DangerousRelease first. CloseAsIs spins while any extra ref is held.
            handle.DangerousRelease();
            step?.Invoke(1);
            socket?.Dispose();
            step?.Invoke(2);
        }

        internal void ObserveCloseForTests(Action<int>? step) => _closeStep = step;

        private Action<int>? _closeStep;

        private sealed class CloseWork
        {
            internal CloseWork(SafeSocketHandle handle, Socket? socket, Action<int>? step)
            {
                Handle = handle;
                Socket = socket;
                Step = step;
            }

            internal SafeSocketHandle Handle { get; }

            internal Socket? Socket { get; }

            internal Action<int>? Step { get; }
        }

        private bool TryBeginDispose(out ulong recvCancel, out ulong[] sendCancels, out Ticket[] pending, out byte[] buffered)
        {
            recvCancel = 0;
            sendCancels = [];
            pending = [];
            buffered = Array.Empty<byte>();
            CancellationTokenRegistration detached = default;
            CancellationTokenRegistration sticky = default;
            bool started = false;
            lock (_gate)
            {
                try
                {
                    if (_disposed == 0)
                    {
                        _disposed = 1;
                        if (_recvInKernel != 0)
                        {
                            recvCancel = _recvUserData;
                        }
                        else
                        {
                            ReleaseRecvHold();
                        }

                        StageReader(-1);
                        pending = _writes.ToArray();
                        _writes.Clear();
                        Volatile.Write(ref _sendQueued, 0);
                        buffered = CaptureHeld();
                        ReleaseHeld();
                        sendCancels = SendCancels(pending);
                        started = true;
                    }
                }
                finally
                {
                    detached = TakeDetachedReaderCancel();
                    sticky = TakeSticky();
                }
            }

            detached.Dispose();
            sticky.Dispose();
            return started;
        }

        private static ulong[] SendCancels(Ticket[] pending)
        {
            int count = 0;
            for (int i = 0; i < pending.Length; i++)
            {
                if (pending[i].InKernel)
                {
                    count++;
                }
            }

            if (count == 0)
            {
                return [];
            }

            var found = new ulong[count];
            int index = 0;
            for (int i = 0; i < pending.Length; i++)
            {
                if (pending[i].InKernel)
                {
                    found[index++] = pending[i].UserData;
                }
            }

            return found;
        }

        private static void AbandonWrites(Ticket[] pending)
        {
            var disposed = new ObjectDisposedException(IoUringStreamName);
            for (int i = 0; i < pending.Length; i++)
            {
                pending[i].Abandon(disposed);
            }
        }

        private void CancelInFlight(ulong recvCancel, ulong[] sendCancels)
        {
            if (recvCancel != 0)
            {
                _shard.RequestCancel(recvCancel);
            }

            for (int i = 0; i < sendCancels.Length; i++)
            {
                _shard.RequestCancel(sendCancels[i]);
            }
        }

        private bool KeepRecvFlight(int result, bool more)
        {
            if (_disposed != 0 || _eof)
            {
                return false;
            }

            if (result == -LinuxIoUringNative.Enobufs)
            {
                return true;
            }

            return !more && result != 0;
        }

        internal void ReleaseCancelledRecv()
        {
            lock (_gate)
            {
                _recvInKernel = 0;
                ReleaseRecvHold();
            }
        }

        private void ReleaseRecvHold()
        {
            if (_recvHeld == 0)
            {
                return;
            }

            _recvHeld = 0;
            ExitFlight();
        }

        internal void Forget(Ticket ticket)
        {
            lock (_gate)
            {
                if (_writes.Remove(ticket))
                {
                    Volatile.Write(ref _sendQueued, Math.Max(0, _sendQueued - 1));
                }
            }
        }

        private void EnsureArmed()
        {
            lock (_gate)
            {
                if (_armOnce || _disposed != 0)
                {
                    return;
                }

                _armOnce = true;
            }

            _shard.RequestArm(this);
        }

        private void Accept(ushort bid, int length)
        {
            if (_reads.IsPending && _count == 0)
            {
                Span<byte> dest = _readerBuffer.Span;
                int n = Math.Min(dest.Length, length);
                new ReadOnlySpan<byte>(_shard.Buffer(bid) + 0, n).CopyTo(dest);
                if (n < length)
                {
                    Enqueue(bid, n, length);
                }
                else
                {
                    _shard.Recycle(bid);
                }

                CompleteReader(n);
                return;
            }

            Enqueue(bid, 0, length);
            if (_reads.IsPending)
            {
                int filled = Fill(_readerBuffer.Span);
                if (filled > 0 || _eof)
                {
                    CompleteReader(filled);
                }
            }
        }

        private void Enqueue(ushort bid, int offset, int length)
        {
            if (_count == _held.Length)
            {
                _shard.Recycle(bid);
                _error = new IOException("The receive queue is full.");
                CompleteReader(-1);
                return;
            }

            int index = _head + _count;
            if (index >= _held.Length)
            {
                index -= _held.Length;
            }

            _held[index] = new Held(bid, offset, length);
            _count++;
        }

        private int Fill(Span<byte> dest)
        {
            int filled = 0;
            while (filled < dest.Length && _count > 0)
            {
                Held held = _held[_head];
                int have = held.Length - held.Offset;
                int n = Math.Min(have, dest.Length - filled);
                new ReadOnlySpan<byte>(_shard.Buffer(held.Bid) + held.Offset, n).CopyTo(dest[filled..]);
                held.Offset += n;
                filled += n;
                if (held.Offset == held.Length)
                {
                    _shard.Recycle(held.Bid);
                    _head++;
                    if (_head == _held.Length)
                    {
                        _head = 0;
                    }

                    _count--;
                }
                else
                {
                    _held[_head] = held;
                }
            }

            return filled;
        }

        private byte[] CaptureHeld()
        {
            if (_count == 0)
            {
                return Array.Empty<byte>();
            }

            int total = 0;
            for (int i = 0; i < _count; i++)
            {
                int index = _head + i;
                if (index >= _held.Length)
                {
                    index -= _held.Length;
                }

                Held held = _held[index];
                total += held.Length - held.Offset;
            }

            if (total == 0)
            {
                return Array.Empty<byte>();
            }

            var buffered = new byte[total];
            int written = 0;
            for (int i = 0; i < _count; i++)
            {
                int index = _head + i;
                if (index >= _held.Length)
                {
                    index -= _held.Length;
                }

                Held held = _held[index];
                int have = held.Length - held.Offset;
                new ReadOnlySpan<byte>(_shard.Buffer(held.Bid) + held.Offset, have).CopyTo(buffered.AsSpan(written));
                written += have;
            }

            return buffered;
        }

        private void ReleaseHeld()
        {
            while (_count > 0)
            {
                _shard.Recycle(_held[_head].Bid);
                _head++;
                if (_head == _held.Length)
                {
                    _head = 0;
                }

                _count--;
            }
        }

        internal void FinishPendingRead(int count)
        {
            lock (_gate)
            {
                StageReader(count);
            }

            PublishStagedReader();
        }

        private void StageReader(int result)
        {
            if (!_reads.IsPending)
            {
                return;
            }

            _readerBuffer = default;
            _readerCancel = default;
            _readerStagedResult = result;
            _readerStaged = true;
        }

        private void PublishStagedReader()
        {
            if (!_readerStaged)
            {
                return;
            }

            int result = _readerStagedResult;
            _readerStaged = false;
            // Off the reactor the continuation may run inline (it is a pool thread either way). On the
            // reactor it must be posted: that thread is the single issuer and the only one that reaps the
            // cancels releasing socket descriptors, so a consumer continuation that blocks there would
            // stall the shard and leave the cancelled socket inode open past the close.
            bool allowInline = !_shard.IsReactorThread;
            if (result < 0)
            {
                _reads.TryFail(_error ?? new IOException("The receive failed."), allowInline);
            }
            else
            {
                _reads.TrySucceed(result, allowInline);
            }
        }

        private void CompleteReader(int result) => StageReader(result);

        private CancellationTokenRegistration TakeDetachedReaderCancel()
        {
            CancellationTokenRegistration cancel = _detachedReaderCancel;
            _detachedReaderCancel = default;
            return cancel;
        }

        private static IOException WriteIo(int errno)
        {
            var socketEx = new SocketException(errno);
            return new IOException("Unable to write the transport connection: " + socketEx.Message + ".", socketEx);
        }

        private void CancelRead()
        {
            CancellationTokenRegistration cancel;
            bool fail;
            lock (_gate)
            {
                cancel = _stickyReg;
                fail = _reads.IsPending && _readerCancel.Token.CanBeCanceled;
                _readerCancel = default;
                _stickyReg = default;
                _stickyToken = default;
                if (fail)
                {
                    _readerBuffer = default;
                }
            }

            cancel.Dispose();
            if (fail)
            {
                _reads.TryFail(new OperationCanceledException());
            }
        }

        private CancellationTokenRegistration TakeSticky()
        {
            CancellationTokenRegistration sticky = _stickyReg;
            _stickyReg = default;
            _stickyToken = default;
            _readerCancel = default;
            return sticky;
        }

        private static IOException Io(int errno)
        {
            var socketEx = new SocketException(errno);
            return new IOException("Unable to read the transport connection: " + socketEx.Message + ".", socketEx);
        }

        private struct Held
        {
            internal Held(ushort bid, int offset, int length)
            {
                Bid = bid;
                Offset = offset;
                Length = length;
            }

            internal ushort Bid { get; }

            internal int Offset { get; set; }

            internal int Length { get; }
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Vulnerability", "S6640:Unsafe code blocks should not be used", Justification = "A ticket copies bytes from a kernel buffer whose length was checked against the provided buffer.")]
    internal sealed unsafe class Ticket // NOSONAR S6640 -- copies a length-checked kernel buffer.
    {
        private readonly Shard _shard;

        private int _state;

        private int _finished;

        private int _abandoned;

        private int _inKernel;

        private int _counted;

        private ulong _userData;

        internal Ticket(int id, Shard shard)
        {
            Id = id;
            Generation = 1;
            _shard = shard;
        }

        internal int Id { get; }

        internal int Generation { get; }

        internal int Descriptor { get; private set; }

        internal byte* Data { get; private set; }

        internal int Length { get; private set; }

        internal int Offset { get; private set; }

        internal int Slot { get; private set; }

        internal bool Separate { get; private set; }

        internal bool Abandoned => Volatile.Read(ref _abandoned) != 0;

        internal bool InKernel => Volatile.Read(ref _inKernel) != 0;

        internal bool Counted => Volatile.Read(ref _counted) != 0;

        internal ulong UserData => _userData;

        internal void MarkInKernel(ulong userData)
        {
            _userData = userData;
            Volatile.Write(ref _inKernel, 1);
        }

        internal void MarkCounted() => Volatile.Write(ref _counted, 1);

        internal void LeaveKernel() => Volatile.Write(ref _inKernel, 0);

        internal bool TryCommitSend(ulong userData)
        {
            Registration? owner = Owner;
            if (owner == null)
            {
                return false;
            }

            return owner.TryTrackSend(this, userData);
        }

        internal bool RollbackSend()
        {
            Registration? owner = Owner;
            if (owner == null)
            {
                LeaveKernel();
                return false;
            }

            return owner.RollbackTrackedSend(this);
        }

        internal void FailUntracked()
        {
            if (Volatile.Read(ref _finished) != 0 || InKernel)
            {
                return;
            }

            Abandon(new ObjectDisposedException(IoUringStreamName));
        }

        internal void FinishCounted() => Finish();

        internal CancellationTokenRegistration Registration { get; set; }

        private IoSignal? Signal { get; set; }

        private Registration? Owner { get; set; }

        internal void Bind(Registration owner, int descriptor, byte* data, int length, int slot, bool separate, IoSignal signal)
        {
            Owner = owner;
            Descriptor = descriptor;
            Data = data;
            Length = length;
            Offset = 0;
            Slot = slot;
            Separate = separate;
            Signal = signal;
        }

        internal bool TrySubmit()
        {
            if (Interlocked.CompareExchange(ref _state, 1, 0) != 0)
            {
                return false;
            }

            if (Abandoned)
            {
                Finish();
                return false;
            }

            return true;
        }

        internal void Unsubmit()
        {
            Interlocked.CompareExchange(ref _state, 0, 1);
        }

        internal void Cancel()
        {
            Abandon(new OperationCanceledException());
        }

        internal void Abandon(Exception error)
        {
            Volatile.Write(ref _abandoned, 1);
            Signal?.Fail(error);
            if (InKernel)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _state, 2, 0) == 0 || Interlocked.CompareExchange(ref _state, 2, 1) == 1)
            {
                Finish();
            }
        }

        internal void Advance(int sent)
        {
            Offset += sent;
        }

        internal void Complete(int result)
        {
            if (Abandoned || result <= 0)
            {
                if (!Abandoned && result <= 0)
                {
                    int errno = result == 0 ? LinuxIoUringNative.Epipe : -result;
                    var socketEx = new SocketException(errno);
                    Signal?.Fail(new IOException("Unable to write the transport connection: " + socketEx.Message + ".", socketEx));
                }

                Finish();
                return;
            }

            Signal?.Succeed(0);
            Finish();
        }

        private void Finish()
        {
            if (Interlocked.Exchange(ref _finished, 1) != 0)
            {
                return;
            }

            if (Interlocked.Exchange(ref _counted, 0) == 1)
            {
                Volatile.Write(ref _inKernel, 0);
                Owner?.ExitFlight();
            }

            Owner?.Forget(this);
            byte* data = Data;
            Data = null;
            if (data != null)
            {
                _shard.FreeSend(data, Slot, Separate);
            }

            Registration.Dispose();
            Registration = default;
            _shard.ReleaseTicket(this);
        }
    }

    /// <summary>
    /// One parked read for a registration. The core is reset and reused, so a steady-state read does not allocate.
    /// A second waiter is rejected. Completion is single-shot.
    /// </summary>
    internal sealed class ParkedRead : IValueTaskSource<int>
    {
        private ManualResetValueTaskSourceCore<int> _core;
        private int _state;
        private int _gate;

        internal bool IsPending => Volatile.Read(ref _state) == 1 && Volatile.Read(ref _gate) == 0;

        internal bool IsCurrent(short version) => IsPending && version == _core.Version;

        internal bool TryBegin(out short version)
        {
            if (Interlocked.CompareExchange(ref _state, 1, 0) != 0)
            {
                version = 0;
                return false;
            }

            _core.Reset();
            _core.RunContinuationsAsynchronously = InlineDepth >= 2;
            Volatile.Write(ref _gate, 0);
            version = _core.Version;
            return true;
        }

        internal bool TrySucceed(int value) => Finish(value, null, allowInline: true);

        internal bool TryFail(Exception error) => Finish(0, error, allowInline: true);

        /// <summary>
        ///     Completes the read, posting the consumer continuation unless <paramref name="allowInline" />
        ///     permits it to run here and the inline depth allows it. The reactor passes
        ///     <see langword="false" />: it is the single issuer and the only thread that reaps the cancels
        ///     releasing socket descriptors, so a continuation that blocks there (a lock, a synchronous
        ///     wait, <c>Dispose</c>) would stall the shard and leave the cancelled socket inode open.
        /// </summary>
        internal bool TrySucceed(int value, bool allowInline) => Finish(value, null, allowInline);

        internal bool TryFail(Exception error, bool allowInline) => Finish(0, error, allowInline);

        public int GetResult(short token)
        {
            try
            {
                return _core.GetResult(token);
            }
            finally
            {
                if (token == _core.Version)
                {
                    Interlocked.Exchange(ref _state, 0);
                }
            }
        }

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);

        [ThreadStatic]
        private static int InlineDepth;

        private bool Finish(int value, Exception? error, bool allowInline)
        {
            if (Volatile.Read(ref _state) != 1 || Interlocked.Exchange(ref _gate, 1) != 0)
            {
                return false;
            }

            bool inline = allowInline && InlineDepth < 2;
            _core.RunContinuationsAsynchronously = !inline;
            int previous = InlineDepth;
            if (inline)
            {
                InlineDepth = previous + 1;
            }

            try
            {
                if (error != null)
                {
                    _core.SetException(error);
                }
                else
                {
                    _core.SetResult(value);
                }
            }
            finally
            {
                InlineDepth = previous;
            }

            return true;
        }
    }

    internal sealed class IoSignal : IValueTaskSource<int>, IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<int> _core = new() { RunContinuationsAsynchronously = true };

        private int _gate;

        internal short Version => _core.Version;

        internal bool Succeed(int value)
        {
            if (Interlocked.Exchange(ref _gate, 1) != 0)
            {
                return false;
            }

            _core.SetResult(value);
            return true;
        }

        internal bool Fail(Exception error)
        {
            if (Interlocked.Exchange(ref _gate, 1) != 0)
            {
                return false;
            }

            _core.SetException(error);
            return true;
        }

        public int GetResult(short token)
        {
            return _core.GetResult(token);
        }

        public ValueTaskSourceStatus GetStatus(short token)
        {
            return _core.GetStatus(token);
        }

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            _core.OnCompleted(continuation, state, token, flags);
        }

        void IValueTaskSource.GetResult(short token)
        {
            _core.GetResult(token);
        }
    }
}
