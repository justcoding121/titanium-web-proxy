using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using Titanium.Tls;

namespace Titanium.Quic;

/// <summary>
/// Packet protection for one direction under one negotiated TLS 1.3 suite. The nonce is the IV exclusive-or the
/// packet number. The suite picks the AEAD, the key length, the header protection cipher, and the key schedule hash.
/// </summary>
internal sealed class QuicPacketProtector : IDisposable
{
    // Either the managed cipher or the platform one, never both. The default is per platform (managed on Linux and macOS, platform on Windows); TITANIUM_MANAGED_AESGCM overrides it both ways, and FIPS mode or a CPU without the instructions always gives the platform cipher. FIPS is checked first.
    private readonly ManagedAesGcm? _managed;
    private readonly OpenSslAesGcm? _openssl;
    private readonly AesGcm? _aead;
    private readonly ChaCha20Poly1305? _chacha;
    private readonly QuicHeaderProtection _header;
    private readonly byte[] _iv = new byte[12];
    private readonly byte[] _nonceScratch = new byte[12];
    private bool _disposed;

    private QuicPacketProtector(QuicProtection protection, ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> headerProtection, bool requireFips = false)
    {
        bool fips = requireFips || FipsEnvironment.IsEnabled();
        if (protection.Cipher == QuicPacketCipher.ChaCha20Poly1305)
        {
            if (fips)
            {
                throw new NotSupportedException("ChaCha20-Poly1305 is not allowed under FIPS policy.");
            }

            _chacha = new ChaCha20Poly1305(key);
        }
        else
        {
            if (!fips)
            {
                // The managed AES-GCM is a 16-byte-key implementation, so AES-256-GCM uses the platform cipher.
                _managed = protection.Cipher == QuicPacketCipher.Aes128Gcm ? ManagedAesGcm.TryCreate(key) : null;
                if (_managed is not null)
                {
                    // EVP sealing sits in front of the managed cipher. Opening stays managed. AES-256-GCM, ChaCha20
                    // and header protection are unchanged. A missing or unusable libcrypto leaves _openssl null.
                    _openssl = OpenSslAesGcm.TryCreate(key);
                }
            }

            if (_managed is null)
            {
                _aead = new AesGcm(key, 16);
            }
        }

        iv.CopyTo(_iv);
        _header = new QuicHeaderProtection(protection.HeaderCipher, headerProtection, fips);
    }

    internal static QuicPacketProtector FromInitial(ReadOnlySpan<byte> destinationConnectionId, bool client, bool requireFips = false)
    {
        Span<byte> secret = stackalloc byte[32];
        Span<byte> key = stackalloc byte[16];
        Span<byte> iv = stackalloc byte[12];
        Span<byte> header = stackalloc byte[16];
        QuicInitial.Derive(destinationConnectionId, client, secret, key, iv, header);
        var protector = new QuicPacketProtector(QuicProtection.Initial, key, iv, header, requireFips);
        CryptographicOperations.ZeroMemory(secret);
        CryptographicOperations.ZeroMemory(key);
        CryptographicOperations.ZeroMemory(header);
        return protector;
    }

    /// <summary>
    /// Installs a first protector for a traffic secret under the negotiated suite. The header protection key comes from
    /// the same secret, so the caller does not keep it. The secret is cut to the suite's hash length first: HKDF uses
    /// the whole span as its key, so a longer buffer with trailing zeros would derive different keys.
    /// </summary>
    /// <param name="trafficSecret">The traffic secret of the negotiated suite.</param>
    /// <param name="protection">The negotiated suite.</param>
    /// <param name="requireFips">True when the effective policy requires FIPS-approved platform crypto only.</param>
    internal static QuicPacketProtector FromSecret(ReadOnlySpan<byte> trafficSecret, in QuicProtection protection, bool requireFips = false)
    {
        ReadOnlySpan<byte> secret = trafficSecret.Length > protection.HashLength ? trafficSecret[..protection.HashLength] : trafficSecret;
        Span<byte> key = stackalloc byte[32];
        Span<byte> iv = stackalloc byte[12];
        Span<byte> header = stackalloc byte[32];
        QuicInitial.DeriveTraffic(protection.Hash, secret, key[..protection.KeyLength], iv, header[..protection.KeyLength]);
        var protector = new QuicPacketProtector(protection, key[..protection.KeyLength], iv, header[..protection.KeyLength], requireFips);
        CryptographicOperations.ZeroMemory(key);
        CryptographicOperations.ZeroMemory(header);
        return protector;
    }

