using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.IntegrationTests.Setup;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Socks;

namespace Titanium.Web.Proxy.IntegrationTests;

/// <summary>
///     Malformed and failing SOCKS greetings: a truncated or unsupported frame, an undefined request version,
///     a truncated target, and the paths that must answer a rejection rather than accept a broken request.
///     Every socket is loopback only.
/// </summary>
[DoNotParallelize]
[TestClass]
public class SocksDownstreamErrorPathTests
{
    private static TestServer sharedServer = null!;

    [ClassInitialize]
    public static void ClassSetup(TestContext _) =>
        sharedServer = new TestServer(TestCertificateAuthority.ServerCertificate, requireMutualTls: false);

    [ClassCleanup(ClassCleanupBehavior.EndOfClass)]
    public static void ClassCleanup() => sharedServer?.Dispose();

    [TestMethod]
    [Timeout(30_000)]
    public async Task Greeting_WithZeroMethods_IsRefused()
    {
        using var proxy = BuildSocksProxy();
        using var tcp = await ConnectAsync(proxy);
        await using var stream = tcp.GetStream();

        // RFC 1928 §3 requires at least one method. The listener answers 0xFF, but the close that follows can
        // race the two-byte frame to the client, so either "refused then closed" or "closed" is correct - what
        // must never happen is the greeting being treated as acceptable and the connection staying open.
        await stream.WriteAsync(new byte[] { 0x05, 0x00 });

        // ReadBytesToEndAsync collects whatever the listener wrote before closing.
        var reply = await ReadBytesToEndAsync(stream);
        Assert.IsTrue(reply.Length is 0 or 2, $"unexpected greeting reply length {reply.Length}");
        if (reply.Length == 2)
        {
            Assert.AreEqual(5, reply[0], "a method reply carries the SOCKS version.");
            Assert.AreEqual(0xFF, reply[1], "no acceptable method must be reported as 0xFF.");
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Greeting_TruncatedMidMethods_ClosesWithoutReplying()
    {
        using var proxy = BuildSocksProxy();
        using var tcp = await ConnectAsync(proxy);
        await using var stream = tcp.GetStream();

        // Claims three methods but sends none: the listener must observe EOF and give up quietly.
        await stream.WriteAsync(new byte[] { 0x05, 0x03 });
        tcp.Client.Shutdown(SocketShutdown.Send);

        Assert.AreEqual(0, await ReadToEndAsync(stream));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Greeting_UnknownVersionByte_IsIgnored()
    {
        using var proxy = BuildSocksProxy();
        using var tcp = await ConnectAsync(proxy);
        await using var stream = tcp.GetStream();

        // Version 3 names no protocol this listener speaks; the only safe answer is to close.
        await stream.WriteAsync(new byte[] { 0x03, 0x01, 0x00, 0x50, 0, 0, 0, 0, 0, 0 });

        Assert.AreEqual(0, await ReadToEndAsync(stream));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task UserPass_WithWrongSubnegotiationVersion_IsRejected()
    {
        using var proxy = BuildSocksProxy(endpoint => endpoint.AuthenticateUserFunc = _ => Task.FromResult(true));
        using var tcp = await ConnectAsync(proxy);
        await using var stream = tcp.GetStream();

        await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x02 });
        var method = new byte[2];
        await ReadExactAsync(stream, method);

        // RFC 1929 defines version 1 only; answering with version 2 must not be parsed as a credential.
        await stream.WriteAsync(new byte[] { 0x02, 0x03 });
        Assert.AreEqual(0, await ReadToEndAsync(stream), "a wrong subnegotiation version closes the connection.");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task UserPass_TruncatedUserName_ClosesWithoutReplying()
    {
        using var proxy = BuildSocksProxy(endpoint => endpoint.AuthenticateUserFunc = _ => Task.FromResult(true));
        using var tcp = await ConnectAsync(proxy);
        await using var stream = tcp.GetStream();

        await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x02 });
        var method = new byte[2];
        await ReadExactAsync(stream, method);

        await stream.WriteAsync(new byte[] { 0x01, 0x08, (byte)'a', (byte)'b' });
        tcp.Client.Shutdown(SocketShutdown.Send);

        Assert.AreEqual(0, await ReadToEndAsync(stream));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Request_WithUnexpectedVersion_IsRefusedWithGeneralFailure()
    {
        using var proxy = BuildSocksProxy();
        using var tcp = await ConnectAsync(proxy);
        await using var stream = tcp.GetStream();

        await NegotiateNoAuthAsync(stream);
        await stream.WriteAsync(new byte[] { 0x06, 0x01, 0x00, 0x01, 127, 0, 0, 1, 0, 80 });

        var reply = new byte[10];
        await ReadExactAsync(stream, reply);
        Assert.AreEqual(0x01, reply[1], "a request that is not version 5 answers general failure.");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Request_IPv6Target_IsParsedAndVerifiedBeforeGrant()
    {
        var deadPort = await GetClosedLoopbackPortAsync();
        using var proxy = BuildSocksProxy(endpoint => endpoint.VerifyConnectBeforeReply = true);
        using var tcp = await ConnectAsync(proxy);
        await using var stream = tcp.GetStream();

        await NegotiateNoAuthAsync(stream);
        var request = new List<byte> { 0x05, 0x01, 0x00, 0x04 };
        request.AddRange(IPAddress.IPv6Loopback.GetAddressBytes());
        request.AddRange(new byte[] { (byte)(deadPort >> 8), (byte)(deadPort & 0xFF) });
        await stream.WriteAsync(request.ToArray());

        var reply = new byte[10];
        await ReadExactAsync(stream, reply);
        Assert.AreEqual(0x05, reply[1],
            "an IPv6 target with nothing listening must answer REP=0x05, which proves the address was parsed.");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Request_TruncatedIpv4Target_ClosesWithoutReplying()
    {
        using var proxy = BuildSocksProxy();
        using var tcp = await ConnectAsync(proxy);
        await using var stream = tcp.GetStream();

        await NegotiateNoAuthAsync(stream);
        await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x00, 0x01, 127, 0 });
        tcp.Client.Shutdown(SocketShutdown.Send);

        Assert.AreEqual(0, await ReadToEndAsync(stream));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Request_TruncatedDomainLength_ClosesWithoutReplying()
    {
        using var proxy = BuildSocksProxy();
        using var tcp = await ConnectAsync(proxy);
        await using var stream = tcp.GetStream();

        await NegotiateNoAuthAsync(stream);
        // Declares a five-byte name and sends two bytes, then closes.
        await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x00, 0x03, 0x05, (byte)'a', (byte)'b' });
        tcp.Client.Shutdown(SocketShutdown.Send);

        Assert.AreEqual(0, await ReadToEndAsync(stream));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Request_TruncatedIpv6Target_ClosesWithoutReplying()
    {
        using var proxy = BuildSocksProxy();
        using var tcp = await ConnectAsync(proxy);
        await using var stream = tcp.GetStream();

        await NegotiateNoAuthAsync(stream);
        await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x00, 0x04, 0, 0, 0, 1 });
        tcp.Client.Shutdown(SocketShutdown.Send);

        Assert.AreEqual(0, await ReadToEndAsync(stream));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Socks4_TruncatedHeader_ClosesWithoutReplying()
    {
        using var proxy = BuildSocksProxy();
        using var tcp = await ConnectAsync(proxy);
        await using var stream = tcp.GetStream();

        await stream.WriteAsync(new byte[] { 0x04, 0x01, 0x00 });
        tcp.Client.Shutdown(SocketShutdown.Send);

        Assert.AreEqual(0, await ReadToEndAsync(stream));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Socks4a_EmptyDomain_IsRejectedWithCd91()
    {
        using var proxy = BuildSocksProxy();
        using var tcp = await ConnectAsync(proxy);
        await using var stream = tcp.GetStream();

        // A SOCKS4a marker with an immediately-terminated domain names no host at all.
        await stream.WriteAsync(new byte[] { 0x04, 0x01, 0x00, 0x50, 0, 0, 0, 1, 0x00, 0x00 });

        var reply = new byte[8];
        await ReadExactAsync(stream, reply);
        Assert.AreEqual(91, reply[1]);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Socks4_VerifyConnectBeforeReply_RejectsARefusedTargetWithCd91()
    {
        var deadPort = await GetClosedLoopbackPortAsync();
        using var proxy = BuildSocksProxy(endpoint => endpoint.VerifyConnectBeforeReply = true);
        using var tcp = await ConnectAsync(proxy);
        await using var stream = tcp.GetStream();

        var request = new List<byte> { 0x04, 0x01 };
        request.AddRange(new[] { (byte)(deadPort >> 8), (byte)(deadPort & 0xFF) });
        request.AddRange(IPAddress.Loopback.GetAddressBytes());
        request.Add(0);
        await stream.WriteAsync(request.ToArray());

        var reply = new byte[8];
        await ReadExactAsync(stream, reply);
        Assert.AreEqual(91, reply[1], "a refused SOCKS4 target must be rejected, not granted.");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Socks4_VerifyConnectBeforeReply_GrantsAListeningTarget()
    {
        using var suite = new TestSuite(sharedServer);
        var server = suite.GetServer();
        server.HandleTcpRequest(async context =>
        {
            var result = await context.Transport.Input.ReadAsync();
            context.Transport.Input.AdvanceTo(result.Buffer.End);
            context.Transport.Output.Complete();
        });

        using var proxy = BuildSocksProxy(endpoint => endpoint.VerifyConnectBeforeReply = true);
        using var tcp = await ConnectAsync(proxy);
        await using var stream = tcp.GetStream();

        var port = server.TcpListeningPort;
        var request = new List<byte> { 0x04, 0x01 };
        request.AddRange(new[] { (byte)(port >> 8), (byte)(port & 0xFF) });
        request.AddRange(IPAddress.Loopback.GetAddressBytes());
        request.Add(0);
        await stream.WriteAsync(request.ToArray());

        var reply = new byte[8];
        await ReadExactAsync(stream, reply);
        Assert.AreEqual(90, reply[1]);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Gssapi_AbortedByTheClient_IsRefusedAndClosed()
    {
        using var proxy = BuildSocksProxy(endpoint => endpoint.EnableGssapiAuthentication = true);
        using var tcp = await ConnectAsync(proxy);
        await using var stream = tcp.GetStream();

        await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x01 });
        var method = new byte[2];
        await ReadExactAsync(stream, method);
        Assert.AreEqual(0x01, method[1]);

        // RFC 1961 §3.8 abort from the client: the greeting fails and the listener stops speaking.
        await stream.WriteAsync(new byte[] { 1, 0xFF });

        Assert.AreEqual(0, await ReadToEndAsync(stream),
            "an aborted greeting must end the connection without a request being accepted.");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Gssapi_IsOfferedWhenTheHostAcceptsDownstreamNegotiate()
    {
        using var proxy = BuildSocksProxy();
        proxy.ProxyNegotiateAuthenticateFunc = (_, _) => Task.FromResult(true);

        using var tcp = await ConnectAsync(proxy);
        await using var stream = tcp.GetStream();

        await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x01 });
        var method = new byte[2];
        await ReadExactAsync(stream, method);
        Assert.AreEqual(0x01, method[1],
            "a host that already accepts Negotiate over HTTP offers the SOCKS equivalent.");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task UdpAssociate_DomainTarget_IsResolvedBeforeRelaying()
    {
        using var echo = new UdpEcho();
        using var proxy = BuildSocksProxy();
        using var session = await StartUdpAssociateAsync(proxy);
        var relayPort = session.RelayPort;

        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        client.Bind(new IPEndPoint(IPAddress.Loopback, 0));

        var payload = new byte[] { 11, 12, 13 };
        var name = Encoding.ASCII.GetBytes("localhost");
        var header = new List<byte> { 0, 0, 0, 0x03, (byte)name.Length };
        header.AddRange(name);
        header.AddRange(new byte[] { (byte)(echo.Port >> 8), (byte)(echo.Port & 0xFF) });
        header.AddRange(payload);
        await client.SendToAsync(header.ToArray(), SocketFlags.None, new IPEndPoint(IPAddress.Loopback, relayPort));

        var received = new byte[128];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var result = await client.ReceiveFromAsync(received, SocketFlags.None,
            new IPEndPoint(IPAddress.Loopback, 0), cts.Token);
        Assert.IsTrue(result.ReceivedBytes > 10);
        CollectionAssert.AreEqual(payload, received.AsSpan(10, payload.Length).ToArray());
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task UdpAssociate_UnresolvableDomainTarget_IsDroppedWithoutClosingTheRelay()
    {
        using var proxy = BuildSocksProxy();
        using var session = await StartUdpAssociateAsync(proxy);
        var relayPort = session.RelayPort;

        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        client.Bind(new IPEndPoint(IPAddress.Loopback, 0));

        var name = Encoding.ASCII.GetBytes("no-such-host.invalid");
        var header = new List<byte> { 0, 0, 0, 0x03, (byte)name.Length };
        header.AddRange(name);
        header.AddRange(new byte[] { 0x00, 0x35, 0x01 });
        await client.SendToAsync(header.ToArray(), SocketFlags.None, new IPEndPoint(IPAddress.Loopback, relayPort));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var received = new byte[64];
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await client.ReceiveFromAsync(received, SocketFlags.None, new IPEndPoint(IPAddress.Loopback, 0),
                cts.Token));
    }

    private static async Task<UdpAssociateSession> StartUdpAssociateAsync(ProxyServer proxy)
    {
        var control = await ConnectAsync(proxy);
        try
        {
            var stream = control.GetStream();
            await NegotiateNoAuthAsync(stream);
            await stream.WriteAsync(new byte[] { 0x05, 0x03, 0x00, 0x01, 0, 0, 0, 0, 0, 0 });

            var reply = new byte[10];
            await ReadExactAsync(stream, reply);
            Assert.AreEqual(0x00, reply[1]);
            Assert.AreEqual(Socks5AddressType.IPv4, reply[3], "a relay reply must name a usable IPv4 address.");
            return new UdpAssociateSession(control, (reply[8] << 8) | reply[9]);
        }
        catch
        {
            control.Dispose();
            throw;
        }
    }

    /// <summary>The control connection that owns a UDP association, plus the relay port it named.</summary>
    private sealed class UdpAssociateSession : IDisposable
    {
        internal UdpAssociateSession(TcpClient control, int relayPort)
        {
            Control = control;
            RelayPort = relayPort;
        }

        internal TcpClient Control { get; }

        internal int RelayPort { get; }

        public void Dispose() => Control.Dispose();
    }

    private static ProxyServer BuildSocksProxy(Action<SocksProxyEndPoint>? configure = null)
    {
        var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false };
        proxy.CertificateManager.RootCertificate = TestCertificateAuthority.RootCertificate;
        var endPoint = new SocksProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: false);
        configure?.Invoke(endPoint);
        proxy.AddEndPoint(endPoint);
        proxy.Start();
        return proxy;
    }

    private static async Task<TcpClient> ConnectAsync(ProxyServer proxy)
    {
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.ProxyEndPoints[0].Port);
        return client;
    }

