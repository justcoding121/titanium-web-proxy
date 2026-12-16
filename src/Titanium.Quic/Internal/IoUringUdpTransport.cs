using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Quic.UdpOffload;

namespace Titanium.Quic;

/// <summary>Opens a UDP transport. <c>io_uring</c> is used when asked and the probe accepts the kernel.</summary>
internal static class UdpTransports
{
    internal static IUdpPacketTransport Open(IPEndPoint local, int receiveBufferBytes, bool useIoUring = false, int sendBufferBytes = 0)
    {
        if (OperatingSystem.IsLinux() && (useIoUring ? LinuxIoUringProbe.TryProbeUdp() : LinuxIoUringProbe.UdpReady))
        {
            IoUringUdpTransport? fast = IoUringUdpTransport.TryOpen(local, receiveBufferBytes, sendBufferBytes);
            if (fast != null)
            {
                return fast;
            }
        }

        return new UdpSocketTransport(local, receiveBufferBytes, sendBufferBytes);
    }
}

/// <summary>
/// UDP socket whose datagrams are received with multishot <c>IORING_OP_RECVMSG</c> and sent with one
/// <c>io_uring_enter</c> per batch. A failed attach never leaves this type in use.
/// </summary>
internal sealed class IoUringUdpTransport : IUdpPacketTransport, IBatchReceiveUdpTransport
{
    private const int IPv4Payload = 65507;

    private const int IPv6Payload = 65527;

    private const int LinuxReusePort = 15;

    private readonly Socket _socket;

    private readonly LinuxIoUringUdpPort _port;

    private readonly bool _ownsSocket;

    private IoUringUdpTransport(Socket socket, LinuxIoUringUdpPort port, bool ownsSocket)
    {
        _socket = socket;
        _port = port;
        _ownsSocket = ownsSocket;
        LocalEndpoint = (IPEndPoint)socket.LocalEndPoint!;
        MaximumDatagramSize = socket.AddressFamily == AddressFamily.InterNetworkV6 ? IPv6Payload : IPv4Payload;
    }

    public IPEndPoint LocalEndpoint { get; }

    public int MaximumDatagramSize { get; }

    public int ReceiveBufferBytes => _socket.ReceiveBufferSize;

    public int SendBufferBytes => _socket.SendBufferSize;

    public bool DatagramPending => _port.HasBuffered;

    public bool HasBufferedDatagrams => _port.HasBuffered;

    internal int WakePollsQueued => _port.WakePollsQueued;

    public int PathProbeLimit
    {
        get
        {
            if (!UdpOffloadBatch.IsEnabled)
            {
                return 0;
            }

            return _socket.AddressFamily == AddressFamily.InterNetworkV6 ? UdpSocketTransport.ProbeCeilingV6 : UdpSocketTransport.ProbeCeiling;
        }
    }

    internal static IoUringUdpTransport? TryOpen(IPEndPoint local, int receiveBufferBytes, int sendBufferBytes = 0)
    {
        Socket? socket = null;
        try
        {
            socket = new Socket(local.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                socket.SetSocketOption(SocketOptionLevel.Socket, (SocketOptionName)LinuxReusePort, 1);
            }
            catch (SocketException)
            {
                // SO_REUSEPORT is optional. The socket still binds.
            }

            if (receiveBufferBytes > 0)
            {
                try
                {
                    socket.ReceiveBufferSize = receiveBufferBytes;
                    socket.SendBufferSize = sendBufferBytes > 0 ? sendBufferBytes : receiveBufferBytes;
                }
                catch (SocketException)
                {
                    // The requested buffer is optional. The socket default remains.
                }
            }

            _ = QuicDatagramSocket.TryEnableDontFragment(socket);
            socket.Bind(local);
            LinuxIoUringUdpPort? port = LinuxIoUringUdpPort.TryStart(socket);
            if (port == null)
            {
                socket.Dispose();
                return null;
            }

            return new IoUringUdpTransport(socket, port, ownsSocket: true);
        }
        catch (SocketException)
        {
            socket?.Dispose();
            return null;
        }
        catch (ObjectDisposedException)
        {
            socket?.Dispose();
            return null;
        }
    }

    public ValueTask<int> SendAsync(ReadOnlyMemory<byte> datagram, IPEndPoint destination, CancellationToken cancellationToken)
    {
        return SendBatchAsync(new ReadOnlyMemory<ReadOnlyMemory<byte>>(new[] { datagram }), destination, cancellationToken);
    }

    public ValueTask<int> SendBatchAsync(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint destination, CancellationToken cancellationToken)
    {
        if (datagrams.Length == 0)
        {
            return new ValueTask<int>(0);
        }

        if (QuicPathCounters.Enabled)
        {
            QuicPathCounters.Send(datagrams.Length);
        }

        return _port.SendBatchAsync(datagrams, destination, cancellationToken);
    }

    public async ValueTask<UdpReceived> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        LinuxIoUringDatagram received = await _port.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
        IPEndPoint remote = received.Remote ?? new IPEndPoint(_socket.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
        return new UdpReceived(received.Count, remote);
    }

    public int ReceiveQueued(int limit)
    {
        return _port.ReceiveQueued(limit);
    }

    public void ReleaseQueued()
    {
        _port.ReleaseQueued();
    }

    public ReadOnlySpan<byte> QueuedDatagram(int index)
    {
        return _port.QueuedDatagram(index);
    }

    public IPEndPoint QueuedRemote(int index)
    {
        return _port.QueuedRemote(index);
    }

    public void Dispose()
    {
        _port.Dispose();
        if (!_ownsSocket)
        {
            return;
        }

        try
        {
            _socket.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // Dispose is idempotent when the socket is already closed.
        }
    }
}
