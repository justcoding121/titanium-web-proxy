using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading;

namespace Titanium.Tls;

internal enum TlsAeadSuite
{
    Aes128Gcm = 0,
    Aes256Gcm = 1,
    ChaCha20Poly1305 = 2,
}

internal enum TlsRecordAlert
{
    UnexpectedMessage = 10,
    BadRecordMac = 20,
    RecordOverflow = 22,
}

internal readonly struct RecordResult
{
    public RecordResult()
    {
        ContentOffset = TlsRecordProtector.HeaderLength;
    }

    internal bool Success { get; init; }

    internal byte ContentType { get; init; }

    internal int ContentLength { get; init; }

    internal int ContentOffset { get; init; }

    internal TlsRecordAlert Alert { get; init; }
}

/// <summary>
/// One direction of TLS record protection. TLS 1.3 follows RFC 8446 section 5.
/// TLS 1.2 AEAD follows RFC 5288 and RFC 7905.
/// </summary>
internal sealed class TlsRecordProtector : IDisposable
{
    internal const int MaxPlaintext = 1 << 14;
    internal const int MaxCiphertext = MaxPlaintext + 256;
    internal const int HeaderLength = 5;
    internal const int TagLength = 16;
    internal const int Tls12ExplicitNonceLength = 8;
    internal const int Tls12MaxRecordLength = HeaderLength + Tls12ExplicitNonceLength + MaxPlaintext + TagLength;

    private readonly TlsAeadSuite _suite;
    private ManagedAesGcm? _managed;
    private ManagedAesGcm? _trailer;
    private AesGcm? _aes;
    private ChaCha20Poly1305? _chacha;
    private readonly byte[] _iv;
    private readonly ulong _keyUpdateAfter;
    private ulong _sequence;
    private readonly bool _isTls12;
    private readonly bool _requireFips;
    private bool _disposed;

    // TLS 1.3 traffic secret retained only when the protector is detached from its engine, so a post-handshake
    // KeyUpdate can still rotate the key without the engine.
    private byte[]? _trafficSecret;
    private HashAlgorithmName _trafficHash;

    // True when a full-size record here is worth a platform call: the managed cipher is in use, and the CPU has the 512-bit
    // AES and carry-less-multiply instructions the platform library selects for a wide record. Read once at construction so a
    // record pays no CPUID.
    private bool _bulkEligible;

    // The platform cipher for a full-size record, and null until one arrives. A connection that only ever carries small records
    // never builds it, so it pays neither the instance nor the key schedule behind it; a bulk connection pays both once.
    private AesGcm? _bulk;

    internal TlsRecordProtector(TlsAeadSuite suite, ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv, bool requireFips = false, ulong keyUpdateAfter = 1UL << 23)
    {
        _requireFips = requireFips;
        if (iv.Length != 12)
        {
            throw new ArgumentException("TLS 1.3 nonces start from a 12-byte IV.", nameof(iv));
        }

        int expected = suite == TlsAeadSuite.Aes128Gcm ? 16 : 32;
        if (key.Length != expected)
        {
            throw new ArgumentException("AEAD key length does not match the suite.", nameof(key));
        }

        _suite = suite;
        _iv = new byte[12];
        iv.CopyTo(_iv);
        _keyUpdateAfter = keyUpdateAfter;
        Open(key, withTrailer: true);
    }

    private TlsRecordProtector(TlsAeadSuite suite, ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv, bool tls12, bool requireFips = false)
    {
        _requireFips = requireFips;
        _suite = suite;
        _isTls12 = tls12;
        _keyUpdateAfter = ulong.MaxValue;
        _iv = new byte[iv.Length];
        iv.CopyTo(_iv);
        Open(key, withTrailer: false);
    }

    /// <summary>
    ///     Replaces the traffic key and IV in place and resets the record sequence, so a step that changes keys
    ///     (TLS 1.3 drops its handshake keys for application keys) keeps the protector instead of building two
    ///     more. The retired ciphers are disposed first, so the old and new keys are never live at once.
    /// </summary>
    /// <param name="key">The new AEAD key, one cipher's length for this protector's suite.</param>
    /// <param name="iv">The new 12-byte IV. The sequence number restarts at zero against it.</param>
    internal void Rekey(ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_isTls12)
        {
            throw new InvalidOperationException("A TLS 1.2 protector keeps its key for the life of the connection.");
        }

