using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicAckDelayTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly PathInfo Path = new([10, 0, 0, 1], 443, [10, 0, 0, 2], 50000);

    private static readonly byte[] ClientId = [0xC1, 0xC1, 0xC1, 0xC1];

    private static readonly byte[] ServerId = [0x51, 0x51, 0x51, 0x51];

    private static readonly byte[] Body = new byte[100];

    [TestMethod]
    public void AFirstPacketIsHeldAndASecondIsAcknowledgedAtOnce()
    {
        (QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate) = Connected();
        using (client)
        using (server)
        using (certificate)
        {
            Deliver(client, server, Now, Send(client));
            Assert.AreEqual(0, Poll(server, Now).Count, "one packet waits for the delay");
            Assert.AreEqual(Now + QuicLossRecovery.MaxAckDelay, server.AckDeadline);

            Deliver(client, server, Now, Send(client));
            List<byte[]> acknowledgement = Poll(server, Now);
            Assert.AreEqual(1, acknowledgement.Count, "the second packet is acknowledged at once");
            Assert.IsNull(server.AckDeadline);
            Handle(client, Now, acknowledgement[0]);
            Assert.AreEqual(0, client.BytesInFlight);
        }
    }

    [TestMethod]
    public void ALonePacketIsAcknowledgedWhenTheDelayRunsOut()
    {
        (QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate) = Connected();
        using (client)
        using (server)
        using (certificate)
        {
            Deliver(client, server, Now, Send(client));
            Assert.AreEqual(Now + QuicLossRecovery.MaxAckDelay, server.NextTimeout());

            DateTimeOffset early = Now + QuicLossRecovery.MaxAckDelay - TimeSpan.FromMilliseconds(1);
            server.HandleTimeout(early);
            Assert.AreEqual(0, Poll(server, early).Count);

            DateTimeOffset due = Now + QuicLossRecovery.MaxAckDelay;
            server.HandleTimeout(due);
            List<byte[]> acknowledgement = Poll(server, due);
            Assert.AreEqual(1, acknowledgement.Count);
            Assert.IsNull(server.AckDeadline);
            Handle(client, due, acknowledgement[0]);
            Assert.AreEqual(0, client.BytesInFlight);
        }
    }

    [TestMethod]
    public void AnAcknowledgementRidesInTheNextStreamPacket()
    {
        (QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate) = Connected();
        using (client)
        using (server)
        using (certificate)
        {
            Deliver(client, server, Now, Send(client));
            Assert.AreEqual(Body.Length, server.SendStream(0, Body));
            List<byte[]> reply = Poll(server, Now);
            Assert.AreEqual(1, reply.Count, "the echo carries the acknowledgement");
            Assert.IsNull(server.AckDeadline);
            Handle(client, Now, reply[0]);
            Assert.AreEqual(0, client.BytesInFlight, "the client's packet was acknowledged by the echo");
            Assert.AreEqual(Body.Length, client.ReceivedStream.Length);
            Assert.AreEqual(0, Poll(server, Now).Count);
        }
    }

    [TestMethod]
    public void AnOutOfOrderPacketIsAcknowledgedAtOnce()
    {
        (QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate) = Connected();
        using (client)
        using (server)
        using (certificate)
        {
            byte[] first = Send(client);
            byte[] second = Send(client);
            byte[] third = Send(client);
            Assert.IsNotNull(second);
            Handle(server, Now, first);
            Assert.AreEqual(0, Poll(server, Now).Count);
            Handle(server, Now, third);
            Assert.AreEqual(1, Poll(server, Now).Count, "a gap in the packet numbers is acknowledged at once");
        }
    }

    [TestMethod]
    public void TheAcknowledgementReportsHowLongTheLargestPacketWaited()
    {
        (QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate) = Connected();
        using (client)
        using (server)
        using (certificate)
        {
            Deliver(client, server, Now, Send(client));
            DateTimeOffset later = Now + TimeSpan.FromMilliseconds(20);
            server.ObserveTime(later);
            Assert.AreEqual(Body.Length, server.SendStream(0, Body));
            List<byte[]> reply = Poll(server, later);
            Assert.AreEqual(1, reply.Count);
            Handle(client, later, reply[0]);
            Assert.AreEqual(0, client.BytesInFlight);
            Assert.IsTrue(client.SmoothedRtt < TimeSpan.FromMilliseconds(1), "the 20 ms hold is not counted as round trip time, got " + client.SmoothedRtt);
        }
    }

    private static byte[] Send(QuicConnectionCore sender)
    {
        Assert.AreEqual(Body.Length, sender.SendStream(0, Body));
        return Poll(sender, Now)[0];
    }

    private static List<byte[]> Poll(QuicConnectionCore core, DateTimeOffset at)
    {
        var datagrams = new List<byte[]>();
        byte[] buffer = new byte[16384];
        int count;
        while ((count = core.PollTransmit(at, buffer, out _)) > 0)
        {
            datagrams.Add(buffer.AsSpan(0, count).ToArray());
        }

        return datagrams;
    }

    private static void Handle(QuicConnectionCore receiver, DateTimeOffset at, byte[] datagram)
    {
        receiver.HandleDatagram(at, datagram, Path);
    }

    private static void Deliver(QuicConnectionCore sender, QuicConnectionCore receiver, DateTimeOffset at, byte[] datagram)
    {
        Assert.IsNotNull(sender);
        Handle(receiver, at, datagram);
    }

    private static (QuicConnectionCore Client, QuicConnectionCore Server, X509Certificate2 Certificate) Connected()
    {
        X509Certificate2 certificate = Certificate();
        var client = new QuicConnectionCore();
        var server = new QuicConnectionCore();
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true));
        server.StartServer(ServerId, certificate, Parameters(client: false));
        byte[] buffer = new byte[16384];
        for (int i = 0; i < 16; i++)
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

        Assert.IsTrue(client.HandshakeComplete && server.HandshakeComplete);

        // Settle whatever the handshake left staged, so each test starts from an idle pair.
        for (int round = 0; round < 8; round++)
        {
            foreach (byte[] datagram in Poll(client, Now))
            {
                server.HandleDatagram(Now, datagram, Path);
            }

            foreach (byte[] datagram in Poll(server, Now))
            {
                client.HandleDatagram(Now, datagram, Path);
            }
        }

        server.HandleTimeout(Now + QuicLossRecovery.MaxAckDelay);
        foreach (byte[] datagram in Poll(server, Now + QuicLossRecovery.MaxAckDelay))
        {
            client.HandleDatagram(Now + QuicLossRecovery.MaxAckDelay, datagram, Path);
        }

        return (client, server, certificate);
    }

    private static byte[] Parameters(bool client)
    {
        var parameters = new QuicTransportParameters
        {
            InitialSourceConnectionId = client ? ClientId : ServerId,
            MaxIdleTimeout = 5000,
            InitialMaxData = 1 << 20,
            InitialMaxStreamDataBidiLocal = 1 << 20,
            InitialMaxStreamDataBidiRemote = 1 << 20,
            InitialMaxStreamsBidi = 4,
            InitialMaxStreamsUni = 4,
        };
        if (!client)
        {
            parameters.OriginalDestinationConnectionId = ServerId;
        }

        byte[] buffer = new byte[512];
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
