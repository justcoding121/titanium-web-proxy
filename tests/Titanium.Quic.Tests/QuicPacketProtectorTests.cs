using System;
using System.Security.Cryptography;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicPacketProtectorTests
{
    private static readonly byte[] DestinationId = Convert.FromHexString("8394c8f03e515708");

    private static readonly byte[] SourceId = [0x51, 0x51, 0x51, 0x51];

    private static readonly byte[] Payload = [0x01, 0x02, 0x03, 0x04];

    [TestMethod]
    public void AShortPacketRoundTripsAndRejectsAShortBuffer()
    {
        using var protector = QuicPacketProtector.FromInitial(DestinationId, client: true);
        byte[] wide = new byte[64];
        int written = QuicPackets.SealShort(wide, DestinationId, 0x0201, Payload, protector);
        Assert.AreEqual("488394C8F03E515708796BCF948CAE233B638AE58CA8BB6F06FBAC23F62C54", Convert.ToHexString(wide.AsSpan(0, written)));
        byte[] exact = wide[..written];
        byte[] fitted = new byte[written];
        Assert.AreEqual(written, QuicPackets.SealShort(fitted, DestinationId, 0x0201, Payload, protector));
        CollectionAssert.AreEqual(exact, fitted);
        Assert.AreEqual(0, QuicPackets.SealShort(new byte[written - 1], DestinationId, 0x0201, Payload, protector));
        Assert.AreEqual(0, QuicPackets.SealShort(new byte[written], DestinationId, 0x0201, ReadOnlySpan<byte>.Empty, protector));

        int offset = 1 + DestinationId.Length;
        byte[] plain = new byte[Payload.Length];
        Assert.IsTrue(protector.Open(exact, offset, largest: 0, out ulong number, plain, out int plainLength));
        Assert.AreEqual(0x0201UL, number);
        Assert.AreEqual(Payload.Length, plainLength);
        CollectionAssert.AreEqual(Payload, plain[..plainLength]);

        byte[] damaged = (byte[])exact.Clone();
        damaged[^1] ^= 0x01;
        Assert.IsFalse(protector.Open(damaged, offset, largest: 0, out _, plain, out _));
        Assert.IsFalse(protector.Open(exact, packetNumberOffset: 0, largest: 0, out _, plain, out _));
        Assert.IsFalse(protector.Open(exact.AsSpan(0, offset + 19), offset, largest: 0, out _, plain, out _));
        Assert.IsFalse(protector.Open(exact, offset, QuicPacketNumber.MaxValue, out _, plain, out _));
        Assert.IsFalse(protector.Open((byte[])exact.Clone(), offset, largest: 0, out _, new byte[Payload.Length - 1], out _));

        byte[] direct = new byte[written];
        direct[0] = 0x41;
        Assert.AreEqual(written, protector.Seal(direct, 1 + DestinationId.Length + 2, 0x0201, Payload));
        Assert.AreEqual(0, protector.Seal(new byte[written - 1], 1 + DestinationId.Length + 2, 0x0201, Payload));

        byte[] two = [0xAB, 0xCD];
        byte[] tiny = new byte[1 + DestinationId.Length + 2 + two.Length + 16];
        Assert.AreEqual(tiny.Length, QuicPackets.SealShort(tiny, DestinationId, 0x0201, two, protector));
        Assert.IsTrue(protector.Open(tiny, offset, largest: 0, out ulong tinyNumber, new byte[two.Length], out int tinyLength));
        Assert.AreEqual(0x0201UL, tinyNumber);
        Assert.AreEqual(two.Length, tinyLength);

        byte[] header = new byte[32];
        Assert.AreEqual(0, protector.Seal(header, headerLength: 0, packetNumber: 1, Payload));
        header[0] = 0x00;
        Assert.AreEqual(0, protector.Seal(header, headerLength: 1, packetNumber: 1, Payload));

        protector.Dispose();
        protector.Dispose();
        Assert.ThrowsExactly<ObjectDisposedException>(() => protector.Seal(header, 1, 1, Payload));
    }

    [TestMethod]
    public void OpenFromReadsThePacketInPlaceAndMatchesOpen()
    {
        using var protector = QuicPacketProtector.FromInitial(DestinationId, client: true);
        byte[] wide = new byte[64];
        int written = QuicPackets.SealShort(wide, DestinationId, 0x0201, Payload, protector);
        byte[] packet = wide[..written];
        byte[] before = (byte[])packet.Clone();
        int offset = 1 + DestinationId.Length;
        byte[] plain = new byte[Payload.Length];
        Assert.IsTrue(protector.OpenFrom(packet, offset, largest: 0, out ulong number, plain, out int plainLength, out byte first));
        CollectionAssert.AreEqual(before, packet);
        Assert.AreEqual(0x0201UL, number);
        CollectionAssert.AreEqual(Payload, plain[..plainLength]);
        byte[] viaOpen = (byte[])packet.Clone();
        Assert.IsTrue(protector.Open(viaOpen, offset, largest: 0, out _, new byte[Payload.Length], out _));
        Assert.AreEqual(viaOpen[0], first);

        byte[] damaged = (byte[])packet.Clone();
        damaged[^1] ^= 0x01;
        Assert.IsFalse(protector.OpenFrom(damaged, offset, largest: 0, out _, plain, out _, out _));
        Assert.IsFalse(protector.OpenFrom(packet, packetNumberOffset: 0, largest: 0, out _, plain, out _, out _));
        Assert.IsFalse(protector.OpenFrom(packet.AsSpan(0, offset + 19), offset, largest: 0, out _, plain, out _, out _));
        Assert.IsFalse(protector.OpenFrom(packet, offset, QuicPacketNumber.MaxValue, out _, plain, out _, out _));
        Assert.IsFalse(protector.OpenFrom(packet, offset, largest: 0, out _, new byte[Payload.Length - 1], out _, out _));

        // A long header with a token reaches past the stack copy of the header.
        byte[] token = new byte[200];
        byte[] initial = new byte[512];
        int longWritten = QuicPackets.SealLong(initial, QuicPacketKind.Initial, new QuicPackets.LongHeaderIds(DestinationId, SourceId, token), 7, Payload, protector, 0);
        int longOffset = longWritten - Payload.Length - 16 - 2;
        Assert.IsTrue(longOffset + 4 > 128);
        byte[] longPlain = new byte[Payload.Length];
        Assert.IsTrue(protector.OpenFrom(initial.AsSpan(0, longWritten), longOffset, largest: 0, out ulong longNumber, longPlain, out int longLength, out _));
        Assert.AreEqual(7UL, longNumber);
        CollectionAssert.AreEqual(Payload, longPlain[..longLength]);
    }

    [TestMethod]
    public void OpenFromHandlesALongHeaderWithALargeToken()
    {
        using var protector = QuicPacketProtector.FromInitial(DestinationId, client: true);
        byte[] token = new byte[600];
        for (int i = 0; i < token.Length; i++)
        {
            token[i] = (byte)i;
        }

        byte[] initial = new byte[1024];
        int written = QuicPackets.SealLong(initial, QuicPacketKind.Initial, new QuicPackets.LongHeaderIds(DestinationId, SourceId, token), 9, Payload, protector, 0);
        int offset = written - Payload.Length - 16 - 2;
        Assert.IsTrue(offset + 4 > 128, "the header copy is larger than the stack buffer");

        byte[] plain = new byte[Payload.Length];
        Assert.IsTrue(protector.OpenFrom(initial.AsSpan(0, written), offset, largest: 0, out ulong number, plain, out int length, out _));
        Assert.AreEqual(9UL, number);
        CollectionAssert.AreEqual(Payload, plain[..length]);

        byte[] damaged = initial[..written];
        damaged[^1] ^= 0x01;
        Assert.IsFalse(protector.OpenFrom(damaged, offset, largest: 0, out _, plain, out _, out _), "a damaged long header is rejected and its rented buffer returned");
    }

    [TestMethod]
    public void ALongPacketPadsToTheMinimumAndCarriesAToken()
    {
        using var protector = QuicPacketProtector.FromSecret(new byte[32], QuicProtection.Initial);
        byte[] initial = new byte[256];
        int bare = QuicPackets.SealLong(initial, QuicPacketKind.Initial, new QuicPackets.LongHeaderIds(DestinationId, SourceId, default), 0x0302, Payload, protector, minimumDatagram: 0);
        Assert.AreEqual("C100000001088394C8F03E51570804515151510016D58CAA7475044467EF51033490BF0654C909E24285F4", Convert.ToHexString(initial.AsSpan(0, bare)));
        byte[] plain = new byte[Payload.Length];
        Assert.IsTrue(protector.Open(initial.AsSpan(0, bare), bare - Payload.Length - 16 - 2, largest: 0, out ulong number, plain, out int plainLength));
        Assert.AreEqual(0x0302UL, number);
        Assert.AreEqual(Payload.Length, plainLength);
        CollectionAssert.AreEqual(Payload, plain);
        byte[] token = [0xAA, 0xBB];
        byte[] tokenPacket = new byte[256];
        int withToken = QuicPackets.SealLong(tokenPacket, QuicPacketKind.Initial, new QuicPackets.LongHeaderIds(DestinationId, SourceId, token), 7, Payload, protector, 0);
        Assert.AreEqual("C900000001088394C8F03E515708045151515102AABB1644E3FFD6FB7A11FF42596F6A9E5B84F247E87B91FF00", Convert.ToHexString(tokenPacket.AsSpan(0, withToken)));
        byte[] handshakePacket = new byte[256];
        int handshake = QuicPackets.SealLong(handshakePacket, QuicPacketKind.Handshake, new QuicPackets.LongHeaderIds(DestinationId, SourceId, default), 7, Payload, protector, 0);
        Assert.AreEqual("EC00000001088394C8F03E5157080451515151160DC5FFD6FB7A5A2BC402BF7020DA2CBFDC256AA3B845", Convert.ToHexString(handshakePacket.AsSpan(0, handshake)));
        byte[] fittedLong = new byte[bare];
        Assert.AreEqual(bare, QuicPackets.SealLong(fittedLong, QuicPacketKind.Initial, new QuicPackets.LongHeaderIds(DestinationId, SourceId, default), 0x0302, Payload, protector, 0));

        int padded = QuicPackets.SealLong(new byte[2048], QuicPacketKind.Initial, new QuicPackets.LongHeaderIds(DestinationId, SourceId, default), 7, Payload, protector, 1200);
        Assert.IsTrue(padded >= 1200);
        Assert.AreEqual(0, QuicPackets.SealLong(new byte[32], QuicPacketKind.Handshake, new QuicPackets.LongHeaderIds(DestinationId, SourceId, default), 7, Payload, protector, 0));

        byte[] crowded = new byte[64];
        Assert.IsTrue(QuicPackets.SealLong(new byte[256], QuicPacketKind.Handshake, new QuicPackets.LongHeaderIds(DestinationId, SourceId, default), 9, crowded, protector, 0) > 0);
        Assert.IsTrue(QuicPackets.SealShort(new byte[128], new byte[20], 1, Payload, protector) > 0);
        Assert.IsTrue(QuicPackets.SealShort(new byte[64], ReadOnlySpan<byte>.Empty, 1, Payload, protector) > 0);
    }

    [TestMethod]
    public void MultiSpanSealMatchesContiguousSeal()
    {
        // The managed AES-128-GCM streams each span through one GHASH accumulator, and the ChaCha20-Poly1305 fallback
        // assembles a scratch buffer. Both must seal a header+payload span list byte-identically to the same bytes as
        // one contiguous span.
        QuicProtection[] protections = new QuicProtection[2];
        protections[0] = QuicProtection.Initial;
        protections[1] = new QuicProtection(HashAlgorithmName.SHA256, QuicPacketCipher.ChaCha20Poly1305, 32);
        foreach (QuicProtection protection in protections)
        {
            using QuicPacketProtector protector = protection.Cipher == QuicPacketCipher.Aes128Gcm
                ? QuicPacketProtector.FromInitial(DestinationId, client: true)
                : QuicPacketProtector.FromSecret(new byte[32], protection);

            byte[] header = [0x01, 0x02, 0x03];
            byte[] payload = [0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88, 0x99, 0x00, 0xAB];
            byte[] contiguous = new byte[header.Length + payload.Length];
            header.CopyTo(contiguous, 0);
            payload.CopyTo(contiguous, header.Length);

            byte[] single = new byte[128];
            int singleWritten = QuicPackets.SealShort(single, DestinationId, 0x0201, contiguous, protector);

            QuicPlaintextSpan[] spans = new QuicPlaintextSpan[2];
            spans[0] = new QuicPlaintextSpan(header, 0, header.Length, null, 0, null);
            spans[1] = new QuicPlaintextSpan(payload, 0, payload.Length, null, 0, null);
            byte[] multi = new byte[128];
            int multiWritten = QuicPackets.SealShort(multi, DestinationId, 0x0201, spans, protector);

            Assert.AreEqual(singleWritten, multiWritten);
            CollectionAssert.AreEqual(single.AsSpan(0, singleWritten).ToArray(), multi.AsSpan(0, multiWritten).ToArray());
        }
    }
}
