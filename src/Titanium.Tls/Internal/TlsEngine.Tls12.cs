using System;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Titanium.Tls;

internal sealed partial class TlsEngine
{
    private const byte AlertNoRenegotiation = 100;

    private static readonly ushort[] EcdsaTls12Suites = [0xC02B, 0xC02C, 0xCCA9];
    private static readonly ushort[] RsaTls12Suites = [0xC02F, 0xC030, 0xCCA8];
    private static readonly byte[] EmptyCertificateV12 = [11, 0, 0, 3, 0, 0, 0];
    private static readonly byte[] ChangeCipherSpecRecord = [20, 3, 3, 0, 1, 1];
    private static readonly byte[] RenegotiationEmpty = [0x00];

    private bool _tls12Handshake;
    private bool _tls12Abbreviated;
    private bool _tls12UseEms;
    private bool _tls12ClientCertRequested;
    private bool _tls12SawStatus;
    private bool _tls12EcdsaSuite;
    private ushort _negotiatedVersion;
    private ushort _tls12Group;
    private int _tls12IvLength;
    private byte[]? _serverRandom;
    private byte[]? _tls12ClientPublic;
    private SecretBuffer? _tls12Premaster;
    private IPrivateKeyShare? _tls12Ephemeral;
    private Tls12KeySchedule? _tls12KeySchedule;
    private TlsRecordProtector? _pendingTls12Read;
    private TlsRecordProtector? _pendingTls12Write;
    private SslProtocols _clientOfferedProtocols = SslProtocols.Tls13;

    internal SslProtocols EnabledProtocols { get; set; } = SslProtocols.Tls13;

    internal bool SuppressExtendedMasterSecret { get; set; }

    internal SslProtocols NegotiatedProtocol
    {
        get
        {
            if (_negotiatedVersion == 0x0304)
            {
                return SslProtocols.Tls13;
            }

            if (_negotiatedVersion == 0x0303)
            {
                return SslProtocols.Tls12;
            }

            return SslProtocols.None;
        }
    }

    internal SslProtocols ClientOfferedProtocols => _clientOfferedProtocols;

    private SslProtocols ProtocolMask
    {
        get
        {
            if (DatagramTransport)
            {
                return SslProtocols.Tls13;
            }

            return EnabledProtocols == SslProtocols.None
                ? SslProtocols.Tls12 | SslProtocols.Tls13
                : EnabledProtocols;
        }
    }

    private bool OffersTls13 => (ProtocolMask & SslProtocols.Tls13) != 0;

    private bool OffersTls12 =>
        !DatagramTransport &&
        _algorithmPolicy != TlsAlgorithmPolicy.FipsApprovedOnly &&
        (ProtocolMask & SslProtocols.Tls12) != 0;

    private void ReleaseTls12Material()
    {
        _tls12KeySchedule?.Dispose();
        _tls12KeySchedule = null;
        _tls12Premaster?.Dispose();
        _tls12Premaster = null;
        _tls12Ephemeral?.Dispose();
        _tls12Ephemeral = null;
        _pendingTls12Read?.Dispose();
        _pendingTls12Read = null;
        _pendingTls12Write?.Dispose();
        _pendingTls12Write = null;
        if (_tls12ClientPublic is not null)
        {
            CryptographicOperations.ZeroMemory(_tls12ClientPublic);
            _tls12ClientPublic = null;
        }
    }

    private bool TryConsumeTls12ChangeCipherSpec(int recordLength, TlsOutput output)
    {
        if (_negotiatedVersion != 0x0303)
        {
            return false;
        }

        TlsEngineState previous = State;
        bool expecting = previous is TlsEngineState.WaitTls12ServerChangeCipherSpec or TlsEngineState.WaitTls12ClientChangeCipherSpec;
        int accepted = 0;
        bool payloadOk = expecting
            && _pendingHandshake == 0
            && _pendingTls12Read is not null
            && TlsPlaintextRecord.TryAcceptChangeCipherSpec(_stash.AsSpan(0, TlsRecordProtector.HeaderLength + recordLength), ref accepted);
        Consume(recordLength);
        if (!payloadOk)
        {
            Fail(output, (byte)TlsRecordAlert.UnexpectedMessage);
            return true;
        }

        _read?.Dispose();
        _read = _pendingTls12Read;
        _pendingTls12Read = null;
        _alertsEncrypted = true;
        State = previous == TlsEngineState.WaitTls12ServerChangeCipherSpec
            ? TlsEngineState.WaitTls12ServerFinished
            : TlsEngineState.WaitTls12ClientFinished;
        return true;
    }

    private byte[]? BuildClientHelloOfferingTls12()
    {
        bool tls13 = OffersTls13;
        ushort[] ciphers = OfferedTls12ClientCiphers(tls13);
        _offeredCiphers = ciphers;
        _offeredCount = 0;
        Span<byte> share = stackalloc byte[128];
        if (tls13)
        {
            _share!.WritePublicKey(share[.._publicLength]);
        }

        int capacity = Tls12HelloCapacity(tls13);
        if (capacity > 16000)
        {
            return null;
        }

        var buffer = new byte[capacity];
        TlsWriter writer = TlsWriter.Over(buffer);
        if (!TryWriteTls12HelloHeader(ref writer, ciphers, out int lengthAt, out int extensionsLengthAt)
            || !TryWriteTls12HelloExtensions(ref writer, tls13, share[.._publicLength])
            || !writer.TryPatchLength(extensionsLengthAt, 2)
            || !writer.TryPatchLength(lengthAt, 3))
        {
            return null;
        }

        var hello = new byte[writer.Written];
        buffer.AsSpan(0, writer.Written).CopyTo(hello);
        return hello;
    }

    private ushort[] OfferedTls12ClientCiphers(bool tls13)
    {
        ushort[] defaults = tls13
            ? [0x1301, 0x1302, 0x1303, 0xC02B, 0xC02F, 0xC02C, 0xC030, 0xCCA9, 0xCCA8]
            : [0xC02B, 0xC02F, 0xC02C, 0xC030, 0xCCA9, 0xCCA8];
        ushort[]? pinned = ClientCipherSuites;
        if (pinned is null)
        {
            return defaults;
        }

        var offered = new ushort[pinned.Length];
        int count = 0;
        foreach (ushort suite in pinned)
        {
            if (Contains(defaults, suite) && !Contains(offered.AsSpan(0, count), suite))
            {
                offered[count++] = suite;
            }
        }

        return count == offered.Length ? offered : offered.AsSpan(0, count).ToArray();
    }

    private int Tls12HelloCapacity(bool tls13)
    {
        // A dual-stack hello also carries the TLS 1.3 resumption extensions, so it reserves room for the
        // ticket identity it presents.
        int variable = (tls13 ? _publicLength : 0) + (_cookie?.Length ?? 0) + (_serverName?.Length ?? 0)
            + (_ticketIdentity?.Length ?? 0);
        if (ApplicationProtocols is { Length: > 0 } protocols)
        {
            foreach (string protocol in protocols)
            {
                variable += protocol.Length + 1;
            }
        }

        return 1024 + variable;
    }

    private bool TryWriteTls12HelloHeader(ref TlsWriter writer, ushort[] ciphers, out int lengthAt, out int extensionsLengthAt)
    {
        lengthAt = 0;
        extensionsLengthAt = 0;
        if (!writer.TryWriteUInt8((byte)HandshakeType.ClientHello)
            || !writer.TryReserveLength(3, out lengthAt)
            || !writer.TryWriteUInt16(0x0303)
            || !writer.TryWrite(_clientRandom)
            || !writer.TryWriteVector8(_legacySessionId)
            || !writer.TryWriteUInt16((ushort)(ciphers.Length * 2)))
        {
            return false;
        }

        foreach (ushort cipher in ciphers)
        {
            if (!writer.TryWriteUInt16(cipher))
            {
                return false;
            }
        }

        return writer.TryWriteVector8([0])
            && writer.TryReserveLength(2, out extensionsLengthAt);
    }

