#pragma warning disable CA1416
using System;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic.UdpOffload;

namespace Titanium.Quic.Tests;

[TestClass]
[DoNotParallelize]
public sealed class LinuxIoUringTests
{
    [TestMethod]
    [Timeout(30000)]
    public async Task Options_UseIoUringWithoutTheEnvironmentVariable()
    {
        using (IUdpPacketTransport opened = UdpTransports.Open(new IPEndPoint(IPAddress.Loopback, 0), 0, useIoUring: true))
        {
            if (!OperatingSystem.IsLinux() || !LinuxIoUringProbe.TryProbeUdp())
            {
                Assert.IsInstanceOfType(opened, typeof(UdpSocketTransport));
                return;
            }

            Assert.IsInstanceOfType(opened, typeof(IoUringUdpTransport));
        }

        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            UseIoUring = true,
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
            }),
        });
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            UseIoUring = true,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions { TargetHost = "localhost", RemoteCertificateValidationCallback = QuicTestCertificates.Accept },
        }, cancel.Token);
        await using ManagedQuicConnection server = await accepted;
        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        byte[] payload = [1, 2, 3, 4, 5, 6, 7, 8];
        Task<byte[]> read = ReadExactAsync(inbound, payload.Length, cancel.Token);
        await outbound.WriteAsync(payload, cancel.Token);
        await outbound.CompleteWritesAsync(cancel.Token);
        CollectionAssert.AreEqual(payload, await read);
    }

    [TestMethod]
    public void Transport_FallsBackWhenTheFastPathIsOff()
    {
        using IUdpPacketTransport transport = UdpTransports.Open(new IPEndPoint(IPAddress.Loopback, 0), 0);
        if (!LinuxIoUringProbe.UdpReady)
        {
            Assert.IsInstanceOfType(transport, typeof(UdpSocketTransport));
            return;
        }

        Assert.IsInstanceOfType(transport, typeof(IoUringUdpTransport));
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task AnIpv6LoopbackConnectsRepeatedly()
    {
        if (!OperatingSystem.IsLinux() || !LinuxIoUringProbe.TryProbeUdp())
        {
            Assert.Inconclusive("io_uring UDP is not available.");
            return;
        }

        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 50; i++)
        {
            using X509Certificate2 certificate = Certificate();
            await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
            {
                ListenEndPoint = new IPEndPoint(IPAddress.IPv6Loopback, 0),
                ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
                {
                    ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
                }),
            });
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
            await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
            {
                RemoteEndPoint = listener.LocalEndPoint,
                ClientAuthenticationOptions = new SslClientAuthenticationOptions { TargetHost = "example.test", RemoteCertificateValidationCallback = QuicTestCertificates.Accept },
            }, cancel.Token);
            await using ManagedQuicConnection server = await accepted;
            Assert.AreEqual(AddressFamily.InterNetworkV6, client.LocalEndPoint.AddressFamily);
            await client.CloseAsync(0, cancel.Token);
            await server.CloseAsync(0, cancel.Token);
        }

        Assert.IsTrue(watch.Elapsed < TimeSpan.FromSeconds(20), "50 IPv6 connects took " + watch.Elapsed);
    }

    [TestMethod]
    [Timeout(15000)]
    public void DisposeWhileTheReactorIsIdleReturnsWithoutTheEnterBound()
    {
        if (!OperatingSystem.IsLinux() || !LinuxIoUringProbe.TryProbeUdp())
        {
            Assert.Inconclusive("io_uring UDP is not available.");
            return;
        }

        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 40; i++)
        {
            using IUdpPacketTransport transport = UdpTransports.Open(new IPEndPoint(i % 2 == 0 ? IPAddress.IPv6Loopback : IPAddress.Loopback, 0), 0, useIoUring: true);
            Assert.IsInstanceOfType(transport, typeof(IoUringUdpTransport));
            if (i % 4 == 0)
            {
                Thread.Sleep(15);
            }
        }

        if (LinuxIoUringProbe.TryProbeTcp())
        {
            for (int i = 0; i < 20; i++)
            {
                LinuxIoUringEngine.Shard? shard = LinuxIoUringEngine.StartPrivate(8, 2048);
                Assert.IsNotNull(shard);
                if (i % 3 == 0)
                {
                    Thread.Sleep(10);
                }

                shard.Dispose();
            }
        }

        using var listened = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listened.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listened.Listen(64);
        for (int i = 0; i < 20; i++)
        {
            using var acceptedSide = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            acceptedSide.Connect(listened.LocalEndPoint!);
            using Socket serverSide = listened.Accept();
            Assert.IsTrue(LinuxEpollEngine.TryRegister(serverSide, out LinuxEpollEngine.Registration? registration));
            registration!.Dispose();
        }

        Assert.IsTrue(watch.Elapsed < TimeSpan.FromSeconds(4), "reactor dispose took " + watch.Elapsed);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task AnIpv6DatagramRoundTripsWithItsScope()
    {
        if (!OperatingSystem.IsLinux() || !LinuxIoUringProbe.TryProbeUdp())
        {
            Assert.Inconclusive("io_uring UDP is not available.");
            return;
        }

        using var left = (IoUringUdpTransport)UdpTransports.Open(new IPEndPoint(IPAddress.IPv6Loopback, 0), 0, useIoUring: true);
        using var right = (IoUringUdpTransport)UdpTransports.Open(new IPEndPoint(IPAddress.IPv6Loopback, 0), 0, useIoUring: true);
        byte[] payload = [0x6A, 0x11, 0x22, 0x33, 0x44];
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.AreEqual(payload.Length, await left.SendAsync(payload, right.LocalEndpoint, cancel.Token));
        byte[] buffer = new byte[32];
        UdpReceived received = await right.ReceiveAsync(buffer, cancel.Token);
        CollectionAssert.AreEqual(payload, buffer.AsSpan(0, received.Count).ToArray());
        Assert.AreEqual(IPAddress.IPv6Loopback, received.Remote.Address);
        Assert.AreEqual(left.LocalEndpoint.Port, received.Remote.Port);
        Assert.AreEqual(AddressFamily.InterNetworkV6, received.Remote.AddressFamily);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task Datagrams_RoundTripAndAnEmptyQueueDoesNotWait()
    {
        if (!LinuxIoUringProbe.UdpReady)
        {
            Assert.Inconclusive("Set TITANIUM_IO_URING=1 to run the UDP fast path.");
            return;
        }

        using var left = (IoUringUdpTransport)UdpTransports.Open(new IPEndPoint(IPAddress.Loopback, 0), 0);
        using var right = (IoUringUdpTransport)UdpTransports.Open(new IPEndPoint(IPAddress.Loopback, 0), 0);
        Assert.AreEqual(0, right.ReceiveQueued(8));
        byte[] first = [1, 2, 3, 4, 5];
        byte[] second = [9, 8, 7, 6, 5, 4, 3];
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Assert.AreEqual(first.Length, await left.SendAsync(first, right.LocalEndpoint, cancel.Token));
        Assert.AreEqual(second.Length, await left.SendAsync(second, right.LocalEndpoint, cancel.Token));
        byte[] buffer = new byte[64];
        UdpReceived received = await right.ReceiveAsync(buffer, cancel.Token);
        CollectionAssert.AreEqual(first, buffer.AsSpan(0, received.Count).ToArray());
        Assert.AreEqual(left.LocalEndpoint.Port, received.Remote.Port);
        int queued = 0;
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        while (queued == 0 && DateTime.UtcNow < deadline)
        {
            queued = right.ReceiveQueued(4);
        }

        Assert.AreEqual(1, queued);
        CollectionAssert.AreEqual(second, right.QueuedDatagram(0).ToArray());
        right.ReleaseQueued();
        Assert.AreEqual(0, right.ReceiveQueued(4));
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task QuicHandshake_TransfersAQuarterMegabyte()
    {
        if (!LinuxIoUringProbe.UdpReady)
        {
            Assert.Inconclusive("Set TITANIUM_IO_URING=1 to run the QUIC fast path.");
            return;
        }

        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
            }),
        });
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions { TargetHost = "localhost", RemoteCertificateValidationCallback = QuicTestCertificates.Accept },
        }, cancel.Token);
        await using ManagedQuicConnection server = await accepted;
        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
        byte[] payload = new byte[256 * 1024];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i * 31);
        }

        Task<byte[]> read = ReadExactAsync(inbound, payload.Length, cancel.Token);
        await outbound.WriteAsync(payload, cancel.Token);
        await outbound.CompleteWritesAsync(cancel.Token);
        CollectionAssert.AreEqual(payload, await read);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task ARejectedWaitAndAnExhaustedSendPoolStillReturn()
    {
        if (!OperatingSystem.IsLinux() || !LinuxIoUringProbe.TryProbeUdp())
        {
            Assert.Inconclusive("io_uring UDP is not available.");
            return;
        }

        Assert.IsNull(IoUringRing.TryCreate(1, 4, 64, 1, out _));
        IoUringRing? ring = IoUringRing.TryCreate(8, 4, 64, 1, out int errno);
        Assert.IsNotNull(ring, "errno " + errno);
        Assert.IsTrue(ring!.Descriptor >= 0);
        Assert.IsTrue(ring.EventDescriptor >= 0);
        Assert.IsTrue(ring.ArmTimeout());
        Assert.IsFalse(ring.ArmTimeout());
        ring.NoteTimeout();
        Assert.IsTrue(ring.ArmTimeout());
        ring.Recycle(ushort.MaxValue);
        Assert.IsTrue(ring.Submit(0, false) >= 0);
        ring.Dispose();
        ring.Poke();
        ring.Dispose();

        using var closed = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        closed.Dispose();
        Assert.IsNull(LinuxIoUringUdpPort.TryStart(closed));

        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        LinuxIoUringUdpPort? port = LinuxIoUringUdpPort.TryStart(socket);
        Assert.IsNotNull(port);
        Assert.AreEqual(0, await port!.SendBatchAsync(ReadOnlyMemory<ReadOnlyMemory<byte>>.Empty, new IPEndPoint(IPAddress.Loopback, 9), CancellationToken.None));
        port.Dispose();
    }

    [TestMethod]
    [Timeout(20000)]
    public void AReadCancelThatOverlapsCompletionDoesNotDeadlock()
    {
        if (!OperatingSystem.IsLinux() || !LinuxIoUringProbe.TryProbeTcp())
        {
            Assert.Inconclusive("io_uring TCP is not available.");
            return;
        }

        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(8);
        byte[] buffer = new byte[16];
        for (int i = 0; i < 40; i++)
        {
            using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            client.Connect((IPEndPoint)listener.LocalEndPoint!);
            using Socket accepted = listener.Accept();
            Assert.IsTrue(LinuxIoUringEngine.TryRegister(accepted, out LinuxIoUringEngine.Registration? registration));
            using var cancel = new CancellationTokenSource();
            ValueTask<int> pending = registration!.ReadAsync(buffer, cancel.Token);
            bool dispose = (i & 1) == 0;
            Task finished = Task.WhenAll(
                Task.Run(() => cancel.Cancel()),
                Task.Run(() =>
                {
                    if (dispose)
                    {
                        registration.Dispose();
                    }
                    else
                    {
                        client.Send(new byte[] { 9, 8, 7, 6 });
                    }
                }),
                pending.AsTask()).ContinueWith(static _ => { });
            Assert.IsTrue(finished.Wait(TimeSpan.FromSeconds(3)), "read cancel overlapped completion and stuck the reactor, iteration " + i);
            registration.Dispose();
        }
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task AnIdleTimeoutDoesNotQueueAnotherWakePoll()
    {
        if (!OperatingSystem.IsLinux() || !LinuxIoUringProbe.TryProbeUdp())
        {
            Assert.Inconclusive("io_uring UDP is not available.");
            return;
        }

        using var left = (IoUringUdpTransport)UdpTransports.Open(new IPEndPoint(IPAddress.Loopback, 0), 0, useIoUring: true);
        using var right = (IoUringUdpTransport)UdpTransports.Open(new IPEndPoint(IPAddress.Loopback, 0), 0, useIoUring: true);
        long armedAt = Environment.TickCount64 + 2000;
        while (left.WakePollsQueued < 1 && Environment.TickCount64 < armedAt)
        {
            await Task.Delay(10);
        }

        int armed = left.WakePollsQueued;
        Assert.IsTrue(armed >= 1, "the reactor arms its wake poll");
        await Task.Delay(2200);
        Assert.AreEqual(armed, left.WakePollsQueued, "an idle -ETIME must not submit another wake poll");

        byte[] payload = [0xE7, 0x11];
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        Assert.AreEqual(payload.Length, await right.SendAsync(payload, left.LocalEndpoint, cancel.Token));
        byte[] buffer = new byte[8];
        UdpReceived received = await left.ReceiveAsync(buffer, cancel.Token);
        CollectionAssert.AreEqual(payload, buffer.AsSpan(0, received.Count).ToArray());
    }

    private static async Task<byte[]> ReadExactAsync(ManagedQuicStream stream, int length, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[length];
        int filled = 0;
        while (filled < length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(filled), cancellationToken);
            if (read == 0)
            {
                Assert.Fail("The stream ended after " + filled + " of " + length + " bytes.");
            }

            filled += read;
        }

        return buffer;
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}