    /// <summary>Key and IV from a traffic secret, with the header-protection key supplied. RFC 9001 section 6.1 keeps that key across an update.</summary>
    /// <param name="trafficSecret">The updated traffic secret.</param>
    /// <param name="protection">The negotiated suite.</param>
    /// <param name="headerProtection">The header protection key installed with the first protector of this level.</param>
    /// <param name="requireFips">True when the effective policy requires FIPS-approved platform crypto only.</param>
    internal static QuicPacketProtector FromTraffic(ReadOnlySpan<byte> trafficSecret, in QuicProtection protection, ReadOnlySpan<byte> headerProtection, bool requireFips = false)
    {
        ReadOnlySpan<byte> secret = trafficSecret.Length > protection.HashLength ? trafficSecret[..protection.HashLength] : trafficSecret;
        Span<byte> key = stackalloc byte[32];
        Span<byte> iv = stackalloc byte[12];
        TlsHkdf.ExpandLabel(protection.Hash, secret, "quic key"u8, ReadOnlySpan<byte>.Empty, key[..protection.KeyLength]);
        TlsHkdf.ExpandLabel(protection.Hash, secret, "quic iv"u8, ReadOnlySpan<byte>.Empty, iv);
        var protector = new QuicPacketProtector(protection, key[..protection.KeyLength], iv, headerProtection, requireFips);
        CryptographicOperations.ZeroMemory(key);
        return protector;
    }

    /// <summary>Convenience overload that seals a single contiguous plaintext span, for tests and non-STREAM callers.</summary>
    internal int Seal(Span<byte> destination, int headerLength, ulong packetNumber, ReadOnlySpan<byte> plaintext)
    {
        byte[] copy = plaintext.ToArray();
        var span = new QuicPlaintextSpan(copy, 0, plaintext.Length, null, 0, null);
        return Seal(destination, headerLength, packetNumber, MemoryMarshal.CreateReadOnlySpan(ref span, 1));
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal int Seal(Span<byte> destination, int headerLength, ulong packetNumber, ReadOnlySpan<QuicPlaintextSpan> plaintext)
    {
        int plaintextLength = 0;
        for (int i = 0; i < plaintext.Length; i++)
        {
            plaintextLength += plaintext[i].Length;
        }

        return Seal(destination, headerLength, packetNumber, plaintext, plaintextLength);
    }

    internal int Seal(Span<byte> destination, int headerLength, ulong packetNumber, ReadOnlySpan<QuicPlaintextSpan> plaintext, int plaintextLength)
        => Seal(destination, headerLength, packetNumber, plaintext, plaintextLength, default);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [SkipLocalsInit]
    internal int Seal(
        Span<byte> destination,
        int headerLength,
        ulong packetNumber,
        ReadOnlySpan<QuicPlaintextSpan> plaintext,
        int plaintextLength,
        in OpenSslAesGcm.EncryptBatch batch)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (headerLength < 1 || destination.Length < headerLength + plaintextLength + 16)
        {
            return 0;
        }

        int packetNumberLength = (destination[0] & 0x03) + 1;
        int packetNumberOffset = headerLength - packetNumberLength;
        if (packetNumberOffset < 1 || packetNumberOffset + 4 + 16 > headerLength + plaintextLength + 16)
        {
            return 0;
        }

        Span<byte> nonce = _nonceScratch;
        Nonce(packetNumber, nonce);
        if (!QuicPathCounters.Enabled)
        {
            return SealFast(destination, headerLength, packetNumberOffset, nonce, plaintext, plaintextLength, batch);
        }

        // PROBE-ONLY. The cipher call is the AEAD. The counter stays off unless the probe set QuicPathCounters.Enabled, and it does not ship as a metric.
        long started = Stopwatch.GetTimestamp();
        Span<byte> tag = destination.Slice(headerLength + plaintextLength, 16);
        if (!EncryptSpans(nonce, plaintext, plaintextLength, destination.Slice(headerLength, plaintextLength), tag, destination[..headerLength], batch))
        {
            destination[..(headerLength + plaintextLength + 16)].Clear();
            return 0;
        }

        QuicPathCounters.AeadSeal(Stopwatch.GetTimestamp() - started, plaintextLength);

        int total = headerLength + plaintextLength + 16;
        if (!_header.Protect(destination[..total], packetNumberOffset, ref destination[packetNumberOffset + 4]))
        {
            return 0;
        }

        return total;
    }

