using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Net.Http.Tests;

[TestClass]
public sealed class Http2OutboundCoalescingTests
{
    private const byte DataFrame = 0;
    private const byte HeadersFrame = 1;
    private const byte PingFrame = 6;
    private const byte WindowUpdateFrame = 8;
    private const byte EndStreamFlag = 0x1;
    private const byte EndHeadersFlag = 0x4;

    [TestMethod]
    [Timeout(30000)]
    public async Task Http2OutboundCoalescesQueuedHeadersAndWindowUpdate()
    {
        RecordingDuplexStream stream = new();
        using Http2Connection connection = new(stream, static () => { });
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(10));
        byte[] pingPayload = [1, 2, 3, 4, 5, 6, 7, 8];
        byte[] headersPayload = [0x82, 0x84, 0x86, 0x41, 0x01];
        byte[] windowPayload = [0, 0, 0x10, 0];

        stream.BlockNextWrite();
        await connection.WriteFrameAsync(PingFrame, 0, 0, pingPayload, cancel.Token);
        await stream.WriteEntered.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);

        await connection.WriteFrameAsync(HeadersFrame, EndHeadersFlag | EndStreamFlag, 1, headersPayload, cancel.Token);
        await connection.WriteFrameAsync(WindowUpdateFrame, 0, 1, windowPayload, cancel.Token);

        stream.ReleaseBlockedWrite();
        await stream.WaitForFlushCountAsync(1, cancel.Token);

        byte[][] writes = stream.Writes;
        Assert.AreEqual(2, writes.Length);
        CollectionAssert.AreEqual(Frame(PingFrame, 0, 0, pingPayload), writes[0]);
        byte[] expected = Concat(
            Frame(HeadersFrame, EndHeadersFlag | EndStreamFlag, 1, headersPayload),
            Frame(WindowUpdateFrame, 0, 1, windowPayload));
        CollectionAssert.AreEqual(expected, writes[1]);
        Assert.AreEqual(1, stream.FlushCount);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task Http2OutboundSplitsBatchesAt16384Bytes()
    {
        RecordingDuplexStream stream = new();
        using Http2Connection connection = new(stream, static () => { });
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(10));
        byte[] payload = new byte[16384];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i & 0xFF);
        }

        await connection.WriteFrameAsync(DataFrame, 0, 1, payload, cancel.Token);
        await stream.WaitForFlushCountAsync(2, cancel.Token);

        byte[][] writes = stream.Writes;
        Assert.AreEqual(2, writes.Length);
        Assert.AreEqual(16384, writes[0].Length);
        Assert.AreEqual(9, writes[1].Length);
        foreach (byte[] write in writes)
        {
            Assert.IsTrue(write.Length <= 16384);
        }

        CollectionAssert.AreEqual(Frame(DataFrame, 0, 1, payload), Concat(writes[0], writes[1]));
        Assert.AreEqual(2, stream.FlushCount);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task Http2OutboundCanceledTokenDoesNotWrite()
    {
        RecordingDuplexStream stream = new();
        using Http2Connection connection = new(stream, static () => { });
        using CancellationTokenSource cancel = new();
        cancel.Cancel();

        await AssertCanceledAsync(() => connection.WriteFrameAsync(PingFrame, 0, 0, new byte[8], cancel.Token));
        Assert.AreEqual(0, stream.Writes.Length);
        Assert.AreEqual(0, stream.FlushCount);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task Http2OutboundCancellationWhileWaitingForSpaceDropsOnlyTheCanceledFrame()
    {
        RecordingDuplexStream stream = new();
        using Http2Connection connection = new(stream, static () => { });
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(10));
        stream.BlockNextWrite();
        await connection.WriteFrameAsync(PingFrame, 0, 0, new byte[8], cancel.Token);
        await stream.WriteEntered.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);

        byte[] big = new byte[16384];
        for (int i = 0; i < 3; i++)
        {
            await connection.WriteFrameAsync(DataFrame, 0, 1, big, cancel.Token);
        }

        using CancellationTokenSource blockedCancel = new();
        Task blocked = connection.WriteFrameAsync(DataFrame, 0, 1, big, blockedCancel.Token);
        Assert.IsFalse(blocked.IsCompleted);
        blockedCancel.Cancel();
        await AssertCanceledAsync(() => blocked);

        stream.ReleaseBlockedWrite();
        int expectedBytes = 17 + (3 * 16393);
        await stream.WaitForTotalBytesAsync(expectedBytes, cancel.Token);

        byte[] all = Concat(stream.Writes);
        Assert.AreEqual(expectedBytes, all.Length);
        List<(byte Type, int Length)> frames = ParseFrames(all);
        Assert.AreEqual(4, frames.Count);
        Assert.AreEqual(PingFrame, frames[0].Type);
        Assert.AreEqual(DataFrame, frames[1].Type);
        Assert.AreEqual(DataFrame, frames[2].Type);
        Assert.AreEqual(DataFrame, frames[3].Type);
        Assert.AreEqual(16384, frames[3].Length);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task Http2OutboundDisposeDropsPendingBatch()
    {
        RecordingDuplexStream stream = new();
        Http2Connection connection = new(stream, static () => { });
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(10));
        stream.BlockNextWrite();
        await connection.WriteFrameAsync(PingFrame, 0, 0, new byte[8], cancel.Token);
        await stream.WriteEntered.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        await connection.WriteFrameAsync(HeadersFrame, EndHeadersFlag, 1, new byte[] { 1, 2, 3 }, cancel.Token);

        Task dispose = Task.Run(connection.Dispose);
        await dispose.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);

        byte[][] writes = stream.Writes;
        Assert.AreEqual(1, writes.Length);
        Assert.AreEqual(17, writes[0].Length);
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => connection.WriteFrameAsync(PingFrame, 0, 0, new byte[8], cancel.Token));
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task Http2OutboundConcurrentStreamWritesShareOneFlushAfterQueueDrains()
    {
        ManualSynchronizationContext context = new();
        SynchronizationContext? previous = SynchronizationContext.Current;
        RecordingDuplexStream stream = new();
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            using Http2Connection connection = new(stream, static () => { });
            using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(10));
            byte[] firstPayload = [1, 2, 3, 4, 5, 6, 7, 8];
            byte[] secondPayload = [0, 0, 0x10, 0];

            Task first = connection.WriteFrameAsync(
                HeadersFrame, EndHeadersFlag | EndStreamFlag, 1, firstPayload, cancel.Token);
            await first.ConfigureAwait(false);
            Assert.IsTrue(context.RunNext());
            Assert.AreEqual(1, stream.Writes.Length);
            Assert.AreEqual(0, stream.FlushCount);

            Task second = connection.WriteFrameAsync(WindowUpdateFrame, 0, 3, secondPayload, cancel.Token);
            await second.ConfigureAwait(false);
            Assert.AreEqual(1, stream.Writes.Length);
            Assert.AreEqual(0, stream.FlushCount);

            Assert.IsTrue(context.RunNext());
            Assert.AreEqual(2, stream.Writes.Length);
            Assert.AreEqual(0, stream.FlushCount);
            Assert.IsTrue(context.RunNext());
            byte[][] writes = stream.Writes;
            Assert.AreEqual(2, writes.Length);
            CollectionAssert.AreEqual(
                Frame(HeadersFrame, EndHeadersFlag | EndStreamFlag, 1, firstPayload), writes[0]);
            CollectionAssert.AreEqual(Frame(WindowUpdateFrame, 0, 3, secondPayload), writes[1]);
            Assert.AreEqual(1, stream.FlushCount);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task Http2OutboundConcurrentHeadersCoalesceAcrossDeferralWindow()
    {
        ManualSynchronizationContext context = new();
        SynchronizationContext? previous = SynchronizationContext.Current;
        RecordingDuplexStream stream = new();
        SynchronizationContext.SetSynchronizationContext(context);
        Http2Connection? connection = null;
        int reservations = 0;
        try
        {
            connection = new Http2Connection(stream, static () => { });
            using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(10));
            Assert.IsTrue(connection.TryAcquireStream());
            reservations++;
            Assert.IsTrue(connection.TryAcquireStream());
            reservations++;
            byte[] firstPayload = [1, 2, 3];
            byte[] secondPayload = [4, 5, 6, 7];
            byte[] thirdPayload = [8, 9];

            Task first = connection.WriteFrameAsync(
                HeadersFrame, EndHeadersFlag, 1, firstPayload, cancel.Token);
            await first.ConfigureAwait(false);
            Assert.IsTrue(context.RunNext());
            Assert.AreEqual(1, stream.Writes.Length);
            Assert.AreEqual(0, stream.FlushCount);

            Task second = connection.WriteFrameAsync(
                HeadersFrame, EndHeadersFlag, 3, secondPayload, cancel.Token);
            await second.ConfigureAwait(false);
            Assert.IsTrue(context.RunNext());
            Assert.AreEqual(2, stream.Writes.Length);
            Assert.AreEqual(0, stream.FlushCount);

            Task third = connection.WriteFrameAsync(
                HeadersFrame, EndHeadersFlag, 5, thirdPayload, cancel.Token);
            await third.ConfigureAwait(false);
            Assert.IsTrue(context.RunNext());
            Assert.AreEqual(3, stream.Writes.Length);
            Assert.AreEqual(0, stream.FlushCount);

            int pump = 0;
            while (stream.FlushCount == 0 && pump++ < 64)
            {
                Assert.IsTrue(context.RunNext());
            }

            byte[][] writes = stream.Writes;
            Assert.AreEqual(3, writes.Length);
            CollectionAssert.AreEqual(Frame(HeadersFrame, EndHeadersFlag, 1, firstPayload), writes[0]);
            CollectionAssert.AreEqual(Frame(HeadersFrame, EndHeadersFlag, 3, secondPayload), writes[1]);
            CollectionAssert.AreEqual(Frame(HeadersFrame, EndHeadersFlag, 5, thirdPayload), writes[2]);
            Assert.AreEqual(1, stream.FlushCount);
        }
        finally
        {
            if (connection is not null)
            {
                for (int i = 0; i < reservations; i++)
                {
                    connection.ReleaseReservation();
                }

                connection.Dispose();
            }

            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task Http2OutboundLoneHeadersWriteFlushesAfterSingleDeferralYield()
    {
        ManualSynchronizationContext context = new();
        SynchronizationContext? previous = SynchronizationContext.Current;
        RecordingDuplexStream stream = new();
        SynchronizationContext.SetSynchronizationContext(context);
        Http2Connection? connection = null;
        bool reserved = false;
        try
        {
            connection = new Http2Connection(stream, static () => { });
            using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(10));
            reserved = connection.TryAcquireStream();
            Assert.IsTrue(reserved);
            byte[] payload = [1, 2, 3, 4, 5];

            Task write = connection.WriteFrameAsync(
                HeadersFrame, EndHeadersFlag, 1, payload, cancel.Token);
            await write.ConfigureAwait(false);
            Assert.IsTrue(context.RunNext());
            Assert.AreEqual(1, stream.Writes.Length);
            Assert.AreEqual(0, stream.FlushCount);

            Assert.IsTrue(context.RunNext());
            byte[][] writes = stream.Writes;
            Assert.AreEqual(1, writes.Length);
            CollectionAssert.AreEqual(Frame(HeadersFrame, EndHeadersFlag, 1, payload), writes[0]);
            Assert.AreEqual(1, stream.FlushCount);
        }
        finally
        {
            if (connection is not null)
            {
                if (reserved)
                {
                    connection.ReleaseReservation();
                }

                connection.Dispose();
            }

            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task Http2OutboundLoneSmallWriteStillFlushes()
    {
        RecordingDuplexStream stream = new();
        using Http2Connection connection = new(stream, static () => { });
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(10));
        byte[] payload = [1, 2, 3, 4, 5, 6, 7, 8];

        await connection.WriteFrameAsync(PingFrame, 0, 0, payload, cancel.Token);
        await stream.WaitForFlushCountAsync(1, cancel.Token);

        byte[][] writes = stream.Writes;
        Assert.AreEqual(1, writes.Length);
        CollectionAssert.AreEqual(Frame(PingFrame, 0, 0, payload), writes[0]);
        Assert.AreEqual(1, stream.FlushCount);
    }

    private static async Task AssertCanceledAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
            return;
        }

        Assert.Fail("Expected the write to be canceled.");
    }

    private static byte[] Frame(byte type, byte flags, int streamId, byte[] payload)
    {
        byte[] frame = new byte[9 + payload.Length];
        frame[0] = (byte)((payload.Length >> 16) & 0xFF);
        frame[1] = (byte)((payload.Length >> 8) & 0xFF);
        frame[2] = (byte)(payload.Length & 0xFF);
        frame[3] = type;
        frame[4] = flags;
        frame[5] = (byte)((streamId >> 24) & 0x7F);
        frame[6] = (byte)((streamId >> 16) & 0xFF);
        frame[7] = (byte)((streamId >> 8) & 0xFF);
        frame[8] = (byte)(streamId & 0xFF);
        payload.CopyTo(frame, 9);
        return frame;
    }

    private static byte[] Concat(params byte[][] chunks)
    {
        int total = 0;
        foreach (byte[] chunk in chunks)
        {
            total += chunk.Length;
        }

        byte[] all = new byte[total];
        int offset = 0;
        foreach (byte[] chunk in chunks)
        {
            chunk.CopyTo(all, offset);
            offset += chunk.Length;
        }

        return all;
    }

    private static List<(byte Type, int Length)> ParseFrames(byte[] all)
    {
        List<(byte Type, int Length)> frames = new();
        int offset = 0;
        while (offset < all.Length)
        {
            Assert.IsTrue(offset + 9 <= all.Length);
            int length = (all[offset] << 16) | (all[offset + 1] << 8) | all[offset + 2];
            byte type = all[offset + 3];
            frames.Add((type, length));
            offset += 9 + length;
        }

        return frames;
    }

    private sealed class ManualSynchronizationContext : SynchronizationContext
    {
        private readonly Queue<(SendOrPostCallback Callback, object? State)> _queue = new();

        public override void Post(SendOrPostCallback d, object? state)
        {
            lock (_queue)
            {
                _queue.Enqueue((d, state));
            }
        }

        public override void Send(SendOrPostCallback d, object? state) => d(state);

        public bool RunNext()
        {
            (SendOrPostCallback Callback, object? State) item;
            lock (_queue)
            {
                if (_queue.Count == 0)
                {
                    return false;
                }

                item = _queue.Dequeue();
            }

            SynchronizationContext? previous = Current;
            SetSynchronizationContext(this);
            try
            {
                item.Callback(item.State);
            }
            finally
            {
                SetSynchronizationContext(previous);
            }

            return true;
        }
    }

    private sealed class RecordingDuplexStream : Stream
    {
        private readonly object _sync = new();
        private readonly List<byte[]> _writes = new();
        private TaskCompletionSource _signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource _writeEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource _releaseWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _blockWrite;
        private bool _disposed;
        private int _flushCount;
        private int _totalBytes;

        public Task WriteEntered
        {
            get
            {
                lock (_sync)
                {
                    return _writeEntered.Task;
                }
            }
        }

        public int FlushCount
        {
            get
            {
                lock (_sync)
                {
                    return _flushCount;
                }
            }
        }

        public byte[][] Writes
        {
            get
            {
                lock (_sync)
                {
                    return _writes.ToArray();
                }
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

        public void BlockNextWrite()
        {
            lock (_sync)
            {
                _blockWrite = true;
                _writeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _releaseWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        public void ReleaseBlockedWrite()
        {
            lock (_sync)
            {
                _releaseWrite.TrySetResult();
            }
        }

        public async Task WaitForFlushCountAsync(int expected, CancellationToken cancellationToken)
        {
            while (true)
            {
                Task wait;
                lock (_sync)
                {
                    if (_flushCount >= expected)
                    {
                        return;
                    }

                    wait = _signal.Task;
                }

                await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public async Task WaitForTotalBytesAsync(int expected, CancellationToken cancellationToken)
        {
            while (true)
            {
                Task wait;
                lock (_sync)
                {
                    if (_totalBytes >= expected)
                    {
                        return;
                    }

                    wait = _signal.Task;
                }

                await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public override void Flush()
        {
        }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            TaskCompletionSource signal;
            lock (_sync)
            {
                if (_disposed)
                {
                    throw new ObjectDisposedException(nameof(RecordingDuplexStream));
                }

                _flushCount++;
                signal = SwapSignalLocked();
            }

            signal.TrySetResult();
            return Task.CompletedTask;
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            TaskCompletionSource? entered = null;
            Task? release = null;
            TaskCompletionSource signal;
            lock (_sync)
            {
                if (_disposed)
                {
                    throw new ObjectDisposedException(nameof(RecordingDuplexStream));
                }

                byte[] copy = buffer.ToArray();
                _writes.Add(copy);
                _totalBytes += copy.Length;
                if (_blockWrite)
                {
                    _blockWrite = false;
                    entered = _writeEntered;
                    release = _releaseWrite.Task;
                }

                signal = SwapSignalLocked();
            }

            signal.TrySetResult();
            entered?.TrySetResult();
            if (release is not null)
            {
                await release.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            lock (_sync)
            {
                if (_disposed)
                {
                    throw new ObjectDisposedException(nameof(RecordingDuplexStream));
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            TaskCompletionSource signal;
            lock (_sync)
            {
                _disposed = true;
                _releaseWrite.TrySetResult();
                signal = SwapSignalLocked();
            }

            signal.TrySetResult();
            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync()
        {
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
            return default;
        }

        private TaskCompletionSource SwapSignalLocked()
        {
            TaskCompletionSource previous = _signal;
            _signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return previous;
        }
    }
}
