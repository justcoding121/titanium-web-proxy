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
        loss.OnPacketSent(QuicPacketKind.OneRtt, 0, 1200, Now, Spans(payload));
        loss.OnPacketSent(QuicPacketKind.OneRtt, 1, 1200, Now, Spans(payload));
        loss.OnPacketSent(QuicPacketKind.OneRtt, 2, 1200, Now, Spans(payload));
        var ranges = new QuicAckRange[1];
        ranges[0] = new QuicAckRange { Length = 0 };
        Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, 2, TimeSpan.Zero, ranges, 1, Now));
        Assert.AreEqual(0, loss.DeclaredLost);
        Assert.AreEqual(2, loss.InFlight);
        Assert.IsTrue(controller.CongestionWindow > controller.MinimumWindow);
    }

    [TestMethod]
    public void ALossCutsTheWindowFromTheFlightBeforeTheAcknowledgement()
    {
        var controller = new QuicCubic();
        var loss = new QuicLossRecovery(controller);
        byte[] payload = [0x01];
        const int packets = 10;
        for (ulong number = 0; number < packets; number++)
        {
            loss.OnPacketSent(QuicPacketKind.OneRtt, number, 1200, Now, Spans(payload));
        }

        // The peer is missing packet 0 only, and one acknowledgement covers all the others.
        var ranges = new QuicAckRange[1];
        ranges[0] = new QuicAckRange { Length = packets - 2 };
        DateTimeOffset now = Now + TimeSpan.FromMilliseconds(5);
        Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, packets - 1, TimeSpan.Zero, ranges, 1, now));

        Assert.AreEqual(1, loss.DeclaredLost);
        Assert.AreEqual(0L, controller.BytesInFlight);
        Assert.AreEqual(packets * 1200 * 7 / 10, controller.CongestionWindow);
    }

    [TestMethod]
    public void PersistentCongestionShrinksTheWindow()
    {
        var controller = new QuicNewReno();
        var loss = new QuicLossRecovery(controller);
        byte[] payload = [0x01];
        loss.OnPacketSent(QuicPacketKind.OneRtt, 0, 1200, Now, Spans(payload));
        var ranges = new QuicAckRange[1];
        ranges[0] = new QuicAckRange { Length = 0 };
        DateTimeOffset sample = Now + TimeSpan.FromMilliseconds(50);
        Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, 0, TimeSpan.Zero, ranges, 1, sample));

        DateTimeOffset first = sample + TimeSpan.FromMilliseconds(10);
        DateTimeOffset later = first + TimeSpan.FromSeconds(10);
        loss.OnPacketSent(QuicPacketKind.OneRtt, 1, 1200, first, Spans(payload));
        for (ulong number = 2; number <= 5; number++)
        {
            loss.OnPacketSent(QuicPacketKind.OneRtt, number, 1200, later, Spans(payload));
        }

        Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, 5, TimeSpan.Zero, ranges, 1, later));
        Assert.IsTrue(loss.DeclaredLost >= 2);
        // The window falls to the minimum, then the one packet this acknowledgement covers grows it again (RFC 9002 B.5).
        Assert.AreEqual(controller.MinimumWindow + 1200, controller.CongestionWindow);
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


    [TestMethod]
    public void AnUnusedWindowDoesNotGrowOverManyRoundTrips()
    {
        foreach (ICongestionController controller in Controllers())
        {
            var loss = new QuicLossRecovery(controller);
            DateTimeOffset clock = Now;
            ulong number = 0;
            for (int round = 0; round < 1000; round++)
            {
                long flight = Math.Min(controller.CongestionWindow, QuicFlow.OneRttFlightCap);
                SendRound(loss, flight, clock, ref number, out DateTimeOffset ackedAt);
                clock = ackedAt + TimeSpan.FromMilliseconds(10);
            }

            Assert.IsTrue(controller.CongestionWindow <= 512 * 1024, controller.GetType().Name + " window " + controller.CongestionWindow);
            Assert.IsTrue(controller.CongestionWindow > 256 * 1024, controller.GetType().Name + " window did not grow at all");
        }
    }

    [TestMethod]
    public void AfterALossTheWindowDoesNotSnapBackInOneHundredMilliseconds()
    {
        foreach (ICongestionController controller in Controllers())
        {
            var loss = new QuicLossRecovery(controller);
            DateTimeOffset clock = Now;
            ulong number = 0;
            for (int round = 0; round < 270; round++)
            {
                long flight = Math.Min(controller.CongestionWindow, QuicFlow.OneRttFlightCap);
                SendRound(loss, flight, clock, ref number, out DateTimeOffset ackedAt);
                clock = ackedAt + TimeSpan.FromMilliseconds(1);
            }

            long oldWindow = Math.Min(controller.CongestionWindow, 2L * QuicFlow.OneRttFlightCap);
            Assert.IsTrue(oldWindow > 256 * 1024);
            const int packet = 1024;
            int count = QuicFlow.OneRttFlightCap / packet;
            DateTimeOffset sentAt = clock;
            ulong first = number;
            for (int i = 0; i < count; i++)
            {
                loss.OnPacketSent(QuicPacketKind.OneRtt, number++, packet, sentAt, Payload());
            }

            const int hole = 5;
            var ranges = new QuicAckRange[2];
            ranges[0] = new QuicAckRange { Length = (ulong)(count - hole - 2) };
            ranges[1] = new QuicAckRange { Gap = 0, Length = (ulong)(hole - 1) };
            DateTimeOffset lossAt = sentAt + TimeSpan.FromMilliseconds(1);
            Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, first + (ulong)(count - 1), TimeSpan.Zero, ranges, 2, lossAt));
            Assert.AreEqual(1, loss.DeclaredLost);
            Assert.IsTrue(controller.CongestionWindow < oldWindow);

            clock = lossAt + TimeSpan.FromMilliseconds(1);
            while (clock - lossAt < TimeSpan.FromMilliseconds(100))
            {
                long flight = Math.Min(controller.CongestionWindow, QuicFlow.OneRttFlightCap);
                SendRound(loss, flight, clock, ref number, out DateTimeOffset ackedAt);
                clock = ackedAt;
            }

            Assert.IsTrue(controller.CongestionWindow < oldWindow, controller.GetType().Name + " window " + controller.CongestionWindow + " old " + oldWindow);
        }
    }

    [TestMethod]
    public void AFilledWindowStillDoublesEachRoundTripInSlowStart()
    {
        foreach (ICongestionController controller in Controllers())
        {
            var loss = new QuicLossRecovery(controller);
            DateTimeOffset clock = Now;
            ulong number = 0;
            long previous = controller.CongestionWindow;
            for (int round = 0; round < 5; round++)
            {
                SendRound(loss, previous, clock, ref number, out DateTimeOffset ackedAt);
                clock = ackedAt + TimeSpan.FromMilliseconds(10);
                Assert.AreEqual(previous * 2, controller.CongestionWindow, controller.GetType().Name + " round " + round);
                previous = controller.CongestionWindow;
            }
        }
    }

    [TestMethod]
    public void AnIdleConnectionSendingOneSmallPacketPerRoundTripDoesNotGrow()
    {
        foreach (ICongestionController controller in Controllers())
        {
            var loss = new QuicLossRecovery(controller);
            DateTimeOffset clock = Now;
            ulong number = 0;
            for (int round = 0; round < 200; round++)
            {
                loss.OnPacketSent(QuicPacketKind.OneRtt, number, 100, clock, Payload());
                var ranges = new QuicAckRange[1];
                ranges[0] = new QuicAckRange { Length = 0 };
                DateTimeOffset ackedAt = clock + TimeSpan.FromMilliseconds(10);
                Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, number, TimeSpan.Zero, ranges, 1, ackedAt));
                number++;
                clock = ackedAt + TimeSpan.FromMilliseconds(10);
            }

            Assert.AreEqual(12000, controller.CongestionWindow, controller.GetType().Name);
        }
    }

    [TestMethod]
    public void SeveralAcknowledgementPiecesInOneRoundTripDoNotStopSlowStart()
    {
        foreach (ICongestionController controller in Controllers())
        {
            var loss = new QuicLossRecovery(controller);
            DateTimeOffset clock = Now;
            ulong number = 0;
            SendRoundInPieces(loss, 12000, clock, ref number, out DateTimeOffset firstAcked);
            Assert.AreEqual(24000, controller.CongestionWindow, controller.GetType().Name + " first round");
            clock = firstAcked + TimeSpan.FromMilliseconds(20);
            SendRoundInPieces(loss, 24000, clock, ref number, out _);
            Assert.AreEqual(48000, controller.CongestionWindow, controller.GetType().Name + " second round");
        }
    }

    private static ICongestionController[] Controllers() => [new QuicNewReno(), new QuicCubic()];

    private static QuicPlaintextSpans Payload() => QuicPlaintextSpans.FromCopy([0x01], 1, pooled: false);

    private static void SendRound(QuicLossRecovery loss, long bytes, DateTimeOffset sentAt, ref ulong number, out DateTimeOffset ackedAt)
    {
        const int packet = 1024;
        long remaining = bytes;
        var numbers = new System.Collections.Generic.List<ulong>();
        while (remaining > 0)
        {
            int size = (int)Math.Min(remaining, packet);
            loss.OnPacketSent(QuicPacketKind.OneRtt, number, size, sentAt, Payload());
            numbers.Add(number);
            number++;
            remaining -= size;
        }

        Assert.IsTrue(numbers.Count > 0);
        DateTimeOffset ackAt = sentAt + TimeSpan.FromMilliseconds(1);
        foreach (ulong packetNumber in numbers)
        {
            var ranges = new QuicAckRange[1];
            ranges[0] = new QuicAckRange { Length = 0 };
            Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, packetNumber, TimeSpan.Zero, ranges, 1, ackAt));
        }

        ackedAt = ackAt;
    }

    private static void SendRoundInPieces(QuicLossRecovery loss, int bytes, DateTimeOffset sentAt, ref ulong number, out DateTimeOffset lastAck)
    {
        const int packet = 1200;
        int count = bytes / packet;
        ulong first = number;
        for (int i = 0; i < count; i++)
        {
            loss.OnPacketSent(QuicPacketKind.OneRtt, number++, packet, sentAt, Payload());
        }

        DateTimeOffset ackAt = sentAt + TimeSpan.FromMilliseconds(1);
        Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, first, TimeSpan.Zero, Ranges(0), 1, ackAt));
        ackAt += TimeSpan.FromMilliseconds(1);
        Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, first + 4, TimeSpan.Zero, Ranges(3), 1, ackAt));
        ackAt += TimeSpan.FromMilliseconds(1);
        Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, first + (ulong)(count - 1), TimeSpan.Zero, Ranges((ulong)(count - 6)), 1, ackAt));
        lastAck = ackAt;
    }

    private static QuicAckRange[] Ranges(ulong length) => [new QuicAckRange { Length = length }];

    private static QuicPlaintextSpans Spans(byte[] payload) => QuicPlaintextSpans.FromCopy(payload, payload.Length, pooled: false);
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
