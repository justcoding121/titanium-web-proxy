using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicLossTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly PathInfo Path = new([10, 0, 0, 1], 443, [10, 0, 0, 2], 50000);

    private static readonly byte[] ClientId = [0xC1, 0xC1, 0xC1, 0xC1];

    private static readonly byte[] ServerId = [0x51, 0x51, 0x51, 0x51];

    [TestMethod]
    public void ADroppedPacketIsRetransmitted()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true));
        server.StartServer(ServerId, certificate, Parameters(client: false));
        byte[] buffer = new byte[16384];
        Assert.IsTrue(client.PollTransmit(Now, buffer, out _) > 0);
        TimeSpan timeout = ProbeTimeout();
        Assert.AreEqual(Now + timeout, client.NextTimeout());
        Assert.IsFalse(client.HandleTimeout(Now + timeout - TimeSpan.FromMilliseconds(1)));
        Assert.IsTrue(client.HandleTimeout(Now + timeout));
        Assert.IsTrue(client.PollTransmit(Now + timeout, buffer, out _) > 0);
    }

    [TestMethod]
    public void AReorderedPacketIsNotDeclaredLost()
    {
        var controller = new QuicNewReno();
        var loss = new QuicLossRecovery(controller);
        byte[] payload = [0x01];
        loss.OnPacketSent(QuicPacketKind.OneRtt, 0, 1200, Now, payload);
        loss.OnPacketSent(QuicPacketKind.OneRtt, 1, 1200, Now, payload);
        loss.OnPacketSent(QuicPacketKind.OneRtt, 2, 1200, Now, payload);
        var ranges = new QuicAckRange[1];
        ranges[0] = new QuicAckRange { Length = 0 };
        Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, 2, TimeSpan.Zero, ranges, 1, Now));
        Assert.AreEqual(0, loss.DeclaredLost);
        Assert.AreEqual(2, loss.InFlight);
        Assert.IsTrue(controller.CongestionWindow > controller.MinimumWindow);
    }

    [TestMethod]
    public void PersistentCongestionShrinksTheWindow()
    {
        var controller = new QuicNewReno();
        var loss = new QuicLossRecovery(controller);
        byte[] payload = [0x01];
        loss.OnPacketSent(QuicPacketKind.OneRtt, 0, 1200, Now, payload);
        var ranges = new QuicAckRange[1];
        ranges[0] = new QuicAckRange { Length = 0 };
        DateTimeOffset sample = Now + TimeSpan.FromMilliseconds(50);
        Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, 0, TimeSpan.Zero, ranges, 1, sample));

        // Three packets sent together, three more a persistent period later, and then only the newest is acknowledged.
        // RFC 9002 section 7.6.2 collapses the window when a run of packets separated by more than the persistent period
        // is declared lost with no acknowledgement arriving between them.
        DateTimeOffset first = sample + TimeSpan.FromMilliseconds(10);
        DateTimeOffset middle = first + TimeSpan.FromSeconds(10);
        DateTimeOffset last = middle + TimeSpan.FromSeconds(10);
        for (ulong number = 1; number <= 3; number++)
        {
            loss.OnPacketSent(QuicPacketKind.OneRtt, number, 1200, first, payload);
        }

        for (ulong number = 4; number <= 6; number++)
        {
            loss.OnPacketSent(QuicPacketKind.OneRtt, number, 1200, middle, payload);
        }

        loss.OnPacketSent(QuicPacketKind.OneRtt, 7, 1200, last, payload);

        Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, 7, TimeSpan.Zero, ranges, 1, last));
        Assert.AreEqual(6, loss.DeclaredLost);
        Assert.AreEqual(controller.MinimumWindow, controller.CongestionWindow);
    }

    [TestMethod]
    public void PersistentCongestionNeedsThreeLostPackets()
    {
        var controller = new QuicNewReno();
        var loss = new QuicLossRecovery(controller);
        byte[] payload = [0x01];
        loss.OnPacketSent(QuicPacketKind.OneRtt, 0, 1200, Now, payload);
        var ranges = new QuicAckRange[1];
        ranges[0] = new QuicAckRange { Length = 0 };
        DateTimeOffset sample = Now + TimeSpan.FromMilliseconds(50);
        Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, 0, TimeSpan.Zero, ranges, 1, sample));

        // Two lost packets separated by far more than the persistent period. Two is the RFC floor for a period that has
        // no acknowledgement in it; this endpoint requires three, so a shallow reordering burst cannot collapse the
        // window to the minimum.
        DateTimeOffset first = sample + TimeSpan.FromMilliseconds(10);
        DateTimeOffset last = first + TimeSpan.FromSeconds(10);
        loss.OnPacketSent(QuicPacketKind.OneRtt, 1, 1200, first, payload);
        loss.OnPacketSent(QuicPacketKind.OneRtt, 2, 1200, first, payload);
        loss.OnPacketSent(QuicPacketKind.OneRtt, 3, 1200, last, payload);

        Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, 3, TimeSpan.Zero, ranges, 1, last));
        Assert.AreEqual(2, loss.DeclaredLost);
        Assert.AreNotEqual(controller.MinimumWindow, controller.CongestionWindow,
            "two lost packets do not collapse the window to the minimum");
    }

    [TestMethod]
    public void PersistentCongestionNeedsAGapInAcknowledgements()
    {
        var controller = new QuicNewReno();
        var loss = new QuicLossRecovery(controller);
        byte[] payload = [0x01];
        loss.OnPacketSent(QuicPacketKind.OneRtt, 0, 100, Now, payload);
        var ranges = new QuicAckRange[1];
        ranges[0] = new QuicAckRange { Length = 0 };
        DateTimeOffset sample = Now + TimeSpan.FromMilliseconds(50);
        Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, 0, TimeSpan.Zero, ranges, 1, sample));

        // Packets 1, 2 and 4 are lost across a span far wider than the persistent period, but packet 3 was sent inside that
        // span and acknowledged, so the path was carrying traffic through the period and it is not persistent congestion
        // however wide the span looks.
        DateTimeOffset first = sample + TimeSpan.FromMilliseconds(10);
        DateTimeOffset middle = first + TimeSpan.FromSeconds(5);
        DateTimeOffset mid2 = middle + TimeSpan.FromSeconds(5);
        DateTimeOffset last = mid2 + TimeSpan.FromSeconds(10);
        loss.OnPacketSent(QuicPacketKind.OneRtt, 1, 1200, first, payload);
        loss.OnPacketSent(QuicPacketKind.OneRtt, 2, 1200, first, payload);
        loss.OnPacketSent(QuicPacketKind.OneRtt, 3, 1200, middle, payload);
        loss.OnPacketSent(QuicPacketKind.OneRtt, 4, 1200, mid2, payload);
        for (ulong number = 5; number <= 7; number++)
        {
            loss.OnPacketSent(QuicPacketKind.OneRtt, number, 1200, last, payload);
        }

        // ACK 7 and 3, leaving 1, 2, 4, 5 and 6. The acknowledged 3 is the arrival inside the span.
        QuicAckRange[] both =
        [
            new QuicAckRange { Length = 0 },
            new QuicAckRange { Gap = 2, Length = 0 },
        ];
        Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, 7, TimeSpan.Zero, both, both.Length, last));
        Assert.AreEqual(3, loss.DeclaredLost);
        Assert.AreNotEqual(controller.MinimumWindow, controller.CongestionWindow,
            "an acknowledgement inside the span keeps the period from being persistent");
    }

    [TestMethod]
    public void ThePeerAckDelayWidensTheProbeTimeout()
    {
        var loss = new QuicLossRecovery(new QuicNewReno());
        loss.HandshakeConfirmed = true;
        TimeSpan advertiseDefault = loss.CurrentProbeTimeout();
        loss.PeerMaxAckDelay = TimeSpan.FromMilliseconds(2);
        Assert.AreEqual(TimeSpan.FromMilliseconds(23), advertiseDefault - loss.CurrentProbeTimeout(),
            "the peer's own max_ack_delay replaces the 25 ms default");

        // A peer that acknowledges immediately is probed sooner, which is what removes the round trip of stall a lossy
        // path pays when every timeout carries a delay the peer never uses.
        loss.PeerMaxAckDelay = TimeSpan.Zero;
        Assert.AreEqual(advertiseDefault - TimeSpan.FromMilliseconds(25), loss.CurrentProbeTimeout());
    }

    [TestMethod]
    public void TheCountThresholdWaitsHalfTheLossDelay()
    {
        byte[] payload = [0x01];
        var loss = new QuicLossRecovery(new QuicNewReno());
        for (ulong number = 0; number < 4; number++)
        {
            loss.OnPacketSent(QuicPacketKind.OneRtt, number, 1200, Now, payload);
        }

        var ack = new QuicAckRange[1];
        ack[0] = new QuicAckRange { Length = 0 };

        // Packets 0..2 are three numbers behind the acknowledgement and would be declared lost on the count alone. They
        // were sent at the same instant as packet 3, so the count is a reordering, not a loss: the packet threshold now
        // also waits half the loss delay.
        Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, 3, TimeSpan.Zero, ack, 1, Now));
        Assert.AreEqual(0, loss.DeclaredLost);
        Assert.AreEqual(3, loss.InFlight);
        Assert.IsNotNull(loss.Timeout);

        // Half the loss delay later two more packets leave and the newer of them is acknowledged. The count still holds and
        // the three original packets have now been out of flight long enough, so all three are declared lost.
        TimeSpan halfDelay = loss.Timeout!.Value - Now;
        DateTimeOffset later = Now + halfDelay;
        loss.OnPacketSent(QuicPacketKind.OneRtt, 4, 1200, later, payload);
        loss.OnPacketSent(QuicPacketKind.OneRtt, 5, 1200, later, payload);
        Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, 5, TimeSpan.Zero, ack, 1, later));
        Assert.AreEqual(3, loss.DeclaredLost);
    }

    [TestMethod]
    public void AnAckOfAnUnsentPacketCloses()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true));
        server.StartServer(ServerId, certificate, Parameters(client: false));
        byte[] frame = new byte[32];
        var ranges = new QuicAckRange[1];
        ranges[0] = new QuicAckRange { Length = 0 };
        var ack = new QuicFrame
        {
            Kind = QuicFrameKind.Ack,
            LargestAcknowledged = 5,
            AckRangeCount = 1,
        };
        int framed = QuicFrameWriter.Write(in ack, ranges, frame);
        using var send = QuicPacketProtector.FromInitial(ServerId, client: false);
        byte[] packet = new byte[1500];
        int written = QuicPackets.SealLong(packet, QuicPacketKind.Initial, new QuicPackets.LongHeaderIds(ClientId, ServerId, default), 0, frame.AsSpan(0, framed), send, 1200);
        Assert.IsTrue(written > 0);
        client.HandleDatagram(Now, packet.AsSpan(0, written), Path);
        Assert.IsTrue(client.IsClosed);
        Assert.AreEqual(QuicFrameReader.ProtocolViolation, client.CloseError);
    }

    private static TimeSpan ProbeTimeout()
    {
        long rtt = QuicLossRecovery.InitialRtt.Ticks;
        long variance = Math.Max(4 * (rtt / 2), QuicLossRecovery.Granularity.Ticks);
        return TimeSpan.FromTicks(rtt + variance);
    }

    private static byte[] Parameters(bool client)
    {
        var parameters = new QuicTransportParameters
        {
            InitialSourceConnectionId = client ? ClientId : ServerId,
        };
        if (!client)
        {
            parameters.OriginalDestinationConnectionId = ServerId;
        }

        byte[] buffer = new byte[256];
        int written = QuicTransportParametersCodec.Write(parameters, buffer);
        return buffer[..written];
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}
