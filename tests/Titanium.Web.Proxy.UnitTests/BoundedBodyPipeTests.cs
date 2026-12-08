using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Network.Streams;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public class BoundedBodyPipeTests
{
    [TestMethod]
    public void Dispose_AfterBothEndsCompleted_IgnoresTheSecondComplete()
    {
        var pipe = new BoundedBodyPipe(maxBytes: 64, applyBackpressure: false);
        pipe.CompleteWriter();
        pipe.CompleteReader();

        pipe.Dispose();

        Assert.AreEqual(0, pipe.TotalWritten);
    }

    [TestMethod]
    [Timeout(5_000)]
    public async Task WriteAsync_WithoutBackpressure_DoesNotWaitForAReader()
    {
        using var pipe = new BoundedBodyPipe(maxBytes: 2 * 1024 * 1024, applyBackpressure: false);
        var chunk = new byte[1024 * 1024];
        await pipe.WriteAsync(chunk);
        pipe.CompleteWriter();
        Assert.AreEqual(chunk.Length, pipe.TotalWritten);

        var sink = new CountingSink();
        pipe.ConsumptionSink = sink;
        using var destination = new MemoryStream();
        await pipe.CopyToAsync(destination);
        Assert.AreEqual(chunk.Length, sink.Consumed);
        Assert.AreEqual(1, sink.Completed);
        Assert.AreEqual(chunk.Length, destination.Length);
    }

    private sealed class CountingSink : IBodyConsumptionSink
    {
        internal int Consumed;
        internal int Completed;

        public void OnBytesConsumed(int bytes) => Consumed += bytes;

        public void OnReadCompleted() => Completed++;
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task PoolOverflowAndAbandonedBodies_AreDroppedWithoutThrowing()
    {
        // Exercises the pool's non-happy paths: a shape pool that hits MaxPooledPerShape stops
        // accepting, a body disposed without completing both ends is dropped rather than pooled, and
        // disposing twice is a no-op. None of these may throw, and a later body must still work.
        for (var round = 0; round < 40; round++)
        {
            var abandoned = new BoundedBodyPipe(maxBytes: 4096, applyBackpressure: false);
            await abandoned.WriteAsync(new byte[16]);
            abandoned.Dispose(); // writer and reader both still open -> not recyclable
            abandoned.Dispose(); // idempotent

            using var healthy = new BoundedBodyPipe(maxBytes: 4096, applyBackpressure: false);
            await healthy.WriteAsync(new byte[64]);
            healthy.CompleteWriter();
            using var destination = new MemoryStream();
            await healthy.CopyToAsync(destination);
            Assert.AreEqual(64, destination.Length, $"round {round}");
        }
    }

    [TestMethod]
    [Timeout(20_000)]
    public async Task WriterFaultedBySizeLimit_PropagatesToReader()
    {
        // A body that faults its writer must not be recycled, and the reader must see the failure
        // rather than a silent empty body.
        for (var round = 0; round < 8; round++)
        {
            using var body = new BoundedBodyPipe(maxBytes: 32, applyBackpressure: false);
            await Assert.ThrowsExactlyAsync<BodySizeLimitExceededException>(
                async () => await body.WriteAsync(new byte[64]));

            using var destination = new MemoryStream();
            await Assert.ThrowsExactlyAsync<BodySizeLimitExceededException>(
                async () => await body.CopyToAsync(destination));

            // Still usable for exactly the declared limit afterwards.
            using var next = new BoundedBodyPipe(maxBytes: 32, applyBackpressure: false);
            await next.WriteAsync(new byte[32]);
            next.CompleteWriter();
            using var d2 = new MemoryStream();
            await next.CopyToAsync(d2);
            Assert.AreEqual(32, d2.Length, $"round {round}");
        }
    }

    [TestMethod]
    [Timeout(20_000)]
    public async Task RecycledPipes_DoNotLeakBytesBetweenBodiesUnderChurn()
    {
        // The contract the H2 origin path uses: drain, then dispose (pending.Dispose() runs in the
        // finally after CopyToAsync). With the pipe recycled this must still return exactly the body's own
        // bytes — the failure mode of a premature pool return is a truncated or empty body.
        for (var round = 0; round < 24; round++)
        {
            var payload = new byte[64 * 1024];
            for (var i = 0; i < payload.Length; i++) payload[i] = (byte)(round * 7 + (i % 251));

            using var destination = new MemoryStream();
            using (var body = new BoundedBodyPipe(maxBytes: payload.Length, applyBackpressure: false))
            {
                await body.WriteAsync(payload);
                body.CompleteWriter();
                await body.CopyToAsync(destination);
            }

            Assert.AreEqual(payload.Length, destination.Length, $"round {round} length");
            var actual = destination.ToArray();
            for (var i = 0; i < actual.Length; i++)
                Assert.AreEqual(payload[i], actual[i], $"round {round} byte {i}");
        }
    }

    [TestMethod]
    [Timeout(20_000)]
    public async Task ConcurrentWriteDisposeAndRent_DoesNotRecycleUnderTheWriter()
    {
        // A pending WriteAsync must hold the lease. Dispose may complete the pipe, but it must not
        // Reset and hand that pipe to the next renter until the writer has left.
        // A positive limit sets a real pause threshold. Unlimited pipes use pause 0, which does
        // not wait, so the writer would never still be in flight when Dispose runs.
        var blocking = new BoundedBodyPipe(maxBytes: 1024 * 1024, applyBackpressure: true);
        var chunk = new byte[32 * 1024];
        ValueTask pending = default;
        var started = false;
        for (var i = 0; i < 64 && !started; i++)
        {
            var write = blocking.WriteAsync(chunk);
            if (!write.IsCompletedSuccessfully)
            {
                pending = write;
                started = true;
                break;
            }

            write.GetAwaiter().GetResult();
        }

        Assert.IsTrue(started, "expected a write to wait on backpressure");

        var active = typeof(BoundedBodyPipe).GetField("activeOperations",
            BindingFlags.Instance | BindingFlags.NonPublic);
        var released = typeof(BoundedBodyPipe).GetField("poolReleased",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(active);
        Assert.IsNotNull(released);
        Assert.IsTrue((int)active.GetValue(blocking)! > 0,
            "in-flight WriteAsync must hold the active-operation lease");

        blocking.Dispose();
        var opsAfterDispose = (int)active.GetValue(blocking)!;
        var releasedAfterDispose = (int)released.GetValue(blocking)!;
        Assert.IsFalse(opsAfterDispose > 0 && releasedAfterDispose != 0,
            "the pipe was returned to the pool while a writer was still in flight");

        var marker = new byte[] { 9, 8, 7, 6, 5 };
        using (var rented = new BoundedBodyPipe(maxBytes: 1024 * 1024, applyBackpressure: true))
        {
            if (opsAfterDispose > 0)
            {
                var pipeField = typeof(BoundedBodyPipe).GetField("pipe",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.AreNotSame(pipeField!.GetValue(blocking), pipeField.GetValue(rented));
            }

            await rented.WriteAsync(marker);
            rented.CompleteWriter();
            using var destination = new MemoryStream();
            await rented.CopyToAsync(destination);
            CollectionAssert.AreEqual(marker, destination.ToArray());
        }

        try
        {
            await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException or IOException)
        {
            // Completing the reader from Dispose unblocks the flush; a fault here is acceptable.
        }
    }

    [TestMethod]
    [Timeout(20_000)]
    public async Task DisposeRacingCopy_StillDeliversTheWholeBody()
    {
        // Concurrency check: dispose from another thread while the consumer is draining. The lease must
        // keep the pipe out of the pool until the reader finishes, so the body is never cut short.
        for (var round = 0; round < 12; round++)
        {
            var payload = new byte[64 * 1024];
            for (var i = 0; i < payload.Length; i++) payload[i] = (byte)(round * 11 + (i % 241));

            using var destination = new SlowSink();
            var body = new BoundedBodyPipe(maxBytes: payload.Length, applyBackpressure: false);
            await body.WriteAsync(payload);
            body.CompleteWriter();

            var reader = body.CopyToAsync(destination);
            body.Dispose(); // deliberately early: races the drain
            await reader;

            Assert.AreEqual(payload.Length, destination.Length, $"round {round} length");
        }
    }

    /// <summary>Slow destination so Dispose reliably lands mid-drain.</summary>
    private sealed class SlowSink : Stream
    {
        private readonly MemoryStream inner = new();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Thread.Sleep(1); // widen the window between dispose and drain
            inner.Write(buffer.Span);
            return default;
        }
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
    }

    [TestMethod]
    public void Properties_ExposeReaderWriterAndTotalWritten()
    {
        using var pipe = new BoundedBodyPipe(maxBytes: 64);

        Assert.IsNotNull(pipe.Reader);
        Assert.IsNotNull(pipe.Writer);
        Assert.AreEqual(0, pipe.TotalWritten);
    }

    [TestMethod]
    public async Task WriteAsyncSlow_ViaReflection_CoversAwaitAndCanceledFlush()
    {
        using var pipe = new BoundedBodyPipe(maxBytes: 0);
        var slow = typeof(BoundedBodyPipe).GetMethod("WriteAsyncSlow",
            BindingFlags.Instance | BindingFlags.NonPublic)!;

        var ok = (ValueTask)slow.Invoke(pipe,
            [new ValueTask<System.IO.Pipelines.FlushResult>(new System.IO.Pipelines.FlushResult(false, false)), 4,
                CancellationToken.None])!;
        await ok;
        Assert.AreEqual(4, pipe.TotalWritten);

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () =>
        {
            var canceled = (ValueTask)slow.Invoke(pipe,
                [new ValueTask<System.IO.Pipelines.FlushResult>(new System.IO.Pipelines.FlushResult(true, false)), 2,
                    CancellationToken.None])!;
            await canceled;
        });
    }

    [TestMethod]
    public async Task WriteAsync_WhenPipeBackpressures_UsesSlowPath()
    {
        using var pipe = new BoundedBodyPipe(maxBytes: 0);
        var chunk = new byte[32 * 1024];

        var producer = Task.Run(async () =>
        {
            for (var i = 0; i < 64; i++)
                await pipe.WriteAsync(chunk);
            pipe.CompleteWriter();
        });

        // Give the producer time to fill the pipe past the pause threshold so later writes await.
        await Task.Delay(50);

        var total = 0L;
        while (true)
        {
            var result = await pipe.Reader.ReadAsync();
            if (result.Buffer.Length > 0)
            {
                total += result.Buffer.Length;
                pipe.Reader.AdvanceTo(result.Buffer.End);
            }

            if (result.IsCompleted)
                break;
        }

        await producer;
        Assert.IsTrue(total >= chunk.Length);
        Assert.IsTrue(pipe.TotalWritten >= chunk.Length);
    }

    [TestMethod]
    public async Task WriteAsync_Unlimited_SucceedsAndTracksTotal()
    {
        using var pipe = new BoundedBodyPipe(maxBytes: 0);
        var data = new byte[] { 1, 2, 3, 4, 5 };

        await pipe.WriteAsync(data);
        pipe.CompleteWriter();

        Assert.AreEqual(5, pipe.TotalWritten);
    }

    [TestMethod]
    public async Task WriteAsync_WithinBound_Succeeds()
    {
        using var pipe = new BoundedBodyPipe(maxBytes: 10);
        var data = new byte[] { 1, 2, 3 };

        await pipe.WriteAsync(data);
        await pipe.WriteAsync(new byte[] { 4, 5 });

        Assert.AreEqual(5, pipe.TotalWritten);
    }

    [TestMethod]
    public async Task WriteAsync_ExceedingMaxBytes_ThrowsBodySizeLimitExceeded()
    {
        using var pipe = new BoundedBodyPipe(maxBytes: 4);

        await Assert.ThrowsExactlyAsync<BodySizeLimitExceededException>(
            async () => await pipe.WriteAsync(new byte[] { 1, 2, 3, 4, 5 }));
    }

    [TestMethod]
    public async Task WriteAsync_AfterDispose_ThrowsObjectDisposed()
    {
        var pipe = new BoundedBodyPipe(maxBytes: 0);
        pipe.Dispose();

        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(
            async () => await pipe.WriteAsync(new byte[] { 1 }));
    }

    [TestMethod]
    public async Task WriteAsync_WithCanceledToken_ThrowsOperationCanceled()
    {
        using var pipe = new BoundedBodyPipe(maxBytes: 0);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            async () => await pipe.WriteAsync(new byte[] { 1, 2, 3 }, cts.Token));
    }

    [TestMethod]
    public async Task CompleteWriter_AllowsReaderToDrainAndComplete()
    {
        using var pipe = new BoundedBodyPipe(maxBytes: 0);
        await pipe.WriteAsync(new byte[] { 9, 8, 7 });
        pipe.CompleteWriter();

        using var ms = new MemoryStream();
        await pipe.CopyToAsync(ms);

        CollectionAssert.AreEqual(new byte[] { 9, 8, 7 }, ms.ToArray());
    }

    [TestMethod]
    public async Task CompleteReader_ThenWrite_CompletesWithoutThrowingOnUnlimitedPipe()
    {
        using var pipe = new BoundedBodyPipe(maxBytes: 0);
        pipe.CompleteReader();

        // Completing the reader first should not throw on the write itself for an unlimited pipe;
        // the flush may report completed. Just ensure the call returns.
        await pipe.WriteAsync(new byte[] { 1 });
        Assert.AreEqual(1, pipe.TotalWritten);
        pipe.CompleteWriter();
    }

    [TestMethod]
    public async Task CopyToAsync_CopiesAllBytesToMemoryStream()
    {
        using var pipe = new BoundedBodyPipe(maxBytes: 0);
        var payload = new byte[256];
        for (var i = 0; i < payload.Length; i++)
            payload[i] = (byte)i;

        await pipe.WriteAsync(payload);
        pipe.CompleteWriter();

        using var destination = new MemoryStream();
        await pipe.CopyToAsync(destination);

        CollectionAssert.AreEqual(payload, destination.ToArray());
    }

    [TestMethod]
    public async Task ReadExactAsync_ExactFill_ReturnsFullCount()
    {
        using var pipe = new BoundedBodyPipe(maxBytes: 0);
        await pipe.WriteAsync(new byte[] { 10, 20, 30, 40 });
        pipe.CompleteWriter();

        var destination = new byte[4];
        var read = await pipe.ReadExactAsync(destination);

        Assert.AreEqual(4, read);
        CollectionAssert.AreEqual(new byte[] { 10, 20, 30, 40 }, destination);
    }

    [TestMethod]
    public async Task ReadExactAsync_EarlyWriterComplete_ReturnsPartial()
    {
        using var pipe = new BoundedBodyPipe(maxBytes: 0);
        await pipe.WriteAsync(new byte[] { 1, 2 });
        pipe.CompleteWriter();

        var destination = new byte[8];
        var read = await pipe.ReadExactAsync(destination);

        Assert.AreEqual(2, read);
        Assert.AreEqual(1, destination[0]);
        Assert.AreEqual(2, destination[1]);
    }

    [TestMethod]
    public async Task ReadExactAsync_EmptyDestination_ReturnsZero()
    {
        using var pipe = new BoundedBodyPipe(maxBytes: 0);
        pipe.CompleteWriter();

        var read = await pipe.ReadExactAsync(Memory<byte>.Empty);
        Assert.AreEqual(0, read);
    }

    [TestMethod]
    public async Task ReadExactAsync_EmptyBufferWhenWriterCompletedWithoutData_ReturnsZero()
    {
        using var pipe = new BoundedBodyPipe(maxBytes: 0);
        pipe.CompleteWriter();

        var destination = new byte[4];
        var read = await pipe.ReadExactAsync(destination);

        Assert.AreEqual(0, read);
    }

    [TestMethod]
    public async Task ReadExactAsync_AfterDispose_ThrowsObjectDisposed()
    {
        var pipe = new BoundedBodyPipe(maxBytes: 0);
        pipe.Dispose();

        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(
            async () => await pipe.ReadExactAsync(new byte[4]));
    }

    [TestMethod]
    public async Task Dispose_Twice_IsIdempotent()
    {
        var pipe = new BoundedBodyPipe(maxBytes: 0);
        pipe.Dispose();
        pipe.Dispose();

        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(
            async () => await pipe.WriteAsync(new byte[] { 1 }));
    }

    [TestMethod]
    public async Task Dispose_WhenBothEndsAreAlreadyComplete_SwallowsInvalidOperation()
    {
        var pipe = new BoundedBodyPipe(maxBytes: 0);
        pipe.CompleteWriter();
        pipe.CompleteReader();
        pipe.Dispose();
        pipe.Dispose();

        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(
            async () => await pipe.WriteAsync(new byte[] { 1 }));
    }
}
