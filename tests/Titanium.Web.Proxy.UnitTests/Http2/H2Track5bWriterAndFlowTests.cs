using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
///     Covers the Phase 5F Track 5B frame-writer, flow-control, and gRPC trailer changes: the bulk
///     direct-write bypass, the unary coalesce window, the reusable credit waiter, and the DATA+trailer
///     coalesce for a small unary message.
/// </summary>
[TestClass]
public class H2Track5bWriterAndFlowTests
{
    private const int CoalesceBudgetBytes = 64 * 1024;

    // ---------- Http2FrameWriter: direct-write bypass and unary coalescing ----------

    /// <summary>
    ///     A queued batch already at half the coalesce budget is one TLS record group on its own. Copying it
    ///     into a third 64 KiB rent to append a 9-byte sibling touches every byte twice and delays the head,
    ///     so the writer writes the big batch alone and leaves the sibling for the next write.
    /// </summary>
    [TestMethod]
    public async Task Drain_LargeHead_IsWrittenDirectlyWithoutCoalescingASmallSibling()
    {
        await using var output = new RecordingStream(holdFirstWrite: true);
        await using var writer = new Http2FrameWriter(output);
        await ParkDrainAsync(output, writer);

        var bigLength = CoalesceBudgetBytes / 2 + 100;
        var big = ArrayPool<byte>.Shared.Rent(bigLength);
        FillDataFrame(big, bigLength, streamId: 1, endStream: false);
        var small = ArrayPool<byte>.Shared.Rent(9);
        FillDataFrame(small, 9, streamId: 1, endStream: true);

        // Both are queued before the drain resumes, so the head sees a sibling behind it.
        writer.EnqueueRented(big, bigLength);
        writer.EnqueueRented(small, 9);
        output.Release();

        await writer.DisposeAsync();

        // primer, the big batch alone, then the small sibling: never one coalesced 64 KiB write.
        CollectionAssert.AreEqual(new[] { PrimerBytes, bigLength, 9 }, output.WriteLengths.ToArray());
        Assert.AreEqual(PrimerBytes + bigLength + 9, output.Length);
    }

    /// <summary>
    ///     Two small frames still share one transport write: this is the unary shape the raised
    ///     <c>SmallUnaryFrameBytes</c> window exists for.
    /// </summary>
    [TestMethod]
    public async Task Drain_SmallFrames_AreCoalescedIntoOneWrite()
    {
        await using var output = new RecordingStream(holdFirstWrite: true);
        await using var writer = new Http2FrameWriter(output);
        await ParkDrainAsync(output, writer);

        var headers = ArrayPool<byte>.Shared.Rent(30);
        FillHeadersFrame(headers, 30, streamId: 1, endStream: false);
        var data = ArrayPool<byte>.Shared.Rent(9 + 512);
        FillDataFrame(data, 9 + 512, streamId: 1, endStream: true);

        writer.EnqueueRented(headers, 30);
        writer.EnqueueRented(data, 9 + 512);
        output.Release();

        await writer.DisposeAsync();

        CollectionAssert.AreEqual(new[] { PrimerBytes, 30 + 9 + 512 }, output.WriteLengths.ToArray(),
            "the HEADERS and the DATA sibling must share one write: [" +
            string.Join(',', output.WriteLengths) + "]");
        Assert.AreEqual(PrimerBytes + 30 + 9 + 512, output.Length);
    }

    /// <summary>
    ///     A batch that carries a write completion owns its rent: the writer must never append a sibling into
    ///     it, because the producer refills that exact slot the moment the completion fires.
    /// </summary>
    [TestMethod]
    public async Task Drain_BatchWithCompletion_IsNeverCoalescedIntoAndIsNotReturned()
    {
        await using var output = new RecordingStream(holdFirstWrite: true);
        await using var writer = new Http2FrameWriter(output);
        await ParkDrainAsync(output, writer);

        var completion = new CountingCompletion();
        var owned = ArrayPool<byte>.Shared.Rent(64);
        FillDataFrame(owned, 64, streamId: 3, endStream: false);
        completion.Buffer = owned;

        writer.EnqueueRentedSlice(owned, 0, 64, completeBatch: true, completion: completion);
        var sibling = ArrayPool<byte>.Shared.Rent(9);
        FillDataFrame(sibling, 9, streamId: 3, endStream: true);
        writer.EnqueueRented(sibling, 9);
        output.Release();

        await writer.DisposeAsync();

        CollectionAssert.AreEqual(new[] { PrimerBytes, 64, 9 }, output.WriteLengths.ToArray());
        Assert.AreEqual(1, completion.Written);
        Assert.AreSame(owned, completion.Buffer,
            "the completion's buffer must survive the write: its producer refills that exact slot");
        ArrayPool<byte>.Shared.Return(owned);
    }

