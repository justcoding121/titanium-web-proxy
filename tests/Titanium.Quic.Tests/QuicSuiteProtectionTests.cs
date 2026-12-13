using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

/// <summary>
/// The packet protection each TLS 1.3 suite needs over QUIC (RFC 9001 section 5). A suite decides the key schedule
/// hash, the AEAD, the packet protection key length, and the header protection cipher, so a connection that seals
/// every packet under a fixed AES-128-GCM-SHA256 schedule cannot complete a handshake with a peer that chose
/// <c>TLS_AES_256_GCM_SHA384</c> or <c>TLS_CHACHA20_POLY1305_SHA256</c>.
/// </summary>
[TestClass]
public sealed class QuicSuiteProtectionTests
{
    /// <summary>One TLS 1.3 suite on the wire, and the protection fields it must produce.</summary>
    private sealed record SuiteCase(ushort Suite, string Name, HashAlgorithmName Hash, QuicPacketCipher Cipher, int KeyLength, QuicHeaderCipher Header);

    private static readonly SuiteCase[] Suites =
    [
        new(0x1301, "TLS_AES_128_GCM_SHA256", HashAlgorithmName.SHA256, QuicPacketCipher.Aes128Gcm, 16, QuicHeaderCipher.Aes128),
        new(0x1302, "TLS_AES_256_GCM_SHA384", HashAlgorithmName.SHA384, QuicPacketCipher.Aes256Gcm, 32, QuicHeaderCipher.Aes256),
        new(0x1303, "TLS_CHACHA20_POLY1305_SHA256", HashAlgorithmName.SHA256, QuicPacketCipher.ChaCha20Poly1305, 32, QuicHeaderCipher.ChaCha20),
    ];

    [TestMethod]
    public void EachTls13SuiteSelectsItsOwnHashKeyLengthAndHeaderCipher()
    {
        foreach (SuiteCase expected in Suites)
        {
            Assert.IsTrue(QuicProtection.TryFromCipherSuite(expected.Suite, out QuicProtection protection), "suite " + expected.Name + " must map");
            Assert.AreEqual(expected.Hash, protection.Hash, expected.Name + " hash");
            Assert.AreEqual(expected.Cipher, protection.Cipher, expected.Name + " AEAD");
            Assert.AreEqual(expected.KeyLength, protection.KeyLength, expected.Name + " key length");
            Assert.AreEqual(expected.Header, protection.HeaderCipher, expected.Name + " header protection cipher");

            // The traffic secret is the hash output length, so SHA-384 traffic uses 48 bytes.
            Assert.AreEqual(expected.Hash == HashAlgorithmName.SHA384 ? 48 : 32, protection.HashLength, expected.Name + " secret length");

            // RFC 9001 section 5.4.3: the header protection key is the same length as the packet protection key.
            int headerKeyLength = protection.HeaderCipher is QuicHeaderCipher.ChaCha20 or QuicHeaderCipher.Aes256 ? 32 : 16;
            Assert.AreEqual(protection.KeyLength, headerKeyLength, expected.Name + " header protection key length");
        }
    }

    [TestMethod]
    public void TheInitialSpaceIsSha256Aes128WithASixteenByteKey()
    {
        // RFC 9001 section 5.2 fixes the Initial space, so it never follows the negotiated suite.
        Assert.AreEqual(HashAlgorithmName.SHA256, QuicProtection.Initial.Hash);
        Assert.AreEqual(QuicPacketCipher.Aes128Gcm, QuicProtection.Initial.Cipher);
        Assert.AreEqual(16, QuicProtection.Initial.KeyLength);
        Assert.AreEqual(QuicHeaderCipher.Aes128, QuicProtection.Initial.HeaderCipher);
    }

    [TestMethod]
    public void ASuiteOutsideTls13IsRefused()
    {
        // A TLS 1.2 suite, and the value a handshake reports before it selects anything, have no QUIC key schedule.
        Assert.IsFalse(QuicProtection.TryFromCipherSuite(0xC02B, out _));
        Assert.IsFalse(QuicProtection.TryFromCipherSuite(0x0000, out _));
    }

    [TestMethod]
    public void EachSuiteProtectorRoundTripsItsOwnTrafficSecret()
    {
        Span<byte> secret = stackalloc byte[48];
        for (int i = 0; i < secret.Length; i++)
        {
            secret[i] = (byte)(0x40 + i);
        }

        foreach (SuiteCase expected in Suites)
        {
            Assert.IsTrue(QuicProtection.TryFromCipherSuite(expected.Suite, out QuicProtection protection));
            byte[] traffic = secret[..protection.HashLength].ToArray();
            byte[] payload = [0x01, 0x02, 0x03, 0x04, 0x05];
            using QuicPacketProtector sealer = QuicPacketProtector.FromSecret(traffic, protection);
            using QuicPacketProtector opener = QuicPacketProtector.FromSecret(traffic, protection);

            byte[] packet = new byte[1 + 8 + 2 + payload.Length + 16 + 32];
            int written = QuicPackets.SealShort(packet, DestinationId, 0x0201, payload, sealer);
            Assert.IsTrue(written > 0, expected.Name + " must seal");

            byte[] plain = new byte[payload.Length];
            int offset = 1 + DestinationId.Length;
            Assert.IsTrue(opener.Open(packet.AsSpan(0, written).ToArray(), offset, largest: 0, out ulong number, plain, out int plainLength), expected.Name + " must open its own packet");
            Assert.AreEqual(0x0201UL, number, expected.Name + " packet number");
            CollectionAssert.AreEqual(payload, plain[..plainLength], expected.Name + " payload");

            AssertSealedUnderItsOwnSuite(traffic, protection, packet.AsSpan(0, written).ToArray(), expected);
        }
    }

