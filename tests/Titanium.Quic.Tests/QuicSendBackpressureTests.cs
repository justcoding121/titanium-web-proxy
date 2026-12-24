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
        await using Session session = await Session.Open(cancel.Token, streams: 4);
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
        await using Session session = await Session.Open(cancel.Token, streams: 4);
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
        await using Session session = await Session.Open(cancel.Token, streams: 8);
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
    public async Task AClientResetEndsAPausedWrite()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(cancel.Token, streams: 4);
        byte[] chunk = Pattern(ChunkBytes, 4);
        Task writer = FillUntilPaused(session.Outbound, chunk, 4 * 1024 * 1024, cancel.Token);
        await WaitUntil(() => session.Outbound.SendPaused, cancel.Token);
        session.Client.SessionForTest.SetHoldSendResumeForTest(true);

        session.Inbound.Abort(QuicAbortDirection.Read, 0x10c);
        QuicException error = await Assert.ThrowsExceptionAsync<QuicException>(() => writer);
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
        await using Session session = await Session.Open(cancel.Token, streams: 4);
        byte[] chunk = Pattern(ChunkBytes, 5);
        Task writer = FillUntilPaused(session.Outbound, chunk, 4 * 1024 * 1024, cancel.Token);
        await WaitUntil(() => session.Outbound.SendPaused, cancel.Token);
        session.Client.SessionForTest.SetHoldSendResumeForTest(true);

        await session.CloseClient();
        await Assert.ThrowsExceptionAsync<QuicException>(() => writer);
        Assert.IsFalse(session.Outbound.SendPaused);
    }

    [TestMethod]
    [Timeout(40000)]
    public async Task ManyStreamsTogetherRespectTheConnectionLimit()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        const int streamCount = 12;
        await using Session session = await Session.Open(cancel.Token, streams: streamCount + 2);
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
        await using Session session = await Session.Open(cancel.Token, streams: 4);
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
        await using Session session = await Session.Open(cancel.Token, streams: 4);
        byte[] chunk = Pattern(ChunkBytes, 12);
        using var writeCancel = new CancellationTokenSource();
        Task writer = FillUntilPaused(session.Outbound, chunk, 4 * 1024 * 1024, writeCancel.Token);
        await WaitUntil(() => session.Outbound.SendPaused, cancel.Token);
        session.Client.SessionForTest.SetHoldSendResumeForTest(true);
        writeCancel.Cancel();
        await Assert.ThrowsExceptionAsync<OperationCanceledException>(() => writer);
        Assert.IsFalse(session.Outbound.SendPaused);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task DisposingAPausedStreamEndsTheWait()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(cancel.Token, streams: 4);
        byte[] chunk = Pattern(ChunkBytes, 13);
        Task writer = FillUntilPaused(session.Outbound, chunk, 4 * 1024 * 1024, cancel.Token);
        await WaitUntil(() => session.Outbound.SendPaused, cancel.Token);
        session.Client.SessionForTest.SetHoldSendResumeForTest(true);
        await session.Outbound.DisposeAsync();
        await Assert.ThrowsExceptionAsync<QuicException>(() => writer);
        Assert.IsFalse(session.Outbound.SendPaused);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task ASecondWriteWhilePausedIsRejected()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(cancel.Token, streams: 4);
        byte[] chunk = Pattern(ChunkBytes, 14);
        Task writer = FillUntilPaused(session.Outbound, chunk, 4 * 1024 * 1024, cancel.Token);
        await WaitUntil(() => session.Outbound.SendPaused, cancel.Token);
        session.Client.SessionForTest.SetHoldSendResumeForTest(true);
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(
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
        await using Session session = await Session.Open(cancel.Token, streams: 4);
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
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(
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
        await using Session session = await Session.Open(cancel.Token, streams: 4);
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
        await using Session session = await Session.Open(cancel.Token, streams: 8);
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
        await using Session session = await Session.Open(cancel.Token, streams: 8);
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
    public async Task StopSendingBetweenFullAndParkEndsTheWrite()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(cancel.Token, streams: 4);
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
        QuicException error = await Assert.ThrowsExceptionAsync<QuicException>(() => writer);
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
        await using Session session = await Session.Open(cancel.Token, streams: 4);
        byte[] chunk = Pattern(ChunkBytes, 23);
        using var writeCancel = new CancellationTokenSource();
        session.Outbound.BeforeParkSendPauseForTest = () => writeCancel.Cancel();
        Task writer = FillUntilPaused(session.Outbound, chunk, 4 * 1024 * 1024, writeCancel.Token);
        await Assert.ThrowsExceptionAsync<OperationCanceledException>(() => writer);
        Assert.IsFalse(session.Outbound.SendPaused);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task ACoalescedDirectWriteHonoursTheStreamLimit()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(cancel.Token, streams: 8);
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
        await using Session session = await Session.Open(cancel.Token, streams: 4);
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
        await using Session session = await Session.Open(cancel.Token, streams: 4);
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
        await using Session session = await Session.Open(cancel.Token, streams: 4);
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
        await Assert.ThrowsExceptionAsync<OperationCanceledException>(() => firstFin);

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
        await using Session session = await Session.Open(cancel.Token, streams: 4);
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
    public async Task ADisposeDuringAResumeThatReparksEndsTheWrite()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(cancel.Token, streams: 4);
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
        await using Session session = await Session.Open(cancel.Token, streams: 4);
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
        await using Session session = await Session.Open(cancel.Token, streams: 4);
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
        await Assert.ThrowsExceptionAsync<OperationCanceledException>(() => second);
        Assert.IsFalse(session.Outbound.SendPaused);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task AReadyCountLargerThanIntStillKeepsTheStreamSending()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(cancel.Token, streams: 4);
        session.Outbound.SetSendOffsetsForTest(0, (long)int.MaxValue + 8192);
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
        await using Session session = await Session.Open(cancel.Token, streams: 4);
        Assert.AreEqual(0, session.Client.SessionForTest.StreamUnsentForTest(1_000_003));
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task APausedWriteWithoutACancelTokenStillResumes()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(cancel.Token, streams: 4);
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
        await using Session session = await Session.Open(cancel.Token, streams: 4);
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
        await using Session session = await Session.Open(cancel.Token, streams: stalled + 3);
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
        await using Session session = await Session.Open(cancel.Token, streams: 4);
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
        await using Session session = await Session.Open(cancel.Token, streams: stalled + 3);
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
        await using Session session = await Session.Open(cancel.Token, streams: 4, idle: TimeSpan.FromMilliseconds(400));
        byte[] chunk = Pattern(ChunkBytes, 28);
        Task writer = FillUntilPaused(session.Outbound, chunk, 4 * 1024 * 1024, cancel.Token);
        await WaitUntil(() => session.Outbound.SendPaused, cancel.Token);
        session.Client.SessionForTest.SetHoldSendResumeForTest(true);
        await Assert.ThrowsExceptionAsync<QuicException>(() => writer);
        Assert.IsFalse(session.Outbound.SendPaused);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task ConnectionUnsentMatchesTheSendingWalk()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using Session session = await Session.Open(cancel.Token, streams: 4);
        byte[] chunk = Pattern(ChunkBytes, 29);
        Task writer = FillUntilPaused(session.Outbound, chunk, 4 * 1024 * 1024, cancel.Token);
        await WaitUntil(() => session.Outbound.SendPaused, cancel.Token);
        Assert.IsTrue(session.Outbound.UnsentSendBytes > 0);
        Assert.IsTrue(session.Client.SessionForTest.ConnectionUnsentWalkForTest > 0);
        await ReadExact(session.Inbound, 4 * 1024 * 1024, cancel.Token);
        await writer;
        await WaitUntil(() => session.Client.SessionForTest.ConnectionUnsentWalkForTest == 0, cancel.Token);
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

    private static async Task WaitUntil(Func<bool> condition, CancellationToken cancellationToken)
    {
        while (!condition())
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(5, cancellationToken);
        }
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

        internal static async Task<Session> Open(CancellationToken cancellationToken, int streams, TimeSpan idle = default)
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
