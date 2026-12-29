using System;
using System.Buffers;
using System.Runtime.InteropServices;
using System.Threading;

namespace Titanium.Quic.UdpOffload;

/// <summary>
/// Darwin socket calls. The managed QUIC assembly does not P/Invoke, so every syscall sits with the other UDP offload imports: the
/// single-datagram <c>sendto</c> and <c>recvfrom</c>, and the XNU batch calls <c>sendmsg_x</c> and <c>recvmsg_x</c>.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Major Vulnerability", "S6640:Unsafe code blocks should not be used", Justification = "sendto, recvfrom, sendmsg_x, and recvmsg_x write into caller-sized spans. The pointers do not escape the call.")]
internal static unsafe partial class MacUdpNative // NOSONAR S6640 -- the socket calls use caller-sized spans.
{
    /// <summary><c>MSG_DONTWAIT</c> on Darwin. One call does not wait, and the socket stays blocking.</summary>
    internal const int MessageDontWait = 0x80;

    /// <summary>Bytes in a Darwin <c>sockaddr_in</c>.</summary>
    internal const int AddressLengthV4 = 16;

    /// <summary>Bytes in a Darwin <c>sockaddr_in6</c>.</summary>
    internal const int AddressLengthV6 = 28;

    /// <summary><c>EINTR</c> on Darwin. The call was interrupted and can be issued again.</summary>
    internal const int Interrupted = 4;

    /// <summary><c>EAGAIN</c> on Darwin. A non-blocking call found a full send buffer, or an empty receive queue.</summary>
    internal const int Again = 35;

    /// <summary>
    /// <c>ENOBUFS</c> on Darwin. The kernel had no buffer for this datagram right now. It is a transient refusal of the same
    /// kind as <c>EAGAIN</c> and is treated the same way: the datagram stays the caller's, and nothing was sent.
    /// </summary>
    internal const int NoBuffers = 55;

    /// <summary><c>ENOSYS</c> on Darwin. The kernel has no such call.</summary>
    internal const int NoSystemCall = 78;

    /// <summary><c>EOPNOTSUPP</c> on Darwin, which is also <c>ENOTSUP</c>.</summary>
    internal const int NotSupported = 102;

    /// <summary>
    /// The most datagrams one <c>sendmsg_x</c> or <c>recvmsg_x</c> call takes here. Darwin accepts far more, but a batch this size fits one
    /// pooled bucket of payload and stays well under the kernel's own per-call ceiling.
    /// </summary>
    internal const int MaximumBatch = 32;

    /// <summary>Bytes in the batched-send scratch. One pooled bucket, so a batch send never rents a large-object buffer.</summary>
    internal const int BatchScratchBytes = 65_536;

    /// <summary>
    /// XNU <c>struct msghdr_x</c>. The layout is the same on arm64 and x64 Darwin: every pointer is 8 bytes, <c>socklen_t</c> is 4, and
    /// <c>msg_iov</c> starts at 16 because it needs 8-byte alignment. Every offset is declared, so the managed batch cannot drift from the
    /// kernel struct on either architecture.
    /// </summary>
    [StructLayout(LayoutKind.Explicit, Size = Size)]
    internal struct MessageHeaderX
    {
        /// <summary>Bytes in one <c>msghdr_x</c>.</summary>
        internal const int Size = 56;

        /// <summary><c>void* msg_name</c>.</summary>
        [FieldOffset(0)]
        internal IntPtr Name;

        /// <summary><c>socklen_t msg_namelen</c>.</summary>
        [FieldOffset(8)]
        internal uint NameLength;

        /// <summary><c>struct iovec* msg_iov</c>.</summary>
        [FieldOffset(16)]
        internal IntPtr Vector;

        /// <summary><c>int msg_iovlen</c>.</summary>
        [FieldOffset(24)]
        internal int VectorCount;

        /// <summary><c>void* msg_control</c>.</summary>
        [FieldOffset(32)]
        internal IntPtr Control;

        /// <summary><c>socklen_t msg_controllen</c>.</summary>
        [FieldOffset(40)]
        internal uint ControlLength;

        /// <summary><c>int msg_flags</c>.</summary>
        [FieldOffset(44)]
        internal int Flags;

        /// <summary><c>size_t msg_datalen</c>. <c>recvmsg_x</c> writes back the bytes it copied.</summary>
        [FieldOffset(48)]
        internal nuint DataLength;
    }

    /// <summary>Darwin <c>struct iovec</c>. 16 bytes on arm64 and x64, which is what <see cref="MessageHeaderX.Vector"/> points at.</summary>
    [StructLayout(LayoutKind.Explicit, Size = Size)]
    internal struct IoVector
    {
        /// <summary>Bytes in one <c>iovec</c>.</summary>
        internal const int Size = 16;

