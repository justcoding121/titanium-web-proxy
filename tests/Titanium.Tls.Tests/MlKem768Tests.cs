using System;
using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Tls.Tests.Support;

namespace Titanium.Tls.Tests;

[TestClass]
public sealed class KeccakTests
{
    [TestMethod]
    public void ManagedSha3AndShakeMatchThePlatform()
    {
        if (!SHA3_256.IsSupported)
        {
            Assert.Inconclusive("SHA-3 is not available on this runtime.");
            return;
        }

        byte[] message = "ML-KEM"u8.ToArray();
        Span<byte> managed = stackalloc byte[64];
        Span<byte> platform = stackalloc byte[64];
        ManagedKeccak keccak = ManagedKeccak.Instance;
        keccak.Sha3_256(message, managed[..32]);
        SHA3_256.HashData(message, platform[..32]);
        Assert.IsTrue(managed[..32].SequenceEqual(platform[..32]));
        keccak.Sha3_512(message, managed);
        SHA3_512.HashData(message, platform);
        Assert.IsTrue(managed.SequenceEqual(platform));
        keccak.Shake128(message, managed);
        Shake128.HashData(message, platform);
        Assert.IsTrue(managed.SequenceEqual(platform));
        keccak.Shake256(message, managed);
        Shake256.HashData(message, platform);
        Assert.IsTrue(managed.SequenceEqual(platform));
        keccak.Sha3_256(ReadOnlySpan<byte>.Empty, managed[..32]);
        SHA3_256.HashData(ReadOnlySpan<byte>.Empty, platform[..32]);
        Assert.IsTrue(managed[..32].SequenceEqual(platform[..32]));
    }

    [TestMethod]
    public void ManagedSha3MatchesNistShortVectors()
    {
        ManagedKeccak keccak = ManagedKeccak.Instance;
        Span<byte> output = stackalloc byte[200];
        keccak.Sha3_256(ReadOnlySpan<byte>.Empty, output[..32]);
        Assert.IsTrue(output[..32].SequenceEqual(Convert.FromHexString("a7ffc6f8bf1ed76651c14756a061d662f580ff4de43b49fa82d80a4b80f8434a")));
        keccak.Sha3_256("abc"u8, output[..32]);
        Assert.IsTrue(output[..32].SequenceEqual(Convert.FromHexString("3a985da74fe225b2045c172d6bd390bd855f086e3e9d525b46bfe24511431532")));
        keccak.Sha3_512(ReadOnlySpan<byte>.Empty, output[..64]);
        Assert.IsTrue(output[..64].SequenceEqual(Convert.FromHexString("a69f73cca23a9ac5c8b567dc185a756e97c982164fe25859e0d1dcc1475c80a615b2123af1f5f94c11e3e9402c3ac558f500199d95b6d3e301758586281dcd26")));
        keccak.Sha3_512("abc"u8, output[..64]);
        Assert.IsTrue(output[..64].SequenceEqual(Convert.FromHexString("b751850b1a57168a5693cd924b6b096e08f621827444f70d884f5d0240d2712e10e116e9192af3c91a7ec57647e3934057340b4cf408d5a56592f8274eec53f0")));
        keccak.Shake128(ReadOnlySpan<byte>.Empty, output[..32]);
        Assert.IsTrue(output[..32].SequenceEqual(Convert.FromHexString("7f9c2ba4e88f827d616045507605853ed73b8093f6efbc88eb1a6eacfa66ef26")));
        keccak.Shake128("abc"u8, output[..32]);
        Assert.IsTrue(output[..32].SequenceEqual(Convert.FromHexString("5881092dd818bf5cf8a3ddb793fbcba74097d5c526a6d35f97b83351940f2cc8")));
        keccak.Shake256(ReadOnlySpan<byte>.Empty, output[..32]);
        Assert.IsTrue(output[..32].SequenceEqual(Convert.FromHexString("46b9dd2b0ba88d13233b3feb743eeb243fcd52ea62b81b82b50c27646ed5762f")));
        keccak.Shake256("abc"u8, output[..32]);
        Assert.IsTrue(output[..32].SequenceEqual(Convert.FromHexString("483366601360a8771c6863080cc4114d8db44530f8f1e1ee4f94ea37e78b5739")));
        keccak.Shake128(ReadOnlySpan<byte>.Empty, output);
        Assert.IsTrue(output.SequenceEqual(Convert.FromHexString("7f9c2ba4e88f827d616045507605853ed73b8093f6efbc88eb1a6eacfa66ef263cb1eea988004b93103cfb0aeefd2a686e01fa4a58e8a3639ca8a1e3f9ae57e235b8cc873c23dc62b8d260169afa2f75ab916a58d974918835d25e6a435085b2badfd6dfaac359a5efbb7bcc4b59d538df9a04302e10c8bc1cbf1a0b3a5120ea17cda7cfad765f5623474d368ccca8af0007cd9f5e4c849f167a580b14aabdefaee7eef47cb0fca9767be1fda69419dfb927e9df07348b196691abaeb580b32def58538b8d23f877")));
        byte[] block = new byte[200];
        Array.Fill(block, (byte)'a');
        keccak.Sha3_256(block, output[..32]);
        Assert.IsTrue(output[..32].SequenceEqual(Convert.FromHexString("cce34485baf2bf2aca99b94833892a4f52896d3d153f7b840cc4f9fe695f1387")));
    }
}

