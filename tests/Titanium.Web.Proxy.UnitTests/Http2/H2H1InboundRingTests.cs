using System;
using System.Buffers;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http2;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
///     Covers the framed slab queue that replaced the per-frame <c>ArrayPool</c> copy plus
///     <c>Channel&lt;InChunk&gt;</c> hop between the HTTP/2 read loop and the HTTP/1 origin pump.
/// </summary>
[TestClass]
public class H2H1InboundRingTests
{
    [TestMethod]
    public void Append_FramesEachPayloadAsOneChunk_WithTerminalChunkOnEndStream()
    {
        var ring = new H2H1InboundRing();
        try
        {
            Assert.IsTrue(ring.TryAppend("abcd"u8, endStream: false));
            Assert.IsTrue(ring.TryAppend("ef"u8, endStream: true));
            Assert.IsTrue(ring.IsCompleted);
            Assert.AreEqual(6L, ring.AppendedPayload);

            var wire = DrainRing(ring);
            Assert.AreEqual("4\r\nabcd\r\n2\r\nef\r\n0\r\n\r\n", Encoding.ASCII.GetString(wire));
        }
        finally
        {
            ring.Release();
        }
    }

    [TestMethod]
    public void Append_EmptyPayloadWithoutEndStream_AddsNothing()
    {
        var ring = new H2H1InboundRing();
        try
        {
            Assert.IsTrue(ring.TryAppend(ReadOnlySpan<byte>.Empty, endStream: false));
            Assert.AreEqual(0, ring.QueuedBytes);
            Assert.IsFalse(ring.IsCompleted);

            Assert.IsTrue(ring.TryAppend(ReadOnlySpan<byte>.Empty, endStream: true));
            Assert.IsTrue(ring.IsCompleted);
            Assert.AreEqual("0\r\n\r\n", Encoding.ASCII.GetString(DrainRing(ring)));
        }
        finally
        {
            ring.Release();
        }
    }

    [TestMethod]
    public void Append_AfterEndStream_IsRefused()
    {
        var ring = new H2H1InboundRing();
        try
        {
            Assert.IsTrue(ring.TryAppend("a"u8, endStream: true));
            Assert.IsFalse(ring.TryAppend("b"u8, endStream: true));
        }
        finally
        {
            ring.Release();
        }
    }

    [TestMethod]
    public void Append_ThatWouldExceedTheCeiling_IsRefusedAndLeavesTheQueueIntact()
    {
        var ring = new H2H1InboundRing();
        try
        {
            // Fill past the ceiling in segment-sized chunks; the append that would cross it is refused.
            var chunk = new byte[60 * 1024];
            var accepted = 0;
            while (ring.TryAppend(chunk, endStream: false))
            {
                accepted++;
                Assert.IsTrue(accepted < 200, "the ring should refuse well before 200 chunks");
            }

            Assert.IsTrue(accepted > 0, "the ring should accept at least one chunk");
            Assert.IsTrue(ring.QueuedBytes > H2H1InboundRing.MaxUnreadBytes - chunk.Length,
                "the ring should fill up to its ceiling before refusing");

            var queued = ring.QueuedBytes;
            Assert.IsFalse(ring.TryAppend(chunk, endStream: false));
            Assert.AreEqual(queued, ring.QueuedBytes);
            Assert.IsFalse(ring.IsCompleted);
        }
        finally
        {
            ring.Release();
        }
    }