    private bool TryWriteTls12HelloExtensions(ref TlsWriter writer, bool tls13, scoped ReadOnlySpan<byte> share)
    {
        if (!TryWriteTls12Groups(ref writer, tls13))
        {
            return false;
        }

        if (tls13 && !WriteOffered(ref writer, ExtensionType.SupportedVersions, [0x04, 0x03, 0x04, 0x03, 0x03]))
        {
            return false;
        }

        if (tls13 && !WriteKeyShare(ref writer, share.ToArray()))
        {
            return false;
        }

        return TryWriteTls12CommonExtensions(ref writer, tls13);
    }

    private bool TryWriteTls12Groups(ref TlsWriter writer, bool tls13)
    {
        ReadOnlySpan<byte> groups = tls13
            ? [0x00, 0x04, 0x00, 0x1D, 0x00, 0x17]
            : [0x00, 0x06, 0x00, 0x1D, 0x00, 0x17, 0x00, 0x18];
        ReadOnlySpan<byte> signatures = tls13
            ? [0x00, 0x0E, 0x04, 0x03, 0x05, 0x03, 0x08, 0x04, 0x08, 0x05, 0x04, 0x01, 0x05, 0x01, 0x06, 0x01]
            : [0x00, 0x12, 0x04, 0x03, 0x05, 0x03, 0x06, 0x03, 0x08, 0x04, 0x08, 0x05, 0x08, 0x06, 0x04, 0x01, 0x05, 0x01, 0x06, 0x01];
        return WriteOffered(ref writer, ExtensionType.SupportedGroups, groups)
            && WriteOffered(ref writer, ExtensionType.SignatureAlgorithms, signatures);
    }

    private bool TryWriteTls12CommonExtensions(ref TlsWriter writer, bool tls13)
    {
        if (!WriteOffered(ref writer, ExtensionType.EcPointFormats, [0x01, 0x00])
            || (!SuppressExtendedMasterSecret && !WriteOffered(ref writer, ExtensionType.ExtendedMasterSecret, []))
            || !WriteOffered(ref writer, ExtensionType.RenegotiationInfo, [0x00]))
        {
            return false;
        }

        if (_cookie is not null && !WriteOffered(ref writer, ExtensionType.Cookie, _cookie))
        {
            return false;
        }

        if (_serverName is not null && !WriteServerName(ref writer, _serverName))
        {
            return false;
        }

        if (ApplicationProtocols is { Length: > 0 } offered && !WriteAlpn(ref writer, offered))
        {
            return false;
        }

        if (OfferStatusRequest && !WriteOffered(ref writer, ExtensionType.StatusRequest, [1, 0, 0, 0, 0]))
        {
            return false;
        }

        return !tls13 || TryWriteTls12PskExtensions(ref writer);
    }

    /// <summary>
    /// Writes the TLS 1.3 resumption extensions into a hello that also offers TLS 1.2, which is the shape a
    /// browser sends and the shape <c>TitaniumHttpHandler</c> uses by default. A server that selects TLS 1.2
    /// ignores unknown extensions (RFC 8446 section 4.2) and this hello offers no TLS 1.2 PSK suite, so the
    /// extensions cannot be mistaken for the earlier PSK codepoints. <c>pre_shared_key</c> has to be the final
    /// extension of the hello, which is why both are written last.
    /// </summary>
    /// <param name="writer">The hello being built.</param>
    /// <returns>True when the extensions were written.</returns>
    private bool TryWriteTls12PskExtensions(ref TlsWriter writer)
    {
        if ((_cache is not null || _psk is not null)
            && !WriteOffered(ref writer, ExtensionType.PskKeyExchangeModes, PskDheKeyExchangeModes))
        {
            return false;
        }

        return _psk is null || WritePreSharedKey(ref writer);
    }

    private static bool SelectedTls13(ServerHelloView hello)
    {
        if (!TryExtension(hello.Extensions, ExtensionType.SupportedVersions, out ReadOnlySpan<byte> version) || version.Length != 2)
        {
            return false;
        }

        return version[0] == 3 && version[1] == 4;
    }

    private void OnServerHelloTls12(ServerHelloView hello, byte[] message, TlsOutput output)
    {
        if (hello.LegacyVersion != 0x0303)
        {
            Fail(output, AlertIllegalParameter);
            return;
        }

        bool sentinel = hello.Random[^8..].SequenceEqual(DowngradeTls12) || hello.Random[^8..].SequenceEqual(DowngradeTls11);
        if (OffersTls13 && sentinel)
        {
            Fail(output, AlertIllegalParameter);
            return;
        }

        if (!Tls12VersionExtensionOk(hello.Extensions, output))
        {
            return;
        }

        if (!ResponseExtensionsAreOffered(hello.Extensions, false, out byte extensionAlert))
        {
            Fail(output, extensionAlert);
            return;
        }

        if (!OfferedCipher(hello.CipherSuite))
        {
            Fail(output, AlertIllegalParameter);
            return;
        }

        if (!Tls12KeySchedule.TryGetSuiteInfo(hello.CipherSuite, out HashAlgorithmName hash, out TlsAeadSuite aead, out int keyLength, out int ivLength, out bool ecdsa))
        {
            State = TlsEngineState.Closed;
            LastLocalAlert = AlertIllegalParameter;
            throw new TlsUnsupportedCipherException(hello.CipherSuite);
        }

        if (!Tls12HelloExtensionsOk(hello.Extensions, output))
        {
            return;
        }

        _tls12Handshake = true;
        _negotiatedVersion = 0x0303;
        _selectedCipher = hello.CipherSuite;
        _hash = hash;
        _aead = aead;
        _keyLength = keyLength;
        _tls12IvLength = ivLength;
        _tls12EcdsaSuite = ecdsa;
        _serverRandom = hello.Random.ToArray();
        if (_psk is not null)
        {
            // The server chose TLS 1.2, so the ticket this hello offered cannot be used. Drop it rather than
            // letting a TLS 1.3 secret sit in the engine for the life of a TLS 1.2 connection.
            CryptographicOperations.ZeroMemory(_psk);
            _psk = null;
            _ticketIdentity = null;
        }
        if (hash != HashAlgorithmName.SHA256)
        {
            _transcript!.Retarget(hash);
        }

        _transcript!.Append(message);
        _schedule?.Dispose();
        _schedule = null;
        _offeringEarly = false;
        State = TlsEngineState.WaitTls12Certificate;
    }

    private bool Tls12VersionExtensionOk(ReadOnlySpan<byte> extensions, TlsOutput output)
    {
        if (!TryExtension(extensions, ExtensionType.SupportedVersions, out ReadOnlySpan<byte> version))
        {
            return true;
        }

        if (version.Length != 2)
        {
            Fail(output, (byte)HandshakeAlert.DecodeError);
            return false;
        }

        if (version[0] != 3 || version[1] != 3)
        {
            Fail(output, AlertIllegalParameter);
            return false;
        }

        return true;
    }

    private bool Tls12HelloExtensionsOk(ReadOnlySpan<byte> extensions, TlsOutput output)
    {
        if (TryExtension(extensions, ExtensionType.ExtendedMasterSecret, out ReadOnlySpan<byte> emsBody))
        {
            if (!emsBody.IsEmpty)
            {
                Fail(output, AlertIllegalParameter);
                return false;
            }

            _tls12UseEms = true;
        }

        if (TryExtension(extensions, ExtensionType.RenegotiationInfo, out ReadOnlySpan<byte> renegotiation)
            && (renegotiation.Length != 1 || renegotiation[0] != 0))
        {
            Fail(output, AlertIllegalParameter);
            return false;
        }

        if (TryExtension(extensions, ExtensionType.EcPointFormats, out ReadOnlySpan<byte> formats)
            && (formats.Length < 2 || !formats[1..].Contains((byte)0)))
        {
            Fail(output, AlertIllegalParameter);
            return false;
        }

        if (!TryRememberSelectedProtocol(extensions, out byte protocolAlert))
        {
            Fail(output, protocolAlert);
            return false;
        }

        return true;
    }

