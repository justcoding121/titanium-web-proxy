using System;
using System.Runtime.InteropServices;

namespace Titanium.Web.Proxy.Network;

/// <summary>
///     The libc calls the inline H1 reactor needs and <see cref="Titanium.Quic.UdpOffload.LinuxEpollNative" />
///     does not carry: listener setup, non-blocking accept, and the socket options the reactor arm requires.
///     <para>
///         <c>epoll_wait</c>, <c>epoll_ctl</c>, <c>recv</c>, <c>send</c>, and <c>close</c> are reused from that class,
///         which is already visible here. Every parameter below is a span, a <c>ref</c> to a blittable value, or a
///         scalar, so the source generator does the pinning and no caller needs an <c>unsafe</c> block.
///     </para>
/// </summary>
internal static partial class H1InlineNative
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

    /// <summary><c>F_DUPFD_CLOEXEC</c>: duplicate a descriptor with close-on-exec set.</summary>
    internal const int FDupFdCloExec = 1030;

    internal const int ONonBlock = 0x800;

    /// <summary>Bytes of <c>struct sockaddr_in</c> the reactor ever has to hand the kernel.</summary>
    internal const int SockAddrInBytes = 16;

    /// <summary><c>ENOENT</c>: the entry the kernel was asked to remove is already gone.</summary>
    internal const int Enoent = 2;

    /// <summary><c>EINVAL</c>: the descriptor is not in the set (or the set rejects the request). Not an error here.</summary>
    internal const int Einval = 22;

    /// <summary><c>EINPROGRESS</c>: a non-blocking connect is still in flight.</summary>
    internal const int EinProgress = 115;

    /// <summary><c>EALREADY</c>: a non-blocking connect is already in flight.</summary>
    internal const int EAlready = 114;

    /// <summary><c>POLLOUT</c>: the descriptor is writable, which for a connecting socket means the dial finished.</summary>
    internal const short PollOut = 0x0004;

    /// <summary>
    ///     True when an <c>epoll_ctl(DEL)</c> error means the entry is not there. <c>ENOENT</c> is documented and
    ///     <c>EINVAL</c> is what an older kernel answers for a descriptor it never registered; both are the state a
    ///     release wants, so neither is a failure. Split out so the classification is asserted without an epoll set.
    /// </summary>
    internal static bool IsAlreadyReleasedError(int error) => error is 0 or Enoent or Einval;

    /// <summary><c>SOL_SOCKET</c> on Linux; <c>SO_LINGER</c> selects the close behaviour of a socket with queued data.</summary>
    internal const int SoLinger = 13;

    [LibraryImport("libc", EntryPoint = "socket", SetLastError = true)]
    internal static partial int Socket(int domain, int type, int protocol);

    [LibraryImport("libc", EntryPoint = "bind", SetLastError = true)]
    internal static partial int Bind(int descriptor, ReadOnlySpan<byte> address, uint length);

    [LibraryImport("libc", EntryPoint = "listen", SetLastError = true)]
    internal static partial int Listen(int descriptor, int backlog);

    /// <summary>
    ///     <c>accept4</c> into a scratch address. The kernel needs a writable <c>sockaddr</c> and its in/out length,
    ///     so the caller always supplies both; the reactor only ever wants the descriptor.
    /// </summary>
    [LibraryImport("libc", EntryPoint = "accept4", SetLastError = true)]
    internal static partial int Accept4(int descriptor, Span<byte> address, ref int length, int flags);

    [LibraryImport("libc", EntryPoint = "connect", SetLastError = true)]
    internal static partial int Connect(int descriptor, ReadOnlySpan<byte> address, uint length);

    /// <summary><c>struct pollfd</c> for the bounded connect wait.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct PollFd
    {
        internal int Fd;
        internal short Events;
        internal short Revents;
    }

    [LibraryImport("libc", EntryPoint = "poll", SetLastError = true)]
    internal static partial int Poll(ref PollFd fds, nuint nfds, int timeout);

    [LibraryImport("libc", EntryPoint = "getsockopt", SetLastError = true)]
    internal static partial int GetSockOpt(int descriptor, int level, int name, ref int value, ref uint length);

    [LibraryImport("libc", EntryPoint = "setsockopt", SetLastError = true)]
    internal static partial int SetSockOpt(int descriptor, int level, int name, ref int value, uint length);

    [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    internal static partial int Fcntl(int descriptor, int command, int argument);

    /// <summary>Duplicates a descriptor so the reactor owns its own handle to the same socket.</summary>
    internal static int Dup(int descriptor) => Fcntl(descriptor, FDupFdCloExec, 0);

    [LibraryImport("libc", EntryPoint = "getsockname", SetLastError = true)]
    internal static partial int GetSockName(int descriptor, Span<byte> address, ref int length);

    [LibraryImport("libc", EntryPoint = "getpeername", SetLastError = true)]
    internal static partial int GetPeerName(int descriptor, Span<byte> address, ref int length);

    // The eventfd calls are the reactor's own: Titanium.Quic.UdpOffload carries pointer-based versions for the QUIC
    // transport, and the shard must reach the same syscall without an unsafe block. The length stays an explicit
    // parameter because the source generator supplies the pointer only, so a span alone would make the kernel read the
    // next argument as the count.
    [LibraryImport("libc", EntryPoint = "read", SetLastError = true)]
    private static partial nint ReadRaw(int descriptor, ref byte buffer, nuint length);

    [LibraryImport("libc", EntryPoint = "write", SetLastError = true)]
    private static partial nint WriteRaw(int descriptor, ref byte buffer, nuint length);

    /// <summary><c>read</c> the whole span, used to empty the wake eventfd.</summary>
    internal static nint Read(int descriptor, Span<byte> buffer) =>
        ReadRaw(descriptor, ref MemoryMarshal.GetReference(buffer), (nuint)buffer.Length);

    /// <summary><c>write</c> the whole span, used to poke the wake eventfd.</summary>
    internal static nint Write(int descriptor, Span<byte> buffer) =>
        WriteRaw(descriptor, ref MemoryMarshal.GetReference(buffer), (nuint)buffer.Length);

    /// <summary>
    ///     <c>epoll_wait</c> over a span of event records. The shard keeps its wait buffer as a plain array, so this is
    ///     what lets the reactor wait without a <c>fixed</c> statement of its own.
    /// </summary>
    [LibraryImport("libc", EntryPoint = "epoll_wait", SetLastError = true)]
    private static partial int EpollWaitRaw(int epoll, ref byte events, int maxEvents, int timeout);

    internal static int EpollWait(int epoll, Span<byte> events, int maxEvents, int timeout) =>
        EpollWaitRaw(epoll, ref MemoryMarshal.GetReference(events), maxEvents, timeout);

    /// <summary><c>SHUT_WR</c>, so a refused client reads a FIN instead of seeing the close as a reset.</summary>
    internal const int ShutWr = 1;

    [LibraryImport("libc", EntryPoint = "shutdown", SetLastError = true)]
    internal static partial int Shutdown(int descriptor, int how);

    [LibraryImport("libc", EntryPoint = "recv", SetLastError = true)]
    private static partial nint RecvRaw(int descriptor, ref byte buffer, nuint length, int flags);

    /// <summary><c>recv</c> into the whole span, used to drain a refused client before closing it.</summary>
    internal static nint Recv(int descriptor, Span<byte> buffer, int flags) =>
        RecvRaw(descriptor, ref MemoryMarshal.GetReference(buffer), (nuint)buffer.Length, flags);

    /// <summary>Loopback IPv4 <c>sockaddr_in</c>: family, big-endian port, 127.0.0.1, then padding.</summary>
    internal static void WriteLoopback(Span<byte> address, int port)
    {
        address[..SockAddrInBytes].Clear();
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
        var one = 1;
        SetSockOpt(descriptor, IpprotoTcp, TcpNoDelay, ref one, sizeof(int));
        var flags = Fcntl(descriptor, FGetFl, 0);
        if (flags >= 0)
        {
            Fcntl(descriptor, FSetFl, flags | ONonBlock);
        }
    }

    /// <summary>Port the kernel actually bound, read back from a listening descriptor's local address.</summary>
    internal static int BoundPort(int descriptor)
    {
        Span<byte> address = stackalloc byte[SockAddrInBytes];
        var length = SockAddrInBytes;
        if (GetSockName(descriptor, address, ref length) != 0)
        {
            return 0;
        }

        // sin_port is network byte order.
        return (address[2] << 8) | address[3];
    }
}
