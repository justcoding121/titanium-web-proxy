using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Titanium.Quic.UdpOffload;

/// <summary>
/// One <c>io_uring</c> instance. Ring pages come from <c>mmap</c>. Provided buffers and the
/// eventfd scratch come from aligned native allocations, freed only after the ring descriptor is closed.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Major Vulnerability", "S6640:Unsafe code blocks should not be used", Justification = "The ring pages are mmap regions the kernel shares. Offsets stay inside the mapped length.")]
internal sealed unsafe class IoUringRing : IDisposable // NOSONAR S6640 -- mmap ring pages; offsets stay inside the mapped length.
{
    private readonly uint _sqEntries;
    private readonly uint _sqMask;
    private readonly uint _cqMask;
    private readonly int _bufferCount;
    private readonly int _bufferLength;
    private readonly uint _bufferMask;
    private readonly ushort _group;
    private readonly System.Threading.Lock _bufferGate = new();
    private byte* _sq;
    private byte* _cq;
    private byte* _sqes;
    private byte* _buffers;
    private byte* _slab;
    private byte* _eventScratch;
    private nuint _sqBytes;
    private nuint _cqBytes;
    private nuint _sqeBytes;
    private int _sqHeadOffset;
    private int _sqTailOffset;
    private int _cqHeadOffset;
    private int _cqTailOffset;
    private int _cqesOffset;
    private int _descriptor;
    private int _eventDescriptor = -1;
    private uint _pendingTail;
    private uint _publishedTail;
    private uint _cqHead;
    private uint _bufferTail;
    private int _disposed;
    private int _eventArmed;

    private int _wakePollsQueued;

    private int _pokes;

    private byte* _timeoutSpec;

    private byte* _enterTimeout;

    private int _timeoutArmed;

    private readonly int _extArg = 1;

    /// <summary>
    /// Backstop when an eventfd poke does not interrupt <c>io_uring_enter</c>.
    /// A multishot recv stays in the kernel until that enter returns and the cancel is reaped, so the
    /// owned socket descriptor stays visible until then. 100ms is inside the descriptor-close budget.
    /// </summary>
    internal const long IdleEnterTimeoutNanoseconds = 100_000_000;

    /// <summary>
    /// Single issuer, without cooperative task-run. Cooperative task-run does not signal a reactor
    /// blocked in <c>io_uring_enter</c>, so a cross-thread eventfd poke never reaps a dispose cancel
    /// until the idle timeout.
    /// </summary>
    internal static uint RingSetupFlags => LinuxIoUringNative.SetupSingleIssuer;

    internal static (long Seconds, long Nanoseconds) IdleEnterTimeout() => (0, IdleEnterTimeoutNanoseconds);

    private int _pollUnsupported;

    private int _localPages;

    private IoUringRing(int descriptor, uint sqEntries, uint cqMask, int bufferCount, int bufferLength, ushort group)
    {
        _descriptor = descriptor;
        _sqEntries = sqEntries;
        _sqMask = sqEntries - 1;
        _cqMask = cqMask;
        _bufferCount = bufferCount;
        _bufferLength = bufferLength;
        _bufferMask = (uint)bufferCount - 1;
        _group = group;
    }

    internal int Descriptor => _descriptor;

    internal int EventDescriptor => _eventDescriptor;

    internal int BufferCount => _bufferCount;

    internal int BufferLength => _bufferLength;

    internal ushort Group => _group;

    internal int PendingSubmissions => (int)(_pendingTail - _publishedTail);

    /// <summary>Wake polls actually queued. An idle timeout must not increase this.</summary>
    internal int WakePollsQueued => Volatile.Read(ref _wakePollsQueued);

    /// <summary>
    /// True when an idle <c>io_uring_enter</c> left the multishot wake poll in the kernel.
    /// <c>-ETIME</c> is the wait expiring; the level poll stays armed. <c>-EINVAL</c> rejected the enter.
    /// </summary>
    internal static bool IdleWaitLeftWakeArmed(int entered) => entered != -LinuxIoUringNative.Einval;

