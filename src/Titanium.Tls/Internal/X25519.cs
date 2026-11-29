using System;
using System.Security.Cryptography;

namespace Titanium.Tls;

/// <summary>
/// RFC 7748 X25519. Field elements are five 51-bit limbs. The ladder does not branch on the scalar.
/// </summary>
internal static class X25519
{
    private const ulong A24 = 121665;
    private static ReadOnlySpan<byte> BasePoint => [9, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];

    internal static void PublicKey(ReadOnlySpan<byte> scalar, Span<byte> publicKey)
    {
        ScalarMult(scalar, BasePoint, publicKey);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    internal static void ScalarMult(ReadOnlySpan<byte> scalar, ReadOnlySpan<byte> uCoordinate, Span<byte> result)
    {
        if (scalar.Length != 32 || uCoordinate.Length != 32 || result.Length < 32)
        {
            throw new ArgumentException("X25519 inputs and the output are 32 bytes.");
        }

        Span<byte> clamped = stackalloc byte[32];
        scalar.CopyTo(clamped);
        clamped[0] &= 248;
        clamped[31] &= 127;
        clamped[31] |= 64;

        Span<byte> uBytes = stackalloc byte[32];
        uCoordinate.CopyTo(uBytes);
        uBytes[31] &= 127;

        Curve25519Field x1 = Curve25519Field.FromBytes(uBytes);
        Curve25519Field x2 = Curve25519Field.One;
        Curve25519Field z2 = default;
        Curve25519Field x3 = x1;
        Curve25519Field z3 = Curve25519Field.One;
        uint swap = 0;
        Curve25519Field a = default;
        Curve25519Field aa = default;
        Curve25519Field b = default;
        Curve25519Field bb = default;
        Curve25519Field e = default;
        Curve25519Field c = default;
        Curve25519Field d = default;
        Curve25519Field da = default;
        Curve25519Field cb = default;
        Curve25519Field sum = default;
        Curve25519Field difference = default;
        Curve25519Field scaled = default;
        Curve25519Field combined = default;
        for (int bit = 254; bit >= 0; bit--)
        {
            uint current = (uint)((clamped[bit >> 3] >> (bit & 7)) & 1);
            swap ^= current;
            Curve25519Field.ConditionalSwap(ref x2, ref x3, swap);
            Curve25519Field.ConditionalSwap(ref z2, ref z3, swap);
            swap = current;

            Curve25519Field.Add(ref a, in x2, in z2);
            Curve25519Field.Square(ref aa, in a);
            Curve25519Field.Sub(ref b, in x2, in z2);
            Curve25519Field.Square(ref bb, in b);
            Curve25519Field.Sub(ref e, in aa, in bb);
            Curve25519Field.Add(ref c, in x3, in z3);
            Curve25519Field.Sub(ref d, in x3, in z3);
            Curve25519Field.Mul(ref da, in d, in a);
            Curve25519Field.Mul(ref cb, in c, in b);
            Curve25519Field.Add(ref sum, in da, in cb);
            Curve25519Field.Sub(ref difference, in da, in cb);
            Curve25519Field.Square(ref x3, in sum);
            Curve25519Field.Square(ref difference, in difference);
            Curve25519Field.Mul(ref z3, in x1, in difference);
            Curve25519Field.Mul(ref x2, in aa, in bb);
            Curve25519Field.MulSmall(ref scaled, in e, A24);
            Curve25519Field.Add(ref combined, in aa, in scaled);
            Curve25519Field.Mul(ref z2, in e, in combined);
        }

        Curve25519Field.ConditionalSwap(ref x2, ref x3, swap);
        Curve25519Field.ConditionalSwap(ref z2, ref z3, swap);
        Curve25519Field output = x2 * z2.Invert();
        output.ToBytes(result);
        CryptographicOperations.ZeroMemory(clamped);
    }

    internal static bool TryAgree(ReadOnlySpan<byte> scalar, ReadOnlySpan<byte> peerPublic, Span<byte> shared)
    {
        ScalarMult(scalar, peerPublic, shared);
        byte accumulated = 0;
        for (int i = 0; i < 32; i++)
        {
            accumulated |= shared[i];
        }

        if (ConstantTimeEqualsZero(accumulated) != 0)
        {
            CryptographicOperations.ZeroMemory(shared[..32]);
            return false;
        }

        return true;
    }

    private static uint ConstantTimeEqualsZero(byte value)
    {
        uint widened = value;
        return (~(widened | (0u - widened))) >> 31;
    }
}

