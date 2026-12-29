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

namespace Titanium.Tls;

/// <summary>
/// AES-GCM with a 96-bit nonce and a 128-bit tag, for a 16-byte key (AES-128, 10 rounds) or a 32-byte key (AES-256, 14 rounds). Written on the hardware
/// instructions: AES-NI and PCLMULQDQ on x86, and the AES and PMULL instructions on Arm64. There is no call into a platform library, so a record pays no
/// per-call entry cost. On x86 the counter mode runs eight blocks at a time and the eight GHASH products share one reduction; on Arm64 it runs four.
/// </summary>
/// <remarks>
/// Constant-time review. Every instruction that touches the key, the keystream, the hash key or the data is AESENC, AESENCLAST, AESKEYGENASSIST (x86),
/// AESE, AESMC (Arm), PCLMULQDQ or PMULL, a lane shift, or an XOR, and all of them take the same time for every operand. There is no table lookup and no
/// branch or loop bound that depends on the key, the nonce or the data: the loops depend on the lengths, which are public. On Arm the key schedule
/// takes SubWord from AESE rather than from an S-box table. The tag is compared with <see cref="CryptographicOperations.FixedTimeEquals"/>, and a packet
/// that fails the tag has its plaintext cleared before the call returns, as <see cref="AesGcm"/> does. The round keys and the hash key powers are
/// secret, live on the heap in this object, and are cleared by <see cref="Dispose"/>.
/// </remarks>
internal sealed class ManagedAesGcm : IDisposable
{
    internal const int KeyLength128 = 16;

    internal const int KeyLength256 = 32;

    internal const int NonceLength = 12;

    internal const int TagLength = 16;

    private readonly int _rounds;

    private static readonly string[] OnValues = ["1", "true", "on", "yes"];
    private static readonly string[] OffValues = ["0", "false", "off", "no"];

    // The policy is decided once. A test may force it with UseForTest.
    private static bool? _enabled;

    private static bool? _forced;

    private readonly Vector128<byte>[] _round;

    // Powers of the hash key in the byte-reflected form the multiply uses, h1 = H, h2 = H squared, up to h8. A block's power is fixed by its distance
    // from the end of the eight-block group, so the precomputed powers let one reduction cover the group.
    private Vector128<ulong> _h1;

    private Vector128<ulong> _h2;

    private Vector128<ulong> _h3;

    private Vector128<ulong> _h4;

    private Vector128<ulong> _h5;

    private Vector128<ulong> _h6;

    private Vector128<ulong> _h7;

    private Vector128<ulong> _h8;

    private bool _disposed;

    private ManagedAesGcm(int rounds)
    {
        _rounds = rounds;
        _round = new Vector128<byte>[rounds + 1];
    }

    /// <summary>True when the CPU has the instructions this class needs.</summary>
    internal static bool IsSupported =>
        (X86Aes.IsSupported && X86Pclmulqdq.IsSupported && X86Sse2.IsSupported)
        || (ArmAes.IsSupported && ArmAdvSimd.IsSupported);

    /// <summary>The AES key length this instance was built from, 16 or 32 bytes, as the round count implies.</summary>
    internal int KeyLength => _rounds == 10 ? KeyLength128 : KeyLength256;

    /// <summary>
    /// Copies the AES key this instance was built from into <paramref name="destination"/> and returns the number of bytes
    /// written. The first round keys are the key itself: AES-128 round key 0 is the key, and AES-256 round keys 0 and 1 are its
    /// two halves. A caller that needs the key again, such as the platform cipher taken over for a full-size record, reads it
    /// here rather than keeping a second copy of it alive for the life of the connection. The caller owns the buffer and is
    /// expected to clear it.
    /// </summary>
    internal int CopyKey(Span<byte> destination)
    {
        int length = KeyLength;
        if (destination.Length < length)
        {
            throw new ArgumentException("The destination is shorter than the key.", nameof(destination));
        }

        _round[0].CopyTo(destination);
        if (length == KeyLength256)
        {
            _round[1].CopyTo(destination[KeyLength128..]);
        }

        return length;
    }

    /// <summary>
    /// True when this cipher runs the eight-block group rather than only the four-block one. The widening is measured on AES-NI, so it
    /// is taken there; the Arm path keeps four blocks.
    /// </summary>
    private static bool EightBlockEligible => X86Aes.IsSupported;

    /// <summary>
    /// True when a new protector may use this class. The default is managed on Linux, macOS, and Windows
    /// when AES-NI and PCLMULQDQ are present. <c>TITANIUM_MANAGED_AESGCM</c> overrides the default in both directions: 1, true, on or yes forces the managed cipher, 0, false, off or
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

    /// <summary>
    /// Managed on Linux and macOS. On Windows, managed when AES-NI and PCLMULQDQ are present so a
    /// handshake does not import a CNG <see cref="AesGcm"/> key. FIPS still forces the platform cipher
    /// via <see cref="PolicyAllows"/>. Bulk records of 4 KiB and up keep the lazy platform dispatch.
    /// </summary>
    internal static bool ManagedByDefault => PlatformPrefersManaged(
        OperatingSystem.IsLinux(),
        OperatingSystem.IsMacOS(),
        OperatingSystem.IsWindows(),
        X86Aes.IsSupported,
        X86Pclmulqdq.IsSupported);

    /// <summary>The platform default with the CPU flags supplied, so a test can cover every branch.</summary>
    internal static bool PlatformPrefersManaged(bool linux, bool macOs, bool windows, bool aesNi, bool pclmulqdq) =>
        linux || macOs || (windows && aesNi && pclmulqdq);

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

    /// <summary>Returns null when the policy or the CPU says to use the platform cipher, or the key is neither 16 nor 32 bytes.</summary>
    internal static ManagedAesGcm? TryCreate(ReadOnlySpan<byte> key)
    {
        if (!IsAesKey(key.Length) || !Enabled)
        {
            return null;
        }

        return Create(key);
    }

