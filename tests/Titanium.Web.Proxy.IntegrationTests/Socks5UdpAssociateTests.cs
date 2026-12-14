using System;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.IntegrationTests.Helpers;
using Titanium.Web.Proxy.IntegrationTests.Setup;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.IntegrationTests;

/// <summary>SOCKS5 UDP ASSOCIATE relays one datagram and stops when the control connection closes.</summary>
[DoNotParallelize]
[TestClass]
public class Socks5UdpAssociateTests
{
    [TestMethod]
    [Timeout(30_000)]
    public async Task UdpAssociate_EchoesOneDatagram_ThenStopsWhenControlCloses()
    {
        using var echo = new UdpEcho();
        var proxy = BuildProxy();
        try
        {
            var socksPort = proxy.ProxyEndPoints[0].Port;
            using var control = new TcpClient(IPAddress.Loopback.ToString(), socksPort);
            var stream = control.GetStream();
            await stream.WriteAsync(new byte[] { 5, 1, 0 });
            var method = new byte[2];
            await ReadExactAsync(stream, method);
            Assert.AreEqual(0, method[1]);

            await stream.WriteAsync(new byte[] { 5, 3, 0, 1, 0, 0, 0, 0, 0, 0 });
            var reply = new byte[10];
            await ReadExactAsync(stream, reply);
            Assert.AreEqual(5, reply[0]);
            Assert.AreEqual(0, reply[1]);
            Assert.AreEqual(1, reply[3]);
            var relayPort = (reply[8] << 8) + reply[9];
            Assert.AreNotEqual(0, relayPort);

            using var client = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            var payload = new byte[] { 4, 5, 6 };
            var header = new byte[10 + payload.Length];
            header[3] = 1;
            IPAddress.Loopback.GetAddressBytes().CopyTo(header, 4);
            header[8] = (byte)(echo.Port >> 8);
            header[9] = (byte)echo.Port;
            payload.CopyTo(header, 10);
            await client.SendToAsync(header, SocketFlags.None, new IPEndPoint(IPAddress.Loopback, relayPort));

            var received = new byte[64];
            using var firstWait = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(5));
            var result = await client.ReceiveFromAsync(received, SocketFlags.None,
                new IPEndPoint(IPAddress.Loopback, 0), firstWait.Token);
            Assert.IsTrue(result.ReceivedBytes > 10);
            CollectionAssert.AreEqual(payload, received.AsSpan(10, payload.Length).ToArray());

            control.Close();
            await Task.Delay(200);
            var forwarded = echo.Received;
            await client.SendToAsync(header, SocketFlags.None, new IPEndPoint(IPAddress.Loopback, relayPort));
            using var closed = new System.Threading.CancellationTokenSource(TimeSpan.FromMilliseconds(750));
            try
            {
                var again = await client.ReceiveFromAsync(received, SocketFlags.None,
                    new IPEndPoint(IPAddress.Loopback, 0), closed.Token);
                Assert.Fail($"relayed {again.ReceivedBytes} bytes after the control connection closed");
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException)
            {
                // Windows reports ICMP port-unreachable as SocketException. Linux leaves an
                // unconnected receive pending, so the wait ends by cancellation. A delivered
                // datagram fails above; silence means the relay stopped.
            }

            Assert.AreEqual(forwarded, echo.Received);
        }
        finally
        {
            proxy.Stop();
            proxy.Dispose();
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task UdpAssociate_DropsLoopbackTargets_WhenTheServerBlocksThem()
    {
        using var echo = new UdpEcho();
        var proxy = BuildProxy(blockLoopback: true);
        try
        {
            var socksPort = proxy.ProxyEndPoints[0].Port;
            using var control = new TcpClient(IPAddress.Loopback.ToString(), socksPort);
            var stream = control.GetStream();
            await stream.WriteAsync(new byte[] { 5, 1, 0 });
            await ReadExactAsync(stream, new byte[2]);
            await stream.WriteAsync(new byte[] { 5, 3, 0, 1, 0, 0, 0, 0, 0, 0 });
            var reply = new byte[10];
            await ReadExactAsync(stream, reply);
            var relayPort = (reply[8] << 8) + reply[9];

            using var client = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            var header = new byte[13];
            header[3] = 1;
            IPAddress.Loopback.GetAddressBytes().CopyTo(header, 4);
            header[8] = (byte)(echo.Port >> 8);
            header[9] = (byte)echo.Port;
            await client.SendToAsync(header, SocketFlags.None, new IPEndPoint(IPAddress.Loopback, relayPort));

            // No reply may arrive: the relay drops the datagram instead of forwarding it.
            using var wait = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(1.5));
            var received = new byte[64];
            await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await client.ReceiveFromAsync(received, SocketFlags.None, new IPEndPoint(IPAddress.Loopback, 0),
                    wait.Token));
        }
        finally
        {
            proxy.Stop();
            proxy.Dispose();
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task UdpAssociate_ManagedQuic_AnswersALongHeaderWithoutForwarding()
    {
        using var echo = new UdpEcho();
        using var plain = new UdpEcho();
        var proxy = BuildProxy(managedQuic: true, decryptSsl: true);
        try
        {
            var socksPort = proxy.ProxyEndPoints[0].Port;
            using var control = new TcpClient(IPAddress.Loopback.ToString(), socksPort);
            var stream = control.GetStream();
            await stream.WriteAsync(new byte[] { 5, 1, 0 });
            await ReadExactAsync(stream, new byte[2]);
            await stream.WriteAsync(new byte[] { 5, 3, 0, 1, 0, 0, 0, 0, 0, 0 });
            var associate = new byte[10];
            await ReadExactAsync(stream, associate);
            var relayPort = (associate[8] << 8) + associate[9];

            using var client = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            var packet = new byte[1200];
            packet[0] = 0xC0;
            packet[4] = 2;
            packet[5] = 4;
            var header = new byte[10 + packet.Length];
            header[3] = 1;
            IPAddress.Loopback.GetAddressBytes().CopyTo(header, 4);
            header[8] = (byte)(echo.Port >> 8);
            header[9] = (byte)echo.Port;
            packet.CopyTo(header, 10);
            await client.SendToAsync(header, SocketFlags.None, new IPEndPoint(IPAddress.Loopback, relayPort));

            var received = new byte[1500];
            using var wait = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(5));
            var result = await client.ReceiveFromAsync(received, SocketFlags.None, new IPEndPoint(IPAddress.Loopback, 0), wait.Token);
            Assert.IsTrue(result.ReceivedBytes > 14);
            Assert.AreEqual(0x80, received[10]);
            Assert.AreEqual(0, received[11]);
            Assert.AreEqual(0, received[12]);
            Assert.AreEqual(0, received[13]);
            Assert.AreEqual(0, received[14]);
            await Task.Delay(200);
            Assert.AreEqual(0, echo.Received);

            var small = new byte[] { 4, 5, 6 };
            var follow = new byte[10 + small.Length];
            follow[3] = 1;
            IPAddress.Loopback.GetAddressBytes().CopyTo(follow, 4);
            follow[8] = (byte)(plain.Port >> 8);
            follow[9] = (byte)plain.Port;
            small.CopyTo(follow, 10);
            await client.SendToAsync(follow, SocketFlags.None, new IPEndPoint(IPAddress.Loopback, relayPort));
            using var plainWait = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(5));
            var echoed = await client.ReceiveFromAsync(received, SocketFlags.None, new IPEndPoint(IPAddress.Loopback, 0), plainWait.Token);
            CollectionAssert.AreEqual(small, received.AsSpan(10, small.Length).ToArray());
            Assert.IsTrue(echoed.ReceivedBytes > 10);
        }
        finally
        {
            proxy.Stop();
            proxy.Dispose();
        }
    }

    private static ProxyServer BuildProxy(bool blockLoopback = false, bool managedQuic = false, bool decryptSsl = false)
    {
        var proxy = new ProxyServer(false, false, false)
        {
            BlockLoopbackDestinations = blockLoopback,
            UseManagedQuicStack = managedQuic,
            AllowManagedStackUnderFips = managedQuic,
        };
        proxy.CertificateManager.RootCertificateName = TestCertificateAuthority.RootCertificateName;
        proxy.CertificateManager.RootCertificate = TestCertificateAuthority.RootCertificate;
        proxy.CertificateManager.SaveFakeCertificates = false;
        proxy.AddEndPoint(new SocksProxyEndPoint(IPAddress.Loopback, 0, decryptSsl));
        proxy.Start();
        return proxy;
    }

    private static async Task ReadExactAsync(NetworkStream stream, byte[] buffer)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset));
            if (read == 0)
            {
                throw new InvalidOperationException("SOCKS control connection closed early.");
            }

            offset += read;
        }
    }

    private sealed class UdpEcho : IDisposable
    {
        private readonly Socket socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        private readonly System.Threading.CancellationTokenSource cancellation = new();

        public UdpEcho()
        {
            socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            Port = ((IPEndPoint)socket.LocalEndPoint!).Port;
            _ = Task.Run(LoopAsync);
        }

        public int Port { get; }

        public int Received { get; private set; }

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
                    Received++;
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