    /// <summary>
    ///     A disarmed writer still fires the completion, so a producer waiting on it never hangs.
    /// </summary>
    [TestMethod]
    public async Task Enqueue_AfterDispose_SignalsTheCompletionInsteadOfHanging()
    {
        await using var output = new RecordingStream();
        var writer = new Http2FrameWriter(output);
        await writer.DisposeAsync();

        var completion = new CountingCompletion();
        var rented = ArrayPool<byte>.Shared.Rent(16);
        writer.EnqueueRentedSlice(rented, 0, 16, completeBatch: true, completion: completion);

        Assert.AreEqual(1, completion.Written);
    }

    /// <summary>
    ///     A coalesced batch whose head carries the flush flag still flushes: a pre-framed response that
    ///     lands behind a sibling must not skip the flush that makes it visible.
    /// </summary>
    [TestMethod]
    public async Task Drain_CoalescedBatchWithFlushFlag_StillFlushes()
    {
        await using var output = new RecordingStream(holdFirstWrite: true);
        await using var writer = new Http2FrameWriter(output);
        await ParkDrainAsync(output, writer);

        var flushed = ArrayPool<byte>.Shared.Rent(24);
        FillDataFrame(flushed, 24, streamId: 5, endStream: false);
        var sibling = ArrayPool<byte>.Shared.Rent(16);
        FillDataFrame(sibling, 16, streamId: 5, endStream: true);

        writer.EnqueueRented(flushed, 24, flushImmediately: true);
        writer.EnqueueRented(sibling, 16);
        output.Release();

        await writer.DisposeAsync();

        CollectionAssert.AreEqual(new[] { PrimerBytes, 24 + 16 }, output.WriteLengths.ToArray(),
            "the flushed head and its sibling share one write");
        Assert.AreEqual(1, output.FlushCount,
            "the head's flush flag must survive the coalesce and flush the combined write exactly once");
    }

    /// <summary>
    ///     The in-place coalesce appends siblings into the head's own rent. The head must still return to the
    ///     pool afterwards: leaking it would drain the shared pool by one slab per coalesced write.
    /// </summary>
    [TestMethod]
    public async Task Drain_InPlaceCoalesce_ReturnsEveryBufferToThePool()
    {
        await using var output = new RecordingStream(holdFirstWrite: true);
        await using var writer = new Http2FrameWriter(output);
        await ParkDrainAsync(output, writer);

        // A 4 KiB rent has slack for the sibling below, so the append happens into the head's own buffer.
        var head = ArrayPool<byte>.Shared.Rent(4096);
        FillDataFrame(head, 64, streamId: 9, endStream: false);
        var sibling = ArrayPool<byte>.Shared.Rent(9);
        FillDataFrame(sibling, 9, streamId: 9, endStream: true);

        writer.EnqueueRented(head, 64, flushImmediately: true);
        writer.EnqueueRented(sibling, 9);
        output.Release();

        await writer.DisposeAsync();

        CollectionAssert.AreEqual(new[] { PrimerBytes, 64 + 9 }, output.WriteLengths.ToArray(),
            "the sibling joined the head's own rent");

        // The primer, the sibling and the head: one return per rent, and none for the head twice.
        Assert.AreEqual(3, writer.RentReturns,
            "every rent this writer took must return exactly once (head included), got " + writer.RentReturns);
    }

    /// <summary>
    ///     A batch with a completion that is still queued when the writer is disposed is signalled exactly
    ///     once — written by the final drain or abandoned with the channel — and its buffer is never
    ///     returned, because the producer still owns the slot and is waiting for the callback.
    /// </summary>
    [TestMethod]
    public async Task Dispose_SignalsAQueuedCompletionBatchExactlyOnce()
    {
        await using var output = new RecordingStream(holdFirstWrite: true);
        var writer = new Http2FrameWriter(output);
        await ParkDrainAsync(output, writer);

        var completion = new CountingCompletion();
        var owned = ArrayPool<byte>.Shared.Rent(32);
        FillDataFrame(owned, 32, streamId: 7, endStream: true);
        completion.Buffer = owned;
        writer.EnqueueRentedSlice(owned, 0, 32, completeBatch: true, completion: completion);

        // Dispose while the primer still holds the drain, then let the drain finish.
        var dispose = writer.DisposeAsync().AsTask();
        output.Release();
        await dispose.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(1, completion.Written,
            "a batch queued across dispose must signal its completion exactly once");
        Assert.AreSame(owned, completion.Buffer, "the producer keeps ownership of the slot");
        ArrayPool<byte>.Shared.Return(owned);
    }