[TestClass]
public sealed class MlKem768Tests
{
    [TestMethod]
    public void ZetaPowersMatchFips203AppendixA()
    {
        Assert.AreEqual(1, Pow(17, 0));
        Assert.AreEqual(1729, Pow(17, BitRev7(1)));
        Assert.AreEqual(2580, Pow(17, BitRev7(2)));
        Assert.AreEqual(3289, Pow(17, BitRev7(3)));
        Assert.AreEqual(17, Pow(17, (2 * BitRev7(0)) + 1));
        Assert.AreEqual(3329 - 17, Pow(17, (2 * BitRev7(1)) + 1));
        Assert.AreEqual(1, (3303 * Pow(2, 7)) % 3329);
    }

    [TestMethod]
    public void ManagedRoundTripAgreesWithItself()
    {
        ManagedMlKem768 kem = ManagedMlKem768.Instance;
        byte[] d = new byte[32];
        byte[] z = new byte[32];
        d[0] = 1;
        z[0] = 2;
        byte[] ek = new byte[ManagedMlKem768.EncapsulationKeyLength];
        byte[] dk = new byte[ManagedMlKem768.DecapsulationKeyLength];
        kem.GenerateKeyPair(ek, dk, d, z);
        byte[] message = new byte[32];
        message[0] = 3;
        byte[] ciphertext = new byte[ManagedMlKem768.CiphertextLength];
        byte[] secret = new byte[32];
        Assert.IsTrue(kem.TryEncapsulate(ek, message, ciphertext, secret));
        byte[] opened = new byte[32];
        Assert.IsTrue(kem.TryDecapsulate(dk, ciphertext, opened));
        Assert.IsTrue(opened.AsSpan().SequenceEqual(secret));
        ciphertext[0] ^= 0xFF;
        byte[] rejected = new byte[32];
        Assert.IsTrue(kem.TryDecapsulate(dk, ciphertext, rejected));
        Assert.IsFalse(rejected.AsSpan().SequenceEqual(secret));
    }

