using System;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Titanium.Quic.UdpOffload;

namespace Titanium.Quic;

/// <summary>
/// macOS UDP send and receive. <c>sendto</c> and <c>recvfrom</c> use <c>MSG_DONTWAIT</c>, so one datagram does not wait and the socket's blocking mode stays as the posted receive left it.
/// A run of datagrams leaves with one XNU <c>sendmsg_x</c> and a drain comes back with one <c>recvmsg_x</c>; either falls back to the single-datagram calls when
/// the kernel refuses the batch call (<c>EOPNOTSUPP</c>, <c>ENOSYS</c>, or a missing symbol).
/// Address packing is managed and allocates nothing, so every host can test the Darwin <c>sockaddr</c> layout.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Major Vulnerability", "S6640:Unsafe code blocks should not be used", Justification = "sendto, recvfrom, sendmsg_x, and recvmsg_x write into caller-sized spans. The pointers do not escape the call.")]
internal static unsafe partial class MacUdp // NOSONAR S6640 -- the socket calls use caller-sized spans.
{
    /// <summary><c>AF_INET</c> on Darwin.</summary>
    internal const int FamilyInet = 2;

    /// <summary><c>AF_INET6</c> on Darwin.</summary>
    internal const int FamilyInet6 = 30;

    /// <summary><c>EAGAIN</c>. A non-blocking call found an empty queue or a full send buffer.</summary>
    internal const int Again = MacUdpNative.Again;

    /// <summary><c>ENOBUFS</c>. The kernel had no buffer for this datagram right now, which is a transient refusal of the same kind.</summary>
    internal const int NoBuffers = MacUdpNative.NoBuffers;

    /// <summary><c>EINTR</c>. The call was interrupted and can be issued again.</summary>
    internal const int Interrupted = MacUdpNative.Interrupted;

    /// <summary><c>MSG_DONTWAIT</c> on Darwin. One call does not wait, and the socket stays blocking.</summary>
    internal const int MessageDontWait = MacUdpNative.MessageDontWait;

    /// <summary>Bytes in a Darwin <c>sockaddr_in</c>.</summary>
    internal const int AddressLengthV4 = MacUdpNative.AddressLengthV4;

    /// <summary>Bytes in a Darwin <c>sockaddr_in6</c>.</summary>
    internal const int AddressLengthV6 = MacUdpNative.AddressLengthV6;

    /// <summary>
    /// Stands in for <c>sendto</c> so the retry and would-block decisions run on every operating system.
    /// A negative result is a failure and <paramref name="error"/> is the errno.
    /// </summary>
    internal delegate int MacSendProbe(out int error);

    /// <summary>
    /// Stands in for <c>recvfrom</c>. Writes the datagram and the raw <c>sockaddr</c> the kernel would have written.
    /// </summary>
    internal delegate int MacReceiveProbe(Span<byte> buffer, Span<byte> rawAddress, out int addressLength, out int error);

    [ThreadStatic]
    internal static MacSendProbe? SendProbe;

    [ThreadStatic]
    internal static MacReceiveProbe? ReceiveProbe;

    /// <summary>
    /// True when a batch send can be issued on this host: <c>sendmsg_x</c> is available (macOS, or a hook standing in for it) and this host has
    /// not already refused it. A single-datagram probe keeps the whole send path on one <c>sendto</c> per datagram, so it turns the batch off.
    /// </summary>
    internal static bool BatchSendAvailable =>
        !MacUdpNative.SendBatchUnavailable
        && (MacUdpNative.SendHook != null || (SendProbe == null && OperatingSystem.IsMacOS()));

    /// <summary>
    /// True when a batch read can be issued on this host: <c>recvmsg_x</c> is available (macOS, or a hook standing in for it) and this host has
    /// not already refused it. A single-datagram probe keeps the one-syscall-per-datagram loop, which is what the drain tests drive.
    /// </summary>
    internal static bool BatchReceiveAvailable =>
        !MacUdpNative.ReceiveBatchUnavailable
        && (MacUdpNative.ReceiveHook != null || (ReceiveProbe == null && OperatingSystem.IsMacOS()));

    /// <summary>
    /// True when this host reads datagrams through the Darwin calls: macOS itself, or a probe standing in for <c>recvfrom</c> or
    /// <c>recvmsg_x</c> so those paths run on every operating system.
    /// </summary>
    internal static bool ReceivePathActive =>
        OperatingSystem.IsMacOS() || ReceiveProbe != null || MacUdpNative.ReceiveHook != null;

