using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using Titanium.Quic.UdpOffload;

namespace Titanium.Quic;

/// <summary>One received UDP datagram and the remote endpoint the socket reported.</summary>
internal readonly struct UdpReceived
{
    internal UdpReceived(int count, IPEndPoint remote)
    {
        Count = count;
        Remote = remote;
    }

    internal int Count { get; }

    internal IPEndPoint Remote { get; }
}

/// <summary>
/// Packet socket used by the driver. A batch of datagrams uses <see cref="UdpOffloadBatch"/> when its probe accepts the call, and otherwise one send at a time.
/// Received ECN and a portable path-MTU socket API are still gaps.
/// </summary>
internal interface IUdpPacketTransport : IDisposable
{
    /// <summary>The bound local endpoint. The port is chosen by the operating system.</summary>
    IPEndPoint LocalEndpoint { get; }

    /// <summary>Largest UDP payload this socket will send.</summary>
    int MaximumDatagramSize { get; }

    /// <summary>True when the socket already has a datagram to read.</summary>
    bool DatagramPending { get; }

    /// <summary>Sends one datagram.</summary>
    ValueTask<int> SendAsync(ReadOnlyMemory<byte> datagram, IPEndPoint destination, CancellationToken cancellationToken);

    /// <summary>Sends the datagrams. A batch syscall is used when the offload probe has accepted it.</summary>
    ValueTask<int> SendBatchAsync(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint destination, CancellationToken cancellationToken);

    /// <summary>Posts one receive. Callers overlap several of these.</summary>
    ValueTask<UdpReceived> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken);

    /// <summary>
    /// Takes up to <paramref name="limit"/> datagrams the socket already holds, without waiting, and returns how many. Zero means none are queued or this
    /// transport has no batch read. Read them with <see cref="QueuedDatagram"/> and <see cref="QueuedRemote"/> before the next call. One reader only.
    /// </summary>
    int ReceiveQueued(int limit) => 0;

    /// <summary>Ends a read that <see cref="ReceiveQueued"/> started, after the caller is done with its datagrams.</summary>
    void ReleaseQueued()
    {
    }

    /// <summary>The payload of datagram <paramref name="index"/> from the last <see cref="ReceiveQueued"/>.</summary>
    ReadOnlySpan<byte> QueuedDatagram(int index) => default;

    /// <summary>The source address of datagram <paramref name="index"/> from the last <see cref="ReceiveQueued"/>.</summary>
    IPEndPoint QueuedRemote(int index) => throw new InvalidOperationException("This transport has no batch read.");

    /// <summary>The largest datagram a path-MTU search on this transport may probe. Zero means no search: the path stays at the base size.</summary>
    int PathProbeLimit => 0;
}

/// <summary>UDP socket. Addresses are pooled. Each receive is one <see cref="Socket.ReceiveFromAsync(Memory{byte}, SocketFlags, SocketAddress, CancellationToken)"/>.</summary>
internal sealed class UdpSocketTransport : IUdpPacketTransport
{
    internal const int RecommendedReceiveOverlap = 4;

    private const int IPv4Payload = 65507;

    private const int IPv6Payload = 65527;

    private const int LinuxReusePort = 15;

    private readonly Socket _socket;

    private const int RemoteCacheSize = 8;

    private readonly Stack<SocketAddress> _addresses = new();

    // The destination address of the send in progress. Only the holder of _send touches it.
    private SocketAddress? _sendAddress;

    private readonly IPEndPoint?[] _remotes = new IPEndPoint?[RemoteCacheSize];

    private int _remoteNext;

    // The peer a connection just heard from. The next datagram is almost always the same IPv4 source, so that one is compared without the cache lock.
    private IPEndPoint? _lastV4;

    private readonly object _gate = new();

    private readonly SemaphoreSlim _send = new(1, 1);

    // Storage for the batch read. Null when the offload is off or this is not Linux.
    private LinuxUdp.ReceiveBatch? _batch;

    // Storage for the non-blocking drain on Windows and macOS. Null when that drain is not holding datagrams.
    private PlainReceiveBatch? _plainBatch;

    // 0 not decided, 1 the batch read is on, 2 it is off.
    private int _batchMode;

