using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicPlaintextSpansTests
{
    [TestMethod]
    public void AReferencedBlockIsNotCollectedUntilReleased()
    {
        var send = new QuicSendBuffer();
        send.Write(new byte[100]);
        Assert.AreEqual(1, send.PooledBlockCount);

        send.Frame(100);
        send.Retain(0, 100);
        send.Collect();
        Assert.AreEqual(1, send.PooledBlockCount, "a referenced block stays pooled");

        send.Release(0, 100);
        send.Collect();
        Assert.AreEqual(0, send.PooledBlockCount, "an unreferenced framed block is returned");
    }

    [TestMethod]
    public void DiscardKeepsAReferencedBlockUntilReleased()
    {
        var send = new QuicSendBuffer();
        send.Write(new byte[100]);
        send.Frame(100);
        send.Retain(0, 100);

        send.Discard();
        Assert.AreEqual(1, send.PooledBlockCount, "a referenced block survives Discard");
        Assert.IsTrue(send.HasReferences, "the span list still references the block");

        send.Release(0, 100);
        Assert.AreEqual(0, send.PooledBlockCount, "Release returns the discarded block once the last reference drops");
        Assert.IsFalse(send.HasReferences);
    }

    [TestMethod]
    public void ASpanListAssemblesHeaderAndPayloadContiguously()
    {
        var cache = new QuicBufferCache();
        var send = new QuicSendBuffer();
        byte[] payload = new byte[100];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)i;
        }

        send.Write(payload);

        var spans = new QuicPlaintextSpans();
        byte[] header = cache.Rent(16);
        header[0] = 0xAA;
        header[1] = 0xBB;
        spans.AddHeader(header, 0, 2);
        spans.AddPayload(send, 0, 100);

        Assert.AreEqual(2, spans.Count);
        Assert.AreEqual(102, spans.TotalLength);
        Assert.AreEqual(2, spans.Spans.Length);

        byte[] assembled = spans.Assemble(cache);
        Assert.IsTrue(assembled.Length >= 102, "the assembled buffer is at least the span total");
        Assert.AreEqual(0xAA, assembled[0]);
        Assert.AreEqual(0xBB, assembled[1]);
        CollectionAssert.AreEqual(payload, assembled.AsSpan(2, 100).ToArray());

        spans.Release(cache);
        Assert.AreEqual(0, spans.Count);
        Assert.AreEqual(0, spans.TotalLength);
        Assert.IsNull(spans.HeaderBuffer);
        CollectionAssert.AreEqual(new byte[] { 0, 0 }, header.AsSpan(0, 2).ToArray(), "the header buffer is zeroed before reuse");

        send.Frame(100);
        send.Collect();
        Assert.AreEqual(0, send.PooledBlockCount, "the released payload reference lets the block be collected");
    }

    [TestMethod]
    public void APayloadSpanViewsTheSourceBlockWithoutCopying()
    {
        var send = new QuicSendBuffer();
        byte[] payload = new byte[100];
        payload[42] = 0x7E;
        send.Write(payload);

        var spans = new QuicPlaintextSpans();
        spans.AddPayload(send, 0, 100);

        Assert.AreEqual(1, spans.Count);
        QuicPlaintextSpan span = spans.Spans[0];
        Assert.AreSame(send, span.Source);
        Assert.AreEqual(0L, span.SourceOffset);
        Assert.AreEqual(100, span.Length);
        Assert.AreEqual(0x7E, span.AsSpan()[42]);
    }

    [TestMethod]
    public void ASpanListHoldsMoreThanFourSpansWithoutGrowing()
    {
        var cache = new QuicBufferCache();
        var send = new QuicSendBuffer();
        send.Write(new byte[100]);

        var spans = new QuicPlaintextSpans();
        for (int i = 0; i < 6; i++)
        {
            spans.AddPayload(send, i * 10, 10);
        }

        Assert.AreEqual(6, spans.Count);
        Assert.AreEqual(60, spans.TotalLength);
        Assert.AreEqual(8, spans.Capacity, "the common multi-span packet fits the pre-sized array without a resize");

        spans.Release(cache);
        Assert.AreEqual(0, spans.Count);

        send.Frame(100);
        send.Collect();
        Assert.AreEqual(0, send.PooledBlockCount, "every retained reference was released");
    }

    [TestMethod]
    public void ASpanListGrowsPastItsInitialCapacityAndReleasesEveryBlock()
    {
        var cache = new QuicBufferCache();
        var send = new QuicSendBuffer();
        send.Write(new byte[100]);

        var spans = new QuicPlaintextSpans();
        for (int i = 0; i < 10; i++)
        {
            spans.AddPayload(send, i * 10, 10);
        }

        Assert.AreEqual(10, spans.Count);
        Assert.AreEqual(100, spans.TotalLength);
        Assert.AreEqual(16, spans.Capacity, "the array doubles once the pre-sized capacity is exceeded");

        spans.Release(cache);
        Assert.AreEqual(0, spans.Count);

        send.Frame(100);
        send.Collect();
        Assert.AreEqual(0, send.PooledBlockCount, "every retained reference was released");
    }

    [TestMethod]
    public void ASpanListWithMoreThanFourSpansAssemblesAndReleasesEveryBlock()
    {
        var cache = new QuicBufferCache();
        var send = new QuicSendBuffer();
        byte[] payload = new byte[50];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i + 1);
        }

        send.Write(payload);

        var spans = new QuicPlaintextSpans();
        byte[] header = cache.Rent(16);
        header[0] = 0xAA;
        header[1] = 0xBB;
        spans.AddHeader(header, 0, 2);
        for (int i = 0; i < 5; i++)
        {
            spans.AddPayload(send, i * 10, 10);
        }

        Assert.AreEqual(6, spans.Count);
        Assert.AreEqual(52, spans.TotalLength);

        byte[] assembled = spans.Assemble(cache);
        Assert.AreEqual(0xAA, assembled[0]);
        Assert.AreEqual(0xBB, assembled[1]);
        CollectionAssert.AreEqual(payload, assembled.AsSpan(2, 50).ToArray());

        spans.Release(cache);
        Assert.AreEqual(0, spans.Count);
        Assert.IsNull(spans.HeaderBuffer);

        send.Frame(50);
        send.Collect();
        Assert.AreEqual(0, send.PooledBlockCount, "every retained reference was released");
    }

    [TestMethod]
    public void APooledSpanListIsReusedAndReset()
    {
        var cache = new QuicBufferCache();
        QuicPlaintextSpans first = cache.RentSpans();
        Assert.AreEqual(0, cache.SpanPoolCountForTest);

        byte[] header = cache.Rent(16);
        first.AddHeader(header, 0, 2);
        first.Release(cache);
        Assert.AreEqual(1, cache.SpanPoolCountForTest, "the released span list is pooled");
        Assert.AreEqual(0, first.Count);
        Assert.IsNull(first.HeaderBuffer);

        first.Release(cache);
        Assert.AreEqual(1, cache.SpanPoolCountForTest, "a defensive second release does not double-return");

        QuicPlaintextSpans second = cache.RentSpans();
        Assert.AreSame(first, second, "the pooled instance is reused");
        Assert.AreEqual(0, second.Count);
        Assert.AreEqual(0, second.TotalLength);
        Assert.IsNull(second.HeaderBuffer);
        Assert.AreEqual(0, cache.SpanPoolCountForTest);
    }

    [TestMethod]
    public void FromCopyWithCacheRentsAPooledInstance()
    {
        var cache = new QuicBufferCache();
        byte[] copy = QuicPayloadCopies.Copy(cache, new byte[] { 1, 2, 3, 4 }, out bool pooled);
        Assert.IsTrue(pooled);

        QuicPlaintextSpans spans = QuicPlaintextSpans.FromCopy(cache, copy, 4, pooled);
        Assert.AreEqual(1, spans.Count);
        Assert.AreEqual(4, spans.TotalLength);
        spans.Release(cache);

        Assert.AreEqual(1, cache.SpanPoolCountForTest, "the span list is returned to the pool");
        Assert.AreEqual(1, cache.CountForTest, "the payload buffer is returned to the slab");
        QuicPlaintextSpans reused = cache.RentSpans();
        Assert.AreSame(spans, reused);
    }

    [TestMethod]
    public void AReleasedHeaderBufferIsEntirelyZeroAfterOneHeader()
    {
        AssertReleasedHeaderIsZero(headers: 1, firstLength: 8, secondLength: 0);
    }

    [TestMethod]
    public void AReleasedHeaderBufferIsEntirelyZeroAfterSeveralHeaders()
    {
        AssertReleasedHeaderIsZero(headers: 4, firstLength: 6, secondLength: 0);
    }

    [TestMethod]
    public void AReleasedHeaderBufferIsEntirelyZeroAfterALongHeaderThenAShortOne()
    {
        AssertReleasedHeaderIsZero(headers: 1, firstLength: 180, secondLength: 12);
    }

    private static void AssertReleasedHeaderIsZero(int headers, int firstLength, int secondLength)
    {
        var cache = new QuicBufferCache();
        byte[] header = cache.Rent(firstLength);
        header.AsSpan().Clear();
        WriteHeaders(header, headers, firstLength, fill: 0xC3);

        QuicPlaintextSpans spans = cache.RentSpans();
        AttachHeaders(spans, header, headers, firstLength);
        spans.Release(cache);
        AssertFullyZero(header, "the first release left plaintext in the pooled header buffer");

        byte[] reused = cache.Rent(firstLength);
        Assert.AreSame(header, reused, "the slab returned the same header buffer");
        AssertFullyZero(reused, "a re-rented header buffer was not entirely zero");

        if (secondLength <= 0)
        {
            cache.Return(reused);
            return;
        }

        WriteHeaders(reused, headers: 1, secondLength, fill: 0x5A);
        QuicPlaintextSpans again = cache.RentSpans();
        again.AddHeader(reused, 0, secondLength);
        again.Release(cache);
        AssertFullyZero(reused, "a short header after a long one left the earlier prefix uncleared");

        byte[] third = cache.Rent(firstLength);
        Assert.AreSame(reused, third);
        AssertFullyZero(third, "the buffer re-rented after the short header was not entirely zero");
        cache.Return(third);
    }

    private static void WriteHeaders(byte[] header, int headers, int totalLength, byte fill)
    {
        int offset = 0;
        int each = totalLength / headers;
        for (int i = 0; i < headers; i++)
        {
            int length = i == headers - 1 ? totalLength - offset : each;
            header.AsSpan(offset, length).Fill(fill);
            offset += length;
        }
    }

    private static void AttachHeaders(QuicPlaintextSpans spans, byte[] header, int headers, int totalLength)
    {
        int offset = 0;
        int each = totalLength / headers;
        for (int i = 0; i < headers; i++)
        {
            int length = i == headers - 1 ? totalLength - offset : each;
            spans.AddHeader(header, offset, length);
            offset += length;
        }
    }

    private static void AssertFullyZero(byte[] buffer, string message)
    {
        for (int i = 0; i < buffer.Length; i++)
        {
            Assert.AreEqual(0, buffer[i], message + " at byte " + i);
        }
    }

    [TestMethod]
    public void ASpanListGrownPastTheRetainedCapacityIsNotPooled()
    {
        var cache = new QuicBufferCache();
        var send = new QuicSendBuffer();
        send.Write(new byte[100]);
        QuicPlaintextSpans spans = cache.RentSpans();
        for (int i = 0; i < 65; i++)
        {
            spans.AddPayload(send, 0, 1);
        }

        Assert.AreEqual(128, spans.Capacity, "the array grew past the retained capacity");
        spans.Release(cache);
        Assert.AreEqual(0, cache.SpanPoolCountForTest, "a span list with a large array is left to the collector");

        send.Frame(100);
        send.Collect();
        Assert.AreEqual(0, send.PooledBlockCount, "every retained reference was released");
    }
}
