using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Net.Http.Tests;

[TestClass]
public sealed class Http2ConnectionLifecycleTests
{
    private const byte DataFrame = 0;
    private const byte ResetStreamFrame = 3;
    private const byte PingFrame = 6;
    private const byte WindowUpdateFrame = 8;

    private static readonly List<(string Name, string Value)> MinimalFields =
    [
        (":method", "GET"),
        (":scheme", "https"),
        (":authority", "example.test"),
        (":path", "/"),
    ];

    [TestMethod]
    public void TryAcquireAndReleaseReservationSignalOnlyWhenIdle()
    {
        StubDuplexStream transport = new();
        int stateChanges = 0;
        using Http2Connection connection = new(transport, () => Interlocked.Increment(ref stateChanges));

        Assert.IsTrue(connection.TryAcquireStream());
        Assert.IsTrue(connection.TryAcquireStream());
        Assert.AreEqual(2, connection.ActiveStreams);
        connection.ReleaseReservation();
        Assert.AreEqual(1, connection.ActiveStreams);
        Assert.AreEqual(0, Volatile.Read(ref stateChanges));
        connection.ReleaseReservation();
        Assert.AreEqual(0, connection.ActiveStreams);
        Assert.AreEqual(1, Volatile.Read(ref stateChanges));

        connection.RetireConn();
        Assert.IsTrue(connection.IsRetired);
        Assert.AreEqual(2, Volatile.Read(ref stateChanges));
        Assert.IsFalse(connection.TryAcquireStream());
        Assert.AreEqual(0, connection.ActiveStreams);
    }

    [TestMethod]
    public void CompleteResponseBodyWithDisposeEarlyReturnsBufferedChunks()
    {
        StubDuplexStream transport = new();
        using Http2Connection connection = new(transport, static () => { });
        Assert.IsTrue(connection.TryAcquireStream());
        using HttpRequestMessage request = new(HttpMethod.Get, "https://example.test/");
        Http2Stream stream = connection.CreateStream(request, DecompressionMethods.None);
        stream.CurrentChunk = ArrayPool<byte>.Shared.Rent(8);
        stream.CurrentOffset = 3;
        stream.CurrentLength = 8;
        stream.Queue.Enqueue((ArrayPool<byte>.Shared.Rent(4), 4));
        stream.Queue.Enqueue((ArrayPool<byte>.Shared.Rent(2), 2));

        connection.CompleteResponseBody(stream, disposeEarly: true);

        Assert.IsTrue(stream.BodyClosed);
        Assert.IsNull(stream.CurrentChunk);
        Assert.AreEqual(0, stream.CurrentOffset);
        Assert.AreEqual(0, stream.CurrentLength);
        Assert.AreEqual(0, stream.Queue.Count);
        Assert.IsTrue(stream.Released);
        Assert.AreEqual(0, connection.ActiveStreams);

        connection.CompleteResponseBody(stream, disposeEarly: false);
        Assert.AreEqual(0, connection.ActiveStreams);
    }

    [TestMethod]
    public async Task AbortStreamSendsResetOnlyForStartedUnendedStream()
    {
        StubDuplexStream transport = new();
        using Http2Connection connection = new(transport, static () => { });
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(10));
        using HttpRequestMessage request = new(HttpMethod.Get, "https://example.test/");
        Http2Stream stream = connection.CreateStream(request, DecompressionMethods.None);

        connection.AbortStream(stream);
        Assert.AreEqual(0, transport.TotalBytes);

        stream.Id = 3;
        stream.Ended = true;
        connection.AbortStream(stream);
        Assert.AreEqual(0, transport.TotalBytes);