        /// <summary><c>void* iov_base</c>.</summary>
        [FieldOffset(0)]
        internal IntPtr Base;

        /// <summary><c>size_t iov_len</c>.</summary>
        [FieldOffset(8)]
        internal nuint Length;
    }

    /// <summary>
    /// Stands in for <c>sendmsg_x</c> so the marshalling below runs on every host. It receives the header array exactly as the kernel would, and
    /// returns the number of messages accepted, or a negative value with <paramref name="error"/> set to the errno.
    /// </summary>
    internal delegate int SendBatchHook(int descriptor, MessageHeaderX[] headers, int count, out int error);

    /// <summary>
    /// Stands in for <c>recvmsg_x</c>. It fills each header's <see cref="MessageHeaderX.DataLength"/> and <see cref="MessageHeaderX.NameLength"/>
    /// the way the kernel would, and returns the count, or a negative value with <paramref name="error"/> set to the errno.
    /// </summary>
    internal delegate int ReceiveBatchHook(int descriptor, MessageHeaderX[] headers, int count, out int error);

    [ThreadStatic]
    internal static SendBatchHook? SendHook;

    [ThreadStatic]
    internal static ReceiveBatchHook? ReceiveHook;

    private static bool _sendUnavailable;

    private static bool _receiveUnavailable;

    [ThreadStatic]
    private static MessageHeaderX[]? t_headers;

    [ThreadStatic]
    private static IoVector[]? t_vectors;

    [ThreadStatic]
    private static MemoryHandle[]? t_handles;

    // Each scratch array is pinned once. A batch call does not wait, so nothing else reads them while it is in flight.
    internal static MessageHeaderX[] Headers => t_headers ??= GC.AllocateUninitializedArray<MessageHeaderX>(MaximumBatch, pinned: true);

    internal static IoVector[] Vectors => t_vectors ??= GC.AllocateUninitializedArray<IoVector>(MaximumBatch, pinned: true);

    // Caller datagrams are pinned for the single sendmsg_x call and unpinned in a finally, so no payload is copied.
    private static MemoryHandle[] Handles => t_handles ??= new MemoryHandle[MaximumBatch];

    /// <summary>True when a refused batch send left this host on one syscall per datagram.</summary>
    internal static bool SendBatchUnavailable => Volatile.Read(ref _sendUnavailable);

    /// <summary>True when a refused batch read left this host on one syscall per datagram.</summary>
    internal static bool ReceiveBatchUnavailable => Volatile.Read(ref _receiveUnavailable);

    /// <summary>
    /// Clears the refusal the two batch calls latch. A host that refused the call keeps one syscall per datagram for the life of the process,
    /// which is what a production socket wants; this lets a suite that drove a refusal put the host back on the batch path.
    /// </summary>
    internal static void ResetBatchAvailability()
    {
        Volatile.Write(ref _sendUnavailable, false);
        Volatile.Write(ref _receiveUnavailable, false);
    }

