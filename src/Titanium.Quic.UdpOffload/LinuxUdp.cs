using System;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;

namespace Titanium.Quic.UdpOffload;

[System.Diagnostics.CodeAnalysis.SuppressMessage("Major Vulnerability", "S6640:Unsafe code blocks should not be used", Justification = "recvmmsg and sendmmsg take kernel vectors. Each length stays inside the rented batch.")]
internal static unsafe partial class LinuxUdp // NOSONAR S6640 -- recvmmsg and sendmmsg vectors stay inside the rented batch.
{
    internal const int SolUdp = 17;

    internal const int UdpSegment = 103;

    // The socket option that asks the kernel to hand a run of equal-sized datagrams over as one message, and the control message type
    // that reports the size of each piece.
    internal const int UdpGro = 104;

    private const int CmsgHeaderBytes = 16;

    internal const int MessageDontWait = 0x40;

    internal const int AgainErrno = 11;

    internal const int InterruptedErrno = 4;

    [ThreadStatic]
    internal static LinuxSendProbe? Probe;

    [ThreadStatic]
    internal static LinuxSendHook? SendHook;

    internal static int SendCount;

    // Per-thread so a one-thread loop can count its own send calls while other tests send in parallel.
    [ThreadStatic]
    internal static int ThreadSendCount;

    [ThreadStatic]
    internal static bool UseForcedErrno;

    [ThreadStatic]
    internal static int ForcedErrno;

    internal delegate LinuxSendDisposition LinuxSendProbe(ReadOnlySpan<byte> datagram, IPEndPoint destination, out int sent);

    internal delegate int LinuxSendHook(int flags);

    /// <summary>AF_INET.</summary>
    internal const int FamilyInet = 2;

    /// <summary>AF_INET6.</summary>
    internal const int FamilyInet6 = 10;

    /// <summary>The <c>msg_namelen</c> and <c>sockaddr_in</c> size of an IPv4 address.</summary>
    internal const int AddressLengthV4 = 16;

    /// <summary>The <c>msg_namelen</c> and <c>sockaddr_in6</c> size of an IPv6 address.</summary>
    internal const int AddressLengthV6 = 28;

    /// <summary>The <c>sa_family_t</c> and <c>sin6_addr</c> offset of an IPv6 socket address, and of an IPv4 one.</summary>
    private const int FamilyOffset = 0;

    private const int PortOffset = 2;

    private const int AddressOffsetV4 = 4;

    private const int AddressOffsetV6 = 8;

    [LibraryImport("libc", EntryPoint = "sendmmsg", SetLastError = true)]
    private static partial int SendMany(int descriptor, MMsgHdr* messages, uint length, int flags);

    [LibraryImport("libc", EntryPoint = "recvmmsg", SetLastError = true)]
    private static partial int ReceiveMany(int descriptor, MMsgHdr* messages, uint length, int flags, IntPtr timeout);

    internal enum LinuxSendDisposition : byte
    {
        Sent = 0,
        WouldBlock = 1,
        Unsupported = 2,
        Failed = 3,
    }

    internal static bool IsWouldBlock(int errno) => errno == AgainErrno;

    internal static LinuxSendDisposition ClassifySend(int result, int errno, int length, out int sent)
    {
        if (result > 0)
        {
            sent = length;
            return LinuxSendDisposition.Sent;
        }

        sent = 0;
        if (result < 0 && IsWouldBlock(errno))
            return LinuxSendDisposition.WouldBlock;
        return LinuxSendDisposition.Failed;
    }

    /// <summary>
    ///     One datagram with <c>MSG_DONTWAIT</c>. The socket's blocking mode is left alone, so a
    ///     concurrent receive is not turned into a non-blocking socket. <see cref="LinuxSendDisposition.WouldBlock"/>,
    ///     <see cref="LinuxSendDisposition.Unsupported"/>, and <see cref="LinuxSendDisposition.Failed"/>
    ///     send nothing.
    /// </summary>
    internal static LinuxSendDisposition TrySendOne(Socket socket, ReadOnlySpan<byte> datagram, IPEndPoint destination, out int sent)
    {
        if (datagram.IsEmpty)
        {
            sent = 0;
            return LinuxSendDisposition.Failed;
        }

        LinuxSendProbe? probe = Probe;
        if (probe != null)
            return probe(datagram, destination, out sent);

        if (!OperatingSystem.IsLinux() && SendHook == null)
        {
            sent = 0;
            return LinuxSendDisposition.Unsupported;
        }

        return SendOneDontWait(socket, datagram, destination, out sent);
    }