    private void HandleTls12Client(HandshakeType type, int bodyLength, TlsOutput output)
    {
        if (type == HandshakeType.Certificate && State == TlsEngineState.WaitTls12Certificate)
        {
            OnTls12Certificate(bodyLength, output);
            return;
        }

        if (HandleTls12KeyExchange(type, bodyLength, output) || HandleTls12HelloDone(type, bodyLength, output))
        {
            return;
        }

        if (type == HandshakeType.NewSessionTicket && State == TlsEngineState.WaitTls12ServerChangeCipherSpec)
        {
            OnTls12NewSessionTicket(bodyLength, output);
            return;
        }

        if (type == HandshakeType.Finished && State == TlsEngineState.WaitTls12ServerFinished)
        {
            OnTls12ServerFinished(bodyLength, output);
            return;
        }

        Fail(output, AlertUnexpectedMessage);
    }

    private bool HandleTls12KeyExchange(HandshakeType type, int bodyLength, TlsOutput output)
    {
        if (State != TlsEngineState.WaitTls12ServerKeyExchange)
        {
            return false;
        }

        if (type == HandshakeType.CertificateStatus)
        {
            OnTls12CertificateStatus(bodyLength, output);
            return true;
        }

        if (type == HandshakeType.ServerKeyExchange)
        {
            OnTls12ServerKeyExchange(bodyLength, output);
            return true;
        }

        return false;
    }

    private bool HandleTls12HelloDone(HandshakeType type, int bodyLength, TlsOutput output)
    {
        if (State != TlsEngineState.WaitTls12ServerHelloDone)
        {
            return false;
        }

        if (type == HandshakeType.CertificateRequest)
        {
            OnTls12CertificateRequest(bodyLength, output);
            return true;
        }

        if (type == HandshakeType.ServerHelloDone)
        {
            OnTls12ServerHelloDone(bodyLength, output);
            return true;
        }

        return false;
    }

    private void OnTls12Certificate(int bodyLength, TlsOutput output)
    {
        byte[] message = Message(HandshakeType.Certificate, bodyLength);
        if (!HandshakeMessages.TryReadCertificateV12(message, out ReadOnlySpan<byte> list, out HandshakeAlert alert))
        {
            Fail(output, (byte)alert);
            return;
        }

        if (list.IsEmpty || !HasLeafCertificate(list))
        {
            Fail(output, (byte)HandshakeAlert.DecodeError);
            return;
        }

        _transcript!.Append(message);
        _serverCheck?.Dispose();
        _serverCheck = TlsChainValidator.EvaluateTls12(list, _serverName, TrustAnchors, RevocationMode);
        AdoptParsedLeaf(_serverCheck);
        ServerCertificateErrors = _serverCheck.Errors;
        State = TlsEngineState.WaitCertificateDecision;
        _paused = true;
        output.AddEvent(TlsEventKind.ServerCertificateReceived);
    }

    private void OnTls12CertificateStatus(int bodyLength, TlsOutput output)
    {
        if (_tls12SawStatus)
        {
            Fail(output, AlertUnexpectedMessage);
            return;
        }

        _tls12SawStatus = true;
        _transcript!.Append(Message(HandshakeType.CertificateStatus, bodyLength));
    }

    private void OnTls12ServerKeyExchange(int bodyLength, TlsOutput output)
    {
        byte[] message = Message(HandshakeType.ServerKeyExchange, bodyLength);
        if (!HandshakeMessages.TryReadServerKeyExchangeEcdhe(message, out ushort namedCurve, out ReadOnlySpan<byte> point, out ushort scheme, out ReadOnlySpan<byte> signature, out ReadOnlySpan<byte> parameters, out HandshakeAlert alert))
        {
            Fail(output, (byte)alert);
            return;
        }

        if (!Tls12Curve(namedCurve, out int pointLength) || point.Length != pointLength || (namedCurve != (ushort)NamedGroup.X25519 && point[0] != 0x04))
        {
            Fail(output, AlertIllegalParameter);
            return;
        }

        if (parameters.Length > 160 || _serverRandom is null || _remoteCertificate is null)
        {
            Fail(output, (byte)HandshakeAlert.DecodeError);
            return;
        }

        Span<byte> content = stackalloc byte[224];
        _clientRandom.CopyTo(content);
        _serverRandom.CopyTo(content.Slice(32, 32));
        parameters.CopyTo(content.Slice(64, parameters.Length));
        if (!TlsCertificateVerifier.VerifyTls12(_remoteCertificate, scheme, _tls12EcdsaSuite, content[..(64 + parameters.Length)], signature))
        {
            Fail(output, AlertDecryptError);
            return;
        }

        IKeyExchangeGroup group = KeyExchangeGroups.Create((NamedGroup)namedCurve);
        IPrivateKeyShare share = group.GenerateKeyShare(_entropy);
        var secret = new byte[group.SharedSecretLength];
        var mine = new byte[group.PublicKeyLength];
        try
        {
            share.WritePublicKey(mine);
            if (!share.TryComputeSharedSecret(point, secret, out int written) || written != secret.Length)
            {
                Fail(output, AlertIllegalParameter);
                return;
            }

            _tls12ClientPublic = mine;
            mine = [];
            _tls12Premaster?.Dispose();
            _tls12Premaster = new SecretBuffer(secret.Length);
            secret.AsSpan(0, secret.Length).CopyTo(_tls12Premaster.Span);
            _tls12Group = namedCurve;
        }
        finally
        {
            share.Dispose();
            CryptographicOperations.ZeroMemory(secret);
            if (mine.Length > 0)
            {
                CryptographicOperations.ZeroMemory(mine);
            }
        }

        if (State == TlsEngineState.Closed)
        {
            return;
        }

        _transcript!.Append(message);
        State = TlsEngineState.WaitTls12ServerHelloDone;
    }

    private void OnTls12CertificateRequest(int bodyLength, TlsOutput output)
    {
        if (_tls12ClientCertRequested || bodyLength == 0)
        {
            Fail(output, bodyLength == 0 ? (byte)HandshakeAlert.DecodeError : AlertUnexpectedMessage);
            return;
        }

        _tls12ClientCertRequested = true;
        _transcript!.Append(Message(HandshakeType.CertificateRequest, bodyLength));
    }

    private void OnTls12ServerHelloDone(int bodyLength, TlsOutput output)
    {
        byte[] message = Message(HandshakeType.ServerHelloDone, bodyLength);
        if (!HandshakeMessages.TryReadServerHelloDone(message, out HandshakeAlert alert))
        {
            Fail(output, (byte)alert);
            return;
        }

        _transcript!.Append(message);
        SendTls12ClientFlight(output);
    }

