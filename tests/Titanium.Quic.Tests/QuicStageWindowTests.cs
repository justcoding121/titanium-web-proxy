using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicStageWindowTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly PathInfo Path = new([10, 0, 0, 1], 443, [10, 0, 0, 2], 50000);

    private static readonly byte[] ClientId = [0xC1, 0xC1, 0xC1, 0xC1];

    private static readonly byte[] ServerId = [0x51, 0x51, 0x51, 0x51];

    [TestMethod]
    [DataRow(20000)]
    [DataRow(60000)]
    public void AFullWindowLeavesNoSealedPacketBehind(int bodyLength)
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);
        Clear(client, server, Now);

        byte[] body = new byte[bodyLength];
        Random.Shared.NextBytes(body);
        client.SendStream(4, body);
        int rounds = 0;
        int fullWindows = 0;
        while (rounds < 200)
        {
            List<Datagram> flight = Drain(client, Now);
            if (flight.Count == 0)
            {
                break;
            }

            // A packet sealed and left behind keeps its number while later acknowledgements take higher ones and leave first.
            Assert.AreEqual(0, client.StagedLiveForTest, "sealed packets left behind in round " + rounds);
            if (client.BytesInFlight + 1500 > client.CongestionWindow)
            {
                fullWindows++;
            }

            Deliver(server, flight, Now);
            Deliver(client, Drain(server, Now), Now);
            rounds++;
        }

        Assert.IsTrue(rounds is > 0 and < 200, "rounds " + rounds);
        Assert.IsTrue(fullWindows > 0, "the window was never filled, so the test proves nothing");
    }
    private static void Clear(QuicConnectionCore left, QuicConnectionCore right, DateTimeOffset now)
    {
        Deliver(right, Drain(left, now), now);
        Deliver(left, Drain(right, now), now);
    }

    private static void Connect(QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate)
    {
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true));
        server.StartServer(ServerId, certificate, Parameters(client: false));
        Pump(client, server);
        Assert.IsTrue(client.HandshakeComplete, "client handshake close {0}", client.CloseError);
        Assert.IsTrue(server.HandshakeComplete, "server handshake close {0}", server.CloseError);
    }

    private static void Pump(QuicConnectionCore left, QuicConnectionCore right) => PumpAt(left, right, Now);

    private static void PumpAt(QuicConnectionCore left, QuicConnectionCore right, DateTimeOffset now)
    {
        byte[] buffer = new byte[16384];
        for (int i = 0; i < 16; i++)
        {
            int count = left.PollTransmit(now, buffer, out PathInfo path);
            if (count > 0)
            {
                right.HandleDatagram(now, buffer.AsSpan(0, count), path);
            }

            count = right.PollTransmit(now, buffer, out path);
            if (count > 0)
            {
                left.HandleDatagram(now, buffer.AsSpan(0, count), path);
            }
        }
    }

    private static List<Datagram> Drain(QuicConnectionCore core, DateTimeOffset now)
    {
        var list = new List<Datagram>();
        byte[] buffer = new byte[16384];
        for (int i = 0; i < 64; i++)
        {
            int count = core.PollTransmit(now, buffer, out PathInfo path);
            if (count <= 0)
            {
                break;
            }

            var copy = new byte[count];
            buffer.AsSpan(0, count).CopyTo(copy);
            list.Add(new Datagram(copy, path));
        }

        return list;
    }

    private static void Deliver(QuicConnectionCore core, List<Datagram> datagrams, DateTimeOffset now)
    {
        for (int i = 0; i < datagrams.Count; i++)
        {
            core.HandleDatagram(now, datagrams[i].Bytes, datagrams[i].Path);
        }
    }

    private readonly struct Datagram
    {
        internal Datagram(byte[] bytes, PathInfo path)
        {
            Bytes = bytes;
            Path = path;
        }

        internal byte[] Bytes { get; }

        internal PathInfo Path { get; }
    }

    private static byte[] Parameters(bool client)
    {
        var parameters = new QuicTransportParameters
        {
            InitialSourceConnectionId = client ? ClientId : ServerId,
            InitialMaxData = 1 << 24,
            InitialMaxStreamDataBidiLocal = 1 << 24,
            InitialMaxStreamDataBidiRemote = 1 << 24,
            InitialMaxStreamDataUni = 1 << 24,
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
