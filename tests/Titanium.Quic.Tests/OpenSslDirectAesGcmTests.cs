using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using QuicManagedAesGcm = Titanium.Tls.ManagedAesGcm;

namespace Titanium.Quic.Tests;

/// <summary>
/// Direct libcrypto AES-128-GCM encrypt must match the managed cipher, including split spans, and must fall back
/// when the library is treated as missing. Linux-only cases are inconclusive on other systems.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class OpenSslDirectAesGcmTests
{
    private static readonly byte[] DestinationId = Convert.FromHexString("8394c8f03e515708");

    [TestCleanup]
    public void Restore()
    {
        OpenSslDirectAesGcm.UseForTest(null);
        OpenSslDirectAesGcm.ForceUnavailableForTest(null);
        QuicManagedAesGcm.UseForTest(null);
    }

    [TestMethod]
    public void DirectEncryptMatchesManagedForTheListedSizesAndSplitSpans()
    {
        SkipUnlessLinuxDirect();
        OpenSslDirectAesGcm.UseForTest(true);
        QuicManagedAesGcm.UseForTest(true);
        int[] sizes = [0, 1, 15, 16, 17, 255, 1443];
        byte[] key = RandomNumberGenerator.GetBytes(16);
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] header = RandomNumberGenerator.GetBytes(20);
        using var managed = QuicManagedAesGcm.Create(key);
        using var direct = OpenSslDirectAesGcm.TryCreate(key);
        Assert.IsNotNull(direct);
        foreach (int size in sizes)
        {
            AssertAeadMatch(managed, direct, nonce, header, size, split: false);
            if (size > 1)
            {
                AssertAeadMatch(managed, direct, nonce, header, size, split: true);
            }

            // Packet Seal needs room for the 16-byte header-protection sample, so sizes 0 and 1 stay on the AEAD check.
            if (size >= 15)
            {
                AssertMatch(size, split: false);
                AssertMatch(size, split: true);
            }
        }
    }

    [TestMethod]
    public void DirectSealOpensWithTheManagedCipher()
    {
        SkipUnlessLinuxDirect();
        OpenSslDirectAesGcm.UseForTest(true);
        QuicManagedAesGcm.UseForTest(true);
        using var protector = QuicPacketProtector.FromInitial(DestinationId, client: true);
        Assert.IsTrue(protector.UsesDirectAead);
        byte[] payload = RandomNumberGenerator.GetBytes(1443);
        byte[] packet = new byte[1 + DestinationId.Length + 2 + payload.Length + 16];
        Assert.AreEqual(packet.Length, QuicPackets.SealShort(packet, DestinationId, 7, payload, protector));
        byte[] plain = new byte[payload.Length];
        Assert.IsTrue(protector.Open(packet, 1 + DestinationId.Length, largest: 0, out ulong number, plain, out int plainLength));
        Assert.AreEqual(7UL, number);
        Assert.AreEqual(payload.Length, plainLength);
        CollectionAssert.AreEqual(payload, plain);
        Assert.IsTrue(OpenSslDirectAesGcm.SealCount > 0);
    }

    [TestMethod]
    public void MissingLibcryptoFallsBackToTheManagedCipher()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("The direct libcrypto path is Linux-only.");
        }

        QuicManagedAesGcm.UseForTest(true);
        OpenSslDirectAesGcm.UseForTest(true);
        OpenSslDirectAesGcm.ForceUnavailableForTest(true);
        using var protector = QuicPacketProtector.FromInitial(DestinationId, client: true);
        Assert.IsFalse(protector.UsesDirectAead);
        Assert.IsTrue(protector.UsesManagedAead);
        byte[] payload = [0x01, 0x02, 0x03, 0x04];
        byte[] packet = new byte[1 + DestinationId.Length + 2 + payload.Length + 16];
        Assert.AreEqual(packet.Length, QuicPackets.SealShort(packet, DestinationId, 1, payload, protector));
        byte[] plain = new byte[payload.Length];
        Assert.IsTrue(protector.Open(packet, 1 + DestinationId.Length, largest: 0, out _, plain, out int plainLength));
        Assert.AreEqual(payload.Length, plainLength);
        CollectionAssert.AreEqual(payload, plain);
    }

    [TestMethod]
    public void TheSwitchStaysOffByDefault()
    {
        OpenSslDirectAesGcm.UseForTest(null);
        OpenSslDirectAesGcm.ForceUnavailableForTest(null);
        QuicManagedAesGcm.UseForTest(true);
        using var protector = QuicPacketProtector.FromInitial(DestinationId, client: true);
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TITANIUM_OPENSSL_DIRECT_AESGCM")))
        {
            Assert.IsFalse(protector.UsesDirectAead);
        }
    }

    private static void AssertAeadMatch(QuicManagedAesGcm managed, OpenSslDirectAesGcm direct, byte[] nonce, byte[] header, int size, bool split)
    {
        byte[] payload = size == 0 ? [] : RandomNumberGenerator.GetBytes(size);
        byte[] managedCt = new byte[size];
        byte[] managedTag = new byte[16];
        byte[] directCt = new byte[size];
        byte[] directTag = new byte[16];
        if (!split || size < 2)
        {
            managed.Encrypt(nonce, payload, managedCt, managedTag, header);
            var one = new QuicPlaintextSpan(payload.Length == 0 ? [0] : payload, 0, payload.Length, null, 0);
            Assert.IsTrue(direct.TryEncryptSpans(nonce, MemoryMarshal.CreateReadOnlySpan(ref one, 1), directCt, directTag, header));
        }
        else
        {
            int mid = size / 2;
            ManagedAesGcmStream(managed, nonce, header, payload, mid, managedCt, managedTag);
            var spans = new QuicPlaintextSpan[2];
            spans[0] = new QuicPlaintextSpan(payload, 0, mid, null, 0);
            spans[1] = new QuicPlaintextSpan(payload, mid, size - mid, null, 0);
            Assert.IsTrue(direct.TryEncryptSpans(nonce, spans, directCt, directTag, header));
        }

        CollectionAssert.AreEqual(managedCt, directCt, $"ciphertext size={size} split={split}");
        CollectionAssert.AreEqual(managedTag, directTag, $"tag size={size} split={split}");
    }

    private static void ManagedAesGcmStream(QuicManagedAesGcm managed, byte[] nonce, byte[] header, byte[] payload, int mid, byte[] ciphertext, byte[] tag)
    {
        QuicManagedAesGcm.Stream stream = managed.CreateStream();
        stream.Init(nonce, header);
        stream.Process(payload.AsSpan(0, mid), ciphertext.AsSpan(0, mid));
        stream.Process(payload.AsSpan(mid), ciphertext.AsSpan(mid));
        stream.Finish(tag);
    }

    private static void AssertMatch(int size, bool split)
    {
        byte[] payload = size == 0 ? [] : RandomNumberGenerator.GetBytes(size);
        byte[] managedPacket;
        OpenSslDirectAesGcm.UseForTest(false);
        using (var managed = QuicPacketProtector.FromInitial(DestinationId, client: true))
        {
            Assert.IsFalse(managed.UsesDirectAead);
            managedPacket = Seal(managed, payload, split);
        }

        OpenSslDirectAesGcm.UseForTest(true);
        using var direct = QuicPacketProtector.FromInitial(DestinationId, client: true);
        Assert.IsTrue(direct.UsesDirectAead, "direct path was requested and libcrypto is present");
        byte[] directPacket = Seal(direct, payload, split);
        CollectionAssert.AreEqual(managedPacket, directPacket, $"size={size} split={split}");
    }

    private static byte[] Seal(QuicPacketProtector protector, byte[] payload, bool split)
    {
        const int packetNumberLength = 2;
        int headerLength = 1 + DestinationId.Length + packetNumberLength;
        byte[] packet = new byte[headerLength + payload.Length + 16];
        packet[0] = 0x41;
        DestinationId.CopyTo(packet, 1);
        packet[headerLength - 1] = 9;
        if (!split || payload.Length < 2)
        {
            Assert.AreEqual(packet.Length, protector.Seal(packet, headerLength, 9, payload));
            return packet;
        }

        int mid = payload.Length / 2;
        var spans = new QuicPlaintextSpan[2];
        spans[0] = new QuicPlaintextSpan(payload, 0, mid, null, 0);
        spans[1] = new QuicPlaintextSpan(payload, mid, payload.Length - mid, null, 0);
        Assert.AreEqual(packet.Length, protector.Seal(packet, headerLength, 9, spans));
        return packet;
    }

    private static void SkipUnlessLinuxDirect()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("The direct libcrypto path is Linux-only.");
        }

        if (!QuicManagedAesGcm.IsSupported)
        {
            Assert.Inconclusive("This CPU does not have the managed AES-GCM instructions.");
        }

        OpenSslDirectAesGcm.UseForTest(true);
        if (!OpenSslDirectAesGcm.Enabled)
        {
            Assert.Inconclusive("libcrypto.so.3 or an EVP symbol is missing.");
        }
    }
}
