using System;
using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http2;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public class Http2DeferredOutboundDataTests
{
    [TestMethod]
    public void TryReservePartial_WhenShortOneByte_ReservesAvailableOnly()
    {
        var flow = new Http2FlowController();
        flow.RegisterStream(1);
        // Leave exactly 16383 bytes on the stream window (RFC default 65535 - 3*16384).
        Assert.AreEqual(3 * 16384, flow.TryReservePartial(1, 3 * 16384));

        var reserved = flow.TryReservePartial(1, 16384);
        Assert.AreEqual(16383, reserved);
        Assert.AreEqual(0, flow.TryReservePartial(1, 1));
    }

    [TestMethod]
    public void TryReservePartial_RespectsConnectionWindow()
    {
        var flow = new Http2FlowController();
        flow.RegisterStream(1);
        flow.RegisterStream(2);
        flow.OnWindowUpdate(1, 1_000_000); // stream 1 has room; connection is still 65535

        Assert.AreEqual(Http2FlowController.InitialConnectionWindow,
            flow.TryReservePartial(1, Http2FlowController.InitialConnectionWindow));
        Assert.AreEqual(0, flow.TryReservePartial(2, 1));
    }

    [TestMethod]
    public async Task DeferredQueue_PartialEndStream_ThenSecondStream_ThenWindowUpdate()
    {
        var flow = new Http2FlowController();
        flow.RegisterStream(1);
        flow.RegisterStream(3);
        flow.OnWindowUpdate(0, 1_000_000); // connection has room; only stream windows constrain
        // Exhaust stream 1 to 16383 remaining.
        Assert.AreEqual(3 * 16384, flow.TryReservePartial(1, 3 * 16384));

        await using var ms = new MemoryStream();
        await using var writer = new Http2FrameWriter(ms);

        var deferred = new Http2DeferredOutboundData();
        var endStreamSeen = 0;

        // Stream 1: 16384-byte END_STREAM frame with only 16383 credit → partial + defer 1 byte.
        var reserved = flow.TryReservePartial(1, 16384);
        Assert.AreEqual(16383, reserved);

        var body = ArrayPool<byte>.Shared.Rent(16384);
        body.AsSpan(0, 16384).Fill(0xAB);
        // Immediate partial write
        {
            var wireLen = 9 + reserved;
            var rented = ArrayPool<byte>.Shared.Rent(wireLen);
            new Http2FrameHeader
            {
                Length = reserved,
                Type = Http2FrameType.Data,
                Flags = 0,
                StreamId = 1
            }.CopyToBuffer(rented);
            body.AsSpan(0, reserved).CopyTo(rented.AsSpan(9));
            writer.EnqueueRented(rented, wireLen);
        }

        Assert.IsTrue(deferred.TryEnqueue(1, body, reserved, 16384 - reserved, endStream: true));

        // Stream 3 still has a full window — must progress before stream 1's WINDOW_UPDATE.
        var s3 = ArrayPool<byte>.Shared.Rent(100);
        s3.AsSpan(0, 100).Fill(0xCD);
        Assert.AreEqual(100, flow.TryReservePartial(3, 100));
        {
            var wireLen = 109;
            var rented = ArrayPool<byte>.Shared.Rent(wireLen);
            new Http2FrameHeader
            {
                Length = 100,
                Type = Http2FrameType.Data,
                Flags = Http2FrameFlag.EndStream,
                StreamId = 3
            }.CopyToBuffer(rented);
            s3.AsSpan(0, 100).CopyTo(rented.AsSpan(9));
            writer.EnqueueRented(rented, wireLen);
            ArrayPool<byte>.Shared.Return(s3);
        }

        // Drain cannot finish stream 1 yet (no credit).
        Assert.IsFalse(deferred.TryDrain(flow, writer, _ => Interlocked.Increment(ref endStreamSeen)));
        Assert.AreEqual(0, endStreamSeen);
        Assert.AreEqual(1, deferred.PendingCount(1));

        // Grant the missing byte on stream + connection.
        flow.OnWindowUpdate(0, 1);
        flow.OnWindowUpdate(1, 1);
        Assert.IsTrue(deferred.TryDrain(flow, writer, id =>
        {
            Assert.AreEqual(1, id);
            Interlocked.Increment(ref endStreamSeen);
        }));
        Assert.AreEqual(1, endStreamSeen);
        Assert.AreEqual(0, deferred.PendingCount(1));

        // Writer drain is async — give it a moment then inspect bytes.
        await writer.DisposeAsync();
        var bytes = ms.ToArray();
        Assert.IsTrue(bytes.Length >= 9 + 16383 + 9 + 100 + 9 + 1);

        // First DATA: stream 1, len 16383, no END_STREAM
        Assert.AreEqual(16383, (bytes[0] << 16) | (bytes[1] << 8) | bytes[2]);
        Assert.AreEqual((byte)Http2FrameType.Data, bytes[3]);
        Assert.AreEqual(0, bytes[4] & (byte)Http2FrameFlag.EndStream);
        Assert.AreEqual(1, ReadStreamId(bytes, 5));

        // Find the final 1-byte END_STREAM for stream 1
        var foundFinal = false;
        for (var i = 0; i + 9 <= bytes.Length; )
        {
            var len = (bytes[i] << 16) | (bytes[i + 1] << 8) | bytes[i + 2];
            var type = (Http2FrameType)bytes[i + 3];
            var flags = (Http2FrameFlag)bytes[i + 4];
            var sid = ReadStreamId(bytes, i + 5);
            if (type == Http2FrameType.Data && sid == 1 && len == 1
                && (flags & Http2FrameFlag.EndStream) != 0)
            {
                foundFinal = true;
                break;
            }

            i += 9 + len;
        }

        Assert.IsTrue(foundFinal, "Expected final 1-byte END_STREAM DATA on stream 1 after WINDOW_UPDATE.");
    }

    [TestMethod]
    public async Task DeferredQueue_WholePayloadDrain_StampsHeaderIntoTheReservedHeadroom()
    {
        var flow = new Http2FlowController();
        flow.RegisterStream(1);
        // Exhaust the connection window so the frame has to park first.
        flow.RegisterStream(3);
        flow.OnWindowUpdate(3, 1_000_000);
        Assert.AreEqual(Http2FlowController.InitialConnectionWindow,
            flow.TryReservePartial(3, Http2FlowController.InitialConnectionWindow));

        await using var ms = new MemoryStream();
        await using var writer = new Http2FrameWriter(ms);
        var deferred = new Http2DeferredOutboundData();

        // The intake buffer reserves Http2FrameIntake.FrameHeaderPrefix bytes in front of the payload,
        // which is exactly what the in-place drain path stamps over instead of copying.
        const int prefix = Http2FrameIntake.FrameHeaderPrefix;
        var rented = ArrayPool<byte>.Shared.Rent(prefix + 64);
        rented.AsSpan(prefix, 64).Fill(0x5A);
        Assert.IsTrue(deferred.TryEnqueue(1, rented, prefix, 64, endStream: true));

        Assert.IsFalse(deferred.TryDrain(flow, writer));

        flow.OnWindowUpdate(0, 64);
        Assert.IsTrue(deferred.TryDrain(flow, writer));

        await writer.DisposeAsync();
        var bytes = ms.ToArray();
        Assert.AreEqual(9 + 64, bytes.Length);
        Assert.AreEqual(64, (bytes[0] << 16) | (bytes[1] << 8) | bytes[2]);
        Assert.AreEqual((byte)Http2FrameType.Data, bytes[3]);
        Assert.AreEqual((byte)Http2FrameFlag.EndStream, bytes[4] & (byte)Http2FrameFlag.EndStream);
        Assert.AreEqual(1, ReadStreamId(bytes, 5));
        for (var i = 0; i < 64; i++)
            Assert.AreEqual(0x5A, bytes[9 + i]);
    }

    [TestMethod]
    public async Task DeferredQueue_PartialThenRemainder_DrainsTheRemainderWithItsOwnHeader()
    {
        var flow = new Http2FlowController();
        flow.RegisterStream(1);
        flow.RegisterStream(3);
        flow.OnWindowUpdate(3, 1_000_000);
        Assert.AreEqual(Http2FlowController.InitialConnectionWindow,
            flow.TryReservePartial(3, Http2FlowController.InitialConnectionWindow));

        await using var ms = new MemoryStream();
        await using var writer = new Http2FrameWriter(ms);
        var deferred = new Http2DeferredOutboundData();

        const int prefix = Http2FrameIntake.FrameHeaderPrefix;
        var rented = ArrayPool<byte>.Shared.Rent(prefix + 16384);
        rented.AsSpan(prefix, 16384).Fill(0x77);
        Assert.IsTrue(deferred.TryEnqueue(1, rented, prefix, 16384, endStream: true));

        // Half the frame fits, so the drain splits it and parks the remainder at the queue front.
        flow.OnWindowUpdate(0, 8192);
        Assert.IsTrue(deferred.TryDrain(flow, writer));
        Assert.AreEqual(1, deferred.PendingCount(1));

        flow.OnWindowUpdate(0, 16384);
        Assert.IsTrue(deferred.TryDrain(flow, writer));
        Assert.AreEqual(0, deferred.PendingCount(1));

        await writer.DisposeAsync();
        var bytes = ms.ToArray();
        var totalPayload = 0;
        var sawEndStream = false;
        for (var i = 0; i + 9 <= bytes.Length;)
        {
            var len = (bytes[i] << 16) | (bytes[i + 1] << 8) | bytes[i + 2];
            totalPayload += len;
            if ((bytes[i + 4] & (byte)Http2FrameFlag.EndStream) != 0)
                sawEndStream = true;
            i += 9 + len;
        }

        // 8192 forwarded before the remainder parked, then the remaining 8192 with END_STREAM.
        Assert.AreEqual(16384, totalPayload);
        Assert.IsTrue(sawEndStream);
    }

    [TestMethod]
    public void TryEnqueue_HardCap_Rejects()
    {
        var deferred = new Http2DeferredOutboundData(
            Http2DeferredOutboundData.HardMaxDeferredBytesPerStream,
            Http2DeferredOutboundData.HardMaxDeferredBytesPerStream * 2);
        const int frame = 16 * 1024;
        var fit = Http2DeferredOutboundData.HardMaxDeferredBytesPerStream / frame;
        for (var i = 0; i < fit; i++)
        {
            var buf = ArrayPool<byte>.Shared.Rent(frame);
            Assert.IsTrue(deferred.TryEnqueue(7, buf, 0, frame, endStream: false), $"frame {i} should fit");
        }

        var overflow = ArrayPool<byte>.Shared.Rent(frame);
        Assert.IsFalse(deferred.TryEnqueue(7, overflow, 0, frame, endStream: false));
        ArrayPool<byte>.Shared.Return(overflow);
        deferred.CancelStream(7);
    }

    [TestMethod]
    public async Task DeferredQueue_PartialDrain_DoesNotReorderLaterFramesOnSameStream()
    {
        var flow = new Http2FlowController();
        flow.RegisterStream(1);
        flow.RegisterStream(2);
        // Exhaust only the connection window via stream 2; leave stream 1's window full.
        flow.OnWindowUpdate(2, 1_000_000);
        Assert.AreEqual(Http2FlowController.InitialConnectionWindow,
            flow.TryReservePartial(2, Http2FlowController.InitialConnectionWindow));

        await using var ms = new MemoryStream();
        await using var writer = new Http2FrameWriter(ms);
        var deferred = new Http2DeferredOutboundData();

        var f1 = ArrayPool<byte>.Shared.Rent(8192);
        f1.AsSpan(0, 8192).Fill(0x11);
        var f2 = ArrayPool<byte>.Shared.Rent(8192);
        f2.AsSpan(0, 8192).Fill(0x22);
        Assert.IsTrue(deferred.TryEnqueue(1, f1, 0, 8192, endStream: false));
        Assert.IsTrue(deferred.TryEnqueue(1, f2, 0, 8192, endStream: true));

        // Enough credit for 5000 bytes of the first frame only (above the tiny-frame floor).
        flow.OnWindowUpdate(0, 5000);
        Assert.IsTrue(deferred.TryDrain(flow, writer));
        Assert.AreEqual(2, deferred.PendingCount(1)); // remainder of f1 + full f2

        // Finish f1 (3192) then all of f2 (8192).
        flow.OnWindowUpdate(0, 3192 + 8192);
        Assert.IsTrue(deferred.TryDrain(flow, writer));
        Assert.AreEqual(0, deferred.PendingCount(1));

        await writer.DisposeAsync();
        var bytes = ms.ToArray();

        // Expect DATA frames: len=5000 (0x11...), len=3192 (0x11...), len=8192 (0x22... + END_STREAM)
        Assert.AreEqual(9 + 5000 + 9 + 3192 + 9 + 8192, bytes.Length);
        Assert.AreEqual(5000, (bytes[0] << 16) | (bytes[1] << 8) | bytes[2]);
        Assert.AreEqual(0x11, bytes[9]);
        Assert.AreEqual(3192, (bytes[5009] << 16) | (bytes[5010] << 8) | bytes[5011]);
        Assert.AreEqual(0x11, bytes[5018]);
        Assert.AreEqual(8192, (bytes[8210] << 16) | (bytes[8211] << 8) | bytes[8212]);
        Assert.AreEqual((byte)Http2FrameType.Data, bytes[8213]);
        Assert.AreEqual((byte)Http2FrameFlag.EndStream, bytes[8214] & (byte)Http2FrameFlag.EndStream);
        Assert.AreEqual(0x22, bytes[8219]);
    }

    [TestMethod]
    public async Task DeferredQueue_EmptyEndStream_DrainsWithoutWindowCredit()
    {
        var flow = new Http2FlowController();
        flow.RegisterStream(1);
        Assert.AreEqual(Http2FlowController.InitialConnectionWindow,
            flow.TryReservePartial(1, Http2FlowController.InitialConnectionWindow));

        await using var ms = new MemoryStream();
        await using var writer = new Http2FrameWriter(ms);
        var deferred = new Http2DeferredOutboundData();

        var endBuf = ArrayPool<byte>.Shared.Rent(1);
        Assert.IsTrue(deferred.TryEnqueue(1, endBuf, 0, 0, endStream: true));

        // Empty END_STREAM needs no credit.
        Assert.IsTrue(deferred.TryDrain(flow, writer));
        Assert.AreEqual(0, deferred.PendingCount(1));

        await writer.DisposeAsync();
        var bytes = ms.ToArray();
        Assert.AreEqual(9, bytes.Length);
        Assert.AreEqual(0, (bytes[0] << 16) | (bytes[1] << 8) | bytes[2]);
        Assert.AreEqual((byte)Http2FrameFlag.EndStream, bytes[4] & (byte)Http2FrameFlag.EndStream);
    }

    [TestMethod]
    public async Task DeferredQueue_EndStream_StaysInFlightUntilCancel_AndHalfCloseRunsBeforeFinalize()
    {
        var flow = new Http2FlowController();
        flow.RegisterStream(1);
        flow.OnWindowUpdate(0, 1_000_000);
        flow.OnWindowUpdate(1, 1_000_000);

        await using var ms = new MemoryStream();
        await using var writer = new Http2FrameWriter(ms);
        var deferred = new Http2DeferredOutboundData();

        var body = ArrayPool<byte>.Shared.Rent(4);
        Assert.IsTrue(deferred.TryEnqueue(1, body, 0, 4, endStream: true));

        var queued = 0;
        var sent = 0;
        var inFlightDuringHalfClose = false;
        Assert.IsTrue(deferred.TryDrain(flow, writer,
            onEndStreamSent: _ =>
            {
                Assert.AreEqual(1, queued);
                sent++;
            },
            onEndStreamQueued: id =>
            {
                Assert.AreEqual(0, sent);
                queued++;
                inFlightDuringHalfClose = deferred.HasOutboundInFlight(id);
                Assert.AreEqual(0, deferred.PendingCount(id));
            }));

        Assert.AreEqual(1, queued);
        Assert.AreEqual(1, sent);
        Assert.IsTrue(inFlightDuringHalfClose);
        Assert.AreEqual(0, deferred.PendingCount(1));
        Assert.IsTrue(deferred.HasOutboundInFlight(1),
            "END_STREAM handed to the writer must stay visible until CancelStream.");

        deferred.CancelStream(1);
        Assert.IsFalse(deferred.HasOutboundInFlight(1));
        await writer.DisposeAsync();
    }

    [TestMethod]
    public void UnknownStreamHelpers_CancelIsIdempotent()
    {
        var deferred = new Http2DeferredOutboundData();
        Assert.AreEqual(0, deferred.PendingCount(99));
        Assert.IsFalse(deferred.HasOutboundInFlight(99));
        deferred.CancelStream(5);
        deferred.CancelStream(5);

        var buf = ArrayPool<byte>.Shared.Rent(16);
        Assert.IsTrue(deferred.TryEnqueue(3, buf, 0, 16, endStream: false));
        Assert.AreEqual(1, deferred.PendingCount(3));
        deferred.CancelStream(3);
        Assert.AreEqual(0, deferred.PendingCount(3));
    }

    [TestMethod]
    public async Task TryDrain_EmptyQueue_AndEmptyDataWithoutEndStream()
    {
        var flow = new Http2FlowController();
        flow.RegisterStream(1);
        flow.OnWindowUpdate(0, 1_000_000);
        flow.OnWindowUpdate(1, 1_000_000);

        await using var ms = new MemoryStream();
        await using var writer = new Http2FrameWriter(ms);
        var deferred = new Http2DeferredOutboundData();
        Assert.IsFalse(deferred.TryDrain(flow, writer));

        var empty = ArrayPool<byte>.Shared.Rent(1);
        Assert.IsTrue(deferred.TryEnqueue(1, empty, 0, 0, endStream: false));
        Assert.IsTrue(deferred.HasOutboundInFlight(1));
        Assert.IsTrue(deferred.TryDrain(flow, writer));
        Assert.AreEqual(0, deferred.PendingCount(1));

        await writer.DisposeAsync();
        var bytes = ms.ToArray();
        Assert.AreEqual(9, bytes.Length);
        Assert.AreEqual(0, (bytes[0] << 16) | (bytes[1] << 8) | bytes[2]);
        Assert.AreEqual(0, bytes[4] & (byte)Http2FrameFlag.EndStream);
    }

    [TestMethod]
    public async Task TryDrain_RoundRobinSkipsBlockedStream_AndCancelResetsIndex()
    {
        var flow = new Http2FlowController();
        flow.RegisterStream(1);
        flow.RegisterStream(3);
        flow.OnWindowUpdate(0, 1_000_000);
        // Exhaust stream 1; leave stream 3 with credit (initial stream window == connection window).
        Assert.AreEqual(Http2FlowController.InitialConnectionWindow,
            flow.TryReservePartial(1, Http2FlowController.InitialConnectionWindow));

        await using var ms = new MemoryStream();
        await using var writer = new Http2FrameWriter(ms);
        var deferred = new Http2DeferredOutboundData();

        var s1 = ArrayPool<byte>.Shared.Rent(4);
        var s3 = ArrayPool<byte>.Shared.Rent(4);
        s1.AsSpan(0, 4).Fill(0x11);
        s3.AsSpan(0, 4).Fill(0x33);
        Assert.IsTrue(deferred.TryEnqueue(1, s1, 0, 4, endStream: false));
        Assert.IsTrue(deferred.TryEnqueue(3, s3, 0, 4, endStream: false));

        Assert.IsTrue(deferred.TryDrain(flow, writer));
        Assert.AreEqual(0, deferred.PendingCount(3));
        Assert.AreEqual(1, deferred.PendingCount(1));

        deferred.CancelStream(1);
        Assert.AreEqual(0, deferred.PendingCount(1));
        await writer.DisposeAsync();
        var bytes = ms.ToArray();
        Assert.IsTrue(bytes.Length >= 13);
        Assert.AreEqual(3, ReadStreamId(bytes, 5));
    }

    [TestMethod]
    public void TryEnqueue_TinyFrames_CoalesceUnderTheByteBudget()
    {
        var deferred = new Http2DeferredOutboundData();
        for (var i = 0; i < 300; i++)
        {
            var buf = ArrayPool<byte>.Shared.Rent(1);
            buf[0] = 0x7;
            Assert.IsTrue(deferred.TryEnqueue(1, buf, 0, 1, endStream: false));
        }

        Assert.AreEqual(1, deferred.PendingCount(1));
        deferred.CancelStream(1);
    }

    [TestMethod]
    public async Task WithholdAndDrain_FullReserve_NoCreditCallback()
    {
        var flow = new Http2FlowController();
        flow.RegisterStream(1);
        flow.OnWindowUpdate(0, 1_000_000);
        flow.OnWindowUpdate(1, 1_000_000);
        await using var ms = new MemoryStream();
        await using var writer = new Http2FrameWriter(ms);
        var deferred = new Http2DeferredOutboundData();
        var calls = 0;
        var buf = ArrayPool<byte>.Shared.Rent(32);
        Assert.IsTrue(deferred.TryEnqueue(1, buf, 0, 32, endStream: false));
        Assert.IsTrue(deferred.TryDrain(flow, writer, onBytesForwarded: (_, _) => calls++));
        Assert.AreEqual(0, calls);
        await writer.DisposeAsync();
    }

    [TestMethod]
    public async Task WithholdAndDrain_PartialReserve_GrantsOnlyWrittenPrefix()
    {
        var flow = new Http2FlowController();
        flow.RegisterStream(1);
        flow.OnWindowUpdate(0, 1_000_000);
        Assert.AreEqual(65535, flow.TryReservePartial(1, 65535));
        await using var ms = new MemoryStream();
        await using var writer = new Http2FrameWriter(ms);
        var deferred = new Http2DeferredOutboundData();
        var granted = 0;
        var body = ArrayPool<byte>.Shared.Rent(8192);
        deferred.WithholdStreamCredit(1, 8192);
        Assert.IsTrue(deferred.TryEnqueue(1, body, 0, 8192, endStream: false));
        Assert.IsFalse(deferred.TryDrain(flow, writer, onBytesForwarded: (_, n) => granted += n));
        Assert.AreEqual(0, granted);

        flow.OnWindowUpdate(1, 5000);
        Assert.IsTrue(deferred.TryDrain(flow, writer, onBytesForwarded: (_, n) => granted += n));
        Assert.AreEqual(5000, granted);
        Assert.AreEqual(1, deferred.PendingCount(1));

        flow.OnWindowUpdate(1, 3192);
        Assert.IsTrue(deferred.TryDrain(flow, writer, onBytesForwarded: (_, n) => granted += n));
        Assert.AreEqual(8192, granted);
        Assert.AreEqual(0, deferred.PendingCount(1));
        await writer.DisposeAsync();
    }

    [TestMethod]
    public async Task WithholdAndDrain_EndStream_DropsRemainingCredit()
    {
        var flow = new Http2FlowController();
        flow.RegisterStream(1);
        flow.OnWindowUpdate(0, 1_000_000);
        flow.OnWindowUpdate(1, 1_000_000);
        await using var ms = new MemoryStream();
        await using var writer = new Http2FrameWriter(ms);
        var deferred = new Http2DeferredOutboundData();
        var calls = 0;
        deferred.WithholdStreamCredit(1, 50);
        var empty = ArrayPool<byte>.Shared.Rent(1);
        Assert.IsTrue(deferred.TryEnqueue(1, empty, 0, 0, endStream: true));
        Assert.IsTrue(deferred.TryDrain(flow, writer, onBytesForwarded: (_, _) => calls++));
        Assert.AreEqual(0, calls);
        await writer.DisposeAsync();
    }

    [TestMethod]
    public async Task CancelStream_DropsWithheldCredit_NoCreditCallback()
    {
        var flow = new Http2FlowController();
        flow.RegisterStream(1);
        flow.OnWindowUpdate(0, 1_000_000);
        flow.OnWindowUpdate(1, 1_000_000);
        await using var ms = new MemoryStream();
        await using var writer = new Http2FrameWriter(ms);
        var deferred = new Http2DeferredOutboundData();
        var calls = 0;
        deferred.WithholdStreamCredit(1, 20);
        var buf = ArrayPool<byte>.Shared.Rent(20);
        Assert.IsTrue(deferred.TryEnqueue(1, buf, 0, 20, endStream: false));
        deferred.CancelStream(1);
        Assert.IsFalse(deferred.TryDrain(flow, writer, onBytesForwarded: (_, _) => calls++));
        Assert.AreEqual(0, calls);
        await writer.DisposeAsync();
    }

    [TestMethod]
    public async Task WithholdAndDrain_Coalesced_SumsCredit()
    {
        var flow = new Http2FlowController();
        flow.RegisterStream(1);
        flow.OnWindowUpdate(0, 1_000_000);
        flow.OnWindowUpdate(1, 1_000_000);
        await using var ms = new MemoryStream();
        await using var writer = new Http2FrameWriter(ms);
        var deferred = new Http2DeferredOutboundData();
        var granted = 0;
        deferred.WithholdStreamCredit(1, 100);
        deferred.WithholdStreamCredit(1, 100);
        var first = ArrayPool<byte>.Shared.Rent(100);
        var second = ArrayPool<byte>.Shared.Rent(100);
        Assert.IsTrue(deferred.TryEnqueue(1, first, 0, 100, endStream: false));
        Assert.IsTrue(deferred.TryEnqueue(1, second, 0, 100, endStream: false));
        Assert.AreEqual(1, deferred.PendingCount(1));
        Assert.IsTrue(deferred.TryDrain(flow, writer, onBytesForwarded: (_, n) => granted += n));
        Assert.AreEqual(200, granted);
        await writer.DisposeAsync();
    }

    [TestMethod]
    public async Task WithholdStreamCredit_NonPositive_IsNoOp()
    {
        var deferred = new Http2DeferredOutboundData();
        deferred.WithholdStreamCredit(1, 0);
        deferred.WithholdStreamCredit(1, -5);
        // No frames queued; a drain with credit withheld only would still be empty.
        var flow = new Http2FlowController();
        flow.RegisterStream(1);
        await using var ms = new MemoryStream();
        await using var writer = new Http2FrameWriter(ms);
        Assert.IsFalse(deferred.TryDrain(flow, writer));
        await writer.DisposeAsync();
    }

    [TestMethod]
    public async Task WithholdAndDrain_EmptyNonEndFrame_ReleasesLeftoverCredit()
    {
        // Hook output can shrink: inbound credit was withheld, then an empty non-END_STREAM
        // slice drains and must return the leftover so the sender is not stuck.
        var flow = new Http2FlowController();
        flow.RegisterStream(1);
        flow.OnWindowUpdate(0, 1_000_000);
        flow.OnWindowUpdate(1, 1_000_000);
        await using var ms = new MemoryStream();
        await using var writer = new Http2FrameWriter(ms);
        var deferred = new Http2DeferredOutboundData();
        var granted = 0;
        deferred.WithholdStreamCredit(1, 40);
        var empty = ArrayPool<byte>.Shared.Rent(1);
        Assert.IsTrue(deferred.TryEnqueue(1, empty, 0, 0, endStream: false));
        Assert.IsTrue(deferred.TryDrain(flow, writer, onBytesForwarded: (_, n) => granted += n));
        Assert.AreEqual(40, granted);
        await writer.DisposeAsync();
    }

    [TestMethod]
    public async Task WithholdAndDrain_PartialThenEmptyRemainder_ReleasesLeftover()
    {
        var flow = new Http2FlowController();
        flow.RegisterStream(1);
        flow.OnWindowUpdate(0, 1_000_000);
        Assert.AreEqual(65535, flow.TryReservePartial(1, 65535));
        await using var ms = new MemoryStream();
        await using var writer = new Http2FrameWriter(ms);
        var deferred = new Http2DeferredOutboundData();
        var granted = 0;
        // Withhold more than will be written (hook shrunk the body).
        deferred.WithholdStreamCredit(1, 10_000);
        var body = ArrayPool<byte>.Shared.Rent(5000);
        Assert.IsTrue(deferred.TryEnqueue(1, body, 0, 5000, endStream: false));
        flow.OnWindowUpdate(1, 5000);
        // Full forward of the parked body also ReleaseRemainingCredit's leftover withheld bytes.
        Assert.IsTrue(deferred.TryDrain(flow, writer, onBytesForwarded: (_, n) => granted += n));
        Assert.AreEqual(10_000, granted);
        Assert.AreEqual(0, deferred.PendingCount(1));
        await writer.DisposeAsync();
    }

    [TestMethod]
    public void TryWithholdStreamCredit_EmptyQueue_ReturnsFalse()
    {
        var deferred = new Http2DeferredOutboundData();
        Assert.IsFalse(deferred.TryWithholdStreamCredit(1, 100));
        Assert.IsTrue(deferred.TryWithholdStreamCredit(1, 0), "Non-positive bytes succeed without queueing.");
    }

    [TestMethod]
    public async Task TryWithholdStreamCredit_Pending_ReturnsTrueAndStoresRoute()
    {
        await using var ms = new MemoryStream();
        await using var writer = new Http2FrameWriter(ms);
        await using var creditMs = new MemoryStream();
        await using var creditWriter = new Http2FrameWriter(creditMs);
        var deferred = new Http2DeferredOutboundData();
        var buf = ArrayPool<byte>.Shared.Rent(32);
        Assert.IsTrue(deferred.TryEnqueue(1, buf, 0, 32, endStream: false));
        Assert.IsTrue(deferred.TryWithholdStreamCredit(1, 32, creditWriter, creditStreamId: 7, guardClientStreamId: 1));
        Assert.IsTrue(deferred.TryGetCreditRoute(1, out var routed, out var creditId, out var guardId));
        Assert.AreSame(creditWriter, routed);
        Assert.AreEqual(7, creditId);
        Assert.AreEqual(1, guardId);
        await writer.DisposeAsync();
        await creditWriter.DisposeAsync();
    }

    [TestMethod]
    public async Task TryWithholdStreamCredit_AfterConcurrentDrain_ReturnsFalse()
    {
        var flow = new Http2FlowController();
        flow.RegisterStream(1);
        flow.OnWindowUpdate(0, 1_000_000);
        flow.OnWindowUpdate(1, 1_000_000);
        await using var ms = new MemoryStream();
        await using var writer = new Http2FrameWriter(ms);
        var deferred = new Http2DeferredOutboundData();
        var buf = ArrayPool<byte>.Shared.Rent(40);
        Assert.IsTrue(deferred.TryEnqueue(1, buf, 0, 40, endStream: false));
        Assert.IsTrue(deferred.TryDrain(flow, writer));
        Assert.AreEqual(0, deferred.PendingCount(1));
        Assert.IsFalse(deferred.TryWithholdStreamCredit(1, 40),
            "A drain that emptied the queue must force the caller to grant credit immediately.");
        await writer.DisposeAsync();
    }

    [TestMethod]
    public async Task TryGetCreditRoute_SurvivesDrain_AndClearsOnCancel()
    {
        var flow = new Http2FlowController();
        flow.RegisterStream(1);
        flow.OnWindowUpdate(0, 1_000_000);
        Assert.AreEqual(65535, flow.TryReservePartial(1, 65535));
        await using var ms = new MemoryStream();
        await using var writer = new Http2FrameWriter(ms);
        await using var creditMs = new MemoryStream();
        await using var creditWriter = new Http2FrameWriter(creditMs);
        var deferred = new Http2DeferredOutboundData();
        var body = ArrayPool<byte>.Shared.Rent(8192);
        Assert.IsTrue(deferred.TryEnqueue(1, body, 0, 8192, endStream: false));
        Assert.IsTrue(deferred.TryWithholdStreamCredit(1, 8192, creditWriter, 9, 1));

        Http2FrameWriter? seenWriter = null;
        var seenCredit = 0;
        var seenGuard = 0;
        var granted = 0;
        flow.OnWindowUpdate(1, 5000);
        Assert.IsTrue(deferred.TryDrain(flow, writer, onBytesForwarded: (sid, n) =>
        {
            Assert.IsTrue(deferred.TryGetCreditRoute(sid, out seenWriter!, out seenCredit, out seenGuard));
            granted += n;
        }));
        Assert.AreEqual(5000, granted);
        Assert.AreSame(creditWriter, seenWriter);
        Assert.AreEqual(9, seenCredit);
        Assert.AreEqual(1, seenGuard);

        deferred.CancelStream(1);
        Assert.IsFalse(deferred.TryGetCreditRoute(1, out _, out _, out _));
        await writer.DisposeAsync();
        await creditWriter.DisposeAsync();
    }

    [TestMethod]
    public async Task TryEnqueueRoutedCredit_UsesStickyRoute_AndSkipsDeadStream()
    {
        await using var ms = new MemoryStream();
        await using var creditMs = new MemoryStream();
        await using var creditWriter = new Http2FrameWriter(creditMs);
        var deferred = new Http2DeferredOutboundData();
        var buf = ArrayPool<byte>.Shared.Rent(16);
        Assert.IsTrue(deferred.TryEnqueue(1, buf, 0, 16, endStream: false));
        Assert.IsTrue(deferred.TryWithholdStreamCredit(1, 16, creditWriter, creditStreamId: 9, guardClientStreamId: 1));

        var enqueued = 0;
        Assert.IsTrue(deferred.TryEnqueueRoutedCredit(1, 16, _ => true,
            (_, _, n) => enqueued += n));
        Assert.AreEqual(16, enqueued);

        Assert.IsTrue(deferred.TryEnqueueRoutedCredit(1, 8, _ => false,
            (_, _, _) => throw new InvalidOperationException("dead stream must not enqueue")));
        Assert.IsFalse(deferred.TryEnqueueRoutedCredit(2, 8, _ => true,
            (_, _, _) => throw new InvalidOperationException("missing route must fall through")));
        await creditWriter.DisposeAsync();
    }

    [TestMethod]
    public async Task TryGetCreditRoute_ClearsOnEndStreamDrain()
    {
        var flow = new Http2FlowController();
        flow.RegisterStream(1);
        flow.OnWindowUpdate(0, 1_000_000);
        flow.OnWindowUpdate(1, 1_000_000);
        await using var ms = new MemoryStream();
        await using var writer = new Http2FrameWriter(ms);
        await using var creditMs = new MemoryStream();
        await using var creditWriter = new Http2FrameWriter(creditMs);
        var deferred = new Http2DeferredOutboundData();
        var body = ArrayPool<byte>.Shared.Rent(16);
        Assert.IsTrue(deferred.TryEnqueue(1, body, 0, 16, endStream: true));
        Assert.IsTrue(deferred.TryWithholdStreamCredit(1, 16, creditWriter, 3, 1));
        Assert.IsTrue(deferred.TryDrain(flow, writer));
        Assert.IsFalse(deferred.TryGetCreditRoute(1, out _, out _, out _),
            "END_STREAM must drop the sticky route with the withheld credit.");
        await writer.DisposeAsync();
        await creditWriter.DisposeAsync();
    }

    [TestMethod]
    public void ConnectionBudget_RejectsExcessAcrossStreams_AndReleasesOnCancel()
    {
        var deferred = new Http2DeferredOutboundData(1024, 2000);
        var a = ArrayPool<byte>.Shared.Rent(1000);
        var b = ArrayPool<byte>.Shared.Rent(1000);
        var c = ArrayPool<byte>.Shared.Rent(1);

        Assert.IsTrue(deferred.TryEnqueue(1, a, 0, 1000, endStream: false));
        Assert.IsTrue(deferred.TryEnqueue(3, b, 0, 1000, endStream: false));
        Assert.AreEqual(1000, deferred.QueuedBytes(1));
        Assert.AreEqual(2000, deferred.TotalQueuedBytes);

        Assert.IsFalse(deferred.TryEnqueue(5, c, 0, 1, endStream: false),
            "Connection-wide deferred budget must reject bytes past 2000.");
        ArrayPool<byte>.Shared.Return(c);

        deferred.CancelStream(1);
        Assert.AreEqual(0, deferred.QueuedBytes(1));
        Assert.AreEqual(1000, deferred.TotalQueuedBytes);

        var d = ArrayPool<byte>.Shared.Rent(1);
        Assert.IsTrue(deferred.TryEnqueue(5, d, 0, 1, endStream: false));
        Assert.AreEqual(1001, deferred.TotalQueuedBytes);
        deferred.CancelStream(3);
        deferred.CancelStream(5);
        Assert.AreEqual(0, deferred.TotalQueuedBytes);
    }

    [TestMethod]
    public async Task QueuedBytes_TracksEnqueueSplitDrainAndEndStream()
    {
        var flow = new Http2FlowController();
        flow.RegisterStream(1);
        // Leave exactly 8192 bytes of stream credit (>= PartialDataFrameFloor).
        Assert.AreEqual(65535 - 8192, flow.TryReservePartial(1, 65535 - 8192));

        var deferred = new Http2DeferredOutboundData();
        var body = ArrayPool<byte>.Shared.Rent(16384);
        Assert.IsTrue(deferred.TryEnqueue(1, body, 0, 16384, endStream: false));
        Assert.AreEqual(16384, deferred.QueuedBytes(1));
        Assert.AreEqual(16384, deferred.TotalQueuedBytes);

        await using var ms = new MemoryStream();
        await using var writer = new Http2FrameWriter(ms);
        Assert.IsTrue(deferred.TryDrain(flow, writer));
        Assert.AreEqual(8192, deferred.QueuedBytes(1), "Split drain must subtract only the forwarded bytes.");
        Assert.AreEqual(8192, deferred.TotalQueuedBytes);

        flow.OnWindowUpdate(0, 16384);
        flow.OnWindowUpdate(1, 16384);
        var end = Array.Empty<byte>();
        Assert.IsTrue(deferred.TryEnqueue(1, end, 0, 0, endStream: true));
        Assert.IsTrue(deferred.TryDrain(flow, writer));
        Assert.AreEqual(0, deferred.QueuedBytes(1));
        Assert.AreEqual(0, deferred.TotalQueuedBytes);
        Assert.AreEqual(0, deferred.PendingCount(1));
        await writer.DisposeAsync();
    }

    [TestMethod]
    public async Task EndStreamOrdering_IsPreservedBehindDeferredData()
    {
        var flow = new Http2FlowController();
        flow.RegisterStream(1);
        flow.OnWindowUpdate(0, 1_000_000);
        flow.OnWindowUpdate(1, 1_000_000);

        var deferred = new Http2DeferredOutboundData();
        var body = ArrayPool<byte>.Shared.Rent(16);
        body.AsSpan(0, 10).Fill(0x5A);
        Assert.IsTrue(deferred.TryEnqueue(1, body, 0, 10, endStream: false));
        Assert.IsTrue(deferred.TryEnqueue(1, Array.Empty<byte>(), 0, 0, endStream: true));

        await using var ms = new MemoryStream();
        await using var writer = new Http2FrameWriter(ms);
        Assert.IsTrue(deferred.TryDrain(flow, writer));
        await writer.DisposeAsync();

        var wire = ms.ToArray();
        Assert.AreEqual(9 + 10 + 9, wire.Length);
        Assert.AreEqual(10, (wire[0] << 16) | (wire[1] << 8) | wire[2]);
        Assert.AreEqual(0, wire[4] & (byte)Http2FrameFlag.EndStream);
        Assert.AreEqual(0, (wire[19] << 16) | (wire[20] << 8) | wire[21]);
        Assert.AreEqual((byte)Http2FrameType.Data, wire[22]);
        Assert.AreNotEqual(0, wire[23] & (byte)Http2FrameFlag.EndStream,
            "END_STREAM must follow the parked DATA frame.");
    }

    [TestMethod]
    public void ParkedResponseBytesStayWithinOriginWindow_AndExcessIsRejected()
    {
        var window = Http2Helper.OriginResponseStreamWindowSize;
        var deferred = new Http2DeferredOutboundData(window);
        var frame = 16 * 1024;
        for (var i = 0; i < window / frame; i++)
        {
            var buf = ArrayPool<byte>.Shared.Rent(frame);
            Assert.IsTrue(deferred.TryEnqueue(1, buf, 0, frame, endStream: false));
        }

        Assert.AreEqual(window, deferred.QueuedBytes(1));
        var overflow = ArrayPool<byte>.Shared.Rent(frame);
        Assert.IsFalse(deferred.TryEnqueue(1, overflow, 0, frame, endStream: false));
        ArrayPool<byte>.Shared.Return(overflow);
        deferred.CancelStream(1);
        Assert.AreEqual(0, deferred.TotalQueuedBytes);
    }

    private static int ReadStreamId(byte[] buf, int offset) =>
        ((buf[offset] & 0x7f) << 24) | (buf[offset + 1] << 16) | (buf[offset + 2] << 8) | buf[offset + 3];
}