    private void SendTls12ClientFlight(TlsOutput output)
    {
        if (_tls12Premaster is null || _tls12ClientPublic is null || _serverRandom is null || _transcript is null)
        {
            Fail(output, AlertInternalError);
            return;
        }

        if (_tls12ClientCertRequested)
        {
            _transcript.Append(EmptyCertificateV12);
            EmitTls12Plaintext(output, EmptyCertificateV12);
        }

        Span<byte> exchange = stackalloc byte[4 + 1 + 133];
        if (!HandshakeMessages.TryWriteClientKeyExchangeEcdhe(exchange, _tls12ClientPublic, out int exchangeWritten))
        {
            Fail(output, AlertInternalError);
            return;
        }

        _transcript.Append(exchange[..exchangeWritten]);
        EmitTls12Plaintext(output, exchange[..exchangeWritten]);
        CryptographicOperations.ZeroMemory(_tls12ClientPublic);
        _tls12ClientPublic = null;

        _tls12KeySchedule?.Dispose();
        _tls12KeySchedule = new Tls12KeySchedule(_hash);
        Span<byte> sessionHash = stackalloc byte[48];
        _transcript.CurrentHash(sessionHash);
        int hashLength = HashLength;
        if (_tls12UseEms)
        {
            _tls12KeySchedule.ComputeExtendedMasterSecret(_tls12Premaster.Span, sessionHash[..hashLength]);
        }
        else
        {
            _tls12KeySchedule.ComputeMasterSecret(_tls12Premaster.Span, _clientRandom, _serverRandom);
        }

        _tls12Premaster.Dispose();
        _tls12Premaster = null;
        if (!CreateTls12Protectors(clientWriteInstalled: false, out TlsRecordProtector? clientWrite))
        {
            Fail(output, AlertInternalError);
            return;
        }

        output.AddBytes(ChangeCipherSpecRecord);
        _write?.Dispose();
        _write = clientWrite;
        _alertsEncrypted = true;

        Span<byte> verify = stackalloc byte[12];
        _transcript.CurrentHash(sessionHash);
        _tls12KeySchedule.ComputeFinishedVerifyData(true, sessionHash[..hashLength], verify);
        Span<byte> finished = stackalloc byte[16];
        if (!HandshakeMessages.TryWriteFinishedV12(finished, verify, out int finishedWritten))
        {
            Fail(output, AlertInternalError);
            return;
        }

        _transcript.Append(finished[..finishedWritten]);
        EmitTls12Ciphertext(output, finished[..finishedWritten]);
        CryptographicOperations.ZeroMemory(verify);
        State = TlsEngineState.WaitTls12ServerChangeCipherSpec;
    }

    private void OnTls12NewSessionTicket(int bodyLength, TlsOutput output)
    {
        byte[] message = Message(HandshakeType.NewSessionTicket, bodyLength);
        if (!HandshakeMessages.TryReadNewSessionTicketV12(message, out _, out _, out HandshakeAlert alert))
        {
            Fail(output, (byte)alert);
            return;
        }

        _transcript!.Append(message);
    }

    private void OnTls12ServerFinished(int bodyLength, TlsOutput output)
    {
        byte[] message = Message(HandshakeType.Finished, bodyLength);
        if (!HandshakeMessages.TryReadFinishedV12(message, out ReadOnlySpan<byte> verifyData, out HandshakeAlert alert))
        {
            Fail(output, (byte)alert);
            return;
        }

        int hashLength = HashLength;
        Span<byte> hash = stackalloc byte[48];
        Span<byte> expected = stackalloc byte[12];
        _transcript!.CurrentHash(hash);
        _tls12KeySchedule!.ComputeFinishedVerifyData(false, hash[..hashLength], expected);
        if (!CryptographicOperations.FixedTimeEquals(expected, verifyData))
        {
            Fail(output, AlertDecryptError);
            return;
        }

        _transcript.Append(message);
        State = TlsEngineState.Connected;
        _endOfRecord = true;
        ReleaseHandshakeState();
        output.AddEvent(TlsEventKind.HandshakeCompleted);
    }

    private void SendTls12ServerFlight(ClientHelloView hello, TlsOutput output)
    {
        X509Certificate2 leaf = _selection!.Certificate;
        _tls12Abbreviated = false;
        if (TryResumeTls12Session(hello, leaf, output))
        {
            return;
        }

        if (!TryChooseTls12Server(hello, leaf, CertificateKeys.HasEcdsa(leaf), output, out Tls12ServerChoice choice))
        {
            return;
        }

        _selectedCipher = choice.Cipher;
        _hash = choice.Hash;
        _aead = choice.Aead;
        _keyLength = choice.KeyLength;
        _tls12IvLength = choice.IvLength;
        _tls12EcdsaSuite = choice.SuiteEcdsa;
        _tls12Group = (ushort)choice.Group;
        _negotiatedVersion = 0x0303;
        _transcript?.Dispose();
        _transcript = new TranscriptStore(choice.Hash);
        _transcript.Append(_firstHello!);
        _schedule?.Dispose();
        _schedule = null;
        EmitTls12ServerFlight(hello, leaf, choice, output);
    }

    private readonly struct Tls12ServerChoice
    {
        internal ushort Cipher { get; init; }

        internal HashAlgorithmName Hash { get; init; }

        internal TlsAeadSuite Aead { get; init; }

        internal int KeyLength { get; init; }

        internal int IvLength { get; init; }

        internal bool SuiteEcdsa { get; init; }

        internal NamedGroup Group { get; init; }
    }

    private bool TryChooseTls12Server(ClientHelloView hello, X509Certificate2 leaf, bool hasEcdsa, TlsOutput output, out Tls12ServerChoice choice)
    {
        choice = default;
        if (!hasEcdsa && !CertificateKeys.HasUsableRsaKey(leaf, _algorithmPolicy))
        {
            Fail(output, AlertHandshakeFailure);
            return false;
        }

        if (!TrySelectTls12Cipher(hello.CipherSuites, hasEcdsa, out ushort cipher))
        {
            Fail(output, AlertHandshakeFailure);
            return false;
        }

        if (!TrySelectTls12Group(hello, out NamedGroup group))
        {
            Fail(output, AlertHandshakeFailure);
            return false;
        }

        if (!Tls12KeySchedule.TryGetSuiteInfo(cipher, out HashAlgorithmName hash, out TlsAeadSuite aead, out int keyLength, out int ivLength, out bool suiteEcdsa)
            || suiteEcdsa != hasEcdsa)
        {
            Fail(output, AlertHandshakeFailure);
            return false;
        }

        choice = new Tls12ServerChoice
        {
            Cipher = cipher,
            Hash = hash,
            Aead = aead,
            KeyLength = keyLength,
            IvLength = ivLength,
            SuiteEcdsa = suiteEcdsa,
            Group = group,
        };
        return true;
    }

