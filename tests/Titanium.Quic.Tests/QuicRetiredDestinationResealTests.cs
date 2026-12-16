using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicRetiredDestinationResealTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly PathInfo Path = new([10, 0, 0, 1], 443, [10, 0, 0, 2], 50000);

    private static readonly byte[] ClientId = [0xC1, 0xC1, 0xC1, 0xC1];

    private static readonly byte[] ServerId = [0x51, 0x51, 0x51, 0x51];

    private static readonly byte[] ResetToken =
    [
        0xA5, 0xA5, 0xA5, 0xA5, 0xA5, 0xA5, 0xA5, 0xA5,
        0x5A, 0x5A, 0x5A, 0x5A, 0x5A, 0x5A, 0x5A, 0x5A,
    ];

    [TestMethod]
    public void AStagedPacketIsResealedWhenItsPeerConnectionIdIsRetired()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);
        Drain(client, Now);
        Drain(server, Now);

        // One small packet stays on its own buffer; one large packet uses the shared flight buffer.
        client.SendStreamByte(0x2A);
        Assert.AreEqual(128, client.SendStream(0, new byte[128]));
        Assert.IsTrue(client.StagedLiveForTest >= 2, "two staged packets");

        // The server issues a new connection ID and retires sequence 0 (ServerId).
        server.IssueConnectionId(retirePriorTo: 1);
        byte[] buffer = new byte[16384];
        int count = server.PollTransmit(Now, buffer, out PathInfo path);
        Assert.IsTrue(count > 0, "server NEW_CONNECTION_ID datagram");
        client.HandleDatagram(Now, buffer.AsSpan(0, count), path);
        Assert.IsFalse(client.IsClosed, "client close {0}", client.CloseError);

        // Every packet the client sends must be addressed to the new ID, not the retired ServerId.
        List<Datagram> sent = Drain(client, Now);
        Assert.IsTrue(sent.Count > 0, "client sent packets");
        byte[]? newId = null;
        foreach (Datagram datagram in sent)
        {
            Assert.AreEqual(0, datagram.Bytes[0] & 0x80, "short header");
            byte[] destination = datagram.Bytes.AsSpan(1, 8).ToArray();
            Assert.IsFalse(destination.AsSpan().SequenceEqual(ServerId), "packet still addressed to the retired ID");
            if (newId is null)
            {
                newId = destination;
            }
            else
            {
                CollectionAssert.AreEqual(newId, destination);
            }
        }

        Assert.IsNotNull(newId);
        Assert.IsFalse(newId.AsSpan().SequenceEqual(ServerId));

        // The server accepts the re-sealed packets and the RETIRE_CONNECTION_ID frame.
        Deliver(server, sent, Now);
        Assert.IsFalse(server.IsClosed, "server close {0}", server.CloseError);
        Assert.IsTrue(server.ReceivedStreamLength >= 129, "server received {0}", server.ReceivedStreamLength);

        // IsRetiredPeer reports the retired ID, a live ID, and an unknown ID correctly.
        var ids = new QuicIdentity();
        var retire = new List<ulong>();
        Assert.IsTrue(ids.TryAddPeer(0, 0, ServerId, ResetToken, retire, out _));
        Assert.IsFalse(ids.IsRetiredPeer(ServerId));
        Assert.IsTrue(ids.TryAddPeer(1, 1, newId, ResetToken, retire, out _));
        Assert.IsTrue(ids.IsRetiredPeer(ServerId));
        Assert.IsFalse(ids.IsRetiredPeer(newId));
        Assert.IsFalse(ids.IsRetiredPeer([0xEE, 0xEE]));
    }

    [TestMethod]
    public void AStagedPacketFromAnOldKeyPhaseIsNotResealedWhenItsPeerIdIsRetired()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);
        client.SendStreamByte(0x01);
        client.SendStreamByte(0x02);
        Pump(client, server);
        PumpAt(client, server, Now.AddMilliseconds(50));

        // Stage a packet with the old key phase (false) and do not send it.
        client.SendStreamByte(0x33);
        Assert.IsTrue(client.StagedLiveForTest >= 1, "staged old-key-phase packet");
        Assert.IsTrue(client.TryInitiateKeyUpdate());
        Assert.IsTrue(client.SendKeyPhase);

        // Retire the peer ID that the staged packet is addressed to.
        server.IssueConnectionId(retirePriorTo: 1);
        byte[] buffer = new byte[16384];
        int count = server.PollTransmit(Now, buffer, out PathInfo path);
        Assert.IsTrue(count > 0, "server NEW_CONNECTION_ID datagram");
        client.HandleDatagram(Now, buffer.AsSpan(0, count), path);
        Assert.IsFalse(client.IsClosed, "client close {0}", client.CloseError);

        // The old-key-phase packet must not be re-sealed: it still carries ServerId.
        List<Datagram> sent = Drain(client, Now);
        Assert.IsTrue(sent.Count > 0, "client sent packets");
        bool sawOldId = false;
        foreach (Datagram datagram in sent)
        {
            if (IsAddressedTo(datagram.Bytes, ServerId))
            {
                sawOldId = true;
            }
        }

        Assert.IsTrue(sawOldId, "the old-key-phase packet kept its retired destination ID");
    }

    [TestMethod]
    public void AStagedZeroRttPacketIsNotResealedAfterEarlyDataIsDisabled()
    {
        using X509Certificate2 certificate = Certificate();
        using var session = new QuicEarlyDataSession();
        Handshake(session, certificate, clientPayload: null, serverAccepts: true);

        byte[] early = new byte[1000];
        Array.Fill(early, (byte)0x5A);
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        session.Apply(client, early, fingerprintProfile: false);
        session.Apply(server, default, fingerprintProfile: false);
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true));
        server.StartServer(ServerId, certificate, Parameters(client: false));

        // Send the Initial (first staged packet) but leave the large 0-RTT packet staged.
        byte[] buffer = new byte[16384];
        int count = client.PollTransmit(Now, buffer, out PathInfo path);
        Assert.IsTrue(count > 0, "client Initial datagram");
        server.HandleDatagram(Now, buffer.AsSpan(0, count), path);

        // Complete the handshake while skipping the large staged 0-RTT packet.
        byte[] small = new byte[256];
        for (int i = 0; i < 16 && !client.HandshakeComplete; i++)
        {
            while (true)
            {
                int serverCount = server.PollTransmit(Now, buffer, out path);
                if (serverCount <= 0)
                {
                    break;
                }

                client.HandleDatagram(Now, buffer.AsSpan(0, serverCount), path);
            }

            while (true)
            {
                int clientCount = client.PollTransmit(Now, small, out path);
                if (clientCount <= 0)
                {
                    break;
                }

                server.HandleDatagram(Now, small.AsSpan(0, clientCount), path);
            }
        }

        Assert.IsTrue(client.HandshakeComplete, "client handshake close {0}", client.CloseError);
        Assert.IsTrue(server.HandshakeComplete, "server handshake close {0}", server.CloseError);
        Assert.IsTrue(client.StagedLiveForTest >= 1, "the 0-RTT packet is still staged");

        // Clear any pending server packets so the next poll carries the NEW_CONNECTION_ID.
        Deliver(client, Drain(server, Now), Now);

        // Disable early data, then retire the peer ID the staged 0-RTT packet is addressed to.
        client.DisableEarlyData();
        server.IssueConnectionId(retirePriorTo: 1);
        int newIdCount = server.PollTransmit(Now, buffer, out path);
        Assert.IsTrue(newIdCount > 0, "server NEW_CONNECTION_ID datagram");
        client.HandleDatagram(Now, buffer.AsSpan(0, newIdCount), path);
        Assert.IsFalse(client.IsClosed, "client close {0}", client.CloseError);

        // The 0-RTT packet must not be re-sealed (its protector is gone): it still carries ServerId.
        List<Datagram> sent = Drain(client, Now);
        Assert.IsTrue(sent.Count > 0, "client sent packets");
        bool sawOldId = false;
        bool sawNewId = false;
        foreach (Datagram datagram in sent)
        {
            if (IsAddressedTo(datagram.Bytes, ServerId))
            {
                sawOldId = true;
            }
            else if ((datagram.Bytes[0] & 0x80) == 0)
            {
                sawNewId = true;
            }
        }

        Assert.IsTrue(sawOldId, "the 0-RTT packet kept its retired destination ID");
        Assert.IsTrue(sawNewId, "the RETIRE_CONNECTION_ID packet went to the new ID");
    }

    private static bool IsAddressedTo(byte[] packet, byte[] id)
    {
        if ((packet[0] & 0x80) != 0)
        {
            int length = packet[5];
            return length == id.Length && packet.AsSpan(6, length).SequenceEqual(id);
        }

        return packet.Length >= 1 + id.Length && packet.AsSpan(1, id.Length).SequenceEqual(id);
    }

    private static void Connect(QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate)
    {
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true));
        server.StartServer(ServerId, certificate, Parameters(client: false));
        Pump(client, server);
        Assert.IsTrue(client.HandshakeComplete, "client handshake close {0}", client.CloseError);
        Assert.IsTrue(server.HandshakeComplete, "server handshake close {0}", server.CloseError);
    }

    private static void Handshake(QuicEarlyDataSession session, X509Certificate2 certificate, byte[]? clientPayload, bool serverAccepts)
    {
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        session.Apply(client, clientPayload, fingerprintProfile: false);
        if (serverAccepts)
        {
            session.Apply(server, default, fingerprintProfile: false);
        }

        client.StartClient(Path, ClientId, ServerId, Parameters(client: true));
        server.StartServer(ServerId, certificate, Parameters(client: false));
        Pump(client, server);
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
