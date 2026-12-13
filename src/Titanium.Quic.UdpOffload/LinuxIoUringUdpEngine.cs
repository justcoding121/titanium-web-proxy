using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

namespace Titanium.Quic.UdpOffload;

/// <summary>One single-issuer <c>io_uring</c> for a bound UDP socket. Callers fall back when this returns null.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Major Vulnerability", "S6640:Unsafe code blocks should not be used", Justification = "The UDP ring uses kernel-shared buffers. Each pointer is bounded by the slab size.")]
internal sealed unsafe class LinuxIoUringUdpPort : IDisposable // NOSONAR S6640 -- kernel-shared UDP buffers; pointers stay inside the slab.
{
    private const int FrameBytes = 4096;

    private const int PayloadAt = 208;

    private const int MaxPayload = FrameBytes - PayloadAt;

    private const int PoolFrames = 64;

    private const int Buffers = 64;

    private const int NameReserve = 128;

    private const int ControlReserve = 64;

    private const int RecvHeaderBytes = 16;

    /// <summary>Provided-buffer offset of the payload. The kernel reserves the recvmsg header, the name, and the control block in front of it.</summary>
    private const int PayloadOffset = RecvHeaderBytes + NameReserve + ControlReserve;

    /// <summary>Maximum bytes of one receive buffer.</summary>
    private const int BufferBytes = PayloadOffset + 65536;

    /// <summary>Maximum datagrams in one direct send.</summary>
    private const int DirectBatch = 64;

    private const string TransportName = "IoUringUdpTransport";

    private readonly Socket _socket;

    private readonly SafeSocketHandle _handle;

    private readonly int _descriptor;

    private readonly ConcurrentQueue<Outbound> _out = new();

    private readonly ConcurrentQueue<Held> _ready = new();

    private readonly System.Threading.Lock _gate = new();

    private readonly ManualResetEventSlim _started = new(false);

    private readonly Held[] _checked = new Held[Buffers];

    private Thread? _thread;

    private IoUringRing? _ring;

    private byte* _message;

    private byte* _pool;

    private int[]? _poolFree;

    private int _poolCount;

    private int _checkedCount;

    private int _readyCount;

    private int _stop;

    private Exception? _fault;

    private int _deferFree;

    private int _directBusy;

    private int _largeRun;

    private int _groState;

    private int[]? _segmentRefs;

    // Large-datagram run that arms receive coalescing. Short handshakes stay one datagram at a time.
    private const int BulkDatagramBytes = 1000;

    private const int BulkRun = 16;

    private int _asleep;

    internal int WakePollsQueued => _ring?.WakePollsQueued ?? 0;

    private int _recvArmed;

    private int _needRearm;

    private ReadWait? _waiter;

    private Memory<byte> _waiterBuffer;

    private CancellationTokenRegistration _waiterCancel;

    private CancellationTokenRegistration _finishedWait;

    private LinuxIoUringUdpPort(Socket socket, SafeSocketHandle handle, int descriptor)
    {
        _socket = socket;
        _handle = handle;
        _descriptor = descriptor;
    }

    internal bool HasBuffered
    {
        get
        {
            if (Volatile.Read(ref _readyCount) > 0)
            {
                return true;
            }

            // A ring completion is buffered data only after it is parsed.
            Reap();
            return Volatile.Read(ref _readyCount) > 0;
        }
    }

    internal static LinuxIoUringUdpPort? TryStart(Socket socket)
    {
        if (!LinuxIoUringProbe.TryProbeUdp())
        {
            return null;
        }

        SafeSocketHandle handle;
        try
        {
            handle = socket.SafeHandle;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }

        bool added = false;
        try
        {
            handle.DangerousAddRef(ref added);
            if (!added)
            {
                return null;
            }

            // The descriptor is the socket handle. AddRef above keeps it alive for the ring lease.
            long raw = socket.Handle.ToInt64();
            if (raw <= 0 || raw > int.MaxValue)
            {
                handle.DangerousRelease();
                return null;
            }

            var port = new LinuxIoUringUdpPort(socket, handle, (int)raw);
            if (!port.Start())
            {
                port.Dispose();
                return null;
            }

            return port;
        }
        catch (ObjectDisposedException)
        {
            if (added)
            {
                handle.DangerousRelease();
            }

            return null;
        }
    }

