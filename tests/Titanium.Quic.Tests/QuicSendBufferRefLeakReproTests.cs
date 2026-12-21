using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicSendBufferRefLeakReproTests
{
    [TestMethod]
    public void NSealDiscardCyclesReturnRefsAndBlocksToZero()
    {
        var cache = new QuicBufferCache();
        var send = new QuicSendBuffer();
        for (int i = 0; i < 16; i++)
        {
            long at = send.End;
            send.Write(new byte[100]);
            send.Frame(100);
            var spans = new QuicPlaintextSpans();
            spans.AddHeader(cache.Rent(16), 0, 2);
            spans.AddPayload(send, at, 100);
            send.Discard();
            send.ResetState();
            spans.Release(cache);
        }

        Assert.IsFalse(send.HasReferences, $"HasReferences={send.HasReferences}");
        Assert.AreEqual(0, send.PooledBlockCount, $"PooledBlockCount={send.PooledBlockCount}");
    }
}
