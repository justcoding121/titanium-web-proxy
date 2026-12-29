using System;
using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic.UdpOffload;

namespace Titanium.Quic.Tests;

/// <summary>
///     The batch-read pool behind the Linux UDP offload. One batch is 32 pinned 64 KiB slabs (2 MiB), so an unbounded pool is
///     how an idle HTTP/3 listener that saw one burst kept tens of MiB of pinned memory for the life of the process.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class UdpOffloadBatchPoolTests
{
    [TestCleanup]
    public void Cleanup() => UdpOffloadBatch.ReleaseIdleBatches();

    [TestMethod]
    public void ThePoolNeverHoldsMoreBatchesThanItsCap()
    {
        // Bug class: the slots array was 32 wide, so a process could pin 64 MiB of slabs with no traffic to justify it. The
        // pool is now bounded to the readers that can be draining at once.
        int maxPooledBatches = UdpOffloadBatch.MaxPooledBatches;
        Assert.AreEqual(8, maxPooledBatches);

        var rented = new LinuxUdp.ReceiveBatch[UdpOffloadBatch.MaxPooledBatches + 4];
        try
        {
            for (int i = 0; i < rented.Length; i++)
            {
                rented[i] = UdpOffloadBatch.RentReceiveBatch();
            }

            for (int i = 0; i < rented.Length; i++)
            {
                UdpOffloadBatch.ReturnReceiveBatch(rented[i]);
                rented[i] = null!;
            }

            Assert.AreEqual(UdpOffloadBatch.MaxPooledBatches, UdpOffloadBatch.PooledBatchCount,
                "a batch beyond the cap is left to the collector, not kept pinned");
        }
        finally
        {
            foreach (LinuxUdp.ReceiveBatch? batch in rented)
            {
                if (batch is not null)
                {
                    UdpOffloadBatch.ReturnReceiveBatch(batch);
                }
            }
        }
    }

    [TestMethod]
    public void AReturnedBatchIsHandedOutAgainBeforeAFreshOneIsAllocated()
    {
        LinuxUdp.ReceiveBatch first = UdpOffloadBatch.RentReceiveBatch();
        UdpOffloadBatch.ReturnReceiveBatch(first);
        Assert.AreEqual(1, UdpOffloadBatch.PooledBatchCount);

        LinuxUdp.ReceiveBatch again = UdpOffloadBatch.RentReceiveBatch();
        Assert.AreSame(first, again, "the pool must hand back the idle batch rather than allocate a new 2 MiB of slabs");
        Assert.AreEqual(0, UdpOffloadBatch.PooledBatchCount);
    }

    [TestMethod]
    public void ReleaseIdleBatchesDropsEveryPinnedSlabAndReportsHowMany()
    {
        // A stopping listener calls this: nothing will read its socket again, so the slabs behind the idle batches must go.
        var rented = new LinuxUdp.ReceiveBatch[3];
        for (int i = 0; i < rented.Length; i++)
        {
            rented[i] = UdpOffloadBatch.RentReceiveBatch();
        }

        foreach (LinuxUdp.ReceiveBatch batch in rented)
        {
            UdpOffloadBatch.ReturnReceiveBatch(batch);
        }

        Assert.AreEqual(rented.Length, UdpOffloadBatch.PooledBatchCount);
        Assert.AreEqual(rented.Length, UdpOffloadBatch.ReleaseIdleBatches());
        Assert.AreEqual(0, UdpOffloadBatch.PooledBatchCount);
        Assert.AreEqual(0, UdpOffloadBatch.ReleaseIdleBatches(), "a second release has nothing left to drop");
    }

    [TestMethod]
    public void ARentAfterAReleaseAllocatesAgain()
    {
        UdpOffloadBatch.ReturnReceiveBatch(UdpOffloadBatch.RentReceiveBatch());
        Assert.AreEqual(1, UdpOffloadBatch.PooledBatchCount);

        UdpOffloadBatch.ReleaseIdleBatches();

        LinuxUdp.ReceiveBatch fresh = UdpOffloadBatch.RentReceiveBatch();
        Assert.IsNotNull(fresh);
        Assert.AreEqual(0, UdpOffloadBatch.PooledBatchCount);
    }

    [TestMethod]
    public void RentStaysInsideTheNarrowedSlotWindow()
    {
        // A caller that knows only two readers are draining looks at two slots. Anything idle past that window is not
        // visible to it, so it allocates rather than searching the whole pool.
        LinuxUdp.ReceiveBatch parked = UdpOffloadBatch.RentReceiveBatch();
        UdpOffloadBatch.ReturnReceiveBatch(parked);
        Assert.AreEqual(1, UdpOffloadBatch.PooledBatchCount);

        LinuxUdp.ReceiveBatch narrowed = UdpOffloadBatch.RentReceiveBatch(liveReaders: 0);
        Assert.AreSame(parked, narrowed, "a non-positive reader count is clamped to one slot, not to zero");

        UdpOffloadBatch.ReturnReceiveBatch(narrowed);
        LinuxUdp.ReceiveBatch wide = UdpOffloadBatch.RentReceiveBatch(liveReaders: 64);
        Assert.AreSame(narrowed, wide, "a reader count past the cap is clamped to the pool, not past it");
        UdpOffloadBatch.ReturnReceiveBatch(wide);
    }

    [TestMethod]
    public void EveryBatchSlotStaysAtOrBelowTheSmallObjectHeapThreshold()
    {
        // Each batch slot is one pinned slab. A 64 KiB slot is the largest that stays off the large-object heap: raising it
        // for a jumbo datagram would put every batch on the LOH instead.
        int sliceBytes = LinuxUdp.ReceiveBatch.SliceBytes;
        int capacity = LinuxUdp.ReceiveBatch.Capacity;
        Assert.AreEqual(65_536, sliceBytes);
        Assert.IsTrue(sliceBytes <= 65_536,
            "a batch slot above 64 KiB would land on the large-object heap");
        Assert.AreEqual(32, capacity);
    }

    [TestMethod]
    public void APooledBatchIsOneSmallObjectAllocationPerSlot()
    {
        // The slab count times the slot size is what one batch costs; keeping the per-slot array separate is what stops the
        // batch itself from being one 2 MiB large-object allocation.
        var field = typeof(LinuxUdp.ReceiveBatch).GetField("_slots", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(field, "the batch stores its slabs as a per-slot array");
        Assert.AreEqual(typeof(byte[][]), field!.FieldType);
    }
}