    internal static IoUringRing? TryCreate(int sqEntries, int bufferCount, int bufferLength, ushort group, out int errno)
    {
        errno = 0;
        if (!OperatingSystem.IsLinux() || sqEntries < 2 || bufferCount < 2 || bufferLength < 1)
        {
            errno = LinuxIoUringNative.Einval;
            return null;
        }

        sqEntries = NextPower(sqEntries);
        bufferCount = NextPower(bufferCount);
        byte* parameters = stackalloc byte[LinuxIoUringNative.ParamsBytes];
        LinuxIoUringNative.WriteParams(parameters, RingSetupFlags);
        int simulated = LinuxIoUringProbe.SimulatedSetupErrno;
        nint setup;
        if (simulated != 0)
        {
            errno = simulated;
            return null;
        }

        setup = LinuxIoUringNative.Syscall((nint)LinuxIoUringNative.SetupNumber, sqEntries, (nint)parameters, 0, 0, 0, 0);
        if (setup < 0)
        {
            errno = LinuxIoUringNative.Errno();
            if (errno == 0)
            {
                errno = LinuxIoUringNative.Enosys;
            }

            return null;
        }

        var ring = new IoUringRing((int)setup, LinuxIoUringNative.ReadU32(parameters), LinuxIoUringNative.ReadU32(parameters + 4) - 1, bufferCount, bufferLength, group);
        if (!ring.MapRings(parameters, out errno) || !ring.CreateBuffers(out errno) || !ring.CreateEvent(out errno))
        {
            ring.Dispose();
            return null;
        }

        return ring;
    }

