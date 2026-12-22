using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicPendingClearRefLeakReproTests
{
    [TestMethod]
    public void OnAckPendingClearDropsReleaseAfterSealPayload()
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var send = new QuicSendBuffer();
        send.Write(new byte[100]);
        send.Frame(100);
        var spans = new QuicPlaintextSpans();
        spans.AddPayload(send, 0, 100);
        var loss = new QuicLossRecovery(new QuicNewReno());
        loss.OnPacketSent(QuicPacketKind.OneRtt, 0, 1200, now, spans);
        loss.OnPacketSent(QuicPacketKind.OneRtt, 1, 1200, now, null);
        loss.OnPacketSent(QuicPacketKind.OneRtt, 2, 1200, now, null);
        loss.OnPacketSent(QuicPacketKind.OneRtt, 3, 1200, now, null);
        var ranges = new[] { new QuicAckRange { Length = 0 } };
        loss.OnAck(QuicPacketKind.OneRtt, 3, TimeSpan.Zero, ranges, 1, now + TimeSpan.FromMilliseconds(1));
        Assert.AreEqual(1, loss.Pending.Count, "precondition: lost packet queued ReleaseAfterSeal");
        loss.OnAck(QuicPacketKind.OneRtt, 3, TimeSpan.Zero, ranges, 1, now + TimeSpan.FromMilliseconds(2));
        send.Collect();
        Assert.AreEqual(0, send.PooledBlockCount, $"LEAK: Pending.Clear() dropped ReleaseAfterSeal payload; PooledBlockCount={send.PooledBlockCount}, HasReferences={send.HasReferences}");
    }
}