    [TestMethod]
    public void ManagedAgreesWithThePlatformInBothDirections()
    {
        if (!MLKem.IsSupported)
        {
            Assert.Inconclusive("ML-KEM is not available on this runtime.");
            return;
        }

        ManagedMlKem768 managed = ManagedMlKem768.Instance;
        byte[] ek = new byte[ManagedMlKem768.EncapsulationKeyLength];
        byte[] dk = new byte[ManagedMlKem768.DecapsulationKeyLength];
        managed.GenerateKeyPair(ek, dk);
        using MLKem platformKey = MLKem.ImportEncapsulationKey(MLKemAlgorithm.MLKem768, ek);
        byte[] ciphertext = new byte[ManagedMlKem768.CiphertextLength];
        byte[] platformSecret = new byte[32];
        platformKey.Encapsulate(ciphertext, platformSecret);
        byte[] managedSecret = new byte[32];
        Assert.IsTrue(managed.TryDecapsulate(dk, ciphertext, managedSecret));
        Assert.IsTrue(managedSecret.AsSpan().SequenceEqual(platformSecret));

        using MLKem generated = MLKem.GenerateKey(MLKemAlgorithm.MLKem768);
        generated.ExportEncapsulationKey(ek);
        generated.ExportDecapsulationKey(dk);
        byte[] message = new byte[32];
        RandomNumberGenerator.Fill(message);
        Assert.IsTrue(managed.TryEncapsulate(ek, message, ciphertext, managedSecret));
        generated.Decapsulate(ciphertext, platformSecret);
        Assert.IsTrue(platformSecret.AsSpan().SequenceEqual(managedSecret));
        ciphertext[10] ^= 0x5A;
        Assert.IsTrue(managed.TryDecapsulate(dk, ciphertext, managedSecret));
        generated.Decapsulate(ciphertext, platformSecret);
        Assert.IsTrue(platformSecret.AsSpan().SequenceEqual(managedSecret));
    }

    [TestMethod]
    public void SeededEncapsulationAllocatesNothingAfterWarmup()
    {
        ManagedMlKem768 kem = ManagedMlKem768.Instance;
        byte[] ek = new byte[ManagedMlKem768.EncapsulationKeyLength];
        byte[] dk = new byte[ManagedMlKem768.DecapsulationKeyLength];
        kem.GenerateKeyPair(ek, dk);
        byte[] message = new byte[32];
        byte[] ciphertext = new byte[ManagedMlKem768.CiphertextLength];
        byte[] secret = new byte[32];
        AllocationGate.AssertNone(() => Assert.IsTrue(kem.TryEncapsulate(ek, message, ciphertext, secret)));
    }

    [TestMethod]
    public void EncapsulationCostStaysUnderTwoMilliseconds()
    {
        if (!MLKem.IsSupported)
        {
            Assert.Inconclusive("ML-KEM is not available on this runtime.");
            return;
        }

        ManagedMlKem768 managed = ManagedMlKem768.Instance;
        byte[] ek = new byte[ManagedMlKem768.EncapsulationKeyLength];
        byte[] dk = new byte[ManagedMlKem768.DecapsulationKeyLength];
        managed.GenerateKeyPair(ek, dk);
        byte[] message = new byte[32];
        byte[] ciphertext = new byte[ManagedMlKem768.CiphertextLength];
        byte[] secret = new byte[32];
        managed.TryEncapsulate(ek, message, ciphertext, secret);
        var watch = Stopwatch.StartNew();
        const int iterations = 50;
        for (int i = 0; i < iterations; i++)
        {
            managed.TryEncapsulate(ek, message, ciphertext, secret);
        }

        watch.Stop();
        double managedUs = watch.Elapsed.TotalMicroseconds / iterations;
        using MLKem platform = MLKem.ImportEncapsulationKey(MLKemAlgorithm.MLKem768, ek);
        platform.Encapsulate(ciphertext, secret);
        watch.Restart();
        for (int i = 0; i < iterations; i++)
        {
            platform.Encapsulate(ciphertext, secret);
        }

        watch.Stop();
        double platformUs = watch.Elapsed.TotalMicroseconds / iterations;
        Assert.IsTrue(managedUs < 2000, $"managed {managedUs:F1} µs, platform {platformUs:F1} µs");
    }

