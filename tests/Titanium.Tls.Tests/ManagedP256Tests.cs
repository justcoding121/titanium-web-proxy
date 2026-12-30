using System;
using System.Security.Cryptography;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Tls.Tests.Support;

namespace Titanium.Tls.Tests;

[TestClass]
public sealed class ManagedP256Tests
{
    private const string AliceScalar = "C88F01F510D9AC3F70A292DAA2316DE544E9AAB8AFE84049C62A9C57862D1433";
    private const string AlicePublic = "04DAD0B65394221CF9B051E1FECA5787D098DFE637FC90B9EF945D0C37725811805271A0461CDB8252D61F1C456FA3E59AB1F45B33ACCF5F58389E0577B8990BB3";
    private const string BobScalar = "C6EF9C5D78AE012A011164ACB397CE2088685D8F06BF9BE0B283AB46476BEE53";
    private const string BobPublic = "04D12DFB5289C8D4F81208B70270398C342296970A0BCCB74C736FC7554494BF6356FBF3CA366CC23E8157854C13C58D6AAC23F046ADA30F8353E74F33039872AB";
    private const string SharedSecret = "D6840F6B42F6EDAFD13116E0E12565202FEF8E9ECE7DCE03812464D04B9442DE";

    [TestMethod]
    public void Rfc5903Section8_1PublicKeysMatch()
    {
        byte[] one = new byte[32];
        one[31] = 1;
        byte[] g = new byte[65];
        ManagedP256.PublicKey(one, g);
        Console.WriteLine("G:      " + Convert.ToHexString(g));
        Console.WriteLine("Gx exp: 6B17D1F2E12C4247F8BCE6E563A440F277037D812DEB33A0F4A13945D898C296");
        Console.WriteLine("Gy exp: 4FE342E2FE1A7F9B8EE7EB4A7C0F9E162BCE33576B315ECECBB6406837BF51F5");

        byte[] alicePublic = new byte[65];
        ManagedP256.PublicKey(Hex(AliceScalar), alicePublic);
        Console.WriteLine("Alice public: " + Convert.ToHexString(alicePublic));
        Console.WriteLine("Expected:     " + AlicePublic);
        Assert.IsTrue(alicePublic.AsSpan().SequenceEqual(Hex(AlicePublic)));

        byte[] bobPublic = new byte[65];
        ManagedP256.PublicKey(Hex(BobScalar), bobPublic);
        Console.WriteLine("Bob public:   " + Convert.ToHexString(bobPublic));
        Console.WriteLine("Expected:     " + BobPublic);
        Assert.IsTrue(bobPublic.AsSpan().SequenceEqual(Hex(BobPublic)));
    }

    [TestMethod]
    public void Rfc5903Section8_1SharedSecretMatches()
    {
        byte[] secret = new byte[32];
        Assert.IsTrue(ManagedP256.TryAgree(Hex(AliceScalar), Hex(BobPublic), secret));
        Assert.IsTrue(secret.AsSpan().SequenceEqual(Hex(SharedSecret)));

        Assert.IsTrue(ManagedP256.TryAgree(Hex(BobScalar), Hex(AlicePublic), secret));
        Assert.IsTrue(secret.AsSpan().SequenceEqual(Hex(SharedSecret)));
    }

    [TestMethod]
    public void ScalarOneAndTwoAndNMinusOneProduceValidPoints()
    {
        byte[] one = new byte[32];
        one[31] = 1;
        byte[] publicKey = new byte[65];
        ManagedP256.PublicKey(one, publicKey);
        Assert.AreEqual(0x04, publicKey[0]);

        byte[] two = new byte[32];
        two[31] = 2;
        ManagedP256.PublicKey(two, publicKey);
        Assert.AreEqual(0x04, publicKey[0]);

        // n - 1
        byte[] nMinusOne = Hex("FFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632550");
        ManagedP256.PublicKey(nMinusOne, publicKey);
        Assert.AreEqual(0x04, publicKey[0]);
    }

