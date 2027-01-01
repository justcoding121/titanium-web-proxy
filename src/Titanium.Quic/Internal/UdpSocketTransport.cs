using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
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
/// A transport whose queued datagrams can be taken with <see cref="IUdpPacketTransport.ReceiveQueued"/> without a waiting read.
/// </summary>
internal interface IBatchReceiveUdpTransport
{
    /// <summary>True when <see cref="IUdpPacketTransport.ReceiveQueued"/> may observe datagrams that are already buffered.</summary>
    bool HasBufferedDatagrams { get; }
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

    /// <summary>True once this transport's socket has been closed.</summary>
    bool IsClosed => false;

    /// <summary>The receive buffer the operating system granted, or zero when this transport has no socket.</summary>
    int ReceiveBufferBytes => 0;

    /// <summary>The send buffer the operating system granted, or zero when this transport has no socket.</summary>
    int SendBufferBytes => 0;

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

/// <summary>
/// UDP socket. Addresses are pooled. On Windows and macOS a datagram already queued is copied with a non-blocking receive on the calling thread.
/// An empty queue waits on one <see cref="Socket.ReceiveFromAsync(Memory{byte}, SocketFlags, SocketAddress, CancellationToken)"/>.
/// </summary>
internal sealed class UdpSocketTransport : IUdpPacketTransport, IBatchReceiveUdpTransport
{
    internal const int RecommendedReceiveOverlap = 4;

    private const int IPv4Payload = 65507;

    private const int IPv6Payload = 65527;

    private readonly Socket _socket;

    // Set before the socket is disposed so a send that races the close can see it without catching NullReferenceException.
    private int _closed;

    private const int PeerCacheSlots = 256;

    private readonly Stack<SocketAddress> _addresses = new();

    // The destination address of the send in progress. Only the holder of _send touches it.
    private SocketAddress? _sendAddress;

    // Direct-mapped peers. A connection hears from many client ports at once; one remembered endpoint
    // misses all but the last. Each slot keeps the 16 address bytes, the length, the port, and the endpoint.
    private readonly byte[] _peerBytes = new byte[PeerCacheSlots * 16];

    private readonly int[] _peerLength = new int[PeerCacheSlots];

    private readonly int[] _peerPort = new int[PeerCacheSlots];

    private readonly IPEndPoint?[] _peers = new IPEndPoint?[PeerCacheSlots];

    private readonly System.Threading.Lock _gate = new();

    private readonly SemaphoreSlim _send = new(1, 1);

    // Storage for the batch read. Null when the offload is off or this is not Linux.
    private LinuxUdp.ReceiveBatch? _batch;

    // Storage for the non-blocking drain on Windows and macOS. Null when that drain is not holding datagrams.
    private PlainReceiveBatch? _plainBatch;

    // Datagrams one kqueue wake drained with recvmsg_x. The first is published at once and the rest are handed out
    // synchronously by the following receives, so one wake serves the whole run.
    private PlainReceiveBatch? _macWakeBatch;

    private int _macWakeIndex;

    // Datagrams the caller took with ReceiveQueued from the kqueue wake batch, held until ReleaseQueued.
    private PlainReceiveBatch? _macQueuedBatch;

    private int _macQueuedBase;

    // 0 not decided, 1 the batch read is on, 2 it is off.
    private int _batchMode;

    /// <param name="local">The endpoint to bind, or null for IPv4 loopback on an ephemeral port.</param>
    /// <param name="receiveBufferBytes">A receive buffer size to ask for, or zero to keep the operating system default. The host may grant less.</param>
    /// <param name="sendBufferBytes">A send buffer size to ask for, or zero to use <paramref name="receiveBufferBytes"/> for both.</param>
    /// <param name="reusePort">True only for a listener shard that shares one port with the other shards.</param>
    internal UdpSocketTransport(IPEndPoint? local = null, int receiveBufferBytes = 0, int sendBufferBytes = 0, bool reusePort = false)
    {
        // A transport without an endpoint is only ever a local test socket, so the fallback is named here
        // once and every use below reads a non-null endpoint. A connection that has a remote endpoint always
        // passes one, which is what keeps a non-loopback client off this default.
        IPEndPoint bind = local ?? LoopbackEphemeral();
        _socket = new Socket(bind.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        ConfigureWindowsGso(_socket);
        ConfigureInlineCompletions(_socket);
        bool dontFragment = ConfigureSocketOptions(_socket, reusePort, receiveBufferBytes, sendBufferBytes);
        _socket.Bind(bind);
        LocalEndpoint = (IPEndPoint)_socket.LocalEndPoint!;
        MaximumDatagramSize = bind.AddressFamily == AddressFamily.InterNetworkV6 ? IPv6Payload : IPv4Payload;
        _family = bind.AddressFamily;
        PlatformSendMode mode = ConfigurePlatformSendPaths(bind.AddressFamily, dontFragment);
        _syncSend = mode.SyncSend;
        _syncReceive = mode.SyncReceive;
        _windowsSend = mode.WindowsSend;
        _cutSendUsable = mode.CutSendUsable;
        _macSearch = mode.MacSearch;
        _kqueue = TryRegisterMacReadFilter(_socket);
    }

    private readonly struct PlatformSendMode
    {
        internal readonly bool SyncSend;
        internal readonly bool SyncReceive;
        internal readonly bool WindowsSend;
        internal readonly bool CutSendUsable;
        internal readonly bool MacSearch;

        internal PlatformSendMode(bool syncSend, bool syncReceive, bool windowsSend, bool cutSendUsable, bool macSearch)
        {
            SyncSend = syncSend;
            SyncReceive = syncReceive;
            WindowsSend = windowsSend;
            CutSendUsable = cutSendUsable;
            MacSearch = macSearch;
        }
    }

    private static void ConfigureWindowsGso(Socket socket)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            socket.IOControl(unchecked((int)0x9800000C), new byte[] { 0 }, null);
        }
        catch (Exception error) when (error is SocketException or PlatformNotSupportedException or NotSupportedException)
        {
            // The platform may refuse the option; the listener also tolerates a reset from the receive.
        }
    }

    // Linux reports a readable datagram by queueing a thread-pool item, and the awaited receive then queues another
    // before the datagram is handled. A 64 KiB cell posted about twelve of those receives and finished about sixteen
    // items above the platform. Completing on the poll thread removes both hops for this socket only; every other
    // socket in the process keeps the ordinary completion. The property is internal and absent on Windows.
    private static void ConfigureInlineCompletions(Socket socket)
    {
        if (OperatingSystem.IsLinux())
        {
            PreferInlineCompletions(socket);
        }
    }

    private static bool ConfigureSocketOptions(Socket socket, bool reusePort, int receiveBufferBytes, int sendBufferBytes)
    {
        if (reusePort)
        {
            SocketOptionInterop.SetReusePort(socket);
        }

        if (receiveBufferBytes > 0)
        {
            TrySetSocketBuffer(() => socket.ReceiveBufferSize = receiveBufferBytes);
            TrySetSocketBuffer(() => socket.SendBufferSize = sendBufferBytes > 0 ? sendBufferBytes : receiveBufferBytes);
        }

        return QuicDatagramSocket.TryEnableDontFragment(socket);
    }

    private PlatformSendMode ConfigurePlatformSendPaths(AddressFamily family, bool dontFragment)
    {
        bool syncSend = false;
        bool syncReceive = false;
        bool windowsSend = false;
        bool cutSendUsable = true;
        // A synchronous SendTo finishes on this thread. SendToAsync posts an IOCP completion for every datagram, including
        // one the kernel has already copied. Both Windows families take it. The receive flag is the same socket: recvfrom copies a
        // datagram the kernel already queued, and an empty queue still waits on the overlapped receive. The Linux batch probe stays
        // off on Windows, so this follows the Windows fast-path switch, cached here so the receive loop does not read it again.
        if (OperatingSystem.IsWindows()
            && (family == AddressFamily.InterNetwork || family == AddressFamily.InterNetworkV6))
        {
            _socket.Blocking = false;
            syncSend = true;
            syncReceive = UdpOffloadBatch.WindowsFastPathEnabled;
        }

        // The probe may accept UDP_SEND_MSG_SIZE on IPv6, but that cut send stalled a busy IPv6 path, so this socket
        // stays IPv4-only. A family that does not take it keeps one send per datagram.
        if (family == AddressFamily.InterNetwork && UdpOffloadBatch.WindowsSendEnabled(family))
        {
            windowsSend = true;
        }
        else
        {
            cutSendUsable = false;
        }

        // macOS sends one datagram with sendto(MSG_DONTWAIT). The search still needs the don't-fragment flag on this socket, so a probe above the interface MTU is
        // refused by the kernel and counted as lost, and is never cut into fragments that would arrive and confirm a size the path does not carry.
        bool macSearch = dontFragment && UdpOffloadBatch.MacOsPathSearchEnabled(PathProbeCeiling, family);
        return new PlatformSendMode(syncSend, syncReceive, windowsSend, cutSendUsable, macSearch);
    }

