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

    // Linux errno values for options the kernel or a seccomp filter refuses.
    private const int EINVAL = 22;

    private const int EOPNOTSUPP = 95;

    [LibraryImport("libc", EntryPoint = "setsockopt", SetLastError = true)]
    private static partial int SetSockOptRaw(int descriptor, int level, int option, int* value, uint length);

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
        if (SetSockOptRaw((int)socket.Handle, SolSocket, SoReusePort, &value, sizeof(int)) != 0)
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
