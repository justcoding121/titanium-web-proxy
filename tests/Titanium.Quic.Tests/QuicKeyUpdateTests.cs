using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicKeyUpdateTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly PathInfo Path = new([10, 0, 0, 1], 443, [10, 0, 0, 2], 50000);

    private static readonly byte[] ClientId = [0xC1, 0xC1, 0xC1, 0xC1];

    private static readonly byte[] ServerId = [0x51, 0x51, 0x51, 0x51];

    [TestMethod]
    public void APeerUpdateDecryptsTheTriggerAndThePacketsThatFollow()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);
        client.SendStreamByte(0x01);
        client.SendStreamByte(0x02);
        Pump(client, server);
        PumpAt(client, server, Now.AddMilliseconds(50));
        Assert.IsTrue(client.TryInitiateKeyUpdate());
        Assert.IsTrue(client.SendKeyPhase);

        client.SendStreamByte(0x11);
        Pump(client, server);
        client.SendStreamByte(0x12);
        Pump(client, server);

        Assert.IsFalse(server.IsClosed, "server close {0}", server.CloseError);
        Assert.IsTrue(server.SendKeyPhase);
        Assert.IsTrue(server.ReceivedStreamLength >= 4, "length {0}", server.ReceivedStreamLength);
        Assert.AreEqual(0x11, server.ReceivedStream[2]);
        Assert.AreEqual(0x12, server.ReceivedStream[3]);
    }

    [TestMethod]
    public void AnOldKeyPhasePacketIsAcceptedUntilThreeProbeTimeoutsElapse()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);
        client.SendStreamByte(0x01);
        client.SendStreamByte(0x02);
        Pump(client, server);
        DateTimeOffset at = Now.AddMilliseconds(50);
        PumpAt(client, server, at);
        client.SendStreamByte(0x21);
        List<Datagram> older = Drain(client, at);
        client.SendStreamByte(0x22);
        List<Datagram> late = Drain(client, at);
        Assert.IsTrue(client.TryInitiateKeyUpdate());
        client.SendStreamByte(0x23);
        List<Datagram> updated = Drain(client, at);
        Assert.IsTrue(older.Count > 0);
        Assert.IsTrue(late.Count > 0);
        Assert.IsTrue(updated.Count > 0);

        Deliver(server, updated, at);
        Assert.IsTrue(server.SendKeyPhase);
        Assert.IsFalse(server.IsClosed, "server close {0}", server.CloseError);
        Deliver(server, older, at);
        int accepted = server.ReceivedStreamLength;
        Assert.IsTrue(accepted >= 3, "accepted {0}", accepted);
        Assert.AreEqual(0x21, server.ReceivedStream[2]);

        Deliver(server, late, at.AddMinutes(2));
        Assert.AreEqual(accepted, server.ReceivedStreamLength);
        Assert.IsFalse(server.IsClosed, "server close {0}", server.CloseError);
    }

    [TestMethod]
    public void TheConfidentialityLimitClosesWithAeadLimitReached()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);
        client.SendStreamByte(0x01);
        client.SendStreamByte(0x02);
        Pump(client, server);
        PumpAt(client, server, Now.AddMilliseconds(50));
        Assert.IsTrue(client.TryInitiateKeyUpdate());
        client.SetAeadLimitsForTests(4, QuicKeyUpdate.AesGcmIntegrityLimit);

        bool stayedOpen = false;
        for (int i = 0; i < 8 && !client.IsClosed; i++)
        {
            client.SendStreamByte((byte)(0x30 + i));
            stayedOpen |= !client.IsClosed;
        }

        Assert.IsTrue(stayedOpen);
        Assert.IsTrue(client.IsClosed);
        Assert.AreEqual(QuicKeyUpdate.AeadLimitReached, client.CloseError);
    }

    [TestMethod]
    public void TwoManagedPeersCompleteARoundTripAndWaitForTheAcknowledgement()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);
        client.SendStreamByte(0x01);
        client.SendStreamByte(0x02);
        Pump(client, server);
        PumpAt(client, server, Now.AddMilliseconds(50));
        Assert.IsTrue(client.TryInitiateKeyUpdate());
        client.SendStreamByte(0x41);
        Assert.IsFalse(client.TryInitiateKeyUpdate());

        DateTimeOffset sent = Now.AddMilliseconds(50);
        PumpAt(client, server, sent);
        PumpAt(client, server, sent.AddMilliseconds(50));
        Assert.IsTrue(server.SendKeyPhase);
        Assert.AreEqual(0x41, server.ReceivedStream[2]);
        server.SendStreamByte(0x42);
        PumpAt(client, server, sent.AddMilliseconds(50));
        Assert.IsFalse(client.IsClosed, "client close {0}", client.CloseError);
        Assert.IsFalse(server.IsClosed, "server close {0}", server.CloseError);
        Assert.IsTrue(client.ReceivedStreamLength >= 1, "client length {0}", client.ReceivedStreamLength);
        Assert.AreEqual(0x42, client.ReceivedStream[0]);
        Assert.IsFalse(client.TryInitiateKeyUpdate());

        Assert.IsTrue(client.SendKeyPhase);
        client.PollTransmit(sent.AddMinutes(2), new byte[2048], out _);
        Assert.IsTrue(client.TryInitiateKeyUpdate());
        Assert.IsFalse(client.SendKeyPhase);
    }

    [TestMethod]
    public void TheIntegrityLimitClosesWithAeadLimitReached()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);
        client.SendStreamByte(0x01);
        client.SendStreamByte(0x02);
        Pump(client, server);
        DateTimeOffset at = Now.AddMilliseconds(50);
        PumpAt(client, server, at);
        server.SetAeadLimitsForTests(QuicKeyUpdate.AesGcmConfidentialityLimit, 0);
        Assert.AreEqual(64, client.SendStream(0, new byte[64]));
        List<Datagram> forged = Drain(client, at);
        Assert.IsTrue(forged.Count > 0);
        forged[0].Bytes[40] ^= 0x01;
        Deliver(server, forged, at);
        Assert.IsTrue(server.IsClosed);
        Assert.AreEqual(QuicKeyUpdate.AeadLimitReached, server.CloseError);
    }

    [TestMethod]
    public void TryReceiveHandlesALongHeaderBuffer()
    {
        using var update = new QuicKeyUpdate();
        update.InstallSend(new byte[32], QuicProtection.Initial);
        update.InstallRecv(new byte[32], QuicProtection.Initial);

        byte[] destinationId = new byte[200];
        byte[] payload = [0x01, 0x02, 0x03, 0x04];
        byte[] packet = new byte[512];
        int written = QuicPackets.SealShort(packet, destinationId, 7, payload, update.Send);
        int offset = 1 + destinationId.Length;
        Assert.IsTrue(offset + 4 > 128, "the header copy is larger than the stack buffer");

        byte[] plain = new byte[payload.Length];
        var context = new QuicKeyUpdate.ReceiveContext(offset, largest: null, Now, TimeSpan.FromSeconds(1));
        Assert.IsTrue(update.TryReceive(packet.AsSpan(0, written), plain, in context, out QuicKeyUpdate.ReceiveOpen opened));
        Assert.AreEqual(7UL, opened.PacketNumber);
        CollectionAssert.AreEqual(payload, plain[..opened.PlaintextLength]);

        byte[] damaged = packet[..written];
        damaged[^1] ^= 0x01;
        Assert.IsFalse(update.TryReceive(damaged, plain, in context, out _), "a damaged packet is rejected and its rented header buffer returned");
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
        for (int i = 0; i < 16; i++)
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