    [TestMethod]
    public void DifferentialAgreementMatchesDotNetOnFiftyRounds()
    {
        for (int i = 0; i < 50; i++)
        {
            AssertManagedAgainstDotNet();
        }
    }

    [TestMethod]
    public void ManagedToManagedAgreementMatches()
    {
        byte[] aliceScalar = new byte[32];
        byte[] bobScalar = new byte[32];
        RandomNumberGenerator.Fill(aliceScalar);
        RandomNumberGenerator.Fill(bobScalar);
        aliceScalar[0] &= 0x7F;
        bobScalar[0] &= 0x7F;

        byte[] alicePublic = new byte[65];
        byte[] bobPublic = new byte[65];
        ManagedP256.PublicKey(aliceScalar, alicePublic);
        ManagedP256.PublicKey(bobScalar, bobPublic);

        byte[] aliceSecret = new byte[32];
        byte[] bobSecret = new byte[32];
        Assert.IsTrue(ManagedP256.TryAgree(aliceScalar, bobPublic, aliceSecret));
        Assert.IsTrue(ManagedP256.TryAgree(bobScalar, alicePublic, bobSecret));
        Assert.IsTrue(aliceSecret.AsSpan().SequenceEqual(bobSecret));
    }

    [TestMethod]
    public void InvalidPointsAreRejected()
    {
        byte[] scalar = new byte[32];
        scalar[31] = 1;
        byte[] secret = new byte[32];

        // Point at infinity / (0, 0).
        byte[] zero = new byte[65];
        zero[0] = 0x04;
        Assert.IsFalse(ManagedP256.TryAgree(scalar, zero, secret));

        // Wrong prefix.
        byte[] wrongPrefix = Hex(AlicePublic);
        wrongPrefix[0] = 0x02;
        Assert.IsFalse(ManagedP256.TryAgree(scalar, wrongPrefix, secret));
        wrongPrefix[0] = 0x03;
        Assert.IsFalse(ManagedP256.TryAgree(scalar, wrongPrefix, secret));
        wrongPrefix[0] = 0x00;
        Assert.IsFalse(ManagedP256.TryAgree(scalar, wrongPrefix, secret));

        // Wrong length.
        Assert.IsFalse(ManagedP256.TryAgree(scalar, new byte[64], secret));
        Assert.IsFalse(ManagedP256.TryAgree(scalar, new byte[66], secret));

        // x = p, y = p.
        byte[] p = Hex("FFFFFFFF00000001000000000000000000000000FFFFFFFFFFFFFFFFFFFFFFFF");
        byte[] xIsP = new byte[65];
        xIsP[0] = 0x04;
        p.CopyTo(xIsP, 1);
        Hex(AlicePublic).AsSpan(33, 32).CopyTo(xIsP.AsSpan(33));
        Assert.IsFalse(ManagedP256.TryAgree(scalar, xIsP, secret));

        byte[] yIsP = new byte[65];
        yIsP[0] = 0x04;
        Hex(AlicePublic).AsSpan(1, 32).CopyTo(yIsP.AsSpan(1));
        p.CopyTo(yIsP, 33);
        Assert.IsFalse(ManagedP256.TryAgree(scalar, yIsP, secret));

        // Off-curve point (x, y + 1).
        byte[] offCurve = Hex(AlicePublic);
        offCurve[64]++;
        Assert.IsFalse(ManagedP256.TryAgree(scalar, offCurve, secret));
    }

    [TestMethod]
    public void InvalidScalarsAreRejected()
    {
        byte[] zero = new byte[32];
        Assert.IsFalse(ManagedP256.IsValidScalar(zero));

        byte[] n = Hex("FFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551");
        Assert.IsFalse(ManagedP256.IsValidScalar(n));

        byte[] nMinusOne = Hex("FFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632550");
        Assert.IsTrue(ManagedP256.IsValidScalar(nMinusOne));

        byte[] one = new byte[32];
        one[31] = 1;
        Assert.IsTrue(ManagedP256.IsValidScalar(one));
    }

