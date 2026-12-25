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
    public void AnAcknowledgedAckOnlyPacketDoesNotLoseEarlierData()
    {
        var loss = new QuicLossRecovery(new QuicNewReno());
        for (ulong number = 1; number <= 10; number++)
        {
            loss.OnPacketSent(QuicPacketKind.OneRtt, number, 1200, Now, Spans([0x01]));
        }

        loss.OnPacketSent(QuicPacketKind.OneRtt, 20, 0, Now, null);
        var ranges = new QuicAckRange[2];
        ranges[0] = new QuicAckRange { Length = 0 };
        ranges[1] = new QuicAckRange { Gap = 17, Length = 0 };
        Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, 20, TimeSpan.Zero, ranges, 2, Now));
        Assert.AreEqual(0, loss.DeclaredLost);
        Assert.AreEqual(9, loss.InFlight);
    }

    [TestMethod]
    public void DataSentAfterAnAckOnlyPacketIsNotLostByItsHigherNumber()
    {
        var loss = new QuicLossRecovery(new QuicNewReno());
        loss.OnPacketSent(QuicPacketKind.OneRtt, 20, 0, Now, null);
        for (ulong number = 1; number <= 10; number++)
        {
            loss.OnPacketSent(QuicPacketKind.OneRtt, number, 1200, Now, Spans([0x01]));
        }

        var ranges = new QuicAckRange[2];
        ranges[0] = new QuicAckRange { Length = 0 };
        ranges[1] = new QuicAckRange { Gap = 13, Length = 4 };
        Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, 20, TimeSpan.Zero, ranges, 2, Now));
        Assert.AreEqual(0, loss.DeclaredLost);
        Assert.AreEqual(5, loss.InFlight);
    }

    [TestMethod]
    public void ARealGapDeclaresTheMissingPacketsLostExactlyOnce()
    {
        var loss = new QuicLossRecovery(new QuicNewReno());
        for (ulong number = 1; number <= 10; number++)
        {
            loss.OnPacketSent(QuicPacketKind.OneRtt, number, 1200, Now, Spans([0x01]));
        }

        var ranges = new QuicAckRange[2];
        ranges[0] = new QuicAckRange { Length = 5 };
        ranges[1] = new QuicAckRange { Gap = 2, Length = 0 };
        Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, 10, TimeSpan.Zero, ranges, 2, Now));
        Assert.AreEqual(3, loss.DeclaredLost);
        Assert.AreEqual(0, loss.InFlight);
        Assert.AreEqual(3, loss.Pending.Count);

        Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, 10, TimeSpan.Zero, ranges, 2, Now));
        Assert.AreEqual(3, loss.DeclaredLost);
    }

    [TestMethod]
    public void ThePacketThresholdCountsLaterSendOrder()
    {
        var two = new QuicLossRecovery(new QuicNewReno());
        for (ulong number = 1; number <= 4; number++)
        {
            two.OnPacketSent(QuicPacketKind.OneRtt, number, 1200, Now, Spans([0x01]));
        }

        var twoRanges = new QuicAckRange[1];
        twoRanges[0] = new QuicAckRange { Length = 1 };
        Assert.IsTrue(two.OnAck(QuicPacketKind.OneRtt, 3, TimeSpan.Zero, twoRanges, 1, Now));
        Assert.AreEqual(0, two.DeclaredLost);

        var three = new QuicLossRecovery(new QuicNewReno());
        for (ulong number = 1; number <= 4; number++)
        {
            three.OnPacketSent(QuicPacketKind.OneRtt, number, 1200, Now, Spans([0x01]));
        }

        var threeRanges = new QuicAckRange[1];
        threeRanges[0] = new QuicAckRange { Length = 2 };
        Assert.IsTrue(three.OnAck(QuicPacketKind.OneRtt, 4, TimeSpan.Zero, threeRanges, 1, Now));
        Assert.AreEqual(1, three.DeclaredLost);
    }

    [TestMethod]
    public void ALostPacketFollowedOnlyByAnAckOnlyPacketIsStillFound()
    {
        var timed = new QuicLossRecovery(new QuicNewReno());
        timed.OnPacketSent(QuicPacketKind.OneRtt, 1, 1200, Now, Spans([0x01]));
        timed.OnPacketSent(QuicPacketKind.OneRtt, 2, 1200, Now, Spans([0x01]));
        timed.OnPacketSent(QuicPacketKind.OneRtt, 20, 0, Now, null);
        var ranges = new QuicAckRange[2];
        ranges[0] = new QuicAckRange { Length = 0 };
        ranges[1] = new QuicAckRange { Gap = 17, Length = 0 };
        Assert.IsTrue(timed.OnAck(QuicPacketKind.OneRtt, 20, TimeSpan.Zero, ranges, 2, Now + TimeSpan.FromSeconds(1)));
        Assert.AreEqual(1, timed.DeclaredLost);

        var probed = new QuicLossRecovery(new QuicNewReno());
        probed.OnPacketSent(QuicPacketKind.OneRtt, 1, 1200, Now, Spans([0x01]));
        probed.OnPacketSent(QuicPacketKind.OneRtt, 20, 0, Now, null);
        probed.OnTimeout(Now + TimeSpan.FromSeconds(1));
        Assert.AreEqual(1, probed.Pending.Count);
    }

    [TestMethod]
    public void StagedDataAfterAnAckOnlyPacketIsNotLostByTheAcknowledgedHighNumber()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true));
        server.StartServer(ServerId, certificate, Parameters(client: false));
        byte[] buffer = new byte[16384];
        for (int i = 0; i < 80; i++)
        {
            int count = client.PollTransmit(Now, buffer, out PathInfo path);
            if (count > 0)
            {
                server.HandleDatagram(Now, buffer.AsSpan(0, count), path);
            }

            count = server.PollTransmit(Now, buffer, out path);
            if (count > 0)
            {
                client.HandleDatagram(Now, buffer.AsSpan(0, count), path);
            }
        }

        Assert.IsTrue(client.HandshakeComplete);
        Assert.IsTrue(server.HandshakeComplete);

        const ulong First = 1000;
        ulong next = First;
        int prefill = 0;
        while (client.BytesInFlight + 1200 <= client.CongestionWindow)
        {
            Assert.IsTrue(TransmitStage.Send(client, Path, new byte[1200], track: true, kind: QuicPacketKind.OneRtt, number: next++, payload: Spans([0x01])));
            Assert.IsTrue(client.PollTransmit(Now, buffer, out _) > 0);
            prefill++;
        }

        Assert.IsTrue(prefill >= 4);
        const int NewData = 8;
        for (int i = 0; i < NewData; i++)
        {
            Assert.IsTrue(TransmitStage.Send(client, Path, new byte[1200], track: true, kind: QuicPacketKind.OneRtt, number: next++, payload: Spans([0x01])));
        }

        ulong ackOnly = next++;
        Assert.IsTrue(TransmitStage.Send(client, Path, new byte[40], track: true, kind: QuicPacketKind.OneRtt, number: ackOnly, payload: Spans([0x01]), exempt: true));
        Assert.AreEqual(40, client.PollTransmit(Now, buffer, out _));
        Assert.AreEqual(ackOnly, client.LastSentApplication);

        var prefillAck = new QuicAckRange[2];
        prefillAck[0] = new QuicAckRange { Length = 0 };
        prefillAck[1] = new QuicAckRange { Gap = ackOnly - (First + (ulong)prefill - 1) - 2, Length = (ulong)prefill - 1 };
        Acknowledge(client, ackOnly, prefillAck, Now);

        for (int i = 0; i < NewData; i++)
        {
            Assert.IsTrue(client.PollTransmit(Now, buffer, out _) > 0);
        }

        Assert.AreEqual(NewData * 1200L, client.BytesInFlight);
        long windowBefore = client.CongestionWindow;
        ulong firstData = ackOnly - NewData;
        var dataAck = new QuicAckRange[2];
        dataAck[0] = new QuicAckRange { Length = 0 };
        dataAck[1] = new QuicAckRange { Gap = ackOnly - (firstData + 2) - 2, Length = 2 };
        Acknowledge(client, ackOnly, dataAck, Now);

        Assert.AreEqual(0, client.DeclaredLost);
        Assert.AreEqual((NewData - 3) * 1200L, client.BytesInFlight);
        Assert.IsTrue(client.CongestionWindow >= windowBefore, "the high acknowledgement cut the congestion window");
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


    private static QuicPlaintextSpans Spans(byte[] payload) => QuicPlaintextSpans.FromCopy(payload, payload.Length, pooled: false);

    private static void Acknowledge(QuicConnectionCore core, ulong largest, QuicAckRange[] ranges, DateTimeOffset now)
    {
        Span<byte> frame = stackalloc byte[128];
        var ack = new QuicFrame
        {
            Kind = QuicFrameKind.Ack,
            LargestAcknowledged = largest,
            AckRangeCount = ranges.Length,
        };
        int written = QuicFrameWriter.Write(in ack, ranges, frame);
        Assert.IsTrue(written > 0);
        core.ObserveTime(now);
        core.InjectApplicationPayload(frame[..written]);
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