    /// <summary>
    /// One <c>sendmsg_x</c> for a run of datagrams to one destination. Returns false when the call cannot carry this run on this host, and the
    /// caller then sends one datagram at a time and reports the real error itself. Otherwise the out values describe what the kernel took.
    /// </summary>
    internal static bool TrySendBatch(int descriptor, ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, ReadOnlySpan<byte> address, out int sentDatagrams, out int sentBytes, out bool wouldBlock)
    {
        sentDatagrams = 0;
        sentBytes = 0;
        wouldBlock = false;
        if (Volatile.Read(ref _sendUnavailable))
        {
            return false;
        }

        ReadOnlySpan<ReadOnlyMemory<byte>> items = datagrams.Span;
        int count = address.IsEmpty ? 0 : BatchCount(items);
        if (count < 2)
        {
            // One datagram is a send, not a batch.
            return false;
        }

        MessageHeaderX[] headers = Headers;
        IoVector[] vectors = Vectors;
        MemoryHandle[] handles = Handles;
        int pinned = 0;
        try
        {
            for (int i = 0; i < count; i++)
            {
                // Only array-backed slices are pinned directly; any other memory takes the per-datagram fallback.
                if (!MemoryMarshal.TryGetArray(items[i], out _))
                {
                    return false;
                }

                handles[i] = items[i].Pin();
                pinned++;
            }

            fixed (byte* name = address)
            fixed (IoVector* vectorBase = vectors)
            {
                for (int i = 0; i < count; i++)
                {
                    int length = items[i].Length;
                    vectors[i].Base = (IntPtr)handles[i].Pointer;
                    vectors[i].Length = (nuint)length;
                    headers[i].Name = (IntPtr)name;
                    headers[i].NameLength = (uint)address.Length;
                    headers[i].Vector = (IntPtr)(vectorBase + i);
                    headers[i].VectorCount = 1;
                    headers[i].Control = IntPtr.Zero;
                    headers[i].ControlLength = 0;
                    headers[i].Flags = 0;
                    headers[i].DataLength = 0;
                }

                for (int attempt = 0; attempt < 5; attempt++)
                {
                    int result = SendMany(descriptor, headers, count, out int error);
                    if (result >= 0)
                    {
                        int accepted = result < count ? result : count;
                        for (int i = 0; i < accepted; i++)
                        {
                            sentBytes += items[i].Length;
                        }

                        sentDatagrams = accepted;
                        return true;
                    }

                    if (error == Interrupted)
                    {
                        continue;
                    }

                    if (error == Again || error == NoBuffers)
                    {
                        // The queue is full. What earlier calls accepted stays in the out values, and the caller drains the rest.
                        wouldBlock = true;
                        return true;
                    }

                    if (error == NotSupported || error == NoSystemCall)
                    {
                        // This kernel has no such call for this socket, so no later run tries it again.
                        Volatile.Write(ref _sendUnavailable, true);
                    }

                    // A refused batch leaves the caller on one sendto per datagram, which reports the real error itself.
                    return false;
                }

                return false;
            }
        }
        finally
        {
            for (int i = 0; i < pinned; i++)
            {
                handles[i].Dispose();
            }
        }
    }

    /// <summary>
    /// Reads the datagrams a socket already holds with one <c>recvmsg_x</c>. Returns the number copied, zero when the queue is empty, or -1 when
    /// the call cannot be used on this host, in which case the caller reads one datagram at a time and reports any real error itself. Each source
    /// is written as the raw <c>sockaddr</c> the kernel gave, at a stride of <see cref="AddressLengthV6"/>, with the length in <paramref name="nameLengths"/>.
    /// </summary>
    internal static int TryReceiveBatch(int descriptor, Span<byte> storage, int sliceBytes, int limit, Span<int> lengths, Span<byte> names, Span<int> nameLengths)
    {
        if (Volatile.Read(ref _receiveUnavailable))
        {
            return -1;
        }

        int count = limit < MaximumBatch ? limit : MaximumBatch;
        int slices = sliceBytes > 0 ? storage.Length / sliceBytes : 0;
        int sources = names.Length / AddressLengthV6;
        if (count > slices)
        {
            count = slices;
        }

        if (count > sources)
        {
            count = sources;
        }

        if (count <= 0 || lengths.Length < count || nameLengths.Length < count)
        {
            return -1;
        }

        MessageHeaderX[] headers = Headers;
        IoVector[] vectors = Vectors;
        fixed (byte* raw = storage)
        fixed (byte* name = names)
        fixed (IoVector* vectorBase = vectors)
        {
            for (int i = 0; i < count; i++)
            {
                vectors[i].Base = (IntPtr)(raw + ((long)i * sliceBytes));
                vectors[i].Length = (nuint)sliceBytes;
                headers[i].Name = (IntPtr)(name + ((long)i * AddressLengthV6));
                headers[i].NameLength = AddressLengthV6;
                headers[i].Vector = (IntPtr)(vectorBase + i);
                headers[i].VectorCount = 1;
                headers[i].Control = IntPtr.Zero;
                headers[i].ControlLength = 0;
                headers[i].Flags = 0;
                headers[i].DataLength = 0;
            }

            for (int attempt = 0; attempt < 5; attempt++)
            {
                int result = ReceiveMany(descriptor, headers, count, out int error);
                if (result >= 0)
                {
                    ReadBack(headers, result, lengths, nameLengths);
                    return result;
                }

                if (error == Interrupted)
                {
                    continue;
                }

                if (error == NotSupported || error == NoSystemCall)
                {
                    Volatile.Write(ref _receiveUnavailable, true);
                }

                // An empty queue is not a failure: the caller has nothing to drain and stops.
                return error == Again ? 0 : -1;
            }

            return -1;
        }
    }

    /// <summary>One non-blocking <c>sendto</c>. Returns the bytes sent, or -1 with <paramref name="error"/> set.</summary>
    internal static int Send(int fd, ReadOnlySpan<byte> datagram, ReadOnlySpan<byte> address, int flags, out int error)
    {
        fixed (byte* payload = datagram)
        fixed (byte* name = address)
        {
            nint result = sendto(fd, payload, (nuint)datagram.Length, flags, name, (uint)address.Length);
            error = result < 0 ? Marshal.GetLastPInvokeError() : 0;
            return result < 0 ? -1 : (int)result;
        }
    }

