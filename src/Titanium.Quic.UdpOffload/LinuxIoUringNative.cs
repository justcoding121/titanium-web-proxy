using System;
using System.Runtime.InteropServices;

namespace Titanium.Quic.UdpOffload;

/// <summary>
/// Linux <c>io_uring</c> syscalls and the queue records they share with the kernel.
/// Every libc import for the fast path lives here. The records are written as explicit offsets
/// because the kernel ABI is packed and a managed struct would insert padding.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Major Vulnerability", "S6640:Unsafe code blocks should not be used", Justification = "io_uring syscalls take kernel pointers. Each buffer length is checked before it is read.")]
internal static unsafe partial class LinuxIoUringNative // NOSONAR S6640 -- kernel ABI pointers; lengths are checked before each read.
{
    internal const int SetupNumber = 425;

    internal const int EnterNumber = 426;

    internal const int RegisterNumber = 427;

    internal const int ParamsBytes = 120;

    internal const int SqeBytes = 64;

    internal const int CqeBytes = 16;

    internal const int BufRegBytes = 40;

    internal const int BufBytes = 16;

    internal const int RecvMsgOutBytes = 16;

    internal const byte OpNop = 0;

    internal const byte OpSendMsg = 9;

    internal const byte OpRecvMsg = 10;

    internal const byte OpPollAdd = 6;

    internal const byte OpTimeout = 11;

    internal const byte OpAsyncCancel = 14;

    internal const byte OpRead = 22;

    internal const byte OpSend = 26;

    internal const byte OpRecv = 27;

    internal const byte SqeBufferSelect = 0x20;

    internal const ushort RecvMultishot = 0x2;

    internal const uint CqeBuffer = 0x1;

    internal const uint CqeMore = 0x2;

    internal const int CqeBufferShift = 16;

    internal const uint EnterGetEvents = 0x1;

    internal const uint EnterExtArg = 0x8;

    /// <summary>Multishot <c>IORING_OP_POLL_ADD</c>. The request stays armed and sets <c>IORING_CQE_F_MORE</c>.</summary>
    internal const uint PollAddMulti = 0x1;

    /// <summary>Level-triggered poll. A counter that is already non-zero completes the poll instead of waiting for the next edge.</summary>
    internal const uint PollAddLevel = 0x8;

    internal const uint PollIn = 0x1;

    internal const uint RegisterProvideBuffers = 22;

    internal const uint UnregisterProvideBuffers = 23;

    internal const long OffSqRing = 0x0;

    internal const long OffCqRing = 0x8000000;

    internal const long OffSqes = 0x10000000;

    internal const uint FeatSingleMmap = 0x1;

    internal const uint SetupCoopTaskrun = 0x100;

    internal const uint SetupSingleIssuer = 0x1000;

    internal const int ProtRead = 1;

    internal const int ProtWrite = 2;

    internal const int MapShared = 1;

    internal const int MapPopulate = 0x8000;

    internal const int Eperm = 1;

    /// <summary>Linux <c>ENOENT</c>. <c>IORING_OP_ASYNC_CANCEL</c> returns this when the target request is not in the kernel.</summary>
    internal const int Enoent = 2;

    internal const int Eintr = 4;

    internal const int Ebadf = 9;

    internal const int Eagain = 11;

    internal const int Enomem = 12;

    internal const int Eexist = 17;

    internal const int Einval = 22;

    /// <summary>Linux <c>ETIME</c>. <c>io_uring_enter</c> returns this when the ext-arg timeout expires with no completion.</summary>
    internal const int Etime = 62;

    internal const int Epipe = 32;

    internal const int Enosys = 38;

    internal const int Enotconn = 107;

    internal const int EconnReset = 104;

    internal const int Enobufs = 105;

    internal const int Etimedout = 110;

    internal const int Ecanceled = 125;

    internal const int MsgNoSignal = 0x4000;

    internal const int EfdNonBlock = 0x800;

    internal const int EfdCloExec = 0x80000;

    internal const int Page = 4096;

    internal const int KindRecv = 1;

    internal const int KindSend = 2;

