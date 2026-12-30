using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Tls;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.StreamExtended.BufferPool;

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
    public async Task Loop_FullQueue_FrameWriterDoesNotFallThroughToSecondWriter()
    {
        var sink = new ScriptedSink { CanPost = false };
        using var loop = new H2H1ShardLoop(sink);
        var trap = new TrapWriteStream();
        await using var writer = new Http2FrameWriter(trap) { LoopSink = loop };
        var expected = new List<byte>();
        byte[] filler = new byte[4];
        for (int i = 0; i < H2H1LoopWriterQueue.MaxQueuedBuffers; i++)
        {
            filler[0] = 0x10;
            filler[1] = (byte)i;
            filler[2] = 0x01;
            filler[3] = 0x02;
            Assert.IsTrue(loop.TryEnqueueClientFrame(filler));
            expected.AddRange(filler);
        }

        Assert.AreEqual(H2H1LoopWriterQueue.MaxQueuedBuffers, loop.PendingFrames);
        byte[] extra = { 0xAA, 0xBB, 0xCC, 0xDD };
        byte[] rented = Http2WireBufferPool.Shared.Rent(extra.Length);
        extra.CopyTo(rented, 0);

        writer.EnqueueRentedSlice(rented, 0, extra.Length, flushImmediately: true, completeBatch: true);

        Assert.AreEqual(0, writer.PendingFrameCount, "no frame may enter the dedicated writer drain");
        Assert.AreEqual(0, trap.WriteCalls, "full loop queue must not fall through to the socket writer");
        Assert.AreEqual(H2H1LoopWriterQueue.MaxQueuedBuffers + 1, loop.PendingFrames,
            "the extra frame waits in the shard-loop queue");

        await loop.FlushAsync();
        expected.AddRange(extra);
        CollectionAssert.AreEqual(expected.ToArray(), sink.Written.ToArray());
        Assert.AreEqual(0, trap.WriteCalls);
        Assert.IsTrue(loop.RentsBalanced);
    }

    [TestMethod]
    public async Task Loop_FullQueue_ConnectionStateDoesNotFallThroughToSecondWriter()
    {
        var sink = new ScriptedSink { CanPost = false };
        using var loop = new H2H1ShardLoop(sink);
        using var cts = new CancellationTokenSource();
        var trap = new TrapWriteStream();
        await using var writer = new Http2FrameWriter(trap) { LoopSink = loop };
        var state = new Http2ConnectionState(1, cts)
        {
            LoopAffine = true,
            ShardLoop = loop,
            LoopShardIndex = 0,
            ClientFrameWriter = writer,
        };
        var expected = new List<byte>();
        byte[] filler = new byte[4];
        for (int i = 0; i < H2H1LoopWriterQueue.MaxQueuedBuffers; i++)
        {
            filler[0] = 0x20;
            filler[1] = (byte)i;
            filler[2] = 0x03;
            filler[3] = 0x04;
            Assert.IsTrue(loop.TryEnqueueClientFrame(filler));
            expected.AddRange(filler);
        }

        byte[] extra = { 0xEE, 0xDD, 0xCC, 0xBB };
        byte[] rented = Http2WireBufferPool.Shared.Rent(extra.Length);
        extra.CopyTo(rented, 0);

        state.EnqueueWriteRented(towardServer: false, state.ClientWriteLock, trap, rented, extra.Length);

        await Task.WhenAny(trap.WriteStarted.Task, Task.Delay(500)).ConfigureAwait(false);
        Assert.IsFalse(trap.WriteStarted.Task.IsCompleted,
            "full loop queue must not start a second concurrent writer on the socket");
        Assert.AreEqual(0, trap.WriteCalls);
        Assert.AreEqual(0L, state.ClientWriteLockAcquisitions);
        Assert.AreEqual(H2H1LoopWriterQueue.MaxQueuedBuffers + 1, loop.PendingFrames);

        await loop.FlushAsync();
        expected.AddRange(extra);
        CollectionAssert.AreEqual(expected.ToArray(), sink.Written.ToArray());
        Assert.AreEqual(0, trap.WriteCalls);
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
    public async Task Loop_CompletionSlot_OwnsBuffersUntilReleaseAfterDeferredFlush()
    {
        var sink = new ScriptedSink { CanPost = false, MaxPerWrite = 8 };
        using var loop = new H2H1ShardLoop(sink);
        await using var writer = new Http2FrameWriter(new TrapWriteStream()) { LoopSink = loop };

        long rentsBefore = H2H1SessionlessFastPath.BulkSlotRents;
        long returnsBefore = H2H1SessionlessFastPath.BulkSlotReturns;
        var first = new H2H1SessionlessFastPath.BulkBatchSlot();
        var second = new H2H1SessionlessFastPath.BulkBatchSlot();
        try
        {
            first.Reset(64);
            second.Reset(64);
            var firstBuffer = first.Buffer!;
            var secondBuffer = second.Buffer!;
            Array.Fill(firstBuffer, (byte)0x3C);
            Array.Fill(secondBuffer, (byte)0xA5);

            first.Enqueue(writer, 64);
            second.Enqueue(writer, 64);

            var firstDone = first.WaitAsync(CancellationToken.None);
            var secondDone = second.WaitAsync(CancellationToken.None);
            Assert.IsFalse(firstDone.IsCompleted, "completion must not fire before the loop flushes the frame");
            Assert.IsFalse(secondDone.IsCompleted, "completion must not fire before the loop flushes the frame");
            Assert.AreEqual(0L, writer.RentReturns, "a completion batch keeps its rent out of the pool");
            Assert.AreEqual(0L, H2H1SessionlessFastPath.BulkSlotReturns - returnsBefore,
                "slot buffers stay owned until Release");

            await loop.FlushAsync();
            await firstDone.WaitAsync(TimeSpan.FromSeconds(5));
            await secondDone.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.AreEqual(128, sink.Written.Count);
            Assert.IsTrue(firstBuffer.AsSpan(0, 64).ToArray().All(b => b == 0x3C),
                "the first slot buffer must not be returned or overwritten before release");
            Assert.IsTrue(secondBuffer.AsSpan(0, 64).ToArray().All(b => b == 0xA5),
                "the second slot buffer must not be returned or overwritten before release");
            Assert.AreSame(firstBuffer, first.Buffer);
            Assert.AreSame(secondBuffer, second.Buffer);
            Assert.AreEqual(2L, H2H1SessionlessFastPath.BulkSlotRents - rentsBefore);
            Assert.AreEqual(0L, H2H1SessionlessFastPath.BulkSlotReturns - returnsBefore,
                "flush completion never returns the slot's rent");
            Assert.AreEqual(0L, writer.RentReturns, "the writer never returns a completion-owned rent");
        }
        finally
        {
            first.Release();
            second.Release();
        }

        Assert.IsNull(first.Buffer);
        Assert.IsNull(second.Buffer);
        Assert.AreEqual(2L, H2H1SessionlessFastPath.BulkSlotReturns - returnsBefore);
    }

    [TestMethod]
    public async Task Loop_Close_AbandonsQueuedCompletionSoSlotDrainUnblocks()
    {
        var sink = new ScriptedSink { CanPost = false };
        var loop = new H2H1ShardLoop(sink);
        await using var writer = new Http2FrameWriter(new TrapWriteStream()) { LoopSink = loop };
        long returnsBefore = H2H1SessionlessFastPath.BulkSlotReturns;
        var slot = new H2H1SessionlessFastPath.BulkBatchSlot();
        slot.Reset(32);
        slot.Enqueue(writer, 32);
        var wait = slot.WaitAsync(CancellationToken.None);
        Assert.IsFalse(wait.IsCompleted);

        loop.Dispose();

        await wait.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(await slot.TryDrainAsync(), "abandoned completion releases the slot drain");
        Assert.AreEqual(0, loop.PendingFrames);
        Assert.IsTrue(loop.RentsBalanced);
        Assert.AreEqual(0L, H2H1SessionlessFastPath.BulkSlotReturns - returnsBefore,
            "abandon keeps ownership with the slot until it releases");

        slot.Release();
        Assert.IsNull(slot.Buffer);
        Assert.AreEqual(1L, H2H1SessionlessFastPath.BulkSlotReturns - returnsBefore);
    }

    [TestMethod]
    public async Task Loop_TlsCompletionWaitsForCiphertextSocketWrite()
    {
        var sink = new GatedWriteSink();
        var tls = new ScriptedCodec(new List<string>());
        using var loop = new H2H1ShardLoop(sink, tls);
        await using var writer = new Http2FrameWriter(new TrapWriteStream()) { LoopSink = loop };
        var completion = new CountingCompletion();
        var rented = Http2WireBufferPool.Shared.Rent(16);
        Array.Fill(rented, (byte)0x77);

        writer.EnqueueRentedSlice(rented, 0, 16, completeBatch: true, completion: completion);
        var flush = loop.FlushAsync();
        await sink.WriteStarted.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(0, completion.Written, "encrypting the frame must not signal its completion");

        sink.ReleaseWrite();
        await flush.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(1, completion.Written, "completion signals after the ciphertext write");

        Http2WireBufferPool.Shared.Return(rented);
        Assert.AreEqual(0L, writer.RentReturns);
    }

    [TestMethod]
    public void BulkBatchSlot_ResetCapsRentAtSoHSize()
    {
        foreach (int requested in new[] { 65_572, int.MaxValue })
        {
            var slot = new H2H1SessionlessFastPath.BulkBatchSlot();
            try
            {
                slot.Reset(requested);
                Assert.IsNotNull(slot.Buffer);
                Assert.IsTrue(slot.Buffer!.Length <= H2H1SessionlessFastPath.BulkSlotMaxWireBytes,
                    $"rented {slot.Buffer.Length} bytes, expected at most 65,536");
                Assert.IsTrue(slot.Buffer.Length <= 65_536);
            }
            finally
            {
                slot.Release();
            }
        }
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

    [TestMethod]
    public async Task Loop_InboundReadIsDeferredToShardTurnAndDrainsReadyList()
    {
        var sink = new ScriptedSink { CanPost = true };
        using var loop = new H2H1ShardLoop(sink);
        byte[] frame = WindowUpdateFrame(1, 32);
        sink.EnqueueRead(frame);
        byte[] buffer = new byte[16];

        var read = loop.ReadClientAsync(buffer, CancellationToken.None);

        Assert.IsFalse(read.IsCompleted, "the frame reader must wait for the shard turn");
        Assert.AreEqual(0, sink.ReadAttempts, "the socket recv must not run on the caller thread");
        Assert.AreEqual(1, sink.PostedWork.Count);
        Assert.AreEqual(0, loop.PendingInboundReady);
        Assert.AreEqual(0, loop.PendingParsedReady);
        Assert.AreEqual(0, loop.ParsedWindowUpdateFrames, "parse has not run before the shard turn");

        sink.RunNextPosted();

        Assert.AreEqual(1, sink.ReadAttempts);
        Assert.AreEqual(frame.Length, await read);
        CollectionAssert.AreEqual(frame, buffer.AsSpan(0, frame.Length).ToArray());
        Assert.AreEqual(0, loop.PendingInboundReady, "the turn ready list is drained in the ready phase");
        Assert.AreEqual(0, loop.PendingParsedReady, "parsed work is drained into delivery in the ready phase");
        Assert.AreEqual(1, loop.ParsedWindowUpdateFrames, "WINDOW_UPDATE parsed on the shard turn");
        Assert.AreEqual(0, loop.BufferedInboundBytes);
    }

    [TestMethod]
    public async Task Loop_InboundReadServesBufferedRemainderWithoutAnotherTurn()
    {
        var sink = new ScriptedSink { CanPost = true };
        using var loop = new H2H1ShardLoop(sink);
        byte[] frame = WindowUpdateFrame(1, 7);
        sink.EnqueueRead(frame);
        byte[] first = new byte[3];
        byte[] second = new byte[32];

        var read = loop.ReadClientAsync(first, CancellationToken.None);
        sink.RunNextPosted();
        Assert.AreEqual(3, await read);
        CollectionAssert.AreEqual(frame.AsSpan(0, 3).ToArray(), first);
        Assert.IsTrue(loop.BufferedInboundBytes > 0 || loop.HasDeliverable);

        var remainder = loop.ReadClientAsync(second, CancellationToken.None);
        Assert.IsTrue(remainder.IsCompletedSuccessfully, "parsed remainder returns synchronously");
        Assert.AreEqual(frame.Length - 3, await remainder);
        CollectionAssert.AreEqual(frame.AsSpan(3).ToArray(), second.AsSpan(0, frame.Length - 3).ToArray());
        Assert.AreEqual(0, loop.BufferedInboundBytes);
        Assert.AreEqual(1, sink.ReadAttempts);
        Assert.AreEqual(0, sink.PostedWork.Count);
    }

    [TestMethod]
    [Timeout(10000)]
    public async Task Loop_InboundWouldBlockWaitsForReadEdgeCallback()
    {
        var sink = new ScriptedSink { CanPost = true };
        using var loop = new H2H1ShardLoop(sink);
        sink.EnqueueWouldBlock();
        byte[] buffer = new byte[16];

        var read = loop.ReadClientAsync(buffer, CancellationToken.None);
        sink.RunNextPosted();

        Assert.AreEqual(1, sink.ReadAttempts);
        Assert.IsFalse(read.IsCompleted, "would-block keeps the read parked for the next read edge");
        Assert.IsNotNull(sink.ReadReadyCallback);
        Assert.AreEqual(0, sink.PostedWork.Count);

        byte[] frame = SettingsFrame(ack: false);
        sink.EnqueueRead(frame);
        sink.ReadReadyCallback!.Invoke();
        Assert.AreEqual(1, sink.PostedWork.Count);
        sink.RunNextPosted();

        Assert.AreEqual(frame.Length, await read);
        CollectionAssert.AreEqual(frame, buffer.AsSpan(0, frame.Length).ToArray());
        Assert.AreEqual(1, loop.ParsedSettingsFrames);
    }

    [TestMethod]
    [Timeout(10000)]
    public async Task Loop_InboundEofCompletesZeroAndErrorFaultsTheRead()
    {
        var eofSink = new ScriptedSink { CanPost = true };
        using (var eofLoop = new H2H1ShardLoop(eofSink))
        {
            eofSink.EnqueueEof();
            var eofRead = eofLoop.ReadClientAsync(new byte[4], CancellationToken.None);
            eofSink.RunNextPosted();
            Assert.AreEqual(0, await eofRead);
        }

        var errorSink = new ScriptedSink { CanPost = true };
        using (var errorLoop = new H2H1ShardLoop(errorSink))
        {
            errorSink.EnqueueReadError(new IOException("intake boom"));
            var errorRead = errorLoop.ReadClientAsync(new byte[4], CancellationToken.None);
            errorSink.RunNextPosted();
            await Assert.ThrowsExceptionAsync<IOException>(async () => await errorRead);
        }
    }

    [TestMethod]
    [Timeout(10000)]
    public async Task Loop_DisposeFaultsAParkedInboundReadAndClearsReadCallback()
    {
        var sink = new ScriptedSink { CanPost = true };
        var loop = new H2H1ShardLoop(sink);
        sink.EnqueueWouldBlock();
        var read = loop.ReadClientAsync(new byte[4], CancellationToken.None);
        sink.RunNextPosted();
        Assert.IsFalse(read.IsCompleted);

        loop.Dispose();

        Assert.IsNull(sink.ReadReadyCallback, "dispose clears the reactor read-edge callback");
        await Assert.ThrowsExceptionAsync<ObjectDisposedException>(async () => await read);
    }

    [TestMethod]
    [Timeout(10000)]
    public async Task ClientStream_ConsumesHttpStreamBufferedBytesBeforeLoopIntake()
    {
        var sink = new ScriptedSink { CanPost = true };
        using var loop = new H2H1ShardLoop(sink);
        using var http = new HttpStream(new ProxyServer(), new MemoryStream(new byte[] { 1, 2, 3, 4, 5 }),
            new DefaultBufferPool(), CancellationToken.None, false);
        byte[] one = new byte[1];
        Assert.AreEqual(1, await http.ReadAsync(one));
        Assert.AreEqual(1, one[0]);
        Assert.IsTrue(http.Available > 0, "the preface read leaves the following frames buffered");

        using var facade = new H2H1LoopClientStream(http, loop);
        byte[] got = new byte[16];
        int buffered = await facade.ReadAsync(got.AsMemory(0, 4));
        Assert.AreEqual(4, buffered, "buffered HttpStream bytes are delivered before the loop socket read");
        CollectionAssert.AreEqual(new byte[] { 2, 3, 4, 5 }, got.AsSpan(0, 4).ToArray());
        Assert.AreEqual(0, sink.ReadAttempts, "the loop intake has not been asked for bytes yet");
        Assert.AreEqual(0, sink.PostedWork.Count);

        byte[] frame = WindowUpdateFrame(3, 9);
        sink.EnqueueRead(frame);
        var loopRead = facade.ReadAsync(got.AsMemory(0, frame.Length));
        Assert.IsFalse(loopRead.IsCompleted);
        sink.RunNextPosted();
        Assert.AreEqual(frame.Length, await loopRead);
        CollectionAssert.AreEqual(frame, got.AsSpan(0, frame.Length).ToArray());
    }

    [TestMethod]
    [Timeout(10000)]
    public async Task Loop_ParsedFrameDispatchContinuationRunsInlineOnShardTurn()
    {
        var sink = new ScriptedSink { CanPost = true };
        using var loop = new H2H1ShardLoop(sink);
        byte[] frame = HeadersFrame(1, new byte[] { 0x82, 0x86 });
        sink.EnqueueRead(frame);
        byte[] buffer = new byte[frame.Length];

        var read = loop.ReadClientAsync(buffer, CancellationToken.None);
        Assert.IsFalse(read.IsCompleted, "the read parks until the shard turn");

        int turnThread = Environment.CurrentManagedThreadId;
        int dispatchThread = -1;
        bool ranBeforeTurnReturned = false;
        async Task DispatchAsync()
        {
            int got = await read.ConfigureAwait(false);
            dispatchThread = Environment.CurrentManagedThreadId;
            ranBeforeTurnReturned = true;
            Assert.AreEqual(frame.Length, got);
        }

        var dispatch = DispatchAsync();
        Assert.IsFalse(dispatch.IsCompleted, "dispatch waits for the shard turn");
        Assert.AreEqual(-1, dispatchThread);

        sink.RunNextPosted();

        Assert.IsTrue(ranBeforeTurnReturned, "dispatch ran before the shard turn returned");
        Assert.IsTrue(dispatch.IsCompleted, "the dispatch continuation ran inside the shard turn");
        Assert.AreEqual(turnThread, dispatchThread,
            "dispatch ran on the shard turn thread, not a thread-pool hop");
        await dispatch;
    }

    [TestMethod]
    [Timeout(10000)]
    public async Task Loop_MultipleParsedFramesDispatchInOrderWithinOneShardTurn()
    {
        var sink = new ScriptedSink { CanPost = true };
        using var loop = new H2H1ShardLoop(sink);
        byte[] first = HeadersFrame(1, new byte[] { 0x82, 0x86 });
        byte[] second = HeadersFrame(3, new byte[] { 0x82, 0x86 });
        byte[] stream = new byte[first.Length + second.Length];
        first.CopyTo(stream, 0);
        second.CopyTo(stream, first.Length);
        sink.EnqueueRead(stream);
        byte[] buffer = new byte[first.Length];

        int dispatched = 0;
        async Task ReadBothAsync()
        {
            for (int i = 0; i < 2; i++)
            {
                int got = await loop.ReadClientAsync(buffer, CancellationToken.None).ConfigureAwait(false);
                Assert.AreEqual(first.Length, got);
                dispatched++;
            }
        }

        var task = ReadBothAsync();
        Assert.IsFalse(task.IsCompleted, "nothing is dispatched before the shard turn");

        sink.RunNextPosted();

        Assert.IsTrue(task.IsCompleted, "both frames dispatched inside the single shard turn");
        Assert.AreEqual(2, dispatched);
        Assert.AreEqual(2, loop.ParsedHeadersFrames);
        Assert.AreEqual(1, sink.ReadAttempts);
        await task;
    }

    [TestMethod]
    [Timeout(10000)]
    public async Task Loop_ParsesControlAndDataFramesOnShardTurnIntoDeferredReadyList()
    {
        var sink = new ScriptedSink { CanPost = true };
        using var loop = new H2H1ShardLoop(sink);
        byte[] headers = HeadersFrame(1, new byte[] { 0x82, 0x86 });
        byte[] data = DataFrame(1, new byte[] { 10, 20, 30, 40 });
        byte[] settings = SettingsFrame(ack: false);
        byte[] window = WindowUpdateFrame(1, 64);
        var stream = new byte[headers.Length + data.Length + settings.Length + window.Length];
        headers.CopyTo(stream, 0);
        data.CopyTo(stream, headers.Length);
        settings.CopyTo(stream, headers.Length + data.Length);
        window.CopyTo(stream, headers.Length + data.Length + settings.Length);
        sink.EnqueueRead(stream);
        byte[] buffer = new byte[stream.Length];

        var read = loop.ReadClientAsync(buffer, CancellationToken.None);
        Assert.IsFalse(read.IsCompleted, "no parse or delivery before the shard turn");
        Assert.AreEqual(0, loop.ParsedHeadersFrames);
        Assert.AreEqual(0, loop.ParsedDataFrames);
        Assert.AreEqual(0, loop.ParsedSettingsFrames);
        Assert.AreEqual(0, loop.ParsedWindowUpdateFrames);
        Assert.AreEqual(0, loop.PendingParsedReady);

        sink.RunNextPosted();

        Assert.AreEqual(stream.Length, await read);
        CollectionAssert.AreEqual(stream, buffer);
        Assert.AreEqual(1, loop.ParsedHeadersFrames);
        Assert.AreEqual(1, loop.ParsedDataFrames);
        Assert.AreEqual(1, loop.ParsedSettingsFrames);
        Assert.AreEqual(1, loop.ParsedWindowUpdateFrames);
        Assert.AreEqual(0, loop.PendingParsedReady, "turn-local ready list drained in the ready phase");
        Assert.AreEqual(1, sink.ReadAttempts);
    }

    [TestMethod]
    [Timeout(10000)]
    public async Task Loop_PartialFrameWaitsForNextShardTurnBeforeDelivering()
    {
        var sink = new ScriptedSink { CanPost = true };
        using var loop = new H2H1ShardLoop(sink);
        byte[] headers = HeadersFrame(5, new byte[] { 0x82, 0x84, 0x86, 0x41, 0x03 });
        int split = 11;
        byte[] first = headers.AsSpan(0, split).ToArray();
        byte[] second = headers.AsSpan(split).ToArray();
        sink.EnqueueRead(first);
        byte[] buffer = new byte[headers.Length];

        var read = loop.ReadClientAsync(buffer, CancellationToken.None);
        sink.RunNextPosted();

        Assert.IsFalse(read.IsCompleted, "an incomplete frame is not delivered to the frame reader");
        Assert.AreEqual(0, loop.ParsedHeadersFrames);
        Assert.AreEqual(0, loop.PendingParsedReady);
        Assert.IsNotNull(sink.ReadReadyCallback);
        Assert.AreEqual(split, loop.BufferedInboundBytes, "partial frame stays buffered on the shard");

        sink.EnqueueRead(second);
        sink.ReadReadyCallback!.Invoke();
        Assert.AreEqual(1, sink.PostedWork.Count);
        sink.RunNextPosted();

        Assert.AreEqual(headers.Length, await read);
        CollectionAssert.AreEqual(headers, buffer);
        Assert.AreEqual(1, loop.ParsedHeadersFrames, "HEADERS parsed on the completing shard turn");
        Assert.AreEqual(0, loop.BufferedInboundBytes);
    }

    [TestMethod]
    [Timeout(10000)]
    public async Task Loop_OversizedFrameFallsBackToRawPassthrough()
    {
        var sink = new ScriptedSink { CanPost = true };
        using var loop = new H2H1ShardLoop(sink);
        int payloadLength = 40 * 1024;
        byte[] payload = new byte[payloadLength];
        for (int i = 0; i < payload.Length; i++)
            payload[i] = (byte)(i & 0xff);
        byte[] frame = DataFrame(1, payload);
        byte[] buffer = new byte[8 * 1024];
        const int firstChunk = 32 * 1024;
        sink.EnqueueRead(frame.AsSpan(0, firstChunk).ToArray());
        sink.EnqueueRead(frame.AsSpan(firstChunk).ToArray());
        int delivered = 0;

        while (delivered < frame.Length)
        {
            var read = loop.ReadClientAsync(buffer, CancellationToken.None);
            if (!read.IsCompleted)
                sink.RunNextPosted();
            int got = await read;
            Assert.IsTrue(got > 0);
            CollectionAssert.AreEqual(frame.AsSpan(delivered, got).ToArray(), buffer.AsSpan(0, got).ToArray());
            delivered += got;
        }

        Assert.AreEqual(frame.Length, delivered);
        Assert.AreEqual(0, loop.ParsedDataFrames, "oversized frame streams raw without full-frame parse");
        Assert.AreEqual(0, loop.BufferedInboundBytes);
    }

    [TestMethod]
    public async Task OriginLoop_RequestWrite_CompletesOnTheShardTurnWithoutTouchingRawTransport()
    {
        var sink = new ScriptedOriginSink();
        using var loop = new H2H1OriginLoop(sink);
        var inner = new ThrowingStream();
        var facade = new H2H1LoopOriginStream(inner, loop);
        byte[] request = "GET / HTTP/1.1\r\nHost: origin.test\r\n\r\n"u8.ToArray();

        var write = facade.WriteAsync(request, CancellationToken.None);
        Assert.IsFalse(write.IsCompleted, "origin write must wait for the shard turn, not run inline");
        bool continuedInTurn = false;
        var observed = ObserveWrite(write, () => sink.InTurn, value => continuedInTurn = value);

        sink.RunNextPosted();
        await observed.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.IsTrue(continuedInTurn, "write continuation must resume inline on the shard turn");
        CollectionAssert.AreEqual(request, sink.Written.ToArray());
        Assert.AreEqual(0, inner.WriteCalls, "raw transport write must not run off the shard turn");
        Assert.IsTrue(sink.WriteTurnCount > 0);
    }

    [TestMethod]
    public async Task OriginLoop_ResponseRead_CompletesOnTheShardTurnAndRepostsOnReadEdge()
    {
        var sink = new ScriptedOriginSink();
        using var loop = new H2H1OriginLoop(sink);
        var inner = new ThrowingStream();
        var facade = new H2H1LoopOriginStream(inner, loop);
        byte[] response = "HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok"u8.ToArray();
        sink.EnqueueWouldBlock();
        sink.EnqueueRead(response);
        var buffer = new byte[response.Length];

        var read = facade.ReadAsync(buffer, CancellationToken.None);
        Assert.IsFalse(read.IsCompleted);
        sink.RunNextPosted();
        Assert.IsFalse(read.IsCompleted, "wouldBlock must park until the epoll read edge arrives");
        Assert.IsNotNull(sink.ReadReadyCallback, "origin loop must install a read-edge callback");

        bool continuedInTurn = false;
        var observed = ObserveRead(read, () => sink.InTurn, value => continuedInTurn = value);
        sink.RaiseReadReady();
        sink.RunNextPosted();
        int count = await observed.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.IsTrue(continuedInTurn, "read continuation must resume inline on the shard turn");
        Assert.AreEqual(response.Length, count);
        CollectionAssert.AreEqual(response, buffer);
        Assert.AreEqual(0, inner.ReadCalls, "raw transport read must not run off the shard turn");
    }

    [TestMethod]
    public async Task OriginLoop_WriteWouldBlock_RepostsOnWriteEdgeUntilComplete()
    {
        var sink = new ScriptedOriginSink { MaxPerWrite = 5, BlockFirstWrite = true };
        using var loop = new H2H1OriginLoop(sink);
        byte[] request = "PUT /upload HTTP/1.1\r\nContent-Length: 12\r\n\r\n0123456789ab"u8.ToArray();

        var write = loop.WriteAsync(request, CancellationToken.None);
        sink.RunNextPosted();
        Assert.IsFalse(write.IsCompleted, "a wouldBlock send parks until the write edge");

        int guard = 0;
        while (!write.IsCompleted && guard++ < 8)
        {
            sink.RaiseWriteReady();
            sink.RunNextPosted();
        }

        await write.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        CollectionAssert.AreEqual(request, sink.Written.ToArray());
        Assert.IsTrue(guard <= 8, "partial writes must complete through re-posted shard turns");
        Assert.IsTrue(sink.WriteTurnCount > 1);
    }

    [TestMethod]
    public void OriginStream_TryWrap_RejectsNonPinnedTransport()
    {
        var inner = new ThrowingStream();
        Assert.IsFalse(H2H1LoopOriginStream.TryWrap(inner, out _, out var loop));
        Assert.IsNull(loop);
    }

    [TestMethod]
    public void LoopClientTls_EncryptsOutboundAndDecryptsInbound()
    {
        using var peerWrite = NewProtector(0x11);
        using var peerRead = NewProtector(0x22);
        var keys = new TlsTrafficKeys(NewProtector(0x11), NewProtector(0x22), isTls12: false,
            TlsAeadSuite.Aes128Gcm);
        using var codec = H2H1LoopClientTls.TryCreate(keys, ReadOnlySpan<byte>.Empty, ReadOnlySpan<byte>.Empty);
        Assert.IsNotNull(codec);

        byte[] plaintext = "hello h2tls shard loop"u8.ToArray();
        byte[] inboundCipher = new byte[128];
        int cipherLength = peerWrite.Protect(23, plaintext, inboundCipher);
        inboundCipher.AsSpan(0, cipherLength).CopyTo(codec.GetCipherWriteSpan());
        codec.CommitCipher(cipherLength);

        byte[] inboundPlain = new byte[plaintext.Length];
        int read = codec.DecryptInto(inboundPlain, out Exception? error);
        Assert.IsNull(error);
        Assert.AreEqual(plaintext.Length, read);
        CollectionAssert.AreEqual(plaintext, inboundPlain);

        byte[] outboundCipher = new byte[128];
        int outboundLength = codec.Encrypt(plaintext, outboundCipher);
        var result = peerRead.TryUnprotect(outboundCipher.AsSpan(0, outboundLength));
        Assert.IsTrue(result.Success);
        Assert.AreEqual((byte)23, result.ContentType);
        Assert.AreEqual(plaintext.Length, result.ContentLength);
        CollectionAssert.AreEqual(plaintext,
            outboundCipher.AsSpan(result.ContentOffset, result.ContentLength).ToArray());
    }

    [TestMethod]
    public void LoopClientTls_ReplaysPlaintextAndCiphertextTailsBeforeFirstTurn()
    {
        using var peerWrite = NewProtector(0x11);
        var keys = new TlsTrafficKeys(NewProtector(0x11), NewProtector(0x22), isTls12: false,
            TlsAeadSuite.Aes128Gcm);
        byte[] plainTail = new byte[] { 1, 2, 3 };
        byte[] cipherPlain = new byte[] { 4, 5, 6, 7, 8 };
        byte[] cipherTail = new byte[128];
        int cipherLength = peerWrite.Protect(23, cipherPlain, cipherTail);
        using var codec = H2H1LoopClientTls.TryCreate(keys, cipherTail.AsSpan(0, cipherLength), plainTail);
        Assert.IsNotNull(codec);

        byte[] destination = new byte[plainTail.Length + cipherPlain.Length];
        int written = codec.DecryptInto(destination, out Exception? error);
        Assert.IsNull(error);
        Assert.AreEqual(destination.Length, written);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, destination);
    }

    [TestMethod]
    public void LoopClientTls_PartialDecryptRetainsRecordRemainder()
    {
        using var peerWrite = NewProtector(0x11);
        var keys = new TlsTrafficKeys(NewProtector(0x11), NewProtector(0x22), isTls12: false,
            TlsAeadSuite.Aes128Gcm);
        byte[] plaintext = new byte[300];
        for (int i = 0; i < plaintext.Length; i++)
            plaintext[i] = (byte)i;
        byte[] cipher = new byte[400];
        int cipherLength = peerWrite.Protect(23, plaintext, cipher);
        using var codec = H2H1LoopClientTls.TryCreate(keys, ReadOnlySpan<byte>.Empty, ReadOnlySpan<byte>.Empty);
        Assert.IsNotNull(codec);
        cipher.AsSpan(0, cipherLength).CopyTo(codec.GetCipherWriteSpan());
        codec.CommitCipher(cipherLength);

        byte[] first = new byte[100];
        int firstRead = codec.DecryptInto(first, out Exception? error);
        Assert.IsNull(error);
        Assert.AreEqual(100, firstRead);
        CollectionAssert.AreEqual(plaintext.AsSpan(0, 100).ToArray(), first);

        byte[] rest = new byte[200];
        int restRead = codec.DecryptInto(rest, out error);
        Assert.IsNull(error);
        Assert.AreEqual(200, restRead);
        CollectionAssert.AreEqual(plaintext.AsSpan(100, 200).ToArray(), rest);
    }

    [TestMethod]
    public void LoopClientTls_HandlesKeyUpdateAndAnswersUnderOldWriteKey()
    {
        const string secret = "0123456789abcdef0123456789abcdef";
        using var peerWrite = NewProtector(0x11);
        using var peerRead = NewProtector(0x22);
        var clientRead = NewProtector(0x11);
        var clientWrite = NewProtector(0x22);
        byte[] secretBytes = System.Text.Encoding.ASCII.GetBytes(secret);
        peerWrite.AttachKeyUpdateState(secretBytes, HashAlgorithmName.SHA256);
        peerRead.AttachKeyUpdateState(secretBytes, HashAlgorithmName.SHA256);
        clientRead.AttachKeyUpdateState(secretBytes, HashAlgorithmName.SHA256);
        clientWrite.AttachKeyUpdateState(secretBytes, HashAlgorithmName.SHA256);
        var keys = new TlsTrafficKeys(clientRead, clientWrite, isTls12: false, TlsAeadSuite.Aes128Gcm);
        using var codec = H2H1LoopClientTls.TryCreate(keys, ReadOnlySpan<byte>.Empty, ReadOnlySpan<byte>.Empty);
        Assert.IsNotNull(codec);

        byte[] keyUpdate = new byte[] { 24, 0, 0, 1, 1 };
        byte[] record = new byte[128];
        int recordLength = peerWrite.Protect(22, keyUpdate, record);
        byte[] scratch = new byte[1];
        record.AsSpan(0, recordLength).CopyTo(codec.GetCipherWriteSpan());
        codec.CommitCipher(recordLength);
        int decrypted = codec.DecryptInto(scratch, out Exception? error);
        Assert.IsNull(error);
        Assert.AreEqual(0, decrypted);
        Assert.IsTrue(codec.HasPendingControl);
        Assert.IsTrue(peerWrite.TryRotateKey());

        byte[] response = new byte[128];
        int responseLength = codec.SealPendingControl(response);
        Assert.IsFalse(codec.HasPendingControl);
        var responseResult = peerRead.TryUnprotect(response.AsSpan(0, responseLength));
        Assert.IsTrue(responseResult.Success);
        Assert.AreEqual((byte)22, responseResult.ContentType);
        CollectionAssert.AreEqual(new byte[] { 24, 0, 0, 1, 0 },
            response.AsSpan(responseResult.ContentOffset, responseResult.ContentLength).ToArray());
        Assert.IsTrue(peerRead.TryRotateKey());

        byte[] outboundPlain = new byte[] { 9, 8, 7 };
        byte[] outboundCipher = new byte[128];
        int outboundLength = codec.Encrypt(outboundPlain, outboundCipher);
        var outboundResult = peerRead.TryUnprotect(outboundCipher.AsSpan(0, outboundLength));
        Assert.IsTrue(outboundResult.Success);
        CollectionAssert.AreEqual(outboundPlain,
            outboundCipher.AsSpan(outboundResult.ContentOffset, outboundResult.ContentLength).ToArray());

        byte[] inboundPlain = new byte[] { 6, 5, 4 };
        int nextLength = peerWrite.Protect(23, inboundPlain, record);
        record.AsSpan(0, nextLength).CopyTo(codec.GetCipherWriteSpan());
        codec.CommitCipher(nextLength);
        byte[] plainDestination = new byte[inboundPlain.Length];
        int inboundRead = codec.DecryptInto(plainDestination, out error);
        Assert.IsNull(error);
        Assert.AreEqual(inboundPlain.Length, inboundRead);
        CollectionAssert.AreEqual(inboundPlain, plainDestination);
        Assert.AreEqual(0, codec.SealPendingControl(response), "no pending control returns zero");
    }

    [TestMethod]
    public void LoopClientTls_TryCreate_RejectsInvalidKeysAndOversizedTails()
    {
        Assert.IsNull(H2H1LoopClientTls.TryCreate(default, ReadOnlySpan<byte>.Empty, ReadOnlySpan<byte>.Empty));
        using var read = NewProtector(0x11);
        using var write = NewProtector(0x22);
        var keys = new TlsTrafficKeys(read, write, isTls12: false, TlsAeadSuite.Aes128Gcm);
        Assert.IsNull(H2H1LoopClientTls.TryCreate(keys,
            new byte[H2H1LoopClientTls.CipherCapacity + 1], ReadOnlySpan<byte>.Empty));
        Assert.IsNull(H2H1LoopClientTls.TryCreate(keys,
            ReadOnlySpan<byte>.Empty, new byte[TlsRecordProtector.MaxPlaintext + 1]));
    }

    [TestMethod]
    public async Task Loop_DecryptsInboundAndEncryptsOutboundOnShardTurnWithDetachedTls()
    {
        using var peerWrite = NewProtector(0x11);
        using var peerRead = NewProtector(0x22);
        var keys = new TlsTrafficKeys(NewProtector(0x11), NewProtector(0x22), isTls12: false,
            TlsAeadSuite.Aes128Gcm);
        var codec = H2H1LoopClientTls.TryCreate(keys, ReadOnlySpan<byte>.Empty, ReadOnlySpan<byte>.Empty);
        Assert.IsNotNull(codec);
        var sink = new ScriptedSink();
        using var loop = new H2H1ShardLoop(sink, codec);

        byte[] inboundFrame = SettingsFrame(false);
        byte[] inboundCipher = new byte[128];
        int inboundCipherLength = peerWrite.Protect(23, inboundFrame, inboundCipher);
        sink.EnqueueRead(inboundCipher.AsSpan(0, inboundCipherLength).ToArray());

        byte[] inboundPlain = new byte[inboundFrame.Length];
        ValueTask<int> pending = loop.ReadClientAsync(inboundPlain, CancellationToken.None);
        Assert.IsTrue(sink.PostedWork.Count > 0, "inbound read must schedule a shard turn");
        sink.RunNextPosted();
        int read = await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(inboundFrame.Length, read);
        CollectionAssert.AreEqual(inboundFrame, inboundPlain);

        byte[] outboundFrame = WindowUpdateFrame(1, 1024);
        Assert.IsTrue(loop.TryEnqueueClientFrame(outboundFrame));
        int guard = 0;
        while (sink.PostedWork.Count > 0 && guard++ < 8)
            sink.RunNextPosted();

        byte[] written = sink.Written.ToArray();
        var result = peerRead.TryUnprotect(written);
        Assert.IsTrue(result.Success);
        Assert.AreEqual((byte)23, result.ContentType);
        CollectionAssert.AreEqual(outboundFrame,
            written.AsSpan(result.ContentOffset, result.ContentLength).ToArray());
        Assert.IsTrue(loop.RentsBalanced);
    }

    private static TlsRecordProtector NewProtector(byte fill)
    {
        var key = new byte[16];
        var iv = new byte[12];
        Array.Fill(key, fill);
        Array.Fill(iv, (byte)(fill + 1));
        return new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
    }

    private static async Task ObserveWrite(ValueTask pending, Func<bool> inTurn, Action<bool> record)
    {
        await pending;
        record(inTurn());
    }

    private static async Task<int> ObserveRead(ValueTask<int> pending, Func<bool> inTurn, Action<bool> record)
    {
        int value = await pending;
        record(inTurn());
        return value;
    }

    private static byte[] WindowUpdateFrame(int streamId, int increment)
    {
        var frame = new byte[13];
        Http2FrameHeader.Write(frame, 4, Http2FrameType.WindowUpdate, 0, streamId);
        frame[9] = (byte)((increment >> 24) & 0x7f);
        frame[10] = (byte)((increment >> 16) & 0xff);
        frame[11] = (byte)((increment >> 8) & 0xff);
        frame[12] = (byte)(increment & 0xff);
        return frame;
    }

    private static byte[] SettingsFrame(bool ack)
    {
        var frame = new byte[9];
        Http2FrameHeader.Write(frame, 0, Http2FrameType.Settings, ack ? Http2FrameFlag.Ack : 0, 0);
        return frame;
    }

    private static byte[] DataFrame(int streamId, byte[] payload)
    {
        var frame = new byte[9 + payload.Length];
        Http2FrameHeader.Write(frame, payload.Length, Http2FrameType.Data, 0, streamId);
        payload.CopyTo(frame, 9);
        return frame;
    }

    private static byte[] HeadersFrame(int streamId, byte[] payload)
    {
        var frame = new byte[9 + payload.Length];
        Http2FrameHeader.Write(frame, payload.Length, Http2FrameType.Headers, Http2FrameFlag.EndHeaders, streamId);
        payload.CopyTo(frame, 9);
        return frame;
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
        private readonly Queue<ScriptedRead> _reads = new();
        internal List<byte> Written => _written;
        internal int MaxPerWrite { get; init; } = int.MaxValue;
        internal bool CanPost { get; init; } = true;
        internal Action? Posted { get; private set; }
        internal List<Action> PostedWork { get; } = new();
        internal List<string>? Events { get; init; }
        internal Action? ReadReadyCallback { get; private set; }
        internal int ReadAttempts { get; private set; }

        internal void EnqueueRead(byte[] data) => _reads.Enqueue(new ScriptedRead { Data = data });
        internal void EnqueueWouldBlock() => _reads.Enqueue(new ScriptedRead { WouldBlock = true });
        internal void EnqueueEof() => _reads.Enqueue(new ScriptedRead { Eof = true });
        internal void EnqueueReadError(Exception error) => _reads.Enqueue(new ScriptedRead { Error = error });

        internal void RunNextPosted()
        {
            var work = PostedWork[0];
            PostedWork.RemoveAt(0);
            work();
        }

        public bool TryPost(Action work)
        {
            Posted = work;
            PostedWork.Add(work);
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

        public bool TryReadNonBlocking(Span<byte> destination, out int count, out bool wouldBlock, out bool eof,
            out Exception? error)
        {
            ReadAttempts++;
            count = 0;
            wouldBlock = false;
            eof = false;
            error = null;
            if (_reads.Count == 0)
            {
                wouldBlock = true;
                return true;
            }

            ScriptedRead next = _reads.Dequeue();
            if (next.Error != null)
            {
                error = next.Error;
                return true;
            }

            if (next.WouldBlock)
            {
                wouldBlock = true;
                return true;
            }

            if (next.Eof)
            {
                eof = true;
                return true;
            }

            count = Math.Min(next.Data!.Length, destination.Length);
            next.Data.AsSpan(0, count).CopyTo(destination);
            return true;
        }

        public void SetReadReadyCallback(Action? callback) => ReadReadyCallback = callback;

        private sealed class ScriptedRead
        {
            internal byte[]? Data { get; init; }
            internal bool WouldBlock { get; init; }
            internal bool Eof { get; init; }
            internal Exception? Error { get; init; }
        }
    }

    private sealed class CountingCompletion : Http2FrameWriter.IBatchWriteCompletion
    {
        public int Written { get; private set; }

        public void OnBatchWritten() => Written++;
    }

    private sealed class GatedWriteSink : IH2H1LoopClientSink
    {
        private readonly TaskCompletionSource _writeStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseWrite =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task WriteStarted => _writeStarted.Task;
        internal void ReleaseWrite() => _releaseWrite.TrySetResult();

        public bool TryPost(Action work) => false;

        public async ValueTask<int> WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
        {
            _writeStarted.TrySetResult();
            await _releaseWrite.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return buffer.Length;
        }

        public bool TryReadNonBlocking(Span<byte> destination, out int count, out bool wouldBlock, out bool eof,
            out Exception? error)
        {
            count = 0;
            wouldBlock = true;
            eof = false;
            error = null;
            return true;
        }

        public void SetReadReadyCallback(Action? callback)
        {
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

    private sealed class ScriptedOriginSink : IH2H1LoopOriginSink
    {
        private readonly Queue<OriginRead> _reads = new();
        private bool _blockFirstWrite;
        internal List<byte> Written { get; } = new();
        internal int MaxPerWrite { get; init; } = int.MaxValue;
        internal bool BlockFirstWrite
        {
            get => _blockFirstWrite;
            init => _blockFirstWrite = value;
        }
        internal int WriteTurnCount { get; private set; }
        internal bool InTurn { get; private set; }
        internal Action? ReadReadyCallback { get; private set; }
        internal Action? WriteReadyCallback { get; private set; }
        private readonly List<Action> _posted = new();

        internal void EnqueueRead(byte[] data) => _reads.Enqueue(new OriginRead { Data = data });
        internal void EnqueueWouldBlock() => _reads.Enqueue(new OriginRead { WouldBlock = true });
        internal void EnqueueEof() => _reads.Enqueue(new OriginRead { Eof = true });
        internal void EnqueueError(Exception error) => _reads.Enqueue(new OriginRead { Error = error });

        internal void RaiseReadReady() => ReadReadyCallback?.Invoke();
        internal void RaiseWriteReady() => WriteReadyCallback?.Invoke();

        internal void RunNextPosted()
        {
            Assert.IsTrue(_posted.Count > 0, "expected a posted shard turn");
            Action work = _posted[0];
            _posted.RemoveAt(0);
            InTurn = true;
            try
            {
                work();
            }
            finally
            {
                InTurn = false;
            }
        }

        public bool TryPost(Action work)
        {
            _posted.Add(work);
            return true;
        }

        public bool TryReadNonBlocking(Span<byte> destination, out int count, out bool wouldBlock, out bool eof,
            out Exception? error)
        {
            count = 0;
            wouldBlock = false;
            eof = false;
            error = null;
            if (_reads.Count == 0)
            {
                wouldBlock = true;
                return true;
            }

            OriginRead next = _reads.Dequeue();
            if (next.Error != null)
            {
                error = next.Error;
                return true;
            }

            if (next.WouldBlock)
            {
                wouldBlock = true;
                return true;
            }

            if (next.Eof)
            {
                eof = true;
                return true;
            }

            count = Math.Min(next.Data!.Length, destination.Length);
            next.Data.AsSpan(0, count).CopyTo(destination);
            return true;
        }

        public bool TryWriteNonBlocking(ReadOnlySpan<byte> buffer, out int count, out bool wouldBlock,
            out Exception? error)
        {
            count = 0;
            wouldBlock = false;
            error = null;
            WriteTurnCount++;
            if (_blockFirstWrite)
            {
                _blockFirstWrite = false;
                wouldBlock = true;
                return true;
            }

            count = Math.Min(buffer.Length, MaxPerWrite);
            for (int i = 0; i < count; i++)
                Written.Add(buffer[i]);
            return true;
        }

        public void SetReadReadyCallback(Action? callback) => ReadReadyCallback = callback;

        public void SetWriteReadyCallback(Action? callback) => WriteReadyCallback = callback;

        private sealed class OriginRead
        {
            internal byte[]? Data { get; init; }
            internal bool WouldBlock { get; init; }
            internal bool Eof { get; init; }
            internal Exception? Error { get; init; }
        }
    }

    private sealed class TrapWriteStream : Stream
    {
        private int _writeCalls;
        internal int WriteCalls => Volatile.Read(ref _writeCalls);
        internal TaskCompletionSource WriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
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
        public override void Write(byte[] buffer, int offset, int count)
        {
            Interlocked.Increment(ref _writeCalls);
            WriteStarted.TrySetResult();
        }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _writeCalls);
            WriteStarted.TrySetResult();
            return default;
        }
    }

    private sealed class ThrowingStream : Stream
    {
        internal int ReadCalls { get; private set; }
        internal int WriteCalls { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new InvalidOperationException("raw read");
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new InvalidOperationException("raw write");
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadCalls++;
            throw new InvalidOperationException("raw read must not run off the shard turn");
        }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            WriteCalls++;
            throw new InvalidOperationException("raw write must not run off the shard turn");
        }
    }
}
