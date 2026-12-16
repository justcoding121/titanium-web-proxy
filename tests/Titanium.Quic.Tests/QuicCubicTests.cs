using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicCubicTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public void ALossKeepsSeventyPercentOfTheBytesInFlight()
    {
        var cubic = new QuicCubic();
        cubic.OnSent(12000);
        cubic.OnLost(1200, Now, Now, persistentCongestion: false);
        Assert.AreEqual(8400, cubic.CongestionWindow);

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
        Assert.AreEqual(8400, cubic.CongestionWindow);
        cubic.OnLost(100, Now, Now + TimeSpan.FromMilliseconds(1), persistentCongestion: false);
        Assert.AreEqual(8400, cubic.CongestionWindow);
        cubic.OnAcked(100, Now, Now + TimeSpan.FromMilliseconds(1), grow: true);
        Assert.AreEqual(8400, cubic.CongestionWindow);
        cubic.OnLost(100000, Now, Now + TimeSpan.FromMilliseconds(2), persistentCongestion: false);
        Assert.AreEqual(0, cubic.BytesInFlight);
        Assert.AreEqual(8400, cubic.CongestionWindow);
    }

    [TestMethod]
    public void PersistentCongestionRemembersTheWindowItCollapsed()
    {
        // The curve climbs back toward the window that was lost, not toward the floor it collapsed to. Setting w_max to
        // the new floor (the previous behaviour) made the connection measure its way up from two datagrams after every
        // persistent-congestion event on a lossy path, which is the whole reason the target is kept.
        var collapsing = new QuicCubic();
        Assert.AreEqual(12000, collapsing.CongestionWindow);
        collapsing.OnSent(48000);
        collapsing.OnLost(1000, Now, Now, persistentCongestion: true);
        Assert.AreEqual(collapsing.MinimumWindow, collapsing.CongestionWindow);

        // Reopening through the curve: an acknowledgement that reopens the window grows it well past the floor on the
        // first sample, because the remembered target is 12,000 and not 2,400.
        DateTimeOffset first = Now + TimeSpan.FromMilliseconds(10);
        collapsing.OnAcked(1200, Now, first, grow: true);
        long reopened = collapsing.CongestionWindow;
        Assert.IsTrue(reopened >= collapsing.MinimumWindow + 1200, "the window reopens through slow start");

        // A connection that remembers the floor instead climbs to the same 3,600 and no further in one step, so a wider
        // window and a narrower one are distinguishable on the very first acknowledgement after the collapse.
        var remembered = new QuicCubic();
        remembered.OnSent(48000);
        remembered.OnLost(1000, Now, Now, persistentCongestion: true);
        DateTimeOffset later = Now + TimeSpan.FromSeconds(1);
        remembered.OnAcked(2400, Now, later, grow: true);
        Assert.IsTrue(remembered.CongestionWindow > remembered.MinimumWindow + 1200,
            "the first acknowledgement after the collapse climbs toward the remembered window");
    }
}