    internal const int KindEvent = 3;

    internal const int KindRecvMsg = 4;

    internal const int KindSendMsg = 5;

    internal const int KindCancel = 6;

    internal const int KindTimeout = 7;

    /// <summary>Cancel of a recv. The packed generation and id are the target registration, and <c>sqe.addr</c> stays the target <c>user_data</c>.</summary>
    internal const int KindCancelRecv = 8;

    /// <summary>Cancel of a send. The packed id is the send ticket, matching the target <c>user_data</c>.</summary>
    internal const int KindCancelSend = 9;

    /// <summary>
    /// <c>IORING_ASYNC_CANCEL_ALL</c> (<c>1U &lt;&lt; 0</c>) from <c>include/uapi/linux/io_uring.h</c>.
    /// <c>IORING_ASYNC_CANCEL_FD</c> is <c>1U &lt;&lt; 1</c>, <c>IORING_ASYNC_CANCEL_ANY</c> is <c>1U &lt;&lt; 2</c>,
    /// <c>IORING_ASYNC_CANCEL_FD_FIXED</c> is <c>1U &lt;&lt; 3</c>, and <c>IORING_ASYNC_CANCEL_USERDATA</c> is <c>1U &lt;&lt; 4</c>.
    /// Multishot <c>IORING_OP_RECV</c> stays armed unless every match is cancelled. User-data matching is already the default
    /// when the fd and opcode flags are clear, so <c>IORING_ASYNC_CANCEL_USERDATA</c> stays unset.
    /// </summary>
    internal const uint AsyncCancelAll = 1;

    [LibraryImport("libc", EntryPoint = "syscall", SetLastError = true)]
    internal static partial nint Syscall(nint number, nint arg1, nint arg2, nint arg3, nint arg4, nint arg5, nint arg6);

    [LibraryImport("libc", EntryPoint = "mmap", SetLastError = true)]
    internal static partial void* Map(void* address, nuint length, int protection, int flags, int descriptor, long offset);

    [LibraryImport("libc", EntryPoint = "munmap", SetLastError = true)]
    internal static partial int Unmap(void* address, nuint length);

    internal static bool IsSetupMiss(int errno)
    {
        return errno is Eperm or Enosys or Einval or Enomem;
    }

    internal static void PrepareRecv(byte* sqe, int descriptor, int length, ushort group, ulong userData, bool multishot)
    {
        Clear(sqe);
        sqe[0] = OpRecv;
        sqe[1] = SqeBufferSelect;
        if (multishot)
        {
            WriteU16(sqe + 2, RecvMultishot);
        }

        WriteI32(sqe + 4, descriptor);
        WriteU32(sqe + 24, (uint)length);
        WriteU64(sqe + 32, userData);
        WriteU16(sqe + 40, group);
    }

    internal static void PrepareSend(byte* sqe, int descriptor, byte* buffer, int length, ulong userData)
    {
        Clear(sqe);
        sqe[0] = OpSend;
        WriteI32(sqe + 4, descriptor);
        WriteU64(sqe + 16, (ulong)buffer);
        WriteU32(sqe + 24, (uint)length);
        WriteU32(sqe + 28, (uint)MsgNoSignal);
        WriteU64(sqe + 32, userData);
    }

    internal static void PrepareRecvMsg(byte* sqe, int descriptor, byte* message, ushort group, ulong userData)
    {
        Clear(sqe);
        sqe[0] = OpRecvMsg;
        sqe[1] = SqeBufferSelect;
        WriteU16(sqe + 2, RecvMultishot);
        WriteI32(sqe + 4, descriptor);
        WriteU64(sqe + 16, (ulong)message);
        WriteU32(sqe + 24, 1);
        WriteU64(sqe + 32, userData);
        WriteU16(sqe + 40, group);
    }

    internal static void PrepareSendMsg(byte* sqe, int descriptor, byte* message, ulong userData)
    {
        Clear(sqe);
        sqe[0] = OpSendMsg;
        WriteI32(sqe + 4, descriptor);
        WriteU64(sqe + 16, (ulong)message);
        WriteU32(sqe + 24, 1);
        WriteU64(sqe + 32, userData);
    }

