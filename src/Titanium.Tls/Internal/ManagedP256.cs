using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace Titanium.Tls;

/// <summary>
/// Constant-time managed NIST P-256 (secp256r1) scalar multiplication and ECDH.
/// Field elements are four 64-bit limbs in Montgomery form. The scalar multiplication
/// uses the complete Renes-Costello-Batina (2015) projective addition formulas, so no
/// branch or memory index depends on the scalar or on a secret point.
/// </summary>
internal static class ManagedP256
{
    internal const int FieldSize = 32;
    internal const int PublicKeySize = 65;

    // p = 2^256 - 2^224 + 2^192 + 2^96 - 1
    private const ulong P0 = 0xFFFFFFFFFFFFFFFFUL;
    private const ulong P1 = 0x00000000FFFFFFFFUL;
    private const ulong P2 = 0x0000000000000000UL;
    private const ulong P3 = 0xFFFFFFFF00000001UL;

    // R2 = R^2 mod p, and the Montgomery inverse of n (n' = -n^-1 mod 2^64).
    private const ulong R2_0 = 0x0000000000000003UL;
    private const ulong R2_1 = 0xFFFFFFFBFFFFFFFFUL;
    private const ulong R2_2 = 0xFFFFFFFFFFFFFFFEUL;
    private const ulong R2_3 = 0x00000004FFFFFFFDUL;

    // The base point G and the curve coefficient b, in affine (non-Montgomery) form.
    // Converted to Montgomery form in the static constructor.
    private static readonly Fe MontOne;
    private static readonly Fe Gx;
    private static readonly Fe Gy;
    private static readonly Fe B;

    // A 4-row fixed comb table of the base point, in affine coordinates (Montgomery form).
    // Entry idx holds the sum of rows R_i = 2^(64*i) * G selected by the bits of idx.
    private static readonly Fe[] CombTableX;
    private static readonly Fe[] CombTableY;
    private static readonly Jac[] CombDouble;

    static ManagedP256()
    {
        Span<byte> one = stackalloc byte[FieldSize];
        one.Clear();
        one[FieldSize - 1] = 1;
        MontOne = FromBytes(one);
        Gx = FromHex("6B17D1F2E12C4247F8BCE6E563A440F277037D812DEB33A0F4A13945D898C296");
        Gy = FromHex("4FE342E2FE1A7F9B8EE7EB4A7C0F9E162BCE33576B315ECECBB6406837BF51F5");
        B = FromHex("5AC635D8AA3A93E7B3EBBD55769886BC651D06B0CC53B0F63BCE3C3E27D2604B");
        CombTableX = new Fe[64];
        CombTableY = new Fe[64];
        CombDouble = new Jac[64];
        BuildCombTable();
    }

    private static Fe FromHex(string text)
    {
        Span<byte> bytes = stackalloc byte[FieldSize];
        Convert.FromHexString(text).CopyTo(bytes);
        return FromBytes(bytes);
    }

    /// <summary>Generates a public key from a 32-byte big-endian scalar in [1, n-1].</summary>
    internal static void PublicKey(ReadOnlySpan<byte> scalar, Span<byte> publicKey)
    {
        if (scalar.Length != FieldSize || publicKey.Length < PublicKeySize)
        {
            throw new ArgumentException("P-256 scalar is 32 bytes and the public key is 65 bytes.");
        }

        Span<byte> s = stackalloc byte[FieldSize];
        scalar.CopyTo(s);
        try
        {
            Fe x = default;
            Fe y = default;
            ScalarMultBase(s, out x, out y);
            WritePoint(publicKey, x, y);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(s);
        }
    }

    /// <summary>Computes the 32-byte big-endian x-coordinate of [scalar]Q, or false when Q is invalid or the result is infinity.</summary>
    internal static bool TryAgree(ReadOnlySpan<byte> scalar, ReadOnlySpan<byte> peerPublic, Span<byte> shared)
    {
        if (scalar.Length != FieldSize || peerPublic.Length != PublicKeySize || shared.Length < FieldSize)
        {
            return false;
        }

        if (!TryParsePoint(peerPublic, out Fe x, out Fe y))
        {
            return false;
        }

        Span<byte> s = stackalloc byte[FieldSize];
        scalar.CopyTo(s);
        try
        {
            Fe rx = default;
            Fe ry = default;
            ScalarMult(s, x, y, out rx, out ry);
            if (IsZero(rx) && IsZero(ry))
            {
                return false;
            }

            WriteField(shared, rx);
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(s);
        }
    }

    /// <summary>Validates an uncompressed SEC 1 point and returns its affine coordinates in Montgomery form.</summary>
    private static bool TryParsePoint(ReadOnlySpan<byte> point, out Fe x, out Fe y)
    {
        x = default;
        y = default;
        if (point.Length != PublicKeySize || point[0] != 0x04)
        {
            return false;
        }

        Fe px = FromBytes(point.Slice(1, FieldSize));
        Fe py = FromBytes(point.Slice(1 + FieldSize, FieldSize));

        // Reject x >= p or y >= p. FromBytes reduces mod p, so compare the raw bytes against p.
        if (GreaterOrEqualP(point.Slice(1, FieldSize)) || GreaterOrEqualP(point.Slice(1 + FieldSize, FieldSize)))
        {
            return false;
        }

        // Verify y^2 == x^3 - 3x + b.
        Fe lhs = default;
        Fe rhs = default;
        Fe t = default;
        Square(ref lhs, in py);
        Square(ref t, in px);
        Mul(ref rhs, in t, in px);
        Mul3(ref t, in px);
        Sub(ref rhs, in rhs, in t);
        Add(ref rhs, in rhs, in B);
        if (!Equals(lhs, rhs))
        {
            return false;
        }

        x = px;
        y = py;
        return true;
    }

