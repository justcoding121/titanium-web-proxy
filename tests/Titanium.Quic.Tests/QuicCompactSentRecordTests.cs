using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicCompactSentRecordTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly PathInfo Path = new([10, 0, 0, 1], 443, [10, 0, 0, 2], 50000);

    private static readonly byte[] ClientId = [0xC1, 0xC1, 0xC1, 0xC1];

    private static readonly byte[] ServerId = [0x51, 0x51, 0x51, 0x51];

    [TestMethod]
    public void ACompactRecordIsAtMostSixtyFourBytes()
    {
        Assert.IsTrue(Unsafe.SizeOf<QuicCompactSentRecord>() <= 64, "record is " + Unsafe.SizeOf<QuicCompactSentRecord>() + " bytes");
    }

    [TestMethod]
    public void RingAddKeepsEveryCompactField()
    {
        var ring = new QuicCompactSentRing();
        var send = new QuicSendBuffer();
        send.Write(new byte[32]);
        send.Frame(32);
        send.RetainRange(4, 8);
        ring.Add(new QuicCompactSentRecord
        {
            Number = 7,
            StreamId = 4,
            Buffer = send,
            Offset = 4,
            Length = 8,
            Flags = QuicCompactSentRecord.FlagFin,
        });

        Assert.IsTrue(ring.TryGet(7, out QuicCompactSentRecord stored));
        Assert.AreEqual(7UL, stored.Number);
        Assert.AreEqual(4UL, stored.StreamId);
        Assert.AreSame(send, stored.Buffer);
        Assert.AreEqual(4L, stored.Offset);
        Assert.AreEqual(8, stored.Length);
        Assert.IsTrue(stored.Fin);
        ring.ReleaseAll();
        send.Collect();
    }

    [TestMethod]
    public void RingGrowsDoublesAndWrapsWithoutLosingRecords()
    {
        var ring = new QuicCompactSentRing();
        var send = new QuicSendBuffer();
        send.Write(new byte[4096]);
        send.Frame(4096);
        for (int i = 0; i < 80; i++)
        {
            send.RetainRange(i, 1);
            ring.Add(new QuicCompactSentRecord { Number = (ulong)i, StreamId = 0, Buffer = send, Offset = i, Length = 1 });
        }

        Assert.IsTrue(ring.Capacity >= 128, "ring grew by doubling");
        Assert.AreEqual(80, ring.Count);

        var ranges = new QuicAckRange[1];
        ranges[0] = new QuicAckRange { Length = 9 };
        ring.Acknowledge(9, ranges, 1);
        Assert.AreEqual(70, ring.Count);
        Assert.IsTrue(ring.TryGet(10, out _));
        Assert.IsFalse(ring.TryGet(0, out _));

        for (int i = 80; i < 140; i++)
        {
            send.RetainRange(i % 4096, 1);
            ring.Add(new QuicCompactSentRecord { Number = (ulong)i, StreamId = 0, Buffer = send, Offset = i % 4096, Length = 1 });
        }

        Assert.AreEqual(130, ring.Count);
        Assert.IsTrue(ring.TryGet(139, out QuicCompactSentRecord last));
        Assert.AreEqual(139UL, last.Number);
        ring.ReleaseAll();
        Assert.AreEqual(0, ring.Count);
        send.Collect();
        Assert.AreEqual(0, send.PooledBlockCount);
    }

    [TestMethod]
    public void RingAcknowledgementHonoursGapsDuplicatesAndOverlaps()
    {
        var ring = new QuicCompactSentRing();
        var send = new QuicSendBuffer();
        send.Write(new byte[16]);
        send.Frame(16);
        for (int i = 0; i < 8; i++)
        {
            send.RetainRange(i, 1);
            ring.Add(new QuicCompactSentRecord { Number = (ulong)i, StreamId = 0, Buffer = send, Offset = i, Length = 1 });
        }

        var gap = new QuicAckRange[2];
        gap[0] = new QuicAckRange { Length = 1 };
        gap[1] = new QuicAckRange { Gap = 1, Length = 1 };
        ring.Acknowledge(7, gap, 2);
        Assert.AreEqual(4, ring.Count);
        Assert.IsTrue(ring.TryGet(4, out _));
        Assert.IsTrue(ring.TryGet(5, out _));
        Assert.IsFalse(ring.TryGet(7, out _));
        Assert.IsFalse(ring.TryGet(2, out _));
        Assert.IsTrue(ring.TryGet(0, out _));

        ring.Acknowledge(7, gap, 2);
        Assert.AreEqual(4, ring.Count);

        var overlap = new QuicAckRange[1];
        overlap[0] = new QuicAckRange { Length = 7 };
        ring.Acknowledge(7, overlap, 1);
        Assert.AreEqual(0, ring.Count);
        send.Collect();
        Assert.AreEqual(0, send.PooledBlockCount);
    }

    [TestMethod]
    public void RingClearMalformedAckAndGrowsBeyondBurstCap()
    {
        Assert.IsTrue(default(QuicCompactSentRecord).IsEmpty);
        var ring = new QuicCompactSentRing();
        var send = new QuicSendBuffer();
        send.Write(new byte[8]);
        send.Frame(8);
        send.RetainRange(0, 1);
        ring.Add(new QuicCompactSentRecord { Number = 1, StreamId = 0, Buffer = send, Offset = 0, Length = 1 });
        send.ReleaseRange(0, 1);
        ring.Clear();
        Assert.AreEqual(0, ring.Count);

        send.RetainRange(0, 1);
        send.RetainRange(1, 1);
        ring.Add(new QuicCompactSentRecord { Number = 1, StreamId = 0, Buffer = send, Offset = 0, Length = 1 });
        ring.Add(new QuicCompactSentRecord { Number = 10, StreamId = 0, Buffer = send, Offset = 1, Length = 1 });
        var badGap = new QuicAckRange[2];
        badGap[0] = new QuicAckRange { Length = 0 };
        badGap[1] = new QuicAckRange { Gap = 100, Length = 0 };
        ring.Acknowledge(10, badGap, 2);
        Assert.AreEqual(1, ring.Count);
        Assert.IsTrue(ring.TryGet(1, out _));
        ring.ReleaseAll();

        send.RetainRange(0, 1);
        send.RetainRange(1, 1);
        ring.Add(new QuicCompactSentRecord { Number = 1, StreamId = 0, Buffer = send, Offset = 0, Length = 1 });
        ring.Add(new QuicCompactSentRecord { Number = 10, StreamId = 0, Buffer = send, Offset = 1, Length = 1 });
        var badLength = new QuicAckRange[2];
        badLength[0] = new QuicAckRange { Length = 0 };
        badLength[1] = new QuicAckRange { Gap = 0, Length = 9 };
        ring.Acknowledge(10, badLength, 2);
        Assert.AreEqual(1, ring.Count);
        Assert.IsTrue(ring.TryGet(1, out _));
        ring.ReleaseAll();

        for (int i = 0; i < 2048; i++)
        {
            send.RetainRange(i % 8, 1);
            ring.Add(new QuicCompactSentRecord { Number = (ulong)i, StreamId = 0, Buffer = send, Offset = i % 8, Length = 1 });
        }

        Assert.AreEqual(2048, ring.Count);
        Assert.IsTrue(ring.Capacity >= 2048, "ring grows past the old 1024-record cap");
        Assert.IsTrue(ring.TryGet(2047, out _));
        ring.ReleaseAll();
        send.Collect();
    }

    [TestMethod]
    public void RingSparseAcknowledgementsAndWrapKeepAscendingOrder()
    {
        var ring = new QuicCompactSentRing();
        var send = new QuicSendBuffer();
        send.Write(new byte[4096]);
        send.Frame(4096);
        for (int i = 0; i < 40; i++)
        {
            send.RetainRange(i, 1);
            ring.Add(new QuicCompactSentRecord { Number = (ulong)i, StreamId = 0, Buffer = send, Offset = i, Length = 1 });
        }

        var prefix = new QuicAckRange[1];
        prefix[0] = new QuicAckRange { Length = 34 };
        ring.Acknowledge(34, prefix, 1);
        Assert.AreEqual(5, ring.Count);
        Assert.IsFalse(ring.TryGet(0, out _));
        Assert.IsTrue(ring.TryGet(35, out _));

        for (int i = 40; i < 80; i++)
        {
            send.RetainRange(i, 1);
            ring.Add(new QuicCompactSentRecord { Number = (ulong)i, StreamId = 0, Buffer = send, Offset = i, Length = 1 });
        }

        Assert.AreEqual(45, ring.Count);
        Assert.AreEqual(64, ring.Capacity, "head advance leaves room to wrap inside the same ring");
        Assert.IsTrue(ring.TryGet(35, out _));
        Assert.IsTrue(ring.TryGet(40, out _));
        Assert.IsTrue(ring.TryGet(79, out _));

        var sparse = new QuicAckRange[2];
        sparse[0] = new QuicAckRange { Length = 5 };
        sparse[1] = new QuicAckRange { Gap = 1, Length = 1 };
        ring.Acknowledge(79, sparse, 2);
        Assert.IsTrue(ring.TryGet(73, out _), "gap survivor stays live");
        Assert.IsTrue(ring.TryGet(72, out _));
        Assert.IsFalse(ring.TryGet(74, out _));
        Assert.IsFalse(ring.TryGet(71, out _));
        Assert.IsFalse(ring.TryGet(79, out _));
        Assert.AreEqual(37, ring.Count);

        Assert.IsTrue(ring.TryTake(73, out QuicCompactSentRecord taken));
        Assert.AreEqual(73UL, taken.Number);
        send.ReleaseRange(taken.Offset, taken.Length);
        Assert.IsFalse(ring.TryGet(73, out _));
        Assert.AreEqual(36, ring.Count);

        ring.ReleaseAll();
        Assert.AreEqual(0, ring.Count);
        send.Collect();
        Assert.AreEqual(0, send.PooledBlockCount);
    }

    [TestMethod]
    public void RingTryTakeLeavesTheRangeForTheRetransmission()
    {
        var ring = new QuicCompactSentRing();
        var send = new QuicSendBuffer();
        send.Write(new byte[64]);
        send.Frame(64);
        send.RetainRange(0, 4);
        ring.Add(new QuicCompactSentRecord { Number = 1, StreamId = 0, Buffer = send, Offset = 0, Length = 4 });

        Assert.IsTrue(ring.TryTake(1, out QuicCompactSentRecord taken));
        Assert.AreEqual(1UL, taken.Number);
        send.Collect();
        Assert.AreEqual(1, send.PooledBlockCount, "TryTake hands the retained stream range to the retransmission");

        send.ReleaseRange(taken.Offset, taken.Length);
        send.Collect();
        Assert.AreEqual(0, send.PooledBlockCount);
    }

    [TestMethod]
    public void RingOutOfOrderNumbersUseTheLinearFallback()
    {
        var ring = new QuicCompactSentRing();
        var send = new QuicSendBuffer();
        send.Write(new byte[16]);
        send.Frame(16);
        send.RetainRange(0, 1);
        send.RetainRange(1, 1);
        ring.Add(new QuicCompactSentRecord { Number = 10, StreamId = 0, Buffer = send, Offset = 0, Length = 1 });
        ring.Add(new QuicCompactSentRecord { Number = 1, StreamId = 0, Buffer = send, Offset = 1, Length = 1 });

        var ack = new QuicAckRange[1];
        ack[0] = new QuicAckRange { Length = 0 };
        ring.Acknowledge(10, ack, 1);
        Assert.AreEqual(1, ring.Count);
        Assert.IsFalse(ring.TryGet(10, out _));
        Assert.IsTrue(ring.TryGet(1, out _));

        ack[0] = new QuicAckRange { Length = 9 };
        ring.Acknowledge(10, ack, 1);
        Assert.AreEqual(0, ring.Count);
        send.Collect();
        Assert.AreEqual(0, send.PooledBlockCount);
    }

    [TestMethod]
    public void DrainAliasesStagedPacketsAndReturnsBorrowedBuffers()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);

        Assert.AreEqual(16, client.SendStream(4, Pattern(16)));
        client.PrepareTransmit(Now);
        Assert.IsTrue(client.PreviewTransmit(2048, out bool shared, out int length));
        Assert.IsFalse(shared, "a short packet stays on its own staged buffer");
        int pooledBeforeDrain = client.Buffers.CountForTest;
        Assert.AreEqual(length, client.DrainOne(2048, Span<byte>.Empty, out _, out ReadOnlyMemory<byte> slice, out bool aliased));
        Assert.IsTrue(aliased, "the drain hands the staged buffer out without copying it");
        Assert.IsTrue(MemoryMarshal.TryGetArray(slice, out ArraySegment<byte> segment));
        Assert.AreEqual(length, segment.Count);
        Assert.AreEqual(QuicBufferCache.SmallBytes, segment.Array!.Length);
        Assert.AreEqual(pooledBeforeDrain, client.Buffers.CountForTest, "the buffer is still owned by the send");

        client.ReleaseDrainedOwned();
        byte[] reused = client.Buffers.Rent(1);
        Assert.AreSame(segment.Array, reused, "the borrowed buffer returns to the connection slab");
        client.Buffers.Return(reused);

        Assert.AreEqual(4000, client.SendStream(4, Pattern(4000)));
        client.PrepareTransmit(Now);
        Assert.IsTrue(client.PreviewTransmit(8192, out shared, out _));
        Assert.IsTrue(shared, "a bulk packet seals into the shared flight buffer");
        int pooledBeforeFlight = client.Buffers.CountForTest;
        Assert.IsTrue(client.DrainOne(8192, Span<byte>.Empty, out _, out ReadOnlyMemory<byte> flightSlice, out aliased) > 0);
        Assert.IsTrue(aliased);
        Assert.IsTrue(MemoryMarshal.TryGetArray(flightSlice, out ArraySegment<byte> flightSegment));
        Assert.AreNotSame(segment.Array, flightSegment.Array);
        client.ReleaseDrainedOwned();
        Assert.AreEqual(pooledBeforeFlight, client.Buffers.CountForTest, "the shared flight buffer is not returned as a borrowed buffer");
        client.HoldFlight();
        client.EndFlightSend();
    }

    [TestMethod]
    public void SendBufferRangeEdgesDoNotThrow()
    {
        var empty = new QuicSendBuffer();
        empty.RetainRange(0, 4);
        empty.ReleaseRange(0, 4);
        Span<byte> none = stackalloc byte[4];
        Assert.AreEqual(0, empty.CopyTo(0, none));

        var send = new QuicSendBuffer();
        send.Write(Pattern(32));
        send.Frame(32);
        send.RetainRange(0, 0);
        send.ReleaseRange(0, 0);
        send.RetainRange(8, 0);
        send.ReleaseRange(8, 0);
        Assert.AreEqual(0, send.CopyTo(32, none));
        send.Collect();
    }

    [TestMethod]
    public void AcknowledgementsInOrderOutOfOrderGapsDuplicatesAndOverlapsReleaseOnce()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);

        byte[] data = Pattern(8000);
        Assert.AreEqual(data.Length, client.SendStream(0, data));
        PumpData(client, server);
        Assert.IsTrue(client.LiveCompactRecords > 0, "STREAM packets take the compact path");
        CollectionAssert.AreEqual(data, server.ReceivedStream);

        DateTimeOffset ackAt = Now + TimeSpan.FromMilliseconds(30);
        PumpAcks(server, client, ackAt);
        Assert.AreEqual(0, client.LiveCompactRecords);

        Assert.AreEqual(200, client.SendStream(0, Pattern(200)));
        PumpData(client, server);
        int afterSend = client.LiveCompactRecords;
        PumpAcks(server, client, ackAt);
        PumpAcks(server, client, ackAt);
        Assert.AreEqual(0, client.LiveCompactRecords);

        Assert.AreEqual(4000, client.SendStream(0, Pattern(4000)));
        PumpData(client, server);
        int live = client.LiveCompactRecords;
        Assert.IsTrue(live >= 2);
        PumpAcks(server, client, ackAt);
        PumpAcks(server, client, ackAt);
        Assert.AreEqual(0, client.LiveCompactRecords);
    }

    [TestMethod]
    public void LossThenLateAcknowledgementOfTheSamePacketReleasesOnce()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);

        byte[] data = Pattern(6000);
        Assert.AreEqual(data.Length, client.SendStream(0, data));
        byte[] held = [];
        int heldLength = 0;
        PathInfo heldPath = default;
        byte[] buffer = new byte[16384];
        int datagrams = 0;
        int count;
        while ((count = client.PollTransmit(Now, buffer, out PathInfo path)) > 0)
        {
            datagrams++;
            if (datagrams == 1)
            {
                held = buffer.AsSpan(0, count).ToArray();
                heldLength = count;
                heldPath = path;
                continue;
            }

            server.HandleDatagram(Now, buffer.AsSpan(0, count), path);
        }

        Assert.IsTrue(heldLength > 0);
        PumpAcks(server, client);
        DateTimeOffset later = Now + TimeSpan.FromMilliseconds(400);
        client.HandleTimeout(later);
        PumpData(client, server, later);
        PumpAcks(server, client, later);

        server.HandleDatagram(later, held.AsSpan(0, heldLength), heldPath);
        PumpAcks(server, client, later);
        CollectionAssert.AreEqual(data, server.ReceivedStream);
        Assert.AreEqual(0, client.LiveCompactRecords);
        Assert.IsFalse(client.IsClosed);
    }

    [TestMethod]
    public void RetransmittedStreamBytesMatchTheOriginalIncludingFin()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);

        byte[] data = Pattern(3500);
        Assert.AreEqual(data.Length, client.SendStream(0, data, completeWrites: true));
        byte[] buffer = new byte[16384];
        int dropped = 0;
        int count;
        while ((count = client.PollTransmit(Now, buffer, out PathInfo path)) > 0)
        {
            if (dropped == 0)
            {
                dropped++;
                continue;
            }

            server.HandleDatagram(Now, buffer.AsSpan(0, count), path);
        }

        PumpAcks(server, client);
        DateTimeOffset later = Now + TimeSpan.FromMilliseconds(400);
        Assert.IsTrue(client.HandleTimeout(later));
        PumpData(client, server, later);
        PumpAcks(server, client, later);
        CollectionAssert.AreEqual(data, server.ReceivedStream);
        Assert.AreEqual(0, client.LiveCompactRecords);
    }

    [TestMethod]
    public void ProbeTimeoutResendsAFinalFinThatIsNotTheOldestPacket()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);

        Assert.IsTrue(client.CompactRingCapacity >= 64);
        byte[] first = Pattern(3500);
        Assert.AreEqual(first.Length, client.SendStream(0, first, completeWrites: true));
        byte[] later = Pattern(800);
        Assert.AreEqual(later.Length, client.SendStream(4, later));
        byte[] buffer = new byte[16384];
        int delivered = 0;
        int count;
        while ((count = client.PollTransmit(Now, buffer, out PathInfo path)) > 0)
        {
            if (delivered == 0)
            {
                server.HandleDatagram(Now, buffer.AsSpan(0, count), path);
            }

            delivered++;
        }

        Assert.IsTrue(delivered > 2, "need a FIN packet that is not the oldest");
        PumpAcks(server, client);
        DateTimeOffset laterClock = Now + TimeSpan.FromMilliseconds(400);
        Assert.IsTrue(client.HandleTimeout(laterClock));
        PumpData(client, server, laterClock);
        PumpAcks(server, client, laterClock);
        PumpData(client, server, laterClock);
        byte[] received = new byte[first.Length];
        Assert.AreEqual(first.Length, server.CopyDelivered(0, 0, received), "stream 0 delivered " + server.AvailableDelivered(0, 0) + " total " + server.ReceivedStreamLength);
        CollectionAssert.AreEqual(first, received);
        Assert.IsFalse(client.IsClosed, "client closed 0x" + client.CloseError.ToString("x"));
        Assert.IsFalse(server.IsClosed, "server closed 0x" + server.CloseError.ToString("x"));
    }

    [TestMethod]
    public void EightStreamsFinishTogetherAndEchoBytes()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);

        byte[] payload = [9, 8, 7, 6, 5, 4, 3, 2];
        for (int i = 0; i < 8; i++)
        {
            Assert.AreEqual(payload.Length, client.SendStream((ulong)(i * 4), payload, completeWrites: true));
        }

        PumpData(client, server);
        PumpAcks(server, client);
        Assert.IsFalse(server.IsClosed, "server closed 0x" + server.CloseError.ToString("x"));
        Assert.IsFalse(client.IsClosed, "client closed 0x" + client.CloseError.ToString("x"));
        Assert.AreEqual(64, server.ReceivedStreamLength);
        Assert.AreEqual(0, client.LiveCompactRecords);

        using var client64 = new QuicConnectionCore();
        using var server64 = new QuicConnectionCore();
        client64.StartClient(Path, ClientId, ServerId, Parameters(client: true, maxStreams: 64));
        server64.StartServer(ServerId, certificate, Parameters(client: false, maxStreams: 64));
        Pump(client64, server64);
        for (int i = 0; i < 64; i++)
        {
            Assert.AreEqual(payload.Length, client64.SendStream((ulong)(i * 4), payload, completeWrites: true));
        }

        PumpData(client64, server64);
        PumpAcks(server64, client64);
        Assert.IsFalse(server64.IsClosed, "server64 closed 0x" + server64.CloseError.ToString("x"));
        Assert.AreEqual(512, server64.ReceivedStreamLength);

        using var clientSeq = new QuicConnectionCore();
        using var serverSeq = new QuicConnectionCore();
        Connect(clientSeq, serverSeq, certificate);
        Assert.AreEqual(payload.Length, clientSeq.SendStream(0, payload, completeWrites: true));
        PumpData(clientSeq, serverSeq);
        Assert.AreEqual(payload.Length, serverSeq.SendStream(0, payload, completeWrites: true));
        PumpData(serverSeq, clientSeq);
        PumpAcks(serverSeq, clientSeq);
        PumpAcks(clientSeq, serverSeq);
        Assert.AreEqual(payload.Length, clientSeq.SendStream(4, payload, completeWrites: true));
        PumpData(clientSeq, serverSeq);
        Assert.AreEqual(payload.Length, serverSeq.SendStream(4, payload, completeWrites: true));
        PumpData(serverSeq, clientSeq);
        PumpAcks(serverSeq, clientSeq);
        PumpAcks(clientSeq, serverSeq);
        Assert.IsFalse(serverSeq.IsClosed, "serverSeq closed 0x" + serverSeq.CloseError.ToString("x"));
        Assert.IsFalse(clientSeq.IsClosed, "clientSeq closed 0x" + clientSeq.CloseError.ToString("x"));
        Assert.AreEqual(16, serverSeq.ReceivedStreamLength);
        Assert.AreEqual(16, clientSeq.ReceivedStreamLength);
        Assert.AreEqual(0, clientSeq.LiveCompactRecords);
        Assert.AreEqual(0, serverSeq.LiveCompactRecords);
    }

    [TestMethod]
    public void OnePacketMayCarryTwoStreamsOnTheExistingPath()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);

        Assert.AreEqual(3, client.SendStream(0, [1, 2, 3]));
        Assert.AreEqual(3, client.SendStream(4, [4, 5, 6]));
        PumpData(client, server);
        PumpAcks(server, client);
        Assert.IsTrue(server.ReceivedStreamLength >= 3);
        Assert.AreEqual(0, client.LiveCompactRecords);
        Assert.IsFalse(server.IsClosed, "server closed 0x" + server.CloseError.ToString("x"));
        Assert.IsFalse(client.IsClosed, "client closed 0x" + client.CloseError.ToString("x"));
    }

    [TestMethod]
    public void StreamResetWithPacketsInFlightReleasesEveryRange()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);

        Assert.AreEqual(5000, client.SendStream(0, Pattern(5000)));
        PumpData(client, server);
        Assert.IsTrue(client.LiveCompactRecords > 0);
        client.ResetStream(0, 1, 5000);
        PumpData(client, server);
        PumpAcks(server, client);
        Assert.AreEqual(0, client.LiveCompactRecords);
        Assert.IsFalse(client.IsClosed);
    }

    [TestMethod]
    public void ConnectionCloseWithPacketsInFlightReturnsEveryBuffer()
    {
        using X509Certificate2 certificate = Certificate();
        var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);

        Assert.AreEqual(4000, client.SendStream(0, Pattern(4000)));
        byte[] buffer = new byte[16384];
        while (client.PollTransmit(Now, buffer, out _) > 0)
        {
        }

        Assert.IsTrue(client.LiveCompactRecords > 0);
        client.Dispose();
        Assert.AreEqual(0, client.LiveCompactRecords);
    }

    [TestMethod]
    public void AReleasedBlockIsNotReadAfterItReturnsToThePool()
    {
        var send = new QuicSendBuffer();
        byte[] first = Pattern(64);
        send.Write(first);
        send.Frame(64);
        send.RetainRange(0, 64);
        send.Collect();
        Assert.AreEqual(1, send.PooledBlockCount);

        send.ReleaseRange(0, 64);
        send.Collect();
        Assert.AreEqual(0, send.PooledBlockCount);

        byte[] second = new byte[64];
        Array.Fill(second, (byte)0xFF);
        send.Write(second);
        CollectionAssert.AreEqual(second, send.ToArray(64, 64));
    }

    [TestMethod]
    public void SixtyFourKilobyteFinRoundTrip()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);
        byte[] data = Pattern(65536);
        Assert.AreEqual(data.Length, client.SendStream(0, data, completeWrites: true));
        for (int i = 0; i < 8; i++)
        {
            PumpData(client, server);
            PumpAcks(server, client);
            PumpAcks(client, server);
            client.StageAllReadyForTest();
        }

        Assert.IsFalse(server.IsClosed, "server closed 0x" + server.CloseError.ToString("x") + " got " + server.ReceivedStreamLength);
        Assert.AreEqual(data.Length, server.ReceivedStreamLength, "got " + server.ReceivedStreamLength);
        CollectionAssert.AreEqual(data, server.ReceivedStream);
        Assert.AreEqual(0, client.LiveCompactRecords);

        using var clientOwned = new QuicConnectionCore();
        using var serverOwned = new QuicConnectionCore();
        Connect(clientOwned, serverOwned, certificate);
        byte[] rented = clientOwned.Buffers.RentStream(data.Length);
        data.CopyTo(rented, 0);
        Assert.AreEqual(data.Length, clientOwned.SendStreamOwned(0, rented, data.Length, completeWrites: true));
        for (int i = 0; i < 8; i++)
        {
            PumpData(clientOwned, serverOwned);
            PumpAcks(serverOwned, clientOwned);
            PumpAcks(clientOwned, serverOwned);
        }

        Assert.IsFalse(serverOwned.IsClosed, "owned server closed 0x" + serverOwned.CloseError.ToString("x") + " got " + serverOwned.ReceivedStreamLength);
        CollectionAssert.AreEqual(data, serverOwned.ReceivedStream);
    }

    [TestMethod]
    public void SixtyFourKilobyteLossRetransmitsWithoutDroppingTheRecord()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);
        byte[] data = Pattern(65536);
        byte[] rented = client.Buffers.RentStream(data.Length);
        data.CopyTo(rented, 0);
        Assert.AreEqual(data.Length, client.SendStreamOwned(0, rented, data.Length, completeWrites: true));
        byte[] buffer = new byte[16384];
        int datagrams = 0;
        int count;
        while ((count = client.PollTransmit(Now, buffer, out PathInfo path)) > 0)
        {
            datagrams++;
            if (datagrams == 8)
            {
                continue;
            }

            server.HandleDatagram(Now, buffer.AsSpan(0, count), path);
        }

        PumpAcks(server, client);
        DateTimeOffset later = Now + TimeSpan.FromMilliseconds(400);
        client.HandleTimeout(later);
        for (int i = 0; i < 64 && server.ReceivedStreamLength < data.Length && !client.IsClosed && !server.IsClosed; i++)
        {
            later += TimeSpan.FromMilliseconds(20);
            PumpData(client, server, later);
            PumpAcks(server, client, later);
            PumpAcks(client, server, later);
        }

        Assert.IsFalse(client.IsClosed, "client closed 0x" + client.CloseError.ToString("x"));
        Assert.IsFalse(server.IsClosed, "server closed 0x" + server.CloseError.ToString("x") + " got " + server.ReceivedStreamLength);
        Assert.AreEqual(data.Length, server.ReceivedStreamLength, "got " + server.ReceivedStreamLength + " live=" + client.LiveCompactRecords);
        CollectionAssert.AreEqual(data, server.ReceivedStream);
    }

    [TestMethod]
    public void AfterManyRequestsLiveRecordsReturnToIdle()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);

        byte[] chunk = Pattern(32);
        for (int i = 0; i < 10000; i++)
        {
            Assert.AreEqual(chunk.Length, client.SendStream(0, chunk));
            PumpData(client, server);
            PumpAcks(server, client, Now + TimeSpan.FromMilliseconds(30));
        }

        Assert.AreEqual(0, client.LiveCompactRecords);
        Assert.AreEqual(320000, server.ReceivedStream.Length);
    }

    private static void Connect(QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate)
    {
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true));
        server.StartServer(ServerId, certificate, Parameters(client: false));
        Pump(client, server);
        Assert.IsTrue(client.HandshakeComplete, "client handshake close 0x" + client.CloseError.ToString("x"));
        Assert.IsTrue(server.HandshakeComplete, "server handshake close 0x" + server.CloseError.ToString("x"));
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

    private static void PumpData(QuicConnectionCore from, QuicConnectionCore to, DateTimeOffset? now = null)
    {
        DateTimeOffset clock = now ?? Now;
        byte[] buffer = new byte[16384];
        int count;
        while ((count = from.PollTransmit(clock, buffer, out PathInfo path)) > 0)
        {
            to.HandleDatagram(clock, buffer.AsSpan(0, count), path);
        }
    }

    private static void PumpAcks(QuicConnectionCore from, QuicConnectionCore to, DateTimeOffset? now = null)
    {
        DateTimeOffset clock = now ?? Now + TimeSpan.FromMilliseconds(30);
        from.SendDueAcknowledgement(clock);
        byte[] buffer = new byte[16384];
        int count;
        while ((count = from.PollTransmit(clock, buffer, out PathInfo path)) > 0)
        {
            to.HandleDatagram(clock, buffer.AsSpan(0, count), path);
        }
    }

    private static byte[] Pattern(int length)
    {
        var data = new byte[length];
        for (int i = 0; i < length; i++)
        {
            data[i] = (byte)(i * 31);
        }

        return data;
    }

    private static byte[] Parameters(bool client, int maxStreams = 8)
    {
        var parameters = new QuicTransportParameters
        {
            InitialSourceConnectionId = client ? ClientId : ServerId,
            InitialMaxData = 1 << 20,
            InitialMaxStreamDataBidiLocal = 1 << 20,
            InitialMaxStreamDataBidiRemote = 1 << 20,
            InitialMaxStreamDataUni = 1 << 20,
            InitialMaxStreamsBidi = (ulong)maxStreams,
            InitialMaxStreamsUni = (ulong)maxStreams,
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
