using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicSendBatchTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly PathInfo Path = new([10, 0, 0, 1], 443, [10, 0, 0, 2], 50000);

    private static readonly byte[] ClientId = [0xC1, 0xC1, 0xC1, 0xC1];

    private static readonly byte[] ServerId = [0x51, 0x51, 0x51, 0x51];

    [TestMethod]
    public void AFullWindowInTheMiddleOfASendBatchStopsFurtherPackets()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);
        Drain(client, server);

        byte[] payload = new byte[64 * 1024];
        payload[0] = 0x11;
        payload[^1] = 0x22;
        Assert.AreEqual(payload.Length, client.QueueStreamForTest(0, payload));
        client.StageAllReadyForTest();

        int staged = Deliver(client, server, Now);
        Assert.IsTrue(staged > 1, "the window held more than one packet, staged " + staged);
        Assert.IsTrue(client.BytesInFlight > 0, "the batch staged packets");
        Assert.IsTrue(
            client.BytesInFlight <= client.CongestionWindow,
            "bytes in flight " + client.BytesInFlight + " exceeded the window " + client.CongestionWindow);
        Assert.IsTrue(server.ReceivedStreamLength > 0, "the peer received the bytes the window allowed");
        Assert.IsTrue(server.ReceivedStreamLength < payload.Length, "the full window left some of the body unsent");
        Assert.IsFalse(server.IsClosed, "server close {0}", server.CloseError);
    }

    [TestMethod]
    public void AKeyPhaseChangeInTheMiddleOfASendBatchIsRespected()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);
        client.SendStreamByte(0x01);
        client.SendStreamByte(0x02);
        Pump(client, server);
        PumpAt(client, server, Now.AddMilliseconds(50));
        Assert.IsTrue(client.TryInitiateKeyUpdate(), "key update was refused, confirmed=" + client.HandshakeConfirmed);
        Assert.IsTrue(client.SendKeyPhase);

        const ulong limit = 3;
        client.SetAeadLimitsForTests(limit, QuicKeyUpdate.AesGcmIntegrityLimit);
        byte[] payload = new byte[16 * 1024];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i + 3);
        }

        Assert.AreEqual(payload.Length, client.QueueStreamForTest(0, payload));
        client.StageAllReadyForTest();

        Assert.IsTrue(
            client.StagedLiveForTest <= (int)limit || client.IsClosed,
            "a batch staged " + client.StagedLiveForTest + " packets after a confidentiality limit of " + limit + ", closed=" + client.IsClosed);

        List<byte[]> packets = DrainPackets(client);
        foreach (byte[] packet in packets)
        {
            server.HandleDatagram(Now.AddMilliseconds(50), packet, Path);
        }

        PumpAt(client, server, Now.AddMilliseconds(80));
        Assert.IsFalse(server.IsClosed, "server close {0}", server.CloseError);
        if (client.IsClosed)
        {
            Assert.AreEqual(QuicKeyUpdate.AeadLimitReached, client.CloseError);
        }
        else
        {
            Assert.IsTrue(client.SendKeyPhase, "the initiated key phase stayed in force for the batch");
            Assert.IsTrue(server.ReceivedStreamLength >= 3, "the peer decrypted the updated-phase packets, length " + server.ReceivedStreamLength);
        }
    }

    private static int Deliver(QuicConnectionCore from, QuicConnectionCore to, DateTimeOffset now)
    {
        int count = 0;
        byte[] buffer = new byte[16384];
        for (int i = 0; i < 64; i++)
        {
            int written = from.PollTransmit(now, buffer, out PathInfo path);
            if (written <= 0)
            {
                break;
            }

            to.HandleDatagram(now, buffer.AsSpan(0, written), path);
            count++;
        }

        return count;
    }

    private static List<byte[]> DrainPackets(QuicConnectionCore core)
    {
        var list = new List<byte[]>();
        byte[] buffer = new byte[16384];
        for (int i = 0; i < 64; i++)
        {
            int written = core.PollTransmit(Now.AddMilliseconds(50), buffer, out _);
            if (written <= 0)
            {
                break;
            }

            var copy = new byte[written];
            buffer.AsSpan(0, written).CopyTo(copy);
            list.Add(copy);
        }

        return list;
    }

    private static void Drain(QuicConnectionCore left, QuicConnectionCore right) => Pump(left, right);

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

    private static void Connect(QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate)
    {
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true));
        server.StartServer(ServerId, certificate, Parameters(client: false));
        Pump(client, server);
        Assert.IsTrue(client.HandshakeComplete, "client handshake close {0}", client.CloseError);
        Assert.IsTrue(server.HandshakeComplete, "server handshake close {0}", server.CloseError);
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
