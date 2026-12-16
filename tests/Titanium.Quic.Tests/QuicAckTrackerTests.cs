using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicAckTrackerTests
{
    [TestMethod]
    public void AnEmptyTrackerWritesNothing()
    {
        var tracker = new QuicAckTracker();
        var ranges = new QuicAckRange[4];
        Assert.AreEqual(0, tracker.Fill(ranges, out ulong largest));
        Assert.AreEqual(0UL, largest);
        Assert.IsNull(tracker.Largest);
    }

    [TestMethod]
    public void ConsecutiveNumbersCollapseIntoOneRange()
    {
        var tracker = new QuicAckTracker();
        tracker.Accept(0);
        tracker.Accept(1);
        tracker.Accept(2);
        var ranges = new QuicAckRange[4];
        Assert.AreEqual(1, tracker.Fill(ranges, out ulong largest));
        Assert.AreEqual(2UL, largest);
        Assert.AreEqual(2UL, ranges[0].Length);
    }

    [TestMethod]
    public void AGapKeepsTheOlderNumberAcknowledged()
    {
        var tracker = new QuicAckTracker();
        tracker.Accept(0);
        tracker.Accept(1);
        tracker.Accept(3);
        var ranges = new QuicAckRange[4];
        int count = tracker.Fill(ranges, out ulong largest);
        Assert.AreEqual(2, count);
        Assert.AreEqual(3UL, largest);
        Assert.AreEqual(0UL, ranges[0].Length);
        Assert.AreEqual(1UL, ranges[1].Length);
        Assert.AreEqual(0UL, ranges[1].Gap);
    }

    [TestMethod]
    public void AFilledGapJoinsTheTwoRanges()
    {
        var tracker = new QuicAckTracker();
        tracker.Accept(0);
        tracker.Accept(2);
        tracker.Accept(1);
        var ranges = new QuicAckRange[4];
        Assert.AreEqual(1, tracker.Fill(ranges, out ulong largest));
        Assert.AreEqual(2UL, largest);
        Assert.AreEqual(2UL, ranges[0].Length);
    }

    [TestMethod]
    public void TheNewestRangeComesFirst()
    {
        var tracker = new QuicAckTracker();
        tracker.Accept(9);
        tracker.Accept(2);
        var ranges = new QuicAckRange[4];
        Assert.AreEqual(2, tracker.Fill(ranges, out ulong largest));
        Assert.AreEqual(9UL, largest);

        // RFC 9000 section 19.3.1: gap is the count of unacknowledged packets minus one.
        Assert.AreEqual(5UL, ranges[1].Gap);
    }

    [TestMethod]
    public void OnlyTheNewestRangesAreKept()
    {
        var tracker = new QuicAckTracker();
        for (ulong number = 0; number < QuicAckTracker.MaxRanges + 5; number++)
        {
            tracker.Accept(number * 3);
        }

        var ranges = new QuicAckRange[QuicFrameReader.MaxAckRanges];
        Assert.AreEqual(QuicAckTracker.MaxRanges, tracker.Fill(ranges, out _));
    }
}