    // One shared shard set for the process, created on first use. A socket registers its read filter once and from
    // then on waits on the shard's level-triggered report instead of posting Socket.ReceiveFromAsync, whose own
    // registration on this descriptor competes with the shard for the same queue. A host that cannot create a queue,
    // or an environment that switched the poller off, leaves this null and the socket keeps the portable read.
    private static KqueueUdpRegistration? TryRegisterMacReadFilter(Socket socket)
    {
        if (OperatingSystem.IsMacOS() && MacOffload.TryRegister(socket, out KqueueUdpRegistration? registration))
        {
            return registration;
        }

        return null;
    }

    // The shard slot this socket registered, or null when it reads through the portable path.
    private readonly KqueueUdpRegistration? _kqueue;

    /// <summary>The shard slot this socket registered, or null. Test hook.</summary>
    internal KqueueUdpRegistration? KqueueRegistration => _kqueue;

    /// <summary>The bind endpoint a transport without one uses: IPv4 loopback on an ephemeral port.</summary>
    private static IPEndPoint LoopbackEphemeral() => new(IPAddress.Loopback, 0);

    // The socket's family. IPv4 and IPv6 take the same offload paths; only the header overhead, the address layout, and the MTU ceiling differ.
    private readonly AddressFamily _family;

    internal AddressFamily Family => _family;

    // macOS path-MTU search: no send offload, no batch read. Only the datagram size changes.
    private readonly bool _macSearch;

    /// <summary>The size of the receive buffer the operating system gave this socket, in bytes.</summary>
    public int ReceiveBufferBytes => _socket.ReceiveBufferSize;

    /// <summary>The size of the send buffer the operating system gave this socket, in bytes.</summary>
    public int SendBufferBytes => _socket.SendBufferSize;

    private static void TrySetSocketBuffer(Action set)
    {
        try
        {
            set();
        }
        catch (SocketException)
        {
            // The host may clamp or refuse the size. The default buffer still works.
        }
    }

    // Windows send: the socket is non-blocking and a send is a synchronous SendTo on both address families. WouldBlock falls back to SendToAsync.
    private readonly bool _syncSend;

    // Windows receive: the same non-blocking socket, and only while the offload switch is on. A queued datagram is copied here.
    private readonly bool _syncReceive;

    // Raw sockaddr of one peer. A client socket sends to one endpoint, so the bytes are published once and then only read. A listener socket sends to
    // many peers at once, and a miss writes thread-local scratch instead of sharing a buffer another send is reading.
    private byte[]? _sendRaw;

    private IPEndPoint? _sendRawEndpoint;

    private int _sendRawPort;

    private int _sendRawLength;

    [ThreadStatic]
    private static byte[]? t_sendRaw;

    private static byte[] SendScratch() => t_sendRaw ??= GC.AllocateUninitializedArray<byte>(WindowsUdp.SockAddrLengthV6);

    // Windows IPv4 cut send. A run of equal-sized datagrams goes out as one send (UDP_SEND_MSG_SIZE). IPv6 does not take it.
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
        MacPending
        || (_gro && _batch is { HasPending: true });

    /// <summary>
    ///     True when a datagram is waiting. On Darwin this is the shard's own report and no system call at all: the read
    ///     filter is level triggered and never disarmed, so a datagram that arrives with nothing parked is recorded by the
    ///     shard's next idle pass, which is what keeps this flag accurate without a <c>poll(2)</c> per receive. A socket with
    ///     no registration — a host that could not create a queue — keeps the <c>poll</c> it had.
    /// </summary>
    private bool MacPending
    {
        get
        {
            if (!OperatingSystem.IsMacOS())
            {
                return _socket.Available > 0;
            }

            if (_kqueue is not null)
            {
                return _kqueue.HasBuffered;
            }

            return _socket.Poll(0, SelectMode.SelectRead);
        }
    }

    /// <summary>True once a coalescing read is on for this transport.</summary>
    internal bool ReceiveOffloadActive => _gro;
    /// <summary>
    /// The largest datagram that the measured platform reaches on a Linux path: its segment is 1472 bytes and the largest datagram it sends is 1476. A search
    /// never goes toward the loopback MTU. It applies on Linux with the offload on and on Windows with the send offload on (the Windows platform stack sends
    /// about 57 datagrams, data and acknowledgements, for 64 KiB where a 1200-byte path sends 96, and each datagram costs a send, a receive and a wake). Zero where
    /// the offload is off, which also leaves the path at 1200. On macOS the search runs over the ordinary socket with the don't-fragment flag on, with no
    /// send offload or batch read, and <c>TITANIUM_UDP_OFFLOAD=0</c> turns it off.
    /// </summary>
    internal const int ProbeCeiling = 1476;

    /// <summary>
    /// The IPv6 ceiling. An IPv6 header is 40 bytes where an IPv4 header is 20, so a 1500-byte path carries 1452 bytes of UDP payload on IPv6 against
    /// 1472 on IPv4. The search on IPv6 therefore stops at the largest datagram a 1500-byte IPv6 path carries; using 1476 there would send four probes
    /// a real IPv6 path refuses before the search settled on the same size.
    /// </summary>
    internal const int ProbeCeilingV6 = 1452;

    public int PathProbeLimit => PathProbeEnabled ? PathProbeCeiling : 0;

    // On Linux the offload is family-neutral, so the search runs for both families. On Windows it is the cut send, which is IPv4 only, and on macOS the
    // ordinary socket with the don't-fragment flag.
    private bool PathProbeEnabled => OperatingSystem.IsLinux() ? UdpOffloadBatch.IsEnabled : _windowsSend || _macSearch;