    /// <summary>
    /// True when this host sends through the Darwin calls: macOS itself, or a probe standing in for <c>sendto</c> or <c>sendmsg_x</c>.
    /// </summary>
    internal static bool SendPathActive =>
        OperatingSystem.IsMacOS() || SendProbe != null || MacUdpNative.SendHook != null;

    /// <summary>
    /// Writes a Darwin <c>sockaddr_in</c> or <c>sockaddr_in6</c>. Returns false when the family is neither, or the span is short.
    /// </summary>
    internal static bool TryPackAddress(IPEndPoint destination, Span<byte> raw, out int length)
    {
        length = 0;
        if (destination.AddressFamily == AddressFamily.InterNetwork)
        {
            if (raw.Length < AddressLengthV4)
            {
                return false;
            }

            raw.Slice(0, AddressLengthV4).Clear();
            raw[0] = AddressLengthV4;
            raw[1] = FamilyInet;
            WritePort(raw, destination.Port);
            if (!destination.Address.TryWriteBytes(raw.Slice(4, 4), out int written) || written != 4)
            {
                return false;
            }

            length = AddressLengthV4;
            return true;
        }

        if (destination.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (raw.Length < AddressLengthV6)
            {
                return false;
            }

            raw.Slice(0, AddressLengthV6).Clear();
            raw[0] = AddressLengthV6;
            raw[1] = FamilyInet6;
            WritePort(raw, destination.Port);
            if (!destination.Address.TryWriteBytes(raw.Slice(8, 16), out int written) || written != 16)
            {
                return false;
            }

            long scope = destination.Address.ScopeId;
            if (scope != 0)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(raw.Slice(24, 4), unchecked((uint)scope));
            }

            length = AddressLengthV6;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Reads a Darwin <c>sockaddr_in</c> or <c>sockaddr_in6</c> into <paramref name="addressOut"/> and <paramref name="port"/>.
    /// Returns false when the family is unknown, the length is short, or <paramref name="addressOut"/> cannot hold the address.
    /// </summary>
    internal static bool TryUnpackAddress(ReadOnlySpan<byte> raw, int length, Span<byte> addressOut, out int addressLength, out int port)
    {
        addressLength = 0;
        port = 0;
        if (length < AddressLengthV4 || raw.Length < length)
        {
            return false;
        }

        int family = raw[1];
        if (family == FamilyInet)
        {
            if (addressOut.Length < 4)
            {
                return false;
            }

            port = (raw[2] << 8) | raw[3];
            raw.Slice(4, 4).CopyTo(addressOut);
            addressLength = 4;
            return true;
        }

        if (family == FamilyInet6)
        {
            if (length < AddressLengthV6 || addressOut.Length < 16)
            {
                return false;
            }

            port = (raw[2] << 8) | raw[3];
            raw.Slice(8, 16).CopyTo(addressOut);
            addressLength = 16;
            return true;
        }

        return false;
    }

    /// <summary>
    /// One non-blocking <c>sendto</c>. True when the datagram was accepted. <paramref name="wouldBlock"/> is true on <c>EAGAIN</c>.
    /// Any other failure returns false so the caller can use the portable send.
    /// </summary>
    internal static bool TrySendOne(Socket socket, ReadOnlySpan<byte> datagram, IPEndPoint destination, out int sent, out bool wouldBlock)
    {
        sent = 0;
        wouldBlock = false;
        if (datagram.IsEmpty)
        {
            return false;
        }

        Span<byte> raw = stackalloc byte[AddressLengthV6];
        if (!TryPackAddress(destination, raw, out int addressLength))
        {
            return false;
        }

        if (SendProbe == null && !OperatingSystem.IsMacOS())
        {
            return false;
        }

        return SendLeased(socket, datagram, raw.Slice(0, addressLength), out sent, out wouldBlock);
    }

    /// <summary>
    /// Several non-blocking sends to one destination. One <c>sendmsg_x</c> carries the whole run; when the kernel refuses that call, the
    /// datagrams go one <c>sendto</c> at a time on the same packed <c>sockaddr</c>. <paramref name="wouldBlock"/> is true when a datagram sees
    /// <c>EAGAIN</c>. Datagrams already accepted stay in <paramref name="sentDatagrams"/>.
    /// </summary>
    internal static bool TrySendBatch(Socket socket, ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint destination, out int sentDatagrams, out int sentBytes, out bool wouldBlock)
    {
        sentDatagrams = 0;
        sentBytes = 0;
        wouldBlock = false;
        if (datagrams.Length == 0)
        {
            return false;
        }

        Span<byte> raw = stackalloc byte[AddressLengthV6];
        if (!TryPackAddress(destination, raw, out int addressLength))
        {
            return false;
        }

        // A single-datagram probe stands in for sendto, so the run goes one datagram at a time with the probe answering each call.
        if (SendProbe != null)
        {
            return SendBatchLeased(socket, datagrams, raw.Slice(0, addressLength), out sentDatagrams, out sentBytes, out wouldBlock);
        }

        // One datagram is a send, not a batch. No batch call here, or this host already refused it.
        if (datagrams.Length < 2 || !BatchSendAvailable)
        {
            return false;
        }

        if (SendBatchNative(socket, datagrams, raw.Slice(0, addressLength), out sentDatagrams, out sentBytes, out wouldBlock))
        {
            return true;
        }

        // A run the batch call would not carry keeps one sendto per datagram on the same packed address. Off macOS there is no such call,
        // and the caller's portable send takes over instead.
        if (!OperatingSystem.IsMacOS())
        {
            return false;
        }

        return SendBatchLeased(socket, datagrams, raw.Slice(0, addressLength), out sentDatagrams, out sentBytes, out wouldBlock);
    }

    /// <summary>
    /// One non-blocking <c>recvfrom</c>. True when a datagram was copied. False on <c>EAGAIN</c> or any other error,
    /// with no <see cref="SocketException"/> allocated for an empty queue.
    /// </summary>
    internal static bool TryReceiveOne(Socket socket, Span<byte> buffer, Span<byte> rawAddress, out int addressLength, out int received)
    {
        addressLength = 0;
        received = 0;
        if (buffer.IsEmpty || rawAddress.IsEmpty)
        {
            return false;
        }

        if (ReceiveProbe == null && !OperatingSystem.IsMacOS())
        {
            return false;
        }

        return ReceiveLeased(socket, buffer, rawAddress, out addressLength, out received);
    }

    /// <summary>
    /// The datagrams the socket already holds, in one <c>recvmsg_x</c>. Returns the count copied, zero when the queue is empty, or -1 when the
    /// batch call cannot be used on this host, so the caller drains with <see cref="TryReceiveOne"/>. Each source is the raw
    /// <c>sockaddr</c> the kernel gave, written at a stride of <see cref="AddressLengthV6"/>.
    /// </summary>
    internal static int TryReceiveBatch(Socket socket, Span<byte> storage, int sliceBytes, int limit, Span<int> lengths, Span<byte> rawAddresses, Span<int> addressLengths)
    {
        if (!BatchReceiveAvailable || sliceBytes <= 0 || limit <= 0)
        {
            return -1;
        }

        SafeSocketHandle? handle = null;
        bool added = false;
        try
        {
            handle = socket.SafeHandle;
            handle.DangerousAddRef(ref added);
            if (!added)
            {
                return -1;
            }

            if (!TryDescriptor(socket, out int fd))
            {
                return -1;
            }

            return MacUdpNative.TryReceiveBatch(fd, storage, sliceBytes, limit, lengths, rawAddresses, addressLengths);
        }
        catch (ObjectDisposedException)
        {
            return -1;
        }
        finally
        {
            if (added)
            {
                handle!.DangerousRelease();
            }
        }
    }

    // One sendmsg_x for the run. False when the call cannot carry it, and the caller then sends one datagram at a time.
    private static bool SendBatchNative(Socket socket, ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, ReadOnlySpan<byte> address, out int sentDatagrams, out int sentBytes, out bool wouldBlock)
    {
        sentDatagrams = 0;
        sentBytes = 0;
        wouldBlock = false;
        SafeSocketHandle? handle = null;
        bool added = false;
        try
        {
            handle = socket.SafeHandle;
            handle.DangerousAddRef(ref added);
            if (!added)
            {
                return false;
            }

            if (!TryDescriptor(socket, out int fd))
            {
                return false;
            }

            return MacUdpNative.TrySendBatch(fd, datagrams, address, out sentDatagrams, out sentBytes, out wouldBlock);
        }
        catch (ObjectDisposedException)
        {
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

    private static bool SendLeased(Socket socket, ReadOnlySpan<byte> datagram, ReadOnlySpan<byte> address, out int sent, out bool wouldBlock)
    {
        sent = 0;
        wouldBlock = false;
        SafeSocketHandle? handle = null;
        bool added = false;
        try
        {
            handle = socket.SafeHandle;
            handle.DangerousAddRef(ref added);
            if (!added)
            {
                return false;
            }

            bool haveFd = TryDescriptor(socket, out int fd);
            for (int attempt = 0; attempt < 5; attempt++)
            {
                int result;
                int error;
                if (SendProbe != null)
                {
                    result = SendProbe(out error);
                }
                else if (!haveFd)
                {
                    wouldBlock = true;
                    return false;
                }
                else
                {
                    result = MacUdpNative.Send(fd, datagram, address, MessageDontWait, out error);
                }

                if (result >= 0)
                {
                    sent = result;
                    return true;
                }

                if (error == Interrupted)
                {
                    continue;
                }

                wouldBlock = error == Again || error == NoBuffers;
                return false;
            }

            return false;
        }
        catch (ObjectDisposedException)
        {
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

    private static bool SendBatchLeased(Socket socket, ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, ReadOnlySpan<byte> address, out int sentDatagrams, out int sentBytes, out bool wouldBlock)
    {
        sentDatagrams = 0;
        sentBytes = 0;
        wouldBlock = false;
        SafeSocketHandle? handle = null;
        bool added = false;
        try
        {
            handle = socket.SafeHandle;
            handle.DangerousAddRef(ref added);
            if (!added)
            {
                return false;
            }

            bool haveFd = TryDescriptor(socket, out int fd);
            if (SendProbe == null && !haveFd)
            {
                wouldBlock = true;
                return false;
            }

            for (int i = 0; i < datagrams.Length; i++)
            {
                ReadOnlySpan<byte> datagram = datagrams.Span[i].Span;
                if (datagram.IsEmpty)
                {
                    return sentDatagrams > 0;
                }

                int sendResult = TrySendDatagram(fd, datagram, address, out bool blocked);
                if (sendResult < 0)
                {
                    wouldBlock = blocked;
                    return sentDatagrams > 0 || wouldBlock;
                }

                if (sendResult == 0)
                {
                    return sentDatagrams > 0;
                }

                sentDatagrams++;
                sentBytes += sendResult;
            }

            return true;
        }
        catch (ObjectDisposedException)
        {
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

    private static int TrySendDatagram(int fd, ReadOnlySpan<byte> datagram, ReadOnlySpan<byte> address, out bool blocked)
    {
        blocked = false;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            int result;
            int error;
            if (SendProbe != null)
            {
                result = SendProbe(out error);
            }
            else
            {
                result = MacUdpNative.Send(fd, datagram, address, MessageDontWait, out error);
            }

            if (result >= 0)
            {
                return result;
            }

            if (error == Interrupted)
            {
                continue;
            }

            blocked = error == Again || error == NoBuffers;
            return -1;
        }

        return 0;
    }

    private static bool ReceiveLeased(Socket socket, Span<byte> buffer, Span<byte> rawAddress, out int addressLength, out int received)
    {
        addressLength = 0;
        received = 0;
        SafeSocketHandle? handle = null;
        bool added = false;
        try
        {
            handle = socket.SafeHandle;
            handle.DangerousAddRef(ref added);
            if (!added)
            {
                return false;
            }

            bool haveFd = TryDescriptor(socket, out int fd);
            for (int attempt = 0; attempt < 5; attempt++)
            {
                int result;
                int error;
                int fromLength;
                if (ReceiveProbe != null)
                {
                    result = ReceiveProbe(buffer, rawAddress, out fromLength, out error);
                }
                else if (!haveFd)
                {
                    return false;
                }
                else
                {
                    result = MacUdpNative.Receive(fd, buffer, rawAddress, MessageDontWait, out fromLength, out error);
                }

                if (result >= 0)
                {
                    received = result;
                    addressLength = fromLength;
                    return true;
                }

                if (error != Interrupted)
                {
                    return false;
                }
            }

            return false;
        }
        catch (ObjectDisposedException)
        {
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

    /// <summary>The descriptor behind a socket, or false when the handle is not a descriptor number this process can use.</summary>
    internal static bool TryDescriptor(Socket socket, out int fd)
    {
        long raw = socket.Handle.ToInt64();
        if (raw <= 0 || raw > int.MaxValue)
        {
            fd = 0;
            return false;
        }

        fd = (int)raw;
        return true;
    }

    private static void WritePort(Span<byte> raw, int port)
    {
        raw[2] = (byte)(port >> 8);
        raw[3] = (byte)port;
    }
}