    private void EmitTls12ServerFlight(ClientHelloView hello, X509Certificate2 leaf, Tls12ServerChoice choice, TlsOutput output)
    {
        if (!TrySelectAlpn(hello.Extensions, out byte alpnAlert))
        {
            Fail(output, alpnAlert);
            return;
        }

        var random = new byte[32];
        _entropy.Fill(random);
        if (OffersTls13)
        {
            DowngradeTls12.CopyTo(random.AsSpan(24));
        }

        _serverRandom = random;
        bool ems = !SuppressExtendedMasterSecret && TryExtension(hello.Extensions, ExtensionType.ExtendedMasterSecret, out ReadOnlySpan<byte> emsBody) && emsBody.IsEmpty;
        _tls12UseEms = ems;
        byte[]? renegotiation;
        if (TryExtension(hello.Extensions, ExtensionType.RenegotiationInfo, out ReadOnlySpan<byte> renegotiationInfo))
        {
            if (renegotiationInfo.Length != 1 || renegotiationInfo[0] != 0)
            {
                Fail(output, AlertHandshakeFailure);
                return;
            }

            renegotiation = RenegotiationEmpty;
        }
        else
        {
            renegotiation = ContainsCipher(hello.CipherSuites, 0x00FF) ? RenegotiationEmpty : null;
        }

        bool pointFormats = TryExtension(hello.Extensions, ExtensionType.EcPointFormats, out _);
        var issuedSession = new byte[32];
        _entropy.Fill(issuedSession);
        _sessionId = issuedSession;
        byte[] serverHello = BuildTls12ServerHello(random, _sessionId, choice.Cipher, ems, renegotiation, pointFormats, _selectedAlpn);
        byte[] certificate = EncodeCertificateV12(leaf.RawData);
        NamedGroup group = choice.Group;
        IKeyExchangeGroup exchange = KeyExchangeGroups.Create(group);
        _tls12Ephemeral?.Dispose();
        _tls12Ephemeral = exchange.GenerateKeyShare(_entropy);
        var point = new byte[exchange.PublicKeyLength];
        _tls12Ephemeral.WritePublicKey(point);
        Span<byte> parameters = stackalloc byte[1 + 2 + 1 + 133];
        parameters[0] = 3;
        parameters[1] = (byte)((ushort)group >> 8);
        parameters[2] = (byte)group;
        parameters[3] = (byte)point.Length;
        point.CopyTo(parameters.Slice(4, point.Length));
        int parameterLength = 4 + point.Length;
        ushort scheme = 0;
        byte[] signature;
        byte signAlert = AlertHandshakeFailure;
        if (_loggedRandom is null || !TrySignTls12(hello, leaf, _loggedRandom, random, parameters[..parameterLength], out scheme, out signature, out signAlert))
        {
            Fail(output, signAlert);
            return;
        }

        Span<byte> keyExchange = stackalloc byte[1024];
        if (!HandshakeMessages.TryWriteServerKeyExchangeEcdhe(keyExchange, (ushort)group, point, scheme, signature, out int keyExchangeWritten))
        {
            Fail(output, AlertInternalError);
            return;
        }

        ReadOnlySpan<byte> done = [14, 0, 0, 0];
        _transcript!.Append(serverHello);
        _transcript.Append(certificate);
        _transcript.Append(keyExchange[..keyExchangeWritten]);
        _transcript.Append(done);
        EmitTls12Plaintext(output, serverHello);
        EmitTls12Plaintext(output, certificate);
        EmitTls12Plaintext(output, keyExchange[..keyExchangeWritten]);
        EmitTls12Plaintext(output, done);
        State = TlsEngineState.WaitTls12ClientKeyExchange;
    }

    private void HandleTls12Server(HandshakeType type, int bodyLength, TlsOutput output)
    {
        if (type == HandshakeType.ClientKeyExchange && State == TlsEngineState.WaitTls12ClientKeyExchange)
        {
            OnTls12ClientKeyExchange(bodyLength, output);
            return;
        }

        if (type == HandshakeType.Finished && State == TlsEngineState.WaitTls12ClientFinished)
        {
            OnTls12ClientFinished(bodyLength, output);
            return;
        }

        Fail(output, AlertUnexpectedMessage);
    }

    private void OnTls12ClientKeyExchange(int bodyLength, TlsOutput output)
    {
        byte[] message = Message(HandshakeType.ClientKeyExchange, bodyLength);
        if (!HandshakeMessages.TryReadClientKeyExchangeEcdhe(message, out ReadOnlySpan<byte> point, out HandshakeAlert alert))
        {
            Fail(output, (byte)alert);
            return;
        }

        if (_tls12Ephemeral is null || _loggedRandom is null || _serverRandom is null || !Tls12Curve(_tls12Group, out int pointLength) || point.Length != pointLength)
        {
            Fail(output, AlertIllegalParameter);
            return;
        }

        IKeyExchangeGroup group = KeyExchangeGroups.Create((NamedGroup)_tls12Group);
        var secret = new byte[group.SharedSecretLength];
        try
        {
            if (!_tls12Ephemeral.TryComputeSharedSecret(point, secret, out int written) || written != secret.Length)
            {
                Fail(output, AlertIllegalParameter);
                return;
            }

            _tls12Premaster?.Dispose();
            _tls12Premaster = new SecretBuffer(secret.Length);
            secret.CopyTo(_tls12Premaster.Span);
        }
        finally
        {
            _tls12Ephemeral.Dispose();
            _tls12Ephemeral = null;
            CryptographicOperations.ZeroMemory(secret);
        }

        if (State == TlsEngineState.Closed)
        {
            return;
        }

        _transcript!.Append(message);
        _tls12KeySchedule?.Dispose();
        _tls12KeySchedule = new Tls12KeySchedule(_hash);
        Span<byte> sessionHash = stackalloc byte[48];
        _transcript.CurrentHash(sessionHash);
        if (_tls12UseEms)
        {
            _tls12KeySchedule.ComputeExtendedMasterSecret(_tls12Premaster.Span, sessionHash[..HashLength]);
        }
        else
        {
            _tls12KeySchedule.ComputeMasterSecret(_tls12Premaster.Span, _loggedRandom, _serverRandom);
        }

        _tls12Premaster.Dispose();
        _tls12Premaster = null;
        if (!CreateTls12Protectors(clientWriteInstalled: true, out _))
        {
            Fail(output, AlertInternalError);
            return;
        }

        State = TlsEngineState.WaitTls12ClientChangeCipherSpec;
    }

    private void OnTls12ClientFinished(int bodyLength, TlsOutput output)
    {
        byte[] message = Message(HandshakeType.Finished, bodyLength);
        if (!HandshakeMessages.TryReadFinishedV12(message, out ReadOnlySpan<byte> verifyData, out HandshakeAlert alert))
        {
            Fail(output, (byte)alert);
            return;
        }

        int hashLength = HashLength;
        Span<byte> hash = stackalloc byte[48];
        Span<byte> expected = stackalloc byte[12];
        _transcript!.CurrentHash(hash);
        _tls12KeySchedule!.ComputeFinishedVerifyData(true, hash[..hashLength], expected);
        if (!CryptographicOperations.FixedTimeEquals(expected, verifyData))
        {
            Fail(output, AlertDecryptError);
            return;
        }

        _transcript.Append(message);
        if (_tls12Abbreviated)
        {
            CryptographicOperations.ZeroMemory(expected);
            State = TlsEngineState.Connected;
            _endOfRecord = true;
            ReleaseHandshakeState();
            output.AddEvent(TlsEventKind.HandshakeCompleted);
            return;
        }

        _transcript.CurrentHash(hash);
        output.AddBytes(ChangeCipherSpecRecord);
        if (_pendingTls12Write is null)
        {
            Fail(output, AlertInternalError);
            return;
        }

        _write?.Dispose();
        _write = _pendingTls12Write;
        _pendingTls12Write = null;
        _alertsEncrypted = true;
        _tls12KeySchedule.ComputeFinishedVerifyData(false, hash[..hashLength], expected);
        Span<byte> finished = stackalloc byte[16];
        if (!HandshakeMessages.TryWriteFinishedV12(finished, expected, out int finishedWritten))
        {
            Fail(output, AlertInternalError);
            return;
        }

        _transcript.Append(finished[..finishedWritten]);
        EmitTls12Ciphertext(output, finished[..finishedWritten]);
        RememberTls12Session(verifyData, expected);
        CryptographicOperations.ZeroMemory(expected);
        State = TlsEngineState.Connected;
        _endOfRecord = true;
        ReleaseHandshakeState();
        output.AddEvent(TlsEventKind.HandshakeCompleted);
    }

