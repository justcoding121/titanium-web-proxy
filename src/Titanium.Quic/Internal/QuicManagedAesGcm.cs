using System;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Security.Cryptography;
using ArmAes = System.Runtime.Intrinsics.Arm.Aes;
using ArmAdvSimd = System.Runtime.Intrinsics.Arm.AdvSimd;
using X86Aes = System.Runtime.Intrinsics.X86.Aes;
using X86Pclmulqdq = System.Runtime.Intrinsics.X86.Pclmulqdq;
using X86Sse2 = System.Runtime.Intrinsics.X86.Sse2;

namespace Titanium.Quic;

/// <summary>
/// AES-128-GCM with a 96-bit nonce and a 128-bit tag, written on the hardware instructions: AES-NI and PCLMULQDQ on x86, and the AES and PMULL
/// instructions on Arm64. There is no call into a platform library, so a packet pays no per-call entry cost. The counter mode runs four blocks at a
/// time on <see cref="Vector128{T}"/> AES (AES-NI or AESE). GHASH multiplies with a three-product Karatsuba and a two-product reduction, and where the
/// CPU has them, <c>Pclmulqdq.V512</c> or <c>Pclmulqdq.V256</c> computes two to four of those products in one instruction. AES stays on <see cref="Vector128{T}"/>.
/// </summary>
/// <remarks>
/// Constant-time review. Every instruction that touches the key, the keystream, the hash key or the data is AESENC, AESENCLAST, AESKEYGENASSIST (x86),
/// AESE, AESMC (Arm), PCLMULQDQ, VPCLMULQDQ or PMULL, a fixed lane shuffle, a lane shift, an add of the public counter, or an XOR. All of them take the
/// same time for every operand. There is no table lookup and no branch or loop bound that depends on the key, the nonce or the data: the loops depend
/// on the lengths, which are public, and the choice of a 128-bit, 256-bit or 512-bit carry-less multiply is a CPU feature, fixed for the process. The
/// GHASH reduction multiplies by the public polynomial constant <c>0xC200000000000000</c>. The byte reversal and the counter-word reversal are fixed
/// shuffles, not secret-dependent lookups. On Arm the key schedule takes SubWord from AESE rather than from an S-box table. The tag is compared with
/// <see cref="CryptographicOperations.FixedTimeEquals"/>, and a packet that fails the tag has its plaintext cleared before the call returns, as
/// <see cref="AesGcm"/> does. The round keys and the hash key powers are secret, live in this object, and are cleared by <see cref="Dispose"/>.
/// </remarks>
internal sealed class QuicManagedAesGcm : IDisposable
{
    internal const int KeyLength = 16;

    internal const int NonceLength = 12;

    internal const int TagLength = 16;

    private const int Rounds = 10;

    private static readonly string[] OnValues = ["1", "true", "on", "yes"];
    private static readonly string[] OffValues = ["0", "false", "off", "no"];

    // The policy is decided once. A test may force it with UseForTest.
    private static bool? _enabled;

    private static bool? _forced;

    // Eleven round keys in the object, so a round does not chase a separate array.
    [InlineArray(11)]
    private struct RoundKeys
    {
        private Vector128<byte> _e0;
    }

    private RoundKeys _round;

    // Powers of the hash key in the byte-reflected form the multiply uses, h1 = H, h2 = H squared, up to h4.
    private Vector128<ulong> _h1;

    private Vector128<ulong> _h2;

    private Vector128<ulong> _h3;

    private Vector128<ulong> _h4;

    private bool _disposed;

    private QuicManagedAesGcm()
    {
    }

    /// <summary>True when the CPU has the instructions this class needs.</summary>
    internal static bool IsSupported =>
        (X86Aes.IsSupported && X86Pclmulqdq.IsSupported && X86Sse2.IsSupported)
        || (ArmAes.IsSupported && ArmAdvSimd.IsSupported);

    /// <summary>
    /// True when a new protector may use this class. The default is per platform: managed on Linux and on macOS, the platform <see cref="AesGcm"/> on
    /// Windows. <c>TITANIUM_MANAGED_AESGCM</c> overrides the default in both directions: 1, true, on or yes forces the managed cipher, 0, false, off or
    /// no forces the platform one, and unset, empty or any other value keeps the platform default. FIPS mode and the missing instructions are hard
    /// gates the switch and the default cannot override. FIPS is checked first.
    /// </summary>
    internal static bool Enabled
    {
        get
        {
            if (_forced is bool forced)
            {
                return forced && IsSupported;
            }

            return _enabled ??= PolicyAllows(IsSupported, Environment.GetEnvironmentVariable("TITANIUM_MANAGED_AESGCM"), Titanium.Tls.FipsEnvironment.IsEnabled(), ManagedByDefault);
        }
    }

