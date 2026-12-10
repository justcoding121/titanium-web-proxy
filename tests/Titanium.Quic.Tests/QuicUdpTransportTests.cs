using System;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic.UdpOffload;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicUdpTransportTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly byte[] ClientId = [0xC1, 0xC1, 0xC1, 0xC1];

    private static readonly byte[] ServerId = [0x51, 0x51, 0x51, 0x51];

    [TestMethod]
    public async Task TwoLoopbackSocketsExchangeOneDatagram()
    {
        using var left = new UdpSocketTransport();
        using var right = new UdpSocketTransport();
        AssertEphemeral(left.LocalEndpoint.Port);
        AssertEphemeral(right.LocalEndpoint.Port);
        Assert.IsTrue(left.MaximumDatagramSize >= 1200);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        byte[] payload = [1, 2, 3, 4];
        byte[] buffer = new byte[2048];
        ValueTask<UdpReceived> pending = right.ReceiveAsync(buffer, cancel.Token);
        int sent = await left.SendAsync(payload, right.LocalEndpoint, cancel.Token);
        UdpReceived received = await pending;
        Assert.AreEqual(payload.Length, sent);
        Assert.AreEqual(payload.Length, received.Count);
        Assert.AreEqual(1, buffer[0]);
        Assert.AreEqual(4, buffer[3]);
        Assert.AreEqual(left.LocalEndpoint.Port, received.Remote.Port);
        Assert.AreEqual(IPAddress.Loopback, received.Remote.Address);

        // Not-ECT always works. A sender must never mark CE, so the guard rejects it rather
        // than depending on whether the handle happens to be privileged.
        Assert.IsTrue(left.TrySetEcn(0));
        Assert.IsFalse(left.TrySetEcn(3));
        Assert.IsFalse(left.TrySetEcn(4));
        Assert.IsTrue(left.TrySetEcn(0));
    }

    [TestMethod]
    public async Task BatchSizeFamilyAndAnOversizedDatagramAreEdges()
    {
        using var left = new UdpSocketTransport();
        using var right = new UdpSocketTransport();
        Assert.AreEqual(65507, left.MaximumDatagramSize);
        Assert.IsFalse(left.DatagramPending);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(
            () => left.SendAsync(new byte[left.MaximumDatagramSize + 1], right.LocalEndpoint, cancel.Token).AsTask());

        byte[] first = [9];
        byte[] second = [8, 7];
        ReadOnlyMemory<byte>[] batch = [first, second];
        byte[] firstBuffer = new byte[16];
        byte[] secondBuffer = new byte[16];
        ValueTask<UdpReceived> pendingFirst = right.ReceiveAsync(firstBuffer, cancel.Token);
        ValueTask<UdpReceived> pendingSecond = right.ReceiveAsync(secondBuffer, cancel.Token);
        int sent = await left.SendBatchAsync(batch, right.LocalEndpoint, cancel.Token);
        Assert.AreEqual(first.Length + second.Length, sent);
        UdpReceived gotFirst = await pendingFirst;
        UdpReceived gotSecond = await pendingSecond;
        Assert.AreEqual(first.Length, gotFirst.Count);
        Assert.AreEqual(second.Length, gotSecond.Count);
        Assert.AreEqual(0, await left.SendBatchAsync(ReadOnlyMemory<ReadOnlyMemory<byte>>.Empty, right.LocalEndpoint, cancel.Token));

        await left.SendAsync(first, right.LocalEndpoint, cancel.Token);
        // macOS loopback does not report the datagram on the same turn the send completes.
        var pendingDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(1);
        while (!right.DatagramPending && DateTime.UtcNow < pendingDeadline)
        {
            await Task.Delay(5);
        }

        Assert.IsTrue(right.DatagramPending);

        using var left6 = new UdpSocketTransport(new IPEndPoint(IPAddress.IPv6Loopback, 0));
        using var right6 = new UdpSocketTransport(new IPEndPoint(IPAddress.IPv6Loopback, 0));
        Assert.AreEqual(65527, left6.MaximumDatagramSize);
        byte[] payload = [5, 6];
        byte[] buffer = new byte[32];
        ValueTask<UdpReceived> pending = right6.ReceiveAsync(buffer, cancel.Token);
        int sent6 = await left6.SendAsync(payload, right6.LocalEndpoint, cancel.Token);
        UdpReceived got = await pending;
        Assert.AreEqual(payload.Length, sent6);
        Assert.AreEqual(payload.Length, got.Count);
        Assert.AreEqual(left6.LocalEndpoint.Port, got.Remote.Port);
        Assert.AreEqual(IPAddress.IPv6Loopback, got.Remote.Address);

        byte[] exact = new byte[left.MaximumDatagramSize];
        exact[0] = 1;
        exact[^1] = 2;
        try
        {
            Assert.AreEqual(exact.Length, await left.SendAsync(exact, right.LocalEndpoint, cancel.Token));
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.MessageSize)
        {
            // The property is the UDP protocol maximum. macOS loopback refuses a datagram
            // that large (EMSGSIZE) even with fragmentation allowed; 9216 is the size it sends.
            Assert.IsTrue(OperatingSystem.IsMacOS(), ex.SocketErrorCode + " " + ex.Message);
            byte[] fits = new byte[9216];
            Assert.AreEqual(fits.Length, await left.SendAsync(fits, right.LocalEndpoint, cancel.Token));
        }
        Assert.IsTrue(left6.TrySetEcn(0));
        left.Dispose();
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(
            () => left.SendAsync(first, right.LocalEndpoint, cancel.Token).AsTask());
    }

    [TestMethod]
    public async Task AnIPv6BatchArrivesAsSeparateDatagramsWithSixteenByteSources()
    {
        // The origin legs of h1c-h3 and h2c-h3 cross the IPv6 loopback. Every offload these tests exercise used to be gated on
        // AddressFamily.InterNetwork, so an IPv6 socket sent one datagram at a time and never drained a queued batch. This holds the batch send,
        // the queued read, and the sixteen-byte source address that IPv6 needs and IPv4 does not.
        using var left = new UdpSocketTransport(new IPEndPoint(IPAddress.IPv6Loopback, 0));
        using var right = new UdpSocketTransport(new IPEndPoint(IPAddress.IPv6Loopback, 0));
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        int[] sizes = [1200, 1200, 1200, 1200, 700, 58, 58];
        var payloads = new ReadOnlyMemory<byte>[sizes.Length];
        for (int i = 0; i < sizes.Length; i++)
        {
            var bytes = new byte[sizes[i]];
            for (int j = 0; j < bytes.Length; j++)
            {
                bytes[j] = (byte)((i * 37) + j);
            }

            payloads[i] = bytes;
        }

        int sent = await left.SendBatchAsync(payloads, right.LocalEndpoint, cancel.Token);
        Assert.AreEqual(System.Linq.Enumerable.Sum(sizes), sent);

        byte[] buffer = new byte[65536];
        int seen = 0;
        while (seen < sizes.Length)
        {
            UdpReceived first = await right.ReceiveAsync(buffer, cancel.Token);
            CollectionAssert.AreEqual(payloads[seen].ToArray(), buffer.AsSpan(0, first.Count).ToArray(), "datagram " + seen);
            Assert.AreEqual(IPAddress.IPv6Loopback, first.Remote.Address);
            Assert.AreEqual(AddressFamily.InterNetworkV6, first.Remote.AddressFamily);
            seen++;
            while (seen < sizes.Length)
            {
                int queued = right.ReceiveQueued(sizes.Length - seen);
                if (queued == 0)
                {
                    break;
                }

                for (int i = 0; i < queued; i++)
                {
                    ReadOnlySpan<byte> datagram = right.QueuedDatagram(i);
                    CollectionAssert.AreEqual(payloads[seen].ToArray(), datagram.ToArray(), "queued datagram " + seen);
                    IPEndPoint remote = right.QueuedRemote(i);
                    Assert.AreEqual(IPAddress.IPv6Loopback, remote.Address, "queued source of " + seen);
                    Assert.AreEqual(left.LocalEndpoint.Port, remote.Port);
                    seen++;
                }

                right.ReleaseQueued();
            }
        }

        Assert.AreEqual(sizes.Length, seen);
    }

    [TestMethod]
    public async Task ADatagramTheSocketAcceptsCompletesWithoutASendStateMachine()
    {
        // Windows IPv6 used to post every send through SendToAsync, so each datagram waited on an IOCP completion.
        // A send the kernel accepts, and a batch of them, must come back as a completed ValueTask on Windows and Linux.
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
        {
            return;
        }

        await AssertSendCompletes(new IPEndPoint(IPAddress.Loopback, 0));
        await AssertSendCompletes(new IPEndPoint(IPAddress.IPv6Loopback, 0));
    }

    private static async Task AssertSendCompletes(IPEndPoint local)
    {
        using var left = new UdpSocketTransport(local);
        using var right = new UdpSocketTransport(new IPEndPoint(local.Address, 0));
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        byte[] one = [1, 2];
        byte[] two = [3, 4, 5];
        ValueTask<int> single = left.SendAsync(one, right.LocalEndpoint, cancel.Token);
        Assert.IsTrue(single.IsCompletedSuccessfully, left.Family + " send queued a state machine");
        Assert.AreEqual(one.Length, await single);

        ReadOnlyMemory<byte>[] batch = [one, two, one];
        ValueTask<int> many = left.SendBatchAsync(batch, right.LocalEndpoint, cancel.Token);
        Assert.IsTrue(many.IsCompletedSuccessfully, left.Family + " batch queued a state machine");
        Assert.AreEqual(one.Length + two.Length + one.Length, await many);

        if (OperatingSystem.IsWindows() && left.Family == AddressFamily.InterNetworkV6)
        {
            Assert.AreEqual(0, left.PathProbeLimit, "the IPv6 cut send stays off");
        }
    }

    [TestMethod]
    public async Task AnIPv6SocketTakesTheSameOffloadAsAnIPv4One()
    {
        // The batch send, the segmented send, the queued read and UDP_GRO are family-neutral on Linux, so each runs a probe over its own loopback and an
        // IPv6 socket reports what its own round trip accepted. The path search has its own ceiling on IPv6: an IPv6 header is 40 bytes where IPv4's is
        // 20, so a 1500-byte path carries 1452 bytes of UDP payload. The Windows cut send is the one exception and stays IPv4 only: UDP_SEND_MSG_SIZE on
        // an IPv6 socket was measured on h1c-h3 at c=64 and stalled the cell, so it is not offered there.
        using var left = new UdpSocketTransport(new IPEndPoint(IPAddress.IPv6Loopback, 0));
        using var right = new UdpSocketTransport(new IPEndPoint(IPAddress.IPv6Loopback, 0));
        Assert.AreEqual(65527, left.MaximumDatagramSize);
        Assert.AreEqual(AddressFamily.InterNetworkV6, left.Family);
        bool linuxSend = OperatingSystem.IsLinux()
            && !string.Equals(Environment.GetEnvironmentVariable("TITANIUM_UDP_OFFLOAD"), "0", StringComparison.Ordinal)
            && UdpOffloadBatch.SendEnabled(AddressFamily.InterNetworkV6);
        // The Windows cut send is IPv4 only: UDP_SEND_MSG_SIZE on an IPv6 socket was measured on h1c-h3 at c=64 and stalled the cell, so the transport
        // does not take it there even though the probe accepts it, and no path search runs on that family on Windows.
        Assert.AreEqual(linuxSend, UdpOffloadBatch.SendEnabled(AddressFamily.InterNetworkV6));
        if (OperatingSystem.IsWindows())
        {
            Assert.AreEqual(0, left.PathProbeLimit);
        }

        Assert.AreEqual(UdpSocketTransport.ProbeCeiling, int.Parse("1476"));
        Assert.AreEqual(UdpSocketTransport.ProbeCeilingV6, int.Parse("1452"));
        Assert.IsTrue(left.MaximumDatagramSize > UdpSocketTransport.ProbeCeiling);

        // Linux runs the search over IPv6 too, at the IPv6 ceiling. Windows does not, because the cut send that pays for the search is IPv4 only there.
        bool searchOn = OperatingSystem.IsLinux() && UdpOffloadBatch.IsEnabled;
        Assert.AreEqual(searchOn ? UdpSocketTransport.ProbeCeilingV6 : 0, left.PathProbeLimit);
    }

    [TestMethod]
    public void InjectDeliversTheDatagramAndTheCallbackSeesTheReply()    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        var clientPath = new PathInfo([10, 0, 0, 1], 443, [10, 0, 0, 2], 50000);
        client.StartClient(clientPath, ClientId, ServerId, Parameters(client: true));
        server.StartServer(ServerId, certificate, Parameters(client: false));
        byte[] outbound = new byte[16384];
        int count = client.PollTransmit(Now, outbound, out _);
        Assert.IsTrue(count > 0);
        var virtualPath = new PathInfo([127, 0, 0, 1], 1, [127, 0, 0, 2], 2);
        var capture = new Capture();
        byte[] reply = new byte[16384];
        int replies = QuicDatagramInject.Deliver(server, Now, outbound.AsSpan(0, count), virtualPath, reply, ref capture);
        Assert.IsTrue(replies > 0);
        Assert.IsTrue(capture.Count > 0);
        Assert.IsTrue(capture.Length > 0);
        Assert.IsTrue(capture.Path.Equals(virtualPath));
        Assert.AreEqual(count, server.BytesReceived(virtualPath));
    }

    private static void AssertEphemeral(int port)
    {
        Assert.AreNotEqual(0, port);
        Assert.AreNotEqual(8000, port);
        Assert.AreNotEqual(8866, port);
        Assert.AreNotEqual(9080, port);
        Assert.AreNotEqual(9464, port);
    }

    private struct Capture : IQuicOutbound
    {
        public int Count;

        public int Length;

        public PathInfo Path;

        public void OnDatagram(ReadOnlySpan<byte> datagram, PathInfo path)
        {
            Count++;
            Length = datagram.Length;
            Path = path;
        }
    }

    private static byte[] Parameters(bool client)
    {
        var parameters = new QuicTransportParameters
        {
            InitialSourceConnectionId = client ? ClientId : ServerId,
            InitialMaxData = 1 << 20,
            InitialMaxStreamDataBidiLocal = 1 << 20,
            InitialMaxStreamDataBidiRemote = 1 << 20,
            InitialMaxStreamsBidi = 4,
            InitialMaxStreamsUni = 4,
        };
        if (!client)
        {
            parameters.OriginalDestinationConnectionId = ServerId;
        }

        byte[] buffer = new byte[512];
        int written = QuicTransportParametersCodec.Write(parameters, buffer);
        return buffer[..written];
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}