    /// <summary>
    ///     Frames past the unary window take no extra coalesce spin, so a bulk body never waits on a sibling
    ///     that is not coming. DATA and HEADERS at or under the window do take it; control frames never do.
    /// </summary>
    [TestMethod]
    public void ExtraCoalesceYields_StopsAtTheUnaryWindow()    {
        Assert.AreEqual(1, Http2FrameWriter.ExtraCoalesceYields(
            new ArraySegment<byte>(FrameOf(Http2FrameType.Data, Http2FrameWriter.SmallUnaryFrameBytes))));
        Assert.AreEqual(1, Http2FrameWriter.ExtraCoalesceYields(
            new ArraySegment<byte>(FrameOf(Http2FrameType.Headers, Http2FrameWriter.SmallUnaryFrameBytes))));
        Assert.AreEqual(0, Http2FrameWriter.ExtraCoalesceYields(
                new ArraySegment<byte>(FrameOf(Http2FrameType.Data, Http2FrameWriter.SmallUnaryFrameBytes + 1))),
            "a batch past the unary window is bulk: waiting for a sibling only delays the first byte");
        Assert.AreEqual(0, Http2FrameWriter.ExtraCoalesceYields(
                new ArraySegment<byte>(FrameOf(Http2FrameType.WindowUpdate, 13))),
            "control frames never spin for a sibling");
        Assert.AreEqual(8192, Http2FrameWriter.SmallUnaryFrameBytes,
            "a unary message that fits 8 KiB is the common gRPC shape and must coalesce");
    }

    // ---------- Http2FlowController: reusable waiter ----------

    /// <summary>
    ///     Several streams waiting on the same exhausted connection window all wake on one update and each
    ///     takes its own slice: a wake is not a grant, so every waiter re-checks.
    /// </summary>
    [TestMethod]
    public async Task ReserveAsync_ManyWaitersOnConnectionWindow_AllWakeAndComplete()
    {
        var flow = new Http2FlowController();
        // Stream 1 drains the connection window; the waiters below use streams whose own windows stay open.
        int[] waiting = [3, 5, 7, 9];
        flow.RegisterStream(1);
        foreach (var id in waiting)
            flow.RegisterStream(id);

        await flow.ReserveAsync(1, Http2FlowController.InitialConnectionWindow, CancellationToken.None);

        var waiters = new List<Task>();
        foreach (var id in waiting)
            waiters.Add(flow.ReserveAsync(id, 100, CancellationToken.None).AsTask());

        foreach (var waiter in waiters)
            Assert.IsFalse(waiter.IsCompleted, "no waiter can be served before any credit arrives");

        flow.OnWindowUpdate(0, 100 * waiting.Length);

        await Task.WhenAll(waiters).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(0, flow.AvailableSendCredit(3),
            "each waiter took exactly its own 100-byte slice of the single connection update");
    }

