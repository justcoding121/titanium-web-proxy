using System;
using System.Buffers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicCommit9QTests
{
    [TestMethod]
    public void FlightCapAndReceiveWindowCoverABurstOf64KiBStreams()
    {
        Assert.AreEqual(256 * 1024, QuicFlow.ApplicationFlightCap);
        Assert.AreEqual(16UL << 20, QuicFlow.ReceiveWindowBytes);
        Assert.AreEqual(8UL << 20, QuicFlow.StreamReceiveWindowBytes);
        Assert.IsTrue(QuicFlow.ApplicationFlightCap < 4 * 1024 * 1024);
        Assert.IsTrue(QuicFlow.StreamReceiveWindowBytes >= 4UL << 20);
        Assert.IsTrue(QuicFlow.ReceiveWindowBytes >= QuicFlow.StreamReceiveWindowBytes);
        Assert.IsTrue(QuicFlow.ReceiveCreditRefreshAt <= QuicFlow.ReceiveWindowHalfBytes);
        Assert.IsTrue(QuicFlow.StreamReceiveCreditRefreshAt <= (long)(QuicFlow.StreamReceiveWindowBytes / 2));

        byte[] encoded = QuicConnectionSession.Parameters(client: false, new byte[8]);
        Assert.IsTrue(QuicTransportParametersCodec.TryRead(encoded, fromServer: true, retryReceived: false, out QuicTransportParameters read, out _));
        Assert.AreEqual(QuicFlow.ReceiveWindowBytes, read.InitialMaxData);
        Assert.AreEqual(QuicFlow.StreamReceiveWindowBytes, read.InitialMaxStreamDataBidiLocal);
        Assert.AreEqual(QuicFlow.StreamReceiveWindowBytes, read.InitialMaxStreamDataBidiRemote);
        Assert.AreEqual(QuicFlow.StreamReceiveWindowBytes, read.InitialMaxStreamDataUni);
        Assert.IsFalse(ManagedQuicListener.DeferStandaloneAckFlush(streamsWaiting: true, awaitingAck: 1, flowCreditPending: true));
        Assert.IsTrue(ManagedQuicListener.DeferStandaloneAckFlush(streamsWaiting: true, awaitingAck: 1, flowCreditPending: false));
        Assert.IsFalse(ManagedQuicListener.DeferStandaloneAckFlush(streamsWaiting: true, awaitingAck: 1, uploadFlowActive: true));
        Assert.IsFalse(ManagedQuicListener.DeferStandaloneAckFlush(streamsWaiting: true, awaitingAck: 1, sendRoomOpened: true));

        using var core = new QuicConnectionCore();
        Assert.IsFalse(core.TakeUploadFlowActive());
        Assert.IsFalse(core.TakeSendRoomOpened());
        Assert.IsFalse(core.TakeFlowCreditPending());
        byte[] rented = ArrayPool<byte>.Shared.Rent(32);
        Assert.AreEqual(0, core.SendStreamOwned(0, rented, 32));
    }

    [TestMethod]
    public void OwnedQueueCopiesOutsideTheLockAndCreditRefreshesBeforeHalfTheWindow()
    {
        var flow = new QuicFlow();
        flow.SetLocal(Wide(), client: true);
        flow.SetPeer(Wide());
        Assert.IsTrue(flow.TryAllocateLocal(unidirectional: false, out ulong id));

        byte[] rented = ArrayPool<byte>.Shared.Rent(5000);
        for (int i = 0; i < 5000; i++)
            rented[i] = (byte)(i * 3);
        Assert.AreEqual(5000, flow.QueueOwned(id, rented, 5000, out bool blocked));
        Assert.IsFalse(blocked);
        var ready = flow.TakeReady();
        Assert.AreEqual(1, ready.Count);
        CollectionAssert.AreEqual(rented.AsSpan(0, 5000).ToArray(), ready[0].ToArray());

        byte[] rejected = ArrayPool<byte>.Shared.Rent(8);
        Assert.AreEqual(0, flow.QueueOwned(id, rejected, 0, out bool missing));
        Assert.IsTrue(missing);

        Assert.AreEqual(0, flow.QueueOwned(id, null!, 4, out bool nullBlocked));
        Assert.IsTrue(nullBlocked);
        flow.NoteLocalSendClosed(id);
        byte[] closedSend = ArrayPool<byte>.Shared.Rent(8);
        Assert.AreEqual(0, flow.QueueOwned(id, closedSend, 4, out bool closedBlocked));
        Assert.IsFalse(closedBlocked);

        var quiet = new QuicFlow();
        quiet.SetLocal(Wide(), client: false);
        quiet.SetPeer(Wide());
        Assert.IsTrue(quiet.TryAllocateRemote(unidirectional: false, out ulong quietId));
        quiet.FastForwardReceiveForTest(quietId, 63, QuicFlow.ReceiveWindowBytes);
        Assert.IsFalse(quiet.TryExtendReadWindow(quietId, 64, out _, out _));

        var credit = new QuicFlow();
        credit.SetLocal(Wide(), client: false);
        credit.SetPeer(Wide());
        Assert.IsTrue(credit.TryAllocateRemote(unidirectional: false, out ulong remote));
        long consumed = (long)(QuicFlow.ReceiveWindowBytes / 2) + 1;
        ulong ahead = QuicFlow.ReceiveWindowBytes - (ulong)(consumed - 1);
        credit.FastForwardReceiveForTest(remote, consumed - 1, ahead);
        Assert.IsTrue(credit.TryExtendReadWindow(remote, consumed, out ulong streamLimit, out ulong connectionLimit));
        Assert.IsTrue(streamLimit >= (ulong)consumed + QuicFlow.StreamReceiveWindowBytes - 1);
        Assert.IsTrue(connectionLimit > (ulong)consumed);
    }

    [TestMethod]
    public void AnAdoptedPayloadAfterAPartialSlabKeepsTheStreamBytes()
    {
        var flow = new QuicFlow();
        flow.SetLocal(Wide(), client: true);
        flow.SetPeer(Wide());
        Assert.IsTrue(flow.TryAllocateLocal(unidirectional: false, out ulong id));

        byte[] head = new byte[100];
        for (int i = 0; i < head.Length; i++)
            head[i] = (byte)(i + 1);
        Assert.AreEqual(head.Length, flow.Queue(id, head, out bool headBlocked));
        Assert.IsFalse(headBlocked);

        const int bodyLength = 5000;
        byte[] rented = ArrayPool<byte>.Shared.Rent(bodyLength);
        for (int i = 0; i < bodyLength; i++)
            rented[i] = (byte)(i * 7 + 3);
        if (rented.Length > bodyLength)
            rented.AsSpan(bodyLength).Fill(0xEE);
        Assert.AreEqual(bodyLength, flow.QueueOwned(id, rented, bodyLength, out bool bodyBlocked));
        Assert.IsFalse(bodyBlocked);

        var ready = flow.TakeReady();
        Assert.AreEqual(1, ready.Count);
        Assert.AreEqual(head.Length + bodyLength, ready[0].Length);
        byte[] got = ReadLikePacker(ready[0]);
        var expected = new byte[head.Length + bodyLength];
        head.CopyTo(expected, 0);
        for (int i = 0; i < bodyLength; i++)
            expected[head.Length + i] = (byte)(i * 7 + 3);
        CollectionAssert.AreEqual(expected, got);
    }

    private static byte[] ReadLikePacker(Outgoing outgoing)
    {
        var got = new byte[outgoing.Length];
        long at = outgoing.Offset;
        long end = at + outgoing.Length;
        int written = 0;
        while (at < end)
        {
            int chunk = (int)Math.Min(end - at, outgoing.UntilBlockEnd(at));
            Assert.IsTrue(chunk > 0);
            outgoing.Slice(at, chunk).CopyTo(got.AsSpan(written, chunk));
            written += chunk;
            at += chunk;
        }

        return got;
    }

    [TestMethod]
    public void EightConcurrent64KiBStreamsStayInsideTheSocketBuffer()
    {
        Assert.IsTrue(QuicFlow.ApplicationFlightCap <= 4 * 1024 * 1024);
        Assert.IsTrue((long)QuicFlow.ReceiveWindowBytes <= 16L * 1024 * 1024);
        Assert.IsTrue((long)QuicFlow.StreamReceiveWindowBytes <= (long)QuicFlow.ReceiveWindowBytes);
        var flow = new QuicFlow();
        flow.SetLocal(Wide(), client: true);
        flow.SetPeer(Wide());
        var payload = new byte[64 * 1024];
        for (var i = 0; i < 8; i++)
        {
            Assert.IsTrue(flow.TryAllocateLocal(unidirectional: false, out ulong id));
            var rented = ArrayPool<byte>.Shared.Rent(payload.Length);
            payload.AsSpan().CopyTo(rented);
            Assert.AreEqual(payload.Length, flow.QueueOwned(id, rented, payload.Length, out bool blocked));
            Assert.IsFalse(blocked);
        }

        var ready = flow.TakeReady();
        Assert.AreEqual(8, ready.Count);
        var bytes = 0;
        for (var i = 0; i < ready.Count; i++)
            bytes += ready[i].Length;
        Assert.AreEqual(8 * 64 * 1024, bytes);
    }

    private static QuicTransportParameters Wide() => new()
    {
        InitialMaxData = QuicFlow.ReceiveWindowBytes,
        InitialMaxStreamDataBidiLocal = QuicFlow.StreamReceiveWindowBytes,
        InitialMaxStreamDataBidiRemote = QuicFlow.StreamReceiveWindowBytes,
        InitialMaxStreamDataUni = QuicFlow.StreamReceiveWindowBytes,
        InitialMaxStreamsBidi = 16,
        InitialMaxStreamsUni = 16,
    };
}