    /// <summary>The per-platform default, computed in this one place: managed on Linux and macOS. Windows defaults to the platform cipher.</summary>
    internal static bool ManagedByDefault => OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();

    /// <summary>
    /// The decision, on its own, so a test can ask it about a switch value, a FIPS state and a platform default without changing the machine.
    /// <paramref name="managedByDefault"/> is the platform's default when the switch is unset or not recognised; the caller supplies it.
    /// </summary>
    internal static bool PolicyAllows(bool supported, string? switchValue, bool fipsEnabled, bool managedByDefault)
    {
        // FIPS comes first and is hard: the validated platform library is used on every OS, whatever the platform default or the switch says.
        if (fipsEnabled)
        {
            return false;
        }

        // The instructions are a hard gate too.
        if (!supported)
        {
            return false;
        }

        if (switchValue is not null)
        {
            string trimmed = switchValue.Trim();
            for (int i = 0; i < OnValues.Length; i++)
            {
                if (string.Equals(trimmed, OnValues[i], StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            for (int i = 0; i < OffValues.Length; i++)
            {
                if (string.Equals(trimmed, OffValues[i], StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
        }

        return managedByDefault;
    }
    /// <summary>Test hook. Forces the policy on or off, or back to the real decision with null. Protectors made afterwards follow it.</summary>
    internal static void UseForTest(bool? enabled) => _forced = enabled;

    /// <summary>Returns null when the policy or the CPU says to use the platform cipher, or the key is not 16 bytes.</summary>
    internal static QuicManagedAesGcm? TryCreate(ReadOnlySpan<byte> key)
    {
        if (key.Length != KeyLength || !Enabled)
        {
            return null;
        }

        return Create(key);
    }

    /// <summary>Builds the cipher without asking the policy. The caller has checked <see cref="IsSupported"/>.</summary>
    internal static QuicManagedAesGcm Create(ReadOnlySpan<byte> key)
    {
        if (key.Length != KeyLength)
        {
            throw new ArgumentException("AES-128-GCM uses a 16-byte key.", nameof(key));
        }

        if (!IsSupported)
        {
            throw new PlatformNotSupportedException();
        }

        var gcm = new QuicManagedAesGcm();
        gcm.Expand(key);
        Vector128<byte> zero = gcm.EncryptBlock(Vector128<byte>.Zero);
        gcm._h1 = Reflect(zero).AsUInt64();
        gcm._h2 = Multiply(gcm._h1, gcm._h1);
        gcm._h3 = Multiply(gcm._h2, gcm._h1);
        gcm._h4 = Multiply(gcm._h3, gcm._h1);
        return gcm;
    }

    /// <summary>Encrypts <paramref name="plaintext"/> into <paramref name="ciphertext"/> (the same length) and writes the 16-byte tag.</summary>
    internal void Encrypt(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> plaintext, Span<byte> ciphertext, Span<byte> tag, ReadOnlySpan<byte> associatedData)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Check(nonce, plaintext.Length, ciphertext.Length, tag.Length);
        Crypt(encrypt: true, nonce, plaintext, ciphertext, tag, associatedData);
    }

    /// <summary>
    /// Decrypts <paramref name="ciphertext"/> into <paramref name="plaintext"/> and returns true when the tag is right. On a wrong tag the plaintext is
    /// cleared and the result is false. The two buffers may be the same buffer or not overlap at all.
    /// </summary>
    [SkipLocalsInit]
    internal bool Decrypt(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> tag, Span<byte> plaintext, ReadOnlySpan<byte> associatedData)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Check(nonce, ciphertext.Length, plaintext.Length, tag.Length);
        Span<byte> computed = stackalloc byte[TagLength];
        Crypt(encrypt: false, nonce, ciphertext, plaintext, computed, associatedData);
        bool ok = CryptographicOperations.FixedTimeEquals(computed, tag);
        if (!ok)
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }

        return ok;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref _round[0], Rounds + 1)));
        _h1 = default;
        _h2 = default;
        _h3 = default;
        _h4 = default;
    }

    private static void Check(ReadOnlySpan<byte> nonce, int inputLength, int outputLength, int tagLength)
    {
        if (nonce.Length != NonceLength)
        {
            throw new ArgumentException("The nonce must be 12 bytes.", nameof(nonce));
        }

        if (inputLength != outputLength)
        {
            throw new ArgumentException("The input and output must be the same length.");
        }

        if (tagLength != TagLength)
        {
            throw new ArgumentException("The tag must be 16 bytes.");
        }
    }

