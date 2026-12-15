using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace Titanium.Quic.UdpOffload;

/// <summary>Batch send and receive. The portable socket path remains when this is off.</summary>
internal static class UdpOffloadBatch
{
    private static readonly System.Threading.Lock Gate = new();

    // Read once. The send and receive paths used to query the environment on every datagram.
    private static readonly bool OffloadSwitchOff =
        string.Equals(Environment.GetEnvironmentVariable("TITANIUM_UDP_OFFLOAD"), "0", StringComparison.Ordinal);

    private static bool _probed;

    private static bool _send;

    private static bool _segment;

    private static bool _receive;

    private static bool _gro;

    // The same four answers for an IPv6 socket. Linux takes every one of these calls on both families, but the address a socket is bound to is
    // written by hand, so each probe runs a second time over the IPv6 loopback and a family whose round trip failed is left on the portable path.
    private static bool _send6;

    private static bool _segment6;

    private static bool _receive6;

    private static bool _gro6;

    internal static bool IsEnabled
    {
        get
        {
            if (OffloadSwitchOff)
            {
                return false;
            }

            Probe();
            return _send || _send6;
        }
    }

    /// <summary>True when a socket of this family takes the batch send. The kernel call is the same for both families; the address it writes differs.</summary>
    internal static bool SendEnabled(AddressFamily family)
    {
        if (OffloadSwitchOff || !OperatingSystem.IsLinux())
        {
            return false;
        }

        Probe();
        return family == AddressFamily.InterNetworkV6 ? _send6 : _send;
    }

    private static int _windowsState;

    private static int _windowsState6;

    /// <summary>
    /// True on Windows when the offload is not switched off and a probe saw one large send arrive as the datagrams it was cut into. The socket then takes
    /// <c>UDP_SEND_MSG_SIZE</c> and a synchronous non-blocking send. Always false elsewhere. Each address family has its own probe state, so an IPv6
    /// socket only takes the cut send when the IPv6 round trip accepted it.
    /// </summary>
    internal static bool WindowsSendEnabled(AddressFamily family)
    {
        if (!OperatingSystem.IsWindows() || OffloadSwitchOff)
        {
            return false;
        }

        if (family != AddressFamily.InterNetwork && family != AddressFamily.InterNetworkV6)
        {
            return false;
        }

        bool v6 = family == AddressFamily.InterNetworkV6;
        int state = Volatile.Read(ref v6 ? ref _windowsState6 : ref _windowsState);
        if (state == 0)
        {
            state = WindowsUdp.Probe(family) ? 1 : 2;
            Volatile.Write(ref v6 ? ref _windowsState6 : ref _windowsState, state);
        }

        return state == 1;
    }

    /// <summary>
    /// True on Windows when <c>TITANIUM_UDP_OFFLOAD</c> is not <c>0</c>. The plain <c>recvfrom</c> and <c>sendto</c> calls do not depend on the cut-send
    /// probe, so an IPv6 socket takes them even though <see cref="WindowsSendEnabled"/> stays false there. The managed socket methods stay in use when
    /// the switch is <c>0</c>.
    /// </summary>
    internal static bool WindowsFastPathEnabled =>
        OperatingSystem.IsWindows()
        && !OffloadSwitchOff;

    private static int _macState;

    private static int _macState6;

    /// <summary>
    /// True on macOS when <c>TITANIUM_UDP_OFFLOAD</c> is not <c>0</c> and a probe saw an ordinary socket of this family with the don't-fragment flag on
    /// carry a datagram of <paramref name="probeBytes"/> bytes across loopback unchanged. This enables the path-MTU search only: macOS has no batch
    /// read, no segmented send and no coalescing read in this library, and this does not turn any of them on. The switch has no other meaning on
    /// macOS (<see cref="IsEnabled"/> is always false there), so here it only gates the search. Always false elsewhere.
    /// </summary>
    internal static bool MacOsPathSearchEnabled(int probeBytes, AddressFamily family)
    {
        if (!OperatingSystem.IsMacOS() || OffloadSwitchOff)
        {
            return false;
        }

        if (family != AddressFamily.InterNetwork && family != AddressFamily.InterNetworkV6)
        {
            return false;
        }

        bool v6 = family == AddressFamily.InterNetworkV6;
        int state = Volatile.Read(ref v6 ? ref _macState6 : ref _macState);
        if (state == 0)
        {
            state = ProbeMacOsDatagram(probeBytes, family) ? 1 : 2;
            Volatile.Write(ref v6 ? ref _macState6 : ref _macState, state);
        }

        return state == 1;
    }

