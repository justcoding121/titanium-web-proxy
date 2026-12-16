using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicCubicTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public void ALossKeepsSeventyPercentOfTheWindow()
    {
        var cubic = new QuicCubic();
        cubic.OnSent(12000);
        cubic.OnLost(1200, Now, Now, persistentCongestion: false);
        Assert.AreEqual(8400, cubic.CongestionWindow);
        Assert.AreEqual(8400, cubic.SlowStartThresholdBytes);

        var reno = new QuicNewReno();
        reno.OnSent(12000);
        reno.OnLost(1200, Now, Now, persistentCongestion: false);
        Assert.IsTrue(cubic.CongestionWindow > reno.CongestionWindow);
    }

    [TestMethod]
    public void TheWindowGrowsTowardTheRememberedSize()
    {
        var cubic = new QuicCubic();
        cubic.OnSent(12000);
        cubic.OnLost(1200, Now, Now, persistentCongestion: false);
        DateTimeOffset ack = Now + TimeSpan.FromSeconds(2);
        cubic.OnAcked(1200, ack - TimeSpan.FromMilliseconds(10), ack, grow: true);
        Assert.AreEqual(8914, cubic.CongestionWindow);
        DateTimeOffset again = ack + TimeSpan.FromSeconds(1);
        cubic.OnAcked(1200, again - TimeSpan.FromMilliseconds(50), again, grow: true);
        Assert.AreEqual(9406, cubic.CongestionWindow);
    }

    [TestMethod]
    public void PersistentCongestionUsesTheMinimumWindow()
    {
        var cubic = new QuicCubic();
        cubic.OnSent(12000);
        cubic.OnLost(1200, Now, Now, persistentCongestion: true);
        Assert.AreEqual(cubic.MinimumWindow, cubic.CongestionWindow);
        DateTimeOffset after = Now + TimeSpan.FromMilliseconds(5);
        cubic.OnAcked(1200, after, after, grow: true);
        Assert.AreEqual(cubic.MinimumWindow + 1200, cubic.CongestionWindow);
        cubic.OnDiscarded(20000);
        Assert.AreEqual(0, cubic.BytesInFlight);
        Assert.AreEqual(cubic.MinimumWindow + 1200, cubic.CongestionWindow);
    }

    [TestMethod]
    public void SlowStartGrowsAndASecondLossInRecoveryDoesNot()
    {
        var cubic = new QuicCubic();
        cubic.OnSent(1000);
        cubic.OnAcked(1000, Now, Now, grow: true);
        Assert.AreEqual(0, cubic.BytesInFlight);
        Assert.AreEqual(13000, cubic.CongestionWindow);
        cubic.OnAcked(50, Now, Now, grow: false);
        Assert.AreEqual(13000, cubic.CongestionWindow);

        cubic.OnSent(12000);
        cubic.OnLost(1200, Now, Now, persistentCongestion: false);
        Assert.AreEqual(9100, cubic.CongestionWindow);
        cubic.OnLost(100, Now, Now + TimeSpan.FromMilliseconds(1), persistentCongestion: false);
        Assert.AreEqual(9100, cubic.CongestionWindow);
        cubic.OnAcked(100, Now, Now + TimeSpan.FromMilliseconds(1), grow: true);
        Assert.AreEqual(9100, cubic.CongestionWindow);
        cubic.OnLost(100000, Now, Now + TimeSpan.FromMilliseconds(2), persistentCongestion: false);
        Assert.AreEqual(0, cubic.BytesInFlight);
        Assert.AreEqual(9100, cubic.CongestionWindow);
    }

    [TestMethod]
    public void ALossAfterTheFlightDrainsReducesTheWindowAndNotTheFlight()
    {
        // RFC 9438 section 4.6 applies the multiplicative decrease to the congestion window. Loss detection is deferred: the
        // acknowledgements that reveal a long-lost packet arrive first and drain the flight, so a decrease computed from the
        // bytes still in flight collapsed the window and the threshold to the two-segment minimum after one lost packet.
        var cubic = new QuicCubic();
        Grow(ref cubic, 12000);
        Grow(ref cubic, 24000);
        Grow(ref cubic, 16000);
        Assert.AreEqual(64000, cubic.CongestionWindow, "the window reached 64 KiB on the lossless path");
        Assert.AreEqual(0, cubic.BytesInFlight, "every byte was acknowledged, so the flight is empty");

        // One datagram is still in flight when the earlier loss is declared. Its 1200 B are all that a flight-based decrease
        // would have had to work with.
        cubic.OnSent(1200);
        cubic.OnLost(1200, Now, Now, persistentCongestion: false);

        Assert.AreEqual(44800, cubic.CongestionWindow, "beta 0.7 of the 64 KiB window, not of the 1200 B left in flight");
        Assert.AreEqual(44800, cubic.SlowStartThresholdBytes, "the threshold follows the window");
        Assert.AreEqual(64000, cubic.WindowMaxBytes, "w_max is the window the loss reduced");
        Assert.AreNotEqual(cubic.MinimumWindow, cubic.CongestionWindow, "a single deferred loss must not collapse the window");
        Assert.IsTrue(cubic.CongestionWindow > 18 * cubic.MinimumWindow);
        Assert.IsFalse(cubic.InSlowStart, "the window at the threshold is congestion avoidance again");
    }

    [TestMethod]
    public void TheRememberedWindowFollowsTheWindowEachLossReduces()
    {
        // Fast convergence is deliberately off: a connection is one flow, so nothing else is competing for the path and the
        // remembered window is exactly the window the reduction started from (RFC 9438 section 4.6). Fast convergence would
        // have remembered 0.85 of it and given the window back more slowly than the path allows.
        var cubic = new QuicCubic();
        Grow(ref cubic, 12000);
        Grow(ref cubic, 24000);
        Assert.AreEqual(48000, cubic.CongestionWindow);

        cubic.OnSent(12000);
        cubic.OnLost(1200, Now, Now, persistentCongestion: false);
        Assert.AreEqual(33600, cubic.CongestionWindow, "beta 0.7 of 48 KiB");
        Assert.AreEqual(48000, cubic.WindowMaxBytes);

        DateTimeOffset later = Now + TimeSpan.FromSeconds(1);
        cubic.OnSent(48000);
        cubic.OnLost(48000, later, later, persistentCongestion: false);
        Assert.AreEqual(23520, cubic.CongestionWindow, "beta 0.7 of 33.6 KiB");
        Assert.AreEqual(33600, cubic.WindowMaxBytes, "the second loss remembers the smaller window it reduced");
        Assert.IsTrue(cubic.SlowStartThresholdBytes > cubic.MinimumWindow, "a loss from a real window never lands on the floor");
    }

    [TestMethod]
    public void ACollapsedWindowStillFloorsAtTwoSegmentsAndKeepsTheThreshold()
    {
        var cubic = new QuicCubic();
        Grow(ref cubic, 12000);
        Grow(ref cubic, 24000);
        Grow(ref cubic, 16000);
        cubic.OnSent(1200);

        // RFC 9002 section 7.6 drops the window to two segments on persistent congestion, and the threshold keeps the
        // multiplicative-decrease value so slow start re-probes from the floor.
        cubic.OnLost(1200, Now, Now, persistentCongestion: true);
        Assert.AreEqual(cubic.MinimumWindow, cubic.CongestionWindow);
        Assert.AreEqual(44800, cubic.SlowStartThresholdBytes);
        Assert.IsTrue(cubic.InSlowStart, "the collapsed window grows in slow start again");

        // A loss from the floor cannot reduce it further, and the threshold floors with it.
        DateTimeOffset later = Now + TimeSpan.FromSeconds(1);
        cubic.OnSent(2400);
        cubic.OnLost(2400, later, later, persistentCongestion: false);
        Assert.AreEqual(cubic.MinimumWindow, cubic.CongestionWindow);
        Assert.AreEqual(cubic.MinimumWindow, cubic.SlowStartThresholdBytes);
        Assert.IsTrue(cubic.CongestionWindow >= 2 * QuicNewReno.MaxDatagramSize);
    }

    [TestMethod]
    public void ASecondLossInsideTheSameRecoveryEpochReducesNothingAgain()
    {
        var cubic = new QuicCubic();
        Grow(ref cubic, 12000);
        cubic.OnSent(12000);
        DateTimeOffset first = Now + TimeSpan.FromSeconds(1);
        cubic.OnLost(1200, first, first, persistentCongestion: false);
        Assert.AreEqual(16800, cubic.CongestionWindow, "beta 0.7 of the 24 KiB window");

        // Both packets were sent before the recovery started, so this loss is part of the same congestion event.
        cubic.OnLost(1200, first - TimeSpan.FromMilliseconds(1), first + TimeSpan.FromMilliseconds(1), persistentCongestion: false);
        cubic.OnLost(1200, first, first + TimeSpan.FromMilliseconds(2), persistentCongestion: false);
        Assert.AreEqual(16800, cubic.CongestionWindow, "one congestion event, one decrease");
        Assert.AreEqual(16800, cubic.SlowStartThresholdBytes);
    }

    private static void Grow(ref QuicCubic cubic, int bytes)
    {
        cubic.OnSent(bytes);
        cubic.OnAcked(bytes, Now, Now, grow: true);
    }
}
