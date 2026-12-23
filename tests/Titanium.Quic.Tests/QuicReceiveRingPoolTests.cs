using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicReceiveRingPoolTests
{
    [TestMethod]
    public void ResetStateKeepsTheRentedBlockArrayForReuse()
    {
        var ring = new QuicReceiveRing();
        int capacity = ring.BlockListCapacityForTest;
        Assert.IsTrue(capacity >= 16, $"expected at least 16, got {capacity}");

        ring.Write(0, new byte[100]);
        Assert.AreEqual(1, ring.PooledBlockCount);
        ring.ResetState();
        Assert.AreEqual(0, ring.PooledBlockCount);
        Assert.AreEqual(capacity, ring.BlockListCapacityForTest, "recycling must keep the block array");

        ring.Write(0, new byte[100]);
        Assert.AreEqual(1, ring.PooledBlockCount);
        Assert.AreEqual(capacity, ring.BlockListCapacityForTest);
    }

    [TestMethod]
    public void ReturnArrayReleasesTheBlockArrayAndTheRingStillWorks()
    {
        var ring = new QuicReceiveRing();
        ring.Write(0, new byte[100]);
        ring.ReturnArray();
        Assert.AreEqual(0, ring.PooledBlockCount);
        Assert.AreEqual(0, ring.BlockListCapacityForTest);

        // A retired ring is never reused, but a stray write must not corrupt the pool.
        ring.Write(0, new byte[100]);
        Assert.AreEqual(1, ring.PooledBlockCount);
        Assert.IsTrue(ring.BlockListCapacityForTest >= 16);
    }

    [TestMethod]
    public void BlockArrayGrowsWhenMoreBlocksAreNeeded()
    {
        var ring = new QuicReceiveRing();
        int initial = ring.BlockListCapacityForTest;
        int step = QuicSendBuffer.BlockSize + 1;
        for (int i = 0; i < initial + 4; i++)
        {
            ring.Write(i * (long)step, new byte[16]);
        }

        Assert.IsTrue(ring.PooledBlockCount > initial, $"expected growth past {initial}, got {ring.PooledBlockCount}");
        Assert.IsTrue(ring.BlockListCapacityForTest >= ring.PooledBlockCount);
    }
}
