using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Titanium.Tls;

namespace Titanium.Quic;

/// <summary>AES-128-GCM packet protection for one direction. The nonce is the IV exclusive-or the packet number.</summary>
internal sealed class QuicPacketProtector : IDisposable
{
    // Either the managed cipher or the platform one, never both. The default is per platform (managed on Linux and macOS, platform on Windows); TITANIUM_MANAGED_AESGCM overrides it both ways, and FIPS mode or a CPU without the instructions always gives the platform cipher. FIPS is checked first.
    private readonly ManagedAesGcm? _managed;
    private readonly AesGcm? _aead;
    private readonly QuicHeaderProtection _header;
    private readonly byte[] _iv = new byte[12];
    private bool _disposed;

    private QuicPacketProtector(ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> headerProtection)
    {
        _managed = ManagedAesGcm.TryCreate(key);
        if (_managed is null)
        {
            _aead = new AesGcm(key, 16);
        }

        iv.CopyTo(_iv);
        _header = new QuicHeaderProtection(QuicHeaderCipher.Aes128, headerProtection);
    }

    internal static QuicPacketProtector FromInitial(ReadOnlySpan<byte> destinationConnectionId, bool client)
    {
        Span<byte> secret = stackalloc byte[32];
        Span<byte> key = stackalloc byte[16];
        Span<byte> iv = stackalloc byte[12];
        Span<byte> header = stackalloc byte[16];
        QuicInitial.Derive(destinationConnectionId, client, secret, key, iv, header);
        var protector = new QuicPacketProtector(key, iv, header);
        CryptographicOperations.ZeroMemory(secret);
        CryptographicOperations.ZeroMemory(key);
        CryptographicOperations.ZeroMemory(header);
        return protector;
    }

    internal static QuicPacketProtector FromSecret(ReadOnlySpan<byte> trafficSecret)
    {
        Span<byte> key = stackalloc byte[16];
        Span<byte> iv = stackalloc byte[12];
        Span<byte> header = stackalloc byte[16];
        QuicInitial.DeriveTraffic(HashAlgorithmName.SHA256, trafficSecret, key, iv, header);
        var protector = new QuicPacketProtector(key, iv, header);
        CryptographicOperations.ZeroMemory(key);
        CryptographicOperations.ZeroMemory(header);
        return protector;
    }

