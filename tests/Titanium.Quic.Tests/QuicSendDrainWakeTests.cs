using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

/// <summary>
/// The send-drain gate bounds a stream's reader, never its write. Stated at the level the predicate lives, so no handshake and no
/// network is involved and each assertion is one the old predicate could not satisfy.
/// </summary>
/// <remarks>
/// The previous attempt parked <c>WriteAsync</c> on <c>Send.Pending</c>, which is <c>_end - _credited</c> and so falls only when a
/// <c>MAX_DATA</c> arrives. An acknowledgement frees congestion window but cannot move that number, so a writer parked below 64 KiB
/// was unreleasable by the acknowledgement it was waiting for. Its last write carries <c>FIN</c>, so the stream never finished, the
/// shared origin socket it held was force-closed under its siblings, and the interleaving produced the 0.803% of 503s.
/// </remarks>
[TestClass]
[DoNotParallelize]
public sealed class QuicSendDrainWakeTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private const int Chunk = 64 * 1024;

    private const int Queued = 4 * 1024 * 1024;

    /// <summary>
    /// Two streams queue four mebibytes each with no <c>MAX_DATA</c> at all, so no byte is ever credited. Every park must still be
    /// released, which the old predicate never manages: <c>Pending</c> stays at the whole queue for both streams forever.
    /// </summary>
    [TestMethod]
    public void TwoStreamsQueueFourMebibytesEachWithNoPeerCreditAndEveryParkIsReleased()
    {
        QuicFlow flow = NewFlow();
        var body = new byte[Chunk];
        int parks = 0;

        for (int i = 0; i < Queued / Chunk; i++)
        {
            Queue(flow, 0, body);
            Queue(flow, 4, body);

            if (flow.TryParkSendDrain(0, Now, out _))
            {
                parks++;
            }

            if (flow.TryParkSendDrain(4, Now, out _))
            {
                parks++;
            }

            // A pass with no room frames nothing, so it must not release a park. This is the anti-spin assertion.
            Assert.AreEqual(0, Release(flow, Now, out _), "a pass without room released a park");
        }

        Assert.IsTrue(parks >= 2, "neither stream ever reached the mark, so nothing was exercised");
        Assert.AreEqual(2 * (long)Queued, flow.SendDrainLevel(0) + flow.SendDrainLevel(4),
            "no byte was framed, which is exactly where the old predicate was stuck");

        // One probe timeout after the parks, every one is released. This is the backstop that makes a missed wake a latency blip
        // rather than the hang the old attempt shipped.
        int released = Release(flow, Now + TimeSpan.FromSeconds(2), out List<SendDrainWait> waits);
        Assert.AreEqual(parks, released, "a park outlived its probe timeout");
        Assert.IsFalse(flow.HasParkedSendDrains, "a park is still registered");
        Assert.IsTrue(waits.TrueForAll(static wait => wait.IsArmed), "a released wait was not armed");
    }

    /// <summary>
    /// The wake the old attempt lacked. A pass that frames bytes past the park releases the reader with no peer credit, so an
    /// acknowledgement freeing window is enough. <c>Pending</c> is untouched by that pass, which is the whole point.
    /// </summary>
    [TestMethod]
    public void APassThatFramesBytesReleasesTheParkWherePendingCannotMove()
    {
        QuicFlow flow = NewFlow();
        var body = new byte[Chunk];
        for (int i = 0; i < 8; i++)
        {
            Queue(flow, 0, body);
        }

        Assert.IsTrue(flow.TryParkSendDrain(0, Now, out _), "the stream did not park at the mark");
        long pendingAtPark = flow.StreamPendingForTest(0);
        Assert.AreEqual(8L * Chunk, pendingAtPark, "the queue is not fully uncredited");

        // One stream-limit raise gives room for two chunks. The connection window stays at zero, so this is the acknowledgement
        // side of the gate and no MAX_DATA at all.
        flow.RaiseSend(null, 0, 2UL * Chunk);
        Assert.IsTrue(flow.TakeReady().Count > 0, "the pass framed nothing");

        int released = Release(flow, Now, out List<SendDrainWait> waits);
        Assert.AreEqual(1, released, "the park was not released by the pass that framed its bytes");
        waits[0].Succeed();
        Assert.IsFalse(flow.HasSendDrain(0), "the park is still registered");
        Assert.IsTrue(flow.StreamPendingForTest(0) > 0, "the old predicate would still be parked here, and that is the proof");
    }

    /// <summary>
    /// The condition is progress, never the arrival of room. A pass with no room frames nothing and must leave the park alone, or the
    /// gate would release on every pass and the bound would be a spin between reader and packer.
    /// </summary>
    [TestMethod]
    public void APassWithNoRoomLeavesTheParkAlone()
    {
        QuicFlow flow = NewFlow();
        var body = new byte[Chunk];
        for (int i = 0; i < 8; i++)
        {
            Queue(flow, 0, body);
        }

        Assert.IsTrue(flow.TryParkSendDrain(0, Now, out _), "the stream did not park at the mark");
        flow.TakeReady();

        Assert.AreEqual(0, Release(flow, Now, out _), "a pass that framed nothing released the park");
        Assert.IsTrue(flow.HasSendDrain(0), "the park was dropped without being served");
    }

    /// <summary>
    /// The mark is one stream's. A sibling under it is framed by the same pass and is never held back by the first stream's park.
    /// </summary>
    [TestMethod]
    public void AParkedStreamDoesNotHoldASiblingBack()
    {
        QuicFlow flow = NewFlow();
        var body = new byte[Chunk];
        for (int i = 0; i < 8; i++)
        {
            Queue(flow, 0, body);
        }

        Assert.IsTrue(flow.TryParkSendDrain(0, Now, out _), "the stream did not park at the mark");
        Queue(flow, 4, body);

        // Room for the sibling's whole write, and none for the parked stream's queue.
        flow.RaiseSend(null, 4, Chunk);
        IReadOnlyList<Outgoing> ready = flow.TakeReady();
        Assert.AreEqual(1, ready.Count, "one pass framed " + ready.Count + " streams instead of the one with room");
        Assert.AreEqual(4UL, ready[0].StreamId, "the framed stream is not the sibling");
        Assert.AreEqual(0, flow.SendDrainLevel(4), "the sibling's bytes were not framed");
        Assert.IsTrue(flow.HasSendDrain(0), "the sibling's room released the parked stream");
    }

    /// <summary>
    /// A park released below a queued byte stages no <c>FIN</c>: <c>TryFinishOffset</c> refuses, and the offset it eventually reports
    /// is the full byte count, never a prefix that a later write would grow into a <c>FINAL_SIZE_ERROR</c>.
    /// </summary>
    [TestMethod]
    public void AParkReleasedBelowAQueuedByteStagesNoFin()
    {
        QuicFlow flow = NewFlow();
        var body = new byte[Chunk];
        for (int i = 0; i < 8; i++)
        {
            Queue(flow, 0, body);
        }

        Assert.IsTrue(flow.TryParkSendDrain(0, Now, out _), "the stream did not park at the mark");
        Assert.IsFalse(flow.TryFinishOffset(0, out _), "a FIN was staged with " + flow.StreamPendingForTest(0) + " bytes queued");

        flow.RaiseSend(Queued, 0, Queued);
        flow.TakeReady();

        Assert.AreEqual(0, flow.StreamPendingForTest(0), "the queue was not fully credited");
        Assert.IsTrue(flow.TryFinishOffset(0, out ulong final), "the FIN was still refused with nothing queued");
        Assert.AreEqual((ulong)Queued, final, "the FIN offset is not the full byte count");
    }

    /// <summary>
    /// A reset ends the send side and releases the park in the caller's own turn, so a reader never waits on a stream the peer has
    /// already reset.
    /// </summary>
    [TestMethod]
    public void AResetReleasesTheParkInTheSameTurn()
    {
        QuicFlow flow = NewFlow();
        var body = new byte[Chunk];
        for (int i = 0; i < 8; i++)
        {
            Queue(flow, 0, body);
        }

        Assert.IsTrue(flow.TryParkSendDrain(0, Now, out _), "the stream did not park at the mark");
        flow.FailSendDrain(0, new InvalidOperationException("reset"));

        Assert.IsFalse(flow.HasSendDrain(0), "the reset left the park registered");
    }

    /// <summary>
    /// Abandoning the send side for a peer <c>STOP_SENDING</c> releases the park and drops the queue, so no later pass can frame
    /// bytes the peer refused. The final size it reports is the whole queued count, which is what the reset must advertise.
    /// </summary>
    [TestMethod]
    public void AbandoningTheSendSideReleasesThePark()
    {
        QuicFlow flow = NewFlow();
        var body = new byte[Chunk];
        for (int i = 0; i < 8; i++)
        {
            Queue(flow, 0, body);
        }

        Assert.IsTrue(flow.TryParkSendDrain(0, Now, out _), "the stream did not park at the mark");
        Assert.IsTrue(flow.TryAbandonSend(0, out ulong finalSize), "the send side was not abandoned");
        Assert.AreEqual((ulong)(8 * Chunk), finalSize, "the abandoned final size is not the queued byte count");
        Assert.AreEqual(0, flow.SendDrainLevel(0), "the abandoned queue can still be framed");
        Assert.IsFalse(flow.HasSendDrain(0), "the abandoned stream kept its park");
    }

    /// <summary>
    /// The gate measures bytes no frame has taken, not bytes the peer has not credited. After a pass frames part of the queue the
    /// level falls while <c>Pending</c> does not: that single difference is why the acknowledgement can now wake a bounded reader.
    /// </summary>
    [TestMethod]
    public void TheLevelFallsWherePendingCannot()
    {
        QuicFlow flow = NewFlow();
        var body = new byte[Chunk];
        for (int i = 0; i < 4; i++)
        {
            Queue(flow, 0, body);
        }

        Assert.IsTrue(flow.TryParkSendDrain(0, Now, out _), "the stream did not park at the mark");
        flow.RaiseSend(null, 0, 2UL * Chunk);
        flow.TakeReady();

        Assert.IsTrue(flow.SendDrainLevel(0) < 4 * Chunk, "the level did not fall when bytes were framed");
        Assert.IsTrue(flow.StreamPendingForTest(0) > 0, "the old predicate is still parked, which is the proof");
    }

    private static int Release(QuicFlow flow, DateTimeOffset now, out List<SendDrainWait> released)
    {
        flow.CollectSendDrains(now, TimeSpan.FromSeconds(1));
        released = new List<SendDrainWait>();
        flow.TakeSendDrains(released);
        return released.Count;
    }

    private static void Queue(QuicFlow flow, ulong streamId, byte[] body)
    {
        int before = flow.SendDrainLevel(streamId);
        flow.Queue(streamId, body, out bool blocked);
        Assert.IsTrue(blocked, "the write was not reported as blocked by the peer's window");
        Assert.AreEqual(before + body.Length, flow.SendDrainLevel(streamId), "the write did not queue its bytes");
    }

    private static QuicFlow NewFlow()
    {
        var flow = new QuicFlow();
        flow.SetPeer(new QuicTransportParameters
        {
            InitialMaxData = 0,
            InitialMaxStreamDataBidiLocal = 0,
            InitialMaxStreamDataBidiRemote = 0,
            InitialMaxStreamDataUni = 0,
            InitialMaxStreamsBidi = 8,
            InitialMaxStreamsUni = 8,
        });
        return flow;
    }
}