    [TestMethod]
    public void Append_SplitsAPayloadLargerThanOneSegmentAcrossChunkRecords()
    {
        var ring = new H2H1InboundRing();
        try
        {
            // A maximum-size DATA payload plus framing no longer fits one pooled segment, so it becomes two
            // chunk records rather than a record that spans segments.
            var payload = new byte[H2H1InboundRing.SegmentBytes];
            payload.AsSpan().Fill(0x41);
            Assert.IsTrue(ring.TryAppend(payload, endStream: true));
            Assert.IsTrue(ring.IsCompleted);

            var wire = DrainRing(ring);
            Assert.AreEqual((long)H2H1InboundRing.SegmentBytes, ring.AppendedPayload);
            // Two chunk records: 0xFFE0 then 0x20 payload bytes, then the terminal chunk.
            Assert.AreEqual(6 + 65504 + 2 + 4 + 32 + 2 + 5, wire.Length);
            var text = Encoding.ASCII.GetString(wire, 0, 6);
            Assert.AreEqual("ffe0\r\n", text);
            StringAssert.EndsWith(Encoding.ASCII.GetString(wire, wire.Length - 5, 5), "0\r\n\r\n");
        }
        finally
        {
            ring.Release();
        }
    }

    [TestMethod]
    public void TakeBatch_ReturnsWholeRunsAndNeverSplitsAChunk()
    {
        var ring = new H2H1InboundRing();
        try
        {
            Assert.IsTrue(ring.TryAppend("abcd"u8, endStream: false));
            Assert.IsTrue(ring.TryAppend("efgh"u8, endStream: true));

            // Two adjacent chunks in one segment form one run, so a tiny budget still returns the whole run
            // rather than a chunk cut in half.
            Assert.IsTrue(ring.TryTakeBatch(2, out var first, out var firstPayload, out var firstEnded));
            Assert.AreEqual("4\r\nabcd\r\n4\r\nefgh\r\n", Encoding.ASCII.GetString(first.Span.ToArray()));
            Assert.AreEqual(8, firstPayload);
            Assert.IsFalse(firstEnded);
            ring.Consume(first.Length, firstPayload);

            Assert.IsTrue(ring.TryTakeBatch(H2H1InboundRing.SegmentBytes, out var second, out var secondPayload,
                out var secondEnded));
            Assert.AreEqual("0\r\n\r\n", Encoding.ASCII.GetString(second.Span.ToArray()));
            Assert.AreEqual(0, secondPayload);
            Assert.IsTrue(secondEnded);
            ring.Consume(second.Length, secondPayload);

            Assert.IsFalse(ring.TryTakeBatch(H2H1InboundRing.SegmentBytes, out _, out _, out _));
            Assert.AreEqual(0, ring.QueuedBytes);
            Assert.AreEqual(0L, ring.QueuedPayload);
        }
        finally
        {
            ring.Release();
        }
    }

    [TestMethod]
    public void TakeBatch_MultipleChunksInOneSegment_ComeBackAsOneRun()
    {
        var ring = new H2H1InboundRing();
        try
        {
            for (var i = 0; i < 8; i++)
                Assert.IsTrue(ring.TryAppend("0123456789"u8, endStream: false));

            Assert.IsTrue(ring.TryTakeBatch(H2H1InboundRing.SegmentBytes, out var batch, out var payload, out var ended));
            // Eight chunks of ten bytes: 80 payload bytes plus 8 * ("a\r\n" + CRLF) framing.
            Assert.AreEqual(80, payload);
            Assert.IsFalse(ended);
            Assert.AreEqual(80 + (8 * 5), batch.Length);
            var text = Encoding.ASCII.GetString(batch.Span.ToArray());
            Assert.AreEqual(8, CountOccurrences(text, "a\r\n0123456789\r\n"));
            ring.Consume(batch.Length, payload);
            Assert.AreEqual(0, ring.QueuedBytes);
        }
        finally
        {
            ring.Release();
        }
    }

    [TestMethod]
    public void TakeBatch_SpansOnlyOneSegment_SoTheBatchCanBeWrittenInPlace()
    {
        var ring = new H2H1InboundRing();
        try
        {
            // Two payloads that cannot both fit in one segment: the batch must stop at the segment boundary.
            var half = new byte[H2H1InboundRing.SegmentBytes / 2];
            Assert.IsTrue(ring.TryAppend(half, endStream: false));
            Assert.IsTrue(ring.TryAppend(half, endStream: false));

            Assert.IsTrue(ring.TryTakeBatch(int.MaxValue, out var first, out var firstPayload, out _));
            Assert.AreEqual(half.Length, firstPayload);
            ring.Consume(first.Length, firstPayload);

            Assert.IsTrue(ring.TryTakeBatch(int.MaxValue, out var second, out var secondPayload, out _));
            Assert.AreEqual(half.Length, secondPayload);
            ring.Consume(second.Length, secondPayload);

            Assert.AreEqual(0, ring.QueuedBytes);
        }
        finally
        {
            ring.Release();
        }
    }