    /// <summary>Acquires one context lease for a batch of seals; a managed protector returns an inactive lease.</summary>
    internal OpenSslAesGcm.EncryptBatch BeginEncryptBatch()
        => _openssl is not null ? _openssl.BeginEncryptBatch() : default;

    /// <summary>True when a leased OpenSSL batch can seal a compact STREAM packet without a span list.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool CanSealCompact(in OpenSslAesGcm.EncryptBatch batch) => _openssl is not null && batch.IsActive;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [SkipLocalsInit]
    private int SealFast(
        Span<byte> destination,
        int headerLength,
        int packetNumberOffset,
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<QuicPlaintextSpan> plaintext,
        int plaintextLength,
        in OpenSslAesGcm.EncryptBatch batch)
    {
        Span<byte> tag = destination.Slice(headerLength + plaintextLength, 16);
        if (!EncryptSpans(nonce, plaintext, plaintextLength, destination.Slice(headerLength, plaintextLength), tag, destination[..headerLength], batch))
        {
            destination[..(headerLength + plaintextLength + 16)].Clear();
            return 0;
        }

        int total = headerLength + plaintextLength + 16;
        if (!_header.Protect(destination[..total], packetNumberOffset, ref destination[packetNumberOffset + 4]))
        {
            return 0;
        }

        return total;
    }

