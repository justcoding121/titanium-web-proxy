using System;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicBufferCacheTests
{
    [TestMethod]
    public void EverySlabSlotStaysOnTheSmallObjectHeap()
    {
        // The bulk bodies that filled server GC Gen0 were the per-packet buffers. A slab slot above the large-object
        // threshold would move the same traffic to the large-object heap and reintroduce the footprint.
        Assert.IsTrue(QuicBufferCache.SmallBytes < 85_000);
        Assert.IsTrue(QuicBufferCache.LargeBytes < 85_000);
        Assert.IsTrue(QuicBufferCache.SmallBytes <= QuicBufferCache.LargeBytes);
        Assert.IsTrue(QuicBufferCache.SendSlabLarge < 85_000);
        Assert.IsTrue(QuicBufferCache.SendSlabLarge <= 65_536);
    }

    [TestMethod]
    public void ASmallRentIsReusedAfterItIsReturned()
    {
        var cache = new QuicBufferCache();
        byte[] first = cache.Rent(1200);
        Assert.AreEqual(QuicBufferCache.SmallBytes, first.Length);
        Assert.AreEqual(0, cache.CountForTest);

        cache.Return(first);
        Assert.AreEqual(1, cache.CountForTest);

        byte[] second = cache.Rent(1200);
        Assert.AreSame(first, second, "a returned slot is handed straight back");
        Assert.AreEqual(0, cache.CountForTest);
    }

    [TestMethod]
    public void ASlabSizeRequestIsServedWithoutAllocatingAgain()
    {
        var cache = new QuicBufferCache();
        byte[][] rented = new byte[QuicBufferCache.SmallSlots][];
        for (int i = 0; i < rented.Length; i++)
        {
            rented[i] = cache.Rent(QuicBufferCache.SmallBytes);
        }

        for (int i = 0; i < rented.Length; i++)
        {
            cache.Return(rented[i]);
        }

        Assert.AreEqual(QuicBufferCache.SmallSlots, cache.CountForTest);

        // Every one of those slots comes back before the slab allocates, so a second pass over the same depth allocates nothing.
        for (int i = 0; i < rented.Length; i++)
        {
            byte[] again = cache.Rent(QuicBufferCache.SmallBytes);
            Assert.IsTrue(rented.Contains(again), "rent " + i + " came from the slab");
        }
    }

    [TestMethod]
    public void TheSlabCoversTheBulkWorkingSetRatherThanOneDrain()
    {
        // The slab is sized from measurement, not from the drain count. A drain seals at most MaxPacketsPerDrain packets
        // before it drops the gate, but a busy connection holds the sealed buffer and the payload copy of every packet in
        // flight and hands a whole batch to the socket before any is acknowledged. A slab smaller than that working set does
        // not save memory: it moves the same traffic to the shared pool, which refills by allocating arrays it then keeps.
        //
        // Measured on the 256 KiB body cell at c=64 on a local Apple Silicon macOS runner, median of 3 repeats:
        //   48 slots -> 1584 MiB RSS, 379 rps
        //  256 slots ->  668 MiB RSS, 389 rps
        //  512 slots ->  594 MiB RSS, 393 rps
        // 1024 slots ->  657 MiB RSS, 385 rps
        Assert.IsTrue(QuicBufferCache.SmallSlots >= 2 * QuicConnectionSession.MaxPacketsPerDrain, "the slab covers more than one drain");

        long windowPackets = QuicFlow.ApplicationFlightCap / QuicNewReno.MaxDatagramSize;
        Assert.IsTrue(
            QuicBufferCache.SmallSlots >= windowPackets / 4,
            "the slab is within reach of the window's packet count: " + QuicBufferCache.SmallSlots + " slots against " + windowPackets);

        // Every slot is small-object heap, and 64 connections at the slab's widest stay inside a tenth of a gigabyte of slabs
        // in total, which is the order the measurement above showed (594 MiB of total resident memory, not all of it slabs).
        long worstCase = 64L * QuicBufferCache.SmallSlots * QuicBufferCache.SmallBytes;
        Assert.IsTrue(worstCase <= 96L * 1024 * 1024, "64 connections hold " + worstCase + " bytes of slabs at most");
    }

    [TestMethod]
    public void ADrainThatNeedsMoreThanTheSlabAllocatesAndThenKeepsIt()
    {
        var cache = new QuicBufferCache();
        int asked = QuicBufferCache.SmallSlots * 2;
        byte[][] held = new byte[asked][];
        for (int i = 0; i < asked; i++)
        {
            held[i] = cache.Rent(QuicBufferCache.SmallBytes);
            Assert.AreEqual(QuicBufferCache.SmallBytes, held[i].Length);
        }

        // Every rent is a slab-sized buffer even past the slab's width, so the send path never depends on the slab being big
        // enough; the surplus simply has to be allocated.
        for (int i = 0; i < asked; i++)
        {
            cache.Return(held[i]);
        }

        Assert.AreEqual(QuicBufferCache.SmallSlots, cache.CountForTest, "the slab keeps what fits and drops the surplus it cannot hold");

        cache.Trim();
        Assert.IsTrue(cache.CountForTest <= 16, "a closed connection keeps only its retained floor");
    }

    [TestMethod]
    public void ALargeRentUsesItsOwnSlotAndNotTheSmallOne()
    {
        var cache = new QuicBufferCache();
        byte[] large = cache.Rent(QuicBufferCache.SmallBytes + 1);
        Assert.AreEqual(QuicBufferCache.LargeBytes, large.Length);

        cache.Return(large);
        Assert.AreEqual(1, cache.CountForTest);

        byte[] small = cache.Rent(64);
        Assert.AreEqual(QuicBufferCache.SmallBytes, small.Length, "a small request never takes the large slot");
        Assert.AreNotSame(large, small);
    }

    [TestMethod]
    public void ARentAboveTheLargestSlotFallsBackToTheSharedPool()
    {
        var cache = new QuicBufferCache();
        byte[] huge = cache.Rent(QuicBufferCache.LargeBytes + 1);
        Assert.IsTrue(huge.Length >= QuicBufferCache.LargeBytes + 1);
        Assert.AreEqual(0, cache.CountForTest, "the shared pool does not fill the slab");

        cache.Return(huge);
        Assert.AreEqual(0, cache.CountForTest, "a foreign array is not kept as a slab slot");
    }

    [TestMethod]
    public void AForeignArrayOfASlabSizeIsAccepted()
    {
        var cache = new QuicBufferCache();
        cache.Return(new byte[QuicBufferCache.SmallBytes]);
        Assert.AreEqual(1, cache.CountForTest);

        byte[] reused = cache.Rent(1);
        Assert.AreEqual(QuicBufferCache.SmallBytes, reused.Length);
    }

    [TestMethod]
    public void AReturnedBufferIsClearedOverItsUsedPrefix()
    {
        var cache = new QuicBufferCache();
        byte[] copy = QuicPayloadCopies.Copy(cache, new byte[] { 1, 2, 3, 4 }, out bool pooled);
        Assert.IsTrue(pooled);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4 }, copy.AsSpan(0, 4).ToArray());

        QuicPlaintextSpans.FromCopy(copy, 4, pooled).Release(cache);
        byte[] reused = cache.Rent(4);
        Assert.AreSame(copy, reused);
        CollectionAssert.AreEqual(new byte[] { 0, 0, 0, 0 }, reused.AsSpan(0, 4).ToArray(), "plaintext is cleared before reuse");
    }

    [TestMethod]
    public void ANonOneRttPayloadCopyIsPooledIntoTheSlab()
    {
        var cache = new QuicBufferCache();
        byte[] copy = QuicPayloadCopies.Copy(cache, new byte[] { 9, 9 }, out bool pooled);
        Assert.IsTrue(pooled, "a non-OneRtt payload is pooled like a OneRtt one");
        Assert.AreEqual(QuicBufferCache.SmallBytes, copy.Length);

        QuicPlaintextSpans.FromCopy(copy, 2, pooled).Release(cache);
        Assert.AreEqual(1, cache.CountForTest, "the copy is returned to the slab");
    }

    [TestMethod]
    public void AnEmptyPayloadCopyIsTheSharedEmptyArray()
    {
        var cache = new QuicBufferCache();
        byte[] copy = QuicPayloadCopies.Copy(cache, ReadOnlySpan<byte>.Empty, out bool pooled);
        Assert.IsFalse(pooled);
        Assert.AreSame(Array.Empty<byte>(), copy);
        Assert.AreEqual(0, cache.CountForTest);
    }

    [TestMethod]
    public void APayloadAtThePoolingLimitIsPooled()
    {
        var cache = new QuicBufferCache();
        byte[] payload = new byte[QuicPayloadCopies.MaxPooledPayloadBytes];
        byte[] copy = QuicPayloadCopies.Copy(cache, payload, out bool pooled);
        Assert.IsTrue(pooled);
        Assert.IsTrue(copy.Length >= payload.Length);

        QuicPlaintextSpans.FromCopy(copy, payload.Length, pooled).Release(cache);
        Assert.AreEqual(0, cache.CountForTest, "a shared-pool rent is not kept in the slab");
    }

    [TestMethod]
    public void AnOversizedPayloadCopyIsAnExactArrayAndIsNotReturned()
    {
        var cache = new QuicBufferCache();
        byte[] payload = new byte[QuicPayloadCopies.MaxPooledPayloadBytes + 1];
        byte[] copy = QuicPayloadCopies.Copy(cache, payload, out bool pooled);
        Assert.IsFalse(pooled, "a payload above the SOH limit is not pooled");
        Assert.AreEqual(payload.Length, copy.Length);

        QuicPlaintextSpans.FromCopy(copy, payload.Length, pooled).Release(cache);
        Assert.AreEqual(0, cache.CountForTest);
    }

    [TestMethod]
    public void TrimKeepsTheRetainedFloorAndReturnsTheRest()
    {
        var cache = new QuicBufferCache();
        byte[][] slots = new byte[QuicBufferCache.SmallSlots][];
        for (int i = 0; i < slots.Length; i++)
        {
            slots[i] = cache.Rent(QuicBufferCache.SmallBytes);
        }

        for (int i = 0; i < slots.Length; i++)
        {
            cache.Return(slots[i]);
        }

        cache.Return(cache.Rent(QuicBufferCache.LargeBytes));
        Assert.IsTrue(cache.CountForTest > 16);

        cache.Trim();
        Assert.IsTrue(cache.CountForTest <= 16, "a closed connection keeps only the floor");

        // The floor still serves the next rent without allocating.
        byte[] afterTrim = cache.Rent(QuicBufferCache.SmallBytes);
        Assert.AreEqual(QuicBufferCache.SmallBytes, afterTrim.Length);
    }

    [TestMethod]
    public void ANullReturnIsIgnored()
    {
        var cache = new QuicBufferCache();
        cache.Return(null);
        Assert.AreEqual(0, cache.CountForTest);
    }

    [TestMethod]
    public void StagingADatagramTakesItsBufferFromTheConnectionSlab()
    {
        var path = new PathInfo([10, 0, 0, 1], 443, [10, 0, 0, 2], 50000);
        using var core = new QuicConnectionCore();
        Assert.AreEqual(0, core.Buffers.CountForTest, "a fresh connection's slab is empty");

        Assert.IsTrue(core.TryStageTransmit(path, new byte[1180]));
        Assert.AreEqual(0, core.Buffers.CountForTest, "the staged buffer is held, not free");

        // Closing returns every staged buffer to the slab, which then trims to its floor. Neither the staged buffer nor
        // the release went through the shared pool, which is what took the send path off the allocator.
        core.Dispose();
        Assert.IsTrue(core.Buffers.CountForTest >= 1, "the closed connection kept the slot it released");
        Assert.IsTrue(core.Buffers.CountForTest <= 16, "and trimmed the rest");
    }

    [TestMethod]
    public void ASealedPacketBufferAndItsPayloadCopyBothComeFromTheSlab()
    {
        var cache = new QuicBufferCache();
        byte[] packet = cache.Rent(1400);
        byte[] copy = QuicPayloadCopies.Copy(cache, new byte[1000], out bool pooled);
        Assert.IsTrue(pooled);

        cache.Return(packet);
        QuicPlaintextSpans.FromCopy(copy, 1000, pooled).Release(cache);
        Assert.AreEqual(2, cache.CountForTest, "both slots are back in the slab, so neither reached the shared pool");
    }

    [TestMethod]
    public void AStreamSendBufferIsReusedAfterItIsReturned()
    {
        var cache = new QuicBufferCache();
        byte[] first = cache.RentStream(QuicBufferCache.StreamBytes);
        Assert.AreEqual(QuicBufferCache.StreamBytes, first.Length);
        Assert.IsTrue(first.Length < 85_000, "the stream slot stays on the small-object heap");
        Assert.AreEqual(0, cache.StreamPoolCountForTest);

        cache.ReturnStream(first);
        Assert.AreEqual(1, cache.StreamPoolCountForTest);

        byte[] second = cache.RentStream(QuicBufferCache.StreamBytes);
        Assert.AreSame(first, second, "a returned stream slot is handed straight back");
        Assert.AreEqual(0, cache.StreamPoolCountForTest);
    }

    [TestMethod]
    public void AStreamRentAboveTheSlotFallsBackToTheSharedPool()
    {
        var cache = new QuicBufferCache();
        byte[] oversized = cache.RentStream(QuicBufferCache.StreamBytes + 1);
        Assert.IsTrue(oversized.Length >= QuicBufferCache.StreamBytes + 1);
        Assert.AreNotEqual(QuicBufferCache.StreamBytes, oversized.Length);

        cache.ReturnStream(oversized);
        Assert.AreEqual(0, cache.StreamPoolCountForTest, "a non-slot buffer is not kept in the stream pool");
    }

    [TestMethod]
    public void TheStreamPoolKeepsOnlyItsSlotCountAndTrimsOnClose()
    {
        var cache = new QuicBufferCache();
        byte[][] held = new byte[16][];
        for (int i = 0; i < held.Length; i++)
        {
            held[i] = cache.RentStream(QuicBufferCache.StreamBytes);
        }

        for (int i = 0; i < held.Length; i++)
        {
            cache.ReturnStream(held[i]);
        }

        Assert.AreEqual(8, cache.StreamPoolCountForTest, "the stream pool keeps its bounded slot count");

        cache.Trim();
        Assert.AreEqual(0, cache.StreamPoolCountForTest, "a closed connection returns its stream slots");
    }

    [TestMethod]
    public void ANullStreamReturnIsIgnored()
    {
        var cache = new QuicBufferCache();
        cache.ReturnStream(null);
        Assert.AreEqual(0, cache.StreamPoolCountForTest);
    }

    [TestMethod]
    public void AnAdoptedStreamBlockReturnsToTheConnectionStreamPool()
    {
        var cache = new QuicBufferCache();
        var send = new QuicSendBuffer(cache);
        byte[] rented = cache.RentStream(QuicBufferCache.StreamBytes);
        send.Adopt(rented, 1024);
        Assert.AreEqual(1, send.PooledBlockCount);

        send.Discard();
        Assert.AreEqual(1, cache.StreamPoolCountForTest, "the adopted 64 KiB block went back to the stream pool");
    }

    [TestMethod]
    public void AnAdoptedStreamBlockThatFillsTheTailIsCopiedAndReturnedToTheStreamPool()
    {
        var cache = new QuicBufferCache();
        var send = new QuicSendBuffer(cache);
        send.Write(new byte[100]);
        byte[] rented = cache.RentStream(QuicBufferCache.StreamBytes);
        send.Adopt(rented, 1024);
        Assert.AreEqual(1, cache.StreamPoolCountForTest, "the tail had room, so the rented buffer was returned");
        Assert.AreEqual(2, send.PooledBlockCount, "the 1 KiB tail plus the 1 KiB overflow block");
    }

    [TestMethod]
    public void AFlowWithACacheReturnsItsAdoptedStreamBlockToTheStreamPool()
    {
        var cache = new QuicBufferCache();
        var flow = new QuicFlow(cache);
        flow.SetLocal(Parameters(1 << 20, 1 << 20, 1 << 20, 1 << 20, 1024, 1024), client: true);
        flow.SetPeer(Parameters(1 << 20, 1 << 20, 1 << 20, 1 << 20, 1024, 1024));
        Assert.IsTrue(flow.TryAllocateLocal(unidirectional: false, out ulong id));
        byte[] rented = cache.RentStream(QuicBufferCache.StreamBytes);
        Assert.AreEqual(1024, flow.QueueOwned(id, rented, 1024, out _));
        Assert.AreEqual(1, flow.TakeReady().Count);
        flow.Discard();
        Assert.AreEqual(1, cache.StreamPoolCountForTest, "the flow's send buffer returned the adopted block to the stream pool");
    }

    [TestMethod]
    public void AFlowWithACacheReturnsAnUnusableOwnedBufferToTheStreamPool()
    {
        var cache = new QuicBufferCache();
        var flow = new QuicFlow(cache);
        flow.SetLocal(Parameters(1 << 20, 1 << 20, 1 << 20, 1 << 20, 1024, 1024), client: true);
        flow.SetPeer(Parameters(1 << 20, 1 << 20, 1 << 20, 1 << 20, 1024, 1024));
        byte[] rented = cache.RentStream(QuicBufferCache.StreamBytes);
        Assert.AreEqual(0, flow.QueueOwned(0, rented, 0, out _));
        Assert.AreEqual(1, cache.StreamPoolCountForTest, "a refused owned buffer goes back to the stream pool");
    }

    [TestMethod]
    public void ADrainBufferIsReusedAfterItIsReturned()
    {
        var cache = new QuicBufferCache();
        byte[] first = cache.RentDrain();
        Assert.AreEqual(QuicBufferCache.DrainBytes, first.Length);
        Assert.IsTrue(first.Length < 85_000, "the drain slot stays on the small-object heap");
        Assert.AreEqual(0, cache.DrainPoolCountForTest);

        cache.ReturnDrain(first);
        Assert.AreEqual(1, cache.DrainPoolCountForTest);

        byte[] second = cache.RentDrain();
        Assert.AreSame(first, second, "a returned drain slot is handed straight back");
        Assert.AreEqual(0, cache.DrainPoolCountForTest);
    }

    [TestMethod]
    public void TheDrainPoolKeepsOnlyItsSlotCountAndTrimsOnClose()
    {
        var cache = new QuicBufferCache();
        byte[][] held = new byte[8][];
        for (int i = 0; i < held.Length; i++)
        {
            held[i] = cache.RentDrain();
        }

        for (int i = 0; i < held.Length; i++)
        {
            cache.ReturnDrain(held[i]);
        }

        Assert.AreEqual(4, cache.DrainPoolCountForTest, "the drain pool keeps its bounded slot count");

        cache.Trim();
        Assert.AreEqual(0, cache.DrainPoolCountForTest, "a closed connection returns its drain slots");
    }

    [TestMethod]
    public void ANonSlotDrainReturnIsNotKeptInTheDrainPool()
    {
        var cache = new QuicBufferCache();
        byte[] oversized = System.Buffers.ArrayPool<byte>.Shared.Rent(QuicBufferCache.DrainBytes + 1);
        cache.ReturnDrain(oversized);
        Assert.AreEqual(0, cache.DrainPoolCountForTest, "a non-slot buffer is not kept in the drain pool");
        cache.ReturnDrain(null);
        Assert.AreEqual(0, cache.DrainPoolCountForTest);
    }

    [TestMethod]
    public void AReceiveRingPreSizesItsBlockList()
    {
        var ring = new QuicReceiveRing();
        ring.Write(0, new byte[100]);
        Assert.AreEqual(16, ring.BlockListCapacityForTest, "the receive ring pre-sizes its block list like the send buffer");
    }

    [TestMethod]
    public void EverySendSlabBucketReusesReturnedArraysAndTrimsOnClose()
    {
        var cache = new QuicBufferCache();
        int[] sizes =
        [
            QuicBufferCache.SendSlabSmall,
            QuicBufferCache.SmallBytes,
            QuicBufferCache.SendSlabMid,
            QuicBufferCache.LargeBytes,
            QuicBufferCache.SendSlabLarge,
        ];

        var rented = new byte[sizes.Length][];
        for (int i = 0; i < sizes.Length; i++)
        {
            rented[i] = cache.RentSendSlab(sizes[i]);
            Assert.AreEqual(sizes[i], rented[i].Length);
            cache.ReturnSendSlab(rented[i]);
        }

        Assert.AreEqual(sizes.Length, cache.SendSlabCountForTest);

        for (int i = 0; i < sizes.Length; i++)
        {
            byte[] reused = cache.RentSendSlab(sizes[i]);
            Assert.AreSame(rented[i], reused, "bucket " + sizes[i] + " returned the same slab");
            cache.ReturnSendSlab(reused);
        }

        cache.Trim();
        Assert.AreEqual(0, cache.SendSlabCountForTest, "Trim clears all five send-slab pools");
    }

    [TestMethod]
    public void SendSlabHandlesNullNonSlabSizesAndPoolCap()
    {
        var cache = new QuicBufferCache();
        cache.ReturnSendSlab(null);
        Assert.AreEqual(0, cache.SendSlabCountForTest);

        byte[] foreign = cache.RentSendSlab(512);
        Assert.IsTrue(foreign.Length >= 512);
        cache.ReturnSendSlab(foreign);
        Assert.AreEqual(0, cache.SendSlabCountForTest, "non-slab sizes go back to the shared pool");

        byte[][] held = new byte[40][];
        for (int i = 0; i < held.Length; i++)
        {
            held[i] = cache.RentSendSlab(QuicBufferCache.SendSlabSmall);
        }

        for (int i = 0; i < held.Length; i++)
        {
            cache.ReturnSendSlab(held[i]);
        }

        Assert.AreEqual(32, cache.SendSlabCountForTest, "each send-slab bucket caps at 32 retained arrays");
    }

    private static QuicTransportParameters Parameters(
        ulong maxData, ulong bidiLocal, ulong bidiRemote, ulong uni, ulong maxBidi, ulong maxUni)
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
    }}