    [TestMethod]
    public void TakeBatch_EmitsEveryPayloadByteExactlyOnceAcrossSegments()
    {
        var ring = new H2H1InboundRing();
        try
        {
            // Three uneven payloads that deliberately straddle segment boundaries.
            var sizes = new[] { 40 * 1024, 60 * 1024, 20 * 1024 };
            foreach (var size in sizes)
            {
                var payload = new byte[size];
                for (var i = 0; i < size; i++)
                    payload[i] = (byte)((size + i) & 0xFF);
                Assert.IsTrue(ring.TryAppend(payload, endStream: false));
            }

            Assert.IsTrue(ring.TryAppend(ReadOnlySpan<byte>.Empty, endStream: true));

            using var sink = new MemoryStream();
            var payloadBytes = 0;
            while (ring.TryTakeBatch(int.MaxValue, out var batch, out var payload, out var ended))
            {
                sink.Write(batch.Span);
                payloadBytes += payload;
                ring.Consume(batch.Length, payload);
                if (ended)
                    break;
            }

            Assert.AreEqual(sizes[0] + sizes[1] + sizes[2], payloadBytes);
            var wire = Encoding.ASCII.GetString(sink.ToArray());
            Assert.IsTrue(wire.EndsWith("0\r\n\r\n", StringComparison.Ordinal));
            Assert.AreEqual(0, ring.QueuedBytes);
        }
        finally
        {
            ring.Release();
        }
    }

    [TestMethod]
    public void Consume_RetiresDrainedSegmentsSoLiveMemoryTracksTheWindow()
    {
        var ring = new H2H1InboundRing();
        try
        {
            // Four full-segment uploads would retain four segments if nothing were retired.
            var chunk = new byte[32 * 1024];
            for (var i = 0; i < 4; i++)
            {
                Assert.IsTrue(ring.TryAppend(chunk, endStream: false));
                Assert.IsTrue(ring.TryTakeBatch(int.MaxValue, out var batch, out var payload, out _));
                ring.Consume(batch.Length, payload);
            }

            Assert.AreEqual(0, ring.QueuedBytes);
            Assert.IsTrue(ring.RentedSegments <= 2, $"retained {ring.RentedSegments} segments");
        }
        finally
        {
            ring.Release();
        }
    }

    [TestMethod]
    public async Task WaitAsync_CompletesWhenTheProducerAppendsFromAnotherThread()
    {
        var ring = new H2H1InboundRing();
        try
        {
            var wait = ring.WaitAsync(CancellationToken.None).AsTask();
            Assert.IsFalse(wait.IsCompleted);

            await Task.Run(() => ring.TryAppend("ab"u8, endStream: true));

            await wait.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsTrue(ring.IsCompleted);
        }
        finally
        {
            ring.Release();
        }
    }

    [TestMethod]
    public async Task WaitAsync_ReturnsImmediatelyOnceCompleted()
    {
        var ring = new H2H1InboundRing();
        try
        {
            ring.Complete();
            await ring.WaitAsync(CancellationToken.None);
            Assert.IsTrue(ring.IsCompleted);
        }
        finally
        {
            ring.Release();
        }
    }

    [TestMethod]
    public void Cancel_RefusesFurtherAppends_ButStillDrainsWhatIsQueued()
    {
        var ring = new H2H1InboundRing();
        try
        {
            Assert.IsTrue(ring.TryAppend("ab"u8, endStream: false));
            ring.Cancel();
            Assert.IsTrue(ring.IsCompleted);
            Assert.IsFalse(ring.TryAppend("cd"u8, endStream: true));
            Assert.AreEqual("2\r\nab\r\n", Encoding.ASCII.GetString(DrainRing(ring)));
        }
        finally
        {
            ring.Release();
        }
    }