    [TestMethod]
    public void ManagedPrivateShareRoundTripsMatchesVectorsAndDisposes()
    {
        NistKeyExchange.ManagedP256PrivateShare alice = new(new FixedEntropy(Hex(AliceScalar)));
        NistKeyExchange.ManagedP256PrivateShare bob = new(new FixedEntropy(Hex(BobScalar)));

        byte[] alicePublic = new byte[ManagedP256.PublicKeySize];
        byte[] bobPublic = new byte[ManagedP256.PublicKeySize];
        alice.WritePublicKey(alicePublic);
        bob.WritePublicKey(bobPublic);
        Assert.IsTrue(alicePublic.AsSpan().SequenceEqual(Hex(AlicePublic)));
        Assert.IsTrue(bobPublic.AsSpan().SequenceEqual(Hex(BobPublic)));

        byte[] aliceSecret = new byte[ManagedP256.FieldSize];
        byte[] bobSecret = new byte[ManagedP256.FieldSize];
        Assert.IsTrue(alice.TryComputeSharedSecret(bobPublic, aliceSecret, out int aliceWritten));
        Assert.IsTrue(bob.TryComputeSharedSecret(alicePublic, bobSecret, out int bobWritten));
        Assert.AreEqual(ManagedP256.FieldSize, aliceWritten);
        Assert.AreEqual(ManagedP256.FieldSize, bobWritten);
        Assert.IsTrue(aliceSecret.AsSpan().SequenceEqual(Hex(SharedSecret)));
        Assert.IsTrue(bobSecret.AsSpan().SequenceEqual(Hex(SharedSecret)));

        alice.Dispose();
        alice.Dispose();
        Assert.ThrowsExactly<ObjectDisposedException>(() => alice.WritePublicKey(alicePublic));
        Assert.ThrowsExactly<ObjectDisposedException>(() => alice.TryComputeSharedSecret(bobPublic, aliceSecret, out _));
        bob.Dispose();
    }

    [TestMethod]
    public void ManagedPrivateShareRetriesRejectedScalarCandidate()
    {
        byte[] script = new byte[64];
        Hex(AliceScalar).CopyTo(script, 32);
        NistKeyExchange.ManagedP256PrivateShare share = new(new FixedEntropy(script));
        using (share)
        {
            byte[] publicKey = new byte[ManagedP256.PublicKeySize];
            share.WritePublicKey(publicKey);
            Assert.IsTrue(publicKey.AsSpan().SequenceEqual(Hex(AlicePublic)));
        }
    }

    [TestMethod]
    public void ManagedPrivateShareRejectsInvalidLengthsAndPoints()
    {
        byte[] scalar = Hex(AliceScalar);
        byte[] publicPoint = Hex(AlicePublic);
        Assert.ThrowsExactly<ArgumentException>(() => new NistKeyExchange.ManagedP256PrivateShare(new byte[31], publicPoint));
        Assert.ThrowsExactly<ArgumentException>(() => new NistKeyExchange.ManagedP256PrivateShare(new byte[33], publicPoint));
        Assert.ThrowsExactly<ArgumentException>(() => new NistKeyExchange.ManagedP256PrivateShare(scalar, new byte[64]));
        Assert.ThrowsExactly<ArgumentException>(() => new NistKeyExchange.ManagedP256PrivateShare(scalar, new byte[66]));

        using NistKeyExchange.ManagedP256PrivateShare share = new(scalar, publicPoint);
        byte[] secret = new byte[ManagedP256.FieldSize];
        Assert.IsFalse(share.TryComputeSharedSecret(new byte[64], secret, out int wrongLengthWritten));
        Assert.AreEqual(0, wrongLengthWritten);
        Assert.IsFalse(share.TryComputeSharedSecret(new byte[66], secret, out _));
        Assert.IsFalse(share.TryComputeSharedSecret(publicPoint, new byte[ManagedP256.FieldSize - 1], out _));

        byte[] wrongPrefix = Hex(AlicePublic);
        wrongPrefix[0] = 0x02;
        Assert.IsFalse(share.TryComputeSharedSecret(wrongPrefix, secret, out _));

        byte[] offCurve = Hex(AlicePublic);
        offCurve[64]++;
        Assert.IsFalse(share.TryComputeSharedSecret(offCurve, secret, out _));

        byte[] zero = new byte[ManagedP256.PublicKeySize];
        zero[0] = 0x04;
        Assert.IsFalse(share.TryComputeSharedSecret(zero, secret, out _));

        Assert.ThrowsExactly<ArgumentException>(() => share.WritePublicKey(new byte[ManagedP256.PublicKeySize - 1]));
    }

