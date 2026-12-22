#pragma warning disable CA1416 // QuicException is the BCL error type. These tests do not start the platform QUIC stack.
using System;
using System.Buffers;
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
/// The receive loop hands a parked small read its bytes while it still holds the connection gate, so that read resumes on
/// memory it already owns and never takes the gate at all. These tests cover the cases that shape must not break: a read
/// larger than the slab, a FIN that arrives while a read is parked, a cancel and an abort that race the handoff, a
/// connection close that has to wake a parked read, and a transfer that crosses the receive window many times so a credit
/// update that was dropped would stall it.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class QuicReadHandoffTests
{
    // Below the stream's read-ahead slab, so every one of these reads is a shape the handoff can serve.
    private const int SmallReadBytes = 256;

    [TestMethod]
    [Timeout(120000)]
    public async Task SeveralSmallReadersPastTheConnectionWindowNeverStall()
    {
        // 8 streams of 768 KiB is 6 MiB through one connection, so the 1 MiB connection window is crossed six times. E4
        // deferred the MAX_DATA credit on this exact path and the transfer stopped a little past 1 MiB; this is the gate.
        // Each stream answers one small request with a whole body, so no stream can be blocked behind its own unread echo
        // and the only way the transfer stops is a credit update that did not leave.
        const int streams = 8;
        const int perStream = 768 * 1024;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, cancel.Token);
        listener.AdvertisedBidirectionalStreams = streams;
        await using ManagedQuicConnection client = await Connect(listener, cancel.Token);
        await using ManagedQuicConnection server = await listener.AcceptConnectionAsync(cancel.Token);

        byte[] body = new byte[perStream];
        for (int i = 0; i < body.Length; i++)
        {
            body[i] = (byte)i;
        }

        // One accept runs at a time: the connection queues peer streams in arrival order.
        Task serving = Task.Run(async () =>
        {
            var accepted = new ManagedQuicStream[streams];
            for (int i = 0; i < streams; i++)
            {
                accepted[i] = await server.AcceptPeerInitiatedStreamAsync(cancel.Token);
            }

            var answering = new Task[streams];
            for (int i = 0; i < streams; i++)
            {
                int index = i;
                answering[index] = Answer(accepted[index], body, cancel.Token);
            }

            await Task.WhenAll(answering);
        }, cancel.Token);

        var opened = new ManagedQuicStream[streams];
        for (int i = 0; i < streams; i++)
        {
            opened[i] = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        }

        var reading = new Task[streams];
        for (int i = 0; i < streams; i++)
        {
            int index = i;
            reading[index] = Task.Run(async () =>
            {
                ManagedQuicStream stream = opened[index];
                await stream.WriteAsync(new byte[] { 0x01 }, completeWrites: true, cancel.Token);
                int got = await ReadSmall(stream, perStream, cancel.Token);
                Assert.AreEqual(perStream, got, "response length on stream " + index);
                Assert.AreEqual(0, await stream.ReadAsync(new byte[1], cancel.Token), "end of stream on stream " + index);
                await stream.DisposeAsync();
            }, cancel.Token);
        }

        await Task.WhenAll(reading);
        await serving;
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task AOneByteReaderTakesEveryByteOfASmallResponse()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, cancel.Token);
        await using ManagedQuicConnection client = await Connect(listener, cancel.Token);
        await using ManagedQuicConnection server = await listener.AcceptConnectionAsync(cancel.Token);

        byte[] payload = new byte[200];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i * 7);
        }

        Task echoing = Task.Run(async () =>
        {
            ManagedQuicStream inbound = await server.AcceptPeerInitiatedStreamAsync(cancel.Token);
            Assert.AreEqual(payload.Length, await ReadSmall(inbound, payload.Length, cancel.Token));
            await inbound.WriteAsync(payload, completeWrites: true, cancel.Token);
            await inbound.DisposeAsync();
        }, cancel.Token);

        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await outbound.WriteAsync(payload, completeWrites: true, cancel.Token);
        byte[] got = new byte[payload.Length];
        for (int i = 0; i < got.Length; i++)
        {
            int count = await outbound.ReadAsync(got.AsMemory(i, 1), cancel.Token);
            Assert.AreEqual(1, count, "byte " + i);
        }

        Assert.AreEqual(0, await outbound.ReadAsync(new byte[1], cancel.Token), "end of stream");
        await outbound.DisposeAsync();
        await echoing;
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task AReadAtLeastTheSlabTakesTheBulkPathAndEveryByte()
    {
        const int length = 4096;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, cancel.Token);
        await using ManagedQuicConnection client = await Connect(listener, cancel.Token);
        await using ManagedQuicConnection server = await listener.AcceptConnectionAsync(cancel.Token);

        byte[] body = new byte[length];
        for (int i = 0; i < body.Length; i++)
        {
            body[i] = (byte)(i ^ 0x5A);
        }

        Task echoing = Task.Run(async () =>
        {
            ManagedQuicStream inbound = await server.AcceptPeerInitiatedStreamAsync(cancel.Token);
            Assert.AreEqual(length, await ReadSmall(inbound, length, cancel.Token));
            await inbound.WriteAsync(body, completeWrites: true, cancel.Token);
            await inbound.DisposeAsync();
        }, cancel.Token);

        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await outbound.WriteAsync(body, completeWrites: true, cancel.Token);

        // One read larger than the slab: the bytes go straight into the caller's buffer, and the second read is the end.
        byte[] got = new byte[length];
        int filled = 0;
        while (filled < length)
        {
            int count = await outbound.ReadAsync(got.AsMemory(filled), cancel.Token);
            Assert.AreNotEqual(0, count, "the stream ended after " + filled + " bytes");
            filled += count;
        }

        CollectionAssert.AreEqual(body, got);
        Assert.AreEqual(0, await outbound.ReadAsync(new byte[64], cancel.Token), "end of stream");
        await outbound.DisposeAsync();
        await echoing;
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task AFinWithNoBytesWakesAParkedReadWithZero()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, cancel.Token);
        await using ManagedQuicConnection client = await Connect(listener, cancel.Token);
        await using ManagedQuicConnection server = await listener.AcceptConnectionAsync(cancel.Token);

        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await outbound.WriteAsync(new byte[] { 0x11 }, cancel.Token);
        ManagedQuicStream inbound = await server.AcceptPeerInitiatedStreamAsync(cancel.Token);
        Assert.AreEqual(1, await inbound.ReadAsync(new byte[4], cancel.Token));

        // The read is parked before the peer sends anything else. A FIN-only frame has to detach it with a zero, and it
        // must not take the connection gate to learn that.
        ValueTask<int> parked = outbound.ReadAsync(new byte[SmallReadBytes], cancel.Token);
        Assert.IsFalse(parked.IsCompleted, "the read must park: the peer has sent no byte of its own");

        await inbound.DisposeAsync();
        Assert.AreEqual(0, await parked, "a FIN with no bytes reads as end of stream");
        await outbound.DisposeAsync();
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task ACancelWhileParkedBeatsTheHandoffAndTheStreamStaysUsable()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, cancel.Token);
        await using ManagedQuicConnection client = await Connect(listener, cancel.Token);
        await using ManagedQuicConnection server = await listener.AcceptConnectionAsync(cancel.Token);

        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await outbound.WriteAsync(new byte[] { 0x22 }, cancel.Token);
        ManagedQuicStream inbound = await server.AcceptPeerInitiatedStreamAsync(cancel.Token);
        Assert.AreEqual(1, await inbound.ReadAsync(new byte[4], cancel.Token));

        using var readCancel = new CancellationTokenSource();
        ValueTask<int> parked = outbound.ReadAsync(new byte[SmallReadBytes], readCancel.Token);
        Assert.IsFalse(parked.IsCompleted);
        readCancel.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () => await parked);

        // The cancelled read detached itself. The bytes the peer sends now have to be delivered to the next read, which
        // proves the handoff did not consume the ring for a reader that had already gone.
        byte[] payload = [1, 2, 3, 4, 5, 6, 7, 8];
        await inbound.WriteAsync(payload, completeWrites: true, cancel.Token);
        Assert.AreEqual(payload.Length, await ReadSmall(outbound, payload.Length, cancel.Token));
        Assert.AreEqual(0, await outbound.ReadAsync(new byte[8], cancel.Token), "end of stream");
        await outbound.DisposeAsync();
        await inbound.DisposeAsync();
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task AReadAbortWhileParkedReportsTheAbortInsteadOfBytes()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, cancel.Token);
        await using ManagedQuicConnection client = await Connect(listener, cancel.Token);
        await using ManagedQuicConnection server = await listener.AcceptConnectionAsync(cancel.Token);

        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await outbound.WriteAsync(new byte[] { 0x33 }, cancel.Token);
        ManagedQuicStream inbound = await server.AcceptPeerInitiatedStreamAsync(cancel.Token);
        Assert.AreEqual(1, await inbound.ReadAsync(new byte[4], cancel.Token));

        ValueTask<int> parked = outbound.ReadAsync(new byte[SmallReadBytes], cancel.Token);
        Assert.IsFalse(parked.IsCompleted, "the read must park: the peer has sent no byte of its own");

        outbound.Abort(QuicAbortDirection.Read, 9);
        QuicException abortedRead = await Assert.ThrowsExactlyAsync<QuicException>(async () => await parked);
        Assert.AreEqual(9, abortedRead.ApplicationErrorCode);

        // The local read fails as soon as the abort flag is published. STOP_SENDING still has to reach the peer
        // before its send side is closed (RFC 9000 section 3.5). A write that races ahead of that frame is accepted.
        while (!inbound.PeerStoppedSending)
        {
            await Task.Delay(1, cancel.Token);
        }

        QuicException rejected = await Assert.ThrowsExactlyAsync<QuicException>(async () =>
            await inbound.WriteAsync(new byte[] { 0x44 }, completeWrites: true, cancel.Token));
        Assert.AreEqual(9, rejected.ApplicationErrorCode);
        QuicException after = await Assert.ThrowsExactlyAsync<QuicException>(
            async () => _ = await outbound.ReadAsync(new byte[SmallReadBytes], cancel.Token));
        Assert.AreEqual(9, after.ApplicationErrorCode);
        await outbound.DisposeAsync();
        await inbound.DisposeAsync();
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task ABulkReadAbortWhileParkedReportsTheAbortInsteadOfBytes()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, cancel.Token);
        await using ManagedQuicConnection client = await Connect(listener, cancel.Token);
        await using ManagedQuicConnection server = await listener.AcceptConnectionAsync(cancel.Token);

        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await outbound.WriteAsync(new byte[] { 0x33 }, cancel.Token);
        ManagedQuicStream inbound = await server.AcceptPeerInitiatedStreamAsync(cancel.Token);
        Assert.AreEqual(1, await inbound.ReadAsync(new byte[4], cancel.Token));

        ValueTask<int> parked = outbound.ReadAsync(new byte[4096], cancel.Token);
        Assert.IsFalse(parked.IsCompleted);

        outbound.Abort(QuicAbortDirection.Read, -4);
        QuicException aborted = await Assert.ThrowsExactlyAsync<QuicException>(async () => await parked);
        Assert.AreEqual(0, aborted.ApplicationErrorCode);

        QuicException after = await Assert.ThrowsExactlyAsync<QuicException>(
            async () => _ = await outbound.ReadAsync(new byte[4096], cancel.Token));
        Assert.AreEqual(0, after.ApplicationErrorCode);
        await outbound.DisposeAsync();
        await inbound.DisposeAsync();
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task AConnectionCloseWakesAParkedReadWithZero()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, cancel.Token);
        await using ManagedQuicConnection client = await Connect(listener, cancel.Token);
        await using ManagedQuicConnection server = await listener.AcceptConnectionAsync(cancel.Token);

        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await outbound.WriteAsync(new byte[] { 0x55 }, cancel.Token);
        ManagedQuicStream inbound = await server.AcceptPeerInitiatedStreamAsync(cancel.Token);
        Assert.AreEqual(1, await inbound.ReadAsync(new byte[4], cancel.Token));

        ValueTask<int> parked = outbound.ReadAsync(new byte[SmallReadBytes], cancel.Token);
        Assert.IsFalse(parked.IsCompleted, "the read parks: the peer has sent nothing");

        // Closing the peer ends the connection, and the parked read has to observe that without waiting for a datagram
        // that will never come.
        await inbound.DisposeAsync();
        await server.CloseAsync(0, cancel.Token);
        Assert.AreEqual(0, await parked, "a closed connection reads as end of stream");
        await outbound.DisposeAsync();
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task AStreamThatIsNeverParkedCostsTheHandoffNothing()
    {
        // The handoff tests one volatile flag per readable stream and copies nothing when no read is waiting. A stream whose
        // reader takes everything in one large read must still see the whole body, which is what proves the flag is cleared
        // rather than left set by a previous reader.
        const int length = 64 * 1024;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, cancel.Token);
        await using ManagedQuicConnection client = await Connect(listener, cancel.Token);
        await using ManagedQuicConnection server = await listener.AcceptConnectionAsync(cancel.Token);

        byte[] body = new byte[length];
        RandomNumberGenerator.Fill(body);

        Task echoing = Task.Run(async () =>
        {
            ManagedQuicStream inbound = await server.AcceptPeerInitiatedStreamAsync(cancel.Token);
            byte[] buffer = new byte[length];
            int filled = 0;
            while (filled < length)
            {
                int count = await inbound.ReadAsync(buffer.AsMemory(filled), cancel.Token);
                if (count == 0)
                {
                    break;
                }

                filled += count;
            }

            Assert.AreEqual(length, filled);
            await inbound.WriteAsync(body, completeWrites: true, cancel.Token);
            await inbound.DisposeAsync();
        }, cancel.Token);

        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await outbound.WriteAsync(body, completeWrites: true, cancel.Token);

        byte[] got = new byte[length];
        int read = 0;
        while (read < length)
        {
            int count = await outbound.ReadAsync(got.AsMemory(read), cancel.Token);
            if (count == 0)
            {
                break;
            }

            read += count;
        }

        Assert.AreEqual(length, read);
        CollectionAssert.AreEqual(body, got);
        await outbound.DisposeAsync();
        await echoing;
    }

    [TestMethod]
    public void AHandoffForAStreamWithNoParkedReadIsRefused()
    {
        // The unit-level shape: the session asks a stream whether it can take a handoff before it copies anything, and a
        // stream nobody is reading answers no. This is what keeps the wake path free of a copy per readable stream.
        using X509Certificate2 certificate = Certificate();
        using var core = new QuicConnectionCore();
        var transport = new NullTransport();
        using var session = new QuicConnectionSession(
            core,
            transport,
            new IPEndPoint(IPAddress.Loopback, 5000),
            new IPEndPoint(IPAddress.Loopback, 5001),
            ownsTransport: false);
        var stream = new ManagedQuicStream(session, 0, QuicStreamType.Bidirectional);
        session.AddStream(stream);

        Assert.IsFalse(stream.MayTakePrePulledRead, "no read is parked, so nothing may be handed off");
        Assert.AreEqual(-1, stream.TryBeginPrePull(), "a handoff with no parked read reports nothing to copy");
        session.RetireStream(stream);
    }

    [TestMethod]
    public async Task SecondSmallReadAfterDrainedPrePullParksWithoutGateAndTakesNextHandoff()
    {
        using var core = new QuicConnectionCore();
        var transport = new NullTransport();
        using var session = new QuicConnectionSession(
            core,
            transport,
            new IPEndPoint(IPAddress.Loopback, 5000),
            new IPEndPoint(IPAddress.Loopback, 5001),
            ownsTransport: false);
        var stream = new ManagedQuicStream(session, 0, QuicStreamType.Bidirectional);
        session.AddStream(stream);

        // First small read parks directly at generation 0.
        byte[] firstBuf = new byte[16];
        ValueTask<int> firstRead = stream.ReadAsync(firstBuf, CancellationToken.None);
        Assert.IsFalse(firstRead.IsCompleted);
        Assert.IsTrue(stream.MayTakePrePulledRead);
        Assert.AreEqual(0, stream.TryBeginPrePull());

        // Deliver a first frame smaller than ReadAheadBytes (coreDrained == true).
        byte[] slab1 = ArrayPool<byte>.Shared.Rent(ManagedQuicStream.ReadAheadBytes);
        slab1[0] = 0xA1;
        slab1[1] = 0xB2;
        Assert.IsTrue(stream.FinishPrePull(slab1, 2, new ManagedQuicStream.PrePullFacts { CoreDrained = true }, out bool consumed1, out ManagedQuicStream.ReadOp? woken1));
        Assert.IsTrue(consumed1);
        Assert.IsNotNull(woken1);
        stream.AdvanceReadOffset(2);
        woken1.Wake();

        Assert.AreEqual(2, await firstRead);
        Assert.AreEqual(0xA1, firstBuf[0]);
        Assert.AreEqual(0xB2, firstBuf[1]);

        // Hold the connection gate on this thread while issuing the second small read on a separate thread. Because the first
        // handoff drained the core ring at generation 1, the second read must park immediately without acquiring _gate.
        object gate = SessionGate(session);
        byte[] secondBuf = new byte[16];
        ValueTask<int> secondRead;
        lock (gate)
        {
            Task<ValueTask<int>> parkTask = Task.Run(() => stream.ReadAsync(secondBuf, CancellationToken.None));
            Assert.IsTrue(parkTask.Wait(TimeSpan.FromSeconds(5)), "second read after drained handoff must park without taking _gate");
            secondRead = parkTask.Result;
            Assert.IsFalse(secondRead.IsCompleted, "second read after drained handoff must stay parked until next delivery");
            Assert.IsTrue(stream.MayTakePrePulledRead);
            Assert.AreEqual(2, stream.TryBeginPrePull());

            byte[] slab2 = ArrayPool<byte>.Shared.Rent(ManagedQuicStream.ReadAheadBytes);
            slab2[0] = 0xC3;
            Assert.IsTrue(stream.FinishPrePull(slab2, 1, new ManagedQuicStream.PrePullFacts { ReadClosed = true, CoreDrained = true }, out bool consumed2, out ManagedQuicStream.ReadOp? woken2));
            Assert.IsTrue(consumed2);
            Assert.IsNotNull(woken2);
            stream.AdvanceReadOffset(3);
            woken2.Wake();
        }

        Assert.AreEqual(1, await secondRead);
        Assert.AreEqual(0xC3, secondBuf[0]);
        Assert.AreEqual(0, await stream.ReadAsync(secondBuf, CancellationToken.None), "EOF served from read-ahead closed flag without gate");
        session.RetireStream(stream);
    }

    [TestMethod]
    public async Task UnparkedPrePullAfterDrainedSmallReadStagesSlabForNextRead()
    {
        using var core = new QuicConnectionCore();
        var transport = new NullTransport();
        using var session = new QuicConnectionSession(
            core,
            transport,
            new IPEndPoint(IPAddress.Loopback, 5000),
            new IPEndPoint(IPAddress.Loopback, 5001),
            ownsTransport: false);
        var stream = new ManagedQuicStream(session, 0, QuicStreamType.Bidirectional);
        session.AddStream(stream);

        // Perform one parked small read + delivery to establish small-read affinity and drain the first slab.
        byte[] firstBuf = new byte[8];
        ValueTask<int> firstRead = stream.ReadAsync(firstBuf, CancellationToken.None);
        byte[] slab1 = ArrayPool<byte>.Shared.Rent(ManagedQuicStream.ReadAheadBytes);
        slab1[0] = 0x10;
        Assert.IsTrue(stream.FinishPrePull(slab1, 1, new ManagedQuicStream.PrePullFacts { CoreDrained = true }, out _, out ManagedQuicStream.ReadOp? woken1));
        stream.AdvanceReadOffset(1);
        woken1!.Wake();
        Assert.AreEqual(1, await firstRead);

        // No second read is parked yet, but the stream drained a small read so an arriving frame can stage a slab directly.
        Assert.IsTrue(stream.MayTakePrePulledRead);
        Assert.AreEqual(1, stream.TryBeginPrePull());
        byte[] slab2 = ArrayPool<byte>.Shared.Rent(ManagedQuicStream.ReadAheadBytes);
        slab2[0] = 0x20;
        slab2[1] = 0x30;
        Assert.IsTrue(stream.FinishPrePull(slab2, 2, new ManagedQuicStream.PrePullFacts { ReadClosed = true, CoreDrained = true }, out bool consumed2, out ManagedQuicStream.ReadOp? woken2));
        Assert.IsTrue(consumed2);
        Assert.IsNull(woken2, "no read was parked, so FinishPrePull stages the slab without waking a ReadOp");
        stream.AdvanceReadOffset(3);

        // Next read must complete synchronously from the staged slab on another thread even while _gate is held here.
        object gate = SessionGate(session);
        byte[] secondBuf = new byte[8];
        lock (gate)
        {
            Task<ValueTask<int>> readTask = Task.Run(() => stream.ReadAsync(secondBuf, CancellationToken.None));
            Assert.IsTrue(readTask.Wait(TimeSpan.FromSeconds(5)), "staged read-ahead must not wait for _gate");
            ValueTask<int> secondRead = readTask.Result;
            Assert.IsTrue(secondRead.IsCompletedSuccessfully);
            Assert.AreEqual(2, secondRead.Result);
            Assert.AreEqual(0x20, secondBuf[0]);
            Assert.AreEqual(0x30, secondBuf[1]);
        }

        Assert.AreEqual(0, await stream.ReadAsync(secondBuf, CancellationToken.None));
        session.RetireStream(stream);
    }

    private static object SessionGate(QuicConnectionSession session) =>
        typeof(QuicConnectionSession).GetField("_gate", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(session)!;

    [TestMethod]
    [Timeout(20000)]
    public async Task TwoFrameSmallResponseOverSeparateDeliveriesTransfersCleanly()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate, cancel.Token);
        await using ManagedQuicConnection client = await Connect(listener, cancel.Token);
        await using ManagedQuicConnection server = await listener.AcceptConnectionAsync(cancel.Token);

        byte[] frame1 = [0x01, 0x04, 0xAA, 0xBB, 0xCC, 0xDD];
        byte[] frame2 = [0x00, 0x05, 0x11, 0x22, 0x33, 0x44, 0x55];

        Task responding = Task.Run(async () =>
        {
            ManagedQuicStream inbound = await server.AcceptPeerInitiatedStreamAsync(cancel.Token);
            Assert.AreEqual(1, await inbound.ReadAsync(new byte[4], cancel.Token));
            await inbound.WriteAsync(frame1, completeWrites: false, cancel.Token);
            await Task.Delay(25, cancel.Token);
            await inbound.WriteAsync(frame2, completeWrites: true, cancel.Token);
            await inbound.DisposeAsync();
        }, cancel.Token);

        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await outbound.WriteAsync(new byte[] { 0x07 }, completeWrites: true, cancel.Token);

        byte[] got1 = new byte[frame1.Length];
        int n1 = 0;
        while (n1 < got1.Length)
        {
            n1 += await outbound.ReadAsync(got1.AsMemory(n1), cancel.Token);
        }

        CollectionAssert.AreEqual(frame1, got1);

        byte[] got2 = new byte[frame2.Length];
        int n2 = 0;
        while (n2 < got2.Length)
        {
            n2 += await outbound.ReadAsync(got2.AsMemory(n2), cancel.Token);
        }

        CollectionAssert.AreEqual(frame2, got2);
        Assert.AreEqual(0, await outbound.ReadAsync(new byte[4], cancel.Token));
        await outbound.DisposeAsync();
        await responding;
    }

    private static async Task Answer(ManagedQuicStream inbound, byte[] body, CancellationToken cancellationToken)
    {
        byte[] request = new byte[8];
        while (await inbound.ReadAsync(request, cancellationToken) > 0)
        {
        }

        const int chunk = 1024;
        int sent = 0;
        while (sent < body.Length)
        {
            int take = Math.Min(chunk, body.Length - sent);
            bool last = sent + take == body.Length;
            await inbound.WriteAsync(body.AsMemory(sent, take), completeWrites: last, cancellationToken);
            sent += take;
        }

        await inbound.DisposeAsync();
    }

    private static async Task<int> ReadSmall(ManagedQuicStream stream, int length, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[SmallReadBytes];
        int filled = 0;
        while (filled < length)
        {
            int count = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(SmallReadBytes, length - filled)), cancellationToken);
            if (count == 0)
            {
                break;
            }

            filled += count;
        }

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

    [TestMethod]
    public void PrePullRefusesAStreamWithNoParkedRead()
    {
        using var core = new QuicConnectionCore();
        var transport = new NullTransport();
        using var session = new QuicConnectionSession(
            core,
            transport,
            new IPEndPoint(IPAddress.Loopback, 5000),
            new IPEndPoint(IPAddress.Loopback, 5001),
            ownsTransport: false);
        var stream = new ManagedQuicStream(session, 0, QuicStreamType.Bidirectional);
        session.AddStream(stream);

        byte[]? spare = null;
        Assert.IsFalse(stream.TryPrePull(core, 0, ref spare, out bool consumed, out ManagedQuicStream.ReadOp? woken, out long newOffset, out bool countPositive));
        Assert.IsFalse(consumed);
        Assert.IsNull(woken);
        Assert.AreEqual(0, newOffset);
        Assert.IsFalse(countPositive);
        Assert.IsNull(spare, "a refused pre-pull must not rent a slab");
        session.RetireStream(stream);
    }

    [TestMethod]
    public async Task PrePullOnAnEmptyOpenStreamRecordsTheDrainedGeneration()
    {
        using var core = new QuicConnectionCore();
        var transport = new NullTransport();
        using var session = new QuicConnectionSession(
            core,
            transport,
            new IPEndPoint(IPAddress.Loopback, 5000),
            new IPEndPoint(IPAddress.Loopback, 5001),
            ownsTransport: false);
        var stream = new ManagedQuicStream(session, 0, QuicStreamType.Bidirectional);
        session.AddStream(stream);

        byte[] buffer = new byte[16];
        ValueTask<int> read = stream.ReadAsync(buffer, CancellationToken.None);
        Assert.IsFalse(read.IsCompleted);
        Assert.IsTrue(stream.MayTakePrePulledRead);

        byte[]? spare = null;
        Assert.IsTrue(stream.TryPrePull(core, 0, ref spare, out bool consumed, out ManagedQuicStream.ReadOp? woken, out long newOffset, out bool countPositive));
        Assert.IsFalse(consumed);
        Assert.IsNull(woken, "nothing was delivered, so the parked read stays parked");
        Assert.AreEqual(0, newOffset);
        Assert.IsFalse(countPositive);
        Assert.IsNotNull(spare, "the rented slab is kept for the next pre-pull");

        stream.Abort(QuicAbortDirection.Read, 0);
        await Assert.ThrowsExceptionAsync<QuicException>(async () => await read);
        session.RetireStream(stream);
    }

    [TestMethod]
    public async Task PrePullInstallsAPeerResetForAParkedRead()
    {
        using X509Certificate2 certificate = Certificate();
        using var core = new QuicConnectionCore();
        byte[] serverId = [0x51, 0x51, 0x51, 0x51];
        core.StartServer(serverId, certificate, ServerParameters(serverId));
        var transport = new NullTransport();
        using var session = new QuicConnectionSession(
            core,
            transport,
            new IPEndPoint(IPAddress.Loopback, 5000),
            new IPEndPoint(IPAddress.Loopback, 5001),
            ownsTransport: false);
        var stream = new ManagedQuicStream(session, 0, QuicStreamType.Bidirectional);
        session.AddStream(stream);

        Span<byte> frame = stackalloc byte[24];
        var reset = new QuicFrame { Kind = QuicFrameKind.ResetStream, StreamId = 0, ErrorCode = 7, Limit = 0 };
        int written = QuicFrameWriter.Write(in reset, default, frame);
        core.InjectApplicationPayload(frame[..written]);

        byte[] buffer = new byte[16];
        ValueTask<int> read = stream.ReadAsync(buffer, CancellationToken.None);
        Assert.IsFalse(read.IsCompleted);

        byte[]? spare = null;
        Assert.IsTrue(stream.TryPrePull(core, 0, ref spare, out bool consumed, out ManagedQuicStream.ReadOp? woken, out long newOffset, out bool countPositive));
        Assert.IsFalse(consumed);
        Assert.IsNotNull(woken, "the parked read is woken to observe the reset");
        Assert.AreEqual(0, newOffset);
        Assert.IsFalse(countPositive);
        woken.Wake();
        await Assert.ThrowsExceptionAsync<QuicException>(async () => await read);
        session.RetireStream(stream);
    }

    private static byte[] ServerParameters(byte[] serverId)
    {
        var parameters = new QuicTransportParameters
        {
            InitialSourceConnectionId = serverId,
            OriginalDestinationConnectionId = serverId,
            InitialMaxData = 1 << 20,
            InitialMaxStreamDataBidiLocal = 1 << 20,
            InitialMaxStreamDataBidiRemote = 1 << 20,
            InitialMaxStreamDataUni = 1 << 20,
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
