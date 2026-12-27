using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Titanium.Tls;
using ArmAdvSimd = System.Runtime.Intrinsics.Arm.AdvSimd;
using ArmAes = System.Runtime.Intrinsics.Arm.Aes;
using X86Aes = System.Runtime.Intrinsics.X86.Aes;
using X86Sse2 = System.Runtime.Intrinsics.X86.Sse2;

namespace Titanium.Quic;

/// <summary>
/// One AES-128 or AES-256 block encryption. Header protection needs a single 16-byte block per packet, and a cipher context from the platform library costs more
/// than the packet's AEAD. x86 uses AES-NI. Arm64 uses AESE and AESMC, with the SubWord key expansion <see cref="ManagedAesGcm"/> already implements.
/// Both instruction paths are a fixed sequence: no table lookup and no branch on the key or the block. A CPU without the instructions keeps the platform path.
/// </summary>
internal sealed class QuicAesBlock
{
    private const int Rounds128 = 10;

    private const int Rounds256 = 14;

    private readonly Vector128<byte>[] _round = new Vector128<byte>[Rounds256 + 1];

    private readonly int _rounds;

    private QuicAesBlock(int rounds)
    {
        _rounds = rounds;
    }

    internal static bool IsSupported =>
        (X86Aes.IsSupported && X86Sse2.IsSupported) || (ArmAes.IsSupported && ArmAdvSimd.IsSupported);

    /// <summary>True when this block encrypts with the Arm instructions. The x86 path and a failed create are not this.</summary>
    internal bool UsesArmInstructions { get; private set; }

    /// <summary>Returns null when the instructions are missing or the key is not 16 or 32 bytes.</summary>
    internal static QuicAesBlock? TryCreate(ReadOnlySpan<byte> key)
    {
        if (!IsSupported || (key.Length != 16 && key.Length != 32))
        {
            return null;
        }

        int rounds = key.Length == 32 ? Rounds256 : Rounds128;
        var block = new QuicAesBlock(rounds);
        if (X86Aes.IsSupported && X86Sse2.IsSupported)
        {
            if (key.Length == 32)
            {
                ExpandX86Aes256(block, key);
            }
            else
            {
                ExpandX86(block, key);
            }

            return block;
        }

        ManagedAesGcm.WriteArmRoundKeys(key, block._round);
        block.UsesArmInstructions = true;
        return block;
    }

    /// <summary>Encrypts one 16-byte block.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [SkipLocalsInit]
    internal void Encrypt(ReadOnlySpan<byte> input, Span<byte> output)
    {
        Encrypt(ref MemoryMarshal.GetReference(input), output);
    }

    /// <summary>Encrypts one 16-byte block whose first byte is <paramref name="input"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [SkipLocalsInit]
    internal void Encrypt(ref byte input, Span<byte> output)
    {
        // The feature check is constant for the process. Each side is a fixed instruction sequence.
        if (X86Aes.IsSupported)
        {
            if (_rounds == Rounds256)
            {
                EncryptX86Aes256(ref input, output);
            }
            else
            {
                EncryptX86Aes128(ref input, output);
            }

            return;
        }

        if (_rounds == Rounds256)
        {
            EncryptArmAes256(ref input, output);
        }
        else
        {
            EncryptArmAes128(ref input, output);
        }
    }

    /// <summary>Writes the first five mask bytes of AES-ECB(sample). Header protection uses only those bytes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [SkipLocalsInit]
    internal void EncryptPrefix(ReadOnlySpan<byte> sample, Span<byte> prefix)
    {
        Span<byte> block = stackalloc byte[16];
        Encrypt(ref MemoryMarshal.GetReference(sample), block);
        prefix[0] = block[0];
        prefix[1] = block[1];
        prefix[2] = block[2];
        prefix[3] = block[3];
        prefix[4] = block[4];
    }

    internal void Clear()
    {
        Array.Clear(_round);
    }

