using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ArmAdvSimd = System.Runtime.Intrinsics.Arm.AdvSimd;
using ArmAes = System.Runtime.Intrinsics.Arm.Aes;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicAesBlockTests
{
    [TestMethod]
    public void MatchesTheFips197Vector()
    {
        if (!QuicAesBlock.IsSupported)
        {
            Assert.IsNull(QuicAesBlock.TryCreate(new byte[16]));
            return;
        }

        byte[] key = Convert.FromHexString("000102030405060708090a0b0c0d0e0f");
        byte[] plain = Convert.FromHexString("00112233445566778899aabbccddeeff");
        byte[] expected = Convert.FromHexString("69c4e0d86a7b0430d8cdb78070b4c55a");
        QuicAesBlock block = QuicAesBlock.TryCreate(key)!;
        byte[] cipher = new byte[16];
        block.Encrypt(plain, cipher);
        CollectionAssert.AreEqual(expected, cipher);
        byte[] prefix = new byte[5];
        block.EncryptPrefix(plain, prefix);
        CollectionAssert.AreEqual(expected[..5], prefix);
    }

    [TestMethod]
    public void MatchesThePlatformCipherOnRandomKeysAndBlocks()
    {
        if (!QuicAesBlock.IsSupported)
        {
            return;
        }

        byte[] key = new byte[16];
        byte[] plain = new byte[16];
        byte[] fast = new byte[16];
        byte[] reference = new byte[16];
        for (int i = 0; i < 2000; i++)
        {
            RandomNumberGenerator.Fill(key);
            RandomNumberGenerator.Fill(plain);
            QuicAesBlock block = QuicAesBlock.TryCreate(key)!;
            using var aes = Aes.Create();
            aes.Key = key;
            aes.EncryptEcb(plain, reference, PaddingMode.None);
            block.Encrypt(plain, fast);
            CollectionAssert.AreEqual(reference, fast);
        }
    }

    [TestMethod]
    public void ArmPathMatchesTheFallbackMaskOnRandomKeysAndBlocks()
    {
        bool arm = ArmAes.IsSupported && ArmAdvSimd.IsSupported;
        if (RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
        {
            Assert.IsTrue(arm, "Arm64 executes the AESE header-protection path");
            Assert.IsTrue(QuicAesBlock.IsSupported);
        }

        if (!arm)
        {
            return;
        }

        byte[] key = new byte[16];
        byte[] plain = new byte[16];
        byte[] fast = new byte[16];
        byte[] reference = new byte[16];
        for (int i = 0; i < 2000; i++)
        {
            RandomNumberGenerator.Fill(key);
            RandomNumberGenerator.Fill(plain);
            QuicAesBlock block = QuicAesBlock.TryCreate(key)!;
            Assert.IsTrue(block.UsesArmInstructions, "the Arm path produced this mask");
            using var aes = Aes.Create();
            aes.Key = key;
            aes.EncryptEcb(plain, reference, PaddingMode.None);
            block.Encrypt(plain, fast);
            CollectionAssert.AreEqual(reference, fast, "the Arm mask matches Aes.EncryptEcb");
        }
    }

    [TestMethod]
    public void MatchesTheFips197Aes256Vector()
    {
        if (!QuicAesBlock.IsSupported)
        {
            Assert.IsNull(QuicAesBlock.TryCreate(new byte[32]));
            return;
        }

        byte[] key = Convert.FromHexString("000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f");
        byte[] plain = Convert.FromHexString("00112233445566778899aabbccddeeff");
        byte[] expected = Convert.FromHexString("8ea2b7ca516745bfeafc49904b496089");
        QuicAesBlock block = QuicAesBlock.TryCreate(key)!;
        byte[] cipher = new byte[16];
        block.Encrypt(plain, cipher);
        CollectionAssert.AreEqual(expected, cipher);
        byte[] prefix = new byte[5];
        block.EncryptPrefix(plain, prefix);
        CollectionAssert.AreEqual(expected[..5], prefix);
        block.Clear();
    }

    [TestMethod]
    public void MatchesThePlatformCipherOnRandomAes256KeysAndBlocks()
    {
        if (!QuicAesBlock.IsSupported)
        {
            return;
        }

        byte[] key = new byte[32];
        byte[] plain = new byte[16];
        byte[] fast = new byte[16];
        byte[] reference = new byte[16];
        for (int i = 0; i < 2000; i++)
        {
            RandomNumberGenerator.Fill(key);
            RandomNumberGenerator.Fill(plain);
            QuicAesBlock block = QuicAesBlock.TryCreate(key)!;
            using var aes = Aes.Create();
            aes.Key = key;
            aes.EncryptEcb(plain, reference, PaddingMode.None);
            block.Encrypt(plain, fast);
            CollectionAssert.AreEqual(reference, fast);
        }
    }

    [TestMethod]
    public void RefusesKeysOfOtherLengths()
    {
        Assert.IsNull(QuicAesBlock.TryCreate(new byte[15]));
        Assert.IsNull(QuicAesBlock.TryCreate(new byte[24]));
        Assert.IsNull(QuicAesBlock.TryCreate(new byte[31]));
    }

    [TestMethod]
    public void HeaderProtectionMasksTheSamePacketNumberBytesAsThePlatformCipher()
    {
        byte[] key = new byte[16];
        RandomNumberGenerator.Fill(key);
        using var protection = new QuicHeaderProtection(QuicHeaderCipher.Aes128, key);
        using var aes = Aes.Create();
        aes.Key = key;
        for (int i = 0; i < 200; i++)
        {
            byte[] sample = new byte[16];
            RandomNumberGenerator.Fill(sample);
            byte[] packet = new byte[40];
            RandomNumberGenerator.Fill(packet);
            packet[0] = (byte)(0x40 | (packet[0] & 0x3f));
            byte[] expected = (byte[])packet.Clone();
            byte[] mask = aes.EncryptEcb(sample, PaddingMode.None);
            int length = (expected[0] & 0x03) + 1;
            expected[0] ^= (byte)(mask[0] & 0x1f);
            for (int n = 0; n < length; n++)
            {
                expected[1 + n] ^= mask[1 + n];
            }

            Assert.IsTrue(protection.Protect(packet, 1, sample));
            CollectionAssert.AreEqual(expected, packet);
        }
    }

    [TestMethod]
    public void Aes256HeaderProtectionMasksTheSamePacketNumberBytesAsThePlatformCipher()
    {
        byte[] key = new byte[32];
        RandomNumberGenerator.Fill(key);
        using var protection = new QuicHeaderProtection(QuicHeaderCipher.Aes256, key);
        using var aes = Aes.Create();
        aes.Key = key;
        for (int i = 0; i < 200; i++)
        {
            byte[] sample = new byte[16];
            RandomNumberGenerator.Fill(sample);
            byte[] packet = new byte[40];
            RandomNumberGenerator.Fill(packet);
            packet[0] = (byte)(0x40 | (packet[0] & 0x3f));
            byte[] expected = (byte[])packet.Clone();
            byte[] mask = aes.EncryptEcb(sample, PaddingMode.None);
            int length = (expected[0] & 0x03) + 1;
            expected[0] ^= (byte)(mask[0] & 0x1f);
            for (int n = 0; n < length; n++)
            {
                expected[1 + n] ^= mask[1 + n];
            }

            Assert.IsTrue(protection.Protect(packet, 1, sample));
            CollectionAssert.AreEqual(expected, packet);
            Assert.IsTrue(protection.Remove(packet, 1, sample));
        }
    }

    [TestMethod]
    public void Rfc9001AppendixAHeaderMaskMatchesThePlatformCipher()
    {
        byte[] key = Convert.FromHexString("9f50449e04a0e810283a1e9933adedd2");
        byte[] sample = Convert.FromHexString("d1b1c98dd7689fb8ec11d242b123dc9b");
        using var aes = Aes.Create();
        aes.Key = key;
        byte[] expected = aes.EncryptEcb(sample, PaddingMode.None);
        if (QuicAesBlock.IsSupported)
        {
            QuicAesBlock block = QuicAesBlock.TryCreate(key)!;
            byte[] mask = new byte[16];
            block.Encrypt(sample, mask);
            CollectionAssert.AreEqual(expected, mask);
        }

        using var protection = new QuicHeaderProtection(QuicHeaderCipher.Aes128, key);
        byte[] header = Convert.FromHexString("c300000001088394c8f03e5157080000449e00000002");
        Assert.IsTrue(protection.Protect(header, 18, sample));
        CollectionAssert.AreEqual(Convert.FromHexString("c000000001088394c8f03e5157080000449e7b9aec34"), header);
    }

    [TestMethod]
    public void HeaderProtectionRoundTripsShortAndLongHeadersFromThePacketSample()
    {
        AssertRoundTrip(QuicHeaderCipher.Aes128, 16);
        AssertRoundTrip(QuicHeaderCipher.Aes256, 32);
    }

    private static void AssertRoundTrip(QuicHeaderCipher cipher, int keyLength)
    {
        byte[] key = keyLength == 16
            ? Convert.FromHexString("9f50449e04a0e810283a1e9933adedd2")
            : Convert.FromHexString("000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f");
        using var protection = new QuicHeaderProtection(cipher, key);
        using var aes = Aes.Create();
        aes.Key = key;

        byte[] sample = Convert.FromHexString("d1b1c98dd7689fb8ec11d242b123dc9b");
        byte[] mask = aes.EncryptEcb(sample, PaddingMode.None);
        Assert.AreNotEqual(0, mask[0] & 0x1f, "the short-header first-byte mask is non-zero");
        Assert.AreNotEqual(0, mask[1], "the first packet-number mask byte is non-zero");
        Assert.AreNotEqual(0, mask[2], "the second packet-number mask byte is non-zero");

        byte[] shortHeader = new byte[1 + 8 + 2 + 16 + 16];
        for (int i = 0; i < shortHeader.Length; i++)
        {
            shortHeader[i] = (byte)(i * 17);
        }

        shortHeader[0] = 0x41;
        sample.CopyTo(shortHeader.AsSpan(13, 16));
        byte[] shortOriginal = (byte[])shortHeader.Clone();
        Assert.IsTrue(protection.Protect(shortHeader, 9, shortHeader.AsSpan(13, 16)));
        AssertMaskedShortHeader(shortOriginal, shortHeader, mask);
        Assert.IsTrue(protection.Remove(shortHeader, 9, shortHeader.AsSpan(13, 16)));
        CollectionAssert.AreEqual(shortOriginal, shortHeader);

        byte[] longHeader = Convert.FromHexString("c300000001088394c8f03e5157080000449e00000002");
        byte[] longOriginal = (byte[])longHeader.Clone();
        Assert.IsTrue(protection.Protect(longHeader, 18, sample));
        Assert.AreEqual((byte)(longOriginal[0] ^ (mask[0] & 0x0f)), longHeader[0]);
        Assert.IsTrue(protection.Remove(longHeader, 18, sample));
        CollectionAssert.AreEqual(longOriginal, longHeader);

        byte[] fromRef = (byte[])shortOriginal.Clone();
        byte[] fromSpan = (byte[])shortOriginal.Clone();
        Assert.IsTrue(protection.Protect(fromRef, 9, ref fromRef[13]));
        Assert.IsTrue(protection.Protect(fromSpan, 9, fromSpan.AsSpan(13, 16)));
        CollectionAssert.AreEqual(fromSpan, fromRef);
        AssertMaskedShortHeader(shortOriginal, fromRef, mask);
    }

    private static void AssertMaskedShortHeader(byte[] original, byte[] masked, byte[] mask)
    {
        Assert.AreEqual((byte)(original[0] ^ (mask[0] & 0x1f)), masked[0]);
        int length = (original[0] & 0x03) + 1;
        bool headerOrPacketNumberChanged = original[0] != masked[0];
        for (int n = 0; n < length; n++)
        {
            Assert.AreEqual((byte)(original[9 + n] ^ mask[1 + n]), masked[9 + n]);
            headerOrPacketNumberChanged |= original[9 + n] != masked[9 + n];
        }

        Assert.IsTrue(headerOrPacketNumberChanged, "header protection changes the first byte or a packet-number byte");
        CollectionAssert.AreEqual(original[13..], masked[13..]);
    }
}
