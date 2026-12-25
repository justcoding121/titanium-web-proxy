using System;
using System.Net;
using System.Net.Sockets;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic.UdpOffload;

namespace Titanium.Quic.Tests;

/// <summary>
/// Regression coverage for the Linux SO_REUSEPORT path. The managed
/// <c>SetSocketOption(SocketOptionLevel.Socket, (SocketOptionName)15, 1)</c> call throws <c>EOPNOTSUPP</c> on
/// .NET 10 Linux and was swallowed, so the option was never applied. The raw <c>setsockopt</c> helper must set it.
/// </summary>
[TestClass]
public sealed class SocketOptionInteropTests
{
    [TestMethod]
    public void ClientTransportLeavesReusePortOffOnLinux()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("SO_REUSEPORT raw setsockopt is Linux-only.");
            return;
        }

        using var transport = new UdpSocketTransport(new IPEndPoint(IPAddress.Loopback, 0));

        Assert.IsTrue(
            SocketOptionInterop.TryGetReusePort(transport.Socket, out int value, out int error),
            $"getsockopt(SO_REUSEPORT) failed with errno {error}.");
        Assert.AreEqual(0, value);
    }

    [TestMethod]
    public void HelperSetsReusePortOnLinux()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("SO_REUSEPORT raw setsockopt is Linux-only.");
            return;
        }

        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        SocketOptionInterop.SetReusePort(socket);

        Assert.IsTrue(
            SocketOptionInterop.TryGetReusePort(socket, out int value, out int error),
            $"getsockopt(SO_REUSEPORT) failed with errno {error}.");
        Assert.AreEqual(1, value);
    }
}
