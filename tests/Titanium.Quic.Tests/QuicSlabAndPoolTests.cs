using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Security;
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
        List<Outgoing> ready = flow.TakeReady();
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
        var buffers = new byte[ShortHeaderDatagramSlab.MaxSmall][];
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

        Assert.AreEqual(ShortHeaderDatagramSlab.MaxSmall, slab.PooledCount);

        // Returning the extra buffer while the class is full must fall back to ArrayPool.
        slab.Return(extra);
        Assert.AreEqual(ShortHeaderDatagramSlab.MaxSmall, slab.PooledCount);
    }

    [TestMethod]
    public void SlabKeepsAWholeQueueBurstForReuse()
    {
        var slab = new ShortHeaderDatagramSlab();
        int burst = ManagedQuicListener.ShortHeaderQueue.Capacity;
        var buffers = new byte[burst][];
        for (int i = 0; i < burst; i++)
        {
            buffers[i] = slab.Rent(1500);
        }

        for (int i = 0; i < burst; i++)
        {
            slab.Return(buffers[i]);
        }

        int maxSmall = ShortHeaderDatagramSlab.MaxSmall;
        Assert.AreEqual(256, maxSmall);
        Assert.AreEqual(
            ShortHeaderDatagramSlab.MaxSmall,
            slab.PooledCount,
            "slab dropped small datagram buffers below the 256-slot class cap");
        var reused = new HashSet<byte[]>();
        for (int i = 0; i < ShortHeaderDatagramSlab.MaxSmall; i++)
        {
            reused.Add(slab.Rent(1500));
        }

        Assert.AreEqual(0, slab.PooledCount, "slab still holds buffers after renting a full small-class burst");
        Assert.AreEqual(
            ShortHeaderDatagramSlab.MaxSmall,
            reused.Count,
            "a full small-class burst did not come from the slab's own buffers");
    }

    [TestMethod]
    [DataRow(4096)]
    [DataRow(16384)]
    [DataRow(65536)]
    public void SlabKeepsOnlyAFewLargeBuffers(int size)
    {
        var slab = new ShortHeaderDatagramSlab();
        var buffers = new byte[ManagedQuicListener.ShortHeaderQueue.Capacity][];
        for (int i = 0; i < buffers.Length; i++)
        {
            buffers[i] = slab.Rent(size);
        }

        for (int i = 0; i < buffers.Length; i++)
        {
            slab.Return(buffers[i]);
        }

        Assert.AreEqual(64, slab.PooledCount, "a burst of large datagrams must not stay with the connection");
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
    public void ShortHeaderQueueTakeBatchPreservesOrderAndReleaseBatchReleasesEachSlotOnce()
    {
        var queue = new ManagedQuicListener.ShortHeaderQueue();
        // Keep Post from scheduling a background drain so the test owns the queue items.
        typeof(ManagedQuicListener.ShortHeaderQueue)
            .GetField("_running", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(queue, 1);

        const int count = 5;
        for (int i = 0; i < count; i++)
        {
            Assert.IsTrue(queue.TryReserve());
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
    public void ShortHeaderQueueCapacityIsRaisedAndBounded()
    {
        int capacity = ManagedQuicListener.ShortHeaderQueue.Capacity;
        Assert.IsTrue(
            capacity >= 512,
            "the per-connection queue must hold a sustained upload burst without dropping");
        Assert.IsTrue(
            capacity <= 1024,
            "the per-connection queue must stay bounded");
    }

    [TestMethod]
    public void ShortHeaderQueueFullDropsWithoutBlocking()
    {
        var queue = new ManagedQuicListener.ShortHeaderQueue();
        try
        {
            for (int i = 0; i < ManagedQuicListener.ShortHeaderQueue.Capacity; i++)
            {
                Assert.IsTrue(queue.TryReserve());
            }

            // A full queue refuses the slot at once instead of parking the shared listener on a waiter.
            Assert.IsFalse(queue.TryReserve(), "a full queue must refuse the slot without waiting");
            Assert.AreEqual(1, queue.DroppedForTest, "the refused datagram is counted as a drop");
            Assert.AreEqual(ManagedQuicListener.ShortHeaderQueue.Capacity, queue._reserved);

            queue.ReleaseBatch(2);
            Assert.AreEqual(ManagedQuicListener.ShortHeaderQueue.Capacity - 2, queue._reserved);
            Assert.IsTrue(queue.TryReserve(), "a released slot is available again");
        }
        finally
        {
            queue.Close();
        }
    }

    [TestMethod]
    public void ShortHeaderQueueClosedRefusesReservation()
    {
        var queue = new ManagedQuicListener.ShortHeaderQueue();
        queue.Close();
        Assert.IsFalse(queue.TryReserve(), "a closed queue refuses the slot");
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
            Assert.IsTrue(queue.TryReserve());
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
    public async Task ShortHeaderQueuePrefersReactorWhenSessionStreamsALargeResponse()
    {
        var core = new QuicConnectionCore();
        var transport = new NullTransport();
        var session = new QuicConnectionSession(
            core,
            transport,
            new IPEndPoint(IPAddress.Loopback, 9),
            new IPEndPoint(IPAddress.Loopback, 10),
            ownsTransport: false);
        var queue = new ManagedQuicListener.ShortHeaderQueue { Session = session };
        try
        {
            typeof(QuicConnectionSession)
                .GetField("_preferReceiveReactor", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(session, 1);
            Assert.IsTrue(session.PreferReceiveReactor, "the session reports the receive reactor preference");

            Assert.IsTrue(queue.TryReserve());
            PostRented(queue);

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (queue.DrainRunsForTest == 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10);
            }

            Assert.IsTrue(queue.DrainRunsForTest > 0, "the receive reactor ran the drain for a streaming response connection");
        }
        finally
        {
            queue.Close();
            session.Dispose();
            core.Dispose();
        }
    }
    [TestMethod]
    public void ShortHeaderQueueRequestsReactorHandoffOnlyPastThreshold()
    {
        var queue = new ManagedQuicListener.ShortHeaderQueue();
        try
        {
            typeof(ManagedQuicListener.ShortHeaderQueue)
                .GetField("_running", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(queue, 1);

            for (int i = 0; i < ManagedQuicListener.ShortHeaderQueue.ReactorQueueThreshold; i++)
            {
                Assert.IsTrue(queue.TryReserve());
                PostRented(queue);
            }

            Assert.IsFalse(queue.TryHandoffToReactor(), "a queue at the threshold stays on the thread pool");

            Assert.IsTrue(queue.TryReserve());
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
    public async Task ShortHeaderQueueLongDrainRunsOnSharedReactorPool()
    {
        var queue = new ManagedQuicListener.ShortHeaderQueue();
        try
        {
            var running = typeof(ManagedQuicListener.ShortHeaderQueue)
                .GetField("_running", BindingFlags.Instance | BindingFlags.NonPublic)!;
            running.SetValue(queue, 1);

            for (int i = 0; i <= ManagedQuicListener.ShortHeaderQueue.ReactorQueueThreshold; i++)
            {
                Assert.IsTrue(queue.TryReserve());
                PostRented(queue);
            }

            // Release the drain slot so the next Post starts a drain with the backlog already past the threshold.
            running.SetValue(queue, 0);
            Assert.IsTrue(queue.TryReserve());
            PostRented(queue);

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (queue.DrainRunsForTest == 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10);
            }

            Assert.IsTrue(queue.DrainRunsForTest > 0, "the shared receive reactor pool ran the long drain");
            Assert.IsTrue(queue.DrainThreadIdForTest > 0, "the receive reactor recorded its managed thread id");
            Assert.AreNotEqual(
                Environment.CurrentManagedThreadId,
                queue.DrainThreadIdForTest,
                "the long drain runs on a shared reactor thread, not the caller");
        }
        finally
        {
            queue.Close();
        }
    }

    [TestMethod]
    public async Task ReceiveReactorPoolIsSharedAndBounded()
    {
        Assert.IsTrue(
            ManagedQuicListener.ReceiveReactorPool.ThreadCountForTest is >= 2 and <= 8,
            "the shared reactor pool has a small fixed thread count");

        const int queues = 16;
        var created = new ManagedQuicListener.ShortHeaderQueue[queues];
        try
        {
            for (int i = 0; i < queues; i++)
            {
                var queue = new ManagedQuicListener.ShortHeaderQueue();
                created[i] = queue;
                queue.PreferReactor();
                Assert.IsTrue(queue.TryReserve());
                PostRented(queue);
            }

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                bool allRan = true;
                for (int i = 0; i < queues; i++)
                {
                    if (created[i].DrainRunsForTest == 0)
                    {
                        allRan = false;
                        break;
                    }
                }

                if (allRan)
                {
                    break;
                }

                await Task.Delay(10);
            }

            var threads = new HashSet<int>();
            for (int i = 0; i < queues; i++)
            {
                Assert.IsTrue(created[i].DrainRunsForTest > 0, "queue " + i + " ran on the shared reactor pool");
                threads.Add(created[i].DrainThreadIdForTest);
            }

            Assert.IsTrue(
                threads.Count <= ManagedQuicListener.ReceiveReactorPool.ThreadCountForTest,
                "the reactor threads are shared across connections, not one per connection");
        }
        finally
        {
            for (int i = 0; i < queues; i++)
            {
                created[i]?.Close();
            }
        }
    }

    [TestMethod]
    public async Task ReceiveReactorPoolEnqueueLosesNoWakeup()
    {
        const int queues = 64;
        var created = new ManagedQuicListener.ShortHeaderQueue[queues];
        try
        {
            for (int i = 0; i < queues; i++)
            {
                created[i] = new ManagedQuicListener.ShortHeaderQueue();
                created[i].PreferReactor();
            }

            // Enqueue from several threads at once so the lock-free handoff is exercised under contention.
            Parallel.For(0, queues, i =>
            {
                Assert.IsTrue(created[i].TryReserve());
                PostRented(created[i]);
            });

            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                bool allRan = true;
                for (int i = 0; i < queues; i++)
                {
                    if (created[i].DrainRunsForTest == 0)
                    {
                        allRan = false;
                        break;
                    }
                }

                if (allRan)
                {
                    break;
                }

                await Task.Delay(10);
            }

            for (int i = 0; i < queues; i++)
            {
                Assert.IsTrue(created[i].DrainRunsForTest > 0, "queue " + i + " lost its reactor wakeup");
            }
        }
        finally
        {
            for (int i = 0; i < queues; i++)
            {
                created[i]?.Close();
            }
        }
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task ReceiveReactorPoolCoalescedBurstDrainsEveryQueueAndParks()
    {
        const int queues = 256;
        var created = new ManagedQuicListener.ShortHeaderQueue[queues];
        try
        {
            for (int i = 0; i < queues; i++)
            {
                created[i] = new ManagedQuicListener.ShortHeaderQueue();
                created[i].PreferReactor();
            }

            // Enqueue the whole burst from one thread so the pool sees many wakes while its reactors are still waking.
            // The coalescing path must collapse those wakes without dropping any queue.
            for (int i = 0; i < queues; i++)
            {
                Assert.IsTrue(created[i].TryReserve());
                PostRented(created[i]);
            }

            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                bool allRan = true;
                for (int i = 0; i < queues; i++)
                {
                    if (created[i].DrainRunsForTest == 0)
                    {
                        allRan = false;
                        break;
                    }
                }

                if (allRan)
                {
                    break;
                }

                await Task.Delay(10);
            }

            for (int i = 0; i < queues; i++)
            {
                Assert.IsTrue(created[i].DrainRunsForTest > 0, "queue " + i + " lost its coalesced reactor wakeup");
            }

            // Once the burst is drained the reactors must park on the monitor rather than spin on a semaphore.
            var parkDeadline = DateTime.UtcNow.AddSeconds(5);
            while (ManagedQuicListener.ReceiveReactorPool.ParkedForTest == 0 && DateTime.UtcNow < parkDeadline)
            {
                await Task.Delay(10);
            }

            Assert.IsTrue(
                ManagedQuicListener.ReceiveReactorPool.ParkedForTest > 0,
                "an idle receive reactor parks instead of spinning");
        }
        finally
        {
            for (int i = 0; i < queues; i++)
            {
                created[i]?.Close();
            }
        }
    }

    [TestMethod]
    public async Task ShortHeaderQueueDeferredFlushResumesInlineAndReturnsTheBatch()
    {
        var queue = new ManagedQuicListener.ShortHeaderQueue();
        try
        {
            typeof(ManagedQuicListener.ShortHeaderQueue)
                .GetField("_running", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(queue, 1);

            Assert.IsTrue(queue.TryReserve());
            byte[] buffer = queue.Slab.Rent(2);
            buffer[0] = 0x01;
            buffer[1] = 0x02;
            var batch = new byte[queue.Batch.Length][];
            batch[0] = buffer;

            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var flush = new ValueTask(completion.Task);
            MethodInfo drainAfterFlush = typeof(ManagedQuicListener)
                .GetMethod("DrainAfterFlush", BindingFlags.NonPublic | BindingFlags.Static)!;
            drainAfterFlush.Invoke(null, [queue, batch, 1, flush]);

            // The flush has not completed, so the batch is still held and the slot is still reserved.
            Assert.AreEqual(1, queue._reserved, "the deferred flush holds the batch until it completes");

            completion.SetResult(true);
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (queue._reserved != 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10);
            }

            Assert.AreEqual(0, queue._reserved, "the inline continuation returned the batch and released the slot");
        }
        finally
        {
            queue.Close();
        }
    }

    [TestMethod]
    public void ShortHeaderQueueNoteDrainBytesPrefersReactorOnlyPastThreshold()
    {
        var queue = new ManagedQuicListener.ShortHeaderQueue();
        try
        {
            queue.NoteDrainBytes(ManagedQuicListener.ShortHeaderQueue.ReactorDrainBytesThreshold);
            Assert.IsFalse(queue.PrefersReactorForTest, "a drain at the threshold stays on the thread pool");

            queue.NoteDrainBytes(1);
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
            running.SetValue(queue, 1);

            Assert.IsTrue(queue.TryReserve());
            PostRented(queue);
            Assert.IsFalse(queue.PrefersReactorForTest, "a single datagram does not prefer the reactor");

            queue.PreferReactor();
            Assert.IsTrue(queue.PrefersReactorForTest, "a long drain marks the connection as preferring the reactor");

            running.SetValue(queue, 0);
            Assert.IsTrue(queue.TryReserve());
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

    [TestMethod]
    [Timeout(15000)]
    public async Task ShortHeaderQueueConcurrentProducerConsumerLosesNoDatagram()
    {
        var queue = new ManagedQuicListener.ShortHeaderQueue();
        try
        {
            // Keep Post from scheduling a background drain so the test owns the consumer side.
            typeof(ManagedQuicListener.ShortHeaderQueue)
                .GetField("_running", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(queue, 1);

            const int total = 2000;
            var received = new List<int>(total);
            var producer = Task.Run(() =>
            {
                for (int i = 0; i < total; i++)
                {
                    while (!queue.TryReserve())
                    {
                        Thread.Yield();
                    }

                    byte[] buffer = queue.Slab.Rent(4);
                    BitConverter.TryWriteBytes(buffer, i);
                    queue.Post(buffer, 4);
                }
            });

            var consumer = Task.Run(() =>
            {
                var batch = new byte[queue.Batch.Length][];
                var lengths = new int[queue.Batch.Length];
                while (received.Count < total)
                {
                    int taken = queue.TakeBatch(batch, lengths, batch.Length);
                    if (taken == 0)
                    {
                        Thread.Yield();
                        continue;
                    }

                    for (int i = 0; i < taken; i++)
                    {
                        received.Add(BitConverter.ToInt32(batch[i], 0));
                        queue.Slab.Return(batch[i]);
                    }

                    queue.ReleaseBatch(taken);
                }
            });

            await Task.WhenAll(producer, consumer).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(total, received.Count, "every posted datagram was taken exactly once");
            for (int i = 0; i < total; i++)
            {
                Assert.AreEqual(i, received[i], "FIFO order at " + i);
            }

            Assert.AreEqual(0, queue._reserved, "every reserved slot was released");
        }
        finally
        {
            queue.Close();
        }
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task ShortHeaderLookupIsConcurrentWithAddAndRemove()
    {
        await using ManagedQuicListener listener = ManagedQuicListener.CreateInjected(
            new ManagedQuicListenerOptions
            {
                ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                AllowManagedStackUnderFips = true,
                ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
                {
                    ServerAuthenticationOptions = new SslServerAuthenticationOptions(),
                }),
            },
            new IPEndPoint(IPAddress.Loopback, 443),
            (_, _, _) => ValueTask.CompletedTask);

        const int ids = 64;
        var live = new object?[ids];
        var idsBytes = new byte[ids][];
        for (int i = 0; i < ids; i++)
        {
            idsBytes[i] = new byte[] { (byte)(i + 1), (byte)(i * 7 + 3), (byte)(i * 13 + 5), (byte)(i * 29 + 11) };
            live[i] = listener.AddConnectionForTest(idsBytes[i]);
        }

        // A short header: the fixed bit is clear, then the connection ID, then a packet number byte.
        var datagram = new byte[1 + 4 + 1];
        datagram[0] = 0x40;

        using var stop = new CancellationTokenSource();
        var lookups = Task.Run(() =>
        {
            int matched = 0;
            while (!stop.IsCancellationRequested)
            {
                for (int i = 0; i < ids; i++)
                {
                    idsBytes[i].CopyTo(datagram, 1);
                    if (listener.TryMatchShortForTest(datagram, out object? tracked))
                    {
                        Assert.IsNotNull(tracked);
                        matched++;
                    }
                }
            }

            return matched;
        });

        var churn = Task.Run(() =>
        {
            for (int round = 0; round < 200; round++)
            {
                for (int i = 0; i < ids; i++)
                {
                    object? tracked = live[i];
                    if (tracked is not null)
                    {
                        Assert.IsTrue(listener.RemoveConnectionForTest(idsBytes[i], tracked));
                        live[i] = null;
                    }
                    else
                    {
                        live[i] = listener.AddConnectionForTest(idsBytes[i]);
                    }
                }
            }
        });

        await churn.WaitAsync(TimeSpan.FromSeconds(10));
        stop.Cancel();
        int total = await lookups.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.IsTrue(total > 0, "the concurrent lookup ran while connections were added and removed");

        // The test connections have no session, so remove them before the listener disposes its map.
        for (int i = 0; i < ids; i++)
        {
            if (live[i] is not null)
            {
                Assert.IsTrue(listener.RemoveConnectionForTest(idsBytes[i], live[i]!));
                live[i] = null;
            }
        }
    }

    [TestMethod]
    public async Task LongerLiveConnectionIdBlocksAShorterLastHit()
    {
        await using ManagedQuicListener listener = ManagedQuicListener.CreateInjected(
            new ManagedQuicListenerOptions
            {
                ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                AllowManagedStackUnderFips = true,
                ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
                {
                    ServerAuthenticationOptions = new SslServerAuthenticationOptions(),
                }),
            },
            new IPEndPoint(IPAddress.Loopback, 443),
            (_, _, _) => ValueTask.CompletedTask);

        byte[] shortId = [0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88];
        byte[] longId = [0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88, 0x99, 0xAA, 0xBB, 0xCC];
        object shortTracked = listener.AddConnectionForTest(shortId);
        Assert.IsFalse(listener.HasLiveIdLongerThan(shortId.Length));
        object longTracked = listener.AddConnectionForTest(longId);
        Assert.IsTrue(listener.HasLiveIdLongerThan(shortId.Length));
        Assert.IsFalse(listener.HasLiveIdLongerThan(longId.Length));
        Assert.IsTrue(listener.RemoveConnectionForTest(longId, longTracked));
        Assert.IsFalse(listener.HasLiveIdLongerThan(shortId.Length));
        Assert.IsTrue(listener.RemoveConnectionForTest(shortId, shortTracked));
    }

    [TestMethod]
    public async Task PublishClaimIsAtomicAcrossConcurrentShards()
    {
        await using ManagedQuicListener listener = ManagedQuicListener.CreateInjected(
            new ManagedQuicListenerOptions
            {
                ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                AllowManagedStackUnderFips = true,
                ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
                {
                    ServerAuthenticationOptions = new SslServerAuthenticationOptions(),
                }),
            },
            new IPEndPoint(IPAddress.Loopback, 443),
            (_, _, _) => ValueTask.CompletedTask);

        byte[] id = { 0x11, 0x22, 0x33, 0x44 };
        object tracked = listener.AddConnectionForTest(id);
        try
        {
            const int racers = 32;
            int winners = 0;
            using var start = new ManualResetEventSlim(false);
            var tasks = new Task[racers];
            for (int i = 0; i < racers; i++)
            {
                tasks[i] = Task.Run(() =>
                {
                    start.Wait();
                    if (ManagedQuicListener.TryMarkPublishedForTest(tracked))
                    {
                        Interlocked.Increment(ref winners);
                    }
                });
            }

            start.Set();
            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(1, winners, "exactly one shard may claim the publish/fail transition");
        }
        finally
        {
            Assert.IsTrue(listener.RemoveConnectionForTest(id, tracked));
        }
    }

    private sealed class NullTransport : IUdpPacketTransport
    {
        public IPEndPoint LocalEndpoint { get; } = new(IPAddress.Loopback, 9);

        public int MaximumDatagramSize => 1200;

        public int PathProbeLimit => 0;

        public int ReceiveBufferBytes => 0;

        public ValueTask<int> SendAsync(ReadOnlyMemory<byte> datagram, IPEndPoint remote, CancellationToken cancellationToken) =>
            new(datagram.Length);

        public ValueTask<int> SendBatchAsync(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint remote, CancellationToken cancellationToken) =>
            new(datagrams.Length);

        public ValueTask<UdpReceived> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken) =>
            new(new UdpReceived(0, LocalEndpoint));

        public int ReceiveQueued(int maximum) => 0;

        public ReadOnlySpan<byte> QueuedDatagram(int index) => default;

        public void ReleaseQueued()
        {
        }

        public bool DatagramPending => false;

        public void Dispose()
        {
        }
    }

    [TestMethod]
    [DoNotParallelize]
    public void ShardCountIsBoundedAndSingleOffLinux()
    {
        H3OneThreadGate.ResetForTest();
        string? previous = Environment.GetEnvironmentVariable(H3OneThreadGate.EnableVariable);
        try
        {
            if (!OperatingSystem.IsLinux())
            {
                Assert.AreEqual(1, ManagedQuicListener.ShardCountForTest, "only Linux applies SO_REUSEPORT sharding");
                return;
            }

            Environment.SetEnvironmentVariable(H3OneThreadGate.EnableVariable, null);
            H3OneThreadGate.ResetForTest();
            int count = ManagedQuicListener.ShardCountForTest;
            Assert.IsTrue(count is >= 1 and <= 6, "the default loop-on shard count is capped at six to bound the per-shard reactor threads and avoid SMT contention");
            if (Environment.ProcessorCount > 1)
            {
                Assert.IsTrue(count > 1, "a multi-core Linux host opens more than one receive shard");
            }

            Environment.SetEnvironmentVariable(H3OneThreadGate.EnableVariable, "0");
            H3OneThreadGate.ResetForTest();
            int loopOff = ManagedQuicListener.ShardCountForTest;
            Assert.IsTrue(loopOff is >= 1 and <= 4, "with the one-thread loop off the shard count is capped at four");
            if (Environment.ProcessorCount > 1)
            {
                Assert.IsTrue(loopOff > 1, "a multi-core Linux host with the loop off still opens more than one receive shard");
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(H3OneThreadGate.EnableVariable, previous);
            H3OneThreadGate.ResetForTest();
        }
    }

    [TestMethod]
    [DoNotParallelize]
    public void ShardCountIsCappedAtFourOnManyCores()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.AreEqual(1, ManagedQuicListener.ShardCountForProcessorCount(64), "only Linux applies SO_REUSEPORT sharding");
            return;
        }

        H3OneThreadGate.ResetForTest();
        string? previous = Environment.GetEnvironmentVariable(H3OneThreadGate.EnableVariable);
        try
        {
            Environment.SetEnvironmentVariable(H3OneThreadGate.EnableVariable, null);
            H3OneThreadGate.ResetForTest();
            Assert.AreEqual(6, ManagedQuicListener.ShardCountForProcessorCount(64), "a many-core Linux host caps the default loop-on receive shards at six");
            Environment.SetEnvironmentVariable(H3OneThreadGate.EnableVariable, "0");
            H3OneThreadGate.ResetForTest();
            Assert.AreEqual(4, ManagedQuicListener.ShardCountForProcessorCount(64), "a many-core Linux host caps the loop-off receive shards at four");
        }
        finally
        {
            Environment.SetEnvironmentVariable(H3OneThreadGate.EnableVariable, previous);
            H3OneThreadGate.ResetForTest();
        }
    }

    [TestMethod]
    [DoNotParallelize]
    public void ShardCountScalesToSixOnlyWhenOneThreadLoopIsEnabled()
    {
        H3OneThreadGate.ResetForTest();
        string? previous = Environment.GetEnvironmentVariable(H3OneThreadGate.EnableVariable);
        try
        {
            if (!OperatingSystem.IsLinux())
            {
                Assert.AreEqual(1, ManagedQuicListener.ShardCountForProcessorCount(12));
                return;
            }

            Environment.SetEnvironmentVariable(H3OneThreadGate.EnableVariable, "0");
            H3OneThreadGate.ResetForTest();
            Assert.AreEqual(4, ManagedQuicListener.ShardCountForProcessorCount(12), "the loop-off path keeps the four-shard cap");
            Environment.SetEnvironmentVariable(H3OneThreadGate.EnableVariable, null);
            H3OneThreadGate.ResetForTest();
            Assert.AreEqual(6, ManagedQuicListener.ShardCountForProcessorCount(12), "the default loop-on path uses six shards on a twelve-core host");
            H3OneThreadGate.EnableForTest();
            Assert.AreEqual(6, ManagedQuicListener.ShardCountForProcessorCount(12), "the loop-on path uses six shards on a twelve-core host");
            Assert.AreEqual(6, ManagedQuicListener.ShardCountForProcessorCount(8), "an eight-core host uses six shards");
            Assert.AreEqual(4, ManagedQuicListener.ShardCountForProcessorCount(4), "a four-core host stays at four shards");
            Assert.AreEqual(1, ManagedQuicListener.ShardCountForProcessorCount(1), "a single-core host opens one shard");
        }
        finally
        {
            Environment.SetEnvironmentVariable(H3OneThreadGate.EnableVariable, previous);
            H3OneThreadGate.ResetForTest();
        }
    }

    [TestMethod]
    [DoNotParallelize]
    public void ShardCountIsAtLeastOne()
    {
        Assert.AreEqual(1, ManagedQuicListener.ShardCountForProcessorCount(1), "a single-core host opens one receive shard");
    }

    [TestMethod]
    public void AffinityCpuCountIsBoundedByProcessorCount()
    {
        int count = Titanium.Quic.UdpOffload.LinuxEpollNative.AffinityCpuCount();
        Assert.IsTrue(count >= 1, "the effective CPU count is positive");
        Assert.IsTrue(count <= Environment.ProcessorCount, "the affinity mask cannot exceed the process processor count");
        int effective = ManagedQuicListener.EffectiveProcessorCount();
        Assert.IsTrue(effective >= 1 && effective <= Environment.ProcessorCount, "the effective count stays in range");
    }

    [TestMethod]
    public async Task ShortHeaderQueueUsesItsConfiguredReactor()
    {
        var pool = new ManagedQuicListener.ReceiveReactorPool("Titanium.Quic.ReceiveReactor.TestShard", 1);
        var queue = new ManagedQuicListener.ShortHeaderQueue { Reactor = pool };
        try
        {
            queue.PreferReactor();
            Assert.IsTrue(queue.TryReserve());
            PostRented(queue);

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (queue.DrainRunsForTest == 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10);
            }

            Assert.IsTrue(queue.DrainRunsForTest > 0, "the configured per-shard reactor ran the drain");
            var parkDeadline = DateTime.UtcNow.AddSeconds(5);
            while (pool.ParkedCount == 0 && DateTime.UtcNow < parkDeadline)
            {
                await Task.Delay(10);
            }

            Assert.IsTrue(pool.ParkedCount > 0, "the per-shard reactor parked after draining");
        }
        finally
        {
            queue.Close();
        }
    }

    [TestMethod]
    public void ShortHeaderQueueDefaultsToTheSharedReactor()
    {
        var queue = new ManagedQuicListener.ShortHeaderQueue();
        try
        {
            Assert.AreSame(
                ManagedQuicListener.ReceiveReactorPool.Shared,
                queue.Reactor,
                "a queue without a shard uses the shared receive reactor");
        }
        finally
        {
            queue.Close();
        }
    }

    private static QuicTransportParameters Parameters(        ulong maxData, ulong bidiLocal, ulong bidiRemote, ulong uni, ulong maxBidi, ulong maxUni)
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