    /// <param name="local">The endpoint to bind. Loopback on an ephemeral port when null.</param>
    /// <param name="receiveBufferBytes">A receive buffer size to ask for, or zero to keep the operating system default. The host may grant less.</param>
    internal UdpSocketTransport(IPEndPoint? local = null, int receiveBufferBytes = 0)
    {
        local ??= new IPEndPoint(IPAddress.Loopback, 0);
        _socket = new Socket(local.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        TryReusePort(_socket);
        if (receiveBufferBytes > 0)
        {
            try
            {
                _socket.ReceiveBufferSize = receiveBufferBytes;
            }
            catch (SocketException)
            {
                // The default buffer still works. A burst may lose datagrams that the peer then sends again.
            }
        }
        bool dontFragment = QuicDatagramSocket.TryEnableDontFragment(_socket);
        _socket.Bind(local);
        LocalEndpoint = (IPEndPoint)_socket.LocalEndPoint!;
        MaximumDatagramSize = local.AddressFamily == AddressFamily.InterNetworkV6 ? IPv6Payload : IPv4Payload;
        if (local.AddressFamily == AddressFamily.InterNetwork && UdpOffloadBatch.WindowsSendEnabled)
        {
            // Sends go out with a plain SendTo and fall back to SendToAsync when the socket would block. Receives are overlapped and do not care.
            _socket.Blocking = false;
            _windowsSend = true;
        }

        // macOS sends with the ordinary portable socket. The search needs the don't-fragment flag on this socket, so a probe above the interface MTU is
        // refused by the kernel and counted as lost, and is never cut into fragments that would arrive and confirm a size the path does not carry.
        _macSearch = dontFragment && local.AddressFamily == AddressFamily.InterNetwork && UdpOffloadBatch.MacOsPathSearchEnabled(ProbeCeiling);
    }

    // macOS path-MTU search: no send offload, no batch read. Only the datagram size changes.
    private readonly bool _macSearch;

    /// <summary>The size of the receive buffer the operating system gave this socket, in bytes.</summary>
    internal int ReceiveBufferBytes => _socket.ReceiveBufferSize;

    // Windows send offload: the socket is non-blocking, a send is synchronous, and a run of equal-sized datagrams goes out as one cut send (UDP_SEND_MSG_SIZE).
    private readonly bool _windowsSend;

    // The piece size now set on the socket, or zero. Only the holder of _send touches it.
    private int _sendSegment;

    // False once the socket refused a cut send. The datagrams then go one at a time.
    private bool _cutSendUsable = true;

    // Copies a run of datagrams that are not next to each other in memory. Only the holder of _send touches it.
    private byte[]? _cutScratch;

    public IPEndPoint LocalEndpoint { get; }

    public int MaximumDatagramSize { get; }

    public bool DatagramPending =>
        (OperatingSystem.IsMacOS() ? _socket.Poll(0, SelectMode.SelectRead) : _socket.Available > 0)
        || (_gro && _batch is { HasPending: true });

    /// <summary>
    /// True when a coalesced read already buffered datagrams that <see cref="ReceiveQueued"/> can take with no system call.
    /// This does not probe the socket. <see cref="DatagramPending"/> on Linux also calls <c>FIONREAD</c>, and the client must not:
    /// that ioctl takes the UDP receive-queue lock on a socket whose listener-side peer is already batching with <c>UDP_GRO</c>.
    /// </summary>
    internal bool LinuxBatchPending => _gro && _batch is { HasPending: true };

    /// <summary>
    /// The largest datagram that the measured platform reaches on a Linux path: its segment is 1472 bytes and the largest datagram it sends is 1476. A search
    /// never goes toward the loopback MTU. It applies on Linux with the offload on and on Windows with the send offload on (the Windows platform stack sends
    /// about 57 datagrams, data and acknowledgements, for 64 KiB where a 1200-byte path sends 96, and each datagram costs a send, a receive and a wake). Zero where
    /// the offload is off, which also leaves the path at 1200. On macOS the search runs over the ordinary socket with the don't-fragment flag on, with no
    /// send offload or batch read, and <c>TITANIUM_UDP_OFFLOAD=0</c> turns it off.
    /// </summary>
    internal const int ProbeCeiling = 1476;

    public int PathProbeLimit => ((OperatingSystem.IsLinux() && UdpOffloadBatch.IsEnabled) || _windowsSend || _macSearch) && _socket.AddressFamily == AddressFamily.InterNetwork ? ProbeCeiling : 0;

    /// <summary>
    /// Lets this transport ask the kernel to hand a run of datagrams over as one read (<c>UDP_GRO</c>) and cut it at the size the kernel reports. Only a
    /// transport with one reader can take it, because every read then goes through the coalescing path and a read that overlaps another would wait for
    /// datagrams that the first already took. The coalescing read costs a peek and a <c>recvmmsg</c> where a plain read costs one call, so it is started by
    /// bulk traffic (a run of full-size datagrams) and not by the first read; a handshake or a short exchange never pays it. With
    /// <paramref name="immediately"/> it starts now. Returns false, and changes nothing, off Linux, with the offload off, or when the probe did not accept it.
    /// </summary>
    internal bool EnableReceiveOffload(bool immediately = false)
    {
        if (_gro)
        {
            return true;
        }

        if (_groState == 0)
        {
            _groState = OperatingSystem.IsLinux() && _socket.AddressFamily == AddressFamily.InterNetwork && UdpOffloadBatch.GroSupported ? 1 : 2;
        }

        if (_groState != 1)
        {
            return false;
        }

        return !immediately || StartCoalescing();
    }

    /// <summary>True once the coalescing read is on for this transport.</summary>
    internal bool ReceiveOffloadActive => _gro;

    // 0 not asked, 1 allowed and waiting for bulk traffic, 2 not available here.
    private int _groState;

    // The coalescing read is on. Reads then wait with a peek and take their datagrams with recvmmsg.
    private bool _gro;

    private bool _bulk;

    private int _largeRun;

    // A datagram at least this long counts toward bulk traffic, and this many in a row start the coalescing read. A handshake has a few
    // full-size datagrams, and a short exchange has none.
    private const int BulkDatagramBytes = 1000;

    private const int BulkRun = 16;

    private bool StartCoalescing()
    {
        if (_gro)
        {
            return true;
        }

        if (!UdpOffloadBatch.TryEnableGro(_socket))
        {
            _groState = 2;
            return false;
        }

        _gro = true;
        return true;
    }

    // Windows and macOS have no GRO batch. The non-blocking drain stays off until the socket has taken a sustained run of
    // datagrams, of any size: a handshake has a handful on each socket, and a bulk connection's acknowledgements cross the
    // run during warm-up. Once it is on, it stays on for the life of the socket. Linux GRO keeps its own full-size run.
    private bool _plainDrain;

    private int _plainRun;

    internal bool PlainDrainArmed => _plainDrain;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void NoteReceived(int length)
    {
        if (OperatingSystem.IsLinux())
        {
            if (_groState != 1 || _gro)
            {
                return;
            }

            NoteLarge(length);
            return;
        }

        if (_plainDrain || (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS()))
        {
            return;
        }

        if (++_plainRun >= BulkRun)
        {
            _plainDrain = true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void NoteLarge(int length)
    {
        if (length < BulkDatagramBytes)
        {
            _largeRun = 0;
        }
        else if (++_largeRun >= BulkRun)
        {
            _bulk = true;
        }
    }

    private readonly object _groGate = new();

    private readonly byte[] _peek = new byte[1];

    // A coalescing read takes up to this many messages at once. Each can hold many datagrams, and what is not handed out yet stays in the batch.
    private const int CoalescedMessages = 16;

    public async ValueTask<int> SendAsync(ReadOnlyMemory<byte> datagram, IPEndPoint destination, CancellationToken cancellationToken)
    {
        if (datagram.Length > MaximumDatagramSize)
        {
            throw new ArgumentOutOfRangeException(nameof(datagram));
        }

        // One connection's datagram goes out with its own end point and no shared socket address, so two connections do not queue
        // behind one semaphore. SendTo with an IPEndPoint does not copy through a SocketAddress the caller has to own. A pooled
        // SocketAddress was tried and was wrong: two connections that rented concurrently threw ArgumentException ("Null is not a
        // valid value for e.RemoteEndPoint") and the HTTP/3 handler aborted the stream with H3_INTERNAL_ERROR, so the end point is
        // passed straight through instead.
        //
        // This is the whole single-datagram path on every host. It used to be Linux only, and Windows and macOS kept the global
        // _send semaphore and one shared SocketAddress for it: every connection on a listener socket then queued behind every other
        // connection's send. On Windows that held managed h3-h1c at a ceiling of about 17k rps at every concurrency from 8 to 128
        // while the process used a third of the box, which is a serialization point and not a cost. The cut send that needs a
        // shared piece size is the batch path below, and a single datagram never needs it. A datagram the batch path has left a
        // piece size on the socket for still has to be serialized, because the kernel would cut it, and that is the one case that
        // takes the old lock.
        if (!_windowsSend || datagram.Length <= Volatile.Read(ref _sendSegment))
        {
            return await SendPortableAsync(datagram, destination, cancellationToken).ConfigureAwait(false);
        }

        return await SendSerializedAsync(datagram, destination, cancellationToken).ConfigureAwait(false);
    }

    // A send that must not overlap a cut send on the same socket, because the piece size it set is still in force and this datagram is
    // longer than that piece. Only a path-MTU probe above the piece size reaches this, once per connection per search step, so the lock
    // is not on the steady path. The piece size is cleared first so this datagram goes out whole.
    private async ValueTask<int> SendSerializedAsync(ReadOnlyMemory<byte> datagram, IPEndPoint destination, CancellationToken cancellationToken)
    {
        if (!_send.Wait(0, cancellationToken))
        {
            await _send.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            ClearSegmentFor(datagram.Length);
            return await SendPortableAsync(datagram, destination, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _send.Release();
        }
    }

    // Linux: no shared semaphore, no rented socket address. The end point goes straight to the socket, which is what lets two
    // connections send at once. The send runs here, and the state machine only starts when the socket has to wait: a bulk
    // transfer's sends complete at once on loopback, and an async wrapper around them would box one per datagram.
    private ValueTask<int> SendPortableAsync(ReadOnlyMemory<byte> datagram, IPEndPoint destination, CancellationToken cancellationToken)
    {
        if (QuicPathCounters.Enabled)
        {
            QuicPathCounters.Send(1);
        }

        ValueTask<int> pending;
        try
        {
            pending = _socket.SendToAsync(datagram, SocketFlags.None, destination, cancellationToken);
        }
        catch (SocketException e) when (IsRefusedProbe(datagram.Length, e))
        {
            return new ValueTask<int>(0);
        }
        catch (NullReferenceException)
        {
            return new ValueTask<int>(0);
        }

        if (pending.IsCompletedSuccessfully)
        {
            return pending;
        }

        return SendPortableSlowAsync(pending, datagram.Length);
    }

    private async ValueTask<int> SendPortableSlowAsync(ValueTask<int> pending, int length)
    {
        try
        {
            return await pending.ConfigureAwait(false);
        }
        catch (SocketException e) when (IsRefusedProbe(length, e))
        {
            // A probe above the interface MTU, refused with the don't-fragment flag on. It is a lost probe: nothing went out, and
            // loss detection returns the size to the confirmed one.
            return 0;
        }
        catch (NullReferenceException)
        {
            // A close that overlaps this send clears the socket handle inside the operation.
            return 0;
        }
    }

    // A probe above the interface MTU (larger than the base size, never more than ProbeCeiling), refused by the kernel with the
    // don't-fragment flag on. Throwing would drop the datagrams queued behind it in the same flush.
    private bool IsRefusedProbe(int length, SocketException e) =>
        _macSearch && length is > QuicPathMtu.Base and <= ProbeCeiling && e.SocketErrorCode == SocketError.MessageSize;

    public async ValueTask<int> SendBatchAsync(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint destination, CancellationToken cancellationToken)
    {
        if (_windowsSend && datagrams.Length > 1)
        {
            return await SendBatchWindowsAsync(datagrams, destination, cancellationToken).ConfigureAwait(false);
        }

        if (OperatingSystem.IsLinux())
        {
            // The batch call is its own syscall on its own address, so it does not need the shared semaphore either.
            if (datagrams.Length > 1 && UdpOffloadBatch.TrySend(_socket, datagrams, destination, out int linuxSent, out int linuxBytes))
            {
                if (QuicPathCounters.Enabled)
                {
                    QuicPathCounters.Send(linuxSent);
                }

                for (int i = linuxSent; i < datagrams.Length; i++)
                {
                    linuxBytes += await SendPortableAsync(datagrams.Span[i], destination, cancellationToken).ConfigureAwait(false);
                }

                return linuxBytes;
            }

            int portable = 0;

            // A batch that the offload refused is still one send per datagram, on this connection's own end point.
            for (int i = 0; i < datagrams.Length; i++)
            {
                portable += await SendPortableAsync(datagrams.Span[i], destination, cancellationToken).ConfigureAwait(false);
            }

            return portable;
        }

        if (datagrams.Length > 1 && UdpOffloadBatch.TrySend(_socket, datagrams, destination, out int datagramsSent, out int bytes))
        {
            if (QuicPathCounters.Enabled)
            {
                QuicPathCounters.Send(datagramsSent);
            }

            for (int i = datagramsSent; i < datagrams.Length; i++)
            {
                bytes += await SendAsync(datagrams.Span[i], destination, cancellationToken).ConfigureAwait(false);
            }

            return bytes;
        }

        int sent = 0;
        for (int i = 0; i < datagrams.Length; i++)
        {
            sent += await SendAsync(datagrams.Span[i], destination, cancellationToken).ConfigureAwait(false);
        }

        return sent;
    }

    // A send on a non-blocking socket that finds no room in the send buffer reports WouldBlock. That returns false, and the caller sends it with SendToAsync.
    private bool TrySendNow(ReadOnlySpan<byte> data, SocketAddress address, out int sent)
    {
        try
        {
            sent = _socket.SendTo(data, SocketFlags.None, address);
            return true;
        }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.WouldBlock)
        {
            sent = 0;
            return false;
        }
    }

    // A datagram longer than the piece size set on the socket would be cut, so the cutting is turned off before it is sent. The caller holds _send.
    private void ClearSegmentFor(int length)
    {
        if (_sendSegment != 0 && length > _sendSegment)
        {
            UdpOffloadBatch.TrySetSendSegmentSize(_socket, 0);
            _sendSegment = 0;
        }
    }

    // How many datagrams from start go out as one cut send: equal-sized ones, then at most one shorter, within the size of one send.
    private static int CutRun(ReadOnlySpan<ReadOnlyMemory<byte>> items, int start)
    {
        int width = items[start].Length;
        if (width == 0)
        {
            return 1;
        }

        int total = width;
        int next = start + 1;
        while (next < items.Length && items[next].Length == width && total + width <= WindowsUdp.MaximumSendBytes)
        {
            total += width;
            next++;
        }

        if (next < items.Length && items[next].Length is > 0 && items[next].Length < width && total + items[next].Length <= WindowsUdp.MaximumSendBytes)
        {
            next++;
        }

        return next - start;
    }

    // The bytes of the datagrams as one block. A batch from the session sits back to back in one buffer and is used in place. Anything else is copied.
    private ReadOnlyMemory<byte> Join(ReadOnlySpan<ReadOnlyMemory<byte>> items)
    {
        if (MemoryMarshal.TryGetArray(items[0], out ArraySegment<byte> first) && first.Array is not null)
        {
            int end = first.Offset + first.Count;
            bool adjacent = true;
            for (int i = 1; i < items.Length; i++)
            {
                if (!MemoryMarshal.TryGetArray(items[i], out ArraySegment<byte> part) || !ReferenceEquals(part.Array, first.Array) || part.Offset != end)
                {
                    adjacent = false;
                    break;
                }

                end += part.Count;
            }

            if (adjacent)
            {
                return new ReadOnlyMemory<byte>(first.Array, first.Offset, end - first.Offset);
            }
        }

        byte[] scratch = _cutScratch ??= new byte[WindowsUdp.MaximumSendBytes];
        int length = 0;
        for (int i = 0; i < items.Length; i++)
        {
            items[i].Span.CopyTo(scratch.AsSpan(length));
            length += items[i].Length;
        }

        return new ReadOnlyMemory<byte>(scratch, 0, length);
    }

    private async ValueTask<int> SendBatchWindowsAsync(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint destination, CancellationToken cancellationToken)
    {
        if (!_send.Wait(0, cancellationToken))
        {
            await _send.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            SocketAddress address = _sendAddress is { } kept && kept.Family == destination.AddressFamily
                ? kept
                : _sendAddress = new SocketAddress(destination.AddressFamily);
            Write(address, destination);
            int sent = 0;
            int index = 0;
            while (index < datagrams.Length)
            {
                int run = _cutSendUsable ? CutRun(datagrams.Span, index) : 1;
                ReadOnlyMemory<byte> block = run == 1 ? datagrams.Span[index] : Join(datagrams.Span.Slice(index, run));
                if (run > 1)
                {
                    int width = datagrams.Span[index].Length;
                    if (_sendSegment != width)
                    {
                        if (!UdpOffloadBatch.TrySetSendSegmentSize(_socket, width))
                        {
                            _cutSendUsable = false;
                            continue;
                        }

                        _sendSegment = width;
                    }
                }
                else
                {
                    ClearSegmentFor(block.Length);
                }

                bool sentNow;
                int written = 0;
                try
                {
                    sentNow = TrySendNow(block.Span, address, out written);
                }
                catch (SocketException) when (run > 1)
                {
                    // The stack refused a cut send. The run goes out one datagram at a time from here on.
                    _cutSendUsable = false;
                    UdpOffloadBatch.TrySetSendSegmentSize(_socket, 0);
                    _sendSegment = 0;
                    continue;
                }

                if (!sentNow)
                {
                    written = await _socket.SendToAsync(block, SocketFlags.None, address, cancellationToken).ConfigureAwait(false);
                }

                if (QuicPathCounters.Enabled)
                {
                    QuicPathCounters.Send(run);
                }

                sent += written;
                index += run;
            }

            return sent;
        }
        catch (NullReferenceException)
        {
            // A close that overlaps this send clears the socket handle inside the operation.
            return 0;
        }
        finally
        {
            _send.Release();
        }
    }

    public ValueTask<UdpReceived> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        if (!_gro && !(_bulk && StartCoalescing()))
        {
            return ReceiveSocketAsync(buffer, cancellationToken);
        }

        // Datagrams already cut out of an earlier read come first, with no system call.
        return TakeOne(buffer.Span, fetch: false, out UdpReceived held)
            ? new ValueTask<UdpReceived>(held)
            : WaitCoalescedAsync(buffer, cancellationToken);
    }

    // The socket has UDP_GRO on, so a plain receive would return a whole run as one datagram without the size of its pieces. The wait is a peek of one
    // byte, which leaves the datagram queued, and the read that follows takes it with the control message that carries the size.
    private ValueTask<UdpReceived> WaitCoalescedAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        => RentOp().Start(buffer, coalesced: true, cancellationToken);

    private bool TakeOne(Span<byte> destination, bool fetch, out UdpReceived received)
    {
        received = default;
        lock (_groGate)
        {
            LinuxUdp.ReceiveBatch? batch = _batch;
            if (batch is null || !batch.HasPending)
            {
                if (!fetch)
                {
                    return false;
                }

                batch ??= UdpOffloadBatch.RentReceiveBatch();
                if (FetchCoalesced(batch) == 0)
                {
                    return false;
                }
            }

            _batch = batch;
            if (batch.Take(1) == 0)
            {
                ReleaseDrained();
                return false;
            }

            ReadOnlySpan<byte> datagram = batch.Taken(0);
            int count = Math.Min(datagram.Length, destination.Length);
            datagram[..count].CopyTo(destination);
            Span<byte> raw = stackalloc byte[4];
            int port = batch.TakenRemoteAddress(0, raw);
            received = new UdpReceived(count, EndpointFor(raw, port));
            ReleaseDrained();
            return true;
        }
    }

    // Reads the queued messages into the batch. When none came, or the socket is gone, the batch goes back to the pool and the transport holds nothing.
    // The caller holds the gate.
    private int FetchCoalesced(LinuxUdp.ReceiveBatch batch)
    {
        int messages = 0;
        try
        {
            messages = UdpOffloadBatch.TryReceiveCoalesced(_socket, batch, CoalescedMessages);
        }
        finally
        {
            if (messages == 0)
            {
                _batch = null;
                UdpOffloadBatch.ReturnReceiveBatch(batch);
            }
        }

        return messages;
    }

    // Gives the storage back once every datagram it held has been handed out. The caller holds the gate.
    private void ReleaseDrained()
    {
        LinuxUdp.ReceiveBatch? batch = _batch;
        if (batch is not null && !batch.HasPending)
        {
            _batch = null;
            UdpOffloadBatch.ReturnReceiveBatch(batch);
        }
    }

    private ValueTask<UdpReceived> ReceiveSocketAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        => RentOp().Start(buffer, coalesced: false, cancellationToken);

    public int ReceiveQueued(int limit)
    {
        if (_gro || (_bulk && StartCoalescing()))
        {
            return ReceiveQueuedCoalesced(limit);
        }

        if (_batchMode == 0)
        {
            _batchMode = _socket.AddressFamily == AddressFamily.InterNetwork && UdpOffloadBatch.ReceiveEnabled ? 1 : 2;
        }

        if (_batchMode != 1)
        {
            return ReceiveQueuedPlain(limit);
        }

        // A slice holds 65536 bytes and the largest UDP payload is 65527, so no datagram is cut short.
        LinuxUdp.ReceiveBatch batch = _batch ?? UdpOffloadBatch.RentReceiveBatch();
        int count = UdpOffloadBatch.TryReceive(_socket, batch, limit);
        if (count == 0)
        {
            UdpOffloadBatch.ReturnReceiveBatch(batch);
            _batch = null;
            return 0;
        }

        _batch = batch;
        if (_groState == 1)
        {
            for (int i = 0; i < count; i++)
            {
                NoteReceived(batch.Datagram(i).Length);
            }
        }

        return count;
    }

    /// <summary>
    /// Takes datagrams the socket already holds on Windows and macOS. The socket is non-blocking for the read (it already is when the Windows send
    /// offload is on), and the read stops at <see cref="SocketError.WouldBlock"/>, so an empty queue does not wait. <c>ReceiveFrom</c> rejects
    /// <c>MSG_DONTWAIT</c>, so a socket that is still blocking is switched for the drain and put back. Linux keeps the <c>recvmmsg</c> path,
    /// and anywhere else this returns zero, which is the portable path the caller already has.
    /// </summary>
    private int ReceiveQueuedPlain(int limit)
    {
        if (limit <= 0 || _socket.AddressFamily != AddressFamily.InterNetwork || (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS()))
        {
            return 0;
        }

        bool restoreBlocking = false;
        if (_socket.Blocking)
        {
            // Overlapped receives do not use this flag. It is put back before the next one is posted, including when the drain throws.
            try
            {
                _socket.Blocking = false;
                restoreBlocking = true;
            }
            catch (SocketException)
            {
                return 0;
            }
            catch (ObjectDisposedException)
            {
                return 0;
            }
        }

        try
        {
            return DrainPlain(limit, SocketFlags.None);
        }
        finally
        {
            if (restoreBlocking)
            {
                try
                {
                    _socket.Blocking = true;
                }
                catch (SocketException)
                {
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }

    private int DrainPlain(int limit, SocketFlags flags)
    {
        PlainReceiveBatch batch = _plainBatch ?? PlainReceiveBatch.Rent();
        _plainBatch = null;
        try
        {
            int count = batch.Fill(_socket, limit, flags, out int reads, out int stops);
            if (QuicPathCounters.Enabled)
            {
                QuicPathCounters.ReceiveFrom(reads, stops);
            }

            if (count == 0)
            {
                PlainReceiveBatch.Return(batch);
                return 0;
            }

            _plainBatch = batch;
            return count;
        }
        catch
        {
            PlainReceiveBatch.Return(batch);
            throw;
        }
    }

    private int ReceiveQueuedCoalesced(int limit)
    {
        lock (_groGate)
        {
            LinuxUdp.ReceiveBatch? batch = _batch;
            if (batch is null || !batch.HasPending)
            {
                batch ??= UdpOffloadBatch.RentReceiveBatch();
                if (FetchCoalesced(batch) == 0)
                {
                    return 0;
                }
            }

            _batch = batch;
            int taken = batch.Take(limit);
            if (taken == 0)
            {
                ReleaseDrained();
            }

            return taken;
        }
    }

    public void ReleaseQueued()
    {
        if (_plainBatch is not null)
        {
            PlainReceiveBatch held = _plainBatch;
            _plainBatch = null;
            PlainReceiveBatch.Return(held);
            return;
        }

        if (_gro)
        {
            // Datagrams the read has not handed out yet stay in the batch for the next read.
            lock (_groGate)
            {
                ReleaseDrained();
            }

            return;
        }

        LinuxUdp.ReceiveBatch? batch = _batch;
        if (batch is not null)
        {
            _batch = null;
            UdpOffloadBatch.ReturnReceiveBatch(batch);
        }
    }

    public ReadOnlySpan<byte> QueuedDatagram(int index)
    {
        if (_plainBatch is not null)
        {
            return _plainBatch.Datagram(index);
        }

        LinuxUdp.ReceiveBatch? batch = _batch;
        ObjectDisposedException.ThrowIf(batch is null, typeof(UdpSocketTransport));
        return _gro ? batch.Taken(index) : batch.Datagram(index);
    }

    public IPEndPoint QueuedRemote(int index)
    {
        Span<byte> raw = stackalloc byte[4];
        int port;
        if (_plainBatch is not null)
        {
            port = _plainBatch.RemoteAddress(index, raw);
        }
        else
        {
            LinuxUdp.ReceiveBatch? batch = _batch;
            ObjectDisposedException.ThrowIf(batch is null, typeof(UdpSocketTransport));
            port = _gro ? batch.TakenRemoteAddress(index, raw) : batch.RemoteAddress(index, raw);
        }

        return EndpointFor(raw, port);
    }

    /// <summary>Sets an outgoing ECN codepoint when the socket accepts it. Received ECN is not visible through this receive API.</summary>
    internal bool TrySetEcn(byte codepoint)
    {
        // RFC 3168 section 5 and RFC 9000 section 13.4.1: a sender marks Not-ECT, ECT(1), or
        // ECT(0). CE is a codepoint the network sets, so a sender that marks it lies about
        // congestion to the peer, and the kernel accepts it on a privileged handle.
        if (codepoint > 2)
        {
            return false;
        }

        try
        {
            if (_socket.AddressFamily == AddressFamily.InterNetworkV6 && !OperatingSystem.IsWindows())
            {
                // SocketOptionName.TypeOfService is the IPv4 IP_TOS option. An IPv6 socket
                // takes IPV6_TCLASS, which that enum does not name, and SetSocketOption
                // rejects the raw number. 67 is Linux, 36 is macOS and the other BSDs.
                int trafficClass = OperatingSystem.IsLinux() ? 67 : 36;
                Span<byte> value = stackalloc byte[4];
                BitConverter.TryWriteBytes(value, (int)codepoint);
                _socket.SetRawSocketOption((int)SocketOptionLevel.IPv6, trafficClass, value);
                return true;
            }

            SocketOptionLevel level = _socket.AddressFamily == AddressFamily.InterNetworkV6 ? SocketOptionLevel.IPv6 : SocketOptionLevel.IP;
            _socket.SetSocketOption(level, SocketOptionName.TypeOfService, codepoint);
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

    public void Dispose()
    {
        // The batch stays for the reader that ReceiveQueued already returned. Clearing it here races that reader, which is still
        // walking the datagrams, and ReleaseQueued is what gives the storage back.
        _socket.Dispose();
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private SocketAddress RentAddress()
    {
        lock (_gate)
        {
            if (_addresses.Count > 0)
            {
                SocketAddress pooled = _addresses.Pop();
                pooled.Size = pooled.Buffer.Length;
                return pooled;
            }
        }

        return new SocketAddress(_socket.AddressFamily);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void ReturnAddress(SocketAddress address)
    {
        lock (_gate)
        {
            if (_addresses.Count < RecommendedReceiveOverlap)
            {
                _addresses.Push(address);
            }
        }
    }

    private static void TryReusePort(Socket socket)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, (SocketOptionName)LinuxReusePort, 1);
        }
        catch (SocketException)
        {
        }
        catch (NotSupportedException)
        {
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Write(SocketAddress address, IPEndPoint endpoint)
    {
        Span<byte> raw = address.Buffer.Span;
        int port = endpoint.Port;
        raw[2] = (byte)(port >> 8);
        raw[3] = (byte)port;
        if (endpoint.AddressFamily == AddressFamily.InterNetwork)
        {
            endpoint.Address.TryWriteBytes(raw.Slice(4, 4), out _);
            address.Size = 16;
            return;
        }

        endpoint.Address.TryWriteBytes(raw.Slice(8, 16), out _);
        address.Size = 28;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private IPEndPoint EndpointFor(SocketAddress address)
    {
        ReadOnlySpan<byte> raw = address.Buffer.Span;
        int port = (raw[2] << 8) | raw[3];
        return address.Family == AddressFamily.InterNetwork
            ? EndpointFor(raw.Slice(4, 4), port)
            : EndpointFor(raw.Slice(8, 16), port);
    }

    // A connection receives from one peer, so the source of one datagram is nearly always the source of the last. The endpoints of recent
    // sources are kept and reused instead of building an IPAddress and an IPEndPoint for every datagram. A cached endpoint is compared by its
    // current address and port, so one that a caller changed no longer matches. The cache is small and replaced round-robin, so a flood
    // of spoofed sources costs the allocations it cost before and holds no more than RemoteCacheSize endpoints.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private IPEndPoint EndpointFor(ReadOnlySpan<byte> address, int port)
    {
        if (address.Length == 4)
        {
            IPEndPoint? last = Volatile.Read(ref _lastV4);
            if (last is not null && SameV4(last, address, port))
            {
                return last;
            }
        }

        Span<byte> known = stackalloc byte[16];
        lock (_gate)
        {
            IPEndPoint?[] cache = _remotes;
            for (int i = 0; i < cache.Length; i++)
            {
                IPEndPoint? candidate = cache[i];
                if (candidate is not null
                    && candidate.Port == port
                    && candidate.Address.TryWriteBytes(known, out int written)
                    && written == address.Length
                    && known.Slice(0, written).SequenceEqual(address))
                {
                    if (address.Length == 4)
                    {
                        Volatile.Write(ref _lastV4, candidate);
                    }

                    return candidate;
                }
            }
        }

        var created = new IPEndPoint(new IPAddress(address), port);
        if (address.Length == 4)
        {
            Volatile.Write(ref _lastV4, created);
        }

        lock (_gate)
        {
            _remotes[_remoteNext] = created;
            _remoteNext = (_remoteNext + 1) % _remotes.Length;
        }

        return created;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool SameV4(IPEndPoint endpoint, ReadOnlySpan<byte> address, int port)
    {
        if (endpoint.Port != port)
        {
            return false;
        }

        Span<byte> known = stackalloc byte[4];
        return endpoint.Address.TryWriteBytes(known, out int written)
            && written == 4
            && known.SequenceEqual(address);
    }

    // One idle receive operation, kept for the next receive. A transport has one reader, so one is nearly always enough; a second reader at the
    // same time builds its own.
    private ReceiveOp? _spareOp;

    private ReceiveOp RentOp() => Interlocked.Exchange(ref _spareOp, null) ?? new ReceiveOp(this);

    private void ReleaseOp(ReceiveOp op) => Interlocked.CompareExchange(ref _spareOp, op, null);

    // A receive that waits on the socket's own pooled awaitable and turns its result into a UdpReceived without an async state machine of its own.
    // The two async methods this replaces each allocated a state machine box every time a receive had to wait (about five times per 64 KiB transfer
    // on the client and twice on the listener), which was a fifth and a tenth of the managed bytes per transfer. The operation is reset and reused.
    // A coalesced receive peeks a byte to learn that a datagram is queued, then cuts it out of a batch read, and peeks again if the batch came up empty.
    private sealed class ReceiveOp : IValueTaskSource<UdpReceived>
    {
        private readonly UdpSocketTransport _owner;

        private readonly Action _onSocket;

        private ManualResetValueTaskSourceCore<UdpReceived> _core;

        private ConfiguredValueTaskAwaitable<int>.ConfiguredValueTaskAwaiter _awaiter;

        private SocketAddress? _address;

        private Memory<byte> _buffer;

        private CancellationToken _token;

        private bool _coalesced;

        internal ReceiveOp(UdpSocketTransport owner)
        {
            _owner = owner;
            _onSocket = OnSocket;
        }

        internal ValueTask<UdpReceived> Start(Memory<byte> buffer, bool coalesced, CancellationToken token)
        {
            _buffer = buffer;
            _token = token;
            _coalesced = coalesced;
            SocketAddress address = _owner.RentAddress();
            _address = address;
            short version = _core.Version;
            if (!Pump(out UdpReceived received, out Exception? error))
            {
                // Waiting on the socket. The completion may already be running on another thread, so nothing here touches this operation again.
                return new ValueTask<UdpReceived>(this, version);
            }

            _address = null;
            _owner.ReturnAddress(address);
            _owner.ReleaseOp(this);
            return error is null ? new ValueTask<UdpReceived>(received) : ValueTask.FromException<UdpReceived>(error);
        }

        // Issues receives until one is waiting on the socket (false) or the result is ready, a datagram or an error (true).
        private bool Pump(out UdpReceived received, out Exception? error)
        {
            received = default;
            error = null;
            SocketAddress address = _address!;
            try
            {
                while (true)
                {
                    ValueTask<int> pending;
                    if (_coalesced)
                    {
                        address.Size = address.Buffer.Length;
                        pending = _owner._socket.ReceiveFromAsync(_owner._peek, SocketFlags.Peek, address, _token);
                    }
                    else
                    {
                        pending = _owner._socket.ReceiveFromAsync(_buffer, SocketFlags.None, address, _token);
                    }

                    if (!pending.IsCompleted)
                    {
                        _awaiter = pending.ConfigureAwait(false).GetAwaiter();
                        _awaiter.UnsafeOnCompleted(_onSocket);
                        return false;
                    }

                    if (Take(pending.GetAwaiter().GetResult(), address, out received))
                    {
                        return true;
                    }
                }
            }
            catch (Exception exception)
            {
                error = exception;
                return true;
            }
        }

        private bool Take(int count, SocketAddress address, out UdpReceived received)
        {
            if (_coalesced)
            {
                return _owner.TakeOne(_buffer.Span, fetch: true, out received);
            }

            _owner.NoteReceived(count);
            received = new UdpReceived(count, _owner.EndpointFor(address));
            return true;
        }

        private void OnSocket()
        {
            UdpReceived received = default;
            Exception? error = null;
            bool done;
            try
            {
                done = Take(_awaiter.GetResult(), _address!, out received);
                if (!done)
                {
                    // A coalesced peek that found nothing to cut: peek again. When that waits, the new completion owns this operation.
                    done = Pump(out received, out error);
                    if (!done)
                    {
                        return;
                    }
                }
            }
            catch (Exception exception)
            {
                error = exception;
                done = true;
            }

            // The address goes back before the reader runs, because the reader's continuation can post the next receive on this thread.
            SocketAddress address = _address!;
            _address = null;
            _owner.ReturnAddress(address);
            if (error is null)
            {
                _core.SetResult(received);
            }
            else
            {
                _core.SetException(error);
            }
        }

        UdpReceived IValueTaskSource<UdpReceived>.GetResult(short token)
        {
            try
            {
                return _core.GetResult(token);
            }
            finally
            {
                _core.Reset();
                _owner.ReleaseOp(this);
            }
        }

        ValueTaskSourceStatus IValueTaskSource<UdpReceived>.GetStatus(short token) => _core.GetStatus(token);

        void IValueTaskSource<UdpReceived>.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);
    }

    /// <summary>
    /// Datagrams a Windows or macOS socket already holds. One slice per datagram, the source address kept beside it, rented from a pool, which is the
    /// shape <see cref="LinuxUdp.ReceiveBatch"/> gives the caller on Linux. A read stops when the socket would block, so the queue is drained and not waited on.
    /// </summary>
    private sealed class PlainReceiveBatch
    {
        private const int Capacity = LinuxUdp.ReceiveBatch.Capacity;

        private const int SliceBytes = LinuxUdp.ReceiveBatch.SliceBytes;

        private static readonly PlainReceiveBatch?[] Pool = new PlainReceiveBatch?[8];

        private readonly byte[] _storage = GC.AllocateUninitializedArray<byte>(Capacity * SliceBytes);

        private readonly int[] _lengths = new int[Capacity];

        private readonly byte[] _addresses = new byte[Capacity * 4];

        private readonly int[] _ports = new int[Capacity];

        private readonly SocketAddress _address = new(AddressFamily.InterNetwork);

        private int _count;

        internal static PlainReceiveBatch Rent()
        {
            for (int i = 0; i < Pool.Length; i++)
            {
                PlainReceiveBatch? held = Volatile.Read(ref Pool[i]);
                if (held is not null && Interlocked.CompareExchange(ref Pool[i], null, held) == held)
                {
                    return held;
                }
            }

            return new PlainReceiveBatch();
        }

        internal static void Return(PlainReceiveBatch batch)
        {
            batch._count = 0;
            for (int i = 0; i < Pool.Length; i++)
            {
                if (Volatile.Read(ref Pool[i]) is null && Interlocked.CompareExchange(ref Pool[i], batch, null) is null)
                {
                    return;
                }
            }
        }

        internal ReadOnlySpan<byte> Datagram(int index) => _storage.AsSpan(index * SliceBytes, _lengths[index]);

        internal int RemoteAddress(int index, Span<byte> address)
        {
            _addresses.AsSpan(index * 4, 4).CopyTo(address);
            return _ports[index];
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal int Fill(Socket socket, int limit, SocketFlags flags, out int reads, out int stops)
        {
            reads = 0;
            stops = 0;
            _count = 0;
            if (limit > Capacity)
            {
                limit = Capacity;
            }

            if (limit <= 0)
            {
                return 0;
            }

            int interrupted = 0;
            while (_count < limit)
            {
                // Nothing queued is the WouldBlock condition. Poll is the check on macOS: Available there flickers to zero while datagrams are still queued.
                bool empty;
                try
                {
                    empty = OperatingSystem.IsMacOS()
                        ? !socket.Poll(0, SelectMode.SelectRead)
                        : socket.Available == 0;
                }
                catch (SocketException)
                {
                    empty = false;
                }

                if (empty)
                {
                    stops++;
                    break;
                }

                _address.Size = _address.Buffer.Length;
                int read;
                try
                {
                    read = socket.ReceiveFrom(_storage.AsSpan(_count * SliceBytes, SliceBytes), flags, _address);
                }
                catch (SocketException exception) when (exception.SocketErrorCode == SocketError.WouldBlock)
                {
                    stops++;
                    break;
                }
                catch (SocketException exception) when (exception.SocketErrorCode == SocketError.Interrupted)
                {
                    if (++interrupted > 4)
                    {
                        break;
                    }

                    continue;
                }
                catch (SocketException)
                {
                    // A read the socket will not do is the same as an empty queue. The caller keeps the datagram it already took,
                    // which is what it did before this drain existed.
                    stops++;
                    break;
                }

                reads++;
                ReadOnlySpan<byte> raw = _address.Buffer.Span;
                _ports[_count] = (raw[2] << 8) | raw[3];
                raw.Slice(4, 4).CopyTo(_addresses.AsSpan(_count * 4, 4));
                _lengths[_count] = read;
                _count++;
            }

            return _count;
        }
    }
}