    private static unsafe LinuxSendDisposition SendOneDontWait(Socket socket, ReadOnlySpan<byte> datagram, IPEndPoint destination, out int sent)
    {
        sent = 0;
        if (datagram.IsEmpty || !TryAddress(destination, out SockAddr address, out int nameLength))
            return LinuxSendDisposition.Failed;

        using DescriptorLease lease = DescriptorLease.Open(socket);
        if (!lease.Held)
            return LinuxSendDisposition.Unsupported;

        for (int attempt = 0; attempt < 5; attempt++)
        {
            int result;
            fixed (byte* raw = datagram)
            {
                result = SendOneFlags(lease.Value, raw, datagram.Length, &address, nameLength, MessageDontWait);
            }

            if (result > 0)
            {
                sent = datagram.Length;
                return LinuxSendDisposition.Sent;
            }

            int errno = CurrentErrno();
            if (errno == InterruptedErrno)
                continue;
            return ClassifySend(result, errno, datagram.Length, out sent);
        }

        return LinuxSendDisposition.Failed;
    }

    private static int CurrentErrno() =>
        UseForcedErrno ? ForcedErrno : Marshal.GetLastPInvokeError();

    private static unsafe int SendOneFlags(int descriptor, byte* raw, int length, SockAddr* name, int nameLength, int flags)
    {
        IoVector vector = new() { Base = (IntPtr)raw, Length = (nuint)length };
        MMsgHdr header = default;
        header.Header.Name = (IntPtr)name;
        header.Header.NameLength = (uint)nameLength;
        header.Header.Iov = (IntPtr)(&vector);
        header.Header.IovLength = 1;
        LinuxSendHook? hook = SendHook;
        if (hook != null)
            return hook(flags);
        Interlocked.Increment(ref SendCount);
        ThreadSendCount++;
        return SendMany(descriptor, &header, 1, flags);
    }

    internal static bool Send(Socket socket, ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint destination, bool segment, out int datagramsSent, out int bytes)    {
        datagramsSent = 0;
        bytes = 0;
        if (!TryAddress(destination, out SockAddr address, out int nameLength))
        {
            return false;
        }

        using DescriptorLease lease = DescriptorLease.Open(socket);
        if (!lease.Held)
        {
            return false;
        }

        return Send(lease.Value, datagrams, address, nameLength, segment, out datagramsSent, out bytes);
    }

    private static bool Send(int descriptor, ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, SockAddr address, int nameLength, bool segment, out int datagramsSent, out int bytes)
    {
        datagramsSent = 0;
        bytes = 0;
        int count = datagrams.Length;
        if (count == 0 || count > MaxSendBatch)
        {
            return false;
        }

        ReadOnlySpan<ReadOnlyMemory<byte>> items = datagrams.Span;
        int total = 0;
        for (int i = 0; i < count; i++)
        {
            int length = items[i].Length;
            if (length == 0)
            {
                return false;
            }

            total += length;
        }

        // A batch the session drained sits back to back in one buffer, and that buffer is used in place. Copying it would
        // run one memmove of the whole batch per send, which a bulk allocation profile showed as the largest managed cost
        // on the way out. Anything else is copied into the thread's scratch, which the send does not wait on, so the copy
        // stays valid for the call.
        byte[] storage;
        int storageOffset;
        if (TryGetContiguous(items, out byte[]? shared, out int sharedOffset))
        {
            storage = shared;
            storageOffset = sharedOffset;
        }
        else
        {
            storage = SendScratch;
            if (storage.Length < total)
            {
                storage = GC.AllocateUninitializedArray<byte>(Math.Max(total, storage.Length * 2), pinned: true);
                SendScratch = storage;
            }

            storageOffset = 0;
            int at = 0;
            for (int i = 0; i < count; i++)
            {
                items[i].Span.CopyTo(storage.AsSpan(at));
                at += items[i].Length;
            }
        }

        fixed (byte* raw = storage)
        {
            byte* start = raw + storageOffset;
            SockAddr name = address;
            var send = new DatagramSend(descriptor, start, &name, nameLength);
            if (segment && count > 1 && BatchHasRun(items) && TrySendRuns(in send, items, count, out datagramsSent, out bytes))
            {
                return true;
            }

            return SendManyMessages(in send, items, count, out datagramsSent, out bytes);
        }
    }