    /// <summary>
    /// Seals one compact 1-RTT STREAM packet from packed STREAM headers and the send-buffer payload, without a span list.
    /// Falls back to the span-list seal when the OpenSSL batch is not active.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [SkipLocalsInit]
    internal int SealCompactOneRtt(
        Span<byte> destination,
        int headerLength,
        ulong packetNumber,
        byte[] streamHeaders,
        int streamHeaderLength,
        ulong streamId,
        QuicSendBuffer send,
        long offset,
        int payloadLength,
        in OpenSslAesGcm.EncryptBatch batch)
    {
        int plaintextLength = streamHeaderLength + payloadLength;
        if (_disposed || headerLength < 1 || destination.Length < headerLength + plaintextLength + 16)
        {
            return 0;
        }

        const int packetNumberLength = 2;
        int packetNumberOffset = headerLength - packetNumberLength;
        if (packetNumberOffset < 1 || packetNumberOffset + 4 + 16 > headerLength + plaintextLength + 16)
        {
            return 0;
        }

        Span<byte> nonce = _nonceScratch;
        Nonce(packetNumber, nonce);
        Span<byte> tag = destination.Slice(headerLength + plaintextLength, 16);
        Span<byte> ciphertext = destination.Slice(headerLength, plaintextLength);
        ReadOnlySpan<byte> aad = destination[..headerLength];
        bool sealedOk;
        if (_openssl is not null && batch.IsActive)
        {
            sealedOk = batch.TryEncryptCompact(new OpenSslAesGcm.CompactEncryptInput
            {
                Nonce = nonce,
                HeaderBuffer = streamHeaders,
                HeaderLength = streamHeaderLength,
                StreamId = streamId,
                Send = send,
                Offset = offset,
                PayloadLength = payloadLength,
                Ciphertext = ciphertext,
                Tag = tag,
                Header = aad,
            });
        }
        else
        {
            return 0;
        }

        if (!sealedOk)
        {
            destination[..(headerLength + plaintextLength + 16)].Clear();
            return 0;
        }

        int total = headerLength + plaintextLength + 16;
        if (!_header.Protect(destination[..total], packetNumberOffset, ref destination[packetNumberOffset + 4]))
        {
            return 0;
        }

        return total;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool Open(Span<byte> packet, int packetNumberOffset, ulong? largest, out ulong packetNumber, Span<byte> plaintext, out int plaintextLength)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        packetNumber = 0;
        plaintextLength = 0;
        if (packetNumberOffset < 1 || packet.Length < packetNumberOffset + 4 + 16)
        {
            return false;
        }

        if (!_header.Remove(packet, packetNumberOffset, packet.Slice(packetNumberOffset + 4, 16)))
        {
            return false;
        }

        int packetNumberLength = (packet[0] & 0x03) + 1;
        if (packet.Length < packetNumberOffset + packetNumberLength + 16)
        {
            return false;
        }

        if (!QuicPacketNumber.TryDecode(largest, packet.Slice(packetNumberOffset, packetNumberLength), out packetNumber))
        {
            return false;
        }

        int headerLength = packetNumberOffset + packetNumberLength;
        int cipherLength = packet.Length - headerLength - 16;
        if (cipherLength < 0 || plaintext.Length < cipherLength)
        {
            return false;
        }

        Span<byte> nonce = stackalloc byte[12];
        Nonce(packetNumber, nonce);
        if (!Decrypt(nonce, packet.Slice(headerLength, cipherLength), packet[^16..], plaintext[..cipherLength], packet[..headerLength]))
        {
            return false;
        }

        plaintextLength = cipherLength;
        return true;
    }

    /// <summary>True when the packet authenticates. A packet that does not leaves the plaintext buffer cleared.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool Decrypt(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> tag, Span<byte> plaintext, ReadOnlySpan<byte> header)
    {
        // PROBE-ONLY. Same counter as Seal: one AEAD open, timed around the cipher call only, off unless the probe enabled it.
        bool probe = QuicPathCounters.Enabled;
        long started = probe ? Stopwatch.GetTimestamp() : 0;
        bool ok;
        if (_chacha is not null)
        {
            try
            {
                _chacha.Decrypt(nonce, ciphertext, tag, plaintext, header);
                ok = true;
            }
            catch (AuthenticationTagMismatchException)
            {
                ok = false;
            }
        }
        else if (_managed is not null)
        {
            ok = _managed.Decrypt(nonce, ciphertext, tag, plaintext, header);
        }
        else
        {
            try
            {
                _aead!.Decrypt(nonce, ciphertext, tag, plaintext, header);
                ok = true;
            }
            catch (AuthenticationTagMismatchException)
            {
                ok = false;
            }
        }

        if (probe)
        {
            QuicPathCounters.AeadOpen(Stopwatch.GetTimestamp() - started, ciphertext.Length);
        }

        return ok;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Encrypt(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> plaintext, Span<byte> ciphertext, Span<byte> tag, ReadOnlySpan<byte> header)
    {
        if (_chacha is not null)
        {
            _chacha.Encrypt(nonce, plaintext, ciphertext, tag, header);
        }
        else
        {
            _aead!.Encrypt(nonce, plaintext, ciphertext, tag, header);
        }
    }

    /// <summary>
    /// Seals a span list. The managed AES-GCM streams each span through one GHASH accumulator, so the plaintext is never
    /// assembled; the platform cipher and ChaCha20Poly1305 assemble a contiguous scratch buffer for the one-shot call.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool EncryptSpans(
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<QuicPlaintextSpan> plaintext,
        int total,
        Span<byte> ciphertext,
        Span<byte> tag,
        ReadOnlySpan<byte> header,
        in OpenSslAesGcm.EncryptBatch batch)
    {
        if (_openssl is not null)
        {
            if (batch.IsFor(_openssl))
            {
                return batch.TryEncryptSpans(nonce, plaintext, total, ciphertext, tag, header);
            }

            return _openssl.TryEncryptSpans(nonce, plaintext, total, ciphertext, tag, header);
        }

        if (_managed is not null)
        {
            ManagedAesGcm.Stream stream = _managed.CreateStream();
            stream.Init(nonce, header);
            int at = 0;
            for (int i = 0; i < plaintext.Length; i++)
            {
                QuicPlaintextSpan span = plaintext[i];
                stream.Process(span.AsSpan(), ciphertext.Slice(at, span.Length));
                at += span.Length;
            }

            stream.Finish(tag);
            return true;
        }

        byte[]? rented = total <= 1500 ? null : ArrayPool<byte>.Shared.Rent(total);
        Span<byte> scratch = rented is null ? stackalloc byte[1500] : rented;
        scratch = scratch[..total];
        int written = 0;
        for (int i = 0; i < plaintext.Length; i++)
        {
            QuicPlaintextSpan span = plaintext[i];
            span.AsSpan().CopyTo(scratch.Slice(written, span.Length));
            written += span.Length;
        }

        Encrypt(nonce, scratch, ciphertext, tag, header);
        CryptographicOperations.ZeroMemory(scratch);
        if (rented is not null)
        {
            ArrayPool<byte>.Shared.Return(rented);
        }

        return true;
    }