    /// <summary>
    ///     Waiter nodes are pooled: a connection that suspends one reservation at a time must not allocate a
    ///     node (or a TaskCompletionSource) per credit wait.
    /// </summary>
    [TestMethod]
    public async Task ReserveAsync_RepeatedWaits_ReuseWaiterNodesWithoutAllocating()
    {
        var flow = new Http2FlowController();
        flow.RegisterStream(1);
        await flow.ReserveAsync(1, Http2FlowController.InitialConnectionWindow, CancellationToken.None);

        for (var i = 0; i < 32; i++)
        {
            var waiter = flow.ReserveAsync(1, 100, CancellationToken.None).AsTask();
            Assert.IsFalse(waiter.IsCompleted);
            // Both windows were drained above, so both need credit before the waiter can be served.
            flow.OnWindowUpdate(1, 100);
            flow.OnWindowUpdate(0, 100);
            await waiter.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.AreEqual(1, flow.WaiterAllocations,
            "every suspended reservation must reuse the pooled node instead of allocating a new one");
    }

    /// <summary>
    ///     A peer that stops sending WINDOW_UPDATE must not park the reservation forever: the wait is
    ///     bounded, and an expired reservation surfaces as a timeout (the caller resets the stream) instead
    ///     of a permanently suspended writer holding a pooled waiter node.
    /// </summary>
    [TestMethod]
    public async Task ReserveAsync_CreditNeverArrives_TimesOutAndReleasesItsWaiter()
    {
        var flow = new Http2FlowController(TimeSpan.FromMilliseconds(60));
        flow.RegisterStream(1);
        await flow.ReserveAsync(1, Http2FlowController.InitialConnectionWindow, CancellationToken.None);

        await Assert.ThrowsExactlyAsync<TimeoutException>(
            async () => await flow.ReserveAsync(1, 100, CancellationToken.None));

        // The abandoned node is not pooled, and a later credit event must still be usable.
        flow.OnWindowUpdate(0, 1000);
        flow.OnWindowUpdate(1, 1000);
        var recovered = flow.ReserveAsync(1, 100, CancellationToken.None);
        Assert.IsTrue(recovered.IsCompletedSuccessfully,
            "credit recovered after the timeout must be usable by the next reservation");
    }

    /// <summary>
    ///     A cancelled waiter is removed from the pending list and never pooled, so a later credit event
    ///     cannot signal a node whose value task was already abandoned.
    /// </summary>
    [TestMethod]
    public async Task ReserveAsync_CancelledWaiter_IsDroppedAndDoesNotDisturbALaterWaiter()
    {
        var flow = new Http2FlowController();
        flow.RegisterStream(1);
        flow.RegisterStream(3);
        await flow.ReserveAsync(1, Http2FlowController.InitialConnectionWindow, CancellationToken.None);

        using var cts = new CancellationTokenSource();
        var cancelled = flow.ReserveAsync(1, 100, cts.Token).AsTask();
        cts.Cancel();
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(async () => await cancelled);

        // A credit event after the cancellation must not throw on the abandoned node.
        flow.OnWindowUpdate(0, 1000);
        Assert.IsTrue(flow.AvailableSendCredit(3) >= 1000 - 100,
            "the granted credit is not consumed by the abandoned waiter");

        var live = flow.ReserveAsync(3, 100, CancellationToken.None);
        Assert.IsTrue(live.IsCompletedSuccessfully,
            "a waiter registered after the cancellation is served from the restored credit");
    }

    /// <summary>
    ///     A waiter whose stream window is the constraint re-registers after a connection-level wake and
    ///     finishes only once the stream window itself is updated.
    /// </summary>
    [TestMethod]
    public async Task ReserveAsync_WokenButStillShort_ReRegisters()
    {
        var flow = new Http2FlowController();
        flow.RegisterStream(1);
        await flow.ReserveAsync(1, Http2FlowController.InitialConnectionWindow, CancellationToken.None);

        var waiter = flow.ReserveAsync(1, 100, CancellationToken.None).AsTask();
        Assert.IsFalse(waiter.IsCompleted);

        flow.OnWindowUpdate(0, 100);
        for (var i = 0; i < 5; i++)
            await Task.Yield();
        Assert.IsFalse(waiter.IsCompleted, "connection credit alone cannot serve a blocked stream window");

        flow.OnWindowUpdate(1, 100);
        await waiter.WaitAsync(TimeSpan.FromSeconds(5));
    }

    /// <summary>
    ///     A stream reset while a reservation is suspended cancels the wait rather than leaking the node.
    /// </summary>
    [TestMethod]
    public async Task ReserveAsync_StreamRemovedWhileWaiting_StillSurfacesCancellation()
    {
        var flow = new Http2FlowController();
        flow.RegisterStream(1);
        await flow.ReserveAsync(1, Http2FlowController.InitialConnectionWindow, CancellationToken.None);

        using var cts = new CancellationTokenSource();
        var waiter = flow.ReserveAsync(1, 100, cts.Token).AsTask();
        flow.RemoveStream(1);
        cts.Cancel();

        await Assert.ThrowsExactlyAsync<TaskCanceledException>(async () => await waiter);
        Assert.AreEqual(0, flow.TrackedStreamCount);
    }

    // ---------- SelectDataPayloadCap ----------

    /// <summary>
    ///     Once the window holds at least three PartialDataFrameFloor frames the cap stays a full frame:
    ///     emitting a short frame there trains the peer onto tiny WINDOW_UPDATE increments.
    /// </summary>
    [TestMethod]
    public void SelectDataPayloadCap_KeepsFullFrameAtThreeFloorsOfCredit()
    {
        var floor = Http2FlowController.PartialDataFrameFloor;
        Assert.AreEqual(16384, Http2FlowController.SelectDataPayloadCap(16384, 1 << 20, 3 * floor));
        Assert.AreEqual(16384, Http2FlowController.SelectDataPayloadCap(16384, 1 << 20, 16383),
            "16,383 bytes of credit also covers a full frame");
        Assert.AreEqual(floor, Http2FlowController.SelectDataPayloadCap(16384, 1 << 20, floor),
            "a single frame's worth of credit still trims the frame rather than parking");
        Assert.AreEqual(3 * floor - 1, Http2FlowController.SelectDataPayloadCap(16384, 1 << 20, 3 * floor - 1),
            "below three floors the frame still shrinks to the credit so progress is made");
    }

    // ---------- gRPC trailer relay and small unary coalescing ----------

    /// <summary>
    ///     Verbatim trailer relay needs every precondition, including HPACK dynamic-table safety: relaying a
    ///     block verbatim across legs with different advertised table sizes desyncs the downstream decoder.
    /// </summary>
    [TestMethod]
    public void ShouldRelayVerbatim_RequiresEveryPrecondition()
    {
        Assert.IsTrue(Http2TrailerRelay.ShouldRelayVerbatim(isClient: false, endStream: true,
                forceStaticHpack: true, trailingMutationCount: 0, responseDataCompressedRelay: true,
                downstreamTableSize: 0, upstreamTableSize: 8192),
            "a pinned static table makes the two legs interchangeable regardless of the advertised sizes");

        Assert.IsTrue(Http2TrailerRelay.ShouldRelayVerbatim(isClient: false, endStream: true,
                forceStaticHpack: false, trailingMutationCount: 0, responseDataCompressedRelay: true,
                downstreamTableSize: 4096, upstreamTableSize: 4096),
            "matching dynamic-table sizes keep the downstream decoder in step");

        Assert.IsFalse(Http2TrailerRelay.ShouldRelayVerbatim(isClient: false, endStream: true,
                forceStaticHpack: false, trailingMutationCount: 0, responseDataCompressedRelay: true,
                downstreamTableSize: 4096, upstreamTableSize: 8192),
            "differing table sizes would desync the HPACK dynamic table: never relay verbatim");

        Assert.IsFalse(Http2TrailerRelay.ShouldRelayVerbatim(isClient: true, endStream: true,
            forceStaticHpack: true, trailingMutationCount: 0, responseDataCompressedRelay: true,
            downstreamTableSize: 0, upstreamTableSize: 0), "request trailers are not relayed verbatim");

        Assert.IsFalse(Http2TrailerRelay.ShouldRelayVerbatim(isClient: false, endStream: false,
            forceStaticHpack: true, trailingMutationCount: 0, responseDataCompressedRelay: true,
            downstreamTableSize: 0, upstreamTableSize: 0), "only the terminal block is trailers");

        Assert.IsFalse(Http2TrailerRelay.ShouldRelayVerbatim(isClient: false, endStream: true,
            forceStaticHpack: true, trailingMutationCount: 1, responseDataCompressedRelay: true,
            downstreamTableSize: 0, upstreamTableSize: 0), "a handler edit must be re-encoded");

        Assert.IsFalse(Http2TrailerRelay.ShouldRelayVerbatim(isClient: false, endStream: true,
                forceStaticHpack: true, trailingMutationCount: 0, responseDataCompressedRelay: false,
                downstreamTableSize: 4096, upstreamTableSize: 4096),
            "the response HEADERS/DATA were decoded, so the wire block no longer matches downstream state");
    }

    /// <summary>
    ///     A unary message whose body fits one frame enqueues the DATA frame and the terminal trailer
    ///     HEADERS together, so no transport-write boundary falls between the body and the call's
    ///     completion. The writer may still batch the pair with the preceding HEADERS; what must not happen
    ///     is a flush separating DATA from the trailer.
    /// </summary>
    [TestMethod]
    public async Task SendBody_SmallBodyWithTrailers_KeepsDataAndTrailerInOneWrite()
    {
        var capture = new RecordingStream();
        var settings = new Http2Settings { MaxFrameSize = 16384 };
        var request = NewBufferedPost("payload");
        request.TrailingHeaders.AddHeader("grpc-status", "0");
        request.TrailingHeaders.AddHeader("grpc-message", "ok");

        var flow = new Http2FlowController();
        flow.RegisterStream(1);
        await using var writer = new Http2FrameWriter(capture);
        using var gate = new SemaphoreSlim(1, 1);
        using var cts = new CancellationTokenSource();
        var state = new Http2ConnectionState(1, cts) { ServerFrameWriter = writer };
        await Http2Helper.SendBody(state, towardServer: true, settings, request,
            new Http2FrameHeader { StreamId = 1 }, new byte[9], 16384, flow, capture,
            CancellationToken.None, gate);
        await writer.DisposeAsync();

        var frames = ParseFrames(capture.ToArray());
        CollectionAssert.AreEqual(new[]
        {
            (byte)Http2FrameType.Headers, (byte)Http2FrameType.Data, (byte)Http2FrameType.Headers
        }, frames.Select(f => f.Type).ToArray());
        Assert.AreEqual(7, frames[1].Length, "the whole body is one DATA frame");
        Assert.AreEqual(0, frames[1].Flags & 0x1, "DATA must not set END_STREAM when trailers follow");
        Assert.AreEqual(0x1, frames[^1].Flags & 0x1, "the trailer block carries END_STREAM");
        Assert.AreEqual(0x4, frames[^1].Flags & 0x4, "the trailer block is a complete header block");

        // The DATA frame and its trailer HEADERS must sit inside one transport write: a write boundary
        // between them is exactly the extra flush this coalesce removes.
        var dataLength = frames[1].Length;
        var sawPairInOneWrite = false;
        foreach (var segment in capture.WriteSegments)
        {
            if (ContainsDataImmediatelyFollowedByHeaders(segment, dataLength))
            {
                sawPairInOneWrite = true;
                break;
            }
        }

        Assert.IsTrue(sawPairInOneWrite,
            "DATA and its trailer HEADERS must share a transport write, got writes of [" +
            string.Join(',', capture.WriteLengths) + "]");
    }

    /// <summary>
    ///     A trailer block large enough to push the framed DATA+trailer pair past the shared pool's 64 KiB
    ///     bucket must stream instead: renting 128 KiB from the large-object heap per unary call would be a
    ///     worse trade than the extra transport write.
    /// </summary>
    [TestMethod]
    public async Task SendBody_HugeTrailerBlock_StreamsDataThenTrailerInsteadOfOneLargeRent()
    {
        var capture = new RecordingStream();
        var settings = new Http2Settings { MaxFrameSize = 16384 };
        var request = NewBufferedPost("payload");
        // One very long trailer value: the HPACK block alone exceeds the small-object bucket headroom.
        request.TrailingHeaders.AddHeader("grpc-message", new string('m', 70_000));

        var flow = new Http2FlowController();
        flow.RegisterStream(1);
        await using var writer = new Http2FrameWriter(capture);
        using var gate = new SemaphoreSlim(1, 1);
        using var cts = new CancellationTokenSource();
        var state = new Http2ConnectionState(1, cts) { ServerFrameWriter = writer };
        await Http2Helper.SendBody(state, towardServer: true, settings, request,
            new Http2FrameHeader { StreamId = 1 }, new byte[9], 16384, flow, capture,
            CancellationToken.None, gate);
        await writer.DisposeAsync();

        var frames = ParseFrames(capture.ToArray());
        Assert.AreEqual((byte)Http2FrameType.Headers, frames[0].Type, "the response HEADERS frame");
        Assert.AreEqual((byte)Http2FrameType.Data, frames[1].Type);
        Assert.AreEqual(7, frames[1].Length, "the body is still one short DATA frame");
        Assert.AreEqual(0, frames[1].Flags & 0x1, "DATA must not set END_STREAM when trailers follow");
        // A 70 KB value needs several frame payloads, so the trailer block is HEADERS + CONTINUATIONs.
        Assert.AreEqual((byte)Http2FrameType.Headers, frames[2].Type, "the trailer HEADERS frame");
        Assert.AreEqual((byte)Http2FrameType.Continuation, frames[3].Type,
            "the oversized trailer block continues across frames");
        Assert.AreEqual(0x1, frames[2].Flags & 0x1,
            "END_STREAM rides the first trailer frame, not a CONTINUATION: [" +
            string.Join(',', frames.Select(f => f.Type)) + "]");
        Assert.AreEqual(0, frames[2].Flags & 0x4, "END_HEADERS is only on the last frame of the block");
        Assert.AreEqual(0x4, frames[^1].Flags & 0x4, "the last trailer frame closes the header block");

        // The pair decision is what bounds the rent. A unary body plus a trailer block past 64 KiB must
        // stream instead of renting a 128 KiB large-object buffer; a short body with a small trailer block
        // still coalesces into one rent. The writer's own coalesce may still put the two frames in one
        // transport write, which is a different (and desirable) outcome.
        var hugePair = Http2FrameWriter.SmallUnaryFrameBytes + 9 + 70_000;
        Assert.IsFalse(Http2Helper.PairFitsSmallObjectPool(hugePair),
            $"a {hugePair}-byte DATA+trailer pair must stream rather than rent past the 64 KiB bucket");
        Assert.IsFalse(Http2Helper.PairFitsSmallObjectPool(65_537),
            "one byte past the bucket is still a large-object rent");
        Assert.IsTrue(Http2Helper.PairFitsSmallObjectPool(65_536),
            "the bucket boundary itself still coalesces");
        Assert.IsTrue(Http2Helper.PairFitsSmallObjectPool(Http2FrameWriter.SmallUnaryFrameBytes + 9 + 128),
            "a short unary body with a small trailer block still coalesces into one rent");
    }

    /// <summary>
    ///     True when <paramref name="segment" /> holds a DATA frame of <paramref name="dataLength" /> payload
    ///     bytes immediately followed by a HEADERS frame: the unary DATA+trailer pair.
    /// </summary>
    private static bool ContainsDataImmediatelyFollowedByHeaders(byte[] segment, int dataLength)
    {
        var offset = 0;
        while (offset + 9 <= segment.Length)
        {
            var length = (segment[offset] << 16) | (segment[offset + 1] << 8) | segment[offset + 2];
            if (offset + 9 + length > segment.Length)
                return false;
            var next = offset + 9 + length;
            if (segment[offset + 3] == (byte)Http2FrameType.Data && length == dataLength
                && next + 9 <= segment.Length && segment[next + 3] == (byte)Http2FrameType.Headers)
                return true;
            offset = next;
        }

        return false;
    }

    /// <summary>
    ///     A body past the unary window takes the streaming shape: DATA is split by the peer frame size and
    ///     the trailer block is a separate enqueue, because a DATA+trailer pair is only worth it when the
    ///     body is a single short frame.
    /// </summary>
    [TestMethod]
    public async Task SendBody_BodyPastUnaryWindow_SendsDataThenTrailersSeparately()
    {
        var capture = new RecordingStream();
        // A 4 KiB frame size forces the streaming shape: an 8 KiB body cannot be one DATA frame.
        var settings = new Http2Settings { MaxFrameSize = 4096 };
        var request = NewBufferedPost(new string('x', Http2FrameWriter.SmallUnaryFrameBytes + 1));
        request.TrailingHeaders.AddHeader("grpc-status", "0");

        var flow = new Http2FlowController();
        flow.RegisterStream(1);
        await using var writer = new Http2FrameWriter(capture);
        using var gate = new SemaphoreSlim(1, 1);
        using var cts = new CancellationTokenSource();
        var state = new Http2ConnectionState(1, cts) { ServerFrameWriter = writer };
        await Http2Helper.SendBody(state, towardServer: true, settings, request,
            new Http2FrameHeader { StreamId = 1 }, new byte[9], 4096, flow, capture,
            CancellationToken.None, gate);
        await writer.DisposeAsync();

        var frames = ParseFrames(capture.ToArray());
        Assert.AreEqual((byte)Http2FrameType.Headers, frames[0].Type);
        Assert.AreEqual((byte)Http2FrameType.Headers, frames[^1].Type, "the trailer block closes the message");
        Assert.AreEqual(0x1, frames[^1].Flags & 0x1, "the trailer block carries END_STREAM");

        var dataFrames = frames.Where(f => f.Type == (byte)Http2FrameType.Data).ToList();
        Assert.AreEqual(3, dataFrames.Count,
            "an 8 KiB body at a 4 KiB frame size is three DATA frames: [" +
            string.Join(',', frames.Select(f => f.Length)) + "]");
        Assert.AreEqual(4096, dataFrames[0].Length);
        Assert.IsFalse(dataFrames.Any(f => (f.Flags & 0x1) != 0),
            "no DATA frame may carry END_STREAM when trailers follow");
        var bodyBytes = 0;
        foreach (var frame in dataFrames)
            bodyBytes += frame.Length;
        Assert.AreEqual(Http2FrameWriter.SmallUnaryFrameBytes + 1, bodyBytes);
    }

    [TestMethod]
    public async Task Submit_ReleasesQueuedFrameAfterInlineWriteFinishes()
    {
        await using var output = new RecordingStream(holdFirstWrite: true);
        await using var writer = new Http2FrameWriter(output);
        var first = new byte[] { 1, 2, 3, 4 };
        var submit = writer.SubmitAsync(first, flush: false, CancellationToken.None).AsTask();
        Assert.IsTrue(await output.WaitForHeldWriteAsync(TimeSpan.FromSeconds(5)),
            "the inline submit never reached the socket");

        var queued = ArrayPool<byte>.Shared.Rent(9);
        FillDataFrame(queued, 9, streamId: 1, endStream: true);
        writer.EnqueueRented(queued, 9);
        output.Release();
        await submit.WaitAsync(TimeSpan.FromSeconds(5));
        await writer.DisposeAsync();

        CollectionAssert.AreEqual(new[] { first.Length, 9 }, output.WriteLengths.ToArray(),
            "a frame queued behind an inline submit must drain in order after it");
        Assert.AreEqual(first.Length + 9, output.Length);
    }

    [TestMethod]
    public async Task Dispose_WhenIdle_CompletesTheDrainWithoutAwaitingTheRead()
    {
        await using var output = new RecordingStream();
        var writer = new Http2FrameWriter(output);
        await writer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await writer.Completion.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [TestMethod]
    public async Task Dispose_CancelsAnInFlightTransportWriteAndCompletes()
    {
        await using var output = new HangingWriteStream();
        var writer = new Http2FrameWriter(output);
        var frame = ArrayPool<byte>.Shared.Rent(9);
        FillDataFrame(frame, 9, streamId: 1, endStream: false);
        writer.EnqueueRented(frame, 9);
        await output.Entered.WaitAsync(TimeSpan.FromSeconds(5));

        await writer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await writer.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.IsTrue(output.WasCanceled, "dispose must cancel the in-flight transport write");
    }

    // ---------- helpers ----------

    /// <summary>Bytes of the primer batch that parks the drain before a test enqueues its real frames.</summary>
    private const int PrimerBytes = 9;

    /// <summary>Queues a primer frame and waits until the drain is parked writing it.</summary>
    private static async Task ParkDrainAsync(RecordingStream output, Http2FrameWriter writer)
    {
        var primer = ArrayPool<byte>.Shared.Rent(PrimerBytes);
        FillDataFrame(primer, PrimerBytes, streamId: 1, endStream: false);
        writer.EnqueueRented(primer, PrimerBytes);
        Assert.IsTrue(await output.WaitForHeldWriteAsync(TimeSpan.FromSeconds(5)),
            "the drain never reached the socket");
    }

    private static Request NewBufferedPost(string body) => new()
    {
        Method = "POST",
        HttpVersion = HttpHeader.Version20,
        IsHttps = true,
        RequestUriString = "https://example.com/grpc",
        Body = Encoding.ASCII.GetBytes(body),
        IsBodyRead = true,
    };

    private static byte[] FrameOf(Http2FrameType type, int totalLength)
    {
        var frame = new byte[totalLength];
        var payload = Math.Max(0, totalLength - 9);
        frame[0] = (byte)((payload >> 16) & 0xff);
        frame[1] = (byte)((payload >> 8) & 0xff);
        frame[2] = (byte)(payload & 0xff);
        frame[3] = (byte)type;
        return frame;
    }

    private static void FillDataFrame(byte[] buffer, int totalLength, int streamId, bool endStream) =>
        Http2FrameHeader.Write(buffer, totalLength - 9, Http2FrameType.Data,
            endStream ? Http2FrameFlag.EndStream : 0, streamId);

    private static void FillHeadersFrame(byte[] buffer, int totalLength, int streamId, bool endStream) =>
        Http2FrameHeader.Write(buffer, totalLength - 9, Http2FrameType.Headers,
            Http2FrameFlag.EndHeaders | (endStream ? Http2FrameFlag.EndStream : 0), streamId);

    private static List<(byte Type, int Length, int Flags)> ParseFrames(byte[] wire)
    {
        var frames = new List<(byte, int, int)>();
        var offset = 0;
        while (offset + 9 <= wire.Length)
        {
            var length = (wire[offset] << 16) | (wire[offset + 1] << 8) | wire[offset + 2];
            if (offset + 9 + length > wire.Length)
                break;
            frames.Add((wire[offset + 3], length, wire[offset + 4]));
            offset += 9 + length;
        }

        return frames;
    }

    private sealed class HangingWriteStream : Stream
    {
        private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => entered.Task;

        public bool WasCanceled { get; private set; }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                WasCanceled = true;
                throw;
            }
        }
    }