    /// <summary>
    /// True when every datagram of <paramref name="items"/> is a slice of one array, in order and back to back. The drain of a
    /// connection writes its sealed datagrams that way, so the batch can go to the kernel in place instead of through a copy.
    /// </summary>
    internal static bool TryGetContiguous(ReadOnlySpan<ReadOnlyMemory<byte>> items, out byte[] shared, out int offset)
    {
        shared = Array.Empty<byte>();
        offset = 0;
        if (items.IsEmpty || !MemoryMarshal.TryGetArray(items[0], out ArraySegment<byte> first) || first.Array is null)
        {
            return false;
        }

        int end = first.Offset + first.Count;
        for (int i = 1; i < items.Length; i++)
        {
            if (!MemoryMarshal.TryGetArray(items[i], out ArraySegment<byte> part)
                || !ReferenceEquals(part.Array, first.Array)
                || part.Offset != end)
            {
                return false;
            }

            end += part.Count;
        }

        shared = first.Array;
        offset = first.Offset;
        return true;
    }

    private readonly unsafe struct DatagramSend
    {
        internal readonly int Descriptor;
        internal readonly byte* Raw;
        internal readonly SockAddr* Name;
        internal readonly int NameLength;

        internal DatagramSend(int descriptor, byte* raw, SockAddr* name, int nameLength)
        {
            Descriptor = descriptor;
            Raw = raw;
            Name = name;
            NameLength = nameLength;
        }
    }

    // Equal-sized datagrams leave as one segmented send, including one shorter piece at the end of a run.
    // A batch whose sizes change in the middle is several of those runs, not one datagram per packet.
    private static bool TrySendRuns(in DatagramSend send, ReadOnlySpan<ReadOnlyMemory<byte>> items, int count, out int datagramsSent, out int bytes)
    {
        datagramsSent = 0;
        bytes = 0;
        int index = 0;
        int sentBytes = 0;
        while (index < count)
        {
            int run = EqualRun(items, index);
            if (run >= 2)
            {
                int chunk = 0;
                for (int n = 0; n < run; n++)
                {
                    chunk += items[index + n].Length;
                }

                if (!SendSegment(send.Descriptor, send.Raw + sentBytes, chunk, items[index].Length, send.Name, send.NameLength))
                {
                    break;
                }

                index += run;
                sentBytes += chunk;
                continue;
            }

            int one = items[index].Length;
            if (!SendOne(send.Descriptor, send.Raw + sentBytes, one, send.Name, send.NameLength))
            {
                break;
            }

            index++;
            sentBytes += one;
        }

        if (index > 0)
        {
            datagramsSent = index;
            bytes = sentBytes;
            return true;
        }

        return false;
    }

    private static bool SendManyMessages(in DatagramSend send, ReadOnlySpan<ReadOnlyMemory<byte>> items, int count, out int datagramsSent, out int bytes)
    {
        datagramsSent = 0;
        bytes = 0;
        MMsgHdr* header = stackalloc MMsgHdr[count];
        IoVector* vector = stackalloc IoVector[count];
        int cursor = 0;
        for (int i = 0; i < count; i++)
        {
            int length = items[i].Length;
            vector[i] = new IoVector { Base = (IntPtr)(send.Raw + cursor), Length = (nuint)length };
            header[i] = default;
            header[i].Header.Name = (IntPtr)send.Name;
            header[i].Header.NameLength = (uint)send.NameLength;
            header[i].Header.Iov = (IntPtr)(vector + i);
            header[i].Header.IovLength = 1;
            cursor += length;
        }

        Interlocked.Increment(ref SendCount);
        ThreadSendCount++;
        int sent = SendMany(send.Descriptor, header, (uint)count, 0);
        if (sent <= 0)
        {
            return false;
        }

        for (int i = 0; i < sent; i++)
        {
            bytes += items[i].Length;
        }

        datagramsSent = sent;
        return true;
    }

    private static bool BatchHasRun(ReadOnlySpan<ReadOnlyMemory<byte>> items)
    {
        for (int i = 0; i < items.Length; i++)
        {
            if (EqualRun(items, i) >= 2)
            {
                return true;
            }
        }

        return false;
    }

