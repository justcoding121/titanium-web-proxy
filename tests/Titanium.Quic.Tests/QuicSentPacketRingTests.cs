using System;
using System.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicSentPacketRingTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public void AnInOrderAcknowledgementReleasesEveryPooledCopy()
    {
        var buffers = new QuicBufferCache();
        var loss = new QuicLossRecovery(new QuicNewReno(), buffers);
        const int packets = 8;
        var spans = new QuicPlaintextSpans[packets];
        for (int i = 0; i < packets; i++)
        {
            byte[] copy = buffers.Rent(64);
            copy[0] = (byte)(i + 1);
            spans[i] = QuicPlaintextSpans.FromCopy(buffers, copy, 64, pooled: true);
            loss.OnPacketSent(QuicPacketKind.OneRtt, (ulong)i, 1200, Now, spans[i]);
        }

        Assert.AreEqual(packets, loss.InFlight);
        Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, packets - 1, TimeSpan.Zero, Range(packets - 1), 1, Now));
        Assert.AreEqual(0, loss.InFlight);
        Assert.AreEqual(packets, buffers.CountForTest, "every acknowledged slab copy is back in the slab");
        Assert.AreEqual(packets, buffers.SpanPoolCountForTest, "every acknowledged span list is back in the pool");
        for (int i = 0; i < packets; i++)
        {
            Assert.IsNull(spans[i].HeaderBuffer, "acked packet " + i + " released its buffer");
        }
    }

    [TestMethod]
    public void AnOutOfOrderAcknowledgementLeavesTheGapInFlight()
    {
        var buffers = new QuicBufferCache();
        var loss = new QuicLossRecovery(new QuicNewReno(), buffers);
        var spans = new QuicPlaintextSpans[5];
        for (int i = 0; i < spans.Length; i++)
        {
            byte[] copy = buffers.Rent(32);
            copy[0] = (byte)(i + 1);
            spans[i] = QuicPlaintextSpans.FromCopy(buffers, copy, 32, pooled: true);
            loss.OnPacketSent(QuicPacketKind.OneRtt, (ulong)i, 1200, Now, spans[i]);
        }

        // Acknowledge packet 2 only. Packets 0, 1, 3 and 4 stay in flight, and the packet threshold does not fire.
        Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, 2, TimeSpan.Zero, Range(0), 1, Now));
        Assert.AreEqual(4, loss.InFlight);
        Assert.AreEqual(0, loss.DeclaredLost);
        Assert.IsNotNull(spans[0].HeaderBuffer);
        Assert.IsNotNull(spans[1].HeaderBuffer, "the gap stays in flight");
        Assert.IsNull(spans[2].HeaderBuffer);
        Assert.AreEqual(2, spans[1].HeaderBuffer![0]);
        Assert.IsNotNull(spans[3].HeaderBuffer);
        Assert.IsNotNull(spans[4].HeaderBuffer);

        Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, 4, TimeSpan.Zero, Range(4), 1, Now + TimeSpan.FromMilliseconds(20)));
        Assert.AreEqual(0, loss.InFlight);
        Assert.IsNull(spans[0].HeaderBuffer);
        Assert.IsNull(spans[1].HeaderBuffer);
    }

    [TestMethod]
    public void ALostPacketKeepsItsCopyUntilTheRetransmitSealsIt()
    {
        var buffers = new QuicBufferCache();
        var loss = new QuicLossRecovery(new QuicNewReno(), buffers);
        byte[] copy = buffers.Rent(64);
        copy[0] = 0x08;
        var lost = QuicPlaintextSpans.FromCopy(buffers, copy, 64, pooled: true);
        loss.OnPacketSent(QuicPacketKind.OneRtt, 0, 1200, Now, lost);
        for (ulong number = 1; number <= 3; number++)
        {
            loss.OnPacketSent(QuicPacketKind.OneRtt, number, 1200, Now, QuicPlaintextSpans.FromCopy([0x01], 1, pooled: false));
        }

        Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, 3, TimeSpan.Zero, Range(0), 1, Now));
        Assert.AreEqual(1, loss.DeclaredLost);
        Assert.AreEqual(1, loss.Pending.Count);
        Assert.IsTrue(loss.Pending[0].ReleaseAfterSeal);
        Assert.AreSame(lost, loss.Pending[0].Payload);
        Assert.IsNotNull(lost.HeaderBuffer, "the lost copy stays alive until the retransmission seals it");
        Assert.AreEqual(0x08, copy[0]);

        lost.Release(buffers);
        Assert.IsNull(lost.HeaderBuffer);
        Assert.AreEqual(0, copy[0], "release zeroes the slab copy");
    }

    [TestMethod]
    public void TheRingWrapsAndGrowsWithoutDroppingAPacket()
    {
        var loss = new QuicLossRecovery(new QuicNewReno());
        int initial = loss.FlightCapacityForTest(QuicPacketKind.OneRtt);
        Assert.AreEqual(QuicSentPacketRing.InitialCapacity, initial);

        int grown = initial + 8;
        for (int i = 0; i < grown; i++)
        {
            loss.OnPacketSent(QuicPacketKind.OneRtt, (ulong)i, 1200, Now, QuicPlaintextSpans.FromCopy([0x01], 1, pooled: false));
        }

        Assert.AreEqual(grown, loss.InFlight);
        Assert.IsTrue(loss.FlightCapacityForTest(QuicPacketKind.OneRtt) >= grown, "the ring grew past its first capacity");

        // Acknowledge the first half so later inserts reuse the vacated slots.
        int half = grown / 2;
        Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, (ulong)(half - 1), TimeSpan.Zero, Range((ulong)(half - 1)), 1, Now));
        Assert.AreEqual(grown - half, loss.InFlight);

        for (int i = grown; i < grown + half; i++)
        {
            loss.OnPacketSent(QuicPacketKind.OneRtt, (ulong)i, 1200, Now, QuicPlaintextSpans.FromCopy([0x01], 1, pooled: false));
        }

        Assert.AreEqual(grown, loss.InFlight);
        ulong last = (ulong)(grown + half - 1);
        Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, last, TimeSpan.Zero, Range(last - (ulong)half), 1, Now));
        Assert.AreEqual(0, loss.InFlight);
    }

    [TestMethod]
    public void ReleaseAllReturnsEveryInFlightCopy()
    {
        var buffers = new QuicBufferCache();
        var loss = new QuicLossRecovery(new QuicNewReno(), buffers);
        var spans = new QuicPlaintextSpans[4];
        for (int i = 0; i < spans.Length; i++)
        {
            byte[] copy = buffers.Rent(16);
            copy[0] = 0x5A;
            spans[i] = QuicPlaintextSpans.FromCopy(buffers, copy, 16, pooled: true);
            loss.OnPacketSent(QuicPacketKind.OneRtt, (ulong)i, 1200, Now, spans[i]);
        }

        loss.ReleaseAll();
        Assert.AreEqual(0, loss.InFlight);
        Assert.AreEqual(spans.Length, buffers.CountForTest);
        Assert.AreEqual(spans.Length, buffers.SpanPoolCountForTest);
        for (int i = 0; i < spans.Length; i++)
        {
            Assert.IsNull(spans[i].HeaderBuffer);
        }
    }

    [TestMethod]
    public void DiscardHandshakeReleasesTheFlightCopies()
    {
        var buffers = new QuicBufferCache();
        var loss = new QuicLossRecovery(new QuicNewReno(), buffers);
        byte[] copy = buffers.Rent(16);
        copy[0] = 0x11;
        var spans = QuicPlaintextSpans.FromCopy(buffers, copy, 16, pooled: true);
        loss.OnPacketSent(QuicPacketKind.Handshake, 0, 1200, Now, spans);
        Assert.AreEqual(1, loss.InFlight);

        loss.DiscardHandshake();
        Assert.AreEqual(0, loss.InFlight);
        Assert.IsNull(spans.HeaderBuffer);
        Assert.AreEqual(1, buffers.CountForTest);
    }

    [TestMethod]
    public void AnUntrackedPacketLeavesAHoleTheRingStillAcknowledgesAround()
    {
        var loss = new QuicLossRecovery(new QuicNewReno());
        loss.OnPacketSent(QuicPacketKind.OneRtt, 0, 1200, Now, QuicPlaintextSpans.FromCopy([0x01], 1, pooled: false));
        loss.OnPacketSent(QuicPacketKind.OneRtt, 1, 0, Now, QuicPlaintextSpans.FromCopy([0x02], 1, pooled: false));
        loss.OnPacketSent(QuicPacketKind.OneRtt, 2, 1200, Now, QuicPlaintextSpans.FromCopy([0x03], 1, pooled: false));
        Assert.AreEqual(2, loss.InFlight);

        Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, 2, TimeSpan.Zero, Range(2), 1, Now));
        Assert.AreEqual(0, loss.InFlight);
    }

    [TestMethod]
    public void ASendSlabReturnsToTheConnectionPoolRatherThanTheSharedPool()
    {
        var cache = new QuicBufferCache();
        var send = new QuicSendBuffer(cache);
        send.Write(new byte[2000]);
        Assert.AreEqual(1, send.PooledBlockCount);
        Assert.AreEqual(0, cache.SendSlabCountForTest);

        send.Frame(2000);
        send.Collect();
        Assert.AreEqual(0, send.PooledBlockCount);
        Assert.AreEqual(1, cache.SendSlabCountForTest, "the framed slab went back to the connection pool");

        send.Write(new byte[2000]);
        Assert.AreEqual(1, send.PooledBlockCount);
        Assert.AreEqual(0, cache.SendSlabCountForTest, "the next write reused the pooled slab");
    }

    [TestMethod]
    public void ReleasingTheLastPayloadReferenceReturnsADiscardedSlabToTheConnectionPool()
    {
        var cache = new QuicBufferCache();
        var send = new QuicSendBuffer(cache);
        send.Write(new byte[1500]);
        send.Frame(1500);

        var spans = cache.RentSpans();
        spans.AddPayload(send, 0, 1500);
        send.Discard();
        Assert.AreEqual(1, send.PooledBlockCount, "a referenced block survives Discard");

        spans.Release(cache);
        Assert.AreEqual(0, send.PooledBlockCount, "the last release returns the discarded block");
        Assert.AreEqual(1, cache.SendSlabCountForTest, "the discarded slab went back to the connection pool");
    }

    [TestMethod]
    public void CollectSentReturnsAcknowledgedStreamBlocks()
    {
        var cache = new QuicBufferCache();
        var flow = new QuicFlow(cache);
        flow.SetLocal(Parameters(), client: true);
        flow.SetPeer(Parameters());
        Assert.IsTrue(flow.TryAllocateLocal(unidirectional: false, out ulong stream));
        Assert.AreEqual(1800, flow.Queue(stream, new byte[1800], out _, finish: true));
        var ready = flow.TakeReady();
        Assert.AreEqual(1, ready.Count);

        var spans = cache.RentSpans();
        spans.AddPayload(ready[0].Buffer, ready[0].Offset, ready[0].Length);
        spans.Release(cache);
        flow.CollectSent();
        Assert.AreEqual(1, cache.SendSlabCountForTest, "CollectSent returns a block whose last reference dropped");
    }

    [TestMethod]
    public void ARingLookupMissesAcknowledgedAndUnsentNumbers()
    {
        var ring = new QuicSentPacketRing();
        ring.Add(new QuicSentPacket { Number = 4, Bytes = 1200, Kind = QuicPacketKind.OneRtt, Sent = Now });
        ring.Add(new QuicSentPacket { Number = 6, Bytes = 1200, Kind = QuicPacketKind.OneRtt, Sent = Now });
        Assert.AreEqual(2, ring.Count);
        Assert.AreEqual(4UL, ring.OldestNumber);
        Assert.AreEqual(6UL, ring.NewestNumber);
        Assert.IsFalse(ring.TryGet(5, out _));
        Assert.IsTrue(ring.TryRemove(4, out QuicSentPacket removed));
        Assert.AreEqual(4UL, removed.Number);
        Assert.AreEqual(6UL, ring.OldestNumber);
        Assert.IsFalse(ring.TryRemove(4, out _));
        ring.Clear();
        Assert.AreEqual(0, ring.Count);
        Assert.IsTrue(ring.IsEmpty);
    }

    [TestMethod]
    public void AnOutOfOrderInsertKeepsTheOldestPacketVisible()
    {
        var ring = new QuicSentPacketRing();
        ring.Add(new QuicSentPacket { Number = 5, Bytes = 1200, Kind = QuicPacketKind.OneRtt, Sent = Now });
        ring.Add(new QuicSentPacket { Number = 3, Bytes = 1200, Kind = QuicPacketKind.OneRtt, Sent = Now });
        Assert.AreEqual(3UL, ring.OldestNumber);
        Assert.AreEqual(5UL, ring.NewestNumber);
        Assert.IsTrue(ring.TryOldest(out QuicSentPacket oldest));
        Assert.AreEqual(3UL, oldest.Number);

        int seen = 0;
        foreach (QuicSentPacket packet in ring)
        {
            seen++;
            Assert.IsTrue(packet.Number is 3 or 5);
        }

        Assert.AreEqual(2, seen);
        Assert.IsTrue(ring.TryRemove(5, out _));
        Assert.AreEqual(3UL, ring.NewestNumber);
        Assert.IsTrue(ring.TryRemove(3, out _));
        Assert.IsTrue(ring.IsEmpty);
    }

    [TestMethod]
    public void DuplicateAddAndEmptyTryOldestPreserveRingInvariants()
    {
        var ring = new QuicSentPacketRing();
        Assert.IsFalse(ring.TryOldest(out QuicSentPacket empty));
        Assert.AreEqual(0UL, empty.Number);

        ring.Add(new QuicSentPacket { Number = 10, Bytes = 1200, Kind = QuicPacketKind.OneRtt, Sent = Now });
        ring.Add(new QuicSentPacket { Number = 10, Bytes = 900, Kind = QuicPacketKind.OneRtt, Sent = Now });
        Assert.AreEqual(1, ring.Count);
        Assert.IsTrue(ring.TryOldest(out QuicSentPacket oldest));
        Assert.AreEqual(1200, oldest.Bytes, "duplicate insert does not overwrite or double-count");
    }

    [TestMethod]
    public void GrowWithSparseGapsPreservesPacketsAndRejectsExcessiveSpan()
    {
        var ring = new QuicSentPacketRing();
        ring.Add(new QuicSentPacket { Number = 1, Bytes = 1200, Kind = QuicPacketKind.OneRtt, Sent = Now });
        ring.Add(new QuicSentPacket { Number = 4097, Bytes = 1300, Kind = QuicPacketKind.OneRtt, Sent = Now });

        Assert.AreEqual(2, ring.Count);
        Assert.AreEqual(8192, ring.Capacity);
        Assert.IsTrue(ring.TryGet(1, out QuicSentPacket first));
        Assert.AreEqual(1200, first.Bytes);
        Assert.IsTrue(ring.TryGet(4097, out QuicSentPacket second));
        Assert.AreEqual(1300, second.Bytes);
        Assert.IsFalse(ring.TryGet(2048, out _));

        Assert.ThrowsExactly<InvalidOperationException>(() =>
            ring.Add(new QuicSentPacket { Number = ulong.MaxValue, Bytes = 1200, Kind = QuicPacketKind.OneRtt, Sent = Now }));
        Assert.AreEqual(2, ring.Count);
        Assert.AreEqual(1UL, ring.OldestNumber);
        Assert.AreEqual(4097UL, ring.NewestNumber);
    }

    [TestMethod]
    public void ACumulativeAckClampsToTheInFlightSpanAndCompletesImmediately()
    {
        var controller = new QuicNewReno();
        var loss = new QuicLossRecovery(controller);
        loss.RecordSentRangeForTest(QuicPacketKind.OneRtt, 0, 9_999_994);
        for (ulong number = 9_999_995; number <= 10_000_000; number++)
        {
            loss.OnPacketSent(QuicPacketKind.OneRtt, number, 1200, Now, QuicPlaintextSpans.FromCopy([0x01], 1, pooled: false));
        }

        Assert.AreEqual(6, loss.InFlight);
        Assert.AreEqual(6L * 1200, controller.BytesInFlight);

        // A range entirely below the oldest in-flight number exits immediately without touching the flight.
        Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, 9_999_990, TimeSpan.Zero, Range(9_999_990), 1, Now));
        Assert.AreEqual(6, loss.InFlight);

        // A cumulative ACK over [0 .. 10_000_000] clamps to [9_999_995 .. 10_000_000] and acknowledges only those 6 packets.
        var sw = Stopwatch.StartNew();
        Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, 10_000_000, TimeSpan.Zero, Range(10_000_000), 1, Now));
        sw.Stop();

        Assert.AreEqual(0, loss.InFlight);
        Assert.AreEqual(0L, controller.BytesInFlight);
        Assert.IsTrue(sw.ElapsedMilliseconds < 1000, "cumulative ACK clamping took " + sw.ElapsedMilliseconds + " ms");
    }

    [TestMethod]
    public void ManyAckRangesFallBackToPooledScratchInsteadOfStackalloc()
    {
        int rangeCount = QuicFrameReader.MaxAckRanges + 2;
        ulong totalPackets = (ulong)(rangeCount * 2);
        var loss = new QuicLossRecovery(new QuicNewReno());
        for (ulong number = 0; number < totalPackets; number++)
        {
            loss.OnPacketSent(QuicPacketKind.OneRtt, number, 1200, Now, QuicPlaintextSpans.FromCopy([0x01], 1, pooled: false));
        }

        // Acknowledge every even packet number as its own single-packet range (Gap = 0 skips the odd packet between ranges).
        var ranges = new QuicAckRange[rangeCount];
        ranges[0] = new QuicAckRange { Length = 0 };
        for (int i = 1; i < rangeCount; i++)
        {
            ranges[i] = new QuicAckRange { Gap = 0, Length = 0 };
        }

        ulong largest = totalPackets - 2;
        Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, largest, TimeSpan.Zero, ranges, rangeCount, Now));
        Assert.AreEqual(2, loss.InFlight, "packets 65 and 67 stay in flight while older odd packets are declared lost");
        Assert.AreEqual(rangeCount - 2, loss.DeclaredLost);
    }

    [TestMethod]
    public void DiscardDoesNotSubtractPmtuProbeBytesFromCongestionFlight()
    {
        var controller = new QuicNewReno();
        var loss = new QuicLossRecovery(controller);
        loss.OnPacketSent(QuicPacketKind.Handshake, 0, 1200, Now, QuicPlaintextSpans.FromCopy([0x01], 1, pooled: false));
        loss.OnPacketSent(QuicPacketKind.Handshake, 1, 1400, Now, QuicPlaintextSpans.FromCopy([0x02], 1, pooled: false), pmtu: true);
        Assert.AreEqual(1200L, controller.BytesInFlight, "PMTU probes are not counted in congestion bytes in flight");

        loss.DiscardHandshake();
        Assert.AreEqual(0, loss.InFlight);
        Assert.AreEqual(0L, controller.BytesInFlight);
    }

    private static QuicAckRange[] Range(ulong length) => [new QuicAckRange { Length = length }];

    private static QuicTransportParameters Parameters() => new()
    {
        InitialMaxData = 1 << 20,
        InitialMaxStreamDataBidiLocal = 1 << 20,
        InitialMaxStreamDataBidiRemote = 1 << 20,
        InitialMaxStreamDataUni = 1 << 20,
        InitialMaxStreamsBidi = 1024,
        InitialMaxStreamsUni = 1024,
    };
}
