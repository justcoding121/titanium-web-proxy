using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http2;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public class Http2FrameWriterInlineDrainTests
{
    private const int FrameLength = 16;

    [TestMethod]
    public async Task InlineWriter_WritesSynchronouslyOnCallerThread()
    {
        await using var output = new GatedStream();
        await using var writer = new Http2FrameWriter(output, null, inlineDrain: true);
        var callerThread = Environment.CurrentManagedThreadId;

        Enqueue(writer, 1, 0);

        Assert.AreEqual(1, output.Writes.Count, "inline drain must write before returning");
        Assert.AreEqual(callerThread, output.WriteThreads[0], "inline drain must not hop threads");
        Assert.AreEqual(0, writer.PendingFrameCount);
        Assert.AreEqual(1, writer.RentReturns);
    }

    [TestMethod]
    public async Task EnqueueRentedDeferred_DoesNotWriteUntilFlushInline()
    {
        await using var output = new GatedStream();
        await using var writer = new Http2FrameWriter(output, null, inlineDrain: true);

        EnqueueDeferred(writer, 1, 0);
        Assert.AreEqual(0, output.Writes.Count, "deferred enqueue must not perform I/O");

        writer.FlushInline();
        Assert.AreEqual(1, output.Writes.Count);
        Assert.AreEqual(0, writer.PendingFrameCount);
    }

    [TestMethod]
    public async Task InlineWriter_ConcurrentProducersCoalesceWhileDrainIsParked()
    {
        await using var output = new GatedStream { StallFirst = true };
        await using var writer = new Http2FrameWriter(output, null, inlineDrain: true);

        Enqueue(writer, 0, 0);
        Assert.IsTrue(output.FirstWritePending != null, "primer write must park on the stalled stream");

        const int producers = 4;
        const int perProducer = 8;
        using var start = new ManualResetEventSlim(false);
        var tasks = new Task[producers];
        for (var p = 0; p < producers; p++)
        {
            var producer = p + 1;
            tasks[p] = Task.Run(() =>
            {
                start.Wait();
                for (var seq = 0; seq < perProducer; seq++)
                    Enqueue(writer, producer, seq);
            });
        }

        start.Set();
        await Task.WhenAll(tasks);
        Assert.AreEqual(1, output.Writes.Count, "producers must queue behind the parked drainer");

        output.FirstWritePending!.TrySetResult();
        await WaitUntilAsync(() => output.Writes.Count == 2);
        await WaitUntilAsync(() => writer.PendingFrameCount == 0);

        // Primer is one write; the 32 queued frames coalesce into a single flattened write.
        Assert.AreEqual(2, output.Writes.Count,
            "queued frames from concurrent producers must coalesce into one write");

        var payload = output.Writes[1];
        Assert.AreEqual(producers * perProducer * FrameLength, payload.Length);

        var nextSeq = new int[producers];
        for (var offset = 0; offset < payload.Length; offset += FrameLength)
        {
            var producer = payload[offset] - 1;
            var seq = payload[offset + 1];
            Assert.IsTrue(producer >= 0 && producer < producers);
            Assert.AreEqual(nextSeq[producer], seq, $"producer {producer} frames must stay FIFO");
            nextSeq[producer]++;
        }

        foreach (var expected in nextSeq)
            Assert.AreEqual(perProducer, expected);

        Assert.AreEqual(1 + producers * perProducer + 1, writer.RentReturns,
            "every producer rent and the one coalesce rent must return exactly once");
    }

    [TestMethod]
    public async Task InlineWriter_QueueOverflowFaultsAndReturnsEveryRent()
    {
        await using var output = new GatedStream { StallFirst = true };
        var writer = new Http2FrameWriter(output, null, inlineDrain: true);

        Enqueue(writer, 0, 0);
        const int offered = Http2FrameWriter.MaxQueuedFrames + 8;
        for (var i = 0; i < offered; i++)
            Enqueue(writer, 1, i);

        Assert.IsInstanceOfType<IOException>(writer.WriterFault);

        output.FirstWritePending!.TrySetResult();
        await writer.DisposeAsync();

        Assert.AreEqual(1 + offered, writer.RentReturns,
            "every primer, queued, and rejected rent must return exactly once");
        Assert.AreEqual(0, writer.PendingFrameCount);
    }

    [TestMethod]
    public async Task InlineWriter_DisposeWaitsForParkedDrainAndReleasesQueuedFrames()
    {
        await using var output = new GatedStream { StallFirst = true };
        var writer = new Http2FrameWriter(output, null, inlineDrain: true);

        Enqueue(writer, 0, 0);
        Enqueue(writer, 1, 0);
        output.FirstWritePending!.TrySetResult();

        await writer.DisposeAsync();
        Assert.AreEqual(2, output.Writes.Count);
        Assert.AreEqual(2, writer.RentReturns);
        Assert.AreEqual(0, writer.PendingFrameCount);
    }

    [TestMethod]
    public async Task SubmitAsync_IdleInlineWriterWritesDirectlyWithoutRenting()
    {
        await using var output = new GatedStream();
        await using var writer = new Http2FrameWriter(output, null, inlineDrain: true);
        byte[] framed = [1, 2, 3, 4, 5, 6, 7, 8];

        await writer.SubmitAsync(framed, flush: true, CancellationToken.None);

        Assert.AreEqual(1, output.Writes.Count, "idle inline submit must write straight to the socket");
        CollectionAssert.AreEqual(framed, output.Writes[0]);
        Assert.AreEqual(1, output.FlushCount);
        Assert.AreEqual(0, writer.RentReturns, "idle inline submit must not rent a copy");
        Assert.AreSame(framed, output.WriteArrays[0],
            "idle inline submit must hand the caller's buffer to the socket without copying");
        Assert.AreEqual(0, writer.PendingFrameCount);
    }

    [TestMethod]
    public async Task SubmitAsync_BusyInlineWriterFallsBackToRentAndEnqueue()
    {
        await using var output = new GatedStream { StallFirst = true };
        await using var writer = new Http2FrameWriter(output, null, inlineDrain: true);
        byte[] first = [1, 2, 3, 4];
        byte[] second = [5, 6, 7, 8];

        var primer = writer.SubmitAsync(first, flush: false, CancellationToken.None).AsTask();
        Assert.IsTrue(output.FirstWritePending != null, "primer write must park on the stalled stream");

        await writer.SubmitAsync(second, flush: false, CancellationToken.None);

        Assert.AreEqual(2, output.Writes.Count, "queued fallback must write once the drain runs");
        CollectionAssert.AreEqual(second, output.Writes[1]);
        Assert.AreEqual(1, writer.RentReturns, "busy inline submit must return its copied rent");
        Assert.IsFalse(ReferenceEquals(second, output.WriteArrays[1]),
            "busy inline submit must write a rent, not the caller's buffer");

        output.FirstWritePending!.TrySetResult();
        await primer;
        await WaitUntilAsync(() => writer.PendingFrameCount == 0);
    }

    private static void Enqueue(Http2FrameWriter writer, int producer, int seq)
    {
        var rented = Http2WireBufferPool.Shared.Rent(FrameLength);
        rented[0] = (byte)producer;
        rented[1] = (byte)seq;
        writer.EnqueueRented(rented, FrameLength);
    }

    private static void EnqueueDeferred(Http2FrameWriter writer, int producer, int seq)
    {
        var rented = Http2WireBufferPool.Shared.Rent(FrameLength);
        rented[0] = (byte)producer;
        rented[1] = (byte)seq;
        writer.EnqueueRentedDeferred(rented, 0, FrameLength);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail("condition was not reached in time");
            await Task.Delay(5);
        }
    }

    private sealed class GatedStream : Stream
    {
        private readonly object gate = new();
        private readonly List<byte[]> writes = new();
        private readonly List<int> writeThreads = new();
        private readonly List<byte[]?> writeArrays = new();
        private int flushCount;

        public bool StallFirst { get; init; }

        public TaskCompletionSource? FirstWritePending { get; private set; }

        public int FlushCount
        {
            get
            {
                lock (gate)
                    return flushCount;
            }
        }

        public IReadOnlyList<byte[]?> WriteArrays
        {
            get
            {
                lock (gate)
                    return writeArrays.ToArray();
            }
        }

        public IReadOnlyList<byte[]> Writes
        {
            get
            {
                lock (gate)
                    return writes.ToArray();
            }
        }

        public IReadOnlyList<int> WriteThreads
        {
            get
            {
                lock (gate)
                    return writeThreads.ToArray();
            }
        }

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
            lock (gate)
                flushCount++;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            TaskCompletionSource? pending = null;
            lock (gate)
            {
                writes.Add(buffer.ToArray());
                writeThreads.Add(Environment.CurrentManagedThreadId);
                writeArrays.Add(MemoryMarshal.TryGetArray(buffer, out var segment) ? segment.Array : null);
                if (StallFirst && FirstWritePending == null)
                {
                    pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    FirstWritePending = pending;
                }
            }

            return pending == null ? ValueTask.CompletedTask : new ValueTask(pending.Task);
        }
    }
}