    /// <summary>
    /// The 256-bit and 512-bit GHASH products must equal the scalar product. A test calls this on every CPU that has the wide instructions. A CPU
    /// without them returns without comparing, and the scalar path is what the NIST and Wycheproof tests run there.
    /// </summary>
    internal static void VerifyWideGhashMatchesScalar()
    {
        if (!X86Pclmulqdq.V256.IsSupported && !X86Pclmulqdq.V512.IsSupported)
        {
            return;
        }

        Vector128<ulong> a = Vector128.Create(0x0123456789abcdefUL, 0xfedcba9876543210UL);
        Vector128<ulong> b = Vector128.Create(0x0f1e2d3c4b5a6978UL, 0x8877665544332211UL);
        Vector128<ulong> c = Vector128.Create(0x1111222233334444UL, 0x5555666677778888UL);
        Vector128<ulong> d = Vector128.Create(0x9999aaaabbbbccccUL, 0xddddeeeeffff0000UL);
        Vector128<ulong> h0 = Vector128.Create(0x0101010101010101UL, 0x0202020202020202UL);
        Vector128<ulong> h1 = Vector128.Create(0x0303030303030303UL, 0x0404040404040404UL);
        Vector128<ulong> h2 = Vector128.Create(0x0505050505050505UL, 0x0606060606060606UL);
        Vector128<ulong> h3 = Vector128.Create(0x0707070707070707UL, 0x0808080808080808UL);
        Product(a, h0, out Vector128<ulong> lo, out Vector128<ulong> hi);
        Product(b, h1, out Vector128<ulong> lo1, out Vector128<ulong> hi1);
        Product(c, h2, out Vector128<ulong> lo2, out Vector128<ulong> hi2);
        Product(d, h3, out Vector128<ulong> lo3, out Vector128<ulong> hi3);
        lo ^= lo1 ^ lo2 ^ lo3;
        hi ^= hi1 ^ hi2 ^ hi3;

        if (X86Pclmulqdq.V256.IsSupported)
        {
            Karatsuba256(Vector256.Create(a, b), Vector256.Create(h0, h1), out Vector128<ulong> loA, out Vector128<ulong> hiA);
            Karatsuba256(Vector256.Create(c, d), Vector256.Create(h2, h3), out Vector128<ulong> loB, out Vector128<ulong> hiB);
            if ((loA ^ loB) != lo || (hiA ^ hiB) != hi)
            {
                throw new InvalidOperationException("The 256-bit GHASH product disagrees with the scalar product.");
            }
        }

        if (X86Pclmulqdq.V512.IsSupported)
        {
            Karatsuba512(Pack4(a, b, c, d), Pack4(h0, h1, h2, h3), out Vector128<ulong> loW, out Vector128<ulong> hiW);
            if (loW != lo || hiW != hi)
            {
                throw new InvalidOperationException("The 512-bit GHASH product disagrees with the scalar product.");
            }
        }
    }

    // One pass: counter mode and GHASH over the ciphertext together. The tag is E(J0) xor GHASH, with J0 = nonce || 1.
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Crypt(bool encrypt, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> input, Span<byte> output, Span<byte> tag, ReadOnlySpan<byte> associatedData)
    {
        // Counter 1 is the tag mask. The data counters start at 2. The counter word is little endian so a vector add increments it.
        Vector128<byte> ctr = CounterLe(nonce, 1);
        Vector128<byte> mask = EncryptBlock(CounterBe(ctr));
        ctr = AddCounter(ctr, 1);
        Vector128<ulong> y = Vector128<ulong>.Zero;

        // Associated data, a block at a time, the last padded with zeros.
        int aadAt = 0;
        while (associatedData.Length - aadAt >= 16)
        {
            y = Multiply(y ^ Reflect(Vector128.Create<byte>(associatedData.Slice(aadAt, 16))).AsUInt64(), _h1);
            aadAt += 16;
        }

        if (associatedData.Length > aadAt)
        {
            Span<byte> pad = stackalloc byte[16];
            associatedData[aadAt..].CopyTo(pad);
            pad[(associatedData.Length - aadAt)..].Clear();
            y = Multiply(y ^ Reflect(Vector128.Create<byte>(pad)).AsUInt64(), _h1);
        }

        int length = input.Length;
        ref readonly byte src = ref MemoryMarshal.GetReference(input);
        ref byte dst = ref MemoryMarshal.GetReference(output);
        int at = encrypt ? BulkEncrypt(in src, ref dst, length, ref ctr, ref y) : BulkDecrypt(in src, ref dst, length, ref ctr, ref y);
        while (length - at >= 16)
        {
            Vector128<byte> k = EncryptBlock(CounterBe(ctr));
            ctr = AddCounter(ctr, 1);
            Vector128<byte> i = Vector128.LoadUnsafe(in src, (nuint)at);
            Vector128<byte> o = i ^ k;
            o.StoreUnsafe(ref dst, (nuint)at);
            Vector128<byte> c = encrypt ? o : i;
            y = Multiply(y ^ Reflect(c).AsUInt64(), _h1);
            at += 16;
        }

        int rest = length - at;
        if (rest > 0)
        {
            // The last partial block goes through a zero-padded copy. The input is read before the output is written, so the two may be one buffer.
            Span<byte> padded = stackalloc byte[16];
            input.Slice(at, rest).CopyTo(padded);
            padded[rest..].Clear();
            Vector128<byte> i = Vector128.Create<byte>(padded);
            Vector128<byte> o = i ^ EncryptBlock(CounterBe(ctr));
            o.CopyTo(padded);
            padded[..rest].CopyTo(output.Slice(at, rest));
            padded[rest..].Clear();

            // The ciphertext block is the output when encrypting and the input when decrypting, zero padded either way.
            Vector128<byte> block = encrypt ? Vector128.Create<byte>(padded) : i;
            y = Multiply(y ^ Reflect(block).AsUInt64(), _h1);
        }

        // The length block: the bit lengths of the associated data and the ciphertext, each as 64 bits, big endian.
        Span<byte> lengths = stackalloc byte[16];
        BinaryPrimitives.WriteUInt64BigEndian(lengths, (ulong)associatedData.Length * 8);
        BinaryPrimitives.WriteUInt64BigEndian(lengths[8..], (ulong)length * 8);
        y = Multiply(y ^ Reflect(Vector128.Create<byte>(lengths)).AsUInt64(), _h1);
        Vector128<byte> result = Reflect(y.AsByte()) ^ mask;
        result.CopyTo(tag);
    }

