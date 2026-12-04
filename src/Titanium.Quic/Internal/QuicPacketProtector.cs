using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace Titanium.Quic;

/// <summary>AES-128-GCM packet protection for one direction. The nonce is the IV exclusive-or the packet number.</summary>
internal sealed class QuicPacketProtector : IDisposable
{
    // Either the managed cipher or the platform one, never both. The default is per platform (managed on Linux and macOS, platform on Windows); TITANIUM_MANAGED_AESGCM overrides it both ways, and FIPS mode or a CPU without the instructions always gives the platform cipher. FIPS is checked first.
    private readonly QuicManagedAesGcm? _managed;
    private readonly AesGcm? _aead;
    private readonly QuicHeaderProtection _header;
    private uint _ivPrefix;
    private ulong _ivTail;
    private bool _disposed;

    private QuicPacketProtector(ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> headerProtection)
    {
        _managed = QuicManagedAesGcm.TryCreate(key);
        if (_managed is null)
        {
            _aead = new AesGcm(key, 16);
        }

        // The nonce is the 12-byte IV with the packet number XOR-ed into the last eight bytes, big endian.
        // CopyTo into a 12-byte buffer is what a longer IV used to reject, and what a shorter one used to zero-pad.
        Span<byte> ivBytes = stackalloc byte[12];
        iv.CopyTo(ivBytes);
        _ivPrefix = BinaryPrimitives.ReadUInt32BigEndian(ivBytes);
        _ivTail = BinaryPrimitives.ReadUInt64BigEndian(ivBytes.Slice(4));
        CryptographicOperations.ZeroMemory(ivBytes);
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

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal int Seal(Span<byte> destination, int headerLength, ulong packetNumber, ReadOnlySpan<byte> plaintext)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int payloadLength = plaintext.Length;
        int total = headerLength + payloadLength + 16;
        if (headerLength < 1 || destination.Length < total)
        {
            return 0;
        }

        int packetNumberLength = (destination[0] & 0x03) + 1;
        int packetNumberOffset = headerLength - packetNumberLength;
        int sampleAt = packetNumberOffset + 4;
        if (packetNumberOffset < 1 || sampleAt + 16 > total)
        {
            return 0;
        }

        Span<byte> packet = destination[..total];
        Span<byte> nonce = stackalloc byte[12];
        Nonce(packetNumber, nonce);
        Span<byte> ciphertext = packet.Slice(headerLength, payloadLength);
        Span<byte> tag = packet.Slice(headerLength + payloadLength, 16);
        ReadOnlySpan<byte> associated = packet[..headerLength];
        // PROBE-ONLY. The cipher call is the AEAD. The counter stays off unless the probe set QuicPathCounters.Enabled, and it does not ship as a metric.
        bool probe = QuicPathCounters.Enabled;
        long started = probe ? Stopwatch.GetTimestamp() : 0;
        if (_managed is not null)
        {
            _managed.Encrypt(nonce, plaintext, ciphertext, tag, associated);
        }
        else
        {
            _aead!.Encrypt(nonce, plaintext, ciphertext, tag, associated);
        }

        if (probe)
        {
            QuicPathCounters.AeadSeal(Stopwatch.GetTimestamp() - started, payloadLength);
        }

        if (!_header.Protect(packet, packetNumberOffset, packet.Slice(sampleAt, 16)))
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
        // The sample starts four bytes after the packet number and is not written by header removal, so it is read in place.
        int sampleAt = packetNumberOffset + 4;
        if (packetNumberOffset < 1 || packet.Length < sampleAt + 16)
        {
            return false;
        }

        if (!_header.Remove(packet, packetNumberOffset, packet.Slice(sampleAt, 16)))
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

    /// <summary>
    /// True when the packet authenticates. A packet that does not leaves <paramref name="plaintext"/> cleared.
    /// The caller passes only the ciphertext-length prefix, which is the region a failed open clears.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool Decrypt(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> tag, Span<byte> plaintext, ReadOnlySpan<byte> header)
    {
        // PROBE-ONLY. Same counter as Seal: one AEAD open, timed around the cipher call only, off unless the probe enabled it.
        // The platform cipher's tag mismatch is a throw. That handler lives in its own method so this one, the managed path, stays straight-line.
        bool probe = QuicPathCounters.Enabled;
        long started = probe ? Stopwatch.GetTimestamp() : 0;
        bool ok = _managed is not null
            ? _managed.Decrypt(nonce, ciphertext, tag, plaintext, header)
            : DecryptWithPlatform(nonce, ciphertext, tag, plaintext, header);
        if (probe)
        {
            QuicPathCounters.AeadOpen(Stopwatch.GetTimestamp() - started, ciphertext.Length);
        }

        return ok;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool DecryptWithPlatform(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> tag, Span<byte> plaintext, ReadOnlySpan<byte> header)
    {
        try
        {
            _aead!.Decrypt(nonce, ciphertext, tag, plaintext, header);
            return true;
        }
        catch (AuthenticationTagMismatchException)
        {
            // The managed cipher clears this span itself. The platform cipher does not, so a failed open still wipes the same bytes.
            CryptographicOperations.ZeroMemory(plaintext);
            return false;
        }
    }

    /// <summary>True when this protector seals and opens with the managed AES-GCM and not the platform cipher.</summary>
    internal bool UsesManagedAead => _managed is not null;

    /// <summary>
    /// Opens a packet without changing it. Only the header bytes up to the packet-number field are copied, so header protection is removed
    /// on that small copy and the ciphertext is read in place from the caller's buffer.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool OpenFrom(ReadOnlySpan<byte> packet, int packetNumberOffset, ulong? largest, out ulong packetNumber, Span<byte> plaintext, out int plaintextLength, out byte firstByte)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        packetNumber = 0;
        plaintextLength = 0;
        firstByte = 0;
        // The sample starts four bytes after the packet number. Only the header up to that point is copied; the ciphertext stays in the caller's buffer.
        int sampleAt = packetNumberOffset + 4;
        if (packetNumberOffset < 1 || packet.Length < sampleAt + 16)
        {
            return false;
        }

        int copyLength = sampleAt;
        // A 1-RTT header with an 8-byte connection id is 13 bytes, so the bulk path zeros 32 bytes rather than 128.
        Span<byte> header = copyLength <= 32
            ? stackalloc byte[32]
            : copyLength <= 128
                ? stackalloc byte[128]
                : new byte[copyLength];
        header = header[..copyLength];
        packet[..copyLength].CopyTo(header);
        if (!_header.Remove(header, packetNumberOffset, packet.Slice(sampleAt, 16)))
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
        _ivPrefix = 0;
        _ivTail = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Nonce(ulong packetNumber, Span<byte> nonce)
    {
        BinaryPrimitives.WriteUInt32BigEndian(nonce, _ivPrefix);
        BinaryPrimitives.WriteUInt64BigEndian(nonce.Slice(4), _ivTail ^ packetNumber);
    }
}

internal static class QuicPackets
{
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static int SealLong(
        Span<byte> destination,
        QuicPacketKind kind,
        ReadOnlySpan<byte> destinationId,
        ReadOnlySpan<byte> sourceId,
        ulong packetNumber,
        ReadOnlySpan<byte> payload,
        QuicPacketProtector protector,
        int minimumDatagram,
        ReadOnlySpan<byte> token = default)
    {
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

        byte type = kind == QuicPacketKind.Handshake ? (byte)0xE0 : (byte)0xC0;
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
        QuicPacketProtector protector)
    {
        const int packetNumberLength = 2;
        int headerLength = 1 + destinationId.Length + packetNumberLength;
        if (destination.Length < headerLength + payload.Length + 16)
        {
            return 0;
        }

        destination[0] = (byte)(0x40 | (packetNumberLength - 1));
        destinationId.CopyTo(destination[1..]);
        int at = 1 + destinationId.Length;
        for (int i = 0; i < packetNumberLength; i++)
        {
            destination[at + packetNumberLength - 1 - i] = (byte)(packetNumber >> (8 * i));
        }

        return protector.Seal(destination, headerLength, packetNumber, payload);
    }
}
