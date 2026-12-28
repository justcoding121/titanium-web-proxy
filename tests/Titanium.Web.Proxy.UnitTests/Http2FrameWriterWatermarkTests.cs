using System;
using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http2;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public class Http2FrameWriterWatermarkTests
{
    [TestMethod]
    public async Task EnqueueAgainstStalledDrain_RaisesHighWaterPastSoftThreshold()
    {
        await using var stall = new StallStream();
        await using var writer = new Http2FrameWriter(stall);

        // Block the drain inside WriteAsync first. Enqueueing the backlog before that races the
        // drain: it can coalesce a partial batch, stall, and leave HighWater under 64.
        var primer = ArrayPool<byte>.Shared.Rent(32);
        writer.EnqueueRented(primer, 32);
        var writeStarted = stall.WaitForWriteStarted();
        var started = await Task.WhenAny(writeStarted, Task.Delay(TimeSpan.FromSeconds(2)));
        Assert.AreEqual(writeStarted, started, "drain did not reach WriteAsync");

        for (var i = 0; i < 80; i++)
        {
            var rented = ArrayPool<byte>.Shared.Rent(32);
            writer.EnqueueRented(rented, 32);
        }

        Assert.IsTrue(writer.HighWaterMark >= 64,
            $"expected high-water ≥ 64, got {writer.HighWaterMark}");
        Assert.IsTrue(writer.HighWaterMark >= writer.PendingFrameCount);

        stall.Release();
        await writer.DisposeAsync();
    }

    [TestMethod]
    public async Task EnqueueRentedSlice_AgainstStalledDrain_IsBounded()
    {
        await using var stall = new StallStream();
        await using var writer = new Http2FrameWriter(stall);

        var primer = ArrayPool<byte>.Shared.Rent(32);
        writer.EnqueueRented(primer, 32);
        var writeStarted = stall.WaitForWriteStarted();
        var started = await Task.WhenAny(writeStarted, Task.Delay(TimeSpan.FromSeconds(2)));
        Assert.AreEqual(writeStarted, started, "drain did not reach WriteAsync");

        try
        {
            const int offered = 2048;
            for (var i = 0; i < offered; i++)
            {
                var rented = ArrayPool<byte>.Shared.Rent(32);
                writer.EnqueueRentedSlice(rented, 0, 32);
            }

            Assert.IsTrue(writer.HighWaterMark <= Http2FrameWriter.MaxQueuedFrames,
                $"queued frames must stay bounded under a stalled drain, got high-water {writer.HighWaterMark} for {offered} offered (pending={writer.PendingFrameCount})");
            Assert.AreEqual(Http2FrameWriter.MaxQueuedFrames, writer.HighWaterMark);

            // Overflow must fault and stop the writer instead of silently dropping frames and
            // keeping the connection alive.
            var fault = await Assert.ThrowsExceptionAsync<IOException>(
                () => writer.Completion.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.IsTrue(fault.Message.Contains("queue limit exceeded", StringComparison.Ordinal),
                $"unexpected fault message: {fault.Message}");
            Assert.IsInstanceOfType(writer.WriterFault, typeof(IOException));

            Assert.AreEqual(0, writer.PendingFrameCount);
            Assert.AreEqual(1 + offered, writer.RentReturns,
                "every primer, queued, and rejected rent must return exactly once");
        }
        finally
        {
            stall.Release();
        }
    }

    [TestMethod]
    public async Task SubmitAsync_AnEmptyBatchWritesNothing()
    {
        await using var output = new RecordingStream();
        await using var writer = new Http2FrameWriter(output);

        await writer.SubmitAsync(ReadOnlyMemory<byte>.Empty, flush: true, CancellationToken.None);

        // Nothing was framed, so the socket must not see a write or a flush for it.
        Assert.AreEqual(0, output.WriteCount);
        Assert.AreEqual(0, output.FlushCount);
    }

    [TestMethod]
    public async Task SubmitAsync_IdleWriterWritesStraightToTheSocketAndFlushes()
    {
        await using var output = new RecordingStream();
        await using var writer = new Http2FrameWriter(output);
        byte[] framed = [1, 2, 3, 4];

        await writer.SubmitAsync(framed, flush: true, CancellationToken.None);

        CollectionAssert.AreEqual(framed, output.Written);
        Assert.AreEqual(1, output.WriteCount);
        Assert.AreEqual(1, output.FlushCount);

        // The no-flush shape writes the batch and leaves flushing to the caller.
        await writer.SubmitAsync(framed, flush: false, CancellationToken.None);
        Assert.AreEqual(2, output.WriteCount);
        Assert.AreEqual(1, output.FlushCount);
    }

    [TestMethod]
    public async Task EnqueueRentedSlice_WhenQueueFull_ReturnsRejectedRentAndStaysBounded()
    {
        await using var stall = new StallStream();
        await using var writer = new Http2FrameWriter(stall);
        await ParkDrainAsync(stall, writer);

        for (var i = 0; i < Http2FrameWriter.MaxQueuedFrames; i++)
        {
            var rented = ArrayPool<byte>.Shared.Rent(32);
            writer.EnqueueRentedSlice(rented, 0, 32, completeBatch: true);
        }

        Assert.AreEqual(Http2FrameWriter.MaxQueuedFrames, writer.PendingFrameCount);
        Assert.AreEqual(Http2FrameWriter.MaxQueuedFrames, writer.HighWaterMark);
        Assert.AreEqual(0, writer.RentReturns);

        var rejected = ArrayPool<byte>.Shared.Rent(32);
        writer.EnqueueRentedSlice(rejected, 0, 32, completeBatch: true);

        var fault = await Assert.ThrowsExceptionAsync<IOException>(
            () => writer.Completion.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsTrue(fault.Message.Contains("queue limit exceeded", StringComparison.Ordinal));
        Assert.IsInstanceOfType(writer.WriterFault, typeof(IOException));
        Assert.AreEqual(0, writer.PendingFrameCount);
        Assert.AreEqual(Http2FrameWriter.MaxQueuedFrames + 2, writer.RentReturns);

        stall.Release();
        await writer.DisposeAsync();

        Assert.AreEqual(0, writer.PendingFrameCount);
        Assert.AreEqual(Http2FrameWriter.MaxQueuedFrames + 2, writer.RentReturns);
    }

    [TestMethod]
    public async Task EnqueueRentedSlice_WhenQueueFull_SignalsCompletionWithoutReturningSlotBuffer()
    {
        await using var stall = new StallStream();
        await using var writer = new Http2FrameWriter(stall);
        await ParkDrainAsync(stall, writer);

        for (var i = 0; i < Http2FrameWriter.MaxQueuedFrames; i++)
        {
            var rented = ArrayPool<byte>.Shared.Rent(32);
            writer.EnqueueRentedSlice(rented, 0, 32, completeBatch: true);
        }

        var completion = new CountingCompletion();
        var owned = ArrayPool<byte>.Shared.Rent(32);
        completion.Buffer = owned;
        writer.EnqueueRentedSlice(owned, 0, 32, completeBatch: true, completion: completion);

        Assert.AreEqual(1, completion.Written);
        Assert.AreSame(owned, completion.Buffer);

        await Assert.ThrowsExceptionAsync<IOException>(
            () => writer.Completion.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsInstanceOfType(writer.WriterFault, typeof(IOException));
        Assert.AreEqual(0, writer.PendingFrameCount);
        Assert.AreEqual(Http2FrameWriter.MaxQueuedFrames + 1, writer.RentReturns,
            "queued rents return; the completion-owned slot buffer stays with its owner");

        ArrayPool<byte>.Shared.Return(owned);
        stall.Release();
        await writer.DisposeAsync();
    }

    [TestMethod]
    public async Task SubmitAsync_FullQueue_WriterFaultSurfacesIOExceptionToWaiterAndRejectsLaterSubmits()
    {
        await using var stall = new StallStream();
        await using var writer = new Http2FrameWriter(stall);
        await ParkDrainAsync(stall, writer);
        FillQueue(writer);

        var submit = writer.SubmitAsync(new byte[] { 1, 2, 3, 4 }, flush: false, CancellationToken.None).AsTask();
        await Task.Delay(50);
        Assert.IsFalse(submit.IsCompleted);

        var overflow = ArrayPool<byte>.Shared.Rent(32);
        writer.EnqueueRentedSlice(overflow, 0, 32, completeBatch: true);

        await Assert.ThrowsExceptionAsync<IOException>(() => submit.WaitAsync(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsExceptionAsync<IOException>(
            () => writer.Completion.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.AreEqual(0, writer.PendingFrameCount);
        Assert.AreEqual(Http2FrameWriter.MaxQueuedFrames + 3, writer.RentReturns,
            "primer, queued frames, rejected overflow, and the cancelled submit copy all return");

        var returnsBefore = writer.RentReturns;
        await Assert.ThrowsExceptionAsync<IOException>(
            () => writer.SubmitAsync(new byte[] { 5, 6, 7, 8 }, flush: false, CancellationToken.None).AsTask());
        Assert.AreEqual(returnsBefore + 1, writer.RentReturns);

        stall.Release();
    }

    [TestMethod]
    public async Task SubmitAsync_FullQueue_WaitsForSpaceForAllWaiters()
    {
        await using var stall = new StallStream();
        await using var writer = new Http2FrameWriter(stall);
        await ParkDrainAsync(stall, writer);
        FillQueue(writer);

        var first = writer.SubmitAsync(new byte[] { 1, 2, 3, 4 }, flush: false, CancellationToken.None).AsTask();
        var second = writer.SubmitAsync(new byte[] { 5, 6, 7, 8 }, flush: false, CancellationToken.None).AsTask();
        await Task.Delay(50);

        Assert.IsFalse(first.IsCompleted, "a full queue must backpressure the first async writer");
        Assert.IsFalse(second.IsCompleted, "a full queue must backpressure the second async writer");

        stall.Release();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
        await writer.DisposeAsync();

        Assert.AreEqual(0, writer.PendingFrameCount);
        Assert.AreEqual(Http2FrameWriter.MaxQueuedFrames + 3, writer.RentReturns);
    }

    [TestMethod]
    public async Task SubmitAsync_FullQueue_CancellationReturnsRentedCopy()
    {
        await using var stall = new StallStream();
        await using var writer = new Http2FrameWriter(stall);
        await ParkDrainAsync(stall, writer);
        FillQueue(writer);

        using var cts = new CancellationTokenSource();
        var submit = writer.SubmitAsync(new byte[] { 1, 2, 3, 4 }, flush: false, cts.Token).AsTask();
        await Task.Delay(50);
        Assert.IsFalse(submit.IsCompleted);

        cts.Cancel();
        await Assert.ThrowsExceptionAsync<TaskCanceledException>(() => submit);
        Assert.AreEqual(1, writer.RentReturns);

        stall.Release();
        await writer.DisposeAsync();
    }

    [TestMethod]
    public async Task SubmitAsync_FullQueue_DisposeReleasesWaiterAndReturnsRentedCopy()
    {
        var stall = new StallStream();
        var writer = new Http2FrameWriter(stall);
        await ParkDrainAsync(stall, writer);
        FillQueue(writer);

        var submit = writer.SubmitAsync(new byte[] { 1, 2, 3, 4 }, flush: false, CancellationToken.None).AsTask();
        await Task.Delay(50);
        Assert.IsFalse(submit.IsCompleted);

        var dispose = writer.DisposeAsync().AsTask();
        stall.Release();
        await submit.WaitAsync(TimeSpan.FromSeconds(5));
        await dispose.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(0, writer.PendingFrameCount);
        Assert.AreEqual(Http2FrameWriter.MaxQueuedFrames + 2, writer.RentReturns);
        await stall.DisposeAsync();
    }

    [TestMethod]
    public async Task SubmitAsync_AfterDispose_ReturnsRentedCopy()
    {
        await using var output = new RecordingStream();
        var writer = new Http2FrameWriter(output);
        await writer.DisposeAsync();

        await writer.SubmitAsync(new byte[] { 1, 2, 3, 4 }, flush: false, CancellationToken.None);

        Assert.AreEqual(1, writer.RentReturns);
    }

    private static async Task ParkDrainAsync(StallStream stall, Http2FrameWriter writer)
    {
        var primer = ArrayPool<byte>.Shared.Rent(32);
        writer.EnqueueRented(primer, 32);
        var writeStarted = stall.WaitForWriteStarted();
        var started = await Task.WhenAny(writeStarted, Task.Delay(TimeSpan.FromSeconds(2)));
        Assert.AreEqual(writeStarted, started, "drain did not reach WriteAsync");
    }

    private static void FillQueue(Http2FrameWriter writer)
    {
        for (var i = 0; i < Http2FrameWriter.MaxQueuedFrames; i++)
        {
            var rented = ArrayPool<byte>.Shared.Rent(32);
            writer.EnqueueRentedSlice(rented, 0, 32, completeBatch: true);
        }
    }

    private sealed class CountingCompletion : Http2FrameWriter.IBatchWriteCompletion
    {
        public int Written { get; private set; }

        public byte[]? Buffer { get; set; }

        public void OnBatchWritten() => Written++;
    }

    private sealed class RecordingStream : Stream
    {
        private readonly MemoryStream written = new();

        public int WriteCount { get; private set; }

        public int FlushCount { get; private set; }

        public byte[] Written => written.ToArray();

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => written.Length;
        public override long Position
        {
            get => written.Position;
            set => throw new NotSupportedException();
        }

        public override void Flush() => FlushCount++;

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            FlushCount++;
            return Task.CompletedTask;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => written.Write(buffer, offset, count);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            WriteCount++;
            written.Write(buffer.Span);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class StallStream : Stream
    {
        private readonly TaskCompletionSource<bool> gate =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource started =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => gate.TrySetResult(true);

        public Task WaitForWriteStarted() => started.Task;

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            started.TrySetResult();
            await gate.Task.WaitAsync(cancellationToken);
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) =>
            WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
    }
}