    // Kept out of Crypt on purpose. Inlining this loop into Crypt pulls the associated-data and tag code into the same method, and that is the shape
    // that stops EncryptBlocks, the product and the reduction from inlining. With the helpers out of line a 1440-byte open was about ten times slower.
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private int BulkEncrypt(in byte src, ref byte dst, int length, ref Vector128<byte> ctrRef, ref Vector128<ulong> yRef)
    {
        Vector128<byte> ctr = ctrRef;
        Vector128<ulong> y = yRef;
        int at = 0;
        while (length - at >= 64)
        {
            Vector128<byte> k0 = CounterBe(ctr);
            Vector128<byte> k1 = CounterBe(AddCounter(ctr, 1));
            Vector128<byte> k2 = CounterBe(AddCounter(ctr, 2));
            Vector128<byte> k3 = CounterBe(AddCounter(ctr, 3));
            ctr = AddCounter(ctr, 4);
            EncryptBlocks(ref k0, ref k1, ref k2, ref k3);
            Vector128<byte> i0 = Vector128.LoadUnsafe(in src, (nuint)at);
            Vector128<byte> i1 = Vector128.LoadUnsafe(in src, (nuint)(at + 16));
            Vector128<byte> i2 = Vector128.LoadUnsafe(in src, (nuint)(at + 32));
            Vector128<byte> i3 = Vector128.LoadUnsafe(in src, (nuint)(at + 48));
            Vector128<byte> o0 = i0 ^ k0;
            Vector128<byte> o1 = i1 ^ k1;
            Vector128<byte> o2 = i2 ^ k2;
            Vector128<byte> o3 = i3 ^ k3;
            o0.StoreUnsafe(ref dst, (nuint)at);
            o1.StoreUnsafe(ref dst, (nuint)(at + 16));
            o2.StoreUnsafe(ref dst, (nuint)(at + 32));
            o3.StoreUnsafe(ref dst, (nuint)(at + 48));
            ProductFour(y ^ Reflect(o0).AsUInt64(), Reflect(o1).AsUInt64(), Reflect(o2).AsUInt64(), Reflect(o3).AsUInt64(), out Vector128<ulong> lo, out Vector128<ulong> hi);
            y = Reduce(lo, hi);
            at += 64;
        }

        yRef = y;
        ctrRef = ctr;
        return at;
    }

