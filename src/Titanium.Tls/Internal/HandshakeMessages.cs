using System;

namespace Titanium.Tls;

internal readonly ref struct ClientHelloView
{
    internal ClientHelloView(
        ushort legacyVersion,
        ReadOnlySpan<byte> random,
        ReadOnlySpan<byte> sessionId,
        ReadOnlySpan<byte> cipherSuites,
        ReadOnlySpan<byte> compressionMethods,
        ReadOnlySpan<byte> extensions,
        bool hasExtensions)
    {
        LegacyVersion = legacyVersion;
        Random = random;
        SessionId = sessionId;
        CipherSuites = cipherSuites;
        CompressionMethods = compressionMethods;
        Extensions = extensions;
        HasExtensions = hasExtensions;
    }

    internal ushort LegacyVersion { get; }

    internal ReadOnlySpan<byte> Random { get; }

    internal ReadOnlySpan<byte> SessionId { get; }

    internal ReadOnlySpan<byte> CipherSuites { get; }

    internal ReadOnlySpan<byte> CompressionMethods { get; }

    internal ReadOnlySpan<byte> Extensions { get; }

    internal bool HasExtensions { get; }

    internal bool TryWrite(Span<byte> destination, out int written)
    {
        written = 0;
        TlsWriter writer = TlsWriter.Over(destination);
        if (!writer.TryWriteUInt8((byte)HandshakeType.ClientHello) || !writer.TryReserveLength(3, out int lengthAt))
        {
            return false;
        }

        if (!writer.TryWriteUInt16(LegacyVersion) ||
            !writer.TryWrite(Random) ||
            !writer.TryWriteVector8(SessionId) ||
            !writer.TryWriteVector16(CipherSuites) ||
            !writer.TryWriteVector8(CompressionMethods) ||
            (HasExtensions && !writer.TryWriteVector16(Extensions)) ||
            !writer.TryPatchLength(lengthAt, 3))
        {
            return false;
        }

        written = writer.Written;
        return true;
    }
}

/// <summary>
/// Where each ClientHello variable-length field sits inside the message it was parsed from. The legacy
/// version and the random are fixed-size, so the four vector lengths and the presence of an extension block
/// are all a second pass needs.
/// </summary>
internal readonly struct ClientHelloLayout
{
    internal ClientHelloLayout(int sessionIdLength, int cipherSuitesLength, int compressionLength, int extensionsLength, bool hasExtensions)
    {
        SessionIdLength = sessionIdLength;
        CipherSuitesLength = cipherSuitesLength;
        CompressionLength = compressionLength;
        ExtensionsLength = extensionsLength;
        HasExtensions = hasExtensions;
    }

    internal int SessionIdLength { get; }

    internal int CipherSuitesLength { get; }

    internal int CompressionLength { get; }

    internal int ExtensionsLength { get; }

    internal bool HasExtensions { get; }
}

internal readonly ref struct ServerHelloView
{
    internal ServerHelloView(
        ushort legacyVersion,
        ReadOnlySpan<byte> random,
        ReadOnlySpan<byte> sessionId,
        ushort cipherSuite,
        byte compressionMethod,
        ReadOnlySpan<byte> extensions,
        bool helloRetryRequest)
    {
        LegacyVersion = legacyVersion;
        Random = random;
        SessionId = sessionId;
        CipherSuite = cipherSuite;
        CompressionMethod = compressionMethod;
        Extensions = extensions;
        IsHelloRetryRequest = helloRetryRequest;
    }

    internal ushort LegacyVersion { get; }

    internal ReadOnlySpan<byte> Random { get; }

    internal ReadOnlySpan<byte> SessionId { get; }

    internal ushort CipherSuite { get; }

    internal byte CompressionMethod { get; }

    internal ReadOnlySpan<byte> Extensions { get; }

    internal bool IsHelloRetryRequest { get; }

    internal bool TryWrite(Span<byte> destination, out int written)
    {
        written = 0;
        TlsWriter writer = TlsWriter.Over(destination);
        if (!writer.TryWriteUInt8((byte)HandshakeType.ServerHello) || !writer.TryReserveLength(3, out int lengthAt))
        {
            return false;
        }

        if (!writer.TryWriteUInt16(LegacyVersion) ||
            !writer.TryWrite(Random) ||
            !writer.TryWriteVector8(SessionId) ||
            !writer.TryWriteUInt16(CipherSuite) ||
            !writer.TryWriteUInt8(CompressionMethod) ||
            !writer.TryWriteVector16(Extensions) ||
            !writer.TryPatchLength(lengthAt, 3))
        {
            return false;
        }

        written = writer.Written;
        return true;
    }
}

