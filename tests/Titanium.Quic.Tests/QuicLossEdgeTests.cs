using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicLossEdgeTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static QuicPlaintextSpans Payload => QuicPlaintextSpans.FromCopy([0x01], 1, pooled: false);

    [TestMethod]
    public void ASampleIgnoresTheDelayUntilTheHandshakeIsConfirmed()
    {
        var loss = new QuicLossRecovery(new QuicNewReno());
        loss.OnPacketSent(QuicPacketKind.OneRtt, 0, 1200, Now, Payload);
        loss.OnPacketSent(QuicPacketKind.OneRtt, 1, 0, Now, Payload);
        var one = Range(0);
        Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, 1, TimeSpan.FromSeconds(1), one, 1, Now + TimeSpan.FromMilliseconds(100)));
        Assert.AreEqual(QuicLossRecovery.InitialRtt, loss.SmoothedRtt);
        Assert.AreEqual(1, loss.InFlight);

        Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, 0, TimeSpan.FromSeconds(1), one, 1, Now + TimeSpan.FromMilliseconds(100)));
        Assert.AreEqual(TimeSpan.FromMilliseconds(100), loss.SmoothedRtt);

        var again = new QuicLossRecovery(new QuicNewReno());
        again.HandshakeConfirmed = true;
        again.OnPacketSent(QuicPacketKind.OneRtt, 0, 1200, Now, Payload);
        Assert.IsTrue(again.OnAck(QuicPacketKind.OneRtt, 0, TimeSpan.Zero, one, 1, Now + TimeSpan.FromMilliseconds(50)));
        again.OnPacketSent(QuicPacketKind.OneRtt, 1, 1200, Now + TimeSpan.FromMilliseconds(50), Payload);
        Assert.IsTrue(again.OnAck(QuicPacketKind.OneRtt, 1, TimeSpan.FromMilliseconds(40), one, 1, Now + TimeSpan.FromMilliseconds(250)));
        Assert.AreEqual(TimeSpan.FromTicks(656250), again.SmoothedRtt);
    }

    [TestMethod]
    public void ThePacketThresholdAndAProbeAreExact()
    {
        var controller = new QuicNewReno();
        var loss = new QuicLossRecovery(controller);
        for (ulong number = 0; number < 4; number++)
        {
            loss.OnPacketSent(QuicPacketKind.OneRtt, number, 1200, Now, Payload);
        }

        Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, 3, TimeSpan.Zero, Range(0), 1, Now));
        Assert.AreEqual(1, loss.DeclaredLost);
        Assert.AreEqual(2, loss.InFlight);
        Assert.AreEqual(1, loss.Pending.Count);
        // RFC 9002 A.7: the loss halves the window first, and a packet sent before the recovery started does not grow it.
        Assert.AreEqual(6000L, controller.CongestionWindow);

        var pmtu = new QuicLossRecovery(new QuicNewReno());
        pmtu.OnPacketSent(QuicPacketKind.OneRtt, 0, 1200, Now, QuicPlaintextSpans.FromCopy([9], 1, pooled: false), pmtu: true);
        pmtu.OnPacketSent(QuicPacketKind.OneRtt, 5, 1200, Now, QuicPlaintextSpans.FromCopy([5], 1, pooled: false));
        pmtu.OnPacketSent(QuicPacketKind.OneRtt, 3, 1200, Now, QuicPlaintextSpans.FromCopy([3], 1, pooled: false));
        Assert.AreEqual(2400L, pmtu.BytesInFlight);
        pmtu.OnTimeout(Now);
        Assert.AreEqual(1, pmtu.Pending.Count);
        CollectionAssert.AreEqual(new byte[] { 3 }, pmtu.Pending[0].Payload!.Spans[0].AsSpan().ToArray());

        Assert.IsTrue(pmtu.OnAck(QuicPacketKind.OneRtt, 3, TimeSpan.Zero, Range(0), 1, Now));
        CollectionAssert.AreEqual(new ulong[] { 0 }, pmtu.LostPmtu.ToArray());
        // RFC 9002 section 7.8: 2,400 bytes in flight do not use a window of 12,000, so it must not grow.
        Assert.AreEqual(12000L, pmtu.Controller.CongestionWindow);

        var acked = new QuicLossRecovery(new QuicNewReno());
        acked.OnPacketSent(QuicPacketKind.OneRtt, 4, 1200, Now, QuicPlaintextSpans.FromCopy([4], 1, pooled: false), pmtu: true);
        Assert.AreEqual(0L, acked.BytesInFlight);
        Assert.IsTrue(acked.OnAck(QuicPacketKind.OneRtt, 4, TimeSpan.Zero, Range(0), 1, Now));
        CollectionAssert.AreEqual(new ulong[] { 4 }, acked.AckedPmtu.ToArray());
        Assert.AreEqual(12000L, acked.CongestionWindow);
    }

    [TestMethod]
    public void ASendBatchEndsByArmingTheSameDeadlineAsPerPacketSends()
    {
        DateTimeOffset first = Now;
        DateTimeOffset second = Now + TimeSpan.FromMilliseconds(5);
        var immediate = new QuicLossRecovery(new QuicNewReno());
        immediate.OnPacketSent(QuicPacketKind.OneRtt, 0, 100, first, Payload);
        immediate.OnPacketSent(QuicPacketKind.OneRtt, 1, 100, second, Payload);
        DateTimeOffset? expected = immediate.Timeout;
        Assert.IsNotNull(expected);

        var batched = new QuicLossRecovery(new QuicNewReno());
        batched.BeginSendBatch();
        batched.BeginSendBatch();
        batched.OnPacketSent(QuicPacketKind.OneRtt, 0, 100, first, Payload);
        batched.OnPacketSent(QuicPacketKind.OneRtt, 1, 100, second, Payload);
        Assert.IsNull(batched.Timeout);
        batched.EndSendBatch();
        Assert.IsNull(batched.Timeout);
        batched.EndSendBatch();
        Assert.AreEqual(expected, batched.Timeout);
    }

    [TestMethod]
    public void ASinglePacketOutsideABatchArmsImmediately()
    {
        var loss = new QuicLossRecovery(new QuicNewReno());
        loss.OnPacketSent(QuicPacketKind.OneRtt, 0, 100, Now, Payload);
        Assert.AreEqual(Now + loss.CurrentProbeTimeout(), loss.Timeout);
    }

    [TestMethod]
    public void TheProbeTimeoutDoublesAndStopsAtTheShiftCap()
    {
        var loss = new QuicLossRecovery(new QuicNewReno());
        TimeSpan plain = loss.CurrentProbeTimeout();
        loss.HandshakeConfirmed = true;
        TimeSpan confirmed = loss.CurrentProbeTimeout();
        Assert.AreEqual(QuicLossRecovery.MaxAckDelay, confirmed - plain);
        loss.HandshakeConfirmed = false;

        loss.OnPacketSent(QuicPacketKind.Initial, 0, 1200, Now, Payload);
        Assert.AreEqual(Now + plain, loss.Timeout);
        loss.OnTimeout(Now + plain);
        Assert.AreEqual(1, loss.Pending.Count);
        Assert.AreEqual(Now + plain + TimeSpan.FromTicks(plain.Ticks * 2), loss.Timeout);

        DateTimeOffset clock = Now;
        for (int i = 0; i < 15; i++)
        {
            loss.OnTimeout(clock);
        }

        DateTimeOffset capped = loss.Timeout!.Value;
        loss.OnTimeout(clock);
        Assert.AreEqual(capped, loss.Timeout);

        var idle = new QuicLossRecovery(new QuicNewReno());
        idle.OnTimeout(Now);
        Assert.IsNull(idle.Timeout);
        Assert.AreEqual(0, idle.Pending.Count);
    }

    [TestMethod]
    public void RangesSpacesAndTheSendWindowStayInsideTheBounds()
    {
        var controller = new QuicNewReno();
        var loss = new QuicLossRecovery(controller);
        Assert.IsFalse(loss.OnAck(QuicPacketKind.OneRtt, 0, TimeSpan.Zero, Range(0), 0, Now));
        loss.OnPacketSent(QuicPacketKind.Initial, 0, 100, Now, Payload);
        loss.OnPacketSent(QuicPacketKind.Handshake, 0, 100, Now, Payload);
        loss.OnPacketSent(QuicPacketKind.OneRtt, 0, 100, Now, Payload);
        Assert.AreEqual(3, loss.InFlight);
        Assert.IsTrue(loss.OnAck(QuicPacketKind.Handshake, 0, TimeSpan.Zero, Range(0), 1, Now));
        Assert.AreEqual(2, loss.InFlight);
        loss.DiscardInitial();
        Assert.AreEqual(1, loss.InFlight);
        Assert.AreEqual(100L, loss.BytesInFlight);
        Assert.IsNotNull(loss.Timeout);

        var rejected = new QuicLossRecovery(new QuicNewReno());
        rejected.OnPacketSent(QuicPacketKind.OneRtt, 0, 1200, Now, Payload);
        rejected.OnPacketSent(QuicPacketKind.OneRtt, 2, 1200, Now, Payload);
        Assert.IsFalse(rejected.OnAck(QuicPacketKind.OneRtt, 2, TimeSpan.Zero, Range(1), 1, Now));
        var hole = new QuicAckRange[2];
        hole[0] = new QuicAckRange { Length = 0 };
        hole[1] = new QuicAckRange { Gap = 0, Length = 0 };
        var kept = new QuicLossRecovery(new QuicNewReno());
        kept.OnPacketSent(QuicPacketKind.OneRtt, 0, 1200, Now, Payload);
        kept.OnPacketSent(QuicPacketKind.OneRtt, 1, 1200, Now, Payload);
        kept.OnPacketSent(QuicPacketKind.OneRtt, 2, 1200, Now, Payload);
        Assert.IsTrue(kept.OnAck(QuicPacketKind.OneRtt, 2, TimeSpan.Zero, hole, 2, Now));
        Assert.AreEqual(1, kept.InFlight);

        var wide = new QuicLossRecovery(new QuicNewReno());
        for (ulong number = 0; number <= 64; number++)
        {
            wide.OnPacketSent(QuicPacketKind.OneRtt, number, 1, Now, Payload);
        }

        Assert.IsTrue(wide.OnAck(QuicPacketKind.OneRtt, 64, TimeSpan.Zero, Range(64), 1, Now));
        Assert.AreEqual(0, wide.InFlight);

        controller = new QuicNewReno();
        var paused = new QuicLossRecovery(controller);
        paused.OnPacketSent(QuicPacketKind.OneRtt, 0, 1200, Now, Payload);
        Assert.IsTrue(paused.OnAck(QuicPacketKind.OneRtt, 0, TimeSpan.Zero, Range(0), 1, Now, grow: false));
        Assert.AreEqual(12000L, controller.CongestionWindow);
        Assert.IsTrue(paused.OnAck(QuicPacketKind.OneRtt, 0, TimeSpan.Zero, Range(0), 1, Now));
        Assert.AreEqual(12000L, controller.CongestionWindow);

        var grown = new QuicNewReno();
        var credit = new QuicLossRecovery(grown);
        credit.OnPacketSent(QuicPacketKind.OneRtt, 0, 12000, Now, Payload);
        Assert.IsFalse(credit.Allows(1));
        Assert.IsTrue(credit.Allows(0));
        Assert.IsTrue(credit.OnAck(QuicPacketKind.OneRtt, 0, TimeSpan.Zero, Range(0), 1, Now));
        Assert.AreEqual(24000L, grown.CongestionWindow);
        Assert.IsTrue(credit.Allows(16384, QuicPacketKind.Handshake));
        Assert.IsFalse(credit.Allows(16385, QuicPacketKind.Handshake));
        long room = Math.Min(grown.CongestionWindow, QuicFlow.OneRttFlightCap);
        Assert.IsTrue(credit.Allows(room));
        Assert.IsFalse(credit.Allows(room + 1));

        var wideWindow = new QuicNewReno();
        var capped = new QuicLossRecovery(wideWindow);
        ulong sent = 0;
        foreach (int burst in new[] { 12000, 24000, 48000 })
        {
            capped.OnPacketSent(QuicPacketKind.OneRtt, sent, burst, Now, Payload);
            Assert.IsTrue(capped.OnAck(QuicPacketKind.OneRtt, sent, TimeSpan.Zero, Range(sent), 1, Now));
            sent++;
        }

        Assert.AreEqual(96000L, wideWindow.CongestionWindow);
        int flightCap = QuicFlow.ApplicationFlightCap;
        Assert.AreEqual(256 * 1024, flightCap);
        long governed = Math.Min(wideWindow.CongestionWindow, QuicFlow.OneRttFlightCap);
        Assert.IsTrue(capped.Allows(governed), "bytes in flight stay inside the smaller of the window and the flight cap");
        Assert.IsFalse(capped.Allows(governed + 1));
        foreach (int burst in new[] { 96000, 192000 })
        {
            capped.OnPacketSent(QuicPacketKind.OneRtt, sent, burst, Now, Payload);
            Assert.IsTrue(capped.OnAck(QuicPacketKind.OneRtt, sent, TimeSpan.Zero, Range(sent), 1, Now));
            sent++;
        }

        Assert.IsTrue(wideWindow.CongestionWindow > QuicFlow.OneRttFlightCap);
        Assert.IsTrue(capped.Allows(QuicFlow.OneRttFlightCap));
        Assert.IsFalse(capped.Allows(QuicFlow.OneRttFlightCap + 1), "the cap clamps a congestion window above the flight cap");
        Assert.IsTrue(capped.Allows(QuicFlow.ReassemblyCap, QuicPacketKind.Initial));
        Assert.IsFalse(capped.Allows(QuicFlow.ReassemblyCap + 1, QuicPacketKind.Initial));
    }

    [TestMethod]
    public void ASecondRangeAndAScheduledLossStayInsideTheBounds()
    {
        var unsent = new QuicLossRecovery(new QuicNewReno());
        unsent.OnPacketSent(QuicPacketKind.OneRtt, 0, 100, Now, Payload);
        Assert.IsFalse(unsent.OnAck(QuicPacketKind.OneRtt, 5, TimeSpan.Zero, Range(0), 1, Now));

        var overflow = new QuicLossRecovery(new QuicNewReno());
        overflow.OnPacketSent(QuicPacketKind.OneRtt, 5, 100, Now, Payload);
        var tooFar = new QuicAckRange[2];
        tooFar[0] = new QuicAckRange { Length = 0 };
        tooFar[1] = new QuicAckRange { Gap = 10, Length = 0 };
        Assert.IsFalse(overflow.OnAck(QuicPacketKind.OneRtt, 5, TimeSpan.Zero, tooFar, 2, Now));
        tooFar[1] = new QuicAckRange { Gap = 0, Length = 4 };
        Assert.IsFalse(overflow.OnAck(QuicPacketKind.OneRtt, 5, TimeSpan.Zero, tooFar, 2, Now));
        tooFar[1] = new QuicAckRange { Gap = 0, Length = 0 };
        Assert.IsFalse(overflow.OnAck(QuicPacketKind.OneRtt, 5, TimeSpan.Zero, tooFar, 2, Now));

        var discarded = new QuicLossRecovery(new QuicNewReno());
        discarded.OnPacketSent(QuicPacketKind.Initial, 0, 100, Now, Payload);
        Assert.IsNotNull(discarded.Timeout);
        discarded.DiscardInitial();
        Assert.IsNull(discarded.Timeout);
        Assert.AreEqual(0L, discarded.BytesInFlight);

        var scheduled = new QuicLossRecovery(new QuicNewReno());
        for (ulong number = 0; number < 4; number++)
        {
            scheduled.OnPacketSent(QuicPacketKind.OneRtt, number, 100, Now, Payload);
        }

        Assert.IsTrue(scheduled.OnAck(QuicPacketKind.OneRtt, 3, TimeSpan.Zero, Range(0), 1, Now));
        scheduled.OnTimeout(Now + TimeSpan.FromMilliseconds(1));
        Assert.AreEqual(3, scheduled.DeclaredLost);
        Assert.AreEqual(2, scheduled.Pending.Count);

        var early = new QuicLossRecovery(new QuicNewReno());
        for (ulong number = 0; number < 4; number++)
        {
            early.OnPacketSent(QuicPacketKind.OneRtt, number, 100, Now, Payload);
            early.OnPacketSent(QuicPacketKind.Initial, number, 100, Now + TimeSpan.FromHours(1), Payload);
        }

        Assert.IsTrue(early.OnAck(QuicPacketKind.OneRtt, 3, TimeSpan.Zero, Range(0), 1, Now));
        Assert.IsTrue(early.OnAck(QuicPacketKind.Initial, 3, TimeSpan.Zero, Range(0), 1, Now + TimeSpan.FromHours(1)));
        int before = early.DeclaredLost;
        early.OnTimeout(Now + TimeSpan.FromMilliseconds(1));
        Assert.IsTrue(early.DeclaredLost > before);

        var between = new QuicNewReno();
        var spaced = new QuicLossRecovery(between);
        DateTimeOffset sample = Now + TimeSpan.FromMilliseconds(50);
        spaced.OnPacketSent(QuicPacketKind.OneRtt, 0, 1200, Now, Payload);
        Assert.IsTrue(spaced.OnAck(QuicPacketKind.OneRtt, 0, TimeSpan.Zero, Range(0), 1, sample));
        DateTimeOffset first = sample + TimeSpan.FromMilliseconds(10);
        DateTimeOffset middle = first + TimeSpan.FromSeconds(5);
        DateTimeOffset later = first + TimeSpan.FromSeconds(10);
        spaced.OnPacketSent(QuicPacketKind.OneRtt, 1, 1200, first, Payload);
        spaced.OnPacketSent(QuicPacketKind.OneRtt, 2, 1200, middle, Payload);
        Assert.IsTrue(spaced.OnAck(QuicPacketKind.OneRtt, 2, TimeSpan.Zero, Range(0), 1, middle));
        for (ulong number = 3; number <= 6; number++)
        {
            spaced.OnPacketSent(QuicPacketKind.OneRtt, number, 1200, later, Payload);
        }

        Assert.IsTrue(spaced.OnAck(QuicPacketKind.OneRtt, 6, TimeSpan.Zero, Range(0), 1, later));
        Assert.AreNotEqual(between.MinimumWindow, between.CongestionWindow);

        var grown = new QuicNewReno();
        var wide = new QuicLossRecovery(grown);
        for (ulong number = 0; number <= 69; number++)
        {
            wide.OnPacketSent(QuicPacketKind.OneRtt, number, 1, Now, Payload);
        }

        var ranges = new QuicAckRange[2];
        ranges[0] = new QuicAckRange { Length = 63 };
        ranges[1] = new QuicAckRange { Gap = 0, Length = 4 };
        Assert.IsTrue(wide.OnAck(QuicPacketKind.OneRtt, 69, TimeSpan.Zero, ranges, 2, Now));
        Assert.AreEqual(0, wide.InFlight);
        Assert.AreEqual(1, wide.DeclaredLost);
        // The 69 acknowledged bytes were sent before the recovery started, so they do not grow the window.
        Assert.AreEqual(6000L, grown.CongestionWindow);
    }

    [TestMethod]
    public void LargeFlightCompactionAndLossDeclarationPreserveExactSurvivorsInLinearTime()
    {
        const int total = 4000;
        var loss = new QuicLossRecovery(new QuicNewReno());
        for (ulong number = 0; number < total; number++)
        {
            loss.OnPacketSent(QuicPacketKind.OneRtt, number, 100, Now, Payload);
        }

        // Single-range ACK covering the tail [3995..3999] declares [0..3994] lost by packet threshold (largest >= pn + 3 -> <= 3996,
        // wait: 3995..3999 are acked, leaving 0..3994 all <= 3999 - 3 = 3996 -> all 3995 lost in one pass).
        Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, total - 1, TimeSpan.Zero, Range(4), 1, Now));
        Assert.AreEqual(0, loss.InFlight);
        Assert.AreEqual(total - 5, loss.DeclaredLost);
        Assert.AreEqual(total - 5, loss.Pending.Count);

        // Multi-range ACK with gaps over a large flight leaves only unacked packets not yet beyond the packet threshold.
        var multi = new QuicLossRecovery(new QuicNewReno());
        for (ulong number = 0; number < 200; number++)
        {
            multi.OnPacketSent(QuicPacketKind.OneRtt, number, 10, Now, Payload);
        }

        // Ack [197..199], gap 196, ack [194..195], gap 193, ack [0..192].
        // Packet 193 (199 >= 193 + 3) is declared lost; packet 196 (199 >= 196 + 3) is also declared lost -> 0 in flight, 2 lost.
        QuicAckRange[] ranges =
        [
            new QuicAckRange { Length = 2 },         // 197..199
            new QuicAckRange { Gap = 0, Length = 1 }, // 194..195 (skips 196)
            new QuicAckRange { Gap = 0, Length = 192 }, // 0..192 (skips 193)
        ];
        Assert.IsTrue(multi.OnAck(QuicPacketKind.OneRtt, 199, TimeSpan.Zero, ranges, ranges.Length, Now));
        Assert.AreEqual(0, multi.InFlight);
        Assert.AreEqual(2, multi.DeclaredLost);
        Assert.AreEqual(2, multi.Pending.Count);

        // A duplicate ACK that acknowledges no new packets must clear Pending rather than replaying earlier retransmits.
        Assert.IsTrue(multi.OnAck(QuicPacketKind.OneRtt, 199, TimeSpan.Zero, ranges, ranges.Length, Now));
        Assert.AreEqual(0, multi.Pending.Count, "duplicate ACK must not leave stale Pending retransmits to replay");
    }

    [TestMethod]
    public void AnAckOfTheLowestPacketCompactsTheAscendingSurvivorTail()
    {
        var loss = new QuicLossRecovery(new QuicNewReno());
        for (ulong number = 0; number < 5; number++)
        {
            loss.OnPacketSent(QuicPacketKind.OneRtt, number, 100, Now, Payload);
        }

        // Ack only packet 0. The ascending scan stops at packet 1 (above the highest range) and bulk-copies the
        // survivor tail [1..4] down over the acknowledged slot instead of walking every remaining packet.
        Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, 0, TimeSpan.Zero, Range(0), 1, Now));
        Assert.AreEqual(4, loss.InFlight, "the four unacknowledged packets survive the tail compaction");
        Assert.AreEqual(0, loss.DeclaredLost);
        Assert.AreEqual(0, loss.Pending.Count);
    }

    private static QuicAckRange[] Range(ulong length)
    {
        return [new QuicAckRange { Length = length }];
    }
}