    [TestMethod]
    public void Cancel_WakesAWaitingConsumer()
    {
        var ring = new H2H1InboundRing();
        try
        {
            var wait = ring.WaitAsync(CancellationToken.None);
            Assert.IsFalse(wait.IsCompleted);
            ring.Cancel();
            Assert.IsTrue(wait.IsCompletedSuccessfully);
        }
        finally
        {
            ring.Release();
        }
    }

    [TestMethod]
    public void Release_ReturnsSegmentsOnce_AndRefusesLaterAppends()
    {
        var ring = new H2H1InboundRing();
        Assert.IsTrue(ring.TryAppend("abcd"u8, endStream: false));
        ring.Release();
        ring.Release();

        Assert.IsFalse(ring.TryAppend("ef"u8, endStream: true));
        Assert.IsFalse(ring.TryTakeBatch(H2H1InboundRing.SegmentBytes, out _, out _, out _));
        Assert.AreEqual(0, ring.QueuedBytes);
    }

    [TestMethod]
    public void Release_AfterDrain_IsIdempotent()
    {
        var ring = new H2H1InboundRing();
        Assert.IsTrue(ring.TryAppend("abcd"u8, endStream: true));
        DrainRing(ring);
        ring.Release();
        ring.Release();
        Assert.AreEqual(0, ring.QueuedBytes);
    }

    [TestMethod]
    public void Append_UsesLowercaseHexChunkSizeLines()
    {
        var ring = new H2H1InboundRing();
        try
        {
            // 0xFFE0 is the largest single record that fits one pooled segment.
            var payload = new byte[H2H1InboundRing.MaxRecordPayload];
            Assert.IsTrue(ring.TryAppend(payload, endStream: true));

            var wire = DrainRing(ring);
            var text = Encoding.ASCII.GetString(wire);
            StringAssert.StartsWith(text, "ffe0\r\n");
            StringAssert.EndsWith(text, "0\r\n\r\n");
            Assert.AreEqual(6 + payload.Length + 2 + 5, wire.Length);
        }
        finally
        {
            ring.Release();
        }
    }

    [TestMethod]
    public void Consume_WithNoBytes_IsANoOp()
    {
        var ring = new H2H1InboundRing();
        try
        {
            Assert.IsTrue(ring.TryAppend("abcd"u8, endStream: false));
            var queued = ring.QueuedBytes;
            ring.Consume(0, 0);
            ring.Consume(-5, 0);
            Assert.AreEqual(queued, ring.QueuedBytes);

            Assert.IsTrue(ring.TryTakeBatch(H2H1InboundRing.SegmentBytes, out var batch, out var payload, out _));
            ring.Consume(batch.Length, payload);
            Assert.AreEqual(0, ring.QueuedBytes);
        }
        finally
        {
            ring.Release();
        }
    }

    [TestMethod]
    public void RecordRing_StaysBoundedBySegmentsWhileMergingAdjacentChunks()
    {
        var ring = new H2H1InboundRing();
        try
        {
            // Many tiny DATA frames that all fit one segment merge into a single record, so a coarse peer
            // slicing cannot grow the record ring.
            for (var i = 0; i < 500; i++)
                Assert.IsTrue(ring.TryAppend("ab"u8, endStream: false));

            var batches = 0;
            long payloadBytes = 0;
            while (ring.TryTakeBatch(int.MaxValue, out var batch, out var payloadCount, out _))
            {
                batches++;
                payloadBytes += payloadCount;
                ring.Consume(batch.Length, payloadCount);
            }

            Assert.AreEqual(500L * 2, payloadBytes);
            Assert.AreEqual(1, batches, "one segment means one merged run");
            Assert.AreEqual(0, ring.QueuedBytes);
        }
        finally
        {
            ring.Release();
        }
    }

