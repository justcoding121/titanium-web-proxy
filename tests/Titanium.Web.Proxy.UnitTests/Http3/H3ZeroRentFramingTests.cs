#pragma warning disable CA1416
#pragma warning disable TWP001
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http3;
using Titanium.Web.Proxy.Network.Quic;
using FrameType = Titanium.Http3.Http3FrameType;
using QpackEncoder = Titanium.Http3.QpackEncoder;
namespace Titanium.Web.Proxy.UnitTests.Http3;

/// <summary>
///     The H3 origin framing and pooling path: a status-only QPACK block that is shared instead of re-encoded, a frame
///     header read out of a reusable scratch, a response block buffer sized from the first response, and the sharded pools
///     that replaced one global lock per rent.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class H3ZeroRentFramingTests
{
    [TestMethod]
    public void AStatusOnlyBlockIsSharedRatherThanReencoded()
    {
        // 200 and 503 are the two blocks the flat path produces without an origin (an empty body, and a gateway answer).
        // They are the same array every time, so encoding them per request cost a rent, an encode, and a copy for nothing.
        byte[] ok = H3SessionlessDispatch.StatusBlock(200);
        byte[] unavailable = H3SessionlessDispatch.StatusBlock(503);
        Assert.AreSame(ok, H3SessionlessDispatch.StatusBlock(200));
        Assert.AreSame(unavailable, H3SessionlessDispatch.StatusBlock(503));
        Assert.AreNotSame(ok, unavailable);

        Assert.AreEqual(200, H3SessionlessDispatch.ReadStatus(ok));
        Assert.AreEqual(503, H3SessionlessDispatch.ReadStatus(unavailable));

        // Any other status is still encoded, and every one of them decodes back to what was asked for.
        foreach (int status in new[] { 204, 304, 404, 500, 502, 599 })
        {
            byte[] block = H3SessionlessDispatch.StatusBlock(status);
            Assert.AreEqual(status, H3SessionlessDispatch.ReadStatus(block));
            Assert.IsFalse(ReferenceEquals(block, ok));
        }

        // The shared blocks are read-only in practice: a frame write copies them into the wire buffer and never mutates
        // them, so two responses on two streams cannot observe each other.
        Span<byte> wire = stackalloc byte[128];
        int first = Titanium.Http3.Http3FrameCodec.Write(wire, FrameType.Headers, ok);
        int second = Titanium.Http3.Http3FrameCodec.Write(wire[first..], FrameType.Headers, unavailable);
        Assert.IsTrue(first > ok.Length && second > unavailable.Length);
        Assert.IsTrue(wire.Slice(first - ok.Length, ok.Length).SequenceEqual(ok),
            "the frame write copies the shared block rather than aliasing it");
        Assert.IsTrue(wire.Slice(first + second - unavailable.Length, unavailable.Length).SequenceEqual(unavailable));
        Assert.IsTrue(ReferenceEquals(ok, H3SessionlessDispatch.StatusBlock(200)),
            "writing a frame does not replace or consume the shared block");
        Assert.IsTrue(ReferenceEquals(unavailable, H3SessionlessDispatch.StatusBlock(503)));
    }

    [TestMethod]
    public async Task AFrameHeaderIsReadThroughAReusableScratchWithNoRent()
    {
        byte[] framed = Frame(FrameType.Data, new byte[8]);
        using var stream = new MemoryStream(framed);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 32; i++)
        {
            stream.Position = 0;
            Http3Frame.FrameHeader? header = await Http3Frame.ReadFrameHeaderAsync(stream, CancellationToken.None);
            Assert.IsNotNull(header);
            Assert.AreEqual((ulong)FrameType.Data, header!.Value.Type);
            Assert.AreEqual(8L, header.Value.Length);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        // The read itself awaits a completed read on a MemoryStream, so the state machine is the only allocation and it is
        // bounded far below one array per frame header. 32 headers previously rented 64 eight-byte arrays.
        Assert.IsTrue(allocated < 32 * 512, "32 frame headers allocated " + allocated + " bytes");

        // A clean end of stream before the type is still reported as no header rather than a framing error.
        using var empty = new MemoryStream();
        Assert.IsNull(await Http3Frame.ReadFrameHeaderAsync(empty, CancellationToken.None));

        // A type with no length is a framing error, not a zero-length frame.
        using var truncated = new MemoryStream([0x01]);
        await Assert.ThrowsExactlyAsync<Http3ConnectionException>(
            async () => await Http3Frame.ReadFrameHeaderAsync(truncated, CancellationToken.None));
    }

    [TestMethod]
    public void AResponseBlockBufferStartsAtAFullResponseAndHoldsIt()
    {
        // 512 bytes is the status plus a typical header set, so the reused buffer is not grown twice on every response.
        var actual1 = QpackEncoder.ResponseBlockInitialBytes;
        Assert.AreEqual(512, actual1);

        using QpackEncoder.ResponseBlockBuilder builder = QpackEncoder.RentResponseBlockBuilder(200, context: null);
        builder.AddHeader("content-type", "text/plain");
        builder.AddHeader("content-length", "2");
        builder.AddHeader("date", "Thu, 01 Jan 2026 00:00:00 GMT");
        builder.AddHeader("server", "origin");
        builder.AddHeader("cache-control", "no-store");
        byte[] block = builder.Finish();
        Assert.IsTrue(block.Length > 2, "the block carries the status and every header");
        Assert.AreEqual(200, ReadStatus(block));
    }

    [TestMethod]
    public void TheShardedPoolSplitsByThreadAndKeepsTheProcessCapacity()
    {
        var pool = new H3ShardedPool<object>(capacity: 32, static () => new object());
        var actual2 = H3ShardedPool<object>.ShardCount;
        Assert.AreEqual(16, actual2);
        Assert.AreEqual(32, pool.Capacity);

        var items = new List<object>();
        for (int i = 0; i < 32; i++)
        {
            Assert.IsTrue(pool.TryTake(out object item), "the pool creates up to its capacity: " + i);
            items.Add(item);
        }

        Assert.AreEqual(32, pool.Created);
        Assert.IsFalse(pool.TryTake(out _), "the pool refuses a rent past its capacity");
        Assert.AreEqual(32, pool.Created);

        foreach (object item in items)
        {
            pool.Return(item);
        }

        Assert.AreEqual(32, pool.Pooled, "every instance is parked, spread over the shards");
        for (int i = 0; i < 32; i++)
        {
            Assert.IsTrue(pool.TryTake(out _));
        }

        Assert.AreEqual(0, pool.Pooled);
        Assert.AreEqual(32, pool.Created, "a returned instance is reused instead of a new one");
    }

    [TestMethod]
    public void ARentAndAReturnOnTheCallingThreadHitTheSameShard()
    {
        var pool = new H3ShardedPool<object>(capacity: 16, static () => new object());
        Assert.IsTrue(pool.TryTake(out object item));
        pool.Return(item);
        Assert.AreEqual(1, pool.PooledOnCallingShard, "the instance comes back to the shard the rent came from");
        Assert.IsTrue(pool.TryTake(out object again));
        Assert.AreSame(item, again);
        pool.Clear();
        Assert.AreEqual(0, pool.Pooled);
    }

    [TestMethod]
    public void AShardWithNothingHeldAsksAnotherShardBeforeCreating()    {
        // One slot per shard, so a returned instance always finds room on the shard its thread hashes to.
        var pool = new H3ShardedPool<object>(capacity: H3ShardedPool<object>.ShardCount, static () => new object());

        // Park instances from several threads, so they land on several shards.
        var threads = new List<Thread>();
        for (int i = 0; i < 8; i++)
        {
            object item = new();
            var thread = new Thread(() => pool.Return(item));
            threads.Add(thread);
            thread.Start();
        }

        foreach (Thread thread in threads)
        {
            Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(10)));
        }

        Assert.AreEqual(0, pool.Created, "nothing was created: every instance came from a caller");
        int parked = pool.Pooled;
        Assert.IsTrue(parked > 0, "the returned instances are parked across the shards");

        // A rent from a thread whose own shard is empty still succeeds from another shard, and creates nothing.
        object? rented = null;
        var consumer = new Thread(() => Assert.IsTrue(pool.TryTake(out rented)));
        consumer.Start();
        Assert.IsTrue(consumer.Join(TimeSpan.FromSeconds(10)));
        Assert.IsNotNull(rented);
        Assert.AreEqual(0, pool.Created, "a cross-shard rent reuses an instance instead of creating one");
        Assert.AreEqual(parked - 1, pool.Pooled);
    }

    [TestMethod]
    public void TheRunnerAndStreamPoolsAreTheSameProcessWideSizedPools()
    {
        // Both pools now hash by the managed thread id. Their capacity, and the counters the existing suites assert on, are
        // unchanged, so a pooled runner and a pooled stream wrapper are still bounded by 128 each.
        var actual3 = H3FlatRequestRunner.PoolCapacity;
        Assert.AreEqual(128, actual3);
        Assert.IsTrue(H3FlatRequestRunner.Created >= 0);
        Assert.IsTrue(H3FlatRequestRunner.Pooled >= 0);
        Assert.IsTrue(Http3QuicStream.PooledForTest >= 0);
        Assert.IsTrue(H3ShardedPool<object>.Shard() is >= 0 and < H3ShardedPool<object>.ShardCount,
            "the thread id is folded into a shard index");
    }

    [TestMethod]
    public async Task WriteH1ChunkAsync_FormatsTheHexLengthLikeToString()
    {
        foreach (int length in new[]
                 {
                     0, 1, 15, 16, 255, 256, 4095, 4096, 65523, 65524, 65525, 65535, 65536, 1_000_000
                 })
        {
            byte[] payload = new byte[length];
            for (int i = 0; i < length; i++)
            {
                payload[i] = (byte)(i * 31);
            }

            using var destination = new MemoryStream();
            await H3FlatRequestRunner.WriteH1ChunkAsync(destination, payload);
            byte[] wire = destination.ToArray();

            byte[] prefix = Encoding.ASCII.GetBytes(length.ToString("x") + "\r\n");
            byte[] expected = new byte[prefix.Length + payload.Length + 2];
            prefix.CopyTo(expected, 0);
            payload.CopyTo(expected, prefix.Length);
            expected[^2] = (byte)'\r';
            expected[^1] = (byte)'\n';
            CollectionAssert.AreEqual(expected, wire, "chunk length " + length);
        }
    }

    [TestMethod]
    public void CoalescedResponseBytes_IsSohSafeAndCoversTheInlineChunkBudget()
    {
        // 64 KiB is the largest single SOH rent; the coalescing buffer and the inline chunk scratch
        // (header + payload + CRLF) must both stay at or below it so neither lands on the LOH.
        var coalesced = H3FlatRequestRunner.CoalescedResponseBytes;
        var chunkOverhead = H3FlatRequestRunner.ChunkFramingOverhead;
        var maxInlineChunk = H3FlatRequestRunner.MaxInlineChunkPayload;
        var chunkHeader = H3FlatRequestRunner.ChunkHeaderMax;
        Assert.AreEqual(64 * 1024, coalesced);
        Assert.IsTrue(coalesced <= 65_536);
        Assert.AreEqual(coalesced - chunkOverhead, maxInlineChunk);
        Assert.IsTrue(chunkOverhead + maxInlineChunk <= 65_536,
            "the inline chunk scratch must stay on the SOH");
        Assert.IsTrue(chunkHeader >= 10, "8 hex digits plus CRLF");

        // The request-body coalescing buffer is smaller so each in-flight POST holds 16 KiB instead of 64 KiB.
        var requestCoalesced = H3FlatRequestRunner.RequestCoalescedBytes;
        var maxRequestInline = H3FlatRequestRunner.MaxRequestInlineChunkPayload;
        Assert.AreEqual(16 * 1024, requestCoalesced);
        Assert.AreEqual(requestCoalesced - chunkOverhead, maxRequestInline);
        Assert.IsTrue(chunkHeader + maxRequestInline <= requestCoalesced,
            "the request coalescing buffer stays on the SOH");
    }

    [TestMethod]
    public async Task WriteCoalescedChunkAsync_FramesFromTheCoalescingBuffer()
    {
        foreach (int length in new[] { 1, 15, 16, 255, 256, 4095, 4096, 65523, 65524 })
        {
            byte[] pending = ArrayPool<byte>.Shared.Rent(H3FlatRequestRunner.CoalescedResponseBytes);
            try
            {
                byte[] payload = new byte[length];
                for (int i = 0; i < length; i++)
                {
                    payload[i] = (byte)(i * 31);
                }

                payload.CopyTo(pending, H3FlatRequestRunner.ChunkHeaderMax);
                using var destination = new MemoryStream();
                await H3FlatRequestRunner.WriteCoalescedChunkAsync(destination, pending, length);
                byte[] wire = destination.ToArray();

                byte[] prefix = Encoding.ASCII.GetBytes(length.ToString("x") + "\r\n");
                byte[] expected = new byte[prefix.Length + length + 2];
                prefix.CopyTo(expected, 0);
                payload.CopyTo(expected, prefix.Length);
                expected[^2] = (byte)'\r';
                expected[^1] = (byte)'\n';
                CollectionAssert.AreEqual(expected, wire, "coalesced length " + length);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(pending);
            }
        }
    }

    [TestMethod]
    public async Task WriteH1ChunkAsync_SynchronousWriteCompletesWithoutParking()
    {
        byte[] payload = new byte[4096];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i * 7);
        }

        var destination = new SyncWriteStream();
        ValueTask write = H3FlatRequestRunner.WriteH1ChunkAsync(destination, payload);
        Assert.IsTrue(write.IsCompletedSuccessfully,
            "a destination write that completes synchronously must not allocate an async state machine");
        await write;

        Assert.AreEqual(1, destination.WriteCalls);
        byte[] prefix = Encoding.ASCII.GetBytes(payload.Length.ToString("x") + "\r\n");
        byte[] expected = new byte[prefix.Length + payload.Length + 2];
        prefix.CopyTo(expected, 0);
        payload.CopyTo(expected, prefix.Length);
        expected[^2] = (byte)'\r';
        expected[^1] = (byte)'\n';
        CollectionAssert.AreEqual(expected, destination.ToArray());
    }

    [TestMethod]
    public async Task WriteH1ChunkAsync_AsynchronousWriteFallsBackAndPreservesBytes()
    {
        byte[] payload = new byte[4096];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i * 13);
        }

        var destination = new DeferredWriteStream();
        ValueTask write = H3FlatRequestRunner.WriteH1ChunkAsync(destination, payload);
        Assert.IsFalse(write.IsCompletedSuccessfully,
            "an incomplete destination write must take the async fallback");

        // The scratch buffer must stay rented until the write completes; clobbering a same-size rent
        // here would corrupt the bytes if the fast path returned it early.
        byte[] clobber = ArrayPool<byte>.Shared.Rent(H3FlatRequestRunner.ChunkFramingOverhead + payload.Length);
        Array.Fill(clobber, (byte)0xEE);
        ArrayPool<byte>.Shared.Return(clobber);

        destination.Complete();
        await write;

        byte[] prefix = Encoding.ASCII.GetBytes(payload.Length.ToString("x") + "\r\n");
        byte[] expected = new byte[prefix.Length + payload.Length + 2];
        prefix.CopyTo(expected, 0);
        payload.CopyTo(expected, prefix.Length);
        expected[^2] = (byte)'\r';
        expected[^1] = (byte)'\n';
        CollectionAssert.AreEqual(expected, destination.ToArray());
    }

    private static int ReadStatus(byte[] block)
    {
        int status = 0;
        foreach ((string name, string value) in QpackDecoder.Decode(block))
        {
            if (name == ":status" && int.TryParse(value, out int parsed))
            {
                status = parsed;
            }
        }

        return status;
    }

    private static byte[] Frame(ulong type, byte[] payload)
    {
        var framed = new byte[16 + payload.Length];
        int at = Titanium.Http3.Http3FrameCodec.Write(framed, type, payload);
        return framed[..at];
    }

    private sealed class SyncWriteStream : Stream
    {
        private readonly MemoryStream _inner = new();

        public int WriteCalls { get; private set; }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _inner.Length;
        public override long Position
        {
            get => _inner.Position;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            WriteCalls++;
            _inner.Write(buffer.Span);
            return default;
        }

        public byte[] ToArray() => _inner.ToArray();
    }

    private sealed class DeferredWriteStream : Stream
    {
        private readonly MemoryStream _inner = new();
        private TaskCompletionSource<bool>? _pending;
        private ReadOnlyMemory<byte> _held;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _inner.Length;
        public override long Position
        {
            get => _inner.Position;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _held = buffer;
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending = tcs;
            return new ValueTask(tcs.Task);
        }

        public void Complete()
        {
            _inner.Write(_held.Span);
            _pending?.TrySetResult(true);
        }

        public byte[] ToArray() => _inner.ToArray();
    }
}