    /// <summary>True when this protector seals and opens with the managed AES-GCM and not the platform cipher.</summary>
    internal bool UsesManagedAead => _managed is not null;

    /// <summary>True when this protector uses the platform AES header protection rather than the managed block.</summary>
    internal bool UsesPlatformHeaderProtection => _header.UsesPlatformHeaderProtection;

    /// <summary>True when this protector seals AES-128-GCM through the system libcrypto EVP path.</summary>
    internal bool UsesOpenSslAead => _openssl is not null;

    /// <summary>True when a native seal failed and this protector will not seal again.</summary>
    internal bool SealFailed => _openssl is { Failed: true };

    /// <summary>
    /// Opens a packet without changing it. Only the header bytes up to the packet-number field are copied, so header protection is removed
    /// on that small copy and the ciphertext is read in place from the caller's buffer.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [SkipLocalsInit]
    internal bool OpenFrom(ReadOnlySpan<byte> packet, int packetNumberOffset, ulong? largest, out ulong packetNumber, Span<byte> plaintext, out int plaintextLength, out byte firstByte)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        packetNumber = 0;
        plaintextLength = 0;
        firstByte = 0;
        if (packetNumberOffset < 1 || packet.Length < packetNumberOffset + 4 + 16)
        {
            return false;
        }

