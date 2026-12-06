using System;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Titanium.Tls;

/// <summary>
/// The X25519 public key for a secret scalar: the Montgomery coordinate of [scalar]B, found as a fixed-base
/// multiplication on the birationally equivalent twisted Edwards curve. The scalar is split into 64 signed
/// radix-16 digits. Thirty-two tables of the multiples 1 to 8 of 256^i times the base point are built on first
/// use, so a key costs 64 mixed additions, four doublings and one inversion instead of a 255-step ladder.
/// Every digit scans all eight table entries under a mask, negation is a masked swap, and no branch or index
/// depends on the scalar.
/// </summary>
internal static class X25519FixedBase
{
    private const int Positions = 32;
    private const int Multiples = 8;

    private static readonly Niels[] Table = BuildTable();

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void PublicKey(ReadOnlySpan<byte> scalar, Span<byte> publicKey)
    {
        if (scalar.Length != 32 || publicKey.Length < 32)
        {
            throw new ArgumentException("X25519 inputs and the output are 32 bytes.");
        }

        Span<byte> clamped = stackalloc byte[32];
        Span<int> digits = stackalloc int[64];
        try
        {
            scalar.CopyTo(clamped);
            clamped[0] &= 248;
            clamped[31] &= 127;
            clamped[31] |= 64;
            Recode(clamped, digits);

            Point h = Point.Identity;
            Niels selected = default;
            for (int i = 1; i < 64; i += 2)
            {
                Select(ref selected, i >> 1, digits[i]);
                MixedAdd(ref h, in selected);
            }

            for (int i = 0; i < 4; i++)
            {
                Double(ref h);
            }

            for (int i = 0; i < 64; i += 2)
            {
                Select(ref selected, i >> 1, digits[i]);
                MixedAdd(ref h, in selected);
            }

            Curve25519Field numerator = h.Z + h.Y;
            Curve25519Field denominator = h.Z - h.Y;
            Curve25519Field u = numerator * denominator.Invert();
            u.ToBytes(publicKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clamped);
            CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(digits));
        }
    }

    /// <summary>Signed radix-16 digits in [-8, 8]. The clamped scalar is below 2^255, so the last carry never leaves the top digit.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Recode(ReadOnlySpan<byte> scalar, Span<int> digits)
    {
        for (int i = 0; i < 32; i++)
        {
            digits[2 * i] = scalar[i] & 15;
            digits[(2 * i) + 1] = (scalar[i] >> 4) & 15;
        }

        int carry = 0;
        for (int i = 0; i < 63; i++)
        {
            digits[i] += carry;
            carry = (digits[i] + 8) >> 4;
            digits[i] -= carry << 4;
        }

        digits[63] += carry;
    }

    /// <summary>Loads the table entry for <c>digit</c> times 256^position times the base point, or the neutral entry for zero.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Select(ref Niels result, int position, int digit)
    {
        int negative = digit >> 31;
        int magnitude = (digit ^ negative) - negative;
        result.YPlusX = Curve25519Field.One;
        result.YMinusX = Curve25519Field.One;
        result.XY2D = Curve25519Field.Zero;
        int start = position * Multiples;
        for (int j = 0; j < Multiples; j++)
        {
            ulong mask = 0UL - Equal(magnitude, j + 1);
            ref readonly Niels entry = ref Table[start + j];
            Curve25519Field.ConditionalMove(ref result.YPlusX, in entry.YPlusX, mask);
            Curve25519Field.ConditionalMove(ref result.YMinusX, in entry.YMinusX, mask);
            Curve25519Field.ConditionalMove(ref result.XY2D, in entry.XY2D, mask);
        }

        uint swap = (uint)negative & 1u;
        Curve25519Field.ConditionalSwap(ref result.YPlusX, ref result.YMinusX, swap);
        Curve25519Field negated = default;
        Curve25519Field.Sub(ref negated, Curve25519Field.Zero, in result.XY2D);
        Curve25519Field.ConditionalMove(ref result.XY2D, in negated, 0UL - swap);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Equal(int left, int right)
    {
        uint difference = (uint)(left ^ right);
        return (difference - 1) >> 31;
    }

    /// <summary>Adds an affine table entry to an extended point. The a = -1 formulas are complete, so the neutral entry needs no branch.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void MixedAdd(ref Point point, in Niels entry)
    {
        Curve25519Field sum = point.Y + point.X;
        Curve25519Field difference = point.Y - point.X;
        Curve25519Field a = sum * entry.YPlusX;
        Curve25519Field b = difference * entry.YMinusX;
        Curve25519Field c = entry.XY2D * point.T;
        Curve25519Field d = point.Z + point.Z;
        Curve25519Field e = a - b;
        Curve25519Field f = d - c;
        Curve25519Field g = d + c;
        Curve25519Field h = a + b;
        point.X = e * f;
        point.Y = g * h;
        point.Z = f * g;
        point.T = e * h;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Double(ref Point point)
    {
        Curve25519Field a = point.X.Square();
        Curve25519Field b = point.Y.Square();
        Curve25519Field c = point.Z.Square();
        c += c;
        Curve25519Field h = a + b;
        Curve25519Field e = h - (point.X + point.Y).Square();
        Curve25519Field g = a - b;
        Curve25519Field f = c + g;
        point.X = e * f;
        point.Y = g * h;
        point.Z = f * g;
        point.T = e * h;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static Point Add(in Point left, in Point right, in Curve25519Field twoD)
    {
        Curve25519Field a = (left.Y - left.X) * (right.Y - right.X);
        Curve25519Field b = (left.Y + left.X) * (right.Y + right.X);
        Curve25519Field c = (left.T * right.T) * twoD;
        Curve25519Field d = left.Z * right.Z;
        d += d;
        Curve25519Field e = b - a;
        Curve25519Field f = d - c;
        Curve25519Field g = d + c;
        Curve25519Field h = b + a;
        return new Point { X = e * f, Y = g * h, Z = f * g, T = e * h };
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static Niels[] BuildTable()
    {
        Curve25519Field d = Curve25519Field.Zero - (Curve25519Field.FromUInt64(121665) * Curve25519Field.FromUInt64(121666).Invert());
        Curve25519Field twoD = d + d;
        Curve25519Field baseX = FromBigEndianHex("216936D3CD6E53FEC0A4E231FDD6DC5C692CC7609525A7B2C9562D608F25D51A");
        Curve25519Field baseY = FromBigEndianHex("6666666666666666666666666666666666666666666666666666666666666658");
        Point position = new() { X = baseX, Y = baseY, Z = Curve25519Field.One, T = baseX * baseY };

        var points = new Point[Positions * Multiples];
        for (int i = 0; i < Positions; i++)
        {
            Point multiple = position;
            for (int j = 0; j < Multiples; j++)
            {
                points[(i * Multiples) + j] = multiple;
                multiple = Add(in multiple, in position, in twoD);
            }

            for (int j = 0; j < 8; j++)
            {
                Double(ref position);
            }
        }

        // Montgomery's trick: one inversion for all 256 affine conversions.
        var running = new Curve25519Field[points.Length];
        Curve25519Field product = Curve25519Field.One;
        for (int i = 0; i < points.Length; i++)
        {
            running[i] = product;
            product *= points[i].Z;
        }

        Curve25519Field inverse = product.Invert();
        var table = new Niels[points.Length];
        for (int i = points.Length - 1; i >= 0; i--)
        {
            Curve25519Field zInverse = inverse * running[i];
            inverse *= points[i].Z;
            Curve25519Field x = points[i].X * zInverse;
            Curve25519Field y = points[i].Y * zInverse;
            table[i] = new Niels
            {
                YPlusX = Canonical(y + x),
                YMinusX = Canonical(y - x),
                XY2D = Canonical((x * y) * twoD),
            };
        }

        return table;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static Curve25519Field Canonical(Curve25519Field value)
    {
        Span<byte> bytes = stackalloc byte[32];
        value.ToBytes(bytes);
        return Curve25519Field.FromBytes(bytes);
    }

    private static Curve25519Field FromBigEndianHex(string hex)
    {
        var value = BigInteger.Parse("0" + hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        Span<byte> bytes = stackalloc byte[32];
        bytes.Clear();
        value.TryWriteBytes(bytes, out _, isUnsigned: true, isBigEndian: false);
        return Curve25519Field.FromBytes(bytes);
    }

    private struct Point
    {
        internal Curve25519Field X;
        internal Curve25519Field Y;
        internal Curve25519Field Z;
        internal Curve25519Field T;

        internal static Point Identity => new() { X = Curve25519Field.Zero, Y = Curve25519Field.One, Z = Curve25519Field.One, T = Curve25519Field.Zero };
    }

    private struct Niels
    {
        internal Curve25519Field YPlusX;
        internal Curve25519Field YMinusX;
        internal Curve25519Field XY2D;
    }
}
