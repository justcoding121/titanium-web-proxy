using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class EarlyDataTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly PathInfo Path = new([10, 0, 0, 1], 443, [10, 0, 0, 2], 50000);

    private static readonly byte[] ClientId = [0xC1, 0xC1, 0xC1, 0xC1];

    private static readonly byte[] ServerId = [0x51, 0x51, 0x51, 0x51];

    [TestMethod]
    public void AResumedConnectionSendsZeroRttAndThePeerAcceptsIt()
    {
        using X509Certificate2 certificate = Certificate();
        using var session = new QuicEarlyDataSession();
        Handshake(session, certificate, clientPayload: null, serverAccepts: true);
        byte[] early = [0xA5];
        (QuicConnectionCore client, QuicConnectionCore server) = Handshake(session, certificate, early, serverAccepts: true);
        using (client)
        using (server)
        {
            Assert.IsTrue(client.HandshakeComplete);
            Assert.IsTrue(server.HandshakeComplete);
            Assert.IsTrue(client.OfferedEarlyData);
            Assert.IsTrue(client.EarlyDataAccepted);
            Assert.IsTrue(server.EarlyDataAccepted);
            Assert.IsTrue(client.EarlyDataLacksForwardSecrecy);
            Assert.IsTrue(server.EarlyDataLacksForwardSecrecy);
            Assert.AreEqual((byte)0xA5, server.ReceivedStreamByte);
            client.SendStreamByte(0xFF);
            Pump(client, server);
            Assert.AreEqual((byte)0xA5, server.ReceivedStreamByte);
            Assert.IsTrue(server.ReceivedStreamLength > 1);
        }
    }

    [TestMethod]
    public void AServerThatDoesNotAcceptEarlyDataGetsItAfterTheHandshake()
    {
        using X509Certificate2 certificate = Certificate();
        using var session = new QuicEarlyDataSession();
        Handshake(session, certificate, clientPayload: null, serverAccepts: true);
        byte[] early = [0x3C];
        (QuicConnectionCore client, QuicConnectionCore server) = Handshake(session, certificate, early, serverAccepts: false);
        using (client)
        using (server)
        {
            Assert.IsTrue(client.HandshakeComplete);
            Assert.IsFalse(client.IsClosed);
            Assert.IsFalse(server.IsClosed);
            Assert.IsFalse(client.EarlyDataAccepted);
            Assert.IsFalse(server.EarlyDataAccepted);
            Assert.IsTrue(client.EarlyDataLacksForwardSecrecy);
            Assert.IsFalse(server.EarlyDataLacksForwardSecrecy);
            Assert.AreEqual((byte)0x3C, server.ReceivedStreamByte);
        }
    }

    [TestMethod]
    public void AReplayedTicketRejectsZeroRttAndTheBytesArriveAtOneRtt()
    {
        using X509Certificate2 certificate = Certificate();
        using var session = new QuicEarlyDataSession();
        session.RetainFirstTicket = true;
        Handshake(session, certificate, clientPayload: null, serverAccepts: true);
        byte[] early = [0x44];
        (QuicConnectionCore first, QuicConnectionCore firstServer) = Handshake(session, certificate, early, serverAccepts: true);
        using (first)
        using (firstServer)
        {
            Assert.IsTrue(first.EarlyDataAccepted);
            Assert.AreEqual((byte)0x44, firstServer.ReceivedStreamByte);
        }

        (QuicConnectionCore client, QuicConnectionCore server) = Handshake(session, certificate, early, serverAccepts: true);
        using (client)
        using (server)
        {
            Assert.IsTrue(client.HandshakeComplete);
            Assert.IsFalse(client.IsClosed);
            Assert.IsFalse(client.EarlyDataAccepted);
            Assert.IsFalse(server.EarlyDataAccepted);
            Assert.AreEqual((byte)0x44, server.ReceivedStreamByte);
        }
    }

    [TestMethod]
    public void EarlyDataIsNotOfferedWhenTheCallerDoesNotAsk()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        byte[] parameters = Parameters(client: true);
        client.StartClient(Path, ClientId, ServerId, parameters);
        server.StartServer(ServerId, certificate, Parameters(client: false));
        Assert.IsFalse(client.OfferedEarlyData);
        Pump(client, server);
        Assert.IsTrue(client.HandshakeComplete);
        Assert.IsFalse(client.EarlyDataAccepted);
        Assert.IsFalse(client.EarlyDataLacksForwardSecrecy);
        Assert.AreEqual(parameters.Length, Parameters(client: true).Length);
    }

    [TestMethod]
    public void AFingerprintProfileSuppressesZeroRtt()
    {
        using X509Certificate2 certificate = Certificate();
        using var session = new QuicEarlyDataSession();
        Handshake(session, certificate, clientPayload: null, serverAccepts: true);
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        session.Apply(client, [0x01], fingerprintProfile: true);
        session.Apply(server, default, fingerprintProfile: false);
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true));
        server.StartServer(ServerId, certificate, Parameters(client: false));
        Assert.IsFalse(client.OfferedEarlyData);
        Pump(client, server);
        Assert.IsTrue(client.HandshakeComplete);
        Assert.IsFalse(client.EarlyDataAccepted);
        Assert.IsFalse(client.EarlyDataLacksForwardSecrecy);
    }

    [TestMethod]
    public void ATicketFromAnotherProcessFallsBackToAFullHandshake()
    {
        using X509Certificate2 certificate = Certificate();
        using var issued = new QuicEarlyDataSession();
        Handshake(issued, certificate, clientPayload: null, serverAccepts: true);
        using var fresh = new QuicEarlyDataSession();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        issued.Apply(client, [0x5A], fingerprintProfile: false);
        fresh.Apply(server, default, fingerprintProfile: false);
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true));
        server.StartServer(ServerId, certificate, Parameters(client: false));
        Pump(client, server);
        Assert.IsFalse(client.IsClosed, "client closed " + client.CloseError);
        Assert.IsFalse(server.IsClosed, "server closed " + server.CloseError);
        Assert.IsTrue(client.HandshakeComplete);
        Assert.IsTrue(server.HandshakeComplete);
        Assert.IsFalse(server.EarlyDataAccepted);
        Assert.AreEqual((byte)0x5A, server.ReceivedStreamByte);
    }

    [TestMethod]
    public void RejectedZeroRttCoalescedAheadOfHandshakeStillCompletes()
    {
        using X509Certificate2 certificate = Certificate();
        using var session = new QuicEarlyDataSession();
        Handshake(session, certificate, clientPayload: null, serverAccepts: true);
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        session.Apply(client, [0x11], fingerprintProfile: false);
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true));
        server.StartServer(ServerId, certificate, Parameters(client: false));

        byte[] buffer = new byte[16384];
        byte[]? zeroRtt = null;
        for (int i = 0; i < 8; i++)
        {
            int count = client.PollTransmit(Now, buffer, out PathInfo path);
            if (count <= 0)
            {
                break;
            }

            if ((buffer[0] & 0x80) != 0 && LongHeaderType(buffer[0]) == QuicPacketKind.ZeroRtt)
            {
                zeroRtt = buffer[..count];
                continue;
            }

            server.HandleDatagram(Now, buffer.AsSpan(0, count), path);
        }

        if (zeroRtt is not byte[] savedZero)
        {
            Assert.Fail("the resumed client did not stage 0-RTT");
            return;
        }

        bool deliveredHandshake = false;
        for (int round = 0; round < 8 && !deliveredHandshake; round++)
        {
            Deliver(server, client, buffer);
            while (true)
            {
                int count = client.PollTransmit(Now, buffer, out PathInfo path);
                if (count <= 0)
                {
                    break;
                }

                if ((buffer[0] & 0x80) != 0 && LongHeaderType(buffer[0]) == QuicPacketKind.ZeroRtt)
                {
                    continue;
                }

                if ((buffer[0] & 0x80) != 0 && LongHeaderType(buffer[0]) == QuicPacketKind.Handshake)
                {
                    var coalesced = new byte[savedZero.Length + count];
                    savedZero.CopyTo(coalesced, 0);
                    buffer.AsSpan(0, count).CopyTo(coalesced.AsSpan(savedZero.Length));
                    server.HandleDatagram(Now, coalesced, path);
                    deliveredHandshake = true;
                    break;
                }

                server.HandleDatagram(Now, buffer.AsSpan(0, count), path);
            }
        }

        Assert.IsTrue(deliveredHandshake, "the client Handshake was not coalesced behind rejected 0-RTT");
        Pump(client, server);

        Assert.IsFalse(server.IsClosed, "server closed " + server.CloseError);
        Assert.IsTrue(server.HandshakeComplete);
        Assert.IsTrue(client.HandshakeComplete);
        Assert.IsFalse(server.EarlyDataAccepted);
        Assert.AreEqual((byte)0x11, server.ReceivedStreamByte);
    }

    private static QuicPacketKind LongHeaderType(byte first) => (QuicPacketKind)((first >> 4) & 0x03);

    private static void Deliver(QuicConnectionCore from, QuicConnectionCore to, byte[] buffer)
    {
        while (from.PollTransmit(Now, buffer, out PathInfo path) is int count && count > 0)
        {
            to.HandleDatagram(Now, buffer.AsSpan(0, count), path);
        }
    }

    private static (QuicConnectionCore Client, QuicConnectionCore Server) Handshake(QuicEarlyDataSession session, X509Certificate2 certificate, byte[]? clientPayload, bool serverAccepts)
    {
        var client = new QuicConnectionCore();
        var server = new QuicConnectionCore();
        session.Apply(client, clientPayload, fingerprintProfile: false);
        if (serverAccepts)
        {
            session.Apply(server, default, fingerprintProfile: false);
        }

        client.StartClient(Path, ClientId, ServerId, Parameters(client: true));
        server.StartServer(ServerId, certificate, Parameters(client: false));
        Pump(client, server);
        return (client, server);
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
