#pragma warning disable CA1416 // QuicException is the BCL error type. These tests do not start the platform QUIC stack.
using System;
using System.Collections.Generic;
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

[TestClass]
[DoNotParallelize]
public sealed class ManagedQuicStreamPoolRebindTests
{
    [TestMethod]
    [Timeout(20000)]
    public async Task FastClientBidirectionalOpenPullsInboundDataFinAndReusesAPooledShell()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Pair pair = await Pair.OpenAsync(cancel.Token);
        ManagedQuicConnection client = pair.Client;
        Assert.IsTrue(client.HandshakeCompleted, "the client handshake completed");
        long? credit = client.ClientBidirectionalCreditRemaining();
        Assert.IsTrue(credit is > 0, "the client has lock-free bidirectional stream credit");

        QuicConnectionSession session = client.SessionForTest;
        byte[] firstPayload = [11, 22, 33, 44, 55];
        DeliverBeforeRegistration(session, streamId: 0, catchUp: 1, firstPayload, fin: true);

        ManagedQuicStream first = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        Assert.AreEqual(0L, first.Id);
        byte[] firstRead = new byte[firstPayload.Length];
        Assert.AreEqual(firstPayload.Length, await first.ReadAsync(firstRead, cancel.Token));
        CollectionAssert.AreEqual(firstPayload, firstRead);
        Assert.AreEqual(0, await first.ReadAsync(new byte[1], cancel.Token), "the injected FIN ends the stream");

        var companion = session.RentStream(4, QuicStreamType.Bidirectional);
        session.AddStream(companion);
        await first.WriteAsync(new byte[1024]);
        session.RetireStream(companion);
        Assert.IsNotNull(GetField(first, "_writeWait"), "the first lease created a write wait");
        first.Dispose();
        Assert.AreEqual(1, session.PooledStreamShells, "the completed client bidirectional shell returned to the pool");

        byte[] secondPayload = [61, 62, 63, 64];
        DeliverBeforeRegistration(session, streamId: 4, catchUp: 2, secondPayload, fin: true);

        ManagedQuicStream second = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        Assert.AreSame(first, second, "the open rebound the pooled shell");
        Assert.AreEqual(4L, second.Id);
        Assert.AreEqual(0, session.PooledStreamShells);
        Assert.IsNull(GetField(second, "_writeWait"), "Rebind cleared the previous lease's write wait");
        Assert.IsNull(GetField(second, "_parked"), "Rebind cleared the previous lease's parked read");
        Assert.IsNull(GetField(second, "_parkedMore"), "Rebind cleared the previous lease's parked read list");
        byte[] secondRead = new byte[secondPayload.Length];
        Assert.AreEqual(secondPayload.Length, await second.ReadAsync(secondRead, cancel.Token));
        CollectionAssert.AreEqual(secondPayload, secondRead);
        Assert.AreEqual(0, await second.ReadAsync(new byte[1], cancel.Token), "the rebound stream observed its FIN");
        second.Dispose();
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task FastClaimKeepsCoreLocalBidiAllocatedWithoutACatchUp()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Pair pair = await Pair.OpenAsync(cancel.Token);
        QuicConnectionSession session = pair.Client.SessionForTest;

        Assert.IsTrue(session.TryClaimClientBidirectional(out long first));
        Assert.IsTrue(session.TryClaimClientBidirectional(out long second));
        Assert.AreEqual(0L, first);
        Assert.AreEqual(4L, second);
        Assert.AreEqual(2UL, session.CoreForTest.LocalBidirectionalAllocated,
            "the lock-free claim published the local bidirectional count to the core");

        session.RunWithGate(() =>
        {
            InjectStream(session.CoreForTest, 0, [7, 8], fin: true);
            InjectStopSending(session.CoreForTest, 4);
        });
        Assert.IsFalse(session.CoreForTest.IsClosed,
            "inbound frames for claimed local streams are accepted without an explicit catch-up");
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task FinishOnlyFastClaimedStreamAcceptsThePeerReply()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Pair pair = await Pair.OpenAsync(cancel.Token);

