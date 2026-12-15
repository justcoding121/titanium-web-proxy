#pragma warning disable CA1416 // The test names the BCL stream type. It does not open a platform listener.
using System;
using System.Net;
using System.Net.Quic;
using System.Net.Sockets;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic.UdpOffload;

namespace Titanium.Quic.Tests;

/// <summary>The Linux wire path: a coalescing read (UDP_GRO) that cuts a run into its datagrams, and the path-MTU search a live connection runs after its handshake.</summary>
[TestClass]
public sealed class QuicLinuxWireTests
{
    private static bool OffloadOn => OperatingSystem.IsLinux() && UdpOffloadBatch.IsEnabled;

    // The path-MTU search runs on Linux with the offload on, on Windows with the send offload on, and on macOS over the ordinary socket. Everywhere else, and with TITANIUM_UDP_OFFLOAD=0, the path stays at 1200.
    private static bool PathSearchOn => OffloadOn || (OperatingSystem.IsWindows() && UdpOffloadBatch.WindowsSendEnabled(AddressFamily.InterNetwork)) || (OperatingSystem.IsMacOS() && UdpOffloadBatch.MacOsPathSearchEnabled(UdpSocketTransport.ProbeCeiling, AddressFamily.InterNetwork));

    [TestMethod]
    public async Task AReadThatCoalescesHandsBackEveryDatagramOfARunInOrder()
    {
        if (!OffloadOn || !UdpOffloadBatch.GroSupported)
        {
            using var plain = new UdpSocketTransport();
            Assert.IsFalse(plain.EnableReceiveOffload());
            return;
        }

        using var sender = new UdpSocketTransport();
        using var receiver = new UdpSocketTransport();
        Assert.IsTrue(receiver.EnableReceiveOffload(immediately: true));
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // Three runs of equal-sized datagrams with a shorter last one, then a lone datagram of another size. Whether the kernel merged a run into
        // one read or not, the reader must see each datagram, in order, with the source it came from.
        int[][] runs = [[1472, 1472, 1472, 1472, 600], [1200, 1200, 1200, 50], [1476, 1476, 1476, 1476, 1476, 1476, 1476, 90]];
        var expected = new System.Collections.Generic.List<byte[]>();
        int seed = 0;
        foreach (int[] run in runs)
        {
            var datagrams = new ReadOnlyMemory<byte>[run.Length];
            for (int i = 0; i < run.Length; i++)
            {
                byte[] bytes = new byte[run[i]];
                for (int j = 0; j < bytes.Length; j++)
                {
                    bytes[j] = (byte)(seed + (i * 13) + j);
                }

                datagrams[i] = bytes;
                expected.Add(bytes);
            }

            seed += 31;
            await sender.SendBatchAsync(datagrams, receiver.LocalEndpoint, cancel.Token);
        }

        byte[] lone = new byte[333];
        new Random(7).NextBytes(lone);
        expected.Add(lone);
        await sender.SendAsync(lone, receiver.LocalEndpoint, cancel.Token);

        byte[] buffer = new byte[65536];
        int seen = 0;
        while (seen < expected.Count)
        {
            // The first datagram of each wake comes from the awaited read and the rest from the queued read, which is how the listener takes them.
            UdpReceived first = await receiver.ReceiveAsync(buffer, cancel.Token);
            CollectionAssert.AreEqual(expected[seen], buffer.AsSpan(0, first.Count).ToArray(), "datagram " + seen);
            Assert.AreEqual(sender.LocalEndpoint, first.Remote);
            seen++;
            while (seen < expected.Count)
            {
                int queued = receiver.ReceiveQueued(5);
                if (queued == 0)
                {
                    break;
                }

                Assert.IsTrue(queued <= 5);
                for (int i = 0; i < queued; i++)
                {
                    CollectionAssert.AreEqual(expected[seen], receiver.QueuedDatagram(i).ToArray(), "datagram " + seen);
                    Assert.AreEqual(sender.LocalEndpoint, receiver.QueuedRemote(i));
                    seen++;
                }

                receiver.ReleaseQueued();
            }
        }

        Assert.AreEqual(expected.Count, seen);
        Assert.IsFalse(receiver.DatagramPending);
    }