    /// <summary>True when the 32-byte big-endian value is a valid scalar in [1, n-1].</summary>
    internal static bool IsValidScalar(ReadOnlySpan<byte> scalar)
    {
        if (scalar.Length != FieldSize)
        {
            return false;
        }

        // Reject zero.
        bool zero = true;
        for (int i = 0; i < FieldSize; i++)
        {
            zero &= scalar[i] == 0;
        }

        if (zero)
        {
            return false;
        }

        // Reject >= n.
        return !GreaterOrEqualN(scalar);
    }

    private static bool GreaterOrEqualN(ReadOnlySpan<byte> bytes)
    {
        Span<byte> n = stackalloc byte[FieldSize];
        n[0] = 0xFF;
        n[1] = 0xFF;
        n[2] = 0xFF;
        n[3] = 0xFF;
        n[4] = 0x00;
        n[5] = 0x00;
        n[6] = 0x00;
        n[7] = 0x00;
        n[8] = 0xFF;
        n[9] = 0xFF;
        n[10] = 0xFF;
        n[11] = 0xFF;
        n[12] = 0xFF;
        n[13] = 0xFF;
        n[14] = 0xFF;
        n[15] = 0xFF;
        n[16] = 0xBC;
        n[17] = 0xE6;
        n[18] = 0xFA;
        n[19] = 0xAD;
        n[20] = 0xA7;
        n[21] = 0x17;
        n[22] = 0x9E;
        n[23] = 0x84;
        n[24] = 0xF3;
        n[25] = 0xB9;
        n[26] = 0xCA;
        n[27] = 0xC2;
        n[28] = 0xFC;
        n[29] = 0x63;
        n[30] = 0x25;
        n[31] = 0x51;

        for (int i = 0; i < FieldSize; i++)
        {
            int cmp = bytes[i].CompareTo(n[i]);
            if (cmp < 0)
            {
                return false;
            }

            if (cmp > 0)
            {
                return true;
            }
        }

        return true;
    }

    private static bool GreaterOrEqualP(ReadOnlySpan<byte> bytes)
    {
        // Compare big-endian bytes against p. The top limb of p is 0xFFFFFFFF00000001.
        Span<byte> p = stackalloc byte[FieldSize];
        p[0] = 0xFF;
        p[1] = 0xFF;
        p[2] = 0xFF;
        p[3] = 0xFF;
        p[4] = 0x00;
        p[5] = 0x00;
        p[6] = 0x00;
        p[7] = 0x01;
        p[8] = 0x00;
        p[9] = 0x00;
        p[10] = 0x00;
        p[11] = 0x00;
        p[12] = 0x00;
        p[13] = 0x00;
        p[14] = 0x00;
        p[15] = 0x00;
        p[16] = 0x00;
        p[17] = 0x00;
        p[18] = 0x00;
        p[19] = 0x00;
        p[20] = 0xFF;
        p[21] = 0xFF;
        p[22] = 0xFF;
        p[23] = 0xFF;
        p[24] = 0xFF;
        p[25] = 0xFF;
        p[26] = 0xFF;
        p[27] = 0xFF;
        p[28] = 0xFF;
        p[29] = 0xFF;
        p[30] = 0xFF;
        p[31] = 0xFF;

        for (int i = 0; i < FieldSize; i++)
        {
            int cmp = bytes[i].CompareTo(p[i]);
            if (cmp < 0)
            {
                return false;
            }

            if (cmp > 0)
            {
                return true;
            }
        }

        return true;
    }

    private static void ScalarMultBase(ReadOnlySpan<byte> scalar, out Fe x, out Fe y)
    {
        // Fixed 6-row comb: 43 columns of width 6 cross 256 bits.
        Jac acc = new() { X = MontOne, Y = MontOne, Z = default };

        for (int j = 42; j >= 0; j--)
        {
            PointDouble(in acc, out Jac doubled);
            acc = doubled;

            int idx = 0;
            for (int row = 0; row < 6; row++)
            {
                int bitPos = j + 43 * row;
                if (bitPos < 256)
                {
                    int byteIndex = 31 - (bitPos >> 3);
                    int bit = (scalar[byteIndex] >> (bitPos & 7)) & 1;
                    idx |= bit << row;
                }
            }

            Fe qx = CombTableX[0];
            Fe qy = CombTableY[0];
            Jac q2 = CombDouble[0];
            for (int k = 1; k < 64; k++)
            {
                ulong m = 0UL - (ulong)(k == idx ? 1UL : 0UL);
                ConditionalMove(ref qx, in CombTableX[k], m);
                ConditionalMove(ref qy, in CombTableY[k], m);
                ConditionalMove(ref q2, in CombDouble[k], m);
            }

            PointAddMixedPrecomputed(in acc, in qx, in qy, in q2, out Jac added);
            ulong addMask = 0UL - (ulong)(idx != 0 ? 1UL : 0UL);
            ConditionalMove(ref acc, in added, addMask);
        }

        ToAffine(in acc, out x, out y);
    }

