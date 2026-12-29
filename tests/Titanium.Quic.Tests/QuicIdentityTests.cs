using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicIdentityTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly PathInfo Path = new([10, 0, 0, 1], 443, [10, 0, 0, 2], 50000);

    private static readonly PathInfo Other = new([10, 0, 0, 1], 443, [10, 0, 0, 3], 50001);

    private static readonly byte[] ClientId = [0xC1, 0xC1, 0xC1, 0xC1];

    private static readonly byte[] ServerId = [0x51, 0x51, 0x51, 0x51];

    private static readonly byte[] RetryToken = [0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88];

    private static readonly byte[] ResetToken =
    [
        0xA5, 0xA5, 0xA5, 0xA5, 0xA5, 0xA5, 0xA5, 0xA5,
        0x5A, 0x5A, 0x5A, 0x5A, 0x5A, 0x5A, 0x5A, 0x5A,
    ];

    [TestMethod]
    public void ARetryRoundTripUsesTheNewDestinationConnectionId()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true, reset: false));
        server.StartServer(ServerId, certificate, Parameters(client: false, reset: false));
        server.ArmRetry(RetryToken);
        byte[] buffer = new byte[16384];
        int first = client.PollTransmit(Now, buffer, out PathInfo path);
        Assert.IsTrue(first > 0);
        server.HandleDatagram(Now, buffer.AsSpan(0, first), path);
        int retry = server.PollTransmit(Now, buffer, out path);
        Assert.IsTrue(retry > 0);
        Assert.AreEqual(0xF0, buffer[0]);
        client.HandleDatagram(Now, buffer.AsSpan(0, retry), path);
        int second = client.PollTransmit(Now, buffer, out path);
        Assert.IsTrue(second > 0);
        var reader = new QuicDatagramReader(buffer.AsSpan(0, second), 0);
        Assert.IsTrue(reader.TryRead(out QuicPacket packet));
        Assert.AreEqual(QuicPacketKind.Initial, packet.Kind);
        Assert.AreEqual(8, packet.DestinationConnectionId.Length);
        CollectionAssert.AreEqual(RetryToken, packet.Token.ToArray());
        server.HandleDatagram(Now, buffer.AsSpan(0, second), path);
        Assert.IsNotNull(server.ReceivedInitialToken);
        CollectionAssert.AreEqual(RetryToken, server.ReceivedInitialToken);
    }

    [TestMethod]
    public void ARetryWithABadTagIsIgnored()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true, reset: false));
        server.StartServer(ServerId, certificate, Parameters(client: false, reset: false));
        server.ArmRetry(RetryToken);
        byte[] buffer = new byte[16384];
        int first = client.PollTransmit(Now, buffer, out PathInfo path);
        server.HandleDatagram(Now, buffer.AsSpan(0, first), path);
        int retry = server.PollTransmit(Now, buffer, out path);
        buffer[retry - 1] ^= 0xFF;
        client.HandleDatagram(Now, buffer.AsSpan(0, retry), path);
        Assert.AreEqual(0, client.PollTransmit(Now, buffer, out _));
        Assert.IsFalse(client.IsClosed);
    }

    [TestMethod]
    public void ANewTokenIsUsedOnTheNextConnection()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true, reset: false));
        server.StartServer(ServerId, certificate, Parameters(client: false, reset: false));
        Pump(client, server);
        byte[] token = [0x71, 0x72, 0x73, 0x74];
        server.SendNewToken(token);
        Pump(client, server);
        Assert.IsNotNull(client.IssuedNewToken);
        CollectionAssert.AreEqual(token, client.IssuedNewToken);

        using var next = new QuicConnectionCore();
        next.StartClient(Path, ClientId, ServerId, Parameters(client: true, reset: false), new QuicConnectionCore.ClientStartOptions { Token = token });
        byte[] buffer = new byte[16384];
        int count = next.PollTransmit(Now, buffer, out _);
        Assert.IsTrue(count > 0);
        var reader = new QuicDatagramReader(buffer.AsSpan(0, count), 0);
        Assert.IsTrue(reader.TryRead(out QuicPacket packet));
        CollectionAssert.AreEqual(token, packet.Token.ToArray());
    }

    [TestMethod]
    public void AStatelessResetClosesWithoutDecrypting()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true, reset: true));
        server.StartServer(ServerId, certificate, Parameters(client: false, reset: true));
        Pump(client, server);
        byte[] bogus = new byte[48];
        bogus[0] = 0x40;
        ResetToken.CopyTo(bogus.AsSpan(^16));
        client.HandleDatagram(Now, bogus, Path);
        Assert.IsTrue(client.ClosedByStatelessReset);
        byte[] buffer = new byte[256];
        Assert.AreEqual(0, client.PollTransmit(Now, buffer, out _));
    }

    [TestMethod]
    public void AResetTokenForARetiredServerConnectionIdIsIgnored()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        byte[] original = [0x27, 0x27, 0x27, 0x27, 0x27, 0x27, 0x27, 0x27];
        var serverParameters = new QuicTransportParameters
        {
            InitialSourceConnectionId = ServerId,
            OriginalDestinationConnectionId = original,
            StatelessResetToken = (byte[])ResetToken.Clone(),
        };
        byte[] serverEncoded = new byte[256];
        int serverWritten = QuicTransportParametersCodec.Write(serverParameters, serverEncoded);
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true, reset: false));
        server.StartServer(ServerId, certificate, serverEncoded.AsSpan(0, serverWritten));

        // The simulator uses one ID for the server's source and the original destination.
        // Separate them here and mark the original destination as used, as a real Initial packet does.
        System.Reflection.FieldInfo originalField = typeof(QuicConnectionCore).GetField("_originalDestinationId", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        originalField.SetValue(client, original);
        object ids = typeof(QuicConnectionCore).GetField("_ids", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(client)!;
        var used = (System.Collections.Generic.List<byte[]>)typeof(QuicIdentity).GetField("_used", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(ids)!;
        used.Add(original);

        Pump(client, server);
        Assert.IsTrue(client.HandshakeComplete, "client handshake close {0}", client.CloseError);
        Assert.IsTrue(server.HandshakeComplete, "server handshake close {0}", server.CloseError);

        server.IssueConnectionId(retirePriorTo: 1);
        byte[] buffer = new byte[16384];
        int count = server.PollTransmit(Now, buffer, out PathInfo path);
        Assert.IsTrue(count > 0, "server NEW_CONNECTION_ID datagram");
        client.HandleDatagram(Now, buffer.AsSpan(0, count), path);
        Assert.IsFalse(client.IsClosed, "client close {0}", client.CloseError);

        byte[] bogus = new byte[48];
        bogus[0] = 0x40;
        ResetToken.CopyTo(bogus.AsSpan(^16));
        client.HandleDatagram(Now, bogus, Path);
        Assert.IsFalse(client.ClosedByStatelessReset, "reset token of the retired server connection ID closed the client");
        Assert.IsFalse(client.IsClosed);
    }

    [TestMethod]
    public void APathChallengeValidatesTheNewPath()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true, reset: false));
        server.StartServer(ServerId, certificate, Parameters(client: false, reset: false));
        Pump(client, server);
        Assert.IsFalse(client.IsPathValidated(Other));
        byte[] sink = new byte[16384];
        while (client.PollTransmit(Now, sink, out _) > 0)
        {
        }

        while (server.PollTransmit(Now, sink, out _) > 0)
        {
        }

        client.SendPathChallenge(Other);
        byte[] buffer = new byte[2048];
        int challenge = client.PollTransmit(Now, buffer, out PathInfo path);
        Assert.IsTrue(challenge >= 1200);
        Assert.IsTrue(path.Equals(Other));
        server.HandleDatagram(Now, buffer.AsSpan(0, challenge), path);
        int response = server.PollTransmit(Now, buffer, out path);
        Assert.IsTrue(response > 0);
        client.HandleDatagram(Now, buffer.AsSpan(0, response), path);
        Assert.IsTrue(client.IsPathValidated(Other));
    }

    [TestMethod]
    public void ANewConnectionIdIsAccepted()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true, reset: false));
        server.StartServer(ServerId, certificate, Parameters(client: false, reset: false));
        Pump(client, server);
        Assert.AreEqual(1, client.PeerConnectionIds);
        server.IssueConnectionId();
        Pump(client, server);
        Assert.AreEqual(2, client.PeerConnectionIds);
        Assert.IsFalse(client.IsClosed);
    }

    [TestMethod]
    public void TheLowestLiveSequenceIsTheSendTarget()
    {
        var ids = new QuicIdentity();
        var retire = new System.Collections.Generic.List<ulong>();
        byte[] current = PeerId(1);
        byte[] spare = PeerId(3);
        Assert.IsTrue(ids.TryAddPeer(1, 0, current, ResetToken, retire, out _));
        Assert.IsTrue(ids.TryAddPeer(3, 0, spare, ResetToken, retire, out _));
        CollectionAssert.AreEqual(current, ids.ActivePeer());

        byte[] replacement = PeerId(4);
        Assert.IsTrue(ids.TryAddPeer(4, 2, replacement, ResetToken, retire, out _));
        CollectionAssert.AreEqual(spare, ids.ActivePeer());
    }

    [TestMethod]
    public void ASparePeerConnectionIdStaysOffTheSendPath()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        client.StartClient(Path, ClientId, ServerId, LimitedParameters(client: true));
        server.StartServer(ServerId, certificate, LimitedParameters(client: false));
        Pump(client, server);
        Assert.IsTrue(client.HandshakeComplete, "client closed 0x" + client.CloseError.ToString("x"));
        server.IssueConnectionId();
        Pump(client, server);
        Assert.AreEqual(2, client.PeerConnectionIds);
        client.SendStreamByte(0x2A);
        byte[] buffer = new byte[2048];
        int count = client.PollTransmit(Now, buffer, out _);
        Assert.IsTrue(count > 1 + ServerId.Length, "no application datagram");
        Assert.AreEqual(0, buffer[0] & 0x80, "the application datagram is a short header");
        CollectionAssert.AreEqual(ServerId, buffer.AsSpan(1, ServerId.Length).ToArray());
    }

    [TestMethod]
    public void AnEmptyOrRepeatedPeerIdIsNotStoredTwice()
    {
        var ids = new QuicIdentity();
        ids.AddPeer([]);
        ids.AddPeer(ServerId);
        ids.AddPeer(ServerId);
        Assert.AreEqual(1, ids.PeerActive);
        CollectionAssert.AreEqual(ServerId, ids.ActivePeer());
    }

    [TestMethod]
    public void TheNinthConnectionIdIsRejected()
    {
        var ids = new QuicIdentity();
        var retire = new System.Collections.Generic.List<ulong>();
        for (ulong sequence = 0; sequence < QuicIdentity.ActiveLimit; sequence++)
        {
            Assert.IsTrue(ids.TryAddPeer(sequence, 0, PeerId(sequence), ResetToken, retire, out ulong error));
            Assert.AreEqual(0UL, error);
        }

        Assert.IsFalse(ids.TryAddPeer(QuicIdentity.ActiveLimit, 0, PeerId(QuicIdentity.ActiveLimit), ResetToken, retire, out ulong limit));
        Assert.AreEqual(QuicIdentity.ConnectionIdLimitError, limit);
        Assert.AreEqual(QuicIdentity.ActiveLimit, ids.PeerActive);
    }

    [TestMethod]
    public void AMinimumStatelessResetMatchesOnce()
    {
        var ids = new QuicIdentity();
        var retire = new System.Collections.Generic.List<ulong>();
        byte[] first = PeerId(1);
        byte[] second = PeerId(2);
        Assert.IsTrue(ids.TryAddPeer(1, 0, first, ResetToken, retire, out _));
        Assert.IsTrue(ids.TryAddPeer(2, 0, second, ResetToken, retire, out _));
        ids.MarkUsed(first);
        ids.MarkUsed(second);
        byte[] datagram = new byte[21];
        ResetToken.CopyTo(datagram.AsSpan(datagram.Length - 16));
        Assert.IsTrue(ids.MatchesReset(datagram));
        Assert.IsFalse(ids.MatchesReset(datagram.AsSpan(0, 20).ToArray()));
    }

    [TestMethod]
    public void AResetTokenForTheOriginalDestinationIsNotTheSendTarget()
    {
        var ids = new QuicIdentity();
        byte[] server = [0x13, 0x92, 0xE0, 0x5D, 0x63, 0xCA, 0xAF, 0xD8, 0x27];
        byte[] original = [0xD2, 0x45, 0x1C, 0x73, 0x83, 0x1C, 0x94, 0xB9];
        ids.AddPeer(server);
        ids.RememberResetToken(original, ResetToken);
        CollectionAssert.AreEqual(server, ids.ActivePeer());
        Assert.AreEqual(1, ids.PeerActive);
        ids.MarkUsed(original);
        byte[] datagram = new byte[40];
        ResetToken.CopyTo(datagram.AsSpan(datagram.Length - 16));
        Assert.IsTrue(ids.MatchesReset(datagram));
    }

    [TestMethod]
    public void MarkUsedByteArrayFastPathTracksRepeatedAndRotatedIds()
    {
        var ids = new QuicIdentity();
        var retire = new System.Collections.Generic.List<ulong>();
        byte[] first = PeerId(1);
        byte[] second = PeerId(2);
        byte[] token1 = (byte[])ResetToken.Clone();
        byte[] token2 = (byte[])ResetToken.Clone();
        token2[0] ^= 0xFF;
        Assert.IsTrue(ids.TryAddPeer(1, 0, first, token1, retire, out _));
        Assert.IsTrue(ids.TryAddPeer(2, 0, second, token2, retire, out _));

        byte[] reset1 = new byte[40];
        token1.CopyTo(reset1.AsSpan(reset1.Length - 16));
        byte[] reset2 = new byte[40];
        token2.CopyTo(reset2.AsSpan(reset2.Length - 16));

        ids.MarkUsed([]);
        Assert.IsFalse(ids.MatchesReset(reset1));
        Assert.IsFalse(ids.MatchesReset(reset2));

        ids.MarkUsed(first);
        ids.MarkUsed(first);
        Assert.IsTrue(ids.MatchesReset(reset1));
        Assert.IsFalse(ids.MatchesReset(reset2));

        ids.MarkUsed(second);
        ids.MarkUsed(second);
        Assert.IsTrue(ids.MatchesReset(reset1));
        Assert.IsTrue(ids.MatchesReset(reset2));
    }

    [TestMethod]
    public void RetiringTheLastConnectionIdClosesTheConnection()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true, reset: false));
        server.StartServer(ServerId, certificate, Parameters(client: false, reset: false));
        Pump(client, server);
        client.RetireConnectionId(0);
        Pump(client, server);
        Assert.IsTrue(server.IsClosed);
        Assert.AreEqual(QuicFrameReader.ProtocolViolation, server.CloseError);
    }

    private static void Pump(QuicConnectionCore left, QuicConnectionCore right)
    {
        byte[] buffer = new byte[16384];
        for (int i = 0; i < 12; i++)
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

    private static byte[] PeerId(ulong sequence)
    {
        byte[] id = new byte[8];
        id[0] = (byte)sequence;
        return id;
    }

    private static byte[] LimitedParameters(bool client)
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

        byte[] buffer = new byte[256];
        int written = QuicTransportParametersCodec.Write(parameters, buffer);
        return buffer[..written];
    }

    private static byte[] Parameters(bool client, bool reset)
    {
        var parameters = new QuicTransportParameters
        {
            InitialSourceConnectionId = client ? ClientId : ServerId,
        };
        if (!client)
        {
            parameters.OriginalDestinationConnectionId = ServerId;
            if (reset)
            {
                parameters.StatelessResetToken = (byte[])ResetToken.Clone();
            }
        }

        byte[] buffer = new byte[256];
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
