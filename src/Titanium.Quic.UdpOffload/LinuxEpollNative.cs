using System;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Titanium.Quic.UdpOffload;

/// <summary>Linux epoll, eventfd, and non-blocking socket calls. Every libc import for the TCP reactor lives here.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Major Vulnerability", "S6640:Unsafe code blocks should not be used", Justification = "epoll, eventfd, and recv take kernel pointers. Each buffer length is checked before it is read.")]
internal static unsafe partial class LinuxEpollNative // NOSONAR S6640 -- kernel ABI pointers; lengths are checked before each read.
{
    internal const int EpollIn = 0x001;

    internal const int EpollOut = 0x004;

    internal const int EpollErr = 0x008;

    internal const int EpollHup = 0x010;

    internal const int EpollRdHup = 0x2000;

    internal const uint EpollEt = 0x80000000;

    internal const int EpollCtlAdd = 1;

    internal const int EpollCtlDel = 2;

    internal const int EpollCloExec = 0x80000;

    internal const int EfdNonBlock = 0x800;

    internal const int EfdCloExec = 0x80000;

    internal const int MsgDontWait = 0x40;

    internal const int MsgPeek = 0x02;

    internal const int MsgNoSignal = 0x4000;

    internal const int EIntr = 4;

    internal const int EBadF = 9;

    internal const int EAgain = 11;

    internal const int EExist = 17;

    internal const int EPipe = 32;

    internal const int EConnReset = 104;

    /// <summary>
    /// x86_64 packs <c>struct epoll_event</c> to 12 bytes. Other architectures keep natural alignment, so the record is 16.
    /// </summary>
    internal static readonly int EventStride = RuntimeInformation.ProcessArchitecture == Architecture.X64 ? 12 : 16;

    internal static readonly int DataOffset = EventStride == 12 ? 4 : 8;

    internal const int WaitSlots = 128;

    [LibraryImport("libc", EntryPoint = "epoll_create1", SetLastError = true)]
    internal static partial int EpollCreate(int flags);

    [LibraryImport("libc", EntryPoint = "epoll_ctl", SetLastError = true)]
    private static partial int EpollCtlRaw(int epoll, int operation, int descriptor, byte* ev);

    [LibraryImport("libc", EntryPoint = "epoll_wait", SetLastError = true)]
    internal static partial int EpollWait(int epoll, byte* events, int maxEvents, int timeout);

    [LibraryImport("libc", EntryPoint = "eventfd", SetLastError = true)]
    internal static partial int EventFd(uint initial, int flags);

    [LibraryImport("libc", EntryPoint = "recv", SetLastError = true)]
    internal static partial nint Recv(int descriptor, byte* buffer, nuint length, int flags);

    [LibraryImport("libc", EntryPoint = "send", SetLastError = true)]
    internal static partial nint Send(int descriptor, byte* buffer, nuint length, int flags);

    [LibraryImport("libc", EntryPoint = "read", SetLastError = true)]
    internal static partial nint Read(int descriptor, byte* buffer, nuint length);

    [LibraryImport("libc", EntryPoint = "write", SetLastError = true)]
    internal static partial nint Write(int descriptor, byte* buffer, nuint length);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    internal static partial int Close(int descriptor);

    [LibraryImport("libc", EntryPoint = "sched_getaffinity", SetLastError = true)]
    private static partial int SchedGetAffinity(int pid, nuint cpusetsize, byte* mask);

    // glibc's cpu_set_t is 1024 CPUs. sched_getaffinity fails with EINVAL when the mask is smaller than the kernel set.
    private const int AffinityMaskBytes = 128;

    /// <summary>
    ///     Number of CPUs this process may run on. Linux keeps the host CPU count in Environment.ProcessorCount even under
    ///     taskset, so the affinity mask is the real limit. Falls back to Environment.ProcessorCount off Linux or on error.
    /// </summary>
    internal static int AffinityCpuCount()
    {
        if (!OperatingSystem.IsLinux())
        {
            return Environment.ProcessorCount;
        }

        byte* mask = stackalloc byte[AffinityMaskBytes];
        new Span<byte>(mask, AffinityMaskBytes).Clear();
        if (SchedGetAffinity(0, AffinityMaskBytes, mask) != 0)
        {
            return Environment.ProcessorCount;
        }

        int count = 0;
        for (int i = 0; i < AffinityMaskBytes; i++)
        {
            count += BitOperations.PopCount(mask[i]);
        }

        return count > 0 ? count : Environment.ProcessorCount;
    }

    internal static int Control(int epoll, int operation, int descriptor, uint events, ulong data)
    {
        Span<byte> slot = stackalloc byte[16];
        WriteEvent(slot, events, data);
        fixed (byte* pointer = slot)
        {
            int result = EpollCtlRaw(epoll, operation, descriptor, pointer);
            LinuxEpollEngine.NoteControl(operation);
            return result;
        }
    }

    internal static void WriteEvent(Span<byte> slot, uint events, ulong data)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(slot, events);
        BinaryPrimitives.WriteUInt64LittleEndian(slot[DataOffset..], data);
    }

    internal static uint ReadEvents(byte* slot)
    {
        return BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(slot, 4));
    }

    /// <summary>Span form of <see cref="ReadEvents(byte*)" />; one <c>epoll_event</c> record at the declared offset.</summary>
    internal static uint ReadEvents(ReadOnlySpan<byte> slot)
    {
        return BinaryPrimitives.ReadUInt32LittleEndian(slot);
    }

    internal static ulong ReadData(byte* slot)
    {
        return BinaryPrimitives.ReadUInt64LittleEndian(new ReadOnlySpan<byte>(slot + DataOffset, 8));
    }

    /// <summary>Span form of <see cref="ReadData(byte*)" />; one <c>epoll_event</c> record at the declared offset.</summary>
    internal static ulong ReadData(ReadOnlySpan<byte> slot)
    {
        return BinaryPrimitives.ReadUInt64LittleEndian(slot[DataOffset..]);
    }
}
