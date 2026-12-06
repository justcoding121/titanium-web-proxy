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
