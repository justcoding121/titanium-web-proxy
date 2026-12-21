#pragma warning disable CA1416 // QuicException is the BCL error type. These tests do not start the platform QUIC stack.
using System;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

/// <summary>
/// The stream read and send-pump paths reuse the listener reactor's non-blocking shape: a pre-pulled read is completed on
/// the delivering thread instead of queueing a pool wake, and the send pump advances multiple slices in one pass.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class QuicStreamDrainTests
{
    [TestMethod]
    public async Task APrePulledReadCompletesInlineWithoutAPoolWake()
    {
        using X509Certificate2 certificate = Certificate();
        using var core = new QuicConnectionCore();
        core.StartServer(ServerId, certificate, Parameters(1 << 20));
        byte[] payload = new byte[128];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i + 1);
        }

        Inject(core, 0, payload);
        using var session = Session(core);
        var stream = new ManagedQuicStream(session, 0, QuicStreamType.Bidirectional);
        session.AddStream(stream);

        byte[] buffer = new byte[256];
        ValueTask<int> read = stream.ReadAsync(buffer);
        Assert.IsFalse(read.IsCompleted, "the read parks until the connection notifies");
        Assert.IsTrue(stream.MayTakePrePulledRead, "a small destination parks for a pre-pull");

        bool counters = QuicPathCounters.Enabled;
        QuicPathCounters.Enabled = true;
        QuicPathCounters.Snapshot before = QuicPathCounters.Read();
        try
        {
            session.NotifyStreams();
            QuicPathCounters.Snapshot used = QuicPathCounters.Read().Since(before);

            Assert.AreEqual(payload.Length, await read);
            CollectionAssert.AreEqual(payload, buffer[..payload.Length]);
            Assert.AreEqual(1, used.ReaderInline, "the pre-pulled read completed on the delivering thread");
            Assert.AreEqual(0, used.ReaderResumes, "the pre-pulled read did not queue a pool wake");
        }
        finally
        {
            QuicPathCounters.Enabled = counters;
        }

        session.RetireStream(stream);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task ASendPumpBatchesMultipleSlicesInOnePass()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, cancel.Token);
        listener.AdvertisedBidirectionalStreams = 4;
        await using ManagedQuicConnection client = await Connect(listener, cancel.Token);
        await using ManagedQuicConnection server = await listener.AcceptConnectionAsync(cancel.Token);

        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        byte[] body = new byte[64 * 1024];
        for (int i = 0; i < body.Length; i++)
        {
            body[i] = (byte)i;
        }

        bool counters = QuicPathCounters.Enabled;
        QuicPathCounters.Enabled = true;
        QuicPathCounters.Snapshot before = QuicPathCounters.Read();
        try
        {
            await outbound.WriteAsync(body, cancel.Token);
            QuicPathCounters.Snapshot used = QuicPathCounters.Read().Since(before);
            Assert.IsTrue(
                used.SentDatagrams > used.SendCalls,
                $"the send pump batched slices into one send ({used.SentDatagrams} datagrams in {used.SendCalls} calls)");
        }
        finally
        {
            QuicPathCounters.Enabled = counters;
        }

        ManagedQuicStream inbound = await server.AcceptPeerInitiatedStreamAsync(cancel.Token);
        byte[] got = new byte[body.Length];
        int filled = 0;
        while (filled < got.Length)
        {
            int count = await inbound.ReadAsync(got.AsMemory(filled), cancel.Token);
            if (count == 0)
            {
                break;
            }

            filled += count;
        }

        Assert.AreEqual(body.Length, filled);
        CollectionAssert.AreEqual(body, got);
        await outbound.DisposeAsync();
        await inbound.DisposeAsync();
    }

    [TestMethod]
    public async Task ABulkReadCompletesInlineOnTheDeliveringThread()
    {
        using X509Certificate2 certificate = Certificate();
        using var core = new QuicConnectionCore();
        core.StartServer(ServerId, certificate, Parameters(1 << 20));
        byte[] payload = new byte[1024];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i + 1);
        }

        Inject(core, 0, payload);
        using var session = Session(core);
        var stream = new ManagedQuicStream(session, 0, QuicStreamType.Bidirectional);
        session.AddStream(stream);
        stream.InlineBulkReadContinuation = true;

        byte[] buffer = new byte[2048];
        ValueTask<int> read = stream.ReadAsync(buffer);
        Assert.IsFalse(read.IsCompleted, "the bulk read parks until the connection notifies");
        Assert.IsTrue(stream.MayTakeBulkHandoff, "a bulk destination parks for a handoff");

        int continuationThread = -1;
        int count = 0;
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        read.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(() =>
        {
            continuationThread = Environment.CurrentManagedThreadId;
            count = read.ConfigureAwait(false).GetAwaiter().GetResult();
            done.TrySetResult(true);
        });

        int deliveringThread = -1;
        var deliver = new Thread(() =>
        {
            deliveringThread = Environment.CurrentManagedThreadId;
            session.NotifyStreams();
        })
        {
            IsBackground = true,
        };
        deliver.Start();
        await done.Task;

        Assert.AreEqual(payload.Length, count);
        CollectionAssert.AreEqual(payload, buffer[..payload.Length]);
        Assert.AreEqual(deliveringThread, continuationThread, "the bulk read continuation ran inline on the delivering thread");
        session.RetireStream(stream);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task ASlowClientRefillDrainsMoreThanOneDrainBatch()
    {
        using X509Certificate2 certificate = Certificate();
        var local = new IPEndPoint(IPAddress.Loopback, 9);
        var remote = new IPEndPoint(IPAddress.Loopback, 10);
        using var core = new QuicConnectionCore();
        using var peer = new QuicConnectionCore();
        ConnectCores(core, peer, certificate);
        var transport = new GatedBatchTransport();
        using var session = new QuicConnectionSession(core, transport, local, remote, ownsTransport: false);
        Assert.IsTrue(session.TryOpenLocal(QuicStreamType.Bidirectional, out long id));
        byte[] payload = new byte[128 * 1024];
        session.Send((ulong)id, payload);

        ValueTask flush = session.FlushAsync();
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (transport.Entered < 1 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.IsTrue(transport.Entered >= 1, "the first send never reached the socket");
        transport.Release();
        await flush;
        DateTime refillDeadline = DateTime.UtcNow.AddSeconds(5);
        while (session.SlowRefillCalls < 1 && DateTime.UtcNow < refillDeadline)
        {
            await Task.Delay(10);
        }

        Assert.IsTrue(session.SlowRefillCalls >= 1, "the slow-client refill path ran");
    }

    private static readonly byte[] ClientId = [0x43, 0x43, 0x43, 0x43];

    private static readonly PathInfo CorePath = new([10, 0, 0, 1], 443, [10, 0, 0, 2], 50000);

    private static void ConnectCores(QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate)
    {
        client.StartClient(CorePath, ClientId, ServerId, CoreParameters(client: true));
        server.StartServer(ServerId, certificate, CoreParameters(client: false));
        byte[] buffer = new byte[16384];
        DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        for (int i = 0; i < 32 && !(client.HandshakeComplete && server.HandshakeComplete); i++)
        {
            int count = client.PollTransmit(now, buffer, out PathInfo path);
            if (count > 0)
            {
                server.HandleDatagram(now, buffer.AsSpan(0, count), path);
            }

            count = server.PollTransmit(now, buffer, out path);
            if (count > 0)
            {
                client.HandleDatagram(now, buffer.AsSpan(0, count), path);
            }
        }

        Assert.IsTrue(client.HandshakeComplete && server.HandshakeComplete, "the cores did not complete the handshake");
    }

    private static byte[] CoreParameters(bool client)
    {
        var parameters = new QuicTransportParameters
        {
            InitialSourceConnectionId = client ? ClientId : ServerId,
            InitialMaxData = 1 << 20,
            InitialMaxStreamDataBidiLocal = 1 << 20,
            InitialMaxStreamDataBidiRemote = 1 << 20,
            InitialMaxStreamDataUni = 1 << 20,
            InitialMaxStreamsBidi = 16,
            InitialMaxStreamsUni = 16,
        };
        if (!client)
        {
            parameters.OriginalDestinationConnectionId = ServerId;
        }

        byte[] buffer = new byte[512];
        int written = QuicTransportParametersCodec.Write(parameters, buffer);
        return buffer[..written];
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

    private sealed class GatedBatchTransport : IUdpPacketTransport
    {
        private readonly TaskCompletionSource<int> _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Entered;

        public IPEndPoint LocalEndpoint { get; } = new(IPAddress.Loopback, 9);

        public int MaximumDatagramSize => 65507;

        public bool DatagramPending => false;

        public void Release() => _gate.TrySetResult(0);

        public ValueTask<int> SendAsync(ReadOnlyMemory<byte> datagram, IPEndPoint destination, CancellationToken cancellationToken) =>
            WaitSend(datagram.Length, cancellationToken);

        public ValueTask<int> SendBatchAsync(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint destination, CancellationToken cancellationToken) =>
            WaitSend(datagrams.Length, cancellationToken);

        public async ValueTask<UdpReceived> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            return new UdpReceived(0, new IPEndPoint(IPAddress.Loopback, 10));
        }

        public void Dispose() => Release();

        private async ValueTask<int> WaitSend(int bytes, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Entered);
            await _gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return bytes;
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
