using System;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Titanium.Quic.UdpOffload;

/// <summary>
/// Windows UDP send offload. <c>UDP_SEND_MSG_SIZE</c> asks the stack to cut one large send into datagrams of the set size, so a run of equal-sized datagrams
/// costs one system call. It is a socket option, set through <see cref="Socket.SetRawSocketOption"/> with no native import.
/// A non-blocking <c>recvfrom</c> and <c>sendto</c> sit beside that option. They report <c>WSAEWOULDBLOCK</c> as a bool, so the hot path does not allocate a
/// <see cref="SocketException"/> for an empty queue or a full send buffer.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Major Vulnerability", "S6640:Unsafe code blocks should not be used", Justification = "recvfrom and sendto write into caller-sized spans. The pointers do not escape the call.")]
internal static unsafe partial class WindowsUdp // NOSONAR S6640 -- recvfrom and sendto use caller-sized spans.
{
    /// <summary>IPPROTO_UDP.</summary>
    internal const int ProtocolUdp = 17;

    /// <summary>UDP_SEND_MSG_SIZE from ws2ipdef.h. A value of zero turns the cutting off.</summary>
    internal const int UdpSendMessageSize = 2;

    /// <summary>The most bytes one cut send may carry on IPv4: the largest IPv4 UDP payload.</summary>
    internal const int MaximumSendBytes = 65507;

    /// <summary>The largest IPv6 UDP payload, which is 20 bytes more than IPv4's.</summary>
    internal const int MaximumSendBytesV6 = 65527;