internal readonly ref struct CertificateView
{
    internal CertificateView(ReadOnlySpan<byte> requestContext, ReadOnlySpan<byte> certificateList)
    {
        RequestContext = requestContext;
        CertificateList = certificateList;
    }

    internal ReadOnlySpan<byte> RequestContext { get; }

    internal ReadOnlySpan<byte> CertificateList { get; }

    internal bool TryWrite(Span<byte> destination, out int written)
    {
        return WriteFramed(destination, HandshakeType.Certificate, RequestContext, CertificateList, out written);
    }

    internal static bool WriteFramed(Span<byte> destination, HandshakeType type, ReadOnlySpan<byte> context, ReadOnlySpan<byte> list, out int written)
    {
        written = 0;
        TlsWriter writer = TlsWriter.Over(destination);
        if (!writer.TryWriteUInt8((byte)type) || !writer.TryReserveLength(3, out int lengthAt))
        {
            return false;
        }

        if (!writer.TryWriteVector8(context) || !writer.TryWriteVector24(list) || !writer.TryPatchLength(lengthAt, 3))
        {
            return false;
        }

        written = writer.Written;
        return true;
    }
}

internal static class HandshakeMessages
{
    /// <summary>One hundred entries still parse. The boundary test locks that. The next entry is <c>decode_error</c>.</summary>
    internal const int MaxCertificateEntries = 100;
    private static ReadOnlySpan<byte> HelloRetryRequestRandom =>
    [
        0xCF, 0x21, 0xAD, 0x74, 0xE5, 0x9A, 0x61, 0x11, 0xBE, 0x1D, 0x8C, 0x02, 0x1E, 0x65, 0xB8, 0x91,
        0xC2, 0xA2, 0x11, 0x16, 0x7A, 0xBB, 0x8C, 0x5E, 0x07, 0x9E, 0x09, 0xE2, 0xC8, 0xA8, 0x33, 0x9C,
    ];

    internal static bool TryReadClientHello(ReadOnlySpan<byte> message, out ClientHelloView view, out HandshakeAlert alert)
    {
        return TryReadClientHello(message, out view, out _, out alert);
    }

    /// <summary>
    ///     Parses and validates the ClientHello once, and reports where each field sits inside
    ///     <paramref name="message"/>. The server handshake keeps the layout so a later step
    ///     (<see cref="TryFromLayout"/>) reads the same fields again without parsing or re-validating the
    ///     extension block.
    /// </summary>
    internal static bool TryReadClientHello(ReadOnlySpan<byte> message, out ClientHelloView view, out ClientHelloLayout layout, out HandshakeAlert alert)
    {
        view = default;
        layout = default;
        if (!TryBody(message, HandshakeType.ClientHello, out ReadOnlySpan<byte> body, out alert))
        {
            return false;
        }

        TlsReader reader = new(body);
        if (!reader.TryReadUInt16(out ushort version) ||
            !reader.TryReadBytes(32, out ReadOnlySpan<byte> random) ||
            !reader.TryReadVector8(out ReadOnlySpan<byte> sessionId) ||
            !reader.TryReadVector16(out ReadOnlySpan<byte> ciphers) ||
            !reader.TryReadVector8(out ReadOnlySpan<byte> compression))
        {
            alert = HandshakeAlert.DecodeError;
            return false;
        }

        if (sessionId.Length > 32 || ciphers.Length < 2 || (ciphers.Length & 1) != 0 || compression.IsEmpty)
        {
            alert = HandshakeAlert.DecodeError;
            return false;
        }

        ReadOnlySpan<byte> extensions = default;
        bool hasExtensions = reader.Remaining > 0;
        if (hasExtensions)
        {
            if (!reader.TryReadVector16(out extensions) || reader.Remaining != 0)
            {
                alert = HandshakeAlert.DecodeError;
                return false;
            }

            if (!ExtensionRules.TryValidate(HandshakeMessageKind.ClientHello, extensions, out alert))
            {
                return false;
            }
        }

        view = new ClientHelloView(version, random, sessionId, ciphers, compression, extensions, hasExtensions);
        layout = new ClientHelloLayout(
            sessionId.Length,
            ciphers.Length,
            compression.Length,
            hasExtensions ? extensions.Length : 0,
            hasExtensions);
        return true;
    }

