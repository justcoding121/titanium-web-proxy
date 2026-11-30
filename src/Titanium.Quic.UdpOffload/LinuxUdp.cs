using System;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Titanium.Quic.UdpOffload;

internal static unsafe partial class LinuxUdp
{
    internal const int SolUdp = 17;

    internal const int UdpSegment = 103;

    // The socket option that asks the kernel to hand a run of equal-sized datagrams over as one message, and the control message type
    // that reports the size of each piece.
    internal const int UdpGro = 104;

    private const int CmsgHeaderBytes = 16;

    private const int MessageDontWait = 0x40;

    private const int AddressLength = 16;

    [LibraryImport("libc", EntryPoint = "sendmmsg", SetLastError = true)]
    private static partial int SendMany(int descriptor, MMsgHdr* messages, uint length, int flags);

    [LibraryImport("libc", EntryPoint = "recvmmsg", SetLastError = true)]
    private static partial int ReceiveMany(int descriptor, MMsgHdr* messages, uint length, int flags, IntPtr timeout);

    internal static bool Send(Socket socket, ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint destination, bool segment, out int datagramsSent, out int bytes)
    {
        datagramsSent = 0;
        bytes = 0;
        if (!TryAddress(destination, out SockAddrIn address))
        {
            return false;
        }

        using DescriptorLease lease = DescriptorLease.Open(socket);
        if (!lease.Held)
        {
            return false;
        }

        return Send(lease.Value, datagrams, address, segment, out datagramsSent, out bytes);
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

    private static bool Send(int descriptor, ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, SockAddrIn address, bool segment, out int datagramsSent, out int bytes)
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
        int width = items[0].Length;

        // The kernel cuts one segmented send into pieces of the segment size and lets only the last piece be shorter.
        bool segmentable = width > 0;
        for (int i = 0; i < count; i++)
        {
            int length = items[i].Length;
            if (length == 0)
            {
                return false;
            }

            if (i < count - 1 ? length != width : length > width)
            {
                segmentable = false;
            }

            total += length;
        }

        // A flight from the session sits back to back in one buffer, so it is pinned and sent where it is. Only datagrams that do not
        // sit together are copied, into one scratch buffer per thread that holds them for the length of this call. The send does not
        // wait, so nothing else uses it meanwhile, and a send allocates nothing after the buffer has grown to the size it needs.
        if (MemoryMarshal.TryGetArray(items[0], out ArraySegment<byte> first) && first.Array is { } array)
        {
            int end = first.Offset + first.Count;
            bool adjacent = true;
            for (int i = 1; i < count; i++)
            {
                if (!MemoryMarshal.TryGetArray(items[i], out ArraySegment<byte> part) || !ReferenceEquals(part.Array, array) || part.Offset != end)
                {
                    adjacent = false;
                    break;
                }

                end += part.Count;
            }

            if (adjacent)
            {
                fixed (byte* inPlace = &array[first.Offset])
                {
                    return SendPinned(descriptor, inPlace, items, width, segmentable && segment, address, out datagramsSent, out bytes);
                }
            }
        }

        byte[] storage = SendScratch;
        if (storage.Length < total)
        {
            storage = GC.AllocateUninitializedArray<byte>(Math.Max(total, storage.Length * 2), pinned: true);
            SendScratch = storage;
        }

        int offset = 0;
        for (int i = 0; i < count; i++)
        {
            items[i].Span.CopyTo(storage.AsSpan(offset));
            offset += items[i].Length;
        }

        fixed (byte* raw = storage)
        {
            return SendPinned(descriptor, raw, items, width, segmentable && segment, address, out datagramsSent, out bytes);
        }
    }