    // Decrypt can hash the ciphertext before the keystream exists. The products are issued first, the AES rounds run while those multiplies are in
    // flight, and the reduction consumes the products afterwards. NoInlining for the same reason as <see cref="BulkEncrypt"/>.
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private int BulkDecrypt(in byte src, ref byte dst, int length, ref Vector128<byte> ctrRef, ref Vector128<ulong> yRef)
    {
        Vector128<byte> ctr = ctrRef;
        Vector128<ulong> y = yRef;
        int at = 0;
        while (length - at >= 64)
        {
            Vector128<byte> i0 = Vector128.LoadUnsafe(in src, (nuint)at);
            Vector128<byte> i1 = Vector128.LoadUnsafe(in src, (nuint)(at + 16));
            Vector128<byte> i2 = Vector128.LoadUnsafe(in src, (nuint)(at + 32));
            Vector128<byte> i3 = Vector128.LoadUnsafe(in src, (nuint)(at + 48));
            ProductFour(y ^ Reflect(i0).AsUInt64(), Reflect(i1).AsUInt64(), Reflect(i2).AsUInt64(), Reflect(i3).AsUInt64(), out Vector128<ulong> lo, out Vector128<ulong> hi);

            Vector128<byte> k0 = CounterBe(ctr);
            Vector128<byte> k1 = CounterBe(AddCounter(ctr, 1));
            Vector128<byte> k2 = CounterBe(AddCounter(ctr, 2));
            Vector128<byte> k3 = CounterBe(AddCounter(ctr, 3));
            ctr = AddCounter(ctr, 4);
            EncryptBlocks(ref k0, ref k1, ref k2, ref k3);
            y = Reduce(lo, hi);
            (i0 ^ k0).StoreUnsafe(ref dst, (nuint)at);
            (i1 ^ k1).StoreUnsafe(ref dst, (nuint)(at + 16));
            (i2 ^ k2).StoreUnsafe(ref dst, (nuint)(at + 32));
            (i3 ^ k3).StoreUnsafe(ref dst, (nuint)(at + 48));
            at += 64;
        }

        yRef = y;
        ctrRef = ctr;
        return at;
    }

