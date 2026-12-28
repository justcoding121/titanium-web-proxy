using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

/// <summary>
/// The peer's advertised <c>max_ack_delay</c> is a transport parameter a peer chooses, and RFC 9000 section 18.2 allows
/// anything under 2^14 ms. Both ends of that range break recovery: <c>0</c> removes the allowance for an acknowledgement
/// already in flight, and a multi-second value stretches the probe timeout and the persistent-congestion window that spans
/// three of them. The parameter keeps parsing by the RFC; the value recovery consumes is clamped.
/// </summary>
[TestClass]
public sealed class QuicPeerAckDelayTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly PathInfo Path = new([10, 0, 0, 1], 443, [10, 0, 0, 2], 50000);

    private static readonly byte[] ClientId = [0xC1, 0xC1, 0xC1, 0xC1];

    private static readonly byte[] ServerId = [0x51, 0x51, 0x51, 0x51];

    [TestMethod]
    public void AZeroMillisecondAdvertismentIsClampedToTheFloor()
    {
        var loss = new QuicLossRecovery(new QuicCubic());
        loss.SetPeerMaxAckDelay(TimeSpan.Zero);
        Assert.AreEqual(QuicLossRecovery.MinPeerMaxAckDelay, loss.PeerMaxAckDelay);
        Assert.AreEqual(TimeSpan.FromMilliseconds(1), loss.PeerMaxAckDelay);

        // The probe timeout still allows for the acknowledgement that is already on its way, so it cannot be shorter than
        // the round trip plus the variance term plus the floor.
        loss.HandshakeConfirmed = true;
        TimeSpan confirmed = loss.CurrentProbeTimeout();
        loss.HandshakeConfirmed = false;
        TimeSpan plain = loss.CurrentProbeTimeout();
        Assert.AreEqual(TimeSpan.FromMilliseconds(1), confirmed - plain);
        Assert.IsTrue(confirmed > plain, "a zero advertisement must not remove the allowance below the floor");
    }

    [TestMethod]
    public void ASixteenSecondAdvertismentIsClampedToTheCeiling()
    {
        var loss = new QuicLossRecovery(new QuicCubic());
        // The transport parameter is valid up to (2^14 - 1) ms, so recovery has to be the thing that bounds it.
        Assert.IsTrue(QuicTransportParametersCodec.TryRead(Encode(16000), fromServer: false, retryReceived: false, out QuicTransportParameters parsed, out _));
        Assert.AreEqual(16000UL, parsed.MaxAckDelay);

        loss.SetPeerMaxAckDelay(TimeSpan.FromMilliseconds(parsed.MaxAckDelay));
        Assert.AreEqual(QuicLossRecovery.MaxPeerMaxAckDelay, loss.PeerMaxAckDelay);
        Assert.AreEqual(TimeSpan.FromMilliseconds(100), loss.PeerMaxAckDelay);

        loss.HandshakeConfirmed = true;
        Assert.IsTrue(loss.CurrentProbeTimeout() < TimeSpan.FromSeconds(2), "the probe timeout stays in the sub-second range");
        Assert.IsTrue(loss.PersistentCongestionDurationForTest < TimeSpan.FromSeconds(5), "persistent congestion stays seconds, not a minute");
    }

    [TestMethod]
    public void AnAdvertisementInsideTheRangeIsUsedAsAdvertised()
    {
        var loss = new QuicLossRecovery(new QuicCubic());
        loss.SetPeerMaxAckDelay(TimeSpan.FromMilliseconds(40));
        Assert.AreEqual(TimeSpan.FromMilliseconds(40), loss.PeerMaxAckDelay);

        loss.SetPeerMaxAckDelay(TimeSpan.FromMilliseconds(25));
        Assert.AreEqual(QuicLossRecovery.MaxAckDelay, loss.PeerMaxAckDelay);

        // The floor and the ceiling are both inside the range, and neither is moved.
        loss.SetPeerMaxAckDelay(QuicLossRecovery.MinPeerMaxAckDelay);
        Assert.AreEqual(QuicLossRecovery.MinPeerMaxAckDelay, loss.PeerMaxAckDelay);
        loss.SetPeerMaxAckDelay(QuicLossRecovery.MaxPeerMaxAckDelay);
        Assert.AreEqual(QuicLossRecovery.MaxPeerMaxAckDelay, loss.PeerMaxAckDelay);
    }

    [TestMethod]
    public void AnExtremeAdvertisementCannotStretchTheProbeTimeoutOfALiveConnection()
    {
        foreach (ulong advertised in new ulong[] { 0, 16000 })
        {
            (QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate) = Connected(advertised);
            using (client)
            using (server)
            using (certificate)
            {
                TimeSpan peer = server.PeerMaxAckDelay;
                Assert.IsTrue(peer >= QuicLossRecovery.MinPeerMaxAckDelay && peer <= QuicLossRecovery.MaxPeerMaxAckDelay,
                    "a peer advertising " + advertised + " ms is clamped to " + peer);
                Assert.IsTrue(client.CurrentProbeTimeout < TimeSpan.FromSeconds(2),
                    "the probe timeout with a peer at " + advertised + " ms is " + client.CurrentProbeTimeout);

                // The connection still moves a stream after the handshake it accepted on an extreme parameter.
                byte[] body = [1, 2, 3, 4];
                Assert.AreEqual(body.Length, client.SendStream(0, body));
                byte[] buffer = new byte[16384];
                int count = client.PollTransmit(Now, buffer, out PathInfo path);
                Assert.IsTrue(count > 0);
                server.HandleDatagram(Now, buffer.AsSpan(0, count), path);
                Assert.AreEqual(body.Length, server.ReceivedStream.Length);
            }
        }
    }

    [TestMethod]
    public void AZeroAdvertisementDoesNotDeclareSpuriousPersistentCongestion()
    {
        // A zero advertisement would give the persistent-congestion window no allowance for the acknowledgement delay. The
        // clamp restores the one-millisecond floor, so a loss that straddles a normal round trip is not persistent
        // congestion and the window keeps its multiplicative-decrease value.
        (QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate) = Connected(0);
        using (client)
        using (server)
        using (certificate)
        {
            Assert.AreEqual(TimeSpan.FromMilliseconds(1), server.PeerMaxAckDelay);
            long window = client.CongestionWindow;
            Assert.IsTrue(window >= 2 * QuicNewReno.MaxDatagramSize);
            Assert.IsFalse(client.IsClosed);
        }
    }

    private static (QuicConnectionCore Client, QuicConnectionCore Server, X509Certificate2 Certificate) Connected(ulong advertisedAckDelayMs)
    {
        X509Certificate2 certificate = Certificate();
        var client = new QuicConnectionCore();
        var server = new QuicConnectionCore();
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true, advertisedAckDelayMs));
        server.StartServer(ServerId, certificate, Parameters(client: false, advertisedAckDelayMs));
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

        return (client, server, certificate);
    }

    private static byte[][] Poll(QuicConnectionCore core, DateTimeOffset at)
    {
        var datagrams = new System.Collections.Generic.List<byte[]>();
        byte[] buffer = new byte[16384];
        int count;
        while ((count = core.PollTransmit(at, buffer, out _)) > 0)
        {
            datagrams.Add(buffer.AsSpan(0, count).ToArray());
        }

        return datagrams.ToArray();
    }

    private static byte[] Encode(ulong maxAckDelay)
    {
        var parameters = new QuicTransportParameters
        {
            InitialSourceConnectionId = ClientId,
            MaxAckDelay = maxAckDelay,
        };
        byte[] buffer = new byte[256];
        int written = QuicTransportParametersCodec.Write(parameters, buffer);
        return buffer[..written];
    }

    private static byte[] Parameters(bool client, ulong maxAckDelay)
    {
        var parameters = new QuicTransportParameters
        {
            InitialSourceConnectionId = client ? ClientId : ServerId,
            MaxAckDelay = maxAckDelay,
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
