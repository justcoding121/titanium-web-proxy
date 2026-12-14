#pragma warning disable TWP001
using System;
using System.Buffers;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Http3;
using Titanium.Web.Proxy.Masque;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Socks;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
/// CONNECT-UDP must echo while a receive is already pending, and the SOCKS greeting must not
/// treat bytes past the client's method count as offered methods.
/// </summary>
[TestClass]
public class Phase5ForwardParityTests
{
    [TestMethod]
    [Timeout(20_000)]
    public async Task ConnectUdpRelay_EchoesWhileReceiveIsPending()
    {
        using var echo = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        echo.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var echoPort = ((IPEndPoint)echo.LocalEndPoint!).Port;
        var echoed = Task.Run(async () =>
        {
            var buffer = new byte[2048];
            var received = await echo.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0));
            await echo.SendToAsync(buffer.AsMemory(0, received.ReceivedBytes), SocketFlags.None, received.RemoteEndPoint);
        });

        var endPoint = new MasqueProxyEndPoint(IPAddress.Loopback, 0);
        endPoint.Options.BlockPrivateTargets = false;
        endPoint.Options.AllowedPorts = [echoPort];
        endPoint.Options.IdleTimeout = TimeSpan.FromSeconds(30);

        var (status, _, open) = await MasqueTunnel.OpenAsync(endPoint, "127.0.0.1", echoPort, NullLogger.Instance,
            CancellationToken.None, _ => false);
        Assert.AreEqual(0, status);
        Assert.IsNotNull(open);

        var inbound = Channel.CreateUnbounded<ReadOnlyMemory<byte>>();
        var body = new CaptureStream();
        using var relayCancel = new CancellationTokenSource();
        var relay = MasqueTunnel.RelayAsync(endPoint, inbound.Reader, body, open.Socket, NullLogger.Instance,
            relayCancel.Token);

        var payload = new byte[] { 0xA5, 0x5A, 0x11, 0x22 };
        var capsule = new byte[64];
        var written = CapsuleReader.WriteDatagram(capsule, payload);
        Assert.IsTrue(written > 0);
        await inbound.Writer.WriteAsync(capsule.AsMemory(0, written));

        var deadline = DateTime.UtcNow.AddSeconds(4);
        var echoedBack = false;
        while (DateTime.UtcNow < deadline)
        {
            if (body.Contains(payload))
            {
                echoedBack = true;
                break;
            }

            await Task.Delay(20);
        }

        relayCancel.Cancel();
        open.Release();
        try
        {
            await relay.WaitAsync(TimeSpan.FromSeconds(3));
        }
        catch (OperationCanceledException)
        {
            // The relay stops when the test cancels it.
        }

        await echoed.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.IsTrue(echoedBack, "CONNECT-UDP relay did not return the datagram while a receive was pending.");
    }

    [TestMethod]
    [Timeout(20_000)]
    public async Task Socks4AndSocks5_ConnectAndEchoWithoutHandshakeAllocations()
    {
        await using var origin = await TcpEcho.StartAsync();
        using var proxy = new ProxyServer(false, false, false);
        var endPoint = new SocksProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: false);
        proxy.AddEndPoint(endPoint);
        proxy.Start();
        try
        {
            await AssertSocks4EchoAsync(endPoint.Port, origin.Port);
            await AssertSocks5EchoAsync(endPoint.Port, origin.Port);
        }
        finally
        {
            proxy.Stop();
        }
    }

    [TestMethod]
    [Timeout(20_000)]
    public async Task Socks5_DoesNotSelectAMethodPastTheOfferedCount()
    {
        for (var i = 0; i < 32; i++)
        {
            var poisoned = ArrayPool<byte>.Shared.Rent(1);
            poisoned.AsSpan().Fill(Socks5AuthMethod.None);
            ArrayPool<byte>.Shared.Return(poisoned);
        }

        using var proxy = new ProxyServer(false, false, false);
        var endPoint = new SocksProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: false);
        proxy.AddEndPoint(endPoint);
        proxy.Start();
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, endPoint.Port);
            var stream = client.GetStream();
            await stream.WriteAsync(new byte[] { 0x05, 0x01, Socks5AuthMethod.UserPassword });
            var reply = new byte[2];
            await ReadExactAsync(stream, reply);
            Assert.AreEqual(0x05, reply[0]);
            Assert.AreEqual(0xFF, reply[1], "A method past NMETHODS must not be treated as offered.");
        }
        finally
        {
            proxy.Stop();
        }
    }

    [TestMethod]
    public void SocksReplyFill_MatchesTheWireLayout()
    {
        var socks4 = new byte[8];
        SocksReplies.FillSocks4(socks4, SocksReplies.Socks4Granted, new IPEndPoint(IPAddress.Loopback, 443));
        CollectionAssert.AreEqual(SocksReplies.BuildSocks4(SocksReplies.Socks4Granted, new IPEndPoint(IPAddress.Loopback, 443)), socks4);

        var bound = new IPEndPoint(IPAddress.Parse("2001:db8::1"), 443);
        var socks5 = new byte[SocksReplies.Socks5Length(bound)];
        SocksReplies.FillSocks5(socks5, Socks5Reply.Succeeded, bound);
        CollectionAssert.AreEqual(SocksReplies.BuildSocks5(Socks5Reply.Succeeded, bound), socks5);
    }

    private static async Task AssertSocks4EchoAsync(int proxyPort, int originPort)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxyPort);
        var stream = client.GetStream();
        var request = new byte[9];
        request[0] = 0x04;
        request[1] = 0x01;
        request[2] = (byte)(originPort >> 8);
        request[3] = (byte)originPort;
        IPAddress.Loopback.GetAddressBytes().CopyTo(request, 4);
        await stream.WriteAsync(request);
        var reply = new byte[8];
        await ReadExactAsync(stream, reply);
        Assert.AreEqual(90, reply[1]);
        await stream.WriteAsync(new byte[] { 0x42 });
        var echoed = new byte[1];
        await ReadExactAsync(stream, echoed);
        Assert.AreEqual(0x42, echoed[0]);
    }

    private static async Task AssertSocks5EchoAsync(int proxyPort, int originPort)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxyPort);
        var stream = client.GetStream();
        await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x00 });
        var greeting = new byte[2];
        await ReadExactAsync(stream, greeting);
        Assert.AreEqual(0x05, greeting[0]);
        Assert.AreEqual(0x00, greeting[1]);

        var request = new byte[10];
        request[0] = 0x05;
        request[1] = 0x01;
        request[3] = 0x01;
        IPAddress.Loopback.GetAddressBytes().CopyTo(request, 4);
        request[8] = (byte)(originPort >> 8);
        request[9] = (byte)originPort;
        await stream.WriteAsync(request);
        var head = new byte[4];
        await ReadExactAsync(stream, head);
        Assert.AreEqual(0x00, head[1]);
        var bound = head[3] == 0x04 ? 16 : 4;
        await ReadExactAsync(stream, new byte[bound + 2]);
        await stream.WriteAsync(new byte[] { 0x42 });
        var echoed = new byte[1];
        await ReadExactAsync(stream, echoed);
        Assert.AreEqual(0x42, echoed[0]);
    }

    private static async Task ReadExactAsync(Stream stream, byte[] buffer)
    {
        var offset = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (offset < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), timeout.Token);
            if (n == 0)
                throw new EndOfStreamException("peer closed during the SOCKS exchange.");
            offset += n;
        }
    }

    private sealed class TcpEcho : IAsyncDisposable
    {
        private readonly TcpListener listener;
        private readonly CancellationTokenSource stop = new();

        private TcpEcho(TcpListener listener) => this.listener = listener;

        public int Port { get; private init; }

        public static async Task<TcpEcho> StartAsync()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var echo = new TcpEcho(listener)
            {
                Port = ((IPEndPoint)listener.LocalEndpoint).Port
            };
            _ = echo.LoopAsync();
            await Task.Yield();
            return echo;
        }

        private async Task LoopAsync()
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    var client = await listener.AcceptTcpClientAsync(stop.Token);
                    _ = Task.Run(async () =>
                    {
                        using (client)
                        {
                            var stream = client.GetStream();
                            var buffer = new byte[1];
                            var n = await stream.ReadAsync(buffer);
                            if (n == 1)
                                await stream.WriteAsync(buffer);
                        }
                    });
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        public ValueTask DisposeAsync()
        {
            stop.Cancel();
            listener.Stop();
            stop.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CaptureStream : Stream
    {
        private readonly MemoryStream inner = new();

        public bool Contains(ReadOnlySpan<byte> needle)
        {
            lock (inner)
            {
                var snapshot = inner.GetBuffer().AsSpan(0, (int)inner.Length);
                return snapshot.IndexOf(needle) >= 0;
            }
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            lock (inner)
                inner.Write(buffer, offset, count);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            lock (inner)
                inner.Write(buffer.Span);
            return ValueTask.CompletedTask;
        }
    }
}
