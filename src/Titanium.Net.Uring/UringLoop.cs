using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace Titanium.Net.Uring;

/// <summary>
/// One ring and the thread that drives it. Callers on any thread stage work under a short lock and wake the loop only when it is parked. The loop turns
/// everything staged since its last turn into submission entries, makes one <c>io_uring_enter</c> that submits them and waits, and completes whatever
/// the kernel finished. Only this thread touches the ring, which is what lets the ring use a single issuer and deferred task work.
/// </summary>
#pragma warning disable CA1001 // The ready event lives as long as the loop thread, which lives as long as the process.
internal sealed unsafe class UringLoop
#pragma warning restore CA1001
{
    private const uint SqEntries = 1024;

    private const uint CqEntries = 4096;

    private const int SmallSlotSize = 4096;

    // The registered memory counts against the locked-memory limit (8 MiB by default for an ordinary user), so it stays small; a write that finds no free slot
    // is sent from a pinned array instead.
    private const int SmallSlotCount = 64;

    private const int LargeSlotSize = 32768;

    private const int LargeSlotCount = 16;

    private const int RecvBufferSize = 16384;

    private const int RecvBufferCount = 128;

    private const ushort BufferGroup = 1;

    internal const ulong WakeId = 1;

    private const ulong IgnoreId = 2;

    private const ulong FirstId = 16;

    private const int SweepMilliseconds = 250;

    private const int DrainLimitMilliseconds = 5000;

    internal readonly object Gate = new();

    private readonly Thread _thread;

    private readonly ManualResetEventSlim _ready = new(false);

    private readonly List<UringConnection> _live = new();

    private readonly List<object?> _table = new();

    private readonly Stack<int> _freeIds = new();

    private readonly Stack<int> _freeSmall = new();

    private readonly Stack<int> _freeLarge = new();

    private List<object> _staged = new();

    private List<object> _work = new();

    private readonly List<RecvOp> _retry = new();

    private bool _parked;

    private int _stop;

    private Exception? _initError;

    private int _ring = -1;

    private int _eventFd = -1;

    private nint _sqMap;

    private nuint _sqMapSize;

    private nint _cqMap;

    private nuint _cqMapSize;

    private nint _sqesMap;

    private nuint _sqesSize;

    private bool _singleMap;

    private uint* _sqHead;

    private uint* _sqTail;

    private uint _sqMask;

    private uint _sqEntries;

    private uint* _sqArray;

    private UringNative.Sqe* _sqes;

    private uint* _cqHead;

    private uint* _cqTail;

    private uint _cqMask;

    private UringNative.Cqe* _cqes;

    private uint _sqLocalTail;

    private byte* _sendSlab;

    private nuint _sendSlabSize;

    private byte* _recvSlab;

    private byte* _bufferRing;

    private uint _bufferTail;

    private ulong* _wakeBuffer;

    private bool _fixedSend;

    private long _nextSweep;

    private int _index;

    internal UringLoop(int index)
    {
        _index = index;
        _thread = new Thread(Run) { IsBackground = true, Name = "Titanium.Uring-" + index };
    }

    internal bool FixedSend => _fixedSend;

    /// <summary>What the kernel answered when asked to send from a registered buffer: 1 means it did, a negative number is an errno.</summary>
    internal int ProbeResult { get; private set; }

    internal bool Faulted => _initError != null;

    internal Exception? InitError => _initError;

    internal long Turns;

    internal long Enters;

    internal void Start()
    {
        _thread.Start();
    }

    internal bool WaitReady(int milliseconds)
    {
        return _ready.Wait(milliseconds) && _initError == null;
    }

    internal void Stop()
    {
        Volatile.Write(ref _stop, 1);
        Wake();
    }

    internal bool Join(int milliseconds)
    {
        return _thread.Join(milliseconds);
    }

    /// <summary>Stages one item and wakes the loop when it is parked. Safe from any thread.</summary>
    internal void Stage(object item)
    {
        bool wake;
        lock (Gate)
        {
            _staged.Add(item);
            wake = _parked;
            _parked = false;
        }

        if (wake)
        {
            Wake();
        }
    }

    internal void Register(UringConnection connection)
    {
        lock (Gate)
        {
            _live.Add(connection);
        }
    }

    /// <summary>Stages one item while the caller already holds <see cref="Gate"/>. Returns true when the loop must be woken after the lock is released.</summary>
    internal bool StageLocked(object item)
    {
        _staged.Add(item);
        bool wake = _parked;
        _parked = false;
        return wake;
    }

    internal void Rearm(AcceptState accept)
    {
        PrepareAccept(accept);
    }

    internal void Wake()
    {
        ulong one = 1;
        _ = UringNative.Write(_eventFd, &one, 8);
    }

    // ---- setup -------------------------------------------------------------------------------------------------------------------------------

    private void Init()
    {
        if (UringEngine.SimulateRingFailure)
        {
            throw new InvalidOperationException("io_uring_setup refused (simulated).");
        }

        UringNative.Params parameters = default;
        parameters.Flags = UringNative.SetupClamp | UringNative.SetupCqSize | UringNative.SetupSubmitAll | UringNative.SetupSingleIssuer | UringNative.SetupDeferTaskrun;
        parameters.CqEntries = CqEntries;
        _ring = UringNative.Setup(SqEntries, ref parameters);
        if (_ring < 0)
        {
            // Older kernels refuse the single issuer and deferred task work flags. The ring still works without them.
            int first = _ring;
            parameters = default;
            parameters.Flags = UringNative.SetupClamp | UringNative.SetupCqSize | UringNative.SetupSubmitAll;
            parameters.CqEntries = CqEntries;
            _ring = UringNative.Setup(SqEntries, ref parameters);
            if (_ring < 0)
            {
                throw new InvalidOperationException("io_uring_setup failed with errno " + (-first) + " and then " + (-_ring) + ".");
            }
        }

        _sqEntries = parameters.SqEntries;
        _sqMapSize = parameters.SqOff.Array + parameters.SqEntries * sizeof(uint);
        _cqMapSize = parameters.CqOff.Cqes + parameters.CqEntries * (uint)sizeof(UringNative.Cqe);
        _singleMap = (parameters.Features & UringNative.FeatSingleMmap) != 0;
        if (_singleMap)
        {
            nuint larger = Math.Max(_sqMapSize, _cqMapSize);
            _sqMapSize = larger;
            _cqMapSize = larger;
        }

        _sqMap = UringNative.Map(_sqMapSize, UringNative.OffSqRing, _ring);
        if (_sqMap == 0)
        {
            throw new InvalidOperationException("mmap of the submission ring failed.");
        }

        _cqMap = _singleMap ? _sqMap : UringNative.Map(_cqMapSize, UringNative.OffCqRing, _ring);
        if (_cqMap == 0)
        {
            throw new InvalidOperationException("mmap of the completion ring failed.");
        }

        _sqesSize = parameters.SqEntries * (nuint)sizeof(UringNative.Sqe);
        _sqesMap = UringNative.Map(_sqesSize, UringNative.OffSqes, _ring);
        if (_sqesMap == 0)
        {
            throw new InvalidOperationException("mmap of the submission entries failed.");
        }

        byte* sq = (byte*)_sqMap;
        _sqHead = (uint*)(sq + parameters.SqOff.Head);
        _sqTail = (uint*)(sq + parameters.SqOff.Tail);
        _sqMask = *(uint*)(sq + parameters.SqOff.RingMask);
        _sqArray = (uint*)(sq + parameters.SqOff.Array);
        _sqes = (UringNative.Sqe*)_sqesMap;
        for (uint i = 0; i < _sqEntries; i++)
        {
            _sqArray[i] = i;
        }

        byte* cq = (byte*)_cqMap;
        _cqHead = (uint*)(cq + parameters.CqOff.Head);
        _cqTail = (uint*)(cq + parameters.CqOff.Tail);
        _cqMask = *(uint*)(cq + parameters.CqOff.RingMask);
        _cqes = (UringNative.Cqe*)(cq + parameters.CqOff.Cqes);
        _sqLocalTail = *_sqTail;

        // Registered send memory: one slab of small slots then large slots, pinned once with the ring so a send does not pin pages again.
        _sendSlabSize = (nuint)(SmallSlotSize * SmallSlotCount + LargeSlotSize * LargeSlotCount);
        _sendSlab = (byte*)NativeMemory.AlignedAlloc(_sendSlabSize, 4096);
        NativeMemory.Clear(_sendSlab, _sendSlabSize);
        UringNative.IoVec vec = default;
        vec.Base = _sendSlab;
        vec.Length = _sendSlabSize;
        int registered = UringEngine.SimulateRegisterFailure ? -1 : UringNative.Register(_ring, UringNative.RegisterBuffers, &vec, 1);
        if (registered < 0)
        {
            throw new InvalidOperationException("The registered send buffer could not be pinned (errno " + (-registered) + ").");
        }

        for (int i = SmallSlotCount - 1; i >= 0; i--)
        {
            _freeSmall.Push(i);
        }

        for (int i = LargeSlotCount - 1; i >= 0; i--)
        {
            _freeLarge.Push(i);
        }

        // Kernel-provided receive buffers: a connection that is idle holds none, and the kernel picks one when bytes arrive.
        _recvSlab = (byte*)NativeMemory.AlignedAlloc((nuint)(RecvBufferSize * RecvBufferCount), 4096);
        NativeMemory.Clear(_recvSlab, (nuint)(RecvBufferSize * RecvBufferCount));
        _bufferRing = (byte*)NativeMemory.AlignedAlloc((nuint)(RecvBufferCount * 16), 4096);
        NativeMemory.Clear(_bufferRing, (nuint)(RecvBufferCount * 16));
        UringNative.BufReg reg = default;
        reg.RingAddr = (ulong)_bufferRing;
        reg.RingEntries = RecvBufferCount;
        reg.Bgid = BufferGroup;
        int ringRegistered = UringNative.Register(_ring, UringNative.RegisterPbufRing, &reg, 1);
        if (ringRegistered < 0)
        {
            throw new InvalidOperationException("The receive buffer ring could not be registered (errno " + (-ringRegistered) + ").");
        }

        for (int i = 0; i < RecvBufferCount; i++)
        {
            ReturnBuffer(i);
        }

        _eventFd = UringNative.EventFd(0, 0x80000);
        if (_eventFd < 0)
        {
            throw new InvalidOperationException("eventfd failed.");
        }

        _wakeBuffer = (ulong*)NativeMemory.AlignedAlloc(8, 8);
        _fixedSend = ProbeFixedSend();
        ArmWake();
    }

    // A one-shot test of a fixed-buffer send on a connected pair, so the engine knows whether the kernel accepts the flag.
    private bool ProbeFixedSend()
    {
        using Socket listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
        listener.Listen(1);
        using Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect(listener.LocalEndPoint!);
        using Socket server = listener.Accept();
        UringNative.Sqe* sqe = NextSqe();
        sqe->Opcode = (byte)UringNative.OpSend;
        sqe->Fd = (int)client.Handle;
        sqe->Addr = (ulong)_sendSlab;
        sqe->Len = 1;
        sqe->OpFlags = UringNative.MsgNoSignal;
        sqe->IoPrio = UringNative.RecvSendFixedBuf;
        sqe->BufIndex = 0;
        sqe->UserData = IgnoreId + 100;
        Publish();
        int entered = UringNative.Enter(_ring, _sqLocalTail - Volatile.Read(ref *_sqHead), 1, UringNative.EnterGetEvents, null, 0);
        if (entered < 0)
        {
            return false;
        }

        // The enter above waited for one completion, so it is in the queue now. Whatever it says is the answer: a kernel that
        // does not take the flag on a plain send completes the entry with an error, and waiting again would block for ever.
        bool accepted = false;
        uint head = *_cqHead;
        uint tail = Volatile.Read(ref *_cqTail);
        while (head != tail)
        {
            UringNative.Cqe cqe = _cqes[head & _cqMask];
            head++;
            if (cqe.UserData == IgnoreId + 100)
            {
                accepted = cqe.Res == 1;
                ProbeResult = cqe.Res;
            }
        }

        Volatile.Write(ref *_cqHead, head);
        return accepted;
    }

    private void ArmWake()
    {
        UringNative.Sqe* sqe = NextSqe();
        sqe->Opcode = (byte)UringNative.OpRead;
        sqe->Fd = _eventFd;
        sqe->Addr = (ulong)_wakeBuffer;
        sqe->Len = 8;
        sqe->Off = ulong.MaxValue;
        sqe->UserData = WakeId;
    }

    // ---- submission entries ------------------------------------------------------------------------------------------------------------------

    private UringNative.Sqe* NextSqe()
    {
        uint head = Volatile.Read(ref *_sqHead);
        if (_sqLocalTail - head >= _sqEntries)
        {
            // The ring is full: hand what is queued to the kernel now to make room.
            Publish();
            _ = UringNative.Enter(_ring, _sqLocalTail - head, 0, 0, null, 0);
            Enters++;
        }

        UringNative.Sqe* sqe = _sqes + (_sqLocalTail & _sqMask);
        *sqe = default;
        _sqLocalTail++;
        return sqe;
    }

    private void Publish()
    {
        Volatile.Write(ref *_sqTail, _sqLocalTail);
    }

    private ulong NewId(object target)
    {
        int index;
        if (_freeIds.Count > 0)
        {
            index = _freeIds.Pop();
            _table[index] = target;
        }
        else
        {
            index = _table.Count;
            _table.Add(target);
        }

        return (ulong)index + FirstId;
    }

    private void FreeId(ulong id)
    {
        int index = (int)(id - FirstId);
        _table[index] = null;
        _freeIds.Push(index);
    }

    private void ReturnBuffer(int id)
    {
        uint index = _bufferTail & (RecvBufferCount - 1);
        byte* entry = _bufferRing + index * 16;
        *(ulong*)entry = (ulong)(_recvSlab + (long)id * RecvBufferSize);
        *(uint*)(entry + 8) = RecvBufferSize;
        *(ushort*)(entry + 12) = (ushort)id;
        _bufferTail++;
        Volatile.Write(ref *(ushort*)(_bufferRing + 14), (ushort)_bufferTail);
    }

    // ---- send memory -------------------------------------------------------------------------------------------------------------------------

    /// <summary>Takes memory for one send. Caller holds <see cref="Gate"/>.</summary>
    internal SendChunk RentChunk(ReadOnlySpan<byte> data)
    {
        SendChunk chunk = default;
        chunk.Length = data.Length;
        if (data.Length <= SmallSlotSize && _freeSmall.Count > 0)
        {
            int slot = _freeSmall.Pop();
            chunk.Kind = 0;
            chunk.Slot = slot;
            chunk.Ptr = _sendSlab + (long)slot * SmallSlotSize;
        }
        else if (data.Length <= LargeSlotSize && _freeLarge.Count > 0)
        {
            int slot = _freeLarge.Pop();
            chunk.Kind = 1;
            chunk.Slot = slot;
            chunk.Ptr = _sendSlab + (long)SmallSlotSize * SmallSlotCount + (long)slot * LargeSlotSize;
        }
        else
        {
            byte[] array = GC.AllocateUninitializedArray<byte>(data.Length, pinned: true);
            chunk.Kind = 2;
            chunk.Overflow = array;
            chunk.Ptr = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(array));
        }

        data.CopyTo(new Span<byte>(chunk.Ptr, data.Length));
        return chunk;
    }

    private void ReleaseChunk(in SendChunk chunk)
    {
        if (chunk.Kind == 0)
        {
            _freeSmall.Push(chunk.Slot);
        }
        else if (chunk.Kind == 1)
        {
            _freeLarge.Push(chunk.Slot);
        }
    }

    // ---- the loop ----------------------------------------------------------------------------------------------------------------------------

    private void Run()
    {
        try
        {
            Init();
        }
        catch (Exception ex)
        {
            _initError = ex;
            _ready.Set();
            return;
        }

        _ready.Set();
        UringNative.KernelTimespec timeout = default;
        timeout.Nanoseconds = SweepMilliseconds * 1_000_000L;
        UringNative.GetEventsArg argument = default;
        argument.Ts = (ulong)&timeout;
        _nextSweep = Environment.TickCount64 + SweepMilliseconds;
        try
        {
            while (Volatile.Read(ref _stop) == 0)
            {
                Turns++;
                List<object> work;
                lock (Gate)
                {
                    work = _staged;
                    _staged = _work;
                    _work = work;
                }

                for (int i = 0; i < work.Count; i++)
                {
                    Prepare(work[i]);
                }

                work.Clear();
                if (_retry.Count > 0)
                {
                    RecvOp[] again = _retry.ToArray();
                    _retry.Clear();
                    for (int i = 0; i < again.Length; i++)
                    {
                        PrepareRecv(again[i]);
                    }
                }

                bool block;
                lock (Gate)
                {
                    block = _staged.Count == 0 && _retry.Count == 0;
                    if (block)
                    {
                        _parked = true;
                    }
                }

                uint pending = _sqLocalTail - Volatile.Read(ref *_sqHead);
                if (!block && pending == 0)
                {
                    continue;
                }

                Publish();
                int entered;
                if (block)
                {
                    entered = UringNative.Enter(_ring, pending, 1, UringNative.EnterGetEvents | UringNative.EnterExtArg, &argument, (nuint)sizeof(UringNative.GetEventsArg));
                }
                else
                {
                    entered = UringNative.Enter(_ring, pending, 0, UringNative.EnterGetEvents, null, 0);
                }

                Enters++;
                _ = entered;
                if (block)
                {
                    lock (Gate)
                    {
                        _parked = false;
                    }
                }

                Reap();
                if (Environment.TickCount64 >= _nextSweep)
                {
                    Sweep();
                    _nextSweep = Environment.TickCount64 + SweepMilliseconds;
                }
            }
        }
        catch (Exception ex)
        {
            _initError = ex;
        }
        finally
        {
            Teardown();
        }
    }

    private void Teardown()
    {
        UringConnection[] connections;
        lock (Gate)
        {
            connections = _live.ToArray();
        }

        foreach (UringConnection connection in connections)
        {
            connection.FailAll(new ObjectDisposedException(nameof(UringEngine)));
        }

        if (_ring >= 0)
        {
            _ = UringNative.Close(_ring);
            _ring = -1;
        }

        UringNative.Unmap(_sqesMap, _sqesSize);
        if (!_singleMap)
        {
            UringNative.Unmap(_cqMap, _cqMapSize);
        }

        UringNative.Unmap(_sqMap, _sqMapSize);
        if (_eventFd >= 0)
        {
            _ = UringNative.Close(_eventFd);
            _eventFd = -1;
        }
    }

    private void Prepare(object item)
    {
        switch (item)
        {
            case RecvOp recv:
                PrepareRecv(recv);
                break;
            case UringConnection connection:
                PrepareSend(connection);
                break;
            case CancelItem cancel:
                PrepareCancel(cancel.Target, cancel.Generation);
                break;
            case ReleaseItem release:
                ProcessRelease(release.Connection);
                break;
            case AcceptState accept:
                PrepareAccept(accept);
                break;
            case ConnectOp connect:
                PrepareConnect(connect);
                break;
        }
    }

    private void PrepareRecv(RecvOp op)
    {
        UringConnection connection = op.Connection;
        if (op.TokenCancelled)
        {
            op.Fail(new OperationCanceledException());
            return;
        }

        if (Volatile.Read(ref connection.Closing) != 0)
        {
            op.Fail(new ObjectDisposedException(nameof(UringNetworkStream)));
            return;
        }

        UringNative.Sqe* sqe = NextSqe();
        if (op.Poll)
        {
            sqe->Opcode = (byte)UringNative.OpPollAdd;
            sqe->Fd = connection.Fd;
            sqe->OpFlags = UringNative.PollIn;
        }
        else
        {
            sqe->Opcode = (byte)UringNative.OpRecv;
            sqe->Fd = connection.Fd;
            sqe->Flags = UringNative.SqeBufferSelect;
            sqe->BufIndex = BufferGroup;
            sqe->Len = (uint)Math.Min(op.Destination.Length, RecvBufferSize);
        }

        op.Id = NewId(op);
        sqe->UserData = op.Id;
        connection.Inflight++;
    }

    private void PrepareSend(UringConnection connection)
    {
        SendChunk head;
        int sent;
        lock (Gate)
        {
            if (connection.SendQueue.Count == 0)
            {
                connection.SendKicked = false;
                return;
            }

            if (connection.SendInFlight)
            {
                return;
            }

            head = connection.SendQueue.Peek();
            sent = connection.HeadSent;
            connection.SendInFlight = true;
        }

        UringNative.Sqe* sqe = NextSqe();
        sqe->Opcode = (byte)UringNative.OpSend;
        sqe->Fd = connection.Fd;
        sqe->Addr = (ulong)(head.Ptr + sent);
        sqe->Len = (uint)(head.Length - sent);
        sqe->OpFlags = UringNative.MsgNoSignal;
        if (_fixedSend && head.Kind != 2)
        {
            sqe->IoPrio = UringNative.RecvSendFixedBuf;
            sqe->BufIndex = 0;
        }

        connection.SendId = NewId(connection);
        sqe->UserData = connection.SendId;
        connection.Inflight++;
    }

    private void PrepareCancel(object target, int generation = -1)
    {
        if (target is RecvOp stale && generation >= 0 && stale.Generation != generation)
        {
            return;
        }

        ulong id = target switch
        {
            RecvOp recv => recv.Id,
            AcceptState accept => accept.Id,
            ConnectOp connect => connect.Id,
            UringConnection connection => connection.SendId,
            _ => 0,
        };
        if (id == 0 || id >= (ulong)_table.Count + FirstId || !ReferenceEquals(_table[(int)(id - FirstId)], target))
        {
            if (target is AcceptState gone)
            {
                gone.NotifyIdle();
            }

            return;
        }

        UringNative.Sqe* sqe = NextSqe();
        sqe->Opcode = (byte)UringNative.OpAsyncCancel;
        sqe->Fd = -1;
        sqe->Addr = id;
        sqe->UserData = IgnoreId;
    }

    private void PrepareAccept(AcceptState accept)
    {
        if (accept.Stopped)
        {
            accept.NotifyIdle();
            return;
        }

        UringNative.Sqe* sqe = NextSqe();
        sqe->Opcode = (byte)UringNative.OpAccept;
        sqe->Fd = accept.ListenFd;
        sqe->IoPrio = UringNative.AcceptMultishot;
        sqe->OpFlags = UringNative.AcceptCloseOnExec;
        accept.Id = NewId(accept);
        sqe->UserData = accept.Id;
    }

    private void PrepareConnect(ConnectOp connect)
    {
        UringNative.Sqe* sqe = NextSqe();
        sqe->Opcode = (byte)UringNative.OpConnect;
        sqe->Fd = connect.Connection.Fd;
        sqe->Addr = (ulong)connect.Address;
        sqe->Off = (ulong)connect.AddressLength;
        connect.Id = NewId(connect);
        sqe->UserData = connect.Id;
        connect.Connection.Inflight++;
    }

    private void ProcessRelease(UringConnection connection)
    {
        if (connection.ReleaseStarted)
        {
            return;
        }

        connection.ReleaseStarted = true;
        connection.ReleaseTicks = Environment.TickCount64;
        if (connection.Recv.Active)
        {
            PrepareCancel(connection.Recv);
        }

        TryFinalize(connection);
    }

    private void TryFinalize(UringConnection connection)
    {
        if (!connection.ReleaseStarted || connection.Finalized || connection.Inflight != 0)
        {
            return;
        }

        lock (Gate)
        {
            if (connection.SendQueue.Count != 0 || connection.SendInFlight)
            {
                return;
            }

            connection.Finalized = true;
            _live.Remove(connection);
        }

        connection.Finish();
    }

    // ---- completions -------------------------------------------------------------------------------------------------------------------------

    private void Reap()
    {
        uint head = *_cqHead;
        uint tail = Volatile.Read(ref *_cqTail);
        while (head != tail)
        {
            UringNative.Cqe cqe = _cqes[head & _cqMask];
            head++;
            Volatile.Write(ref *_cqHead, head);
            Complete(cqe);
            tail = Volatile.Read(ref *_cqTail);
        }
    }

    private void Complete(in UringNative.Cqe cqe)
    {
        ulong id = cqe.UserData;
        if (id == WakeId)
        {
            // The loop was woken by a caller. The staged work is picked up at the top of the next turn.
            ArmWake();
            return;
        }

        if (id < FirstId)
        {
            return;
        }

        int index = (int)(id - FirstId);
        object? target = index < _table.Count ? _table[index] : null;
        if (target == null)
        {
            return;
        }

        bool more = (cqe.Flags & UringNative.CqeFMore) != 0;
        if (!(target is AcceptState && more))
        {
            FreeId(id);
        }

        switch (target)
        {
            case RecvOp recv:
                CompleteRecv(recv, cqe);
                break;
            case UringConnection connection:
                CompleteSend(connection, cqe.Res);
                break;
            case AcceptState accept:
                accept.OnCompletion(cqe.Res, more, this);
                break;
            case ConnectOp connect:
                connect.Id = 0;
                connect.Connection.Inflight--;
                connect.Complete(cqe.Res);
                TryFinalize(connect.Connection);
                break;
        }
    }

    private void CompleteRecv(RecvOp op, in UringNative.Cqe cqe)
    {
        UringConnection connection = op.Connection;
        op.Id = 0;
        connection.Inflight--;
        int result = cqe.Res;
        if (op.Poll)
        {
            if (result >= 0)
            {
                op.Succeed(0);
            }
            else
            {
                op.Fail(Failure(op, -result));
            }
        }
        else if (result > 0)
        {
            int bufferId = (int)(cqe.Flags >> 16);
            if ((cqe.Flags & UringNative.CqeFBuffer) != 0)
            {
                byte* source = _recvSlab + (long)bufferId * RecvBufferSize;
                new ReadOnlySpan<byte>(source, result).CopyTo(op.Destination.Span);
                ReturnBuffer(bufferId);
            }

            op.Succeed(result);
        }
        else if (result == 0)
        {
            op.Succeed(0);
        }
        else if (-result == UringNative.Enobufs && Volatile.Read(ref connection.Closing) == 0)
        {
            // Every receive buffer was out. Another turn returns them, so try again.
            _retry.Add(op);
        }
        else
        {
            op.Fail(Failure(op, -result));
        }

        TryFinalize(connection);
    }

    private static Exception Failure(RecvOp op, int errno)
    {
        if (errno == UringNative.Ecanceled)
        {
            return op.TokenCancelled
                ? new OperationCanceledException()
                : new ObjectDisposedException(nameof(UringNetworkStream));
        }

        return UringErrors.ToException(errno);
    }

    private void CompleteSend(UringConnection connection, int result)
    {
        bool more;
        System.Threading.Tasks.TaskCompletionSource? room = null;
        connection.SendId = 0;
        connection.Inflight--;
        lock (Gate)
        {
            connection.SendInFlight = false;
            if (connection.SendQueue.Count > 0)
            {
                SendChunk head = connection.SendQueue.Peek();
                if (result > 0)
                {
                    room = connection.TookBytes(result);
                    connection.HeadSent += result;
                    if (connection.HeadSent >= head.Length)
                    {
                        connection.SendQueue.Dequeue();
                        connection.HeadSent = 0;
                        ReleaseChunk(head);
                        Interlocked.Decrement(ref connection.PendingSends);
                    }
                }
                else
                {
                    connection.SendError = result < 0 ? -result : UringErrors.BrokenPipe;
                    while (connection.SendQueue.Count > 0)
                    {
                        ReleaseChunk(connection.SendQueue.Dequeue());
                    }

                    connection.HeadSent = 0;
                    Volatile.Write(ref connection.PendingSends, 0);
                    connection.PendingBytes = 0;
                    room = connection.TookBytes(0);
                }
            }

            more = connection.SendQueue.Count > 0;
            if (!more)
            {
                connection.SendKicked = false;
            }
        }

        _ = room?.TrySetResult();

        if (more)
        {
            PrepareSend(connection);
        }
        else
        {
            TryFinalize(connection);
        }
    }

    private void Sweep()
    {
        UringConnection[] connections;
        lock (Gate)
        {
            connections = _live.ToArray();
        }

        long now = Environment.TickCount64;
        foreach (UringConnection connection in connections)
        {
            if (!connection.ReleaseStarted)
            {
                // The owner closed the socket without telling the engine. Its handle is held open by the ring, so end the operations now.
                if (connection.Handle.IsClosed || connection.OwnerDisposed())
                {
                    Volatile.Write(ref connection.Closing, 1);
                    ProcessRelease(connection);
                }
            }
            else if (!connection.Finalized && now - connection.ReleaseTicks > DrainLimitMilliseconds && connection.SendInFlight)
            {
                // A peer that never reads must not hold the descriptor for ever.
                PrepareCancel(connection);
                connection.ReleaseTicks = now;
            }
        }
    }
}
