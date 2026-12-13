using System;
using System.Security.Cryptography;

namespace Titanium.Quic;

/// <summary>
/// The packet protection one negotiated TLS 1.3 suite needs over QUIC (RFC 9001 section 5). The suite decides the
/// key schedule hash, the AEAD, the packet protection key length, and therefore the header protection cipher:
/// RFC 9001 section 5.4.3 makes the header protection key the same length as the packet protection key.
/// </summary>
internal readonly struct QuicProtection
{
    internal QuicProtection(HashAlgorithmName hash, QuicPacketCipher cipher, int keyLength)
    {
        Hash = hash;
        Cipher = cipher;
        KeyLength = keyLength;
    }

    /// <summary>The hash of the negotiated suite. It drives every <c>quic key</c>, <c>quic iv</c>, and <c>quic ku</c> expansion.</summary>
    internal HashAlgorithmName Hash { get; }

    /// <summary>The AEAD of the negotiated suite.</summary>
    internal QuicPacketCipher Cipher { get; }

    /// <summary>The packet protection key length in bytes. The header protection key is the same length.</summary>
    internal int KeyLength { get; }

    /// <summary>The traffic secret length. SHA-256 gives 32 bytes and SHA-384 gives 48.</summary>
    internal int HashLength => Hash == HashAlgorithmName.SHA384 ? 48 : 32;

    /// <summary>The header protection cipher the key length selects.</summary>
    internal QuicHeaderCipher HeaderCipher => Cipher switch
    {
        QuicPacketCipher.Aes256Gcm => QuicHeaderCipher.Aes256,
        QuicPacketCipher.ChaCha20Poly1305 => QuicHeaderCipher.ChaCha20,
        _ => QuicHeaderCipher.Aes128,
    };

    /// <summary>
    /// RFC 9001 section 6.6: the confidentiality limit is 2^23 for AES-GCM and 2^62 for ChaCha20-Poly1305.
    /// </summary>
    internal ulong ConfidentialityLimit => Cipher == QuicPacketCipher.ChaCha20Poly1305 ? 1UL << 62 : 1UL << 23;

    /// <summary>
    /// RFC 9001 section 6.6: the integrity limit is 2^52 for AES-GCM and 2^36 for ChaCha20-Poly1305.
    /// </summary>
    internal ulong IntegrityLimit => Cipher == QuicPacketCipher.ChaCha20Poly1305 ? 1UL << 36 : 1UL << 52;

    /// <summary>The Initial space is fixed: SHA-256, AES-128-GCM, and a 16-byte key (RFC 9001 section 5.2).</summary>
    internal static QuicProtection Initial { get; } = new(HashAlgorithmName.SHA256, QuicPacketCipher.Aes128Gcm, 16);

    /// <summary>
    /// The protection one TLS 1.3 cipher suite needs. A suite outside the three TLS 1.3 suites cannot be negotiated
    /// over QUIC, so the caller treats it as a protocol error rather than guessing.
    /// </summary>
    /// <param name="cipherSuite">The negotiated TLS cipher suite.</param>
    /// <param name="protection">The protection for that suite.</param>
    /// <returns>True when the suite is one of the three TLS 1.3 suites.</returns>
    internal static bool TryFromCipherSuite(ushort cipherSuite, out QuicProtection protection)
    {
        switch (cipherSuite)
        {
            case 0x1301:
                protection = new QuicProtection(HashAlgorithmName.SHA256, QuicPacketCipher.Aes128Gcm, 16);
                return true;
            case 0x1302:
                protection = new QuicProtection(HashAlgorithmName.SHA384, QuicPacketCipher.Aes256Gcm, 32);
                return true;
            case 0x1303:
                protection = new QuicProtection(HashAlgorithmName.SHA256, QuicPacketCipher.ChaCha20Poly1305, 32);
                return true;
            default:
                protection = Initial;
                return false;
        }
    }
}

/// <summary>The AEAD a negotiated TLS 1.3 suite uses, in the terms the QUIC packet protector needs.</summary>
internal enum QuicPacketCipher
{
    /// <summary>AES-128-GCM. The TLS suite is <c>TLS_AES_128_GCM_SHA256</c>.</summary>
    Aes128Gcm = 0,

    /// <summary>AES-256-GCM. The TLS suite is <c>TLS_AES_256_GCM_SHA384</c>.</summary>
    Aes256Gcm = 1,

    /// <summary>ChaCha20-Poly1305. The TLS suite is <c>TLS_CHACHA20_POLY1305_SHA256</c>.</summary>
    ChaCha20Poly1305 = 2,
}