    /// <summary>
    /// In-process submission queue for dispose tests. No kernel ring is created, so <see cref="Prepare" /> can run on Windows.
    /// </summary>
    internal static IoUringRing CreateLocalForTests()
    {
        const int entries = 8;
        var ring = new IoUringRing(-1, entries, entries - 1, entries, 4096, 1);
        ring._sq = (byte*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(128);
        ring._sqes = (byte*)System.Runtime.InteropServices.NativeMemory.AllocZeroed((nuint)(entries * LinuxIoUringNative.SqeBytes));
        ring._slab = (byte*)System.Runtime.InteropServices.NativeMemory.AlignedAlloc((nuint)(entries * 4096), LinuxIoUringNative.Page);
        new Span<byte>(ring._slab, entries * 4096).Clear();
        ring._localPages = 1;
        return ring;
    }

    internal void ReadPendingSqeForTests(int index, out byte opcode, out ulong address, out uint word28, out ulong userData)
    {
        uint slot = (_publishedTail + (uint)index) & _sqMask;
        byte* sqe = _sqes + (slot * LinuxIoUringNative.SqeBytes);
        opcode = sqe[0];
        address = *(ulong*)(sqe + 16);
        word28 = *(uint*)(sqe + 28);
        userData = *(ulong*)(sqe + 32);
    }

    internal void PostCompletionForTests(ulong userData, int result, uint flags)
    {
        if (_cq == null)
        {
            _cq = (byte*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(512);
            _cqTailOffset = 0;
            _cqHeadOffset = 4;
            _cqesOffset = 64;
        }

        uint tail = Volatile.Read(ref Unsafe.AsRef<uint>(_cq + _cqTailOffset));
        byte* cqe = _cq + _cqesOffset + ((tail & _cqMask) * LinuxIoUringNative.CqeBytes);
        *(ulong*)cqe = userData;
        *(int*)(cqe + 8) = result;
        *(uint*)(cqe + 12) = flags;
        Volatile.Write(ref Unsafe.AsRef<uint>(_cq + _cqTailOffset), tail + 1);
    }

    internal byte* Prepare()
    {
        uint head = Volatile.Read(ref Unsafe.AsRef<uint>(_sq + _sqHeadOffset));
        if (_pendingTail - head >= _sqEntries)
        {
            return null;
        }

        uint index = _pendingTail & _sqMask;
        byte* sqe = _sqes + (index * LinuxIoUringNative.SqeBytes);
        _pendingTail++;
        return sqe;
    }

    internal int Submit(uint minComplete, bool wait)
    {
        uint count = _pendingTail - _publishedTail;
        if (count > 0)
        {
            Volatile.Write(ref Unsafe.AsRef<uint>(_sq + _sqTailOffset), _pendingTail);
            _publishedTail = _pendingTail;
        }
        else if (!wait)
        {
            return 0;
        }

        uint flags = wait ? LinuxIoUringNative.EnterGetEvents : 0;
        byte* arg = stackalloc byte[24];
        nint argSize = 0;
        if (wait && _extArg != 0 && _enterTimeout != null)
        {
            // A lost eventfd poke must not sit in io_uring_enter until a datagram arrives.
            (long seconds, long nanoseconds) = IdleEnterTimeout();
            *(long*)_enterTimeout = seconds;
            *(long*)(_enterTimeout + 8) = nanoseconds;
            *(ulong*)arg = 0;
            *(uint*)(arg + 8) = 0;
            *(uint*)(arg + 12) = 0;
            *(ulong*)(arg + 16) = (ulong)_enterTimeout;
            flags |= LinuxIoUringNative.EnterExtArg;
            argSize = 24;
        }

        while (true)
        {
            nint entered = LinuxIoUringNative.Syscall(
                (nint)LinuxIoUringNative.EnterNumber,
                _descriptor,
                (nint)count,
                (nint)minComplete,
                (nint)flags,
                (nint)(argSize == 0 ? null : arg),
                argSize);
            if (entered >= 0)
            {
                return (int)entered;
            }

            int errno = LinuxIoUringNative.Errno();
            if (errno == LinuxIoUringNative.Eintr)
            {
                count = 0;
                continue;
            }

            // Do not retry this wait with the ext-arg stripped. The kernel has returned EINVAL for the
            // argument and for a bad submission in the same call. Dropping the timeout and calling
            // io_uring_enter again leaves the reactor in io_cqring_wait until a datagram arrives, which
            // is what makes Dispose and the handshake join sit until the test host kills them.
            return errno == 0 ? -1 : -errno;
        }
    }

    internal bool HasCompletion()
    {
        uint tail = Volatile.Read(ref Unsafe.AsRef<uint>(_cq + _cqTailOffset));
        return _cqHead != tail;
    }

    internal bool TryRead(out ulong userData, out int result, out uint flags)
    {
        uint tail = Volatile.Read(ref Unsafe.AsRef<uint>(_cq + _cqTailOffset));
        if (_cqHead == tail)
        {
            userData = 0;
            result = 0;
            flags = 0;
            return false;
        }

        byte* cqe = _cq + _cqesOffset + ((_cqHead & _cqMask) * LinuxIoUringNative.CqeBytes);
        userData = *(ulong*)cqe;
        result = *(int*)(cqe + 8);
        flags = *(uint*)(cqe + 12);
        _cqHead++;
        Volatile.Write(ref Unsafe.AsRef<uint>(_cq + _cqHeadOffset), _cqHead);
        return true;
    }

    internal byte* BufferAddress(ushort bid)
    {
        return _slab + ((uint)bid * (uint)_bufferLength);
    }

    /// <summary>Writes bytes into a provided buffer so a synthetic completion can carry them.</summary>
    internal void WriteBufferForTests(ushort bid, ReadOnlySpan<byte> data)
    {
        data.CopyTo(new Span<byte>(BufferAddress(bid), data.Length));
    }

    internal void Recycle(ushort bid)
    {
        if (_buffers == null || bid >= _bufferCount)
        {
            return;
        }

        lock (_bufferGate)
        {
            uint index = _bufferTail & _bufferMask;
            LinuxIoUringNative.WriteBuffer(_buffers, index, (ulong)BufferAddress(bid), (uint)_bufferLength, bid);
            _bufferTail++;
            Volatile.Write(ref Unsafe.AsRef<ushort>(_buffers + 14), (ushort)_bufferTail);
        }
    }

    /// <summary>
    /// Queues the wake poll when it is not already in the kernel. The submission queue entry stays pending until <see cref="Submit"/>.
    /// A multishot level poll stays armed across wakes. A kernel that rejects it falls back to a oneshot eventfd read.
    /// </summary>
    internal bool EnsureWake()
    {
        if (_eventDescriptor < 0 || Volatile.Read(ref _eventArmed) != 0)
        {
            return Volatile.Read(ref _eventArmed) != 0;
        }

        byte* sqe = Prepare();
        if (sqe == null)
        {
            return false;
        }

        if (_pollUnsupported == 0)
        {
            LinuxIoUringNative.PrepareWakePoll(sqe, _eventDescriptor, LinuxIoUringNative.Pack(LinuxIoUringNative.KindEvent, 0, 0));
        }
        else
        {
            LinuxIoUringNative.PrepareRead(sqe, _eventDescriptor, _eventScratch, 8, LinuxIoUringNative.Pack(LinuxIoUringNative.KindEvent, 0, 0));
        }

        Volatile.Write(ref _eventArmed, 1);
        Interlocked.Increment(ref _wakePollsQueued);
        return true;
    }

    internal void NoteEvent(bool more, int result)
    {
        if (_pollUnsupported == 0 && result < 0 && result != -LinuxIoUringNative.Eagain && result != -LinuxIoUringNative.Eintr)
        {
            _pollUnsupported = 1;
            Volatile.Write(ref _eventArmed, 0);
            return;
        }

        if (!more)
        {
            Volatile.Write(ref _eventArmed, 0);
        }
    }

    /// <summary>
    /// Drops the userspace armed flag after <c>-EINVAL</c> or a wake completion without <c>IORING_CQE_F_MORE</c>.
    /// An idle <c>-ETIME</c> must not come here: the multishot poll is still armed.
    /// </summary>
    internal void DisarmWake()
    {
        Volatile.Write(ref _eventArmed, 0);
    }

    /// <summary>Empties the eventfd counter so a level-triggered poll does not complete again until the next poke.</summary>
    internal void DrainEvent()
    {
        if (_eventDescriptor < 0)
        {
            return;
        }

        byte* buffer = stackalloc byte[8];
        while (true)
        {
            nint read = LinuxEpollNative.Read(_eventDescriptor, buffer, 8);
            if (read > 0)
            {
                continue;
            }

            if (read < 0 && LinuxIoUringNative.Errno() == LinuxIoUringNative.Eintr)
            {
                continue;
            }

            return;
        }
    }

    internal int PokesForTests => Volatile.Read(ref _pokes);

    internal void Poke()
    {
        Interlocked.Increment(ref _pokes);
        if (_eventDescriptor < 0)
        {
            return;
        }

        long value = 1;
        _ = LinuxEpollNative.Write(_eventDescriptor, (byte*)&value, 8);
    }

    /// <summary>
    /// Queues a one-second relative timeout so <c>io_uring_enter</c> returns even when the eventfd read was not armed.
    /// </summary>
    internal bool ArmTimeout()
    {
        if (_timeoutSpec == null || Volatile.Read(ref _timeoutArmed) != 0)
        {
            return false;
        }

        byte* sqe = Prepare();
        if (sqe == null)
        {
            return false;
        }

        *(long*)_timeoutSpec = 1;
        *(long*)(_timeoutSpec + 8) = 0;
        LinuxIoUringNative.PrepareTimeout(sqe, _timeoutSpec, LinuxIoUringNative.Pack(LinuxIoUringNative.KindTimeout, 0, 0));
        Volatile.Write(ref _timeoutArmed, 1);
        return true;
    }

    internal void NoteTimeout()
    {
        Volatile.Write(ref _timeoutArmed, 0);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_descriptor >= 0)
        {
            if (_buffers != null)
            {
                byte* registration = stackalloc byte[LinuxIoUringNative.BufRegBytes];
                LinuxIoUringNative.WriteBufReg(registration, (ulong)_buffers, (uint)_bufferCount, _group);
                _ = LinuxIoUringNative.Syscall((nint)LinuxIoUringNative.RegisterNumber, _descriptor, (nint)LinuxIoUringNative.UnregisterProvideBuffers, (nint)registration, 1, 0, 0);
            }

            _ = LinuxEpollNative.Close(_descriptor);
            _descriptor = -1;
        }

        Unmap();
        FreeNative();
        if (_eventDescriptor >= 0)
        {
            _ = LinuxEpollNative.Close(_eventDescriptor);
            _eventDescriptor = -1;
        }
    }

    private bool MapRings(byte* parameters, out int errno)
    {
        errno = 0;
        _sqHeadOffset = (int)LinuxIoUringNative.ReadU32(parameters + 40);
        _sqTailOffset = (int)LinuxIoUringNative.ReadU32(parameters + 44);
        int sqArray = (int)LinuxIoUringNative.ReadU32(parameters + 64);
        _cqHeadOffset = (int)LinuxIoUringNative.ReadU32(parameters + 80);
        _cqTailOffset = (int)LinuxIoUringNative.ReadU32(parameters + 84);
        _cqesOffset = (int)LinuxIoUringNative.ReadU32(parameters + 100);
        uint features = LinuxIoUringNative.ReadU32(parameters + 20);
        uint sqEntries = LinuxIoUringNative.ReadU32(parameters);
        uint cqEntries = LinuxIoUringNative.ReadU32(parameters + 4);
        if (sqEntries == 0 || cqEntries == 0)
        {
            errno = LinuxIoUringNative.Einval;
            return false;
        }

        _sqBytes = (nuint)(sqArray + (sqEntries * 4));
        _cqBytes = (nuint)(_cqesOffset + (cqEntries * LinuxIoUringNative.CqeBytes));
        _sqeBytes = (nuint)(sqEntries * LinuxIoUringNative.SqeBytes);
        bool single = (features & LinuxIoUringNative.FeatSingleMmap) != 0;
        if (single)
        {
            nuint bytes = _sqBytes > _cqBytes ? _sqBytes : _cqBytes;
            _sq = (byte*)MapShared(bytes, LinuxIoUringNative.OffSqRing);
            _cq = _sq;
            _sqBytes = bytes;
            _cqBytes = bytes;
        }
        else
        {
            _sq = (byte*)MapShared(_sqBytes, LinuxIoUringNative.OffSqRing);
            _cq = (byte*)MapShared(_cqBytes, LinuxIoUringNative.OffCqRing);
        }

        _sqes = (byte*)MapShared(_sqeBytes, LinuxIoUringNative.OffSqes);
        if (_sq == null || _cq == null || _sqes == null)
        {
            errno = LinuxIoUringNative.Enomem;
            return false;
        }

        uint* array = (uint*)(_sq + sqArray);
        for (uint i = 0; i < sqEntries; i++)
        {
            array[i] = i;
        }

        return true;
    }

    private bool CreateBuffers(out int errno)
    {
        errno = 0;
        nuint ringBytes = Align((nuint)(_bufferCount * LinuxIoUringNative.BufBytes));
        nuint slabBytes = Align((nuint)(_bufferCount * (long)_bufferLength));
        _buffers = (byte*)NativeAligned(ringBytes);
        _slab = (byte*)NativeAligned(slabBytes);
        if (_buffers == null || _slab == null)
        {
            errno = LinuxIoUringNative.Enomem;
            return false;
        }

        new Span<byte>(_buffers, (int)ringBytes).Clear();
        for (int i = 0; i < _bufferCount; i++)
        {
            LinuxIoUringNative.WriteBuffer(_buffers, (uint)i, (ulong)(_slab + (i * _bufferLength)), (uint)_bufferLength, (ushort)i);
        }

        _bufferTail = (uint)_bufferCount;
        Volatile.Write(ref Unsafe.AsRef<ushort>(_buffers + 14), (ushort)_bufferTail);
        byte* registration = stackalloc byte[LinuxIoUringNative.BufRegBytes];
        LinuxIoUringNative.WriteBufReg(registration, (ulong)_buffers, (uint)_bufferCount, _group);
        nint registered = LinuxIoUringNative.Syscall((nint)LinuxIoUringNative.RegisterNumber, _descriptor, (nint)LinuxIoUringNative.RegisterProvideBuffers, (nint)registration, 1, 0, 0);
        if (registered < 0)
        {
            errno = LinuxIoUringNative.Errno();
            if (errno == 0)
            {
                errno = LinuxIoUringNative.Einval;
            }

            return false;
        }

        return true;
    }

    private bool CreateEvent(out int errno)
    {
        errno = 0;
        int descriptor = LinuxEpollNative.EventFd(0, LinuxEpollNative.EfdNonBlock | LinuxEpollNative.EfdCloExec);
        if (descriptor < 0)
        {
            errno = LinuxIoUringNative.Errno();
            return false;
        }

        _eventDescriptor = descriptor;
        _eventScratch = (byte*)NativeAligned(LinuxIoUringNative.Page);
        _timeoutSpec = (byte*)NativeAligned(16);
        _enterTimeout = (byte*)NativeAligned(16);
        if (_eventScratch == null || _timeoutSpec == null || _enterTimeout == null)
        {
            errno = LinuxIoUringNative.Enomem;
            return false;
        }

        return true;
    }

    private void* MapShared(nuint length, long offset)
    {
        void* mapped = LinuxIoUringNative.Map(null, length, LinuxIoUringNative.ProtRead | LinuxIoUringNative.ProtWrite, LinuxIoUringNative.MapShared | LinuxIoUringNative.MapPopulate, _descriptor, offset);
        if (mapped == (void*)-1)
        {
            mapped = LinuxIoUringNative.Map(null, length, LinuxIoUringNative.ProtRead | LinuxIoUringNative.ProtWrite, LinuxIoUringNative.MapShared, _descriptor, offset);
        }

        return mapped == (void*)-1 ? null : mapped;
    }

    private static void* NativeAligned(nuint bytes)
    {
        nuint size = Align(bytes);
        try
        {
            return System.Runtime.InteropServices.NativeMemory.AlignedAlloc(size, LinuxIoUringNative.Page);
        }
        catch (OutOfMemoryException)
        {
            return null;
        }
    }

    private void Unmap()
    {
        if (_localPages != 0)
        {
            if (_sq != null)
            {
                System.Runtime.InteropServices.NativeMemory.Free(_sq);
                _sq = null;
            }

            if (_sqes != null)
            {
                System.Runtime.InteropServices.NativeMemory.Free(_sqes);
                _sqes = null;
            }

            if (_cq != null)
            {
                System.Runtime.InteropServices.NativeMemory.Free(_cq);
                _cq = null;
            }

            return;
        }

        if (_sq != null)
        {
            _ = LinuxIoUringNative.Unmap(_sq, _sqBytes);
            if (_cq != _sq && _cq != null)
            {
                _ = LinuxIoUringNative.Unmap(_cq, _cqBytes);
            }

            _sq = null;
            _cq = null;
        }
        else if (_cq != null)
        {
            _ = LinuxIoUringNative.Unmap(_cq, _cqBytes);
            _cq = null;
        }

        if (_sqes != null)
        {
            _ = LinuxIoUringNative.Unmap(_sqes, _sqeBytes);
            _sqes = null;
        }
    }

    private void FreeNative()
    {
        if (_buffers != null)
        {
            System.Runtime.InteropServices.NativeMemory.AlignedFree(_buffers);
            _buffers = null;
        }

        if (_slab != null)
        {
            System.Runtime.InteropServices.NativeMemory.AlignedFree(_slab);
            _slab = null;
        }

        if (_eventScratch != null)
        {
            System.Runtime.InteropServices.NativeMemory.AlignedFree(_eventScratch);
            _eventScratch = null;
        }

        if (_timeoutSpec != null)
        {
            System.Runtime.InteropServices.NativeMemory.AlignedFree(_timeoutSpec);
            _timeoutSpec = null;
        }

        if (_enterTimeout != null)
        {
            System.Runtime.InteropServices.NativeMemory.AlignedFree(_enterTimeout);
            _enterTimeout = null;
        }
    }

    private static nuint Align(nuint bytes)
    {
        nuint page = LinuxIoUringNative.Page;
        return (bytes + page - 1) & ~(page - 1);
    }

    private static int NextPower(int value)
    {
        int power = 1;
        while (power < value)
        {
            power <<= 1;
        }

        return power;
    }
}