    /// <summary>
    /// Rebuilds the view from a message this process already parsed, using only the recorded field lengths.
    /// Nothing is re-validated: the caller holds a layout that a successful
    /// <see cref="TryReadClientHello(ReadOnlySpan{byte}, out ClientHelloView, out ClientHelloLayout, out HandshakeAlert)"/>
    /// produced for these exact bytes. The server uses it after it has accepted the hello, so the second pass
    /// over the same bytes costs four length reads instead of a full field and extension parse.
    /// </summary>
    /// <returns>False when the message no longer fits the recorded layout.</returns>
    internal static bool TryFromLayout(ReadOnlySpan<byte> message, in ClientHelloLayout layout, out ClientHelloView view)
    {
        view = default;
        if (message.Length < HandshakeFraming.HeaderLength)
        {
            return false;
        }

        ReadOnlySpan<byte> body = message[HandshakeFraming.HeaderLength..];
        int at = 0;
        if (body.Length < 2 + 32 + 1 + layout.SessionIdLength + 2 + layout.CipherSuitesLength + 1 + layout.CompressionLength)
        {
            return false;
        }

        ushort version = (ushort)((body[at] << 8) | body[at + 1]);
        ReadOnlySpan<byte> random = body.Slice(at + 2, 32);
        at += 2 + 32;
        ReadOnlySpan<byte> sessionId = body.Slice(at + 1, layout.SessionIdLength);
        at += 1 + layout.SessionIdLength;
        ReadOnlySpan<byte> ciphers = body.Slice(at + 2, layout.CipherSuitesLength);
        at += 2 + layout.CipherSuitesLength;
        ReadOnlySpan<byte> compression = body.Slice(at + 1, layout.CompressionLength);
        at += 1 + layout.CompressionLength;
        ReadOnlySpan<byte> extensions = default;
        if (layout.HasExtensions)
        {
            if (body.Length != at + 2 + layout.ExtensionsLength)
            {
                return false;
            }

            extensions = body.Slice(at + 2, layout.ExtensionsLength);
        }
        else if (body.Length != at)
        {
            return false;
        }

        view = new ClientHelloView(version, random, sessionId, ciphers, compression, extensions, layout.HasExtensions);
        return true;
    }

    internal static bool TryReadServerHello(ReadOnlySpan<byte> message, out ServerHelloView view, out HandshakeAlert alert)
    {
        view = default;
        if (!TryBody(message, HandshakeType.ServerHello, out ReadOnlySpan<byte> body, out alert))
        {
            return false;
        }

        TlsReader reader = new(body);
        if (!reader.TryReadUInt16(out ushort version) ||
            !reader.TryReadBytes(32, out ReadOnlySpan<byte> random) ||
            !reader.TryReadVector8(out ReadOnlySpan<byte> sessionId) ||
            !reader.TryReadUInt16(out ushort cipher) ||
            !reader.TryReadUInt8(out byte compression) ||
            !reader.TryReadVector16(out ReadOnlySpan<byte> extensions) ||
            reader.Remaining != 0)
        {
            alert = HandshakeAlert.DecodeError;
            return false;
        }

        if (sessionId.Length > 32 || compression != 0)
        {
            alert = HandshakeAlert.IllegalParameter;
            return false;
        }

        bool helloRetry = random.SequenceEqual(HelloRetryRequestRandom);
        HandshakeMessageKind kind = helloRetry ? HandshakeMessageKind.HelloRetryRequest : HandshakeMessageKind.ServerHello;
        if (!ExtensionRules.TryValidate(kind, extensions, out alert))
        {
            return false;
        }

        view = new ServerHelloView(version, random, sessionId, cipher, compression, extensions, helloRetry);
        return true;
    }

