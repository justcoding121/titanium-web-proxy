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

    [TestMethod]
    public void SixtyFourRangesSurviveOneFrame()
    {
        // A lossy path produces a long alternating run of received and missing numbers. With 32 ranges the oldest half
        // was dropped, and every dropped range is a packet the peer must send again. 64 keeps a 64-packet alternating run
        // in one frame, and the frame is a 1,040-byte stack buffer rather than a rent.
        Assert.AreEqual(64, QuicFrameReader.MaxAckRanges);
        Assert.AreEqual(QuicFrameReader.MaxAckRanges, QuicAckTracker.MaxRanges);
        Assert.AreEqual(16 + (QuicFrameReader.MaxAckRanges * 16), 1040,
            "the ACK frame stays one 1,040-byte stack buffer");

        var tracker = new QuicAckTracker();
        ulong number = 0;
        for (int i = 0; i < 64; i++)
        {
            tracker.Accept(number);
            number += 2;
        }

        var ranges = new QuicAckRange[QuicFrameReader.MaxAckRanges];
        Assert.AreEqual(64, tracker.Fill(ranges, out ulong largest), "every range of a 64-packet run is kept");
        Assert.AreEqual(126UL, largest);
        Assert.AreEqual(0UL, ranges[0].Length);

        // Each gap counts the one missing number between two ranges, so a full round trip is possible.
        Span<byte> wire = stackalloc byte[16 + (QuicFrameReader.MaxAckRanges * 16)];
        var frame = new QuicFrame
        {
            Kind = QuicFrameKind.Ack,
            LargestAcknowledged = largest,
            AckDelay = 0,
            AckRangeCount = 64,
        };
        int written = QuicFrameWriter.Write(frame, ranges, wire);
        Assert.IsTrue(written > 0);
        Assert.IsTrue(written <= wire.Length);

        var reader = new QuicFrameReader(wire[..written], QuicPacketKind.OneRtt);
        var kept = new QuicAckRange[QuicFrameReader.MaxAckRanges];
        Assert.IsTrue(reader.TryNext(kept, out QuicFrame decoded), reader.Error.ToString());
        Assert.AreEqual(64, decoded.AckRangeCount);
        Assert.AreEqual(largest, decoded.LargestAcknowledged);
        Assert.IsTrue(reader.Completed);

        // The sixty-fifth range is dropped, and the 64 newest are the ones kept.
        var overflow = new QuicAckTracker();
        for (ulong value = 0; value <= 128; value += 2)
        {
            overflow.Accept(value);
        }

        Assert.AreEqual(64, overflow.Fill(ranges, out largest));
        Assert.AreEqual(128UL, largest);
    }
}
