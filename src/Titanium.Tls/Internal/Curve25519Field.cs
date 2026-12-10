using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Titanium.Tls;

/// <summary>
/// The prime field 2^255 - 19 as five 51-bit limbs. X25519 and Ed25519 share it.
/// After <c>Carry</c> each limb is below 2^52. Add and Sub stay below 2^54
/// (Sub adds a multiple of the prime first). Multiply and square inputs are at most 2^54,
/// so a precomputed <c>19 * limb</c> still fits in 64 bits.
/// </summary>
internal struct Curve25519Field
{
    private const int LimbBits = 51;
    private const ulong LimbMask = (1UL << LimbBits) - 1;

    private ulong _z0;
    private ulong _z1;
    private ulong _z2;
    private ulong _z3;
    private ulong _z4;

    internal static Curve25519Field Zero => default;

    internal static Curve25519Field One => new() { _z0 = 1 };

    internal static Curve25519Field FromLimbs(ulong z0, ulong z1, ulong z2, ulong z3, ulong z4)
    {
        return new Curve25519Field { _z0 = z0, _z1 = z1, _z2 = z2, _z3 = z3, _z4 = z4 };
    }

    internal static Curve25519Field FromUInt64(ulong value)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(value, LimbMask);

        Curve25519Field result = default;
        result._z0 = value;
        return result;
    }

    internal readonly Curve25519Field Reduced()
    {
        Span<byte> bytes = stackalloc byte[32];
        ToBytes(bytes);
        return FromBytes(bytes);
    }

    internal readonly Curve25519Field MultiplyReduced(Curve25519Field other)
    {
        return Reduced() * other.Reduced();
    }

    internal readonly Curve25519Field SquareReduced()
    {
        return Reduced().Square();
    }

    internal readonly bool Equals(Curve25519Field other)
    {
        Span<byte> difference = stackalloc byte[32];
        (this - other).ToBytes(difference);
        return difference.IndexOfAnyExcept((byte)0) < 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static Curve25519Field FromBytes(ReadOnlySpan<byte> bytes)
    {
        ulong b0 = Load(bytes, 0);
        ulong b1 = Load(bytes, 6);
        ulong b2 = Load(bytes, 12);
        ulong b3 = Load(bytes, 19);
        ulong b4 = Load(bytes, 24);
        Curve25519Field value = default;
        value._z0 = b0 & LimbMask;
        value._z1 = (b1 >> 3) & LimbMask;
        value._z2 = (b2 >> 6) & LimbMask;
        value._z3 = (b3 >> 1) & LimbMask;
        value._z4 = (b4 >> 12) & LimbMask;
        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal readonly void ToBytes(Span<byte> destination)
    {
        Curve25519Field reduced = CarryFull(this);
        ulong q = (reduced._z0 + 19) >> LimbBits;
        q = (reduced._z1 + q) >> LimbBits;
        q = (reduced._z2 + q) >> LimbBits;
        q = (reduced._z3 + q) >> LimbBits;
        q = (reduced._z4 + q) >> LimbBits;
        reduced._z0 += 19 * q;
        ulong carryOut = reduced._z0 >> LimbBits;
        reduced._z0 &= LimbMask;
        reduced._z1 += carryOut;
        carryOut = reduced._z1 >> LimbBits;
        reduced._z1 &= LimbMask;
        reduced._z2 += carryOut;
        carryOut = reduced._z2 >> LimbBits;
        reduced._z2 &= LimbMask;
        reduced._z3 += carryOut;
        carryOut = reduced._z3 >> LimbBits;
        reduced._z3 &= LimbMask;
        reduced._z4 = (reduced._z4 + carryOut) & LimbMask;

        Span<byte> packed = stackalloc byte[32];
        Store(packed, 0, reduced._z0 | (reduced._z1 << 51));
        Store(packed, 8, (reduced._z1 >> 13) | (reduced._z2 << 38));
        Store(packed, 16, (reduced._z2 >> 26) | (reduced._z3 << 25));
        Store(packed, 24, (reduced._z3 >> 39) | (reduced._z4 << 12));
        packed.CopyTo(destination);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Curve25519Field Square()
    {
        Curve25519Field result = default;
        Square(ref result, in this);
        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal Curve25519Field Invert()
    {
        // z^(2^255 - 21), the public exponent p - 2. 254 squares and 11 multiplies.
        Curve25519Field z2 = default;
        Curve25519Field z9 = default;
        Curve25519Field z11 = default;
        Curve25519Field z2_5 = default;
        Curve25519Field z2_10 = default;
        Curve25519Field z2_20 = default;
        Curve25519Field z2_40 = default;
        Curve25519Field z2_50 = default;
        Curve25519Field z2_100 = default;
        Curve25519Field z2_200 = default;
        Curve25519Field z2_250 = default;
        Curve25519Field result = default;
        Square(ref z2, in this);
        SquareTimes(ref z9, in z2, 2);
        Mul(ref z9, in z9, in this);
        Mul(ref z11, in z2, in z9);
        Square(ref z2_5, in z11);
        Mul(ref z2_5, in z2_5, in z9);
        SquareTimes(ref z2_10, in z2_5, 5);
        Mul(ref z2_10, in z2_10, in z2_5);
        SquareTimes(ref z2_20, in z2_10, 10);
        Mul(ref z2_20, in z2_20, in z2_10);
        SquareTimes(ref z2_40, in z2_20, 20);
        Mul(ref z2_40, in z2_40, in z2_20);
        SquareTimes(ref z2_50, in z2_40, 10);
        Mul(ref z2_50, in z2_50, in z2_10);
        SquareTimes(ref z2_100, in z2_50, 50);
        Mul(ref z2_100, in z2_100, in z2_50);
        SquareTimes(ref z2_200, in z2_100, 100);
        Mul(ref z2_200, in z2_200, in z2_100);
        SquareTimes(ref z2_250, in z2_200, 50);
        Mul(ref z2_250, in z2_250, in z2_50);
        SquareTimes(ref result, in z2_250, 5);
        Mul(ref result, in result, in z11);
        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Add(ref Curve25519Field result, in Curve25519Field left, in Curve25519Field right)
    {
        result._z0 = left._z0 + right._z0;
        result._z1 = left._z1 + right._z1;
        result._z2 = left._z2 + right._z2;
        result._z3 = left._z3 + right._z3;
        result._z4 = left._z4 + right._z4;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Sub(ref Curve25519Field result, in Curve25519Field left, in Curve25519Field right)
    {
        result._z0 = (left._z0 + 0xFFFFFFFFFFFDAUL) - right._z0;
        result._z1 = (left._z1 + 0xFFFFFFFFFFFFEUL) - right._z1;
        result._z2 = (left._z2 + 0xFFFFFFFFFFFFEUL) - right._z2;
        result._z3 = (left._z3 + 0xFFFFFFFFFFFFEUL) - right._z3;
        result._z4 = (left._z4 + 0xFFFFFFFFFFFFEUL) - right._z4;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void Mul(ref Curve25519Field result, in Curve25519Field left, in Curve25519Field right)
    {
        ulong b0 = right._z0;
        ulong b1 = right._z1;
        ulong b2 = right._z2;
        ulong b3 = right._z3;
        ulong b4 = right._z4;
        ulong b1_19 = b1 * 19;
        ulong b2_19 = b2 * 19;
        ulong b3_19 = b3 * 19;
        ulong b4_19 = b4 * 19;
        ulong a0 = left._z0;
        ulong a1 = left._z1;
        ulong a2 = left._z2;
        ulong a3 = left._z3;
        ulong a4 = left._z4;

        // One column at a time. The carry out of a column is the starting value of the next
        // column's low accumulator, so only one 128-bit accumulator is live and no carry is added later.
        ulong lo = 0, hi = 0;
        Accum(ref lo, ref hi, a0, b0);
        Accum(ref lo, ref hi, a1, b4_19);
        Accum(ref lo, ref hi, a2, b3_19);
        Accum(ref lo, ref hi, a3, b2_19);
        Accum(ref lo, ref hi, a4, b1_19);
        ulong z0 = lo & LimbMask;
        lo = Shift51(lo, hi);
        hi = 0;
        Accum(ref lo, ref hi, a0, b1);
        Accum(ref lo, ref hi, a1, b0);
        Accum(ref lo, ref hi, a2, b4_19);
        Accum(ref lo, ref hi, a3, b3_19);
        Accum(ref lo, ref hi, a4, b2_19);
        ulong z1 = lo & LimbMask;
        lo = Shift51(lo, hi);
        hi = 0;
        Accum(ref lo, ref hi, a0, b2);
        Accum(ref lo, ref hi, a1, b1);
        Accum(ref lo, ref hi, a2, b0);
        Accum(ref lo, ref hi, a3, b4_19);
        Accum(ref lo, ref hi, a4, b3_19);
        ulong z2 = lo & LimbMask;
        lo = Shift51(lo, hi);
        hi = 0;
        Accum(ref lo, ref hi, a0, b3);
        Accum(ref lo, ref hi, a1, b2);
        Accum(ref lo, ref hi, a2, b1);
        Accum(ref lo, ref hi, a3, b0);
        Accum(ref lo, ref hi, a4, b4_19);
        ulong z3 = lo & LimbMask;
        lo = Shift51(lo, hi);
        hi = 0;
        Accum(ref lo, ref hi, a0, b4);
        Accum(ref lo, ref hi, a1, b3);
        Accum(ref lo, ref hi, a2, b2);
        Accum(ref lo, ref hi, a3, b1);
        Accum(ref lo, ref hi, a4, b0);
        ulong z4 = lo & LimbMask;
        Fold(ref result, z0, z1, z2, z3, z4, Shift51(lo, hi));
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void Square(ref Curve25519Field result, in Curve25519Field value)
    {
        ulong a0 = value._z0;
        ulong a1 = value._z1;
        ulong a2 = value._z2;
        ulong a3 = value._z3;
        ulong a4 = value._z4;
        ulong a0_2 = a0 << 1;
        ulong a1_2 = a1 << 1;
        ulong a3_19 = a3 * 19;
        ulong a3_38 = a3 * 38;
        ulong a4_19 = a4 * 19;
        ulong a4_38 = a4 * 38;
        ulong lo = 0, hi = 0;
        Accum(ref lo, ref hi, a0, a0);
        Accum(ref lo, ref hi, a1, a4_38);
        Accum(ref lo, ref hi, a2, a3_38);
        ulong z0 = lo & LimbMask;
        lo = Shift51(lo, hi);
        hi = 0;
        Accum(ref lo, ref hi, a0_2, a1);
        Accum(ref lo, ref hi, a2, a4_38);
        Accum(ref lo, ref hi, a3, a3_19);
        ulong z1 = lo & LimbMask;
        lo = Shift51(lo, hi);
        hi = 0;
        Accum(ref lo, ref hi, a0_2, a2);
        Accum(ref lo, ref hi, a1, a1);
        Accum(ref lo, ref hi, a3, a4_38);
        ulong z2 = lo & LimbMask;
        lo = Shift51(lo, hi);
        hi = 0;
        Accum(ref lo, ref hi, a0_2, a3);
        Accum(ref lo, ref hi, a1_2, a2);
        Accum(ref lo, ref hi, a4, a4_19);
        ulong z3 = lo & LimbMask;
        lo = Shift51(lo, hi);
        hi = 0;
        Accum(ref lo, ref hi, a0_2, a4);
        Accum(ref lo, ref hi, a1_2, a3);
        Accum(ref lo, ref hi, a2, a2);
        ulong z4 = lo & LimbMask;
        Fold(ref result, z0, z1, z2, z3, z4, Shift51(lo, hi));
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void MulSmall(ref Curve25519Field result, in Curve25519Field value, ulong small)
    {
        ulong z0 = 0, z0h = 0, z1 = 0, z1h = 0, z2 = 0, z2h = 0, z3 = 0, z3h = 0, z4 = 0, z4h = 0;
        Accum(ref z0, ref z0h, value._z0, small);
        Accum(ref z1, ref z1h, value._z1, small);
        Accum(ref z2, ref z2h, value._z2, small);
        Accum(ref z3, ref z3h, value._z3, small);
        Accum(ref z4, ref z4h, value._z4, small);
        var limbs = new WideLimbs
        {
            Z0 = z0,
            Z0h = z0h,
            Z1 = z1,
            Z1h = z1h,
            Z2 = z2,
            Z2h = z2h,
            Z3 = z3,
            Z3h = z3h,
            Z4 = z4,
            Z4h = z4h,
        };
        Carry(ref result, in limbs);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void SquareTimes(ref Curve25519Field result, in Curve25519Field value, int count)
    {
        Square(ref result, in value);
        for (int i = 1; i < count; i++)
        {
            Square(ref result, in result);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void ConditionalSwap(ref Curve25519Field left, ref Curve25519Field right, uint swap)
    {
        ulong mask = 0UL - swap;
        Swap(ref left._z0, ref right._z0, mask);
        Swap(ref left._z1, ref right._z1, mask);
        Swap(ref left._z2, ref right._z2, mask);
        Swap(ref left._z3, ref right._z3, mask);
        Swap(ref left._z4, ref right._z4, mask);
    }

    /// <summary>Copies <paramref name="source"/> into <paramref name="target"/> when <paramref name="mask"/> is all ones, and leaves it alone when the mask is zero. No branch and no index depends on the mask.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ConditionalMove(ref Curve25519Field target, in Curve25519Field source, ulong mask)
    {
        target._z0 ^= (target._z0 ^ source._z0) & mask;
        target._z1 ^= (target._z1 ^ source._z1) & mask;
        target._z2 ^= (target._z2 ^ source._z2) & mask;
        target._z3 ^= (target._z3 ^ source._z3) & mask;
        target._z4 ^= (target._z4 ^ source._z4) & mask;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Curve25519Field operator +(Curve25519Field left, Curve25519Field right)
    {
        Curve25519Field sum = default;
        Add(ref sum, in left, in right);
        return sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Curve25519Field operator -(Curve25519Field left, Curve25519Field right)
    {
        Curve25519Field difference = default;
        Sub(ref difference, in left, in right);
        return difference;
    }

    public static Curve25519Field operator *(Curve25519Field left, ulong small)
    {
        Curve25519Field result = default;
        MulSmall(ref result, in left, small);
        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Curve25519Field operator *(Curve25519Field left, Curve25519Field right)
    {
        Curve25519Field result = default;
        Mul(ref result, in left, in right);
        return result;
    }

    private static Curve25519Field CarryFull(Curve25519Field value)
    {
        return CarryLimbs(value._z0, value._z1, value._z2, value._z3, value._z4);
    }

    private static Curve25519Field CarryLimbs(ulong z0, ulong z1, ulong z2, ulong z3, ulong z4)
    {
        for (int pass = 0; pass < 2; pass++)
        {
            z1 += z0 >> LimbBits;
            z0 &= LimbMask;
            z2 += z1 >> LimbBits;
            z1 &= LimbMask;
            z3 += z2 >> LimbBits;
            z2 &= LimbMask;
            z4 += z3 >> LimbBits;
            z3 &= LimbMask;
            z0 += (z4 >> LimbBits) * 19;
            z4 &= LimbMask;
        }

        z1 += z0 >> LimbBits;
        z0 &= LimbMask;
        Curve25519Field result = default;
        result._z0 = z0;
        result._z1 = z1;
        result._z2 = z2;
        result._z3 = z3;
        result._z4 = z4;
        return result;
    }

    private readonly struct WideLimbs
    {
        internal ulong Z0 { get; init; }

        internal ulong Z0h { get; init; }

        internal ulong Z1 { get; init; }

        internal ulong Z1h { get; init; }

        internal ulong Z2 { get; init; }

        internal ulong Z2h { get; init; }

        internal ulong Z3 { get; init; }

        internal ulong Z3h { get; init; }

        internal ulong Z4 { get; init; }

        internal ulong Z4h { get; init; }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Carry(ref Curve25519Field result, in WideLimbs limbs)
    {
        ulong z0 = limbs.Z0;
        ulong z0h = limbs.Z0h;
        ulong z1 = limbs.Z1;
        ulong z1h = limbs.Z1h;
        ulong z2 = limbs.Z2;
        ulong z2h = limbs.Z2h;
        ulong z3 = limbs.Z3;
        ulong z3h = limbs.Z3h;
        ulong z4 = limbs.Z4;
        ulong z4h = limbs.Z4h;
        ulong carry = Shift51(z0, z0h);
        z0 &= LimbMask;
        AddCarry(ref z1, ref z1h, carry);
        carry = Shift51(z1, z1h);
        z1 &= LimbMask;
        AddCarry(ref z2, ref z2h, carry);
        carry = Shift51(z2, z2h);
        z2 &= LimbMask;
        AddCarry(ref z3, ref z3h, carry);
        carry = Shift51(z3, z3h);
        z3 &= LimbMask;
        AddCarry(ref z4, ref z4h, carry);
        carry = Shift51(z4, z4h);
        z4 &= LimbMask;
        Fold(ref result, z0, z1, z2, z3, z4, carry);
    }

    /// <summary>Folds the carry out of the top limb back into the bottom, and leaves every limb below 2^52.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Fold(ref Curve25519Field result, ulong z0, ulong z1, ulong z2, ulong z3, ulong z4, ulong carry)
    {
        z0 += carry * 19;
        carry = z0 >> LimbBits;
        z0 &= LimbMask;
        z1 += carry;
        carry = z1 >> LimbBits;
        z1 &= LimbMask;
        z2 += carry;
        carry = z2 >> LimbBits;
        z2 &= LimbMask;
        z3 += carry;
        carry = z3 >> LimbBits;
        z3 &= LimbMask;
        z4 += carry;
        carry = z4 >> LimbBits;
        z4 &= LimbMask;
        z0 += carry * 19;
        carry = z0 >> LimbBits;
        z0 &= LimbMask;
        z1 += carry;

        result._z0 = z0;
        result._z1 = z1;
        result._z2 = z2;
        result._z3 = z3;
        result._z4 = z4;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Shift51(ulong lo, ulong hi) => (lo >> LimbBits) | (hi << (64 - LimbBits));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddCarry(ref ulong lo, ref ulong hi, ulong carry)
    {
        lo += carry;
        hi += lo < carry ? 1UL : 0UL;
    }

    /// <summary>
    /// The high 64 bits of a 64 by 64 bit product, in a register. <c>Math.BigMul</c> with an <c>out</c> low half
    /// keeps the low half in a stack slot, which costs a store and a reload on every product.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong High(ulong left, ulong right)
    {
        if (Bmi2.X64.IsSupported)
        {
            return Bmi2.X64.MultiplyNoFlags(left, right);
        }

        if (ArmBase.Arm64.IsSupported)
        {
            return ArmBase.Arm64.MultiplyHigh(left, right);
        }

        return Math.BigMul(left, right, out _);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Accum(ref ulong lo, ref ulong hi, ulong left, ulong right)
    {
        ulong low = left * right;
        ulong high = High(left, right);
        lo += low;
        hi += high + (lo < low ? 1UL : 0UL);
    }

    private static ulong Load(ReadOnlySpan<byte> bytes, int offset)
    {
        return BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(offset, 8));
    }

    private static void Store(Span<byte> destination, int offset, ulong value)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(offset, 8), value);
    }

    private static void Swap(ref ulong left, ref ulong right, ulong mask)
    {
        ulong difference = (left ^ right) & mask;
        left ^= difference;
        right ^= difference;
    }
}
