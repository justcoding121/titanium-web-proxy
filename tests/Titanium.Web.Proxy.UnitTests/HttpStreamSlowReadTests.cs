using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public sealed class HttpStreamSlowReadTests
{
    [TestMethod]
    public async Task SynchronousFillCompletesWithoutAFallback()
    {
        byte[] payload = [1, 2, 3, 4, 5, 6, 7, 8];
        using var proxy = new ProxyServer();
        await using var stream = new HttpStream(proxy, new MemoryStream(payload), proxy.BufferPool, CancellationToken.None);
        var buffer = new byte[4];
        ValueTask<int> read = stream.ReadAsync(buffer);
        Assert.IsTrue(read.IsCompletedSuccessfully);
        Assert.AreEqual(4, await read);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4 }, buffer);
        Assert.AreEqual(0, stream.SlowReadFallbacks);
    }

    [TestMethod]
    public async Task RepeatedAsyncSlowReadsReuseTheSource()
    {
        byte[] payload = new byte[80];
        for (var i = 0; i < payload.Length; i++)
            payload[i] = (byte)i;

        using var proxy = new ProxyServer();
        var gate = new CountingStream(payload, completeInline: false);
        await using var stream = new HttpStream(proxy, gate, proxy.BufferPool, CancellationToken.None);
        var received = new byte[payload.Length];
        for (var offset = 0; offset < payload.Length; offset += 4)
        {
            var window = received.AsMemory(offset, 4);
            ValueTask<int> read = stream.ReadAsync(window);
            Assert.IsFalse(read.IsCompleted);
            gate.Release();
            Assert.AreEqual(4, await read);
        }

        Assert.AreEqual(0, stream.SlowReadFallbacks);
        CollectionAssert.AreEqual(payload, received);
    }

    [TestMethod]
    public async Task EmptyStreamReturnsZeroAndCloses()
    {
        using var proxy = new ProxyServer();
        await using var stream = new HttpStream(proxy, new MemoryStream(), proxy.BufferPool, CancellationToken.None);
        var buffer = new byte[8];
#pragma warning disable CA2022 // EOF returns zero; the buffer is larger than the read on purpose.
        Assert.AreEqual(0, await stream.ReadAsync(buffer));
#pragma warning restore CA2022
        Assert.IsTrue(stream.IsClosed);
    }

    [TestMethod]
    public async Task DirectReadExceptionIsRethrownForABufferedStream()
    {
        using var proxy = new ProxyServer();
        await using var stream = new HttpStream(proxy, new FaultStream(new IOException("boom")), proxy.BufferPool, CancellationToken.None);
        var buffer = new byte[proxy.BufferPool.BufferSize];
        try
        {
#pragma warning disable CA2022 // The read faults before any bytes are returned.
            await stream.ReadAsync(buffer);
#pragma warning restore CA2022
            Assert.Fail("the read should fault");
        }
        catch (IOException ex)
        {
            StringAssert.Contains(ex.Message, "boom");
        }
    }

    [TestMethod]
    public async Task CancellationOfAParkedReadDoesNotCloseTheStream()
    {
        using var proxy = new ProxyServer();
        var gate = new CountingStream(new byte[16], completeInline: false);
        await using var stream = new HttpStream(proxy, gate, proxy.BufferPool, CancellationToken.None);
        using var cts = new CancellationTokenSource();
        var buffer = new byte[proxy.BufferPool.BufferSize];
        ValueTask<int> read = stream.ReadAsync(buffer, cts.Token);
        Assert.IsFalse(read.IsCompleted);
        cts.Cancel();
        try
        {
            await read;
            Assert.Fail("the read should cancel");
        }
        catch (OperationCanceledException)
        {
        }

        Assert.IsFalse(stream.IsClosed);
    }

    [TestMethod]
    public async Task InlineContinuationReclaimsTheSourceAcrossBackToBackReads()
    {
        const int reads = 24;
        byte[] payload = new byte[reads * 4];
        for (var i = 0; i < payload.Length; i++)
            payload[i] = (byte)i;

        using var proxy = new ProxyServer();
        var gate = new CountingStream(payload, completeInline: true);
        await using var stream = new HttpStream(proxy, gate, proxy.BufferPool, CancellationToken.None);
        var received = new byte[payload.Length];
        var offset = 0;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void Next()
        {
            if (offset >= received.Length)
            {
                done.TrySetResult();
                return;
            }

            var window = received.AsMemory(offset, 4);
            ValueTask<int> read = stream.ReadAsync(window);
            var awaiter = read.GetAwaiter();
            awaiter.OnCompleted(() =>
            {
                try
                {
                    offset += awaiter.GetResult();
                    Next();
                }
                catch (Exception ex)
                {
                    done.TrySetException(ex);
                }
            });
        }

        Next();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(0, stream.SlowReadFallbacks);
        CollectionAssert.AreEqual(payload, received);
    }

    [TestMethod]
    public async Task HeldHeadersAreFlushedBeforeASynchronousRead()
    {
        byte[] payload = [4, 5, 6, 7];
        using var proxy = new ProxyServer();
        var gate = new FlushGate(payload, write: FlushGate.WriteMode.Sync);
        await using var stream = new HttpStream(proxy, gate, proxy.BufferPool, CancellationToken.None);
        HoldHeaders(stream);
        var buffer = new byte[4];
        Assert.AreEqual(4, await stream.ReadAsync(buffer));
        CollectionAssert.AreEqual(payload, buffer);
        Assert.IsTrue(gate.Writes > 0);
        Assert.IsFalse(stream.HasPendingHeaders);
    }

    [TestMethod]
    public async Task HeldHeadersParkTheReadUntilTheFlushCompletes()
    {
        byte[] payload = [8, 7, 6, 5];
        using var proxy = new ProxyServer();
        var gate = new FlushGate(payload, write: FlushGate.WriteMode.Park);
        await using var stream = new HttpStream(proxy, gate, proxy.BufferPool, CancellationToken.None);
        HoldHeaders(stream);
        var buffer = new byte[4];
        ValueTask<int> read = stream.ReadAsync(buffer);
        Assert.IsFalse(read.IsCompleted);
        gate.ReleaseWrite();
        Assert.AreEqual(4, await read);
        CollectionAssert.AreEqual(payload, buffer);
    }

    [TestMethod]
    public async Task AFlushFaultFailsTheRead()
    {
        using var proxy = new ProxyServer();
        var gate = new FlushGate(new byte[4], write: FlushGate.WriteMode.Fault);
        await using var stream = new HttpStream(proxy, gate, proxy.BufferPool, CancellationToken.None);
        HoldHeaders(stream);
        var buffer = new byte[4];
        try
        {
#pragma warning disable CA2022 // The flush faults before any body bytes are returned.
            await stream.ReadAsync(buffer);
#pragma warning restore CA2022
            Assert.Fail("the flush should fault the read");
        }
        catch (IOException ex)
        {
            StringAssert.Contains(ex.Message, "flush");
        }
    }

    [TestMethod]
    public async Task ASyncFillFaultFailsTheRead()
    {
        using var proxy = new ProxyServer();
        await using var stream = new HttpStream(proxy, new FaultStream(new IOException("fill")), proxy.BufferPool, CancellationToken.None);
        var buffer = new byte[4];
        try
        {
#pragma warning disable CA2022 // The fill faults before any body bytes are returned.
            await stream.ReadAsync(buffer);
#pragma warning restore CA2022
            Assert.Fail("the fill should fault the read");
        }
        catch (IOException ex)
        {
            StringAssert.Contains(ex.Message, "fill");
        }
    }

    [TestMethod]
    public async Task OverlappingReadFallsBackAndBothComplete()
    {
        using var proxy = new ProxyServer();
        var gate = new CountingStream(new byte[32], completeInline: false);
        await using var stream = new HttpStream(proxy, gate, proxy.BufferPool, CancellationToken.None);
        var first = new byte[proxy.BufferPool.BufferSize];
        var second = new byte[proxy.BufferPool.BufferSize];
        ValueTask<int> readA = stream.ReadAsync(first);
        ValueTask<int> readB = stream.ReadAsync(second);
        Assert.IsFalse(readA.IsCompleted);
        Assert.AreEqual(1, stream.SlowReadFallbacks);
        gate.Release();
        gate.Release();
        Assert.AreEqual(4, await readA);
        Assert.AreEqual(4, await readB);
    }

    private static void HoldHeaders(HttpStream stream)
    {
        HeaderBuilder builder = HeaderBuilder.Rent();
        builder.WriteRequestLine("GET", "/", new Version(1, 1));
        Assert.IsTrue(stream.TryDeferHeaders(builder));
        HeaderBuilder.Return(builder);
    }

    private sealed class FlushGate : Stream
    {
        internal enum WriteMode
        {
            Sync,
            Park,
            Fault
        }

        private readonly byte[] _payload;
        private readonly WriteMode _write;
        private TaskCompletionSource? _pending;

        public FlushGate(byte[] payload, WriteMode write)
        {
            _payload = payload;
            _write = write;
        }

        public int Writes { get; private set; }

        public void ReleaseWrite() => _pending?.TrySetResult();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _payload.Length;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int count = Math.Min(buffer.Length, _payload.Length);
            _payload.AsSpan(0, count).CopyTo(buffer.Span);
            return new ValueTask<int>(count);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => Writes++;
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Writes++;
            if (_write == WriteMode.Fault)
                return ValueTask.FromException(new IOException("flush"));
            if (_write == WriteMode.Park)
            {
                _pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return new ValueTask(_pending.Task);
            }

            return default;
        }
    }

    private sealed class FaultStream : Stream
    {
        private readonly Exception _error;
        public FaultStream(Exception error) => _error = error;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(_error);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class CountingStream : Stream
    {
        private readonly byte[] _payload;
        private readonly bool _completeInline;
        private readonly System.Collections.Generic.Queue<TaskCompletionSource<int>> _waiters = new();
        private int _offset;

        public CountingStream(byte[] payload, bool completeInline)
        {
            _payload = payload;
            _completeInline = completeInline;
        }

        public void Release()
        {
            TaskCompletionSource<int> waiter = _waiters.Dequeue();
            waiter.TrySetResult(4);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _payload.Length;
        public override long Position { get => _offset; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (cancellationToken.IsCancellationRequested)
                return ValueTask.FromCanceled<int>(cancellationToken);

            if (_offset >= _payload.Length)
                return new ValueTask<int>(0);

            int count = Math.Min(4, Math.Min(buffer.Length, _payload.Length - _offset));
            _payload.AsSpan(_offset, count).CopyTo(buffer.Span);
            _offset += count;
            if (_completeInline)
                return new ValueTask<int>(count);

            var waiter = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (cancellationToken.CanBeCanceled)
                cancellationToken.Register(() => waiter.TrySetCanceled(cancellationToken));
            _waiters.Enqueue(waiter);
            return new ValueTask<int>(waiter.Task);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