    // Equal sizes, then at most one shorter piece when that piece is not the start of its own equal run.
    private static int EqualRun(ReadOnlySpan<ReadOnlyMemory<byte>> items, int start)
    {
        int width = items[start].Length;
        if (width <= 0)
        {
            return 1;
        }

        int perCall = Math.Min(MaxSendBatch, MaxSegmentedBytes / width);
        int run = 1;
        int total = width;
        int next = start + 1;
        while (next < items.Length && run < perCall && items[next].Length == width && total + width <= MaxSegmentedBytes)
        {
            total += width;
            run++;
            next++;
        }

        if (next < items.Length && run < MaxSendBatch)
        {
            int shorter = items[next].Length;
            bool ownRun = next + 1 < items.Length && items[next + 1].Length == shorter;
            if (shorter > 0 && shorter < width && !ownRun && total + shorter <= MaxSegmentedBytes)
            {
                run++;
            }
        }

        return run;
    }

    private static unsafe bool SendOne(int descriptor, byte* raw, int length, SockAddr* name, int nameLength) // NOSONAR S6640 -- one sendmmsg vector; length is the caller byte count.
    {
        IoVector vector = new() { Base = (IntPtr)raw, Length = (nuint)length };
        MMsgHdr header = default;
        header.Header.Name = (IntPtr)name;
        header.Header.NameLength = (uint)nameLength;
        header.Header.Iov = (IntPtr)(&vector);
        header.Header.IovLength = 1;
        Interlocked.Increment(ref SendCount);
        ThreadSendCount++;
        return SendMany(descriptor, &header, 1, 0) == 1;
    }

    private static bool SendSegment(int descriptor, byte* raw, int total, int width, SockAddr* name, int nameLength)
    {
        SegmentControl control = new()
        {
            Length = 18,
            Level = SolUdp,
            Type = UdpSegment,
            Size = (ushort)width,
        };
        IoVector vector = new() { Base = (IntPtr)raw, Length = (nuint)total };
        MMsgHdr header = default;
        header.Header.Name = (IntPtr)name;
        header.Header.NameLength = (uint)nameLength;
        header.Header.Iov = (IntPtr)(&vector);
        header.Header.IovLength = 1;
        header.Header.Control = (IntPtr)(&control);
        header.Header.ControlLength = 24;
        Interlocked.Increment(ref SendCount);
        ThreadSendCount++;
        return SendMany(descriptor, &header, 1, 0) == 1;
    }

    // The most datagrams one call takes. A segmented send is limited by the kernel to 64 pieces and 65,507 bytes, and a refused one falls back to sendmmsg.
    private const int MaxSendBatch = 64;

    private const int MaxSegmentedBytes = 65507;

    [ThreadStatic]
    private static byte[]? _sendScratch;

    private static byte[] SendScratch
    {
        get => _sendScratch ??= GC.AllocateUninitializedArray<byte>(65536, pinned: true);
        set => _sendScratch = value;
    }

    internal static int Receive(Socket socket, Span<byte> buffer, Span<int> counts)
    {
        if (counts.Length == 0 || buffer.Length < counts.Length)
        {
            return 0;
        }

        using DescriptorLease lease = DescriptorLease.Open(socket);
        if (!lease.Held)
        {
            return 0;
        }

        return Receive(lease.Value, buffer, counts);
    }

    private static int Receive(int descriptor, Span<byte> buffer, Span<int> counts)
    {
        int count = counts.Length;
        int slice = buffer.Length / count;
        if (slice < 1)
        {
            return 0;
        }

        byte[] storage = new byte[slice * count];
        var headers = new MMsgHdr[count];
        var vectors = new IoVector[count];
        fixed (byte* raw = storage)
        fixed (MMsgHdr* header = headers)
        fixed (IoVector* vector = vectors)
        {
            for (int i = 0; i < count; i++)
            {
                vector[i] = new IoVector { Base = (IntPtr)(raw + (i * slice)), Length = (nuint)slice };
                header[i].Header.Iov = (IntPtr)(vector + i);
                header[i].Header.IovLength = 1;
            }

            int got = ReceiveMany(descriptor, header, (uint)count, MessageDontWait, IntPtr.Zero);
            if (got <= 0)
            {
                return 0;
            }

            for (int i = 0; i < got; i++)
            {
                int length = (int)headers[i].Length;
                if (length < 0 || length > slice)
                {
                    return 0;
                }

                storage.AsSpan(i * slice, length).CopyTo(buffer[(i * slice)..]);
                counts[i] = length;
            }

            return got;
        }
    }