    private static void ExpandX86(QuicAesBlock block, ReadOnlySpan<byte> key)
    {
        Vector128<byte> current = Vector128.Create(key);
        block._round[0] = current;
        current = Expand(current, X86Aes.KeygenAssist(current, 0x01));
        block._round[1] = current;
        current = Expand(current, X86Aes.KeygenAssist(current, 0x02));
        block._round[2] = current;
        current = Expand(current, X86Aes.KeygenAssist(current, 0x04));
        block._round[3] = current;
        current = Expand(current, X86Aes.KeygenAssist(current, 0x08));
        block._round[4] = current;
        current = Expand(current, X86Aes.KeygenAssist(current, 0x10));
        block._round[5] = current;
        current = Expand(current, X86Aes.KeygenAssist(current, 0x20));
        block._round[6] = current;
        current = Expand(current, X86Aes.KeygenAssist(current, 0x40));
        block._round[7] = current;
        current = Expand(current, X86Aes.KeygenAssist(current, 0x80));
        block._round[8] = current;
        current = Expand(current, X86Aes.KeygenAssist(current, 0x1B));
        block._round[9] = current;
        current = Expand(current, X86Aes.KeygenAssist(current, 0x36));
        block._round[10] = current;
    }

    private static void ExpandX86Aes256(QuicAesBlock block, ReadOnlySpan<byte> key)
    {
        Vector128<byte> even = Vector128.Create(key[..16]);
        Vector128<byte> odd = Vector128.Create(key.Slice(16, 16));
        block._round[0] = even;
        block._round[1] = odd;
        Expand256Pair(ref even, ref odd, 0x01);
        block._round[2] = even;
        block._round[3] = odd;
        Expand256Pair(ref even, ref odd, 0x02);
        block._round[4] = even;
        block._round[5] = odd;
        Expand256Pair(ref even, ref odd, 0x04);
        block._round[6] = even;
        block._round[7] = odd;
        Expand256Pair(ref even, ref odd, 0x08);
        block._round[8] = even;
        block._round[9] = odd;
        Expand256Pair(ref even, ref odd, 0x10);
        block._round[10] = even;
        block._round[11] = odd;
        Expand256Pair(ref even, ref odd, 0x20);
        block._round[12] = even;
        block._round[13] = odd;
        even = Expand(even, X86Aes.KeygenAssist(odd, 0x40));
        block._round[14] = even;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void EncryptX86Aes128(ref byte input, Span<byte> output)
    {
        ref Vector128<byte> keys = ref MemoryMarshal.GetArrayDataReference(_round);
        Vector128<byte> state = X86Sse2.Xor(Vector128.LoadUnsafe(ref input), keys);
        state = X86Aes.Encrypt(state, Unsafe.Add(ref keys, 1));
        state = X86Aes.Encrypt(state, Unsafe.Add(ref keys, 2));
        state = X86Aes.Encrypt(state, Unsafe.Add(ref keys, 3));
        state = X86Aes.Encrypt(state, Unsafe.Add(ref keys, 4));
        state = X86Aes.Encrypt(state, Unsafe.Add(ref keys, 5));
        state = X86Aes.Encrypt(state, Unsafe.Add(ref keys, 6));
        state = X86Aes.Encrypt(state, Unsafe.Add(ref keys, 7));
        state = X86Aes.Encrypt(state, Unsafe.Add(ref keys, 8));
        state = X86Aes.Encrypt(state, Unsafe.Add(ref keys, 9));
        state = X86Aes.EncryptLast(state, Unsafe.Add(ref keys, Rounds128));
        state.CopyTo(output);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void EncryptX86Aes256(ref byte input, Span<byte> output)
    {
        ref Vector128<byte> keys = ref MemoryMarshal.GetArrayDataReference(_round);
        Vector128<byte> state = X86Sse2.Xor(Vector128.LoadUnsafe(ref input), keys);
        state = X86Aes.Encrypt(state, Unsafe.Add(ref keys, 1));
        state = X86Aes.Encrypt(state, Unsafe.Add(ref keys, 2));
        state = X86Aes.Encrypt(state, Unsafe.Add(ref keys, 3));
        state = X86Aes.Encrypt(state, Unsafe.Add(ref keys, 4));
        state = X86Aes.Encrypt(state, Unsafe.Add(ref keys, 5));
        state = X86Aes.Encrypt(state, Unsafe.Add(ref keys, 6));
        state = X86Aes.Encrypt(state, Unsafe.Add(ref keys, 7));
        state = X86Aes.Encrypt(state, Unsafe.Add(ref keys, 8));
        state = X86Aes.Encrypt(state, Unsafe.Add(ref keys, 9));
        state = X86Aes.Encrypt(state, Unsafe.Add(ref keys, 10));
        state = X86Aes.Encrypt(state, Unsafe.Add(ref keys, 11));
        state = X86Aes.Encrypt(state, Unsafe.Add(ref keys, 12));
        state = X86Aes.Encrypt(state, Unsafe.Add(ref keys, 13));
        state = X86Aes.EncryptLast(state, Unsafe.Add(ref keys, Rounds256));
        state.CopyTo(output);
    }

    /// <summary>AESE, AESMC, one EOR. Unrolled so the sequence does not depend on the block.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void EncryptArmAes128(ref byte input, Span<byte> output)
    {
        Vector128<byte>[] round = _round;
        Vector128<byte> state = ArmAes.Encrypt(Vector128.LoadUnsafe(ref input), round[0]);
        state = ArmAes.MixColumns(state);
        state = ArmAes.Encrypt(state, round[1]);
        state = ArmAes.MixColumns(state);
        state = ArmAes.Encrypt(state, round[2]);
        state = ArmAes.MixColumns(state);
        state = ArmAes.Encrypt(state, round[3]);
        state = ArmAes.MixColumns(state);
        state = ArmAes.Encrypt(state, round[4]);
        state = ArmAes.MixColumns(state);
        state = ArmAes.Encrypt(state, round[5]);
        state = ArmAes.MixColumns(state);
        state = ArmAes.Encrypt(state, round[6]);
        state = ArmAes.MixColumns(state);
        state = ArmAes.Encrypt(state, round[7]);
        state = ArmAes.MixColumns(state);
        state = ArmAes.Encrypt(state, round[8]);
        state = ArmAes.MixColumns(state);
        state = ArmAes.Encrypt(state, round[9]);
        state = ArmAdvSimd.Xor(state, round[Rounds128]);
        state.CopyTo(output);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void EncryptArmAes256(ref byte input, Span<byte> output)
    {
        Vector128<byte>[] round = _round;
        Vector128<byte> state = ArmAes.Encrypt(Vector128.LoadUnsafe(ref input), round[0]);
        state = ArmAes.MixColumns(state);
        state = ArmAes.Encrypt(state, round[1]);
        state = ArmAes.MixColumns(state);
        state = ArmAes.Encrypt(state, round[2]);
        state = ArmAes.MixColumns(state);
        state = ArmAes.Encrypt(state, round[3]);
        state = ArmAes.MixColumns(state);
        state = ArmAes.Encrypt(state, round[4]);
        state = ArmAes.MixColumns(state);
        state = ArmAes.Encrypt(state, round[5]);
        state = ArmAes.MixColumns(state);
        state = ArmAes.Encrypt(state, round[6]);
        state = ArmAes.MixColumns(state);
        state = ArmAes.Encrypt(state, round[7]);
        state = ArmAes.MixColumns(state);
        state = ArmAes.Encrypt(state, round[8]);
        state = ArmAes.MixColumns(state);
        state = ArmAes.Encrypt(state, round[9]);
        state = ArmAes.MixColumns(state);
        state = ArmAes.Encrypt(state, round[10]);
        state = ArmAes.MixColumns(state);
        state = ArmAes.Encrypt(state, round[11]);
        state = ArmAes.MixColumns(state);
        state = ArmAes.Encrypt(state, round[12]);
        state = ArmAes.MixColumns(state);
        state = ArmAes.Encrypt(state, round[13]);
        state = ArmAdvSimd.Xor(state, round[Rounds256]);
        state.CopyTo(output);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Expand(Vector128<byte> key, Vector128<byte> assist)
    {
        Vector128<byte> word = X86Sse2.Shuffle(assist.AsInt32(), 0xFF).AsByte();
        key = X86Sse2.Xor(key, X86Sse2.ShiftLeftLogical128BitLane(key, 4));
        key = X86Sse2.Xor(key, X86Sse2.ShiftLeftLogical128BitLane(key, 4));
        key = X86Sse2.Xor(key, X86Sse2.ShiftLeftLogical128BitLane(key, 4));
        return X86Sse2.Xor(key, word);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Expand256Pair(ref Vector128<byte> even, ref Vector128<byte> odd, [ConstantExpected] byte rcon)
    {
        even = Expand(even, X86Aes.KeygenAssist(odd, rcon));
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
}