    [TestMethod]
    public void MalformedKeysAreRejected()
    {
        ManagedMlKem768 kem = ManagedMlKem768.Instance;
        byte[] ek = new byte[ManagedMlKem768.EncapsulationKeyLength];
        byte[] dk = new byte[ManagedMlKem768.DecapsulationKeyLength];
        kem.GenerateKeyPair(ek, dk);
        ek[0] = 0xFF;
        ek[1] = 0xFF;
        Assert.IsFalse(kem.TryEncapsulate(ek, new byte[ManagedMlKem768.CiphertextLength], new byte[32]));
        dk[(3 * 384) + 1184] ^= 0xFF;
        Assert.IsFalse(kem.TryDecapsulate(dk, new byte[ManagedMlKem768.CiphertextLength], new byte[32]));
    }

    [TestMethod]
    public void TwoManagedPeersDeriveTheSameHybridSecret()
    {
        HybridKeyExchange group = new HybridKeyExchange(forceManaged: true);
        using IPrivateKeyShare client = group.GenerateKeyShare(new SystemEntropy());
        byte[] clientShare = new byte[group.PublicKeyLength];
        client.WritePublicKey(clientShare);
        byte[] serverShare = new byte[HybridKeyExchange.ServerShareLength];
        byte[] serverSecret = new byte[group.SharedSecretLength];
        Assert.IsTrue(group.TryEncapsulate(clientShare, new SystemEntropy(), serverShare, serverSecret, out int serverWritten, out int secretWritten));
        Assert.AreEqual(HybridKeyExchange.ServerShareLength, serverWritten);
        Assert.AreEqual(group.SharedSecretLength, secretWritten);
        byte[] clientSecret = new byte[group.SharedSecretLength];
        Assert.IsTrue(client.TryComputeSharedSecret(serverShare, clientSecret, out int clientWritten));
        Assert.AreEqual(clientSecret.Length, clientWritten);
        Assert.IsTrue(clientSecret.AsSpan().SequenceEqual(serverSecret));
    }

    [TestMethod]
    public void TamperedCiphertextReturnsTheImplicitRejectionSecret()
    {
        ManagedMlKem768 kem = ManagedMlKem768.Instance;
        byte[] d = new byte[32];
        byte[] z = new byte[32];
        d[0] = 9;
        z[0] = 8;
        byte[] ek = new byte[ManagedMlKem768.EncapsulationKeyLength];
        byte[] dk = new byte[ManagedMlKem768.DecapsulationKeyLength];
        kem.GenerateKeyPair(ek, dk, d, z);
        byte[] message = new byte[32];
        message[0] = 7;
        byte[] ciphertext = new byte[ManagedMlKem768.CiphertextLength];
        byte[] honest = new byte[32];
        Assert.IsTrue(kem.TryEncapsulate(ek, message, ciphertext, honest));
        ciphertext[100] ^= 0x5A;
        byte[] rejected = new byte[32];
        Assert.IsTrue(kem.TryDecapsulate(dk, ciphertext, rejected));
        Assert.IsFalse(rejected.AsSpan().SequenceEqual(honest));
        Span<byte> preimage = stackalloc byte[32 + ManagedMlKem768.CiphertextLength];
        z.CopyTo(preimage);
        ciphertext.CopyTo(preimage[32..]);
        Span<byte> expected = stackalloc byte[32];
        ManagedKeccak.Instance.Shake256(preimage, expected);
        Assert.IsTrue(rejected.AsSpan().SequenceEqual(expected));
    }

    private static int Pow(int value, int exponent)
    {
        int result = 1;
        while (exponent > 0)
        {
            if ((exponent & 1) == 1)
            {
                result = (int)((long)result * value % 3329);
            }

            value = (int)((long)value * value % 3329);
            exponent >>= 1;
        }

        return result;
    }

    private static int BitRev7(int value)
    {
        int reversed = 0;
        for (int bit = 0; bit < 7; bit++)
        {
            reversed = (reversed << 1) | (value & 1);
            value >>= 1;
        }

        return reversed;
    }
}