    private static void ScalarMult(ReadOnlySpan<byte> scalar, in Fe px, in Fe py, out Fe x, out Fe y)
    {
        // Fixed 4-bit window: precompute 1Q..15Q in affine form with a single batch inversion,
        // then run 64 windows of 4 doublings and one constant-time selected mixed addition.
        Span<Fe> prefix = stackalloc Fe[15];
        Span<Fe> jx = stackalloc Fe[15];
        Span<Fe> jy = stackalloc Fe[15];
        Span<Fe> jz = stackalloc Fe[15];
        Span<Fe> tableX = stackalloc Fe[16];
        Span<Fe> tableY = stackalloc Fe[16];
        Span<Jac> table2 = stackalloc Jac[16];

        jx[0] = px;
        jy[0] = py;
        jz[0] = MontOne;
        {
            Jac first = new() { X = px, Y = py, Z = MontOne };
            PointDouble(in first, out Jac doubledQ);
            jx[1] = doubledQ.X;
            jy[1] = doubledQ.Y;
            jz[1] = doubledQ.Z;
        }

        for (int i = 2; i < 15; i++)
        {
            Jac prev = new() { X = jx[i - 1], Y = jy[i - 1], Z = jz[i - 1] };
            PointAddMixedGeneric(in prev, in px, in py, out Jac next);
            jx[i] = next.X;
            jy[i] = next.Y;
            jz[i] = next.Z;
        }

        Fe accZ = MontOne;
        for (int i = 0; i < 15; i++)
        {
            prefix[i] = accZ;
            Fe nextZ = default;
            Mul(ref nextZ, in accZ, in jz[i]);
            accZ = nextZ;
        }

        Fe inv = Inverse(in accZ);
        for (int i = 14; i >= 0; i--)
        {
            Fe invZi = default;
            Mul(ref invZi, in inv, in prefix[i]);
            Fe newInv = default;
            Mul(ref newInv, in inv, in jz[i]);
            inv = newInv;

            Fe invZ2 = default;
            Fe invZ3 = default;
            Square(ref invZ2, in invZi);
            Mul(ref invZ3, in invZ2, in invZi);
            Fe ax = default;
            Fe ay = default;
            Mul(ref ax, in jx[i], in invZ2);
            Mul(ref ay, in jy[i], in invZ3);
            tableX[i + 1] = ax;
            tableY[i + 1] = ay;
        }

        tableX[0] = tableX[1];
        tableY[0] = tableY[1];

        for (int i = 0; i < 15; i++)
        {
            Jac pj = new() { X = jx[i], Y = jy[i], Z = jz[i] };
            PointDouble(in pj, out Jac dj);
            table2[i + 1] = dj;
        }

        table2[0] = table2[1];

        Jac acc = new() { X = MontOne, Y = MontOne, Z = default };
        for (int i = 0; i < FieldSize; i++)
        {
            byte b = scalar[i];
            for (int nibble = 0; nibble < 2; nibble++)
            {
                int digit = nibble == 0 ? (b >> 4) : (b & 0x0F);
                PointDouble(in acc, out Jac doubled);
                acc = doubled;
                PointDouble(in acc, out doubled);
                acc = doubled;
                PointDouble(in acc, out doubled);
                acc = doubled;
                PointDouble(in acc, out doubled);
                acc = doubled;

                Fe qx = tableX[0];
                Fe qy = tableY[0];
                Jac q2 = table2[0];
                for (int k = 1; k < 16; k++)
                {
                    ulong m = 0UL - (ulong)(k == digit ? 1UL : 0UL);
                    ConditionalMove(ref qx, in tableX[k], m);
                    ConditionalMove(ref qy, in tableY[k], m);
                    ConditionalMove(ref q2, in table2[k], m);
                }

                PointAddMixedPrecomputed(in acc, in qx, in qy, in q2, out Jac added);
                ulong addMask = 0UL - (ulong)(digit != 0 ? 1UL : 0UL);
                ConditionalMove(ref acc, in added, addMask);
            }
        }

        ToAffine(in acc, out x, out y);
    }

    private static void BuildCombTable()
    {
        // Rows are R_i = 2^(43*i) * G. Entry idx sums the rows selected by the bits of idx.
        Span<Fe> rowX = stackalloc Fe[6];
        Span<Fe> rowY = stackalloc Fe[6];
        Jac p = new() { X = Gx, Y = Gy, Z = MontOne };
        for (int row = 0; row < 6; row++)
        {
            ToAffine(in p, out rowX[row], out rowY[row]);
            for (int d = 0; d < 43; d++)
            {
                PointDouble(in p, out Jac doubled);
                p = doubled;
            }
        }

        for (int idx = 1; idx < 64; idx++)
        {
            Jac acc = new() { X = MontOne, Y = MontOne, Z = default };
            for (int bit = 0; bit < 6; bit++)
            {
                if (((idx >> bit) & 1) != 0)
                {
                    PointAddMixed(in acc, in rowX[bit], in rowY[bit], out Jac next);
                    acc = next;
                }
            }

            ToAffine(in acc, out CombTableX[idx], out CombTableY[idx]);
            PointDouble(in acc, out CombDouble[idx]);
        }

        CombTableX[0] = CombTableX[1];
        CombTableY[0] = CombTableY[1];
        CombDouble[0] = CombDouble[1];
    }

    // ---- Point arithmetic (Jacobian coordinates, complete constant-time handling) ----

    private struct Jac
    {
        internal Fe X;
        internal Fe Y;
        internal Fe Z;
    }

