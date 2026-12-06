using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Tls.Tests;

[TestClass]
public sealed class X25519DifferentialTests
{
    [TestMethod]
    public void ScalarMultMatchesBouncyCastleOnThirtyTwoPairs()
    {
        AssertMatches(32);
    }

    [TestMethod]
    [TestCategory("Slow")]
    public void ScalarMultMatchesBouncyCastleOnTenThousandPairs()
    {
        AssertMatches(10_000);
    }

    [TestMethod]
    public void ScalarMultMatchesBigIntegerOnExtremeAndRandomPairs()
    {
        AssertBigInteger(new byte[32], new byte[32]);
        byte[] ones = new byte[32];
        Array.Fill(ones, (byte)0xFF);
        AssertBigInteger(ones, ones);
        byte[] scalar = new byte[32];
        byte[] point = new byte[32];
        var random = new Random(7748);
        for (int i = 0; i < 64; i++)
        {
            random.NextBytes(scalar);
            random.NextBytes(point);
            AssertBigInteger(scalar, point);
        }
    }

    [TestMethod]
    public void FixedBasePublicKeyMatchesTheLadderOnEdgeScalars()
    {
        var edges = new List<byte[]>
        {
            new byte[32],
            Enumerable.Repeat((byte)0xFF, 32).ToArray(),
            Enumerable.Repeat((byte)0x88, 32).ToArray(),
            Enumerable.Repeat((byte)0x77, 32).ToArray(),
            Enumerable.Repeat((byte)0x08, 32).ToArray(),
            Enumerable.Repeat((byte)0xF8, 32).ToArray(),
            Enumerable.Repeat((byte)0x80, 32).ToArray(),
            Enumerable.Repeat((byte)0x0F, 32).ToArray(),
            Enumerable.Repeat((byte)0xF0, 32).ToArray(),
        };
        for (int i = 0; i < 32; i++)
        {
            var single = new byte[32];
            single[i] = 0x01;
            edges.Add(single);
            var high = new byte[32];
            high[i] = 0x80;
            edges.Add(high);
            var filled = new byte[32];
            Array.Fill(filled, (byte)0xFF, 0, i + 1);
            edges.Add(filled);
        }

        foreach (byte[] scalar in edges)
        {
            AssertFixedBase(scalar);
        }
    }

    [TestMethod]
    public void FixedBasePublicKeyMatchesTheLadderOnRandomScalars()
    {
        byte[] scalar = new byte[32];
        var random = new Random(255_19);
        for (int i = 0; i < 2000; i++)
        {
            random.NextBytes(scalar);
            AssertFixedBase(scalar);
        }
    }

    [TestMethod]
    public void FixedBasePublicKeyMatchesBigIntegerOnRandomScalars()
    {
        byte[] scalar = new byte[32];
        byte[] basePoint = new byte[32];
        basePoint[0] = 9;
        var random = new Random(7748);
        for (int i = 0; i < 16; i++)
        {
            random.NextBytes(scalar);
            byte[] ours = new byte[32];
            X25519.PublicKey(scalar, ours);
            Assert.IsTrue(ours.AsSpan().SequenceEqual(ReferenceLadder(scalar, basePoint)), $"scalar {i}");
        }
    }

    [TestMethod]
    public void FixedBasePublicKeyMatchesBouncyCastle()
    {
        byte[] scalar = new byte[32];
        byte[] ours = new byte[32];
        byte[] theirs = new byte[32];
        for (int i = 0; i < 256; i++)
        {
            RandomNumberGenerator.Fill(scalar);
            X25519.PublicKey(scalar, ours);
            Org.BouncyCastle.Math.EC.Rfc7748.X25519.GeneratePublicKey(scalar, 0, theirs, 0);
            Assert.IsTrue(ours.AsSpan().SequenceEqual(theirs), $"scalar {i}");
        }
    }

