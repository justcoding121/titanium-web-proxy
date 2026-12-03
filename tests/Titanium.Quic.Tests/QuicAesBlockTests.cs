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
    public void RefusesKeysOfOtherLengths()
    {
        Assert.IsNull(QuicAesBlock.TryCreate(new byte[15]));
        Assert.IsNull(QuicAesBlock.TryCreate(new byte[32]));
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
}
