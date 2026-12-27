using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

/// <summary>
///     Several streams writing at once, and a window update that is ready at the same time, must share one packet up to the path
///     datagram. The packing is what keeps datagrams per exchange low at concurrency: one packet per STREAM frame was where three or
///     four tiny datagrams per HTTP/3 exchange came from.
/// </summary>
[TestClass]
public sealed class QuicPacketPackingTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly PathInfo Path = new([10, 0, 0, 1], 443, [10, 0, 0, 2], 50000);

    private static readonly byte[] ClientId = [0xC1, 0xC1, 0xC1, 0xC1];

    private static readonly byte[] ServerId = [0x51, 0x51, 0x51, 0x51];

    [TestMethod]
    public void SeveralStreamsWritingTogetherShareOnePacket()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);
        Drain(client, server);

        // Four streams are queued first and then staged in one pass, which is what concurrency 64 on one connection looks like:
        // four request streams ready at the same moment and a single drain. Each stream's bytes are separate frames, but they share
        // one packet as long as it has room.
        for (ulong streamId = 0; streamId < 16; streamId += 4)
        {
            Assert.AreEqual(7, client.QueueStreamForTest(streamId, [1, 2, 3, 4, 5, 6, 7]));
        }

        client.StageAllReadyForTest();

        var sizes = new List<int>();
        byte[] buffer = new byte[16384];
        for (int i = 0; i < 4; i++)
        {
            int count = client.PollTransmit(Now, buffer, out PathInfo path);
            if (count == 0)
            {
                break;
            }

            sizes.Add(count);
            server.HandleDatagram(Now, buffer.AsSpan(0, count), path);
        }

        Assert.AreEqual(1, sizes.Count, "four small streams staged " + sizes.Count + " packets");
        Assert.IsTrue(sizes[0] <= 200, "the single packet is " + sizes[0] + " bytes");
        Assert.IsFalse(server.IsClosed);
    }

    [TestMethod]
    public void AFullPacketIsSplitAtThePathDatagramAndEveryStreamArrives()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);
        Drain(client, server);

        // Each stream sends 700 bytes, so two frames no longer fit one 1200-byte datagram and the packer has to seal and continue.
        byte[] payload = new byte[700];
        RandomNumberGenerator.Fill(payload);
        for (ulong streamId = 0; streamId < 12; streamId += 4)
        {
            Assert.AreEqual(payload.Length, client.QueueStreamForTest(streamId, payload));
        }

        client.StageAllReadyForTest();

        var sizes = new List<int>();
        byte[] buffer = new byte[16384];
        int ceiling = client.PathMtu;
        for (int i = 0; i < 8; i++)
        {
            int count = client.PollTransmit(Now, buffer, out PathInfo path);
            if (count == 0)
            {
                break;
            }

            sizes.Add(count);
            Assert.IsTrue(count <= ceiling, "a packet of " + count + " bytes is over the path datagram of " + ceiling);
            server.HandleDatagram(Now, buffer.AsSpan(0, count), path);
        }

        Assert.IsTrue(sizes.Count >= 2, "three 700-byte streams staged " + sizes.Count + " packets");
        Assert.AreEqual(ceiling, sizes[0], "the first packet was not filled to the path datagram");
        Assert.AreEqual(3 * 700, server.ReceivedStream.Length);
        CollectionAssert.AreEqual(payload, server.ReceivedStream.AsSpan(0, 700).ToArray());
        Assert.IsFalse(server.IsClosed);
    }

    [TestMethod]
    public void HeldStagingPacksHeadersAndDataFromSeveralStreamsIntoOnePacket()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);
        Drain(client, server);

        // Each stream writes a HEADERS-sized frame and then a DATA+FIN frame, which is the HTTP/3 response shape.
        // Staging after the first write would seal a tiny packet before the DATA bytes were queued.
        client.HoldStaging = true;
        byte[] headers = [0x01, 0x10, 0x00, 0x00, 0xD9, 0x54, 0x01, 0x37];
        byte[] body = [0x00, 0x04, 0x74, 0x65, 0x73, 0x74];
        for (ulong streamId = 0; streamId < 16; streamId += 4)
        {
            Assert.AreEqual(headers.Length, client.SendStream(streamId, headers));
            Assert.AreEqual(body.Length, client.SendStream(streamId, body, completeWrites: true));
        }

        Assert.AreEqual(0, client.StagedCountForTest, "a held turn sealed a packet before the flush");
        Assert.IsTrue(client.HasPendingTransmit(), "queued stream bytes must still count as pending");

        client.HoldStaging = false;
        client.StageAllReadyForTest();

        var sizes = new List<int>();
        byte[] buffer = new byte[16384];
        for (int i = 0; i < 8; i++)
        {
            int count = client.PollTransmit(Now, buffer, out PathInfo path);
            if (count == 0)
            {
                break;
            }

            sizes.Add(count);
            server.HandleDatagram(Now, buffer.AsSpan(0, count), path);
        }

        Assert.AreEqual(1, sizes.Count, "four streams with HEADERS+DATA staged " + sizes.Count + " packets");
        Assert.IsTrue(sizes[0] <= client.PathMtu, "the packed packet is " + sizes[0] + " bytes");
        Assert.IsFalse(server.IsClosed);
        Assert.IsFalse(client.IsClosed);
    }

    [TestMethod]
    public void ImmediateStagingStillSealsEachWriteWhenTheTurnIsNotHeld()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);
        Drain(client, server);

        Assert.AreEqual(4, client.SendStream(0, [1, 2, 3, 4]));
        Assert.IsTrue(client.StagedCountForTest >= 1, "an unheld write still stages immediately");
        byte[] buffer = new byte[16384];
        int first = client.PollTransmit(Now, buffer, out PathInfo path);
        Assert.IsTrue(first > 0);
        server.HandleDatagram(Now, buffer.AsSpan(0, first), path);
        Assert.IsFalse(server.IsClosed);
    }

    [TestMethod]
    public void APendingAcknowledgementRidesTheStreamPacket()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);
        Drain(client, server);

        // The client sends two packets, which is the server's threshold for acknowledging without waiting for the delay.
        byte[] buffer = new byte[16384];
        for (int i = 0; i < 2; i++)
        {
            Assert.IsTrue(client.SendStream(0, [7, 7, 7]) > 0);
            int sent = client.PollTransmit(Now, buffer, out PathInfo path);
            Assert.IsTrue(sent > 0);
            server.HandleDatagram(Now, buffer.AsSpan(0, sent), path);
        }

        // The server now writes on a stream it initiated and drains. Its STREAM frame must not need a separate ACK-only packet
        // ahead of it: the pending acknowledgement rides at the front of the data packet.
        int serverQueued = server.SendStream(1, [9, 9, 9]);
        Assert.IsTrue(serverQueued > 0, "the server queued " + serverQueued + " bytes; closed=" + server.IsClosed + " error=" + server.CloseError);

        var sizes = new List<int>();
        for (int i = 0; i < 4; i++)
        {
            int count = server.PollTransmit(Now, buffer, out PathInfo path);
            if (count == 0)
            {
                break;
            }

            sizes.Add(count);
            client.HandleDatagram(Now, buffer.AsSpan(0, count), path);
        }

        Assert.AreEqual(1, sizes.Count, "the server staged " + sizes.Count + " packets for one write with an acknowledgement pending");
        Assert.IsFalse(server.IsClosed);
        Assert.IsFalse(client.IsClosed);
    }

    private static void Drain(QuicConnectionCore left, QuicConnectionCore right)
    {
        byte[] buffer = new byte[16384];
        for (int round = 0; round < 16; round++)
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

    private static void Connect(QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate)
    {
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true));
        server.StartServer(ServerId, certificate, Parameters(client: false));
        Drain(client, server);
        Assert.IsTrue(client.HandshakeComplete);
        Assert.IsTrue(server.HandshakeComplete);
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
            InitialMaxStreamsBidi = 16,
            InitialMaxStreamsUni = 16,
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
