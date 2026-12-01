using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

/// <summary>
/// The receive core takes a batch of 1-RTT datagrams one pass for the opens and one pass for the frames. It must end in the same state that
/// one datagram at a time ends in: the same stream bytes, the same acknowledgement, and the same fall back for a datagram it cannot take.
/// </summary>
[TestClass]
public sealed class QuicReceiveCoreBatchTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly PathInfo Path = new([10, 0, 0, 1], 443, [10, 0, 0, 2], 50000);

    private static readonly byte[] ClientId = [0xC1, 0xC1, 0xC1, 0xC1];

    private static readonly byte[] ServerId = [0x51, 0x51, 0x51, 0x51];

    private readonly struct Datagrams : IQuicDatagramList
    {
        private readonly List<byte[]> _items;

        internal Datagrams(List<byte[]> items) => _items = items;

        public ReadOnlySpan<byte> this[int index] => _items[index];
    }

    [TestMethod]
    public void AnInOrderBatchDeliversTheBytesAndOneAcknowledgement()
    {
        byte[] payload = Pattern(9000);
        (QuicConnectionCore client, QuicConnectionCore server, DateTimeOffset time) = Connect();
        using (client)
        using (server)
        {
            List<byte[]> flight = Flight(client, server, payload, time);
            Assert.IsTrue(flight.Count >= 4, "the flight must hold several datagrams");
            server.HoldAcknowledgement();
            Assert.AreEqual(flight.Count, server.HandleBatch(time, new Datagrams(flight), 0, flight.Count, Path));
            Assert.IsFalse(server.IsClosed);
            CollectionAssert.AreEqual(payload.AsSpan(0, server.ReceivedStreamLength).ToArray(), server.ReceivedStream);
            Assert.IsTrue(server.ReceivedStreamLength > 4000);
            server.ReleaseAcknowledgement();
            byte[] buffer = new byte[2048];
            int ack = server.PollTransmit(time, buffer, out _);
            Assert.IsTrue(ack > 0, "a batch of in-order packets is acknowledged once, when the hold ends");
            Assert.AreEqual(0, server.PollTransmit(time, buffer, out _));
            client.HandleDatagram(time, buffer.AsSpan(0, ack), Path);
            Assert.AreEqual(0, client.BytesInFlight);
        }
    }

    [TestMethod]
    public void ABatchAndTheSameDatagramsOneAtATimeStageTheSameAcknowledgement()
    {
        byte[] payload = Pattern(7000);
        int batchedAck;
        byte[] batchedBytes;
        {
            (QuicConnectionCore client, QuicConnectionCore server, DateTimeOffset time) = Connect();
            using (client)
            using (server)
            {
                List<byte[]> flight = Flight(client, server, payload, time);
                server.HoldAcknowledgement();
                Assert.AreEqual(flight.Count, server.HandleBatch(time, new Datagrams(flight), 0, flight.Count, Path));
                server.ReleaseAcknowledgement();
                batchedAck = DrainLengths(server, time);
                batchedBytes = server.ReceivedStream;
            }
        }

        int singleAck;
        byte[] singleBytes;
        {
            (QuicConnectionCore client, QuicConnectionCore server, DateTimeOffset time) = Connect();
            using (client)
            using (server)
            {
                List<byte[]> flight = Flight(client, server, payload, time);
                server.HoldAcknowledgement();
                foreach (byte[] datagram in flight)
                {
                    server.HandleDatagram(time, datagram, Path);
                }

                server.ReleaseAcknowledgement();
                singleAck = DrainLengths(server, time);
                singleBytes = server.ReceivedStream;
            }
        }

        Assert.AreEqual(singleAck, batchedAck, "the same acknowledgement datagrams, by count and total size");
        CollectionAssert.AreEqual(singleBytes, batchedBytes);
    }

    [TestMethod]
    public void ADatagramThatDoesNotOpenEndsTheBatchBeforeItAndTheRestStillGoThrough()
    {
        byte[] payload = Pattern(9000);
        (QuicConnectionCore client, QuicConnectionCore server, DateTimeOffset time) = Connect();
        using (client)
        using (server)
        {
            List<byte[]> flight = Flight(client, server, payload, time);
            int bad = flight.Count / 2;
            flight[bad][^3] ^= 0x01;
            Assert.AreEqual(bad, server.HandleBatch(time, new Datagrams(flight), 0, flight.Count, Path));
            Assert.IsFalse(server.IsClosed);

            // The caller hands the datagram it could not take to the one-datagram path, which drops it, and asks again for the rest.
            server.HandleDatagram(time, flight[bad], Path);
            Assert.IsFalse(server.IsClosed);
            int rest = flight.Count - bad - 1;
            Assert.AreEqual(rest, server.HandleBatch(time, new Datagrams(flight), bad + 1, rest, Path));
            Assert.IsFalse(server.IsClosed);
        }
    }

    [TestMethod]
    public void AReplayedDatagramEndsTheBatchBeforeIt()
    {
        byte[] payload = Pattern(7000);
        (QuicConnectionCore client, QuicConnectionCore server, DateTimeOffset time) = Connect();
        using (client)
        using (server)
        {
            List<byte[]> flight = Flight(client, server, payload, time);
            Assert.IsTrue(flight.Count >= 4);
            flight.Insert(3, flight[2]);
            Assert.AreEqual(3, server.HandleBatch(time, new Datagrams(flight), 0, flight.Count, Path));
            Assert.IsFalse(server.IsClosed);
            server.HandleDatagram(time, flight[3], Path);
            int rest = flight.Count - 4;
            Assert.AreEqual(rest, server.HandleBatch(time, new Datagrams(flight), 4, rest, Path));
            CollectionAssert.AreEqual(payload.AsSpan(0, server.ReceivedStreamLength).ToArray(), server.ReceivedStream);
        }
    }

    [TestMethod]
    public void PacketsOutOfOrderInOneBatchAreReassembled()
    {
        byte[] payload = Pattern(9000);
        (QuicConnectionCore client, QuicConnectionCore server, DateTimeOffset time) = Connect();
        using (client)
        using (server)
        {
            List<byte[]> flight = Flight(client, server, payload, time);
            Assert.IsTrue(flight.Count >= 5);
            (flight[1], flight[3]) = (flight[3], flight[1]);
            server.HoldAcknowledgement();
            Assert.AreEqual(flight.Count, server.HandleBatch(time, new Datagrams(flight), 0, flight.Count, Path));
            Assert.IsFalse(server.IsClosed);
            CollectionAssert.AreEqual(payload.AsSpan(0, server.ReceivedStreamLength).ToArray(), server.ReceivedStream);
            Assert.IsTrue(server.ReceivedStreamLength > 4000);
        }
    }

    [TestMethod]
    public void NothingIsTakenBeforeTheHandshakeIsDone()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true));
        server.StartServer(ServerId, certificate, Parameters(client: false));
        byte[] buffer = new byte[16384];
        int count = client.PollTransmit(Now, buffer, out _);
        Assert.IsTrue(count > 0);
        var list = new List<byte[]> { buffer.AsSpan(0, count).ToArray() };
        Assert.AreEqual(0, server.HandleBatch(Now, new Datagrams(list), 0, 1, Path));
        Assert.AreEqual(0, server.ReceivedStreamLength);
    }

    [TestMethod]
    public void AConnectionThatClosedTakesNoBatch()
    {
        byte[] payload = Pattern(5000);
        (QuicConnectionCore client, QuicConnectionCore server, DateTimeOffset time) = Connect();
        using (client)
        using (server)
        {
            List<byte[]> flight = Flight(client, server, payload, time);
            server.Close(0);
            Assert.IsTrue(server.IsClosed);
            Assert.AreEqual(0, server.HandleBatch(time, new Datagrams(flight), 0, flight.Count, Path));
        }
    }

    [TestMethod]
    public void ARunTakenInOneStepMatchesTheFramesTakenOneAtATime()
    {
        byte[] data = Pattern(5000);
        byte[] source = new byte[data.Length + 30];
        var segments = new List<QuicSegment>();
        int at = 7;
        int[] sizes = [1200, 1200, 1200, 1200, 200];
        foreach (int size in sizes)
        {
            data.AsSpan(segments.Count == 0 ? 0 : (int)Sum(segments), size).CopyTo(source.AsSpan(at));
            segments.Add(new QuicSegment(at, size));
            at += size + 3;
        }

        foreach (long start in new long[] { 0, 5, 1L << 20, int.MaxValue - 2500, int.MaxValue + 1000L })
        {
            var one = new QuicFlow();
            one.SetLocal(Parameters(), client: false);
            one.SetPeer(Parameters());
            var run = new QuicFlow();
            run.SetLocal(Parameters(), client: false);
            run.SetPeer(Parameters());
            Assert.IsTrue(one.TryAllocateRemote(unidirectional: false, out ulong id));
            Assert.IsTrue(run.TryAllocateRemote(unidirectional: false, out ulong sameId));
            Assert.AreEqual(id, sameId);
            one.FastForwardReceiveForTest(id, start, ahead: 1 << 20);
            run.FastForwardReceiveForTest(id, start, ahead: 1 << 20);
            ulong offset = (ulong)start;
            foreach (QuicSegment segment in segments)
            {
                Assert.IsTrue(one.AcceptStream(id, offset, source.AsSpan(segment.Start, segment.Length), out _));
                offset += (ulong)segment.Length;
            }

            Assert.IsTrue(run.AcceptStreamRun(id, (ulong)start, source, segments.ToArray(), data.Length, out _));
            byte[] left = new byte[data.Length];
            byte[] right = new byte[data.Length];
            Assert.AreEqual(data.Length, one.CopyDelivered(id, start, left));
            Assert.AreEqual(data.Length, run.CopyDelivered(id, start, right));
            CollectionAssert.AreEqual(left, right);
            CollectionAssert.AreEqual(data, right);
            Assert.AreEqual(one.ReceivedCount, run.ReceivedCount);
        }
    }

    [TestMethod]
    public void ARunThatStartsAheadOfTheCursorIsHeldAndDeliveredWhenTheGapFills()
    {
        byte[] data = Pattern(3000);
        var flow = new QuicFlow();
        flow.SetLocal(Parameters(), client: false);
        flow.SetPeer(Parameters());
        Assert.IsTrue(flow.TryAllocateRemote(unidirectional: false, out ulong id));
        QuicSegment[] segments = [new QuicSegment(0, 1000), new QuicSegment(1000, 1000)];
        Assert.IsTrue(flow.AcceptStreamRun(id, 1000, data, segments, 2000, out _));
        byte[] buffer = new byte[3000];
        Assert.AreEqual(0, flow.CopyDelivered(id, 0, buffer));
        Assert.IsTrue(flow.AcceptStream(id, 0, data.AsSpan(0, 1000), out _));
        Assert.AreEqual(3000, flow.CopyDelivered(id, 0, buffer));
        CollectionAssert.AreEqual(data.AsSpan(0, 1000).ToArray(), buffer.AsSpan(0, 1000).ToArray());
    }

    [TestMethod]
    public void ARunPastTheStreamLimitIsRefusedWithTheFlowControlError()
    {
        byte[] data = Pattern(3000);
        var flow = new QuicFlow();
        QuicTransportParameters small = Parameters();
        small.InitialMaxStreamDataBidiRemote = 2500;
        flow.SetLocal(small, client: false);
        flow.SetPeer(Parameters());
        Assert.IsTrue(flow.TryAllocateRemote(unidirectional: false, out ulong id));
        QuicSegment[] segments = [new QuicSegment(0, 1500), new QuicSegment(1500, 1500)];
        Assert.IsFalse(flow.AcceptStreamRun(id, 0, data, segments, 3000, out ulong error));
        Assert.AreEqual(QuicFlow.FlowControlError, error);
    }

    [TestMethod]
    public void ARunThatEndsWithTheFinClosesTheStreamAtItsFinalSize()
    {
        byte[] data = Pattern(2400);
        var flow = new QuicFlow();
        flow.SetLocal(Parameters(), client: false);
        flow.SetPeer(Parameters());
        Assert.IsTrue(flow.TryAllocateRemote(unidirectional: false, out ulong id));
        QuicSegment[] segments = [new QuicSegment(0, 1200), new QuicSegment(1200, 1200)];
        Assert.IsTrue(flow.AcceptStreamRun(id, 0, data, segments, 2400, out _, fin: true));
        Assert.IsTrue(flow.IsStreamReadClosed(id, 2400));
        Assert.IsFalse(flow.IsStreamReadClosed(id, 2399));
        Assert.IsFalse(flow.AcceptStreamRun(id, 2400, data, [new QuicSegment(0, 10)], 10, out ulong error, fin: true));
        Assert.AreEqual(QuicFlow.FinalSizeError, error);
    }

    private static long Sum(List<QuicSegment> segments)
    {
        long total = 0;
        foreach (QuicSegment segment in segments)
        {
            total += segment.Length;
        }

        return total;
    }

    // Everything the client can send now, as datagrams. The server never sees them until the test hands them over.
    private static List<byte[]> Flight(QuicConnectionCore client, QuicConnectionCore server, byte[] payload, DateTimeOffset time)
    {
        Assert.IsTrue(client.SendStream(0, payload) > 0);
        var flight = new List<byte[]>();
        byte[] buffer = new byte[16384];
        while (client.PollTransmit(time, buffer, out _) is int count && count > 0)
        {
            flight.Add(buffer.AsSpan(0, count).ToArray());
        }

        Assert.IsFalse(server.IsClosed);
        return flight;
    }

    private static int DrainLengths(QuicConnectionCore core, DateTimeOffset time)
    {
        byte[] buffer = new byte[2048];
        int total = 0;
        int packets = 0;
        while (core.PollTransmit(time, buffer, out _) is int count && count > 0)
        {
            total += count;
            packets++;
        }

        return packets * 100000 + total;
    }

    private static (QuicConnectionCore Client, QuicConnectionCore Server, DateTimeOffset Time) Connect()
    {
        X509Certificate2 certificate = Certificate();
        var client = new QuicConnectionCore();
        var server = new QuicConnectionCore();
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true));
        server.StartServer(ServerId, certificate, Parameters(client: false));
        var sim = new QuicSimulator();
        DateTimeOffset time = Now;
        byte[] buffer = new byte[16384];
        for (int step = 0; step < 400 && !(client.HandshakeComplete && server.HandshakeComplete); step++)
        {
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

            time += TimeSpan.FromMilliseconds(5);
            client.HandleTimeout(time);
            server.HandleTimeout(time);
        }

        Assert.IsTrue(client.HandshakeComplete && server.HandshakeComplete);

        // Clear whatever the handshake left to send, so the flight a test builds holds only what the test wrote.
        while (client.PollTransmit(time, buffer, out _) > 0)
        {
        }

        while (server.PollTransmit(time, buffer, out _) > 0)
        {
        }

        return (client, server, time);
    }

    private static byte[] Pattern(int length)
    {
        var payload = new byte[length];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i % 251);
        }

        return payload;
    }

    private static byte[] Parameters(bool client)
    {
        var parameters = new QuicTransportParameters
        {
            InitialSourceConnectionId = client ? ClientId : ServerId,
            InitialMaxData = 1 << 20,
            InitialMaxStreamDataBidiLocal = 1 << 20,
            InitialMaxStreamDataBidiRemote = 1 << 20,
            InitialMaxStreamsBidi = 4,
            InitialMaxStreamsUni = 4,
        };
        if (!client)
        {
            parameters.OriginalDestinationConnectionId = ServerId;
        }

        byte[] buffer = new byte[512];
        int written = QuicTransportParametersCodec.Write(parameters, buffer);
        return buffer[..written];
    }

    private static QuicTransportParameters Parameters()
    {
        return new QuicTransportParameters
        {
            InitialMaxData = 1 << 20,
            InitialMaxStreamDataBidiLocal = 1 << 20,
            InitialMaxStreamDataBidiRemote = 1 << 20,
            InitialMaxStreamDataUni = 1 << 20,
            InitialMaxStreamsBidi = 16,
            InitialMaxStreamsUni = 16,
        };
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}