    /// <summary>Stores up to <paramref name="limit"/> queued datagrams in <paramref name="batch"/> without waiting. Returns 0 when none are queued.</summary>
    internal static int Receive(Socket socket, ReceiveBatch batch, int limit)
    {
        batch.Clear();
        AddressFamily family = socket.AddressFamily;
        if (family != AddressFamily.InterNetwork && family != AddressFamily.InterNetworkV6)
        {
            return 0;
        }

        using DescriptorLease lease = DescriptorLease.Open(socket);
        if (!lease.Held)
        {
            return 0;
        }

        int got = batch.Fill(lease.Value, limit, (int)family);
        batch.Set(got);
        return got;
    }

    /// <summary>
    /// Reads the datagrams a socket already holds with one <c>recvmmsg</c>. The storage, the headers, and the source
    /// addresses are allocated once and pinned, so a call allocates nothing. Every message has its own
    /// <c>msg_name</c>, so each datagram keeps the address it came from.
    /// </summary>
    internal sealed class ReceiveBatch
    {
        internal const int Capacity = 32;

        // One datagram, or one GRO run. A segmented send is up to 65507 bytes, so each slot is 64 KiB.
        internal const int SliceBytes = 65536;

        // The most datagrams one Take hands out.
        internal const int TakeCapacity = 256;

        private const int ControlBytes = 64;

        // One pinned slot per message. A single Capacity * SliceBytes slab is 2 MiB and lands on the large-object heap.
        private readonly byte[][] _slots = new byte[Capacity][];

        private readonly MMsgHdr[] _headers = GC.AllocateArray<MMsgHdr>(Capacity, pinned: true);

        private readonly IoVector[] _vectors = GC.AllocateArray<IoVector>(Capacity, pinned: true);

        private readonly SockAddr[] _names = GC.AllocateArray<SockAddr>(Capacity, pinned: true);

        // One control-message area per message. The kernel writes the segment size of a coalesced message here.
        private readonly byte[] _controls = GC.AllocateArray<byte>(Capacity * ControlBytes, pinned: true);

        private readonly int[] _segmentSize = new int[Capacity];

        // The messages the last coalescing read stored and how far they have been handed out as datagrams.
        private int _messages;

        private int _cursorMessage;

        private int _cursorOffset;

        // The datagrams the last Take handed out: where each one starts in the storage, how long it is, and which message it came from.
        private readonly int[] _takenStart = new int[TakeCapacity];

        private readonly int[] _takenLength = new int[TakeCapacity];

        private readonly int[] _takenMessage = new int[TakeCapacity];

        private int _count;

        internal ReceiveBatch()
        {
            unsafe // NOSONAR S6640 -- pinned recvmsg vectors stay inside this batch.
            {
                byte* control = (byte*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref _controls[0]);
                for (int i = 0; i < Capacity; i++)
                {
                    byte[] slot = GC.AllocateUninitializedArray<byte>(SliceBytes, pinned: true);
                    _slots[i] = slot;
                    byte* raw = (byte*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref slot[0]);
                    _vectors[i] = new IoVector { Base = (IntPtr)raw, Length = SliceBytes };
                    fixed (IoVector* vector = &_vectors[i])
                    fixed (SockAddr* name = &_names[i])
                    {
                        _headers[i].Header.Iov = (IntPtr)vector;
                        _headers[i].Header.IovLength = 1;
                        _headers[i].Header.Name = (IntPtr)name;
                        _headers[i].Header.Control = (IntPtr)(control + (i * ControlBytes));
                    }
                }
            }
        }

        /// <summary>Gets how many datagrams the last <see cref="LinuxUdp.Receive(Socket, ReceiveBatch, int)"/> stored.</summary>
        internal int Count => _count;

        internal void Clear()
        {
            _count = 0;
            _messages = 0;
            _cursorMessage = 0;
            _cursorOffset = 0;
        }

        /// <summary>True while a coalescing read still holds datagrams that <see cref="Take"/> has not handed out.</summary>
        internal bool HasPending => _cursorMessage < _messages;

        /// <summary>Hands out up to <paramref name="limit"/> of the datagrams a coalescing read stored, cutting each coalesced message at its segment size. Returns how many.</summary>
        internal int Take(int limit)
        {
            limit = Math.Min(limit, TakeCapacity);
            int taken = 0;
            while (taken < limit && _cursorMessage < _messages)
            {
                int length = (int)_headers[_cursorMessage].Length;                int remaining = length - _cursorOffset;
                if (remaining <= 0)
                {
                    _cursorMessage++;
                    _cursorOffset = 0;
                    continue;
                }

                int segment = _segmentSize[_cursorMessage];
                int size = segment > 0 && segment < remaining ? segment : remaining;
                _takenStart[taken] = _cursorOffset;
                _takenLength[taken] = size;
                _takenMessage[taken] = _cursorMessage;
                taken++;
                _cursorOffset += size;
                if (_cursorOffset >= length)
                {
                    _cursorMessage++;
                    _cursorOffset = 0;
                }
            }

            _count = taken;
            return taken;
        }

