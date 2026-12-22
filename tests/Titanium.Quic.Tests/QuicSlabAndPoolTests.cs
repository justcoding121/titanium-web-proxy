using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicSlabAndPoolTests
{
    [TestMethod]
    public void ASmallWriteRentsOneKibibyteAndABulkWriteGrowsToSixteen()
    {
        var send = new QuicSendBuffer();
        byte[] tiny = new byte[100];
        tiny[10] = 0x3C;
        send.Write(tiny);
        Assert.AreEqual(1024, send.FirstCapacity);
        Assert.AreEqual(1, send.PooledBlockCount);

        send.Write(new byte[2000]);
        Assert.AreEqual(4096, send.TailCapacity);

        byte[] bulk = new byte[20 * 1024];
        bulk[^1] = 0x5A;
        send.Write(bulk);
        Assert.AreEqual(QuicSendBuffer.BlockSize, send.TailCapacity);
        int last = 100 + 2000 + bulk.Length - 1;
        Assert.AreEqual(0x3C, send.Read(10, 1)[0]);
        Assert.AreEqual(0x5A, send.Read(last, 1)[0]);

        var ring = new QuicReceiveRing();
        ring.Write(0, tiny);
        Assert.AreEqual(1024, ring.FirstCapacity);
        ring.Write(100, new byte[2000]);
        Assert.AreEqual(4096, ring.TailCapacity);
        byte[] got = new byte[1];
        Assert.AreEqual(1, ring.CopyTo(10, got));
        Assert.AreEqual(0x3C, got[0]);
    }

    [TestMethod]
    public void CompletedClientBidiShellsReuseAndOutOfOrderStillReassembles()
    {
        var flow = new QuicFlow();
        flow.SetLocal(Parameters(1 << 20, 1 << 20, 1 << 20, 1 << 20, 1024, 1024), client: true);
        flow.SetPeer(Parameters(1 << 20, 1 << 20, 1 << 20, 1 << 20, 1024, 1024));

        Assert.IsTrue(flow.TryAllocateLocal(unidirectional: false, out ulong first));
        Assert.AreEqual(4, flow.Queue(first, [1, 2, 3, 4], out _));
        Assert.AreEqual(1, flow.TakeReady().Count);
        flow.NoteLocalSendClosed(first);
        Assert.IsTrue(flow.AcceptStream(first, 0, [9, 8], out _, fin: true));
        byte[] reply = new byte[2];
        Assert.AreEqual(2, flow.CopyDelivered(first, 0, reply));
        flow.TryExtendReadWindow(first, 2, out _, out _);
        Assert.AreEqual(1, flow.PooledClientBidiShells);

        Assert.IsTrue(flow.TryAllocateLocal(unidirectional: false, out ulong second));
        Assert.AreEqual(0, flow.PooledClientBidiShells);
        Assert.AreEqual(1, flow.Queue(second, [7], out _));
        IReadOnlyList<Outgoing> ready = flow.TakeReady();
        Assert.AreEqual(1, ready.Count);
        Assert.AreEqual(1, ready[0].Length);

        Assert.IsTrue(flow.TryAllocateLocal(unidirectional: false, out ulong gap));
        Assert.IsTrue(flow.AcceptStream(gap, 2, [3, 4], out _, fin: false));
        byte[] joined = new byte[4];
        Assert.AreEqual(0, flow.CopyDelivered(gap, 0, joined));
        Assert.IsTrue(flow.AcceptStream(gap, 0, [1, 2], out _, fin: false));
        Assert.AreEqual(4, flow.CopyDelivered(gap, 0, joined));
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4 }, joined);
        Assert.IsTrue(flow.AcceptStream(gap, 4, [], out _, fin: true));
    }

    [TestMethod]
    public void SlabRentReturnsBufferAtLeastRequestedLengthAndStaysSoh()
    {
        var slab = new ShortHeaderDatagramSlab();
        int[] lengths = [1, 100, 1500, 2048, 2049, 4096, 5000, 16384, 20000, 65536];
        foreach (int length in lengths)
        {
            byte[] buffer = slab.Rent(length);
            Assert.IsTrue(buffer.Length >= length, $"Rent({length}) returned {buffer.Length}");
            Assert.IsTrue(buffer.Length <= 65536, $"Rent({length}) returned LOH buffer {buffer.Length}");
            slab.Return(buffer);
        }
    }

    [TestMethod]
    public void SlabReturnMakesBufferAvailableForLaterRent()
    {
        var slab = new ShortHeaderDatagramSlab();
        byte[] first = slab.Rent(100);
        Assert.AreEqual(0, slab.PooledCount);
        slab.Return(first);
        Assert.AreEqual(1, slab.PooledCount);
        byte[] second = slab.Rent(100);
        Assert.AreSame(first, second);
        Assert.AreEqual(0, slab.PooledCount);
    }

    [TestMethod]
    public void SlabIsBoundedAndFallsBackToArrayPoolWhenFull()
    {
        var slab = new ShortHeaderDatagramSlab();
        var buffers = new byte[ShortHeaderDatagramSlab.MaxPerClass][];
        for (int i = 0; i < buffers.Length; i++)
        {
            buffers[i] = slab.Rent(100);
        }

        // Rent one more while the slab is empty; it comes from ArrayPool.
        byte[] extra = slab.Rent(100);

        for (int i = 0; i < buffers.Length; i++)
        {
            slab.Return(buffers[i]);
        }

        Assert.AreEqual(ShortHeaderDatagramSlab.MaxPerClass, slab.PooledCount);

        // Returning the extra buffer while the class is full must fall back to ArrayPool.
        slab.Return(extra);
        Assert.AreEqual(ShortHeaderDatagramSlab.MaxPerClass, slab.PooledCount);
    }

    [TestMethod]
    public void SlabConcurrentRentReturnIsSafe()
    {
        var slab = new ShortHeaderDatagramSlab();
        Parallel.For(0, 8, _ =>
        {
            for (int i = 0; i < 2000; i++)
            {
                int length = (i % 5) switch
                {
                    0 => 100,
                    1 => 2000,
                    2 => 5000,
                    3 => 20000,
                    _ => 60000,
                };
                byte[] buffer = slab.Rent(length);
                Assert.IsTrue(buffer.Length >= length);
                buffer[0] = 0x5A;
                slab.Return(buffer);
            }
        });
    }
    [TestMethod]
    public async Task ShortHeaderQueueTakeBatchPreservesOrderAndReleaseBatchReleasesEachSlotOnce()
    {
        var queue = new ManagedQuicListener.ShortHeaderQueue();
        // Keep Post from scheduling a background drain so the test owns the queue items.
        typeof(ManagedQuicListener.ShortHeaderQueue)
            .GetField("_running", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(queue, true);

        const int count = 5;
        for (int i = 0; i < count; i++)
        {
            Assert.IsTrue(await queue.ReserveAsync(CancellationToken.None));
            queue.Post(new byte[] { (byte)i, 0xAA }, 2);
        }

        Assert.AreEqual(count, queue._reserved);

        int max = queue.Batch.Length;
        var batch = new byte[max][];
        var lengths = new int[max];
        Assert.AreEqual(3, queue.TakeBatch(batch, lengths, 3));
        for (int i = 0; i < 3; i++)
        {
            Assert.AreEqual(i, batch[i][0], "FIFO order at " + i);
            Assert.AreEqual(2, lengths[i]);
        }

        // Taking does not release the slot; the drain still owns it until it finishes the batch.
        Assert.AreEqual(count, queue._reserved);

        queue.ReleaseBatch(3);
        Assert.AreEqual(2, queue._reserved);

        Assert.AreEqual(2, queue.TakeBatch(batch, lengths, max));
        Assert.AreEqual(3, batch[0][0]);
        Assert.AreEqual(4, batch[1][0]);
        Assert.AreEqual(0, queue.TakeBatch(batch, lengths, max));

        queue.ReleaseBatch(2);
        Assert.AreEqual(0, queue._reserved);

        // A zero-count release is a no-op and must not underflow the reservation count.
        queue.ReleaseBatch(0);
        Assert.AreEqual(0, queue._reserved);
    }

    [TestMethod]
    public async Task ShortHeaderQueueReleaseBatchWakesWaitersInFifoOrder()
    {
        var queue = new ManagedQuicListener.ShortHeaderQueue();
        typeof(ManagedQuicListener.ShortHeaderQueue)
            .GetField("_running", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(queue, true);

        for (int i = 0; i < ManagedQuicListener.ShortHeaderQueue.Capacity; i++)
        {
            Assert.IsTrue(await queue.ReserveAsync(CancellationToken.None));
        }

        ValueTask<bool> first = queue.ReserveAsync(CancellationToken.None);
        ValueTask<bool> second = queue.ReserveAsync(CancellationToken.None);
        Assert.IsFalse(first.IsCompleted, "the queue is at capacity, so the first waiter must park");
        Assert.IsFalse(second.IsCompleted, "the queue is at capacity, so the second waiter must park");

        queue.ReleaseBatch(2);
        Assert.IsTrue(await first);
        Assert.IsTrue(await second);
        Assert.AreEqual(ManagedQuicListener.ShortHeaderQueue.Capacity, queue._reserved);

        queue.ReleaseBatch(2);
        Assert.AreEqual(ManagedQuicListener.ShortHeaderQueue.Capacity - 2, queue._reserved);
    }

    private static void PostRented(ManagedQuicListener.ShortHeaderQueue queue)
    {
        byte[] buffer = queue.Slab.Rent(2);
        buffer[0] = 0x01;
        buffer[1] = 0x02;
        queue.Post(buffer, 2);
    }

    [TestMethod]
    public async Task ShortHeaderQueueShortDrainStaysOnThreadPool()
    {
        var queue = new ManagedQuicListener.ShortHeaderQueue();
        try
        {
            Assert.IsTrue(await queue.ReserveAsync(CancellationToken.None));
            PostRented(queue);

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (queue._reserved != 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10);
            }

            Assert.AreEqual(0, queue._reserved, "the thread-pool drain completed and released the slot");
            Assert.AreEqual(0, queue.DrainRunsForTest, "a short drain never wakes the receive reactor");
            Assert.AreEqual(0, queue.DrainThreadIdForTest, "a short drain never starts the receive reactor thread");
        }
        finally
        {
            queue.Close();
        }
    }

    [TestMethod]
    public async Task ShortHeaderQueueRequestsReactorHandoffOnlyPastThreshold()
    {
        var queue = new ManagedQuicListener.ShortHeaderQueue();
        try
        {
            typeof(ManagedQuicListener.ShortHeaderQueue)
                .GetField("_running", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(queue, true);

            for (int i = 0; i < ManagedQuicListener.ShortHeaderQueue.ReactorQueueThreshold; i++)
            {
                Assert.IsTrue(await queue.ReserveAsync(CancellationToken.None));
                PostRented(queue);
            }

            Assert.IsFalse(queue.TryHandoffToReactor(), "a queue at the threshold stays on the thread pool");

            Assert.IsTrue(await queue.ReserveAsync(CancellationToken.None));
            PostRented(queue);

            Assert.IsTrue(queue.TryHandoffToReactor(), "a queue past the threshold hands off to the reactor");
            Assert.IsTrue(queue.DrainOnReactor);
            Assert.IsFalse(queue.TryHandoffToReactor(), "the handoff is claimed once");
        }
        finally
        {
            queue.Close();
        }
    }

    [TestMethod]
    public async Task ShortHeaderQueueLongDrainRunsOnItsOwnReactorThread()
    {
        var queue = new ManagedQuicListener.ShortHeaderQueue();
        try
        {
            var running = typeof(ManagedQuicListener.ShortHeaderQueue)
                .GetField("_running", BindingFlags.Instance | BindingFlags.NonPublic)!;
            running.SetValue(queue, true);

            for (int i = 0; i <= ManagedQuicListener.ShortHeaderQueue.ReactorQueueThreshold; i++)
            {
                Assert.IsTrue(await queue.ReserveAsync(CancellationToken.None));
                PostRented(queue);
            }

            // Release the drain slot so the next Post starts a drain with the backlog already past the threshold.
            running.SetValue(queue, false);
            Assert.IsTrue(await queue.ReserveAsync(CancellationToken.None));
            PostRented(queue);

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (queue.DrainRunsForTest == 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10);
            }

            Assert.IsTrue(queue.DrainRunsForTest > 0, "the receive reactor ran the long drain");
            Assert.IsTrue(queue.DrainThreadIdForTest > 0, "the receive reactor recorded its managed thread id");
            Assert.AreNotEqual(
                Environment.CurrentManagedThreadId,
                queue.DrainThreadIdForTest,
                "the long drain runs on its own dedicated thread, not the caller or the thread pool");
        }
        finally
        {
            queue.Close();
        }
    }

    [TestMethod]
    public void ShortHeaderQueueNoteDrainDatagramsPrefersReactorOnlyPastThreshold()
    {
        var queue = new ManagedQuicListener.ShortHeaderQueue();
        try
        {
            queue.NoteDrainDatagrams(ManagedQuicListener.ShortHeaderQueue.ReactorDrainThreshold);
            Assert.IsFalse(queue.PrefersReactorForTest, "a drain at the threshold stays on the thread pool");

            queue.NoteDrainDatagrams(1);
            Assert.IsTrue(queue.PrefersReactorForTest, "a drain past the threshold prefers the reactor");
        }
        finally
        {
            queue.Close();
        }
    }

    [TestMethod]
    public async Task ShortHeaderQueuePreferReactorStartsNextDrainOnReactor()
    {
        var queue = new ManagedQuicListener.ShortHeaderQueue();
        try
        {
            var running = typeof(ManagedQuicListener.ShortHeaderQueue)
                .GetField("_running", BindingFlags.Instance | BindingFlags.NonPublic)!;
            running.SetValue(queue, true);

            Assert.IsTrue(await queue.ReserveAsync(CancellationToken.None));
            PostRented(queue);
            Assert.IsFalse(queue.PrefersReactorForTest, "a single datagram does not prefer the reactor");

            queue.PreferReactor();
            Assert.IsTrue(queue.PrefersReactorForTest, "a long drain marks the connection as preferring the reactor");

            running.SetValue(queue, false);
            Assert.IsTrue(await queue.ReserveAsync(CancellationToken.None));
            PostRented(queue);

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (queue.DrainRunsForTest == 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10);
            }

            Assert.IsTrue(queue.DrainRunsForTest > 0, "the next drain ran on the receive reactor");
            Assert.IsTrue(queue.DrainThreadIdForTest > 0, "the receive reactor recorded its managed thread id");
        }
        finally
        {
            queue.Close();
        }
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
    }
}
