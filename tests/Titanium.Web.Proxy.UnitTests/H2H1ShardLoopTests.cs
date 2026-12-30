using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http2;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public sealed class H2H1ShardLoopTests
{
    [DataTestMethod]
    [DataRow(true, true, false, true, true, true)]   // h2c, cleartext origin
    [DataRow(true, false, true, true, true, true)]   // h2tls, detachable managed TLS
    [DataRow(true, false, false, true, true, false)] // h2tls, non-detachable TLS falls back
    [DataRow(true, true, false, false, true, false)] // h1tls origin is PR3
    [DataRow(true, true, false, true, false, false)]
    [DataRow(false, true, false, true, true, false)]
    [DataRow(true, false, true, false, true, false)]
    public void Admission_Eligibility_CoversBothClientLegsAndFallbacks(
        bool connectionEligible,
        bool clientCleartext,
        bool clientTlsDetachable,
        bool originCleartext,
        bool linuxEpollEnabled,
        bool expected)
    {
        Assert.AreEqual(expected, H2H1ShardAdmission.IsEligible(connectionEligible, clientCleartext,
            clientTlsDetachable, originCleartext, linuxEpollEnabled));
    }

    [TestMethod]
    public void Admission_ResolveShard_PinsToDescriptorModuloAndRejectsInvalidInputs()
    {
        Assert.IsTrue(H2H1ShardAdmission.TryResolveShard(true, true, false, true, true, 13, 4, out int shard));
        Assert.AreEqual(1, shard);

        Assert.IsFalse(H2H1ShardAdmission.TryResolveShard(true, true, false, true, true, -1, 4, out shard));
        Assert.AreEqual(-1, shard);

        Assert.IsFalse(H2H1ShardAdmission.TryResolveShard(true, true, false, true, true, 13, 0, out shard));
        Assert.AreEqual(-1, shard);

        Assert.IsFalse(H2H1ShardAdmission.TryResolveShard(true, false, false, true, true, 13, 4, out shard));
        Assert.AreEqual(-1, shard);
    }

    [TestMethod]
    public void Admission_TryAdmit_PinsStateAndContextOnlyWhenEligible()
    {
        using var cts = new CancellationTokenSource();
        var state = new Http2ConnectionState(1, cts);
        var context = new H2H1BridgeContext
        {
            Server = null!,
            EndPoint = null!,
            ClientStream = null!,
            RemoteHostName = "origin.test",
            Eligible = true,
        };
        Assert.IsFalse(state.LoopAffine);
        Assert.AreEqual(-1, state.LoopShardIndex);
        Assert.AreEqual(-1, context.LoopShardIndex);

        bool admitted = H2H1ShardAdmission.TryAdmit(state, context, clientCleartext: false,
            clientTlsDetachable: false, originCleartext: true, clientDescriptor: 9,
            linuxEpollEnabled: true, shardCount: 4);
        Assert.IsFalse(admitted, "non-detachable TLS must fall back without pinning");
        Assert.IsFalse(state.LoopAffine);
        Assert.AreEqual(-1, state.LoopShardIndex);
        Assert.AreEqual(-1, context.LoopShardIndex);

        admitted = H2H1ShardAdmission.TryAdmit(state, context, clientCleartext: false,
            clientTlsDetachable: true, originCleartext: true, clientDescriptor: 9,
            linuxEpollEnabled: true, shardCount: 4);
        Assert.IsTrue(admitted);
        Assert.IsTrue(state.LoopAffine);
        Assert.AreEqual(1, state.LoopShardIndex);
        Assert.AreEqual(1, context.LoopShardIndex);
        Assert.AreEqual(0, state.ClientWriteLockAcquisitions);
    }

    [TestMethod]
    public void WriterQueue_CoalescesFramesInOrderAndHandlesPartialSend()
    {
        var queue = new H2H1LoopWriterQueue(Http2WireBufferPool.Shared);
        ReadOnlySpan<byte> first = new byte[] { 1, 2, 3 };
        ReadOnlySpan<byte> second = new byte[] { 4, 5 };
        ReadOnlySpan<byte> third = new byte[] { 6, 7, 8, 9 };
        Assert.IsTrue(queue.TryEnqueue(first));
        Assert.IsTrue(queue.TryEnqueue(second));
        Assert.IsTrue(queue.TryEnqueue(third));
        Assert.AreEqual(3, queue.Count);
        Assert.AreEqual(9, queue.PendingBytes);
        Assert.AreEqual(3, queue.Rents);

        Span<byte> head = stackalloc byte[4];
        Assert.AreEqual(4, queue.CopyTo(head));
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4 }, head.ToArray());

        queue.Consume(4);
        Assert.AreEqual(5, queue.PendingBytes);
        Assert.AreEqual(2, queue.Count);
        Assert.AreEqual(1, queue.Returns, "the first buffer is returned once fully sent");

        Span<byte> rest = stackalloc byte[16];
        Assert.AreEqual(5, queue.CopyTo(rest));
        CollectionAssert.AreEqual(new byte[] { 5, 6, 7, 8, 9 }, rest.Slice(0, 5).ToArray());

        queue.Consume(5);
        Assert.AreEqual(0, queue.PendingBytes);
        Assert.AreEqual(0, queue.Count);
        Assert.AreEqual(3, queue.Returns);
        Assert.IsTrue(queue.IsBalanced);
    }

    [TestMethod]
    public void WriterQueue_RejectsEmptyAndOverflowWithoutRenting()
    {
        var queue = new H2H1LoopWriterQueue(Http2WireBufferPool.Shared);
        Assert.IsFalse(queue.TryEnqueue(ReadOnlySpan<byte>.Empty));
        Assert.AreEqual(0, queue.Rents);

        for (int i = 0; i < H2H1LoopWriterQueue.MaxQueuedBuffers; i++)
            Assert.IsTrue(queue.TryEnqueue(new byte[] { (byte)i }));

        Assert.IsFalse(queue.TryEnqueue(new byte[] { 42 }));
        Assert.AreEqual(H2H1LoopWriterQueue.MaxQueuedBuffers, queue.Rents);
        Assert.AreEqual(H2H1LoopWriterQueue.MaxQueuedBuffers, queue.Count);

        queue.ReturnAll();
        Assert.AreEqual(0, queue.Count);
        Assert.AreEqual(0, queue.PendingBytes);
        Assert.IsTrue(queue.IsBalanced);
    }

    [TestMethod]
    public void TurnReadyList_DefersWorkUntilDrainAndPreservesOrder()
    {
        var ready = new H2H1TurnReadyList<int>();
        for (int i = 0; i < 9; i++)
            ready.Add(i * 10);

        Assert.AreEqual(9, ready.Count);
        Assert.AreEqual(0, ready[0]);
        Assert.AreEqual(80, ready[8]);

        ready.Clear();
        Assert.AreEqual(0, ready.Count);
        ready.Add(7);
        Assert.AreEqual(1, ready.Count);
        Assert.AreEqual(7, ready[0]);
    }

    [TestMethod]
    public void WriterQueue_RejectsNullPoolAndOutOfRangeConsume()
    {
        Assert.ThrowsException<ArgumentNullException>(() => new H2H1LoopWriterQueue(null!));
        var queue = new H2H1LoopWriterQueue(Http2WireBufferPool.Shared);
        Assert.IsTrue(queue.TryEnqueue(new byte[] { 1, 2 }));
        Assert.ThrowsException<ArgumentOutOfRangeException>(() => queue.Consume(-1));
        Assert.ThrowsException<ArgumentOutOfRangeException>(() => queue.Consume(3));
        Assert.AreEqual(2, queue.PendingBytes);
        queue.ReturnAll();
        Assert.IsTrue(queue.IsBalanced);
    }

    [TestMethod]
    public void Admission_TryAdmit_RejectsNullArguments()
    {
        using var cts = new CancellationTokenSource();
        var state = new Http2ConnectionState(1, cts);
        var context = new H2H1BridgeContext
        {
            Server = null!,
            EndPoint = null!,
            ClientStream = null!,
            RemoteHostName = "origin.test",
            Eligible = true,
        };
        Assert.ThrowsException<ArgumentNullException>(() => H2H1ShardAdmission.TryAdmit(null!, context,
            true, false, true, 1, true, 4));
        Assert.ThrowsException<ArgumentNullException>(() => H2H1ShardAdmission.TryAdmit(state, null!,
            true, false, true, 1, true, 4));
    }

    [TestMethod]
    public void Loop_FlushesQueuedFramesOnShardSinkWithPartialWrites()
    {
        var sink = new ScriptedSink { MaxPerWrite = 3 };
        using var loop = new H2H1ShardLoop(sink);

        Assert.IsTrue(loop.TryEnqueueClientFrame(new byte[] { 1, 2, 3, 4 }));
        Assert.IsTrue(loop.TryEnqueueClientFrame(new byte[] { 5, 6, 7, 8, 9 }));
        Assert.IsNotNull(sink.Posted, "the first enqueue schedules a flush turn on the shard");

        sink.Posted!.Invoke();

        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 }, sink.Written);
        Assert.AreEqual(0, loop.PendingFrames);
        Assert.AreEqual(0L, loop.PendingBytes);
        Assert.AreEqual(9L, loop.BytesSent);
        Assert.AreEqual(2L, loop.Rents);
        Assert.AreEqual(2L, loop.Returns);
        Assert.IsTrue(loop.RentsBalanced);
    }

    [TestMethod]
    public async Task Loop_TlsFlushDrainsPendingCiphertextBeforeEncryptingNextRecord()
    {
        var events = new List<string>();
        var sink = new ScriptedSink { CanPost = false, MaxPerWrite = 4096, Events = events };
        var tls = new ScriptedCodec(events);
        using var loop = new H2H1ShardLoop(sink, tls);

        var firstRecord = new byte[H2H1ShardLoop.MaxFlushChunkBytes];
        firstRecord[0] = 0x10;
        Assert.IsTrue(loop.TryEnqueueClientFrame(firstRecord));
        Assert.IsTrue(loop.TryEnqueueClientFrame(new byte[] { 0x21 }));
        await loop.FlushAsync();

        AssertEvents(events, new[]
        {
            "encrypt:16384",
            "write:4096", "write:4096", "write:4096", "write:4096",
            "encrypt:1",
            "write:1"
        });
        Assert.AreEqual(16385L, loop.BytesSent);
        Assert.IsTrue(loop.RentsBalanced);
    }

    [TestMethod]
    public void Loop_GrantPhaseDefersActionsUntilDrain()
    {
        var sink = new ScriptedSink { CanPost = false };
        using var loop = new H2H1ShardLoop(sink);
        int ran = 0;
        loop.EnqueueGrant(() => ran++);
        loop.EnqueueGrant(() => ran += 10);

        Assert.AreEqual(0, ran, "grants never run inline in the frame reader");
        Assert.AreEqual(2, loop.PendingGrantCount);

        Assert.AreEqual(2, loop.RunGrantPhase());
        Assert.AreEqual(11, ran);
        Assert.AreEqual(0, loop.PendingGrantCount);
    }

    [TestMethod]
    public async Task ConnectionState_LoopSinkRoutesClientWritesWithoutClientWriteLock()
    {
        var sink = new ScriptedSink { CanPost = false };
        using var loop = new H2H1ShardLoop(sink);
        using var cts = new CancellationTokenSource();
        var state = new Http2ConnectionState(1, cts) { LoopAffine = true, ShardLoop = loop };
        var rented = Http2WireBufferPool.Shared.Rent(4);
        new byte[] { 9, 8, 7, 6 }.CopyTo(rented, 0);

        state.EnqueueWriteRented(towardServer: false, state.ClientWriteLock, Stream.Null, rented, 4);

        Assert.AreEqual(0L, state.ClientWriteLockAcquisitions);
        Assert.AreEqual(4L, loop.PendingBytes);

        await loop.FlushAsync();
        CollectionAssert.AreEqual(new byte[] { 9, 8, 7, 6 }, sink.Written);
        Assert.AreEqual(0L, state.ClientWriteLockAcquisitions);
        Assert.IsTrue(loop.RentsBalanced);
    }

    [TestMethod]
    public void Loop_DeferredWindowUpdateGrantRunsInTurnFlowControlPhase()
    {
        var sink = new ScriptedSink { CanPost = true };
        using var loop = new H2H1ShardLoop(sink);

        loop.EnqueueClientWindowUpdateGrant(3, 128, 48);
        Assert.AreEqual(1, loop.PendingGrantCount);
        Assert.AreEqual(0L, loop.PendingBytes, "grant frames are encoded only in the turn phase");
        Assert.IsNotNull(sink.Posted, "enqueuing a grant schedules a shard turn");

        sink.Posted!.Invoke();

        Assert.AreEqual(0, loop.PendingGrantCount);
        Assert.AreEqual(26, sink.Written.Count, "connection + stream WINDOW_UPDATE frames");
        AssertWindowUpdate(sink.Written, 0, 0, 128);
        AssertWindowUpdate(sink.Written, 13, 3, 48);
        Assert.IsTrue(loop.RentsBalanced);
    }

    [TestMethod]
    public void Loop_DisposeReturnsQueuedFramesToPool()
    {
        var sink = new ScriptedSink { CanPost = false };
        var loop = new H2H1ShardLoop(sink);
        Assert.IsTrue(loop.TryEnqueueClientFrame(new byte[] { 1, 2, 3 }));
        Assert.IsTrue(loop.TryEnqueueClientFrame(new byte[] { 4, 5 }));

        loop.Dispose();

        Assert.AreEqual(0, loop.PendingFrames);
        Assert.AreEqual(0L, loop.PendingBytes);
        Assert.IsTrue(loop.RentsBalanced);
        Assert.IsFalse(loop.TryEnqueueClientFrame(new byte[] { 6 }), "enqueue after dispose is rejected");
    }

    private static void AssertWindowUpdate(List<byte> written, int offset, int expectedStreamId, int expectedIncrement)
    {
        Assert.AreEqual(4, written[offset + 2], "WINDOW_UPDATE payload is 4 bytes");
        Assert.AreEqual((byte)Http2FrameType.WindowUpdate, written[offset + 3]);
        Assert.AreEqual(0, written[offset + 4]);
        int streamId = (written[offset + 5] << 24) | (written[offset + 6] << 16)
            | (written[offset + 7] << 8) | written[offset + 8];
        Assert.AreEqual(expectedStreamId, streamId);
        int increment = (written[offset + 9] << 24) | (written[offset + 10] << 16)
            | (written[offset + 11] << 8) | written[offset + 12];
        Assert.AreEqual(expectedIncrement, increment);
    }

    private static void AssertEvents(List<string> actual, string[] expected)
    {
        Assert.AreEqual(expected.Length, actual.Count);
        for (int i = 0; i < expected.Length; i++)
            Assert.AreEqual(expected[i], actual[i], $"event {i}");
    }

    private sealed class ScriptedSink : IH2H1LoopClientSink
    {
        private readonly List<byte> _written = new();
        internal List<byte> Written => _written;
        internal int MaxPerWrite { get; init; } = int.MaxValue;
        internal bool CanPost { get; init; } = true;
        internal Action? Posted { get; private set; }
        internal List<string>? Events { get; init; }

        public bool TryPost(Action work)
        {
            Posted = work;
            return CanPost;
        }

        public ValueTask<int> WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
        {
            int count = Math.Min(buffer.Length, MaxPerWrite);
            for (int i = 0; i < count; i++)
                _written.Add(buffer.Span[i]);
            Events?.Add("write:" + count);
            return new ValueTask<int>(count);
        }
    }

    private sealed class ScriptedCodec : IH2H1LoopTlsCodec
    {
        private readonly List<string> _events;
        internal ScriptedCodec(List<string> events) => _events = events;

        public int Encrypt(ReadOnlySpan<byte> plaintext, Span<byte> destination)
        {
            _events.Add("encrypt:" + plaintext.Length);
            for (int i = 0; i < plaintext.Length; i++)
                destination[i] = (byte)(plaintext[i] ^ 0xFF);
            return plaintext.Length;
        }
    }
}
