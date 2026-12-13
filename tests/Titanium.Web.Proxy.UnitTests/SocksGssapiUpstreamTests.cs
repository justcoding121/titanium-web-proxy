using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ProxySock = Titanium.Web.Proxy.ProxySocket.ProxySocket;
using ProxyTypes = Titanium.Web.Proxy.ProxySocket.ProxyTypes;
using SocksProxyException = Titanium.Web.Proxy.ProxySocket.ProxyException;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
///     RFC 1961 GSS-API coverage for the upstream <c>ProxySocket</c> path: the greeting offers method
///     <c>0x01</c>, the token exchange runs through the platform provider, and a refused or aborted exchange
///     surfaces as an authentication failure. The "proxy" is a loopback listener in this process.
/// </summary>
[TestClass]
public class SocksGssapiUpstreamTests
{
    [TestMethod]
    [Timeout(30 * 1000)]
    public async Task ProxySocket_Socks5_Gssapi_CompletesGreetingThenConnects()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var proxyEndPoint = (IPEndPoint)listener.LocalEndpoint;

        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            using var stream = client.GetStream();

            var greeting = new byte[3];
            await ReadExactAsync(stream, greeting);
            Assert.AreEqual(5, greeting[0]);
            Assert.AreEqual(1, greeting[1], "exactly one method must be offered.");
            Assert.AreEqual(0x01, greeting[2], "default credentials must offer RFC 1961 method 0x01.");
            await stream.WriteAsync(new byte[] { 5, 0x01 });

            using var acceptor = new NegotiateAuthentication(
                new NegotiateAuthenticationServerOptions { Package = "Negotiate" });

            for (var round = 0; round < 8; round++)
            {
                var header = new byte[4];
                await ReadExactAsync(stream, header);
                Assert.AreEqual(1, header[0], "RFC 1961 frames carry version 1.");

                var length = (header[2] << 8) | header[3];
                var token = new byte[length];
                if (length > 0) await ReadExactAsync(stream, token);

                var outgoing = acceptor.GetOutgoingBlob(token, out var status);
                var outLength = outgoing?.Length ?? 0;
                var frame = new byte[4 + outLength];
                frame[0] = 1;
                frame[1] = 1;
                frame[2] = (byte)(outLength >> 8);
                frame[3] = (byte)(outLength & 0xFF);
                outgoing?.CopyTo(frame, 4);
                await stream.WriteAsync(frame);

                if (status == NegotiateAuthenticationStatusCode.Completed) break;
            }

            // The CONNECT request follows the completed greeting.
            var connect = new byte[10];
            await ReadExactAsync(stream, connect);
            Assert.AreEqual(5, connect[0]);
            Assert.AreEqual(1, connect[1], "the request must be CONNECT once the greeting completed.");
            await stream.WriteAsync(new byte[] { 5, 0, 0, 1, 0, 0, 0, 0, 0, 0 });
        });

        using var socket = new ProxySock(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        {
            ProxyType = ProxyTypes.Socks5,
            ProxyEndPoint = proxyEndPoint,
            GssapiPackage = "Negotiate"
        };

        var ar = socket.BeginConnect(IPAddress.Parse("1.2.3.4"), 80, null, null);
        socket.EndConnect(ar);
        await peer;
    }

    [TestMethod]
    [Timeout(30 * 1000)]
    public async Task ProxySocket_Socks5_Gssapi_AbortFailsTheHandshake()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var proxyEndPoint = (IPEndPoint)listener.LocalEndpoint;

        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            using var stream = client.GetStream();

            var greeting = new byte[3];
            await ReadExactAsync(stream, greeting);
            await stream.WriteAsync(new byte[] { 5, 0x01 });

            // Consume the client's first token then refuse in the RFC 1961 §3.8 two-octet form.
            var header = new byte[4];
            await ReadExactAsync(stream, header);
            var length = (header[2] << 8) | header[3];
            var token = new byte[length];
            if (length > 0) await ReadExactAsync(stream, token);
            await stream.WriteAsync(new byte[] { 1, 0xFF });
        });

        using var socket = new ProxySock(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        {
            ProxyType = ProxyTypes.Socks5,
            ProxyEndPoint = proxyEndPoint,
            GssapiPackage = "Negotiate"
        };

        var ar = socket.BeginConnect(IPAddress.Parse("1.2.3.4"), 80, null, null);
        var ex = Assert.ThrowsExactly<SocksProxyException>(() => socket.EndConnect(ar));
        StringAssert.Contains(ex.Message, "abort");
        await peer;
    }

    [TestMethod]
    [Timeout(30 * 1000)]
    public async Task ProxySocket_Socks5_Gssapi_ServerChoosingAnUnrelatedMethodFails()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var proxyEndPoint = (IPEndPoint)listener.LocalEndpoint;

        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            using var stream = client.GetStream();

            var greeting = new byte[3];
            await ReadExactAsync(stream, greeting);
            // Only 0x01 was offered; answering "username/password" must not be honored.
            await stream.WriteAsync(new byte[] { 5, 0x02 });
        });

        using var socket = new ProxySock(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        {
            ProxyType = ProxyTypes.Socks5,
            ProxyEndPoint = proxyEndPoint,
            GssapiPackage = "Negotiate"
        };

        var ar = socket.BeginConnect(IPAddress.Parse("1.2.3.4"), 80, null, null);
        var ex = Assert.ThrowsExactly<SocksProxyException>(() => socket.EndConnect(ar));
        StringAssert.Contains(ex.Message, "not offered");
        await peer;
    }

    private static async Task ReadExactAsync(NetworkStream stream, byte[] buffer)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset), cts.Token);
            if (read == 0) throw new IOException("the SOCKS peer closed early.");
            offset += read;
        }
    }
}
