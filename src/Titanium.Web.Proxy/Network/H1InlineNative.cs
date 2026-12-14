using System;
using System.Runtime.InteropServices;

namespace Titanium.Web.Proxy.Network;

/// <summary>
///     The libc calls the inline H1 reactor needs and <see cref="Titanium.Quic.UdpOffload.LinuxEpollNative" />
///     does not carry: listener setup, non-blocking accept, and the socket options the reactor arm requires.
///     epoll_wait, epoll_ctl, recv, send, and close are reused from that class, which is already visible here.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Major Vulnerability", "S6640:Unsafe code blocks should not be used", Justification = "accept and recv take kernel sockaddr and buffer pointers whose lengths are checked.")]
internal static unsafe partial class H1InlineNative // NOSONAR S6640 -- kernel ABI pointers; lengths are checked before each read.
{
    internal const int AfInet = 2;

    internal const int SockStream = 1;

    internal const int SolSocket = 1;

    internal const int SoReuseAddr = 2;

    internal const int SoReusePort = 15;

    internal const int SoError = 4;

    internal const int IpprotoTcp = 6;

    internal const int TcpNoDelay = 1;

    internal const int FGetFl = 3;

    internal const int FSetFl = 4;

    internal const int ONonBlock = 0x800;

    [LibraryImport("libc", EntryPoint = "socket", SetLastError = true)]
    internal static partial int Socket(int domain, int type, int protocol);

    [LibraryImport("libc", EntryPoint = "bind", SetLastError = true)]
    internal static partial int Bind(int descriptor, byte* address, uint length);

    [LibraryImport("libc", EntryPoint = "listen", SetLastError = true)]
    internal static partial int Listen(int descriptor, int backlog);

    [LibraryImport("libc", EntryPoint = "accept4", SetLastError = true)]
    internal static partial int Accept4(int descriptor, byte* address, byte* length, int flags);

    [LibraryImport("libc", EntryPoint = "connect", SetLastError = true)]
    internal static partial int Connect(int descriptor, byte* address, uint length);

    [LibraryImport("libc", EntryPoint = "setsockopt", SetLastError = true)]
    internal static partial int SetSockOpt(int descriptor, int level, int name, int* value, uint length);

    [LibraryImport("libc", EntryPoint = "getsockopt", SetLastError = true)]
    internal static partial int GetSockOpt(int descriptor, int level, int name, int* value, int* length);

    [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    internal static partial int Fcntl(int descriptor, int command, int argument);

    [LibraryImport("libc", EntryPoint = "getsockname", SetLastError = true)]
    internal static partial int GetSockName(int descriptor, byte* address, int* length);

    /// <summary>Loopback IPv4 <c>sockaddr_in</c>: family, big-endian port, 127.0.0.1, then padding.</summary>
    internal static void WriteLoopback(Span<byte> address, int port)
    {
        address.Clear();
        // struct sockaddr_in { sa_family_t sin_family; in_port_t sin_port; struct in_addr sin_addr; ... }
        address[0] = AfInet & 0xFF;
        address[1] = (AfInet >> 8) & 0xFF;
        // sin_port is network byte order.
        address[2] = (byte)((port >> 8) & 0xFF);
        address[3] = (byte)(port & 0xFF);
        // sin_addr 127.0.0.1 is already network order as bytes.
        address[4] = 127;
        address[5] = 0;
        address[6] = 0;
        address[7] = 1;
    }

    /// <summary>IPv4 <c>sockaddr_in</c> for an arbitrary address, so the origin dial needs no name resolution.</summary>
    internal static void WriteAddress(Span<byte> address, System.Net.IPAddress target, int port)
    {
        WriteLoopback(address, port);
        var bytes = target.GetAddressBytes();
        if (bytes.Length == 4)
        {
            address[4] = bytes[0];
            address[5] = bytes[1];
            address[6] = bytes[2];
            address[7] = bytes[3];
        }
    }

    /// <summary>Best-effort: TCP_NODELAY and non-blocking on an accepted or dialed descriptor.</summary>
    internal static void PrepareDescriptor(int descriptor)
    {
        int one = 1;
        SetSockOpt(descriptor, IpprotoTcp, TcpNoDelay, &one, sizeof(int));
        int flags = Fcntl(descriptor, FGetFl, 0);
        if (flags >= 0)
        {
            Fcntl(descriptor, FSetFl, flags | ONonBlock);
        }
    }
}