        /// <summary>The bytes of datagram <paramref name="index"/> from the last <see cref="Take"/>.</summary>
        internal ReadOnlySpan<byte> Taken(int index) => _slots[_takenMessage[index]].AsSpan(_takenStart[index], _takenLength[index]);

        /// <summary>Writes the four address bytes of the source of datagram <paramref name="index"/> from the last <see cref="Take"/> and returns its port.</summary>
        internal int TakenRemoteAddress(int index, Span<byte> address) => RemoteAddress(_takenMessage[index], address);

        /// <summary>
        /// The socket address the kernel filled for message <paramref name="index"/>. <see cref="MsgHdr.Name"/> is the pointer
        /// handed to <c>recvmmsg</c> and <see cref="MsgHdr.NameLength"/> is the length the kernel wrote back. Both refer to
        /// the pinned <see cref="SockAddr"/> slot for that message.
        /// </summary>
        private unsafe ref SockAddr AddressOf(int index) // NOSONAR S6640 -- msg_name points at this batch's pinned sockaddr slot.
        {
            ref MsgHdr header = ref _headers[index].Header;
            if (header.Name != IntPtr.Zero && header.NameLength >= 2)
            {
                return ref *(SockAddr*)header.Name;
            }

            return ref _names[index];
        }

        internal unsafe int FillCoalesced(int descriptor, int limit, int family) // NOSONAR S6640 -- recvmmsg fills caller-sized message slots.
        {
            limit = Math.Min(limit, Capacity);
            int nameLength = NameLengthOf((AddressFamily)family);
            for (int i = 0; i < limit; i++)
            {
                _headers[i].Header.NameLength = (uint)nameLength;
                _headers[i].Header.Flags = 0;
                _headers[i].Header.ControlLength = ControlBytes;
                _headers[i].Length = 0;
                _segmentSize[i] = 0;
            }

            int got;
            fixed (MMsgHdr* header = _headers)
            {
                got = ReceiveMany(descriptor, header, (uint)limit, MessageDontWait, IntPtr.Zero);
            }

            if (got <= 0)
            {
                _messages = 0;
                _cursorMessage = 0;
                _cursorOffset = 0;
                return 0;
            }

            fixed (byte* control = _controls)
            {
                for (int i = 0; i < got; i++)
                {
                    _segmentSize[i] = SegmentSizeOf(control + (i * ControlBytes), (int)Math.Min(_headers[i].Header.ControlLength, (nuint)ControlBytes));
                }
            }

            _messages = got;
            _cursorMessage = 0;
            _cursorOffset = 0;
            return got;
        }

        // Walks the control messages of one received message for the UDP_GRO one, which carries the size of every piece but the last.
        private static unsafe int SegmentSizeOf(byte* control, int length) => GroSegmentSize(control, length); // NOSONAR S6640 -- control length is the kernel cmsg size.

        internal void Set(int count) => _count = count;

        internal ReadOnlySpan<byte> Datagram(int index) => _slots[index].AsSpan(0, (int)_headers[index].Length);

        /// <summary>
        /// Writes the address bytes of datagram <paramref name="index"/> in network order and returns its port, without allocating. IPv4 writes four
        /// bytes and IPv6 sixteen, matching the source family of the datagram.
        /// </summary>
        internal int RemoteAddress(int index, Span<byte> address)
            => CopyAddress(ref AddressOf(index), address);

        internal IPEndPoint Remote(int index) => EndpointOf(ref AddressOf(index));

        internal unsafe int Fill(int descriptor, int limit, int family) // NOSONAR S6640 -- recvmmsg fills caller-sized message slots.
        {
            limit = Math.Min(limit, Capacity);
            int nameLength = NameLengthOf(family);
            for (int i = 0; i < limit; i++)
            {
                _headers[i].Header.NameLength = (uint)nameLength;
                _headers[i].Header.Flags = 0;
                _headers[i].Header.ControlLength = 0;
                _headers[i].Length = 0;
            }

            fixed (MMsgHdr* header = _headers)
            {
                int got = ReceiveMany(descriptor, header, (uint)limit, MessageDontWait, IntPtr.Zero);
                return got < 0 ? 0 : got;
            }
        }
    }

