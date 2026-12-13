using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.IntegrationTests.Setup;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.IntegrationTests;

/// <summary>
///     Phase 6 upstream SOCKS client: RFC 1928 CONNECT/BIND/UDP ASSOCIATE framing, SOCKS4a requests, RFC 1961
///     GSS-API greeting, and an ordered chain whose second hop is SOCKS. Every listener, peer, and relay is
///     bound to loopback.
/// </summary>
[DoNotParallelize]
[TestClass]
public class SocksUpstreamHardeningTests
{
    private static TestServer sharedServer = null!;

    [ClassInitialize]
    public static void ClassSetup(TestContext _) =>
        sharedServer = new TestServer(TestCertificateAuthority.ServerCertificate, requireMutualTls: false);

    [ClassCleanup(ClassCleanupBehavior.EndOfClass)]
    public static void ClassCleanup() => sharedServer?.Dispose();

    // -------------------------------------------------------------------------------------
    // Two-hop chain whose second hop is SOCKS
    // -------------------------------------------------------------------------------------

    [TestMethod]
    [Timeout(60_000)]
    public async Task Chain_HttpHop_Then_SocksHop_Reaches_Https_Origin()
    {
        using var suite = new TestSuite(sharedServer);
        var server = suite.GetServer();
        server.HandleRequest(context => context.Response.WriteAsync("socks-chain-ok"));

        using var socksHop = CreateSocksProxy();
        using var tunnelHop = CreateTunnelOnlyProxy();

        var proxy = suite.GetProxy();
        proxy.UpStreamHttpsProxy = new ExternalProxy("127.0.0.1", tunnelHop.ProxyEndPoints[0].Port)
        {
            NextHop = new ExternalProxy("127.0.0.1", socksHop.ProxyEndPoints[0].Port)
            {
                ProxyType = ExternalProxyType.Socks5
            }
        };

        using var client = suite.GetClient(proxy);
        var body = await client.GetStringAsync(server.ListeningHttpsUrl);
        Assert.AreEqual("socks-chain-ok", body);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Chain_SocksHop_Then_HttpHop_Reaches_Https_Origin()
    {
        using var suite = new TestSuite(sharedServer);
        var server = suite.GetServer();
        server.HandleRequest(context => context.Response.WriteAsync("socks-first-ok"));

        using var tunnelHop = CreateTunnelOnlyProxy();

        // A first hop that behaves like a SOCKS5 server: it CONNECTs the named target and then relays bytes,
        // which is exactly the tunnel the chaining code needs to speak HTTP CONNECT through.
        using var socksHop = new RelaySocks5Server();

        var proxy = suite.GetProxy();
        proxy.UpStreamHttpsProxy = new ExternalProxy("127.0.0.1", socksHop.Port)
        {
            ProxyType = ExternalProxyType.Socks5,
            NextHop = new ExternalProxy("127.0.0.1", tunnelHop.ProxyEndPoints[0].Port)
        };

        using var client = suite.GetClient(proxy);
        var body = await client.GetStringAsync(server.ListeningHttpsUrl);
        Assert.AreEqual("socks-first-ok", body);
        StringAssert.Contains(socksHop.LastTarget, "127.0.0.1",
            "the first SOCKS hop must have been asked for the next hop, not the origin.");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Chain_HttpHop_Then_Socks4Hop_Reaches_Https_Origin()
    {
        using var suite = new TestSuite(sharedServer);
        var server = suite.GetServer();
        server.HandleRequest(context => context.Response.WriteAsync("socks4-chain-ok"));

        using var socksHop = CreateSocksProxy();
        using var tunnelHop = CreateTunnelOnlyProxy();

        var proxy = suite.GetProxy();
        proxy.UpStreamHttpsProxy = new ExternalProxy("127.0.0.1", tunnelHop.ProxyEndPoints[0].Port)
        {
            NextHop = new ExternalProxy("127.0.0.1", socksHop.ProxyEndPoints[0].Port)
            {
                ProxyType = ExternalProxyType.Socks4
            }
        };

        using var client = suite.GetClient(proxy);
        var body = await client.GetStringAsync(server.ListeningHttpsUrl);
        Assert.AreEqual("socks4-chain-ok", body);
    }

    // -------------------------------------------------------------------------------------
    // Upstream client framing against an in-process SOCKS server
    // -------------------------------------------------------------------------------------

    [TestMethod]
    [Timeout(30_000)]
    public async Task UpstreamClient_Bind_ConsumesBothRepliesAndReportsThePeer()
    {
        using var server = new ScriptedSocksServer(async (stream, _) =>
        {
            var greeting = new byte[3];
            await ReadExactAsync(stream, greeting);
            Assert.AreEqual(5, greeting[0]);
            await stream.WriteAsync(new byte[] { 5, 0 });

            var request = new byte[10];
            await ReadExactAsync(stream, request);
            Assert.AreEqual(0x02, request[1], "the request must be BIND (0x02).");

            // First reply: the port the server bound.
            await stream.WriteAsync(new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 0x12, 0x34 });

            // Second reply: the peer that connected, on a clearly different port.
            await stream.WriteAsync(new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 0xC3, 0x50 });
            await Task.Delay(100);
        });

        var proxy = new ExternalProxy("127.0.0.1", server.Port) { ProxyType = ExternalProxyType.Socks5 };
        using var control = new TcpClient();
        await control.ConnectAsync(IPAddress.Loopback, server.Port);
        await using var stream = control.GetStream();

        var tunnel = await Network.Socks.SocksUpstreamClient.BindAsync(stream, proxy, "127.0.0.1", 80,
            CancellationToken.None);

        Assert.IsNotNull(tunnel.BoundEndPoint, "the second reply's peer endpoint must be reported.");
        Assert.AreEqual(0xC350, tunnel.BoundEndPoint!.Port,
            "the reported endpoint must be the peer's, not the first reply's bound port.");
        await server.Completion;
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task UpstreamClient_Bind_RejectsWhenTheServerRefuses()
    {
        using var server = new ScriptedSocksServer(async (stream, _) =>
        {
            var greeting = new byte[3];
            await ReadExactAsync(stream, greeting);
            await stream.WriteAsync(new byte[] { 5, 0 });

            var request = new byte[10];
            await ReadExactAsync(stream, request);
            await stream.WriteAsync(new byte[] { 5, 0x07, 0, 1, 0, 0, 0, 0, 0, 0 });
        });

        var proxy = new ExternalProxy("127.0.0.1", server.Port) { ProxyType = ExternalProxyType.Socks5 };
        using var control = new TcpClient();
        await control.ConnectAsync(IPAddress.Loopback, server.Port);
        await using var stream = control.GetStream();

        await Assert.ThrowsExactlyAsync<ProxySocket.ProxyException>(async () =>
            await Network.Socks.SocksUpstreamClient.BindAsync(stream, proxy, "127.0.0.1", 80,
                CancellationToken.None));
        await server.Completion;
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task UpstreamClient_Socks4_Connect_SendsTheUserIdAndReadsTheGrant()
    {
        byte[]? received = null;
        using var server = new ScriptedSocksServer(async (stream, _) =>
        {
            var buffer = new MemoryStream();
            var one = new byte[1];
            // VN(1) CD(1) DSTPORT(2) DSTIP(4) then USERID, then the SOCKS4a domain - all NUL terminated.
            var header = new byte[8];
            await ReadExactAsync(stream, header);
            buffer.Write(header);

            for (var nulls = 0; nulls < 2;)
            {
                if (await stream.ReadAsync(one.AsMemory(0, 1)) == 0) break;
                buffer.Write(one, 0, 1);
                if (one[0] == 0) nulls++;
            }

            received = buffer.ToArray();
            await stream.WriteAsync(new byte[] { 0, 90, 0, 0, 0, 0, 0, 0 });
            await Task.Delay(100);
        });

        var proxy = new ExternalProxy("127.0.0.1", server.Port, "alice", string.Empty)
        {
            ProxyType = ExternalProxyType.Socks4
        };
        using var control = new TcpClient();
        await control.ConnectAsync(IPAddress.Loopback, server.Port);
        await using var stream = control.GetStream();

        var tunnel = await Network.Socks.SocksUpstreamClient.ConnectAsync(stream, proxy, "origin.test", 8080,
            CancellationToken.None);

        Assert.IsNotNull(tunnel);
        Assert.AreEqual(4, received![0]);
        Assert.AreEqual(1, received[1]);
        Assert.AreEqual(8080, (received[2] << 8) | received[3]);

        // A name target uses the SOCKS4a marker so the server resolves it.
        CollectionAssert.AreEqual(new byte[] { 0, 0, 0, 1 }, received[4..8]);
        var userIdEnd = Array.IndexOf(received, (byte)0, 8);
        var domain = Encoding.ASCII.GetString(received, userIdEnd + 1, received.Length - userIdEnd - 2);
        Assert.AreEqual("origin.test", domain);
        await server.Completion;
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task UpstreamClient_Socks5_UserPass_UsesTheRfc1929Subnegotiation()
    {
        string? seenUser = null;
        string? seenPassword = null;
        using var server = new ScriptedSocksServer(async (stream, _) =>
        {
            var greeting = new byte[3];
            await ReadExactAsync(stream, greeting);
            Assert.AreEqual(1, greeting[1], "exactly one method must be offered when credentials are configured.");
            Assert.AreEqual(0x02, greeting[2], "the offered method must be username/password.");
            await stream.WriteAsync(new byte[] { 5, 2 });

            var header = new byte[2];
            await ReadExactAsync(stream, header);
            var user = new byte[header[1]];
            await ReadExactAsync(stream, user);
            var lengthByte = new byte[1];
            await ReadExactAsync(stream, lengthByte);
            var password = new byte[lengthByte[0]];
            if (password.Length > 0) await ReadExactAsync(stream, password);

            seenUser = Encoding.ASCII.GetString(user);
            seenPassword = Encoding.ASCII.GetString(password);
            await stream.WriteAsync(new byte[] { 1, 0 });

            var request = new byte[10];
            await ReadExactAsync(stream, request);
            await stream.WriteAsync(new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 0, 80 });
            await Task.Delay(100);
        });

        var proxy = new ExternalProxy("127.0.0.1", server.Port, "bob", "s3cret")
        {
            ProxyType = ExternalProxyType.Socks5
        };
        using var control = new TcpClient();
        await control.ConnectAsync(IPAddress.Loopback, server.Port);
        await using var stream = control.GetStream();

        await Network.Socks.SocksUpstreamClient.ConnectAsync(stream, proxy, "127.0.0.1", 80,
            CancellationToken.None);

        Assert.AreEqual("bob", seenUser);
        Assert.AreEqual("s3cret", seenPassword);
        await server.Completion;
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task UpstreamClient_Socks5_RejectsAMethodThatWasNotOffered()
    {
        using var server = new ScriptedSocksServer(async (stream, _) =>
        {
            var greeting = new byte[3];
            await ReadExactAsync(stream, greeting);
            // The client offered only no-auth; a server answering "username/password" is a downgrade attempt.
            await stream.WriteAsync(new byte[] { 5, 2 });
            await Task.Delay(50);
        });

        var proxy = new ExternalProxy("127.0.0.1", server.Port) { ProxyType = ExternalProxyType.Socks5 };
        using var control = new TcpClient();
        await control.ConnectAsync(IPAddress.Loopback, server.Port);
        await using var stream = control.GetStream();

        var ex = await Assert.ThrowsExactlyAsync<ProxySocket.ProxyException>(async () =>
            await Network.Socks.SocksUpstreamClient.ConnectAsync(stream, proxy, "127.0.0.1", 80,
                CancellationToken.None));
        StringAssert.Contains(ex.Message, "not offered");
        await server.Completion;
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task UpstreamClient_Socks5_Gssapi_CompletesAnRfc1961Exchange()
    {
        // The peer answers the RFC 1961 legs with a provider of its own, so the framing, the version byte, and
        // the 16-bit length are all exercised end to end without leaving loopback.
        using var server = new ScriptedSocksServer(async (stream, _) =>
        {
            var greeting = new byte[3];
            await ReadExactAsync(stream, greeting);
            Assert.AreEqual(1, greeting[1], "only the GSS-API method may be offered for default credentials.");
            Assert.AreEqual(0x01, greeting[2], "default credentials must offer RFC 1961 method 0x01.");
            await stream.WriteAsync(new byte[] { 5, 1 });

            await RunGssapiAcceptorAsync(stream);

            var request = new byte[10];
            await ReadExactAsync(stream, request);
            Assert.AreEqual(1, request[1], "CONNECT must follow the completed greeting.");
            await stream.WriteAsync(new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 0, 80 });
            await Task.Delay(100);
        });

        var proxy = new ExternalProxy("127.0.0.1", server.Port) { ProxyType = ExternalProxyType.Socks5 };
        proxy.UseDefaultCredentials = true;
        using var control = new TcpClient();
        await control.ConnectAsync(IPAddress.Loopback, server.Port);
        await using var stream = control.GetStream();

        var tunnel = await Network.Socks.SocksUpstreamClient.ConnectAsync(stream, proxy, "127.0.0.1", 80,
            CancellationToken.None);

        Assert.IsNotNull(tunnel.GssapiContext, "a completed RFC 1961 greeting must hand back the provider context.");
        Assert.IsTrue(tunnel.GssapiContext!.IsAuthenticated);
        tunnel.GssapiContext.Dispose();
        await server.Completion;
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task UpstreamClient_Socks5_Gssapi_AbortFailsTheGreeting()
    {
        using var server = new ScriptedSocksServer(async (stream, _) =>
        {
            var greeting = new byte[3];
            await ReadExactAsync(stream, greeting);
            await stream.WriteAsync(new byte[] { 5, 1 });

            // Read the client's first token frame, then abort in the RFC 1961 §3.8 two-octet form.
            var header = new byte[4];
            await ReadExactAsync(stream, header);
            var token = new byte[(header[2] << 8) | header[3]];
            if (token.Length > 0) await ReadExactAsync(stream, token);
            await stream.WriteAsync(new byte[] { 1, 0xFF });
            await Task.Delay(50);
        });

        var proxy = new ExternalProxy("127.0.0.1", server.Port) { ProxyType = ExternalProxyType.Socks5 };
        proxy.UseDefaultCredentials = true;
        using var control = new TcpClient();
        await control.ConnectAsync(IPAddress.Loopback, server.Port);
        await using var stream = control.GetStream();

        var ex = await Assert.ThrowsExactlyAsync<ProxySocket.ProxyException>(async () =>
            await Network.Socks.SocksUpstreamClient.ConnectAsync(stream, proxy, "127.0.0.1", 80,
                CancellationToken.None));
        StringAssert.Contains(ex.Message, "aborted");
        await server.Completion;
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task UpstreamClient_UdpAssociate_EncapsulatesAndDecapsulatesDatagrams()
    {
        IPEndPoint? relayEndPoint = null;
        using var server = new ScriptedSocksServer(async (stream, socket) =>
        {
            var greeting = new byte[3];
            await ReadExactAsync(stream, greeting);
            await stream.WriteAsync(new byte[] { 5, 0 });

            var request = new byte[10];
            await ReadExactAsync(stream, request);
            Assert.AreEqual(0x03, request[1], "the request must be UDP ASSOCIATE (0x03).");

            using var relay = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            relay.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            relayEndPoint = (IPEndPoint)relay.LocalEndPoint!;
            await stream.WriteAsync(new byte[]
            {
                5, 0, 0, 1, 127, 0, 0, 1, (byte)(relayEndPoint.Port >> 8), (byte)(relayEndPoint.Port & 0xFF)
            });

            // Echo one encapsulated datagram back to the client so the decapsulation path runs.
            var buffer = new byte[2048];
            EndPoint from = new IPEndPoint(IPAddress.Loopback, 0);
            using var receiveCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var received = await relay.ReceiveFromAsync(buffer, SocketFlags.None, from, receiveCts.Token);
            await relay.SendToAsync(buffer.AsMemory(0, received.ReceivedBytes), SocketFlags.None,
                received.RemoteEndPoint, receiveCts.Token);

            await Task.Delay(150);
        });

        var proxy = new ExternalProxy("127.0.0.1", server.Port) { ProxyType = ExternalProxyType.Socks5 };
        using var control = new TcpClient();
        await control.ConnectAsync(IPAddress.Loopback, server.Port);
        await using var stream = control.GetStream();

        var associate = await Network.Socks.SocksUpstreamClient.UdpAssociateAsync(control.Client, stream, proxy,
            new IPEndPoint(IPAddress.Loopback, 0), CancellationToken.None);
        await using (associate)
        {
            Assert.AreEqual(relayEndPoint!.Port, associate.RelayEndPoint.Port);

            var target = new IPEndPoint(IPAddress.Loopback, 9999);
            var payload = Encoding.ASCII.GetBytes("udp-through-socks");
            await associate.SendAsync(target, payload, CancellationToken.None);

            using var receiveCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var datagram = await associate.ReceiveAsync(receiveCts.Token);
            Assert.IsNotNull(datagram, "the relayed datagram must come back decapsulated.");
            Assert.AreEqual(target, datagram!.Source);
            CollectionAssert.AreEqual(payload, datagram.Payload);
        }

        await server.Completion;
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task UpstreamClient_UdpAssociate_RequiresARelayEndpoint()
    {
        using var server = new ScriptedSocksServer(async (stream, _) =>
        {
            var greeting = new byte[3];
            await ReadExactAsync(stream, greeting);
            await stream.WriteAsync(new byte[] { 5, 0 });

            var request = new byte[10];
            await ReadExactAsync(stream, request);
            await stream.WriteAsync(new byte[] { 5, 0x07, 0, 1, 0, 0, 0, 0, 0, 0 });
        });

        var proxy = new ExternalProxy("127.0.0.1", server.Port) { ProxyType = ExternalProxyType.Socks5 };
        using var control = new TcpClient();
        await control.ConnectAsync(IPAddress.Loopback, server.Port);
        await using var stream = control.GetStream();

        await Assert.ThrowsExactlyAsync<ProxySocket.ProxyException>(async () =>
            await Network.Socks.SocksUpstreamClient.UdpAssociateAsync(control.Client, stream, proxy,
                new IPEndPoint(IPAddress.Loopback, 0), CancellationToken.None));
        await server.Completion;
    }

    // -------------------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------------------

    private static ProxyServer CreateSocksProxy()
    {
        var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false };
        proxy.CertificateManager.RootCertificate = TestCertificateAuthority.RootCertificate;
        proxy.AddEndPoint(new SocksProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: false));
        proxy.Start();
        return proxy;
    }

    private static ProxyServer CreateTunnelOnlyProxy()
    {
        var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false };
        proxy.CertificateManager.RootCertificate = TestCertificateAuthority.RootCertificate;
        var endPoint = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: false);
        endPoint.BeforeTunnelConnectRequest += (_, e) =>
        {
            e.DecryptSsl = false;
            return Task.CompletedTask;
        };
        proxy.AddEndPoint(endPoint);
        proxy.Start();
        return proxy;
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

    /// <summary>Acceptor side of an RFC 1961 exchange, driven by the platform provider on loopback.</summary>
    private static async Task RunGssapiAcceptorAsync(NetworkStream stream)
    {
        using var acceptor = new System.Net.Security.NegotiateAuthentication(
            new System.Net.Security.NegotiateAuthenticationServerOptions { Package = "Negotiate" });

        for (var round = 0; round < 8; round++)
        {
            var header = new byte[4];
            await ReadExactAsync(stream, header);
            Assert.AreEqual(1, header[0], "RFC 1961 frames use version 1.");
            Assert.AreEqual(1, header[1], "the client sends MTYP 1 (authentication).");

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

            if (status == System.Net.Security.NegotiateAuthenticationStatusCode.Completed) return;
        }

        Assert.Fail("the RFC 1961 handshake did not complete within the round limit");
    }

    /// <summary>
    ///     A loopback SOCKS5 server that accepts no-auth, CONNECTs the target it is asked for, and then relays
    ///     bytes in both directions. Used as a chaining hop whose behaviour would otherwise need a proxy.
    /// </summary>
    private sealed class RelaySocks5Server : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();

        internal RelaySocks5Server()
        {
            listener.Start();
            _ = AcceptLoopAsync();
        }

        internal int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

        /// <summary>The authority the last CONNECT request asked this hop to reach.</summary>
        internal string LastTarget { get; private set; } = string.Empty;

        public void Dispose()
        {
            stop.Cancel();
            try
            {
                listener.Stop();
            }
            catch (Exception)
            {
                // Already stopped.
            }

            stop.Dispose();
        }

        private async Task AcceptLoopAsync()
        {
            while (!stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(stop.Token);
                }
                catch (Exception)
                {
                    return;
                }

                _ = HandleAsync(client);
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            using (client)
            {
                var stream = client.GetStream();
                var header = new byte[2];
                await ReadExactAsync(stream, header);
                var methods = new byte[header[1]];
                if (methods.Length > 0) await ReadExactAsync(stream, methods);
                await stream.WriteAsync(new byte[] { 5, 0 });

                var request = new byte[4];
                await ReadExactAsync(stream, request);
                Assert.AreEqual(0x01, request[1], "this hop only implements CONNECT.");

                string host;
                switch (request[3])
                {
                    case 1:
                    {
                        var address = new byte[4];
                        await ReadExactAsync(stream, address);
                        host = new IPAddress(address).ToString();
                        break;
                    }
                    case 3:
                    {
                        var length = new byte[1];
                        await ReadExactAsync(stream, length);
                        var name = new byte[length[0]];
                        await ReadExactAsync(stream, name);
                        host = Encoding.ASCII.GetString(name);
                        break;
                    }
                    case 4:
                    {
                        var address = new byte[16];
                        await ReadExactAsync(stream, address);
                        host = new IPAddress(address).ToString();
                        break;
                    }
                    default:
                        await stream.WriteAsync(new byte[] { 5, 0x08, 0, 1, 0, 0, 0, 0, 0, 0 });
                        return;
                }

                var portBytes = new byte[2];
                await ReadExactAsync(stream, portBytes);
                var port = (portBytes[0] << 8) | portBytes[1];
                LastTarget = $"{host}:{port}";

                using var upstream = new TcpClient();
                try
                {
                    await upstream.ConnectAsync(host, port, stop.Token);
                }
                catch (Exception)
                {
                    await stream.WriteAsync(new byte[] { 5, 0x05, 0, 1, 0, 0, 0, 0, 0, 0 });
                    return;
                }

                var bound = (IPEndPoint)upstream.Client.LocalEndPoint!;
                await stream.WriteAsync(new byte[]
                {
                    5, 0, 0, 1, 127, 0, 0, 1, (byte)(bound.Port >> 8), (byte)(bound.Port & 0xFF)
                });

                var upstreamStream = upstream.GetStream();
                var clientToServer = stream.CopyToAsync(upstreamStream, stop.Token);
                var serverToClient = upstreamStream.CopyToAsync(stream, stop.Token);
                await Task.WhenAny(clientToServer, serverToClient);
            }
        }
    }

    /// <summary>A loopback SOCKS endpoint whose protocol handling is a supplied script.</summary>
    private sealed class ScriptedSocksServer : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal ScriptedSocksServer(Func<NetworkStream, TcpClient, Task> script)
        {
            listener.Start();
            _ = RunAsync(script);
        }

        internal int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

        internal Task Completion => completion.Task;

        public void Dispose()
        {
            try
            {
                listener.Stop();
            }
            catch (Exception)
            {
                // Already stopped.
            }
        }

        private async Task RunAsync(Func<NetworkStream, TcpClient, Task> script)
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync();
                using var stream = client.GetStream();
                await script(stream, client);
                completion.TrySetResult();
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
        }
    }
}
