using System;
using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http2;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public class Http2FrameWriterInlineBatchTests
{
    private const int PrimerBytes = 32;

    [TestMethod]
    public async Task CompleteBatch_OnIdleWriter_WritesInlineAndSignalsCompletion()
    {
        using var output = new RecordingStream();
        await using var writer = new Http2FrameWriter(output);

        var completion = new CountingCompletion();
        var owned = ArrayPool<byte>.Shared.Rent(16);
        owned[0] = 0xAB;
        owned[1] = 0xCD;
        completion.Buffer = owned;

        writer.EnqueueRentedSlice(owned, 0, 16, flushImmediately: true, completeBatch: true, completion: completion);

        Assert.AreEqual(1, output.WriteCount, "idle complete batch must write straight to the socket");
        Assert.AreEqual(1, output.FlushCount, "flushImmediately must flush the inline write");
        Assert.AreEqual(16, output.WrittenLength);
        Assert.AreEqual(0xAB, output.Written[0]);
        Assert.AreEqual(0xCD, output.Written[1]);
        Assert.AreEqual(1, completion.Written, "completion signals exactly once");
        Assert.AreEqual(0, writer.PendingFrameCount, "inline batch never enters the channel");
        Assert.AreEqual(0, writer.RentReturns, "a completion keeps ownership of its slot buffer");
        Assert.AreSame(owned, completion.Buffer);

        ArrayPool<byte>.Shared.Return(owned);
    }

    [TestMethod]
    public async Task CompleteBatch_InlineWrite_FlushesOnEndsMessage()
    {
        using var output = new RecordingStream();
        await using var writer = new Http2FrameWriter(output);

        var endStream = ArrayPool<byte>.Shared.Rent(16);
        endStream[3] = 0;
        endStream[4] = 0x1;
        var endStreamCompletion = new CountingCompletion();
        writer.EnqueueRentedSlice(endStream, 0, 16, flushImmediately: false, completeBatch: true,
            completion: endStreamCompletion);
        Assert.AreEqual(1, output.FlushCount, "END_STREAM DATA flushes without flushImmediately");
        Assert.AreEqual(1, endStreamCompletion.Written);
        ArrayPool<byte>.Shared.Return(endStream);

        var headers = ArrayPool<byte>.Shared.Rent(16);
        headers[3] = 1;
        headers[4] = 0;
        var headersCompletion = new CountingCompletion();
        writer.EnqueueRentedSlice(headers, 0, 16, flushImmediately: false, completeBatch: true,
            completion: headersCompletion);
        Assert.AreEqual(2, output.FlushCount, "HEADERS flushes without flushImmediately");
        Assert.AreEqual(1, headersCompletion.Written);
        ArrayPool<byte>.Shared.Return(headers);

        var noEnd = ArrayPool<byte>.Shared.Rent(16);
        noEnd[3] = 0;
        noEnd[4] = 0;
        var noEndCompletion = new CountingCompletion();
        writer.EnqueueRentedSlice(noEnd, 0, 16, flushImmediately: false, completeBatch: true,
            completion: noEndCompletion);
        Assert.AreEqual(2, output.FlushCount, "mid-message DATA without flushImmediately does not flush");
        Assert.AreEqual(1, noEndCompletion.Written);
        ArrayPool<byte>.Shared.Return(noEnd);
    }

    [TestMethod]
    public async Task CompleteBatch_WhileSocketBusy_FallsBackToChannelAndKeepsOrder()
    {
        await using var output = new HoldingStream();
        await using var writer = new Http2FrameWriter(output);

        var primer = ArrayPool<byte>.Shared.Rent(PrimerBytes);
        writer.EnqueueRented(primer, PrimerBytes);
        await output.WaitForWriteStartedAsync();

        var completion = new CountingCompletion();
        var first = ArrayPool<byte>.Shared.Rent(16);
        completion.Buffer = first;
        Array.Fill(first, (byte)0x11);
        writer.EnqueueRentedSlice(first, 0, 16, completeBatch: true, completion: completion);

        Assert.AreEqual(0, completion.Written, "busy socket must queue the batch instead of writing inline");
        Assert.AreEqual(1, writer.PendingFrameCount);

        var second = ArrayPool<byte>.Shared.Rent(16);
        Array.Fill(second, (byte)0x22);
        writer.EnqueueRentedSlice(second, 0, 16, completeBatch: true);

        output.Release();
        await writer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        CollectionAssert.AreEqual(new[] { PrimerBytes, 16, 16 }, output.WriteLengths.ToArray(),
            "queued batches write in enqueue order");
        Assert.AreEqual(1, completion.Written, "queued completion signals once after the drain writes it");
        Assert.AreEqual((byte)0x11, output.Written[PrimerBytes]);
        Assert.AreEqual((byte)0x22, output.Written[PrimerBytes + 16]);
        Assert.AreSame(first, completion.Buffer);
        ArrayPool<byte>.Shared.Return(first);
    }

    [TestMethod]
    public async Task CompleteBatch_ConcurrentFrameDuringInlineWrite_IsOrderedAfterIt()
    {
        await using var output = new HoldingStream();
        await using var writer = new Http2FrameWriter(output);

        var completion = new CountingCompletion();
        var inline = ArrayPool<byte>.Shared.Rent(16);
        Array.Fill(inline, (byte)0x33);
        var inlineDone = completion.Signal.Task;

        writer.EnqueueRentedSlice(inline, 0, 16, completeBatch: true, completion: completion);
        await output.WaitForWriteStartedAsync();

        var queued = ArrayPool<byte>.Shared.Rent(16);
        Array.Fill(queued, (byte)0x44);
        writer.EnqueueRentedSlice(queued, 0, 16, completeBatch: true);
        Assert.AreEqual(1, writer.PendingFrameCount,
            "a frame arriving during the inline write must wait in the channel");

        output.Release();
        await inlineDone.WaitAsync(TimeSpan.FromSeconds(5));
        await writer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        CollectionAssert.AreEqual(new[] { 16, 16 }, output.WriteLengths.ToArray());
        Assert.AreEqual((byte)0x33, output.Written[0], "inline batch goes first");
        Assert.AreEqual((byte)0x44, output.Written[16], "concurrent frame follows the inline batch");
        Assert.AreEqual(1, completion.Written);
        ArrayPool<byte>.Shared.Return(inline);
    }

    [TestMethod]
    public async Task CompleteBatch_InlineWriteFault_FaultsWriterSignalsCompletionAndReturnsPlainRent()
    {
        var failing = new FailingStream();
        await using var writer = new Http2FrameWriter(failing);

        var completion = new CountingCompletion();
        var owned = ArrayPool<byte>.Shared.Rent(16);
        completion.Buffer = owned;
        writer.EnqueueRentedSlice(owned, 0, 16, completeBatch: true, completion: completion);

        Assert.AreEqual(1, completion.Written, "completion must signal even when the inline write faults");
        Assert.IsInstanceOfType<IOException>(writer.WriterFault);
        Assert.AreEqual(0, writer.PendingFrameCount);
        Assert.AreEqual(0, writer.RentReturns, "completion-owned buffer stays with its owner");
        Assert.AreSame(owned, completion.Buffer);
        await Assert.ThrowsExactlyAsync<IOException>(() => writer.Completion.WaitAsync(TimeSpan.FromSeconds(5)));

        var plain = ArrayPool<byte>.Shared.Rent(16);
        writer.EnqueueRentedSlice(plain, 0, 16, completeBatch: true);
        Assert.AreEqual(1, writer.RentReturns, "a completion-less faulted batch returns its rent");
        Assert.AreEqual(0, writer.PendingFrameCount);

        ArrayPool<byte>.Shared.Return(owned);
    }

    [TestMethod]
    public async Task CompleteBatch_DisposeDuringInlineWrite_CancelsAndSignalsCompletion()
    {
        var output = new HoldingStream();
        var writer = new Http2FrameWriter(output);

        var completion = new CountingCompletion();
        var owned = ArrayPool<byte>.Shared.Rent(16);
        completion.Buffer = owned;
        writer.EnqueueRentedSlice(owned, 0, 16, completeBatch: true, completion: completion);
        await output.WaitForWriteStartedAsync();

        await writer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await completion.Signal.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(1, completion.Written, "cancelled inline write still signals completion once");
        Assert.AreEqual(0, writer.PendingFrameCount);
        Assert.AreSame(owned, completion.Buffer, "cancelled completion keeps ownership of its slot buffer");
        ArrayPool<byte>.Shared.Return(owned);
        await output.DisposeAsync();
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task ObservedBatchWriteCounts_ReportSameValuesAsWriterCounters()
    {
        await using var output = new HoldingStream();
        var writer = new Http2FrameWriter(output);
        try
        {
            Http2FrameWriter.ObserveBatchWriteCounts(out var inlineBefore, out var queuedBefore);

            var inline = ArrayPool<byte>.Shared.Rent(16);
            writer.EnqueueRentedSlice(inline, 0, 16, completeBatch: true);
            await output.WaitForWriteStartedAsync();

            var queued = ArrayPool<byte>.Shared.Rent(16);
            writer.EnqueueRentedSlice(queued, 0, 16, completeBatch: true);

            Assert.AreEqual(1, writer.InlineBatchWrites);
            Assert.AreEqual(1, writer.QueuedBatchWrites);

            Http2FrameWriter.ObserveBatchWriteCounts(out var inlineObserved, out var queuedObserved);
            Assert.AreEqual(writer.InlineBatchWrites, inlineObserved - inlineBefore,
                "observed inline batch writes must match the writer's internal counter");
            Assert.AreEqual(writer.QueuedBatchWrites, queuedObserved - queuedBefore,
                "observed queued batch writes must match the writer's internal counter");
        }
        finally
        {
            output.Release();
            await writer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task ObservedBatchWriteCounts_AfterWriterDisposed_CountsRetiredEntriesOnce()
    {
        await using var output = new HoldingStream();
        Http2FrameWriter.ObserveBatchWriteCounts(out var inlineBefore, out var queuedBefore);

        var writer = new Http2FrameWriter(output);
        var inline = ArrayPool<byte>.Shared.Rent(16);
        writer.EnqueueRentedSlice(inline, 0, 16, completeBatch: true);
        await output.WaitForWriteStartedAsync();

        var queued = ArrayPool<byte>.Shared.Rent(16);
        writer.EnqueueRentedSlice(queued, 0, 16, completeBatch: true);

        var expectedInline = writer.InlineBatchWrites;
        var expectedQueued = writer.QueuedBatchWrites;
        output.Release();
        await writer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        Http2FrameWriter.ObserveBatchWriteCounts(out var inlineAfter, out var queuedAfter);
        Assert.AreEqual(expectedInline, inlineAfter - inlineBefore,
            "retired inline batch writes must be counted exactly once");
        Assert.AreEqual(expectedQueued, queuedAfter - queuedBefore,
            "retired queued batch writes must be counted exactly once");
    }

    private sealed class CountingCompletion : Http2FrameWriter.IBatchWriteCompletion
    {
        public TaskCompletionSource Signal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Written { get; private set; }
        public byte[]? Buffer { get; set; }

        public void OnBatchWritten()
        {
            Written++;
            Signal.TrySetResult();
        }
    }

    private sealed class RecordingStream : Stream
    {
        private readonly MemoryStream written = new();
        public int WriteCount { get; private set; }
        public int FlushCount { get; private set; }
        public byte[] Written => written.ToArray();
        public int WrittenLength => (int)written.Length;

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

    private sealed class HoldingStream : Stream
    {
        private readonly MemoryStream written = new();
        private readonly TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);


        public int FlushCount { get; private set; }
        public System.Collections.Generic.List<int> WriteLengths { get; } = new();
        public byte[] Written => written.ToArray();

        public void Release() => gate.TrySetResult();
        public Task WaitForWriteStartedAsync() => started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            started.TrySetResult();
            await gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            WriteLengths.Add(buffer.Length);
            written.Write(buffer.Span);
        }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            FlushCount++;
            return Task.CompletedTask;
        }

        public override void Flush() => FlushCount++;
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

    private sealed class FailingStream : Stream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromException(new IOException("socket write failed"));

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new IOException("socket write failed");

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