    /// <summary>
    /// TLS 1.2 ServerHello. The extensions vector may be omitted. Known extensions use the TLS 1.2 allow-list,
    /// so a TLS 1.3 ServerHello that carries <c>key_share</c> does not parse here.
    /// </summary>
    internal static bool TryReadServerHelloV12(ReadOnlySpan<byte> message, out ServerHelloView view, out HandshakeAlert alert)
    {
        view = default;
        if (!TryBody(message, HandshakeType.ServerHello, out ReadOnlySpan<byte> body, out alert))
        {
            return false;
        }

        TlsReader reader = new(body);
        if (!reader.TryReadUInt16(out ushort version) ||
            !reader.TryReadBytes(32, out ReadOnlySpan<byte> random) ||
            !reader.TryReadVector8(out ReadOnlySpan<byte> sessionId) ||
            !reader.TryReadUInt16(out ushort cipher) ||
            !reader.TryReadUInt8(out byte compression))
        {
            alert = HandshakeAlert.DecodeError;
            return false;
        }

        if (sessionId.Length > 32 || compression != 0)
        {
            alert = HandshakeAlert.IllegalParameter;
            return false;
        }

        ReadOnlySpan<byte> extensions = default;
        if (reader.Remaining > 0)
        {
            if (!reader.TryReadVector16(out extensions) || reader.Remaining != 0)
            {
                alert = HandshakeAlert.DecodeError;
                return false;
            }

            if (!ExtensionRules.TryValidate(HandshakeMessageKind.ServerHelloTls12, extensions, out alert))
            {
                return false;
            }
        }

        view = new ServerHelloView(version, random, sessionId, cipher, compression, extensions, helloRetryRequest: false);
        return true;
    }

    internal static bool TryReadCertificateV12(ReadOnlySpan<byte> message, out ReadOnlySpan<byte> certificateList, out HandshakeAlert alert)
    {
        certificateList = default;
        if (!TryBody(message, HandshakeType.Certificate, out ReadOnlySpan<byte> body, out alert))
        {
            return false;
        }

        TlsReader reader = new(body);
        if (!reader.TryReadVector24(out certificateList) || reader.Remaining != 0)
        {
            alert = HandshakeAlert.DecodeError;
            return false;
        }

        TlsReader certificates = new(certificateList);
        int count = 0;
        while (certificates.Remaining > 0)
        {
            count++;
            if (count > MaxCertificateEntries || !certificates.TryReadVector24(out ReadOnlySpan<byte> encoded) || encoded.IsEmpty)
            {
                alert = HandshakeAlert.DecodeError;
                certificateList = default;
                return false;
            }
        }

        return true;
    }

    internal static bool TryWriteCertificateV12(Span<byte> destination, ReadOnlySpan<byte> certificateList, out int written)
    {
        written = 0;
        TlsWriter writer = TlsWriter.Over(destination);
        if (!writer.TryWriteUInt8((byte)HandshakeType.Certificate) || !writer.TryReserveLength(3, out int lengthAt))
        {
            return false;
        }

        if (!writer.TryWriteVector24(certificateList) || !writer.TryPatchLength(lengthAt, 3))
        {
            return false;
        }

        written = writer.Written;
        return true;
    }

    internal static bool TryReadServerKeyExchangeEcdhe(
        ReadOnlySpan<byte> message,
        out ushort namedCurve,
        out ReadOnlySpan<byte> point,
        out ushort scheme,
        out ReadOnlySpan<byte> signature,
        out ReadOnlySpan<byte> parameters,
        out HandshakeAlert alert)
    {
        namedCurve = 0;
        point = default;
        scheme = 0;
        signature = default;
        parameters = default;
        if (!TryBody(message, HandshakeType.ServerKeyExchange, out ReadOnlySpan<byte> body, out alert))
        {
            return false;
        }

        TlsReader reader = new(body);
        if (!reader.TryReadUInt8(out byte curveType))
        {
            alert = HandshakeAlert.DecodeError;
            return false;
        }

        if (curveType != 3)
        {
            alert = HandshakeAlert.IllegalParameter;
            return false;
        }

        if (!reader.TryReadUInt16(out namedCurve) || !reader.TryReadVector8(out point) || point.IsEmpty)
        {
            alert = HandshakeAlert.DecodeError;
            return false;
        }

        int parameterLength = 1 + 2 + 1 + point.Length;
        parameters = body[..parameterLength];
        if (!reader.TryReadUInt16(out scheme) || !reader.TryReadVector16(out signature) || reader.Remaining != 0)
        {
            alert = HandshakeAlert.DecodeError;
            parameters = default;
            return false;
        }

        return true;
    }

