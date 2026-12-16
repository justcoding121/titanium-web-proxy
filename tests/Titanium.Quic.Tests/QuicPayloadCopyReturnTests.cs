using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

/// <summary>
/// The retransmit copy lifecycle. A declared-lost packet's slab copy goes back to the connection's own slab once the
/// retransmission has sealed it, instead of waiting for the collector: on a lossy bulk transfer that was one large-object
/// array per lost packet, all of them alive until a gen-2 collection.
/// </summary>
[TestClass]
public sealed class QuicPayloadCopyReturnTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public void ALostPooledCopyIsReleasedOnceTheRetransmitSealsIt()
    {
        var buffers = new QuicBufferCache();
        var loss = new QuicLossRecovery(new QuicNewReno(), buffers);

        // A pooled copy comes from the connection's slab and is owned by the flight until it is acknowledged or declared
        // lost. This one is lost: its entry must carry the release so the resend hands the buffer back.
        byte[] copy = buffers.Rent(64);
        copy[0] = 0x08;
        int cachedBefore = buffers.CountForTest;
        // Packet 0 leaves first and 1..3 leave a reordering window later, so the acknowledgement of 3 declares packet 0
        // lost: the count threshold needs the packet out of flight for half the loss delay as well as three later numbers.
        DateTimeOffset staged = Now + TimeSpan.FromMilliseconds(300);
        loss.OnPacketSent(QuicPacketKind.OneRtt, 0, 1200, Now, copy, new QuicLossRecovery.SentTail(false, 1, true));
        for (ulong number = 1; number < 4; number++)
        {
            loss.OnPacketSent(QuicPacketKind.OneRtt, number, 1200, staged, copy);
        }

        Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, 3, TimeSpan.Zero, Range(0), 1, staged));
        Assert.AreEqual(1, loss.Pending.Count);
        Assert.IsTrue(loss.Pending[0].ReleaseAfterSeal, "a slab copy is released once the resend seals it");

        // Listing the entry does not release it: the retransmission still has to read those bytes.
        Assert.AreEqual(cachedBefore, buffers.CountForTest, "the copy is still owned by the retransmit entry");
    }

    [TestMethod]
    public void AProbeKeepsTheCopyBecauseTheFlightStillNamesIt()
    {
        var buffers = new QuicBufferCache();
        var loss = new QuicLossRecovery(new QuicNewReno(), buffers);

        // A probe resends the payload of a packet that is still in flight. Nothing here may release that copy: the
        // acknowledgement that later removes the packet is what returns it.
        byte[] copy = buffers.Rent(64);
        copy[0] = 0x08;
        loss.OnPacketSent(QuicPacketKind.OneRtt, 0, 1200, Now, copy, new QuicLossRecovery.SentTail(false, 1, true));
        loss.OnTimeout(Now);

        Assert.IsTrue(loss.Pending.Count > 0, "a probe resent the oldest packet");
        foreach (QuicRetransmit probe in loss.Pending)
        {
            Assert.IsFalse(probe.ReleaseAfterSeal, "a probe must not release a copy the flight still names");
        }
    }

    [TestMethod]
    public void AnUnownedPayloadStaysWithItsCaller()
    {
        var buffers = new QuicBufferCache();
        var loss = new QuicLossRecovery(new QuicNewReno(), buffers);
        byte[] payload = [0x01];
        DateTimeOffset staged = Now + TimeSpan.FromMilliseconds(300);
        loss.OnPacketSent(QuicPacketKind.OneRtt, 0, 1200, Now, payload);
        for (ulong number = 1; number < 4; number++)
        {
            loss.OnPacketSent(QuicPacketKind.OneRtt, number, 1200, staged, payload);
        }

        Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, 3, TimeSpan.Zero, Range(0), 1, staged));
        Assert.AreEqual(1, loss.Pending.Count);
        Assert.IsFalse(loss.Pending[0].ReleaseAfterSeal, "an unpooled payload is the caller's and stays with it");
        CollectionAssert.AreEqual(new byte[] { 0x01 }, loss.Pending[0].Payload);
    }

    [TestMethod]
    public void AnAcknowledgedPooledCopyGoesBackImmediately()
    {
        var buffers = new QuicBufferCache();
        var loss = new QuicLossRecovery(new QuicNewReno(), buffers);
        byte[] copy = buffers.Rent(64);
        copy[0] = 0x08;
        int cachedBefore = buffers.CountForTest;
        loss.OnPacketSent(QuicPacketKind.OneRtt, 0, 1200, Now, copy, new QuicLossRecovery.SentTail(false, 1, true));

        Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, 0, TimeSpan.Zero, Range(0), 1, Now));
        Assert.AreEqual(0, loss.Pending.Count);
        Assert.IsTrue(buffers.CountForTest > cachedBefore, "an acknowledged slab copy is back in the slab");
    }

    private static QuicAckRange[] Range(ulong length) => [new QuicAckRange { Length = length }];
}
