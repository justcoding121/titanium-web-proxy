using System;
using System.IO;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Titanium.Quic.UdpOffload;

namespace Titanium.Web.Proxy.Network.Tcp;

/// <summary>Picks the TCP byte stream for one connected socket.</summary>
internal static class TcpTransportFactory
{
    /// <summary>
    /// Linux follows <paramref name="mode"/>. <see cref="LinuxTransportMode.Auto"/> probes
    /// <c>io_uring</c> unless <c>TITANIUM_IO_URING=0</c>, then epoll, then the socket stream when
    /// <c>TITANIUM_LINUX_EPOLL=0</c>. A failed probe uses that same fallback.
    /// Every other operating system gets <see cref="NetworkStream"/>.
    /// </summary>
    internal static Stream CreateTcpTransport(
        Socket socket,
        bool ownsSocket,
        LinuxTransportMode mode = LinuxTransportMode.Auto,
        int ioUringShards = 0,
        int ioUringBuffers = 0,
        int preferredEpollShard = -1)
    {
        ArgumentNullException.ThrowIfNull(socket);
        if (!OperatingSystem.IsLinux())
        {
            return new NetworkStream(socket, ownsSocket);
        }

        return CreateOnLinux(socket, ownsSocket, mode, ioUringShards, ioUringBuffers, preferredEpollShard);
    }

    /// <summary>
    /// Pure Auto decision. <paramref name="ioUringDisabled"/> is <c>TITANIUM_IO_URING=0</c>.
    /// On four or fewer processors epoll wins; larger machines use io_uring when the reactor is up.
    /// QUIC UDP does not use this method. Explicit modes do not call this method.
    /// </summary>
    internal static LinuxTransportMode SelectAuto(
        bool ioUringDisabled, bool probeReady, bool reactorStarted, bool epollEnabled, int processorCount)
    {
        if (processorCount <= 4)
        {
            return epollEnabled ? LinuxTransportMode.Epoll : LinuxTransportMode.NetworkStream;
        }

        if (!ioUringDisabled && probeReady && reactorStarted)
        {
            return LinuxTransportMode.IoUring;
        }

        if (epollEnabled)
        {
            return LinuxTransportMode.Epoll;
        }

        return LinuxTransportMode.NetworkStream;
    }

    /// <summary>
    /// True when this socket should bring the io_uring reactor up. Auto on four or fewer
    /// processors resolves to epoll (or the socket stream) and must not start the reactor.
    /// An explicit epoll or socket-stream mode never starts it. Explicit io_uring starts
    /// only after the probe succeeds.
    /// </summary>
    internal static bool ShouldStartIoUring(
        LinuxTransportMode mode, int processorCount, bool ioUringDisabled, bool probeReady)
    {
        if (mode is LinuxTransportMode.Epoll or LinuxTransportMode.NetworkStream)
            return false;

        if (mode == LinuxTransportMode.IoUring)
            return probeReady;

        if (processorCount <= 4)
            return false;

        return !ioUringDisabled && probeReady;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Stream CreateOnLinux(Socket socket, bool ownsSocket, LinuxTransportMode mode, int shards, int buffers, int preferredEpollShard)
    {
        bool disabled = LinuxIoUringProbe.IsEnvDisabled();
        bool probe = !disabled && LinuxIoUringProbe.TryProbeTcp();
        bool start = ShouldStartIoUring(mode, Environment.ProcessorCount, disabled, probe);
        bool reactorStarted = start && LinuxIoUringEngine.EnsureStarted(shards, buffers);
        return OpenLinux(socket, ownsSocket, mode, shards, buffers, disabled, probe, reactorStarted, LinuxEpollEngine.IsEnabled, preferredEpollShard);
    }

    /// <summary>
    /// Applies a transport choice. <paramref name="reactorStarted"/> is the io_uring reactor probe.
    /// Explicit epoll stays on the epoll stream. A failed io_uring arm uses epoll when that reactor is enabled.
    /// </summary>
    internal static Stream OpenLinux(
        Socket socket,
        bool ownsSocket,
        LinuxTransportMode mode,
        int shards,
        int buffers,
        bool ioUringDisabled,
        bool probeReady,
        bool reactorStarted,
        bool epollEnabled,
        int preferredEpollShard = -1)
    {
        if (mode == LinuxTransportMode.Auto)
        {
            mode = SelectAuto(ioUringDisabled, probeReady, reactorStarted, epollEnabled, Environment.ProcessorCount);
        }
        else if (mode == LinuxTransportMode.IoUring && !reactorStarted)
        {
            mode = epollEnabled ? LinuxTransportMode.Epoll : LinuxTransportMode.NetworkStream;
        }

        return mode switch
        {
            LinuxTransportMode.NetworkStream => new NetworkStream(socket, ownsSocket),
            LinuxTransportMode.IoUring => new LinuxIoUringStream(socket, ownsSocket, shards, buffers),
            _ => new LinuxEpollStream(socket, ownsSocket, preferredEpollShard),
        };
    }
}
