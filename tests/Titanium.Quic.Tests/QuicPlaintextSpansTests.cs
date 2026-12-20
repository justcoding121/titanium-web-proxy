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
    public void DiscardAssertsWhenABlockIsStillReferenced()
    {
#if DEBUG
        var send = new QuicSendBuffer();
        send.Write(new byte[100]);
        send.Frame(100);
        send.Retain(0, 100);

        bool threw = false;
        try
        {
            send.Discard();
        }
        catch (Exception ex)
        {
            threw = true;
            // VSTest turns a Debug.Assert failure into DebugAssertException.
            StringAssert.Contains(ex.GetType().Name, "Assert", "the failure is the debug assert");
        }

        Assert.IsTrue(threw, "Discard must fail when a block is still referenced");
#else
        Assert.Inconclusive("Debug.Assert is compiled out in Release builds.");
#endif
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
    public void ASpanListGrowsPastItsInitialCapacityAndReleasesEveryBlock()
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

        spans.Release(cache);
        Assert.AreEqual(0, spans.Count);

        send.Frame(100);
        send.Collect();
        Assert.AreEqual(0, send.PooledBlockCount, "every retained reference was released");
    }
}