        OpenResult opened;
        int copyLength = packetNumberOffset + 4;
        if (copyLength <= 128)
        {
            Span<byte> header = stackalloc byte[128];
            if (!OpenFromHeader(packet, packetNumberOffset, largest, header[..copyLength], plaintext, out opened))
            {
                return false;
            }
        }
        else
        {
            byte[] rented = ArrayPool<byte>.Shared.Rent(copyLength);
            try
            {
                if (!OpenFromHeader(packet, packetNumberOffset, largest, rented.AsSpan(0, copyLength), plaintext, out opened))
                {
                    return false;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        packetNumber = opened.PacketNumber;
        plaintextLength = opened.PlaintextLength;
        firstByte = opened.FirstByte;
        return true;
    }

    private readonly struct OpenResult
    {
        internal readonly ulong PacketNumber;
        internal readonly int PlaintextLength;
        internal readonly byte FirstByte;

        internal OpenResult(ulong packetNumber, int plaintextLength, byte firstByte)
        {
            PacketNumber = packetNumber;
            PlaintextLength = plaintextLength;
            FirstByte = firstByte;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [SkipLocalsInit]
    private bool OpenFromHeader(ReadOnlySpan<byte> packet, int packetNumberOffset, ulong? largest, Span<byte> header, Span<byte> plaintext, out OpenResult result)
    {
        result = default;
        packet[..header.Length].CopyTo(header);
        if (!_header.Remove(header, packetNumberOffset, packet.Slice(header.Length, 16)))
        {
            return false;
        }

        int packetNumberLength = (header[0] & 0x03) + 1;
        if (packet.Length < packetNumberOffset + packetNumberLength + 16)
        {
            return false;
        }

        if (!QuicPacketNumber.TryDecode(largest, header.Slice(packetNumberOffset, packetNumberLength), out ulong packetNumber))
        {
            return false;
        }

        int headerLength = packetNumberOffset + packetNumberLength;
        int cipherLength = packet.Length - headerLength - 16;
        if (cipherLength < 0 || plaintext.Length < cipherLength)
        {
            return false;
        }

        Span<byte> nonce = stackalloc byte[12];
        Nonce(packetNumber, nonce);
        if (!Decrypt(nonce, packet.Slice(headerLength, cipherLength), packet[^16..], plaintext[..cipherLength], header[..headerLength]))
        {
            return false;
        }

        result = new OpenResult(packetNumber, cipherLength, header[0]);
        return true;
    }

    /// <summary>Removes header protection and recovers the packet number. The packet bytes are left unchanged.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool ReadShortHeader(ReadOnlySpan<byte> packet, int packetNumberOffset, ulong? largest, Span<byte> unprotectedHeader, out int headerLength, out ulong packetNumber, out bool keyPhase)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        headerLength = 0;
        packetNumber = 0;
        keyPhase = false;
        if (packetNumberOffset < 1 || packet.Length < packetNumberOffset + 4 + 16)
        {
            return false;
        }

        int copyLength = packetNumberOffset + 4;
        if (unprotectedHeader.Length < copyLength)
        {
            return false;
        }

        packet[..copyLength].CopyTo(unprotectedHeader);
        if (!_header.Remove(unprotectedHeader[..copyLength], packetNumberOffset, packet.Slice(copyLength, 16)))
        {
            return false;
        }

        int packetNumberLength = (unprotectedHeader[0] & 0x03) + 1;
        if (packet.Length < packetNumberOffset + packetNumberLength + 16)
        {
            return false;
        }

        if (!QuicPacketNumber.TryDecode(largest, unprotectedHeader.Slice(packetNumberOffset, packetNumberLength), out packetNumber))
        {
            return false;
        }

        headerLength = packetNumberOffset + packetNumberLength;
        keyPhase = (unprotectedHeader[0] & 0x04) != 0;
        return true;
    }

    /// <summary>Decrypts the body under this protector's key. The header span is the unprotected header, which is the AEAD additional data.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool DecryptBody(ReadOnlySpan<byte> packet, ReadOnlySpan<byte> unprotectedHeader, int headerLength, ulong packetNumber, Span<byte> plaintext, out int plaintextLength)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        plaintextLength = 0;
        if (headerLength < 1 || packet.Length < headerLength + 16)
        {
            return false;
        }

        int cipherLength = packet.Length - headerLength - 16;
        if (cipherLength < 0 || plaintext.Length < cipherLength || unprotectedHeader.Length < headerLength)
        {
            return false;
        }

        Span<byte> nonce = stackalloc byte[12];
        Nonce(packetNumber, nonce);
        if (!Decrypt(nonce, packet.Slice(headerLength, cipherLength), packet[^16..], plaintext[..cipherLength], unprotectedHeader[..headerLength]))
        {
            return false;
        }

        plaintextLength = cipherLength;
        return true;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _aead?.Dispose();
        _chacha?.Dispose();
        _openssl?.Dispose();
        _managed?.Dispose();
        _header.Dispose();
        CryptographicOperations.ZeroMemory(_iv);
        CryptographicOperations.ZeroMemory(_nonceScratch);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Nonce(ulong packetNumber, Span<byte> nonce)
    {
        _iv.AsSpan().CopyTo(nonce);
        nonce[4] ^= (byte)(packetNumber >> 56);
        nonce[5] ^= (byte)(packetNumber >> 48);
        nonce[6] ^= (byte)(packetNumber >> 40);
        nonce[7] ^= (byte)(packetNumber >> 32);
        nonce[8] ^= (byte)(packetNumber >> 24);
        nonce[9] ^= (byte)(packetNumber >> 16);
        nonce[10] ^= (byte)(packetNumber >> 8);
        nonce[11] ^= (byte)packetNumber;
    }
}

internal static class QuicPackets
{
    internal readonly ref struct LongHeaderIds
    {
        internal readonly ReadOnlySpan<byte> Destination;
        internal readonly ReadOnlySpan<byte> Source;
        internal readonly ReadOnlySpan<byte> Token;

        internal LongHeaderIds(ReadOnlySpan<byte> destination, ReadOnlySpan<byte> source, ReadOnlySpan<byte> token)
        {
            Destination = destination;
            Source = source;
            Token = token;
        }
    }

    internal static int SealLong(
        Span<byte> destination,
        QuicPacketKind kind,
        LongHeaderIds ids,
        ulong packetNumber,
        ReadOnlySpan<byte> payload,
        QuicPacketProtector protector,
        int minimumDatagram)
    {
        byte[] copy = payload.ToArray();
        var span = new QuicPlaintextSpan(copy, 0, payload.Length, null, 0, null);
        return SealLong(destination, kind, ids, packetNumber, MemoryMarshal.CreateReadOnlySpan(ref span, 1), protector, minimumDatagram);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static int SealLong(
        Span<byte> destination,
        QuicPacketKind kind,
        LongHeaderIds ids,
        ulong packetNumber,
        ReadOnlySpan<QuicPlaintextSpan> payload,
        QuicPacketProtector protector,
        int minimumDatagram)
    {
        ReadOnlySpan<byte> destinationId = ids.Destination;
        ReadOnlySpan<byte> sourceId = ids.Source;
        ReadOnlySpan<byte> token = ids.Token;
        const int packetNumberLength = 2;
        bool initial = kind == QuicPacketKind.Initial;
        Span<byte> tokenScratch = stackalloc byte[8];
        int tokenField = 0;
        if (initial)
        {
            tokenField = QuicVarInt.Encode((ulong)token.Length, tokenScratch) + token.Length;
        }
        int payloadLength = 0;
        for (int i = 0; i < payload.Length; i++)
        {
            payloadLength += payload[i].Length;
        }

        int lengthField = 1;
        int plainLength = payloadLength;
        Span<byte> lengthScratch = stackalloc byte[8];
        for (int pass = 0; pass < 4; pass++)
        {
            int header = 7 + destinationId.Length + sourceId.Length + tokenField + lengthField + packetNumberLength;
            if (minimumDatagram > header + plainLength + 16)
            {
                plainLength = minimumDatagram - header - 16;
            }

            int needed = QuicVarInt.Encode((ulong)(packetNumberLength + plainLength + 16), lengthScratch);
            if (needed == lengthField)
            {
                break;
            }

            lengthField = needed;
            plainLength = payloadLength;
        }

        int headerLength = 7 + destinationId.Length + sourceId.Length + tokenField + lengthField + packetNumberLength;
        if (destination.Length < headerLength + plainLength + 16 || plainLength < payloadLength)
        {
            return 0;
        }

        byte type = kind switch
        {
            QuicPacketKind.ZeroRtt => 0xD0,
            QuicPacketKind.Handshake => 0xE0,
            _ => 0xC0,
        };
        int at = 0;
        destination[at++] = (byte)(type | (packetNumberLength - 1));
        BinaryPrimitives.WriteUInt32BigEndian(destination[at..], 1);
        at += 4;
        destination[at++] = (byte)destinationId.Length;
        destinationId.CopyTo(destination[at..]);
        at += destinationId.Length;
        destination[at++] = (byte)sourceId.Length;
        sourceId.CopyTo(destination[at..]);
        at += sourceId.Length;
        if (initial)
        {
            at += QuicVarInt.Encode((ulong)token.Length, destination[at..]);
            token.CopyTo(destination[at..]);
            at += token.Length;
        }

        at += QuicVarInt.Encode((ulong)(packetNumberLength + plainLength + 16), destination[at..]);
        for (int i = 0; i < packetNumberLength; i++)
        {
            destination[at + packetNumberLength - 1 - i] = (byte)(packetNumber >> (8 * i));
        }

        at += packetNumberLength;
        // A rented array is dirty. The PADDING frames that fill the tail must be 0x00.
        byte[] rented = ArrayPool<byte>.Shared.Rent(plainLength);
        Span<byte> padded = rented.AsSpan(0, plainLength);
        int written = 0;
        for (int i = 0; i < payload.Length; i++)
        {
            QuicPlaintextSpan span = payload[i];
            span.AsSpan().CopyTo(padded.Slice(written, span.Length));
            written += span.Length;
        }

        padded[payloadLength..].Clear();
        var single = new QuicPlaintextSpan(rented, 0, plainLength, null, 0, null);
        int result = protector.Seal(destination, at, packetNumber, MemoryMarshal.CreateReadOnlySpan(ref single, 1));
        CryptographicOperations.ZeroMemory(padded);
        ArrayPool<byte>.Shared.Return(rented);
        return result;
    }

    internal static int SealShort(
        Span<byte> destination,
        ReadOnlySpan<byte> destinationId,
        ulong packetNumber,
        ReadOnlySpan<byte> payload,
        QuicPacketProtector protector,
        bool keyPhase = false)
    {
        byte[] copy = payload.ToArray();
        var span = new QuicPlaintextSpan(copy, 0, payload.Length, null, 0, null);
        return SealShort(destination, destinationId, packetNumber, MemoryMarshal.CreateReadOnlySpan(ref span, 1), protector, keyPhase);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static int SealShort(
        Span<byte> destination,
        ReadOnlySpan<byte> destinationId,
        ulong packetNumber,
        ReadOnlySpan<QuicPlaintextSpan> payload,
        QuicPacketProtector protector,
        bool keyPhase = false)
        => SealShort(destination, destinationId, packetNumber, payload, protector, keyPhase, default);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [SkipLocalsInit]
    internal static int SealShort(
        Span<byte> destination,
        ReadOnlySpan<byte> destinationId,
        ulong packetNumber,
        ReadOnlySpan<QuicPlaintextSpan> payload,
        QuicPacketProtector protector,
        bool keyPhase,
        in OpenSslAesGcm.EncryptBatch batch)
    {
        const int packetNumberLength = 2;
        int headerLength = 1 + destinationId.Length + packetNumberLength;
        int payloadLength = 0;
        for (int i = 0; i < payload.Length; i++)
        {
            payloadLength += payload[i].Length;
        }

        if (destination.Length < headerLength + payloadLength + 16)
        {
            return 0;
        }

        destination[0] = keyPhase ? (byte)0x45 : (byte)0x41;
        destinationId.CopyTo(destination[1..]);
        int at = 1 + destinationId.Length;
        destination[at] = (byte)(packetNumber >> 8);
        destination[at + 1] = (byte)packetNumber;

        return protector.Seal(destination, headerLength, packetNumber, payload, payloadLength, batch);
    }
}