        if (iv.Length != 12)
        {
            throw new ArgumentException("TLS 1.3 nonces start from a 12-byte IV.", nameof(iv));
        }

        int expected = _suite == TlsAeadSuite.Aes128Gcm ? 16 : 32;
        if (key.Length != expected)
        {
            throw new ArgumentException("AEAD key length does not match the suite.", nameof(key));
        }

        // The new ciphers are built before anything is retired, so a failed build leaves the old key usable.
        ManagedAesGcm? managed = null;
        ManagedAesGcm? trailer = null;
        AesGcm? platform = null;
        ChaCha20Poly1305? chacha = null;
        bool bulkEligible = false;
        if (_suite == TlsAeadSuite.ChaCha20Poly1305)
        {
            if (_requireFips)
            {
                throw new NotSupportedException("ChaCha20-Poly1305 is not allowed under FIPS policy.");
            }

            chacha = new ChaCha20Poly1305(key);
        }
        else
        {
            (managed, platform) = OpenAes(key);
            if (managed is null && ManagedAesGcm.IsSupported && !_requireFips && !FipsEnvironment.IsEnabled())
            {
                trailer = ManagedAesGcm.Create(key);
            }

            bulkEligible = managed is not null && BulkAesGcmPolicy.PlatformIsFaster;
        }

