using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Network.Transparent;

namespace Titanium.Web.Proxy.UnitTests.TransparentRedirect;

/// <summary>
///     The resolver classes with their socket reader supplied by the test. The kernel call itself is a
///     one-line <c>getsockopt</c>/<c>ioctl</c> that a unit test cannot perform (it needs a NAT rule, root,
///     or <c>/dev/pf</c>), so the contract around it - the "answer, decline, or fault" decision and the
///     fallback it produces - is what these cases pin down.
/// </summary>
[TestClass]
public class LinuxResolverReaderContractTests
{
    private static (Socket Server, Socket Client, TcpListener Listener) Pair()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var accept = listener.AcceptSocketAsync();
        var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect((IPEndPoint)listener.LocalEndpoint);
        var server = accept.GetAwaiter().GetResult();
        return (server, client, listener);
    }

    [TestMethod]
    public void ResolveFromSocket_ReaderAnswers_ReturnsTheDestination()
    {
        var (server, client, listener) = Pair();
        using (server)
        using (client)
        {
            var resolver = new LinuxOriginalDestinationResolver((_, _, _) => ("203.0.113.7", 8443));
            var resolved = resolver.ResolveFromSocket(server);

            Assert.IsNotNull(resolved);
            Assert.AreEqual("203.0.113.7", resolved.Value.hostName);
            Assert.AreEqual(8443, resolved.Value.port);
        }

        listener.Stop();
    }

    [TestMethod]
    public void ResolveFromSocket_ReaderDeclines_ReturnsNull()
    {
        var (server, client, listener) = Pair();
        using (server)
        using (client)
        {
            var resolver = new LinuxOriginalDestinationResolver((_, _, _) => null);
            Assert.IsNull(resolver.ResolveFromSocket(server));
        }

        listener.Stop();
    }

    [TestMethod]
    public void ResolveFromSocket_ReaderReceivesTheSocketEndpoints()
    {
        var (server, client, listener) = Pair();
        using (server)
        using (client)
        {
            IPEndPoint? seenLocal = null;
            IPEndPoint? seenRemote = null;
            var resolver = new LinuxOriginalDestinationResolver((_, local, remote) =>
            {
                seenLocal = local;
                seenRemote = remote;
                return ("127.0.0.1", 443);
            });

            _ = resolver.ResolveFromSocket(server);

            Assert.IsNotNull(seenLocal);
            Assert.IsNotNull(seenRemote);
            Assert.AreEqual(IPAddress.Loopback, seenLocal!.Address);
            Assert.AreEqual(IPAddress.Loopback, seenRemote!.Address);
        }

        listener.Stop();
    }
}

[TestClass]
public class MacOsResolverReaderContractTests
{
    private static (Socket Server, Socket Client, TcpListener Listener) Pair()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var accept = listener.AcceptSocketAsync();
        var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect((IPEndPoint)listener.LocalEndpoint);
        var server = accept.GetAwaiter().GetResult();
        return (server, client, listener);
    }

    [TestMethod]
    public void ResolveFromSocket_ReaderAnswers_ReturnsTheDestination()
    {
        var (server, client, listener) = Pair();
        using (server)
        using (client)
        {
            var resolver = new MacOsPfOriginalDestinationResolver(_ => ("198.51.100.77", 443));
            var resolved = resolver.ResolveFromSocket(server);

            Assert.IsNotNull(resolved);
            Assert.AreEqual("198.51.100.77", resolved.Value.hostName);
            Assert.AreEqual(443, resolved.Value.port);
        }

        listener.Stop();
    }

    [TestMethod]
    public void ResolveFromSocket_ReaderDeclines_ReturnsNull()
    {
        var (server, client, listener) = Pair();
        using (server)
        using (client)
        {
            var resolver = new MacOsPfOriginalDestinationResolver(_ => null);
            Assert.IsNull(resolver.ResolveFromSocket(server));
        }

        listener.Stop();
    }

    [TestMethod]
    public void Constructor_RejectsANullReader()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => new MacOsPfOriginalDestinationResolver(null!));
    }
}
