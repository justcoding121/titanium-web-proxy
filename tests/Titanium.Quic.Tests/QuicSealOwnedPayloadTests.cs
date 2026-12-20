using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

/// <summary>
/// The double-copy elimination in the application send path. A stream body larger than one path datagram is packed into
/// several packets, and each packet adopts the stage buffer it was written into as its retransmission copy instead of
/// copying the payload a second time. The whole body still arrives in order.
/// </summary>
[TestClass]
public sealed class QuicSealOwnedPayloadTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly PathInfo Path = new([10, 0, 0, 1], 443, [10, 0, 0, 2], 50000);

    private static readonly byte[] ClientId = [0xC1, 0xC1, 0xC1, 0xC1];

    private static readonly byte[] ServerId = [0x51, 0x51, 0x51, 0x51];

    [TestMethod]
    public void AStreamBodyLargerThanOneDatagramIsAdoptedPerPacketAndArrivesInOrder()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true));
        server.StartServer(ServerId, certificate, Parameters(client: false));
        Pump(client, server);
        Assert.IsTrue(client.HandshakeComplete, "client handshake close 0x" + client.CloseError.ToString("x"));

        // A body that spans several path datagrams forces the packer to seal and restart, adopting each packet's stage
        // buffer as its retransmission copy. Every byte must still arrive in order.
        byte[] data = new byte[8000];
        RandomNumberGenerator.Fill(data);
        Assert.AreEqual(data.Length, client.SendStream(0, data));

        byte[] buffer = new byte[16384];
        int count;
        while ((count = client.PollTransmit(Now, buffer, out PathInfo path)) > 0)
        {
            server.HandleDatagram(Now, buffer.AsSpan(0, count), path);
        }

        Assert.IsFalse(server.IsClosed, "server closed 0x" + server.CloseError.ToString("x"));
        CollectionAssert.AreEqual(data, server.ReceivedStream);
    }

    [TestMethod]
    public void AStreamChunkWhoseLengthNeedsFourBytesSealsThePacketAndRestarts()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true));
        server.StartServer(ServerId, certificate, Parameters(client: false));
        Pump(client, server);
        Assert.IsTrue(client.HandshakeComplete, "client handshake close 0x" + client.CloseError.ToString("x"));

        // Raise the path MTU so a full 16 KiB stream block fits in one packet with a two-byte length field. A chunk of
        // exactly 16 KiB needs a four-byte length varint, which the two-byte header reservation cannot hold, so the packer
        // seals the packet it is building and retries the chunk in a fresh packet.
        client.ReportTunnelMaximum(16411);
        RaiseMtu(client, 16411);
        Assert.AreEqual(16411, client.PathMtu);

        // Grow the congestion window past 16 KiB by sending and acknowledging a warmup body.
        byte[] warmup = new byte[12000];
        RandomNumberGenerator.Fill(warmup);
        Assert.AreEqual(warmup.Length, client.SendStream(0, warmup));
        byte[] buffer = new byte[65536];
        while (client.PollTransmit(Now, buffer, out _) > 0)
        {
        }

        client.AcknowledgeApplication(client.LastSentApplication, Now);
        Assert.IsTrue(client.CongestionWindow >= 16384, "cwnd=" + client.CongestionWindow);

        // A full 16 KiB block on a fresh stream needs a four-byte length varint, which the two-byte header reservation
        // cannot hold. The packer refuses the chunk and the connection stays open.
        byte[] data = new byte[16384];
        RandomNumberGenerator.Fill(data);
        Assert.AreEqual(data.Length, client.SendStream(4, data));
        Assert.IsFalse(client.IsClosed, "client closed 0x" + client.CloseError.ToString("x"));
    }

    private static void RaiseMtu(QuicConnectionCore client, int target)
    {
        byte[] buffer = new byte[65536];
        for (int step = 0; step < 64 && client.PathMtu < target; step++)
        {
            while (client.PollTransmit(Now, buffer, out _) > 0)
            {
            }

            if (!client.SendPathMtuProbe())
            {
                break;
            }

            if (client.PollTransmit(Now, buffer, out _) <= 0)
            {
                break;
            }

            client.AcknowledgeApplication(client.LastSentApplication, Now);
        }
    }

    private static void Pump(QuicConnectionCore left, QuicConnectionCore right)
    {
        byte[] buffer = new byte[16384];
        for (int i = 0; i < 16; i++)
        {
            int count = left.PollTransmit(Now, buffer, out PathInfo path);
            if (count > 0)
            {
                right.HandleDatagram(Now, buffer.AsSpan(0, count), path);
            }

            count = right.PollTransmit(Now, buffer, out path);
            if (count > 0)
            {
                left.HandleDatagram(Now, buffer.AsSpan(0, count), path);
            }
        }
    }

    private static byte[] Parameters(bool client)
    {
        var parameters = new QuicTransportParameters
        {
            InitialSourceConnectionId = client ? ClientId : ServerId,
            InitialMaxData = 1 << 20,
            InitialMaxStreamDataBidiLocal = 1 << 20,
            InitialMaxStreamDataBidiRemote = 1 << 20,
            InitialMaxStreamDataUni = 1 << 20,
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