using System;
using System.IO;
using System.Net.Sockets;
using Titanium.Quic.UdpOffload;

namespace Titanium.Web.Proxy.Network.Tcp;

/// <summary>Picks the TCP byte stream for one connected socket.</summary>
internal static class TcpTransportFactory
{
    /// <summary>
    /// Linux follows <paramref name="mode"/>. <see cref="LinuxTransportMode.Auto"/> uses
    /// <c>io_uring</c> when <c>TITANIUM_IO_URING=1</c>, the socket stream when <c>TITANIUM_LINUX_EPOLL=0</c>,
    /// and epoll otherwise. A failed <c>io_uring</c> probe uses epoll, then the socket stream.
    /// Every other operating system gets <see cref="NetworkStream"/>.
    /// </summary>
    internal static Stream CreateTcpTransport(
        Socket socket,
        bool ownsSocket,
        LinuxTransportMode mode = LinuxTransportMode.Auto,
        int ioUringShards = 0,
        int ioUringBuffers = 0)
    {
        ArgumentNullException.ThrowIfNull(socket);
        if (!OperatingSystem.IsLinux())
        {
            return new NetworkStream(socket, ownsSocket);
        }

        LinuxTransportMode selected = mode == LinuxTransportMode.Auto ? ResolveAuto() : mode;
        return selected switch
        {
            LinuxTransportMode.NetworkStream => new NetworkStream(socket, ownsSocket),
            LinuxTransportMode.IoUring => CreateIoUring(socket, ownsSocket, ioUringShards, ioUringBuffers),
            _ => new LinuxEpollStream(socket, ownsSocket),
        };
    }

    private static LinuxTransportMode ResolveAuto()
    {
        if (LinuxIoUringProbe.IsEnvRequested())
        {
            return LinuxTransportMode.IoUring;
        }

        if (LinuxEpollEngine.IsEnvDisabled())
        {
            return LinuxTransportMode.NetworkStream;
        }

        return LinuxTransportMode.Epoll;
    }

    private static Stream CreateIoUring(Socket socket, bool ownsSocket, int shards, int buffers)
    {
        if (LinuxIoUringProbe.TryProbeTcp() && LinuxIoUringEngine.EnsureStarted(shards, buffers))
        {
            return new LinuxIoUringStream(socket, ownsSocket, shards, buffers);
        }

        return new LinuxEpollStream(socket, ownsSocket);
    }
}
