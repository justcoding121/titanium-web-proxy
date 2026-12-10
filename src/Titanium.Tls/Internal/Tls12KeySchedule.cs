using System;
using System.Security.Cryptography;

namespace Titanium.Tls;

/// <summary>
/// TLS 1.2 master secret, extended master secret, and key expansion
/// (RFC 5246 sections 5, 6.3, and 7.4.9; RFC 7627).
/// </summary>
internal sealed class Tls12KeySchedule : IDisposable
{
    private readonly HashAlgorithmName _hash;
    private readonly SecretBuffer _master;
    private bool _masterReady;
    private bool _disposed;

    internal Tls12KeySchedule(HashAlgorithmName hash)
    {
        if (hash != HashAlgorithmName.SHA256 && hash != HashAlgorithmName.SHA384)
        {
            throw new ArgumentOutOfRangeException(nameof(hash));
        }

        _hash = hash;
        _master = new SecretBuffer(48);
    }

    private int HashLength => _hash == HashAlgorithmName.SHA256 ? 32 : 48;

    internal bool MasterIsZeroed => _master.IsZeroed;

    internal static bool TryGetSuiteInfo(
        ushort cipher,
        out HashAlgorithmName hash,
        out TlsAeadSuite aead,
        out int keyLength,
        out int fixedIvLength,
        out bool isEcdsa)
    {
        switch (cipher)
        {
            case 0xC02B:
                hash = HashAlgorithmName.SHA256;
                aead = TlsAeadSuite.Aes128Gcm;
                keyLength = 16;
                fixedIvLength = 4;
                isEcdsa = true;
                return true;
            case 0xC02F:
                hash = HashAlgorithmName.SHA256;
                aead = TlsAeadSuite.Aes128Gcm;
                keyLength = 16;
                fixedIvLength = 4;
                isEcdsa = false;
                return true;
            case 0xC02C:
                hash = HashAlgorithmName.SHA384;
                aead = TlsAeadSuite.Aes256Gcm;
                keyLength = 32;
                fixedIvLength = 4;
                isEcdsa = true;
                return true;
            case 0xC030:
                hash = HashAlgorithmName.SHA384;
                aead = TlsAeadSuite.Aes256Gcm;
                keyLength = 32;
                fixedIvLength = 4;
                isEcdsa = false;
                return true;
            case 0xCCA9:
                hash = HashAlgorithmName.SHA256;
                aead = TlsAeadSuite.ChaCha20Poly1305;
                keyLength = 32;
                fixedIvLength = 12;
                isEcdsa = true;
                return true;
            case 0xCCA8:
                hash = HashAlgorithmName.SHA256;
                aead = TlsAeadSuite.ChaCha20Poly1305;
                keyLength = 32;
                fixedIvLength = 12;
                isEcdsa = false;
                return true;
            default:
                hash = default;
                aead = default;
                keyLength = 0;
                fixedIvLength = 0;
                isEcdsa = false;
                return false;
        }
    }

    internal void ComputeMasterSecret(ReadOnlySpan<byte> premasterSecret, ReadOnlySpan<byte> clientRandom, ReadOnlySpan<byte> serverRandom)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        RequireRandom(clientRandom, nameof(clientRandom));
        RequireRandom(serverRandom, nameof(serverRandom));
        Span<byte> seed = stackalloc byte[64];
        try
        {
            clientRandom.CopyTo(seed);
            serverRandom.CopyTo(seed[32..]);
            Tls12Prf.Derive(_hash, premasterSecret, Tls12Prf.MasterSecretLabel, seed, _master.Span);
            _masterReady = true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }
    }

    internal void ComputeExtendedMasterSecret(ReadOnlySpan<byte> premasterSecret, ReadOnlySpan<byte> sessionHash)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (sessionHash.Length != HashLength)
        {
            throw new ArgumentException("Session hash must be one hash length.", nameof(sessionHash));
        }

        Tls12Prf.Derive(_hash, premasterSecret, Tls12Prf.ExtendedMasterSecretLabel, sessionHash, _master.Span);
        _masterReady = true;
    }

    internal void ImportMasterSecret(ReadOnlySpan<byte> master)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (master.Length != 48)
        {
            throw new ArgumentException("A TLS 1.2 master secret is 48 bytes.", nameof(master));
        }

        master.CopyTo(_master.Span);
        _masterReady = true;
    }

    internal void CopyMasterSecret(Span<byte> destination)
    {
        EnsureReady();
        if (destination.Length != 48)
        {
            throw new ArgumentException("A TLS 1.2 master secret is 48 bytes.", nameof(destination));
        }

        _master.Span.CopyTo(destination);
    }

    internal void ExpandKeyBlock(
        ReadOnlySpan<byte> serverRandom,
        ReadOnlySpan<byte> clientRandom,
        Span<byte> clientWriteKey,
        Span<byte> serverWriteKey,
        Span<byte> clientWriteIv,
        Span<byte> serverWriteIv)
    {
        EnsureReady();
        RequireRandom(serverRandom, nameof(serverRandom));
        RequireRandom(clientRandom, nameof(clientRandom));
        int keyLength = clientWriteKey.Length;
        int ivLength = clientWriteIv.Length;
        if (serverWriteKey.Length != keyLength || serverWriteIv.Length != ivLength)
        {
            throw new ArgumentException("Client and server write lengths must match.");
        }

        int total = (keyLength + ivLength) * 2;
        if (total is <= 0 or > 88)
        {
            throw new ArgumentOutOfRangeException(nameof(clientWriteKey));
        }

        Span<byte> seed = stackalloc byte[64];
        Span<byte> block = stackalloc byte[88];
        try
        {
            // RFC 5246 section 6.3: key expansion seed is server random, then client random.
            serverRandom.CopyTo(seed);
            clientRandom.CopyTo(seed[32..]);
            Tls12Prf.Derive(_hash, _master.Span, Tls12Prf.KeyExpansionLabel, seed, block[..total]);
            block[..keyLength].CopyTo(clientWriteKey);
            block.Slice(keyLength, keyLength).CopyTo(serverWriteKey);
            int ivAt = keyLength * 2;
            block.Slice(ivAt, ivLength).CopyTo(clientWriteIv);
            block.Slice(ivAt + ivLength, ivLength).CopyTo(serverWriteIv);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
            CryptographicOperations.ZeroMemory(block);
        }
    }

    internal void ComputeFinishedVerifyData(bool isClient, ReadOnlySpan<byte> transcriptHash, Span<byte> destination)
    {
        EnsureReady();
        if (transcriptHash.Length != HashLength)
        {
            throw new ArgumentException("Transcript hash must be one hash length.", nameof(transcriptHash));
        }

        if (destination.Length != 12)
        {
            throw new ArgumentException("Finished verify_data is 12 bytes.", nameof(destination));
        }

        ReadOnlySpan<byte> label = isClient ? Tls12Prf.ClientFinishedLabel : Tls12Prf.ServerFinishedLabel;
        Tls12Prf.Derive(_hash, _master.Span, label, transcriptHash, destination);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _master.Dispose();
    }

    private void EnsureReady()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_masterReady)
        {
            throw new InvalidOperationException("The master secret is not ready.");
        }
    }

    private static void RequireRandom(ReadOnlySpan<byte> random, string name)
    {
        if (random.Length != 32)
        {
            throw new ArgumentException("TLS random values are 32 bytes.", name);
        }
    }
}