    /// <summary>Sets the size each piece of a large send is cut to on <paramref name="socket"/>. Zero turns it off. Returns false when the socket refuses it.</summary>
    internal static bool TrySetSegmentSize(Socket socket, int size)
    {
        try
        {
            Span<byte> value = stackalloc byte[4];
            BitConverter.TryWriteBytes(value, size);
            socket.SetRawSocketOption(ProtocolUdp, UdpSendMessageSize, value);
            return true;
        }
        catch (SocketException e) when (IsUnsupportedSegmentError(e.SocketErrorCode))
        {
            // WSAEOPNOTSUPP and WSAENOPROTOOPT: this socket, family, or stack has no such option. The socket keeps one send per datagram.
            return false;
        }
        catch (SocketException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    /// <summary>
    /// True for the two errors a stack returns when it has no <c>UDP_SEND_MSG_SIZE</c> for this socket: <c>WSAEOPNOTSUPP</c> (10045) and
    /// <c>WSAENOPROTOOPT</c> (10042). An IPv6 socket that answers either one stays on one send per datagram.
    /// </summary>
    internal static bool IsUnsupportedSegmentError(SocketError error) =>
        error == SocketError.OperationNotSupported || error == SocketError.ProtocolOption;

    // A fresh pair, so a socket that carries traffic never sees the option unless the transport asks for it. One send of 19 bytes with a piece size of 8 must
    // arrive as 8, 8, and 3, and after the size is set back to zero a send of the same bytes must arrive whole. Each family is probed on its own loopback,
    // because <c>UDP_SEND_MSG_SIZE</c> is per socket and the IPv6 stack has its own paths.
    internal static bool Probe(AddressFamily family)
    {
        IPAddress loopback = family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Loopback : IPAddress.Loopback;
        try
        {
            using var sender = new Socket(family, SocketType.Dgram, ProtocolType.Udp);
            using var receiver = new Socket(family, SocketType.Dgram, ProtocolType.Udp);
            sender.Bind(new IPEndPoint(loopback, 0));
            receiver.Bind(new IPEndPoint(loopback, 0));
            var target = (IPEndPoint)receiver.LocalEndPoint!;
            var data = new byte[19];
            for (int i = 0; i < data.Length; i++)
            {
                data[i] = (byte)(i + 1);
            }

            if (!TrySetSegmentSize(sender, 8))
            {
                return false;
            }

            sender.SendTo(data, target);
            var buffer = new byte[64];
            int[] expected = [8, 8, 3];
            int offset = 0;
            for (int i = 0; i < expected.Length; i++)
            {
                if (!receiver.Poll(200_000, SelectMode.SelectRead))
                {
                    return false;
                }

                int got = receiver.Receive(buffer);
                if (got != expected[i] || !buffer.AsSpan(0, got).SequenceEqual(data.AsSpan(offset, got)))
                {
                    return false;
                }

                offset += got;
            }

            if (!TrySetSegmentSize(sender, 0))
            {
                return false;
            }

            sender.SendTo(data, target);
            return receiver.Poll(200_000, SelectMode.SelectRead) && receiver.Receive(buffer) == data.Length && !receiver.Poll(1_000, SelectMode.SelectRead);
        }
        catch (SocketException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    /// <summary><c>WSAEWOULDBLOCK</c>. A non-blocking socket has nothing queued, or no room in the send buffer.</summary>
    internal const int WouldBlock = 10035;

    /// <summary><c>WSAEINTR</c>. The call was interrupted and can be issued again.</summary>
    private const int Interrupted = 10004;

    /// <summary>Bytes in a Windows <c>sockaddr_in</c>.</summary>
    internal const int SockAddrLengthV4 = 16;

    /// <summary>Bytes in a Windows <c>sockaddr_in6</c>.</summary>
    internal const int SockAddrLengthV6 = 28;

    /// <summary>Writes a Windows <c>sockaddr_in</c> or <c>sockaddr_in6</c> for <paramref name="endpoint"/>. Returns the length, or 0 when the family is neither or the span is short.</summary>
    internal static int WriteSockAddr(Span<byte> destination, IPEndPoint endpoint)
    {
        bool v6 = endpoint.AddressFamily == AddressFamily.InterNetworkV6;
        int length;
        if (v6)
        {
            length = SockAddrLengthV6;
        }
        else if (endpoint.AddressFamily == AddressFamily.InterNetwork)
        {
            length = SockAddrLengthV4;
        }
        else
        {
            length = 0;
        }
        if (length == 0 || destination.Length < length)
        {
            return 0;
        }

        destination[..length].Clear();
        int family = (int)endpoint.AddressFamily;
        destination[0] = (byte)family;
        destination[1] = (byte)(family >> 8);
        int port = endpoint.Port;
        destination[2] = (byte)(port >> 8);
        destination[3] = (byte)port;
        endpoint.Address.TryWriteBytes(destination.Slice(v6 ? 8 : 4, v6 ? 16 : 4), out _);
        if (v6)
        {
            long scope = endpoint.Address.ScopeId;
            if (scope != 0)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(24, 4), (uint)scope);
            }
        }

        return length;
    }

    /// <summary>
    /// One non-blocking <c>recvfrom</c>. True when a datagram was copied. <paramref name="wouldBlock"/> is true on <c>WSAEWOULDBLOCK</c> and no
    /// <see cref="SocketException"/> is allocated. The address bytes are the raw <c>sockaddr</c> the stack wrote.
    /// </summary>
    internal static bool TryReceiveFrom(Socket socket, Span<byte> buffer, Span<byte> rawAddress, out int addressLength, out int received, out bool wouldBlock)
    {
        addressLength = 0;
        received = 0;
        wouldBlock = false;
        if (rawAddress.IsEmpty)
        {
            return false;
        }

        SafeSocketHandle? handle = null;
        bool added = false;
        try
        {
            handle = socket.SafeHandle;
            handle.DangerousAddRef(ref added);
            IntPtr raw = socket.Handle;
            for (int attempt = 0; attempt <= 4; attempt++)
            {
                int fromLength = rawAddress.Length;
                int result;
                fixed (byte* payload = buffer)
                fixed (byte* address = rawAddress)
                {
                    result = recvfrom(raw, payload, buffer.Length, 0, address, &fromLength);
                }

                if (result >= 0)
                {
                    received = result;
                    addressLength = fromLength;
                    return true;
                }

                int error = LastSocketError();
                if (error == WouldBlock)
                {
                    wouldBlock = true;
                    return false;
                }

                if (error != Interrupted)
                {
                    return false;
                }
            }

            return false;
        }
        finally
        {
            if (added)
            {
                handle!.DangerousRelease();
            }
        }
    }

    /// <summary>
    /// One non-blocking <c>sendto</c> to a raw <c>sockaddr</c>. True when the datagram was accepted. <paramref name="wouldBlock"/> is true on
    /// <c>WSAEWOULDBLOCK</c> and no <see cref="SocketException"/> is allocated.
    /// </summary>
    internal static bool TrySendTo(Socket socket, ReadOnlySpan<byte> datagram, ReadOnlySpan<byte> rawSockAddr, out int sent, out bool wouldBlock)
    {
        sent = 0;
        wouldBlock = false;
        if (rawSockAddr.IsEmpty)
        {
            return false;
        }

        SafeSocketHandle? handle = null;
        bool added = false;
        try
        {
            handle = socket.SafeHandle;
            handle.DangerousAddRef(ref added);
            IntPtr raw = socket.Handle;
            for (int attempt = 0; attempt <= 4; attempt++)
            {
                int result;
                fixed (byte* payload = datagram)
                fixed (byte* address = rawSockAddr)
                {
                    result = sendto(raw, payload, datagram.Length, 0, address, rawSockAddr.Length);
                }

                if (result >= 0)
                {
                    sent = result;
                    return true;
                }

                int error = LastSocketError();
                if (error == WouldBlock)
                {
                    wouldBlock = true;
                    return false;
                }

                if (error != Interrupted)
                {
                    return false;
                }
            }

            return false;
        }
        finally
        {
            if (added)
            {
                handle!.DangerousRelease();
            }
        }
    }

    // SetLastError is left off so a successful call does not clear and read the thread error. The error is read only when the call failed.
    [LibraryImport("ws2_32", EntryPoint = "recvfrom", SetLastError = false)]
    private static partial int recvfrom(IntPtr socket, byte* buffer, int length, int flags, byte* from, int* fromLength);

    [LibraryImport("ws2_32", EntryPoint = "sendto", SetLastError = false)]
    private static partial int sendto(IntPtr socket, byte* buffer, int length, int flags, byte* to, int toLength);

    [LibraryImport("ws2_32", EntryPoint = "WSAGetLastError", SetLastError = false)]
    private static partial int WSAGetLastError();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int LastSocketError() => WSAGetLastError();
}