    private static async Task NegotiateNoAuthAsync(NetworkStream stream)
    {
        await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x00 });
        var reply = new byte[2];
        await ReadExactAsync(stream, reply);
        Assert.AreEqual(0x00, reply[1]);
    }

    private static async Task<int> GetClosedLoopbackPortAsync()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        await Task.Yield();
        return port;
    }

    /// <summary>
    ///     Reads until the peer closes and reports the byte count. A reset close counts as closed: the contract
    ///     under test is that the listener stops speaking, not which close style the OS picked.
    /// </summary>
    private static async Task<int> ReadToEndAsync(NetworkStream stream)
    {
        return (await ReadBytesToEndAsync(stream)).Length;
    }

    /// <summary>Reads until the peer closes and returns every byte the listener wrote.</summary>
    private static async Task<byte[]> ReadBytesToEndAsync(NetworkStream stream)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var collected = new MemoryStream();
        var buffer = new byte[64];
        while (true)
        {
            int read;
            try
            {
                read = await stream.ReadAsync(buffer, cts.Token);
            }
            catch (IOException)
            {
                return collected.ToArray();
            }

            if (read == 0) return collected.ToArray();
            collected.Write(buffer, 0, read);
        }
    }

    private static async Task ReadExactAsync(NetworkStream stream, byte[] buffer)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset), cts.Token);
            if (read == 0) throw new IOException("the SOCKS connection closed early.");
            offset += read;
        }
    }

    private sealed class UdpEcho : IDisposable
    {
        private readonly Socket socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        private readonly CancellationTokenSource cancellation = new();

        internal UdpEcho()
        {
            socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            Port = ((IPEndPoint)socket.LocalEndPoint!).Port;
            _ = Task.Run(LoopAsync);
        }

        internal int Port { get; }

        public void Dispose()
        {
            cancellation.Cancel();
            socket.Dispose();
            cancellation.Dispose();
        }

        private async Task LoopAsync()
        {
            var buffer = new byte[2048];
            try
            {
                while (!cancellation.IsCancellationRequested)
                {
                    var received = await socket.ReceiveFromAsync(buffer, SocketFlags.None,
                        new IPEndPoint(IPAddress.Loopback, 0), cancellation.Token);
                    await socket.SendToAsync(buffer.AsMemory(0, received.ReceivedBytes), SocketFlags.None,
                        received.RemoteEndPoint, cancellation.Token);
                }
            }
            catch (Exception)
            {
                // The test disposes the socket to stop the loop.
            }
        }
    }
}
