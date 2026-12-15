using System;
using System.Security.Cryptography;

namespace Titanium.Tls;

/// <summary>
/// TLS 1.3 HKDF-Expand-Label and Derive-Secret (RFC 8446 section 7.1).
/// Calls are synchronous. The label is the short label, without the "tls13 " prefix.
/// </summary>
internal static class TlsHkdf
{
    private static ReadOnlySpan<byte> LabelPrefix => "tls13 "u8;

    // Transcript-Hash of an empty message, which RFC 8446 section 7.1 feeds to every "derived" step.
    // A handshake asks for it four times, so it is stored rather than hashed again each time.
    private static ReadOnlySpan<byte> EmptySha256 =>
    [
        0xE3, 0xB0, 0xC4, 0x42, 0x98, 0xFC, 0x1C, 0x14, 0x9A, 0xFB, 0xF4, 0xC8, 0x99, 0x6F, 0xB9, 0x24,
        0x27, 0xAE, 0x41, 0xE4, 0x64, 0x9B, 0x93, 0x4C, 0xA4, 0x95, 0x99, 0x1B, 0x78, 0x52, 0xB8, 0x55,
    ];

    private static ReadOnlySpan<byte> EmptySha384 =>
    [
        0x38, 0xB0, 0x60, 0xA7, 0x51, 0xAC, 0x96, 0x38, 0x4C, 0xD9, 0x32, 0x7E, 0xB1, 0xB1, 0xE3, 0x6A,
        0x21, 0xFD, 0xB7, 0x11, 0x14, 0xBE, 0x07, 0x43, 0x4C, 0x0C, 0xC7, 0xBF, 0x63, 0xF6, 0xE1, 0xDA,
        0x27, 0x4E, 0xDE, 0xBF, 0xE7, 0x6F, 0x65, 0xFB, 0xD5, 0x1A, 0xD2, 0xF1, 0x48, 0x98, 0xB9, 0x5B,
    ];

    /// <summary>
    /// The stored transcript hash of the empty string for <paramref name="hash"/>, one hash length long.
    /// Callers copy it; the span refers to a static buffer and must not be written.
    /// </summary>
    internal static ReadOnlySpan<byte> EmptyHash(HashAlgorithmName hash)
    {
        if (hash == HashAlgorithmName.SHA256)
        {
            return EmptySha256;
        }

        if (hash == HashAlgorithmName.SHA384)
        {
            return EmptySha384;
        }

        throw new ArgumentException("TLS 1.3 uses SHA-256 or SHA-384.", nameof(hash));
    }

    internal static int HashLength(HashAlgorithmName hash)
    {
        if (hash == HashAlgorithmName.SHA256)
        {
            return 32;
        }

        if (hash == HashAlgorithmName.SHA384)
        {
            return 48;
        }

        throw new ArgumentException("TLS 1.3 uses SHA-256 or SHA-384.", nameof(hash));
    }

    internal static void Extract(HashAlgorithmName hash, ReadOnlySpan<byte> ikm, ReadOnlySpan<byte> salt, Span<byte> prk)
    {
        HKDF.Extract(hash, ikm, salt, prk);
    }

    internal static void ExpandLabel(
        HashAlgorithmName hash,
        ReadOnlySpan<byte> secret,
        ReadOnlySpan<byte> label,
        ReadOnlySpan<byte> context,
        Span<byte> output)
    {
        if (label.Length > 249)
        {
            throw new ArgumentException("TLS 1.3 labels are at most 249 bytes.", nameof(label));
        }

        if (context.Length > 255)
        {
            throw new ArgumentException("HKDF label context is at most 255 bytes.", nameof(context));
        }

        if (output.Length > ushort.MaxValue)
        {
            throw new ArgumentException("HKDF output is at most 65535 bytes.", nameof(output));
        }

        int infoLength = 2 + 1 + LabelPrefix.Length + label.Length + 1 + context.Length;
        if (output.Length <= HashLength(hash))
        {
            // HKDF-Expand of at most one block is HMAC(secret, info || 0x01).
            Span<byte> message = stackalloc byte[infoLength + 1];
            WriteInfo(message[..infoLength], output.Length, label, context);
            message[infoLength] = 1;
            Span<byte> block = stackalloc byte[HashLength(hash)];
            if (hash == HashAlgorithmName.SHA256)
            {
                HMACSHA256.HashData(secret, message, block);
            }
            else
            {
                HMACSHA384.HashData(secret, message, block);
            }

            block[..output.Length].CopyTo(output);
            // Stryker disable once statement: the temporary is not read after the bytes are copied
            CryptographicOperations.ZeroMemory(block);
            return;
        }

        Span<byte> info = infoLength <= 512 ? stackalloc byte[infoLength] : new byte[infoLength];
        WriteInfo(info, output.Length, label, context);
        HKDF.Expand(hash, secret, output, info);
    }

    internal static void Hash(HashAlgorithmName hash, ReadOnlySpan<byte> data, Span<byte> destination)
    {
        int hashLength = HashLength(hash);
        if (destination.Length < hashLength)
        {
            throw new ArgumentException("Destination is shorter than the hash.", nameof(destination));
        }

        if (hash == HashAlgorithmName.SHA256)
        {
            SHA256.HashData(data, destination[..hashLength]);
            return;
        }

        SHA384.HashData(data, destination[..hashLength]);
    }

    internal static void DeriveSecret(
        HashAlgorithmName hash,
        ReadOnlySpan<byte> secret,
        ReadOnlySpan<byte> label,
        ReadOnlySpan<byte> transcriptHash,
        Span<byte> output)
    {
        ExpandLabel(hash, secret, label, transcriptHash, output);
    }

    private static void WriteInfo(Span<byte> info, int length, ReadOnlySpan<byte> label, ReadOnlySpan<byte> context)
    {
        // Stryker disable once bitwise: this byte matches for a non-negative value under the shift width
        info[0] = (byte)(length >> 8);
        info[1] = (byte)length;
        int labelLength = LabelPrefix.Length + label.Length;
        info[2] = (byte)labelLength;
        LabelPrefix.CopyTo(info.Slice(3));
        label.CopyTo(info.Slice(3 + LabelPrefix.Length));
        int contextAt = 3 + labelLength;
        info[contextAt] = (byte)context.Length;
        context.CopyTo(info.Slice(contextAt + 1));
    }
}
