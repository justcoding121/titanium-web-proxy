using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicFlowEdgeTests
{
    [TestMethod]
    public void SendCreditStopsAtTheSmallerLimitAndResumes()
    {
        var flow = new QuicFlow();
        flow.SetLocal(Parameters(100, 100, 100, 100, 4, 4), client: true);
        flow.SetPeer(Parameters(2, 5, 5, 3, 1, 1));

        Assert.AreEqual(0, flow.Queue(0, [], out bool blocked));
        Assert.IsTrue(blocked);
        Assert.AreEqual(0, flow.Queue(4, [1], out blocked));
        Assert.IsTrue(blocked);
        Assert.AreEqual(0, flow.Queue(6, [1], out blocked));

        int sent = flow.Queue(0, [1, 2, 3, 4, 5], out blocked);
        Assert.AreEqual(2, sent);
        Assert.IsTrue(blocked);
        List<Outgoing> ready = flow.TakeReady();
        Assert.AreEqual(1, ready.Count);
        Assert.AreEqual(0L, ready[0].Offset);
        CollectionAssert.AreEqual(new byte[] { 1, 2 }, ready[0].ToArray());
        Assert.AreEqual(0, flow.TakeReady().Count);

        flow.RaiseSend(2, 0, 5);
        Assert.IsTrue(flow.SendBlocked);
        flow.RaiseSend(20, 0, 5);
        Assert.IsFalse(flow.SendBlocked);
        ready = flow.TakeReady();
        Assert.AreEqual(2L, ready[0].Offset);
        CollectionAssert.AreEqual(new byte[] { 3, 4, 5 }, ready[0].ToArray());

        Assert.AreEqual(3, flow.Queue(1, [6, 7, 8], out _));
        Assert.AreEqual(3, flow.Queue(2, [9, 10, 11, 12], out blocked));
        Assert.IsTrue(blocked);
        ready = flow.TakeReady();
        CollectionAssert.AreEqual(new byte[] { 6, 7, 8 }, ready[0].ToArray());
        CollectionAssert.AreEqual(new byte[] { 9, 10, 11 }, ready[1].ToArray());

        var raised = new QuicFlow();
        raised.SetLocal(Parameters(100, 100, 100, 100, 4, 4), client: true);
        raised.SetPeer(Parameters(100, 100, 2, 0, 4, 4));
        Assert.AreEqual(2, raised.Queue(0, [1, 2, 3, 4], out bool still));
        Assert.IsTrue(still);
        raised.RaiseSend(100, 0, 2);
        Assert.IsTrue(raised.SendBlocked);
        raised.RaiseSend(100, 0, 4);
        Assert.IsFalse(raised.SendBlocked);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4 }, raised.TakeReady()[0].ToArray());
        Assert.AreEqual(0, raised.Queue(2, [9], out still));
        Assert.IsTrue(still);
    }

    [TestMethod]
    public void ResetStreamsGiveTheConnectionWindowBack()
    {
        const ulong window = QuicFlow.ReceiveWindowBytes;
        var flow = new QuicFlow();
        flow.SetLocal(Parameters(window, window, window, window, 64, 4), client: false);
        flow.SetPeer(Parameters(window, window, window, window, 4, 4));
        ulong announced = window;
        ulong used = 0;
        for (ulong i = 0; i < 12; i++)
        {
            Assert.IsTrue(flow.AcceptStream(i * 4, 0, new byte[1000], out ulong error), "stream " + i + " error " + error);
            Assert.IsTrue(flow.NoteReset(i * 4, window / 2, 7, out error), "reset " + i + " error " + error);
            used += window / 2;
            if (flow.TryTakeUnreadCredit(out ulong limit))
            {
                announced = limit;
            }

            Assert.AreEqual(used + window, announced, "every byte up to the final size came back");
        }

        Assert.IsFalse(flow.TryTakeUnreadCredit(out _), "credit is announced once");
    }

    [TestMethod]
    public void AResetPastTheConnectionLimitIsRefused()
    {
        var flow = new QuicFlow();
        flow.SetLocal(Parameters(100, 200, 200, 200, 4, 4), client: false);
        flow.SetPeer(Parameters(100, 100, 100, 100, 4, 4));
        Assert.IsTrue(flow.AcceptStream(0, 0, new byte[60], out _));
        Assert.IsFalse(flow.NoteReset(4, 41, 7, out ulong error));
        Assert.AreEqual(QuicFlow.FlowControlError, error);
        Assert.IsFalse(flow.NoteReset(4, ulong.MaxValue >> 2, 7, out error));
        Assert.AreEqual(QuicFlow.FlowControlError, error);
        Assert.IsTrue(flow.NoteReset(4, 40, 7, out error), "error " + error);
    }

    [TestMethod]
    public void AnAbandonedStreamGivesBackWhatArrivesLater()
    {
        const ulong window = QuicFlow.ReceiveWindowBytes;
        var flow = new QuicFlow();
        flow.SetLocal(Parameters(window, window, window, window, 4, 4), client: false);
        flow.SetPeer(Parameters(window, window, window, window, 4, 4));
        byte[] half = new byte[(int)(window / 2)];
        Assert.IsTrue(flow.AcceptStream(0, 0, half, out _));
        Assert.IsFalse(flow.TryTakeUnreadCredit(out _), "the application may still read it");
        flow.AbandonReceive(0);
        Assert.IsTrue(flow.TryTakeUnreadCredit(out ulong limit));
        Assert.AreEqual(window + window / 2, limit);
        Assert.IsTrue(flow.AcceptStream(0, window / 2, half, out _));
        Assert.IsTrue(flow.TryTakeUnreadCredit(out limit));
        Assert.AreEqual(window * 2, limit);
    }

    [TestMethod]
    public void ReceiveCreditRejectsAWrapAndASecondLimit()
    {
        var flow = new QuicFlow();
        flow.SetLocal(Parameters(100, 100, 100, 100, 1, 1), client: true);
        flow.SetPeer(Parameters(100, 100, 100, 100, 1, 1));

        Assert.IsFalse(flow.AcceptStream(4, 0, [1], out ulong error));
        Assert.AreEqual(QuicFlow.StreamStateError, error);
        Assert.IsFalse(flow.AcceptStream(5, 0, [1], out error));
        Assert.AreEqual(QuicFlow.StreamLimitError, error);
        Assert.IsTrue(flow.Queue(0, [9], out _) > 0);
        Assert.AreEqual(1, flow.TakeReady().Count);
        Assert.IsFalse(flow.AcceptStream(0, ulong.MaxValue, [1], out error));
        Assert.AreEqual(QuicFrameReader.ProtocolViolation, error);

        Assert.IsTrue(flow.AcceptStream(0, 2, [3, 4], out error));
        Assert.AreEqual(0UL, error);
        Assert.AreEqual(0, flow.Received.Length);
        Assert.IsTrue(flow.AcceptStream(0, 0, [1, 2], out _));
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4 }, flow.Received);
        Assert.IsTrue(flow.AcceptStream(0, 0, [1, 2], out _));
        Assert.AreEqual(4, flow.Received.Length);

        var limited = new QuicFlow();
        limited.SetLocal(Parameters(4, 2, 8, 8, 4, 4), client: true);
        limited.SetPeer(Parameters(4, 2, 8, 8, 4, 4));
        Assert.IsTrue(limited.Queue(0, [9], out _) > 0);
        Assert.AreEqual(1, limited.TakeReady().Count);
        Assert.IsFalse(limited.AcceptStream(0, 0, [1, 2, 3], out error));
        Assert.AreEqual(QuicFlow.FlowControlError, error);
        Assert.IsTrue(limited.AcceptStream(0, 0, [1, 2], out _));
        Assert.IsFalse(limited.AcceptStream(1, 0, [5, 6, 7], out error));
        Assert.AreEqual(QuicFlow.FlowControlError, error);
        limited.Grant(1, 8, 4);
        Assert.IsFalse(limited.AcceptStream(1, 0, [5, 6, 7], out error));
        limited.Grant(1, 8, 10);
        Assert.IsTrue(limited.AcceptStream(1, 0, [5, 6, 7], out _));
        CollectionAssert.AreEqual(new byte[] { 1, 2, 5, 6, 7 }, limited.Received);

        var granted = new QuicFlow();
        granted.SetLocal(Parameters(100, 2, 100, 100, 4, 4), client: true);
        granted.SetPeer(Parameters(100, 2, 100, 100, 4, 4));
        Assert.IsTrue(granted.Queue(0, [9], out _) > 0);
        Assert.AreEqual(1, granted.TakeReady().Count);
        Assert.IsTrue(granted.AcceptStream(0, 0, [1, 2], out _));
        granted.Grant(0, 2, 100);
        Assert.IsFalse(granted.AcceptStream(0, 2, [3, 4], out error));
        Assert.AreEqual(QuicFlow.FlowControlError, error);
        granted.Grant(0, 4, 100);
        Assert.IsTrue(granted.AcceptStream(0, 2, [3, 4], out _));
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4 }, granted.Received);

        var wide = new QuicFlow();
        wide.SetLocal(Parameters(100000, 100000, 100000, 100000, 4, 4), client: true);
        wide.SetPeer(Parameters(100000, 100000, 100000, 100000, 4, 4));
        Assert.IsTrue(wide.Queue(0, [9], out _) > 0);
        Assert.AreEqual(1, wide.TakeReady().Count);

        // A sender may fill the window we advertised, so every byte of it can be out of order.
        Assert.IsTrue(wide.AcceptStream(0, 16385, [1], out _));

        // Past the advertised limit stays an error, and a gap beyond the window is a protocol fault.
        Assert.IsFalse(wide.AcceptStream(0, 100001, [1], out error));
        Assert.AreEqual(QuicFlow.FlowControlError, error);

        Assert.IsFalse(flow.NoteReset(0, 1, 0, out error));
        Assert.AreEqual(QuicFlow.FinalSizeError, error);
        Assert.IsTrue(flow.NoteReset(0, 4, 0, out _));
        Assert.AreEqual(1, flow.ResetsDelivered);
        Assert.IsTrue(flow.NoteReset(0, 4, 0, out _));
        Assert.AreEqual(1, flow.ResetsDelivered);
        Assert.IsFalse(flow.NoteReset(0, 5, 0, out error));
        Assert.AreEqual(QuicFlow.FinalSizeError, error);
        Assert.AreEqual(1, flow.ResetsDelivered);

        Assert.IsFalse(flow.NoteStopSending(2, out error));
        Assert.AreEqual(QuicFlow.StreamStateError, error);
        Assert.AreEqual(1, flow.Queue(2, [1], out _));
        Assert.IsTrue(flow.NoteStopSending(2, out error));
        Assert.AreEqual(0UL, error);
        Assert.IsTrue(flow.NoteStopSending(2, out _));
        Assert.AreEqual(1, flow.StopsDelivered);
        Assert.IsFalse(flow.NoteReset(2, 1, 0, out error));
        Assert.AreEqual(QuicFlow.StreamStateError, error);
        Assert.IsFalse(flow.RaiseSend(null, 3, 10));

        var rewindable = new QuicFlow();
        rewindable.SetLocal(Parameters(100, 100, 100, 100, 4, 4), client: true);
        rewindable.SetPeer(Parameters(100, 100, 100, 100, 4, 4));
        Assert.AreEqual(3, rewindable.Queue(0, [6, 7, 8], out _));
        List<Outgoing> taken = rewindable.TakeReady();
        Assert.AreEqual(0L, taken[0].Offset);
        Assert.AreEqual(3, taken[0].Length);
        rewindable.ReturnReady(0, 2);
        List<Outgoing> returned = rewindable.TakeReady();
        Assert.AreEqual(2L, returned[0].Offset);
        CollectionAssert.AreEqual(new byte[] { 8 }, returned[0].ToArray());
    }

    [TestMethod]
    public void CryptoAndAGapReassembleInOrder()
    {
        var flow = new QuicFlow();
        Assert.IsTrue(flow.PushCrypto(QuicPacketKind.Initial, 0, [1], out ReadOnlySpan<byte> ready, out _));
        CollectionAssert.AreEqual(new byte[] { 1 }, ready.ToArray());
        Assert.IsTrue(flow.PushCrypto(QuicPacketKind.Handshake, 1, [3], out ready, out _));
        Assert.AreEqual(0, ready.Length);
        Assert.IsTrue(flow.PushCrypto(QuicPacketKind.Handshake, 0, [2], out ready, out _));
        CollectionAssert.AreEqual(new byte[] { 2, 3 }, ready.ToArray());
        var bounded = new QuicFlow();
        Assert.IsTrue(bounded.PushCrypto(QuicPacketKind.Initial, 16384, [1], out _, out _));
        Assert.IsFalse(bounded.PushCrypto(QuicPacketKind.Initial, 16385, [1], out _, out ulong cryptoError));
        Assert.AreEqual(QuicFlow.CryptoBufferExceeded, cryptoError);

        var sink = new CaptureSink();
        var buffer = new QuicReassembly(8);
        Assert.IsTrue(buffer.Push(0, [], 99, sink, out _));
        Assert.IsFalse(buffer.Push(ulong.MaxValue, [1], 99, sink, out ulong error));
        Assert.AreEqual(QuicFrameReader.ProtocolViolation, error);
        Assert.IsFalse(buffer.Push(9, [1], 99, sink, out error));
        Assert.AreEqual(99UL, error);
        long at = sink.End;
        Assert.IsTrue(buffer.Push(2, [3, 4], 99, sink, out _));
        Assert.AreEqual(0, sink.End - at);
        Assert.IsTrue(buffer.Push(2, [3, 4], 99, sink, out _));
        Assert.IsTrue(buffer.Push(0, [1, 2], 99, sink, out _));
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4 }, sink.Written);
        at = sink.End;
        Assert.IsTrue(buffer.Push(3, [4, 5, 6], 99, sink, out _));
        CollectionAssert.AreEqual(new byte[] { 5, 6 }, sink.Written[(int)at..]);

        var held = new QuicReassembly(8);
        Assert.IsTrue(held.Push(1, new byte[4], 99, sink, out _));
        Assert.IsTrue(held.Push(5, new byte[4], 99, sink, out _));
        Assert.IsFalse(held.Push(6, [1], 99, sink, out error));
        Assert.AreEqual(99UL, error);

        var ordered = new QuicReassembly(32);
        var ahead = new CaptureSink();
        Assert.IsTrue(ordered.Push(6, [7], 99, ahead, out _));
        Assert.IsTrue(ordered.Push(2, [3, 4], 99, ahead, out _));
        at = ahead.End;
        Assert.IsTrue(ordered.Push(0, [1, 2], 99, ahead, out _));
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4 }, ahead.Written[(int)at..]);
        at = ahead.End;
        Assert.IsTrue(ordered.Push(4, [5, 6], 99, ahead, out _));
        CollectionAssert.AreEqual(new byte[] { 5, 6, 7 }, ahead.Written[(int)at..]);
    }

    [TestMethod]
    public void AServerUsesTheOppositeStreamDirection()
    {
        var server = new QuicFlow();
        server.SetLocal(Parameters(20, 5, 2, 4, 2, 2), client: false);
        server.SetPeer(Parameters(20, 2, 5, 4, 2, 2));

        Assert.AreEqual(2, server.Queue(0, [1, 2, 3], out bool blocked));
        Assert.IsTrue(blocked);
        Assert.AreEqual(3, server.Queue(1, [4, 5, 6], out _));
        Assert.AreEqual(4, server.Queue(3, [7, 8, 9, 10, 11], out blocked));
        Assert.IsTrue(blocked);
        Assert.AreEqual(0, server.Queue(8, [1], out _));
        Assert.AreEqual(0, server.Queue(11, [1], out _));

        Assert.IsFalse(server.AcceptStream(0, 0, [1, 2, 3], out ulong error));
        Assert.AreEqual(QuicFlow.FlowControlError, error);
        Assert.IsTrue(server.AcceptStream(0, 0, [1, 2], out _));
        Assert.IsTrue(server.AcceptStream(1, 0, [3, 4, 5, 6, 7], out _));
        Assert.IsFalse(server.AcceptStream(3, 0, [1, 2, 3, 4, 5], out error));
        Assert.AreEqual(QuicFlow.StreamStateError, error);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4, 5, 6, 7 }, server.Received);
    }

    [TestMethod]
    public void EachStreamKeepsItsOwnBytesAndAFinEndsTheRead()
    {
        var flow = new QuicFlow();
        flow.SetLocal(Parameters(100, 100, 100, 100, 4, 4), client: false);
        flow.SetPeer(Parameters(100, 100, 100, 100, 4, 4));
        Assert.IsTrue(flow.TryAllocateRemote(unidirectional: false, out ulong first));
        Assert.IsTrue(flow.TryAllocateRemote(unidirectional: false, out ulong second));
        Assert.AreEqual(0UL, first);
        Assert.AreEqual(4UL, second);
        Assert.IsTrue(flow.AcceptStream(0, 0, [1, 2], out _, fin: true));
        Assert.IsTrue(flow.AcceptStream(4, 0, [3], out _));
        byte[] one = new byte[2];
        byte[] two = new byte[1];
        Assert.AreEqual(2, flow.CopyDelivered(0, 0, one));
        Assert.AreEqual(1, flow.CopyDelivered(4, 0, two));
        Assert.AreEqual(1, one[0]);
        Assert.AreEqual(3, two[0]);
        Assert.IsTrue(flow.IsStreamReadClosed(0, 2));
        Assert.IsFalse(flow.IsStreamReadClosed(4, 1));
        Assert.IsTrue(flow.AcceptStream(4, 1, [], out _, fin: true));
        Assert.IsTrue(flow.IsStreamReadClosed(4, 1));
    }

    [TestMethod]
    public void AFinishedSendReturnsItsTailBlockAndAPartialSendKeepsIt()    {
        var send = new QuicSendBuffer();
        byte[] data = new byte[100];
        data[10] = 0x3C;
        data[80] = 0x4D;
        send.Write(data);
        send.Credit(40);
        send.Frame(40);
        send.Collect();
        Assert.AreEqual(1, send.PooledBlockCount);
        Assert.AreEqual(0x3C, send.Read(10, 1)[0]);
        Assert.AreEqual(0x4D, send.Read(80, 1)[0]);

        send.Rewind(20);
        send.Collect();
        Assert.AreEqual(1, send.PooledBlockCount);
        Assert.AreEqual(0x3C, send.Read(10, 1)[0]);
        send.Frame(send.Ready);
        send.Collect();
        Assert.AreEqual(1, send.PooledBlockCount);

        send.Credit(60);
        send.Frame(send.Ready);
        send.Collect();
        Assert.AreEqual(0, send.PooledBlockCount);
        send.Write(new byte[] { 7 });
        send.Credit(1);
        Assert.AreEqual(1, send.PooledBlockCount);
        Assert.AreEqual(7, send.Read(100, 1)[0]);

        var wide = new QuicSendBuffer();
        byte[] big = new byte[QuicSendBuffer.BlockSize + 50];
        wide.Write(big);
        wide.Credit(big.Length);
        wide.Frame(wide.Ready);
        wide.Collect();
        Assert.AreEqual(0, wide.PooledBlockCount);
    }

    [TestMethod]
    public void AFullyReadReceiveReturnsItsTailBlockAndAPartialReadKeepsIt()
    {
        var ring = new QuicReceiveRing();
        byte[] data = new byte[100];
        data[50] = 0x5A;
        ring.Write(0, data);
        Assert.AreEqual(1, ring.PooledBlockCount);
        ring.Release(40);
        Assert.AreEqual(1, ring.PooledBlockCount);
        byte[] got = new byte[1];
        Assert.AreEqual(1, ring.CopyTo(50, got));
        Assert.AreEqual(0x5A, got[0]);
        ring.Release(100);
        Assert.AreEqual(0, ring.PooledBlockCount);
        Assert.AreEqual(0, ring.CopyTo(50, got));

        var wide = new QuicReceiveRing();
        byte[] big = new byte[QuicSendBuffer.BlockSize + 30];
        big[^1] = 9;
        wide.Write(0, big);
        wide.Release(40);
        Assert.IsTrue(wide.PooledBlockCount > 0);
        wide.Release(big.Length);
        Assert.AreEqual(0, wide.PooledBlockCount);
    }

    [TestMethod]
    public void RetiredStreamsLeaveTheTableAndStayBoundedUnderChurn()
    {
        var flow = new QuicFlow();
        flow.SetLocal(Parameters(1 << 20, 1 << 20, 1 << 20, 1 << 20, 1024, 1024), client: true);
        flow.SetPeer(Parameters(1 << 20, 1 << 20, 1 << 20, 1 << 20, 1024, 1024));

        // An HTTP/3 client opens one bidirectional request stream per request on one connection. Before the retirement, the
        // flow table and the send list kept every one of them, and each pass over the table grew with the request count.
        const int requests = 600;
        for (int i = 0; i < requests; i++)
        {
            Assert.IsTrue(flow.TryAllocateLocal(unidirectional: false, out ulong streamId), "allocation {0}", i);
            Assert.AreEqual(4, flow.Queue(streamId, [1, 2, 3, 4], out _));
            List<Outgoing> ready = flow.TakeReady();
            Assert.AreEqual(1, ready.Count);
            Assert.AreEqual(4, ready[0].Length);
            flow.NoteLocalSendClosed(streamId);

            // The peer answers on the same stream and the application reads all of it.
            Assert.IsTrue(flow.AcceptStream(streamId, 0, [9, 8], out ulong error, fin: true), "accept {0} error 0x{1:x}", i, error);
            byte[] reply = new byte[2];
            Assert.AreEqual(2, flow.CopyDelivered(streamId, 0, reply));

            // The read of the last byte is what retires the stream: the window is nowhere near tight, so no credit is staged.
            flow.TryExtendReadWindow(streamId, 2, out _, out _);
        }

        Assert.IsTrue(flow.LiveStreamCount <= 2, "live streams {0}", flow.LiveStreamCount);
        Assert.AreEqual(0, flow.SendingStreamCount);
        Assert.IsTrue(flow.RetiredStreamsRecorded <= QuicFlow.RetiredLimit);
        Assert.IsTrue(flow.RetiredStreamsRecorded > 0);
    }

    [TestMethod]
    public void ARetiredResetStreamReportsResetBeforeItsFinalSize()
    {
        var flow = new QuicFlow();
        flow.SetLocal(Parameters(1 << 20, 1 << 20, 1 << 20, 1 << 20, 16, 16), client: true);
        flow.SetPeer(Parameters(1 << 20, 1 << 20, 1 << 20, 1 << 20, 16, 16));

        Assert.IsTrue(flow.TryAllocateLocal(unidirectional: false, out ulong streamId));
        Assert.AreEqual(1, flow.Queue(streamId, [1], out _));
        Assert.AreEqual(1, flow.TakeReady().Count);
        flow.NoteLocalSendClosed(streamId);
        Assert.IsTrue(flow.AcceptStream(streamId, 0, [7, 8], out ulong error));
        Assert.IsTrue(flow.NoteReset(streamId, 5, 42, out error));
        Assert.AreEqual(0, flow.LiveStreamCount, "the reset stream retired");

        for (long offset = 0; offset <= 5; offset++)
        {
            Assert.IsTrue(flow.IsStreamReadClosed(streamId, offset), "offset {0} is not read-closed", offset);
            Assert.IsTrue(flow.TryGetPeerReset(streamId, offset, out long applicationError), "offset {0} reported a clean end", offset);
            Assert.AreEqual(42L, applicationError, "offset {0}", offset);
        }
    }

    [TestMethod]
    public void ALateDuplicateForARetiredStreamDoesNotReopenIt()
    {
        var flow = new QuicFlow();
        flow.SetLocal(Parameters(1 << 20, 1 << 20, 1 << 20, 1 << 20, 16, 16), client: true);
        flow.SetPeer(Parameters(1 << 20, 1 << 20, 1 << 20, 1 << 20, 16, 16));

        Assert.IsTrue(flow.TryAllocateLocal(unidirectional: false, out ulong streamId));
        Assert.AreEqual(3, flow.Queue(streamId, [1, 2, 3], out _));
        Assert.AreEqual(1, flow.TakeReady().Count);
        flow.NoteLocalSendClosed(streamId);
        Assert.IsTrue(flow.AcceptStream(streamId, 0, [7], out _, fin: true));
        byte[] reply = new byte[1];
        Assert.AreEqual(1, flow.CopyDelivered(streamId, 0, reply));
        flow.TryExtendReadWindow(streamId, 1, out _, out _);

        int liveAfterRetirement = flow.LiveStreamCount;
        Assert.AreEqual(0, liveAfterRetirement, "the stream retired");

        // A retransmitted copy of the frame that closed it, at the same offset and size. It is dropped, and the record it is
        // checked against keeps the final size: this is RFC 9000 section 4.5.
        Assert.IsTrue(flow.AcceptStream(streamId, 0, [7], out ulong error, fin: true), "duplicate error 0x{0:x}", error);
        Assert.AreEqual(liveAfterRetirement, flow.LiveStreamCount, "the duplicate did not reopen the stream");

        // A frame that would move the final size past the record is rejected and closes nothing.
        Assert.IsFalse(flow.AcceptStream(streamId, 1, [7, 7], out error, fin: true));
        Assert.AreEqual(QuicFlow.FinalSizeError, error);
        Assert.AreEqual(liveAfterRetirement, flow.LiveStreamCount);

        // A reset with a different final size is a final-size error too, and the same one again is accepted and dropped.
        Assert.IsFalse(flow.NoteReset(streamId, 9, 0, out error));
        Assert.AreEqual(QuicFlow.FinalSizeError, error);
        Assert.IsTrue(flow.NoteReset(streamId, 1, 0, out error));
        Assert.AreEqual(0UL, error);
        Assert.AreEqual(liveAfterRetirement, flow.LiveStreamCount);
    }

    [TestMethod]
    public void GrantAfterRetirementRaisesTheRecordedWindowWithoutReopening()
    {
        var flow = new QuicFlow();
        flow.SetLocal(Parameters(1 << 20, 1 << 20, 1 << 20, 1 << 20, 16, 16), client: true);
        flow.SetPeer(Parameters(1 << 20, 1 << 20, 1 << 20, 1 << 20, 16, 16));

        Assert.IsTrue(flow.TryAllocateLocal(unidirectional: false, out ulong streamId));
        Assert.AreEqual(3, flow.Queue(streamId, [1, 2, 3], out _));
        Assert.AreEqual(1, flow.TakeReady().Count);
        flow.NoteLocalSendClosed(streamId);
        Assert.IsTrue(flow.AcceptStream(streamId, 0, [7], out _, fin: true));
        byte[] reply = new byte[1];
        Assert.AreEqual(1, flow.CopyDelivered(streamId, 0, reply));
        flow.TryExtendReadWindow(streamId, 1, out _, out _);
        Assert.AreEqual(0, flow.LiveStreamCount, "the stream retired");

        Assert.IsFalse(flow.Grant(streamId, 1 << 20, 1 << 20), "credit for a retired stream must not reopen it");
        Assert.AreEqual(0, flow.LiveStreamCount);
        Assert.IsTrue(flow.AcceptStream(streamId, 0, [7], out ulong error, fin: true), "duplicate error 0x{0:x}", error);
        Assert.AreEqual(0, flow.LiveStreamCount, "the raised record still drops the duplicate");
    }

    [TestMethod]
    public void AMaxStreamDataForARetiredLocalStreamIsDroppedNotAnError()
    {
        var flow = new QuicFlow();
        flow.SetLocal(Parameters(1 << 20, 1 << 20, 1 << 20, 1 << 20, 16, 16), client: true);
        flow.SetPeer(Parameters(1 << 20, 1 << 20, 1 << 20, 1 << 20, 16, 16));

        Assert.IsTrue(flow.TryAllocateLocal(unidirectional: false, out ulong streamId));
        Assert.AreEqual(3, flow.Queue(streamId, [1, 2, 3], out _));
        Assert.AreEqual(1, flow.TakeReady().Count);
        flow.NoteLocalSendClosed(streamId);
        Assert.IsTrue(flow.AcceptStream(streamId, 0, [7], out _, fin: true));
        byte[] reply = new byte[1];
        Assert.AreEqual(1, flow.CopyDelivered(streamId, 0, reply));
        flow.TryExtendReadWindow(streamId, 1, out _, out _);
        Assert.AreEqual(0, flow.LiveStreamCount, "the stream retired");

        // A MAX_STREAM_DATA that races the retirement names a locally initiated stream this endpoint already retired.
        // RFC 9000 section 19.10: the credit is dropped, not a STREAM_STATE_ERROR, and the stream is not reopened.
        Assert.IsTrue(flow.RaiseSend(null, streamId, 1 << 20), "MAX_STREAM_DATA for a retired local stream must be dropped");
        Assert.AreEqual(0, flow.LiveStreamCount, "the dropped credit did not reopen the stream");

        // A local id this endpoint never allocated is still a peer error.
        Assert.IsFalse(flow.RaiseSend(null, streamId + 4, 1 << 20), "a never-created local stream id is still STREAM_STATE_ERROR");
    }

    [TestMethod]
    public void ASendOnlyStreamRetiresOnlyAfterItsFin()
    {
        var flow = new QuicFlow();
        flow.SetLocal(Parameters(1 << 20, 1 << 20, 1 << 20, 1 << 20, 16, 16), client: true);
        flow.SetPeer(Parameters(1 << 20, 1 << 20, 1 << 20, 1 << 20, 16, 16));

        Assert.IsTrue(flow.TryAllocateLocal(unidirectional: true, out ulong streamId));
        Assert.AreEqual(2, flow.Queue(streamId, [4, 5], out _));
        Assert.AreEqual(1, flow.TakeReady().Count);

        // The bytes are credited and framed, but the FIN has not gone out, so the stream is still live: a retransmission of
        // this stream's frame has to find it.
        Assert.AreEqual(1, flow.LiveStreamCount);
        Assert.AreEqual(0, flow.SendingStreamCount);

        flow.NoteLocalSendClosed(streamId);
        Assert.AreEqual(0, flow.LiveStreamCount);
    }

    [TestMethod]
    public void AFastClaimedLocalStreamIsNotAnInboundStreamLimitError()
    {
        var flow = new QuicFlow();
        // Inbound credit is one bidirectional stream. The peer allows far more outbound streams.
        flow.SetLocal(Parameters(1 << 20, 1 << 20, 1 << 20, 1 << 20, 1, 1), client: true);
        flow.SetPeer(Parameters(1 << 20, 1 << 20, 1 << 20, 1 << 20, 256, 16));
        flow.CatchUpLocalBidirectional(32);

        // Client bidirectional id 64 is sequence 16. The fast path claimed it; the first write has not
        // opened a flow entry. A response on it is not a new stream the peer opened.
        Assert.IsTrue(flow.AcceptStream(64, 0, [1, 2, 3, 4], out ulong error));
        Assert.AreEqual(0UL, error);
        Assert.IsTrue(flow.NoteReset(68, 0, 0, out error));
        Assert.AreEqual(0UL, error);
        Assert.IsTrue(flow.NoteStopSending(72, out error));
        Assert.AreEqual(0UL, error);

        // Server bidirectional id 69 is sequence 17, past the inbound credit of one.
        Assert.IsFalse(flow.AcceptStream(69, 0, [1], out error));
        Assert.AreEqual(QuicFlow.StreamLimitError, error);
        Assert.IsFalse(flow.NoteReset(73, 0, 0, out error));
        Assert.AreEqual(QuicFlow.StreamLimitError, error);
        Assert.IsFalse(flow.NoteStopSending(77, out error));
        Assert.AreEqual(QuicFlow.StreamLimitError, error);
    }

    [TestMethod]
    public void RetiredFinalSizesStayBoundedAcrossTenThousandStreams()
    {
        var flow = new QuicFlow();
        flow.SetLocal(Parameters(1 << 20, 1 << 20, 1 << 20, 1 << 20, 16, 16), client: true);
        flow.SetPeer(Parameters(1 << 20, 1 << 20, 1 << 20, 1 << 20, 20000, 16));

        const int requests = 10000;
        ulong last = 0;
        for (var i = 0; i < requests; i++)
        {
            Assert.IsTrue(flow.TryAllocateLocal(unidirectional: false, out last), "allocation {0}", i);
            RetireClean(flow, last);
        }

        Assert.IsTrue(flow.LiveStreamCount <= 2, "live {0}", flow.LiveStreamCount);
        Assert.IsTrue(flow.RetiredStreamsRecorded > 0);
        Assert.IsTrue(flow.RetiredStreamsRecorded <= 4, "retired records {0}", flow.RetiredStreamsRecorded);

        var live = flow.LiveStreamCount;
        Assert.IsTrue(flow.AcceptStream(0, 0, [9], out var ignored, fin: true), "watermark duplicate error 0x{0:x}", ignored);
        Assert.AreEqual(live, flow.LiveStreamCount, "a frame below the watermark reopened a stream");

        Assert.IsFalse(flow.AcceptStream(last, 1, [7, 7], out var error, fin: true));
        Assert.AreEqual(QuicFlow.FinalSizeError, error);

        flow.PeekDelivery(0, out var available, out var fin, out var reset);
        Assert.AreEqual(0, available);
        Assert.IsTrue(fin);
        Assert.IsFalse(reset);
        Assert.AreEqual(0, flow.TakeNewDelivery(0, new byte[4], out fin, out reset));
        Assert.IsTrue(fin);
        Assert.IsTrue(flow.IsStreamReadClosed(0, 0));
    }

    [TestMethod]
    public void AResetTailIsKeptAndGapsPastTheCapAreDropped()
    {
        var flow = new QuicFlow();
        flow.SetLocal(Parameters(1 << 20, 1 << 20, 1 << 20, 1 << 20, 16, 16), client: true);
        flow.SetPeer(Parameters(1 << 22, 1 << 20, 1 << 20, 1 << 20, 20000, 16));

        Assert.IsTrue(flow.TryAllocateLocal(unidirectional: false, out var resetId));
        flow.NoteLocalSendClosed(resetId);
        Assert.IsTrue(flow.NoteReset(resetId, 0, 7, out _));
        Assert.IsTrue(flow.TryAllocateLocal(unidirectional: false, out var next));
        RetireClean(flow, next);
        flow.PeekDelivery(resetId, out _, out var fin, out var reset);
        Assert.IsTrue(fin);
        Assert.IsTrue(reset);

        // Stream 0 stays open, so every later retirement is a gap and the cap has to drop the oldest.
        Assert.IsTrue(flow.TryAllocateLocal(unidirectional: false, out var held));
        for (var i = 0; i < QuicFlow.RetiredLimit + 2; i++)
        {
            Assert.IsTrue(flow.TryAllocateLocal(unidirectional: false, out var gap), "gap {0}", i);
            RetireClean(flow, gap);
        }

        Assert.IsTrue(flow.RetiredStreamsRecorded <= QuicFlow.RetiredLimit + 2, "records {0}", flow.RetiredStreamsRecorded);
        Assert.IsTrue(flow.LiveStreamCount >= 1, "the held stream is still live");
        _ = held;
    }

    [TestMethod]
    public void OutOfOrderRetirementKeepsTheGapAndStillChecksFinalSize()
    {
        var flow = new QuicFlow();
        flow.SetLocal(Parameters(1 << 20, 1 << 20, 1 << 20, 1 << 20, 16, 16), client: true);
        flow.SetPeer(Parameters(1 << 20, 1 << 20, 1 << 20, 1 << 20, 16, 16));

        Assert.IsTrue(flow.TryAllocateLocal(unidirectional: false, out var first));
        Assert.IsTrue(flow.TryAllocateLocal(unidirectional: false, out var middle));
        Assert.IsTrue(flow.TryAllocateLocal(unidirectional: false, out var gap));
        Assert.AreEqual(0UL, first);
        Assert.AreEqual(4UL, middle);
        Assert.AreEqual(8UL, gap);

        RetireClean(flow, gap);
        Assert.IsTrue(flow.RetiredStreamsRecorded >= 1);
        Assert.IsFalse(flow.AcceptStream(gap, 1, [7, 7], out var error, fin: true));
        Assert.AreEqual(QuicFlow.FinalSizeError, error);

        RetireClean(flow, first);
        RetireClean(flow, middle);
        Assert.IsTrue(flow.RetiredStreamsRecorded <= 2, "records after the gap closed {0}", flow.RetiredStreamsRecorded);
        Assert.AreEqual(0, flow.LiveStreamCount);
    }

    [TestMethod]
    public void AnActiveStreamStillRejectsAFinalSizeChange()
    {
        var flow = new QuicFlow();
        flow.SetLocal(Parameters(1 << 20, 1 << 20, 1 << 20, 1 << 20, 16, 16), client: true);
        flow.SetPeer(Parameters(1 << 20, 1 << 20, 1 << 20, 1 << 20, 16, 16));
        Assert.IsTrue(flow.TryAllocateLocal(unidirectional: false, out var streamId));
        Assert.AreEqual(1, flow.Queue(streamId, [1], out _));
        Assert.AreEqual(1, flow.TakeReady().Count);
        Assert.IsTrue(flow.AcceptStream(streamId, 0, [7], out _, fin: true));
        Assert.IsTrue(flow.LiveStreamCount >= 1, "the send side is still open");
        Assert.IsFalse(flow.AcceptStream(streamId, 1, [8, 9], out var error, fin: true));
        Assert.AreEqual(QuicFlow.FinalSizeError, error);
        Assert.IsTrue(flow.LiveStreamCount >= 1);
    }

    [TestMethod]
    public void AResetAfterTheFinAndAllBytesDoesNotDiscardTheData()
    {
        var flow = new QuicFlow();
        flow.SetLocal(Parameters(1 << 20, 1 << 20, 1 << 20, 1 << 20, 16, 16), client: true);
        flow.SetPeer(Parameters(1 << 20, 1 << 20, 1 << 20, 1 << 20, 16, 16));

        Assert.IsTrue(flow.TryAllocateLocal(unidirectional: false, out ulong streamId));
        Assert.AreEqual(1, flow.Queue(streamId, [1], out _));
        Assert.AreEqual(1, flow.TakeReady().Count);
        flow.NoteLocalSendClosed(streamId);
        Assert.IsTrue(flow.AcceptStream(streamId, 0, [1, 2, 3, 4, 5], out ulong error, fin: true));
        Assert.IsTrue(flow.NoteReset(streamId, 5, 42, out error));
        Assert.AreEqual(0UL, error);
        Assert.AreEqual(1, flow.LiveStreamCount, "the stream is still live until its bytes are read");

        byte[] delivered = new byte[5];
        Assert.AreEqual(5, flow.TakeNewDelivery(streamId, delivered, out bool fin, out bool reset));
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4, 5 }, delivered);
        Assert.IsTrue(fin);
        Assert.IsFalse(reset);
        Assert.IsFalse(flow.TryGetPeerReset(streamId, 0, out _));
        flow.TryExtendReadWindow(streamId, 5, out _, out _);
        Assert.AreEqual(0, flow.LiveStreamCount);
        Assert.AreEqual(1, flow.RetiredStreamsRecorded);
        Assert.AreEqual(0, flow.TakeNewDelivery(streamId, new byte[1], out fin, out reset));
        Assert.IsTrue(fin);
        Assert.IsFalse(reset);
    }

    [TestMethod]
    public void AResetWithoutAFinStillReportsReset()
    {
        var flow = new QuicFlow();
        flow.SetLocal(Parameters(1 << 20, 1 << 20, 1 << 20, 1 << 20, 16, 16), client: true);
        flow.SetPeer(Parameters(1 << 20, 1 << 20, 1 << 20, 1 << 20, 16, 16));

        Assert.IsTrue(flow.TryAllocateLocal(unidirectional: false, out ulong streamId));
        Assert.AreEqual(1, flow.Queue(streamId, [1], out _));
        Assert.AreEqual(1, flow.TakeReady().Count);
        flow.NoteLocalSendClosed(streamId);
        Assert.IsTrue(flow.AcceptStream(streamId, 0, [1, 2, 3, 4, 5], out ulong error));
        Assert.IsTrue(flow.NoteReset(streamId, 5, 42, out error));
        Assert.AreEqual(0UL, error);
        Assert.AreEqual(1, flow.ResetsDelivered);
        Assert.IsTrue(flow.TryGetPeerReset(streamId, 0, out long applicationError));
        Assert.AreEqual(42L, applicationError);
    }

    [TestMethod]
    public void AResetWithAGapBeforeTheFinStillReportsReset()
    {
        var flow = new QuicFlow();
        flow.SetLocal(Parameters(1 << 20, 1 << 20, 1 << 20, 1 << 20, 16, 16), client: true);
        flow.SetPeer(Parameters(1 << 20, 1 << 20, 1 << 20, 1 << 20, 16, 16));

        Assert.IsTrue(flow.TryAllocateLocal(unidirectional: false, out ulong streamId));
        Assert.AreEqual(1, flow.Queue(streamId, [1], out _));
        Assert.AreEqual(1, flow.TakeReady().Count);
        flow.NoteLocalSendClosed(streamId);
        Assert.IsTrue(flow.AcceptStream(streamId, 0, [1, 2], out ulong error));
        Assert.IsTrue(flow.AcceptStream(streamId, 3, [4, 5], out error, fin: true));
        Assert.IsTrue(flow.NoteReset(streamId, 5, 42, out error));
        Assert.AreEqual(0UL, error);
        Assert.AreEqual(1, flow.ResetsDelivered);
        Assert.IsTrue(flow.TryGetPeerReset(streamId, 0, out long applicationError));
        Assert.AreEqual(42L, applicationError);
    }

    [TestMethod]
    public void AResetWithADifferentFinalSizeAfterTheFinIsAFinalSizeError()
    {
        var flow = new QuicFlow();
        flow.SetLocal(Parameters(1 << 20, 1 << 20, 1 << 20, 1 << 20, 16, 16), client: true);
        flow.SetPeer(Parameters(1 << 20, 1 << 20, 1 << 20, 1 << 20, 16, 16));

        Assert.IsTrue(flow.TryAllocateLocal(unidirectional: false, out ulong streamId));
        Assert.AreEqual(1, flow.Queue(streamId, [1], out _));
        Assert.AreEqual(1, flow.TakeReady().Count);
        flow.NoteLocalSendClosed(streamId);
        Assert.IsTrue(flow.AcceptStream(streamId, 0, [1, 2, 3, 4, 5], out ulong error, fin: true));
        Assert.IsFalse(flow.NoteReset(streamId, 6, 0, out error));
        Assert.AreEqual(QuicFlow.FinalSizeError, error);
        Assert.AreEqual(0, flow.ResetsDelivered);
    }

    private static void RetireClean(QuicFlow flow, ulong streamId)
    {
        Assert.AreEqual(1, flow.Queue(streamId, [1], out _));
        Assert.AreEqual(1, flow.TakeReady().Count);
        flow.NoteLocalSendClosed(streamId);
        Assert.IsTrue(flow.AcceptStream(streamId, 0, [9], out _, fin: true));
        var reply = new byte[1];
        Assert.AreEqual(1, flow.CopyDelivered(streamId, 0, reply));
        flow.TryExtendReadWindow(streamId, 1, out _, out _);
    }

    private static QuicTransportParameters Parameters(ulong maxData, ulong bidiLocal, ulong bidiRemote, ulong uni, ulong maxBidi, ulong maxUni)
    {
        return new QuicTransportParameters
        {
            InitialMaxData = maxData,
            InitialMaxStreamDataBidiLocal = bidiLocal,
            InitialMaxStreamDataBidiRemote = bidiRemote,
            InitialMaxStreamDataUni = uni,
            InitialMaxStreamsBidi = maxBidi,
            InitialMaxStreamsUni = maxUni,
        };
    }

    [TestMethod]
    public void ADrainedPieceIsRetainedAndReusedByTheNextGap()
    {
        var sink = new CaptureSink();
        var reassembly = new QuicReassembly(64);

        // A gap at offset 0: the piece at offset 1 is held, then offset 0 fills the gap and drains it.
        Assert.IsTrue(reassembly.Push(1, [2, 3, 4], 99, sink, out _));
        Assert.AreEqual(0, reassembly.RetainedPieceCount, "a held piece is not retained while in use");
        Assert.IsTrue(reassembly.Push(0, [1], 99, sink, out _));
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4 }, sink.Written);
        Assert.AreEqual(1, reassembly.RetainedPieceCount, "the drained piece is kept for reuse");
        Assert.IsTrue(reassembly.RetainedBytes > 0);

        // A second gap reuses the retained buffer instead of renting a new one.
        int retainedBefore = reassembly.RetainedPieceCount;
        Assert.IsTrue(reassembly.Push(6, [7, 8], 99, sink, out _));
        Assert.AreEqual(retainedBefore - 1, reassembly.RetainedPieceCount, "the gap took the retained buffer");
        Assert.IsTrue(reassembly.Push(4, [5, 6], 99, sink, out _));
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, sink.Written);
        Assert.AreEqual(retainedBefore, reassembly.RetainedPieceCount, "the buffer came back after the drain");
    }

    [TestMethod]
    public void DiscardReturnsEveryRetainedBuffer()
    {
        var sink = new CaptureSink();
        var reassembly = new QuicReassembly(64);
        Assert.IsTrue(reassembly.Push(1, [2, 3], 99, sink, out _));
        Assert.IsTrue(reassembly.Push(0, [1], 99, sink, out _));
        Assert.IsTrue(reassembly.RetainedPieceCount > 0);

        reassembly.Discard();
        Assert.AreEqual(0, reassembly.RetainedPieceCount);
        Assert.AreEqual(0, reassembly.RetainedBytes);
    }

    [TestMethod]
    public void HasReadyFollowsTheSingleSenderAndTheFinishFlag()
    {
        var flow = new QuicFlow();
        flow.SetLocal(Parameters(100, 100, 100, 100, 4, 4), client: true);
        flow.SetPeer(Parameters(100, 100, 100, 100, 4, 4));

        Assert.IsFalse(flow.HasReady());
        Assert.AreEqual(4, flow.Queue(0, [1, 2, 3, 4], out _, finish: true));
        Assert.IsTrue(flow.HasReady());
        List<Outgoing> ready = flow.TakeReady();
        Assert.AreEqual(1, ready.Count);
        Assert.IsTrue(ready[0].FinishPending);
        Assert.IsFalse(flow.HasReady());

        Assert.AreEqual(2, flow.Queue(4, [5, 6], out _));
        Assert.AreEqual(2, flow.Queue(8, [7, 8], out _));
        Assert.IsTrue(flow.HasReady());
        ready = flow.TakeReady();
        Assert.AreEqual(2, ready.Count);
        Assert.IsFalse(ready[0].FinishPending);
        Assert.IsFalse(ready[1].FinishPending);
        Assert.IsFalse(flow.HasReady());
    }

    [TestMethod]
    public void AnOversizedPieceIsNotRetained()
    {
        var sink = new CaptureSink();
        var reassembly = new QuicReassembly(200_000);
        byte[] large = new byte[100_000];
        Array.Fill(large, (byte)7);

        // Offset 1 holds the oversized piece; offset 0 fills the gap and drains it.
        Assert.IsTrue(reassembly.Push(1, large, 99, sink, out _));
        Assert.IsTrue(reassembly.Push(0, [1], 99, sink, out _));
        Assert.AreEqual(0, reassembly.RetainedPieceCount, "a piece above 64 KiB goes back to the shared pool");
        Assert.AreEqual(0, reassembly.RetainedBytes);
        Assert.AreEqual(100_001, sink.Written.Length);
        Assert.AreEqual((byte)1, sink.Written[0]);
        Assert.AreEqual((byte)7, sink.Written[1]);
        Assert.AreEqual((byte)7, sink.Written[100_000]);
    }

    private sealed class CaptureSink : IReceiveSink
    {
        private byte[] _written = new byte[256];

        public long End { get; private set; }

        internal byte[] Written => _written.AsSpan(0, (int)End).ToArray();

        public void Write(long offset, ReadOnlySpan<byte> data)
        {
            int need = (int)offset + data.Length;
            if (need > _written.Length)
            {
                Array.Resize(ref _written, Math.Max(need, _written.Length * 2));
            }

            data.CopyTo(_written.AsSpan((int)offset));
            End = need;
        }
    }
}