    [TestMethod]
    public async Task ACoalescingReadWaitsForADatagramAndStopsWhenCancelled()
    {
        if (!OffloadOn || !UdpOffloadBatch.GroSupported)
        {
            return;
        }

        using var sender = new UdpSocketTransport();
        using var receiver = new UdpSocketTransport();
        Assert.IsTrue(receiver.EnableReceiveOffload(immediately: true));
        byte[] buffer = new byte[2048];
        using (var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(100)))
        {
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () => await receiver.ReceiveAsync(buffer, stop.Token));
        }

        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        ValueTask<UdpReceived> waiting = receiver.ReceiveAsync(buffer, cancel.Token);
        Assert.IsFalse(waiting.IsCompleted);
        await sender.SendAsync(new byte[] { 4, 5, 6 }, receiver.LocalEndpoint, cancel.Token);
        UdpReceived got = await waiting;
        Assert.AreEqual(3, got.Count);
        Assert.AreEqual(6, buffer[2]);
        Assert.AreEqual(0, receiver.ReceiveQueued(8));
    }

    [TestMethod]
    public async Task TheCoalescingReadStartsOnBulkTrafficAndNotOnAShortExchange()
    {
        using var sender = new UdpSocketTransport();
        using var receiver = new UdpSocketTransport();
        bool available = OffloadOn && UdpOffloadBatch.GroSupported;
        Assert.AreEqual(available, receiver.EnableReceiveOffload());
        Assert.IsFalse(receiver.ReceiveOffloadActive);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        byte[] buffer = new byte[65536];

        // A short exchange and a few full-size datagrams, as a handshake has, leave the plain read in place.
        for (int i = 0; i < 40; i++)
        {
            await sender.SendAsync(new byte[100], receiver.LocalEndpoint, cancel.Token);
            Assert.AreEqual(100, (await receiver.ReceiveAsync(buffer, cancel.Token)).Count);
        }

        for (int i = 0; i < 4; i++)
        {
            await sender.SendAsync(new byte[1200], receiver.LocalEndpoint, cancel.Token);
            Assert.AreEqual(1200, (await receiver.ReceiveAsync(buffer, cancel.Token)).Count);
        }

        Assert.IsFalse(receiver.ReceiveOffloadActive);

        // A run of full-size datagrams starts it, and every datagram still arrives whole and in order.
        // Three bursts of twenty, so a small default receive buffer does not drop any.
        for (int burst = 0; burst < 3; burst++)
        {
            for (int i = burst * 20; i < (burst + 1) * 20; i++)
            {
                byte[] datagram = new byte[1200 + (i % 3)];
                datagram[0] = (byte)i;
                datagram[^1] = (byte)(i + 1);
                await sender.SendAsync(datagram, receiver.LocalEndpoint, cancel.Token);
            }

            for (int i = burst * 20; i < (burst + 1) * 20; i++)
            {
                UdpReceived got = await receiver.ReceiveAsync(buffer, cancel.Token);
                Assert.AreEqual(1200 + (i % 3), got.Count, "datagram " + i);
                Assert.AreEqual((byte)i, buffer[0]);
                Assert.AreEqual((byte)(i + 1), buffer[got.Count - 1]);
            }
        }

        Assert.AreEqual(available, receiver.ReceiveOffloadActive);
    }

    [TestMethod]
    public async Task ALiveConnectionRaisesItsDatagramSizeToTheCapWhereTheOffloadIsOn()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
            }),
        });
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions { TargetHost = "localhost", RemoteCertificateValidationCallback = QuicTestCertificates.Accept },
        }, cancel.Token);
        await using ManagedQuicConnection server = await accepted;
        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await outbound.WriteAsync(new byte[] { 1 }, cancel.Token);
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);

        // The search runs on the acknowledgements of a live connection, so move some data both ways while it does.
        byte[] chunk = new byte[8 * 1024];
        byte[] sink = new byte[64 * 1024];
        Task drain = Task.Run(async () =>
        {
            while (await inbound.ReadAsync(sink, cancel.Token) > 0)
            {
            }
        }, cancel.Token);

        // Eight rounds of 64 KiB, each followed by a short wait, so the acknowledgements that drive the search have time to come back.
        // The loop watches BOTH peers: the two searches are independent, so a client that has reached its ceiling says nothing
        // about the server, which can still be one probe behind. Exiting on the client alone made the server assertion below a
        // race that a loaded runner lost (server at 1475 against the 1476 ceiling), so the wait is on the end state both peers
        // have to reach.
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        int rounds = 0;
        while (rounds < 8 || (PathSearchOn && DateTime.UtcNow < deadline && rounds < 64
            && (client.PathMtu < UdpSocketTransport.ProbeCeiling || server.PathMtu < UdpSocketTransport.ProbeCeiling)))
        {
            for (int i = 0; i < 8; i++)
            {
                await outbound.WriteAsync(chunk, cancel.Token);
            }

            await Task.Delay(20, cancel.Token);
            rounds++;
        }

        if (PathSearchOn)
        {
            Assert.AreEqual(int.Parse("1476"), client.PathMtu, "client ceiling after " + rounds + " rounds");
            Assert.AreEqual(UdpSocketTransport.ProbeCeiling, client.PathMtu, "client after " + rounds + " rounds");
            Assert.AreEqual(UdpSocketTransport.ProbeCeiling, server.PathMtu, "server after " + rounds + " rounds");
        }
        else
        {
            Assert.AreEqual(QuicPathMtu.Base, client.PathMtu);
            Assert.AreEqual(QuicPathMtu.Base, server.PathMtu);
        }

        await outbound.CompleteWritesAsync(cancel.Token);
        await drain;
    }

    [TestMethod]
    public async Task ACoalescingReadOverIPv6HandsBackEveryDatagramOfARun()
    {
        // The listener's offload runs over whatever family it bound. IPv6 loopback is what the inbound h1c-h3/h2c-h3 legs answer on, so a run of
        // full-size datagrams must coalesce and cut back to the same datagrams, with the sixteen-byte IPv6 source on each one.
        using var sender = new UdpSocketTransport(new IPEndPoint(IPAddress.IPv6Loopback, 0));
        using var receiver = new UdpSocketTransport(new IPEndPoint(IPAddress.IPv6Loopback, 0));
        bool available = OffloadOn && UdpOffloadBatch.GroEnabled(AddressFamily.InterNetworkV6);
        Assert.AreEqual(available, receiver.EnableReceiveOffload(immediately: true));
        if (!available)
        {
            return;
        }

        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        int[][] runs = [[1400, 1400, 1400, 1400, 600], [1400, 1400, 58]];
        var expected = new System.Collections.Generic.List<byte[]>();
        int seed = 0;
        foreach (int[] run in runs)
        {
            var datagrams = new ReadOnlyMemory<byte>[run.Length];
            for (int i = 0; i < run.Length; i++)
            {
                byte[] bytes = new byte[run[i]];
                for (int j = 0; j < bytes.Length; j++)
                {
                    bytes[j] = (byte)(seed + (i * 11) + j);
                }

                datagrams[i] = bytes;
                expected.Add(bytes);
            }

            seed += 29;
            await sender.SendBatchAsync(datagrams, receiver.LocalEndpoint, cancel.Token);
        }

        byte[] buffer = new byte[65536];
        int seen = 0;
        while (seen < expected.Count)
        {
            UdpReceived first = await receiver.ReceiveAsync(buffer, cancel.Token);
            CollectionAssert.AreEqual(expected[seen], buffer.AsSpan(0, first.Count).ToArray(), "datagram " + seen);
            Assert.AreEqual(IPAddress.IPv6Loopback, first.Remote.Address);
            seen++;
            while (seen < expected.Count)
            {
                int queued = receiver.ReceiveQueued(5);
                if (queued == 0)
                {
                    break;
                }

                for (int i = 0; i < queued; i++)
                {
                    CollectionAssert.AreEqual(expected[seen], receiver.QueuedDatagram(i).ToArray(), "queued datagram " + seen);
                    IPEndPoint remote = receiver.QueuedRemote(i);
                    Assert.AreEqual(IPAddress.IPv6Loopback, remote.Address, "queued source of " + seen);
                    Assert.AreEqual(sender.LocalEndpoint.Port, remote.Port);
                    seen++;
                }

                receiver.ReleaseQueued();
            }
        }

        Assert.AreEqual(expected.Count, seen);
        Assert.IsTrue(receiver.ReceiveOffloadActive);
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}
