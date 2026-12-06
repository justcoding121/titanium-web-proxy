using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace Titanium.Quic.UdpOffload;

/// <summary>Batch send and receive. The portable socket path remains when this is off.</summary>
internal static class UdpOffloadBatch
{
    private static readonly object Gate = new();

    private static bool _probed;

    private static bool _send;

    private static bool _segment;

    private static bool _receive;

    private static bool _gro;

    internal static bool IsEnabled
    {
        get
        {
            if (string.Equals(Environment.GetEnvironmentVariable("TITANIUM_UDP_OFFLOAD"), "0", StringComparison.Ordinal))
            {
                return false;
            }

            Probe();
            return _send;
        }
    }

    private static int _windowsState;

    /// <summary>
    /// True on Windows when the offload is not switched off and a probe saw one large send arrive as the datagrams it was cut into. The socket then takes
    /// <c>UDP_SEND_MSG_SIZE</c> and a synchronous non-blocking send. Always false elsewhere.
    /// </summary>
    internal static bool WindowsSendEnabled
    {
        get
        {
            if (!OperatingSystem.IsWindows() || string.Equals(Environment.GetEnvironmentVariable("TITANIUM_UDP_OFFLOAD"), "0", StringComparison.Ordinal))
            {
                return false;
            }

            int state = Volatile.Read(ref _windowsState);
            if (state == 0)
            {
                state = WindowsUdp.Probe() ? 1 : 2;
                Volatile.Write(ref _windowsState, state);
            }

            return state == 1;
        }
    }

    private static int _macState;

    /// <summary>
    /// True on macOS when <c>TITANIUM_UDP_OFFLOAD</c> is not <c>0</c> and a probe saw an ordinary socket with the don't-fragment flag on carry a datagram of
    /// <paramref name="probeBytes"/> bytes across loopback unchanged. This enables the path-MTU search only: macOS has no batch read, no segmented send and
    /// no coalescing read in this library, and this does not turn any of them on. The switch has no other meaning on macOS (<see cref="IsEnabled"/> is
    /// always false there), so here it only gates the search. Always false elsewhere.
    /// </summary>
    internal static bool MacOsPathSearchEnabled(int probeBytes)
    {
        if (!OperatingSystem.IsMacOS() || string.Equals(Environment.GetEnvironmentVariable("TITANIUM_UDP_OFFLOAD"), "0", StringComparison.Ordinal))
        {
            return false;
        }

        int state = Volatile.Read(ref _macState);
        if (state == 0)
        {
            state = ProbeMacOsDatagram(probeBytes) ? 1 : 2;
            Volatile.Write(ref _macState, state);
        }

        return state == 1;
    }

