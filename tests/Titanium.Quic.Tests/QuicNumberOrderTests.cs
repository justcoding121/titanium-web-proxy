using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicNumberOrderTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly PathInfo Path = new([10, 0, 0, 1], 443, [10, 0, 0, 2], 50000);

    private static readonly byte[] ClientId = [0xC1, 0xC1, 0xC1, 0xC1];

    private static readonly byte[] ServerId = [0x51, 0x51, 0x51, 0x51];

    [TestMethod]
    public void ABlockedDataPacketOvertakenByAcksLeavesWithANewNumberAndIsNotDeclaredLost()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);
        Clear(client, server, Now);

        int bodyLength = (int)Math.Min(client.CongestionWindow, 60000);
        Assert.IsTrue(bodyLength > 3000, "window too small: " + client.CongestionWindow);
        byte[] body = new byte[bodyLength];
        for (int i = 0; i < body.Length; i++)
        {
            body[i] = (byte)(i * 7 + 3);
        }

        Assert.AreEqual(body.Length, client.SendStream(4, body));
        List<Datagram> flight = Drain(client, Now);
        Assert.IsTrue(flight.Count >= 2, "flight packets " + flight.Count);
        Assert.IsTrue(client.StagedLiveForTest >= 1, "a blocked staged packet");
        Assert.AreEqual(0, client.PollTransmit(Now, new byte[16384], out _), "data is blocked by the window");
        ulong highestBeforeAcks = client.LastSentApplication;

        List<Datagram> clientAcks = [];
        for (int round = 0; round < 3; round++)
        {
            for (int k = 0; k < 2; k++)
            {
                Assert.AreEqual(1, server.SendStream(1, [(byte)(0x40 + round * 2 + k)]));
                Deliver(client, Drain(server, Now), Now);
            }

            List<Datagram> ack = Drain(client, Now);
            Assert.AreEqual(1, ack.Count, "one ACK-only packet leaves while data is blocked, round " + round);
            clientAcks.AddRange(ack);
            Deliver(server, ack, Now);
        }

        ulong highestBeforeData = client.LastSentApplication;
        Assert.IsTrue(highestBeforeData > highestBeforeAcks, "acknowledgements took higher numbers");
        Assert.IsTrue(client.StagedLiveForTest >= 1, "data still staged");

        Deliver(server, flight, Now);
        List<Datagram> serverAck = Drain(server, Now);
        Assert.IsTrue(serverAck.Count > 0, "server acknowledgement");
        Deliver(client, serverAck, Now);
        Assert.AreEqual(0, client.BytesInFlight, "window opened");
        long windowAfterOpen = client.CongestionWindow;

        List<Datagram> data = Drain(client, Now);
        Assert.AreEqual(1, data.Count, "the blocked data packet leaves alone");
        ulong sentNumber = client.LastSentApplication;
        Assert.IsTrue(
            sentNumber > highestBeforeData,
            "data number " + sentNumber + " must be higher than all sent before (" + highestBeforeData + ")");
        Deliver(server, data, Now);
        Assert.AreEqual(body.Length, server.AvailableDelivered(4, 0), "peer received the whole body");
        byte[] received = new byte[body.Length];
        Assert.AreEqual(body.Length, server.CopyDelivered(4, 0, received));
        CollectionAssert.AreEqual(body, received);

        DateTimeOffset due = Now + QuicLossRecovery.MaxAckDelay;
        server.HandleTimeout(due);
        List<Datagram> ackOfData = Drain(server, due);
        Assert.IsTrue(ackOfData.Count > 0, "peer acknowledgement");
        Deliver(client, ackOfData, due);
        Assert.AreEqual(0, client.DeclaredLost, "no packet was wrongly declared lost");
        Assert.IsTrue(client.CongestionWindow >= windowAfterOpen, "window was cut: " + client.CongestionWindow + " from " + windowAfterOpen);
    }

    [TestMethod]
    public void AnOvertakenPacketIsResealedWithTheCurrentKeyPhase()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);
        DateTimeOffset at = Now.AddMilliseconds(50);
        client.SendStreamByte(0x01);
        client.SendStreamByte(0x02);
        Pump(client, server);
        PumpAt(client, server, at);
        Clear(client, server, at);

        int bodyLength = (int)Math.Min(client.CongestionWindow, 60000);
        byte[] body = new byte[bodyLength];
        for (int i = 0; i < body.Length; i++)
        {
            body[i] = (byte)(i * 13 + 5);
        }

        Assert.AreEqual(body.Length, client.SendStream(4, body));
        List<Datagram> flight = Drain(client, at);
        Assert.IsTrue(flight.Count >= 2, "flight packets " + flight.Count);
        Assert.IsTrue(client.StagedLiveForTest >= 1, "a blocked staged packet");
        ulong highestBeforeAcks = client.LastSentApplication;

        for (int round = 0; round < 3; round++)
        {
            for (int k = 0; k < 2; k++)
            {
                Assert.AreEqual(1, server.SendStream(1, [(byte)(0x50 + round * 2 + k)]));
                Deliver(client, Drain(server, at), at);
            }

            List<Datagram> ack = Drain(client, at);
            Assert.AreEqual(1, ack.Count, "one ACK-only packet leaves while data is blocked, round " + round);
            Deliver(server, ack, at);
        }

        ulong highestBeforeData = client.LastSentApplication;
        Assert.IsTrue(highestBeforeData > highestBeforeAcks, "acknowledgements took higher numbers");
        Assert.IsTrue(client.TryInitiateKeyUpdate(), "key update, confirmed=" + client.HandshakeConfirmed);
        Assert.IsTrue(client.SendKeyPhase, "new key phase is in force");

        Deliver(server, flight, at);
        List<Datagram> serverAck = Drain(server, at);
        Assert.IsTrue(serverAck.Count > 0, "server acknowledgement");
        Deliver(client, serverAck, at);
        long windowAfterOpen = client.CongestionWindow;

        List<Datagram> data = Drain(client, at);
        Assert.AreEqual(1, data.Count, "the blocked data packet leaves alone");
        ulong sentNumber = client.LastSentApplication;
        Assert.IsTrue(
            sentNumber > highestBeforeData,
            "data number " + sentNumber + " must be higher than all sent before (" + highestBeforeData + ")");
        Deliver(server, data, at);
        Assert.IsFalse(server.IsClosed, "server close 0x" + server.CloseError.ToString("x"));
        Assert.IsTrue(server.SendKeyPhase, "the peer accepted the new key phase");
        Assert.AreEqual(body.Length, server.AvailableDelivered(4, 0), "peer received the whole body");
        byte[] received = new byte[body.Length];
        Assert.AreEqual(body.Length, server.CopyDelivered(4, 0, received));
        CollectionAssert.AreEqual(body, received);

        DateTimeOffset due = at + QuicLossRecovery.MaxAckDelay;
        server.HandleTimeout(due);
        List<Datagram> ackOfData = Drain(server, due);
        Assert.IsTrue(ackOfData.Count > 0, "peer acknowledgement");
        Deliver(client, ackOfData, due);
        Assert.AreEqual(0, client.DeclaredLost, "no packet was wrongly declared lost");
        Assert.IsTrue(client.CongestionWindow >= windowAfterOpen, "window was cut: " + client.CongestionWindow + " from " + windowAfterOpen);
    }

    [TestMethod]
    public void SeveralOvertakenStagedPacketsLeaveInOrderWithRisingNumbers()
    {
        using X509Certificate2 certificate = Certificate();
        var controller = new CappedController();
        using var client = new QuicConnectionCore(controller);
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);
        Clear(client, server, Now);

        byte[] body = new byte[4000];
        for (int i = 0; i < body.Length; i++)
        {
            body[i] = (byte)(i * 17 + 9);
        }

        controller.Cap = long.MaxValue;
        Assert.AreEqual(body.Length, client.SendStream(4, body));
        Assert.IsTrue(client.StagedLiveForTest >= 3, "several staged packets: " + client.StagedLiveForTest);
        controller.Cap = 0;
        Assert.AreEqual(0, Drain(client, Now).Count, "the window holds every staged packet");

        for (int round = 0; round < 3; round++)
        {
            for (int k = 0; k < 2; k++)
            {
                Assert.AreEqual(1, server.SendStream(1, [(byte)(0x60 + round * 2 + k)]));
                Deliver(client, Drain(server, Now), Now);
            }

            List<Datagram> ack = Drain(client, Now);
            Assert.AreEqual(1, ack.Count, "one ACK-only packet leaves while data is blocked, round " + round);
            Deliver(server, ack, Now);
        }

        ulong highest = client.LastSentApplication;
        controller.Cap = long.MaxValue;
        List<Datagram> data = [];
        byte[] buffer = new byte[16384];
        while (true)
        {
            int count = client.PollTransmit(Now, buffer, out PathInfo path);
            if (count <= 0)
            {
                break;
            }

            ulong number = client.LastSentApplication;
            Assert.IsTrue(number > highest, "packet " + data.Count + " number " + number + " must exceed " + highest);
            highest = number;
            var copy = new byte[count];
            buffer.AsSpan(0, count).CopyTo(copy);
            data.Add(new Datagram(copy, path));
        }

        Assert.IsTrue(data.Count >= 2, "several packets left: " + data.Count);
        Deliver(server, data, Now);
        Assert.AreEqual(body.Length, server.AvailableDelivered(4, 0), "peer received the whole body");
        byte[] received = new byte[body.Length];
        Assert.AreEqual(body.Length, server.CopyDelivered(4, 0, received));
        CollectionAssert.AreEqual(body, received);

        DateTimeOffset due = Now + QuicLossRecovery.MaxAckDelay;
        server.HandleTimeout(due);
        Deliver(client, Drain(server, due), due);
        Assert.AreEqual(0, client.DeclaredLost, "no packet was declared lost");
    }

    [TestMethod]
    public void NoNumberIsUsedTwiceOverAMixedRunWithAKeyUpdate()
    {
        using X509Certificate2 certificate = Certificate();
        var controller = new CappedController();
        using var client = new QuicConnectionCore(controller);
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);
        DateTimeOffset warm = Now.AddMilliseconds(50);
        client.SendStreamByte(0x01);
        client.SendStreamByte(0x02);
        Pump(client, server);
        PumpAt(client, server, warm);
        Clear(client, server, warm);

        var allNumbers = new HashSet<ulong>();
        var byPhase = new Dictionary<bool, HashSet<ulong>>
        {
            [false] = [],
            [true] = [],
        };
        int seals = 0;
        client.OneRttSealedForTest = (number, phase) =>
        {
            seals++;
            Assert.IsTrue(allNumbers.Add(number), "packet number " + number + " was used twice");
            Assert.IsTrue(byPhase[phase].Add(number), "packet number " + number + " was used twice with key phase " + phase);
        };

        const int Rounds = 16;
        byte[] expected = new byte[3000 * Rounds];
        int expectedAt = 0;
        bool updated = false;
        for (int round = 0; round < Rounds; round++)
        {
            DateTimeOffset time = Now.AddMilliseconds(100 + round * 50);
            byte[] chunk = new byte[3000];
            for (int i = 0; i < chunk.Length; i++)
            {
                chunk[i] = (byte)(round * 31 + i * 7);
            }

            chunk.CopyTo(expected, expectedAt);
            expectedAt += chunk.Length;
            controller.Cap = long.MaxValue;
            Assert.AreEqual(chunk.Length, client.SendStream(4, chunk));
            controller.Cap = 0;
            Assert.AreEqual(0, Drain(client, time).Count, "data is blocked by the window, round " + round);

            for (int k = 0; k < 2; k++)
            {
                Assert.AreEqual(1, server.SendStream(1, [(byte)(round * 2 + k)]));
                Deliver(client, Drain(server, time), time);
            }

            List<Datagram> ackOnly = Drain(client, time);
            Assert.AreEqual(1, ackOnly.Count, "one ACK-only packet, round " + round);
            Deliver(server, ackOnly, time);

            if (round == 7)
            {
                Assert.IsTrue(client.TryInitiateKeyUpdate(), "key update at round 7, confirmed=" + client.HandshakeConfirmed);
                updated = true;
                Assert.IsTrue(client.SendKeyPhase);
            }

            controller.Cap = long.MaxValue;
            List<Datagram> data = Drain(client, time);
            Assert.IsTrue(data.Count > 0, "data leaves, round " + round);
            Deliver(server, data, time);
            DateTimeOffset due = time + QuicLossRecovery.MaxAckDelay;
            server.HandleTimeout(due);
            Deliver(client, Drain(server, due), due);
            Assert.IsFalse(client.IsClosed, "client closed round " + round + " 0x" + client.CloseError.ToString("x"));
            Assert.IsFalse(server.IsClosed, "server closed round " + round + " 0x" + server.CloseError.ToString("x"));
        }

        Assert.IsTrue(updated, "the key update ran");
        Assert.IsTrue(seals > 0, "seals recorded");
        Assert.AreEqual(expected.Length, server.AvailableDelivered(4, 0), "peer received every byte");
        byte[] received = new byte[expected.Length];
        Assert.AreEqual(expected.Length, server.CopyDelivered(4, 0, received));
        CollectionAssert.AreEqual(expected, received);
    }

    [TestMethod]
    public void APacketThatWasNotOvertakenIsNotSealedAgain()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);
        Clear(client, server, Now);

        var numbers = new List<ulong>();
        int seals = 0;
        client.OneRttSealedForTest = (number, _) =>
        {
            seals++;
            numbers.Add(number);
        };

        byte[] payload = [1, 2, 3, 4];
        Assert.AreEqual(payload.Length, client.SendStream(4, payload));
        Assert.IsTrue(client.StagedLiveForTest >= 1, "one staged packet");
        ulong stagedNumber = client.StagedFrontNumberForTest;
        int sealsAtStage = seals;
        Assert.AreEqual(1, sealsAtStage, "one seal when staged");
        Assert.AreEqual(stagedNumber, numbers[^1]);

        Deliver(server, Drain(client, Now), Now);
        Assert.AreEqual(stagedNumber, client.LastSentApplication, "the packet kept its number");
        Assert.AreEqual(sealsAtStage, seals, "a packet that was not overtaken was sealed again");
        Assert.AreEqual(payload.Length, server.AvailableDelivered(4, 0));
    }

    private sealed class CappedController : ICongestionController
    {
        private readonly QuicNewReno _inner = new();

        internal long Cap { get; set; } = long.MaxValue;

        public long CongestionWindow => _inner.CongestionWindow < Cap ? _inner.CongestionWindow : Cap;

        public long BytesInFlight => _inner.BytesInFlight;

        public long MinimumWindow => _inner.MinimumWindow;

        public bool InSlowStart => _inner.InSlowStart;

        public void OnSent(int bytes) => _inner.OnSent(bytes);

        public void OnAcked(int bytes, DateTimeOffset sent, DateTimeOffset now, bool grow) => _inner.OnAcked(bytes, sent, now, grow);

        public void OnLost(int bytes, DateTimeOffset sent, DateTimeOffset now, bool persistentCongestion) =>
            _inner.OnLost(bytes, sent, now, persistentCongestion);

        public void OnDiscarded(int bytes) => _inner.OnDiscarded(bytes);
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