    // One datagram of the probe size over a fresh loopback pair of this family, with don't-fragment on. The flag must read back as set, so a probe
    // that is too large for a path is refused by the kernel (EMSGSIZE) and not cut into fragments that would arrive and make the size look usable.
    private static bool ProbeMacOsDatagram(int probeBytes, AddressFamily family)
    {
        IPAddress loopback = family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Loopback : IPAddress.Loopback;
        try
        {
            using var sender = new Socket(family, SocketType.Dgram, ProtocolType.Udp);
            using var receiver = new Socket(family, SocketType.Dgram, ProtocolType.Udp);
            sender.DontFragment = true;
            if (!sender.DontFragment)
            {
                return false;
            }

            sender.Bind(new IPEndPoint(loopback, 0));
            receiver.Bind(new IPEndPoint(loopback, 0));
            receiver.ReceiveTimeout = 1000;
            var datagram = new byte[probeBytes];
            datagram[0] = 0x5a;
            datagram[probeBytes - 1] = 0xa5;
            if (sender.SendTo(datagram, (IPEndPoint)receiver.LocalEndPoint!) != probeBytes)
            {
                return false;
            }

            var buffer = new byte[probeBytes + 64];
            int got = receiver.Receive(buffer);
            return got == probeBytes && buffer[0] == 0x5a && buffer[probeBytes - 1] == 0xa5;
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

    /// <summary>Sets the size a large send is cut to on a Windows socket. Zero turns the cutting off. Returns false when the socket refuses.</summary>
    internal static bool TrySetSendSegmentSize(Socket socket, int size)
    {
        return OperatingSystem.IsWindows() && WindowsUdp.TrySetSegmentSize(socket, size);
    }

    internal static bool SegmentSupported(Socket socket) => SegmentEnabled(socket.AddressFamily);

    internal static bool TrySend(Socket socket, ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint destination, out int datagramsSent, out int bytes)
    {
        datagramsSent = 0;
        bytes = 0;
        if (!SendEnabled(socket.AddressFamily))
        {
            return false;
        }

        return LinuxUdp.Send(socket, datagrams, destination, SegmentEnabled(socket.AddressFamily), out datagramsSent, out bytes);
    }

    internal static int TryReceive(Socket socket, Span<byte> buffer, Span<int> counts)
    {
        if (!ReceiveEnabled(socket.AddressFamily))
        {
            return 0;
        }

        return LinuxUdp.Receive(socket, buffer, counts);
    }

    /// <summary>Stores the datagrams the socket already holds, up to <paramref name="limit"/>. Each keeps its own source address. Returns 0 when none are queued.</summary>
    internal static int TryReceive(Socket socket, LinuxUdp.ReceiveBatch batch, int limit)
    {
        return OperatingSystem.IsLinux() ? LinuxUdp.Receive(socket, batch, limit) : 0;
    }

    /// <summary>True when the batch read is available for this family: Linux, the offload is not switched off, and the probe accepted it.</summary>
    internal static bool ReceiveEnabled(AddressFamily family)
    {
        if (OffloadSwitchOff || !OperatingSystem.IsLinux())
        {
            return false;
        }

        Probe();
        return family == AddressFamily.InterNetworkV6 ? _receive6 : _receive;
    }

    /// <summary>True when the kernel cuts one segmented send for this family.</summary>
    internal static bool SegmentEnabled(AddressFamily family)
    {
        if (!SendEnabled(family))
        {
            return false;
        }

        return family == AddressFamily.InterNetworkV6 ? _segment6 : _segment;
    }

    /// <summary>
    /// Takes the storage for <see cref="TryReceive(Socket, LinuxUdp.ReceiveBatch, int)"/> from a process-wide pool. The caller owns it until
    /// <see cref="ReturnReceiveBatch"/>. Each slot is its own 64 KiB buffer, so the batch is not one large-object allocation.
    /// <para>
    ///     A batch is one pinned 2 MiB of slabs (32 x 64 KiB), so the pool is bounded well below the number of sockets a process
    ///     may hold: it only ever needs to cover the readers that are draining at the same instant, and a batch is created on
    ///     first use rather than up front. An idle HTTP/3 listener that received a burst and then went quiet used to keep every
    ///     batch it had ever borrowed, which is where tens of MiB of pinned memory survived with no traffic to justify it.
    ///     <see cref="ReleaseIdleBatches"/> is what a stopping listener calls to hand the slabs back.
    /// </para>
    /// </summary>
    internal static LinuxUdp.ReceiveBatch RentReceiveBatch(int liveReaders = MaxPooledBatches)
    {
        int slots = Math.Clamp(liveReaders, 1, MaxPooledBatches);
        for (int i = 0; i < slots; i++)
        {
            LinuxUdp.ReceiveBatch? held = Volatile.Read(ref Pool[i]);
            if (held is not null && Interlocked.CompareExchange(ref Pool[i], null, held) == held)
            {
                return held;
            }
        }

        return new LinuxUdp.ReceiveBatch();
    }

    internal static void ReturnReceiveBatch(LinuxUdp.ReceiveBatch batch)
    {
        batch.Clear();
        for (int i = 0; i < Pool.Length; i++)
        {
            if (Volatile.Read(ref Pool[i]) is null && Interlocked.CompareExchange(ref Pool[i], batch, null) is null)
            {
                return;
            }
        }

        // Every slot holds an idle batch already, which is more than a process has sockets reading at once; this one is left to the collector.
    }

    /// <summary>
    /// Drops every idle batch, so the pinned slabs behind them are collected. A listener calls this once it stops reading:
    /// without it an HTTP/3 listener that saw a burst kept up to the whole pool pinned for the life of the process.
    /// </summary>
    /// <returns>How many idle batches were dropped.</returns>
    internal static int ReleaseIdleBatches()
    {
        int released = 0;
        for (int i = 0; i < Pool.Length; i++)
        {
            LinuxUdp.ReceiveBatch? held = Volatile.Read(ref Pool[i]);
            if (held is not null && Interlocked.CompareExchange(ref Pool[i], null, held) == held)
            {
                held.Clear();
                released++;
            }
        }

        return released;
    }

    /// <summary>The most batches the pool keeps idle. One batch is 32 pinned 64 KiB slabs, so this is the pool's memory ceiling.</summary>
    internal const int MaxPooledBatches = 8;

    /// <summary>How many batches the pool currently holds idle. A test reads it to see a return land and a release drop them.</summary>
    internal static int PooledBatchCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < Pool.Length; i++)
            {
                if (Volatile.Read(ref Pool[i]) is not null)
                    count++;
            }

            return count;
        }
    }

    // A fixed set of slots, not a ConcurrentStack, because a stack allocates a node for every push and a batch goes back after each read.
    private static readonly LinuxUdp.ReceiveBatch?[] Pool = new LinuxUdp.ReceiveBatch?[MaxPooledBatches];

    /// <summary>True when the kernel takes <c>UDP_GRO</c> and the probe saw a coalescing read cut its datagrams correctly.</summary>
    internal static bool GroSupported => IsEnabled && (_gro || _gro6) && OperatingSystem.IsLinux();

    /// <summary>True when <c>UDP_GRO</c> is available for this socket's family.</summary>
    internal static bool GroEnabled(AddressFamily family)
    {
        if (!GroSupported)
        {
            return false;
        }

        return family == AddressFamily.InterNetworkV6 ? _gro6 : _gro;
    }

    /// <summary>
    /// Turns on <c>UDP_GRO</c> for a socket whose every read goes through <see cref="TryReceiveCoalesced"/>. A read that does not know about the
    /// segment-size control message sees a run of datagrams as one. Returns false, and leaves the socket alone, when the probe has not accepted it.
    /// Both address families take it: the option is on <c>IPPROTO_UDP</c>, not on <c>IPPROTO_IP</c>.
    /// </summary>
    internal static bool TryEnableGro(Socket socket)
    {
        return GroEnabled(socket.AddressFamily) && LinuxUdp.TryEnableGro(socket);
    }

    /// <summary>Stores up to <paramref name="limit"/> queued messages of a socket that has <c>UDP_GRO</c> on. Cut them with <see cref="LinuxUdp.ReceiveBatch.Take"/>.</summary>
    internal static int TryReceiveCoalesced(Socket socket, LinuxUdp.ReceiveBatch batch, int limit)
    {
        return OperatingSystem.IsLinux() ? LinuxUdp.ReceiveCoalesced(socket, batch, limit) : 0;
    }

    // A fresh pair, so the sockets that carry traffic never see the option unless a caller asks for it. Plain sends of unequal sizes and, where the
    // segmented send works, a run of equal ones: either way the read must hand back the datagrams that were sent, whether the kernel merged them or not.
    private static bool ProbeGro(AddressFamily family, bool segment)
    {
        IPAddress loopback = family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Loopback : IPAddress.Loopback;
        using var sender = new Socket(family, SocketType.Dgram, ProtocolType.Udp);
        using var receiver = new Socket(family, SocketType.Dgram, ProtocolType.Udp);
        sender.Bind(new IPEndPoint(loopback, 0));
        receiver.Bind(new IPEndPoint(loopback, 0));
        if (!LinuxUdp.TryEnableGro(receiver))
        {
            return false;
        }

        var target = (IPEndPoint)receiver.LocalEndPoint!;
        var senderEndpoint = (IPEndPoint)sender.LocalEndPoint!;
        var batch = new LinuxUdp.ReceiveBatch();
        sender.SendTo(new byte[] { 1, 2, 3 }, target);
        sender.SendTo(new byte[] { 4 }, target);
        if (LinuxUdp.ReceiveCoalesced(receiver, batch, 4) != 2 || batch.Take(8) != 2)
        {
            return false;
        }

        if (batch.Taken(0).Length != 3 || batch.Taken(1).Length != 1 || batch.Taken(0)[2] != 3 || batch.Taken(1)[0] != 4 || batch.HasPending)
        {
            return false;
        }

        Span<byte> address = stackalloc byte[16];
        if (batch.TakenRemoteAddress(1, address) != senderEndpoint.Port || !address[..(family == AddressFamily.InterNetworkV6 ? 16 : 4)].SequenceEqual(loopback.GetAddressBytes()))
        {
            return false;
        }

        if (!segment)
        {
            return true;
        }

        return ProbeGroSegment(sender, receiver, target, batch);
    }

    private static bool ProbeGroSegment(Socket sender, Socket receiver, IPEndPoint target, LinuxUdp.ReceiveBatch batch)
    {
        ReadOnlyMemory<byte>[] run = [new byte[] { 10, 11, 12, 13 }, new byte[] { 20, 21, 22, 23 }, new byte[] { 30, 31 }];
        if (!LinuxUdp.Send(sender, run, target, true, out int sent, out _) || sent != 3)
        {
            return false;
        }

        if (LinuxUdp.ReceiveCoalesced(receiver, batch, 4) < 1 || batch.Take(8) != 3 || batch.HasPending)
        {
            return false;
        }

        for (int i = 0; i < run.Length; i++)
        {
            if (!batch.Taken(i).SequenceEqual(run[i].Span))
            {
                return false;
            }
        }

        return true;
    }

    // Two senders, so a call that filled one address for every message would show here.
    private static bool ProbeReceive(Socket left, Socket right, AddressFamily family)
    {
        IPAddress loopback = family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Loopback : IPAddress.Loopback;
        using var other = new Socket(family, SocketType.Dgram, ProtocolType.Udp);
        other.Bind(new IPEndPoint(loopback, 0));
        var target = (IPEndPoint)right.LocalEndPoint!;
        left.SendTo(new byte[] { 1, 2, 3 }, target);
        other.SendTo(new byte[] { 4 }, target);
        var batch = new LinuxUdp.ReceiveBatch();

        // Loopback delivery finishes inside SendTo, so both datagrams are queued by now.
        int got = LinuxUdp.Receive(right, batch, 2);
        return got == 2
            && batch.Datagram(0).Length == 3
            && batch.Datagram(1).Length == 1
            && batch.Datagram(0)[0] == 1
            && batch.Datagram(1)[0] == 4
            && batch.Remote(0).Equals(left.LocalEndPoint!)
            && batch.Remote(1).Equals(other.LocalEndPoint!);
    }

    private static void Probe()
    {
        if (_probed || !OperatingSystem.IsLinux())
        {
            _probed = true;
            return;
        }

        lock (Gate)
        {
            if (_probed)
            {
                return;
            }

            _probed = true;
            ProbeFamily(AddressFamily.InterNetwork, out _send, out _segment, out _receive, out _gro);
            ProbeFamily(AddressFamily.InterNetworkV6, out _send6, out _segment6, out _receive6, out _gro6);
        }
    }

    // One family's round trip: a two-message batch send and read, two senders so a shared address shows, a segmented send, and the coalescing read.
    private static void ProbeFamily(AddressFamily family, out bool send, out bool segment, out bool receive, out bool gro)
    {
        send = false;
        segment = false;
        receive = false;
        gro = false;
        IPAddress loopback = family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Loopback : IPAddress.Loopback;
        try
        {
            using var left = new Socket(family, SocketType.Dgram, ProtocolType.Udp);
            using var right = new Socket(family, SocketType.Dgram, ProtocolType.Udp);
            left.Bind(new IPEndPoint(loopback, 0));
            right.Bind(new IPEndPoint(loopback, 0));
            var first = new byte[] { 1, 2 };
            var second = new byte[] { 3, 4 };
            ReadOnlyMemory<byte>[] messages = [first, second];
            if (!LinuxUdp.Send(left, messages, (IPEndPoint)right.LocalEndPoint!, false, out int sent, out _) || sent != 2)
            {
                return;
            }

            var buffer = new byte[64];
            var counts = new int[2];
            int slice = buffer.Length / counts.Length;
            if (LinuxUdp.Receive(right, buffer, counts) != 2 || counts[0] != 2 || counts[1] != 2 || buffer[0] != 1 || buffer[1] != 2 || buffer[slice] != 3 || buffer[slice + 1] != 4)
            {
                return;
            }

            send = true;
            receive = ProbeReceive(left, right, family);
            var same = new byte[] { 5, 6 };
            ReadOnlyMemory<byte>[] pair = [same, same];
            if (!LinuxUdp.Send(left, pair, (IPEndPoint)right.LocalEndPoint!, true, out int segmented, out _) || segmented != 2)
            {
                return;
            }

            Array.Clear(buffer);
            Array.Clear(counts);
            if (LinuxUdp.Receive(right, buffer, counts) == 2 && counts[0] == 2 && counts[1] == 2 && buffer[0] == 5 && buffer[slice] == 5)
            {
                segment = true;
            }

            gro = receive && ProbeGro(family, segment);
        }
        catch (SocketException)
        {
            // This address family has no offload. The probe flags stay false.
        }
    }
}
