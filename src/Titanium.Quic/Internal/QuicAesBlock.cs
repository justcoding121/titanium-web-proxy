using System;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using Titanium.Tls;
using ArmAdvSimd = System.Runtime.Intrinsics.Arm.AdvSimd;
using ArmAes = System.Runtime.Intrinsics.Arm.Aes;
using X86Aes = System.Runtime.Intrinsics.X86.Aes;
using X86Sse2 = System.Runtime.Intrinsics.X86.Sse2;

namespace Titanium.Quic;

/// <summary>
/// One AES-128 block encryption. Header protection needs a single 16-byte block per packet, and a cipher context from the platform library costs more
/// than the packet's AEAD. x86 uses AES-NI. Arm64 uses AESE and AESMC, with the SubWord key expansion <see cref="ManagedAesGcm"/> already implements.
/// Both instruction paths are a fixed sequence: no table lookup and no branch on the key or the block. A CPU without the instructions keeps the platform path.
/// </summary>
internal sealed class QuicAesBlock
{
    private const int Rounds = 10;

    private readonly Vector128<byte>[] _round = new Vector128<byte>[Rounds + 1];

    private QuicAesBlock()
    {
    }

    internal static bool IsSupported =>
        (X86Aes.IsSupported && X86Sse2.IsSupported) || (ArmAes.IsSupported && ArmAdvSimd.IsSupported);

    /// <summary>True when this block encrypts with the Arm instructions. The x86 path and a failed create are not this.</summary>
    internal bool UsesArmInstructions { get; private set; }

    /// <summary>Returns null when the instructions are missing or the key is not 16 bytes.</summary>
    internal static QuicAesBlock? TryCreate(ReadOnlySpan<byte> key)
    {
        if (!IsSupported || key.Length != 16)
        {
            return null;
        }

        var block = new QuicAesBlock();
        if (X86Aes.IsSupported && X86Sse2.IsSupported)
        {
            ExpandX86(block, key);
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
        // The feature check is constant for the process. Each side is a fixed instruction sequence.
        if (X86Aes.IsSupported)
        {
            EncryptX86(input, output);
            return;
        }

        EncryptArm(input, output);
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

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void EncryptX86(ReadOnlySpan<byte> input, Span<byte> output)
    {
        Vector128<byte> state = X86Sse2.Xor(Vector128.Create(input), _round[0]);
        for (int i = 1; i < Rounds; i++)
        {
            state = X86Aes.Encrypt(state, _round[i]);
        }

        state = X86Aes.EncryptLast(state, _round[Rounds]);
        state.CopyTo(output);
    }

    /// <summary>Ten AESE, nine AESMC, one EOR. Unrolled so the sequence does not depend on the block.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void EncryptArm(ReadOnlySpan<byte> input, Span<byte> output)
    {
        Vector128<byte>[] round = _round;
        Vector128<byte> state = ArmAes.Encrypt(Vector128.Create(input), round[0]);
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
        state = ArmAdvSimd.Xor(state, round[10]);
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
}
