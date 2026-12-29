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

        using var session = Session(core);
        var stream = new ManagedQuicStream(session, 0, QuicStreamType.Bidirectional);
        session.AddStream(stream);

        byte[] buffer = new byte[256];
        ValueTask<int> read = stream.ReadAsync(buffer);
        Assert.IsFalse(read.IsCompleted, "the read parks until the connection notifies");
        Assert.IsTrue(stream.MayTakePrePulledRead, "a small destination parks for a pre-pull");
        Inject(core, 0, payload);

        bool counters = QuicPathCounters.Enabled;
        QuicPathCounters.Enabled = true;
        QuicPathCounters.Snapshot before = QuicPathCounters.Read();
        try
        {
            session.NotifyStreams();
            QuicPathCounters.Snapshot used = QuicPathCounters.Read().Since(before);

            Assert.AreEqual(payload.Length, await read);
            CollectionAssert.AreEqual(payload, buffer[..payload.Length]);
            Assert.AreEqual(1, used.ReaderInlineCount, "the pre-pulled read completed on the delivering thread");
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

        using var session = Session(core);
        var stream = new ManagedQuicStream(session, 0, QuicStreamType.Bidirectional);
        session.AddStream(stream);
        stream.InlineBulkReadContinuation = true;

        byte[] buffer = new byte[2048];
        ValueTask<int> read = stream.ReadAsync(buffer);
        Assert.IsFalse(read.IsCompleted, "the bulk read parks until the connection notifies");
        Assert.IsTrue(stream.MayTakeBulkHandoff, "a bulk destination parks for a handoff");
        Inject(core, 0, payload);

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
    public async Task TwoParkedReadsOnAnInlineStreamDeferTheContinuationUntilAfterTheDispatchLock()
    {
        using X509Certificate2 certificate = Certificate();
        using var core = new QuicConnectionCore();
        core.StartServer(ServerId, certificate, Parameters(1 << 20));
        byte[] payload = new byte[1024];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i + 1);
        }

        using var session = Session(core);
        var stream = new ManagedQuicStream(session, 0, QuicStreamType.Bidirectional);
        session.AddStream(stream);
        stream.InlineBulkReadContinuation = true;

        byte[] firstBuffer = new byte[2048];
        byte[] secondBuffer = new byte[2048];
        ValueTask<int> first = stream.ReadAsync(firstBuffer);
        using var secondCancel = new CancellationTokenSource();
        ValueTask<int> second = stream.ReadAsync(secondBuffer, secondCancel.Token);
        Assert.IsFalse(first.IsCompleted, "the first read parks until the connection notifies");
        Assert.IsFalse(second.IsCompleted, "the second read parks behind it");
        Assert.IsFalse(stream.MayTakeBulkHandoff, "two parked reads are not a single bulk handoff");
        Inject(core, 0, payload);

        int continuationThread = -1;
        int count = 0;
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        first.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(() =>
        {
            continuationThread = Environment.CurrentManagedThreadId;
            count = first.ConfigureAwait(false).GetAwaiter().GetResult();
            done.TrySetResult(true);
        });

        bool counters = QuicPathCounters.Enabled;
        QuicPathCounters.Enabled = true;
        QuicPathCounters.Snapshot before = QuicPathCounters.Read();
        int deliveringThread = -1;
        var deliver = new Thread(() =>
        {
            deliveringThread = Environment.CurrentManagedThreadId;
            session.NotifyStreams();
        })
        {
            IsBackground = true,
        };
        try
        {
            deliver.Start();
            await done.Task;
            QuicPathCounters.Snapshot used = QuicPathCounters.Read().Since(before);

            Assert.AreEqual(payload.Length, count);
            CollectionAssert.AreEqual(payload, firstBuffer[..payload.Length]);
            Assert.AreEqual(deliveringThread, continuationThread, "the deferred inline continuation ran on the delivering thread");
            Assert.IsTrue(used.ReaderResumes >= 1, "the parked read was woken through the deferred path");
        }
        finally
        {
            QuicPathCounters.Enabled = counters;
            secondCancel.Cancel();
        }

        session.RetireStream(stream);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task ATimerWakeDoesNotResumeABulkReadOnTheCallingThread()
    {
        using X509Certificate2 certificate = Certificate();
        using var core = new QuicConnectionCore();
        core.StartServer(ServerId, certificate, Parameters(1 << 20));
        using var session = Session(core);
        var stream = new ManagedQuicStream(session, 0, QuicStreamType.Bidirectional);
        session.AddStream(stream);
        stream.InlineBulkReadContinuation = true;

        byte[] buffer = new byte[2048];
        ValueTask<int> read = stream.ReadAsync(buffer);
        Assert.IsFalse(read.IsCompleted, "the bulk read parks until the connection notifies");
        Inject(core, 0, new byte[1024]);

        int continuationThread = -1;
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        read.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(() =>
        {
            continuationThread = Environment.CurrentManagedThreadId;
            try
            {
                _ = read.ConfigureAwait(false).GetAwaiter().GetResult();
            }
            catch (Exception)
            {
            }

            done.TrySetResult(true);
        });

        int wakeThread = -1;
        var wake = new Thread(() =>
        {
            wakeThread = Environment.CurrentManagedThreadId;
            session.Close(0);
            session.WakeDueForTest(DateTimeOffset.UtcNow);
        })
        {
            IsBackground = true,
        };
        wake.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreNotEqual(
            wakeThread,
            continuationThread,
            "the timer wake must not run the bulk read continuation on its calling thread");
        session.RetireStream(stream);
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task FreshOutboundStreamReadsDataDeliveredBeforeFirstRead()
    {
        using X509Certificate2 certificate = Certificate();
        using var core = new QuicConnectionCore();
        core.StartServer(ServerId, certificate, Parameters(1 << 20));
        using var session = Session(core);
        var stream = session.RentStream(0, QuicStreamType.Bidirectional);
        session.AddStream(stream);

        byte[] payload = [11, 22, 33, 44, 55];
        Inject(core, 0, payload);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        byte[] buffer = new byte[payload.Length];
        int count = await stream.ReadAsync(buffer, timeout.Token);
        Assert.AreEqual(payload.Length, count);
        CollectionAssert.AreEqual(payload, buffer);
        session.RetireStream(stream);
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task ReboundOutboundStreamReadsDataDeliveredBeforeFirstRead()
    {
        using X509Certificate2 certificate = Certificate();
        using var core = new QuicConnectionCore();
        core.StartServer(ServerId, certificate, Parameters(1 << 20));
        using var session = Session(core);

        var first = session.RentStream(0, QuicStreamType.Bidirectional);
        session.AddStream(first);
        first.Dispose();
        Assert.AreEqual(1, session.PooledStreamShells);

        var rebound = session.RentStream(4, QuicStreamType.Bidirectional);
        Assert.AreSame(first, rebound);
        session.AddStream(rebound);

        byte[] payload = [61, 62, 63, 64];
        Inject(core, 0, payload, streamId: 4);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        byte[] buffer = new byte[payload.Length];
        int count = await rebound.ReadAsync(buffer, timeout.Token);
        Assert.AreEqual(payload.Length, count);
        CollectionAssert.AreEqual(payload, buffer);
        session.RetireStream(rebound);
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

    private static void Inject(QuicConnectionCore server, ulong offset, byte[] data, bool fin = false, ulong streamId = 0)
    {
        Span<byte> frame = stackalloc byte[64 + data.Length];
        var stream = new QuicFrame
        {
            Kind = QuicFrameKind.Stream,
            StreamId = streamId,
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