    /// <summary>Builds the cipher without asking the policy. The caller has checked <see cref="IsSupported"/>.</summary>
    internal static ManagedAesGcm Create(ReadOnlySpan<byte> key)
    {
        ManagedAesGcm gcm = Allocate(key);
        gcm.Expand(key);
        gcm.FinishHashKey();
        return gcm;
    }

    /// <summary>
    /// Same cipher as <see cref="Create"/>, but the round keys come from the word schedule the Arm path uses. Tests on x86 cover that schedule;
    /// production x86 keeps the AES-NI schedule.
    /// </summary>
    internal static ManagedAesGcm CreateWithWordSchedule(ReadOnlySpan<byte> key)
    {
        ManagedAesGcm gcm = Allocate(key);
        WriteArmRoundKeys(key, gcm._round);
        gcm.FinishHashKey();
        return gcm;
    }

    /// <summary>Clears the cached policy so a test can change FIPS or the switch and read <see cref="Enabled"/> again.</summary>
    internal static void ResetForTest()
    {
        _forced = null;
        _enabled = null;
    }

    private static bool IsAesKey(int length) => length is KeyLength128 or KeyLength256;

    private static ManagedAesGcm Allocate(ReadOnlySpan<byte> key)
    {
        if (!IsAesKey(key.Length))
        {
            throw new ArgumentException("AES-GCM uses a 16-byte or 32-byte key.", nameof(key));
        }

        if (!IsSupported)
        {
            throw new PlatformNotSupportedException();
        }

        return new ManagedAesGcm(key.Length == KeyLength128 ? 10 : 14);
    }

    private void FinishHashKey()
    {
        Vector128<byte> zero = EncryptBlock(Vector128<byte>.Zero);
        _h1 = Reflect(zero).AsUInt64();
        _h2 = Multiply(_h1, _h1);
        _h3 = Multiply(_h2, _h1);
        _h4 = Multiply(_h3, _h1);
        _h5 = Multiply(_h4, _h1);
        _h6 = Multiply(_h5, _h1);
        _h7 = Multiply(_h6, _h1);
        _h8 = Multiply(_h7, _h1);
    }