    internal static bool TryWriteServerKeyExchangeEcdhe(
        Span<byte> destination,
        ushort namedCurve,
        ReadOnlySpan<byte> point,
        ushort scheme,
        ReadOnlySpan<byte> signature,
        out int written)
    {
        written = 0;
        if (point.IsEmpty || point.Length > 255)
        {
            return false;
        }

        TlsWriter writer = TlsWriter.Over(destination);
        if (!writer.TryWriteUInt8((byte)HandshakeType.ServerKeyExchange) || !writer.TryReserveLength(3, out int lengthAt))
        {
            return false;
        }

        if (!writer.TryWriteUInt8(3) ||
            !writer.TryWriteUInt16(namedCurve) ||
            !writer.TryWriteVector8(point) ||
            !writer.TryWriteUInt16(scheme) ||
            !writer.TryWriteVector16(signature) ||
            !writer.TryPatchLength(lengthAt, 3))
        {
            return false;
        }

        written = writer.Written;
        return true;
    }

    internal static bool TryReadClientKeyExchangeEcdhe(ReadOnlySpan<byte> message, out ReadOnlySpan<byte> point, out HandshakeAlert alert)
    {
        point = default;
        if (!TryBody(message, HandshakeType.ClientKeyExchange, out ReadOnlySpan<byte> body, out alert))
        {
            return false;
        }

        TlsReader reader = new(body);
        if (!reader.TryReadVector8(out point) || reader.Remaining != 0 || point.IsEmpty)
        {
            alert = HandshakeAlert.DecodeError;
            point = default;
            return false;
        }

        return true;
    }

    internal static bool TryWriteClientKeyExchangeEcdhe(Span<byte> destination, ReadOnlySpan<byte> point, out int written)
    {
        written = 0;
        if (point.IsEmpty || point.Length > 255)
        {
            return false;
        }

        TlsWriter writer = TlsWriter.Over(destination);
        if (!writer.TryWriteUInt8((byte)HandshakeType.ClientKeyExchange) || !writer.TryReserveLength(3, out int lengthAt))
        {
            return false;
        }

        if (!writer.TryWriteVector8(point) || !writer.TryPatchLength(lengthAt, 3))
        {
            return false;
        }

        written = writer.Written;
        return true;
    }

    internal static bool TryReadServerHelloDone(ReadOnlySpan<byte> message, out HandshakeAlert alert)
    {
        if (!TryBody(message, HandshakeType.ServerHelloDone, out ReadOnlySpan<byte> body, out alert))
        {
            return false;
        }

        if (!body.IsEmpty)
        {
            alert = HandshakeAlert.DecodeError;
            return false;
        }

        return true;
    }

    internal static bool TryWriteServerHelloDone(Span<byte> destination, out int written)
    {
        written = 0;
        if (destination.Length < 4)
        {
            return false;
        }

        destination[0] = (byte)HandshakeType.ServerHelloDone;
        destination[1] = 0;
        destination[2] = 0;
        destination[3] = 0;
        written = 4;
        return true;
    }

    internal static bool TryReadFinishedV12(ReadOnlySpan<byte> message, out ReadOnlySpan<byte> verifyData, out HandshakeAlert alert)
    {
        verifyData = default;
        if (!TryBody(message, HandshakeType.Finished, out ReadOnlySpan<byte> body, out alert))
        {
            return false;
        }

        if (body.Length != 12)
        {
            alert = HandshakeAlert.DecodeError;
            return false;
        }

        verifyData = body;
        return true;
    }

    internal static bool TryWriteFinishedV12(Span<byte> destination, ReadOnlySpan<byte> verifyData, out int written)
    {
        written = 0;
        if (verifyData.Length != 12)
        {
            return false;
        }

        TlsWriter writer = TlsWriter.Over(destination);
        if (!writer.TryWriteUInt8((byte)HandshakeType.Finished) || !writer.TryReserveLength(3, out int lengthAt))
        {
            return false;
        }

        if (!writer.TryWrite(verifyData) || !writer.TryPatchLength(lengthAt, 3))
        {
            return false;
        }

        written = writer.Written;
        return true;
    }

    internal static bool TryReadNewSessionTicketV12(ReadOnlySpan<byte> message, out uint lifetimeHint, out ReadOnlySpan<byte> ticket, out HandshakeAlert alert)
    {
        lifetimeHint = 0;
        ticket = default;
        if (!TryBody(message, HandshakeType.NewSessionTicket, out ReadOnlySpan<byte> body, out alert))
        {
            return false;
        }

        TlsReader reader = new(body);
        if (!reader.TryReadUInt32(out lifetimeHint) || !reader.TryReadVector16(out ticket) || reader.Remaining != 0)
        {
            alert = HandshakeAlert.DecodeError;
            return false;
        }

        return true;
    }

