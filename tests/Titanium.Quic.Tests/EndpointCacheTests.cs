using System;
using System.Net;
using System.Net.Sockets;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class EndpointCacheTests
{
    [TestMethod]
    public void SixtyFourPeersHitTheSameSlotsWithoutCorruption()
    {
        using var transport = new UdpSocketTransport();
        var first = new IPEndPoint[64];
        var address = new byte[16];
        address[0] = 0x20;
        address[15] = 7;
        for (var i = 0; i < first.Length; i++)
        {
            int port = 1000 + i;
            first[i] = transport.EndpointFor(address, port);
            Assert.AreEqual(port, first[i].Port);
            Assert.AreEqual(7, first[i].Address.GetAddressBytes()[15]);
        }

        for (var i = 0; i < first.Length; i++)
        {
            IPEndPoint again = transport.EndpointFor(address, 1000 + i);
            Assert.AreSame(first[i], again, "port " + (1000 + i));
            Assert.AreEqual(1000 + i, again.Port);
            Assert.AreEqual(7, again.Address.GetAddressBytes()[15]);
        }
    }

    [TestMethod]
    public void ACollidingSlotKeepsTheLatestPeerAndThePreviousEndpoint()
    {
        using var transport = new UdpSocketTransport();
        Span<byte> address = stackalloc byte[4];
        address[0] = 10;
        // port 1 and port 257 share a slot when the last address byte is 0.
        IPEndPoint first = transport.EndpointFor(address, 1);
        IPEndPoint second = transport.EndpointFor(address, 257);
        Assert.AreNotSame(first, second);
        Assert.AreEqual(1, first.Port);
        Assert.AreEqual(257, second.Port);
        Assert.AreSame(second, transport.EndpointFor(address, 257));
        IPEndPoint restored = transport.EndpointFor(address, 1);
        Assert.AreEqual(1, restored.Port);
        Assert.AreEqual(10, restored.Address.GetAddressBytes()[0]);
        Assert.AreNotSame(restored, second);
    }

    [TestMethod]
    public void Ipv4AndIpv6OfTheSamePortStayDistinct()
    {
        using var transport = new UdpSocketTransport();
        Span<byte> v4 = stackalloc byte[4];
        v4[0] = 192;
        v4[3] = 9;
        Span<byte> v6 = stackalloc byte[16];
        v6[15] = 8;
        IPEndPoint a = transport.EndpointFor(v4, 443);
        IPEndPoint b = transport.EndpointFor(v6, 444);
        Assert.AreEqual(AddressFamily.InterNetwork, a.AddressFamily);
        Assert.AreEqual(AddressFamily.InterNetworkV6, b.AddressFamily);
        Assert.AreSame(a, transport.EndpointFor(v4, 443));
        Assert.AreSame(b, transport.EndpointFor(v6, 444));
    }

    [TestMethod]
    public void OtherAddressLengthsAreNotCached()
    {
        using var transport = new UdpSocketTransport();
        byte[] address = [1, 2, 3, 4, 5, 6];
        Assert.ThrowsException<ArgumentException>(() => transport.EndpointFor(address, 9));
    }
}