    [TestMethod]
    public void MaxBoundLimbsMatchBigInteger()
    {
        const ulong max = (1UL << 54) - 1;
        ulong r0 = max;
        ulong r1 = max - 19;
        ulong r2 = max / 3;
        ulong r3 = 1;
        ulong r4 = max;
        Curve25519Field left = Curve25519Field.FromLimbs(max, max, max, max, max);
        Curve25519Field right = Curve25519Field.FromLimbs(r0, r1, r2, r3, r4);
        BigInteger leftValue = Limbs(max, max, max, max, max);
        BigInteger rightValue = Limbs(r0, r1, r2, r3, r4);
        Curve25519Field product = default;
        Curve25519Field.Mul(ref product, in left, in right);
        AssertField(product, leftValue * rightValue);
        Curve25519Field square = default;
        Curve25519Field.Square(ref square, in left);
        AssertField(square, leftValue * leftValue);
    }

    [TestMethod]
    public void RandomLimbsAtEveryBoundMatchBigInteger()
    {
        var random = new Random(51_19);
        int[] widths = [51, 52, 53, 54];
        foreach (int width in widths)
        {
            ulong mask = (1UL << width) - 1;
            for (int i = 0; i < 4000; i++)
            {
                ulong[] a = new ulong[5];
                ulong[] b = new ulong[5];
                for (int limb = 0; limb < 5; limb++)
                {
                    a[limb] = (ulong)random.NextInt64() & mask;
                    b[limb] = (ulong)random.NextInt64() & mask;
                }

                Curve25519Field left = Curve25519Field.FromLimbs(a[0], a[1], a[2], a[3], a[4]);
                Curve25519Field right = Curve25519Field.FromLimbs(b[0], b[1], b[2], b[3], b[4]);
                BigInteger leftValue = Limbs(a[0], a[1], a[2], a[3], a[4]);
                BigInteger rightValue = Limbs(b[0], b[1], b[2], b[3], b[4]);
                Curve25519Field product = default;
                Curve25519Field.Mul(ref product, in left, in right);
                AssertField(product, leftValue * rightValue);
                Curve25519Field square = default;
                Curve25519Field.Square(ref square, in left);
                AssertField(square, leftValue * leftValue);

                // The output feeds the next multiply, as it does in the ladder.
                Curve25519Field chained = default;
                Curve25519Field.Mul(ref chained, in product, in square);
                AssertField(chained, leftValue * rightValue * (leftValue * leftValue));
            }
        }
    }

    [TestMethod]
    [TestCategory("Slow")]
    [Timeout(900000)]
    public void ScalarMultMatchesBigIntegerOnOneHundredThousandPairs()
    {
        byte[] scalar = new byte[32];
        byte[] point = new byte[32];
        for (int i = 0; i < 100_000; i++)
        {
            RandomNumberGenerator.Fill(scalar);
            RandomNumberGenerator.Fill(point);
            AssertBigInteger(scalar, point);
        }
    }

    private static void AssertMatches(int pairs)
    {
        byte[] scalar = new byte[32];
        byte[] point = new byte[32];
        byte[] ours = new byte[32];
        byte[] theirs = new byte[32];
        for (int i = 0; i < pairs; i++)
        {
            RandomNumberGenerator.Fill(scalar);
            RandomNumberGenerator.Fill(point);
            point[31] &= 127;
            X25519.ScalarMult(scalar, point, ours);
            Org.BouncyCastle.Math.EC.Rfc7748.X25519.ScalarMult(scalar, 0, point, 0, theirs, 0);
            Assert.IsTrue(ours.AsSpan().SequenceEqual(theirs), $"pair {i}");
        }
    }

    private static void AssertFixedBase(byte[] scalar)
    {
        byte[] basePoint = new byte[32];
        basePoint[0] = 9;
        byte[] ladder = new byte[32];
        X25519.ScalarMult(scalar, basePoint, ladder);
        byte[] fixedBase = new byte[32];
        X25519.PublicKey(scalar, fixedBase);
        Assert.IsTrue(ladder.AsSpan().SequenceEqual(fixedBase), Convert.ToHexString(scalar));
    }