    // One datagram of the probe size over a fresh loopback pair with don't-fragment on. The flag must read back as set, so a probe that is too large for a
    // path is refused by the kernel (EMSGSIZE) and not cut into fragments that would arrive and make the size look usable.
    private static bool ProbeMacOsDatagram(int probeBytes)
    {
        try
        {
            using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            using var receiver = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            sender.DontFragment = true;
            if (!sender.DontFragment)
            {
                return false;
            }

            sender.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            receiver.Bind(new IPEndPoint(IPAddress.Loopback, 0));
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

    internal static bool SegmentSupported
    {
        get
        {
            if (!IsEnabled)
            {
                return false;
            }

            return _segment;
        }
    }

    internal static bool TrySend(Socket socket, ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint destination, out int datagramsSent, out int bytes)
    {
        datagramsSent = 0;
        bytes = 0;
        if (!IsEnabled || !OperatingSystem.IsLinux())
        {
            return false;
        }

        return LinuxUdp.Send(socket, datagrams, destination, SegmentSupported, out datagramsSent, out bytes);
    }

    internal static int TryReceive(Socket socket, Span<byte> buffer, Span<int> counts)
    {
        if (!IsEnabled || !OperatingSystem.IsLinux())
        {
            return 0;
        }

        return LinuxUdp.Receive(socket, buffer, counts);
    }

    /// <summary>True when the batch read is available: Linux, the offload is not switched off, and the probe accepted it.</summary>
    internal static bool ReceiveEnabled => IsEnabled && _receive && OperatingSystem.IsLinux();

    /// <summary>
    /// Takes the storage for <see cref="TryReceive(Socket, LinuxUdp.ReceiveBatch, int)"/> from a process-wide pool. The caller owns it until
    /// <see cref="ReturnReceiveBatch"/>. The storage is large (2 MiB, pinned), so it is built once and shared instead of once per socket.
    /// </summary>
    internal static LinuxUdp.ReceiveBatch RentReceiveBatch()
    {
        for (int i = 0; i < Pool.Length; i++)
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

    // A fixed set of slots, not a ConcurrentStack, because a stack allocates a node for every push and a batch goes back after each read.
    private static readonly LinuxUdp.ReceiveBatch?[] Pool = new LinuxUdp.ReceiveBatch?[32];

    /// <summary>Stores the datagrams the socket already holds, up to <paramref name="limit"/>. Each keeps its own source address. Returns 0 when none are queued.</summary>
    internal static int TryReceive(Socket socket, LinuxUdp.ReceiveBatch batch, int limit)
    {
        return OperatingSystem.IsLinux() ? LinuxUdp.Receive(socket, batch, limit) : 0;
    }

    /// <summary>True when the kernel takes <c>UDP_GRO</c> and the probe saw a coalescing read cut its datagrams correctly.</summary>
    internal static bool GroSupported => IsEnabled && _gro && OperatingSystem.IsLinux();

    /// <summary>
    /// Turns on <c>UDP_GRO</c> for an IPv4 socket whose every read goes through <see cref="TryReceiveCoalesced"/>. A read that does not know about the
    /// segment-size control message sees a run of datagrams as one. Returns false, and leaves the socket alone, when the probe has not accepted it.
    /// </summary>
    internal static bool TryEnableGro(Socket socket)
    {
        return GroSupported && socket.AddressFamily == AddressFamily.InterNetwork && LinuxUdp.TryEnableGro(socket);
    }

    /// <summary>Stores up to <paramref name="limit"/> queued messages of a socket that has <c>UDP_GRO</c> on. Cut them with <see cref="LinuxUdp.ReceiveBatch.Take"/>.</summary>
    internal static int TryReceiveCoalesced(Socket socket, LinuxUdp.ReceiveBatch batch, int limit)
    {
        return OperatingSystem.IsLinux() ? LinuxUdp.ReceiveCoalesced(socket, batch, limit) : 0;
    }

    // A fresh pair, so the sockets that carry traffic never see the option unless a caller asks for it. Plain sends of unequal sizes and, where the
    // segmented send works, a run of equal ones: either way the read must hand back the datagrams that were sent, whether the kernel merged them or not.
    private static bool ProbeGro()
    {
        using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        using var receiver = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        sender.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        receiver.Bind(new IPEndPoint(IPAddress.Loopback, 0));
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

        Span<byte> address = stackalloc byte[4];
        if (batch.TakenRemoteAddress(1, address) != senderEndpoint.Port || !address.SequenceEqual(IPAddress.Loopback.GetAddressBytes()))
        {
            return false;
        }

        if (!_segment)
        {
            return true;
        }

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
    private static bool ProbeReceive(Socket left, Socket right)
    {
        using var other = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        other.Bind(new IPEndPoint(IPAddress.Loopback, 0));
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
            && batch.Remote(0).Equals(left.LocalEndPoint)
            && batch.Remote(1).Equals(other.LocalEndPoint);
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
            try
            {
                using var left = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                using var right = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                left.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                right.Bind(new IPEndPoint(IPAddress.Loopback, 0));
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

                _send = true;
                _receive = ProbeReceive(left, right);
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
                    _segment = true;
                }

                _gro = _receive && ProbeGro();
            }
            catch (SocketException)
            {
            }
        }
    }
}
