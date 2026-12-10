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
        string? epoll = Environment.GetEnvironmentVariable("TITANIUM_LINUX_EPOLL");
        string? ioUring = Environment.GetEnvironmentVariable("TITANIUM_IO_URING");
        try
        {
            Environment.SetEnvironmentVariable("TITANIUM_IO_URING", null);
            Environment.SetEnvironmentVariable("TITANIUM_LINUX_EPOLL", "0");
            Assert.IsTrue(LinuxEpollEngine.IsEnvDisabled());
            Assert.IsFalse(LinuxEpollEngine.EnabledFor("0"));
            Assert.AreEqual(OperatingSystem.IsLinux(), LinuxEpollEngine.EnabledFor("1"));
            if (!OperatingSystem.IsLinux())
            {
                return;
            }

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
        Type expected = LinuxIoUringProbe.IsEnvRequested()
            ? typeof(LinuxIoUringStream)
            : LinuxEpollEngine.IsEnvDisabled() ? typeof(NetworkStream) : typeof(LinuxEpollStream);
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