    private int PathProbeCeiling => _family == AddressFamily.InterNetworkV6 ? ProbeCeilingV6 : ProbeCeiling;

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
            _groState = OperatingSystem.IsLinux() && UdpOffloadBatch.GroEnabled(_family) ? 1 : 2;
        }

        if (_groState != 1)
        {
            return false;
        }

        return !immediately || StartCoalescing();
    }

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

    // Any-size datagrams, not only the full-size ones that arm coalescing. Handshakes stay one datagram at a time.
    private const int ClientDrainRun = 8;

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

    // Set once a short run of datagrams of any size has arrived. The client drain keys off this, not off the bulk-size history.
    private int _clientRun;

    private bool _clientDrain;

    internal bool ClientDrainArmed => _clientDrain;

    /// <summary>True when a receive can stop on <see cref="SocketError.WouldBlock"/> without an <c>Available</c> or <c>FIONREAD</c> probe.</summary>
    internal bool ReceiveIsNonBlocking => _syncSend || !_socket.Blocking;

    /// <summary>The underlying socket, for tests that inspect applied socket options.</summary>
    internal Socket Socket => _socket;

    /// <summary>True once this transport's socket has been closed.</summary>
    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    /// <summary>
    /// True when a coalesced read already buffered datagrams that <see cref="ReceiveQueued"/> can take with no system call. This does not probe the
    /// socket. <see cref="DatagramPending"/> on Linux also calls <c>FIONREAD</c>, and the client must not: that ioctl takes the UDP receive-queue lock
    /// on a socket whose peer is already batching. A short exchange stays one datagram per pass.
    /// </summary>
    internal bool LinuxBatchPending => _gro && _batch is { HasPending: true };

    /// <inheritdoc />
    public bool HasBufferedDatagrams
    {
        get
        {
            if (OperatingSystem.IsLinux())
            {
                return LinuxBatchPending || ClientDrainArmed;
            }

            if (!PlainDrainArmed && !ClientDrainArmed)
            {
                return false;
            }

            if (ReceiveIsNonBlocking)
            {
                return true;
            }

            return DatagramPending;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void NoteReceived(int length)
    {
        if (!_clientDrain && ++_clientRun >= ClientDrainRun)
        {
            _clientDrain = true;
        }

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

    private readonly System.Threading.Lock _groGate = new();

    private readonly byte[] _peek = new byte[1];

    // A coalescing read takes up to this many messages at once, matching the batch capacity and the listener's
    // per-wake datagram bound so one recvmmsg can pull a full batch. Each message can hold many datagrams, and
    // what is not handed out yet stays in the batch.
    private const int CoalescedMessages = LinuxUdp.ReceiveBatch.Capacity;

    public ValueTask<int> SendAsync(ReadOnlyMemory<byte> datagram, IPEndPoint destination, CancellationToken cancellationToken)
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
        //
        // A piece size of zero means no cut is active. Treating that as "longer than the piece" sent every Windows datagram through
        // the semaphore and an async send. The socket is already non-blocking, so the steady path is a synchronous SendTo.
        int seg = Volatile.Read(ref _sendSegment);
        if (_windowsSend && seg != 0 && datagram.Length > seg)
        {
            return SendSerializedAsync(datagram, destination, cancellationToken);
        }

        // A test probe stands in for sendto so this path runs on every operating system, ahead of the Linux batch.
        if (MacUdp.SendProbe != null)
        {
            return SendMacNow(datagram, destination, cancellationToken);
        }

        if ((OperatingSystem.IsLinux() && !_syncSend) || LinuxUdp.Probe != null || LinuxUdp.SendHook != null)
        {
            return SendLinuxNow(datagram, destination, cancellationToken);
        }

        if (OperatingSystem.IsMacOS())
        {
            return SendMacNow(datagram, destination, cancellationToken);
        }

        if (_syncSend)
        {
            return SendWindowsNow(datagram, destination, cancellationToken);
        }

        return SendPortableAsync(datagram, destination, cancellationToken);
    }

    // Linux keeps the socket blocking so the posted receive still waits. One datagram is a MSG_DONTWAIT
    // sendmmsg on this thread. A full buffer, or a host without that call, uses the portable send.
    private ValueTask<int> SendLinuxNow(ReadOnlyMemory<byte> datagram, IPEndPoint destination, CancellationToken cancellationToken)
    {
        ThrowIfClosed();
        if (QuicPathCounters.Enabled)
        {
            QuicPathCounters.Send(1);
        }

        LinuxUdp.LinuxSendDisposition kind = LinuxUdp.TrySendOne(_socket, datagram.Span, destination, out int nativeSent);
        if (kind == LinuxUdp.LinuxSendDisposition.Sent)
        {
            return new ValueTask<int>(nativeSent);
        }

        return SendPortableAsync(datagram, destination, cancellationToken);
    }

    // macOS keeps the socket blocking so the posted receive still waits. One datagram is a MSG_DONTWAIT
    // sendto on this thread. A send that finds the send buffer full leaves for the portable send, which parks
    // the thread and lets the kernel and the peer drain the queue.
    //
    // This used to retry in place for a bounded 100 us window first, on the reasoning that a loopback queue
    // drains inside it and that the portable path pays one kqueue completion per datagram. A bulk profile put
    // about a quarter of the process inside Socket.SendToAsync, but re-measuring the in-place retry on a
    // three-core macOS runner showed the cost: a spinning sender holds the core the receive pump, the load
    // generator, and the kernel's own drain work all need, so the queue it is waiting on drains later, not
    // sooner. The datagram-body cells lost a third of their throughput and doubled CPU per request. Yielding
    // costs one parked thread per full-buffer datagram and keeps the other three cores free.
    private ValueTask<int> SendMacNow(ReadOnlyMemory<byte> datagram, IPEndPoint destination, CancellationToken cancellationToken)
    {
        ThrowIfClosed();
        if (QuicPathCounters.Enabled)
        {
            QuicPathCounters.Send(1);
        }

        if (MacUdp.TrySendOne(_socket, datagram.Span, destination, out int nativeSent, out _))
        {
            return new ValueTask<int>(nativeSent);
        }

        // A full send buffer (EAGAIN or ENOBUFS) and any other native refusal share the portable send: it waits for
        // writability rather than burning this thread on a buffer only another thread can drain, and it reports a real error
        // the one time a refusal is not a would-block.
        return SendPortableAsync(datagram, destination, cancellationToken);
    }

    // The Windows socket is non-blocking. A send that fits the buffer completes here, with no async state machine. WouldBlock falls
    // back to the overlapped send, which is the same fallback the cut-send batch uses. The fast path passes a raw sockaddr so the socket
    // does not serialize the endpoint, and a full buffer comes back as a bool instead of a thrown SocketException.
    private ValueTask<int> SendWindowsNow(ReadOnlyMemory<byte> datagram, IPEndPoint destination, CancellationToken cancellationToken)
    {
        ThrowIfClosed();
        if (QuicPathCounters.Enabled)
        {
            QuicPathCounters.Send(1);
        }

        if (UdpOffloadBatch.WindowsFastPathEnabled)
        {
            ReadOnlySpan<byte> raw = RawPeer(destination);
            if (!raw.IsEmpty && WindowsUdp.TrySendTo(_socket, datagram.Span, raw, out int nativeSent, out _))
            {
                return new ValueTask<int>(nativeSent);
            }

            return SendPortableAsync(datagram, destination, cancellationToken);
        }

        Socket socket = _socket;
        try
        {
            int sent = socket.SendTo(datagram.Span, SocketFlags.None, destination);
            return new ValueTask<int>(sent);
        }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.WouldBlock)
        {
            return SendPortableAsync(datagram, destination, cancellationToken);
        }
        catch (SocketException e) when (IsRefusedProbe(datagram.Length, e))
        {
            return new ValueTask<int>(0);
        }
        catch (Exception e) when (CloseRaced(e))
        {
            return new ValueTask<int>(0);
        }
    }

    // The cached sockaddr when this destination is the one already published, otherwise a thread-local buffer. The span is only read during the
    // send that asked for it, which does not wait.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private ReadOnlySpan<byte> RawPeer(IPEndPoint destination)
    {
        byte[]? cached = Volatile.Read(ref _sendRaw);
        if (cached is not null && SamePeer(cached, destination))
        {
            return cached;
        }

        byte[] scratch = SendScratch();
        int length = WindowsUdp.WriteSockAddr(scratch, destination);
        if (length == 0)
        {
            return ReadOnlySpan<byte>.Empty;
        }

        if (cached is null && Volatile.Read(ref _sendRawEndpoint) is null)
        {
            var published = new byte[length];
            scratch.AsSpan(0, length).CopyTo(published);
            if (Interlocked.CompareExchange(ref _sendRawEndpoint, destination, null) is null)
            {
                Volatile.Write(ref _sendRawPort, destination.Port);
                Volatile.Write(ref _sendRawLength, length);
                Volatile.Write(ref _sendRaw, published);
            }
        }

        return scratch.AsSpan(0, length);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool SamePeer(byte[] cached, IPEndPoint destination)
    {
        if (!ReferenceEquals(Volatile.Read(ref _sendRawEndpoint), destination) || Volatile.Read(ref _sendRawPort) != destination.Port)
        {
            return false;
        }

        int length = Volatile.Read(ref _sendRawLength);
        bool v6 = destination.AddressFamily == AddressFamily.InterNetworkV6;
        int addressLength = v6 ? 16 : 4;
        if (length != (v6 ? WindowsUdp.SockAddrLengthV6 : WindowsUdp.SockAddrLengthV4) || cached.Length < length)
        {
            return false;
        }

        Span<byte> now = stackalloc byte[16];
        if (!destination.Address.TryWriteBytes(now, out int written) || written != addressLength || !cached.AsSpan(v6 ? 8 : 4, written).SequenceEqual(now[..written]))
        {
            return false;
        }

        return !v6 || destination.Address.ScopeId == BinaryPrimitives.ReadUInt32LittleEndian(cached.AsSpan(24, 4));
    }

    // A send that must not overlap a cut send on the same socket, because the piece size it set is still in force and this datagram is
    // longer than that piece. Only a path-MTU probe above the piece size reaches this, once per connection per search step, so the lock
    // is not on the steady path. The piece size is cleared first so this datagram goes out whole.
    private async ValueTask<int> SendSerializedAsync(ReadOnlyMemory<byte> datagram, IPEndPoint destination, CancellationToken cancellationToken)
    {
        if (!await _send.WaitAsync(0, cancellationToken).ConfigureAwait(false))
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
        ThrowIfClosed();
        if (QuicPathCounters.Enabled)
        {
            QuicPathCounters.Send(1);
        }

        Socket socket = _socket;
        ValueTask<int> pending;
        try
        {
            pending = socket.SendToAsync(datagram, SocketFlags.None, destination, cancellationToken);
        }
        catch (SocketException e) when (IsRefusedProbe(datagram.Length, e))
        {
            return new ValueTask<int>(0);
        }
        catch (Exception e) when (CloseRaced(e))
        {
            return new ValueTask<int>(0);
        }

        if (pending.IsCompletedSuccessfully)
        {
            return pending;
        }

        if (QuicPathCounters.Enabled)
        {
            QuicPathCounters.SendAsyncHop();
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
        catch (Exception e) when (CloseRaced(e))
        {
            // A close that overlaps this send clears the socket handle inside the operation.
            return 0;
        }
    }

    // A probe above the interface MTU (larger than the base size, never more than the family's ceiling), refused by the kernel with the
    // don't-fragment flag on. Throwing would drop the datagrams queued behind it in the same flush.
    private bool IsRefusedProbe(int length, SocketException e) =>
        _macSearch
        && length > QuicPathMtu.Base
        && length <= PathProbeCeiling
        && e.SocketErrorCode == SocketError.MessageSize;

    public ValueTask<int> SendBatchAsync(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint destination, CancellationToken cancellationToken)
    {
        if (datagrams.Length > 0)
        {
            ThrowIfClosed();
        }

        // A test probe stands in for sendto, including on Windows, so the Darwin batch is covered everywhere.
        // Production Windows and Linux keep their own batch syscalls.
        if (MacUdp.SendPathActive && datagrams.Length > 1)
        {
            return SendBatchMac(datagrams, destination, cancellationToken);
        }

        if (_windowsSend && datagrams.Length > 1)
        {
            return SendBatchWindows(datagrams, destination, cancellationToken);
        }

        if (OperatingSystem.IsLinux())
        {
            return SendBatchLinux(datagrams, destination, cancellationToken);
        }

        return SendBatchOffload(datagrams, destination, cancellationToken);
    }

    private ValueTask<int> SendBatchLinux(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint destination, CancellationToken cancellationToken)
    {
        // The batch call is its own syscall on its own address, so it does not need the shared semaphore either.
        if (datagrams.Length > 1 && UdpOffloadBatch.TrySend(_socket, datagrams, destination, out int linuxSent, out int linuxBytes))
        {
            if (QuicPathCounters.Enabled)
            {
                QuicPathCounters.Send(linuxSent);
            }

            if (linuxSent >= datagrams.Length)
            {
                return new ValueTask<int>(linuxBytes);
            }

            // The rest keeps this connection's synchronous send. SendPortableRangeAsync posted each remaining datagram
            // to the completion engine, which turned one short sendmmsg into a thread-pool hop per datagram.
            return SendRangeAsync(datagrams, linuxSent, linuxBytes, destination, cancellationToken);
        }

        // A batch that the offload refused is still one send per datagram, on this connection's own end point.
        return SendRangeAsync(datagrams, 0, 0, destination, cancellationToken);
    }

    private ValueTask<int> SendBatchMac(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint destination, CancellationToken cancellationToken)
    {
        if (MacUdp.TrySendBatch(_socket, datagrams, destination, out int macSent, out int macBytes, out bool wouldBlock))
        {
            if (QuicPathCounters.Enabled)
            {
                QuicPathCounters.Send(macSent);
            }

            if (macSent >= datagrams.Length)
            {
                return new ValueTask<int>(macBytes);
            }

            // A full send queue is a burst the kernel has not drained yet, not a reason to leave this thread. The remainder
            // stays on this connection's synchronous MSG_DONTWAIT sendto, and only the head of what is left waits for room, so
            // a full queue costs one completion per refill rather than one kqueue completion per datagram.
            if (wouldBlock || macSent > 0)
            {
                return SendMacRangeAsync(datagrams, macSent, macBytes, destination, cancellationToken);
            }
        }

        return SendBatchOffload(datagrams, destination, cancellationToken);
    }

    // The remainder of a Darwin batch, synchronous first. Every datagram the send buffer has room for leaves on this thread
    // with a MSG_DONTWAIT sendto; the first one that finds the queue full goes to SendMacRangeTailAsync, which waits for
    // writability once and then comes back here. SendRangeAsync posts one Socket.SendToAsync per datagram instead, and a bulk
    // transfer's profile put 11.1% of exclusive CPU in SocketPal.TryCompleteSendTo: one kqueue completion for every datagram the
    // remainder carried.
    private ValueTask<int> SendMacRangeAsync(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, int index, int sent, IPEndPoint destination, CancellationToken cancellationToken)
    {
        for (; index < datagrams.Length; index++)
        {
            if (MacUdp.TrySendOne(_socket, datagrams.Span[index].Span, destination, out int written, out bool blocked))
            {
                sent += written;
                if (QuicPathCounters.Enabled)
                {
                    QuicPathCounters.Send(1);
                }

                continue;
            }

            if (!blocked)
            {
                // A refusal that is not a full buffer. The portable send reports a real error and counts an MTU probe as lost.
                return SendRangeAsync(datagrams, index, sent, destination, cancellationToken);
            }

            return SendMacRangeTailAsync(datagrams, index, sent, destination, cancellationToken);
        }

        return new ValueTask<int>(sent);
    }

    private async ValueTask<int> SendMacRangeTailAsync(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, int index, int sent, IPEndPoint destination, CancellationToken cancellationToken)
    {
        // One wait for room, for the datagram that found the queue full. Everything after it goes back through the synchronous
        // range, which keeps this thread until the queue is full again and then waits once more, so a burst costs one completion
        // per refill instead of one per datagram.
        sent += await _socket.SendToAsync(datagrams.Span[index], SocketFlags.None, destination, cancellationToken).ConfigureAwait(false);
        if (QuicPathCounters.Enabled)
        {
            QuicPathCounters.Send(1);
        }

        return sent + await SendMacRangeAsync(datagrams, index + 1, 0, destination, cancellationToken).ConfigureAwait(false);
    }

    private ValueTask<int> SendBatchOffload(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint destination, CancellationToken cancellationToken)
    {
        if (datagrams.Length > 1 && UdpOffloadBatch.TrySend(_socket, datagrams, destination, out int datagramsSent, out int offloadBytes))
        {
            if (QuicPathCounters.Enabled)
            {
                QuicPathCounters.Send(datagramsSent);
            }

            if (datagramsSent >= datagrams.Length)
            {
                return new ValueTask<int>(offloadBytes);
            }

            return SendRangeAsync(datagrams, datagramsSent, offloadBytes, destination, cancellationToken);
        }

        return SendRangeAsync(datagrams, 0, 0, destination, cancellationToken);
    }

    // Completed sends add up here. The async state machine starts only at the first send that has to wait.
    private ValueTask<int> SendRangeAsync(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, int index, int sent, IPEndPoint destination, CancellationToken cancellationToken)
    {
        for (int i = index; i < datagrams.Length; i++)
        {
            ValueTask<int> one = SendAsync(datagrams.Span[i], destination, cancellationToken);
            if (!one.IsCompletedSuccessfully)
            {
                return SendRangeTailAsync(datagrams, i, sent, one, destination, cancellationToken);
            }

            sent += one.GetAwaiter().GetResult();
        }

        return new ValueTask<int>(sent);
    }

    private async ValueTask<int> SendRangeTailAsync(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, int index, int sent, ValueTask<int> pending, IPEndPoint destination, CancellationToken cancellationToken)
    {
        sent += await pending.ConfigureAwait(false);
        for (int i = index + 1; i < datagrams.Length; i++)
        {
            sent += await SendAsync(datagrams.Span[i], destination, cancellationToken).ConfigureAwait(false);
        }

        return sent;
    }

    // Every datagram goes out with a synchronous SendTo when the socket has room. The async tail runs only for a contended
    // lock or a WouldBlock, and it keeps the lock the synchronous attempt already took.
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Critical Bug",
        "S2222:Locks should be released on all paths",
        Justification = "WouldBlock hands the semaphore to SendBatchWindowsTailAsync, which releases it on every exit including cancellation and fault. Releasing here would let another send reuse the shared socket address.")]
    private ValueTask<int> SendBatchWindows(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint destination, CancellationToken cancellationToken)
    {
        if (!_send.Wait(0, cancellationToken)) // NOSONAR S2222 -- SendBatchWindowsTailAsync releases the semaphore this method hands off.
        {
            return SendBatchWindowsTailAsync(datagrams, destination, held: false, index: 0, sent: 0, cancellationToken);
        }

        bool release = true;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            SocketAddress address = SendAddress(destination);
            int sent = 0;
            int index = 0;
            if (TrySendWindowsRuns(datagrams, address, ref index, ref sent))
            {
                return new ValueTask<int>(sent);
            }

            release = false;
            return SendBatchWindowsTailAsync(datagrams, destination, held: true, index, sent, cancellationToken);
        }
        catch (Exception e) when (CloseRaced(e))
        {
            return new ValueTask<int>(0);
        }
        finally
        {
            if (release)
            {
                _send.Release();
            }
        }
    }

    private SocketAddress SendAddress(IPEndPoint destination)
    {
        SocketAddress address;
        if (_sendAddress is { } kept && kept.Family == destination.AddressFamily)
        {
            address = kept;
        }
        else
        {
            address = new SocketAddress(destination.AddressFamily);
            _sendAddress = address;
        }
        Write(address, destination);
        return address;
    }

    // True when every datagram from index has been sent. False on WouldBlock, with index left on the run that did not go out.
    private bool TrySendWindowsRuns(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, SocketAddress address, ref int index, ref int sent)
    {
        ReadOnlySpan<ReadOnlyMemory<byte>> items = datagrams.Span;
        while (index < datagrams.Length)
        {
            if (!TryTakeRun(items, index, out int run, out ReadOnlyMemory<byte> block))
            {
                continue;
            }

            bool sentNow;
            int written;
            try
            {
                sentNow = TrySendNow(block.Span, address, out written);
            }
            catch (SocketException) when (run > 1)
            {
                _cutSendUsable = false;
                UdpOffloadBatch.TrySetSendSegmentSize(_socket, 0);
                _sendSegment = 0;
                continue;
            }

            if (!sentNow)
            {
                return false;
            }

            if (QuicPathCounters.Enabled)
            {
                QuicPathCounters.Send(run);
            }

            sent += written;
            index += run;
        }

        return true;
    }

    // The span stays in this method. An async caller cannot hold one across an await.
    private bool TryTakeRunAt(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, int index, out int run, out ReadOnlyMemory<byte> block)
        => TryTakeRun(datagrams.Span, index, out run, out block);

    // False when the socket refused the piece size. The caller retries the same index, one datagram at a time.
    private bool TryTakeRun(ReadOnlySpan<ReadOnlyMemory<byte>> items, int index, out int run, out ReadOnlyMemory<byte> block)
    {
        int maximum = _family == AddressFamily.InterNetworkV6 ? WindowsUdp.MaximumSendBytesV6 : WindowsUdp.MaximumSendBytes;
        run = _cutSendUsable ? CutRun(items, index, maximum) : 1;
        block = run == 1 ? items[index] : Join(items.Slice(index, run));
        if (run > 1)
        {
            int width = items[index].Length;
            if (_sendSegment != width)
            {
                if (!UdpOffloadBatch.TrySetSendSegmentSize(_socket, width))
                {
                    _cutSendUsable = false;
                    run = 0;
                    block = default;
                    return false;
                }

                _sendSegment = width;
            }
        }
        else
        {
            ClearSegmentFor(block.Length);
        }

        return true;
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
    private static int CutRun(ReadOnlySpan<ReadOnlyMemory<byte>> items, int start, int maximum)
    {
        int width = items[start].Length;
        if (width == 0)
        {
            return 1;
        }

        int total = width;
        int next = start + 1;
        while (next < items.Length && items[next].Length == width && total + width <= maximum)
        {
            total += width;
            next++;
        }

        if (next < items.Length && items[next].Length is > 0 && items[next].Length < width && total + items[next].Length <= maximum)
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

        byte[] scratch = _cutScratch ??= new byte[_family == AddressFamily.InterNetworkV6 ? WindowsUdp.MaximumSendBytesV6 : WindowsUdp.MaximumSendBytes];
        int length = 0;
        for (int i = 0; i < items.Length; i++)
        {
            items[i].Span.CopyTo(scratch.AsSpan(length));
            length += items[i].Length;
        }

        return new ReadOnlyMemory<byte>(scratch, 0, length);
    }

    private async ValueTask<int> SendBatchWindowsTailAsync(
        ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams,
        IPEndPoint destination,
        bool held,
        int index,
        int sent,
        CancellationToken cancellationToken)
    {
        if (!held && !await _send.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            await _send.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            SocketAddress address = SendAddress(destination);
            while (index < datagrams.Length)
            {
                if (TrySendWindowsRuns(datagrams, address, ref index, ref sent))
                {
                    break;
                }

                if (!TryTakeRunAt(datagrams, index, out int run, out ReadOnlyMemory<byte> block))
                {
                    continue;
                }

                int written;
                try
                {
                    written = await _socket.SendToAsync(block, SocketFlags.None, address, cancellationToken).ConfigureAwait(false);
                }
                catch (SocketException) when (run > 1)
                {
                    // The stack refused a cut send. The run goes out one datagram at a time from here on.
                    _cutSendUsable = false;
                    UdpOffloadBatch.TrySetSendSegmentSize(_socket, 0);
                    _sendSegment = 0;
                    continue;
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
        catch (Exception e) when (CloseRaced(e))
        {
            // A close that overlaps this send clears the socket handle inside the operation.
            return 0;
        }
        finally
        {
            _send.Release();
        }
    }

    // Cleared for one post so a busy socket still completes through the I/O completion port and the receive loop can leave the thread.
    internal bool InlineReceive = true;

    public ValueTask<UdpReceived> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        // A datagram already sitting in the socket buffer is copied on this thread. Posting ReceiveFromAsync for it pays an IOCP
        // wakeup and a thread-pool hop for bytes the kernel has already delivered. An empty queue, a cancelled token, and a
        // refused call leave the overlapped wait in place, which is also what observes cancellation.
        if (InlineReceive && !cancellationToken.IsCancellationRequested)
        {
            if (_syncReceive && TryReceiveWindows(buffer.Span, out UdpReceived ready))
            {
                return new ValueTask<UdpReceived>(ready);
            }

            // A test probe stands in for recvfrom so this drain runs on every operating system.
            if (MacUdp.ReceivePathActive && TryTakeMacWake(buffer.Span, out UdpReceived macReady))
            {
                return new ValueTask<UdpReceived>(macReady);
            }

            if (MacUdp.ReceivePathActive && TryReceiveMac(buffer.Span, out macReady))
            {
                return new ValueTask<UdpReceived>(macReady);
            }
        }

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
            Span<byte> raw = stackalloc byte[16];
            int port = batch.TakenRemoteAddress(0, raw);
            received = new UdpReceived(count, EndpointFor(raw[..(_family == AddressFamily.InterNetworkV6 ? 16 : 4)], port));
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

    // One non-blocking recvfrom. True when a datagram was copied into <paramref name="buffer"/> and <paramref name="received"/> names its source.
    // The source endpoint is the cached one when this peer is the peer of the previous datagram. WouldBlock and every other refusal return false
    // and leave the socket queue untouched, so the caller can post the overlapped receive.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool TryReceiveWindows(Span<byte> buffer, out UdpReceived received)
    {
        received = default;
        Span<byte> raw = stackalloc byte[WindowsUdp.SockAddrLengthV6];
        if (!WindowsUdp.TryReceiveFrom(_socket, buffer, raw, out int addressLength, out int count, out _) || count < 0)
        {
            return false;
        }

        NoteReceived(count);
        bool v6 = _family == AddressFamily.InterNetworkV6;
        int addressBytes = v6 ? 16 : 4;
        int offset = v6 ? 8 : 4;
        if (addressLength < offset + addressBytes)
        {
            received = new UdpReceived(count, new IPEndPoint(v6 ? IPAddress.IPv6Any : IPAddress.Any, 0));
            return true;
        }

        int port = (raw[2] << 8) | raw[3];
        received = new UdpReceived(count, EndpointFor(raw.Slice(offset, addressBytes), port));
        return true;
    }

    // One MSG_DONTWAIT recvfrom. True when a datagram was copied. An empty queue returns false and leaves the
    // socket blocking, so the caller posts the kqueue receive.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool TryReceiveMac(Span<byte> buffer, out UdpReceived received)
    {
        received = default;
        Span<byte> raw = stackalloc byte[MacUdp.AddressLengthV6];
        if (!MacUdp.TryReceiveOne(_socket, buffer, raw, out int addressLength, out int count) || count < 0)
        {
            return false;
        }

        NoteReceived(count);
        // A datagram this thread just took is no longer what the shard's level-triggered report is about. If more are
        // queued the armed filter reports again on the next wait, so clearing here cannot lose one.
        _kqueue?.ClearPending();
        Span<byte> address = stackalloc byte[16];
        if (!MacUdp.TryUnpackAddress(raw, addressLength, address, out int addressBytes, out int port) || addressBytes == 0)
        {
            bool v6 = _family == AddressFamily.InterNetworkV6;
            received = new UdpReceived(count, new IPEndPoint(v6 ? IPAddress.IPv6Any : IPAddress.Any, 0));
            return true;
        }

        received = new UdpReceived(count, EndpointFor(address.Slice(0, addressBytes), port));
        return true;
    }

    // Takes the next datagram already drained from a kqueue wake. Returns false when nothing is buffered.
    private bool TryTakeMacWake(Span<byte> buffer, out UdpReceived received)
    {
        lock (_groGate)
        {
            return TryTakeMacWakeLocked(buffer, out received);
        }
    }

    private bool TryTakeMacWakeLocked(Span<byte> buffer, out UdpReceived received)
    {
        received = default;
        PlainReceiveBatch? batch = _macWakeBatch;
        if (batch is null)
        {
            return false;
        }

        if (_macWakeIndex >= batch.Count)
        {
            _macWakeBatch = null;
            PlainReceiveBatch.Return(batch);
            return false;
        }

        int index = _macWakeIndex++;
        ReadOnlySpan<byte> datagram = batch.Datagram(index);
        int count = Math.Min(datagram.Length, buffer.Length);
        datagram[..count].CopyTo(buffer);
        NoteReceived(count);
        Span<byte> raw = stackalloc byte[16];
        int port = batch.RemoteAddress(index, raw);
        bool v6 = _family == AddressFamily.InterNetworkV6;
        received = new UdpReceived(count, EndpointFor(raw[..(v6 ? 16 : 4)], port));
        if (_macWakeIndex >= batch.Count)
        {
            _macWakeBatch = null;
            PlainReceiveBatch.Return(batch);
        }

        return true;
    }

    // Drains the run a kqueue report covers with one recvmsg_x (or the single-datagram loop when it is unavailable),
    // publishes the first datagram and keeps the rest for the following synchronous receives.
    private bool TryReceiveMacWake(Span<byte> buffer, out UdpReceived received)
    {
        received = default;
        PlainReceiveBatch batch;
        lock (_groGate)
        {
            if (TryTakeMacWakeLocked(buffer, out received))
            {
                return true;
            }

            batch = PlainReceiveBatch.Rent();
        }

        bool handedOff = false;
        try
        {
            int count = batch.Fill(_socket, PlainReceiveBatch.Capacity, SocketFlags.None, out int reads, out int stops);
            if (QuicPathCounters.Enabled)
            {
                QuicPathCounters.ReceiveFrom(reads, stops);
            }

            if (count == 0)
            {
                PlainReceiveBatch.Return(batch);
                return false;
            }

            lock (_groGate)
            {
                _macWakeBatch = batch;
                _macWakeIndex = 0;
                handedOff = true;
                return TryTakeMacWakeLocked(buffer, out received);
            }
        }
        catch
        {
            if (!handedOff)
            {
                PlainReceiveBatch.Return(batch);
            }

            throw;
        }
    }

    // True while the wake batch still holds datagrams past the one just taken, so another parked reader can be served.
    private bool HasMacWakeBuffered
    {
        get
        {
            lock (_groGate)
            {
                return _macWakeBatch is not null && _macWakeIndex < _macWakeBatch.Count;
            }
        }
    }

    // Drains one datagram through the kqueue wake batch path, leaving the rest buffered. Test hook.
    internal bool TryReceiveMacWakeForTest(Span<byte> buffer, out UdpReceived received) =>
        TryReceiveMacWake(buffer, out received);

    public int ReceiveQueued(int limit)
    {
        if (MacUdp.ReceivePathActive)
        {
            return ReceiveQueuedMac(limit);
        }

        if (_gro || (_bulk && StartCoalescing()))
        {
            return ReceiveQueuedCoalesced(limit);
        }

        if (_batchMode == 0)
        {
            _batchMode = UdpOffloadBatch.ReceiveEnabled(_family) ? 1 : 2;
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

    // The wake batch drained by a kqueue report holds datagrams older than anything still queued on the socket, so hand
    // those out first. Draining the socket while the wake batch still held some delivered newer datagrams ahead of them.
    private int ReceiveQueuedMac(int limit)
    {
        if (limit <= 0)
        {
            return 0;
        }

        lock (_groGate)
        {
            if (_macWakeBatch is { } wake)
            {
                // A held wake batch is cleared as soon as its index reaches Count, so it always has datagrams left.
                int available = wake.Count - _macWakeIndex;
                int take = Math.Min(limit, available);
                _macQueuedBatch = wake;
                _macQueuedBase = _macWakeIndex;
                _macWakeIndex += take;
                if (_macWakeIndex >= wake.Count)
                {
                    _macWakeBatch = null;
                    _macWakeIndex = 0;
                }

                return take;
            }
        }

        return ReceiveQueuedPlain(limit);
    }

    /// <summary>
    /// Takes datagrams the socket already holds on Windows and macOS. The socket is non-blocking for the read (it already is when the Windows send
    /// offload is on), and the read stops at <see cref="SocketError.WouldBlock"/>, so an empty queue does not wait. <c>ReceiveFrom</c> rejects
    /// <c>MSG_DONTWAIT</c>, so a Windows socket that is still blocking is switched for the drain and put back. macOS uses
    /// <c>recvfrom(MSG_DONTWAIT)</c> and leaves the socket blocking. Linux keeps the <c>recvmmsg</c> path,
    /// and anywhere else this returns zero, which is the portable path the caller already has.
    /// </summary>
    private int ReceiveQueuedPlain(int limit)
    {
        // A Darwin host and a probe-driven host read through the Darwin calls. Anything else needs Winsock for the non-blocking drain.
        if (limit <= 0 || (!OperatingSystem.IsWindows() && !MacUdp.ReceivePathActive))
        {
            return 0;
        }

        if (MacUdp.ReceivePathActive)
        {
            return DrainPlain(limit, SocketFlags.None);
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
                    // Restoring blocking mode can fail after the socket is reset.
                }
                catch (ObjectDisposedException)
                {
                    // The socket is already closed. Blocking mode is irrelevant.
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

            if (OperatingSystem.IsMacOS())
            {
                // This drain has taken everything the socket held up to its own limit. The armed filter reports again the
                // moment another datagram arrives, so the shard's flag is cleared here rather than left stale, which would
                // make DatagramPending answer true for a socket with nothing queued.
                _kqueue?.ClearPending();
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
        PlainReceiveBatch? macQueued;
        lock (_groGate)
        {
            macQueued = _macQueuedBatch;
            _macQueuedBatch = null;
            _macQueuedBase = 0;
            if (ReferenceEquals(macQueued, _macWakeBatch))
            {
                // The wake batch still owns the storage for the datagrams not handed out yet.
                macQueued = null;
            }
        }

        if (macQueued is not null)
        {
            PlainReceiveBatch.Return(macQueued);
        }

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
        if (_macQueuedBatch is not null)
        {
            return _macQueuedBatch.Datagram(_macQueuedBase + index);
        }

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
        // Sixteen bytes so an IPv6 source fits; an IPv4 source fills the first four and only that slice is read. The family is the socket's, which
        // is the family of every source this socket reports, including an IPv4-mapped source on a dual-stack IPv6 socket.
        Span<byte> raw = stackalloc byte[16];
        int port;
        if (_macQueuedBatch is not null)
        {
            port = _macQueuedBatch.RemoteAddress(_macQueuedBase + index, raw);
        }
        else if (_plainBatch is not null)
        {
            port = _plainBatch.RemoteAddress(index, raw);
        }
        else
        {
            LinuxUdp.ReceiveBatch? batch = _batch;
            ObjectDisposedException.ThrowIf(batch is null, typeof(UdpSocketTransport));
            port = _gro ? batch.TakenRemoteAddress(index, raw) : batch.RemoteAddress(index, raw);
        }

        return EndpointFor(raw[..(_family == AddressFamily.InterNetworkV6 ? 16 : 4)], port);
    }

    /// <summary>True when datagram <paramref name="index"/> came from <paramref name="known"/>, without allocating an endpoint.</summary>
    internal bool QueuedRemoteEquals(int index, IPEndPoint known)
    {
        Span<byte> raw = stackalloc byte[16];
        int port = ReadQueuedRemote(index, raw);
        if (port != known.Port)
        {
            return false;
        }

        int length = _family == AddressFamily.InterNetworkV6 ? 16 : 4;
        Span<byte> expected = stackalloc byte[16];
        if (!known.Address.TryWriteBytes(expected, out int written) || written != length)
        {
            return false;
        }

        return raw[..length].SequenceEqual(expected[..length]);
    }

    private int ReadQueuedRemote(int index, Span<byte> raw)
    {
        if (_macQueuedBatch is not null)
        {
            return _macQueuedBatch.RemoteAddress(_macQueuedBase + index, raw);
        }

        if (_plainBatch is not null)
        {
            return _plainBatch.RemoteAddress(index, raw);
        }

        LinuxUdp.ReceiveBatch? batch = _batch;
        ObjectDisposedException.ThrowIf(batch is null, typeof(UdpSocketTransport));
        return _gro ? batch.TakenRemoteAddress(index, raw) : batch.RemoteAddress(index, raw);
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
        Volatile.Write(ref _closed, 1);
        // The registration goes before the socket: it deletes the filter explicitly, so a descriptor number the kernel
        // reuses is never reported to a shard for a socket that has closed.
        _kqueue?.Dispose();
        _socket.Dispose();
        PlainReceiveBatch? wake;
        PlainReceiveBatch? macQueued;
        lock (_groGate)
        {
            wake = _macWakeBatch;
            _macWakeBatch = null;
            _macWakeIndex = 0;
            macQueued = _macQueuedBatch;
            _macQueuedBatch = null;
            _macQueuedBase = 0;
        }

        if (wake is not null)
        {
            PlainReceiveBatch.Return(wake);
        }

        if (macQueued is not null && !ReferenceEquals(macQueued, wake))
        {
            PlainReceiveBatch.Return(macQueued);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ThrowIfClosed() =>
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);

    private bool CloseRaced(Exception exception) =>
        Volatile.Read(ref _closed) != 0 && exception is ObjectDisposedException or NullReferenceException;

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

    private static void PreferInlineCompletions(Socket socket)
    {
        // Socket.PreferInlineCompletions is private and has no public setter.
#pragma warning disable S3011 // NOSONAR S3011 -- Socket.PreferInlineCompletions is private and has no public setter.
        PropertyInfo? property = InlineCompletionsProperty ??= typeof(Socket).GetProperty(
            "PreferInlineCompletions",
            BindingFlags.Instance | BindingFlags.NonPublic);
#pragma warning restore S3011
        if (property is null || !property.CanWrite)
        {
            return;
        }

        try
        {
            property.SetValue(socket, true);
        }
        catch (TargetInvocationException)
        {
            // The runtime declined the switch. Receives stay on the thread pool, which is the path already measured.
        }
    }

    private static PropertyInfo? InlineCompletionsProperty;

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

    // Many peers at once (a burst of client ports) used to miss a one-slot cache and allocate an
    // IPAddress plus an IPEndPoint per datagram. The slot mixes the port with the last address byte.
    // A hit compares the stored bytes and returns the same endpoint. A miss publishes length last so a
    // concurrent reader cannot observe a half-written address as a hit.
    internal IPEndPoint EndpointFor(ReadOnlySpan<byte> address, int port)
    {
        if (address.Length is not (4 or 16))
        {
            return new IPEndPoint(new IPAddress(address), port);
        }

        // (port xor (lastByte << 8)) puts the address byte above an 8-bit mask, so the byte is
        // folded back into the low bits. Otherwise every peer on the same port residue shares a slot.
        int lastByte = address[^1];
        int slot = (port ^ (lastByte << 8) ^ lastByte) & (PeerCacheSlots - 1);
        IPEndPoint? cached = _peers[slot];
        if (cached is not null
            && _peerLength[slot] == address.Length
            && _peerPort[slot] == port
            && _peerBytes.AsSpan(slot * 16, address.Length).SequenceEqual(address)
            && _peerLength[slot] == address.Length
            && _peerPort[slot] == port)
        {
            return cached;
        }

        var created = new IPEndPoint(new IPAddress(address), port);
        lock (_gate)
        {
            cached = _peers[slot];
            if (cached is not null
                && _peerLength[slot] == address.Length
                && _peerPort[slot] == port
                && _peerBytes.AsSpan(slot * 16, address.Length).SequenceEqual(address))
            {
                return cached;
            }

            _peerLength[slot] = 0;
            address.CopyTo(_peerBytes.AsSpan(slot * 16));
            if (address.Length < 16)
            {
                _peerBytes.AsSpan((slot * 16) + address.Length, 16 - address.Length).Clear();
            }

            _peerPort[slot] = port;
            _peers[slot] = created;
            _peerLength[slot] = address.Length;
        }

        return created;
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
    private sealed class ReceiveOp : IValueTaskSource<UdpReceived>, IKqueueWaiter
    {
        private readonly UdpSocketTransport _owner;

        private readonly Action _onSocket;

        private ManualResetValueTaskSourceCore<UdpReceived> _core;

        private ConfiguredValueTaskAwaitable<int>.ConfiguredValueTaskAwaiter _awaiter;

        private SocketAddress? _address;

        private Memory<byte> _buffer;

        private CancellationToken _token;

        private bool _coalesced;

        // The registration this operation parked on, and the cancel registration that releases it. Both are cleared
        // before the result is published.
        private KqueueUdpRegistration? _macRegistration;

        private CancellationTokenRegistration _macCancel;

        // 0 while the operation may still be settled, 1 once a report or a cancel has taken it. The shard thread and the
        // cancelling thread both try, and only one may publish.
        private int _macSettled;

        internal ReceiveOp(UdpSocketTransport owner)
        {
            _owner = owner;
            _onSocket = OnSocket;
            _core = default;
        }

        internal ValueTask<UdpReceived> Start(Memory<byte> buffer, bool coalesced, CancellationToken token)
        {
            _buffer = buffer;
            _token = token;
            _coalesced = coalesced;
            _macRegistration = null;
            _macCancel = default;
            Volatile.Write(ref _macSettled, 0);
            // The shard thread publishes this operation's result, and the reader's continuation resumes on the pool rather
            // than inside the shard's dispatch loop. Running it inline serializes every socket on the shard behind one
            // connection's decrypt, handle, and send — two or three connections rarely overlap a batch, six always do — and
            // it lets one connection's exception unwind into the shard's dispatch, which is what retired a live socket's
            // read filter and left its reader parked forever. This is also the configuration the h3-h1c win was measured in.
            _core.RunContinuationsAsynchronously = _owner._kqueue is not null && !coalesced;
            SocketAddress address = _owner.RentAddress();
            _address = address;
            short version = _core.Version;
            if (!Pump(out UdpReceived received, out Exception? error))
            {
                // Waiting on the socket or on the shard. The completion may already be running on another thread, so
                // nothing here touches this operation again.
                if (QuicPathCounters.Enabled)
                {
                    QuicPathCounters.RecvAsyncHop();
                }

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
            if (_owner._kqueue is not null && !_coalesced)
            {
                // A Darwin socket with a shard registration parks on the shard's level-triggered report instead of
                // posting a read the runtime would register on the same descriptor. The drain happens on the shard
                // thread, which is the same inline completion the Linux reactor does.
                return PumpKqueue(out received, out error);
            }

            received = default;
            error = null;
            SocketAddress address = _address!;
            try
            {
                while (true)
                {
                    ValueTask<int> pending = PostReceive(address);
                    if (pending.IsCompletedSuccessfully)
                    {
                        if (Take(pending.Result, address, out received))
                        {
                            return true;
                        }

                        continue;
                    }

                    if (!pending.IsCompleted)
                    {
                        _awaiter = pending.ConfigureAwait(false).GetAwaiter();
                        _awaiter.UnsafeOnCompleted(_onSocket);
                        return false;
                    }

                    // Faulted or canceled. GetResult is the one consumption and throws the same exception as before.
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

        private ValueTask<int> PostReceive(SocketAddress address)
        {
            if (_coalesced)
            {
                address.Size = address.Buffer.Length;
                return _owner._socket.ReceiveFromAsync(_owner._peek, SocketFlags.Peek, address, _token);
            }

            return _owner._socket.ReceiveFromAsync(_buffer, SocketFlags.None, address, _token);
        }

        // Drains the socket and parks on its slot when it is empty. The registration is level triggered, so a datagram
        // that arrives between the drain and the park is still reported.
    private bool PumpKqueue(out UdpReceived received, out Exception? error)
    {
        received = default;
        error = null;
        try
        {
            while (true)
            {
                if (_token.IsCancellationRequested)
                {
                    // A wait that has already been cancelled is answered without a drain, which is what the portable
                    // read does when the token is spent before the overlapped receive is posted.
                    error = new OperationCanceledException(_token);
                    return true;
                }

                if (_owner.TryTakeMacWake(_buffer.Span, out received))
                {
                    return true;
                }

                if (_owner.TryReceiveMac(_buffer.Span, out received))
                {
                    return true;
                }

                KqueueUdpRegistration? registration = _owner._kqueue;
                if (registration is null)
                {
                    // The shard went away mid-park. The portable read observes the datagram and the cancellation.
                    return Pump(out received, out error);
                }

                // The drain found the socket empty, which is the one thing that may clear the pending flag. Leaving it set
                // would make DatagramPending answer true forever for a socket with nothing queued, and the connection loop
                // would spin; the armed filter reports the next arrival from here.
                registration.ClearPending();

                if (_token.CanBeCanceled)
                {
                    _macCancel = _token.UnsafeRegister(static state => ((ReceiveOp)state!).OnMacCancelled(), this);
                }

                _macRegistration = registration;
                if (registration.TryPark(this))
                {
                    return false;
                }

                // Not parked: a datagram arrived between the drain and the park, or the registration is gone. Either way
                // the drain runs again, and the level-triggered filter brings the next one.
                _macRegistration = null;
                _macCancel.Dispose();
                _macCancel = default;
                if (!registration.IsRegistered)
                {
                    return TryFaultOrPortable(registration, ref received, ref error);
                }
            }
        }
        catch (Exception exception)
        {
            error = exception;
            return true;
        }
    }

    // A retired registration is not a closed socket. Its filter was removed because a reader's callback
    // threw, and falling through to the portable read there would leave the connection alive with no
    // receive at all — the fault has to reach the caller so it can fail the connection.
    private bool TryFaultOrPortable(KqueueUdpRegistration registration, ref UdpReceived received, ref Exception? error)
    {
        if (registration.Fault is Exception fault)
        {
            error = new UdpTransportFaultException(
                "The Darwin read poller retired this socket's read filter.", fault);
            return true;
        }

        return Pump(out received, out error);
    }

        /// <summary>A datagram arrived on the shard thread. The drain runs there so the loop is resumed with the bytes.</summary>
        bool IKqueueWaiter.OnReadable()
        {
            if (Interlocked.Exchange(ref _macSettled, 1) != 0)
            {
                return false;
            }

            UdpReceived received = default;
            Exception? error = null;
            try
            {
                KqueueUdpRegistration? registration = _macRegistration;
                registration?.ClearPending();
                if (!_owner.TryTakeMacWake(_buffer.Span, out received) && !_owner.TryReceiveMacWake(_buffer.Span, out received))
                {
                    // The report was spent by another reader on this socket, or the datagram was dropped between the
                    // report and the drain. Re-park rather than resume the loop with nothing.
                    Volatile.Write(ref _macSettled, 0);
                    _macRegistration = null;
                    _macCancel.Dispose();
                    _macCancel = default;
                    if (!PumpKqueue(out received, out error))
                    {
                        // Parked again: the next report owns the operation.
                        return false;
                    }
                }
            }
            catch (Exception exception)
            {
                error = exception;
            }

            Publish(received, error);

            // One recvmsg_x drained a run of datagrams, but only this reader was handed one. Tell the shard to serve the
            // next parked reader at once: the kernel queue is now empty, so no further kqueue report will wake it.
            return _owner.HasMacWakeBuffered;
        }

        /// <summary>The wait was cancelled. Release the park so the slot does not hold a reader that has gone.</summary>
        private void OnMacCancelled()
        {
            if (Interlocked.Exchange(ref _macSettled, 1) != 0)
            {
                return;
            }

            _macRegistration?.Unpark(this);
            Publish(default, new OperationCanceledException(_token));
        }

        /// <summary>The shard stopped, or the socket is closing. The park will not be reported again.</summary>
        void IKqueueWaiter.OnShardClosed()
        {
            if (Interlocked.Exchange(ref _macSettled, 1) != 0)
            {
                return;
            }

            Publish(default, new ObjectDisposedException(nameof(UdpSocketTransport)));
        }

        /// <summary>
        ///     A report on this descriptor could not be delivered: this reader's callback threw and the shard retired the
        ///     registration. The socket is not necessarily closed, so the failure is surfaced as-is rather than as a
        ///     disposal. A reader that treated this as disposal is what let the client loop swallow it and hang.
        /// </summary>
        void IKqueueWaiter.OnShardFaulted(Exception error)
        {
            if (Interlocked.Exchange(ref _macSettled, 1) != 0)
            {
                return;
            }

            Publish(default, new UdpTransportFaultException(
                "The Darwin read poller retired this socket's read filter.", error));
        }

        // Publishes one result and gives the operation's address back. The reader's continuation may post the next
        // receive on this thread, so the address goes back first.
        private void Publish(UdpReceived received, Exception? error)
        {
            _macRegistration = null;
            _macCancel.Dispose();
            _macCancel = default;
            SocketAddress? address = _address;
            _address = null;
            if (address is not null)
            {
                _owner.ReturnAddress(address);
            }

            if (error is null)
            {
                _core.SetResult(received);
            }
            else
            {
                _core.SetException(error);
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
    internal sealed class PlainReceiveBatch
    {
        internal const int Capacity = LinuxUdp.ReceiveBatch.Capacity;

        // One datagram per slot. This path does not coalesce, and the path-MTU ceiling is under 1500 bytes, so 2048
        // keeps a 32-wide batch in one 64 KiB buffer instead of a 2 MiB slab.
        private const int SliceBytes = 2048;

        private static readonly PlainReceiveBatch?[] Pool = new PlainReceiveBatch?[128];

        private readonly byte[] _storage = GC.AllocateUninitializedArray<byte>(Capacity * SliceBytes);

        private readonly int[] _lengths = new int[Capacity];

        // Sixteen bytes per source so an IPv6 source fits; an IPv4 source fills the first four and the rest stay zero.
        private readonly byte[] _addresses = new byte[Capacity * 16];

        // The raw sockaddr the batch read wrote, a full Darwin sockaddr_in6 per slot so an IPv6 source fits whole.
        private readonly byte[] _rawAddresses = new byte[Capacity * MacUdp.AddressLengthV6];

        private readonly int[] _rawAddressLengths = new int[Capacity];

        private readonly int[] _ports = new int[Capacity];

        private readonly int[] _addressLengths = new int[Capacity];

        // Built for the family of the socket it first drains. A pooled batch can be handed to a socket of the other family, and then it is rebuilt once.
        private SocketAddress? _address;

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

        internal int Count => _count;

        internal ReadOnlySpan<byte> Datagram(int index) => _storage.AsSpan(index * SliceBytes, _lengths[index]);

        internal int RemoteAddress(int index, Span<byte> address)
        {
            _addresses.AsSpan(index * 16, _addressLengths[index]).CopyTo(address);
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

            int addressLength = socket.AddressFamily == AddressFamily.InterNetworkV6 ? 16 : 4;
            bool v6 = addressLength == 16;

            // A blocking socket still asks whether anything is queued. A non-blocking one, which is every Windows send socket and
            // this drain after it has cleared the flag, stops on WouldBlock. Available is FIONREAD and takes the UDP queue lock.
            bool probeFirst = socket.Blocking;
            if (MacUdp.ReceivePathActive && flags == SocketFlags.None)
            {
                FillMac(socket, limit, out reads, out stops);
                return _count;
            }

            if (OperatingSystem.IsWindows() && !probeFirst && flags == SocketFlags.None && UdpOffloadBatch.WindowsFastPathEnabled)
            {
                FillWindows(socket, limit, addressLength, v6, out reads, out stops);
                return _count;
            }

            // A pooled batch may have last served a socket of the other family. Its address buffer is rebuilt once when that happens.
            // The Windows fast path above never builds one.
            if (_address is null || _address.Family != socket.AddressFamily)
            {
                _address = new SocketAddress(socket.AddressFamily);
            }

            var layout = new FillLayout
            {
                AddressLength = addressLength,
                V6 = v6,
                ProbeFirst = probeFirst,
            };
            int stored = FillPortable(socket, limit, flags, ref layout);
            reads = layout.Reads;
            stops = layout.Stops;
            return stored;
        }

        private struct FillLayout
        {
            internal int AddressLength;
            internal bool V6;
            internal bool ProbeFirst;
            internal int Interrupted;
            internal int Reads;
            internal int Stops;
        }

        private int FillPortable(Socket socket, int limit, SocketFlags flags, ref FillLayout layout)
        {
            SocketAddress address = _address!;
            while (_count < limit)
            {
                if (layout.ProbeFirst && QueueEmpty(socket, ref layout.Stops))
                {
                    break;
                }

                FillStep step = ReceiveOne(socket, flags, address, ref layout);
                if (step == FillStep.Stop)
                {
                    break;
                }

                if (step == FillStep.Again)
                {
                    continue;
                }
            }

            return _count;
        }

        private static bool QueueEmpty(Socket socket, ref int stops)
        {
            // Poll is the check on macOS: Available there flickers to zero while datagrams are still queued.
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

            if (!empty)
            {
                return false;
            }

            stops++;
            return true;
        }

        private enum FillStep : byte
        {
            Stored,
            Stop,
            Again,
        }

        private FillStep ReceiveOne(Socket socket, SocketFlags flags, SocketAddress address, ref FillLayout layout)
        {
            address.Size = address.Buffer.Length;
            int read;
            try
            {
                read = socket.ReceiveFrom(_storage.AsSpan(_count * SliceBytes, SliceBytes), flags, address);
            }
            catch (SocketException exception) when (exception.SocketErrorCode == SocketError.WouldBlock)
            {
                layout.Stops++;
                return FillStep.Stop;
            }
            catch (SocketException exception) when (exception.SocketErrorCode == SocketError.Interrupted)
            {
                if (++layout.Interrupted > 4)
                {
                    return FillStep.Stop;
                }

                return FillStep.Again;
            }
            catch (SocketException)
            {
                // A read the socket will not do is the same as an empty queue. The caller keeps the datagram it already took,
                // which is what it did before this drain existed.
                layout.Stops++;
                return FillStep.Stop;
            }

            layout.Reads++;
            ReadOnlySpan<byte> raw = address.Buffer.Span;
            _ports[_count] = (raw[2] << 8) | raw[3];
            raw.Slice(layout.V6 ? 8 : 4, layout.AddressLength).CopyTo(_addresses.AsSpan(_count * 16, layout.AddressLength));
            _addressLengths[_count] = layout.AddressLength;
            _lengths[_count] = read;
            _count++;
            return FillStep.Stored;
        }

        // The same drain as the managed loop, through recvfrom. An empty queue is a bool, so it does not throw, and the source is taken from the
        // sockaddr the stack wrote. No SocketAddress is built.
        private void FillWindows(Socket socket, int limit, int addressLength, bool v6, out int reads, out int stops)
        {
            reads = 0;
            stops = 0;
            Span<byte> raw = stackalloc byte[WindowsUdp.SockAddrLengthV6];
            int need = v6 ? 24 : 8;
            while (_count < limit)
            {
                if (!WindowsUdp.TryReceiveFrom(socket, _storage.AsSpan(_count * SliceBytes, SliceBytes), raw, out int got, out int read, out _))
                {
                    // WouldBlock and any other refusal both end the drain. The datagrams already copied stay with the caller.
                    stops++;
                    break;
                }

                if (got < need)
                {
                    stops++;
                    break;
                }

                reads++;
                _ports[_count] = (raw[2] << 8) | raw[3];
                raw.Slice(v6 ? 8 : 4, addressLength).CopyTo(_addresses.AsSpan(_count * 16, addressLength));
                _addressLengths[_count] = addressLength;
                _lengths[_count] = read;
                _count++;
            }
        }

        // The same drain as the Windows recvfrom loop, through Darwin recvfrom(MSG_DONTWAIT). An empty queue is a bool. A run of datagrams
        // the socket already holds comes back in one recvmsg_x; when the batch call is not there, the loop below takes over without a gap.
        private void FillMac(Socket socket, int limit, out int reads, out int stops)
        {
            reads = 0;
            stops = 0;
            Span<byte> raw = stackalloc byte[MacUdp.AddressLengthV6];
            Span<byte> address = stackalloc byte[16];
            if (TryFillMacBatch(socket, limit, address, out int batchReads, out int batchStops))
            {
                reads = batchReads;
                stops = batchStops;
                return;
            }

            while (_count < limit)
            {
                if (!MacUdp.TryReceiveOne(socket, _storage.AsSpan(_count * SliceBytes, SliceBytes), raw, out int addressLength, out int read))
                {
                    stops++;
                    break;
                }

                if (!MacUdp.TryUnpackAddress(raw, addressLength, address, out int unpacked, out int port) || unpacked == 0)
                {
                    stops++;
                    break;
                }

                reads++;
                _ports[_count] = port;
                address.Slice(0, unpacked).CopyTo(_addresses.AsSpan(_count * 16, unpacked));
                _addressLengths[_count] = unpacked;
                _lengths[_count] = read;
                _count++;
            }
        }

        private bool TryFillMacBatch(Socket socket, int limit, Span<byte> address, out int reads, out int stops)
        {
            reads = 0;
            stops = 0;
            if (!MacUdp.BatchReceiveAvailable)
            {
                return false;
            }

            int batched = MacUdp.TryReceiveBatch(
                socket,
                _storage.AsSpan(0, limit * SliceBytes),
                SliceBytes,
                limit,
                _lengths.AsSpan(0, limit),
                _rawAddresses.AsSpan(0, limit * MacUdp.AddressLengthV6),
                _rawAddressLengths.AsSpan(0, limit));
            if (batched > 0)
            {
                for (int i = 0; i < batched; i++)
                {
                    int sourceLength = _rawAddressLengths[i];
                    if (!MacUdp.TryUnpackAddress(
                            _rawAddresses.AsSpan(i * MacUdp.AddressLengthV6, sourceLength),
                            sourceLength,
                            address,
                            out int unpacked,
                            out int port)
                        || unpacked == 0)
                    {
                        // A source this host does not understand ends the drain, as it does on the single-datagram read.
                        _count = i;
                        stops++;
                        return true;
                    }

                    _ports[i] = port;
                    address.Slice(0, unpacked).CopyTo(_addresses.AsSpan(i * 16, unpacked));
                    _addressLengths[i] = unpacked;
                }

                _count = batched;
                reads = batched;
                if (batched < limit)
                {
                    // The batch call takes everything the queue held up to the limit, so a short result means the queue ran dry.
                    stops++;
                }

                return true;
            }

            if (batched == 0)
            {
                // The batch read found an empty queue, which is the same stop the loop below reports.
                stops++;
                return true;
            }

            return false;
        }
    }
}
