using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Tls.Tests;

[TestClass]
public sealed class Curve25519FieldRowOrderTests
{
    private const ulong MaxLimb = (1UL << 54) - 1;

    [TestMethod]
    public void MultiplyRowOrderAccumulatorsMatchReducedReference()
    {
        Curve25519Field left = Curve25519Field.FromLimbs(
            0x3fffffffffffffUL,
            0x2aaaaaaaaaaaaaUL,
            0x15555555555555UL,
            0x3f0f0f0f0f0f0fUL,
            0x0123456789abcdUL);
        Curve25519Field right = Curve25519Field.FromLimbs(
            0x00000000000001UL,
            0x3fffffffffffffUL,
            0x3ffffffffffffeUL,
            0x2f2f2f2f2f2f2fUL,
            0x3fedcba9876543UL);

        Curve25519Field product = default;
        Curve25519Field.Mul(ref product, in left, in right);

        AssertField(product, "23f105cd3e5b0ac0b4014f9c2928315082c5199f8dc19acb0fd31a0e8b8e5c39");
    }

    [TestMethod]
    public void SquareRowOrderAccumulatorsMatchReducedReference()
    {
        Curve25519Field value = Curve25519Field.FromLimbs(
            0x3fffffffffffffUL,
            0x2aaaaaaaaaaaaaUL,
            0x15555555555555UL,
            0x3f0f0f0f0f0f0fUL,
            0x0123456789abcdUL);

        Curve25519Field square = default;
        Curve25519Field.Square(ref square, in value);

        AssertField(square, "641eed6f9d75c0549a0d81f467094592352e7c0100fe89e045ee686b53d7b221");
    }

    [TestMethod]
    public void MulSmallFullWidthAccumulatorsMatchReducedReference()
    {
        Curve25519Field value = Curve25519Field.FromLimbs(
            0x3fffffffffffffUL,
            0x2aaaaaaaaaaaaaUL,
            0x15555555555555UL,
            0x3f0f0f0f0f0f0fUL,
            0x0123456789abcdUL);

        Curve25519Field scaled = default;
        Curve25519Field.MulSmall(ref scaled, in value, 19);
        AssertField(scaled, "130000000000b05955555555156d55555555559f3c3c3c3c3ccc0c7cf36ae259");

        Curve25519Field scaledMax = default;
        Curve25519Field.MulSmall(ref scaledMax, in value, MaxLimb);
        AssertField(scaledMax, "5306be7935f1dcaaaaaaaaaa6a0d000000000082373737373787cbec0e315375");
    }

    [TestMethod]
    public void PrimeLimbEncodingReducesToZeroAndMultipliesToZero()
    {
        Curve25519Field prime = Curve25519Field.FromLimbs(
            (1UL << 51) - 19,
            (1UL << 51) - 1,
            (1UL << 51) - 1,
            (1UL << 51) - 1,
            (1UL << 51) - 1);

        Curve25519Field product = default;
        Curve25519Field.Mul(ref product, in prime, in prime);
        AssertField(product, "0000000000000000000000000000000000000000000000000000000000000000");

        Curve25519Field square = default;
        Curve25519Field.Square(ref square, in prime);
        AssertField(square, "0000000000000000000000000000000000000000000000000000000000000000");
    }

    private static void AssertField(Curve25519Field value, string expectedHex)
    {
        Span<byte> bytes = stackalloc byte[32];
        value.ToBytes(bytes);
        Assert.AreEqual(expectedHex, Convert.ToHexString(bytes).ToLowerInvariant());
    }
}