    /// <summary>
    /// Stores up to <paramref name="limit"/> queued messages in <paramref name="batch"/> without waiting, for a socket that has <c>UDP_GRO</c> on, and
    /// returns how many. Each message can hold several datagrams; <see cref="ReceiveBatch.Take"/> cuts them. Returns 0 when none are queued.
    /// </summary>
    internal static int ReceiveCoalesced(Socket socket, ReceiveBatch batch, int limit)
    {
        batch.Clear();
        AddressFamily family = socket.AddressFamily;
        if (family != AddressFamily.InterNetwork && family != AddressFamily.InterNetworkV6)
        {
            return 0;
        }

        using DescriptorLease lease = DescriptorLease.Open(socket);
        if (!lease.Held)
        {
            return 0;
        }

        return batch.FillCoalesced(lease.Value, limit, (int)family);
    }

    /// <summary>
    /// The <c>UDP_GRO</c> segment size in a receive control buffer, or 0 when that message is absent.
    /// Every piece but the last has this size. <see cref="ReceiveBatch"/> and the io_uring receive path both use it.
    /// </summary>
    internal static unsafe int GroSegmentSize(byte* control, int length) // NOSONAR S6640 -- walks a cmsg buffer of the given length.
    {
        int at = 0;
        while (at + CmsgHeaderBytes <= length)
        {
            nuint size = *(nuint*)(control + at);
            int level = *(int*)(control + at + 8);
            int type = *(int*)(control + at + 12);
            if (size < CmsgHeaderBytes || at + (long)size > length)
            {
                return 0;
            }

            if (level == SolUdp && type == UdpGro)
            {
                int data = (int)size - CmsgHeaderBytes;
                if (data >= 4)
                {
                    return *(int*)(control + at + CmsgHeaderBytes);
                }

                if (data >= 2)
                {
                    return *(ushort*)(control + at + CmsgHeaderBytes);
                }

                return 0;
            }

            at += (int)((size + 7) & ~(nuint)7);
        }

        return 0;
    }

