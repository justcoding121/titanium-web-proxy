using System;
using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Options;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public class Http2FramedRelayCommit5Tests
{
    [TestMethod]
    public async Task ReadFramedPayload_ReservesNineByteHeader_AcrossPartialReads()
    {
        var payload = new byte[] { 10, 20, 30, 40, 50 };
        var stream = new OneByteStream(payload);
        var intake = new Http2FrameIntake(stream, capacity: 8);
        var framed = new byte[Http2FrameIntake.FrameHeaderPrefix + payload.Length];
        framed[0] = 0xFF;

        Assert.IsTrue(await intake.ReadFramedPayloadAsync(framed, payload.Length, CancellationToken.None));
        Assert.AreEqual(0xFF, framed[0], "leading header bytes are left for the caller");
        CollectionAssert.AreEqual(payload, framed.AsSpan(Http2FrameIntake.FrameHeaderPrefix, payload.Length).ToArray());
        Assert.IsTrue(stream.Reads > 1, "payload crossed the intake buffer");
    }

    [TestMethod]
    public async Task ReadFramedPayload_TwoFrames_OneSocketFill()
    {
        var bytes = new byte[] { 1, 2, 3, 4, 5, 6 };
        var intake = new Http2FrameIntake(new MemoryStream(bytes), capacity: 64);
        var first = ArrayPool<byte>.Shared.Rent(9 + 2);
        var second = ArrayPool<byte>.Shared.Rent(9 + 4);
        try
        {
            Assert.IsTrue(await intake.ReadFramedPayloadAsync(first, 2, CancellationToken.None));
            Assert.IsTrue(await intake.ReadFramedPayloadAsync(second, 4, CancellationToken.None));
            Assert.AreEqual(1, first[9]);
            Assert.AreEqual(2, first[10]);
            CollectionAssert.AreEqual(new byte[] { 3, 4, 5, 6 }, second.AsSpan(9, 4).ToArray());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(first);
            ArrayPool<byte>.Shared.Return(second);
        }
    }

    [TestMethod]
    public async Task ReadFramedPayload_Eof_ReturnsFalse()
    {
        var intake = new Http2FrameIntake(new MemoryStream(new byte[] { 1, 2 }), capacity: 16);
        var dest = new byte[9 + 4];
        Assert.IsFalse(await intake.ReadFramedPayloadAsync(dest, 4, CancellationToken.None));
        Assert.IsTrue(await intake.ReadFramedPayloadAsync(dest, 0, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(async () =>
            await intake.ReadFramedPayloadAsync(dest, -1, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () =>
            await intake.ReadFramedPayloadAsync(new byte[8], 1, CancellationToken.None));
    }

    [TestMethod]
    public void Unpad_NormalAndIllegal()
    {
        var framed = new byte[9 + 6];
        framed[9] = 2;
        framed[10] = (byte)'a';
        framed[11] = (byte)'b';
        framed[12] = 0;
        framed[13] = 0;

        Assert.IsTrue(Http2DataFrame.TryUnpad(framed, 9, 6, out var forward, out var frameSizeError));
        Assert.IsFalse(frameSizeError);
        Assert.AreEqual(3, forward);
        Assert.AreEqual((byte)'a', framed[9]);
        Assert.AreEqual((byte)'b', framed[10]);

        Http2DataFrame.WriteHeader(framed, forward, endStream: true, streamId: 7);
        Assert.AreEqual(0, framed[0]);
        Assert.AreEqual(0, framed[1]);
        Assert.AreEqual(3, framed[2]);
        Assert.AreEqual((byte)Http2FrameType.Data, framed[3]);
        Assert.AreEqual((byte)Http2FrameFlag.EndStream, framed[4]);
        Assert.AreEqual(7, framed[8]);

        Assert.IsFalse(Http2DataFrame.TryUnpad(framed, 9, 0, out _, out frameSizeError));
        Assert.IsTrue(frameSizeError);

        var tooMuch = new byte[9 + 2];
        tooMuch[9] = 2;
        Assert.IsFalse(Http2DataFrame.TryUnpad(tooMuch, 9, 2, out _, out frameSizeError));
        Assert.IsFalse(frameSizeError);
    }

    [TestMethod]
    public async Task SingleFrameDrain_WritesTheRentedBufferWithoutACoalesceCopy()
    {
        await using var capture = new CaptureStream();
        await using var writer = new Http2FrameWriter(capture);
        var rented = ArrayPool<byte>.Shared.Rent(9 + 4);
        var token = new byte[] { 9, 8, 7, 6 };
        token.CopyTo(rented.AsSpan(9));
        Http2DataFrame.WriteHeader(rented, 4, endStream: false, streamId: 1);
        writer.EnqueueRented(rented, 13);

        var written = await capture.WaitAsync();
        Assert.AreSame(rented, written.Array);
        Assert.AreEqual(13, written.Count);
        Assert.AreEqual(4, written.Array![2]);
        CollectionAssert.AreEqual(token, written.Array.AsSpan(9, 4).ToArray());
    }

    [TestMethod]
    public async Task PartialWindow_DefersTheTailAtTheFramedOffset()
    {
        var flow = new Http2FlowController();
        // Initial window below the partial-frame floor so a short reserve is actually returned.
        flow.OnInitialWindowSizeChanged(1024);
        flow.RegisterStream(1);
        const int payload = 4000;
        var reserved = flow.TryReservePartial(1, payload);
        Assert.AreEqual(1024, reserved);

        var framed = ArrayPool<byte>.Shared.Rent(9 + payload);
        for (var i = 0; i < payload; i++)
            framed[9 + i] = (byte)(i & 0xff);
        framed[9 + reserved] = 0x5A;
        var deferred = new Http2DeferredOutboundData();
        Assert.IsTrue(deferred.TryEnqueue(1, framed, 9 + reserved, payload - reserved, endStream: true));

        flow.OnWindowUpdate(1, payload);
        flow.OnWindowUpdate(0, payload);
        await using var sink = new CaptureStream();
        await using var writer = new Http2FrameWriter(sink);
        Assert.IsTrue(deferred.TryDrain(flow, writer));
        var written = await sink.WaitAsync().WaitAsync(TimeSpan.FromSeconds(2));
        var tail = payload - reserved;
        Assert.AreEqual((byte)(tail >> 16), written.Array![0]);
        Assert.AreEqual((byte)(tail >> 8), written.Array[1]);
        Assert.AreEqual((byte)tail, written.Array[2]);
        Assert.AreEqual((byte)Http2FrameFlag.EndStream, written.Array[4]);
        Assert.AreEqual(0x5A, written.Array[9]);
    }

    [TestMethod]
    public void Observe_ValidatesStream1AndEvery64th_EnforceValidatesAll()
    {
        Assert.IsTrue(Http2RelayValidationSampling.ConnectionUsesCompressedRelay(
            true, httpInterceptionEnabled: false, PolicyMode.Observe));
        Assert.IsTrue(Http2RelayValidationSampling.ConnectionUsesCompressedRelay(
            true, httpInterceptionEnabled: false, PolicyMode.Disabled));
        Assert.IsFalse(Http2RelayValidationSampling.ConnectionUsesCompressedRelay(
            true, httpInterceptionEnabled: false, PolicyMode.Enforce));
        Assert.IsFalse(Http2RelayValidationSampling.ConnectionUsesCompressedRelay(
            true, httpInterceptionEnabled: true, PolicyMode.Observe));

        Assert.IsTrue(Http2RelayValidationSampling.StreamRequiresValidation(PolicyMode.Observe, 1, 64));
        Assert.IsFalse(Http2RelayValidationSampling.StreamRequiresValidation(PolicyMode.Observe, 3, 64));
        Assert.IsFalse(Http2RelayValidationSampling.StreamRequiresValidation(PolicyMode.Observe, 125, 64));
        // 64th client stream id is 127 (ordinal 64).
        Assert.IsTrue(Http2RelayValidationSampling.StreamRequiresValidation(PolicyMode.Observe, 127, 64));
        Assert.IsFalse(Http2RelayValidationSampling.StreamRequiresValidation(PolicyMode.Observe, 129, 64));

        Assert.IsTrue(Http2RelayValidationSampling.StreamUsesCompressedRelay(
            true, PolicyMode.Observe, 3, 64));
        Assert.IsFalse(Http2RelayValidationSampling.StreamUsesCompressedRelay(
            true, PolicyMode.Observe, 1, 64));
        Assert.IsFalse(Http2RelayValidationSampling.StreamUsesCompressedRelay(
            true, PolicyMode.Enforce, 3, 64));
        Assert.IsTrue(Http2RelayValidationSampling.StreamRequiresValidation(PolicyMode.Enforce, 9, 64));
        Assert.IsFalse(Http2RelayValidationSampling.StreamRequiresValidation(PolicyMode.Disabled, 1, 64));
    }

    [TestMethod]
    public void TrailerVerbatim_RequiresCompressedResponseAndUntouchedTrailers()
    {
        Assert.IsTrue(Http2TrailerRelay.ShouldRelayVerbatim(
            isClient: false, endStream: true, forceStaticHpack: true, trailingMutationCount: 0,
            responseDataCompressedRelay: true, downstreamTableSize: 0, upstreamTableSize: 0));
        Assert.IsFalse(Http2TrailerRelay.ShouldRelayVerbatim(
            isClient: false, endStream: true, forceStaticHpack: true, trailingMutationCount: 1,
            responseDataCompressedRelay: true, downstreamTableSize: 0, upstreamTableSize: 0));
        Assert.IsFalse(Http2TrailerRelay.ShouldRelayVerbatim(
            isClient: true, endStream: true, forceStaticHpack: true, trailingMutationCount: 0,
            responseDataCompressedRelay: true, downstreamTableSize: 0, upstreamTableSize: 0));
        Assert.IsFalse(Http2TrailerRelay.ShouldRelayVerbatim(
            isClient: false, endStream: false, forceStaticHpack: true, trailingMutationCount: 0,
            responseDataCompressedRelay: true, downstreamTableSize: 0, upstreamTableSize: 0));
        Assert.IsFalse(Http2TrailerRelay.ShouldRelayVerbatim(
            isClient: false, endStream: true, forceStaticHpack: false, trailingMutationCount: 0,
            responseDataCompressedRelay: true, downstreamTableSize: 4096, upstreamTableSize: 8192),
            "differing HPACK dynamic-table sizes desync the downstream decoder: never relay verbatim");
        Assert.IsTrue(Http2TrailerRelay.ShouldRelayVerbatim(
            isClient: false, endStream: true, forceStaticHpack: false, trailingMutationCount: 0,
            responseDataCompressedRelay: true, downstreamTableSize: 8192, upstreamTableSize: 8192),
            "identical dynamic-table capacities keep the downstream decoder in step");
    }

    [TestMethod]
    public void ExtraCoalesceYield_IsOnlyForSmallDataAndHeaders()
    {
        var data = new byte[32];
        data[3] = (byte)Http2FrameType.Data;
        Assert.AreEqual(1, Http2FrameWriter.ExtraCoalesceYields(new ArraySegment<byte>(data, 0, 32)));
        data[3] = (byte)Http2FrameType.Headers;
        Assert.AreEqual(1, Http2FrameWriter.ExtraCoalesceYields(new ArraySegment<byte>(data, 0, 32)));
        data[3] = (byte)Http2FrameType.WindowUpdate;
        Assert.AreEqual(0, Http2FrameWriter.ExtraCoalesceYields(new ArraySegment<byte>(data, 0, 32)));
        var large = new byte[9000];
        large[3] = (byte)Http2FrameType.Data;
        Assert.AreEqual(0, Http2FrameWriter.ExtraCoalesceYields(new ArraySegment<byte>(large, 0, large.Length)));
    }

    [TestMethod]
    public async Task TruncatedUnchangedHeaders_ReleasesTheBufferAndLeaves()
    {
        var bytes = new byte[18];
        bytes[3] = (byte)Http2FrameType.Settings;
        bytes[11] = 4;
        bytes[12] = (byte)Http2FrameType.Headers;
        bytes[13] = (byte)Http2FrameFlag.EndHeaders;
        bytes[17] = 1;
        using var input = new MemoryStream(bytes, writable: false);
        using var output = new MemoryStream();
        using var cts = new CancellationTokenSource();
        var state = new Http2ConnectionState(1, cts);
        await Http2Helper.CopyHttp2FrameAsync(
            input,
            output,
            state,
            static () => throw new InvalidOperationException("no session"),
            static (_, _) => Task.CompletedTask,
            static _ => Task.CompletedTask,
            null,
            true,
            CancellationToken.None,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(output.Length >= 9);
    }

    [TestMethod]
    public async Task Dispose_ReturnsAFrameStillQueuedBehindABlockedWrite()
    {
        await using var hold = new HoldWriteStream();
        var writer = new Http2FrameWriter(hold);
        var first = ArrayPool<byte>.Shared.Rent(16);
        var second = ArrayPool<byte>.Shared.Rent(16);
        writer.EnqueueRented(first, 16, flushImmediately: true);
        var until = DateTime.UtcNow.AddSeconds(2);
        while (writer.PendingFrameCount != 0 && DateTime.UtcNow < until)
            await Task.Delay(10);
        writer.EnqueueRented(second, 16, flushImmediately: true);
        await writer.DisposeAsync();
        Assert.AreEqual(0, writer.PendingFrameCount, "the queued frame is returned when the writer is disposed");
    }

    [TestMethod]
    public async Task PreCoalescedHeaders_FlushWithoutWaitingForASibling()
    {
        await using var capture = new CaptureStream();
        await using var writer = new Http2FrameWriter(capture);
        var rented = ArrayPool<byte>.Shared.Rent(32);
        rented[3] = (byte)Http2FrameType.Headers;
        writer.EnqueueRented(rented, 32, flushImmediately: true);
        var written = await capture.WaitAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.AreEqual(32, written.Count);
        Assert.AreEqual((byte)Http2FrameType.Headers, written.Array![written.Offset + 3]);
    }

    [TestMethod]
    public void UnchangedHeaderFrame_AcceptsOnlyASingleCompleteHeadersFrame()
    {
        var flags = Http2FrameFlag.EndHeaders | Http2FrameFlag.EndStream;
        Assert.IsTrue(Http2UnchangedHeaderFrame.IsEligible(Http2FrameType.Headers, flags, 4, 16384, false, false));
        Assert.IsFalse(Http2UnchangedHeaderFrame.IsEligible(Http2FrameType.Data, flags, 4, 16384, false, false));
        Assert.IsFalse(Http2UnchangedHeaderFrame.IsEligible(
            Http2FrameType.Headers, flags | Http2FrameFlag.Padded, 4, 16384, false, false));
        Assert.IsFalse(Http2UnchangedHeaderFrame.IsEligible(
            Http2FrameType.Headers, flags | Http2FrameFlag.Priority, 4, 16384, false, false));
        Assert.IsFalse(Http2UnchangedHeaderFrame.IsEligible(Http2FrameType.Headers, Http2FrameFlag.EndStream, 4, 16384, false, false));
        Assert.IsFalse(Http2UnchangedHeaderFrame.IsEligible(Http2FrameType.Headers, flags, 4, 16384, true, false));
        Assert.IsFalse(Http2UnchangedHeaderFrame.IsEligible(Http2FrameType.Headers, flags, 4, 16384, false, true));
        Assert.IsFalse(Http2UnchangedHeaderFrame.IsEligible(Http2FrameType.Headers, flags, 16385, 16384, false, false));
        Assert.IsTrue(Http2UnchangedHeaderFrame.IsEligible(Http2FrameType.Headers, flags, 16384, 0, false, false));
    }

    [TestMethod]
    public async Task ReadFramedPayload_KeepsTheHeaderSlotForTheStamp()
    {
        var payload = new byte[] { 0x82, 0x87 };
        var intake = new Http2FrameIntake(new MemoryStream(payload), capacity: 32);
        var dest = new byte[Http2FrameIntake.FrameHeaderPrefix + payload.Length];
        Assert.IsTrue(await intake.ReadFramedPayloadAsync(dest, payload.Length, CancellationToken.None));
        Assert.AreEqual(0, dest[0]);
        Assert.AreEqual(0x82, dest[9]);
        Assert.AreEqual(0x87, dest[10]);

        Http2UnchangedHeaderFrame.Stamp(dest, payload.Length, Http2FrameFlag.EndHeaders | Http2FrameFlag.EndStream, 7);
        Assert.AreEqual(2, (dest[0] << 16) | (dest[1] << 8) | dest[2]);
        Assert.AreEqual((byte)Http2FrameType.Headers, dest[3]);
        Assert.AreEqual((byte)(Http2FrameFlag.EndHeaders | Http2FrameFlag.EndStream), dest[4]);
        Assert.AreEqual(7, dest[8]);
        Assert.AreEqual(0x82, dest[9]);
    }

    [TestMethod]
    public async Task TryEnqueueUnchangedHeaderFrame_WritesTheStampedBuffer()
    {
        await using var capture = new CaptureStream();
        await using var writer = new Http2FrameWriter(capture);
        using var cts = new CancellationTokenSource();
        var state = new Http2ConnectionState(1, cts);
        state.ClientFrameWriter = writer;
        var framed = ArrayPool<byte>.Shared.Rent(11);
        framed[9] = 0x82;
        framed[10] = 0x87;
        using var gate = new SemaphoreSlim(1, 1);
        Assert.IsTrue(Http2Helper.TryEnqueueUnchangedHeaderFrame(
            state, false, 1, framed, 2, Http2FrameFlag.EndHeaders | Http2FrameFlag.EndStream, gate, Stream.Null));
        var written = await capture.WaitAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.AreEqual(11, written.Count);
        Assert.AreEqual((byte)Http2FrameType.Headers, written.Array![written.Offset + 3]);
        Assert.AreEqual(0x82, written.Array[written.Offset + 9]);
        Assert.AreEqual(0x87, written.Array[written.Offset + 10]);
    }

    private sealed class HoldWriteStream : Stream
    {
        private readonly TaskCompletionSource hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            new(hold.Task.WaitAsync(cancellationToken));
    }

    private sealed class OneByteStream : Stream
    {
        private readonly byte[] data;
        private int offset;
        public int Reads { get; private set; }
        public OneByteStream(byte[] data) => this.data = data;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => offset; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Reads++;
            if (offset >= data.Length || buffer.Length == 0)
                return new ValueTask<int>(0);
            buffer.Span[0] = data[offset++];
            return new ValueTask<int>(1);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class CaptureStream : Stream, IAsyncDisposable
    {
        private readonly TaskCompletionSource<ArraySegment<byte>> done =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<ArraySegment<byte>> WaitAsync() => done.Task;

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
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) =>
            done.TrySetResult(new ArraySegment<byte>(buffer, offset, count));

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (MemoryMarshalArray(buffer, out var segment))
                done.TrySetResult(segment);
            else
                done.TrySetResult(new ArraySegment<byte>(buffer.ToArray()));
            return default;
        }

        private static bool MemoryMarshalArray(ReadOnlyMemory<byte> buffer, out ArraySegment<byte> segment)
        {
            if (System.Runtime.InteropServices.MemoryMarshal.TryGetArray(buffer, out segment))
                return true;
            segment = default;
            return false;
        }

        public override ValueTask DisposeAsync()
        {
            done.TrySetCanceled();
            return default;
        }
    }
}
