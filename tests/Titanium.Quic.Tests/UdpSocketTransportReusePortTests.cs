using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic.UdpOffload;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class UdpSocketTransportReusePortTests
{
    [TestMethod]
    public void ClientTransportLeavesReusePortOffOnLinux()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("SO_REUSEPORT is Linux-only.");
            return;
        }

        using var transport = new UdpSocketTransport(new IPEndPoint(IPAddress.Loopback, 0));

        Assert.IsTrue(
            SocketOptionInterop.TryGetReusePort(transport.Socket, out int value, out int error),
            $"getsockopt(SO_REUSEPORT) failed with errno {error}.");
        Assert.AreEqual(0, value);
    }

    [TestMethod]
    public async Task ListenerShardSetsReusePortOnLinux()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("SO_REUSEPORT is Linux-only.");
            return;
        }

        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions()),
        });

        Socket socket = listener.FirstShardTransportForTest switch
        {
            UdpSocketTransport transport => transport.Socket,
            IoUringUdpTransport transport => transport.Socket,
            IUdpPacketTransport transport => throw new AssertFailedException($"Unexpected transport {transport.GetType().Name}."),
        };

        Assert.IsTrue(
            SocketOptionInterop.TryGetReusePort(socket, out int value, out int error),
            $"getsockopt(SO_REUSEPORT) failed with errno {error}.");
        Assert.AreEqual(1, value);
    }

    [TestMethod]
    [Timeout(60000)]
    public void ClientTransportsBoundToPortZeroGetDistinctPortsOnLinux()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("SO_REUSEPORT is Linux-only.");
            return;
        }

        const int Count = 2000;
        var transports = new List<UdpSocketTransport>(Count);
        try
        {
            var ports = new HashSet<int>(Count);
            for (int i = 0; i < Count; i++)
            {
                var transport = new UdpSocketTransport(new IPEndPoint(IPAddress.Loopback, 0));
                transports.Add(transport);
                int port = transport.LocalEndpoint.Port;
                Assert.IsTrue(ports.Add(port), $"Port {port} was handed out twice at index {i}.");
            }
        }
        finally
        {
            foreach (UdpSocketTransport transport in transports)
            {
                transport.Dispose();
            }
        }
    }
}