    internal ValueTask<LinuxIoUringDatagram> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<LinuxIoUringDatagram>(cancellationToken);
        }

        Reap();
        lock (_gate)
        {
            if (_stop != 0)
            {
                return ValueTask.FromException<LinuxIoUringDatagram>(new ObjectDisposedException(TransportName));
            }

            if (TryTake(buffer.Span, out LinuxIoUringDatagram immediate))
            {
                return new ValueTask<LinuxIoUringDatagram>(immediate);
            }

            var signal = new ReadWait();
            _waiter = signal;
            _waiterBuffer = buffer;
            _waiterCancel = cancellationToken.UnsafeRegister(static state => ((LinuxIoUringUdpPort)state!).CancelWait(), this);
            return new ValueTask<LinuxIoUringDatagram>(signal, signal.Version);
        }
    }

    internal ValueTask<int> SendBatchAsync(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint destination, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<int>(cancellationToken);
        }

        int count = datagrams.Length;
        if (count == 0)
        {
            return new ValueTask<int>(0);
        }

        if (Volatile.Read(ref _stop) != 0)
        {
            return ValueTask.FromException<int>(new ObjectDisposedException(TransportName));
        }

        // Send on this thread when no send is queued on the ring.
        if (Volatile.Read(ref _directBusy) == 0 && _out.IsEmpty && _batches.IsEmpty && Interlocked.CompareExchange(ref _directBusy, 1, 0) == 0)
        {
            try
            {
                if (TryDirectSend(datagrams, destination, out int sent, out int directBytes) && sent == count)
                {
                    return new ValueTask<int>(directBytes);
                }

                if (sent > 0)
                {
                    return QueueSend(datagrams.Slice(sent), destination, directBytes);
                }
            }
            catch (ObjectDisposedException)
            {
                return ValueTask.FromException<int>(new ObjectDisposedException(TransportName));
            }
            finally
            {
                Volatile.Write(ref _directBusy, 0);
            }
        }

        return QueueSend(datagrams, destination, 0);
    }

    private bool TryDirectSend(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint destination, out int sent, out int bytes)
    {
        sent = 0;
        bytes = 0;
        bool segment = UdpOffloadBatch.SegmentEnabled(destination.AddressFamily);
        while (sent < datagrams.Length)
        {
            int n = Math.Min(DirectBatch, datagrams.Length - sent);
            if (!LinuxUdp.Send(_socket, datagrams.Slice(sent, n), destination, segment, out int got, out int chunk) || got <= 0)
            {
                return sent > 0;
            }

            sent += got;
            bytes += chunk;
            if (got < n)
            {
                return true;
            }
        }

        return true;
    }

    private ValueTask<int> QueueSend(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint destination, int already)
    {
        int count = datagrams.Length;
        if (count == 0)
        {
            return new ValueTask<int>(already);
        }

        if (!TryRent(count, out Outbound? outbound) || outbound == null)
        {
            return ValueTask.FromException<int>(new IOException("The io_uring send pool is exhausted."));
        }

        try
        {
            ReadOnlySpan<ReadOnlyMemory<byte>> items = datagrams.Span;
            for (int i = 0; i < count; i++)
            {
                if (items[i].Length > MaxPayload || !WriteFrame(outbound.Frame(i), destination, items[i].Span))
                {
                    outbound.ReleaseUnused();
                    return ValueTask.FromException<int>(new IOException("A datagram does not fit in one io_uring send."));
                }
            }
        }
        catch
        {
            outbound.ReleaseUnused();
            throw;
        }

        var signal = new LinuxIoUringEngine.IoSignal();
        outbound.Signal = signal;
        outbound.Remaining = count;
        int bytes = 0;
        ReadOnlySpan<ReadOnlyMemory<byte>> sized = datagrams.Span;
        for (int i = 0; i < count; i++)
        {
            bytes += sized[i].Length;
        }

        outbound.Bytes = already + bytes;
        _out.Enqueue(outbound);
        Wake();
        return new ValueTask<int>(signal, signal.Version);
    }

    internal int ReceiveQueued(int limit)
    {
        if (limit <= 0 || _stop != 0)
        {
            return 0;
        }

        Reap();
        lock (_gate)
        {
            ReleaseChecked();
            int taken = 0;
            while (taken < limit && _ready.TryDequeue(out Held held))
            {
                Interlocked.Decrement(ref _readyCount);
                _checked[taken++] = held;
            }

            _checkedCount = taken;
            return taken;
        }
    }

    internal void ReleaseQueued()
    {
        lock (_gate)
        {
            ReleaseChecked();
            if (_deferFree != 0)
            {
                ReleaseRing();
            }
        }
    }

    internal ReadOnlySpan<byte> QueuedDatagram(int index)
    {
        IoUringRing? ring = _ring;
        ObjectDisposedException.ThrowIf(ring == null, this);

        Held held = _checked[index];
        return new ReadOnlySpan<byte>(ring.BufferAddress(held.Bid) + held.Offset, held.Length);
    }

    internal IPEndPoint QueuedRemote(int index)
    {
        return _checked[index].Remote;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _stop, 1) != 0)
        {
            return;
        }

        WakeForStop();
        if (_thread is not null && _thread != Thread.CurrentThread)
        {
            _thread.Join();
        }

        Abandon();
        CancelWait();
        lock (_gate)
        {
            // A caller that already holds a batch releases that slab.
            if (_checkedCount == 0)
            {
                ReleaseRing();
            }
            else
            {
                _deferFree = 1;
            }
        }

        _started.Dispose();
        _handle.DangerousRelease();
        _ = _socket;
    }

    private bool Start()
    {
        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = "titanium-uring-udp",
        };
        _thread.Start();
        // The ring thread has no caller token yet. None records that this wait is not cancellable.
        _started.Wait(CancellationToken.None);
        return _ring != null;
    }

    private void Run()
    {
        try
        {
            _ring = IoUringRing.TryCreate(256, Buffers, BufferBytes, 1, out _);
            if (_ring != null)
            {
                _message = (byte*)NativeMemory.AlignedAlloc(LinuxIoUringNative.Page, LinuxIoUringNative.Page);
                new Span<byte>(_message, 256).Clear();
                *(uint*)(_message + 8) = NameReserve;
                *(ulong*)(_message + 32) = (ulong)(_message + 128);
                *(ulong*)(_message + 40) = ControlReserve;
                _pool = (byte*)NativeMemory.AlignedAlloc((nuint)PoolFrames * FrameBytes, LinuxIoUringNative.Page);
                _segmentRefs = new int[_ring.BufferCount];
                _poolFree = new int[PoolFrames];
                for (int i = 0; i < PoolFrames; i++)
                {
                    _poolFree[i] = i;
                }

                _poolCount = PoolFrames;
            }
        }
        catch (OutOfMemoryException)
        {
            _ring?.Dispose();
            _ring = null;
        }
        finally
        {
            _started.Set();
        }

        if (_ring == null)
        {
            return;
        }

        try
        {
            ArmRecv();
            Loop();
        }
        catch (Exception ex)
        {
            _fault = ex;
        }
        finally
        {
            // The disposer closes the ring after Join. Freeing these slabs here races a completion that is still in the kernel.
            Abandon();
        }
    }

    private void Loop()
    {
        _ring!.EnsureWake();
        while (Volatile.Read(ref _stop) == 0)
        {
            bool queued = DrainSends();
            if (Volatile.Read(ref _needRearm) != 0 && Volatile.Read(ref _recvArmed) == 0)
            {
                ArmRecv();
                queued = true;
            }

            Reap();
            if (WaitIdle(queued))
            {
                continue;
            }

            if (_ring.PendingSubmissions > 0)
            {
                _ = _ring.Submit(0, false);
            }
        }
    }

    private bool WaitIdle(bool queued)
    {
        if (queued || Pending())
        {
            return false;
        }

        // The wake poll is submitted before the stop check, so a later eventfd write completes a poll that is already
        // in the kernel. A count-0 IORING_OP_TIMEOUT in this enter does not return when that poll completes.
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
        // -ETIME leaves the multishot level poll armed. Disarming it queues a duplicate wake on every idle wait.
        // -EINVAL means this enter was rejected, so a poll it was supposed to publish is not in the kernel.
        if (!IoUringRing.IdleWaitLeftWakeArmed(entered))
        {
            _ring.DisarmWake();
        }

        Volatile.Write(ref _asleep, 0);
        Reap();
        return true;
    }

    private bool Pending()
    {
        return !_out.IsEmpty || Volatile.Read(ref _needRearm) != 0;
    }

    private bool DrainSends()
    {
        bool any = false;
        int guard = 0;
        while (guard++ < 32 && _out.TryDequeue(out Outbound? outbound))
        {
            any = true;
            for (int i = outbound.Armed; i < outbound.Count; i++)
            {
                byte* sqe = _ring!.Prepare();
                if (sqe == null)
                {
                    _out.Enqueue(outbound);
                    return true;
                }

                LinuxIoUringNative.PrepareSendMsg(sqe, _descriptor, outbound.Frame(i), LinuxIoUringNative.Pack(LinuxIoUringNative.KindSendMsg, i, outbound.Id));
                outbound.Armed = i + 1;
            }
        }

        return any;
    }

    private void ArmRecv()
    {
        if (_ring == null || _message == null)
        {
            return;
        }

        byte* sqe = _ring.Prepare();
        if (sqe == null)
        {
            Volatile.Write(ref _needRearm, 1);
            return;
        }

        LinuxIoUringNative.PrepareRecvMsg(sqe, _descriptor, _message, _ring.Group, LinuxIoUringNative.Pack(LinuxIoUringNative.KindRecvMsg, 1, 1));
        Volatile.Write(ref _recvArmed, 1);
        Volatile.Write(ref _needRearm, 0);
    }

    private void Reap()
    {
        IoUringRing? ring = _ring;
        if (ring == null)
        {
            return;
        }

        CancellationTokenRegistration finishedWait = default;
        lock (_gate)
        {
            while (ring.TryRead(out ulong userData, out int result, out uint flags))
            {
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

                if (kind == LinuxIoUringNative.KindSendMsg)
                {
                    OnSend(id, generation, result);
                    continue;
                }

                if (kind != LinuxIoUringNative.KindRecvMsg)
                {
                    continue;
                }

                AcceptRecv(ring, result, flags);
            }

            finishedWait = _finishedWait;
            _finishedWait = default;
        }

        // Unregister outside the gate. Dispose waits for a callback that takes _gate, so doing it here deadlocks the reactor.
        finishedWait.Dispose();

        if (Volatile.Read(ref _needRearm) != 0)
        {
            Wake();
        }
    }

    private void AcceptRecv(IoUringRing ring, int result, uint flags)
    {
        bool more = (flags & LinuxIoUringNative.CqeMore) != 0;
        if (!more)
        {
            Volatile.Write(ref _recvArmed, 0);
            Volatile.Write(ref _needRearm, 1);
        }

        if (result == -LinuxIoUringNative.Enobufs)
        {
            Volatile.Write(ref _needRearm, 1);
            return;
        }

        if (result < 0 || (flags & LinuxIoUringNative.CqeBuffer) == 0)
        {
            if (result < 0 && result != -LinuxIoUringNative.Ecanceled)
            {
                FailWait(result);
            }

            return;
        }

        ushort bid = (ushort)(flags >> LinuxIoUringNative.CqeBufferShift);
        if (!TrySlice(ring.BufferAddress(bid), out int offset, out int length, out int segment, out IPEndPoint? remote) || remote == null || length <= 0)
        {
            ring.Recycle(bid);
            return;
        }

        AcceptSlices(bid, offset, length, segment, remote);
    }

    private void OnSend(int batch, int index, int result)
    {
        if (!_batches.TryGetValue(batch, out Outbound? outbound))
        {
            return;
        }

        _ = index;
        // EMSGSIZE (90) does not fail the rest of the batch.
        if (result < 0 && result != -90 && outbound.Fault == null)
        {
            var socketEx = new SocketException(-result);
            outbound.Fault = new IOException("Unable to send the datagram: " + socketEx.Message + ".", socketEx);
        }

        if (Interlocked.Decrement(ref outbound.Remaining) == 0)
        {
            _batches.TryRemove(batch, out _);
            if (outbound.Fault != null)
            {
                outbound.Signal?.Fail(outbound.Fault);
            }
            else
            {
                outbound.Signal?.Succeed(outbound.Bytes);
            }

            outbound.ReleaseUnused();
        }
    }

    private static bool TrySlice(byte* buffer, out int offset, out int length, out int segment, out IPEndPoint? remote)
    {
        offset = PayloadOffset;
        segment = 0;
        uint payload = *(uint*)(buffer + 8);
        uint name = *(uint*)buffer;
        uint control = *(uint*)(buffer + 4);
        length = payload > 0 && offset + payload <= BufferBytes ? (int)payload : 0;
        remote = null;
        if (length <= 0)
        {
            return false;
        }

        if (control > 0)
        {
            int controlBytes = control > ControlReserve ? ControlReserve : (int)control;
            segment = LinuxUdp.GroSegmentSize(buffer + RecvHeaderBytes + NameReserve, controlBytes);
            if (segment < 8 || length / segment > 128)
            {
                segment = 0;
            }
        }

        int nameBytes = name > NameReserve ? NameReserve : (int)name;
        remote = ReadRemote(buffer + RecvHeaderBytes, nameBytes);
        return true;
    }

    private void AcceptSlices(ushort bid, int offset, int length, int segment, IPEndPoint remote)
    {
        int pieces = SliceCount(bid, length, segment);

        bool deliverFirst = _waiter != null && _ready.IsEmpty;
        int cursor = 0;
        for (int i = 0; i < pieces; i++)
        {
            int remain = length - cursor;
            int size = segment > 0 && segment < remain ? segment : remain;
            var held = new Held(bid, offset + cursor, size, remote);
            cursor += size;
            NoteBulk(size);
            if (deliverFirst && i == 0)
            {
                Deliver(held);
                continue;
            }

            _ready.Enqueue(held);
            Interlocked.Increment(ref _readyCount);
        }

        if (!deliverFirst && _waiter != null && TryTake(_waiterBuffer.Span, out LinuxIoUringDatagram datagram))
        {
            CompleteWait(datagram);
        }
    }

    private int SliceCount(ushort bid, int length, int segment)
    {
        if (segment <= 0 || segment >= length)
        {
            return 1;
        }

        int pieces = length / segment;
        if (length % segment != 0)
        {
            pieces++;
        }

        int[]? refs = _segmentRefs;
        if (refs != null && bid < refs.Length)
        {
            refs[bid] = pieces;
        }

        return pieces;
    }

    private void NoteBulk(int length)
    {
        if (_groState != 0)
        {
            return;
        }

        if (length < BulkDatagramBytes)
        {
            _largeRun = 0;
            return;
        }

        if (++_largeRun < BulkRun)
        {
            return;
        }

        _groState = UdpOffloadBatch.TryEnableGro(_socket) ? 1 : 2;
    }

    private void ReleaseSlice(ushort bid)
    {
        int[]? refs = _segmentRefs;
        if (refs != null && bid < refs.Length)
        {
            int left = refs[bid];
            if (left > 1)
            {
                refs[bid] = left - 1;
                return;
            }

            if (left == 1)
            {
                refs[bid] = 0;
            }
        }

        _ring?.Recycle(bid);
    }

    private static IPEndPoint ReadRemote(byte* name, int length)
    {
        if (length < 4)
        {
            return new IPEndPoint(IPAddress.Any, 0);
        }

        short family = *(short*)name;
        int port = (name[2] << 8) | name[3];
        if (family == 2 && length >= 8)
        {
            return new IPEndPoint(new IPAddress(new ReadOnlySpan<byte>(name + 4, 4)), port);
        }

        if (family == 10 && length >= 24)
        {
            long scope = length >= 28 ? *(uint*)(name + 24) : 0;
            return new IPEndPoint(new IPAddress(new ReadOnlySpan<byte>(name + 8, 16), scope), port);
        }

        return new IPEndPoint(IPAddress.Any, port);
    }

    private void Deliver(Held held)
    {
        Span<byte> dest = _waiterBuffer.Span;
        int n = Math.Min(dest.Length, held.Length);
        new ReadOnlySpan<byte>(_ring!.BufferAddress(held.Bid) + held.Offset, n).CopyTo(dest);
        ReleaseSlice(held.Bid);
        CompleteWait(new LinuxIoUringDatagram(n, held.Remote));
    }

    private bool TryTake(Span<byte> dest, out LinuxIoUringDatagram datagram)
    {
        if (!_ready.TryDequeue(out Held held))
        {
            datagram = default;
            return false;
        }

        Interlocked.Decrement(ref _readyCount);
        int n = Math.Min(dest.Length, held.Length);
        new ReadOnlySpan<byte>(_ring!.BufferAddress(held.Bid) + held.Offset, n).CopyTo(dest);
        ReleaseSlice(held.Bid);
        datagram = new LinuxIoUringDatagram(n, held.Remote);
        return true;
    }

    private void CompleteWait(LinuxIoUringDatagram datagram)
    {
        ReadWait? signal = _waiter;
        _waiter = null;
        _waiterBuffer = default;
        CancellationTokenRegistration cancel = _waiterCancel;
        _waiterCancel = default;
        signal?.Succeed(datagram);
        _finishedWait = cancel;
    }

    private void FailWait(int result)
    {
        ReadWait? signal = _waiter;
        _waiter = null;
        CancellationTokenRegistration cancel = _waiterCancel;
        _waiterCancel = default;
        var socketEx = new SocketException(-result);
        signal?.Fail(new IOException("Unable to receive the datagram: " + socketEx.Message + ".", socketEx));
        _finishedWait = cancel;
    }

    private void CancelWait()
    {
        ReadWait? signal;
        CancellationTokenRegistration cancel;
        lock (_gate)
        {
            signal = _waiter;
            _waiter = null;
            cancel = _waiterCancel;
            _waiterCancel = default;
        }

        signal?.Fail(new OperationCanceledException());
        cancel.Dispose();
    }

    private bool TryRent(int count, out Outbound? outbound)
    {
        int id = Interlocked.Increment(ref _nextBatch);
        lock (_gate)
        {
            if (_pool != null && _poolFree != null && _poolCount >= count)
            {
                var slots = new int[count];
                for (int i = 0; i < count; i++)
                {
                    slots[i] = _poolFree[--_poolCount];
                }

                outbound = new Outbound(id, _pool, slots, temporary: false, this);
                _batches[id] = outbound;
                return true;
            }
        }

        try
        {
            byte* slab = (byte*)NativeMemory.Alloc((nuint)count * FrameBytes);
            var only = new int[count];
            for (int i = 0; i < count; i++)
            {
                only[i] = i;
            }

            outbound = new Outbound(id, slab, only, temporary: true, this);
            _batches[id] = outbound;
            return true;
        }
        catch (OutOfMemoryException)
        {
            outbound = null;
            return false;
        }
    }

    private static bool WriteFrame(byte* frame, IPEndPoint destination, ReadOnlySpan<byte> payload)
    {
        new Span<byte>(frame, PayloadAt + payload.Length).Clear();
        byte* name = frame + 80;
        int nameLength = WriteName(name, destination);
        byte* vector = frame + 64;
        byte* data = frame + PayloadAt;
        payload.CopyTo(new Span<byte>(data, payload.Length));
        *(ulong*)vector = (ulong)data;
        *(ulong*)(vector + 8) = (ulong)payload.Length;
        *(ulong*)frame = (ulong)name;
        *(uint*)(frame + 8) = (uint)nameLength;
        *(ulong*)(frame + 16) = (ulong)vector;
        *(ulong*)(frame + 24) = 1;
        return true;
    }

    private static int WriteName(byte* name, IPEndPoint destination)
    {
        int port = destination.Port;
        name[2] = (byte)(port >> 8);
        name[3] = (byte)port;
        if (destination.AddressFamily == AddressFamily.InterNetwork)
        {
            *(short*)name = 2;
            destination.Address.TryWriteBytes(new Span<byte>(name + 4, 4), out _);
            return 16;
        }

        *(short*)name = 10;
        destination.Address.TryWriteBytes(new Span<byte>(name + 8, 16), out _);
        *(uint*)(name + 24) = (uint)destination.Address.ScopeId;
        return 28;
    }

    private void Wake()
    {
        // A sender that arrives during the wait gap either pokes the ring or is observed.
        if (Interlocked.Exchange(ref _asleep, 0) == 1)
        {
            _ring?.Poke();
        }
    }

    private void WakeForStop()
    {
        // Always write the eventfd. Gating the poke on _asleep misses the window after the stop check and before io_uring_enter.
        Volatile.Write(ref _asleep, 0);
        _ring?.Poke();
    }

    private void ReleaseRing()
    {
        IoUringRing? ring = _ring;
        _ring = null;
        ring?.Dispose();
        FreeScratch();
    }

    private void FreeScratch()
    {
        if (_message != null)
        {
            NativeMemory.AlignedFree(_message);
            _message = null;
        }

        if (_pool != null)
        {
            NativeMemory.AlignedFree(_pool);
            _pool = null;
        }
    }

    private void Abandon()
    {
        Exception closed = _fault ?? new ObjectDisposedException(TransportName);
        while (_out.TryDequeue(out Outbound? queued))
        {
            if (queued != null && _batches.TryRemove(queued.Id, out _))
            {
                queued.Signal?.Fail(closed);
                queued.ReleaseUnused();
            }
        }

        foreach (var pair in _batches)
        {
            if (_batches.TryRemove(pair.Key, out Outbound? outbound) && outbound != null)
            {
                outbound.Signal?.Fail(closed);
                outbound.ReleaseUnused();
            }
        }

        CancelWait();
        lock (_gate)
        {
            while (_ready.TryDequeue(out Held held))
            {
                Interlocked.Decrement(ref _readyCount);
                ReleaseSlice(held.Bid);
            }
        }
    }

    private void ReleaseChecked()
    {
        for (int i = 0; i < _checkedCount; i++)
        {
            ReleaseSlice(_checked[i].Bid);
        }

        _checkedCount = 0;
    }

    private readonly ConcurrentDictionary<int, Outbound> _batches = new();

    private int _nextBatch;

    private readonly struct Held
    {
        internal Held(ushort bid, int offset, int length, IPEndPoint remote)
        {
            Bid = bid;
            Offset = offset;
            Length = length;
            Remote = remote;
        }

        internal ushort Bid { get; }

        internal int Offset { get; }

        internal int Length { get; }

        internal IPEndPoint Remote { get; }
    }

    private sealed class Outbound
    {
        private readonly byte* _slab;

        private readonly int[] _slots;

        private readonly bool _temporary;

        private readonly LinuxIoUringUdpPort _port;

        internal Outbound(int id, byte* slab, int[] slots, bool temporary, LinuxIoUringUdpPort port)
        {
            Id = id;
            _slab = slab;
            _slots = slots;
            _temporary = temporary;
            _port = port;
            Count = slots.Length;
        }

        internal int Id { get; }

        internal int Count { get; }

        internal int Remaining;

        internal int Bytes;

        internal int Armed;

        internal LinuxIoUringEngine.IoSignal? Signal { get; set; }

        internal Exception? Fault { get; set; }

        private int _released;

        internal byte* Frame(int index)
        {
            if (_temporary)
            {
                return _slab + (index * FrameBytes);
            }

            return _port._pool + (_slots[index] * FrameBytes);
        }

        internal void ReleaseUnused()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
            {
                return;
            }

            if (_temporary)
            {
                NativeMemory.Free(_slab);
                return;
            }

            lock (_port._gate)
            {
                for (int i = 0; i < _slots.Length; i++)
                {
                    _port._poolFree![_port._poolCount++] = _slots[i];
                }
            }
        }
    }

    private sealed class ReadWait : IValueTaskSource<LinuxIoUringDatagram>
    {
        private readonly LinuxIoUringEngine.IoSignal _inner = new();

        private LinuxIoUringDatagram _datagram;

        internal short Version => _inner.Version;

        internal void Succeed(LinuxIoUringDatagram datagram)
        {
            _datagram = datagram;
            _inner.Succeed(datagram.Count);
        }

        internal void Fail(Exception error)
        {
            _inner.Fail(error);
        }

        public LinuxIoUringDatagram GetResult(short token)
        {
            _ = _inner.GetResult(token);
            return _datagram;
        }

        public ValueTaskSourceStatus GetStatus(short token)
        {
            return _inner.GetStatus(token);
        }

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            _inner.OnCompleted(continuation, state, token, flags);
        }
    }
}

/// <summary>One datagram copied out of an <c>io_uring</c> provided buffer.</summary>
internal readonly struct LinuxIoUringDatagram
{
    internal LinuxIoUringDatagram(int count, IPEndPoint remote)
    {
        Count = count;
        Remote = remote;
    }

    internal int Count { get; }

    internal IPEndPoint? Remote { get; }
}