    [TestMethod]
    public void RecordRing_KeepsOrderAcrossManySegmentBoundaries()
    {
        var ring = new H2H1InboundRing();
        try
        {
            const int appends = 40;
            var payload = new byte[H2H1InboundRing.MaxRecordPayload];
            for (var i = 0; i < appends; i++)
            {
                payload.AsSpan().Fill((byte)i);
                Assert.IsTrue(ring.TryAppend(payload, endStream: false));
            }

            Assert.IsTrue(ring.TryAppend(ReadOnlySpan<byte>.Empty, endStream: true));

            var seen = 0;
            while (ring.TryTakeBatch(int.MaxValue, out var batch, out var payloadCount, out var ended))
            {
                var text = Encoding.ASCII.GetString(batch.Span.ToArray());
                // Every batch starts with a chunk-size line, so the first payload byte follows the first CRLF.
                var headEnd = text.IndexOf("\r\n", StringComparison.Ordinal) + 2;
                Assert.AreEqual((char)seen, text[headEnd]);
                seen++;
                ring.Consume(batch.Length, payloadCount);
                if (ended)
                    break;
            }

            Assert.AreEqual(appends, seen);
            Assert.AreEqual(0, ring.QueuedBytes);
        }
        finally
        {
            ring.Release();
        }
    }

    [TestMethod]
    public void AppendRaw_StoresPayloadWithoutChunkFraming()
    {
        var ring = new H2H1InboundRing(chunked: false);
        try
        {
            Assert.IsTrue(ring.TryAppend("abcd"u8, endStream: false));
            Assert.IsTrue(ring.TryAppend("ef"u8, endStream: false));
            Assert.AreEqual(6L, ring.AppendedPayload);
            Assert.IsTrue(ring.TryTakeBatch(64 * 1024, out var batch, out var payload, out var ended));
            Assert.AreEqual("abcdef", Encoding.ASCII.GetString(batch.Span));
            Assert.AreEqual(6, payload);
            Assert.IsFalse(ended);
            ring.Consume(batch.Length, payload);
            Assert.IsTrue(ring.TryAppend(ReadOnlySpan<byte>.Empty, endStream: false));
            Assert.AreEqual(0, ring.QueuedBytes);
        }
        finally
        {
            ring.Release();
        }
    }

    [TestMethod]
    public void AppendRaw_RefusesPastTheCeiling()
    {
        var ring = new H2H1InboundRing(chunked: false);
        try
        {
            var chunk = new byte[60 * 1024];
            var accepted = 0;
            while (ring.TryAppend(chunk, endStream: false))
            {
                accepted++;
                Assert.IsTrue(accepted < 200, "the raw ring should refuse well before 200 chunks");
            }

            Assert.IsTrue(accepted > 0, "the raw ring should accept at least one chunk");
            Assert.IsTrue(ring.QueuedBytes <= H2H1InboundRing.MaxUnreadBytes,
                "the raw ring must never hold more than its byte ceiling");
            Assert.IsTrue(ring.QueuedBytes > H2H1InboundRing.MaxUnreadBytes - chunk.Length,
                "the raw ring should fill up to its ceiling before refusing");
        }
        finally
        {
            ring.Release();
        }
    }

    [TestMethod]
    public void AppendRaw_AfterRelease_IsRefused()
    {
        var ring = new H2H1InboundRing(chunked: false);
        ring.Release();
        Assert.IsFalse(ring.TryAppend("a"u8, endStream: false));
    }

    private static byte[] DrainRing(H2H1InboundRing ring)
    {
        using var sink = new MemoryStream();
        while (ring.TryTakeBatch(H2H1InboundRing.SegmentBytes, out var batch, out var payload, out _))
        {
            sink.Write(batch.Span);
            ring.Consume(batch.Length, payload);
        }

        return sink.ToArray();
    }

    private static int CountOccurrences(string haystack, string needle) =>
        haystack.Split(needle, StringSplitOptions.None).Length - 1;
}
