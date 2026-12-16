using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic.UdpOffload;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
[DoNotParallelize]
public sealed class LinuxTransportModeTests
{
    [TestMethod]
    public void Defaults_AreAutoAndTheDocumentedCounts()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        Assert.AreEqual(LinuxTransportMode.Auto, proxy.LinuxTransport);
        Assert.AreEqual(4, proxy.IoUringShards);
        Assert.AreEqual(256, proxy.IoUringBuffers);
    }

    [TestMethod]
    public void Counts_RejectValuesOutsideTheRange()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => proxy.IoUringShards = 0);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => proxy.IoUringShards = 17);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => proxy.IoUringBuffers = 7);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => proxy.IoUringBuffers = 4097);
        Assert.AreEqual(4, proxy.IoUringShards);
        Assert.AreEqual(256, proxy.IoUringBuffers);
    }

    [TestMethod]
    public void UnsetCountsFollowTheEnvironmentAndAnAssignmentWins()
    {
        string? shards = Environment.GetEnvironmentVariable("TITANIUM_IO_URING_SHARDS");
        string? buffers = Environment.GetEnvironmentVariable("TITANIUM_IO_URING_BUFFERS");
        try
        {
            Environment.SetEnvironmentVariable("TITANIUM_IO_URING_SHARDS", "8");
            Environment.SetEnvironmentVariable("TITANIUM_IO_URING_BUFFERS", "512");
            using var inherited = new ProxyServer(userTrustRootCertificate: false);
            Assert.AreEqual(4, inherited.IoUringShards);
            Assert.AreEqual(256, inherited.IoUringBuffers);
            Assert.AreEqual(8, inherited.EffectiveIoUringShards());
            Assert.AreEqual(512, inherited.EffectiveIoUringBuffers());

            Environment.SetEnvironmentVariable("TITANIUM_IO_URING_SHARDS", "100");
            Environment.SetEnvironmentVariable("TITANIUM_IO_URING_BUFFERS", "2");
            using var ignored = new ProxyServer(userTrustRootCertificate: false);
            Assert.AreEqual(4, ignored.EffectiveIoUringShards());
            Assert.AreEqual(256, ignored.EffectiveIoUringBuffers());

            using var assigned = new ProxyServer(userTrustRootCertificate: false);
            assigned.IoUringShards = 4;
            assigned.IoUringBuffers = 64;
            Environment.SetEnvironmentVariable("TITANIUM_IO_URING_SHARDS", "8");
            Environment.SetEnvironmentVariable("TITANIUM_IO_URING_BUFFERS", "512");
            Assert.AreEqual(4, assigned.EffectiveIoUringShards());
            Assert.AreEqual(64, assigned.EffectiveIoUringBuffers());
        }
        finally
        {
            Environment.SetEnvironmentVariable("TITANIUM_IO_URING_SHARDS", shards);
            Environment.SetEnvironmentVariable("TITANIUM_IO_URING_BUFFERS", buffers);
        }
    }

    [TestMethod]
    public async Task ADifferentValueAfterStartThrowsAndTheSameValueDoesNot()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        proxy.AddEndPoint(new ExplicitProxyEndPoint(IPAddress.Loopback, 0, false));
        proxy.Start(changeSystemProxySettings: false);
        try
        {
            proxy.LinuxTransport = LinuxTransportMode.Auto;
            proxy.IoUringShards = 4;
            proxy.IoUringBuffers = 256;
            Assert.ThrowsExactly<InvalidOperationException>(() => proxy.LinuxTransport = LinuxTransportMode.Epoll);
            Assert.ThrowsExactly<InvalidOperationException>(() => proxy.IoUringShards = 2);
            Assert.ThrowsExactly<InvalidOperationException>(() => proxy.IoUringBuffers = 32);
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => proxy.IoUringShards = 0);
            Assert.AreEqual(LinuxTransportMode.Auto, proxy.LinuxTransport);
            Assert.AreEqual(4, proxy.IoUringShards);
            Assert.AreEqual(256, proxy.IoUringBuffers);
        }
        finally
        {
            await proxy.StopAsync();
        }

        proxy.LinuxTransport = LinuxTransportMode.NetworkStream;
        proxy.IoUringShards = 2;
        proxy.IoUringBuffers = 32;
        Assert.AreEqual(LinuxTransportMode.NetworkStream, proxy.LinuxTransport);
        Assert.AreEqual(2, proxy.IoUringShards);
        Assert.AreEqual(32, proxy.IoUringBuffers);
    }

    [TestMethod]
    public void SelectAuto_NeverDerivesIoUringFromTheMachineSize()
    {
        // Regression: Auto used to return IoUring above four processors, so an eight-core customer box ran
        // the reactor without asking. A bulk download then parked a read with no error and no timer.
        foreach (int cores in new[] { 5, 8, 12, 64 })
        {
            Assert.AreEqual(
                LinuxTransportMode.Epoll,
                TcpTransportFactory.SelectAuto(ioUringDisabled: false, ioUringRequested: false, probeReady: true, reactorStarted: true, epollEnabled: true),
                "cores " + cores);
        }

        Assert.AreEqual(
            LinuxTransportMode.NetworkStream,
            TcpTransportFactory.SelectAuto(ioUringDisabled: false, ioUringRequested: false, probeReady: true, reactorStarted: true, epollEnabled: false));

        Assert.AreEqual(
            LinuxTransportMode.IoUring,
            TcpTransportFactory.SelectAuto(ioUringDisabled: false, ioUringRequested: true, probeReady: true, reactorStarted: true, epollEnabled: true));
        Assert.AreEqual(
            LinuxTransportMode.Epoll,
            TcpTransportFactory.SelectAuto(ioUringDisabled: false, ioUringRequested: true, probeReady: true, reactorStarted: false, epollEnabled: true));
        Assert.AreEqual(
            LinuxTransportMode.Epoll,
            TcpTransportFactory.SelectAuto(ioUringDisabled: true, ioUringRequested: true, probeReady: true, reactorStarted: true, epollEnabled: true));
        Assert.AreEqual(
            LinuxTransportMode.NetworkStream,
            TcpTransportFactory.SelectAuto(ioUringDisabled: true, ioUringRequested: false, probeReady: false, reactorStarted: false, epollEnabled: false));
        Assert.AreEqual(
            LinuxTransportMode.NetworkStream,
            TcpTransportFactory.SelectAuto(ioUringDisabled: false, ioUringRequested: false, probeReady: false, reactorStarted: false, epollEnabled: false));
    }

    [TestMethod]
    public void ShouldStartIoUring_SkipsTheReactorWhenAutoResolvesToEpoll()
    {
        // Auto never derives the reactor from anything but an explicit request.
        Assert.IsFalse(TcpTransportFactory.ShouldStartIoUring(LinuxTransportMode.Auto, false, false, true));
        Assert.IsFalse(TcpTransportFactory.ShouldStartIoUring(LinuxTransportMode.Auto, false, false, false));
        Assert.IsTrue(TcpTransportFactory.ShouldStartIoUring(LinuxTransportMode.Auto, false, true, true));
        Assert.IsFalse(TcpTransportFactory.ShouldStartIoUring(LinuxTransportMode.Auto, true, true, true));
        Assert.IsFalse(TcpTransportFactory.ShouldStartIoUring(LinuxTransportMode.Auto, false, true, false));
        Assert.IsFalse(TcpTransportFactory.ShouldStartIoUring(LinuxTransportMode.Epoll, false, true, true));
        Assert.IsFalse(TcpTransportFactory.ShouldStartIoUring(LinuxTransportMode.NetworkStream, false, true, true));
        Assert.IsTrue(TcpTransportFactory.ShouldStartIoUring(LinuxTransportMode.IoUring, false, false, true));
        Assert.IsFalse(TcpTransportFactory.ShouldStartIoUring(LinuxTransportMode.IoUring, false, true, false));
    }

    [TestMethod]
    public void ExplicitIoUring_StillStartsTheReactorOnASmallMachine()
    {
        Assert.IsTrue(TcpTransportFactory.ShouldStartIoUring(LinuxTransportMode.IoUring, false, false, true));
        Assert.AreEqual(
            LinuxTransportMode.IoUring,
            TcpTransportFactory.SelectAuto(ioUringDisabled: false, ioUringRequested: true, probeReady: true, reactorStarted: true, epollEnabled: true));
    }

    [TestMethod]
    public void OpenLinux_BuildsTheSelectedStreamAndFallsBackWhenTheReactorIsDown()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect(listener.LocalEndPoint!);
        using Socket socket = listener.Accept();
        using Stream autoOff = TcpTransportFactory.OpenLinux(socket, false, LinuxTransportMode.Auto, 0, 0, true, false, false, false, false);
        Assert.IsInstanceOfType<NetworkStream>(autoOff);
        using Stream epoll = TcpTransportFactory.OpenLinux(socket, false, LinuxTransportMode.Auto, 0, 0, false, false, false, false, true);
        Assert.IsInstanceOfType<LinuxEpollStream>(epoll);
        using Stream autoRequested = TcpTransportFactory.OpenLinux(socket, false, LinuxTransportMode.Auto, 4, 256, false, true, true, true, true);
        Assert.IsInstanceOfType<LinuxIoUringStream>(autoRequested);
        using Stream ring = TcpTransportFactory.OpenLinux(socket, false, LinuxTransportMode.IoUring, 4, 256, false, false, true, true, true);
        Assert.IsInstanceOfType<LinuxIoUringStream>(ring);
        using Stream fellBack = TcpTransportFactory.OpenLinux(socket, false, LinuxTransportMode.IoUring, 0, 0, false, false, false, false, true);
        Assert.IsInstanceOfType<LinuxEpollStream>(fellBack);
        using Stream plain = TcpTransportFactory.OpenLinux(socket, false, LinuxTransportMode.Epoll, 0, 0, true, false, false, false, false);
        Assert.IsInstanceOfType<LinuxEpollStream>(plain);
    }

    [TestMethod]
    public void IoUringOptOut_IsDistinctFromARequest()
    {
        string? ioUring = Environment.GetEnvironmentVariable("TITANIUM_IO_URING");
        try
        {
            Environment.SetEnvironmentVariable("TITANIUM_IO_URING", "0");
            Assert.IsTrue(LinuxIoUringProbe.IsEnvDisabled());
            Assert.IsFalse(LinuxIoUringProbe.IsEnvRequested());
            Assert.IsFalse(LinuxIoUringProbe.TryProbeTcp());
            Environment.SetEnvironmentVariable("TITANIUM_IO_URING", null);
            Assert.IsFalse(LinuxIoUringProbe.IsEnvDisabled());
            if (!OperatingSystem.IsLinux())
            {
                Assert.IsFalse(LinuxIoUringProbe.TryProbeTcp());
            }

            Environment.SetEnvironmentVariable("TITANIUM_IO_URING", "1");
            Assert.IsFalse(LinuxIoUringProbe.IsEnvDisabled());
            Assert.AreEqual(OperatingSystem.IsLinux(), LinuxIoUringProbe.IsEnvRequested());
        }
        finally
        {
            Environment.SetEnvironmentVariable("TITANIUM_IO_URING", ioUring);
        }
    }

    [TestMethod]
    [Timeout(20000)]
    public void Auto_MissAndOptOutFallBackWithoutThrowing()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Kernel fallback is exercised on Linux.");
            return;
        }

        string? ioUring = Environment.GetEnvironmentVariable("TITANIUM_IO_URING");
        string? epoll = Environment.GetEnvironmentVariable("TITANIUM_LINUX_EPOLL");
        string? simulate = Environment.GetEnvironmentVariable("TITANIUM_IO_URING_SIMULATE");
        try
        {
            Environment.SetEnvironmentVariable("TITANIUM_IO_URING", null);
            Environment.SetEnvironmentVariable("TITANIUM_LINUX_EPOLL", null);
            foreach (int errno in new[] { 1, 38, 22, 12 })
            {
                Environment.SetEnvironmentVariable("TITANIUM_IO_URING_SIMULATE", errno.ToString(System.Globalization.CultureInfo.InvariantCulture));
                Assert.IsFalse(LinuxIoUringProbe.TryProbeTcp(), "errno " + errno);
                AssertStream(LinuxTransportMode.Auto, typeof(LinuxEpollStream));
                AssertStream(LinuxTransportMode.IoUring, typeof(LinuxEpollStream));
            }

            Environment.SetEnvironmentVariable("TITANIUM_LINUX_EPOLL", "0");
            foreach (int errno in new[] { 1, 38, 22, 12 })
            {
                Environment.SetEnvironmentVariable("TITANIUM_IO_URING_SIMULATE", errno.ToString(System.Globalization.CultureInfo.InvariantCulture));
                AssertStream(LinuxTransportMode.Auto, typeof(NetworkStream));
                AssertStream(LinuxTransportMode.IoUring, typeof(NetworkStream));
            }

            Environment.SetEnvironmentVariable("TITANIUM_IO_URING_SIMULATE", null);
            Environment.SetEnvironmentVariable("TITANIUM_IO_URING", "0");
            Environment.SetEnvironmentVariable("TITANIUM_LINUX_EPOLL", null);
            Assert.IsTrue(LinuxIoUringProbe.IsEnvDisabled());
            AssertStream(LinuxTransportMode.Auto, typeof(LinuxEpollStream));
            Environment.SetEnvironmentVariable("TITANIUM_LINUX_EPOLL", "0");
            AssertStream(LinuxTransportMode.Auto, typeof(NetworkStream));
        }
        finally
        {
            Environment.SetEnvironmentVariable("TITANIUM_IO_URING", ioUring);
            Environment.SetEnvironmentVariable("TITANIUM_LINUX_EPOLL", epoll);
            Environment.SetEnvironmentVariable("TITANIUM_IO_URING_SIMULATE", simulate);
        }
    }

    [TestMethod]
    public void QuicFollowsTheTransportMode()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        Assert.AreEqual(OperatingSystem.IsLinux() && LinuxIoUringProbe.IsEnvRequested(), proxy.ResolveQuicUseIoUring());
        proxy.LinuxTransport = LinuxTransportMode.IoUring;
        Assert.AreEqual(OperatingSystem.IsLinux(), proxy.ResolveQuicUseIoUring());
        proxy.LinuxTransport = LinuxTransportMode.Epoll;
        Assert.IsFalse(proxy.ResolveQuicUseIoUring());
        proxy.LinuxTransport = LinuxTransportMode.NetworkStream;
        Assert.IsFalse(proxy.ResolveQuicUseIoUring());
        proxy.LinuxTransport = LinuxTransportMode.Auto;
        Assert.AreEqual(OperatingSystem.IsLinux() && LinuxIoUringProbe.IsEnvRequested(), proxy.ResolveQuicUseIoUring());
    }

    [TestMethod]
    public void AutoUsesTheSocketStreamWhenEpollIsDisabled()
    {
        // Auto probes io_uring unless TITANIUM_IO_URING=0, then epoll, then the socket stream.
        // This test was written before Auto selected io_uring, so epoll opt-out alone was enough
        // to land on NetworkStream. A live reactor still wins. Both opt-outs are the socket stream.
        string? epoll = Environment.GetEnvironmentVariable("TITANIUM_LINUX_EPOLL");
        string? ioUring = Environment.GetEnvironmentVariable("TITANIUM_IO_URING");
        try
        {
            Environment.SetEnvironmentVariable("TITANIUM_IO_URING", null);
            Environment.SetEnvironmentVariable("TITANIUM_LINUX_EPOLL", "0");
            Assert.IsTrue(LinuxEpollEngine.IsEnvDisabled());
            Assert.IsFalse(LinuxEpollEngine.EnabledFor("0"));
            Assert.AreEqual(OperatingSystem.IsLinux(), LinuxEpollEngine.EnabledFor("1"));
            Assert.IsFalse(LinuxIoUringProbe.IsEnvDisabled());
            if (!OperatingSystem.IsLinux())
            {
                return;
            }

            bool disabled = LinuxIoUringProbe.IsEnvDisabled();
            bool requested = LinuxIoUringProbe.IsEnvRequested();
            bool probe = !disabled && requested && LinuxIoUringProbe.TryProbeTcp();
            bool started = probe && LinuxIoUringEngine.EnsureStarted(4, 256);
            LinuxTransportMode selected = TcpTransportFactory.SelectAuto(
            disabled, requested, probe, started, LinuxEpollEngine.IsEnabled);
            Type expected = selected switch
            {
                LinuxTransportMode.IoUring => typeof(LinuxIoUringStream),
                LinuxTransportMode.Epoll => typeof(LinuxEpollStream),
                _ => typeof(NetworkStream),
            };
            AssertStream(LinuxTransportMode.Auto, expected);

            Environment.SetEnvironmentVariable("TITANIUM_IO_URING", "0");
            Assert.IsTrue(LinuxIoUringProbe.IsEnvDisabled());
            AssertStream(LinuxTransportMode.Auto, typeof(NetworkStream));
        }
        finally
        {
            Environment.SetEnvironmentVariable("TITANIUM_LINUX_EPOLL", epoll);
            Environment.SetEnvironmentVariable("TITANIUM_IO_URING", ioUring);
        }
    }

    [TestMethod]
    [Timeout(20000)]
    public void EachProxySelectsItsOwnTransport()
    {
        if (!OperatingSystem.IsLinux())
        {
            using var windows = new ProxyServer(userTrustRootCertificate: false);
            windows.LinuxTransport = LinuxTransportMode.IoUring;
            AssertStream(windows.LinuxTransport, typeof(NetworkStream));
            Assert.IsFalse(windows.ResolveQuicUseIoUring());
            return;
        }

        string? simulate = Environment.GetEnvironmentVariable("TITANIUM_IO_URING_SIMULATE");
        try
        {
            Environment.SetEnvironmentVariable("TITANIUM_IO_URING_SIMULATE", null);
            AssertStream(LinuxTransportMode.NetworkStream, typeof(NetworkStream));
            AssertStream(LinuxTransportMode.Epoll, typeof(LinuxEpollStream));
            Assert.IsTrue(LinuxIoUringProbe.TryProbeTcp());
            AssertStream(LinuxTransportMode.IoUring, typeof(LinuxIoUringStream));
            AssertAuto();

            Environment.SetEnvironmentVariable("TITANIUM_IO_URING_SIMULATE", "1");
            Assert.IsFalse(LinuxIoUringProbe.TryProbeTcp());
            AssertStream(LinuxTransportMode.IoUring, typeof(LinuxEpollStream));
            Environment.SetEnvironmentVariable("TITANIUM_IO_URING_SIMULATE", "38");
            Assert.IsFalse(LinuxIoUringProbe.TryProbeUdp());
            AssertStream(LinuxTransportMode.IoUring, typeof(LinuxEpollStream));

            Environment.SetEnvironmentVariable("TITANIUM_IO_URING_SIMULATE", null);
            Assert.IsTrue(LinuxIoUringProbe.TryProbeTcp());
            AssertStream(LinuxTransportMode.IoUring, typeof(LinuxIoUringStream));
            AssertStream(LinuxTransportMode.Epoll, typeof(LinuxEpollStream));
            AssertStream(LinuxTransportMode.NetworkStream, typeof(NetworkStream));
        }
        finally
        {
            Environment.SetEnvironmentVariable("TITANIUM_IO_URING_SIMULATE", simulate);
        }
    }

    private static void AssertAuto()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        Assert.AreEqual(LinuxTransportMode.Auto, proxy.LinuxTransport);
        bool disabled = LinuxIoUringProbe.IsEnvDisabled();
        bool requested = LinuxIoUringProbe.IsEnvRequested();
        bool probe = !disabled && requested && LinuxIoUringProbe.TryProbeTcp();
        bool started = probe && LinuxIoUringEngine.EnsureStarted(proxy.EffectiveIoUringShards(), proxy.EffectiveIoUringBuffers());
        LinuxTransportMode selected = TcpTransportFactory.SelectAuto(
            disabled, requested, probe, started, LinuxEpollEngine.IsEnabled);
        Type expected = selected switch
        {
            LinuxTransportMode.IoUring => typeof(LinuxIoUringStream),
            LinuxTransportMode.Epoll => typeof(LinuxEpollStream),
            _ => typeof(NetworkStream),
        };
        AssertStream(proxy.LinuxTransport, expected);
    }

    private static void AssertStream(LinuxTransportMode mode, Type expected)
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        proxy.LinuxTransport = mode;
        (Socket client, Socket server) = Pair();
        using Stream left = TcpTransportFactory.CreateTcpTransport(
            client, ownsSocket: true, proxy.LinuxTransport, proxy.EffectiveIoUringShards(), proxy.EffectiveIoUringBuffers());
        using Stream right = TcpTransportFactory.CreateTcpTransport(
            server, ownsSocket: true, proxy.LinuxTransport, proxy.EffectiveIoUringShards(), proxy.EffectiveIoUringBuffers());
        Assert.IsInstanceOfType(left, expected);
        left.Write([7]);
        var buffer = new byte[1];
        Assert.AreEqual(1, right.Read(buffer));
        Assert.AreEqual(7, buffer[0]);
    }

    private static (Socket Client, Socket Server) Pair()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.NoDelay = true;
        client.Connect(listener.LocalEndPoint!);
        Socket server = listener.Accept();
        server.NoDelay = true;
        return (client, server);
    }
}