    private static void AssertBigInteger(byte[] scalar, byte[] point)
    {
        byte[] ours = new byte[32];
        X25519.ScalarMult(scalar, point, ours);
        byte[] theirs = ReferenceLadder(scalar, point);
        Assert.IsTrue(ours.AsSpan().SequenceEqual(theirs));
    }

    private static void AssertField(Curve25519Field value, BigInteger expected)
    {
        Span<byte> bytes = stackalloc byte[32];
        value.ToBytes(bytes);
        Assert.IsTrue(bytes.SequenceEqual(Encode(expected)));
    }

    private static BigInteger Limbs(ulong z0, ulong z1, ulong z2, ulong z3, ulong z4)
    {
        return new BigInteger(z0)
            + (new BigInteger(z1) << 51)
            + (new BigInteger(z2) << 102)
            + (new BigInteger(z3) << 153)
            + (new BigInteger(z4) << 204);
    }

    private static byte[] ReferenceLadder(ReadOnlySpan<byte> scalar, ReadOnlySpan<byte> uCoordinate)
    {
        Span<byte> clamped = stackalloc byte[32];
        scalar.CopyTo(clamped);
        clamped[0] &= 248;
        clamped[31] &= 127;
        clamped[31] |= 64;
        Span<byte> uBytes = stackalloc byte[32];
        uCoordinate.CopyTo(uBytes);
        uBytes[31] &= 127;
        BigInteger prime = (BigInteger.One << 255) - 19;
        BigInteger x1 = Decode(uBytes);
        BigInteger x2 = BigInteger.One;
        BigInteger z2 = BigInteger.Zero;
        BigInteger x3 = x1;
        BigInteger z3 = BigInteger.One;
        int swap = 0;
        for (int bit = 254; bit >= 0; bit--)
        {
            int current = (clamped[bit >> 3] >> (bit & 7)) & 1;
            swap ^= current;
            if (swap != 0)
            {
                (x2, x3) = (x3, x2);
                (z2, z3) = (z3, z2);
            }

            swap = current;
            BigInteger a = Mod(x2 + z2, prime);
            BigInteger aa = Mod(a * a, prime);
            BigInteger b = Mod(x2 - z2, prime);
            BigInteger bb = Mod(b * b, prime);
            BigInteger e = Mod(aa - bb, prime);
            BigInteger c = Mod(x3 + z3, prime);
            BigInteger d = Mod(x3 - z3, prime);
            BigInteger da = Mod(d * a, prime);
            BigInteger cb = Mod(c * b, prime);
            BigInteger x3n = Mod((da + cb) * (da + cb), prime);
            BigInteger z3n = Mod(x1 * Mod((da - cb) * (da - cb), prime), prime);
            BigInteger x2n = Mod(aa * bb, prime);
            BigInteger z2n = Mod(e * Mod(aa + (121665 * e), prime), prime);
            x2 = x2n;
            z2 = z2n;
            x3 = x3n;
            z3 = z3n;
        }

        BigInteger result = Mod(x2 * BigInteger.ModPow(z2, prime - 2, prime), prime);
        return Encode(result);
    }

    private static BigInteger Decode(ReadOnlySpan<byte> bytes)
    {
        Span<byte> little = stackalloc byte[33];
        bytes.CopyTo(little);
        return new BigInteger(little, isUnsigned: true, isBigEndian: false);
    }

    private static byte[] Encode(BigInteger value)
    {
        BigInteger prime = (BigInteger.One << 255) - 19;
        value = Mod(value, prime);
        byte[] raw = value.ToByteArray(isUnsigned: true, isBigEndian: false);
        var encoded = new byte[32];
        raw.AsSpan(0, Math.Min(32, raw.Length)).CopyTo(encoded);
        return encoded;
    }

    private static BigInteger Mod(BigInteger value, BigInteger prime)
    {
        value %= prime;
        return value.Sign < 0 ? value + prime : value;
    }
}