    private sealed class CountingCompletion : Http2FrameWriter.IBatchWriteCompletion
    {
        public int Written { get; private set; }

        public byte[]? Buffer { get; set; }

        public void OnBatchWritten() => Written++;
    }

    /// <summary>
    ///     Records each write separately. With <c>holdFirstWrite</c> the very first write parks until
    ///     <see cref="Release" />, so a test can fill the channel before the drain resumes.
    /// </summary>
    private sealed class RecordingStream : Stream
    {
        private readonly MemoryStream written = new();
        private readonly List<byte[]> segments = new();
        private readonly TaskCompletionSource entered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int holdFirst;

        public RecordingStream(bool holdFirstWrite = false) => holdFirst = holdFirstWrite ? 1 : 0;

        /// <summary>Waits until the held first write is in flight.</summary>
        public async Task<bool> WaitForHeldWriteAsync(TimeSpan timeout) =>
            await Task.WhenAny(entered.Task, Task.Delay(timeout)).ConfigureAwait(false) == entered.Task;

        public void Release() => release.TrySetResult();

        /// <summary>Number of flush calls the drain made.</summary>
        public int FlushCount { get; private set; }

        /// <summary>Total bytes written across every transport write.</summary>
        public int TotalBytes => (int)written.Length;

        public IReadOnlyList<int> WriteLengths
        {
            get
            {
                lock (segments)
                    return segments.Select(static s => s.Length).ToArray();
            }
        }

        /// <summary>The bytes of each transport write, in order.</summary>
        public IReadOnlyList<byte[]> WriteSegments
        {
            get
            {
                lock (segments)
                    return segments.ToArray();
            }
        }

        public byte[] ToArray()
        {
            lock (segments)
                return written.ToArray();
        }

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

        public override void Write(byte[] buffer, int offset, int count)
        {
            lock (segments)
            {
                segments.Add(buffer.AsSpan(offset, count).ToArray());
                written.Write(buffer, offset, count);
            }
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            var hold = Interlocked.Exchange(ref holdFirst, 0) == 1;
            lock (segments)
            {
                segments.Add(buffer.ToArray());
                written.Write(buffer.Span);
            }

            if (!hold)
                return;

            entered.TrySetResult();
            await release.Task.ConfigureAwait(false);
        }
    }
}