    private static void PointDouble(in Jac p, out Jac r)
    {
        // dbl-2001-b for a = -3. Maps infinity (Z = 0) to infinity.
        Fe delta = default;
        Fe gamma = default;
        Fe beta = default;
        Fe alpha = default;
        Fe t0 = default;
        Fe t1 = default;

        Square(ref delta, in p.Z);
        Square(ref gamma, in p.Y);
        Mul(ref beta, in p.X, in gamma);

        Sub(ref t0, in p.X, in delta);
        Add(ref t1, in p.X, in delta);
        Mul(ref alpha, in t0, in t1);
        Mul3(ref alpha, in alpha);

        Fe twoBeta = default;
        Fe fourBeta = default;
        Fe eightBeta = default;
        Add(ref twoBeta, in beta, in beta);
        Add(ref fourBeta, in twoBeta, in twoBeta);
        Add(ref eightBeta, in fourBeta, in fourBeta);

        Square(ref t0, in alpha);
        Sub(ref t0, in t0, in eightBeta);
        r.X = t0;

        Add(ref t1, in p.Y, in p.Z);
        Square(ref t1, in t1);
        Sub(ref t1, in t1, in gamma);
        Sub(ref t1, in t1, in delta);
        r.Z = t1;

        Sub(ref t1, in fourBeta, in t0);
        Mul(ref t1, in alpha, in t1);
        Square(ref t0, in gamma);
        Add(ref fourBeta, in t0, in t0);
        Add(ref fourBeta, in fourBeta, in fourBeta);
        Add(ref fourBeta, in fourBeta, in fourBeta);
        Sub(ref t1, in t1, in fourBeta);
        r.Y = t1;
    }

    private static void PointAddMixedGeneric(in Jac p, in Fe qx, in Fe qy, out Jac r)
    {
        Fe z1z1 = default;
        Fe z1z1z1 = default;
        Fe u2 = default;
        Fe s2 = default;
        Fe h = default;
        Fe rr = default;

        Square(ref z1z1, in p.Z);
        Mul(ref u2, in qx, in z1z1);
        Mul(ref z1z1z1, in p.Z, in z1z1);
        Mul(ref s2, in qy, in z1z1z1);
        Sub(ref h, in u2, in p.X);
        Sub(ref rr, in s2, in p.Y);

        Fe hh = default;
        Fe hhh = default;
        Fe v = default;
        Square(ref hh, in h);
        Mul(ref hhh, in h, in hh);
        Mul(ref v, in p.X, in hh);

        Fe r2 = default;
        Fe twoV = default;
        Fe x3 = default;
        Square(ref r2, in rr);
        Add(ref twoV, in v, in v);
        Sub(ref x3, in r2, in hhh);
        Sub(ref x3, in x3, in twoV);

        Fe y3 = default;
        Fe t0 = default;
        Sub(ref t0, in v, in x3);
        Mul(ref y3, in rr, in t0);
        Mul(ref t0, in p.Y, in hhh);
        Sub(ref y3, in y3, in t0);

        Fe z3 = default;
        Mul(ref z3, in p.Z, in h);

        r = new Jac { X = x3, Y = y3, Z = z3 };
    }

    private static void PointAddMixedPrecomputed(in Jac p, in Fe qx, in Fe qy, in Jac qDouble, out Jac r)
    {
        Fe z1z1 = default;
        Fe z1z1z1 = default;
        Fe u2 = default;
        Fe s2 = default;
        Fe h = default;
        Fe rr = default;

        Square(ref z1z1, in p.Z);
        Mul(ref u2, in qx, in z1z1);
        Mul(ref z1z1z1, in p.Z, in z1z1);
        Mul(ref s2, in qy, in z1z1z1);
        Sub(ref h, in u2, in p.X);
        Sub(ref rr, in s2, in p.Y);

        Fe hh = default;
        Fe hhh = default;
        Fe v = default;
        Square(ref hh, in h);
        Mul(ref hhh, in h, in hh);
        Mul(ref v, in p.X, in hh);

        Fe r2 = default;
        Fe twoV = default;
        Fe x3 = default;
        Square(ref r2, in rr);
        Add(ref twoV, in v, in v);
        Sub(ref x3, in r2, in hhh);
        Sub(ref x3, in x3, in twoV);

        Fe y3 = default;
        Fe t0 = default;
        Sub(ref t0, in v, in x3);
        Mul(ref y3, in rr, in t0);
        Mul(ref t0, in p.Y, in hhh);
        Sub(ref y3, in y3, in t0);

        Fe z3 = default;
        Mul(ref z3, in p.Z, in h);

        Jac generic = new() { X = x3, Y = y3, Z = z3 };
        Jac infinity = new() { X = MontOne, Y = MontOne, Z = default };
        Jac qPoint = new() { X = qx, Y = qy, Z = MontOne };

        ulong maskZ0 = IsZeroMask(in p.Z);
        ulong maskH0 = IsZeroMask(in h);
        ulong maskR0 = IsZeroMask(in rr);

        Jac result = generic;
        Jac h0Candidate = qDouble;
        ConditionalMove(ref h0Candidate, in infinity, maskH0 & ~maskR0);
        ConditionalMove(ref result, in h0Candidate, maskH0);
        ConditionalMove(ref result, in qPoint, maskZ0);
        r = result;
    }