    internal static bool TryReadEncryptedExtensions(ReadOnlySpan<byte> message, out ReadOnlySpan<byte> extensions, out HandshakeAlert alert)
    {
        extensions = default;
        if (!TryBody(message, HandshakeType.EncryptedExtensions, out ReadOnlySpan<byte> body, out alert))
        {
            return false;
        }

        TlsReader reader = new(body);
        if (!reader.TryReadVector16(out extensions) || reader.Remaining != 0)
        {
            alert = HandshakeAlert.DecodeError;
            return false;
        }

        return ExtensionRules.TryValidate(HandshakeMessageKind.EncryptedExtensions, extensions, out alert);
    }

    internal static bool TryWriteEncryptedExtensions(Span<byte> destination, ReadOnlySpan<byte> extensions, out int written)
    {
        written = 0;
        TlsWriter writer = TlsWriter.Over(destination);
        if (!writer.TryWriteUInt8((byte)HandshakeType.EncryptedExtensions) || !writer.TryReserveLength(3, out int lengthAt))
        {
            return false;
        }

        if (!writer.TryWriteVector16(extensions) || !writer.TryPatchLength(lengthAt, 3))
        {
            return false;
        }

        written = writer.Written;
        return true;
    }

    internal static bool TryReadCertificate(ReadOnlySpan<byte> message, out CertificateView view, out HandshakeAlert alert)
    {
        view = default;
        if (!TryBody(message, HandshakeType.Certificate, out ReadOnlySpan<byte> body, out alert))
        {
            return false;
        }

        return TryReadCertificateBody(body, out view, out alert);
    }

    /// <summary>
    /// Parses a TLS 1.3 <c>Certificate</c> body: <c>request_context</c> and <c>certificate_list</c>.
    /// RFC 8879 decompresses a <c>CompressedCertificate</c> into exactly this body, so both paths share it.
    /// </summary>
    internal static bool TryReadCertificateBody(ReadOnlySpan<byte> body, out CertificateView view, out HandshakeAlert alert)
    {
        view = default;
        TlsReader reader = new(body);
        if (!reader.TryReadVector8(out ReadOnlySpan<byte> context) || !reader.TryReadVector24(out ReadOnlySpan<byte> list) || reader.Remaining != 0)
        {
            alert = HandshakeAlert.DecodeError;
            return false;
        }

        if (!TryValidateCertificateList(list, out alert))
        {
            return false;
        }

        view = new CertificateView(context, list);
        return true;
    }

    /// <summary>
    /// Parses a <c>compress_certificate</c> extension body (RFC 8879 section 3):
    /// <c>CertificateCompressionAlgorithm algorithms&lt;2..2^8-2&gt;</c>. The vector length is one byte.
    /// <paramref name="count"/> is zero unless the method returns true, so a caller can record the
    /// result of a body it could not read and still refuse every compressed answer.
    /// </summary>
    internal static bool TryReadCompressionAlgorithms(ReadOnlySpan<byte> body, Span<ushort> destination, out int count)
    {
        count = 0;
        TlsReader reader = new(body);
        if (!reader.TryReadVector8(out ReadOnlySpan<byte> list) || reader.Remaining != 0 || list.IsEmpty || (list.Length & 1) != 0)
        {
            return false;
        }

        int entries = list.Length / 2;
        if (entries > destination.Length)
        {
            return false;
        }

        for (int i = 0; i < entries; i++)
        {
            destination[i] = (ushort)((list[i * 2] << 8) | list[(i * 2) + 1]);
        }

        count = entries;
        return true;
    }

    /// <summary>
    /// Validates a <c>retry_configs</c> payload: an <c>ECHConfigList</c> as defined in RFC 9849 section 4.
    /// RFC 9849 section 6.2.2 requires a client that only offered ECH as GREASE to check the syntax and
    /// ignore the value, aborting with <c>decode_error</c> when it does not parse.
    /// </summary>
    internal static bool TryValidateEchConfigList(ReadOnlySpan<byte> body)
    {
        TlsReader reader = new(body);
        if (!reader.TryReadVector16(out ReadOnlySpan<byte> list) || reader.Remaining != 0 || list.IsEmpty)
        {
            return false;
        }

        TlsReader configs = new(list);
        int entries = 0;
        while (configs.Remaining > 0)
        {
            if (!configs.TryReadUInt16(out ushort version) || !configs.TryReadVector16(out ReadOnlySpan<byte> contents))
            {
                return false;
            }

            // An entry for a version this stack does not implement is skipped by its length, which is
            // what lets a server rotate to a newer ECH version without breaking an older client.
            if (version == ExtensionType.EncryptedClientHello && !TryValidateEchConfigContents(contents))
            {
                return false;
            }

            entries++;
        }

        return entries > 0;
    }