        stream.Ended = false;
        connection.AbortStream(stream);
        await WaitUntilAsync(() => transport.TotalBytes >= 13, cancel.Token);
        List<(byte Type, int StreamId, byte[] Payload)> frames = transport.ParseFrames();
        Assert.AreEqual(1, frames.Count);
        Assert.AreEqual(ResetStreamFrame, frames[0].Type);
        Assert.AreEqual(3, frames[0].StreamId);
        CollectionAssert.AreEqual(new byte[] { 0, 0, 0, 8 }, frames[0].Payload);
    }

    [TestMethod]
    public async Task GrantReceiveCreditWritesConnectionAndStreamUpdatesUntilEnded()
    {
        StubDuplexStream transport = new();
        using Http2Connection connection = new(transport, static () => { });
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(10));
        using HttpRequestMessage request = new(HttpMethod.Get, "https://example.test/");
        Http2Stream stream = connection.CreateStream(request, DecompressionMethods.None);
        stream.Id = 1;

        await connection.GrantReceiveCreditAsync(stream, 0, cancel.Token);
        Assert.AreEqual(0, transport.TotalBytes);

        await connection.GrantReceiveCreditAsync(stream, 100, cancel.Token);
        Assert.AreEqual(0, transport.TotalBytes, "Credit below both thresholds must be suppressed.");

        await connection.GrantReceiveCreditAsync(stream, 32667, cancel.Token);
        await WaitUntilAsync(() => transport.TotalBytes >= 13, cancel.Token);
        List<(byte Type, int StreamId, byte[] Payload)> frames = transport.ParseFrames();
        Assert.AreEqual(1, frames.Count);
        Assert.AreEqual(WindowUpdateFrame, frames[0].Type);
        Assert.AreEqual(1, frames[0].StreamId);
        CollectionAssert.AreEqual(new byte[] { 0, 0, 0x7F, 0xFF }, frames[0].Payload);

        stream.Ended = true;
        int before = transport.TotalBytes;
        await connection.GrantReceiveCreditAsync(stream, 50, cancel.Token);
        Assert.AreEqual(before, transport.TotalBytes, "Ended streams and below-threshold connection credit must be suppressed.");

        await connection.GrantReceiveCreditAsync(stream, 524288 - 32817, cancel.Token);
        await WaitUntilAsync(() => transport.TotalBytes >= before + 13, cancel.Token);
        List<(byte Type, int StreamId, byte[] Payload)> endedFrames = transport.ParseFrames();
        Assert.AreEqual(2, endedFrames.Count);
        Assert.AreEqual(WindowUpdateFrame, endedFrames[1].Type);
        Assert.AreEqual(0, endedFrames[1].StreamId);
        CollectionAssert.AreEqual(new byte[] { 0, 0x08, 0, 0 }, endedFrames[1].Payload);
    }

    [TestMethod]
    public async Task GrantReceiveCreditAndResetSwallowFaultedOutboundObjectDisposedException()
    {
        StubDuplexStream transport = new() { WriteFailure = new ObjectDisposedException("transport") };
        using Http2Connection connection = new(transport, static () => { });
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(10));
        using HttpRequestMessage request = new(HttpMethod.Get, "https://example.test/");
        Http2Stream stream = connection.CreateStream(request, DecompressionMethods.None);
        stream.Id = 1;

        await connection.WriteFrameAsync(PingFrame, 0, 0, new byte[8], cancel.Token);
        await WaitUntilAsync(
            async () =>
            {
                try
                {
                    await connection.WriteFrameAsync(PingFrame, 0, 0, new byte[8], cancel.Token);
                    return false;
                }
                catch (ObjectDisposedException)
                {
                    return true;
                }
            },
            cancel.Token);

        await connection.GrantReceiveCreditAsync(stream, 16, cancel.Token);
        await connection.ResetStreamAsync(1, 8, cancel.Token);
        Assert.IsFalse(connection.IsClosed);
    }

    [TestMethod]
    public async Task LifetimeCancellationDuringDisposalIsSwallowedByCreditAndReset()
    {
        TaskCompletionSource disposeGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        StubDuplexStream transport = new() { DisposeGate = disposeGate.Task };
        Http2Connection connection = new(transport, static () => { });
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(10));
        using HttpRequestMessage request = new(HttpMethod.Get, "https://example.test/");
        Http2Stream stream = connection.CreateStream(request, DecompressionMethods.None);
        stream.Id = 1;

        Task dispose = Task.Run(connection.Dispose);
        await transport.DisposeEntered.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.IsFalse(connection.IsClosed);

        await connection.GrantReceiveCreditAsync(stream, 16, cancel.Token);
        await connection.ResetStreamAsync(1, 8, cancel.Token);

        disposeGate.TrySetResult();
        await dispose.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
        Assert.IsTrue(connection.IsClosed);
    }

    [TestMethod]
    public async Task SendRequestAsyncFailsBodyWhenStreamIsReset()
    {
        StubDuplexStream transport = new();
        using Http2Connection connection = new(transport, static () => { });
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(10));
        using HttpRequestMessage request = new(HttpMethod.Post, "https://example.test/")
        {
            Content = new StringContent("payload"),
        };
        Assert.IsTrue(connection.TryAcquireStream());
        Http2Stream stream = connection.CreateStream(request, DecompressionMethods.None);
        stream.ResetCode = 8;

        HttpRequestException error = await Assert.ThrowsExactlyAsync<HttpRequestException>(
            () => connection.SendRequestAsync(stream, MinimalFields, cancel.Token));
        Assert.AreEqual(HttpRequestError.HttpProtocolError, error.HttpRequestError);
        Assert.IsTrue(error.Message.Contains("reset", StringComparison.OrdinalIgnoreCase), error.Message);
    }

    [TestMethod]
    public async Task SendRequestAsyncRethrowsStreamErrorWhileSendingBody()
    {
        StubDuplexStream transport = new();
        using Http2Connection connection = new(transport, static () => { });
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(10));
        using HttpRequestMessage request = new(HttpMethod.Post, "https://example.test/")
        {
            Content = new StringContent("payload"),
        };
        Assert.IsTrue(connection.TryAcquireStream());
        Http2Stream stream = connection.CreateStream(request, DecompressionMethods.None);
        InvalidOperationException error = new("stream failed");
        stream.Error = error;

        InvalidOperationException thrown = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => connection.SendRequestAsync(stream, MinimalFields, cancel.Token));
        Assert.AreSame(error, thrown);
    }

    [TestMethod]
    public async Task ResetStreamAsyncDoesNothingOnceConnectionIsClosed()
    {
        StubDuplexStream transport = new();
        Http2Connection connection = new(transport, static () => { });
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(10));
        connection.Dispose();
        Assert.IsTrue(connection.IsClosed);

        await connection.ResetStreamAsync(1, 8, cancel.Token);
        Assert.AreEqual(0, transport.TotalBytes);
    }

    [TestMethod]
    public async Task SendRequestAsyncBlocksOnFlowControlUntilCancelled()
    {
        StubDuplexStream transport = new();
        using Http2Connection connection = new(transport, static () => { });
        using HttpRequestMessage request = new(HttpMethod.Post, "https://example.test/")
        {
            Content = new ByteArrayContent(new byte[70000]),
        };
        Assert.IsTrue(connection.TryAcquireStream());
        Http2Stream stream = connection.CreateStream(request, DecompressionMethods.None);
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(10));
        Task send = connection.SendRequestAsync(stream, MinimalFields, cancel.Token);

        await WaitUntilAsync(() => transport.DataPayloadBytes() == 65535, cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => send);
        Assert.AreEqual(65535, transport.DataPayloadBytes());
    }

    [TestMethod]
    public async Task SendRequestBodyThrowsWhenConnectionClosesDuringFlowControl()
    {
        StubDuplexStream transport = new();
        Http2Connection connection = new(transport, static () => { });
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(10));
        using HttpRequestMessage request = new(HttpMethod.Post, "https://example.test/")
        {
            Content = new ByteArrayContent(new byte[70000]),
        };
        try
        {
            Assert.IsTrue(connection.TryAcquireStream());
            Http2Stream stream = connection.CreateStream(request, DecompressionMethods.None);
            Task send = connection.SendRequestAsync(stream, MinimalFields, cancel.Token);

            await WaitUntilAsync(() => transport.DataPayloadBytes() == 65535, cancel.Token);
            connection.Dispose();
            HttpRequestException error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => send);
            Assert.IsTrue(error.Message.Contains("closed", StringComparison.OrdinalIgnoreCase), error.Message);
        }
        finally
        {
            connection.Dispose();
        }
    }

    [TestMethod]
    public async Task DisposeDuringInFlightSendFailsClosedWithoutObjectDisposedException()
    {
        StubDuplexStream transport = new();
        transport.BlockNextWrite();
        Http2Connection connection = new(transport, static () => { });
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(10));
        using HttpRequestMessage request = new(HttpMethod.Post, "https://example.test/")
        {
            Content = new ByteArrayContent(new byte[200000]),
        };
        try
        {
            Assert.IsTrue(connection.TryAcquireStream());
            Http2Stream stream = connection.CreateStream(request, DecompressionMethods.None);
            Task send = connection.SendRequestAsync(stream, MinimalFields, cancel.Token);

            await transport.WriteEntered.WaitAsync(TimeSpan.FromSeconds(5), cancel.Token);
            Assert.IsFalse(send.IsCompleted);
            connection.Dispose();
            HttpRequestException error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => send);
            Assert.IsTrue(error.Message.Contains("closed", StringComparison.OrdinalIgnoreCase), error.Message);
        }
        finally
        {
            transport.ReleaseBlockedWrite();
            connection.Dispose();
        }
    }

    [TestMethod]
    public async Task WriteFrameAsyncRejectsPayloadLargerThanOutboundBuffer()
    {
        StubDuplexStream transport = new();
        using Http2Connection connection = new(transport, static () => { });
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(10));

        HttpRequestException error = await Assert.ThrowsExactlyAsync<HttpRequestException>(
            () => connection.WriteFrameAsync(DataFrame, 0, 1, new byte[65536], cancel.Token));
        Assert.AreEqual(HttpRequestError.HttpProtocolError, error.HttpRequestError);
    }

    [TestMethod]
    public async Task TransportWriteIOExceptionFailsConnectionAndRegisteredStreams()
    {
        StubDuplexStream transport = new() { WriteFailure = new IOException("transport failed") };
        using Http2Connection connection = new(transport, static () => { });
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(10));
        using HttpRequestMessage request = new(HttpMethod.Get, "https://example.test/");
        Assert.IsTrue(connection.TryAcquireStream());
        Http2Stream stream = connection.CreateStream(request, DecompressionMethods.None);

        await connection.SendRequestAsync(stream, MinimalFields, cancel.Token);
        await WaitUntilAsync(() => connection.IsClosed, cancel.Token);

        Assert.IsNotNull(stream.Error);
        Assert.IsTrue(stream.Error is IOException);
        Assert.IsTrue(stream.ResponseTcs.Task.IsFaulted);
    }

    [TestMethod]
    public async Task TransportWriteUnexpectedExceptionFailsConnectionAndRegisteredStreams()
    {
        StubDuplexStream transport = new() { WriteFailure = new InvalidOperationException("unexpected transport failure") };
        using Http2Connection connection = new(transport, static () => { });
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(10));
        using HttpRequestMessage request = new(HttpMethod.Get, "https://example.test/");
        Assert.IsTrue(connection.TryAcquireStream());
        Http2Stream stream = connection.CreateStream(request, DecompressionMethods.None);

        await connection.SendRequestAsync(stream, MinimalFields, cancel.Token);
        await WaitUntilAsync(() => connection.IsClosed, cancel.Token);

        Assert.IsNotNull(stream.Error);
        Assert.IsTrue(stream.Error is InvalidOperationException);
        Assert.IsTrue(stream.ResponseTcs.Task.IsFaulted);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => connection.WriteFrameAsync(PingFrame, 0, 0, new byte[8], cancel.Token));
    }

    [TestMethod]
    public async Task TransportWriteCancellationFaultsOutboundWithoutClosingConnection()
    {
        StubDuplexStream transport = new() { WriteFailure = new OperationCanceledException("transport canceled") };
        using Http2Connection connection = new(transport, static () => { });
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(10));

        await connection.WriteFrameAsync(PingFrame, 0, 0, new byte[8], cancel.Token);
        await WaitUntilAsync(
            async () =>
            {
                try
                {
                    await connection.WriteFrameAsync(PingFrame, 0, 0, new byte[8], cancel.Token);
                    return false;
                }
                catch (OperationCanceledException)
                {
                    return true;
                }
            },
            cancel.Token);
        Assert.IsFalse(connection.IsClosed);
    }

    [TestMethod]
    public void FailResponseBodyKeepsFirstErrorAndSignalsWaiters()
    {
        StubDuplexStream transport = new();
        using Http2Connection connection = new(transport, static () => { });
        using HttpRequestMessage request = new(HttpMethod.Get, "https://example.test/");
        Http2Stream stream = connection.CreateStream(request, DecompressionMethods.None);
        TaskCompletionSource firstSignal = stream.DataSignal;
        IOException first = new("first");

        Http2Connection.FailResponseBody(stream, first);
        Assert.AreSame(first, stream.Error);
        Assert.IsTrue(firstSignal.Task.IsCompleted);

        TaskCompletionSource secondSignal = stream.DataSignal;
        Http2Connection.FailResponseBody(stream, new IOException("second"));
        Assert.AreSame(first, stream.Error);
        Assert.IsTrue(secondSignal.Task.IsCompleted);
    }

    [TestMethod]
    public async Task ResponseBodyStreamsChunksGrantsCreditAndReleasesOnEnd()
    {
        StubDuplexStream transport = new();
        using Http2Connection connection = new(transport, static () => { });
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(10));
        Assert.IsTrue(connection.TryAcquireStream());
        using HttpRequestMessage request = new(HttpMethod.Get, "https://example.test/");
        Http2Stream stream = connection.CreateStream(request, DecompressionMethods.None);
        stream.Id = 1;
        byte[] chunk = ArrayPool<byte>.Shared.Rent(4);
        new byte[] { 1, 2, 3, 4 }.CopyTo(chunk, 0);
        stream.Queue.Enqueue((chunk, 4));
        stream.Ended = true;
        Http2ResponseBody body = new(connection, stream);

        Assert.IsTrue(body.CanRead);
        Assert.IsFalse(body.CanSeek);
        Assert.IsFalse(body.CanWrite);
        Assert.ThrowsExactly<NotSupportedException>(() => _ = body.Length);
        Assert.ThrowsExactly<NotSupportedException>(() => _ = body.Position);
        Assert.ThrowsExactly<NotSupportedException>(() => { body.Position = 0; });
        Assert.ThrowsExactly<NotSupportedException>(() => body.Seek(0, SeekOrigin.Begin));
        Assert.ThrowsExactly<NotSupportedException>(() => body.SetLength(0));
        Assert.ThrowsExactly<NotSupportedException>(() => body.Write(new byte[1], 0, 1));
        body.Flush();

        byte[] empty = Array.Empty<byte>();
        Assert.AreEqual(0, await body.ReadAsync(empty, cancel.Token));
        byte[] first = new byte[2];
        Assert.AreEqual(2, await body.ReadAsync(first, cancel.Token));
        CollectionAssert.AreEqual(new byte[] { 1, 2 }, first);
        byte[] second = new byte[2];
        Assert.AreEqual(2, body.Read(second, 0, second.Length));
        CollectionAssert.AreEqual(new byte[] { 3, 4 }, second);
        Assert.AreEqual(0, await body.ReadAsync(first, cancel.Token));
        Assert.IsTrue(stream.BodyClosed);
        Assert.IsTrue(stream.Released);
        Assert.AreEqual(0, connection.ActiveStreams);
        Assert.AreEqual(0, transport.TotalBytes, "A small read below the update thresholds must not emit credit.");
        body.Dispose();
    }

    [TestMethod]
    public async Task ResponseBodyDisposeEarlyClearsCurrentChunkAndQueue()
    {
        StubDuplexStream transport = new();
        using Http2Connection connection = new(transport, static () => { });
        Assert.IsTrue(connection.TryAcquireStream());
        using HttpRequestMessage request = new(HttpMethod.Get, "https://example.test/");
        Http2Stream stream = connection.CreateStream(request, DecompressionMethods.None);
        stream.CurrentChunk = ArrayPool<byte>.Shared.Rent(8);
        stream.CurrentOffset = 2;
        stream.CurrentLength = 8;
        stream.Queue.Enqueue((ArrayPool<byte>.Shared.Rent(4), 4));

        Http2ResponseBody body = new(connection, stream);
        body.Dispose();

        Assert.IsTrue(stream.BodyClosed);
        Assert.IsNull(stream.CurrentChunk);
        Assert.AreEqual(0, stream.CurrentOffset);
        Assert.AreEqual(0, stream.CurrentLength);
        Assert.AreEqual(0, stream.Queue.Count);
        Assert.IsTrue(stream.Released);
        Assert.AreEqual(0, connection.ActiveStreams);
    }

    [TestMethod]
    public async Task ResponseBodySurfacesStreamErrorAndReturnsOnCancellation()
    {
        StubDuplexStream transport = new();
        using Http2Connection connection = new(transport, static () => { });
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(10));
        using HttpRequestMessage request = new(HttpMethod.Get, "https://example.test/");
        Http2Stream errored = connection.CreateStream(request, DecompressionMethods.None);
        errored.Error = new InvalidOperationException("boom");
        Http2ResponseBody errorBody = new(connection, errored);
        InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => errorBody.ReadAsync(new byte[4], cancel.Token).AsTask());
        Assert.AreEqual("boom", error.Message);

        Assert.IsTrue(connection.TryAcquireStream());
        Http2Stream pending = connection.CreateStream(request, DecompressionMethods.None);
        pending.Id = 5;
        Http2ResponseBody pendingBody = new(connection, pending);
        Task<int> read = pendingBody.ReadAsync(new byte[4], cancel.Token).AsTask();
        cancel.Cancel();
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => read);
        using CancellationTokenSource timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await WaitUntilAsync(() => transport.ParseFrames().Any(frame => frame.Type == ResetStreamFrame && frame.StreamId == 5), timeout.Token);
    }

    [TestMethod]
    public void IsExpiredHonoursDisabledAndElapsedLifetimes()
    {
        StubDuplexStream transport = new();
        using Http2Connection connection = new(transport, static () => { });
        long now = Environment.TickCount64;

        Assert.IsFalse(connection.IsExpired(TimeSpan.Zero, now + 1000));
        Assert.IsFalse(connection.IsExpired(Timeout.InfiniteTimeSpan, now + 1000));
        Assert.IsTrue(connection.IsExpired(TimeSpan.FromMilliseconds(1), connection.CreatedMs + 1));
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        while (!condition())
        {
            await Task.Delay(10, cancellationToken);
        }
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, CancellationToken cancellationToken)
    {
        while (!await condition())
        {
            await Task.Delay(10, cancellationToken);
        }
    }

    private sealed class StubDuplexStream : Stream
    {
        private readonly object _sync = new();
        private readonly List<byte> _bytes = new();
        private readonly TaskCompletionSource _disposeEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _writeEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource? _writeGate;

        public Exception? WriteFailure { get; set; }

        public Task? DisposeGate { get; set; }

        public Task DisposeEntered => _disposeEntered.Task;

        public Task WriteEntered => _writeEntered.Task;

        public void BlockNextWrite() => _writeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ReleaseBlockedWrite()
        {
            TaskCompletionSource? gate;
            lock (_sync)
            {
                gate = _writeGate;
            }

            gate?.TrySetResult();
        }

        public int TotalBytes
        {
            get
            {
                lock (_sync)
                {
                    return _bytes.Count;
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

        public int DataPayloadBytes()
        {
            int total = 0;
            foreach ((byte Type, int _, byte[] Payload) frame in ParseFrames())
            {
                if (frame.Type == DataFrame)
                {
                    total += frame.Payload.Length;
                }
            }

            return total;
        }

        public List<(byte Type, int StreamId, byte[] Payload)> ParseFrames()
        {
            byte[] all;
            lock (_sync)
            {
                all = _bytes.ToArray();
            }

            List<(byte Type, int StreamId, byte[] Payload)> frames = new();
            int offset = 0;
            while (offset + 9 <= all.Length)
            {
                int length = (all[offset] << 16) | (all[offset + 1] << 8) | all[offset + 2];
                if (offset + 9 + length > all.Length)
                {
                    break;
                }

                byte type = all[offset + 3];
                int streamId = ((all[offset + 5] & 0x7F) << 24) | (all[offset + 6] << 16) | (all[offset + 7] << 8) | all[offset + 8];
                byte[] payload = new byte[length];
                Array.Copy(all, offset + 9, payload, 0, length);
                frames.Add((type, streamId, payload));
                offset += 9 + length;
            }

            return frames;
        }

        public override void Flush()
        {
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Exception? failure = WriteFailure;
            if (failure is not null)
            {
                return new ValueTask(Task.FromException(failure));
            }

            TaskCompletionSource? gate;
            lock (_sync)
            {
                _bytes.AddRange(buffer.ToArray());
                gate = _writeGate;
            }

            if (gate is null)
            {
                return default;
            }

            _writeEntered.TrySetResult();
            return WaitForGateAsync(gate.Task, cancellationToken);
        }

        private static async ValueTask WaitForGateAsync(Task gate, CancellationToken cancellationToken)
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        protected override void Dispose(bool disposing)
        {
            _disposeEntered.TrySetResult();
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            _disposeEntered.TrySetResult();
            if (DisposeGate is Task gate)
            {
                await gate.ConfigureAwait(false);
            }

            base.Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }
    }
}
