#pragma warning disable CA1416 // QuicException is the BCL error type. These tests do not start the platform QUIC stack.
using System;
using System.Collections.Generic;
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
/// The connection actor packs concurrent small writes from many streams into fewer datagrams than streams, and a
/// write, a read, an abort, and a dispose on the same connection do not deadlock or fault the value-task source.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class CooperativeActorTests
{
    [TestMethod]
    [Timeout(30000)]
    public async Task SixtyFourSmallWritesShareFewerDatagramsThanStreams()
    {
        const int streams = 64;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, cancel.Token);
        listener.AdvertisedBidirectionalStreams = streams;
        await using ManagedQuicConnection client = await Connect(listener, cancel.Token);
        await using ManagedQuicConnection server = await listener.AcceptConnectionAsync(cancel.Token);

        var outbound = new ManagedQuicStream[streams];
        for (int i = 0; i < streams; i++)
        {
            outbound[i] = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        }

        Assert.IsTrue(client.SessionForTest.ActiveBidirectionalStreams > 1);

        byte[] payload = [1, 2, 3, 4, 5, 6, 7, 8];
        // Keep the server's inbound streams open until after the measurement. Disposing each one sends a FIN, and the
        // global SentDatagrams counter would then include one server datagram per stream alongside the client's writes.
        var inbound = new List<ManagedQuicStream>(streams);
        Task<byte[][]> reading = ReadAll(server, streams, payload.Length, cancel.Token, inbound);
        QuicPathCounters.Enabled = true;
        QuicPathCounters.Snapshot before = QuicPathCounters.Read();

        // Stage every writer before any actor turn can drain. The packing this test names is "the actor packs the writers
        // that have staged", so a burst assembled one writer at a time on a four-vCPU runner is a different measurement:
        // there the actor legitimately packs whatever had landed, and the datagram count tracked the scheduler instead of
        // the actor. Holding the connection gate makes each writer's flush queue its turn instead of running inline, so
        // the turn that runs once the gate drops sees the whole burst. A coalesced 8-byte write only stages, so every
        // call here returns completed and nothing waits on the gate this thread holds.
        client.SessionForTest.RunWithGate(() =>
        {
            for (int i = 0; i < streams; i++)
            {
                outbound[i].WriteAsync(payload, completeWrites: true, cancel.Token).AsTask().GetAwaiter().GetResult();
            }
        });

        byte[][] received = await reading;
        QuicPathCounters.Snapshot sent = QuicPathCounters.Read().Since(before);
        QuicPathCounters.Enabled = false;

        for (int i = 0; i < streams; i++)
        {
            CollectionAssert.AreEqual(payload, received[i], "stream " + i);
        }

        Assert.IsTrue(sent.SentDatagrams > 0, "no datagram was sent");
        Assert.IsTrue(
            sent.SentDatagrams < streams,
            "64 streams sent " + sent.SentDatagrams + " datagrams; the actor did not pack them");

        foreach (ManagedQuicStream stream in inbound)
        {
            await stream.DisposeAsync();
        }
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task OneStreamStillDeliversAndASecondWakesTheActor()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, cancel.Token);
        await using ManagedQuicConnection client = await Connect(listener, cancel.Token);
        await using ManagedQuicConnection server = await listener.AcceptConnectionAsync(cancel.Token);

        ManagedQuicStream alone = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        Task<byte[]> firstRead = ReadStream(server, 4, cancel.Token);
        await alone.WriteAsync(new byte[] { 9, 9, 9, 9 }, completeWrites: true, cancel.Token);
        CollectionAssert.AreEqual(new byte[] { 9, 9, 9, 9 }, await firstRead);

        ManagedQuicStream second = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        Assert.IsTrue(client.SessionForTest.ActiveBidirectionalStreams > 1);
        Task<byte[]> secondRead = ReadStream(server, 4, cancel.Token);
        await second.WriteAsync(new byte[] { 4, 3, 2, 1 }, completeWrites: true, cancel.Token);
        CollectionAssert.AreEqual(new byte[] { 4, 3, 2, 1 }, await secondRead);
        await alone.DisposeAsync();
        await second.DisposeAsync();
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task ALargeWriteSurvivesFlowControlAndCancellation()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, cancel.Token);
        listener.AdvertisedBidirectionalStreams = 4;
        await using ManagedQuicConnection client = await Connect(listener, cancel.Token);
        await using ManagedQuicConnection server = await listener.AcceptConnectionAsync(cancel.Token);

        ManagedQuicStream hold = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        ManagedQuicStream bulk = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        byte[] body = new byte[64 * 1024];
        body[0] = 7;
        body[^1] = 9;
        Task<int> reading = ReadCount(server, body.Length, cancel.Token);
        await bulk.WriteAsync(body, completeWrites: true, cancel.Token);
        Assert.AreEqual(body.Length, await reading);

        using var aborted = new CancellationTokenSource();
        aborted.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(
            () => bulk.WriteAsync(new byte[64 * 1024], aborted.Token).AsTask());
        await hold.DisposeAsync();
        await bulk.DisposeAsync();
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task ALargeSingleStreamWritePrefersTheReceiveReactor()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, cancel.Token);
        await using ManagedQuicConnection client = await Connect(listener, cancel.Token);
        await using ManagedQuicConnection server = await listener.AcceptConnectionAsync(cancel.Token);

        ManagedQuicStream stream = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        Assert.IsFalse(client.SessionForTest.PreferReceiveReactor, "a fresh connection does not prefer the receive reactor");
        byte[] body = new byte[64 * 1024];
        Task<int> reading = ReadCount(server, body.Length, cancel.Token);
        await stream.WriteAsync(body, completeWrites: true, cancel.Token);
        Assert.AreEqual(body.Length, await reading);
        Assert.IsTrue(client.SessionForTest.PreferReceiveReactor, "a large response write prefers the receive reactor");
        await stream.DisposeAsync();
    }
    [TestMethod]
    [Timeout(60000)]
    public async Task WriteReadAbortAndDisposeDoNotDeadlock()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, cancel.Token);
        listener.AdvertisedBidirectionalStreams = 256;
        await using ManagedQuicConnection client = await Connect(listener, cancel.Token);
        await using ManagedQuicConnection server = await listener.AcceptConnectionAsync(cancel.Token);
        byte[] payload = [1, 2, 3, 4];

        int completed = 0;
        for (int i = 0; i < 100; i++)
        {
            ManagedQuicStream left = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
            ManagedQuicStream right = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
            Task read = ReadStream(server, payload.Length, cancel.Token);
            Task write = left.WriteAsync(payload, completeWrites: true, cancel.Token).AsTask();
            Task abort = Task.Run(() => right.Abort(QuicAbortDirection.Both, 0), cancel.Token);
            Task dispose = right.DisposeAsync().AsTask();
            await Task.WhenAll(Settle(write), Settle(read), Settle(abort), Settle(dispose));
            await left.DisposeAsync();
            completed++;
        }

        Assert.AreEqual(100, completed);
        Assert.IsTrue(client.HandshakeCompleted);
        Assert.IsTrue(server.HandshakeCompleted);
    }

    private static async Task Settle(Task work)
    {
        try
        {
            await work.ConfigureAwait(false);
        }
        catch (Exception error) when (error is QuicException or OperationCanceledException or InvalidOperationException)
        {
            if (error is InvalidOperationException)
            {
                throw;
            }
        }
    }

    private static async Task<byte[][]> ReadAll(
        ManagedQuicConnection server,
        int streams,
        int length,
        CancellationToken cancellationToken,
        List<ManagedQuicStream>? keepOpen = null)
    {
        var received = new byte[streams][];
        for (int i = 0; i < streams; i++)
        {
            received[i] = await ReadStream(server, length, cancellationToken, keepOpen);
        }

        return received;
    }

    private static async Task<byte[]> ReadStream(
        ManagedQuicConnection server,
        int length,
        CancellationToken cancellationToken,
        List<ManagedQuicStream>? keepOpen = null)
    {
        ManagedQuicStream inbound = await server.AcceptPeerInitiatedStreamAsync(cancellationToken);
        var buffer = new byte[length];
        int filled = 0;
        while (filled < length)
        {
            int count = await inbound.ReadAsync(buffer.AsMemory(filled), cancellationToken);
            if (count == 0)
            {
                break;
            }

            filled += count;
        }

        if (keepOpen is null)
        {
            await inbound.DisposeAsync();
        }
        else
        {
            keepOpen.Add(inbound);
        }

        return buffer;
    }

    private static async Task<int> ReadCount(ManagedQuicConnection server, int length, CancellationToken cancellationToken)
    {
        ManagedQuicStream inbound = await server.AcceptPeerInitiatedStreamAsync(cancellationToken);
        var buffer = new byte[8192];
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

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}
#pragma warning restore CA1416