    /// <summary>Encrypts <paramref name="plaintext"/> into <paramref name="ciphertext"/> (the same length) and writes the 16-byte tag.</summary>
    internal void Encrypt(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> plaintext, Span<byte> ciphertext, Span<byte> tag, ReadOnlySpan<byte> associatedData)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Check(nonce, plaintext.Length, ciphertext.Length, tag.Length);
        Crypt(encrypt: true, nonce, plaintext, ciphertext, tag, associatedData);
    }

    /// <summary>
    /// Encrypts <paramref name="plaintext"/> plus a one-byte trailer and <paramref name="padding"/> zero bytes
    /// straight into <paramref name="ciphertext"/>. The trailer is the TLS 1.3 inner content type. Full blocks
    /// are read from the caller's span, so the record path does not copy the plaintext first.
    /// </summary>
    internal void EncryptWithTrailer(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> plaintext, byte trailer, int padding, Span<byte> ciphertext, Span<byte> tag, ReadOnlySpan<byte> associatedData)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(padding);

        int inner = plaintext.Length + 1 + padding;
        Check(nonce, inner, ciphertext.Length, tag.Length);
        CryptWithTrailer(nonce, plaintext, trailer, padding, ciphertext, tag, associatedData);
    }

    /// <summary>
    /// Decrypts <paramref name="ciphertext"/> into <paramref name="plaintext"/> and returns true when the tag is right. On a wrong tag the plaintext is
    /// cleared and the result is false. The two buffers may be the same buffer or not overlap at all.
    /// </summary>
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

    /// <summary>Creates a streaming encryptor that seals a message split across spans, reusing this cipher's key schedule.</summary>
    internal Stream CreateStream() => new Stream(this);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Array.Clear(_round);
        _h1 = default;
        _h2 = default;
        _h3 = default;
        _h4 = default;
        _h5 = default;
        _h6 = default;
        _h7 = default;
        _h8 = default;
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

    // One pass: counter mode and GHASH over the ciphertext together. The tag is E(J0) xor GHASH, with J0 = nonce || 1.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Crypt(bool encrypt, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> input, Span<byte> output, Span<byte> tag, ReadOnlySpan<byte> associatedData)
    {
        Span<byte> ivBytes = stackalloc byte[16];
        nonce.CopyTo(ivBytes);
        Vector128<uint> iv = Vector128.Create<byte>(ivBytes).AsUInt32();
        Vector128<byte> mask = EncryptBlock(WithCounter(iv, 1));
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
            y = Multiply(y ^ Reflect(Vector128.Create<byte>(pad)).AsUInt64(), _h1);
        }

        int length = input.Length;
        ref readonly byte src = ref MemoryMarshal.GetReference(input);
        ref byte dst = ref MemoryMarshal.GetReference(output);
        uint counter = 2;
        int at = EightBlockEligible ? BulkEight(encrypt, in src, ref dst, 0, length, iv, ref counter, ref y) : 0;
        at += Bulk(encrypt, in src, ref dst, at, length, iv, ref counter, ref y);
        while (length - at >= 16)
        {
            Vector128<byte> k = WithCounter(iv, counter++);
            k = EncryptBlock(k);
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
            Vector128<byte> i = Vector128.Create<byte>(padded);
            Vector128<byte> o = i ^ EncryptBlock(WithCounter(iv, counter));
            o.CopyTo(padded);
            padded[..rest].CopyTo(output.Slice(at, rest));
            padded.Slice(rest).Clear();

            // The ciphertext block is the output when encrypting and the input when decrypting, zero padded either way.
            Vector128<byte> c = encrypt ? Vector128.Create<byte>(padded) : i;
            y = Multiply(y ^ Reflect(c).AsUInt64(), _h1);
        }

        // The length block: the bit lengths of the associated data and the ciphertext, each as 64 bits, big endian.
        Span<byte> lengths = stackalloc byte[16];
        BinaryPrimitives.WriteUInt64BigEndian(lengths, (ulong)associatedData.Length * 8);
        BinaryPrimitives.WriteUInt64BigEndian(lengths[8..], (ulong)length * 8);
        y = Multiply(y ^ Reflect(Vector128.Create<byte>(lengths)).AsUInt64(), _h1);
        Vector128<byte> result = Reflect(y.AsByte()) ^ mask;
        result.CopyTo(tag);
    }

    // Same counter mode and GHASH as Crypt, with the inner plaintext split into the caller's span plus a trailer byte and zero padding.
    private void CryptWithTrailer(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> plaintext, byte trailer, int padding, Span<byte> ciphertext, Span<byte> tag, ReadOnlySpan<byte> associatedData)
    {
        Span<byte> ivBytes = stackalloc byte[16];
        nonce.CopyTo(ivBytes);
        Vector128<uint> iv = Vector128.Create<byte>(ivBytes).AsUInt32();
        Vector128<byte> mask = EncryptBlock(WithCounter(iv, 1));
        Vector128<ulong> y = Vector128<ulong>.Zero;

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
            y = Multiply(y ^ Reflect(Vector128.Create<byte>(pad)).AsUInt64(), _h1);
        }

        int inner = plaintext.Length + 1 + padding;
        int aligned = plaintext.Length & ~15;
        uint counter = 2;
        int at = 0;
        if (aligned > 0)
        {
            ref readonly byte src = ref MemoryMarshal.GetReference(plaintext);
            ref byte dst = ref MemoryMarshal.GetReference(ciphertext);
            at = EightBlockEligible ? BulkEight(encrypt: true, in src, ref dst, 0, aligned, iv, ref counter, ref y) : 0;
            at += Bulk(encrypt: true, in src, ref dst, at, aligned, iv, ref counter, ref y);
            while (aligned - at >= 16)
            {
                Vector128<byte> k = EncryptBlock(WithCounter(iv, counter++));
                Vector128<byte> i = Vector128.LoadUnsafe(in src, (nuint)at);
                Vector128<byte> o = i ^ k;
                o.StoreUnsafe(ref dst, (nuint)at);
                y = Multiply(y ^ Reflect(o).AsUInt64(), _h1);
                at += 16;
            }
        }

        Span<byte> block = stackalloc byte[16];
        while (at < inner)
        {
            block.Clear();
            int rest = inner - at;
            int take = rest < 16 ? rest : 16;
            for (int i = 0; i < take; i++)
            {
                int index = at + i;
                byte value = 0;
                if (index < plaintext.Length)
                {
                    value = plaintext[index];
                }
                else if (index == plaintext.Length)
                {
                    value = trailer;
                }

                block[i] = value;
            }

            Vector128<byte> input = Vector128.Create<byte>(block);
            Vector128<byte> output = input ^ EncryptBlock(WithCounter(iv, counter++));
            output.CopyTo(block);
            block[..take].CopyTo(ciphertext.Slice(at, take));
            block.Slice(take).Clear();
            y = Multiply(y ^ Reflect(Vector128.Create<byte>(block)).AsUInt64(), _h1);
            at += take;
        }

        Span<byte> lengths = stackalloc byte[16];
        BinaryPrimitives.WriteUInt64BigEndian(lengths, (ulong)associatedData.Length * 8);
        BinaryPrimitives.WriteUInt64BigEndian(lengths[8..], (ulong)inner * 8);
        y = Multiply(y ^ Reflect(Vector128.Create<byte>(lengths)).AsUInt64(), _h1);
        Vector128<byte> result = Reflect(y.AsByte()) ^ mask;
        result.CopyTo(tag);
    }

    // The eight-block loop on its own, so the compiler sees a body small enough to inline every helper into. Returns the bytes done.
    // Eight counter blocks are encrypted at once: an AES round has a four-cycle latency and a half-cycle throughput, so four chains
    // leave half of the AES units idle and eight fill them. The eight GHASH products share one reduction.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private int BulkEight(bool encrypt, in byte src, ref byte dst, int start, int length, Vector128<uint> iv, ref uint counterRef, ref Vector128<ulong> yRef)
    {
        Vector128<ulong> y = yRef;
        uint counter = counterRef;
        int at = start;
        while (length - at >= 128)
        {
            Vector128<byte> k0 = WithCounter(iv, counter);
            Vector128<byte> k1 = WithCounter(iv, counter + 1);
            Vector128<byte> k2 = WithCounter(iv, counter + 2);
            Vector128<byte> k3 = WithCounter(iv, counter + 3);
            Vector128<byte> k4 = WithCounter(iv, counter + 4);
            Vector128<byte> k5 = WithCounter(iv, counter + 5);
            Vector128<byte> k6 = WithCounter(iv, counter + 6);
            Vector128<byte> k7 = WithCounter(iv, counter + 7);
            counter += 8;
            EncryptBlocks8(ref k0, ref k1, ref k2, ref k3, ref k4, ref k5, ref k6, ref k7);
            Vector128<byte> i0 = Vector128.LoadUnsafe(in src, (nuint)at);
            Vector128<byte> i1 = Vector128.LoadUnsafe(in src, (nuint)(at + 16));
            Vector128<byte> i2 = Vector128.LoadUnsafe(in src, (nuint)(at + 32));
            Vector128<byte> i3 = Vector128.LoadUnsafe(in src, (nuint)(at + 48));
            Vector128<byte> i4 = Vector128.LoadUnsafe(in src, (nuint)(at + 64));
            Vector128<byte> i5 = Vector128.LoadUnsafe(in src, (nuint)(at + 80));
            Vector128<byte> i6 = Vector128.LoadUnsafe(in src, (nuint)(at + 96));
            Vector128<byte> i7 = Vector128.LoadUnsafe(in src, (nuint)(at + 112));
            Vector128<byte> o0 = i0 ^ k0;
            Vector128<byte> o1 = i1 ^ k1;
            Vector128<byte> o2 = i2 ^ k2;
            Vector128<byte> o3 = i3 ^ k3;
            Vector128<byte> o4 = i4 ^ k4;
            Vector128<byte> o5 = i5 ^ k5;
            Vector128<byte> o6 = i6 ^ k6;
            Vector128<byte> o7 = i7 ^ k7;
            o0.StoreUnsafe(ref dst, (nuint)at);
            o1.StoreUnsafe(ref dst, (nuint)(at + 16));
            o2.StoreUnsafe(ref dst, (nuint)(at + 32));
            o3.StoreUnsafe(ref dst, (nuint)(at + 48));
            o4.StoreUnsafe(ref dst, (nuint)(at + 64));
            o5.StoreUnsafe(ref dst, (nuint)(at + 80));
            o6.StoreUnsafe(ref dst, (nuint)(at + 96));
            o7.StoreUnsafe(ref dst, (nuint)(at + 112));

            // GHASH reads the ciphertext: the output when encrypting, the input when decrypting.
            Vector128<byte> c0 = encrypt ? o0 : i0;
            Vector128<byte> c1 = encrypt ? o1 : i1;
            Vector128<byte> c2 = encrypt ? o2 : i2;
            Vector128<byte> c3 = encrypt ? o3 : i3;
            Vector128<byte> c4 = encrypt ? o4 : i4;
            Vector128<byte> c5 = encrypt ? o5 : i5;
            Vector128<byte> c6 = encrypt ? o6 : i6;
            Vector128<byte> c7 = encrypt ? o7 : i7;
            y = EightBlocks(
                y,
                Reflect(c0).AsUInt64(),
                Reflect(c1).AsUInt64(),
                Reflect(c2).AsUInt64(),
                Reflect(c3).AsUInt64(),
                Reflect(c4).AsUInt64(),
                Reflect(c5).AsUInt64(),
                Reflect(c6).AsUInt64(),
                Reflect(c7).AsUInt64());
            at += 128;
        }

        yRef = y;
        counterRef = counter;
        return at - start;
    }

    // The four-block loop on its own, so the compiler sees a body small enough to inline every helper into. Returns the offset it reached.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private int Bulk(bool encrypt, in byte src, ref byte dst, int start, int length, Vector128<uint> iv, ref uint counterRef, ref Vector128<ulong> yRef)
    {
        Vector128<ulong> y = yRef;
        uint counter = counterRef;
        int at = start;
        while (length - at >= 64)
        {
            Vector128<byte> k0 = WithCounter(iv, counter);
            Vector128<byte> k1 = WithCounter(iv, counter + 1);
            Vector128<byte> k2 = WithCounter(iv, counter + 2);
            Vector128<byte> k3 = WithCounter(iv, counter + 3);
            counter += 4;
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

            // GHASH reads the ciphertext: the output when encrypting, the input when decrypting.
            Vector128<byte> c0 = encrypt ? o0 : i0;
            Vector128<byte> c1 = encrypt ? o1 : i1;
            Vector128<byte> c2 = encrypt ? o2 : i2;
            Vector128<byte> c3 = encrypt ? o3 : i3;
            y = FourBlocks(y, Reflect(c0).AsUInt64(), Reflect(c1).AsUInt64(), Reflect(c2).AsUInt64(), Reflect(c3).AsUInt64());
            at += 64;
        }

        yRef = y;
        counterRef = counter;
        return at - start;
    }
    // The counter block: the nonce in bytes 0 to 11 and the 32-bit counter, big endian, in bytes 12 to 15.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> WithCounter(Vector128<uint> iv, uint counter) =>
        iv.WithElement(3, BinaryPrimitives.ReverseEndianness(counter)).AsByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Reflect(Vector128<byte> value) =>
        Vector128.Shuffle(value, Vector128.Create((byte)15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1, 0));

    // Four blocks in one reduction: ((y ^ x0) * h4) ^ (x1 * h3) ^ (x2 * h2) ^ (x3 * h1). The carry-less products add before the shift and the reduction
    // because both are linear, so one reduction serves all four.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Vector128<ulong> FourBlocks(Vector128<ulong> y, Vector128<ulong> x0, Vector128<ulong> x1, Vector128<ulong> x2, Vector128<ulong> x3)
    {
        Product(y ^ x0, _h4, out Vector128<ulong> lo, out Vector128<ulong> hi);
        Product(x1, _h3, out Vector128<ulong> lo1, out Vector128<ulong> hi1);
        Product(x2, _h2, out Vector128<ulong> lo2, out Vector128<ulong> hi2);
        Product(x3, _h1, out Vector128<ulong> lo3, out Vector128<ulong> hi3);
        lo ^= lo1 ^ lo2 ^ lo3;
        hi ^= hi1 ^ hi2 ^ hi3;
        return Reduce(lo, hi);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> Multiply(Vector128<ulong> a, Vector128<ulong> b)
    {
        Product(a, b, out Vector128<ulong> lo, out Vector128<ulong> hi);
        return Reduce(lo, hi);
    }

    // Eight blocks in one reduction: ((y ^ x0) * h8) ^ (x1 * h7) ^ ... ^ (x7 * h1). Two four-block steps would pay two reductions for the
    // same sixteen carry-less products, and the reduction is the expensive half at this width.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Vector128<ulong> EightBlocks(
        Vector128<ulong> y,
        Vector128<ulong> x0,
        Vector128<ulong> x1,
        Vector128<ulong> x2,
        Vector128<ulong> x3,
        Vector128<ulong> x4,
        Vector128<ulong> x5,
        Vector128<ulong> x6,
        Vector128<ulong> x7)
    {
        Product(y ^ x0, _h8, out Vector128<ulong> lo, out Vector128<ulong> hi);
        Product(x1, _h7, out Vector128<ulong> lo1, out Vector128<ulong> hi1);
        Product(x2, _h6, out Vector128<ulong> lo2, out Vector128<ulong> hi2);
        Product(x3, _h5, out Vector128<ulong> lo3, out Vector128<ulong> hi3);
        Product(x4, _h4, out Vector128<ulong> lo4, out Vector128<ulong> hi4);
        Product(x5, _h3, out Vector128<ulong> lo5, out Vector128<ulong> hi5);
        Product(x6, _h2, out Vector128<ulong> lo6, out Vector128<ulong> hi6);
        Product(x7, _h1, out Vector128<ulong> lo7, out Vector128<ulong> hi7);
        lo ^= lo1 ^ lo2 ^ lo3 ^ lo4 ^ lo5 ^ lo6 ^ lo7;
        hi ^= hi1 ^ hi2 ^ hi3 ^ hi4 ^ hi5 ^ hi6 ^ hi7;
        return Reduce(lo, hi);
    }

    // The 256-bit carry-less product of two 128-bit values, as its low and high halves.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Product(Vector128<ulong> a, Vector128<ulong> b, out Vector128<ulong> lo, out Vector128<ulong> hi)
    {
        Vector128<ulong> t0 = Clmul(a, b, 0x00);
        Vector128<ulong> t1 = Clmul(a, b, 0x10) ^ Clmul(a, b, 0x01);
        Vector128<ulong> t3 = Clmul(a, b, 0x11);
        lo = t0 ^ ShiftBytesLeft8(t1);
        hi = t3 ^ ShiftBytesRight8(t1);
    }

    // Shifts the 256-bit product left one bit, which turns the product of two reflected values into the product the field wants, then reduces it
    // by x^128 + x^7 + x^2 + x + 1. This is the reduction of the Intel carry-less multiplication paper for the byte-reflected form.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> Reduce(Vector128<ulong> lo, Vector128<ulong> hi)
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
        b |= carryHi;
        b |= carryAcross;

        Vector128<uint> fold = Vector128.ShiftLeft(a, 31) ^ Vector128.ShiftLeft(a, 30) ^ Vector128.ShiftLeft(a, 25);
        Vector128<uint> foldRight = ShiftBytesRight4(fold.AsUInt64()).AsUInt32();
        fold = ShiftBytesLeft12(fold.AsUInt64()).AsUInt32();
        a ^= fold;
        Vector128<uint> back = Vector128.ShiftRightLogical(a, 1) ^ Vector128.ShiftRightLogical(a, 2) ^ Vector128.ShiftRightLogical(a, 7) ^ foldRight;
        a ^= back;
        return (b ^ a).AsUInt64();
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
    private static Vector128<ulong> ShiftBytesLeft12(Vector128<ulong> value) =>
        X86Sse2.IsSupported
            ? X86Sse2.ShiftLeftLogical128BitLane(value, 12)
            : ArmAdvSimd.ExtractVector128(Vector128<byte>.Zero, value.AsByte(), 4).AsUInt64();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> ShiftBytesRight4(Vector128<ulong> value) =>
        X86Sse2.IsSupported
            ? X86Sse2.ShiftRightLogical128BitLane(value, 4)
            : ArmAdvSimd.ExtractVector128(value.AsByte(), Vector128<byte>.Zero, 4).AsUInt64();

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
        ref Vector128<byte> keys = ref MemoryMarshal.GetArrayDataReference(_round);
        if (X86Aes.IsSupported)
        {
            state ^= keys;
            for (int i = 1; i < _rounds; i++)
            {
                state = X86Aes.Encrypt(state, Unsafe.Add(ref keys, i));
            }

            return X86Aes.EncryptLast(state, Unsafe.Add(ref keys, _rounds));
        }

        for (int i = 0; i < _rounds - 1; i++)
        {
            state = ArmAes.MixColumns(ArmAes.Encrypt(state, Unsafe.Add(ref keys, i)));
        }

        state = ArmAes.Encrypt(state, Unsafe.Add(ref keys, _rounds - 1));
        return state ^ Unsafe.Add(ref keys, _rounds);
    }

    // Four independent blocks through the rounds together, so the instruction latency of one overlaps the others.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EncryptBlocks(ref Vector128<byte> a, ref Vector128<byte> b, ref Vector128<byte> c, ref Vector128<byte> d)
    {
        ref Vector128<byte> keys = ref MemoryMarshal.GetArrayDataReference(_round);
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
            for (int i = 1; i < _rounds; i++)
            {
                k = Unsafe.Add(ref keys, i);
                s0 = X86Aes.Encrypt(s0, k);
                s1 = X86Aes.Encrypt(s1, k);
                s2 = X86Aes.Encrypt(s2, k);
                s3 = X86Aes.Encrypt(s3, k);
            }

            k = Unsafe.Add(ref keys, _rounds);
            a = X86Aes.EncryptLast(s0, k);
            b = X86Aes.EncryptLast(s1, k);
            c = X86Aes.EncryptLast(s2, k);
            d = X86Aes.EncryptLast(s3, k);
            return;
        }

        for (int i = 0; i < _rounds - 1; i++)
        {
            Vector128<byte> k = Unsafe.Add(ref keys, i);
            s0 = ArmAes.MixColumns(ArmAes.Encrypt(s0, k));
            s1 = ArmAes.MixColumns(ArmAes.Encrypt(s1, k));
            s2 = ArmAes.MixColumns(ArmAes.Encrypt(s2, k));
            s3 = ArmAes.MixColumns(ArmAes.Encrypt(s3, k));
        }

        Vector128<byte> penultimate = Unsafe.Add(ref keys, _rounds - 1);
        Vector128<byte> last = Unsafe.Add(ref keys, _rounds);
        a = ArmAes.Encrypt(s0, penultimate) ^ last;
        b = ArmAes.Encrypt(s1, penultimate) ^ last;
        c = ArmAes.Encrypt(s2, penultimate) ^ last;
        d = ArmAes.Encrypt(s3, penultimate) ^ last;
    }

    // Eight independent blocks through the rounds together. AESENC has a four-cycle latency and a half-cycle throughput, so four chains
    // cannot fill the pipe and eight keep both AES units busy on every round. This is the x86 form only: the Arm path keeps
    // EncryptBlocks at four blocks, because the eight-block gain has not been measured on Arm hardware and an unmeasured widening is
    // extra code for an unproven win.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EncryptBlocks8(
        ref Vector128<byte> a,
        ref Vector128<byte> b,
        ref Vector128<byte> c,
        ref Vector128<byte> d,
        ref Vector128<byte> e,
        ref Vector128<byte> f,
        ref Vector128<byte> g,
        ref Vector128<byte> h)
    {
        ref Vector128<byte> keys = ref MemoryMarshal.GetArrayDataReference(_round);
        Vector128<byte> s0 = a;
        Vector128<byte> s1 = b;
        Vector128<byte> s2 = c;
        Vector128<byte> s3 = d;
        Vector128<byte> s4 = e;
        Vector128<byte> s5 = f;
        Vector128<byte> s6 = g;
        Vector128<byte> s7 = h;
        Vector128<byte> k = keys;
        s0 ^= k;
        s1 ^= k;
        s2 ^= k;
        s3 ^= k;
        s4 ^= k;
        s5 ^= k;
        s6 ^= k;
        s7 ^= k;
        for (int i = 1; i < _rounds; i++)
        {
            k = Unsafe.Add(ref keys, i);
            s0 = X86Aes.Encrypt(s0, k);
            s1 = X86Aes.Encrypt(s1, k);
            s2 = X86Aes.Encrypt(s2, k);
            s3 = X86Aes.Encrypt(s3, k);
            s4 = X86Aes.Encrypt(s4, k);
            s5 = X86Aes.Encrypt(s5, k);
            s6 = X86Aes.Encrypt(s6, k);
            s7 = X86Aes.Encrypt(s7, k);
        }

        k = Unsafe.Add(ref keys, _rounds);
        a = X86Aes.EncryptLast(s0, k);
        b = X86Aes.EncryptLast(s1, k);
        c = X86Aes.EncryptLast(s2, k);
        d = X86Aes.EncryptLast(s3, k);
        e = X86Aes.EncryptLast(s4, k);
        f = X86Aes.EncryptLast(s5, k);
        g = X86Aes.EncryptLast(s6, k);
        h = X86Aes.EncryptLast(s7, k);
    }

    private void Expand(ReadOnlySpan<byte> key)
    {
        if (X86Aes.IsSupported)
        {
            if (key.Length == KeyLength256)
            {
                Expand256(key);
                return;
            }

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

        // Arm has no key-generation assist. One schedule, shared with header protection. It accepts a 16-byte or 32-byte key.
        WriteArmRoundKeys(key, _round);
    }

    private void Expand256(ReadOnlySpan<byte> key)
    {
        Vector128<byte> even = Vector128.Create<byte>(key[..16]);
        Vector128<byte> odd = Vector128.Create<byte>(key.Slice(16, 16));
        _round[0] = even;
        _round[1] = odd;
        Expand256Pair(ref even, ref odd, 0x01);
        _round[2] = even;
        _round[3] = odd;
        Expand256Pair(ref even, ref odd, 0x02);
        _round[4] = even;
        _round[5] = odd;
        Expand256Pair(ref even, ref odd, 0x04);
        _round[6] = even;
        _round[7] = odd;
        Expand256Pair(ref even, ref odd, 0x08);
        _round[8] = even;
        _round[9] = odd;
        Expand256Pair(ref even, ref odd, 0x10);
        _round[10] = even;
        _round[11] = odd;
        Expand256Pair(ref even, ref odd, 0x20);
        _round[12] = even;
        _round[13] = odd;
        even = ExpandStep(even, X86Aes.KeygenAssist(odd, 0x40));
        _round[14] = even;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Expand256Pair(ref Vector128<byte> even, ref Vector128<byte> odd, [ConstantExpected] byte rcon)
    {
        even = ExpandStep(even, X86Aes.KeygenAssist(odd, rcon));
        Vector128<byte> assist = X86Aes.KeygenAssist(even, 0x00);
        Vector128<byte> word = X86Sse2.Shuffle(assist.AsInt32(), 0xAA).AsByte();
        odd = XorExpand(odd, word);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> XorExpand(Vector128<byte> key, Vector128<byte> word)
    {
        key = X86Sse2.Xor(key, X86Sse2.ShiftLeftLogical128BitLane(key, 4));
        key = X86Sse2.Xor(key, X86Sse2.ShiftLeftLogical128BitLane(key, 4));
        key = X86Sse2.Xor(key, X86Sse2.ShiftLeftLogical128BitLane(key, 4));
        return X86Sse2.Xor(key, word);
    }

    /// <summary>
    /// AES-128 or AES-256 round keys on the word schedule. SubWord comes from AESE with a zero round key on Arm: with the same word in all four
    /// columns ShiftRows changes nothing, so the instruction leaves SubBytes of each byte, in constant time and without a table. On x86 the same
    /// SubWord is taken from AESKEYGENASSIST so tests can run this schedule. The branch follows the word index, which is public. Header protection
    /// calls this for a 16-byte key rather than carrying a second schedule. <paramref name="rounds"/> receives eleven keys for AES-128 and fifteen for
    /// AES-256.
    /// </summary>
    internal static void WriteArmRoundKeys(ReadOnlySpan<byte> key, Span<Vector128<byte>> rounds)
    {
        if (!IsAesKey(key.Length))
        {
            throw new ArgumentException("AES round keys need a 16-byte or 32-byte key.", nameof(key));
        }

        int nk = key.Length >> 2;
        int nr = nk == 4 ? 10 : 14;
        if (rounds.Length < nr + 1)
        {
            throw new ArgumentException("The round-key span is shorter than the schedule.", nameof(rounds));
        }

        int wordCount = 4 * (nr + 1);
        Span<uint> words = stackalloc uint[60];
        for (int i = 0; i < nk; i++)
        {
            words[i] = BinaryPrimitives.ReadUInt32LittleEndian(key.Slice(4 * i, 4));
        }

        uint rcon = 1;
        for (int i = nk; i < wordCount; i++)
        {
            uint t = words[i - 1];
            int mod = i % nk;
            if (mod == 0)
            {
                t = SubWord(uint.RotateRight(t, 8)) ^ rcon;
                rcon = ((rcon << 1) ^ (((rcon >> 7) & 1) * 0x11b)) & 0xff;
            }
            else if (nk > 6 && mod == 4)
            {
                t = SubWord(t);
            }

            words[i] = words[i - nk] ^ t;
        }

        for (int r = 0; r <= nr; r++)
        {
            rounds[r] = Vector128.Create(words[4 * r], words[(4 * r) + 1], words[(4 * r) + 2], words[(4 * r) + 3]).AsByte();
        }

        CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(words[..wordCount]));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint SubWord(uint word)
    {
        if (ArmAes.IsSupported)
        {
            return ArmAes.Encrypt(Vector128.Create(word).AsByte(), Vector128<byte>.Zero).AsUInt32().GetElement(0);
        }

        // Element 3 of AESKEYGENASSIST is RotWord(SubWord(high dword)) xor rcon. rcon is 0, and the high dword is word, so rotating back is SubWord.
        Vector128<byte> assist = X86Aes.KeygenAssist(Vector128.Create(word).AsByte(), 0);
        return uint.RotateLeft(assist.AsUInt32().GetElement(3), 8);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> ExpandStep(Vector128<byte> key, Vector128<byte> assist) =>
        XorExpand(key, X86Sse2.Shuffle(assist.AsInt32(), 0xFF).AsByte());

    /// <summary>
    /// A streaming AES-GCM encryptor that seals a message split across non-contiguous spans. The caller initialises it with the nonce and the
    /// associated data, feeds the plaintext one span at a time (each into a ciphertext span of the same length, in place allowed), and finishes
    /// with the 16-byte tag. The GHASH accumulator and the 32-bit counter are kept across the <see cref="Process"/> calls, so the result is
    /// byte-identical to <see cref="Encrypt"/> on the same key, nonce, associated data and plaintext, whatever the split points. A partial
    /// 16-byte block at the end of a span is buffered: its ciphertext is written immediately from the keystream, and its GHASH is deferred until
    /// the next span completes the block or <see cref="Finish"/> runs.
    /// </summary>
    internal ref struct Stream
    {
        private static readonly Vector128<byte> LaneIndices = Vector128.Create((byte)0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15);

        private readonly ManagedAesGcm _gcm;
        private Vector128<uint> _iv;
        private Vector128<byte> _mask;
        private Vector128<ulong> _y;
        private uint _counter;
        private ulong _aadBits;
        private ulong _plaintextBits;
        private Vector128<byte> _partial;
        private Vector128<byte> _partialKey;
        private int _partialLength;
        private bool _finished;

        internal Stream(ManagedAesGcm gcm) => _gcm = gcm;

        /// <summary>Starts a message with the 12-byte nonce and the associated data. The associated data is hashed here, before any plaintext.</summary>
        internal void Init(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> associatedData)
        {
            ObjectDisposedException.ThrowIf(_gcm._disposed, _gcm);
            if (nonce.Length != NonceLength)
            {
                throw new ArgumentException("The nonce must be 12 bytes.", nameof(nonce));
            }

            Span<byte> ivBytes = stackalloc byte[16];
            nonce.CopyTo(ivBytes);
            _iv = Vector128.Create<byte>(ivBytes).AsUInt32();
            _mask = _gcm.EncryptBlock(WithCounter(_iv, 1));
            _y = Vector128<ulong>.Zero;
            _counter = 2;
            _aadBits = (ulong)associatedData.Length * 8;
            _plaintextBits = 0;
            _partial = default;
            _partialKey = default;
            _partialLength = 0;
            _finished = false;

            int aadAt = 0;
            while (associatedData.Length - aadAt >= 16)
            {
                _y = Multiply(_y ^ Reflect(Vector128.Create<byte>(associatedData.Slice(aadAt, 16))).AsUInt64(), _gcm._h1);
                aadAt += 16;
            }

            if (associatedData.Length > aadAt)
            {
                Span<byte> pad = stackalloc byte[16];
                associatedData[aadAt..].CopyTo(pad);
                _y = Multiply(_y ^ Reflect(Vector128.Create<byte>(pad)).AsUInt64(), _gcm._h1);
            }
        }

        /// <summary>
        /// Encrypts one plaintext span into a ciphertext span of the same length. The two spans may be the same buffer. A trailing partial block
        /// is buffered and its ciphertext is written immediately, so every call writes exactly <paramref name="plaintext"/>.Length bytes.
        /// </summary>
        internal void Process(ReadOnlySpan<byte> plaintext, Span<byte> ciphertext)
        {
            ObjectDisposedException.ThrowIf(_gcm._disposed, _gcm);
            if (_finished)
            {
                throw new InvalidOperationException("The stream is already finished.");
            }

            if (plaintext.Length != ciphertext.Length)
            {
                throw new ArgumentException("The input and output must be the same length.");
            }

            _plaintextBits += (ulong)plaintext.Length * 8;

            int at = 0;

            // Complete the partial block left by the previous call, if any. The keystream is shifted into place and the
            // plaintext XORed a whole vector at a time, so a span boundary costs no scalar byte loop.
            if (_partialLength > 0)
            {
                int need = 16 - _partialLength;
                int take = Math.Min(need, plaintext.Length);
                Span<byte> chunk = stackalloc byte[16];
                chunk.Clear();
                plaintext[..take].CopyTo(chunk);
                Vector128<byte> p = Vector128.Create<byte>(chunk);
                Vector128<byte> c = p ^ ShiftRightBytes(_partialKey, _partialLength);
                Vector128<byte> keep = Vector128.LessThan(LaneIndices, Vector128.Create((byte)take));
                c = Vector128.ConditionalSelect(keep, c, Vector128<byte>.Zero);
                c.CopyTo(chunk);
                chunk[..take].CopyTo(ciphertext[..take]);
                _partial |= ShiftLeftBytes(c, _partialLength);
                _partialLength += take;
                at += take;
                if (_partialLength < 16)
                {
                    return;
                }

                _y = Multiply(_y ^ Reflect(_partial).AsUInt64(), _gcm._h1);
                _partialLength = 0;
            }

            int length = plaintext.Length;
            if (at < length)
            {
                ref readonly byte src = ref MemoryMarshal.GetReference(plaintext);
                ref byte dst = ref MemoryMarshal.GetReference(ciphertext);
                if (EightBlockEligible)
                {
                    at += _gcm.BulkEight(encrypt: true, in src, ref dst, at, length, _iv, ref _counter, ref _y);
                }

                at += _gcm.Bulk(encrypt: true, in src, ref dst, at, length, _iv, ref _counter, ref _y);
                while (length - at >= 16)
                {
                    Vector128<byte> k = WithCounter(_iv, _counter++);
                    k = _gcm.EncryptBlock(k);
                    Vector128<byte> i = Vector128.LoadUnsafe(in src, (nuint)at);
                    Vector128<byte> o = i ^ k;
                    o.StoreUnsafe(ref dst, (nuint)at);
                    _y = Multiply(_y ^ Reflect(o).AsUInt64(), _gcm._h1);
                    at += 16;
                }

                int rest = length - at;
                if (rest > 0)
                {
                    Vector128<byte> k = _gcm.EncryptBlock(WithCounter(_iv, _counter++));
                    Span<byte> chunk = stackalloc byte[16];
                    chunk.Clear();
                    plaintext.Slice(at, rest).CopyTo(chunk);
                    Vector128<byte> p = Vector128.Create<byte>(chunk);
                    Vector128<byte> c = p ^ k;
                    c.CopyTo(chunk);
                    chunk[..rest].CopyTo(ciphertext.Slice(at, rest));
                    Vector128<byte> keep = Vector128.LessThan(LaneIndices, Vector128.Create((byte)rest));
                    _partial = Vector128.ConditionalSelect(keep, c, Vector128<byte>.Zero);
                    _partialKey = k;
                    _partialLength = rest;
                }
            }
        }

        /// <summary>Writes the 16-byte tag and ends the message. The stream cannot be used again until <see cref="Init"/> is called.</summary>
        internal void Finish(Span<byte> tag)
        {
            ObjectDisposedException.ThrowIf(_gcm._disposed, _gcm);
            if (_finished)
            {
                throw new InvalidOperationException("The stream is already finished.");
            }

            if (tag.Length != TagLength)
            {
                throw new ArgumentException("The tag must be 16 bytes.", nameof(tag));
            }

            if (_partialLength > 0)
            {
                _y = Multiply(_y ^ Reflect(_partial).AsUInt64(), _gcm._h1);
                _partialLength = 0;
            }

            Span<byte> lengths = stackalloc byte[16];
            BinaryPrimitives.WriteUInt64BigEndian(lengths, _aadBits);
            BinaryPrimitives.WriteUInt64BigEndian(lengths[8..], _plaintextBits);
            _y = Multiply(_y ^ Reflect(Vector128.Create<byte>(lengths)).AsUInt64(), _gcm._h1);
            Vector128<byte> result = Reflect(_y.AsByte()) ^ _mask;
            result.CopyTo(tag);
            _finished = true;
        }

        // Shifts a 16-byte vector toward the low lanes by count bytes, zero-filling the high lanes.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> ShiftRightBytes(Vector128<byte> value, int count)
        {
            Vector128<byte> shifted = LaneIndices + Vector128.Create((byte)count);
            Vector128<byte> inRange = Vector128.LessThan(shifted, Vector128.Create((byte)16));
            Vector128<byte> indices = Vector128.ConditionalSelect(inRange, shifted, Vector128.Create((byte)0x80));
            return Vector128.Shuffle(value, indices);
        }

        // Shifts a 16-byte vector toward the high lanes by count bytes, zero-filling the low lanes.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> ShiftLeftBytes(Vector128<byte> value, int count)
        {
            Vector128<byte> countVector = Vector128.Create((byte)count);
            Vector128<byte> inRange = Vector128.GreaterThanOrEqual(LaneIndices, countVector);
            Vector128<byte> indices = Vector128.ConditionalSelect(inRange, LaneIndices - countVector, Vector128.Create((byte)0x80));
            return Vector128.Shuffle(value, indices);
        }
    }
}