        Release();
        _managed = managed;
        _trailer = trailer;
        _aes = platform;
        _chacha = chacha;
        _bulkEligible = bulkEligible;
        iv.CopyTo(_iv);
        _sequence = 0;
    }

    /// <summary>
    ///     Retains the TLS 1.3 application traffic secret so a detached protector can rotate its key on a
    ///     post-handshake KeyUpdate. A TLS 1.2 protector keeps its key for the life of the connection and ignores this.
    /// </summary>
    internal void AttachKeyUpdateState(ReadOnlySpan<byte> secret, HashAlgorithmName hash)
    {
        if (_isTls12 || secret.IsEmpty)
        {
            return;
        }

        _trafficSecret = secret.ToArray();
        _trafficHash = hash;
    }

    /// <summary>
    ///     Derives the next TLS 1.3 traffic secret and rekeys this protector in place. Returns false when the
    ///     protector has no retained secret (TLS 1.2, or a protector that was never detached from an engine).
    /// </summary>
    internal bool TryRotateKey()
    {
        if (_isTls12 || _trafficSecret is null)
        {
            return false;
        }

        int hashLength = TlsHkdf.HashLength(_trafficHash);
        Span<byte> next = stackalloc byte[48];
        TlsKeySchedule.NextTrafficSecret(_trafficHash, _trafficSecret, next[..hashLength]);
        next[..hashLength].CopyTo(_trafficSecret);
        CryptographicOperations.ZeroMemory(next);

        int keyLength = _suite == TlsAeadSuite.Aes128Gcm ? 16 : 32;
        Span<byte> key = stackalloc byte[32];
        Span<byte> iv = stackalloc byte[12];
        TlsKeySchedule.DeriveTrafficKeys(_trafficHash, _trafficSecret, key[..keyLength], iv);
        Rekey(key[..keyLength], iv);
        CryptographicOperations.ZeroMemory(key);
        CryptographicOperations.ZeroMemory(iv);
        return true;
    }

    /// <summary>Builds the ciphers over <paramref name="key"/> and stores them on this protector.</summary>
    private void Open(ReadOnlySpan<byte> key, bool withTrailer)
    {
        if (_suite == TlsAeadSuite.ChaCha20Poly1305)
        {
            if (_requireFips)
            {
                throw new NotSupportedException("ChaCha20-Poly1305 is not allowed under FIPS policy.");
            }

            _chacha = new ChaCha20Poly1305(key);
            return;
        }

        (_managed, _aes) = OpenAes(key);
        if (withTrailer && _managed is null && ManagedAesGcm.IsSupported && !_requireFips && !FipsEnvironment.IsEnabled())
        {
            _trailer = ManagedAesGcm.Create(key);
        }

        _bulkEligible = _managed is not null && BulkAesGcmPolicy.PlatformIsFaster;
    }

    /// <summary>Disposes every cipher this protector holds and clears the derived state that depended on them.</summary>
    private void Release()
    {
        _managed?.Dispose();
        _managed = null;
        _trailer?.Dispose();
        _trailer = null;
        _aes?.Dispose();
        _aes = null;
        _chacha?.Dispose();
        _chacha = null;
        Interlocked.Exchange(ref _bulk, null)?.Dispose();
        _bulkEligible = false;
    }

    internal static TlsRecordProtector CreateTls12(TlsAeadSuite suite, ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv, bool requireFips = false)
    {
        int expectedKey = suite == TlsAeadSuite.Aes128Gcm ? 16 : 32;
        if (key.Length != expectedKey)
        {
            throw new ArgumentException("AEAD key length does not match the suite.", nameof(key));
        }

        int expectedIv = suite == TlsAeadSuite.ChaCha20Poly1305 ? 12 : 4;
        if (iv.Length != expectedIv)
        {
            throw new ArgumentException("TLS 1.2 fixed IV length does not match the suite.", nameof(iv));
        }

        return new TlsRecordProtector(suite, key, iv, tls12: true, requireFips);
    }

    internal ulong Sequence => _sequence;

    internal bool IsTls12 => _isTls12;

    internal bool UsesManagedAead => _managed is not null || _trailer is not null;

    /// <summary>The AEAD suite this protector was built for.</summary>
    internal TlsAeadSuite Suite => _suite;

    internal void SetSequence(ulong sequence) => _sequence = sequence;

    internal bool KeyUpdateDue => _sequence >= _keyUpdateAfter;

    internal bool IvIsZeroed
    {
        get => !_iv.AsSpan().ContainsAnyExcept((byte)0);
    }

    internal int Protect(byte contentType, ReadOnlySpan<byte> plaintext, Span<byte> destination, int padding = 0)
    {
        if (_isTls12)
        {
            return Protect12(contentType, plaintext, destination, padding);
        }

        ObjectDisposedException.ThrowIf(_disposed, this);
        if (padding < 0)
        {
            throw new InvalidOperationException(nameof(TlsRecordAlert.RecordOverflow));
        }

        // RFC 8446 section 5.4: content plus padding stay within 2^14, and the inner plaintext adds the type byte.
        long innerLengthLong = (long)plaintext.Length + padding + 1;
        if (plaintext.Length + padding > MaxPlaintext || innerLengthLong > MaxPlaintext + 1)
        {
            throw new InvalidOperationException(nameof(TlsRecordAlert.RecordOverflow));
        }

        int innerLength = (int)innerLengthLong;
        // Tag plus the inner plaintext stays under MaxCiphertext once the check above has held:
        // the largest accepted inner length is MaxPlaintext + 1, and MaxCiphertext is MaxPlaintext + 256.
        int cipherLength = innerLength + TagLength;

        if (destination.Length < HeaderLength + cipherLength)
        {
            throw new ArgumentException("Destination is shorter than the record.", nameof(destination));
        }

        EnsureSequence();
        Span<byte> nonce = stackalloc byte[12];
        Span<byte> aad = stackalloc byte[HeaderLength];
        WriteNonce(nonce);
        WriteAad(aad, cipherLength);
        Span<byte> inner = destination.Slice(HeaderLength, innerLength);
        Span<byte> tag = destination.Slice(HeaderLength + innerLength, TagLength);
        ManagedAesGcm? direct = _managed ?? _trailer;
        if (!NeedsBulk(innerLength) && direct is not null && (plaintext.IsEmpty || !plaintext.Overlaps(inner)))
        {
            direct.EncryptWithTrailer(nonce, plaintext, contentType, padding, inner, tag, aad);
        }
        else
        {
            plaintext.CopyTo(destination.Slice(HeaderLength, plaintext.Length));
            destination[HeaderLength + plaintext.Length] = contentType;
            destination.Slice(HeaderLength + plaintext.Length + 1, padding).Clear();
            Encrypt(nonce, inner, inner, tag, aad);
        }
        destination[0] = 23;
        destination[1] = 3;
        destination[2] = 3;
        destination[3] = (byte)(cipherLength >> 8);
        destination[4] = (byte)cipherLength;
        _sequence++;
        return HeaderLength + cipherLength;
    }

    internal byte Unprotect(Span<byte> record, out int contentLength)
    {
        RecordResult result = TryUnprotect(record);
        if (!result.Success)
        {
            throw new InvalidOperationException(result.Alert.ToString());
        }

        contentLength = result.ContentLength;
        return result.ContentType;
    }

    internal RecordResult TryUnprotect(Span<byte> record)
    {
        if (_isTls12)
        {
            return TryUnprotect12(record);
        }

        ObjectDisposedException.ThrowIf(_disposed, this);
        if (record.Length < HeaderLength || record[0] != 23 || record[1] != 3 || record[2] != 3)
        {
            return Fail(TlsRecordAlert.UnexpectedMessage);
        }

        int cipherLength = (record[3] << 8) | record[4];
        if (cipherLength > MaxCiphertext)
        {
            return Fail(TlsRecordAlert.RecordOverflow);
        }

        if (cipherLength < TagLength + 1 || record.Length < HeaderLength + cipherLength || _sequence == ulong.MaxValue)
        {
            return Fail(_sequence == ulong.MaxValue ? TlsRecordAlert.RecordOverflow : TlsRecordAlert.UnexpectedMessage);
        }

        int innerLength = cipherLength - TagLength;
        if (innerLength > MaxPlaintext + 1)
        {
            return Fail(TlsRecordAlert.RecordOverflow);
        }
        Span<byte> nonce = stackalloc byte[12];
        Span<byte> aad = stackalloc byte[HeaderLength];
        WriteNonce(nonce);
        WriteAad(aad, cipherLength);
        Span<byte> inner = record.Slice(HeaderLength, innerLength);
        Span<byte> tag = record.Slice(HeaderLength + innerLength, TagLength);
        try
        {
            Decrypt(nonce, inner, tag, aad, inner);
        }
        catch (AuthenticationTagMismatchException)
        {
            return Fail(TlsRecordAlert.BadRecordMac);
        }

        if (!TryReadInner(inner, out byte contentType, out int contentLength) || contentLength > MaxPlaintext)
        {
            return Fail(contentLength > MaxPlaintext ? TlsRecordAlert.RecordOverflow : TlsRecordAlert.UnexpectedMessage);
        }

        _sequence++;
        return new RecordResult { Success = true, ContentType = contentType, ContentLength = contentLength, ContentOffset = HeaderLength };
    }

    private int Protect12(byte contentType, ReadOnlySpan<byte> plaintext, Span<byte> destination, int padding)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNotEqual(padding, 0);

        if (plaintext.Length > MaxPlaintext)
        {
            throw new InvalidOperationException(nameof(TlsRecordAlert.RecordOverflow));
        }

        EnsureSequence();
        if (contentType is not (21 or 22 or 23))
        {
            throw new ArgumentOutOfRangeException(nameof(contentType));
        }

        if (UsesAes)
        {
            int payloadLength = Tls12ExplicitNonceLength + plaintext.Length + TagLength;
            if (destination.Length < HeaderLength + payloadLength)
            {
                throw new ArgumentException("Destination is shorter than the record.", nameof(destination));
            }

            Span<byte> nonce = stackalloc byte[12];
            Span<byte> aad = stackalloc byte[13];
            _iv.CopyTo(nonce);
            BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], _sequence);
            WriteTls12Aad(aad, contentType, plaintext.Length);
            Span<byte> body = destination.Slice(HeaderLength + Tls12ExplicitNonceLength, plaintext.Length);
            Span<byte> tag = destination.Slice(HeaderLength + Tls12ExplicitNonceLength + plaintext.Length, TagLength);
            // The explicit nonce sits in front of the body. Write it after the plaintext has been read:
            // a caller can place the plaintext over that prefix.
            if (plaintext.IsEmpty || !plaintext.Overlaps(body))
                Encrypt(nonce, plaintext, body, tag, aad);
            else
            {
                CopyPlaintext(plaintext, body);
                Encrypt(nonce, body, body, tag, aad);
            }

            nonce.Slice(4, Tls12ExplicitNonceLength).CopyTo(destination.Slice(HeaderLength, Tls12ExplicitNonceLength));
            WriteTls12Header(destination, contentType, payloadLength);
            _sequence++;
            return HeaderLength + payloadLength;
        }

        int chachaPayload = plaintext.Length + TagLength;
        if (destination.Length < HeaderLength + chachaPayload)
        {
            throw new ArgumentException("Destination is shorter than the record.", nameof(destination));
        }

        Span<byte> chachaNonce = stackalloc byte[12];
        Span<byte> chachaAad = stackalloc byte[13];
        WriteNonce(chachaNonce);
        WriteTls12Aad(chachaAad, contentType, plaintext.Length);
        Span<byte> chachaBody = destination.Slice(HeaderLength, plaintext.Length);
        Span<byte> chachaTag = destination.Slice(HeaderLength + plaintext.Length, TagLength);
        if (plaintext.IsEmpty || !plaintext.Overlaps(chachaBody))
            _chacha!.Encrypt(chachaNonce, plaintext, chachaBody, chachaTag, chachaAad);
        else
        {
            CopyPlaintext(plaintext, chachaBody);
            _chacha!.Encrypt(chachaNonce, chachaBody, chachaBody, chachaTag, chachaAad);
        }
        WriteTls12Header(destination, contentType, chachaPayload);
        _sequence++;
        return HeaderLength + chachaPayload;
    }

    private RecordResult TryUnprotect12(Span<byte> record)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (record.Length < HeaderLength || record[1] != 0x03 || record[2] != 0x03)
        {
            return Fail(TlsRecordAlert.UnexpectedMessage);
        }

        byte outerType = record[0];
        if (outerType is not (21 or 22 or 23))
        {
            return Fail(TlsRecordAlert.UnexpectedMessage);
        }

        int payloadLength = (record[3] << 8) | record[4];
        if (record.Length < HeaderLength + payloadLength)
        {
            return Fail(TlsRecordAlert.UnexpectedMessage);
        }

        if (_sequence == ulong.MaxValue)
        {
            return Fail(TlsRecordAlert.RecordOverflow);
        }

        if (UsesAes)
        {
            return Unprotect12Aes(record, outerType, payloadLength);
        }

        return Unprotect12ChaCha(record, outerType, payloadLength);
    }

    private RecordResult Unprotect12Aes(Span<byte> record, byte outerType, int payloadLength)
    {
        if (payloadLength < Tls12ExplicitNonceLength + TagLength)
        {
            return Fail(TlsRecordAlert.BadRecordMac);
        }

        int plaintextLength = payloadLength - Tls12ExplicitNonceLength - TagLength;
        if (plaintextLength > MaxPlaintext)
        {
            return Fail(TlsRecordAlert.RecordOverflow);
        }

        Span<byte> nonce = stackalloc byte[12];
        Span<byte> aad = stackalloc byte[13];
        _iv.CopyTo(nonce);
        record.Slice(HeaderLength, Tls12ExplicitNonceLength).CopyTo(nonce[4..]);
        WriteTls12Aad(aad, outerType, plaintextLength);
        Span<byte> body = record.Slice(HeaderLength + Tls12ExplicitNonceLength, plaintextLength);
        Span<byte> tag = record.Slice(HeaderLength + Tls12ExplicitNonceLength + plaintextLength, TagLength);
        try
        {
            Decrypt(nonce, body, tag, aad, body);
        }
        catch (AuthenticationTagMismatchException)
        {
            return Fail(TlsRecordAlert.BadRecordMac);
        }

        _sequence++;
        return new RecordResult
        {
            Success = true,
            ContentType = outerType,
            ContentOffset = HeaderLength + Tls12ExplicitNonceLength,
            ContentLength = plaintextLength,
        };
    }

    private RecordResult Unprotect12ChaCha(Span<byte> record, byte outerType, int payloadLength)
    {
        if (payloadLength < TagLength)
        {
            return Fail(TlsRecordAlert.BadRecordMac);
        }

        int chachaPlaintext = payloadLength - TagLength;
        if (chachaPlaintext > MaxPlaintext)
        {
            return Fail(TlsRecordAlert.RecordOverflow);
        }

        Span<byte> chachaNonce = stackalloc byte[12];
        Span<byte> chachaAad = stackalloc byte[13];
        WriteNonce(chachaNonce);
        WriteTls12Aad(chachaAad, outerType, chachaPlaintext);
        Span<byte> chachaBody = record.Slice(HeaderLength, chachaPlaintext);
        Span<byte> chachaTag = record.Slice(HeaderLength + chachaPlaintext, TagLength);
        try
        {
            _chacha!.Decrypt(chachaNonce, chachaBody, chachaTag, chachaBody, chachaAad);
        }
        catch (AuthenticationTagMismatchException)
        {
            return Fail(TlsRecordAlert.BadRecordMac);
        }

        _sequence++;
        return new RecordResult
        {
            Success = true,
            ContentType = outerType,
            ContentOffset = HeaderLength,
            ContentLength = chachaPlaintext,
        };
    }

    private void WriteTls12Aad(Span<byte> aad, byte contentType, int plaintextLength)
    {
        BinaryPrimitives.WriteUInt64BigEndian(aad, _sequence);
        aad[8] = contentType;
        aad[9] = 0x03;
        aad[10] = 0x03;
        aad[11] = (byte)(plaintextLength >> 8);
        aad[12] = (byte)plaintextLength;
    }

    private static void WriteTls12Header(Span<byte> destination, byte contentType, int payloadLength)
    {
        destination[0] = contentType;
        destination[1] = 0x03;
        destination[2] = 0x03;
        destination[3] = (byte)(payloadLength >> 8);
        destination[4] = (byte)payloadLength;
    }

    private static void CopyPlaintext(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        if (source.IsEmpty)
        {
            return;
        }

        if (!source.Overlaps(destination, out int elementOffset))
        {
            source.CopyTo(destination);
            return;
        }

        if (elementOffset == 0)
        {
            return;
        }

        if (elementOffset > 0)
        {
            for (int i = source.Length - 1; i >= 0; i--)
            {
                destination[i] = source[i];
            }

            return;
        }

        for (int i = 0; i < source.Length; i++)
        {
            destination[i] = source[i];
        }
    }

    private static RecordResult Fail(TlsRecordAlert alert)
    {
        return new RecordResult { Success = false, Alert = alert };
    }

    internal static bool TryReadInner(ReadOnlySpan<byte> inner, out byte contentType, out int contentLength)
    {
        for (int i = inner.Length - 1; i >= 0; i--)
        {
            if (inner[i] == 0)
            {
                continue;
            }

            contentType = inner[i];
            contentLength = i;
            return true;
        }

        contentType = 0;
        contentLength = 0;
        return false;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Release();
        CryptographicOperations.ZeroMemory(_iv);
        if (_trafficSecret is not null)
        {
            CryptographicOperations.ZeroMemory(_trafficSecret);
            _trafficSecret = null;
        }
    }

    private void EnsureSequence()
    {
        if (_sequence == ulong.MaxValue)
        {
            throw new InvalidOperationException(nameof(TlsRecordAlert.RecordOverflow));
        }
    }

    private void WriteNonce(Span<byte> nonce)
    {
        _iv.CopyTo(nonce);
        ulong sequence = _sequence;
        for (int i = 11; i >= 4; i--)
        {
            nonce[i] ^= (byte)sequence;
            sequence >>= 8;
        }
    }

    private static void WriteAad(Span<byte> aad, int cipherLength)
    {
        aad[0] = 23;
        aad[1] = 3;
        aad[2] = 3;
        aad[3] = (byte)(cipherLength >> 8);
        aad[4] = (byte)cipherLength;
    }

    private bool UsesAes => _managed is not null || _aes is not null;

    /// <summary>
    /// True when a record of this inner length goes to the platform cipher. A field read and a constant compare, so a small
    /// record pays nothing more than that to be told the managed cipher still has it.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool NeedsBulk(int innerLength) => innerLength >= BulkAesGcmPolicy.Threshold && _bulkEligible;

    /// <summary>
    /// The platform cipher for a record of this inner length, or null when the managed cipher takes it.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private AesGcm? Bulk(int innerLength) => NeedsBulk(innerLength) ? ResolveBulk() : null;

    /// <summary>
    /// The platform cipher, built on the first record that needs it and cached for the rest of the connection. Nothing reaches
    /// this call below <see cref="BulkAesGcmPolicy.Threshold"/>, so a small-record connection pays neither the instance nor the
    /// key schedule behind it. A protector serves one direction, so this is the same non-atomic lazy init <c>TlsStream</c>
    /// already uses for its encryption buffer; keeping it out of line leaves the record path a single hot compare.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private AesGcm ResolveBulk() => _bulk ??= CreatePlatform(_managed!);

    /// <summary>
    /// The platform cipher for full-size records, or null until one arrives. A connection that only ever carries small records
    /// leaves it null, so it never pays for the instance or the key schedule behind it. The test reads it to check both halves:
    /// that a small-record connection never builds it, and that <see cref="Dispose"/> strictly disposes the one a bulk
    /// connection does build.
    /// </summary>
    internal AesGcm? BulkCipher => Volatile.Read(ref _bulk);

    private (ManagedAesGcm? Managed, AesGcm? Platform) OpenAes(ReadOnlySpan<byte> key)
    {
        ManagedAesGcm? managed = _requireFips || FipsEnvironment.IsEnabled() ? null : ManagedAesGcm.TryCreate(key);
        return managed is not null ? (managed, null) : (null, new AesGcm(key, TagLength));
    }

    // The platform cipher over the managed cipher's key. The key is read out of the managed schedule, so the connection never
    // holds a second long-lived copy of it, and the stack copy is cleared before the call returns.
    private static AesGcm CreatePlatform(ManagedAesGcm managed)
    {
        Span<byte> key = stackalloc byte[ManagedAesGcm.KeyLength256];
        try
        {
            int keyLength = managed.CopyKey(key);
            return new AesGcm(key[..keyLength], TagLength);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private void Encrypt(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> plaintext, Span<byte> ciphertext, Span<byte> tag, ReadOnlySpan<byte> aad)
    {
        if (_managed is not null)
        {
            AesGcm? bulk = Bulk(plaintext.Length);
            if (bulk is not null)
            {
                bulk.Encrypt(nonce, plaintext, ciphertext, tag, aad);
                return;
            }

            _managed.Encrypt(nonce, plaintext, ciphertext, tag, aad);
            return;
        }

        if (_aes is not null)
        {
            _aes.Encrypt(nonce, plaintext, ciphertext, tag, aad);
            return;
        }

        _chacha!.Encrypt(nonce, plaintext, ciphertext, tag, aad);
    }

    private void Decrypt(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> tag, ReadOnlySpan<byte> aad, Span<byte> plaintext)
    {
        if (_managed is not null)
        {
            AesGcm? bulk = Bulk(ciphertext.Length);
            if (bulk is not null)
            {
                bulk.Decrypt(nonce, ciphertext, tag, plaintext, aad);
                return;
            }

            if (!_managed.Decrypt(nonce, ciphertext, tag, plaintext, aad))
            {
                throw new AuthenticationTagMismatchException();
            }

            return;
        }

        if (_aes is not null)
        {
            _aes.Decrypt(nonce, ciphertext, tag, plaintext, aad);
            return;
        }

        _chacha!.Decrypt(nonce, ciphertext, tag, plaintext, aad);
    }
}