    /// <summary>Turns on <c>UDP_GRO</c> through the base library's raw socket option. Returns false when the kernel does not take it.</summary>
    internal static bool TryEnableGro(Socket socket)
    {
        try
        {
            Span<byte> on = stackalloc byte[4];
            BitConverter.TryWriteBytes(on, 1);
            socket.SetRawSocketOption(SolUdp, UdpGro, on);
            return true;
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

    private static int NameLengthOf(AddressFamily family) =>
        family == AddressFamily.InterNetworkV6 ? AddressLengthV6 : AddressLengthV4;

    private static int NameLengthOf(int family) => NameLengthOf((AddressFamily)family);

    // The address of a received message in network order, and its port in host order. The kernel writes the family and address in network order,
    // so the bytes are copied as they sit.
    private static int CopyAddress(ref SockAddr name, Span<byte> address)
    {
        int port = (name.Port >> 8) | ((name.Port & 0xff) << 8);
        if (name.Family == FamilyInet6)
        {
            name.Sixteen(address);
            return port;
        }

        name.Four(address);
        return port;
    }

    private static IPEndPoint EndpointOf(ref SockAddr name)
    {
        int port = (name.Port >> 8) | ((name.Port & 0xff) << 8);
        Span<byte> raw = stackalloc byte[16];
        if (name.Family == FamilyInet6)
        {
            name.Sixteen(raw);
        }
        else
        {
            name.Four(raw);
        }

        return new IPEndPoint(new IPAddress(raw[..(name.Family == FamilyInet6 ? 16 : 4)]), port);
    }

    internal static bool TryAddress(IPEndPoint destination, out SockAddr address, out int nameLength)
    {
        address = default;
        if (destination.AddressFamily == AddressFamily.InterNetwork)
        {
            Span<byte> ip = stackalloc byte[16];
            if (!destination.Address.TryWriteBytes(ip, out int written) || written != 4)
            {
                nameLength = 0;
                return false;
            }

            address.Family = FamilyInet;
            address.Port = (ushort)((destination.Port >> 8) | (destination.Port << 8));
            address.Address = (uint)ip[0] | ((uint)ip[1] << 8) | ((uint)ip[2] << 16) | ((uint)ip[3] << 24);
            nameLength = AddressLengthV4;
            return true;
        }

        if (destination.AddressFamily == AddressFamily.InterNetworkV6)
        {
            address.Family = FamilyInet6;
            address.Port = (ushort)((destination.Port >> 8) | (destination.Port << 8));
            address.Scope = (uint)destination.Address.ScopeId;
            Span<byte> sixteen = stackalloc byte[16];
            destination.Address.TryWriteBytes(sixteen, out _);
            address.SetSixteen(sixteen);
            nameLength = AddressLengthV6;
            return true;
        }

        nameLength = 0;
        return false;
    }

    private readonly struct DescriptorLease : IDisposable
    {
        private readonly SafeSocketHandle _handle;

        private readonly bool _added;

        private DescriptorLease(SafeSocketHandle handle, bool added, int value)
        {
            _handle = handle;
            _added = added;
            Value = value;
            Held = added && value > 0;
        }

        internal int Value { get; }

        internal bool Held { get; }

        internal static DescriptorLease Open(Socket socket)
        {
            SafeSocketHandle handle = socket.SafeHandle;
            bool added = false;
            handle.DangerousAddRef(ref added);
            // The descriptor is the socket handle. AddRef above keeps it alive until Dispose.
            long raw = socket.Handle.ToInt64();
            int value = raw > 0 && raw <= int.MaxValue ? (int)raw : 0;
            return new DescriptorLease(handle, added, value);
        }

        public void Dispose()
        {
            if (_added)
            {
                _handle.DangerousRelease();
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoVector
    {
        internal IntPtr Base;
        internal nuint Length;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MsgHdr
    {
        internal IntPtr Name;
        internal uint NameLength;
        internal uint Pad0;
        internal IntPtr Iov;
        internal nuint IovLength;
        internal IntPtr Control;
        internal nuint ControlLength;
        internal int Flags;
        internal int Pad1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MMsgHdr
    {
        internal MsgHdr Header;
        internal uint Length;
        internal uint Pad;
    }

    [StructLayout(LayoutKind.Sequential, Size = 24)]
    private struct SegmentControl
    {
        internal nuint Length;
        internal int Level;
        internal int Type;
        internal ushort Size;
    }

    /// <summary>
    /// One socket address wide enough for IPv4 and IPv6. The kernel writes <c>sa_family</c>, the port, and the address in network order, and reads
    /// the same layout back, so the address bytes are copied through unchanged. IPv4 uses the four bytes at offset 4 and IPv6 the sixteen at offset 8,
    /// with its scope id at offset 24, which is exactly <c>sockaddr_in</c> and <c>sockaddr_in6</c>.
    /// </summary>
    [StructLayout(LayoutKind.Explicit, Size = 28)]
    internal struct SockAddr
    {
        [FieldOffset(FamilyOffset)]
        internal ushort Family;

        [FieldOffset(PortOffset)]
        internal ushort Port;

        /// <summary><c>sockaddr_in.sin_addr</c>, in network order.</summary>
        [FieldOffset(AddressOffsetV4)]
        internal uint Address;

        /// <summary><c>sockaddr_in6.sin6_addr</c>, in network order, held as two words so the struct stays unmanaged without a fixed buffer.</summary>
        [FieldOffset(AddressOffsetV6)]
        internal ulong V6Low;

        [FieldOffset(AddressOffsetV6 + 8)]
        internal ulong V6High;

        /// <summary><c>sockaddr_in6.sin6_scope_id</c>.</summary>
        [FieldOffset(AddressOffsetV6 + 16)]
        internal uint Scope;

        internal unsafe void Four(Span<byte> destination) // NOSONAR S6640 -- copies the IPv4 address bytes out of this sockaddr.
        {
            fixed (SockAddr* self = &this)
            {
                new ReadOnlySpan<byte>(self, AddressLengthV4).Slice(AddressOffsetV4, 4).CopyTo(destination);
            }
        }

        internal unsafe void Sixteen(Span<byte> destination) // NOSONAR S6640 -- copies the IPv6 address bytes out of this sockaddr.
        {
            fixed (SockAddr* self = &this)
            {
                new ReadOnlySpan<byte>(self, AddressLengthV6).Slice(AddressOffsetV6, 16).CopyTo(destination);
            }
        }

        internal unsafe void SetSixteen(ReadOnlySpan<byte> source) // NOSONAR S6640 -- writes the IPv6 address bytes into this sockaddr.
        {
            fixed (SockAddr* self = &this)
            {
                source[..16].CopyTo(new Span<byte>(self, AddressLengthV6).Slice(AddressOffsetV6, 16));
            }
        }
    }
}