        ManagedQuicStream clientStream = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        Assert.AreEqual(0L, clientStream.Id);
        await clientStream.CompleteWritesAsync(cancel.Token);

        ManagedQuicStream serverStream = await pair.Server.AcceptInboundStreamAsync(cancel.Token);
        Assert.AreEqual(0L, serverStream.Id);
        Assert.AreEqual(0, await serverStream.ReadAsync(new byte[1], cancel.Token), "the FIN-only stream ends at the peer");

        byte[] reply = [9, 8, 7];
        await serverStream.WriteAsync(reply, cancel.Token);
        await serverStream.CompleteWritesAsync(cancel.Token);
        byte[] received = new byte[reply.Length];
        int read = 0;
        while (read < received.Length)
        {
            int count = await clientStream.ReadAsync(received.AsMemory(read), cancel.Token);
            Assert.IsTrue(count > 0, "the peer reply arrived");
            read += count;
        }

        CollectionAssert.AreEqual(reply, received);
        Assert.AreEqual(0, await clientStream.ReadAsync(new byte[1], cancel.Token));
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task StaleFastBidiLimitIsRepublishedAndWakesACreditWaiter()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Pair pair = await Pair.OpenAsync(cancel.Token);
        QuicConnectionSession session = pair.Client.SessionForTest;
        FieldInfo fastLimit = typeof(QuicConnectionSession).GetField("_fastBidiLimit", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Task<ManagedQuicStream>? parked = null;

        // Clear the published limit and start the open while holding the connection gate. A post-handshake datagram cannot
        // republish the limit or release the waiter until the gate drops, so the open deterministically parks on the stale
        // zero limit instead of racing the receive loop.
        session.RunWithGate(() =>
        {
            fastLimit.SetValue(session, 0L);
            parked = pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token).AsTask();
            Assert.IsFalse(parked.IsCompleted, "the open parked because the published fast limit was zero");
        });
        Task<ManagedQuicStream> waiter = parked!;

        ManagedQuicStream serverStream = await pair.Server.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await serverStream.WriteAsync(new byte[] { 7 }, cancel.Token);
        await serverStream.CompleteWritesAsync(cancel.Token);

        ManagedQuicStream opened = await waiter.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.AreEqual(0L, opened.Id);
        Assert.IsTrue(pair.Client.ClientBidirectionalCreditRemaining() > 0, "the peer's credit is published again");
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task NotifyAfterADrainedReadPullsNewBytesAndTheFin()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Pair pair = await Pair.OpenAsync(cancel.Token);
        ManagedQuicStream clientStream = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        ManagedQuicStream serverStream = await pair.Server.AcceptInboundStreamAsync(cancel.Token);

        await serverStream.WriteAsync(new byte[] { 0x61 }, cancel.Token);
        byte[] first = new byte[1];
        Assert.AreEqual(1, await clientStream.ReadAsync(first, cancel.Token));
        Assert.AreEqual((byte)0x61, first[0]);

        byte[] second = new byte[1];
        Task<int> parked = clientStream.ReadAsync(second, cancel.Token).AsTask();
        await Task.Delay(30, cancel.Token);
        Assert.IsFalse(parked.IsCompleted, "the read parked at the drained generation");