    private bool CreateTls12Protectors(bool clientWriteInstalled, out TlsRecordProtector? clientWrite)
    {
        clientWrite = null;
        if (_tls12KeySchedule is null || _serverRandom is null)
        {
            return false;
        }

        Span<byte> clientKey = stackalloc byte[32];
        Span<byte> serverKey = stackalloc byte[32];
        Span<byte> clientIv = stackalloc byte[12];
        Span<byte> serverIv = stackalloc byte[12];
        try
        {
            ReadOnlySpan<byte> clientRandom = _role == TlsRole.Client ? _clientRandom : _loggedRandom;
            if (clientRandom.Length != 32)
            {
                return false;
            }

            _tls12KeySchedule.ExpandKeyBlock(_serverRandom, clientRandom, clientKey[.._keyLength], serverKey[.._keyLength], clientIv[.._tls12IvLength], serverIv[.._tls12IvLength]);
            TlsRecordProtector clientProtector = TlsRecordProtector.CreateTls12(_aead, clientKey[.._keyLength], clientIv[.._tls12IvLength], _algorithmPolicy == TlsAlgorithmPolicy.FipsApprovedOnly);
            TlsRecordProtector serverProtector = TlsRecordProtector.CreateTls12(_aead, serverKey[.._keyLength], serverIv[.._tls12IvLength], _algorithmPolicy == TlsAlgorithmPolicy.FipsApprovedOnly);
            if (clientWriteInstalled)
            {
                _pendingTls12Read?.Dispose();
                _pendingTls12Read = clientProtector;
                _pendingTls12Write?.Dispose();
                _pendingTls12Write = serverProtector;
                return true;
            }

            _pendingTls12Read?.Dispose();
            _pendingTls12Read = serverProtector;
            clientWrite = clientProtector;
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clientKey);
            CryptographicOperations.ZeroMemory(serverKey);
            CryptographicOperations.ZeroMemory(clientIv);
            CryptographicOperations.ZeroMemory(serverIv);
        }
    }

    private bool TrySignTls12(
        ClientHelloView hello,
        X509Certificate2 leaf,
        ReadOnlySpan<byte> clientRandom,
        ReadOnlySpan<byte> serverRandom,
        ReadOnlySpan<byte> parameters,
        out ushort scheme,
        out byte[] signature,
        out byte alert)
    {
        scheme = 0;
        signature = [];
        alert = AlertHandshakeFailure;
        if (!TryOfferedSchemes(hello.Extensions, out ReadOnlySpan<byte> offered, out alert))
        {
            return false;
        }

        Span<byte> content = stackalloc byte[224];
        if (clientRandom.Length != 32 || serverRandom.Length != 32 || parameters.Length > 160)
        {
            alert = AlertInternalError;
            return false;
        }

        clientRandom.CopyTo(content);
        serverRandom.CopyTo(content.Slice(32, 32));
        parameters.CopyTo(content.Slice(64, parameters.Length));
        ReadOnlySpan<byte> signedContent = content[..(64 + parameters.Length)];
        ECDsa? ecdsa = CertificateKeys.BorrowEcdsa(leaf);
        if (ecdsa is not null)
        {
            try
            {
                return TrySignTls12Ecdsa(ecdsa, CertificateKeys.EcdsaScheme(leaf), offered, signedContent, out scheme, out signature, out alert);
            }
            finally
            {
                CertificateKeys.ReturnEcdsa(leaf, ecdsa);
            }
        }

        return TrySignTls12Rsa(CertificateKeys.Rsa(leaf), leaf, offered, signedContent, out scheme, out signature, out alert);
    }

    private bool TrySignTls12Ecdsa(ECDsa ecdsa, ushort cachedScheme, ReadOnlySpan<byte> offered, ReadOnlySpan<byte> signedContent, out ushort scheme, out byte[] signature, out byte alert)
    {
        scheme = cachedScheme;
        signature = [];
        alert = AlertHandshakeFailure;
        if (scheme == 0 || !OfferedScheme(offered, scheme) || !TlsAlgorithmSet.AllowsSignature(_algorithmPolicy, scheme))
        {
            alert = AlertHandshakeFailure;
            return false;
        }

        HashAlgorithmName hash = scheme switch
        {
            0x0403 => HashAlgorithmName.SHA256,
            0x0503 => HashAlgorithmName.SHA384,
            _ => HashAlgorithmName.SHA512,
        };
        signature = ecdsa.SignData(signedContent, hash, DSASignatureFormat.Rfc3279DerSequence);
        alert = 0;
        return true;
    }

    private bool TrySignTls12Rsa(RSA? rsa, X509Certificate2 leaf, ReadOnlySpan<byte> offered, ReadOnlySpan<byte> signedContent, out ushort scheme, out byte[] signature, out byte alert)
    {
        scheme = 0;
        signature = [];
        alert = AlertHandshakeFailure;
        if (rsa is null)
        {
            return false;
        }

        try
        {
            if (rsa.KeySize < 2048 || !TlsAlgorithmSet.AllowsRsa(_algorithmPolicy, rsa.KeySize))
            {
                alert = AlertHandshakeFailure;
                return false;
            }

            // PKCS#1 is what TLS 1.2 stacks select when the client offers it, and it signs
            // several times faster than PSS on the platform CNG provider. PSS stays available.
            ReadOnlySpan<ushort> preference = [0x0401, 0x0501, 0x0601, 0x0804, 0x0805, 0x0806];
            foreach (ushort candidate in preference)
            {
                if (OfferedScheme(offered, candidate) && TlsAlgorithmSet.AllowsSignature(_algorithmPolicy, candidate))
                {
                    scheme = candidate;
                    break;
                }
            }

            if (scheme == 0)
            {
                alert = AlertHandshakeFailure;
                return false;
            }

            HashAlgorithmName rsaHash;
            if (scheme is 0x0804 or 0x0401)
            {
                rsaHash = HashAlgorithmName.SHA256;
            }
            else if (scheme is 0x0805 or 0x0501)
            {
                rsaHash = HashAlgorithmName.SHA384;
            }
            else
            {
                rsaHash = HashAlgorithmName.SHA512;
            }

            RSASignaturePadding padding = scheme is 0x0804 or 0x0805 or 0x0806 ? RSASignaturePadding.Pss : RSASignaturePadding.Pkcs1;
            signature = rsa.SignData(signedContent, rsaHash, padding);
            alert = 0;
            return true;
        }
        finally
        {
            CertificateKeys.ReturnRsa(leaf, rsa);
        }
    }

    private bool TrySelectTls12Cipher(ReadOnlySpan<byte> offered, bool ecdsa, out ushort cipher)
    {
        cipher = 0;
        ushort[] family = ecdsa ? EcdsaTls12Suites : RsaTls12Suites;
        ushort[]? configured = _selection!.CipherSuites;
        if (_selection.PreferServerCipherOrder)
        {
            ushort[] order = configured ?? family;
            foreach (ushort candidate in order)
            {
                if (Contains(family, candidate)
                    && ContainsCipher(offered, candidate)
                    && TlsAlgorithmSet.AllowsCipher(_algorithmPolicy, candidate))
                {
                    cipher = candidate;
                    return true;
                }
            }

            return false;
        }

        for (int i = 0; i + 1 < offered.Length; i += 2)
        {
            ushort candidate = (ushort)((offered[i] << 8) | offered[i + 1]);
            if (Contains(family, candidate)
                && (configured is null || Contains(configured, candidate))
                && TlsAlgorithmSet.AllowsCipher(_algorithmPolicy, candidate))
            {
                cipher = candidate;
                return true;
            }
        }

        return false;
    }

    private bool TrySelectTls12Group(ClientHelloView hello, out NamedGroup group)
    {
        group = default;
        NamedGroup[] preference = _selection!.Groups is { Length: > 0 } configured
            ? configured
            : [NamedGroup.X25519, NamedGroup.Secp256r1, NamedGroup.Secp384r1];
        foreach (NamedGroup candidate in preference)
        {
            if (candidate is not (NamedGroup.X25519 or NamedGroup.Secp256r1 or NamedGroup.Secp384r1))
            {
                continue;
            }

            if (!TlsAlgorithmSet.AllowsGroup(_algorithmPolicy, (ushort)candidate))
            {
                continue;
            }

            if (Advertised(hello.Extensions, (ushort)candidate))
            {
                group = candidate;
                return true;
            }
        }

        return false;
    }

    private static bool Tls12Curve(ushort group, out int pointLength)
    {
        switch (group)
        {
            case (ushort)NamedGroup.X25519:
                pointLength = 32;
                return true;
            case (ushort)NamedGroup.Secp256r1:
                pointLength = 65;
                return true;
            case (ushort)NamedGroup.Secp384r1:
                pointLength = 97;
                return true;
            default:
                pointLength = 0;
                return false;
        }
    }

    private static SslProtocols DescribeOfferedProtocols(ClientHelloView hello)
    {
        bool tls13 = OffersVersion(hello.Extensions, 0x0304);
        bool tls12 = ClientHelloOffersTls12(hello);
        if (tls13 && tls12)
        {
            return SslProtocols.Tls12 | SslProtocols.Tls13;
        }

        if (tls13)
        {
            return SslProtocols.Tls13;
        }

        if (tls12)
        {
            return SslProtocols.Tls12;
        }

        return SslProtocols.None;
    }

    private static bool ClientHelloOffersTls12(ClientHelloView hello)
    {
        if (OffersVersion(hello.Extensions, 0x0303))
        {
            return true;
        }

        return !TryExtension(hello.Extensions, ExtensionType.SupportedVersions, out _) && hello.LegacyVersion >= 0x0303;
    }

    private bool TryResumeTls12Session(ClientHelloView hello, X509Certificate2 leaf, TlsOutput output)
    {
        if (_selection!.RequestClientCertificate || _sessionId is not { Length: 32 } || string.IsNullOrEmpty(leaf.Thumbprint))
        {
            return false;
        }

        Span<byte> master = stackalloc byte[48];
        Span<byte> savedClientVerify = stackalloc byte[12];
        Span<byte> savedServerVerify = stackalloc byte[12];
        try
        {
            if (!Tls12ServerSessions.TryCopy(_sessionId, Now(), master, savedClientVerify, savedServerVerify, out Tls12ServerSessions.Tls12Copied copied))
            {
                return false;
            }

            Tls12ResumeGate gate = ScreenTls12Resume(hello, leaf, in copied, savedClientVerify, output, out Tls12ResumePlan plan, out ReadOnlySpan<byte> renegotiation);
            if (gate == Tls12ResumeGate.Failed)
            {
                return true;
            }

            if (gate != Tls12ResumeGate.Proceed)
            {
                return false;
            }

            return CompleteTls12Resume(hello, in plan, renegotiation, savedClientVerify, savedServerVerify, master, output);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(master);
            CryptographicOperations.ZeroMemory(savedClientVerify);
            CryptographicOperations.ZeroMemory(savedServerVerify);
        }
    }

    private enum Tls12ResumeGate
    {
        Proceed,
        FullHandshake,
        Failed,
    }

    private readonly struct Tls12ResumePlan
    {
        internal ushort Cipher { get; init; }

        internal HashAlgorithmName Hash { get; init; }

        internal TlsAeadSuite Aead { get; init; }

        internal int KeyLength { get; init; }

        internal int IvLength { get; init; }

        internal bool SuiteEcdsa { get; init; }

        internal bool SessionEms { get; init; }

        internal string? Alpn { get; init; }
    }

    private Tls12ResumeGate ScreenTls12Resume(
        ClientHelloView hello,
        X509Certificate2 leaf,
        in Tls12ServerSessions.Tls12Copied copied,
        ReadOnlySpan<byte> savedClientVerify,
        TlsOutput output,
        out Tls12ResumePlan plan,
        out ReadOnlySpan<byte> renegotiation)
    {
        renegotiation = default;
        Tls12ResumeGate gate = ScreenTls12ResumeCipher(hello, leaf, in copied, output, out plan);
        if (gate != Tls12ResumeGate.Proceed)
        {
            return gate;
        }

        return ScreenTls12ResumeIdentity(hello, savedClientVerify, plan.Alpn, out renegotiation);
    }

    private Tls12ResumeGate ScreenTls12ResumeCipher(
        ClientHelloView hello,
        X509Certificate2 leaf,
        in Tls12ServerSessions.Tls12Copied copied,
        TlsOutput output,
        out Tls12ResumePlan plan)
    {
        plan = default;
        ushort cipher = copied.Cipher;
        if (!string.Equals(copied.Thumbprint, leaf.Thumbprint, StringComparison.Ordinal)
            || !Tls12KeySchedule.TryGetSuiteInfo(cipher, out HashAlgorithmName hash, out TlsAeadSuite aead, out int keyLength, out int ivLength, out bool suiteEcdsa))
        {
            return Tls12ResumeGate.FullHandshake;
        }

        if (!ContainsCipher(hello.CipherSuites, cipher) || !TlsAlgorithmSet.AllowsCipher(_algorithmPolicy, cipher))
        {
            return Tls12ResumeGate.FullHandshake;
        }

        bool clientOffersEms = TryExtension(hello.Extensions, ExtensionType.ExtendedMasterSecret, out ReadOnlySpan<byte> emsBody)
            && emsBody.IsEmpty;
        // RFC 7627 section 5.3. Resuming a session that used the extended master secret without offering it
        // again would recompute keys the peer cannot match. The other direction is not that failure:
        // a session that did not use EMS, offered a ClientHello that does, continues as a full handshake.
        if (copied.ExtendedMasterSecret && !clientOffersEms)
        {
            Fail(output, AlertHandshakeFailure);
            return Tls12ResumeGate.Failed;
        }

        if (!copied.ExtendedMasterSecret && clientOffersEms)
        {
            return Tls12ResumeGate.FullHandshake;
        }

        plan = new Tls12ResumePlan
        {
            Cipher = cipher,
            Hash = hash,
            Aead = aead,
            KeyLength = keyLength,
            IvLength = ivLength,
            SuiteEcdsa = suiteEcdsa,
            SessionEms = copied.ExtendedMasterSecret,
            Alpn = copied.Alpn,
        };
        return Tls12ResumeGate.Proceed;
    }

    private static Tls12ResumeGate ScreenTls12ResumeIdentity(
        ClientHelloView hello,
        ReadOnlySpan<byte> savedClientVerify,
        string? alpn,
        out ReadOnlySpan<byte> renegotiation)
    {
        renegotiation = default;
        if (!TryExtension(hello.Extensions, ExtensionType.RenegotiationInfo, out renegotiation))
        {
            return Tls12ResumeGate.FullHandshake;
        }

        bool renegotiationMatches = (renegotiation.Length == 1 && renegotiation[0] == 0)
            || (renegotiation.Length == 13
                && renegotiation[0] == 12
                && CryptographicOperations.FixedTimeEquals(renegotiation[1..], savedClientVerify));
        if (!renegotiationMatches)
        {
            return Tls12ResumeGate.FullHandshake;
        }

        if (alpn is not null
            && (!TryExtension(hello.Extensions, ExtensionType.ApplicationLayerProtocolNegotiation, out ReadOnlySpan<byte> alpnBody)
                || !TryReadAlpn(alpnBody, out string[] offered)
                || !OffersProtocol(offered, alpn)))
        {
            return Tls12ResumeGate.FullHandshake;
        }

        return Tls12ResumeGate.Proceed;
    }

    private bool CompleteTls12Resume(
        ClientHelloView hello,
        in Tls12ResumePlan plan,
        ReadOnlySpan<byte> renegotiation,
        ReadOnlySpan<byte> savedClientVerify,
        ReadOnlySpan<byte> savedServerVerify,
        ReadOnlySpan<byte> master,
        TlsOutput output)
    {
        _selectedCipher = plan.Cipher;
        _hash = plan.Hash;
        _aead = plan.Aead;
        _keyLength = plan.KeyLength;
        _tls12IvLength = plan.IvLength;
        _tls12EcdsaSuite = plan.SuiteEcdsa;
        _tls12UseEms = plan.SessionEms;
        _tls12Abbreviated = true;
        _negotiatedVersion = 0x0303;
        _selectedAlpn = plan.Alpn;
        _transcript?.Dispose();
        _transcript = new TranscriptStore(plan.Hash);
        _transcript.Append(_firstHello!);
        _schedule?.Dispose();
        _schedule = null;

        var random = new byte[32];
        _entropy.Fill(random);
        if (OffersTls13)
        {
            DowngradeTls12.CopyTo(random.AsSpan(24));
        }

        _serverRandom = random;
        byte[] renegotiationBody;
        if (renegotiation.Length == 13)
        {
            renegotiationBody = new byte[25];
            renegotiationBody[0] = 24;
            savedClientVerify.CopyTo(renegotiationBody.AsSpan(1));
            savedServerVerify.CopyTo(renegotiationBody.AsSpan(13));
        }
        else
        {
            renegotiationBody = RenegotiationEmpty;
        }

        bool pointFormats = TryExtension(hello.Extensions, ExtensionType.EcPointFormats, out _);
        byte[] serverHello = BuildTls12ServerHello(random, _sessionId!, plan.Cipher, plan.SessionEms, renegotiationBody, pointFormats, plan.Alpn);
        _transcript.Append(serverHello);
        _tls12KeySchedule?.Dispose();
        _tls12KeySchedule = new Tls12KeySchedule(plan.Hash);
        _tls12KeySchedule.ImportMasterSecret(master);
        if (!CreateTls12Protectors(clientWriteInstalled: true, out _))
        {
            Fail(output, AlertInternalError);
            return true;
        }

        EmitTls12Plaintext(output, serverHello);
        output.AddBytes(ChangeCipherSpecRecord);
        if (_pendingTls12Write is null)
        {
            Fail(output, AlertInternalError);
            return true;
        }

        _write?.Dispose();
        _write = _pendingTls12Write;
        _pendingTls12Write = null;
        _alertsEncrypted = true;
        int hashLength = HashLength;
        Span<byte> transcriptHash = stackalloc byte[48];
        Span<byte> verify = stackalloc byte[12];
        _transcript.CurrentHash(transcriptHash);
        _tls12KeySchedule.ComputeFinishedVerifyData(false, transcriptHash[..hashLength], verify);
        Span<byte> finished = stackalloc byte[16];
        if (!HandshakeMessages.TryWriteFinishedV12(finished, verify, out int finishedWritten))
        {
            Fail(output, AlertInternalError);
            return true;
        }

        _transcript.Append(finished[..finishedWritten]);
        EmitTls12Ciphertext(output, finished[..finishedWritten]);
        CryptographicOperations.ZeroMemory(verify);
        State = TlsEngineState.WaitTls12ClientChangeCipherSpec;
        return true;
    }

    private void RememberTls12Session(ReadOnlySpan<byte> clientVerify, ReadOnlySpan<byte> serverVerify)
    {
        if (_tls12Abbreviated || _sessionId is not { Length: 32 } || _tls12KeySchedule is null || _selection is null)
        {
            return;
        }

        string? thumbprint = _selection.Certificate.Thumbprint;
        if (string.IsNullOrEmpty(thumbprint) || clientVerify.Length != 12 || serverVerify.Length != 12)
        {
            return;
        }

        var master = new byte[48];
        _tls12KeySchedule.CopyMasterSecret(master);
        Tls12ServerSessions.Store(_sessionId, new Tls12ServerSession(new Tls12ServerSession.Tls12SessionParts
        {
            Master = master,
            ClientVerify = clientVerify.ToArray(),
            ServerVerify = serverVerify.ToArray(),
            Cipher = _selectedCipher,
            ExtendedMasterSecret = _tls12UseEms,
            Alpn = _selectedAlpn,
            Thumbprint = thumbprint,
            ExpiresUnixSeconds = Now() + Tls12ServerSessions.LifetimeSeconds,
        }));
    }

    private static bool OffersProtocol(string[] offered, string protocol)
    {
        for (int i = 0; i < offered.Length; i++)
        {
            if (string.Equals(offered[i], protocol, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static byte[] BuildTls12ServerHello(
        byte[] random,
        byte[] session,
        ushort cipher,
        bool ems,
        byte[]? renegotiation,
        bool pointFormats,
        string? alpn)
    {
        var extensions = new System.Collections.Generic.List<byte>();
        if (ems)
        {
            AddExtension(extensions, ExtensionType.ExtendedMasterSecret, []);
        }

        if (renegotiation is not null)
        {
            AddExtension(extensions, ExtensionType.RenegotiationInfo, renegotiation);
        }

        if (pointFormats)
        {
            AddExtension(extensions, ExtensionType.EcPointFormats, [0x01, 0x00]);
        }

        if (alpn is not null)
        {
            byte[] name = System.Text.Encoding.ASCII.GetBytes(alpn);
            var body = new byte[2 + 1 + name.Length];
            body[1] = (byte)(1 + name.Length);
            body[2] = (byte)name.Length;
            name.CopyTo(body.AsSpan(3));
            AddExtension(extensions, ExtensionType.ApplicationLayerProtocolNegotiation, body);
        }

        var bodyBytes = new System.Collections.Generic.List<byte> { 2, 0, 0, 0, 3, 3 };
        bodyBytes.AddRange(random);
        bodyBytes.Add((byte)session.Length);
        bodyBytes.AddRange(session);
        bodyBytes.Add((byte)(cipher >> 8));
        bodyBytes.Add((byte)cipher);
        bodyBytes.Add(0);
        bodyBytes.Add((byte)(extensions.Count >> 8));
        bodyBytes.Add((byte)extensions.Count);
        bodyBytes.AddRange(extensions);
        int length = bodyBytes.Count - 4;
        bodyBytes[1] = (byte)(length >> 16);
        bodyBytes[2] = (byte)(length >> 8);
        bodyBytes[3] = (byte)length;
        return bodyBytes.ToArray();
    }

    private static byte[] EncodeCertificateV12(ReadOnlySpan<byte> der)
    {
        int list = 3 + der.Length;
        int body = 3 + list;
        var message = new byte[4 + body];
        message[0] = (byte)HandshakeType.Certificate;
        message[1] = (byte)(body >> 16);
        message[2] = (byte)(body >> 8);
        message[3] = (byte)body;
        message[4] = (byte)(list >> 16);
        message[5] = (byte)(list >> 8);
        message[6] = (byte)list;
        message[7] = (byte)(der.Length >> 16);
        message[8] = (byte)(der.Length >> 8);
        message[9] = (byte)der.Length;
        der.CopyTo(message.AsSpan(10));
        return message;
    }

    private static void EmitTls12Plaintext(TlsOutput output, ReadOnlySpan<byte> handshake)
    {
        while (!handshake.IsEmpty)
        {
            int count = handshake.Length < TlsRecordProtector.MaxPlaintext ? handshake.Length : TlsRecordProtector.MaxPlaintext;
            var record = new byte[TlsRecordProtector.HeaderLength + count];
            record[0] = 22;
            record[1] = 3;
            record[2] = 3;
            record[3] = (byte)(count >> 8);
            record[4] = (byte)count;
            handshake[..count].CopyTo(record.AsSpan(TlsRecordProtector.HeaderLength));
            output.AddBytes(record);
            handshake = handshake[count..];
        }
    }

    private void EmitTls12Ciphertext(TlsOutput output, ReadOnlySpan<byte> handshake)
    {
        var encrypted = new byte[handshake.Length + 64];
        int written = _write!.Protect(22, handshake, encrypted);
        output.AddBytes(encrypted.AsSpan(0, written));
    }
}
