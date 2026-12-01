using System;
using System.Runtime.InteropServices;

namespace Titanium.Net.Uring;

/// <summary>The kernel interface the engine needs: three system calls, a few libc helpers, and the structures they exchange.</summary>
internal static unsafe partial class UringNative
{
    // The three io_uring system calls have the same number on x86-64 and arm64.
    private const long SysSetup = 425;

    private const long SysEnter = 426;

    private const long SysRegister = 427;

    internal const int OpNop = 0;

    internal const int OpPollAdd = 6;

    internal const int OpAccept = 13;

    internal const int OpAsyncCancel = 14;

    internal const int OpConnect = 16;

    internal const int OpRead = 22;

    internal const int OpSend = 26;

    internal const int OpRecv = 27;

    internal const byte SqeBufferSelect = 32;

    internal const uint CqeFBuffer = 1;

    internal const uint CqeFMore = 2;

    internal const uint SetupClamp = 16;

    internal const uint SetupCqSize = 8;

    internal const uint SetupSubmitAll = 128;

    internal const uint SetupSingleIssuer = 4096;

    internal const uint SetupDeferTaskrun = 8192;

    internal const uint FeatSingleMmap = 1;

    internal const uint EnterGetEvents = 1;

    internal const uint EnterExtArg = 8;

    internal const uint RegisterBuffers = 0;

    internal const uint RegisterPbufRing = 22;

    internal const ushort AcceptMultishot = 1;

    internal const ushort RecvSendFixedBuf = 1 << 2;

    internal const uint MsgNoSignal = 0x4000;

    internal const uint PollIn = 1;

    internal const int AcceptCloseOnExec = 0x80000;

    internal const long OffSqRing = 0;

    internal const long OffCqRing = 0x8000000;

    internal const long OffSqes = 0x10000000;

    internal const int Enobufs = 105;

    internal const int Ecanceled = 125;

    internal const int Eintr = 4;

    internal const int Etime = 62;

    internal const int Eagain = 11;

    [StructLayout(LayoutKind.Explicit, Size = 64)]
    internal struct Sqe
    {
        [FieldOffset(0)] internal byte Opcode;

        [FieldOffset(1)] internal byte Flags;

        [FieldOffset(2)] internal ushort IoPrio;

        [FieldOffset(4)] internal int Fd;

        [FieldOffset(8)] internal ulong Off;

        [FieldOffset(16)] internal ulong Addr;

        [FieldOffset(24)] internal uint Len;

        [FieldOffset(28)] internal uint OpFlags;

        [FieldOffset(32)] internal ulong UserData;

        [FieldOffset(40)] internal ushort BufIndex;

        [FieldOffset(42)] internal ushort Personality;

        [FieldOffset(44)] internal int SpliceFdIn;

        [FieldOffset(48)] internal ulong Addr3;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Cqe
    {
        internal ulong UserData;

        internal int Res;

        internal uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SqOffsets
    {
        internal uint Head;

        internal uint Tail;

        internal uint RingMask;

        internal uint RingEntries;

        internal uint Flags;

        internal uint Dropped;

        internal uint Array;

        internal uint Resv1;

        internal ulong UserAddr;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CqOffsets
    {
        internal uint Head;

        internal uint Tail;

        internal uint RingMask;

        internal uint RingEntries;

        internal uint Overflow;

        internal uint Cqes;

        internal uint Flags;

        internal uint Resv1;

        internal ulong UserAddr;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Params
    {
        internal uint SqEntries;

        internal uint CqEntries;

        internal uint Flags;

        internal uint SqThreadCpu;

        internal uint SqThreadIdle;

        internal uint Features;

        internal uint WqFd;

        internal uint Resv0;

        internal uint Resv1;

        internal uint Resv2;

        internal SqOffsets SqOff;

        internal CqOffsets CqOff;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct IoVec
    {
        internal void* Base;

        internal nuint Length;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BufReg
    {
        internal ulong RingAddr;

        internal uint RingEntries;

        internal ushort Bgid;

        internal ushort Flags;

        internal ulong Resv0;

        internal ulong Resv1;

        internal ulong Resv2;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct GetEventsArg
    {
        internal ulong SigMask;

        internal uint SigMaskSize;

        internal uint MinWaitUsec;

        internal ulong Ts;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct KernelTimespec
    {
        internal long Seconds;

        internal long Nanoseconds;
    }

    [LibraryImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static partial long Syscall3(long number, long a, long b, long c);

    [LibraryImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static partial long Syscall4(long number, long a, long b, long c, long d);

    [LibraryImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static partial long Syscall6(long number, long a, long b, long c, long d, long e, long f);

    [LibraryImport("libc", EntryPoint = "mmap", SetLastError = true)]
    private static partial nint MMap(nint address, nuint length, int protection, int flags, int descriptor, long offset);

    [LibraryImport("libc", EntryPoint = "munmap", SetLastError = true)]
    private static partial int MUnmap(nint address, nuint length);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    internal static partial int Close(int descriptor);

    [LibraryImport("libc", EntryPoint = "dup", SetLastError = true)]
    internal static partial int Dup(int descriptor);

    [LibraryImport("libc", EntryPoint = "eventfd", SetLastError = true)]
    internal static partial int EventFd(uint initial, int flags);

    [LibraryImport("libc", EntryPoint = "write", SetLastError = true)]
    internal static partial nint Write(int descriptor, void* buffer, nuint count);

    internal static int Setup(uint entries, ref Params parameters)
    {
        fixed (Params* p = &parameters)
        {
            long result = Syscall3(SysSetup, entries, (long)p, 0);
            return result < 0 ? -Marshal.GetLastPInvokeError() : (int)result;
        }
    }

    internal static int Enter(int ring, uint toSubmit, uint minComplete, uint flags, void* argument, nuint argumentSize)
    {
        long result = Syscall6(SysEnter, ring, toSubmit, minComplete, flags, (long)argument, (long)argumentSize);
        return result < 0 ? -Marshal.GetLastPInvokeError() : (int)result;
    }

    internal static int Register(int ring, uint opcode, void* argument, uint count)
    {
        long result = Syscall4(SysRegister, ring, opcode, (long)argument, count);
        return result < 0 ? -Marshal.GetLastPInvokeError() : (int)result;
    }

    internal static nint Map(nuint length, long offset, int ring)
    {
        // PROT_READ | PROT_WRITE, MAP_SHARED | MAP_POPULATE.
        nint address = MMap(0, length, 3, 0x1 | 0x8000, ring, offset);
        return address == -1 ? 0 : address;
    }

    internal static void Unmap(nint address, nuint length)
    {
        if (address != 0)
        {
            _ = MUnmap(address, length);
        }
    }

    internal static bool IsSupportedPlatform()
    {
        return OperatingSystem.IsLinux()
            && RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64;
    }
}