        await serverStream.WriteAsync(new byte[] { 0x62 }, cancel.Token);
        await serverStream.CompleteWritesAsync(cancel.Token);
        Assert.AreEqual(1, await parked.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token));
        Assert.AreEqual((byte)0x62, second[0]);
        Assert.AreEqual(0, await clientStream.ReadAsync(new byte[1], cancel.Token), "the FIN ends the stream");
    }

    [TestMethod]
    public void TryScrubForPoolRejectsAnEmptyParkedMoreListSoTheShellIsNotRecycled()
    {
        using var core = new QuicConnectionCore();
        using var session = new QuicConnectionSession(
            core,
            new NullTransport(),
            new IPEndPoint(IPAddress.Loopback, 5000),
            new IPEndPoint(IPAddress.Loopback, 5001),
            ownsTransport: false);

        var dirty = session.RentStream(0, QuicStreamType.Bidirectional);
        session.AddStream(dirty);
        FieldInfo parkedMore = typeof(ManagedQuicStream).GetField("_parkedMore", BindingFlags.Instance | BindingFlags.NonPublic)!;
        parkedMore.SetValue(dirty, new List<ManagedQuicStream.ReadOp>());
        Assert.IsFalse(dirty.TryScrubForPool(), "an empty parked-read list still keeps the shell out of the pool");
        dirty.Dispose();
        Assert.AreEqual(0, session.PooledStreamShells, "Dispose did not pool a shell with a stale parked-read list");

        var clean = session.RentStream(4, QuicStreamType.Bidirectional);
        session.AddStream(clean);
        clean.Dispose();
        Assert.AreEqual(1, session.PooledStreamShells, "a clean shell still returns to the pool");
    }

    private static void DeliverBeforeRegistration(
        QuicConnectionSession session,
        ulong streamId,
        ulong catchUp,
        byte[] data,
        bool fin)
    {
        session.RunWithGate(() =>
        {
            session.CoreForTest.CatchUpLocalBidirectional(catchUp);
            InjectStream(session.CoreForTest, streamId, data, fin);
        });
        Assert.IsFalse(session.CoreForTest.IsClosed, "the injected stream frame left the connection open");
    }

    private static void InjectStream(QuicConnectionCore core, ulong streamId, byte[] data, bool fin)
    {
        Span<byte> frame = stackalloc byte[64 + data.Length];
        var stream = new QuicFrame
        {
            Kind = QuicFrameKind.Stream,
            StreamId = streamId,
            Offset = 0,
            HasLength = true,
            Fin = fin,
            Data = data,
        };
        int written = QuicFrameWriter.Write(in stream, default, frame);
        core.InjectApplicationPayload(frame[..written]);
    }

    private static void InjectStopSending(QuicConnectionCore core, ulong streamId)
    {
        Span<byte> frame = stackalloc byte[64];
        var stop = new QuicFrame
        {
            Kind = QuicFrameKind.StopSending,
            StreamId = streamId,
            ErrorCode = 0,
        };
        int written = QuicFrameWriter.Write(in stop, default, frame);
        core.InjectApplicationPayload(frame[..written]);
    }

    private static object? GetField(ManagedQuicStream stream, string name) =>
        typeof(ManagedQuicStream).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(stream);

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    private sealed class Pair : IAsyncDisposable
    {
        private readonly X509Certificate2 _certificate;

        private readonly ManagedQuicListener _listener;

        private Pair(X509Certificate2 certificate, ManagedQuicListener listener, ManagedQuicConnection client, ManagedQuicConnection server)
        {
            _certificate = certificate;
            _listener = listener;
            Client = client;
            Server = server;
        }

        internal ManagedQuicConnection Client { get; }

        internal ManagedQuicConnection Server { get; }

        internal static async Task<Pair> OpenAsync(CancellationToken cancellationToken)
        {
            X509Certificate2 certificate = Certificate();
            ManagedQuicListener listener;
            try
            {
                listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
                {
                    ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                    ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
                    {
                        ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
                    }),
                }, cancellationToken);
            }
            catch
            {
                certificate.Dispose();
                throw;
            }

            try
            {
                Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancellationToken).AsTask();
                ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
                {
                    RemoteEndPoint = listener.LocalEndPoint,
                    ClientAuthenticationOptions = new SslClientAuthenticationOptions
                    {
                        TargetHost = "localhost",
                        RemoteCertificateValidationCallback = QuicTestCertificates.Accept,
                    },
                }, cancellationToken);
                ManagedQuicConnection server = await accepted;
                return new Pair(certificate, listener, client, server);
            }
            catch
            {
                await listener.DisposeAsync().ConfigureAwait(false);
                certificate.Dispose();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync().ConfigureAwait(false);
            await Server.DisposeAsync().ConfigureAwait(false);
            await _listener.DisposeAsync().ConfigureAwait(false);
            _certificate.Dispose();
        }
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
