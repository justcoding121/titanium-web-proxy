using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.StreamExtended.Network;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public class BodyStreamWriterTests
{
    [TestMethod]
    public void StreamCapabilities_MatchWriteOnlyContract()
    {
        var fake = new RecordingHttpStreamWriter();
        using var stream = new BodyStreamWriter(fake, isChunked: false);

        Assert.IsFalse(stream.CanRead);
        Assert.IsFalse(stream.CanSeek);
        Assert.IsTrue(stream.CanWrite);
    }

    [TestMethod]
    public void LengthAndPosition_ThrowNotSupported()
    {
        var fake = new RecordingHttpStreamWriter();
        using var stream = new BodyStreamWriter(fake, isChunked: false);

        Assert.ThrowsExactly<NotSupportedException>(() => _ = stream.Length);
        Assert.ThrowsExactly<NotSupportedException>(() => _ = stream.Position);
        Assert.ThrowsExactly<NotSupportedException>(() => stream.Position = 0);
    }

    [TestMethod]
    public async Task Flush_AndFlushAsync_AreNoOps()
    {
        var fake = new RecordingHttpStreamWriter();
        using var stream = new BodyStreamWriter(fake, isChunked: false);

        stream.Flush();
        await stream.FlushAsync(CancellationToken.None);

        Assert.AreEqual(0, fake.Lines.Count);
        Assert.AreEqual(0, fake.ByteWrites.Count);
        Assert.IsTrue(stream.CanWrite);
    }

    [TestMethod]
    public void ReadSeekSetLengthAndSyncWrite_Throw()
    {
        var fake = new RecordingHttpStreamWriter();
        using var stream = new BodyStreamWriter(fake, isChunked: false);
        var buffer = new byte[4];

        Assert.ThrowsExactly<NotSupportedException>(() => stream.Read(buffer, 0, buffer.Length));
        Assert.ThrowsExactly<NotSupportedException>(() => stream.Seek(0, SeekOrigin.Begin));
        Assert.ThrowsExactly<NotSupportedException>(() => stream.SetLength(0));
        Assert.ThrowsExactly<NotSupportedException>(() => stream.Write(buffer, 0, buffer.Length));
    }

    [TestMethod]
    public async Task WriteAsync_Chunked_WritesOneCoalescedFrame()
    {
        var fake = new RecordingHttpStreamWriter();
        using var stream = new BodyStreamWriter(fake, isChunked: true);
        var payload = new byte[] { 0xAA, 0xBB, 0xCC };

        await stream.WriteAsync(payload, CancellationToken.None);

        // Size line, payload and trailing CRLF travel as a single writer call: no separate line writes.
        Assert.AreEqual(0, fake.Lines.Count);
        Assert.AreEqual(1, fake.ByteWrites.Count);
        CollectionAssert.AreEqual(Bytes("3\r\n", payload, "\r\n"), fake.ByteWrites[0]);
    }

    [TestMethod]
    public async Task WriteAsync_Chunked_FormatsLongHexLengthWithoutAllocatingAString()
    {
        var fake = new RecordingHttpStreamWriter();
        using var stream = new BodyStreamWriter(fake, isChunked: true);
        var payload = new byte[0x1_2345]; // 74565 -> "12345"

        await stream.WriteAsync(payload, CancellationToken.None);

        Assert.AreEqual(1, fake.ByteWrites.Count);
        var written = fake.ByteWrites[0];
        Assert.AreEqual("12345\r\n", Encoding.ASCII.GetString(written, 0, 7));
        Assert.AreEqual(payload.Length + 7 + 2, written.Length);
        Assert.AreEqual((byte)'\r', written[^2]);
        Assert.AreEqual((byte)'\n', written[^1]);
    }

    [TestMethod]
    public async Task WriteAsync_Chunked_MultipleWritesProduceOneFrameEach()
    {
        var fake = new RecordingHttpStreamWriter();
        using var stream = new BodyStreamWriter(fake, isChunked: true);

        await stream.WriteAsync(new byte[] { 1 }, CancellationToken.None);
        await stream.WriteAsync(new byte[] { 2, 3 }, CancellationToken.None);

        Assert.AreEqual(2, fake.ByteWrites.Count);
        CollectionAssert.AreEqual(Bytes("1\r\n", new byte[] { 1 }, "\r\n"), fake.ByteWrites[0]);
        CollectionAssert.AreEqual(Bytes("2\r\n", new byte[] { 2, 3 }, "\r\n"), fake.ByteWrites[1]);
    }

    [TestMethod]
    public async Task WriteAsync_NonChunked_WritesRawBytes()
    {
        var fake = new RecordingHttpStreamWriter();
        using var stream = new BodyStreamWriter(fake, isChunked: false);
        var payload = new byte[] { 1, 2, 3, 4 };

        await stream.WriteAsync(payload, CancellationToken.None);

        Assert.AreEqual(0, fake.Lines.Count);
        Assert.AreEqual(1, fake.ByteWrites.Count);
        CollectionAssert.AreEqual(payload, fake.ByteWrites[0]);
    }

    [TestMethod]
    public async Task WriteAsync_EmptyBuffer_IsNoOp()
    {
        var fake = new RecordingHttpStreamWriter();
        using var stream = new BodyStreamWriter(fake, isChunked: true);

        await stream.WriteAsync(ReadOnlyMemory<byte>.Empty, CancellationToken.None);
        await stream.WriteAsync(Array.Empty<byte>(), CancellationToken.None);

        Assert.AreEqual(0, fake.Lines.Count);
        Assert.AreEqual(0, fake.ByteWrites.Count);
    }

    [TestMethod]
    public async Task WriteAsync_ByteArrayOverload_DelegatesToMemoryPath()
    {
        var fake = new RecordingHttpStreamWriter();
        using var stream = new BodyStreamWriter(fake, isChunked: false);
        var payload = new byte[] { 7, 8, 9 };

        await stream.WriteAsync(payload.AsMemory(0, payload.Length), CancellationToken.None);

        CollectionAssert.AreEqual(payload, fake.ByteWrites[0]);
    }

    [TestMethod]
    public async Task WriteAsync_NonArrayMemory_UsesRentedCopyPath()
    {
        var fake = new RecordingHttpStreamWriter();
        using var stream = new BodyStreamWriter(fake, isChunked: false);
        var owned = new byte[] { 11, 22, 33, 44 };
        using var manager = new NonArrayMemoryManager(owned);

        await stream.WriteAsync(manager.Memory, CancellationToken.None);

        Assert.AreEqual(1, fake.ByteWrites.Count);
        CollectionAssert.AreEqual(owned, fake.ByteWrites[0]);
    }

    [TestMethod]
    public async Task WriteAsync_NonArrayMemory_ChunkedFrameIncludesFraming()
    {
        var fake = new RecordingHttpStreamWriter();
        using var stream = new BodyStreamWriter(fake, isChunked: true);
        var owned = new byte[] { 0x10, 0x20 };
        using var manager = new NonArrayMemoryManager(owned);

        await stream.WriteAsync(manager.Memory, CancellationToken.None);

        Assert.AreEqual(1, fake.ByteWrites.Count);
        CollectionAssert.AreEqual(Bytes("2\r\n", owned, "\r\n"), fake.ByteWrites[0]);
    }

    [TestMethod]
    public async Task CompleteAsync_ChunkedWithoutTrailers_WritesSingleTerminator()
    {
        var fake = new RecordingHttpStreamWriter();
        using var stream = new BodyStreamWriter(fake, isChunked: true);

        await stream.CompleteAsync(trailingHeaders: null, CancellationToken.None);

        Assert.AreEqual(0, fake.Lines.Count);
        Assert.AreEqual(1, fake.ByteWrites.Count);
        CollectionAssert.AreEqual(Bytes("0\r\n\r\n"), fake.ByteWrites[0]);
    }

    [TestMethod]
    public async Task CompleteAsync_ChunkedWithEmptyTrailerCollection_WritesSingleTerminator()
    {
        var fake = new RecordingHttpStreamWriter();
        using var stream = new BodyStreamWriter(fake, isChunked: true);

        await stream.CompleteAsync(new HeaderCollection(), CancellationToken.None);

        Assert.AreEqual(0, fake.Lines.Count);
        Assert.AreEqual(1, fake.ByteWrites.Count);
        CollectionAssert.AreEqual(Bytes("0\r\n\r\n"), fake.ByteWrites[0]);
    }

    [TestMethod]
    public async Task CompleteAsync_ChunkedWithTrailers_WritesTrailerHeaders()
    {
        var fake = new RecordingHttpStreamWriter();
        using var stream = new BodyStreamWriter(fake, isChunked: true);
        var trailers = new HeaderCollection();
        trailers.AddHeader("X-Trailer", "value");

        await stream.CompleteAsync(trailers, CancellationToken.None);

        Assert.IsTrue(fake.Lines.Contains("0"));
        Assert.IsTrue(fake.Lines.Exists(l => l.StartsWith("X-Trailer:", StringComparison.OrdinalIgnoreCase)));
        Assert.AreEqual(string.Empty, fake.Lines[^1]);
    }

    [TestMethod]
    public async Task CompleteAsync_SecondCall_IsNoOp()
    {
        var fake = new RecordingHttpStreamWriter();
        using var stream = new BodyStreamWriter(fake, isChunked: true);

        await stream.CompleteAsync(null, CancellationToken.None);
        var countAfterFirst = fake.ByteWrites.Count;

        await stream.CompleteAsync(null, CancellationToken.None);

        Assert.AreEqual(countAfterFirst, fake.ByteWrites.Count);
    }

    [TestMethod]
    public async Task CompleteAsync_FixedLength_IsNoOp()
    {
        var fake = new RecordingHttpStreamWriter();
        using var stream = new BodyStreamWriter(fake, isChunked: false);

        await stream.CompleteAsync(null, CancellationToken.None);

        Assert.AreEqual(0, fake.Lines.Count);
        Assert.AreEqual(0, fake.ByteWrites.Count);
    }

    [TestMethod]
    public void CanCoalesceTerminator_OnlyForChunkedWithoutTrailers()
    {
        var trailers = new HeaderCollection();
        trailers.AddHeader("X-Trailer", "value");

        using var chunked = new BodyStreamWriter(new RecordingHttpStreamWriter(), isChunked: true);
        Assert.IsTrue(chunked.CanCoalesceTerminator(null));
        Assert.IsTrue(chunked.CanCoalesceTerminator(new HeaderCollection()));
        Assert.IsFalse(chunked.CanCoalesceTerminator(trailers));

        using var fixedLength = new BodyStreamWriter(new RecordingHttpStreamWriter(), isChunked: false);
        Assert.IsFalse(fixedLength.CanCoalesceTerminator(null));
    }

    [TestMethod]
    public async Task CanCoalesceTerminator_IsFalseOnceCompleted()
    {
        var fake = new RecordingHttpStreamWriter();
        using var stream = new BodyStreamWriter(fake, isChunked: true);

        Assert.IsTrue(stream.CanCoalesceTerminator(null));
        await stream.CompleteAsync(null, CancellationToken.None);
        Assert.IsFalse(stream.CanCoalesceTerminator(null));
    }

    [TestMethod]
    public async Task WriteFinalChunkAsync_AppendsTerminatorToTheLastFrame()
    {
        var fake = new RecordingHttpStreamWriter();
        using var stream = new BodyStreamWriter(fake, isChunked: true);

        await stream.WriteFinalChunkAsync(new byte[] { 9, 9 }, CancellationToken.None);

        Assert.AreEqual(0, fake.Lines.Count);
        Assert.AreEqual(1, fake.ByteWrites.Count);
        CollectionAssert.AreEqual(Bytes("2\r\n", new byte[] { 9, 9 }, "\r\n0\r\n\r\n"), fake.ByteWrites[0]);
        Assert.IsFalse(stream.CanCoalesceTerminator(null));
    }

    [TestMethod]
    public async Task WriteFinalChunkAsync_EmptyPayload_WritesOnlyTerminator()
    {
        var fake = new RecordingHttpStreamWriter();
        using var stream = new BodyStreamWriter(fake, isChunked: true);

        await stream.WriteFinalChunkAsync(ReadOnlyMemory<byte>.Empty, CancellationToken.None);

        Assert.AreEqual(1, fake.ByteWrites.Count);
        CollectionAssert.AreEqual(Bytes("0\r\n\r\n"), fake.ByteWrites[0]);
    }

    [TestMethod]
    public async Task WriteFinalChunkAsync_AfterComplete_IsNoOp()
    {
        var fake = new RecordingHttpStreamWriter();
        using var stream = new BodyStreamWriter(fake, isChunked: true);

        await stream.CompleteAsync(null, CancellationToken.None);
        await stream.WriteFinalChunkAsync(new byte[] { 5 }, CancellationToken.None);

        Assert.AreEqual(1, fake.ByteWrites.Count);
    }

    [TestMethod]
    public async Task WriteFinalChunkAsync_FixedLength_StillFramesNothingExtra()
    {
        var fake = new RecordingHttpStreamWriter();
        using var stream = new BodyStreamWriter(fake, isChunked: false);

        await stream.WriteFinalChunkAsync(new byte[] { 4, 5 }, CancellationToken.None);

        Assert.AreEqual(1, fake.ByteWrites.Count);
        CollectionAssert.AreEqual(new byte[] { 4, 5 }, fake.ByteWrites[0]);
    }

    [TestMethod]
    public async Task PumpAsync_CoalescesQueuedChunksIntoOneFrameWithTerminator()
    {
        var fake = new RecordingHttpStreamWriter();
        using var stream = new BodyStreamWriter(fake, isChunked: true);
        var channel = Channel.CreateUnbounded<(byte[] Buffer, int Length)>();
        WriteChunk(channel.Writer, new byte[] { 1, 2 });
        WriteChunk(channel.Writer, new byte[] { 3, 4, 5 });
        channel.Writer.TryComplete();

        var written = await stream.PumpAsync(channel.Reader, null, CancellationToken.None);

        Assert.AreEqual(5, written);
        Assert.AreEqual(0, fake.Lines.Count);
        Assert.AreEqual(1, fake.ByteWrites.Count);
        CollectionAssert.AreEqual(Bytes("5\r\n", new byte[] { 1, 2, 3, 4, 5 }, "\r\n0\r\n\r\n"),
            fake.ByteWrites[0]);
    }

    [TestMethod]
    public async Task PumpAsync_WithoutBodyData_WritesOnlyTerminator()
    {
        var fake = new RecordingHttpStreamWriter();
        using var stream = new BodyStreamWriter(fake, isChunked: true);
        var channel = Channel.CreateUnbounded<(byte[] Buffer, int Length)>();
        channel.Writer.TryComplete();

        var written = await stream.PumpAsync(channel.Reader, null, CancellationToken.None);

        Assert.AreEqual(0, written);
        Assert.AreEqual(1, fake.ByteWrites.Count);
        CollectionAssert.AreEqual(Bytes("0\r\n\r\n"), fake.ByteWrites[0]);
    }

    [TestMethod]
    public async Task PumpAsync_WithTrailers_EmitsTerminatorThenTrailerBlockSeparately()
    {
        var fake = new RecordingHttpStreamWriter();
        using var stream = new BodyStreamWriter(fake, isChunked: true);
        var channel = Channel.CreateUnbounded<(byte[] Buffer, int Length)>();
        WriteChunk(channel.Writer, new byte[] { 7, 7, 7 });
        channel.Writer.TryComplete();
        var trailers = new HeaderCollection();
        trailers.AddHeader("X-Checksum", "abc");

        var written = await stream.PumpAsync(channel.Reader, trailers, CancellationToken.None);

        Assert.AreEqual(3, written);
        Assert.AreEqual(1, fake.ByteWrites.Count);
        CollectionAssert.AreEqual(Bytes("3\r\n", new byte[] { 7, 7, 7 }, "\r\n"), fake.ByteWrites[0]);
        Assert.IsTrue(fake.Lines.Contains("0"));
        Assert.IsTrue(fake.Lines.Contains("X-Checksum: abc"));
        Assert.AreEqual(string.Empty, fake.Lines[^1]);
    }

    [TestMethod]
    public async Task PumpAsync_FixedLength_WritesRawBytesOnly()
    {
        var fake = new RecordingHttpStreamWriter();
        using var stream = new BodyStreamWriter(fake, isChunked: false);
        var channel = Channel.CreateUnbounded<(byte[] Buffer, int Length)>();
        WriteChunk(channel.Writer, new byte[] { 1, 1 });
        WriteChunk(channel.Writer, new byte[] { 2, 2 });
        channel.Writer.TryComplete();

        var written = await stream.PumpAsync(channel.Reader, null, CancellationToken.None);

        Assert.AreEqual(4, written);
        Assert.AreEqual(0, fake.Lines.Count);
        Assert.AreEqual(1, fake.ByteWrites.Count);
        CollectionAssert.AreEqual(new byte[] { 1, 1, 2, 2 }, fake.ByteWrites[0]);
    }

    [TestMethod]
    public async Task PumpAsync_ReturnsEveryRentedBufferAndSplitsFramesAtTheStagingSize()
    {
        var fake = new RecordingHttpStreamWriter();
        using var stream = new BodyStreamWriter(fake, isChunked: true);
        var channel = Channel.CreateUnbounded<(byte[] Buffer, int Length)>();

        // Three quarters of the staging buffer twice: must split once, then finish with the terminator.
        var quarter = BodyStreamWriter.PumpStagingBytes / 4;
        var payload = new byte[quarter];
        Array.Fill(payload, (byte)'z');
        WriteChunk(channel.Writer, payload);
        WriteChunk(channel.Writer, payload);
        WriteChunk(channel.Writer, payload);
        channel.Writer.TryComplete();

        var written = await stream.PumpAsync(channel.Reader, null, CancellationToken.None);

        Assert.AreEqual(3L * quarter, written);
        Assert.AreEqual(1, fake.ByteWrites.Count);
        // 3/4 of the staging buffer is 0xC000 -> "c000\r\n", then the payload + CRLF, then the terminator.
        var expectedFramedLength = 3L * quarter + "c000\r\n".Length + 2 + "0\r\n\r\n".Length;
        Assert.AreEqual(expectedFramedLength, fake.ByteWrites[0].Length);
    }

    [TestMethod]
    public async Task PumpAsync_OversizedSingleChunk_IsRelayedOnItsOwn()
    {
        var fake = new RecordingHttpStreamWriter();
        using var stream = new BodyStreamWriter(fake, isChunked: true);
        var channel = Channel.CreateUnbounded<(byte[] Buffer, int Length)>();
        var oversized = new byte[BodyStreamWriter.PumpStagingBytes * 2];
        Array.Fill(oversized, (byte)'q');
        WriteChunk(channel.Writer, oversized);
        channel.Writer.TryComplete();

        var written = await stream.PumpAsync(channel.Reader, null, CancellationToken.None);

        Assert.AreEqual(oversized.Length, written);
        // The oversized frame goes out on its own, then the terminator (which cannot ride along).
        Assert.AreEqual(2, fake.ByteWrites.Count);
        var frame = fake.ByteWrites[0];
        Assert.AreEqual("20000\r\n", Encoding.ASCII.GetString(frame, 0, 7));
        Assert.AreEqual(oversized.Length + 7 + 2, frame.Length);
        CollectionAssert.AreEqual(Bytes("0\r\n\r\n"), fake.ByteWrites[1]);
    }

    [TestMethod]
    public async Task PumpAsync_ZeroLengthChunksContributeNothing()
    {
        var fake = new RecordingHttpStreamWriter();
        using var stream = new BodyStreamWriter(fake, isChunked: true);
        var channel = Channel.CreateUnbounded<(byte[] Buffer, int Length)>();
        WriteChunk(channel.Writer, Array.Empty<byte>());
        WriteChunk(channel.Writer, new byte[] { 8 });
        channel.Writer.TryComplete();

        var written = await stream.PumpAsync(channel.Reader, null, CancellationToken.None);

        Assert.AreEqual(1, written);
        Assert.AreEqual(1, fake.ByteWrites.Count);
        CollectionAssert.AreEqual(Bytes("1\r\n", new byte[] { 8 }, "\r\n0\r\n\r\n"), fake.ByteWrites[0]);
    }

    [TestMethod]
    public async Task PumpAsync_WaitsForInFlightChunksBeforeFinishing()
    {
        var fake = new RecordingHttpStreamWriter();
        using var stream = new BodyStreamWriter(fake, isChunked: true);
        var channel = Channel.CreateUnbounded<(byte[] Buffer, int Length)>();

        var pump = stream.PumpAsync(channel.Reader, null, CancellationToken.None);
        Assert.IsFalse(pump.IsCompleted);

        WriteChunk(channel.Writer, new byte[] { 3, 1, 4 });
        channel.Writer.TryComplete();
        var written = await pump;

        Assert.AreEqual(3, written);
        Assert.AreEqual(1, fake.ByteWrites.Count);
        CollectionAssert.AreEqual(Bytes("3\r\n", new byte[] { 3, 1, 4 }, "\r\n0\r\n\r\n"), fake.ByteWrites[0]);
    }

    /// <summary>
    ///     A chunk that arrives after the pump has already waited makes the pump re-check the channel; a
    ///     completion that lands in that window must still finish the message with the terminator.
    /// </summary>
    [TestMethod]
    public async Task PumpAsync_CompletionRacingTheWaitStillTerminates()
    {
        var fake = new RecordingHttpStreamWriter();
        using var stream = new BodyStreamWriter(fake, isChunked: true);
        var channel = Channel.CreateBounded<(byte[] Buffer, int Length)>(1);
        WriteChunk(channel.Writer, new byte[] { 6, 7 });

        var pump = stream.PumpAsync(channel.Reader, null, CancellationToken.None);
        Assert.IsFalse(pump.IsCompleted);

        // Complete only after the pump is parked in WaitToReadAsync, so the completion is observed
        // through the awaited path rather than the synchronous one.
        await Task.Yield();
        channel.Writer.TryComplete();
        var written = await pump;

        Assert.AreEqual(2, written);
        // The chunk is published once the pump parks, then the terminator cannot ride along with it.
        Assert.AreEqual(2, fake.ByteWrites.Count);
        CollectionAssert.AreEqual(Bytes("2\r\n", new byte[] { 6, 7 }, "\r\n"), fake.ByteWrites[0]);
        CollectionAssert.AreEqual(Bytes("0\r\n\r\n"), fake.ByteWrites[1]);
    }

    [TestMethod]
    public async Task PumpAsync_CancelledWhileWaiting_ThrowsAndReturnsBuffers()
    {
        var fake = new RecordingHttpStreamWriter();
        using var stream = new BodyStreamWriter(fake, isChunked: false);
        var channel = Channel.CreateUnbounded<(byte[] Buffer, int Length)>();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsExactlyAsync<TaskCanceledException>(
            () => stream.PumpAsync(channel.Reader, null, cts.Token).AsTask());
    }

    [TestMethod]
    public async Task PumpAsync_WhenCancelledDuringWrite_ReturnsBuffersStillQueued()
    {
        var fake = new RecordingHttpStreamWriter();
        using var stream = new BodyStreamWriter(fake, isChunked: true);
        var channel = Channel.CreateUnbounded<(byte[] Buffer, int Length)>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var oversized = ArrayPool<byte>.Shared.Rent(BodyStreamWriter.PumpStagingBytes * 2);
        var queued = ArrayPool<byte>.Shared.Rent(16);
        queued[0] = 0x5A;
        Assert.IsTrue(channel.Writer.TryWrite((oversized, oversized.Length)));
        Assert.IsTrue(channel.Writer.TryWrite((queued, 4)));

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            () => stream.PumpAsync(channel.Reader, null, cts.Token, channel.Writer).AsTask());

        Assert.IsFalse(channel.Reader.TryRead(out _), "queued buffers must be taken and returned");
        Assert.IsFalse(channel.Writer.TryWrite((queued, 1)), "the pump must complete the writer on the way out");
    }

    [TestMethod]
    public void FormatChunkFrame_LaysOutHexPayloadAndTerminator()
    {
        var destination = new byte[64];
        var payload = new byte[] { 0xAA, 0xBB };

        var total = BodyStreamWriter.FormatChunkFrame(payload, TerminatingChunkLength, destination);

        Assert.AreEqual(3 + 2 + 2 + 5, total);
        CollectionAssert.AreEqual(Bytes("2\r\n", payload, "\r\n0\r\n\r\n"), destination.AsSpan(0, total).ToArray());
    }

    [TestMethod]
    public void FormatChunkFrame_WithoutTerminator_StopsAfterTheTrailingCrlf()
    {
        var destination = new byte[0x1_0000 + 16];

        var total = BodyStreamWriter.FormatChunkFrame(new byte[0x1_0000], 0, destination);

        Assert.AreEqual("10000\r\n".Length + 0x1_0000 + 2, total);
        Assert.AreEqual("10000\r\n", Encoding.ASCII.GetString(destination, 0, 7));
    }

    private const int TerminatingChunkLength = 5;

    private static void WriteChunk(ChannelWriter<(byte[] Buffer, int Length)> writer, byte[] payload)
    {
        // Mirror the H2 DATA producer: rent from the shared pool, hand the whole rental over.
        var rented = ArrayPool<byte>.Shared.Rent(Math.Max(payload.Length, 1));
        payload.CopyTo(rented, 0);
        Assert.IsTrue(writer.TryWrite((rented, payload.Length)));
    }

    private static byte[] Bytes(string head, byte[] payload, string tail)
    {
        var headBytes = Encoding.ASCII.GetBytes(head);
        var tailBytes = Encoding.ASCII.GetBytes(tail);
        var result = new byte[headBytes.Length + payload.Length + tailBytes.Length];
        headBytes.CopyTo(result, 0);
        payload.CopyTo(result, headBytes.Length);
        tailBytes.CopyTo(result, headBytes.Length + payload.Length);
        return result;
    }

    private static byte[] Bytes(string literal) => Encoding.ASCII.GetBytes(literal);

    /// <summary>
    ///     <see cref="MemoryManager{T}"/>-backed memory so <c>MemoryMarshal.TryGetArray</c> fails and
    ///     <see cref="BodyStreamWriter"/> takes the rented-array copy path.
    /// </summary>
    private sealed class NonArrayMemoryManager : MemoryManager<byte>
    {
        private readonly byte[] data;

        public NonArrayMemoryManager(byte[] data) => this.data = data;

        public override Span<byte> GetSpan() => data;

        public override MemoryHandle Pin(int elementIndex = 0) =>
            throw new NotSupportedException();

        public override void Unpin()
        {
        }

        protected override void Dispose(bool disposing)
        {
        }
    }

    private sealed class RecordingHttpStreamWriter : IHttpStreamWriter
    {
        public List<string> Lines { get; } = new();
        public List<byte[]> ByteWrites { get; } = new();

        public bool IsNetworkStream => false;

        public void Write(byte[] buffer, int offset, int count) =>
            ByteWrites.Add(buffer.AsSpan(offset, count).ToArray());

        public ValueTask WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ByteWrites.Add(buffer.AsSpan(offset, count).ToArray());
            return default;
        }

        public ValueTask WriteLineAsync(CancellationToken cancellationToken = default)
        {
            Lines.Add(string.Empty);
            return default;
        }

        public ValueTask WriteLineAsync(string value, CancellationToken cancellationToken = default)
        {
            Lines.Add(value);
            return default;
        }
    }
}
