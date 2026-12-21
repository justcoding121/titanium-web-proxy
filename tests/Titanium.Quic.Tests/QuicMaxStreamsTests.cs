#pragma warning disable CA1416 // The test names the BCL stream type. It does not open a platform listener.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicMaxStreamsTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly PathInfo Path = new([10, 0, 0, 1], 443, [10, 0, 0, 2], 50000);

    private static readonly byte[] ClientId = [0xC1, 0xC1, 0xC1, 0xC1];

    private static readonly byte[] ServerId = [0x51, 0x51, 0x51, 0x51];

    [TestMethod]
    public void APeerMaxStreamsRaisesTheLocalOpenLimit()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate, bidi: 4, uni: 4);
        Assert.AreEqual(4, OpenUntilBlocked(client, unidirectional: false));
        Assert.AreEqual(4, OpenUntilBlocked(client, unidirectional: true));

        InjectMaxStreams(client, unidirectional: false, limit: 7);
        InjectMaxStreams(client, unidirectional: true, limit: 6);
        Assert.IsFalse(client.IsClosed);
        Assert.AreEqual(7UL, client.PeerBidirectionalStreamLimit);
        Assert.AreEqual(6UL, client.PeerUnidirectionalStreamLimit);
        Assert.AreEqual(3, OpenUntilBlocked(client, unidirectional: false));
        Assert.AreEqual(2, OpenUntilBlocked(client, unidirectional: true));
        Assert.AreEqual(0, OpenUntilBlocked(client, unidirectional: false));
        Assert.AreEqual(0, OpenUntilBlocked(client, unidirectional: true));
    }

    [TestMethod]
    public void AClosedStreamEmitsAHigherMaxStreams()
    {
        byte[] advertised = QuicConnectionSession.Parameters(client: false, ServerId);
        Assert.IsTrue(QuicTransportParametersCodec.TryRead(advertised, fromServer: true, retryReceived: false, out QuicTransportParameters read, out _));
        Assert.AreEqual(16UL, read.InitialMaxStreamsBidi);
        Assert.AreEqual(16UL, read.InitialMaxStreamsUni);

        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate, bidi: 16, uni: 16);
        Assert.AreEqual(0, server.MaxStreamsBidiFramesSent);
        Assert.AreEqual(0, server.MaxStreamsUniFramesSent);
        Assert.AreEqual(16, OpenUntilBlocked(client, unidirectional: false));
        Assert.AreEqual(0, OpenUntilBlocked(client, unidirectional: false));

        // Limit 16 batches until a quarter of the window (4) retires. The first three closes stay
        // silent; the fourth advertises 20, and the client can open past the initial window.
        RetireBidirectional(client, server, streamId: 0, expect: null);
        RetireBidirectional(client, server, streamId: 4, expect: null);
        RetireBidirectional(client, server, streamId: 8, expect: null);
        Assert.AreEqual(0, server.MaxStreamsBidiFramesSent);
        Assert.AreEqual(16UL, client.PeerBidirectionalStreamLimit);

        RetireBidirectional(client, server, streamId: 12, expect: 20);
        Assert.AreEqual(1, server.MaxStreamsBidiFramesSent);
        Assert.AreEqual(20UL, server.LastMaxStreamsBidiSent);
        Assert.AreEqual(20UL, client.PeerBidirectionalStreamLimit);
        Assert.IsTrue(client.TryAllocateLocal(unidirectional: false, out ulong pastTheInitial));
        Assert.AreEqual(64UL, pastTheInitial);
        Assert.IsFalse(server.IsClosed);
        Assert.IsFalse(client.IsClosed);

        RetireUnidirectional(client, server, count: 4, expect: 20);
        Assert.AreEqual(1, server.MaxStreamsUniFramesSent);
        Assert.AreEqual(20UL, server.LastMaxStreamsUniSent);
        Assert.AreEqual(20UL, client.PeerUnidirectionalStreamLimit);
        Assert.AreEqual(20UL, server.LastMaxStreamsBidiSent);
        Assert.AreEqual(1, server.MaxStreamsBidiFramesSent);
    }

    [TestMethod]
    public void AStagedFinCarriesMaxStreamsInTheSealedPacket()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate, bidi: 16, uni: 16);
        Assert.AreEqual(16, OpenUntilBlocked(client, unidirectional: false));

        // Three retirements stay silent; the fourth raises the advertised limit to 20.
        RetireBidirectional(client, server, streamId: 0, expect: null);
        RetireBidirectional(client, server, streamId: 4, expect: null);
        RetireBidirectional(client, server, streamId: 8, expect: null);
        Assert.AreEqual(0, server.MaxStreamsBidiFramesSent);
        Assert.AreEqual(16UL, client.PeerBidirectionalStreamLimit);

        // The fourth stream is answered with a staged FIN (SendStream with completeWrites), which
        // appends the pending MAX_STREAMS to the same packet through TryAppendPendingMaxStreams.
        const ulong streamId = 12;
        Assert.AreEqual(1, client.SendStream(streamId, [0x01]));
        client.FinishStream(streamId);
        Assert.IsTrue(PumpUntil(client, server, () => server.IsStreamReadClosed(streamId, 1)));

        Assert.AreEqual(1, server.SendStream(streamId, [0x02], completeWrites: true));
        Assert.AreEqual(1, server.MaxStreamsBidiFramesSent);
        Assert.AreEqual(20UL, server.LastMaxStreamsBidiSent);

        // Capture the sealed datagram and deliver it to the client. The MAX_STREAMS frame must be
        // inside the sealed packet, not merely counted as sent on the server.
        byte[] buffer = new byte[16384];
        int count = server.PollTransmit(Now, buffer, out PathInfo path);
        Assert.IsTrue(count > 0, "the staged FIN packet was not sealed");
        client.HandleDatagram(Now, buffer.AsSpan(0, count), path);

        Assert.AreEqual(20UL, client.PeerBidirectionalStreamLimit);
        Assert.IsTrue(client.TryAllocateLocal(unidirectional: false, out ulong pastTheInitial));
        Assert.AreEqual(64UL, pastTheInitial);
        Assert.IsFalse(server.IsClosed);
        Assert.IsFalse(client.IsClosed);
    }

    [TestMethod]
    public void AMaxStreamsAboveTheLimitIsRejectedAndALowerLimitIsIgnored()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate, bidi: 4, uni: 4);

        InjectMaxStreams(client, unidirectional: false, limit: 2);
        InjectMaxStreams(client, unidirectional: true, limit: 1);
        InjectMaxStreams(client, unidirectional: false, limit: 4);
        Assert.IsFalse(client.IsClosed);
        Assert.AreEqual(4UL, client.PeerBidirectionalStreamLimit);
        Assert.AreEqual(4UL, client.PeerUnidirectionalStreamLimit);
        Assert.AreEqual(4, OpenUntilBlocked(client, unidirectional: false));

        InjectMaxStreams(client, unidirectional: false, limit: QuicFrameReader.MaxStreamsLimit + 1);
        Assert.IsTrue(client.IsClosed);
        Assert.AreEqual(QuicFrameReader.FrameEncodingError, client.CloseError);
    }

    /// <summary>
    /// One connection carries 32 sequential request/response streams. Before MAX_STREAMS credit is returned,
    /// the 17th open throws because the peer limit stays at the initial 16.
    /// </summary>
    [TestMethod]
    public async Task OneConnectionCarriesThirtyTwoSequentialRequests()
    {
        const int requests = 32;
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
        Task serverTask = ServeSequentialAsync(server, requests, cancel.Token);
        try
        {
            for (int i = 0; i < requests; i++)
            {
                ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
                await outbound.WriteAsync(Encoding.UTF8.GetBytes("req-" + i.ToString(System.Globalization.CultureInfo.InvariantCulture)), cancel.Token);
                await outbound.CompleteWritesAsync(cancel.Token);
                string reply = await ReadUntilEndAsync(outbound, cancel.Token);
                Assert.AreEqual("ok-" + i.ToString(System.Globalization.CultureInfo.InvariantCulture), reply);
            }

            await serverTask.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        }
        finally
        {
            await cancel.CancelAsync();
            try
            {
                await serverTask.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (OperationCanceledException)
            {
            }
            catch (TimeoutException)
            {
            }
        }
    }

    private static async Task ServeSequentialAsync(ManagedQuicConnection server, int requests, CancellationToken cancellationToken)
    {
        for (int i = 0; i < requests; i++)
        {
            ManagedQuicStream inbound = await server.AcceptPeerInitiatedStreamAsync(cancellationToken);
            _ = await ReadUntilEndAsync(inbound, cancellationToken);
            await inbound.WriteAsync(Encoding.UTF8.GetBytes("ok-" + i.ToString(System.Globalization.CultureInfo.InvariantCulture)), cancellationToken);
            await inbound.CompleteWritesAsync(cancellationToken);
        }
    }

    /// <summary>
    /// A peer that advertises <c>InitialMaxStreamsBidi = 16</c> and raises it with <c>MAX_STREAMS</c> as streams finish:
    /// 64 concurrent opens all complete with no error. Before the fix the 17th open threw
    /// "The peer's stream limit is exhausted." and ended the pooled origin session.
    /// </summary>
    [TestMethod]
    [Timeout(30000)]
    public async Task SixtyFourConcurrentOpensWaitForStreamCreditInsteadOfThrowing()
    {
        const int requests = 64;
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                // The default 16 is what the managed client advertises too; keeping it here proves the wait.
                ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
            }),
        });
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions { TargetHost = "localhost", RemoteCertificateValidationCallback = QuicTestCertificates.Accept },
        }, cancel.Token);
        await using ManagedQuicConnection server = await accepted;

        // The server answers as fast as it can, which is what raises MAX_STREAMS on the client while the burst is in flight.
        Task serverTask = Task.Run(async () =>
        {
            for (int i = 0; i < requests; i++)
            {
                ManagedQuicStream inbound = await server.AcceptPeerInitiatedStreamAsync(cancel.Token);
                _ = await ReadUntilEndAsync(inbound, cancel.Token);
                await inbound.WriteAsync(Encoding.UTF8.GetBytes("ok"), cancel.Token);
                await inbound.CompleteWritesAsync(cancel.Token);
                await inbound.DisposeAsync();
            }
        }, cancel.Token);

        // All 64 exchanges run at once. Only 16 have credit at any moment; each open past that parks until the peer's
        // MAX_STREAMS arrives, exactly as the pooled origin session does at concurrency 64.
        var workers = new Task[requests];
        for (int i = 0; i < requests; i++)
        {
            workers[i] = Task.Run(async () =>
            {
                ManagedQuicStream stream = await client.OpenOutboundStreamAsync(
                    QuicStreamType.Bidirectional, cancel.Token);
                await stream.WriteAsync(Encoding.UTF8.GetBytes("req"), cancel.Token);
                await stream.CompleteWritesAsync(cancel.Token);
                Assert.AreEqual("ok", await ReadUntilEndAsync(stream, cancel.Token));
                await stream.DisposeAsync();
            }, cancel.Token);
        }

        await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(20), cancel.Token);

        await serverTask.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        await cancel.CancelAsync();
        try
        {
            await serverTask.WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (OperationCanceledException)
        {
        }
        catch (TimeoutException)
        {
        }
    }

    /// <summary>
    /// An open parked on stream credit ends with the caller's token, as <c>System.Net.Quic</c> does, and leaves nothing behind:
    /// a later open still works once credit arrives.
    /// </summary>
    [TestMethod]
    [Timeout(30000)]
    public async Task AStreamOpenParkedOnCreditIsCancelledByItsToken()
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
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions { TargetHost = "localhost", RemoteCertificateValidationCallback = QuicTestCertificates.Accept },
        }, cancel.Token);
        await using ManagedQuicConnection server = await accepted;

        // Take the whole initial credit and keep it open, so the next open has to park.
        const int initial = 16;
        Assert.AreEqual(16, client.InitialBidirectionalStreamCreditForTest(),
            "the client advertises the default initial_max_streams_bidi");
        var held = new ManagedQuicStream[initial];
        for (int i = 0; i < initial; i++)
        {
            held[i] = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        }

        using var shortToken = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        // WaitAsync reports cancellation as TaskCanceledException (an OperationCanceledException), which is what
        // System.Net.Quic surfaces too.
        await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, shortToken.Token));

        // An already-cancelled token is refused without parking.
        using var dead = new CancellationTokenSource();
        await dead.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, dead.Token));

        // A limit of 16 returns credit after a quarter of the window retires. Finish four held streams so the
        // server advertises the next batch, and the next open goes through — proving the cancelled wait did not wedge
        // the credit path.
        const int batch = 4;
        Task serverTask = Task.Run(async () =>
        {
            for (int i = 0; i < batch; i++)
            {
                ManagedQuicStream inbound = await server.AcceptPeerInitiatedStreamAsync(cancel.Token);
                _ = await ReadUntilEndAsync(inbound, cancel.Token);
                await inbound.CompleteWritesAsync(cancel.Token);
                await inbound.DisposeAsync();
            }
        }, cancel.Token);

        for (int i = 0; i < batch; i++)
        {
            await held[i].WriteAsync(Encoding.UTF8.GetBytes("req"), cancel.Token);
            await held[i].CompleteWritesAsync(cancel.Token);
        }

        await serverTask.WaitAsync(TimeSpan.FromSeconds(10), cancel.Token);

        ManagedQuicStream next = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        Assert.IsTrue(next.Id >= 0);

        await cancel.CancelAsync();
    }

    private static void RetireBidirectional(QuicConnectionCore client, QuicConnectionCore server, ulong streamId, ulong? expect)
    {
        Assert.AreEqual(1, client.SendStream(streamId, [0x01]));
        client.FinishStream(streamId);
        Assert.IsTrue(PumpUntil(client, server, () => server.IsStreamReadClosed(streamId, 1)));
        ulong before = server.LastMaxStreamsBidiSent;
        server.FinishStream(streamId);
        if (expect is ulong limit)
        {
            Assert.IsTrue(PumpUntil(client, server, () => client.PeerBidirectionalStreamLimit >= limit && server.LastMaxStreamsBidiSent >= limit));
            return;
        }

        Assert.IsTrue(PumpUntil(client, server, () => client.IsStreamReadClosed(streamId, 0)));
        Assert.AreEqual(before, server.LastMaxStreamsBidiSent);
    }

    private static void RetireUnidirectional(QuicConnectionCore client, QuicConnectionCore server, int count, ulong expect)
    {
        ulong last = 0;
        for (int i = 0; i < count; i++)
        {
            Assert.IsTrue(client.TryAllocateLocal(unidirectional: true, out ulong id));
            last = id;
            Assert.AreEqual(1, client.SendStream(id, [0x02]));
            client.FinishStream(id);
        }

        Assert.IsTrue(PumpUntil(client, server, () => server.LastMaxStreamsUniSent >= expect && client.PeerUnidirectionalStreamLimit >= expect),
            "uni stream {0} did not raise the limit to {1}", last, expect);
    }

    private static int OpenUntilBlocked(QuicConnectionCore core, bool unidirectional)
    {
        int opened = 0;
        while (opened < 64 && core.TryAllocateLocal(unidirectional, out _))
        {
            opened++;
        }

        return opened;
    }

    private static void InjectMaxStreams(QuicConnectionCore core, bool unidirectional, ulong limit)
    {
        Span<byte> frame = stackalloc byte[16];
        var maxStreams = new QuicFrame
        {
            Kind = QuicFrameKind.MaxStreams,
            Unidirectional = unidirectional,
            Limit = limit,
        };
        int count = QuicFrameWriter.Write(in maxStreams, default, frame);
        Assert.IsTrue(count > 0);
        core.InjectApplicationPayload(frame[..count]);
    }

    private static void Connect(QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate, ulong bidi, ulong uni)
    {
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true, bidi, uni));
        server.StartServer(ServerId, certificate, Parameters(client: false, bidi, uni));
        Assert.IsTrue(PumpUntil(client, server, () => client.HandshakeComplete && server.HandshakeComplete));
        Assert.IsFalse(client.IsClosed, "client closed 0x{0:x}", client.CloseError);
        Assert.IsFalse(server.IsClosed, "server closed 0x{0:x}", server.CloseError);
    }

    private static bool PumpUntil(QuicConnectionCore left, QuicConnectionCore right, Func<bool> done)
    {
        byte[] buffer = new byte[16384];
        for (int i = 0; i < 32 && !done(); i++)
        {
            int count = left.PollTransmit(Now, buffer, out PathInfo path);
            if (count > 0)
            {
                right.HandleDatagram(Now, buffer.AsSpan(0, count), path);
            }

            count = right.PollTransmit(Now, buffer, out path);
            if (count > 0)
            {
                left.HandleDatagram(Now, buffer.AsSpan(0, count), path);
            }
        }

        return done();
    }

    private static async Task<string> ReadUntilEndAsync(ManagedQuicStream stream, CancellationToken cancellationToken)
    {
        byte[] chunk = new byte[32];
        int total = 0;
        while (total < chunk.Length)
        {
            int count = await stream.ReadAsync(chunk.AsMemory(total), cancellationToken);
            if (count == 0)
            {
                break;
            }

            total += count;
        }

        return Encoding.UTF8.GetString(chunk, 0, total);
    }

    private static byte[] Parameters(bool client, ulong bidi, ulong uni)
    {
        var parameters = new QuicTransportParameters
        {
            InitialSourceConnectionId = client ? ClientId : ServerId,
            InitialMaxData = 1 << 20,
            InitialMaxStreamDataBidiLocal = 1 << 20,
            InitialMaxStreamDataBidiRemote = 1 << 20,
            InitialMaxStreamDataUni = 1 << 20,
            InitialMaxStreamsBidi = bidi,
            InitialMaxStreamsUni = uni,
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
#pragma warning restore CA1416
