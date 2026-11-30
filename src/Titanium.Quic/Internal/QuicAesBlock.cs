using System;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Titanium.Quic;

/// <summary>
/// One AES-128 block encryption with the AES-NI instructions. Header protection needs a single
/// 16-byte block per packet, and a cipher context from the platform library costs more than the
/// packet's AEAD. The instructions run in constant time. A CPU without them keeps the platform path.
/// </summary>
internal sealed class QuicAesBlock
{
    private const int Rounds = 10;

    private readonly Vector128<byte>[] _round = new Vector128<byte>[Rounds + 1];

    private QuicAesBlock()
    {
    }

    internal static bool IsSupported => Aes.IsSupported && Sse2.IsSupported;

    /// <summary>Returns null when the instructions are missing or the key is not 16 bytes.</summary>
    internal static QuicAesBlock? TryCreate(ReadOnlySpan<byte> key)
    {
        if (!IsSupported || key.Length != 16)
        {
            return null;
        }

        var block = new QuicAesBlock();
        Vector128<byte> current = Vector128.Create(key);
        block._round[0] = current;
        current = Expand(current, Aes.KeygenAssist(current, 0x01));
        block._round[1] = current;
        current = Expand(current, Aes.KeygenAssist(current, 0x02));
        block._round[2] = current;
        current = Expand(current, Aes.KeygenAssist(current, 0x04));
        block._round[3] = current;
        current = Expand(current, Aes.KeygenAssist(current, 0x08));
        block._round[4] = current;
        current = Expand(current, Aes.KeygenAssist(current, 0x10));
        block._round[5] = current;
        current = Expand(current, Aes.KeygenAssist(current, 0x20));
        block._round[6] = current;
        current = Expand(current, Aes.KeygenAssist(current, 0x40));
        block._round[7] = current;
        current = Expand(current, Aes.KeygenAssist(current, 0x80));
        block._round[8] = current;
        current = Expand(current, Aes.KeygenAssist(current, 0x1B));
        block._round[9] = current;
        current = Expand(current, Aes.KeygenAssist(current, 0x36));
        block._round[10] = current;
        return block;
    }

    /// <summary>Encrypts one 16-byte block.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void Encrypt(ReadOnlySpan<byte> input, Span<byte> output)
    {
        Vector128<byte> state = Sse2.Xor(Vector128.Create(input), _round[0]);
        for (int i = 1; i < Rounds; i++)
        {
            state = Aes.Encrypt(state, _round[i]);
        }

        state = Aes.EncryptLast(state, _round[Rounds]);
        state.CopyTo(output);
    }

    internal void Clear()
    {
        Array.Clear(_round);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Expand(Vector128<byte> key, Vector128<byte> assist)
    {
        Vector128<byte> word = Sse2.Shuffle(assist.AsInt32(), 0xFF).AsByte();
        key = Sse2.Xor(key, Sse2.ShiftLeftLogical128BitLane(key, 4));
        key = Sse2.Xor(key, Sse2.ShiftLeftLogical128BitLane(key, 4));
        key = Sse2.Xor(key, Sse2.ShiftLeftLogical128BitLane(key, 4));
        return Sse2.Xor(key, word);
    }
}
