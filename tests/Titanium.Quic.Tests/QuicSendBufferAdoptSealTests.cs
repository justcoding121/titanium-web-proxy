using System;
using System.Buffers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicSendBufferAdoptSealTests
{
    private const int RentSize = 64 * 1024;

    // A 65,531-byte frame leaves 5 bytes in a 64 KiB rent. Sealing the adopted block at the frame length means the
    // next adopt starts exactly at the block end and takes the fast path instead of copying into the phantom tail.
    private const int FrameLength = RentSize - 5;

    [TestMethod]
    public void TwoConsecutiveAdoptsOfANearlyFullRentKeepBothRentedArraysWithoutCopying()
    {
        var send = new QuicSendBuffer();
        byte[] first = ArrayPool<byte>.Shared.Rent(RentSize);
        byte[] second = ArrayPool<byte>.Shared.Rent(RentSize);
        try
        {
            first[0] = 0x11;
            first[FrameLength - 1] = 0x22;
            second[0] = 0x33;
            second[FrameLength - 1] = 0x44;

            send.Adopt(first, FrameLength);
            send.Adopt(second, FrameLength);

            Assert.AreEqual(2, send.PooledBlockCount, "the second adopt must add a block, not copy into the first");
            Assert.AreEqual(FrameLength, send.FirstCapacity, "the first block is sealed at the frame length");
            Assert.AreEqual(FrameLength, send.TailCapacity, "the second block is sealed at the frame length");
            Assert.AreEqual(2L * FrameLength, send.End);

            (byte[] secondArray, int secondOffset) = send.PayloadSpan(FrameLength);
            Assert.AreSame(second, secondArray, "the second adopt must own its rented array, not a fresh 16 KiB slab");
            Assert.AreEqual(0, secondOffset);
            Assert.AreEqual(0x33, send.Read(FrameLength, 1)[0]);
            Assert.AreEqual(0x44, send.Read(2 * FrameLength - 1, 1)[0]);

            // A later write must not reuse the adopted capacity as a slab size.
            send.Write(new byte[100]);
            Assert.AreEqual(QuicSendBuffer.BlockSize, send.TailCapacity, "the next slab is capped at BlockSize");
        }
        finally
        {
            send.Discard();
        }
    }

    [TestMethod]
    public void ReadPayloadSpanAndUntilBlockEndResolveBothAdoptedBlocksAtTheirBoundaries()
    {
        var send = new QuicSendBuffer();
        byte[] first = ArrayPool<byte>.Shared.Rent(RentSize);
        byte[] second = ArrayPool<byte>.Shared.Rent(RentSize);
        try
        {
            first[0] = 0x01;
            first[FrameLength - 1] = 0x02;
            second[0] = 0x03;
            second[FrameLength - 1] = 0x04;

            send.Adopt(first, FrameLength);
            send.Adopt(second, FrameLength);

            Assert.AreEqual(0x01, send.Read(0, 1)[0]);
            Assert.AreEqual(0x02, send.Read(FrameLength - 1, 1)[0]);
            Assert.AreEqual(0x03, send.Read(FrameLength, 1)[0]);
            Assert.AreEqual(0x04, send.Read(2 * FrameLength - 1, 1)[0]);

            Assert.AreEqual(FrameLength, send.UntilBlockEnd(0));
            Assert.AreEqual(1, send.UntilBlockEnd(FrameLength - 1));
            Assert.AreEqual(FrameLength, send.UntilBlockEnd(FrameLength));
            Assert.AreEqual(1, send.UntilBlockEnd(2 * FrameLength - 1));

            (byte[] array, int offset) = send.PayloadSpan(0);
            Assert.AreSame(first, array);
            Assert.AreEqual(0, offset);

            (array, offset) = send.PayloadSpan(FrameLength - 1);
            Assert.AreSame(first, array);
            Assert.AreEqual(FrameLength - 1, offset);

            (array, offset) = send.PayloadSpan(FrameLength);
            Assert.AreSame(second, array);
            Assert.AreEqual(0, offset);

            (array, offset) = send.PayloadSpan(2 * FrameLength - 1);
            Assert.AreSame(second, array);
            Assert.AreEqual(FrameLength - 1, offset);
        }
        finally
        {
            send.Discard();
        }
    }

    [TestMethod]
    public void CollectReturnsEachAdoptedBlockAsFramingReachesItsEnd()
    {
        var send = new QuicSendBuffer();
        byte[] first = ArrayPool<byte>.Shared.Rent(RentSize);
        byte[] second = ArrayPool<byte>.Shared.Rent(RentSize);
        try
        {
            send.Adopt(first, FrameLength);
            send.Adopt(second, FrameLength);
            send.Credit(2 * FrameLength);

            send.Frame(FrameLength);
            send.Collect();
            Assert.AreEqual(1, send.PooledBlockCount, "the first block is collected once framing reaches its end");
            Assert.AreSame(second, send.PayloadSpan(FrameLength).Array);

            send.Frame(FrameLength);
            send.Collect();
            Assert.AreEqual(0, send.PooledBlockCount, "the second block is collected once framing reaches the end");
        }
        finally
        {
            send.Discard();
        }
    }

    [TestMethod]
    public void RetainAndReleaseKeepAdoptedBlocksAliveForRetransmitReads()
    {
        var send = new QuicSendBuffer();
        byte[] first = ArrayPool<byte>.Shared.Rent(RentSize);
        byte[] second = ArrayPool<byte>.Shared.Rent(RentSize);
        try
        {
            first[0] = 0x51;
            second[0] = 0x52;
            send.Adopt(first, FrameLength);
            send.Adopt(second, FrameLength);

            send.Retain(0, 1);
            send.Retain(FrameLength, 1);
            Assert.IsTrue(send.HasReferences);

            send.Credit(2 * FrameLength);
            send.Frame(2 * FrameLength);
            send.Collect();
            Assert.AreEqual(2, send.PooledBlockCount, "referenced blocks stay pooled after framing");

            (byte[] array, int offset) = send.PayloadSpan(0);
            Assert.AreSame(first, array);
            Assert.AreEqual(0, offset);
            Assert.AreEqual(0x51, array[offset]);

            (array, offset) = send.PayloadSpan(FrameLength);
            Assert.AreSame(second, array);
            Assert.AreEqual(0, offset);
            Assert.AreEqual(0x52, array[offset]);

            send.Release(0, 1);
            send.Release(FrameLength, 1);
            Assert.IsFalse(send.HasReferences);
            send.Collect();
            Assert.AreEqual(0, send.PooledBlockCount, "both blocks return once the last reference drops");
        }
        finally
        {
            send.Discard();
        }
    }

    [TestMethod]
    public void DiscardKeepsAReferencedAdoptedBlockUntilRelease()
    {
        var send = new QuicSendBuffer();
        byte[] first = ArrayPool<byte>.Shared.Rent(RentSize);
        byte[] second = ArrayPool<byte>.Shared.Rent(RentSize);
        try
        {
            send.Adopt(first, FrameLength);
            send.Adopt(second, FrameLength);
            send.Retain(FrameLength, 1);

            send.Discard();
            Assert.AreEqual(1, send.PooledBlockCount, "the unreferenced block returns, the referenced one waits");
            Assert.AreSame(second, send.PayloadSpan(FrameLength).Array);

            send.Release(FrameLength, 1);
            Assert.AreEqual(0, send.PooledBlockCount, "the discarded block returns when its last reference drops");
        }
        finally
        {
            send.Discard();
        }
    }

    [TestMethod]
    public void SlabSizeClampsAnAdoptedCapacityToBlockSize()
    {
        Assert.AreEqual(QuicSendBuffer.BlockSize, QuicSendBuffer.SlabSize(100, FrameLength, 0));
        Assert.AreEqual(QuicSendBuffer.BlockSize, QuicSendBuffer.SlabSize(100, FrameLength, 100));
        Assert.AreEqual(QuicSendBuffer.BlockSize, QuicSendBuffer.SlabSize(QuicSendBuffer.BlockSize, FrameLength, 0));
    }

    [TestMethod]
    public void SequentialUntilBlockEndWalksForwardThenCollectKeepsTheActiveBlockOnTheLiveTail()
    {
        var send = new QuicSendBuffer();
        try
        {
            byte[] payload = new byte[QuicSendBuffer.BlockSize + 80];
            for (int i = 0; i < payload.Length; i++)
            {
                payload[i] = (byte)(i * 3);
            }

            send.Write(payload);
            Assert.IsTrue(send.PooledBlockCount >= 2, "the write must span at least two slabs");

            Assert.AreEqual(QuicSendBuffer.BlockSize, send.UntilBlockEnd(0));
            Assert.AreEqual(1, send.UntilBlockEnd(QuicSendBuffer.BlockSize - 1));
            Assert.AreEqual(send.UntilBlockEnd(QuicSendBuffer.BlockSize), send.PayloadView(QuicSendBuffer.BlockSize, out byte[] second, out int secondOffset));
            Assert.AreEqual(payload[QuicSendBuffer.BlockSize], second[secondOffset]);
            Assert.AreEqual(payload[^1], send.Read(payload.Length - 1, 1)[0]);

            // A reverse lookup still resolves the first slab after the active block sat on the tail.
            Assert.AreEqual(payload[0], send.Read(0, 1)[0]);
            Assert.AreEqual(QuicSendBuffer.BlockSize, send.UntilBlockEnd(0));

            send.Credit(payload.Length);
            send.Frame(QuicSendBuffer.BlockSize);
            send.Collect();
            Assert.AreEqual(1, send.PooledBlockCount);
            Assert.AreEqual(80, send.UntilBlockEnd(QuicSendBuffer.BlockSize));
            Assert.AreEqual(payload[QuicSendBuffer.BlockSize], send.Read(QuicSendBuffer.BlockSize, 1)[0]);

            send.Frame(80);
            send.Collect();
            Assert.AreEqual(0, send.PooledBlockCount);
        }
        finally
        {
            send.Discard();
        }
    }

    [TestMethod]
    public void HeaderBytesAndCopyFollowTheCachedActiveBlockAcrossARewind()
    {
        var send = new QuicSendBuffer();
        try
        {
            byte[] payload = new byte[QuicSendBuffer.BlockSize + 40];
            send.Write(payload);
            send.Credit(payload.Length);
            send.Frame(20);
            send.Rewind(0);

            long headers = send.HeaderBytes(0, 0, payload.Length);
            Assert.IsTrue(headers > 0);
            Assert.AreEqual(payload.Length, send.CopyTo(0, new byte[payload.Length]));
            Assert.AreEqual(QuicSendBuffer.BlockSize, send.UntilBlockEnd(0));
            Assert.AreEqual(40, send.UntilBlockEnd(QuicSendBuffer.BlockSize));
        }
        finally
        {
            send.Discard();
        }
    }

    [TestMethod]
    public void RetainAndReleaseRangeStayOnOneBlockWhenTheSpanDoesNotCrossABoundary()
    {
        var send = new QuicSendBuffer();
        try
        {
            byte[] payload = new byte[QuicSendBuffer.BlockSize + 40];
            send.Write(payload);
            send.RetainRange(10, 20);
            send.RetainRange(QuicSendBuffer.BlockSize, 8);
            Assert.IsTrue(send.HasReferences);
            send.ReleaseRange(10, 20);
            send.ReleaseRange(QuicSendBuffer.BlockSize, 8);
            Assert.IsFalse(send.HasReferences);
        }
        finally
        {
            send.Discard();
        }
    }

    [TestMethod]
    public void UntilBlockEndGrowsWhenTheActiveTailReceivesMoreBytes()
    {
        var send = new QuicSendBuffer();
        try
        {
            send.Write(new byte[100]);
            Assert.AreEqual(100, send.UntilBlockEnd(0));
            Assert.AreEqual(40, send.UntilBlockEnd(60));
            send.Write(new byte[50]);
            Assert.AreEqual(150, send.UntilBlockEnd(0), "a later write into the same block must refresh the cached end");
            Assert.AreEqual(90, send.UntilBlockEnd(60));
            Assert.AreEqual(150, send.PayloadView(0, out _, out _));
        }
        finally
        {
            send.Discard();
        }
    }
}
