using System;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Titanium.Quic.UdpOffload;

/// <summary>
/// Linux <c>setsockopt</c>/<c>getsockopt</c> for socket options the managed <see cref="Socket"/> API does not
/// map correctly. On .NET 10 Linux, <c>SetSocketOption(SocketOptionLevel.Socket, (SocketOptionName)15, 1)</c>
/// throws <c>EOPNOTSUPP</c>, so SO_REUSEPORT is never applied. The raw libc call sets it.
/// </summary>
internal static unsafe partial class SocketOptionInterop
{
    internal const int SolSocket = 1;

    internal const int SoReusePort = 15;

    internal const int SoAttachReusePortCbpf = 51;

    // Linux errno values for options the kernel or a seccomp filter refuses.
    private const int EINVAL = 22;

    private const int EOPNOTSUPP = 95;

    [StructLayout(LayoutKind.Sequential)]
    private struct SockFilter
    {
        internal ushort Code;

        internal byte Jt;

        internal byte Jf;

        internal uint K;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SockFprog
    {
        internal ushort Len;

        internal IntPtr Filter;
    }

    [LibraryImport("libc", EntryPoint = "setsockopt", SetLastError = true)]
    private static partial int SetSockOptRaw(int descriptor, int level, int option, void* value, uint length);

    [LibraryImport("libc", EntryPoint = "getsockopt", SetLastError = true)]
    private static partial int GetSockOptRaw(int descriptor, int level, int option, int* value, uint* length);

    /// <summary>
    /// Applies SO_REUSEPORT on Linux with a raw <c>setsockopt</c>. The option is optional: a kernel or seccomp
    /// filter that refuses it with <c>EOPNOTSUPP</c> or <c>EINVAL</c> logs a warning and the socket still binds.
    /// Any other errno is surfaced as an <see cref="IOException"/> carrying the errno and its name. On other
    /// platforms this is a no-op.
    /// </summary>
    internal static void SetReusePort(Socket socket)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        int value = 1;
        if (SetSockOptRaw((int)socket.Handle, SolSocket, SoReusePort, (void*)&value, sizeof(int)) != 0)
        {
            int errno = Marshal.GetLastPInvokeError();
            if (errno == EOPNOTSUPP || errno == EINVAL)
            {
                Trace.TraceWarning(
                    $"setsockopt(SO_REUSEPORT) is not supported on this kernel: errno {errno} ({ErrnoName(errno)}). Continuing without SO_REUSEPORT.");
                return;
            }

            throw new IOException($"setsockopt(SO_REUSEPORT) failed: errno {errno} ({ErrnoName(errno)})");
        }
    }

    /// <summary>
    /// Installs the classic BPF filter that sends short-header QUIC datagrams to the shard encoded in byte 0 of
    /// the destination connection ID and sends long-header or short datagrams to <c>udp.src_port % shardCount</c>.
    /// Best effort: returns false on other platforms, invalid arguments, or any kernel refusal.
    /// </summary>
    internal static bool TryAttachReusePortScidRouting(Socket socket, int shardCount, byte scidMask)
    {
        if (!OperatingSystem.IsLinux() || socket is null || shardCount <= 1 || shardCount > 256)
        {
            return false;
        }

        unsafe // NOSONAR S6640 -- stack-allocated classic BPF program for setsockopt.
        {
            const int Count = 11;
            // The kernel pulls the UDP header before running the reuseport filter, so positive offsets are
            // relative to the UDP payload (QUIC packet byte 0). One halfword load reads both the header form bit
            // and the first connection ID byte, keeping the short-header path to a single packet load. A negative
            // absolute load resolves against the network header (SKF_NET_OFF); adding the IP header length
            // reaches the UDP source port.
            uint ipHeaderBytes = socket.AddressFamily == AddressFamily.InterNetworkV6 ? 40u : 20u;
            uint sourcePortOffset = 0xfff00000u + ipHeaderBytes;
            SockFilter* filters = stackalloc SockFilter[Count];
            filters[0] = new SockFilter { Code = 0x80, K = 0 };
            filters[1] = new SockFilter { Code = 0x35, Jt = 0, Jf = 6, K = 2 };
            filters[2] = new SockFilter { Code = 0x28, K = 0 };
            filters[3] = new SockFilter { Code = 0x45, Jt = 4, Jf = 0, K = 0x8000 };
            filters[4] = new SockFilter { Code = 0x54, K = 0xff };
            filters[5] = new SockFilter { Code = 0xa4, K = scidMask };
            filters[6] = (shardCount & (shardCount - 1)) == 0
                ? new SockFilter { Code = 0x54, K = (uint)(shardCount - 1) }
                : new SockFilter { Code = 0x94, K = (uint)shardCount };
            filters[7] = new SockFilter { Code = 0x16, K = 0 };
            filters[8] = new SockFilter { Code = 0x28, K = sourcePortOffset };
            filters[9] = new SockFilter { Code = 0x94, K = (uint)shardCount };
            filters[10] = new SockFilter { Code = 0x16, K = 0 };

            var program = new SockFprog { Len = Count, Filter = (IntPtr)filters };
            if (SetSockOptRaw((int)socket.Handle, SolSocket, SoAttachReusePortCbpf, &program, (uint)sizeof(SockFprog)) != 0)
            {
                int errno = Marshal.GetLastPInvokeError();
                if (errno != EOPNOTSUPP && errno != EINVAL)
                {
                    Trace.TraceWarning(
                        $"setsockopt(SO_ATTACH_REUSEPORT_CBPF) failed: errno {errno} ({ErrnoName(errno)}). Continuing without SCID shard routing.");
                }

                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Reads SO_REUSEPORT on Linux. Returns false with the errno when the kernel refuses it; on other
    /// platforms it returns false with errno 0.
    /// </summary>
    internal static bool TryGetReusePort(Socket socket, out int value, out int error)
    {
        value = 0;
        error = 0;
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        int result = 0;
        uint length = sizeof(int);
        if (GetSockOptRaw((int)socket.Handle, SolSocket, SoReusePort, &result, &length) != 0)
        {
            error = Marshal.GetLastPInvokeError();
            return false;
        }

        value = result;
        return true;
    }

    private static string ErrnoName(int errno) => errno switch
    {
        1 => "EPERM",
        9 => "EBADF",
        13 => "EACCES",
        14 => "EFAULT",
        EINVAL => "EINVAL",
        88 => "ENOTSOCK",
        92 => "ENOPROTOOPT",
        EOPNOTSUPP => "EOPNOTSUPP",
        105 => "ENOBUFS",
        _ => "unknown",
    };
}