    [TestMethod]
    public void TryEncapsulateManagedFastPathRoundTripsAndRejectsInvalidInput()
    {
        byte[] clientShare = Hex(BobPublic);
        byte[] serverShare = new byte[ManagedP256.PublicKeySize];
        byte[] secret = new byte[ManagedP256.FieldSize];
        Assert.IsTrue(NistKeyExchange.TryEncapsulateManaged(
            clientShare,
            new FixedEntropy(Hex(AliceScalar)),
            serverShare,
            secret,
            out int serverWritten,
            out int secretWritten));
        Assert.AreEqual(ManagedP256.PublicKeySize, serverWritten);
        Assert.AreEqual(ManagedP256.FieldSize, secretWritten);
        Assert.IsTrue(serverShare.AsSpan().SequenceEqual(Hex(AlicePublic)));
        Assert.IsTrue(secret.AsSpan().SequenceEqual(Hex(SharedSecret)));

        Assert.IsFalse(NistKeyExchange.TryEncapsulateManaged(new byte[64], new FixedEntropy(Hex(AliceScalar)), serverShare, secret, out _, out _));
        Assert.IsFalse(NistKeyExchange.TryEncapsulateManaged(clientShare, new FixedEntropy(Hex(AliceScalar)), new byte[64], secret, out _, out _));
        Assert.IsFalse(NistKeyExchange.TryEncapsulateManaged(clientShare, new FixedEntropy(Hex(AliceScalar)), serverShare, new byte[31], out _, out _));

        byte[] offCurve = Hex(BobPublic);
        offCurve[64]++;
        Array.Fill(secret, (byte)0xAA);
        Array.Fill(serverShare, (byte)0xBB);
        Assert.IsFalse(NistKeyExchange.TryEncapsulateManaged(
            offCurve,
            new FixedEntropy(Hex(AliceScalar)),
            serverShare,
            secret,
            out serverWritten,
            out secretWritten));
        Assert.AreEqual(0, serverWritten);
        Assert.AreEqual(0, secretWritten);
        Assert.IsTrue(secret.AsSpan().SequenceEqual(new byte[ManagedP256.FieldSize]));
        Assert.IsTrue(serverShare.AsSpan().SequenceEqual(new byte[ManagedP256.PublicKeySize]));
    }

    [TestMethod]
    public void TryEncapsulateRoundTripsForEachNistCurveAndRejectsInvalidInput()
    {
        AssertTryEncapsulateRoundTrip(new NistKeyExchange(NamedGroup.Secp256r1, ECCurveNamed.P256), 32);
        AssertTryEncapsulateRoundTrip(new NistKeyExchange(NamedGroup.Secp384r1, ECCurveNamed.P384), 48);

        NistKeyExchange p256 = new(NamedGroup.Secp256r1, ECCurveNamed.P256);
        Assert.Throws<ArgumentNullException>(() => p256.TryEncapsulate(new byte[65], null!, new byte[65], new byte[32], out _, out _));
        Assert.IsFalse(p256.TryEncapsulate(new byte[64], new SystemEntropy(), new byte[65], new byte[32], out _, out _));
        Assert.IsFalse(p256.TryEncapsulate(new byte[65], new SystemEntropy(), new byte[64], new byte[32], out _, out _));
        Assert.IsFalse(p256.TryEncapsulate(new byte[65], new SystemEntropy(), new byte[65], new byte[31], out _, out _));

        byte[] offCurve = new byte[65];
        offCurve[0] = 0x04;
        offCurve[1] = 1;
        Assert.IsFalse(p256.TryEncapsulate(offCurve, new SystemEntropy(), new byte[65], new byte[32], out _, out _));
    }

