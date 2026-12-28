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
    public async Task DisposeAsync_AfterIdleDrain_WaitsWithCancellationTokenNoneAndCompletesCleanly()
    {
        await using var output = new RecordingStream();
        var writer = new Http2FrameWriter(output);

        // Let the drain park in WaitToReadAsync before shutdown.
        await Task.Delay(50);
        var dispose = writer.DisposeAsync().AsTask();
        var completed = await Task.WhenAny(dispose, Task.Delay(TimeSpan.FromSeconds(5)));

        Assert.AreSame(dispose, completed, "clean shutdown must not hang on the idle channel wait");
        await dispose;
        Assert.IsTrue(writer.Completion.IsCompleted, "the drain must finish on clean shutdown");
        Assert.AreEqual(0, writer.PendingFrameCount);
    }

    [TestMethod]
    public async Task DisposeAsync_FlushesQueuedFrameBeforeCleanShutdown()
    {
        await using var output = new RecordingStream();
        var writer = new Http2FrameWriter(output);
        var rented = ArrayPool<byte>.Shared.Rent(8);
        rented.AsSpan(0, 3).Fill(7);
        writer.EnqueueRented(rented, 3, flushImmediately: true);

        await writer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.IsTrue(writer.Completion.IsCompletedSuccessfully, "the drain must exit cleanly after flushing");
        Assert.AreEqual(3, output.Written.Length);
        Assert.AreEqual(0, writer.PendingFrameCount);
    }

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
