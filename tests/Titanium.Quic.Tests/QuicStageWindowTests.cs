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
    public void ALargeBodyWithAWindowNotAMultipleOfThePacketSizeFillsEveryPacketButTheLast()
    {
        using X509Certificate2 certificate = Certificate();
        var controller = new FixedWindowController { Window = 12000 };
        using var client = new QuicConnectionCore(controller);
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);
        Settle(client, server, Now);
        controller.Window = 5000;
        int packetSize = client.PathMtu;
        byte[] body = new byte[50000];
        Random.Shared.NextBytes(body);
        Assert.AreEqual(body.Length, client.SendStream(4, body));

        var sizes = new List<int>();
        int rounds = Transfer(client, server, body.Length, controller, sizes);
        Assert.IsTrue(rounds is > 0 and < 200, "rounds " + rounds);
        Assert.IsTrue(sizes.Count > 2, "packets " + sizes.Count);
        for (int i = 0; i < sizes.Count - 1; i++)
        {
            Assert.AreEqual(packetSize, sizes[i], "packet " + i + " of " + sizes.Count + " was " + sizes[i]);
        }

        Assert.IsTrue(sizes[^1] < packetSize, "the last packet carries the short tail, was " + sizes[^1]);
        Assert.AreEqual(body.Length, server.ReceivedStreamLength);
    }

    [TestMethod]
    public void ATailThatFitsTheRemainingRoomIsSentAtOnce()
    {
        using X509Certificate2 certificate = Certificate();
        var controller = new FixedWindowController { Window = 12000 };
        using var client = new QuicConnectionCore(controller);
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);
        Settle(client, server, Now);
        controller.Window = 5000;
        int packetSize = client.PathMtu;

        byte[] body = new byte[1173 + (3 * 1171) + 50];
        Random.Shared.NextBytes(body);
        Assert.AreEqual(body.Length, client.SendStream(4, body));

        List<Datagram> flight = Drain(client, Now);
        Assert.AreEqual(5, flight.Count, "the tail rode the same flight");
        for (int i = 0; i < 4; i++)
        {
            Assert.AreEqual(packetSize, flight[i].Bytes.Length, "packet " + i);
        }

        Assert.IsTrue(flight[4].Bytes.Length < packetSize, "the tail is the only short packet");
        Assert.IsTrue(client.BytesInFlight <= controller.CongestionWindow,
            "bytes in flight " + client.BytesInFlight + " exceeded the window " + controller.CongestionWindow);
        Deliver(server, flight, Now);
        Assert.AreEqual(body.Length, server.ReceivedStreamLength);
        CollectionAssert.AreEqual(body, server.ReceivedStream);
    }

    [TestMethod]
    public void AWindowSmallerThanOnePacketStillMakesProgress()
    {
        using X509Certificate2 certificate = Certificate();
        var controller = new FixedWindowController { Window = 12000 };
        using var client = new QuicConnectionCore(controller);
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);
        Settle(client, server, Now);
        controller.Window = 900;
        byte[] body = new byte[3000];
        Random.Shared.NextBytes(body);
        Assert.AreEqual(body.Length, client.SendStream(4, body));

        var sizes = new List<int>();
        int rounds = Transfer(client, server, body.Length, controller, sizes);
        Assert.IsTrue(rounds is > 1 and < 200, "rounds " + rounds);
        Assert.IsTrue(sizes.Count > 1, "packets " + sizes.Count);
        Assert.IsTrue(sizes.TrueForAll(size => size <= controller.CongestionWindow),
            "every packet stays inside the smaller window");
        Assert.AreEqual(body.Length, server.ReceivedStreamLength);
        CollectionAssert.AreEqual(body, server.ReceivedStream);
    }

    [TestMethod]
    public void AnAcknowledgementStagesTheRestAfterNoRoom()
    {
        using X509Certificate2 certificate = Certificate();
        var controller = new FixedWindowController { Window = 12000 };
        using var client = new QuicConnectionCore(controller);
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);
        Settle(client, server, Now);
        controller.Window = 5000;
        int packetSize = client.PathMtu;
        byte[] body = new byte[8000];
        Random.Shared.NextBytes(body);
        Assert.AreEqual(body.Length, client.SendStream(4, body));

        List<Datagram> flight = Drain(client, Now);
        Assert.AreEqual(4, flight.Count, "the window holds four full packets");
        foreach (Datagram datagram in flight)
        {
            Assert.AreEqual(packetSize, datagram.Bytes.Length, "no short packet before the acknowledgement");
        }

        Assert.IsTrue(client.BytesInFlight <= controller.CongestionWindow,
            "bytes in flight " + client.BytesInFlight + " exceeded the window " + controller.CongestionWindow);
        Assert.AreEqual(0, Drain(client, Now).Count, "the rest waits for room");
        Assert.IsTrue(client.ConnectionUnsent > 0, "the rest is still queued");

        Deliver(server, flight, Now);
        if (server.AckDeadline is DateTimeOffset due)
        {
            server.SendDueAcknowledgement(due);
        }

        List<Datagram> acks = Drain(server, Now);
        Assert.IsTrue(acks.Count > 0, "the peer acknowledged the flight");
        Deliver(client, acks, Now);
        Assert.IsTrue(client.BytesInFlight <= controller.CongestionWindow,
            "bytes in flight after the acknowledgement " + client.BytesInFlight + " exceeded the window " + controller.CongestionWindow);

        List<Datagram> rest = Drain(client, Now);
        Assert.IsTrue(rest.Count > 0, "the acknowledgement stages the rest");
        Deliver(server, rest, Now);
        Assert.AreEqual(body.Length, server.ReceivedStreamLength);
        CollectionAssert.AreEqual(body, server.ReceivedStream);
        Assert.IsTrue(client.BytesInFlight <= controller.CongestionWindow,
            "bytes in flight at the end " + client.BytesInFlight + " exceeded the window " + controller.CongestionWindow);
    }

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

    private static int Transfer(QuicConnectionCore client, QuicConnectionCore server, int bodyLength, FixedWindowController controller, List<int> sizes)
    {
        int rounds = 0;
        while (server.ReceivedStreamLength < bodyLength && rounds < 200)
        {
            DateTimeOffset now = Now.AddMilliseconds(rounds * 10);
            List<Datagram> flight = Drain(client, now);
            Assert.IsTrue(
                client.BytesInFlight <= controller.CongestionWindow,
                "client flight " + client.BytesInFlight + " exceeded the window " + controller.CongestionWindow + " in round " + rounds);
            foreach (Datagram datagram in flight)
            {
                sizes.Add(datagram.Bytes.Length);
            }

            Deliver(server, flight, now);
            if (server.AckDeadline is DateTimeOffset due)
            {
                server.SendDueAcknowledgement(due);
            }

            List<Datagram> acks = Drain(server, now);
            Deliver(client, acks, now);
            Assert.IsTrue(
                client.BytesInFlight <= controller.CongestionWindow,
                "client flight after acknowledgement " + client.BytesInFlight + " exceeded the window " + controller.CongestionWindow + " in round " + rounds);
            Assert.IsTrue(
                server.BytesInFlight <= server.CongestionWindow,
                "server flight " + server.BytesInFlight + " exceeded the window " + server.CongestionWindow + " in round " + rounds);
            rounds++;
        }

        return rounds;
    }

    private static void Settle(QuicConnectionCore left, QuicConnectionCore right, DateTimeOffset now)
    {
        for (int i = 0; i < 16; i++)
        {
            bool moved = false;
            if (left.AckDeadline is DateTimeOffset leftDue)
            {
                left.SendDueAcknowledgement(leftDue);
            }

            List<Datagram> leftFlight = Drain(left, now);
            if (leftFlight.Count > 0)
            {
                moved = true;
                Deliver(right, leftFlight, now);
            }

            if (right.AckDeadline is DateTimeOffset rightDue)
            {
                right.SendDueAcknowledgement(rightDue);
            }

            List<Datagram> rightFlight = Drain(right, now);
            if (rightFlight.Count > 0)
            {
                moved = true;
                Deliver(left, rightFlight, now);
            }

            if (!moved && left.BytesInFlight == 0 && right.BytesInFlight == 0)
            {
                break;
            }
        }
    }

    private sealed class FixedWindowController : ICongestionController
    {
        internal long Window { get; set; } = 12000;

        public long CongestionWindow => Window;

        public long BytesInFlight { get; private set; }

        public long MinimumWindow => Window;

        public bool InSlowStart => true;

        public void OnSent(int bytes) => BytesInFlight += bytes;

        public void OnAcked(int bytes, DateTimeOffset sent, DateTimeOffset now, bool grow) => Subtract(bytes);

        public void OnLost(int bytes, DateTimeOffset sent, DateTimeOffset now, bool persistentCongestion) => Subtract(bytes);

        public void OnDiscarded(int bytes) => Subtract(bytes);

        private void Subtract(int bytes)
        {
            BytesInFlight -= bytes;
            if (BytesInFlight < 0)
            {
                BytesInFlight = 0;
            }
        }
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}