    [TestMethod]
    public void GenerateKeyShareAndImportRejectInvalidArguments()
    {
        NistKeyExchange p256 = new(NamedGroup.Secp256r1, ECCurveNamed.P256);
        Assert.Throws<ArgumentNullException>(() => p256.GenerateKeyShare(null!));
        Assert.Throws<ArgumentException>(() => p256.Import(new byte[16], new byte[10]));
        Assert.Throws<ArgumentException>(() => p256.Import(new byte[32], new byte[64]));

        using IPrivateKeyShare share = p256.Import(Hex(AliceScalar), Hex(AlicePublic));
        byte[] publicKey = new byte[p256.PublicKeyLength];
        share.WritePublicKey(publicKey);
        Assert.IsTrue(publicKey.AsSpan().SequenceEqual(Hex(AlicePublic)));
    }

    private static void AssertTryEncapsulateRoundTrip(NistKeyExchange group, int fieldSize)
    {
        using IPrivateKeyShare client = group.GenerateKeyShare(new SystemEntropy());
        byte[] clientShare = new byte[group.PublicKeyLength];
        client.WritePublicKey(clientShare);

        byte[] serverShare = new byte[group.PublicKeyLength];
        byte[] serverSecret = new byte[group.SharedSecretLength];
        Assert.IsTrue(group.TryEncapsulate(clientShare, new SystemEntropy(), serverShare, serverSecret, out int serverWritten, out int secretWritten));
        Assert.AreEqual(group.PublicKeyLength, serverWritten);
        Assert.AreEqual(group.SharedSecretLength, secretWritten);

        byte[] clientSecret = new byte[group.SharedSecretLength];
        Assert.IsTrue(client.TryComputeSharedSecret(serverShare, clientSecret, out int clientWritten));
        Assert.AreEqual(fieldSize, clientWritten);
        Assert.IsTrue(clientSecret.AsSpan().SequenceEqual(serverSecret));
    }

    private static void AssertManagedAgainstDotNet()
    {
        byte[] aliceScalar = new byte[32];
        byte[] bobScalar = new byte[32];
        RandomNumberGenerator.Fill(aliceScalar);
        RandomNumberGenerator.Fill(bobScalar);
        aliceScalar[0] &= 0x7F;
        bobScalar[0] &= 0x7F;

        byte[] alicePublic = new byte[65];
        ManagedP256.PublicKey(aliceScalar, alicePublic);

        using ECDiffieHellman bob = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        ECParameters bobParameters = new()
        {
            Curve = ECCurve.NamedCurves.nistP256,
            D = bobScalar,
        };
        bob.ImportParameters(bobParameters);
        byte[] bobPublic = bob.PublicKey.ExportSubjectPublicKeyInfo();

        // Managed Alice agrees with .NET Bob.
        byte[] managedSecret = new byte[32];
        Assert.IsTrue(ManagedP256.TryAgree(aliceScalar, Uncompressed(bobPublic), managedSecret));

        // .NET Bob agrees with Managed Alice.
        using ECDiffieHellman alicePeer = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint
            {
                X = alicePublic.AsSpan(1, 32).ToArray(),
                Y = alicePublic.AsSpan(33, 32).ToArray(),
            },
        });
        byte[] dotNetSecret = bob.DeriveRawSecretAgreement(alicePeer.PublicKey);

        Assert.IsTrue(managedSecret.AsSpan().SequenceEqual(dotNetSecret));
    }

    private static byte[] Uncompressed(byte[] subjectPublicKeyInfo)
    {
        // The last 65 bytes of the SPKI are the uncompressed point.
        return subjectPublicKeyInfo.AsSpan(subjectPublicKeyInfo.Length - 65).ToArray();
    }

    private static byte[] Hex(string text)
    {
        return Convert.FromHexString(text);
    }
}