    private static bool TryValidateEchConfigContents(ReadOnlySpan<byte> contents)
    {
        TlsReader reader = new(contents);
        if (!reader.TryReadUInt8(out _)                      // config_id
            || !reader.TryReadUInt16(out _)                  // kem_id
            || !reader.TryReadVector16(out ReadOnlySpan<byte> publicKey) || publicKey.IsEmpty
            || !reader.TryReadVector16(out ReadOnlySpan<byte> suites) || suites.Length < 4 || (suites.Length & 3) != 0
            || !reader.TryReadUInt8(out _)                   // maximum_name_length
            || !reader.TryReadVector8(out ReadOnlySpan<byte> publicName) || publicName.IsEmpty
            || !reader.TryReadVector16(out ReadOnlySpan<byte> extensions)
            || reader.Remaining != 0)
        {
            return false;
        }

        TlsReader items = new(extensions);
        while (items.Remaining > 0)
        {
            if (!items.TryReadUInt16(out _) || !items.TryReadVector16(out _))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool TryReadCertificateRequest(ReadOnlySpan<byte> message, out ReadOnlySpan<byte> context, out ReadOnlySpan<byte> extensions, out HandshakeAlert alert)
    {
        context = default;
        extensions = default;
        if (!TryBody(message, HandshakeType.CertificateRequest, out ReadOnlySpan<byte> body, out alert))
        {
            return false;
        }

        TlsReader reader = new(body);
        if (!reader.TryReadVector8(out context) || !reader.TryReadVector16(out extensions) || reader.Remaining != 0 || extensions.Length < 2)
        {
            alert = HandshakeAlert.DecodeError;
            return false;
        }

        return ExtensionRules.TryValidate(HandshakeMessageKind.CertificateRequest, extensions, out alert);
    }

    internal static bool TryReadCertificateVerify(ReadOnlySpan<byte> message, out ushort scheme, out ReadOnlySpan<byte> signature, out HandshakeAlert alert)
    {
        scheme = 0;
        signature = default;
        if (!TryBody(message, HandshakeType.CertificateVerify, out ReadOnlySpan<byte> body, out alert))
        {
            return false;
        }

        TlsReader reader = new(body);
        if (!reader.TryReadUInt16(out scheme) || !reader.TryReadVector16(out signature) || reader.Remaining != 0)
        {
            alert = HandshakeAlert.DecodeError;
            return false;
        }

        return true;
    }

    internal static bool TryReadFinished(ReadOnlySpan<byte> message, out ReadOnlySpan<byte> verifyData, out HandshakeAlert alert)
    {
        verifyData = default;
        if (!TryBody(message, HandshakeType.Finished, out ReadOnlySpan<byte> body, out alert))
        {
            return false;
        }

        if (body.Length is not (32 or 48))
        {
            alert = HandshakeAlert.DecodeError;
            return false;
        }

        verifyData = body;
        return true;
    }

    internal static bool TryReadNewSessionTicket(
        ReadOnlySpan<byte> message,
        out uint lifetime,
        out uint ageAdd,
        out ReadOnlySpan<byte> nonce,
        out ReadOnlySpan<byte> ticket,
        out ReadOnlySpan<byte> extensions,
        out HandshakeAlert alert)
    {
        lifetime = 0;
        ageAdd = 0;
        nonce = default;
        ticket = default;
        extensions = default;
        if (!TryBody(message, HandshakeType.NewSessionTicket, out ReadOnlySpan<byte> body, out alert))
        {
            return false;
        }

        TlsReader reader = new(body);
        if (!reader.TryReadUInt32(out lifetime) ||
            !reader.TryReadUInt32(out ageAdd) ||
            !reader.TryReadVector8(out nonce) ||
            !reader.TryReadVector16(out ticket) ||
            !reader.TryReadVector16(out extensions) ||
            reader.Remaining != 0 ||
            ticket.IsEmpty)
        {
            alert = HandshakeAlert.DecodeError;
            return false;
        }

        return ExtensionRules.TryValidate(HandshakeMessageKind.NewSessionTicket, extensions, out alert);
    }

    internal static bool TryReadKeyUpdate(ReadOnlySpan<byte> message, out byte request, out HandshakeAlert alert)
    {
        request = 0;
        if (!TryBody(message, HandshakeType.KeyUpdate, out ReadOnlySpan<byte> body, out alert))
        {
            return false;
        }

        if (body.Length != 1 || body[0] > 1)
        {
            alert = HandshakeAlert.IllegalParameter;
            return false;
        }

        request = body[0];
        return true;
    }

    internal static bool TryReadEndOfEarlyData(ReadOnlySpan<byte> message, out HandshakeAlert alert)
    {
        if (!TryBody(message, HandshakeType.EndOfEarlyData, out ReadOnlySpan<byte> body, out alert))
        {
            return false;
        }

        if (!body.IsEmpty)
        {
            alert = HandshakeAlert.DecodeError;
            return false;
        }

        return true;
    }

    internal static bool TryReadCompressedCertificate(
        ReadOnlySpan<byte> message,
        out ushort algorithm,
        out int uncompressedLength,
        out ReadOnlySpan<byte> compressed,
        out HandshakeAlert alert)
    {
        algorithm = 0;
        uncompressedLength = 0;
        compressed = default;
        if (!TryBody(message, HandshakeType.CompressedCertificate, out ReadOnlySpan<byte> body, out alert))
        {
            return false;
        }

        TlsReader reader = new(body);
        if (!reader.TryReadUInt16(out algorithm) ||
            !reader.TryReadUInt24(out uncompressedLength) ||
            !reader.TryReadVector24(out compressed) ||
            reader.Remaining != 0 ||
            uncompressedLength == 0 ||
            compressed.IsEmpty)
        {
            alert = HandshakeAlert.DecodeError;
            return false;
        }

        return true;
    }

    internal static bool TryReadMessageHash(ReadOnlySpan<byte> message, out ReadOnlySpan<byte> hash, out HandshakeAlert alert)
    {
        hash = default;
        if (!TryBody(message, HandshakeType.MessageHash, out ReadOnlySpan<byte> body, out alert))
        {
            return false;
        }

        if (body.Length is not (32 or 48))
        {
            alert = HandshakeAlert.DecodeError;
            return false;
        }

        hash = body;
        return true;
    }

    internal static bool TryReadHostName(ReadOnlySpan<byte> serverNameExtension, out ReadOnlySpan<byte> host)
    {
        host = default;
        TlsReader reader = new(serverNameExtension);
        if (!reader.TryReadVector16(out ReadOnlySpan<byte> list) || reader.Remaining != 0)
        {
            return false;
        }

        TlsReader names = new(list);
        if (!names.TryReadUInt8(out byte nameType) || nameType != 0 || !names.TryReadVector16(out host) || names.Remaining != 0 || host.IsEmpty)
        {
            host = default;
            return false;
        }

        return true;
    }

    private static bool TryValidateCertificateList(ReadOnlySpan<byte> list, out HandshakeAlert alert)
    {
        alert = default;
        TlsReader reader = new(list);
        if (reader.Remaining == 0)
        {
            return true;
        }

        int count = 0;
        while (reader.Remaining > 0)
        {
            count++;
            if (count > MaxCertificateEntries)
            {
                alert = HandshakeAlert.DecodeError;
                return false;
            }

            if (!reader.TryReadVector24(out ReadOnlySpan<byte> certificate) || certificate.IsEmpty || !reader.TryReadVector16(out ReadOnlySpan<byte> extensions))
            {
                alert = HandshakeAlert.DecodeError;
                return false;
            }

            if (!ExtensionRules.TryValidate(HandshakeMessageKind.Certificate, extensions, out alert))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryBody(ReadOnlySpan<byte> message, HandshakeType expected, out ReadOnlySpan<byte> body, out HandshakeAlert alert)
    {
        body = default;
        if (!HandshakeFraming.TrySplitMessage(message, out HandshakeType type, out body, out alert))
        {
            return false;
        }

        if (type != expected)
        {
            alert = HandshakeAlert.UnexpectedMessage;
            return false;
        }

        if (body.Length > HandshakeFraming.HardMaxMessageBytes)
        {
            alert = HandshakeAlert.DecodeError;
            return false;
        }

        return true;
    }
}