    // Sends the datagrams, which lie back to back from raw, as segmented sends when segmentable, and otherwise as one sendmmsg.
    private static bool SendPinned(int descriptor, byte* raw, ReadOnlySpan<ReadOnlyMemory<byte>> items, int width, bool segmentable, SockAddrIn address, out int datagramsSent, out int bytes)
    {
        datagramsSent = 0;
        bytes = 0;
        int count = items.Length;
        {
            SockAddrIn name = address;
            if (segmentable && count > 1)
            {
                // A segmented send carries at most 64 pieces and 65,507 bytes, so a long flight of full packets goes out as a few of them.
                // A flight that the kernel refuses part way reports what it sent, and the caller sends the rest one at a time.
                int perCall = Math.Min(MaxSendBatch, MaxSegmentedBytes / width);
                int done = 0;
                int doneBytes = 0;
                while (perCall >= 2 && count - done >= 2)
                {
                    int take = Math.Min(perCall, count - done);
                    int chunk = 0;
                    for (int i = 0; i < take; i++)
                    {
                        chunk += items[done + i].Length;
                    }

                    if (!SendSegment(descriptor, raw + doneBytes, chunk, width, &name))
                    {
                        break;
                    }

                    done += take;
                    doneBytes += chunk;
                }

                if (done > 0)
                {
                    datagramsSent = done;
                    bytes = doneBytes;
                    return true;
                }
            }

            MMsgHdr* header = stackalloc MMsgHdr[count];
            IoVector* vector = stackalloc IoVector[count];
            int cursor = 0;
            for (int i = 0; i < count; i++)
            {
                int length = items[i].Length;
                vector[i] = new IoVector { Base = (IntPtr)(raw + cursor), Length = (nuint)length };
                header[i] = default;
                header[i].Header.Name = (IntPtr)(&name);
                header[i].Header.NameLength = AddressLength;
                header[i].Header.Iov = (IntPtr)(vector + i);
                header[i].Header.IovLength = 1;
                cursor += length;
            }

            int sent = SendMany(descriptor, header, (uint)count, 0);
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
    }

    private static bool SendSegment(int descriptor, byte* raw, int total, int width, SockAddrIn* name)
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
        header.Header.NameLength = AddressLength;
        header.Header.Iov = (IntPtr)(&vector);
        header.Header.IovLength = 1;
        header.Header.Control = (IntPtr)(&control);
        header.Header.ControlLength = 24;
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

    /// <summary>
    /// Reads the datagrams a socket already holds with one <c>recvmmsg</c>. The storage, the headers, and the source
    /// addresses are allocated once and pinned, so a call allocates nothing. Every message has its own
    /// <c>msg_name</c>, so each datagram keeps the address it came from.
    /// </summary>
    internal sealed class ReceiveBatch
    {
        internal const int Capacity = 32;

        internal const int SliceBytes = 65536;

        // The most datagrams one Take hands out.
        internal const int TakeCapacity = 256;

        private const int ControlBytes = 64;

        private readonly byte[] _storage = GC.AllocateUninitializedArray<byte>(Capacity * SliceBytes, pinned: true);

        private readonly MMsgHdr[] _headers = GC.AllocateArray<MMsgHdr>(Capacity, pinned: true);

        private readonly IoVector[] _vectors = GC.AllocateArray<IoVector>(Capacity, pinned: true);

        private readonly SockAddrIn[] _names = GC.AllocateArray<SockAddrIn>(Capacity, pinned: true);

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
            unsafe
            {
                byte* raw = (byte*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref _storage[0]);
                byte* control = (byte*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref _controls[0]);
                for (int i = 0; i < Capacity; i++)
                {
                    _vectors[i] = new IoVector { Base = (IntPtr)(raw + ((long)i * SliceBytes)), Length = SliceBytes };
                    fixed (IoVector* vector = &_vectors[i])
                    fixed (SockAddrIn* name = &_names[i])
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
                int length = (int)_headers[_cursorMessage].Length;
                int remaining = length - _cursorOffset;
                if (remaining <= 0)
                {
                    _cursorMessage++;
                    _cursorOffset = 0;
                    continue;
                }

                int segment = _segmentSize[_cursorMessage];
                int size = segment > 0 && segment < remaining ? segment : remaining;
                _takenStart[taken] = (_cursorMessage * SliceBytes) + _cursorOffset;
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
        internal ReadOnlySpan<byte> Taken(int index) => _storage.AsSpan(_takenStart[index], _takenLength[index]);

        /// <summary>Writes the four address bytes of the source of datagram <paramref name="index"/> from the last <see cref="Take"/> and returns its port.</summary>
        internal int TakenRemoteAddress(int index, Span<byte> address) => RemoteAddress(_takenMessage[index], address);

        internal unsafe int FillCoalesced(int descriptor, int limit)
        {
            limit = Math.Min(limit, Capacity);
            for (int i = 0; i < limit; i++)
            {
                _headers[i].Header.NameLength = AddressLength;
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
        private static unsafe int SegmentSizeOf(byte* control, int length)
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

        internal void Set(int count) => _count = count;

        internal ReadOnlySpan<byte> Datagram(int index) => _storage.AsSpan(index * SliceBytes, (int)_headers[index].Length);

        /// <summary>Writes the four address bytes of datagram <paramref name="index"/> in network order and returns its port, without allocating.</summary>
        internal int RemoteAddress(int index, Span<byte> address)
        {
            SockAddrIn name = _names[index];
            // The address is stored as the kernel wrote it (network order), so copying its memory keeps that order.
            System.Runtime.InteropServices.MemoryMarshal.Write(address, in name.Address);
            return (name.Port >> 8) | ((name.Port & 0xff) << 8);
        }

        internal IPEndPoint Remote(int index)
        {
            SockAddrIn name = _names[index];
            int port = (name.Port >> 8) | ((name.Port & 0xff) << 8);
            return new IPEndPoint(new IPAddress(name.Address), port);
        }

        internal unsafe int Fill(int descriptor, int limit)
        {
            limit = Math.Min(limit, Capacity);
            for (int i = 0; i < limit; i++)
            {
                _headers[i].Header.NameLength = AddressLength;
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

    /// <summary>Stores up to <paramref name="limit"/> queued datagrams in <paramref name="batch"/> without waiting. Returns 0 when none are queued.</summary>
    internal static int Receive(Socket socket, ReceiveBatch batch, int limit)
    {
        batch.Clear();
        if (socket.AddressFamily != AddressFamily.InterNetwork)
        {
            return 0;
        }

        using DescriptorLease lease = DescriptorLease.Open(socket);
        if (!lease.Held)
        {
            return 0;
        }

        int got = batch.Fill(lease.Value, limit);
        batch.Set(got);
        return got;
    }

    /// <summary>
    /// Stores up to <paramref name="limit"/> queued messages in <paramref name="batch"/> without waiting, for a socket that has <c>UDP_GRO</c> on, and
    /// returns how many. Each message can hold several datagrams; <see cref="ReceiveBatch.Take"/> cuts them. Returns 0 when none are queued.
    /// </summary>
    internal static int ReceiveCoalesced(Socket socket, ReceiveBatch batch, int limit)
    {
        batch.Clear();
        if (socket.AddressFamily != AddressFamily.InterNetwork)
        {
            return 0;
        }

        using DescriptorLease lease = DescriptorLease.Open(socket);
        if (!lease.Held)
        {
            return 0;
        }

        return batch.FillCoalesced(lease.Value, limit);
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

    private static bool TryAddress(IPEndPoint destination, out SockAddrIn address)
    {
        address = default;
        if (destination.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        byte[] ip = destination.Address.GetAddressBytes();
        address.Family = 2;
        address.Port = (ushort)((destination.Port >> 8) | (destination.Port << 8));
        address.Address = (uint)ip[0] | ((uint)ip[1] << 8) | ((uint)ip[2] << 16) | ((uint)ip[3] << 24);
        return true;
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
            long raw = handle.DangerousGetHandle().ToInt64();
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

    [StructLayout(LayoutKind.Sequential, Size = 16)]
    private struct SockAddrIn
    {
        internal ushort Family;
        internal ushort Port;
        internal uint Address;
        internal ulong Zero;
    }
}
