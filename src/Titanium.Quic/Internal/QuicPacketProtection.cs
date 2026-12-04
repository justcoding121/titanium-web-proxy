using System;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Security.Cryptography;
using Titanium.Tls;

namespace Titanium.Quic;

internal enum QuicHeaderCipher
{
    Aes128 = 0,
    Aes256 = 1,
    ChaCha20 = 2,
}

/// <summary>QUIC v1 Initial secrets and header protection (RFC 9001 sections 5.2 and 5.4).</summary>
internal static class QuicInitial
{
    internal static ReadOnlySpan<byte> Salt =>
    [
        0x38, 0x76, 0x2c, 0xf7, 0xf5, 0x59, 0x34, 0xb3, 0x4d, 0x17,
        0x9a, 0xe6, 0xa4, 0xc8, 0x0c, 0xad, 0xcc, 0xbb, 0x7f, 0x0a,
    ];

    internal static void Derive(ReadOnlySpan<byte> destinationConnectionId, bool client, Span<byte> secret, Span<byte> key, Span<byte> iv, Span<byte> headerProtection)
    {
        Span<byte> initial = stackalloc byte[32];
        TlsHkdf.Extract(HashAlgorithmName.SHA256, destinationConnectionId, Salt, initial);
        TlsHkdf.ExpandLabel(HashAlgorithmName.SHA256, initial, client ? "client in"u8 : "server in"u8, ReadOnlySpan<byte>.Empty, secret);
        CryptographicOperations.ZeroMemory(initial);
        DeriveTraffic(HashAlgorithmName.SHA256, secret, key, iv, headerProtection);
    }

    internal static void DeriveTraffic(HashAlgorithmName hash, ReadOnlySpan<byte> secret, Span<byte> key, Span<byte> iv, Span<byte> headerProtection)
    {
        TlsHkdf.ExpandLabel(hash, secret, "quic key"u8, ReadOnlySpan<byte>.Empty, key);
        TlsHkdf.ExpandLabel(hash, secret, "quic iv"u8, ReadOnlySpan<byte>.Empty, iv);
        TlsHkdf.ExpandLabel(hash, secret, "quic hp"u8, ReadOnlySpan<byte>.Empty, headerProtection);
    }

    internal static void DeriveUpdate(HashAlgorithmName hash, ReadOnlySpan<byte> secret, Span<byte> next)
    {
        TlsHkdf.ExpandLabel(hash, secret, "quic ku"u8, ReadOnlySpan<byte>.Empty, next);
    }
}

/// <summary>Header protection for one key. AES uses one cached cipher. The mask is XOR, so protect and remove share it.</summary>
internal sealed class QuicHeaderProtection : IDisposable
{
    private readonly QuicHeaderCipher _cipher;
    private readonly Aes? _aes;
    private readonly QuicAesBlock? _block;
    private byte[]? _chachaKey;
    private bool _disposed;