    /// <summary>Key and IV from a traffic secret, with the header-protection key supplied. RFC 9001 section 6.1 keeps that key across an update.</summary>
    internal static QuicPacketProtector FromTraffic(ReadOnlySpan<byte> trafficSecret, ReadOnlySpan<byte> headerProtection)
    {
        Span<byte> key = stackalloc byte[16];
        Span<byte> iv = stackalloc byte[12];
        TlsHkdf.ExpandLabel(HashAlgorithmName.SHA256, trafficSecret, "quic key"u8, ReadOnlySpan<byte>.Empty, key);
        TlsHkdf.ExpandLabel(HashAlgorithmName.SHA256, trafficSecret, "quic iv"u8, ReadOnlySpan<byte>.Empty, iv);
        var protector = new QuicPacketProtector(key, iv, headerProtection);
        CryptographicOperations.ZeroMemory(key);
        return protector;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal int Seal(Span<byte> destination, int headerLength, ulong packetNumber, ReadOnlySpan<byte> plaintext)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (headerLength < 1 || destination.Length < headerLength + plaintext.Length + 16)
        {
            return 0;
        }

        int packetNumberLength = (destination[0] & 0x03) + 1;
        int packetNumberOffset = headerLength - packetNumberLength;
        if (packetNumberOffset < 1 || packetNumberOffset + 4 + 16 > headerLength + plaintext.Length + 16)
        {
            return 0;
        }

        Span<byte> nonce = stackalloc byte[12];
        Nonce(packetNumber, nonce);
        Span<byte> tag = destination.Slice(headerLength + plaintext.Length, 16);
        // PROBE-ONLY. The cipher call is the AEAD. The counter stays off unless the probe set QuicPathCounters.Enabled, and it does not ship as a metric.
        bool probe = QuicPathCounters.Enabled;
        long started = probe ? Stopwatch.GetTimestamp() : 0;
        if (_managed is not null)
        {
            _managed.Encrypt(nonce, plaintext, destination.Slice(headerLength, plaintext.Length), tag, destination[..headerLength]);
        }
        else
        {
            _aead!.Encrypt(nonce, plaintext, destination.Slice(headerLength, plaintext.Length), tag, destination[..headerLength]);
        }

        if (probe)
        {
            QuicPathCounters.AeadSeal(Stopwatch.GetTimestamp() - started, plaintext.Length);
        }

        int total = headerLength + plaintext.Length + 16;
        if (!_header.Protect(destination[..total], packetNumberOffset, destination.Slice(packetNumberOffset + 4, 16)))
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

        Span<byte> sample = stackalloc byte[16];
        packet.Slice(packetNumberOffset + 4, 16).CopyTo(sample);
        if (!_header.Remove(packet, packetNumberOffset, sample))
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
        if (_managed is not null)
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

    /// <summary>True when this protector seals and opens with the managed AES-GCM and not the platform cipher.</summary>
    internal bool UsesManagedAead => _managed is not null;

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

        int copyLength = packetNumberOffset + 4;
        Span<byte> header = copyLength <= 128 ? stackalloc byte[128] : new byte[copyLength];
        header = header[..copyLength];
        packet[..copyLength].CopyTo(header);
        if (!_header.Remove(header, packetNumberOffset, packet.Slice(copyLength, 16)))
        {
            return false;
        }

        int packetNumberLength = (header[0] & 0x03) + 1;
        if (packet.Length < packetNumberOffset + packetNumberLength + 16)
        {
            return false;
        }

        if (!QuicPacketNumber.TryDecode(largest, header.Slice(packetNumberOffset, packetNumberLength), out packetNumber))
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

        firstByte = header[0];
        plaintextLength = cipherLength;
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
        _managed?.Dispose();
        _header.Dispose();
        CryptographicOperations.ZeroMemory(_iv);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Nonce(ulong packetNumber, Span<byte> nonce)
    {
        _iv.AsSpan().CopyTo(nonce);
        for (int i = 0; i < 8; i++)
        {
            nonce[11 - i] ^= (byte)(packetNumber >> (8 * i));
        }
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

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static int SealLong(
        Span<byte> destination,
        QuicPacketKind kind,
        LongHeaderIds ids,
        ulong packetNumber,
        ReadOnlySpan<byte> payload,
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
        int lengthField = 1;
        int plainLength = payload.Length;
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
            plainLength = payload.Length;
        }

        int headerLength = 7 + destinationId.Length + sourceId.Length + tokenField + lengthField + packetNumberLength;
        if (destination.Length < headerLength + plainLength + 16 || plainLength < payload.Length)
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
        byte[]? rented = plainLength <= 1500 ? null : ArrayPool<byte>.Shared.Rent(plainLength);
        Span<byte> padded = rented is null ? stackalloc byte[1500] : rented;
        padded = padded[..plainLength];
        payload.CopyTo(padded);
        padded[payload.Length..].Clear();
        int written = protector.Seal(destination, at, packetNumber, padded);
        CryptographicOperations.ZeroMemory(padded);
        if (rented is not null)
        {
            ArrayPool<byte>.Shared.Return(rented);
        }

        return written;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static int SealShort(
        Span<byte> destination,
        ReadOnlySpan<byte> destinationId,
        ulong packetNumber,
        ReadOnlySpan<byte> payload,
        QuicPacketProtector protector,
        bool keyPhase = false)
    {
        const int packetNumberLength = 2;
        int headerLength = 1 + destinationId.Length + packetNumberLength;
        if (destination.Length < headerLength + payload.Length + 16)
        {
            return 0;
        }

        destination[0] = (byte)(0x40 | (packetNumberLength - 1));
        if (keyPhase)
        {
            destination[0] |= 0x04;
        }
        destinationId.CopyTo(destination[1..]);
        int at = 1 + destinationId.Length;
        for (int i = 0; i < packetNumberLength; i++)
        {
            destination[at + packetNumberLength - 1 - i] = (byte)(packetNumber >> (8 * i));
        }

        return protector.Seal(destination, headerLength, packetNumber, payload);
    }
}
