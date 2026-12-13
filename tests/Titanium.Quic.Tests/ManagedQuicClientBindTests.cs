using System.Net;
using System.Net.Sockets;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

/// <summary>
/// The client bind address a connect picks when the caller did not give one. The socket family
/// follows the remote address family, and a loopback peer only answers on the loopback interface,
/// so loopback stays on loopback and anything else binds the family's wildcard address.
/// </summary>
[TestClass]
public sealed class ManagedQuicClientBindTests
{
    [TestMethod]
    public void AnExplicitLocalEndpointIsUsedAsGiven()
    {
        var explicitBind = new IPEndPoint(IPAddress.Parse("192.0.2.10"), 51234);
        IPEndPoint local = ManagedQuicConnection.ClientLocalEndpoint(
            new ManagedQuicClientConnectionOptions { LocalEndPoint = explicitBind },
            new IPEndPoint(IPAddress.Parse("1.1.1.1"), 443));
        Assert.AreEqual(explicitBind, local);

        // The override wins even when its family differs from the remote, because the caller asked for it.
        var ipv6Bind = new IPEndPoint(IPAddress.IPv6Loopback, 0);
        Assert.AreEqual(ipv6Bind, ManagedQuicConnection.ClientLocalEndpoint(
            new ManagedQuicClientConnectionOptions { LocalEndPoint = ipv6Bind },
            new IPEndPoint(IPAddress.Parse("1.1.1.1"), 443)));

        // A non-zero port is preserved too, so a caller can pin one.
        var pinned = new IPEndPoint(IPAddress.Any, 40000);
        Assert.AreEqual(pinned, ManagedQuicConnection.ClientLocalEndpoint(
            new ManagedQuicClientConnectionOptions { LocalEndPoint = pinned },
            new IPEndPoint(IPAddress.Parse("2606:4700:4700::1111"), 443)));
    }

    [TestMethod]
    public void Ipv4LoopbackRemotesBindIpv4Loopback()
    {
        // 127.0.0.2 is loopback as well, and must not become a wildcard bind.
        foreach (string address in new[] { "127.0.0.1", "127.0.0.2", "127.255.255.254" })
        {
            IPEndPoint local = ClientLocal(new IPEndPoint(IPAddress.Parse(address), 443));
            Assert.AreEqual(IPAddress.Loopback, local.Address, address);
            Assert.AreEqual(AddressFamily.InterNetwork, local.AddressFamily, address);
            Assert.AreEqual(0, local.Port, address);
        }
    }

    [TestMethod]
    public void Ipv6LoopbackRemotesBindIpv6Loopback()
    {
        IPEndPoint local = ClientLocal(new IPEndPoint(IPAddress.IPv6Loopback, 443));
        Assert.AreEqual(IPAddress.IPv6Loopback, local.Address);
        Assert.AreEqual(AddressFamily.InterNetworkV6, local.AddressFamily);
        Assert.AreEqual(0, local.Port);
    }

    [TestMethod]
    public void PublicIpv4RemotesBindIpv4Any()
    {
        IPEndPoint local = ClientLocal(new IPEndPoint(IPAddress.Parse("1.1.1.1"), 443));
        Assert.AreEqual(IPAddress.Any, local.Address);
        Assert.AreEqual(AddressFamily.InterNetwork, local.AddressFamily);
        Assert.AreEqual(0, local.Port);
    }

    [TestMethod]
    public void PublicIpv6RemotesBindIpv6AnyWithoutDualStack()
    {
        IPEndPoint local = ClientLocal(new IPEndPoint(IPAddress.Parse("2606:4700:4700::1111"), 443));
        Assert.AreEqual(IPAddress.IPv6Any, local.Address);
        Assert.AreEqual(AddressFamily.InterNetworkV6, local.AddressFamily);
        Assert.IsFalse(local.Address.IsIPv4MappedToIPv6, "the bind must stay IPv6-only, not a dual-stack wildcard");

        // A v4-mapped remote is still an IPv6 address on the wire, so the family stays InterNetworkV6.
        IPEndPoint mapped = ClientLocal(new IPEndPoint(IPAddress.Parse("::ffff:1.1.1.1"), 443));
        Assert.AreEqual(AddressFamily.InterNetworkV6, mapped.AddressFamily);
        Assert.AreEqual(IPAddress.IPv6Any, mapped.Address);
    }

    private static IPEndPoint ClientLocal(IPEndPoint remote)
        => ManagedQuicConnection.ClientLocalEndpoint(new ManagedQuicClientConnectionOptions { RemoteEndPoint = remote }, remote);
}