    internal QuicHeaderProtection(QuicHeaderCipher cipher, ReadOnlySpan<byte> headerProtectionKey)
    {
        _cipher = cipher;
        if (cipher == QuicHeaderCipher.ChaCha20)
        {
            if (headerProtectionKey.Length != 32)
            {
                throw new ArgumentException("ChaCha20 header protection uses a 32-byte key.", nameof(headerProtectionKey));
            }

            _chachaKey = headerProtectionKey.ToArray();
            return;
        }

        int expected = cipher == QuicHeaderCipher.Aes256 ? 32 : 16;
        if (headerProtectionKey.Length != expected)
        {
            throw new ArgumentException("The AES header-protection key length does not match the cipher.", nameof(headerProtectionKey));
        }

        if (cipher == QuicHeaderCipher.Aes128)
        {
            _block = QuicAesBlock.TryCreate(headerProtectionKey);
            if (_block is not null)
            {
                return;
            }
        }

        _aes = Aes.Create();
        _aes.Key = headerProtectionKey.ToArray();
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool Protect(Span<byte> packet, int packetNumberOffset, ReadOnlySpan<byte> sample)
    {
        return Apply(packet, packetNumberOffset, sample, remove: false);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool Remove(Span<byte> packet, int packetNumberOffset, ReadOnlySpan<byte> sample)
    {
        return Apply(packet, packetNumberOffset, sample, remove: true);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _aes?.Dispose();
        _block?.Clear();
        if (_chachaKey is not null)
        {
            CryptographicOperations.ZeroMemory(_chachaKey);
            _chachaKey = null;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool Apply(Span<byte> packet, int packetNumberOffset, ReadOnlySpan<byte> sample, bool remove)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (sample.Length != 16 || packet.IsEmpty || packetNumberOffset < 1 || packetNumberOffset >= packet.Length)
        {
            return false;
        }

        // AES-NI / AESE: one block in a register, then five XOR bytes. The other eleven mask bytes are never stored.
        if (_block is not null)
        {
            Vector128<byte> mask = _block.Encrypt(Vector128.Create(sample));
            return ApplyMask(packet, packetNumberOffset, mask.GetElement(0), mask.GetElement(1), mask.GetElement(2), mask.GetElement(3), mask.GetElement(4), remove);
        }

        Span<byte> maskBytes = stackalloc byte[5];
        if (!Mask(sample, maskBytes))
        {
            return false;
        }

        return ApplyMask(packet, packetNumberOffset, maskBytes[0], maskBytes[1], maskBytes[2], maskBytes[3], maskBytes[4], remove);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool Mask(ReadOnlySpan<byte> sample, Span<byte> mask)
    {
        if (_cipher == QuicHeaderCipher.ChaCha20)
        {
            Span<byte> block = stackalloc byte[64];
            uint counter = (uint)(sample[0] | (sample[1] << 8) | (sample[2] << 16) | (sample[3] << 24));
            ChaCha20Block.Write(_chachaKey, counter, sample[4..], block);
            block[..5].CopyTo(mask);
            block.Clear();
            return true;
        }

        // Platform AES, used when the CPU has no AES instructions. The block path above does not reach here.
        Span<byte> encrypted = stackalloc byte[16];
        int written = _aes!.EncryptEcb(sample, encrypted, PaddingMode.None);
        if (written < 5)
        {
            encrypted.Clear();
            return false;
        }

        encrypted[..5].CopyTo(mask);
        encrypted.Clear();
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ApplyMask(Span<byte> packet, int packetNumberOffset, byte m0, byte m1, byte m2, byte m3, byte m4, bool remove)
    {
        bool longHeader = (packet[0] & 0x80) != 0;
        byte first = (byte)(m0 & (longHeader ? 0x0f : 0x1f));
        if (!remove)
        {
            int length = (packet[0] & 0x03) + 1;
            if (packet.Length < packetNumberOffset + length)
            {
                return false;
            }

            packet[0] ^= first;
            XorPacketNumber(packet, packetNumberOffset, m1, m2, m3, m4, length);
            return true;
        }

        packet[0] ^= first;
        int revealed = (packet[0] & 0x03) + 1;
        if (packet.Length < packetNumberOffset + revealed)
        {
            packet[0] ^= first;
            return false;
        }

        XorPacketNumber(packet, packetNumberOffset, m1, m2, m3, m4, revealed);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void XorPacketNumber(Span<byte> packet, int packetNumberOffset, byte m1, byte m2, byte m3, byte m4, int length)
    {
        packet[packetNumberOffset] ^= m1;
        if (length > 1)
        {
            packet[packetNumberOffset + 1] ^= m2;
        }

        if (length > 2)
        {
            packet[packetNumberOffset + 2] ^= m3;
        }

        if (length > 3)
        {
            packet[packetNumberOffset + 3] ^= m4;
        }
    }
}
