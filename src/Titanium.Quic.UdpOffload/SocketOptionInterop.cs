using System;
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

    [LibraryImport("libc", EntryPoint = "setsockopt", SetLastError = true)]
    private static partial int SetSockOptRaw(int descriptor, int level, int option, int* value, uint length);

    [LibraryImport("libc", EntryPoint = "getsockopt", SetLastError = true)]
    private static partial int GetSockOptRaw(int descriptor, int level, int option, int* value, uint* length);

    /// <summary>
    /// Applies SO_REUSEPORT on Linux with a raw <c>setsockopt</c>. A failure is surfaced as a
    /// <see cref="SocketException"/> carrying the errno rather than swallowed. On other platforms this is a no-op.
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
            throw new SocketException(Marshal.GetLastPInvokeError());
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
}