    // Nonce in bytes 0 to 11, and the 32-bit counter little endian in bytes 12 to 15, so a vector add increments it.
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> CounterLe(ReadOnlySpan<byte> nonce, uint counter)
    {
        Span<byte> iv = stackalloc byte[16];
        nonce.CopyTo(iv);
        BinaryPrimitives.WriteUInt32LittleEndian(iv.Slice(12, 4), counter);
        return Vector128.Create<byte>(iv);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> AddCounter(Vector128<byte> littleEndianCounter, uint delta) =>
        (littleEndianCounter.AsUInt32() + Vector128.Create(0u, 0u, 0u, delta)).AsByte();

    // The AES input wants the counter big endian. Only the last four bytes move.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> CounterBe(Vector128<byte> littleEndianCounter) =>
        Vector128.Shuffle(littleEndianCounter, Vector128.Create((byte)0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 15, 14, 13, 12));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Reflect(Vector128<byte> value) =>
        Vector128.Shuffle(value, Vector128.Create((byte)15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1, 0));

    // ((y ^ x0) * h4) ^ (x1 * h3) ^ (x2 * h2) ^ (x3 * h1), as the unreduced 256-bit sum. The products add before the reduction because both are linear.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ProductFour(Vector128<ulong> x0, Vector128<ulong> x1, Vector128<ulong> x2, Vector128<ulong> x3, out Vector128<ulong> lo, out Vector128<ulong> hi)
    {
        // V256 is the hot width. On Zen 4 the 512-bit product lowers to two 256-bit multiplies plus a spill of both
        // vectors on every 64-byte chunk, and that measured slower than two native 256-bit products. V512 stays available
        // for the agreement test and for a CPU that has it without the 256-bit form.
        if (X86Pclmulqdq.V256.IsSupported)
        {
            Karatsuba256(Vector256.Create(x0, x1), Vector256.Create(_h4, _h3), out Vector128<ulong> loA, out Vector128<ulong> hiA);
            Karatsuba256(Vector256.Create(x2, x3), Vector256.Create(_h2, _h1), out Vector128<ulong> loB, out Vector128<ulong> hiB);
            lo = loA ^ loB;
            hi = hiA ^ hiB;
            return;
        }

        if (X86Pclmulqdq.V512.IsSupported)
        {
            Karatsuba512(Pack4(x0, x1, x2, x3), Pack4(_h4, _h3, _h2, _h1), out lo, out hi);
            return;
        }

        Product(x0, _h4, out lo, out hi);
        Product(x1, _h3, out Vector128<ulong> lo1, out Vector128<ulong> hi1);
        Product(x2, _h2, out Vector128<ulong> lo2, out Vector128<ulong> hi2);
        Product(x3, _h1, out Vector128<ulong> lo3, out Vector128<ulong> hi3);
        lo ^= lo1 ^ lo2 ^ lo3;
        hi ^= hi1 ^ hi2 ^ hi3;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> Multiply(Vector128<ulong> a, Vector128<ulong> b)
    {
        Product(a, b, out Vector128<ulong> lo, out Vector128<ulong> hi);
        return Reduce(lo, hi);
    }

    // Karatsuba: three carry-less products instead of four. The middle one is (a0 ^ a1) * (b0 ^ b1), and cancelling the two squares leaves the cross terms.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Product(Vector128<ulong> a, Vector128<ulong> b, out Vector128<ulong> lo, out Vector128<ulong> hi)
    {
        Vector128<ulong> low = Clmul(a, b, 0x00);
        Vector128<ulong> high = Clmul(a, b, 0x11);
        Vector128<ulong> mid = Clmul(a ^ SwapHalves(a), b ^ SwapHalves(b), 0x11) ^ low ^ high;
        lo = low ^ ShiftBytesLeft8(mid);
        hi = high ^ ShiftBytesRight8(mid);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Karatsuba256(Vector256<ulong> a, Vector256<ulong> b, out Vector128<ulong> lo, out Vector128<ulong> hi)
    {
        Vector256<ulong> low = X86Pclmulqdq.V256.CarrylessMultiply(a, b, 0x00);
        Vector256<ulong> high = X86Pclmulqdq.V256.CarrylessMultiply(a, b, 0x11);
        Vector256<ulong> swap = Vector256.Create(1UL, 0UL, 3UL, 2UL);
        Vector256<ulong> mid = X86Pclmulqdq.V256.CarrylessMultiply(a ^ Vector256.Shuffle(a, swap), b ^ Vector256.Shuffle(b, swap), 0x11) ^ low ^ high;
        Vector128<ulong> low128 = low.GetLower() ^ low.GetUpper();
        Vector128<ulong> high128 = high.GetLower() ^ high.GetUpper();
        Vector128<ulong> mid128 = mid.GetLower() ^ mid.GetUpper();
        lo = low128 ^ ShiftBytesLeft8(mid128);
        hi = high128 ^ ShiftBytesRight8(mid128);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<ulong> Pack4(Vector128<ulong> a, Vector128<ulong> b, Vector128<ulong> c, Vector128<ulong> d) =>
        Vector512.Create(Vector256.Create(a, b), Vector256.Create(c, d));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Karatsuba512(Vector512<ulong> a, Vector512<ulong> b, out Vector128<ulong> lo, out Vector128<ulong> hi)
    {
        Vector512<ulong> low = X86Pclmulqdq.V512.CarrylessMultiply(a, b, 0x00);
        Vector512<ulong> high = X86Pclmulqdq.V512.CarrylessMultiply(a, b, 0x11);
        Vector512<ulong> swap = Vector512.Create(1UL, 0UL, 3UL, 2UL, 5UL, 4UL, 7UL, 6UL);
        Vector512<ulong> mid = X86Pclmulqdq.V512.CarrylessMultiply(a ^ Vector512.Shuffle(a, swap), b ^ Vector512.Shuffle(b, swap), 0x11) ^ low ^ high;
        Vector128<ulong> low128 = XorLanes(low);
        Vector128<ulong> high128 = XorLanes(high);
        Vector128<ulong> mid128 = XorLanes(mid);
        lo = low128 ^ ShiftBytesLeft8(mid128);
        hi = high128 ^ ShiftBytesRight8(mid128);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> XorLanes(Vector512<ulong> value)
    {
        Vector256<ulong> folded = value.GetLower() ^ value.GetUpper();
        return folded.GetLower() ^ folded.GetUpper();
    }

    // Byte-reflected inputs: shift the 256-bit product left one bit, then Gueron-Kounavis, two multiplies by 0xC200000000000000.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> Reduce(Vector128<ulong> lo, Vector128<ulong> hi)
    {
        ShiftLeftOne(ref lo, ref hi);
        Vector128<ulong> poly = Vector128.Create(0xC200000000000000UL, 0UL);
        lo = SwapHalves(lo) ^ Clmul(lo, poly, 0x00);
        lo = SwapHalves(lo) ^ Clmul(lo, poly, 0x00);
        return hi ^ lo;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ShiftLeftOne(ref Vector128<ulong> lo, ref Vector128<ulong> hi)
    {
        Vector128<uint> a = lo.AsUInt32();
        Vector128<uint> b = hi.AsUInt32();
        Vector128<uint> carryLo = Vector128.ShiftRightLogical(a, 31);
        Vector128<uint> carryHi = Vector128.ShiftRightLogical(b, 31);
        a = Vector128.ShiftLeft(a, 1);
        b = Vector128.ShiftLeft(b, 1);
        Vector128<uint> carryAcross = ShiftBytesRight12(carryLo.AsUInt64()).AsUInt32();
        carryHi = ShiftBytesLeft4(carryHi.AsUInt64()).AsUInt32();
        carryLo = ShiftBytesLeft4(carryLo.AsUInt64()).AsUInt32();
        a |= carryLo;
        b |= carryHi | carryAcross;
        lo = a.AsUInt64();
        hi = b.AsUInt64();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> SwapHalves(Vector128<ulong> value)
    {
        if (X86Sse2.IsSupported)
        {
            return X86Sse2.Shuffle(value.AsInt32(), 0x4E).AsUInt64();
        }

        return Vector128.Create(value.GetUpper(), value.GetLower());
    }

    // Lane shifts by whole bytes. _mm_slli_si128 moves bytes toward the high addresses, _mm_srli_si128 toward the low ones.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> ShiftBytesLeft4(Vector128<ulong> value) =>
        X86Sse2.IsSupported
            ? X86Sse2.ShiftLeftLogical128BitLane(value, 4)
            : ArmAdvSimd.ExtractVector128(Vector128<byte>.Zero, value.AsByte(), 12).AsUInt64();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> ShiftBytesLeft8(Vector128<ulong> value) =>
        X86Sse2.IsSupported
            ? X86Sse2.ShiftLeftLogical128BitLane(value, 8)
            : ArmAdvSimd.ExtractVector128(Vector128<byte>.Zero, value.AsByte(), 8).AsUInt64();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> ShiftBytesRight8(Vector128<ulong> value) =>
        X86Sse2.IsSupported
            ? X86Sse2.ShiftRightLogical128BitLane(value, 8)
            : ArmAdvSimd.ExtractVector128(value.AsByte(), Vector128<byte>.Zero, 8).AsUInt64();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> ShiftBytesRight12(Vector128<ulong> value) =>
        X86Sse2.IsSupported
            ? X86Sse2.ShiftRightLogical128BitLane(value, 12)
            : ArmAdvSimd.ExtractVector128(value.AsByte(), Vector128<byte>.Zero, 12).AsUInt64();

    // PCLMULQDQ's selector: bit 0 picks the low or high quadword of the first operand, bit 4 that of the second.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> Clmul(Vector128<ulong> a, Vector128<ulong> b, [ConstantExpected] byte selector)
    {
        if (X86Pclmulqdq.IsSupported)
        {
            return X86Pclmulqdq.CarrylessMultiply(a, b, selector);
        }

        return selector switch
        {
            0x00 => ArmAes.PolynomialMultiplyWideningLower(a.GetLower(), b.GetLower()),
            0x10 => ArmAes.PolynomialMultiplyWideningLower(a.GetLower(), b.GetUpper()),
            0x01 => ArmAes.PolynomialMultiplyWideningLower(a.GetUpper(), b.GetLower()),
            _ => ArmAes.PolynomialMultiplyWideningUpper(a, b),
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Vector128<byte> EncryptBlock(Vector128<byte> state)
    {
        ref Vector128<byte> keys = ref _round[0];
        if (X86Aes.IsSupported)
        {
            state ^= keys;
            for (int i = 1; i < Rounds; i++)
            {
                state = X86Aes.Encrypt(state, Unsafe.Add(ref keys, i));
            }

            return X86Aes.EncryptLast(state, Unsafe.Add(ref keys, Rounds));
        }

        for (int i = 0; i < Rounds - 1; i++)
        {
            state = ArmAes.MixColumns(ArmAes.Encrypt(state, Unsafe.Add(ref keys, i)));
        }

        state = ArmAes.Encrypt(state, Unsafe.Add(ref keys, Rounds - 1));
        return state ^ Unsafe.Add(ref keys, Rounds);
    }

    // Four independent blocks through the rounds together, so the instruction latency of one overlaps the others.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EncryptBlocks(ref Vector128<byte> a, ref Vector128<byte> b, ref Vector128<byte> c, ref Vector128<byte> d)
    {
        ref Vector128<byte> keys = ref _round[0];
        Vector128<byte> s0 = a;
        Vector128<byte> s1 = b;
        Vector128<byte> s2 = c;
        Vector128<byte> s3 = d;
        if (X86Aes.IsSupported)
        {
            Vector128<byte> k = keys;
            s0 ^= k;
            s1 ^= k;
            s2 ^= k;
            s3 ^= k;
            for (int i = 1; i < Rounds; i++)
            {
                k = Unsafe.Add(ref keys, i);
                s0 = X86Aes.Encrypt(s0, k);
                s1 = X86Aes.Encrypt(s1, k);
                s2 = X86Aes.Encrypt(s2, k);
                s3 = X86Aes.Encrypt(s3, k);
            }

            k = Unsafe.Add(ref keys, Rounds);
            a = X86Aes.EncryptLast(s0, k);
            b = X86Aes.EncryptLast(s1, k);
            c = X86Aes.EncryptLast(s2, k);
            d = X86Aes.EncryptLast(s3, k);
            return;
        }

        for (int i = 0; i < Rounds - 1; i++)
        {
            Vector128<byte> round = Unsafe.Add(ref keys, i);
            s0 = ArmAes.MixColumns(ArmAes.Encrypt(s0, round));
            s1 = ArmAes.MixColumns(ArmAes.Encrypt(s1, round));
            s2 = ArmAes.MixColumns(ArmAes.Encrypt(s2, round));
            s3 = ArmAes.MixColumns(ArmAes.Encrypt(s3, round));
        }

        Vector128<byte> penultimate = Unsafe.Add(ref keys, Rounds - 1);
        Vector128<byte> last = Unsafe.Add(ref keys, Rounds);
        a = ArmAes.Encrypt(s0, penultimate) ^ last;
        b = ArmAes.Encrypt(s1, penultimate) ^ last;
        c = ArmAes.Encrypt(s2, penultimate) ^ last;
        d = ArmAes.Encrypt(s3, penultimate) ^ last;
    }

    private void Expand(ReadOnlySpan<byte> key)
    {
        if (X86Aes.IsSupported)
        {
            Vector128<byte> current = Vector128.Create<byte>(key);
            _round[0] = current;
            current = ExpandStep(current, X86Aes.KeygenAssist(current, 0x01));
            _round[1] = current;
            current = ExpandStep(current, X86Aes.KeygenAssist(current, 0x02));
            _round[2] = current;
            current = ExpandStep(current, X86Aes.KeygenAssist(current, 0x04));
            _round[3] = current;
            current = ExpandStep(current, X86Aes.KeygenAssist(current, 0x08));
            _round[4] = current;
            current = ExpandStep(current, X86Aes.KeygenAssist(current, 0x10));
            _round[5] = current;
            current = ExpandStep(current, X86Aes.KeygenAssist(current, 0x20));
            _round[6] = current;
            current = ExpandStep(current, X86Aes.KeygenAssist(current, 0x40));
            _round[7] = current;
            current = ExpandStep(current, X86Aes.KeygenAssist(current, 0x80));
            _round[8] = current;
            current = ExpandStep(current, X86Aes.KeygenAssist(current, 0x1B));
            _round[9] = current;
            current = ExpandStep(current, X86Aes.KeygenAssist(current, 0x36));
            _round[10] = current;
            return;
        }

        // Arm has no key-generation assist. One schedule, shared with header protection.
        WriteArmRoundKeys(key, MemoryMarshal.CreateSpan(ref _round[0], Rounds + 1));
    }

    /// <summary>
    /// AES-128 round keys on Arm. SubWord comes from AESE with a zero round key: with the same word in all four columns ShiftRows changes nothing, so
    /// the instruction leaves SubBytes of each byte, in constant time and without a table. The branch follows the word index, which is public. Header
    /// protection calls this rather than carrying a second schedule. <paramref name="rounds"/> receives the eleven round keys.
    /// </summary>
    internal static void WriteArmRoundKeys(ReadOnlySpan<byte> key, Span<Vector128<byte>> rounds)
    {
        Span<uint> words = stackalloc uint[4 * (Rounds + 1)];
        for (int i = 0; i < 4; i++)
        {
            words[i] = BinaryPrimitives.ReadUInt32LittleEndian(key.Slice(4 * i, 4));
        }

        uint rcon = 1;
        for (int i = 4; i < words.Length; i++)
        {
            uint t = words[i - 1];
            if ((i & 3) == 0)
            {
                t = SubWord(uint.RotateRight(t, 8)) ^ rcon;
                rcon = ((rcon << 1) ^ (((rcon >> 7) & 1) * 0x11b)) & 0xff;
            }

            words[i] = words[i - 4] ^ t;
        }

        for (int r = 0; r <= Rounds; r++)
        {
            rounds[r] = Vector128.Create(words[4 * r], words[(4 * r) + 1], words[(4 * r) + 2], words[(4 * r) + 3]).AsByte();
        }

        CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(words));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint SubWord(uint word) =>
        ArmAes.Encrypt(Vector128.Create(word).AsByte(), Vector128<byte>.Zero).AsUInt32().GetElement(0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> ExpandStep(Vector128<byte> key, Vector128<byte> assist)
    {
        Vector128<byte> word = X86Sse2.Shuffle(assist.AsInt32(), 0xFF).AsByte();
        key = X86Sse2.Xor(key, X86Sse2.ShiftLeftLogical128BitLane(key, 4));
        key = X86Sse2.Xor(key, X86Sse2.ShiftLeftLogical128BitLane(key, 4));
        key = X86Sse2.Xor(key, X86Sse2.ShiftLeftLogical128BitLane(key, 4));
        return X86Sse2.Xor(key, word);
    }
}