    private static void PointAddMixed(in Jac p, in Fe qx, in Fe qy, out Jac r)
    {
        Fe z1z1 = default;
        Fe z1z1z1 = default;
        Fe u2 = default;
        Fe s2 = default;
        Fe h = default;
        Fe rr = default;

        Square(ref z1z1, in p.Z);
        Mul(ref u2, in qx, in z1z1);
        Mul(ref z1z1z1, in p.Z, in z1z1);
        Mul(ref s2, in qy, in z1z1z1);
        Sub(ref h, in u2, in p.X);
        Sub(ref rr, in s2, in p.Y);

        Fe hh = default;
        Fe hhh = default;
        Fe v = default;
        Square(ref hh, in h);
        Mul(ref hhh, in h, in hh);
        Mul(ref v, in p.X, in hh);

        Fe r2 = default;
        Fe twoV = default;
        Fe x3 = default;
        Square(ref r2, in rr);
        Add(ref twoV, in v, in v);
        Sub(ref x3, in r2, in hhh);
        Sub(ref x3, in x3, in twoV);

        Fe y3 = default;
        Fe t0 = default;
        Sub(ref t0, in v, in x3);
        Mul(ref y3, in rr, in t0);
        Mul(ref t0, in p.Y, in hhh);
        Sub(ref y3, in y3, in t0);

        Fe z3 = default;
        Mul(ref z3, in p.Z, in h);

        Jac generic = new() { X = x3, Y = y3, Z = z3 };
        PointDouble(in p, out Jac dbl);
        Jac infinity = new() { X = MontOne, Y = MontOne, Z = default };
        Jac qPoint = new() { X = qx, Y = qy, Z = MontOne };

        ulong maskZ0 = IsZeroMask(in p.Z);
        ulong maskH0 = IsZeroMask(in h);
        ulong maskR0 = IsZeroMask(in rr);

        Jac result = generic;
        Jac h0Candidate = dbl;
        ConditionalMove(ref h0Candidate, in infinity, maskH0 & ~maskR0);
        ConditionalMove(ref result, in h0Candidate, maskH0);
        ConditionalMove(ref result, in qPoint, maskZ0);
        r = result;
    }

    private static void ToAffine(in Jac p, out Fe x, out Fe y)
    {
        Fe zInv = Inverse(in p.Z);
        Fe zInv2 = default;
        Fe zInv3 = default;
        Square(ref zInv2, in zInv);
        Mul(ref zInv3, in zInv2, in zInv);
        Fe ax = default;
        Fe ay = default;
        Mul(ref ax, in p.X, in zInv2);
        Mul(ref ay, in p.Y, in zInv3);
        x = ax;
        y = ay;
    }

    private static Fe Inverse(in Fe value)
    {
        // Addition chain for value^(p-2), p-2 = 0xFFFFFFFF00000001000000000000000000000000FFFFFFFFFFFFFFFFFFFFFFFD.
        Fe x1 = value;
        Fe x2 = default;
        Square(ref x2, in x1);
        Fe x3 = default;
        Mul(ref x3, in x2, in x1);

        Fe t = x3;
        SquareN(ref t, 2);
        Fe v4 = default;
        Mul(ref v4, in t, in x3);

        t = v4;
        SquareN(ref t, 4);
        Fe v8 = default;
        Mul(ref v8, in t, in v4);

        t = v8;
        SquareN(ref t, 8);
        Fe v16 = default;
        Mul(ref v16, in t, in v8);

        t = v16;
        SquareN(ref t, 16);
        Fe v32 = default;
        Mul(ref v32, in t, in v16);

        Fe x6 = default;
        Square(ref x6, in x3);
        Fe x12 = default;
        Square(ref x12, in x6);
        Fe x13 = default;
        Mul(ref x13, in x12, in x1);

        Fe xfd = v4;
        for (int i = 0; i < 6; i++)
        {
            SquareN(ref xfd, 4);
            Fe m = default;
            Mul(ref m, in xfd, in v4);
            xfd = m;
        }

        SquareN(ref xfd, 4);
        {
            Fe m = default;
            Mul(ref m, in xfd, in x13);
            xfd = m;
        }

        Fe e = v32;
        SquareN(ref e, 32);
        {
            Fe m = default;
            Mul(ref m, in e, in x1);
            e = m;
        }

        SquareN(ref e, 32);
        SquareN(ref e, 32);
        SquareN(ref e, 32);
        SquareN(ref e, 32);
        {
            Fe m = default;
            Mul(ref m, in e, in v32);
            e = m;
        }

        SquareN(ref e, 32);
        {
            Fe m = default;
            Mul(ref m, in e, in v32);
            e = m;
        }

        SquareN(ref e, 32);
        {
            Fe m = default;
            Mul(ref m, in e, in xfd);
            e = m;
        }

        return e;
    }

    private static void SquareN(ref Fe value, int count)
    {
        for (int i = 0; i < count; i++)
        {
            Square(ref value, in value);
        }
    }

    // ---- Field arithmetic (Montgomery form, 4 x 64-bit limbs) ----

