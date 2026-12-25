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
/// Stream open, flush, and read no longer share the connection gate with sealing. These tests cover the races that
/// change introduces: many streams at once, a short read buffer, a transfer large enough to replenish flow control,
/// reset and connection close, and a STREAM frame that arrives out of order.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class QuicGateFreeDeliveryTests
{
    [TestMethod]
    [Timeout(60000)]
    public async Task SixtyFourStreamsOpenWriteReadAndRetireTogether()
    {
        const int streams = 64;
        byte[] payload = [9, 8, 7, 6, 5, 4, 3, 2];
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, cancel.Token);
        listener.AdvertisedBidirectionalStreams = streams;
        await using ManagedQuicConnection client = await Connect(listener, cancel.Token);
        await using ManagedQuicConnection server = await listener.AcceptConnectionAsync(cancel.Token);

        var outbound = new ManagedQuicStream[streams];
        var opening = new Task[streams];
        for (int i = 0; i < streams; i++)
        {
            int index = i;
            opening[index] = Task.Run(async () => outbound[index] = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token), cancel.Token);
        }

        await Task.WhenAll(opening);
        var ids = new long[streams];
        for (int i = 0; i < streams; i++)
        {
            ids[i] = outbound[i].Id;
        }

        Array.Sort(ids);
        for (int i = 0; i < streams; i++)
        {
            Assert.AreEqual((long)i * 4, ids[i], "client bidirectional ids are 0, 4, 8, ...");
        }

        // One accept runs at a time. The connection queues peer streams in arrival order.
        Task echoing = Task.Run(async () =>
        {
            for (int i = 0; i < streams; i++)
            {
                await EchoOne(server, payload, cancel.Token);
            }
        }, cancel.Token);

        var writing = new Task[streams];
        for (int i = 0; i < streams; i++)
        {
            int index = i;
            writing[index] = Task.Run(async () =>
            {
                await outbound[index].WriteAsync(payload, completeWrites: true, cancel.Token);
                byte[] got = await ReadExact(outbound[index], payload.Length, cancel.Token);
                CollectionAssert.AreEqual(payload, got, "response on stream " + index);
                await outbound[index].DisposeAsync();
            }, cancel.Token);
        }

        await Task.WhenAll(writing);
        await echoing;
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task AShortBufferReadsEveryByteAndThenEndOfStream()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, cancel.Token);
        await using ManagedQuicConnection client = await Connect(listener, cancel.Token);
        await using ManagedQuicConnection server = await listener.AcceptConnectionAsync(cancel.Token);
        byte[] payload = [1, 2, 3, 4, 5, 6, 7];
        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        Task<byte[]> reading = ReadOneByteAtATime(server, payload.Length, cancel.Token);
        await outbound.WriteAsync(payload, completeWrites: true, cancel.Token);
        CollectionAssert.AreEqual(payload, await reading);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task ATransferPastTheReceiveWindowReplenishesCredit()
    {
        const int length = (1 << 20) + (64 * 1024);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, cancel.Token);
        listener.AdvertisedBidirectionalStreams = 4;
        await using ManagedQuicConnection client = await Connect(listener, cancel.Token);
        await using ManagedQuicConnection server = await listener.AcceptConnectionAsync(cancel.Token);
        ManagedQuicStream hold = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        ManagedQuicStream bulk = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        byte[] body = new byte[length];
        body[0] = 3;
        body[^1] = 9;
        Task<int> reading = ReadCount(server, length, cancel.Token);
        await bulk.WriteAsync(body, completeWrites: true, cancel.Token);
        Assert.AreEqual(length, await reading);
        await hold.DisposeAsync();
        await bulk.DisposeAsync();
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task ResetAndConnectionCloseUnblockAParkedRead()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, cancel.Token);
        await using ManagedQuicConnection client = await Connect(listener, cancel.Token);
        await using ManagedQuicConnection server = await listener.AcceptConnectionAsync(cancel.Token);
        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await outbound.WriteAsync(new byte[] { 1 }, cancel.Token);
        ManagedQuicStream inbound = await server.AcceptPeerInitiatedStreamAsync(cancel.Token);
        Assert.AreEqual(1, await inbound.ReadAsync(new byte[1], cancel.Token));
        inbound.Abort(QuicAbortDirection.Write, 7);
        // A peer RESET_STREAM is an abort, the same as System.Net.Quic. A clean FIN is the read that returns zero.
        QuicException reset = await Assert.ThrowsExactlyAsync<QuicException>(async () =>
        {
            int count = await outbound.ReadAsync(new byte[8], cancel.Token);
            Assert.Fail("a peer reset must throw, not return " + count);
        });
        Assert.AreEqual(7, reset.ApplicationErrorCode);
        await client.CloseAsync(0, cancel.Token);
        QuicException closed = await Assert.ThrowsExactlyAsync<QuicException>(async () =>
        {
            int count = await inbound.ReadAsync(new byte[8], cancel.Token);
            Assert.Fail("a closed connection without a FIN must throw, not return " + count);
        });
        Assert.AreEqual(QuicError.ConnectionAborted, closed.QuicError);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task AParkedOrLateReadNeverSeesAPeerResetAsEndOfStream()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await VerifyResetNeverReadsAsEndOfStream(parkFirst: true, cancel.Token);
        await VerifyResetNeverReadsAsEndOfStream(parkFirst: false, cancel.Token);
    }

    private static async Task VerifyResetNeverReadsAsEndOfStream(bool parkFirst, CancellationToken cancellationToken)
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, cancellationToken);
        await using ManagedQuicConnection client = await Connect(listener, cancellationToken);
        await using ManagedQuicConnection server = await listener.AcceptConnectionAsync(cancellationToken);
        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancellationToken);
        await outbound.WriteAsync(new byte[] { 1 }, completeWrites: true, cancellationToken);
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancellationToken);
        Assert.AreEqual(1, await inbound.ReadAsync(new byte[1], cancellationToken));
        Assert.AreEqual(0, await inbound.ReadAsync(new byte[1], cancellationToken), "the client finished its send side");

        byte[] payload = [1, 2, 3, 4, 5];
        Task reading = parkFirst
            ? ReadUntilResetAsync(outbound, cancellationToken)
            : Task.CompletedTask;
        if (parkFirst)
        {
            while (!outbound.MayTakePrePulledRead)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Yield();
            }
        }

        await inbound.WriteAsync(payload, cancellationToken);
        inbound.Abort(QuicAbortDirection.Write, 23);

        if (!parkFirst)
        {
            while (!client.SessionForTest.IsStreamReadClosed((ulong)outbound.Id, 0))
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Yield();
            }

            reading = ReadUntilResetAsync(outbound, cancellationToken);
        }

        await reading;
    }

    private static async Task ReadUntilResetAsync(ManagedQuicStream stream, CancellationToken cancellationToken)
    {
        while (true)
        {
            int count;
            try
            {
                count = await stream.ReadAsync(new byte[16], cancellationToken);
            }
            catch (QuicException reset)
            {
                Assert.AreEqual(QuicError.OperationAborted, reset.QuicError);
                Assert.AreEqual(23L, reset.ApplicationErrorCode);
                return;
            }

            Assert.AreNotEqual(0, count, "a peer reset was reported as a clean end");
        }
    }

    [TestMethod]
    public void AnOutOfOrderStreamFrameIsDeliveredContiguously()
    {
        using X509Certificate2 certificate = Certificate();
        using var server = new QuicConnectionCore();
        server.StartServer(ServerId, certificate, Parameters(credit: 64));
        Inject(server, offset: 3, data: [4, 5, 6]);
        byte[] early = new byte[8];
        Assert.AreEqual(0, server.TakeNewDelivery(0, early, out bool earlyFin, out _));
        Assert.IsFalse(earlyFin);

        Inject(server, offset: 0, data: [1, 2, 3]);
        byte[] got = new byte[8];
        int count = server.TakeNewDelivery(0, got, out bool fin, out bool reset);
        Assert.AreEqual(6, count);
        Assert.IsFalse(fin);
        Assert.IsFalse(reset);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4, 5, 6 }, got[..6]);

        Inject(server, offset: 6, data: [7], fin: true);
        int tail = server.TakeNewDelivery(0, got, out fin, out reset);
        Assert.AreEqual(1, tail);
        Assert.AreEqual(7, got[0]);
        Assert.IsTrue(fin);
        Assert.IsFalse(reset);
        Assert.AreEqual(0, server.TakeNewDelivery(0, got, out bool again, out _));
        Assert.IsTrue(again);
    }

    private static void Inject(QuicConnectionCore server, ulong offset, byte[] data, bool fin = false)
    {
        Span<byte> frame = stackalloc byte[32];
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
        Assert.IsFalse(server.IsClosed, "offset " + offset + " closed the connection: 0x" + server.CloseError.ToString("x"));
    }

    private static async Task EchoOne(ManagedQuicConnection server, byte[] payload, CancellationToken cancellationToken)
    {
        ManagedQuicStream inbound = await server.AcceptPeerInitiatedStreamAsync(cancellationToken);
        byte[] got = await ReadExact(inbound, payload.Length, cancellationToken);
        CollectionAssert.AreEqual(payload, got);
        await inbound.WriteAsync(payload, completeWrites: true, cancellationToken);
        await inbound.DisposeAsync();
    }

    private static async Task<byte[]> ReadExact(ManagedQuicStream stream, int length, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[length];
        int filled = 0;
        while (filled < length)
        {
            int count = await stream.ReadAsync(buffer.AsMemory(filled), cancellationToken);
            if (count == 0)
            {
                break;
            }

            filled += count;
        }

        return buffer[..filled];
    }

    private static async Task<byte[]> ReadOneByteAtATime(ManagedQuicConnection server, int length, CancellationToken cancellationToken)
    {
        ManagedQuicStream inbound = await server.AcceptPeerInitiatedStreamAsync(cancellationToken);
        byte[] buffer = new byte[length];
        for (int i = 0; i < length; i++)
        {
            int count = await inbound.ReadAsync(buffer.AsMemory(i, 1), cancellationToken);
            Assert.AreEqual(1, count, "byte " + i);
        }

        Assert.AreEqual(0, await inbound.ReadAsync(new byte[1], cancellationToken));
        await inbound.DisposeAsync();
        return buffer;
    }

    private static async Task<int> ReadCount(ManagedQuicConnection server, int length, CancellationToken cancellationToken)
    {
        ManagedQuicStream inbound = await server.AcceptPeerInitiatedStreamAsync(cancellationToken);
        byte[] buffer = new byte[8192];
        int filled = 0;
        while (filled < length)
        {
            int count = await inbound.ReadAsync(buffer, cancellationToken);
            if (count == 0)
            {
                break;
            }

            filled += count;
        }

        await inbound.DisposeAsync();
        return filled;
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

    private static readonly byte[] ServerId = [0x51, 0x51, 0x51, 0x51];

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
}
#pragma warning restore CA1416
