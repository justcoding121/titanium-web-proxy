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
    /// Linux follows <paramref name="mode"/>. <see cref="LinuxTransportMode.Auto"/> stays on epoll
    /// (or the socket stream when <c>TITANIUM_LINUX_EPOLL=0</c>). The <c>io_uring</c> reactor is opt-in:
    /// through <see cref="LinuxTransportMode.IoUring"/> or <c>TITANIUM_IO_URING=1</c>. A failed probe
    /// uses that same fallback. Windows gets a transport that finishes synchronous small sends on the
    /// calling thread, and every other operating system gets <see cref="NetworkStream"/>.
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
            return OperatingSystem.IsWindows()
                ? new WindowsSyncSendStream(socket, ownsSocket)
                : new NetworkStream(socket, ownsSocket);
        }

        return CreateOnLinux(socket, ownsSocket, mode, ioUringShards, ioUringBuffers);
    }

    /// <summary>
    /// Pure Auto decision. <paramref name="ioUringDisabled"/> is <c>TITANIUM_IO_URING=0</c> and
    /// <paramref name="ioUringRequested"/> is <c>TITANIUM_IO_URING=1</c>. Auto never derives
    /// <c>io_uring</c> from the machine size: the reactor used to be selected above four processors, so an
    /// eight-core customer box silently ran it, and a bulk download could park a read with no error and no
    /// timer. An automatic default that can hang violates the shipping-defaults rule no matter what it wins
    /// on average throughput, so the reactor now needs an explicit ask. QUIC UDP does not use this method,
    /// and explicit modes do not call it.
    /// </summary>
    internal static LinuxTransportMode SelectAuto(
        bool ioUringDisabled, bool ioUringRequested, bool probeReady, bool reactorStarted, bool epollEnabled)
    {
        if (!ioUringDisabled && ioUringRequested && probeReady && reactorStarted)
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
    /// True when this socket should bring the io_uring reactor up. Auto starts it only for an explicit
    /// <c>TITANIUM_IO_URING=1</c> request (<paramref name="ioUringRequested" />) and never from the
    /// processor count. An explicit epoll or socket-stream mode never starts it. Explicit io_uring starts
    /// only after the probe succeeds.
    /// </summary>
    internal static bool ShouldStartIoUring(
        LinuxTransportMode mode, bool ioUringDisabled, bool ioUringRequested, bool probeReady)
    {
        if (mode is LinuxTransportMode.Epoll or LinuxTransportMode.NetworkStream)
        {
            return false;
        }

        if (mode == LinuxTransportMode.IoUring)
        {
            return probeReady;
        }

        return !ioUringDisabled && ioUringRequested && probeReady;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Stream CreateOnLinux(Socket socket, bool ownsSocket, LinuxTransportMode mode, int shards, int buffers)
    {
        bool disabled = LinuxIoUringProbe.IsEnvDisabled();
        // Probing opens a ring, so an Auto socket that will stay on epoll must not pay for it.
        bool requested = mode == LinuxTransportMode.IoUring || LinuxIoUringProbe.IsEnvRequested();
        bool probe = !disabled && requested && LinuxIoUringProbe.TryProbeTcp();
        bool start = ShouldStartIoUring(mode, disabled, requested, probe);
        bool reactorStarted = start && LinuxIoUringEngine.EnsureStarted(shards, buffers);
        return OpenLinux(socket, ownsSocket, mode, shards, buffers, disabled, requested, probe, reactorStarted, LinuxEpollEngine.IsEnabled);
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
        bool ioUringRequested,
        bool probeReady,
        bool reactorStarted,
        bool epollEnabled)
    {
        if (mode == LinuxTransportMode.Auto)
        {
            mode = SelectAuto(ioUringDisabled, ioUringRequested, probeReady, reactorStarted, epollEnabled);
        }
        else if (mode == LinuxTransportMode.IoUring && !reactorStarted)
        {
            mode = epollEnabled ? LinuxTransportMode.Epoll : LinuxTransportMode.NetworkStream;
        }

        return mode switch
        {
            LinuxTransportMode.NetworkStream => new NetworkStream(socket, ownsSocket),
            LinuxTransportMode.IoUring => new LinuxIoUringStream(socket, ownsSocket, shards, buffers),
            _ => new LinuxEpollStream(socket, ownsSocket),
        };
    }
}
