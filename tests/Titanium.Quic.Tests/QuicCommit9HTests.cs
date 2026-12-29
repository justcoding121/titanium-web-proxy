#pragma warning disable CA1416
using System;
using System.Buffers;
using System.Net;
using System.Net.Quic;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic.UdpOffload;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicCommit9HTests
{
    [TestMethod]
    public void StreamCredit_SmallLimitEmitsImmediately_LargeLimitBatchesUntilQuarterOrHalfWindow()
    {
        Assert.IsFalse(QuicFlow.ShouldAdvertiseStreams(100, 0, 100, 0));
        Assert.IsTrue(QuicFlow.ShouldAdvertiseStreams(1, 1, 1, 1));
        Assert.IsTrue(QuicFlow.ShouldAdvertiseStreams(3, 1, 3, 1));
        Assert.IsFalse(QuicFlow.ShouldAdvertiseStreams(100, 24, 100, 24));
        Assert.IsTrue(QuicFlow.ShouldAdvertiseStreams(100, 25, 100, 25));
        Assert.IsTrue(QuicFlow.ShouldAdvertiseStreams(100, 1, 100, 50));
        Assert.IsFalse(QuicFlow.ShouldAdvertiseStreams(100, 1, 100, 49));

        var small = ServerFlow(2);
        RetirePeer(small, 0);
        Assert.IsTrue(small.TryPeekMaxStreams(out bool smallUni, out ulong smallLimit));
        Assert.IsFalse(smallUni);
        Assert.AreEqual(3UL, smallLimit);

        var large = ServerFlow(100);
        for (int i = 0; i < 24; i++)
        {
            RetirePeer(large, (ulong)(i * 4));
            Assert.IsFalse(large.TryPeekMaxStreams(out _, out _), "request {0} must stay batched", i);
        }

        RetirePeer(large, 96);
        Assert.IsTrue(large.TryPeekMaxStreams(out bool batchedUni, out ulong batched));
        Assert.IsFalse(batchedUni);
        Assert.AreEqual(125UL, batched);

        var half = ServerFlow(100);
        for (int i = 0; i < 50; i++)
        {
            Assert.IsTrue(half.AcceptStream((ulong)(i * 4), 0, [1], out _, fin: true));
        }

        Assert.AreEqual(1, half.Queue(0, [2], out _));
        half.NoteLocalSendClosed(0);
        Assert.IsTrue(half.TryPeekMaxStreams(out _, out ulong halfLimit));
        Assert.AreEqual(101UL, halfLimit);

        var capped = ServerFlow(QuicFrameReader.MaxStreamsLimit);
        RetirePeer(capped, 0);
        Assert.IsFalse(capped.TryPeekMaxStreams(out _, out _), "a limit already at the cap does not grow");
        Assert.IsTrue(capped.AcceptStream(2, 0, [1], out _, fin: true));
        Assert.AreEqual(1, capped.Queue(2, [2], out _));
        capped.NoteLocalSendClosed(2);
        Assert.IsFalse(capped.TryPeekMaxStreams(out _, out _));
    }

    [TestMethod]
    public void ListenerDefersStandaloneAckWhenAStreamIsWaitingBelowTheBurst()
    {
        int deferLimit = ManagedQuicListener.StandaloneAckDeferLimit;
        Assert.AreEqual(2, deferLimit);
        Assert.IsTrue(ManagedQuicListener.DeferStandaloneAckFlush(streamsWaiting: true, awaitingAck: 1));
        Assert.IsFalse(ManagedQuicListener.DeferStandaloneAckFlush(streamsWaiting: true, awaitingAck: 2));
        Assert.IsFalse(ManagedQuicListener.DeferStandaloneAckFlush(streamsWaiting: true, awaitingAck: 7));
        Assert.IsFalse(ManagedQuicListener.DeferStandaloneAckFlush(streamsWaiting: true, awaitingAck: 8));
        Assert.IsFalse(ManagedQuicListener.DeferStandaloneAckFlush(streamsWaiting: false, awaitingAck: 2));
        Assert.IsFalse(ManagedQuicListener.DeferStandaloneAckFlush(streamsWaiting: false, awaitingAck: 8));
        Assert.IsFalse(ManagedQuicListener.DeferStandaloneAckFlush(streamsWaiting: true, awaitingAck: 1, uploadFlowActive: true));
        Assert.IsFalse(ManagedQuicListener.DeferStandaloneAckFlush(streamsWaiting: true, awaitingAck: 1, sendRoomOpened: true));
    }

    [TestMethod]
    public void LinuxUdp_TryAddress_PacksIpv4AndIpv6WithoutACopy()
    {
        Assert.IsTrue(LinuxUdp.TryAddress(new IPEndPoint(IPAddress.Parse("127.0.0.1"), 443), out LinuxUdp.SockAddr v4, out int v4Length));
        Assert.AreEqual(LinuxUdp.AddressLengthV4, v4Length);
        Assert.AreEqual((ushort)LinuxUdp.FamilyInet, v4.Family);
        Assert.AreEqual(unchecked((ushort)((443 >> 8) | (443 << 8))), v4.Port);
        Assert.AreEqual(127u | (1u << 24), v4.Address);

        Assert.IsTrue(LinuxUdp.TryAddress(new IPEndPoint(IPAddress.IPv6Loopback, 443), out LinuxUdp.SockAddr v6, out int v6Length));
        Assert.AreEqual(LinuxUdp.AddressLengthV6, v6Length);
        Assert.AreEqual((ushort)LinuxUdp.FamilyInet6, v6.Family);
        Span<byte> raw = stackalloc byte[16];
        v6.Sixteen(raw);
        Assert.AreEqual(1, raw[15]);
        Assert.AreEqual(0, raw[0]);
    }

    [TestMethod]
    public void EndpointFor_Ipv4MappedAddress_ReusesTheSameEndpoint()
    {
        using var transport = new UdpSocketTransport();
        Span<byte> mapped = stackalloc byte[16];
        mapped[10] = 0xFF;
        mapped[11] = 0xFF;
        mapped[12] = 127;
        mapped[15] = 1;

        IPEndPoint first = transport.EndpointFor(mapped, 443);
        IPEndPoint second = transport.EndpointFor(mapped, 443);
        Assert.AreSame(first, second);
        Assert.AreEqual(AddressFamily.InterNetworkV6, first.AddressFamily);
        Assert.AreEqual(IPAddress.Parse("::ffff:127.0.0.1"), first.Address);
        Assert.AreEqual(443, first.Port);

        Span<byte> realV6 = stackalloc byte[16];
        realV6[15] = 1;
        IPEndPoint v6 = transport.EndpointFor(realV6, 443);
        IPEndPoint v6Again = transport.EndpointFor(realV6, 443);
        Assert.AreSame(v6, v6Again);
        IPEndPoint otherPort = transport.EndpointFor(realV6, 444);
        Assert.AreEqual(444, otherPort.Port);
        Assert.AreNotSame(v6, otherPort);
        Assert.AreEqual(AddressFamily.InterNetworkV6, otherPort.AddressFamily);
        Assert.AreEqual(AddressFamily.InterNetworkV6, v6.AddressFamily);
        Assert.AreEqual(IPAddress.IPv6Loopback, v6.Address);
        Assert.AreNotSame(first, v6);

        _ = GC.GetAllocatedBytesForCurrentThread();
        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.AreSame(v6, transport.EndpointFor(realV6, 443));
        Assert.AreSame(v6, transport.EndpointFor(realV6, 443));
        Assert.AreEqual(0, GC.GetAllocatedBytesForCurrentThread() - before);
        IPEndPoint mappedAgain = transport.EndpointFor(mapped, 443);
        Assert.AreEqual(first.Address, mappedAgain.Address);
        Assert.AreEqual(443, mappedAgain.Port);

        Span<byte> v4 = stackalloc byte[4];
        v4[0] = 127;
        v4[3] = 1;
        IPEndPoint plain = transport.EndpointFor(v4, 80);
        Assert.AreSame(plain, transport.EndpointFor(v4, 80));
        Assert.AreEqual(AddressFamily.InterNetwork, plain.AddressFamily);

        Span<byte> nonZeroPrefix = stackalloc byte[16];
        nonZeroPrefix[0] = 0x20;
        nonZeroPrefix[15] = 1;
        IPEndPoint prefixed = transport.EndpointFor(nonZeroPrefix, 443);
        Assert.AreEqual(AddressFamily.InterNetworkV6, prefixed.AddressFamily);
        Assert.AreSame(prefixed, transport.EndpointFor(nonZeroPrefix, 443));
    }

    [TestMethod]
    public void ServerSessionsLeaveCoalesceWritesOffAndClientsTurnItOn()
    {
        using var transport = new UdpSocketTransport();
        var remote = new IPEndPoint(IPAddress.Loopback, 9);
        var core = new QuicConnectionCore();
        var server = new QuicConnectionSession(core, transport, transport.LocalEndpoint, remote, ownsTransport: false);
        Assert.IsFalse(server.CoalesceWrites, "a server session does not pack responses into one actor turn");
        server.Dispose();

        using var clientTransport = new UdpSocketTransport();
        var clientCore = new QuicConnectionCore();
        var client = new QuicConnectionSession(clientCore, clientTransport, clientTransport.LocalEndpoint, remote, ownsTransport: false);
        client.StartClientLoop();
        Assert.IsTrue(client.CoalesceWrites);
        client.Dispose();
    }

    [TestMethod]
    public void SendAndScheduleFlushQueuesBeforeTheFlushAndLeavesAFailedQueueWritable()
    {
        using var transport = new UdpSocketTransport();
        var remote = new IPEndPoint(IPAddress.Loopback, 9);
        var core = new QuicConnectionCore();
        var session = new QuicConnectionSession(core, transport, transport.LocalEndpoint, remote, ownsTransport: false);
        var unopened = session.RentStream(0, QuicStreamType.Bidirectional);
        var rejected = Assert.ThrowsExactly<QuicException>(() =>
            unopened.WriteAsync(new byte[] { 9 }, completeWrites: true).AsTask().GetAwaiter().GetResult());
        Assert.AreEqual(QuicError.InternalError, rejected.QuicError);
        session.Close(1);
        var stream = session.RentStream(4, QuicStreamType.Bidirectional);
        Assert.ThrowsExactly<QuicException>(() =>
            stream.WriteAsync(new byte[] { 1, 2, 3 }, completeWrites: true).AsTask().GetAwaiter().GetResult());
        Assert.ThrowsExactly<QuicException>(() =>
            stream.WriteAsync(ReadOnlyMemory<byte>.Empty, completeWrites: true).AsTask().GetAwaiter().GetResult());
        session.Dispose();

        using X509Certificate2 certificate = Certificate();
        var clientCore = new QuicConnectionCore();
        using var serverCore = new QuicConnectionCore();
        Connect(clientCore, serverCore, certificate);
        var sink = new CountingTransport();
        var live = new QuicConnectionSession(clientCore, sink, sink.LocalEndpoint, remote, ownsTransport: false);
        var outbound = live.RentStream(0, QuicStreamType.Bidirectional);
        ReadOnlyMemory<byte> payload = new byte[] { 9, 8, 7, 6 };
        outbound.WriteAsync(payload, completeWrites: false).AsTask().GetAwaiter().GetResult();
        outbound.WriteAsync(payload, completeWrites: true).AsTask().GetAwaiter().GetResult();
        outbound.WriteAsync(ReadOnlyMemory<byte>.Empty, completeWrites: true).AsTask().GetAwaiter().GetResult();
        Assert.ThrowsExactly<QuicException>(() =>
            outbound.WriteAsync(payload, completeWrites: false).AsTask().GetAwaiter().GetResult());
        Assert.IsTrue(sink.Sends > 0);
        live.Dispose();
    }

    [TestMethod]
    public void AThrowingSendAndADelayedSendStillQueueTheStream()
    {
        using X509Certificate2 certificate = Certificate();
        var remote = new IPEndPoint(IPAddress.Parse("10.0.0.2"), 50000);
        var clientCore = new QuicConnectionCore();
        using var serverCore = new QuicConnectionCore();
        Connect(clientCore, serverCore, certificate);
        var throwing = new ModeTransport(throwOnSend: true, gate: null);
        var failed = new QuicConnectionSession(clientCore, throwing, throwing.LocalEndpoint, remote, ownsTransport: false);
        var rejected = failed.RentStream(0, QuicStreamType.Bidirectional);
        Assert.ThrowsExactly<System.IO.IOException>(() =>
            rejected.WriteAsync(new byte[] { 1, 2, 3, 4 }, completeWrites: false).AsTask().GetAwaiter().GetResult());
        failed.Dispose();

        var clientCore2 = new QuicConnectionCore();
        using var serverCore2 = new QuicConnectionCore();
        Connect(clientCore2, serverCore2, certificate);
        var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delaying = new ModeTransport(throwOnSend: false, gate);
        var live = new QuicConnectionSession(clientCore2, delaying, delaying.LocalEndpoint, remote, ownsTransport: false);
        var stream = live.RentStream(0, QuicStreamType.Bidirectional);
        stream.WriteAsync(new byte[] { 1, 2, 3, 4 }, completeWrites: false).AsTask().GetAwaiter().GetResult();
        gate.TrySetResult(4);
        live.Dispose();
    }

    [TestMethod]
    public void ALargeSendCopiesOutsideTheGateAndAClosedSendReturnsTheBuffer()
    {
        using X509Certificate2 certificate = Certificate();
        var clientCore = new QuicConnectionCore();
        using var serverCore = new QuicConnectionCore();
        Connect(clientCore, serverCore, certificate);
        byte[] fin = ArrayPool<byte>.Shared.Rent(4);
        Assert.AreEqual(0, clientCore.SendStreamOwned(4, fin, 0, completeWrites: true));

        var remote = new IPEndPoint(IPAddress.Loopback, 9);
        var sink = new CountingTransport();
        var live = new QuicConnectionSession(clientCore, sink, sink.LocalEndpoint, remote, ownsTransport: false);
        var payload = new byte[5000];
        payload[0] = 9;
        payload[^1] = 8;
        live.Send(0, payload);
        live.Send(0, new byte[] { 1, 2, 3 }, completeWrites: false);
        live.Send(0, payload, completeWrites: false);
        var outbound = live.RentStream(0, QuicStreamType.Bidirectional);
        Assert.IsTrue(outbound.StreamCreditTight((long)(QuicFlow.ReceiveWindowBytes / 2)));
        live.Close(0);
        Assert.ThrowsExactly<QuicException>(() => live.Send(0, payload));
        Assert.ThrowsExactly<QuicException>(() => live.Send(0, payload, completeWrites: true));
        bool completed = false;
        ulong written = 0;
        Assert.ThrowsExactly<QuicException>(() =>
            live.SendAndScheduleFlush(0, payload, completeWrites: false, ref completed, ref written));
        live.Dispose();
    }

    private static QuicFlow ServerFlow(ulong bidi)
    {
        var flow = new QuicFlow();
        var parameters = new QuicTransportParameters
        {
            InitialMaxData = 1 << 20,
            InitialMaxStreamDataBidiLocal = 1 << 20,
            InitialMaxStreamDataBidiRemote = 1 << 20,
            InitialMaxStreamDataUni = 1 << 20,
            InitialMaxStreamsBidi = bidi,
            InitialMaxStreamsUni = bidi,
        };
        flow.SetLocal(parameters, client: false);
        flow.SetPeer(parameters);
        return flow;
    }

    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly PathInfo Path = new([10, 0, 0, 1], 443, [10, 0, 0, 2], 50000);

    private static readonly byte[] ClientId = [0xC1, 0xC1, 0xC1, 0xC1];

    private static readonly byte[] ServerId = [0x51, 0x51, 0x51, 0x51];

    private static void Connect(QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate)
    {
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true));
        server.StartServer(ServerId, certificate, Parameters(client: false));
        byte[] buffer = new byte[16384];
        for (int i = 0; i < 16; i++)
        {
            int count = client.PollTransmit(Now, buffer, out PathInfo path);
            if (count > 0)
                server.HandleDatagram(Now, buffer.AsSpan(0, count), path);
            count = server.PollTransmit(Now, buffer, out path);
            if (count > 0)
                client.HandleDatagram(Now, buffer.AsSpan(0, count), path);
        }

        Assert.IsTrue(client.HandshakeComplete);
        Assert.IsTrue(server.HandshakeComplete);
    }

    private static byte[] Parameters(bool client)
    {
        var parameters = new QuicTransportParameters
        {
            InitialSourceConnectionId = client ? ClientId : ServerId,
            InitialMaxData = 1 << 20,
            InitialMaxStreamDataBidiLocal = 1 << 20,
            InitialMaxStreamDataBidiRemote = 1 << 20,
            InitialMaxStreamDataUni = 1 << 20,
            InitialMaxStreamsBidi = 4,
            InitialMaxStreamsUni = 4,
        };
        if (!client)
            parameters.OriginalDestinationConnectionId = ServerId;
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

    private sealed class ModeTransport : IUdpPacketTransport
    {
        private readonly bool _throwOnSend;
        private readonly TaskCompletionSource<int>? _gate;

        public ModeTransport(bool throwOnSend, TaskCompletionSource<int>? gate)
        {
            _throwOnSend = throwOnSend;
            _gate = gate;
        }

        public IPEndPoint LocalEndpoint { get; } = new(IPAddress.Parse("10.0.0.1"), 443);

        public int MaximumDatagramSize => 2048;

        public bool DatagramPending => false;

        public ValueTask<int> SendAsync(ReadOnlyMemory<byte> datagram, IPEndPoint destination, CancellationToken cancellationToken)
        {
            if (_throwOnSend)
                throw new System.IO.IOException("send failed");
            return new ValueTask<int>(_gate!.Task);
        }

        public ValueTask<int> SendBatchAsync(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint destination, CancellationToken cancellationToken)
        {
            if (_throwOnSend)
                throw new System.IO.IOException("send failed");
            return new ValueTask<int>(_gate!.Task);
        }

        public ValueTask<UdpReceived> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken) =>
            new(new UdpReceived(0, new IPEndPoint(IPAddress.Parse("10.0.0.2"), 50000)));

        public void Dispose()
        {
        }
    }

    private sealed class CountingTransport : IUdpPacketTransport
    {
        public int Sends;

        public IPEndPoint LocalEndpoint { get; } = new(IPAddress.Parse("10.0.0.1"), 443);

        public int MaximumDatagramSize => 2048;

        public bool DatagramPending => false;

        public ValueTask<int> SendAsync(ReadOnlyMemory<byte> datagram, IPEndPoint destination, CancellationToken cancellationToken)
        {
            Sends++;
            return ValueTask.FromResult(datagram.Length);
        }

        public ValueTask<int> SendBatchAsync(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint destination, CancellationToken cancellationToken)
        {
            Sends += datagrams.Length;
            return ValueTask.FromResult(datagrams.Length);
        }

        public ValueTask<UdpReceived> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken) =>
            new(new UdpReceived(0, new IPEndPoint(IPAddress.Parse("10.0.0.2"), 50000)));

        public void Dispose()
        {
        }
    }

    private static void RetirePeer(QuicFlow flow, ulong streamId)
    {
        Assert.IsTrue(flow.AcceptStream(streamId, 0, [1], out _, fin: true));
        Assert.AreEqual(1, flow.Queue(streamId, [2], out _));
        flow.NoteLocalSendClosed(streamId);
    }
}
#pragma warning restore CA1416
