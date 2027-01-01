using System;
using System.Collections.Generic;
using System.IO;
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

        public bool StallFirst { get; init; }

        public TaskCompletionSource? FirstWritePending { get; private set; }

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