    internal static void PrepareRead(byte* sqe, int descriptor, byte* buffer, int length, ulong userData)
    {
        Clear(sqe);
        sqe[0] = OpRead;
        WriteI32(sqe + 4, descriptor);
        WriteU64(sqe + 16, (ulong)buffer);
        WriteU32(sqe + 24, (uint)length);
        WriteU64(sqe + 32, userData);
    }

    /// <summary>
    /// Level-triggered multishot poll. <c>sqe-&gt;len</c> holds the poll-add flags because <c>poll_events</c> is already the event mask.
    /// </summary>
    internal static void PrepareWakePoll(byte* sqe, int descriptor, ulong userData)
    {
        Clear(sqe);
        sqe[0] = OpPollAdd;
        WriteI32(sqe + 4, descriptor);
        WriteU32(sqe + 24, PollAddMulti | PollAddLevel);
        WriteU32(sqe + 28, PollIn);
        WriteU64(sqe + 32, userData);
    }

    internal static void PrepareCancel(byte* sqe, ulong target, ulong userData)
    {
        // struct io_uring_sqe: opcode @0, fd @4, addr @16 (target user_data), cancel_flags @28, user_data @32.
        // flags == IORING_ASYNC_CANCEL_ALL matches sqe->addr against the multishot recv user_data. USERDATA stays unset.
        Clear(sqe);
        sqe[0] = OpAsyncCancel;
        WriteI32(sqe + 4, -1);
        WriteU64(sqe + 16, target);
        WriteU32(sqe + 28, AsyncCancelAll);
        WriteU64(sqe + 32, userData);
    }

    internal static void PrepareTimeout(byte* sqe, byte* timespec, ulong userData)
    {
        Clear(sqe);
        sqe[0] = OpTimeout;
        WriteI32(sqe + 4, -1);
        WriteU64(sqe + 16, (ulong)timespec);
        WriteU32(sqe + 24, 1);
        WriteU64(sqe + 32, userData);
    }

    internal static void WriteParams(byte* parameters, uint flags)
    {
        NativeMemoryClear(parameters, ParamsBytes);
        WriteU32(parameters + 8, flags);
    }

    internal static uint ReadU32(byte* pointer)
    {
        return *(uint*)pointer;
    }

    internal static void WriteBufReg(byte* destination, ulong ringAddress, uint entries, ushort group)
    {
        NativeMemoryClear(destination, BufRegBytes);
        WriteU64(destination, ringAddress);
        WriteU32(destination + 8, entries);
        WriteU16(destination + 12, group);
    }

    internal static void WriteBuffer(byte* ring, uint index, ulong address, uint length, ushort bid)
    {
        byte* slot = ring + (index * BufBytes);
        WriteU64(slot, address);
        WriteU32(slot + 8, length);
        WriteU16(slot + 12, bid);
    }

    internal static ulong Pack(int kind, int generation, int id)
    {
        return ((ulong)kind << 56) | ((ulong)(generation & 0xFFFFFF) << 32) | (uint)id;
    }

    internal static void Unpack(ulong value, out int kind, out int generation, out int id)
    {
        kind = (int)(value >> 56);
        generation = (int)((value >> 32) & 0xFFFFFF);
        id = (int)(uint)value;
    }

    internal static int Errno()
    {
        return Marshal.GetLastPInvokeError();
    }

    private static void Clear(byte* sqe)
    {
        NativeMemoryClear(sqe, SqeBytes);
    }

    private static void NativeMemoryClear(byte* pointer, int length)
    {
        new Span<byte>(pointer, length).Clear();
    }

    private static void WriteU16(byte* pointer, ushort value)
    {
        *(ushort*)pointer = value;
    }

    private static void WriteI32(byte* pointer, int value)
    {
        *(int*)pointer = value;
    }

    private static void WriteU32(byte* pointer, uint value)
    {
        *(uint*)pointer = value;
    }

    private static void WriteU64(byte* pointer, ulong value)
    {
        *(ulong*)pointer = value;
    }
}