    private struct Fe
    {
        internal ulong L0;
        internal ulong L1;
        internal ulong L2;
        internal ulong L3;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Add(ref Fe result, in Fe left, in Fe right)
    {
        UInt128 sum = (UInt128)left.L0 + right.L0;
        ulong l0 = (ulong)sum;
        ulong carry = (ulong)(sum >> 64);
        sum = (UInt128)left.L1 + right.L1 + carry;
        ulong l1 = (ulong)sum;
        carry = (ulong)(sum >> 64);
        sum = (UInt128)left.L2 + right.L2 + carry;
        ulong l2 = (ulong)sum;
        carry = (ulong)(sum >> 64);
        sum = (UInt128)left.L3 + right.L3 + carry;
        ulong l3 = (ulong)sum;
        carry = (ulong)(sum >> 64);

        // Subtract p if the result is >= p.
        ulong s0 = l0 - P0;
        ulong b0 = l0 < P0 ? 1UL : 0UL;
        ulong s1 = l1 - P1 - b0;
        ulong b1 = (l1 < P1) || (b0 != 0 && l1 == P1) ? 1UL : 0UL;
        ulong s2 = l2 - P2 - b1;
        ulong b2 = (l2 < P2) || (b1 != 0 && l2 == P2) ? 1UL : 0UL;
        ulong s3 = l3 - P3 - b2;
        ulong b3 = (l3 < P3) || (b2 != 0 && l3 == P3) ? 1UL : 0UL;

        ulong mask = 0UL - (carry | (b3 ^ 1UL));
        result.L0 = (l0 & ~mask) | (s0 & mask);
        result.L1 = (l1 & ~mask) | (s1 & mask);
        result.L2 = (l2 & ~mask) | (s2 & mask);
        result.L3 = (l3 & ~mask) | (s3 & mask);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Sub(ref Fe result, in Fe left, in Fe right)
    {
        ulong l0 = left.L0 - right.L0;
        ulong b0 = left.L0 < right.L0 ? 1UL : 0UL;
        ulong l1 = left.L1 - right.L1 - b0;
        ulong b1 = (left.L1 < right.L1) || (b0 != 0 && left.L1 == right.L1) ? 1UL : 0UL;
        ulong l2 = left.L2 - right.L2 - b1;
        ulong b2 = (left.L2 < right.L2) || (b1 != 0 && left.L2 == right.L2) ? 1UL : 0UL;
        ulong l3 = left.L3 - right.L3 - b2;
        ulong b3 = (left.L3 < right.L3) || (b2 != 0 && left.L3 == right.L3) ? 1UL : 0UL;

        // Add p if the result underflowed.
        ulong a0 = l0 + P0;
        ulong c0 = a0 < l0 ? 1UL : 0UL;
        ulong a1 = l1 + P1 + c0;
        ulong c1 = (a1 < l1) || (c0 != 0 && a1 == l1) ? 1UL : 0UL;
        ulong a2 = l2 + P2 + c1;
        ulong c2 = (a2 < l2) || (c1 != 0 && a2 == l2) ? 1UL : 0UL;
        ulong a3 = l3 + P3 + c2;

        ulong mask = 0UL - b3;
        result.L0 = (l0 & ~mask) | (a0 & mask);
        result.L1 = (l1 & ~mask) | (a1 & mask);
        result.L2 = (l2 & ~mask) | (a2 & mask);
        result.L3 = (l3 & ~mask) | (a3 & mask);
    }

    private static void Mul(ref Fe result, in Fe left, in Fe right)
    {
        ulong a0 = left.L0;
        ulong a1 = left.L1;
        ulong a2 = left.L2;
        ulong a3 = left.L3;
        ulong b0 = right.L0;
        ulong b1 = right.L1;
        ulong b2 = right.L2;
        ulong b3 = right.L3;

        UInt128 p = (UInt128)a0 * b0;
        ulong t0 = (ulong)p;
        ulong c = (ulong)(p >> 64);
        p = (UInt128)a0 * b1 + c;
        ulong t1 = (ulong)p;
        c = (ulong)(p >> 64);
        p = (UInt128)a0 * b2 + c;
        ulong t2 = (ulong)p;
        c = (ulong)(p >> 64);
        p = (UInt128)a0 * b3 + c;
        ulong t3 = (ulong)p;
        ulong t4 = (ulong)(p >> 64);

        p = (UInt128)a1 * b0 + t1;
        t1 = (ulong)p;
        c = (ulong)(p >> 64);
        p = (UInt128)a1 * b1 + t2 + c;
        t2 = (ulong)p;
        c = (ulong)(p >> 64);
        p = (UInt128)a1 * b2 + t3 + c;
        t3 = (ulong)p;
        c = (ulong)(p >> 64);
        p = (UInt128)a1 * b3 + t4 + c;
        t4 = (ulong)p;
        ulong t5 = (ulong)(p >> 64);

        p = (UInt128)a2 * b0 + t2;
        t2 = (ulong)p;
        c = (ulong)(p >> 64);
        p = (UInt128)a2 * b1 + t3 + c;
        t3 = (ulong)p;
        c = (ulong)(p >> 64);
        p = (UInt128)a2 * b2 + t4 + c;
        t4 = (ulong)p;
        c = (ulong)(p >> 64);
        p = (UInt128)a2 * b3 + t5 + c;
        t5 = (ulong)p;
        ulong t6 = (ulong)(p >> 64);

        p = (UInt128)a3 * b0 + t3;
        t3 = (ulong)p;
        c = (ulong)(p >> 64);
        p = (UInt128)a3 * b1 + t4 + c;
        t4 = (ulong)p;
        c = (ulong)(p >> 64);
        p = (UInt128)a3 * b2 + t5 + c;
        t5 = (ulong)p;
        c = (ulong)(p >> 64);
        p = (UInt128)a3 * b3 + t6 + c;
        t6 = (ulong)p;
        ulong t7 = (ulong)(p >> 64);

        MontgomeryReduce(ref result, t0, t1, t2, t3, t4, t5, t6, t7, 0);
    }

    private static void Square(ref Fe result, in Fe value)
    {
        ulong a0 = value.L0;
        ulong a1 = value.L1;
        ulong a2 = value.L2;
        ulong a3 = value.L3;

        UInt128 p00 = (UInt128)a0 * a0;
        UInt128 p11 = (UInt128)a1 * a1;
        UInt128 p22 = (UInt128)a2 * a2;
        UInt128 p33 = (UInt128)a3 * a3;
        UInt128 p01 = (UInt128)a0 * a1;
        UInt128 p02 = (UInt128)a0 * a2;
        UInt128 p03 = (UInt128)a0 * a3;
        UInt128 p12 = (UInt128)a1 * a2;
        UInt128 p13 = (UInt128)a1 * a3;
        UInt128 p23 = (UInt128)a2 * a3;

        UInt128 col0 = (ulong)p00;
        UInt128 col1 = (UInt128)(ulong)(p00 >> 64) + ((UInt128)(ulong)p01 << 1);
        UInt128 col2 = ((UInt128)(ulong)(p01 >> 64) << 1) + (UInt128)(ulong)p11 + ((UInt128)(ulong)p02 << 1);
        UInt128 col3 = ((UInt128)(ulong)(p02 >> 64) << 1) + (UInt128)(ulong)(p11 >> 64) + ((UInt128)(ulong)p03 << 1) + ((UInt128)(ulong)p12 << 1);
        UInt128 col4 = ((UInt128)(ulong)(p03 >> 64) << 1) + ((UInt128)(ulong)(p12 >> 64) << 1) + ((UInt128)(ulong)p13 << 1) + (UInt128)(ulong)p22;
        UInt128 col5 = ((UInt128)(ulong)(p13 >> 64) << 1) + (UInt128)(ulong)(p22 >> 64) + ((UInt128)(ulong)p23 << 1);
        UInt128 col6 = ((UInt128)(ulong)(p23 >> 64) << 1) + (UInt128)(ulong)p33;
        UInt128 col7 = (UInt128)(ulong)(p33 >> 64);

        UInt128 s = col0;
        ulong t0 = (ulong)s;
        UInt128 carry = s >> 64;
        s = col1 + carry;
        ulong t1 = (ulong)s;
        carry = s >> 64;
        s = col2 + carry;
        ulong t2 = (ulong)s;
        carry = s >> 64;
        s = col3 + carry;
        ulong t3 = (ulong)s;
        carry = s >> 64;
        s = col4 + carry;
        ulong t4 = (ulong)s;
        carry = s >> 64;
        s = col5 + carry;
        ulong t5 = (ulong)s;
        carry = s >> 64;
        s = col6 + carry;
        ulong t6 = (ulong)s;
        carry = s >> 64;
        s = col7 + carry;
        ulong t7 = (ulong)s;
        ulong t8 = (ulong)(s >> 64);

        MontgomeryReduce(ref result, t0, t1, t2, t3, t4, t5, t6, t7, t8);
    }

    private static void Mul3(ref Fe result, in Fe value)
    {
        Fe twice = default;
        Add(ref twice, in value, in value);
        Fe total = default;
        Add(ref total, in twice, in value);
        result = total;
    }

    private static void MontgomeryReduce(ref Fe result, ulong t0, ulong t1, ulong t2, ulong t3, ulong t4, ulong t5, ulong t6, ulong t7, ulong t8)
    {
        // P = [2^64 - 1, 2^32 - 1, 0, 2^64 - 2^32 + 1] and NPrime = 1.
        {
            ulong k = t0;
            UInt128 s = ((UInt128)k << 32) + t1;
            t1 = (ulong)s;
            ulong carry = (ulong)(s >> 64);
            s = (UInt128)t2 + carry;
            t2 = (ulong)s;
            carry = (ulong)(s >> 64);
            s = (UInt128)k * P3 + t3 + carry;
            t3 = (ulong)s;
            carry = (ulong)(s >> 64);
            s = (UInt128)t4 + carry;
            t4 = (ulong)s;
            carry = (ulong)(s >> 64);
            s = (UInt128)t5 + carry;
            t5 = (ulong)s;
            carry = (ulong)(s >> 64);
            s = (UInt128)t6 + carry;
            t6 = (ulong)s;
            carry = (ulong)(s >> 64);
            s = (UInt128)t7 + carry;
            t7 = (ulong)s;
            carry = (ulong)(s >> 64);
            t8 += carry;
        }

        {
            ulong k = t1;
            UInt128 s = ((UInt128)k << 32) + t2;
            t2 = (ulong)s;
            ulong carry = (ulong)(s >> 64);
            s = (UInt128)t3 + carry;
            t3 = (ulong)s;
            carry = (ulong)(s >> 64);
            s = (UInt128)k * P3 + t4 + carry;
            t4 = (ulong)s;
            carry = (ulong)(s >> 64);
            s = (UInt128)t5 + carry;
            t5 = (ulong)s;
            carry = (ulong)(s >> 64);
            s = (UInt128)t6 + carry;
            t6 = (ulong)s;
            carry = (ulong)(s >> 64);
            s = (UInt128)t7 + carry;
            t7 = (ulong)s;
            carry = (ulong)(s >> 64);
            s = (UInt128)t8 + carry;
            t8 = (ulong)s;
        }

        {
            ulong k = t2;
            UInt128 s = ((UInt128)k << 32) + t3;
            t3 = (ulong)s;
            ulong carry = (ulong)(s >> 64);
            s = (UInt128)t4 + carry;
            t4 = (ulong)s;
            carry = (ulong)(s >> 64);
            s = (UInt128)k * P3 + t5 + carry;
            t5 = (ulong)s;
            carry = (ulong)(s >> 64);
            s = (UInt128)t6 + carry;
            t6 = (ulong)s;
            carry = (ulong)(s >> 64);
            s = (UInt128)t7 + carry;
            t7 = (ulong)s;
            carry = (ulong)(s >> 64);
            s = (UInt128)t8 + carry;
            t8 = (ulong)s;
        }

        {
            ulong k = t3;
            UInt128 s = ((UInt128)k << 32) + t4;
            t4 = (ulong)s;
            ulong carry = (ulong)(s >> 64);
            s = (UInt128)t5 + carry;
            t5 = (ulong)s;
            carry = (ulong)(s >> 64);
            s = (UInt128)k * P3 + t6 + carry;
            t6 = (ulong)s;
            carry = (ulong)(s >> 64);
            s = (UInt128)t7 + carry;
            t7 = (ulong)s;
            carry = (ulong)(s >> 64);
            s = (UInt128)t8 + carry;
            t8 = (ulong)s;
        }

        // The result is in t4..t7 with a possible carry in t8. Subtract p if >= p.
        ulong s0 = t4 - P0;
        ulong b0 = t4 < P0 ? 1UL : 0UL;
        ulong s1 = t5 - P1 - b0;
        ulong b1 = (t5 < P1) || (b0 != 0 && t5 == P1) ? 1UL : 0UL;
        ulong s2 = t6 - P2 - b1;
        ulong b2 = (t6 < P2) || (b1 != 0 && t6 == P2) ? 1UL : 0UL;
        ulong s3 = t7 - P3 - b2;
        ulong b3 = (t7 < P3) || (b2 != 0 && t7 == P3) ? 1UL : 0UL;

        ulong mask = 0UL - (t8 | (b3 ^ 1UL));
        result.L0 = (t4 & ~mask) | (s0 & mask);
        result.L1 = (t5 & ~mask) | (s1 & mask);
        result.L2 = (t6 & ~mask) | (s2 & mask);
        result.L3 = (t7 & ~mask) | (s3 & mask);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ConditionalMove(ref Fe target, in Fe source, ulong mask)
    {
        target.L0 ^= (target.L0 ^ source.L0) & mask;
        target.L1 ^= (target.L1 ^ source.L1) & mask;
        target.L2 ^= (target.L2 ^ source.L2) & mask;
        target.L3 ^= (target.L3 ^ source.L3) & mask;
    }

    private static void ConditionalMove(ref Jac target, in Jac source, ulong mask)
    {
        ConditionalMove(ref target.X, in source.X, mask);
        ConditionalMove(ref target.Y, in source.Y, mask);
        ConditionalMove(ref target.Z, in source.Z, mask);
    }

    private static ulong IsZeroMask(in Fe value)
    {
        ulong nonzero = value.L0 | value.L1 | value.L2 | value.L3;
        return 0UL - (ulong)(nonzero == 0 ? 1UL : 0UL);
    }

    private static bool IsZero(in Fe value)
    {
        return (value.L0 | value.L1 | value.L2 | value.L3) == 0;
    }

    private static bool Equals(in Fe left, in Fe right)
    {
        return (left.L0 ^ right.L0 | left.L1 ^ right.L1 | left.L2 ^ right.L2 | left.L3 ^ right.L3) == 0;
    }

    private static Fe FromBytes(ReadOnlySpan<byte> bytes)
    {
        ulong l0 = BinaryPrimitives.ReadUInt64BigEndian(bytes.Slice(24, 8));
        ulong l1 = BinaryPrimitives.ReadUInt64BigEndian(bytes.Slice(16, 8));
        ulong l2 = BinaryPrimitives.ReadUInt64BigEndian(bytes.Slice(8, 8));
        ulong l3 = BinaryPrimitives.ReadUInt64BigEndian(bytes.Slice(0, 8));

        // Convert to Montgomery form by multiplying by R2.
        Fe value = new() { L0 = l0, L1 = l1, L2 = l2, L3 = l3 };
        Fe r2 = new() { L0 = R2_0, L1 = R2_1, L2 = R2_2, L3 = R2_3 };
        Fe result = default;
        Mul(ref result, in value, in r2);
        return result;
    }

    private static void WriteField(Span<byte> destination, in Fe value)
    {
        // Convert from Montgomery form by Montgomery-multiplying by 1 (the plain value 1).
        Fe one = new() { L0 = 1, L1 = 0, L2 = 0, L3 = 0 };
        Fe result = default;
        Mul(ref result, in value, in one);

        BinaryPrimitives.WriteUInt64BigEndian(destination.Slice(0, 8), result.L3);
        BinaryPrimitives.WriteUInt64BigEndian(destination.Slice(8, 8), result.L2);
        BinaryPrimitives.WriteUInt64BigEndian(destination.Slice(16, 8), result.L1);
        BinaryPrimitives.WriteUInt64BigEndian(destination.Slice(24, 8), result.L0);
    }

    private static void WritePoint(Span<byte> destination, in Fe x, in Fe y)
    {
        destination[0] = 0x04;
        WriteField(destination.Slice(1, FieldSize), x);
        WriteField(destination.Slice(1 + FieldSize, FieldSize), y);
    }
}
