#pragma warning disable CA1416 // QuicException is the BCL error type. These tests do not start the platform QUIC stack.
using System;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

/// <summary>
/// A parked read of at least one slab is copied straight into its buffer. These tests cover that handoff, a cancel that
/// wins the race, a partial fill that parks the next read without the connection gate, a FIN carried on the bulk read,
/// and large writes whose completions are posted together after the connection gate drops.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class QuicBulkHandoffTests
{
    [TestMethod]
    public async Task ParkedBulkReadIsCopiedInPlaceAndTheNextReadParksWithoutTheGate()
    {
        using X509Certificate2 certificate = Certificate();
        using var core = new QuicConnectionCore();
        core.StartServer(ServerId, certificate, Parameters(1 << 20));
        byte[] first = new byte[600];
        for (int i = 0; i < first.Length; i++)
        {
            first[i] = (byte)(i + 1);
        }

        Inject(core, 0, first);
        using var session = Session(core);
        var stream = new ManagedQuicStream(session, 0, QuicStreamType.Bidirectional);
        session.AddStream(stream);

        byte[] buffer = new byte[2048];
        ValueTask<int> read = stream.ReadAsync(buffer);
        Assert.IsFalse(read.IsCompleted, "a bulk read with nothing notified yet parks");
        Assert.IsTrue(stream.MayTakeBulkHandoff);
        Assert.IsFalse(stream.MayTakePrePulledRead, "a bulk destination must not take the small-read flag");

        ManagedQuicStream.ReadOp? handed;
        int count;
        object gate = Gate(session);
        lock (gate)
        {
            Assert.IsTrue(stream.TryBulkHandoff(out handed, out count, out _));
        }

        Assert.IsNotNull(handed);
        Assert.AreEqual(first.Length, count);
        handed.CompleteFromDelivery(count);
        Assert.AreEqual(first.Length, await read);
        CollectionAssert.AreEqual(first, buffer[..first.Length]);

        byte[] second = new byte[2048];
        ValueTask<int> parked;
        lock (gate)
        {
            Task<ValueTask<int>> park = Task.Run(() => stream.ReadAsync(second));
            Assert.IsTrue(park.Wait(TimeSpan.FromSeconds(5)), "the read after a short bulk handoff must park without the connection gate");
            parked = park.Result;
            Assert.IsFalse(parked.IsCompleted);
            Assert.IsTrue(stream.MayTakeBulkHandoff);
        }

        byte[] tail = [9, 8, 7, 6];
        Inject(core, (ulong)first.Length, tail, fin: true);
        lock (gate)
        {
            Assert.IsTrue(stream.TryBulkHandoff(out handed, out count, out _));
        }

        Assert.IsNotNull(handed);
        Assert.AreEqual(tail.Length, count);
        handed.CompleteFromDelivery(count);
        Assert.AreEqual(tail.Length, await parked);
        CollectionAssert.AreEqual(tail, second[..tail.Length]);
        Assert.AreEqual(0, await stream.ReadAsync(second), "the FIN is visible on the read that follows the last bytes");
        session.RetireStream(stream);
    }

    [TestMethod]
    public async Task ACancelledBulkReadBeatsTheHandoffAndLeavesTheBytesUnread()
    {
        using X509Certificate2 certificate = Certificate();
        using var core = new QuicConnectionCore();
        core.StartServer(ServerId, certificate, Parameters(1 << 20));
        Inject(core, 0, [1, 2, 3, 4]);
        using var session = Session(core);
        var stream = new ManagedQuicStream(session, 0, QuicStreamType.Bidirectional);
        session.AddStream(stream);

        using var readCancel = new CancellationTokenSource();
        ValueTask<int> parked = stream.ReadAsync(new byte[1024], readCancel.Token);
        Assert.IsTrue(stream.MayTakeBulkHandoff);
        readCancel.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () => await parked);
        Assert.IsFalse(stream.MayTakeBulkHandoff);

        object gate = Gate(session);
        lock (gate)
        {
            Assert.IsFalse(stream.TryBulkHandoff(out _, out _, out _), "a cancelled read is not a bulk handoff");
        }

        // The ring still holds the bytes: the handoff refused them, so the next read takes them.
        byte[] got = new byte[1024];
        ValueTask<int> again = stream.ReadAsync(got);
        Assert.IsTrue(stream.MayTakeBulkHandoff, "the replacement read parks for a handoff");
        lock (gate)
        {
            Assert.IsTrue(stream.TryBulkHandoff(out ManagedQuicStream.ReadOp? handed, out int count, out _));
            Assert.AreEqual(4, count);
            handed!.CompleteFromDelivery(count);
        }

        Assert.AreEqual(4, await again);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4 }, got[..4]);
        session.RetireStream(stream);
    }

    [TestMethod]
    public async Task AnEmptyBulkHandoffLeavesTheReadParked()
    {
        using X509Certificate2 certificate = Certificate();
        using var core = new QuicConnectionCore();
        core.StartServer(ServerId, certificate, Parameters(1 << 20));
        using var session = Session(core);
        var stream = new ManagedQuicStream(session, 0, QuicStreamType.Bidirectional);
        session.AddStream(stream);

        ValueTask<int> parked = stream.ReadAsync(new byte[1024]);
        Assert.IsFalse(parked.IsCompleted);
        object gate = Gate(session);
        lock (gate)
        {
            Assert.IsTrue(stream.TryBulkHandoff(out ManagedQuicStream.ReadOp? handed, out int count, out bool extended));
            Assert.IsNull(handed, "no bytes and no FIN keeps the read parked");
            Assert.AreEqual(0, count);
            Assert.IsFalse(extended);
        }

        Assert.IsFalse(parked.IsCompleted);
        Assert.IsTrue(stream.MayTakeBulkHandoff);
        Inject(core, 0, [5, 6], fin: true);
        lock (gate)
        {
            Assert.IsTrue(stream.TryBulkHandoff(out ManagedQuicStream.ReadOp? handed, out int count, out _));
            Assert.AreEqual(2, count);
            handed!.CompleteFromDelivery(count);
        }

        byte[] got = new byte[2];
        Assert.AreEqual(2, await parked);
        session.RetireStream(stream);
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task ACancelledFlushFinishesTheDeferredBulkRead()
    {
        using X509Certificate2 certificate = Certificate();
        using var core = new QuicConnectionCore();
        core.StartServer(ServerId, certificate, Parameters(1 << 20));
        byte[] payload = new byte[600];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i + 1);
        }

        Inject(core, 0, payload);
        using var session = Session(core);
        var stream = new ManagedQuicStream(session, 0, QuicStreamType.Bidirectional);
        session.AddStream(stream);

        byte[] buffer = new byte[2048];
        ValueTask<int> read = stream.ReadAsync(buffer);
        Assert.IsFalse(read.IsCompleted, "a bulk read with nothing notified yet parks");
        Assert.IsTrue(stream.MayTakeBulkHandoff);

        var queue = new ManagedQuicListener.ShortHeaderQueue { Session = session };
        try
        {
            // The drain defers the parked bulk read instead of copying it in this pass.
            session.CollectInbound(queue.DeferredBulk, queue.PendingNotify, queue.PendingDirect);
            Assert.AreEqual(1, queue.DeferredBulk.Count, "the parked bulk read is deferred to the end of the drain");
            Assert.AreEqual(1, BulkDeferred(stream), "the stream is marked as deferred");

            // Claim the drain slot as a running drain would, then end it through the cancelled-flush path.
            typeof(ManagedQuicListener.ShortHeaderQueue)
                .GetField("_running", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(queue, 1);

            MethodInfo drainAfterFlush = typeof(ManagedQuicListener)
                .GetMethod("DrainAfterFlush", BindingFlags.NonPublic | BindingFlags.Static)!;
            drainAfterFlush.Invoke(null, [queue, new byte[queue.Batch.Length][], 0, ValueTask.FromCanceled(new CancellationToken(canceled: true))]);

            Assert.AreEqual(0, queue.DeferredBulk.Count, "the cancelled drain finished its deferred bulk list");
            Assert.AreEqual(0, BulkDeferred(stream), "the deferred flag is cleared");

            int count = await read.AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.AreEqual(payload.Length, count);
            CollectionAssert.AreEqual(payload, buffer[..payload.Length]);
        }
        finally
        {
            queue.Close();
            session.RetireStream(stream);
        }
    }

    private static int BulkDeferred(ManagedQuicStream stream) =>
        (int)typeof(ManagedQuicStream)
            .GetField("_bulkDeferred", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(stream)!;

    [TestMethod]
    [Timeout(20000)]
    public async Task TwoLargeWritesCompleteAfterTheGateAndEveryByteArrives()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, cancel.Token);
        listener.AdvertisedBidirectionalStreams = 4;
        await using ManagedQuicConnection client = await Connect(listener, cancel.Token);
        await using ManagedQuicConnection server = await listener.AcceptConnectionAsync(cancel.Token);

        byte[] left = new byte[4096];
        byte[] right = new byte[4096];
        for (int i = 0; i < left.Length; i++)
        {
            left[i] = (byte)i;
            right[i] = (byte)(255 - (i & 255));
        }

        ManagedQuicStream outboundLeft = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        ManagedQuicStream outboundRight = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        ValueTask first = outboundLeft.WriteAsync(left, cancel.Token);
        ValueTask second = outboundRight.WriteAsync(right, cancel.Token);
        await first;
        await second;

        ManagedQuicStream inboundLeft = await server.AcceptPeerInitiatedStreamAsync(cancel.Token);
        ManagedQuicStream inboundRight = await server.AcceptPeerInitiatedStreamAsync(cancel.Token);
        byte[] gotLeft = new byte[left.Length];
        byte[] gotRight = new byte[right.Length];
        Assert.AreEqual(left.Length, await ReadAll(inboundLeft, gotLeft, cancel.Token));
        Assert.AreEqual(right.Length, await ReadAll(inboundRight, gotRight, cancel.Token));
        CollectionAssert.AreEqual(left, gotLeft);
        CollectionAssert.AreEqual(right, gotRight);
        await outboundLeft.DisposeAsync();
        await outboundRight.DisposeAsync();
        await inboundLeft.DisposeAsync();
        await inboundRight.DisposeAsync();
    }

    private static async Task<int> ReadAll(ManagedQuicStream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        int filled = 0;
        while (filled < buffer.Length)
        {
            int count = await stream.ReadAsync(buffer.AsMemory(filled), cancellationToken);
            if (count == 0)
            {
                break;
            }

            filled += count;
        }

        return filled;
    }

    private static QuicConnectionSession Session(QuicConnectionCore core)
    {
        var transport = new NullTransport();
        return new QuicConnectionSession(
            core,
            transport,
            new IPEndPoint(IPAddress.Loopback, 5000),
            new IPEndPoint(IPAddress.Loopback, 5001),
            ownsTransport: false);
    }

    private static object Gate(QuicConnectionSession session) =>
        typeof(QuicConnectionSession).GetField("_gate", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(session)!;

    private static void Inject(QuicConnectionCore server, ulong offset, byte[] data, bool fin = false)
    {
        Span<byte> frame = stackalloc byte[64 + data.Length];
        var stream = new QuicFrame
        {
            Kind = QuicFrameKind.Stream,
            StreamId = 0,
            Offset = offset,
            HasLength = true,
            Fin = fin,
            Data = data,
        };
        int written = QuicFrameWriter.Write(in stream, default, frame);
        server.InjectApplicationPayload(frame[..written]);
        Assert.IsFalse(server.IsClosed, "inject closed the connection: 0x" + server.CloseError.ToString("x"));
    }

    private static async Task<ManagedQuicListener> Listen(X509Certificate2 certificate, CancellationToken cancellationToken)
    {
        return await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
            }),
        }, cancellationToken);
    }

    private static Task<ManagedQuicConnection> Connect(ManagedQuicListener listener, CancellationToken cancellationToken) =>
        ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions { TargetHost = "localhost", RemoteCertificateValidationCallback = QuicTestCertificates.Accept },
        }, cancellationToken).AsTask();

    private static readonly byte[] ServerId = [0x52, 0x52, 0x52, 0x52];

    private static byte[] Parameters(ulong credit)
    {
        var parameters = new QuicTransportParameters
        {
            InitialSourceConnectionId = ServerId,
            OriginalDestinationConnectionId = ServerId,
            InitialMaxData = credit,
            InitialMaxStreamDataBidiLocal = credit,
            InitialMaxStreamDataBidiRemote = credit,
            InitialMaxStreamDataUni = credit,
            InitialMaxStreamsBidi = 4,
            InitialMaxStreamsUni = 4,
        };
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

    private sealed class NullTransport : IUdpPacketTransport
    {
        public IPEndPoint LocalEndpoint { get; } = new(IPAddress.Loopback, 5000);

        public int MaximumDatagramSize => 1200;

        public int PathProbeLimit => 0;

        public int ReceiveBufferBytes => 0;

        public ValueTask<int> SendAsync(ReadOnlyMemory<byte> datagram, IPEndPoint remote, CancellationToken cancellationToken) =>
            new(datagram.Length);

        public ValueTask<int> SendBatchAsync(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint remote, CancellationToken cancellationToken) =>
            new(datagrams.Length);

        public ValueTask<UdpReceived> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken) =>
            new(new UdpReceived(0, LocalEndpoint));

        public int ReceiveQueued(int maximum) => 0;

        public ReadOnlySpan<byte> QueuedDatagram(int index) => default;

        public void ReleaseQueued()
        {
        }

        public bool DatagramPending => false;

        public void Dispose()
        {
        }
    }
}
#pragma warning restore CA1416
