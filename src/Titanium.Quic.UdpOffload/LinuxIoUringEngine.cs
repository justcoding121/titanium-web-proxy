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
        private const int SlotBytes = 16 * 1024;

        private const int SendSlots = 128;

        private readonly int _index;

        private readonly int _buffers;

        private readonly int _bufferBytes;

        private readonly bool _private;

        private readonly Registration?[] _slots = new Registration?[4096];

        private readonly int[] _free = new int[4096];

        private readonly ConcurrentQueue<Registration> _arms = new();

        private readonly ConcurrentQueue<Ticket> _sends = new();

        private readonly ConcurrentQueue<Ticket> _again = new();

        private readonly ConcurrentQueue<ulong> _cancels = new();

        private readonly ConcurrentQueue<Registration> _starved = new();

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

        private int _needRearm;

        internal Shard(int index, int buffers, int bufferBytes, bool privateRing)
        {
            _index = index;
            _buffers = buffers;
            _bufferBytes = bufferBytes;
            _private = privateRing;
            for (int i = 0; i < _free.Length; i++)
            {
                _free[i] = i;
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
                registration = new Registration(this, slot, descriptor, handle, BufferCount);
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
            if (Volatile.Read(ref _needRearm) != 0)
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
            lock (_table)
            {
                if ((uint)registration.Slot < (uint)_slots.Length && ReferenceEquals(_slots[registration.Slot], registration))
                {
                    _slots[registration.Slot] = null;
                    _free[_freeCount++] = registration.Slot;
                }
            }
        }

        public void Dispose()
        {
            Volatile.Write(ref _stop, 1);
            WakeForStop();
            if (_thread is not null && _thread != Thread.CurrentThread)
            {
                _thread.Join();
            }

            _loopReady.Dispose();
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
            // -ETIME means the one-second wait expired. The multishot level poll is still in the kernel;
            // clearing the flag here submits a fresh wake poll every second until the queue overflows.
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
            return !_arms.IsEmpty || !_sends.IsEmpty || !_again.IsEmpty || !_cancels.IsEmpty || !_starved.IsEmpty || Volatile.Read(ref _needRearm) != 0;
        }

        private bool Drain()
        {
            IoUringRing ring = _ring!;
            DrainStarved();
            bool any = DrainArms(ring);
            any |= DrainSends(ring);
            any |= DrainCancels(ring);
            return any;
        }

        private void DrainStarved()
        {
            if (Interlocked.Exchange(ref _needRearm, 0) != 1)
            {
                return;
            }

            while (_starved.TryDequeue(out Registration? starved))
            {
                _arms.Enqueue(starved);
            }
        }

        private bool DrainArms(IoUringRing ring)
        {
            bool any = false;
            int guard = 0;
            while (guard++ < 256 && _arms.TryDequeue(out Registration? registration))
            {
                any = true;
                if (!registration.BeginArm())
                {
                    continue;
                }

                byte* sqe = ring.Prepare();
                if (sqe == null)
                {
                    registration.EndArm();
                    _arms.Enqueue(registration);
                    break;
                }

                LinuxIoUringNative.PrepareRecv(
                    sqe,
                    registration.Descriptor,
                    ring.BufferLength,
                    ring.Group,
                    LinuxIoUringNative.Pack(LinuxIoUringNative.KindRecv, registration.Generation, registration.Slot),
                    true);
            }

            return any;
        }

        private bool DrainSends(IoUringRing ring)
        {
            bool any = false;
            int guard = 0;
            while (guard++ < 256 && (_sends.TryDequeue(out Ticket? ticket) || _again.TryDequeue(out ticket)))
            {
                any = true;
                if (!ticket.TrySubmit())
                {
                    continue;
                }

                byte* sqe = ring.Prepare();
                if (sqe == null)
                {
                    ticket.Unsubmit();
                    _again.Enqueue(ticket);
                    break;
                }

                LinuxIoUringNative.PrepareSend(
                    sqe,
                    ticket.Descriptor,
                    ticket.Data + ticket.Offset,
                    ticket.Length - ticket.Offset,
                    LinuxIoUringNative.Pack(LinuxIoUringNative.KindSend, ticket.Generation, ticket.Id));
            }

            return any;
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

                LinuxIoUringNative.PrepareCancel(sqe, target, LinuxIoUringNative.Pack(LinuxIoUringNative.KindCancel, 0, 0));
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
                LinuxIoUringNative.Unpack(userData, out int kind, out int generation, out int id);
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

                if (kind == LinuxIoUringNative.KindSend)
                {
                    OnSend(id, generation, result);
                    continue;
                }

                if (kind != LinuxIoUringNative.KindRecv)
                {
                    continue;
                }

                AcceptRecv(ring, id, generation, result, flags);
            }

            return any;
        }

        private void AcceptRecv(IoUringRing ring, int id, int generation, int result, uint flags)
        {
            Registration? registration = null;
            if ((uint)id < (uint)_slots.Length)
            {
                registration = _slots[id];
            }

            bool buffered = (flags & LinuxIoUringNative.CqeBuffer) != 0 && result > 0;
            ushort bid = (ushort)(flags >> LinuxIoUringNative.CqeBufferShift);
            if (registration == null || registration.Generation != generation)
            {
                if (buffered)
                {
                    ring.Recycle(bid);
                }

                return;
            }

            registration.OnRecv(result, flags, buffered ? bid : (ushort)0, buffered);
        }

        private void OnSend(int id, int generation, int result)
        {
            if (!_live.TryGetValue(id, out Ticket? ticket) || ticket.Generation != generation)
            {
                return;
            }

            if (result > 0 && result < ticket.Length - ticket.Offset && !ticket.Abandoned)
            {
                ticket.Advance(result);
                ticket.Unsubmit();
                _again.Enqueue(ticket);
                return;
            }

            ticket.Complete(result);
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
            if (Interlocked.Exchange(ref _asleep, 0) == 1)
            {
                _ring?.Poke();
            }
        }

        private void WakeForStop()
        {
            Volatile.Write(ref _asleep, 0);
            _ring?.Poke();
        }

        internal void NoteStarved(Registration registration)
        {
            Volatile.Write(ref _needRearm, 1);
            _starved.Enqueue(registration);
            Wake();
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Vulnerability", "S6640:Unsafe code blocks should not be used", Justification = "Completion records are read from the kernel-shared ring. The index is masked to the queue length.")]
    internal sealed unsafe class Registration : IDisposable // NOSONAR S6640 -- completion records stay inside the ring.
    {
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

        private int _generation = 1;

        private int _disposed;

        private int _head;

        private int _count;

        private int _recvArmed;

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

        internal Registration(Shard shard, int slot, int descriptor, SafeSocketHandle handle, int buffers)
        {
            _shard = shard;
            _slot = slot;
            _descriptor = descriptor;
            _handle = handle;
            _held = new Held[Math.Max(buffers, 1)];
        }

        internal int Slot => _slot;

        internal int Descriptor => _descriptor;

        internal int Generation => Volatile.Read(ref _generation);

        internal bool BeginArm()
        {
            lock (_gate)
            {
                if (_disposed != 0 || _eof || _recvArmed != 0)
                {
                    return false;
                }

                _recvArmed = 1;
                return true;
            }
        }

        internal void EndArm()
        {
            lock (_gate)
            {
                _recvArmed = 0;
            }
        }

        internal void OnRecv(int result, uint flags, ushort bid, bool buffered)
        {
            bool more = (flags & LinuxIoUringNative.CqeMore) != 0;
            CancellationTokenRegistration detached = default;
            lock (_gate)
            {
                try
                {
                    if (!more)
                    {
                        _recvArmed = 0;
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

        public void Fail(Exception error)
        {
            Ticket[] pending;
            CancellationTokenRegistration detached = default;
            CancellationTokenRegistration sticky = default;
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

        public void Dispose()
        {
            ulong cancel = 0;
            bool armed = false;
            bool already = false;
            Ticket[] pending = [];
            CancellationTokenRegistration detached = default;
            CancellationTokenRegistration sticky = default;
            lock (_gate)
            {
                try
                {
                    if (_disposed != 0)
                    {
                        already = true;
                    }
                    else
                    {
                        _disposed = 1;
                        _generation++;
                        if (_recvArmed != 0)
                        {
                            armed = true;
                            cancel = LinuxIoUringNative.Pack(LinuxIoUringNative.KindRecv, _generation - 1, _slot);
                            _recvArmed = 0;
                        }

                        StageReader(-1);
                        pending = _writes.ToArray();
                        _writes.Clear();
                        Volatile.Write(ref _sendQueued, 0);
                        ReleaseHeld();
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
            PublishStagedReader();
            if (already)
            {
                return;
            }

            var disposed = new ObjectDisposedException(IoUringStreamName);
            foreach (Ticket ticket in pending)
            {
                ticket.Abandon(disposed);
            }

            if (armed)
            {
                _shard.RequestCancel(cancel);
            }

            _shard.Release(this);
            _handle.DangerousRelease();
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
            if (result < 0)
            {
                _reads.TryFail(_error ?? new IOException("The receive failed."));
            }
            else
            {
                _reads.TrySucceed(result);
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
            if (Interlocked.CompareExchange(ref _state, 2, 0) == 0)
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

        internal bool TrySucceed(int value) => Finish(value, null);

        internal bool TryFail(Exception error) => Finish(0, error);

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

        private bool Finish(int value, Exception? error)
        {
            if (Volatile.Read(ref _state) != 1 || Interlocked.Exchange(ref _gate, 1) != 0)
            {
                return false;
            }

            int previous = InlineDepth;
            _core.RunContinuationsAsynchronously = previous >= 2;
            if (previous < 2)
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