    /// <summary>One non-blocking <c>recvfrom</c>. Returns the bytes copied, or -1 with <paramref name="error"/> set.</summary>
    internal static int Receive(int fd, Span<byte> buffer, Span<byte> rawAddress, int flags, out int addressLength, out int error)
    {
        uint fromLength = (uint)rawAddress.Length;
        fixed (byte* payload = buffer)
        fixed (byte* name = rawAddress)
        {
            nint result = recvfrom(fd, payload, (nuint)buffer.Length, flags, name, &fromLength);
            addressLength = (int)fromLength;
            error = result < 0 ? Marshal.GetLastPInvokeError() : 0;
            return result < 0 ? -1 : (int)result;
        }
    }

    // How many datagrams one call carries: at most MaximumBatch, stopping at the first empty or missing datagram.
    private static int BatchCount(ReadOnlySpan<ReadOnlyMemory<byte>> items)
    {
        int count = items.Length < MaximumBatch ? items.Length : MaximumBatch;
        int fits = 0;
        for (int i = 0; i < count; i++)
        {
            if (items[i].Length <= 0)
            {
                break;
            }

            fits++;
        }

        return fits;
    }

    // The lengths and sources the kernel wrote back, laid out the way the caller's batch expects them.
    internal static void ReadBack(MessageHeaderX[] headers, int result, Span<int> lengths, Span<int> nameLengths)
    {
        for (int i = 0; i < result; i++)
        {
            lengths[i] = (int)headers[i].DataLength;
            int nameLength = (int)headers[i].NameLength;
            nameLengths[i] = nameLength > AddressLengthV6 ? AddressLengthV6 : nameLength;
        }
    }

    // The batch send itself: the hook when one stands in for the syscall, else one sendmsg_x for the whole run.
    private static int SendMany(int descriptor, MessageHeaderX[] headers, int count, out int error)
    {
        error = 0;
        if (SendHook is { } hook)
        {
            return hook(descriptor, headers, count, out error);
        }
        try
        {
            fixed (MessageHeaderX* headerBase = headers)
            {
                int result = sendmsg_x(descriptor, headerBase, (uint)count, MessageDontWait);
                error = result < 0 ? Marshal.GetLastPInvokeError() : 0;
                return result;
            }
        }
        catch (Exception exception) when (exception is EntryPointNotFoundException or DllNotFoundException)
        {
            // A host without the batch call keeps one sendto per datagram.
            Volatile.Write(ref _sendUnavailable, true);
            return -1;
        }
    }

    // The batch read itself: the hook when one stands in for the syscall, else one recvmsg_x.
    private static int ReceiveMany(int descriptor, MessageHeaderX[] headers, int count, out int error)
    {
        error = 0;
        if (ReceiveHook is { } hook)
        {
            return hook(descriptor, headers, count, out error);
        }

        try
        {
            fixed (MessageHeaderX* headerBase = headers)
            {
                int result = recvmsg_x(descriptor, headerBase, (uint)count, MessageDontWait);
                error = result < 0 ? Marshal.GetLastPInvokeError() : 0;
                return result;
            }
        }
        catch (Exception exception) when (exception is EntryPointNotFoundException or DllNotFoundException)
        {
            // A host without the batch call keeps one recvfrom per datagram.
            Volatile.Write(ref _receiveUnavailable, true);
            return -1;
        }
    }

#pragma warning disable RS0030
    [LibraryImport("/usr/lib/libSystem.B.dylib", EntryPoint = "sendto", SetLastError = true)]
    private static partial nint sendto(int socket, byte* buffer, nuint length, int flags, byte* to, uint toLength);

    [LibraryImport("/usr/lib/libSystem.B.dylib", EntryPoint = "recvfrom", SetLastError = true)]
    private static partial nint recvfrom(int socket, byte* buffer, nuint length, int flags, byte* from, uint* fromLength);

    // One call for a run of datagrams. XNU takes an array of msghdr_x, one per datagram, and returns the count it sent or read.
    [LibraryImport("/usr/lib/libSystem.B.dylib", EntryPoint = "sendmsg_x", SetLastError = true)]
    private static partial int sendmsg_x(int socket, MessageHeaderX* headers, uint count, int flags);

    [LibraryImport("/usr/lib/libSystem.B.dylib", EntryPoint = "recvmsg_x", SetLastError = true)]
    private static partial int recvmsg_x(int socket, MessageHeaderX* headers, uint count, int flags);
#pragma warning restore RS0030
}
