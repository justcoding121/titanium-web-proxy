using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using QuicManagedAesGcm = Titanium.Tls.ManagedAesGcm;

namespace Titanium.Quic.Tests;

[TestClass]
[DoNotParallelize]
public sealed class QuicCompactSealFastPathTests
{
    private static readonly byte[] DestinationId = [0x51, 0x51, 0x51, 0x51];

    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly PathInfo Path = new([10, 0, 0, 1], 443, [10, 0, 0, 2], 50000);

    private static readonly byte[] ClientId = [0xC1, 0xC1, 0xC1, 0xC1];

    private static readonly byte[] ServerId = [0x51, 0x51, 0x51, 0x51];

    [TestCleanup]
    public void Restore()
    {
        OpenSslAesGcmLibrary.ResetForTest();
        QuicManagedAesGcm.UseForTest(null);
    }

    [TestMethod]
    public void VarIntBoundariesRoundTripAndRejectOutOfRange()
    {
        AssertRoundTrip(0, 1);
        AssertRoundTrip(63, 1);
        AssertRoundTrip(64, 2);
        AssertRoundTrip(16_383, 2);
        AssertRoundTrip(16_384, 4);
        AssertRoundTrip(1_073_741_823, 4);
        AssertRoundTrip(1_073_741_824, 8);
        AssertRoundTrip(QuicVarInt.MaxValue, 8);

        Assert.AreEqual(0, QuicVarInt.Encode(0, Span<byte>.Empty));
        Assert.AreEqual(0, QuicVarInt.Encode(64, new byte[1]));
        Assert.AreEqual(0, QuicVarInt.Encode(16_384, new byte[3]));
        Assert.AreEqual(0, QuicVarInt.Encode(1_073_741_824, new byte[7]));

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => QuicVarInt.Encode(unchecked((ulong)(-1)), new byte[8]));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => QuicVarInt.Encode(QuicVarInt.MaxValue + 1, new byte[8]));
    }

    [TestMethod]
    public void CompactOneRttSealOpensTheSameStreamBytes()
    {
        SkipUnlessOpenSsl();
        using QuicPacketProtector sealer = CreateProtector();
        using QuicPacketProtector opener = CreateProtector();
        Assert.IsTrue(sealer.UsesOpenSslAead);

        AssertCompactRoundTrip(sealer, opener, streamId: 0, offset: 0, payload: Pattern(48), fin: false, packetNumber: 1);
        AssertCompactRoundTrip(sealer, opener, streamId: 4, offset: 64, payload: Pattern(80), fin: true, packetNumber: 2);
        AssertCompactRoundTrip(sealer, opener, streamId: 64, offset: 16_384, payload: Pattern(64), fin: false, packetNumber: 0x0201);
        AssertCompactRoundTrip(sealer, opener, streamId: 0, offset: 0, payload: [], fin: true, packetNumber: 3);
        AssertCompactRoundTrip(sealer, opener, streamId: 8, offset: 1_024, payload: Pattern(40), fin: true, packetNumber: 4, keyPhase: true);
        AssertCompactRoundTrip(sealer, opener, streamId: 12, offset: 0, payload: Pattern(3_000), fin: false, packetNumber: 5);
    }

    [TestMethod]
    public void CompactSealStillOpensWhenTheNormalNativePointersAreForced()
    {
        SkipUnlessOpenSsl();
        using QuicPacketProtector sealer = CreateProtector();
        using QuicPacketProtector opener = CreateProtector();
        try
        {
            OpenSslAesGcmLibrary.UseNormalPointersForTest = true;
            Assert.IsTrue(sealer.UsesOpenSslAead);
            AssertCompactRoundTrip(sealer, opener, streamId: 0, offset: 0, payload: Pattern(48), fin: false, packetNumber: 1);
        }
        finally
        {
            OpenSslAesGcmLibrary.UseNormalPointersForTest = false;
        }
    }

    [TestMethod]
    public void CompactSealRejectsACorruptedTagAndAShortBuffer()
    {
        SkipUnlessOpenSsl();
        using QuicPacketProtector sealer = CreateProtector();
        using QuicPacketProtector opener = CreateProtector();
        byte[] payload = Pattern(32);
        byte[] packet = SealCompact(sealer, streamId: 0, offset: 0, payload, fin: false, packetNumber: 7, keyPhase: false);
        int packetNumberOffset = 1 + DestinationId.Length;
        byte[] plain = new byte[packet.Length];
        Assert.IsTrue(opener.Open((byte[])packet.Clone(), packetNumberOffset, largest: 0, out ulong number, plain, out int plainLength));
        Assert.AreEqual(7UL, number);
        CollectionAssert.AreEqual(payload, ReadStreamBytes(plain.AsSpan(0, plainLength), expectedFin: false));

        byte[] damaged = (byte[])packet.Clone();
        damaged[^1] ^= 0x01;
        Assert.IsFalse(opener.Open(damaged, packetNumberOffset, largest: 0, out _, plain, out _));
        Assert.IsFalse(opener.OpenFrom(damaged, packetNumberOffset, largest: 0, out _, plain, out _, out _));

        var send = new QuicSendBuffer();
        send.Write(payload);
        send.Frame(payload.Length);
        byte[] headers = new byte[32];
        int headerBytes = WriteCompactHeaders(send, 0, 0, payload.Length, fin: false, headers);
        OpenSslAesGcm.EncryptBatch batch = sealer.BeginEncryptBatch();
        try
        {
            Assert.IsTrue(sealer.CanSealCompact(in batch));
            byte[] tiny = new byte[8];
            tiny[0] = 0x41;
            Assert.AreEqual(0, sealer.SealCompactOneRtt(tiny, 1 + DestinationId.Length + 2, 8, headers, headerBytes, 0, send, 0, payload.Length, in batch));
            Assert.AreEqual(0, sealer.SealCompactOneRtt(new byte[128], headerLength: 0, 8, headers, headerBytes, 0, send, 0, payload.Length, in batch));
        }
        finally
        {
            batch.Dispose();
        }
    }

    [TestMethod]
    public void CompactSealFallsBackWhenTheBatchIsInactiveAndAfterDispose()
    {
        using QuicPacketProtector protector = CreateProtector();
        OpenSslAesGcm.EncryptBatch inactive = default;
        Assert.IsFalse(protector.CanSealCompact(in inactive));
        var send = new QuicSendBuffer();
        send.Write(Pattern(8));
        send.Frame(8);
        byte[] headers = new byte[16];
        int headerBytes = WriteCompactHeaders(send, 0, 0, 8, fin: false, headers);
        byte[] packet = new byte[128];
        packet[0] = 0x41;
        DestinationId.CopyTo(packet.AsSpan(1));
        Assert.AreEqual(0, protector.SealCompactOneRtt(packet, 1 + DestinationId.Length + 2, 1, headers, headerBytes, 0, send, 0, 8, in inactive));

        if (protector.UsesOpenSslAead)
        {
            OpenSslAesGcm.EncryptBatch batch = protector.BeginEncryptBatch();
            try
            {
                Assert.IsTrue(protector.CanSealCompact(in batch));
            }
            finally
            {
                batch.Dispose();
            }

            Assert.IsFalse(protector.CanSealCompact(in batch));
        }

        protector.Dispose();
        Assert.AreEqual(0, protector.SealCompactOneRtt(packet, 1 + DestinationId.Length + 2, 1, headers, headerBytes, 0, send, 0, 8, in inactive));
    }

    [TestMethod]
    public void LeasedCompactEncryptRejectsABadNonceAndAShortCiphertext()
    {
        SkipUnlessOpenSsl();
        byte[] key = RandomNumberGenerator.GetBytes(16);
        using OpenSslAesGcm gcm = OpenSslAesGcm.TryCreate(key)!;
        Assert.IsNotNull(gcm);
        var send = new QuicSendBuffer();
        byte[] payload = Pattern(16);
        send.Write(payload);
        send.Frame(payload.Length);
        byte[] headers = new byte[16];
        int headerBytes = WriteCompactHeaders(send, 0, 0, payload.Length, fin: false, headers);
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] header = [0x41, 0x51, 0x51, 0x51, 0x51, 0x00, 0x01];
        byte[] ciphertext = new byte[headerBytes + payload.Length];
        byte[] tag = new byte[16];

        OpenSslAesGcm.EncryptBatch batch = gcm.BeginEncryptBatch();
        try
        {
            Assert.IsTrue(batch.IsActive);
            Assert.IsFalse(batch.TryEncryptCompact(new OpenSslAesGcm.CompactEncryptInput { Nonce = new byte[11], HeaderBuffer = headers, HeaderLength = headerBytes, StreamId = 0, Send = send, Offset = 0, PayloadLength = payload.Length, Ciphertext = ciphertext, Tag = tag, Header = header }));
            Assert.IsTrue(gcm.Failed);
        }
        finally
        {
            batch.Dispose();
        }

        using OpenSslAesGcm second = OpenSslAesGcm.TryCreate(RandomNumberGenerator.GetBytes(16))!;
        OpenSslAesGcm.EncryptBatch secondBatch = second.BeginEncryptBatch();
        try
        {
            Assert.IsFalse(secondBatch.TryEncryptCompact(new OpenSslAesGcm.CompactEncryptInput { Nonce = nonce, HeaderBuffer = headers, HeaderLength = headerBytes, StreamId = 0, Send = send, Offset = 0, PayloadLength = payload.Length, Ciphertext = new byte[2], Tag = tag, Header = header }));
            Assert.IsTrue(second.Failed);
        }
        finally
        {
            secondBatch.Dispose();
        }

        using OpenSslAesGcm third = OpenSslAesGcm.TryCreate(RandomNumberGenerator.GetBytes(16))!;
        OpenSslAesGcm.EncryptBatch thirdBatch = third.BeginEncryptBatch();
        try
        {
            Assert.IsTrue(thirdBatch.TryEncryptCompact(new OpenSslAesGcm.CompactEncryptInput { Nonce = nonce, HeaderBuffer = headers, HeaderLength = headerBytes, StreamId = 0, Send = send, Offset = 0, PayloadLength = payload.Length, Ciphertext = ciphertext, Tag = tag, Header = header }));
            Assert.AreEqual(1, third.Seals);
        }
        finally
        {
            thirdBatch.Dispose();
        }
    }

    [TestMethod]
    public void ACompactStreamBurstKeepsTheDestinationIdAndOpensInOrder()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);

        byte[] first = Pattern(8_000);
        Assert.AreEqual(first.Length, client.SendStream(0, first, completeWrites: true));
        List<byte[]> datagrams = Drain(client);
        Assert.IsTrue(datagrams.Count >= 2, "a bulk STREAM write stages more than one packet");

        byte[]? destinationId = null;
        int shortPackets = 0;
        foreach (byte[] datagram in datagrams)
        {
            if ((datagram[0] & 0x80) != 0)
            {
                continue;
            }

            shortPackets++;
            Assert.IsTrue(datagram.Length > 1 + ServerId.Length, "short packet carries a destination id");
            byte[] observed = datagram.AsSpan(1, ServerId.Length).ToArray();
            destinationId ??= observed;
            CollectionAssert.AreEqual(destinationId, observed, "every packet in the StageReady turn carries the cached destination id");
            server.HandleDatagram(Now, datagram, Path);
        }

        Assert.IsTrue(shortPackets >= 2);
        CollectionAssert.AreEqual(ServerId, destinationId);
        CollectionAssert.AreEqual(first, server.ReceivedStream);
        Assert.IsFalse(server.IsClosed, "server closed 0x" + server.CloseError.ToString("x"));
        Assert.IsFalse(client.IsClosed, "client closed 0x" + client.CloseError.ToString("x"));

        PumpAcks(server, client);
        byte[] second = Pattern(3_500);
        for (int i = 0; i < second.Length; i++)
        {
            second[i] ^= 0x5A;
        }

        Assert.AreEqual(second.Length, client.SendStream(4, second, completeWrites: true));
        PumpData(client, server);
        PumpAcks(server, client);
        byte[] echoed = new byte[second.Length];
        Assert.AreEqual(second.Length, server.CopyDelivered(4, 0, echoed));
        CollectionAssert.AreEqual(second, echoed, "a later burst must not reuse stale STREAM header bytes from the previous seal");
        Assert.AreEqual(0, client.LiveCompactRecords);
    }

    [TestMethod]
    public void CompactSentRingKeepsRecordFieldsThroughAckAndLoss()
    {
        var ring = new QuicCompactSentRing();
        var send = new QuicSendBuffer();
        send.Write(Pattern(4_096));
        send.Frame(4_096);

        send.RetainRange(0, 64);
        ring.Add(new QuicCompactSentRecord
        {
            Number = 11,
            StreamId = 4,
            Buffer = send,
            Offset = 0,
            Length = 64,
            Flags = 0,
        });
        send.RetainRange(64, 80);
        ring.Add(new QuicCompactSentRecord
        {
            Number = 12,
            StreamId = 64,
            Buffer = send,
            Offset = 64,
            Length = 80,
            Flags = QuicCompactSentRecord.FlagFin,
        });
        send.RetainRange(144, 16);
        ring.Add(new QuicCompactSentRecord
        {
            Number = 13,
            StreamId = 8,
            Buffer = send,
            Offset = 144,
            Length = 16,
            Flags = QuicCompactSentRecord.FlagPmtu,
        });

        Assert.IsTrue(ring.TryGet(11, out QuicCompactSentRecord first));
        Assert.AreEqual(11UL, first.Number);
        Assert.AreEqual(4UL, first.StreamId);
        Assert.AreSame(send, first.Buffer);
        Assert.AreEqual(0L, first.Offset);
        Assert.AreEqual(64, first.Length);
        Assert.IsFalse(first.Fin);

        Assert.IsTrue(ring.TryGet(12, out QuicCompactSentRecord fin));
        Assert.AreEqual(12UL, fin.Number);
        Assert.AreEqual(64UL, fin.StreamId);
        Assert.AreEqual(64L, fin.Offset);
        Assert.AreEqual(80, fin.Length);
        Assert.IsTrue(fin.Fin);

        var ack = new QuicAckRange[1];
        ack[0] = new QuicAckRange { Length = 0 };
        ring.Acknowledge(11, ack, 1);
        Assert.IsFalse(ring.TryGet(11, out _));
        Assert.IsTrue(ring.TryGet(12, out QuicCompactSentRecord stillFin));
        Assert.AreEqual(64UL, stillFin.StreamId);
        Assert.IsTrue(stillFin.Fin);

        Assert.IsTrue(ring.TryTake(12, out QuicCompactSentRecord lost));
        Assert.AreEqual(12UL, lost.Number);
        Assert.AreEqual(64UL, lost.StreamId);
        Assert.AreEqual(64L, lost.Offset);
        Assert.AreEqual(80, lost.Length);
        Assert.IsTrue(lost.Fin);
        send.ReleaseRange(lost.Offset, lost.Length);

        Assert.IsTrue(ring.TryGet(13, out QuicCompactSentRecord pmtu));
        Assert.AreEqual(8UL, pmtu.StreamId);
        Assert.AreEqual(144L, pmtu.Offset);
        Assert.AreEqual(16, pmtu.Length);
        Assert.AreEqual(QuicCompactSentRecord.FlagPmtu, pmtu.Flags);

        ring.ReleaseAll();
        send.Collect();
        Assert.AreEqual(0, send.PooledBlockCount);
    }

    [TestMethod]
    public void CompactLossRecoveryKeepsTheSentRecordAndQueuesARetransmit()
    {
        var loss = new QuicLossRecovery(new QuicNewReno());
        var send = new QuicSendBuffer();
        byte[] payload = Pattern(200);
        send.Write(payload);
        send.Frame(payload.Length);

        for (ulong number = 0; number < 4; number++)
        {
            send.RetainRange((long)(number * 40), 40);
            loss.OnCompactPacketSent(
                number,
                1_200,
                Now,
                new QuicCompactSentRecord
                {
                    StreamId = 4,
                    Buffer = send,
                    Offset = (long)(number * 40),
                    Length = 40,
                    Flags = number == 3 ? QuicCompactSentRecord.FlagFin : (byte)0,
                },
                pmtu: false,
                unreliable: false);
        }

        Assert.AreEqual(4, loss.LiveCompactRecords);
        Assert.AreEqual(4_800L, loss.BytesInFlight);

        var ack = new QuicAckRange[1];
        ack[0] = new QuicAckRange { Length = 0 };
        Assert.IsTrue(loss.OnAck(QuicPacketKind.OneRtt, 3, TimeSpan.Zero, ack, 1, Now + TimeSpan.FromMilliseconds(20)));
        Assert.AreEqual(1, loss.DeclaredLost);
        Assert.AreEqual(1, loss.Pending.Count);
        Assert.IsTrue(loss.Pending[0].Compact);
        Assert.AreEqual(0UL, loss.Pending[0].Record.Number);
        Assert.AreEqual(4UL, loss.Pending[0].Record.StreamId);
        Assert.AreEqual(0L, loss.Pending[0].Record.Offset);
        Assert.AreEqual(40, loss.Pending[0].Record.Length);
        Assert.IsFalse(loss.Pending[0].Record.Fin);
        Assert.AreEqual(2, loss.LiveCompactRecords);

        send.RetainRange(200, 8);
        loss.OnCompactPacketSent(
            4,
            0,
            Now,
            new QuicCompactSentRecord { StreamId = 4, Buffer = send, Offset = 200, Length = 8 },
            pmtu: false,
            unreliable: false);
        Assert.AreEqual(2, loss.LiveCompactRecords, "a zero-byte compact send releases the range and does not keep a record");

        send.ReleaseRange(0, 40);
        loss.Pending[0] = default;
        send.Collect();
    }

    [TestMethod]
    public void ADroppedCompactPacketRetransmitsTheSameStreamBytes()
    {
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);

        byte[] data = Pattern(3_500);
        Assert.AreEqual(data.Length, client.SendStream(0, data, completeWrites: true));
        byte[] buffer = new byte[16_384];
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

        Assert.AreEqual(1, dropped);
        PumpAcks(server, client);
        DateTimeOffset later = Now + TimeSpan.FromMilliseconds(400);
        Assert.IsTrue(client.HandleTimeout(later));
        PumpData(client, server, later);
        PumpAcks(server, client, later);
        CollectionAssert.AreEqual(data, server.ReceivedStream);
        Assert.AreEqual(0, client.LiveCompactRecords);
        Assert.IsFalse(client.IsClosed);
        Assert.IsFalse(server.IsClosed);
    }

    private static void AssertCompactRoundTrip(
        QuicPacketProtector sealer,
        QuicPacketProtector opener,
        ulong streamId,
        long offset,
        byte[] payload,
        bool fin,
        ulong packetNumber,
        bool keyPhase = false)
    {
        byte[] packet = SealCompact(sealer, streamId, offset, payload, fin, packetNumber, keyPhase);
        int packetNumberOffset = 1 + DestinationId.Length;
        byte[] wire = (byte[])packet.Clone();
        byte[] plain = new byte[packet.Length];
        Assert.IsTrue(opener.OpenFrom(wire, packetNumberOffset, largest: packetNumber == 0 ? 0 : packetNumber - 1, out ulong opened, plain, out int plainLength, out byte first));
        CollectionAssert.AreEqual(packet, wire, "OpenFrom leaves the sealed datagram unchanged");
        Assert.AreEqual(packetNumber, opened);
        Assert.AreEqual(keyPhase ? (byte)0x45 : (byte)0x41, first);
        CollectionAssert.AreEqual(payload, ReadStreamBytes(plain.AsSpan(0, plainLength), fin));

        byte[] unprotected = (byte[])packet.Clone();
        Assert.IsTrue(opener.Open(unprotected, packetNumberOffset, largest: packetNumber == 0 ? 0 : packetNumber - 1, out _, plain, out plainLength));
        CollectionAssert.AreEqual(DestinationId, unprotected.AsSpan(1, DestinationId.Length).ToArray());
        Assert.AreEqual((byte)(packetNumber >> 8), unprotected[packetNumberOffset]);
        Assert.AreEqual((byte)packetNumber, unprotected[packetNumberOffset + 1]);
        CollectionAssert.AreEqual(payload, ReadStreamBytes(plain.AsSpan(0, plainLength), fin));
    }

    private static byte[] SealCompact(
        QuicPacketProtector sealer,
        ulong streamId,
        long offset,
        byte[] payload,
        bool fin,
        ulong packetNumber,
        bool keyPhase)
    {
        var send = new QuicSendBuffer();
        if (offset > 0)
        {
            send.Write(Pattern((int)offset));
            send.Frame((int)offset);
        }

        if (payload.Length > 0)
        {
            send.Write(payload);
            send.Frame(payload.Length);
        }

        byte[] headers = new byte[64];
        int headerBytes = WriteCompactHeaders(send, streamId, offset, payload.Length, fin, headers);
        Assert.IsTrue(headerBytes > 0);

        int headerLength = 1 + DestinationId.Length + 2;
        byte[] packet = new byte[headerLength + headerBytes + payload.Length + 16];
        packet[0] = keyPhase ? (byte)0x45 : (byte)0x41;
        DestinationId.CopyTo(packet.AsSpan(1));
        packet[headerLength - 2] = (byte)(packetNumber >> 8);
        packet[headerLength - 1] = (byte)packetNumber;

        OpenSslAesGcm.EncryptBatch batch = sealer.BeginEncryptBatch();
        try
        {
            Assert.IsTrue(sealer.CanSealCompact(in batch));
            int written = sealer.SealCompactOneRtt(
                packet,
                headerLength,
                packetNumber,
                headers,
                headerBytes,
                streamId,
                send,
                offset,
                payload.Length,
                in batch);
            Assert.AreEqual(packet.Length, written);
        }
        finally
        {
            batch.Dispose();
        }

        Assert.AreNotEqual(keyPhase ? (byte)0x45 : (byte)0x41, packet[0], "header protection masks the first byte");
        return packet;
    }

    private static int WriteCompactHeaders(QuicSendBuffer send, ulong streamId, long offset, int length, bool fin, byte[] frame)
    {
        int headerAt = 0;
        long at = offset;
        int left = length;
        if (left == 0)
        {
            return QuicFrameWriter.WriteStreamHeader(streamId, (ulong)at, 0, fin, frame);
        }

        while (left > 0)
        {
            int untilEnd = send.PayloadView(at, out _, out _);
            int chunk = Math.Min(left, untilEnd);
            bool last = left == chunk;
            int header = QuicFrameWriter.WriteStreamHeader(streamId, (ulong)at, chunk, last && fin, frame.AsSpan(headerAt));
            if (header == 0)
            {
                return 0;
            }

            headerAt += header;
            at += chunk;
            left -= chunk;
        }

        return headerAt;
    }

    private static byte[] ReadStreamBytes(ReadOnlySpan<byte> plaintext, bool expectedFin)
    {
        var reader = new QuicFrameReader(plaintext, QuicPacketKind.OneRtt);
        var ranges = new QuicAckRange[QuicFrameReader.MaxAckRanges];
        var collected = new List<byte>();
        bool sawFin = false;
        bool sawStream = false;
        while (reader.TryNext(ranges, out QuicFrame frame))
        {
            if (frame.Kind != QuicFrameKind.Stream)
            {
                continue;
            }

            sawStream = true;
            collected.AddRange(frame.Data.ToArray());
            sawFin |= frame.Fin;
        }

        Assert.IsTrue(sawStream, "opened plaintext contains a STREAM frame");
        Assert.AreEqual(expectedFin, sawFin);
        Assert.AreEqual(0UL, reader.Error);
        return collected.ToArray();
    }

    private static void AssertRoundTrip(ulong value, int expectedLength)
    {
        var buffer = new byte[8];
        int written = QuicVarInt.Encode(value, buffer);
        Assert.AreEqual(expectedLength, written);
        Assert.IsTrue(QuicVarInt.TryDecode(buffer.AsSpan(0, written), out ulong decoded, out int consumed));
        Assert.AreEqual(value, decoded);
        Assert.AreEqual(written, consumed);
    }

    private static QuicPacketProtector CreateProtector()
    {
        QuicManagedAesGcm.UseForTest(true);
        OpenSslAesGcmLibrary.ResetForTest();
        return QuicPacketProtector.FromSecret(new byte[32], QuicProtection.Initial);
    }

    private static void SkipUnlessOpenSsl()
    {
        if (!QuicManagedAesGcm.IsSupported)
        {
            Assert.Inconclusive("This CPU does not have the managed AES-GCM instructions.");
        }

        QuicManagedAesGcm.UseForTest(true);
        OpenSslAesGcmLibrary.ResetForTest();
        if (!OpenSslAesGcmLibrary.Available)
        {
            Assert.Inconclusive("The system libcrypto seal path is not available.");
        }

        using QuicPacketProtector probe = QuicPacketProtector.FromSecret(new byte[32], QuicProtection.Initial);
        if (!probe.UsesOpenSslAead)
        {
            Assert.Inconclusive("The packet protector did not take the libcrypto seal path.");
        }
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
        byte[] buffer = new byte[16_384];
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

    private static List<byte[]> Drain(QuicConnectionCore from)
    {
        var datagrams = new List<byte[]>();
        byte[] buffer = new byte[16_384];
        int count;
        while ((count = from.PollTransmit(Now, buffer, out _)) > 0)
        {
            datagrams.Add(buffer.AsSpan(0, count).ToArray());
        }

        return datagrams;
    }

    private static void PumpData(QuicConnectionCore from, QuicConnectionCore to, DateTimeOffset? now = null)
    {
        DateTimeOffset clock = now ?? Now;
        byte[] buffer = new byte[16_384];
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
        byte[] buffer = new byte[16_384];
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

    private static byte[] Parameters(bool client)
    {
        var parameters = new QuicTransportParameters
        {
            InitialSourceConnectionId = client ? ClientId : ServerId,
            InitialMaxData = 1 << 20,
            InitialMaxStreamDataBidiLocal = 1 << 20,
            InitialMaxStreamDataBidiRemote = 1 << 20,
            InitialMaxStreamDataUni = 1 << 20,
            InitialMaxStreamsBidi = 8,
            InitialMaxStreamsUni = 8,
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
