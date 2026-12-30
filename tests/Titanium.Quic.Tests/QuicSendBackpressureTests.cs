#pragma warning disable CA1416 // QuicException is the BCL error type. These tests do not start the platform QUIC stack.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

/// <summary>
/// A write parks when a stream or the connection already holds too many unsent bytes, so a slow reader
/// cannot make the sender queue an entire response.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class QuicSendBackpressureTests
{
    private const int ChunkBytes = 64 * 1024;

    private const int PauseBytes = QuicFlow.StreamSendPauseBytes;
    private const int BetweenMarksBytes = (QuicFlow.StreamSendPauseBytes + QuicFlow.StreamSendResumeBytes) / 2;

    [TestMethod]
    [Timeout(20000)]
    public async Task ASlowReaderKeepsQueuedBytesBounded()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(4, default, cancel.Token);
        byte[] chunk = Pattern(ChunkBytes, 1);
        Task writer = FillUntilPaused(session.Outbound, chunk, 4 * 1024 * 1024, cancel.Token);

        await WaitUntil(() => session.Outbound.SendPaused, cancel.Token);
        session.Client.SessionForTest.SetHoldSendResumeForTest(true);
        Assert.IsTrue(session.Outbound.SendPaused, "the writer parked once unsent bytes reached the pause mark");
        Assert.IsFalse(writer.IsCompleted, "the writer is still waiting while the reader is idle");
        Assert.IsTrue(
            session.Outbound.UnsentSendBytes <= PauseBytes + ChunkBytes,
            "unsent bytes stayed near the pause mark: " + session.Outbound.UnsentSendBytes);

        session.Client.SessionForTest.SetHoldSendResumeForTest(false);
        await ReadExact(session.Inbound, 4 * 1024 * 1024, cancel.Token);
        await writer;
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task APausedStreamResumesAndDeliversEveryByte()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(4, default, cancel.Token);
        const int total = 4 * 1024 * 1024;
        byte[] expected = Pattern(total, 7);
        Task writer = WriteAll(session.Outbound, expected, cancel.Token);

        await WaitUntil(() => session.Outbound.SendPaused, cancel.Token);
        byte[] got = await ReadExact(session.Inbound, total, cancel.Token);
        await writer;
        CollectionAssert.AreEqual(expected, got);
        Assert.IsFalse(session.Outbound.SendPaused);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task ASecondStreamKeepsMovingWhileTheFirstIsPaused()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(8, default, cancel.Token);
        byte[] chunk = Pattern(ChunkBytes, 3);
        Task paused = FillUntilPaused(session.Outbound, chunk, 4 * 1024 * 1024, cancel.Token);
        await WaitUntil(() => session.Outbound.SendPaused, cancel.Token);

        // Drain the first stream in the background so connection credit returns, then prove the
        // second stream finishes before the first transfer does.
        Task drainFirst = ReadExact(session.Inbound, 4 * 1024 * 1024, cancel.Token);

        ManagedQuicStream secondOut = await session.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await secondOut.WriteAsync(new byte[] { 2 }, cancel.Token);
        ManagedQuicStream secondIn = await session.Server.AcceptPeerInitiatedStreamAsync(cancel.Token);
        byte[] opened = new byte[1];
        Assert.AreEqual(1, await secondIn.ReadAsync(opened, cancel.Token));
        byte[] payload = Pattern(32 * 1024, 9);
        Task secondWrite = secondOut.WriteAsync(payload, cancel.Token).AsTask();
        byte[] secondGot = await ReadExact(secondIn, payload.Length, cancel.Token);
        await secondWrite;
        CollectionAssert.AreEqual(payload, secondGot);

        await drainFirst;
        await paused;
        await secondOut.DisposeAsync();
        await secondIn.DisposeAsync();
    }

    [TestMethod]
    [Timeout(20000)]
    [DataRow(true, DisplayName = "the client cancels its upload")]
    [DataRow(false, DisplayName = "the server stops reading a finished upload")]
    public async Task UnreadUploadsDoNotUseUpTheConnection(bool clientCancels)
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(4, default, cancel.Token);
        byte[] chunk = Pattern(ChunkBytes, 5);
        int uploads = (int)(QuicFlow.ReceiveWindowBytes / ChunkBytes) * 2;
        byte[] first = new byte[1];
        for (int i = 0; i < uploads; i++)
        {
            await using ManagedQuicStream upload = await session.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
            await upload.WriteAsync(chunk, cancel.Token);
            await using ManagedQuicStream unread = await session.Server.AcceptPeerInitiatedStreamAsync(cancel.Token);
            Assert.AreEqual(1, await unread.ReadAsync(first, cancel.Token));
            if (clientCancels)
            {
                upload.Abort(QuicAbortDirection.Write, 0x10c);
            }
            else
            {
                upload.CompleteWrites();
                unread.Abort(QuicAbortDirection.Read, 0x10c);
            }
        }

        // The connection still has room for a whole upload.
        Task write = WriteAll(session.Outbound, chunk, cancel.Token);
        byte[] got = await ReadExact(session.Inbound, chunk.Length, cancel.Token);
        await write;
        CollectionAssert.AreEqual(chunk, got);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task ADisposedShellWithAStagedFinIsNotReusedByTheNextStream()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(4, default, cancel.Token);
        ManagedQuicStream upload = await session.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        Assert.AreEqual(4L, upload.Id);
        await upload.WriteAsync(new byte[] { 7 }, cancel.Token);
        ManagedQuicStream unread = await session.Server.AcceptPeerInitiatedStreamAsync(cancel.Token);
        Assert.AreEqual(4L, unread.Id);
        byte[] first = new byte[1];
        Assert.AreEqual(1, await unread.ReadAsync(first, cancel.Token));

        using var paused = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        upload.AfterStagedFinTakenForTest = () =>
        {
            paused.Set();
            release.Wait(TimeSpan.FromSeconds(10));
        };

        ManagedQuicStream? next = null;
        try
        {
            upload.CompleteWrites();
            Assert.IsTrue(paused.Wait(TimeSpan.FromSeconds(10), cancel.Token), "the actor paused after taking the staged FIN");
            upload.Dispose();
            Assert.AreEqual(0, session.Client.PooledStreamShells, "a shell with a staged FIN in the actor is not returned to the pool");
            next = await session.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
            Assert.AreEqual(8L, next.Id);
            Assert.AreNotSame(upload, next, "stream 8 did not reuse the shell still owned by the stream 4 actor");

            release.Set();
            await next.WriteAsync(new byte[] { 9 }, cancel.Token);
            ManagedQuicStream nextIn = await session.Server.AcceptPeerInitiatedStreamAsync(cancel.Token);
            Assert.AreEqual(8L, nextIn.Id);
            byte[] payload = new byte[1];
            Assert.AreEqual(1, await nextIn.ReadAsync(payload, cancel.Token), "the FIN for stream 4 did not end stream 8 early");
            Assert.AreEqual((byte)9, payload[0]);
            await nextIn.DisposeAsync();
        }
        finally
        {
            upload.AfterStagedFinTakenForTest = null;
            release.Set();
            upload.Dispose();
            if (next is not null)
            {
                await next.DisposeAsync();
            }

            await unread.DisposeAsync();
        }
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task AnEmptyFinInTheLargeSlotStillEndsTheStream()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(8, default, cancel.Token);
        ManagedQuicStream spare = await session.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await spare.WriteAsync(new byte[] { 2 }, cancel.Token);
        await spare.FlushBufferedAsync(cancel.Token);
        ManagedQuicStream spareIn = await session.Server.AcceptPeerInitiatedStreamAsync(cancel.Token);
        byte[] opened = new byte[1];
        Assert.AreEqual(1, await spareIn.ReadAsync(opened, cancel.Token));

        ManagedQuicStream upload = await session.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await upload.WriteAsync(new byte[] { 3 }, cancel.Token);
        await upload.FlushBufferedAsync(cancel.Token);
        ManagedQuicStream peer = await session.Server.AcceptPeerInitiatedStreamAsync(cancel.Token);
        byte[] first = new byte[1];
        Assert.AreEqual(1, await peer.ReadAsync(first, cancel.Token));

        // Hold the small stage busy so the empty FIN cannot stage and takes the large slot instead.
        typeof(ManagedQuicStream)
            .GetField("_stageGate", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(upload, 1);
        ValueTask pending;
        try
        {
            pending = upload.WriteAsync(ReadOnlyMemory<byte>.Empty, completeWrites: true, cancel.Token);
        }
        finally
        {
            typeof(ManagedQuicStream)
                .GetField("_stageGate", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(upload, 0);
        }

        session.Client.SessionForTest.RequestFlush();
        await pending;
        await upload.FlushBufferedAsync(cancel.Token);
        byte[] final = new byte[1];
        Assert.AreEqual(0, await peer.ReadAsync(final, cancel.Token), "the empty FIN ended the stream");

        await upload.DisposeAsync();
        await peer.DisposeAsync();
        await spare.DisposeAsync();
        await spareIn.DisposeAsync();
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task AClientResetEndsAPausedWrite()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(4, default, cancel.Token);
        byte[] chunk = Pattern(ChunkBytes, 4);
        Task writer = FillUntilPaused(session.Outbound, chunk, 4 * 1024 * 1024, cancel.Token);
        await WaitUntil(() => session.Outbound.SendPaused, cancel.Token);
        session.Client.SessionForTest.SetHoldSendResumeForTest(true);

        session.Inbound.Abort(QuicAbortDirection.Read, 0x10c);
        QuicException error = await Assert.ThrowsExactlyAsync<QuicException>(() => writer);
        Assert.IsTrue(
            error.QuicError is QuicError.OperationAborted or QuicError.ConnectionAborted or QuicError.StreamAborted,
            error.QuicError.ToString());
        Assert.IsFalse(session.Outbound.SendPaused);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task APeerCloseEndsAPausedWrite()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(4, default, cancel.Token);
        byte[] chunk = Pattern(ChunkBytes, 5);
        Task writer = FillUntilPaused(session.Outbound, chunk, 4 * 1024 * 1024, cancel.Token);
        await WaitUntil(() => session.Outbound.SendPaused, cancel.Token);
        session.Client.SessionForTest.SetHoldSendResumeForTest(true);

        await session.CloseClient();
        await Assert.ThrowsExactlyAsync<QuicException>(() => writer);
        Assert.IsFalse(session.Outbound.SendPaused);
    }

    [TestMethod]
    [Timeout(40000)]
    public async Task ManyStreamsTogetherRespectTheConnectionLimit()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        const int streamCount = 12;
        await using Session session = await Session.Open(streamCount + 2, default, cancel.Token);
        var outbound = new ManagedQuicStream[streamCount];
        var inbound = new ManagedQuicStream[streamCount];
        outbound[0] = session.Outbound;
        inbound[0] = session.Inbound;
        for (int i = 1; i < streamCount; i++)
        {
            outbound[i] = await session.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
            await outbound[i].WriteAsync(new byte[] { (byte)i }, cancel.Token);
            inbound[i] = await session.Server.AcceptPeerInitiatedStreamAsync(cancel.Token);
            byte[] opened = new byte[1];
            Assert.AreEqual(1, await inbound[i].ReadAsync(opened, cancel.Token));
        }

        byte[] chunk = Pattern(ChunkBytes, 6);
        var writers = new Task[streamCount];
        for (int i = 0; i < streamCount; i++)
        {
            writers[i] = FillUntilPaused(outbound[i], chunk, 2 * 1024 * 1024, cancel.Token);
        }

        await WaitUntil(() =>
        {
            int paused = 0;
            for (int i = 0; i < streamCount; i++)
            {
                if (outbound[i].SendPaused)
                {
                    paused++;
                }
            }

            return paused >= 2;
        }, cancel.Token);

        int unsent = 0;
        for (int i = 0; i < streamCount; i++)
        {
            unsent += outbound[i].UnsentSendBytes;
        }

        Assert.IsTrue(
            unsent <= QuicFlow.ConnectionSendPauseBytes + (streamCount * ChunkBytes),
            "connection unsent bytes stayed near the connection pause mark: " + unsent);
        Assert.IsTrue(
            outbound[0].ConnectionUnsentSendBytes <= QuicFlow.ConnectionSendPauseBytes + (streamCount * ChunkBytes),
            "the connection counter stayed near the pause mark: " + outbound[0].ConnectionUnsentSendBytes);

        var readers = new Task[streamCount];
        for (int i = 0; i < streamCount; i++)
        {
            int already = i == 0 ? 0 : 1;
            readers[i] = ReadExact(inbound[i], (2 * 1024 * 1024) - already, cancel.Token);
        }

        await Task.WhenAll(readers);
        await Task.WhenAll(writers);
        for (int i = 1; i < streamCount; i++)
        {
            await outbound[i].DisposeAsync();
            await inbound[i].DisposeAsync();
        }
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task OneWriteLargerThanTheLimitCompletes()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(4, default, cancel.Token);
        byte[] payload = Pattern(PauseBytes * 2, 11);
        Task<byte[]> reader = ReadExact(session.Inbound, payload.Length, cancel.Token);
        await session.Outbound.WriteAsync(payload, cancel.Token);
        byte[] got = await reader;
        CollectionAssert.AreEqual(payload, got);
        Assert.IsFalse(session.Outbound.SendPaused);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task CancellingAPausedWriteEndsTheWait()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(4, default, cancel.Token);
        byte[] chunk = Pattern(ChunkBytes, 12);
        using var writeCancel = new CancellationTokenSource();
        Task writer = FillUntilPaused(session.Outbound, chunk, 4 * 1024 * 1024, writeCancel.Token);
        await WaitUntil(() => session.Outbound.SendPaused, cancel.Token);
        session.Client.SessionForTest.SetHoldSendResumeForTest(true);
        writeCancel.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => writer);
        Assert.IsFalse(session.Outbound.SendPaused);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task DisposingAPausedStreamEndsTheWait()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(4, default, cancel.Token);
        byte[] chunk = Pattern(ChunkBytes, 13);
        Task writer = FillUntilPaused(session.Outbound, chunk, 4 * 1024 * 1024, cancel.Token);
        await WaitUntil(() => session.Outbound.SendPaused, cancel.Token);
        session.Client.SessionForTest.SetHoldSendResumeForTest(true);
        await session.Outbound.DisposeAsync();
        await Assert.ThrowsExactlyAsync<QuicException>(() => writer);
        Assert.IsFalse(session.Outbound.SendPaused);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task ASecondWriteWhilePausedIsRejected()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(4, default, cancel.Token);
        byte[] chunk = Pattern(ChunkBytes, 14);
        Task writer = FillUntilPaused(session.Outbound, chunk, 4 * 1024 * 1024, cancel.Token);
        await WaitUntil(() => session.Outbound.SendPaused, cancel.Token);
        session.Client.SessionForTest.SetHoldSendResumeForTest(true);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => session.Outbound.WriteAsync(chunk, cancel.Token).AsTask());
        session.Client.SessionForTest.SetHoldSendResumeForTest(false);
        await ReadExact(session.Inbound, 4 * 1024 * 1024, cancel.Token);
        await writer;
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task ALaterWriteCannotOvertakeAParkedWriteBetweenTheMarks()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(4, default, cancel.Token);
        const int total = 4 * 1024 * 1024;
        byte[] expected = Pattern(total, 41);
        Task writer = WriteAll(session.Outbound, expected, cancel.Token);
        await WaitUntil(() => session.Outbound.SendPaused, cancel.Token);
        session.Client.SessionForTest.SetHoldSendResumeForTest(true);

        byte[] got = new byte[total];
        int drained = 0;
        while (drained < total && session.Outbound.UnsentSendBytes > BetweenMarksBytes)
        {
            int room = Math.Min(16 * 1024, total - drained);
            int n = await session.Inbound.ReadAsync(got.AsMemory(drained, room), cancel.Token);
            Assert.IsTrue(n > 0);
            drained += n;
        }

        Assert.IsTrue(session.Outbound.SendPaused, "the first write stayed parked while resume was held");
        Assert.IsTrue(
            session.Outbound.UnsentSendBytes <= BetweenMarksBytes,
            "unsent bytes drained to the resume side of the pause mark: " + session.Outbound.UnsentSendBytes);
        Assert.IsTrue(drained < total, "the drain stopped before the parked write finished");

        byte[] later = Pattern(1024, 99);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => session.Outbound.WriteAsync(later, cancel.Token).AsTask());

        session.Client.SessionForTest.SetHoldSendResumeForTest(false);
        while (drained < total)
        {
            int n = await session.Inbound.ReadAsync(got.AsMemory(drained), cancel.Token);
            Assert.IsTrue(n > 0);
            drained += n;
        }

        await writer;
        CollectionAssert.AreEqual(expected, got);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task AUnidirectionalWriteIgnoresTheConnectionPause()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(4, default, cancel.Token);
        byte[] chunk = Pattern(ChunkBytes, 15);
        Task writer = FillUntilPaused(session.Outbound, chunk, 4 * 1024 * 1024, cancel.Token);
        await WaitUntil(() => session.Outbound.SendPaused, cancel.Token);

        ManagedQuicStream uni = await session.Client.OpenOutboundStreamAsync(QuicStreamType.Unidirectional, cancel.Token);
        byte[] payload = Pattern(ChunkBytes, 16);
        await uni.WriteAsync(payload, cancel.Token);
        await uni.WriteAsync(payload, cancel.Token);
        ManagedQuicStream inboundUni = await session.Server.AcceptPeerInitiatedStreamAsync(cancel.Token);
        byte[] got = await ReadExact(inboundUni, payload.Length * 2, cancel.Token);
        CollectionAssert.AreEqual(payload, got[..payload.Length]);
        CollectionAssert.AreEqual(payload, got[payload.Length..]);

        await ReadExact(session.Inbound, 4 * 1024 * 1024, cancel.Token);
        await writer;
        await uni.DisposeAsync();
        await inboundUni.DisposeAsync();
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task ACoalescedWriteParksWhenTheStreamIsAlreadyFull()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(8, default, cancel.Token);
        ManagedQuicStream second = await session.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await second.WriteAsync(new byte[] { 2 }, cancel.Token);
        ManagedQuicStream secondIn = await session.Server.AcceptPeerInitiatedStreamAsync(cancel.Token);
        byte[] opened = new byte[1];
        Assert.AreEqual(1, await secondIn.ReadAsync(opened, cancel.Token));

        byte[] chunk = Pattern(ChunkBytes, 17);
        Task writer = FillUntilPaused(session.Outbound, chunk, 4 * 1024 * 1024, cancel.Token);
        await WaitUntil(() => session.Outbound.SendPaused, cancel.Token);
        Assert.IsTrue(session.Outbound.UnsentSendBytes > 0);

        Task drain = ReadExact(session.Inbound, 4 * 1024 * 1024, cancel.Token);
        await writer;
        await drain;
        await second.DisposeAsync();
        await secondIn.DisposeAsync();
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task AResumeThatReparksStillSeesALaterDrain()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(8, default, cancel.Token);
        byte[] chunk = Pattern(ChunkBytes, 21);
        Task writer = FillUntilPaused(session.Outbound, chunk, 4 * 1024 * 1024, cancel.Token);
        await WaitUntil(() => session.Outbound.SendPaused, cancel.Token);

        session.Client.SessionForTest.ForcePauseOnceForTest();
        Task drain = ReadExact(session.Inbound, 4 * 1024 * 1024, cancel.Token);
        await writer;
        await drain;
        Assert.IsFalse(session.Outbound.SendPaused);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task AWriteThatResumesBeforeReturningDoesNotReuseThePauseWait()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(4, default, cancel.Token);
        byte[] chunk = Pattern(8 * 1024, 41);
        session.Client.SessionForTest.ForcePauseOnceForTest();
        await session.Outbound.WriteAsync(chunk, cancel.Token);
        byte[] got = await ReadExact(session.Inbound, chunk.Length, cancel.Token);
        CollectionAssert.AreEqual(chunk, got);
        Assert.IsFalse(session.Outbound.SendPaused);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task StopSendingBetweenFullAndParkEndsTheWrite()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(4, default, cancel.Token);
        byte[] chunk = Pattern(ChunkBytes, 22);
        session.Outbound.BeforeParkSendPauseForTest = () =>
        {
            session.Inbound.Abort(QuicAbortDirection.Read, 0x10c);
            while (!session.Outbound.PeerStoppedSending)
            {
                cancel.Token.ThrowIfCancellationRequested();
            }
        };
        Task writer = FillUntilPaused(session.Outbound, chunk, 4 * 1024 * 1024, cancel.Token);
        QuicException error = await Assert.ThrowsExactlyAsync<QuicException>(() => writer);
        Assert.IsTrue(
            error.QuicError is QuicError.OperationAborted or QuicError.ConnectionAborted or QuicError.StreamAborted,
            error.QuicError.ToString());
        Assert.IsFalse(session.Outbound.SendPaused);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task CancelBeforeThePausedFlagEndsTheWrite()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(4, default, cancel.Token);
        byte[] chunk = Pattern(ChunkBytes, 23);
        using var writeCancel = new CancellationTokenSource();
        session.Outbound.BeforeParkSendPauseForTest = () => writeCancel.Cancel();
        Task writer = FillUntilPaused(session.Outbound, chunk, 4 * 1024 * 1024, writeCancel.Token);
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => writer);
        Assert.IsFalse(session.Outbound.SendPaused);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task ACoalescedDirectWriteHonoursTheStreamLimit()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(8, default, cancel.Token);
        ManagedQuicStream second = await session.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await second.WriteAsync(new byte[] { 2 }, cancel.Token);
        ManagedQuicStream secondIn = await session.Server.AcceptPeerInitiatedStreamAsync(cancel.Token);
        byte[] opened = new byte[1];
        Assert.AreEqual(1, await secondIn.ReadAsync(opened, cancel.Token));

        byte[] chunk = Pattern(ChunkBytes, 24);
        session.Outbound.ForceWriteDirectForTest = true;
        Task writer = FillUntilPaused(session.Outbound, chunk, 4 * 1024 * 1024, cancel.Token);
        await WaitUntil(() => session.Outbound.SendPaused, cancel.Token);
        session.Client.SessionForTest.SetHoldSendResumeForTest(true);
        Assert.IsTrue(session.Outbound.SendPaused, "a coalesced write parked once the stream was full");
        Assert.IsTrue(
            session.Outbound.UnsentSendBytes <= PauseBytes + ChunkBytes,
            "unsent bytes stayed near the pause mark: " + session.Outbound.UnsentSendBytes);

        session.Client.SessionForTest.SetHoldSendResumeForTest(false);
        await ReadExact(session.Inbound, 4 * 1024 * 1024, cancel.Token);
        await writer;
        await second.DisposeAsync();
        await secondIn.DisposeAsync();
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task CompleteWritesWaitsBehindAParkedWrite()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(4, default, cancel.Token);
        byte[] chunk = Pattern(ChunkBytes, 25);
        int completed = 0;
        Task? parked = null;
        while (completed + chunk.Length <= 4 * 1024 * 1024)
        {
            Task write = session.Outbound.WriteAsync(chunk, cancel.Token).AsTask();
            if (!write.IsCompletedSuccessfully)
            {
                parked = write;
                break;
            }

            await write;
            completed += chunk.Length;
        }

        Assert.IsNotNull(parked);
        await WaitUntil(() => session.Outbound.SendPaused, cancel.Token);
        session.Client.SessionForTest.SetHoldSendResumeForTest(true);
        Task fin = session.Outbound.CompleteWritesAsync(cancel.Token).AsTask();
        Assert.IsFalse(fin.IsCompleted, "FIN waited behind the parked write");

        session.Client.SessionForTest.SetHoldSendResumeForTest(false);
        int total = completed + chunk.Length;
        byte[] got = await ReadExact(session.Inbound, total, cancel.Token);
        await parked!;
        await fin;
        CollectionAssert.AreEqual(Pattern(total, 25), got);
        Assert.AreEqual(0, await session.Inbound.ReadAsync(new byte[1], cancel.Token));
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task CompleteWritesWithoutWaitingStillFollowsAParkedWrite()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(4, default, cancel.Token);
        byte[] chunk = Pattern(ChunkBytes, 31);
        int completed = 0;
        Task? parked = null;
        while (completed + chunk.Length <= 4 * 1024 * 1024)
        {
            Task write = session.Outbound.WriteAsync(chunk, cancel.Token).AsTask();
            if (!write.IsCompletedSuccessfully)
            {
                parked = write;
                break;
            }

            await write;
            completed += chunk.Length;
        }

        Assert.IsNotNull(parked);
        await WaitUntil(() => session.Outbound.SendPaused, cancel.Token);
        session.Client.SessionForTest.SetHoldSendResumeForTest(true);
        session.Outbound.CompleteWrites();

        session.Client.SessionForTest.SetHoldSendResumeForTest(false);
        int total = completed + chunk.Length;
        byte[] got = await ReadExact(session.Inbound, total, cancel.Token);
        await parked!;
        CollectionAssert.AreEqual(Pattern(total, 31), got);
        Assert.AreEqual(0, await session.Inbound.ReadAsync(new byte[1], cancel.Token));
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task ACancelledFinWaitDoesNotPoisonTheNextOne()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(4, default, cancel.Token);
        byte[] chunk = Pattern(ChunkBytes, 42);
        int completed = 0;
        Task? parked = null;
        while (completed + chunk.Length <= 4 * 1024 * 1024)
        {
            Task write = session.Outbound.WriteAsync(chunk, cancel.Token).AsTask();
            if (!write.IsCompletedSuccessfully)
            {
                parked = write;
                break;
            }

            await write;
            completed += chunk.Length;
        }

        Assert.IsNotNull(parked);
        await WaitUntil(() => session.Outbound.SendPaused, cancel.Token);
        session.Client.SessionForTest.SetHoldSendResumeForTest(true);
        using var finCancel = new CancellationTokenSource();
        Task firstFin = session.Outbound.CompleteWritesAsync(finCancel.Token).AsTask();
        finCancel.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => firstFin);

        Task secondFin = session.Outbound.CompleteWritesAsync(cancel.Token).AsTask();
        Assert.IsFalse(secondFin.IsCompleted, "the second FIN wait started fresh");

        session.Client.SessionForTest.SetHoldSendResumeForTest(false);
        int total = completed + chunk.Length;
        byte[] got = await ReadExact(session.Inbound, total, cancel.Token);
        await parked!;
        await secondFin;
        CollectionAssert.AreEqual(Pattern(total, 42), got);
        Assert.AreEqual(0, await session.Inbound.ReadAsync(new byte[1], cancel.Token));
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task ACancelDuringTheResumeCopyDoesNotEndTheWrite()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(4, default, cancel.Token);
        const int total = 2 * 1024 * 1024;
        byte[] expected = Pattern(total, 43);
        int fired = 0;
        session.Outbound.AfterDisarmSendPauseForTest = () =>
        {
            fired++;
            session.Outbound.FirePauseCancelForTest(session.Outbound.PauseGenerationForTest);
        };
        Task writer = WriteAll(session.Outbound, expected, cancel.Token);
        byte[] got = await ReadExact(session.Inbound, total, cancel.Token);
        await writer;
        Assert.IsTrue(fired > 0, "a resume ran");
        CollectionAssert.AreEqual(expected, got);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task AnAbortDuringAResumeEndsTheWriteWithTheAbortError()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(4, default, cancel.Token);
        byte[] chunk = Pattern(ChunkBytes, 81);
        Task writer = FillUntilPaused(session.Outbound, chunk, 4 * 1024 * 1024, cancel.Token);
        await WaitUntil(() => session.Outbound.SendPaused, cancel.Token);
        int aborted = 0;
        session.Outbound.AfterDisarmSendPauseForTest = () =>
        {
            session.Outbound.AfterDisarmSendPauseForTest = null;
            aborted++;
            session.Outbound.Abort(QuicAbortDirection.Write, 0x2A);
        };
        Task drain = DrainUntilEndOrReset(session.Inbound, cancel.Token);

        QuicException error = await Assert.ThrowsExactlyAsync<QuicException>(() => writer);
        Assert.IsTrue(aborted > 0, "the resume ran and was aborted");
        Assert.AreEqual(QuicError.OperationAborted, error.QuicError, error.Message);
        Assert.AreEqual(0x2A, error.ApplicationErrorCode, "the write failed with the abort error");
        Assert.IsFalse(session.Outbound.SendPaused);
        _ = drain.ContinueWith(static t => t.Exception, TaskScheduler.Default);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task DisposingAPausedStreamResetsInsteadOfFinishing()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(4, default, cancel.Token);
        byte[] chunk = Pattern(ChunkBytes, 82);
        session.Client.SessionForTest.SetHoldSendResumeForTest(true);
        Task writer = FillUntilPaused(session.Outbound, chunk, 4 * 1024 * 1024, cancel.Token);
        await WaitUntil(() => session.Outbound.SendPaused, cancel.Token);
        await session.Outbound.DisposeAsync();
        await Assert.ThrowsExactlyAsync<QuicException>(() => writer);

        bool reset = await WaitUntilOrTimeout(
            () => session.Server.SessionForTest.CoreForTest.TryGetPeerReset((ulong)session.Inbound.Id, long.MaxValue, out _),
            TimeSpan.FromSeconds(5),
            cancel.Token);
        Assert.IsTrue(reset, "disposing a paused write reset the stream instead of sending a normal end");
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task APausedStreamIsNotPooledUntilItsWaitIsRead()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(4, default, cancel.Token);
        byte[] chunk = Pattern(ChunkBytes, 83);
        session.Client.SessionForTest.SetHoldSendResumeForTest(true);
        ValueTask parked = default;
        int sent = 0;
        while (sent + chunk.Length <= 4 * 1024 * 1024)
        {
            ValueTask write = session.Outbound.WriteAsync(chunk, cancel.Token);
            if (!write.IsCompletedSuccessfully)
            {
                parked = write;
                break;
            }

            write.GetAwaiter().GetResult();
            sent += chunk.Length;
        }

        Assert.IsFalse(parked.IsCompleted, "the write parked without its wait being read");
        await WaitUntil(() => session.Outbound.SendPaused, cancel.Token);
        await session.Outbound.DisposeAsync();
        Assert.AreEqual(
            0,
            session.Client.PooledStreamShells,
            "a stream with an unread pause wait stayed out of the pool");
        await Assert.ThrowsExactlyAsync<QuicException>(async () => await parked);
        Assert.AreEqual(0, session.Client.PooledStreamShells);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task AStreamDisposedDuringAResumeStaysOutOfThePool()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(4, default, cancel.Token);
        byte[] chunk = Pattern(ChunkBytes, 84);
        Task writer = FillUntilPaused(session.Outbound, chunk, 4 * 1024 * 1024, cancel.Token);
        await WaitUntil(() => session.Outbound.SendPaused, cancel.Token);
        int pooledWhileResuming = -1;
        session.Outbound.AfterDisarmSendPauseForTest = () =>
        {
            session.Outbound.AfterDisarmSendPauseForTest = null;
            session.Outbound.Dispose();
            pooledWhileResuming = session.Client.PooledStreamShells;
        };
        Task drain = DrainUntilEndOrReset(session.Inbound, cancel.Token);
        await Assert.ThrowsExactlyAsync<QuicException>(() => writer);
        Assert.IsTrue(pooledWhileResuming >= 0, "the resume ran");
        Assert.AreEqual(
            0,
            pooledWhileResuming,
            "a stream disposed while being resumed stayed out of the pool");
        _ = drain.ContinueWith(static t => t.Exception, TaskScheduler.Default);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task ADisposeDuringAResumeThatReparksEndsTheWrite()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(4, default, cancel.Token);
        Task? dispose = null;
        session.Outbound.AfterDisarmSendPauseForTest = () =>
        {
            session.Outbound.AfterDisarmSendPauseForTest = null;
            session.Client.SessionForTest.ForcePauseOnceForTest();
            dispose = session.Outbound.DisposeAsync().AsTask();
        };
        Task writer = FillUntilPaused(session.Outbound, Pattern(ChunkBytes, 44), 4 * 1024 * 1024, cancel.Token);
        await WaitUntil(() => session.Outbound.SendPaused, cancel.Token);
        Task drain = ReadExact(session.Inbound, 4 * 1024 * 1024, cancel.Token);
        Task ended = await Task.WhenAny(writer, Task.Delay(TimeSpan.FromSeconds(8), cancel.Token));
        Assert.AreSame(writer, ended, "the write ended instead of waiting forever");
        Assert.IsNotNull(dispose, "the resume ran");
        await dispose;
        Assert.IsFalse(session.Outbound.SendPaused);
        _ = drain.ContinueWith(static t => t.Exception, TaskScheduler.Default);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task AbortingTheReadSideKeepsAParkedWrite()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(4, default, cancel.Token);
        const int total = 2 * 1024 * 1024;
        byte[] expected = Pattern(total, 45);
        Task writer = WriteAll(session.Outbound, expected, cancel.Token);
        await WaitUntil(() => session.Outbound.SendPaused, cancel.Token);
        session.Client.SessionForTest.SetHoldSendResumeForTest(true);
        session.Outbound.Abort(QuicAbortDirection.Read, 0x100);
        Assert.IsTrue(session.Outbound.SendPaused, "the write is still parked");
        session.Client.SessionForTest.SetHoldSendResumeForTest(false);
        byte[] got = await ReadExact(session.Inbound, total, cancel.Token);
        await writer;
        CollectionAssert.AreEqual(expected, got);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task AnOldPauseCancelDoesNotFailALaterWait()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(4, default, cancel.Token);
        byte[] chunk = Pattern(ChunkBytes, 43);
        using var firstCancel = new CancellationTokenSource();
        Task first = FillUntilPaused(session.Outbound, chunk, 4 * 1024 * 1024, firstCancel.Token);
        await WaitUntil(() => session.Outbound.SendPaused, cancel.Token);
        int firstGeneration = session.Outbound.PauseGenerationForTest;
        Task drainFirst = ReadExact(session.Inbound, 4 * 1024 * 1024, cancel.Token);
        await first;
        await drainFirst;
        Assert.IsFalse(session.Outbound.SendPaused);

        using var secondCancel = new CancellationTokenSource();
        Task second = FillUntilPaused(session.Outbound, chunk, 4 * 1024 * 1024, secondCancel.Token);
        await WaitUntil(() => session.Outbound.SendPaused, cancel.Token);
        session.Client.SessionForTest.SetHoldSendResumeForTest(true);
        session.Outbound.FirePauseCancelForTest(firstGeneration);
        firstCancel.Cancel();
        Assert.IsTrue(session.Outbound.SendPaused, "the later wait stayed parked after the old token cancelled");
        Assert.IsFalse(second.IsCompleted);

        session.Client.SessionForTest.SetHoldSendResumeForTest(false);
        secondCancel.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => second);
        Assert.IsFalse(session.Outbound.SendPaused);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task AReadyCountLargerThanIntStillKeepsTheStreamSending()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(4, default, cancel.Token);
        session.Outbound.SetSendOffsetsForTest(0, (long)int.MaxValue + 8192);
        await session.Client.SessionForTest.FlushOnLoop();
        Assert.IsTrue(
            session.Client.SessionForTest.SendingStreamCountForTest > 0,
            "a send buffer larger than int.MaxValue stayed on the sending list");
        await Task.CompletedTask;
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task AnUnknownStreamReportsNoUnsentBytes()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(4, default, cancel.Token);
        Assert.AreEqual(0, session.Client.SessionForTest.StreamUnsentForTest(1_000_003));
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task APausedWriteWithoutACancelTokenStillResumes()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(4, default, cancel.Token);
        byte[] chunk = Pattern(ChunkBytes, 32);
        Task writer = FillUntilPaused(session.Outbound, chunk, 4 * 1024 * 1024, CancellationToken.None);
        await WaitUntil(() => session.Outbound.SendPaused, cancel.Token);
        await ReadExact(session.Inbound, 4 * 1024 * 1024, cancel.Token);
        await writer;
        Assert.IsFalse(session.Outbound.SendPaused);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task FinDuringParkDoesNotOvertakeTheWrite()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(4, default, cancel.Token);
        byte[] chunk = Pattern(ChunkBytes, 30);
        Task? fin = null;
        session.Outbound.BeforeParkSendPauseForTest = () =>
        {
            fin = session.Outbound.CompleteWritesAsync(cancel.Token).AsTask();
        };

        int completed = 0;
        Task? parked = null;
        while (completed + chunk.Length <= 4 * 1024 * 1024)
        {
            Task write = session.Outbound.WriteAsync(chunk, cancel.Token).AsTask();
            if (!write.IsCompletedSuccessfully)
            {
                parked = write;
                break;
            }

            await write;
            completed += chunk.Length;
        }

        Assert.IsNotNull(parked);
        Assert.IsNotNull(fin);
        await WaitUntil(() => session.Outbound.SendPaused || fin!.IsCompleted, cancel.Token);
        Assert.IsFalse(fin!.IsCompleted, "FIN waited behind the write that was parking");

        int total = completed + chunk.Length;
        byte[] got = await ReadExact(session.Inbound, total, cancel.Token);
        await parked!;
        await fin;
        CollectionAssert.AreEqual(Pattern(total, 30), got);
        Assert.AreEqual(0, await session.Inbound.ReadAsync(new byte[1], cancel.Token));
    }

    [TestMethod]
    [Timeout(40000)]
    public async Task AHealthyStreamKeepsMovingWhenStalledStreamsFillTheConnection()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        const int stalled = 8;
        await using Session session = await Session.Open(stalled + 3, default, cancel.Token);
        ManagedQuicStream healthy = await session.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await healthy.WriteAsync(new byte[] { 9 }, cancel.Token);
        ManagedQuicStream healthyIn = await session.Server.AcceptPeerInitiatedStreamAsync(cancel.Token);
        byte[] openedHealthy = new byte[1];
        Assert.AreEqual(1, await healthyIn.ReadAsync(openedHealthy, cancel.Token));

        var outbound = new ManagedQuicStream[stalled];
        var inbound = new ManagedQuicStream[stalled];
        outbound[0] = session.Outbound;
        inbound[0] = session.Inbound;
        for (int i = 1; i < stalled; i++)
        {
            outbound[i] = await session.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
            await outbound[i].WriteAsync(new byte[] { (byte)i }, cancel.Token);
            inbound[i] = await session.Server.AcceptPeerInitiatedStreamAsync(cancel.Token);
            byte[] opened = new byte[1];
            Assert.AreEqual(1, await inbound[i].ReadAsync(opened, cancel.Token));
        }

        byte[] chunk = Pattern(ChunkBytes, 26);
        var writers = new Task[stalled];
        for (int i = 0; i < stalled; i++)
        {
            writers[i] = FillUntilPaused(outbound[i], chunk, 2 * 1024 * 1024, cancel.Token);
        }

        await WaitUntil(() =>
        {
            int paused = 0;
            for (int i = 0; i < stalled; i++)
            {
                if (outbound[i].SendPaused)
                {
                    paused++;
                }
            }

            return paused >= 2;
        }, cancel.Token);

        Assert.IsFalse(
            session.Client.SessionForTest.WriteShouldPause((ulong)healthy.Id, resume: false),
            "a healthy stream below the 64 KiB floor is not held by the connection mark");

        // Stalled readers drain during the healthy transfer so the 2 MiB receive window still has room.
        var readers = new Task[stalled];
        for (int i = 0; i < stalled; i++)
        {
            int already = i == 0 ? 0 : 1;
            readers[i] = ReadExact(inbound[i], (2 * 1024 * 1024) - already, cancel.Token);
        }

        const int healthyBytes = 4 * 1024 * 1024;
        byte[] payload = Pattern(healthyBytes, 27);
        Task healthyWrite = WriteAll(healthy, payload, cancel.Token);
        byte[] got = await ReadExact(healthyIn, healthyBytes, cancel.Token);
        await healthyWrite;
        CollectionAssert.AreEqual(payload, got);
        Assert.IsFalse(healthy.SendPaused);

        await Task.WhenAll(readers);
        await Task.WhenAll(writers);
        for (int i = 1; i < stalled; i++)
        {
            await outbound[i].DisposeAsync();
            await inbound[i].DisposeAsync();
        }

        await healthy.DisposeAsync();
        await healthyIn.DisposeAsync();
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task AVeryLargeUnsentCountStillPausesTheWriter()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(4, default, cancel.Token);
        session.Outbound.SetSendOffsetsForTest(0, (long)int.MaxValue + 8192);
        Assert.IsTrue(
            session.Client.SessionForTest.WriteShouldPause((ulong)session.Outbound.Id, resume: false),
            "a send buffer larger than int.MaxValue still pauses");
        await Task.CompletedTask;
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task AHealthyStreamBelowTheFloorIgnoresTheConnectionMark()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        const int stalled = 8;
        await using Session session = await Session.Open(stalled + 3, default, cancel.Token);
        ManagedQuicStream healthy = await session.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await healthy.WriteAsync(new byte[] { 9 }, cancel.Token);
        ManagedQuicStream healthyIn = await session.Server.AcceptPeerInitiatedStreamAsync(cancel.Token);
        byte[] openedHealthy = new byte[1];
        Assert.AreEqual(1, await healthyIn.ReadAsync(openedHealthy, cancel.Token));

        var outbound = new ManagedQuicStream[stalled];
        outbound[0] = session.Outbound;
        for (int i = 1; i < stalled; i++)
        {
            outbound[i] = await session.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
            await outbound[i].WriteAsync(new byte[] { (byte)i }, cancel.Token);
            ManagedQuicStream inbound = await session.Server.AcceptPeerInitiatedStreamAsync(cancel.Token);
            byte[] opened = new byte[1];
            Assert.AreEqual(1, await inbound.ReadAsync(opened, cancel.Token));
            await inbound.DisposeAsync();
        }

        for (int i = 0; i < stalled; i++)
        {
            outbound[i].SetUnsentForTest(QuicFlow.StreamSendPauseBytes);
        }

        healthy.SetUnsentForTest(QuicFlow.StreamSendFloorBytes / 2);

        Assert.IsTrue(
            session.Client.SessionForTest.ConnectionUnsentWalkForTest >= QuicFlow.ConnectionSendPauseBytes,
            "eight streams at the stream pause mark filled the connection pause mark");
        Assert.IsTrue(session.Client.SessionForTest.WriteShouldPause((ulong)outbound[0].Id, resume: false));
        Assert.IsFalse(session.Client.SessionForTest.WriteShouldPause((ulong)healthy.Id, resume: false));
        Assert.IsFalse(session.Client.SessionForTest.WriteShouldPause((ulong)healthy.Id, resume: true));

        for (int i = 1; i < stalled; i++)
        {
            await outbound[i].DisposeAsync();
        }

        await healthy.DisposeAsync();
        await healthyIn.DisposeAsync();
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task AnIdleTimeoutEndsAParkedWrite()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(4, TimeSpan.FromMilliseconds(400), cancel.Token);
        byte[] chunk = Pattern(ChunkBytes, 28);
        Task writer = FillUntilPaused(session.Outbound, chunk, 4 * 1024 * 1024, cancel.Token);
        await WaitUntil(() => session.Outbound.SendPaused, cancel.Token);
        session.Client.SessionForTest.SetHoldSendResumeForTest(true);
        await Assert.ThrowsExactlyAsync<QuicException>(() => writer);
        Assert.IsFalse(session.Outbound.SendPaused);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task ConnectionUnsentMatchesTheSendingWalk()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(4, default, cancel.Token);
        byte[] chunk = Pattern(ChunkBytes, 29);
        Task writer = FillUntilPaused(session.Outbound, chunk, 4 * 1024 * 1024, cancel.Token);
        await WaitUntil(() => session.Outbound.SendPaused, cancel.Token);
        Assert.IsTrue(session.Outbound.UnsentSendBytes > 0);
        Assert.IsTrue(session.Client.SessionForTest.ConnectionUnsentWalkForTest > 0);
        await ReadExact(session.Inbound, 4 * 1024 * 1024, cancel.Token);
        await writer;
        await WaitUntil(() => session.Client.SessionForTest.ConnectionUnsentWalkForTest == 0, cancel.Token);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task AClientThatNeverAcknowledgesCannotTakeTheWholeOriginResponse()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        using X509Certificate2 certificate = CertificateFactory();
        await using ManagedQuicListener listener = await Listen(certificate, cancel.Token);
        listener.AdvertisedBidirectionalStreams = 4;
        await using var relay = new AckHoldingRelay(listener.LocalEndPoint, cancel.Token);
        await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = relay.LocalEndPoint,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                RemoteCertificateValidationCallback = QuicTestCertificates.Accept,
            },
        }, cancel.Token).AsTask();
        await using ManagedQuicConnection server = await listener.AcceptConnectionAsync(cancel.Token);
        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await outbound.WriteAsync(new byte[] { 1 }, cancel.Token);
        ManagedQuicStream inbound = await server.AcceptPeerInitiatedStreamAsync(cancel.Token);
        byte[] request = new byte[1];
        Assert.AreEqual(1, await inbound.ReadAsync(request, cancel.Token));

        // The managed client advertises 2 MiB connection and stream receive windows. From here on no client
        // datagram reaches the server, so not one acknowledgement arrives while the relay drains the origin.
        relay.HoldClientToServer = true;
        const int relayChunk = 16 * 1024;
        const long originBytes = 64L * 1024 * 1024;
        var state = new RelayProgress();
        using var writerCts = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
        Task writer = Task.Run(async () =>
        {
            byte[] buffer = new byte[relayChunk];
            while (state.Completed < originBytes)
            {
                int want = (int)Math.Min(relayChunk, originBytes - state.Completed);
                Volatile.Write(ref state.Taken, state.Completed + want);
                Task write = inbound.WriteAsync(buffer.AsMemory(0, want), writerCts.Token).AsTask();
                if (!write.IsCompletedSuccessfully)
                {
                    Task first = await Task.WhenAny(write, Task.Delay(500, writerCts.Token));
                    if (first != write && Volatile.Read(ref state.Parked) == 0)
                    {
                        Volatile.Write(ref state.Parked, 1);
                        Volatile.Write(ref state.TakenAtPark, Volatile.Read(ref state.Taken));
                        Volatile.Write(ref state.CompletedAtPark, state.Completed);
                    }
                }

                await write;
                state.Completed += want;
                Volatile.Write(ref state.CompletedBytes, state.Completed);
            }
        }, writerCts.Token);

        await WaitUntil(
            () => Volatile.Read(ref state.Parked) != 0 || Volatile.Read(ref state.CompletedBytes) >= originBytes,
            cancel.Token);
        Assert.AreNotEqual(
            0,
            Volatile.Read(ref state.Parked),
            "the relay took all " + Volatile.Read(ref state.CompletedBytes) + " origin bytes with no acknowledgement");
        long taken = Volatile.Read(ref state.TakenAtPark);
        long completedAtPark = Volatile.Read(ref state.CompletedAtPark);
        Assert.IsTrue(
            taken <= QuicFlow.StreamSendPauseBytes + (2 * relayChunk),
            "the relay took " + taken + " origin bytes while no acknowledgement arrived; the pause mark is "
            + QuicFlow.StreamSendPauseBytes);
        Assert.IsTrue(completedAtPark < originBytes, "the whole response was accepted without one acknowledgement");

        await WaitUntil(() => relay.HeldDatagramCount > 0, cancel.Token);
        Task reader = Task.Run(async () =>
        {
            byte[] sink = new byte[relayChunk];
            try
            {
                while (await outbound.ReadAsync(sink, writerCts.Token) > 0)
                {
                }
            }
            catch (OperationCanceledException)
            {
            }
        }, writerCts.Token);
        relay.ReleaseClientToServer();
        await WaitUntil(
            () => Volatile.Read(ref state.CompletedBytes) >= completedAtPark + relayChunk,
            cancel.Token);

        writerCts.Cancel();
        try
        {
            await Task.WhenAll(writer, reader);
        }
        catch (OperationCanceledException)
        {
        }

        await outbound.DisposeAsync();
        await inbound.DisposeAsync();
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task AClientThatNeverAcknowledgesCannotTakeTheWholeOriginResponseWithOwnedWrites()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        using X509Certificate2 certificate = CertificateFactory();
        await using ManagedQuicListener listener = await Listen(certificate, cancel.Token);
        listener.AdvertisedBidirectionalStreams = 4;
        await using var relay = new AckHoldingRelay(listener.LocalEndPoint, cancel.Token);
        await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = relay.LocalEndPoint,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                RemoteCertificateValidationCallback = QuicTestCertificates.Accept,
            },
        }, cancel.Token).AsTask();
        await using ManagedQuicConnection server = await listener.AcceptConnectionAsync(cancel.Token);
        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        await outbound.WriteAsync(new byte[] { 1 }, cancel.Token);
        ManagedQuicStream inbound = await server.AcceptPeerInitiatedStreamAsync(cancel.Token);
        byte[] request = new byte[1];
        Assert.AreEqual(1, await inbound.ReadAsync(request, cancel.Token));

        relay.HoldClientToServer = true;
        const int relayChunk = 16 * 1024;
        const long originBytes = 64L * 1024 * 1024;
        var state = new RelayProgress();
        using var writerCts = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
        Task writer = Task.Run(async () =>
        {
            while (state.Completed < originBytes)
            {
                int want = (int)Math.Min(relayChunk, originBytes - state.Completed);
                byte[] ownedBuffer = ArrayPool<byte>.Shared.Rent(relayChunk);
                Volatile.Write(ref state.Taken, state.Completed + want);
                Task write = inbound.WriteOwnedAsync(
                    ownedBuffer,
                    0,
                    want,
                    completeWrites: false,
                    static buffer => ArrayPool<byte>.Shared.Return(buffer),
                    writerCts.Token).AsTask();
                if (!write.IsCompletedSuccessfully)
                {
                    Task first = await Task.WhenAny(write, Task.Delay(500, writerCts.Token));
                    if (first != write && Volatile.Read(ref state.Parked) == 0)
                    {
                        Volatile.Write(ref state.Parked, 1);
                        Volatile.Write(ref state.TakenAtPark, Volatile.Read(ref state.Taken));
                        Volatile.Write(ref state.CompletedAtPark, state.Completed);
                    }
                }

                await write;
                state.Completed += want;
                Volatile.Write(ref state.CompletedBytes, state.Completed);
            }
        }, writerCts.Token);

        await WaitUntil(
            () => Volatile.Read(ref state.Parked) != 0 || Volatile.Read(ref state.CompletedBytes) >= originBytes,
            cancel.Token);
        Assert.AreNotEqual(
            0,
            Volatile.Read(ref state.Parked),
            "the relay took all " + Volatile.Read(ref state.CompletedBytes) + " origin bytes with no acknowledgement");
        long taken = Volatile.Read(ref state.TakenAtPark);
        long completedAtPark = Volatile.Read(ref state.CompletedAtPark);
        Assert.IsTrue(
            taken <= QuicFlow.StreamSendPauseBytes + (2 * relayChunk),
            "the owned relay took " + taken + " origin bytes while no acknowledgement arrived; the pause mark is "
            + QuicFlow.StreamSendPauseBytes);
        Assert.IsTrue(completedAtPark < originBytes, "the whole response was accepted without one acknowledgement");

        await WaitUntil(() => relay.HeldDatagramCount > 0, cancel.Token);
        Task reader = Task.Run(async () =>
        {
            byte[] sink = new byte[relayChunk];
            try
            {
                while (await outbound.ReadAsync(sink, writerCts.Token) > 0)
                {
                }
            }
            catch (OperationCanceledException)
            {
            }
        }, writerCts.Token);
        relay.ReleaseClientToServer();
        await WaitUntil(
            () => Volatile.Read(ref state.CompletedBytes) >= completedAtPark + relayChunk,
            cancel.Token);

        writerCts.Cancel();
        try
        {
            await Task.WhenAll(writer, reader);
        }
        catch (OperationCanceledException)
        {
        }

        await outbound.DisposeAsync();
        await inbound.DisposeAsync();
    }

    [TestMethod]
    [Timeout(40000)]
    public async Task OwnedWritesRespectTheStreamAndConnectionLimitsAndOrder()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(35));

        await using (Session session = await Session.Open(4, default, cancel.Token))
        {
            byte[] chunk = Pattern(ChunkBytes, 61);
            using var writerCancel = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
            int returned = 0;
            Task writer = FillOwnedUntilPaused(
                session.Outbound,
                chunk,
                4 * 1024 * 1024,
                writerCancel.Token,
                buffer =>
                {
                    Interlocked.Increment(ref returned);
                    ArrayPool<byte>.Shared.Return(buffer);
                });

            bool parked = await WaitUntilOrTimeout(
                () => session.Outbound.SendPaused,
                TimeSpan.FromSeconds(5),
                cancel.Token);
            Assert.IsTrue(parked, "an owned write did not park at the stream pause mark");
            session.Client.SessionForTest.SetHoldSendResumeForTest(true);
            Assert.IsTrue(session.Outbound.SendPaused, "the owned writer stayed parked at the stream pause mark");
            Assert.IsTrue(
                session.Outbound.UnsentSendBytes <= PauseBytes + ChunkBytes,
                "owned unsent bytes stayed near the stream pause mark: " + session.Outbound.UnsentSendBytes);

            byte[] later = Pattern(ChunkBytes, 62);
            byte[] laterRented = ArrayPool<byte>.Shared.Rent(later.Length);
            later.CopyTo(laterRented, 0);
            int laterReturned = 0;
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                session.Outbound.WriteOwnedAsync(
                    laterRented,
                    0,
                    later.Length,
                    completeWrites: false,
                    buffer =>
                    {
                        Interlocked.Increment(ref laterReturned);
                        ArrayPool<byte>.Shared.Return(buffer);
                    },
                    cancel.Token).AsTask());
            Assert.AreEqual(
                1,
                Volatile.Read(ref laterReturned),
                "the rejected later owned write returned its buffer exactly once");
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                session.Outbound.WriteAsync(later, cancel.Token).AsTask());

            writerCancel.Cancel();
            try
            {
                await writer;
            }
            catch (OperationCanceledException)
            {
            }

            Assert.IsTrue(
                Volatile.Read(ref returned) >= 1,
                "the parked owned write returned its buffer when cancelled");
            session.Client.SessionForTest.SetHoldSendResumeForTest(false);
        }

        const int streamCount = 12;
        await using (Session session = await Session.Open(streamCount + 2, default, cancel.Token))
        {
            var outbound = new ManagedQuicStream[streamCount];
            var inbound = new ManagedQuicStream[streamCount];
            outbound[0] = session.Outbound;
            inbound[0] = session.Inbound;
            for (int i = 1; i < streamCount; i++)
            {
                outbound[i] = await session.Client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
                await outbound[i].WriteAsync(new byte[] { (byte)i }, cancel.Token);
                inbound[i] = await session.Server.AcceptPeerInitiatedStreamAsync(cancel.Token);
                byte[] opened = new byte[1];
                Assert.AreEqual(1, await inbound[i].ReadAsync(opened, cancel.Token));
            }

            byte[] chunk = Pattern(ChunkBytes, 63);
            using var fillCancel = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
            var writers = new Task[streamCount];
            for (int i = 0; i < streamCount; i++)
            {
                writers[i] = FillOwnedUntilPaused(outbound[i], chunk, 2 * 1024 * 1024, fillCancel.Token);
            }

            bool parked = await WaitUntilOrTimeout(
                () =>
                {
                    int paused = 0;
                    for (int i = 0; i < streamCount; i++)
                    {
                        if (outbound[i].SendPaused)
                        {
                            paused++;
                        }
                    }

                    return paused >= 2;
                },
                TimeSpan.FromSeconds(10),
                cancel.Token);
            Assert.IsTrue(parked, "owned writes did not park at the connection pause mark");
            int unsent = 0;
            for (int i = 0; i < streamCount; i++)
            {
                unsent += outbound[i].UnsentSendBytes;
            }

            Assert.IsTrue(
                unsent <= QuicFlow.ConnectionSendPauseBytes + (streamCount * ChunkBytes),
                "owned connection unsent bytes stayed near the connection pause mark: " + unsent);
            Assert.IsTrue(
                outbound[0].ConnectionUnsentSendBytes <= QuicFlow.ConnectionSendPauseBytes + (streamCount * ChunkBytes),
                "the connection counter stayed near the pause mark: " + outbound[0].ConnectionUnsentSendBytes);

            fillCancel.Cancel();
            for (int i = 0; i < streamCount; i++)
            {
                try
                {
                    await writers[i];
                }
                catch (OperationCanceledException)
                {
                }
            }

            for (int i = 1; i < streamCount; i++)
            {
                await outbound[i].DisposeAsync();
                await inbound[i].DisposeAsync();
            }
        }
    }

    [TestMethod]
    [Timeout(40000)]
    public async Task OwnedBufferReturnsExactlyOnceWhileWaitingAndOnEveryExit()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(35));

        await using (Session session = await Session.Open(4, default, cancel.Token))
        {
            const int length = 64 * 1024;
            byte[] payload = Pattern(length, 71);
            byte[] rented = ArrayPool<byte>.Shared.Rent(length);
            payload.CopyTo(rented, 0);
            int returned = 0;
            Action<byte[]> returner = buffer =>
            {
                Interlocked.Increment(ref returned);
                Array.Fill(buffer, (byte)0xEE);
                ArrayPool<byte>.Shared.Return(buffer);
            };
            session.Client.SessionForTest.SetHoldSendResumeForTest(true);
            session.Client.SessionForTest.ForcePauseOnceForTest();
            ValueTask write = session.Outbound.WriteOwnedAsync(rented, 0, length, completeWrites: false, returner, cancel.Token);
            Assert.IsTrue(session.Outbound.SendPaused, "the owned write parked while resume was held");
            Assert.AreEqual(0, Volatile.Read(ref returned), "the waiting owned buffer stayed with the stream");
            Assert.IsFalse(write.IsCompleted, "the parked owned write is still waiting");
            Task<byte[]> reader = ReadExact(session.Inbound, length, cancel.Token);
            session.Client.SessionForTest.SetHoldSendResumeForTest(false);
            await write;
            byte[] got = await reader;
            CollectionAssert.AreEqual(payload, got);
            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            byte[] trigger = new byte[1];
            while (Volatile.Read(ref returned) == 0 && DateTime.UtcNow < deadline)
            {
                await session.Outbound.WriteAsync(trigger, cancel.Token);
                if (Volatile.Read(ref returned) == 0)
                {
                    await Task.Delay(5, cancel.Token);
                }
            }

            Assert.AreEqual(1, Volatile.Read(ref returned), "the owned buffer returned exactly once on success");
            await Task.Delay(20, cancel.Token);
            Assert.AreEqual(1, Volatile.Read(ref returned), "the owned buffer returned exactly once on success");
        }

        async Task RunFailureAsync(
            Func<Session, Task> fail,
            Type expected,
            string label,
            CancellationToken writeToken)
        {
            await using Session session = await Session.Open(4, default, cancel.Token);
            const int length = 64 * 1024;
            byte[] rented = ArrayPool<byte>.Shared.Rent(length);
            Pattern(length, 72).CopyTo(rented, 0);
            int returned = 0;
            Action<byte[]> returner = buffer =>
            {
                Interlocked.Increment(ref returned);
                Array.Fill(buffer, (byte)0xEE);
                ArrayPool<byte>.Shared.Return(buffer);
            };
            session.Client.SessionForTest.SetHoldSendResumeForTest(true);
            session.Client.SessionForTest.ForcePauseOnceForTest();
            ValueTask write = session.Outbound.WriteOwnedAsync(
                rented,
                0,
                length,
                completeWrites: false,
                returner,
                writeToken);
            Assert.IsTrue(session.Outbound.SendPaused, label + ": the owned write parked while resume was held");
            Assert.AreEqual(
                0,
                Volatile.Read(ref returned),
                label + ": the waiting owned buffer stayed with the stream");
            Assert.IsFalse(write.IsCompleted, label + ": the parked owned write is still waiting");
            await fail(session);
            Exception? error = null;
            try
            {
                await write;
            }
            catch (Exception exception)
            {
                error = exception;
            }

            Assert.IsNotNull(error, label + ": the parked owned write failed");
            Assert.IsTrue(
                expected.IsInstanceOfType(error!),
                label + ": unexpected failure " + error!.GetType().Name + ": " + error.Message);
            bool back = await WaitUntilOrTimeout(
                () => Volatile.Read(ref returned) >= 1,
                TimeSpan.FromSeconds(5),
                cancel.Token);
            Assert.IsTrue(back, label + ": the parked owned buffer returned");
            await Task.Delay(20, cancel.Token);
            Assert.AreEqual(
                1,
                Volatile.Read(ref returned),
                label + ": the parked owned buffer returned exactly once");
        }

        await RunFailureAsync(
            session =>
            {
                session.Outbound.Abort(QuicAbortDirection.Write, 0x55);
                return Task.CompletedTask;
            },
            typeof(QuicException),
            "reset",
            cancel.Token);

        using (var writeCancel = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token))
        {
            await RunFailureAsync(
                _ =>
                {
                    writeCancel.Cancel();
                    return Task.CompletedTask;
                },
                typeof(OperationCanceledException),
                "cancel",
                writeCancel.Token);
        }

        await RunFailureAsync(
            session => session.CloseClient(),
            typeof(QuicException),
            "connection close",
            cancel.Token);

        await RunFailureAsync(
            session => session.Outbound.DisposeAsync().AsTask(),
            typeof(QuicException),
            "dispose",
            cancel.Token);
    }

    private sealed class RelayProgress
    {
        public long Completed;
        public long CompletedBytes;
        public long Taken;
        public long TakenAtPark;
        public long CompletedAtPark;
        public int Parked;
    }

    private sealed class AckHoldingRelay : IAsyncDisposable
    {
        private readonly Socket _clientFacing;
        private readonly Socket _serverFacing;
        private readonly IPEndPoint _serverEndpoint;
        private readonly CancellationTokenSource _cts;
        private readonly Task _toServer;
        private readonly Task _toClient;
        private readonly List<byte[]> _held = new();
        private IPEndPoint? _clientEndpoint;
        private int _holdClientToServer;
        private int _heldDatagramCount;

        public AckHoldingRelay(IPEndPoint serverEndpoint, CancellationToken cancellationToken)
        {
            _serverEndpoint = serverEndpoint;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _clientFacing = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _clientFacing.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            _serverFacing = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _serverFacing.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            _toServer = Task.Run(ForwardToServerAsync, cancellationToken);
            _toClient = Task.Run(ForwardToClientAsync, cancellationToken);
        }

        public IPEndPoint LocalEndPoint => (IPEndPoint)_clientFacing.LocalEndPoint!;

        public bool HoldClientToServer
        {
            set => Volatile.Write(ref _holdClientToServer, value ? 1 : 0);
        }

        public int HeldDatagramCount => Volatile.Read(ref _heldDatagramCount);

        public void ReleaseClientToServer()
        {
            Volatile.Write(ref _holdClientToServer, 0);
            List<byte[]> pending;
            lock (_held)
            {
                pending = [.. _held];
                _held.Clear();
                Volatile.Write(ref _heldDatagramCount, 0);
            }

            for (int i = 0; i < pending.Count; i++)
            {
                _serverFacing.SendTo(pending[i], SocketFlags.None, _serverEndpoint);
            }
        }

        private async Task ForwardToServerAsync()
        {
            byte[] buffer = new byte[65536];
            EndPoint any = new IPEndPoint(IPAddress.Any, 0);
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    SocketReceiveFromResult received = await _clientFacing
                        .ReceiveFromAsync(buffer, SocketFlags.None, any, _cts.Token).ConfigureAwait(false);
                    _clientEndpoint = (IPEndPoint)received.RemoteEndPoint;
                    byte[] datagram = buffer.AsSpan(0, received.ReceivedBytes).ToArray();
                    if (Volatile.Read(ref _holdClientToServer) != 0)
                    {
                        lock (_held)
                        {
                            _held.Add(datagram);
                            Volatile.Write(ref _heldDatagramCount, _held.Count);
                        }

                        continue;
                    }

                    await _serverFacing.SendToAsync(
                        datagram, SocketFlags.None, _serverEndpoint, _cts.Token).ConfigureAwait(false);
                }
            }
            catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException or SocketException)
            {
            }
        }

        private async Task ForwardToClientAsync()
        {
            byte[] buffer = new byte[65536];
            EndPoint any = new IPEndPoint(IPAddress.Any, 0);
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    SocketReceiveFromResult received = await _serverFacing
                        .ReceiveFromAsync(buffer, SocketFlags.None, any, _cts.Token).ConfigureAwait(false);
                    IPEndPoint? client = _clientEndpoint;
                    if (client is null)
                    {
                        continue;
                    }

                    await _clientFacing.SendToAsync(
                        buffer.AsMemory(0, received.ReceivedBytes), SocketFlags.None, client, _cts.Token)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException or SocketException)
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _clientFacing.Dispose();
            _serverFacing.Dispose();
            try
            {
                await Task.WhenAll(_toServer, _toClient).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }

            _cts.Dispose();
        }
    }

    private static async Task FillUntilPaused(ManagedQuicStream stream, byte[] chunk, int cap, CancellationToken cancellationToken)
    {
        int sent = 0;
        while (sent < cap)
        {
            await stream.WriteAsync(chunk, cancellationToken);
            sent += chunk.Length;
        }
    }

    private static async Task FillOwnedUntilPaused(
        ManagedQuicStream stream,
        byte[] chunk,
        int cap,
        CancellationToken cancellationToken,
        Action<byte[]>? returner = null)
    {
        int sent = 0;
        while (sent < cap)
        {
            byte[] rented = ArrayPool<byte>.Shared.Rent(chunk.Length);
            chunk.CopyTo(rented, 0);
            await stream.WriteOwnedAsync(
                rented,
                0,
                chunk.Length,
                completeWrites: false,
                returner ?? (static buffer => ArrayPool<byte>.Shared.Return(buffer)),
                cancellationToken);
            sent += chunk.Length;
        }
    }

    private static async Task WriteAll(ManagedQuicStream stream, byte[] payload, CancellationToken cancellationToken)
    {
        int offset = 0;
        while (offset < payload.Length)
        {
            int take = Math.Min(ChunkBytes, payload.Length - offset);
            await stream.WriteAsync(payload.AsMemory(offset, take), cancellationToken);
            offset += take;
        }
    }

    private static async Task<byte[]> ReadExact(ManagedQuicStream stream, int length, CancellationToken cancellationToken)
    {
        byte[] got = new byte[length];
        int filled = 0;
        while (filled < length)
        {
            int count = await stream.ReadAsync(got.AsMemory(filled), cancellationToken);
            if (count == 0)
            {
                break;
            }

            filled += count;
        }

        Assert.AreEqual(length, filled);
        return got;
    }

    private static async Task<bool> ReadUntilResetOrEnd(ManagedQuicStream stream, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[16 * 1024];
        while (true)
        {
            try
            {
                int count = await stream.ReadAsync(buffer, cancellationToken);
                if (count == 0)
                {
                    return false;
                }
            }
            catch (QuicException)
            {
                return true;
            }
        }
    }

    private static async Task DrainUntilEndOrReset(ManagedQuicStream stream, CancellationToken cancellationToken)
    {
        try
        {
            await ReadUntilResetOrEnd(stream, cancellationToken);
        }
        catch (Exception error) when (error is OperationCanceledException or QuicException)
        {
        }
    }

    private static async Task WaitUntil(Func<bool> condition, CancellationToken cancellationToken)
    {
        while (!condition())
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(5, cancellationToken);
        }
    }

    private static async Task<bool> WaitUntilOrTimeout(Func<bool> condition, TimeSpan timeout, CancellationToken cancellationToken)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (DateTime.UtcNow >= deadline)
            {
                return false;
            }

            await Task.Delay(5, cancellationToken);
        }

        return true;
    }

    private static byte[] Pattern(int length, int seed)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < length; i++)
        {
            data[i] = (byte)(seed + i);
        }

        return data;
    }

    private sealed class Session : IAsyncDisposable
    {
        private Session(
            ManagedQuicListener listener,
            ManagedQuicConnection client,
            ManagedQuicConnection server,
            ManagedQuicStream outbound,
            ManagedQuicStream inbound,
            X509Certificate2 certificate)
        {
            Listener = listener;
            Client = client;
            Server = server;
            Outbound = outbound;
            Inbound = inbound;
            Certificate = certificate;
        }

        internal ManagedQuicListener Listener { get; }

        internal ManagedQuicConnection Client { get; }

        internal ManagedQuicConnection Server { get; }

        internal ManagedQuicStream Outbound { get; }

        internal ManagedQuicStream Inbound { get; }

        private X509Certificate2 Certificate { get; }

        private bool _clientClosed;

        internal async Task CloseClient()
        {
            if (_clientClosed)
            {
                return;
            }

            _clientClosed = true;
            await Client.DisposeAsync();
        }

        internal static async Task<Session> Open(int streams, TimeSpan idle, CancellationToken cancellationToken)
        {
            X509Certificate2 certificate = CertificateFactory();
            ManagedQuicListener listener = await Listen(certificate, cancellationToken, idle);
            listener.AdvertisedBidirectionalStreams = (ulong)streams;
            ManagedQuicConnection client = await Connect(listener, cancellationToken, idle);
            ManagedQuicConnection server = await listener.AcceptConnectionAsync(cancellationToken);
            ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancellationToken);
            await outbound.WriteAsync(new byte[] { 1 }, cancellationToken);
            ManagedQuicStream inbound = await server.AcceptPeerInitiatedStreamAsync(cancellationToken);
            byte[] first = new byte[1];
            Assert.AreEqual(1, await inbound.ReadAsync(first, cancellationToken));
            return new Session(listener, client, server, outbound, inbound, certificate);
        }

        public async ValueTask DisposeAsync()
        {
            await Outbound.DisposeAsync();
            await Inbound.DisposeAsync();
            if (!_clientClosed)
            {
                await Client.DisposeAsync();
            }

            await Server.DisposeAsync();
            await Listener.DisposeAsync();
            Certificate.Dispose();
        }
    }

    private static async Task<ManagedQuicListener> Listen(X509Certificate2 certificate, CancellationToken cancellationToken, TimeSpan idle = default)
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

    private static Task<ManagedQuicConnection> Connect(ManagedQuicListener listener, CancellationToken cancellationToken, TimeSpan idle = default) =>
        ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            IdleTimeout = idle,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions { TargetHost = "localhost", RemoteCertificateValidationCallback = QuicTestCertificates.Accept },
        }, cancellationToken).AsTask();

    private static X509Certificate2 CertificateFactory()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}
#pragma warning restore CA1416
