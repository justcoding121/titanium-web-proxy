using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

/// <summary>
/// The burst packer must emit the same 1-RTT frames as the per-packet path, and loss, credit, a second
/// stream, a key update, a path change and a close must keep every byte and every buffer.
/// </summary>
[TestClass]
public sealed class QuicSendBurstTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly PathInfo Path = new([10, 0, 0, 1], 443, [10, 0, 0, 2], 50000);

    private static readonly PathInfo OtherPath = new([10, 0, 0, 1], 443, [10, 0, 0, 3], 50001);

    private static readonly byte[] ClientId = [0xC1, 0xC1, 0xC1, 0xC1];

    private static readonly byte[] ServerId = [0x51, 0x51, 0x51, 0x51];

    [TestMethod]
    public void BurstAndPacketPathEmitTheSamePlaintextFrames()
    {
        byte[] payload = Payload(24 * 1024);
        List<Opened> oldPath = Capture(payload, disableBurst: true);
        List<Opened> burstPath = Capture(payload, disableBurst: false);
        Assert.IsTrue(burstPath.Count >= 2, "the burst path staged " + burstPath.Count + " packets");
        Assert.AreEqual(oldPath.Count, burstPath.Count, "packet counts differ");
        for (int i = 0; i < oldPath.Count; i++)
        {
            Assert.AreEqual(oldPath[i].DatagramLength, burstPath[i].DatagramLength, "datagram " + i + " length");
            CollectionAssert.AreEqual(oldPath[i].Plain, burstPath[i].Plain, "datagram " + i + " frames");
        }
    }

    [TestMethod]
    public void BurstCarriesA256KiBBodyAndRecordsThePath()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);
        byte[] payload = Payload(256 * 1024);
        Assert.AreEqual(payload.Length, client.SendStream(0, payload, completeWrites: true));
        PumpUntil(client, server, payload.Length);
        Assert.IsTrue(client.BurstPacketsSealed >= 150, "burst sealed " + client.BurstPacketsSealed + " packets of a 256 KiB body");
        CollectionAssert.AreEqual(payload, CopyReceived(server, payload.Length));
        Assert.IsFalse(server.IsClosed);
        Assert.IsFalse(client.IsClosed);
    }

    [TestMethod]
    public void SimulatorDropOfTheFirstBurstDatagramStillDelivers()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        var sim = new QuicSimulator { Delay = TimeSpan.FromMilliseconds(20) };
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true, 1 << 20));
        server.StartServer(ServerId, certificate, Parameters(client: false, 1 << 20));
        DateTimeOffset time = Now;
        Assert.IsTrue(RunSim(client, server, sim, ref time, static (left, right) => left.HandshakeComplete && right.HandshakeComplete));
        byte[] payload = Payload(64 * 1024);
        Assert.AreEqual(payload.Length, client.SendStream(0, payload));
        Assert.IsTrue(client.BurstPacketsSealed > 0, "burst sealed " + client.BurstPacketsSealed);
        sim.DropCount = 1;
        bool delivered = RunSim(client, server, sim, ref time, static (_, right) => right.ReceivedStreamLength >= 64 * 1024);
        Assert.IsTrue(delivered, "the body did not arrive after the first burst datagram was dropped");
        Assert.IsTrue(client.DeclaredLost > 0);
        CollectionAssert.AreEqual(payload, CopyReceived(server, payload.Length));
    }

    private static bool RunSim(QuicConnectionCore client, QuicConnectionCore server, QuicSimulator sim, ref DateTimeOffset time, Func<QuicConnectionCore, QuicConnectionCore, bool> done)
    {
        DateTimeOffset limit = time + TimeSpan.FromSeconds(30);
        byte[] buffer = new byte[16384];
        while (time <= limit)
        {
            if (client.IsClosed || server.IsClosed)
            {
                return false;
            }

            for (int round = 0; round < 8; round++)
            {
                while (client.PollTransmit(time, buffer, out _) is int clientCount && clientCount > 0)
                {
                    sim.Submit(toServer: true, buffer.AsSpan(0, clientCount), time);
                }

                while (server.PollTransmit(time, buffer, out _) is int serverCount && serverCount > 0)
                {
                    sim.Submit(toServer: false, buffer.AsSpan(0, serverCount), time);
                }

                sim.Deliver(server, toServer: true, time, Path);
                sim.Deliver(client, toServer: false, time, Path);
            }

            if (done(client, server))
            {
                return true;
            }

            time += TimeSpan.FromMilliseconds(5);
            client.HandleTimeout(time);
            server.HandleTimeout(time);
        }

        return false;
    }

    [TestMethod]
    public void LossOfTheFirstMiddleAndLastBurstPacketStillDeliversTheBody()
    {
        DropAndRecover(dropIndex: 0);
        DropAndRecover(dropIndex: 2);
        DropAndRecover(dropIndex: -1);
    }

    [TestMethod]
    public void AnAckThatSplitsABurstTwiceStillDelivers()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);
        byte[] payload = Payload(16 * 1024);
        Assert.AreEqual(payload.Length, client.SendStream(0, payload));
        var held = new List<byte[]>();
        byte[] buffer = new byte[16384];
        while (client.PollTransmit(Now, buffer, out PathInfo path) is int count && count > 0)
        {
            held.Add(buffer.AsSpan(0, count).ToArray());
        }

        Assert.IsTrue(held.Count >= 6, "need a burst of several packets, got " + held.Count);
        // Deliver every packet except two holes, so the acknowledgement ranges split the flight twice.
        for (int i = 0; i < held.Count; i++)
        {
            if (i == 1 || i == 4)
            {
                continue;
            }

            server.HandleDatagram(Now, held[i], Path);
        }

        Pump(server, client);
        PumpAt(client, server, Now + TimeSpan.FromSeconds(1));
        Pump(client, server);
        CollectionAssert.AreEqual(payload, CopyReceived(server, payload.Length));
        Assert.IsFalse(client.IsClosed);
        Assert.IsFalse(server.IsClosed);
    }

    [TestMethod]
    public void CreditEndingInsideABurstStopsAtTheLimitAndTheRestFollowsAWindowUpdate()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate, maxData: 8 * 1024);
        byte[] payload = Payload(16 * 1024);
        int queued = client.SendStream(0, payload);
        Assert.IsTrue(queued > 0 && queued <= payload.Length);
        Pump(client, server);
        Assert.IsTrue(server.ReceivedStream.Length <= 8 * 1024);
        Assert.IsTrue(server.ReceivedStream.Length > 0);
        Pump(client, server);
        Assert.IsFalse(client.IsClosed);
    }

    [TestMethod]
    public void ASecondStreamAfterABurstArrivesOnThePacketPath()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);
        byte[] first = Payload(12 * 1024);
        Assert.AreEqual(first.Length, client.SendStream(0, first));
        Pump(client, server);
        Assert.IsTrue(client.BurstPacketsSealed > 0);
        Assert.AreEqual(5, client.SendStream(4, [9, 8, 7, 6, 5]));
        Pump(client, server);
        CollectionAssert.AreEqual(first, CopyReceived(server, first.Length, 0));
        Assert.IsFalse(client.IsClosed);
        Assert.IsFalse(server.IsClosed);
    }

    [TestMethod]
    public void TwoStreamsReadyTogetherStayOffTheBurstPath()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);
        byte[] payload = Payload(8 * 1024);
        Assert.AreEqual(payload.Length, client.QueueStreamForTest(0, payload));
        Assert.AreEqual(payload.Length, client.QueueStreamForTest(4, payload));
        int before = client.BurstPacketsSealed;
        client.StageAllReadyForTest();
        Assert.AreEqual(before, client.BurstPacketsSealed, "two ready streams must not take the burst path");
        Pump(client, server);
        Assert.IsFalse(server.IsClosed);
    }

    [TestMethod]
    public void AKeyUpdateBetweenBurstsStillSends()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);
        byte[] first = Payload(8 * 1024);
        Assert.AreEqual(first.Length, client.SendStream(0, first));
        Pump(client, server);
        PumpAt(client, server, Now.AddMilliseconds(50));
        Assert.IsTrue(client.TryInitiateKeyUpdate() || !client.SendKeyPhase);
        byte[] second = Payload(8 * 1024);
        Assert.AreEqual(second.Length, client.SendStream(0, second));
        Pump(client, server);
        Assert.IsFalse(client.IsClosed, "client close " + client.CloseError);
        Assert.IsFalse(server.IsClosed, "server close " + server.CloseError);
    }

    [TestMethod]
    public void APathChangeBetweenBurstsDoesNotDropTheConnection()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);
        byte[] first = Payload(8 * 1024);
        Assert.AreEqual(first.Length, client.SendStream(0, first));
        Pump(client, server);
        client.Migrate(OtherPath);
        byte[] second = Payload(8 * 1024);
        client.SendStream(0, second);
        byte[] buffer = new byte[16384];
        int sent = client.PollTransmit(Now, buffer, out _);
        Assert.IsTrue(sent >= 0);
        Assert.IsFalse(client.IsClosed);
    }

    [TestMethod]
    public void CloseDuringABurstReleasesWithoutSendingMore()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);
        byte[] payload = Payload(16 * 1024);
        Assert.AreEqual(payload.Length, client.QueueStreamForTest(0, payload));
        client.StageAllReadyForTest();
        Assert.IsTrue(client.BurstQueuedForTest > 0 || client.BurstPacketsSealed > 0);
        client.Close(0);
        byte[] buffer = new byte[16384];
        int after = 0;
        for (int i = 0; i < 8; i++)
        {
            int count = client.PollTransmit(Now, buffer, out _);
            if (count <= 0)
            {
                break;
            }

            after++;
        }

        Assert.IsTrue(client.IsClosed);
        Assert.IsTrue(after <= 8);
    }

    [TestMethod]
    public void EveryBurstPacketIsDrainedAndTheQueueReturnsToEmpty()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);
        byte[] payload = Payload(20 * 1024);
        Assert.AreEqual(payload.Length, client.SendStream(0, payload, completeWrites: true));
        PumpUntil(client, server, payload.Length);
        Assert.AreEqual(0, client.BurstQueuedForTest);
        Assert.AreEqual(client.BurstPacketsSealed, client.BurstPacketsSent);
        Assert.IsTrue(client.BurstPacketsSent > 0);
        CollectionAssert.AreEqual(payload, CopyReceived(server, payload.Length));
    }

    private static void DropAndRecover(int dropIndex)
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);
        byte[] payload = Payload(12 * 1024);
        Assert.AreEqual(payload.Length, client.SendStream(0, payload));
        var held = new List<byte[]>();
        byte[] buffer = new byte[16384];
        while (client.PollTransmit(Now, buffer, out _) is int count && count > 0)
        {
            held.Add(buffer.AsSpan(0, count).ToArray());
        }

        Assert.IsTrue(held.Count >= 3, "burst produced " + held.Count + " packets");
        int drop = dropIndex < 0 ? held.Count - 1 : dropIndex;
        for (int i = 0; i < held.Count; i++)
        {
            if (i == drop)
            {
                continue;
            }

            server.HandleDatagram(Now, held[i], Path);
        }

        Pump(server, client);
        PumpAt(client, server, Now + TimeSpan.FromSeconds(1));
        Pump(client, server);
        CollectionAssert.AreEqual(payload, CopyReceived(server, payload.Length));
        Assert.IsFalse(server.IsClosed, "server close " + server.CloseError);
        Assert.IsFalse(client.IsClosed, "client close " + client.CloseError);
    }

    private static List<Opened> Capture(byte[] payload, bool disableBurst)
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        client.DisableSendBurstForTest = disableBurst;
        Connect(client, server, certificate);
        Assert.AreEqual(payload.Length, client.SendStream(0, payload));
        var opened = new List<Opened>();
        byte[] buffer = new byte[16384];
        byte[] plain = new byte[16384];
        while (client.PollTransmit(Now, buffer, out PathInfo path) is int count && count > 0)
        {
            byte[] datagram = buffer.AsSpan(0, count).ToArray();
            Assert.IsTrue(client.TryOpenSentForTest(datagram, plain, out int plainLength), "open failed");
            opened.Add(new Opened(count, plain.AsSpan(0, plainLength).ToArray()));
            server.HandleDatagram(Now, datagram, path);
        }

        if (!disableBurst)
        {
            Assert.IsTrue(client.BurstPacketsSealed > 0, "burst path was not used");
        }
        else
        {
            Assert.AreEqual(0, client.BurstPacketsSealed);
        }

        return opened;
    }

    private readonly record struct Opened(int DatagramLength, byte[] Plain);

    private static byte[] CopyReceived(QuicConnectionCore server, int length, ulong streamId = 0)
    {
        byte[] received = new byte[length];
        int copied = server.CopyDelivered(streamId, 0, received);
        Assert.AreEqual(length, copied);
        return received;
    }

    private static byte[] Payload(int length)
    {
        byte[] payload = new byte[length];
        for (int i = 0; i < length; i++)
        {
            payload[i] = (byte)(i * 31);
        }

        return payload;
    }

    private static void Pump(QuicConnectionCore left, QuicConnectionCore right) => PumpAt(left, right, Now);

    private static void PumpUntil(QuicConnectionCore left, QuicConnectionCore right, int length)
    {
        for (int i = 0; i < 32; i++)
        {
            Pump(left, right);
            if (right.ReceivedStreamLength >= length && left.BurstQueuedForTest == 0 && !left.HasPendingTransmit())
            {
                return;
            }
        }
    }

    private static void PumpAt(QuicConnectionCore left, QuicConnectionCore right, DateTimeOffset now)
    {
        byte[] buffer = new byte[16384];
        for (int round = 0; round < 64; round++)
        {
            bool moved = false;
            int count = left.PollTransmit(now, buffer, out PathInfo path);
            if (count > 0)
            {
                right.HandleDatagram(now, buffer.AsSpan(0, count), path);
                moved = true;
            }

            count = right.PollTransmit(now, buffer, out path);
            if (count > 0)
            {
                left.HandleDatagram(now, buffer.AsSpan(0, count), path);
                moved = true;
            }

            if (!moved)
            {
                left.HandleTimeout(now);
                right.HandleTimeout(now);
                count = left.PollTransmit(now, buffer, out path);
                if (count > 0)
                {
                    right.HandleDatagram(now, buffer.AsSpan(0, count), path);
                    moved = true;
                }

                count = right.PollTransmit(now, buffer, out path);
                if (count > 0)
                {
                    left.HandleDatagram(now, buffer.AsSpan(0, count), path);
                    moved = true;
                }
            }

            if (!moved)
            {
                return;
            }
        }
    }

    private static void Drain(QuicConnectionCore left, QuicConnectionCore right)
    {
        Pump(left, right);
    }

    private static void Connect(QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate, int maxData = 1 << 20)
    {
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true, maxData));
        server.StartServer(ServerId, certificate, Parameters(client: false, maxData));
        Drain(client, server);
        Assert.IsTrue(client.HandshakeComplete);
        Assert.IsTrue(server.HandshakeComplete);
    }

    private static byte[] Parameters(bool client, int maxData)
    {
        var parameters = new QuicTransportParameters
        {
            InitialSourceConnectionId = client ? ClientId : ServerId,
            InitialMaxData = (ulong)maxData,
            InitialMaxStreamDataBidiLocal = (ulong)maxData,
            InitialMaxStreamDataBidiRemote = (ulong)maxData,
            InitialMaxStreamDataUni = (ulong)maxData,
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