    [TestMethod]
    public void ATwoByteHeaderSampleIsProtectedWithTheSuiteHeaderCipher()
    {
        // A header protection mask is the first 5 bytes of the header cipher applied to a 16-byte sample. AES-128,
        // AES-256, and ChaCha20 give different masks for one key, so a wrong cipher never opens a peer's packet.
        byte[] sample = Convert.FromHexString("000102030405060708090A0B0C0D0E0F");
        var masks = new List<string>();
        foreach ((QuicHeaderCipher cipher, int length) in new[] { (QuicHeaderCipher.Aes128, 16), (QuicHeaderCipher.Aes256, 32), (QuicHeaderCipher.ChaCha20, 32) })
        {
            byte[] key = new byte[length];
            key[0] = 0x2A;
            using var protection = new QuicHeaderProtection(cipher, key);
            byte[] packet = new byte[1 + 8 + 4 + 16];
            sample.CopyTo(packet, 1 + 8 + 4);
            packet[0] = 0x40;
            Assert.IsTrue(protection.Protect(packet, 1 + 8, sample), cipher + " must protect");
            masks.Add(Convert.ToHexString(packet.AsSpan(0, 2)));
        }

        CollectionAssert.AllItemsAreUnique(masks, "the three header ciphers must not produce one mask: " + string.Join(", ", masks));
    }

    [TestMethod]
    public void ATrailingZeroTailDoesNotChangeASuiteSha256Secret()
    {
        // The handshake scratch buffer is sized for the longest suite (48 bytes), so a SHA-256 secret arrives with 16
        // trailing zeros. HKDF uses the whole span as its key, so those zeros must be cut off or every derived key
        // differs from the peer's.
        byte[] exact = new byte[32];
        new Random(7).NextBytes(exact);
        byte[] padded = new byte[48];
        exact.CopyTo(padded, 0);

        using QuicPacketProtector fromExact = QuicPacketProtector.FromSecret(exact, QuicProtection.Initial);
        using QuicPacketProtector fromPadded = QuicPacketProtector.FromSecret(padded, QuicProtection.Initial);
        byte[] payload = [0x0A, 0x0B, 0x0C];
        byte[] packet = new byte[1 + DestinationId.Length + 2 + payload.Length + 16];
        Assert.IsTrue(QuicPackets.SealShort(packet, DestinationId, 0x0302, payload, fromExact) > 0);

        byte[] plain = new byte[payload.Length];
        Assert.IsTrue(
            fromPadded.Open(packet, 1 + DestinationId.Length, largest: 0, out _, plain, out int plainLength),
            "a 48-byte buffer whose first 32 bytes are the secret must derive the same keys as the 32-byte secret");
        Assert.AreEqual(payload.Length, plainLength);
        CollectionAssert.AreEqual(payload, plain[..plainLength]);
    }

    [TestMethod]
    public void ATamperedPacketFailsAuthenticationUnderEverySuite()
    {
        // The header protection is removed first, so a damaged body must fail the AEAD open rather than throw.
        // ChaCha20-Poly1305 reports that as AuthenticationTagMismatchException, and a protector that let it escape
        // would abort the receive loop instead of dropping the packet.
        Span<byte> secret = stackalloc byte[48];
        for (int i = 0; i < secret.Length; i++)
        {
            secret[i] = (byte)(0x60 + i);
        }

        foreach (SuiteCase expected in Suites)
        {
            Assert.IsTrue(QuicProtection.TryFromCipherSuite(expected.Suite, out QuicProtection protection));
            byte[] traffic = secret[..protection.HashLength].ToArray();
            byte[] payload = [0x11, 0x22, 0x33, 0x44];
            using QuicPacketProtector sealer = QuicPacketProtector.FromSecret(traffic, protection);
            using QuicPacketProtector opener = QuicPacketProtector.FromSecret(traffic, protection);

            byte[] packet = new byte[1 + DestinationId.Length + 2 + payload.Length + 16];
            Assert.IsTrue(QuicPackets.SealShort(packet, DestinationId, 0x0201, payload, sealer) > 0);

            byte[] tampered = (byte[])packet.Clone();
            tampered[^1] ^= 0x01;
            byte[] plain = new byte[payload.Length];
            Assert.IsFalse(
                opener.Open(tampered, 1 + DestinationId.Length, largest: 0, out _, plain, out _),
                expected.Name + " must reject a packet with a flipped tag bit instead of throwing");
        }
    }

    private static void AssertSealedUnderItsOwnSuite(byte[] trafficSecret, in QuicProtection protection, byte[] packet, SuiteCase expected)
    {
        // A peer that assumes AES-128-GCM-SHA256, which is what a hardcoded protector does, must fail to open a
        // packet sealed under another suite. This is the defect the interop test catches on the wire.
        if (expected.Cipher == QuicPacketCipher.Aes128Gcm && expected.Hash == HashAlgorithmName.SHA256)
        {
            return;
        }

        using QuicPacketProtector fixedSha256 = QuicPacketProtector.FromSecret(trafficSecret.AsSpan(0, 32), QuicProtection.Initial);
        byte[] plain = new byte[packet.Length];
        Assert.IsFalse(
            fixedSha256.Open(packet, 1 + DestinationId.Length, largest: 0, out _, plain, out _),
            "a packet sealed under " + expected.Name + " must not open under AES-128-GCM-SHA256");
    }

    private static readonly byte[] DestinationId = [0x51, 0x51, 0x51, 0x51];
}
